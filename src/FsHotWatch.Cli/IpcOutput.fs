module FsHotWatch.Cli.IpcOutput

open System
open System.Text.Json
open System.Threading
open CommandTree
open FsHotWatch.Events
open FsHotWatch.ErrorLedger
open FsHotWatch.Cli.RunOnceOutput
open FsHotWatch.Cli.IpcParsing

/// Where the verdict publisher writes what it says at the terminal: stderr, unless a
/// caller installs a writer of its own. The writer is an `AsyncLocal`, so it reaches only
/// the work that flows from where it was installed — a caller reading the sentences back
/// sees its own and nobody else's, which a process-wide `Console.SetError` cannot offer.
module VerdictTerminal =
    let private installed = AsyncLocal<IO.TextWriter option>()

    /// Send this context's verdict sentences to `writer` until the result is disposed,
    /// when the previous writer (or stderr) takes over again.
    let install (writer: IO.TextWriter) : IDisposable =
        let prior = installed.Value
        installed.Value <- Some writer

        { new IDisposable with
            member _.Dispose() = installed.Value <- prior }

    /// One plain line.
    let line (text: string) =
        match installed.Value with
        | Some writer -> writer.WriteLine text
        | None -> eprintfn "%s" text

    /// A refusal, rendered exactly as `UI.fail` renders it.
    let fail (reason: string) =
        match installed.Value with
        | Some writer -> writer.WriteLine $"%s{Color.red}✗ %s{reason}%s{Color.reset}"
        | None -> UI.fail reason

/// Format one diagnostic entry as a plain agent-mode line:
///   `<plugin>:<file>:<line>:<col>: <severity> <message>`
/// No ANSI, no indentation. Message is single-line (collapses newlines).
let private agentDiagnosticLine (file: string) (d: DiagnosticEntry) : string =
    let msg = d.Message.Replace('\r', ' ').Replace('\n', ' ').Trim()
    $"%s{d.Plugin}:%s{file}:%d{d.Line}:%d{d.Column}: %s{DiagnosticSeverity.toString d.Severity} %s{msg}"

/// The `status` line for the session's snapshot (ADR-046).
let snapshotLine (snapshot: FsHotWatch.SnapshotEpoch.SnapshotStatus) : string =
    let manifest = snapshot.Manifest.Substring(0, min 12 snapshot.Manifest.Length)

    $"snapshot: epoch %d{snapshot.Epoch.Value} (manifest %s{manifest}), %d{snapshot.Refused} stale publication(s) refused (they checked bytes a later save replaced)"

/// The `status` line for the daemon's publication counts (ADR-044).
let publicationsLine (publications: FsHotWatch.ProjectModel.Publications) : string =
    $"publications: %d{publications.Accepted} accepted, %d{publications.Refused} refused as stale (a newer project model superseded the work)"

/// The line `status` adds while the daemon is scanning (`scanning: N/M files (P%)`), from a
/// parsed `ScanStatus` answer, or `None` when no scan is running (idle, complete). The wedge
/// report an answer may carry is never presented as scan progress. An answer this build
/// cannot read says so: it comes from a daemon of another fshw build.
let scanProgressLine (reading: FsHotWatch.ScanProgress.Reading) : string option =
    match reading with
    | FsHotWatch.ScanProgress.Reading.Reported(_, progress) -> FsHotWatch.ScanProgress.progressLine progress
    | FsHotWatch.ScanProgress.Reading.Unrecognised _ ->
        Some
            "scan progress unreadable: the daemon answered in a format this fshw does not know (a daemon from another fshw build?); `fshw stop` restarts it"

/// Format the full errors response.
///
/// Verbose/Compact: per-plugin progress block, then the colored by-file error block.
/// Agent: the banner + per-plugin lines are split so plain diagnostic lines slot in
/// *before* the trailing `next:` hint, giving line-by-line output with no ANSI.
let formatDiagnosticsResponse
    (mode: ProgressRenderer.RenderMode)
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (resp: DiagnosticsResponse)
    : string =
    match mode with
    | ProgressRenderer.Agent ->
        // renderStatuses for Agent produces [banner; plugin lines...; next: ...].
        // Insert diag lines between plugin lines and the next: footer.
        let lines = renderStatuses resp.Statuses

        let header, footer =
            match List.rev lines with
            | last :: rest when last.StartsWith("next:") -> List.rev rest, [ last ]
            | _ -> lines, []

        let diagLines =
            [ for KeyValue(file, entries) in resp.Files do
                  for d in entries do
                      agentDiagnosticLine file d ]

        header @ diagLines @ footer |> String.concat "\n"
    | ProgressRenderer.Compact
    | ProgressRenderer.Verbose ->
        let sb = System.Text.StringBuilder()

        let summary = renderStatuses resp.Statuses |> String.concat "\n"

        if summary <> "" then
            sb.AppendLine(summary) |> ignore
            sb.AppendLine() |> ignore

        let errorMap =
            resp.Files
            |> Map.map (fun _ entries ->
                entries
                |> List.map (fun d ->
                    d.Plugin,
                    { Message = d.Message
                      Severity = d.Severity
                      Line = d.Line
                      Column = d.Column
                      Code = None
                      Detail = d.Detail }))

        sb.Append(RunOnceOutput.formatErrors errorMap) |> ignore
        sb.ToString().TrimEnd('\n', '\r')

/// The failing entries in a DiagnosticsResponse's ledger (warnings respecting
/// `noWarnFail`), each paired with the file it was reported against.
///
/// ONE traversal, so the COUNT that decides the exit code and the CAUSES the verdict
/// file records are the same entries by construction. Two predicates
/// would be two chances to disagree, and "exit 1 with nothing named" is exactly what
/// disagreement looks like from outside.
let internal failingDiagnosticEntries (noWarnFail: bool) (resp: DiagnosticsResponse) : (string * DiagnosticEntry) list =
    let isFailure (e: DiagnosticEntry) =
        match e.Severity with
        | Error -> true
        | Warning -> not noWarnFail
        | Info
        | Hint
        // `Deferred` ("waiting on build") is never a failure — it routes the
        // verdict to `Incomplete`/exit 2 via `WaitingOnBuild`, not to a red.
        | Deferred
        // Nor is `HostAborted` ("the test host died"): it routes to `RunnerAborted`/exit 2
        // via `RunnerAbort`. Counting it here is precisely how a killed host used to
        // report as a red.
        | HostAborted -> false

    resp.Files
    |> Map.toList
    |> List.collect (fun (file, entries) -> entries |> List.filter isFailure |> List.map (fun e -> file, e))

/// HALF of "did check find real problems" — the other half is
/// `CheckInputs.anyPluginFailed`. Never used alone; see `checkInputs`.
let private failingDiagnosticCount (noWarnFail: bool) (resp: DiagnosticsResponse) : int =
    failingDiagnosticEntries noWarnFail resp |> List.length

/// The failing ledger entries with the KIND each one classifies as. One traversal and
/// one classifier, so the causes the verdict records and the count that can turn a red
/// into NO VERDICT are the same entries, classified the same way, by construction.
let private failingEntriesWithKind
    (noWarnFail: bool)
    (resp: DiagnosticsResponse)
    : (string * DiagnosticEntry * Verdict.RedCauseKind) list =
    let suspect =
        resp.Files
        |> Map.toSeq
        |> Seq.collect (fun (file, entries) -> entries |> Seq.map (fun e -> file, e.Plugin))
        |> Verdict.RedCause.suspectFiles

    failingDiagnosticEntries noWarnFail resp
    |> List.map (fun (file, e) -> file, e, Verdict.RedCause.classify suspect e.Plugin file e.Message)

/// The failing ledger entries as the verdict records them. `Plugin` is the LEDGER KEY,
/// so an FCS diagnostic — which belongs to no plugin — names `fcs` and stops being
/// invisible. `daemonLog` is where a cause that carries no message of its own sends the
/// reader — this repo's log, never a literal; see `Verdict.RedCauseMessage`.
let internal redCausesOf (daemonLog: string) (noWarnFail: bool) (resp: DiagnosticsResponse) : Verdict.RedCause list =
    failingEntriesWithKind noWarnFail resp
    |> List.map (fun (file, e, kind) ->
        { Verdict.Source = e.Plugin
          Verdict.File = file
          Verdict.Severity = DiagnosticSeverity.toString e.Severity
          Verdict.Message = Verdict.RedCauseMessage.ofLedger daemonLog e.Plugin file e.Message
          Verdict.Kind = kind })

/// How many of the failing entries are NOT claims about the tree on disk. Off the same
/// traversal and the same classifier as `redCausesOf`, so the number that can turn a red
/// into NO VERDICT and the reasons printed beside it cannot disagree — BEFORE
/// `MaxRedCauses` truncation. It asks only about the KIND, so it needs no log pointer:
/// `RedCause.classify` reads the LEDGER's message, not the rendered one.
let internal unattributableCountOf (noWarnFail: bool) (resp: DiagnosticsResponse) : int =
    failingEntriesWithKind noWarnFail resp
    |> List.filter (fun (_, _, kind) -> not (Verdict.RedCauseKind.isAboutThisTree kind))
    |> List.length

/// Any "waiting on build" deferral in the ledger — and WHY? A `Deferred`-severity entry
/// means a test project's tests DID NOT run: non-green (nothing verified) but not a
/// failure. The verdict routes this to `Incomplete`/exit 2. Reading it off the parsed
/// ledger keeps it fail-closed — a severity that doesn't round-trip defaults to `Error`
/// (counted as failing), so the worst case of a wire bug is the OLD exit 1, never a
/// false green.
///
/// The messages are handed to `BuildWait.classify` rather than reduced to a bool here:
/// the two causes need opposite remedies, and this transport is not the place that
/// decides which — `RunOnceCheck` asks the same question of the same classifier.
let private waitingOnBuild (resp: DiagnosticsResponse) : CheckVerdict.BuildWait =
    resp.Files
    |> Map.toSeq
    |> Seq.collect snd
    |> Seq.filter (fun (e: DiagnosticEntry) -> e.Severity = Deferred)
    |> Seq.map (fun e -> e.Message)
    |> List.ofSeq
    |> CheckVerdict.BuildWait.classify

/// Did any test HOST DIE mid-run — and with what diagnosis? A `HostAborted`-severity
/// entry means a runner did not finish: non-green (nothing verified) but not a failure.
/// The verdict routes this to `RunnerAborted`/exit 2.
///
/// The in-process twin is `RunOnceCheck.runnerAborted`; both read the SAME condition and
/// hand it to the SAME classifier. Fail-closed like `waitingOnBuild`: a severity that
/// does not round-trip the wire defaults to `Error` and is counted as failing, so the
/// worst case of a wire bug is the OLD exit 1, never a false green.
let private runnerAborted (resp: DiagnosticsResponse) : CheckVerdict.RunnerAbort =
    resp.Files
    |> Map.toSeq
    |> Seq.collect snd
    |> Seq.filter (fun (e: DiagnosticEntry) -> e.Severity = HostAborted)
    |> Seq.map (fun e -> e.Message)
    |> List.ofSeq
    |> CheckVerdict.RunnerAbort.classify

/// The daemon transport's observations, as `CheckVerdict.verdict` consumes them.
///
/// This is the daemon's half of "one verdict, two transports"; the in-process half is
/// `RunOnceCheck.reread`. Neither computes a verdict; both hand over the same record,
/// and `CheckVerdict` decides. Adding a term to `CheckInputs` breaks both.
let internal checkInputs
    (noWarnFail: bool)
    (run: TestRunReport)
    (resp: DiagnosticsResponse)
    : CheckVerdict.CheckInputs =
    { PluginStatuses = resp.Statuses
      FailingDiagnostics = failingDiagnosticCount noWarnFail resp
      UnattributableDiagnostics = unattributableCountOf noWarnFail resp
      WaitingOnBuild = waitingOnBuild resp
      RunnerAborted = runnerAborted resp
      Coverage = resp.Coverage
      Scope = run.Scope
      Baseline = run.Baseline
      ProjectModel = resp.ProjectModel }

/// True if a DiagnosticsResponse contains failures: any plugin Failed (or in a status
/// this build cannot read), or any error/warning-severity diagnostic (warnings
/// respecting noWarnFail). Both terms come from `CheckInputs.foundProblems` — THE
/// definition — so this and the verdict path cannot drift.
let hasFailures (noWarnFail: bool) (resp: DiagnosticsResponse) : bool =
    CheckVerdict.CheckInputs.foundProblems resp.Statuses (failingDiagnosticCount noWarnFail resp)

/// Determine exit code from a DiagnosticsResponse.
/// Returns non-zero if any plugin is Failed, or if the ledger has failing entries.
/// When noWarnFail is true, only errors (not warnings) in the ledger trigger a non-zero exit code.
let exitCodeFromResponse (noWarnFail: bool) (resp: DiagnosticsResponse) : int =
    if hasFailures noWarnFail resp then 1 else 0

/// What this build could make of the run's `coverage` field.
///
/// Deliberately NOT `Result`: `Error` collides with `DiagnosticSeverity.Error`
/// here, and naming the cases says the thing anyway — `Unrecognized` is a fact
/// about THIS BUILD's vocabulary, not about the run, and must never be folded
/// into a pass.
type private CoverageRead =
    | Understood of RunVerification
    /// An older daemon sent no `coverage` field, and the reported COUNTS establish
    /// that projects executed tests. That is all they establish: counts cannot say
    /// whether the run was impact-filtered, so this deliberately carries no
    /// `RunScope` rather than inventing one. The CLI's exit code
    /// only asks "did anything run", so nothing here needs the breadth — and a
    /// consumer that DID need it must not be handed a guess.
    | RanPerCounts
    | Unrecognized of token: string

/// What to say when the daemon answers a command with the unknown-command sentinel: no
/// registered plugin serves it, so NOTHING ran. Names the command and, for the
/// test-prune commands, the plugin and the `.fshw.json` key that registers it.
let unknownCommandMessage (command: string) : string =
    if List.contains command [ RunTestsCommand; TestScopeCommand; SetScopeCommand; CheckReachCommand ] then
        $"the daemon has no `%s{command}` command: the test-prune plugin is not registered (no `tests` in .fshw.json), so no tests ran"
    else
        $"the daemon has no `%s{command}` command: no plugin configured in .fshw.json serves it, so nothing ran"

/// Exit code for an unknown-command reply to a verb that expected a result: 3, no
/// verdict. Nothing failed, and nothing ran — never the 0 a plain-text reply gets.
let NoVerdictExitCode = 3

/// Exit code for a `test-rerun` whose wait (`--wait-sec`) ran out while the run it asked
/// for was still queued or running: 6, IN FLIGHT, the code `fshw verdict` uses for "the
/// answer is still being computed" (ADR-019). Nothing finished, so it is never 0; nothing
/// is known to be broken, so it is never the 1 a failing test gets. A caller branching on
/// the code can tell "wait longer" from "go and fix something" (AUTOMATION-1400).
let RerunTimedOutExitCode = 6

/// What a `test-rerun` whose wait ran out says. Leads with the fact a reader most needs
/// (no test ran to completion, so there are no per-project totals), then the daemon's
/// own reason, which names the wait that ran out.
let busyRerunLines (daemonMessage: string option) : string list =
    let reason =
        daemonMessage
        |> Option.defaultValue "the test run did not produce a result in time; retry (or raise --wait-sec)"

    [ "NOTHING RAN TO COMPLETION — test-rerun timed out waiting for its run, so there are no test totals (not a pass)"
      $"  Why: %s{reason}"
      $"  Exit %d{RerunTimedOutExitCode} (in flight): the run may still finish in the daemon; `fshw status test-prune` shows it." ]


/// A reply read as the daemon's diagnostics: its counts, files and statuses.
let private renderDiagnosticsReply
    (mode: ProgressRenderer.RenderMode)
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (noWarnFail: bool)
    (payload: string)
    : int =
    let resp = parseDiagnosticsResponse payload
    eprintfn "%s" (formatDiagnosticsResponse mode renderStatuses resp)
    exitCodeFromResponse noWarnFail resp

/// A reply read as plugin statuses: each object-valued member a plugin's status.
let private renderStatusMap (renderStatuses: Map<string, ParsedPluginStatus> -> string list) (payload: string) : int =
    match parsePluginStatuses payload with
    // The daemon answered and we could not read the answer. That is not "no plugins are
    // failing" — it is not an answer. Exit non-zero: a status nobody could read must never
    // be the basis of a zero exit code.
    | Result.Error reason ->
        UI.fail $"could not read the daemon's status: %s{reason}"
        1
    | Result.Ok parsed ->
        let lines = renderStatuses parsed
        let output = String.concat "\n" lines
        eprintfn "%s" output

        // The SAME predicate the verdict decides on, so `fshw status` and `fshw check` cannot
        // disagree about whether a plugin failed.
        if CheckVerdict.CheckInputs.anyPluginFailed parsed then
            1
        else
            0

/// A reply that is a line of text, not JSON: printed as it is.
let private renderText (payload: string) : int =
    eprintfn "%s" payload
    0

let private renderPassed () =
    UI.success "Passed"
    0

let private renderFailed () =
    UI.fail "Failed"
    1

/// Valid JSON that is not an object: every reply the daemon sends is one, so this is a
/// malformed reply, named as one, never an exception from a field read (AUTOMATION-1079).
let private renderNotAnObject (kind: JsonValueKind) : int =
    VerdictTerminal.fail
        $"malformed daemon reply: expected a JSON object, got %s{kind.ToString().ToLowerInvariant()} — no verdict"

    NoVerdictExitCode

/// A reply that holds no answer yet to what was asked: no verdict, said as such.
let private renderNoVerdict (reason: string) : int =
    VerdictTerminal.fail $"%s{reason} — no verdict"
    NoVerdictExitCode

/// A reply whose answer is still being computed: in flight (ADR-019), never 0 and never the 1
/// of a failure.
let private renderInFlight (reason: string) : int =
    UI.fail reason
    RerunTimedOutExitCode

/// A command that refused, with its reason.
let private renderRefusal (reason: string) : int =
    UI.fail reason
    1

/// The force-rerun did not produce a result within its budget (a prior run holds the slot,
/// or the queued run didn't finish in time). Distinct from "Tests failed" — nothing is known
/// to be broken — but it must NEVER exit 0: `test-rerun` is the explicit "prove it ran" verb,
/// and an exit 0 without a run is a vacuous green. Nor is it a red: it gets the in-flight
/// code, so a caller can tell the two apart.
let private renderBusy (message: string option) : int =
    let lines = busyRerunLines message
    UI.fail (List.head lines)

    for line in List.tail lines do
        UI.info line

    RerunTimedOutExitCode

/// A run report (`run-tests`, `test-results`): each project's status and counts, and the run's
/// verdict on what it verified. `root` is the reply; `projects` its `projects` array.
let private renderRunReport (root: JsonElement) (projects: JsonElement) : int =
    // Name and status of every project the run consulted. Kept as a
    // list (not just a count) because a refusal has to say WHAT it
    // searched: "no tests matched the filter" over an unnamed set of
    // projects is indistinguishable from a typo, and reading the
    // names off `fshw status test-prune` afterwards is a step people
    // skip.
    let projectStatuses =
        projects.EnumerateArray()
        |> Seq.map (fun p ->
            let name =
                match FsHotWatch.Json.tryProp p "project" with
                | Some n when n.ValueKind = JsonValueKind.String -> n.GetString()
                | _ -> "(unnamed)"

            let status =
                match FsHotWatch.Json.tryProp p "status" with
                | Some s when s.ValueKind = JsonValueKind.String -> s.GetString()
                | _ -> "unknown"

            name, status)
        |> List.ofSeq

    // Report criterion 3: the per-project TEST counts, from
    // the CTRF report each project wrote. Rendered for every project on
    // every outcome, green included: "a missing summary line is the tell
    // that separates a real pass from a vacuous one", and until now the
    // counts existed only in `daemon.log`, so noticing required going to
    // look. Now the ✓ has to carry them.
    //
    // ABSENT counts print as an explicit "no test report", never as
    // zeros: `total: 0, failed: 0` reads as a suite that ran cleanly,
    // which is the same vacuous green one level down.
    let countsLine (p: JsonElement) : string =
        let field (name: string) =
            FsHotWatch.Json.tryProp p "counts"
            |> Option.bind (fun c -> FsHotWatch.Json.tryInt c name)

        match field "total", field "succeeded", field "failed" with
        | Some total, Some succeeded, Some failed ->
            let skipped =
                match field "skipped" with
                | Some n when n > 0 -> $", %d{n} skipped"
                | _ -> ""

            $"total %d{total}, %d{succeeded} succeeded, %d{failed} failed%s{skipped}"
        | _ -> "no test report — counts unknown (not zero)"

    // Why a project has no result to count: the end of what the daemon sent for it. An
    // errored or deferred project sends its reason there (an errored one, its host's last
    // lines too, shorter than this cap); any other project sends its host's raw output. A
    // host killed holding a partial report has counts, and its reason still prints.
    let hostOutputLines (status: string) (p: JsonElement) : string list =
        let hasCounts =
            match FsHotWatch.Json.tryProp p "counts" with
            | Some c -> c.ValueKind = JsonValueKind.Object
            | None -> false

        match status, FsHotWatch.Json.tryProp p "output" with
        | ("passed" | "no-tests-matched"), _ -> []
        | ("failed" | "timed-out"), _ when hasCounts -> []
        | _, Some o when o.ValueKind = JsonValueKind.String && o.GetString() <> "" ->
            (FsHotWatch.StringHelpers.truncateOutput 30 (o.GetString().TrimEnd())).Split('\n')
            |> List.ofArray
        | _ -> []

    let perProjectLines =
        Seq.zip projectStatuses (projects.EnumerateArray())
        |> Seq.collect (fun ((name, status), p) ->
            $"  · %s{name} [%s{status}] — %s{countsLine p}"
            :: (hostOutputLines status p |> List.map (fun l -> $"      | %s{l}")))
        |> List.ofSeq

    // NO PROJECT RAN AT ALL. `noTestsMatched` cannot cover this:
    // `allZeroMatch` is deliberately false for an empty result set
    // (no project is not the same claim as every project matched
    // nothing), so without this branch an empty `projects` array
    // reads as "Tests passed" — a green for a run that executed
    // nothing.
    let projectCount = projectStatuses.Length

    let statusCounts = projectStatuses |> List.countBy snd |> Map.ofList

    let countOf key =
        statusCounts |> Map.tryFind key |> Option.defaultValue 0

    let passedCount = countOf "passed"
    let failedCount = countOf "failed"
    let timedOutCount = countOf "timed-out"
    let noMatchCount = countOf "no-tests-matched"

    let otherCount =
        projectCount - passedCount - failedCount - timedOutCount - noMatchCount

    // A project killed at its timeout is a FAILURE, and was not being
    // counted as one: `hasFailed` matched only `"failed"`, so a run
    // whose sole project was killed at its timeout printed
    // "✓ Tests passed" and exited 0 while the daemon's own terminal
    // status for the same run was `failedNow` + `CompleteWithTimeout`.
    // The CLI and the daemon may not disagree about a red.
    let hasFailed = failedCount > 0 || timedOutCount > 0

    // Which wire statuses mean "a test actually executed". Listed
    // POSITIVELY and closed: an unrecognised status (a daemon newer
    // than this CLI) is NOT counted as having executed, so the
    // fallback below fails closed rather than greening on a word it
    // does not know.
    let executedCount = passedCount + failedCount + timedOutCount

    // Run-level "matched nothing": every project was a
    // zero-match-under-filter pass. Reported DISTINCTLY so a
    // `test-rerun --filter-*` that selected no test never looks
    // like a real green run that exercised code.
    let noTestsMatched =
        match FsHotWatch.Json.tryProp root "noTestsMatched" with
        | Some n -> n.ValueKind = JsonValueKind.True
        | None -> false

    // The producer STATES what the run verified instead of leaving
    // the consumer to infer it from array lengths.
    //
    // PARSED, not string-compared. The tokens are written in exactly
    // one place (`RunVerification.token`, core) and read back through
    // `tryParse`, so a rename cannot drift between the two ends —
    // and, unlike a literal comparison with an `else`, a token this
    // build does not know cannot fall through to exit 0.
    //
    // `None` means BOTH "absent" and "unreadable", and both are
    // handled below as no-verdict. Absent is the older-daemon case:
    // reconstruct from the counts rather than assume anything.
    let parsedCoverage =
        match FsHotWatch.Json.tryProp root "coverage" with
        | Some c when c.ValueKind = JsonValueKind.String ->
            match RunVerification.tryParse (c.GetString()) with
            | Some v -> Understood v
            | None -> Unrecognized(c.GetString())
        | _ ->
            // Older daemon: no `coverage` field at all. An ABSENT
            // field must never be read as "ran", so derive what the
            // counts actually establish — and no more than that.
            if projectCount = 0 then
                Understood NoProjectsSelected
            elif noTestsMatched then
                Understood(AllZeroMatch projectCount)
            elif executedCount = 0 then
                // The MIXED case, and the one this
                // fallback used to hand to `RanPerCounts` → exit 0:
                // `{"projects":[{"status":"no-tests-matched"},
                // {"status":"deferred"}]}` is not all-zero-match, so
                // `noTestsMatched` is false, yet NOT ONE project
                // executed a test. The per-project statuses that
                // establish it were already in hand and went unused.
                Understood NothingExecuted
            else
                RanPerCounts

    // Say what the run actually did, on every outcome including the
    // green: "1 project: 1 matched nothing" and "1 project: 12
    // passed" are the same `✓` without this line, and the counts are
    // otherwise only in `daemon.log`. Printed before the verdict so
    // it is present whichever branch below fires.
    let summaryParts =
        [ if passedCount > 0 then
              $"%d{passedCount} passed"
          if failedCount > 0 then
              $"%d{failedCount} failed"
          // Named separately from "failed" and from "did not run":
          // a killed run is a red, but a red whose cause is the clock
          // rather than an assertion.
          if timedOutCount > 0 then
              $"%d{timedOutCount} timed out"
          if noMatchCount > 0 then
              $"%d{noMatchCount} matched nothing"
          // Deferred / errored projects. Named as a group rather than
          // silently omitted, so the parts always add up to the
          // project count.
          if otherCount > 0 then
              $"%d{otherCount} did not run" ]

    if projectCount > 0 then
        let detail = summaryParts |> String.concat ", "
        UI.info $"  %d{projectCount} project(s): %s{detail}"

        for line in perProjectLines do
            UI.info line

    // The filter the run was launched with, as the daemon reported
    // it. `None` is NOT rendered as "(none)": an absent field means
    // this daemon predates the field, which is a different fact from
    // "the run was unfiltered", and a refusal that guesses between
    // them is how a wrong conclusion gets drawn.
    let activeFilter =
        match FsHotWatch.Json.tryProp root "filter" with
        | Some f when f.ValueKind = JsonValueKind.String && f.GetString() <> "" -> Some(f.GetString())
        | _ -> None

    /// The refusal's two evidence lines: WHAT was searched for and
    /// WHERE. Printed by every "nothing was verified" branch, so no
    /// refusal can be the count-only message that sent one
    /// investigation after a class that was never misspelled.
    let reportSearch () =
        match activeFilter with
        | Some f -> UI.info $"  Filter:   %s{f}"
        | None ->
            UI.info
                "  Filter:   not reported (this daemon predates the field) — restart it with `fshw stop` to see it here"

        // Capped, with the remainder COUNTED rather than dropped: a
        // truncated list that does not say it was truncated reads as
        // the whole selection.
        let shown = projectStatuses |> List.truncate 10

        let rendered =
            shown |> List.map (fun (n, s) -> $"%s{n} (%s{s})") |> String.concat ", "

        let more = projectCount - shown.Length

        let suffix = if more > 0 then $", +%d{more} more" else ""

        if projectCount > 0 then
            UI.info $"  Searched: %s{rendered}%s{suffix}"

    // Both no-op outcomes exit 3, matching `confirm`'s established
    // contract: REFUSE TO GREEN WITHOUT EVIDENCE rather than
    // report a pass nothing earned. Exit 0 here would sail through
    // any `&&` chain and any CI gate.
    if hasFailed then
        if failedCount > 0 then
            UI.fail "Tests failed"
        else
            // Reached only via `timedOutCount`. Worded so the cause is
            // not mistaken for an assertion failure — a killed run
            // usually means a wedged host or a too-tight budget.
            UI.fail $"%d{timedOutCount} test project(s) were KILLED at their timeout — not a pass"

        1
    elif parsedCoverage = Understood NoProjectsSelected then
        UI.fail "No test project ran — nothing was verified (not a pass)"
        reportSearch ()
        UI.info "  Why: no project was selected, so no test binary was invoked."

        UI.info "  Nothing was discovered, so there are no test names to suggest here."

        UI.info "  Wanted the whole suite?   fshw confirm   (unfiltered)"
        UI.info "  Expected your diff to select something?   fshw status test-prune"
        3
    elif
        (match parsedCoverage with
         | Understood(AllZeroMatch _) -> true
         | _ -> false)
    then
        UI.fail "No tests matched the filter — nothing was verified (not a pass)"
        reportSearch ()

        UI.info $"  Why: %d{projectCount} project(s) ran and discovered their tests; the filter matched none of them."

        // Two causes, and the ordering matters. The filter is fanned
        // out across EVERY configured project, so a class that really
        // exists still reports "matched nothing" in each project that
        // does not contain it — indistinguishable from a typo. Naming
        // only the typo has already sent one investigation after a
        // class that was never misspelled, so aim is offered first
        // when the run was narrow enough for it to be the likely story.
        if projectCount = 1 then
            UI.info
                "  Either the class lives in a DIFFERENT project than the one that ran, or the pattern is a typo / renamed class."

            UI.info "  Aim it:                    fshw test-rerun --project <name> --filter-class <pattern>"
        else
            UI.info "  A filter that matches nothing is usually a typo or a renamed class."

            UI.info "  Or aim it at one project:  fshw test-rerun --project <name> --filter-class <pattern>"

        UI.info "  See the discovered names:  fshw status test-prune"
        UI.info "  Wanted the whole suite?    fshw confirm   (unfiltered)"
        3
    else
        match parsedCoverage with
        // `Ran` says at least ONE project executed, not that every
        // selected project did. A project that errored, deferred or
        // reported a status this build cannot read owed a result and
        // produced none, and a sibling's pass does not stand in for
        // it. `otherCount` excludes zero-match projects, which owed
        // nothing the filter asked for.
        | Understood(Ran _)
        | RanPerCounts when otherCount > 0 ->
            UI.fail
                $"%d{otherCount} selected project(s) produced no test result — nothing was verified for them (not a pass)"

            reportSearch ()
            UI.info "  Run `fshw status test-prune` for the full output of each."
            3
        // Scope is irrelevant to the exit code — this asks only
        // whether anything was verified, so both breadths pass.
        | Understood(Ran _)
        | RanPerCounts ->
            UI.success "Tests passed"
            0
        | Unrecognized unknown ->
            // A token this build cannot interpret is NOT a pass. Same
            // decision as `ScopeUnreadable` in IpcParsing: a reading
            // you could not interpret must never read as a good one.
            UI.fail "Cannot interpret what this run verified — no verdict (not a pass)"

            UI.info $"  The daemon reported coverage '%s{unknown}', which this build does not recognize."

            UI.info "  Most likely the daemon is NEWER than this CLI. Check both versions:"
            UI.info "    ps ax | rg fshotwatch      # the running daemon's package path"
            UI.info "  Then restart the daemon so it matches:  fshw stop"
            3
        | Understood NothingExecuted ->
            // Projects reported and not one ran a test. Reachable —
            // unlike the two below — because the zero-match branch
            // above only catches results that MATCHED nothing, not
            // ones that deferred or errored.
            UI.fail "Nothing was verified — every project failed to execute a test (not a pass)"
            // The per-project statuses ARE the diagnosis here, so
            // they are printed rather than pointed at.
            reportSearch ()
            UI.info "  Run `fshw status test-prune` for the full output of each."
            3
        | Understood NoProjectsSelected
        | Understood(AllZeroMatch _) ->
            // Unreachable: both are handled above. Present so that
            // adding a case to RunVerification breaks THIS match
            // rather than silently landing on a green.
            UI.fail "internal: unhandled coverage case — no verdict"
            3

/// Render what a reply carries: a plugin command's output, the statuses after a re-run, or
/// a format summary (status JSON or plain text). The payload is plugin-defined.
let private renderPayload
    (mode: ProgressRenderer.RenderMode)
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (noWarnFail: bool)
    (result: string)
    : int =
    // renderPayload tolerates non-JSON output (the daemon emits plain text for
    // some commands; the None branch falls through to eprintfn). Narrow to
    // :? JsonException so a real programming bug (e.g. null arg) propagates instead
    // of silently rendering raw text.
    let doc =
        try
            Some(JsonDocument.Parse(result))
        with :? JsonException ->
            None

    match doc with
    | None -> renderText result
    | Some doc when doc.RootElement.ValueKind <> JsonValueKind.Object ->
        use doc = doc
        renderNotAnObject doc.RootElement.ValueKind
    | Some doc ->
        use doc = doc
        let root = doc.RootElement

        match FsHotWatch.Json.tryProp root "count" with
        | Some _ -> renderDiagnosticsReply mode renderStatuses noWarnFail result
        | None ->

            match FsHotWatch.Json.tryProp root "error" with
            | Some e when e.ValueKind = JsonValueKind.String -> renderRefusal (e.GetString())
            | Some e -> renderRefusal (e.GetRawText())
            | None ->

                match FsHotWatch.Json.tryProp root "status" with
                | Some v when v.ValueKind = JsonValueKind.String && v.GetString() = "failed" -> renderFailed ()
                | Some v when v.ValueKind = JsonValueKind.String && v.GetString() = "passed" -> renderPassed ()
                | Some v when v.ValueKind = JsonValueKind.String && v.GetString() = "busy" ->
                    renderBusy (FsHotWatch.Json.tryString root "message")
                | _ ->

                    match FsHotWatch.Json.tryProp root "projects" with
                    | Some projects when projects.ValueKind = JsonValueKind.Array -> renderRunReport root projects
                    | _ -> renderStatusMap renderStatuses result

/// The renderers of the plugin reply schemas this build knows, by schema id: each parses its
/// payload into the plugin's reply type and renders that. A payload its schema does not
/// describe is `None`, as an unknown schema is.
module PluginReplies =
    type Render = ProgressRenderer.RenderMode -> (Map<string, ParsedPluginStatus> -> string list) -> bool -> int

    let private build: (string * (string -> Render option)) list =
        let buildStatus payload =
            FsHotWatch.Build.BuildReplies.BuildStatus.tryParse payload
            |> Option.map (fun status _ _ _ ->
                match status with
                | FsHotWatch.Build.BuildReplies.BuildStatus.Passed _ -> renderPassed ()
                | FsHotWatch.Build.BuildReplies.BuildStatus.Failed _ -> renderFailed ()
                | FsHotWatch.Build.BuildReplies.BuildStatus.NotRun -> renderNoVerdict "the build has not run yet")

        [ FsHotWatch.Build.BuildReplies.BuildStatusSchema, buildStatus
          FsHotWatch.Build.BuildReplies.ForceRebuildSchema,
          (fun payload ->
              FsHotWatch.Build.BuildReplies.ForceRebuild.tryParse payload
              |> Option.map (fun _ _ _ _ ->
                  UI.success "the next build runs for real, not from the cache"
                  0)) ]

    let private lint: (string * (string -> Render option)) list =
        // Lint warnings fail unless warnings are excused, as they do in `fshw check`.
        let warnings payload =
            FsHotWatch.Lint.LintReplies.Warnings.tryParse payload
            |> Option.map (fun reply _ _ noWarnFail ->
                if reply.Warnings = 0 then
                    UI.success "lint: no warnings"
                    0
                else
                    let line = $"lint: %d{reply.Warnings} warning(s) in %d{reply.Files} file(s)"

                    if noWarnFail then
                        UI.warn line
                        0
                    else
                        renderRefusal line)

        [ FsHotWatch.Lint.LintReplies.WarningsSchema, warnings ]

    let private format: (string * (string -> Render option)) list =
        // Which files are unformatted, failing when any are (AUTOMATION-1466: this was read as
        // a diagnostics response, whose `files` is an object, and threw).
        let unformatted payload =
            FsHotWatch.Fantomas.FormatReplies.Unformatted.tryParse payload
            |> Option.map (fun reply _ _ _ ->
                if reply.Count = 0 then
                    UI.success "no unformatted files"
                    0
                else
                    renderRefusal $"%d{reply.Count} unformatted file(s): %s{reply.Files}")

        [ FsHotWatch.Fantomas.FormatReplies.UnformattedSchema, unformatted ]

    let private fileCommand: (string * (string -> Render option)) list =
        let status payload =
            FsHotWatch.FileCommand.FileCommandReplies.CommandStatus.tryParse payload
            |> Option.map (fun status _ _ _ ->
                match status with
                | FsHotWatch.FileCommand.FileCommandReplies.CommandStatus.Passed -> renderPassed ()
                | FsHotWatch.FileCommand.FileCommandReplies.CommandStatus.Failed -> renderFailed ()
                | FsHotWatch.FileCommand.FileCommandReplies.CommandStatus.NotRun ->
                    renderNoVerdict "the command has not run yet")

        [ FsHotWatch.FileCommand.FileCommandReplies.StatusSchema, status ]

    /// The coverage replies are lines of text, printed as they are. Each exits by what it says
    /// (AUTOMATION-1465): a failure is 1, a ratchet that could not get the slot in time is
    /// in flight, and "no check has run" is no verdict. They all used to exit 0.
    let private coverage: (string * (string -> Render option)) list =
        let status payload =
            FsHotWatch.Coverage.CoverageReplies.CoverageStatus.tryParse payload
            |> Option.map (fun status _ _ _ ->
                match status with
                | FsHotWatch.Coverage.CoverageReplies.CoverageStatus.Passed -> renderText payload
                | FsHotWatch.Coverage.CoverageReplies.CoverageStatus.Failed -> renderRefusal payload
                | FsHotWatch.Coverage.CoverageReplies.CoverageStatus.NotChecked ->
                    renderText payload |> ignore
                    NoVerdictExitCode)

        let ratchet payload =
            FsHotWatch.Coverage.CoverageReplies.RatchetReply.tryParse payload
            |> Option.map (fun reply _ _ _ ->
                match reply with
                | FsHotWatch.Coverage.CoverageReplies.RatchetReply.Updated _ -> renderText payload
                | FsHotWatch.Coverage.CoverageReplies.RatchetReply.TimedOut ->
                    UI.fail payload
                    RerunTimedOutExitCode
                | FsHotWatch.Coverage.CoverageReplies.RatchetReply.Failed _
                | FsHotWatch.Coverage.CoverageReplies.RatchetReply.NoReportFound
                | FsHotWatch.Coverage.CoverageReplies.RatchetReply.NoNamedReportExists -> renderRefusal payload)

        [ FsHotWatch.Coverage.CoverageReplies.StatusSchema, status
          FsHotWatch.Coverage.CoverageReplies.RatchetSchema, ratchet ]

    let private analyzers: (string * (string -> Render option)) list =
        [ FsHotWatch.Analyzers.AnalyzerReplies.DiagnosticsSchema,
          // It counts findings of every severity, so it reports and does not decide.
          (fun payload ->
              FsHotWatch.Analyzers.AnalyzerReplies.Diagnostics.tryParse payload
              |> Option.map (fun reply _ _ _ ->
                  eprintfn
                      "analyzers: %d loaded, %d diagnostic(s) in %d file(s)"
                      reply.Analyzers
                      reply.Diagnostics
                      reply.Files

                  0))
          // AUTOMATION-1466: this printed an empty status display. It is the reply `fshw
          // findings` judges, so it is judged against the disk the same way, rendered and
          // exited with that verb's codes.
          FsHotWatch.Analyzers.AnalyzerFindings.ReplySchema,
          (fun payload ->
              FsHotWatch.Analyzers.AnalyzerFindings.tryParseReply payload
              |> Result.toOption
              |> Option.map (fun reply _ _ noWarnFail ->
                  let answer =
                      Findings.ofReply
                          (fun r -> FsHotWatch.Analyzers.AnalyzerFindings.diskView r.ScopeRoot)
                          (not noWarnFail)
                          reply

                  let root =
                      reply.ScopeRoot |> Option.defaultWith System.IO.Directory.GetCurrentDirectory

                  for line in Findings.render "findings" root answer do
                      printfn "%s" line

                  Findings.Outcome.exitCode answer.Outcome)) ]

    let private testPrune: (string * (string -> Render option)) list =
        let run payload =
            FsHotWatch.TestPrune.TestPruneReplies.RunReply.tryParse payload
            |> Option.map (fun reply _ _ _ ->
                match reply with
                | FsHotWatch.TestPrune.TestPruneReplies.RunReply.Report json ->
                    use doc = JsonDocument.Parse json
                    renderRunReport doc.RootElement (doc.RootElement.GetProperty "projects")
                | FsHotWatch.TestPrune.TestPruneReplies.RunReply.Busy message -> renderBusy (Some message)
                | FsHotWatch.TestPrune.TestPruneReplies.RunReply.Refused error -> renderRefusal error
                | FsHotWatch.TestPrune.TestPruneReplies.RunReply.Running ->
                    renderInFlight "a test run is in progress; its results are not in yet"
                | FsHotWatch.TestPrune.TestPruneReplies.RunReply.Settling ->
                    renderInFlight "a test run finished and its results are being committed"
                | FsHotWatch.TestPrune.TestPruneReplies.RunReply.NotRun -> renderNoVerdict "no test run has completed")

        let setScope payload =
            FsHotWatch.TestPrune.TestPruneReplies.ScopeReply.tryParse payload
            |> Option.map (fun reply _ _ _ ->
                match reply with
                | FsHotWatch.TestPrune.TestPruneReplies.ScopeReply.ScopeSet scope ->
                    eprintfn "test scope set to %s" scope
                    0
                | FsHotWatch.TestPrune.TestPruneReplies.ScopeReply.ScopeRefused error -> renderRefusal error)

        // A listing: its items, or that there are none. AUTOMATION-1466: these answer with a
        // JSON array, which the CLI used to refuse as not an object.
        let listing (noun: string) (items: string list) : int =
            match items with
            | [] -> eprintfn "no %s" noun
            | _ ->
                eprintfn "%d %s:" items.Length noun

                for item in items do
                    eprintfn "  · %s" item

            0

        let flakyTests payload =
            FsHotWatch.TestPrune.TestPruneReplies.FlakyTests.tryParse payload
            |> Option.map (fun tests _ _ _ ->
                match tests with
                | [] -> listing "flaky tests recorded" []
                | _ ->
                    tests
                    |> List.map (fun t -> $"%s{t.Name}: %.0f{t.Flakiness * 100.0}%% flaky over %d{t.Runs} run(s)")
                    |> listing "flaky test(s)")

        let affectedTests payload =
            FsHotWatch.TestPrune.TestPruneReplies.AffectedTests.tryParse payload
            |> Option.map (fun tests _ _ _ ->
                match tests with
                | [] -> listing "affected tests" []
                | _ ->
                    tests
                    |> List.map (fun t -> $"%s{t.Project}: %s{t.Class}.%s{t.Method}")
                    |> listing "affected test(s)")

        let changedFiles payload =
            FsHotWatch.TestPrune.TestPruneReplies.ChangedFiles.tryParse payload
            |> Option.map (fun files _ _ _ ->
                match files with
                | [] -> listing "changed files" []
                | _ -> listing "changed file(s)" files)

        // Both are read by the readers the verdict uses (AUTOMATION-1466: they printed an empty
        // status display). A scope the daemon did not report, and a reach that was not
        // recorded or not decided, are no verdict, as they are to the verdict.
        let testScope payload =
            let report = parseTestRunReport payload

            match report.Scope with
            | ScopeUnreadable _ -> None
            | ScopeUnknown -> Some(fun _ _ _ -> renderNoVerdict $"test scope: %s{TestScope.describe ScopeUnknown}")
            | scope ->
                Some(fun _ _ _ ->
                    eprintfn "test scope: %s" (TestScope.describe scope)
                    report.RunId |> Option.iter (fun run -> eprintfn "  run %s" (run.ToString "N"))
                    0)

        let checkReach payload =
            // `parseCheckReach` is total and fail-closed, so it reads every payload as
            // something; the schema describes the replies that say whether a reach was
            // recorded.
            let says =
                FsHotWatch.Json.tryReadDocument (fun root -> FsHotWatch.Json.tryBool root "recorded") payload

            match says, parseCheckReach payload with
            | None, _ -> None
            | Some _, ReachUnavailable why -> Some(fun _ _ _ -> renderNoVerdict $"no check reach: %s{why}")
            | Some _, ReachRecorded report ->
                let run =
                    report.RunId
                    |> Option.map (fun id -> " for run " + id.ToString "N")
                    |> Option.defaultValue ""

                let headline =
                    $"check reach%s{run}: check would have run %s{TestScope.describe report.Scope}"

                Some(fun _ _ _ ->
                    match report.Reach with
                    | ReachUnknown why -> renderNoVerdict $"%s{headline}; its reach is unknown: %s{why}"
                    | reach ->
                        eprintfn "%s" headline

                        match reach with
                        | ReachedAFailure suites ->
                            eprintfn "  it reaches a failing test: %s" (String.concat ", " suites)
                        | ReachedNoFailure missed ->
                            eprintfn "  it reaches none of the failing tests"

                            for failure in missed do
                                let cause =
                                    match failure.Cause with
                                    | ProjectNotSelected -> "project was not selected"
                                    | ClassNotInFilter -> "class was not in the generated filter"
                                    | UnknownMissCause token -> $"cause '%s{token}'"

                                eprintfn "  missed: %s :: %s — %s" failure.Project failure.Class cause
                        | NoFailuresToReach -> eprintfn "  no test failed, so there was nothing to reach"
                        | ReachUnknown _ -> ()

                        match report.Recall with
                        | FailureRecallMeasured(reached, total, threshold, acceptable) ->
                            let verdict = if acceptable then "at or above it" else "below it"

                            eprintfn
                                "  failure recall: %d of %d reached (threshold %.0f%%, %s)"
                                reached
                                total
                                (threshold * 100.0)
                                verdict
                        | FailureRecallNotMeasurable why -> eprintfn "  failure recall not measurable: %s" why

                        0)

        [ FsHotWatch.TestPrune.TestPruneReplies.RunSchema, run
          FsHotWatch.TestPrune.TestPruneReplies.SetScopeSchema, setScope
          FsHotWatch.TestPrune.TestPruneReplies.AffectedTestsSchema, affectedTests
          FsHotWatch.TestPrune.TestPruneReplies.ChangedFilesSchema, changedFiles
          FsHotWatch.TestPrune.TestPruneReplies.FlakyTestsSchema, flakyTests
          FsHotWatch.TestPrune.TestPruneReplies.TestScopeSchema, testScope
          FsHotWatch.TestPrune.TestPruneReplies.CheckReachSchema, checkReach ]

    let private renderers: Map<string, string -> Render option> =
        Map.ofList (build @ lint @ format @ fileCommand @ coverage @ analyzers @ testPrune)

    /// The renderer for a `payload` of schema `id`; `None` for a schema this build does not
    /// know, or a payload it does not describe.
    let render (id: string) (payload: string) : Render option =
        Map.tryFind id renderers |> Option.bind (fun parse -> parse payload)

/// Render a command reply the daemon tagged (`Ipc.CommandReply`).
let renderCommandReply
    (mode: ProgressRenderer.RenderMode)
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (noWarnFail: bool)
    (reply: FsHotWatch.Ipc.CommandReply)
    : int =
    match reply with
    // No plugin serves the command, so nothing ran (AUTOMATION-1337).
    | FsHotWatch.Ipc.CommandReply.UnknownCommand command ->
        UI.fail (unknownCommandMessage command)
        NoVerdictExitCode
    | FsHotWatch.Ipc.CommandReply.Refused reason ->
        UI.fail reason
        1
    // A plugin declaring no schema, or a free-form one: its payload is read by its shape.
    | FsHotWatch.Ipc.CommandReply.Output(_, FsHotWatch.Plugin.ReplySchema.Raw _, payload)
    | FsHotWatch.Ipc.CommandReply.Statuses payload
    | FsHotWatch.Ipc.CommandReply.Formatted payload -> renderPayload mode renderStatuses noWarnFail payload
    | FsHotWatch.Ipc.CommandReply.Output(command, FsHotWatch.Plugin.ReplySchema.Typed id, payload) ->
        match PluginReplies.render id payload with
        | Some rendered -> rendered mode renderStatuses noWarnFail
        | None ->
            VerdictTerminal.fail
                $"the daemon answered `%s{command}` with reply schema `%s{id}`, which this fshw does not know or cannot read: the daemon is from another fshw build; `fshw stop` restarts it — no verdict"

            NoVerdictExitCode

/// Render a command-shaped RPC's reply, parsed once here. A reply this build cannot parse
/// (an untagged one, from a daemon of another fshw build) is no verdict, said as such.
let renderIpcResult
    (mode: ProgressRenderer.RenderMode)
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (noWarnFail: bool)
    (result: string)
    : int =
    match FsHotWatch.Ipc.CommandReply.parse result with
    | FsHotWatch.Ipc.ReplyReading.Tagged reply -> renderCommandReply mode renderStatuses noWarnFail reply
    | FsHotWatch.Ipc.ReplyReading.Unrecognised _ ->
        VerdictTerminal.fail FsHotWatch.Ipc.CommandReply.untaggedMessage
        NoVerdictExitCode

/// Render live plugin-status progress until `isSettled` reports the host has
/// reached its authoritative verdict. Pure of the scan trigger — the caller
/// decides whether/when to wait for a scan first.
///
/// SOUNDNESS: the loop termination is `isSettled`, NOT a predicate over the status map.
/// Such a predicate treats `Idle` as quiescent and never consults the host's
/// inflight/busy state, so it concludes "settled" while a downstream plugin
/// (test-prune) still has a `BuildCompleted` event queued in its mailbox (status
/// observably `Idle`, handler not yet run) or while it is mid-run with a non-empty
/// pending-verification queue — which exits 0 having computed N affected tests BEFORE
/// the test-prune run's verdict was captured. The authoritative settle is the daemon's
/// `WaitForComplete` RPC (`waitForVerdict`, which rests only when the host owns no work
/// AND something has earned evidence for the current project model), so `isSettled` is
/// wired to that RPC's completion. The status reads here are for RENDERING ONLY and never
/// decide the verdict.
///
/// The clock, the pause between readings, the line sink and the interactive switch are
/// the caller's, so the reporting of a long wait is testable without one.
let internal pollUntilSettledWith
    (now: unit -> DateTime)
    (pause: unit -> unit)
    (report: string -> unit)
    (interactive: bool)
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (getStatus: unit -> string)
    (isSettled: unit -> bool)
    : unit =
    let mutable prevLineCount = 0
    let mutable prevRendered = ""
    let mutable allDone = false
    // A non-interactive reader has no redraw: it hears what the wait is on at an interval
    // instead, or it hears nothing for the whole settle (AUTOMATION-1370).
    let mutable ticker = SettleHeartbeat.Ticker.start (now ())

    if not interactive then
        report SettleHeartbeat.settlingLabel

    while not allDone do
        let statusJson = getStatus ()

        // RENDERING ONLY (see the soundness note above): an unreadable status payload
        // renders as nothing here and decides nothing. The verdict is settled by
        // `isSettled` and graded from `getErrors`, both of which fail closed on their own.
        let parsed = parsePluginStatuses statusJson |> Result.defaultValue Map.empty

        if not interactive then
            let due, next =
                SettleHeartbeat.Ticker.tick SettleHeartbeat.interval (now ()) parsed ticker

            ticker <- next
            due |> Option.iter report

        if interactive then
            let lines = renderStatuses parsed
            let progress = String.concat "\n" lines

            if progress <> prevRendered then
                if prevLineCount > 0 then
                    for _ in 1..prevLineCount do
                        Console.Error.Write("\x1b[A\x1b[2K")

                eprintfn "%s" progress
                prevLineCount <- List.length lines
                prevRendered <- progress

        // Authoritative termination: the daemon's sound verdict, NOT the
        // Idle-tolerant status map. See the soundness note above.
        allDone <- isSettled ()

        if not allDone then
            pause ()

    if interactive && prevLineCount > 0 then
        for _ in 1..prevLineCount do
            Console.Error.Write("\x1b[A\x1b[2K")

let private pollUntilSettled
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (getStatus: unit -> string)
    (isSettled: unit -> bool)
    : unit =
    pollUntilSettledWith
        FsHotWatch.HostClock.system.WallNow
        (fun () -> Thread.Sleep(200))
        SettleHeartbeat.emitLine
        UI.isInteractive
        renderStatuses
        getStatus
        isSettled

/// True when `ex` (walking its inner-exception chain) indicates the daemon shut down or
/// the IPC pipe dropped WHILE a `WaitForComplete` verdict wait was in flight — as opposed
/// to a genuine plugin verdict, which comes back as a normal status payload, never a
/// fault. Matches StreamJsonRpc's connection-loss exception (by type-name substring, so
/// no compile-time dependency on the transport assembly), a raw pipe teardown, and the
/// daemon's graceful-shutdown sentinel propagated back as a remote invocation error.
///
/// Used to turn a mid-wait teardown into a diagnostic exit 2 ("no verdict was produced")
/// instead of an opaque crash: the waiting client must never see a silent drop.
let rec isDaemonShutdownDuringWait (ex: exn) : bool =
    match ex with
    | null -> false
    | _ ->
        let typeName = ex.GetType().FullName
        let msg = ex.Message

        typeName.Contains("ConnectionLost", StringComparison.Ordinal)
        || (ex :? System.IO.EndOfStreamException)
        || (ex :? System.IO.IOException)
        || (ex :? System.ObjectDisposedException)
        || (not (isNull msg)
            && msg.Contains("daemon shutting down", StringComparison.Ordinal))
        || (not (isNull ex.InnerException) && isDaemonShutdownDuringWait ex.InnerException)

/// True when `ex` (walking its inner-exception chain) is the daemon's
/// verdict-wait deadline breach — the `TimeoutException` raised by
/// `waitForAllTerminalCore` once `WaitForComplete` overruns its hard bound
/// (`FSHW_VERDICT_DEADLINE_SEC`, default 60 min). Matched by the stable
/// "WaitForComplete timed out" message substring because the exception crosses
/// the RPC boundary as a transport-level remote-invocation error, not as a
/// typed `TimeoutException`. Distinct from `isDaemonShutdownDuringWait`: this
/// is the daemon SAYING a plugin is wedged, not the daemon going away.
let rec isVerdictWaitTimeout (ex: exn) : bool =
    match ex with
    | null -> false
    | _ ->
        (not (isNull ex.Message)
         && ex.Message.Contains("WaitForComplete timed out", StringComparison.Ordinal))
        || (not (isNull ex.InnerException) && isVerdictWaitTimeout ex.InnerException)

/// The daemon's words when `ex` (walking its inner-exception chain) is a wait that gave up at
/// its limit (`WaitGaveUpException`): they name the wait and the limit. Recognised by type,
/// which across the RPC boundary is the remote payload's `TypeName`.
let rec (|WaitGaveUp|_|) (ex: exn) : string option =
    match ex with
    | null -> None
    | :? FsHotWatch.Ipc.WaitGaveUpException -> Some ex.Message
    | :? StreamJsonRpc.RemoteInvocationException as remote ->
        match remote.DeserializedErrorData with
        | :? StreamJsonRpc.Protocol.CommonErrorData as data when
            data.TypeName = typeof<FsHotWatch.Ipc.WaitGaveUpException>.FullName
            ->
            Some data.Message
        | _ -> (|WaitGaveUp|_|) ex.InnerException
    | _ -> (|WaitGaveUp|_|) ex.InnerException

/// True when `ex` (walking its inner-exception chain) is memory exhaustion — in THIS
/// process or in the daemon.
///
/// Matched by TYPE, never by message text: `OutOfMemoryException`'s message is a
/// localized framework resource string, and a predicate that decides a merge gate's
/// exit code on a substring of it answers differently in another locale. A fault raised
/// on the daemon crosses the wire as `RemoteInvocationException` — never as the
/// daemon's own exception type — so the remote error payload's `TypeName` is the
/// evidence on that side, exactly as `Program.remoteFaultDetails` reads it.
///
/// `OverflowException` counts: System.Text.Json's UTF-8 transcoder raises it, not an
/// OOM, when one string token is too large to encode. Both are the same fact — a
/// payload nobody can build — and both used to reach a caller as a bare exit 2.
let rec isMemoryExhaustion (ex: exn) : bool =
    match ex with
    | null -> false
    | :? OutOfMemoryException
    | :? OverflowException -> true
    | :? StreamJsonRpc.RemoteInvocationException as remote ->
        let rec namesMemoryFault (data: StreamJsonRpc.Protocol.CommonErrorData) =
            not (isNull data)
            && (data.TypeName = "System.OutOfMemoryException"
                || data.TypeName = "System.OverflowException"
                || namesMemoryFault data.Inner)

        (match remote.DeserializedErrorData with
         | :? StreamJsonRpc.Protocol.CommonErrorData as data -> namesMemoryFault data
         | _ -> false)
        || (not (isNull ex.InnerException) && isMemoryExhaustion ex.InnerException)
    | _ -> not (isNull ex.InnerException) && isMemoryExhaustion ex.InnerException

/// The tree a check had just finished verifying, captured by the TRANSPORT at the
/// instant it settled.
///
/// Deliberately NOT computed inside `publishVerdict`. Everything
/// between settling and publishing — reading diagnostics, reading the test scope,
/// rendering the summary, converging — runs against a LIVE working tree, so a
/// publisher that hashes on entry takes BOTH of its snapshots after that window and
/// sees one consistent post-move tree. The move it exists to catch is invisible to it,
/// and it publishes green over a tree nobody checked. The comparison is only sound if
/// one side of it was taken where the verifying stopped.
type internal SettledTree =
    /// The content address of the tree at the moment the check settled — the tree this
    /// verdict is about to make a claim about.
    | VerifiedTree of FsHotWatch.TreeHash.Tree
    /// The check aborted before it ever settled (a wedged plugin, a daemon that went
    /// away mid-wait). There is no verified tree, so there is nothing for a
    /// publication-time tree to be compared WITH. Stated, rather than faked with a hash
    /// taken now — which would make the comparison vacuously pass and read as "the tree
    /// held still" over a check that never ran.
    | NeverSettled

module internal SettledTree =
    /// Capture the tree the check has just finished verifying. Call this AT the settle
    /// boundary — where `WaitForComplete` returns on the daemon path, where the
    /// in-process scan returns on the `--run-once` one — and nowhere later.
    let capture (repoRoot: string) (excludePatterns: string list) : SettledTree =
        VerifiedTree(FsHotWatch.TreeHash.compute repoRoot excludePatterns)

let internal priorVerdictToPreserve
    (outcome: CheckVerdict.CheckOutcome)
    (currentTreeHash: string)
    (currentTreeHashAlgorithm: string)
    (priorConfirmation: unit -> Verdict.PriorConfirmation)
    : Verdict.Verdict option =
    match outcome with
    | CheckVerdict.CheckOutcome.UnearnedScope(NoTestsRun _) ->
        match priorConfirmation () with
        | Verdict.PriorConfirmation.StillApplies(prior, _) when
            prior.TreeHash = currentTreeHash
            && prior.TreeHashAlgorithm = currentTreeHashAlgorithm
            ->
            Some prior
        | Verdict.PriorConfirmation.StillApplies _
        | Verdict.PriorConfirmation.MustEarn -> None
    | _ -> None

/// Executed test evidence, keyed to the tree it was earned on.
///
/// The representation is PRIVATE: the only constructor is `TestRunEvidence.ofExecuted`,
/// which refuses a report with no run id or with a scope that executed nothing. So a
/// value of this type IS the claim "a run with this id executed this scope on this
/// tree" — a retained store of it cannot hold an unbound placeholder, and the fold
/// over it has no arm that could write one.
type internal QualifyingEvidence =
    private
        { Report: TestRunReport
          TreeHash: string }

module internal QualifyingEvidence =
    let report (evidence: QualifyingEvidence) : TestRunReport = evidence.Report
    let treeHash (evidence: QualifyingEvidence) : string = evidence.TreeHash

    let internal coversFullSuite (evidence: QualifyingEvidence) =
        match evidence.Report.Scope with
        | FullSuite _ -> true
        | _ -> false

/// What ONE reading of the daemon's `test-scope` says about the
/// evidence a check has retained so far. Classified BEFORE it is folded, so the fold
/// is total over four named cases instead of a wildcard that wipes.
[<RequireQualifiedAccess>]
type internal ReadKind =
    /// A run id and a non-empty executed scope on the settled tree. Replaces what is
    /// retained — except that a filtered run cannot downgrade same-tree full-suite
    /// evidence (`reconcile`).
    | Executed of QualifyingEvidence
    /// A quiet read on the tree the retained evidence was earned on: the daemon ran
    /// nothing because the change was already verified, or reported no scope and no
    /// run at all. Neither adds nor takes away; the retained evidence stands.
    | QuietSameTree of retained: QualifyingEvidence
    /// A read that disqualifies whatever was retained: the daemon says the changes are
    /// uncovered, the scope could not be read, the tree moved, or the check never
    /// settled. `current` is reported and the store is cleared.
    | Disqualifying of TestScope
    /// A mid-run read (`kind: "running"` or `"settling"`). It says nothing about what ran and nothing
    /// about the tree, so it neither composes nor wipes: `current` is reported, the
    /// store is kept for the settled read that follows.
    | InFlight

module internal TestRunEvidence =
    let private executedScope (report: TestRunReport) =
        match report.RunId, report.Scope with
        | None, _ -> false
        | Some _, FullSuite _ -> true
        | Some _, ImpactFiltered(ran, total) -> ran > 0 && total > 0 && ran <= total
        | Some _, NoTestsRun _
        | Some _, ScopeUnknown
        | Some _, ScopeUnreadable _ -> false

    /// The ONLY constructor of `QualifyingEvidence`: a run id AND an executed scope,
    /// on a tree the check has verified.
    let ofExecuted (settledTree: SettledTree) (report: TestRunReport) : QualifyingEvidence option =
        match settledTree with
        | VerifiedTree tree when executedScope report ->
            Some
                { Report = report
                  TreeHash = tree.Hash }
        | VerifiedTree _
        | NeverSettled -> None

    let private sameTree (settledTree: SettledTree) (evidence: QualifyingEvidence) =
        match settledTree with
        | VerifiedTree tree -> String.Equals(evidence.TreeHash, tree.Hash, StringComparison.Ordinal)
        | NeverSettled -> false

    let classify (settledTree: SettledTree) (current: TestRunReport) (retained: QualifyingEvidence option) : ReadKind =
        match ofExecuted settledTree current with
        | Some evidence -> ReadKind.Executed evidence
        | None ->
            match current.Scope, current.RunId, retained with
            | ScopeUnknown, _, _ -> ReadKind.InFlight
            | NoTestsRun(NoTestsReason.AlreadyVerified | NoTestsReason.Unstated), None, Some evidence when
                sameTree settledTree evidence
                ->
                ReadKind.QuietSameTree evidence
            | scope, _, _ -> ReadKind.Disqualifying scope

    /// The runs THIS CHECK is accountable for, folded from one reading
    /// of the daemon.
    ///
    /// Both ends are DECLARED. `baseline` is the session ledger the driver read from the
    /// daemon BEFORE its scan, so a run belonging to an earlier check cannot be adopted
    /// by this one; `report.SessionRuns` is the same ledger as it stands now. Everything
    /// the daemon has completed since the baseline was taken belongs to this check —
    /// including the batches nobody watched go by, which is the whole difficulty: a run
    /// the CLI never happened to observe is exactly the one a reader later fails to find
    /// their tests in.
    ///
    /// Oldest first, so the list reads in the order the batches ran, and `distinct`, so
    /// re-reading the daemon cannot double-count. A daemon that predates the ledger
    /// sends nothing, and then the only run this can name is the one it observed — which
    /// is today's behaviour exactly, never worse.
    ///
    /// `None` is NO BASELINE — the driver could not take one — and is NOT an empty
    /// baseline. An empty one is the positive claim "the daemon had run nothing", which a
    /// fresh in-process host can make; treating a failed read as that claim would hand
    /// this check every run an earlier one left in the ledger. Unknown therefore falls
    /// back to attributing only what this check OBSERVED, which under-reports rather
    /// than over-claims.
    let attribute (baseline: Set<Guid> option) (soFar: Guid list) (report: TestRunReport) : Guid list =
        let newlyRun =
            match baseline with
            | None -> Option.toList report.RunId
            | Some known ->
                (List.rev report.SessionRuns) @ Option.toList report.RunId
                |> List.filter (fun id -> not (known.Contains id))

        soFar @ newlyRun |> List.distinct

    /// Fold one reading into the retained store. Returns the report the verdict is
    /// graded from and the store as it stands after the read.
    ///
    /// Before this, the fold ended in `| _ -> current, None`: a same-tree
    /// `NoTestsRun Unstated`, a mid-run `ScopeUnknown` read, or any read the arms above
    /// it did not name, wiped the executed evidence an earlier read of the same check
    /// had retained — and the verdict then graded a run that executed nothing (exit 3)
    /// over a tree this very check had tested. Now only `Disqualifying` clears.
    let reconcile
        (settledTree: SettledTree)
        (current: TestRunReport)
        (retained: QualifyingEvidence option)
        : TestRunReport * QualifyingEvidence option =
        match classify settledTree current retained with
        | ReadKind.Executed evidence ->
            match retained with
            | Some prior when
                sameTree settledTree prior
                && QualifyingEvidence.coversFullSuite prior
                && not (QualifyingEvidence.coversFullSuite evidence)
                ->
                prior.Report, retained
            | _ -> evidence.Report, Some evidence
        | ReadKind.QuietSameTree evidence -> evidence.Report, retained
        | ReadKind.InFlight -> current, retained
        | ReadKind.Disqualifying _ -> current, None

/// One line per verdict read: the run the `test-scope` reply graded and the evidence that
/// reply held for it, beside the receipt ledger the diagnostics reply held. A receipt
/// refusal names only what was missing; this line is what each of the two reads saw.
let internal describeReceiptReads (run: TestRunReport) (evidence: IpcParsing.DaemonEvidence) : string =
    let receiptText (receipt: IpcParsing.ModelReceipt) =
        let runText =
            match receipt.RunId with
            | Some runId -> "run " + runId.ToString("N")
            | None -> "analysis"

        match receipt.Refusals with
        | [] -> $"%s{runText} at generation %d{receipt.Generation}"
        | refusals ->
            let refusing = String.concat "; " refusals
            $"%s{runText} at generation %d{receipt.Generation}, refusing: %s{refusing}"

    let graded =
        match run.RunId with
        | Some runId -> "run " + runId.ToString("N")
        | None -> "no run"

    let gradedEvidence =
        match run.GradedEvidence with
        | IpcParsing.GradedEvidenceReading.NotReported -> "not sent"
        | IpcParsing.GradedEvidenceReading.Reported None -> "none held"
        | IpcParsing.GradedEvidenceReading.Reported(Some receipt) -> receiptText receipt

    let ledger =
        match evidence with
        | IpcParsing.DaemonEvidence.NotServed -> "not served"
        | IpcParsing.DaemonEvidence.Served(_, IpcParsing.ReceiptLedger.NotOffered) -> "not offered"
        | IpcParsing.DaemonEvidence.Served(_, IpcParsing.ReceiptLedger.Offered []) -> "empty"
        | IpcParsing.DaemonEvidence.Served(_, IpcParsing.ReceiptLedger.Offered receipts) ->
            receipts |> List.map receiptText |> String.concat "; "

    $"test-scope graded %s{graded} (evidence in that reply: %s{gradedEvidence}); diagnostics receipt ledger: %s{ledger}"

/// Put on record what `v` says of the run it grades (`GradedRun`, FSHW-204), for each project
/// whose key the daemon computed for this verdict. Nothing is filed for a verdict that grades no
/// run, or whose reading held no keys: without a record, `confirm --from-records` runs the
/// project.
let private fileGrading (repoRoot: string) (runReport: TestRunReport) (v: Verdict.Verdict) : unit =
    match runReport.RunId, runReport.OutcomeKeys with
    | Some runId, Some fullKeys ->
        let said =
            match v.Outcome with
            | Verdict.Green _ -> FsHotWatch.OutcomeStore.Outcome.Pass
            | Verdict.Red
            | Verdict.Incomplete _
            | Verdict.ModelUnavailable _ -> FsHotWatch.OutcomeStore.Outcome.Fail

        FsHotWatch.TestPrune.GradedRun.file
            (FsHotWatch.OutcomeStore.openFor repoRoot (FsHotWatch.Logging.debug "verdict"))
            { RunId = runId.ToString("N")
              Binary = FsHotWatch.ContentHash.ofText FsHotWatch.CheckCache.producerIdentity }
            (System.IO.Path.GetFullPath repoRoot)
            DateTimeOffset.UtcNow
            said
            fullKeys
    | None, _
    | _, None -> ()

/// Publish the run's verdict as `.fshw/verdict.json` and — when a MACHINE is reading
/// (stdout not a TTY) — print the steering block that names it. The file and the exit
/// code are two renderings of ONE `CheckOutcome`, never a second computation.
///
/// TREE HASH: compared against `settledTree`, the tree the caller captured when its
/// check settled, using a second hash taken immediately before the write. If the two
/// differ, the working tree moved underneath the verdict while it was being produced,
/// and the honest answer is `incomplete`, not a green over a tree nobody checked.
///
/// Best-effort by design: a repo whose `.fshw/` cannot be written must still get
/// its exit code. The verdict is an additional surface, never a new way to fail.
let internal publishVerdictWithReason
    // The invocation this verdict belongs to: the id it is stamped
    // with (so the wrapping CLI can attach ITS evidence to THIS file and no other) and
    // the origin every interval below is measured from.
    (invocation: Verdict.Invocation)
    (repoRoot: string)
    (excludePatterns: string list)
    (checkMode: CheckVerdict.CheckMode)
    (noWarnFail: bool)
    (runReport: TestRunReport)
    // The check-vs-confirm sample this run can offer: an EXECUTED reading
    // when `confirm` escalated away from an impact-scoped run, a PROJECTION through the
    // retained selection when it did not have to (the common case in CI), or nothing at
    // all — which is a FACT the verdict states, not a silence.
    (checkScoped: Verdict.CheckScopedEvidence)
    (statuses: Map<string, ParsedPluginStatus>)
    // Wall-time attribution rework. The daemon's phase ledger — where ITS wall time went,
    // including the plugin runs this check waited on and a later re-run superseded.
    (daemonEvidence: IpcParsing.DaemonEvidence)
    // The failing ledger diagnostics the exit code was computed from —
    // including the ones no plugin owns (`fcs`), which is the whole point: a `confirm`
    // returned exit 1 with every plugin `ok` and 9,064 tests passed, and the file it
    // wrote named nothing at all.
    (redCauses: Verdict.RedCause list)
    // The project model `outcome` was computed against, from the SAME
    // reading as `statuses` and `redCauses`. The verdict records it, and refuses a green
    // beside anything but an available one.
    (projectModel: IpcParsing.ProjectModelReading)
    // The tree the CALLER was verifying, captured at its settle
    // boundary. Required, not derived: see `SettledTree` — a tree hashed here is
    // hashed too late to catch a move, because the move happens between settling and
    // publishing and both of a publisher's own snapshots fall on the far side of it.
    (settledTree: SettledTree)
    (outcome: CheckVerdict.CheckOutcome)
    (terminalIncompleteReason: string option)
    // RETURNS the exit code it wrote, so the caller cannot compute a
    // second one. The tree-moved downgrade below is decided HERE — it needs the two
    // hashes taken around the write — so a caller re-deriving the code from `outcome`
    // misses exactly the case the double-hash exists to catch: the file said
    // `incomplete`/2 and the process returned 0, which is what CI reads.
    : int =
    // The exit code this function has DECIDED so far. It starts as the caller's own and
    // is replaced the moment a downgrade below is decided, so a write that fails after
    // that point still returns the downgrade instead of the caller's clean code.
    let mutable decidedExitCode = CheckVerdict.exitCode outcome

    try
        // EVERY batch this check has evidence from, not just the one the
        // daemon's receipt names — see `Verdict.runSuites`.
        let runs = Verdict.runSuites repoRoot runReport
        let plugins = Verdict.pluginVerdicts (not noWarnFail) (DateTime.UtcNow) statuses
        let atWrite = FsHotWatch.TreeHash.compute repoRoot excludePatterns

        // A green needs the graded run's receipt for the CURRENT model: the run the
        // verdict is graded from must have earned evidence under the generation this
        // reading was taken against, with nothing left refusing it. An analysis-only
        // daemon names no run, so its own receipt carries no run id. A daemon that serves
        // no receipts at all is a build older than this rule; the other refusals still
        // apply to it, and this one cannot speak about evidence it was never sent.
        let receiptRefusal () : string option =
            match IpcParsing.ProjectModelReading.available projectModel, daemonEvidence with
            | None, _
            | _, IpcParsing.DaemonEvidence.NotServed
            | _, IpcParsing.DaemonEvidence.Served(_, IpcParsing.ReceiptLedger.NotOffered) -> None
            | Some model, IpcParsing.DaemonEvidence.Served(_, IpcParsing.ReceiptLedger.Offered ledger) ->
                // The graded run's evidence from the reply that named the run, when the
                // daemon sends it: one snapshot of one plugin state. The diagnostics
                // ledger is a second reply, and a completion that lands between the two
                // left the verdict grading one run against evidence naming another.
                let receipts, holder =
                    match runReport.RunId, runReport.GradedEvidence with
                    | Some _, IpcParsing.GradedEvidenceReading.Reported held ->
                        Option.toList held, "the test-scope reply that graded it holds"
                    | _ -> ledger, "the daemon holds"

                let describe =
                    match runReport.RunId with
                    | Some graded ->
                        let runId = graded.ToString("N")
                        $"the graded run %s{runId}"
                    | None -> "an analysis-only daemon"

                let forThisRun (receipt: IpcParsing.ModelReceipt) =
                    receipt.Generation = model.Generation
                    && match runReport.RunId with
                       | Some graded -> receipt.RunId = Some graded
                       | None -> receipt.RunId.IsNone

                // What the daemon DID hold, so the refusal alone tells a run the evidence no
                // longer names apart from a model that moved after the run earned it.
                let held =
                    match receipts with
                    | [] -> $"%s{holder} no receipt"
                    | receipts ->
                        receipts
                        |> List.map (fun receipt ->
                            let run =
                                match receipt.RunId with
                                | Some runId -> "run " + runId.ToString("N")
                                | None -> "analysis"

                            $"%s{run} at generation %d{receipt.Generation}")
                        |> String.concat "; "
                        |> sprintf "%s: %s" holder

                match receipts |> List.filter forThisRun with
                | [] ->
                    Some
                        $"no evidence receipt for %s{describe} at project model generation %d{model.Generation} — nothing vouches for this green (%s{held})"
                | matching ->
                    let refusals = matching |> List.collect (fun receipt -> receipt.Refusals)

                    if List.isEmpty refusals then
                        None
                    else
                        // The refusals are what that run found when it completed. Say so,
                        // and say what re-grades it: a narrower `check` replaces this
                        // receipt only once it reruns what failed, and `confirm` re-grades
                        // the whole suite in one run.
                        Some(
                            $"the evidence receipt for %s{describe} refuses a green (as of that run): "
                            + String.concat "; " (List.distinct refusals)
                            + " — fix and rerun what failed with `fshw check`, or run `fshw confirm` to re-grade the whole suite"
                        )

        // A downgrade decided HERE is the whole reason for the exit code, and the WHAT
        // FAILED block collects its causes from the verdict — the plugins, the suites and
        // `redCauses`. A downgrade that reaches none of the three renders as `UNEXPLAINED
        // exit 2 with no failing plugin, no failing suite and no failing diagnostic — do
        // NOT read this as a pass`, which is what the cold-tree CI run printed a screen
        // below the refusal it had just named. The sentence is worse than useless there:
        // it tells the reader the report has no answer while the answer is on the screen.
        // Recorded as a cause, the block names it.
        //
        // `<evidence>` is a source, not a path — the same shape as the `<build>` the
        // ledger already carries — so `RedCauseKind` classifies it `AboutThisTree` and the
        // stale-daemon advice stays off it: a refusal IS about this tree.
        let downgradeCause (source: string) (reason: string) : Verdict.RedCause =
            { Source = source
              File = "<evidence>"
              Severity = "error"
              Message =
                Verdict.RedCauseMessage.ofLedger (DaemonConfig.DaemonLog.forRepo repoRoot) source "<evidence>" reason
              Kind = Verdict.AboutThisTree }

        let verdictOutcome, exitCode, downgradeCauses =
            match terminalIncompleteReason, settledTree with
            // A terminal infrastructure failure is already the answer. Preserve its
            // exact diagnosis in the machine-readable verdict instead of rounding it
            // down to the generic "coverage could not be confirmed" sentence that
            // sent away from the project-loader failure.
            | _, VerifiedTree settled when settled.Hash <> atWrite.Hash ->
                let reason =
                    "the working tree changed while the verdict was being produced — nothing is claimed about it"

                // Said out loud as well as recorded, for the same reason the receipt
                // refusal below is: the caller explains the outcome it HANDED IN, which is
                // clean, so an operator otherwise saw exit 2 and no sentence anywhere but
                // in the file.
                VerdictTerminal.fail reason

                Verdict.Incomplete reason,
                CheckVerdict.exitCode (CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed),
                [ downgradeCause "tree" reason ]
            // Handed in, not decided here: a terminal infrastructure failure arrives with
            // its own diagnosis and its caller's reporting. This function does not add a
            // cause it did not find.
            | Some reason, _ ->
                Verdict.Incomplete reason,
                CheckVerdict.exitCode (CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed),
                []
            // A tree that held still — and, on the abort paths, a check that never
            // settled at all. `NeverSettled` cannot be what makes a verdict incomplete:
            // the abort already did, and both callers that reach here hand in an
            // `Incomplete`. Re-deciding it from a comparison with no left-hand side
            // would invent an answer rather than read one.
            | None, VerifiedTree _
            | None, NeverSettled ->
                match outcome, receiptRefusal () with
                // Everything else about this reading is clean, and no receipt earned it.
                // Said out loud as well as recorded: the caller explains `Clean` by
                // printing nothing, so without this an operator sees exit 2 and no reason.
                | CheckVerdict.CheckOutcome.Clean _, Some reason ->
                    VerdictTerminal.fail reason

                    Verdict.Incomplete reason,
                    CheckVerdict.exitCode (CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed),
                    [ downgradeCause "receipt" reason ]
                | _ ->
                    Verdict.outcomeOfCheck (DaemonConfig.DaemonLog.forRepo repoRoot) outcome,
                    CheckVerdict.exitCode outcome,
                    []

        decidedExitCode <- exitCode

        let command = Verdict.Command.ofCheckMode checkMode

        // `confirm` escalates a filtered scope to a forced full run and
        // never accepts the filtered one — but when that forced run does not COMPLETE (a
        // build that failed, so its tests never ran), the daemon's `test-scope` still
        // answers with the PRE-escalation coverage: the scope is a projection of
        // `LastCoverage` (`TestPrunePlugin`) and no later run finished to move it.
        // Recorded verbatim that produced `command: confirm, scope: {kind: "filtered",
        // 5/6}`, which reads cold as "confirm settled for 5 of 6 projects" — the opposite
        // of what confirm did.
        //
        // Only the RECORD is corrected. `verdictOutcome` and `exitCode` are untouched: a
        // confirm that hit compile errors is a RED and must stay one, or a deploy preflight
        // would read "retry" over a tree that is broken and stop nothing.
        let runReport =
            { runReport with
                Scope = Verdict.scopeToRecord command runReport.Scope }

        // Classified against `verdictOutcome` — the outcome this verdict
        // RECORDS, including the tree-moved-underneath downgrade above, because that is the
        // answer `confirm` actually earned and therefore the only one worth comparing with.
        //
        // `check` gets `notRecorded`, not a classification of `None`: it never escalates,
        // so it never had a second reading, and saying "nothing to compare" of a command
        // that never compares would be a fact about the verb, not about this run.
        let comparison =
            match command with
            | Verdict.Check -> Verdict.CheckComparison.notRecorded
            | Verdict.Confirm -> Verdict.comparisonOf checkScoped runReport verdictOutcome statuses redCauses

        // `create` REFUSES a green carrying a failing plugin. It cannot fire from here —
        // `outcome` is computed by `CheckVerdict.verdict` from the very statuses
        // `pluginVerdicts` renders — but if the two ever drift apart, fshw stops rather
        // than stamping the contradiction on disk.
        // The declared gaps in this run's scope, re-read from
        // `.fshw.json` HERE rather than plumbed down from the config load.
        //
        // Deliberate, and safe for the same reason the tree hash is taken twice
        // around this write: `.fshw.json` is part of the hashed tree, so a config
        // edit between the load and this read moves `atWrite` and downgrades the
        // verdict to `incomplete` — the file cannot record exclusions from a
        // config the run was not governed by and still claim a green.
        //
        // Failing to read them is NOT an empty list: `[]` is the positive claim
        // "nothing was excluded", and a config we could not parse has not
        // established that. `readExclusions` returns `None` there, and the verdict
        // says it does not know.
        let excluded = SolutionScope.readExclusions repoRoot

        // Where the wall time went. Every interval is placed against the
        // ONE origin the invocation captured before any hook ran, and refused — by name —
        // when it falls outside the invocation: a plugin run or a `tests.beforeRun` step
        // from an EARLIER run (a warm daemon that had nothing to re-run) is not work this
        // invocation did, and a cache replay did no work at all. What cannot be placed
        // is reported as an incompleteness reason, separately from the percentage the
        // placed spans explain.
        let observedSoFar = Verdict.Invocation.elapsedMs invocation

        let hooks, hookSpans, hookReasons =
            DaemonConfig.HookTimings.read repoRoot runReport.RunId
            |> List.fold
                (fun (hooks, spans, reasons) timing ->
                    let scope = "tests.beforeRun"

                    match
                        Verdict.TimingSpan.ofWallClock
                            invocation
                            observedSoFar
                            scope
                            timing.StartedAtUtc
                            (TimeSpan.FromMilliseconds(float timing.ElapsedMs))
                            (Some timing.Command)
                    with
                    // `Result.` qualified: `ErrorLedger` is open here and its `Error`
                    // severity case shadows the result constructor.
                    | Result.Ok span ->
                        let hook: Verdict.HookVerdict =
                            { Scope = scope
                              StepIndex = timing.StepIndex
                              StepCount = timing.StepCount
                              Command = timing.Command
                              ElapsedMs = timing.ElapsedMs
                              Outcome = timing.Outcome }

                        hook :: hooks, span :: spans, reasons
                    | Result.Error reason -> hooks, spans, reason :: reasons)
                ([], [], [])
            |> fun (hooks, spans, reasons) -> List.rev hooks, List.rev spans, List.rev reasons

        // (wall-time attribution rework) The daemon's own phases — startup, discovery, the scan `WaitForScan`
        // blocked on, change batches — and EVERY plugin `Running` interval, clipped to
        // this invocation. A served ledger already carries each plugin's runs, the
        // superseded ones included, so the `lastRun` records are the fallback for a
        // daemon that serves none. Nothing here is refused by name: an interval that
        // fell outside the invocation is history, and what the placed intervals fail
        // to explain surfaces as the derived coverage gap, not as a silence.
        let daemonSpans =
            match daemonEvidence with
            | IpcParsing.DaemonEvidence.Served(phases, _) ->
                phases
                |> List.choose (Verdict.TimingSpan.ofDaemonPhase invocation observedSoFar)
            | IpcParsing.DaemonEvidence.NotServed ->
                statuses
                |> Map.toList
                |> List.choose (fun (name, parsed) ->
                    parsed.LastRun
                    |> Option.bind (Verdict.TimingSpan.ofPluginRun invocation observedSoFar name))

        let attribution: Verdict.Attribution =
            { Hooks = hooks
              TimingSpans = hookSpans @ daemonSpans
              // A terminal failure ended the run before its timing could be complete,
              // and says so here as well as in `outcome` — the two questions are read
              // by different consumers. Completeness itself is DERIVED from the spans
              // (`Attribution.incompleteReasons`); this list holds only what was refused.
              RefusedEvidence =
                hookReasons
                @ Option.toList terminalIncompleteReason
                @ Verdict.Invocation.timingReasons invocation
              ObservedElapsedMs = Some observedSoFar
              InvocationId = Some invocation.Id }

        let v =
            Verdict.create
                command
                runReport
                atWrite
                excluded
                verdictOutcome
                exitCode
                plugins
                runs
                comparison
                // The ledger's failing diagnostics AND the downgrade this function
                // decided. `comparison` above deliberately keeps the ledger's list alone:
                // it classifies what the two RUNS found, and a refusal is a fact about the
                // evidence, not a finding either run made.
                (redCauses @ downgradeCauses)
                projectModel
                (Verdict.classTestsOf repoRoot)
            |> Verdict.withAttribution attribution
            // Each timeout red points at its project's insights (AUTOMATION-1300).
            |> Verdict.withTimedOut (Verdict.timedOutInsights repoRoot runs)
            // What a re-check did for this tree, from the outcome store (a receipt outlives
            // the daemon that ran it).
            |> fun v ->
                Verdict.withSuspectRecheck
                    (FsHotWatch.SuspectRecheck.Receipt.read
                        (FsHotWatch.OutcomeStore.openFor repoRoot (FsHotWatch.Logging.debug "verdict"))
                        v.TreeHash)
                    v

        // Capture what is on disk BEFORE overwriting it. When this run executed no
        // tests, the prior verdict is the only thing that can answer the reader's
        // next question — "was this tree already verified, and by what?" — and the
        // write below destroys it. Read first, or the answer is gone.
        //
        // `Unreadable` is deliberately folded into `None`: a verdict this build
        // cannot parse must not be paraphrased into a reassuring sentence.
        let priorVerdict =
            match Verdict.read repoRoot with
            | Verdict.Reading.Found p -> Some p
            | Verdict.Reading.Missing
            | Verdict.Reading.Unreadable _ -> None

        // A settled reading that ran no tests has NO new evidence. It remains an
        // exit-3 refusal for this invocation, but it must not overwrite a full-suite
        // green that this binary already earned over this exact tree: doing so turns a
        // check that found nothing to do into evidence destruction.
        //
        // `priorConfirmation` is the one cross-process reuse gate. It checks the tree
        // hash, tree-hash algorithm and producer identity before it returns
        // `StillApplies`, so preservation cannot promote a green from another tree or
        // binary. Comparing the prior tree with `v` additionally binds it to the tree
        // this publisher is about to describe.
        let preservedPrior =
            priorVerdictToPreserve outcome v.TreeHash v.TreeHashAlgorithm (fun () ->
                Verdict.priorConfirmation repoRoot excludePatterns)

        match preservedPrior with
        | Some _ -> invocation.KeptPriorVerdict <- true
        | None ->
            Verdict.write repoRoot v
            fileGrading repoRoot runReport v

        // ADR-059 shadow mode: what the outcome store would answer for this tree, logged
        // beside what this build answered. Never throws, never touches the exit code or
        // the verdict file.
        ShadowVerdict.observe
            repoRoot
            { ShadowVerdict.ofVerdict repoRoot v with
                OutcomeKeys = runReport.OutcomeKeys |> Option.defaultValue Map.empty
                RunOrder = ShadowVerdict.runOrder runReport.RunId runReport.CheckRuns }

        if not UI.isInteractive then
            VerdictTerminal.line ""

            for line in ProgressRenderer.AgentHints.forVerdict (FsHotWatch.Ctrf.runExists repoRoot) priorVerdict v do
                VerdictTerminal.line line

        exitCode
    with
    // Nothing was written, so there is no file to agree with. Return what this function
    // had DECIDED by the time it failed, never the caller's outcome alone: a downgrade
    // decided above (the tree moved, or no receipt vouches for the green) is still the
    // answer, and dropping it turned a refused green into exit 0 whenever the write
    // failed. A verdict file we could not save is a reporting failure, not a verdict, so
    // nothing here invents a red.
    | :? System.IO.IOException as ex ->
        FsHotWatch.Logging.warn "verdict" $"could not publish %s{Verdict.RelativePath}: %s{ex.Message}"
        decidedExitCode
    | :? System.UnauthorizedAccessException as ex ->
        FsHotWatch.Logging.warn "verdict" $"could not publish %s{Verdict.RelativePath}: %s{ex.Message}"
        decidedExitCode

/// Publish the ordinary check outcome, owned by one explicit CLI invocation. This
/// stable wrapper keeps the many normal terminal paths unable to accidentally invent
/// an infrastructure diagnosis.
let internal publishVerdictForInvocation
    (invocation: Verdict.Invocation)
    (repoRoot: string)
    (excludePatterns: string list)
    (checkMode: CheckVerdict.CheckMode)
    (noWarnFail: bool)
    (runReport: TestRunReport)
    (checkScoped: Verdict.CheckScopedEvidence)
    (statuses: Map<string, ParsedPluginStatus>)
    (daemonEvidence: IpcParsing.DaemonEvidence)
    (redCauses: Verdict.RedCause list)
    (projectModel: IpcParsing.ProjectModelReading)
    (settledTree: SettledTree)
    (outcome: CheckVerdict.CheckOutcome)
    : int =
    publishVerdictWithReason
        invocation
        repoRoot
        excludePatterns
        checkMode
        noWarnFail
        runReport
        checkScoped
        statuses
        daemonEvidence
        redCauses
        projectModel
        settledTree
        outcome
        None

/// `publishVerdictForInvocation` for a publish that no CLI bracket wraps — tests and
/// embedders. Production check/confirm paths always pass their invocation through.
let internal publishVerdict
    (repoRoot: string)
    (excludePatterns: string list)
    (checkMode: CheckVerdict.CheckMode)
    (noWarnFail: bool)
    (runReport: TestRunReport)
    (checkScoped: Verdict.CheckScopedEvidence)
    (statuses: Map<string, ParsedPluginStatus>)
    (redCauses: Verdict.RedCause list)
    (projectModel: IpcParsing.ProjectModelReading)
    (settledTree: SettledTree)
    (outcome: CheckVerdict.CheckOutcome)
    : int =
    publishVerdictForInvocation
        (Verdict.Invocation.start ())
        repoRoot
        excludePatterns
        checkMode
        noWarnFail
        runReport
        checkScoped
        statuses
        IpcParsing.DaemonEvidence.NotServed
        redCauses
        projectModel
        settledTree
        outcome

/// Publish an infrastructure failure that made the run un-completable before
/// plugin/test verdict inputs existed. Exit 2, never red, and the exact reason is
/// retained in `verdict.json` so an older green cannot survive or misdirect.
let internal publishTerminalIncompleteForInvocation
    (invocation: Verdict.Invocation)
    (repoRoot: string)
    (excludePatterns: string list)
    (checkMode: CheckVerdict.CheckMode)
    (reason: string)
    (settledTree: SettledTree)
    : int =
    publishVerdictWithReason
        invocation
        repoRoot
        excludePatterns
        checkMode
        false
        (TestRunReport.ofScopeOnly (ScopeUnreadable reason))
        Verdict.NoReading
        Map.empty
        IpcParsing.DaemonEvidence.NotServed
        []
        (IpcParsing.ProjectModelReading.NotReported
            "the run ended on an infrastructure failure before the project model could be read")
        settledTree
        (CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed)
        (Some reason)

/// `publishTerminalIncompleteForInvocation` for a publish that no CLI bracket wraps.
let internal publishTerminalIncomplete
    (repoRoot: string)
    (excludePatterns: string list)
    (checkMode: CheckVerdict.CheckMode)
    (reason: string)
    (settledTree: SettledTree)
    : int =
    publishTerminalIncompleteForInvocation
        (Verdict.Invocation.start ())
        repoRoot
        excludePatterns
        checkMode
        reason
        settledTree

/// Poll daemon status, render live progress, then decide a verdict from the settled
/// reading and return its exit code (0 = complete & clean, 1 = failures found,
/// 2 = completeness unachievable, 3 = `confirm` with an unearned scope).
/// `renderStatuses` is injected so callers choose the progress renderer
/// (compact/verbose). There is no scan trigger: this reads once, after settling, and a
/// re-scan could only produce a different tree's answer.
///
/// Every terminal path — clean, red, incomplete, wedged plugin, daemon teardown —
/// publishes a verdict file, so the machine-readable answer exists on the failures
/// too, not only the greens. The sole exception is an unearned no-test reading over a
/// tree already covered by an applicable full-suite green: preserving that existing
/// evidence is more honest than replacing it with an absence of new evidence.
let pollAndRenderForInvocation
    // The invocation every verdict this drive publishes belongs to.
    (invocation: Verdict.Invocation)
    (mode: ProgressRenderer.RenderMode)
    (checkMode: CheckVerdict.CheckMode)
    // `confirm --fresh` grades only a run this invocation launched, `confirm --from-records`
    // only one it launched to answer from records; everything else passes `MayReuse`. See
    // `CheckVerdict.Freshness`.
    (freshness: CheckVerdict.Freshness)
    (repoRoot: string)
    (excludePatterns: string list)
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (noWarnFail: bool)
    (waitForScan: unit -> string)
    (waitForComplete: unit -> string)
    (getStatus: unit -> string)
    (getErrors: unit -> string)
    (getTestRun: unit -> TestRunReport)
    // What `check`'s impact selection WOULD have reached in the run this
    // `confirm` did not have to escalate. Read ONCE, at publish time, so a forced run
    // provoked after the first reading cannot leave the verdict holding an earlier run's
    // projection — and checked against the run id either way. Asked FOR the graded run:
    // a later completion that left the receipt standing (a zero-selection skip) is the
    // daemon's newest, and its projection is about a run this verdict does not grade.
    (getCheckReach: Guid option -> IpcParsing.CheckReachReading)
    // Run EVERY configured test project, now, and don't come back until it is done
    // (`run-tests` with no filter). Invoked ONLY in `Confirmation`, and only when the
    // settled scope is not already full-suite — see the "CONFIRM EARNS ITS EVIDENCE"
    // block below.
    (forceFullRun: unit -> unit)
    : int =
    // Run `fn` under a spinner when interactive, else announce it with a plain
    // console line first. Centralizes the interactive/non-interactive split so
    // the scan and re-scan steps don't each repeat the branch.
    let withProgress (spinnerLabel: string) (consoleLabel: string) (fn: unit -> unit) =
        if UI.isInteractive then
            UI.withSpinnerQuiet spinnerLabel fn
        else
            eprintfn "  %s" consoleLabel
            fn ()

    // The tree as it was when the daemon last said it had finished.
    // Re-captured at EVERY settle (the first one and the forced-full-suite one), so it
    // always names the tree the verdict below actually
    // rests on. `NeverSettled` until the first one returns — which is the state the
    // abort handlers publish from, and it is a fact about them, not a missing value.
    let settledTree = ref NeverSettled

    // Settle the host through its AUTHORITATIVE verdict (`WaitForComplete` →
    // `waitForVerdict`), rendering live status while it blocks. `WaitForComplete` runs on
    // a background task; the render loop terminates only when THAT task finishes, never
    // on an Idle-tolerant reading of the status map — see `pollUntilSettled`.
    let settle () : unit =
        let completeTask =
            System.Threading.Tasks.Task.Run(fun () -> waitForComplete () |> ignore)

        pollUntilSettled renderStatuses getStatus (fun () -> completeTask.IsCompleted)
        // Surface a fault (daemon shutdown / IPC error) rather than swallowing it
        // behind a vacuous clean — re-raises the original RPC exception.
        completeTask.GetAwaiter().GetResult()
        // HERE, and not one line later: `getErrors`, `getTestRun` and the render below
        // all run against a live tree, so a hash taken after them is a hash of whatever
        // the tree became, not of what the daemon just verified.
        settledTree.Value <- SettledTree.capture repoRoot excludePatterns

    // The LAST state the verdict was computed from. Captured at every read (the settled
    // one, and the forced run's) so the file records what the final verdict was
    // actually based on — never an earlier snapshot, and never a second query that could
    // see a different daemon.
    let finalStatuses = ref Map.empty

    // Wall-time attribution rework. The daemon's phase ledger, captured from the SAME
    // response as the statuses at every read, so the verdict places the daemon's
    // phases from the reading it was computed from.
    let finalEvidence = ref IpcParsing.DaemonEvidence.NotServed

    // Captured with the statuses, at every read, from the SAME response
    // the failing count comes from — so the verdict names the entries its own exit code
    // was computed from rather than a second query's.
    let finalCauses: Verdict.RedCause list ref = ref []

    // Captured with the statuses, at every read, from the SAME response —
    // the model the verdict is graded against is the one that reading was taken against.
    // Before anything is asked it says so, like `finalRun` below.
    let finalModel =
        ref (
            IpcParsing.ProjectModelReading.NotReported
                "the check aborted before the daemon's project model could be read"
        )

    // The placeholder before anything has been ASKED. It reaches `publishVerdict` only
    // on the abort paths below (a wedged plugin, a daemon that shut down mid-wait), and
    // on those paths it must not say "the daemon reported no scope" — nobody asked it.
    // A placeholder that reads as an answer is the same mistake one layer down.
    let finalRun =
        ref (TestRunReport.ofScopeOnly (ScopeUnreadable "the check aborted before the test scope could be read"))

    let retainedTestRun: QualifyingEvidence option ref = ref None

    // What the daemon had ALREADY completed before this check began.
    // Read HERE, before the scan provokes anything, because it is the only moment at
    // which "not this check's" is knowable: afterwards the ledger holds both. One
    // read-only round trip, on a transport that answers even mid-run.
    let baselineRuns =
        try
            Some(getTestRun().SessionRuns |> Set.ofList)
        with _ ->
            // A baseline that could not be taken must not read as an empty one — see
            // `attribute`. And it may not fail the check: this is a reporting input, and
            // the whole point of the verdict file is that it exists on the bad paths too.
            None

    // Did THIS check launch the run a reading names? Provable only against a baseline:
    // with none, an earlier run cannot be told from a new one, so the answer is no.
    let launchedHere (run: TestRunReport) : bool =
        match baselineRuns, run.RunId with
        | Some known, Some id -> not (known.Contains id)
        | _ -> false

    // Is the run a reading names one this freshness lets the check grade?
    let answered (run: TestRunReport) : bool =
        CheckVerdict.answers freshness (launchedHere run) run.Scope

    // Where a cause that carries no message of its own sends the reader. Resolved once,
    // from THIS repo's configuration, so the sentence names the directory its daemon
    // actually logs to.
    let daemonLog = DaemonConfig.DaemonLog.forRepo repoRoot

    // Every run this check has provoked so far, oldest first. Folded at every reading
    // rather than derived at the end: a check that aborts still publishes a verdict, and
    // it must name the batches it had already run by then.
    let checkRuns: Guid list ref = ref []

    let observeTestRun (run: TestRunReport) : TestRunReport =
        checkRuns.Value <- TestRunEvidence.attribute baselineRuns checkRuns.Value run

        let effective, retained =
            TestRunEvidence.reconcile settledTree.Value run retainedTestRun.Value

        retainedTestRun.Value <- retained
        // Attribution is a fact about the CHECK, so it rides on whichever report the
        // reconciliation kept — including a retained earlier full-suite run, whose own
        // batch the verdict names through `runId`.
        let effective =
            { effective with
                CheckRuns = checkRuns.Value }

        finalRun.Value <- effective
        effective

    // Set once, at the escalation below, and read again on every publish
    // path INCLUDING the abort handlers: a `confirm` that escalated and then lost its
    // daemon is precisely the "the escalated run never completed" sample, and dropping the
    // record there would make it indistinguishable from a confirm that never escalated.
    let impactScoped: Verdict.ImpactScopedRun option ref = ref None

    // The verdict an abort below publishes, from the last state read. The daemon is gone,
    // wedged or out of memory, so it is not asked for a projection: an escalation's
    // EXECUTED reading is already in hand and is exactly the "the escalated run never
    // completed" sample, and without one there is nothing to offer, and the verdict says so.
    // `unreadableReach` says why recall could not be read; `reason`, when there is one to
    // give, is the verdict's reason in place of the outcome's own words.
    let publishAbortFor (reason: string option) (unreadableReach: string) (outcome: CheckVerdict.CheckOutcome) : int =
        publishVerdictWithReason
            invocation
            repoRoot
            excludePatterns
            checkMode
            noWarnFail
            finalRun.Value
            (match impactScoped.Value with
             | Some reading -> Verdict.ExecutedReading(reading, IpcParsing.ReachUnavailable unreadableReach)
             | None -> Verdict.NoReading)
            finalStatuses.Value
            finalEvidence.Value
            finalCauses.Value
            finalModel.Value
            settledTree.Value
            outcome
            reason

    let publishAbort = publishAbortFor None

    try
        withProgress "Scanning" "Scanning..." (fun () -> waitForScan () |> ignore)

        settle ()

        // First read: diagnostics + coverage after the daemon has settled.
        let firstRaw = getErrors ()
        let firstResp = parseDiagnosticsResponse firstRaw
        let firstOutput = formatDiagnosticsResponse mode renderStatuses firstResp
        eprintfn "%s" firstOutput
        finalStatuses.Value <- firstResp.Statuses
        finalEvidence.Value <- IpcParsing.DaemonEvidence.parse firstRaw
        finalCauses.Value <- redCausesOf daemonLog noWarnFail firstResp
        finalModel.Value <- firstResp.ProjectModel

        // Re-read diagnostics + coverage + test scope and render. Called ONLY after
        // `confirm` forces a full run, to read what that run did — never to give an
        // already-settled reading a second chance. The scope is read from the daemon
        // alongside the diagnostics, never carried over from an earlier read, so the
        // verdict is computed against what the run actually covered.
        let reread () : CheckVerdict.CheckInputs =
            let raw = getErrors ()
            let resp = parseDiagnosticsResponse raw
            let output = formatDiagnosticsResponse mode renderStatuses resp
            eprintfn "%s" output
            let run = getTestRun () |> observeTestRun
            finalStatuses.Value <- resp.Statuses
            finalEvidence.Value <- IpcParsing.DaemonEvidence.parse raw
            FsHotWatch.Logging.info "receipt" (describeReceiptReads run finalEvidence.Value)
            finalCauses.Value <- redCausesOf daemonLog noWarnFail resp
            finalModel.Value <- resp.ProjectModel
            checkInputs noWarnFail run resp

        let firstRun = getTestRun () |> observeTestRun
        FsHotWatch.Logging.info "receipt" (describeReceiptReads firstRun finalEvidence.Value)

        // CONFIRM EARNS ITS EVIDENCE.
        //
        // `set-scope full` was already sent (before the scan), so any run the scan
        // provoked is unfiltered — and on a cold daemon that is the whole story: the
        // scope reads `FullSuite` here and nothing more is run. But a WARM daemon whose
        // impact DB says nothing changed provokes NO run at all, and the scope we just
        // read is the last (filtered) run's. Refusing there is correct — there is no
        // whole-suite evidence — but refusing and STOPPING makes `confirm` unsatisfiable.
        //
        // So: no full-suite evidence ⇒ go and produce some. Then re-settle and re-read,
        // because a forced run can fail, and its failures are the answer.
        // The reading `confirm` is about to throw away. Hoisted out of the `else` branch
        // below because BOTH branches need it now: one grades it, the other escalates past
        // it — and the verdict's check-comparison record keeps what it said either way.
        let preEscalation = checkInputs noWarnFail firstRun firstResp

        let needsFullScope = CheckVerdict.confirmNeedsFullRun checkMode firstRun.Scope

        let initialRead =
            if
                needsFullScope
                || CheckVerdict.confirmNeedsNewRun checkMode freshness (answered firstRun)
            then
                if needsFullScope then
                    // Captured BEFORE the forced run, from state that already
                    // exists: same tree, same daemon, same scan generation, same instant as the
                    // verdict below. Two separate `check`/`confirm` invocations cannot produce
                    // that pair — the tree moves in between.
                    impactScoped.Value <- Some(Verdict.impactScopedRun repoRoot firstRun preEscalation)

                    eprintfn "%s" (Verdict.CheckProse.forcingFullSuite firstRun.Scope)
                else
                    // Already a full-suite reading, so it is no impact-scoped sample for
                    // the check-vs-confirm comparison: nothing is recorded for it.
                    eprintfn "%s" (Verdict.CheckProse.forcingNewRun freshness firstRun.RunId)

                withProgress "Running the full suite (confirm)" "Running the full suite (confirm)..." (fun () ->
                    forceFullRun ())

                settle ()
                // `reread` refreshes finalStatuses/finalRun too, so the verdict is
                // computed — and PUBLISHED — from what the forced run actually did.
                reread ()
            else
                preEscalation

        // ONE read decides. See `CheckVerdict.verdict`'s note where the convergence
        // loop used to be: this read was taken after settling, so there is no better
        // answer about this tree to go looking for.
        let outcome =
            CheckVerdict.verdict checkMode initialRead
            |> CheckVerdict.requireNewRun
                freshness
                (answered finalRun.Value)
                (Verdict.CheckProse.describeRun finalRun.Value.RunId)

        // The sample this run can offer. An escalation produced an
        // EXECUTED reading; the non-escalating `confirm` — the common case in CI, and the
        // one that produced ten days of `no-impact-scoped-run` and not one comparison —
        // offers the PROJECTION instead. `check` offers nothing: it never escalates and
        // never compares, so there is nothing to ask the daemon for.
        let checkScoped =
            match impactScoped.Value, checkMode with
            | Some reading, _ -> Verdict.ExecutedReading(reading, getCheckReach finalRun.Value.RunId)
            | None, CheckVerdict.Confirmation -> Verdict.ProjectedThrough(getCheckReach finalRun.Value.RunId)
            | None, CheckVerdict.InnerLoop -> Verdict.NoReading

        // The exit code is the one `publishVerdict` WROTE, not a second
        // computation from `outcome`. They differ exactly when the tree moved during
        // the check: the file recorded `incomplete`/2 while this returned 0, so CI —
        // the only consumer that gates on the exit code — read that as a pass.
        let publishedExitCode =
            publishVerdictForInvocation
                invocation
                repoRoot
                excludePatterns
                checkMode
                noWarnFail
                finalRun.Value
                checkScoped
                finalStatuses.Value
                finalEvidence.Value
                finalCauses.Value
                finalModel.Value
                settledTree.Value
                outcome

        // `Verdict.CheckProse.explainOutcome`, not a local match: the daemon-less path
        // (`RunOnceCheck`) prints the very same call, so whether a daemon served the check
        // is not something the explanation can vary on — and now that neither path
        // re-scans, they cannot differ in what they have to report either. `Some` only
        // where there is something to say: `Clean` and `FailuresFound` are already
        // explained by the plugin lines and the red causes above.
        match Verdict.CheckProse.explainOutcome (DaemonConfig.DaemonLog.forRepo repoRoot) outcome with
        | Some explanation -> UI.fail explanation
        | None -> ()

        publishedExitCode
    with
    | ex when
        FsHotWatch.Daemon.isTotalDiscoveryFailureMessage ex.Message
        || FsHotWatch.Daemon.isModelKeptChangingDuringScanMessage ex.Message
        ->
        // StreamJsonRpc preserves the message but not the concrete ConfigErrorException
        // type. This is the daemon-backed twin of RunOnceCheck's early terminal:
        // no forced suite, and no stale green left on disk.
        //
        // The scan-supersession terminal is here for a second reason as well as that
        // one. Falling through instead put it in `withCheckIpc`, whose headline is
        // `Could not connect to daemon` — and the daemon had connected, answered, and
        // said precisely what was wrong. An operator reading that went looking at the
        // pipe and the daemon's health; the fault was a build rewriting project files
        // underneath the scan. The daemon's own words reach the operator instead.
        let reason = ex.Message

        let exitCode =
            publishTerminalIncompleteForInvocation
                invocation
                repoRoot
                excludePatterns
                checkMode
                reason
                settledTree.Value

        UI.fail reason
        exitCode
    // Memory exhaustion — here or in the daemon — AFTER the run
    // settled.
    //
    // The guard is the settle, not the fault: `settledTree` is `VerifiedTree` only once
    // `WaitForComplete` has returned, which is the daemon saying it built, ran and
    // committed. So this arm is reachable only when the work is DONE and the answer was
    // lost carrying it back, which is the one thing that distinguishes this from a
    // refusal. The same fault BEFORE the settle keeps its old exit 2: nothing had
    // completed, and claiming otherwise would be the same lie in the other direction.
    //
    // It publishes, like every other terminal here. Without a publish the verdict on
    // disk stays whatever the LAST run left — in one observed incident,
    // a refusal stub for a different tree — and seven finished runs in a row read back
    // as that stub.
    | ex when
        isMemoryExhaustion ex
        && (match settledTree.Value with
            | VerifiedTree _ -> true
            | NeverSettled -> false)
        ->
        let reason = ex.Message

        let abortExitCode =
            publishAbort
                "the check ran out of memory before recall could be read"
                (CheckVerdict.CheckOutcome.ResultUnreceived reason)

        UI.fail (Verdict.CheckProse.resultUnreceived reason)
        abortExitCode
    | ex when isVerdictWaitTimeout ex ->
        // The daemon's hard verdict deadline fired: a plugin overran the bound and is
        // most likely wedged. The remote message names the plugin and its elapsed time
        // (e.g. "still running: test-prune (1h 0m)"), so it is surfaced verbatim plus
        // the recovery path.
        // Return the code the verdict FILE records, not a literal.
        let abortExitCode =
            publishAbortFor
                (Some(ex.GetBaseException().Message))
                "the escalated confirm aborted before recall could be read"
                (CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed)

        UI.fail
            $"Check aborted: %s{ex.Message}\nNo plugin made progress for the verdict deadline, so one is likely wedged — inspect %s{DaemonConfig.DaemonLog.forRepo repoRoot}, then `fshw stop` to reclaim the daemon. If a run is legitimately silent for longer, raise FSHW_VERDICT_DEADLINE_SEC."

        abortExitCode
    | WaitGaveUp reason ->
        // The scan wait, or the verdict wait's backstop, reached its limit. The message says
        // what to do next.
        let abortExitCode =
            publishAbortFor
                (Some reason)
                "the escalated confirm aborted before recall could be read"
                (CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed)

        UI.fail $"Check aborted: %s{reason}"
        abortExitCode
    | ex when isDaemonShutdownDuringWait ex ->
        // What stopped it: the daemon's own record when it owned work, else what the lost
        // call says, which names the cause when the daemon lived to answer it (FSHW-129).
        // The verdict carries it too, for a reader that has only the verdict (FSHW-147).
        let cause =
            match
                FsHotWatch.Interruption.tryRead repoRoot
                |> FsHotWatch.Interruption.since invocation.OriginUtc
            with
            | Some record -> FsHotWatch.Interruption.describe record
            | None -> ex.GetBaseException().Message

        // Return the code the verdict FILE records, not a literal.
        let abortExitCode =
            publishAbortFor
                (Some $"the daemon shut down before producing a verdict: %s{cause}")
                "the escalated confirm aborted before recall could be read"
                (CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed)

        // A daemon squeezed out by machine memory pressure can die here with no cause
        // recorded, and the message then names only the SYMPTOM. Naming the pressure turns
        // "the daemon shut down", which reads as an fshw bug and sends the reader to
        // the daemon log, into the cause, which is usually that the tree needs
        // more memory than the machine has. Measured 2026-09-20: a 37 GB
        // phys_footprint on a 32 GB box, on a tree that has grown from 745 files
        // (when this was last benchmarked at 3 GB settled) to 2047.
        UI.fail (
            $"Check aborted: the daemon shut down before producing a verdict — nothing was verified. Re-run `fshw check` (the next command auto-restarts the daemon). Cause: %s{cause}"
            + FsHotWatch.IdleExit.disconnectPressureNote (FsHotWatch.IdleExit.readMemoryPressure ())
        )

        abortExitCode

/// `pollAndRenderForInvocation` for a drive that no CLI bracket wraps — tests and
/// embedders. Production check/confirm paths always pass their invocation through.
let pollAndRender
    (mode: ProgressRenderer.RenderMode)
    (checkMode: CheckVerdict.CheckMode)
    (repoRoot: string)
    (excludePatterns: string list)
    (renderStatuses: Map<string, ParsedPluginStatus> -> string list)
    (noWarnFail: bool)
    (waitForScan: unit -> string)
    (waitForComplete: unit -> string)
    (getStatus: unit -> string)
    (getErrors: unit -> string)
    (getTestRun: unit -> TestRunReport)
    (getCheckReach: Guid option -> IpcParsing.CheckReachReading)
    (forceFullRun: unit -> unit)
    : int =
    pollAndRenderForInvocation
        (Verdict.Invocation.start ())
        mode
        checkMode
        CheckVerdict.Freshness.MayReuse
        repoRoot
        excludePatterns
        renderStatuses
        noWarnFail
        waitForScan
        waitForComplete
        getStatus
        getErrors
        getTestRun
        getCheckReach
        forceFullRun

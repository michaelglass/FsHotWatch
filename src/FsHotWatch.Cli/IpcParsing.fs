module FsHotWatch.Cli.IpcParsing

open System
open System.Globalization
open System.Text.Json
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.ErrorLedger
open FsHotWatch.PluginHost
open FsHotWatch.Cli.RunOnceOutput
open FsHotWatch.TestPrune

/// A single diagnostic entry parsed from IPC JSON.
type DiagnosticEntry =
    { Plugin: string
      Message: string
      Severity: DiagnosticSeverity
      Line: int
      Column: int
      Detail: string option }

module DiagnosticEntry =
    let toErrorEntry (entry: DiagnosticEntry) : ErrorEntry =
        { Message = entry.Message
          Severity = entry.Severity
          Line = entry.Line
          Column = entry.Column
          Code = None
          Detail = entry.Detail }

type ParsedPluginStatus = RunOnceOutput.ParsedPluginStatus

/// Whether the daemon has fully checked every file it's responsible for, as of
/// the moment the diagnostics response was produced.
///
/// `Unknown` is the cross-version / parse-gap backstop: a daemon that doesn't
/// send the `unchecked` field (old build), or a response whose field can't be
/// parsed, yields `Unknown` — which MUST NOT be treated as `Complete`. This is
/// what makes a false 0 exit code unrepresentable.
type Coverage =
    /// Every registered file holds a valid full-check result.
    | Complete
    /// These registered files lack a valid full-check result.
    | Incomplete of unchecked: FsHotWatch.UncheckedFiles
    /// Coverage data was absent or unparseable. Never treated as complete.
    | Unknown

/// What this reading established about the daemon's PROJECT MODEL —
/// the graph of projects and files every other input is computed against.
///
/// It exists because two states used to arrive at the CLI as the same reply. A scan
/// that raced a re-discovery analysed a model with ZERO projects and selected nothing;
/// a healthy scan of an unchanged tree also selects nothing. The first verified nothing
/// and the second verified that nothing needed verifying, and a verdict that cannot tell
/// them apart turns the first into a green.
///
/// `Observed` carries the daemon's own typed observation verbatim. `NotReported` is the
/// `Coverage.Unknown` of this question: the reply carried no observation this build can
/// read, or no daemon was asked. Neither `NotReported` nor any observation other than
/// `Available` may support a green.
[<RequireQualifiedAccess>]
type ProjectModelReading =
    | Observed of FsHotWatch.ProjectModel.Observation
    | NotReported of reason: string

module ProjectModelReading =
    open FsHotWatch.ProjectModel

    /// The completed, every-stage-evidenced snapshot, when there is one. THE predicate a
    /// green is gated on, so a new observation case is "not available" unless it is
    /// explicitly made otherwise here.
    let available (reading: ProjectModelReading) : Snapshot option =
        match reading with
        | ProjectModelReading.Observed(Observation.Available snapshot) -> Some snapshot
        | ProjectModelReading.Observed Observation.Unobserved
        | ProjectModelReading.Observed(Observation.Rediscovering _)
        | ProjectModelReading.Observed(Observation.Unavailable _)
        | ProjectModelReading.NotReported _ -> None

    /// Operator-facing words for a reading that is NOT available: the cause, then what to
    /// DO. `None` for an available one — there is nothing to explain, and a sentence would
    /// read as a warning.
    ///
    /// The remedies differ, which is why the reading is a value and not a bool: a model
    /// mid-rediscovery settles on its own; a failed one does not.
    ///
    /// `daemonLog` is the daemon log holding the discovery lines (`DaemonConfig.DaemonLog`).
    let describeUnavailable (daemonLog: string) (reading: ProjectModelReading) : string option =
        match reading with
        | ProjectModelReading.Observed(Observation.Available _) -> None
        | ProjectModelReading.Observed(Observation.Rediscovering _ as observation) ->
            failure daemonLog observation
            |> Option.map (fun cause ->
                $"%s{cause} The daemon is re-discovering projects (a project file changed): nothing was verified \
                   against a settled model. Wait for discovery to settle and re-run.")
        | ProjectModelReading.Observed(Observation.Unobserved as observation) ->
            failure daemonLog observation
            |> Option.map (fun cause -> $"%s{cause} Re-run; if it repeats, read the discovery lines in %s{daemonLog}.")
        | ProjectModelReading.Observed(Observation.Unavailable _ as observation) ->
            failure daemonLog observation
            |> Option.map (fun cause ->
                $"%s{cause} Re-running will not clear this: read %s{daemonLog} for the discovery stage that \
                   produced nothing.")
        | ProjectModelReading.NotReported reason ->
            Some
                $"PROJECT MODEL NOT REPORTED: %s{reason}. No available project model was observed, so nothing is \
                   claimed about the tree. A daemon older than this CLI does not report one: `fshw stop`, then re-run."

    /// Read the `projectModel` field of a daemon reply. Fails CLOSED: absent, malformed and
    /// unknown payloads are `NotReported`, never an observation.
    let ofReply (root: JsonElement) : ProjectModelReading =
        match root.TryGetProperty("projectModel") with
        | true, model ->
            match FsHotWatch.ProjectModelWire.tryRead model with
            | Some observation -> ProjectModelReading.Observed observation
            | None ->
                ProjectModelReading.NotReported "the daemon's project-model observation is not one this build can read"
        | false, _ -> ProjectModelReading.NotReported "the daemon did not report its project model"

/// Parsed GetDiagnostics response. `Coverage` is a REQUIRED field of the parsed
/// shape (not optional) so a verdict can never be computed without it.
type DiagnosticsResponse =
    {
        Count: int
        Files: Map<string, DiagnosticEntry list>
        Statuses: Map<string, ParsedPluginStatus>
        Coverage: Coverage
        /// Read from the SAME reply as `Coverage` and `Statuses`.
        ProjectModel: ProjectModelReading
    }

/// Of the changed symbols a zero-selection run dropped as uncovered, the
/// ones that DO have covering tests — in test projects `tests.projects` does not list.
/// The daemon wrote the obligation off because it can never run them; this is the
/// write-off, named, so a reader can list the project (or declare it excluded) instead
/// of concluding the index is blind.
type UnrunnableCoverage =
    { SymbolCount: int
      Projects: string list }

module UnrunnableCoverage =
    let none = { SymbolCount = 0; Projects = [] }

    let describe (u: UnrunnableCoverage) : string =
        if u.SymbolCount = 0 then
            ""
        else
            let projects = String.concat ", " u.Projects

            $"; %d{u.SymbolCount} of them ARE covered — by tests in %s{projects}, which `tests.projects` does not list, so \
              the obligation was written off here, not discharged"

[<RequireQualifiedAccess>]
type NoTestsReason =
    | AlreadyVerified
    | ChangesUncovered of symbols: string list * total: int * unrunnable: UnrunnableCoverage
    /// No run has completed in the daemon's session.
    | NoRunYet
    /// The tree changed after the run that earned the daemon's evidence, and no run has
    /// verified it since.
    | TreeMoved
    /// The daemon holds evidence but cannot read the current tree to bind it.
    | TreeUnreadable
    /// The last completion earned no evidence, for this reason.
    | EvidenceRevoked of reason: string
    /// The daemon's evidence is bound to this tree but covers no configured project.
    | CoversNothing
    /// A daemon older than this CLI sent no reason.
    | Unstated
    | UnknownReason of token: string

module NoTestsReason =
    let describe (reason: NoTestsReason) =
        match reason with
        | NoTestsReason.AlreadyVerified ->
            "no tests ran — this tree is test-equivalent to the last green run (nothing needed re-verifying)"
        | NoTestsReason.ChangesUncovered(symbols, total, unrunnable) ->
            let more = total - List.length symbols
            let suffix = if more > 0 then $" (and %d{more} more)" else ""
            let listed = String.concat ", " symbols

            $"no tests ran — %d{total} changed symbol(s) have NO covering test in the index: %s{listed}%s{suffix}%s{UnrunnableCoverage.describe unrunnable}"
        | NoTestsReason.NoRunYet -> "no tests ran — no test run has completed in this daemon session yet"
        | NoTestsReason.TreeMoved ->
            "no tests ran on this tree — it changed after the last run that earned test evidence, and no run has verified it since"
        | NoTestsReason.TreeUnreadable ->
            "no tests ran on this tree — it could not be read, so the last run's evidence cannot be bound to it"
        | NoTestsReason.EvidenceRevoked reason -> $"no tests ran — the last run earned no test evidence: %s{reason}"
        | NoTestsReason.CoversNothing -> "no tests ran — the last run's results cover no configured test project"
        | NoTestsReason.Unstated -> "no tests ran (the daemon did not say why)"
        | NoTestsReason.UnknownReason token ->
            $"no tests ran (reason '%s{token}', which this build does not understand)"

    let ofToken token (detail: string option) symbols total (unrunnable: UnrunnableCoverage) =
        match token with
        | None -> NoTestsReason.Unstated
        | Some "already-verified" -> NoTestsReason.AlreadyVerified
        | Some "no-run-yet" -> NoTestsReason.NoRunYet
        | Some "tree-moved" -> NoTestsReason.TreeMoved
        | Some "tree-unreadable" -> NoTestsReason.TreeUnreadable
        | Some "evidence-revoked" ->
            NoTestsReason.EvidenceRevoked(detail |> Option.defaultValue "the daemon gave no detail")
        | Some "covers-nothing" -> NoTestsReason.CoversNothing
        | Some "changes-uncovered" ->
            NoTestsReason.ChangesUncovered(symbols, max total (List.length symbols), unrunnable)
        | Some token -> NoTestsReason.UnknownReason token

/// The full-suite run an impact-filtered green is RELATIVE to — the one
/// in which every test the filtered run skipped was last executed. `Verdict.Outcome.Green`
/// cannot be constructed without one (or the positive statement that there is no test
/// suite to baseline), which is what makes "green" mean "the whole suite" rather than
/// "the subset I chose to run".
type BaselineRef =
    {
        /// The full-suite run's id — its reports sit at `.fshw/test-runs/<runId>/`.
        RunId: Guid
        EarnedAt: DateTime
        /// How many configured projects it accounted for.
        Projects: int
    }

/// What the daemon said about its baseline. Every way of not getting a valid one is a
/// VALUE, because each is a different fact with a different remedy.
[<RequireQualifiedAccess>]
type BaselineReading =
    /// A full-suite run has passed every configured project on this ledger.
    | Valid of BaselineRef
    /// The daemon said there is none, and why — a cold repository, or `tests.projects`
    /// grew since. The daemon widens its next run to earn one.
    | Absent of reason: string
    /// The daemon runs no tests at all (no `test-scope` command): there is nothing to
    /// skip, so nothing to baseline. The only reading a test-less repo can be green on.
    | NoTestSuite
    /// The reply carried no baseline field at all — a daemon older than this CLI, or a
    /// path where no daemon was asked. Never rounds up to `Valid`.
    | NotReported

/// What the last completed test run actually COVERED.
///
/// Impact filtering is a latency optimization for the inner dev loop. A merge decision is
/// a correctness claim. An impact-filtered green means "your change didn't break
/// anything I chose to look at" — NOT "the suite is green". Reading one as the other lets
/// tests sit red on `main` while every run stays green, because they were never selected.
///
/// So the scope is a VALUE the verdict is a total function over, not an assumption a
/// caller is trusted to make. Nothing here may EVER read as full-suite unless it
/// positively is one, exactly as `Coverage.Unknown` must never read as `Complete`.
///
/// THERE IS NO SCOPE TO REPORT and I COULD NOT READ THE SCOPE are different facts and
/// are therefore different values. Conflating them makes the inner loop's (correct)
/// tolerance of the first tolerate the second as well, so any fault on the read path
/// becomes a pass. See `ScopeUnreadable`.
type TestScope =
    /// Every configured test project ran, none of them impact-filtered — and why the run
    /// took every project. The cause is `None` where the reading does not say: a daemon
    /// older than the field, or a reading (`check-reach`'s projection) that has none.
    | FullSuite of projects: int * cause: FullSuiteCause option
    /// A subset ran: some project was filtered to selected classes, or did not run.
    | ImpactFiltered of ranProjects: int * totalProjects: int
    /// No test run has completed, or the run executed no tests at all.
    | NoTestsRun of reason: NoTestsReason
    /// THERE IS NO SCOPE TO REPORT, and we established that positively: the daemon /
    /// host has no `test-scope` command at all (no test projects are configured, so no
    /// run will ever produce a scope), or it answered that a run is still IN FLIGHT
    /// (the scope is not earned yet). Both are answers, not failures to get one.
    ///
    /// `check` tolerates this — a repo with no tests has no tests to run, and a fast
    /// loop that goes red over that is a fast loop nobody runs. `confirm` refuses it:
    /// an absent scope is not a full-suite scope.
    | ScopeUnknown
    /// I ASKED AND COULD NOT GET AN ANSWER: the command threw, the transport threw, the
    /// reply was not JSON, or it was JSON this build cannot turn into a scope (a daemon
    /// that contradicts its own counts, a shape from another version).
    ///
    /// Distinct from `ScopeUnknown` because the safe answers differ. `ScopeUnknown` is a
    /// provable absence of test evidence to report; this is an absence of KNOWLEDGE about
    /// test evidence that may well exist and may well be `NoTestsRun` — the state both
    /// modes already refuse. So it is refused in BOTH modes, like `NoTestsRun`.
    ///
    /// Carries WHY: a check that starts refusing must be able to say what it could not
    /// read.
    ///
    /// Also the value a verdict RECORDS when the scope it can see does not describe the run
    /// the verdict is about — `confirm` whose forced full run did not complete, left holding
    /// the earlier filtered run's reading (`Verdict.scopeToRecord`), and a
    /// check that aborted before anyone asked (`IpcOutput.pollAndRender`). Same fact in
    /// every case: THIS verdict has no scope reading of its own, and the reason says so.
    | ScopeUnreadable of reason: string

module TestScope =
    let describe (scope: TestScope) : string =
        match scope with
        | FullSuite(n, None) -> $"full suite (%d{n}/%d{n} projects, unfiltered)"
        | FullSuite(n, Some cause) ->
            $"full suite (%d{n}/%d{n} projects, unfiltered, because %s{FullSuiteCause.describe cause})"
        | ImpactFiltered(ran, total) -> $"impact-filtered (%d{ran}/%d{total} projects)"
        | NoTestsRun reason -> NoTestsReason.describe reason
        | ScopeUnknown -> "unknown (the daemon did not report a test scope)"
        | ScopeUnreadable reason -> $"UNREADABLE — the test scope could not be read (%s{reason})"

    /// Is this scope the EVIDENCE a merge verdict is made of?
    ///
    /// The ONE predicate. `CheckVerdict.verdict` decides what a scope is WORTH; this
    /// decides whether `confirm` must still go and EARN one, and both must agree on
    /// what "full suite" means or `confirm` would demand evidence it then refuses (or,
    /// far worse, accept evidence it never demanded). Every non-`FullSuite` case is
    /// listed, so a new scope defaults to "not evidence" only by an explicit edit here.
    ///
    /// What "full" means: `FullSuite n` says every test project THE CONFIG KNOWS
    /// ABOUT ran unfiltered — it is not a claim about every test in the repo. A
    /// suite missing from `.fshw.json` is missing from this number too.
    let isFullSuite (scope: TestScope) : bool =
        match scope with
        | FullSuite _ -> true
        | ImpactFiltered _
        | NoTestsRun _
        | ScopeUnknown
        | ScopeUnreadable _ -> false

    /// "We asked what ran and the answer faulted" — as distinct from `ScopeUnknown`,
    /// which means the daemon positively reported no scope. Named here rather than
    /// re-matched by hand at each of its several call sites.
    ///
    /// Exhaustive for the same reason as `isFullSuite`: a new scope case is "not
    /// unreadable" only by an explicit edit here.
    let isUnreadable (scope: TestScope) : bool =
        match scope with
        | ScopeUnreadable _ -> true
        | FullSuite _
        | ImpactFiltered _
        | NoTestsRun _
        | ScopeUnknown -> false

    /// Decode a COUNTED scope label — `full`, `filtered` or `none` — read from the `kind`
    /// field every scope encoding carries it under: the plugin's `test-scope` and
    /// `check-reach` replies and the verdict file's `scope` object. `None` for any other
    /// label, which each reader decodes by its own vocabulary.
    ///
    /// `cause` is the scope object's `cause` field, read only for `full`. Absent, it is
    /// `None` (the reading does not say); a token `FullSuiteCause` does not know is a reply
    /// from another version, and the scope is unreadable rather than a full suite whose
    /// reason was dropped.
    ///
    /// "No tests ran" has ONE meaning: no configured project executed. `none` is its only
    /// spelling, and its run count, when one is sent, is zero — the plugin sends `0 of N`,
    /// the verdict file sends no counts. The counts are the evidence and the label is not,
    /// so a label its counts contradict is unreadable: `full` or `filtered` with nothing
    /// run is "no tests ran" under another name, and reading it as a scope would let it
    /// pass as one.
    let tryOfCounts
        (label: string)
        (ran: int option)
        (total: int option)
        (cause: JsonElement option)
        (noTestsRan: unit -> NoTestsReason)
        : TestScope option =
        let contradicted () =
            let count (n: int option) =
                n |> Option.map string |> Option.defaultValue "unstated"

            ScopeUnreadable
                $"a `%s{label}` scope whose counts contradict it (%s{count ran} of %s{count total} projects ran)"

        let fullSuite total =
            match cause with
            | None -> FullSuite(total, None)
            | Some token when token.ValueKind = JsonValueKind.Null -> FullSuite(total, None)
            | Some token ->
                let read =
                    if token.ValueKind = JsonValueKind.String then
                        FullSuiteCause.tryOfToken (token.GetString())
                    else
                        None

                match read with
                | Some known -> FullSuite(total, Some known)
                | None ->
                    ScopeUnreadable $"a `full` scope whose cause (%s{token.GetRawText()}) this build does not know"

        match label, ran, total with
        | "full", Some r, Some t when r > 0 && r = t -> Some(fullSuite t)
        | "filtered", Some r, Some t when r > 0 && r <= t -> Some(ImpactFiltered(r, t))
        | "none", (None | Some 0), _ -> Some(NoTestsRun(noTestsRan ()))
        | ("full" | "filtered" | "none"), _, _ -> Some(contradicted ())
        | _ -> None

/// Read a scope object's `notSelected` field: the changed files whose changes selected no
/// tests. ONE reader for both places the field arrives — the `test-scope` reply and the
/// verdict file's `scope` object.
///
/// `Ok None` where the field is absent or `null`: a reading from before the field says
/// nothing, which is not "no file was withheld". `Error` for anything this build cannot
/// read — a shape from another version, an entry with no file, a reason
/// `NotSelectedReason` does not know — which each caller turns into an unreadable scope.
let tryReadNotSelected (field: JsonElement option) : Result<NotSelectedFile list option, string> =
    match field with
    | None -> Result.Ok None
    | Some value when value.ValueKind = JsonValueKind.Null -> Result.Ok None
    | Some value when value.ValueKind = JsonValueKind.Array ->
        let read (entry: JsonElement) =
            match
                Json.tryString entry "file", Json.tryString entry "reason" |> Option.bind NotSelectedReason.tryOfToken
            with
            | Some file, Some reason -> Some { File = file; Reason = reason }
            | _ -> None

        let entries = value.EnumerateArray() |> List.ofSeq

        match entries |> List.tryFind (read >> Option.isNone) with
        | Some unreadable -> Result.Error $"a not-selected entry this build cannot read (%s{unreadable.GetRawText()})"
        | None -> Result.Ok(Some(List.choose read entries))
    | Some value -> Result.Error $"a `notSelected` field that is not an array (%s{value.GetRawText()})"

/// Read a scope object's `selectedBy` field: which cause selected each project of the
/// run. ONE reader for the `test-scope` reply and the verdict file's `scope` object.
///
/// `Ok None` where the field is absent or `null`: a reading from before the field says
/// nothing about why projects ran. `Error` for anything this build cannot read — an
/// entry with no project, causes that are not an array of tokens, a cause
/// `SelectionCause` does not know — which each caller turns into an unreadable scope.
let tryReadSelectedBy (field: JsonElement option) : Result<ProjectAttribution list option, string> =
    match field with
    | None -> Result.Ok None
    | Some value when value.ValueKind = JsonValueKind.Null -> Result.Ok None
    | Some value when value.ValueKind = JsonValueKind.Array ->
        let causesOf (entry: JsonElement) =
            match entry.TryGetProperty "causes" with
            | true, causes when causes.ValueKind = JsonValueKind.Array ->
                let read =
                    causes.EnumerateArray()
                    |> Seq.map (fun cause ->
                        if cause.ValueKind = JsonValueKind.String then
                            SelectionCause.tryOfToken (cause.GetString())
                        else
                            None)
                    |> List.ofSeq

                if List.forall Option.isSome read then
                    Some(List.choose id read)
                else
                    None
            | _ -> None

        // `skippedClasses` is written only by a run that left `checkSkipClasses` out, so
        // its absence is "skipped nothing"; present, it must be class names.
        let skippedOf (entry: JsonElement) =
            match entry.TryGetProperty "skippedClasses" with
            | false, _ -> Some []
            | true, skipped when skipped.ValueKind = JsonValueKind.Array ->
                let names = skipped.EnumerateArray() |> List.ofSeq

                if names |> List.forall (fun name -> name.ValueKind = JsonValueKind.String) then
                    Some(names |> List.map _.GetString())
                else
                    None
            | true, _ -> None

        // `namedClasses` is absent on a reading that does not say which classes each cause
        // named; present, it maps known cause tokens to class names.
        let namedOf (entry: JsonElement) =
            match entry.TryGetProperty "namedClasses" with
            | false, _ -> Some Map.empty
            | true, named when named.ValueKind = JsonValueKind.Object ->
                let read =
                    named.EnumerateObject()
                    |> Seq.map (fun prop ->
                        match SelectionCause.tryOfToken prop.Name, prop.Value.ValueKind with
                        | Some cause, JsonValueKind.Array ->
                            let names = prop.Value.EnumerateArray() |> List.ofSeq

                            if names |> List.forall (fun name -> name.ValueKind = JsonValueKind.String) then
                                Some(cause, names |> List.map _.GetString())
                            else
                                None
                        | _ -> None)
                    |> List.ofSeq

                if List.forall Option.isSome read then
                    Some(read |> List.choose id |> Map.ofList)
                else
                    None
            | true, _ -> None

        // `ran` is absent on a reading that does not say how the project ran.
        let ranOf (entry: JsonElement) =
            match entry.TryGetProperty "ran" with
            | false, _ -> Some None
            | true, ran when ran.ValueKind = JsonValueKind.String ->
                ProjectRun.tryOfToken (ran.GetString()) |> Option.map Some
            | true, _ -> None

        let read (entry: JsonElement) =
            match Json.tryString entry "project", causesOf entry, skippedOf entry, namedOf entry, ranOf entry with
            | Some project, Some causes, Some skipped, Some named, Some ran ->
                Some
                    { ProjectAttribution.ofCauses project causes with
                        SkippedClasses = skipped
                        NamedClasses = named
                        Ran = ran }
            | _ -> None

        let entries = value.EnumerateArray() |> List.ofSeq

        match entries |> List.tryFind (read >> Option.isNone) with
        | Some unreadable ->
            Result.Error $"a selection attribution entry this build cannot read (%s{unreadable.GetRawText()})"
        | None -> Result.Ok(Some(List.choose read entries))
    | Some value -> Result.Error $"a `selectedBy` field that is not an array (%s{value.GetRawText()})"

/// Read a scope object's `seedFanout` field: the seeds that alone selected the most tests,
/// or why they were not ranked. ONE reader for the `test-scope` reply and the verdict file.
///
/// `Ok None` where the field is absent or `null`. `Error` for a kind this build does not
/// know or a kind missing its payload, which each caller turns into an unreadable scope.
let tryReadSeedFanout (field: JsonElement option) : Result<SeedFanoutReading option, string> =
    let unreadable (value: JsonElement) =
        Result.Error $"a `seedFanout` this build cannot read (%s{value.GetRawText()})"

    let intOf (el: JsonElement) (name: string) =
        match el.TryGetProperty name with
        | true, n when n.ValueKind = JsonValueKind.Number ->
            match n.TryGetInt32() with
            | true, i -> Some i
            | _ -> None
        | _ -> None

    match field with
    | None -> Result.Ok None
    | Some value when value.ValueKind = JsonValueKind.Null -> Result.Ok None
    | Some value when value.ValueKind = JsonValueKind.Object ->
        match Json.tryString value "kind" with
        | Some "no-selection" -> Result.Ok(Some SeedFanoutReading.NoSelection)
        | Some "narrow" -> Result.Ok(Some SeedFanoutReading.Narrow)
        | Some "over-budget" ->
            match intOf value "seeds" with
            | Some seeds -> Result.Ok(Some(SeedFanoutReading.OverBudget seeds))
            | None -> unreadable value
        | Some "top" ->
            match value.TryGetProperty "seeds" with
            | true, seeds when seeds.ValueKind = JsonValueKind.Array ->
                let read =
                    seeds.EnumerateArray()
                    |> Seq.map (fun entry ->
                        if entry.ValueKind <> JsonValueKind.Object then
                            None
                        else
                            match Json.tryString entry "seed", intOf entry "tests" with
                            | Some seed, Some tests -> Some { Seed = seed; Tests = tests }
                            | _ -> None)
                    |> List.ofSeq

                if List.forall Option.isSome read then
                    Result.Ok(Some(SeedFanoutReading.Top(List.choose id read)))
                else
                    unreadable value
            | _ -> unreadable value
        | _ -> unreadable value
    | Some value -> unreadable value

/// Read a scope object's `price` field: what the graded selection was priced at before
/// it ran. ONE reader for the `test-scope` reply and the verdict file.
///
/// `Ok None` where the field is absent or `null`. `Error` for a shape this build cannot
/// read, which each caller turns into an unreadable scope.
let tryReadSelectionPrice
    (field: JsonElement option)
    : Result<FsHotWatch.TestPrune.SelectionPrice.Reading option, string> =
    let unreadable (value: JsonElement) =
        Result.Error $"a `price` this build cannot read (%s{value.GetRawText()})"

    let intOf (el: JsonElement) (name: string) =
        match el.TryGetProperty name with
        | true, n when n.ValueKind = JsonValueKind.Number ->
            match n.TryGetInt32() with
            | true, i -> Some i
            | _ -> None
        | _ -> None

    let estimateOf (el: JsonElement) =
        match el.TryGetProperty "estimateMs" with
        | true, n when n.ValueKind = JsonValueKind.Number -> Some(n.GetDouble())
        | _ -> None

    let projectsOf (el: JsonElement) =
        match el.TryGetProperty "unpricedProjects" with
        | true, projects when projects.ValueKind = JsonValueKind.Array ->
            let entries = projects.EnumerateArray() |> List.ofSeq

            if entries |> List.forall (fun p -> p.ValueKind = JsonValueKind.String) then
                Some(entries |> List.map _.GetString())
            else
                None
        | _ -> None

    match field with
    | None -> Result.Ok None
    | Some value when value.ValueKind = JsonValueKind.Null -> Result.Ok None
    | Some value when value.ValueKind = JsonValueKind.Object ->
        match estimateOf value, intOf value "pricedClasses", intOf value "unpricedClasses", projectsOf value with
        | Some estimate, Some priced, Some unpriced, Some projects ->
            Result.Ok(
                Some
                    { EstimateMs = estimate
                      PricedClasses = priced
                      UnpricedClasses = unpriced
                      UnpricedProjects = projects }
            )
        | _ -> unreadable value
    | Some value -> unreadable value

/// The test-prune plugin commands `confirm` speaks.
///
/// `RunCommand` dispatches on the COMMAND name — a plugin's own name is not a command
/// and resolves to nothing, so passing `"test-prune"` here would return the
/// unknown-command sentinel and `confirm` would read it as `ScopeUnknown` → exit 3.
///
/// They live HERE, next to the parser of their replies, because four call sites use
/// them (`confirm` and `confirm --run-once`, over two transports) and a literal spelled
/// independently at each is a literal three of them can spell wrong.
[<Literal>]
let TestScopeCommand = "test-scope"

[<Literal>]
let SetScopeCommand = "set-scope"

/// Ask what `check`'s impact selection WOULD have executed in the run
/// `confirm` widened to full — and whether it would have reached a test that run saw
/// fail.
///
/// `test-scope` says what DID run. This says what would NOT have, and the two are
/// separate commands rather than two fields of one reply on purpose: `test-scope` is on
/// the path that earns every verdict, and a second field there is a second way for the
/// reply that decides a merge to fail to parse.
[<Literal>]
let CheckReachCommand = "check-reach"

/// The `run-tests` command, with no filter and no project selection: run EVERY
/// configured test project. This is how `confirm` FORCES the run it demands rather
/// than merely asking for it (see `RunOnceCheck` / `IpcOutput.pollAndRender`).
[<Literal>]
let RunTestsCommand = "run-tests"

/// The `set-scope` payload that turns impact filtering OFF for the rest of the
/// session. A REQUEST, never evidence: `confirm` reads back what actually ran
/// (`TestScopeCommand`) and refuses anything less.
[<Literal>]
let FullSuiteScopeArgs = """{"scope":"full"}"""

/// The `set-scope` payload `confirm --from-records` sends: every project whole, or its full
/// green on record from a run a verdict graded green. A request like `FullSuiteScopeArgs`:
/// what answered is read back as the scope's cause (`FullSuiteCause.RecordsRequested`).
[<Literal>]
let RecordsScopeArgs = """{"scope":"records"}"""

/// The `set-scope` payload `check` sends for the run its daemon owes. A daemon whose
/// `tests.runOn` is `"request"` holds that run until asked; any other daemon already
/// launches it, and is left as it is.
[<Literal>]
let OwedRunScopeArgs = """{"scope":"owed"}"""

/// The `force-rebuild` command: make the NEXT build a real one, never a cache
/// replay.
///
/// The build cache key is a content merkle over SOURCE files only, so a cache hit
/// asserts "the outputs are up to date" on evidence that never covered the outputs.
/// After a working-copy flip (`jj new main`) the sources can match a previously-built
/// tree while `bin/` still holds the PREVIOUS tree's artifacts: the build replays "built
/// N projects (cached)" without running, TestPrune's freshness gate correctly sees stale
/// output and defers every affected project as "waiting on build", and neither side ever
/// moves. That deadlock blocked a production deploy three times.
///
/// `confirm` is the unfiltered verb, so it forces the build the same way it
/// already forces a from-disk scan and a full-suite run. Plain `check` keeps the cache
/// (and reports the residual honestly as incomplete/exit 2).
[<Literal>]
let ForceRebuildCommand = "force-rebuild"

let private tryParseUtcOpt (s: string) : DateTime option =
    match DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal) with
    | true, dt -> Some dt
    | false, _ -> None

let private tryParseUtcOr (fallback: DateTime) (s: string) : DateTime =
    match tryParseUtcOpt s with
    | Some dt -> dt
    | None -> fallback

/// One millisecond count of a `running` status, `awakeElapsedMs` or `quietElapsedMs`, taken in
/// the daemon's awake time (AUTOMATION-1489). `Ok None` when it is absent or `null` (an older
/// daemon, or one holding no stamp for this run), and the CLI then judges the wedge on the
/// wall age (`StatusView.runningClock`). `Error` when it is there and is not a whole,
/// non-negative count of milliseconds: a value this build cannot read is not a young run.
let private readAwakeMs (field: string) (el: JsonElement) : Result<TimeSpan option, string> =
    let unreadable =
        Result.Error $"a `running` status whose `%s{field}` is not a whole, non-negative count of milliseconds"

    match el.TryGetProperty field with
    | false, _ -> Ok None
    | true, v when v.ValueKind = JsonValueKind.Null -> Ok None
    | true, v when v.ValueKind = JsonValueKind.Number ->
        match v.TryGetInt64() with
        | true, ms when ms >= 0L -> Ok(Some(TimeSpan.FromMilliseconds(float ms)))
        | _ -> unreadable
    | true, _ -> unreadable

/// The wait for admission of a `running` status (FSHW-218). `Ok None` when it is absent (an
/// older daemon) or `null` (the run is not waiting). `Error` when it is there and cannot be
/// read: the run is then neither known to wait nor known to work.
let private readAdmissionWait (el: JsonElement) : Result<AdmissionWait option, string> =
    let unreadable =
        Result.Error "a `running` status whose `awaitingAdmission` cannot be read"

    // Absent from a daemon older than FSHW-238, which reports only a run's own wait.
    let awaited (wait: JsonElement) =
        match wait.TryGetProperty "behind" with
        | false, _ -> Some AwaitedRun.Itself
        | true, v when v.ValueKind = JsonValueKind.Null -> Some AwaitedRun.Itself
        | true, v when v.ValueKind = JsonValueKind.String -> Some(AwaitedRun.HeldBy(v.GetString()))
        | true, _ -> None

    match el.TryGetProperty "awaitingAdmission" with
    | false, _ -> Ok None
    | true, v when v.ValueKind = JsonValueKind.Null -> Ok None
    | true, v when v.ValueKind = JsonValueKind.Object ->
        match awaited v, Json.tryString v "since" |> Option.bind tryParseUtcOpt, readAwakeMs "awakeElapsedMs" v with
        | Some awaited, Some since, Ok(Some waitedFor) ->
            Ok(
                Some
                    { Awaited = awaited
                      Since = since
                      WaitedFor = waitedFor }
            )
        | _ -> unreadable
    | true, _ -> unreadable

/// The clock of a `running` status. A daemon that sent an age and no quiet time reported no
/// progress, so the whole age is its silence.
let private readRunningClock (el: JsonElement) : Result<RunningClock option, string> =
    match readAwakeMs "awakeElapsedMs" el, readAwakeMs "quietElapsedMs" el, readAdmissionWait el with
    | Result.Error why, _, _
    | _, Result.Error why, _
    | _, _, Result.Error why -> Result.Error why
    | Ok None, Ok _, Ok _ -> Ok None
    | Ok(Some age), Ok _, Ok(Some wait) ->
        Ok(
            Some
                { Age = age
                  Phase = RunPhase.AwaitingAdmission wait }
        )
    | Ok(Some age), Ok quiet, Ok None ->
        Ok(
            Some
                { Age = age
                  Phase = RunPhase.Working(Option.defaultValue age quiet) }
        )

/// Parse a tagged status object, e.g. {"tag":"running","since":"..."}, into the CLI-side
/// `StatusView`. TOTAL — every way of not understanding the element is a
/// `StatusView.Unreadable` carrying WHY, never a silent `Idle` and never a drop from the
/// map (which would hide that plugin from every reader of the map).
/// The verdict travels in `lastRun`, not here.
///
/// The `running` arm bites hardest: `since` and the clock are the ONLY inputs to
/// the wedge classifier (`pluginOutcomeOf` fires it on `StatusView.Running` and nowhere
/// else), so an unparseable `since` or awake age must read as unreadable rather than idle
/// or young — otherwise a WEDGED plugin becomes an idle one and wedge detection is
/// defeated by a timestamp.
let parseTaggedStatus (el: JsonElement) : StatusView =
    let unreadable (why: string) =
        StatusView.Unreadable $"unreadable plugin status: %s{why}"

    if el.ValueKind <> JsonValueKind.Object then
        unreadable $"expected a tagged object, got %A{el.ValueKind}"
    else
        match Json.tryString el "tag" with
        | Some "idle" -> StatusView.Idle
        | Some "running" ->
            match Json.tryString el "since" |> Option.bind tryParseUtcOpt with
            | Some since ->
                match readRunningClock el with
                | Ok clock -> StatusView.Running(since, clock)
                | Result.Error why -> unreadable why
            | None -> unreadable "a `running` status with no readable `since` — the wedge bound cannot be applied to it"
        | Some "completed" ->
            match Json.tryString el "at" |> Option.bind tryParseUtcOpt with
            | Some at -> StatusView.Completed at
            | None -> unreadable "a `completed` status with no readable `at`"
        | Some "failed" ->
            let err = Json.tryString el "error" |> Option.defaultValue ""
            let at = Json.tryString el "at" |> Option.bind tryParseUtcOpt

            match at with
            | Some dt -> StatusView.Failed(err, dt)
            | None -> StatusView.Failed(err, DateTime.UtcNow)
        | Some tag -> unreadable $"a status tag this build does not recognize: '%s{tag}'"
        | None -> unreadable "a status object with no `tag`"

/// Parse the status field of a plugin-status payload. Fail closed: see `parseTaggedStatus`.
let parseStatusField (el: JsonElement) : StatusView = parseTaggedStatus el

/// Parse a tagged RunOutcome object, e.g. {"tag":"failed","error":"..."}.
let parseTaggedOutcome (el: JsonElement) : RunOutcome option =
    if el.ValueKind <> JsonValueKind.Object then
        None
    else
        match Json.tryString el "tag" with
        | Some "completed" -> Some CompletedRun
        | Some "failed" ->
            let err = Json.tryString el "error" |> Option.defaultValue ""
            Some(FailedRun err)
        | Some "timedOut" ->
            let reason = Json.tryString el "reason" |> Option.defaultValue ""
            Some(TimedOut reason)
        // A `verifiedNothing` with no readable `detail` is still a verified-nothing run:
        // the CASE is the fact, the detail is its words. Defaulting the words, never
        // the case, keeps a mangled payload from reading as a pass.
        | Some "verifiedNothing" ->
            let detail = Json.tryString el "detail" |> Option.defaultValue ""
            Some(VerifiedNothing detail)
        | _ -> None

/// Parse a lastRun.outcome field (tagged-object shape).
///
/// An outcome tag this build does not recognize becomes `FailedRun`, NOT `CompletedRun`:
/// an unknown state is not a passing state, the same fail-closed rule as `Verdict.read`.
/// A daemon reporting a run outcome we have no name for has not told us the run
/// succeeded.
let parseOutcomeField (outcomeEl: JsonElement) : RunOutcome =
    match parseTaggedOutcome outcomeEl with
    | Some outcome -> outcome
    | None -> FailedRun "unrecognized outcome tag — this build cannot read the run's result"

/// Parse a single structured plugin-status JSON element.
let parsePluginStatusElement (el: JsonElement) : ParsedPluginStatus =
    let status =
        match el.TryGetProperty("status") with
        | true, s -> parseStatusField s
        // No `status` at all. Not idle — we were told nothing.
        | false, _ -> StatusView.Unreadable "unreadable plugin status: the payload carries no `status` field"

    let subtasks =
        match el.TryGetProperty("subtasks") with
        | true, arr when arr.ValueKind = JsonValueKind.Array ->
            [ for item in arr.EnumerateArray() ->
                  { Key = item.GetProperty("key").GetString()
                    Label = item.GetProperty("label").GetString()
                    StartedAt = tryParseUtcOr DateTime.UtcNow (item.GetProperty("startedAt").GetString()) } ]
        | _ -> []

    let activityTail =
        match el.TryGetProperty("activityTail") with
        | true, arr when arr.ValueKind = JsonValueKind.Array -> [ for item in arr.EnumerateArray() -> item.GetString() ]
        | _ -> []

    let lastRun =
        match el.TryGetProperty("lastRun") with
        | true, r when r.ValueKind = JsonValueKind.Object ->
            let startedAt =
                tryParseUtcOr DateTime.UtcNow (r.GetProperty("startedAt").GetString())

            let elapsedMs = r.GetProperty("elapsedMs").GetInt64()

            let outcome = parseOutcomeField (r.GetProperty("outcome"))

            let summary = Json.tryString r "summary"

            let tail =
                match r.TryGetProperty("activityTail") with
                | true, arr when arr.ValueKind = JsonValueKind.Array ->
                    [ for item in arr.EnumerateArray() -> item.GetString() ]
                | _ -> []

            // Parsed once here: only a positive count is a trim.
            let trim =
                match Json.tryInt r "activityDropped" with
                | Some n when n > 0 -> Trimmed n
                | _ -> Untrimmed

            Some
                { StartedAt = startedAt
                  Elapsed = TimeSpan.FromMilliseconds(float elapsedMs)
                  Outcome = outcome
                  Summary = summary
                  ActivityTail = tail
                  ActivityTrim = trim }
        | _ -> None

    let diagnostics: DiagnosticCounts =
        match el.TryGetProperty("diagnostics") with
        | true, d when d.ValueKind = JsonValueKind.Object ->
            let readInt (name: string) =
                Json.tryInt d name |> Option.defaultValue 0

            { Errors = readInt "errors"
              Warnings = readInt "warnings" }
        | _ -> DiagnosticCounts.empty

    { Status = status
      Subtasks = subtasks
      ActivityTail = activityTail
      LastRun = lastRun
      Diagnostics = diagnostics }

/// Parse the top-level JSON object returned by GetStatus into structured per-plugin
/// status — or say, in a NAMED case, that it could not be read.
///
/// AN UNREADABLE MAP IS NOT AN EMPTY ONE. Swallowing a `JsonException` and returning
/// `Map.empty` would make every plugin vanish — nothing Failed, nothing Running — and
/// any verdict computed over a clean ledger would stay green. `Map.empty` is a CLAIM
/// ("no plugin has anything to say"); a parse failure is the absence of one. Same
/// shape as `Verdict.read`.
///
/// Only `JsonException` is caught. A real programming bug (null, ArgumentException)
/// still propagates — a fail-closed reader is not a bug-swallowing one.
let parsePluginStatuses (json: string) : Result<Map<string, ParsedPluginStatus>, string> =
    try
        use doc = JsonDocument.Parse(json)

        [ for prop in doc.RootElement.EnumerateObject() do
              if prop.Value.ValueKind = JsonValueKind.Object then
                  prop.Name, parsePluginStatusElement prop.Value ]
        |> Map.ofList
        |> Result.Ok
    with :? JsonException as ex ->
        FsHotWatch.Logging.warn "ipc-parsing" $"Failed to parse plugin-status JSON (schema drift?): %s{ex.Message}"
        Result.Error $"the daemon's plugin-status payload could not be parsed (schema drift?): %s{ex.Message}"

/// The heap valve's report in a GetDiagnostics reply: `Some` once the daemon's
/// backstop collection has fired, which means its allocation has regressed.
let heapValveOf (json: string) : string option =
    try
        use doc = JsonDocument.Parse(json)
        Json.tryString doc.RootElement "heapValve"
    with :? JsonException ->
        None

/// The session's snapshot in a GetDiagnostics reply (ADR-046): `None` from a daemon that
/// sends none, or when it cannot be read.
let snapshotOf (json: string) : FsHotWatch.SnapshotEpoch.SnapshotStatus option =
    try
        use doc = JsonDocument.Parse(json)

        Json.tryProp doc.RootElement "snapshot"
        |> Option.bind FsHotWatch.SnapshotEpoch.SnapshotStatus.tryRead
    with :? JsonException ->
        None

/// Whether the daemon checks batches as they arrive or waits for a client after a VCS
/// operation (AUTOMATION-1705): `None` from a daemon that sends no `vcs`, or when it
/// cannot be read.
let vcsOf (json: string) : FsHotWatch.VcsQuiet.Notice option =
    try
        use doc = JsonDocument.Parse(json)

        Json.tryProp doc.RootElement "vcs"
        |> Option.bind FsHotWatch.VcsQuiet.Notice.tryRead
    with :? JsonException ->
        None

/// The daemon's publication counts in a GetDiagnostics reply (ADR-044): `None` from a
/// daemon that sends none, or when they cannot be read.
let publicationsOf (json: string) : FsHotWatch.ProjectModel.Publications option =
    try
        use doc = JsonDocument.Parse(json)

        Json.tryProp doc.RootElement "publications"
        |> Option.bind FsHotWatch.ProjectModelWire.tryReadPublications
    with :? JsonException ->
        None

/// Project a ParsedPluginStatus map to plain StatusView values.
let statusOnly (parsed: Map<string, ParsedPluginStatus>) : Map<string, StatusView> =
    parsed |> Map.map (fun _ p -> p.Status)

/// Parse the JSON response from GetDiagnostics RPC.
let parseDiagnosticsResponse (json: string) : DiagnosticsResponse =
    use doc = JsonDocument.Parse(json)
    let root = doc.RootElement

    let count =
        match root.TryGetProperty("count") with
        | true, v -> v.GetInt32()
        | false, _ -> 0

    let files =
        match root.TryGetProperty("files") with
        | true, filesEl ->
            [ for prop in filesEl.EnumerateObject() do
                  let entries =
                      [ for entry in prop.Value.EnumerateArray() do
                            { Plugin = entry.GetProperty("plugin").GetString()
                              Message = entry.GetProperty("message").GetString()
                              Severity =
                                entry.GetProperty("severity").GetString()
                                |> DiagnosticSeverity.fromString
                                |> Option.defaultValue DiagnosticSeverity.Error
                              Line = entry.GetProperty("line").GetInt32()
                              Column = entry.GetProperty("column").GetInt32()
                              Detail = Json.tryString entry "detail" } ]

                  prop.Name, entries ]
            |> Map.ofList
        | false, _ -> Map.empty

    let statuses =
        match root.TryGetProperty("statuses") with
        | true, statusEl ->
            [ for prop in statusEl.EnumerateObject() do
                  if prop.Value.ValueKind = JsonValueKind.Object then
                      prop.Name, parsePluginStatusElement prop.Value ]
            |> Map.ofList
        | false, _ -> Map.empty

    // Coverage backstop: a present, numeric `unchecked` field maps to Complete (0)
    // or Incomplete (>0); a MISSING or non-numeric field maps to Unknown — never
    // Complete. So an old daemon that doesn't send the field, or a schema/parse gap,
    // can never read as green. `uncheckedFiles` only names what `unchecked` counts: a
    // daemon that sends no names is as incomplete as one that does.
    let uncheckedNamed =
        match root.TryGetProperty("uncheckedFiles") with
        | true, v when v.ValueKind = JsonValueKind.Array ->
            [ for name in v.EnumerateArray() do
                  if name.ValueKind = JsonValueKind.String then
                      name.GetString() ]
        | _ -> []

    let coverage =
        match root.TryGetProperty("unchecked") with
        | true, v when v.ValueKind = JsonValueKind.Number ->
            match v.TryGetInt32() with
            | true, 0 -> Complete
            | true, n ->
                match FsHotWatch.UncheckedFiles.tryCreate n uncheckedNamed with
                | Some unchecked -> Incomplete unchecked
                | None -> Unknown
            | false, _ -> Unknown
        | _ -> Unknown

    { Count = count
      Files = files
      Statuses = statuses
      Coverage = coverage
      ProjectModel = ProjectModelReading.ofReply root }

/// One receipt the daemon publishes for a project model: which run earned it, which model
/// generation it belongs to, and every reason it refuses a green.
///
/// `RunId = None` is the analysis-only daemon's own receipt: it runs no tests, so no run
/// can name it. A receipt with refusals is still evidence — of what ran — so it is
/// carried rather than dropped, and the refusals are what deny the green.
type ModelReceipt =
    { RunId: Guid option
      Generation: int64
      Refusals: string list }

/// What a `test-scope` reply says about the evidence for the run it grades, read from the
/// same plugin state as that run, so the run and its evidence are one snapshot.
[<RequireQualifiedAccess>]
type GradedEvidenceReading =
    /// The reply carries no such field: a daemon older than it, or no reply at all. The
    /// verdict then looks the graded run up in the diagnostics ledger.
    | NotReported
    /// The evidence the daemon holds for the graded run under its current model. `None`
    /// when it holds none, or sent an entry this build cannot read: no evidence, which
    /// refuses the green.
    | Reported of ModelReceipt option

/// Read a `test-scope` reply's `evidence` field (`{runId, modelGeneration, refusals}`).
/// Absent is `NotReported`; `null`, or an entry without a parseable run id and
/// generation, is `Reported None`: an entry that cannot be placed is not evidence.
/// The `outcomeKeys` object of a `test-scope` reply (ADR-059 step 7b): project to outcome
/// key. A value that is not a key is dropped, never looked up; anything but an object is
/// `None`.
let tryReadOutcomeKeys (field: JsonElement option) : Map<string, ActionKey.KeyValue> option =
    match field with
    | Some keys when keys.ValueKind = JsonValueKind.Object ->
        keys.EnumerateObject()
        |> Seq.choose (fun p ->
            if p.Value.ValueKind = JsonValueKind.String then
                ActionKey.KeyValue.tryParse (p.Value.GetString())
                |> Option.map (fun key -> p.Name, key)
            else
                None)
        |> Map.ofSeq
        |> Some
    | _ -> None

let tryReadGradedEvidence (field: JsonElement option) : GradedEvidenceReading =
    match field with
    | None -> GradedEvidenceReading.NotReported
    | Some value when value.ValueKind = JsonValueKind.Object ->
        let runId =
            Json.tryString value "runId"
            |> Option.bind (fun s ->
                match Guid.TryParse s with
                | true, parsed -> Some parsed
                | _ -> None)

        let generation =
            match value.TryGetProperty("modelGeneration") with
            | true, v when v.ValueKind = JsonValueKind.Number ->
                match v.TryGetInt64() with
                | true, n -> Some n
                | _ -> None
            | _ -> None

        let refusals =
            match value.TryGetProperty("refusals") with
            | true, v when v.ValueKind = JsonValueKind.Array ->
                [ for reason in v.EnumerateArray() do
                      if reason.ValueKind = JsonValueKind.String then
                          yield reason.GetString() ]
            | _ -> []

        match runId, generation with
        | Some runId, Some generation ->
            GradedEvidenceReading.Reported(
                Some
                    { RunId = Some runId
                      Generation = generation
                      Refusals = refusals }
            )
        | _ -> GradedEvidenceReading.Reported None
    | Some _ -> GradedEvidenceReading.Reported None

/// What the last completed test run covered, AND WHICH RUN IT WAS.
///
/// The run id is what lets the verdict DECLARE which CTRF reports are this run's
/// (they are the files in `.fshw/test-runs/<runId>/`) instead of inferring
/// membership from mtimes, which turns a directory listing into a forensics exercise.
type TestRunReport =
    {
        Scope: TestScope
        /// `None` when no run has completed in this daemon session — in which case
        /// there is no run directory, and that ABSENCE is itself the fact.
        ///
        /// It is ONE run of the several a check provokes — the one the
        /// daemon's evidence receipt names, which is what a verdict is graded from. It
        /// is NOT the answer to "what did this check execute": see `CheckRuns`.
        RunId: Guid option
        /// Every run the daemon has COMPLETED in this session, newest
        /// first, exactly as the daemon declared them — never inferred from mtimes.
        /// Truncated on the wire (`SessionRunsOnTheWire`).
        ///
        /// EMPTY from a daemon that predates the field, which must read as "this daemon
        /// does not say", never as "there were no other runs".
        SessionRuns: Guid list
        /// The runs THIS CHECK is accountable for: the session runs the
        /// daemon had not yet completed when the check began. Computed by the check
        /// driver (`TestRunEvidence.attribute`) by diffing `SessionRuns` against the
        /// baseline it read before its scan — so membership is DECLARED at both ends,
        /// and a run belonging to an earlier check cannot be adopted by this one.
        ///
        /// EMPTY on a report nobody has attributed yet, and on the abort paths, where
        /// the check never got far enough to ask.
        CheckRuns: Guid list
        /// The change that SELECTED the last run's tests, truncated on the wire.
        /// Empty from a daemon older than this field, and empty when nothing has
        /// triggered a run yet — both mean "cannot say", and both must render as
        /// silence rather than as "nothing triggered it".
        Seeds: string list
        /// How many seeds there really were, before `Seeds` was truncated. Lets a
        /// report say "and 12 more" instead of implying the short list is all of
        /// them. Zero from an older daemon.
        SeedCount: int
        /// The full-suite baseline the daemon's greens are relative to.
        /// `NotReported` from a daemon that predates the field — which `CheckVerdict`
        /// refuses to call green, exactly as it refuses a scope it could not read.
        Baseline: BaselineReading
        /// The changed files whose changes selected no tests, and why. `None` where the
        /// daemon did not say (one older than the field, or no reply at all); `Some []`
        /// is its positive "none".
        NotSelected: NotSelectedFile list option
        /// Which cause selected each project of the run. `None` where the daemon did not
        /// say (one older than the field, no reply, or a run that selected nothing).
        SelectedBy: ProjectAttribution list option
        /// The seeds that alone selected the most tests, or why they were not ranked.
        /// `None` where the daemon did not say.
        SeedFanout: SeedFanoutReading option
        /// What the graded selection was priced at before it ran. `None` where the daemon
        /// did not say.
        Price: FsHotWatch.TestPrune.SelectionPrice.Reading option
        /// The evidence the daemon holds for `RunId`, from the same reply.
        GradedEvidence: GradedEvidenceReading
        /// Each project's full-run outcome-store key over the tree as it is now, as the
        /// daemon computed it (ADR-059 step 7b). `None` when the reply did not say: an older
        /// daemon, a run in flight, or no reply at all. Read by the shadow verdict only.
        OutcomeKeys: Map<string, ActionKey.KeyValue> option
    }

module TestRunReport =
    /// A report carrying ONLY a scope — for the paths where no run was observed at
    /// all: the command threw, the transport faulted, the check aborted before the
    /// scope could be read.
    ///
    /// Exists so those sites state the one fact they have instead of spelling out
    /// every empty field. Five of them had to be edited by hand when `Seeds` was
    /// added; with this, the next field is one edit, and no call site can quietly
    /// invent a value for something it never learned.
    let ofScopeOnly (scope: TestScope) : TestRunReport =
        { Scope = scope
          RunId = None
          SessionRuns = []
          CheckRuns = []
          Seeds = []
          SeedCount = 0
          Baseline = BaselineReading.NotReported
          NotSelected = None
          SelectedBy = None
          SeedFanout = None
          Price = None
          GradedEvidence = GradedEvidenceReading.NotReported
          OutcomeKeys = None }

    /// The report for a daemon/host with NO `test-scope` command: no
    /// test projects are configured, so there is no scope, no run, and nothing a
    /// baseline could vouch for. The ONE path that may state `NoTestSuite` — a transport
    /// fault or an older daemon must not reach it.
    let noTestSuite: TestRunReport =
        { ofScopeOnly ScopeUnknown with
            Baseline = BaselineReading.NoTestSuite }

/// Parse the JSON reply from the test-prune `test-scope` command.
///
/// Fails CLOSED in every direction — nothing here can round UP to `FullSuite` — but the
/// two ways of not getting a scope are kept APART, because the inner loop must treat
/// them differently:
///
///   * `running` and `settling` are ANSWERS: a run is in flight (its worker is live, or
///     its result has not been folded yet), so no scope has been earned yet.
///     `ScopeUnknown`, which `check` tolerates. (An `{"error": ...}` reply from a daemon
///     with no test-prune plugin never reaches here — both transports detect the
///     unknown-command sentinel first.)
///   * ANY other unrecognized reply is a FAILURE to get one: not JSON, a shape from
///     another version, or a daemon contradicting its own counts ("full", 2 of 4 — the
///     counts are the evidence and the label is not). `ScopeUnreadable`, which BOTH
///     modes refuse (see the case's docs).
let parseTestRunReport (json: string) : TestRunReport =
    try
        use doc = JsonDocument.Parse(json)
        let root = doc.RootElement

        let readInt = Json.tryInt root

        let noTestsReason () =
            let symbols =
                match root.TryGetProperty("uncoveredSymbols") with
                | true, value when value.ValueKind = JsonValueKind.Array ->
                    value.EnumerateArray()
                    |> Seq.choose (fun item ->
                        if item.ValueKind = JsonValueKind.String then
                            Some(item.GetString())
                        else
                            None)
                    |> Seq.toList
                | _ -> []

            // Absent from an older daemon — silence, never a claim.
            let unrunnable: UnrunnableCoverage =
                { SymbolCount = readInt "unrunnableSymbolCount" |> Option.defaultValue 0
                  Projects =
                    match root.TryGetProperty("unrunnableProjects") with
                    | true, value when value.ValueKind = JsonValueKind.Array ->
                        value.EnumerateArray()
                        |> Seq.choose (fun item ->
                            if item.ValueKind = JsonValueKind.String then
                                Some(item.GetString())
                            else
                                None)
                        |> Seq.toList
                    | _ -> [] }

            NoTestsReason.ofToken
                (Json.tryString root "noTestsReason")
                (Json.tryString root "noTestsDetail")
                symbols
                (readInt "uncoveredSymbolCount" |> Option.defaultValue (List.length symbols))
                unrunnable

        let unrecognized =
            ScopeUnreadable $"the daemon's `%s{TestScopeCommand}` reply is not a scope this build recognizes"

        let scope =
            match Json.tryString root "kind" with
            | Some "running"
            | Some "settling" -> ScopeUnknown
            | Some label ->
                TestScope.tryOfCounts
                    label
                    (readInt "ranProjects")
                    (readInt "totalProjects")
                    (Json.tryProp root "cause")
                    noTestsReason
                |> Option.defaultValue unrecognized
            | None -> unrecognized

        let runId =
            Json.tryString root "runId"
            |> Option.bind (fun s ->
                match Guid.TryParse s with
                | true, g -> Some g
                | _ -> None)

        // Absent seeds are NOT a shape this build fails to recognize — an older
        // daemon simply does not send them. They must degrade to silence, never to
        // `ScopeUnreadable`: a diagnostic nicety may not be able to turn a check
        // into a refusal.
        let seeds =
            match root.TryGetProperty("seeds") with
            | true, v when v.ValueKind = JsonValueKind.Array ->
                v.EnumerateArray()
                |> Seq.choose (fun el ->
                    if el.ValueKind = JsonValueKind.String then
                        Some(el.GetString())
                    else
                        None)
                |> Seq.toList
            | _ -> []

        let seedCount =
            match readInt "seedCount" with
            | Some n when n >= 0 -> n
            | _ -> List.length seeds

        // Absent from a daemon that predates the field — silence, not
        // "there was one run". An unparseable entry is DROPPED rather than allowed to
        // fail the reply: a diagnostic list may not turn a check into a refusal.
        let sessionRuns =
            match root.TryGetProperty("runIds") with
            | true, v when v.ValueKind = JsonValueKind.Array ->
                v.EnumerateArray()
                |> Seq.choose (fun el ->
                    if el.ValueKind = JsonValueKind.String then
                        match Guid.TryParse(el.GetString()) with
                        | true, g -> Some g
                        | _ -> None
                    else
                        None)
                |> Seq.toList
            | _ -> []

        // Fails CLOSED like the scope: a `baseline` object this build
        // cannot read is `NotReported`, never `Valid`; a stated `baselineAbsent` is the
        // daemon's own reason and is carried verbatim.
        let baseline =
            match root.TryGetProperty("baseline"), root.TryGetProperty("baselineAbsent") with
            | (true, b), _ when b.ValueKind = JsonValueKind.Object ->
                let runId =
                    Json.tryString b "runId"
                    |> Option.bind (fun s ->
                        match Guid.TryParse s with
                        | true, g -> Some g
                        | _ -> None)

                let earnedAt =
                    Json.tryString b "earnedAt"
                    |> Option.bind (fun s ->
                        match DateTime.TryParse(s, null, Globalization.DateTimeStyles.RoundtripKind) with
                        | true, d -> Some d
                        | _ -> None)

                let projects =
                    match b.TryGetProperty("projects") with
                    | true, p when p.ValueKind = JsonValueKind.Array -> Some(p.GetArrayLength())
                    | _ -> None

                match runId, earnedAt, projects with
                | Some runId, Some earnedAt, Some projects ->
                    BaselineReading.Valid
                        { RunId = runId
                          EarnedAt = earnedAt
                          Projects = projects }
                | _ -> BaselineReading.NotReported
            | _, (true, reason) when reason.ValueKind = JsonValueKind.String ->
                BaselineReading.Absent(reason.GetString())
            | _ -> BaselineReading.NotReported

        // A `notSelected` this build cannot read fails the scope closed: a reply that
        // names files the selection withheld, in words this build does not know, has not
        // told it what the run covered.
        let scope, notSelected =
            match tryReadNotSelected (Json.tryProp root "notSelected") with
            | Result.Ok notSelected -> scope, notSelected
            | Result.Error reason -> ScopeUnreadable $"the daemon's `%s{TestScopeCommand}` reply has %s{reason}", None

        // The same for a `selectedBy` this build cannot read.
        let scope, selectedBy =
            match tryReadSelectedBy (Json.tryProp root "selectedBy") with
            | Result.Ok selectedBy -> scope, selectedBy
            | Result.Error reason -> ScopeUnreadable $"the daemon's `%s{TestScopeCommand}` reply has %s{reason}", None

        // And for a `seedFanout`.
        let scope, seedFanout =
            match tryReadSeedFanout (Json.tryProp root "seedFanout") with
            | Result.Ok seedFanout -> scope, seedFanout
            | Result.Error reason -> ScopeUnreadable $"the daemon's `%s{TestScopeCommand}` reply has %s{reason}", None

        // And for a `price`.
        let scope, price =
            match tryReadSelectionPrice (Json.tryProp root "price") with
            | Result.Ok price -> scope, price
            | Result.Error reason -> ScopeUnreadable $"the daemon's `%s{TestScopeCommand}` reply has %s{reason}", None

        { Scope = scope
          RunId = runId
          SessionRuns = sessionRuns
          // Attribution is the DRIVER's to make: it is the only party that knows what
          // the daemon had already run before this check started. A parser that guessed
          // would hand every check the whole session.
          CheckRuns = []
          Seeds = seeds
          SeedCount = seedCount
          Baseline = baseline
          NotSelected = notSelected
          SelectedBy = selectedBy
          SeedFanout = seedFanout
          Price = price
          GradedEvidence = tryReadGradedEvidence (Json.tryProp root "evidence")
          OutcomeKeys = tryReadOutcomeKeys (Json.tryProp root "outcomeKeys") }
    with ex ->
        TestRunReport.ofScopeOnly (
            ScopeUnreadable $"the daemon's `%s{TestScopeCommand}` reply could not be parsed: %s{ex.Message}"
        )

/// Did the impact selection `check` WOULD have used reach a test this
/// run saw fail?
///
/// The one question a `confirm` can answer for free about `check`. `confirm` widens the
/// scope to full BEFORE the scan that provokes the run, so the impact selection is
/// computed, discarded, and — until it was retained — unrecoverable: `check` and
/// `confirm` are separate invocations, and a day of running them side by side
/// (2026-08-06) produced not one clean pair because the tree moved between every one.
///
/// It is a claim about REACH and nothing else. A test that failed here failed inside a
/// full suite; whether it would also have failed in a narrower run — order, isolation, a
/// shared fixture — cannot be observed from one execution and is never asserted. That is
/// what the verdict's `basis` field exists to tell a reader.
type CheckReach =
    /// At least one test this run saw fail is inside the retained selection: `check`
    /// would have executed it, and would have been red for the same reason.
    | ReachedAFailure of failingSuites: string list
    /// The run saw tests fail; the retained selection reaches NONE of them. `check` would
    /// have gone green over a tree with a real failure in it — the missed-failure defect,
    /// caught on the same tree that produced it.
    | ReachedNoFailure of missed: MissedFailure list
    /// No test failed, so there was no failure for a selection to reach. Distinct from
    /// `ReachedNoFailure`: nothing was missed because nothing was there.
    | NoFailuresToReach
    /// The reach could not be decided, and says why. Refused rather than guessed: a guess
    /// in either direction invents a comparison, and a guess in the reaching direction
    /// invents an AGREEMENT — the one reading this record must never manufacture.
    | ReachUnknown of reason: string

and MissCause =
    | ProjectNotSelected
    | ClassNotInFilter
    | UnknownMissCause of token: string

and MissedFailure =
    { Project: string
      Class: string
      Cause: MissCause }

type FailureRecall =
    | FailureRecallMeasured of reached: int * total: int * threshold: float * acceptable: bool
    | FailureRecallNotMeasurable of reason: string

/// The `check-reach` reply, parsed.
type CheckReachReport =
    {
        /// The run the projection belongs to. Compared with the run the VERDICT is about,
        /// so a projection left over from an earlier run can never be attached to a later
        /// one. `None` when the daemon did not name a run — which is itself a mismatch.
        RunId: Guid option
        /// What `check` would have covered, in the same shape `test-scope` reports what
        /// actually ran. `ScopeUnreadable` where there is no retained selection to
        /// describe.
        Scope: TestScope
        Reach: CheckReach
        Recall: FailureRecall
    }

/// Whether there is a projection to read at all. Absence is a VALUE — a daemon with no
/// `check-reach` command, a reply that would not parse, a session with no completed run —
/// because every one of those must reach the verdict as "nothing was compared" and none
/// of them may reach it as "they agreed".
type CheckReachReading =
    | ReachRecorded of CheckReachReport
    | ReachUnavailable of reason: string

/// Parse a `check-reach` reply. TOTAL and FAIL-CLOSED: every way of not understanding the
/// reply lands on `ReachUnavailable` or `ReachUnknown`, never on a reach that claims the
/// selection covered anything.
let parseCheckReach (json: string) : CheckReachReading =
    try
        use doc = JsonDocument.Parse(json)
        let root = doc.RootElement

        let readInt = Json.tryInt root

        let recorded =
            match root.TryGetProperty("recorded") with
            | true, v when v.ValueKind = JsonValueKind.True -> true
            | _ -> false

        if not recorded then
            ReachUnavailable(
                Json.tryString root "reason"
                |> Option.defaultValue $"the daemon's `%s{CheckReachCommand}` reply records no projection"
            )
        else
            let reason =
                Json.tryString root "reason"
                |> Option.defaultValue "the daemon did not say why the reach could not be decided"

            let failingSuites =
                match root.TryGetProperty("failingSuites") with
                | true, v when v.ValueKind = JsonValueKind.Array ->
                    v.EnumerateArray()
                    |> Seq.choose (fun el ->
                        if el.ValueKind = JsonValueKind.String then
                            Some(el.GetString())
                        else
                            None)
                    |> Seq.toList
                | _ -> []

            let missed =
                match root.TryGetProperty("missed") with
                | true, value when value.ValueKind = JsonValueKind.Array ->
                    value.EnumerateArray()
                    |> Seq.choose (fun item ->
                        match Json.tryString item "project", Json.tryString item "class" with
                        | Some project, Some className ->
                            let cause =
                                match Json.tryString item "cause" with
                                | Some "project-not-selected" -> ProjectNotSelected
                                | Some "class-not-in-filter" -> ClassNotInFilter
                                | Some token -> UnknownMissCause token
                                | None -> UnknownMissCause "unstated"

                            Some
                                { Project = project
                                  Class = className
                                  Cause = cause }
                        | _ -> None)
                    |> Seq.toList
                | _ -> []

            let reach =
                match Json.tryString root "reach" with
                | Some "reached-a-failure" when not (List.isEmpty failingSuites) -> ReachedAFailure failingSuites
                // A reach that claims a failure and names no suite is not a reading this
                // build can record: the classification and the evidence for it travel
                // together or not at all.
                | Some "reached-a-failure" ->
                    ReachUnknown "the daemon reported a reached failure but named no failing suite"
                | Some "reached-no-failure" -> ReachedNoFailure missed
                | Some "no-failures-to-reach" -> NoFailuresToReach
                | Some "unknown" -> ReachUnknown reason
                | Some other ->
                    ReachUnknown $"the daemon reported reach '%s{other}', which this build does not understand"
                | None -> ReachUnknown "the daemon's reply does not say what the selection reached"

            let scope =
                Json.tryString root "kind"
                |> Option.bind (fun label ->
                    // The projection names no cause: it is what `check` WOULD have run, and
                    // no run was launched to have one.
                    TestScope.tryOfCounts label (readInt "ranProjects") (readInt "totalProjects") None (fun () ->
                        NoTestsReason.Unstated))
                |> Option.defaultValue (
                    ScopeUnreadable "the daemon reported no scope for the selection `check` would have used"
                )

            let runId =
                Json.tryString root "runId"
                |> Option.bind (fun s ->
                    match Guid.TryParse s with
                    | true, g -> Some g
                    | _ -> None)

            let recall =
                match root.TryGetProperty("conditionalFailureRecall") with
                | true, value when value.ValueKind = JsonValueKind.Object ->
                    let measured =
                        match value.TryGetProperty("measured") with
                        | true, flag when flag.ValueKind = JsonValueKind.True -> true
                        | _ -> false

                    let nestedInt = Json.tryInt value

                    if measured then
                        match
                            nestedInt "reached",
                            nestedInt "total",
                            value.TryGetProperty("threshold"),
                            value.TryGetProperty("acceptable")
                        with
                        | Some reached, Some total, (true, threshold), (true, acceptable) when
                            total > 0
                            && reached >= 0
                            && reached <= total
                            && threshold.ValueKind = JsonValueKind.Number
                            && (acceptable.ValueKind = JsonValueKind.False
                                || acceptable.ValueKind = JsonValueKind.True)
                            ->
                            let thresholdValue = threshold.GetDouble()
                            let acceptableValue = acceptable.GetBoolean()

                            if thresholdValue = 1.0 && acceptableValue = (reached = total) then
                                FailureRecallMeasured(reached, total, thresholdValue, acceptableValue)
                            else
                                FailureRecallNotMeasurable
                                    "the daemon's recall threshold or acceptance flag is inconsistent"
                        | _ -> FailureRecallNotMeasurable "the daemon's measured recall fields are invalid"
                    else
                        FailureRecallNotMeasurable(
                            Json.tryString value "reason"
                            |> Option.defaultValue "the daemon did not produce a measurable recall denominator"
                        )
                | _ -> FailureRecallNotMeasurable "the daemon predates measured failure recall"

            ReachRecorded
                { RunId = runId
                  Scope = scope
                  Reach = reach
                  Recall = recall }
    with ex ->
        ReachUnavailable $"the daemon's `%s{CheckReachCommand}` reply could not be parsed: %s{ex.Message}"

// ---------------------------------------------------------------------------
// Wall-time attribution rework. The daemon's OWN account of where its wall time went.
// ---------------------------------------------------------------------------

/// The phase ledger a daemon serves beside its plugin statuses (`daemonPhases` on the
/// diagnostics response) — every phase it spent wall time in, its own and every
/// plugin's `Running` interval, superseded runs included. `NotServed` is an older
/// daemon (or an embedder) that carries no ledger: the verdict then falls back to
/// each plugin's `lastRun`, and says so through its coverage rather than pretending.
/// Whether this daemon offers evidence receipts at all, and the ones it holds.
/// `NotOffered` is a daemon with no evidence-minting plugin registered (or one older than
/// receipts): it owes none, so the receipt rule says nothing about it. `Offered []` is a
/// daemon that owes one and holds none, which refuses a green.
[<RequireQualifiedAccess>]
type ReceiptLedger =
    | NotOffered
    | Offered of ModelReceipt list

[<RequireQualifiedAccess>]
type DaemonEvidence =
    | NotServed
    | Served of phases: FsHotWatch.DaemonPhases.PhaseRecord list * receipts: ReceiptLedger

module DaemonEvidence =
    /// The receipts of an in-process host (`--run-once`), read from one publication so a
    /// receipt cannot belong to a different snapshot than the work it retired.
    let receiptsOfHost (host: FsHotWatch.PluginHost.PluginHost) : ModelReceipt list =
        let snapshot = host.WorkSnapshot

        [ for evidence in snapshot.Evidence do
              yield
                  { RunId = Some evidence.RunId
                    Generation = evidence.Generation
                    Refusals = evidence.FailureReasons }
          for analysis in snapshot.AnalysisEvidence do
              yield
                  { RunId = None
                    Generation = analysis.Generation
                    Refusals = analysis.FailureReasons } ]

    /// The ledger of an in-process host (`--run-once`), read now.
    let ofHost (host: FsHotWatch.PluginHost.PluginHost) : DaemonEvidence =
        let receipts =
            if host.WorkSnapshot.OffersEvidence then
                ReceiptLedger.Offered(receiptsOfHost host)
            else
                ReceiptLedger.NotOffered

        DaemonEvidence.Served(host.Phases.Snapshot(DateTime.UtcNow), receipts)

    /// The receipts a diagnostics response carries. An entry without a readable
    /// generation, or with a `runId` this build cannot parse, is DROPPED: a receipt that
    /// cannot be placed is not evidence, and its absence refuses the green.
    let parseReceipts (root: JsonElement) : ReceiptLedger =
        match root.TryGetProperty("modelReceipts") with
        | true, receipts when receipts.ValueKind = JsonValueKind.Array ->
            [ for receipt in receipts.EnumerateArray() do
                  if receipt.ValueKind = JsonValueKind.Object then
                      let generation =
                          match receipt.TryGetProperty("modelGeneration") with
                          | true, v when v.ValueKind = JsonValueKind.Number ->
                              match v.TryGetInt64() with
                              | true, n -> Some n
                              | _ -> None
                          | _ -> None

                      // Absent or null names the analysis-only receipt; anything else must
                      // parse as the run that earned it.
                      let runId =
                          match receipt.TryGetProperty("runId") with
                          | true, v when v.ValueKind = JsonValueKind.Null -> Ok None
                          | true, v when v.ValueKind = JsonValueKind.String ->
                              match Guid.TryParse(v.GetString()) with
                              | true, parsed -> Ok(Some parsed)
                              | _ -> Result.Error "unparseable runId"
                          | true, _ -> Result.Error "runId is not a string"
                          | false, _ -> Ok None

                      let refusals =
                          match receipt.TryGetProperty("refusals") with
                          | true, v when v.ValueKind = JsonValueKind.Array ->
                              [ for reason in v.EnumerateArray() do
                                    if reason.ValueKind = JsonValueKind.String then
                                        yield reason.GetString() ]
                          | _ -> []

                      match generation, runId with
                      | Some generation, Ok runId ->
                          yield
                              { RunId = runId
                                Generation = generation
                                Refusals = refusals }
                      | _ -> () ]
            |> ReceiptLedger.Offered
        | _ -> ReceiptLedger.NotOffered

    /// The `daemonPhases` array of a diagnostics response. Entries that do not carry a
    /// scope, a parseable start and an elapsed time are dropped: a phase that cannot be
    /// placed is not evidence, and the coverage it fails to explain surfaces as a gap.
    let parse (json: string) : DaemonEvidence =
        try
            use doc = JsonDocument.Parse(json)
            let root = doc.RootElement

            match root.ValueKind, root.TryGetProperty("daemonPhases") with
            | JsonValueKind.Object, (true, phases) when phases.ValueKind = JsonValueKind.Array ->
                [ for phase in phases.EnumerateArray() do
                      if phase.ValueKind = JsonValueKind.Object then
                          let scope = Json.tryString phase "scope"

                          let startedAt =
                              match Json.tryString phase "startedAt" with
                              | Some s ->
                                  match
                                      DateTime.TryParse(
                                          s,
                                          Globalization.CultureInfo.InvariantCulture,
                                          Globalization.DateTimeStyles.AdjustToUniversal
                                          ||| Globalization.DateTimeStyles.AssumeUniversal
                                      )
                                  with
                                  | true, parsed -> Some parsed
                                  | _ -> None
                              | None -> None

                          let elapsedMs =
                              match phase.TryGetProperty("elapsedMs") with
                              | true, v when v.ValueKind = JsonValueKind.Number ->
                                  match v.TryGetInt64() with
                                  | true, n -> Some n
                                  | _ -> None
                              | _ -> None

                          match scope, startedAt, elapsedMs with
                          | Some scope, Some startedAt, Some elapsedMs ->
                              yield
                                  ({ Scope = scope
                                     StartedAt = startedAt
                                     Elapsed = TimeSpan.FromMilliseconds(float elapsedMs)
                                     Detail = Json.tryString phase "detail" }
                                  : FsHotWatch.DaemonPhases.PhaseRecord)
                          | _ -> () ]
                |> fun phases -> DaemonEvidence.Served(phases, parseReceipts root)
            | _ -> DaemonEvidence.NotServed
        with :? JsonException ->
            DaemonEvidence.NotServed

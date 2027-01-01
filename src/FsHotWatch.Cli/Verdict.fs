/// The verdict as a FILE — `.fshw/verdict.json`.
///
/// An agent should learn the verdict by READING STATE, not by spawning a CLI and not
/// by grepping a progress display written for a human. An extra `check`/`test-rerun`
/// spawned to double-check a verdict perturbs the daemon's busy accounting and can
/// produce the next content-free green; a file read cannot, and costs no ~1-3s dotnet
/// spawn per poll.
///
/// THE PROPERTY THAT MAKES IT SAFE. A file that exists can be read when it does
/// not answer the question being asked, and a green from a different tree is still
/// a green. So the verdict is CONTENT-ADDRESSED to the tree it verified (see
/// `FsHotWatch.TreeHash`) and the consumer's rule is total:
///
///     read `.fshw/verdict.json`; if `treeHash` ≠ hash(current tree),
///     THE VERDICT DOES NOT APPLY — never reuse it.
///
/// Stale becomes DETECTABLE instead of silently reusable.
///
/// ONE TRUTH, TWO SURFACES. The exit code and this file's `outcome` are computed from
/// the SAME `CheckVerdict.CheckOutcome`, so they cannot disagree. There is deliberately
/// NO "agent mode" that changes what a check MEANS — detecting the caller is a guess,
/// and guesses fail open. Presentation may adapt to the caller; semantics may not.
module FsHotWatch.Cli.Verdict

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.Cli.RunOnceOutput
open FsHotWatch.Cli.IpcParsing
open FsHotWatch.Json
open FsHotWatch.TestPrune

/// Identifies the on-disk contract. Consumers depend on this file now; a
/// breaking change to its shape MUST bump this string.
///
/// v2: every verdict records the `projectModel` it was graded against,
/// and `outcome.kind` gains `model-unavailable`. A v1 file cannot say whether its green
/// was earned against an available model, so this build reads it as unreadable rather
/// than trusting it.
[<Literal>]
let Schema = "fshw-verdict-v2"

/// ONE `check`/`confirm` invocation as seen by the CLI wrapper that
/// brackets it: the identity the verdict is stamped with, and the ONE origin every
/// piece of timing evidence in that verdict is measured from.
///
/// `Id` correlates the wrapper with the verdict publisher reached through either
/// transport, so hook timings measured on the client can only ever be attached to
/// the verdict THIS invocation produced — never to a concurrent invocation's.
/// `Origin` is read from `Clock` once, before any hook runs, and every offset on the
/// timeline is WALL time from it: the clock the daemon stamps its plugin runs, phases and
/// `tests.beforeRun` steps with. One domain, so a span and the observed window can be
/// compared. They were not once: the window was a Stopwatch, which stops while macOS
/// sleeps, so daemon work done after a resume fell past the window and was dropped with no
/// reason given. A suspension inside the invocation is a stretch of wall time no work
/// explains, and `Invocation.timingReasons` names it (the awake clock is read for that).
type Invocation =
    {
        Id: string
        Clock: FsHotWatch.HostClock.Clock
        Origin: FsHotWatch.HostClock.Reading
        /// Set when this invocation answered by KEEPING the verdict already on disk: a
        /// check that found nothing to run leaves the full-suite green earned over this
        /// exact tree in place (`IpcOutput.priorVerdictToPreserve`). That file is owned
        /// by an earlier invocation, so without this mark the bracket could not tell an
        /// invocation that answered this way from one that ended without an answer
        /// (`tryPublishTerminal`). Set by the publisher, in the same process.
        mutable KeptPriorVerdict: bool
    }

    /// The wall-clock instant every interval on this invocation's timeline is placed from.
    member this.OriginUtc: DateTime = this.Origin.Wall

module Invocation =
    /// Start an invocation under an explicit id. Tests use this to make correlation
    /// observable; production passes through `start`.
    /// Start an invocation on an explicit clock. Tests inject a fake one to move wall and
    /// awake time apart.
    let startOn (clock: FsHotWatch.HostClock.Clock) (id: string) : Invocation =
        { Id = id
          Clock = clock
          Origin = FsHotWatch.HostClock.read clock
          KeptPriorVerdict = false }

    let startAs (id: string) : Invocation = startOn FsHotWatch.HostClock.system id

    let start () : Invocation = startAs (Guid.NewGuid().ToString("N"))

    /// Wall time observed so far by the wrapping CLI, from the invocation's origin: the
    /// clock daemon-stamped intervals are placed on. Never negative (a wall clock stepped
    /// back reads as zero).
    let elapsedMs (invocation: Invocation) : int64 =
        max 0L (int64 (invocation.Clock.WallNow() - invocation.Origin.Wall).TotalMilliseconds)

    /// Why this invocation's timeline cannot be complete for reasons no span can show:
    /// the host was suspended during it (at least `HostClock.SuspensionFloor`), so part
    /// of the observed wall time is sleep. Empty when the host stayed awake. The text
    /// carries only the suspension, so a re-read of the same suspension reads the same.
    let timingReasons (invocation: Invocation) : string list =
        let suspended =
            FsHotWatch.HostClock.suspendedBetween invocation.Origin (FsHotWatch.HostClock.read invocation.Clock)

        if suspended >= FsHotWatch.HostClock.SuspensionFloor then
            [ $"host was suspended ~%d{int64 suspended.TotalSeconds}s during this invocation: that wall time is sleep, not work, and no span explains it" ]
        else
            []

/// What one plugin contributed to the verdict. The SAME value drives the agent-mode
/// status line (`ProgressRenderer`), so a plugin cannot report `ok` on one surface
/// and `fail` on the other.
[<RequireQualifiedAccess>]
type PluginOutcome =
    | Ok
    | Warn
    | Fail
    | TimedOut
    | Running
    /// Running with no progress for the wedge bound — by definition wedged.
    /// Its OWN token, because a wedge read as mere "running" is how a long silence
    /// gets waited out.
    | Wedged

module PluginOutcome =
    /// The wire token. Total.
    let token (o: PluginOutcome) : string =
        match o with
        | PluginOutcome.Ok -> "ok"
        | PluginOutcome.Warn -> "warn"
        | PluginOutcome.Fail -> "fail"
        | PluginOutcome.TimedOut -> "timed-out"
        | PluginOutcome.Running -> "running"
        | PluginOutcome.Wedged -> "wedged"

    /// Is this plugin's own outcome incompatible with a GREEN verdict? Total, so a new
    /// outcome must be classified here by an explicit edit — it cannot default to
    /// "compatible with green".
    ///
    /// `Running` is not listed, deliberately: a plugin still running has not failed. It
    /// is `Wedged` — running PAST the bound, which is failure by definition — that is.
    let isFailing (o: PluginOutcome) : bool =
        match o with
        | PluginOutcome.Fail
        | PluginOutcome.TimedOut
        | PluginOutcome.Wedged -> true
        | PluginOutcome.Ok
        | PluginOutcome.Warn
        | PluginOutcome.Running -> false

/// Resolve a plugin's outcome from its parsed status. `None` means "nothing to
/// report" — idle, never run — and such a plugin is omitted rather than being
/// invented as a pass.
///
/// THE one implementation: it drives both the agent-mode status line
/// (`ProgressRenderer`) and `plugins[]` in `.fshw/verdict.json`. Two fail-closed
/// rules, which the verdict file therefore inherits:
///
///   * a plugin Running past the wedge bound is `Wedged`, never merely `running`;
///   * a `Completed` carrying NO run record can never token as `ok` — a ✓ with no
///     `elapsed:` is not evidence. No record ⇒ no green;
///   * a `Completed` whose run record says the run VERIFIED NOTHING can never token as
///     `ok` either — a run that executed no test is an absence of evidence, not a pass.
///     `Warn`, not `Fail`: nothing broke, so this must not redden a
///     verdict that the scope layer is already refusing with its own exit 3.
let pluginOutcomeOf (warningsAreFailures: bool) (now: DateTime) (parsed: ParsedPluginStatus) : PluginOutcome option =
    let okOrDiag () =
        if ErrorLedger.DiagnosticCounts.isFailing warningsAreFailures parsed.Diagnostics then
            if parsed.Diagnostics.Errors > 0 then
                PluginOutcome.Fail
            else
                PluginOutcome.Warn
        else
            PluginOutcome.Ok

    // A clean ledger is `Warn`, never `Ok`: the terminal is not evidence of a pass.
    // Failing diagnostics keep their own token.
    let warnUnlessDiagnosed () =
        match okOrDiag () with
        | PluginOutcome.Ok -> PluginOutcome.Warn
        | other -> other

    let timedOutLastRun () =
        match parsed.LastRun with
        | Some r ->
            match r.Outcome with
            | TimedOut _ -> true
            | _ -> false
        | None -> false

    match parsed.Status with
    // Judged on the daemon's awake age, so a plugin still running after a sleep of the box
    // is not WEDGED (AUTOMATION-1489).
    | StatusView.Running(since, awake) ->
        match PluginWedge.classify (PluginWedge.ambientBound ()) since (StatusView.runningClock now since awake) with
        | PluginWedge.RunningHealth.Wedged _ -> Some PluginOutcome.Wedged
        | PluginWedge.RunningHealth.AwaitingAdmission _
        | PluginWedge.RunningHealth.StillRunning _ -> Some PluginOutcome.Running
    // A status this build could not read is `Fail`, and `Some`: the plugin STAYS IN the
    // verdict. Rounding it down to `Idle` would omit it, and a plugin nobody could read
    // vanishing from `plugins[]` is how the verdict goes green over a check that never
    // reported.
    | StatusView.Unreadable _ -> Some PluginOutcome.Fail
    | StatusView.Failed _ when timedOutLastRun () -> Some PluginOutcome.TimedOut
    | StatusView.Failed _ -> Some PluginOutcome.Fail
    // Fail closed on a `Completed` that is not evidence of a pass. Two reasons reach
    // this, and they share one rule rather than one copy of it each:
    //   * NO RUN RECORD at all — nothing to vouch for the completion;
    //   * a run record whose outcome is `VerifiedNothing` — the run
    //     executed nothing, and an absence of evidence is not a pass.
    // Either way a clean ledger downgrades to `warn`; failing diagnostics still take
    // precedence, so nothing here can hide a red.
    | StatusView.Completed _ when parsed.LastRun.IsNone || ParsedPluginStatus.verifiedNothing parsed ->
        Some(warnUnlessDiagnosed ())
    | StatusView.Completed _ -> Some(okOrDiag ())
    | StatusView.Idle ->
        parsed.LastRun
        |> Option.map (fun r ->
            match r.Outcome with
            | FailedRun _ -> PluginOutcome.Fail
            | TimedOut _ -> PluginOutcome.TimedOut
            // The same rule as the `Completed` arm: an idle plugin whose last run
            // verified nothing has no pass to report either.
            | VerifiedNothing _ -> warnUnlessDiagnosed ()
            | CompletedRun -> okOrDiag ())

/// One plugin's line in the verdict.
///
/// `ElapsedMs` is an OPTION: **a missing number is not zero.** `0` is a measurement
/// ("this ran instantaneously"); absence is the absence of one, and a reader must be
/// able to tell them apart. Serialized as `null`.
type PluginVerdict =
    { Name: string
      Outcome: PluginOutcome
      ElapsedMs: int64 option
      Summary: string option }

/// One configured hook step which ACTUALLY EXECUTED during this
/// invocation — a `tests.beforeRun` array element (run inside the daemon, per test
/// run) or the top-level `run.beforeRun`/`run.afterRun` bracket (run by the CLI).
/// Steps that never ran because an earlier step failed are absent: fail-fast
/// attribution must never imply work happened.
type HookVerdict =
    {
        Scope: string
        /// 1-based position in its chain, with the chain's length, so "which link"
        /// is answerable without counting.
        StepIndex: int
        StepCount: int
        /// The exact command, as configured — one atomic shell command.
        Command: string
        ElapsedMs: int64
        /// `"ok"`, `"fail"`, or `"signalled"`: the run was signalled while the hook ran,
        /// and the signal's teardown ended it, so it did not fail.
        Outcome: string
    }

/// One measured half-open interval `[StartOffsetMs, StartOffsetMs +
/// ElapsedMs)` on an invocation's timeline. Nested and concurrent spans explain the
/// SAME wall time (a plugin can own the work a hook performed), so they are unioned
/// when attributed, never summed.
type TimingSpan =
    { Scope: string
      StartOffsetMs: int64
      ElapsedMs: int64
      Detail: string option }

module TimingSpan =
    /// Is `[startOffsetMs, startOffsetMs + elapsedMs)` a well-formed interval inside
    /// an invocation that has observed `observedElapsedMs` so far? Pre-origin,
    /// negative, overflowing and post-observation spans are all refused: a span the
    /// invocation could not have contained is not evidence about it.
    let isWithin (observedElapsedMs: int64) (startOffsetMs: int64) (elapsedMs: int64) : bool =
        startOffsetMs >= 0L
        && elapsedMs >= 0L
        && startOffsetMs <= Int64.MaxValue - elapsedMs
        && startOffsetMs + elapsedMs <= observedElapsedMs

    /// Place a wall-clock-stamped interval on the invocation's timeline.
    /// `Error` names why it could not be attributed; the caller records that as an
    /// incompleteness reason rather than dropping it silently.
    let ofWallClock
        (invocation: Invocation)
        (observedElapsedMs: int64)
        (scope: string)
        (startedAtUtc: DateTime)
        (elapsed: TimeSpan)
        (detail: string option)
        : Result<TimingSpan, string> =
        let startOffsetMs = int64 (startedAtUtc - invocation.OriginUtc).TotalMilliseconds
        let elapsedMs = int64 elapsed.TotalMilliseconds

        if startOffsetMs < 0L then
            Error $"%s{scope} timing predates this invocation and was not attributed"
        elif isWithin observedElapsedMs startOffsetMs elapsedMs then
            Ok
                { Scope = scope
                  StartOffsetMs = startOffsetMs
                  ElapsedMs = elapsedMs
                  Detail = detail }
        else
            Error $"%s{scope} timing is outside this invocation and was not attributed"

    /// Wall-time attribution rework: place a wall-clock interval the daemon measured on
    /// the invocation's timeline, CLIPPED to `[0, observed)`: the part that fell
    /// inside the invocation is wall time the invocation spent waiting on it, whether
    /// or not the interval began before the origin (a plugin run already in flight
    /// when the check arrived) or was still running when the wrapper stopped
    /// observing. `None` when nothing of it fell inside — history, not evidence.
    let clipped
        (invocation: Invocation)
        (observedElapsedMs: int64)
        (scope: string)
        (startedAtUtc: DateTime)
        (elapsed: TimeSpan)
        (detail: string option)
        : TimingSpan option =
        let observed = max 0L observedElapsedMs
        let startOffsetMs = int64 (startedAtUtc - invocation.OriginUtc).TotalMilliseconds
        let endOffsetMs = startOffsetMs + max 0L (int64 elapsed.TotalMilliseconds)
        let startAt = max 0L (min observed startOffsetMs)
        let endAt = max startAt (min observed endOffsetMs)

        if endAt > startAt then
            Some
                { Scope = scope
                  StartOffsetMs = startAt
                  ElapsedMs = endAt - startAt
                  Detail = detail }
        else
            None

    /// A plugin's last run, placed on the timeline and clipped to the invocation.
    /// `None` for a cache replay (it did no work) and for a run that fell wholly
    /// outside the invocation (not this invocation's work). The fallback for a
    /// daemon that serves no phase ledger; a served ledger already carries every
    /// plugin run, superseded ones included.
    let ofPluginRun
        (invocation: Invocation)
        (observedElapsedMs: int64)
        (name: string)
        (run: RunRecord)
        : TimingSpan option =
        let cached =
            run.Summary
            |> Option.exists (fun summary -> summary.EndsWith(" (cached)", StringComparison.Ordinal))

        if cached then
            None
        else
            clipped invocation observedElapsedMs ("plugin." + name) run.StartedAt run.Elapsed run.Summary

    /// A daemon phase (`DaemonPhases.PhaseRecord`), placed and clipped like a run.
    let ofDaemonPhase
        (invocation: Invocation)
        (observedElapsedMs: int64)
        (phase: DaemonPhases.PhaseRecord)
        : TimingSpan option =
        clipped invocation observedElapsedMs phase.Scope phase.StartedAt phase.Elapsed phase.Detail

    /// How much of `observedElapsedMs` the spans explain, counting each instant AT
    /// MOST ONCE: overlapping intervals are unioned, and every span is clipped to
    /// `[0, observed)`.
    let coveredDuration (observedElapsedMs: int64) (spans: TimingSpan list) : int64 =
        let observed = max 0L observedElapsedMs

        spans
        |> List.choose (fun span ->
            let startAt = max 0L (min observed span.StartOffsetMs)
            let endAt = max startAt (min observed (span.StartOffsetMs + max 0L span.ElapsedMs))
            if endAt > startAt then Some(startAt, endAt) else None)
        |> List.sortBy fst
        |> List.fold
            (fun (covered, current) (startAt, endAt) ->
                match current with
                | None -> covered, Some(startAt, endAt)
                | Some(currentStart, currentEnd) when startAt <= currentEnd ->
                    covered, Some(currentStart, max currentEnd endAt)
                | Some(currentStart, currentEnd) -> covered + currentEnd - currentStart, Some(startAt, endAt))
            (0L, None)
        |> fun (covered, current) ->
            covered
            + (current
               |> Option.map (fun (startAt, endAt) -> endAt - startAt)
               |> Option.defaultValue 0L)

    /// The intervals of `[0, observed)` NO span explains, in timeline order — the
    /// complement of the union `coveredDuration` measures. What a reader walks to
    /// find where the wall clock went that nothing named.
    let gaps (observedElapsedMs: int64) (spans: TimingSpan list) : (int64 * int64) list =
        let observed = max 0L observedElapsedMs

        let merged =
            spans
            |> List.choose (fun span ->
                let startAt = max 0L (min observed span.StartOffsetMs)
                let endAt = max startAt (min observed (span.StartOffsetMs + max 0L span.ElapsedMs))
                if endAt > startAt then Some(startAt, endAt) else None)
            |> List.sortBy fst
            |> List.fold
                (fun merged (startAt, endAt) ->
                    match merged with
                    | (currentStart, currentEnd) :: rest when startAt <= currentEnd ->
                        (currentStart, max currentEnd endAt) :: rest
                    | _ -> (startAt, endAt) :: merged)
                []
            |> List.rev

        let uncovered, cursor =
            merged
            |> List.fold
                (fun (uncovered, cursor) (startAt, endAt) ->
                    (if startAt > cursor then
                         (cursor, startAt) :: uncovered
                     else
                         uncovered),
                    endAt)
                ([], 0L)

        (if observed > cursor then
             (cursor, observed) :: uncovered
         else
             uncovered)
        |> List.rev

/// Everything a verdict says about WHERE its wall time went, over and
/// above the per-plugin `elapsedMs`. Grouped so a producer attaches it in one move and
/// cannot stamp an invocation id without the evidence that goes with it.
///
/// (wall-time attribution rework) There is NO field a producer sets to say "my timing is complete". The
/// first landing had one (`TimingIncompleteReasons`), producers filled it only with
/// the evidence they had REFUSED, and a verdict whose spans explained 10% of its wall
/// time went out reading `timing evidence complete`. Completeness is now derived by
/// `Attribution.incompleteReasons` from the spans against the observed wall time —
/// the same union the printed percentage comes from — so the two cannot disagree.
type Attribution =
    {
        Hooks: HookVerdict list
        TimingSpans: TimingSpan list
        /// Evidence that was missing, stale, malformed or out of range, by name.
        /// Facts about what could not be placed — NOT a claim about completeness.
        RefusedEvidence: string list
        /// Wall time observed by the wrapping CLI, when there was one.
        ObservedElapsedMs: int64 option
        /// The invocation this verdict belongs to. `None` on a verdict produced
        /// outside any bracket (an embedder, an older binary).
        InvocationId: string option
    }

module Attribution =
    let none: Attribution =
        { Hooks = []
          TimingSpans = []
          RefusedEvidence = []
          ObservedElapsedMs = None
          InvocationId = None }

    /// The floor below which timing evidence is INCOMPLETE: the spans must explain at
    /// least this much of the observed wall time. The figure the verdict's own
    /// acceptance criterion names.
    [<Literal>]
    let CompleteThresholdPercent = 95L

    /// How many of the uncovered intervals a derived reason names, largest first.
    [<Literal>]
    let private NamedGaps = 3

    /// The reasons the SPANS THEMSELVES give for incompleteness: empty when they
    /// explain at least `CompleteThresholdPercent` of the observed wall time, else one
    /// reason naming the coverage and the largest uncovered intervals. A pure function
    /// of (observed, spans) — integer arithmetic only — so the SAME inputs always
    /// yield the SAME text, which is what lets a reader strip and re-derive it.
    let derivedReasons (observedElapsedMs: int64 option) (spans: TimingSpan list) : string list =
        match observedElapsedMs with
        | Some observed when observed > 0L ->
            let covered = TimingSpan.coveredDuration observed spans
            let permille = covered * 1000L / observed

            if permille >= CompleteThresholdPercent * 10L then
                []
            else
                let named =
                    TimingSpan.gaps observed spans
                    |> List.sortByDescending (fun (startAt, endAt) -> endAt - startAt)
                    |> List.truncate NamedGaps
                    |> List.map (fun (startAt, endAt) -> $"%d{startAt}ms→%d{endAt}ms (%d{endAt - startAt}ms)")
                    |> String.concat ", "

                [ $"timing spans cover %d{permille / 10L}.%d{permille % 10L}%% of the %d{observed}ms observed — below the %d{CompleteThresholdPercent}%% completeness floor; largest unattributed interval(s): %s{named}" ]
        | _ -> []

    /// Everything that makes this attribution incomplete: the evidence it refused,
    /// then what the spans fail to explain. Empty means COMPLETE, and nothing but this
    /// function can say so.
    let incompleteReasons (attribution: Attribution) : string list =
        attribution.RefusedEvidence
        @ derivedReasons attribution.ObservedElapsedMs attribution.TimingSpans

/// Where a REUSED suite's green was earned: the test-evidence entry a run filed instead
/// of launching the project, as its report records it. Named in the verdict so a green
/// that rests on another checkout's run says whose run that was.
type ReusedFrom =
    { Worktree: string
      RunId: string
      EarnedAt: string
      Key: string }

/// What re-running a project's timeouts came to, by what was run again.
[<RequireQualifiedAccess>]
type Rerun =
    /// Its whole selection, alone, after CPU starvation (`Starvation`).
    | OfProject of FsHotWatch.TestPrune.Starvation.Stored
    /// Its timed-out tests only, by themselves (`TimeoutRerun`).
    | OfTests of FsHotWatch.TestPrune.TimeoutRerun.Record

    /// Whether the re-run passed.
    member this.Passed =
        match this with
        | OfProject stored -> stored.PassedAlone
        | OfTests record -> record.Passed

/// A pointer to one test project's CTRF report, plus the counts it carries, so "how
/// many ran? how many failed?" is answered without opening a second file while the
/// deeper questions still have somewhere to go.
type SuiteVerdict =
    {
        Project: string
        /// Repo-relative path to the CTRF report.
        Ctrf: string
        Total: int
        Passed: int
        Failed: int
        Skipped: int
        /// `Some` when this run did not launch the project and filed another run's
        /// evidence for it instead; `None` for a suite this run executed.
        ReusedFrom: ReusedFrom option
        /// `Some` when timeouts of the project were re-run: the record says whether it then
        /// passed. A suite that passed that way is green, and stays told apart from one that
        /// passed the first time.
        Rerun: Rerun option
    }

/// ONE test run — one `.fshw/test-runs/<runId>/` directory — and the reports it
/// produced.
///
/// A single check runs the tests SEVERAL times: the impact-selected
/// batch, the rerun a mid-run change queues behind it, `confirm`'s forced full suite,
/// the drain of a queued `run-tests`. Each writes its OWN directory, and the verdict
/// used to name only the last of them. A reader who did the documented thing — open the
/// run directory the verdict names and look for their own tests — landed on 566 tests
/// out of the 10,979 that had actually run, found none of their own, and concluded the
/// gate never executed their work. Three such conclusions in one session; two of them
/// nearly caused the work to be redone.
///
/// So the batches are not a scheduling detail. They are the difference between "your
/// test did not run" and "your test ran in the batch before this one", and a verdict
/// that cannot tell those apart is answering a question it was never asked.
type RunSuites =
    {
        /// The run directory these reports live in.
        ///
        /// `None` ONLY when READING a verdict that recorded suites without naming their
        /// run — a file written before this field existed, or a hand-written one. Every
        /// verdict this build produces names the run of every batch it records.
        RunId: Guid option
        /// The reports in that directory. EMPTY is a fact, not an absence: the run
        /// happened and executed nothing (`Ctrf.runDir` is created before anything
        /// runs), or its reports have since been rotated away.
        Suites: SuiteVerdict list
    }

module RunSuites =
    /// The batch a verdict records when it knows the reports but not which run wrote
    /// them — the shape an older verdict rehydrates into.
    let unattributed (suites: SuiteVerdict list) : RunSuites = { RunId = None; Suites = suites }

/// How many tests each class of a CTRF report holds: a row's class is the `extra.type`
/// the runner wrote, or else its name up to the method (`Profile.classOfTestName`). An
/// unreadable report holds none, so it counts no tests for any cause that named classes.
let classTestsOfReport (path: string) : Map<string, int> =
    // A member of an object, or `null` for anything that is not one.
    let field (name: string) (node: JsonNode) : JsonNode =
        match node with
        | :? JsonObject as o -> o[name]
        | _ -> null

    let text (node: JsonNode) : string option =
        match node with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, s when s <> "" -> Some s
            | _ -> None
        | _ -> None

    try
        match JsonNode.Parse(File.ReadAllText path) |> field "results" |> field "tests" with
        | :? JsonArray as rows ->
            rows
            |> Seq.choose (fun row ->
                row
                |> field "extra"
                |> field "type"
                |> text
                |> Option.orElse (
                    row
                    |> field "name"
                    |> text
                    |> Option.map FsHotWatch.TestPrune.Profile.classOfTestName
                ))
            |> Seq.countBy id
            |> Map.ofSeq
        | _ -> Map.empty
    with
    | :? IOException
    | :? UnauthorizedAccessException
    | :? JsonException -> Map.empty

/// How many tests each class of a suite's report held, its `Ctrf` path read under
/// `repoRoot` — the reader `create` counts `scope.testsByCause` with.
let classTestsOf (repoRoot: string) (suite: SuiteVerdict) : Map<string, int> =
    if String.IsNullOrEmpty suite.Ctrf then
        Map.empty
    else
        classTestsOfReport (Path.Combine(repoRoot, suite.Ctrf))

/// How many of a run's tests each cause selected, project by project.
///
/// `selectedBy` attributes PROJECTS; this counts their tests. A project several causes
/// selected is counted under EACH of them, never only under its widest: a symbol edit
/// that named 10 classes of a project that runtime coverage then ran in full still
/// selected those 10 classes' tests, and booking them all under runtime coverage erased
/// exactly the split a reader measures the safety net by. So the counts OVERLAP, and the
/// overlap is stated rather than hidden: each project entry names the other causes that
/// also selected it (`AlsoSelectedBy`) and how many of its tests no other cause selected
/// (`Only`).
///
/// A cause that named classes counts the tests of those classes the run executed; a cause
/// that selected the project whole counts every test the run executed in it. A suite filed
/// from another run's evidence (`ReusedFrom`) cost this run nothing and counts 0; its
/// project is still named, so the cause that selected it is not lost. An attribution that
/// does not say which classes a cause named (a reading from before `namedClasses`) counts
/// that cause as selecting the whole project.
module SelectionTests =
    /// What one cause selected in one project.
    [<RequireQualifiedAccess>]
    type Selected =
        /// The whole project.
        | InFull
        /// Only named classes, this many of them.
        | Classes of count: int

    /// One project, as one cause selected it.
    type ProjectTests =
        {
            Project: string
            /// The executed tests this cause selected in the project.
            Tests: int
            /// Of `Tests`, those no other cause of the project selected.
            Only: int
            Selected: Selected
            /// The project's other causes, widest first: the causes `Tests` overlaps.
            AlsoSelectedBy: SelectionCause list
            /// How the project ran; `None` where the attribution did not say.
            Ran: ProjectRun option
        }

    /// One cause, the tests it selected, and the projects it selected them in.
    type CauseTests =
        {
            Cause: SelectionCause
            /// The sum of `ByProject`'s `Tests`.
            Tests: int
            /// The sum of `ByProject`'s `Only`.
            Only: int
            Projects: string list
            ByProject: ProjectTests list
        }

    /// The counts, widest cause first, over the graded run's own reports.
    let byCause
        (classTests: SuiteVerdict -> Map<string, int>)
        (attribution: ProjectAttribution list)
        (graded: SuiteVerdict list)
        : CauseTests list =
        let executed =
            graded
            |> List.filter (fun s -> Option.isNone s.ReusedFrom)
            |> List.groupBy _.Project
            |> Map.ofList

        let projectEntry (entry: ProjectAttribution) (cause: SelectionCause) : ProjectTests =
            let suites = Map.tryFind entry.Project executed |> Option.defaultValue []
            let total = suites |> List.sumBy _.Total

            let testsByClass =
                suites
                |> List.collect (classTests >> Map.toList)
                |> List.groupBy fst
                |> List.map (fun (cls, counts) -> cls, counts |> List.sumBy snd)
                |> Map.ofList

            let testsIn (classes: Set<string>) =
                classes
                |> Seq.sumBy (fun cls -> Map.tryFind cls testsByClass |> Option.defaultValue 0)

            // `None` is the whole project; `Some` the classes the cause named.
            let named (c: SelectionCause) =
                Map.tryFind c entry.NamedClasses |> Option.map Set.ofList

            let others = entry.Causes |> List.filter ((<>) cause)
            let otherNamed = others |> List.map named

            let tests, only =
                match named cause with
                | None ->
                    let only =
                        if otherNamed |> List.exists Option.isNone then
                            0
                        else
                            max 0 (total - testsIn (otherNamed |> List.choose id |> Set.unionMany))

                    total, only
                | Some classes ->
                    let only =
                        if otherNamed |> List.exists Option.isNone then
                            0
                        else
                            testsIn (Set.difference classes (otherNamed |> List.choose id |> Set.unionMany))

                    testsIn classes, only

            { Project = entry.Project
              Tests = tests
              Only = only
              Selected =
                match named cause with
                | None -> Selected.InFull
                | Some classes -> Selected.Classes(Set.count classes)
              AlsoSelectedBy = others
              Ran = entry.Ran }

        SelectionCause.all
        |> List.choose (fun cause ->
            match attribution |> List.filter (fun entry -> List.contains cause entry.Causes) with
            | [] -> None
            | entries ->
                let byProject = entries |> List.map (fun entry -> projectEntry entry cause)

                Some
                    { Cause = cause
                      Tests = byProject |> List.sumBy _.Tests
                      Only = byProject |> List.sumBy _.Only
                      Projects = byProject |> List.map _.Project
                      ByProject = byProject })

    /// The counts a verdict records: `None` where the reading did not say why projects
    /// ran, or the verdict names no graded run to count.
    let ofGraded
        (classTests: SuiteVerdict -> Map<string, int>)
        (selectedBy: ProjectAttribution list option)
        (runId: Guid option)
        (runs: RunSuites list)
        : CauseTests list option =
        let graded =
            runId
            |> Option.bind (fun id -> runs |> List.tryFind (fun r -> r.RunId = Some id))

        match selectedBy, graded with
        | Some attribution, Some run -> Some(byCause classTests attribution run.Suites)
        | _ -> None

    let private selectedToken (selected: Selected) =
        match selected with
        | Selected.InFull -> "in-full"
        | Selected.Classes _ -> "classes"

    /// The entry on the wire.
    let wire (entry: CauseTests) : obj =
        {| cause = SelectionCause.token entry.Cause
           tests = entry.Tests
           only = entry.Only
           projects = Array.ofList entry.Projects
           byProject =
            entry.ByProject
            |> List.map (fun p ->
                {| project = p.Project
                   tests = p.Tests
                   only = p.Only
                   selected = selectedToken p.Selected
                   classes =
                    (match p.Selected with
                     | Selected.Classes n -> box n
                     | Selected.InFull -> null)
                   alsoSelectedBy = p.AlsoSelectedBy |> List.map SelectionCause.token |> Array.ofList
                   ran = p.Ran |> Option.map ProjectRun.token |> Option.toObj |})
            |> Array.ofList |}
        :> obj

    /// An entry read back from a verdict file; `None` for one this build cannot read,
    /// including every entry written before `byProject`.
    let tryRead (el: JsonElement) : CauseTests option =
        let causes (arr: JsonElement) =
            if arr.ValueKind <> JsonValueKind.Array then
                None
            else
                let read =
                    arr.EnumerateArray()
                    |> Seq.map (fun c ->
                        if c.ValueKind = JsonValueKind.String then
                            SelectionCause.tryOfToken (c.GetString())
                        else
                            None)
                    |> List.ofSeq

                if List.forall Option.isSome read then
                    Some(List.choose id read)
                else
                    None

        let project (p: JsonElement) =
            let selected =
                match Json.tryString p "selected", Json.tryInt p "classes" with
                | Some "in-full", _ -> Some Selected.InFull
                | Some "classes", Some n -> Some(Selected.Classes n)
                | _ -> None

            let ran =
                match Json.tryProp p "ran" with
                | None -> Some None
                | Some r when r.ValueKind = JsonValueKind.Null -> Some None
                | Some r when r.ValueKind = JsonValueKind.String ->
                    ProjectRun.tryOfToken (r.GetString()) |> Option.map Some
                | Some _ -> None

            match
                Json.tryString p "project",
                Json.tryInt p "tests",
                Json.tryInt p "only",
                selected,
                Json.tryProp p "alsoSelectedBy" |> Option.bind causes,
                ran
            with
            | Some name, Some tests, Some only, Some selected, Some also, Some ran ->
                Some
                    { Project = name
                      Tests = tests
                      Only = only
                      Selected = selected
                      AlsoSelectedBy = also
                      Ran = ran }
            | _ -> None

        let byProject =
            match Json.tryProp el "byProject" with
            | Some arr when arr.ValueKind = JsonValueKind.Array ->
                let read = arr.EnumerateArray() |> Seq.map project |> List.ofSeq

                if List.forall Option.isSome read then
                    Some(List.choose id read)
                else
                    None
            | _ -> None

        match
            Json.tryString el "cause" |> Option.bind SelectionCause.tryOfToken,
            Json.tryInt el "tests",
            Json.tryInt el "only",
            byProject
        with
        | Some cause, Some tests, Some only, Some byProject ->
            Some
                { Cause = cause
                  Tests = tests
                  Only = only
                  Projects = byProject |> List.map _.Project
                  ByProject = byProject }
        | _ -> None

/// One diagnostic that CONTRIBUTED to a red, as the verdict records it.
///
/// Case 3 of the stale-verdict report. A `confirm` returned exit 1 with all four plugins `ok` and
/// 9,064 passed / 0 failed. The red was real — ~51 FCS diagnostics in the ledger — but
/// FCS is not a plugin: the daemon reports its diagnostics under the pseudo-source
/// `fcs` (`PluginActivity.FcsPluginName`), which has no `PluginStatus` and therefore no
/// line in `plugins[]`. Every surface the verdict offered said "fine", and the exit code
/// said "broken", so the only way to find out which was true was to open the daemon log.
///
/// So the file now names them. `Source` is the LEDGER KEY that reported the entry — a
/// plugin name, or `fcs` — precisely because the interesting case is the one that is not
/// a plugin.
/// WHAT A RED CAUSE SAYS — never nothing.
///
/// A reader who found a `reddenedBy` entry with no usable message beside
/// a red concluded a wedged daemon and reaped daemons that were fine; the cause had been
/// in the daemon log the whole time. "Unexplained" and "explained elsewhere" are
/// different facts, and an empty string states neither. So the message is a TYPE that
/// cannot be constructed empty: the constructor is private, and its only two builders
/// each yield a sentence — the ledger's own text when there is one, and otherwise a
/// sentence that says so and points at where the cause was logged. Not a runtime check
/// at the serializer: a check can be forgotten at the next writer, a type cannot.
type RedCauseMessage = private RedCauseMessage of string

module RedCauseMessage =
    /// The sentence. Total; never empty by construction.
    let value (RedCauseMessage s) : string = s

    /// The message for a cause whose reporter said nothing. Names the reporter and the
    /// file so the reader knows WHOSE silence this is, and points at the daemon log,
    /// which is the one surface every reporter writes to. Carries nothing JSON would
    /// escape, so a verdict consumer can grep for it verbatim.
    ///
    /// `daemonLog` is that repo's log file — `DaemonConfig.DaemonLog.forRepo` or
    /// `.under` a configuration in hand — never a literal here. A pointer is only worth
    /// printing if it can be FOLLOWED, and this one shipped naming a `.fshw/logs/` file,
    /// which is not where any repo's daemon log is: `logDir` is configurable and its
    /// default is `logs`. The reader this sentence exists for is the one who has nothing
    /// else, so sending them to an empty directory costs exactly the incident the
    /// sentence was written to prevent.
    let unknownPointing (daemonLog: string) (source: string) (file: string) : RedCauseMessage =
        RedCauseMessage
            $"no cause captured: %s{source} reported a failing diagnostic against %s{file} with no message; see %s{daemonLog}"

    /// The message for a ledger entry. The entry's own text when it has any; the pointer
    /// sentence when it is blank. THE only door from a raw string, so no writer can put
    /// an empty message on the wire.
    let ofLedger (daemonLog: string) (source: string) (file: string) (raw: string) : RedCauseMessage =
        if System.String.IsNullOrWhiteSpace raw then
            unknownPointing daemonLog source file
        else
            RedCauseMessage raw

type RedCause =
    {
        Source: string
        /// Repo-relative where the ledger gave one; otherwise as reported.
        File: string
        Severity: string
        /// Never empty — see `RedCauseMessage`.
        Message: RedCauseMessage
        /// Is this diagnostic a claim about THE TREE ON DISK — see `RedCauseKind`.
        Kind: RedCauseKind
    }

/// IS THIS RED A CLAIM ABOUT THIS TREE?
///
/// The stale-verdict report's second failure direction, and the one its own fix left open. The
/// premise is that a green must be earned; a RED must be earned in exactly the
/// same sense, and two of the four incidents on record were reds that no longer
/// described the tree they were reported against. A daemon that keeps asserting a
/// diagnostic after the tree it came from is gone is making the same error as a cache
/// that replays a green after the tree it ran on is gone — with the sign flipped, and
/// with a worse consequence, because the operator's only escape (`fshw stop`) is exactly
/// the one the tool never mentions.
///
/// Two of these are DECIDABLE from the diagnostic itself, and neither is a heuristic:
///
///   * a diagnostic reported against an ABSOLUTE path that is not on disk cannot be a
///     claim about a tree in which that path does not exist;
///   * an FCS `internal error:` is the CHECKER reporting its own crash. It is not a
///     finding about the code — the check did not complete, so nothing was found.
///
/// Everything else is `AboutThisTree`, deliberately: this classification may only ever
/// move a cause OUT of "your code is broken", so anything it cannot prove stays a red.
and RedCauseKind =
    /// A diagnostic that names a file present on disk, or that names no path at all
    /// (`<build>`, a Cobertura filename). A genuine claim about this tree; the red is
    /// earned. THE DEFAULT — nothing reaches the others without proof.
    | AboutThisTree
    /// The diagnostic names an absolute path that is NOT on disk. The daemon is
    /// describing a tree that no longer exists. Case 4's stale symbol index, generalised
    /// to the whole ledger: `pruneDeletedUnanalyzable` fixed the one map in test-prune
    /// that produced it, and left the general shape — any source that pins a diagnostic
    /// to a path and never re-runs for a file that is gone — intact.
    | VanishedFile
    /// An FCS `internal error:` — the checker faulted. Case 3: ~51 of these reddened a
    /// `confirm` with four plugins `ok` and 9,064 tests passed, against code the session
    /// had not touched and MSBuild compiled cleanly. `fshw scan` (the documented remedy)
    /// did not clear them; `fshw stop` did, completely.
    ///
    /// Also every failing entry under `fcs-internal`: the errors of a check that
    /// reported a type incompatible with ITSELF, which the daemon moves there because
    /// such a check's answer for the file is not a reading of the code
    /// (`FcsDiagnosticFilter.suspectCheckEntries`). They keep their severity so that,
    /// alone, they yield no verdict rather than a green.
    | CheckerFault

module RedCauseKind =
    /// The wire tag. Total.
    let tag (k: RedCauseKind) : string =
        match k with
        | AboutThisTree -> "about-this-tree"
        | VanishedFile -> "vanished-file"
        | CheckerFault -> "checker-fault"

    let ofTag (s: string) : RedCauseKind option =
        match s with
        | "about-this-tree" -> Some AboutThisTree
        | "vanished-file" -> Some VanishedFile
        | "checker-fault" -> Some CheckerFault
        | _ -> None

    /// Can this cause be a claim about the tree on disk? `false` for exactly the two
    /// proven cases — so "unattributable" is the narrow set, never the residue.
    let isAboutThisTree (k: RedCauseKind) : bool =
        match k with
        | AboutThisTree -> true
        | VanishedFile
        | CheckerFault -> false

module RedCause =
    /// The marker FCS puts on its own crashes. Matched case-insensitively on a trimmed
    /// message, and ONLY for entries the checker itself reported (`fcs`) — a plugin that
    /// happens to quote the phrase is not the compiler crashing.
    [<Literal>]
    let private CheckerFaultMarker = "internal error:"

    /// Classify one cause. `exists` is injected rather than called directly so a test can
    /// pin the "the file is gone" branch without deleting anything, and — more to the
    /// point — so the POSITIVE CONTROL (a present file still reddens) is expressible.
    ///
    /// Only ABSOLUTE paths are eligible for `VanishedFile`. The ledger's file key is
    /// whatever the reporting source passed: `fcs` passes `AbsFilePath.value`, but
    /// `BuildPlugin` passes the literal `<build>` and `CoveragePlugin` passes a Cobertura
    /// filename. A relative or synthetic key that does not exist on disk proves nothing,
    /// and treating it as proof would demote real reds.
    ///
    /// Every failing `fcs-internal` entry is a checker fault by its source alone: the
    /// daemon writes nothing else there. So is every `analyzers` entry against a file in
    /// `suspect` (`suspectFiles`): the analyzers ran on the same check results, so a
    /// crash or a finding there is no more a claim about the code than the check's own
    /// errors.
    let classifyWithSuspect
        (exists: string -> bool)
        (suspect: Set<string>)
        (source: string)
        (file: string)
        (message: string)
        : RedCauseKind =
        let isCheckerFault =
            source = FsHotWatch.PluginActivity.FcsInternalPluginName
            || source = FsHotWatch.PluginActivity.FcsPluginName
               && (message: string)
                   .TrimStart()
                   .StartsWith(CheckerFaultMarker, System.StringComparison.OrdinalIgnoreCase)

        let computedFromSuspectCheck =
            source = FsHotWatch.PluginActivity.AnalyzersPluginName && suspect.Contains file

        if isCheckerFault || computedFromSuspectCheck then
            CheckerFault
        elif
            not (System.String.IsNullOrWhiteSpace file)
            && System.IO.Path.IsPathRooted file
            && not (exists file)
        then
            VanishedFile
        else
            AboutThisTree

    /// `classifyWithSuspect` with no suspect files.
    let classifyWith (exists: string -> bool) (source: string) (file: string) (message: string) : RedCauseKind =
        classifyWithSuspect exists Set.empty source file message

    /// `classifyWithSuspect` against the real filesystem.
    let classify (suspect: Set<string>) (source: string) (file: string) (message: string) : RedCauseKind =
        classifyWithSuspect System.IO.File.Exists suspect source file message

    /// The files whose CURRENT FCS check is suspect: any file holding an `fcs-internal`
    /// entry, at any severity. The daemon writes that key for a file on every check and
    /// fills it only when the check reported a type incompatible with ITSELF, so it is
    /// present exactly while the file's latest check is one whose answer is not a
    /// reading of the code. Joined by FILE, not by check version (the ledger's wire form
    /// carries none): an analyzer result from an earlier, clean check of a file whose
    /// latest check is suspect is moved too. That can only turn a red into no verdict,
    /// never into a green, and the next clean check clears the key.
    let suspectFiles (entries: (string * string) seq) : Set<string> =
        entries
        |> Seq.choose (fun (file, source) ->
            if source = FsHotWatch.PluginActivity.FcsInternalPluginName then
                Some file
            else
                None)
        |> Set.ofSeq

    /// The causes that are NOT claims about the tree on disk. ONE definition of the
    /// selection, asked by every surface that needs it: both transports count these to
    /// decide whether a red becomes `StaleDaemonState`/NO VERDICT, and the terminal
    /// renderer lists them to say which part of the wall in front of the reader is not
    /// theirs. Three hand-written `List.filter (not << isAboutThisTree)`s is three
    /// chances for the number that decides the exit code to disagree with the lines
    /// printed beside it.
    let unattributable (causes: RedCause list) : RedCause list =
        causes |> List.filter (fun c -> not (RedCauseKind.isAboutThisTree c.Kind))

/// How many causes a verdict lists before it starts counting instead. A red from a
/// cross-file FCS fault arrives in the dozens, and a verdict file that is mostly one
/// repeated message is not more informative than a verdict file that says so.
[<Literal>]
let MaxRedCauses = 10

/// The verdict itself. `Incomplete` is the third answer: nothing is known to be broken,
/// and nothing is known to be sound either — a `confirm` that ran impact-filtered tests
/// lands here, and so does a check whose coverage could not be confirmed. NEVER a green.
type Outcome =
    /// Green RELATIVE TO a baseline — the full-suite run every test
    /// this check skipped was last executed in (or the positive statement that there
    /// is no test suite). Not an annotation on a green: a green with nothing to be
    /// relative to has no constructor. See `CheckVerdict.Baseline`.
    | Green of baseline: CheckVerdict.Baseline
    | Red
    | Incomplete of reason: string
    /// Nothing was verified because there was no available PROJECT MODEL
    /// to verify against — a re-discovery in flight, a discovery that never completed or
    /// produced nothing, or a daemon that did not say. Its own kind, never folded into
    /// `incomplete`'s "no tests ran": that answer is also what a HEALTHY model with
    /// nothing to re-verify gives, and the reader's next action is the opposite one.
    /// The verdict's `projectModel` field says which unavailable state it was.
    | ModelUnavailable of reason: string

module Outcome =
    /// The wire tag. Total.
    let tag (o: Outcome) : string =
        match o with
        | Green _ -> "green"
        | Red -> "red"
        | Incomplete _ -> "incomplete"
        | ModelUnavailable _ -> "model-unavailable"

/// The words a non-green `CheckOutcome` is explained in — ONE copy, read by every
/// surface that has to explain one: this file's structured `Outcome`, the daemon-path
/// terminal (`IpcOutput`) and the daemon-less one (`RunOnceCheck`).
///
/// They lived as three hand-synced copies, and the `waiting on build` text is the
/// reason that mattered: it is the message a WEDGED caller reads, so it is the one
/// message that must never be the stale copy. The change that named `fshw confirm` as the
/// escape had to edit all three to add the same two sentences, and a grep for the prose found only two of them.
///
/// Cause and remedy are separate bindings because the surfaces join them differently —
/// the terminals put the remedy on its own line, the structured payload keeps one
/// string — and that difference is presentation, which may vary. The words may not.
module CheckProse =

    /// The line `confirm` prints when the tests that ran are not the full suite and it
    /// is about to FORCE one (`CheckVerdict.confirmNeedsFullRun`). One sentence for both
    /// transports: the daemon path and `--run-once` escalate the same way, so they say
    /// so the same way.
    let forcingFullSuite (scope: IpcParsing.TestScope) : string =
        $"  Confirm: the tests that ran were %s{TestScope.describe scope} — running the FULL suite to earn a verdict..."

    /// A test run as the terminal names it: its id, or the fact that there was none.
    let describeRun (runId: System.Guid option) : string =
        match runId with
        | Some id -> "run " + id.ToString("N")
        | None -> "no recorded run"

    /// `confirm --fresh` or `--from-records` over a reading that is already full-suite, from
    /// a run that does not answer it (`CheckVerdict.answers`).
    let forcingNewRun (freshness: CheckVerdict.Freshness) (runId: System.Guid option) : string =
        match freshness with
        | CheckVerdict.Freshness.RecordedOrNewRun ->
            $"  Confirm --from-records: the full-suite evidence on hand is %s{describeRun runId}, which this confirm \
               did not launch — taking each project from its record, and running the others in full..."
        | CheckVerdict.Freshness.MayReuse
        | CheckVerdict.Freshness.RequireNewRun ->
            $"  Confirm --fresh: the full-suite evidence on hand is %s{describeRun runId}, which this confirm did not \
               launch — running the FULL suite again..."

    /// What happened. Never a red: nothing failed, and nothing was verified either.
    let waitingOnBuildCause =
        "waiting on build — a test project's build artifact was not produced, so its \
         tests did not run. Nothing was verified (not a pass) and nothing failed (not a \
         red); re-run once the build settles."

    /// What to DO about it — the half that had to be added because the cause alone left
    /// the caller with an instruction that could not work.
    ///
    /// `fshw confirm` is the escape, and restarting the daemon explicitly is NOT one:
    /// the task cache is `FileTaskCache` on disk under `.fshw/`, so it survives `fshw
    /// stop` and a reboot. That folk remedy was advised for months and never cleared
    /// anything by itself; saying so here is the only place a wedged caller will read it.
    let waitingOnBuildRemedy =
        "If an otherwise-unchanged re-run says this again, the build is serving a \
         cached result its outputs no longer support: run `fshw confirm`, which forces \
         a real build. Restarting the daemon does NOT — the task cache is on disk."

    /// The OTHER cause of "waiting on build", and the reason the pair
    /// above could not stay the only answer: for a stale-artifact refusal every clause
    /// of it is wrong. The artifact WAS produced. The build already ran — an observed
    /// gate printed `✓ build` in the same run as the refusal — so "the build is serving a
    /// cached result" misnames the mechanism, which is MSBuild's incremental `Copy`
    /// skipping a file whose timestamps compared equal. And both remedies it names cost
    /// a full gate cycle to arrive back at the identical refusal, which is precisely the
    /// "re-run the identical command, get the identical failure" defect this message
    /// exists to delete.
    ///
    /// So this one states the cause it actually has, names every affected project by
    /// carrying the per-project deferrals VERBATIM (each already names its project, the
    /// stale file and the command that repairs it — there is no second list to truncate
    /// or to keep in step), and rules out the three remedies that do not work. Same
    /// shape as `staleDaemonState`, for the same reason: the sentence that saves the
    /// cycle is the one naming the remedy that does NOT help.
    let staleBuildOutput (deferrals: string list) =
        let listed = deferrals |> List.map (fun d -> $"\n  · %s{d}") |> String.concat ""

        $"waiting on build — %d{List.length deferrals} test project(s) did NOT run because their build OUTPUT is \
           stale: the artifact exists, but its bytes do not match the sources it was built from, so running the \
           suite would have tested code you did not write. Nothing was verified (not a pass) and nothing failed \
           (not a red).%s{listed}\nRemedy: run `dotnet build`. If it reports success while this persists, the copy \
           is timestamp-inverted and only `dotnet build --no-incremental` re-emits it. Re-running the gate does \
           NOT clear this, and neither does `fshw confirm` nor restarting the daemon — this is bytes on disk, not \
           the task cache."

    /// A test HOST that DIED, in its own words.
    ///
    /// The sentence that does the work is the second one. A reader who reaches this
    /// message has, historically, just been shown a wall of per-test rows at 0ms and is
    /// about to start bisecting; they need to be told, before anything else, that those
    /// rows are a transcript of a run that was killed and not a list of findings.
    ///
    /// It also rules out the remedy that does not apply. This is NOT `waitingOnBuild`:
    /// nothing settles, so "re-run once the build settles" would send the reader to wait
    /// for an event that is not coming. A host killed for want of CPU needs a quieter
    /// machine, and a host that keeps dying on a quiet one is a real defect worth
    /// chasing — which is the distinction the message has to leave open, because the
    /// tool cannot tell which it is.
    let runnerAborted (aborts: string list) =
        let listed = aborts |> List.map (fun a -> $"\n  · %s{a}") |> String.concat ""

        $"NO VERDICT — %d{List.length aborts} test host(s) were KILLED mid-run, so their tests did not            finish.%s{listed}\nNOTHING WAS VERIFIED: nothing is reported broken — do NOT go looking for a            regression — and nothing is reported sound either. Any per-test lines in the run output are a            TRANSCRIPT of a killed run, not findings: a test the host never reached is written out the same way as            one that ran, which is why they are not counted here.\nRemedy: re-run on a machine with headroom            (`dotnet fshw test-rerun`, or the whole gate). Re-running under the same load will abort again, and a            host that keeps dying on an IDLE machine is a real defect — that one is worth chasing."

    /// AC5. The gate's own answer to "is `fshw stop` still needed?" —
    /// stated by the tool, at the moment it is needed, instead of left in a document nobody opens.
    ///
    /// It names the remedy AND rules out the wrong one. `fshw scan` is what the docs
    /// advised for this class and it has never cleared it: the FCS internal-error storm
    /// of 2026-08-12 survived a scan and vanished on a stop. An operator who tries the
    /// documented remedy first loses another full gate cycle, so the sentence that saves
    /// the cycle is the one that says which remedy does NOT work.
    /// What ran passed, and nothing vouches for what did not run. The
    /// remedy is the one the daemon takes on its own — its next run is the full suite —
    /// so the reader is told to re-run rather than to hunt for a failure.
    let noBaseline (reason: string) =
        $"NO FULL-SUITE BASELINE — %s{reason}. The tests that ran passed, but an impact-filtered run is only green \
           RELATIVE to a full-suite run that executed the tests it skipped, and there is none to be relative to. \
           Nothing failed (not a red) and nothing is proven (not a pass). The daemon widens its next run to the full \
           suite to earn one: re-run `fshw check`, or `fshw confirm`."

    let staleDaemonState (unattributable: int) =
        $"NO VERDICT — all %d{unattributable} failing diagnostic(s) are ones this run cannot attribute to the tree on \
           disk: an FCS fault (an `internal error:`, or an error from a check that reported a type incompatible \
           with ITSELF — either way the checker found nothing) or a diagnostic against a file \
           that is no longer there.\nNothing is reported broken — do NOT go looking for a defect — and nothing is \
           reported sound either. The daemon already re-checked the suspect answers once for this tree before \
           grading, and these survived. This is stale daemon state: run `fshw stop`, then re-run; a new daemon runs \
           the suite again. Re-running `check` or `fshw scan` does NOT clear it. See `reddenedBy[].kind` in the \
           verdict for which cause was which."

    /// The run FINISHED and its result never made it back.
    ///
    /// Every other refusal in this module is a variation on "spend the time again".
    /// This one must not read like them, because the time was already spent: the words
    /// point at the evidence the daemon wrote before the fault, so a reader's first
    /// move is to look at a finished run rather than to start another one.
    let resultUnreceived (reason: string) =
        $"NO VERDICT — the daemon FINISHED this run (it built, it ran the suite, it committed its evidence) and \
           this CLI then failed before it could receive the result: %s{reason}\nNothing is reported broken and \
           nothing is reported sound — but unlike every other no-verdict here, the work is DONE. The run's own \
           output is already on disk under `.fshw/test-runs/`; read that before spending another full cycle. If \
           this recurs, it is the size of what the daemon is being asked to hand back, not the size of the box."

    /// `confirm --fresh` graded a run it did not launch. The words name the flag, because
    /// the remedy is its opposite: a plain `confirm` would have accepted this evidence.
    let noNewRun (daemonLog: string) (reason: string) =
        $"NO VERDICT — this confirm must grade a full-suite run it launched, and %s{reason}.\nThe forced \
           run was refused, faulted or never reported back. Nothing is reported broken and nothing is reported \
           sound; see %s{daemonLog} for why the run did not start, then run the same command again."

    /// A reading taken without an available project model, in its own
    /// words — the cause and the remedy both come from the reading, because a model
    /// mid-rediscovery settles on its own and a failed one does not. The sentence that
    /// does the work is the second: this is NOT "no tests needed to run".
    let modelUnavailable (daemonLog: string) (reading: IpcParsing.ProjectModelReading) =
        let detail =
            IpcParsing.ProjectModelReading.describeUnavailable daemonLog reading
            |> Option.defaultValue "PROJECT MODEL UNAVAILABLE."

        $"NO VERDICT — %s{detail}\nThis is not an empty test selection: nothing was checked against a settled \
           project model, so nothing is reported broken and nothing is reported sound."

    /// A scope that could not be READ. Its own words, never `confirm`'s: this is not
    /// "the run was too narrow", it is "we could not see what the run was" — and a
    /// consumer told the former would retry a broken check forever.
    let scopeUnreadable (reason: string) =
        $"NO VERDICT — the test scope could not be read (%s{reason}).\nThat is not the same as \"no tests were \
           needed\": a read that faulted cannot rule out that ZERO tests ran, which is the one thing a green \
           may never mean. Nothing is reported broken, and nothing is reported sound either."

    /// A run that executed no tests, and why. The verdict file records exactly this; the
    /// terminal prefixes `NO VERDICT — `. Never `scopeTooNarrow`'s template: that one
    /// interpolates the scope's description, which for this case is itself a sentence
    /// ("no tests ran — …"), so it would print "the tests that ran were no tests ran".
    let noTestsRan (reason: NoTestsReason) =
        $"NO TESTS RAN — nothing was verified. This is not a pass; it is an absence of evidence. (%s{NoTestsReason.describe reason})"

    /// A scope that was read but cannot support the requested evidence claim.
    let scopeTooNarrow (scope: TestScope) =
        $"NO VERDICT — the tests that ran were %s{TestScope.describe scope}, \
           not the full suite.\nThis run did not establish the requested test evidence. \
           Nothing is reported broken, but nothing is reported sound either."

    /// THE explanation for a decided `CheckOutcome` — which words apply, not just what
    /// the words are. The last hand-synced copy this module's charter had left open.
    ///
    /// The sentences above were already shared; the arm-by-arm dispatch that SELECTS
    /// between them was not, and it stood duplicated in `IpcOutput` and `RunOnceCheck` —
    /// each carrying a comment promising the other that they say the same thing.
    /// each had to add their arms twice. That is the
    /// whole argument: whether a daemon served the check may not change what the answer
    /// MEANS, so it must not be expressible for it to.
    ///
    /// There is no longer any difference to express: neither path re-scans, so neither
    /// has a number of attempts to report, and the parameter that carried one is gone.
    ///
    /// `None` for `Clean` and `FailuresFound`: those are already explained by what the
    /// reader is looking at — the plugin lines, the red causes — and a sentence here would
    /// only repeat it. Exhaustive with NO wildcard, so a new `CheckOutcome` case has to be
    /// given words rather than silently inheriting "say nothing".
    ///
    /// `daemonLog` is the daemon log the words send the reader to (`DaemonConfig.DaemonLog`).
    let explainOutcome (daemonLog: string) (outcome: CheckVerdict.CheckOutcome) : string option =
        match outcome with
        | CheckVerdict.CheckOutcome.Incomplete unverified ->
            // No re-scan count to report any more, and no parameter to carry one: both
            // paths now decide from ONE settled read, so there is no second attempt whose
            // number a reader could act on. A parameter only ever passed `None` is a
            // vocabulary kept alive by nothing.
            let detail =
                match unverified with
                | CheckVerdict.Unverified.Files n -> $"%d{n} file(s) could not be checked"
                | CheckVerdict.Unverified.Unconfirmed -> "coverage could not be confirmed"

            Some $"Check incomplete: %s{detail}"
        // Non-green, but "could not complete", never a red — see `CheckOutcome`. A
        // distinct exit 2 so an autonomous loop / deploy preflight retries rather than
        // treating it as a test failure.
        | CheckVerdict.CheckOutcome.WaitingOnBuild [] ->
            Some $"Check incomplete: %s{waitingOnBuildCause}\n%s{waitingOnBuildRemedy}"
        // The stale-output cause, in its own words: retrying is the one
        // thing that cannot help here, so the generic "re-run once the build settles"
        // above would cost a whole gate cycle to arrive back at this same refusal.
        | CheckVerdict.CheckOutcome.WaitingOnBuild stale -> Some $"Check incomplete: %s{staleBuildOutput stale}"
        // A killed host, in its own words — never `waitingOnBuild`'s
        // (nothing settles here) and never the silence `FailuresFound` gets (the reader
        // is looking at a transcript that LOOKS like a list of failures, and the whole
        // point is to tell them it is not).
        | CheckVerdict.CheckOutcome.RunnerAborted aborts -> Some(runnerAborted aborts)
        // Refused in BOTH modes, so it must not borrow `confirm`'s words: this is not
        // "the run was too narrow", it is "we could not see what the run was".
        | CheckVerdict.CheckOutcome.UnearnedScope(ScopeUnreadable reason) -> Some(scopeUnreadable reason)
        // Refused in BOTH modes too, and not "too narrow" either: nothing ran at all. The
        // same words `outcomeOfCheck` records, so the terminal and the file agree.
        | CheckVerdict.CheckOutcome.UnearnedScope(NoTestsRun reason) -> Some $"NO VERDICT — %s{noTestsRan reason}"
        // Nothing failed, and that is precisely the point: `confirm` was asked for a
        // claim about the whole suite and the tests that ran do not support one, so it
        // has no verdict to give. Say so; never launder it into a green.
        | CheckVerdict.CheckOutcome.UnearnedScope scope -> Some(scopeTooNarrow scope)
        // Its own words, because the usual reading of an exit 3 — "the
        // run was too narrow, run `confirm`" — is only half right here: the run may have
        // been the full suite, and what is missing is the record that it was.
        | CheckVerdict.CheckOutcome.NoBaseline reason -> Some(noBaseline reason)
        // AC5. Every failing diagnostic was unattributable to this tree,
        // so the run has no verdict — and the remedy is named HERE, where the person who
        // needs it is looking, rather than left in a document they have not read.
        | CheckVerdict.CheckOutcome.StaleDaemonState n -> Some(staleDaemonState n)
        // Its own words for the same reason `RunnerAborted` has its own:
        // the reader is about to draw the usual conclusion from a non-zero exit, and the
        // usual conclusion — "re-run it" — is the expensive wrong move here.
        | CheckVerdict.CheckOutcome.ResultUnreceived reason -> Some(resultUnreceived reason)
        // Never borrows the "NO TESTS RAN" words: those describe a model
        // that selected nothing, and this model was never there to select from.
        | CheckVerdict.CheckOutcome.ModelUnavailable reading -> Some(modelUnavailable daemonLog reading)
        | CheckVerdict.CheckOutcome.NoNewRun reason -> Some(noNewRun daemonLog reason)
        | CheckVerdict.CheckOutcome.Clean _
        | CheckVerdict.CheckOutcome.FailuresFound -> None

/// Derive the file's outcome from the check's — the SAME value the exit code is
/// derived from, so the two can never disagree. `daemonLog` as for `explainOutcome`.
let outcomeOfCheck (daemonLog: string) (outcome: CheckVerdict.CheckOutcome) : Outcome =
    match outcome with
    | CheckVerdict.CheckOutcome.Clean baseline -> Green baseline
    // `incomplete`, never `green`, and the reason names the missing
    // baseline so a consumer of `verdict.json` reads "re-run" rather than "tests failed".
    | CheckVerdict.CheckOutcome.NoBaseline reason -> Incomplete(CheckProse.noBaseline reason)
    | CheckVerdict.CheckOutcome.FailuresFound -> Red
    | CheckVerdict.CheckOutcome.Incomplete(CheckVerdict.Unverified.Files n) ->
        Incomplete $"%d{n} file(s) could not be checked"
    | CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed ->
        Incomplete "coverage could not be confirmed"
    | CheckVerdict.CheckOutcome.WaitingOnBuild [] ->
        // A DISTINCT `incomplete` reason in `.fshw/verdict.json` — the deploy
        // preflight reads the structured outcome (`incomplete`, exit 2), never the
        // prose, so "waiting on build" is a retry signal, not "tests failed".
        // One string here: this payload is a JSON field, not a terminal.
        Incomplete $"%s{CheckProse.waitingOnBuildCause} %s{CheckProse.waitingOnBuildRemedy}"
    | CheckVerdict.CheckOutcome.WaitingOnBuild stale ->
        // The stale-output cause gets its own reason IN THE FILE, not only at the
        // terminal. A consumer that reads `verdict.json` — the deploy preflight, an
        // autonomous loop — is exactly the reader who would otherwise retry forever:
        // this defer does not settle on its own, and the reason has to say so where the
        // retry decision is actually made.
        Incomplete(CheckProse.staleBuildOutput stale)
    // `incomplete`, never `red`. This is the machine-readable half of
    // the whole change: a consumer reading `verdict.json` sees `outcome: "incomplete"`
    // with a reason that names the abort, so it never has to infer "0ms means never
    // ran" from a suite listing. Exit 2 beside it, from the SAME `CheckOutcome`.
    | CheckVerdict.CheckOutcome.RunnerAborted aborts -> Incomplete(CheckProse.runnerAborted aborts)
    | CheckVerdict.CheckOutcome.UnearnedScope(NoTestsRun reason) ->
        // "0 projects selected" is an INCOMPLETE check, never a pass, and must not be
        // renderable as a green on any surface.
        Incomplete(CheckProse.noTestsRan reason)
    | CheckVerdict.CheckOutcome.UnearnedScope(ScopeUnreadable reason) ->
        // Not "the scope was too narrow" — the scope is UNKNOWN because reading it
        // failed, so this run cannot say whether anything ran at all. Its own reason,
        // because a consumer that sees the generic "not the full suite" would read a
        // broken check as a merely-narrow one and retry forever.
        Incomplete
            $"THE TEST SCOPE COULD NOT BE READ (%s{reason}) — so this run cannot say whether any test ran. Not a pass; \
               an absence of evidence."
    | CheckVerdict.CheckOutcome.UnearnedScope scope ->
        Incomplete
            $"the tests that ran were %s{TestScope.describe scope}, not the full suite — the requested full-suite evidence was not earned"
    // `incomplete`, never `red`: the structured outcome is what a deploy
    // preflight reads, and "the daemon is stale" must route to retry-after-stop, not to
    // "tests failed". The prose is `CheckProse`'s single copy — the same words the two
    // terminals print.
    | CheckVerdict.CheckOutcome.StaleDaemonState n -> Incomplete(CheckProse.staleDaemonState n)
    // `incomplete` in the FILE, and exit 7 beside it — the two are not
    // in tension. The file's `outcome` says what is known about the CODE, and nothing is:
    // the result never arrived. The exit code says what is known about the ANSWER, and
    // that is the fact this case exists to carry. Folding it into the file as a fourth
    // `outcome.kind` would break every consumer that switches on three; giving it no
    // exit code of its own would leave the caller unable to act on it at all.
    | CheckVerdict.CheckOutcome.ResultUnreceived reason -> Incomplete(CheckProse.resultUnreceived reason)
    // Its own `outcome.kind`, so a consumer of `verdict.json` can branch
    // on "wait for the model" without parsing prose — and exit 2 beside it.
    | CheckVerdict.CheckOutcome.ModelUnavailable reading ->
        ModelUnavailable(CheckProse.modelUnavailable daemonLog reading)
    // `incomplete`, the class of an unearned scope: the evidence asked for was not
    // produced, and nothing failed.
    | CheckVerdict.CheckOutcome.NoNewRun reason -> Incomplete(CheckProse.noNewRun daemonLog reason)

// ---------------------------------------------------------------------------
// The check-vs-confirm sample every `confirm` already had
// ---------------------------------------------------------------------------

/// HOW the impact-scoped reading was obtained. On the wire, and required to read the
/// sample honestly.
///
/// The two are not interchangeable evidence. An EXECUTED reading is a second run: it
/// answers what `check` would have concluded including the effects of running fewer tests
/// — order, isolation, shared fixtures. A PROJECTED one is arithmetic over ONE run: it
/// answers what `check`'s selection would have REACHED, and nothing about what a narrower
/// execution would have done differently. A consumer counting divergences that cannot
/// tell them apart is averaging two different measurements.
[<RequireQualifiedAccess>]
type SampleBasis =
    /// `confirm` escalated. The impact-scoped run RAN, and this is what it concluded.
    | Executed
    /// `confirm` did not escalate — the run its own scan provoked was already unfiltered,
    /// which is the common case in CI. The reading is derived by projecting THAT run's
    /// result through the impact selection `check` would have used, retained at the
    /// moment the scope was widened past it.
    | ProjectedFromFullRun
    /// A basis token from another version. Kept VERBATIM so a round-trip does not rewrite
    /// a newer file into a claim this build invented, and treated as the weaker evidence
    /// everywhere it matters: a basis we cannot attribute may not license the strongest
    /// classification.
    ///
    /// Deliberately NOT what an ABSENT field reads as — absence means the verdict predates
    /// the field, and every one of those samples was executed.
    | UnknownBasis of token: string

module SampleBasis =
    /// The wire token. Total, and verbatim for a token this build did not write.
    let token (b: SampleBasis) : string =
        match b with
        | SampleBasis.Executed -> "executed"
        | SampleBasis.ProjectedFromFullRun -> "projected-from-full-run"
        | SampleBasis.UnknownBasis t -> t

    /// Read a token back. TOTAL — an unrecognized token is recorded as such, never
    /// rounded to `Executed`, which would claim a second run happened.
    let ofToken (s: string) : SampleBasis =
        match s with
        | "executed" -> SampleBasis.Executed
        | "projected-from-full-run" -> SampleBasis.ProjectedFromFullRun
        | other -> SampleBasis.UnknownBasis other

    /// Can this basis produce a `CheckOnlyFailures`?
    ///
    /// A PROJECTION cannot, structurally: it reads one run, so a test that passed in that
    /// run is a test it saw pass, and it has no way to know the narrower run would have
    /// failed it. Claiming a check-only failure from a projection would be asserting an
    /// isolation- or order-sensitivity nobody observed. `ofRun` enforces this rather than
    /// trusting every future caller to remember it.
    let canSeeCheckOnlyFailures (b: SampleBasis) : bool =
        match b with
        | SampleBasis.Executed -> true
        | SampleBasis.ProjectedFromFullRun
        | SampleBasis.UnknownBasis _ -> false

/// What the IMPACT-SCOPED reading concluded — what `check` would have said about the very
/// tree, daemon and instant this `confirm` graded.
///
/// It is the ONE reading fshw cannot get any other way. `check` and `confirm` are separate
/// invocations, so comparing them means comparing two trees: a full day of running them
/// side by side (2026-08-06) produced not one clean pair, because the tree moved between
/// every invocation. Recorded here, the two readings share a tree, a daemon, a scan
/// generation and an instant — for free, because nothing extra runs.
///
/// It arrives two ways, and `Basis` says which (see `SampleBasis`):
///
///   * EXECUTED — `confirm` found the run it was handed impact-filtered
///     (`CheckVerdict.confirmNeedsFullRun`), graded it in `InnerLoop`, said so, and ran the
///     whole suite to earn a verdict. That first reading used to survive only as a log
///     line. See `impactScopedRun`.
///   * PROJECTED — `confirm` did not have to escalate, because it had already widened the
///     scope before the scan. The suite still runs once and the reading is derived from
///     it, through the impact selection retained at the widening. See
///     `projectedImpactScopedRun`.
///
/// Graded in `InnerLoop` mode on the executed path, deliberately — see `impactScopedRun`.
[<RequireQualifiedAccess>]
type MissedFailures =
    | NotEnumerable
    | Enumerated of IpcParsing.MissedFailure list

type ImpactScopedRun =
    {
        Scope: TestScope
        Outcome: Outcome
        /// The projects this reading saw fail. For an EXECUTED reading, the ones whose
        /// CTRF report recorded at least one failing test in that run; for a PROJECTED
        /// one, the ones where the retained selection actually REACHES a failure — not
        /// every suite that failed, which the verdict's own `suites` already carries.
        ///
        /// Names only: the counts live in the run's own reports, and a second copy here
        /// would be a second thing to keep in step.
        FailingSuites: string list
        /// EXECUTED or PROJECTED — see `SampleBasis`. A verdict written before this field
        /// existed reads as `Executed`, which is what those samples were.
        Basis: SampleBasis
        Missed: MissedFailures
    }

/// How the impact-scoped reading compared with the full-suite verdict `confirm` went on to
/// earn.
///
/// NOT a bool. A bool has one way of being false, and there are three different ways of
/// not having an agreement — one of which is an fshw DEFECT and two of which are not a
/// comparison at all. Collapsing them is the same mistake as `Coverage.Unknown` reading as
/// `Complete`: the states that mean "we do not know" must not be spendable as the state
/// that means "we checked".
[<RequireQualifiedAccess>]
type Divergence =
    /// Both readings existed and answered the same — both clean, or both red. THE data
    /// point: same tree, same daemon, same instant.
    | Agreed
    /// The impact-scoped run was GREEN and the full suite was RED: the selector did not
    /// choose a test that fails. This is an fshw DEFECT, not a merge
    /// saved — `check` told someone their change was fine and it was not. The case this
    /// whole record exists to surface.
    | CheckMissedFailures
    /// The impact-scoped run was RED and the full suite was GREEN: a stale red, a flake, or
    /// a test-isolation defect (a test that only passes with company). `check` may well be
    /// the honest one here — what it is not is agreement.
    | CheckOnlyFailures
    /// `confirm` offered NEITHER reading: it did not escalate (so there is no executed
    /// impact-scoped run beside the verdict) and no projection was even attempted.
    ///
    /// This USED to be the common case, and that is the bug the rework fixed. `confirm`
    /// sends `set-scope full` before it scans (`Program.ensureAndQueryErrors`,
    /// `RunOnceCheck.runOnceAndVerdictWith`), so any run its own scan provokes is
    /// unfiltered — which meant the escalation never fired in CI and every verdict landed
    /// here, honestly stating that nothing was compared and producing no data at all.
    /// A non-escalating `confirm` now offers `CheckScopedEvidence.ProjectedThrough`
    /// instead, so it reaches a real classification or an `Incomparable` that says why.
    ///
    /// What is left here: a `confirm` that aborted before it could ask (a wedged plugin, a
    /// daemon that went away mid-wait) without having escalated first. STATED, never left
    /// as an absence, and never counted as an agreement — nothing was compared.
    | NoImpactScopedRun
    /// One of the two readings reached no answer to compare. An escalated run that dies on
    /// compile errors produces no full-suite result, and "could not compare" may never
    /// collapse into "agreed".
    | Incomparable of reason: string
    /// NO comparison is on record: the verdict predates the check-comparison record, or it is a
    /// `check`, which never escalates and so never makes one.
    ///
    /// This is what an ABSENT field reads as. It is deliberately distinct from every case
    /// above, so "nobody recorded anything" can never be read as "they agreed".
    | NotRecorded

module Divergence =
    /// The wire token. Total.
    let token (d: Divergence) : string =
        match d with
        | Divergence.Agreed -> "agreed"
        | Divergence.CheckMissedFailures -> "check-missed-failures"
        | Divergence.CheckOnlyFailures -> "check-only-failures"
        | Divergence.NoImpactScopedRun -> "no-impact-scoped-run"
        | Divergence.Incomparable _ -> "incomparable"
        | Divergence.NotRecorded -> "not-recorded"

    /// Does this classification CLAIM that two readings were compared — and therefore
    /// require the impact-scoped one to be recorded beside it?
    ///
    /// Total, so a new case must be classified by an explicit edit rather than defaulting
    /// to "needs nothing", which is how a record claiming a comparison it never made gets
    /// written.
    let claimsAComparison (d: Divergence) : bool =
        match d with
        | Divergence.Agreed
        | Divergence.CheckMissedFailures
        | Divergence.CheckOnlyFailures -> true
        | Divergence.NoImpactScopedRun
        | Divergence.Incomparable _
        | Divergence.NotRecorded -> false

    /// Does this classification ASSERT that there was nothing to compare — and therefore
    /// require that no impact-scoped run is recorded beside it?
    ///
    /// `Incomparable` is in NEITHER predicate, deliberately: `confirm` escalated and the
    /// reading is there, or the classification came from a build this one cannot read and
    /// it is not. Both are honest `Incomparable`s.
    let assertsNothingToCompare (d: Divergence) : bool =
        match d with
        | Divergence.NoImpactScopedRun
        | Divergence.NotRecorded -> true
        | Divergence.Agreed
        | Divergence.CheckMissedFailures
        | Divergence.CheckOnlyFailures
        | Divergence.Incomparable _ -> false

/// The check-vs-confirm comparison sample as ONE value: the classification, and the reading it
/// classified. They are only meaningful together, so they travel together and `validate`
/// refuses the two pairs that are self-contradictory (see `divergenceAgreesWithRecord`).
type CheckComparison =
    { Divergence: Divergence
      ImpactScoped: ImpactScopedRun option
      FailureRecall: FailureRecall option }

module CheckComparison =
    /// What a `check` records, and what a verdict written before the check-comparison record
    /// reads as.
    let notRecorded: CheckComparison =
        { Divergence = Divergence.NotRecorded
          ImpactScoped = None
          FailureRecall = None }

    /// The one thing the two runs can be compared ON: did it find failures? `Incomplete` is
    /// neither a yes nor a no — it is the ABSENCE of an answer, and folding it into "found
    /// nothing" is exactly how "the escalated run died on compile errors" would come to
    /// read as agreement.
    let private failuresFound (o: Outcome) : bool option =
        match o with
        | Green _ -> Some false
        | Red -> Some true
        | Incomplete _
        | ModelUnavailable _ -> None

    let private whyNoAnswer (o: Outcome) : string =
        match o with
        | Incomplete reason
        | ModelUnavailable reason -> reason
        | Green _
        | Red -> Outcome.tag o

    /// THE classification, and the only door into a `CheckComparison` that claims one.
    ///
    /// `earned` is the outcome THIS verdict records — the full-suite result `confirm` went
    /// and got — not the pre-escalation one.
    let ofRun (impactScoped: ImpactScopedRun option) (earned: Outcome) : CheckComparison =
        let divergence =
            match impactScoped with
            | None -> Divergence.NoImpactScopedRun
            | Some pre ->
                match failuresFound pre.Outcome, failuresFound earned with
                | Some checkFoundFailures, Some confirmFoundFailures ->
                    match checkFoundFailures, confirmFoundFailures with
                    | false, true -> Divergence.CheckMissedFailures
                    // A check-only failure is a claim that the SAME code fails narrow and
                    // passes wide — order, isolation, a shared fixture. Only an EXECUTED
                    // reading can have observed that. A projection reads one run: a test
                    // it saw pass is a test that passed, and this pair means its own
                    // arithmetic contradicted the run it was derived from. Refused, not
                    // reported: an unobserved isolation defect is a worse thing to assert
                    // than an unanswered question.
                    | true, false when not (SampleBasis.canSeeCheckOnlyFailures pre.Basis) ->
                        Divergence.Incomparable
                            "the projected reading found failures the full run did not — a projection cannot observe \
                             an isolation- or order-sensitive failure, so this is a contradiction in the projection, \
                             not a finding about the tests"
                    | true, false -> Divergence.CheckOnlyFailures
                    | _ -> Divergence.Agreed
                // The escalated run is checked FIRST: when neither side answered, the fact
                // worth recording is that the run `confirm` FORCED produced nothing, which
                // is the failure mode the case was named for.
                | _, None ->
                    Divergence.Incomparable
                        $"the escalated full-suite run reached no verdict to compare with (%s{whyNoAnswer earned})"
                | None, _ ->
                    Divergence.Incomparable
                        $"the impact-scoped run reached no verdict of its own (%s{whyNoAnswer pre.Outcome})"

        { Divergence = divergence
          ImpactScoped = impactScoped
          FailureRecall = None }

/// The identity of the fshw that produced a verdict — `DaemonIdentity.BinaryIdentity`
/// reused, not a fourth identity type.
///
/// `treeHash` content-addresses the verdict's SUBJECT; this content-addresses its
/// PRODUCER. Both halves are needed, or a stale daemon writes a verdict for an UNCHANGED
/// tree, the `treeHash` matches, and the verdict reads as current.
type Producer = DaemonIdentity.BinaryIdentity

module Producer =
    /// The fshw running right now (version + content hash of its binary).
    let current () : Producer = DaemonIdentity.currentIdentity ()

    /// Do two producers refer to the same binary — as far as a VERDICT is concerned?
    ///
    /// FAIL CLOSED. Deliberately differs from `DaemonIdentity.compareIdentity`, which
    /// treats two UNHASHABLE binaries as a match. Same hash, same sentinel, different
    /// questions: "restart the daemon?" must fail OPEN (refusing on an unhashable binary
    /// would restart it every command and thrash the FCS cache), while "does this claim
    /// apply?" must fail CLOSED (accepting would let a verdict of unestablished
    /// provenance read as current). So an unhashable producer never matches — not even
    /// itself.
    let same (a: Producer) (b: Producer) : bool =
        ContentHash.isReadable a.ContentHash
        && ContentHash.isReadable b.ContentHash
        && String.Equals(a.ContentHash, b.ContentHash, StringComparison.Ordinal)
        && String.Equals(a.Version, b.Version, StringComparison.Ordinal)

/// Which verb produced the verdict, and therefore what it is allowed to claim.
/// `check` is the inner loop (impact-scoped, honest that it is); `confirm` runs the
/// full suite to confirm `check` told the truth (unfiltered, evidence-required).
type Command =
    | Check
    | Confirm

module Command =
    let token (c: Command) : string =
        match c with
        | Check -> "check"
        | Confirm -> "confirm"

    let ofCheckMode (mode: CheckVerdict.CheckMode) : Command =
        match mode with
        | CheckVerdict.InnerLoop -> Check
        | CheckVerdict.Confirmation -> Confirm

/// The on-disk verdict.
///
/// THE REPRESENTATION IS PRIVATE, and the only door in is `Verdict.create`. Without
/// that, `outcome` and `plugins` are assembled from independent sources and nothing
/// forbids the one state this file must never express:
///
///     {"outcome": "green", "plugins": [{"outcome": "fail"}]}
///
/// So `outcome` is not merely CORRELATED with `plugins`; it is CHECKED against them,
/// once, at the only place a `Verdict` can come into existence. A state that is a lie
/// is made unconstructible rather than documented as forbidden.
[<NoComparison>]
type Verdict =
    private
        {
            producedAt: DateTime
            command: Command
            producer: Producer
            runId: Guid option
            treeHash: string
            treeHashAlgorithm: string
            treeFileCount: int
            /// How many of `treeFileCount` came from
            /// `.fshw.json`'s `verdictInputs.hashed` rather than from the discovery
            /// walk, and how many declarations matched no file at all.
            ///
            /// Recorded because a declaration the tool ignores and a declaration the
            /// tool honours look IDENTICAL from outside — which is precisely how
            /// `verdictInputs` sat inert in a consuming repo while reading as
            /// protection. A repo that declares 29 inputs and reads back
            /// `treeDeclaredCount: 0` has been told.
            treeDeclaredCount: int
            treeAbsentDeclarationCount: int
            scope: TestScope
            /// The test projects in the solution that this run
            /// deliberately did NOT cover, each with the reason, exactly as
            /// `.fshw.json`'s `tests.excluded` declares them.
            ///
            /// `None` is NOT `Some []`, and the distinction is the point.
            /// `Some []` says "nothing was excluded" — a positive completeness
            /// claim this build establishes by reconciling the config against
            /// the solution before any test runs (`SolutionScope`). `None` says
            /// "this verdict does not answer that question", which is what a
            /// verdict written before the field existed is entitled to say and
            /// no more. Reading the second as the first would restore the very
            /// silence this field exists to end: a gap that is absent from the
            /// record, and absent is indistinguishable from none.
            excluded: SolutionScope.Exclusion list option
            /// The changed files whose changes selected no tests in this run's scope, and
            /// why — the reading's `TestRunReport.NotSelected`. `None` is "this verdict does
            /// not say", as for `excluded`, and is not `Some []`.
            notSelected: NotSelectedFile list option
            /// Which cause selected each project of the run — the reading's
            /// `TestRunReport.SelectedBy`. `None` is "this verdict does not say".
            selectedBy: ProjectAttribution list option
            /// How many of the graded run's tests each cause selected, per project, with
            /// the overlaps named (`SelectionTests`). Counted when the verdict is built, from
            /// the reports on disk, and read back as written. `None` is "this verdict does
            /// not say".
            testsByCause: SelectionTests.CauseTests list option
            /// The seeds that alone selected the most tests — the reading's
            /// `TestRunReport.SeedFanout`. `None` is "this verdict does not say".
            seedFanout: SeedFanoutReading option
            /// What the graded selection was priced at before it ran — the reading's
            /// `TestRunReport.Price`. `None` is "this verdict does not say".
            price: SelectionPrice.Reading option
            outcome: Outcome
            exitCode: int
            plugins: PluginVerdict list
            /// EVERY test run this check produced, and the reports each
            /// one wrote — the graded run FIRST, then the rest in the order they ran.
            /// `suites` is the flattening of this and holds no separate truth.
            runs: RunSuites list
            comparison: CheckComparison
            /// The failing ledger diagnostics this verdict's exit code
            /// was computed from, truncated to `MaxRedCauses`. Empty on a green — and
            /// empty on a red means the red came from a failing PLUGIN, which
            /// `plugins[]` already names.
            redCauses: RedCause list
            /// How many failing diagnostics there were before `redCauses` was
            /// truncated. A count, not a length: `redCauses.Length` answers "how many
            /// are printed here", which is a different question and the one nobody
            /// asked.
            redCauseCount: int
            /// The change that SELECTED this run's tests, truncated. Empty when
            /// nothing selected it (an unfiltered run), when no run has happened, and
            /// when the daemon predates the field — all of which must read as silence.
            ///
            /// Persisted because it answers a question only a LATER run asks: when a
            /// check selects nothing, "what was the last change that did trigger
            /// tests?" is answerable solely from the verdict left behind by the run
            /// that did. In memory it dies with the daemon.
            trigger: string list
            /// The true seed count before `trigger` was truncated, so a report can say
            /// "and N more" rather than implying the short list is all of them.
            triggerCount: int
            /// Hook steps, interval evidence, observed wall time and
            /// the owning invocation. Additive: a verdict written before the field
            /// existed reads back as `Attribution.none`.
            attribution: Attribution
            /// The project model this verdict's inputs were read against.
            /// `validate` ties it to `outcome` in both directions: a `Green` requires an
            /// available model, and a `ModelUnavailable` may not name one.
            projectModel: IpcParsing.ProjectModelReading
            /// The insights of every project the verdict's runs record as timed out: its long
            /// pole and share of the wall, its headroom, and whether the run was contended
            /// (AUTOMATION-1300). Evidence about the run, like `attribution`: it can neither
            /// redden nor green a verdict. Empty when nothing timed out, and when read from
            /// a verdict written before the field existed.
            timedOut: FsHotWatch.TestPrune.Insights.ProjectInsight list
            /// The receipt of the re-check run for this tree, if one ran: `null` when none did.
            suspectRecheck: FsHotWatch.SuspectRecheck.Receipt option
        }

    member this.ProducedAt = this.producedAt
    member this.Command = this.command

    /// The fshw binary that produced this verdict. A verdict from a different
    /// binary does not apply, however well its `treeHash` matches.
    member this.Producer = this.producer

    /// The run this verdict was GRADED from — the one whose scope and counts the
    /// outcome was computed against, i.e. the directory at `.fshw/test-runs/<runId>/`.
    /// `None` when NO test run happened, which is a fact the verdict states rather than
    /// a silence for the reader to decode.
    ///
    /// It is the graded run, NOT the whole of what this check executed:
    /// a check runs the tests in several batches and this names one of them. `Runs`
    /// names them all, and `Suites` covers all of them. A reader asking "did my test run
    /// in this check" must read those, never this one — reading this one is exactly how
    /// three sessions concluded their tests had never run.
    member this.RunId = this.runId
    member this.TreeHash = this.treeHash
    member this.TreeHashAlgorithm = this.treeHashAlgorithm
    member this.TreeFileCount = this.treeFileCount

    /// Files hashed because the repo DECLARED them — see the
    /// `treeDeclaredCount` field.
    member this.TreeDeclaredCount = this.treeDeclaredCount

    /// Declarations that matched no file and contributed a sentinel.
    /// Non-zero means the repo is not gating on what it thinks it is.
    member this.TreeAbsentDeclarationCount = this.treeAbsentDeclarationCount
    member this.Scope = this.scope

    /// The declared, reasoned gaps in this run's scope — see the
    /// `excluded` field. `None` means the verdict does not say.
    member this.Excluded = this.excluded

    /// The changed files that selected no tests — see the `notSelected` field.
    member this.NotSelected = this.notSelected

    /// Which cause selected each project — see the `selectedBy` field.
    member this.SelectedBy = this.selectedBy

    /// How many tests each cause selected — see the `testsByCause` field.
    member this.TestsByCause = this.testsByCause

    /// The seeds that alone selected the most tests — see the `seedFanout` field.
    member this.SeedFanout = this.seedFanout
    /// What the graded selection was priced at — see the `price` field.
    member this.Price = this.price

    /// Never `Green` while any plugin below is failing. Guaranteed by `create`.
    member this.Outcome = this.outcome

    /// The exit code the producing command returned. Carried so the file and
    /// the process agree in the record, not just by convention.
    member this.ExitCode = this.exitCode
    member this.Plugins = this.plugins

    /// Every batch this check ran, graded run first. A check that ran
    /// no tests records none.
    member this.Runs = this.runs

    /// Every report this check produced, across ALL of its batches — DERIVED from
    /// `Runs`, so the flat view and the per-batch view cannot disagree.
    ///
    /// One project can legitimately appear TWICE, from two batches, with different
    /// counts: an impact-selected run of three of its tests, then a full run of all of
    /// them. That is what happened, and summing the totals counts test EXECUTIONS
    /// rather than distinct tests. Every consumer that matters reads the reports these
    /// entries point at, which is the question they were asking anyway.
    member this.Suites = this.runs |> List.collect (fun r -> r.Suites)

    /// How the impact-scoped reading `confirm` escalated away from compared
    /// with the verdict it then earned. ALWAYS a named case — a verdict that made no
    /// comparison says so (`NotRecorded` / `NoImpactScopedRun`) rather than staying silent.
    member this.Comparison = this.comparison

    /// The classification on its own, for the consumer that only wants to count.
    member this.Divergence = this.comparison.Divergence

    /// What the impact-scoped run concluded, when there was one.
    member this.ImpactScopedRun = this.comparison.ImpactScoped

    /// Conditional recall among exact failing tests observed by the full confirm run.
    member this.ConditionalFailureRecall = this.comparison.FailureRecall

    /// The failing ledger diagnostics behind a red exit code — including
    /// the ones no plugin owns (`fcs`). Empty on a green.
    member this.RedCauses = this.redCauses

    /// How many failing diagnostics there were before `RedCauses` was truncated.
    member this.RedCauseCount = this.redCauseCount

    /// The insights of every project that timed out — see `timedOut`.
    member this.TimedOut = this.timedOut
    /// The receipt of the re-check run for this tree — see `suspectRecheck`.
    member this.SuspectRecheck = this.suspectRecheck

    /// The change that selected this run's tests (truncated; see `TriggerCount`).
    member this.Trigger = this.trigger

    /// How many seeds there were before `Trigger` was truncated.
    member this.TriggerCount = this.triggerCount

    /// Configured hook steps that executed in this invocation.
    member this.Hooks = this.attribution.Hooks
    member this.TimingSpans = this.attribution.TimingSpans
    /// Derived — see `Attribution.incompleteReasons`. Empty iff the timing is complete.
    member this.TimingIncompleteReasons = Attribution.incompleteReasons this.attribution
    member this.ObservedElapsedMs = this.attribution.ObservedElapsedMs
    member this.InvocationId = this.attribution.InvocationId
    member this.Attribution = this.attribution

    /// The project model the verdict was graded against. Never unavailable
    /// on a `Green` — guaranteed by `create` and by `read`.
    member this.ProjectModel = this.projectModel

let private hasFailingPlugin (v: Verdict) : bool =
    v.Plugins |> List.exists (fun p -> PluginOutcome.isFailing p.Outcome)

let private isUnexplainedRed (v: Verdict) : bool =
    v.Outcome = Red && not (hasFailingPlugin v) && List.isEmpty v.RedCauses

/// The baseline a green names must agree with the scope beside it:
/// `NoTestSuite` is only true of a daemon with no test projects, whose scope is
/// `ScopeUnknown` — beside any other scope it claims tests ran in a repo that has none.
///
/// A green beside a baseline from an EARLIER run is the ordinary case and is what the
/// field exists to record. That includes a FULL-SUITE green: the daemon records the
/// baseline from the last full run that PASSED every project, and a full run with a red
/// project, or one that produced no accountable outcome (an empty test project matching
/// zero tests), legitimately keeps the earlier one. Refusing that pair here
/// would turn an honest verdict into an exception at the one place a verdict is minted.
let private baselineAgreesWithScope (v: Verdict) : Result<Verdict, string> =
    match v.Outcome, v.Scope with
    | Green(CheckVerdict.Baseline.NoTestSuite), ScopeUnknown -> Ok v
    | Green(CheckVerdict.Baseline.NoTestSuite), scope ->
        Error
            $"a GREEN verdict claims there is no test suite to baseline, yet records a test scope \
               (%s{TestScope.describe scope}) — a repo whose tests ran has a suite, and its green must name the \
               full-suite run it is relative to."
    | Green(CheckVerdict.Baseline.FullSuiteRun _), _
    | Red, _
    | Incomplete _, _
    | ModelUnavailable _, _ -> Ok v

/// The outcome and the project model are one fact split across two
/// fields, and these are the two ways of stating it wrong: a GREEN over a model nobody
/// observed as available — the incident, persisted — and a `model-unavailable` outcome
/// beside a model that WAS available, which would send a reader to wait for a discovery
/// that already finished.
let private outcomeAgreesWithProjectModel (v: Verdict) : Result<Verdict, string> =
    let available =
        IpcParsing.ProjectModelReading.available v.ProjectModel |> Option.isSome

    match v.Outcome with
    | Green _ when not available ->
        Error
            "a GREEN verdict records no available project model — nothing establishes that its checks and tests \
             ran against a settled graph of projects rather than an empty one, and an empty one verifies nothing."
    | ModelUnavailable _ when available ->
        Error
            "a MODEL-UNAVAILABLE verdict records an available project model — one of the two is wrong and a \
             reader cannot tell which."
    | Green _
    | ModelUnavailable _
    | Red
    | Incomplete _ -> Ok v

[<Literal>]
let private UnexplainedRedReason =
    "the recorded red names no failing plugin and no structural red cause — it cannot establish what failed"

/// The invariants. FOUR, and they are the same lie in four places: a record whose own
/// fields disagree, so that reading any ONE of them cold gives the wrong answer.
///
///   * a GREEN verdict may not contain a failing plugin;
///   * a RED verdict must name a failing plugin or a structural red cause;
///   * a CONFIRM verdict may not carry an `ImpactFiltered` scope;
///   * a check-vs-confirm classification may not disagree with the reading beside it.
///
/// Both construction sites — `create` (producing) and `read` (rehydrating from disk) —
/// go through this. A hand-edited or hostile contradiction is therefore refused on the
/// way IN; the one legacy shape with an honest conservative migration (an unexplained
/// red) is degraded to `Incomplete` before validation rather than preserved as red.
let private validate (v: Verdict) : Result<Verdict, string> =
    // `confirm` never accepts a filtered run: it DETECTS one and escalates
    // to the full suite (`CheckVerdict.confirmNeedsFullRun`), and `CheckVerdict.verdict`
    // has no branch that reaches `Clean` without a `FullSuite`. So `command: confirm`
    // beside `scope: {kind: "filtered"}` never records evidence confirm settled for — it
    // records the reading of the run confirm REJECTED, left behind because the forced full
    // run did not complete. A reader took that pair cold, reported that `confirm` was
    // impact-filtering, and only the prose log disproved it.
    let scopeAgreesWithCommand () =
        match v.Command, v.Scope with
        | Confirm, ImpactFiltered(ran, total) ->
            Error
                $"a CONFIRM verdict cannot carry an impact-filtered scope (%d{ran}/%d{total} projects) — \
                   `confirm` escalates a filtered run to the full suite and has no branch that accepts one, so \
                   this is not the evidence it settled for; it is the reading of the run it refused. A record \
                   that says one thing cold and another beside the log has not recorded a verdict."
        | _ -> Ok v

    let outcomeAgreesWithPlugins () =
        match v.Outcome with
        | Incomplete _
        | ModelUnavailable _ -> Ok v
        | Red when isUnexplainedRed v -> Error $"a RED verdict is unexplained — %s{UnexplainedRedReason}."
        | Red -> Ok v
        | Green _ ->
            match v.Plugins |> List.filter (fun p -> PluginOutcome.isFailing p.Outcome) with
            | [] -> Ok v
            | failing ->
                let named =
                    failing
                    |> List.map (fun p -> $"%s{p.Name} (%s{PluginOutcome.token p.Outcome})")
                    |> String.concat ", "

                Error
                    $"a GREEN verdict cannot contain failing plugins — %s{named}. A check that says green on one \
                       surface and fail on another has not checked anything; it has produced two answers."

    // The classification and the reading it classified are ONE fact split
    // across two fields, and the two pairs below are the ways of stating it wrong:
    // claiming a comparison with nothing to have compared, and recording a reading under a
    // classification that says there was none. Either would let an analysis counting
    // `agreed` count a `confirm` that compared nothing.
    let divergenceAgreesWithRecord () =
        match v.Command with
        // `check` never escalates (`CheckVerdict.confirmNeedsFullRun` is `false` in
        // `InnerLoop`), so it never HAS a second reading to compare against and may not
        // record one. Confirm-only, in the type rather than by convention.
        | Check when v.Divergence <> Divergence.NotRecorded || v.ImpactScopedRun.IsSome ->
            Error
                $"a CHECK verdict cannot carry a check-vs-confirm comparison (%s{Divergence.token v.Divergence}) — \
                   `check` never escalates, so it never ran a second time to compare against. Only `confirm` can \
                   make this claim."
        | Check -> Ok v
        | Confirm ->
            match v.ImpactScopedRun with
            | None when Divergence.claimsAComparison v.Divergence ->
                Error
                    $"a verdict classified '%s{Divergence.token v.Divergence}' records no impact-scoped run — it \
                       claims a comparison with nothing to have compared against."
            | Some _ when Divergence.assertsNothingToCompare v.Divergence ->
                Error
                    $"a verdict classified '%s{Divergence.token v.Divergence}' says there was nothing to compare, \
                       yet records an impact-scoped run. One of the two is wrong and a reader cannot tell which."
            | _ -> Ok v

    scopeAgreesWithCommand ()
    |> Result.bind (fun _ -> outcomeAgreesWithPlugins ())
    |> Result.bind (fun _ -> baselineAgreesWithScope v)
    |> Result.bind (fun _ -> outcomeAgreesWithProjectModel v)
    |> Result.bind (fun _ -> divergenceAgreesWithRecord ())

/// The scope a `command`'s verdict may RECORD, given what the run actually reported.
///
/// The PRODUCING half of `validate`'s confirm-vs-filtered rule, and it lives next to that
/// rule so the two cannot drift: `validate` says which pair is a lie, this says what to
/// write instead. A producer that skipped it would not write the lie — `create` throws —
/// but a crash is a worse answer for the caller than an honest record, so the rule and its
/// remedy are one edit apart.
///
/// Only `confirm`'s filtered scope is rewritten. `check` KEEPS its `ImpactFiltered`: an
/// impact-filtered green is the answer the inner loop wants, and a `check` that hid its own
/// scope would be the same lie pointed the other way.
/// The check-comparison record took the COUNTS out of this string. They were the one thing here a
/// machine wanted, they had to be re-derived by parsing prose, and they now live in
/// `checkComparison.impactScopedRun.scope` as a typed `ImpactFiltered` — the same filtered
/// reading, in the one place where being filtered is correct rather than a lie. Restating
/// them here would be a second copy of a number, drifting from a DIFFERENT read (this
/// scope is the FINAL read; the sub-record is the PRE-escalation one).
let scopeToRecord (command: Command) (scope: TestScope) : TestScope =
    match command, scope with
    | Confirm, ImpactFiltered _ ->
        ScopeUnreadable
            "confirm forced the full suite and that run did not complete — the only scope on record is an EARLIER \
             impact-filtered run, which is not this verdict's evidence. That run is recorded, with its counts, under \
             `checkComparison.impactScopedRun`"
    | _ -> scope

/// The ONLY constructor. Throws on the contradiction `validate` names, so a verdict
/// that says green while one of its own plugins says fail cannot be written to disk,
/// because it cannot be built.
///
/// `producedAt` and `producer` are stamped HERE, not passed: they are facts about the
/// process doing the constructing, and a caller that could supply them is a caller that
/// could lie about them.
let create
    (command: Command)
    (runReport: TestRunReport)
    (tree: TreeHash.Tree)
    // The declared, reasoned gaps in this run's scope. REQUIRED
    // (not a defaulted argument): a caller that could omit it is a caller that can
    // produce a verdict silent about its own gaps, which is the defect this
    // records. `Some []` is the positive claim "nothing was excluded"; `None` is
    // "I could not establish that", and the two must not be spelled the same way.
    (excluded: SolutionScope.Exclusion list option)
    (outcome: Outcome)
    (exitCode: int)
    (plugins: PluginVerdict list)
    // EVERY batch this check ran, graded run first — see `RunSuites`
    // and `runSuites`, which builds the list so no caller has to decide what belongs in
    // it. A `suites` parameter would let a caller hand in one batch's reports and call
    // it the check's evidence, which is the defect.
    (runs: RunSuites list)
    (comparison: CheckComparison)
    // EVERY failing ledger diagnostic the exit code was computed from,
    // untruncated — `create` does the truncating, so a caller cannot quietly report a
    // short list as the whole story. Required, not optional: a caller that could omit it
    // is a caller that can produce a red naming nothing, which is the defect.
    (redCauses: RedCause list)
    // The project model the outcome was computed against, from the SAME
    // reading. Required: a caller that could omit it could write a green nobody can tell
    // from the one an empty model produced.
    (projectModel: IpcParsing.ProjectModelReading)
    // How many tests each class of a suite's report held (`classTestsOf` over the repo
    // the reports live in). Required: the per-cause counts are made of it, and a caller
    // that could omit it would count every named class as holding no tests.
    (classTests: SuiteVerdict -> Map<string, int>)
    : Verdict =
    let candidate =
        { producedAt = DateTime.UtcNow
          command = command
          producer = Producer.current ()
          runId = runReport.RunId
          treeHash = tree.Hash
          treeHashAlgorithm = TreeHash.Algorithm
          treeFileCount = tree.FileCount
          treeDeclaredCount = tree.DeclaredCount
          treeAbsentDeclarationCount = tree.AbsentDeclarationCount
          scope = runReport.Scope
          excluded = excluded
          notSelected = runReport.NotSelected
          selectedBy = runReport.SelectedBy
          testsByCause = SelectionTests.ofGraded classTests runReport.SelectedBy runReport.RunId runs
          seedFanout = runReport.SeedFanout
          price = runReport.Price
          outcome = outcome
          exitCode = exitCode
          plugins = plugins
          runs = runs
          comparison = comparison
          redCauses = redCauses |> List.truncate MaxRedCauses
          redCauseCount = List.length redCauses
          trigger = runReport.Seeds
          triggerCount = runReport.SeedCount
          attribution = Attribution.none
          projectModel = projectModel
          timedOut = []
          suspectRecheck = None }

    match validate candidate with
    | Ok v -> v
    | Error reason -> invalidArg (nameof outcome) reason

/// The same verdict, carrying its attribution. Separate from `create`
/// because attribution is EVIDENCE ABOUT THE RUN, not an input to the outcome: it can
/// neither redden nor green a verdict, and `validate` has nothing to say about it.
let withAttribution (attribution: Attribution) (v: Verdict) : Verdict = { v with attribution = attribution }

/// The same verdict, carrying the insights of its timed-out projects. Separate from
/// `create` for the reason `withAttribution` is: evidence about the run, not an input
/// to the outcome.
let withTimedOut (insights: FsHotWatch.TestPrune.Insights.ProjectInsight list) (v: Verdict) : Verdict =
    { v with timedOut = insights }

/// This verdict, citing the re-check receipt filed for its tree. Read from the outcome
/// store, so it does not depend on the daemon that ran the re-check still being alive.
let withSuspectRecheck (receipt: FsHotWatch.SuspectRecheck.Receipt option) (v: Verdict) : Verdict =
    { v with suspectRecheck = receipt }

/// The insights of every project that timed out in any of `runs` (`Insights.summarize`
/// of the run directory, the same record `fshw insights --json --run <id>` prints).
/// A project timed out when its profile ended `timed-out`, or it left a timeout marker.
let timedOutInsights (repoRoot: string) (runs: RunSuites list) : FsHotWatch.TestPrune.Insights.ProjectInsight list =
    runs
    |> List.choose _.RunId
    |> List.distinct
    |> List.collect (fun id ->
        FsHotWatch.TestPrune.Insights.loadRun (Ctrf.runDir repoRoot id)
        |> List.filter (fun p -> p.Outcome = Some "timed-out")
        |> List.map (FsHotWatch.TestPrune.Insights.summarize Map.empty))

/// Absolute path to the verdict file.
let path (repoRoot: string) : string = FsHwPaths.verdictFile repoRoot

/// Repo-relative path to the verdict file — what the CLI PRINTS, so a reader does not
/// have to translate it before using it.
[<Literal>]
let RelativePath = ".fshw/verdict.json"

// ---------------------------------------------------------------------------
// Serialization
// ---------------------------------------------------------------------------

/// The declared gaps, on the wire, INSIDE `scope`.
///
/// Placed there rather than at the top level because it is part of what the scope
/// MEANS: `{"kind":"full"}` beside `"excluded":[]` is a complete answer, and the
/// same `kind` beside a non-empty `excluded` is "complete over everything except
/// these, for these written reasons". A consumer that reads `kind` and stops has
/// always read a claim whose limits sit in the same object.
///
/// ALWAYS EMITTED, on every kind. It is a fact about the CONFIG this run was
/// governed by, not about what the run managed to do, so it is as true of a
/// `none` scope as of a `full` one — and a field that appears only sometimes is a
/// field a consumer has to guess about.
/// `null` for `None` — "this verdict does not say" — and an array (possibly
/// empty) for `Some`. The two are different facts and must stay different bytes;
/// see the `excluded` field.
let private excludedJson (excluded: SolutionScope.Exclusion list option) : obj =
    match excluded with
    | None -> null
    | Some gaps ->
        gaps
        |> List.map (fun e ->
            {| project = e.Project
               reason = e.Reason |}
            :> obj)
        |> Array.ofList
        :> obj

/// Scope on the wire. UNIFORMLY TAGGED (`kind` always present) rather than
/// "sometimes a string, sometimes an object", so a consumer never has to
/// discriminate a JSON string from a JSON object before it can read a field.
let private scopeJson
    (excluded: SolutionScope.Exclusion list option)
    (notSelected: NotSelectedFile list option)
    (selectedBy: ProjectAttribution list option)
    (seedFanout: SeedFanoutReading option)
    (price: SelectionPrice.Reading option)
    (testsByCause: SelectionTests.CauseTests list option)
    (scope: TestScope)
    : obj =
    let gaps = excludedJson excluded

    // Which cause selected each project, on every kind beside `notSelected`. `null`
    // where the reading did not say.
    let attributed =
        selectedBy
        |> Option.map (List.map ProjectAttribution.wire >> Array.ofList)
        |> Option.toObj

    // The seeds that alone selected the most tests, beside `selectedBy`. `null` where the
    // reading did not say.
    let fanout = seedFanout |> Option.map SeedFanoutReading.wire |> Option.toObj

    // What the graded selection was priced at before it ran, beside `selectedBy`. `null`
    // where the reading did not say.
    let priced = price |> Option.map SelectionPrice.Reading.wire |> Option.toObj

    // How many tests each cause selected, beside `selectedBy`. `null` where the reading
    // did not say why projects ran, or the verdict names no graded run to count.
    let testsByCause =
        testsByCause
        |> Option.map (List.map SelectionTests.wire >> Array.ofList >> box)
        |> Option.toObj

    // On every kind, beside `excluded`: which changed files selected no tests is a fact
    // about the selection whatever ran. `null` where the reading did not say.
    let withheld =
        notSelected
        |> Option.map (List.map NotSelectedFile.wire >> Array.ofList)
        |> Option.toObj

    match scope with
    | FullSuite(n, cause) ->
        {| kind = "full"
           ranProjects = n
           totalProjects = n
           // `null` where the reading did not say why the run took every project.
           cause = cause |> Option.map FullSuiteCause.token |> Option.toObj
           notSelected = withheld
           selectedBy = attributed
           testsByCause = testsByCause
           seedFanout = fanout
           price = priced
           excluded = gaps |}
        :> obj
    | ImpactFiltered(ran, total) ->
        {| kind = "filtered"
           ranProjects = ran
           totalProjects = total
           notSelected = withheld
           selectedBy = attributed
           testsByCause = testsByCause
           seedFanout = fanout
           price = priced
           excluded = gaps |}
        :> obj
    | NoTestsRun reason ->
        // NO counts. `TestScope.NoTestsRun` carries none, and `ranProjects: 0,
        // totalProjects: 0` would state, of a repo with six test projects, that it has
        // none. `kind: "none"` already says the only thing that matters: nothing ran.
        {| kind = "none"
           reason =
            (match reason with
             | NoTestsReason.AlreadyVerified -> box "already-verified"
             | NoTestsReason.ChangesUncovered _ -> box "changes-uncovered"
             | NoTestsReason.NoRunYet -> box "no-run-yet"
             | NoTestsReason.TreeMoved -> box "tree-moved"
             | NoTestsReason.TreeUnreadable -> box "tree-unreadable"
             | NoTestsReason.EvidenceRevoked _ -> box "evidence-revoked"
             | NoTestsReason.CoversNothing -> box "covers-nothing"
             | NoTestsReason.UnknownReason token -> box token
             | NoTestsReason.Unstated -> null)
           detail =
            (match reason with
             | NoTestsReason.EvidenceRevoked detail -> box detail
             | _ -> null)
           uncoveredSymbols =
            (match reason with
             | NoTestsReason.ChangesUncovered(symbols, _, _) -> box (List.toArray symbols)
             | _ -> null)
           uncoveredSymbolCount =
            (match reason with
             | NoTestsReason.ChangesUncovered(_, total, _) -> box total
             | _ -> null)
           // The write-off, on the record.
           unrunnableSymbolCount =
            (match reason with
             | NoTestsReason.ChangesUncovered(_, _, unrunnable) when unrunnable.SymbolCount > 0 ->
                 box unrunnable.SymbolCount
             | _ -> null)
           unrunnableProjects =
            (match reason with
             | NoTestsReason.ChangesUncovered(_, _, unrunnable) when unrunnable.SymbolCount > 0 ->
                 box (List.toArray unrunnable.Projects)
             | _ -> null)
           notSelected = withheld
           selectedBy = attributed
           testsByCause = testsByCause
           seedFanout = fanout
           price = priced
           excluded = gaps |}
        :> obj
    | ScopeUnknown ->
        {| kind = "unknown"
           notSelected = withheld
           selectedBy = attributed
           testsByCause = testsByCause
           seedFanout = fanout
           price = priced
           excluded = gaps |}
        :> obj
    // A DISTINCT kind, not folded into "unknown": "the daemon reported no scope" is an
    // ordinary tests-less repo, while "the scope read faulted" is a check that could not
    // see what it was judging, and a consumer must be able to tell them apart.
    | ScopeUnreadable reason ->
        {| kind = "unreadable"
           reason = reason
           notSelected = withheld
           selectedBy = attributed
           testsByCause = testsByCause
           seedFanout = fanout
           price = priced
           excluded = gaps |}
        :> obj

/// The full-suite baseline, on the wire. Tagged with `kind` like every other sum in this file.
let private baselineJson (baseline: CheckVerdict.Baseline) : obj =
    match baseline with
    | CheckVerdict.Baseline.FullSuiteRun r ->
        {| kind = "full-suite-run"
           runId = r.RunId.ToString("N")
           earnedAt = r.EarnedAt.ToString("o")
           projects = r.Projects |}
        :> obj
    | CheckVerdict.Baseline.NoTestSuite -> {| kind = "no-test-suite" |} :> obj

let private outcomeJson (outcome: Outcome) : obj =
    match outcome with
    | Green baseline ->
        {| kind = "green"
           baseline = baselineJson baseline |}
        :> obj
    | Red -> {| kind = "red" |} :> obj
    | Incomplete reason ->
        {| kind = "incomplete"
           reason = reason |}
        :> obj
    | ModelUnavailable reason ->
        {| kind = "model-unavailable"
           reason = reason |}
        :> obj

/// The project-model reading, on the wire. An observation is written in the daemon's own versioned
/// `fshw-project-model-v1` payload, byte-for-byte what the daemon served — no second
/// encoding of the same fact. A reading with no observation says so with its own
/// `status` and reason, and carries no `schema`: it is not a daemon payload, and a
/// consumer that validates the schema must not mistake it for one.
let private projectModelJson (reading: IpcParsing.ProjectModelReading) : obj =
    match reading with
    | IpcParsing.ProjectModelReading.Observed observation -> ProjectModelWire.payload observation
    | IpcParsing.ProjectModelReading.NotReported reason ->
        {| status = "not-reported"
           reason = reason |}
        :> obj

/// The check-comparison divergence, on the wire. Tagged with `kind` like every other sum in this file, so a
/// consumer reads ONE field and never has to parse prose to learn what happened. `reason`
/// appears only where there is one.
let private divergenceJson (d: Divergence) : obj =
    match d with
    | Divergence.Incomparable reason ->
        {| kind = Divergence.token d
           reason = reason |}
        :> obj
    | Divergence.Agreed
    | Divergence.CheckMissedFailures
    | Divergence.CheckOnlyFailures
    | Divergence.NoImpactScopedRun
    | Divergence.NotRecorded -> {| kind = Divergence.token d |} :> obj

/// The sub-record, nested under `checkComparison` beside its classification. Not spliced
/// into the top level: `scope` and `outcome` up there describe the verdict that was
/// EARNED, and two same-named fields one nesting apart is how a reader lifts the wrong one.
let private checkComparisonJson (excluded: SolutionScope.Exclusion list option) (c: CheckComparison) : obj =
    {| divergence = divergenceJson c.Divergence
       conditionalFailureRecall =
        (match c.FailureRecall with
         | Some(FailureRecallMeasured(reached, total, threshold, acceptable)) ->
             box
                 {| measured = true
                    reached = reached
                    total = total
                    threshold = threshold
                    acceptable = box acceptable
                    reason = null |}
         | Some(FailureRecallNotMeasurable reason) ->
             box
                 {| measured = false
                    reached = 0
                    total = 0
                    threshold = 1.0
                    acceptable = null
                    reason = box reason |}
         | None -> null)
       impactScopedRun =
        (match c.ImpactScoped with
         | Some r ->
             let missed =
                 match r.Missed with
                 | MissedFailures.NotEnumerable -> null
                 | MissedFailures.Enumerated failures ->
                     failures
                     |> List.map (fun failure ->
                         {| project = failure.Project
                            ``class`` = failure.Class
                            cause =
                             (match failure.Cause with
                              | ProjectNotSelected -> "project-not-selected"
                              | ClassNotInFilter -> "class-not-in-filter"
                              | UnknownMissCause token -> token) |})
                     |> box

             box
                 // The pre-escalation reading's scope. It records no not-selected files:
                 // those are on the verdict's own scope, from the reading it was graded on.
                 {| scope = scopeJson excluded None None None None None r.Scope
                    outcome = outcomeJson r.Outcome
                    failingSuites = r.FailingSuites
                    basis = SampleBasis.token r.Basis
                    missed = missed |}
         | None -> null) |}
    :> obj

let private jsonOptions = JsonSerializerOptions(WriteIndented = true)

/// One suite entry on the wire. ONE renderer, used by both `runs[].suites` and the
/// flattened `suites`, so the two spellings of the same report cannot differ.
///
/// `reusedFrom` is written only for a reused suite, so a verdict with none reads
/// exactly as it did before evidence could be reused. `starvedRerun` likewise: only for a
/// suite re-run alone under CPU starvation; and `timeoutRerun` only for one whose timed-out
/// tests were run again.
let private suiteJson (s: SuiteVerdict) : obj =
    let entry = Collections.Generic.Dictionary<string, obj>()
    entry["project"] <- box s.Project
    entry["ctrf"] <- box s.Ctrf
    entry["total"] <- box s.Total
    entry["passed"] <- box s.Passed
    entry["failed"] <- box s.Failed
    entry["skipped"] <- box s.Skipped

    match s.ReusedFrom with
    | Some r ->
        entry["reusedFrom"] <-
            box
                {| worktree = r.Worktree
                   runId = r.RunId
                   earnedAt = r.EarnedAt
                   key = r.Key |}
    | None -> ()

    match s.Rerun with
    | Some(Rerun.OfTests record) ->
        entry["timeoutRerun"] <- box (FsHotWatch.TestPrune.TimeoutRerun.Record.toJson record)
    | Some(Rerun.OfProject r) ->
        entry["starvedRerun"] <-
            box
                {| passedAlone = r.PassedAlone
                   summary = r.Summary
                   firstAttempt = r.FirstAttempt
                   load = r.Load |}
    | None -> ()

    entry :> obj

/// One `timedOut` entry: `Insights.insightJson`, plus `see`, the command that reports the
/// whole run.
let private timedOutJson (i: FsHotWatch.TestPrune.Insights.ProjectInsight) : System.Text.Json.Nodes.JsonObject =
    let o = FsHotWatch.TestPrune.Insights.insightJson i
    o["see"] <- System.Text.Json.Nodes.JsonValue.Create $"fshw insights --run %s{i.RunId}"
    o

/// Render the verdict as JSON. Pure, so the contract is testable without a disk.
let serialize (v: Verdict) : string =
    let payload =
        {| schema = Schema
           producedAt = v.ProducedAt.ToString("O")
           command = Command.token v.Command
           producer =
            {| version = v.Producer.Version
               contentHash = v.Producer.ContentHash |}
           runId =
            (match v.RunId with
             | Some id -> box (id.ToString("N"))
             | None -> null)
           treeHash = v.TreeHash
           treeHashAlgorithm = v.TreeHashAlgorithm
           treeFileCount = v.TreeFileCount
           treeDeclaredCount = v.TreeDeclaredCount
           treeAbsentDeclarationCount = v.TreeAbsentDeclarationCount
           scope = scopeJson v.Excluded v.NotSelected v.SelectedBy v.SeedFanout v.Price v.TestsByCause v.Scope
           outcome = outcomeJson v.Outcome
           projectModel = projectModelJson v.ProjectModel
           checkComparison = checkComparisonJson v.Excluded v.Comparison
           exitCode = v.ExitCode
           plugins =
            [ for p in v.Plugins ->
                  {| name = p.Name
                     outcome = PluginOutcome.token p.Outcome
                     elapsedMs =
                      (match p.ElapsedMs with
                       | Some ms -> box ms
                       | None -> null)
                     summary =
                      (match p.Summary with
                       | Some s -> box s
                       | None -> null) |} ]
           // EVERY batch this check ran, with the reports each wrote.
           // A reader answering "did my tests run in this check" reads THIS, or the
           // flattened `suites` below it — never `runId`, which names one batch of
           // several.
           runs =
            [ for r in v.Runs ->
                  {| runId =
                      (match r.RunId with
                       | Some id -> box (id.ToString("N"))
                       | None -> null)
                     suites = [ for s in r.Suites -> suiteJson s ] |} ]
           // The flattening of `runs`, kept because it is what every existing consumer
           // reads and because "which reports does this check point at" is a question in
           // its own right. Derived, never assembled separately: the two cannot drift.
           suites = [ for s in v.Suites -> suiteJson s ]
           // Every timeout red's insight: its long pole and share of the wall, its headroom,
           // whether the run was contended, and the command that says more. Always present:
           // an empty array says nothing timed out.
           timedOut = [ for i in v.TimedOut -> timedOutJson i ]
           suspectRecheck =
            v.SuspectRecheck
            |> Option.map FsHotWatch.SuspectRecheck.Receipt.toJson
            |> Option.toObj
           // What reddened this verdict, when the answer is not in
           // `plugins[]`. Always present — an empty array on a green is a statement, and
           // a reader that has to distinguish "no causes" from "this build did not
           // record any" is back where it started.
           reddenedBy =
            [ for c in v.RedCauses ->
                  {| source = c.Source
                     file = c.File
                     severity = c.Severity
                     message = RedCauseMessage.value c.Message
                     // Whether this cause is a claim about the tree on
                     // disk at all. Recorded per cause, not summarised, because the
                     // interesting file is the MIXED one — some real, some not — and a
                     // single flag would force the reader back to guessing which.
                     kind = RedCauseKind.tag c.Kind |} ]
           reddenedByCount = v.RedCauseCount
           trigger = v.Trigger |> List.toArray
           triggerCount = v.TriggerCount
           // Work outside the plugin run records, on one timeline.
           hooks =
            [ for h in v.Hooks ->
                  {| scope = h.Scope
                     stepIndex = h.StepIndex
                     stepCount = h.StepCount
                     command = h.Command
                     elapsedMs = h.ElapsedMs
                     outcome = h.Outcome |} ]
           timingSpans =
            [ for span in v.TimingSpans ->
                  {| scope = span.Scope
                     startOffsetMs = span.StartOffsetMs
                     elapsedMs = span.ElapsedMs
                     detail =
                      (match span.Detail with
                       | Some d -> box d
                       | None -> null) |} ]
           timingIncompleteReasons = v.TimingIncompleteReasons |> List.toArray
           observedElapsedMs =
            (match v.ObservedElapsedMs with
             | Some ms -> box ms
             | None -> null)
           invocationId =
            (match v.InvocationId with
             | Some id -> box id
             | None -> null) |}

    JsonSerializer.Serialize(payload, jsonOptions)

/// `tryOpen`, retried while it throws an `IOException` (the lock is held elsewhere) and
/// `now` is before `deadline`, pausing with `pause` between tries; past the deadline the
/// `IOException` propagates. The retry runs after the handler has returned, never from
/// inside it: a handler that retried by recursing kept every caught throw's frames on the
/// stack, and a signal's finalizer waiting out another writer overflowed its thread's
/// stack (FSHW-68).
let internal retryWhileLocked
    (now: unit -> DateTime)
    (deadline: DateTime)
    (pause: unit -> unit)
    (tryOpen: unit -> 'T)
    : 'T =
    let rec attempt () =
        let opened =
            try
                Some(tryOpen ())
            with :? IOException when now () < deadline ->
                None

        match opened with
        | Some handle -> handle
        | None ->
            pause ()
            attempt ()

    attempt ()

/// Every write to the verdict file — the publisher's, the wrapper's
/// augmentation, a terminal fallback — happens under this lock, so two CLI
/// invocations in the same repo cannot interleave a read-then-write on it. The
/// ownership checks below are only meaningful because the check and the write
/// share the lock.
let private withWriteLock (repoRoot: string) (action: unit -> 'T) : 'T =
    let lockPath = Path.Combine(FsHwPaths.root repoRoot, "verdict.write.lock")
    Directory.CreateDirectory(Path.GetDirectoryName lockPath) |> ignore

    // 5 s of awake time (AUTOMATION-1488): a sleep while another invocation holds the
    // lock does not spend it.
    let deadline = HostClock.awakeUtc () + TimeSpan.FromSeconds 5.0

    use _lock =
        retryWhileLocked HostClock.awakeUtc deadline (fun () -> Threading.Thread.Sleep 10) (fun () ->
            new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))

    action ()

/// Write the verdict ATOMICALLY (temp file + rename). A partial read must be
/// impossible: a consumer polling this file races the daemon by construction, and
/// a half-written verdict that happened to parse would be the worst possible
/// artifact.
let write (repoRoot: string) (v: Verdict) : unit =
    let content = serialize v + "\n"
    withWriteLock repoRoot (fun () -> FsHwPaths.atomicWriteAllText (path repoRoot) content)

// ---------------------------------------------------------------------------
// Attaching evidence to a verdict ANOTHER process wrote.
//
// The CLI wrapper measures its run-level hooks and the observed wall time, but the
// verdict was published from inside the action — through the daemon or the in-process
// run — before the wrapper's `afterRun` even fired. Attaching that evidence afterwards
// is a compare-and-swap on the invocation id: only the verdict THIS invocation
// produced may be touched, and a newer invocation's verdict is left exactly as it is.
// Patching the JSON in place, rather than reading and re-serializing through `read`,
// keeps every byte the publisher wrote that this step has no business rewriting.
// ---------------------------------------------------------------------------

/// The invocation id a verdict file claims, if it parses as an object at all.
/// `Error` is "unreadable" — which is NOT evidence that another invocation owns it.
let private tryReadOwner (verdictPath: string) : Result<JsonObject * string option, unit> =
    try
        match JsonNode.Parse(File.ReadAllText verdictPath) with
        | :? JsonObject as root ->
            let owner =
                match root["invocationId"] with
                | null -> None
                | token when token.GetValueKind() = JsonValueKind.String -> Some(token.GetValue<string>())
                | _ -> None

            Ok(root, owner)
        | _ -> Error()
    with _ ->
        Error()

let private hookJson (h: HookVerdict) : JsonNode =
    let node = JsonObject()
    node["scope"] <- JsonValue.Create h.Scope
    node["stepIndex"] <- JsonValue.Create h.StepIndex
    node["stepCount"] <- JsonValue.Create h.StepCount
    node["command"] <- JsonValue.Create h.Command
    node["elapsedMs"] <- JsonValue.Create h.ElapsedMs
    node["outcome"] <- JsonValue.Create h.Outcome
    node

let private spanJson (span: TimingSpan) : JsonNode =
    let node = JsonObject()
    node["scope"] <- JsonValue.Create span.Scope
    node["startOffsetMs"] <- JsonValue.Create span.StartOffsetMs
    node["elapsedMs"] <- JsonValue.Create span.ElapsedMs

    node["detail"] <-
        (span.Detail
         |> Option.map (fun d -> JsonValue.Create d :> JsonNode)
         |> Option.toObj)

    node

let private arrayAt (root: JsonObject) (name: string) : JsonArray =
    match root[name] with
    | :? JsonArray as existing -> existing
    | _ ->
        let created = JsonArray()
        root[name] <- created
        created

let private addReason (root: JsonObject) (reason: string) : unit =
    let reasons = arrayAt root "timingIncompleteReasons"

    let alreadyRecorded =
        reasons
        |> Seq.exists (fun item ->
            not (isNull item)
            && item.GetValueKind() = JsonValueKind.String
            && item.GetValue<string>() = reason)

    if not alreadyRecorded then
        reasons.Add(JsonValue.Create reason :> JsonNode)

/// The timing evidence a verdict node currently holds — observed wall time and the
/// in-range spans — read the way `parseAttribution` reads it, so a derived reason
/// computed here equals the one a later `read` derives.
let private timingOfNode (root: JsonObject) : int64 option * TimingSpan list =
    let int64Of (node: JsonNode) =
        match node with
        | null -> None
        | n when n.GetValueKind() = JsonValueKind.Number ->
            (try
                Some(n.GetValue<int64>())
             with _ ->
                 None)
        | _ -> None

    let stringOf (node: JsonNode) =
        match node with
        | null -> None
        | n when n.GetValueKind() = JsonValueKind.String -> Some(n.GetValue<string>())
        | _ -> None

    let observed = int64Of root["observedElapsedMs"]

    let spans =
        match root["timingSpans"] with
        | :? JsonArray as spans ->
            [ for item in spans do
                  match item with
                  | :? JsonObject as span ->
                      match stringOf span["scope"], int64Of span["startOffsetMs"], int64Of span["elapsedMs"] with
                      | Some scope, Some startOffsetMs, Some elapsedMs when
                          observed
                          |> Option.exists (fun observed -> TimingSpan.isWithin observed startOffsetMs elapsedMs)
                          ->
                          yield
                              { Scope = scope
                                StartOffsetMs = startOffsetMs
                                ElapsedMs = elapsedMs
                                Detail = stringOf span["detail"] }
                      | _ -> ()
                  | _ -> () ]
        | _ -> []

    observed, spans

let private derivedReasonsOfNode (root: JsonObject) : string list =
    let observed, spans = timingOfNode root
    Attribution.derivedReasons observed spans

/// Apply `mutate` to a verdict node and keep its stored `timingIncompleteReasons`
/// equal to what `read` would derive afterwards: the reasons the OLD spans and wall
/// time derived are removed first, the NEW ones appended after. Without this an
/// augmentation that adds spans or raises the observed wall time would leave the
/// file asserting a completeness the evidence no longer supports.
let private withDerivedReasonsRefreshed (root: JsonObject) (mutate: unit -> unit) : unit =
    let stale = derivedReasonsOfNode root |> Set.ofList

    match root["timingIncompleteReasons"] with
    | :? JsonArray as reasons when not stale.IsEmpty ->
        let kept =
            reasons
            |> Seq.filter (fun item ->
                isNull item
                || item.GetValueKind() <> JsonValueKind.String
                || not (stale.Contains(item.GetValue<string>())))
            |> Seq.toList

        reasons.Clear()

        for item in kept do
            // A node can only belong to one parent: detach before re-adding.
            reasons.Add(item.DeepClone())
    | _ -> ()

    mutate ()
    derivedReasonsOfNode root |> List.iter (addReason root)

/// Append hook steps, interval evidence, incompleteness reasons and the observed wall
/// time to the verdict owned by `invocationId`. `false` — and NOTHING written — when
/// the file is missing, unreadable, unowned, or owned by a different invocation.
let tryAugment
    (repoRoot: string)
    (invocationId: string)
    (hooks: HookVerdict list)
    (spans: TimingSpan list)
    (incompleteReasons: string list)
    (observedElapsedMs: int64 option)
    : bool =
    withWriteLock repoRoot (fun () ->
        let verdictPath = path repoRoot

        if not (File.Exists verdictPath) then
            false
        else
            match tryReadOwner verdictPath with
            | Ok(root, Some owner) when owner = invocationId ->
                withDerivedReasonsRefreshed root (fun () ->
                    let hookArray = arrayAt root "hooks"
                    hooks |> List.iter (hookJson >> hookArray.Add)
                    let spanArray = arrayAt root "timingSpans"
                    spans |> List.iter (spanJson >> spanArray.Add)
                    incompleteReasons |> List.iter (addReason root)

                    match observedElapsedMs with
                    | Some observed -> root["observedElapsedMs"] <- JsonValue.Create observed
                    | None -> ())

                FsHwPaths.atomicWriteAllText verdictPath (root.ToJsonString(jsonOptions) + "\n")
                true
            | _ -> false)

/// A verdict that says only "this invocation did not finish, and here is why".
let private terminalVerdict
    (repoRoot: string)
    (excludePatterns: string list)
    (command: Command)
    (reason: string)
    (exitCode: int)
    : Verdict =
    create
        command
        (TestRunReport.ofScopeOnly (ScopeUnreadable reason))
        (TreeHash.compute repoRoot excludePatterns)
        (SolutionScope.readExclusions repoRoot)
        (Incomplete reason)
        exitCode
        []
        []
        CheckComparison.notRecorded
        []
        (IpcParsing.ProjectModelReading.NotReported "the invocation ended before the project model could be read")
        // It records no runs, so there are no reports to count.
        (fun _ -> Map.empty)

/// The exit code of a verdict that records an invocation which did not finish.
let incompleteExitCode =
    CheckVerdict.exitCode (CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed)

/// The run ended before the daemon was contacted — its top-level `beforeRun` refused it,
/// or a signal stopped it there — with `exitCode` as the run's own exit. Nothing else
/// will publish, so this is the ONLY record of the invocation, and the hooks that ran
/// are timed and named like any other.
let writeTerminal
    (repoRoot: string)
    (excludePatterns: string list)
    (command: Command)
    (invocation: Invocation)
    (hooks: HookVerdict list)
    (spans: TimingSpan list)
    (reason: string)
    (exitCode: int)
    : unit =
    terminalVerdict repoRoot excludePatterns command reason exitCode
    |> withAttribution
        { Hooks = hooks
          TimingSpans = spans
          RefusedEvidence = reason :: Invocation.timingReasons invocation
          ObservedElapsedMs = Some(Invocation.elapsedMs invocation)
          InvocationId = Some invocation.Id }
    |> write repoRoot

/// The top-level `beforeRun` hook refused the run before the daemon was contacted.
let writeHookFailure
    (repoRoot: string)
    (excludePatterns: string list)
    (command: Command)
    (invocation: Invocation)
    (hooks: HookVerdict list)
    (spans: TimingSpan list)
    (reason: string)
    : unit =
    writeTerminal repoRoot excludePatterns command invocation hooks spans reason incompleteExitCode

/// Was the verdict node published before `instantUtc`? Read the way `read` reads
/// `producedAt`, where a value that does not parse is `DateTime.MinValue`: an age that
/// cannot be read cannot show the file is newer.
let private publishedBefore (instantUtc: DateTime) (root: JsonObject) : bool =
    let producedAt =
        match root["producedAt"] with
        | null -> None
        | token when token.GetValueKind() = JsonValueKind.String ->
            match
                DateTime.TryParse(
                    token.GetValue<string>(),
                    Globalization.CultureInfo.InvariantCulture,
                    Globalization.DateTimeStyles.AdjustToUniversal
                )
            with
            | true, dt -> Some dt
            | _ -> None
        | _ -> None

    (producedAt |> Option.defaultValue DateTime.MinValue) < instantUtc

/// The invocation ended abnormally — an exception out of the transport, a signal, or
/// an action that returned without ever publishing. Leave behind an invocation-owned
/// `incomplete` so a prior green cannot survive as the answer, WITHOUT ever
/// overwriting a newer invocation's verdict:
///
/// - no file, an unowned (older-binary) file, or an unreadable one → the terminal
///   fallback is written; unreadable content cannot establish anyone's ownership,
///   and a corrupt file must not suppress fail-closed evidence;
/// - owned by THIS invocation → downgraded in place to `incomplete` when
///   `downgradeSameOwner` (an exception or signal AFTER publishing), keeping its
///   plugin, hook, interval and wall-time evidence; left alone otherwise (the action
///   published and returned normally — nothing abnormal happened);
/// - owned by a DIFFERENT invocation and published AFTER this one began → untouched,
///   `false`: a newer or concurrent check's answer beats this one's absence;
/// - owned by a DIFFERENT invocation and published BEFORE this one began → superseded
///   by the terminal fallback. The tree did not have to move, so a reader judging the
///   file by its tree hash would otherwise take an older green as the answer of a check
///   that never finished (AUTOMATION-1416). Left alone only when this invocation
///   ANSWERED by keeping it (`Invocation.KeptPriorVerdict`) and nothing abnormal
///   followed (`downgradeSameOwner` false). A `producedAt` that does not parse cannot
///   establish that the file is newer, so it is superseded too.
///
/// `exitCode` is the run's own exit: `incompleteExitCode`, or 128 + N for a run that
/// signal N ended, so a reader can tell an interrupt from a failure.
let tryPublishTerminal
    (repoRoot: string)
    (excludePatterns: string list)
    (command: Command)
    (invocation: Invocation)
    (reason: string)
    (downgradeSameOwner: bool)
    (exitCode: int)
    : bool =
    let observed = Invocation.elapsedMs invocation

    let fallback () =
        terminalVerdict repoRoot excludePatterns command reason exitCode
        |> withAttribution
            { Attribution.none with
                RefusedEvidence = reason :: Invocation.timingReasons invocation
                ObservedElapsedMs = Some observed
                InvocationId = Some invocation.Id }
        |> serialize
        |> fun s -> s + "\n"

    withWriteLock repoRoot (fun () ->
        let verdictPath = path repoRoot

        if not (File.Exists verdictPath) then
            FsHwPaths.atomicWriteAllText verdictPath (fallback ())
            true
        else
            match tryReadOwner verdictPath with
            | Ok(_, None)
            | Error() ->
                FsHwPaths.atomicWriteAllText verdictPath (fallback ())
                true
            | Ok(root, Some owner) when owner = invocation.Id && downgradeSameOwner ->
                withDerivedReasonsRefreshed root (fun () ->
                    let outcome = JsonObject()
                    outcome["kind"] <- JsonValue.Create "incomplete"
                    outcome["reason"] <- JsonValue.Create reason
                    root["outcome"] <- outcome

                    root["exitCode"] <- JsonValue.Create exitCode

                    addReason root reason
                    Invocation.timingReasons invocation |> List.iter (addReason root)
                    root["observedElapsedMs"] <- JsonValue.Create observed)

                FsHwPaths.atomicWriteAllText verdictPath (root.ToJsonString(jsonOptions) + "\n")
                true
            | Ok(root, Some owner) when
                owner <> invocation.Id
                && not (invocation.KeptPriorVerdict && not downgradeSameOwner)
                && publishedBefore invocation.OriginUtc root
                ->
                FsHwPaths.atomicWriteAllText verdictPath (fallback ())
                true
            | Ok _ -> false)

// ---------------------------------------------------------------------------
// Reading it back — the CLI reads the same file it writes. No second truth.
// ---------------------------------------------------------------------------

/// Additive fields: absent in older verdicts, which read back as
/// "no interval evidence" — `Attribution.none` — rather than as unreadable. Malformed
/// or out-of-range evidence is DROPPED and NAMED: a span the invocation could not have
/// contained is not evidence, and losing it silently would be a laundered percentage.
let private parseAttribution (root: JsonElement) : Attribution =
    let observedElapsedMs = tryInt64 root "observedElapsedMs"

    let hooks =
        match tryProp root "hooks" with
        | Some el when el.ValueKind = JsonValueKind.Array ->
            el.EnumerateArray()
            |> Seq.choose (fun h ->
                match
                    tryString h "scope",
                    tryInt h "stepIndex",
                    tryInt h "stepCount",
                    tryString h "command",
                    tryInt64 h "elapsedMs",
                    tryString h "outcome"
                with
                | Some scope, Some stepIndex, Some stepCount, Some command, Some elapsed, Some outcome ->
                    Some
                        { Scope = scope
                          StepIndex = stepIndex
                          StepCount = stepCount
                          Command = command
                          ElapsedMs = elapsed
                          Outcome = outcome }
                | _ -> None)
            |> Seq.toList
        | _ -> []

    let spans, spanReasons =
        match tryProp root "timingSpans" with
        | None -> [], []
        | Some el when el.ValueKind = JsonValueKind.Array ->
            let parsed = ResizeArray<TimingSpan>()
            let mutable malformed = 0

            for span in el.EnumerateArray() do
                match tryString span "scope", tryInt64 span "startOffsetMs", tryInt64 span "elapsedMs" with
                | Some scope, Some startOffsetMs, Some elapsedMs when
                    observedElapsedMs
                    |> Option.exists (fun observed -> TimingSpan.isWithin observed startOffsetMs elapsedMs)
                    ->
                    parsed.Add
                        { Scope = scope
                          StartOffsetMs = startOffsetMs
                          ElapsedMs = elapsedMs
                          Detail = tryString span "detail" }
                | _ -> malformed <- malformed + 1

            List.ofSeq parsed,
            (if malformed = 0 then
                 []
             else
                 [ $"%d{malformed} malformed or out-of-range timing span(s) were rejected" ])
        | Some _ -> [], [ "timingSpans is malformed: expected an array" ]

    let recordedReasons =
        match tryProp root "timingIncompleteReasons" with
        | None -> []
        | Some el when el.ValueKind = JsonValueKind.Array ->
            let reasons = ResizeArray<string>()
            let mutable malformed = 0

            for reason in el.EnumerateArray() do
                if reason.ValueKind = JsonValueKind.String then
                    reasons.Add(reason.GetString())
                else
                    malformed <- malformed + 1

            if malformed > 0 then
                reasons.Add($"%d{malformed} malformed timing incomplete reason(s) were rejected")

            List.ofSeq reasons
        | Some _ -> [ "timingIncompleteReasons is malformed: expected an array" ]

    // The file carries the derived reasons too (a consumer reading the JSON must see
    // them), and they are re-derived from the very spans just parsed — so strip the
    // stored copies, or a round trip would state each gap twice.
    let derived = Attribution.derivedReasons observedElapsedMs spans |> Set.ofList

    { Hooks = hooks
      TimingSpans = spans
      RefusedEvidence =
        spanReasons
        @ (recordedReasons |> List.filter (fun r -> not (derived.Contains r)))
      ObservedElapsedMs = observedElapsedMs
      InvocationId = tryString root "invocationId" }

let private parseScope (el: JsonElement) : TestScope =
    // The reason a `none` scope carries — read only for `none`.
    let noTestsRan () =
        let symbols =
            match tryProp el "uncoveredSymbols" with
            | Some value when value.ValueKind = JsonValueKind.Array ->
                value.EnumerateArray()
                |> Seq.choose (fun item ->
                    if item.ValueKind = JsonValueKind.String then
                        Some(item.GetString())
                    else
                        None)
                |> Seq.toList
            | _ -> []

        let total =
            tryProp el "uncoveredSymbolCount"
            |> Option.bind (fun value ->
                if value.ValueKind = JsonValueKind.Number then
                    match value.TryGetInt32() with
                    | true, count -> Some count
                    | _ -> None
                else
                    None)
            |> Option.defaultValue (List.length symbols)

        let token =
            tryProp el "reason"
            |> Option.bind (fun value ->
                if value.ValueKind = JsonValueKind.String then
                    Some(value.GetString())
                else
                    None)

        let unrunnable: UnrunnableCoverage =
            { SymbolCount = tryInt el "unrunnableSymbolCount" |> Option.defaultValue 0
              Projects =
                match tryProp el "unrunnableProjects" with
                | Some value when value.ValueKind = JsonValueKind.Array ->
                    value.EnumerateArray()
                    |> Seq.choose (fun item ->
                        if item.ValueKind = JsonValueKind.String then
                            Some(item.GetString())
                        else
                            None)
                    |> Seq.toList
                | _ -> [] }

        NoTestsReason.ofToken token (tryString el "detail") symbols total unrunnable

    // A kind from another version, a label its counts contradict, outright garbage. The
    // file said something about its scope and this build cannot read it:
    // `ScopeUnreadable`, round-tripping the reason when there is one. Distinct from
    // `ScopeUnknown` even though both fail closed — see the `ScopeUnreadable` docs.
    let unrecognized () =
        ScopeUnreadable(
            tryString el "reason"
            |> Option.defaultValue "the recorded scope is not a shape this build recognizes"
        )

    match tryString el "kind" with
    | Some "unknown" -> ScopeUnknown
    | Some kind ->
        TestScope.tryOfCounts kind (tryInt el "ranProjects") (tryInt el "totalProjects") (tryProp el "cause") noTestsRan
        |> Option.defaultWith unrecognized
    | None -> unrecognized ()

/// The solution-scope exclusions, read back from inside `scope`.
///
/// An ABSENT or `null` field is `None` — the verdict does not answer the
/// question — and only an ARRAY becomes `Some`. An entry with no `project` is
/// dropped (there is nothing to name), and one with no `reason` round-trips with
/// an empty reason rather than vanishing: a declaration that lost its reason is
/// still a declaration, and dropping it here would silently improve the record.
let private parseExcluded (scopeEl: JsonElement) : SolutionScope.Exclusion list option =
    match tryProp scopeEl "excluded" with
    | Some arr when arr.ValueKind = JsonValueKind.Array ->
        arr.EnumerateArray()
        |> Seq.choose (fun el ->
            match tryString el "project" with
            | Some project ->
                Some
                    { SolutionScope.Project = project
                      SolutionScope.Reason = tryString el "reason" |> Option.defaultValue "" }
            | None -> None)
        |> List.ofSeq
        |> Some
    | _ -> None

/// The full-suite baseline, read back. A green whose baseline is missing or unreadable is NOT a
/// green — it is the verdict shape retired here, and `None` makes the file
/// `Unreadable`, which every consumer treats as "earn it again".
let private parseBaseline (el: JsonElement) : CheckVerdict.Baseline option =
    match tryString el "kind" with
    | Some "no-test-suite" -> Some CheckVerdict.Baseline.NoTestSuite
    | Some "full-suite-run" ->
        let runId =
            tryString el "runId"
            |> Option.bind (fun s ->
                match Guid.TryParse s with
                | true, g -> Some g
                | _ -> None)

        let earnedAt =
            tryString el "earnedAt"
            |> Option.bind (fun s ->
                match DateTime.TryParse(s, null, Globalization.DateTimeStyles.RoundtripKind) with
                | true, d -> Some d
                | _ -> None)

        match runId, earnedAt, tryInt el "projects" with
        | Some runId, Some earnedAt, Some projects ->
            Some(
                CheckVerdict.Baseline.FullSuiteRun
                    { RunId = runId
                      EarnedAt = earnedAt
                      Projects = projects }
            )
        | _ -> None
    | _ -> None

let private parseOutcome (el: JsonElement) : Outcome option =
    match tryString el "kind" with
    | Some "green" -> tryProp el "baseline" |> Option.bind parseBaseline |> Option.map Green
    | Some "red" -> Some Red
    | Some "incomplete" -> Some(Incomplete(tryString el "reason" |> Option.defaultValue "no reason recorded"))
    | Some "model-unavailable" ->
        Some(ModelUnavailable(tryString el "reason" |> Option.defaultValue "no reason recorded"))
    | _ -> None

/// The project-model reading, read back. `None` for anything this build cannot read — including an
/// ABSENT field — which `read` refuses outright: a v2 verdict that does not say what model
/// it was graded against has not recorded a verdict.
let private parseProjectModel (el: JsonElement) : IpcParsing.ProjectModelReading option =
    match ProjectModelWire.tryRead el, tryString el "status", tryString el "reason" with
    | Some observation, _, _ -> Some(IpcParsing.ProjectModelReading.Observed observation)
    | None, Some "not-reported", Some reason -> Some(IpcParsing.ProjectModelReading.NotReported reason)
    | None, _, _ -> None

/// The check-comparison divergence, read back. Every way of not getting a classification lands on a case
/// that is NOT `Agreed` — an unreadable comparison is not an agreement, exactly as an
/// unreadable plugin outcome is not a pass.
let private parseDivergence (el: JsonElement) : Divergence =
    match tryString el "kind" with
    | Some "agreed" -> Divergence.Agreed
    | Some "check-missed-failures" -> Divergence.CheckMissedFailures
    | Some "check-only-failures" -> Divergence.CheckOnlyFailures
    | Some "no-impact-scoped-run" -> Divergence.NoImpactScopedRun
    | Some "not-recorded" -> Divergence.NotRecorded
    | Some "incomparable" -> Divergence.Incomparable(tryString el "reason" |> Option.defaultValue "no reason recorded")
    // A token from another version, or none at all. `Incomparable` rather than
    // `NotRecorded`: something WAS recorded here and this build cannot read it, which is a
    // different fact from nobody having recorded anything — and neither is agreement.
    | Some other ->
        Divergence.Incomparable $"the recorded classification is '%s{other}', which this build does not understand"
    | None -> Divergence.Incomparable "the recorded comparison does not say which classification it is"

let private parseImpactScopedRun (el: JsonElement) : ImpactScopedRun option =
    if el.ValueKind <> JsonValueKind.Object then
        None
    else
        let failingSuites =
            match tryProp el "failingSuites" with
            | Some arr when arr.ValueKind = JsonValueKind.Array ->
                arr.EnumerateArray()
                |> Seq.choose (fun e ->
                    if e.ValueKind = JsonValueKind.String then
                        Some(e.GetString())
                    else
                        None)
                |> List.ofSeq
            | _ -> []

        let missed =
            match tryProp el "missed" with
            | Some arr when arr.ValueKind = JsonValueKind.Array ->
                arr.EnumerateArray()
                |> Seq.choose (fun item ->
                    match tryString item "project", tryString item "class" with
                    | Some project, Some className ->
                        let cause =
                            match tryString item "cause" with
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
                |> MissedFailures.Enumerated
            | _ -> MissedFailures.NotEnumerable

        Some
            { Scope = tryProp el "scope" |> Option.map parseScope |> Option.defaultValue ScopeUnknown
              // Fails CLOSED, like every other outcome read in this file: an outcome this
              // build cannot make sense of is an `Incomplete`, never a green, so a
              // malformed sub-record cannot manufacture a "check was clean" reading.
              Outcome =
                tryProp el "outcome"
                |> Option.bind parseOutcome
                |> Option.defaultValue (
                    Incomplete "the recorded impact-scoped outcome is not a shape this build recognizes"
                )
              FailingSuites = failingSuites
              // ABSENT means the verdict predates the field, and every sample written
              // before it was an EXECUTED second run — so absence reads as `Executed`. A
              // token this build does not know is a different fact and keeps its own
              // case; see `SampleBasis.UnknownBasis`.
              Basis =
                tryString el "basis"
                |> Option.map SampleBasis.ofToken
                |> Option.defaultValue SampleBasis.Executed
              Missed = missed }

/// The whole `checkComparison` block. An ABSENT block is `NotRecorded` — the verdict
/// predates the check-comparison record, which is not corruption and is not agreement.
let private parseCheckComparison (root: JsonElement) : CheckComparison =
    match tryProp root "checkComparison" with
    | Some el when el.ValueKind = JsonValueKind.Object ->
        let failureRecall =
            match tryProp el "conditionalFailureRecall" with
            | Some recall when recall.ValueKind = JsonValueKind.Object ->
                let measured =
                    tryProp recall "measured"
                    |> Option.exists (fun value -> value.ValueKind = JsonValueKind.True)

                if measured then
                    match
                        tryInt recall "reached",
                        tryInt recall "total",
                        tryProp recall "threshold",
                        tryProp recall "acceptable"
                    with
                    | Some reached, Some total, Some threshold, Some acceptable when
                        total > 0
                        && reached >= 0
                        && reached <= total
                        && threshold.ValueKind = JsonValueKind.Number
                        && (acceptable.ValueKind = JsonValueKind.True
                            || acceptable.ValueKind = JsonValueKind.False)
                        ->
                        let thresholdValue = threshold.GetDouble()
                        let acceptableValue = acceptable.GetBoolean()

                        if thresholdValue = 1.0 && acceptableValue = (reached = total) then
                            Some(FailureRecallMeasured(reached, total, thresholdValue, acceptableValue))
                        else
                            Some(FailureRecallNotMeasurable "recorded recall is internally inconsistent")
                    | _ -> Some(FailureRecallNotMeasurable "recorded recall fields are invalid")
                else
                    Some(
                        FailureRecallNotMeasurable(
                            tryString recall "reason"
                            |> Option.defaultValue "no measurable recall denominator"
                        )
                    )
            | _ -> None

        { Divergence =
            tryProp el "divergence"
            |> Option.map parseDivergence
            |> Option.defaultValue (Divergence.Incomparable "the recorded comparison has no classification")
          ImpactScoped = tryProp el "impactScopedRun" |> Option.bind parseImpactScopedRun
          FailureRecall = failureRecall }
    | _ -> CheckComparison.notRecorded

/// A plugin outcome token this build does not recognize is NOT dropped and NOT
/// rounded to `Ok` — it becomes `Fail`. An unknown state is not a passing state.
let private parsePluginOutcome (token: string option) : PluginOutcome =
    match token with
    | Some "ok" -> PluginOutcome.Ok
    | Some "warn" -> PluginOutcome.Warn
    | Some "running" -> PluginOutcome.Running
    | Some "wedged" -> PluginOutcome.Wedged
    | Some "timed-out" -> PluginOutcome.TimedOut
    | _ -> PluginOutcome.Fail

let private parsePlugins (root: JsonElement) : Result<PluginVerdict list, string> =
    match tryProp root "plugins" with
    | Some arr when arr.ValueKind = JsonValueKind.Array ->
        arr.EnumerateArray()
        |> Seq.fold
            (fun acc el ->
                match acc with
                | Error e -> Error e
                | Ok xs ->
                    match tryString el "name" with
                    | None -> Error "a plugin entry has no 'name'"
                    | Some name ->
                        Ok(
                            { Name = name
                              Outcome = parsePluginOutcome (tryString el "outcome")
                              // Absent (or `null`) = NOT MEASURED. Never 0.
                              ElapsedMs = tryInt64 el "elapsedMs"
                              Summary = tryString el "summary" }
                            :: xs
                        ))
            (Ok [])
        |> Result.map List.rev
    | _ -> Ok []

/// A suite entry's re-run, as `suiteJson` writes it.
let private rerunOf (el: JsonElement) : Rerun option =
    let objectAt (name: string) =
        tryProp el name |> Option.filter (fun r -> r.ValueKind = JsonValueKind.Object)

    objectAt "timeoutRerun"
    |> Option.bind FsHotWatch.TestPrune.TimeoutRerun.Record.tryOfJson
    |> Option.map Rerun.OfTests
    |> Option.orElseWith (fun () ->
        objectAt "starvedRerun"
        |> Option.map (fun r ->
            Rerun.OfProject
                { PassedAlone =
                    tryProp r "passedAlone"
                    |> Option.exists (fun b -> b.ValueKind = JsonValueKind.True)
                  Summary = tryString r "summary" |> Option.defaultValue ""
                  FirstAttempt = tryString r "firstAttempt" |> Option.defaultValue ""
                  Load = tryString r "load" |> Option.defaultValue "" }))

/// A suite entry is EVIDENCE — its counts are the whole reason it exists. A missing
/// count is not a zero: `total: 0, failed: 0` reads as "this suite ran cleanly", so
/// manufacturing it from an absent field would be a vacuous green. A suite whose
/// numbers cannot be read makes the whole verdict UNREADABLE, exactly as a missing
/// `treeHash` does.
let private parseSuites (root: JsonElement) : Result<SuiteVerdict list, string> =
    let required (el: JsonElement) (project: string) (name: string) =
        match tryInt el name with
        | Some n -> Ok n
        | None -> Error $"suite '%s{project}' has no '%s{name}' — a count that is absent is not a count of zero"

    match tryProp root "suites" with
    | Some arr when arr.ValueKind = JsonValueKind.Array ->
        arr.EnumerateArray()
        |> Seq.fold
            (fun acc el ->
                match acc with
                | Error e -> Error e
                | Ok xs ->
                    match tryString el "project" with
                    | None -> Error "a suite entry has no 'project'"
                    | Some project ->
                        match
                            required el project "total",
                            required el project "passed",
                            required el project "failed",
                            required el project "skipped"
                        with
                        | Ok total, Ok passed, Ok failed, Ok skipped ->
                            Ok(
                                { Project = project
                                  Ctrf = tryString el "ctrf" |> Option.defaultValue ""
                                  Total = total
                                  Passed = passed
                                  Failed = failed
                                  Skipped = skipped
                                  ReusedFrom =
                                    tryProp el "reusedFrom"
                                    |> Option.filter (fun r -> r.ValueKind = JsonValueKind.Object)
                                    |> Option.map (fun r ->
                                        { Worktree = tryString r "worktree" |> Option.defaultValue ""
                                          RunId = tryString r "runId" |> Option.defaultValue ""
                                          EarnedAt = tryString r "earnedAt" |> Option.defaultValue ""
                                          Key = tryString r "key" |> Option.defaultValue "" })
                                  Rerun = rerunOf el }
                                :: xs
                            )
                        | Error e, _, _, _
                        | _, Error e, _, _
                        | _, _, Error e, _
                        | _, _, _, Error e -> Error e)
            (Ok [])
        |> Result.map List.rev
    | _ -> Ok []

/// The BATCHES, from `runs[]`.
///
/// A verdict written before `runs` existed carries only the flat `suites` and the one
/// `runId` it was graded from. Those reports DID come from that run, so they rehydrate
/// as a single batch named by it — and when even the run id is absent (a hand-written
/// file), as one `unattributed` batch. What must never happen is the reports being
/// dropped because the newer field is missing: the whole point of this record is that
/// a batch which is absent from it is indistinguishable from a batch that never ran.
///
/// A `runs[]` entry whose suites are unreadable makes the whole verdict unreadable, by
/// the same rule as a top-level one: a batch we cannot read is not a batch we can
/// report as empty.
let private parseRuns (root: JsonElement) (gradedRunId: Guid option) : Result<RunSuites list, string> =
    let runIdOf (el: JsonElement) =
        tryString el "runId"
        |> Option.bind (fun s ->
            match Guid.TryParse s with
            | true, g -> Some g
            | _ -> None)

    match tryProp root "runs" with
    | Some arr when arr.ValueKind = JsonValueKind.Array ->
        arr.EnumerateArray()
        |> Seq.fold
            (fun acc el ->
                match acc with
                | Error e -> Error e
                | Ok xs ->
                    match parseSuites el with
                    | Error e -> Error e
                    | Ok suites -> Ok({ RunId = runIdOf el; Suites = suites } :: xs))
            (Ok [])
        |> Result.map List.rev
    | _ ->
        parseSuites root
        |> Result.map (fun suites ->
            match suites, gradedRunId with
            | [], _ -> []
            | suites, Some id -> [ { RunId = Some id; Suites = suites } ]
            | suites, None -> [ RunSuites.unattributed suites ])

/// What was found at `.fshw/verdict.json`. Total — every way of not having a
/// usable verdict is a NAMED case, so none of them can be quietly rounded to
/// "green".
[<RequireQualifiedAccess>]
type Reading =
    /// No verdict has ever been written here.
    | Missing
    /// A file is present but is not a verdict this build understands (truncated,
    /// hand-edited, or written by a future schema). NEVER treated as green.
    | Unreadable of reason: string
    | Found of Verdict

/// Read the verdict file. Never throws: a consumer of a state file must not have
/// to reason about exceptions to learn that there is no state.
let read (repoRoot: string) : Reading =
    let p = path repoRoot

    if not (File.Exists p) then
        Reading.Missing
    else
        try
            use doc = JsonDocument.Parse(File.ReadAllText p)
            let root = doc.RootElement

            // Only a cause the file left BLANK needs it, and most verdicts have none —
            // so the config is read at most once per verdict, and usually not at all.
            let daemonLog = lazy (DaemonConfig.DaemonLog.forRepo repoRoot)

            let schema = tryString root "schema" |> Option.defaultValue "(none)"

            if schema <> Schema then
                Reading.Unreadable $"schema is '%s{schema}', this build understands '%s{Schema}'"
            else
                let outcome = tryProp root "outcome" |> Option.bind parseOutcome

                let scopeEl = tryProp root "scope"

                let scope = scopeEl |> Option.map parseScope |> Option.defaultValue ScopeUnknown

                // A `notSelected` this build cannot read makes the scope unreadable, as a
                // cause it does not know does (`TestScope.tryOfCounts`).
                let scope, notSelected =
                    match
                        scopeEl
                        |> Option.bind (fun el -> tryProp el "notSelected")
                        |> tryReadNotSelected
                    with
                    | Ok notSelected -> scope, notSelected
                    | Error reason -> ScopeUnreadable $"the recorded scope has %s{reason}", None

                // The same for a `selectedBy` this build cannot read.
                let scope, selectedBy =
                    match scopeEl |> Option.bind (fun el -> tryProp el "selectedBy") |> tryReadSelectedBy with
                    | Ok selectedBy -> scope, selectedBy
                    | Error reason -> ScopeUnreadable $"the recorded scope has %s{reason}", None

                // And for a `seedFanout`.
                let scope, seedFanout =
                    match scopeEl |> Option.bind (fun el -> tryProp el "seedFanout") |> tryReadSeedFanout with
                    | Ok seedFanout -> scope, seedFanout
                    | Error reason -> ScopeUnreadable $"the recorded scope has %s{reason}", None

                // And for a `price`.
                let scope, price =
                    match scopeEl |> Option.bind (fun el -> tryProp el "price") |> tryReadSelectionPrice with
                    | Ok price -> scope, price
                    | Error reason -> ScopeUnreadable $"the recorded scope has %s{reason}", None

                let excluded = scopeEl |> Option.bind parseExcluded

                let gradedRunId =
                    tryString root "runId"
                    |> Option.bind (fun s ->
                        match Guid.TryParse s with
                        | true, g -> Some g
                        | _ -> None)

                let projectModel = tryProp root "projectModel" |> Option.bind parseProjectModel

                match
                    tryString root "treeHash", outcome, parsePlugins root, parseRuns root gradedRunId, projectModel
                with
                | _, _, Error e, _, _ -> Reading.Unreadable e
                | _, _, _, Error e, _ -> Reading.Unreadable e
                | Some treeHash, Some outcome, Ok plugins, Ok runs, Some projectModel ->
                    // Rehydrated through the SAME invariant `create` enforces (see
                    // `validate`), so a hand-edited green over a failing plugin is
                    // refused on the way in.
                    let rehydrated =
                        { producedAt =
                            tryString root "producedAt"
                            |> Option.bind (fun s ->
                                match
                                    DateTime.TryParse(
                                        s,
                                        Globalization.CultureInfo.InvariantCulture,
                                        Globalization.DateTimeStyles.AdjustToUniversal
                                    )
                                with
                                | true, dt -> Some dt
                                | _ -> None)
                            |> Option.defaultValue DateTime.MinValue
                          command =
                            (if tryString root "command" = Some "confirm" then
                                 Confirm
                             else
                                 Check)
                          producer =
                            (match tryProp root "producer" with
                             | Some el ->
                                 { DaemonIdentity.Version =
                                     tryString el "version" |> Option.defaultValue "unknown-version"
                                   // An absent producer hash is UNHASHABLE, not a wildcard.
                                   // A verdict that cannot say which binary made it has not
                                   // established its provenance, and `Producer.same` refuses it.
                                   DaemonIdentity.ContentHash =
                                     tryString el "contentHash" |> Option.defaultValue ContentHash.UnhashableContent }
                             | None ->
                                 { DaemonIdentity.Version = "unknown-version"
                                   DaemonIdentity.ContentHash = ContentHash.UnhashableContent })
                          runId = gradedRunId
                          treeHash = treeHash
                          treeHashAlgorithm = tryString root "treeHashAlgorithm" |> Option.defaultValue "(none)"
                          treeFileCount = tryInt root "treeFileCount" |> Option.defaultValue 0
                          // Absent in verdicts written. Zero is
                          // the honest reading either way: such a verdict hashed no
                          // declared inputs, because the build that wrote it could not.
                          treeDeclaredCount = tryInt root "treeDeclaredCount" |> Option.defaultValue 0
                          treeAbsentDeclarationCount = tryInt root "treeAbsentDeclarationCount" |> Option.defaultValue 0
                          scope = scope
                          excluded = excluded
                          notSelected = notSelected
                          selectedBy = selectedBy
                          // As written. A file whose counts this build cannot read (one written
                          // before `byProject`) is counted again from what it recorded, which
                          // holds the class counts only while the reports are still on disk.
                          testsByCause =
                            (match scopeEl |> Option.bind (fun el -> tryProp el "testsByCause") with
                             | Some el when el.ValueKind = JsonValueKind.Null -> None
                             | Some el when el.ValueKind = JsonValueKind.Array ->
                                 let read = el.EnumerateArray() |> Seq.map SelectionTests.tryRead |> List.ofSeq

                                 if List.forall Option.isSome read then
                                     Some(List.choose id read)
                                 else
                                     SelectionTests.ofGraded (classTestsOf repoRoot) selectedBy gradedRunId runs
                             | _ -> SelectionTests.ofGraded (classTestsOf repoRoot) selectedBy gradedRunId runs)
                          seedFanout = seedFanout
                          price = price
                          outcome = outcome
                          exitCode = tryInt root "exitCode" |> Option.defaultValue 2
                          plugins = plugins
                          runs = runs
                          comparison = parseCheckComparison root
                          // Absent in verdicts written before the field
                          // existed, which is silence, not a claim that nothing reddened
                          // them — so it does not make those files Unreadable.
                          redCauses =
                            (match tryProp root "reddenedBy" with
                             | Some arr when arr.ValueKind = JsonValueKind.Array ->
                                 arr.EnumerateArray()
                                 |> Seq.map (fun el ->
                                     let source = tryString el "source" |> Option.defaultValue "(unnamed source)"

                                     let file = tryString el "file" |> Option.defaultValue ""

                                     { Source = source
                                       File = file
                                       Severity = tryString el "severity" |> Option.defaultValue "error"
                                       // A file written before the
                                       // builder existed (or hand-edited) may carry a
                                       // blank; it reads back as the pointer sentence, so
                                       // the type holds for what is READ as well as what
                                       // is written.
                                       Message =
                                         RedCauseMessage.ofLedger
                                             daemonLog.Value
                                             source
                                             file
                                             (tryString el "message" |> Option.defaultValue "")
                                       // A verdict written before `kind` existed said
                                       // nothing about attribution, and "said nothing"
                                       // must read as the CONSERVATIVE answer — a red is
                                       // about this tree until something proves it is
                                       // not. An unknown tag lands here too.
                                       Kind =
                                         tryString el "kind"
                                         |> Option.bind RedCauseKind.ofTag
                                         |> Option.defaultValue AboutThisTree })
                                 |> Seq.toList
                             | _ -> [])
                          redCauseCount = tryInt root "reddenedByCount" |> Option.defaultValue 0
                          // Absent in every verdict written before this field existed,
                          // so it defaults to empty rather than making those files
                          // Unreadable. A diagnostic may not retroactively invalidate
                          // verdicts that are otherwise perfectly good.
                          trigger =
                            (match tryProp root "trigger" with
                             | Some el when el.ValueKind = JsonValueKind.Array ->
                                 el.EnumerateArray()
                                 |> Seq.choose (fun e ->
                                     if e.ValueKind = JsonValueKind.String then
                                         Some(e.GetString())
                                     else
                                         None)
                                 |> Seq.toList
                             | _ -> [])
                          triggerCount = tryInt root "triggerCount" |> Option.defaultValue 0
                          attribution = parseAttribution root
                          projectModel = projectModel
                          // Evidence, like `attribution`: absent (a verdict written before
                          // the field) or unreadable entries read as none.
                          timedOut =
                            match tryProp root "timedOut" with
                            | Some el when el.ValueKind = JsonValueKind.Array ->
                                el.EnumerateArray()
                                |> Seq.choose (fun e ->
                                    System.Text.Json.Nodes.JsonNode.Parse(e.GetRawText())
                                    |> FsHotWatch.TestPrune.Insights.tryReadInsight)
                                |> Seq.toList
                            | _ -> []
                          suspectRecheck =
                            match tryProp root "suspectRecheck" with
                            | Some el when el.ValueKind = JsonValueKind.Object ->
                                System.Text.Json.Nodes.JsonNode.Parse(el.GetRawText())
                                |> FsHotWatch.SuspectRecheck.Receipt.tryOfJson
                            | _ -> None }

                    // Old and malformed files can carry a bare red with
                    // no structural evidence. It is still a usable, fail-closed reading,
                    // but it cannot remain load-bearing as a claim that something failed.
                    // Degrade it to the wire's existing third answer and its established
                    // exit code rather than promoting silence to Red or discarding the
                    // whole record as unreadable.
                    let failClosed =
                        if isUnexplainedRed rehydrated then
                            { rehydrated with
                                outcome = Incomplete UnexplainedRedReason
                                exitCode =
                                    CheckVerdict.exitCode (
                                        CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed
                                    ) }
                        else
                            rehydrated

                    match validate failClosed with
                    | Ok v -> Reading.Found v
                    | Error reason -> Reading.Unreadable reason
                | None, _, _, _, _ -> Reading.Unreadable "no treeHash — the verdict does not say which tree it verified"
                | _, None, _, _, _ -> Reading.Unreadable "no recognizable outcome"
                | _, _, _, _, None ->
                    Reading.Unreadable
                        "no readable projectModel — the verdict does not say what project model it was graded against"
        with
        | :? JsonException as ex -> Reading.Unreadable $"not valid JSON: %s{ex.Message}"
        | :? IOException as ex -> Reading.Unreadable $"could not be read: %s{ex.Message}"
        | :? UnauthorizedAccessException as ex -> Reading.Unreadable $"could not be read: %s{ex.Message}"

/// Does this verdict answer the question the reader is asking?
///
/// The ONE check that keeps a green from a different tree out of a merge decision.
[<RequireQualifiedAccess>]
type Applicability =
    /// The verdict describes the tree that is on disk right now, and was produced by
    /// the fshw that is running right now.
    | Applies
    /// It describes a DIFFERENT tree. Not a green, not a red — not an answer.
    | StaleTree of verdictTree: string * currentTree: string
    /// It was produced by a DIFFERENT fshw. The tree may well match; the claim was
    /// still made by a binary whose behaviour we are not running. A stale daemon's
    /// green about an unchanged tree is exactly the hole this closes.
    | StaleProducer of verdictBinary: string * currentBinary: string
    /// Its `treeHash` was computed by a DIFFERENT hashing scheme, so
    /// the two hashes are not comparable — equal or unequal, neither would mean
    /// anything. Named separately from `StaleTree` because the reader's question is
    /// different: a stale tree says "the code moved, re-run"; this says "that verdict
    /// answers a narrower question than the one you are asking". A v2 verdict was
    /// earned over a tree that did NOT include the coverage floors or the analyzer
    /// rules; it cannot be promoted to a v3 claim by a string comparison that happens
    /// to match.
    | StaleAlgorithm of verdictAlgorithm: string * currentAlgorithm: string
    /// Everything above matched — this verdict describes the tree on
    /// disk, from the binary that is running — and a DIFFERENT run is in flight over
    /// that same tree right now. The verdict is the answer to the PREVIOUS question,
    /// not to the one being computed.
    ///
    /// The question this case answers is deliberately the COMPOSITE one: "does the
    /// verdict on disk describe the run that is happening now?", not the looser "is
    /// any run in flight anywhere". It is reached only after the tree and producer
    /// have already matched, so a run in flight over some OTHER tree — a check
    /// started before an edit, a workspace whose files have since moved — never
    /// clouds a verdict that genuinely applies to what is on disk. And it is refused
    /// only for runs OTHER than the one that published the verdict, so a run reading
    /// back its own freshly published result gets `Applies`, not a refusal to read
    /// its own answer.
    | RunInFlight of held: RunClaim.Claim list
    /// Everything matched, and a check that STARTED after this verdict was published
    /// died without publishing its own (AUTOMATION-1420). A SIGKILL runs no bracket, so
    /// the terminal record `tryPublishTerminal` writes for every other abnormal ending
    /// never lands; the dead check's claim is the only trace. The verdict is an older
    /// answer than the last question asked.
    | Superseded of died: RunClaim.Claim

/// Does the claim of a check that died without releasing it make `v` an older answer?
/// Only when that check started AFTER `v` was published, and is not the check that
/// published it: a check killed after publishing has answered. The same line
/// `tryPublishTerminal` draws for a check that ends abnormally but can still write.
let diedAfter (v: Verdict) (c: RunClaim.Claim) : bool =
    v.InvocationId <> Some c.InvocationId && c.StartedAtUtc > v.ProducedAt

/// Total. Content equality on the SUBJECT and on the PRODUCER — no mtimes, no
/// "close enough", no heuristic that can fail open.
///
/// The producer is checked FIRST: a verdict from a binary we are not running tells us
/// nothing about the tree, whatever its treeHash says.
///
/// The ALGORITHM is checked SECOND, and before the hashes are ever compared. The
/// verdict has always recorded `treeHashAlgorithm` and never read it:
/// the producer check masked that, which is exactly why it was easy to leave wrong. If
/// a producer identity ever failed to capture a change to the recipe — a hand-edited
/// verdict, a rebuild that reproduces the same binary hash — a v1 hash would be
/// compared against a v3 hash as two opaque strings, and "they differ" would be
/// reported as a stale TREE. That reading is a puzzle, not an answer.
///
/// The RUN CLAIMS are checked LAST, and only on the path that would otherwise return
/// `Applies`. That ordering is load-bearing in both directions: every
/// existing staleness answer — and its exit code — is reached exactly as before, so a
/// stale tree is still a stale tree; and the ONE remaining road to a green now has a
/// gate across it, which is the only road a stale green could ever have travelled.
let applicability
    (heldClaims: RunClaim.Claim list)
    (diedClaims: RunClaim.Claim list)
    (currentProducer: Producer)
    (currentTreeHash: string)
    (v: Verdict)
    : Applicability =
    if not (Producer.same v.Producer currentProducer) then
        Applicability.StaleProducer(
            DaemonIdentity.BinaryIdentity.render v.Producer,
            DaemonIdentity.BinaryIdentity.render currentProducer
        )
    elif not (String.Equals(v.TreeHashAlgorithm, TreeHash.Algorithm, StringComparison.Ordinal)) then
        Applicability.StaleAlgorithm(v.TreeHashAlgorithm, TreeHash.Algorithm)
    elif not (String.Equals(v.TreeHash, currentTreeHash, StringComparison.Ordinal)) then
        Applicability.StaleTree(v.TreeHash, currentTreeHash)
    else
        // A claim carrying THIS verdict's invocation id is the run that PUBLISHED it:
        // the publish happens inside the bracket, before the claim is released, so
        // there is a real window in which a run holds a claim over a verdict it has
        // already written. Its own answer is current, and refusing it would make every
        // run unable to read what it just produced.
        //
        // A verdict with NO invocation id — written before attribution existed,
        // or by a path that could not record one — matches no claim
        // and is therefore refused while any run is in flight. That is the
        // conservative reading and the right one: a verdict that cannot say which run
        // made it has not established that it is this one.
        //
        // A check that DIED after the verdict outranks one in flight: the in-flight run
        // may yet answer, but nothing will ever publish for the dead one.
        match diedClaims |> List.filter (diedAfter v) with
        | [] ->
            match heldClaims |> List.filter (fun c -> v.InvocationId <> Some c.InvocationId) with
            | [] -> Applicability.Applies
            | others -> Applicability.RunInFlight others
        | died -> Applicability.Superseded(died |> List.maxBy _.StartedAtUtc)

/// What `fshw verdict` found. Total, and in one-to-one correspondence with an
/// exit code — the codes 0/1/2/3 are exactly `check`'s, so a verdict READ and a
/// verdict EARNED are reported identically, and 4/5 name the two ways of having
/// no answer at all.
[<RequireQualifiedAccess>]
type Report =
    | Applies of Verdict
    /// The verdict does not apply. ONE exit code (4), because the consequence is
    /// identical — do not reuse it — while `reason` says which provenance link broke:
    /// a different tree, or a different binary.
    | Stale of Verdict * reason: string
    /// A run is in flight over THIS tree, and this verdict is the
    /// previous run's result. Its OWN exit code is deliberately withheld: a green here
    /// is the exact thing that must never reach a reader as an answer.
    | InFlight of Verdict * reason: string
    | NoVerdict of reason: string

/// Exit code for `fshw verdict`. Exhaustive: a new case is a compile error here,
/// never a silent fall-through to 0.
///
///   0/1/2/3 — the verdict applies, and these are `check`'s own codes.
///   128 + N — the run that wrote it was ended by signal N (129 SIGHUP, 130 SIGINT,
///             143 SIGTERM); its outcome is `incomplete`.
///   4       — STALE: a verdict exists but describes a different tree, or a check that
///             started after it died without publishing (superseded).
///   5       — no usable verdict on disk.
///   6       — IN FLIGHT: a run is verifying this tree right now, and the verdict on
///             disk is the previous run's. Distinct from 4 because the consequence is
///             different: 4 says "the code moved, go and re-run"; 6 says "the answer
///             is being computed — waiting is what closes this, not another run".
let reportExitCode (r: Report) : int =
    match r with
    | Report.Applies v -> v.ExitCode
    | Report.Stale _ -> 4
    | Report.NoVerdict _ -> 5
    | Report.InFlight _ -> 6

/// Read the verdict and decide whether it applies to the tree on disk RIGHT NOW.
///
/// Touches no socket, starts no daemon, triggers no run — reading cannot perturb.
/// `report`, also returning what the current tree's key covered (`None` when no verdict
/// was read, so no tree was hashed). One walk feeds both, so the description is of the
/// very files the applicability decision hashed.
/// Whether verdict `v` applies to `currentTree`, and if not, which provenance link broke.
let private reportAgainst (repoRoot: string) (v: Verdict) (currentTree: TreeHash.Tree) : Report =
    let currentProducer = Producer.current ()

    // A died claim stays on disk as evidence until a verdict published after it began
    // makes it moot; only then is it reaped.
    let claims = RunClaim.survey repoRoot (diedAfter v >> not)

    match applicability claims.Held claims.Died currentProducer currentTree.Hash v with
    | Applicability.Applies -> Report.Applies v
    | Applicability.Superseded died ->
        Report.Stale(
            v,
            $"superseded: the last %s{RunClaim.describe died} died without a verdict — the verdict on disk was \
              earned by an EARLIER run and is not the latest answer; run `fshw check` again"
        )
    | Applicability.RunInFlight held ->
        let who = held |> List.map RunClaim.describe |> String.concat ", "

        Report.InFlight(
            v,
            $"in flight: a run is verifying THIS tree right now — %s{who}. The verdict on disk was earned by \
              an EARLIER run and is not that run's answer; wait for it to publish, then read again"
        )
    | Applicability.StaleTree(verdictTree, current) ->
        Report.Stale(v, $"stale: the verdict describes a different tree (verdict %s{verdictTree}, current %s{current})")
    | Applicability.StaleProducer(verdictBinary, current) ->
        Report.Stale(
            v,
            $"stale: the verdict was produced by a DIFFERENT fshw binary (verdict %s{verdictBinary}, current %s{current}) — a stale daemon's green about an unchanged tree is still a stale daemon's green"
        )
    | Applicability.StaleAlgorithm(verdictAlgorithm, current) ->
        Report.Stale(
            v,
            $"stale: the verdict's tree hash was computed by a DIFFERENT scheme (verdict %s{verdictAlgorithm}, current %s{current}) — it addresses a different set of files, so the two hashes are not comparable"
        )

/// `report`, also returning what the current tree's key covered (`None` when no verdict
/// was read, so no tree was hashed). One walk feeds both, so the description is of the
/// very files the applicability decision hashed.
/// `reportWithCoverage`, also returning the current tree it judged the verdict against
/// (`None` when no verdict was read, so no tree was hashed).
let reportWithTree
    (repoRoot: string)
    (excludePatterns: string list)
    : Report * TreeHash.Coverage option * TreeHash.Tree option =
    match read repoRoot with
    | Reading.Missing ->
        Report.NoVerdict
            $"no verdict at %s{RelativePath} — run `fshw check` (or `fshw confirm` for unfiltered full-suite evidence)",
        None,
        None
    | Reading.Unreadable reason -> Report.NoVerdict $"%s{RelativePath} is unusable: %s{reason}", None, None
    | Reading.Found v ->
        let walked = TreeHash.files repoRoot excludePatterns
        let tree = TreeHash.ofWalked walked
        reportAgainst repoRoot v tree, Some(TreeHash.coverage repoRoot walked), Some tree

let reportWithCoverage (repoRoot: string) (excludePatterns: string list) : Report * TreeHash.Coverage option =
    let report, covered, _ = reportWithTree repoRoot excludePatterns
    report, covered

let report (repoRoot: string) (excludePatterns: string list) : Report =
    fst (reportWithCoverage repoRoot excludePatterns)

// ---------------------------------------------------------------------------
// Has `confirm`'s evidence ALREADY been earned?
// ---------------------------------------------------------------------------

/// Is this verdict, ON ITS OWN TERMS, the claim `confirm` makes?
///
/// A GREEN outcome earned by a run that covered the FULL SUITE. Nothing else: an
/// impact-filtered green is not the claim a merge needs, and `NoTestsRun` is not
/// evidence at all.
///
/// Deliberately BLIND to which verb produced it. `check` and `confirm` differ in exactly
/// one thing — whether a non-full scope may reach `Clean` (`CheckVerdict.verdict`) — so a
/// `check` that RECORDS `FullSuite` + `Green` has, by construction, identical evidence.
/// A merge rests on the EVIDENCE, not the name of the command that produced it.
let isFullSuiteGreen (v: Verdict) : bool =
    match v.Outcome with
    | Red
    | Incomplete _
    | ModelUnavailable _ -> false
    | Green _ -> TestScope.isFullSuite v.Scope

/// What `confirm` finds when it asks "do I already have the answer?" — BEFORE it starts a
/// daemon, sets a scope, or runs a test.
[<RequireQualifiedAccess>]
type PriorConfirmation =
    /// A full-suite green, earned over THIS tree by THIS binary, with what the tree's
    /// key covered. `confirm` may report it and exit 0 without running anything.
    | StillApplies of Verdict * TreeHash.Coverage
    /// Nothing on disk discharges this `confirm`. Go and earn it.
    | MustEarn

/// THE fast path — and the only thing in fshw allowed to carry a green across a process
/// boundary.
///
/// A cached PLUGIN RESULT may not do this (see `IndexMaintenance.cacheKeyFor`): its key is
/// a merkle of changed symbols and build outcome, which does not pin the tree, so a hit
/// proves nothing about what is on disk. The verdict file is content-addressed to its
/// SUBJECT (`treeHash`) and to its PRODUCER (the binary's content hash), both compared
/// for byte equality, with no mtime, no heuristic, and no way to fail open
/// (`applicability`).
///
/// Everything that is not an exact match is `MustEarn` — a stale tree, a stale producer, a
/// filtered green, a red, an incomplete, an unreadable file, no file. Total, and every
/// one of those roads leads to the same place: run the suite.
///
/// A run being IN FLIGHT does not disqualify the prior verdict here,
/// and this is the one place that carve-out is correct. `confirm`'s question is not
/// "what is the current state?" — the question `fshw verdict` answers, where a
/// concurrent run makes the file's currency unknowable — but "has this evidence already
/// been EARNED?". A full-suite green, over this exact tree, by this exact binary, was
/// earned when it was earned; another run starting afterwards cannot un-earn it. Making
/// this arm refuse would disable `confirm`'s only fast path whenever anything else in
/// the workspace happened to be running, which is most of the time under continuous
/// verification — and it would buy nothing, because the evidence it discarded is the
/// same evidence the re-run would have to produce.
///
/// A check that DIED after the verdict is a different matter (AUTOMATION-1420): it is not
/// a question still being answered but one that never will be, and `report` names the
/// verdict superseded (`Report.Stale`), so it is `MustEarn` here like any other stale one.
let priorConfirmation (repoRoot: string) (excludePatterns: string list) : PriorConfirmation =
    match reportWithCoverage repoRoot excludePatterns with
    | Report.Applies v, Some covered when isFullSuiteGreen v -> PriorConfirmation.StillApplies(v, covered)
    | Report.InFlight(v, _), Some covered when isFullSuiteGreen v -> PriorConfirmation.StillApplies(v, covered)
    | Report.Applies _, _
    | Report.InFlight _, _
    | Report.Stale _, _
    | Report.NoVerdict _, _ -> PriorConfirmation.MustEarn

/// One line for a human: WHAT still applies, WHEN it was earned, and on WHAT evidence.
///
/// It names the two things that had to match, so the green is auditable rather than
/// taken on trust.
let describeStillApplies (v: Verdict) (covered: TreeHash.Coverage) : string =
    let earnedAt = v.ProducedAt.ToLocalTime().ToString("HH:mm")

    let evidence =
        let suite =
            match v.Scope with
            | FullSuite(1, _) -> "full suite, 1 project"
            | FullSuite(n, _) -> $"full suite, %d{n} projects"
            // Unreachable: `isFullSuiteGreen` is the only door in. Named, not
            // wildcarded, so a future scope cannot slip through as "full suite".
            | ImpactFiltered _
            | NoTestsRun _
            | ScopeUnknown
            | ScopeUnreadable _ -> TestScope.describe v.Scope

        // A count that is absent is NOT a count of zero — say nothing rather than
        // report "0 passed" over a suite whose reports this build could not read.
        match v.Suites with
        | [] -> suite
        | suites ->
            let passed = suites |> List.sumBy (fun s -> s.Passed)

            // Said out loud when the check ran the tests more than once,
            // because then the total counts test EXECUTIONS — a project that ran in two
            // batches is counted in both — and an unexplained number larger than the
            // suite's own report is a number a reader stops trusting.
            let counted =
                match List.length v.Runs with
                | n when n > 1 -> $"%s{suite}, %d{passed} passed across %d{n} runs"
                | _ -> $"%s{suite}, %d{passed} passed"

            // A green that rests on another checkout's run says so, and whose.
            let withReused =
                match
                    suites
                    |> List.choose (fun s -> s.ReusedFrom |> Option.map (fun r -> s.Project, r))
                with
                | [] -> counted
                | reused ->
                    let named =
                        reused
                        |> List.map (fun (project, r) -> $"%s{project} from run %s{r.RunId} in %s{r.Worktree}")
                        |> String.concat ", "

                    $"%s{counted}; %d{List.length reused} reused: %s{named}"

            // A green that needed a re-run alone under starvation says so, and which.
            let withStarved =
                match
                    suites
                    |> List.choose (fun s ->
                        match s.Rerun with
                        | Some(Rerun.OfProject r) when r.PassedAlone -> Some s.Project
                        | _ -> None)
                with
                | [] -> withReused
                | starved ->
                    let named = starved |> String.concat ", "
                    $"%s{withReused}; %d{List.length starved} starved, then passed alone: %s{named}"

            // Likewise one whose timed-out tests passed on a second run: each test, by name.
            match
                suites
                |> List.choose (fun s ->
                    match s.Rerun with
                    | Some(Rerun.OfTests record) when record.Passed -> Some record
                    | _ -> None)
            with
            | [] -> withStarved
            | records ->
                let tests = records |> List.sumBy _.Tests.Length

                let named =
                    records
                    |> List.map FsHotWatch.TestPrune.TimeoutRerun.Record.describe
                    |> String.concat "; "

                $"%s{withStarved}; %d{tests} test(s) timed out, then passed alone: %s{named}"

    // The baseline is what makes this green auditable as a claim about
    // the whole suite, so it is printed with the evidence. `isFullSuiteGreen` is the only
    // door in, so the outcome is a `Green`; the other arms are named, not wildcarded.
    let baseline =
        match v.Outcome with
        | Green b -> $"; %s{CheckVerdict.Baseline.describe b}"
        | Red
        | Incomplete _
        | ModelUnavailable _ -> ""

    let key =
        TreeHash.describeCoverage covered
        |> List.map (fun line -> "\n            " + line)
        |> String.concat ""

    $"the verdict from %s{earnedAt} still applies\n            (treeHash + producer match; %s{evidence}%s{baseline})%s{key}"

/// The line that says `confirm`'s fast path RAN NOTHING, and how to make it run.
///
/// The fast path is deliberate (an unchanged tree is the same question about the same
/// bytes), but a gate that reads only "✓ confirm" cannot tell a green earned now from
/// one earned earlier (AUTOMATION-1355). So the reuse is named, with the run that
/// earned the green — the verdict's own `runId`, not its baseline's — and the verb that
/// forces a new run.
let describeReuse (v: Verdict) : string =
    let earned =
        match v.RunId with
        | Some id -> $"""run %s{id.ToString("N")}"""
        | None -> "a verdict that names no run"

    let at = v.ProducedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")

    $"reused   this confirm ran no tests: its green is the one %s{earned} earned at %s{at}.\n"
    + "             `fshw confirm --fresh` runs the full suite again."

/// The machine-readable envelope `fshw verdict` prints on stdout.
///
/// It carries `applies` — it never prints a bare verdict that a reader could
/// mistake for a current one. A stale green must not LOOK like a green.
///
/// The in-flight-run refusal adds `inFlight` beside it, ADDITIVELY: the schema string is
/// unchanged, `applies` keeps its exact meaning, and every existing consumer that reads
/// only `applies` gets `false` mid-run — the safe answer — without being taught anything.
/// `inFlight` is what tells the consumers that WANT to distinguish the two reasons for a
/// `false` apart: "this describes another tree, re-run" against "the answer is being
/// computed, wait".
///
/// It is emitted on EVERY case, never only the new one. A field that appears only when
/// it is true is a field a reader must learn to treat as absent-means-false, and that is
/// the shape that gets read as "this build does not know about in-flight runs".
let serializeReport (r: Report) : string =
    let payload: obj =
        match r with
        | Report.Applies v ->
            {| schema = "fshw-verdict-report-v1"
               applies = true
               inFlight = false
               verdict = JsonSerializer.Deserialize<JsonElement>(serialize v) |}
            :> obj
        | Report.Stale(v, reason) ->
            {| schema = "fshw-verdict-report-v1"
               applies = false
               inFlight = false
               reason = reason
               verdict = JsonSerializer.Deserialize<JsonElement>(serialize v) |}
            :> obj
        | Report.InFlight(v, reason) ->
            {| schema = "fshw-verdict-report-v1"
               applies = false
               inFlight = true
               reason = reason
               verdict = JsonSerializer.Deserialize<JsonElement>(serialize v) |}
            :> obj
        | Report.NoVerdict reason ->
            {| schema = "fshw-verdict-report-v1"
               applies = false
               inFlight = false
               reason = reason |}
            :> obj

    JsonSerializer.Serialize(payload, jsonOptions)

/// `serializeReport`, plus an additive `key` object naming what the current tree's hash
/// covered when there is one (`TreeHash.coverage`).
let serializeReportWith (r: Report) (covered: TreeHash.Coverage option) : string =
    let json = serializeReport r

    match covered with
    | None -> json
    | Some c ->
        let root = JsonNode.Parse(json).AsObject()

        let key =
            {| fileCount = c.FileCount
               roots = c.Roots
               toolKnownCount = c.ToolKnownCount
               declaredCount = c.DeclaredCount
               absent = c.Absent
               declaredOnly = c.DeclaredOnly |> List.map (fun (d, n) -> {| directory = d; files = n |})
               outside = c.Outside |}

        root["key"] <- JsonSerializer.SerializeToNode(key, jsonOptions)
        root.ToJsonString(jsonOptions)

// ---------------------------------------------------------------------------
// Building a verdict from what the check observed
// ---------------------------------------------------------------------------

/// Project the daemon's per-plugin statuses into verdict lines. Plugins with
/// nothing to report (idle, never run) are omitted rather than invented as passes.
let pluginVerdicts
    (warningsAreFailures: bool)
    (now: DateTime)
    (statuses: Map<string, ParsedPluginStatus>)
    : PluginVerdict list =
    statuses
    |> Map.toList
    |> List.choose (fun (name, parsed) ->
        pluginOutcomeOf warningsAreFailures now parsed
        |> Option.map (fun outcome ->
            { Name = name
              Outcome = outcome
              // No `LastRun` (a plugin still Running, or a synthetic terminal from a
              // cache replay) means NO MEASUREMENT — not a zero-length run.
              ElapsedMs = parsed.LastRun |> Option.map (fun r -> int64 r.Elapsed.TotalMilliseconds)
              // A failing plugin that set no `summary` still has its REASON on the run
              // record — the error text, or the timeout's. Leaving `Summary = None` for
              // those left the ONLY copy of the cause on the fixed-width `✗` status
              // line, which caps at 80 characters: the reader got `… (+20 more)` with
              // the real cause inside the omitted part, while the place that enumerates
              // failures said `(no summary)`. A cause may never exist only in a
              // truncated place, so it falls back here — UNTRUNCATED, with newlines
              // collapsed so the line-oriented surfaces stay line-oriented.
              Summary =
                parsed.LastRun
                |> Option.bind (fun r ->
                    let nonEmpty (s: string) =
                        let collapsed = s.Replace('\r', ' ').Replace('\n', ' ').Trim()
                        if collapsed = "" then None else Some collapsed

                    match r.Summary, r.Outcome with
                    | Some s, _ -> nonEmpty s
                    | None, FailedRun err -> nonEmpty err
                    | None, TimedOut reason -> nonEmpty reason
                    | None, VerifiedNothing detail -> nonEmpty (RunSummary.nothingVerified detail)
                    | None, CompletedRun -> None) }))

/// The CTRF reports THIS RUN produced — the files in the run's own directory.
///
/// Membership is DECLARED (the daemon told us the run id; the reports are the files
/// in `.fshw/test-runs/<runId>/`), never inferred from mtimes: in a shared pile with
/// no manifest you cannot tell which files are yours, nor an empty listing apart from
/// a cleaned-up one.
///
/// No run id ⇒ no run happened ⇒ no suites. Not "we couldn't find any".
///
/// The counts are copied INLINE into the verdict. The path is provenance, not the
/// carrier: a number that depends on a second file still being readable is a number
/// that can evaporate. For the same reason only VERDICT evidence is copied
/// (`Ctrf.verdictReportsForRun`): once inline, a summary its rows never accounted for
/// would outlive the file as passes nobody observed.
/// The provenance a reused report carries (`TestEvidenceRun.ReusedFromField`), or `None`
/// for a report its own run wrote — or one that cannot be read, which then names nobody.
let reusedFromReport (path: string) : ReusedFrom option =
    try
        match System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText path) with
        | :? System.Text.Json.Nodes.JsonObject as top ->
            match top[FsHotWatch.TestPrune.TestEvidenceRun.ReusedFromField] with
            | :? System.Text.Json.Nodes.JsonObject as p ->
                let field (name: string) =
                    match p[name] with
                    | :? System.Text.Json.Nodes.JsonValue as v ->
                        match v.TryGetValue<string>() with
                        | true, text -> text
                        | _ -> ""
                    | _ -> ""

                Some
                    { Worktree = field "worktree"
                      RunId = field "runId"
                      EarnedAt = field "earnedAt"
                      Key = field "key" }
            | _ -> None
        | _ -> None
    with
    | :? IOException
    | :? UnauthorizedAccessException
    | :? JsonException -> None

/// What a run directory records about a re-run of `project`'s timeouts.
let private rerunIn (runDir: string) (project: string) : Rerun option =
    FsHotWatch.TestPrune.TimeoutRerun.tryRead (FsHotWatch.TestPrune.TimeoutRerun.pathIn runDir project)
    |> Option.map Rerun.OfTests
    |> Option.orElseWith (fun () ->
        FsHotWatch.TestPrune.Starvation.tryRead (FsHotWatch.TestPrune.Starvation.pathIn runDir project)
        |> Option.map Rerun.OfProject)

let suiteVerdicts (repoRoot: string) (runId: Guid option) : SuiteVerdict list =
    match runId with
    | None -> []
    | Some id ->
        Ctrf.verdictReportsForRun repoRoot id
        |> List.map (fun r ->
            { Project = r.Project
              Ctrf = Path.GetRelativePath(repoRoot, r.Path).Replace('\\', '/')
              Total = r.Summary.Total
              Passed = r.Summary.Passed
              Failed = r.Summary.Failed
              Skipped = r.Summary.Skipped
              ReusedFrom = reusedFromReport r.Path
              Rerun = rerunIn (Path.GetDirectoryName r.Path) r.Project })

/// EVERY batch this check has evidence from, each with the reports it
/// wrote — the record `create` is handed, and the ONLY way one is built.
///
/// The list is the graded run FIRST, then the runs the check produced in the order they
/// ran. The graded run leads because it is the one the outcome was computed from, and
/// because it is not always one of the check's own: a check that reuses an applicable
/// full-suite green from an earlier run on the same tree (`TestRunEvidence.reconcile`)
/// is graded from a run that predates it, and that run's reports are still its evidence.
/// Including it here is what makes "the reports this verdict rests on" and "the reports
/// this check produced" ONE list instead of two that a reader has to union by hand.
///
/// A run with NO reports still gets an entry. The run directory is created before
/// anything executes, so "this batch ran nothing" is a fact worth stating, and stating
/// it is how a reader tells it apart from a batch this verdict simply forgot.
let runSuites (repoRoot: string) (runReport: TestRunReport) : RunSuites list =
    (Option.toList runReport.RunId) @ runReport.CheckRuns
    |> List.distinct
    |> List.map (fun id ->
        { RunId = Some id
          Suites = suiteVerdicts repoRoot (Some id) })

/// Turn what a transport observed just BEFORE `confirm` escalated into the
/// sub-record the verdict carries.
///
/// GRADED IN `InnerLoop`, and that is the whole design. `CheckVerdict.verdict` with
/// `Confirmation` routes every non-full scope to `UnearnedScope` — a REFUSAL, not a
/// reading — so a sub-record graded that way would say "no verdict" on every single sample
/// and the comparison would never have two answers to compare. `InnerLoop` over the SAME
/// inputs is, by definition, what `check` computes: same statuses, same ledger, same
/// coverage, same scope.
///
/// Costs one directory listing of a run whose reports are already on disk, on the
/// escalating-`confirm` path only. Nothing is re-run: the reading itself was in memory.
let impactScopedRun (repoRoot: string) (runReport: TestRunReport) (inputs: CheckVerdict.CheckInputs) : ImpactScopedRun =
    { Scope = runReport.Scope
      Outcome =
        outcomeOfCheck (DaemonConfig.DaemonLog.forRepo repoRoot) (CheckVerdict.verdict CheckVerdict.InnerLoop inputs)
      FailingSuites =
        suiteVerdicts repoRoot runReport.RunId
        |> List.filter (fun s -> s.Failed > 0)
        |> List.map (fun s -> s.Project)
      // A second RUN, not arithmetic over this one: `confirm` graded it before it
      // escalated, so it carries whatever a narrower execution would have done.
      Basis = SampleBasis.Executed
      Missed = MissedFailures.NotEnumerable }

// ---------------------------------------------------------------------------
// Check-comparison rework — the PROJECTED reading.
// ---------------------------------------------------------------------------

/// What the run's red is made of once the TESTS are set aside.
///
/// The projection's hardest question. When the retained selection reaches none of the
/// failing tests, `check` would not have seen those failures — but `check` reads the same
/// ledger and the same plugin statuses as `confirm` did, so whatever ELSE is red in there
/// reddens `check` too. Answering "nothing else" turns the sample into
/// `CheckMissedFailures`; answering "something else" turns it into `Agreed`. Both are
/// claims, so the state where neither is provable gets its own case.
type NonTestRed =
    /// Nothing outside the tests is red. Remove the unreachable test failures and `check`
    /// is GREEN.
    | NoneBeyondTheTests
    /// Something outside the tests is red AND is a claim about this tree — a failing
    /// plugin that is not test-prune, or a failing diagnostic from another source.
    /// `check` is red for that reason alone.
    | AttributableBeyondTheTests
    /// The only non-test reds are ones fshw cannot attribute to the tree on disk (a
    /// vanished file, an FCS internal error). `check` over that ledger minus the tests
    /// would reach `StaleDaemonState` — NO VERDICT, exit 3 — which is neither red nor
    /// green, so the comparison has nothing to compare. Refused, never rounded either way.
    | OnlyUnattributableBeyondTheTests

module NonTestRed =
    /// Classify the run's non-test reds. `statuses` and `causes` are exactly what the
    /// verdict file records, so what this reads and what a human reads are the same
    /// entries.
    let classify (statuses: Map<string, ParsedPluginStatus>) (causes: RedCause list) : NonTestRed =
        let testPlugin = FsHotWatch.PluginActivity.TestPrunePluginName

        // THE definition of "a plugin failed", asked of every plugin but test-prune —
        // not a second copy of the status match, which is how a new failing status
        // becomes invisible to one caller and not the other.
        let otherPluginFailed =
            statuses
            |> Map.filter (fun name _ -> name <> testPlugin)
            |> CheckVerdict.CheckInputs.anyPluginFailed

        let otherCauses = causes |> List.filter (fun c -> c.Source <> testPlugin)

        if otherPluginFailed then
            AttributableBeyondTheTests
        elif otherCauses |> List.exists (fun c -> RedCauseKind.isAboutThisTree c.Kind) then
            AttributableBeyondTheTests
        elif List.isEmpty otherCauses then
            NoneBeyondTheTests
        else
            OnlyUnattributableBeyondTheTests

/// Added by the check-comparison rework. The check-scoped reading for the `confirm` that did NOT have
/// to escalate.
///
/// THE CASE THAT PRODUCED NO DATA. `confirm` sends `set-scope full` BEFORE the scan that
/// provokes the run (`Program.ensureAndQueryErrors`, `RunOnceCheck.runOnceAndVerdictWith`),
/// so in CI the run is unfiltered by construction, nothing is escalated, and the original
/// capture condition — "did `confirm` escalate?" — is false every time. Ten days of
/// confirms recorded `no-impact-scoped-run` and not one comparison.
///
/// Moving the widening after the scan is not the fix: it would either let filtered
/// evidence satisfy `confirm` or force a second execution of the whole suite. So the
/// suite runs ONCE, the impact selection is RETAINED at the moment it is widened past
/// (`TestPrunePlugin.runTestsWithImpact`), and this projects the run's own result back
/// through it.
///
/// FAIL CLOSED, in one direction, deliberately: every way of not being able to decide
/// produces an `Incomplete` outcome, which `CheckComparison.ofRun` classifies
/// `Incomparable`. An `Agreed` that compared nothing is the exact defect this record
/// exists to prevent, and it is worse than a missing sample — a missing sample is
/// countable.
let projectedImpactScopedRun
    (reading: CheckReachReading)
    (runReport: TestRunReport)
    (earned: Outcome)
    (statuses: Map<string, ParsedPluginStatus>)
    (causes: RedCause list)
    : ImpactScopedRun =
    /// No reading. The scope is `ScopeUnreadable` and the outcome `Incomplete` for the
    /// SAME reason, so whichever surface a reader lands on says the same thing.
    let refuse (reason: string) : ImpactScopedRun =
        { Scope = ScopeUnreadable reason
          Outcome = Incomplete reason
          FailingSuites = []
          Basis = SampleBasis.ProjectedFromFullRun
          Missed = MissedFailures.NotEnumerable }

    let recorded scope outcome failingSuites missed : ImpactScopedRun =
        { Scope = scope
          Outcome = outcome
          FailingSuites = failingSuites
          Basis = SampleBasis.ProjectedFromFullRun
          Missed = missed }

    match reading with
    | ReachUnavailable why -> refuse why
    | ReachRecorded report ->
        match report.RunId, runReport.RunId with
        // The projection and the verdict must be about the SAME execution. A daemon that
        // ran another suite between the settle and this read holds a projection for a run
        // this verdict is not about, and attaching it would compare two trees — the very
        // thing recording the sample in-process was supposed to stop.
        | Some projected, Some graded when projected <> graded ->
            let projectedId = projected.ToString("N")
            let gradedId = graded.ToString("N")

            refuse
                $"the retained impact selection belongs to run %s{projectedId}, and this verdict grades run \
                   %s{gradedId} — a projection through another run's selection is not a comparison"
        | None, _ -> refuse "the daemon did not say which run the retained impact selection belongs to"
        | _, None -> refuse "this verdict names no run, so there is nothing to project through the selection"
        | Some _, Some _ ->
            match report.Reach with
            | ReachUnknown why -> refuse why
            | ReachedAFailure suites ->
                // `check` would have executed a test this run saw fail, so `check` would
                // have been red. The suites are the ones its selection REACHES — not every
                // suite that failed, which is what the run already records above.
                recorded report.Scope Red suites (MissedFailures.Enumerated [])
            | NoFailuresToReach ->
                // Nothing failed anywhere, so removing what `check` would not have run
                // removes nothing: its reading is this run's own, whatever that is. An
                // `Incomplete` here is refused by `ofRun` on the earned side.
                recorded report.Scope earned [] (MissedFailures.Enumerated [])
            | ReachedNoFailure missed ->
                match earned with
                // A run whose tests failed cannot be GREEN. If it reads that way the two
                // sources disagree about the same run, and a comparison built on a
                // contradiction is not a comparison.
                | Green _ ->
                    refuse
                        "the run recorded failing tests and a green verdict at the same time — the projection will \
                         not compare two readings that contradict each other"
                | Incomplete why
                | ModelUnavailable why -> refuse why
                | Red ->
                    match NonTestRed.classify statuses causes with
                    | NoneBeyondTheTests ->
                        // `check` would have been green RELATIVE to the
                        // daemon's baseline — the same one this verdict read. With none,
                        // `check` would have refused too, and that is not a green to compare.
                        match runReport.Baseline with
                        | BaselineReading.Valid b ->
                            recorded
                                report.Scope
                                (Green(CheckVerdict.Baseline.FullSuiteRun b))
                                []
                                (MissedFailures.Enumerated missed)
                        | BaselineReading.NoTestSuite ->
                            recorded
                                report.Scope
                                (Green CheckVerdict.Baseline.NoTestSuite)
                                []
                                (MissedFailures.Enumerated missed)
                        | BaselineReading.Absent why -> refuse $"`check` would have had no full-suite baseline: %s{why}"
                        | BaselineReading.NotReported ->
                            refuse "`check` would have had no full-suite baseline: the daemon reported none"
                    | AttributableBeyondTheTests -> recorded report.Scope Red [] (MissedFailures.Enumerated missed)
                    | OnlyUnattributableBeyondTheTests ->
                        refuse
                            "with the unreachable test failures set aside, every remaining red is one fshw cannot \
                             attribute to this tree — `check` over that ledger reaches NO VERDICT, which is neither \
                             the green nor the red this sample would have to compare"

/// What a transport can OFFER for the check-vs-confirm sample. Three
/// values, because there are three situations and collapsing any two of them is how a
/// record comes to claim a comparison it never made.
type CheckScopedEvidence =
    /// `confirm` escalated: the impact-scoped run it threw away was EXECUTED and graded
    /// in-process, before the forced full suite.
    | ExecutedReading of ImpactScopedRun * CheckReachReading
    /// `confirm` did not escalate — the run its own scan provoked was already unfiltered.
    /// The reading is PROJECTED from that run through the retained impact selection.
    | ProjectedThrough of CheckReachReading
    /// Nothing is on offer: a `check` (which never escalates and never compares), or a
    /// `confirm` that aborted before it could ask.
    | NoReading

/// Turn the evidence a transport gathered into the sample the verdict records.
///
/// `earned` is what THIS verdict records — including the tree-moved-underneath downgrade
/// — because that is the answer `confirm` actually earned and so the only one worth
/// comparing with.
let comparisonOf
    (evidence: CheckScopedEvidence)
    (runReport: TestRunReport)
    (earned: Outcome)
    (statuses: Map<string, ParsedPluginStatus>)
    (causes: RedCause list)
    : CheckComparison =
    let boundRecall reading =
        match reading, runReport.RunId with
        | ReachRecorded report, Some gradedRunId when report.RunId = Some gradedRunId -> report.Recall
        | ReachRecorded report, Some gradedRunId ->
            FailureRecallNotMeasurable(
                $"check-reach recall names run %A{report.RunId}, but the graded run is %O{gradedRunId}"
            )
        | ReachRecorded _, None ->
            FailureRecallNotMeasurable "the graded run has no run id, so check-reach recall cannot be bound to it"
        | ReachUnavailable reason, _ -> FailureRecallNotMeasurable reason

    match evidence with
    | ExecutedReading(r, reading) ->
        { CheckComparison.ofRun (Some r) earned with
            FailureRecall = Some(boundRecall reading) }
    | ProjectedThrough reading ->
        let comparison =
            CheckComparison.ofRun (Some(projectedImpactScopedRun reading runReport earned statuses causes)) earned

        { comparison with
            FailureRecall = Some(boundRecall reading) }
    | NoReading -> CheckComparison.ofRun None earned

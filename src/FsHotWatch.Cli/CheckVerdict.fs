module FsHotWatch.Cli.CheckVerdict

open FsHotWatch.Cli.RunOnceOutput
open FsHotWatch.Cli.IpcParsing

// ----------------------------------------------------------------------------
// The completeness guarantee for `fshw check`.
//
// The exit code reflects not just "were failures found" but "did the daemon
// actually check every file it's responsible for". A scan that left files
// unchecked (cancellation race, retries exhausted) must NEVER read as a clean
// exit 0 for a programmatic consumer (CI/agent). Three structural guarantees:
//  1. `exitCode` is TOTAL over an explicit CheckOutcome — no wildcard branch that
//     could swallow a new case.
//  2. Coverage is a REQUIRED input to `verdict`, and `Unknown` (a missing or
//     unparseable field) is never mapped to Clean.
//  3. `failures found` short-circuits BEFORE coverage is considered at all.
// ----------------------------------------------------------------------------

/// WHY the check is running — and therefore what it is allowed to claim.
///
///   `InnerLoop` — "did my change break anything it plausibly touches?" An
///   impact-filtered run answers this well; impact filtering is a LATENCY
///   OPTIMIZATION.
///
///   `Confirmation` — "is the suite green?" That is a CORRECTNESS CLAIM, and a
///   heuristic selector may not be its sole basis unless proven sound. Ours isn't.
///
/// Enforced in the TYPE, not by convention: a check that depends on someone
/// remembering to also run an unfiltered test-rerun before merging confirms
/// nothing. So `Confirmation` demands a `FullSuite` scope as EVIDENCE and has no
/// branch that can reach `Clean` without one.
type CheckMode =
    /// The inner dev loop. Keeps impact filtering, which is what it is good at.
    | InnerLoop
    /// Confirming that the inner loop told the truth. Only a full-suite run can
    /// produce a clean verdict.
    | Confirmation

/// Whether a `confirm` may be answered by a full-suite run it did not itself launch.
///
/// A `confirm` on a tree that has not moved asks the SAME question about the SAME
/// bytes, so by default the evidence an earlier run earned answers it: the verdict
/// file's fast path (`Verdict.priorConfirmation`) or the daemon's retained full-suite
/// receipt. `confirm --fresh` asks a different question — "run the suite again, now" —
/// for callers that need the run itself (timing, tracing, a flake hunt), not only its
/// answer.
[<RequireQualifiedAccess>]
type Freshness =
    /// The default: any full-suite run over this tree is evidence, whoever launched it.
    | MayReuse
    /// `confirm --fresh`: only a run this invocation launched is evidence.
    | RequireNewRun
    /// `confirm --from-records`: only a run this invocation launched to answer from records is
    /// evidence. That run takes each project with a graded full green at its current key and
    /// runs every other project whole. Any other run may have taken a green on looser terms
    /// (`check` asks for no graded run), so it is refused though it is a full-suite one.
    | RecordedOrNewRun

/// WHY a test project's tests did not run — the question "waiting on build" answered
/// with one word for two causes that need OPPOSITE remedies.
///
///   * `ArtifactNotProduced` — the build-ordering race. The artifact is not there yet;
///     the next build produces it. "Re-run once the build settles" is correct advice.
///   * `StaleOutput` — the stale-artifact preflight refused. The artifact IS there and
///     its bytes do not match its sources, so re-running returns the identical refusal
///     and `fshw confirm` spends another full gate cycle to reach it. `dotnet build` is
///     the remedy, and for a timestamp-inverted copy only `--no-incremental` re-emits it.
///
/// Giving both one value is how the gate came to print the wrong remedy for the second:
/// the words "its build artifact was not produced" are not merely vague there, they are
/// false. So the cause is carried, not re-guessed at the terminal.
///
/// `StaleOutput` carries the deferral MESSAGES verbatim — each already names its
/// project, the file that is stale and the command that repairs it — so the top-level
/// message names every affected project without a second list to keep in step.
[<RequireQualifiedAccess>]
type BuildWait =
    /// No test project was deferred.
    | NotWaiting
    /// At least one project deferred, and none of them for stale output.
    | ArtifactNotProduced
    /// At least one deferral is the stale-artifact preflight's refusal. Dominates
    /// `ArtifactNotProduced` when a run has both: it is the more specific cause, and it
    /// is the one whose wrong remedy costs a gate cycle.
    | StaleOutput of deferrals: string list

module BuildWait =
    /// Is anything waiting on a build at all? THE predicate the verdict branches on, so
    /// a new case cannot be added without deciding this question for it.
    let isWaiting (w: BuildWait) : bool =
        match w with
        | BuildWait.NotWaiting -> false
        | BuildWait.ArtifactNotProduced
        | BuildWait.StaleOutput _ -> true

    /// The stale-output deferrals, empty when that is not the cause.
    let staleDeferrals (w: BuildWait) : string list =
        match w with
        | BuildWait.StaleOutput ds -> ds
        | BuildWait.NotWaiting
        | BuildWait.ArtifactNotProduced -> []

    /// Classify the deferral messages a run produced. ONE implementation, asked by both
    /// transports, so a socket-served check and an in-process one cannot disagree about
    /// what a defer means.
    ///
    /// Recognition is `StaleArtifactPreflight`'s own `isStaleOutputDeferral` — the
    /// module that WRITES the message also decides what one looks like, so there is no
    /// second copy of the marker to drift.
    let classify (deferralMessages: string list) : BuildWait =
        match
            deferralMessages
            |> List.filter FsHotWatch.TestPrune.StaleArtifactPreflight.isStaleOutputDeferral
        with
        | [] ->
            if List.isEmpty deferralMessages then
                BuildWait.NotWaiting
            else
                BuildWait.ArtifactNotProduced
        | stale -> BuildWait.StaleOutput stale

/// DID A TEST HOST DIE? The `BuildWait`, and deliberately its twin:
/// "the runner never finished" is the same CLASS of answer as "the runner never
/// started" — non-green because nothing was verified, and NOT a red because nothing
/// failed.
///
/// Its own type rather than a reuse of `BuildWait`, because the remedies are opposite
/// in the way that costs time. A defer settles on its own (the next build produces the
/// artifact); a host killed on a saturated box does NOT settle, and telling its reader
/// to "re-run once the build settles" sends them to wait for an event that is not
/// coming. The abort's remedy is a machine with headroom.
///
/// Carries the abort MESSAGES verbatim — each already names its project and what killed
/// it — so the terminal and `verdict.json` name every affected project from one list.
[<RequireQualifiedAccess>]
type RunnerAbort =
    /// Every runner that started also finished.
    | NoAbort
    /// At least one test host did not finish. `aborts` are the ledger messages.
    | HostDied of aborts: string list

module RunnerAbort =
    /// Did any test host die? THE predicate the verdict branches on, so a new case
    /// cannot be added without deciding this question for it.
    let isAborted (a: RunnerAbort) : bool =
        match a with
        | RunnerAbort.NoAbort -> false
        | RunnerAbort.HostDied _ -> true

    /// The abort messages, empty when nothing aborted.
    let aborts (a: RunnerAbort) : string list =
        match a with
        | RunnerAbort.NoAbort -> []
        | RunnerAbort.HostDied msgs -> msgs

    /// Classify the abort messages a run produced. ONE implementation, asked by both
    /// transports, so a socket-served check and an in-process one cannot disagree about
    /// what an abort means.
    let classify (abortMessages: string list) : RunnerAbort =
        match abortMessages with
        | [] -> RunnerAbort.NoAbort
        | msgs -> RunnerAbort.HostDied msgs

/// What a green is RELATIVE to. A `Clean` — and so a `Verdict.Green` —
/// cannot be constructed without one, which is the type-level half of "a green must
/// prove what it skipped was green too": the tests an impact-filtered run skips were
/// last executed in the baseline run, and every change or red since is owed through
/// the daemon's durable ledgers (pending queue, outstanding failures). A green with no
/// baseline is not a weaker green; it is not representable.
[<RequireQualifiedAccess>]
type Baseline =
    /// The full-suite run every skipped test was last executed in.
    | FullSuiteRun of BaselineRef
    /// The daemon runs no tests at all: nothing is skipped, so nothing is baselined.
    /// Only reachable from the positive "no `test-scope` command" reading — never from
    /// a fault, a `running` reply, or an older daemon.
    | NoTestSuite

module Baseline =
    let describe (b: Baseline) : string =
        match b with
        | Baseline.FullSuiteRun r ->
            let runId = r.RunId.ToString("N")
            let earnedAt = r.EarnedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            $"relative to full-suite run %s{runId} (%s{earnedAt}, %d{r.Projects} project(s))"
        | Baseline.NoTestSuite -> "no test suite is configured, so nothing was skipped"

/// What an incomplete check could not verify.
[<RequireQualifiedAccess>]
type Unverified =
    /// These files could not be checked.
    | Files of FsHotWatch.UncheckedFiles
    /// Coverage could not be confirmed, so no count is known.
    | Unconfirmed

module Unverified =
    /// THE sentence for it, on every surface.
    let describe (unverified: Unverified) : string =
        match unverified with
        | Unverified.Files files -> FsHotWatch.UncheckedFiles.describe files
        | Unverified.Unconfirmed -> "coverage could not be confirmed"

/// The decided outcome of a `check`, in one-to-one correspondence with an exit
/// code. `Incomplete` says what could not be verified, for reporting.
[<RequireQualifiedAccess>]
type CheckOutcome =
    /// Complete coverage and no failures — relative to `baseline`.
    | Clean of baseline: Baseline
    /// No failures, complete coverage, an acceptable scope — and NO
    /// full-suite baseline for the skipped tests to be green relative to: none has
    /// been earned on this ledger, `tests.projects` grew since, or the daemon did not
    /// say. Nothing is claimed broken and nothing is claimed sound: NO VERDICT, exit 3,
    /// beside `UnearnedScope`, which is the same refusal for the same reason one level
    /// down (that one says "the run was too narrow"; this says "and nothing vouches for
    /// what it left out"). `reason` is the daemon's own words.
    | NoBaseline of reason: string
    /// Failures found (regardless of coverage — failures short-circuit).
    | FailuresFound
    /// No failures, but completeness could not be achieved.
    | Incomplete of unverified: Unverified
    /// No failures — but a test project was WAITING ON BUILD, so its tests did not
    /// run. Nothing was verified, so this is NON-green; nothing FAILED, so it is
    /// not a red. A distinct exit-2 outcome (like `Incomplete`) with its own
    /// verdict-file reason, so a deploy preflight reads "could not complete —
    /// retry", never "tests failed". A real failure alongside a defer still
    /// short-circuits to `FailuresFound` (failures are checked first).
    ///
    /// Carries the STALE-OUTPUT deferrals (empty for the build-ordering race), because
    /// the two causes have opposite remedies and every surface that explains this
    /// outcome — both terminals and the verdict file — must be able to tell them apart.
    | WaitingOnBuild of staleOutput: string list
    /// No failures — but a test HOST DIED mid-run, so its tests did not finish.
    ///
    /// The case this outcome exists for. A killed host used to arrive here as
    /// `FailuresFound`: its `TestsErrored` result was counted among the failures, the
    /// exit code said 1, `verdict.json` said `red`, and the console listed the runner's
    /// half-written transcript under "N test(s) failed". Every one of those surfaces
    /// asserted a definite negative about code that had not been tested at all — which
    /// is the fail-open degrade inverted, and more expensive, because a red is
    /// investigated where a green is merely trusted.
    ///
    /// So it is its OWN exit-2 outcome beside `WaitingOnBuild`: nothing was verified
    /// (never green), nothing failed (never red), and the reason names what killed the
    /// host. A real failure alongside an abort still short-circuits to `FailuresFound`
    /// — failures are checked first, so this can never launder a red.
    | RunnerAborted of aborts: string list
    /// A CONFIRMATION run whose tests did not cover the whole suite. Nothing failed —
    /// but the run did not produce the evidence a merge verdict is made of, so there
    /// is no verdict to give. Distinct from `FailuresFound` (nothing is known to be
    /// broken) and from `Clean` (nothing is known to be sound, either): the run is
    /// owed work it did not discharge. Unreachable in `InnerLoop`, by construction.
    | UnearnedScope of TestScope
    /// EVERY failing diagnostic was one the daemon cannot attribute to the tree on
    /// disk, and no plugin failed — stale daemon state failing in the RED direction.
    ///
    /// A red is a claim: "something in THIS tree is wrong." A ledger full of FCS
    /// faults (an internal error, or a check that called a type incompatible with
    /// itself) or of diagnostics against files that are
    /// no longer on disk supports no such claim — and reporting it as exit 1 sends the
    /// reader to look for a defect that is not there. It cost one agent ~40 minutes,
    /// and the incident that taught the opposite lesson (a cached build hiding a REAL
    /// error) looked identical from the outside, so no guidance can separate them.
    ///
    /// So the tool stops picking a side: NO VERDICT (exit 3), same as an unearned
    /// scope. Nothing is claimed broken and nothing is claimed sound, the gate still
    /// refuses, and — the part that closes the loop — the output names the remedy. The
    /// daemon has already re-checked the suspect answers once for this tree before grading
    /// (`SuspectRecheck`), keeping the test evidence it holds; what reaches this outcome
    /// survived that, and `fshw stop` is what clears it.
    ///
    /// Never reached while any plugin failed or any diagnostic IS attributable: a
    /// single real red outranks any amount of stale noise beside it.
    | StaleDaemonState of unattributable: int
    /// The daemon SETTLED — it built, it ran the suite, it committed
    /// its evidence — and this client then failed before it could receive that run's
    /// result and publish a verdict from it.
    ///
    /// Its own outcome, and its own exit code, because it is the opposite of every
    /// other non-green here in the one respect a caller acts on: the work was DONE.
    /// A refusal, a wedge and a defer all say "nothing was verified, spend the time";
    /// this says "the time was already spent, and the answer was dropped on the floor
    /// on the way back". A retry loop that cannot tell them apart re-runs a
    /// twenty-minute suite to re-derive an answer that already exists on disk, which
    /// is exactly what happened seven times over before this case existed.
    ///
    /// It is NOT a verdict about the code: nothing here says the run was green or red,
    /// only that it finished and its result did not arrive. `reason` names the fault
    /// that ate it.
    | ResultUnreceived of reason: string
    /// No failures — and NO AVAILABLE PROJECT MODEL behind the reading:
    /// the daemon was re-discovering its projects, discovery never completed, a stage of
    /// it produced nothing, or the reply did not say.
    ///
    /// The incident: a scan raced a re-discovery, analysed a graph with ZERO projects,
    /// selected nothing, and reported NO TESTS RAN over a tree nothing had been checked
    /// against. An empty impact set on a model that was never there is not a finding; it
    /// is a failure to observe. So it is its own outcome, distinct from every "nothing to
    /// run" answer a HEALTHY model gives — the reader's action differs ("wait for the
    /// model" vs "nothing needed doing"), and one value for both is how the first
    /// borrowed the second's meaning.
    ///
    /// Never green (nothing was verified), never red (nothing failed). A real failure
    /// beside it still short-circuits to `FailuresFound`: a crashed plugin or an
    /// attributable diagnostic is a claim about the tree whatever the model is doing.
    ///
    /// Carries the reading, which is never `Available` here — `verdict` is the only
    /// constructor and gates on `ProjectModelReading.available`.
    | ModelUnavailable of IpcParsing.ProjectModelReading
    /// `confirm --fresh` was asked to launch a new full-suite run, and the run it graded
    /// is not one this invocation launched: the forced run was refused, faulted, or
    /// never reported back, and only an earlier run's evidence remained.
    ///
    /// That evidence may well be a sound green for this tree, and a plain `confirm`
    /// would accept it. `--fresh` promised a new run, and a green that silently came
    /// from an old one would corrupt exactly the measurements `--fresh` exists for. So
    /// NO VERDICT, exit 3, the class of `UnearnedScope`: nothing failed, and the
    /// evidence asked for was not produced. `reason` names the run that was graded.
    | NoNewRun of reason: string

/// Total exit-code mapping. Exhaustive over every CheckOutcome case — adding a
/// new case is a compile error here, so a new state can never silently fall
/// through to a default exit code.
let exitCode (outcome: CheckOutcome) : int =
    match outcome with
    | CheckOutcome.Clean _ -> 0
    | CheckOutcome.FailuresFound -> 1
    | CheckOutcome.Incomplete _ -> 2
    // "Waiting on build" is the same class of answer as `Incomplete`: the run
    // could not be completed, not that it failed. Same exit 2.
    | CheckOutcome.WaitingOnBuild _ -> 2
    // A dead test host is the same class of answer again — "could not complete", not
    // "failed". Exit 2, NEVER the 1 it used to return.
    | CheckOutcome.RunnerAborted _ -> 2
    | CheckOutcome.UnearnedScope _ -> 3
    // No verdict, for the unearned-scope reason: what ran passed, and
    // nothing vouches for what did not run.
    | CheckOutcome.NoBaseline _ -> 3
    // Same exit code as an unearned scope, and for the same reason: the run produced
    // no verdict. "I cannot tell" is not a pass and it is not a failure.
    | CheckOutcome.StaleDaemonState _ -> 3
    // 7, and deliberately outside the 0-3 band `fshw verdict` re-uses: a caller reading
    // 0/1/2/3 is reading a claim ABOUT THE CODE, and this makes none. It continues the
    // codes that describe the ANSWER's availability rather than its content — 4 stale,
    // 5 absent, 6 in flight — with the case those three have no room for: the run
    // finished and its result never reached the process that publishes verdicts.
    | CheckOutcome.ResultUnreceived _ -> 7
    // "Could not complete — retry", the `WaitingOnBuild` class: nothing
    // was verified, nothing failed, and the ordinary cause (a re-discovery in flight)
    // settles on its own.
    | CheckOutcome.ModelUnavailable _ -> 2
    // No verdict: what was asked for (a new run) was not produced — exit 3, beside
    // `UnearnedScope`.
    | CheckOutcome.NoNewRun _ -> 3

/// EVERYTHING a verdict is computed from. ONE record, both transports.
///
/// The two transports differ ONLY in how they observe the daemon — a socket or an
/// in-process host — and may not differ in what they DECIDE. So they hand over
/// observations, the disjunction (crashed plugin OR failing ledger) is computed once
/// here, and a transport that forgets a term fails to compile rather than going green.
type CheckInputs =
    {
        /// Per-plugin status, as the transport observed it. A plugin in here can be
        /// failing WITHOUT having written a single diagnostic — which is precisely
        /// why this is a field and not something the caller was trusted to fold in.
        PluginStatuses: Map<string, ParsedPluginStatus>
        /// Failing entries in the diagnostic ledger. Whether warnings count is
        /// resolved by the transport (`--no-warn-fail`), because only it knows.
        FailingDiagnostics: int
        /// How many of `FailingDiagnostics` are NOT claims about the tree on disk —
        /// `Verdict.RedCauseKind` says which two cases qualify and why each is decidable.
        /// A SUBSET, always: `UnattributableDiagnostics <= FailingDiagnostics`.
        ///
        /// A separate term rather than a filtered count, because the two questions are
        /// different: `FailingDiagnostics > 0` still means "the ledger is not clean"
        /// (which denies a green), while this one decides whether the run may claim the
        /// tree is BROKEN. Both transports compute it from the same traversal that
        /// produces `redCauses`, so the number that decides the exit code and the reasons
        /// the verdict file records cannot disagree.
        UnattributableDiagnostics: int
        /// Is a test project WAITING ON BUILD — deferred so its tests did not run —
        /// and if so, WHY? Non-green (nothing verified) but NOT a failure. A distinct
        /// term, not folded into `FailingDiagnostics`, so the verdict can route it to
        /// `WaitingOnBuild`/exit 2 instead of a red.
        ///
        /// A `BuildWait` rather than a bool: the two causes need opposite remedies and
        /// a bool cannot carry which one this run has, so the terminal was left to
        /// assert a cause it did not know. Both transports classify it the same way
        /// (`BuildWait.classify` over the `Deferred`-severity ledger messages); a
        /// transport that forgets it fails to compile.
        WaitingOnBuild: BuildWait
        /// Did a test host DIE mid-run — killed, so its tests did not finish — and if
        /// so, with what diagnosis? Non-green (nothing verified) but NOT a failure.
        ///
        /// A distinct term for the same reason `WaitingOnBuild` is one, and enforced the
        /// same way: it is NOT folded into `FailingDiagnostics`, so the verdict can route
        /// it to `RunnerAborted`/exit 2 instead of a red, and a transport that forgets to
        /// supply it fails to compile rather than quietly reporting the old exit 1.
        RunnerAborted: RunnerAbort
        /// Did the run actually check every file it is responsible for? `Unknown` is
        /// never `Complete`.
        Coverage: Coverage
        /// What the tests that ran actually COVERED. `ScopeUnknown` is never full-suite.
        Scope: TestScope
        /// What the daemon said its greens are relative to. `NotReported`
        /// is never a baseline, exactly as `Coverage.Unknown` is never `Complete`. A
        /// transport that forgets it fails to compile.
        Baseline: BaselineReading
        /// The project model the other inputs were computed against, read
        /// in the SAME observation. Only `Available` can support a green; a transport that
        /// forgets it fails to compile rather than grading an empty model as healthy.
        ProjectModel: IpcParsing.ProjectModelReading
    }

module CheckInputs =
    /// Did any plugin reach a FAILING status?
    ///
    /// THE definition, and both transports ask it rather than each deciding for
    /// themselves. `StatusView.Unreadable` counts: a status this build cannot read is
    /// not a passing status (see `IpcParsing.parseTaggedStatus`), and rounding it down
    /// to idle is how a plugin disappears from the verdict entirely.
    let anyPluginFailed (statuses: Map<string, ParsedPluginStatus>) : bool =
        statuses
        |> Map.exists (fun _ parsed ->
            match parsed.Status with
            | StatusView.Failed _
            | StatusView.Unreadable _ -> true
            | StatusView.Idle
            | StatusView.Running _
            | StatusView.Completed _ -> false)

    /// THE definition of "this run found real problems" — BOTH terms, in ONE place.
    /// A crashed plugin is a failure even with a spotless ledger; a failing ledger is a
    /// failure even with every plugin green.
    let foundProblems (statuses: Map<string, ParsedPluginStatus>) (failingDiagnostics: int) : bool =
        anyPluginFailed statuses || failingDiagnostics > 0

    /// Does this check have failures? The `hasFailures` half of the verdict.
    let hasFailures (inputs: CheckInputs) : bool =
        foundProblems inputs.PluginStatuses inputs.FailingDiagnostics

    /// Are the run's failures ENTIRELY things it cannot attribute to this tree?
    ///
    /// Deliberately conjunctive and deliberately strict. A failing plugin is always a
    /// claim about this tree, so one of those defeats it outright; so does a single
    /// attributable diagnostic. It answers `false` on a clean ledger — "nothing failed"
    /// is not "everything that failed was noise", and a green must never route here.
    let onlyUnattributableFailures (inputs: CheckInputs) : bool =
        not (anyPluginFailed inputs.PluginStatuses)
        && inputs.FailingDiagnostics > 0
        && inputs.UnattributableDiagnostics >= inputs.FailingDiagnostics

/// Pure verdict from (mode, inputs). Every input is REQUIRED, which is what makes "a
/// merge verdict produced from a filtered run" (or from a crashed plugin)
/// unrepresentable rather than merely discouraged.
///
/// Precedence: failures short-circuit, whatever the scope. Then completeness. Then — in
/// `Confirmation` only — scope, where `FullSuite` is the ONLY scope that can reach
/// `Clean`; everything else, including a daemon that simply didn't answer, lands on
/// `UnearnedScope`.
///
/// `InnerLoop` ignores the DEGREE of scope — an impact-filtered green is the answer it
/// wants, and a fast loop that demanded the whole suite would defeat the point. It does
/// NOT ignore the two evidence questions: `NoTestsRun` ("we tested nothing") and
/// `ScopeUnreadable` ("we could not find out whether we tested anything") are refused in
/// both modes.
///
/// ONE SETTLED READ IS THE ANSWER: there is no convergence loop around this function. The
/// caller reads after settling, and settling means the host owns no work and holds evidence
/// for the current project model, so a later read that differs describes a different tree,
/// not a better view of this one. `Incomplete` is the answer, not a cue to read again.
let verdict (mode: CheckMode) (inputs: CheckInputs) : CheckOutcome =
    let coverage = inputs.Coverage
    let testScope = inputs.Scope

    // Checked BEFORE `FailuresFound` and nowhere else, because it is a
    // REFINEMENT of it: this branch is only reachable when the run does have failures,
    // and it asks the narrower question the red never asked — are any of them about this
    // tree? A `false` here falls straight through to the red, so the ONLY way to leave
    // `FailuresFound` is to prove every failure unattributable.
    if CheckInputs.onlyUnattributableFailures inputs then
        CheckOutcome.StaleDaemonState inputs.UnattributableDiagnostics
    elif CheckInputs.hasFailures inputs then
        CheckOutcome.FailuresFound
    elif RunnerAbort.isAborted inputs.RunnerAborted then
        // No real failure, but a test host was KILLED mid-run, so its
        // tests did not finish. Non-green, but "could not complete", never a red.
        //
        // Checked AFTER failures — a genuine failure alongside an abort is still a red,
        // and that ordering is what stops this from laundering one. Checked BEFORE
        // `WaitingOnBuild` because when a run has both, the abort is the fact that
        // explains the other: a box that killed a test host is a box that also lost a
        // build race, and "re-run once the build settles" is advice that never arrives
        // for a machine that is simply out of CPU.
        CheckOutcome.RunnerAborted(RunnerAbort.aborts inputs.RunnerAborted)
    elif (IpcParsing.ProjectModelReading.available inputs.ProjectModel).IsNone then
        // No real failure, and the reading was taken against a project
        // model that was not available. Everything below — build waits, coverage, scope,
        // baseline — is computed against that model, so none of it can be believed:
        // zero projects registered makes coverage vacuously complete and the impact set
        // vacuously empty. Checked BEFORE all of them for that reason, and AFTER
        // failures and aborts, which are claims that stand on their own evidence.
        CheckOutcome.ModelUnavailable inputs.ProjectModel
    elif BuildWait.isWaiting inputs.WaitingOnBuild then
        // No real failure, but a project's tests DID NOT RUN because its build
        // artifact wasn't ready. Non-green, but "could not complete", never a red.
        // Checked AFTER failures (a genuine failure alongside a defer is still a
        // red) and BEFORE coverage/scope (this answer is more specific than "some
        // files unchecked" or "scope not full"): the run's incompleteness has a
        // known, nameable cause.
        CheckOutcome.WaitingOnBuild(BuildWait.staleDeferrals inputs.WaitingOnBuild)
    else
        // The only door to `Clean`: every arm below that used to be
        // `Clean` goes through here, so a green without a baseline has no constructor
        // to be minted from. `Absent` carries the daemon's reason; `NotReported` gets
        // this build's, because the daemon said nothing.
        let clean () =
            match inputs.Baseline with
            | BaselineReading.Valid baseline -> CheckOutcome.Clean(Baseline.FullSuiteRun baseline)
            | BaselineReading.NoTestSuite -> CheckOutcome.Clean Baseline.NoTestSuite
            | BaselineReading.Absent reason -> CheckOutcome.NoBaseline reason
            | BaselineReading.NotReported ->
                CheckOutcome.NoBaseline
                    "the daemon did not report a full-suite baseline — a daemon older than this CLI, or a reading \
                     taken before one was asked — so nothing vouches for the tests this run skipped"

        match coverage with
        | Complete ->
            // Matched as a PAIR (not a nested `match testScope` per mode), so every
            // (mode, scope) combination is enumerated by the compiler in ONE place and a
            // new scope case is a single edit rather than two lists to keep in step.
            match mode, testScope with
            // NO TESTS RAN — in EITHER mode.
            //
            // `NoTestsRun` does not mean "impact analysis selected nothing this
            // time"; it means the daemon holds NO TEST EVIDENCE AT ALL — no run has
            // completed in this session, or the one that did executed zero tests
            // ("0 passed, 0 failed in 0 projects"). A `check` that goes green on that
            // is the vacuous green in its purest form: nothing was verified, and the
            // exit code said everything was fine.
            //
            // It is not a scope question ("did we test enough?") but an evidence
            // question ("did we test AT ALL?"), so unlike `ImpactFiltered` it is
            // refused in the inner loop too. The inner loop is allowed to test LESS;
            // it is not allowed to test NOTHING and call it green.
            | _, NoTestsRun _ -> CheckOutcome.UnearnedScope testScope
            // THE SCOPE COULD NOT BE READ — in EITHER mode.
            //
            // Not "the daemon reported no scope" (that is `ScopeUnknown`, below, and it
            // is a legitimate everyday answer from a repo with no test projects). This
            // is "we asked what ran and the answer faulted": the command threw, the
            // transport dropped, the reply was a shape this build cannot read.
            //
            // A read that faulted tells us NOTHING about what ran, and in particular does
            // not rule out `NoTestsRun` — the state the arm above exists to refuse. Give
            // the two one value and any fault on the read path converts an exit 3 into an
            // exit 0. Same principle as the unreadable ledger: a MISSING
            // reading may not be treated as a GOOD one. So it is refused wherever
            // `NoTestsRun` is, which is everywhere.
            | _, ScopeUnreadable _ -> CheckOutcome.UnearnedScope testScope
            // The inner loop keeps impact filtering, which is what it is good at.
            // `ScopeUnknown` is tolerated here — a repo with no test-prune plugin
            // configured has no tests to run, and punishing it would be nonsense.
            | InnerLoop, (FullSuite _ | ImpactFiltered _ | ScopeUnknown) -> clean ()
            // `confirm` demands the full suite and accepts nothing narrower.
            | Confirmation, FullSuite _ -> clean ()
            | Confirmation, (ImpactFiltered _ | ScopeUnknown) -> CheckOutcome.UnearnedScope testScope
        | Incomplete files -> CheckOutcome.Incomplete(Unverified.Files files)
        | Unknown -> CheckOutcome.Incomplete Unverified.Unconfirmed

/// Must `confirm` go and PRODUCE the evidence it is about to demand?
///
/// Setting full-suite scope makes the next run unfiltered; it does not make a run
/// HAPPEN. So a `confirm` asked "may I merge this?" on a tree whose suite has not run —
/// a fresh CI checkout, or a warm daemon whose impact DB says nothing changed — would
/// refuse for want of evidence while offering no way to produce any. So `confirm` RUNS
/// the suite it demands, and only then judges it.
///
/// Deliberately expressed as the exact negation of what `verdict` will accept: this
/// says "go and earn a `FullSuite`", `verdict` says "only a `FullSuite` may pass". Two
/// readings of ONE rule (`TestScope.isFullSuite`). If they could drift, `confirm` could
/// force a run it then refused — endless work — or, far worse, skip the run and accept
/// what it never asked for.
///
/// `InnerLoop` never forces: an impact-filtered green IS the answer it wants, and a
/// fast loop that secretly runs the whole suite is not a fast loop.
let confirmNeedsFullRun (mode: CheckMode) (scope: TestScope) : bool =
    match mode with
    | InnerLoop -> false
    | Confirmation -> not (TestScope.isFullSuite scope)

/// Is the run a reading names one this `confirm` may grade? `launchedHere`: this invocation
/// launched it. `scope`: what it covered, and why it covered every project.
let answers (freshness: Freshness) (launchedHere: bool) (scope: TestScope) : bool =
    match freshness, scope with
    | Freshness.MayReuse, _ -> true
    // Another confirm's run that finished while this one waited may hold projects taken from
    // records, which `--fresh` never accepts.
    | Freshness.RequireNewRun, FullSuite(_, Some FsHotWatch.TestPrune.FullSuiteCause.RecordsRequested) -> false
    | Freshness.RequireNewRun, _ -> launchedHere
    | Freshness.RecordedOrNewRun, FullSuite(_, Some FsHotWatch.TestPrune.FullSuiteCause.RecordsRequested) ->
        launchedHere
    | Freshness.RecordedOrNewRun, _ -> false

/// Must `confirm` launch a run even though the settled reading may already be a
/// full-suite one? Only when it does not take any full-suite run (`--fresh`,
/// `--from-records`), and only when the run that reading names does not answer it
/// (`answers`) — a cold daemon whose scan already ran the suite for this `confirm` has
/// nothing left to launch.
///
/// `confirmNeedsFullRun` decides whether the SCOPE is earned; this decides whether the
/// RUN is new. The two are independent and a `confirm` escalates when either says so.
let confirmNeedsNewRun (mode: CheckMode) (freshness: Freshness) (answered: bool) : bool =
    match mode, freshness with
    | InnerLoop, _
    | Confirmation, Freshness.MayReuse -> false
    | Confirmation, (Freshness.RequireNewRun | Freshness.RecordedOrNewRun) -> not answered

/// Hold a `--fresh` or `--from-records` green to its promise: a `Clean` graded from a run
/// that does not answer it (`answers`) becomes `NoNewRun`. Every other outcome passes
/// through untouched — a red or a refusal is already no green, and must keep its own reason.
let requireNewRun (freshness: Freshness) (answered: bool) (gradedRun: string) (outcome: CheckOutcome) : CheckOutcome =
    match freshness, outcome with
    | Freshness.RecordedOrNewRun, CheckOutcome.Clean _ when not answered ->
        CheckOutcome.NoNewRun
            $"the run graded was %s{gradedRun}, which this `confirm --from-records` did not launch to answer from records"
    | Freshness.RequireNewRun, CheckOutcome.Clean _ when not answered ->
        CheckOutcome.NoNewRun $"the run graded was %s{gradedRun}, which this `confirm --fresh` did not launch"
    | _ -> outcome

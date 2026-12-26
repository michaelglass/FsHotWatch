/// An impact run, launched and executed over the stages in ImpactLaunch, with the aborted lifecycle when it throws.
module FsHotWatch.TestPrune.ImpactRun

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open System.Xml.Linq
open FSharp.Compiler.Diagnostics
open FsHotWatch.Events
open FsHotWatch
open FsHotWatch.FcsSuppression
open FsHotWatch.Logging
open FsHotWatch.ProcessHelper
open FsHotWatch.PluginActivity
open FsHotWatch.PluginFramework
open FsHotWatch.StringHelpers
open TestPrune.AstAnalyzer
open TestPrune.Coverage
open TestPrune.Database
open TestPrune.Domain
open TestPrune.Extensions
open TestPrune.ImpactAnalysis
open TestPrune.SymbolDiff
open FsHotWatch.TestPrune.CoverageArtifacts
open FsHotWatch.TestPrune.CoverageIngest
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.RuntimeCoverageSelection
open FsHotWatch.TestPrune.InputTrees
open FsHotWatch.TestPrune.EvidenceReceipts
open FsHotWatch.TestPrune.PluginState
open FsHotWatch.TestPrune.RunLaunch
open FsHotWatch.TestPrune.ExternalInputs
open FsHotWatch.TestPrune.RunResults
open FsHotWatch.TestPrune.ReceiptTransitions
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.OutstandingFailures
open FsHotWatch.TestPrune.TestFilters
open FsHotWatch.TestPrune.FailureReports
open FsHotWatch.TestPrune.RunnerArgs
open FsHotWatch.TestPrune.TestReports
open FsHotWatch.TestPrune.PluginQueries
open FsHotWatch.TestPrune.PluginCommands
open FsHotWatch.TestPrune.IndexMaintenance
open FsHotWatch.TestPrune.RunSupport
open FsHotWatch.TestPrune.ProjectLaunch
open FsHotWatch.TestPrune.RunGroups
open FsHotWatch.TestPrune.RunExecution
open FsHotWatch.TestPrune.AffectedSelection
open FsHotWatch.TestPrune.ImpactLaunch

let internal runTestsWithImpactWith
    (env: RunEnv)
    (ctx: PluginCtx<TestPruneMsg>)
    (configs: TestConfig list)
    // The four fields a run reads — NOT the state record. The async this
    // returns outlives the state generation it was launched from; see
    // `TestRunInputs`.
    (inputs: TestRunInputs)
    // `hasCachedResults` (`state.LastResults.IsSome`, computed by the caller)
    // means a run already completed THIS session — i.e. a green baseline exists
    // to be "test-equivalent" to. The zero-affected skip needs this AS WELL AS an
    // empty queue: a cold daemon with an empty queue but no prior run has no
    // baseline yet and must run the full suite once to establish one. See
    // the skip gate below.
    (hasCachedResults: bool)
    // Dependency-fanout (DependencyFanout): test projects whose dependency
    // fingerprint changed since the last build. Their tests run in FULL
    // (project-coarse), UNIONED with the symbol-precise selection — a binary
    // change the symbol diff can't see still re-runs the dependent tests.
    // Empty in the common case (no dependency change), so ordinary
    // source-symbol edits keep their precise, minimal selection.
    (fanoutProjects: Set<string>)
    : Async<TestPruneMsg> =
    let repoRoot = env.Config.RepoRoot
    let configuredTestProjects = env.Config.ConfiguredTestProjects
    let launchDeadline = env.Config.LaunchDeadline
    let maxParallelProjects = env.Config.MaxParallelProjects
    let beforeRun = env.Config.BeforeRun
    let afterRun = env.Config.AfterRun
    let coveragePaths = env.Config.CoveragePaths
    let db = env.Db
    let nothingOwed = env.Debt.NothingOwed
    let awaitDiscoveryBeforeLaunch = env.Launch.AwaitDiscovery
    let compileInputsOf = env.Launch.CompileInputsOf
    let coverageIngestFailed = env.Launch.CoverageIngestFailed
    let logLaunch = env.Launch.LogLaunch
    let priceSelection = env.Launch.PriceSelection
    let observeModelGeneration = env.Launch.ObserveModelGeneration
    let observeTestInputs = env.Launch.ObserveTestInputs
    let tracesFor = env.Launch.TracesFor

    async {
        do! awaitDiscoveryBeforeLaunch ctx

        // A failure a full run filed at a project's current K_P, which no run there has passed
        // since, is owed like this checkout's own reds, even when another checkout found it
        // (AUTOMATION-2211). It is launch input only: the ledger never holds it.
        let inputs =
            match env.Launch.KpFailures ctx with
            | [] -> inputs
            | fromKp ->
                Logging.info
                    "test-prune"
                    $"%d{fromKp.Length} failure(s) a full run filed at these inputs, not passed there since, are re-selected: %s{OutstandingFailure.summarize fromKp}"

                { inputs with
                    OutstandingFailures = KpFailures.merge inputs.OutstandingFailures fromKp }

        let mutable emittedStart: TestRunStarted option = None

        // The lifecycle a zero-affected skip opened by running `beforeRun` before emitting
        // its start: an aborted lifecycle closes it under the run id the hook filed under.
        let mutable skipLifecycle: TestRunStarted option = None

        let emitStarted started =
            emittedStart <- Some started
            ctx.EmitTestRunStarted started

        let fanoutProjects = undischargedFanout env ctx configs inputs fanoutProjects
        let widenings = widenLaunch env ctx configs inputs fanoutProjects
        let launchedRuntimeObligations = widenings.LaunchedRuntimeObligations
        let fullSuiteCause = widenings.FullSuiteCause
        let forceRunProjects = widenings.ForceRunProjects
        let launchedSymbols = widenings.LaunchedSymbols
        let launchedRevisions = widenings.LaunchedRevisions

        // Advance the poisoned-seed counters HERE, at the launch of
        // a test RUN, so the count means what `PoisonSeedRuns` and the warning text
        // claim. `flushAndQueryAffected` runs several times per edit-save cycle.
        if not (TestMode.skips SeedAgeing inputs.Mode) then
            env.BumpSeedAges(Set.toList launchedSymbols)

        try
            let selected = selectForLaunch env ctx configs inputs hasCachedResults widenings
            let affectedByProject = selected.AffectedByProject
            let totalClasses = selected.TotalClasses
            let alwaysOnly = selected.AlwaysOnly

            let assembled =
                assembleLaunch env ctx configs inputs hasCachedResults fanoutProjects widenings selected

            let evidencePlan = assembled.EvidencePlan
            let excludedByProject = assembled.ExcludedByProject
            let launch = assembled.Launch

            logLaunch "impact" inputs.Mode launch

            // What runtime coverage would have added, beside what static selection took:
            // nothing for the skip, `Selection` for a run.
            let logRuntimeShadow (selection: Map<string, ProjectSelection>) =
                if not (Set.isEmpty env.Config.RuntimeShadowProjects) then
                    Logging.info
                        "test-prune"
                        (RuntimeShadowLine.render launch.InputTreeHash selection launch.RuntimeShadow)

            let hasQuarantinedFailures = not (List.isEmpty inputs.OutstandingFailures)

            // Two independent routes to the degenerate zero-affected skip. Both
            // terminate as a clean green via the same lifecycle, differing from
            // "tests exist and all passed" only in that zero ran:
            //
            //  (1) Baseline-equivalent. Queue PROVABLY empty AND a session baseline
            //      exists. An empty queue means "test-equivalent to the last green
            //      run", so "0 affected tests" is a sound green. Both halves are
            //      load-bearing: a NON-empty queue with 0 affected classes (covered
            //      symbols whose tests aren't indexed yet) must run the suite rather
            //      than silent-green, and the first run of a session has no baseline
            //      to be equivalent TO, so it must run the full suite to establish
            //      one. Reads `nothingOwed`, not `Set.isEmpty` — an unreadable ledger
            //      owes an unknown debt and can never be baseline-equivalent
            //
            //  (2) Nothing-to-verify. This cycle HAD changed/queued symbols and every
            //      one proved to have no covering test (`ChangedSymbolsAllUncovered`,
            //      set by `flushAndQueryAffected` as it dropped them), so even a
            //      cold-start full suite would verify nothing about them. Sound
            //      WITHOUT a session baseline, unlike route 1, because it is gated on
            //      symbols having existed and provably lacking any test. A genuine cold
            //      start with NO pending symbols leaves the flag false, so the baseline
            //      runs. Like route 1, it is taken only with evidence of this daemon's to
            //      keep (`nothingToKeepFor`, below).
            //
            //  Route 1 also needs evidence bound to THIS tree. Test-equivalence is a
            //  claim about symbols; a receipt is a claim about bytes, and an edit the
            //  symbol diff does not see (a comment) moves the bytes. Skipping there
            //  earns nothing, so `check` could only answer "no tests ran".
            let treeUnverified =
                not (ReceiptInputTree.matches inputs.EvidenceTree launch.InputTreeHash)

            let baselineEquivalent =
                nothingOwed inputs.Debt && hasCachedResults && not treeUnverified

            // Route 2 is not taken by a launch that selects against a checkout baseline with
            // no run of this session behind it: its evidence tree is T, a tree this daemon
            // never ran, so a skip would keep no evidence of its own and `check` would never
            // be answered (AUTOMATION-1587). It runs instead, as its first launch always has.
            let nothingToVerify =
                UncoveredChanges.isAll inputs.ChangedSymbolsAllUncovered
                && not inputs.OnCheckoutBaselineOnly

            // A path that moved beside uncovered symbols owes its readers a run of its own: that
            // no test covers the symbols says nothing about it (FSHW-174).
            let nothingForced =
                totalClasses = 0
                && Set.isEmpty forceRunProjects
                && not hasQuarantinedFailures
                && not (MovedBesideSymbols.forcesARun selected.MovedBeside)

            // Either route runs no test, so it earns no evidence: its completion keeps what
            // this daemon already earned for the model, by the completion's own rule
            // (`EarnedEvidence.retainedForZeroSelection`). The verdict wait resolves only on
            // evidence for the current model, so a skip with none to keep would answer
            // `check` with nothing at all and leave it blocked to its bound, every plugin
            // terminal (FSHW-109): a restarted daemon has earned none, and what an earlier
            // one recorded is never published as its own. It runs instead, and earns some.
            // With no model observed, the wait asks for no evidence. The model a skip would
            // keep nothing for, when there is one:
            let nothingToKeepFor =
                match launch.ModelGeneration with
                | Some generation when
                    EarnedEvidence.retainedForZeroSelection
                        launch.ModelGeneration
                        (ObservedModel.inputs ctx.ProjectGraph)
                        inputs.OwnEvidence
                    |> Option.isNone
                    ->
                    Some generation
                | Some _
                | None -> None

            let skipWanted =
                nothingForced && not alwaysOnly && (baselineEquivalent || nothingToVerify)

            match nothingToKeepFor with
            | Some generation when skipWanted ->
                Logging.info
                    "test-prune"
                    $"No affected classes, but this daemon holds no test evidence of its own for project model generation %d{generation} for a skip to keep — running instead of skipping"
            | Some _
            | None -> ()

            // Either route's green must also stand on `tests.beforeRun` over this tree
            // (AUTOMATION-1835, ADR-080): the skip runs no test, so it never reaches the run
            // that is the only other place `beforeRun` executes. Route 1 holds the witness
            // of the receipt whose tree it matched; with no hook configured every skip holds
            // one. Route 2 has no tree requirement, so without a held witness it runs
            // `beforeRun` first, under the skip's own run id, and skips only when the hook
            // passed and left a tree the symbol diff still describes. A failing hook throws
            // to the aborted lifecycle below, which closes the skip's lifecycle.
            let skipGround =
                if skipWanted && nothingToKeepFor.IsNone then
                    let started: TestRunStarted =
                        { RunId = Guid.NewGuid()
                          StartedAt = DateTime.UtcNow
                          Origin = TestRunOrigin.Launched }

                    match BeforeRunWitness.held beforeRun inputs.EvidenceWitness launch.InputTree with
                    | Some witnessed -> Some(started, witnessed)
                    | None when nothingToVerify ->
                        Logging.info
                            "test-prune"
                            "Every changed symbol has no covering test, but no passing beforeRun has seen this tree — running beforeRun before deciding"

                        skipLifecycle <- Some started

                        match
                            BeforeRunWitness.settle
                                beforeRun
                                started.RunId
                                (HookStep.asSubtasks ctx.StartSubtask ctx.EndSubtask)
                                (compileInputsOf ctx)
                                launch.InputTree
                                (fun () -> ReceiptInputTree.readTree repoRoot)
                        with
                        | Settlement.Settled witnessed -> Some(started, witnessed)
                        | Settlement.Unsettled _ ->
                            skipLifecycle <- None

                            Logging.info
                                "test-prune"
                                "beforeRun moved a compile input, so the symbol diff no longer describes the tree — running instead of skipping"

                            None
                    | None ->
                        Logging.info
                            "test-prune"
                            "No affected classes, but no passing beforeRun is held for this tree — running instead of skipping"

                        None
                else
                    None

            match skipGround with
            | Some(started, witnessed) ->
                logRuntimeShadow Map.empty
                return! zeroAffectedSkip emitStarted inputs launch nothingToVerify started witnessed
            | None ->
                let launch = priceSelection launch
                logRuntimeShadow launch.Selection

                // `"runtime/record-static"` (ADR-070): what this run's record needs, captured
                // before any test runs. Nothing reads it but the filing once the run is over.
                let fileStaticRecord =
                    StaticRecordStore.prepare
                        (Logging.info "test-prune")
                        (Logging.warn "test-prune")
                        repoRoot
                        env.Config.StaticRecording
                        { Ran = launch.Selection
                          RuntimeOnly = selected.RuntimeOnlyProjects
                          Outstanding = selected.QuarantinedAffectedByProject
                          Always = AlwaysClasses.only configs }

                // THE SKIP ON RECORDS (ADR-067). The only refusal is that no run has
                // completed in this session: nothing is owed, the full-suite baseline
                // stands, nothing is forced. That refusal stands in for "has anything
                // verified THIS tree", which the box-wide records can answer. Asked once
                // here over the tree as it is, so a miss costs no `beforeRun`; decided
                // only from what holds once `beforeRun` has settled the tree and the
                // completion re-check has run. A skip on records is a run that launched
                // nothing, each green filed from the record that earned it.
                let onlyNoSessionBaseline =
                    nothingForced
                    && not alwaysOnly
                    && selected.NarrowedSeeds.IsNone
                    && zeroAffectedCauses inputs hasCachedResults widenings treeUnverified = [ ZeroAffectedWidening.NoSessionBaseline ]

                let runnable = configs |> List.map _.Project

                let recordsAnswer =
                    if onlyNoSessionBaseline then
                        env.Launch.EvidencePlanFor
                            ctx
                            configs
                            (fun _ -> true)
                            EvidenceTaken.AnyGreen
                            inputs.OutstandingFailures
                        |> RecordedSkip.decide runnable
                        |> Some
                    else
                        None

                let answeredByRecords =
                    match recordsAnswer with
                    | Some(Ok citations) ->
                        Logging.info
                            "test-prune"
                            $"No affected classes and no session baseline, but every runnable project holds a full-pass record at the inputs found before beforeRun \
                              (%s{RecordedSkip.Citation.describeMany citations}); settling the tree before skipping on them"

                        true
                    | Some(Error why) ->
                        Logging.info "test-prune" $"no skip on records: %s{why}"
                        false
                    | None -> false

                logLaunchSelection
                    inputs
                    hasCachedResults
                    widenings
                    selected
                    excludedByProject
                    treeUnverified
                    answeredByRecords

                let! results, started, completed, settlement, testHostStartedAt, evidenceHeld =
                    executeTests
                        db
                        (Some ctx)
                        emitStarted
                        repoRoot
                        launchDeadline
                        maxParallelProjects
                        ctx.Processes
                        (tracesFor ctx inputs.Mode)
                        launch.InputTree
                        (compileInputsOf ctx)
                        beforeRun
                        (HookStep.asSubtasks ctx.StartSubtask ctx.EndSubtask)
                        ctx.ReportProgress
                        coveragePaths
                        (coverageIngestFailed ctx)
                        afterRun
                        configuredTestProjects
                        configs
                        affectedByProject
                        excludedByProject
                        None
                        (Some evidencePlan)

                // `executeTests` emits Started before launching the host and still
                // emits per-group TestProgress live; the synchronous handler captures
                // Completed for cache replay.
                ignore results

                fileStaticRecord completed (Settlement.bound settlement |> Option.map _.Identity)

                // The skip on records holds only if every runnable project's green was
                // filed from its record over the SETTLED tree and still held at
                // completion: nothing launched. A record that did not survive `beforeRun`
                // (AUTOMATION-1510) or the re-check ran its project, and that is no skip.
                let zeroSelection =
                    if not answeredByRecords then
                        launch.ZeroSelection
                    else
                        match RecordedSkip.settle runnable evidenceHeld with
                        | Ok citations ->
                            Logging.info
                                "test-prune"
                                $"Zero-affected skip with no session baseline: every runnable project holds a full-pass \
                                  record at the settled inputs, nothing launched — %s{RecordedSkip.Citation.describeMany citations}"

                            ZeroSelection.AlreadyVerified
                        | Error ran ->
                            let names = String.concat ", " ran

                            Logging.info
                                "test-prune"
                                $"no skip on records: at the settled tree (after beforeRun and the completion re-check) \
                                  %d{ran.Length} project(s) held no record and ran: %s{names}"

                            launch.ZeroSelection

                return
                    TestsFinished(
                        started,
                        completed,
                        { launch with
                            InputTree = Settlement.bound settlement
                            BeforeRun = Settlement.witness settlement
                            TestHostStartedAt = Some testHostStartedAt
                            Reused = evidenceHeld
                            ZeroSelection = zeroSelection }
                    )
        with ex ->
            Logging.error "test-prune" $"runTests failed: %s{ex.Message}"

            // Build an Aborted lifecycle so subscribers see a coherent end
            // to this run rather than hanging at TestRunStarted.
            let started, completed =
                abortedRunLifecycle (emittedStart |> Option.orElse skipLifecycle) (abortReasonOf ex)

            if emittedStart.IsNone then
                emitStarted started

            // launch carries the queue snapshot this aborted run was
            // launched against; the TestsFinished handler commits NOTHING
            // for an Aborted outcome, so those symbols stay queued. Rebuilt
            // from `launchedSymbols` here (rather than the in-try `launch`,
            // which may not exist if the per-symbol coverage query itself
            // threw) with an empty covering map — an Aborted run commits
            // nothing, so the covering map is never consulted on this path.
            // The empty SELECTION says the same thing about the ledger: an
            // aborted run executed nothing, so it clears nothing.
            let launch =
                { InputTree = None
                  BeforeRun = None
                  ModelGeneration = observeModelGeneration ctx
                  ProjectInputs = observeTestInputs ctx
                  Symbols = launchedSymbols
                  SymbolRevisions = launchedRevisions
                  ChangedFiles = inputs.ChangedFiles
                  TestHostStartedAt = None
                  CoveringProjectsBySymbol = Map.empty
                  RuntimeProjectsByFile = launchedRuntimeObligations
                  RuntimeShadow = Map.empty
                  Selection = Map.empty
                  WouldHaveRun = None
                  Reused = Map.empty
                  Seeds = inputs.Seeds
                  ZeroSelection = ZeroSelection.NotAZero
                  FullSuiteCause = fullSuiteCause
                  SelectedBy = []
                  SeedFanout = SeedFanoutReading.NoSelection
                  Price = None
                  TraceShadow = None }

            return TestsFinished(started, completed, launch)
    }

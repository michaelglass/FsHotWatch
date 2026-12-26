/// Run scope: a run may clear only what it covered, the report evidence
/// that says what a run actually executed, and the stale-artifact preflight that settles
/// the ORDER in which staleness is asked about.
///
/// Split out of `TestPrunePluginTests`; shared harness in `TestPrunePluginTestSupport`.
module FsHotWatch.Tests.TestPruneRunScopeTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Xunit
open Swensen.Unquote
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open FsHotWatch.CheckPipeline
open FsHotWatch.Events
open FsHotWatch.Plugin
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.ProjectLaunch
open FsHotWatch.TestPrune.RunGroups
open FsHotWatch.TestPrune.RunExecution
open FsHotWatch.TestPrune.RunSupport
open FsHotWatch.TestPrune.IndexMaintenance
open FsHotWatch.TestPrune.TestReports
open FsHotWatch.TestPrune.FailureReports
open FsHotWatch.TestPrune.TestFilters
open FsHotWatch.TestPrune.OutstandingFailures
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.ReceiptTransitions
open FsHotWatch.TestPrune.RunResults
open FsHotWatch.TestPrune.ExternalInputs
open FsHotWatch.TestPrune.RunLaunch
open FsHotWatch.TestPrune.PluginState
open FsHotWatch.TestPrune.EvidenceReceipts
open FsHotWatch.TestPrune.InputTrees
open FsHotWatch.TestPrune.RuntimeCoverageSelection
open FsHotWatch.TestPrune.PluginTypes
open TestPrune.AstAnalyzer
open TestPrune.Coverage
open TestPrune.Database
open TestPrune.SymbolDiff
open FsHotWatch.Daemon
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.TestPrune
open FsHotWatch.ProcessHelper
open FsHotWatch.Tests.TestPrunePluginTestSupport

/// `failuresOf` names the run log a project-level cause points at; these
/// tests are about severities and shapes, not the pointer, so none was saved.
let private noRunLog (_: string) : FsHotWatch.RunLog.Ref =
    FsHotWatch.RunLog.Ref.Unavailable "fixture: no run log"

/// No project wrote a CTRF report in this test.
let private noReport (_: string) = ReportedFailures.none


// =============================================================================
// a run may clear ONLY what it COVERED.
//
// Live, 2026-07-14: a full run failed one project; a queued impact-filtered re-run then
// executed a NARROWER selection, passed, and — via `ClearAllErrors` plus
// last-cycle-wins — superseded the red. The failing test never re-ran and never passed,
// yet `check` went green: "no failures reported by THIS run" read as "no failures".
//
// These drive the plugin's real `Custom(TestsFinished)` handler through a recording
// `PluginCtx` — the exact seam where the laundering happened. Both directions are pinned:
// a disjoint filtered green must NOT clear, and a COVERING filtered green MUST, or the
// fix becomes a permanent stuck-red.
// =============================================================================

let private projConfig (project: string) : TestConfig =
    { Project = project
      Command = "sh"
      Args = "-c \"exit 0\""
      Group = "default"
      Environment = []
      FilterTemplate = Some "-- --filter-class {classes}"
      ClassJoin = "|"
      TimeoutSec = None
      ReportVerificationFormat = AutoDetect
      Starvation = None
      CheckSkip = None
      NameHungTests = false
      Weight = 1.0
      AlwaysClasses = [] }

/// A `TestsFinished` for a completed run: per-project results plus the SCOPE it was
/// launched against.
let private testsFinishedEvent (results: (string * TestResult) list) (launch: TestRunLaunch) =
    let runId = Guid.NewGuid()

    let started: TestRunStarted =
        { RunId = runId
          StartedAt = DateTime.UtcNow
          Origin = TestRunOrigin.Launched }

    let completed: TestRunCompleted =
        { RunId = runId
          TotalElapsed = TimeSpan.FromSeconds 1.0
          Outcome = Normal
          Results = Map.ofList results
          Verification = RunVerification.ofResults (Map.ofList results) }

    Custom(TestsFinished(started, completed, launch))

/// The runner's own wording for a failing test, so `parseFailedTests` attributes the
/// red to the CLASS (`ProjATests`) exactly as it does in the field.
let private failedProjA =
    TestsFailed("failed FsHotWatch.Tests.ProjATests.boom (12ms)", false, TimeSpan.FromSeconds 1.0)

/// What `executeTests` records for a project impact analysis SKIPPED: a pass, marked
/// filtered, with no output and no elapsed. It proves nothing, and is the value the
/// `ClearAllErrors` path read as "ProjA is fine now".
let private impactSkipped = TestsPassed("", true, TimeSpan.Zero)

let private passed (filtered: bool) =
    TestsPassed("ok", filtered, TimeSpan.FromSeconds 1.0)

/// No per-test report evidence: the fail-closed default `RunCoverage.ofRun` reads
/// whenever a run wrote no readable, complete CTRF report. A raw `--filter` run under
/// this claims nothing.
let private noReportEvidence: Map<string, Set<string>> = Map.empty

/// Drive the plugin through a sequence of completed runs, returning the ctx recorders and
/// the final state. Starts from the handler's own `Init`, so every invariant the real
/// plugin carries in state is carried here too.
let private driveRuns
    (handler: FsHotWatch.PluginFramework.PluginHandler<TestPruneState, TestPruneMsg>)
    (runs: PluginEvent<TestPruneMsg> list)
    =
    let ctx, statuses, ledger = makeTestPruneRecordingCtx ()

    let final =
        runs
        |> List.fold (fun state ev -> handler.Update ctx state ev |> Async.RunSynchronously) handler.Init

    ctx, statuses, ledger, final

let private lastStatus (statuses: System.Collections.Generic.List<PluginStatus>) : PluginStatus =
    test <@ statuses.Count > 0 @>
    statuses.[statuses.Count - 1]

let private ledgerFilesOf
    (ledger: System.Collections.Generic.Dictionary<string, FsHotWatch.ErrorLedger.ErrorEntry list>)
    : string list =
    ledger
    |> Seq.filter (fun kv -> not kv.Value.IsEmpty)
    |> Seq.map (fun kv -> kv.Key)
    |> Seq.toList

[<Fact(Timeout = 20000)>]
let ``a DISJOINT impact-filtered green does NOT clear a failed project's red`` () =
    // The observed sequence exactly: a full run fails ProjA, then a queued
    // impact-filtered re-run selects only ProjB while ProjA is skipped and recorded as a
    // filtered pass.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

    let fullRun =
        testsFinishedEvent [ "ProjA", failedProjA; "ProjB", passed false ] (fullSuiteLaunch [ "ProjA"; "ProjB" ])

    let filteredRun =
        testsFinishedEvent
            [ "ProjA", impactSkipped; "ProjB", passed true ]
            (filteredLaunch [ "ProjB", [ "ProjBTests" ] ])

    let _ctx, statuses, ledger, final = driveRuns handler [ fullRun; filteredRun ]

    // The red survives the green that never ran it.
    test <@ final.OutstandingFailures |> List.exists (fun f -> f.Project = "ProjA") @>
    test <@ ledgerFilesOf ledger |> List.exists (fun f -> f.Contains("ProjA")) @>

    // A failing ledger entry alone would already deny `check` its exit 0, but the plugin's
    // own status must not claim a green it did not earn either.
    match lastStatus statuses with
    | PluginStatus.Failed(msg, _, _) -> test <@ msg.Contains("ProjA") @>
    | other -> Assert.Fail($"a filtered green that never ran ProjA must not produce a green terminal, got %A{other}")

// `recordRunOutcome` is the sole producer of this plugin's terminal status and decides
// purely on `TestResult.isPassed` counts. `isPassed` is TRUE for `TestsNoMatch` by design
// — per project, a filter selecting nothing is not that project's failure — so
// `failed = 0 && deferred = 0` holds and the green branch fires unless the run-level
// question is asked explicitly. It reported "N passed, 0 failed in N projects" about N
// projects that executed no test at all.
//
// A zero match in ONE project remains a pass for that project: an impact selection naming
// no class in the Integration project must not fail it. Only the run-level verdict
// changes, and only when nothing matched anywhere.
[<Fact(Timeout = 20000)>]
let ``a run where every project matched zero tests is not a green terminal status`` () =
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

    let zeroMatch = TestsNoMatch("Zero tests ran", TimeSpan.FromSeconds 1.0)

    let run =
        testsFinishedEvent [ "ProjA", zeroMatch; "ProjB", zeroMatch ] (fullSuiteLaunch [ "ProjA"; "ProjB" ])

    let _ctx, statuses, _ledger, _final = driveRuns handler [ run ]

    match lastStatus statuses with
    | PluginStatus.Completed(_, verdict) ->
        Assert.Fail(
            $"every project matched zero tests, so the run verified nothing and must not be green — got %A{verdict}"
        )
    | _ -> ()

// So the guard above cannot be satisfied by refusing greens generally.
[<Fact(Timeout = 20000)>]
let ``a run where one project matched zero tests and another really ran is still green`` () =
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

    let zeroMatch = TestsNoMatch("Zero tests ran", TimeSpan.FromSeconds 1.0)

    let run =
        testsFinishedEvent [ "ProjA", zeroMatch; "ProjB", passed true ] (fullSuiteLaunch [ "ProjA"; "ProjB" ])

    let _ctx, statuses, _ledger, _final = driveRuns handler [ run ]

    match lastStatus statuses with
    | PluginStatus.Completed _ -> ()
    | other -> Assert.Fail($"ProjB executed tests and passed, so this run IS green — got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a COVERING impact-filtered green DOES clear the red (no stuck-red)`` () =
    // The over-correction guard. A filtered run that DID execute the failing class and
    // passed it is real evidence; a check that can never go green again is not a fix, it
    // is a different bug.
    withTempDir "covering-receipt" (fun repoRoot ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullRun =
            testsFinishedEvent [ "ProjA", failedProjA; "ProjB", passed false ] (fullSuiteLaunch [ "ProjA"; "ProjB" ])

        let runId = Guid.NewGuid()
        let reportDir = Path.Combine(repoRoot, ".fshw", "test-runs", runId.ToString("N"))
        Directory.CreateDirectory(reportDir) |> ignore

        File.WriteAllText(
            Path.Combine(reportDir, "ProjA.ctrf.json"),
            """{"results":{"summary":{"tests":1,"passed":1,"failed":0,"pending":0,"skipped":0,"other":0},"tests":[{"name":"FsHotWatch.Tests.ProjATests.boom","status":"passed","duration":1}]}}"""
        )

        let started: TestRunStarted =
            { RunId = runId
              StartedAt = DateTime.UtcNow
              Origin = TestRunOrigin.Launched }

        let results = Map.ofList [ "ProjA", passed true; "ProjB", impactSkipped ]

        let completed: TestRunCompleted =
            { RunId = runId
              TotalElapsed = TimeSpan.FromSeconds 1.0
              Outcome = Normal
              Results = results
              Verification = RunVerification.ofResults results }

        let coveringRun =
            Custom(TestsFinished(started, completed, filteredLaunch [ "ProjA", [ "FsHotWatch.Tests.ProjATests" ] ]))

        let _ctx, statuses, ledger, final = driveRuns handler [ fullRun; coveringRun ]

        test <@ List.isEmpty final.OutstandingFailures @>
        test <@ List.isEmpty (ledgerFilesOf ledger) @>

        match lastStatus statuses with
        | PluginStatus.Completed _ -> ()
        | other -> Assert.Fail($"a filtered run that executed the failing class green must clear it, got %A{other}"))

[<Fact(Timeout = 20000)>]
let ``an unfiltered re-run (test-rerun) clears an outstanding red`` () =
    // The escape hatch the rule leans on: `test-rerun` runs every project UNFILTERED, so
    // it covers everything and may clear anything. Without it the rule is a wedge.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

    let fullRun =
        testsFinishedEvent [ "ProjA", failedProjA; "ProjB", passed false ] (fullSuiteLaunch [ "ProjA"; "ProjB" ])

    let rerun =
        testsFinishedEvent [ "ProjA", passed false; "ProjB", passed false ] (fullSuiteLaunch [ "ProjA"; "ProjB" ])

    let _ctx, statuses, ledger, final = driveRuns handler [ fullRun; rerun ]

    test <@ List.isEmpty final.OutstandingFailures @>
    test <@ List.isEmpty (ledgerFilesOf ledger) @>

    match lastStatus statuses with
    | PluginStatus.Completed _ -> ()
    | other -> Assert.Fail($"an unfiltered all-green re-run must clear the red, got %A{other}")

[<Fact(Timeout = 20000)>]
let ``a filtered green over a DIFFERENT class in the same project does not clear it`` () =
    // Project granularity is not enough: a run that selected ProjA but filtered to a class
    // OTHER than the failing one executed the project without executing the failure, so
    // "ProjA passed" is true of that run and says nothing about the red.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA" ]) None None None None []

    let fullRun =
        testsFinishedEvent [ "ProjA", failedProjA ] (fullSuiteLaunch [ "ProjA" ])

    let otherClassRun =
        testsFinishedEvent [ "ProjA", passed true ] (filteredLaunch [ "ProjA", [ "FsHotWatch.Tests.SomeOtherTests" ] ])

    let _ctx, statuses, _ledger, final = driveRuns handler [ fullRun; otherClassRun ]

    test
        <@
            final.OutstandingFailures
            |> List.exists (fun f -> f.Class = Some "FsHotWatch.Tests.ProjATests")
        @>

    match lastStatus statuses with
    | PluginStatus.Failed _ -> ()
    | other -> Assert.Fail($"a filtered green over a different class must not clear the red, got %A{other}")

[<Fact(Timeout = 20000)>]
let ``the zero-affected skip (0 ran, green) cannot launder an outstanding red`` () =
    // The likeliest laundering path in practice: after the failing run the next build
    // changes nothing relevant, so the skip gate completes "green, 0 ran".
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA" ]) None None None None []

    let fullRun =
        testsFinishedEvent [ "ProjA", failedProjA ] (fullSuiteLaunch [ "ProjA" ])

    // The degenerate skip lifecycle: empty results, empty selection, Normal outcome.
    let skipRun = testsFinishedEvent [] emptyLaunch

    let _ctx, statuses, ledger, final = driveRuns handler [ fullRun; skipRun ]

    test <@ final.OutstandingFailures |> List.exists (fun f -> f.Project = "ProjA") @>
    test <@ ledgerFilesOf ledger |> List.exists (fun f -> f.Contains("ProjA")) @>

    // `Failed`, specifically: the OUTSTANDING RED is what makes this one a red. A run
    // that executes nothing with NO red outstanding is non-green for a different reason
    // and in a different way — `Completed` carrying a verified-nothing verdict, which the
    // test below pins. Neither may be a green.
    match lastStatus statuses with
    | PluginStatus.Failed _ -> ()
    | other -> Assert.Fail($"a run that executed nothing must not launder an outstanding red, got %A{other}")

[<Fact(Timeout = 20000)>]
let ``a run that executed NO project records a verdict that says nothing was verified`` () =
    // The same degenerate skip lifecycle as the test above, minus the
    // outstanding red: empty results, empty selection, `Normal` outcome, nothing owed.
    // This is the state that put `✓ test-prune — 0 passed, 0 failed in 0 projects` on a
    // check that verified nothing and then (correctly) refused to certify it.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA" ]) None None None None []

    let _ctx, statuses, _ledger, _final =
        driveRuns handler [ testsFinishedEvent [] emptyLaunch ]

    match lastStatus statuses with
    | PluginStatus.Completed(_, verdict) ->
        // The STATUS stays `Completed` — nothing failed, and a `Failed` would turn
        // `check`'s honest exit 3 (NO VERDICT) into an exit 1 (failures found). The
        // VERDICT is what has to stop reading as a pass: it carries the fact as a value,
        // and the host records the run as `RunOutcome.VerifiedNothing`.
        test <@ verdict.NothingVerified = Some "0 test project(s) ran, no test executed" @>

        test
            <@
                match RunOutcome.ofCompletedVerdict verdict with
                | VerifiedNothing _ -> true
                | _ -> false
            @>
        // Never the counts line: "0 passed, 0 failed" is a pass report, and `in 0
        // projects` is the only part of it that says otherwise.
        test <@ not (verdict.Summary.Contains "0 passed") @>
    | other -> Assert.Fail($"a run that executed nothing must complete, not fail, got %A{other}")

[<Fact(Timeout = 20000)>]
let ``a run that DID execute keeps its counts verdict`` () =
    // Positive control for the test above: the same path, one project that actually ran.
    // Without this, "the verdict says nothing was verified" would pass just as well if
    // every run started claiming it.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA" ]) None None None None []

    let _ctx, statuses, _ledger, _final =
        driveRuns handler [ testsFinishedEvent [ "ProjA", passed false ] (fullSuiteLaunch [ "ProjA" ]) ]

    match lastStatus statuses with
    | PluginStatus.Completed(_, verdict) ->
        test <@ verdict.NothingVerified = None @>
        test <@ RunOutcome.ofCompletedVerdict verdict = CompletedRun @>
        test <@ verdict.Summary.Contains "1 passed, 0 failed" @>
        test <@ verdict.Summary.Contains "in 1 projects" @>
    | other -> Assert.Fail($"a run that executed and passed must complete green, got %A{other}")

[<Fact(Timeout = 20000)>]
let ``a run whose test HOST DIED completes as an ABORT, never as "N failed"`` () =
    // The RUN-LEVEL console half. `recordRunOutcome` used to fold an errored project into
    // `failedList` (`not isDeferred`), so a killed host produced `1 failed: ProjB` on the
    // status line and `PluginStatus.Failed` underneath it — a definite negative about a
    // project whose tests never finished running.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

    let aborted =
        TestsErrored(HostAbort.NotUsable "test host was KILLED by SIGKILL (exit 137) — it never reached its own exit")

    let run =
        testsFinishedEvent [ "ProjA", passed false; "ProjB", aborted ] (fullSuiteLaunch [ "ProjA"; "ProjB" ])

    let _ctx, statuses, _ledger, _final = driveRuns handler [ run ]

    match lastStatus statuses with
    | PluginStatus.Completed(_, verdict) ->
        // `Completed`, exactly like the pure-defer case: nothing FAILED, and a `Failed`
        // here would turn the honest exit 2 back into the misleading exit 1.
        // The VERDICT carries the fact (`RunOutcome.VerifiedNothing` on the run record),
        // so no renderer can glyph this run with a bare tick either.
        test <@ verdict.NothingVerified.IsSome @>
        test <@ verdict.Summary.Contains "ABORTED" @>
        test <@ verdict.Summary.Contains "ProjB" @>
        test <@ verdict.Summary.Contains "NOT a test failure" @>
        // The words that used to be there, and must not be.
        test <@ not (verdict.Summary.Contains "1 failed:") @>
    | other ->
        Assert.Fail(
            $"a run whose host was killed must complete as an ABORT, not fail as though a test broke — got %A{other}"
        )

[<Fact(Timeout = 20000)>]
let ``THE OTHER DIRECTION — a run with a REAL failure still fails, and names the abort apart`` () =
    // The guard against inverting the lie. A genuine red alongside a killed host stays a
    // red: `PluginStatus.Failed`, "1 failed: ProjA". The abort is still NAMED — it proved
    // nothing and a reader must not add it to the failure count — but it neither
    // launders the failure nor is counted as one.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

    let aborted =
        TestsErrored(HostAbort.NotUsable "test host was KILLED by SIGKILL (exit 137)")

    let run =
        testsFinishedEvent [ "ProjA", failedProjA; "ProjB", aborted ] (fullSuiteLaunch [ "ProjA"; "ProjB" ])

    let _ctx, statuses, _ledger, _final = driveRuns handler [ run ]

    match lastStatus statuses with
    | PluginStatus.Failed(msg, _, verdict) ->
        test <@ msg.Contains "1 failed: ProjA" @>
        // Named, and named as an abort — never rolled into the "1".
        test <@ msg.Contains "ABORTED" @>
        test <@ msg.Contains "ProjB" @>
        test <@ not (msg.Contains "2 failed") @>
        // The counts line agrees with the status line: one failure, one abort.
        test <@ verdict.Summary.Contains "1 failed" @>
        test <@ verdict.Summary.Contains "1 ABORTED" @>
    | other -> Assert.Fail($"a real failure beside an abort must stay a red, got %A{other}")

[<Fact(Timeout = 20000)>]
let ``a TIMED-OUT project's red needs a WHOLE-project pass, not a class-filtered one`` () =
    // A project killed for being stuck is a fact about the PROJECT (`Class = None`), so
    // only a run that executed the project in full can clear it.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA" ]) None None None None []

    let timedOut =
        testsFinishedEvent
            [ "ProjA",
              TestsTimedOut(
                  "failed FsHotWatch.Tests.ProjATests.slow (1ms)",
                  TimeSpan.FromSeconds 60.0,
                  false,
                  TimeSpan.FromSeconds 60.0
              ) ]
            (fullSuiteLaunch [ "ProjA" ])

    let classFilteredGreen =
        testsFinishedEvent [ "ProjA", passed true ] (filteredLaunch [ "ProjA", [ "ProjATests" ] ])

    let _ctx, _statuses, _ledger, afterFiltered =
        driveRuns handler [ timedOut; classFilteredGreen ]

    // Even a green over the very class named in the timeout output does not clear it.
    test
        <@
            afterFiltered.OutstandingFailures
            |> List.exists (fun f -> f.Project = "ProjA" && f.Class = None)
        @>

    // A whole-project pass does.
    let wholeProjectGreen =
        testsFinishedEvent [ "ProjA", passed false ] (fullSuiteLaunch [ "ProjA" ])

    let _ctx2, statuses2, _ledger2, afterFull =
        driveRuns handler [ timedOut; classFilteredGreen; wholeProjectGreen ]

    test <@ List.isEmpty afterFull.OutstandingFailures @>

    match lastStatus statuses2 with
    | PluginStatus.Completed _ -> ()
    | other -> Assert.Fail($"a whole-project pass must clear a timeout red, got %A{other}")

// --- RunCoverage: what a run is ENTITLED to clear (unit) ---

[<Fact(Timeout = 10000)>]
let ``RunCoverage: an impact-SKIPPED project (filtered pass, absent from the selection) covers nothing`` () =
    // The laundering vector in one assertion: the skip sentinel is a PASS, and reading it
    // as evidence is the bug.
    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjB", ProjectClasses(Set.ofList [ "ProjBTests" ]) ])
            (Map.ofList [ "ProjA", impactSkipped; "ProjB", passed true ])
            noReportEvidence

    test <@ not (RunCoverage.covers "ProjA" (Some "ProjATests") coverage) @>
    test <@ not (RunCoverage.covers "ProjA" None coverage) @>
    test <@ RunCoverage.covers "ProjB" (Some "ProjBTests") coverage @>

[<Fact(Timeout = 10000)>]
let ``RunCoverage: an UNFILTERED result covers the whole project whatever the selection asked for`` () =
    // A project with selected classes but no `filterTemplate` runs in FULL: the RESULT is
    // the receipt, not the request.
    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjA", ProjectClasses(Set.ofList [ "OneClass" ]) ])
            (Map.ofList [ "ProjA", passed false ])
            noReportEvidence

    test <@ RunCoverage.covers "ProjA" (Some "AnyOtherClass") coverage @>
    test <@ RunCoverage.covers "ProjA" None coverage @>

[<Fact(Timeout = 10000)>]
let ``RunCoverage: a class-filtered pass covers ONLY the classes it ran`` () =
    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjA", ProjectClasses(Set.ofList [ "Alpha" ]) ])
            (Map.ofList [ "ProjA", passed true ])
            noReportEvidence

    test <@ RunCoverage.covers "ProjA" (Some "Alpha") coverage @>
    test <@ not (RunCoverage.covers "ProjA" (Some "Beta") coverage) @>
    // Never a project-level red — an unparseable failure, or a timeout.
    test <@ not (RunCoverage.covers "ProjA" None coverage) @>

[<Fact(Timeout = 10000)>]
let ``RunCoverage: deferred, errored and zero-match results cover nothing — they ran no tests`` () =
    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectInFull; "ProjC", ProjectInFull ])
            (Map.ofList
                [ "ProjA", TestsDeferred "apphost not produced"
                  "ProjB", TestsErrored(HostAbort.NotUsable "no parseable report")
                  "ProjC", TestsNoMatch("no tests matched", TimeSpan.Zero) ])
            noReportEvidence

    test <@ not (RunCoverage.covers "ProjA" None coverage) @>
    test <@ not (RunCoverage.covers "ProjB" None coverage) @>
    test <@ not (RunCoverage.covers "ProjC" None coverage) @>
    test <@ coverage = Map.empty @>

[<Fact(Timeout = 10000)>]
let ``failuresOf: a TestsDeferred result is a Deferred-severity 'waiting on build' entry, never a failing Error`` () =
    // A deferred project's build artifact was not produced, so its tests did not run: it
    // must surface as a non-failing `Deferred` the verdict routes to Incomplete/exit 2.
    // As `errorWithDetail` (Error severity) it made the deploy preflight read a
    // build-ordering defer as a test failure.
    let deferred: TestResults =
        { Results = Map.ofList [ "ProjA", TestsDeferred "apphost not produced" ]
          Elapsed = TimeSpan.Zero }

    let entry =
        (failuresOf noRunLog noReport Map.empty deferred |> List.exactlyOne).Entry

    test <@ entry.Severity = FsHotWatch.ErrorLedger.Deferred @>
    test <@ FsHotWatch.ErrorLedger.ErrorEntry.isWaitingOnBuild entry @>
    // Never counted as a failure — in either warn-fail policy.
    test <@ not (FsHotWatch.ErrorLedger.ErrorEntry.isFailing true entry) @>
    test <@ not (FsHotWatch.ErrorLedger.ErrorEntry.isFailing false entry) @>
    test <@ entry.Message.ToLowerInvariant().Contains "waiting on build" @>

    // The reclassification is surgical to the defer case, not a blanket downgrade.
    let failed: TestResults =
        { Results = Map.ofList [ "ProjB", TestsFailed("Some.Test FAILED", false, TimeSpan.Zero) ]
          Elapsed = TimeSpan.Zero }

    let realFailures = failuresOf noRunLog noReport Map.empty failed
    test <@ not realFailures.IsEmpty @>

    test
        <@
            realFailures
            |> List.forall (fun f -> f.Entry.Severity = FsHotWatch.ErrorLedger.Error)
        @>

    test
        <@
            realFailures
            |> List.forall (fun f -> FsHotWatch.ErrorLedger.ErrorEntry.isFailing true f.Entry)
        @>

[<Fact(Timeout = 10000)>]
let ``RunCoverage: a raw --filter passthrough with NO report evidence claims no coverage`` () =
    // `run-tests --filter <raw>` launches every project in full but hands the runner an
    // arbitrary filter string: `wasFiltered` is true and the selection names no classes,
    // so the LAUNCH REQUEST can say nothing about its reach. With no report to ask either,
    // claim nothing. This is the floor builds on, not a replacement for it.
    let coverage =
        RunCoverage.ofRun (Map.ofList [ "ProjA", ProjectInFull ]) (Map.ofList [ "ProjA", passed true ]) noReportEvidence

    test <@ coverage = Map.empty @>

// --- a green re-run retires the red it just disproved ---

/// A CTRF report in the shape fshw's runners really emit: summary counts and the per-test
/// array, both nested under `results`. The summary is DERIVED from the entries unless
/// `declaredTotal` overrides it, so a fixture cannot accidentally disagree with itself —
/// only deliberately, to pin the truncation guard.
let private ctrfReportWithTotal (declaredTotal: int option) (tests: (string * string) list) : string =
    let count status =
        tests |> List.filter (fun (_, s) -> s = status) |> List.length

    let entries =
        tests
        |> List.map (fun (name, status) ->
            sprintf """{"name":%s,"status":"%s","duration":1}""" (JsonSerializer.Serialize<string>(name)) status)
        |> String.concat ","

    sprintf
        """{"results":{"summary":{"tests":%d,"passed":%d,"failed":%d,"pending":0,"skipped":%d,"other":%d},"tests":[%s]}}"""
        (declaredTotal |> Option.defaultValue tests.Length)
        (count "passed")
        (count "failed")
        (count "skipped")
        (count "other")
        entries

let private ctrfReport (tests: (string * string) list) : string = ctrfReportWithTotal None tests

/// A completed run whose CTRF reports sit exactly where the real runner writes them:
/// `<repoRoot>/.fshw/test-runs/<runId>/<Project>.ctrf.json`. That directory is the only
/// route by which a run's per-test evidence reaches the ledger, so these tests drive the
/// whole path rather than handing `ofRun` a hand-made map.
let private testsFinishedEventWithReports
    (repoRoot: string)
    (reports: (string * string) list)
    (results: (string * TestResult) list)
    (launch: TestRunLaunch)
    =
    let runId = Guid.NewGuid()
    let dir = Path.Combine(repoRoot, ".fshw", "test-runs", runId.ToString("N"))
    Directory.CreateDirectory(dir) |> ignore

    for project, json in reports do
        File.WriteAllText(Path.Combine(dir, project + ".ctrf.json"), json)

    let started: TestRunStarted =
        { RunId = runId
          StartedAt = DateTime.UtcNow
          Origin = TestRunOrigin.Launched }

    let completed: TestRunCompleted =
        { RunId = runId
          TotalElapsed = TimeSpan.FromSeconds 1.0
          Outcome = Normal
          Results = Map.ofList results
          Verification = RunVerification.ofResults (Map.ofList results) }

    Custom(TestsFinished(started, completed, launch))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a quarantined method passing in the exact CTRF receipt retires its red`` () =
    withTempDir "quarantine-receipt-reconcile" (fun repoRoot ->
        let project = "Intelligence.Tests.Integration"

        let className =
            "Intelligence.Tests.Integration.AuthThrottleAcceptanceTests+AuthThrottleAcceptanceTests"

        let methodName =
            "an unthrottled request answers the same for a real address and an unknown one"

        let fullName = $"%s{className}.%s{methodName}"

        let handler =
            create ":memory:" repoRoot (Some [ projConfig project ]) None None None None []

        let failedRun =
            testsFinishedEvent
                [ project, TestsFailed($"failed %s{fullName} (496ms)", false, TimeSpan.FromMilliseconds 496.0) ]
                (fullSuiteLaunch [ project ])

        let passingRun =
            testsFinishedEventWithReports
                repoRoot
                [ project, ctrfReport [ fullName, "passed" ] ]
                [ project, TestsPassed("passed", true, TimeSpan.FromMilliseconds 496.0) ]
                (filteredLaunch [ project, [ className ] ])

        let _ctx, statuses, ledger, final = driveRuns handler [ failedRun; passingRun ]

        test <@ List.isEmpty final.OutstandingFailures @>
        test <@ List.isEmpty (ledgerFilesOf ledger) @>

        match lastStatus statuses with
        | PluginStatus.Completed _ -> ()
        | other -> Assert.Fail($"the exact previously failing method passed, so its red must retire; got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a different passing method in the quarantined class cannot erase the red`` () =
    withTempDir "method-receipt" (fun repoRoot ->
        let project = "Intelligence.Tests.Integration"
        let className = "Intelligence.Tests.Integration.UserAuthTests+UserAuthTests"
        let failedMethod = "POST /api/user/login/request with valid email returns 200"
        let failedName = $"%s{className}.%s{failedMethod}"
        let siblingName = $"%s{className}.another method passed"

        let handler =
            create ":memory:" repoRoot (Some [ projConfig project ]) None None None None []

        let failedRun =
            testsFinishedEvent
                [ project, TestsFailed($"failed %s{failedName} (178ms)", false, TimeSpan.FromMilliseconds 178.0) ]
                (fullSuiteLaunch [ project ])

        let siblingOnlyRun =
            testsFinishedEventWithReports
                repoRoot
                [ project, ctrfReport [ siblingName, "passed" ] ]
                [ project, TestsPassed("passed", true, TimeSpan.FromMilliseconds 20.0) ]
                (filteredLaunch [ project, [ className ] ])

        let _ctx, statuses, _ledger, final = driveRuns handler [ failedRun; siblingOnlyRun ]

        test
            <@
                final.OutstandingFailures
                |> List.exists (fun red -> red.Method = Some failedMethod)
            @>

        match lastStatus statuses with
        | PluginStatus.Failed _ -> ()
        | other -> Assert.Fail($"a sibling pass did not contradict the failed method and must stay red; got %A{other}"))

[<Fact(Timeout = 10000)>]
let ``a report's PASSED classes are the receipt a raw-filter run is credited with`` () =
    let report =
        ctrfReport
            [ "Acme.Tests.BrowserIntegrationTests.loads the dashboard", "passed"
              "Acme.Tests.BrowserIntegrationTests.signs in", "passed" ]

    test <@ passedClassesOfReport report = Set.ofList [ "Acme.Tests.BrowserIntegrationTests" ] @>

    test
        <@
            passedTestsOfReport report = Set.ofList
                [ "Acme.Tests.BrowserIntegrationTests", "loads the dashboard"
                  "Acme.Tests.BrowserIntegrationTests", "signs in" ]
        @>

[<Fact(Timeout = 10000)>]
let ``recall denominator requires every CTRF failed row promised by the summary`` () =
    let complete =
        ctrfReport
            [ "Acme.Tests.OneTests.first failure", "failed"
              "Acme.Tests.TwoTests.second failure", "failed" ]

    test
        <@
            failedTestsOfReport complete = Some
                [ "Acme.Tests.OneTests", "first failure"
                  "Acme.Tests.TwoTests", "second failure" ]
        @>

    let omittedRow =
        """{"results":{"summary":{"tests":2,"passed":0,"failed":2,"pending":0,"skipped":0,"other":0},
             "tests":[{"name":"Acme.Tests.OneTests.first failure","status":"failed","duration":1}]}}"""

    test <@ failedTestsOfReport omittedRow = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``non-executing and shared-infrastructure runs cannot produce exact recall evidence`` () =
    withTempDir "typed-run-evidence" (fun repoRoot ->
        let runId = Guid.NewGuid()
        let project = "Database.Tests"

        let errored =
            { Results = Map.ofList [ project, TestsErrored(HostAbort.NotUsable "host exited 139") ]
              Elapsed = TimeSpan.Zero }

        match failedTestsOfRun repoRoot runId errored with
        | Error reason -> test <@ reason.Contains "did not produce an executable test result" @>
        | Ok evidence -> failwithf "errored host produced exact evidence: %A" evidence

        let dir = Path.Combine(repoRoot, ".fshw", "test-runs", runId.ToString("N"))
        Directory.CreateDirectory dir |> ignore

        let report =
            """{"results":{"summary":{"tests":1,"passed":0,"failed":1,"pending":0,"skipped":0,"other":0},"tests":[{"name":"Database.Tests.Query.loads","status":"failed","duration":1,"message":"Npgsql.NpgsqlException: connection failed","trace":"System.Net.Sockets.SocketException"}]}}"""

        File.WriteAllText(Path.Combine(dir, project + ".ctrf.json"), report)

        let failed =
            { Results = Map.ofList [ project, TestsFailed("failed", false, TimeSpan.Zero) ]
              Elapsed = TimeSpan.Zero }

        match failedTestsOfRun repoRoot runId failed with
        | Error reason -> test <@ reason.Contains "shared infrastructure" @>
        | Ok evidence -> failwithf "shared-infrastructure failures produced selector evidence: %A" evidence)

/// AUTOMATION-1073: xUnit v3 leaves an ANSI escape in a string literal raw, which is not JSON.
/// The failed-rows readers repair it, so the shared-infrastructure probe must read the same
/// repaired text: a probe that fails to parse answers "no infrastructure", and the report's
/// reds are then filed per test, under classes a shared outage never vindicates.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a shared-infrastructure trace carrying a raw escape is still shared infrastructure, not per-test reds`` () =
    withTempDir "raw-escape-infrastructure" (fun repoRoot ->
        let runId = Guid.NewGuid()
        let project = "Database.Tests"
        let dir = Path.Combine(repoRoot, ".fshw", "test-runs", runId.ToString("N"))
        Directory.CreateDirectory dir |> ignore

        let report =
            """{"results":{"summary":{"tests":1,"passed":0,"failed":1,"pending":0,"skipped":0,"other":0},"tests":[{"name":"Database.Tests.Query.loads","status":"failed","duration":1,"message":"<ESC>[31mconnection failed<ESC>[0m","trace":"Npgsql.NpgsqlException: connection failed"}]}}"""
                .Replace("<ESC>", string (char 0x1b))

        // The control is real: the escape sits raw in a string literal (one coloured message,
        // so the whole text is not JSON), and the repaired failed-rows reader names the row.
        test <@ report.Contains(string (char 0x1b)) @>
        test <@ failedTestsOfReport report |> Option.map List.length = Some 1 @>
        test <@ sharedInfrastructureFailureOfReport report = Some "NpgsqlException" @>

        File.WriteAllText(Path.Combine(dir, project + ".ctrf.json"), report)

        let failed =
            { Results = Map.ofList [ project, TestsFailed("failed", false, TimeSpan.Zero) ]
              Elapsed = TimeSpan.Zero }

        match failedTestsOfRun repoRoot runId failed with
        | Error reason -> test <@ reason.Contains "shared infrastructure" @>
        | Ok evidence -> failwithf "a raw-escape infrastructure trace was filed as per-test reds: %A" evidence)

[<Fact(Timeout = 15000)>]
let ``one typed infrastructure exception invalidates a mixed failure sample`` () =
    let mixed =
        """{"results":{"summary":{"tests":2,"passed":0,"failed":2,"pending":0,"skipped":0,"other":0},"tests":[{"name":"Api.Tests.Contract.asserts","status":"failed","message":"expected true"},{"name":"Database.Tests.Query.loads","status":"failed","trace":"Npgsql.NpgsqlException: connection failed"}]}}"""

    test <@ sharedInfrastructureFailureOfReport mixed = Some "NpgsqlException" @>

[<Fact(Timeout = 15000)>]
let ``infrastructure tokens in names and assertion messages are not exception evidence`` () =
    let assertionOnly =
        """{"results":{"summary":{"tests":1,"passed":0,"failed":1,"pending":0,"skipped":0,"other":0},"tests":[{"name":"Api.Tests.NpgsqlExceptionExamples.render","status":"failed","message":"expected the text SocketException"}]}}"""

    test <@ sharedInfrastructureFailureOfReport assertionOnly = None @>

[<Fact(Timeout = 15000)>]
let ``structured exception objects and stack arrays carry infrastructure evidence`` () =
    let structured =
        """{"results":{"summary":{"tests":2,"passed":0,"failed":2,"pending":0,"skipped":0,"other":0},"tests":[{"name":"Database.Tests.One.loads","status":"failed","exception":{"type":"Npgsql.NpgsqlException","message":"connection failed"}},{"name":"Database.Tests.Two.loads","status":"failed","stack":["at connector","System.Net.Sockets.SocketException: refused"]}]}}"""

    test <@ sharedInfrastructureFailureOfReport structured = Some "NpgsqlException/SocketException" @>

[<Fact(Timeout = 15000)>]
let ``an assertion trace naming a SocketException test class is not infrastructure evidence`` () =
    let ordinaryTrace =
        """{"results":{"summary":{"tests":1,"passed":0,"failed":1,"pending":0,"skipped":0,"other":0},"tests":[{"name":"Api.Tests.SocketExceptionExamples.renders","status":"failed","trace":"at Api.Tests.SocketExceptionExamples.renders()"}]}}"""

    test <@ sharedInfrastructureFailureOfReport ordinaryTrace = None @>

[<Fact(Timeout = 15000)>]
let ``longer identifiers containing exception type names are not infrastructure evidence`` () =
    let longerIdentifiers =
        """{"results":{"summary":{"tests":2,"passed":0,"failed":2,"pending":0,"skipped":0,"other":0},"tests":[{"name":"Api.Tests.One.asserts","status":"failed","trace":"at Npgsql.NpgsqlExceptionExamples.renders()"},{"name":"Api.Tests.Two.asserts","status":"failed","trace":"at System.Net.Sockets.SocketExceptionExamples.renders()"}]}}"""

    test <@ sharedInfrastructureFailureOfReport longerIdentifiers = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``malformed parseable CTRF structure becomes unknown evidence`` () =
    withTempDir "malformed-structure" (fun repoRoot ->
        let runId = Guid.NewGuid()
        let project = "Database.Tests"
        let dir = Path.Combine(repoRoot, ".fshw", "test-runs", runId.ToString("N"))
        Directory.CreateDirectory dir |> ignore
        File.WriteAllText(Path.Combine(dir, project + ".ctrf.json"), """{"results":{"tests":{}}}""")

        let failed =
            { Results = Map.ofList [ project, TestsFailed("failed", false, TimeSpan.Zero) ]
              Elapsed = TimeSpan.Zero }

        match failedTestsOfRun repoRoot runId failed with
        | Error _ -> ()
        | Ok evidence -> failwithf "malformed CTRF produced exact evidence: %A" evidence)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``completion publishes real CTRF recall through check-reach IPC`` () =
    withTempDir "recall-ipc" (fun repoRoot ->
        let project = "Acme.Tests"
        let reachedClass = "Acme.Tests.ReachedTests"
        let missedClass = "Acme.Tests.MissedTests"

        let handler =
            create ":memory:" repoRoot (Some [ projConfig project ]) None None None None []

        let report =
            ctrfReport [ $"%s{reachedClass}.fails", "failed"; $"%s{missedClass}.also fails", "failed" ]

        let launch =
            { fullSuiteLaunch [ project ] with
                WouldHaveRun = Some(Map.ofList [ project, ProjectClasses(Set.ofList [ reachedClass ]) ]) }

        let completion =
            testsFinishedEventWithReports
                repoRoot
                [ project, report ]
                [ project,
                  TestsFailed(
                      $"failed %s{reachedClass}.fails (1ms)\nfailed %s{missedClass}.also fails (1ms)",
                      false,
                      TimeSpan.FromMilliseconds 2.0
                  ) ]
                launch

        let pluginCtx, _, _ = makeTestPruneRecordingCtx ()

        let state =
            handler.Update pluginCtx handler.Init completion |> Async.RunSynchronously

        let command = handler.Commands |> List.find (fst >> (=) "check-reach") |> snd

        let commandCtx: FsHotWatch.PluginFramework.CommandCtx<TestPruneMsg> =
            { RepoRoot = repoRoot
              Log = ignore
              Post = ignore
              EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
              IsRunning = fun _ -> false
              ProjectGraph = pluginCtx.ProjectGraph }

        let json =
            PluginCommand.invoke command commandCtx state [||] |> Async.RunSynchronously

        match FsHotWatch.Cli.IpcParsing.parseCheckReach json with
        | FsHotWatch.Cli.IpcParsing.ReachRecorded reading ->
            test <@ reading.Recall = FsHotWatch.Cli.IpcParsing.FailureRecallMeasured(1, 2, 1.0, false) @>
        | other -> Assert.Fail($"the completed run must publish a measured recall sample, got %A{other}"))

/// `confirm` grades the run its receipt names, and a LATER completion can
/// leave that receipt standing — the zero-selection "already verified" skip the confirm's
/// own scan provokes is the common one. The reach must still be served for the GRADED
/// run, asked for by id; answering with the newest completion's reach made every such
/// recall "names run X, but the graded run is Y".
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``check-reach answers for the requested run after a later skip completes`` () =
    withTempDir "recall-graded-run" (fun repoRoot ->
        let project = "Acme.Tests"
        let reachedClass = "Acme.Tests.ReachedTests"
        let missedClass = "Acme.Tests.MissedTests"

        let handler =
            create ":memory:" repoRoot (Some [ projConfig project ]) None None None None []

        let report =
            ctrfReport [ $"%s{reachedClass}.fails", "failed"; $"%s{missedClass}.also fails", "failed" ]

        let launch =
            { fullSuiteLaunch [ project ] with
                WouldHaveRun = Some(Map.ofList [ project, ProjectClasses(Set.ofList [ reachedClass ]) ]) }

        let graded =
            testsFinishedEventWithReports
                repoRoot
                [ project, report ]
                [ project,
                  TestsFailed(
                      $"failed %s{reachedClass}.fails (1ms)\nfailed %s{missedClass}.also fails (1ms)",
                      false,
                      TimeSpan.FromMilliseconds 2.0
                  ) ]
                launch

        let gradedRunId =
            match graded with
            | Custom(TestsFinished(_, completed, _)) -> completed.RunId
            | other -> failwithf "expected a TestsFinished, got %A" other

        let skip =
            testsFinishedEvent
                []
                { fullSuiteLaunch [ project ] with
                    Selection = Map.empty
                    SelectedBy = []
                    WouldHaveRun = None
                    ZeroSelection = ZeroSelection.AlreadyVerified }

        let pluginCtx, _, _ = makeTestPruneRecordingCtx ()

        let state =
            [ graded; skip ]
            |> List.fold (fun s e -> handler.Update pluginCtx s e |> Async.RunSynchronously) handler.Init

        let command = handler.Commands |> List.find (fst >> (=) "check-reach") |> snd

        let commandCtx: FsHotWatch.PluginFramework.CommandCtx<TestPruneMsg> =
            { RepoRoot = repoRoot
              Log = ignore
              Post = ignore
              EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
              IsRunning = fun _ -> false
              ProjectGraph = pluginCtx.ProjectGraph }

        let json =
            PluginCommand.invoke command commandCtx state [| gradedRunId.ToString("N") |]
            |> Async.RunSynchronously

        match FsHotWatch.Cli.IpcParsing.parseCheckReach json with
        | FsHotWatch.Cli.IpcParsing.ReachRecorded reading ->
            test <@ reading.RunId = Some gradedRunId @>
            test <@ reading.Recall = FsHotWatch.Cli.IpcParsing.FailureRecallMeasured(1, 2, 1.0, false) @>
        | other -> Assert.Fail($"the graded run's reach must be served by id, got %A{other}"))

[<Fact(Timeout = 10000)>]
let ``a class that RAN AND FAILED is claimed by nothing, not even its own passes`` () =
    // Per-class judgement on that class's own evidence: a class with a failure is not
    // vindicated by its siblings' greens, and the sibling IS vindicated by its own.
    let report =
        ctrfReport
            [ "Acme.Tests.BrowserIntegrationTests.loads the dashboard", "passed"
              "Acme.Tests.BrowserIntegrationTests.signs in", "failed"
              "Acme.Tests.SmokeTests.pings", "passed" ]

    test <@ passedClassesOfReport report = Set.ofList [ "Acme.Tests.SmokeTests" ] @>

    // An `other` status is an individually-ERRORED test — not a pass, so not a receipt.
    let errored =
        ctrfReport
            [ "Acme.Tests.BrowserIntegrationTests.loads the dashboard", "passed"
              "Acme.Tests.BrowserIntegrationTests.explodes", "other" ]

    test <@ passedClassesOfReport errored = Set.empty @>

[<Fact(Timeout = 10000)>]
let ``a class with nothing but skips proves nothing; a skip beside a pass is neutral`` () =
    let allSkipped =
        ctrfReport [ "Acme.Tests.BrowserIntegrationTests.disabled for now", "skipped" ]

    test <@ passedClassesOfReport allSkipped = Set.empty @>

    // Neutral, not disqualifying: the unfiltered arm this refines returns
    // `CoveredWholeProject` for a full run whose report contains skips, so blocking a
    // class on a skip here would be stricter than the path it refines.
    let mixed =
        ctrfReport
            [ "Acme.Tests.BrowserIntegrationTests.loads the dashboard", "passed"
              "Acme.Tests.BrowserIntegrationTests.disabled for now", "skipped" ]

    test <@ passedClassesOfReport mixed = Set.ofList [ "Acme.Tests.BrowserIntegrationTests" ] @>

[<Fact(Timeout = 10000)>]
let ``report evidence that is missing, unparseable or INCOMPLETE claims nothing`` () =
    // Fail CLOSED, four ways: a bug here must degrade to "the red stays red".
    test <@ passedClassesOfReport "" = Set.empty @>
    test <@ passedClassesOfReport "not json at all" = Set.empty @>

    // A per-test array with NO summary block was truncated or never flushed, so
    // completeness cannot be checked and it is not evidence.
    test <@ passedClassesOfReport """{"results":{"tests":[{"name":"A.BTests.c","status":"passed"}]}}""" = Set.empty @>

    // The dangerous case: a real report OMITS per-test entries for tests that threw a raw,
    // non-assertion exception while still counting them in the summary. Counting is the
    // only way to see the omission — a class could otherwise look all-green while one of
    // its tests exploded.
    let truncated =
        ctrfReportWithTotal
            (Some 3)
            [ "Acme.Tests.BrowserIntegrationTests.one", "passed"
              "Acme.Tests.BrowserIntegrationTests.two", "passed" ]

    test <@ passedClassesOfReport truncated = Set.empty @>

[<Fact(Timeout = 10000)>]
let ``a raw --filter run is credited with the classes its own report shows passing`` () =
    let evidence = Map.ofList [ "ProjA", Set.ofList [ "BrowserIntegrationTests" ] ]

    let coverage =
        RunCoverage.ofRun (Map.ofList [ "ProjA", ProjectInFull ]) (Map.ofList [ "ProjA", passed true ]) evidence

    test <@ RunCoverage.covers "ProjA" (Some "BrowserIntegrationTests") coverage @>

    // A class the report never mentions is untouched, and a PROJECT-level red (timeout,
    // errored, unparseable failure) still needs a full run.
    test <@ not (RunCoverage.covers "ProjA" (Some "SomeOtherTests") coverage) @>
    test <@ not (RunCoverage.covers "ProjA" None coverage) @>

    // Still a FILTERED scope, never a whole-suite claim.
    test <@ not (RunCoverage.coversWholeSuite [ "ProjA" ] coverage) @>

[<Fact(Timeout = 10000)>]
let ``report evidence never speaks for a project the run did not LAUNCH`` () =
    // The laundering vector re-checked against report evidence: ProjA was
    // impact-SKIPPED, and a report bearing its name must not resurrect it. The selection
    // is consulted BEFORE any evidence, and absence from it is final.
    let evidence = Map.ofList [ "ProjA", Set.ofList [ "ProjATests" ] ]

    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjB", ProjectInFull ])
            (Map.ofList [ "ProjA", impactSkipped; "ProjB", passed true ])
            evidence

    test <@ not (RunCoverage.covers "ProjA" (Some "ProjATests") coverage) @>
    test <@ not (RunCoverage.covers "ProjA" None coverage) @>

[<Fact(Timeout = 10000)>]
let ``a TIMED-OUT project is credited with nothing, report or no report`` () =
    // Whatever a killed process managed to flush is not a receipt for anything.
    let evidence = Map.ofList [ "ProjA", Set.ofList [ "ProjATests" ] ]

    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjA", ProjectInFull ])
            (Map.ofList [ "ProjA", TestsTimedOut("killed", TimeSpan.FromSeconds 60.0, true, TimeSpan.FromSeconds 60.0) ])
            evidence

    test <@ coverage = Map.empty @>

[<Fact(Timeout = 20000)>]
let ``a filtered re-run that PASSES retires the red it re-ran — and only that one`` () =
    // The deadlock, end to end. An environmental failure (`ERR_NETWORK_IO_SUSPENDED` after
    // a machine suspend) reds a class; `test-rerun --filter-class '*BrowserIntegrationTests'`
    // re-runs it and it passes — and the red STAYS, because the launch records every
    // project as `ProjectInFull` and the raw filter string's reach is unknowable. Sticky
    // forever; it blocked a production deploy three times.
    let repoRoot = FsHotWatch.TestRoots.TestRoot.freshPath "fshw"

    Directory.CreateDirectory(repoRoot) |> ignore

    try
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA" ]) None None None None []

        // A full run reds TWO classes: the environmental one, and an unrelated one.
        let fullRun =
            testsFinishedEvent
                [ "ProjA",
                  TestsFailed(
                      "failed Acme.Tests.BrowserIntegrationTests.loads the dashboard (12ms)\nfailed Acme.Tests.LedgerTests.balances (3ms)",
                      false,
                      TimeSpan.FromSeconds 1.0
                  ) ]
                (fullSuiteLaunch [ "ProjA" ])

        let _c1, _s1, _l1, afterFull = driveRuns handler [ fullRun ]

        test
            <@
                afterFull.OutstandingFailures |> List.map (fun f -> f.Class) |> List.sort = [ Some
                                                                                                  "Acme.Tests.BrowserIntegrationTests"
                                                                                              Some
                                                                                                  "Acme.Tests.LedgerTests" ]
            @>

        // A `ProjectInFull` selection plus an opaque filter string, exactly as
        // `commandForceRun` builds it: only the run's own report knows what executed.
        let filteredRerun =
            testsFinishedEventWithReports
                repoRoot
                [ "ProjA", ctrfReport [ "Acme.Tests.BrowserIntegrationTests.loads the dashboard", "passed" ] ]
                [ "ProjA", passed true ]
                (fullSuiteLaunch [ "ProjA" ])

        let _c2, _s2, ledger, afterRerun = driveRuns handler [ fullRun; filteredRerun ]

        // The class that re-ran and passed is retired ...
        test
            <@
                not (
                    afterRerun.OutstandingFailures
                    |> List.exists (fun f -> f.Class = Some "Acme.Tests.BrowserIntegrationTests")
                )
            @>

        // ... and the red the re-run never touched is still standing, in the state AND in
        // the ledger the verdict reads.
        test <@ afterRerun.OutstandingFailures |> List.map (fun f -> f.Class) = [ Some "Acme.Tests.LedgerTests" ] @>

        let ledgerMessages =
            ledger
            |> Seq.collect (fun kv -> kv.Value)
            |> Seq.map (fun e -> e.Message)
            |> Seq.toList

        test <@ ledgerMessages |> List.exists (fun m -> m.Contains "LedgerTests") @>
        test <@ not (ledgerMessages |> List.exists (fun m -> m.Contains "BrowserIntegrationTests")) @>
    finally
        try
            Directory.Delete(repoRoot, true)
        with _ ->
            ()

[<Fact(Timeout = 20000)>]
let ``a filtered re-run whose report is missing or garbage retires NOTHING`` () =
    // Fail closed at the top of the stack too: a defect here must cost a stuck red, never
    // a false green.
    let repoRoot = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-closed"

    Directory.CreateDirectory(repoRoot) |> ignore

    try
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA" ]) None None None None []

        let fullRun =
            testsFinishedEvent
                [ "ProjA",
                  TestsFailed(
                      "failed Acme.Tests.BrowserIntegrationTests.loads the dashboard (12ms)",
                      false,
                      TimeSpan.FromSeconds 1.0
                  ) ]
                (fullSuiteLaunch [ "ProjA" ])

        // No report at all.
        let noReport =
            testsFinishedEventWithReports repoRoot [] [ "ProjA", passed true ] (fullSuiteLaunch [ "ProjA" ])

        let _c1, _s1, _l1, afterNoReport = driveRuns handler [ fullRun; noReport ]

        test
            <@
                afterNoReport.OutstandingFailures
                |> List.exists (fun f -> f.Class = Some "Acme.Tests.BrowserIntegrationTests")
            @>

        // An unparseable one.
        let garbage =
            testsFinishedEventWithReports
                repoRoot
                [ "ProjA", "{ this is not a ctrf report" ]
                [ "ProjA", passed true ]
                (fullSuiteLaunch [ "ProjA" ])

        let _c2, _s2, _l2, afterGarbage = driveRuns handler [ fullRun; garbage ]

        test
            <@
                afterGarbage.OutstandingFailures
                |> List.exists (fun f -> f.Class = Some "Acme.Tests.BrowserIntegrationTests")
            @>
    finally
        try
            Directory.Delete(repoRoot, true)
        with _ ->
            ()

// --- OutstandingFailure.carry: the ledger algebra (unit) ---

let private redIn (project: string) (cls: string option) =
    { Project = project
      Class = cls
      Method = cls |> Option.map (fun _ -> "failed method")
      File = $"<tests/%s{project}>"
      Entry = FsHotWatch.ErrorLedger.ErrorEntry.errorWithDetail $"%s{project} failed" "output" }

[<Fact(Timeout = 10000)>]
let ``OutstandingFailure.quarantine automatically adds prior red classes to the next impact selection`` () =
    let affected = Map.ofList [ "ProjA", [ "FreshTests" ]; "ProjB", [ "OtherTests" ] ]

    let quarantined =
        OutstandingFailure.quarantine
            (Set.ofList [ "ProjA"; "ProjB"; "ProjC" ])
            [ redIn "ProjA" (Some "PriorRedTests")
              redIn "ProjC" (Some "OnlyPriorRedTests") ]
            affected

    test <@ quarantined.["ProjA"] |> Set.ofList = Set.ofList [ "FreshTests"; "PriorRedTests" ] @>
    test <@ quarantined.["ProjB"] = [ "OtherTests" ] @>
    test <@ quarantined.["ProjC"] = [ "OnlyPriorRedTests" ] @>

[<Fact(Timeout = 10000)>]
let ``OutstandingFailure.quarantine promotes an unknown-scope prior red to the whole project`` () =
    let affected = Map.ofList [ "ProjA", [ "FreshTests" ]; "ProjB", [ "OtherTests" ] ]

    let quarantined =
        OutstandingFailure.quarantine
            (Set.ofList [ "ProjA"; "ProjB" ])
            [ redIn "ProjA" (Some "PriorRedTests"); redIn "ProjA" None ]
            affected

    test <@ List.isEmpty quarantined.["ProjA"] @>
    test <@ quarantined.["ProjB"] = [ "OtherTests" ] @>

[<Fact(Timeout = 10000)>]
let ``browser red survives a following edit whose graph selects zero tests`` () =
    let project = "Intelligence.Tests.Integration"

    let browserClass =
        "Intelligence.Tests.Integration.Web.BrowserIntegrationTests+BrowserIntegrationTests"

    // The historical edit changed only browser-test waits. Its graph
    // selection was empty; that must not let an already-red browser class disappear.
    let graphSelectionAfterBrowserEdit: Map<string, string list> = Map.empty

    let selected =
        OutstandingFailure.quarantine
            (Set.singleton project)
            [ redIn project (Some browserClass) ]
            graphSelectionAfterBrowserEdit

    test <@ selected = Map.ofList [ project, [ browserClass ] ] @>

[<Fact(Timeout = 10000)>]
let ``OutstandingFailure.carry: keeps an uncovered red, drops a covered-and-passed one`` () =
    let prior = [ redIn "ProjA" (Some "ProjATests"); redIn "ProjB" None ]

    // Covered ONLY ProjB, in full, and found nothing.
    let coverage: RunCoverage = Map.ofList [ "ProjB", CoveredWholeProject ]

    let carried =
        OutstandingFailure.carry (Set.ofList [ "ProjA"; "ProjB" ]) coverage Set.empty Map.empty [] prior

    test <@ carried |> List.map (fun f -> f.Project) = [ "ProjA" ] @>

[<Fact(Timeout = 10000)>]
let ``OutstandingFailure.carry: a covered project that failed AGAIN keeps exactly one red`` () =
    let prior = [ redIn "ProjA" (Some "ProjATests") ]
    let coverage: RunCoverage = Map.ofList [ "ProjA", CoveredWholeProject ]
    let found = [ redIn "ProjA" (Some "ProjATests") ]

    let carried =
        OutstandingFailure.carry (Set.ofList [ "ProjA" ]) coverage Set.empty Map.empty found prior

    // Superseded by this run's own evidence: one entry, not two. Reds must not accumulate.
    test <@ carried.Length = 1 @>

[<Fact(Timeout = 10000)>]
let ``OutstandingFailure.carry: a red for a project no longer configured is pruned, never wedged`` () =
    // A project dropped from `tests.projects` can never be covered again, so retaining its
    // red is a permanent stuck-red no command can clear.
    let prior = [ redIn "Removed" None; redIn "ProjA" None ]

    let carried =
        OutstandingFailure.carry (Set.ofList [ "ProjA" ]) RunCoverage.none Set.empty Map.empty [] prior

    test <@ carried |> List.map (fun f -> f.Project) = [ "ProjA" ] @>

// --- The task cache must not launder it either ---

[<Fact(Timeout = 10000)>]
let ``no cache participation while a red is outstanding`` () =
    // Two roads to the same laundered green. A BuildCompleted that HITS a cached green
    // skips the handler, so no run happens and the red is replayed away. And a run that
    // passed everything it ran while carrying an uncovered red reports a FAILED terminal,
    // which written under a content merkle replays on a tree that has since been fixed.
    let started: TestRunStarted =
        { RunId = Guid.NewGuid()
          StartedAt = DateTime.UtcNow
          Origin = TestRunOrigin.Launched }

    let allPassed =
        Custom(
            TestsFinished(
                started,
                { RunId = started.RunId
                  TotalElapsed = TimeSpan.Zero
                  Outcome = Normal
                  Results = Map.ofList [ "ProjA", TestsPassed("ok", false, TimeSpan.Zero) ]
                  Verification = Ran RunScope.FullSuite },
                fullSuiteLaunch [ "ProjA" ]
            )
        )

    let keyFor (hasOutstanding: bool) (event: PluginEvent<TestPruneMsg>) =
        cacheKeyFor
            (fun () -> "symbols")
            (fun () -> None)
            (fun () -> None)
            (fun () -> "same-structure")
            (fun () -> None)
            (fun () -> Some "tree")
            (fun () -> hasOutstanding)
            (fun () -> true)
            event

    // A clean plugin keeps the green fast-path ...
    test <@ (keyFor false (BuildCompleted BuildSucceeded)).IsSome @>
    test <@ (keyFor false allPassed).IsSome @>

    // ... and an outstanding red means no replay and no write, on either arm.
    test <@ (keyFor true (BuildCompleted BuildSucceeded)).IsNone @>
    test <@ (keyFor true allPassed).IsNone @>

[<Fact(Timeout = 10000)>]
let ``confirm still rejects a filtered green as UnearnedScope`` () =
    // The fix must not weaken the gate it stands beside: the filtered re-run above still
    // classifies as a SUBSET, and a merge verdict built on a subset is `UnearnedScope`.
    let configs = [ projConfig "ProjA"; projConfig "ProjB" ]

    let filteredResults: TestResults =
        { Results = Map.ofList [ "ProjA", impactSkipped; "ProjB", passed true ]
          Elapsed = TimeSpan.FromSeconds 1.0 }

    // ProjA never ran and ProjB was launched under a CLASS FILTER, so the run's honest
    // reach is "some of ProjB" and nothing else.
    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectClasses(Set.ofList [ "SomeTests" ]) ])
            filteredResults.Results
            noReportEvidence

    match scopeOf (configs |> List.map (fun c -> c.Project)) coverage with
    | ScopeFiltered(ran, total) ->
        test <@ ran = 1 && total = 2 @>

        let outcome =
            FsHotWatch.Cli.CheckVerdict.verdict
                FsHotWatch.Cli.CheckVerdict.Confirmation
                { PluginStatuses = Map.empty
                  FailingDiagnostics = 0
                  UnattributableDiagnostics = 0
                  WaitingOnBuild = FsHotWatch.Cli.CheckVerdict.BuildWait.NotWaiting
                  RunnerAborted = FsHotWatch.Cli.CheckVerdict.RunnerAbort.NoAbort
                  Coverage = FsHotWatch.Cli.IpcParsing.Complete
                  Scope = FsHotWatch.Cli.IpcParsing.ImpactFiltered(ran, total)
                  Baseline = BaselineFixtures.reading
                  ProjectModel = ProjectModelFixtures.available }

        test <@ FsHotWatch.Cli.CheckVerdict.exitCode outcome = 3 @>
    | other -> Assert.Fail($"a run with a filtered project is not a full-suite scope, got %A{other}")

[<Fact(Timeout = 10000)>]
let ``x 129: a RAW-filter run with no report evidence claims NO coverage, so the gate sees no scope at all`` () =
    // Sharper than the case above: a raw filter's reach the LAUNCH REQUEST cannot express,
    // with no report to ask either, credits the run with NOTHING. That projects to
    // `ScopeNone`, not `ScopeFiltered`, and the CLI refuses it in either mode — strictly
    // safer than `classifyRunScope`, which called this a SUBSET (still exit 3, weaker
    // reason).
    let configs = [ projConfig "ProjA"; projConfig "ProjB" ]

    let rawFiltered: TestResults =
        { Results = Map.ofList [ "ProjA", impactSkipped; "ProjB", passed true ]
          Elapsed = TimeSpan.FromSeconds 1.0 }

    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectInFull ])
            rawFiltered.Results
            noReportEvidence

    test <@ scopeOf (configs |> List.map (fun c -> c.Project)) coverage = ScopeNone 2 @>

    // NoTestsRun is UnearnedScope in the inner loop as well as in `confirm`.
    let noTestsRan: FsHotWatch.Cli.CheckVerdict.CheckInputs =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = FsHotWatch.Cli.CheckVerdict.BuildWait.NotWaiting
          RunnerAborted = FsHotWatch.Cli.CheckVerdict.RunnerAbort.NoAbort
          Coverage = FsHotWatch.Cli.IpcParsing.Complete
          Scope = FsHotWatch.Cli.IpcParsing.NoTestsRun FsHotWatch.Cli.IpcParsing.NoTestsReason.Unstated
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    let confirmed =
        FsHotWatch.Cli.CheckVerdict.verdict FsHotWatch.Cli.CheckVerdict.Confirmation noTestsRan

    let inner =
        FsHotWatch.Cli.CheckVerdict.verdict FsHotWatch.Cli.CheckVerdict.InnerLoop noTestsRan

    test <@ FsHotWatch.Cli.CheckVerdict.exitCode confirmed = 3 @>
    test <@ FsHotWatch.Cli.CheckVerdict.exitCode inner = 3 @>

[<Fact(Timeout = 10000)>]
let ``x 112: a raw-filter run WITH evidence is a FILTERED scope, and confirm still refuses it`` () =
    // Crediting a raw-filter run with what its report proves makes the scope projection
    // say what actually ran instead of "nothing ran". That is MORE evidence, not a weaker
    // gate: `confirm` still demands a full-suite scope and still exits 3. And `scopeOf`
    // stays a pure projection of `RunCoverage`, so the ledger and the verdict read the
    // same coverage.
    let configs = [ projConfig "ProjA"; projConfig "ProjB" ]

    let evidence = Map.ofList [ "ProjB", Set.ofList [ "BrowserIntegrationTests" ] ]

    let coverage =
        RunCoverage.ofRun
            (Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectInFull ])
            (Map.ofList [ "ProjA", impactSkipped; "ProjB", passed true ])
            evidence

    test <@ scopeOf (configs |> List.map (fun c -> c.Project)) coverage = ScopeFiltered(1, 2) @>

    let filtered: FsHotWatch.Cli.CheckVerdict.CheckInputs =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = FsHotWatch.Cli.CheckVerdict.BuildWait.NotWaiting
          RunnerAborted = FsHotWatch.Cli.CheckVerdict.RunnerAbort.NoAbort
          Coverage = FsHotWatch.Cli.IpcParsing.Complete
          Scope = FsHotWatch.Cli.IpcParsing.ImpactFiltered(1, 2)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    let confirmed =
        FsHotWatch.Cli.CheckVerdict.verdict FsHotWatch.Cli.CheckVerdict.Confirmation filtered

    test <@ FsHotWatch.Cli.CheckVerdict.exitCode confirmed = 3 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a test run does not erase the unanalysable-file warning`` () =
    // The same defect on a different diagnostic. The `TestsFinished` ledger rewrite
    // cleared this plugin's whole slice, so the FIRST test run after an analysis failure
    // dropped the warning that is supposed to deny the check its green verdict: the file
    // kept forcing full-suite runs (state) but nothing told anyone (ledger). The warning
    // leaves only when the CONDITION clears — the file analyses cleanly.
    //
    // The broken file is written to DISK (case 4). A path that does not
    // exist has no condition left to discharge and is pruned, so a fixture naming an
    // imaginary file would assert this invariant over an entry that is now correctly
    // dropped — and pass or fail for the wrong reason.
    withTempDir "tp-unanalysable" (fun tmpDir ->
        let handler =
            create ":memory:" tmpDir (Some [ projConfig "ProjA" ]) None None None None []

        let brokenFile = Path.Combine(tmpDir, "src", "Broken.fs")
        Directory.CreateDirectory(Path.GetDirectoryName brokenFile) |> ignore
        File.WriteAllText(brokenFile, "module Broken\n")

        let broken =
            { RelPath = "src/Broken.fs"
              File = brokenFile
              Reason = "FS3520: unexpected doc comment" }

        let stateWithUnanalysable =
            { handler.Init with
                UnanalyzableFiles = Map.ofList [ broken.RelPath, broken ] }

        let ctx, _statuses, ledger = makeTestPruneRecordingCtx ()

        // The strongest green there is: a full-suite run in which everything passes.
        let greenRun =
            testsFinishedEvent [ "ProjA", passed false ] (fullSuiteLaunch [ "ProjA" ])

        handler.Update ctx stateWithUnanalysable greenRun
        |> Async.RunSynchronously
        |> ignore

        let warnings =
            ledger
            |> Seq.collect (fun kv -> kv.Value)
            |> Seq.filter (fun e -> e.Severity = FsHotWatch.ErrorLedger.Warning)
            |> Seq.toList

        test <@ ledger.ContainsKey broken.File @>
        test <@ warnings |> List.exists (fun e -> e.Message.Contains("src/Broken.fs")) @>

        // ... and it DOES go once the file analyses cleanly and the state drops it.
        let ctx2, _statuses2, ledger2 = makeTestPruneRecordingCtx ()

        handler.Update ctx2 handler.Init greenRun |> Async.RunSynchronously |> ignore

        test <@ ledger2.Count = 0 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a test run does not erase a failed extension's error`` () =
    // The same ledger rewrite as the unanalysable-file case: a failed extension's stored
    // edges describe an older tree, and the error saying so must outlive the next green run
    // and leave only when the extension answers (the state drops it).
    withTempDir "tp-failed-extension" (fun tmpDir ->
        let handler =
            create ":memory:" tmpDir (Some [ projConfig "ProjA" ]) None None None None []

        let stateWithFailedExtension =
            { handler.Init with
                FailedExtensions = Map.ofList [ "Named Dispatch", "template has no {name}" ] }

        let greenRun =
            testsFinishedEvent [ "ProjA", passed false ] (fullSuiteLaunch [ "ProjA" ])

        let ctx, _statuses, ledger = makeTestPruneRecordingCtx ()

        handler.Update ctx stateWithFailedExtension greenRun
        |> Async.RunSynchronously
        |> ignore

        let key = extensionLedgerKey "Named Dispatch"
        test <@ ledger.ContainsKey key @>

        test
            <@
                ledger[key]
                |> List.exists (fun e ->
                    e.Severity = FsHotWatch.ErrorLedger.Error
                    && e.Message.Contains "template has no {name}")
            @>

        let ctx2, _statuses2, ledger2 = makeTestPruneRecordingCtx ()
        handler.Update ctx2 handler.Init greenRun |> Async.RunSynchronously |> ignore
        test <@ ledger2.Count = 0 @>)

[<Fact(Timeout = 10000)>]
let ``RunCoverage.coversWholeSuite: only every project, each in FULL, is a whole-suite claim`` () =
    // Answered from what the run EXECUTED, so there is one notion of scope in the system —
    // the same one the ledger clears by — rather than a parallel one that can drift.
    let projects = [ "ProjA"; "ProjB" ]

    let everything: RunCoverage =
        Map.ofList [ "ProjA", CoveredWholeProject; "ProjB", CoveredWholeProject ]

    let oneFiltered: RunCoverage =
        Map.ofList [ "ProjA", CoveredWholeProject; "ProjB", CoveredClasses(Set.ofList [ "X" ]) ]

    let oneMissing: RunCoverage = Map.ofList [ "ProjA", CoveredWholeProject ]

    test <@ RunCoverage.coversWholeSuite projects everything @>
    // A filtered project covered LESS than the suite, whatever its result said; so did a
    // skipped one; and a run of nothing is never evidence of everything.
    test <@ not (RunCoverage.coversWholeSuite projects oneFiltered) @>
    test <@ not (RunCoverage.coversWholeSuite projects oneMissing) @>
    test <@ not (RunCoverage.coversWholeSuite projects RunCoverage.none) @>
    test <@ not (RunCoverage.coversWholeSuite [] everything) @>

[<Fact(Timeout = 10000)>]
let ``RunCoverage.coveredProjects: names exactly what the run executed`` () =
    let coverage: RunCoverage =
        Map.ofList [ "ProjA", CoveredWholeProject; "ProjB", CoveredClasses(Set.ofList [ "X" ]) ]

    test <@ RunCoverage.coveredProjects coverage = Set.ofList [ "ProjA"; "ProjB" ] @>
    test <@ Set.isEmpty (RunCoverage.coveredProjects RunCoverage.none) @>

[<Fact(Timeout = 20000)>]
let ``the last run's coverage is readable from state (a verdict writer's receipt)`` () =
    // `LastResults` says what the run FOUND; `LastCoverage` says what it COVERED. A
    // consumer outside the handler must be able to read the second, or it invents its own
    // answer to "what did this run cover?" and the two drift.
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

    let filteredRun =
        testsFinishedEvent
            [ "ProjA", impactSkipped; "ProjB", passed true ]
            (filteredLaunch [ "ProjB", [ "ProjBTests" ] ])

    let _ctx, _statuses, _ledger, final = driveRuns handler [ filteredRun ]

    // Every project produced a "passed" result, and yet the run covered only ProjB's one
    // class. That gap is the whole point, and it must be legible from state.
    test <@ final.LastResults.IsSome @>
    test <@ RunCoverage.coveredProjects final.LastCoverage = Set.ofList [ "ProjB" ] @>
    test <@ not (RunCoverage.coversWholeSuite [ "ProjA"; "ProjB" ] final.LastCoverage) @>

let private withReceiptSource body =
    withTempDir "receipt-source" (fun repoRoot ->
        let directory = Path.Combine(repoRoot, "src")
        Directory.CreateDirectory directory |> ignore
        let source = Path.Combine(directory, "Value.fs")
        File.WriteAllText(source, "module Value\nlet answer = 1\n")
        body repoRoot source)

let private bindReceiptTree repoRoot (launch: TestRunLaunch) =
    let tree = ReceiptInputTree.readTree repoRoot
    Assert.True(tree.IsSome, "fixture source tree must be readable")
    { launch with InputTree = tree }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a queued narrow drain cannot replace the full-suite receipt exposed to the verdict writer`` () =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree repoRoot)

        let narrowRun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                (filteredLaunch [ "ProjB", [ "ProjBTests" ] ] |> bindReceiptTree repoRoot)

        let fullRunId =
            match fullRun with
            | Custom(TestsFinished(_, completed, _)) -> completed.RunId
            | _ -> failwith "expected TestsFinished"

        let _ctx, statuses, _ledger, final = driveRuns handler [ fullRun; narrowRun ]

        let receipt = final.EvidenceReceipt.Value
        test <@ receipt.RunId = fullRunId @>
        test <@ RunCoverage.coversWholeSuite [ "ProjA"; "ProjB" ] receipt.Coverage @>

        let scopeCommand = handler.Commands |> List.find (fst >> (=) "test-scope") |> snd

        let commandCtx: FsHotWatch.PluginFramework.CommandCtx<TestPruneMsg> =
            { RepoRoot = repoRoot
              Log = ignore
              Post = ignore
              EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
              IsRunning = fun _ -> false
              ProjectGraph = FsHotWatch.PluginFramework.ProjectGraphAccessor.none }

        let report =
            PluginCommand.invoke scopeCommand commandCtx final [||]
            |> Async.RunSynchronously
            |> FsHotWatch.Cli.IpcParsing.parseTestRunReport

        test <@ report.RunId = Some fullRunId @>
        test <@ report.Scope = FsHotWatch.Cli.IpcParsing.FullSuite(2, Some FullSuiteCause.Requested) @>

        match lastStatus statuses with
        | PluginStatus.Completed(_, verdict) -> test <@ verdict.Summary.Contains("2 projects") @>
        | other -> Assert.Fail($"latest run status must remain independently visible, got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``test-scope declares EVERY run the session completed, not only the one the receipt names`` () =
    withReceiptSource (fun repoRoot _ ->
        // The receipt deliberately holds ONE run — the full-suite one, which
        // a later narrow drain may not downgrade (the test above). That is right for grading
        // and wrong for reporting: both runs wrote a directory, both hold reports, and a
        // reader looking for their own tests in the receipt's directory alone finds only
        // what the last batch happened to cover.
        //
        // So the reply carries both questions. `runId` is what this verdict was graded from;
        // `runIds` is everything this session ran, and it is what lets a check name every
        // batch it produced instead of only the last.
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree repoRoot)

        let narrowRun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                (filteredLaunch [ "ProjB", [ "ProjBTests" ] ] |> bindReceiptTree repoRoot)

        let runIdOf event =
            match event with
            | Custom(TestsFinished(_, completed, _)) -> completed.RunId
            | _ -> failwith "expected TestsFinished"

        let fullRunId = runIdOf fullRun
        let narrowRunId = runIdOf narrowRun

        let _ctx, _statuses, _ledger, final = driveRuns handler [ fullRun; narrowRun ]

        let scopeCommand = handler.Commands |> List.find (fst >> (=) "test-scope") |> snd

        let commandCtx: FsHotWatch.PluginFramework.CommandCtx<TestPruneMsg> =
            { RepoRoot = repoRoot
              Log = ignore
              Post = ignore
              EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
              IsRunning = fun _ -> false
              ProjectGraph = FsHotWatch.PluginFramework.ProjectGraphAccessor.none }

        let report =
            PluginCommand.invoke scopeCommand commandCtx final [||]
            |> Async.RunSynchronously
            |> FsHotWatch.Cli.IpcParsing.parseTestRunReport

        // Graded from the full-suite run, as before — this must not have moved.
        test <@ report.RunId = Some fullRunId @>

        // ...and the narrow drain, whose directory holds the only reports that batch wrote,
        // is no longer invisible. Newest first.
        test <@ report.SessionRuns = [ narrowRunId; fullRunId ] @>)

[<Fact(Timeout = 20000)>]
let ``a queued manual filtered force-run clears the prior full receipt when its FIFO drain launches`` () =
    let root = isolatedRoot ()

    let handler =
        create ":memory:" root (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

    let fullRun =
        testsFinishedEvent
            [ "ProjA", passed false; "ProjB", passed false ]
            (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree root)

    let narrowRun =
        testsFinishedEvent
            [ "ProjA", impactSkipped; "ProjB", passed true ]
            (filteredLaunch [ "ProjB", [ "ProjBTests" ] ] |> bindReceiptTree root)

    let mutable claims = [ LocalSlotBusy; SharedClaimed ]
    let intents = ResizeArray<string * TestPruneMsg>()
    let recordingCtx, _, _ = makeTestPruneRecordingCtx ()

    let ctx =
        { recordingCtx with
            EnqueueExclusiveIntent =
                fun key _ message ->
                    intents.Add(key, message)
                    System.Threading.Tasks.Task.FromResult(())
            Processes = None
            RunExclusiveShared =
                fun _ _ _ _ _ ->
                    match claims with
                    | claim :: later ->
                        claims <- later
                        claim
                    | [] -> failwith "unexpected extra test-slot claim" }

    let fullState = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously
    test <@ fullState.EvidenceReceipt.IsSome @>

    let queuedReply = System.Threading.Tasks.TaskCompletionSource<string>()

    let queuedState =
        handler.Update
            ctx
            fullState
            (Custom(
                RunTestsRequested(
                    [ projConfig "ProjB" ],
                    Some "FullyQualifiedName~ProjBTests",
                    UntilStored,
                    queuedReply
                )
            ))
        |> Async.RunSynchronously

    test <@ queuedState.EvidenceReceipt.IsSome @>
    test <@ intents.Count = 1 && fst intents.[0] = "tests" @>

    // `narrowRun` completes the pre-existing in-flight run. The owner then delivers the
    // queued intent, which LAUNCHES the explicit manual filter as a new top-level receipt
    // boundary.
    let completedState =
        handler.Update ctx queuedState narrowRun |> Async.RunSynchronously

    let drainedState =
        handler.Update ctx completedState (Custom(snd intents.[0]))
        |> Async.RunSynchronously

    test <@ drainedState.EvidenceReceipt.IsNone @>
    test <@ intents.Count = 1 @>
    test <@ claims.IsEmpty @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``manual run reply terminates when its shared test host cannot start`` () =
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA" ]) None None None None []

    let reply = System.Threading.Tasks.TaskCompletionSource<string>()
    let mutable posted: TestPruneMsg option = None
    let recordingCtx, _, _ = makeTestPruneRecordingCtx ()

    let ctx =
        { recordingCtx with
            Post = fun message -> posted <- Some message
            EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
            Processes = None
            RunExclusiveShared =
                fun _ _ _ _ failureMessage ->
                    posted <- Some(failureMessage (InvalidOperationException("host start fault")))
                    SharedClaimed }

    let claimedState =
        handler.Update ctx handler.Init (Custom(RunTestsRequested([ projConfig "ProjA" ], None, UntilStored, reply)))
        |> Async.RunSynchronously

    test <@ posted.IsSome @>

    let finalState =
        handler.Update ctx claimedState (Custom posted.Value) |> Async.RunSynchronously

    // The reply is owed by the failed outcome and resolved once that outcome is published.
    let prepared =
        handler.PrepareCommit.Value claimedState finalState |> Async.RunSynchronously

    prepared.Finalize |> Async.RunSynchronously
    test <@ reply.Task.Wait HangWaitMs @>
    test <@ reply.Task.Result.Contains("test host could not start") @>
    test <@ reply.Task.Result.Contains("host start fault") @>
    test <@ finalState.EvidenceReceipt.IsNone @>

[<Fact(Timeout = 15000)>]
let ``a test host that cannot start leaves the build artifacts valid for the next launch`` () =
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA" ]) None None None None []

    let reply = System.Threading.Tasks.TaskCompletionSource<string>()
    let recordingCtx, _, _ = makeTestPruneRecordingCtx ()
    let mutable hostFaultRelease: SharedResourceState option = None
    let mutable unusableArtifactsRelease: SharedResourceState option = None

    let ctx =
        { recordingCtx with
            EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
            Processes = None
            RunExclusiveShared =
                fun _ _ _ classify failureMessage ->
                    // The framework's own path: the work built against a lease faults,
                    // that fault becomes the launch's outcome, and the classifier
                    // decides what is released back into the lease for the next claim.
                    hostFaultRelease <- Some(classify (failureMessage (InvalidOperationException("host start fault"))))

                    // The control: a launch that really did find the artifacts unusable
                    // must still carry that invalidity forward.
                    unusableArtifactsRelease <-
                        Some(
                            classify (ArtifactsUnavailable(Unusable.Failed "build output is invalid", Set.empty, None))
                        )

                    SharedClaimed }

    handler.Update ctx handler.Init (Custom(RunTestsRequested([ projConfig "ProjA" ], None, UntilStored, reply)))
    |> Async.RunSynchronously
    |> ignore

    // A host that would not start says nothing about the build output. Released
    // invalid, it refuses every later launch on an unchanged tree — blaming the
    // build — until a build actually runs.
    test <@ hostFaultRelease = Some Ready @>
    test <@ unusableArtifactsRelease = Some(Invalid(Unusable.Failed "build output is invalid")) @>

[<Fact(Timeout = 20000)>]
let ``a run receipt keeps its launch seeds when a later cohort flushes while it runs`` () =
    let root = isolatedRoot ()

    let handler =
        create ":memory:" root (Some [ projConfig "ProjA" ]) None None None None []

    let seedsA = [ "Lib.A.changed" ]
    let seedsB = [ "Lib.B.changed" ]

    let launch =
        { fullSuiteLaunch [ "ProjA" ] with
            Seeds = seedsA }
        |> bindReceiptTree root

    let run = testsFinishedEvent [ "ProjA", passed false ] launch

    // This is the state at completion after BatchChecked has flushed cohort B while
    // run A held the test slot. Every other receipt input already comes from `launch`.
    let stateAtCompletion = { handler.Init with LastSeeds = seedsB }
    let ctx, _, _ = makeTestPruneRecordingCtx ()
    let final = handler.Update ctx stateAtCompletion run |> Async.RunSynchronously
    let receipt = final.EvidenceReceipt.Value

    let runId =
        match run with
        | Custom(TestsFinished(_, completed, _)) -> completed.RunId
        | _ -> failwith "expected TestsFinished"

    test <@ receipt.RunId = runId @>
    test <@ RunCoverage.coversWholeSuite [ "ProjA" ] receipt.Coverage @>
    test <@ receipt.Seeds = seedsA @>

[<Fact(Timeout = 20000)>]
let ``a zero-selection completion keeps the receipt whose seeds last selected tests`` () =
    // A zero-selection completion writes NO receipt of its own: the
    // seeds a `check` that selected nothing reports are the ones the RETAINED receipt
    // was earned with — the change that last did select tests — not whatever cohort
    // flushed while the quiet run was in flight.
    let root = isolatedRoot ()

    let handler =
        create ":memory:" root (Some [ projConfig "ProjA" ]) None None None None []

    let previousSeeds = [ "Lib.PreviouslyVerified.changed" ]

    let earned =
        testsFinishedEvent
            [ "ProjA", passed false ]
            ({ fullSuiteLaunch [ "ProjA" ] with
                Seeds = previousSeeds }
             |> bindReceiptTree root)

    let earnedRunId =
        match earned with
        | Custom(TestsFinished(_, completed, _)) -> completed.RunId
        | _ -> failwith "expected TestsFinished"

    let zeroLaunch =
        { emptyLaunch with
            Seeds = previousSeeds
            ZeroSelection = ZeroSelection.AlreadyVerified }
        |> bindReceiptTree root

    let run = testsFinishedEvent [] zeroLaunch
    let ctx, _, _ = makeTestPruneRecordingCtx ()
    let afterEarned = handler.Update ctx handler.Init earned |> Async.RunSynchronously

    let stateAtCompletion =
        { afterEarned with
            LastSeeds = [ "Lib.Later.changed" ] }

    let final = handler.Update ctx stateAtCompletion run |> Async.RunSynchronously
    let receipt = final.EvidenceReceipt.Value

    test <@ receipt.RunId = earnedRunId @>
    test <@ receipt.Seeds = previousSeeds @>
    test <@ final.LastZeroSelection = ZeroSelection.AlreadyVerified @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a queued narrow failure remains red while the earlier full-suite receipt is retained`` () =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree repoRoot)

        let narrowFailure =
            testsFinishedEvent
                [ "ProjA", impactSkipped
                  "ProjB", TestsFailed("boom", true, TimeSpan.FromSeconds 1.0) ]
                (filteredLaunch [ "ProjB", [ "ProjBTests" ] ] |> bindReceiptTree repoRoot)

        let fullRunId =
            match fullRun with
            | Custom(TestsFinished(_, completed, _)) -> completed.RunId
            | _ -> failwith "expected TestsFinished"

        let _ctx, statuses, _ledger, final = driveRuns handler [ fullRun; narrowFailure ]

        test <@ final.EvidenceReceipt |> Option.map (fun receipt -> receipt.RunId) = Some fullRunId @>

        match lastStatus statuses with
        | PluginStatus.Failed _ -> ()
        | other -> Assert.Fail($"the later narrow failure must remain red, got %A{other}"))

// `verificationOf` replaces a boolean that could not tell "no project was selected" from
// "every project matched nothing": for an empty result set it answered `false` to both
// "did every project match nothing?" and "did anything run?", so an empty run reached the
// CLI looking like a real one and was reported as `Tests passed`, exit 0.

[<Fact>]
let ``verificationOf tells an EMPTY run apart from one that matched nothing — the bool could not`` () =
    let zero = TestsNoMatch("Zero tests ran", TimeSpan.Zero)
    let realPass = TestsPassed("Passed! total: 4", true, TimeSpan.Zero)

    let emptyRun =
        { Results = Map.empty
          Elapsed = TimeSpan.Zero }

    let allZero =
        { Results = Map.ofList [ "A", zero; "B", zero ]
          Elapsed = TimeSpan.Zero }

    let ran =
        { Results = Map.ofList [ "A", zero; "B", realPass ]
          Elapsed = TimeSpan.Zero }

    test <@ verificationOf emptyRun.Results = NoProjectsSelected @>
    test <@ verificationOf allZero.Results = AllZeroMatch 2 @>
    // `Ran`, and PARTIAL: project A matched nothing, which `wasFiltered` reports as
    // filtered, so this run cannot claim the whole suite. Under the bool the scope rode
    // alongside as a separate field with nothing tying it to having run.
    test <@ verificationOf ran.Results = Ran RunScope.Partial @>

    // The bool collapses the first two cases in a way that loses the empty one entirely.
    test <@ allZeroMatch emptyRun = false @>
    test <@ allZeroMatch allZero = true @>

// `RunVerification.verifiedNothing` and the wire tokens are core API, pinned in
// EventTests.fs. Duplicating them here meant editing both files in lockstep.

// ── ProjectReference Include with an MSBuild property ────────────────────────
//
// `directReferences` resolved an `Include` by string-concatenating it onto the project
// directory, with no MSBuild property expansion, so a computed reference —
//
//   <SomeProject>$(MSBuildThisFileDirectory)../../Other/Other.fsproj</SomeProject>
//   <ProjectReference Include="$(SomeProject)" Condition="..." />
//
// — became a search for a file literally named `$(SomeProject)`. The gate then answered
// `InputsUndeterminable` and deferred the whole test run as "waiting on build", forever,
// on a perfectly fresh tree. Observed against TestPrune's own test project, which
// computes its optional Falco.UnionRoutes reference exactly this way.
//
// The fail-CLOSED behaviour must survive: an `Include` that genuinely cannot be resolved
// still has to be an error, or this reintroduces the fail-open hole the module exists to
// close. Both directions are asserted below.

let private writeProj (path: string) (contents: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path: string) |> ignore
    File.WriteAllText(path, contents)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ProjectReference Include is resolved through MSBuild properties`` () =
    withTempDir "af-msbuild-prop" (fun tmpDir ->
        let other = Path.Combine(tmpDir, "Other", "Other.fsproj")
        writeProj other "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>"

        // The shape that broke: the Include is a property, defined in the same file in
        // terms of another well-known MSBuild property.
        let main = Path.Combine(tmpDir, "Main", "Main.fsproj")

        writeProj
            main
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n\
             \  <PropertyGroup>\n\
             \    <OtherProject>$(MSBuildThisFileDirectory)../Other/Other.fsproj</OtherProject>\n\
             \  </PropertyGroup>\n\
             \  <ItemGroup>\n\
             \    <ProjectReference Include=\"$(OtherProject)\" />\n\
             \  </ItemGroup>\n\
             </Project>"

        match ArtifactFreshness.Cache().Closure main with
        | Ok refs ->
            // The real file, not a literal `$(OtherProject)`.
            test <@ refs |> List.exists (fun r -> Path.GetFileName r = "Other.fsproj") @>
        | Error e -> Assert.Fail($"a property-computed ProjectReference must resolve, got: %s{e}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unresolvable ProjectReference still fails closed`` () =
    // The positive control for the test above: if expansion made every reference
    // resolvable, the gate would answer "fresh" for a project whose inputs it cannot
    // determine.
    withTempDir "af-msbuild-missing" (fun tmpDir ->
        let main = Path.Combine(tmpDir, "Main", "Main.fsproj")

        writeProj
            main
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n\
             \  <ItemGroup>\n\
             \    <ProjectReference Include=\"../Nope/Nope.fsproj\" />\n\
             \  </ItemGroup>\n\
             </Project>"

        match ArtifactFreshness.Cache().Closure main with
        | Ok refs -> Assert.Fail($"a missing ProjectReference must NOT resolve, got: %A{refs}")
        | Error _ -> ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a CONDITIONAL ProjectReference to a missing project is optional, not undeterminable`` () =
    // The one trade-off this fix makes, so it gets its own test. A project guards an
    // optional sibling checkout with a Condition, and on a machine that has not cloned it
    // the file is absent — deferring the whole run over a reference the build correctly
    // ignores is the thing being fixed.
    withTempDir "af-cond-missing" (fun tmpDir ->
        let main = Path.Combine(tmpDir, "Main", "Main.fsproj")

        writeProj
            main
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n\
             \  <PropertyGroup>\n\
             \    <Optional>$(MSBuildThisFileDirectory)../Absent/Absent.fsproj</Optional>\n\
             \    <HaveIt Condition=\"Exists('$(Optional)')\">true</HaveIt>\n\
             \  </PropertyGroup>\n\
             \  <ItemGroup>\n\
             \    <ProjectReference Include=\"$(Optional)\" Condition=\"'$(HaveIt)' == 'true'\" />\n\
             \  </ItemGroup>\n\
             </Project>"

        match ArtifactFreshness.Cache().Closure main with
        | Ok refs ->
            // Skipped, not resolved, and not a phantom entry either.
            test <@ refs |> List.forall (fun r -> Path.GetFileName r <> "Absent.fsproj") @>
        | Error e -> Assert.Fail($"a conditional reference to an absent project must not be an error, got: %s{e}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an UNCONDITIONAL reference to an unexpandable property still fails closed`` () =
    // The other side of that trade-off. Nothing defines `$(Nope)`, so it stays unexpanded
    // and the path cannot exist — and with no Condition marking it optional, the gate must
    // still refuse.
    withTempDir "af-unexpandable" (fun tmpDir ->
        let main = Path.Combine(tmpDir, "Main", "Main.fsproj")

        writeProj
            main
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n\
             \  <ItemGroup>\n\
             \    <ProjectReference Include=\"$(Nope)\" />\n\
             \  </ItemGroup>\n\
             </Project>"

        match ArtifactFreshness.Cache().Closure main with
        | Ok refs -> Assert.Fail($"an unexpandable unconditional reference must fail closed, got: %A{refs}")
        | Error _ -> ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a self-referential property does not spin`` () =
    // A property defined in terms of itself never reaches a fixed point, so the expansion
    // loop is bounded; the bound turns it into an ordinary unresolvable path, which then
    // fails closed like any other.
    withTempDir "af-self-ref" (fun tmpDir ->
        let main = Path.Combine(tmpDir, "Main", "Main.fsproj")

        writeProj
            main
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n\
             \  <PropertyGroup>\n\
             \    <Loop>$(Loop)/x.fsproj</Loop>\n\
             \  </PropertyGroup>\n\
             \  <ItemGroup>\n\
             \    <ProjectReference Include=\"$(Loop)\" />\n\
             \  </ItemGroup>\n\
             </Project>"

        match ArtifactFreshness.Cache().Closure main with
        | Ok refs -> Assert.Fail($"a self-referential property must not resolve, got: %A{refs}")
        | Error _ -> ())

// ---------------------------------------------------------------------------
// case 1 — a STRUCTURAL change must MISS the BuildCompleted cache
// ---------------------------------------------------------------------------
//
// 2026-08-12: a test file plus its `<Compile Include=…>` was added, `fshw check`
// exited 0 with `outcome: green` and `scope: {kind: full, ranProjects: 6}`, and the 21
// new tests never executed. The BuildCompleted key is a merkle over the CHANGED
// SYMBOLS, and on a scan `BuildCompleted` is dispatched BEFORE the FCS pass — so that
// term is empty whatever the tree holds, the tree WITH the new file computes the same
// key as the tree without it, and the entry a previous green wrote replays. A replay
// skips the handler, so no run happens and the plugin's `LastCoverage` still describes
// the EARLIER run: the verdict reports that run's full-suite green over a tree it
// never saw.
//
// Driven through the plugin's REAL cache-key closure and a REAL project file on disk,
// not through `cacheKeyFor`'s thunks: the defect was that production never fed this
// input in, which a test supplying it by hand cannot see.

/// A minimal, well-formed `.fsproj` declaring `compiles` in order.
let private fsprojWithCompiles (compiles: string list) : string =
    let items =
        compiles
        |> List.map (fun f -> $"    <Compile Include=\"%s{f}\" />")
        |> String.concat "\n"

    $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n%s{items}\n  </ItemGroup>\n</Project>"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``adding a compile item moves the BuildCompleted cache key`` () =
    withTempDir "tp-structure-key" (fun tmpDir ->
        let projDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory projDir |> ignore
        let proj = Path.Combine(projDir, "Lib.fsproj")
        File.WriteAllText(proj, fsprojWithCompiles [ "A.fs" ])

        // Analysis-only (no test configs): with no runnable projects
        // `sessionHasTestEvidence` is vacuously true, so BuildCompleted HAS a key —
        // which is the value under test. With test configs a cold handler refuses the
        // cache outright and there would be nothing to compare.
        let handler =
            create (Path.Combine(tmpDir, "tp.db")) tmpDir None None None None None []

        let keyOf () =
            (handler.CacheKey.Value handler.Init) (BuildCompleted BuildSucceeded)

        let before = keyOf ()
        test <@ before.IsSome @>

        // POSITIVE CONTROL. "The key changed" is worth nothing from a key that changes
        // on every call — that would be a cache that never hits, not a cache that is
        // sound. On an untouched tree the key must be STABLE.
        test <@ keyOf () = before @>

        // The structural change: one new compile item. Nothing else moves — no symbol
        // has been checked, no build outcome differs, the queue is still empty.
        File.WriteAllText(proj, fsprojWithCompiles [ "A.fs"; "NewTests.fs" ])

        test <@ keyOf () <> before @>

        // ... and removing one moves it too: a DELETED test file must not replay the
        // green that ran it.
        File.WriteAllText(proj, fsprojWithCompiles [ "A.fs"; "NewTests.fs"; "More.fs" ])
        let three = keyOf ()
        File.WriteAllText(proj, fsprojWithCompiles [ "A.fs"; "NewTests.fs" ])
        test <@ keyOf () <> three @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the structure hash sees a compile item, not a source edit`` () =
    // The scope of the fix, pinned. Source EDITS are already covered by the symbol-diff
    // pipeline that runs after BuildCompleted and supersedes the entry; what that
    // pipeline cannot rescue is a file it has never seen. So the hash tracks the files
    // that DECLARE what is compiled and deliberately not their contents — otherwise
    // every keystroke would invalidate the whole test cache.
    withTempDir "tp-structure-scope" (fun tmpDir ->
        let projDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory projDir |> ignore
        let proj = Path.Combine(projDir, "Lib.fsproj")
        File.WriteAllText(proj, fsprojWithCompiles [ "A.fs" ])
        File.WriteAllText(Path.Combine(projDir, "A.fs"), "module A\nlet x = 1\n")

        let before = projectStructureHash tmpDir

        // A source edit: not a structural change.
        File.WriteAllText(Path.Combine(projDir, "A.fs"), "module A\nlet x = 2\n")
        test <@ projectStructureHash tmpDir = before @>

        // POSITIVE CONTROL — the same hash over the same tree DOES move for the input
        // it exists for, so the equality above is a scope statement and not a hash that
        // never changes.
        File.WriteAllText(proj, fsprojWithCompiles [ "A.fs"; "B.fs" ])
        test <@ projectStructureHash tmpDir <> before @>

        // Build output is excluded: a restore/rebuild dropping generated project files
        // under `obj/` must not invalidate every cached verdict in the repo.
        let objDir = Path.Combine(projDir, "obj")
        Directory.CreateDirectory objDir |> ignore
        let withItems = projectStructureHash tmpDir
        File.WriteAllText(Path.Combine(objDir, "Generated.fsproj"), fsprojWithCompiles [ "Z.fs" ])
        test <@ projectStructureHash tmpDir = withItems @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the structure hash sees EVERY MSBuild implicit import, not just Directory.Build.props`` () =
    // The list this hash walks was a private copy that knew about `Directory.Build.props`
    // and not about `Directory.Build.targets` or `Directory.Packages.props` — all three
    // are implicit imports on identical terms, and each can carry a `<Compile Include=…>`
    // that adds a file to every project in the repo. Two of the three doors were open.
    //
    // RED before the fix for the two new names: the hash was byte-identical across the
    // edit, so a tree that had just gained a repo-wide compile item computed the key of
    // the tree without it and replayed a green that never ran the new tests.
    withTempDir "tp-structure-imports" (fun tmpDir ->
        let projDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory projDir |> ignore
        File.WriteAllText(Path.Combine(projDir, "Lib.fsproj"), fsprojWithCompiles [ "A.fs" ])

        for name in FsHotWatch.StructureFiles.implicitImportNames do
            let path = Path.Combine(tmpDir, name)
            File.WriteAllText(path, "<Project />")
            let before = projectStructureHash tmpDir

            // POSITIVE CONTROL, before the claim: stable on an untouched tree.
            test <@ projectStructureHash tmpDir = before @>

            File.WriteAllText(path, "<Project><ItemGroup><Compile Include=\"Generated.fs\" /></ItemGroup></Project>")
            test <@ projectStructureHash tmpDir <> before @>)

// Built on the best-effort walk, a directory it could not see contributed nothing, so
// the hash did not move and the scan-skip guard replayed a project graph built from a
// tree it never fully saw. A hole is now an entry, as it is in `TreeHash`.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the structure hash MOVES when a directory beneath it cannot be read`` () =
    if not (OperatingSystem.IsWindows()) then
        withTempDir "tp-structure-unreadable" (fun tmpDir ->
            let projDir = Path.Combine(tmpDir, "src", "Lib")
            Directory.CreateDirectory projDir |> ignore
            File.WriteAllText(Path.Combine(projDir, "Lib.fsproj"), fsprojWithCompiles [ "A.fs" ])

            let before = projectStructureHash tmpDir
            // POSITIVE CONTROL: a clean tree hashes identically, walk after walk.
            test <@ projectStructureHash tmpDir = before @>

            let sealed' = Path.Combine(tmpDir, "src", "Sealed")
            Directory.CreateDirectory sealed' |> ignore
            // An EMPTY readable directory is not structure: the hash only moves below
            // because the directory becomes unreadable, not because it exists.
            test <@ projectStructureHash tmpDir = before @>

            File.SetUnixFileMode(sealed', UnixFileMode.None)

            try
                test <@ projectStructureHash tmpDir <> before @>
            finally
                File.SetUnixFileMode(
                    sealed',
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )

            // Readable again, the same tree hashes as it did: the hole was the only change.
            test <@ projectStructureHash tmpDir = before @>)

// ---------------------------------------------------------------------------
// case 4 — a DELETED file must not keep blocking the verdict
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unanalysable file that was DELETED stops blocking the verdict`` () =
    // `UnanalyzableFiles` entries leave only when the file analyses CLEANLY,
    // and a deleted file never analyses again — no `FileChecked`
    // will ever arrive for a path that is gone. So its warning was re-reported after
    // every test run for the rest of the daemon's life, and under the default
    // warn-fail policy it denied every check its green while ALSO widening every run to
    // the full suite. Deleting a file is not a defect in the tree.
    withTempDir "tp-deleted-unanalysable" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory srcDir |> ignore

        let stillHere = Path.Combine(srcDir, "StillBroken.fs")
        File.WriteAllText(stillHere, "module StillBroken\n")

        let deleted = Path.Combine(srcDir, "Gone.fs")

        let handler =
            create ":memory:" tmpDir (Some [ projConfig "ProjA" ]) None None None None []

        let entry (relPath: string) (file: string) =
            relPath,
            { RelPath = relPath
              File = file
              Reason = "FS3520: unexpected doc comment" }

        let stateWithBoth =
            { handler.Init with
                UnanalyzableFiles = Map.ofList [ entry "src/StillBroken.fs" stillHere; entry "src/Gone.fs" deleted ] }

        let ctx, _statuses, ledger = makeTestPruneRecordingCtx ()

        let greenRun =
            testsFinishedEvent [ "ProjA", passed false ] (fullSuiteLaunch [ "ProjA" ])

        let after = handler.Update ctx stateWithBoth greenRun |> Async.RunSynchronously

        // POSITIVE CONTROL FIRST. The warning for a file that IS still on disk is still
        // reported — so "the deleted one is absent" is a fact about deletion and not
        // about a detector that stopped firing. Without this the assertion below would
        // pass just as well if the ledger were empty for every reason.
        test <@ ledger.ContainsKey stillHere @>
        test <@ after.UnanalyzableFiles.ContainsKey "src/StillBroken.fs" @>

        // The finding: a path that no longer exists is neither a warning nor a reason to
        // widen the next run.
        test <@ not (ledger.ContainsKey deleted) @>
        test <@ not (after.UnanalyzableFiles.ContainsKey "src/Gone.fs") @>)

// =============================================================================
// the stale-artifact PREFLIGHT.
//
// `ArtifactFreshness.stale` was always right about WHAT was stale; it was asked too
// late. Its single call site sat inside the per-config body of the PARALLEL run loop,
// so a group-A project wrote its report before group B's staleness had been looked at
// — a three-minute partial-execution red that reads like progress.
//
// These tests are about ORDER, and they settle it with a file on disk rather than an
// assertion about intent: each runner is a real `sh` process that `touch`es a marker.
// A marker that exists is a suite that ran. Nothing here trusts a log line.
// =============================================================================

/// A synthetic two-project repo in the real MSBuild output layout, with runners that
/// leave evidence. `Common` is referenced by both test projects and its DLL is copied
/// into each of their output dirs — the copy that goes stale in the field.
type private PreflightSynth =
    { Root: string
      P1Proj: string
      P2Proj: string
      P1Marker: string
      P2Marker: string
      P2Src: string
      P2Dll: string
      CommonDll: string
      CommonCopyInP2: string
      BuiltAt: DateTime }

let private preflightSynth (root: string) : PreflightSynth =
    let builtAt = DateTime.UtcNow.AddHours(-1.0)
    let sourcedAt = builtAt.AddMinutes(-10.0)

    let commonDir = Path.Combine(root, "Common")
    let commonOut = p [ commonDir; "bin"; "Debug"; "net10.0" ]

    writeAt (Path.Combine(commonDir, "Common.fsproj")) "<Project Sdk=\"Microsoft.NET.Sdk\" />" sourcedAt
    writeAt (Path.Combine(commonDir, "Common.fs")) "module Common" sourcedAt
    writeAt (Path.Combine(commonOut, "Common.dll")) "COMMON-V2" builtAt

    let mkTestProject (name: string) =
        let dir = Path.Combine(root, name)
        let out = p [ dir; "bin"; "Debug"; "net10.0" ]

        writeAt
            (Path.Combine(dir, $"{name}.fsproj"))
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <ProjectReference Include=\"../Common/Common.fsproj\" />\n  </ItemGroup>\n</Project>"
            sourcedAt

        writeAt (Path.Combine(dir, $"{name}.fs")) $"module {name}" sourcedAt
        writeAt (Path.Combine(out, name)) "" builtAt // apphost — the presence probe's target
        writeAt (Path.Combine(out, $"{name}.dll")) "" builtAt
        writeAt (Path.Combine(out, "Common.dll")) "COMMON-V2" builtAt // a CURRENT copy
        dir, out

    let p1Dir, _ = mkTestProject "P1"
    let p2Dir, p2Out = mkTestProject "P2"

    { Root = root
      P1Proj = Path.Combine(p1Dir, "P1.fsproj")
      P2Proj = Path.Combine(p2Dir, "P2.fsproj")
      P1Marker = Path.Combine(root, "p1-ran")
      P2Marker = Path.Combine(root, "p2-ran")
      P2Src = Path.Combine(p2Dir, "P2.fs")
      P2Dll = Path.Combine(p2Out, "P2.dll")
      CommonDll = Path.Combine(commonOut, "Common.dll")
      CommonCopyInP2 = Path.Combine(p2Out, "Common.dll")
      BuiltAt = builtAt }

/// A runner that leaves proof it ran, and carries the `--project` the freshness gate
/// derives its target from. `sh` ignores the trailing args (they become positional
/// params of the `-c` script), so the process is a plain `touch` either way.
let private markerRunner (project: string) (marker: string) (projFile: string) : TestConfig =
    { Project = project
      Command = "sh"
      Args = $"-c \"touch {marker}; exit 0\" run --project {projFile} --no-build"
      Group = "default"
      Environment = []
      FilterTemplate = None
      ClassJoin = " "
      TimeoutSec = None
      ReportVerificationFormat = Disabled
      Starvation = None
      CheckSkip = None
      NameHungTests = false
      Weight = 1.0
      AlwaysClasses = [] }

/// Drive one real run of both projects and return the repo root's marker facts.
/// Seeds a covering symbol per project and a pending queue naming both, so a
/// `BuildCompleted` runs BOTH — the two-suite shape the ordering bug needs.
let private drivePreflightRunWithHost (tmpDir: string) (s: PreflightSynth) =
    let dbPath = Path.Combine(tmpDir, "tp.db")
    let db = Database.create dbPath
    // DISTINCT source files per symbol: two symbols sharing one file collapse into a
    // single affected test, which would select only ONE project and quietly turn the
    // "the fresh project did not run" assertion into "the fresh project was never
    // selected" — a test that passes for the wrong reason.
    PendingQueueHelpers.seedCoveredSymbol db "Lib.a" "A.fs" "P1" "P1Tests" "aTest"
    PendingQueueHelpers.seedCoveredSymbol db "Lib.b" "B.fs" "P2" "P2Tests" "bTest"
    FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.a"; "Lib.b" ])

    let configs =
        [ markerRunner "P1" s.P1Marker s.P1Proj; markerRunner "P2" s.P2Marker s.P2Proj ]

    let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
    let handler = create dbPath tmpDir (Some configs) None None None None []
    host.RegisterHandler(handler)

    let await = beginAwaitNextTerminal host "test-prune"
    host.EmitBuildCompleted(BuildSucceeded)
    await.Wait(TimeSpan.FromSeconds 25.0) |> ignore
    waitForQuiescent host 5000
    host

/// Drive one real run and discard the host — for the tests whose evidence is on disk.
let private drivePreflightRun (tmpDir: string) (s: PreflightSynth) =
    drivePreflightRunWithHost tmpDir s |> ignore

/// POSITIVE CONTROL, and it comes first on purpose. Every assertion below about a
/// suite NOT running is worthless without it: a preflight that refused everything —
/// or a harness that never launched anything — would satisfy those tests trivially.
/// This pins that the very same path DOES run both suites when the tree is fresh.
[<Fact(Timeout = 40000)>]
let ``POSITIVE CONTROL — a fresh tree runs every suite`` () =
    withTempDir "tp-preflight-fresh" (fun tmpDir ->
        let s = preflightSynth tmpDir
        drivePreflightRun tmpDir s

        // Both processes really ran. This is the control the refusal tests lean on.
        test <@ File.Exists s.P1Marker @>
        test <@ File.Exists s.P2Marker @>)

/// THE ORDERING TEST. P2's source is edited after its assembly was compiled — the
/// unhealable `AssemblyOlderThanSource` case, which only a real build can clear.
///
/// RED BEFORE THE FIX: with the freshness gate living inside the parallel per-config
/// body, P1 was examined, found fresh and LAUNCHED, and only then was P2 examined and
/// deferred — so `p1-ran` existed and this test failed on its first assertion. That is
/// the three-minute partial-execution red, reproduced in miniature.
[<Fact(Timeout = 40000)>]
let ``a stale project refuses the run BEFORE any suite executes`` () =
    withTempDir "tp-preflight-stale" (fun tmpDir ->
        let s = preflightSynth tmpDir

        // The trigger from the field: a source edit under a live daemon. P2's compile
        // has not run since, so its assembly cannot be trusted.
        File.SetLastWriteTimeUtc(s.P2Src, s.BuiltAt.AddMinutes 30.0)

        drivePreflightRun tmpDir s

        // NOTHING launched — not the stale project, and not the fresh one either.
        // A run whose tree is provably not built cannot reach a green verdict, so
        // spending minutes on the projects that happen to be fresh buys nothing but
        // the appearance of progress.
        test <@ not (File.Exists s.P2Marker) @>
        test <@ not (File.Exists s.P1Marker) @>)

/// The heal, end to end. P2's copy of `Common.dll` holds bytes no current build output
/// holds — the same-timestamp/different-bytes inversion MSBuild's incremental copy
/// leaves behind. The repair is provably complete (write the origin's bytes across),
/// so the preflight fixes it, re-reads the bytes, and lets the run proceed.
///
/// RED BEFORE THE FIX: P2 was deferred as "waiting on build" and never ran, so
/// `p2-ran` was absent. Nothing repaired anything.
[<Fact(Timeout = 40000)>]
let ``a stale build-output COPY is repaired and the run proceeds`` () =
    withTempDir "tp-preflight-heal" (fun tmpDir ->
        let s = preflightSynth tmpDir

        // The inversion: different bytes, and the mtime MSBuild would compare as equal,
        // so no plain incremental build re-copies it.
        File.WriteAllText(s.CommonCopyInP2, "COMMON-V1-STALE")
        File.SetLastWriteTimeUtc(s.CommonCopyInP2, s.BuiltAt)

        drivePreflightRun tmpDir s

        // Repaired, so BOTH suites ran ...
        test <@ File.Exists s.P1Marker @>
        test <@ File.Exists s.P2Marker @>

        // ... the bytes are the origin's ...
        test <@ File.ReadAllText s.CommonCopyInP2 = File.ReadAllText s.CommonDll @>

        // ... and the repair was RECORDED, not just done. A heal that fires every run
        // is itself the finding, and nobody greps history for it.
        let ledger = FsHotWatch.TestPrune.StaleArtifactPreflight.loadLedger tmpDir
        test <@ ledger |> List.exists (fun r -> r.File = s.CommonCopyInP2) @>)

/// END TO END, through the ledger the CLI actually reads. AC2's "states the concrete
/// remedy" is about the message an operator ACTS on, and for a `check` that is the
/// top-level verdict line — which, before this rework, said "a test project's build
/// artifact was not produced … re-run once the build settles" and pointed at `fshw
/// confirm`. Every clause of that is wrong here: the artifact WAS produced, re-running
/// returns the identical refusal, and `fshw confirm` spends a full gate cycle to reach
/// it. So this asserts the whole chain — real run → real ledger entry →
/// `BuildWait.classify` — rather than any one link.
[<Fact(Timeout = 40000)>]
let ``an unrepairable stale tree reaches the CLI as StaleOutput, not as a build-ordering defer`` () =
    withTempDir "tp-preflight-classify" (fun tmpDir ->
        let s = preflightSynth tmpDir
        // The unhealable case: P2's source was edited after its assembly was compiled.
        File.SetLastWriteTimeUtc(s.P2Src, s.BuiltAt.AddMinutes 30.0)

        let host = drivePreflightRunWithHost tmpDir s

        test <@ not (File.Exists s.P1Marker) @>
        test <@ not (File.Exists s.P2Marker) @>

        let deferrals =
            host.GetErrors()
            |> Map.toList
            |> List.collect snd
            |> List.filter (fun (_, e) -> FsHotWatch.ErrorLedger.ErrorEntry.isWaitingOnBuild e)

        test <@ not (List.isEmpty deferrals) @>

        // The message the CLI classifies on — from the run, not hand-written.
        let messages = deferrals |> List.map (fun (_, e) -> e.Message)

        // THE OPERATOR-FACING MESSAGE, derived the way the CLI derives it: classify the
        // ledger, take the verdict, read the reason. Asserting on the reason rather than
        // on the classifier is deliberate — the defect was never "the enum is wrong", it
        // was "the person reading this is sent to run the wrong command".
        let outcome =
            FsHotWatch.Cli.CheckVerdict.CheckOutcome.WaitingOnBuild(
                FsHotWatch.Cli.CheckVerdict.BuildWait.staleDeferrals (
                    FsHotWatch.Cli.CheckVerdict.BuildWait.classify messages
                )
            )

        match
            FsHotWatch.Cli.Verdict.outcomeOfCheck
                (FsHotWatch.Cli.DaemonConfig.DaemonLog.under FsHotWatch.Cli.DaemonConfig.DefaultLogDir)
                outcome
        with
        | FsHotWatch.Cli.Verdict.Incomplete reason ->
            // Names the affected project, and the command that actually repairs it.
            test <@ reason.Contains "P2" @>
            test <@ reason.Contains "dotnet build" @>
            test <@ reason.Contains "--no-incremental" @>

            // And names the projects to ACT on, not every project the refusal deferred.
            // P1 is fresh and was deferred only because the run was refused as a whole —
            // listing it would be the over-listing that made the headline unreadable in
            // the first place. Its own deferral still names P2 as the cause.
            test <@ not (reason.Contains "P1") @>

            // And no longer asserts the cause that is FALSE here — the artifact WAS
            // produced — nor prescribes the two remedies that cannot clear it.
            test <@ not (reason.Contains "was not produced") @>
            test <@ not (reason.Contains "re-run once the build settles") @>
        | other -> failwith $"a stale build-output refusal must stay incomplete, got %A{other}"

        // The DETAIL stops asserting the wrong cause too. It used to read "This is a
        // build-ordering issue, not a test failure" for every defer — advice that costs
        // a gate cycle when the tree is stale rather than merely early.
        let staleDetails =
            deferrals
            |> List.filter (fun (_, e) -> FsHotWatch.TestPrune.StaleArtifactPreflight.isStaleOutputDeferral e.Message)
            |> List.choose (fun (_, e) -> e.Detail)

        test <@ not (List.isEmpty staleDetails) @>
        test <@ staleDetails |> List.forall (fun d -> not (d.Contains "build-ordering issue")) @>
        test <@ staleDetails |> List.forall (fun d -> d.Contains "build OUTPUT is stale") @>)

/// POSITIVE CONTROL for the classification: the OTHER defer — a build artifact that
/// genuinely was not produced — must keep classifying as `ArtifactNotProduced`, because
/// for it "re-run once the build settles" is correct advice and replacing it would be a
/// regression wearing a fix's clothes. Without this, a classifier that answered
/// `StaleOutput` to everything would pass the test above.
[<Fact(Timeout = 15000)>]
let ``an apphost-missing defer still classifies as a build-ordering wait`` () =
    let deferred: TestResults =
        { Results = Map.ofList [ "P2", TestsDeferred "apphost not produced; tests did not run" ]
          Elapsed = TimeSpan.Zero }

    let messages =
        failuresOf noRunLog noReport Map.empty deferred
        |> List.map (fun f -> f.Entry.Message)

    test <@ not (List.isEmpty messages) @>

    test
        <@
            FsHotWatch.Cli.CheckVerdict.BuildWait.classify messages = FsHotWatch.Cli.CheckVerdict.BuildWait.ArtifactNotProduced
        @>

// ---------------------------------------------------------------------------
// TEST-PRUNE's own cold-vs-cached ledger parity
// ---------------------------------------------------------------------------

[<Fact(Timeout = 60000)>]
let ``a cached test-prune replay clears the whole ledger, exactly as its real run does`` () =
    // THIS PLUGIN IS THE OPPOSITE CASE, and asserting the same thing here as for
    // build / file-command would paper over the difference.
    //
    // `reportOutstanding` is test-prune's ONLY path to the ledger, and it clears the
    // slate wholesale (`ClearAllErrors`) before re-reporting the outstanding set. So a
    // finding about a file outside the run is not "preserved" here — a real run
    // deletes it, on purpose, and a replay that preserved it would be the FALSE RED
    // the fix's risk inverts towards: findings accumulating across replays because
    // the replay stopped doing what the run did.
    //
    // The framework captures that wholesale clear as a `("*", [])` marker, which is
    // exactly why deleting the blanket pre-replay `ClearPlugin` was safe: the run that
    // really cleared everything already says so in its own captured errors. This test
    // is what proves that claim about the plugin that actually relies on it.
    withTempDir "tp-parity" (fun tmpDir ->
        // the cache key is salted by full-suite widening, and a repo with
        // no baseline widens its first run; seed one so the second dispatch replays.
        seedBaseline tmpDir [ "TestProject" ]

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        let host = PluginHost(Unchecked.defaultof<_>, tmpDir, taskCache = cache)

        // Exit 0 with no parseable report is a PASS (`decideTestOutcome`'s clean-exit
        // arm), so the run leaves nothing outstanding — which is what lets the entry
        // be cacheable at all.
        let configs =
            [ { Project = "TestProject"
                Command = "echo"
                Args = "tests passed"
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let handler =
            create (Path.Combine(tmpDir, "tp.db")) tmpDir (Some configs) None None None None []

        host.RegisterHandler(handler)

        // COLD.
        seedOutOfBatch host "test-prune"
        test <@ ledgerHasOutOfBatch host "test-prune" @>

        host.EmitBuildCompleted(BuildSucceeded)
        waitForTerminalStatus host "test-prune" 30000
        let settled = waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 30000
        test <@ settled @>
        let coldSummary = terminalSummaryOf host "test-prune"
        test <@ not (coldSummary.Contains "(cached)") @>

        let cold = ledgerSlice host "test-prune"

        // The real run really did wipe it. Asserted, not assumed — if it did not, the
        // cached assertion below would be pinning the wrong behaviour.
        test <@ not (ledgerHasOutOfBatch host "test-prune") @>

        // WARM. Re-seed so the replay has something to destroy: without this the
        // "sentinel is gone" assertion below would hold trivially, since the cold run
        // already removed it.
        seedOutOfBatch host "test-prune"
        test <@ ledgerHasOutOfBatch host "test-prune" @>

        host.EmitBuildCompleted(BuildSucceeded)
        let replayed = waitForCachedReplay host "test-prune" 30000
        test <@ replayed @>

        let cached = ledgerSlice host "test-prune"

        // The replay honoured the captured `("*", [])` and cleared it too ...
        test <@ not (ledgerHasOutOfBatch host "test-prune") @>
        // ... landing the ledger in exactly the state the real run landed it in.
        test <@ cached = cold @>)

// ---------------------------------------------------------------------------
// Check-vs-confirm comparison rework — retaining the selection `confirm` widens past,
// and asking whether it would have reached a failure.
//
// `confirm` sends `set-scope full` BEFORE the scan that provokes the run, so the impact
// selection is computed at the launch chokepoint and thrown away in the same breath.
// Retaining it is what turns each confirm into a same-tree sample instead of a positive
// assertion that nothing was compared.
// ---------------------------------------------------------------------------

let private seamProjects =
    [ testConfigNamed "Alpha.Tests"
      testConfigNamed "Beta.Tests"
      testConfigNamed "Gamma.Tests" ]

let private seamFailure (project: string) (cls: string option) : OutstandingFailure =
    { Project = project
      Class = cls
      Method = cls |> Option.map (fun _ -> "failed method")
      File = "tests/X.fs"
      Entry = FsHotWatch.ErrorLedger.ErrorEntry.error $"%s{project}: 1 test(s) failed" }

[<Fact(Timeout = 15000)>]
let ``the would-have-run selection drops the FULL-SUITE widening and keeps every other one`` () =
    // The load-bearing line. Remove too much and the projection models a `check` narrower
    // than the one that runs, and reports misses the selector never made; remove too
    // little and every project is selected, the projection agrees with everything, and
    // the sample is worthless.
    let symbolAffected = Map.ofList [ "Alpha.Tests", [ "Alpha.OneTests" ] ]

    let selection =
        wouldHaveRunSelection seamProjects symbolAffected Set.empty Set.empty false

    test <@ selection = Map.ofList [ "Alpha.Tests", ProjectClasses(Set.ofList [ "Alpha.OneTests" ]) ] @>

    // The coarse fallback for unanalysable files fires in the inner loop
    // too, so it SURVIVES the projection — as a whole-project run, which is what it is.
    let withCoarse =
        wouldHaveRunSelection seamProjects symbolAffected (Set.ofList [ "Beta.Tests" ]) Set.empty false

    test <@ Map.tryFind "Beta.Tests" withCoarse = Some ProjectInFull @>
    test <@ Map.tryFind "Alpha.Tests" withCoarse = Some(ProjectClasses(Set.ofList [ "Alpha.OneTests" ])) @>
    test <@ Map.containsKey "Gamma.Tests" withCoarse |> not @>

    // An UNREADABLE pending-verification ledger widens `check` to the
    // whole suite as well, and must therefore widen the projection.
    let withUnreadableLedger =
        wouldHaveRunSelection seamProjects symbolAffected Set.empty Set.empty true

    test <@ withUnreadableLedger |> Map.forall (fun _ sel -> sel = ProjectInFull) @>
    test <@ withUnreadableLedger.Count = 3 @>

[<Fact(Timeout = 15000)>]
let ``the would-have-run selection retains a runtime-only project's reach`` () =
    // There is deliberately no AST-selected class for Beta. Runtime coverage is
    // the only reason check would launch it, and it must launch the whole project.
    // Dropping this input makes the same-tree confirm comparison falsely report
    // Beta's red as a selector miss.
    let selection =
        wouldHaveRunSelection
            seamProjects
            (Map.ofList [ "Alpha.Tests", [ "Alpha.OneTests" ] ])
            Set.empty
            (Set.ofList [ "Beta.Tests" ])
            false

    test <@ Map.tryFind "Beta.Tests" selection = Some ProjectInFull @>

    let reach =
        CheckReach.classify (Some selection) [ seamFailure "Beta.Tests" (Some "Beta.RuntimeOnlyTests") ]

    test <@ reach = ReachedAFailure [ "Beta.Tests" ] @>

[<Fact(Timeout = 15000)>]
let ``scopeOfSelection describes what check would have covered, and never rounds up`` () =
    let projects = seamProjects |> List.map (fun c -> c.Project)

    test <@ scopeOfSelection projects Map.empty = ScopeNone 3 @>

    test
        <@
            scopeOfSelection projects (seamProjects |> List.map (fun c -> c.Project, ProjectInFull) |> Map.ofList) = ScopeFull
                3
        @>

    // Every project selected, but one of them under a class filter — NOT a full suite.
    let allButFiltered =
        [ "Alpha.Tests", ProjectClasses(Set.ofList [ "X" ])
          "Beta.Tests", ProjectInFull
          "Gamma.Tests", ProjectInFull ]
        |> Map.ofList

    test <@ scopeOfSelection projects allButFiltered = ScopeFiltered(3, 3) @>
    test <@ scopeOfSelection projects (Map.ofList [ "Alpha.Tests", ProjectInFull ]) = ScopeFiltered(1, 3) @>

[<Fact(Timeout = 15000)>]
let ``CheckReach.classify decides reach per failure, and refuses what it cannot decide`` () =
    let inFull = Map.ofList [ "Alpha.Tests", ProjectInFull ]

    let filtered =
        Map.ofList [ "Alpha.Tests", ProjectClasses(Set.ofList [ "Alpha.OneTests" ]) ]

    // Nothing failed: there was no failure for a selection to miss.
    test <@ CheckReach.classify (Some inFull) [] = NoFailuresToReach @>

    // A project the selection never launches — the ordinary miss.
    let projectMiss =
        CheckReach.classify (Some inFull) [ seamFailure "Beta.Tests" (Some "Beta.OneTests") ]

    test
        <@
            projectMiss = ReachedNoFailure
                [ { Project = "Beta.Tests"
                    Class = "Beta.OneTests"
                    Cause = MissCause.ProjectNotSelected } ]
        @>

    // A project it launches in full reaches every failure in it, named class or not.
    test
        <@
            CheckReach.classify (Some inFull) [ seamFailure "Alpha.Tests" (Some "Alpha.TwoTests") ] = ReachedAFailure
                [ "Alpha.Tests" ]
        @>

    test <@ CheckReach.classify (Some inFull) [ seamFailure "Alpha.Tests" None ] = ReachedAFailure [ "Alpha.Tests" ] @>

    // A class-filtered project reaches the failure only when the class is in the filter.
    test
        <@
            CheckReach.classify (Some filtered) [ seamFailure "Alpha.Tests" (Some "Alpha.OneTests") ] = ReachedAFailure
                [ "Alpha.Tests" ]
        @>

    let classMiss =
        CheckReach.classify (Some filtered) [ seamFailure "Alpha.Tests" (Some "Alpha.TwoTests") ]

    test
        <@
            classMiss = ReachedNoFailure
                [ { Project = "Alpha.Tests"
                    Class = "Alpha.TwoTests"
                    Cause = MissCause.ClassNotInFilter } ]
        @>

    // A PROJECT-LEVEL red (a timeout, an errored host, unparseable output) names no
    // class, so a class-filtered selection cannot be asked whether it reaches it. Refused
    // rather than guessed — guessing "not reached" invents a missed failure, guessing
    // "reached" invents an agreement.
    match CheckReach.classify (Some filtered) [ seamFailure "Alpha.Tests" None ] with
    | ReachUnknown reason -> test <@ reason.Contains "names no test class" @>
    | other -> failwithf "a project-level red under a class filter must be UNKNOWN, got %A" other

    // ONE undecidable failure poisons the whole reading, even beside a decided one: the
    // question is about the RUN, and a run we cannot fully account for is not a sample.
    match
        CheckReach.classify
            (Some filtered)
            [ seamFailure "Alpha.Tests" (Some "Alpha.OneTests")
              seamFailure "Alpha.Tests" None ]
    with
    | ReachUnknown _ -> ()
    | other -> failwithf "an undecidable failure beside a decided one must be UNKNOWN, got %A" other

    // No retained selection at all (a forced re-run, an aborted run, a skip): there is
    // nothing to project through, and `Selection` must NOT be used as a stand-in — under
    // full-suite scope it names every project in full and would agree forever.
    match CheckReach.classify None [ seamFailure "Alpha.Tests" (Some "Alpha.OneTests") ] with
    | ReachUnknown reason -> test <@ reason.Contains "no retained impact selection" @>
    | other -> failwithf "a run with no retained selection must be UNKNOWN, got %A" other

[<Theory(Timeout = 15000)>]
[<InlineData("Database.Tests failed but wrote no current-run CTRF report")>]
[<InlineData("Database.Tests's CTRF failed rows do not reconcile to its summary")>]
[<InlineData("Database.Tests's CTRF report could not be read")>]
let ``incomplete failure evidence cannot become a selection alarm`` reason =
    let selection = Some(Map.ofList [ "Unit.Tests", ProjectInFull ])
    let reach, recall = CheckReach.classifyEvidence selection (Error reason)

    test <@ reach = ReachUnknown reason @>
    test <@ recall = RecallNotMeasurable reason @>

[<Fact(Timeout = 15000)>]
let ``complete evidence preserves genuine mass selection misses`` () =
    let selection = Some(Map.ofList [ "Unit.Tests", ProjectInFull ])

    let failures =
        [ 1..600 ]
        |> List.map (fun index -> seamFailure "Database.Tests" (Some $"Database.Case%d{index}"))

    let reach, _ = CheckReach.classifyEvidence selection (Ok failures)

    match reach with
    | ReachedNoFailure missed -> test <@ missed.Length = 600 @>
    | other -> failwithf "complete mass misses remain actionable, got %A" other

[<Fact(Timeout = 15000)>]
let ``failure recall is an exact numerator over full-run failures and never vacuous`` () =
    let selection =
        Map.ofList
            [ "Alpha.Tests", ProjectClasses(Set.ofList [ "Alpha.OneTests" ])
              "Beta.Tests", ProjectClasses(Set.ofList [ "Beta.OtherTests" ]) ]

    let failures =
        [ seamFailure "Alpha.Tests" (Some "Alpha.OneTests")
          seamFailure "Beta.Tests" (Some "Beta.MissedTests") ]

    test <@ CheckReach.measure (Some selection) failures = RecallMeasured(1, 2, 1.0, false) @>

    let interventionSelection =
        Map.ofList
            [ "Alpha.Tests", ProjectClasses(Set.ofList [ "Alpha.OneTests" ])
              "Beta.Tests", ProjectClasses(Set.ofList [ "Beta.MissedTests" ]) ]

    test <@ CheckReach.measure (Some interventionSelection) failures = RecallMeasured(2, 2, 1.0, true) @>

    match CheckReach.measure (Some selection) [] with
    | RecallNotMeasurable reason -> test <@ reason.Contains("denominator is zero") @>
    | measured -> Assert.Fail($"a zero-denominator sample cannot claim recall, got %A{measured}")

[<Fact(Timeout = 15000)>]
let ``failure recall requires every observed failure to be decidable`` () =
    let inFull = Map.ofList [ "Alpha.Tests", ProjectInFull ]

    match CheckReach.measure (Some inFull) [ seamFailure "Alpha.Tests" None ] with
    | RecallNotMeasurable reason -> test <@ reason.Contains("exact failing-test denominator") @>
    | measured -> Assert.Fail($"an undecidable failure cannot enter a recall denominator, got %A{measured}")

// ---------------------------------------------------------------------------
// a red project's ledger slice is a SUM, not a PRODUCT.
//
// `failuresOf` used to attach `output` — the whole captured project run — to every
// parsed per-test failure. In one observed incident that made one project's
// ledger slice 753 × 48 MB: ~36 GB, from a plugin holding a single string. It is
// invisible in the daemon's own heap (every entry is the same reference) and fatal the
// moment any mirror of the ledger writes each entry's copy out — which is exactly where
// seven finished merge gates died.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 30000)>]
let ``failuresOf does not attach the whole project output to every parsed failure`` () =
    let failures = 200
    let noise = String.replicate 40_000 "n"

    let output =
        [ yield noise
          for i in 1..failures do
              yield $"  failed Some.Suite%d{i}.the test (0ms)" ]
        |> String.concat "\n"

    let results: TestResults =
        { Results = Map.ofList [ "ProjA", TestsFailed(output, false, TimeSpan.Zero) ]
          Elapsed = TimeSpan.Zero }

    let entries = failuresOf noRunLog noReport Map.empty results

    // Every failure is still FILED — this bound may not be bought by losing reds.
    test <@ entries.Length = failures @>

    let totalChars =
        entries
        |> List.sumBy (fun f ->
            f.Entry.Message.Length
            + (f.Entry.Detail |> Option.map String.length |> Option.defaultValue 0))

    // The law: the slice is bounded by the failures PLUS the output, never their
    // product. Before this fix the same input produced 200 × 40,000 = 8,000,000 chars.
    test <@ totalChars < output.Length @>

[<Fact(Timeout = 15000)>]
let ``failuresOf still carries the whole output when NO test could be named`` () =
    // The one arm where that text is the entry's own subject: nothing named a test, so
    // the run itself is all the reader has. ONE entry, so it is carried once.
    let output = "the host said something unparseable\n" + String.replicate 5_000 "z"

    let results: TestResults =
        { Results = Map.ofList [ "ProjA", TestsFailed(output, false, TimeSpan.Zero) ]
          Elapsed = TimeSpan.Zero }

    let entry =
        (failuresOf noRunLog noReport Map.empty results |> List.exactlyOne).Entry

    test <@ entry.Detail = Some output @>

[<Fact>]
let ``receipt identity follows actual source bytes and refuses an unavailable tree`` () =
    withTempDir "receipt-input-tree" (fun root ->
        let sourceDir = Path.Combine(root, "src")
        Directory.CreateDirectory sourceDir |> ignore
        let source = Path.Combine(sourceDir, "Value.fs")
        File.WriteAllText(source, "module Value\nlet answer = 1\n")
        let before = ReceiptInputTree.read root
        Assert.True(before.IsSome)
        test <@ ReceiptInputTree.matches before (ReceiptInputTree.read root) @>
        File.WriteAllText(source, "module Value\nlet answer = 2\n")
        test <@ not (ReceiptInputTree.matches before (ReceiptInputTree.read root)) @>
        test <@ not (ReceiptInputTree.matches before None) @>
        test <@ ReceiptInputTree.read (Path.Combine(root, "absent")) = None @>)

let private receiptScope repoRoot (handler: PluginHandler<TestPruneState, TestPruneMsg>) state =
    let command = handler.Commands |> List.find (fst >> (=) "test-scope") |> snd

    let ctx: CommandCtx<TestPruneMsg> =
        { RepoRoot = repoRoot
          Log = ignore
          Post = ignore
          EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
          IsRunning = fun _ -> false
          ProjectGraph = ProjectGraphAccessor.none }

    PluginCommand.invoke command ctx state [||]
    |> Async.RunSynchronously
    |> FsHotWatch.Cli.IpcParsing.parseTestRunReport

let private partialReceiptRun repoRoot =
    // One whole project from a two-project configuration is genuine filtered scope.
    testsFinishedEvent [ "ProjA", passed false ] (fullSuiteLaunch [ "ProjA" ] |> bindReceiptTree repoRoot)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``same-input already-verified drain retains a filtered receipt`` () =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ran = partialReceiptRun repoRoot

        let zero =
            { emptyLaunch with
                ZeroSelection = ZeroSelection.AlreadyVerified }
            |> bindReceiptTree repoRoot
            |> testsFinishedEvent []

        let _, _, _, final = driveRuns handler [ ran; zero ]
        let report = receiptScope repoRoot handler final

        let runId =
            match ran with
            | Custom(TestsFinished(_, completed, _)) -> completed.RunId
            | _ -> failwith "expected run"

        test <@ report.RunId = Some runId @>
        test <@ report.Scope = FsHotWatch.Cli.IpcParsing.ImpactFiltered(1, 2) @>)

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``source changes before completion or after completion invalidate receipt scope`` beforeCompletion =
    withReceiptSource (fun repoRoot source ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ran = partialReceiptRun repoRoot

        let change () =
            File.WriteAllText(source, "module Value\nlet answer = 2\n")

        if beforeCompletion then
            change ()

        let _, _, _, final = driveRuns handler [ ran ]

        if not beforeCompletion then
            test <@ (receiptScope repoRoot handler final).Scope = FsHotWatch.Cli.IpcParsing.ImpactFiltered(1, 2) @>
            change ()

        let report = receiptScope repoRoot handler final
        test <@ report.RunId.IsNone @>

        match report.Scope with
        | FsHotWatch.Cli.IpcParsing.NoTestsRun _ -> ()
        | other -> Assert.Fail($"changed bytes retained positive scope: {other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unreadable source cannot expose an earlier passing receipt`` () =
    withReceiptSource (fun repoRoot source ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let _, _, _, final = driveRuns handler [ partialReceiptRun repoRoot ]
        test <@ (receiptScope repoRoot handler final).Scope = FsHotWatch.Cli.IpcParsing.ImpactFiltered(1, 2) @>

        use locked =
            new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None)

        test <@ ReceiptInputTree.read repoRoot = None @>
        test <@ (receiptScope repoRoot handler final).RunId.IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an aborted same-input run cannot reuse an earlier passing receipt`` () =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ran = partialReceiptRun repoRoot

        let aborted =
            match testsFinishedEvent [] (emptyLaunch |> bindReceiptTree repoRoot) with
            | Custom(TestsFinished(started, completed, launch)) ->
                Custom(
                    TestsFinished(
                        started,
                        { completed with
                            Outcome = Aborted "owned runner cancelled" },
                        launch
                    )
                )
            | _ -> failwith "expected run"

        let _, _, _, final = driveRuns handler [ ran; aborted ]

        match (receiptScope repoRoot handler final).Scope with
        | FsHotWatch.Cli.IpcParsing.NoTestsRun _ -> ()
        | other -> Assert.Fail($"aborted run retained positive scope: {other}"))

let private runIdOf (event: PluginEvent<TestPruneMsg>) =
    match event with
    | Custom(TestsFinished(_, completed, _)) -> completed.RunId
    | _ -> failwith "expected TestsFinished"

/// The completion that used to discard an earned receipt: zero tests selected because the change
/// was already verified, and a launch whose `InputTreeHash` is `None` — the receipt-tree
/// read skipped or could not read an entry, so the launch never bound the tree it ran
/// on. Before the fix this wrote an unbound receipt over the earned one.
let private unboundQuietCompletion () =
    let event =
        { emptyLaunch with
            ZeroSelection = ZeroSelection.AlreadyVerified }
        |> testsFinishedEvent []

    match event with
    | Custom(TestsFinished(_, _, launch)) -> test <@ launch.InputTreeHash = None @>
    | _ -> ()

    event

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unbound quiet completion on an unchanged tree keeps the earned receipt`` () =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ran = partialReceiptRun repoRoot
        let earnedRunId = runIdOf ran

        // Positive control: the bound impacted pass alone IS served. If this fails the
        // receipt was never earned and the property under test is binding, not retention.
        let _, _, _, afterRan = driveRuns handler [ ran ]
        test <@ (receiptScope repoRoot handler afterRan).RunId = Some earnedRunId @>

        let _, _, _, final = driveRuns handler [ ran; unboundQuietCompletion () ]
        let report = receiptScope repoRoot handler final

        test <@ report.RunId = Some earnedRunId @>
        test <@ report.Scope = FsHotWatch.Cli.IpcParsing.ImpactFiltered(1, 2) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unbound quiet completion after a real edit serves no receipt`` () =
    withReceiptSource (fun repoRoot source ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ctx, _, _ = makeTestPruneRecordingCtx ()
        let ran = partialReceiptRun repoRoot
        let earned = handler.Update ctx handler.Init ran |> Async.RunSynchronously
        test <@ earned.EvidenceReceipt |> Option.map (fun receipt -> receipt.RunId) = Some(runIdOf ran) @>

        File.AppendAllText(source, "let later = 2\n")

        let final =
            handler.Update ctx earned (unboundQuietCompletion ()) |> Async.RunSynchronously

        test <@ final.EvidenceReceipt = None @>
        let report = receiptScope repoRoot handler final
        test <@ report.RunId = None @>

        match report.Scope with
        | FsHotWatch.Cli.IpcParsing.NoTestsRun _ -> ()
        | other -> Assert.Fail($"a moved tree served positive scope: {other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a quiet completion keeps the receipt AND the ledger keeps the plugin red`` () =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        // Executed with a red: the receipt is earned (it records what ran, not whether it
        // passed) and the ledger owes ProjA. The quiet completion must neither drop the
        // receipt because the ledger is non-empty, nor let the receipt hide the red.
        let ran =
            testsFinishedEvent
                [ "ProjA", failedProjA; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree repoRoot)

        let _, statuses, _, final = driveRuns handler [ ran; unboundQuietCompletion () ]

        test <@ not final.OutstandingFailures.IsEmpty @>
        test <@ final.EvidenceReceipt |> Option.map (fun receipt -> receipt.RunId) = Some(runIdOf ran) @>
        test <@ (receiptScope repoRoot handler final).RunId = Some(runIdOf ran) @>

        match lastStatus statuses with
        | PluginStatus.Failed _ -> ()
        | other -> Assert.Fail($"the ledger's red must survive a quiet completion, got %A{other}"))

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``ordinary unchanged build preserves executed evidence through AlreadyVerified completion`` (filtered: bool) =
    withTempDir "build-noop-receipt" (fun root ->
        let config =
            { projConfig "ProjA" with
                // The intended path executes no command. Accidental widening cannot
                // manufacture a passing suite from this fixture.
                Command = "unexpected-test-execution" }

        let configs = [ config; { config with Project = "ProjB" } ]
        let handler = create ":memory:" root (Some configs) None None None None []
        let recordingCtx, _, _ = makeTestPruneRecordingCtx ()
        let mutable scheduled: (SharedResourceState -> Async<TestPruneMsg>) option = None

        let ctx =
            { recordingCtx with
                RepoRoot = root
                Processes = None
                RunExclusiveShared =
                    fun _ _ work _ _ ->
                        scheduled <- Some work
                        SharedClaimed }

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree root)

        let full = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously

        let earned =
            if filtered then
                // Explicit manual scope is an existing receipt boundary. Drive it
                // before supplying the filtered completion, retaining the baseline.
                let reply = System.Threading.Tasks.TaskCompletionSource<string>()

                let launched =
                    handler.Update ctx full (Custom(RunTestsRequested(configs, Some "ProjATests", UntilStored, reply)))
                    |> Async.RunSynchronously

                let narrow =
                    testsFinishedEvent
                        [ "ProjA", passed true; "ProjB", impactSkipped ]
                        (filteredLaunch [ "ProjA", [ "ProjATests" ] ] |> bindReceiptTree root)

                handler.Update ctx launched narrow |> Async.RunSynchronously
            else
                full

        scheduled <- None
        let earnedRunId = earned.EvidenceReceipt.Value.RunId

        // Exercise the ordinary idle BuildSucceeded boundary, not just two
        // synthetic TestsFinished messages (which miss the premature reset).
        let launched =
            handler.Update ctx earned (BuildCompleted BuildSucceeded)
            |> Async.RunSynchronously

        Assert.True(scheduled.IsSome, "ordinary build must schedule the real impact-selection work")
        let completion = scheduled.Value Ready |> Async.RunSynchronously

        match completion with
        | TestsFinished(_, completed, launch) ->
            test <@ completed.Results.IsEmpty @>
            test <@ completed.Verification = NoProjectsSelected @>
            test <@ launch.ZeroSelection = ZeroSelection.AlreadyVerified @>
        | other -> Assert.Fail($"expected AlreadyVerified completion, got %A{other}")

        let settled =
            handler.Update ctx launched (Custom completion) |> Async.RunSynchronously

        test <@ settled.LastCoverage = RunCoverage.none @>

        let scopeCommand = handler.Commands |> List.find (fst >> (=) "test-scope") |> snd

        let commandCtx: CommandCtx<TestPruneMsg> =
            { RepoRoot = root
              Log = ignore
              Post = ignore
              EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
              IsRunning = fun _ -> false
              ProjectGraph = ProjectGraphAccessor.none }

        let report =
            PluginCommand.invoke scopeCommand commandCtx settled [||]
            |> Async.RunSynchronously
            |> FsHotWatch.Cli.IpcParsing.parseTestRunReport

        test <@ report.RunId = Some earnedRunId @>

        let expectedScope =
            if filtered then
                FsHotWatch.Cli.IpcParsing.ImpactFiltered(1, 2)
            else
                FsHotWatch.Cli.IpcParsing.FullSuite(2, Some FullSuiteCause.Requested)

        test <@ report.Scope = expectedScope @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a suspect re-check of an unchanged file leaves the earned receipt and launches nothing`` () =
    // The settle re-check (`SuspectRecheck`) checks a file again inside the daemon that
    // earned the receipt: TestPrune sees a fresh FileChecked and its cohort seal for bytes
    // it has already analysed, then the scan's ordinary build. None of that is a change, so the
    // run the receipt names must still be the one graded, and no test may execute.
    withTempDir "suspect-recheck-receipt" (fun root ->
        // Under `src/`, where the receipt's input tree is walked, so an edit would move it.
        Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
        let source = Path.Combine(root, "src", "Lib.fsx")
        let text = "module Lib\nlet value = 42\n"
        File.WriteAllText(source, text)

        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value
        let pipeline = CheckPipeline(checker)
        let options = getScriptOptions checker source text |> Async.RunSynchronously
        pipeline.RegisterProject(source, options)

        let checkedNow () =
            pipeline.CheckFile(AbsFilePath.create source)
            |> Async.RunSynchronously
            |> Option.defaultWith (fun () -> failwith "CheckFile returned None")
            |> stampFixture

        let config =
            { projConfig "ProjA" with
                Command = "unexpected-test-execution" }

        let configs = [ config; { config with Project = "ProjB" } ]
        let handler = create ":memory:" root (Some configs) None None None None []
        let recordingCtx, _, _ = makeTestPruneRecordingCtx ()
        let mutable scheduled: (SharedResourceState -> Async<TestPruneMsg>) option = None

        let ctx =
            { recordingCtx with
                RepoRoot = root
                Processes = None
                RunExclusiveShared =
                    fun _ _ work _ _ ->
                        scheduled <- Some work
                        SharedClaimed }

        let step state event =
            handler.Update ctx state event |> Async.RunSynchronously

        // The scan that preceded the run analysed the file and sealed its cohort.
        let scanned =
            step (step handler.Init (FileChecked(checkedNow ()))) (BatchChecked(fakeBatchChecked [ source ]))

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree root)

        let earned = step scanned fullRun
        let earnedRunId = earned.EvidenceReceipt.Value.RunId
        scheduled <- None

        // The re-check: a fresh answer for the same bytes, its seal, then the scan's build.
        let rechecked =
            step (step earned (FileChecked(checkedNow ()))) (BatchChecked(fakeBatchChecked [ source ]))

        test <@ rechecked.EvidenceReceipt |> Option.map (fun r -> r.RunId) = Some earnedRunId @>

        let launched = step rechecked (BuildCompleted BuildSucceeded)
        Assert.True(scheduled.IsSome, "the build must schedule the ordinary impact selection")

        let completion = scheduled.Value Ready |> Async.RunSynchronously

        match completion with
        | TestsFinished(_, completed, launch) ->
            test <@ completed.Results.IsEmpty @>
            test <@ launch.ZeroSelection = ZeroSelection.AlreadyVerified @>
        | other -> Assert.Fail($"expected an already-verified completion, got %A{other}")

        let settled = step launched (Custom completion)
        test <@ (receiptScope root handler settled).RunId = Some earnedRunId @>

        test
            <@
                (receiptScope root handler settled).Scope = FsHotWatch.Cli.IpcParsing.FullSuite(
                    2,
                    Some FullSuiteCause.Requested
                )
            @>)

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``unavailable execution revokes a previously earned receipt`` (artifactsUnavailable: bool) =
    withTempDir "unavailable-after-pass" (fun root ->
        let handler =
            create ":memory:" root (Some [ projConfig "ProjA" ]) None None None None []

        let ctx, statuses, _ = makeTestPruneRecordingCtx ()

        let fullRun =
            testsFinishedEvent [ "ProjA", passed false ] (fullSuiteLaunch [ "ProjA" ] |> bindReceiptTree root)

        let earned = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously
        test <@ earned.EvidenceReceipt.IsSome @>

        let failure =
            if artifactsUnavailable then
                ArtifactsUnavailable(Unusable.Failed "new build artifacts are invalid", Set.empty, None)
            else
                TestHostUnavailable("new test host could not start", Set.empty, None, None)

        let final = handler.Update ctx earned (Custom failure) |> Async.RunSynchronously
        test <@ final.EvidenceReceipt.IsNone @>

        match lastStatus statuses with
        | PluginStatus.Failed _ -> ()
        | other -> Assert.Fail($"an unavailable new execution must stay failed, got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``new dependency debt is not retired by unavailable execution after a pass`` () =
    withTempDir "new-dependency-debt" (fun root ->
        let handler =
            create ":memory:" root (Some [ projConfig "ProjA" ]) None None None None []

        let recordingCtx, statuses, _ = makeTestPruneRecordingCtx ()
        let mutable scheduled: (SharedResourceState -> Async<TestPruneMsg>) option = None

        let ctx =
            { recordingCtx with
                Processes = None
                RunExclusiveShared =
                    fun _ _ work _ _ ->
                        scheduled <- Some work
                        SharedClaimed }

        let fullRun =
            testsFinishedEvent [ "ProjA", passed false ] (fullSuiteLaunch [ "ProjA" ] |> bindReceiptTree root)

        let earned = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously

        let withDebt =
            { earned with
                PendingForceRunProjects = Set.singleton "ProjA" }

        let launched =
            handler.Update ctx withDebt (BuildCompleted BuildSucceeded)
            |> Async.RunSynchronously

        Assert.True(scheduled.IsSome, "pending dependency work must reach the execution boundary")
        // A real resource refusal, not a synthetic green completion. No subprocess.
        let unavailable =
            scheduled.Value(Invalid(Unusable.Failed "dependency artifacts unavailable"))
            |> Async.RunSynchronously

        let final =
            handler.Update ctx launched (Custom unavailable) |> Async.RunSynchronously

        test <@ final.EvidenceReceipt.IsNone @>
        // The fanout the unavailable launch consumed is owed again, for the next launch.
        test <@ launched.PendingForceRunProjects.IsEmpty @>
        test <@ final.PendingForceRunProjects = Set.singleton "ProjA" @>

        match lastStatus statuses with
        | PluginStatus.Failed _ -> ()
        | other -> Assert.Fail($"new dependency work cannot reuse the prior green, got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``only-failed resolves current owner failures instead of the command snapshot`` () =
    // A `Request` never sees state, so `run-tests --only-failed` posts its request and the
    // plugin picks the failed projects from the state it folds the request into. A
    // failure recorded after the command was issued is therefore part of the selection.
    let configs = [ projConfig "ProjA"; projConfig "ProjB" ]

    let handler =
        create ":memory:" (isolatedRoot ()) (Some configs) None None None None []

    let failure =
        { Project = "ProjB"
          Class = None
          Method = None
          File = "<tests/ProjB>"
          Entry = FsHotWatch.ErrorLedger.ErrorEntry.error "ProjB failed" }

    // Folded into the initial state, nothing has failed yet: the request is refused.
    let refused = System.Threading.Tasks.TaskCompletionSource<string>()
    let recordingCtx, _, _ = makeTestPruneRecordingCtx ()

    handler.Update recordingCtx handler.Init (Custom(RunFailedTestsRequested(None, UntilStored, refused)))
    |> Async.RunSynchronously
    |> ignore

    test <@ refused.Task.Wait HangWaitMs @>
    test <@ refused.Task.Result.Contains "no previous results" @>

    // Folded into a state that now owes ProjB, the same request selects ProjB alone and
    // launches a run instead of replying with a refusal.
    let current =
        { handler.Init with
            OutstandingFailures = [ failure ] }

    let selected =
        failedTestConfigs configs current.LastResults current.OutstandingFailures
        |> Result.map (List.map (fun config -> config.Project))

    test <@ selected = Ok [ "ProjB" ] @>

    let mutable launched = false

    let ctx =
        { recordingCtx with
            Processes = None
            RunExclusiveShared =
                fun _ _ _ _ _ ->
                    launched <- true
                    SharedClaimed }

    let accepted = System.Threading.Tasks.TaskCompletionSource<string>()

    handler.Update ctx current (Custom(RunFailedTestsRequested(None, UntilStored, accepted)))
    |> Async.RunSynchronously
    |> ignore

    test <@ launched @>
    test <@ not accepted.Task.IsCompleted @>

[<Theory(Timeout = 15000)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``full-suite recovery preserves newer runtime obligations and rejects stale model completion``
    (modelChanged: bool)
    =
    let handler =
        create ":memory:" (isolatedRoot ()) (Some [ projConfig "ProjA" ]) None None None None []

    let recordingCtx, _, _ = makeTestPruneRecordingCtx ()
    // The run launched against revision 1 of the file's obligation; an edit during the
    // run raised it to revision 2, which that run never built.
    let obligations = Map.ofList [ "Library.fs", Map.ofList [ "ProjA", 2L ] ]

    let prior =
        { handler.Init with
            Debt =
                { handler.Init.Debt with
                    UnknownDebt = [ "a ledger could not be read (fixture)" ]
                    RuntimeObligations = obligations } }

    let launch =
        { fullSuiteLaunch [ "ProjA" ] with
            ModelGeneration = Some 1L
            RuntimeProjectsByFile = Map.ofList [ "Library.fs", Map.ofList [ "ProjA", 1L ] ] }

    let model =
        FsHotWatch.ProjectModel.ofCompleted
            (if modelChanged then 2L else 1L)
            { Discovered = 1
              Loaded = 1
              OptionsMapped = 1
              Registered = 1 }

    let ctx =
        { recordingCtx with
            ProjectGraph =
                { recordingCtx.ProjectGraph with
                    ObserveModel = fun () -> model } }

    let candidate =
        handler.Update ctx prior (testsFinishedEvent [ "ProjA", passed false ] launch)
        |> Async.RunSynchronously

    test <@ candidate.Debt.RuntimeObligations = obligations @>
    test <@ candidate.Debt.RecoveryOutstanding = modelChanged @>

    if modelChanged then
        // A run selected under a replaced model proves nothing about the current one.
        test <@ candidate.Debt.Baseline = prior.Debt.Baseline @>
        test <@ candidate.EvidenceReceipt.IsNone @>
    else
        test <@ candidate.Debt.Baseline.IsSome @>

/// Grade a TestPrune state the way `check` does: its terminal status and failing ledger
/// entries, and the scope and baseline its `test-scope` command serves.
let private gradeAsCheck
    repoRoot
    (handler: PluginHandler<TestPruneState, TestPruneMsg>)
    (status: PluginStatus)
    (ledger: System.Collections.Generic.Dictionary<string, FsHotWatch.ErrorLedger.ErrorEntry list>)
    (state: TestPruneState)
    (mode: FsHotWatch.Cli.CheckVerdict.CheckMode)
    =
    let report = receiptScope repoRoot handler state

    let failing =
        ledger.Values
        |> Seq.sumBy (fun entries ->
            entries
            |> List.filter (fun entry -> entry.Severity = FsHotWatch.ErrorLedger.DiagnosticSeverity.Error)
            |> List.length)

    let inputs: FsHotWatch.Cli.CheckVerdict.CheckInputs =
        { PluginStatuses =
            Map.ofList
                [ "test-prune",
                  { Status = FsHotWatch.Cli.RunOnceOutput.StatusView.ofPluginStatus (fun _ -> None) status
                    Subtasks = []
                    ActivityTail = []
                    LastRun = None
                    Diagnostics = FsHotWatch.ErrorLedger.DiagnosticCounts.empty } ]
          FailingDiagnostics = failing
          UnattributableDiagnostics = 0
          WaitingOnBuild = FsHotWatch.Cli.CheckVerdict.BuildWait.NotWaiting
          RunnerAborted = FsHotWatch.Cli.CheckVerdict.RunnerAbort.NoAbort
          Coverage = FsHotWatch.Cli.IpcParsing.Complete
          Scope = report.Scope
          Baseline = report.Baseline
          ProjectModel = ProjectModelFixtures.available }

    report, FsHotWatch.Cli.CheckVerdict.verdict mode inputs

/// Fold an event and publish it: the durable sidecars a restarted daemon reads are
/// written by `PrepareCommit` and finalized after publication, exactly as the owner does.
let private foldAndPublish (handler: PluginHandler<TestPruneState, TestPruneMsg>) ctx (prior: TestPruneState) event =
    let candidate = handler.Update ctx prior event |> Async.RunSynchronously

    let prepared = handler.PrepareCommit.Value prior candidate |> Async.RunSynchronously

    prepared.Finalize |> Async.RunSynchronously
    candidate

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("same-session")>]
[<InlineData("restart")>]
[<InlineData("quiet")>]
let ``after a red full suite, the baseline cannot lend a green to a filtered run that never re-ran the red``
    (sequence: string)
    =
    withReceiptSource (fun repoRoot _ ->
        let configs = Some [ projConfig "ProjA"; projConfig "ProjB" ]
        // A red full suite earns no baseline (AUTOMATION-1581); the one a filtered green
        // would be graded against is an earlier green suite's, which the red leaves standing.
        seedBaseline repoRoot [ "ProjA"; "ProjB" ]

        let make () =
            create ":memory:" repoRoot configs None None None None []

        let handler = make ()

        // A full suite that FAILED ProjA.
        let redFullSuite =
            testsFinishedEvent
                [ "ProjA", failedProjA; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree repoRoot)

        // Nothing changed; the next check's filter reaches only the unrelated ProjB.
        let unrelatedGreen =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                (filteredLaunch [ "ProjB", [ "ProjBTests" ] ] |> bindReceiptTree repoRoot)

        let quietDrain =
            { emptyLaunch with
                ZeroSelection = ZeroSelection.AlreadyVerified }
            |> bindReceiptTree repoRoot
            |> testsFinishedEvent []

        let ctx, statuses, ledger = makeTestPruneRecordingCtx ()
        let afterRed = foldAndPublish handler ctx handler.Init redFullSuite

        // Positive control: a baseline a filtered green would be graded relative to stands.
        test <@ afterRed.Debt.Baseline.IsSome @>

        let gradedHandler, final =
            match sequence with
            | "restart" ->
                // A new daemon over the same repository: only the durable record remains.
                let restarted = make ()
                test <@ restarted.Init.Debt.Baseline.IsSome @>
                restarted, foldAndPublish restarted ctx restarted.Init unrelatedGreen
            | "quiet" -> handler, foldAndPublish handler ctx afterRed quietDrain
            | _ -> handler, foldAndPublish handler ctx afterRed unrelatedGreen

        for mode in
            [ FsHotWatch.Cli.CheckVerdict.InnerLoop
              FsHotWatch.Cli.CheckVerdict.Confirmation ] do
            let report, outcome =
                gradeAsCheck repoRoot gradedHandler (lastStatus statuses) ledger final mode

            match report.Baseline with
            | FsHotWatch.Cli.IpcParsing.BaselineReading.Valid _ -> ()
            | other -> Assert.Fail($"positive control: the earlier baseline must still be served, got %A{other}")

            // The quiet drain is the retained-receipt case: the receipt of the red run is
            // kept (it records what ran), and the outstanding red must still deny a green.
            if sequence = "quiet" then
                test <@ report.RunId = Some(runIdOf redFullSuite) @>

            match outcome with
            | FsHotWatch.Cli.CheckVerdict.CheckOutcome.Clean _ ->
                Assert.Fail($"%s{sequence}/%A{mode}: ProjA failed and never ran again, yet the check is green")
            | _ -> ())

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("no report was written")>]
[<InlineData("the summary counts tests its rows do not account for")>]
let ``a full suite whose report could not vouch for it cannot lend a green to a later filtered run`` (reason: string) =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        // ProjA's host exited cleanly but its requested report was unusable: the tests it
        // ran are unknown, which includes any that failed.
        let unvouched =
            classifyTestOutcome
                (ReportRequested(Error reason))
                false
                (TimeSpan.FromSeconds 1.0)
                ""
                (ProcessOutcome.Succeeded(ProcessOutput.Drained "exit 0"))

        let fullSuite =
            testsFinishedEvent
                [ "ProjA", unvouched; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree repoRoot)

        let unrelatedGreen =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                (filteredLaunch [ "ProjB", [ "ProjBTests" ] ] |> bindReceiptTree repoRoot)

        let ctx, statuses, ledger = makeTestPruneRecordingCtx ()
        let afterFull = foldAndPublish handler ctx handler.Init fullSuite
        let final = foldAndPublish handler ctx afterFull unrelatedGreen

        for mode in
            [ FsHotWatch.Cli.CheckVerdict.InnerLoop
              FsHotWatch.Cli.CheckVerdict.Confirmation ] do
            let _, outcome =
                gradeAsCheck repoRoot handler (lastStatus statuses) ledger final mode

            match outcome with
            | FsHotWatch.Cli.CheckVerdict.CheckOutcome.Clean _ ->
                Assert.Fail($"%A{mode}: ProjA's only run could not show what it ran, yet the check is green")
            | _ -> ())

/// The same completion, ended by a cancellation or supersession instead of normally.
let private abortedAs (reason: string) (event: PluginEvent<TestPruneMsg>) =
    match event with
    | Custom(TestsFinished(started, completed, launch)) ->
        Custom(
            TestsFinished(
                started,
                { completed with
                    Outcome = Aborted reason },
                launch
            )
        )
    | other -> other

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("later-full-run-aborted-before-the-red-project")>]
[<InlineData("later-full-run-ends-without-the-red-project")>]
[<InlineData("later-full-run-errors-the-red-project")>]
[<InlineData("red-run-superseded-then-full-run-without-it")>]
let ``a superseded or partial full run cannot turn an earlier red into a baseline a filtered green borrows``
    (sequence: string)
    =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullLaunch () =
            fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree repoRoot

        let redFullSuite =
            testsFinishedEvent [ "ProjA", failedProjA; "ProjB", passed false ] (fullLaunch ())

        // A second full run that never produces ProjA's verdict.
        let partial =
            match sequence with
            | "later-full-run-aborted-before-the-red-project" ->
                testsFinishedEvent [ "ProjB", passed false ] (fullLaunch ())
                |> abortedAs "superseded by a newer build"
            | "later-full-run-errors-the-red-project" ->
                testsFinishedEvent
                    [ "ProjA", TestsErrored(HostAbort.NotUsable "test host cancelled before it reported")
                      "ProjB", passed false ]
                    (fullLaunch ())
            | _ -> testsFinishedEvent [ "ProjB", passed false ] (fullLaunch ())

        let redRun =
            if sequence = "red-run-superseded-then-full-run-without-it" then
                redFullSuite |> abortedAs "superseded by a newer build"
            else
                redFullSuite

        let unrelatedGreen =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                (filteredLaunch [ "ProjB", [ "ProjBTests" ] ] |> bindReceiptTree repoRoot)

        let ctx, statuses, ledger = makeTestPruneRecordingCtx ()

        let final =
            [ redRun; partial; unrelatedGreen ]
            |> List.fold (foldAndPublish handler ctx) handler.Init

        for mode in
            [ FsHotWatch.Cli.CheckVerdict.InnerLoop
              FsHotWatch.Cli.CheckVerdict.Confirmation ] do
            let report, outcome =
                gradeAsCheck repoRoot handler (lastStatus statuses) ledger final mode

            match outcome with
            | FsHotWatch.Cli.CheckVerdict.CheckOutcome.Clean _ ->
                Assert.Fail(
                    $"%s{sequence}/%A{mode}: ProjA failed in the only run that reported it, yet the check is green against baseline %A{report.Baseline}"
                )
            | _ -> ())

// ---------------------------------------------------------------------------
// A receipt refuses only what the graded run did NOT cover.
//
// The cold-tree shape: the build fires the full-suite run first, and the scan's own file
// events land while it is running, so obligations for those files are queued AFTER the
// launch and are absent from its snapshot. The run executed every configured project in
// full, over an unchanged tree, so it covered them — and a receipt that refuses them
// turns a green check into exit 2 with nothing failing anywhere.
// ---------------------------------------------------------------------------

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("covered-by-the-full-suite", true)>]
[<InlineData("covering-project-never-ran", false)>]
[<InlineData("covering-project-failed", false)>]
[<InlineData("filtered-run-covers-nothing", false)>]
let ``a receipt refuses only the obligations its run did not cover`` (shape: string, expectedClean: bool) =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        // Queued while the run was already in flight: the launch snapshot cannot name them.
        let lateObligations =
            Map.ofList
                [ "tests/Late.fs", Map.ofList [ "ProjA", 1L ]
                  "tests/Later.fs", Map.ofList [ "ProjB", 1L ] ]

        let prior =
            { handler.Init with
                Debt =
                    { handler.Init.Debt with
                        RuntimeObligations = lateObligations } }

        let results =
            match shape with
            | "covering-project-never-ran" -> [ "ProjA", passed false ]
            | "covering-project-failed" -> [ "ProjA", passed false; "ProjB", failedProjA ]
            | "filtered-run-covers-nothing" -> [ "ProjA", passed true; "ProjB", passed true ]
            | _ -> [ "ProjA", passed false; "ProjB", passed false ]

        // The daemon's model, as the host publishes it: evidence is minted only for a
        // model the run was selected under.
        let model =
            FsHotWatch.ProjectModel.ofCompleted
                4L
                { Discovered = 1
                  Loaded = 1
                  OptionsMapped = 1
                  Registered = 1 }

        let launch =
            match shape with
            | "filtered-run-covers-nothing" -> filteredLaunch [ "ProjA", [ "ProjATests" ]; "ProjB", [ "ProjBTests" ] ]
            | _ -> fullSuiteLaunch [ "ProjA"; "ProjB" ]
            |> bindReceiptTree repoRoot
            |> fun launch ->
                { launch with
                    ModelGeneration = Some 4L }

        let recordingCtx, _, _ = makeTestPruneRecordingCtx ()

        let ctx =
            { recordingCtx with
                ProjectGraph =
                    { recordingCtx.ProjectGraph with
                        ObserveModel = fun () -> model } }

        let candidate =
            handler.Update ctx prior (testsFinishedEvent results launch)
            |> Async.RunSynchronously

        let earned =
            match candidate.Earned with
            | Some evidence -> evidence
            | None -> failwith "a completed run under the fixture's model must earn evidence"

        if expectedClean then
            // Every configured project ran in full and passed, over the tree the run
            // launched against: those obligations are covered, whenever they were queued.
            test <@ List.isEmpty earned.FailureReasons @>
        else
            test <@ not (List.isEmpty earned.FailureReasons) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a retained receipt beside an outstanding failure earns a refusal, never a green`` () =
    withReceiptSource (fun repoRoot _ ->
        // ADR-022's written rule says a quiet already-verified drain may retain its receipt
        // "when it executes nothing and no failure remains outstanding".
        // `ReceiptTransition.classify` does not consult the failure ledger for that second
        // clause, and deliberately so: the ledger is where the RED comes from, and the
        // receipt is only a record of what ran. What must never happen is the pair — a
        // retained receipt AND an outstanding failure producing a green. This is the test
        // that pins it, so the ledger-independence stays a choice rather than a hole.
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let model =
            FsHotWatch.ProjectModel.ofCompleted
                4L
                { Discovered = 1
                  Loaded = 1
                  OptionsMapped = 1
                  Registered = 1 }

        let recordingCtx, _, _ = makeTestPruneRecordingCtx ()

        let ctx =
            { recordingCtx with
                ProjectGraph =
                    { recordingCtx.ProjectGraph with
                        ObserveModel = fun () -> model } }

        // A red that is still owed when the quiet drain arrives.
        let owed =
            { Project = "ProjB"
              Class = Some "ProjBTests"
              Method = None
              File = "<tests/ProjB>"
              Entry = FsHotWatch.ErrorLedger.ErrorEntry.error "ProjB failed" }

        let prior =
            { handler.Init with
                OutstandingFailures = [ owed ] }

        let quietDrain =
            { emptyLaunch with
                ZeroSelection = ZeroSelection.AlreadyVerified
                ModelGeneration = Some 4L }
            |> bindReceiptTree repoRoot

        let candidate =
            handler.Update ctx prior (testsFinishedEvent [] quietDrain)
            |> Async.RunSynchronously

        // The failure is still owed — the drain cleared nothing.
        test <@ candidate.OutstandingFailures |> List.exists (fun f -> f.Project = "ProjB") @>

        // And the evidence this completion earned REFUSES, naming the count it still owes.
        // Whatever the receipt retains, nothing here can vouch for a green.
        match candidate.Earned with
        | Some earned -> test <@ not (List.isEmpty earned.FailureReasons) @>
        | None ->
            // Kept strict rather than tolerant: were this arm allowed, the assertion above
            // would pass for a completion that minted nothing at all and prove nothing.
            failwith "the drain must earn evidence under the fixture's model, so that its refusal is provable")

// --- a revoked receipt names WHICH cause fired ---

module private Mismatch =
    open FsHotWatch.TestPrune.TestPrunePlugin

    let all =
        [ ReceiptInputTree.UnboundAtLaunch
          ReceiptInputTree.UnreadableAtCompletion
          ReceiptInputTree.MovedDuringRun
          ReceiptInputTree.TestRunWrote [ "src/Out.fs" ]
          ReceiptInputTree.WrittenWhileTestsRan [ "src/out.css" ] ]

[<Fact>]
let ``the input-tree mismatch causes are told apart`` () =
    let open' = Some "aaa"
    let other = Some "bbb"
    let written = Some(ReceiptInputTree.Observed [ "src/Out.fs" ])
    let unobserved = Some(ReceiptInputTree.Unobserved [ "src/out.css" ])

    test <@ ReceiptInputTree.classifyMismatch None open' None = ReceiptInputTree.UnboundAtLaunch @>
    test <@ ReceiptInputTree.classifyMismatch open' None None = ReceiptInputTree.UnreadableAtCompletion @>
    test <@ ReceiptInputTree.classifyMismatch open' other None = ReceiptInputTree.MovedDuringRun @>

    test <@ ReceiptInputTree.classifyMismatch open' other written = ReceiptInputTree.TestRunWrote [ "src/Out.fs" ] @>

    test
        <@
            ReceiptInputTree.classifyMismatch open' other unobserved = ReceiptInputTree.WrittenWhileTestsRan
                [ "src/out.css" ]
        @>

    // An unbound launch is unbound whether or not the tree can be read now, so the
    // arms are ordered rather than overlapping.
    test <@ ReceiptInputTree.classifyMismatch None None None = ReceiptInputTree.UnboundAtLaunch @>
    test <@ ReceiptInputTree.classifyMismatch None open' written = ReceiptInputTree.UnboundAtLaunch @>

[<Fact>]
let ``no two revocation causes render the same text`` () =
    // The defect: one string covered every cause, so a reader who saw a revocation
    // could not tell a defect in the input walk from a tree somebody edited mid-run.
    // Establishing that the tree had NOT moved took an hour of checking `jj status`
    // and the mtime of every declared verdict input — work the message could have
    // saved by naming its arm.
    let rendered = Mismatch.all |> List.map ReceiptInputTree.describeMismatch

    test <@ List.distinct rendered = rendered @>

    // And each is self-describing, so the text is usable without the type beside it:
    // the two defects say so, and the innocent cause does not.
    let unbound = ReceiptInputTree.describeMismatch ReceiptInputTree.UnboundAtLaunch

    let unreadable =
        ReceiptInputTree.describeMismatch ReceiptInputTree.UnreadableAtCompletion

    let moved = ReceiptInputTree.describeMismatch ReceiptInputTree.MovedDuringRun

    test <@ unbound.Contains "UNBOUND" && unbound.Contains "defect" @>
    test <@ unreadable.Contains "READ" && unreadable.Contains "defect" @>
    test <@ moved.Contains "MOVED" && not (moved.Contains "defect") @>

    let wrote =
        ReceiptInputTree.describeMismatch (ReceiptInputTree.TestRunWrote [ "src/Out.fs" ])

    test <@ wrote.StartsWith "the test run wrote into the repository: src/Out.fs" @>
    test <@ not (wrote.Contains "MOVED") @>

    // A path the watcher does not observe: its silence is no evidence, so the text hedges.
    let hedged =
        ReceiptInputTree.describeMismatch (ReceiptInputTree.WrittenWhileTestsRan [ "src/out.css" ])

    test <@ hedged.StartsWith "written while the tests ran, and no watched edit explains it" @>
    test <@ hedged.Contains "the watcher does not observe these paths): src/out.css" @>
    test <@ not (hedged.Contains "the test run wrote") && not (hedged.Contains "MOVED") @>

/// Only a move made entirely of paths the test run wrote is named as one. Each of the
/// other shapes stays an ordinary mid-run edit.
[<Fact>]
let ``a move is attributed to the test run only when every path fits`` () =
    withReceiptSource (fun repoRoot source ->
        let launch = ReceiptInputTree.readTree repoRoot
        let hostStarted = DateTime.UtcNow
        let out = Path.Combine(repoRoot, "src", "out.css")
        File.WriteAllText(out, ".probe{}")
        let wrote = ReceiptInputTree.readTree repoRoot

        let attribute reported started after =
            ReceiptInputTree.writtenByTestRun
                repoRoot
                (ReceiptInputTree.watcherObserves repoRoot None)
                reported
                started
                launch
                after

        // A stylesheet is no path the watcher observes, so its silence proves less.
        test
            <@
                attribute (Some Set.empty) (Some hostStarted) wrote = Some(
                    ReceiptInputTree.Unobserved [ "src/out.css" ]
                )
            @>

        // The watcher reported it: an edit, whoever made it.
        test <@ attribute (Some(Set.singleton "src/out.css")) (Some hostStarted) wrote = None @>

        // Written before the test host started.
        test <@ attribute (Some Set.empty) (Some(DateTime.UtcNow.AddMinutes 5.0)) wrote = None @>

        // No record of what the watcher saw, or of when the host started.
        test <@ attribute None (Some hostStarted) wrote = None @>
        test <@ attribute (Some Set.empty) None wrote = None @>

        // A removal carries no write time.
        File.Delete source
        let removed = ReceiptInputTree.readTree repoRoot
        test <@ attribute (Some Set.empty) (Some hostStarted) removed = None @>

        // No move at all.
        test <@ attribute (Some Set.empty) (Some hostStarted) launch = None @>)

/// The watcher's silence is evidence only about the paths it observes: an F# source it
/// would have reported, not a stylesheet. One unobserved path makes the whole move one
/// the watcher cannot vouch for.
[<Fact>]
let ``a test-run write is observed only when the watcher observes every path`` () =
    withReceiptSource (fun repoRoot _ ->
        let launch = ReceiptInputTree.readTree repoRoot
        let hostStarted = DateTime.UtcNow
        File.WriteAllText(Path.Combine(repoRoot, "src", "Gen.fs"), "module Gen\n")
        let source = ReceiptInputTree.readTree repoRoot
        File.WriteAllText(Path.Combine(repoRoot, "src", "out.css"), ".probe{}")
        let mixed = ReceiptInputTree.readTree repoRoot

        let attribute observes after =
            ReceiptInputTree.writtenByTestRun repoRoot observes (Some Set.empty) (Some hostStarted) launch after

        let noModel = ReceiptInputTree.watcherObserves repoRoot None
        test <@ attribute noModel source = Some(ReceiptInputTree.Observed [ "src/Gen.fs" ]) @>

        test <@ attribute noModel mixed = Some(ReceiptInputTree.Unobserved [ "src/Gen.fs"; "src/out.css" ]) @>

        // Under a model, the watcher reports only the files it compiles.
        let gen =
            FsHotWatch.Events.AbsFilePath.create (Path.Combine(repoRoot, "src", "Gen.fs"))

        let underModel files =
            ReceiptInputTree.watcherObserves repoRoot (Some files)

        test <@ attribute (underModel (Set.singleton gen)) source = Some(ReceiptInputTree.Observed [ "src/Gen.fs" ]) @>
        test <@ attribute (underModel Set.empty) source = Some(ReceiptInputTree.Unobserved [ "src/Gen.fs" ]) @>)

// --- a MOVED revocation names the paths that moved ---

[<Fact>]
let ``the delta between two receipt manifests names every changed, added and removed path`` () =
    let before = [ "src/A.fs", "h1"; "src/B.fs", "h2"; "src/Gone.fs", "h3" ]
    let after = [ "src/A.fs", "h1"; "src/B.fs", "h2'"; "src/New.fs", "h4" ]

    let delta = ReceiptInputTree.delta before after

    test <@ delta.Changed = [ "src/B.fs" ] @>
    test <@ delta.Added = [ "src/New.fs" ] @>
    test <@ delta.Removed = [ "src/Gone.fs" ] @>
    test <@ ReceiptInputTree.delta before before = ReceiptInputTree.TreeDelta.empty @>

[<Fact>]
let ``a long delta is capped per kind and says how many it left out`` () =
    let paths n prefix =
        [ for i in 1..n -> $"src/%s{prefix}%02d{i}.fs" ]

    let rendered =
        ReceiptInputTree.describeDelta
            { Changed = paths 30 "C"
              Added = paths 1 "A"
              Removed = [] }

    test <@ rendered.Contains "changed (30): src/C01.fs" @>
    test <@ rendered.Contains "(+20 more)" @>
    test <@ not (rendered.Contains "src/C11.fs") @>
    test <@ rendered.Contains "added (1): src/A01.fs" @>
    test <@ not (rendered.Contains "removed") @>

/// The intelligence gate that could not be answered from its log (fshw 0.14.0-alpha.73,
/// runs 51fb9374 / d94338ae / 18d93617): three receipts revoked with "the input tree
/// MOVED", no watcher event in any of them, and the revocation named no path. What had
/// moved was a GITIGNORED build output under a discovery root — a stylesheet one test
/// project's fixture rebuilt while another planted probe files in the scanned tree — which
/// the receipt walk hashes and the watcher does not report. Finding it took an hour of
/// ctimes and ctrf timestamps; the revocation now says it.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a receipt revoked because the tree moved names the file that moved`` () =
    withReceiptSource (fun repoRoot _ ->
        let css = Path.Combine(repoRoot, "src", "wwwroot", "css", "app.css")
        Directory.CreateDirectory(Path.GetDirectoryName css) |> ignore
        File.WriteAllText(css, ".a{margin:0}")

        let probe = Path.Combine(repoRoot, "src", "Views", ".scan-probe.txt")

        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        // Bound at launch, then edited while the run is in flight.
        let ran = partialReceiptRun repoRoot
        File.WriteAllText(css, ".a{margin:0}.mt-\\[9901px\\]{margin-top:9901px}")
        Directory.CreateDirectory(Path.GetDirectoryName probe) |> ignore
        File.WriteAllText(probe, "mt-[9901px]")

        let lines = System.Collections.Concurrent.ConcurrentQueue<string>()
        let recording, _, _ = makeTestPruneRecordingCtx ()
        let ctx = { recording with Log = lines.Enqueue }

        handler.Update ctx handler.Init ran |> Async.RunSynchronously |> ignore

        let logged = List.ofSeq lines
        let revoked = logged |> List.tryFind (fun l -> l.Contains "receipt revoked")
        test <@ revoked |> Option.exists (fun l -> l.Contains "MOVED") @>

        let moved = logged |> List.tryFind (fun l -> l.Contains "moved paths")

        test
            <@
                moved
                |> Option.exists (fun l -> l.Contains "changed (1): src/wwwroot/css/app.css")
            @>

        test
            <@
                moved
                |> Option.exists (fun l -> l.Contains "added (1): src/Views/.scan-probe.txt")
            @>

        test <@ moved |> Option.exists (fun l -> not (l.Contains "src/Value.fs")) @>)

// --- the receipt binds to the tree the tests run against, once beforeRun is done ---

/// A tree with one compiled source, the fixture the rebinding cases start from.
let private withBeforeRunTree body =
    withReceiptSource (fun repoRoot source ->
        let launch = ReceiptInputTree.readTree repoRoot
        Assert.True(launch.IsSome, "fixture tree must be readable")
        body repoRoot source launch)

let private noModel repoRoot =
    ReceiptInputTree.feedsCompile repoRoot None

[<Fact>]
let ``output a beforeRun generates re-binds the receipt to the tree the tests run against`` () =
    withBeforeRunTree (fun repoRoot _ launch ->
        // What intelligence's bundle-preflight does: build output under a discovery root.
        let bundle = Path.Combine(repoRoot, "src", "wwwroot", "js", "app.js")
        Directory.CreateDirectory(Path.GetDirectoryName bundle) |> ignore
        File.WriteAllText(bundle, "console.log(1)")

        let after = ReceiptInputTree.readTree repoRoot

        let binding, why = ReceiptInputTree.afterBeforeRun (noModel repoRoot) launch after

        test <@ binding = after && binding <> launch @>

        test
            <@
                why
                |> Option.exists (fun w -> w.Contains "binds to the tree the tests run against")
            @>

        test <@ why |> Option.exists (fun w -> w.Contains "added (1): src/wwwroot/js/app.js") @>)

[<Fact>]
let ``a compiled source that moves before the tests start keeps the launch binding`` () =
    withBeforeRunTree (fun repoRoot source launch ->
        // The binaries were built from the launch bytes: a receipt for these would be
        // evidence about code no test ran.
        File.WriteAllText(source, "module Value\nlet answer = 2\n")

        let binding, why =
            ReceiptInputTree.afterBeforeRun (noModel repoRoot) launch (ReceiptInputTree.readTree repoRoot)

        test <@ binding = launch @>

        test
            <@
                why
                |> Option.exists (fun w -> w.Contains "1 compile input(s)" && w.Contains "src/Value.fs")
            @>)

[<Theory>]
[<InlineData("src/App/App.fsproj")>]
[<InlineData("Directory.Build.props")>]
[<InlineData("global.json")>]
[<InlineData(".fshw.json")>]
[<InlineData("!verdict-input:coverage.json")>]
[<InlineData("src/App/obj/project.assets.json")>]
let ``a build or toolchain input always counts as compiled`` (rel: string) =
    test <@ ReceiptInputTree.feedsCompile "/repo" (Some Set.empty) rel @>

[<Fact>]
let ``under a model, only the sources it compiles count, so generated F# elsewhere may re-bind`` () =
    let compiled =
        Set.ofList [ FsHotWatch.Events.AbsFilePath.create "/repo/src/App/Program.fs" ]

    // A Fable build copies package sources into its output: `.fs`, but compiled by no project.
    test
        <@ not (ReceiptInputTree.feedsCompile "/repo" (Some compiled) "src/Client/.fable-build/fable_modules/Html.fs") @>

    test <@ ReceiptInputTree.feedsCompile "/repo" (Some compiled) "src/App/Program.fs" @>
    // Without a model the watcher's rule decides, which calls any `.fs` source.
    test <@ ReceiptInputTree.feedsCompile "/repo" None "src/Client/.fable-build/fable_modules/Html.fs" @>
    test <@ not (ReceiptInputTree.feedsCompile "/repo" None "src/wwwroot/css/app.css") @>

[<Fact>]
let ``a tree that did not move, or cannot be read after beforeRun, keeps the launch binding`` () =
    withBeforeRunTree (fun repoRoot _ launch ->
        test <@ ReceiptInputTree.afterBeforeRun (noModel repoRoot) launch launch = (launch, None) @>

        let binding, why = ReceiptInputTree.afterBeforeRun (noModel repoRoot) launch None
        test <@ binding = launch @>
        test <@ why |> Option.exists (fun w -> w.Contains "could not be read after beforeRun") @>

        // An unbound launch stays unbound: a later readable tree is not the one launched.
        test <@ ReceiptInputTree.afterBeforeRun (noModel repoRoot) None launch = (None, None) @>)

/// What every other reader in the process does while a run is in flight: read trees of
/// its own. A daemon hosting several repositories, or a test suite running in parallel,
/// reads far more of them than a run's launch lives through.
let private readManyOtherTrees () =
    for i in 1..40 do
        withTempDir "receipt-other" (fun other ->
            Directory.CreateDirectory(Path.Combine(other, "src")) |> ignore
            File.WriteAllText(Path.Combine(other, "src", "Other.fs"), $"module Other\nlet v = %d{i}\n")
            Assert.True((ReceiptInputTree.read other).IsSome, "each other tree must be readable"))

[<Fact>]
let ``a launch tree survives every other tree read before beforeRun finishes`` () =
    withBeforeRunTree (fun repoRoot _ launch ->
        readManyOtherTrees ()

        let bundle = Path.Combine(repoRoot, "src", "wwwroot", "js", "app.js")
        Directory.CreateDirectory(Path.GetDirectoryName bundle) |> ignore
        File.WriteAllText(bundle, "console.log(1)")
        let after = ReceiptInputTree.readTree repoRoot

        let binding, why = ReceiptInputTree.afterBeforeRun (noModel repoRoot) launch after

        test <@ binding = after && binding <> launch @>
        test <@ why |> Option.exists (fun w -> w.Contains "added (1): src/wwwroot/js/app.js") @>)

[<Fact>]
let ``a launch tree survives every other tree read before its completion names what moved`` () =
    withBeforeRunTree (fun repoRoot source launch ->
        readManyOtherTrees ()

        File.WriteAllText(source, "module Value\nlet answer = 2\n")
        let current = ReceiptInputTree.readTree repoRoot

        test <@ ReceiptInputTree.movedPaths launch current = Some "changed (1): src/Value.fs" @>)

/// End to end, the case that revoked intelligence's first gate run on every fresh
/// workspace (fshw 0.14.0-alpha.72 and .73 alike): a `tests.beforeRun` that generates a
/// bundle under `src/` after the launch bound the tree.
/// One real `run-tests` over `repoRoot` whose `tests.beforeRun` generates a bundle under
/// `src/`, with `configs` as the test projects; returns every line the run logged.
/// `whileRunning` runs beside the run, handed the host and the lines logged so far.
let private runWithGeneratingBeforeRunAnd
    repoRoot
    configs
    (whileRunning: FsHotWatch.PluginHost.PluginHost -> (unit -> string list) -> unit)
    =
    let beforeRun =
        Some(fun (_: Guid) (_: FsHotWatch.HookStep.Tracker) ->
            let bundle = Path.Combine(repoRoot, "src", "wwwroot", "js", "app.js")
            Directory.CreateDirectory(Path.GetDirectoryName bundle) |> ignore
            File.WriteAllText(bundle, "// built " + Guid.NewGuid().ToString("N")))

    let lines = System.Collections.Concurrent.ConcurrentQueue<string>()

    use _sink =
        FsHotWatch.Logging.installSink
            { Write = lines.Enqueue
              Level = FsHotWatch.Logging.LogLevel.Debug
              File = None }

    let host = createModelHost (Unchecked.defaultof<_>) repoRoot
    host.RegisterHandler(create ":memory:" repoRoot (Some configs) None beforeRun None None [])

    let beside =
        Threading.Tasks.Task.Run(fun () -> whileRunning host (fun () -> List.ofSeq lines))

    host.RunCommand("run-tests", [| "{}" |])
    |> Async.Ignore
    |> fun run -> Async.RunSynchronously(run, 20000)

    beside.Wait(TimeSpan.FromSeconds 20.0) |> ignore
    List.ofSeq lines

let private runWithGeneratingBeforeRun repoRoot configs =
    runWithGeneratingBeforeRunAnd repoRoot configs (fun _ _ -> ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a run whose beforeRun generates output is not revoked as moved`` () =
    withReceiptSource (fun repoRoot _ ->
        let logged =
            runWithGeneratingBeforeRun
                repoRoot
                [ { projConfig "ProjA" with
                      FilterTemplate = None } ]

        test
            <@
                logged
                |> List.exists (fun l -> l.Contains "binds to the tree the tests run against")
            @>

        test
            <@
                not (
                    logged
                    |> List.exists (fun l -> l.Contains "MOVED between launch and completion")
                )
            @>)

/// AUTOMATION-1660: between the last test host's exit and "Tests complete", every step a
/// run takes logs its start and its end, in the order it runs, and nothing overlaps.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every step after the last test host exits logs its start and end in order`` () =
    withReceiptSource (fun repoRoot _ ->
        let logged =
            runWithGeneratingBeforeRun
                repoRoot
                [ { projConfig "ProjA" with
                      FilterTemplate = None } ]

        let marker = " post-run "

        let steps =
            logged
            |> List.choose (fun line ->
                match line.IndexOf marker with
                | -1 -> None
                | at ->
                    // "post-run <runId> <step>: start" / "…: end after Nms"
                    let rest = line.Substring(at + marker.Length)
                    let afterRunId = rest.Substring(rest.IndexOf ' ' + 1)
                    let colon = afterRunId.LastIndexOf ": "
                    let step = afterRunId.Substring(0, colon)
                    let edge = afterRunId.Substring(colon + 2)

                    Some(step, (if edge = "start" then "start" else edge.Split(' ').[0])))

        let around step = [ step, "start"; step, "end" ]

        // The run's own steps, up to "Tests complete" (`executeTests`), with the coverage
        // ingest's sub-steps nested inside it.
        let runSteps =
            around "starvation re-run"
            @ around "evidence reconcile"
            @ [ "coverage ingest", "start" ]
            @ around "coverage receipt invalidation"
            @ around "coverage emit"
            @ [ "coverage ingest", "end" ]
            @ around "flakiness record"
            @ around "test-runs tidy"

        // Then the completion's fold into the plugin's state (`onRunFinishedWith`).
        let foldSteps =
            [ "fold: assemble results"
              "fold: prune unanalyzable"
              "fold: report outstanding"
              "fold: decide receipt"
              "fold: record completion"
              "fold: settle debt"
              "fold: earned evidence"
              "fold: file baseline"
              "fold: publish restart selection"
              "fold: report outcome" ]
            |> List.collect around

        test <@ steps = runSteps @ foldSteps @>

        let indexOf (text: string) =
            logged |> List.findIndex (fun l -> l.Contains text)

        test <@ indexOf "test-runs tidy: end" < indexOf "Tests complete:" @>
        test <@ indexOf "Tests complete:" < indexOf "fold: assemble results: start" @>)

/// A step that throws logs its failure instead of an end, and the exception reaches the
/// caller unchanged, synchronous or not.
[<Fact>]
let ``a post-run step that throws logs its failure and re-raises it`` () =
    let lines = System.Collections.Concurrent.ConcurrentQueue<string>()

    use _sink =
        FsHotWatch.Logging.installSink
            { Write = lines.Enqueue
              Level = FsHotWatch.Logging.LogLevel.Debug
              File = None }

    let sync =
        Assert.Throws<InvalidOperationException>(fun () ->
            FsHotWatch.TestPrune.PostRunStep.timed "r1" "sync step" (fun () -> invalidOp "boom")
            |> ignore)

    let asyncStep =
        Assert.Throws<InvalidOperationException>(fun () ->
            FsHotWatch.TestPrune.PostRunStep.timedAsync "r1" "async step" (fun () -> async { return invalidOp "bang" })
            |> Async.RunSynchronously
            |> ignore)

    let logged = List.ofSeq lines

    test <@ sync.Message = "boom" && asyncStep.Message = "bang" @>
    test <@ logged |> List.exists (fun l -> l.Contains "post-run r1 sync step: start") @>

    test
        <@
            logged
            |> List.exists (fun l -> l.Contains "post-run r1 sync step: failed after" && l.Contains "boom")
        @>

    test
        <@
            logged
            |> List.exists (fun l -> l.Contains "post-run r1 async step: failed after" && l.Contains "bang")
        @>

    test <@ not (logged |> List.exists (fun l -> l.Contains ": end after")) @>

/// The control: the same generating `beforeRun`, but the TESTS write under `src/` while
/// they run. Binding after `beforeRun` must not launder that: the run is still revoked,
/// and the revocation names the stylesheet the tests wrote, not the bundle `beforeRun`
/// did. The watcher does not observe stylesheets, so its silence cannot rule out an edit
/// made while the tests ran, and the revocation says so rather than naming the test run.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a write the watcher cannot observe is revoked as written while the tests ran`` () =
    withReceiptSource (fun repoRoot _ ->
        let css = Path.Combine(repoRoot, "src", "wwwroot", "css", "app.css")
        Directory.CreateDirectory(Path.GetDirectoryName css) |> ignore

        let logged =
            runWithGeneratingBeforeRun
                repoRoot
                [ { projConfig "ProjA" with
                      FilterTemplate = None
                      Args = $"-c \"echo '.mt-probe{{}}' > '%s{css}'; exit 0\"" } ]

        let revoked = logged |> List.tryFind (fun l -> l.Contains "receipt revoked")

        test
            <@
                revoked
                |> Option.exists (fun l ->
                    l.Contains "written while the tests ran, and no watched edit explains it"
                    && l.Contains "the watcher does not observe these paths): src/wwwroot/css/app.css")
            @>

        test <@ revoked |> Option.exists (fun l -> not (l.Contains "MOVED")) @>
        test <@ revoked |> Option.exists (fun l -> not (l.Contains "the test run wrote")) @>

        let moved = logged |> List.tryFind (fun l -> l.Contains "moved paths")

        test
            <@
                moved
                |> Option.exists (fun l -> l.Contains "added (1): src/wwwroot/css/app.css")
            @>

        test <@ moved |> Option.exists (fun l -> not (l.Contains "app.js")) @>)

/// An F# source the tests write is one the watcher would have reported had anybody else
/// edited it, so its silence is evidence: the revocation names the test run as the writer.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a write the watcher would have seen is revoked as the test run writing into the repository`` () =
    withReceiptSource (fun repoRoot _ ->
        let generated = Path.Combine(repoRoot, "src", "Generated.fs")

        let logged =
            runWithGeneratingBeforeRun
                repoRoot
                [ { projConfig "ProjA" with
                      FilterTemplate = None
                      Args = $"-c \"echo 'module Generated' > '%s{generated}'; exit 0\"" } ]

        let revoked = logged |> List.tryFind (fun l -> l.Contains "receipt revoked")

        test
            <@
                revoked
                |> Option.exists (fun l -> l.Contains "the test run wrote into the repository: src/Generated.fs")
            @>

        test <@ revoked |> Option.exists (fun l -> not (l.Contains "MOVED")) @>)

/// The other side: a source file edited while the tests run, which the watcher reports
/// (as a `FileChecked`) before the run completes. That is an edit made mid-run, not the
/// test run writing, so it stays a plain MOVED.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an edit the watcher saw during the run stays a plain MOVED`` () =
    withReceiptSource (fun repoRoot source ->
        let handshake = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-edit"

        let started = handshake + ".started"
        let release = handshake + ".release"

        try
            let logged =
                runWithGeneratingBeforeRunAnd
                    repoRoot
                    [ { projConfig "ProjA" with
                          FilterTemplate = None
                          Args =
                              $"-c \"touch '%s{started}'; while [ ! -f '%s{release}' ]; do sleep 0.05; done; exit 0\"" } ]
                    (fun host loggedSoFar ->
                        // Release the run whatever happens, so a wait that expires fails the
                        // test instead of leaving the run blocked until the xUnit cap.
                        try
                            waitUntilOr "the test run starting" (fun () -> File.Exists started) 15000
                            File.WriteAllText(source, "module Value\nlet answer = 2\n")
                            host.EmitFileChecked(fakeFileCheckResult source)

                            waitUntilOr
                                "the watcher reporting src/Value.fs"
                                (fun () ->
                                    loggedSoFar ()
                                    |> List.exists (fun l -> l.Contains "watcher reported src/Value.fs"))
                                15000
                        finally
                            File.WriteAllText(release, ""))

            let revoked = logged |> List.tryFind (fun l -> l.Contains "receipt revoked")

            test
                <@
                    revoked
                    |> Option.exists (fun l -> l.Contains "MOVED between launch and completion")
                @>

            test <@ revoked |> Option.exists (fun l -> not (l.Contains "the test run wrote")) @>
        finally
            for marker in [ started; release ] do
                if File.Exists marker then
                    File.Delete marker)

[<Fact>]
let ``no move, or an unbound side, names no moved paths`` () =
    let tree identity : ReceiptTree option =
        Some
            { Identity = identity
              Entries = [ "src/Value.fs", identity ] }

    test <@ ReceiptInputTree.movedPaths (tree "same") (tree "same") = None @>
    test <@ ReceiptInputTree.movedPaths None (tree "x") = None @>
    test <@ ReceiptInputTree.movedPaths (tree "x") None = None @>

// ---------------------------------------------------------------------------
// The run `test-scope` grades and the run the model evidence names are ONE run.
// ---------------------------------------------------------------------------

/// A recording ctx whose host publishes the project model at `generation ()`, read at
/// every fold, so a test can move the model between two completions.
let private ctxUnderModel (generation: unit -> int64) =
    let recordingCtx, _, _ = makeTestPruneRecordingCtx ()

    { recordingCtx with
        ProjectGraph =
            { recordingCtx.ProjectGraph with
                ObserveModel = fun () -> fixtureModelOf (generation ()) } }

/// `test-scope` as the daemon serves it while it publishes the model at `generation`.
let private receiptScopeUnder repoRoot (handler: PluginHandler<TestPruneState, TestPruneMsg>) state generation =
    let command = handler.Commands |> List.find (fst >> (=) "test-scope") |> snd

    let ctx: CommandCtx<TestPruneMsg> =
        { RepoRoot = repoRoot
          Log = ignore
          Post = ignore
          EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
          IsRunning = fun _ -> false
          ProjectGraph =
            { ProjectGraphAccessor.none with
                ObserveModel = fun () -> fixtureModelOf generation } }

    PluginCommand.invoke command ctx state [||]
    |> Async.RunSynchronously
    |> FsHotWatch.Cli.IpcParsing.parseTestRunReport

let private runIdOfFinished event =
    match event with
    | Custom(TestsFinished(_, completed, _)) -> completed.RunId
    | _ -> failwith "expected TestsFinished"

/// The receipt gate `confirm` applies to a clean reading (`IpcOutput.publishVerdict`): the
/// run `test-scope` names must hold model evidence for the generation the verdict is read
/// under, with nothing refusing it. `None` is a green the gate lets through.
let private receiptGate (report: FsHotWatch.Cli.IpcParsing.TestRunReport) (state: TestPruneState) generation =
    let held =
        (state :> IEarnedEvidenceState).EarnedEvidence
        |> Option.toList
        |> List.map (fun evidence -> evidence.RunId, evidence.Generation, evidence.FailureReasons)

    match
        held
        |> List.filter (fun (runId, held, _) -> Some runId = report.RunId && held = generation)
    with
    | [] -> Some $"no evidence receipt for %A{report.RunId} at generation %d{generation}; held %A{held}"
    | matching ->
        match matching |> List.collect (fun (_, _, refusals) -> refusals) with
        | [] -> None
        | refusals -> Some(String.concat "; " refusals)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a narrower run after a full suite on one tree and model keeps the full suite's receipt AND its evidence`` () =
    // The confirm that went red on a long-lived daemon: its full-suite run passed every
    // project, then a late cohort over the SAME tree and model launched an impact-filtered
    // run (`selected: yes`). The receipt kept the full suite — the narrower run says
    // nothing it does not — and `test-scope` graded it; but the model evidence was
    // replaced by the narrower run's, so the gate found no receipt for the graded run and
    // printed "nothing vouches for this green" over a tree a full suite had just passed.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ctx = ctxUnderModel (fun () -> 7L)

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let narrowRun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                ({ filteredLaunch [ "ProjB", [ "ProjBTests" ] ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let afterFull = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously
        // Positive control: the full suite alone passes the gate.
        test <@ receiptGate (receiptScopeUnder repoRoot handler afterFull 7L) afterFull 7L = None @>

        let final = handler.Update ctx afterFull narrowRun |> Async.RunSynchronously
        let report = receiptScopeUnder repoRoot handler final 7L

        test <@ report.RunId = Some(runIdOfFinished fullRun) @>
        test <@ report.Scope = FsHotWatch.Cli.IpcParsing.FullSuite(2, Some FullSuiteCause.Requested) @>
        test <@ receiptGate report final 7L = None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a narrower run after a REFUSING full suite replaces its receipt, and its green stands`` () =
    // The gate that stayed incomplete over a green tree: the full suite failed one project,
    // so its receipt's evidence refused a green; later `check`s were narrower, ran that
    // project again in full and passed it, and each was "kept over a narrower run" — so the
    // verdict kept grading the failed run's frozen refusal, and no impact-filtered check
    // could ever cover the whole suite to replace it. A narrower run says nothing the
    // receipt does not only when the receipt's run earned a clean evidence.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ctx = ctxUnderModel (fun () -> 7L)

        let failingFullRun =
            testsFinishedEvent
                [ "ProjA", passed false
                  "ProjB", TestsFailed("failed Ns.ProjBTests.boom (12ms)", false, TimeSpan.FromSeconds 1.0) ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        // The failed project again, in full, and only it.
        let narrowRerun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjB" ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let afterFailure =
            handler.Update ctx handler.Init failingFullRun |> Async.RunSynchronously

        // Control: the failed full suite refuses.
        test <@ (receiptGate (receiptScopeUnder repoRoot handler afterFailure 7L) afterFailure 7L).IsSome @>

        let final = handler.Update ctx afterFailure narrowRerun |> Async.RunSynchronously

        let report = receiptScopeUnder repoRoot handler final 7L

        test <@ report.RunId = Some(runIdOfFinished narrowRerun) @>
        test <@ receiptGate report final 7L = None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a narrower run under a NEW model does not keep a full-suite receipt earned under the old one`` () =
    // A full suite under generation 6 says nothing about generation 7. A narrower run
    // under 7 must therefore not be read as "says nothing the receipt does not": that kept
    // a generation-6 receipt that `test-scope` graded as a full suite, while no evidence
    // for 7 named it. The narrower run's own receipt is the honest one — filtered, so
    // `confirm` escalates to a full suite under the new model instead of ending red.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let mutable generation = 6L
        let ctx = ctxUnderModel (fun () -> generation)

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 6L }
                 |> bindReceiptTree repoRoot)

        let narrowRun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                ({ filteredLaunch [ "ProjB", [ "ProjBTests" ] ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let afterFull = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously
        generation <- 7L
        let final = handler.Update ctx afterFull narrowRun |> Async.RunSynchronously
        let report = receiptScopeUnder repoRoot handler final 7L

        test <@ report.RunId = Some(runIdOfFinished narrowRun) @>
        test <@ not (FsHotWatch.Cli.IpcParsing.TestScope.isFullSuite report.Scope) @>

        // What `confirm` does with that reading: escalate, never grade the stale full suite.
        test
            <@ FsHotWatch.Cli.CheckVerdict.confirmNeedsFullRun FsHotWatch.Cli.CheckVerdict.Confirmation report.Scope @>

        // And the evidence names the same run the receipt does.
        test <@ (final :> IEarnedEvidenceState).EarnedEvidence |> Option.map _.RunId = report.RunId @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a receipt earned under a replaced model grades nothing, so confirm escalates instead of refusing`` () =
    // The long-lived daemon: a full suite earned its receipt under generation 6, then a
    // re-evaluation published 7 with no run since. `test-scope` served the generation-6
    // run as a full suite, `confirm` graded it without escalating, and the gate found no
    // evidence for it under 7 — red, with nothing re-run. Withheld, the reading is not a
    // full suite, and `confirm` runs one under the model it is graded against.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 6L }
                 |> bindReceiptTree repoRoot)

        let state =
            handler.Update (ctxUnderModel (fun () -> 6L)) handler.Init fullRun
            |> Async.RunSynchronously

        // Positive control: under the model it was earned under, the receipt grades.
        let underSix = receiptScopeUnder repoRoot handler state 6L
        test <@ underSix.RunId = Some(runIdOfFinished fullRun) @>
        test <@ underSix.Scope = FsHotWatch.Cli.IpcParsing.FullSuite(2, Some FullSuiteCause.Requested) @>

        let underSeven = receiptScopeUnder repoRoot handler state 7L
        test <@ underSeven.RunId = None @>

        test
            <@
                FsHotWatch.Cli.CheckVerdict.confirmNeedsFullRun
                    FsHotWatch.Cli.CheckVerdict.Confirmation
                    underSeven.Scope
            @>)

[<Fact>]
let ``the completion line names both generations, the graded run and the evidence run`` () =
    let runId = Guid.Parse("a0000000-1100-4000-8000-000000000001")
    let receiptRun = Guid.Parse("a0000000-1100-4000-8000-000000000002")

    let receipt: TestEvidenceReceipt =
        { InputTreeHash = Some "tree"
          BeforeRun = noBeforeRunWitness
          ModelGeneration = Some 7L
          ProjectInputs = None
          RunId = receiptRun
          Coverage = RunCoverage.none
          Seeds = []
          ZeroSelection = ZeroSelection.NotAZero
          FullSuiteCause = FullSuiteCause.SelectionReachedEveryProject
          SelectedBy = []
          SeedFanout = SeedFanoutReading.NoSelection
          Price = None }

    let completion =
        { RunId = receiptRun
          TotalElapsed = TimeSpan.Zero
          Outcome = Normal
          Results = Map.ofList [ "ProjA", passed false ]
          Verification = RunVerification.ofResults (Map.ofList [ "ProjA", passed false ]) }

    let evidence refusing =
        EarnedEvidence.fromCompletion
            receiptRun
            (Some 7L)
            (Some 7L)
            None
            Map.empty
            (Set.ofList (if refusing then [ "ProjA"; "ProjB" ] else [ "ProjA" ]))
            []
            None
            completion

    let line transition receipt earned =
        describeCompletionEvidence runId (Some 6L) None transition receipt earned

    let n (id: Guid) = id.ToString("N")

    let earned = line (ReceiptTransition.Earned receipt) (Some receipt) (evidence false)
    test <@ earned.Contains $"Run %s{n runId} completed" @>
    test <@ earned.Contains "launched under project model generation 6" @>
    test <@ earned.Contains "completed under none (no available model)" @>
    test <@ earned.Contains $"receipt earned; now grades run %s{n receiptRun}" @>
    test <@ earned.Contains $"model evidence: run %s{n receiptRun} at generation 7, no refusals" @>

    test <@ (line ReceiptTransition.Noop (Some receipt) None).Contains "receipt kept; now grades run" @>
    test <@ (line ReceiptTransition.Noop (Some receipt) None).Contains "model evidence: none" @>
    test <@ (line ReceiptTransition.Narrower (Some receipt) None).Contains "kept over a narrower run" @>

    let revoked = line (ReceiptTransition.Revoked "the tree moved") None (evidence true)
    test <@ revoked.Contains "receipt revoked (the tree moved); now grades no run" @>
    test <@ revoked.Contains "refusing: ProjB" @>

// ---------------------------------------------------------------------------
// A model replaced mid-run revokes only the projects whose compile inputs it changed.
// ---------------------------------------------------------------------------

let private withInputs (generation: int64) (inputs: (string * string) list) (launch: TestRunLaunch) =
    { launch with
        ModelGeneration = Some generation
        ProjectInputs =
            Some(
                inputs
                |> List.map (fun (project, identity) -> project, ($"/repo/%s{project}.fsproj", identity))
                |> Map.ofList
            ) }

let private identitiesOf (inputs: (string * string) list) =
    inputs
    |> List.map (fun (project, identity) -> $"/repo/%s{project}.fsproj", identity)
    |> Map.ofList

[<Fact>]
let ``a model change mid-run keeps the projects it did not touch and revokes the ones it did`` () =
    let finished =
        testsFinishedEvent
            [ "ProjA", passed false; "ProjB", passed false ]
            (fullSuiteLaunch [ "ProjA"; "ProjB" ]
             |> withInputs 1L [ "ProjA", "a"; "ProjB", "b" ])

    let completion, launch =
        match finished with
        | Custom(TestsFinished(_, completed, launch)) -> completed, launch
        | _ -> failwith "expected TestsFinished"

    // Same model: nothing to decide.
    let same, _, _ =
        acrossModelChange (Some 1L) (Some(identitiesOf [ "ProjA", "a" ])) completion launch

    test <@ same = ModelCarry.SameModel @>

    // Nothing a test project compiles from moved: the run stands under the new model.
    let carried, keptCompletion, carriedLaunch =
        acrossModelChange (Some 2L) (Some(identitiesOf [ "ProjA", "a"; "ProjB", "b"; "Tool", "x" ])) completion launch

    test <@ carried = ModelCarry.Carried @>
    test <@ keptCompletion = completion @>
    test <@ carriedLaunch.ModelGeneration = Some 2L @>

    // ProjB's inputs moved: its result is revoked, ProjA's stands, and the run is no
    // longer a full suite.
    let revoked, partialCompletion, partialLaunch =
        acrossModelChange (Some 2L) (Some(identitiesOf [ "ProjA", "a"; "ProjB", "b2" ])) completion launch

    test <@ revoked = ModelCarry.Revoked(Set.ofList [ "ProjB" ]) @>
    test <@ partialCompletion.Results |> Map.keys |> List.ofSeq = [ "ProjA" ] @>
    test <@ partialCompletion.Verification = Ran RunScope.Partial @>
    test <@ partialLaunch.Selection |> Map.keys |> List.ofSeq = [ "ProjA" ] @>
    test <@ partialLaunch.ModelGeneration = Some 2L @>

    // Everything moved: nothing stands, and the launch is left under its own model so the
    // run earns nothing.
    let allMoved, _, unchangedLaunch =
        acrossModelChange (Some 2L) (Some(identitiesOf [ "ProjA", "a2"; "ProjB", "b2" ])) completion launch

    test <@ allMoved = ModelCarry.Revoked(Set.ofList [ "ProjA"; "ProjB" ]) @>
    test <@ unchangedLaunch = launch @>

    // No identities, or no model now: nothing can be shown unchanged.
    let blind, _, _ = acrossModelChange (Some 2L) None completion launch
    test <@ blind = ModelCarry.Unprovable @>

    let rediscovering, _, _ =
        acrossModelChange None (Some(identitiesOf [ "ProjA", "a" ])) completion launch

    test <@ rediscovering = ModelCarry.Unprovable @>

[<Fact>]
let ``a run-tests reply leaves out the projects a mid-run model change revoked`` () =
    // AUTOMATION-1569 E. The reply used to be built from the run's raw results before the
    // fold applied `acrossModelChange`, so the CLI read "passed" for a revoked project.
    let finished =
        testsFinishedEvent
            [ "ProjA", passed false; "ProjB", passed false ]
            (fullSuiteLaunch [ "ProjA"; "ProjB" ]
             |> withInputs 1L [ "ProjA", "a"; "ProjB", "b" ])

    let completion, launch =
        match finished with
        | Custom(TestsFinished(_, completed, launch)) -> completed, launch
        | _ -> failwith "expected TestsFinished"

    let replyFor current =
        let carry, _, _ =
            acrossModelChange (Some 2L) (Some(identitiesOf current)) completion launch

        let reply =
            formatStandingResultsJson
                (revokedProjects carry completion)
                None
                Map.empty
                { Results = completion.Results
                  Elapsed = TimeSpan.Zero }

        use doc = JsonDocument.Parse reply

        doc.RootElement.GetProperty("projects").EnumerateArray()
        |> Seq.map (fun p -> p.GetProperty("project").GetString())
        |> List.ofSeq

    test <@ replyFor [ "ProjA", "a"; "ProjB", "b2" ] = [ "ProjA" ] @>
    test <@ replyFor [ "ProjA", "a2"; "ProjB", "b2" ] |> List.isEmpty @>
    // POSITIVE CONTROL: a model change that touched no test project leaves the reply whole.
    test <@ replyFor [ "ProjA", "a"; "ProjB", "b" ] = [ "ProjA"; "ProjB" ] @>

[<Fact>]
let ``a receipt speaks for a later model only while every project it covered is unchanged`` () =
    let receipt: TestEvidenceReceipt =
        { InputTreeHash = Some "tree"
          BeforeRun = noBeforeRunWitness
          ModelGeneration = Some 1L
          ProjectInputs =
            Some(Map.ofList [ "ProjA", ("/repo/ProjA.fsproj", "a"); "ProjB", ("/repo/ProjB.fsproj", "b") ])
          RunId = Guid.NewGuid()
          Coverage = Map.ofList [ "ProjA", CoveredWholeProject ]
          Seeds = []
          ZeroSelection = ZeroSelection.NotAZero
          FullSuiteCause = FullSuiteCause.SelectionReachedEveryProject
          SelectedBy = []
          SeedFanout = SeedFanoutReading.NoSelection
          Price = None }

    test <@ receiptSpeaksFor (Some 1L) None receipt @>
    // ProjB is not covered, so its move does not matter; ProjA's does.
    test <@ receiptSpeaksFor (Some 2L) (Some(identitiesOf [ "ProjA", "a"; "ProjB", "b2" ])) receipt @>
    test <@ not (receiptSpeaksFor (Some 2L) (Some(identitiesOf [ "ProjA", "a2"; "ProjB", "b" ])) receipt) @>
    test <@ not (receiptSpeaksFor (Some 2L) None receipt) @>
    test <@ not (receiptSpeaksFor None (Some(identitiesOf [ "ProjA", "a" ])) receipt) @>

    test
        <@
            not (
                receiptSpeaksFor
                    (Some 2L)
                    (Some(identitiesOf [ "ProjA", "a" ]))
                    { receipt with
                        Coverage = RunCoverage.none }
            )
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an already-verified skip after a full suite shows the full suite, not NOTHING VERIFIED`` () =
    // A green confirm: the full suite passed, then the build that followed it launched a
    // run that selected nothing because nothing had changed. The verdict was green, but
    // the plugin line read "NOTHING VERIFIED: 0 test project(s) ran" and the check said
    // "the tests ran 2 times", counting a batch that executed nothing and wrote no run
    // directory.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                (fullSuiteLaunch [ "ProjA"; "ProjB" ] |> bindReceiptTree repoRoot)

        let skip =
            { emptyLaunch with
                ZeroSelection = ZeroSelection.AlreadyVerified }
            |> bindReceiptTree repoRoot
            |> testsFinishedEvent []

        let _, statuses, _, final = driveRuns handler [ fullRun; skip ]
        let fullRunId = runIdOfFinished fullRun

        match lastStatus statuses with
        | PluginStatus.Completed(_, verdict) ->
            let fullRunText = fullRunId.ToString("N")
            test <@ verdict.NothingVerified = None @>
            test <@ verdict.Summary.Contains fullRunText @>
        | other -> Assert.Fail($"expected a completed status, got %A{other}")

        let report = receiptScope repoRoot handler final
        test <@ report.RunId = Some fullRunId @>
        test <@ report.SessionRuns = [ fullRunId ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a run that selected nothing with no earlier receipt still says NOTHING VERIFIED`` () =
    // The control: with no full suite behind it, an empty run is an absence of evidence.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA" ]) None None None None []

        let skip =
            { emptyLaunch with
                ZeroSelection = ZeroSelection.AlreadyVerified }
            |> bindReceiptTree repoRoot
            |> testsFinishedEvent []

        let _, statuses, _, _ = driveRuns handler [ skip ]

        match lastStatus statuses with
        | PluginStatus.Completed(_, verdict) -> test <@ verdict.NothingVerified.IsSome @>
        | other -> Assert.Fail($"expected a completed status, got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a run that completes while the model is being re-discovered waits for it, then is carried`` () =
    // The completion lands mid re-discovery: no generation to compare against, so it used
    // to be revoked whole. It waits for the re-discovery to settle (the host reports
    // `Rediscovering` for its first three reads), then is compared per project.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA" ]) None None None None []

        let reads = ref 0
        let fsproj = "/repo/ProjA.fsproj"
        let recordingCtx, _, _ = makeTestPruneRecordingCtx ()

        let ctx =
            { recordingCtx with
                ProjectGraph =
                    { recordingCtx.ProjectGraph with
                        ObserveModel =
                            fun () ->
                                reads.Value <- reads.Value + 1

                                if reads.Value <= 3 then
                                    FsHotWatch.ProjectModel.Observation.Rediscovering 2L
                                else
                                    fixtureModelOf 2L
                        ObserveProjectInputs = fun () -> Some(2L, Map.ofList [ fsproj, "a" ])
                        GetAllProjects = fun () -> [ fsproj ] } }

        let finished =
            testsFinishedEvent
                [ "ProjA", passed false ]
                ({ fullSuiteLaunch [ "ProjA" ] with
                    ModelGeneration = Some 1L
                    ProjectInputs = Some(Map.ofList [ "ProjA", (fsproj, "a") ]) }
                 |> bindReceiptTree repoRoot)

        let state = handler.Update ctx handler.Init finished |> Async.RunSynchronously

        test <@ reads.Value > 3 @>
        test <@ state.EvidenceReceipt |> Option.map _.RunId = Some(runIdOfFinished finished) @>

        test
            <@
                (state :> IEarnedEvidenceState).EarnedEvidence
                |> Option.map (fun evidence -> evidence.Generation, evidence.FailureReasons) = Some(2L, [])
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a narrower run that keeps the receipt leaves no revocation reason behind`` () =
    // `ReceiptRevoked` says why no receipt stands; a narrower run keeps one standing, so
    // no reason survives it for `test-scope` to report. A reason beside a standing receipt
    // cannot be held at all (`HeldReceipt`); a narrower transition over a revoked one
    // leaves neither.
    test
        <@ ReceiptTransition.hold (HeldReceipt.Revoked "stale") ReceiptTransition.Narrower None = HeldReceipt.NoneYet @>

    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ctx = ctxUnderModel (fun () -> 7L)

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let narrowRun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                ({ filteredLaunch [ "ProjB", [ "ProjBTests" ] ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let afterFull = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously

        let final = handler.Update ctx afterFull narrowRun |> Async.RunSynchronously

        test <@ final.EvidenceReceipt |> Option.map _.RunId = Some(runIdOfFinished fullRun) @>
        test <@ final.ReceiptRevoked = None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a quiet completion that folds while an obligation is owed keeps the receipt's evidence, so a later narrower run grades the full suite``
    ()
    =
    // The cold `check` that ended red over a full suite that had just passed: the build's
    // `BuildSucceeded` launched a quiet run (nothing to select), the cold scan's last
    // cohort folded symbols into the queue while it was in flight, and the quiet
    // completion kept the full suite's receipt but published an evidence of its own,
    // refusing for those symbols. The narrower run that then verified them found no
    // evidence naming the receipt's run, so it published its own beside the receipt it
    // kept, and the verdict found "no evidence receipt for the graded run".
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ctx = ctxUnderModel (fun () -> 7L)

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let quietRun =
            testsFinishedEvent
                []
                ({ emptyLaunch with
                    ModelGeneration = Some 7L
                    ZeroSelection = ZeroSelection.AlreadyVerified }
                 |> bindReceiptTree repoRoot)

        let narrowRun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                ({ filteredLaunch [ "ProjB", [ "ProjBTests" ] ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let evidenceRun (state: TestPruneState) =
            (state :> IEarnedEvidenceState).EarnedEvidence |> Option.map _.RunId

        let afterFull = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously

        // An obligation owed when the quiet completion folds. Any owed obligation takes
        // the fold down the same arm; this one needs no symbol index.
        let owing =
            { afterFull with
                Debt =
                    { afterFull.Debt with
                        UnknownDebt = [ "a ledger could not be read (fixture)" ] } }

        let afterQuiet = handler.Update ctx owing quietRun |> Async.RunSynchronously

        // The receipt and the evidence name one run.
        test <@ afterQuiet.EvidenceReceipt |> Option.map _.RunId = Some(runIdOfFinished fullRun) @>
        test <@ evidenceRun afterQuiet = Some(runIdOfFinished fullRun) @>

        let discharged =
            { afterQuiet with
                Debt =
                    { afterQuiet.Debt with
                        UnknownDebt = [] } }

        let final = handler.Update ctx discharged narrowRun |> Async.RunSynchronously
        let report = receiptScopeUnder repoRoot handler final 7L

        test <@ report.RunId = Some(runIdOfFinished fullRun) @>
        test <@ evidenceRun final = Some(runIdOfFinished fullRun) @>
        test <@ report.Scope = FsHotWatch.Cli.IpcParsing.FullSuite(2, Some FullSuiteCause.Requested) @>
        test <@ receiptGate report final 7L = None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a quiet completion that keeps a narrower receipt while an obligation is owed refuses with that receipt's run``
    ()
    =
    // A receipt that did not run the whole suite cannot vouch for an obligation owed on its
    // tree. Its evidence refuses for it — the evidence of the run the receipt names.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ctx = ctxUnderModel (fun () -> 7L)

        let narrowRun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                ({ filteredLaunch [ "ProjB", [ "ProjBTests" ] ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let quietRun =
            testsFinishedEvent
                []
                ({ emptyLaunch with
                    ModelGeneration = Some 7L
                    ZeroSelection = ZeroSelection.AlreadyVerified }
                 |> bindReceiptTree repoRoot)

        let afterNarrow =
            handler.Update ctx handler.Init narrowRun |> Async.RunSynchronously

        test <@ afterNarrow.EvidenceReceipt |> Option.map _.RunId = Some(runIdOfFinished narrowRun) @>

        let owing =
            { afterNarrow with
                Debt =
                    { afterNarrow.Debt with
                        UnknownDebt = [ "a ledger could not be read (fixture)" ] } }

        let afterQuiet = handler.Update ctx owing quietRun |> Async.RunSynchronously
        let evidence = (afterQuiet :> IEarnedEvidenceState).EarnedEvidence

        test <@ afterQuiet.EvidenceReceipt |> Option.map _.RunId = Some(runIdOfFinished narrowRun) @>
        test <@ evidence |> Option.map _.RunId = Some(runIdOfFinished narrowRun) @>

        test
            <@
                evidence
                |> Option.exists (fun held ->
                    held.FailureReasons
                    |> List.contains
                        "1 verification obligation(s) remain pending: recovery 1 [a ledger could not be read (fixture)]")
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a receipt whose run's evidence is not held is not kept over a narrower run`` () =
    // However the state came to hold a receipt with no evidence for its run, a narrower
    // run must not keep it: it would publish its own evidence beside a receipt naming
    // another run. It earns its own receipt instead, and the two name one run.
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let ctx = ctxUnderModel (fun () -> 7L)

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let narrowRun =
            testsFinishedEvent
                [ "ProjA", impactSkipped; "ProjB", passed true ]
                ({ filteredLaunch [ "ProjB", [ "ProjBTests" ] ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let afterFull = handler.Update ctx handler.Init fullRun |> Async.RunSynchronously
        let unvouched = { afterFull with Earned = None }

        let final = handler.Update ctx unvouched narrowRun |> Async.RunSynchronously
        let report = receiptScopeUnder repoRoot handler final 7L

        test <@ final.EvidenceReceipt |> Option.map _.RunId = Some(runIdOfFinished narrowRun) @>
        test <@ report.RunId = Some(runIdOfFinished narrowRun) @>
        test <@ (final :> IEarnedEvidenceState).EarnedEvidence |> Option.map _.RunId = report.RunId @>

        // What the gate says is about that run's own evidence (a filtered run with no
        // baseline to lean on refuses), never that no evidence names the graded run.
        test
            <@
                receiptGate report final 7L
                |> Option.exists (fun refusal -> refusal.StartsWith "no evidence receipt")
                |> not
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``test-scope sends the evidence for the run it grades from the same state`` () =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let state =
            handler.Update (ctxUnderModel (fun () -> 7L)) handler.Init fullRun
            |> Async.RunSynchronously

        let report = receiptScopeUnder repoRoot handler state 7L

        let expected: FsHotWatch.Cli.IpcParsing.ModelReceipt =
            { RunId = Some(runIdOfFinished fullRun)
              Generation = 7L
              Refusals = [] }

        test <@ report.GradedEvidence = FsHotWatch.Cli.IpcParsing.GradedEvidenceReading.Reported(Some expected) @>

        // No evidence for the graded run in that state: the reply says so, never omits it.
        let unvouched = receiptScopeUnder repoRoot handler { state with Earned = None } 7L

        test <@ unvouched.RunId = Some(runIdOfFinished fullRun) @>
        test <@ unvouched.GradedEvidence = FsHotWatch.Cli.IpcParsing.GradedEvidenceReading.Reported None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cohort seal that left a checkable file unchecked refuses the test receipt it grades`` () =
    // A daemon that runs tests earns its green from a test receipt, and a scan that
    // failed to check a file of the model leaves that file's symbols out of the impact
    // graph the run was selected from. The seal accounts for every checkable file of the
    // model, and a member with no completed analysis refuses the receipt, naming the file.
    withReceiptSource (fun repoRoot source ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        let fullRun =
            testsFinishedEvent
                [ "ProjA", passed false; "ProjB", passed false ]
                ({ fullSuiteLaunch [ "ProjA"; "ProjB" ] with
                    ModelGeneration = Some 7L }
                 |> bindReceiptTree repoRoot)

        let earned =
            handler.Update (ctxUnderModel (fun () -> 7L)) handler.Init fullRun
            |> Async.RunSynchronously

        let sealOver (members: string list) =
            let ctx = ctxUnderModel (fun () -> 7L)

            let ctx =
                { ctx with
                    ProjectGraph =
                        { ctx.ProjectGraph with
                            ObserveCheckableFiles =
                                fun () -> Some(7L, members |> List.map AbsFilePath.create |> Set.ofList) } }

            let state =
                handler.Update
                    ctx
                    earned
                    (BatchChecked
                        { fakeBatchChecked [] with
                            ModelGeneration = Some 7L })
                |> Async.RunSynchronously

            state, receiptScopeUnder repoRoot handler state 7L

        // Positive control: a seal over a model with no checkable file left unchecked grades
        // the run green.
        let clean, cleanReport = sealOver []
        test <@ receiptGate cleanReport clean 7L = None @>

        // The scan never produced a completed analysis of `Value.fs`.
        let truncated, report = sealOver [ source ]
        test <@ report.RunId = Some(runIdOfFinished fullRun) @>

        test
            <@
                receiptGate report truncated 7L
                |> Option.exists (fun refusal -> refusal.Contains source)
            @>

        test
            <@
                match report.GradedEvidence with
                | FsHotWatch.Cli.IpcParsing.GradedEvidenceReading.Reported(Some graded) ->
                    graded.Refusals |> List.exists (fun refusal -> refusal.Contains source)
                | _ -> false
            @>

        // A daemon that runs tests publishes no analysis-only receipt beside its test one.
        test <@ ((truncated :> IAnalysisEvidenceState).AnalysisEvidence) = None @>)

[<Fact>]
let ``a completion warns when its receipt and its evidence name different runs`` () =
    let receiptRun = Guid.Parse("a0000000-1200-4000-8000-000000000001")

    let receipt: TestEvidenceReceipt =
        { InputTreeHash = Some "tree"
          BeforeRun = noBeforeRunWitness
          ModelGeneration = Some 7L
          ProjectInputs = None
          RunId = receiptRun
          Coverage = RunCoverage.none
          Seeds = []
          ZeroSelection = ZeroSelection.NotAZero
          FullSuiteCause = FullSuiteCause.SelectionReachedEveryProject
          SelectedBy = []
          SeedFanout = SeedFanoutReading.NoSelection
          Price = None }

    test <@ receiptEvidenceMismatch (Some 7L) None None = None @>
    // No model: no run can hold evidence, so a receipt without any is not a mismatch.
    test <@ receiptEvidenceMismatch None (Some receipt) None = None @>

    test
        <@
            receiptEvidenceMismatch (Some 7L) (Some receipt) None = Some
                "the receipt grades run a0000000120040008000000000000001 but the model evidence names no run; a check graded from this state refuses its green"
        @>

// ---------------------------------------------------------------------------
// A trigger an in-flight run already satisfies is absorbed, not re-run.
//
// The shape: a run launches with a project UNFILTERED, then — while it runs — a scan
// re-derives the same runtime-coverage obligation for that project (a newer generation)
// and a late build's dependency fanout queues a force-run of it. Neither moved the input
// tree, so the run executed exactly the tests those triggers would ask for, over the
// tree they were raised against. Its green must discharge them; otherwise the queued
// re-run executes the whole project a second time.
//
// A filtered run that did not name the classes, a red, and an edit after launch (the tree
// moved) discharge nothing: the re-run still owes them.
// ---------------------------------------------------------------------------

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("unfiltered-green-over-the-launch-tree", true)>]
[<InlineData("filtered-run-missing-the-classes", false)>]
[<InlineData("covering-project-failed", false)>]
[<InlineData("edited-after-launch", false)>]
let ``a trigger raised during an unfiltered run of its project is absorbed by that run's green``
    (shape: string, absorbed: bool)
    =
    withReceiptSource (fun repoRoot source ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        // Launched at generation 1; re-derived mid-run by a scan, so now at generation 2.
        let launchedObligations = Map.ofList [ "src/Value.fs", Map.ofList [ "ProjA", 1L ] ]
        let rederived = Map.ofList [ "src/Value.fs", Map.ofList [ "ProjA", 2L ] ]

        let prior =
            { handler.Init with
                Debt =
                    { handler.Init.Debt with
                        RuntimeObligations = rederived }
                PendingForceRunProjects = Set.ofList [ "ProjA" ] }

        let projA =
            match shape with
            | "filtered-run-missing-the-classes" -> ProjectClasses(Set.ofList [ "ProjATests" ])
            | _ -> ProjectInFull

        // ProjB ran filtered, so the run is NOT the whole suite: only ProjA's own scope
        // can absorb anything.
        let launch =
            { filteredLaunch [ "ProjB", [ "ProjBTests" ] ] with
                RuntimeProjectsByFile = launchedObligations }
            |> fun launch ->
                { launch with
                    Selection = Map.add "ProjA" projA launch.Selection }
            |> bindReceiptTree repoRoot

        if shape = "edited-after-launch" then
            File.WriteAllText(source, "module Value\nlet answer = 2\n")

        let results =
            match shape with
            | "covering-project-failed" -> [ "ProjA", failedProjA; "ProjB", passed true ]
            | "filtered-run-missing-the-classes" -> [ "ProjA", passed true; "ProjB", passed true ]
            | _ -> [ "ProjA", passed false; "ProjB", passed true ]

        let ctx, _, _ = makeTestPruneRecordingCtx ()

        let after =
            handler.Update ctx prior (testsFinishedEvent results launch)
            |> Async.RunSynchronously

        if absorbed then
            test <@ Map.isEmpty after.Debt.RuntimeObligations @>
            test <@ Set.isEmpty after.PendingForceRunProjects @>
        else
            test <@ after.Debt.RuntimeObligations = rederived @>
            test <@ after.PendingForceRunProjects = Set.ofList [ "ProjA" ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unfiltered run absorbs only its own project's triggers`` () =
    withReceiptSource (fun repoRoot _ ->
        let handler =
            create ":memory:" repoRoot (Some [ projConfig "ProjA"; projConfig "ProjB" ]) None None None None []

        // ProjB's obligation and fanout ask for MORE than this run executed for ProjB (a
        // class filter), so they still owe a run.
        let owed = Map.ofList [ "src/Value.fs", Map.ofList [ "ProjA", 2L; "ProjB", 1L ] ]

        let prior =
            { handler.Init with
                Debt =
                    { handler.Init.Debt with
                        RuntimeObligations = owed }
                PendingForceRunProjects = Set.ofList [ "ProjA"; "ProjB" ] }

        let launch =
            filteredLaunch [ "ProjB", [ "ProjBTests" ] ]
            |> fun launch ->
                { launch with
                    Selection = Map.add "ProjA" ProjectInFull launch.Selection }
            |> bindReceiptTree repoRoot

        let ctx, _, _ = makeTestPruneRecordingCtx ()

        let after =
            handler.Update ctx prior (testsFinishedEvent [ "ProjA", passed false; "ProjB", passed true ] launch)
            |> Async.RunSynchronously

        test <@ after.Debt.RuntimeObligations = Map.ofList [ "src/Value.fs", Map.ofList [ "ProjB", 1L ] ] @>
        test <@ after.PendingForceRunProjects = Set.ofList [ "ProjB" ] @>)

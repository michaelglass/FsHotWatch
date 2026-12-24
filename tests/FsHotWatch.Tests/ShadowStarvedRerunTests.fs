/// FSHW-156: a fail recorded for a project re-run alone under starvation, and a fail that names
/// no test at all. Shape of intelligence's nightly replay of 2026-12-19T01:50Z, tree b170830f:
/// the starvation re-run failed one named Integration test, the fail was filed without the name,
/// and the run that passed the test could not clear it, so the lookup stayed red on a green check.
///
/// The failing check is projected from a run directory as the daemon leaves one: the re-run's
/// report, the starvation record beside it and, when it was killed, the timeout marker. Every
/// time is a value the test chose.
module FsHotWatch.Tests.ShadowStarvedRerunTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Cli
open FsHotWatch.Cli.ShadowVerdict
open FsHotWatch.TestPrune
open FsHotWatch.Tests.TestHelpers

let private t0 = DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero)

let private project = "A.Tests"

let private failRun = Guid(156, 0s, 0s, Array.zeroCreate 8)

let private configured: Configured =
    { RequiredPlugins = [ PluginInputs.RequiredPlugin.wholeTree "build" "build reads the whole tree" ]
      TestProjects = [ project ] }

/// The re-run's report: A.C.x failed, A.C.y passed, and `unnamed` more failures are counted
/// but have no row.
let private rerunReport (unnamed: int) =
    $"""{{"results":{{"summary":{{"tests":%d{2 + unnamed},"passed":1,"failed":%d{1 + unnamed},"pending":0,"skipped":0,"other":0}},"tests":[{{"name":"A.C.x","status":"failed"}},{{"name":"A.C.y","status":"passed"}}]}}}}"""

[<RequireQualifiedAccess>]
type private RerunEnd =
    | Failed
    | TimedOutAgain

/// The run directory of a run that re-ran the project alone, red both times.
let private leaveRunDirectory (repo: string) (unnamed: int) (ended: RerunEnd) =
    let dir = Ctrf.runDir repo failRun
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(Path.Combine(dir, project + Ctrf.ReportSuffix), rerunReport unnamed)

    let quiet: Starvation.Reading = { Cores = 12; Samples = [] }

    let record: Starvation.Record =
        { Project = project
          TimedOut = Starvation.ProjectTimedOut(TimeSpan.FromSeconds 2.0)
          FirstAttempt = quiet
          Rerun = quiet
          RerunOutcome = "failed"
          PassedAlone = false
          AttemptDir = Path.Combine(dir, Starvation.AttemptDirName) }

    Starvation.write (Starvation.Policy.rerunAlone []) dir record

    match ended with
    | RerunEnd.Failed -> ()
    | RerunEnd.TimedOutAgain -> File.WriteAllText(TimeoutMarker.pathIn dir project, """{"timeoutSec":2}""")

/// Check N, as `ofVerdict` projects it from that run directory: red, over tree T1, its failing
/// run the graded one, filed under `scope`.
let private failingCheck (repo: string) (scope: GradedScope) : Observation =
    let runs: Verdict.RunSuites list =
        [ { RunId = Some failRun
            Suites = Verdict.suiteVerdicts repo (Some failRun) } ]

    let verdict =
        Verdict.create
            Verdict.Check
            (BaselineFixtures.reportOf (IpcParsing.FullSuite(1, None)))
            ({ Hash = "sha256:t1"
               FileCount = 1
               SkippedCount = 0
               DeclaredCount = 0
               AbsentDeclarationCount = 0 }
            : TreeHash.Tree)
            (Some [])
            Verdict.Red
            1
            [ { Name = "build"
                Outcome = Verdict.PluginOutcome.Ok
                ElapsedMs = Some 1L
                Summary = None }
              { Name = "test-prune"
                Outcome = Verdict.PluginOutcome.Fail
                ElapsedMs = Some 1L
                Summary = None } ]
            runs
            Verdict.CheckComparison.notRecorded
            []
            ProjectModelFixtures.available
            (fun _ -> Map.empty)
        |> Verdict.withTimedOut (Verdict.timedOutInsights repo runs)

    { ofVerdict repo verdict with
        Producer = "fshw 1"
        GradedRunId = Some(failRun.ToString "N")
        Scope = scope
        RunOrder = [ failRun.ToString "N" ]
        RecordedAt = t0 }

let private passed (run: string) (tests: string list) : Suite =
    { RunId = Some run
      Project = project
      Counts =
        { Total = tests.Length
          Passed = tests.Length
          Failed = 0
          Skipped = 0 }
      Passed = true
      FailedTests = Some []
      PassedTests = Set.ofList tests
      Report = None }

/// Check N+1 on the same tree: green, graded from run r2.
let private greenCheck (failing: Observation) (scope: GradedScope) (suites: Suite list) : Observation =
    { failing with
        Today = Class.Green
        TodayOutcome = "green"
        ExitCode = 0
        DiagnosticsFailed = false
        GradedRunId = Some "r2"
        Scope = scope
        Suites = suites
        RunOrder = suites |> List.choose _.RunId
        RecordedAt = t0.AddMinutes 50.0 }

let private withStore (body: string -> OutcomeStore.Store -> unit) =
    withTempDir "starved-rerun" (fun repo ->
        body
            repo
            (OutcomeStore.Store(
                { Root = storeRoot repo
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = 100_000_000L
                  Log = ignore }
            )))

let private observe repo (store: OutcomeStore.Store) (o: Observation) =
    observeWith repo store None (collectDue store) configured o

let private red = LookupVerdict.Answer.Red [ "test:A.Tests" ]

/// The outputs of the newest record at the project's key for `scope`.
let private outputsAt (store: OutcomeStore.Store) (o: Observation) (scope: string) =
    store.LookupWithOutputs(testKey o project scope) |> Option.bind snd

// --- criteria 1 and 2: the re-run's fail names its test, so passing the test clears it ---

[<Fact>]
let ``a starvation re-run that failed names the failed test, and a later run that passes the test clears it`` () =
    withStore (fun repo store ->
        leaveRunDirectory repo 0 RerunEnd.Failed
        let failing = failingCheck repo GradedScope.FullSuite
        // POSITIVE CONTROL: the suite under test is one the verdict says was re-run alone.
        test <@ (Verdict.suiteVerdicts repo (Some failRun)).Head.StarvedRerun.IsSome @>
        test <@ observe repo store failing = red @>
        test <@ TestFailureClearance.failedTestsOf (outputsAt store failing "full") = Some [ "A.C.x" ] @>

        let green =
            greenCheck failing GradedScope.ImpactFiltered [ passed "r2" [ "A.C.x" ] ]

        test <@ observe repo store green = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``a later run that did not pass the test the re-run failed leaves it red`` () =
    withStore (fun repo store ->
        leaveRunDirectory repo 0 RerunEnd.Failed
        let failing = failingCheck repo GradedScope.FullSuite
        observe repo store failing |> ignore

        test <@ observe repo store (greenCheck failing GradedScope.ImpactFiltered [ passed "r2" [ "A.C.y" ] ]) = red @>)

[<Fact>]
let ``a re-run that timed out again names no test, and passing the test its report lists does not clear it`` () =
    withStore (fun repo store ->
        leaveRunDirectory repo 0 RerunEnd.TimedOutAgain
        let failing = failingCheck repo GradedScope.FullSuite
        observe repo store failing |> ignore
        test <@ outputsAt store failing "full" = Some TestFailureClearance.UnnamedOutputs @>

        test <@ observe repo store (greenCheck failing GradedScope.ImpactFiltered [ passed "r2" [ "A.C.x" ] ]) = red @>)

// --- criterion 3: a fail with no known name says so, and only a complete green clears it ---

[<Fact>]
let ``an unnamed fail of a filtered run says so, and a complete green run on the tree clears it`` () =
    // The fail is at the tree's `impact` key and the complete green at its `full` key: a fail at
    // either is red, so the green's own record does not outrank the fail.
    withStore (fun repo store ->
        leaveRunDirectory repo 1 RerunEnd.Failed
        let failing = failingCheck repo GradedScope.ImpactFiltered
        test <@ observe repo store failing = red @>
        test <@ outputsAt store failing "impact" = Some TestFailureClearance.UnnamedOutputs @>

        let green =
            greenCheck failing GradedScope.FullSuite [ passed "r2" [ "A.C.x"; "A.C.y" ] ]

        test <@ observe repo store green = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``an unnamed full fail is cleared by the check's own complete run, though a filtered run was graded`` () =
    // Run r1 passed the whole suite and is the watermark the graded impact run r2 rests on.
    withStore (fun repo store ->
        leaveRunDirectory repo 1 RerunEnd.Failed
        let failing = failingCheck repo GradedScope.FullSuite
        observe repo store failing |> ignore

        let green =
            { greenCheck
                  failing
                  GradedScope.ImpactFiltered
                  [ passed "r1" [ "A.C.x"; "A.C.y" ]; passed "r2" [ "A.C.y" ] ] with
                Watermark = Some(Watermark.Run "r1") }

        test <@ observe repo store green = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``an unnamed fail is not cleared by a filtered green, whatever it passed`` () =
    withStore (fun repo store ->
        leaveRunDirectory repo 1 RerunEnd.Failed
        let failing = failingCheck repo GradedScope.FullSuite
        observe repo store failing |> ignore

        let green =
            greenCheck failing GradedScope.ImpactFiltered [ passed "r2" [ "A.C.x"; "A.C.y" ] ]

        test <@ observe repo store green = red @>)

[<Fact>]
let ``an unnamed fail is superseded by a complete green run later in the same check`` () =
    withStore (fun repo store ->
        leaveRunDirectory repo 1 RerunEnd.Failed
        let failing = failingCheck repo GradedScope.ImpactFiltered

        let green =
            greenCheck failing GradedScope.FullSuite (failing.Suites @ [ passed "r2" [ "A.C.x"; "A.C.y" ] ])

        test <@ observe repo store green = LookupVerdict.Answer.Green @>)

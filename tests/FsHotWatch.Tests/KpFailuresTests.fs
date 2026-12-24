/// AUTOMATION-2211: a full fail ANOTHER checkout filed at the K_P a project has now, which no
/// run since passed. The shadow lookup reads it from the box-wide store and is red. Today's
/// check knew only its own outstanding failures, so it never re-ran the test and was green.
///
/// Shape of intelligence's land check at 2026-12-12T06:38Z (fshw 0.14.0-alpha.167): the
/// AUTOMATION-2139 worker checkout's two full runs at kp 62c35933 each failed one named
/// Integration test. The land's two impact runs at that K_P passed 10 other tests. The lookup
/// read `test:Intelligence.Tests.Integration` red, and today read green. A check now re-selects
/// those named failures at launch (`KpFailures.atLaunch`). The run that passes them files the
/// clearance, and the lookup agrees with today. Every record is filed through the runner's own
/// filing function, and every time is a value the test chose.
module FsHotWatch.Tests.KpFailuresTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Cli
open FsHotWatch.Cli.ShadowVerdict
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.TestEvidenceRun
open FsHotWatch.Tests.TestHelpers

let private t0 = DateTimeOffset(2026, 12, 12, 4, 0, 0, TimeSpan.Zero)

let private projects = [ "A.Tests"; "B.Tests" ]

let private configured: Configured =
    { RequiredPlugins = [ PluginInputs.RequiredPlugin.wholeTree "build" "build reads the whole tree" ]
      TestProjects = projects }

let private candidate (project: string) : Candidate =
    { Project = project
      ProjectFile = $"/w/tests/%s{project}/%s{project}.fsproj"
      Closure = []
      TestConfig = "{}" }

/// The project's K_P: the same inputs in both checkouts.
let private kpOf (project: string) =
    TestEvidenceKey.ofLabels [ "toolchain", "t"; "closure", project; "scope", "verdict-tree" ]

let private fullKeyOf project = testActionKey (kpOf project) "full"

/// Each project's current full-run key, as the daemon names it at launch.
let private fullKeys =
    projects |> List.map (fun p -> p, (fullKeyOf p).Value) |> Map.ofList

/// The test classes the index holds for A.Tests.
let private classesOf (_: string list) = set [ "A.C"; "A.D" ]

let private reportOf (failed: string list) (passed: string list) (unnamedFailures: int) =
    let row (name: string) status =
        $"""{{"name":"%s{name}","status":"%s{status}"}}"""

    let rows =
        (passed |> List.map (fun n -> row n "passed"))
        @ (failed |> List.map (fun n -> row n "failed"))
        @ List.replicate unnamedFailures """{"status":"failed"}"""
        |> String.concat ","

    let f = failed.Length + unnamedFailures

    $"""{{"reportFormat":"CTRF","specVersion":"0.0.0","reportId":"r","results":{{"tool":{{"name":"xUnit.net v3"}},"summary":{{"tests":%d{f + passed.Length},"passed":%d{passed.Length},"failed":%d{f},"pending":0,"skipped":0,"other":0,"suites":1,"start":0,"stop":1}},"tests":[%s{rows}]}}}}"""

/// One project run in checkout `worktree`, `filtered` for an impact run, filed as the runner
/// files it `minutes` past t0 by run `runId`.
let private file
    (kp: OutcomeStore.Store)
    (worktree: string)
    (project: string)
    (runId: string)
    (minutes: float)
    (filtered: bool)
    (failed: string list)
    (passed: string list)
    (unnamedFailures: int)
    =
    let result =
        if failed.IsEmpty && unnamedFailures = 0 then
            Events.TestsPassed("", filtered, TimeSpan.FromSeconds 1.0)
        else
            Events.TestsFailed("", filtered, TimeSpan.FromSeconds 1.0)

    let run: ProducedRun =
        { Project = project
          Result = result
          Report = Some(reportOf failed passed unnamedFailures)
          CoverageRequired = false
          Coverage = None }

    let producer: TestEvidenceStore.Producer =
        { Worktree = worktree
          RunId = runId
          TreeHash = "sha256:t1"
          ProducerHash = "fshw 1"
          EarnedAt = t0.AddMinutes minutes }

    let key = Ok(kpOf project)

    outcomeRecordOf (candidate project) (Some key) (Some key) run producer
    |> Option.map (fileOutcome kp (fullKeyOf project) (RunPlace.ofProducer "box" producer) run)
    |> ignore

/// The other checkout (the AUTOMATION-2139 worker) failed A.C.x in a full run at the K_P.
let private otherCheckoutFailed (kp: OutcomeStore.Store) =
    file kp "/other" "A.Tests" "r0" 50.0 false [ "A.C.x" ] [ "A.C.y"; "A.D.z" ] 0

/// This checkout passed B.Tests in full at its K_P.
let private bPassedInFull (kp: OutcomeStore.Store) =
    file kp "/w" "B.Tests" "r1" 60.0 false [] [ "B.x" ] 0

let private suite (run: string) (project: string) (failed: string list) (passed: string list) : Suite =
    { RunId = Some run
      Project = project
      Counts =
        { Total = failed.Length + passed.Length
          Passed = passed.Length
          Failed = failed.Length
          Skipped = 0 }
      Passed = List.isEmpty failed
      FailedTests = Some failed
      PassedTests = Set.ofList passed
      Report = None }

/// This checkout's check, graded green from impact run r2.
let private check (suites: Suite list) : Observation =
    { Command = Verdict.Check
      Tree = "sha256:t1"
      Producer = "fshw 1"
      Worktree = "/w"
      Today = Class.Green
      TodayOutcome = "green"
      ExitCode = 0
      Plugins = [ "build", Some OutcomeStore.Outcome.Pass ]
      DiagnosticsFailed = false
      GradedRunId = Some "r2"
      Watermark = None
      Scope = GradedScope.ImpactFiltered
      Suites = suites
      RunOrder = [ "r1"; "r2" ]
      RecordedAt = t0.AddMinutes 160.0
      OutcomeKeys = fullKeys }

let private withStores (body: string -> OutcomeStore.Store -> OutcomeStore.Store -> unit) =
    withTempDir "kp-failures" (fun repo ->
        let open' (root: string) =
            OutcomeStore.Store(
                { Root = root
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = 100_000_000L
                  Log = ignore }
            )

        body repo (open' (storeRoot repo)) (open' (Path.Combine(repo, "kp-store"))))

let private named (failures: OutstandingFailure list) =
    failures |> List.map (fun f -> f.Project, f.Class, f.Method)

[<Fact>]
let ``a check re-selects the failure another checkout filed at its K_P, and its pass turns the lookup green with today``
    ()
    =
    withStores (fun repo store kp ->
        otherCheckoutFailed kp
        bPassedInFull kp

        test <@ named (KpFailures.atLaunch kp classesOf fullKeys) = [ "A.Tests", Some "A.C", Some "x" ] @>

        // The launch ran the re-selected A.C.x beside the class its edit selected.
        file kp "/w" "A.Tests" "r2" 150.0 true [] [ "A.C.x"; "A.C.y" ] 0

        let o =
            check
                [ suite "r2" "A.Tests" [] [ "A.C.x"; "A.C.y" ]
                  suite "r1" "B.Tests" [] [ "B.x" ] ]

        test <@ observeWith repo store (Some kp) (collectDue store) configured o = LookupVerdict.Answer.Green @>
        test <@ List.isEmpty (KpFailures.atLaunch kp classesOf fullKeys) @>)

[<Fact>]
let ``a K_P fail a later full run passed re-selects nothing`` () =
    withStores (fun _ _ kp ->
        otherCheckoutFailed kp
        file kp "/w" "A.Tests" "r1" 60.0 false [] [ "A.C.x"; "A.C.y"; "A.D.z" ] 0

        test <@ List.isEmpty (KpFailures.atLaunch kp classesOf fullKeys) @>)

[<Fact>]
let ``a K_P fail whose report names no failure is left to the lookup`` () =
    withStores (fun _ _ kp ->
        file kp "/other" "A.Tests" "r0" 50.0 false [] [ "A.C.y" ] 1

        test <@ List.isEmpty (KpFailures.atLaunch kp classesOf fullKeys) @>)

[<Fact>]
let ``a K_P fail whose report names no failure says so, and a complete green run at the K_P answers for it`` () =
    withStores (fun repo store kp ->
        file kp "/other" "A.Tests" "r0" 50.0 false [] [ "A.C.y" ] 1
        bPassedInFull kp

        let filed = kp.LookupWithOutputs(fullKeyOf "A.Tests") |> Option.bind snd

        test <@ filed = Some TestFailureClearance.UnnamedOutputs @>

        let o =
            check [ suite "r2" "A.Tests" [] [ "A.C.y" ]; suite "r1" "B.Tests" [] [ "B.x" ] ]

        file kp "/w" "A.Tests" "r2" 150.0 true [] [ "A.C.y" ] 0

        test
            <@
                observeWith repo store (Some kp) (collectDue store) configured o = LookupVerdict.Answer.Red
                    [ "test:A.Tests" ]
            @>

        file kp "/w" "A.Tests" "r3" 155.0 false [] [ "A.C.x"; "A.C.y" ] 0
        test <@ observeWith repo store (Some kp) (collectDue store) configured o = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``a failed test whose name has a dot after its class is split at the indexed class`` () =
    withStores (fun _ _ kp ->
        file kp "/other" "A.Tests" "r0" 50.0 false [ "A.C.handles v1.2 input" ] [ "A.C.y" ] 0

        test
            <@ named (KpFailures.atLaunch kp classesOf fullKeys) = [ "A.Tests", Some "A.C", Some "handles v1.2 input" ] @>)

[<Fact>]
let ``a K_P failure the ledger already owes is not owed twice`` () =
    withStores (fun _ _ kp ->
        otherCheckoutFailed kp
        let fromKp = KpFailures.atLaunch kp classesOf fullKeys

        let owed =
            { fromKp.Head with
                File = "tests/A.Tests/C.fs"
                Entry = ErrorLedger.ErrorEntry.error "observed full-run failure" }

        test <@ KpFailures.merge [ owed ] fromKp = [ owed ] @>)

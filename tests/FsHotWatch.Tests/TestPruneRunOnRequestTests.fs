/// A daemon configured with `tests.runOn: "request"` launches no test run on its own.
///
/// Its builds still fold what they change into the debt, so nothing is forgotten: the
/// run a build leaves owed is HELD, not dropped. It launches when a command asks for it
/// (`set-scope owed`, which `check` sends; `set-scope full`, which `confirm` sends; or
/// `run-tests`), and once that run has executed, the session holds again. Without this a
/// daemon with no full-suite baseline widens the first run an edit provokes to every
/// configured project, unasked.
///
/// These drive the real BuildCompleted → run → TestsFinished flow with `sh` runners that
/// leave a receipt per launch, so what ran is read from disk.
module FsHotWatch.Tests.TestPruneRunOnRequestTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.CheckPipeline
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.PluginQueries
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.RunLaunch
open FsHotWatch.TestPrune.PluginState
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.CoverageArtifacts
open TestPrune.AstAnalyzer
open TestPrune.Database
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport

/// A runner that appends one line to `runs` per launch and fails while `failFlag` exists.
let private runner (tmpDir: string) (project: string) (failedTest: string) : TestConfig =
    let runs = Path.Combine(tmpDir, $"%s{project}-runs")
    let failFlag = Path.Combine(tmpDir, $"%s{project}-fail")

    { Project = project
      Command = "sh"
      Args =
        $"-c \"echo run >> %s{runs}; if [ -f %s{failFlag} ]; then echo 'failed %s{failedTest} (1ms)'; exit 1; fi; exit 0\""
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
      AlwaysClasses = [] }

let private runsOf (tmpDir: string) (project: string) : int =
    let path = Path.Combine(tmpDir, $"%s{project}-runs")

    if File.Exists path then
        File.ReadAllLines path |> Array.length
    else
        0

let private setFailing (tmpDir: string) (project: string) (failing: bool) =
    let flag = Path.Combine(tmpDir, $"%s{project}-fail")

    if failing then
        File.WriteAllText(flag, "")
    elif File.Exists flag then
        File.Delete flag

let private twoProjectDb (tmpDir: string) : string =
    let dbPath = Path.Combine(tmpDir, "tp.db")
    let db = Database.create dbPath
    PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"
    PendingQueueHelpers.seedCoveredSymbol db "Lib.bar" "Bar.fs" "P2" "P2Tests" "barTest"
    dbPath

/// A daemon session started in `mode`.
let private sessionIn (mode: TestMode) (tmpDir: string) (dbPath: string) (configs: TestConfig list) =
    let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

    let handler =
        createWithTracesIn
            []
            mode
            None
            RestartBaselines.OwnCheckoutOnly
            None
            Set.empty
            Map.empty
            (fun () -> Map.empty)
            dbPath
            TestPrune.Domain.WalkPolicy.FollowAll
            tmpDir
            (Some configs)
            None
            None
            None
            None
            []

    host.RegisterHandler(handler)
    host

/// A daemon session that runs tests only on request: the mode `tests.runOn: "request"`
/// starts a daemon in.
let private onRequestSession = sessionIn (TestMode.startingWith false)

let private settleAfter (host: PluginHost) (provoke: unit -> unit) =
    let await = beginAwaitNextTerminal host "test-prune"
    provoke ()
    test <@ await.Wait(HangWait) @>
    waitForQuiescent host 10000

let private build (host: PluginHost) =
    settleAfter host (fun () -> host.EmitBuildCompleted(BuildSucceeded))

let private requestOwed (host: PluginHost) =
    settleAfter host (fun () ->
        host.RunCommand("set-scope", [| """{"scope":"owed"}""" |])
        |> Async.RunSynchronously
        |> ignore)

let private baselineOf (tmpDir: string) : FullSuiteBaseline.Baseline option =
    match FullSuiteBaseline.load tmpDir with
    | FullSuiteBaseline.LoadedBaseline.Loaded b -> b
    | FullSuiteBaseline.LoadedBaseline.Unreadable reason -> failwith $"baseline unreadable: {reason}"

[<Fact(Timeout = 60000)>]
let ``with no baseline, a build launches nothing until a command asks, then the asked run earns the baseline`` () =
    withTempDir "on-request-cold" (fun tmpDir ->
        let dbPath = twoProjectDb tmpDir

        let configs =
            [ runner tmpDir "P1" "P1Tests.fooTest"; runner tmpDir "P2" "P2Tests.barTest" ]

        let host = onRequestSession tmpDir dbPath configs

        // The build a daemon's first scan (or an agent's first edit) produces. With no
        // baseline, a session that launches owed runs would widen this to every project.
        build host
        test <@ runsOf tmpDir "P1" = 0 && runsOf tmpDir "P2" = 0 @>
        test <@ (baselineOf tmpDir).IsNone @>

        // `check` asks for the owed run: it launches at once, over the tree already built.
        requestOwed host
        test <@ runsOf tmpDir "P1" = 1 && runsOf tmpDir "P2" = 1 @>

        match baselineOf tmpDir with
        | Some b -> test <@ b.Projects = Set.ofList [ "P1"; "P2" ] @>
        | None -> failwith "the requested run executed every project and must earn the baseline")

[<Fact(Timeout = 60000)>]
let ``once the requested run has executed, the session holds again`` () =
    withTempDir "on-request-holds" (fun tmpDir ->
        let dbPath = twoProjectDb tmpDir

        let configs =
            [ runner tmpDir "P1" "P1Tests.fooTest"; runner tmpDir "P2" "P2Tests.barTest" ]

        // A red in the requested run is quarantined: a session that launches owed runs
        // re-selects it on the very next build, so that build is owed a run.
        setFailing tmpDir "P2" true
        let host = onRequestSession tmpDir dbPath configs
        build host
        requestOwed host
        test <@ runsOf tmpDir "P2" = 1 @>

        build host
        test <@ runsOf tmpDir "P1" = 1 && runsOf tmpDir "P2" = 1 @>

        // And the next request runs the quarantined red.
        requestOwed host
        test <@ runsOf tmpDir "P2" = 2 @>)

// A daemon `test-rerun` started (FSHW-221): held as above until `check` or `confirm` asks,
// then a daemon like any other.

[<Theory(Timeout = 60000)>]
[<InlineData("owed")>]
[<InlineData("full")>]
let ``a session held until asked runs only the rerun, and its first asked run ends the hold`` (scope: string) =
    withTempDir "held-until-asked" (fun tmpDir ->
        let dbPath = twoProjectDb tmpDir

        let configs =
            [ runner tmpDir "P1" "P1Tests.fooTest"; runner tmpDir "P2" "P2Tests.barTest" ]

        // P2 is red, so each build after the first asked run is owed a run of it.
        setFailing tmpDir "P2" true
        let host = sessionIn TestMode.heldUntilAsked tmpDir dbPath configs
        build host

        settleAfter host (fun () ->
            host.RunCommand("run-tests", [| """{"projects":["P1"]}""" |])
            |> Async.RunSynchronously
            |> ignore)

        // Neither the rerun nor a later build spends the hold or earns the baseline.
        build host
        test <@ runsOf tmpDir "P1" = 1 && runsOf tmpDir "P2" = 0 @>
        test <@ (baselineOf tmpDir).IsNone @>

        let ask () =
            host.RunCommand("set-scope", [| $"""{{"scope":"%s{scope}"}}""" |])
            |> Async.RunSynchronously
            |> ignore

        if scope = "owed" then
            settleAfter host ask
        else
            ask ()
            build host

        test <@ runsOf tmpDir "P1" = 2 && runsOf tmpDir "P2" = 1 @>

        // The hold is over: a build launches the run it owes.
        build host
        test <@ runsOf tmpDir "P2" = 2 @>)

[<Fact(Timeout = 60000)>]
let ``a request with nothing held launches nothing, and the next build's run launches`` () =
    withTempDir "on-request-armed" (fun tmpDir ->
        let dbPath = twoProjectDb tmpDir

        let configs =
            [ runner tmpDir "P1" "P1Tests.fooTest"; runner tmpDir "P2" "P2Tests.barTest" ]

        let host = onRequestSession tmpDir dbPath configs

        // No build yet: there is no tree to run against, so the request only arms.
        host.RunCommand("set-scope", [| """{"scope":"owed"}""" |])
        |> Async.RunSynchronously
        |> ignore

        waitForQuiescent host 10000
        test <@ runsOf tmpDir "P1" = 0 && runsOf tmpDir "P2" = 0 @>

        // The build `check`'s scan provokes is the one the request was for.
        build host
        test <@ runsOf tmpDir "P1" = 1 && runsOf tmpDir "P2" = 1 @>)

[<Fact(Timeout = 60000)>]
let ``a requested run whose impact selection fails reports the failure and launches nothing`` () =
    withTempDir "on-request-flush-fails" (fun tmpDir ->
        let dbPath = twoProjectDb tmpDir
        // Something owed, so the request's flush has a queue to select from.
        PendingVerification.save tmpDir (Set.ofList [ "Lib.foo" ])

        let configs =
            [ runner tmpDir "P1" "P1Tests.fooTest"; runner tmpDir "P2" "P2Tests.barTest" ]

        // The index answers the build's flush, then fails the request's.
        let failing = ref false

        let queries (db: Database) : ImpactQueries =
            let real = ImpactQueries.ofDatabase db

            let guarded (query: string list -> 'a) =
                fun seeds ->
                    if failing.Value then
                        failwith "simulated impact index failure"
                    else
                        query seeds

            { real with
                AffectedTests = guarded real.AffectedTests
                CoveringProjectsBySeed = guarded real.CoveringProjectsBySeed }

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

        host.RegisterHandler(
            createWithQueries
                queries
                (TimeSpan.FromMinutes 5.0)
                None
                (fun () -> Map.empty)
                dbPath
                TestPrune.Domain.WalkPolicy.FollowAll
                tmpDir
                (Some configs)
                None
                None
                None
                None
                []
                None
                (TestMode.startingWith false)
        )

        build host
        test <@ runsOf tmpDir "P1" = 0 && runsOf tmpDir "P2" = 0 @>

        failing.Value <- true
        requestOwed host
        test <@ runsOf tmpDir "P1" = 0 && runsOf tmpDir "P2" = 0 @>

        match host.GetStatus("test-prune") with
        | Some(Failed(error, _, _)) -> test <@ error.Contains "simulated impact index failure" @>
        | other -> failwithf "a failed selection must fail the requested run, got %A" other)

[<Fact(Timeout = 60000)>]
let ``a session that already launches owed runs is left as it is by a request`` () =
    // `check` asks every daemon; one under `tests.runOn: "change"` has nothing to arm.
    withTempDir "on-request-eager" (fun tmpDir ->
        let dbPath = twoProjectDb tmpDir

        let configs =
            [ runner tmpDir "P1" "P1Tests.fooTest"; runner tmpDir "P2" "P2Tests.barTest" ]

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        host.RegisterHandler(create dbPath tmpDir (Some configs) None None None None [])

        build host
        test <@ runsOf tmpDir "P1" = 1 && runsOf tmpDir "P2" = 1 @>

        let reply =
            host.RunCommand("set-scope", [| """{"scope":"owed"}""" |])
            |> Async.RunSynchronously

        waitForQuiescent host 10000
        test <@ reply = Some """{"scope":"owed"}""" @>
        test <@ runsOf tmpDir "P1" = 1 && runsOf tmpDir "P2" = 1 @>)

// ---------------------------------------------------------------------------
// The requested run concludes while the cold scan is still checking files (FSHW-195).
//
// A cold daemon's build launches the run `check` asked for before the scan has checked
// anything, so what the scan finds is owed only after that run launched. These fold the
// same events in the same order against a published project model, so the evidence the
// run earned is the one `check` grades.
// ---------------------------------------------------------------------------

/// A cold daemon with two test projects, of which only P1 has to run: an earlier daemon's
/// whole-project coverage vouches for P2. `Launched` holds the runs claimed and not yet
/// executed.
type private ColdDaemon =
    { Root: string
      Handler: PluginHandler<TestPruneState, TestPruneMsg>
      Ctx: PluginCtx<TestPruneMsg>
      Launched: Collections.Generic.Queue<SharedResourceState -> Async<TestPruneMsg>>
      Statuses: Collections.Generic.List<PluginStatus> }

let private coldDaemon (root: string) (launchesOwedRuns: bool) : ColdDaemon * TestPruneState =
    let dbPath = Path.Combine(root, "tp.db")
    let db = Database.create dbPath
    PendingQueueHelpers.seedCoveredSymbol db "Lib.covered" "src/Lib.fsx" "P1" "P1Tests" "coveredTest"
    seedBaseline root [ "P1"; "P2" ]

    let handler =
        createWithTracesIn
            []
            (TestMode.startingWith launchesOwedRuns)
            None
            RestartBaselines.OwnCheckoutOnly
            None
            Set.empty
            Map.empty
            (fun () -> Map.empty)
            dbPath
            TestPrune.Domain.WalkPolicy.FollowAll
            root
            (Some [ runner root "P1" "P1Tests.coveredTest"; runner root "P2" "P2Tests.barTest" ])
            None
            None
            None
            None
            []

    let inputs = Map.ofList [ "/repo/P1.fsproj", "a"; "/repo/P2.fsproj", "a" ]
    let recordingCtx, statuses, _ = makeTestPruneRecordingCtx ()
    let launched = Collections.Generic.Queue()

    let ctx =
        { recordingCtx with
            RepoRoot = root
            RunExclusiveShared =
                fun _ _ work _ _ ->
                    launched.Enqueue work
                    SharedClaimed
            ProjectGraph =
                { recordingCtx.ProjectGraph with
                    ObserveModel = fun () -> fixtureModel
                    ObserveProjectInputs = fun () -> Some(fixtureModelGeneration, inputs)
                    GetAllProjects = fun () -> inputs |> Map.keys |> List.ofSeq } }

    { Root = root
      Handler = handler
      Ctx = ctx
      Launched = launched
      Statuses = statuses },
    { handler.Init with
        RestoredEvidence = EarnedEvidence.restored (Map.ofList [ "P2", ("/repo/P2.fsproj", "a") ]) }

let private fold (daemon: ColdDaemon) event (state: TestPruneState) =
    daemon.Handler.Update daemon.Ctx state event |> Async.RunSynchronously

/// Execute the one run claimed and not yet executed; its completion is the caller's to fold.
let private execute (daemon: ColdDaemon) =
    test <@ daemon.Launched.Count = 1 @>
    (daemon.Launched.Dequeue()) Ready |> Async.RunSynchronously |> Custom

/// The scan's check of `src/Lib.fsx`, defining `Lib.<name>`.
let private scanFinds (root: string) (name: string) =
    let source = Path.Combine(root, "src", "Lib.fsx")
    let text = $"module Lib\nlet %s{name} = 42\n"
    Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
    File.WriteAllText(source, text)

    let checker = sharedChecker.Value
    let pipeline = CheckPipeline(checker)
    pipeline.RegisterProject(source, getScriptOptions checker source text |> Async.RunSynchronously)

    let checkedFile =
        pipeline.CheckFile(AbsFilePath.create source)
        |> Async.RunSynchronously
        |> Option.defaultWith (fun () -> failwith "CheckFile returned None")
        |> stampFixture

    FileChecked checkedFile, BatchChecked(fakeBatchChecked [ source ])

/// Why the run `check` grades refuses a green; empty when it vouches for one.
let private refusals (state: TestPruneState) =
    let evidence = state.Earned.Value
    test <@ state.EvidenceReceipt |> Option.map _.RunId = Some evidence.RunId @>
    evidence.FailureReasons

/// `check` asks, the build launches P1, the scan checks the file while P1 runs, and the run
/// concludes before the scan seals.
let private concludeBeforeTheSeal (daemon: ColdDaemon) (initial: TestPruneState) found =
    let running =
        initial
        |> fold daemon (Custom OwedRunRequested)
        |> fold daemon (BuildCompleted BuildSucceeded)

    let completion = execute daemon
    let concluded = running |> fold daemon found |> fold daemon completion
    test <@ runsOf daemon.Root "P1" = 1 && runsOf daemon.Root "P2" = 0 @>
    concluded

[<Fact(Timeout = 60000)>]
let ``what the cold scan leaves owed after the requested run concluded runs before the check is answered`` () =
    withTempDir "on-request-late-debt" (fun root ->
        let found, seal = scanFinds root "covered"
        let daemon, initial = coldDaemon root false
        let concluded = concludeBeforeTheSeal daemon initial found
        test <@ not (List.isEmpty (refusals concluded)) @>

        let relaunched = concluded |> fold daemon seal
        let answered = relaunched |> fold daemon (execute daemon)

        test <@ runsOf root "P1" = 2 @>
        test <@ List.isEmpty (refusals answered) @>

        // The request is answered: the session holds again.
        fold daemon (BuildCompleted BuildSucceeded) answered |> ignore
        test <@ daemon.Launched.Count = 0 @>)

[<Theory(Timeout = 60000)>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``a passed run vouches for the check once the seal shows that no test covers what the scan found``
    (launches: bool)
    =
    withTempDir "on-request-uncovered-debt" (fun root ->
        let found, seal = scanFinds root "uncovered"
        let daemon, initial = coldDaemon root launches
        let concluded = concludeBeforeTheSeal daemon initial found
        test <@ not (List.isEmpty (refusals concluded)) @>

        let answered = fold daemon seal concluded

        test <@ daemon.Launched.Count = 0 && runsOf root "P1" = 1 @>
        test <@ List.isEmpty (refusals answered) @>

        match Seq.last daemon.Statuses with
        | Completed _ -> ()
        | other -> failwithf "nothing failed and nothing is owed, got %A" other)

[<Fact(Timeout = 60000)>]
let ``a red run is still refused when the seal owes no test`` () =
    withTempDir "on-request-red" (fun root ->
        let found, seal = scanFinds root "uncovered"
        let daemon, initial = coldDaemon root false
        setFailing root "P1" true
        let answered = concludeBeforeTheSeal daemon initial found |> fold daemon seal

        test
            <@
                refusals answered
                |> List.exists (fun refusal -> refusal.Contains "P1: tests failed")
            @>

        test
            <@
                refusals answered
                |> List.exists (fun refusal -> refusal.Contains "failures 1 [")
            @>

        match Seq.last daemon.Statuses with
        | Failed _ -> ()
        | other -> failwithf "a red run must stay red, got %A" other)

[<Fact(Timeout = 60000)>]
let ``what no run has covered still refuses the green, by name`` () =
    withTempDir "on-request-red-rerun" (fun root ->
        let found, seal = scanFinds root "covered"
        let daemon, initial = coldDaemon root false
        let relaunched = concludeBeforeTheSeal daemon initial found |> fold daemon seal

        // The run for the late debt is claimed, and has not concluded.
        test
            <@
                refusals relaunched
                |> List.exists (fun refusal -> refusal.Contains "Lib.covered")
            @>

        setFailing root "P1" true
        let red = fold daemon (execute daemon) relaunched
        test <@ refusals red |> List.exists (fun refusal -> refusal.Contains "Lib.covered (P1)") @>)

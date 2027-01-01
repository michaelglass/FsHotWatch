/// `tests.traces` through the real plugin: a `run-tests` run launches a traced project's
/// woven apphost (here a script standing in for one, so nothing is built or woven), stores
/// its traces after the run, and stores and logs every refusal. The verdict is the one the
/// run would have had without traces.
module FsHotWatch.Tests.TestPruneTracesPluginTests

open System
open System.IO
open System.Threading
open System.Text.Json
open Xunit
open Swensen.Unquote
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.EvidenceReceipts
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport
open TestPrune.AstAnalyzer
open TestPrune.Trace
open TestPrune.Trace.Model

let private settings record : TraceSettings =
    { Record = record
      DbPath = ".fshw/test-traces.db"
      WeaveTests = WeaveTestSites
      FingerprintInputs = []
      FingerprintEnv = []
      VerifyTimeoutSec = 60
      Select = SelectOff
      ShadowDbPath = None }

let private oneRowManifest: Manifest =
    { Rows =
        [| { Id = 0
             Kind = UserMethod
             Assembly = "L"
             TypeName = "L.M"
             Member = "f"
             Document = None
             FirstLine = 1
             LastLine = 1 } |]
      Documents = Map.empty
      IdCount = 1 }

let private ctrfReport =
    """{"results":{"summary":{"tests":1,"passed":1,"failed":0,"skipped":0,"pending":0,"other":0},"tests":[{"name":"Ns.C.t","status":"passed","duration":1}]}}"""

/// A recorder dump: `Ns.C.t` passed, having executed `ids`.
let private dumpExecuting (ids: string) =
    [ """{"format":"testprune-trace/1","pid":1,"parentScope":null,"runtime":".NET 10.0.0","os":"OSX","arch":"Arm64","ids":1,"cpuMs":5,"counters":{"test":0,"class":0,"collection":0,"assembly":0,"override":0,"staticInit":0,"ambient":0,"overflow":0}}"""
      $"""{{"key":"T:1","test":{{"class":"Ns.C","method":"t","display":"Ns.C.t"}},"parents":[],"links":[],"ids":[%s{ids}],"inputs":[],"children":[]}}"""
      """{"end":true}""" ]

/// A shell script that touches `marker`, runs `prelude`, then writes the CTRF report the
/// run asked for (unless `fail`) and `dumpLines` into `$TESTPRUNE_TRACE_OUT` when that is
/// set.
let private writeRunnerWith (path: string) (marker: string) (fail: bool) (prelude: string) (dumpLines: string list) =
    let dump = dumpLines |> String.concat "\n"

    let body =
        "#!/bin/sh\n"
        + $"touch '%s{marker}'\n"
        + prelude
        + "name=''; dir=''\n"
        + "while [ $# -gt 0 ]; do\n"
        + "  case \"$1\" in\n"
        + "    --report-ctrf-filename) name=\"$2\"; shift ;;\n"
        + "    --results-directory) dir=\"$2\"; shift ;;\n"
        + "  esac\n"
        + "  shift\n"
        + "done\n"
        + (if fail then
               "exit 1\n"
           else
               $"if [ -n \"$dir\" ] && [ -n \"$name\" ]; then printf '%%s' '%s{ctrfReport}' > \"$dir/$name\"; fi\n"
               + $"if [ -n \"$TESTPRUNE_TRACE_OUT\" ]; then printf '%%s\\n' '%s{dump}' > \"$TESTPRUNE_TRACE_OUT/trace-1.ndjson\"; fi\n")

    File.WriteAllText(path, body)
    File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

/// `writeRunnerWith` with no prelude and a dump that executed nothing.
let private writeRunner (path: string) (marker: string) (fail: bool) =
    writeRunnerWith path marker fail "" (dumpExecuting "")

/// A preparation that "weaves" by handing back `apphost` as the woven app.
let private preparedAs
    (root: string)
    (apphost: string)
    (req: TraceSession.PrepareRequest)
    : Result<TraceSession.TraceLaunch, string> =
    let dumpDir = Path.Combine(req.RunDir, "traces", req.TestProject)
    Directory.CreateDirectory dumpDir |> ignore

    Ok
        { TestProject = req.TestProject
          Apphost = apphost
          Env =
            [ "TESTPRUNE_TRACE_OUT", dumpDir
              "TESTPRUNE_TRACE_IDS", "1"
              "TESTPRUNE_TRACE_REPO_ROOT", root
              "DOTNET_ROOT", "/unused" ]
          DumpDir = dumpDir
          InputRoot = root
          HostEnvironment = req.HostEnvironment
          Shadow =
            { ShadowBin.Shadow.Dir = Path.GetDirectoryName apphost
              Apphost = apphost
              ManifestDir = root
              Manifest = oneRowManifest
              WeaveKey = "k"
              WeaveTests = SitesOnly
              Reused = false
              OriginalDepsJsonSha256 = "0"
              Verify =
                { Prepared = 0
                  Invalid = []
                  SkippedGeneric = 0
                  Other = 0 } } }

let private config project command args : TestConfig =
    { Project = project
      Command = command
      Args = args
      Group = "default"
      Environment = []
      FilterTemplate = None
      ClassJoin = " "
      TimeoutSec = Some 60
      ReportVerificationFormat = Ctrf
      Starvation = None
      CheckSkip = None
      NameHungTests = false
      Weight = 1.0
      AlwaysClasses = [] }

/// Run `run-tests` once over `configs` with `traces`, returning the command's JSON and
/// the plugin's activity log.
let private runTests (root: string) (configs: TestConfig list) (traces: TraceWiring option) =
    let host = createModelHost (Unchecked.defaultof<_>) root

    host.RegisterHandler(
        createWithLaunchDeadline
            (TimeSpan.FromMinutes 2.0)
            None
            (fun () -> Map.empty)
            (Path.Combine(root, "tp.db"))
            TestPrune.Domain.WalkPolicy.FollowAll
            root
            (Some configs)
            None
            None
            None
            None
            []
            traces
            FsHotWatch.TestPrune.TestMode.initial
    )

    let result = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
    // The run is over, so its activity is the last run's.
    let activity =
        host.GetActivitySnapshot("test-prune").LastRun
        |> Option.map (fun r -> r.ActivityTail)
        |> Option.defaultValue []

    result.Value, activity

let private statusOf (json: string) (project: string) =
    use doc = JsonDocument.Parse json

    doc.RootElement.GetProperty("projects").EnumerateArray()
    |> Seq.find (fun p -> p.GetProperty("project").GetString() = project)
    |> fun p -> p.GetProperty("status").GetString()

let private runsOf (root: string) project =
    use store = TraceStore.Store.Open(Path.Combine(root, ".fshw", "test-traces.db"))
    store.Runs project

/// Whether the trace store at `root` holds a run of `project`, read without creating or
/// migrating the file (the plugin owns that) and never throwing.
let private storedYet (root: string) (project: string) =
    let path = Path.Combine(root, ".fshw", "test-traces.db")

    File.Exists path
    && (try
            use conn =
                new Microsoft.Data.Sqlite.SqliteConnection($"Data Source=%s{path};Mode=ReadOnly;Pooling=False")

            conn.Open()
            use cmd = conn.CreateCommand()
            cmd.CommandText <- "SELECT COUNT(*) FROM trace_runs WHERE test_project = @p"
            cmd.Parameters.AddWithValue("@p", project) |> ignore
            (cmd.ExecuteScalar() :?> int64) > 0L
        with _ ->
            false)

[<Fact(Timeout = 60000)>]
let ``a traced project runs its woven copy, and its traces are stored and logged`` () =
    withTempDir "tp-traced" (fun root ->
        let woven = Path.Combine(root, "woven.sh")
        let marker = Path.Combine(root, "traced-ran")
        writeRunner woven marker false

        let wiring =
            { Policy = settings RecordEveryRun
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              Decide = fun _ -> TraceRun.decideWith (preparedAs root woven) (fun () -> Some "/dotnet-root")
              PredictFingerprint = fun _ _ _ -> Ok "E" }

        let json, activity =
            runTests root [ config "T" "dotnet" "run --project tests/T --no-build" ] (Some wiring)

        test <@ File.Exists marker @>
        test <@ statusOf json "T" = "passed" @>
        test <@ activity |> List.contains "traces: T 1/1 traced, 1 complete" @>
        let run = runsOf root "T" |> List.exactlyOne
        test <@ (run.Status, run.Kind) = (TraceStore.Recorded, TraceStore.FullRun) @>)

[<Fact(Timeout = 60000)>]
let ``trace preparation is given the run's cancellation token`` () =
    withTempDir "tp-token" (fun root ->
        let runner = Path.Combine(root, "runner.sh")
        writeRunner runner (Path.Combine(root, "ran")) false
        let tokens = ResizeArray<CancellationToken>()

        let wiring =
            { Policy = settings RecordEveryRun
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              PredictFingerprint = fun _ _ _ -> Ok "E"
              Decide =
                fun ct _ _ _ _ ->
                    tokens.Add ct
                    Untraced None }

        runTests root [ config "T" runner "" ] (Some wiring) |> ignore

        test <@ tokens.Count = 1 && tokens.[0].CanBeCanceled @>)

[<Fact(Timeout = 60000)>]
let ``each project is decided with its own weaveTests, and none where it set none`` () =
    withTempDir "tp-weave" (fun root ->
        let runner = Path.Combine(root, "runner.sh")
        writeRunner runner (Path.Combine(root, "ran")) false
        let weaves = ResizeArray<string * TraceWeaveTests option>()

        let wiring =
            { Policy = settings RecordEveryRun
              OptedOut = Set.empty
              WeaveOverrides = Map.ofList [ "A", WeaveTestFull ]
              PredictFingerprint = fun _ _ _ -> Ok "E"
              Decide =
                fun _ _ project _ _ ->
                    lock weaves (fun () -> weaves.Add((project.Project, project.TraceWeave)))
                    Untraced None }

        runTests root [ config "A" runner ""; config "B" runner "" ] (Some wiring)
        |> ignore

        test <@ weaves |> Seq.sort |> List.ofSeq = [ "A", Some WeaveTestFull; "B", None ] @>)

[<Fact(Timeout = 60000)>]
let ``a refused project runs as configured with the same verdict, and the refusal is stored and logged`` () =
    withTempDir "tp-refused" (fun root ->
        let runner = Path.Combine(root, "runner.sh")
        let marker = Path.Combine(root, "plain-ran")
        writeRunner runner marker false

        let wiring =
            { Policy = settings RecordEveryRun
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              Decide = TraceRun.decide
              PredictFingerprint = fun _ _ _ -> Ok "E" }

        let json, activity = runTests root [ config "T" runner "" ] (Some wiring)

        test <@ File.Exists marker @>
        test <@ statusOf json "T" = "passed" @>
        test <@ activity |> List.contains "traces: T not recorded — not-a-dotnet-run-command" @>
        let run = runsOf root "T" |> List.exactlyOne
        test <@ (run.Status, run.Reason) = (TraceStore.Refused, "not-a-dotnet-run-command") @>)

[<Fact(Timeout = 60000)>]
let ``a full run that full-runs does not record says why, and stores it`` () =
    withTempDir "tp-unrecorded" (fun root ->
        let runner = Path.Combine(root, "runner.sh")
        writeRunner runner (Path.Combine(root, "ran")) false

        let wiring =
            { Policy = settings RecordFullRuns
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              Decide = TraceRun.decide
              PredictFingerprint = fun _ _ _ -> Ok "E" }

        // run-tests launches every project in full under `check`'s mode, which full-runs
        // does not record: the reader who configured traces expects this run traced.
        let json, activity = runTests root [ config "T" runner "" ] (Some wiring)

        test <@ statusOf json "T" = "passed" @>

        test
            <@
                activity
                |> List.exists (fun l ->
                    l.StartsWith "traces: T not recorded — not-recorded:" && l.Contains "full-runs")
            @>

        let run = runsOf root "T" |> List.exactlyOne

        test
            <@
                run.Status = TraceStore.Refused
                && run.Reason.Contains "launched under impact selection"
            @>)

[<Fact(Timeout = 60000)>]
let ``a filtered run that full-runs does not record stays silent and stores nothing`` () =
    withTempDir "tp-untraced" (fun root ->
        let runner = Path.Combine(root, "runner.sh")
        writeRunner runner (Path.Combine(root, "ran")) false

        let wiring =
            { Policy = settings RecordFullRuns
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              Decide = TraceRun.decide
              PredictFingerprint = fun _ _ _ -> Ok "E" }

        let host = createModelHost (Unchecked.defaultof<_>) root

        host.RegisterHandler(
            createWithLaunchDeadline
                (TimeSpan.FromMinutes 2.0)
                None
                (fun () -> Map.empty)
                (Path.Combine(root, "tp.db"))
                TestPrune.Domain.WalkPolicy.FollowAll
                root
                (Some [ config "T" runner "" ])
                None
                None
                None
                None
                []
                (Some wiring)
                FsHotWatch.TestPrune.TestMode.initial
        )

        // A raw filter: the run is a selection, which full-runs skips by definition.
        host.RunCommand("run-tests", [| """{"filter": "Ns.C"}""" |])
        |> Async.RunSynchronously
        |> ignore

        let activity =
            host.GetActivitySnapshot("test-prune").LastRun
            |> Option.map (fun r -> r.ActivityTail)
            |> Option.defaultValue []

        test <@ activity |> List.exists (fun l -> l.StartsWith "traces:") |> not @>
        test <@ not (File.Exists(Path.Combine(root, ".fshw", "test-traces.db"))) @>)

[<Fact(Timeout = 60000)>]
let ``a traced launch that verified nothing re-runs untraced, and the refusal says so`` () =
    withTempDir "tp-fallback" (fun root ->
        let woven = Path.Combine(root, "woven.sh")
        let tracedMarker = Path.Combine(root, "traced-ran")
        writeRunner woven tracedMarker true
        let runner = Path.Combine(root, "runner.sh")
        let plainMarker = Path.Combine(root, "plain-ran")
        writeRunner runner plainMarker false

        // The configured command is the untraced one; the stand-in decision traces it
        // with the failing "woven" script.
        let decide _ rt (project: TraceProject) runDir extraArgs =
            match TraceRun.decideWith (preparedAs root woven) (fun () -> Some "/r") rt project runDir extraArgs with
            | Untraced(Some "not-a-dotnet-run-command") ->
                match
                    preparedAs
                        root
                        woven
                        { RepoRoot = root
                          ProjectDir = root
                          AssemblyName = "T"
                          TestProject = project.Project
                          WeaveTests = SitesOnly
                          RunDir = runDir
                          VerifyTimeout = TimeSpan.FromSeconds 1.0
                          HostEnvironment = Map.empty }
                with
                | Ok session ->
                    Traced(
                        { Command = woven
                          Args = TracedLaunch.appArgs "dotnet" "run" extraArgs |> Result.defaultValue []
                          Environment = session.Env },
                        session
                    )
                | Error e -> Untraced(Some e)
            | other -> other

        let wiring =
            { Policy = settings RecordEveryRun
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              Decide = decide
              PredictFingerprint = fun _ _ _ -> Ok "E" }

        let json, activity = runTests root [ config "T" runner "" ] (Some wiring)

        test <@ File.Exists tracedMarker && File.Exists plainMarker @>
        test <@ statusOf json "T" = "passed" @>

        let reason =
            "the traced launch failed without writing a test report; the project re-ran untraced"

        test <@ activity |> List.contains $"traces: T not recorded — %s{reason}" @>
        let run = runsOf root "T" |> List.exactlyOne
        test <@ (run.Status, run.Reason) = (TraceStore.Refused, reason) @>)

/// A real FCS check of `source`, saved as `fileName` under `root`.
let private checkForReal (root: string) (fileName: string) (source: string) =
    async {
        let checker = sharedChecker.Value
        let pipeline = FsHotWatch.CheckPipeline.CheckPipeline(checker)
        let filePath = Path.Combine(root, fileName)
        File.WriteAllText(filePath, source)
        let! projOptions = getScriptOptions checker filePath source
        pipeline.RegisterProject(filePath, projOptions)
        return! pipeline.CheckFile(FsHotWatch.Events.AbsFilePath.create filePath)
    }
    |> Async.RunSynchronously
    |> Option.defaultWith (fun () -> failwith $"no check result for %s{fileName}")
    |> stampFixture

[<Fact(Timeout = 120000)>]
let ``a traced run joins against the analysis admitted while it ran, however far the mailbox is behind`` () =
    withTempDir "tp-fold-order" (fun root ->
        let blocker = checkForReal root "K.fsx" "module K\nlet k = 1\n"

        let indexing =
            checkForReal root "L.fsx" "module L\ntype M() =\n    member _.f() = 1\n"

        let woven = Path.Combine(root, "woven.sh")
        let started = Path.Combine(root, "started")
        let go = Path.Combine(root, "go")
        let finished = Path.Combine(root, "finished")

        // The traced test executes `L.M::f` (probe id 0), and only finishes once `go` exists.
        writeRunnerWith
            woven
            started
            false
            $"while [ ! -f '%s{go}' ]; do sleep 0.05; done\ntrap \"touch '%s{finished}'\" EXIT\n"
            (dumpExecuting "0")

        // Holds this plugin's mailbox: the first refresh after `armed` blocks its fold until
        // `release`, so the events admitted behind it stay unfolded.
        use armed = new ManualResetEventSlim(false)
        use entered = new ManualResetEventSlim(false)
        use release = new ManualResetEventSlim(false)

        let holdingExtension =
            { new TestPrune.Extensions.ITestPruneExtension with
                member _.Name = "holds-the-mailbox"

                member _.AnalyzeEdges _ _ =
                    if armed.IsSet && not entered.IsSet then
                        entered.Set()
                        release.Wait(TimeSpan.FromSeconds 60.0) |> ignore

                    [] }

        let wiring =
            { Policy = settings RecordEveryRun
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              Decide = fun _ -> TraceRun.decideWith (preparedAs root woven) (fun () -> Some "/dotnet-root")
              PredictFingerprint = fun _ _ _ -> Ok "E" }

        let host = createModelHost (Unchecked.defaultof<_>) root

        host.RegisterHandler(
            createWithLaunchDeadline
                (TimeSpan.FromMinutes 2.0)
                None
                (fun () -> Map.empty)
                (Path.Combine(root, "tp.db"))
                TestPrune.Domain.WalkPolicy.FollowAll
                root
                (Some [ config "T" "dotnet" "run --project tests/T --no-build" ])
                (Some(fun _ -> [ holdingExtension ]))
                None
                None
                None
                []
                (Some wiring)
                FsHotWatch.TestPrune.TestMode.initial
        )

        try
            let run = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask
            test <@ waitUntilTrue (fun () -> File.Exists started) 30000 @>

            // While the run is in flight: one analysis whose fold holds the mailbox, then the
            // analysis that indexes `L.M`, admitted behind it.
            armed.Set()
            host.EmitFileChecked blocker
            host.EmitBatchChecked(fakeBatchChecked [ Path.Combine(root, "K.fsx") ])
            test <@ entered.Wait(HangWait) @>
            host.EmitFileChecked indexing
            host.EmitBatchChecked(fakeBatchChecked [ Path.Combine(root, "L.fsx") ])

            // The test finishes and ingestion posts its probe behind `L`'s analysis, which
            // is still unfolded when the mailbox is let go.
            File.WriteAllText(go, "")
            test <@ waitUntilTrue (fun () -> File.Exists finished) 30000 @>

            // Ingestion logs its wait once the probe is posted: only then is the mailbox
            // let go, so `L` cannot fold before the probe exists.
            test
                <@
                    waitUntilTrue
                        (fun () ->
                            host.GetActivitySnapshot("test-prune").ActivityTail
                            |> List.exists (fun l -> l.Contains TraceRun.indexWaitLine))
                        30000
                @>

            release.Set()
            test <@ run.Wait(TimeSpan.FromSeconds 60.0) @>

            let first = runsOf root "T" |> List.minBy (fun r -> r.RecordedAt)
            use stats = JsonDocument.Parse first.StatsJson

            let stat (name: string) =
                stats.RootElement.GetProperty(name).GetInt32()

            test <@ first.Status = TraceStore.Recorded @>
            test <@ (stat "unmappedIds", stat "complete") = (0, 1) @>
        finally
            release.Set())

[<Fact(Timeout = 60000)>]
let ``a traced project's traces are stored as soon as it finishes, while the rest of the run still runs`` () =
    // AUTOMATION-1484: ingestion waited for the whole run, so a confirm's tail after its
    // last test was every traced project's ingestion, one after another. A project that
    // finished early is stored while the slower ones run.
    withTempDir "tp-eager" (fun root ->
        let fast = Path.Combine(root, "fast.sh")
        let slow = Path.Combine(root, "slow.sh")
        let go = Path.Combine(root, "fast-stored")
        let slowDone = Path.Combine(root, "slow-done")
        writeRunner fast (Path.Combine(root, "fast-ran")) false

        // The slow project holds until the fast one's traces are in the store (or 20 s pass),
        // then says it is done.
        let prelude =
            $"i=0; while [ ! -f '%s{go}' ] && [ $i -lt 200 ]; do sleep 0.1; i=$((i+1)); done\ntouch '%s{slowDone}'\n"

        writeRunnerWith slow (Path.Combine(root, "slow-ran")) false prelude (dumpExecuting "")

        let wiring =
            { Policy = settings RecordEveryRun
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              PredictFingerprint = fun _ _ _ -> Ok "E"
              Decide =
                fun ct rt project runDir extra ->
                    let woven = if project.Project = "Fast" then fast else slow
                    TraceRun.decideWith (preparedAs root woven) (fun () -> Some "/dotnet-root") rt project runDir extra }

        let storedWhileSlowRan =
            Tasks.Task.Run(fun () ->
                if waitUntilTrue (fun () -> storedYet root "Fast") 40000 then
                    let slowStillRunning = not (File.Exists slowDone)
                    File.WriteAllText(go, "")
                    Some slowStillRunning
                else
                    None)

        let json, _ =
            runTests
                root
                [ { config "Fast" "dotnet" "run --project tests/Fast --no-build" with
                      Group = "fast" }
                  { config "Slow" "dotnet" "run --project tests/Slow --no-build" with
                      Group = "slow" } ]
                (Some wiring)

        test <@ statusOf json "Fast" = "passed" && statusOf json "Slow" = "passed" @>
        test <@ storedWhileSlowRan.Result = Some true @>
        test <@ (runsOf root "Fast" |> List.exactlyOne).Status = TraceStore.Recorded @>
        test <@ (runsOf root "Slow" |> List.exactlyOne).Status = TraceStore.Recorded @>)

/// The exit code `fshw test-rerun` ends with for the reply `json`.
let private rerunExitCode (json: string) =
    FsHotWatch.Cli.IpcOutput.renderCommandReply
        FsHotWatch.Cli.ProgressRenderer.Compact
        (fun _ -> [])
        false
        (FsHotWatch.Ipc.CommandReply.Output(
            "run-tests",
            FsHotWatch.Plugin.ReplySchema.Typed TestPruneReplies.RunSchema,
            json
        ))

[<Theory(Timeout = 60000)>]
[<InlineData(true, "passed", 0)>]
[<InlineData(false, "failed", 1)>]
let ``a rerun whose symbol index never folds still answers with its host's result``
    (green: bool, status: string, exitCode: int)
    =
    // FSHW-155: the run waited for the index longer than its client did, so a finished run was
    // answered as "nothing ran to completion", exit 6.
    withTempDir "tp-fold-never" (fun root ->
        let checkedFile = checkForReal root "K.fsx" "module K\nlet k = 1\n"
        let woven = Path.Combine(root, "woven.sh")
        // The project's own build output: a host that fails without one counts as not built.
        let output = Path.Combine(root, "tests", "T", "bin", "Debug", "net10.0")
        Directory.CreateDirectory output |> ignore
        File.WriteAllText(Path.Combine(output, "T"), "")

        // A red host writes its report like a green one, with its test failed, and exits non-zero.
        let prelude = if green then "" else "trap 'exit 2' EXIT\n"
        writeRunnerWith woven (Path.Combine(root, "ran")) false prelude (dumpExecuting "")

        if not green then
            let script = File.ReadAllText woven

            let red =
                ctrfReport
                    .Replace("\"passed\":1,\"failed\":0", "\"passed\":0,\"failed\":1")
                    .Replace("\"status\":\"passed\"", "\"status\":\"failed\"")

            File.WriteAllText(woven, script.Replace(ctrfReport, red))

        let wiring =
            { Policy = settings RecordEveryRun
              OptedOut = Set.empty
              WeaveOverrides = Map.empty
              Decide = fun _ -> TraceRun.decideWith (preparedAs root woven) (fun () -> Some "/dotnet-root")
              PredictFingerprint = fun _ _ _ -> Ok "E" }

        let host = createModelHost (Unchecked.defaultof<_>) root

        host.RegisterHandler(
            createWithLaunchDeadline
                (TimeSpan.FromMinutes 2.0)
                None
                (fun () -> Map.empty)
                (Path.Combine(root, "tp.db"))
                TestPrune.Domain.WalkPolicy.FollowAll
                root
                (Some [ config "T" "dotnet" "run --project tests/T --no-build" ])
                None
                None
                None
                None
                []
                (Some wiring)
                FsHotWatch.TestPrune.TestMode.initial
        )

        // A boot scan that has checked a file and never seals: its cohort is never flushed,
        // so the index never answers a run's probe.
        host.EmitFileChecked checkedFile

        let json =
            host.RunCommand("run-tests", [| """{"waitSec":12}""" |])
            |> Async.RunSynchronously
            |> Option.get

        test <@ rerunExitCode json = exitCode @>
        test <@ statusOf json "T" = status @>
        use reply = JsonDocument.Parse json

        let counts =
            (reply.RootElement.GetProperty("projects").EnumerateArray() |> Seq.exactlyOne).GetProperty("counts")

        let failed = if green then 0 else 1

        let totals =
            counts.GetProperty("total").GetInt32(), counts.GetProperty("failed").GetInt32()

        test <@ totals = (1, failed) @>

        let activity =
            host.GetActivitySnapshot("test-prune").LastRun
            |> Option.map _.ActivityTail
            |> Option.defaultValue []

        // Told that the run is over, the ingestion has 2 s (`TraceWait.untilLeft`) to store its refusal.
        // A box too busy for that gets the run's own line instead, and the refusal is stored later. Both
        // are true, so which one comes is not the test's claim (FSHW-218).
        let refusalStored = $"traces: T not recorded — %s{TraceRun.RunOverReason}"

        let refusalLeft =
            $"traces: the run did not wait for T; traces that were not being written yet are not recorded — %s{TraceRun.RunOverReason}"

        test <@ activity |> List.exists (fun line -> line = refusalStored || line = refusalLeft) @>

        waitUntilOr "the refusal of T's traces to be stored" (fun () -> storedYet root "T") HangWaitMs
        let run = runsOf root "T" |> List.exactlyOne
        test <@ (run.Status, run.Reason) = (TraceStore.FailedToRecord, TraceRun.RunOverReason) @>)

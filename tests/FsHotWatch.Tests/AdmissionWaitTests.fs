/// A build that only waits in heavy-run's queue is not wedged, however long it waits, and its
/// status says that it waits and since when. Once admitted, its silence counts again (FSHW-218).
module FsHotWatch.Tests.AdmissionWaitTests

open System
open System.IO
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Daemon
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.ProjectGraph
open FsHotWatch.Build
open FsHotWatch.Cli
open FsHotWatch.Cli.ProgressRenderer
open FsHotWatch.Cli.RunOnceOutput
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.FakeClock

let private bound = PluginWedge.ambientBound ()

/// A build that queues as heavy-run does until `admit` exists, then runs in silence until
/// `finish` exists.
let private queuedBuild =
    "echo 'heavy-run: worker: dotnet build queued behind gate: check (running 18m), position 2' >&2\n\
     while [ ! -e admit ]; do sleep 0.05; done\n\
     echo 'heavy-run: worker: dotnet build admitted after 90s (priority 6)' >&2\n\
     while [ ! -e finish ]; do sleep 0.05; done\n"

let private phaseOf (host: PluginHost.PluginHost) (plugin: string) : PluginHost.RunPhase option =
    match host.GetStatus plugin with
    | Some(Running since) -> host.RunningClockOf(plugin, since) |> Option.map _.Phase
    | _ -> None

let private isQueued (phase: PluginHost.RunPhase option) =
    match phase with
    | Some(PluginHost.RunPhase.AwaitingAdmission _) -> true
    | _ -> false

/// The plugins the daemon's monitor would stop the daemon over now.
let private wedgedNow (host: PluginHost.PluginHost) : string list =
    PluginWedge.decideTick
        bound
        bound
        (TimeSpan.FromMinutes 5.0)
        { Now = host.AwakeNow()
          RunningPlugins = PluginWedge.monitoredRunning host ()
          QueuedResults = []
          AnyBusy = true
          LastActivityAt = host.AwakeNow() }
        Map.empty
    |> fst
    |> List.choose (function
        | PluginWedge.TickAction.DeclareWedged(plugin, _, _) -> Some plugin
        | _ -> None)
    |> List.sort

/// Whether the daemon's monitor would stop the daemon over a wedge now.
let private monitorStops (host: PluginHost.PluginHost) : bool = not (wedgedNow host).IsEmpty

/// `plugin` in the status reply the daemon sends, as the CLI parses it.
let private statusOfPlugin (plugin: string) (host: PluginHost.PluginHost) : ParsedPluginStatus =
    (parseStatuses (Ipc.DaemonRpcTarget(IpcTests.defaultRpcConfig host).GetPluginStatus plugin)).[plugin]

let private statusOf = statusOfPlugin "build"

let private renderedPlugin (plugin: string) (mode: RenderMode) (parsed: ParsedPluginStatus) : string =
    renderPlugin mode true DateTime.UtcNow plugin parsed |> String.concat "\n"

let private rendered = renderedPlugin "build"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build held in heavy-run's queue past the bound is waiting, and the same build silent past it once admitted is wedged``
    ()
    =
    withTempDir "queued-build" (fun dir ->
        let clock = ManualClock()

        let host =
            PluginHost.PluginHost(Unchecked.defaultof<_>, dir, awakeNow = HostClock.awakeUtcOn clock.Clock)

        File.WriteAllText(Path.Combine(dir, "build.sh"), queuedBuild)
        host.RegisterHandler(BuildPlugin.create "sh" "build.sh" [] (ProjectGraph()) [] None [] (Some 600))
        host.EmitFileChanged(SourceChanged [ Path.Combine(dir, "Lib.fs") ])

        try
            waitUntilOr "the build to queue" (fun () -> isQueued (phaseOf host "build")) HangWaitMs
            clock.Advance(bound * 3.0)

            test <@ not (monitorStops host) @>
            // A check that waits for this build is not told that nothing progresses either.
            test <@ host.LastProgressAt() = host.AwakeNow() @>

            let waiting = statusOf host
            test <@ Verdict.pluginOutcomeOf true DateTime.UtcNow waiting = Some Verdict.PluginOutcome.Running @>

            let sentence =
                match waiting.Status with
                | StatusView.Running(_, Some { Phase = PluginHost.RunPhase.AwaitingAdmission wait }) ->
                    test <@ wait.WaitedFor = bound * 3.0 @>
                    let since = wait.Since.ToLocalTime().ToString "HH:mm:ss"
                    $"waiting for admission since %s{since} "
                | other -> failwith $"expected a wait for admission, got %A{other}"

            for mode in [ Compact; Verbose; Agent ] do
                test <@ (mode, (rendered mode waiting).Contains sentence) = (mode, true) @>

            let progress =
                SettleHeartbeat.progressLine DateTime.UtcNow TimeSpan.Zero (Map.ofList [ "build", waiting ])

            test <@ progress.Contains sentence @>

            File.WriteAllText(Path.Combine(dir, "admit"), "")

            waitUntilOr
                "the build's admission"
                (fun () -> phaseOf host "build" = Some(PluginHost.RunPhase.Working TimeSpan.Zero))
                HangWaitMs

            // The bound counts from the admission.
            clock.Advance(bound - TimeSpan.FromMilliseconds 1.0)
            test <@ not (monitorStops host) @>
            clock.Advance(TimeSpan.FromMilliseconds 1.0)
            test <@ monitorStops host @>

            test <@ Verdict.pluginOutcomeOf true DateTime.UtcNow (statusOf host) = Some Verdict.PluginOutcome.Wedged @>
        finally
            File.WriteAllText(Path.Combine(dir, "admit"), "")
            File.WriteAllText(Path.Combine(dir, "finish"), "")
            waitForTerminalStatus host "build" HangWaitMs)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon keeps running while a plugin waits for admission past the bound, and stops itself once it is silent after``
    ()
    =
    withTempDir "queued-daemon" (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "src")) |> ignore
        use admit = new ManualResetEventSlim(false)
        use release = new ManualResetEventSlim(false)
        let wedgeBound = TimeSpan.FromSeconds 1.0

        let daemon =
            Daemon.createWith
                Unchecked.defaultof<_>
                dir
                { oneShotDaemonOptions with
                    WedgeMonitor =
                        { Bound = wedgeBound
                          Every = TimeSpan.FromMilliseconds 50.0 } }

        daemon.RegisterHandler
            { Name = PluginName.create "build"
              Init = ()
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | BuildCompleted _ ->
                            let wait = ctx.AwaitAdmission()
                            ctx.ReportStatus(Running(since = DateTime.UtcNow))
                            do! Async.AwaitWaitHandle admit.WaitHandle |> Async.Ignore
                            wait.Dispose()
                            do! Async.AwaitWaitHandle release.WaitHandle |> Async.Ignore
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        use cts = new CancellationTokenSource()
        let run = Async.StartAsTask(daemon.RunWithIpc($"fshw-{Guid.NewGuid():N}", cts))

        let ended () =
            try
                run.Wait(HangWait)
            with :? AggregateException ->
                run.IsCompleted

        try
            test <@ daemon.Ready.Wait(HangWait) @>
            daemon.Host.EmitBuildCompleted(BuildSucceeded)

            waitUntilOr
                "a wait of three bounds"
                (fun () ->
                    match phaseOf daemon.Host "build" with
                    | Some(PluginHost.RunPhase.AwaitingAdmission wait) -> wait.WaitedFor >= wedgeBound * 3.0
                    | _ -> false)
                HangWaitMs

            test <@ not run.IsCompleted && not cts.IsCancellationRequested @>
            admit.Set()
            test <@ ended () @>
        finally
            admit.Set()
            release.Set()

        match Interruption.tryRead dir with
        | Some { Cause = Interruption.Stopped(DaemonStop.Wedged recovery) } ->
            test <@ recovery.Contains "wedged on 'build'" @>
        | other -> failwith $"the silence after the admission must stop the daemon, got %A{other}")

/// The run a client asks for with `run-tests`, of one project whose host passes at once.
let private testPrune (dir: string) =
    TestPrune.TestPrunePlugin.create
        (Path.Combine(dir, "test-prune.db"))
        dir
        (Some
            [ { TestPrune.PluginTypes.TestConfig.Project = "QuickTests"
                Command = "true"
                Args = ""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = TestPrune.PluginTypes.AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ])
        None
        None
        None
        None
        []

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a test run behind a build in heavy-run's queue waits with it, and is wedged when silent past the bound after the admission``
    ()
    =
    withTempDir "queued-build-tests" (fun dir ->
        let clock = ManualClock()

        let host =
            PluginHost.PluginHost(sharedChecker.Value, dir, awakeNow = HostClock.awakeUtcOn clock.Clock)

        File.WriteAllText(Path.Combine(dir, "build.sh"), queuedBuild)
        host.RegisterHandler(BuildPlugin.create "sh" "build.sh" [] (ProjectGraph()) [] None [] (Some 600))
        host.RegisterHandler(testPrune dir)
        host.EmitFileChanged(SourceChanged [ Path.Combine(dir, "Lib.fs") ])

        try
            waitUntilOr "the build to queue" (fun () -> isQueued (phaseOf host "build")) HangWaitMs
            let asked = Async.StartAsTask(host.RunCommand("run-tests", [| "{}" |]))

            waitUntilOr "the test run to be claimed" (fun () -> (phaseOf host "test-prune").IsSome) HangWaitMs
            clock.Advance(bound * 3.0)

            test <@ (wedgedNow host).IsEmpty @>

            let waiting = statusOfPlugin "test-prune" host
            test <@ Verdict.pluginOutcomeOf true DateTime.UtcNow waiting = Some Verdict.PluginOutcome.Running @>
            let sentence = "waiting for build, which is waiting for admission since "

            for mode in [ Compact; Verbose; Agent ] do
                test <@ (mode, (renderedPlugin "test-prune" mode waiting).Contains sentence) = (mode, true) @>

            File.WriteAllText(Path.Combine(dir, "admit"), "")
            waitUntilOr "the build's admission" (fun () -> not (isQueued (phaseOf host "build"))) HangWaitMs

            // The bound counts from the admission, for the build and for the run behind it.
            clock.Advance(bound - TimeSpan.FromMilliseconds 1.0)
            test <@ (wedgedNow host).IsEmpty @>
            clock.Advance(TimeSpan.FromMilliseconds 1.0)
            test <@ wedgedNow host = [ "build"; "test-prune" ] @>

            File.WriteAllText(Path.Combine(dir, "finish"), "")
            test <@ asked.Wait HangWait @>
        finally
            File.WriteAllText(Path.Combine(dir, "admit"), "")
            File.WriteAllText(Path.Combine(dir, "finish"), "")
            waitForTerminalStatus host "build" HangWaitMs)

/// A plugin that, on a finished build, runs `work` under `key` and the shared build outputs.
let private outputsUser
    (name: string)
    (key: string)
    (work: PluginCtx<unit> -> Async<unit>)
    : PluginHandler<unit, unit> =
    { Name = PluginName.create name
      Init = ()
      Update =
        fun ctx state event ->
            async {
                match event with
                | BuildCompleted _ ->
                    ctx.RunExclusiveShared key "build-artifacts" (fun _ -> work ctx) (fun () -> Ready) ignore
                    |> ignore
                | Custom() -> ctx.ReportStatus(PluginStatus.completedNow "done" TimeSpan.Zero)
                | _ -> ()

                return state
            }
      Commands = []
      Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
      CacheKey = None
      PrepareCommit = None
      Teardown = None }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon keeps running while a test run waits for a build held past the bound, and stops itself once the run is silent after``
    ()
    =
    withTempDir "queued-daemon-tests" (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "src")) |> ignore
        use admit = new ManualResetEventSlim(false)
        use release = new ManualResetEventSlim(false)
        let wedgeBound = TimeSpan.FromSeconds 1.0

        let daemon =
            Daemon.createWith
                Unchecked.defaultof<_>
                dir
                { oneShotDaemonOptions with
                    WedgeMonitor =
                        { Bound = wedgeBound
                          Every = TimeSpan.FromMilliseconds 50.0 } }

        // Registered first, so it is sent the event first; the test run starts only once the
        // build holds the outputs.
        use buildHolds = new ManualResetEventSlim(false)

        daemon.RegisterHandler(
            outputsUser "build" "build" (fun ctx ->
                async {
                    use _ = ctx.AwaitAdmission()
                    buildHolds.Set()
                    do! Async.AwaitWaitHandle admit.WaitHandle |> Async.Ignore
                })
        )

        let testRun =
            outputsUser "test-prune" "tests" (fun _ -> Async.AwaitWaitHandle release.WaitHandle |> Async.Ignore)

        daemon.RegisterHandler
            { testRun with
                Update =
                    fun ctx state event ->
                        async {
                            do! Async.AwaitWaitHandle buildHolds.WaitHandle |> Async.Ignore
                            return! testRun.Update ctx state event
                        } }

        use cts = new CancellationTokenSource()
        let run = Async.StartAsTask(daemon.RunWithIpc($"fshw-{Guid.NewGuid():N}", cts))

        let ended () =
            try
                run.Wait(HangWait)
            with :? AggregateException ->
                run.IsCompleted

        try
            test <@ daemon.Ready.Wait(HangWait) @>
            daemon.Host.EmitBuildCompleted(BuildSucceeded)

            waitUntilOr
                "a wait of three bounds, or the daemon's end"
                (fun () ->
                    run.IsCompleted
                    || match
                        daemon.Host.RunningStamps()
                        |> List.tryFind (fun stamp -> stamp.Plugin = "test-prune")
                       with
                       | Some stamp -> daemon.Host.AwakeNow() - stamp.StartedAt >= wedgeBound * 3.0
                       | None -> false)
                HangWaitMs

            test <@ not run.IsCompleted && not cts.IsCancellationRequested @>
            admit.Set()
            test <@ ended () @>
        finally
            admit.Set()
            release.Set()

        match Interruption.tryRead dir with
        | Some { Cause = Interruption.Stopped(DaemonStop.Wedged recovery) } ->
            test <@ recovery.Contains "wedged on 'test-prune'" @>
        | other -> failwith $"the test run's silence after the admission must stop the daemon, got %A{other}")

[<Theory>]
[<InlineData("""{"since":"soon","awakeElapsedMs":1}""")>]
[<InlineData("""{"since":"2026-01-01T00:00:00Z"}""")>]
[<InlineData("""{"since":"2026-01-01T00:00:00Z","awakeElapsedMs":1,"behind":7}""")>]
[<InlineData("true")>]
let ``a wait for admission that cannot be read makes the status unreadable`` (wait: string) =
    let reply =
        $"""{{"build":{{"status":{{"tag":"running","since":"2026-01-01T00:00:00Z","awakeElapsedMs":5,"quietElapsedMs":0,"awaitingAdmission":%s{wait}}},"subtasks":[],"activityTail":[],"lastRun":null,"diagnostics":{{"errors":0,"warnings":0}}}}}}"""

    match (parseStatuses reply).["build"].Status with
    | StatusView.Unreadable reason -> test <@ reason.Contains "awaitingAdmission" @>
    | other -> failwith $"expected Unreadable, got %A{other}"

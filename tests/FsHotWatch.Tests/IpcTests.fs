module FsHotWatch.Tests.IpcTests

open System
open System.IO.Pipes
open System.Text
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch.ErrorLedger
open FsHotWatch.Ipc
open FsHotWatch.Cli
open FsHotWatch.Cli.RunOnceOutput
open FsHotWatch.PluginHost
open FsHotWatch.PluginFramework
open FsHotWatch.Events
open FsHotWatch.Daemon
open FsHotWatch.Tests.TestHelpers

let private waitForServer (pipeName: string) =
    waitUntil
        (fun () ->
            try
                IpcClient.getStatus pipeName |> Async.RunSynchronously |> ignore
                true
            with _ ->
                false)
        5000

let defaultRpcConfig (host: PluginHost) : DaemonRpcConfig =
    { Host = host
      RequestShutdown = ignore
      RequestStop = ignore
      StopForMemory = ignore
      LiveRunClaims = fun () -> []
      Stopping = fun () -> None
      RequestScan = ignore
      InvocationReleased = fun _ -> System.Threading.CancellationToken.None
      GetScanStatus = fun () -> FsHotWatch.ScanProgress.Progress.Idle
      GetScanGeneration = fun () -> 0L
      TriggerBuild = fun () -> async { return () }
      FormatAll = fun () -> async { return Ok "formatted 0 files" }
      WaitForScanGeneration = fun _ -> Task.FromResult(())
      WaitForAllTerminal = fun _ -> Task.FromResult(())
      WaitForRest = fun _ -> Task.FromResult(())
      WorkQuietFor = fun () -> TimeSpan.Zero
      RerunPlugin = fun _ -> async { return Result.Ok() }
      InvalidateCache = fun () -> Task.FromResult(())
      GetUncheckedCount = fun () -> 0
      GetProjectModel = fun () -> FsHotWatch.ProjectModel.Observation.Unobserved
      GetPublications = fun () -> FsHotWatch.ProjectModel.Publications.none
      GetSnapshot = fun () -> FsHotWatch.SnapshotEpoch.Ledger([ "/" ]).Status
      GetVcs = fun () -> FsHotWatch.VcsQuiet.Notice.Checking
      Context = None }

/// A CLI that sees the pipe listening decides a daemon is there. So once the server's
/// own task has returned, nothing may still accept a connection on its name: the probe
/// must follow the server from listening, through shutdown, to gone. Repeated, because
/// a pipe still being torn down after the server returned is only visible in a narrow
/// window (before the fix, most iterations saw it).
[<Fact(Timeout = 60000)>]
let ``daemon probe follows a listening server through shutdown`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    try
        let leaked =
            [ 1..10 ]
            |> List.filter (fun _ ->
                let pipeName = $"fp-{Guid.NewGuid():N}"
                use cts = new CancellationTokenSource()
                test <@ not (IpcClient.isRunning pipeName) @>

                let server =
                    Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

                try
                    // A served RPC witnesses readiness before the lightweight probe is trusted.
                    waitForServer pipeName
                    test <@ IpcClient.isRunning pipeName @>
                    cts.Cancel()
                    test <@ server.Wait(HangWaitMs) @>
                    IpcClient.isRunning pipeName
                finally
                    cts.Cancel())

        test <@ List.isEmpty leaked @>
    finally
        host.Teardown()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``server shutdown closes a connection that never finishes`` () =
    let pipeName = $"fp-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use cts = new CancellationTokenSource()

    let server =
        Async.StartImmediateAsTask(
            IpcServer.startWithin (TimeSpan.FromMilliseconds 100.0) pipeName (defaultRpcConfig host) cts
        )

    try
        test <@ IpcServer.acceptsConnection pipeName @>
        // Connected, and silent: its RPC never completes on its own.
        use idle =
            new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous)

        idle.Connect(5000)
        cts.Cancel()
        test <@ server.Wait(HangWaitMs) @>
        test <@ not (IpcClient.isRunning pipeName) @>
        // The server end was closed under the client. macOS reports that as end of
        // stream; Linux reports ECONNRESET for a connection the server never read from.
        // Both mean closed. Only a read still pending at the deadline, or one that
        // returns data, means the server left the connection open.
        let read = idle.ReadAsync(Array.zeroCreate<byte> 1, 0, 1)

        let closed =
            try
                read.Wait(HangWaitMs) && read.Result = 0
            with :? AggregateException as e when (e.InnerException :? System.IO.IOException) ->
                true

        test <@ closed @>
    finally
        cts.Cancel()
        host.Teardown()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a single connection attempt tells a listening pipe from an absent one`` () =
    let pipeName = $"fp-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use cts = new CancellationTokenSource()
    test <@ not (IpcServer.acceptsConnection pipeName) @>

    let server =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    try
        test <@ IpcServer.acceptsConnection pipeName @>
    finally
        cts.Cancel()
        server.Wait(TimeSpan.FromSeconds 5.0) |> ignore
        host.Teardown()

[<Fact>]
let ``waiting for a refused connection polls until refusal and gives up at its bound`` () =
    let mutable answers = [ true; true; false ]

    let accepts () =
        let answer = List.head answers
        answers <- List.tail answers
        answer

    test
        <@
            IpcServer.waitUntilRefused accepts (TimeSpan.FromSeconds 5.0)
            |> Async.RunSynchronously
        @>

    test <@ List.isEmpty answers @>

    test
        <@
            not (
                IpcServer.waitUntilRefused (fun () -> true) (TimeSpan.FromMilliseconds 20.0)
                |> Async.RunSynchronously
            )
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a stopping server gives up waiting on a name another live server still serves`` () =
    let pipeName = $"fp-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use stopping = new CancellationTokenSource()
    use staying = new CancellationTokenSource()

    // `ScanStatus` answers straight out of the config it was served from, so each
    // server can name itself and a served call says WHICH of the two answered it.
    let named (marker: int) =
        { defaultRpcConfig host with
            GetScanStatus = fun () -> FsHotWatch.ScanProgress.Progress.Complete(marker, 0, TimeSpan.Zero) }

    let first = Async.StartImmediateAsTask(IpcServer.start pipeName (named 1) stopping)

    let second = Async.StartImmediateAsTask(IpcServer.start pipeName (named 2) staying)

    try
        waitForServer pipeName

        // The survivor must be ACCEPTING before the other one starts letting the name
        // go, and only a call it answered itself proves that. Unix keeps ONE listening
        // socket per pipe name, held open until the last server stream on it is
        // disposed: a survivor that has not bound yet leaves the name free the instant
        // the stopping server finishes draining, its release wait then succeeds on its
        // first probe, and the give-up this test is named for never happens. Waiting on
        // a reply from the survivor settles that order instead of racing it — under a
        // loaded suite the race was going the other way.
        test
            <@
                waitUntilTrue
                    (fun () ->
                        try
                            IpcClient.scanStatus pipeName
                            |> Async.RunSynchronously
                            |> FsHotWatch.ScanProgress.parse = FsHotWatch.ScanProgress.Reading.Reported(
                                None,
                                FsHotWatch.ScanProgress.Progress.Complete(2, 0, TimeSpan.Zero)
                            )
                        with _ ->
                            false)
                    5000
            @>

        stopping.Cancel()
        // Bounded by the release wait, not held forever by the other server.
        test <@ first.Wait(HangWaitMs) @>
        test <@ IpcClient.isRunning pipeName @>
    finally
        stopping.Cancel()
        staying.Cancel()
        second.Wait(TimeSpan.FromSeconds 5.0) |> ignore
        host.Teardown()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``server shutdown completes when an acceptor could not create its pipe`` () =
    // Longer than any Unix socket path allows, so every acceptor faults at construction.
    let pipeName = String('p', 300)
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use cts = new CancellationTokenSource()
    let server = Async.StartAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    try
        // No wait first: every acceptor faults at construction either way, and shutdown
        // must still await them all and complete.
        cts.Cancel()
        test <@ server.Wait(HangWaitMs) @>
        test <@ server.Status = TaskStatus.RanToCompletion @>
    finally
        cts.Cancel()
        host.Teardown()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``server responds to GetStatus`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    // Register a plugin so there's something in status
    let handler =
        { Name = PluginName.create "test-plugin"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = []
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let result = IpcClient.getStatus pipeName |> Async.RunSynchronously
        test <@ result.Contains("test-plugin") @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``server responds to RunCommand`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    let handler =
        { Name = PluginName.create "greeter"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = [ "greet", PluginCommand.Observe(fun _ctx _state _args -> async { return "hello world" }) ]
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let result = IpcClient.runCommand pipeName "greet" "" |> Async.RunSynchronously
        test <@ result.Contains("hello world") @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``server responds to RunCommandFor, naming the invocation it asks for`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use cts = new CancellationTokenSource()
    let looked = Collections.Concurrent.ConcurrentQueue<string>()

    let handler =
        { Name = PluginName.create "greeter"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = [ "greet", PluginCommand.Request(fun _ctx args -> async { return $"hello %s{args.[0]}" }) ]
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)

    let config =
        { defaultRpcConfig host with
            InvocationReleased =
                fun id ->
                    looked.Enqueue id
                    CancellationToken.None }

    let serverTask = Async.StartImmediateAsTask(IpcServer.start pipeName config cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let result =
            IpcClient.runCommandFor pipeName "invocation-3" "greet" "claude"
            |> Async.RunSynchronously

        test <@ result = commandOutputReply "greet" "hello claude" @>
        test <@ List.ofSeq looked = [ "invocation-3" ] @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``GetPluginStatus returns specific plugin's status`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    let handler =
        { Name = PluginName.create "status-plugin"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = []
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let result =
            IpcClient.getPluginStatus pipeName "status-plugin" |> Async.RunSynchronously

        let parsed = FsHotWatch.Tests.TestHelpers.parseStatuses result
        test <@ parsed.ContainsKey("status-plugin") @>
        test <@ parsed.["status-plugin"].Status = StatusView.Idle @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``GetPluginStatus returns not found for unknown plugin`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let result =
            IpcClient.getPluginStatus pipeName "nonexistent" |> Async.RunSynchronously

        let parsed = FsHotWatch.Tests.TestHelpers.parseStatuses result
        test <@ Map.isEmpty parsed @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunCommand with plugin that returns a result`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    let handler =
        { Name = PluginName.create "echo-plugin"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands =
            [ "echo",
              PluginCommand.Request(fun _ctx args ->
                  async {
                      let msg = if args.Length > 0 then args.[0] else "empty"
                      return $"echoed: {msg}"
                  }) ]
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let result =
            IpcClient.runCommand pipeName "echo" "test-data" |> Async.RunSynchronously

        test <@ result.Contains("echoed: test-data") @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunCommand returns unknown command for non-existent command`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let result =
            IpcClient.runCommand pipeName "no-such-command" "" |> Async.RunSynchronously

        // 0.6.0 strict-CLI: unknown command comes back as a distinguishable JSON
        // sentinel (not a plain string) so the CLI can fail hard on it.
        test <@ CommandReply.parse result = ReplyReading.Tagged(CommandReply.UnknownCommand "no-such-command") @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``GetStatus serializes multiple plugins with different statuses`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    let makeStatusHandler name (reportFn: PluginCtx<unit> -> unit) =
        { Name = PluginName.create name
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ -> reportFn ctx
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(makeStatusHandler "idle-p" (fun ctx -> ctx.ReportStatus(Idle)))

    host.RegisterHandler(
        makeStatusHandler "running-p" (fun ctx -> ctx.ReportStatus(Running(since = System.DateTime(2025, 1, 1))))
    )

    host.RegisterHandler(
        makeStatusHandler "completed-p" (fun ctx -> ctx.ReportStatus(completedAt (System.DateTime(2025, 1, 2))))
    )

    host.RegisterHandler(
        makeStatusHandler "failed-p" (fun ctx ->
            ctx.ReportStatus(
                Failed("something broke", System.DateTime(2025, 1, 3), FsHotWatch.Tests.TestHelpers.testVerdict)
            ))
    )

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    // Each plugin handles the event on its own agent, so one reaching its status says
    // nothing about the others: wait for every one that changes.
    let reported =
        waitUntilTrue
            (fun () ->
                match host.GetStatus "running-p", host.GetStatus "completed-p", host.GetStatus "failed-p" with
                | Some(Running _), Some(Completed _), Some(Failed _) -> true
                | _ -> false)
            5000

    test <@ reported @>

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let result = IpcClient.getStatus pipeName |> Async.RunSynchronously
        // Status field is a tagged JSON variant per plugin.
        test <@ result.Contains("idle-p") @>
        test <@ result.Contains("\"tag\":\"idle\"") @>
        test <@ result.Contains("running-p") @>
        test <@ result.Contains("\"tag\":\"running\"") @>
        test <@ result.Contains("completed-p") @>
        test <@ result.Contains("\"tag\":\"completed\"") @>
        test <@ result.Contains("failed-p") @>
        test <@ result.Contains("\"tag\":\"failed\"") @>
        test <@ result.Contains("something broke") @>

        // Round-trip: consumer parser should recover the original DU values.
        let parsed = FsHotWatch.Tests.TestHelpers.parseStatuses result

        match parsed.["idle-p"].Status with
        | StatusView.Idle -> ()
        | other -> failwithf "expected Idle, got %A" other

        match parsed.["running-p"].Status with
        | StatusView.Running _ -> ()
        | other -> failwithf "expected Running, got %A" other

        match parsed.["completed-p"].Status with
        | StatusView.Completed _ -> ()
        | other -> failwithf "expected Completed, got %A" other

        match parsed.["failed-p"].Status with
        | StatusView.Failed(msg, _) -> test <@ msg = "something broke" @>
        | other -> failwithf "expected Failed, got %A" other
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

// `GetStatus without IPC serializes all status variants` lives in
// FsHotWatch.IntegrationTests — 4-handler dispatch flaked ~20% here.

// --- Wedge-aware status ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``GetStatus splices a WEDGED report when the watchdog has a stuck op`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let clock = ref (DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))

    // Inject a watchdog with a tiny threshold and a stuck op (Begin, no End).
    use watchdog =
        new FsHotWatch.OperationWatchdog.Watchdog(
            TimeSpan.FromSeconds(1.0),
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now = (fun () -> clock.Value),
            log = ignore,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(50.0)
        )

    watchdog.Begin "RunCommand:run-tests" |> ignore
    // Advance the injected clock past the threshold so it reads as wedged.
    clock.Value <- clock.Value.AddSeconds 30.0

    let target = DaemonRpcTarget(defaultRpcConfig host, watchdog)
    let json = target.GetStatus()

    test <@ json.Contains("fshw-wedge") @>
    test <@ json.Contains("WEDGED:") @>
    test <@ json.Contains("RunCommand:run-tests") @>
    // Inline recovery action.
    test <@ json.Contains("fshw stop") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``status replies carry the heap valve's report once it has fired, and not before`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let t0 = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    let clock = ref t0

    let reading =
        ref
            { FsHotWatch.OperationWatchdog.LoadAverage = None
              FsHotWatch.OperationWatchdog.FootprintBytes = Some(13L * 1073741824L)
              FsHotWatch.OperationWatchdog.HeapBytes = 12L * 1073741824L
              FsHotWatch.OperationWatchdog.CommittedBytes = 12L * 1073741824L
              FsHotWatch.OperationWatchdog.Gen0 = 0
              FsHotWatch.OperationWatchdog.Gen1 = 0
              FsHotWatch.OperationWatchdog.Gen2 = 0
              FsHotWatch.OperationWatchdog.Threads = 1
              FsHotWatch.OperationWatchdog.PendingWorkItems = 0L }

    use watchdog =
        new FsHotWatch.OperationWatchdog.Watchdog(
            TimeSpan.FromSeconds(120.0),
            heartbeatEvery = TimeSpan.FromSeconds(30.0),
            now = (fun () -> clock.Value),
            log = ignore,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0),
            gcPauseTotal = (fun () -> TimeSpan.Zero),
            resources = (fun () -> reading.Value),
            heapValve =
                { Threshold = 4L * 1073741824L
                  Quiet = TimeSpan.FromMinutes 2.0 },
            collect =
                (fun () ->
                    reading.Value <-
                        { reading.Value with
                            HeapBytes = 1073741824L
                            Gen2 = 1 })
        )

    let target = DaemonRpcTarget(defaultRpcConfig host, watchdog)
    test <@ not (target.GetStatus().Contains HeapValveStatusKey) @>
    test <@ FsHotWatch.Cli.IpcParsing.heapValveOf (target.GetDiagnostics "") = None @>

    clock.Value <- t0.AddMinutes 3.0
    waitUntil (fun () -> watchdog.HeapValveReport() |> Option.isSome) HangWaitMs

    test <@ target.GetStatus().Contains HeapValveStatusKey @>

    match FsHotWatch.Cli.IpcParsing.heapValveOf (target.GetDiagnostics "") with
    | Some report -> test <@ report.Contains "fired 1 time(s)" @>
    | None -> Assert.Fail "expected the heap valve's report in the diagnostics reply"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``GetStatus omits the wedge entry when no op is stuck`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    use watchdog =
        new FsHotWatch.OperationWatchdog.Watchdog(
            TimeSpan.FromSeconds(120.0),
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now = (fun () -> DateTime.UtcNow),
            log = ignore,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(50.0)
        )

    // No op in flight at all.
    let target = DaemonRpcTarget(defaultRpcConfig host, watchdog)
    let json = target.GetStatus()
    test <@ not (json.Contains("fshw-wedge")) @>
    test <@ not (json.Contains("WEDGED:")) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ScanStatus prefixes the wedge report when a stuck op is in flight`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let clock = ref (DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))

    use watchdog =
        new FsHotWatch.OperationWatchdog.Watchdog(
            TimeSpan.FromSeconds(1.0),
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now = (fun () -> clock.Value),
            log = ignore,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(50.0)
        )

    watchdog.Begin "WaitForComplete" |> ignore
    clock.Value <- clock.Value.AddSeconds 30.0

    let config =
        { defaultRpcConfig host with
            GetScanStatus = fun () -> FsHotWatch.ScanProgress.Progress.Complete(10, 0, TimeSpan.FromSeconds 1.0) }

    let target = DaemonRpcTarget(config, watchdog)

    match FsHotWatch.ScanProgress.parse (target.ScanStatus()) with
    | FsHotWatch.ScanProgress.Reading.Reported(Some wedge, progress) ->
        test <@ wedge.StartsWith("WEDGED:") @>
        test <@ wedge.Contains("WaitForComplete") @>
        // The underlying scan progress is still there.
        test <@ progress = FsHotWatch.ScanProgress.Progress.Complete(10, 0, TimeSpan.FromSeconds 1.0) @>
    | other -> failwith $"expected a wedged answer, got %A{other}"

// AUTOMATION-1520: the `ScanStatus` a client reads during a cold scan. The wait's own age
// (past the 1 s threshold here) must not make a scan that is moving read as wedged.
let private scanWaitAnswer (quietFor: TimeSpan) =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let clock = ref (DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))

    use watchdog =
        new FsHotWatch.OperationWatchdog.Watchdog(
            TimeSpan.FromSeconds(1.0),
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now = (fun () -> clock.Value),
            log = ignore,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(50.0)
        )

    let scanDone = TaskCompletionSource<unit>()

    let scanning =
        FsHotWatch.ScanProgress.Progress.Checking(5, 10, TimeSpan.FromSeconds 500.0, None)

    let config =
        { defaultRpcConfig host with
            WaitForScanGeneration = fun _ -> scanDone.Task
            WorkQuietFor = fun () -> quietFor
            GetScanStatus = fun () -> scanning }

    let target = DaemonRpcTarget(config, watchdog)
    let waiting = target.WaitForScan 0L
    clock.Value <- clock.Value.AddSeconds 500.0
    let answer = FsHotWatch.ScanProgress.parse (target.ScanStatus())
    scanDone.SetResult()
    waiting.GetAwaiter().GetResult() |> ignore
    answer, scanning

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ScanStatus during a slow scan that is moving reports no wedge and no advice to stop`` () =
    let answer, scanning = scanWaitAnswer (TimeSpan.FromSeconds 3.0)

    test <@ answer = FsHotWatch.ScanProgress.Reading.Reported(None, scanning) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ScanStatus during a scan that has stopped moving still reports the wedge and its recovery`` () =
    match scanWaitAnswer FsHotWatch.OperationWatchdog.WaitStallBound with
    | FsHotWatch.ScanProgress.Reading.Reported(Some wedge, _), _ ->
        test <@ wedge.StartsWith "WEDGED: WaitForScan" @>
        test <@ wedge.Contains "fshw stop" @>
    | other -> failwith $"expected a wedged answer, got %A{other}"

// The seam's hard deadline: a client whose wait is cut off while the work is moving is
// told the daemon is not wedged, and is not told to stop it.
let private deadlineMessage (quietFor: TimeSpan) =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            WaitForAllTerminal = fun _ -> TaskCompletionSource<unit>().Task
            WorkQuietFor = fun () -> quietFor }

    let target = DaemonRpcTarget(config, deadline = TimeSpan.FromMilliseconds 100.0)

    try
        // The client's own timeout: its limit counts from the call, whatever the work does.
        target.WaitForComplete(60_000).GetAwaiter().GetResult() |> ignore
        failwith "the deadline should have fired"
    with :? TimeoutException as ex ->
        ex.Message

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a wait cut off by the deadline while its work is moving does not call the daemon wedged`` () =
    let message = deadlineMessage (TimeSpan.FromSeconds 2.0)

    test <@ message.Contains "not wedged" @>
    test <@ not (message.Contains "fshw stop") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a wait cut off by the deadline on work that has stopped says the daemon is wedged`` () =
    let message = deadlineMessage FsHotWatch.OperationWatchdog.WaitStallBound

    test <@ message.Contains "wedged on this" @>
    test <@ message.Contains "fshw stop" @>

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``status stays responsive over a real pipe while another op is wedged`` () =
    // End-to-end acceptance: a real daemon over a real pipe, ONE RPC op blocked
    // indefinitely (a stuck WaitForComplete), and a concurrent `status` call must
    // STILL return — reporting the wedge + stuck op — instead of the consumer timing
    // out on a dead socket ("could not connect to daemon: operation timed out"). The
    // multi-acceptor server + watchdog make status land on a free acceptor.
    let pipeName = $"fshw-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()
    let blockForever = TaskCompletionSource<unit>()

    let config =
        { defaultRpcConfig host with
            // A WaitForComplete that never resolves — the wedged op.
            WaitForAllTerminal = fun _ -> blockForever.Task }

    host.RegisterHandler(
        { Name = PluginName.create "p"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = []
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }
    )

    let serverTask = Async.StartImmediateAsTask(IpcServer.start pipeName config cts)
    test <@ IpcServer.acceptsConnection pipeName @>

    try
        // Park a client in WaitForComplete — this occupies one accept task and
        // never returns (the wedge).
        let wedged =
            Async.StartAsTask(
                async {
                    try
                        return! IpcClient.waitForComplete pipeName 0
                    with ex ->
                        return $"faulted: {ex.Message}"
                }
            )

        Thread.Sleep(500)

        if wedged.IsCompleted then
            failwithf "wedged WaitForComplete should still be parked, but completed with: %s" wedged.Result

        // The defining assertion: `status` must return within a bounded time.
        let statusTask = Async.StartAsTask(async { return! IpcClient.getStatus pipeName })

        let completed = statusTask.Wait(HangWaitMs)
        test <@ completed @>
        // The wedged op is still parked (we didn't accidentally unblock it).
        test <@ not wedged.IsCompleted @>
        // status returned a real payload (the registered plugin is present).
        test <@ statusTask.Result.Contains("\"p\"") @>
    finally
        blockForever.TrySetResult(()) |> ignore
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.RunCommand returns unknown command for missing command`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let target = DaemonRpcTarget(defaultRpcConfig host)

    let result =
        target.RunCommand("nonexistent", "")
        |> Async.AwaitTask
        |> Async.RunSynchronously

    test <@ CommandReply.parse result = ReplyReading.Tagged(CommandReply.UnknownCommand "nonexistent") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.RunCommand returns result for known command`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        { Name = PluginName.create "cmd-test"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands =
            [ "hello",
              PluginCommand.Request(fun _ctx args ->
                  async {
                      let arg = if args.Length > 0 then args.[0] else "world"
                      return $"hello {arg}"
                  }) ]
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)

    let target = DaemonRpcTarget(defaultRpcConfig host)

    let result1 =
        target.RunCommand("hello", "") |> Async.AwaitTask |> Async.RunSynchronously

    test <@ result1 = commandOutputReply "hello" "hello world" @>

    // Exercises the else branch of argsJson parsing.
    let result2 =
        target.RunCommand("hello", "test-arg")
        |> Async.AwaitTask
        |> Async.RunSynchronously

    test <@ result2 = commandOutputReply "hello" "hello test-arg" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.GetPluginStatus returns status strings for each variant`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let makeStatusHandler name (reportFn: PluginCtx<unit> -> unit) =
        { Name = PluginName.create name
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ -> reportFn ctx
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(makeStatusHandler "idle-test" (fun ctx -> ctx.ReportStatus(Idle)))

    host.RegisterHandler(
        makeStatusHandler "failed-test" (fun ctx ->
            ctx.ReportStatus(Failed("bad", System.DateTime(2025, 1, 1), FsHotWatch.Tests.TestHelpers.testVerdict)))
    )

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitUntil
        (fun () ->
            match host.GetStatus("failed-test") with
            | Some(Failed _) -> true
            | _ -> false)
        5000

    let target = DaemonRpcTarget(defaultRpcConfig host)

    let getParsed name =
        FsHotWatch.Tests.TestHelpers.parseStatuses (target.GetPluginStatus(name))

    test <@ (getParsed "idle-test").["idle-test"].Status = StatusView.Idle @>

    match (getParsed "failed-test").["failed-test"].Status with
    | StatusView.Failed(msg, _) -> test <@ msg = "bad" @>
    | other -> failwithf "expected Failed, got %A" other

    test <@ Map.isEmpty (getParsed "no-such") @>

[<WallClock("simulated work: the sleep gives fake work a duration, or widens a race window, so events overlap; every outcome is awaited by an event or a named budget, not by the sleep")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForScan resolves immediately when generation already advanced`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            GetScanStatus = fun () -> FsHotWatch.ScanProgress.Progress.Complete(10, 0, TimeSpan.FromSeconds 0.5)
            WaitForScanGeneration =
                fun afterGen ->
                    if 5L > afterGen then
                        Task.FromResult(())
                    else
                        task { do! Task.Delay(10_000) } }

    let target = DaemonRpcTarget(config)
    let result = target.WaitForScan(3L).Result
    test <@ result.Contains("complete") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForScan blocks until generation advances`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let tcs = TaskCompletionSource<unit>()

    let config =
        { defaultRpcConfig host with
            GetScanStatus = fun () -> FsHotWatch.ScanProgress.Progress.Complete(5, 0, TimeSpan.Zero)
            WaitForScanGeneration = fun _afterGen -> tcs.Task }

    let target = DaemonRpcTarget(config)
    let waitTask = target.WaitForScan(0L)

    test <@ not waitTask.IsCompleted @>

    tcs.SetResult(())

    let result = waitTask.Result
    test <@ result.Contains("complete") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForScan legacy path resolves immediately on hot daemon`` () =
    // Regression: WaitForGeneration(-1, currentGen>0) must not hang. On a hot daemon
    // the scan already completed, so the legacy path returns immediately.
    let signal = FsHotWatch.Daemon.ScanSignal()
    let task = signal.WaitForGeneration(-1L, 1L)
    test <@ task.IsCompleted @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForScan legacy path blocks on cold daemon`` () =
    // Cold daemon = generation 0.
    let signal = FsHotWatch.Daemon.ScanSignal()
    let task = signal.WaitForGeneration(-1L, 0L)
    test <@ not task.IsCompleted @>
    // Post is fire-and-forget, so wait for completion rather than asserting at once.
    signal.SignalGeneration(1L)
    task.Wait(System.TimeSpan.FromSeconds(5.0)) |> ignore
    test <@ task.IsCompleted @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForGeneration does not hang when scan completes before waiter is registered`` () =
    // Race: the client reads currentGeneration=0, then before posting WaitFor to the
    // agent the scan completes and SignalGeneration(1) fires. Without latching the
    // latest seen generation in the agent, WaitFor arrives after Signal was processed
    // (no waiters present) and hangs forever despite the scan being done.
    let signal = FsHotWatch.Daemon.ScanSignal()
    // Simulate: signal arrives BEFORE waiter registration.
    signal.SignalGeneration(1L)
    // Caller still sees stale currentGeneration=0 (Volatile.Write happens after
    // SignalGeneration in performScan).
    let task = signal.WaitForGeneration(-1L, 0L)
    task.Wait(System.TimeSpan.FromSeconds(2.0)) |> ignore
    test <@ task.IsCompleted @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForComplete resolves when all plugins terminal`` () =
    let tcs = TaskCompletionSource<unit>()
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            WaitForAllTerminal = fun _ -> tcs.Task }

    let target = DaemonRpcTarget(config)
    let waitTask = target.WaitForComplete(0)

    test <@ not waitTask.IsCompleted @>

    tcs.SetResult(())

    let result = waitTask.Result
    // Should return status JSON
    test <@ result.Contains("{") @>

// --- DaemonRpcTarget unit tests (no IPC pipe) ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.Shutdown calls RequestStop and returns message`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let mutable called = false

    let config =
        { defaultRpcConfig host with
            RequestStop = fun _ -> called <- true }

    let target = DaemonRpcTarget(config)
    let result = target.Shutdown()
    test <@ result = "shutting down" @>
    test <@ called @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.Scan returns generation and calls RequestScan`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let mutable called = false

    let config =
        { defaultRpcConfig host with
            GetScanGeneration = fun () -> 42L
            RequestScan = fun _ -> called <- true }

    let target = DaemonRpcTarget(config)

    let result = target.Scan()
    test <@ result = "scan started:42" @>
    test <@ called @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.ScanStatus delegates to GetScanStatus`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            GetScanStatus = fun () -> FsHotWatch.ScanProgress.Progress.Complete(70, 0, TimeSpan.FromSeconds 15.5) }

    let target = DaemonRpcTarget(config)

    test
        <@
            FsHotWatch.ScanProgress.parse (target.ScanStatus()) = FsHotWatch.ScanProgress.Reading.Reported(
                None,
                FsHotWatch.ScanProgress.Progress.Complete(70, 0, TimeSpan.FromSeconds 15.5)
            )
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.Invalidate awaits cache invalidation and acknowledges it`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let mutable called = false

    let config =
        { defaultRpcConfig host with
            InvalidateCache = fun () -> task { called <- true } }

    let target = DaemonRpcTarget(config)
    test <@ target.Invalidate().Result = "invalidated" @>
    test <@ called @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.Invalidate is bounded by the RPC seam`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            InvalidateCache = fun () -> TaskCompletionSource<unit>().Task }

    let target = DaemonRpcTarget(config, deadline = TimeSpan.FromMilliseconds 300.0)
    let ex = Assert.Throws<AggregateException>(fun () -> target.Invalidate().Wait())
    Assert.IsType<TimeoutException>(ex.InnerException) |> ignore
    test <@ ex.InnerException.Message.Contains("Invalidate") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.GetDiagnostics returns all errors when filter is empty`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    host.ReportErrors(
        "error-plugin",
        "/tmp/test.fs",
        [ { Message = "bad code"
            Severity = DiagnosticSeverity.Error
            Line = 10
            Column = 5
            Code = None
            Detail = None } ]
    )

    let target = DaemonRpcTarget(defaultRpcConfig host)
    let json = target.GetDiagnostics("")
    test <@ json.Contains("\"count\":1") @>
    test <@ json.Contains("bad code") @>
    test <@ json.Contains("error-plugin") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.GetDiagnostics filters by plugin name`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    host.ReportErrors(
        "lint",
        "/tmp/a.fs",
        [ { Message = "lint issue"
            Severity = DiagnosticSeverity.Warning
            Line = 1
            Column = 0
            Code = None
            Detail = None } ]
    )

    host.ReportErrors(
        "analyzers",
        "/tmp/b.fs",
        [ { Message = "analyzer issue"
            Severity = DiagnosticSeverity.Info
            Line = 2
            Column = 0
            Code = None
            Detail = None } ]
    )

    let target = DaemonRpcTarget(defaultRpcConfig host)

    let lintJson = target.GetDiagnostics("lint")
    test <@ lintJson.Contains("lint issue") @>
    test <@ not (lintJson.Contains("analyzer issue")) @>

    let analyzerJson = target.GetDiagnostics("analyzers")
    test <@ analyzerJson.Contains("analyzer issue") @>
    test <@ not (analyzerJson.Contains("lint issue")) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.GetDiagnostics returns zero count when no errors`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let target = DaemonRpcTarget(defaultRpcConfig host)
    let json = target.GetDiagnostics("")
    test <@ json.Contains("\"count\":0") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``GetDiagnostics drops a late finding for the old side of a rename`` () =
    withTempDir "rename-diagnostics" (fun root ->
        let oldPath = System.IO.Path.Combine(root, "OldName.fs")
        let newPath = System.IO.Path.Combine(root, "NewName.fs")
        System.IO.File.WriteAllText(oldPath, "module OldName")

        let host = PluginHost.create (Unchecked.defaultof<_>) root

        // Model the race the scan-only tests miss: the scan has already seen
        // the rename and cleared the old path, but an earlier plugin callback
        // completes afterwards and puts its finding back in the ledger.
        System.IO.File.Move(oldPath, newPath)

        host.ReportErrors(
            "test-prune",
            oldPath,
            [ { Message = "symbol analysis failed — Parse errors"
                Severity = DiagnosticSeverity.Error
                Line = 1
                Column = 0
                Code = None
                Detail = None } ]
        )

        host.ReportErrors(
            "test-prune",
            newPath,
            [ { Message = "current finding"
                Severity = DiagnosticSeverity.Error
                Line = 1
                Column = 0
                Code = None
                Detail = None } ]
        )

        test <@ host.GetErrors() |> Map.containsKey oldPath @>

        let target = DaemonRpcTarget(defaultRpcConfig host)
        target.WaitForComplete(0).GetAwaiter().GetResult() |> ignore
        let json = target.GetDiagnostics("")

        test <@ json.Contains("\"count\":1") @>
        test <@ not (json.Contains(oldPath)) @>
        test <@ json.Contains(newPath) @>
        test <@ host.GetErrors() |> Map.containsKey oldPath |> not @>
        test <@ host.GetErrors() |> Map.containsKey newPath @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.GetDiagnostics includes detail field`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    host.ReportErrors(
        "test-prune",
        "/tmp/Tests.fs",
        [ ErrorEntry.errorWithDetail
              "failed MyTests.test1 (5ms)"
              "full stdout\nprintln debug: x = 42\nfailed MyTests.test1 (5ms)" ]
    )

    let target = DaemonRpcTarget(defaultRpcConfig host)
    let json = target.GetDiagnostics("")
    // The full output, not just the message.
    test <@ json.Contains("\"detail\"") @>
    test <@ json.Contains("println debug: x = 42") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.GetDiagnostics includes detail when filtered by plugin`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    host.ReportErrors(
        "test-prune",
        "/tmp/Tests.fs",
        [ ErrorEntry.errorWithDetail "failed MyTests.test1 (5ms)" "full output with debug info" ]
    )

    let target = DaemonRpcTarget(defaultRpcConfig host)
    let json = target.GetDiagnostics("test-prune")
    test <@ json.Contains("\"detail\"") @>
    test <@ json.Contains("full output with debug info") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.TriggerBuild calls config and returns status`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let mutable buildCalled = false

    let config =
        { defaultRpcConfig host with
            TriggerBuild =
                fun () ->
                    async {
                        buildCalled <- true
                        return ()
                    } }

    let target = DaemonRpcTarget(config)
    let result = target.TriggerBuild().Result
    test <@ buildCalled @>
    test <@ result.Contains("{") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.FormatAll delegates to config`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            FormatAll = fun () -> async { return Ok "formatted 5 files" } }

    let target = DaemonRpcTarget(config)
    let result = target.FormatAll().Result
    test <@ CommandReply.parse result = ReplyReading.Tagged(CommandReply.Formatted "formatted 5 files") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.FormatAll answers a format that had no files to offer as a refusal`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            FormatAll = fun () -> async { return Result.Error "no model" } }

    let target = DaemonRpcTarget(config)
    let result = target.FormatAll().Result
    test <@ CommandReply.parse result = ReplyReading.Tagged(CommandReply.Refused "no model") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.RerunPlugin delegates to config`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let mutable capturedName = ""

    let config =
        { defaultRpcConfig host with
            RerunPlugin =
                fun name ->
                    async {
                        capturedName <- name
                        return Result.Ok()
                    } }

    let target = DaemonRpcTarget(config)
    let result = target.RerunPlugin("coverage-ratchet").Result
    // Returns GetStatus payload (empty map "{}" when no plugins registered aside from mocks).
    test <@ CommandReply.parse result = ReplyReading.Tagged(CommandReply.Statuses "{}") @>
    test <@ capturedName = "coverage-ratchet" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.RerunPlugin returns error payload when plugin has no pattern`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            RerunPlugin = fun _ -> async { return Result.Error "Plugin 'missing' has no registered file pattern" } }

    let target = DaemonRpcTarget(config)
    let result = target.RerunPlugin("missing").Result

    test
        <@
            match CommandReply.parse result with
            | ReplyReading.Tagged(CommandReply.Refused reason) -> reason.Contains("missing")
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.GetDiagnostics includes plugin statuses in response`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        { Name = PluginName.create "test-prune"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.ReportStatus(
                            Failed(
                                "2 failed: Foo.Tests, Bar.Tests",
                                System.DateTime(2025, 1, 1),
                                FsHotWatch.Tests.TestHelpers.testVerdict
                            )
                        )
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitUntil
        (fun () ->
            match host.GetStatus("test-prune") with
            | Some(Failed _) -> true
            | _ -> false)
        5000

    let target = DaemonRpcTarget(defaultRpcConfig host)
    let json = target.GetDiagnostics("")
    test <@ json.Contains("\"count\":0") @>
    test <@ json.Contains("\"statuses\"") @>
    test <@ json.Contains("test-prune") @>
    test <@ json.Contains("\"tag\":\"failed\"") @>

    let resp = FsHotWatch.Cli.IpcParsing.parseDiagnosticsResponse json

    match resp.Statuses.["test-prune"].Status with
    | StatusView.Failed(msg, _) -> test <@ msg.Contains("2 failed") @>
    | other -> failwithf "expected Failed, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForComplete times out while plugin owns unfinished work`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let entered =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    use cleanup =
        { new IDisposable with
            member _.Dispose() =
                release.TrySetResult(()) |> ignore
                waitUntil (fun () -> not (host.AnyPluginBusy())) HangWaitMs }

    let handler =
        { Name = PluginName.create "stuck-plugin"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.ReportStatus(Running(since = System.DateTime(2025, 1, 1)))
                        entered.TrySetResult(()) |> ignore
                        do! release.Task |> Async.AwaitTask
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    test <@ entered.Task.Wait(HangWaitMs) @>
    test <@ host.AnyPluginBusy() @>

    let config =
        { defaultRpcConfig host with
            WaitForAllTerminal = fun bound -> waitForVerdict host bound System.Threading.CancellationToken.None }

    let target = DaemonRpcTarget(config)

    let ex =
        Assert.ThrowsAsync<System.TimeoutException>(fun () -> target.WaitForComplete(200) :> Task)
        |> Async.AwaitTask
        |> Async.RunSynchronously

    test <@ ex.Message.Contains("timed out") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForComplete client observes failure when daemon is shut down mid-wait`` () =
    // Real IPC over a real named pipe: the client blocks in WaitForComplete on a
    // plugin holding an actual unfinished event. We cancel the server CTS; the client
    // must observe a failure within a bounded time. Catches regressions where the
    // daemon-side wait stops observing the shutdown token and the client hangs, or races
    // OS pipe teardown into a clean exit.
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let entered =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    use cleanup =
        { new IDisposable with
            member _.Dispose() =
                release.TrySetResult(()) |> ignore
                waitUntil (fun () -> not (host.AnyPluginBusy())) HangWaitMs }

    let handler =
        { Name = PluginName.create "stuck-plugin"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.ReportStatus(Running(since = System.DateTime(2025, 1, 1)))
                        entered.TrySetResult(()) |> ignore
                        do! release.Task |> Async.AwaitTask
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    test <@ entered.Task.Wait(HangWaitMs) @>
    test <@ host.AnyPluginBusy() @>

    use cts = new CancellationTokenSource()

    let waitEntered =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let config =
        { defaultRpcConfig host with
            RequestStop = fun _ -> cts.Cancel()
            LiveRunClaims = fun () -> []
            WaitForAllTerminal =
                fun bound ->
                    let pending = waitForVerdict host bound cts.Token
                    waitEntered.TrySetResult(()) |> ignore
                    pending }

    let serverTask = Async.StartImmediateAsTask(IpcServer.start pipeName config cts)
    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let clientTask =
            Async.StartAsTask(
                async {
                    try
                        let! result = IpcClient.waitForComplete pipeName 0
                        return Choice1Of2 result
                    with ex ->
                        return Choice2Of2 ex
                }
            )

        // Observe the actual RPC callback entering its owned-work wait.
        test <@ waitEntered.Task.Wait(HangWaitMs) @>
        test <@ not clientTask.IsCompleted @>

        // Simulate daemon shutdown.
        cts.Cancel()

        // The contract: the client must observe a failure within a bounded
        // time. 8 seconds is generous — production teardown is sub-second.
        let completed = clientTask.Wait(HangWaitMs)
        test <@ completed @>

        match clientTask.Result with
        | Choice1Of2 result ->
            // Silent success would let `fshw errors --wait` exit 0 after the daemon
            // went away.
            failwithf "client returned success after daemon shutdown: %s" result
        | Choice2Of2 _ -> ()
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``repeated scan force via IPC increments generation each time`` () =
    let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-rescan"

    System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tmpDir, "src"))
    |> ignore

    let pipeName = FsHotWatch.Cli.Program.computePipeName tmpDir
    let cts = new CancellationTokenSource()

    let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

    let task = Async.StartImmediateAsTask(daemon.RunWithIpc(pipeName, cts))
    test <@ FsHotWatch.Ipc.IpcServer.acceptsConnection pipeName @>

    // Wait for initial scan to complete (gen=1)
    let waitResult = IpcClient.waitForScan pipeName -1L |> Async.RunSynchronously
    let gen1 = daemon.GetScanGeneration()
    test <@ gen1 >= 1L @>

    try
        let scanResult1 = IpcClient.scan pipeName |> Async.RunSynchronously
        test <@ scanResult1.Contains("scan started") @>

        IpcClient.waitForScan pipeName gen1 |> Async.RunSynchronously |> ignore
        let gen2 = daemon.GetScanGeneration()
        test <@ gen2 > gen1 @>

        // Second scan — the one that was reported as broken.
        let scanResult2 = IpcClient.scan pipeName |> Async.RunSynchronously
        test <@ scanResult2.Contains("scan started") @>

        IpcClient.waitForScan pipeName gen2 |> Async.RunSynchronously |> ignore
        let gen3 = daemon.GetScanGeneration()
        test <@ gen3 > gen2 @>
    finally
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with _ ->
            ()

        if System.IO.Directory.Exists tmpDir then
            System.IO.Directory.Delete(tmpDir, true)

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``WaitForScan client observes failure when daemon is shut down mid-wait`` () =
    // Companion to the WaitForComplete shutdown test, for the OTHER blocking wait: a
    // client parked in WaitForScan for a generation that will never arrive (no scan is
    // triggered), then the daemon's CTS is cancelled. Without the shutdown-token race
    // in WaitForScanGeneration the RPC could resolve cleanly during teardown and
    // `fshw scan --wait` would exit 0 after the daemon went away.
    let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-scanwait"

    System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tmpDir, "src"))
    |> ignore

    let pipeName = FsHotWatch.Cli.Program.computePipeName tmpDir
    let cts = new CancellationTokenSource()

    let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

    let serverTask = Async.StartImmediateAsTask(daemon.RunWithIpc(pipeName, cts))
    test <@ FsHotWatch.Ipc.IpcServer.acceptsConnection pipeName @>

    // Let the initial scan settle so the next WaitForScan genuinely blocks.
    IpcClient.waitForScan pipeName -1L |> Async.RunSynchronously |> ignore
    let currentGen = daemon.GetScanGeneration()

    try
        // Park in WaitForScan for a generation past the current one. No scan is
        // triggered, so this only unblocks on shutdown.
        let clientTask =
            Async.StartAsTask(
                async {
                    try
                        let! result = IpcClient.waitForScan pipeName currentGen
                        return Choice1Of2 result
                    with ex ->
                        return Choice2Of2 ex
                }
            )

        Thread.Sleep(500)
        test <@ not clientTask.IsCompleted @>

        // Simulate daemon shutdown.
        cts.Cancel()

        let completed = clientTask.Wait(HangWaitMs)
        test <@ completed @>

        match clientTask.Result with
        | Choice1Of2 result -> failwithf "client returned success after daemon shutdown: %s" result
        | Choice2Of2 _ -> ()
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with _ ->
            ()

        if System.IO.Directory.Exists tmpDir then
            System.IO.Directory.Delete(tmpDir, true)

// --- Listener-wedge survival under malformed client traffic ---
//
// When a client connection faults StreamJsonRpc's read path (e.g. an
// `OverflowException` from a malformed/oversized `Content-Length` header),
// `IpcServer.acceptOne` must dispose just that connection and let the outer accept
// loop spawn a replacement listener, keeping subsequent well-formed RPC calls
// working. A server wedged after one bad message makes every later CLI invocation
// surface the same error — what a downstream repository's stress test reported.

/// Connect raw to the named pipe, write garbage, close. Returns true if the raw
/// connect/write/close succeeded — the *server's* response is whatever the rpc layer
/// does with our malformed bytes.
let private writeMalformedFrame (pipeName: string) (payload: byte[]) : bool =
    try
        use pipeClient =
            new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous)

        pipeClient.ConnectAsync(2000).Wait()
        pipeClient.Write(payload, 0, payload.Length)
        pipeClient.Flush()
        true
    with _ ->
        false

[<WallClock("simulated work: the sleep gives fake work a duration, or widens a race window, so events overlap; every outcome is awaited by an event or a named budget, not by the sleep")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``server keeps accepting connections after a malformed-frame client`` () =
    let pipeName = $"fshw-wedge-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    let handler =
        { Name = PluginName.create "wedge-test"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = []
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        // Sanity: server is up and answering well-formed traffic.
        let beforeStatus = IpcClient.getStatus pipeName |> Async.RunSynchronously
        test <@ beforeStatus.Contains("wedge-test") @>

        // Frames StreamJsonRpc might trip an OverflowException on:
        //   1. Content-Length larger than fits in Int32 → integer-parse OF.
        //   2. Random binary noise (no header at all).
        //   3. Truncated header with no body.
        let malformedFrames =
            [ Encoding.ASCII.GetBytes("Content-Length: 999999999999999\r\n\r\n{}")
              [| 0xFFuy; 0xFEuy; 0x00uy; 0x01uy; 0x02uy; 0x03uy |]
              Encoding.ASCII.GetBytes("Content-Length: -1\r\n") ]

        for frame in malformedFrames do
            writeMalformedFrame pipeName frame |> ignore
            // Give the server a moment to react / dispose.
            Thread.Sleep(50)

        // A well-formed RPC after the garbage MUST still succeed; a wedged listener
        // times out or throws here.
        let afterStatus = IpcClient.getStatus pipeName |> Async.RunSynchronously
        test <@ afterStatus.Contains("wedge-test") @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

// === Regression: the accept loop must not silently swallow acceptor faults ===
//
// A pipe name that (with the runtime's `CoreFxPipe_` temp-dir prefix) exceeds the
// platform's Unix-domain-socket path limit makes the NamedPipeServerStream
// constructor throw deterministically — a PERSISTENT bind failure. The old accept
// loop's `| _ -> ()` (and the unobserved faulted task handed back by Task.WhenAny)
// silently respawned acceptors in a tight spin with no diagnostic at all. The loop
// must log the fault loudly (and back off) while still shutting down cleanly on
// cancellation.
//
// Touches Logging.logLevel + Console.Error → joins the LogGlobal serialized
// collection (see TestHelpers).
[<Collection(LogGlobalCollectionName)>]
type AcceptLoopFaultTests() =

    [<Fact(Timeout = SyncHangBackstopMs)>]
    member _.``accept loop logs pipe-bind failures instead of swallowing them``() =
        let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
        // Long enough that the socket path exceeds the 104-char macOS limit
        // (and Linux's 108) once the temp-dir prefix is prepended.
        let pipeName = String.replicate 200 "x"

        let original = FsHotWatch.Logging.logLevel
        let sb = StringBuilder()
        let writer = new IO.StringWriter(sb)
        let prevErr = Console.Error
        use cts = new CancellationTokenSource()

        try
            Console.SetError(writer)
            FsHotWatch.Logging.setLogLevel FsHotWatch.Logging.LogLevel.Error

            let serverTask =
                Async.StartAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

            // The bind failure is persistent: the loop must observe the faulted
            // acceptor and log it (old code: nothing is ever logged).
            waitUntil
                (fun () ->
                    writer.Flush()
                    sb.ToString().Contains("accept task faulted"))
                10000

            cts.Cancel()

            // Loud-but-alive: the fault must not have killed the loop before
            // cancellation, and cancellation must still shut it down cleanly.
            let exited =
                try
                    serverTask.Wait(HangWaitMs)
                with :? AggregateException ->
                    serverTask.IsCompleted

            writer.Flush()
            let output = sb.ToString()
            test <@ output.Contains("accept task faulted") @>
            test <@ exited @>
        finally
            cts.Cancel()
            Console.SetError(prevErr)
            FsHotWatch.Logging.setLogLevel original

// --- resolveVerdictDeadline: override precedence (pure — no process env touched) ---
// Regression for the test-prune wedge: a client-unbounded WaitForComplete used to
// become TimeSpan.MaxValue — an INFINITE wait that heartbeat-logged for 8h36m while a
// plugin was wedged. The daemon now always applies a finite bound; there is
// deliberately no "infinite" setting.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resolveVerdictDeadline: absent override falls back to the default`` () =
    Assert.Equal(DefaultVerdictDeadline, resolveVerdictDeadline None)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resolveVerdictDeadline: a positive integer override wins`` () =
    Assert.Equal(TimeSpan.FromSeconds 7200.0, resolveVerdictDeadline (Some "7200"))

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("0")>]
[<InlineData("-5")>]
[<InlineData("nonsense")>]
[<InlineData("")>]
let ``resolveVerdictDeadline: junk / non-positive override falls back to the default`` (value: string) =
    Assert.Equal(DefaultVerdictDeadline, resolveVerdictDeadline (Some value))

// ---------------------------------------------------------------------------
// EVERY tracked RPC is bounded, at the seam.
// ---------------------------------------------------------------------------
//
// The regression this pins: `WaitForScan` had NO deadline. `WaitForScanGeneration`
// raced only daemon shutdown, never a clock; the CLI passes `-1L` (including on
// every convergence re-scan); and it is `check`'s FIRST step. So any hang inside
// `performScan` — the Fantomas preprocessor, an FCS `ParseAndCheckFileInProject` —
// meant "Scanning…" forever: no timeout, no error, no verdict. The 8h36m wedge, on
// a path nobody had bounded.
//
// The fix is at the `trackedTask` SEAM rather than in `WaitForScan`, so the property
// holds for every bracketed RPC — including ones not yet written. These tests assert
// the SEAM, using an RPC (`WaitForScan`) whose own body contains no timeout code.
//
// RED-BEFORE-GREEN: drop the deadline race from `trackedTask` and the first test
// hangs until xUnit kills it at 15s.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an RPC whose work never completes faults with TimeoutException at the seam`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    // A scan that never signals — a Fantomas preprocessor wedged inside performScan.
    let config =
        { defaultRpcConfig host with
            WaitForScanGeneration = fun _ -> TaskCompletionSource<unit>().Task
            WorkQuietFor = fun () -> FsHotWatch.OperationWatchdog.WaitStallBound }

    let target = DaemonRpcTarget(config, deadline = TimeSpan.FromMilliseconds 300.0)

    let ex = Assert.Throws<AggregateException>(fun () -> target.WaitForScan(-1L).Wait())

    let inner = ex.InnerException
    Assert.IsType<WaitGaveUpException>(inner) |> ignore
    test <@ inner.Message.Contains("WaitForScan") @>
    // The wedge report's inline recovery rides along, so the client knows what to do.
    test <@ inner.Message.Contains("fshw stop") @>

/// `WaitForComplete timeoutMs` past a 100 ms seam deadline, on a hand-moved host clock that has
/// or has not passed the deadline since the last progress.
let private completeWaitPastTheSeam (quietFor: TimeSpan) (timeoutMs: int) =
    let clock = FakeClock.ManualClock()

    let host =
        PluginHost(Unchecked.defaultof<_>, "/tmp", awakeNow = FsHotWatch.HostClock.awakeUtcOn clock.Clock)

    clock.Advance quietFor
    let settled = TaskCompletionSource<unit>()

    let config =
        { defaultRpcConfig host with
            WaitForAllTerminal = fun _ -> settled.Task
            WorkQuietFor = fun () -> FsHotWatch.OperationWatchdog.WaitStallBound }

    let target = DaemonRpcTarget(config, deadline = TimeSpan.FromMilliseconds 100.0)

    settled, target.WaitForComplete timeoutMs

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the seam does not cut off a check's wait while a plugin has just made progress`` () =
    let settled, wait = completeWaitPastTheSeam TimeSpan.Zero 0
    Thread.Sleep 500
    test <@ not wait.IsCompleted @>
    settled.SetResult()
    wait.GetAwaiter().GetResult() |> ignore

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(1000, 0)>]
[<InlineData(0, 60000)>]
let ``the seam cuts off a check's wait on silence, and a client's own timeout whatever the progress``
    (quietMs: int)
    (timeoutMs: int)
    =
    let _, wait =
        completeWaitPastTheSeam (TimeSpan.FromMilliseconds(float quietMs)) timeoutMs

    Assert.Throws<WaitGaveUpException>(fun () -> wait.GetAwaiter().GetResult() |> ignore)
    |> ignore

/// `WaitForScan` past a 1 s seam deadline, for a scan that ran for 90 minutes on a hand-moved
/// host clock and then did `atTheEnd`.
let private scanWaitAfterNinetyMinutes (atTheEnd: PluginHost -> unit) =
    let clock = FakeClock.ManualClock()

    let host =
        PluginHost(Unchecked.defaultof<_>, "/tmp", awakeNow = FsHotWatch.HostClock.awakeUtcOn clock.Clock)

    clock.Advance(TimeSpan.FromMinutes 90.0)
    atTheEnd host
    let scanned = TaskCompletionSource<unit>()

    let config =
        { defaultRpcConfig host with
            WaitForScanGeneration = fun _ -> scanned.Task }

    let target = DaemonRpcTarget(config, deadline = TimeSpan.FromSeconds 1.0)
    scanned, target.WaitForScan 0L

// FSHW-222: a cold scan of over an hour was cut off at the hour while it was still checking.
[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a scan still checking files at the deadline is waited for`` () =
    let scanned, wait = scanWaitAfterNinetyMinutes (fun host -> host.NoteScanProgress())
    Thread.Sleep 2500
    test <@ not wait.IsCompleted @>
    scanned.SetResult()
    test <@ wait.GetAwaiter().GetResult() = "idle" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a scan that checked nothing for the deadline is given up on, naming the wait and its limit`` () =
    let _, wait = scanWaitAfterNinetyMinutes ignore

    let gaveUp =
        Assert.Throws<WaitGaveUpException>(fun () -> wait.GetAwaiter().GetResult() |> ignore)

    test <@ gaveUp.Message.Contains "WaitForScan made no progress for its 1s deadline" @>
    test <@ gaveUp.Message.Contains "fshw stop" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RPC deadline includes a synchronous callback before its task is returned`` () =
    // A callback can wedge BEFORE it hands back a Task: a `task { }` body runs inline
    // up to its first real await, so a blocking call there never yields. If the seam
    // starts its clock only after the callback returns, that wedge has no deadline.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let entered =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let config =
        { defaultRpcConfig host with
            InvalidateCache =
                fun () ->
                    entered.TrySetResult() |> ignore
                    // Blocks the calling thread; no Task exists yet.
                    release.Task.Wait()
                    Task.FromResult(()) }

    let target = DaemonRpcTarget(config, deadline = TimeSpan.FromMilliseconds 300.0)

    // Off the test thread, so a seam that runs the callback inline cannot hang the test.
    let call = Task.Run<string>(Func<Task<string>>(fun () -> target.Invalidate()))

    try
        test <@ entered.Task.Wait(HangWaitMs) @>

        let settledInTime =
            // `WhenAny` of the one task never faults, so this asks only whether it settled.
            Task.WhenAny([| call :> Task |]).Wait(HangWait)

        test <@ settledInTime @>
        let ex = Assert.Throws<AggregateException>(fun () -> call.Wait())
        Assert.IsType<TimeoutException>(ex.InnerException) |> ignore
        test <@ ex.InnerException.Message.Contains("Invalidate") @>
    finally
        // Always unblock the callback and drain the call, whichever way it went.
        release.TrySetResult() |> ignore

        try
            call.Wait(TimeSpan.FromSeconds 5.0) |> ignore
        with _ ->
            ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an RPC that completes inside the deadline returns normally`` () =
    // The seam must not fire on healthy work — the deadline is a backstop, not a
    // budget.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { defaultRpcConfig host with
            GetScanStatus = fun () -> FsHotWatch.ScanProgress.Progress.Complete(3, 0, TimeSpan.FromSeconds 0.1) }

    let target = DaemonRpcTarget(config, deadline = TimeSpan.FromSeconds 10.0)
    let result = target.WaitForScan(-1L).Result
    test <@ result = "complete: 3 files checked in 0.1s" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the seam refuses an infinite deadline rather than obeying it`` () =
    // The one way left to ask for an unbounded RPC is to pass an infinite deadline to
    // the seam. It is not honoured: it falls back to the ambient deadline.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let target =
        DaemonRpcTarget(defaultRpcConfig host, deadline = Timeout.InfiniteTimeSpan)

    // Healthy work still returns — the fallback deadline is finite but ample, not zero.
    test <@ target.WaitForScan(-1L).Result = "idle" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``scan waiters retain their request when recovery is queued before failure settles`` () =
    let signal = ScanSignal()

    let first =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let recovery =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    signal.ObserveScan(first.Task, fun () -> 0L)
    let originalWaiter = signal.WaitForGeneration(0L, 0L)
    signal.ObserveScan(recovery.Task, fun () -> 1L)
    let recoveryWaiter = signal.WaitForGeneration(0L, 0L)
    // Both waiters are registered and bound before the first scan fails.
    signal.Drained().WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult()
    test <@ not originalWaiter.IsCompleted @>
    first.SetException(InvalidOperationException("first scan failed"))

    let failure =
        Assert.Throws<InvalidOperationException>(fun () ->
            originalWaiter.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult())

    test <@ failure.Message = "first scan failed" @>
    test <@ not recoveryWaiter.IsCompleted @>
    recovery.SetResult(())
    recoveryWaiter.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult()

/// Open a raw client connection and start `methodName` on it without awaiting the reply.
/// Disposing the returned connection drops it abruptly, as a killed CLI does.
let private startAbandonableCall (pipeName: string) (methodName: string) (args: obj array) =
    let stream =
        new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous)

    stream.Connect(5000)

    let rpc =
        new StreamJsonRpc.JsonRpc(new StreamJsonRpc.HeaderDelimitedMessageHandler(stream))

    rpc.StartListening()
    let reply = rpc.InvokeAsync<string>(methodName, args)
    // The reply of an abandoned call faults with the connection; observe it so it is
    // not reported as an unobserved task exception.
    reply.ContinueWith(fun (t: Task<string>) -> t.Exception |> ignore) |> ignore

    let drop () =
        rpc.Dispose()
        stream.Dispose()

    drop, reply

let private quietWatchdog () =
    new FsHotWatch.OperationWatchdog.Watchdog(
        TimeSpan.FromHours 1.0,
        heartbeatEvery = TimeSpan.FromHours 1.0,
        now = (fun () -> DateTime.UtcNow),
        log = ignore,
        stopForMemory = ignore
    )

let private inFlightNames (watchdog: FsHotWatch.OperationWatchdog.Watchdog) =
    watchdog.State.InFlight |> List.map (fun op -> op.Name) |> List.sort

/// A killed client must not leave work running that existed only on its behalf: the
/// command's own async is cancelled when the connection drops, and the daemon stops
/// reporting it in flight.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a dropped client cancels the command it alone was waiting on`` () =
    let pipeName = $"fshw-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use cts = new CancellationTokenSource()
    use watchdog = quietWatchdog ()

    let started =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let cancelled =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    host.RegisterHandler(
        { Name = PluginName.create "slow-cmd"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands =
            [ "slow",
              PluginCommand.Request(fun _ctx _args ->
                  async {
                      use! _onCancel = Async.OnCancel(fun () -> cancelled.TrySetResult(()) |> ignore)
                      started.TrySetResult(()) |> ignore
                      // Stands in for a long run: ends only by cancellation.
                      do! Async.Sleep Timeout.Infinite
                      return "finished"
                  }) ]
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }
    )

    let server =
        Async.StartImmediateAsTask(
            IpcServer.serveWith watchdog IpcServer.ConnectionDrainBound pipeName (defaultRpcConfig host) cts
        )

    try
        test <@ IpcServer.acceptsConnection pipeName @>

        let drop, _reply =
            startAbandonableCall pipeName "RunCommand" [| box "slow"; box "" |]

        test <@ started.Task.Wait(HangWaitMs) @>
        test <@ inFlightNames watchdog = [ "RunCommand:slow" ] @>
        test <@ not cancelled.Task.IsCompleted @>

        // The client goes away mid-call.
        drop ()

        test <@ cancelled.Task.Wait(HangWaitMs) @>
        test <@ waitUntilTrue (fun () -> List.isEmpty (inFlightNames watchdog)) HangWaitMs @>
    finally
        cts.Cancel()
        server.Wait(TimeSpan.FromSeconds 5.0) |> ignore
        host.Teardown()

/// Control: work another waiter still depends on is NOT cancelled because one waiter
/// left. Two clients wait on the same daemon-wide completion; dropping one retires
/// only that client's RPC, leaves the shared wait running and the other client's
/// reply owed — and then delivered.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a dropped client does not cancel shared work another client still waits on`` () =
    let pipeName = $"fshw-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use cts = new CancellationTokenSource()
    use watchdog = quietWatchdog ()

    let shared =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let waiters = ref 0

    let config =
        { defaultRpcConfig host with
            WaitForAllTerminal =
                fun _ ->
                    Interlocked.Increment(&waiters.contents) |> ignore
                    shared.Task }

    let server =
        Async.StartImmediateAsTask(IpcServer.serveWith watchdog IpcServer.ConnectionDrainBound pipeName config cts)

    try
        test <@ IpcServer.acceptsConnection pipeName @>
        let dropA, _replyA = startAbandonableCall pipeName "WaitForComplete" [| box 0 |]
        let dropB, replyB = startAbandonableCall pipeName "WaitForComplete" [| box 0 |]

        let bothWaiting =
            waitUntilTrue (fun () -> Volatile.Read(&waiters.contents) = 2) HangWaitMs

        test <@ bothWaiting @>
        test <@ inFlightNames watchdog = [ "WaitForComplete"; "WaitForComplete" ] @>

        dropA ()

        // The server has retired A's RPC — and only A's.
        test <@ waitUntilTrue (fun () -> List.length (inFlightNames watchdog) = 1) HangWaitMs @>
        test <@ not shared.Task.IsCompleted @>
        test <@ not replyB.IsCompleted @>

        shared.TrySetResult(()) |> ignore
        test <@ replyB.Wait(HangWaitMs) @>
        dropB ()
    finally
        cts.Cancel()
        server.Wait(TimeSpan.FromSeconds 5.0) |> ignore
        host.Teardown()

type private E2eMsg =
    | E2eWanted
    | E2eDone

/// End to end: a client asks a plugin for a run over a real pipe and is killed while the
/// run is in flight. The run existed only for that client, so the daemon cancels it —
/// not merely the RPC waiting on it — and the plugin stops being busy.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a dropped client cancels the plugin run it alone asked for`` () =
    let pipeName = $"fshw-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use cts = new CancellationTokenSource()
    use watchdog = quietWatchdog ()

    let started =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let cancelled =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let run =
        PluginWork.cooperativeSafe (
            async {
                use! _onCancel = Async.OnCancel(fun () -> cancelled.TrySetResult(()) |> ignore)
                started.TrySetResult(()) |> ignore
                do! Async.Sleep Timeout.Infinite
                return E2eDone
            }
        )

    host.RegisterHandler(
        { Name = PluginName.create "e2e-leased"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | Custom E2eWanted ->
                        match ctx.RunExclusive "work" run with
                        | Claimed -> ()
                        | SlotBusy -> failwith "the delivered intent holds the key"
                    | _ -> ()

                    return state
                }
          Commands =
            [ "want",
              PluginCommand.Request(fun ctx _args ->
                  async {
                      do! ctx.EnqueueExclusiveIntent "work" None E2eWanted |> Async.AwaitTask
                      // Waits for the run's result, as `run-tests` does.
                      do! Async.Sleep Timeout.Infinite
                      return "finished"
                  }) ]
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }
    )

    let server =
        Async.StartImmediateAsTask(
            IpcServer.serveWith watchdog IpcServer.ConnectionDrainBound pipeName (defaultRpcConfig host) cts
        )

    try
        test <@ IpcServer.acceptsConnection pipeName @>

        let drop, _reply =
            startAbandonableCall pipeName "RunCommand" [| box "want"; box "" |]

        test <@ started.Task.Wait(HangWaitMs) @>

        drop ()

        test <@ cancelled.Task.Wait(HangWaitMs) @>
        test <@ waitUntilTrue (fun () -> List.isEmpty (inFlightNames watchdog)) HangWaitMs @>
        test <@ waitUntilTrue (fun () -> host.GetStatus "e2e-leased" = Some Idle) HangWaitMs @>
    finally
        cts.Cancel()
        server.Wait(TimeSpan.FromSeconds 5.0) |> ignore
        host.Teardown()

/// Every server instance of a name shares one listening socket on Unix, and it closes
/// when the last instance is disposed, dropping any connection still in its backlog
/// (reset on Linux). So a waiting instance must exist even while every acceptor is busy:
/// a client arriving then is served, not queued behind them.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a client is served while every acceptor is busy with an earlier one`` () =
    let suffix = Guid.NewGuid().ToString("N").Substring(0, 8)
    let pipeName = $"fshw-acc-%s{suffix}"
    let release = TaskCompletionSource()
    let opened = ref 0

    let opener: IpcServer.ConnectionOpener =
        fun pipe _ ->
            async {
                if Interlocked.Increment &opened.contents <= 3 then
                    do! release.Task |> Async.AwaitTask
                else
                    pipe.WriteByte 42uy
                    pipe.Flush()

                return None
            }

    use cts = new CancellationTokenSource()

    let server =
        Async.StartImmediateAsTask(IpcServer.serveConnections (TimeSpan.FromSeconds 5.0) pipeName opener cts)

    let connect () =
        let client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut)
        client.Connect 5000
        client

    // As many held connections as the server starts acceptors.
    let held = [ connect (); connect (); connect () ]

    try
        let allHeld =
            waitUntilTrue (fun () -> Volatile.Read &opened.contents = 3) HangWaitMs

        test <@ allHeld @>

        use later = connect ()
        let answer = Array.zeroCreate<byte> 1
        let read = later.ReadAsync(answer, 0, 1)

        let served = read.Wait(HangWaitMs) && read.Result = 1 && answer[0] = 42uy

        test <@ served @>
    finally
        release.TrySetResult() |> ignore

        for client in held do
            client.Dispose()

        cts.Cancel()
        server.Wait(TimeSpan.FromSeconds 10.0) |> ignore

/// AUTOMATION-1481. An acceptor is replaced by the accept loop, which the thread pool can
/// run after every acceptor's connection has been answered and closed. Nothing may close
/// the shared listening socket in that gap: a client arriving then is queued and served
/// once the loop catches up, not reset (Linux) or left with no listener to connect to.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a client is served when every acceptor's connection closed before the loop replaced them`` () =
    let suffix = Guid.NewGuid().ToString("N").Substring(0, 8)
    let pipeName = $"fshw-gap-%s{suffix}"
    let resume = TaskCompletionSource()
    let atReplacement = TaskCompletionSource()

    // The loop is held at its first replacement, as a starved thread pool would hold it.
    let beforeReplacing () =
        async {
            atReplacement.TrySetResult() |> ignore
            do! resume.Task |> Async.AwaitTask
        }

    let opener: IpcServer.ConnectionOpener =
        fun pipe _ ->
            async {
                pipe.WriteByte 42uy
                pipe.Flush()
                return None
            }

    use cts = new CancellationTokenSource()

    let server =
        Async.StartImmediateAsTask(
            IpcServer.serveConnectionsPaced beforeReplacing (TimeSpan.FromSeconds 5.0) pipeName opener cts
        )

    let answered (client: NamedPipeClientStream) =
        let answer = Array.zeroCreate<byte> 1
        let read = client.ReadAsync(answer, 0, 1)
        read.Wait(HangWaitMs) && read.Result = 1 && answer[0] = 42uy

    // The end of the stream after the answer: the server has disposed that connection.
    let closed (client: NamedPipeClientStream) =
        let read = client.ReadAsync(Array.zeroCreate<byte> 1, 0, 1)
        read.Wait(HangWaitMs) && read.Result = 0

    try
        // As many connections as the server starts acceptors, each answered and closed
        // while the loop has replaced none of them.
        for _ in 1..3 do
            use client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut)
            client.Connect 5000
            test <@ answered client && closed client @>

        // A client sees its connection close before the thread pool need have run the loop,
        // so wait for the loop to get there (AUTOMATION-1579).
        test <@ atReplacement.Task.Wait(HangWaitMs) @>

        use later = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut)

        let connected =
            try
                later.Connect 2000
                true
            with :? TimeoutException ->
                false

        resume.TrySetResult() |> ignore
        test <@ connected && answered later @>
    finally
        resume.TrySetResult() |> ignore
        cts.Cancel()
        server.Wait(TimeSpan.FromSeconds 10.0) |> ignore

/// The gate's own RPCs answer while the status writer cannot make progress. A status
/// read that times out reaches the client as a TimeoutException, which the CLI prints
/// as "Could not connect to daemon" for a daemon that is alive and working. The RPCs
/// read the published statuses, so a held writer cannot fail them.
[<Fact(Timeout = 90000)>]
let ``WaitForComplete and GetStatus answer the client while the status writer is held`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let cts = new CancellationTokenSource()

    host.RegisterHandler(
        { Name = PluginName.create "held-plugin"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = []
          Subscriptions = PluginSubscriptions.none
          PrepareCommit = None
          CacheKey = None
          Teardown = None }
    )

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>
    use release = new ManualResetEventSlim(false)
    host.HoldStatusWritesForTest release

    try
        let completed = IpcClient.waitForComplete pipeName 0 |> Async.RunSynchronously
        let status = IpcClient.getStatus pipeName |> Async.RunSynchronously
        test <@ (parseStatuses completed).ContainsKey "held-plugin" @>
        test <@ (parseStatuses status).ContainsKey "held-plugin" @>
    finally
        release.Set()
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

/// The diagnostics reply must read the statuses BEFORE the ledger. A plugin that
/// reports its findings and then goes Completed between a ledger-first reply's two
/// reads is returned as "Completed, 0 errors": a false green. Read status-first, the
/// same interleaving yields "Running" (with or without the findings), which denies a
/// green, and a Completed status is only ever read with its findings behind it.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``diagnostics never read a plugin as Completed without the findings it reported first`` () =
    let mutable status = Running(since = DateTime.UtcNow)
    let mutable findings: string list = []

    let readStatuses () = status

    let readLedger () =
        let seen = findings
        // The plugin runs to completion right after this read: findings, then status.
        findings <- [ "boom" ]
        status <- PluginStatus.completedNow "1 error" TimeSpan.Zero
        seen

    let readStatus, readFindings = readStatusesThenLedger readStatuses readLedger

    let completed =
        match readStatus with
        | Completed _ -> true
        | _ -> false

    test <@ not completed || not readFindings.IsEmpty @>

/// A task cache that records what it was asked to clear, and holds nothing.
type private ClearRecordingCache() =
    let cleared = Collections.Concurrent.ConcurrentQueue<string>()

    member _.Cleared = List.ofSeq cleared

    interface FsHotWatch.TaskCache.ITaskCache with
        member _.TryGet _ _ = None

        member _.Lookup _ _ =
            FsHotWatch.TaskCache.CacheMiss FsHotWatch.TaskCache.CacheMissReason.NoEntryForKey

        member _.Set _ _ _ = ()
        member _.Clear() = cleared.Enqueue "all"
        member _.ClearPlugin plugin = cleared.Enqueue $"plugin %s{plugin}"
        member _.ClearFile file = cleared.Enqueue $"file %s{file}"

        member _.ClearPluginFile plugin file =
            cleared.Enqueue $"plugin-file %s{plugin} %s{file}"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache-clear reaches the host's task cache with each filter`` () =
    let pipeName = $"fshw-test-{Guid.NewGuid():N}"
    let cache = ClearRecordingCache()
    let host = PluginHost(Unchecked.defaultof<_>, "/tmp", taskCache = cache)
    let cts = new CancellationTokenSource()

    let serverTask =
        Async.StartImmediateAsTask(IpcServer.start pipeName (defaultRpcConfig host) cts)

    test <@ IpcServer.acceptsConnection pipeName @>

    try
        let clear filter =
            IpcClient.cacheClear pipeName filter |> Async.RunSynchronously

        let replies =
            [ clear ClearAll
              clear (ClearPlugin "lint")
              clear (ClearFile "/tmp/src/A.fs")
              clear (ClearPluginFile("lint", "/tmp/src/A.fs")) ]

        // A file is cleared under the repo-relative key the cache stores it by.
        let key =
            FsHotWatch.CachePathIdentity.ofPath "/tmp" "/tmp/src/A.fs"
            |> FsHotWatch.CachePathIdentity.toKey

        test <@ replies |> List.forall (fun reply -> reply.Contains "ok") @>

        test <@ cache.Cleared = [ "all"; "plugin lint"; $"file %s{key}"; $"plugin-file lint %s{key}" ] @>
    finally
        cts.Cancel()

        try
            serverTask.Wait(TimeSpan.FromSeconds(3.0)) |> ignore
        with _ ->
            ()

// --- WaitForRest: the reader's wait (`fshw findings`) ---

[<Fact(Timeout = 15000)>]
let ``WaitForRest with no bound answers rest at once from an idle host, without waiting`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let waited = ref false

    let target =
        DaemonRpcTarget(
            { defaultRpcConfig host with
                WaitForRest =
                    fun _ ->
                        waited.Value <- true
                        Task.FromResult(()) }
        )

    test <@ target.WaitForRest(0).Result = "rest" @>
    test <@ not waited.Value @>

[<Fact(Timeout = 15000)>]
let ``WaitForRest answers busy, naming why, when the host is still working at its bound`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let target =
        DaemonRpcTarget(
            { defaultRpcConfig host with
                WaitForRest = fun _ -> Task.FromException<unit>(TimeoutException "still running: analyzers") }
        )

    test <@ target.WaitForRest(50).Result = "busy: still running: analyzers" @>

[<Fact(Timeout = 15000)>]
let ``WaitForRest never waits on the check's verdict wait`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let never = TaskCompletionSource<unit>()

    let target =
        DaemonRpcTarget(
            { defaultRpcConfig host with
                WaitForAllTerminal = fun _ -> never.Task }
        )

    test <@ target.WaitForRest(1000).Result = "rest" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``status carries the daemon's publication counts, and a reply without them reads as none`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let counts: FsHotWatch.ProjectModel.Publications = { Accepted = 7L; Refused = 2L }

    let target =
        DaemonRpcTarget(
            { defaultRpcConfig host with
                GetPublications = fun () -> counts }
        )

    test <@ FsHotWatch.Cli.IpcParsing.publicationsOf (target.GetDiagnostics "") = Some counts @>
    // An older daemon sends none; a count that cannot be read is not a zero.
    test <@ FsHotWatch.Cli.IpcParsing.publicationsOf """{"count":0}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.publicationsOf """{"publications":{"accepted":"7","refused":2}}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.publicationsOf """{"publications":null}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.publicationsOf """{"publications":{"accepted":-1,"refused":2}}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.publicationsOf """{"publications":{"accepted":1,"refused":-1}}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.publicationsOf "not json" = None @>

    test
        <@
            FsHotWatch.Cli.IpcOutput.publicationsLine counts = "publications: 7 accepted, 2 refused as stale (a newer project model superseded the work)"
        @>

// AUTOMATION-681 slice 4 (ADR-046): `status` names the session's epoch and manifest.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``status carries the daemon's snapshot epoch, and a reply without one reads as none`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let snapshot: FsHotWatch.SnapshotEpoch.SnapshotStatus =
        { Epoch = FsHotWatch.SnapshotEpoch.SnapshotEpoch 4L
          Manifest = "0123456789abcdef"
          Refused = 3L }

    let target =
        DaemonRpcTarget(
            { defaultRpcConfig host with
                GetSnapshot = fun () -> snapshot }
        )

    test <@ FsHotWatch.Cli.IpcParsing.snapshotOf (target.GetDiagnostics "") = Some snapshot @>
    test <@ FsHotWatch.Cli.IpcParsing.snapshotOf """{"count":0}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.snapshotOf """{"snapshot":{"epoch":1}}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.snapshotOf "not json" = None @>

    test
        <@
            FsHotWatch.Cli.IpcOutput.snapshotLine snapshot = "snapshot: epoch 4 (manifest 0123456789ab), 3 stale publication(s) refused (they checked bytes a later save replaced)"
        @>

// AUTOMATION-1705: `status` says when a daemon waits for a client after a VCS operation.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``status carries the daemon's VCS gate, and a reply without one reads as none`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let waiting =
        FsHotWatch.VcsQuiet.Notice.Waiting("jj op aaaaaaaaaaaa", "jj op bbbbbbbbbbbb", 2)

    let target =
        DaemonRpcTarget(
            { defaultRpcConfig host with
                GetVcs = fun () -> waiting }
        )

    test <@ FsHotWatch.Cli.IpcParsing.vcsOf (target.GetDiagnostics "") = Some waiting @>
    test <@ FsHotWatch.Cli.IpcParsing.vcsOf """{"count":0}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.vcsOf """{"vcs":{"state":"waiting"}}""" = None @>
    test <@ FsHotWatch.Cli.IpcParsing.vcsOf "not json" = None @>

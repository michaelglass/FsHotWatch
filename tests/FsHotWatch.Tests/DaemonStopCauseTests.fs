/// A stopping daemon logs one line naming what stopped it (AUTOMATION-1675). Before,
/// "Daemon stopped." read the same for every cause, so nobody could tell who stopped a
/// measurement daemon three times in one afternoon.
module FsHotWatch.Tests.DaemonStopCauseTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Cli.Program
open FsHotWatch.Daemon
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.Tests.TestHelpers

/// A null checker is fine: these daemons never compile anything.
let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

/// Serve a daemon over IPC in `tmpDir`, stop it with `stop` once it is ready, and return
/// every line it logged up to the end of its run.
let private stoppedDaemonLog
    (tmpDir: string)
    (stop: Daemon -> string -> CancellationTokenSource -> unit)
    : string list =
    Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
    let logged = ConcurrentQueue<string>()

    use _sink =
        Logging.installSink
            { Write = logged.Enqueue
              Level = Logging.LogLevel.Info
              File = None }

    use cts = new CancellationTokenSource()
    let pipeName = $"fshw-{Guid.NewGuid():N}"
    let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
    let run = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
    test <@ daemon.Ready.Wait(HangWait) @>
    stop daemon pipeName cts

    let ended =
        try
            run.Wait(HangWait)
        with :? AggregateException ->
            run.IsCompleted

    test <@ ended @>
    List.ofSeq logged

let private causeLines (logged: string list) =
    logged |> List.filter (fun line -> line.Contains "stop cause:")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon stopped over the Shutdown RPC logs the client's command, pid and cwd`` () =
    withTempDir "stop-rpc" (fun tmpDir ->
        let client: DaemonStop.StopClient =
            { Command = "fshw stop"
              Pid = Environment.ProcessId
              Cwd = tmpDir }

        let logged =
            stoppedDaemonLog tmpDir (fun _ pipeName _ ->
                Ipc.IpcClient.shutdownAs pipeName client |> Async.RunSynchronously |> ignore)

        let expected =
            $"stop cause: Shutdown RPC from pid=%d{Environment.ProcessId} cwd=%s{tmpDir} command=fshw stop"

        test <@ causeLines logged |> List.map (fun line -> line.EndsWith expected) = [ true ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an older CLI's bare Shutdown still stops the daemon, logged as a client that did not describe itself`` () =
    withTempDir "stop-bare" (fun tmpDir ->
        let logged =
            stoppedDaemonLog tmpDir (fun _ pipeName _ ->
                // What every CLI before AUTOMATION-1675 sends: the method, no arguments.
                use pipe =
                    new Pipes.NamedPipeClientStream(
                        ".",
                        pipeName,
                        Pipes.PipeDirection.InOut,
                        Pipes.PipeOptions.Asynchronous
                    )

                pipe.Connect(HangWaitMs)

                use rpc =
                    new StreamJsonRpc.JsonRpc(new StreamJsonRpc.HeaderDelimitedMessageHandler(pipe))

                rpc.StartListening()
                let reply = rpc.InvokeAsync<string>("Shutdown", [||]).Result
                test <@ reply = "shutting down" @>)

        test
            <@
                causeLines logged
                |> List.map (fun line ->
                    line.EndsWith
                        "stop cause: Shutdown RPC from a client that did not describe itself (an fshw CLI older than this daemon, or IpcClient.shutdown / releaseIfSole)") = [ true ]
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon stopped by SIGTERM through the signal handler logs the signal`` () =
    withTempDir "stop-signal" (fun tmpDir ->
        let logged =
            stoppedDaemonLog tmpDir (fun daemon _ cts ->
                // The handler's seam, wired as the daemon's `installDaemonSignalHandlers` is.
                onDaemonSignal
                    (RunSignal())
                    (fun () -> [ daemon.ProcessRegistry ])
                    (fun cause -> daemon.Stop(cause, cts))
                    DaemonStop.SigTerm)

        test
            <@
                causeLines logged
                |> List.map (fun line -> line.EndsWith "stop cause: signal SIGTERM") = [ true ]
            @>)

/// The first cause wins: a daemon already stopping for one reason does not log a later one.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a stop record keeps the first cause and cancels on every request`` () =
    let record = DaemonStop.StopRecord()
    use first = new CancellationTokenSource()
    use second = new CancellationTokenSource()
    test <@ record.Cause = DaemonStop.Cancelled @>
    record.Request(DaemonStop.IdleExit DaemonStop.IdleExitWindow.Full, first)
    record.Request(DaemonStop.ConfigChanged, second)
    test <@ record.Cause = DaemonStop.IdleExit DaemonStop.IdleExitWindow.Full @>
    test <@ first.IsCancellationRequested && second.IsCancellationRequested @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every stop cause has its own line`` () =
    let described: DaemonStop.StopClient =
        { Command = "fshw test-rerun"
          Pid = 7
          Cwd = "/w" }

    let lines =
        [ DaemonStop.RpcStop
              { Rpc = DaemonStop.ReleaseIfSole
                Caller = DaemonStop.Described described }
          DaemonStop.Signal DaemonStop.SigInt
          DaemonStop.Signal DaemonStop.SigHup
          DaemonStop.ConfigChanged
          DaemonStop.IdleExit DaemonStop.IdleExitWindow.Full
          DaemonStop.IdleExit(
              DaemonStop.IdleExitWindow.PressureShortened (DaemonStop.PressureShortening.tryCreate 30 2).Value
          )
          DaemonStop.RootVanished
          DaemonStop.Wedged "daemon was wedged on 'build'"
          DaemonStop.MemoryCap
              { Footprint = 109521666048L
                Heap = 21474836480L
                Committed = 21474836480L
                MemoryCap = 34359738368L }
          DaemonStop.InProcessCaller
          DaemonStop.Cancelled ]
        |> List.map DaemonStop.line

    test <@ lines.Head = "stop cause: ReleaseIfSole RPC from pid=7 cwd=/w command=fshw test-rerun" @>
    test <@ lines |> List.distinct |> List.length = lines.Length @>

/// Each handled signal registers for its own POSIX signal and exits as its default
/// action would: 128 + the signal's number.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``each daemon signal maps to its POSIX signal, name and exit code`` () =
    let mapped =
        [ DaemonStop.SigInt; DaemonStop.SigTerm; DaemonStop.SigHup ]
        |> List.map (fun s ->
            DaemonStop.DaemonSignal.posix s, DaemonStop.DaemonSignal.name s, DaemonStop.DaemonSignal.exitCode s)

    test
        <@
            mapped = [ Runtime.InteropServices.PosixSignal.SIGINT, "SIGINT", 130
                       Runtime.InteropServices.PosixSignal.SIGTERM, "SIGTERM", 143
                       Runtime.InteropServices.PosixSignal.SIGHUP, "SIGHUP", 129 ]
        @>

/// The stop RPCs of a daemon from before AUTOMATION-1675: no overload takes a description.
type OldDaemonTarget(accepted: ConcurrentQueue<string>) =
    member _.Shutdown() : string =
        accepted.Enqueue "Shutdown"
        "shutting down"

/// A new CLI against a daemon from before AUTOMATION-1675: that daemon has no overload
/// taking a description and answers that the method is missing, so the stop is asked
/// again bare rather than failing. One JSON-RPC connection in process, over two
/// anonymous pipes: the refusal is the real `RemoteMethodNotFoundException`, with no
/// pipe name or reconnect for a loaded box to race.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a described stop falls back to the bare call when the daemon lacks the overload`` () =
    let accepted = ConcurrentQueue<string>()
    use toDaemon = new Pipes.AnonymousPipeServerStream(Pipes.PipeDirection.Out)
    use fromDaemon = new Pipes.AnonymousPipeServerStream(Pipes.PipeDirection.In)

    use daemonIn =
        new Pipes.AnonymousPipeClientStream(Pipes.PipeDirection.In, toDaemon.ClientSafePipeHandle)

    use daemonOut =
        new Pipes.AnonymousPipeClientStream(Pipes.PipeDirection.Out, fromDaemon.ClientSafePipeHandle)

    use daemon =
        new StreamJsonRpc.JsonRpc(
            new StreamJsonRpc.HeaderDelimitedMessageHandler(daemonOut, daemonIn),
            OldDaemonTarget accepted
        )

    use cli =
        new StreamJsonRpc.JsonRpc(new StreamJsonRpc.HeaderDelimitedMessageHandler(toDaemon, fromDaemon))

    daemon.StartListening()
    cli.StartListening()

    let sent = ConcurrentQueue<int>()

    let invokeShutdown (args: obj array) =
        sent.Enqueue args.Length
        cli.InvokeAsync<string>("Shutdown", args) |> Async.AwaitTask

    let client = DaemonStop.StopClient.current ()

    let reply =
        Ipc.IpcClient.invokeDescribed invokeShutdown client |> Async.RunSynchronously

    test <@ reply = "shutting down" @>
    test <@ List.ofSeq sent = [ 3; 0 ] @>
    test <@ List.ofSeq accepted = [ "Shutdown" ] @>
    // The cwd is not compared: these tests run beside ones that move the process.
    test <@ client.Pid = Environment.ProcessId @>

/// FSHW-128: a daemon that stopped itself over a wedged plugin left an interruption record
/// that called it "a requested stop", so the gate log of the check it killed named no
/// wedge, and the hang behind it could not be traced. Its record, the check's reason and
/// the next daemon's start cause now all say it wedged, and on which plugin.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon whose plugin never completes stops itself, and every record of the stop names the wedge`` () =
    withTempDir "stop-wedged" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        use release = new ManualResetEventSlim(false)

        let options =
            { oneShotDaemonOptions with
                WedgeMonitor =
                    { Bound = TimeSpan.FromSeconds 1.0
                      Every = TimeSpan.FromMilliseconds 100.0 } }

        let daemon = Daemon.createWith nullChecker tmpDir options

        daemon.RegisterHandler
            { Name = PluginName.create "wedger"
              Init = ()
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | BuildCompleted _ ->
                            ctx.ReportStatus(Running(since = DateTime.UtcNow))
                            // Never completes until the test lets it go.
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
        let pipeName = $"fshw-{Guid.NewGuid():N}"
        let checkBegan = DateTime.UtcNow.AddSeconds -1.0
        let run = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))

        try
            test <@ daemon.Ready.Wait(HangWait) @>
            daemon.Host.EmitBuildCompleted(BuildSucceeded)

            let ended =
                try
                    run.Wait(HangWait)
                with :? AggregateException ->
                    run.IsCompleted

            test <@ ended @>
        finally
            release.Set()

        match FsHotWatch.Interruption.tryRead tmpDir with
        | Some record ->
            test <@ record.InFlight |> List.contains "wedger" @>

            match record.Plugins with
            | FsHotWatch.Interruption.RunningSince started -> test <@ started >= checkBegan && started <= record.At @>
            | other -> failwith $"the wedged plugin was running, but the record says %A{other}"

            match record.Cause with
            | FsHotWatch.Interruption.Stopped(DaemonStop.Wedged recovery) ->
                test <@ recovery.Contains "wedged on 'wedger'" @>
            | other -> failwith $"the record must name the wedge, not %A{other}"
        | None -> failwith "a wedge self-stop that killed work must leave a record"

        let reason = endedWithoutVerdictReason checkBegan tmpDir
        test <@ reason.Contains "wedged on 'wedger'" @>
        test <@ reason.Contains "WEDGED: started" @>
        test <@ not (reason.Contains "requested stop") @>

        test
            <@
                fst (DaemonLifecycle.start tmpDir 9 true) = DaemonLifecycle.StartCause.After
                    DaemonLifecycle.ExitReason.Wedged
            @>)

/// FSHW-129: a daemon RPC that ends cancelled says which call it was and why, in the
/// daemon's log and in the error its client gets. StreamJsonRpc answers a call that ends in
/// an `OperationCanceledException` with a bare "cancelled", so a client used to see only
/// `TaskCanceledException: A task was canceled.` and the log nothing.
module FsHotWatch.Tests.RpcCancellationTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Ipc
open FsHotWatch.PluginHost
open FsHotWatch.Tests.TestHelpers

/// A null checker is fine: this daemon never compiles anything.
let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

let private capturedLog () =
    let lines = ConcurrentQueue<string>()

    let sink =
        Logging.installSink
            { Write = lines.Enqueue
              Level = Logging.LogLevel.Debug
              File = None }

    lines, sink

let private cancelledLines (lines: ConcurrentQueue<string>) =
    lines |> Seq.filter (fun line -> line.Contains "was cancelled") |> List.ofSeq

/// Serve `config` on a real pipe, make `call`, and return what the client got with the
/// daemon's log lines about cancelled calls.
let private callServed (config: DaemonRpcConfig -> DaemonRpcConfig) (call: string -> Async<string>) =
    let lines, sink = capturedLog ()
    use _sink = sink
    let pipeName = $"fshw-{Guid.NewGuid():N}"
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    use cts = new CancellationTokenSource()

    let server =
        Async.StartImmediateAsTask(IpcServer.start pipeName (config (IpcTests.defaultRpcConfig host)) cts)

    try
        let answer = call pipeName |> Async.Catch |> Async.RunSynchronously
        answer, cancelledLines lines
    finally
        cts.Cancel()
        server.Wait HangWait |> ignore
        host.Teardown()

/// The message the client's error carries.
let private errorOf (answer: Choice<string, exn>) : string =
    match answer with
    | Choice1Of2 reply -> failwith $"expected the call to end cancelled, but it replied: %s{reply}"
    | Choice2Of2 ex -> ex.GetBaseException().Message

let private cancelledWait: DaemonRpcConfig -> DaemonRpcConfig =
    fun config ->
        { config with
            WaitForScanGeneration = fun _ -> Task.FromCanceled<unit>(CancellationToken true) }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cancelled RPC names its call and why, to its client and in the log`` () =
    let answer, logged =
        callServed cancelledWait (fun pipe -> IpcClient.waitForScan pipe 0L)

    let error = errorOf answer
    test <@ error.StartsWith "WaitForScan was cancelled: " @>
    test <@ error.Contains "A task was canceled." @>
    test <@ logged |> List.map (fun line -> line.Contains error) = [ true ] @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an RPC cut off by the daemon stopping names the stop's cause`` () =
    let stopping config =
        { cancelledWait config with
            Stopping = fun () -> Some DaemonStop.RootVanished }

    let answer, logged = callServed stopping (fun pipe -> IpcClient.waitForScan pipe 0L)

    let expected =
        "WaitForScan was cancelled: daemon shutting down (the repository root vanished)"

    test <@ errorOf answer = expected @>
    test <@ logged |> List.map (fun line -> line.Contains expected) = [ true ] @>
    // What turns this into a check's "the daemon stopped" verdict, not a crash.
    test <@ FsHotWatch.Cli.IpcOutput.isDaemonShutdownDuringWait (exn (errorOf answer)) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a completed RPC reports no cancellation, to its client or in the log`` () =
    let answer, logged = callServed id (fun pipe -> IpcClient.waitForScan pipe 0L)
    test <@ answer = Choice1Of2 "idle" @>
    test <@ List.isEmpty logged @>

/// `Scan` answers inline, outside the seam the waits go through.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cancelled scan request names its call and why`` () =
    let refused config =
        { config with
            RequestScan = fun _ -> raise (OperationCanceledException "the scan was withdrawn") }

    let answer, logged = callServed refused IpcClient.scan
    test <@ (errorOf answer).StartsWith "Scan was cancelled: " @>
    test <@ (errorOf answer).Contains "the scan was withdrawn" @>
    test <@ logged.Length = 1 @>

/// The client asked for `TriggerBuild`; the wait inside it is what was cancelled.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an RPC whose inner wait is cancelled names both`` () =
    let config config =
        { config with
            WaitForAllTerminal = fun _ -> Task.FromCanceled<unit>(CancellationToken true) }

    let answer, _ = callServed config IpcClient.triggerBuild
    test <@ (errorOf answer).StartsWith "TriggerBuild was cancelled: WaitForComplete was cancelled: " @>

/// Nobody is left to read the reply, so the log is the only record.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an RPC whose client has gone is logged as cancelled for that`` () =
    let lines, sink = capturedLog ()
    use _sink = sink
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let config =
        { IpcTests.defaultRpcConfig host with
            WaitForScanGeneration = fun _ -> TaskCompletionSource<unit>().Task }

    use gone = new CancellationTokenSource()
    let target = DaemonRpcTarget(config, disconnected = gone.Token)
    let call = target.WaitForScan 0L
    gone.Cancel()
    let ended = (call :> Task).ContinueWith(fun (_: Task) -> ()).Wait HangWait
    test <@ ended @>

    test
        <@
            cancelledLines lines
            |> List.map (fun line -> line.Contains "WaitForScan was cancelled: its client disconnected") = [ true ]
        @>

/// A daemon whose `GetStatus` ends in a cancellation it does not name, as a daemon from
/// before FSHW-129 answers any cancelled call.
type UnnamedCancelTarget() =
    member _.GetStatus() : string =
        raise (OperationCanceledException "dropped by the wire")

/// The client names the call itself when the daemon's answer does not.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cancelled answer that names nothing is named by the client`` () =
    let pipeName = $"fshw-{Guid.NewGuid():N}"
    use cts = new CancellationTokenSource()

    let opener: IpcServer.ConnectionOpener =
        fun _ _ ->
            async.Return(
                Some
                    { IpcServer.Served.Target = box (UnnamedCancelTarget())
                      Context = None }
            )

    let server =
        Async.StartImmediateAsTask(IpcServer.serveConnections (TimeSpan.FromSeconds 5.0) pipeName opener cts)

    try
        let answer = IpcClient.getStatus pipeName |> Async.Catch |> Async.RunSynchronously

        match answer with
        | Choice1Of2 reply -> failwith $"expected the call to end cancelled, but it replied: %s{reply}"
        | Choice2Of2 ex ->
            test <@ (string ex).Contains "GetStatus was cancelled, and the daemon gave no reason" @>
            test <@ ex.GetBaseException().InnerException :? OperationCanceledException @>
    finally
        cts.Cancel()
        server.Wait HangWait |> ignore

/// The daemon's own wiring: a real daemon that stops under a waiting client.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon that stops itself mid-wait tells the waiting client its stop cause`` () =
    withTempDir "rpc-cancelled" (fun dir ->
        let lines, sink = capturedLog ()
        use _sink = sink
        let pipeName = $"fshw-{Guid.NewGuid():N}"
        use cts = new CancellationTokenSource()

        let daemon =
            FsHotWatch.Daemon.Daemon.createWith nullChecker dir oneShotDaemonOptions

        let run = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        test <@ daemon.Ready.Wait HangWait @>

        // A wait that arrives while the startup scan is unsettled is bound to that scan and
        // answered by it, whatever generation it asks for (`ScanSignal`).
        test <@ daemon.StartupScanSettled.Wait HangWait @>

        // A generation no scan reaches: only the stop can end this wait.
        let waiting =
            IpcClient.waitForScan pipeName Int64.MaxValue
            |> Async.Catch
            |> Async.StartAsTask

        // Stop only once the daemon has taken the call, or the stop could beat it to the pipe.
        test <@ waitUntilTrue (fun () -> lines |> Seq.exists (fun line -> line.Contains "WaitForScan(")) HangWaitMs @>

        daemon.Stop(DaemonStop.RootVanished, cts)
        test <@ waiting.Wait HangWait @>
        let stopped = run.ContinueWith(fun (_: Task) -> ()).Wait HangWait
        test <@ stopped @>

        let expected =
            "WaitForScan was cancelled: daemon shutting down (the repository root vanished)"

        test <@ errorOf waiting.Result = expected @>
        test <@ cancelledLines lines |> List.exists (fun line -> line.Contains expected) @>)

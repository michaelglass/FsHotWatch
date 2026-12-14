/// FSHW-1: a cold-start run record names why the daemon started. Each cause is written
/// through the exit path that produces it: the daemon's own stop (a Shutdown RPC, the
/// idle-exit tick, a signal), the CLI's config-hash restart, and a kill that leaves the
/// daemon no chance to say anything.
module FsHotWatch.Tests.DaemonStartCauseTests

open System
open System.IO
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Cli.Program
open FsHotWatch.Daemon
open FsHotWatch.DaemonLifecycle
open FsHotWatch.RunRecords
open FsHotWatch.Tests.TestHelpers

/// A null checker is fine: these daemons never compile anything.
let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

/// A daemon served over IPC in a root, until stopped.
type private Served =
    { Daemon: Daemon
      Pipe: string
      Cts: CancellationTokenSource
      Run: Tasks.Task }

let private serve (root: string) : Served =
    Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
    let cts = new CancellationTokenSource()
    let pipe = $"fshw-{Guid.NewGuid():N}"
    let daemon = Daemon.createWith nullChecker root oneShotDaemonOptions
    let run = Async.StartAsTask(daemon.RunWithIpc(pipe, cts)) :> Tasks.Task
    test <@ daemon.Ready.Wait(HangWait) @>

    { Daemon = daemon
      Pipe = pipe
      Cts = cts
      Run = run }

/// Wait for a served daemon's run to end, however it was stopped.
let private ended (served: Served) : unit =
    let finished =
        try
            served.Run.Wait(HangWait)
        with :? AggregateException ->
            served.Run.IsCompleted

    test <@ finished @>
    served.Cts.Dispose()

/// The causes of the cold-start records in `root`, oldest first.
let private coldCauses (root: string) : StartCause list =
    RunRecords.read (RunRecords.recordPath root)
    |> List.choose (fun record ->
        match record with
        | RunRecord.Finished { Trigger = Trigger.ColdStart cause } -> Some cause
        | RunRecord.Finished _
        | RunRecord.Killed _ -> None)

/// The cause of the `n`th cold start in `root` (1-based), once its scan has recorded it.
let private nthColdCause (root: string) (n: int) : StartCause =
    waitUntilOr $"cold start %d{n} to be recorded" (fun () -> (coldCauses root).Length >= n) HangWaitMs
    (coldCauses root)[n - 1]

/// Serve a daemon in `root`, wait for its cold start to be recorded, stop it with `stop`,
/// then serve the next one and return the cause its cold start names.
let private causeAfter (root: string) (stop: Served -> unit) : StartCause =
    let first = serve root
    nthColdCause root 1 |> ignore
    stop first
    ended first
    let second = serve root
    let cause = nthColdCause root 2
    second.Daemon.Stop(DaemonStop.InProcessCaller, second.Cts)
    ended second
    cause

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon in a fresh .fshw names a first start`` () =
    withTempDir "start-fresh" (fun root ->
        let served = serve root
        let cause = nthColdCause root 1
        served.Daemon.Stop(DaemonStop.InProcessCaller, served.Cts)
        ended served
        test <@ cause = StartCause.FirstStart @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``after fshw stop the next cold start names a stop on request`` () =
    withTempDir "start-after-stop" (fun root ->
        let cause =
            causeAfter root (fun served ->
                // What `fshw stop` sends (`defaultIpcOps.Shutdown`).
                defaultIpcOps.Shutdown served.Pipe |> Async.RunSynchronously |> ignore)

        test <@ cause = StartCause.After ExitReason.StopRequested @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``after an idle exit the next cold start names the idle exit`` () =
    withTempDir "start-after-idle" (fun root ->
        let cause =
            causeAfter root (fun served ->
                // The idle-exit tick, idle past its window, firing the daemon's shutdown as
                // `RunWith` wires it.
                let window = (IdleExit.PositiveMinutes.tryCreate 1).Value
                let now = DateTime.UtcNow

                let deps: IdleExit.IdleExitDeps =
                    { Window = IdleExit.IdleWindow.Fixed window
                      RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "unused by a fixed window"
                      Source = IdleExit.ThresholdSource.Auto
                      PressureFloorMin = None
                      Pressure = fun () -> IdleExit.PressureReading.KernelLevel 1
                      Now = fun () -> now
                      Inhibitors = fun () -> []
                      LastActivityAt = fun () -> now.AddMinutes -2.0
                      Shutdown = fun () -> served.Daemon.Stop(DaemonStop.IdleExit, served.Cts)
                      Log = ignore }

                test <@ IdleExit.runTick deps (IdleExit.FireLatch.create ()) = IdleExit.TickOutcome.Fired @>)

        test <@ cause = StartCause.After ExitReason.IdleExit @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``after a config-hash restart the next cold start names the config change`` () =
    withTempDir "start-after-config" (fun root ->
        let cause =
            causeAfter root (fun served ->
                // `ensureDaemon`'s restart of a daemon whose config hash is stale: its reason
                // is left before the plain Shutdown it sends.
                stopForRestart
                    defaultFileOps
                    defaultProcessOps
                    defaultIpcOps
                    root
                    served.Pipe
                    RestartConfigChanged
                    ExitReason.ConfigChanged)

        test <@ cause = StartCause.After ExitReason.ConfigChanged @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``after a SIGTERM the next cold start names the signal`` () =
    withTempDir "start-after-signal" (fun root ->
        let cause =
            causeAfter root (fun served ->
                onDaemonSignal
                    (RunSignal())
                    (fun () -> [ served.Daemon.ProcessRegistry ])
                    (fun stopCause -> served.Daemon.Stop(stopCause, served.Cts))
                    DaemonStop.SigTerm)

        test <@ cause = StartCause.After(ExitReason.Signalled DaemonStop.SigTerm) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon killed while serving leaves no reason, and the next cold start names a crash or kill`` () =
    withTempDir "start-after-kill" (fun root ->
        let live = Path.Combine(root, "live")
        let killed = Path.Combine(root, "killed")
        let served = serve live
        nthColdCause live 1 |> ignore

        // SIGKILL runs nothing: what is on disk while the daemon serves is what it leaves.
        // The next daemon reads two files of it: the lifecycle file and the run records.
        Directory.CreateDirectory(FsHwPaths.root killed) |> ignore
        File.Copy(DaemonLifecycle.path live, DaemonLifecycle.path killed)
        File.Copy(RunRecords.recordPath live, RunRecords.recordPath killed)
        served.Daemon.Stop(DaemonStop.InProcessCaller, served.Cts)
        ended served

        let next = serve killed
        let cause = nthColdCause killed 2
        next.Daemon.Stop(DaemonStop.InProcessCaller, next.Cts)
        ended next
        test <@ cause = StartCause.CrashOrKill @>)

[<Fact>]
let ``a stale lifecycle file with no reason, or one that cannot be read, reads as a crash or kill`` () =
    test <@ causeOf (Ok(Some(Mark.Running 42))) true = StartCause.CrashOrKill @>
    test <@ causeOf (Error "torn") false = StartCause.CrashOrKill @>
    test <@ causeOf (Ok None) false = StartCause.FirstStart @>
    test <@ causeOf (Ok None) true = StartCause.Unrecorded @>

[<Fact>]
let ``a reason already left is kept by the daemon that leaves after it`` () =
    withTempDir "leave-keeps" (fun root ->
        let cause, marked = start root 7 false
        test <@ cause = StartCause.FirstStart && marked = Ok() @>
        test <@ leave root ExitReason.BinaryChanged = Ok() @>
        test <@ leave root ExitReason.StopRequested = Ok() @>
        test <@ fst (start root 8 true) = StartCause.After ExitReason.BinaryChanged @>)

[<Fact>]
let ``every stop cause leaves its own reason`` () =
    let client: DaemonStop.StopClient =
        { Command = "fshw stop"
          Pid = 1
          Cwd = "/w" }

    let pairs =
        [ DaemonStop.RpcStop
              { Rpc = DaemonStop.Shutdown
                Caller = DaemonStop.Described client },
          ExitReason.StopRequested
          DaemonStop.InProcessCaller, ExitReason.StopRequested
          DaemonStop.Signal DaemonStop.SigHup, ExitReason.Signalled DaemonStop.SigHup
          DaemonStop.ConfigChanged, ExitReason.ConfigChanged
          DaemonStop.IdleExit, ExitReason.IdleExit
          DaemonStop.RootVanished, ExitReason.RootVanished
          DaemonStop.Wedged, ExitReason.Wedged
          DaemonStop.Cancelled, ExitReason.Cancelled ]

    for cause, reason in pairs do
        test <@ ExitReason.ofStopCause cause = reason @>

let private coldStart (cause: StartCause) : FinishedRun =
    let at = DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc)
    scanRun "c1" "/repo" "box" (ScanTrigger.Cold cause) at (at.AddSeconds 30.0) 0 0

[<Fact>]
let ``every start cause reads back from its record`` () =
    let causes =
        [ StartCause.FirstStart
          StartCause.Unrecorded
          StartCause.CrashOrKill
          StartCause.NoDaemon
          StartCause.After ExitReason.IdleExit
          StartCause.After ExitReason.ConfigChanged
          StartCause.After ExitReason.BinaryChanged
          StartCause.After ExitReason.StopRequested
          StartCause.After(ExitReason.Signalled DaemonStop.SigInt)
          StartCause.After ExitReason.Wedged
          StartCause.After ExitReason.RootVanished
          StartCause.After ExitReason.Cancelled ]

    for cause in causes do
        let record = RunRecord.Finished(coldStart cause)
        test <@ tryParseLine (toJsonLine record) = Some record @>

[<Fact>]
let ``a cold-start record names its cause, and a warm record carries none`` () =
    let at = DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc)

    let coldRecord =
        RunRecord.Finished(coldStart (StartCause.After ExitReason.IdleExit))

    let cold = System.Text.Json.Nodes.JsonNode.Parse(toJsonLine coldRecord)

    test <@ cold["trigger"].GetValue<string>() = "cold-start" @>
    let causeNode = cold["startCause"]
    test <@ causeNode["kind"].GetValue<string>() = "idle-exit" @>

    let forced =
        System.Text.Json.Nodes.JsonNode.Parse(
            toJsonLine (RunRecord.Finished(scanRun "f1" "/repo" "box" ScanTrigger.Forced at (at.AddSeconds 5.0) 0 0))
        )

    let edit =
        System.Text.Json.Nodes.JsonNode.Parse(
            toJsonLine (
                RunRecord.Finished(editRun "e1" "/repo" "box" "build" at (at.AddSeconds 5.0) Events.CompletedRun [])
            )
        )

    test <@ isNull forced["startCause"] && isNull edit["startCause"] @>

[<Fact>]
let ``a cold-start record written before FSHW-1 reads back as unrecorded`` () =
    let line =
        toJsonLine (RunRecord.Finished(coldStart StartCause.FirstStart))
        |> System.Text.Json.Nodes.JsonNode.Parse
        |> fun node ->
            node.AsObject().Remove "startCause" |> ignore
            node.ToJsonString()

    test
        <@
            match tryParseLine line with
            | Some(RunRecord.Finished { Trigger = Trigger.ColdStart StartCause.Unrecorded }) -> true
            | _ -> false
        @>

[<Fact>]
let ``a caller cannot name its run a cold start`` () =
    test <@ Trigger.tryParse "cold-start" = None @>

/// The cause a daemon starting over a lifecycle file holding `text` reads.
let private causeOver (text: string) : StartCause =
    withTempDir "lifecycle-unreadable" (fun root ->
        Directory.CreateDirectory(FsHwPaths.root root) |> ignore
        File.WriteAllText(DaemonLifecycle.path root, text)
        fst (start root 9 true))

[<Fact>]
let ``a lifecycle file this build cannot read means the daemon before left no reason`` () =
    let unreadable =
        [ "not json"
          "null"
          """{"schema":"fshw-lifecycle-v0","state":"running","pid":1}"""
          """{"schema":"fshw-lifecycle-v1","state":"paused"}"""
          """{"schema":"fshw-lifecycle-v1","state":"left","reason":"moved-away"}"""
          """{"schema":"fshw-lifecycle-v1","state":"left","reason":"signal"}"""
          """{"schema":"fshw-lifecycle-v1","state":"left","reason":"signal","signal":"SIGUSR1"}""" ]

    for text in unreadable do
        test <@ causeOver text = StartCause.CrashOrKill @>

    test
        <@
            causeOver """{"schema":"fshw-lifecycle-v1","state":"left","reason":"signal","signal":"SIGHUP"}""" = StartCause
                .After(ExitReason.Signalled DaemonStop.SigHup)
        @>

[<Fact>]
let ``a lifecycle file that cannot be written is reported, not thrown`` () =
    withTempDir "lifecycle-unwritable" (fun root ->
        // `.fshw` is a file here, so nothing can be written under it.
        File.WriteAllText(FsHwPaths.root root, "")
        let cause, marked = start root 9 false
        test <@ cause = StartCause.FirstStart @>
        test <@ Result.isError marked @>
        test <@ Result.isError (leave root ExitReason.IdleExit) @>)

[<Fact>]
let ``a record naming a start cause this build does not know is dropped whole`` () =
    let line =
        toJsonLine (RunRecord.Finished(coldStart StartCause.FirstStart))
        |> fun text -> text.Replace("\"first-start\"", "\"teleported\"")

    test <@ tryParseLine line = None @>

[<Fact>]
let ``a daemon leaving over a lifecycle file it cannot read writes its reason`` () =
    withTempDir "lifecycle-leave-torn" (fun root ->
        Directory.CreateDirectory(FsHwPaths.root root) |> ignore
        File.WriteAllText(DaemonLifecycle.path root, "{\"sche")
        test <@ leave root ExitReason.Wedged = Ok() @>
        test <@ fst (start root 9 true) = StartCause.After ExitReason.Wedged @>)

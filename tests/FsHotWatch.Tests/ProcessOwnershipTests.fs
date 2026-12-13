// Child processes are owned by the operation that spawned them.
//
// Every test here starts real children, so every test reaps what it started in a
// `finally`, through a handle it acquired itself while the child was positively alive.
// None of them resolves a historical pid during cleanup. The registry diagnostics these
// tests provoke are logged, so the class shares the serialized logging collection.
[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.LogGlobalCollectionName)>]
module FsHotWatch.Tests.ProcessOwnershipTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open FsHotWatch
open FsHotWatch.ProcessHelper
open FsHotWatch.Tests.TestHelpers

/// Reap a fixture-owned handle and wait for positive evidence that it is gone.
let private reap (child: Process) =
    try
        try
            if not child.HasExited then
                child.Kill(entireProcessTree = true)
        with :? InvalidOperationException ->
            ()

        Assert.True(child.WaitForExit(HangWaitMs), "the fixture must reap the child it owns")
    finally
        child.Dispose()

/// Collects a child's first output line, a pid, and resolves it into an observer
/// handle while the announcing child is still blocked, hence positively alive.
type private PidAnnouncement() =
    let text = Text.StringBuilder()

    let observed =
        TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously)

    member _.Observer = observed.Task

    member _.Sink(chunk: string) =
        if not observed.Task.IsCompleted then
            text.Append(chunk) |> ignore
            let seen = text.ToString()

            match seen.IndexOf('\n') with
            | -1 -> ()
            | newline ->
                try
                    observed.TrySetResult(Process.GetProcessById(Int32.Parse(seen.Substring(0, newline).Trim())))
                    |> ignore
                with failure ->
                    observed.TrySetException(failure) |> ignore

    /// Reap the announced child, if it was ever announced.
    member _.Reap() =
        if observed.Task.IsCompletedSuccessfully then
            reap observed.Task.Result

// ---------------------------------------------------------------------------
// Admission closes with shutdown
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a process registering after shutdown cannot escape its owning registry`` () =
    let registry = ProcessRegistry.Registry()
    registry.KillAll()

    withTrackedSleep 30 (fun child ->
        Assert.False(child.HasExited)
        registry.Track child

        Assert.True(
            child.WaitForExit(HangWaitMs),
            "a registry that has shut down must reap a child registering afterwards"
        )

        Assert.Empty(registry.Snapshot()))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``closed process scope refuses launch before target side effects`` () =
    withTempDir "closed-admission" (fun directory ->
        let registry = ProcessRegistry.Registry()
        use _ = ProcessRegistry.install registry
        registry.KillAll()

        Assert.Throws<OperationCanceledException>(fun () ->
            runProcess
                "/bin/sh"
                "-c \"echo target > executed\""
                directory
                []
                (ProcessBounds.silent (TimeSpan.FromSeconds 5.0))
            |> ignore)
        |> ignore

        Assert.False(File.Exists(Path.Combine(directory, "executed")), "the refused target must never have run")
        Assert.Empty(registry.Snapshot())
        Assert.Empty(registry.Leaks))

[<Fact(Timeout = 30000)>]
let ``a child that launches while its scope shuts down is refused, not reported`` () =
    let registry = ProcessRegistry.Registry()
    use _ = ProcessRegistry.install registry

    withTrackedSleep 30 (fun child ->
        // The scope shuts down after the pre-launch check passed, before admission.
        ProcessRegistry.ensureAdmitting "the fixture child"
        registry.KillAll()

        let refusal =
            Assert.Throws<OperationCanceledException>(fun () ->
                ProcessRegistry.admitOrRefuse child "the fixture child")

        Assert.Contains("terminated at launch", refusal.Message)
        Assert.True(child.HasExited, "the refusing scope must have reaped the child")
        Assert.Empty(registry.Snapshot()))

/// A shutdown that lands between a child's spawn and its admission has no snapshot entry
/// for it: the launching thread is refused at admission and reaps it. Shutdown must not
/// return before that, or a caller that exits right after it (a signalled run) ends the
/// process while the child is still running, and the child outlives the run.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``shutdown waits for a launch between spawn and admission to be reaped`` () =
    let registry = ProcessRegistry.Registry()
    use _ = ProcessRegistry.install registry

    withTrackedSleep 30 (fun child ->
        let launch = ProcessRegistry.beginLaunch "the fixture child"
        let shutdown = Task.Run(fun () -> registry.KillAll())

        Assert.False(shutdown.Wait 500, "shutdown must wait for the launch it cannot see")
        Assert.False(child.HasExited, "positive control: nothing has reaped the child yet")

        Assert.Throws<OperationCanceledException>(fun () -> ProcessRegistry.admitOrRefuse child "the fixture child")
        |> ignore

        Assert.True(child.HasExited, "the refusing scope must have reaped the child")
        launch.Dispose()
        // Released twice, as a `finally` after an explicit release would: counted once.
        launch.Dispose()

        Assert.True(shutdown.Wait HangWaitMs, "shutdown returns once the launch is resolved")
        Assert.Empty(registry.Leaks))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a launch reserved in an operation's scope holds its parent's shutdown too`` () =
    let parent = ProcessRegistry.Registry()
    let scope = ProcessRegistry.Registry(Some parent)
    let first = scope.BeginLaunch "the first fixture child"
    let second = scope.BeginLaunch "the second fixture child"
    let shutdown = Task.Run(fun () -> parent.KillAll())

    Assert.False(shutdown.Wait 500, "the parent's shutdown must wait for its child scope's launches")
    first.Dispose()
    Assert.False(shutdown.Wait 300, "one launch is still in flight")
    second.Dispose()
    Assert.True(shutdown.Wait HangWaitMs, "the parent's shutdown returns once every launch is released")

/// A launch whose spawn fails releases its reservation: shutdown does not wait on it.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a launch that fails to start does not hold shutdown`` () =
    withTempDir "failed-launch" (fun directory ->
        let registry = ProcessRegistry.Registry()
        use _ = ProcessRegistry.install registry

        Assert.ThrowsAny<Exception>(fun () ->
            runProcess
                (Path.Combine(directory, "no-such-executable"))
                ""
                directory
                []
                (ProcessBounds.silent (TimeSpan.FromSeconds 5.0))
            |> ignore)
        |> ignore

        Assert.True(Task.Run(fun () -> registry.KillAll()).Wait HangWaitMs, "a failed launch must not hold shutdown"))

/// A launch that never resolves does not hold shutdown for good: it gives up after its
/// budget and says what it left behind.
[<Fact(Timeout = 30000)>]
let ``shutdown gives up on a launch that never resolves, and says so`` () =
    let registry = ProcessRegistry.Registry()
    let launch = registry.BeginLaunch "the fixture child"
    let lines = Collections.Concurrent.ConcurrentQueue<string>()

    use _ =
        Logging.installSink
            { Write = lines.Enqueue
              Level = Logging.LogLevel.Debug
              File = None }

    registry.ShutDown(TimeSpan.FromMilliseconds 100.0)
    launch.Dispose()

    Assert.Contains(lines, fun line -> line.Contains "1 launch(es) still between spawn and admission")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a shut scope refuses a launch reservation and leaves its parent unreserved`` () =
    let parent = ProcessRegistry.Registry()
    let scope = ProcessRegistry.Registry(Some parent)
    scope.KillAll()

    let refusal =
        Assert.Throws<OperationCanceledException>(fun () -> scope.BeginLaunch "the fixture child" |> ignore)

    Assert.Contains("has shut down", refusal.Message)
    // The parent's reservation was released: its shutdown does not wait for it.
    Assert.True(Task.Run(fun () -> parent.KillAll()).Wait HangWaitMs, "the refused launch must not hold the parent")

[<Fact(Timeout = 30000)>]
let ``a launch with no scope installed reserves nothing`` () =
    use _ = ProcessRegistry.install (Unchecked.defaultof<ProcessRegistry.Registry>)
    use launch = ProcessRegistry.beginLaunch "the fixture child"
    Assert.NotNull launch

// ---------------------------------------------------------------------------
// A disposed handle is not evidence of exit
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``shutdown records a disposed live handle as uncertain termination`` () =
    let registry = ProcessRegistry.Registry()
    let child = startSleep 30
    let observer = Process.GetProcessById child.Id

    try
        Assert.False(observer.HasExited, "positive control: the child is alive when its handle is disposed")
        registry.Track child
        child.Dispose()
        registry.KillAll()

        match registry.Leaks with
        | [ leak ] -> Assert.Equal(observer.Id, leak.Pid)
        | other -> Assert.Fail $"a disposed live handle must be recorded as a leak, got %A{other}"
    finally
        child.Dispose()
        reap observer

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``disposing a tracked live child cannot earn successful operation retirement`` () =
    let parent = ProcessRegistry.Registry()
    use _ = ProcessRegistry.install parent
    let mutable observer: Process option = None

    try
        let result =
            try
                runWithCancellableTimeout (TimeSpan.FromSeconds 20.0) (fun _ ->
                    use tracked = startSleep 30
                    // Acquired while the tracked child is positively live.
                    observer <- Some(Process.GetProcessById tracked.Id)
                    ProcessRegistry.track tracked
                    1)
                |> Ok
            with failure ->
                Error failure

        let child =
            observer
            |> Option.defaultWith (fun () -> failwith "the fixture child never started")

        match result with
        | Ok _ -> Assert.True(child.HasExited, "successful retirement must establish that the tracked child exited")
        | Error _ -> Assert.Contains(parent.Leaks, fun leak -> leak.Pid = child.Id)
    finally
        observer |> Option.iter reap
        parent.KillAll()

// ---------------------------------------------------------------------------
// An operation's deadline reaches its own children, and only those
// ---------------------------------------------------------------------------

/// Wait for an operation's completion task to settle, without letting a faulted
/// completion throw from a `finally`.
let private settles (completion: Task) =
    // `WhenAny` of the one task never faults, so this asks only whether it settled.
    Task.WhenAny([| completion |]).Wait(FsHotWatch.Tests.TestHelpers.HangWait)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``deadline terminates its own process without killing a sibling operation`` () =
    let parent = ProcessRegistry.Registry()
    use _ = ProcessRegistry.install parent
    let sibling = startSleep 30
    let announcement = PidAnnouncement()
    let mutable completion = Task.CompletedTask

    try
        parent.Track sibling

        // The deadline fires at an exact point: once the operation's child has
        // announced itself, never before it could have started.
        let expireOnceAnnounced (work: Task) =
            Task.WaitAny([| work; announcement.Observer :> Task |]) = 0

        let outcome, settled =
            runWithCancellableDeadline expireOnceAnnounced (TimeSpan.FromSeconds 3.0) (fun _ignoresToken ->
                runProcessTo
                    (Some announcement.Sink)
                    "/bin/sh"
                    "-c \"echo $$; exec sleep 15\""
                    "."
                    []
                    (ProcessBounds.silent (TimeSpan.FromSeconds 30.0)))

        completion <- settled
        Assert.Equal(WorkTimedOut(TimeSpan.FromSeconds 3.0), outcome)
        let child = announcement.Observer.Result

        Assert.True(child.WaitForExit(HangWaitMs), "the deadline must terminate the operation's own child")
        Assert.False(sibling.HasExited, "the deadline must not reach a sibling owned by the parent")
        Assert.Contains(sibling, parent.Snapshot())
        Assert.DoesNotContain(parent.Snapshot(), fun tracked -> tracked.Id = child.Id)
        Assert.True(settles completion, "the timed-out operation must settle once its child is gone")
    finally
        try
            announcement.Reap()
            reap sibling
        finally
            parent.KillAll()
            Assert.True(settles completion, "the timed-out operation must settle during cleanup")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a timed-out operation cannot launch a child after its deadline`` () =
    withTempDir "late-launch" (fun directory ->
        let parent = ProcessRegistry.Registry()
        use _ = ProcessRegistry.install parent
        use expired = new ManualResetEventSlim(false)

        let outcome, completion =
            runWithCancellableDeadline (fun _ -> false) (TimeSpan.FromSeconds 1.0) (fun _ignoresToken ->
                // Deliberately waits for the EXPIRY, not the token: it launches after it.
                Assert.True(expired.Wait(HangWait), "the fixture must be released")

                runProcess
                    "/bin/sh"
                    "-c \"echo late > executed\""
                    directory
                    []
                    (ProcessBounds.silent (TimeSpan.FromSeconds 5.0)))

        expired.Set()
        Assert.Equal(WorkTimedOut(TimeSpan.FromSeconds 1.0), outcome)
        Assert.True(settles completion, "the timed-out operation must settle")

        let refusal = Assert.Throws<AggregateException>(fun () -> completion.Wait())
        Assert.IsType<OperationCanceledException>(refusal.InnerException) |> ignore
        Assert.False(File.Exists(Path.Combine(directory, "executed")), "the late launch must never have run")
        Assert.False(parent.IsClosed, "expiring one operation must not shut its parent scope"))

// ---------------------------------------------------------------------------
// Child scopes
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``synchronous child scope settles and restores its parent registry`` () =
    let parent = ProcessRegistry.Registry()
    use _ = ProcessRegistry.install parent
    let child = startSleep 30

    try
        let result =
            ProcessRegistry.withChildScope CancellationToken.None (fun () ->
                ProcessRegistry.track child
                Assert.Contains(child, parent.Snapshot())
                42)

        Assert.Equal(42, result)
        Assert.True(child.HasExited, "settling a scope must reap what its work left tracked")
        Assert.Empty(parent.Snapshot())
        Assert.Empty(parent.Leaks)
        Assert.False(parent.IsClosed, "settling a scope must not shut its parent")

        ProcessRegistry.reportLeak 0 "restored parent" "post-scope marker"
        Assert.Contains(parent.Leaks, fun leak -> leak.Description = "restored parent")
    finally
        reap child

[<Fact(Timeout = 15000)>]
let ``child scope refuses retirement when retained ownership reports uncertainty`` () =
    let parent = ProcessRegistry.Registry()
    use _ = ProcessRegistry.install parent

    let error =
        Assert.Throws<InvalidOperationException>(fun () ->
            ProcessRegistry.withChildScope CancellationToken.None (fun () ->
                ProcessRegistry.reportLeak 4242 "`dotnet test` (pid 4242)" "the kill did not return"
                1)
            |> ignore)

    Assert.Contains("could not establish termination", error.Message)
    Assert.Contains("the kill did not return", error.Message)
    Assert.Equal(4242, (Assert.Single parent.Leaks).Pid)

    ProcessRegistry.reportLeak 0 "restored parent" "post-scope marker"
    Assert.Contains(parent.Leaks, fun leak -> leak.Description = "restored parent")

[<Fact(Timeout = 15000)>]
let ``an operation's own failure survives its scope's uncertain teardown`` () =
    let parent = ProcessRegistry.Registry()
    use _ = ProcessRegistry.install parent
    let failure = IOException("the operation failed on its own")

    let raised =
        Assert.Throws<IOException>(fun () ->
            ProcessRegistry.withChildScope CancellationToken.None (fun () ->
                ProcessRegistry.reportLeak 4242 "child" "the kill was refused"
                raise failure)
            |> ignore)

    Assert.Same(failure, raised)
    Assert.Single(parent.Leaks) |> ignore

[<Fact(Timeout = 30000)>]
let ``a child registry refuses and reaps a child when its parent has shut down`` () =
    let parent = ProcessRegistry.Registry()
    let scope = ProcessRegistry.Registry(Some parent)
    parent.KillAll()

    withTrackedSleep 30 (fun child ->
        Assert.True(scope.IsClosed, "a scope whose parent shut down is closed too")
        Assert.False(scope.Admit child)
        Assert.True(child.HasExited, "the refusing parent must have reaped the child")
        Assert.Empty(scope.Snapshot())
        Assert.Empty(parent.Snapshot()))

[<Fact(Timeout = 30000)>]
let ``a closed child registry reaps a late child without keeping it in its parent`` () =
    let parent = ProcessRegistry.Registry()
    let scope = ProcessRegistry.Registry(Some parent)
    scope.KillAll()

    withTrackedSleep 30 (fun child ->
        Assert.False(parent.IsClosed)
        Assert.False(scope.Admit child)
        Assert.True(child.HasExited, "the closed scope must have reaped the child")
        Assert.Empty(parent.Snapshot())
        parent.KillAll()
        Assert.Empty(parent.Leaks))

// ---------------------------------------------------------------------------
// Pure decisions
// ---------------------------------------------------------------------------

[<Fact>]
let ``only positive exit evidence establishes termination`` () =
    let refused = ComponentModel.Win32Exception(1, "Operation not permitted")

    let disposed =
        InvalidOperationException("No process is associated with this object.")

    Assert.Equal(
        ProcessRegistry.Termination.Established,
        ProcessRegistry.classifyTermination ProcessRegistry.ExitObservation.Exited (Some refused)
    )

    let reasonOf termination =
        match termination with
        | ProcessRegistry.Termination.Uncertain reason -> reason
        | ProcessRegistry.Termination.Established
        | ProcessRegistry.Termination.Survived _ ->
            Assert.Fail "expected uncertainty"
            ""

    Assert.Contains(
        "Operation not permitted",
        reasonOf (ProcessRegistry.classifyTermination ProcessRegistry.ExitObservation.Running (Some refused))
    )

    Assert.Contains(
        "still running",
        reasonOf (ProcessRegistry.classifyTermination ProcessRegistry.ExitObservation.Running None)
    )

    Assert.Contains(
        "can no longer be observed",
        reasonOf (ProcessRegistry.classifyTermination (ProcessRegistry.ExitObservation.Unobservable disposed) None)
    )

[<Fact>]
let ``a scope with no uncertain teardown retires normally`` () =
    Assert.True((ProcessRegistry.uncertainRetirement []).IsNone)

[<Fact>]
let ``a failure before the watchdog decides tears the child down first`` () =
    let events = ResizeArray<string>()
    let failure = IOException("the pump could not start")

    let raised =
        Assert.Throws<IOException>(fun () ->
            killIfUndecided (fun () -> events.Add "killed") (fun () -> raise failure)
            |> ignore)

    Assert.Same(failure, raised)
    Assert.Equal<string list>([ "killed" ], List.ofSeq events)
    Assert.Equal(7, killIfUndecided (fun () -> events.Add "unexpected") (fun () -> 7))
    Assert.Equal(1, events.Count)

// ---------------------------------------------------------------------------
// Output pumps do not depend on the caller's scheduler
// ---------------------------------------------------------------------------

/// A scheduler that runs nothing until released: stands in for a caller whose
/// context is blocked inside the very call that queued the work.
type private HeldScheduler() =
    inherit TaskScheduler()
    let gate = obj ()
    let queued = Queue<Task>()
    let mutable released = false

    member private this.Execute(task: Task) = this.TryExecuteTask task |> ignore

    override _.GetScheduledTasks() =
        lock gate (fun () -> List.ofSeq queued) :> seq<Task>

    override this.QueueTask(task: Task) =
        let runNow =
            lock gate (fun () ->
                if released then
                    true
                else
                    queued.Enqueue task
                    false)

        if runNow then
            ThreadPool.QueueUserWorkItem(fun _ -> this.Execute task) |> ignore

    override _.TryExecuteTaskInline(_, _) = false

    /// Run the first queued task on a thread of its own.
    member this.RunFirstOnOwnThread() =
        let first = lock gate (fun () -> queued.Dequeue())
        let thread = Thread(fun () -> this.Execute first)
        thread.IsBackground <- true
        thread.Start()
        thread

    member this.Release() =
        let pending =
            lock gate (fun () ->
                released <- true
                let pending = List.ofSeq queued
                queued.Clear()
                pending)

        for task in pending do
            ThreadPool.QueueUserWorkItem(fun _ -> this.Execute task) |> ignore

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``runProcess preserves target exit and output without pumping the caller context`` () =
    withTempDir "process-caller-context" (fun root ->
        let scheduler = HeldScheduler()
        let registry = ProcessRegistry.Registry()
        let output = Text.StringBuilder()
        let marker = Path.Combine(root, "release-target")

        let sink (chunk: string) =
            lock output (fun () ->
                output.Append(chunk) |> ignore

                if output.ToString().Contains("target-ready") && not (File.Exists marker) then
                    File.WriteAllText(marker, "release"))

        let caller =
            Task.Factory.StartNew(
                (fun () ->
                    use _ = ProcessRegistry.install registry

                    runProcessTo
                        (Some sink)
                        "/bin/sh"
                        "-c \"echo target-ready; i=0; while [ ! -f release-target ] && [ $i -lt 100 ]; do sleep 0.05; i=$((i+1)); done; [ -f release-target ] || exit 91; echo target-finished; exit 7\""
                        root
                        []
                        (ProcessBounds.silent (TimeSpan.FromSeconds 20.0))),
                CancellationToken.None,
                TaskCreationOptions.None,
                scheduler
            )

        let thread = scheduler.RunFirstOnOwnThread()

        try
            Assert.True(caller.Wait(HangWait), "the caller did not settle")
            Assert.Empty(registry.Snapshot())
            Assert.Empty(registry.Leaks)

            match caller.Result with
            | Failed(7, ProcessOutput.Drained text) ->
                Assert.Contains("target-ready", text)
                Assert.Contains("target-finished", text)
            | other -> Assert.Fail $"expected target exit 7 with its complete output, got %A{other}"
        finally
            scheduler.Release()
            File.WriteAllText(marker, "release")
            registry.KillAll()
            Assert.True(thread.Join(TimeSpan.FromSeconds 10.0), "the caller thread did not exit"))

/// How long an exclusive run's retirement may take to reap a child it tracks: the product
/// gives the killed child `TerminationBudget` to exit and a kill that does not return
/// `EscalationBudget`, and a `HangWait` covers the rest of the fold. A 5 s wait sat at the
/// product's own `TerminationBudget` and ran out in a land gate at load 40-55 (FSHW-42).
let private exclusiveRetireWait =
    ProcessRegistry.TerminationBudget + ProcessRegistry.EscalationBudget + HangWait

[<Theory(Timeout = 4 * SyncHangBackstopMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``exclusive completion cannot retire before its tracked child exits`` (failWork: bool) =
    let parent = ProcessRegistry.Registry()
    use scope = ProcessRegistry.install parent
    let host = PluginHost.PluginHost(Unchecked.defaultof<_>, "/tmp")
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let folded =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let startInfo = Diagnostics.ProcessStartInfo("/bin/sleep", "20")
    startInfo.UseShellExecute <- false
    use child = new Diagnostics.Process(StartInfo = startInfo)
    let mutable started = false
    let workFailure = InvalidOperationException("exclusive fixture work failed")

    let handler: PluginFramework.PluginHandler<unit, unit> =
        { Name = PluginFramework.PluginName.create "exclusive-child"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | Events.FileChanged _ ->
                        let claim =
                            ctx.RunExclusive
                                "child"
                                (async {
                                    Assert.True(child.Start())
                                    started <- true
                                    ProcessRegistry.track child
                                    entered.Set()
                                    Assert.True(release.Wait(HangWait))

                                    if failWork then
                                        raise workFailure

                                    return ()
                                })

                        Assert.Equal(PluginFramework.Claimed, claim)
                    | Events.Custom() -> folded.TrySetResult(()) |> ignore
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton PluginFramework.SubscribeFileChanged
          CacheKey = None
          PrepareCommit = None
          Teardown = None }

    host.RegisterHandler handler

    try
        host.EmitFileChanged(Events.SourceChanged [ "/tmp/exclusive-child.fs" ])
        Assert.True(entered.Wait(HangWait), "exclusive work must launch its actual child")
        Assert.False(child.HasExited)
        Assert.Contains(child, parent.Snapshot())
        Assert.True(host.AnyPluginBusy())
        release.Set()

        if not failWork then
            folded.Task.WaitAsync(exclusiveRetireWait).GetAwaiter().GetResult()

        Assert.True(
            SpinWait.SpinUntil((fun () -> not (host.AnyPluginBusy())), exclusiveRetireWait),
            "completion fold must actually retire before child lifetime is inspected"
        )

        Assert.Equal(not failWork, folded.Task.IsCompletedSuccessfully)
        Assert.Empty(host.FaultedPlugins())

        if failWork then
            let failures = host.FailedWork()
            Assert.Single(failures) |> ignore
            Assert.Same(workFailure, snd failures.Head)
        else
            Assert.Empty(host.FailedWork())

        Assert.True(child.HasExited, "exclusive retirement must establish termination of its tracked child")
        Assert.DoesNotContain(child, parent.Snapshot())
    finally
        release.Set()

        if started then
            if not child.HasExited then
                child.Kill(entireProcessTree = true)

            Assert.True(child.WaitForExit(HangWaitMs), "fixture must reap only its own child")

        parent.KillAll()
        host.Teardown()

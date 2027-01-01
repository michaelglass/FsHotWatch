module FsHotWatch.Tests.SupervisedWorkTests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open FsHotWatch
open FsHotWatch.PluginWorkOwner

/// Await a receipt that must settle within the observation bound, preserving its exception.
let private awaitResult (work: Task<unit>) =
    // `WhenAny` of the one task never faults, so this asks only whether it settled.
    Assert.True(
        Task.WhenAny([| work :> Task |]).Wait(FsHotWatch.Tests.TestHelpers.HangWait),
        "the operation receipt must settle within the observation bound"
    )

    work.GetAwaiter().GetResult()

/// A deadline scheduler that hands its expiry to the test instead of arming a timer.
let private capturedDeadline () =
    let scheduled =
        TaskCompletionSource<unit -> unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let schedule (_: TimeSpan) (expire: unit -> unit) =
        scheduled.TrySetResult expire |> ignore

        { new IDisposable with
            member _.Dispose() = () }

    schedule, (fun () -> scheduled.Task.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult())

/// The pool, with `schedule` arming its deadlines.
let private withSchedule (schedule: TimeSpan -> (unit -> unit) -> IDisposable) =
    { AsyncRuntime.pool with
        Schedule = schedule }

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``closing admission rejects queued work but retains a live callback until cleanup`` () =
    let store = Store()
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            store,
            "controlled",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state _ -> state),
            (fun state _ -> state),
            ignore,
            (fun state (_: int) _ _ ->
                async {
                    entered.Set()
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                    return state + 1
                })
        )

    let active = queue.Submit(1, CancellationToken.None)

    try
        Assert.True(entered.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        let queued = queue.Submit(2, CancellationToken.None)
        queue.Close()
        Assert.Throws<ObjectDisposedException>(fun () -> awaitResult queued) |> ignore

        Assert.Throws<ObjectDisposedException>(fun () -> queue.Submit(3, CancellationToken.None) |> ignore)
        |> ignore

        Assert.True(store.Snapshot.IsBusy)
        Assert.False(active.IsCompleted)
        release.Set()

        Assert.ThrowsAny<OperationCanceledException>(fun () -> awaitResult active)
        |> ignore

        Assert.False(store.Snapshot.IsBusy)
        Assert.Equal(0, queue.State)
    finally
        release.Set()

        try
            awaitResult active
        with :? OperationCanceledException ->
            ()

        queue.Close()

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``deadline records failure without retiring a noncooperative callback`` () =
    let schedule, expiry = capturedDeadline ()
    let store = Store(withSchedule schedule)
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    let leakedPublish = ref ignore

    let queue =
        SupervisedWork.Queue(
            store,
            "controlled",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state _ -> state),
            (fun state _ -> state),
            ignore,
            (fun state (_: int) _ live ->
                async {
                    leakedPublish.Value <- live.Publish
                    entered.Set()
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                    return state + 1
                })
        )

    let active = queue.Submit(1, CancellationToken.None)

    try
        Assert.True(entered.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        let expire = expiry ()
        expire ()
        Assert.True(store.Snapshot.IsBusy)
        Assert.False(active.IsCompleted)
        Assert.IsType<TimeoutException>(snd store.Snapshot.Faults.Head) |> ignore

        Assert.IsType<TimeoutException>(snd store.Snapshot.OperationFaults.Head)
        |> ignore

        Assert.Empty(store.Snapshot.ExecutorFaults)
        release.Set()
        Assert.Throws<TimeoutException>(fun () -> awaitResult active) |> ignore
        Assert.False(store.Snapshot.IsBusy)
        let recorded = snd store.Snapshot.Faults.Head
        Assert.IsType<TimeoutException>(recorded) |> ignore
        Assert.Equal(0, queue.State)

        // Late callbacks from the retired request change nothing.
        let version = store.Snapshot.Version
        expire ()
        Assert.Same(recorded, snd (Assert.Single store.Snapshot.Faults))
        Assert.False(store.Snapshot.IsBusy)
        Assert.True(store.Snapshot.Version > version, "the late deadline must have been decided in the writer")

        Assert.Throws<InvalidOperationException>(fun () -> leakedPublish.Value 7)
        |> ignore

        Assert.Equal(0, queue.State)
    finally
        release.Set()

        try
            awaitResult active
        with :? TimeoutException ->
            ()

        queue.Close()

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``completion notification stays owned and remains covered by its deadline`` () =
    let schedule, expiry = capturedDeadline ()
    let store = Store(withSchedule schedule)
    use notifying = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            store,
            "controlled",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state _ -> state),
            (fun state _ -> state),
            (fun _ ->
                notifying.Set()
                Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))),
            (fun state (_: int) _ _ -> async { return state + 1 })
        )

    let active = queue.Submit(1, CancellationToken.None)

    try
        Assert.True(notifying.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        Assert.Equal(1, queue.State)
        Assert.True(store.Snapshot.IsBusy)
        Assert.False(active.IsCompleted)
        expiry () ()
        Assert.True(store.Snapshot.IsBusy)
        release.Set()
        Assert.Throws<TimeoutException>(fun () -> awaitResult active) |> ignore
        Assert.False(store.Snapshot.IsBusy)
        Assert.IsType<TimeoutException>(snd store.Snapshot.Faults.Head) |> ignore
    finally
        release.Set()

        try
            awaitResult active
        with :? TimeoutException ->
            ()

        queue.Close()

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``handoff transition failure settles accepted receipts and closes admission`` () =
    let store = Store()
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    let failure = InvalidOperationException("controlled handoff failure")

    let queue =
        SupervisedWork.Queue(
            store,
            "controlled",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state request -> if request = 2 then raise failure else state),
            (fun state _ -> state),
            ignore,
            (fun state (_: int) _ _ ->
                async {
                    entered.Set()
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                    return state + 1
                })
        )

    let active = queue.Submit(1, CancellationToken.None)
    let queued = ref None

    try
        Assert.True(entered.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        let next = queue.Submit(2, CancellationToken.None)
        queued.Value <- Some next
        release.Set()
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(fun () -> awaitResult active))
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(fun () -> awaitResult next))
        Assert.False(store.Snapshot.IsBusy)
        Assert.Same(failure, snd store.Snapshot.Faults.Head)

        Assert.Throws<ObjectDisposedException>(fun () -> queue.Submit(3, CancellationToken.None) |> ignore)
        |> ignore
    finally
        release.Set()

        for request in active :: Option.toList queued.Value do
            try
                awaitResult request
            with :? InvalidOperationException ->
                ()

        queue.Close()

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``worker scope charges teardown failures to its owner rather than the request caller`` () =
    let store = Store()
    let ownerRegistry = ProcessRegistry.Registry()
    let callerRegistry = ProcessRegistry.Registry()

    // Data-only leak records. No process is created or signalled.
    let sentinel description : ProcessRegistry.LeakedTree =
        { Pid = 0
          Description = description
          Reason = "fixture scope sentinel"
          At = DateTime.UtcNow }

    ownerRegistry.ReportLeak(sentinel "owner")
    callerRegistry.ReportLeak(sentinel "caller")

    let queue =
        use _ownerScope = ProcessRegistry.install ownerRegistry

        SupervisedWork.Queue(
            store,
            "controlled",
            [],
            TimeSpan.FromMinutes 1.0,
            (fun state (_: unit) -> state),
            (fun state _ -> state),
            ignore,
            (fun _ _ _ _ ->
                async {
                    ProcessRegistry.reportLeak 0 "operation" "fixture teardown failure"
                    return [ "unreachable" ]
                })
        )

    use _callerScope = ProcessRegistry.install callerRegistry

    try
        Assert.Throws<InvalidOperationException>(fun () -> queue.Submit((), CancellationToken.None) |> awaitResult)
        |> ignore

        Assert.Equal<string list>(
            [ "owner"; "operation" ],
            ownerRegistry.Leaks |> List.map (fun leak -> leak.Description)
        )

        Assert.Empty(queue.State)
        Assert.Equal<string list>([ "caller" ], ProcessRegistry.leaked () |> List.map (fun leak -> leak.Description))
    finally
        queue.Close()

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``admission after caller timeout still launches and settles its work`` () =
    let store = Store()

    let blocker =
        store.Register("bounded writer fixture", (), fun () -> RowStatus.ofWork false 0L None)

    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    use started = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            store,
            "controlled",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state (_: unit) -> state),
            (fun state _ -> state),
            ignore,
            (fun state _ _ _ ->
                async {
                    started.Set()
                    return state + 1
                })
        )

    // Holds the writer longer than Submit's admission bound, in this fixture only.
    let held =
        store.ChangeAsync(
            blocker,
            fun _ () ->
                entered.Set()
                Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                (), ()
        )

    try
        Assert.True(entered.Wait(FsHotWatch.Tests.TestHelpers.HangWait))

        Assert.Throws<TimeoutException>(fun () -> queue.Submit((), CancellationToken.None) |> ignore)
        |> ignore

        release.Set()
        awaitResult held
        Assert.True(started.Wait(FsHotWatch.Tests.TestHelpers.HangWait), "the late admission lost its worker launch")
        Assert.True(SpinWait.SpinUntil((fun () -> store.Snapshot.CompletedEvents = 1L), TimeSpan.FromSeconds 5.0))
        Assert.False(store.Snapshot.IsBusy)
        Assert.Equal(1, queue.State)
    finally
        release.Set()
        awaitResult held
        queue.Close()

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``shared execution deadline retains an exclusive capability until real completion`` () =
    let store = Store()
    let owner = Owner((), store, "exclusive")
    let identity = owner.TryClaim "run" |> Option.get
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    let schedule, expiry = capturedDeadline ()

    let execution =
        SupervisedWork.execute
            "exclusive"
            (TimeSpan.FromMinutes 1.0)
            (withSchedule schedule)
            (fun failure -> owner.MarkRunFailure(identity, failure))
            CancellationToken.None
            (fun _ _ ->
                async {
                    entered.Set()
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                })
            (fun outcome releaseDeadline ->
                releaseDeadline ()

                match outcome with
                | Ok() -> owner.CompleteRun identity |> ignore
                | Error failure -> owner.FailRun(identity, failure))
        |> fun work -> Async.StartAsTask(work, cancellationToken = CancellationToken.None)

    try
        Assert.True(entered.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        expiry () ()
        Assert.True(store.Snapshot.IsBusy)
        Assert.NotEmpty store.Snapshot.Faults
        Assert.False execution.IsCompleted
    finally
        release.Set()
        awaitResult execution

    Assert.False(store.Snapshot.IsBusy)
    Assert.NotEmpty store.Snapshot.Faults

[<Theory>]
[<InlineData("zero")>]
[<InlineData("negative")>]
[<InlineData("unbounded")>]
let ``external execution refuses an unbounded ownership lifetime`` kind =
    let deadline =
        match kind with
        | "zero" -> TimeSpan.Zero
        | "negative" -> TimeSpan.FromSeconds -1.0
        | _ -> TimeSpan.MaxValue

    let started = ref false

    let execution =
        SupervisedWork.execute
            "invalid"
            deadline
            AsyncRuntime.pool
            ignore
            CancellationToken.None
            (fun _ _ -> async { started.Value <- true })
            (fun outcome release ->
                release ()
                outcome)

    Assert.Throws<ArgumentException>(fun () -> Async.RunSynchronously execution |> ignore)
    |> ignore

    Assert.False started.Value

[<Fact>]
let ``scheduler failure settles the operation without invoking external work`` () =
    let failure = InvalidOperationException("scheduler unavailable")
    let started = ref false

    let result =
        SupervisedWork.execute
            "schedule"
            (TimeSpan.FromSeconds 1.0)
            (withSchedule (fun _ _ -> raise failure))
            ignore
            CancellationToken.None
            (fun _ _ ->
                async {
                    started.Value <- true
                    return 1
                })
            (fun outcome release ->
                release ()
                outcome)
        |> Async.RunSynchronously

    match result with
    | Error actual -> Assert.Same(failure, actual)
    | Ok _ -> failwith "a scheduler failure cannot return a successful operation"

    Assert.False started.Value

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``an execution releases its deadline exactly once`` (releasedByFinish: bool) =
    let disposals = ref 0

    let outcome =
        SupervisedWork.execute
            "release"
            (TimeSpan.FromMinutes 1.0)
            (withSchedule (fun _ _ ->
                { new IDisposable with
                    member _.Dispose() = disposals.Value <- disposals.Value + 1 }))
            ignore
            CancellationToken.None
            (fun _ _ -> async.Return 1)
            (fun outcome release ->
                if releasedByFinish then
                    release ()

                outcome)
        |> Async.RunSynchronously

    Assert.Equal(Ok 1, outcome)
    Assert.Equal(1, disposals.Value)

// --- FSHW-228: a deadline counts from the last progress ---

/// Run `steps` under a one-hour deadline whose timers `schedule` arms. Returns the outcome and
/// how many times the deadline expired.
let private underAnHour schedule (steps: (unit -> unit) -> unit) =
    let expiries = ref 0

    let outcome =
        SupervisedWork.execute
            "progress"
            (TimeSpan.FromHours 1.0)
            (withSchedule schedule)
            (fun _ -> expiries.Value <- expiries.Value + 1)
            CancellationToken.None
            (fun noteProgress _ -> async { steps noteProgress })
            (fun outcome release ->
                release ()
                outcome)
        |> Async.RunSynchronously

    outcome, expiries.Value

[<Fact>]
let ``progress gives work its whole deadline again, and silence after it does not`` () =
    let timers = FakeClock.ManualTimers()

    let expiriesAfter (silence: TimeSpan) =
        underAnHour timers.Schedule (fun noteProgress ->
            timers.Advance(TimeSpan.FromMinutes 59.0)
            noteProgress ()
            timers.Advance silence)
        |> snd

    Assert.Equal(0, expiriesAfter (TimeSpan.FromMinutes 59.0))
    Assert.Equal(1, expiriesAfter (TimeSpan.FromMinutes 60.0))

[<Fact>]
let ``progress after the deadline expired does not take the cancellation back`` () =
    let timers = FakeClock.ManualTimers()

    let outcome, expiries =
        underAnHour timers.Schedule (fun noteProgress ->
            timers.Advance(TimeSpan.FromHours 1.0)
            noteProgress ()
            timers.Advance(TimeSpan.FromHours 1.0))

    Assert.Equal(1, expiries)
    Assert.True(Result.isError outcome)

/// `underAnHour` with timers that `steps` calls back by hand, in the order they were armed, disposed or not.
let private withCallableTimers (steps: Collections.Generic.List<unit -> unit> -> (unit -> unit) -> unit) =
    let armed = Collections.Generic.List<unit -> unit>()

    let schedule (_: TimeSpan) (expire: unit -> unit) =
        armed.Add expire

        { new IDisposable with
            member _.Dispose() = () }

    underAnHour schedule (steps armed)

// The pool's timer may already be calling back while progress restarts the deadline, and
// disposing it does not stop that call.
[<Fact>]
let ``a timer that fires after progress replaced it cancels nothing`` () =
    let outcome, expiries =
        withCallableTimers (fun armed noteProgress ->
            noteProgress ()
            armed[0]())

    Assert.Equal(0, expiries)
    Assert.Equal(Ok(), outcome)

[<Fact>]
let ``a replaced timer that fires after the deadline expired does not expire it again`` () =
    let outcome, expiries =
        withCallableTimers (fun armed noteProgress ->
            noteProgress ()
            armed[1]()
            armed[0]())

    Assert.Equal(1, expiries)
    Assert.True(Result.isError outcome)

[<Theory>]
[<InlineData("notification")>]
[<InlineData("timer-disposal")>]
let ``settlement failure remains owned until its failed receipt is published`` stage =
    let failure = InvalidOperationException(stage)
    let disposed = ref 0
    // The store the deadline's teardown inspects, set once the store exists.
    let busy = ref (fun () -> false)

    let store =
        Store(
            withSchedule (fun _ _ ->
                { new IDisposable with
                    member _.Dispose() =
                        Assert.True(busy.Value(), "deadline teardown must precede retirement")
                        disposed.Value <- disposed.Value + 1

                        if stage = "timer-disposal" then
                            raise failure })
        )

    busy.Value <- fun () -> store.Snapshot.IsBusy

    let queue =
        SupervisedWork.Queue(
            store,
            "settlement",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state (_: unit) -> state),
            (fun _ _ -> -1),
            (fun _ ->
                if stage = "notification" then
                    raise failure),
            (fun _ _ _ live ->
                async {
                    live.Publish 1
                    return 2
                })
        )

    try
        let receipt = queue.Submit((), CancellationToken.None)
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(fun () -> awaitResult receipt))
        Assert.Equal(1, disposed.Value)
        Assert.Equal(-1, queue.State)
        Assert.False store.Snapshot.IsBusy
        Assert.Same(failure, snd store.Snapshot.OperationFaults.Head)
    finally
        queue.Close()

[<Theory>]
[<InlineData(0)>]
[<InlineData(-1)>]
[<InlineData(1)>]
let ``invalid queue deadline admits no owner or worker`` kind =
    let store = Store()

    let deadline =
        if kind = 1 then
            TimeSpan.MaxValue
        else
            TimeSpan.FromSeconds(float kind)

    Assert.Throws<ArgumentException>(fun () ->
        SupervisedWork.Queue(
            store,
            "invalid",
            0,
            deadline,
            (fun state (_: int) -> state),
            (fun state _ -> state),
            ignore,
            (fun state _ _ _ -> async.Return state)
        )
        |> ignore)
    |> ignore

    Assert.Equal(0L, store.Snapshot.Version)
    Assert.Empty store.Snapshot.BusyNames

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``supervisor constructed without flowing context still settles its actual worker`` () =
    let store = Store()

    let queue =
        use _suppressed = ExecutionContext.SuppressFlow()

        SupervisedWork.Queue(
            store,
            "suppressed",
            0,
            TimeSpan.FromSeconds 5.,
            (fun state (_: int) -> state),
            (fun state _ -> state),
            ignore,
            (fun state request _ _ -> async.Return(state + request))
        )

    try
        queue.Submit(3, CancellationToken.None) |> awaitResult
        Assert.Equal(3, queue.State)
        Assert.False store.Snapshot.IsBusy
    finally
        queue.Close()

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``deadline publication failure still cancels work and late timer callbacks cannot reopen ownership`` () =
    let expire = ref ignore
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    let cancelled = ref false

    let work =
        SupervisedWork.execute
            "deadline-report"
            (TimeSpan.FromSeconds 5.)
            (withSchedule (fun _ callback ->
                expire.Value <- callback

                { new IDisposable with
                    member _.Dispose() = () }))
            (fun _ -> failwith "diagnostic publication refused")
            CancellationToken.None
            (fun _ token ->
                async {
                    entered.Set()
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                    cancelled.Value <- token.IsCancellationRequested
                })
            (fun outcome release ->
                release ()
                outcome)
        |> Async.StartAsTask

    try
        Assert.True(entered.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        expire.Value()
        release.Set()
        let outcome = work.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
        Assert.True cancelled.Value

        match outcome with
        | Error failure -> Assert.IsAssignableFrom<OperationCanceledException>(failure) |> ignore
        | Ok() -> Assert.Fail("deadline cancellation must refuse successful settlement")

        // The execution's cancellation source is gone; a late expiry is absorbed.
        expire.Value()
    finally
        release.Set()
        work.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult() |> ignore

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``work admitted during completion notification stays queued until predecessor cleanup`` () =
    let store = Store()
    use finishing = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            store,
            "finishing",
            0,
            TimeSpan.FromSeconds 10.,
            (fun state (_: int) -> state),
            (fun state _ -> state),
            (fun state ->
                if state = 1 then
                    finishing.Set()
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))),
            (fun state request _ _ -> async.Return(state + request))
        )

    let first = queue.Submit(1, CancellationToken.None)
    let next = ref None

    try
        Assert.True(finishing.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        let second = queue.Submit(2, CancellationToken.None)
        next.Value <- Some second
        Assert.False first.IsCompleted
        Assert.False second.IsCompleted
        Assert.True store.Snapshot.IsBusy
        release.Set()
        awaitResult first
        awaitResult second
        Assert.Equal(3, queue.State)
        Assert.Equal(2L, store.Snapshot.CompletedEvents)
        Assert.False store.Snapshot.IsBusy
    finally
        release.Set()
        awaitResult first
        next.Value |> Option.iter awaitResult
        queue.Close()

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``throwing cancellation registration cannot abandon the still running owned callback`` () =
    let store = Store()
    use entered = new ManualResetEventSlim(false)
    use cancelled = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            store,
            "cancellation-refusal",
            0,
            TimeSpan.FromSeconds 10.,
            (fun state (_: int) -> state),
            (fun state _ -> state),
            ignore,
            (fun state _ token _ ->
                async {
                    use _registration =
                        token.Register(fun () ->
                            cancelled.Set()
                            failwith "cancellation callback refused")

                    entered.Set()
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                    return state + 1
                })
        )

    let active = queue.Submit(1, CancellationToken.None)

    try
        Assert.True(entered.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        queue.Close()
        Assert.True(cancelled.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
        Assert.True store.Snapshot.IsBusy
        Assert.False active.IsCompleted
        release.Set()

        Assert.ThrowsAny<OperationCanceledException>(fun () -> awaitResult active)
        |> ignore

        Assert.False store.Snapshot.IsBusy
        Assert.Equal(0, queue.State)
    finally
        release.Set()

        try
            awaitResult active
        with :? OperationCanceledException ->
            ()

        queue.Close()

[<Fact>]
let ``disposing a declaration twice ends it once`` () =
    let store = Store()
    let disarmed = ref 0

    let schedule (_: TimeSpan) (_: unit -> unit) =
        { new IDisposable with
            member _.Dispose() = disarmed.Value <- disarmed.Value + 1 }

    let declaration =
        SupervisedWork.declare store schedule "idempotent" (TimeSpan.FromMinutes 1.0)

    Assert.Equal<string list>(
        [ "idempotent" ],
        store.Snapshot.OperationsInFlight |> List.map (fun (name, _, _) -> name)
    )

    declaration.Dispose()
    declaration.Dispose()

    Assert.Equal(1, disarmed.Value)
    Assert.Empty(store.Snapshot.OperationsInFlight)

/// AUTOMATION-1509: `Queue.Close` cancels a live request with `CancelAsync`, which marks the
/// owner's token at once but runs its callbacks later on the pool. `execute`'s own token is
/// linked to the owner's through one of those callbacks, so a work that returned before the
/// pool ran it was refused by nothing: the closed queue's receipt completed Ok, and
/// DebouncedWorkTests' close test failed under load. Here a callback registered after the
/// link (callbacks run newest first) holds the pool thread, so the link is deterministically
/// still pending when the work returns.
[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``an owner's cancellation requested before the work returns refuses its success while the link is pending`` () =
    use owner = new CancellationTokenSource()
    use gate = new ManualResetEventSlim(false)
    use holding = new ManualResetEventSlim(false)

    try
        let outcome =
            SupervisedWork.execute
                "owner"
                (TimeSpan.FromMinutes 1.0)
                AsyncRuntime.pool
                ignore
                owner.Token
                (fun _ token ->
                    async {
                        // Never disposed: disposing a registration whose callback is running
                        // waits for it, and this one waits for the gate.
                        owner.Token.Register(fun () ->
                            holding.Set()
                            gate.Wait(FsHotWatch.Tests.TestHelpers.HangWait) |> ignore)
                        |> ignore

                        owner.CancelAsync() |> ignore
                        Assert.True(holding.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                        // The precondition this test is about: the owner is cancelled, the link is not.
                        Assert.True(owner.IsCancellationRequested)
                        Assert.False(token.IsCancellationRequested)
                        return 1
                    })
                (fun outcome release ->
                    release ()
                    outcome)
            |> Async.RunSynchronously

        match outcome with
        | Error(:? OperationCanceledException) -> ()
        | other -> failwith $"an owner cancelled before the work returned must refuse its success, got %A{other}"
    finally
        gate.Set()

// AUTOMATION-1601: every store change this queue awaits has two arms, the change still queued
// when the caller awaits it and the change already published. A pool writer decides which; a
// store whose writer publishes inside the post makes it the second, provided no other writer
// is running. The worker is held on a gate, so it publishes nothing while the test admits,
// expires the deadline and closes.
[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``with an inline store writer, admission, a deadline and close each find their change already published`` () =
    let schedule, expiry = capturedDeadline ()

    let store =
        Store(
            { withSchedule schedule with
                Dispatch = fun write -> write () }
        )

    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            store,
            "inline",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state _ -> state),
            (fun state _ -> state),
            ignore,
            (fun state (_: int) _ _ ->
                async {
                    entered.Set()
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                    return state + 1
                })
        )

    // SubmitAsync's admission: published before its await.
    let admission = queue.SubmitAsync(1, CancellationToken.None)
    Assert.True(admission.IsCompletedSuccessfully, $"status was %A{admission.Status}")

    let active =
        match admission.Result with
        | Ok receipt -> receipt
        | Error failure -> raise failure

    try
        Assert.True(entered.Wait(FsHotWatch.Tests.TestHelpers.HangWait))

        // markDeadline's change, from the deadline callback while the worker is held.
        let expire = expiry ()
        expire ()

        Assert.IsType<TimeoutException>(snd store.Snapshot.OperationFaults.Head)
        |> ignore

        // Two requests queue behind the held one; Close settles both.
        let queued =
            [ queue.Submit(2, CancellationToken.None)
              queue.Submit(3, CancellationToken.None) ]

        // Close's change, with the held request still active.
        queue.Close()

        for receipt in queued do
            Assert.Throws<ObjectDisposedException>(fun () -> awaitResult receipt) |> ignore

        Assert.True(store.Snapshot.IsBusy, "the held request stays owned until it returns")
        release.Set()
        Assert.Throws<TimeoutException>(fun () -> awaitResult active) |> ignore
        Assert.False(store.Snapshot.IsBusy)
    finally
        release.Set()

// --- AUTOMATION-1781: a receipt is settled by the time its retirement can read as rest ---

/// A store whose every publication is checked, on the writer, before anything else runs: a
/// publication that reads at rest while a known receipt is unsettled is recorded. The one point
/// a reader can see a retirement that a later statement of the same change has not caught up
/// with, so a receipt set after its retirement publishes is caught every time, not by chance.
let private restObservingStore () =
    let receipts = Collections.Concurrent.ConcurrentQueue<Task<unit>>()
    let atRestUnsettled = Collections.Concurrent.ConcurrentQueue<int64>()

    let observe (snapshot: HostSnapshot) =
        if not snapshot.IsBusy && receipts |> Seq.exists (fun r -> not r.IsCompleted) then
            atRestUnsettled.Enqueue snapshot.Version

    Store(AsyncRuntime.pool, observe), receipts, atRestUnsettled

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``a finished request's receipt is set before its retirement reads as rest`` () =
    let store, receipts, atRestUnsettled = restObservingStore ()
    use release = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            store,
            "observed",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state _ -> state),
            (fun state _ -> state),
            ignore,
            (fun state (value: int) _ _ ->
                async {
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))

                    if value = 2 then
                        failwith "the second request's work fails"

                    return state + value
                })
        )

    // Every receipt is known before any work finishes, so each retirement is checked against it.
    for value in 1..3 do
        receipts.Enqueue(queue.Submit(value, CancellationToken.None))

    release.Set()

    receipts
    |> Seq.iteri (fun i receipt ->
        if i = 1 then
            Assert.ThrowsAny<exn>(fun () -> awaitResult receipt) |> ignore
        else
            awaitResult receipt)

    queue.Close()
    Assert.Empty atRestUnsettled

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``a request retired by a successor's failing beginWork has its receipt set before rest`` () =
    let store, receipts, atRestUnsettled = restObservingStore ()
    use release = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            store,
            "observed",
            0,
            TimeSpan.FromMinutes 1.0,
            (fun state (value: int) ->
                if value = 2 then
                    failwith "the successor's beginWork fails"

                state),
            (fun state _ -> state),
            ignore,
            (fun state value _ _ ->
                async {
                    Assert.True(release.Wait(FsHotWatch.Tests.TestHelpers.HangWait))
                    return state + value
                })
        )

    // The first runs; the second queues behind it, and handing over to it stops the queue.
    receipts.Enqueue(queue.Submit(1, CancellationToken.None))
    receipts.Enqueue(queue.Submit(2, CancellationToken.None))
    release.Set()

    for receipt in receipts do
        Assert.ThrowsAny<exn>(fun () -> awaitResult receipt) |> ignore

    Assert.Empty atRestUnsettled

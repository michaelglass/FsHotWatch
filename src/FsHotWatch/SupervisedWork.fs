/// Serial external work (scans, change batches) owned in the host publication from
/// admission until its receipt settles.
///
/// A `Queue` is one row of a `PluginWorkOwner.Store`. Its phase, domain state, queued
/// requests, admission closure and last failure are published together, so a reader never
/// waits for the work and never sees rest between a finishing request and its successor.
/// Callbacks run on a worker task, never inside the store's writer.
///
/// Every request runs under `execute`: a finite deadline, a child-process scope of its
/// own, and cancellation. The deadline counts from the request's start, and again from each
/// progress its work notes. A deadline records a failure and requests cancellation. It does
/// not retire the request: only the callback's actual return does, after its completion
/// notification and deadline teardown. A caller that stops waiting changes nothing either.
module internal FsHotWatch.SupervisedWork

open System
open System.Threading
open System.Threading.Tasks
open FsHotWatch.PluginWorkOwner

/// How long a caller waits for its admission, or a close, to be published. The
/// transition keeps its effects if this bound expires: a launch, a receipt and a
/// cancellation stay attached to the publication, not to the caller.
let internal AdmissionBound = TimeSpan.FromSeconds 5.0

/// Block this thread until `task` settles, at most `bound`, then raise its failure
/// unwrapped, or `TimeoutException` once the bound passes.
///
/// The bound is kept by `runtime`'s wait, which `AsyncRuntime.pool` keeps on this thread.
/// `task.WaitAsync(bound)` keeps it with a timer whose callback runs on the thread pool, so
/// with every pool thread busy the caller waited until the pool freed one: a bounded wait
/// that is not bounded.
let internal waitWithin (runtime: AsyncRuntime.Runtime) (bound: TimeSpan) (task: Task<'T>) : 'T =
    // The wait raises nothing: a failed task is settled like any other, and `GetResult`
    // raises its failure unwrapped.
    if runtime.Wait bound task then
        task.GetAwaiter().GetResult()
    else
        raise (TimeoutException($"gave up after %O{bound}"))

let private requireBounded (deadline: TimeSpan) =
    if deadline <= TimeSpan.Zero || deadline = TimeSpan.MaxValue then
        invalidArg (nameof deadline) "Supervised work needs a finite positive deadline"

/// A one-shot timer that calls `expire` after `delay`: the pool's.
let defaultScheduler (delay: TimeSpan) (expire: unit -> unit) : IDisposable = AsyncRuntime.pool.Schedule delay expire

/// Request cancellation without running registered callbacks on this thread: a callback
/// that blocks or throws must not stall a timer or a close. A source disposed before or
/// while its callbacks run belongs to work that has already retired, so that refusal is
/// not a failure; a callback that throws is.
let private requestCancellation (runtime: AsyncRuntime.Runtime) (name: string) (source: CancellationTokenSource) =
    // A disposed source does not throw here; it returns a faulted task, filtered below.
    (runtime.Cancel source)
        .ContinueWith(
            (fun (cancelled: Task) ->
                let refusals =
                    cancelled.Exception.Flatten().InnerExceptions
                    |> Seq.filter (fun failure -> not (failure :? ObjectDisposedException))
                    |> List.ofSeq

                if not (List.isEmpty refusals) then
                    Logging.error name $"a work cancellation callback failed: %O{AggregateException refusals}"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            runtime.Scheduler
        )
    |> ignore

/// Declare that the caller is entering ONE long unit of work that will finish no plugin
/// event while it runs — a first-run impact attribution, a cold discovery — and bound it.
///
/// The stall detector cannot tell a fold that is merely slow from one that will never
/// return, because the two look identical: work owned, nothing `Running`, the host's
/// completed-event counter still. What separates them is not how they look but what will
/// happen next, and only the caller knows that. So it says so, and pays for saying it with
/// a deadline: while the declaration is live and inside `deadline` the work counts as
/// progress; when the deadline expires the operation's own failure is recorded, it stops
/// counting, and the detector names it exactly as it names an undeclared stall.
///
/// Declaring nothing is therefore the SAFE default, not a loophole: an undeclared fold is
/// still caught at the detector's own threshold. A declaration can only move the bound for
/// the region it wraps, and only to a bound it states out loud.
///
/// Dispose to end it. Disposal is idempotent.
let declare
    (store: PluginWorkOwner.Store)
    (schedule: TimeSpan -> (unit -> unit) -> IDisposable)
    (name: string)
    (deadline: TimeSpan)
    : IDisposable =
    requireBounded deadline
    let identity = store.BeginOperation(name, deadline)

    let timer =
        schedule deadline (fun () ->
            store.FailOperation(
                identity,
                TimeoutException(
                    $"declared bounded work '%s{name}' overran its %O{deadline} deadline without returning"
                )
            )
            |> ignore)

    let mutable ended = 0

    { new IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&ended, 1) = 0 then
                // Disarm first: a callback that fires after the operation is retired
                // cannot reopen it, and `FailOperation` refuses it.
                timer.Dispose()
                store.EndOperation identity }

/// Where a `Countdown` is.
[<NoComparison; NoEquality>]
type private CountdownPhase =
    | Counting of timer: IDisposable
    /// It ran out. Its timer is still to be released.
    | RanOut of timer: IDisposable
    | Released

/// A deadline that calls `expire` `deadline` after its start or its last restart.
/// Construction raises what `runtime.Schedule` raises.
///
/// A timer already calling back when it is disposed still calls. One that a restart replaced is
/// ignored here. One that a release overtook reaches `expire`, whose owner refuses it.
type private Countdown(runtime: AsyncRuntime.Runtime, deadline: TimeSpan, expire: unit -> unit) =
    let gate = Lock()
    let mutable phase = Released
    // Restarts so far: which timer is the current one.
    let mutable round = 0

    let arm (armedIn: int) : IDisposable =
        runtime.Schedule deadline (fun () ->
            let current =
                Locking.locked gate (fun () ->
                    match phase with
                    | Counting timer when armedIn = round -> phase <- RanOut timer
                    | Counting _
                    | RanOut _
                    | Released -> ()

                    armedIn = round)

            if current then
                expire ())

    // Under the gate, so a timer due at once waits until it is recorded.
    do Locking.locked gate (fun () -> phase <- Counting(arm round))

    /// Count the whole deadline again from now. One that ran out or was released stays so.
    member _.Restart() =
        Locking.locked gate (fun () ->
            match phase with
            | Counting timer ->
                let next = arm (round + 1)
                round <- round + 1
                phase <- Counting next
                timer.Dispose()
            | RanOut _
            | Released -> ())

    /// Stop counting and dispose the timer. The second call does nothing.
    member _.Release() =
        let last =
            Locking.locked gate (fun () ->
                let last = phase
                phase <- Released
                last)

        match last with
        | Counting timer
        | RanOut timer -> timer.Dispose()
        | Released -> ()

/// Run one piece of external work under a finite deadline and a child-process scope.
///
/// - `work` is given a function that notes its progress: the deadline then counts again from
///   that moment. Work that never calls it has `deadline` in total. Progress after the
///   deadline expired takes nothing back.
/// - `runtime.Schedule` arms the deadline before `work` is invoked, so a callback that blocks
///   before returning its computation is still covered. A scheduler that fails settles
///   the operation with that failure and never invokes `work`.
/// - When the deadline expires, `onDeadline` records it and the work's token is
///   cancelled. A failing `onDeadline` is logged and cancellation still happens.
/// - `finish` receives the outcome after the work and its children are torn down, while
///   the deadline is still armed. It is given the deadline's release, so completion
///   notification stays covered by the deadline until `finish` releases it.
/// - A work token cancelled for any reason refuses a successful outcome, and so does `ct`
///   cancelled before the work returned, even while its link to the work token is pending.
let execute
    (name: string)
    (deadline: TimeSpan)
    (runtime: AsyncRuntime.Runtime)
    (onDeadline: exn -> unit)
    (ct: CancellationToken)
    (work: (unit -> unit) -> CancellationToken -> Async<'Result>)
    (finish: Result<'Result, exn> -> (unit -> unit) -> 'Finished)
    : Async<'Finished> =
    async {
        requireBounded deadline
        use cancellation = CancellationTokenSource.CreateLinkedTokenSource ct

        let expire () =
            try
                onDeadline (
                    TimeoutException
                        $"%s{name} exceeded its %O{deadline} work deadline, counted from its start or its last progress"
                )
            with failure ->
                Logging.error name $"recording the work deadline failed: %O{failure}"

            requestCancellation runtime name cancellation

        let armed =
            try
                Ok(Countdown(runtime, deadline, expire))
            with failure ->
                Error failure

        match armed with
        | Error failure -> return finish (Error failure) ignore
        | Ok countdown ->
            try
                let! outcome =
                    async {
                        try
                            let! result =
                                ProcessRegistry.withChildScopeAsync
                                    cancellation.Token
                                    (async {
                                        cancellation.Token.ThrowIfCancellationRequested()
                                        let! result = work countdown.Restart cancellation.Token
                                        // The owner too: `CancelAsync` marks `ct` at once but cancels this
                                        // linked source from a pool callback, which may not have run yet
                                        // (AUTOMATION-1509).
                                        ct.ThrowIfCancellationRequested()
                                        cancellation.Token.ThrowIfCancellationRequested()
                                        return result
                                    })

                            return Ok result
                        with failure ->
                            return Error failure
                    }

                return finish outcome countdown.Release
            finally
                // `finish` may have released it already.
                countdown.Release()
    }

[<NoComparison; NoEquality>]
type private Request<'Request> =
    { Id: WorkId
      Value: 'Request
      Cancellation: CancellationTokenSource
      Receipt: TaskCompletionSource<unit> }

/// Where a queue's work is. `queued` requests wait behind `active`, oldest first.
[<NoComparison; NoEquality>]
type private Phase<'Request> =
    /// Nothing is admitted.
    | Resting
    /// `active`'s callback is live.
    | Running of active: Request<'Request> * queued: Request<'Request> list
    /// `active`'s callback returned. Its result is published; its completion notification
    /// and deadline teardown are still owned.
    | Finishing of active: Request<'Request> * queued: Request<'Request> list

[<NoComparison; NoEquality>]
type private Core<'State, 'Request> =
    {
        State: 'State
        Phase: Phase<'Request>
        Closed: bool
        Completed: int64
        /// The last attempt's failure, or a deadline recorded against the active request.
        /// A new attempt clears it.
        Failure: exn option
    }

let private queueOf phase =
    match phase with
    | Resting -> None, []
    | Running(active, queued)
    | Finishing(active, queued) -> Some active, queued

let private withQueue queued phase =
    match phase with
    | Resting -> Resting
    | Running(active, _) -> Running(active, queued)
    | Finishing(active, _) -> Finishing(active, queued)

/// The request `id` and the requests queued behind it, while `id` is the active request.
/// Refused for any other identity, so a late or foreign callback cannot change ownership.
let private live (name: string) (id: WorkId) phase =
    match phase with
    | Running(active, queued)
    | Finishing(active, queued) when active.Id = id -> active, queued
    | _ -> invalidOp $"%s{name}: the work is not live under this identity; it is foreign or already retired"

/// What a queue's work can say about its request while the request is live.
[<NoComparison; NoEquality>]
type Live<'State> =
    {
        /// Replace the queue's published state.
        Publish: 'State -> unit
        /// Note that the work just made progress: its deadline counts again from now.
        NoteProgress: unit -> unit
    }

/// A serial queue of external work.
///
/// - `beginWork` runs inside the store's writer when a request becomes active, and its
///   state is published with the admission. A `beginWork` that throws refuses the
///   admission; one that throws while handing the queue to a successor stops the queue.
/// - `work` receives the published state, the request, a token and its `Live` request.
///   `deadline` counts from the request's start, and again from each `NoteProgress`.
/// - `failed` folds a failure into the state.
/// - `completed` is notified after a successful result is published and before the
///   request retires. A failing notification fails the request.
type Queue<'State, 'Request>
    (
        store: Store,
        name: string,
        initial: 'State,
        deadline: TimeSpan,
        beginWork: 'State -> 'Request -> 'State,
        failed: 'State -> exn -> 'State,
        completed: 'State -> unit,
        work: 'State -> 'Request -> CancellationToken -> Live<'State> -> Async<'State>
    ) =
    do requireBounded deadline

    // Requests arrive from RPC handlers, watcher threads and tests, each with its own
    // execution context. Workers run in the context the queue was constructed in, so a
    // child process a request spawns registers with the owner's process registry rather
    // than the caller's.
    let ownerContext = ExecutionContext.Capture()
    // The store's runtime: its deadlines, its worker tasks and its waits.
    let runtime = store.Runtime

    let handle =
        store.Register(
            name,
            { State = initial
              Phase = Resting
              Closed = false
              Completed = 0L
              Failure = None },
            fun core ->
                RowStatus.ofSupervisedWork
                    (fst (queueOf core.Phase)).IsSome
                    core.Completed
                    (core.Failure |> Option.map OperationFailure)
        )

    let change transition =
        store.Change(handle, fun _ core -> transition core)

    // A change whose effect the writer runs right after its publication (`Store.ChangeThen`).
    let changeThen transition =
        store.ChangeThen(handle, fun _ core -> transition core)

    // `Task.Run`, on the runtime's scheduler.
    let start (body: unit -> unit) : Task =
        Task.Factory.StartNew(
            Action body,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            runtime.Scheduler
        )

    let launch (body: unit -> unit) : Task =
        match ownerContext with
        | null -> start body
        | context ->
            let launched = ref Task.CompletedTask

            ExecutionContext.Run(context.CreateCopy(), ContextCallback(fun _ -> launched.Value <- start body), null)

            launched.Value

    let publish (id: WorkId) (state: 'State) =
        change (fun core ->
            live name id core.Phase |> ignore
            { core with State = state }, ())

    // Runs on the deadline's timer. A writer slower than the bound keeps the transition;
    // the timeout it raises here is logged by `execute`, which still cancels the work.
    let markDeadline (request: Request<'Request>) (failure: exn) =
        task {
            let! marked =
                store.ChangeAsync(
                    handle,
                    fun _ core ->
                        match core.Phase with
                        | Running(active, _)
                        | Finishing(active, _) when active.Id = request.Id -> { core with Failure = Some failure }, true
                        | _ -> core, false
                )

            if marked then
                Logging.error name failure.Message
        }
        |> waitWithin runtime AdmissionBound

    // A worker task can only fault inside `finish`, before its request retires: a
    // `failed` or successor `beginWork` that throws in the writer. Nothing runs under the
    // request any more, so it and everything queued behind it settle with the failure,
    // and the queue admits nothing further.
    let faultWorker (request: Request<'Request>) (failure: exn) =
        Logging.error name $"the supervised worker failed and closed its queue: %O{failure}"

        let retired =
            changeThen (fun core ->
                let active, queued = live name request.Id core.Phase

                { core with
                    Phase = Resting
                    Closed = true
                    Failure = Some failure },
                active :: queued,
                // Set by the writer right after this publication, so no receipt is unset once it
                // reads as rest (AUTOMATION-1781).
                fun () ->
                    for pending in active :: queued do
                        pending.Receipt.TrySetException failure |> ignore)

        for pending in retired do
            pending.Cancellation.Dispose()

    let rec start (request: Request<'Request>) (state: 'State) =
        let finish (outcome: Result<'State, exn>) (releaseDeadline: unit -> unit) =
            let delivered =
                change (fun core ->
                    let active, queued = live name request.Id core.Phase

                    let delivered =
                        match core.Failure with
                        | Some deadlineFailure -> Error deadlineFailure
                        | None -> outcome

                    let state =
                        match delivered with
                        | Ok state -> state
                        | Error failure -> failed core.State failure

                    { core with
                        State = state
                        Phase = Finishing(active, queued) },
                    delivered)

            let notified =
                delivered
                |> Result.bind (fun state ->
                    try
                        completed state
                        Ok state
                    with failure ->
                        Logging.error name $"the completion notification failed: %O{failure}"
                        Error failure)

            let settled =
                try
                    releaseDeadline ()
                    notified
                with failure ->
                    Logging.error name $"releasing the work deadline failed: %O{failure}"
                    notified |> Result.bind (fun _ -> Error failure)

            // Retirement and the successor's admission are one publication, and the
            // predecessor's receipt is set inside it.
            let successor =
                changeThen (fun core ->
                    let _, queued = live name request.Id core.Phase

                    let final =
                        match core.Failure with
                        | Some deadlineFailure -> Error deadlineFailure
                        | None -> settled

                    let state =
                        match delivered, final with
                        | Ok _, Error failure -> failed core.State failure
                        | _ -> core.State

                    let retired =
                        { core with
                            State = state
                            Completed = core.Completed + 1L
                            Failure =
                                match final with
                                | Ok _ -> None
                                | Error failure -> Some failure }

                    let handedOver, successor =
                        match queued with
                        | [] -> { retired with Phase = Resting }, None
                        | next :: rest ->
                            let begun = beginWork state next.Value

                            { retired with
                                State = begun
                                Phase = Running(next, rest)
                                Failure = None },
                            Some(next, begun)

                    // Set by the writer right after this publication, so it is set before anything can
                    // read the retirement as rest (AUTOMATION-1781). A successor's `beginWork` that
                    // throws publishes nothing and leaves it to `faultWorker`, unset.
                    handedOver,
                    successor,
                    fun () ->
                        match final with
                        | Ok _ -> request.Receipt.TrySetResult(()) |> ignore
                        | Error failure -> request.Receipt.TrySetException failure |> ignore)

            request.Cancellation.Dispose()
            successor |> Option.iter (fun (next, begun) -> start next begun)

        let running =
            launch (fun () ->
                execute
                    name
                    deadline
                    runtime
                    (markDeadline request)
                    request.Cancellation.Token
                    (fun noteProgress token ->
                        work
                            state
                            request.Value
                            token
                            { Publish = publish request.Id
                              NoteProgress = noteProgress })
                    finish
                |> runtime.RunSynchronously)

        running.ContinueWith(
            (fun (faulted: Task) -> faultWorker request (faulted.Exception.GetBaseException())),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            runtime.Scheduler
        )
        |> ignore

    /// The published state.
    member _.State: 'State = (store.Read handle).State

    /// Admit `value`. The result resolves once the admission is published: `Ok` carries
    /// the request's receipt, `Error` the refusal (a closed queue, a throwing `beginWork`).
    /// Cancelling `ct` cancels the request's work.
    member _.SubmitAsync(value: 'Request, ct: CancellationToken) : Task<Result<Task<unit>, exn>> =
        ct.ThrowIfCancellationRequested()
        let cancellation = CancellationTokenSource.CreateLinkedTokenSource ct

        let receipt =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        task {
            try
                let! launched =
                    store.ChangeAsync(
                        handle,
                        fun fresh core ->
                            if core.Closed then
                                raise (ObjectDisposedException name)

                            let request =
                                { Id = fresh
                                  Value = value
                                  Cancellation = cancellation
                                  Receipt = receipt }

                            match queueOf core.Phase with
                            | None, _ ->
                                let begun = beginWork core.State value

                                { core with
                                    State = begun
                                    Phase = Running(request, [])
                                    Failure = None },
                                Some(request, begun)
                            | Some _, queued ->
                                { core with
                                    Phase = withQueue (queued @ [ request ]) core.Phase },
                                None
                    )

                launched |> Option.iter (fun (request, begun) -> start request begun)
                return Ok receipt.Task
            with failure ->
                cancellation.Dispose()
                return Error failure
        }

    /// `SubmitAsync`, waiting at most `AdmissionBound` for the admission and raising its
    /// refusal. A timed-out caller does not withdraw the request.
    member this.Submit(value: 'Request, ct: CancellationToken) : Task<unit> =
        match this.SubmitAsync(value, ct) |> waitWithin runtime AdmissionBound with
        | Ok receipt -> receipt
        | Error failure -> raise failure

    /// Close admission. Queued requests settle with `ObjectDisposedException`; the active
    /// callback is asked to cancel and stays owned until it actually returns.
    member _.Close() =
        let closing =
            task {
                let! active, queued =
                    store.ChangeAsyncThen(
                        handle,
                        fun _ core ->
                            let active, queued = queueOf core.Phase

                            { core with
                                Closed = true
                                Phase = withQueue [] core.Phase },
                            (active, queued),
                            // Refused right after the publication that drops them, so no receipt is
                            // unset once the active request's retirement reads as rest (AUTOMATION-1781).
                            fun () ->
                                queued
                                |> List.iter (fun request ->
                                    request.Receipt.TrySetException(ObjectDisposedException name) |> ignore)
                    )

                // `List.iter`, not `for`: a `for` in a task CE disposes its enumerator behind a
                // null check that no list enumerator can take (AUTOMATION-1601).
                queued |> List.iter (fun request -> request.Cancellation.Dispose())

                active
                |> Option.iter (fun request -> requestCancellation runtime name request.Cancellation)
            }

        closing |> waitWithin runtime AdmissionBound

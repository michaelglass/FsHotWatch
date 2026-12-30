/// Work ownership for plugins and host operations.
///
/// A `Store` is the only writer. It owns one mailbox and publishes one immutable
/// `HostSnapshot` per accepted change. Readers take the published reference; no read
/// goes through the mailbox. A plugin `Owner` is a typed capability for one row of that
/// publication.
///
/// Owner transitions are pure: each takes a snapshot and returns the next snapshot, its
/// result, and the effects that follow publication (delivering a queued intent, settling
/// receipts). The store publishes; the owner runs the effects afterwards, outside the
/// writer. A receipt therefore never completes before the state it acknowledges is
/// visible, and a successor is owned before its predecessor's receipt completes.
///
/// `PluginFramework` and `PluginHost` publish through this module (ADR-029).
module internal FsHotWatch.PluginWorkOwner

open System
open System.Threading
open System.Threading.Tasks

/// A capability for one admitted piece of work. Only a store mints one, from its own
/// identity and a publication serial, so it cannot be forged and an identity from a
/// different store never matches.
[<Struct>]
type WorkId = private WorkId of store: Guid * serial: int64

[<NoComparison; NoEquality>]
type OwnerFailure =
    | UpdateFailure of exn
    | CommitFailure of exn
    | RunFailure of exn
    | OperationFailure of exn
    | ExecutorFailure of exn

    member this.Exception =
        match this with
        | UpdateFailure failure
        | CommitFailure failure
        | RunFailure failure
        | OperationFailure failure
        | ExecutorFailure failure -> failure

/// The failures an event's own fold can report. An executor failure is not one of them:
/// it retires every event at once, through `Owner.FaultExecutor`.
[<NoComparison; NoEquality>]
type EventFailure =
    | UpdateFailed of exn
    | CommitFailed of exn

/// What one row contributes to the host's rest, completion and fault answers. A row's
/// projection runs inside the same publication as its value, so the two cannot disagree.
[<NoComparison; NoEquality>]
type RowStatus =
    {
        Busy: bool
        Completed: int64
        Failure: OwnerFailure option
        /// The test evidence this row's state holds, projected WITH the state, inside the
        /// same publication. A row whose state holds none leaves it `None`.
        Evidence: Events.EarnedEvidence option
        /// The analysis-only evidence this row's state holds, projected the same way.
        Analysis: Events.AnalysisEvidence option
        /// The completed build failure this row's state holds, projected the same way. A
        /// red build earns no receipt of either kind, and is still an answer about the
        /// model it failed under.
        BuildFailure: Events.CompletedBuildFailure option
        /// Whether this row's state is one that MINTS a receipt (test or analysis) at all.
        /// A host with no such row offers no receipts, and a reader must not mistake that
        /// for a row that owed one and produced nothing. A state that can hold only a
        /// `BuildFailure` mints no receipt, so it offers none.
        OffersEvidence: bool
        /// Is this row's work BOUNDED — run under a finite deadline that will fail it if
        /// it overruns (`SupervisedWork`)? An ordinary event fold is not: nothing will
        /// ever time it out, so a fold that never returns is indistinguishable from one
        /// that is merely slow, and the stall detector is the only thing that names it.
        Supervised: bool
        /// Events admitted to this row and not yet committed: the backlog its next fold
        /// waits behind. A result handed to a plugin's mailbox waits behind exactly these.
        Pending: int
        /// Does this row hold an exclusive run's key: a live worker, or a finished worker
        /// whose result fold has not committed? Work that folds against checker state it
        /// started under must not have that state dropped beneath it.
        HoldsExclusive: bool
    }

module RowStatus =
    /// The projection of a row that holds no evidence: a supervised queue, a debounced
    /// input, a fixture row.
    let ofWork (busy: bool) (completed: int64) (failure: OwnerFailure option) : RowStatus =
        { Busy = busy
          Completed = completed
          Failure = failure
          Evidence = None
          Analysis = None
          BuildFailure = None
          OffersEvidence = false
          Supervised = false
          Pending = 0
          HoldsExclusive = false }

    /// The projection of a row whose work runs under a finite deadline. Live work here is
    /// WORKING, not stalled: if it overruns, its own deadline records the failure.
    let ofSupervisedWork (busy: bool) (completed: int64) (failure: OwnerFailure option) : RowStatus =
        { ofWork busy completed failure with
            Supervised = true }

[<NoComparison; NoEquality>]
type private Row =
    { Name: string
      Value: obj
      Status: RowStatus }

[<NoComparison; NoEquality>]
type private Operation =
    {
        Name: string
        Failure: exn option
        /// Is this operation BOUNDED — declared to run under a finite deadline that will
        /// fail it if it overruns? An ordinary host operation (a dispatch fan-out, a
        /// preprocessor pass) is not.
        Bounded: bool
        /// When the operation began, so a reader can say how long it has been in flight.
        StartedAt: DateTime
        /// The deadline a bounded operation declared over itself, when it declared one.
        Deadline: TimeSpan option
    }

/// A typed capability for one row. Only `Store.Register` creates one.
[<NoComparison; NoEquality>]
type RowHandle<'T> =
    private
        { StoreId: Guid
          Key: WorkId
          Project: 'T -> RowStatus }

[<NoComparison; NoEquality>]
type HostSnapshot =
    private
        {
            Identity: Guid
            Published: int64
            Rows: Map<WorkId, Row>
            Operations: Map<WorkId, Operation>
            SettledFailures: Map<WorkId, string * exn>
            Observers: Set<WorkId>
            Model: ProjectModel.Observation
            ModelFiles: (int64 * Set<Events.AbsFilePath>) option
            /// The available model's per-project compile-input identities, when known. No
            /// generation of its own: it is only ever published together with `Model`, so it
            /// is always about the model beside it.
            ModelInputs: Map<string, string> option
            /// The compiler options of every project of the available model, when known.
            /// Published together with `Model`, as `ModelInputs` is.
            ModelOptions: FSharp.Compiler.CodeAnalysis.FSharpProjectOptions list option
        }

    /// Increases by one with every publication.
    member this.Version = this.Published

    /// How many clients are watching this host right now. A watcher is a reason not to
    /// exit for idleness; it is NOT work, so it never makes the host busy.
    member this.ObserverCount = this.Observers.Count

    /// The test evidence the rows hold, read from this publication. A row's evidence and its
    /// work are published together, so a reader can never see one without the other.
    ///
    /// Evidence earned under an earlier model is read as evidence about this one when
    /// every project it vouches for compiles from the same inputs under both
    /// (`EarnedEvidence.forModel`); a re-discovery that changed only an unrelated project
    /// does not take it away.
    member this.Evidence: Events.EarnedEvidence list =
        let current =
            match this.Model with
            | ProjectModel.Observation.Available model -> Some(model.Generation, this.ModelInputs)
            | ProjectModel.Observation.Unobserved
            | ProjectModel.Observation.Rediscovering _
            | ProjectModel.Observation.Unavailable _ -> None

        this.Rows
        |> Map.toList
        |> List.choose (fun (_, row) -> row.Status.Evidence)
        |> List.map (fun evidence ->
            match current with
            | Some(generation, inputs) ->
                Events.EarnedEvidence.forModel generation inputs evidence
                |> Option.defaultValue evidence
            | None -> evidence)

    /// The analysis-only evidence the rows hold, read from this publication.
    member this.AnalysisEvidence: Events.AnalysisEvidence list =
        this.Rows |> Map.toList |> List.choose (fun (_, row) -> row.Status.Analysis)

    /// The completed build failures the rows hold, read from this publication.
    member this.CompletedFailures: Events.CompletedBuildFailure list =
        this.Rows |> Map.toList |> List.choose (fun (_, row) -> row.Status.BuildFailure)

    /// Is any BOUNDED operation live and still inside its deadline? Such an operation is
    /// working, however quiet it looks: a cold discovery can own work for minutes while no
    /// plugin event completes anywhere. Once it overruns, its own deadline records the
    /// failure and it stops counting here — so a hung one is still named, and only the
    /// work nothing will ever time out is left to the stall detector.
    member this.SupervisedWorkInFlight =
        this.Rows
        |> Map.exists (fun _ row -> row.Status.Supervised && row.Status.Busy && row.Status.Failure.IsNone)
        || this.Operations
           |> Map.exists (fun _ operation -> operation.Bounded && operation.Failure.IsNone)

    /// Does any row mint evidence? A host with none — an embedder that registers no
    /// evidence-minting plugin — offers no receipts, which is not the same as owing one.
    member this.OffersEvidence =
        this.Rows |> Map.exists (fun _ row -> row.Status.OffersEvidence)

    /// Every host operation still in flight and not failed: its name, when it began,
    /// and the deadline it declared, if any. What a wait or a wedge line names as the
    /// thing being waited on.
    member this.OperationsInFlight: (string * DateTime * TimeSpan option) list =
        this.Operations
        |> Map.toList
        |> List.filter (fun (_, operation) -> operation.Failure.IsNone)
        |> List.map (fun (_, operation) -> operation.Name, operation.StartedAt, operation.Deadline)

    /// Every BOUNDED host operation still live whose declared deadline has recorded a
    /// failure: its name, when it began, and that deadline. The work has not returned, and
    /// it said how long it would take, so a wedge line names it as the work that overran
    /// rather than as a lost hand-off.
    member this.OverranOperations: (string * DateTime * TimeSpan option) list =
        this.Operations
        |> Map.toList
        |> List.filter (fun (_, operation) -> operation.Bounded && operation.Failure.IsSome)
        |> List.map (fun (_, operation) -> operation.Name, operation.StartedAt, operation.Deadline)

    /// Whether the plugin `name` owns work: an event admitted and not yet committed, or a run.
    /// True from the moment the event is emitted, before the plugin has reported `Running`.
    member this.IsPluginBusy(name: string) : bool =
        this.Rows |> Map.exists (fun _ row -> row.Name = name && row.Status.Busy)

    /// Events admitted to the rows named `name` and not yet committed.
    member this.PendingEventsOf(name: string) : int =
        this.Rows
        |> Map.toList
        |> List.sumBy (fun (_, row) -> if row.Name = name then row.Status.Pending else 0)

    /// The project model this publication was made under.
    member this.ProjectModel = this.Model

    /// The checkable files of the available model, paired with its generation. `None`
    /// whenever the model is not available: membership never outlives its model.
    member this.ProjectModelFiles = this.ModelFiles

    /// Each project's compile-input identity under the available model
    /// (`ProjectModel.ProjectInputs`), paired with its generation. `None` whenever the model
    /// is not available, or was published without them.
    member this.ProjectModelInputs =
        match this.Model with
        | ProjectModel.Observation.Available model ->
            this.ModelInputs |> Option.map (fun inputs -> model.Generation, inputs)
        | ProjectModel.Observation.Unobserved
        | ProjectModel.Observation.Rediscovering _
        | ProjectModel.Observation.Unavailable _ -> None

    /// The compiler options of every project of the available model, paired with its
    /// generation: the whole model or nothing, never the part of it checked so far. `None`
    /// whenever the model is not available, or was published without them.
    member this.ProjectModelOptions =
        match this.Model with
        | ProjectModel.Observation.Available model ->
            this.ModelOptions |> Option.map (fun options -> model.Generation, options)
        | ProjectModel.Observation.Unobserved
        | ProjectModel.Observation.Rediscovering _
        | ProjectModel.Observation.Unavailable _ -> None

    member this.IsBusy =
        not this.Operations.IsEmpty
        || (this.Rows |> Map.exists (fun _ row -> row.Status.Busy))

    member this.BusyNames =
        [ yield! this.Operations |> Map.toList |> List.map (fun (_, operation) -> operation.Name)
          yield!
              this.Rows
              |> Map.toList
              |> List.filter (fun (_, row) -> row.Status.Busy)
              |> List.map (fun (_, row) -> row.Name) ]
        |> List.distinct

    member this.CompletedEvents =
        this.Rows |> Map.toList |> List.sumBy (fun (_, row) -> row.Status.Completed)

    /// The names of the rows holding an exclusive run (`RowStatus.HoldsExclusive`).
    member this.ExclusiveHolders =
        this.Rows
        |> Map.toList
        |> List.filter (fun (_, row) -> row.Status.HoldsExclusive)
        |> List.map (fun (_, row) -> row.Name)
        |> List.distinct

    /// Events committed by the rows registered under `name`.
    member this.CompletedEventsOf(name: string) =
        this.Rows
        |> Map.toList
        |> List.sumBy (fun (_, row) -> if row.Name = name then row.Status.Completed else 0L)

    member private this.HostFailures =
        let live =
            this.Operations
            |> Map.toList
            |> List.choose (fun (_, operation) ->
                operation.Failure |> Option.map (fun failure -> operation.Name, failure))

        live @ (this.SettledFailures |> Map.toList |> List.map snd)

    member private this.RowFailures(select: OwnerFailure -> exn option) =
        this.Rows
        |> Map.toList
        |> List.choose (fun (_, row) ->
            row.Status.Failure
            |> Option.bind select
            |> Option.map (fun failure -> row.Name, failure))

    member this.Faults =
        this.HostFailures @ this.RowFailures(fun failure -> Some failure.Exception)

    member this.ExecutorFaults =
        this.RowFailures(fun failure ->
            match failure with
            | ExecutorFailure failure -> Some failure
            | _ -> None)

    member this.OperationFaults =
        this.HostFailures
        @ this.RowFailures(fun failure ->
            match failure with
            | OperationFailure failure -> Some failure
            | _ -> None)

    /// Read a row from this pinned publication.
    member this.Row(handle: RowHandle<'T>) : 'T =
        if handle.StoreId <> this.Identity then
            invalidOp "Row handle belongs to a different store"

        unbox<'T> (Map.find handle.Key this.Rows).Value

[<NoComparison; NoEquality>]
type private Mutation =
    | Mutation of
        change: (WorkId -> HostSnapshot -> HostSnapshot * obj * (unit -> unit)) *
        reply: TaskCompletionSource<obj>

/// The single writer. Each change receives a freshly minted `WorkId` it may use for a
/// new obligation. A change that throws publishes nothing and fails only its own reply.
///
/// Changes are bounded in-memory transitions, published one at a time in posting order.
/// A change that waits on this store deadlocks it.
///
/// A caller that waits for its change synchronously publishes the queue itself when no
/// writer is running, rather than waiting for a pool thread to do it. Such callers can
/// hold a lock that pool callbacks queue on: the scan emits each checked file under the
/// discovery lock. A writer that needed a pool thread would wait behind those callbacks
/// while they wait for it, and the pool gives each thread it adds to the next callback in
/// the queue. A change posted asynchronously is published by a writer on the pool.
///
/// `runtime` dispatches that writer and keeps a synchronous caller's wait. Tests pass their
/// own to decide when the writer runs relative to the poster, so the interleavings a pool
/// only produces by chance (a writer that publishes before the poster awaits, a second post
/// finding a writer already posted, a posted writer finding another writer running) are
/// each reached on purpose (AUTOMATION-1601, AUTOMATION-1695).
///
/// `onPublished` sees every publication, on the writer, right after it becomes visible and its
/// change's effect has run, and before its reply settles or anything else runs: the one point
/// at which a reader can see a publication that later statements have not caught up with.
/// Tests check invariants there (AUTOMATION-1781: a row that reads at rest has settled every
/// receipt it retired). Production passes `ignore`. It must not throw or wait.
type Store(runtime: AsyncRuntime.Runtime, onPublished: HostSnapshot -> unit) =
    let identity = Guid.NewGuid()

    let mutable published =
        { Identity = identity
          Published = 0L
          Rows = Map.empty
          Operations = Map.empty
          SettledFailures = Map.empty
          Observers = Set.empty
          Model = ProjectModel.Observation.Unobserved
          ModelFiles = None
          ModelInputs = None
          ModelOptions = None }

    let queueGate = Lock()
    let queued = Collections.Generic.Queue<Mutation>()
    // A writer is publishing the queue. At most one is, so changes publish in order.
    let mutable writing = false
    // A pool item that will publish the queue is posted and has not started.
    let mutable writerPosted = false

    let publish (Mutation(change, reply)) =
        let current = published
        let version = current.Published + 1L

        try
            let next, result, after = change (WorkId(identity, version)) current
            let snapshot = { next with Published = version }
            Volatile.Write(&published, snapshot)
            after ()
            onPublished snapshot
            reply.TrySetResult(result) |> ignore
        with failure ->
            reply.TrySetException(failure) |> ignore

    // The writer's next change, or `None` once the queue is empty, when it stops being
    // the writer.
    let takeNext () =
        Locking.locked queueGate (fun () ->
            if queued.Count = 0 then
                writing <- false
                None
            else
                Some(queued.Dequeue()))

    // Run by the writer: publish until the queue is empty.
    let publishQueued () =
        let mutable next = takeNext ()

        while next.IsSome do
            publish next.Value
            next <- takeNext ()

    // A synchronous caller may have become the writer, or published the whole queue,
    // since this was posted.
    let writeOnPool () =
        let claimed =
            Locking.locked queueGate (fun () ->
                writerPosted <- false

                if writing then
                    false
                else
                    writing <- true
                    true)

        if claimed then
            publishQueued ()

    let post
        (synchronous: bool)
        (change: WorkId -> HostSnapshot -> HostSnapshot * 'Result * (unit -> unit))
        : Task<obj> =
        let reply =
            TaskCompletionSource<obj>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutation =
            Mutation(
                (fun fresh snapshot ->
                    let next, result, after = change fresh snapshot
                    next, box result, after),
                reply
            )

        let writeHere, postWriter =
            Locking.locked queueGate (fun () ->
                queued.Enqueue mutation

                if writing then
                    false, false
                elif synchronous then
                    writing <- true
                    true, false
                elif writerPosted then
                    false, false
                else
                    writerPosted <- true
                    false, true)

        if writeHere then
            publishQueued ()
        elif postWriter then
            runtime.Dispatch writeOnPool

        reply.Task

    // A change with nothing to run after its publication.
    let plain (change: WorkId -> HostSnapshot -> HostSnapshot * 'Result) =
        fun fresh snapshot ->
            let next, result = change fresh snapshot
            next, result, ignore

    let changeAsyncThen (change: WorkId -> HostSnapshot -> HostSnapshot * 'Result * (unit -> unit)) : Task<'Result> =
        let published = post false change

        task {
            let! result = published
            return unbox<'Result> result
        }

    // An internal transition waits for its actual publication. A caller that stopped
    // waiting could not roll the queued change back, and would lose its effects. It waits
    // on the reply itself, which a writer that is already running completes: a
    // continuation would need a pool thread to run.
    let changeThen (transition: WorkId -> HostSnapshot -> HostSnapshot * 'Result * (unit -> unit)) : 'Result =
        let reply = post true transition
        runtime.Wait Timeout.InfiniteTimeSpan reply |> ignore
        reply.GetAwaiter().GetResult() |> unbox<'Result>

    let change (transition: WorkId -> HostSnapshot -> HostSnapshot * 'Result) : 'Result = changeThen (plain transition)

    let rowChangeThen (handle: RowHandle<'T>) (transition: WorkId -> 'T -> 'T * 'Result * (unit -> unit)) =
        fun fresh (snapshot: HostSnapshot) ->
            let next, result, after = transition fresh (snapshot.Row handle)
            let row = Map.find handle.Key snapshot.Rows

            { snapshot with
                Rows =
                    Map.add
                        handle.Key
                        { row with
                            Value = box next
                            Status = handle.Project next }
                        snapshot.Rows },
            result,
            after

    let rowChange (handle: RowHandle<'T>) (transition: WorkId -> 'T -> 'T * 'Result) =
        rowChangeThen handle (fun fresh value ->
            let next, result = transition fresh value
            next, result, ignore)

    /// A store on `runtime` whose publications nobody observes.
    new(runtime: AsyncRuntime.Runtime) = Store(runtime, ignore)

    /// A store whose posted writer runs on the thread pool.
    new() = Store(AsyncRuntime.pool, ignore)

    member _.Snapshot: HostSnapshot = Volatile.Read(&published)

    /// The timing sources of this store, and of the work queues built on it: one host, one
    /// runtime, so a simulated store never drives work on the real pool.
    member _.Runtime: AsyncRuntime.Runtime = runtime

    /// Publish a model observation whose checkable membership is not known.
    member _.PublishProjectModel(observation: ProjectModel.Observation) =
        change (fun _ snapshot ->
            { snapshot with
                Model = observation
                ModelFiles = None
                ModelInputs = None
                ModelOptions = None },
            ())

    /// Publish a model observation and, when it is available, its checkable files. Both
    /// change in one publication, so no reader sees the new model with the old membership.
    member this.PublishProjectModelWithFiles(observation: ProjectModel.Observation, files: Set<Events.AbsFilePath>) =
        this.PublishProjectModelWithInputs(observation, files, None)

    /// Publish a model observation with its checkable files and, when known, each
    /// project's compile-input identity (`ProjectModel.ProjectInputs`) and every project's
    /// compiler options. All of them change in one publication.
    member _.PublishProjectModelWithInputs
        (
            observation: ProjectModel.Observation,
            files: Set<Events.AbsFilePath>,
            inputs: Map<string, string> option,
            ?options: FSharp.Compiler.CodeAnalysis.FSharpProjectOptions list
        ) =
        let generation =
            match observation with
            | ProjectModel.Observation.Available model -> Some model.Generation
            | ProjectModel.Observation.Unobserved
            | ProjectModel.Observation.Rediscovering _
            | ProjectModel.Observation.Unavailable _ -> None

        change (fun _ snapshot ->
            { snapshot with
                Model = observation
                ModelFiles = generation |> Option.map (fun generation -> generation, files)
                ModelInputs = generation |> Option.bind (fun _ -> inputs)
                ModelOptions = generation |> Option.bind (fun _ -> options) },
            ())

    /// Changes posted but not yet published. A diagnostic, and a witness for tests that
    /// need to know a change is queued behind a held one.
    member _.PendingChanges = Locking.locked queueGate (fun () -> queued.Count)

    member _.Register<'T>(name: string, initial: 'T, project: 'T -> RowStatus) : RowHandle<'T> =
        change (fun fresh snapshot ->
            let row =
                { Name = name
                  Value = box initial
                  Status = project initial }

            { snapshot with
                Rows = Map.add fresh row snapshot.Rows },
            { StoreId = identity
              Key = fresh
              Project = project })

    member _.Read(handle: RowHandle<'T>) : 'T = Volatile.Read(&published).Row handle

    /// Resolves once the change is published, independent of any caller's wait bound.
    member _.ChangeAsync(handle: RowHandle<'T>, transition: WorkId -> 'T -> 'T * 'Result) : Task<'Result> =
        changeAsyncThen (rowChange handle transition)

    member _.Change(handle: RowHandle<'T>, transition: WorkId -> 'T -> 'T * 'Result) : 'Result =
        changeThen (rowChange handle transition)

    /// `ChangeAsync`, with an effect that runs on the writer right after this change's publication is
    /// visible and before its reply settles or anything else runs. For an effect a reader woken by
    /// it must find published, and that must be done by the time a later publication can be read:
    /// setting a receipt (AUTOMATION-1780). It must not throw or wait.
    member _.ChangeAsyncThen
        (handle: RowHandle<'T>, transition: WorkId -> 'T -> 'T * 'Result * (unit -> unit))
        : Task<'Result> =
        changeAsyncThen (rowChangeThen handle transition)

    /// `Change`, with an effect run as `ChangeAsyncThen` runs it.
    member _.ChangeThen(handle: RowHandle<'T>, transition: WorkId -> 'T -> 'T * 'Result * (unit -> unit)) : 'Result =
        changeThen (rowChangeThen handle transition)

    /// Take a client-observation lease: the host is being watched. The lease inhibits
    /// idle exit and counts as no work at all. Disposing it twice releases it once — a
    /// caller that disposes in a `finally` after a fault does exactly that.
    member _.Observe() : IDisposable =
        let id =
            change (fun fresh snapshot ->
                { snapshot with
                    Observers = Set.add fresh snapshot.Observers },
                fresh)

        let mutable released = 0

        { new IDisposable with
            member _.Dispose() =
                if Interlocked.Exchange(&released, 1) = 0 then
                    change (fun _ snapshot ->
                        { snapshot with
                            Observers = Set.remove id snapshot.Observers },
                        ()) }

    /// Own a named host operation: a preprocessor pass, a dispatch fan-out, a scan.
    /// Starting one clears the retained failures of earlier, finished operations of the
    /// same name. A failure of an overlapping operation that is still live stays.
    member this.BeginOperation(name: string) : WorkId = this.BeginOperation(name, false)

    /// Own a named host operation, saying whether it is BOUNDED — run under a finite
    /// deadline that will fail it if it overruns. Live bounded work is WORKING however
    /// quiet it looks, so the stall detector waits on it; once its deadline records a
    /// failure it stops counting as in flight and the detector names it as before.
    member this.BeginOperation(name: string, bounded: bool) : WorkId =
        this.BeginOperation(name, bounded, None)

    /// Begin a bounded operation that declares `deadline` over itself, so a reader can
    /// say how far into its bound it is.
    member this.BeginOperation(name: string, deadline: TimeSpan) : WorkId =
        this.BeginOperation(name, true, Some deadline)

    member private _.BeginOperation(name: string, bounded: bool, deadline: TimeSpan option) : WorkId =
        let startedAt = DateTime.UtcNow

        change (fun fresh snapshot ->
            { snapshot with
                Operations =
                    Map.add
                        fresh
                        { Name = name
                          Failure = None
                          Bounded = bounded
                          StartedAt = startedAt
                          Deadline = deadline }
                        snapshot.Operations
                SettledFailures = snapshot.SettledFailures |> Map.filter (fun _ (failed, _) -> failed <> name) },
            fresh)

    /// Record the first failure of a live operation. Returns false, and changes nothing,
    /// for an operation this store does not own: a late callback cannot reopen it.
    member _.FailOperation(id: WorkId, failure: exn) : bool =
        change (fun _ snapshot ->
            match Map.tryFind id snapshot.Operations with
            | Some operation ->
                { snapshot with
                    Operations =
                        Map.add
                            id
                            { operation with
                                Failure = operation.Failure |> Option.orElse (Some failure) }
                            snapshot.Operations },
                true
            | None -> snapshot, false)

    /// Retire a live operation. Its failure, if any, stays visible until the next
    /// operation of the same name begins.
    member _.EndOperation(id: WorkId) : unit =
        change (fun _ snapshot ->
            match Map.tryFind id snapshot.Operations with
            | None -> invalidOp "Host operation is foreign to this store or already ended"
            | Some operation ->
                { snapshot with
                    Operations = Map.remove id snapshot.Operations
                    SettledFailures =
                        match operation.Failure with
                        | Some failure -> Map.add id (operation.Name, failure) snapshot.SettledFailures
                        | None -> snapshot.SettledFailures },
                ())

// ---------------------------------------------------------------------------------------
// Plugin owner state
// ---------------------------------------------------------------------------------------

/// Who still needs a piece of exclusive work: its consumer leases.
///
/// Work has one producer and any number of consumers. A consumer the daemon itself
/// stands for — the watcher, a plugin's own event, a result fold — holds a lease nothing
/// releases. A client that asked for the work holds a lease for as long as it is
/// connected; its token fires when the client goes away. Cancelling one consumer never
/// cancels the producer while another still needs it: only when EVERY lease has been
/// released may the work be withdrawn (queued) or cancelled (running, cooperative-safe).
[<NoComparison; NoEquality>]
type ConsumerLeases =
    /// Some consumer the daemon stands for needs this work. Never released.
    | HeldByDaemon
    /// Only these clients need it; each token fires when its client goes away. Never empty.
    | HeldByClients of released: CancellationToken list

/// The consumers the dispatch running on this thread acts for, set only for the span of
/// one synchronous dispatch (`ConsumerLeases.onBehalfOf`). Thread-static, not
/// async-local, so it never flows into work the dispatch starts.
type private DispatchConsumers =
    [<ThreadStatic; DefaultValue>]
    static val mutable private current: ConsumerLeases option

    static member Current
        with get () = DispatchConsumers.current
        and set (value: ConsumerLeases option) = DispatchConsumers.current <- value

module ConsumerLeases =
    /// Dispatch on behalf of `leases`: every event `dispatch` hands a plugin on this
    /// thread is held by them, so the work it sets off is theirs too.
    let onBehalfOf (leases: ConsumerLeases) (dispatch: unit -> 'T) : 'T =
        let prior = DispatchConsumers.Current
        DispatchConsumers.Current <- Some leases

        try
            dispatch ()
        finally
            DispatchConsumers.Current <- prior

    /// Who the event being dispatched now is held by: the daemon, unless the dispatch is
    /// made `onBehalfOf` clients.
    let ofDispatch () : ConsumerLeases =
        match DispatchConsumers.Current with
        | Some leases -> leases
        | None -> HeldByDaemon

    /// The lease of one client, released when `released` fires. A token that can never
    /// fire stands for no client at all, so the daemon holds the work instead.
    let ofClient (released: CancellationToken) =
        if released.CanBeCanceled then
            HeldByClients [ released ]
        else
            HeldByDaemon

    /// Both sets of consumers need the work. The daemon's lease absorbs any client's.
    let merge (first: ConsumerLeases) (second: ConsumerLeases) =
        match first, second with
        | HeldByClients mine, HeldByClients theirs -> HeldByClients(mine @ theirs)
        | _ -> HeldByDaemon

    /// Every consumer has gone: nobody is left to read the work's result.
    let allReleased (leases: ConsumerLeases) =
        match leases with
        | HeldByDaemon -> false
        | HeldByClients tokens -> tokens |> List.forall (fun token -> token.IsCancellationRequested)

    /// A source cancelled once every lease is released, with the registrations that
    /// watch for it. `None` when the daemon holds the work: it is never abandoned.
    let whenAllReleased (leases: ConsumerLeases) : (CancellationTokenSource * IDisposable) option =
        match leases with
        | HeldByDaemon -> None
        | HeldByClients tokens ->
            let abandoned = new CancellationTokenSource()

            // The run disposes `watch` before the source. Disposing a registration waits
            // for a callback already running and stops later ones, so `check` never sees
            // a disposed source.
            let check () =
                if allReleased leases then
                    abandoned.Cancel()

            let registrations = tokens |> List.map (fun token -> token.Register(Action check))

            let watch =
                { new IDisposable with
                    member _.Dispose() =
                        for registration in registrations do
                            registration.Dispose() }

            Some(abandoned, watch)

    /// One token standing for `leases`: it fires once every lease is released, and it
    /// can never fire when the daemon holds the work. A request run under it holds what
    /// it enqueues for exactly those consumers (`ofClient`). The source is never
    /// disposed: the intents and runs it comes to hold register on it for as long as
    /// they live.
    let releasedToken (leases: ConsumerLeases) : CancellationToken =
        match whenAllReleased leases with
        | Some(abandoned, _) -> abandoned.Token
        | None -> CancellationToken.None

/// A command waiting for an exclusive key. It is owned from the moment it is accepted:
/// its receipt settles only after the fold it becomes has been published, or when it is
/// withdrawn because every consumer released its lease.
[<NoComparison; NoEquality>]
type Intent =
    private
        { Id: WorkId
          Coalescing: string option
          Leases: ConsumerLeases
          Deliver: WorkId -> ConsumerLeases -> unit
          Receipt: TaskCompletionSource<unit> }

/// The intents queued behind whatever holds an exclusive key, oldest first.
[<NoComparison; NoEquality>]
type ExclusiveSlot =
    | Running
    | RunningQueued of first: Intent * rest: Intent list

type EventStage =
    /// Admitted, and its update has not published a candidate.
    | Admitted
    /// Its candidate state is published; finalization has not settled it.
    | Prepared

[<NoComparison; NoEquality>]
type PendingEvent =
    private
        { Stage: EventStage
          Receipt: TaskCompletionSource<unit> option }

/// An event that folds a result into an exclusive key: a worker's result, or a delivered
/// intent. Only a worker's result can disprove that worker's earlier failure.
[<NoComparison; NoEquality>]
type Fold =
    private
        { Id: WorkId
          Event: PendingEvent
          IsWorkerResult: bool }

/// What holds an exclusive key. A fold may claim its successor worker before it commits,
/// and that worker may finish before the fold does, so a holder is a run of folds in
/// admission order followed by at most one live worker. Two workers for one key cannot be
/// represented.
[<NoComparison; NoEquality>]
type Holder =
    private
    | Worker of WorkId
    | Folding of first: Fold * later: Fold list * successor: WorkId option

[<NoComparison; NoEquality>]
type Lane =
    private
        { Holder: Holder
          Slot: ExclusiveSlot }

/// Never empty: `phaseOf` is the only constructor, and it answers `Resting` instead.
[<NoComparison; NoEquality>]
type Obligations =
    private
        { Events: Map<WorkId, PendingEvent>
          Lanes: Map<string, Lane> }

[<NoComparison; NoEquality>]
type Phase =
    | Resting
    | Working of Obligations

let private phaseOf events lanes =
    if Map.isEmpty events && Map.isEmpty lanes then
        Resting
    else
        Working { Events = events; Lanes = lanes }

let private obligations phase =
    match phase with
    | Resting -> Map.empty, Map.empty
    | Working work -> work.Events, work.Lanes

let private holdsWorker holder =
    match holder with
    | Worker _
    | Folding(_, _, Some _) -> true
    | Folding(_, _, None) -> false

let private queued slot =
    match slot with
    | Running -> []
    | RunningQueued(first, rest) -> first :: rest

let private slotOf intents =
    match intents with
    | [] -> Running
    | first :: rest -> RunningQueued(first, rest)

/// A failure and the publication that recorded it. Only work admitted after that
/// publication can disprove the failure: an older result folding late cannot.
[<NoComparison; NoEquality>]
type Recorded =
    private
        { Failure: OwnerFailure
          At: WorkId }

[<NoComparison; NoEquality>]
type Snapshot<'State> =
    private
        { Domain: 'State
          Work: Phase
          Committed: int64
          Failed: Recorded option }

    member this.State = this.Domain
    member this.Phase = this.Work
    member this.CompletedEvents = this.Committed
    member this.Failure = this.Failed |> Option.map (fun recorded -> recorded.Failure)
    member this.Fault = this.Failure |> Option.map (fun failure -> failure.Exception)

    member this.ExecutorFault =
        match this.Failure with
        | Some(ExecutorFailure failure) -> Some failure
        | _ -> None

    member this.IsBusy =
        match this.Work with
        | Resting -> false
        | Working _ -> true

    /// A live worker holds `key`. A fold of a finished run does not count.
    member this.IsRunning(key: string) =
        obligations this.Work
        |> snd
        |> Map.tryFind key
        |> Option.exists (fun lane -> holdsWorker lane.Holder)

    /// A finished run's result fold holds `key` and has not published: the run is over,
    /// but the state does not hold its result yet. A published fold still finalizing is
    /// not settling: finalization resolves command replies, and a reader one wakes reads
    /// the state that holds the result. Never true while `IsRunning key` is.
    member this.IsSettling(key: string) =
        obligations this.Work
        |> snd
        |> Map.tryFind key
        |> Option.exists (fun lane ->
            match lane.Holder with
            | Folding(first, later, None) ->
                first :: later
                |> List.exists (fun fold -> fold.IsWorkerResult && fold.Event.Stage = Admitted)
            | _ -> false)

    /// Anything holds `key`: a live worker, or a fold that has not committed. A claim on
    /// a held key is refused.
    member this.IsHeld(key: string) =
        obligations this.Work |> snd |> Map.containsKey key

    member this.HasExclusiveRun =
        obligations this.Work
        |> snd
        |> Map.exists (fun _ lane -> holdsWorker lane.Holder)

    /// Does an exclusive run still owe its verdict? A live worker does, and so does a
    /// finished worker whose result fold has not committed: the run's `Running` stands
    /// until that fold reports the run's terminal. `reporter` is the event asking. A
    /// worker's result fold reporting is that verdict, so it does not count against itself.
    member this.OwesRunVerdict(reporter: WorkId option) =
        obligations this.Work
        |> snd
        |> Map.exists (fun _ lane ->
            match lane.Holder with
            | Folding(first, later, None) ->
                first :: later
                |> List.exists (fun fold -> fold.IsWorkerResult && Some fold.Id <> reporter)
            | holder -> holdsWorker holder)

// ---------------------------------------------------------------------------------------
// Pure transitions
// ---------------------------------------------------------------------------------------

/// Why a capability was refused. A refused transition publishes nothing.
[<RequireQualifiedAccess; NoComparison; NoEquality>]
type private Refusal =
    /// Not owned here: another owner's work, or work already retired.
    | Foreign
    /// Owned here, but by a different kind or stage of work.
    | WrongKind
    /// The executor has failed; it admits no new work.
    | ExecutorStopped of exn

[<NoComparison; NoEquality>]
type private Settlement =
    | Succeed of TaskCompletionSource<unit>
    | Fail of TaskCompletionSource<unit> * exn

/// A transition's publication plus the effects that must follow it. At most one intent is
/// delivered per transition: only a key becoming free hands it on, and it hands it to one.
[<NoComparison; NoEquality>]
type private Step<'State, 'Result> =
    { Next: Snapshot<'State>
      Result: 'Result
      Delivery: Intent option
      Settlements: Settlement list }

let private publish next result =
    Ok
        { Next = next
          Result = result
          Delivery = None
          Settlements = [] }

/// Obligations after rewriting one site, and the intent a freed key hands on to.
type private Rewritten = Map<WorkId, PendingEvent> * Map<string, Lane> * Intent option

[<NoComparison; NoEquality>]
type private Site =
    /// An ordinary event or a fold. Rewrite with `Some` to replace it, `None` to retire it.
    | EventSite of PendingEvent * isWorkerResult: bool * rewrite: (PendingEvent option -> Rewritten)
    /// A live worker. Rewrite with `Some` to replace it by its result fold, `None` to retire it.
    | WorkerSite of rewrite: (Fold option -> Rewritten)

/// A delivered intent is its key's fold. Its receipt is the intent's own.
let private intentFold (intent: Intent) =
    { Id = intent.Id
      Event =
        { Stage = Admitted
          Receipt = Some intent.Receipt }
      IsWorkerResult = false }

/// Store a key's new holder. A key left with no holder passes to its oldest queued
/// intent, which becomes the key's fold in this same publication.
let private release key slot holder lanes =
    match holder, slot with
    | Some held, _ -> Map.add key { Holder = held; Slot = slot } lanes, None
    | None, Running -> Map.remove key lanes, None
    | None, RunningQueued(next, rest) ->
        Map.add
            key
            { Holder = Folding(intentFold next, [], None)
              Slot = slotOf rest }
            lanes,
        Some next

let private foldChain id first later successor (replacement: Fold option) =
    let chain =
        first :: later
        |> List.choose (fun fold -> if fold.Id = id then replacement else Some fold)

    match chain, successor with
    | head :: tail, _ -> Some(Folding(head, tail, successor))
    | [], Some worker -> Some(Worker worker)
    | [], None -> None

let private locate id snapshot : Site option =
    let events, lanes = obligations snapshot.Work

    match Map.tryFind id events with
    | Some pending ->
        let rewrite replacement =
            let events =
                match replacement with
                | Some next -> Map.add id next events
                | None -> Map.remove id events

            events, lanes, None

        Some(EventSite(pending, false, rewrite))
    | None ->
        lanes
        |> Map.toList
        |> List.tryPick (fun (key, lane) ->
            let rewriteHolder holder =
                let lanes, delivery = release key lane.Slot holder lanes
                events, lanes, delivery

            match lane.Holder with
            | Worker worker when worker = id ->
                Some(WorkerSite(fun fold -> rewriteHolder (fold |> Option.map (fun fold -> Folding(fold, [], None)))))
            | Worker _ -> None
            | Folding(first, later, successor) ->
                match first :: later |> List.tryFind (fun fold -> fold.Id = id) with
                | Some fold ->
                    let rewrite replacement =
                        replacement
                        |> Option.map (fun pending -> { fold with Event = pending })
                        |> foldChain id first later successor
                        |> rewriteHolder

                    Some(EventSite(fold.Event, fold.IsWorkerResult, rewrite))
                | None when successor = Some id ->
                    Some(
                        WorkerSite(fun result ->
                            rewriteHolder (Some(Folding(first, later @ Option.toList result, None))))
                    )
                | None -> None)

let private admission (snapshot: Snapshot<'State>) =
    match snapshot.ExecutorFault with
    | Some failure -> Error(Refusal.ExecutorStopped failure)
    | None -> Ok()

let private admitEvent receipt fresh snapshot =
    admission snapshot
    |> Result.bind (fun () ->
        let events, lanes = obligations snapshot.Work
        let pending = { Stage = Admitted; Receipt = receipt }

        publish
            { snapshot with
                Work = phaseOf (Map.add fresh pending events) lanes }
            fresh)

/// Claim `key` for a new worker. The key must be free, or held only by the fold named in
/// `after` with no successor yet: a result fold may launch the next run before it commits.
let private tryClaim key after fresh snapshot =
    admission snapshot
    |> Result.bind (fun () ->
        let events, lanes = obligations snapshot.Work

        let claim holder slot =
            publish
                { snapshot with
                    Work = phaseOf events (Map.add key { Holder = holder; Slot = slot } lanes) }
                (Some fresh)

        match Map.tryFind key lanes, after with
        | None, _ -> claim (Worker fresh) Running
        | Some({ Holder = Folding(fold, [], None) } as lane), Some predecessor when fold.Id = predecessor ->
            claim (Folding(fold, [], Some fresh)) lane.Slot
        | Some _, _ -> publish snapshot None)

/// Accept a command for `key`. A free key delivers it at once as the key's fold. A held key
/// queues it, or, when a queued intent has the same coalescing key, replaces that intent's
/// payload and keeps its place and receipt; its consumers then include this one's. The
/// result names the intent that now carries the command, with its receipt.
let private enqueueIntent key coalescing leases deliver receipt fresh snapshot =
    admission snapshot
    |> Result.bind (fun () ->
        let events, lanes = obligations snapshot.Work

        let intent =
            { Id = fresh
              Coalescing = coalescing
              Leases = leases
              Deliver = deliver
              Receipt = receipt }

        let withLane lane =
            { snapshot with
                Work = phaseOf events (Map.add key lane lanes) }

        match Map.tryFind key lanes with
        | None ->
            Ok
                { Next =
                    withLane
                        { Holder = Folding(intentFold intent, [], None)
                          Slot = Running }
                  Result = fresh, receipt.Task
                  Delivery = Some intent
                  Settlements = [] }
        | Some lane ->
            let pending = queued lane.Slot

            let existing =
                coalescing
                |> Option.bind (fun requested ->
                    pending |> List.tryFind (fun candidate -> candidate.Coalescing = Some requested))

            match existing with
            | Some prior ->
                let replaced =
                    pending
                    |> List.map (fun candidate ->
                        if candidate.Id = prior.Id then
                            { prior with
                                Deliver = deliver
                                Leases = ConsumerLeases.merge prior.Leases leases }
                        else
                            candidate)

                publish (withLane { lane with Slot = slotOf replaced }) (prior.Id, prior.Receipt.Task)
            | None ->
                publish
                    (withLane
                        { lane with
                            Slot = slotOf (pending @ [ intent ]) })
                    (fresh, receipt.Task))

/// Withdraw a queued intent every consumer has released. Its receipt fails: it will
/// never fold. An intent already delivered, or one some consumer still holds, stays.
let private withdrawReleased id snapshot =
    let events, lanes = obligations snapshot.Work

    let found =
        lanes
        |> Map.toList
        |> List.tryPick (fun (key, lane) ->
            queued lane.Slot
            |> List.tryFind (fun intent -> intent.Id = id)
            |> Option.map (fun intent -> key, lane, intent))

    match found with
    | Some(key, lane, intent) when ConsumerLeases.allReleased intent.Leases ->
        let remaining = queued lane.Slot |> List.filter (fun other -> other.Id <> id)

        Ok
            { Next =
                { snapshot with
                    Work = phaseOf events (Map.add key { lane with Slot = slotOf remaining } lanes) }
              Result = true
              Delivery = None
              Settlements =
                [ Fail(intent.Receipt, OperationCanceledException("withdrawn: every consumer released its lease")) ] }
    | _ -> publish snapshot false

let private rewritten snapshot (events, lanes, delivery) =
    { snapshot with
        Work = phaseOf events lanes },
    delivery

let private settledWith (receipt: TaskCompletionSource<unit> option) settlement =
    receipt |> Option.map settlement |> Option.toList

/// Success on an event clears only a failure that event disproves: one recorded before the
/// event was admitted, of a kind the event's success speaks to.
let private recovered (id: WorkId) isWorkerResult preparedCommit failed =
    match failed with
    | Some recorded when
        id > recorded.At
        && (recorded.Failure.IsUpdateFailure
            || recorded.Failure.IsCommitFailure && preparedCommit
            || recorded.Failure.IsRunFailure && isWorkerResult)
        ->
        None
    | _ -> failed

let private record failure fresh = Some { Failure = failure; At = fresh }

let private eventAt stage id snapshot =
    match locate id snapshot with
    | None -> Error Refusal.Foreign
    | Some(EventSite(pending, isWorkerResult, rewrite)) when pending.Stage = stage ->
        Ok(pending, isWorkerResult, rewrite)
    | Some _ -> Error Refusal.WrongKind

let private publishEventState id state snapshot =
    eventAt Admitted id snapshot
    |> Result.bind (fun (pending, _, rewrite) ->
        let next, _ = rewrite (Some { pending with Stage = Prepared }) |> rewritten snapshot

        publish { next with Domain = state } ())

let private completeEvent stage preparedCommit state id snapshot =
    eventAt stage id snapshot
    |> Result.map (fun (pending, isWorkerResult, rewrite) ->
        let next, delivery = rewrite None |> rewritten snapshot

        { Next =
            { next with
                Domain = defaultArg state snapshot.Domain
                Committed = snapshot.Committed + 1L
                Failed = recovered id isWorkerResult preparedCommit snapshot.Failed }
          Result = ()
          Delivery = delivery
          Settlements = settledWith pending.Receipt Succeed })

let private failEvent id failure fresh snapshot =
    match locate id snapshot with
    | None -> Error Refusal.Foreign
    | Some(WorkerSite _) -> Error Refusal.WrongKind
    | Some(EventSite(pending, _, rewrite)) ->
        let next, delivery = rewrite None |> rewritten snapshot

        let failed, cause =
            match failure, snapshot.Failed with
            | UpdateFailed cause, Some { Failure = CommitFailure _ | RunFailure _ } -> snapshot.Failed, cause
            | UpdateFailed cause, _ -> record (UpdateFailure cause) fresh, cause
            | CommitFailed cause, _ -> record (CommitFailure cause) fresh, cause

        Ok
            { Next = { next with Failed = failed }
              Result = ()
              Delivery = delivery
              Settlements = settledWith pending.Receipt (fun receipt -> Fail(receipt, cause)) }

let private workerAt id snapshot =
    match locate id snapshot with
    | None -> Error Refusal.Foreign
    | Some(EventSite _) -> Error Refusal.WrongKind
    | Some(WorkerSite rewrite) -> Ok rewrite

/// Hand a finished worker to its result fold. A failed executor cannot fold a result, so
/// the worker simply retires and the answer is `None`.
let private completeRun id fresh snapshot =
    workerAt id snapshot
    |> Result.map (fun rewrite ->
        let fold, result =
            match snapshot.ExecutorFault with
            | Some _ -> None, None
            | _ ->
                Some
                    { Id = fresh
                      Event = { Stage = Admitted; Receipt = None }
                      IsWorkerResult = true },
                Some fresh

        let next, delivery = rewrite fold |> rewritten snapshot

        { Next = next
          Result = result
          Delivery = delivery
          Settlements = [] })

let private failRun id failure fresh snapshot =
    workerAt id snapshot
    |> Result.map (fun rewrite ->
        let next, delivery = rewrite None |> rewritten snapshot

        { Next =
            { next with
                Failed =
                    match snapshot.Failed with
                    | Some { Failure = ExecutorFailure _ | CommitFailure _ } -> snapshot.Failed
                    | _ -> record (RunFailure failure) fresh }
          Result = ()
          Delivery = delivery
          Settlements = [] })

/// Retire a worker every consumer abandoned, with no result fold and no failure: the run
/// was cancelled because nobody needed it, which says nothing about the work. The key
/// passes on exactly as it would after a result.
let private abandonRun id snapshot =
    workerAt id snapshot
    |> Result.map (fun rewrite ->
        let next, delivery = rewrite None |> rewritten snapshot

        { Next = next
          Result = ()
          Delivery = delivery
          Settlements = [] })

/// Record a missed deadline without retiring the still-live worker. It outranks an
/// ordinary update failure, and never replaces a stronger or earlier cause. A callback for
/// a worker that is no longer live changes nothing.
let private markRunFailure id failure fresh snapshot =
    match locate id snapshot, snapshot.Failure with
    | Some(WorkerSite _), (None | Some(UpdateFailure _)) ->
        publish
            { snapshot with
                Failed = record (RunFailure failure) fresh }
            ()
    | _ -> publish snapshot ()

/// Stop the executor. The first cause is kept. Every event and fold is retired and its
/// receipt fails, as does every queued intent's. Live workers stay owned until they
/// actually finish; the executor fault does not prove they stopped.
let private faultExecutor failure fresh (snapshot: Snapshot<'State>) =
    match snapshot.ExecutorFault with
    | Some _ -> publish snapshot ()
    | None ->
        let events, lanes = obligations snapshot.Work

        let eventReceipts =
            events |> Map.toList |> List.choose (fun (_, pending) -> pending.Receipt)

        let workers, laneReceipts =
            lanes
            |> Map.toList
            |> List.map (fun (key, lane) ->
                let queuedReceipts = queued lane.Slot |> List.map (fun intent -> intent.Receipt)

                match lane.Holder with
                | Worker worker -> Some(key, worker), queuedReceipts
                | Folding(first, later, successor) ->
                    successor |> Option.map (fun worker -> key, worker),
                    (first :: later |> List.choose (fun fold -> fold.Event.Receipt))
                    @ queuedReceipts)
            |> List.unzip

        let lanes =
            workers
            |> List.choose id
            |> List.map (fun (key, worker) ->
                key,
                { Holder = Worker worker
                  Slot = Running })
            |> Map.ofList

        Ok
            { Next =
                { snapshot with
                    Work = phaseOf Map.empty lanes
                    Failed = record (ExecutorFailure failure) fresh }
              Result = ()
              Delivery = None
              Settlements =
                eventReceipts @ List.concat laneReceipts
                |> List.map (fun receipt -> Fail(receipt, failure)) }

let private refused refusal : exn =
    match refusal with
    | Refusal.Foreign -> InvalidOperationException("Work identity is foreign to this owner or already retired")
    | Refusal.WrongKind -> InvalidOperationException("Work identity belongs to a different kind or stage of work")
    | Refusal.ExecutorStopped failure ->
        InvalidOperationException("The plugin executor has failed and admits no new work", failure)

let private settle settlement =
    match settlement with
    | Succeed receipt -> receipt.TrySetResult(()) |> ignore
    | Fail(receipt, failure) -> receipt.TrySetException(failure) |> ignore

let private receipt () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

// ---------------------------------------------------------------------------------------
// Owner
// ---------------------------------------------------------------------------------------

/// A typed capability into one row of a store. Standalone owners get a private store; a
/// host passes the same store to every owner so its publication answers for all of them.
///
/// Every method returns after its transition is published and its effects have run. The
/// effects run on the calling thread, so a method must never be called from inside a store
/// change: that change would wait on the writer it occupies.
type Owner<'State>(initialState: 'State, ?store: Store, ?name: string) =
    let store =
        match store with
        | Some shared -> shared
        | None -> Store()

    let handle =
        store.Register(
            defaultArg name "plugin",
            { Domain = initialState
              Work = Resting
              Committed = 0L
              Failed = None },
            fun snapshot ->
                // The evidence a plugin state holds is projected HERE, where the state's
                // type is known, and published with the work it belongs to.
                { Busy = snapshot.IsBusy
                  Evidence =
                    match box snapshot.Domain with
                    | :? Events.IEarnedEvidenceState as holder -> holder.EarnedEvidence
                    | _ -> None
                  Analysis =
                    match box snapshot.Domain with
                    | :? Events.IAnalysisEvidenceState as holder -> holder.AnalysisEvidence
                    | _ -> None
                  BuildFailure =
                    match box snapshot.Domain with
                    | :? Events.ICompletedBuildFailureState as holder -> holder.CompletedBuildFailure
                    | _ -> None
                  // Only a RECEIPT minter offers evidence. A completed build failure ends a
                  // wait that owes a receipt, but a state that can hold only that mints
                  // nothing when its build passes: counted here, it made a host with a
                  // build and no tests owe a receipt nothing could mint, and every verdict
                  // wait over a green tree ran to its deadline with every plugin at rest.
                  OffersEvidence =
                    match box snapshot.Domain with
                    | :? Events.IEarnedEvidenceState
                    | :? Events.IAnalysisEvidenceState -> true
                    | _ -> false
                  // A plugin's event folds run under no deadline: see `Supervised`.
                  Supervised = false
                  Pending = obligations snapshot.Work |> fst |> Map.count
                  HoldsExclusive = not (obligations snapshot.Work |> snd |> Map.isEmpty)
                  Completed = snapshot.Committed
                  Failure = snapshot.Failure }
        )

    // A refusal raises inside the change, so the store publishes nothing for it.
    let apply (transition: WorkId -> Snapshot<'State> -> Result<Step<'State, 'Result>, Refusal>) =
        store.Change(
            handle,
            fun fresh snapshot ->
                match transition fresh snapshot with
                | Ok step -> step.Next, step
                | Error refusal -> raise (refused refusal)
        )

    let stopExecutor failure =
        let step = apply (faultExecutor failure)
        List.iter settle step.Settlements

    /// Publication has happened. Deliver the freed key's intent, then settle receipts
    /// whether or not delivery succeeded: a predecessor that committed stays committed. An
    /// intent that cannot be delivered can never fold, so the executor fails.
    let perform transition =
        let step = apply transition

        try
            match step.Delivery with
            | Some intent ->
                try
                    intent.Deliver intent.Id intent.Leases
                with failure ->
                    stopExecutor failure
                    reraise ()
            | None -> ()
        finally
            List.iter settle step.Settlements

        step.Result

    member _.Store = store

    member _.Snapshot: Snapshot<'State> = store.Read handle

    member _.AdmitEvent() : WorkId = perform (admitEvent None)

    member _.AdmitTrackedEvent() : WorkId * Task<unit> =
        let completion = receipt ()
        perform (admitEvent (Some completion)), completion.Task

    member _.TryClaim(key: string, ?after: WorkId) : WorkId option = perform (tryClaim key after)

    member _.EnqueueIntent(key: string, coalescingKey: string option, deliver: WorkId -> unit) : Task<unit> =
        perform (enqueueIntent key coalescingKey HeldByDaemon (fun id _ -> deliver id) (receipt ()))
        |> snd

    /// Enqueue on behalf of `leases`. Answers the intent that now carries the command —
    /// an older one when it coalesced — so its consumers can withdraw it; `deliver` is
    /// told the consumers the delivered intent carries.
    member _.EnqueueLeasedIntent
        (key: string, coalescingKey: string option, leases: ConsumerLeases, deliver: WorkId -> ConsumerLeases -> unit)
        : WorkId * Task<unit> =
        perform (enqueueIntent key coalescingKey leases deliver (receipt ()))

    /// Withdraw the queued intent `id` if every consumer has released it. True when it
    /// was withdrawn.
    member _.WithdrawReleased(id: WorkId) : bool =
        perform (fun _ snapshot -> withdrawReleased id snapshot)

    /// Retire the live worker `id` that every consumer abandoned: no fold, no failure.
    member _.AbandonRun(id: WorkId) =
        perform (fun _ snapshot -> abandonRun id snapshot)

    /// Publish a candidate state without settling the event.
    member _.PublishEventState(id: WorkId, state: 'State) =
        perform (fun _ snapshot -> publishEventState id state snapshot)

    /// Settle a prepared event after its finalization succeeded. `preparedCommit` says the
    /// durable commit itself succeeded, which disproves an earlier commit failure.
    member _.SettleEvent(id: WorkId, ?preparedCommit: bool) =
        perform (fun _ snapshot -> completeEvent Prepared (defaultArg preparedCommit false) None id snapshot)

    member _.CommitEvent(id: WorkId, state: 'State) =
        perform (fun _ snapshot -> completeEvent Admitted false (Some state) id snapshot)

    member _.FailEvent(id: WorkId, failure: EventFailure) = perform (failEvent id failure)

    member _.CompleteRun(id: WorkId) : WorkId option = perform (completeRun id)

    member _.FailRun(id: WorkId, failure: exn) = perform (failRun id failure)

    member _.MarkRunFailure(id: WorkId, failure: exn) = perform (markRunFailure id failure)

    member _.FaultExecutor(failure: exn) = stopExecutor failure

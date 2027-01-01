module FsHotWatch.Tests.PluginFrameworkTests

open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.ErrorLedger
open FsHotWatch.Plugin
open FsHotWatch.PluginFramework
open FsHotWatch.Tests.TestHelpers

/// Shared FSharpChecker for tests.
let private checker = TestHelpers.sharedChecker.Value

/// No-op PluginHostServices — tests override just the fields they observe.
let private defaultServices: PluginHostServices =
    { Checker = checker
      RepoRoot = "/tmp/repo"
      ReportStatus = fun _ _ -> ()
      ReportErrors = fun _ _ _ -> ()
      ClearErrors = fun _ _ -> ()
      ClearPlugin = fun _ -> ()
      EmitBuildCompleted = fun _ -> ()
      EmitTestRunStarted = fun _ -> ()
      EmitTestProgress = fun _ -> ()
      EmitTestRunCompleted = fun _ -> ()
      EmitCommandCompleted = fun _ -> ()
      RegisterCommand = fun _ -> ()
      TaskCache = None
      StartSubtask = fun _ _ _ -> ()
      UpdateSubtask = fun _ _ _ -> ()
      EndSubtask = fun _ _ -> ()
      ReportProgress = ignore
      AwaitAdmission = (fun _ -> FsHotWatch.PluginFramework.Admission.unobserved ())
      Log = fun _ _ -> ()
      SetNextTerminalOutcome = fun _ _ -> ()
      FcsSuppressedCodes = Set.empty
      ProjectGraph = FsHotWatch.PluginFramework.ProjectGraphAccessor.none
      StartAsync = Async.Start
      Processes = None
      ClaimOrQueueSharedRun = fun _ _ -> Some Ready
      ReleaseSharedRun = fun _ _ -> ()
      DemandCheck = fun _ -> async { return None } }

/// Helper: register a handler with no-op host functions by default.
let private registerWith
    (handler: PluginHandler<'State, 'Msg>)
    (registerCommand: (string * CommandHandler -> unit) option)
    =
    let registerCommand = defaultArg registerCommand (fun _ -> ())

    registerHandler
        { defaultServices with
            RegisterCommand = fun (name, _, command) -> registerCommand (name, command) }
        handler

/// Register with all defaults.
let private registerDefault handler = registerWith handler None

/// Wait for this event's commit, including cache replay and failure bookkeeping. This
/// does not wait for background work the event launches.
let private dispatchAndAwait (registration: RegisteredPlugin) event =
    match registration.DispatchTracked event with
    | Some receipt -> receipt.Wait(System.TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()
    | None -> failwith "fixture expected a subscribed event"

/// Wait for this event to settle, whether it committed or failed. A missed deadline still
/// fails the test.
let private dispatchAndSettle (registration: RegisteredPlugin) event =
    try
        dispatchAndAwait registration event
    with
    | :? System.TimeoutException -> reraise ()
    | _ -> ()

[<Fact>]
let ``shared run scheduler hands ownership to waiters in FIFO order`` () =
    let scheduler = SharedRunScheduler()
    let order = ResizeArray<string>()

    test
        <@
            scheduler.ClaimOrQueue(
                "plugin",
                "artifacts",
                fun _ ->
                    order.Add "owner"
                    SharedStarted
            ) = Some Ready
        @>

    test
        <@
            scheduler.ClaimOrQueue(
                "plugin",
                "artifacts",
                fun _ ->
                    order.Add "second"
                    SharedStarted
            ) = None
        @>

    test
        <@
            scheduler.ClaimOrQueue(
                "plugin",
                "artifacts",
                fun _ ->
                    order.Add "third"
                    SharedStarted
            ) = None
        @>

    scheduler.Release("artifacts", Ready)
    test <@ List.ofSeq order = [ "second" ] @>
    scheduler.Release("artifacts", Ready)
    test <@ List.ofSeq order = [ "second"; "third" ] @>
    scheduler.Release("artifacts", Ready)
    test <@ scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some Ready @>

[<Fact>]
let ``shared run scheduler names who a queued plugin waits behind, resource by resource`` () =
    let scheduler = SharedRunScheduler()

    let claim plugin key =
        scheduler.ClaimOrQueue(plugin, key, fun _ -> SharedStarted) |> ignore

    // Two resources, each with its own holder and its own queue.
    claim "build" "artifacts"
    claim "test-prune" "artifacts"
    claim "coverage" "artifacts"
    claim "lint" "sources"
    claim "format" "sources"

    test <@ scheduler.HoldersAheadOf "test-prune" = [ "build" ] @>
    test <@ scheduler.HoldersAheadOf "coverage" = [ "build" ] @>
    test <@ scheduler.HoldersAheadOf "format" = [ "lint" ] @>
    test <@ scheduler.QueuedBehind "build" = [ "test-prune"; "coverage" ] @>
    test <@ scheduler.QueuedBehind "lint" = [ "format" ] @>

    // A holder waits behind nobody, and nobody waits behind a run that only queues.
    test <@ List.isEmpty (scheduler.HoldersAheadOf "build") @>
    test <@ List.isEmpty (scheduler.QueuedBehind "test-prune") @>

    // The handover makes the next run the holder, for the run still queued behind it.
    scheduler.Release("artifacts", Ready)
    test <@ List.isEmpty (scheduler.HoldersAheadOf "test-prune") @>
    test <@ scheduler.HoldersAheadOf "coverage" = [ "test-prune" ] @>
    test <@ List.isEmpty (scheduler.QueuedBehind "build") @>
    test <@ scheduler.QueuedBehind "test-prune" = [ "coverage" ] @>

    // The last run holds the resource with an empty queue.
    scheduler.Release("artifacts", Ready)
    test <@ List.isEmpty (scheduler.HoldersAheadOf "coverage") @>
    test <@ List.isEmpty (scheduler.QueuedBehind "coverage") @>

[<Fact>]
let ``shared run scheduler preserves invalid idle state until a later owner repairs it`` () =
    let scheduler = SharedRunScheduler()

    test <@ scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some Ready @>
    scheduler.Release("artifacts", Invalid(Unusable.Failed "failed build"))

    test
        <@
            scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some(
                Invalid(Unusable.Failed "failed build")
            )
        @>

    scheduler.Release("artifacts", Ready)
    test <@ scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some Ready @>

[<Fact>]
let ``throwing middle shared waiter cannot strand the tail`` () =
    let scheduler = SharedRunScheduler()
    let tailStates = ResizeArray<SharedResourceState>()

    test <@ scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some Ready @>
    test <@ scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> failwith "middle start fault") = None @>

    test
        <@
            scheduler.ClaimOrQueue(
                "plugin",
                "artifacts",
                fun state ->
                    tailStates.Add state
                    SharedStarted
            ) = None
        @>

    scheduler.Release("artifacts", Ready)
    // The middle waiter never started, so the tail is handed what the owner released.
    test <@ List.ofSeq tailStates = [ Ready ] @>

    scheduler.Release("artifacts", Ready)
    test <@ scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some Ready @>

type private SharedWakeMsg =
    | SharedFinished
    | SharedFailed of string

let private sharedWakeHandlerWithClassifier
    name
    (workFor: SharedResourceState -> Async<SharedWakeMsg>)
    (classify: SharedWakeMsg -> SharedResourceState)
    =
    { Name = PluginName.create name
      Init = ()
      Update =
        fun ctx state event ->
            async {
                match event with
                | FileChanged _ ->
                    let classifyResult =
                        function
                        | SharedFailed reason -> Invalid(Unusable.Failed reason)
                        | message -> classify message

                    match
                        ctx.RunExclusiveShared "work" "artifacts" workFor classifyResult (fun ex ->
                            SharedFailed ex.Message)
                    with
                    | SharedClaimed
                    | SharedQueued -> ()
                    | LocalSlotBusy -> failwith "unexpected local contention"
                | Custom SharedFinished -> ctx.ReportStatus(PluginStatus.completedNow "done" System.TimeSpan.Zero)
                | Custom(SharedFailed reason) ->
                    ctx.ReportStatus(PluginStatus.failedNow reason reason System.TimeSpan.Zero)
                | _ -> ()

                return state
            }
      Commands = []
      Subscriptions = Set.singleton SubscribeFileChanged
      PrepareCommit = None
      CacheKey = None
      Teardown = None }

let private sharedWakeHandler name workFor =
    sharedWakeHandlerWithClassifier name workFor (fun _ -> Ready)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``shared start failure posts the typed failure and releases its accounting`` () =
    let statuses = System.Collections.Concurrent.ConcurrentBag<PluginStatus>()
    let releases = System.Collections.Concurrent.ConcurrentBag<SharedResourceState>()

    let services =
        { defaultServices with
            StartAsync = fun _ -> raise (System.InvalidOperationException("start fault"))
            ReportStatus = fun _ status -> statuses.Add(status)
            ReleaseSharedRun = fun _ state -> releases.Add(state) }

    let registration =
        registerHandler services (sharedWakeHandler "start-failure" (fun _ -> async { return SharedFinished }))

    registration.Dispatch(DispatchFileChanged SolutionChanged)

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (function
                | Failed(summary, _, _) when summary.Contains("start fault") -> true
                | _ -> false))
        5000

    // The failure is reported before the run hands its typed failure message to the
    // result fold, and that fold stays owned until its Update commits.
    waitUntil (fun () -> not (registration.IsBusy())) 5000
    test <@ not (registration.IsBusy()) @>

    // The run never started, so it learned nothing about the resource: it hands the
    // resource back in the state it was handed, not an Invalid nobody classified.
    test <@ List.ofSeq releases = [ Ready ] @>

/// A run whose executor cannot start says nothing about the shared resource. The next
/// claimant is handed whatever the resource was before — a usable resource stays usable,
/// and an unusable one stays unusable until a real owner repairs it.
[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``shared executor start failure leaves the lease as it was handed`` (handedReady: bool) =
    let scheduler = SharedRunScheduler()

    let handed =
        if handedReady then
            Ready
        else
            Invalid(Unusable.Failed "build output is invalid")

    test <@ scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some Ready @>
    scheduler.Release("artifacts", handed)

    let statuses = System.Collections.Concurrent.ConcurrentBag<PluginStatus>()

    let services =
        { defaultServices with
            StartAsync = fun _ -> raise (System.InvalidOperationException("start fault"))
            ReportStatus = fun _ status -> statuses.Add(status)
            Processes = None
            ClaimOrQueueSharedRun = fun key start -> scheduler.ClaimOrQueue("plugin", key, start)
            ReleaseSharedRun = fun key resourceState -> scheduler.Release(key, resourceState) }

    let registration =
        registerHandler services (sharedWakeHandler "start-failure" (fun _ -> async { return SharedFinished }))

    registration.Dispatch(DispatchFileChanged SolutionChanged)

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (function
                | Failed(summary, _, _) when summary.Contains("start fault") -> true
                | _ -> false))
        5000

    waitUntil (fun () -> not (registration.IsBusy())) 5000

    test <@ scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some handed @>

/// Control: a run that did start and judged the resource unusable still makes that
/// verdict stick for the next claimant.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``shared run that finds the resource unusable still invalidates the lease`` () =
    let scheduler = SharedRunScheduler()

    let services =
        { defaultServices with
            Processes = None
            ClaimOrQueueSharedRun = fun key start -> scheduler.ClaimOrQueue("plugin", key, start)
            ReleaseSharedRun = fun key resourceState -> scheduler.Release(key, resourceState) }

    let registration =
        registerHandler
            services
            (sharedWakeHandler "unusable" (fun _ -> async { return SharedFailed "build output is invalid" }))

    registration.Dispatch(DispatchFileChanged SolutionChanged)
    waitUntil (fun () -> not (registration.IsBusy())) 5000

    test
        <@
            scheduler.ClaimOrQueue("plugin", "artifacts", fun _ -> SharedStarted) = Some(
                Invalid(Unusable.Failed "build output is invalid")
            )
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``faulted shared owner releases its lease and wakes an accounted waiter`` () =
    let scheduler = SharedRunScheduler()
    let ownerStarted = new System.Threading.ManualResetEventSlim(false)
    let releaseOwner = new System.Threading.ManualResetEventSlim(false)
    let waiterStarted = new System.Threading.ManualResetEventSlim(false)

    let services =
        { defaultServices with
            Processes = None
            ClaimOrQueueSharedRun = fun key start -> scheduler.ClaimOrQueue("plugin", key, start)
            ReleaseSharedRun = fun key resourceState -> scheduler.Release(key, resourceState) }

    let owner =
        registerHandler
            services
            (sharedWakeHandler "shared-owner" (fun _ ->
                async {
                    ownerStarted.Set()
                    releaseOwner.Wait()
                    return failwith "owner fault"
                }))

    let waiter =
        registerHandler
            services
            (sharedWakeHandler "shared-waiter" (fun resourceState ->
                async {
                    test
                        <@
                            match resourceState with
                            | Invalid _ -> true
                            | Ready -> false
                        @>

                    waiterStarted.Set()
                    return SharedFinished
                }))

    owner.Dispatch(DispatchFileChanged SolutionChanged)
    test <@ ownerStarted.Wait HangWaitMs @>
    waiter.Dispatch(DispatchFileChanged SolutionChanged)
    test <@ waiter.IsBusy() @>
    test <@ not (waiterStarted.Wait 100) @>

    releaseOwner.Set()
    test <@ waiterStarted.Wait HangWaitMs @>
    waitUntil (fun () -> not (waiter.IsBusy())) 5000

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``shared work factory exception releases local and shared ownership`` () =
    let scheduler = SharedRunScheduler()
    let factoryStarted = new System.Threading.ManualResetEventSlim(false)
    let releaseFactory = new System.Threading.ManualResetEventSlim(false)
    let waiterStarted = new System.Threading.ManualResetEventSlim(false)

    let services =
        { defaultServices with
            Processes = None
            ClaimOrQueueSharedRun = fun key start -> scheduler.ClaimOrQueue("plugin", key, start)
            ReleaseSharedRun = fun key resourceState -> scheduler.Release(key, resourceState) }

    let owner =
        registerHandler
            services
            (sharedWakeHandler "factory-owner" (fun _ ->
                factoryStarted.Set()
                releaseFactory.Wait()
                failwith "factory fault"))

    let waiter =
        registerHandler
            services
            (sharedWakeHandler "factory-waiter" (fun resourceState ->
                async {
                    test <@ resourceState = Invalid(Unusable.Failed "factory fault") @>
                    waiterStarted.Set()
                    return SharedFinished
                }))

    owner.Dispatch(DispatchFileChanged SolutionChanged)

    try
        test <@ factoryStarted.Wait HangWaitMs @>
        waiter.Dispatch(DispatchFileChanged SolutionChanged)
    finally
        // Never strand the worker when an earlier assertion fails under a loaded
        // suite; that would hang the test host and contaminate later tests.
        releaseFactory.Set()

    test <@ waiterStarted.Wait HangWaitMs @>
    waitUntil (fun () -> not (owner.IsBusy()) && not (waiter.IsBusy())) 10000

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``shared result classifier exception invalidates resource and wakes waiter`` () =
    let scheduler = SharedRunScheduler()
    let ownerStarted = new System.Threading.ManualResetEventSlim(false)
    let releaseOwner = new System.Threading.ManualResetEventSlim(false)
    let waiterStarted = new System.Threading.ManualResetEventSlim(false)

    let services =
        { defaultServices with
            Processes = None
            ClaimOrQueueSharedRun = fun key start -> scheduler.ClaimOrQueue("plugin", key, start)
            ReleaseSharedRun = fun key resourceState -> scheduler.Release(key, resourceState) }

    let owner =
        registerHandler
            services
            (sharedWakeHandlerWithClassifier
                "classifier-owner"
                (fun _ ->
                    async {
                        ownerStarted.Set()
                        releaseOwner.Wait()
                        return SharedFinished
                    })
                (fun _ -> failwith "classifier fault"))

    let waiter =
        registerHandler
            services
            (sharedWakeHandler "classifier-waiter" (fun resourceState ->
                async {
                    test
                        <@ resourceState = Invalid(Unusable.Failed "classifier-owner shared result classifier faulted") @>

                    waiterStarted.Set()
                    return SharedFinished
                }))

    owner.Dispatch(DispatchFileChanged SolutionChanged)
    test <@ ownerStarted.Wait HangWaitMs @>

    try
        waiter.Dispatch(DispatchFileChanged SolutionChanged)
        test <@ waiter.IsBusy() @>
        test <@ not (waiterStarted.Wait 100) @>
    finally
        releaseOwner.Set()

    test <@ waiterStarted.Wait HangWaitMs @>
    waitUntil (fun () -> not (owner.IsBusy()) && not (waiter.IsBusy())) 5000

[<Fact(Timeout = 15000)>]
let ``registered plugin dispatches FileChanged`` () =
    let mutable registeredCmd: (string * CommandHandler) option = None

    let handler =
        { Name = PluginName.create "test-fc"
          Init = false
          Update =
            fun _ctx _state event ->
                async {
                    match event with
                    | FileChanged _ -> return true
                    | _ -> return _state
                }
          Commands = [ "was-called", PluginCommand.Observe(fun _ctx state _args -> async { return $"%b{state}" }) ]
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg = registerWith handler (Some(fun cmd -> registeredCmd <- Some cmd))

    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/Foo.fs" ]))

    // The event's receipt settles only once its state is committed, so the read that
    // follows observes it. A command is not a barrier: it reads the published snapshot.
    let (_, cmdHandler) = registeredCmd.Value
    let result = cmdHandler [||] |> Async.RunSynchronously
    test <@ result = "true" @>

[<Fact(Timeout = 15000)>]
let ``registered plugin skips unsubscribed events`` () =
    let mutable registeredCmd: (string * CommandHandler) option = None

    let handler =
        { Name = PluginName.create "test-skip"
          Init = 0
          Update = fun _ctx state _event -> async { return state + 1 }
          Commands = [ "get-count", PluginCommand.Observe(fun _ctx state _args -> async { return $"%d{state}" }) ]
          Subscriptions = Set.ofList [ SubscribeFileChanged; SubscribeTestRunCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg = registerWith handler (Some(fun cmd -> registeredCmd <- Some cmd))

    // The subscribed event commits first. The unsubscribed ones below are filtered at
    // dispatch, so nothing is admitted for them and there is nothing to wait for.
    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/Foo.fs" ]))

    reg.Dispatch(
        DispatchFileChecked
            { File = AbsFilePath.create "/tmp/repo/Foo.fs"
              Source = ""
              CheckResults = fixtureParseOnly ()
              ProjectOptions = fixtureOptions ()
              Version = 0L
              ModelGeneration = None
              Frame = None
              Placed = Map.empty
              Upstream = None }
    )

    reg.Dispatch(DispatchBuildCompleted BuildSucceeded)

    reg.Dispatch(
        DispatchCommandCompleted
            { Name = "test"
              Outcome = CommandSucceeded "" }
    )

    let (_, cmdHandler) = registeredCmd.Value
    let result = cmdHandler [||] |> Async.RunSynchronously
    test <@ result = "1" @>

[<Fact(Timeout = 20000)>]
let ``commands query agent state`` () =
    async {
        let mutable registeredCmd: (string * CommandHandler) option = None

        let handler =
            { Name = PluginName.create "test-cmd"
              Init = 42
              Update =
                fun _ctx state event ->
                    async {
                        match event with
                        | FileChanged _ -> return state + 1
                        | _ -> return state
                    }
              Commands = [ "get-count", PluginCommand.Observe(fun _ctx state _args -> async { return $"%d{state}" }) ]
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let _reg = registerWith handler (Some(fun cmd -> registeredCmd <- Some cmd))

        test <@ registeredCmd.IsSome @>
        let (cmdName, cmdHandler) = registeredCmd.Value
        test <@ cmdName = "get-count" @>

        let! result = cmdHandler [||]
        test <@ result = "42" @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Custom messages work for self-posting`` () =
    async {
        let mutable customReceived = false

        let mutable registeredCmd: (string * CommandHandler) option = None

        let handler =
            { Name = PluginName.create "test-custom"
              Init = false
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | FileChanged _ ->
                            ctx.Post "hello"
                            return state
                        | Custom "hello" ->
                            customReceived <- true
                            return true
                        | _ -> return state
                    }
              Commands = [ "got-custom", PluginCommand.Observe(fun _ctx state _args -> async { return $"%b{state}" }) ]
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let reg = registerWith handler (Some(fun cmd -> registeredCmd <- Some cmd))

        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/Foo.fs" ]))

        let (_, cmdHandler) = registeredCmd.Value

        waitUntil
            (fun () ->
                let r = cmdHandler [||] |> Async.RunSynchronously
                r = "true")
            5000

        test <@ customReceived @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``handler errors are recovered`` () =
    async {
        let mutable callCount = 0
        let mutable registeredCmd: CommandHandler option = None

        let handler =
            { Name = PluginName.create "test-recover"
              Init = 0
              Update =
                fun _ctx state event ->
                    async {
                        callCount <- callCount + 1

                        match event with
                        | FileChanged(SourceChanged [ "/throw" ]) -> return failwith "boom"
                        | FileChanged _ -> return state + 1
                        | _ -> return state
                    }
              Commands = [ "get-state", PluginCommand.Observe(fun _ctx state _args -> async { return $"%d{state}" }) ]
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let reg = registerWith handler (Some(fun (_, cmd) -> registeredCmd <- Some cmd))

        reg.Dispatch(DispatchFileChanged(SourceChanged [ "/throw" ]))
        reg.Dispatch(DispatchFileChanged(SourceChanged [ "/ok" ]))

        waitUntil
            (fun () ->
                let r = registeredCmd.Value [||] |> Async.RunSynchronously
                r = "1")
            5000

        let! result = registeredCmd.Value [||]
        test <@ result = "1" @>
        test <@ callCount = 2 @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = 15000)>]
let ``plugin subscribing to CommandCompleted receives event`` () =
    let mutable registeredCmd: (string * CommandHandler) option = None

    let handler =
        { Name = PluginName.create "test-cc"
          Init = false
          Update =
            fun _ctx _state event ->
                async {
                    match event with
                    | CommandCompleted _ -> return true
                    | _ -> return _state
                }
          Commands = [ "was-called", PluginCommand.Observe(fun _ctx state _args -> async { return $"%b{state}" }) ]
          Subscriptions = Set.ofList [ SubscribeCommandCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg = registerWith handler (Some(fun cmd -> registeredCmd <- Some cmd))

    dispatchAndSettle
        reg
        (DispatchCommandCompleted
            { Name = "my-cmd"
              Outcome = CommandSucceeded "done" })

    let (_, cmdHandler) = registeredCmd.Value
    let result = cmdHandler [||] |> Async.RunSynchronously
    test <@ result = "true" @>

// --- Framework invariant: handler throws -> plugin status reaches terminal Failed ---

[<Fact(Timeout = 15000)>]
let ``handler that throws after ReportStatus(Running) still transitions status to Failed`` () =
    // A handler that reported Running and then threw (e.g. TestPrune flushing a
    // schema-drifted DB) used to leave the plugin displaying Running forever with no work
    // dispatched. The framework catches the throw and forces Failed.
    let reportedStatuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    let mutable registeredCmd: CommandHandler option = None

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "throwing-handler"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.ReportStatus(Running(System.DateTime.UtcNow))
                        failwith "simulated DB schema drift"
                        return state
                    | _ -> return state
                }
          Commands = [ "noop", PluginCommand.Observe(fun _ctx _state _args -> async { return "ok" }) ]
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ status -> reportedStatuses.Enqueue(status)
                RegisterCommand = fun (_, _, cmd) -> registeredCmd <- Some cmd }
            handler

    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/Foo.fs" ]))

    // The failed event's receipt settles after its failure has been reported, so both
    // statuses have been recorded by the time we read.
    let statuses = reportedStatuses.ToArray() |> List.ofArray

    test
        <@
            statuses
            |> List.exists (function
                | Running _ -> true
                | _ -> false)
        @>

    test
        <@
            statuses
            |> List.exists (function
                | Failed(msg, _, _) -> msg.Contains("simulated DB schema drift")
                | _ -> false)
        @>

    // The LAST observed status must be terminal — Running-then-Failed is not enough if
    // something stamps Running back over it.
    let lastStatus = statuses |> List.last

    test
        <@
            match lastStatus with
            | Failed _ -> true
            | Completed _ -> true
            | _ -> false
        @>

[<Fact(Timeout = 15000)>]
let ``handler that throws records ex.ToString() (full type+stack) in Failed status, not just ex.Message`` () =
    // The user-visible Failed status must carry the full exception, or the user has to grep
    // daemon.log to work out which throw site fired.
    let reportedStatuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    let mutable registeredCmd: CommandHandler option = None

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "throwing-detail-handler"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | FileChanged _ -> raise (System.InvalidOperationException("kaboom-distinctive-msg"))
                    | _ -> return state
                }
          Commands = [ "noop", PluginCommand.Observe(fun _ctx _state _args -> async { return "ok" }) ]
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ status -> reportedStatuses.Enqueue(status)
                RegisterCommand = fun (_, _, cmd) -> registeredCmd <- Some cmd }
            handler

    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/Foo.fs" ]))

    let statuses = reportedStatuses.ToArray() |> List.ofArray

    let failedMsg =
        statuses
        |> List.tryPick (function
            | Failed(m, _, _) -> Some m
            | _ -> None)

    test <@ failedMsg.IsSome @>
    let msg = failedMsg.Value
    // Must include the original message (ex.Message contents).
    test <@ msg.Contains("kaboom-distinctive-msg") @>
    // Must include the exception type name (only ex.ToString() supplies this).
    test <@ msg.Contains("InvalidOperationException") @>

// --- Cache replay: pre-populated cache hits on first dispatch (no warm-start gate) ---

/// Build host services with a provided TaskCache for these tests.
let private servicesWithCache (cache: TaskCache.ITaskCache) (registerCommand: string * CommandHandler -> unit) =
    { defaultServices with
        RegisterCommand = fun (name, _, command) -> registerCommand (name, command)
        TaskCache = Some cache }

[<Fact(Timeout = 20000)>]
let ``pre-populated cache replays on the very first dispatch`` () =
    // The old `RequireWarmStart` gate made plugins skip replay until they had completed once
    // per session. BatchChecked closes the half-formed-key window it existed for, so the
    // gate is gone and replay fires immediately.
    async {
        let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
        let cacheKey = ContentHash.create "k"
        let pluginNameStr = "cache-replay"
        let compKey: TaskCache.CompositeKey = { Plugin = pluginNameStr; File = None }

        cache.Set
            compKey
            cacheKey
            { CacheKey = cacheKey
              Errors = []
              Status = cachedRunDone
              EmittedEvents = [] }

        let updateCalls = ref 0
        let mutable registeredCmd: CommandHandler option = None

        let handler: PluginHandler<unit, unit> =
            { Name = PluginName.create pluginNameStr
              Init = ()
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | FileChanged _ ->
                            System.Threading.Interlocked.Increment(updateCalls) |> ignore
                            ctx.ReportStatus(completedAt System.DateTime.UtcNow)
                        | _ -> ()

                        return state
                    }
              Commands = [ "drain", PluginCommand.Observe(fun _ctx _state _args -> async { return "ok" }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = Some(fun _ _ -> Some cacheKey)
              Teardown = None }

        let reg =
            registerHandler (servicesWithCache cache (fun (_, cmd) -> registeredCmd <- Some cmd)) handler

        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
        test <@ !updateCalls = 0 @>
    }
    |> Async.RunSynchronously

/// How a handler reports an event whose run was stopped. Lint and the analyzers report a
/// file's timeout through `timedOutOnFiles`.
let private stoppedReport (how: string) (ctx: PluginCtx<unit>) =
    match how with
    | "timed out" ->
        PluginCtxHelpers.timedOutOnFiles ctx "lint" [ "/tmp/repo/A.fs" ] "after 1s" (System.TimeSpan.FromSeconds 1.0)
    | "withheld" ->
        ctx.WithholdFromCache()
        PluginCtxHelpers.failedWith ctx "killed" "killed" System.TimeSpan.Zero
    | _ -> PluginCtxHelpers.failedWith ctx "a finding" "a finding" System.TimeSpan.Zero

[<Theory(Timeout = 20000)>]
[<InlineData("timed out", 2)>]
[<InlineData("withheld", 2)>]
[<InlineData("answered", 1)>]
let ``a stopped run is not stored, an answered one is`` (how: string, expectedRuns: int) =
    let runs = ref 0

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "stopped-run"
          Init = ()
          Update =
            fun ctx state _event ->
                async {
                    System.Threading.Interlocked.Increment runs |> ignore
                    stoppedReport how ctx
                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(ContentHash.create "k"))
          Teardown = None }

    let reg =
        registerHandler (servicesWithCache (TaskCache.InMemoryTaskCache()) ignore) handler

    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
    test <@ runs.Value = expectedRuns @>

// --- Cache key computed ONCE per dispatched event (lookup + store share it) ---

[<Fact(Timeout = 20000)>]
let ``cache key is computed exactly once per dispatched event on a cache miss`` () =
    // Perf regression guard: the framework called `cacheKeyFn event` twice per dispatch,
    // once for the LOOKUP and once for the STORE. For BuildPlugin that key is a full
    // content-hash of the project graph, so a miss — common while editing — paid two SHA-256
    // passes per trigger. A miss exercises both paths, so one call is the whole assertion.
    async {
        let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
        let cacheKey = ContentHash.create "k"
        let pluginNameStr = "key-once-miss"
        let keyCalls = ref 0
        let mutable registeredCmd: CommandHandler option = None

        let handler: PluginHandler<unit, unit> =
            { Name = PluginName.create pluginNameStr
              Init = ()
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | FileChanged _ -> ctx.ReportStatus(completedAt System.DateTime.UtcNow)
                        | _ -> ()

                        return state
                    }
              Commands = [ "drain", PluginCommand.Observe(fun _ctx _state _args -> async { return "ok" }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey =
                Some(fun _ _ ->
                    System.Threading.Interlocked.Increment(keyCalls) |> ignore
                    Some cacheKey)
              Teardown = None }

        let reg =
            registerHandler (servicesWithCache cache (fun (_, cmd) -> registeredCmd <- Some cmd)) handler

        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
        test <@ !keyCalls = 1 @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = 20000)>]
let ``cache key is computed exactly once per dispatched event on a cache hit`` () =
    // A hit never reaches the store path, so even the old code computed the key once here —
    // this pins that the once-per-event threading did not add a recompute on the hit path.
    async {
        let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
        let cacheKey = ContentHash.create "k"
        let pluginNameStr = "key-once-hit"
        let compKey: TaskCache.CompositeKey = { Plugin = pluginNameStr; File = None }

        cache.Set
            compKey
            cacheKey
            { CacheKey = cacheKey
              Errors = []
              Status = cachedRunDone
              EmittedEvents = [] }

        let keyCalls = ref 0
        let mutable registeredCmd: CommandHandler option = None

        let handler: PluginHandler<unit, unit> =
            { Name = PluginName.create pluginNameStr
              Init = ()
              Update = fun _ctx state _event -> async { return state }
              Commands = [ "drain", PluginCommand.Observe(fun _ctx _state _args -> async { return "ok" }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey =
                Some(fun _ _ ->
                    System.Threading.Interlocked.Increment(keyCalls) |> ignore
                    Some cacheKey)
              Teardown = None }

        let reg =
            registerHandler (servicesWithCache cache (fun (_, cmd) -> registeredCmd <- Some cmd)) handler

        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
        test <@ !keyCalls = 1 @>
    }
    |> Async.RunSynchronously

/// A handler whose key records the dispatch batch it ran in for each changed file, under a
/// first fold that waits for `gate`. Its key names the batch only as "inside one" or not.
let private batchRecordingHandler
    (name: string)
    (gate: System.Threading.Tasks.Task)
    (batches: System.Collections.Concurrent.ConcurrentQueue<string * DispatchBatchScope>)
    (reuse: bool)
    : PluginHandler<int, unit> =
    { Name = PluginName.create name
      Init = 0
      Update =
        fun ctx folded event ->
            async {
                if folded = 0 then
                    do! Async.AwaitTask gate

                match event with
                | FileChanged _ -> ctx.ReportStatus(completedAt System.DateTime.UtcNow)
                | _ -> ()

                return folded + 1
            }
      Commands = []
      Subscriptions = Set.singleton SubscribeFileChanged
      PrepareCommit = None
      CacheKey =
        Some(fun _ event ->
            let batch = DispatchBatch.Current

            match event with
            | FileChanged(SourceChanged [ file ]) -> batches.Enqueue((file, batch))
            | _ -> ()

            match batch with
            | DispatchBatchScope.InBatch _ ->
                if reuse then
                    DispatchBatch.Reuse()

                Some(ContentHash.create "batch")
            | DispatchBatchScope.Outside -> Some(ContentHash.create "fresh"))
      Teardown = None }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``events queued behind a fold share one dispatch batch, and an event admitted after them starts another`` () =
    // AUTOMATION-1437: a key may share work that reads the disk across the events of one
    // batch. Every event of a batch was admitted before the batch began, so the work is no
    // older than any event it answers.
    let gate =
        System.Threading.Tasks.TaskCompletionSource<unit>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    let batches =
        System.Collections.Concurrent.ConcurrentQueue<string * DispatchBatchScope>()

    let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
    let handler = batchRecordingHandler "dispatch-batch" gate.Task batches false
    let reg = registerHandler (servicesWithCache cache ignore) handler

    let dispatch file =
        (reg.DispatchTracked(DispatchFileChanged(SourceChanged [ file ]))).Value

    let first = dispatch "A"
    waitUntil (fun () -> batches.Count = 1) 5000
    // Queued while A's fold waits.
    let queued = [ dispatch "B"; dispatch "C"; dispatch "D" ]
    gate.SetResult()

    for receipt in first :: queued do
        receipt.Wait(System.TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()

    (dispatch "E").Wait(System.TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()

    let batchOf = batches |> Map.ofSeq
    test <@ batches.Count = 5 @>
    test <@ batchOf |> Map.forall (fun _ batch -> batch <> DispatchBatchScope.Outside) @>
    test <@ batchOf["B"] = batchOf["C"] && batchOf["C"] = batchOf["D"] @>
    test <@ batchOf["A"] <> batchOf["B"] @>
    test <@ batchOf["E"] <> batchOf["D"] @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a key that reused its batch's work and missed is keyed again outside the batch before the handler runs`` () =
    // The batch's shared work may be older than the disk now. A hit under it is a true
    // answer for the inputs it names; a miss runs the handler, whose result must be stored
    // under a key that describes the disk it ran against, as it was before batches.
    let gate =
        System.Threading.Tasks.TaskCompletionSource<unit>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    gate.SetResult()

    let batches =
        System.Collections.Concurrent.ConcurrentQueue<string * DispatchBatchScope>()

    let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
    let name = "dispatch-batch-miss"
    let handler = batchRecordingHandler name gate.Task batches true
    let reg = registerHandler (servicesWithCache cache ignore) handler
    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "A" ]))

    let compKey: TaskCache.CompositeKey = { Plugin = name; File = None }
    // Keyed in its batch, then again outside it; stored under the second.
    test <@ batches |> Seq.map (fun (_, b) -> b <> DispatchBatchScope.Outside) |> List.ofSeq = [ true; false ] @>
    waitUntil (fun () -> (cache.TryGet compKey (ContentHash.create "fresh")).IsSome) 5000
    test <@ (cache.TryGet compKey (ContentHash.create "batch")).IsNone @>

[<Fact(Timeout = 20000)>]
let ``a key that reused its batch's work and hit is replayed without being keyed again`` () =
    let gate =
        System.Threading.Tasks.TaskCompletionSource<unit>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    gate.SetResult()

    let batches =
        System.Collections.Concurrent.ConcurrentQueue<string * DispatchBatchScope>()

    let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
    let name = "dispatch-batch-hit"
    let compKey: TaskCache.CompositeKey = { Plugin = name; File = None }

    cache.Set
        compKey
        (ContentHash.create "batch")
        { CacheKey = ContentHash.create "batch"
          Errors = []
          Status = cachedRunDone
          EmittedEvents = [] }

    let handler = batchRecordingHandler name gate.Task batches true
    let reg = registerHandler (servicesWithCache cache ignore) handler
    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "A" ]))

    test <@ batches |> Seq.map (fun (_, b) -> b <> DispatchBatchScope.Outside) |> List.ofSeq = [ true ] @>
    test <@ (cache.TryGet compKey (ContentHash.create "fresh")).IsNone @>

// --- RunExclusive primitive: per-handler single-flight (always-Drop) ---

/// Drives RunExclusive end-to-end through the agent. `started` increments at the top of the
/// gated work; `completed` increments inside the agent when the framework posts the work's
/// return value back as `Custom`, which is what proves the framework posts it at all.
type private RxMsg = RxDone of int

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunExclusive does not start a second run while the first holds the slot`` () =
    async {
        let started = ref 0
        let completed = ref 0
        let gate = new System.Threading.ManualResetEventSlim(false)
        let mutable registeredCmd: CommandHandler option = None

        let handler: PluginHandler<int, RxMsg> =
            { Name = PluginName.create "rx-drop"
              Init = 0
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | FileChanged _ ->
                            // Both outcomes are the subject here: the first dispatch claims,
                            // the second lands on SlotBusy. The CALLER decides what a
                            // refusal means — this one skips.
                            match
                                ctx.RunExclusive
                                    "k"
                                    (async {
                                        System.Threading.Interlocked.Increment(started) |> ignore
                                        gate.Wait()
                                        return RxDone 1
                                    })
                            with
                            | Claimed
                            | SlotBusy -> ()

                            return state
                        | Custom(RxDone n) ->
                            System.Threading.Interlocked.Increment(completed) |> ignore
                            return state + n
                        | _ -> return state
                    }
              Commands = [ "get", PluginCommand.Observe(fun _ctx s _ -> async { return string s }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let reg = registerWith handler (Some(fun (_, cmd) -> registeredCmd <- Some cmd))

        reg.Dispatch(DispatchFileChanged(SourceChanged [ "/tmp/a.fs" ]))
        waitUntil (fun () -> !started = 1) 12000
        test <@ !started = 1 @>

        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/b.fs" ]))
        // The second FileChanged has committed before the assertion — otherwise "not
        // started" would just mean "not yet".
        test <@ !started = 1 @>

        gate.Set()
        waitUntil (fun () -> !completed = 1) 12000
        test <@ !completed = 1 @>

        // After completion, a fresh dispatch must run.
        gate.Reset()
        reg.Dispatch(DispatchFileChanged(SourceChanged [ "/tmp/c.fs" ]))
        waitUntil (fun () -> !started = 2) 12000
        gate.Set()
        waitUntil (fun () -> !completed = 2) 12000
        test <@ !started = 2 @>
        test <@ !completed = 2 @>
    }
    |> Async.RunSynchronously

// --- Cache replay: emitted events + error-replay branches ---

[<Fact(Timeout = 30000)>]
let ``cache replay re-emits BuildCompleted, TestRunStarted, TestProgress, TestRunCompleted, CommandCompleted from EmittedEvents``
    ()
    =
    async {
        // A cached result carrying every CachedEvent variant the framework knows how to
        // replay: on dispatch, each must be re-fired through its host service.
        let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
        let cacheKey = ContentHash.create "k"
        let pluginNameStr = "replay-emit"
        let compKey: TaskCache.CompositeKey = { Plugin = pluginNameStr; File = None }

        let runId = System.Guid.NewGuid()
        let startedAt = System.DateTime.UtcNow
        let testResults = Map.empty

        let emitted: TaskCache.CachedEvent list =
            [ TaskCache.CachedBuildCompleted BuildSucceeded
              TaskCache.CachedTestRunStarted
                  { RunId = runId
                    StartedAt = startedAt
                    Origin = TestRunOrigin.Launched }
              TaskCache.CachedTestProgress
                  { RunId = runId
                    NewResults = testResults }
              TaskCache.CachedTestRunCompleted
                  { RunId = runId
                    TotalElapsed = System.TimeSpan.Zero
                    Outcome = TestRunOutcome.Normal
                    Results = testResults
                    Verification = Ran RunScope.FullSuite }
              TaskCache.CachedCommandCompleted
                  { Name = "noop"
                    Outcome = CommandSucceeded "ok" } ]

        cache.Set
            compKey
            cacheKey
            { CacheKey = cacheKey
              // The three forms the replay error loop branches on: file="*" (ClearPlugin),
              // empty entries for a real file (ClearErrors), and a real entry list
              // (ReportErrors).
              Errors =
                [ ("*", [])
                  ("/tmp/clear-me.fs", [])
                  ("/tmp/has-errors.fs", [ ErrorEntry.error "x" ]) ]
              Status = cachedRunDone
              EmittedEvents = emitted }

        let buildSeen = ref 0
        let trsSeen = ref 0
        let tpSeen = ref 0
        let trcSeen = ref 0
        let ccSeen = ref 0
        let clearedPlugin = ref 0
        let clearedFiles = System.Collections.Generic.List<string>()
        let reportedFiles = System.Collections.Generic.List<string>()
        let mutable registeredCmd: CommandHandler option = None

        let services =
            { defaultServices with
                ReportErrors = fun _ file _ -> lock reportedFiles (fun () -> reportedFiles.Add(file))
                ClearErrors = fun _ file -> lock clearedFiles (fun () -> clearedFiles.Add(file))
                ClearPlugin = fun _ -> System.Threading.Interlocked.Increment(clearedPlugin) |> ignore
                EmitBuildCompleted = fun _ -> System.Threading.Interlocked.Increment(buildSeen) |> ignore
                EmitTestRunStarted = fun _ -> System.Threading.Interlocked.Increment(trsSeen) |> ignore
                EmitTestProgress = fun _ -> System.Threading.Interlocked.Increment(tpSeen) |> ignore
                EmitTestRunCompleted = fun _ -> System.Threading.Interlocked.Increment(trcSeen) |> ignore
                EmitCommandCompleted = fun _ -> System.Threading.Interlocked.Increment(ccSeen) |> ignore
                RegisterCommand = fun (_, _, cmd) -> registeredCmd <- Some cmd
                TaskCache = Some cache }

        let updateCalls = ref 0

        let handler: PluginHandler<unit, unit> =
            { Name = PluginName.create pluginNameStr
              Init = ()
              Update =
                fun _ctx state _event ->
                    async {
                        System.Threading.Interlocked.Increment(updateCalls) |> ignore
                        return state
                    }
              Commands = [ "drain", PluginCommand.Observe(fun _ _ _ -> async { return "ok" }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = Some(fun _ _ -> Some cacheKey)
              Teardown = None }

        let reg = registerHandler services handler
        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))

        test <@ !updateCalls = 0 @>

        test <@ !buildSeen = 1 @>
        test <@ !trsSeen = 1 @>
        test <@ !tpSeen = 1 @>
        test <@ !trcSeen = 1 @>
        test <@ !ccSeen = 1 @>

        // `>=` rather than `=`: the pre-replay ClearPlugin (FileChanged carries File=None)
        // fires in addition to the one the "*" entry replays.
        test <@ !clearedPlugin >= 1 @>
        test <@ clearedFiles |> Seq.contains "/tmp/clear-me.fs" @>
        test <@ reportedFiles |> Seq.contains "/tmp/has-errors.fs" @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = 30000)>]
let ``cache replay synthesizes a matching start for a completion captured after a live test host`` () =
    async {
        let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
        let cacheKey = ContentHash.create "completion-only"
        let pluginNameStr = "replay-completion-only"
        let compKey: TaskCache.CompositeKey = { Plugin = pluginNameStr; File = None }

        let completed: TestRunCompleted =
            { RunId = System.Guid.NewGuid()
              TotalElapsed = System.TimeSpan.FromSeconds 2.0
              Outcome = TestRunOutcome.Normal
              Results = Map.empty
              Verification = Ran RunScope.FullSuite }

        cache.Set
            compKey
            cacheKey
            { CacheKey = cacheKey
              Errors = []
              Status = cachedRunDone
              EmittedEvents = [ TaskCache.CachedTestRunCompleted completed ] }

        let mutable replayedStart: TestRunStarted option = None
        let mutable replayedCompletion: TestRunCompleted option = None
        let mutable registeredCmd: CommandHandler option = None

        let services =
            { defaultServices with
                EmitTestRunStarted = fun value -> replayedStart <- Some value
                EmitTestRunCompleted = fun value -> replayedCompletion <- Some value
                RegisterCommand = fun (_, _, cmd) -> registeredCmd <- Some cmd
                TaskCache = Some cache }

        let handler: PluginHandler<unit, unit> =
            { Name = PluginName.create pluginNameStr
              Init = ()
              Update = fun _ state _ -> async { return state }
              Commands = [ "drain", PluginCommand.Observe(fun _ _ _ -> async { return "ok" }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = Some(fun _ _ -> Some cacheKey)
              Teardown = None }

        let reg = registerHandler services handler
        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))

        test <@ replayedStart.IsSome @>
        test <@ replayedCompletion.IsSome @>
        test <@ replayedStart.Value.RunId = replayedCompletion.Value.RunId @>
        test <@ replayedCompletion.Value.RunId <> completed.RunId @>
        // The start names the run repeated: its directory is where that run's files are.
        test <@ replayedStart.Value.Origin = TestRunOrigin.ReplayOf completed.RunId @>
        test <@ replayedStart.Value.StartedAt <= System.DateTime.UtcNow @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = 30000)>]
let ``a completion captured without its start is cached with the start its run really had`` () =
    // A replay stamped "now, less the run's length" could postdate every report the
    // original run wrote, so a coverage check on an unchanged tree read them as stale
    // (AUTOMATION-1530). The capture is the last moment that arithmetic is true.
    let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
    let cacheKey = ContentHash.create "capture-start"
    let elapsed = System.TimeSpan.FromSeconds 60.0

    let completed: TestRunCompleted =
        { RunId = System.Guid.NewGuid()
          TotalElapsed = elapsed
          Outcome = TestRunOutcome.Normal
          Results = Map.empty
          Verification = Ran RunScope.FullSuite }

    let replayedStarts = System.Collections.Concurrent.ConcurrentQueue<TestRunStarted>()

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "capture-start"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.EmitTestRunCompleted completed
                        ctx.ReportStatus(PluginStatus.completedNow "done" System.TimeSpan.Zero)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some cacheKey)
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                EmitTestRunStarted = replayedStarts.Enqueue
                TaskCache = Some cache }
            handler

    let before = System.DateTime.UtcNow
    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
    let after = System.DateTime.UtcNow

    let entry =
        cache.TryGet
            { Plugin = "capture-start"
              File = None }
            cacheKey

    test <@ entry.IsSome @>

    let captured =
        entry.Value.EmittedEvents
        |> List.choose (function
            | TaskCache.CachedTestRunStarted started -> Some started
            | _ -> None)

    test <@ captured.Length = 1 @>
    test <@ captured.Head.RunId = completed.RunId @>
    test <@ captured.Head.StartedAt >= before - elapsed @>
    test <@ captured.Head.StartedAt <= after - elapsed @>

    // The live run's start is the plugin's to emit; the capture must not add a second one.
    test <@ replayedStarts.IsEmpty @>

    // A replay, whenever it happens, reports that same start, and the run it repeats.
    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
    test <@ replayedStarts |> Seq.map _.StartedAt |> Seq.toList = [ captured.Head.StartedAt ] @>
    test <@ replayedStarts |> Seq.map _.Origin |> Seq.toList = [ TestRunOrigin.ReplayOf completed.RunId ] @>

[<Fact(Timeout = 30000)>]
let ``a run started outside the capture window is cached with the start it was launched with`` () =
    // TestPrune emits the start before the host launches and the completion from a later,
    // cached event. Its reused projects rewrite their reports in the run's first second,
    // and the completion is emitted a moment after the run's clock stops, so "now less
    // elapsed" still landed after those reports (AUTOMATION-1530).
    let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
    let cacheKey = ContentHash.create "live-start"
    let runId = System.Guid.NewGuid()
    let launchedAt = System.DateTime.UtcNow.AddMinutes -10.0

    let completed: TestRunCompleted =
        { RunId = runId
          TotalElapsed = System.TimeSpan.FromSeconds 1.0
          Outcome = TestRunOutcome.Normal
          Results = Map.empty
          Verification = Ran RunScope.FullSuite }

    let startPath = "/tmp/repo/Start.fs"

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "live-start"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged [ path ]) when path = startPath ->
                        ctx.EmitTestRunStarted
                            { RunId = runId
                              StartedAt = launchedAt
                              Origin = TestRunOrigin.Launched }
                    | FileChanged _ ->
                        ctx.EmitTestRunCompleted completed
                        ctx.ReportStatus(PluginStatus.completedNow "done" System.TimeSpan.Zero)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey =
            Some(fun _ event ->
                match event with
                | FileChanged(SourceChanged [ path ]) when path = startPath -> None
                | _ -> Some cacheKey)
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                TaskCache = Some cache }
            handler

    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ startPath ]))
    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/Finish.fs" ]))

    let entry = cache.TryGet { Plugin = "live-start"; File = None } cacheKey
    test <@ entry.IsSome @>

    let captured =
        entry.Value.EmittedEvents
        |> List.choose (function
            | TaskCache.CachedTestRunStarted started -> Some started.StartedAt
            | _ -> None)

    test <@ captured = [ launchedAt ] @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunExclusive releases slot when work raises and logs without re-posting completion`` () =
    // When work throws, completion stays ValueNone (no Custom message posted) and the slot
    // is released so a subsequent RunExclusive can run.
    async {
        let started = ref 0
        let completed = ref 0
        let mutable registeredCmd: CommandHandler option = None
        let mutable capturedCtx: PluginCtx<RxMsg> option = None

        let handler: PluginHandler<int, RxMsg> =
            { Name = PluginName.create "rx-throw"
              Init = 0
              Update =
                fun ctx state event ->
                    async {
                        capturedCtx <- Some ctx

                        match event with
                        | FileChanged(SourceChanged [ "/throw" ]) ->
                            let claim =
                                ctx.RunExclusive
                                    "k"
                                    (async {
                                        System.Threading.Interlocked.Increment(started) |> ignore
                                        return failwith "boom"
                                    })

                            test <@ claim = Claimed @>
                            return state
                        | FileChanged _ ->
                            let claim =
                                ctx.RunExclusive
                                    "k"
                                    (async {
                                        System.Threading.Interlocked.Increment(started) |> ignore
                                        return RxDone 1
                                    })

                            test <@ claim = Claimed @>
                            return state
                        | Custom(RxDone n) ->
                            System.Threading.Interlocked.Increment(completed) |> ignore
                            return state + n
                        | _ -> return state
                    }
              Commands = [ "get", PluginCommand.Observe(fun _ s _ -> async { return string s }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let reg = registerWith handler (Some(fun (_, cmd) -> registeredCmd <- Some cmd))

        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/throw" ]))
        // The 20s polls are deliberately generous: under heavy parallel-collection load the
        // thread-pool can lag scheduling the runOne async by several seconds.
        waitUntil (fun () -> !started = 1) 20000

        waitUntil (fun () -> capturedCtx.Value.SlotHolder "k" = SlotHolder.Free) 20000
        test <@ capturedCtx.Value.SlotHolder "k" = SlotHolder.Free @>
        // No completion posted — Custom RxDone never fired.
        test <@ !completed = 0 @>

        // A subsequent dispatch running is what proves the slot was released.
        reg.Dispatch(DispatchFileChanged(SourceChanged [ "/tmp/ok.fs" ]))
        waitUntil (fun () -> !completed = 1) 20000
        test <@ !started = 2 @>
        test <@ !completed = 1 @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunExclusive forces a terminal Failed status when work raises (no strand)`` () =
    // Regression test for the fresh-workspace daemon wedge. On the fault path the completion message
    // that normally drives the plugin to terminal is never posted, and plugins routinely
    // report Running just before launching the work (test-prune does, immediately before
    // `RunExclusive "tests"`). Without the framework forcing a terminal the plugin sits
    // Running forever while IsBusy/AnyPluginBusy report false — which hangs the check's
    // WaitForComplete and then lets idle-exit fire mid-wait.
    async {
        let statuses =
            System.Collections.Concurrent.ConcurrentQueue<PluginName * PluginStatus>()

        let mutable capturedCtx: PluginCtx<RxMsg> option = None

        let isFailed =
            fun () ->
                statuses
                |> Seq.exists (fun (_, s) ->
                    match s with
                    | Failed _ -> true
                    | _ -> false)

        let services: PluginHostServices =
            { defaultServices with
                ReportStatus = fun name status -> statuses.Enqueue(name, status) }

        let handler: PluginHandler<int, RxMsg> =
            { Name = PluginName.create "rx-strand"
              Init = 0
              Update =
                fun ctx state event ->
                    async {
                        capturedCtx <- Some ctx

                        match event with
                        | FileChanged _ ->
                            // The framework reports Running at the claim; the
                            // exclusive work faults before posting completion.
                            let claim = ctx.RunExclusive "k" (async { return failwith "boom" })
                            test <@ claim = Claimed @>
                            return state
                        | _ -> return state
                    }
              Commands = [ "get", PluginCommand.Observe(fun _ s _ -> async { return string s }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let reg = registerHandler services handler
        reg.Dispatch(DispatchFileChanged(SourceChanged [ "/throw" ]))

        waitUntil isFailed 20000
        test <@ isFailed () @>

        // ...and the exclusion slot is released so subsequent runs can proceed.
        waitUntil (fun () -> capturedCtx.Value.SlotHolder "k" = SlotHolder.Free) 20000
        test <@ capturedCtx.Value.SlotHolder "k" = SlotHolder.Free @>
    }
    |> Async.RunSynchronously


type private FaultMsg =
    | WorkFaulted of string
    | RetainedDone

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a faulted exclusive run declared onFailure folds its failure message and the fold can start retained work`` () =
    // A plugin that keeps a trigger refused while the key was held drains it from the
    // fold that holds the key. A faulted run used to deliver no fold at all, so the
    // retained trigger waited for some unrelated later event. Declared `onFailure`, the
    // failure folds like a result: it holds the key, and its claim starts the retained
    // work with no further event.
    async {
        let folded = ref None
        let drainClaim = ref None
        let retainedRan = ref 0

        let handler: PluginHandler<int, FaultMsg> =
            { Name = PluginName.create "rx-fault-fold"
              Init = 0
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | FileChanged _ ->
                            let work =
                                async { return failwith "boom" }
                                |> PluginWork.onFailure (fun failure -> WorkFaulted failure.Message)

                            let claim = ctx.RunExclusive "k" work
                            test <@ claim = Claimed @>
                            return state
                        | Custom(WorkFaulted message) ->
                            folded.Value <- Some(message, ctx.SlotHolder "k")

                            drainClaim.Value <-
                                Some(
                                    ctx.RunExclusive
                                        "k"
                                        (async {
                                            System.Threading.Interlocked.Increment(retainedRan) |> ignore
                                            return RetainedDone
                                        })
                                )

                            return state
                        | Custom RetainedDone -> return state + 1
                        | _ -> return state
                    }
              Commands = [ "get", PluginCommand.Observe(fun _ s _ -> async { return string s }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let reg = registerDefault handler
        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/throw" ]))

        // The retained work can run before the fold that claimed it records the claim, so
        // wait for both, or the claim reads as absent on a loaded box.
        waitUntil (fun () -> retainedRan.Value = 1 && drainClaim.Value.IsSome) 20000
        test <@ folded.Value = Some("boom", SlotHolder.Fold) @>
        test <@ drainClaim.Value = Some Claimed @>
        test <@ retainedRan.Value = 1 @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a faulted exclusive run whose onFailure builder throws still retires with the work's failure`` () =
    async {
        let statuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
        let mutable capturedCtx: PluginCtx<FaultMsg> option = None
        let folds = ref 0

        let services: PluginHostServices =
            { defaultServices with
                ReportStatus = fun _ status -> statuses.Enqueue status }

        let handler: PluginHandler<int, FaultMsg> =
            { Name = PluginName.create "rx-fault-fold-broken"
              Init = 0
              Update =
                fun ctx state event ->
                    async {
                        capturedCtx <- Some ctx

                        match event with
                        | FileChanged _ ->
                            let work =
                                async { return failwith "boom" }
                                |> PluginWork.onFailure (fun _ -> failwith "the failure fold cannot be built")

                            let claim = ctx.RunExclusive "k" work
                            test <@ claim = Claimed @>
                            return state
                        | Custom _ ->
                            System.Threading.Interlocked.Increment(folds) |> ignore
                            return state
                        | _ -> return state
                    }
              Commands = []
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let reg = registerHandler services handler
        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/throw" ]))

        let failedWithBoom () =
            statuses
            |> Seq.exists (fun s ->
                match s with
                | Failed(message, _, _) -> message.Contains "boom"
                | _ -> false)

        waitUntil failedWithBoom 20000
        test <@ failedWithBoom () @>
        waitUntil (fun () -> capturedCtx.Value.SlotHolder "k" = SlotHolder.Free) 20000
        test <@ capturedCtx.Value.SlotHolder "k" = SlotHolder.Free @>
        test <@ folds.Value = 0 @>
    }
    |> Async.RunSynchronously

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``SlotHolder reports a live run while work is in flight and free after completion`` () =
    async {
        let gate = new System.Threading.ManualResetEventSlim(false)
        let observedRunning = ref false
        let mutable registeredCmd: CommandHandler option = None
        let mutable capturedCtx: PluginCtx<RxMsg> option = None

        let handler: PluginHandler<int, RxMsg> =
            { Name = PluginName.create "rx-isrunning"
              Init = 0
              Update =
                fun ctx state event ->
                    async {
                        capturedCtx <- Some ctx

                        match event with
                        | FileChanged _ ->
                            let claim =
                                ctx.RunExclusive
                                    "k"
                                    (async {
                                        gate.Wait()
                                        return RxDone 1
                                    })

                            test <@ claim = Claimed @>
                            return state
                        | Custom(RxDone _) -> return state + 1
                        | _ -> return state
                    }
              Commands = [ "get", PluginCommand.Observe(fun _ctx s _ -> async { return string s }) ]
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let reg = registerWith handler (Some(fun (_, cmd) -> registeredCmd <- Some cmd))

        dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "x" ]))
        // Committed, so ctx is captured and RunExclusive has been called.
        waitUntil (fun () -> capturedCtx.Value.SlotHolder "k" = SlotHolder.LiveRun) 12000
        observedRunning.Value <- capturedCtx.Value.SlotHolder "k" = SlotHolder.LiveRun
        test <@ !observedRunning @>
        test <@ capturedCtx.Value.SlotHolder "other" = SlotHolder.Free @>

        gate.Set()
        waitUntil (fun () -> capturedCtx.Value.SlotHolder "k" = SlotHolder.Free) 12000
        test <@ capturedCtx.Value.SlotHolder "k" = SlotHolder.Free @>
    }
    |> Async.RunSynchronously

// --- BatchChecked dispatch (commit 1: framework adds the event) ---

[<Fact(Timeout = 15000)>]
let ``plugin subscribing to BatchChecked receives event`` () =
    let mutable registeredCmd: (string * CommandHandler) option = None
    let received = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

    let handler =
        { Name = PluginName.create "test-bc"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | PluginEvent.BatchChecked b ->
                        received.Enqueue(b)
                        return state
                    | _ -> return state
                }
          Commands = [ "drain", PluginCommand.Observe(fun _ctx _state _args -> async { return "ok" }) ]
          Subscriptions = Set.ofList [ SubscribeBatchChecked ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg = registerWith handler (Some(fun cmd -> registeredCmd <- Some cmd))

    let now = System.DateTime.UtcNow

    let batch =
        { Trigger = BootScan
          Files = [ AbsFilePath.create "/tmp/repo/Foo.fs" ]
          Generation = 7L
          ModelGeneration = None
          Retained = None
          StartedAt = now
          CompletedAt = now.AddMilliseconds(50.0) }

    dispatchAndSettle reg (DispatchBatchChecked batch)

    let (_, cmdHandler) = registeredCmd.Value

    test <@ received.Count = 1 @>
    let observed = received.ToArray().[0]
    test <@ observed.Generation = 7L @>
    test <@ observed.Files.Length = 1 @>

    match observed.Trigger with
    | BootScan -> ()
    | _ -> failwith "expected BootScan trigger"

[<Fact(Timeout = 15000)>]
let ``plugin not subscribing to BatchChecked does not receive event`` () =
    let mutable registeredCmd: (string * CommandHandler) option = None
    let mutable batchSeen = false

    let handler =
        { Name = PluginName.create "test-bc-skip"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | PluginEvent.BatchChecked _ ->
                        batchSeen <- true
                        return state
                    | _ -> return state
                }
          Commands = [ "drain", PluginCommand.Observe(fun _ctx _state _args -> async { return "ok" }) ]
          // Subscribed to FileChanged only — must NOT see BatchChecked.
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg = registerWith handler (Some(fun cmd -> registeredCmd <- Some cmd))

    let now = System.DateTime.UtcNow

    reg.Dispatch(
        DispatchBatchChecked
            { Trigger = BootScan
              Files = []
              Generation = 1L
              ModelGeneration = None
              Retained = None
              StartedAt = now
              CompletedAt = now }
    )

    // A subscribed event afterwards, whose receipt proves the executor processed
    // everything before it.
    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/Foo.fs" ]))

    test <@ not batchSeen @>

// --- safeUpdate × exclusive runs ----------------------------

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a handler throw while an exclusive run is in flight does not stomp a terminal status over it`` () =
    // The forced-Failed net exists for "threw before any terminal report, and nothing else
    // will ever report one". While an exclusive run is in flight that premise is false — the
    // run's completion path will deliver a terminal — so stomping Failed over the live
    // Running is exactly the manufactured terminal: a status stamped over a live run. The crash is
    // still logged.
    let statuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    use runGate = new System.Threading.SemaphoreSlim(0, 1)

    let handler: PluginHandler<unit, string> =
        { Name = PluginName.create "throw-mid-run"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged [ "/start" ]) ->
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! runGate.WaitAsync() |> Async.AwaitTask
                                    return "run-finished"
                                })

                        test <@ claim = Claimed @>
                        return state
                    | FileChanged _ -> return failwith "boom mid-run"
                    | Custom _ ->
                        // The run's earned verdict.
                        ctx.ReportStatus(
                            Completed(System.DateTime.UtcNow, RunVerdict.create "run finished" System.TimeSpan.Zero)
                        )

                        return state
                    | _ -> return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ s -> statuses.Enqueue s }
            handler

    // Launch the gated run, then crash the handler while the run is in flight.
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/start" ]))
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/boom" ]))

    // "Both mailbox messages are done" is not directly observable — the run token keeps
    // IsBusy true throughout — so this waits on the recorded statuses instead, then sleeps
    // to give a stomping terminal time to appear if one is coming.
    waitUntil (fun () -> statuses.Count >= 1) 10000
    System.Threading.Thread.Sleep 300

    test
        <@
            statuses
            |> Seq.forall (fun s ->
                match s with
                | Failed _ -> false
                | _ -> true)
        @>

    test <@ reg.IsBusy() @> // the run token still holds the plugin busy

    // Release the run: its completion message delivers the earned verdict.
    runGate.Release() |> ignore

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (fun s ->
                match s with
                | Completed(_, v) -> v.Summary = "run finished"
                | _ -> false))
        10000

    test
        <@
            statuses
            |> Seq.exists (fun s ->
                match s with
                | Completed(_, v) -> v.Summary = "run finished"
                | _ -> false)
        @>

// ---------------------------------------------------------------------------
// RunClaim: a refused claim is a VALUE the caller cannot drop
// ---------------------------------------------------------------------------

type private ClaimMsg = ClaimDone

/// A one-shot gate for holding a background run open.
///
/// Deliberately NOT a disposable primitive: a `use`d SemaphoreSlim is disposed when the
/// test's scope ends, which can happen while the gated run is still resuming on it. The run
/// then faults with ObjectDisposedException, the framework forces a terminal, and the
/// thread-pool churn destabilises NEIGHBOURING tests. A TaskCompletionSource has no such
/// lifetime.
type private Gate() =
    let tcs =
        System.Threading.Tasks.TaskCompletionSource<unit>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    /// Await the gate from inside the run.
    member _.Wait: Async<unit> = Async.AwaitTask tcs.Task

    /// Let the run proceed. Idempotent.
    member _.Open() = tcs.TrySetResult(()) |> ignore

/// Open the gate and wait for the plugin to go fully quiet, so no background
/// run outlives the test that started it.
let private openAndDrain (gate: Gate) (reg: RegisteredPlugin) =
    gate.Open()
    waitUntil (fun () -> not (reg.IsBusy())) 15000

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunExclusive reports Running at the claim — the framework owns the start`` () =
    // The FRAMEWORK reports Running when it claims the slot, so a plugin cannot launch work
    // and forget to announce it — CoveragePlugin shipped exactly that gap, which also
    // starved the host's work-cycle generation counter.
    let statuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    let gate = Gate()

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "silent-launcher"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        // NOTE: no ReportStatus(Running) here — deliberately.
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        test <@ claim = Claimed @>
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ s -> statuses.Enqueue s }
            handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/a.fs" ]))

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (function
                | Running _ -> true
                | _ -> false))
        10000

    test
        <@
            statuses
            |> Seq.exists (function
                | Running _ -> true
                | _ -> false)
        @>

    openAndDrain gate reg

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunExclusive returns SlotBusy when the slot is held — the work is NOT started`` () =
    // `runExclusive` used to return unit and drop the refused work with a debug log, so the
    // caller could not tell: a `run-tests` whose claim was refused replied "busy" and exited
    // 0 having run nothing, and a reply TCS resolved inside the dropped work never resolved.
    let started = ref 0
    let claims = System.Collections.Concurrent.ConcurrentQueue<RunClaim>()
    let gate = Gate()

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "claim-refused"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    System.Threading.Interlocked.Increment(started) |> ignore
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        claims.Enqueue claim
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg = registerDefault handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/a.fs" ]))
    waitUntil (fun () -> System.Threading.Volatile.Read(&started.contents) = 1) 10000

    // Second trigger while the first run holds the slot.
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/b.fs" ]))
    waitUntil (fun () -> claims.Count = 2) 10000

    let observed = claims.ToArray() |> List.ofArray
    test <@ observed = [ Claimed; SlotBusy ] @>
    // The refused work NEVER ran, which is what makes dropping it something the caller has
    // to answer for rather than a silent no-op.
    let startedCount = System.Threading.Volatile.Read(&started.contents)
    test <@ startedCount = 1 @>

    openAndDrain gate reg

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a terminal stamped by ANY plugin path while a run is in flight is suppressed at the funnel`` () =
    // The ownership rule lives at the ONE choke point every plugin-originated status passes
    // through, rather than being re-implemented as `if not (ctx.SlotHolder "tests" = SlotHolder.LiveRun)` in each
    // handler — the duplication class that caused this bug in the first place.
    let statuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    let gate = Gate()

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "stomper"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged [ "/start" ]) ->
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        test <@ claim = Claimed @>
                    | FileChanged _ ->
                        // A per-file handler stamping a terminal WHILE the run is live — the
                        // manufactured ✓ that made `check` exit 0.
                        ctx.ReportStatus(PluginStatus.completedNow "per-file work, no run due" System.TimeSpan.Zero)
                    | Custom ClaimDone ->
                        ctx.ReportStatus(
                            PluginStatus.completedNow "the run's earned verdict" (System.TimeSpan.FromSeconds 1.0)
                        )
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ s -> statuses.Enqueue s }
            handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/start" ]))

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (function
                | Running _ -> true
                | _ -> false))
        10000

    // Stomp attempt, while the run is provably still gated.
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/stomp" ]))
    System.Threading.Thread.Sleep 500

    let midRun = statuses.ToArray() |> List.ofArray

    test
        <@
            midRun
            |> List.forall (function
                | Completed _
                | Failed _ -> false
                | Idle
                | Running _ -> true)
        @>

    // Releasing the run lets its OWN verdict through: suppression is scoped to the live run,
    // not a permanent silencing of the plugin.
    gate.Open()

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (function
                | Completed(_, v) -> v.Summary = "the run's earned verdict"
                | _ -> false))
        10000

    test
        <@
            statuses
            |> Seq.exists (function
                | Completed(_, v) -> v.Summary = "the run's earned verdict"
                | _ -> false)
        @>

    waitUntil (fun () -> not (reg.IsBusy())) 15000

// ---------------------------------------------------------------------------
// The SAME guarantees on the CACHE-ENABLED path (the capturing ctx).
//
// `runAndCache` hands the handler a DIFFERENT PluginCtx — the one that records side effects
// for the task cache. Every ownership rule must hold there too, or the guarantee only covers
// plugins with no cache key, which is exactly the ones TestPrune and Build are not.
// ---------------------------------------------------------------------------

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache path: a terminal stamped while a run is in flight is neither reported NOR cached`` () =
    // The suppressed terminal must not sneak into the task cache either: a cached
    // manufactured ✓ would be REPLAYED on the next matching event, outliving the run that
    // caused it.
    let cache = TaskCache.InMemoryTaskCache()
    let statuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    let gate = Gate()

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "cached-stomper"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged [ "/start" ]) ->
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        test <@ claim = Claimed @>
                    | FileChanged _ ->
                        ctx.ReportStatus(PluginStatus.completedNow "per-file work, no run due" System.TimeSpan.Zero)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(ContentHash.create "k"))
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ s -> statuses.Enqueue s
                TaskCache = Some(cache :> TaskCache.ITaskCache) }
            handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/start" ]))

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (function
                | Running _ -> true
                | _ -> false))
        10000

    // Stomp attempt while the run is provably gated.
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/stomp" ]))
    System.Threading.Thread.Sleep 500

    // Not reported …
    test
        <@
            statuses
            |> Seq.forall (function
                | Completed _
                | Failed _ -> false
                | Idle
                | Running _ -> true)
        @>

    // … and not cached (nothing to replay as a false green later).
    let cached =
        (cache :> TaskCache.ITaskCache).TryGet
            { Plugin = "cached-stomper"
              File = None }
            (ContentHash.create "k")

    test <@ cached.IsNone @>

    openAndDrain gate reg

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache path: a cached Completed replayed while a run is in flight does not stomp its Running`` () =
    // On a warm scan every `FileChecked` is a task-cache hit. A hit that reported its
    // cached `Completed` over the `Running` of an in-flight run would let
    // `WaitForComplete` resolve mid-run and `check` exit 0 before the run finished. The
    // handler never runs on a hit, so no guard inside a handler can prevent this: the
    // replay itself has to pass through the funnel that drops a terminal while a run owes
    // its verdict.
    let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
    let hitKey = ContentHash.create "replayed"
    let pluginNameStr = "replay-stomper"

    cache.Set
        { Plugin = pluginNameStr; File = None }
        hitKey
        { CacheKey = hitKey
          Errors = []
          Status = cachedRunDone
          EmittedEvents = [] }

    let statuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    let gate = Gate()
    let markers = ref 0

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create pluginNameStr
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged [ "/start" ]) ->
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        test <@ claim = Claimed @>
                    | FileChanged(SourceChanged [ "/marker" ]) ->
                        System.Threading.Interlocked.Increment markers |> ignore
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey =
            Some(fun _ event ->
                match event with
                | FileChanged(SourceChanged [ "/hit" ]) -> Some hitKey
                | _ -> None)
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ s -> statuses.Enqueue s
                TaskCache = Some cache }
            handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/start" ]))

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (function
                | Running _ -> true
                | _ -> false))
        10000

    // The hit, then a marker the handler counts. Events are handled in dispatch order, so
    // once the marker is counted the replay has been decided: no sleep stands in for it.
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/hit" ]))
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/marker" ]))
    waitUntil (fun () -> markers.Value = 1) 10000
    test <@ markers.Value = 1 @>

    test
        <@
            statuses
            |> Seq.forall (function
                | Completed _
                | Failed _ -> false
                | Idle
                | Running _ -> true)
        @>

    test <@ reg.IsBusy() @>

    openAndDrain gate reg

/// A check result captured on a host that publishes no model. The task cache serves a
/// `FileChecked` only when its generation is the host's current one, so a caching test
/// on an unmodelled host dispatches results stamped with none.
let private unmodelledResult file =
    { fakeFileCheckResult file with
        ModelGeneration = None }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache path: a per-file result finished while a run is in flight is withheld but still cached`` () =
    // The whole-run case above must not cache a verdict nobody observed. A per-file entry
    // is different: it stores no summary, only that the file's work finished, and replays
    // through the same funnel. Dropping it left every file a cold scan analysed during
    // the run it started to be re-analysed by the next check.
    let cache = TaskCache.InMemoryTaskCache()
    let statuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    let gate = Gate()
    let file = "/tmp/repo/src/A.fs"

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "per-file-during-run"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        test <@ claim = Claimed @>
                    | FileChecked _ -> ctx.ReportStatus(PluginStatus.completedNow "analysed A.fs" System.TimeSpan.Zero)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged; SubscribeFileChecked ]
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(ContentHash.create "k"))
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ s -> statuses.Enqueue s
                TaskCache = Some(cache :> TaskCache.ITaskCache) }
            handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/start" ]))

    waitUntil
        (fun () ->
            statuses
            |> Seq.exists (function
                | Running _ -> true
                | _ -> false))
        10000

    reg.Dispatch(DispatchFileChecked(unmodelledResult file))
    test <@ waitUntilTrue (fun () -> reg.CompletedDispatches() >= 2L) 10000 @>

    // Withheld: the run owns the status …
    test
        <@
            statuses
            |> Seq.forall (function
                | Completed _
                | Failed _ -> false
                | Idle
                | Running _ -> true)
        @>

    // … but the file's finished work is cached for the next scan to replay.
    let cached =
        (cache :> TaskCache.ITaskCache).TryGet
            { Plugin = "per-file-during-run"
              File = Some(CachePathIdentity.ofPath "/tmp/repo" file |> CachePathIdentity.toKey) }
            (ContentHash.create "k")

    test <@ cached.IsSome @>

    openAndDrain gate reg

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache path: a handler that LAUNCHES a run does not cache the terminal it reported first`` () =
    // TestPrune's queued-rerun shape: report the completed run's verdict, then immediately
    // launch the next run. That terminal is about to be superseded, so caching it would
    // replay a verdict the rerun exists to overturn.
    let cache = TaskCache.InMemoryTaskCache()
    let gate = Gate()

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "relauncher"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        // A terminal FIRST — nothing is running yet, so it is reported …
                        ctx.ReportStatus(PluginStatus.completedNow "prior cycle" System.TimeSpan.Zero)

                        // … then a new run in the SAME capture window.
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        test <@ claim = Claimed @>
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(ContentHash.create "k"))
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                TaskCache = Some(cache :> TaskCache.ITaskCache) }
            handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/a.fs" ]))
    waitUntil (fun () -> reg.IsBusy()) 10000
    System.Threading.Thread.Sleep 500

    let cached =
        (cache :> TaskCache.ITaskCache).TryGet { Plugin = "relauncher"; File = None } (ContentHash.create "k")

    test <@ cached.IsNone @>

    openAndDrain gate reg

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache path: RunExclusive still refuses a second claim and says so`` () =
    let cache = TaskCache.InMemoryTaskCache()
    let claims = System.Collections.Concurrent.ConcurrentQueue<RunClaim>()
    let gate = Gate()

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "cached-claimer"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        claims.Enqueue claim
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(ContentHash.create "k"))
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                TaskCache = Some(cache :> TaskCache.ITaskCache) }
            handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/a.fs" ]))
    waitUntil (fun () -> claims.Count = 1) 10000
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/b.fs" ]))
    waitUntil (fun () -> claims.Count = 2) 10000

    test <@ (claims.ToArray() |> List.ofArray) = [ Claimed; SlotBusy ] @>

    openAndDrain gate reg

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache path: a Failed terminal IS cached — with its verdict intact`` () =
    // A failure is a real, replayable result — that is how `check` stays red on an unchanged
    // tree without re-running everything — and because the verdict rides the terminal
    // TRANSITION, the replayed failure carries its summary and elapsed too.
    let cache = TaskCache.InMemoryTaskCache()

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "cached-failer"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.ReportStatus(
                            PluginStatus.failedNow
                                "2 failed: Foo, Bar"
                                "1 passed, 2 failed"
                                (System.TimeSpan.FromSeconds 7.0)
                        )
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(ContentHash.create "k"))
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                TaskCache = Some(cache :> TaskCache.ITaskCache) }
            handler

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/a.fs" ]))
    waitUntil (fun () -> not (reg.IsBusy())) 10000

    let cached =
        (cache :> TaskCache.ITaskCache).TryGet
            { Plugin = "cached-failer"
              File = None }
            (ContentHash.create "k")

    test <@ cached.IsSome @>

    match cached.Value.Status with
    | TaskCache.CachedRunFailed(err, v) ->
        test <@ err = "2 failed: Foo, Bar" @>
        test <@ v.Summary = "1 passed, 2 failed" @>
        test <@ v.Elapsed = System.TimeSpan.FromSeconds 7.0 @>
    | other -> failwithf "expected a cached run Failed carrying its verdict, got %A" other

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache path: only an EARNED terminal is written — every other shape is skipped`` () =
    // The cache-write gate decides whether a result can be REPLAYED as a verdict later, so
    // it admits exactly one thing: a terminal this cycle actually earned. Nothing reported,
    // still Running, or a terminal immediately superseded by a run the same handler launched
    // must all write NOTHING, or a future hit hands `check` a verdict no run produced.
    let cache = TaskCache.InMemoryTaskCache()
    let c = cache :> TaskCache.ITaskCache
    let gate = Gate()

    let keyFor (event: PluginEvent<ClaimMsg>) =
        match event with
        | FileChanged(SourceChanged [ f ]) -> Some(ContentHash.create f)
        | _ -> Some(ContentHash.create "other")

    let handler: PluginHandler<unit, ClaimMsg> =
        { Name = PluginName.create "gatekeeper"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    // (a) reports NOTHING — no status, so nothing was earned.
                    | FileChanged(SourceChanged [ "/silent" ]) -> ()
                    // (b) reports only Running — the work isn't done yet.
                    | FileChanged(SourceChanged [ "/running" ]) ->
                        ctx.ReportStatus(Running(since = System.DateTime.UtcNow))
                    // (c) a Failed, then launches a run that will supersede it.
                    | FileChanged(SourceChanged [ "/failed-then-run" ]) ->
                        ctx.ReportStatus(PluginStatus.failedNow "prior red" "prior red" System.TimeSpan.Zero)

                        let claim =
                            ctx.RunExclusive
                                "work"
                                (async {
                                    do! gate.Wait
                                    return ClaimDone
                                })

                        test <@ claim = Claimed @>
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = Some(fun _ event -> keyFor event)
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                TaskCache = Some c }
            handler

    let cachedFor (f: string) =
        c.TryGet { Plugin = "gatekeeper"; File = None } (ContentHash.create f)

    // Each absence below is witnessed by a commit: "the handler ran and wrote nothing",
    // not "the handler has not run yet".
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/silent" ]))
    waitUntil (fun () -> not (reg.IsBusy())) 10000
    test <@ reg.CompletedDispatches() = 1L @>
    test <@ (cachedFor "/silent").IsNone @>

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/running" ]))
    waitUntil (fun () -> not (reg.IsBusy())) 10000
    test <@ reg.CompletedDispatches() = 2L @>
    test <@ (cachedFor "/running").IsNone @>

    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/failed-then-run" ]))
    System.Threading.Thread.Sleep 500
    test <@ (cachedFor "/failed-then-run").IsNone @>

    openAndDrain gate reg

// --- is the terminal-status guard ATOMIC against a slot claim? ---
//
// The guard reads the run slots under `runSlotsLock` and used to report the status AFTER
// releasing it, which made it a narrowing rather than a cure: a `RunExclusive` claim landing
// between the check and the report publishes `Running`, and the stale terminal then lands ON
// TOP of the live run — the "content-free ✓ while tests are still running" signature.
//
// These two settle it against the REAL framework, not a model of it. Both PARK the mailbox
// thread inside the host's `ReportStatus` for the stale terminal — a faithful widening of a
// window that genuinely exists, not an invented one — and race a slot claim into it. They
// differ ONLY in where the claim comes from, which is the variable that decides the verdict:
//
//   * from a FOREIGN thread — legal, since `PluginCtx` is a record of closures and nothing
//     confines it to the mailbox. Before the fix this REPRODUCED the race.
//   * from the MAILBOX — the production shape, which cannot reach the window at all,
//     because the mailbox is parked inside the report and cannot dequeue the claim.

type private RigMsg = RigDone

/// Outcome of one race: every status the host observed, plus any terminal it was handed
/// WHILE a run slot was held — the invariant being that no terminal may reach the host while
/// an exclusive run is in flight. `IsRunning` is the framework's OWN view of the slot, so
/// the check cannot drift from what the guard is guarding.
type private RigResult =
    { Statuses: PluginStatus list
      Violations: string list }

/// Park the mailbox inside the host's `ReportStatus` for the first TERMINAL status this
/// plugin reports, run `raceTheClaim` while it is parked, then unpark. `raceTheClaim` is
/// handed the SAME work async on both paths, so neither can pass by quietly failing to start
/// a run.
[<WallClock("simulated work: the sleep gives fake work a duration, or widens a race window, so events overlap; every outcome is awaited by an event or a named budget, not by the sleep")>]
let private runRig (raceTheClaim: PluginCtx<RigMsg> -> RegisteredPlugin -> Async<RigMsg> -> unit) =
    let statuses = ResizeArray<PluginStatus>()
    let violations = ResizeArray<string>()
    let statusesLock = obj ()

    let windowOpen = new System.Threading.ManualResetEventSlim(false)
    let unpark = new System.Threading.ManualResetEventSlim(false)
    let workEntered = new System.Threading.ManualResetEventSlim(false)
    let workGate = new System.Threading.ManualResetEventSlim(false)

    let mutable ctxRef: PluginCtx<RigMsg> option = None
    let mutable parked = false

    // The run the claim launches. Holds the slot until the test releases `workGate`,
    // so the run is unambiguously LIVE while we assert.
    let rigWork =
        async {
            workEntered.Set()
            workGate.Wait(20000) |> ignore
            return RigDone
        }

    let services =
        { defaultServices with
            ReportStatus =
                fun _name s ->
                    // Park ONLY the first terminal — the stale one. This is the instant
                    // the guard has decided "no run owns the status" and is committing.
                    if PluginStatus.isTerminal s && not parked then
                        parked <- true
                        windowOpen.Set()
                        unpark.Wait(20000) |> ignore

                    let runLive =
                        match ctxRef with
                        | Some c -> c.SlotHolder "tests" = SlotHolder.LiveRun
                        | None -> false

                    lock statusesLock (fun () ->
                        statuses.Add s

                        if PluginStatus.isTerminal s && runLive then
                            violations.Add $"terminal %A{s} landed while the 'tests' run slot was HELD") }

    let handler: PluginHandler<int, RigMsg> =
        { Name = PluginName.create "guard-rig"
          Init = 0
          Update =
            fun ctx state event ->
                async {
                    ctxRef <- Some ctx

                    match event with
                    // The STALE terminal, reported through the plugin-facing funnel exactly
                    // as the illegitimate terminals the guard drops do: a cache replay, a
                    // FileChecked per-file completion, a `safeUpdate` crash-net stamp.
                    | FileChanged _ ->
                        ctx.ReportStatus(
                            PluginStatus.completedNow "stale per-file terminal" (System.TimeSpan.FromSeconds 1.0)
                        )

                        return state
                    // The CLAIM, made from the mailbox — the production shape.
                    | BuildCompleted _ ->
                        match ctx.RunExclusive "tests" rigWork with
                        | Claimed
                        | SlotBusy -> ()

                        return state
                    | _ -> return state
                }
          Commands = [ "get", PluginCommand.Observe(fun _ctx s _ -> async { return string s }) ]
          Subscriptions = Set.ofList [ SubscribeFileChanged; SubscribeBuildCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg = registerHandler services handler

    // Dispatch the stale terminal. The mailbox parks inside the host's ReportStatus.
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/tmp/a.fs" ]))
    windowOpen.Wait(20000) |> ignore

    // The window is OPEN: the guard has checked (no slot held) and is committing the report.
    raceTheClaim ctxRef.Value reg rigWork

    // Long enough for the claim to land in the window. This pins a real window rather than
    // creating one.
    System.Threading.Thread.Sleep 400

    unpark.Set()

    // The run must actually go live, or the assertions would be vacuous.
    workEntered.Wait(20000) |> ignore
    System.Threading.Thread.Sleep 300

    let result =
        lock statusesLock (fun () ->
            { Statuses = List.ofSeq statuses
              Violations = List.ofSeq violations })

    // Release the run and let the plugin settle.
    workGate.Set()
    waitUntil (fun () -> not (reg.IsBusy())) 20000

    result

/// The shared assertions. `isRunning` proves the race was REAL — the claim was made
/// and the slot went live — so a green result can never be vacuous.
let private assertNoTerminalOnLiveRun (result: RigResult) =
    let isRunning s =
        match s with
        | Running _ -> true
        | _ -> false

    // Anti-vacuity: the run genuinely started. Without this a rig that silently failed to
    // claim would "pass".
    test <@ result.Statuses |> List.exists isRunning @>

    // THE INVARIANT: no terminal may reach the host while an exclusive run is live.
    test <@ List.isEmpty result.Violations @>

    // And the plugin must not be left LOOKING finished while its run is still going — the
    // last thing the host saw must be the live run, not a verdict nobody earned.
    test <@ result.Statuses |> List.tryLast |> Option.map PluginStatus.isTerminal = Some false @>

[<WallClock("simulated work: the sleep gives fake work a duration, or widens a race window, so events overlap; every outcome is awaited by an event or a named budget, not by the sleep")>]
[<Fact(Timeout = 60000)>]
let ``a claim from a FOREIGN thread cannot land a stale terminal on the live run`` () =
    // The claim arrives on a thread that is NOT the plugin's mailbox — a legal use of the
    // framework API. Before the `statusLock` fix this reproduced the race: the guard checked
    // "no run is live", the foreign claim published `Running`, and the parked terminal
    // landed on top of it.
    runRig (fun ctx _reg work ->
        System.Threading.Tasks.Task.Run(fun () ->
            match ctx.RunExclusive "tests" work with
            | Claimed
            | SlotBusy -> ())
        |> ignore

        // Give the claim time to reach the framework while the window is open.
        System.Threading.Thread.Sleep 150)
    |> assertNoTerminalOnLiveRun

[<Fact(Timeout = 60000)>]
let ``a claim from the MAILBOX cannot enter the guard's window at all`` () =
    // The production shape, and the structural reason the shipped daemon never hit this:
    // every `ctx.RunExclusive` and `ctx.ReportStatus` in the shipped plugins is lexically
    // inside `Update`, and the agent loop awaits each `Update` before dequeuing the next
    // event, so check, claim and report are totally ordered on one logical thread. With the
    // mailbox parked INSIDE the report, the claim event cannot even be dequeued.
    runRig (fun _ctx reg _work -> reg.Dispatch(DispatchBuildCompleted BuildSucceeded))
    |> assertNoTerminalOnLiveRun

// ---------------------------------------------------------------------------
// a `Custom` message is a cache WRITER, never a cache READER.
//
// Every other event the framework dispatches is an OBSERVATION of the world, and its payload
// is what the cache key is computed from: same key ⇒ same input ⇒ the cached result is the
// result. A `Custom` message is the plugin's OWN post — the DELIVERY of work already done —
// and its payload is NOT in the key: TestPrune's `cacheKeyFor` reads its `TestRunCompleted`
// only far enough to decide whether the result is CACHEABLE, never far enough to IDENTIFY
// it. Two different all-passing runs therefore collide on one key.
//
// So a "hit" on a Custom message is a collision, not a proof of equivalence — and serving it
// SKIPS THE HANDLER, the only thing that folds the finished run into the plugin's state.
// Observed live: `confirm` ran the full suite for 102s, passed 1965 tests, wrote a complete
// CTRF report — and the framework then replayed a cached terminal over the `TestsFinished`
// carrying it, so `test-scope` still answered "no tests ran".
//
// The WRITE stays: a Custom window is how the entry the next `BuildCompleted` hits gets
// minted in the first place.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cache hit must NEVER be replayed over a Custom message — its payload is not in the key`` () =
    async {
        let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
        let cacheKey = ContentHash.create "k"
        let pluginNameStr = "custom-never-replayed"
        let compKey: TaskCache.CompositeKey = { Plugin = pluginNameStr; File = None }

        // A warm entry under EXACTLY the key the Custom message will compute.
        cache.Set
            compKey
            cacheKey
            { CacheKey = cacheKey
              Errors = []
              Status = cachedRunDone
              EmittedEvents = [] }

        let customHandled = ref 0
        let mutable registeredCmd: CommandHandler option = None

        let handler: PluginHandler<unit, string> =
            { Name = PluginName.create pluginNameStr
              Init = ()
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        // Posted by the command below; stands for `TestsFinished`, the
                        // results of a run that HAS ALREADY HAPPENED.
                        | Custom _ ->
                            System.Threading.Interlocked.Increment(customHandled) |> ignore
                            ctx.ReportStatus(completedAt System.DateTime.UtcNow)
                        | _ -> ()

                        return state
                    }
              Commands =
                [ "post-result",
                  PluginCommand.Request(fun ctx _args ->
                      async {
                          ctx.Post "run-finished"
                          return "ok"
                      }) ]
              Subscriptions = Set.empty
              PrepareCommit = None
              CacheKey = Some(fun _ _ -> Some cacheKey)
              Teardown = None }

        let reg =
            registerHandler (servicesWithCache cache (fun (_, cmd) -> registeredCmd <- Some cmd)) handler

        let! _ = registeredCmd.Value [||]

        // The handler MUST run: a cached status is no substitute for the result of a run
        // that actually executed.
        waitUntil (fun () -> !customHandled = 1) 10000
        test <@ !customHandled = 1 @>
    }
    |> Async.RunSynchronously

// ---------------------------------------------------------------------------
// a cache HIT must leave the ledger where a cache MISS leaves it
// ---------------------------------------------------------------------------
//
// The replay used to call `ClearPlugin` — the plugin's ENTIRE ledger — for every
// non-`FileChecked` event, then replay only the errors captured in that one
// batch. Findings for files OUTSIDE the batch were silently destroyed.
//
// A real run never does that: `reportOrClearFile` touches one file at a time, so
// an earlier batch's findings stand. So a cache hit erased findings a cache miss
// keeps — and the verdict gates on the ledger, making it a FALSE GREEN, strictly
// worse than a stale summary.
//
// The assertion is EQUALITY between the two ledgers, deliberately. "Both
// non-empty" would have passed throughout the bug: the batch's own findings were
// always replayed; it was the other files' that vanished.

/// A ledger that records what the framework actually did to it, so a cold run
/// and a cached run can be compared rather than eyeballed.
type private RecordingLedger() =
    let entries = System.Collections.Generic.Dictionary<string, ErrorEntry list>()

    // LOCKED, and not incidentally. The plugin writes from its own async handler
    // while the test thread reads, so an unsynchronised `Dictionary` threw
    // `Collection was modified; enumeration operation may not execute` from
    // inside `Snapshot` at roughly 1 run in 6.
    //
    // I introduced that flake with this test, then made it MORE
    // frequent by replacing a fixed sleep with a poll — the poll
    // calls `Snapshot` in a tight loop exactly while the handler is writing. The
    // poll is still the right wait; a fixed sleep encodes an assumption about the
    // machine. It just has to read a structure that tolerates being read.
    let gate = obj ()

    member _.Report (file: string) (es: ErrorEntry list) =
        lock gate (fun () -> entries[file] <- es)

    member _.ClearFile(file: string) =
        lock gate (fun () -> entries.Remove file |> ignore)

    member _.ClearAll() = lock gate (fun () -> entries.Clear())

    /// Sorted so equality is about content, not insertion order. Materialised
    /// INSIDE the lock — returning a lazy `Seq` would move the enumeration back
    /// outside it and reinstate the race in a subtler form.
    member _.Snapshot() =
        lock gate (fun () -> entries |> Seq.map (fun kv -> kv.Key, kv.Value) |> Seq.sortBy fst |> Seq.toList)

[<WallClock("simulated work: the sleep gives fake work a duration, or widens a race window, so events overlap; every outcome is awaited by an event or a named budget, not by the sleep")>]
[<Fact(Timeout = 20000)>]
let ``a cached whole-run replay leaves findings for files outside the batch`` () =
    async {
        let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
        let cacheKey = ContentHash.create "batch-1"
        let pluginNameStr = "whole-run"

        let entry message =
            { Message = message
              Severity = DiagnosticSeverity.Error
              Line = 1
              Column = 0
              Code = None
              Detail = None }

        // The handler reports ONLY about the file in its batch — the shape a
        // per-file plugin (format-check) has, under a whole-run cache key.
        let handler: PluginHandler<unit, unit> =
            { Name = PluginName.create pluginNameStr
              Init = ()
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | FileChanged _ ->
                            ctx.ReportErrors "/tmp/repo/B.fs" [ entry "B is bad" ]
                            ctx.ReportStatus(completedAt System.DateTime.UtcNow)
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.singleton SubscribeFileChanged
              PrepareCommit = None
              CacheKey = Some(fun _ _ -> Some cacheKey)
              Teardown = None }

        let run (useCache: TaskCache.ITaskCache) =
            async {
                let ledger = RecordingLedger()

                let services =
                    { defaultServices with
                        TaskCache = Some useCache
                        ReportErrors = fun _ file es -> ledger.Report file es
                        ClearErrors = fun _ file -> ledger.ClearFile file
                        ClearPlugin = fun _ -> ledger.ClearAll() }

                // A finding from an EARLIER batch, about a file this batch never
                // mentions. This is the one the blanket clear destroyed.
                ledger.Report "/tmp/repo/A.fs" [ entry "A is bad" ]

                let reg = registerHandler services handler
                reg.Dispatch(DispatchFileChanged(SourceChanged [ "/tmp/repo/B.fs" ]))

                // Poll for the handler's own effect rather than sleeping a fixed
                // 150ms. The sleep passed in isolation and FAILED under full-suite
                // load — a flake I shipped and hit the same day.
                // A fixed wait encodes an assumption about the machine, which is
                // exactly the assumption a loaded CI box breaks.
                let deadline = Deadline.After(System.TimeSpan.FromSeconds 10.0)
                let mutable seen = false

                while not seen && deadline.Remains do
                    if ledger.Snapshot() |> List.exists (fun (f, _) -> f = "/tmp/repo/B.fs") then
                        seen <- true
                    else
                        do! Async.Sleep 10

                return ledger.Snapshot()
            }

        // Cold: populates the cache.
        let! cold = run cache
        // Warm: same batch, served from the cache.
        let! cached = run cache

        // Both must know about A (the earlier batch) and B (this one).
        test <@ cold |> List.map fst = [ "/tmp/repo/A.fs"; "/tmp/repo/B.fs" ] @>

        // THE ASSERTION. Equality, not "both non-empty" — the batch's own finding
        // was replayed even while the bug was live; A.fs was what disappeared.
        test <@ cached = cold @>
    }
    |> Async.RunSynchronously

// --- The plugin context forwards every activity call ---

[<Fact(Timeout = 20000)>]
let ``a plugin's subtask updates reach the host under the plugin's name`` () =
    let updates =
        System.Collections.Concurrent.ConcurrentQueue<string * string * string>()

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "subtasks"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ -> ctx.UpdateSubtask "k" "halfway"
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                UpdateSubtask = fun name key label -> updates.Enqueue(PluginName.value name, key, label) }
            handler

    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
    test <@ List.ofSeq updates = [ "subtasks", "k", "halfway" ] @>

[<Fact(Timeout = 5000)>]
let ``the no-op project graph answers every query with nothing`` () =
    let graph = ProjectGraphAccessor.none
    test <@ graph.ObserveModel() = FsHotWatch.ProjectModel.Observation.Unobserved @>
    test <@ graph.ObserveCheckableFiles() = None @>
    test <@ List.isEmpty (graph.GetAllProjects()) @>
    test <@ List.isEmpty (graph.GetTransitiveDependentProjects "/r/A.fsproj") @>
    test <@ List.isEmpty (graph.GetProjectReferences "/r/A.fsproj") @>
    test <@ graph.GetCanonicalDllPath "/r/A.fsproj" = None @>

// --- A cached failure replays as a failure ---

[<Fact(Timeout = 20000)>]
let ``a cached failure replays as Failed, whole-run and per file, without re-running the plugin`` () =
    // The first dispatch of each event fails and is cached; the second is a hit and
    // must stay red — a replayed failure that came back green would pass `check` on
    // an unchanged broken tree.
    let cache = TaskCache.InMemoryTaskCache()
    let statuses = System.Collections.Concurrent.ConcurrentQueue<PluginStatus>()
    let updates = ref 0

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "cached-red"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    System.Threading.Interlocked.Increment(updates) |> ignore

                    match event with
                    | FileChanged _
                    | FileChecked _ -> ctx.ReportStatus(PluginStatus.failedNow "red" "1 failed" System.TimeSpan.Zero)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged; SubscribeFileChecked ]
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(ContentHash.create "k"))
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ReportStatus = fun _ s -> statuses.Enqueue s
                TaskCache = Some(cache :> TaskCache.ITaskCache) }
            handler

    let failures () =
        statuses
        |> Seq.filter (function
            | Failed("red", _, _) -> true
            | _ -> false)
        |> Seq.length

    for event in
        [ DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ])
          DispatchFileChecked(unmodelledResult "/tmp/repo/A.fs") ] do
        dispatchAndSettle reg event
        let ranBefore = updates.Value
        let failedBefore = failures ()
        dispatchAndSettle reg event
        test <@ updates.Value = ranBefore @>
        test <@ failures () = failedBefore + 1 @>

// --- A shared run whose work cannot even be built ---

type private FactoryMsg = FactoryFailed of string

[<Fact(Timeout = 20000)>]
let ``a shared run whose work factory throws folds the plugin's failure message`` () =
    let folded = System.Collections.Concurrent.ConcurrentQueue<string>()

    let handler: PluginHandler<unit, FactoryMsg> =
        { Name = PluginName.create "factory"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        let claim =
                            ctx.RunExclusiveShared
                                "work"
                                "artifacts"
                                (fun _ -> failwith "factory boom")
                                (fun _ -> Ready)
                                (fun failure -> FactoryFailed failure.Message)

                        test <@ claim = SharedClaimed @>
                    | Custom(FactoryFailed message) -> folded.Enqueue message
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let reg = registerHandler defaultServices handler
    reg.Dispatch(DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))
    test <@ waitUntilTrue (fun () -> not folded.IsEmpty) 10000 @>
    test <@ List.ofSeq folded = [ "factory boom" ] @>

// --- Everything a cached plugin reports is captured for its entry ---

[<Fact(Timeout = 20000)>]
let ``a cached plugin's error reports and emitted events are captured into its entry in order`` () =
    // A replay can only re-fire what the capture recorded, so each report and emission
    // must land in the entry, in the order the plugin made them, and still reach the host.
    let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
    let runId = System.Guid.NewGuid()
    let startedAt = System.DateTime.UtcNow
    let hostCalls = System.Collections.Concurrent.ConcurrentQueue<string>()

    let emitted: TaskCache.CachedEvent list =
        [ TaskCache.CachedBuildCompleted BuildSucceeded
          TaskCache.CachedTestRunStarted
              { RunId = runId
                StartedAt = startedAt
                Origin = TestRunOrigin.Launched }
          TaskCache.CachedTestProgress
              { RunId = runId
                NewResults = Map.empty }
          TaskCache.CachedTestRunCompleted
              { RunId = runId
                TotalElapsed = System.TimeSpan.Zero
                Outcome = TestRunOutcome.Normal
                Results = Map.empty
                Verification = Ran RunScope.FullSuite }
          TaskCache.CachedCommandCompleted
              { Name = "noop"
                Outcome = CommandSucceeded "ok" } ]

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "capturer"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.ClearAllErrors()
                        ctx.ClearErrors "/tmp/clear-me.fs"
                        ctx.ReportErrors "/tmp/has-errors.fs" [ ErrorEntry.error "x" ]

                        for event in emitted do
                            match event with
                            | TaskCache.CachedBuildCompleted r -> ctx.EmitBuildCompleted r
                            | TaskCache.CachedTestRunStarted r -> ctx.EmitTestRunStarted r
                            | TaskCache.CachedTestProgress r -> ctx.EmitTestProgress r
                            | TaskCache.CachedTestRunCompleted r -> ctx.EmitTestRunCompleted r
                            | TaskCache.CachedCommandCompleted r -> ctx.EmitCommandCompleted r

                        ctx.ReportStatus(PluginStatus.completedNow "done" System.TimeSpan.Zero)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(ContentHash.create "k"))
          Teardown = None }

    let reg =
        registerHandler
            { defaultServices with
                ClearPlugin = fun _ -> hostCalls.Enqueue "clear-plugin"
                ClearErrors = fun _ file -> hostCalls.Enqueue $"clear %s{file}"
                ReportErrors = fun _ file _ -> hostCalls.Enqueue $"report %s{file}"
                EmitBuildCompleted = fun _ -> hostCalls.Enqueue "build"
                EmitTestRunStarted = fun _ -> hostCalls.Enqueue "test-started"
                EmitTestProgress = fun _ -> hostCalls.Enqueue "test-progress"
                EmitTestRunCompleted = fun _ -> hostCalls.Enqueue "test-completed"
                EmitCommandCompleted = fun _ -> hostCalls.Enqueue "command"
                TaskCache = Some cache }
            handler

    dispatchAndSettle reg (DispatchFileChanged(SourceChanged [ "/tmp/repo/A.fs" ]))

    let entry =
        cache.TryGet { Plugin = "capturer"; File = None } (ContentHash.create "k")

    test <@ entry.IsSome @>

    test
        <@
            entry.Value.Errors = [ "*", []
                                   "/tmp/clear-me.fs", []
                                   "/tmp/has-errors.fs", [ ErrorEntry.error "x" ] ]
        @>

    test <@ entry.Value.EmittedEvents = emitted @>

    for call in
        [ "clear-plugin"
          "clear /tmp/clear-me.fs"
          "report /tmp/has-errors.fs"
          "build"
          "test-started"
          "test-progress"
          "test-completed"
          "command" ] do
        test <@ hostCalls |> Seq.contains call @>

// ---------------------------------------------------------------------------
// a per-file cache hit is handed to a state that records replays
// ---------------------------------------------------------------------------

/// A state recording each replay the framework hands it, in order.
type private ReplayLog =
    { Replays: (string * int64 option * Result<string list, string>) list }

    interface IFileReplayState<ReplayLog> with
        member this.ReplaySummary tally =
            $"%d{this.Replays.Length} replays, %d{tally.Replayed} this run"

        member this.Replayed _ currentModel result analysis =
            let findings = analysis |> Result.map (List.map _.Message)
            { Replays = this.Replays @ [ AbsFilePath.value result.File, currentModel, findings ] }

[<Fact(Timeout = 20000)>]
let ``a per-file cache hit replays each cached outcome into the state, with no model published`` () =
    let cache = TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache
    let cacheKey = ContentHash.create "replay"
    let pluginNameStr = "file-replay"
    let verdict = RunVerdict.create "summary" System.TimeSpan.Zero

    // FileDone's run reported a finding for it, cleared a sibling, and reported again:
    // the findings handed over are the ones its last report for the file left.
    let fileDoneErrors =
        [ "/tmp/repo/FileDone.fs", [ ErrorEntry.error "replaced" ]
          "/tmp/repo/Sibling.fs", []
          "/tmp/repo/FileDone.fs", [ ErrorEntry.error "kept" ] ]

    // RunDone's run cleared the whole plugin after reporting: nothing is left.
    let runDoneErrors =
        [ "/tmp/repo/RunDone.fs", [ ErrorEntry.error "cleared" ]; "*", [] ]

    let cached =
        [ "/tmp/repo/FileDone.fs", TaskCache.CachedFileCompleted System.TimeSpan.Zero, fileDoneErrors
          "/tmp/repo/FileFailed.fs", TaskCache.CachedFileFailed("file failed", System.TimeSpan.Zero), []
          "/tmp/repo/RunDone.fs", TaskCache.CachedRunCompleted verdict, runDoneErrors
          "/tmp/repo/RunFailed.fs", TaskCache.CachedRunFailed("run failed", verdict), [] ]

    for file, status, errors in cached do
        cache.Set
            { Plugin = pluginNameStr
              File =
                Some(
                    CachePathIdentity.ofPath defaultServices.RepoRoot file
                    |> CachePathIdentity.toKey
                ) }
            cacheKey
            { CacheKey = cacheKey
              Errors = errors
              Status = status
              EmittedEvents = [] }

    let mutable observe: CommandHandler option = None

    let handler: PluginHandler<ReplayLog, unit> =
        { Name = PluginName.create pluginNameStr
          Init = { Replays = [] }
          Update = fun _ _ _ -> failwith "every event here is a cache hit"
          Commands =
            [ "replays",
              PluginCommand.Observe(fun _ state _ ->
                  async {
                      return
                          state.Replays
                          |> List.map (fun (file, model, analysis) -> $"%s{file} %A{model} %A{analysis}")
                          |> String.concat "\n"
                  }) ]
          Subscriptions = Set.singleton SubscribeFileChecked
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some cacheKey)
          Teardown = None }

    let reg =
        registerHandler (servicesWithCache cache (fun (_, cmd) -> observe <- Some cmd)) handler

    for file, _, _ in cached do
        dispatchAndAwait reg (DispatchFileChecked(unmodelledResult file))

    let replays = observe.Value [||] |> Async.RunSynchronously

    test
        <@
            replays = String.concat
                "\n"
                [ "/tmp/repo/FileDone.fs None Ok [\"kept\"]"
                  "/tmp/repo/FileFailed.fs None Error \"file failed\""
                  "/tmp/repo/RunDone.fs None Ok []"
                  "/tmp/repo/RunFailed.fs None Error \"run failed\"" ]
        @>

/// The repository host: one process serving every attached worktree of a repository.
///
/// It owns the repository's control state (`RepositoryIdentity.repositoryControlPaths`):
/// a singleton lock, its pid, and the endpoint. It answers attaches, holds one
/// `WorktreeSession` per attached worktree, and routes each session call to that
/// session's daemon.
///
/// Attaching a worktree is one transaction, and it can fail at any step without
/// leaving anything behind:
///
/// 1. the handshake (`AttachHandshake.decide`);
/// 2. the client's environment against the host's (MSBuild evaluation in this process
///    reads the host's);
/// 3. the worktree's .NET SDK against the one this process loaded;
/// 4. the worktree's own `.fshw/daemon.lock`, the lock its per-worktree daemon takes,
///    so the two never serve one worktree at once;
/// 5. building the session.
///
/// The worktree then carries a `.fshw/host-session.json` naming the host and session,
/// so tools that find the lock taken can say who holds it. A dead host's record is
/// detectably stale — its pid is gone, and the OS released its lock with it — so the
/// next attach or per-worktree daemon simply takes the worktree over.
module FsHotWatch.RepositoryHost

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open FsHotWatch.AttachHandshake
open FsHotWatch.DaemonIdentity
open FsHotWatch.HostLifecycle
open FsHotWatch.RepositoryIdentity
open FsHotWatch.RepositoryIpc
open FsHotWatch.SessionRegistry
open FsHotWatch.SessionScope

// ---------------------------------------------------------------------------
// The worktree's record of its host session
// ---------------------------------------------------------------------------

/// What `.fshw/host-session.json` says: which host process serves the worktree, on
/// which endpoint, as which session.
type HostSessionRecord =
    { HostPid: int
      Endpoint: string
      Session: SessionId }

module HostSessionRecord =
    let path (worktreeRoot: string) =
        Path.Combine(FsHwPaths.root worktreeRoot, "host-session.json")

    let render (record: HostSessionRecord) : string =
        let node = JsonObject()
        node["hostPid"] <- JsonValue.Create record.HostPid
        node["endpoint"] <- JsonValue.Create record.Endpoint
        node["session"] <- JsonValue.Create(SessionId.render record.Session)
        node.ToJsonString()

    let tryParse (json: string) : HostSessionRecord option =
        try
            match JsonNode.Parse json with
            | :? JsonObject as node ->
                let pid = node["hostPid"].GetValue<int>()
                let endpoint = node["endpoint"].GetValue<string>()

                SessionId.tryParse (node["session"].GetValue<string>())
                |> Option.map (fun session ->
                    { HostPid = pid
                      Endpoint = endpoint
                      Session = session })
            | _ -> None
        with _ ->
            None

    /// The worktree's record, when there is one and the host process it names is
    /// still alive. A record naming a dead process is stale, and reads as absent.
    let tryReadLive (isAlive: int -> bool) (worktreeRoot: string) : HostSessionRecord option =
        let file = path worktreeRoot

        if File.Exists file then
            (try
                Some(File.ReadAllText file)
             with _ ->
                 None)
            |> Option.bind tryParse
            |> Option.filter (fun r -> isAlive r.HostPid)
        else
            None

/// Whether a host whose pid probed `liveness` is one to route to. Only `Alive` is: a host
/// record names an endpoint, and one that cannot be shown alive (`Unknown`, which includes
/// a pid that is not positive) is not routed to. The worktree's own daemon serves
/// instead, and the repository lock still keeps a second host from starting beside a
/// live one.
let internal isLive (liveness: ProcessHelper.Liveness) : bool =
    match liveness with
    | ProcessHelper.Liveness.Alive -> true
    | ProcessHelper.Liveness.Gone
    | ProcessHelper.Liveness.Unknown _ -> false

/// Whether the host process with this pid is running, by the one probe
/// (`ProcessHelper.isProcessAlive`) read through `isLive`.
let processAlive (pid: int) : bool =
    isLive (ProcessHelper.isProcessAlive pid)

// ---------------------------------------------------------------------------
// The worktree lock
// ---------------------------------------------------------------------------

/// The lock a per-worktree daemon holds for its lifetime (`fshw start`).
let worktreeLockPath (worktreeRoot: string) =
    Path.Combine(FsHwPaths.root worktreeRoot, "daemon.lock")

/// Take the worktree's lock, or `None` when another process holds it.
let tryLockWorktree (worktreeRoot: string) : IDisposable option =
    Directory.CreateDirectory(FsHwPaths.root worktreeRoot) |> ignore

    try
        Some(new FileStream(worktreeLockPath worktreeRoot, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
    with :? IOException ->
        None

// ---------------------------------------------------------------------------
// The host
// ---------------------------------------------------------------------------

/// What a host is, and what it is given to start sessions with.
[<NoComparison; NoEquality>]
type HostSettings =
    {
        Identity: HostIdentity
        Control: RepositoryControlPaths
        /// This process's environment, captured in the worktree that launched it.
        Environment: SessionEnvironment
        /// The .NET SDK version this process loaded.
        Toolchain: string
        /// The .NET SDK version a worktree selects, under its client's environment.
        ToolchainOf: ResolvedWorktree -> SessionEnvironment -> string
        /// Where a session's log lines go.
        SinkFor: ResolvedWorktree -> Logging.LogSink
        /// Watch a worktree's configuration; the callback reloads its session.
        WatchConfig: ResolvedWorktree -> (unit -> unit) -> IDisposable
        /// Released when a worktree's session ends. A per-worktree daemon releases
        /// everything by exiting; a host outlives its sessions, so what a session leaves
        /// in the process (pooled database connections, say) is released here.
        SessionResources: ResolvedWorktree -> IDisposable list
        /// Anything more the host reports about itself (its shared watcher, say).
        Describe: unit -> JsonObject
    }

/// This process's footprint now: its working set, its managed heap, and the memory the GC
/// has committed. Read on each `status --repository`; no collection is forced.
let footprint () : JsonObject =
    let reading = ScanMetrics.readResources false
    let node = JsonObject()
    node["workingSetBytes"] <- JsonValue.Create reading.RssBytes
    node["managedBytes"] <- JsonValue.Create reading.ManagedBytes
    node["gcCommittedBytes"] <- JsonValue.Create(GC.GetGCMemoryInfo().TotalCommittedBytes)
    node

/// Repository-level RPCs: the host's own surface, next to each session's.
type HostRpcTarget(listSessions: unit -> string, stop: unit -> unit) =
    /// Every attached session, and the host process behind them, as JSON.
    member _.ListSessions() : string = listSessions ()

    /// Stop the host, ending every session.
    member _.StopHost() : string =
        stop ()
        "stopping"

/// `servingBound`: how long a session call waits for a just-attached session to begin
/// serving before it is refused.
///
/// `events` is the host's lifecycle record (`HostLifecycle`); without one, the host counts
/// in memory and writes no log.
type RepositoryHost
    (settings: HostSettings, registry: SessionRegistry, stop: unit -> unit, servingBound: TimeSpan, ?events: EventLog) =
    let attaching = new SemaphoreSlim(1, 1)
    let hostPid = Environment.ProcessId
    let startedAt = DateTime.UtcNow

    let events =
        events
        |> Option.defaultWith (fun () -> EventLog(None, hostPid, (fun () -> DateTime.UtcNow)))

    do
        registry.OnSessionEnded(fun (session, how) ->
            events.Record(HostEvent.SessionEnded(session.Id, session.Worktree.Root.Value, how)))

    /// Set once the host has decided to exit; read and written only under `attaching`.
    let mutable retired = false

    let refuse refusal = Refused(refusal, settings.Identity)

    /// Build a fresh session for `worktree`, or refuse; nothing is left behind on a
    /// refusal. `id` is the incarnation the handshake minted.
    let startSession (id: SessionId) (worktree: ResolvedWorktree) (request: AttachRequest) : AttachResponse =
        let environment = SessionEnvironment.create worktree.Root.Value request.Environment

        match SessionEnvironment.msbuildMismatches settings.Environment environment with
        | _ :: _ as mismatches -> refuse (AttachRefusal.EnvironmentMismatch mismatches)
        | [] ->
            let toolchain = settings.ToolchainOf worktree environment

            if toolchain <> settings.Toolchain then
                refuse (AttachRefusal.ToolchainMismatch(toolchain, settings.Toolchain))
            else
                match tryLockWorktree worktree.Root.Value with
                | None -> refuse (AttachRefusal.WorktreeOwnedByDaemon(PidFile.tryReadDaemon worktree.Root.Value))
                | Some lock ->
                    let record = HostSessionRecord.path worktree.Root.Value

                    FsHwPaths.atomicWriteAllText
                        record
                        (HostSessionRecord.render
                            { HostPid = hostPid
                              Endpoint = settings.Control.Endpoint
                              Session = id })

                    let forget =
                        { new IDisposable with
                            member _.Dispose() =
                                // Only this session's record: a later session may have
                                // written its own by the time this one is released.
                                match HostSessionRecord.tryReadLive (fun _ -> true) worktree.Root.Value with
                                | Some r when r.Session = id -> File.Delete record
                                | _ -> () }

                    let spec =
                        { Worktree = worktree
                          Config = request.Config
                          Environment = environment
                          Sink = settings.SinkFor worktree
                          Owned = [ forget; lock ] @ settings.SessionResources worktree }

                    match registry.Start(id, spec) with
                    | Error reason -> refuse (AttachRefusal.SessionStartFailed reason)
                    | Ok session ->
                        let watch = settings.WatchConfig worktree (fun () -> session.Stop())

                        session.Ended.ContinueWith(fun (_: Task<SessionEnd>) -> watch.Dispose())
                        |> ignore

                        Attached(id, AttachDisposition.NewSession, settings.Identity)

    let mint () = SessionIncarnation.mint ()

    let freshId (worktree: ResolvedWorktree) =
        { Repository = worktree.Repository
          Worktree = worktree.Worktree
          Incarnation = mint () }

    /// Answer one attach request. Attaches are serialized: each is a transaction over
    /// the registry and a worktree's lock.
    let attach (requestJson: string) : string =
        attaching.Wait()

        try
            // A retired host starts nothing: the connection closes unanswered, and the
            // client reads that as a host that has gone (`RepositoryHostMode.attach`).
            if retired then
                raise (InvalidOperationException "the repository host is exiting; it starts no session")

            let answer (request: AttachRequest) =
                let derived = resolveWorktree request.ClaimedRoot
                let decided = decide settings.Identity derived registry.Live mint request

                match derived with
                // A worktree that does not resolve is only ever refused.
                | Error _ -> decided
                | Ok worktree ->
                    match decided with
                    | Attached(id, AttachDisposition.NewSession, _) -> startSession id worktree request
                    | Attached(live, AttachDisposition.RejoinedConfigChanged, _) ->
                        // The configuration changed under the live session: replace it
                        // with a new incarnation, so nothing from the old one survives.
                        registry.Detach live |> ignore

                        match startSession (freshId worktree) worktree request with
                        | Attached(id, _, h) -> Attached(id, AttachDisposition.RejoinedConfigChanged, h)
                        | refused -> refused
                    | _ -> decided

            // `claimed`, the root the client claimed, is for the lifecycle record: empty
            // when the request could not be read.
            let claimed, response =
                match decodeRequest requestJson with
                // Answered with the refusal naming why it could not be read.
                | Error _ -> "", respond settings.Identity resolveWorktree registry.Live mint requestJson
                | Ok request -> request.ClaimedRoot, answer request

            match response with
            | Refused(refusal, _) ->
                Logging.warn
                    "host"
                    $"attach refused (%s{AttachRefusal.kind refusal}): %s{AttachRefusal.describe refusal}"

                events.Record(HostEvent.Refused(AttachRefusal.kind refusal, claimed))
            | Attached(id, disposition, _) ->
                Logging.info "host" $"attached %s{SessionId.render id} (%A{disposition})"

                let root =
                    registry.TryGet id
                    |> Option.map (fun s -> s.Worktree.Root.Value)
                    |> Option.defaultValue claimed

                events.Record(HostEvent.Attached(id, root, disposition))

            encodeResponse response
        finally
            attaching.Release() |> ignore

    /// End the session an attach started when its answer never reached the client:
    /// nobody knows its id, so nobody would ever stop it, and while it lives the host
    /// never goes idle. A rejoined session was started by an earlier attach, and stays.
    let undelivered (responseJson: string) : unit =
        match decodeResponse responseJson with
        | Ok(AttachedReply(id, (AttachDisposition.NewSession | AttachDisposition.RejoinedConfigChanged), _)) ->
            attaching.Wait()

            try
                Logging.warn "host" $"ending %s{SessionId.render id}: its attach was never answered"
                events.Record(HostEvent.Undelivered id)
                registry.Detach id |> ignore
            finally
                attaching.Release() |> ignore
        | _ -> ()

    /// Route a session call: the live incarnation's RPC configuration, once it serves.
    let session (id: SessionId) (invocation: InvocationId) : Task<Result<Ipc.DaemonRpcConfig, string * string>> =
        task {
            match registry.TryGet id with
            | Some live ->
                let! _ = Task.WhenAny(live.Serving, Task.Delay servingBound)

                if live.Serving.IsCompletedSuccessfully then
                    Logging.debug "host" $"invocation %s{invocation.Value} → %s{SessionId.render id}"
                    return Ok live.Serving.Result
                else
                    return
                        Error("session-not-serving", $"session %s{SessionId.render id} is not serving; attach afresh")
            | None ->
                let refusal =
                    match registry.TryGetWorktree id.Worktree with
                    | Some other -> AttachRefusal.StaleIncarnation(id, other.Id)
                    | None -> AttachRefusal.UnknownSession id

                return Error(AttachRefusal.kind refusal, AttachRefusal.describe refusal)
        }

    let listSessions () : string =
        let node = settings.Describe()
        node["hostPid"] <- JsonValue.Create hostPid
        node["repository"] <- JsonValue.Create settings.Identity.Repository.Value
        node["endpoint"] <- JsonValue.Create settings.Control.Endpoint
        node["startedAt"] <- JsonValue.Create(startedAt.ToString "o")
        node["footprint"] <- footprint ()
        node["lifecycle"] <- Tally.toJson (defaultArg events.Path "") events.Tally
        let sessions = JsonArray()

        for s in registry.Sessions |> List.sortBy (fun s -> s.Worktree.Root.Value) do
            let entry = JsonObject()
            entry["session"] <- JsonValue.Create(SessionId.render s.Id)
            entry["root"] <- JsonValue.Create s.Worktree.Root.Value
            entry["config"] <- JsonValue.Create s.Config.Value
            entry["serving"] <- JsonValue.Create s.Serving.IsCompletedSuccessfully
            entry["scanGeneration"] <- JsonValue.Create(s.Daemon.GetScanGeneration())
            entry["attachedAt"] <- JsonValue.Create(s.AttachedAt.ToString "o")
            entry["publications"] <- ProjectModelWire.publicationsPayload (s.Daemon.Publications())
            entry["snapshot"] <- SnapshotEpoch.SnapshotStatus.payload (s.Daemon.SnapshotStatus())
            // AUTOMATION-1705: a session waiting for a client after a VCS operation says so.
            entry["vcs"] <- VcsQuiet.Notice.payload (s.Daemon.VcsNotice())
            entry["admission"] <- WorkScheduler.LaneStatus.payload (s.Daemon.Pipeline.Admission.Status())
            entry["liveResults"] <- LiveResults.LiveResultsStatus.payload (s.Daemon.Host.LiveResults.Status())

            s.Daemon.Processes
            |> Option.iter (fun lane -> entry["processAdmission"] <- WorkScheduler.LaneStatus.payload (lane.Status()))

            sessions.Add entry

        node["sessions"] <- sessions
        node.ToJsonString()

    member _.Registry = registry

    /// Decide to exit for want of work: true, and no attach starts a session after it,
    /// only when no session is attached and no attach is in flight. Taken under the
    /// attach lock, so the decision and an attach cannot interleave: an attach builds its
    /// session before the registry holds it (a `dotnet --version` probe of up to 30s on a
    /// real host), and a host reading "no session" then would exit under a client it was
    /// about to answer `Attached`.
    member _.TryRetire() : bool =
        if attaching.Wait 0 then
            try
                retired <- List.isEmpty registry.Sessions
                retired
            finally
                attaching.Release() |> ignore
        else
            false

    member _.Handlers: EndpointHandlers =
        { Attach = attach
          Undelivered = undelivered
          Session = session
          Repository = fun _ -> box (HostRpcTarget(listSessions, stop)) }

    member _.ListSessions() = listSessions ()

// ---------------------------------------------------------------------------
// Running a host process
// ---------------------------------------------------------------------------

/// How long a host with no sessions stays up before it exits.
let DefaultIdleGrace = TimeSpan.FromMinutes 5.0

/// One tick of a host's idle watch: when its idle time now began (`Some`), or `None`
/// to exit. `busy` is whether a session is attached; `tryRetire` is asked only once the
/// grace has passed, and an attach it finds in flight is work, so the grace starts over.
let internal idleTick
    (idleGrace: TimeSpan)
    (now: DateTime)
    (idleSince: DateTime)
    (busy: bool)
    (tryRetire: unit -> bool)
    : DateTime option =
    if busy then Some now
    elif now - idleSince < idleGrace then Some idleSince
    elif tryRetire () then None
    else Some now

/// What running a host came to.
[<RequireQualifiedAccess>]
type HostRun =
    /// Another process holds the repository's host lock.
    | AlreadyRunning of pid: int option
    /// The host served until it was stopped, or went idle.
    | Stopped
    /// Something exists at the repository's virtual root, which must never exist.
    | VirtualRootExists of path: string

/// Stop a host whose footprint stayed above the memory cap: its sessions first, each for that
/// cause, so that every one of them tells its waiting clients; then the host itself.
let internal stopForMemory
    (registry: SessionRegistry)
    (reason: StopReason ref)
    (cts: CancellationTokenSource)
    (breach: OperationWatchdog.MemoryCapBreach)
    : unit =
    reason.Value <- StopReason.MemoryCap

    for session in registry.Sessions do
        session.StopFor(DaemonStop.MemoryCap breach)

    cts.Cancel()

/// `runObserved`, reading the idle watch's time from `now`: a test moves it to cross the
/// grace when it says, not when a loaded box gets there.
let internal runObservedOn
    (now: unit -> DateTime)
    (observe: SessionRegistry -> IDisposable)
    (settings: HostSettings)
    (factory: SessionFactory)
    (idleGrace: TimeSpan)
    (cts: CancellationTokenSource)
    : HostRun =
    Directory.CreateDirectory settings.Control.Directory |> ignore

    let lock =
        try
            Some(new FileStream(settings.Control.LockFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        with :? IOException ->
            None

    match lock with
    | None ->
        let pid = PidFile.tryRead settings.Control.PidFile
        HostRun.AlreadyRunning pid
    | Some lock when Path.Exists settings.Control.VirtualRoot ->
        lock.Dispose()
        HostRun.VirtualRootExists settings.Control.VirtualRoot
    | Some lock ->
        try
            File.WriteAllText(settings.Control.PidFile, string Environment.ProcessId)
            File.WriteAllText(settings.Control.IdentityFile, BinaryIdentity.render settings.Identity.Protocol.Binary)

            let events =
                EventLog(Some(eventLogPath settings.Control), Environment.ProcessId, (fun () -> DateTime.UtcNow))

            events.Start()
            let reason = ref StopReason.Requested

            let ran =
                using (new SessionRegistry(factory)) (fun registry ->
                    // Not `use`: its null check is a branch no caller can take.
                    let observed = observe registry

                    try
                        let host =
                            RepositoryHost(settings, registry, (fun () -> cts.Cancel()), PreambleBound, events)

                        Logging.info
                            "host"
                            $"repository host pid=%d{Environment.ProcessId} serving %s{settings.Identity.Repository.Value} on %s{settings.Control.Endpoint}"

                        // Started on this thread, so the endpoint accepts attaches before the host
                        // goes on (see `Daemon.RunWith`).
                        let serving =
                            Async.StartImmediateAsTask(
                                RepositoryIpc.serve
                                    settings.Control.Endpoint
                                    host.Handlers
                                    (stopForMemory registry reason cts)
                                    cts
                            )

                        // Idle exit: no session attached for the whole grace period.
                        let mutable idleSince = now ()

                        while not cts.IsCancellationRequested do
                            cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds 1.0) |> ignore

                            let busy = not (List.isEmpty registry.Sessions)

                            match idleTick idleGrace (now ()) idleSince busy host.TryRetire with
                            | Some since -> idleSince <- since
                            | None ->
                                Logging.info "host" $"no session for %s{string idleGrace}; exiting"
                                reason.Value <- StopReason.Idle
                                cts.Cancel()

                        serving.Wait(
                            Ipc.IpcServer.ConnectionDrainBound
                            + Ipc.IpcServer.ReleaseBound
                            + TimeSpan.FromSeconds 1.0
                        )
                        |> ignore

                        File.Delete settings.Control.PidFile
                        HostRun.Stopped
                    finally
                        observed.Dispose())

            // After the registry ended every session, so the stop is the host's last line:
            // the next host reads it to tell a clean exit from a crash.
            events.Record(HostEvent.HostStopped reason.Value)
            ran
        finally
            lock.Dispose()

/// `run`, handing `observe` the host's session registry once it exists; what `observe`
/// returns is disposed before the registry ends its sessions. A signal handler reads the
/// live sessions through it, to reap what every session spawned.
let runObserved
    (observe: SessionRegistry -> IDisposable)
    (settings: HostSettings)
    (factory: SessionFactory)
    (idleGrace: TimeSpan)
    (cts: CancellationTokenSource)
    : HostRun =
    // The idle grace is awake time (AUTOMATION-1488): a host is not idle for the time the box slept.
    runObservedOn HostClock.awakeUtc observe settings factory idleGrace cts

/// Take the repository's host lock, serve the endpoint until `cts` is cancelled or no
/// session has been attached for `idleGrace`, then end every session and release the
/// control state.
let run
    (settings: HostSettings)
    (factory: SessionFactory)
    (idleGrace: TimeSpan)
    (cts: CancellationTokenSource)
    : HostRun =
    runObserved
        (fun _ ->
            { new IDisposable with
                member _.Dispose() = () })
        settings
        factory
        idleGrace
        cts

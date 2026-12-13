/// The repository host: attaching is a transaction that refuses loudly and leaves
/// nothing behind, a refused client never disturbs the sessions already attached, and a
/// worktree is served by the host or by its own daemon — never both.
module FsHotWatch.Tests.RepositoryHostTests

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.AttachHandshake
open FsHotWatch.Daemon
open FsHotWatch.DaemonIdentity
open FsHotWatch.RepositoryHost
open FsHotWatch.RepositoryIdentity
open FsHotWatch.RepositoryIpc
open FsHotWatch.SessionRegistry
open FsHotWatch.SessionScope
open FsHotWatch.Tests.TestHelpers

let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

let private inertWatcher: Daemon.WatcherFactory =
    fun _ _ _ _ _ ->
        { Mode = Watcher.WatcherMode.NativeEvents
          Disposables = [] }

let private resolved (root: string) =
    match resolveWorktree root with
    | Ok r -> r
    | Error e -> failwith (IdentityError.describe e)

let private hostEnv = Map.ofList [ "PATH", "/usr/bin:/bin"; "DOTNET_ROOT", "/sdk" ]

let private noop =
    { new IDisposable with
        member _.Dispose() = () }

/// A repository — a jj primary `r` with a nested secondary `r/.workspaces/b` — and a
/// state home for its host.
[<NoComparison; NoEquality>]
type private Fixture =
    { Primary: ResolvedWorktree
      Secondary: ResolvedWorktree
      StateHome: string }

let private withRepository (body: Fixture -> unit) =
    withTempDir "host" (fun dir ->
        let canonical =
            match canonicalize dir with
            | Ok c -> c.Value
            | Error e -> failwith (IdentityError.describe e)

        let primary = Path.Combine(canonical, "r")
        Directory.CreateDirectory(Path.Combine(primary, ".jj", "repo")) |> ignore
        Directory.CreateDirectory(Path.Combine(primary, "src")) |> ignore
        let b = Path.Combine(primary, ".workspaces", "b")
        Directory.CreateDirectory(Path.Combine(b, ".jj")) |> ignore
        Directory.CreateDirectory(Path.Combine(b, "src")) |> ignore
        File.WriteAllText(Path.Combine(b, ".jj", "repo"), "../../../.jj/repo")

        body
            { Primary = resolved primary
              Secondary = resolved b
              StateHome = Path.Combine(canonical, "state") })

let private settingsFor (fx: Fixture) : HostSettings =
    { Identity =
        { Protocol = ProtocolIdentity.current ()
          Repository = fx.Primary.Repository }
      Control = repositoryControlPaths fx.StateHome fx.Primary.Repository
      Environment = SessionEnvironment.create fx.Primary.Root.Value hostEnv
      Toolchain = "10.0.100"
      ToolchainOf = fun _ _ -> "10.0.100"
      SinkFor =
        fun _ ->
            { Write = ignore
              Level = Logging.LogLevel.Info
              File = None }
      WatchConfig = fun _ _ -> noop
      SessionResources = fun _ -> []
      Describe = fun () -> JsonObject() }

let private hostProcesses = WorkScheduler.Scheduler 2

let private daemonFactory: SessionFactory =
    fun spec ->
        Daemon.createWithWatcherFactory
            nullChecker
            spec.Worktree.Root.Value
            { watchingDaemonOptions with
                Hosting =
                    FsHotWatch.DaemonHosting.hostedBy inertWatcher (fun _ -> nullChecker) (WorkScheduler.Scheduler 1)
                    |> FsHotWatch.DaemonHosting.withProcesses hostProcesses }
            inertWatcher

let private requestFrom (worktree: ResolvedWorktree) (config: string) =
    { requestFor (ProtocolIdentity.current ()) worktree IncarnationExpectation.Fresh (ConfigDigest.ofText config) with
        Environment = hostEnv }

/// A host driven through its handlers, with no pipe.
let private withHost
    (settings: Fixture -> HostSettings)
    (factory: SessionFactory)
    (body: Fixture -> RepositoryHost -> unit)
    =
    withRepository (fun fx ->
        use registry = new SessionRegistry(factory)
        let host = RepositoryHost(settings fx, registry, ignore, TimeSpan.FromSeconds 10.0)
        body fx host)

let private attachVia (host: RepositoryHost) (request: AttachRequest) =
    match decodeResponse (host.Handlers.Attach(encodeRequest request)) with
    | Ok reply -> reply
    | Error e -> failwith $"%A{e}"

let private attachedId reply =
    match reply with
    | AttachedReply(id, _, _) -> id
    | RefusedReply(kind, message, _) -> failwith $"refused %s{kind}: %s{message}"

let private refusalKind reply =
    match reply with
    | RefusedReply(kind, _, _) -> kind
    | AttachedReply _ -> "attached"

let private refusalMessage reply =
    match reply with
    | RefusedReply(_, message, _) -> message
    | AttachedReply _ -> ""

let private sessionCall (host: RepositoryHost) (id: SessionId) =
    host.Handlers.Session id (InvocationId.mint ()) |> fun t -> t.Result

// ---------------------------------------------------------------------------
// Attaching
// ---------------------------------------------------------------------------

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``two worktrees attach as two sessions, each routed to its own daemon`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))
        let b = attachedId (attachVia host (requestFrom fx.Secondary "b"))
        test <@ a <> b @>

        let hostOf id =
            match sessionCall host id with
            | Ok config -> config.Host
            | Error e -> failwith $"%A{e}"

        let sa = (host.Registry.TryGet a).Value
        let sb = (host.Registry.TryGet b).Value
        test <@ obj.ReferenceEquals(hostOf a, sa.Daemon.Host) @>
        test <@ obj.ReferenceEquals(hostOf b, sb.Daemon.Host) @>
        let listed = JsonNode.Parse(host.ListSessions())

        let roots =
            listed["sessions"].AsArray()
            |> Seq.map (fun s -> s["root"].GetValue<string>())
            |> List.ofSeq

        test <@ roots = List.sort [ fx.Primary.Root.Value; fx.Secondary.Root.Value ] @>
        test <@ listed["hostPid"].GetValue<int>() = Environment.ProcessId @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``status --repository carries each session's own admission counts`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        attachVia host (requestFrom fx.Primary "a") |> attachedId |> ignore
        attachVia host (requestFrom fx.Secondary "b") |> attachedId |> ignore

        // Counts only grow while the sessions work: what the host reports for a session
        // lies between that session's own lane read just before and just after.
        let own () =
            host.Registry.Sessions
            |> List.map (fun s -> s.Worktree.Root.Value, (s.Daemon.Pipeline.Admission.Status()).Granted)
            |> Map.ofList

        let before = own ()
        let listed = JsonNode.Parse(host.ListSessions())

        let reported =
            listed["sessions"].AsArray()
            |> Seq.map (fun s ->
                let admission = s["admission"]

                test
                    <@
                        admission["queued"].GetValue<int>() >= 0
                        && admission["heldMs"].GetValue<int64>() >= 0L
                    @>

                // Each hosted session launches test hosts through its own lane of the host's
                // one process scheduler (AUTOMATION-682).
                let processAdmission = s["processAdmission"]
                test <@ processAdmission["running"].GetValue<int>() = 0 @>

                // And each says how many check results its plugins hold (ADR-054).
                let liveResults = s["liveResults"]
                test <@ liveResults["bound"].GetValue<int>() = LiveResults.DefaultBound @>

                s["root"].GetValue<string>(), admission["granted"].GetValue<int64>())
            |> Map.ofSeq

        let after = own ()

        test <@ reported.Count = 2 @>

        test
            <@
                reported
                |> Map.forall (fun root granted -> before[root] <= granted && granted <= after[root])
            @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``status --repository carries each session's own publication counts`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        attachVia host (requestFrom fx.Primary "a") |> attachedId |> ignore
        attachVia host (requestFrom fx.Secondary "b") |> attachedId |> ignore

        // The sessions' daemons keep publishing while this reads, and counts only grow:
        // what the host reports for a session lies between that session's own counts
        // read just before and just after.
        let own () =
            host.Registry.Sessions
            |> List.map (fun s ->
                let p = s.Daemon.Publications()
                s.Worktree.Root.Value, (p.Accepted, p.Refused))
            |> Map.ofList

        let before = own ()
        let listed = JsonNode.Parse(host.ListSessions())

        let reported =
            listed["sessions"].AsArray()
            |> Seq.map (fun s ->
                let publications = s["publications"]

                s["root"].GetValue<string>(),
                (publications["accepted"].GetValue<int64>(), publications["refused"].GetValue<int64>()))
            |> Map.ofSeq

        let after = own ()

        let between (root: string) ((accepted, refused): int64 * int64) =
            let a0, r0 = before[root]
            let a1, r1 = after[root]
            a0 <= accepted && accepted <= a1 && r0 <= refused && refused <= r1

        test <@ reported.Count = 2 @>
        test <@ Set.ofSeq reported.Keys = Set.ofSeq after.Keys @>
        test <@ reported |> Map.forall between @>)

// AUTOMATION-681 slice 3 (ADR-045): each session owns its snapshot epoch. A's saves advance
// A's epoch and manifest only, B's stay where they were, and each save hashes exactly the
// files its cohort carried.
[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a session's saves advance only its own snapshot epoch`` () =
    let callbacks =
        System.Collections.Concurrent.ConcurrentDictionary<string, Events.FileChangeKind -> unit>()

    let recording: Daemon.WatcherFactory =
        fun root onChange _ _ _ ->
            callbacks[root] <- onChange

            { Mode = Watcher.WatcherMode.NativeEvents
              Disposables = [] }

    let factory: SessionFactory =
        fun spec ->
            Daemon.createWithWatcherFactory
                nullChecker
                spec.Worktree.Root.Value
                { watchingDaemonOptions with
                    Hosting =
                        FsHotWatch.DaemonHosting.hostedBy recording (fun _ -> nullChecker) (WorkScheduler.Scheduler 1) }
                recording

    withHost settingsFor factory (fun fx host ->
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))
        let b = attachedId (attachVia host (requestFrom fx.Secondary "b"))
        let sa = (host.Registry.TryGet a).Value
        let sb = (host.Registry.TryGet b).Value
        let rootA = fx.Primary.Root.Value
        let rootB = fx.Secondary.Root.Value

        Assert.True(
            SpinWait.SpinUntil((fun () -> callbacks.ContainsKey rootA && callbacks.ContainsKey rootB), HangWait),
            "each session must build its watcher"
        )

        // One save: write the files, then deliver them as one watcher cohort.
        let save (root: string) (contents: (string * string) list) =
            let files =
                [ for name, text in contents do
                      let file = Path.Combine(root, "src", name)
                      File.WriteAllText(file, text)
                      file ]

            callbacks[root](Events.SourceChanged files)
            files |> List.sumBy (fun f -> FileInfo(f).Length)

        let settledAt (session: WorktreeSession) (epoch: int64) =
            SpinWait.SpinUntil(
                (fun () ->
                    session.Daemon.Snapshot().Epoch = SnapshotEpoch.SnapshotEpoch epoch
                    && not session.Daemon.Host.WorkSnapshot.IsBusy),
                HangWait
            )

        let epochOf (session: WorktreeSession) =
            let (SnapshotEpoch.SnapshotEpoch epoch) = session.Daemon.Snapshot().Epoch
            epoch

        let firstBytes = save rootA [ "One.fs", "module One\n" ]
        Assert.True(settledAt sa 1L, $"A's first save must reach epoch 1; at %d{epochOf sa}")

        test
            <@
                sa.Daemon.SnapshotHashed() = { SnapshotEpoch.Files = 1
                                               SnapshotEpoch.Bytes = firstBytes }
            @>

        test <@ sb.Daemon.Snapshot() = SnapshotEpoch.Manifest.empty @>
        test <@ sb.Daemon.SnapshotHashed() = SnapshotEpoch.Hashed.none @>

        let secondBytes =
            save rootA [ "One.fs", "module One\nlet x = 1\n"; "Two.fs", "module Two\n" ]

        Assert.True(settledAt sa 2L, $"A's second save must reach epoch 2; at %d{epochOf sa}")

        test
            <@
                sa.Daemon.SnapshotHashed() = { SnapshotEpoch.Files = 3
                                               SnapshotEpoch.Bytes = firstBytes + secondBytes }
            @>

        test <@ Set.ofSeq (sa.Daemon.Snapshot().Entries.Keys) = set [ "src/One.fs"; "src/Two.fs" ] @>
        test <@ epochOf sb = 0L @>
        test <@ sb.Daemon.Snapshot().Entries.IsEmpty @>

        let bBytes = save rootB [ "Other.fs", "module Other\n" ]
        Assert.True(settledAt sb 1L, $"B's save must reach B's epoch 1; at %d{epochOf sb}")

        test
            <@
                sb.Daemon.SnapshotHashed() = { SnapshotEpoch.Files = 1
                                               SnapshotEpoch.Bytes = bBytes }
            @>

        test <@ Set.ofSeq (sb.Daemon.Snapshot().Entries.Keys) = set [ "src/Other.fs" ] @>
        test <@ epochOf sa = 2L @>
        test <@ sa.Daemon.SnapshotHashed().Files = 3 @>

        // ADR-046: `status --repository` names each session's own epoch and manifest.
        let listed = JsonNode.Parse(host.ListSessions())

        let reported =
            listed["sessions"].AsArray()
            |> Seq.map (fun s ->
                let snapshot = s["snapshot"]

                s["root"].GetValue<string>(),
                (snapshot["epoch"].GetValue<int64>(), snapshot["manifest"].GetValue<string>()))
            |> Map.ofSeq

        test <@ reported[rootA] = (2L, sa.Daemon.Snapshot().Id) @>
        test <@ reported[rootB] = (1L, sb.Daemon.Snapshot().Id) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a claimed root that does not resolve is refused, and starts nothing`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let request =
            { requestFrom fx.Primary "a" with
                ClaimedRoot = Path.Combine(fx.StateHome, "definitely-not-a-worktree") }

        test <@ refusalKind (attachVia host request) <> "attached" @>
        test <@ List.isEmpty host.Registry.Sessions @>)

/// Make `path` a file this process cannot open for writing, or skip: a superuser opens
/// it anyway.
let private unwritable (path: string) =
    File.WriteAllText(path, "")
    File.SetUnixFileMode(path, UnixFileMode.None)

    let opens =
        try
            (new FileStream(path, FileMode.Open, FileAccess.Write)).Dispose()
            true
        with :? UnauthorizedAccessException ->
            false

    if opens then
        Assert.Skip "this process opens any file for writing (running as root)"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a lock file that cannot be opened is an error, not another holder`` () =
    if OperatingSystem.IsWindows() then
        Assert.Skip "POSIX permissions"

    withRepository (fun fx ->
        // The worktree's own lock: `None` would claim a daemon holds it.
        let root = fx.Primary.Root.Value
        Directory.CreateDirectory(FsHwPaths.root root) |> ignore
        unwritable (worktreeLockPath root)

        Assert.Throws<UnauthorizedAccessException>(fun () -> tryLockWorktree root |> ignore)
        |> ignore

        // The host's own lock: `AlreadyRunning` would claim another host holds it.
        let settings = settingsFor fx
        Directory.CreateDirectory settings.Control.Directory |> ignore
        unwritable settings.Control.LockFile
        use cts = new CancellationTokenSource()

        Assert.Throws<UnauthorizedAccessException>(fun () ->
            RepositoryHost.run settings daemonFactory (TimeSpan.FromSeconds 1.0) cts
            |> ignore)
        |> ignore)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``attaching again with the same configuration rejoins the same session`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let first = attachedId (attachVia host (requestFrom fx.Primary "a"))

        match attachVia host (requestFrom fx.Primary "a") with
        | AttachedReply(again, AttachDisposition.Rejoined, _) -> test <@ again = first @>
        | other -> failwith $"%A{other}")

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a changed configuration reloads that session as a new incarnation, and the old one is void`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let oldA = attachedId (attachVia host (requestFrom fx.Primary "a"))
        let b = attachedId (attachVia host (requestFrom fx.Secondary "b"))
        let daemonB = (host.Registry.TryGet b).Value.Daemon

        match attachVia host (requestFrom fx.Primary "a-edited") with
        | AttachedReply(newA, AttachDisposition.RejoinedConfigChanged, _) ->
            test <@ newA <> oldA && newA.Worktree = oldA.Worktree @>

            test
                <@
                    match sessionCall host oldA with
                    | Error("stale-incarnation", _) -> true
                    | _ -> false
                @>

            test <@ sessionCall host newA |> Result.isOk @>
        | other -> failwith $"%A{other}"

        // The sibling is the same session and the same daemon.
        test <@ obj.ReferenceEquals((host.Registry.TryGet b).Value.Daemon, daemonB) @>)

// ---------------------------------------------------------------------------
// T5: a mismatched client is refused loudly and never disturbs a sibling
// ---------------------------------------------------------------------------

let private assertSiblingUntouched (host: RepositoryHost) (b: SessionId) (daemonB: Daemon) =
    test <@ (host.Registry.TryGet b).IsSome @>
    test <@ obj.ReferenceEquals((host.Registry.TryGet b).Value.Daemon, daemonB) @>
    test <@ not (host.Registry.TryGet b).Value.Ended.IsCompleted @>

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a client from a different binary is refused, and the attached session is untouched`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let b = attachedId (attachVia host (requestFrom fx.Secondary "b"))
        let daemonB = (host.Registry.TryGet b).Value.Daemon

        let foreign =
            { requestFrom fx.Primary "a" with
                Protocol =
                    { ProtocolIdentity.current () with
                        Binary =
                            { Version = "0.0.1"
                              ContentHash = "deadbeef" } } }

        let reply = attachVia host foreign
        test <@ refusalKind reply = "binary-mismatch" @>
        test <@ (refusalMessage reply).Contains "0.0.1" @>
        test <@ host.Registry.TryGetWorktree fx.Primary.Worktree |> Option.isNone @>
        assertSiblingUntouched host b daemonB)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a client speaking another protocol version is refused before anything else is read`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let b = attachedId (attachVia host (requestFrom fx.Secondary "b"))
        let daemonB = (host.Registry.TryGet b).Value.Daemon
        let json = JsonNode.Parse(encodeRequest (requestFrom fx.Primary "a")).AsObject()
        json["protocol"] <- JsonValue.Create 1

        match decodeResponse (host.Handlers.Attach(json.ToJsonString())) with
        | Ok(RefusedReply("protocol-version-mismatch", _, _)) -> ()
        | other -> failwith $"%A{other}"

        assertSiblingUntouched host b daemonB)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a worktree of another repository is refused`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        withTempDir "other-repo" (fun other ->
            Directory.CreateDirectory(Path.Combine(other, ".jj", "repo")) |> ignore
            let reply = attachVia host (requestFrom (resolved other) "x")
            test <@ refusalKind reply = "wrong-repository" @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unreadable attach request is answered with a refusal, not silence`` () =
    withHost settingsFor daemonFactory (fun _ host ->
        match decodeResponse (host.Handlers.Attach "{\"schema\":\"fshw.attach\",\"protocol\":2}") with
        | Ok(RefusedReply("malformed-request", _, _)) -> ()
        | other -> failwith $"%A{other}")

// ---------------------------------------------------------------------------
// Refusals that leave a worktree on its own daemon
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a client whose MSBuild environment differs is refused, and nothing is taken`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let request =
            { requestFrom fx.Primary "a" with
                Environment = hostEnv.Add("Configuration", "Release") }

        let reply = attachVia host request
        test <@ refusalKind reply = "environment-mismatch" @>
        test <@ (refusalMessage reply).Contains "Configuration" @>
        test <@ AttachRefusal.fallsBackToOwnDaemon (refusalKind reply) @>
        use relock = (tryLockWorktree fx.Primary.Root.Value).Value
        test <@ not (File.Exists(HostSessionRecord.path fx.Primary.Root.Value)) @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a worktree selecting another SDK is refused, and nothing is taken`` () =
    let settings fx =
        { settingsFor fx with
            ToolchainOf =
                fun w _ ->
                    if w.Root.Value = fx.Primary.Root.Value then
                        "9.0.300"
                    else
                        "10.0.100" }

    withHost settings daemonFactory (fun fx host ->
        let reply = attachVia host (requestFrom fx.Primary "a")
        test <@ refusalKind reply = "toolchain-mismatch" @>
        test <@ (refusalMessage reply).Contains "9.0.300" @>
        use relock = (tryLockWorktree fx.Primary.Root.Value).Value
        attachedId (attachVia host (requestFrom fx.Secondary "b")) |> ignore)

// ---------------------------------------------------------------------------
// T9: the host and a worktree's own daemon never serve one worktree at once
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a worktree whose own daemon holds its lock is refused, naming that daemon`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        // What `fshw start` holds for a per-worktree daemon's lifetime.
        use legacyLock = (tryLockWorktree fx.Primary.Root.Value).Value
        File.WriteAllText(Path.Combine(FsHwPaths.root fx.Primary.Root.Value, "daemon.pid"), "4242")
        let reply = attachVia host (requestFrom fx.Primary "a")
        test <@ refusalKind reply = "worktree-owned-by-daemon" @>
        test <@ (refusalMessage reply).Contains "4242" @>
        test <@ AttachRefusal.fallsBackToOwnDaemon (refusalKind reply) @>
        test <@ host.Registry.TryGetWorktree fx.Primary.Worktree |> Option.isNone @>)

/// The host serves the primary through a session `factory` builds: its own daemon cannot
/// lock the worktree, and the record names the host.
let private servedWorktreeIsNotLockable (factory: SessionFactory) =
    withHost settingsFor factory (fun fx host ->
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))
        test <@ tryLockWorktree fx.Primary.Root.Value |> Option.isNone @>

        test
            <@
                HostSessionRecord.tryReadLive processAlive fx.Primary.Root.Value = Some
                    { HostPid = Environment.ProcessId
                      Endpoint = (settingsFor fx).Control.Endpoint
                      Session = a }
            @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a worktree the host serves cannot be locked by its own daemon, and says who serves it`` () =
    servedWorktreeIsNotLockable daemonFactory

/// `daemonFactory`, held before it builds the daemon: a session build a loaded box stalls.
[<WallClock("simulated work: the hold stands in for a session build slowed by a loaded box; the attach that waits on it is synchronous, so only the test's cap can end it")>]
let private slowDaemonFactory (hold: TimeSpan) : SessionFactory =
    fun spec ->
        // FSHW-WAIT-001 ok: simulated work, a session build slowed by load; the attach returns after it.
        Thread.Sleep hold
        daemonFactory spec

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a worktree the host serves cannot be locked by its own daemon, even when its session took past 60 s to build``
    ()
    =
    servedWorktreeIsNotLockable (slowDaemonFactory (TimeSpan.FromSeconds 65.0))

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a detached session hands its worktree back: lock released, record gone`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))
        test <@ host.Registry.Detach a @>
        use relock = (tryLockWorktree fx.Primary.Root.Value).Value
        test <@ not (File.Exists(HostSessionRecord.path fx.Primary.Root.Value)) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a record naming a dead host is stale`` () =
    withRepository (fun fx ->
        let dead =
            use p = Diagnostics.Process.Start("true")
            p.WaitForExit()
            p.Id

        Directory.CreateDirectory(FsHwPaths.root fx.Primary.Root.Value) |> ignore

        File.WriteAllText(
            HostSessionRecord.path fx.Primary.Root.Value,
            HostSessionRecord.render
                { HostPid = dead
                  Endpoint = "fshw-repo-x"
                  Session =
                    { Repository = fx.Primary.Repository
                      Worktree = fx.Primary.Worktree
                      Incarnation = SessionIncarnation.mint () } }
        )

        test
            <@
                HostSessionRecord.tryReadLive processAlive fx.Primary.Root.Value
                |> Option.isNone
            @>

        test
            <@
                HostSessionRecord.tryReadLive (fun _ -> true) fx.Primary.Root.Value
                |> Option.isSome
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unreadable or absent record reads as no record`` () =
    withRepository (fun fx ->
        test
            <@
                HostSessionRecord.tryReadLive (fun _ -> true) fx.Primary.Root.Value
                |> Option.isNone
            @>

        Directory.CreateDirectory(FsHwPaths.root fx.Primary.Root.Value) |> ignore

        for junk in
            [ "not json"
              "[]"
              "{\"hostPid\":1}"
              "{\"hostPid\":1,\"endpoint\":\"e\",\"session\":\"x\"}" ] do
            File.WriteAllText(HostSessionRecord.path fx.Primary.Root.Value, junk)

            test
                <@
                    HostSessionRecord.tryReadLive (fun _ -> true) fx.Primary.Root.Value
                    |> Option.isNone
                @>)

[<Fact(Timeout = 15000)>]
let ``processAlive tells a live pid from a gone one`` () =
    test <@ processAlive Environment.ProcessId @>
    test <@ not (processAlive -1) @>

// ---------------------------------------------------------------------------
// Sessions that cannot start, or have not yet begun serving
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a session that cannot be built is refused, and its worktree is handed back`` () =
    withHost settingsFor (fun _ -> invalidOp "no projects discovered") (fun fx host ->
        let reply = attachVia host (requestFrom fx.Primary "a")
        test <@ refusalKind reply = "session-start-failed" @>
        test <@ (refusalMessage reply).Contains "no projects discovered" @>
        test <@ not (AttachRefusal.fallsBackToOwnDaemon (refusalKind reply)) @>
        use relock = (tryLockWorktree fx.Primary.Root.Value).Value
        test <@ not (File.Exists(HostSessionRecord.path fx.Primary.Root.Value)) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a call for a session the host never had is refused as unknown`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let never =
            { Repository = fx.Primary.Repository
              Worktree = fx.Primary.Worktree
              Incarnation = SessionIncarnation.mint () }

        test
            <@
                match sessionCall host never with
                | Error("unknown-session", _) -> true
                | _ -> false
            @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a call for a session that has not begun serving is refused once the bound passes`` () =
    withRepository (fun fx ->
        let neverServes: SessionRun =
            fun _ _ _ cts -> async { cts.Token.WaitHandle.WaitOne() |> ignore }

        use registry = new SessionRegistry(daemonFactory, neverServes)

        let host =
            RepositoryHost(settingsFor fx, registry, ignore, TimeSpan.FromMilliseconds 100.0)

        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))

        test
            <@
                match sessionCall host a with
                | Error("session-not-serving", _) -> true
                | _ -> false
            @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a configuration change the host sees ends that session, and only that one`` () =
    let reload = Collections.Concurrent.ConcurrentDictionary<string, unit -> unit>()

    let settings fx =
        { settingsFor fx with
            WatchConfig =
                fun w onChange ->
                    reload[w.Root.Value] <- onChange
                    noop }

    withHost settings daemonFactory (fun fx host ->
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))
        let b = attachedId (attachVia host (requestFrom fx.Secondary "b"))
        let sessionA = (host.Registry.TryGet a).Value
        reload[fx.Primary.Root.Value]()
        test <@ sessionA.Ended.Wait(HangWait) @>
        test <@ waitUntilTrue (fun () -> (host.Registry.TryGet a).IsNone) HangWaitMs @>
        test <@ (host.Registry.TryGet b).IsSome @>)

// ---------------------------------------------------------------------------
// Retiring
// ---------------------------------------------------------------------------

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``an attach in flight keeps the host from retiring`` () =
    // An attach builds its session before the registry holds it — on a real host that
    // includes a `dotnet --version` probe of up to 30s. A host that read "no session"
    // then would exit under a client it was about to answer `Attached`.
    use entered = new ManualResetEventSlim(false)
    use gate = new ManualResetEventSlim(false)

    let blocking fx =
        { settingsFor fx with
            ToolchainOf =
                fun _ _ ->
                    entered.Set()
                    gate.Wait() |> ignore
                    "10.0.100" }

    withHost blocking daemonFactory (fun fx host ->
        let attaching = Task.Run(fun () -> attachVia host (requestFrom fx.Primary "a"))

        test <@ entered.Wait(HangWait) @>
        let retiredMidAttach = host.TryRetire()
        gate.Set()
        let id = attachedId (attaching.Result)

        test <@ not retiredMidAttach @>
        test <@ (host.Registry.TryGet id).IsSome @>

        // Once nothing is attached it retires, and an attach after that starts nothing.
        host.Registry.Detach id |> ignore
        test <@ host.TryRetire() @>

        Assert.ThrowsAny<exn>(fun () -> attachVia host (requestFrom fx.Secondary "b") |> ignore)
        |> ignore

        test <@ List.isEmpty host.Registry.Sessions @>)

[<Fact>]
let ``the idle watch exits only once the grace has passed and the host agrees to retire`` () =
    let grace = TimeSpan.FromMinutes 5.0
    let since = DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc)
    let later = since + grace
    let asked = ref 0

    let retire (answer: bool) : unit -> bool =
        fun () ->
            asked.Value <- asked.Value + 1
            answer

    // A session attached: the idle time starts now, and nobody is asked to retire.
    test <@ RepositoryHost.idleTick grace later since true (retire true) = Some later @>
    // Inside the grace: nothing changes.
    test <@ RepositoryHost.idleTick grace (later - TimeSpan.FromSeconds 1.0) since false (retire true) = Some since @>
    test <@ asked.Value = 0 @>
    // Past it: exit when the host retires; an attach in flight starts the grace over.
    test <@ RepositoryHost.idleTick grace later since false (retire true) = None @>
    test <@ RepositoryHost.idleTick grace later since false (retire false) = Some later @>
    test <@ asked.Value = 2 @>

// ---------------------------------------------------------------------------
// The endpoint, end to end
// ---------------------------------------------------------------------------

/// How long a host's stop may take with `sessions` attached: it waits for each session to
/// end, up to the product's `DetachBound` apiece, and a `HangWait` covers the rest.
let private hostStopWait (sessions: int) =
    TimeSpan.FromTicks(DetachBound.Ticks * int64 sessions) + HangWait

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the hosted-session cap sits above two sessions' stop and two minutes of building them`` () =
    test
        <@
            TimeSpan.FromMilliseconds(float HostedSessionTestCapMs)
            >= hostStopWait 2 + TimeSpan.FromMinutes 2.0
        @>

let private runHost (settings: HostSettings) (idleGrace: TimeSpan) (cts: CancellationTokenSource) =
    let run =
        Task.Run(fun () -> RepositoryHost.run settings daemonFactory idleGrace cts)

    test <@ waitUntilTrue (fun () -> RepositoryIpc.isRunning settings.Control.Endpoint) HangWaitMs @>
    run

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``over the endpoint: attach, call a session, list the host, and stop it`` () =
    withRepository (fun fx ->
        let settings = settingsFor fx
        use cts = new CancellationTokenSource()
        let run = runHost settings (TimeSpan.FromMinutes 5.0) cts
        let endpoint = settings.Control.Endpoint

        let attachOver worktree config =
            match
                decodeResponse (
                    RepositoryIpc.attach endpoint (encodeRequest (requestFrom worktree config))
                    |> Async.RunSynchronously
                    |> Result.defaultWith (exchangeException >> raise)
                )
            with
            | Ok reply -> attachedId reply
            | Error e -> failwith $"%A{e}"

        let a = attachOver fx.Primary "a"
        let b = attachOver fx.Secondary "b"

        let status =
            RepositoryIpc.invoke endpoint (Preamble.Session(a, InvocationId.mint ())) "GetStatus" [||]
            |> Async.RunSynchronously
            |> Result.defaultWith (exchangeException >> raise)

        test <@ not (String.IsNullOrWhiteSpace status) @>

        let listed =
            RepositoryIpc.invoke endpoint (Preamble.Repository(InvocationId.mint ())) "ListSessions" [||]
            |> Async.RunSynchronously
            |> Result.defaultWith (exchangeException >> raise)

        test <@ listed.Contains(SessionId.render a) && listed.Contains(SessionId.render b) @>

        let stale =
            { a with
                Incarnation = SessionIncarnation.mint () }

        let refused =
            RepositoryIpc.invoke endpoint (Preamble.Session(stale, InvocationId.mint ())) "GetStatus" [||]
            |> Async.RunSynchronously

        test
            <@
                match refused with
                | Error(ExchangeError.Refused("stale-incarnation", _)) -> true
                | _ -> false
            @>

        RepositoryIpc.invoke endpoint (Preamble.Repository(InvocationId.mint ())) "StopHost" [||]
        |> Async.RunSynchronously
        |> Result.defaultWith (exchangeException >> raise)
        |> ignore

        test <@ run.Wait(hostStopWait 2) @>
        test <@ run.Result = HostRun.Stopped @>
        // Every worktree is handed back when the host stops.
        use relockA = (tryLockWorktree fx.Primary.Root.Value).Value
        use relockB = (tryLockWorktree fx.Secondary.Root.Value).Value
        test <@ not (File.Exists settings.Control.PidFile) @>)

[<Fact(Timeout = 120000)>]
let ``a second host for the same repository finds the first, and leaves it serving`` () =
    withRepository (fun fx ->
        let settings = settingsFor fx
        use cts = new CancellationTokenSource()
        let run = runHost settings (TimeSpan.FromMinutes 5.0) cts
        use cts2 = new CancellationTokenSource()

        test
            <@
                RepositoryHost.run settings daemonFactory (TimeSpan.FromMinutes 5.0) cts2 = HostRun.AlreadyRunning(
                    Some Environment.ProcessId
                )
            @>

        test <@ RepositoryIpc.isRunning settings.Control.Endpoint @>
        cts.Cancel()
        test <@ run.Wait(HangWait) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host refuses to start while its virtual root exists, and holds nothing`` () =
    withRepository (fun fx ->
        let settings = settingsFor fx
        Directory.CreateDirectory settings.Control.VirtualRoot |> ignore
        use cts = new CancellationTokenSource()

        test
            <@
                RepositoryHost.run settings daemonFactory (TimeSpan.FromMilliseconds 200.0) cts = HostRun.VirtualRootExists
                    settings.Control.VirtualRoot
            @>

        // It released its lock: with the root gone, a host starts (and idles out).
        Directory.Delete settings.Control.VirtualRoot
        use cts2 = new CancellationTokenSource()
        test <@ RepositoryHost.run settings daemonFactory (TimeSpan.FromMilliseconds 200.0) cts2 = HostRun.Stopped @>)

[<Fact(Timeout = 120000)>]
let ``a host with no session exits after its idle grace`` () =
    withRepository (fun fx ->
        use cts = new CancellationTokenSource()
        // Not `runHost`: its wait to see the endpoint up can straddle the whole 200ms
        // life of a host that nobody attaches to.
        let run =
            Task.Run(fun () -> RepositoryHost.run (settingsFor fx) daemonFactory (TimeSpan.FromMilliseconds 200.0) cts)

        test <@ run.Wait(HangWait) @>
        test <@ run.Result = HostRun.Stopped @>)

[<Fact(Timeout = 120000)>]
let ``a malformed preamble is refused, and the host keeps serving`` () =
    withRepository (fun fx ->
        let settings = settingsFor fx
        use cts = new CancellationTokenSource()
        let run = runHost settings (TimeSpan.FromMinutes 5.0) cts

        use pipe =
            new Pipes.NamedPipeClientStream(".", settings.Control.Endpoint, Pipes.PipeDirection.InOut)

        pipe.Connect HangWaitMs

        let written =
            (writeFrame pipe "{\"schema\":\"something-else\"}" CancellationToken.None).Result
        // AUTOMATION-1481: a reset in place of the refusal was seen once on Linux CI. Whether
        // the preamble itself reached the host tells the two ways a reset can happen apart.
        test <@ written = Ok() @>
        let reply = (readFrame pipe CancellationToken.None).Result

        test
            <@
                match reply |> Result.map decodeReply with
                | Ok(Ok(PreambleReply.Refused("malformed-preamble", _))) -> true
                | _ -> false
            @>

        // An oversized preamble is refused without reading it. The client has sent more
        // than the host reads, and must still receive the refusal: closing with those
        // bytes unread would reset the connection on Linux before it could.
        use big =
            new Pipes.NamedPipeClientStream(".", settings.Control.Endpoint, Pipes.PipeDirection.InOut)

        big.Connect HangWaitMs

        let header =
            BitConverter.GetBytes(Net.IPAddress.HostToNetworkOrder(MaxFrameBytes + 1))

        big.Write(header, 0, header.Length)
        big.Write(Array.create 1024 (byte 'x'), 0, 1024)
        big.Flush()

        test
            <@
                match (readFrame big CancellationToken.None).Result |> Result.map decodeReply with
                | Ok(Ok(PreambleReply.Refused("malformed-preamble", message))) -> message.Contains "exceeds"
                | _ -> false
            @>

        test <@ RepositoryIpc.isRunning settings.Control.Endpoint @>
        cts.Cancel()
        test <@ run.Wait(HangWait) @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a session releasing its worktree deletes only its own record`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))
        let record = HostSessionRecord.path fx.Primary.Root.Value

        let later =
            { HostPid = Environment.ProcessId
              Endpoint = "fshw-repo-later"
              Session =
                { a with
                    Incarnation = SessionIncarnation.mint () } }

        File.WriteAllText(record, HostSessionRecord.render later)
        test <@ host.Registry.Detach a @>
        test <@ HostSessionRecord.tryReadLive (fun _ -> true) fx.Primary.Root.Value = Some later @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a reload the host refuses leaves the worktree unattached, and says why`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))

        let reloadedElsewhere =
            { requestFrom fx.Primary "a-edited" with
                Environment = hostEnv.Add("Configuration", "Release") }

        let reply = attachVia host reloadedElsewhere
        test <@ refusalKind reply = "environment-mismatch" @>
        test <@ host.Registry.TryGet a |> Option.isNone @>
        use relock = (tryLockWorktree fx.Primary.Root.Value).Value
        ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon lock with an unreadable pid is still its own daemon's`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        use legacyLock = (tryLockWorktree fx.Primary.Root.Value).Value
        File.WriteAllText(Path.Combine(FsHwPaths.root fx.Primary.Root.Value, "daemon.pid"), "not a pid")
        let reply = attachVia host (requestFrom fx.Primary "a")
        test <@ refusalKind reply = "worktree-owned-by-daemon" @>
        test <@ not ((refusalMessage reply).Contains "pid") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a record nobody can read reads as no record`` () =
    if not (OperatingSystem.IsWindows()) then
        withRepository (fun fx ->
            Directory.CreateDirectory(FsHwPaths.root fx.Primary.Root.Value) |> ignore
            let record = HostSessionRecord.path fx.Primary.Root.Value
            File.WriteAllText(record, "{}")
            File.SetUnixFileMode(record, UnixFileMode.None)

            try
                test
                    <@
                        HostSessionRecord.tryReadLive (fun _ -> true) fx.Primary.Root.Value
                        |> Option.isNone
                    @>
            finally
                File.SetUnixFileMode(record, UnixFileMode.UserRead ||| UnixFileMode.UserWrite))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host lock held without a pid says only that a host is running`` () =
    withRepository (fun fx ->
        let settings = settingsFor fx
        Directory.CreateDirectory settings.Control.Directory |> ignore

        use _held =
            new FileStream(settings.Control.LockFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)

        use cts = new CancellationTokenSource()
        test <@ RepositoryHost.run settings daemonFactory DefaultIdleGrace cts = HostRun.AlreadyRunning None @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``what a session leaves in the host process is released when it ends, and only then`` () =
    let released = Collections.Concurrent.ConcurrentDictionary<string, int>()

    let settings fx =
        { settingsFor fx with
            SessionResources =
                fun w ->
                    [ { new IDisposable with
                          member _.Dispose() =
                              released.AddOrUpdate(w.Root.Value, 1, (fun _ n -> n + 1)) |> ignore } ] }

    withHost settings daemonFactory (fun fx host ->
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))
        attachedId (attachVia host (requestFrom fx.Secondary "b")) |> ignore
        test <@ released.IsEmpty @>
        test <@ host.Registry.Detach a @>

        let count =
            match released.TryGetValue fx.Primary.Root.Value with
            | true, n -> n
            | _ -> 0

        test <@ count = 1 @>
        test <@ not (released.ContainsKey fx.Secondary.Root.Value) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a session that fails to start releases what it was given`` () =
    let released = ref 0

    let settings fx =
        { settingsFor fx with
            SessionResources =
                fun _ ->
                    [ { new IDisposable with
                          member _.Dispose() = released.Value <- released.Value + 1 } ] }

    withHost settings (fun _ -> invalidOp "no projects") (fun fx host ->
        test <@ refusalKind (attachVia host (requestFrom fx.Primary "a")) = "session-start-failed" @>
        test <@ released.Value = 1 @>)

// ---------------------------------------------------------------------------
// A host outliving its purpose
// ---------------------------------------------------------------------------

/// `daemonFactory`, with sessions that look for their root every 100ms.
let private checkingFactory: SessionFactory =
    fun spec ->
        Daemon.createWithWatcherFactory
            nullChecker
            spec.Worktree.Root.Value
            { watchingDaemonOptions with
                Hosting =
                    FsHotWatch.DaemonHosting.hostedBy inertWatcher (fun _ -> nullChecker) (WorkScheduler.Scheduler 1)
                VanishedRootCheckEvery = TimeSpan.FromMilliseconds 100.0 }
            inertWatcher

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``an attach never answered ends the session it started, and a rejoin's session stays`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let answer = host.Handlers.Attach(encodeRequest (requestFrom fx.Primary "a"))
        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))

        // The rejoin's answer is lost: the session is an earlier attach's, and stays.
        let rejoined = host.Handlers.Attach(encodeRequest (requestFrom fx.Primary "a"))
        host.Handlers.Undelivered rejoined
        test <@ (host.Registry.TryGet a).IsSome @>

        // The answer that started it is lost: nobody knows the session, so it ends.
        host.Handlers.Undelivered answer
        test <@ List.isEmpty host.Registry.Sessions @>
        use relock = (tryLockWorktree fx.Primary.Root.Value).Value
        test <@ not (File.Exists(HostSessionRecord.path fx.Primary.Root.Value)) @>

        // A refusal started nothing, and undoing it does nothing.
        host.Handlers.Undelivered(host.Handlers.Attach "{\"schema\":\"fshw.attach\",\"protocol\":2}"))

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``an unanswered configuration change ends the incarnation it started, and an unreadable answer ends nothing`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let first = attachedId (attachVia host (requestFrom fx.Primary "a"))

        // The reload's answer is lost: its new incarnation was started by this attach
        // (the old one it replaced is already gone), so nobody knows it, and it ends.
        let reloaded = host.Handlers.Attach(encodeRequest (requestFrom fx.Primary "b"))

        let incarnation =
            match decodeResponse reloaded with
            | Ok(AttachedReply(id, AttachDisposition.RejoinedConfigChanged, _)) -> id
            | other -> failwith $"expected a configuration-change rejoin, got %A{other}"

        test <@ incarnation <> first @>
        test <@ (host.Registry.TryGet incarnation).IsSome @>

        // An answer that does not decode names no session, so nothing is ended.
        host.Handlers.Undelivered "not an attach response"
        test <@ (host.Registry.TryGet incarnation).IsSome @>

        host.Handlers.Undelivered reloaded
        test <@ List.isEmpty host.Registry.Sessions @>)

// The orphaned-host incident: a test's temporary repository was deleted under a host
// that still held a session for it. Nothing ended that session, so the idle exit never
// began counting, and the host watched a deleted directory for 11 hours.
[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a host whose only worktree is deleted ends that session, and then exits idle`` () =
    withRepository (fun fx ->
        let settings = settingsFor fx
        use cts = new CancellationTokenSource()
        // The idle watch reads this clock, so the grace passes when the test moves it, never
        // because a loaded box was slow to attach or to notice the deletion (AUTOMATION-1377).
        let clock = FakeClock.ManualClock()
        let idleGrace = TimeSpan.FromMinutes 5.0
        let registry = TaskCompletionSource<SessionRegistry>()

        let observe (r: SessionRegistry) =
            registry.TrySetResult r |> ignore

            { new IDisposable with
                member _.Dispose() = () }

        let running =
            Task.Run(fun () ->
                RepositoryHost.runObservedOn clock.WallNow observe settings checkingFactory idleGrace cts)

        try
            test <@ registry.Task.Wait(HangWait) @>
            test <@ waitUntilTrue (fun () -> RepositoryIpc.isRunning settings.Control.Endpoint) HangWaitMs @>

            let reply =
                RepositoryIpc.attach settings.Control.Endpoint (encodeRequest (requestFrom fx.Primary "a"))
                |> Async.RunSynchronously
                |> Result.defaultWith (exchangeException >> raise)
                |> decodeResponse

            let id =
                match reply with
                | Ok response -> attachedId response
                | Error error -> failwith $"the attach was refused: %A{error}"

            let session = (registry.Task.Result.TryGet id).Value

            test <@ deleteWhileWritten fx.Primary.Root.Value HangWaitMs @>

            // The deletion ends the session: the event, not a wait for time to pass.
            test <@ session.Ended.Wait(HangWait) @>
            test <@ waitUntilTrue (fun () -> List.isEmpty registry.Task.Result.Sessions) HangWaitMs @>
            test <@ not running.IsCompleted @>

            // Then the whole grace passes with no session, and the host exits idle.
            clock.Advance(idleGrace + TimeSpan.FromSeconds 1.0)
            test <@ running.Wait(HangWait) @>
            test <@ running.Result = HostRun.Stopped @>
        finally
            cts.Cancel()
            running.Wait(HangWait) |> ignore)

// The attach answers once the session is started, not once it runs: its run is queued,
// and on a loaded box the client can delete the worktree before the run begins. The
// root must already be the session's by then, or the deletion is never noticed and the
// host never goes idle (AUTOMATION-1486). The run is held here until the root is gone.
[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a worktree deleted before its session's run begins still ends that session`` () =
    withRepository (fun fx ->
        let mayRun = TaskCompletionSource()

        let heldRun: SessionRun =
            fun daemon serve startedAt cts ->
                async {
                    do! Async.AwaitTask mayRun.Task
                    return! defaultRun daemon serve startedAt cts
                }

        use registry = new SessionRegistry(checkingFactory, heldRun)

        let host =
            RepositoryHost(settingsFor fx, registry, ignore, TimeSpan.FromSeconds 10.0)

        let id = attachedId (attachVia host (requestFrom fx.Primary "a"))
        let session = (registry.TryGet id).Value

        test <@ deleteWhileWritten fx.Primary.Root.Value HangWaitMs @>
        mayRun.SetResult()

        test <@ session.Ended.Wait(HangWait) @>
        test <@ session.Ended.Result = SessionEnd.Stopped @>)

// ---------------------------------------------------------------------------
// Observing the host: footprint and lifecycle (AUTOMATION-939)
// ---------------------------------------------------------------------------

let private lifecycleOf (host: RepositoryHost) =
    JsonNode.Parse(host.ListSessions())["lifecycle"]

let private count (node: JsonNode) (name: string) = node[name].GetValue<int64>()

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``the host lists its footprint, when it started, and when each session attached`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        let before = DateTime.UtcNow
        attachedId (attachVia host (requestFrom fx.Primary "a")) |> ignore
        let listed = JsonNode.Parse(host.ListSessions())
        let footprint = listed["footprint"]
        test <@ footprint["workingSetBytes"].GetValue<int64>() > 0L @>
        test <@ footprint["managedBytes"].GetValue<int64>() > 0L @>
        test <@ footprint["gcCommittedBytes"].GetValue<int64>() > 0L @>

        let startedAt =
            DateTime.Parse(listed["startedAt"].GetValue<string>()).ToUniversalTime()

        let now = DateTime.UtcNow
        test <@ startedAt <= now @>
        let session = listed["sessions"].AsArray()[0]

        let attachedAt =
            DateTime.Parse(session["attachedAt"].GetValue<string>()).ToUniversalTime()

        let earliest = before.AddSeconds(-1.0)
        let latest = DateTime.UtcNow
        test <@ attachedAt >= earliest && attachedAt <= latest @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``the host counts each attach by its disposition and each refusal by its kind`` () =
    withHost settingsFor daemonFactory (fun fx host ->
        attachedId (attachVia host (requestFrom fx.Primary "a")) |> ignore
        attachedId (attachVia host (requestFrom fx.Primary "a")) |> ignore
        attachedId (attachVia host (requestFrom fx.Primary "a-edited")) |> ignore

        let foreign =
            { requestFrom fx.Secondary "b" with
                Protocol =
                    { ProtocolIdentity.current () with
                        Binary =
                            { Version = "0.0.1"
                              ContentHash = "deadbeef" } } }

        test <@ refusalKind (attachVia host foreign) = "binary-mismatch" @>
        let lifecycle = lifecycleOf host
        test <@ count lifecycle "attached" = 1L @>
        test <@ count lifecycle "rejoined" = 1L @>
        test <@ count lifecycle "reloaded" = 1L @>
        test <@ count lifecycle["refused"] "binary-mismatch" = 1L @>
        // The reload replaced the first incarnation: that one ended, stopped.
        test <@ waitUntilTrue (fun () -> count ((lifecycleOf host)["ended"]) "stopped" = 1L) HangWaitMs @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``the host counts a detached session as stopped, a faulted one as faulted, and a lost answer as undelivered`` () =
    withRepository (fun fx ->
        let faulting: SessionRun =
            fun daemon serve startedAt cts ->
                async {
                    if daemon.RepoRoot = fx.Secondary.Root.Value then
                        failwith "session B crashed"

                    return! defaultRun daemon serve startedAt cts
                }

        use registry = new SessionRegistry(daemonFactory, faulting)

        let host =
            RepositoryHost(settingsFor fx, registry, ignore, TimeSpan.FromSeconds 10.0)

        let a = attachedId (attachVia host (requestFrom fx.Primary "a"))
        attachedId (attachVia host (requestFrom fx.Secondary "b")) |> ignore
        test <@ waitUntilTrue (fun () -> count ((lifecycleOf host)["ended"]) "faulted" = 1L) HangWaitMs @>
        test <@ registry.Detach a @>
        test <@ waitUntilTrue (fun () -> count ((lifecycleOf host)["ended"]) "stopped" = 1L) HangWaitMs @>

        let answer = host.Handlers.Attach(encodeRequest (requestFrom fx.Primary "a"))
        host.Handlers.Undelivered answer
        test <@ count (lifecycleOf host) "undelivered" = 1L @>)

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``a running host records its start, each attach and its stop in the repository's event log`` () =
    withRepository (fun fx ->
        let settings = settingsFor fx
        let log = HostLifecycle.eventLogPath settings.Control
        use cts = new CancellationTokenSource()
        let run = runHost settings (TimeSpan.FromMinutes 5.0) cts

        let reply =
            RepositoryIpc.attach settings.Control.Endpoint (encodeRequest (requestFrom fx.Primary "a"))
            |> Async.RunSynchronously
            |> Result.defaultWith (exchangeException >> raise)
            |> decodeResponse

        test <@ reply |> Result.map attachedId |> Result.isOk @>

        RepositoryIpc.invoke settings.Control.Endpoint (Preamble.Repository(InvocationId.mint ())) "StopHost" [||]
        |> Async.RunSynchronously
        |> Result.defaultWith (exchangeException >> raise)
        |> ignore

        test <@ run.Wait(hostStopWait 1) @>

        let events =
            File.ReadAllLines log
            |> Array.filter (fun l -> l <> "")
            |> Array.map JsonNode.Parse
            |> List.ofArray

        let names = events |> List.map (fun e -> e["event"].GetValue<string>())
        test <@ List.head names = "hostStarted" @>
        test <@ List.contains "attached" names && List.contains "sessionEnded" names @>
        test <@ List.last names = "hostStopped" @>
        let last = List.last events
        test <@ last["reason"].GetValue<string>() = "requested" @>

        test
            <@
                events
                |> List.forall (fun e -> e["hostPid"].GetValue<int>() = Environment.ProcessId)
            @>)

[<Fact(Timeout = 120000)>]
let ``a host that exits idle says so in its event log`` () =
    withRepository (fun fx ->
        let settings = settingsFor fx
        use cts = new CancellationTokenSource()

        test <@ RepositoryHost.run settings daemonFactory (TimeSpan.FromMilliseconds 200.0) cts = HostRun.Stopped @>

        let last =
            File.ReadAllLines(HostLifecycle.eventLogPath settings.Control)
            |> Array.filter (fun l -> l <> "")
            |> Array.last
            |> JsonNode.Parse

        test <@ last["event"].GetValue<string>() = "hostStopped" @>
        test <@ last["reason"].GetValue<string>() = "idle" @>)

// ---------------------------------------------------------------------------
// A session waiting after a VCS operation (AUTOMATION-1705)
// ---------------------------------------------------------------------------

[<Fact(Timeout = HostedSessionTestCapMs)>]
let ``status --repository shows a session waiting for a client after a VCS operation, never a hung one`` () =
    let at (commit: char) =
        VcsPosition.Position.GitBranch("refs/heads/main", VcsPosition.GitRef.Points(String(commit, 40)))

    let position = ref (Ok(at 'a'))
    let deliver = ref None

    // The host's one watcher, driven by hand: it hands the session's change callback over.
    let watcher: Daemon.WatcherFactory =
        fun _ onChange _ _ _ ->
            deliver.Value <- Some onChange

            { Mode = Watcher.WatcherMode.NativeEvents
              Disposables = [] }

    let factory: SessionFactory =
        fun spec ->
            Daemon.createWithWatcherFactory
                nullChecker
                spec.Worktree.Root.Value
                { watchingDaemonOptions with
                    Hosting =
                        FsHotWatch.DaemonHosting.hostedBy watcher (fun _ -> nullChecker) (WorkScheduler.Scheduler 1)
                        |> FsHotWatch.DaemonHosting.withProcesses hostProcesses
                    AfterVcsOperation = VcsQuiet.AfterVcsOperation.WaitForClient
                    VcsProbe = fun _ -> VcsPosition.Probe.Tracked(fun () -> position.Value) }
                watcher

    withHost settingsFor factory (fun fx host ->
        attachVia host (requestFrom fx.Primary "a") |> attachedId |> ignore

        let state () =
            let listed = JsonNode.Parse(host.ListSessions())
            let session = listed["sessions"].AsArray() |> Seq.exactlyOne
            let vcs = session["vcs"]
            vcs["state"].GetValue<string>()

        test <@ state () = "checking" @>

        // A rebase: the position moves and a source file is rewritten.
        position.Value <- Ok(at 'b')
        let source = Path.Combine(fx.Primary.Root.Value, "src", "Rebased.fs")
        File.WriteAllText(source, "module Rebased\n")
        (Option.get deliver.Value) (Events.SourceChanged [ source ])

        waitUntilOr "the session to wait for a client" (fun () -> state () = "waiting") HangWaitMs

        let lines = FsHotWatch.Cli.Program.renderRepositoryStatus (host.ListSessions())

        test
            <@
                lines
                |> List.exists (fun line ->
                    line.Contains "waiting for a client"
                    && line.Contains "Not hung"
                    && line.Contains(VcsPosition.Position.describe (at 'b')))
            @>)

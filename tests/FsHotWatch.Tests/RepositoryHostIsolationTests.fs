/// Two real sessions — real compiler, real MSBuild evaluation — in one repository host.
/// Whatever happens to session A (an edit, a configuration reload, a cancelled or
/// abandoned request, a crash), session B's status, diagnostics, scan generation, and
/// everything it keeps under its `.fshw`, are exactly what they were.
module FsHotWatch.Tests.RepositoryHostIsolationTests

open System
open System.IO
open System.IO.Pipes
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open StreamJsonRpc
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.AttachHandshake
open FsHotWatch.RepositoryHost
open FsHotWatch.RepositoryIdentity
open FsHotWatch.RepositoryIpc
open FsHotWatch.SessionRegistry
open FsHotWatch.SessionScope
open FsHotWatch.Tests.TestHelpers

/// Each session's watcher callback, by its root: a test delivers a change to one session
/// as its watcher would (T6). Roots are per test, so concurrent tests never share one.
let private deliverTo =
    System.Collections.Concurrent.ConcurrentDictionary<string, Events.FileChangeKind -> unit>()

let private inertWatcher: Daemon.Daemon.WatcherFactory =
    fun root onChange _ _ _ ->
        deliverTo[root] <- onChange

        { Mode = Watcher.WatcherMode.NativeEvents
          Disposables = [] }

let private resolved (root: string) =
    match resolveWorktree root with
    | Ok r -> r
    | Error e -> failwith (IdentityError.describe e)

let private project =
    """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include="Lib.fs" /></ItemGroup></Project>"""

let private writeWorktree (root: string) =
    let lib = Path.Combine(root, "src", "Lib")
    Directory.CreateDirectory lib |> ignore
    File.WriteAllText(Path.Combine(lib, "Lib.fsproj"), project)
    File.WriteAllText(Path.Combine(lib, "Lib.fs"), "module Lib\nlet answer = 42\n")

    let fsproj = Path.Combine(lib, "Lib.fsproj")

    match
        ProcessHelper.runProcess
            "dotnet"
            $"restore \"%s{fsproj}\""
            root
            []
            (ProcessHelper.ProcessBounds.silent (TimeSpan.FromMinutes 3.0))
    with
    | ProcessHelper.Succeeded _ -> ()
    | other -> failwith $"restore failed: %A{other}"

/// Two sessions, A (the primary) and B (a nested secondary), attached to a host that
/// serves them on a real endpoint.
[<NoComparison; NoEquality>]
type private World =
    { Host: RepositoryHost
      Partitions: CheckerPartitions.Partitions<FSharp.Compiler.CodeAnalysis.FSharpChecker>
      Endpoint: string
      A: ResolvedWorktree
      B: ResolvedWorktree
      SessionA: SessionId
      SessionB: SessionId }

let private call (endpoint: string) (session: SessionId) (methodName: string) (args: obj array) =
    invoke endpoint (Preamble.Session(session, InvocationId.mint ())) methodName args
    |> Async.RunSynchronously
    |> Result.defaultWith (exchangeException >> raise)

let private attachWith (world: World) (worktree: ResolvedWorktree) (config: string) =
    let request =
        { requestFor (ProtocolIdentity.current ()) worktree IncarnationExpectation.Fresh (ConfigDigest.ofText config) with
            Environment = SessionEnvironment.variables (SessionEnvironment.ofProcess worktree.Root.Value) }

    match decodeResponse (world.Host.Handlers.Attach(encodeRequest request)) with
    | Ok(AttachedReply(id, _, _)) -> id
    | other -> failwith $"%A{other}"

/// Scan once and wait for that scan to publish.
let private scanAndWait (world: World) (session: SessionId) =
    let live = (world.Host.Registry.TryGet session).Value
    let before = live.Daemon.GetScanGeneration()
    call world.Endpoint session "Scan" [||] |> ignore
    call world.Endpoint session "WaitForScan" [| box before |] |> ignore

let private withWorld (run: SessionRun) (body: World -> unit) =
    withTempDir "isolation" (fun dir ->
        let canonical =
            match canonicalize dir with
            | Ok c -> c.Value
            | Error e -> failwith (IdentityError.describe e)

        let rootA = Path.Combine(canonical, "r")
        Directory.CreateDirectory(Path.Combine(rootA, ".jj", "repo")) |> ignore
        let rootB = Path.Combine(rootA, ".workspaces", "b")
        Directory.CreateDirectory(Path.Combine(rootB, ".jj")) |> ignore
        File.WriteAllText(Path.Combine(rootB, ".jj", "repo"), "../../../.jj/repo")
        writeWorktree rootA
        writeWorktree rootB
        let a = resolved rootA
        let b = resolved rootB

        let settings: HostSettings =
            { Identity =
                { Protocol = ProtocolIdentity.current ()
                  Repository = a.Repository }
              Control = repositoryControlPaths (Path.Combine(canonical, "state")) a.Repository
              Environment = SessionEnvironment.ofProcess rootA
              Toolchain = "sdk"
              ToolchainOf = fun _ _ -> "sdk"
              SinkFor =
                fun w -> Logging.fileSink (Path.Combine(w.Root.Value, "logs", "daemon.log")) Logging.LogLevel.Info
              WatchConfig =
                fun _ _ ->
                    { new IDisposable with
                        member _.Dispose() = () }
              SessionResources = fun _ -> []
              Describe = fun () -> JsonObject() }

        // One partition for both sessions, as the host builds it: every test here is
        // then also a test that a shared checker keeps the sessions apart.
        let partitions =
            CheckerPartitions.Partitions Daemon.Daemon.createCheckerWithCacheSizes

        let checks = WorkScheduler.Scheduler Environment.ProcessorCount

        let factory (spec: SessionSpec) =
            Daemon.Daemon.create
                spec.Worktree.Root.Value
                { watchingDaemonOptions with
                    Hosting = FsHotWatch.DaemonHosting.hostedBy inertWatcher partitions.For checks }

        use registry = new SessionRegistry(factory, run)
        let host = RepositoryHost(settings, registry, ignore, TimeSpan.FromSeconds 60.0)
        use cts = new CancellationTokenSource()

        let serving =
            Async.StartImmediateAsTask(serve settings.Control.Endpoint host.Handlers ignore cts)

        try
            test <@ isRunning settings.Control.Endpoint @>

            let world =
                { Host = host
                  Partitions = partitions
                  Endpoint = settings.Control.Endpoint
                  A = a
                  B = b
                  SessionA = Unchecked.defaultof<SessionId>
                  SessionB = Unchecked.defaultof<SessionId> }

            let sessionA = attachWith world a "a"
            let sessionB = attachWith world b "b"

            let world =
                { world with
                    SessionA = sessionA
                    SessionB = sessionB }

            // Both sessions have finished their first scan before anything happens.
            call world.Endpoint sessionA "WaitForScan" [| box 0L |] |> ignore
            call world.Endpoint sessionB "WaitForScan" [| box 0L |] |> ignore
            body world
        finally
            cts.Cancel()
            serving.Wait(TimeSpan.FromSeconds 30.0) |> ignore)

/// What an observer of B can see: its diagnostics (without their clocks), its scan
/// generation, the bytes of everything under its `.fshw` but its heartbeat, and the heartbeat.
type private ObservedB =
    {
        Diagnostics: (string * string) list
        ScanGeneration: int64
        /// Each file's content hash, by its path under `.fshw`.
        Files: Map<string, string>
        /// The Unix second B's last beat is stamped with; `None` before its first.
        Beat: int64 option
        /// When the observation was complete.
        At: DateTimeOffset
    }

let private observeB (world: World) : ObservedB =
    let diagnostics =
        JsonNode.Parse(call world.Endpoint world.SessionB "GetDiagnostics" [| box "" |])

    let projection =
        [ "count"; "files"; "unchecked"; "projectModel" ]
        |> List.map (fun key ->
            key,
            (match diagnostics[key] with
             | null -> "null"
             | node -> node.ToJsonString()))

    let session = (world.Host.Registry.TryGet world.SessionB).Value
    let state = FsHwPaths.root world.B.Root.Value

    let heartbeat = Heartbeat.path world.B.Root.Value

    // B's own timer writes the heartbeat, and the temp file it is renamed from. A beat that
    // was due during B's first scan can land after an observation (FSHW-197), so it is judged
    // by its stamp in `assertBUntouched`, not by its bytes.
    let files =
        allFilesUnder "*" state
        |> List.filter (fun f -> not (f.EndsWith "daemon.lock") && not (f.StartsWith heartbeat))
        |> List.map (fun f ->
            let hash =
                try
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes f))
                with :? IOException ->
                    "unreadable"

            Path.GetRelativePath(state, f), hash)
        |> Map.ofList

    { Diagnostics = projection
      ScanGeneration = session.Daemon.GetScanGeneration()
      Files = files
      Beat =
        if File.Exists heartbeat then
            Some(Int64.Parse(File.ReadAllText heartbeat))
        else
            None
      At = DateTimeOffset.UtcNow }

/// The files that were added, removed or rewritten between two observations, by name: a
/// failure then says what moved, not only that something did.
let private movedFiles (before: ObservedB) (after: ObservedB) : string list =
    Set.union (before.Files |> Map.keys |> Set.ofSeq) (after.Files |> Map.keys |> Set.ofSeq)
    |> Set.filter (fun file -> Map.tryFind file before.Files <> Map.tryFind file after.Files)
    |> Set.toList

let private assertBUntouched (world: World) (before: ObservedB) =
    let after = observeB world
    let moved = movedFiles before after
    test <@ List.isEmpty moved @>
    // B beats only while it works, so a beat stamped later says that something set it to work.
    let beatsSince =
        after.Beat |> Option.filter (fun beat -> beat > before.At.ToUnixTimeSeconds())

    test <@ beatsSince = None @>
    test <@ after.Diagnostics = before.Diagnostics @>
    test <@ after.ScanGeneration = before.ScanGeneration @>
    test <@ (world.Host.Registry.TryGet world.SessionB).IsSome @>

/// A verdict B's CLI wrote earlier: nothing A does may rewrite it.
let private plantVerdict (world: World) =
    File.WriteAllText(Path.Combine(FsHwPaths.root world.B.Root.Value, "verdict.json"), "{\"sentinel\":true}")

// ---------------------------------------------------------------------------

[<Fact(Timeout = 300000)>]
let ``T0: both sessions check through one checker`` () =
    // The premise of every test below: a shared checker, not one each.
    withWorld defaultRun (fun world ->
        let a = (world.Host.Registry.TryGet world.SessionA).Value.Daemon
        let b = (world.Host.Registry.TryGet world.SessionB).Value.Daemon
        test <@ world.Partitions.Count = 1 @>
        test <@ obj.ReferenceEquals(a.Checker, b.Checker) @>)

[<Fact(Timeout = 300000)>]
let ``T1: an edit in A is checked in A, and B sees nothing of it`` () =
    withWorld defaultRun (fun world ->
        plantVerdict world
        let daemonB = (world.Host.Registry.TryGet world.SessionB).Value.Daemon
        let before = observeB world

        File.WriteAllText(
            Path.Combine(world.A.Root.Value, "src", "Lib", "Lib.fs"),
            "module Lib\nlet answer: int = \"no\"\n"
        )

        scanAndWait world world.SessionA

        let diagnosticsA =
            JsonNode.Parse(call world.Endpoint world.SessionA "GetDiagnostics" [| box "" |])

        test <@ diagnosticsA["count"].GetValue<int>() > 0 @>
        assertBUntouched world before
        test <@ obj.ReferenceEquals((world.Host.Registry.TryGet world.SessionB).Value.Daemon, daemonB) @>)

[<Fact(Timeout = 300000)>]
let ``T2: reloading A's configuration replaces A alone`` () =
    withWorld defaultRun (fun world ->
        plantVerdict world
        let daemonB = (world.Host.Registry.TryGet world.SessionB).Value.Daemon
        let before = observeB world

        let reloaded = attachWith world world.A "a, edited"
        test <@ reloaded <> world.SessionA && reloaded.Worktree = world.SessionA.Worktree @>

        let refused =
            Assert.ThrowsAny<exn>(fun () -> call world.Endpoint world.SessionA "GetStatus" [||] |> ignore)

        test
            <@
                match refused with
                | RepositoryRefusedException("stale-incarnation", _) -> true
                | _ -> false
            @>

        call world.Endpoint reloaded "WaitForScan" [| box 0L |] |> ignore
        assertBUntouched world before
        test <@ obj.ReferenceEquals((world.Host.Registry.TryGet world.SessionB).Value.Daemon, daemonB) @>)

/// Start `methodName` on `session` and abandon it: the client goes away mid-call.
let private abandon (world: World) (session: SessionId) (methodName: string) (args: obj array) =
    use pipe =
        new NamedPipeClientStream(".", world.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous)

    pipe.Connect 5000

    (writeFrame pipe (encodePreamble (Preamble.Session(session, InvocationId.mint ()))) CancellationToken.None).Wait()

    let reply =
        (readFrame pipe CancellationToken.None).Result
        |> Result.mapError string
        |> Result.bind decodeReply

    test <@ reply = Ok PreambleReply.Accepted @>
    let rpc = new JsonRpc(new HeaderDelimitedMessageHandler(pipe :> Stream))
    rpc.StartListening()
    let pending = rpc.InvokeAsync<string>(methodName, args)
    // The session reads requests off this connection in order, so once a later request is
    // answered it has the abandoned one: the client goes away mid-call, not before it.
    test <@ rpc.InvokeAsync<string>("GetStatus", [||]).Wait(HangWait) @>
    rpc.Dispose()
    pending

[<Fact(Timeout = 300000)>]
let ``T3: requests abandoned and a stop in A leave B serving, mid-request included`` () =
    withWorld defaultRun (fun world ->
        plantVerdict world
        let before = observeB world

        // A client of A waits for a scan that will never come, then vanishes.
        let abandoned = abandon world world.SessionA "WaitForScan" [| box Int64.MaxValue |]
        test <@ Task.WaitAny([| abandoned :> Task |], 30000) = 0 @>

        // A request of B is in flight while A is stopped under it.
        let generationB =
            (world.Host.Registry.TryGet world.SessionB).Value.Daemon.GetScanGeneration()

        let inFlightB =
            Task.Run(fun () ->
                call world.Endpoint world.SessionB "Scan" [||] |> ignore
                call world.Endpoint world.SessionB "WaitForScan" [| box generationB |])

        call world.Endpoint world.SessionA "Scan" [||] |> ignore
        test <@ world.Host.Registry.Detach world.SessionA @>

        test <@ inFlightB.Wait(TimeSpan.FromSeconds 120.0) @>
        test <@ not (String.IsNullOrWhiteSpace inFlightB.Result) @>

        // B rescanned on its own request, so compare what a rescan of unchanged
        // files must leave alone: its diagnostics and its verdict.
        let after = observeB world
        test <@ after.Diagnostics = before.Diagnostics @>
        test <@ after.Files["verdict.json"] = before.Files["verdict.json"] @>
        test <@ not (String.IsNullOrWhiteSpace(call world.Endpoint world.SessionB "GetStatus" [||])) @>)

[<Fact(Timeout = 300000)>]
let ``T4: A crashing ends A alone; B is untouched and A can attach afresh`` () =
    // Carries the root of the session to crash. A session started after the crash runs
    // in the ordinary way.
    let crash = TaskCompletionSource<string>()

    let crashingA: SessionRun =
        fun daemon serve startedAt cts ->
            async {
                if crash.Task.IsCompleted then
                    return! defaultRun daemon serve startedAt cts
                else
                    let running = Async.StartAsTask(defaultRun daemon serve startedAt cts)
                    let! winner = Task.WhenAny(running, crash.Task) |> Async.AwaitTask

                    if obj.ReferenceEquals(winner, crash.Task) && crash.Task.Result = daemon.RepoRoot then
                        cts.Cancel()
                        do! running |> Async.AwaitTask
                        failwith "session A crashed"
                    else
                        do! running |> Async.AwaitTask
            }

    withWorld crashingA (fun world ->
        plantVerdict world
        let before = observeB world
        let sessionA = (world.Host.Registry.TryGet world.SessionA).Value
        crash.SetResult world.A.Root.Value
        test <@ sessionA.Ended.Wait(TimeSpan.FromSeconds 120.0) @>
        test <@ sessionA.Ended.Result = SessionEnd.Faulted "session A crashed" @>
        assertBUntouched world before

        // What A held is released, and A attaches again as a new incarnation.
        use relock = (tryLockWorktree world.A.Root.Value).Value
        relock.Dispose()
        let again = attachWith world world.A "a"
        test <@ again <> world.SessionA @>
        call world.Endpoint again "WaitForScan" [| box 0L |] |> ignore
        assertBUntouched world before)

/// What `session`'s diagnostics say, as JSON text.
let private diagnosticsOf (world: World) (session: SessionId) =
    call world.Endpoint session "GetDiagnostics" [| box "" |]

[<Fact(Timeout = 300000)>]
let ``T5: one relative file, two contents, checked at once through one checker, each session its own answer`` () =
    // ADR-057 (a): 683's "two divergent worktrees check the same relative file concurrently".
    withWorld defaultRun (fun world ->
        let libOf (worktree: ResolvedWorktree) =
            Path.Combine(worktree.Root.Value, "src", "Lib", "Lib.fs")

        File.WriteAllText(libOf world.A, "module Lib\nlet answer: int = \"no\"\n")
        File.WriteAllText(libOf world.B, "module Lib\nlet answer = notDefinedAnywhere + 1\n")

        let scanA = Task.Run(fun () -> scanAndWait world world.SessionA)
        let scanB = Task.Run(fun () -> scanAndWait world world.SessionB)
        test <@ Task.WaitAll([| scanA; scanB |], TimeSpan.FromMinutes 4.0) @>

        let a = diagnosticsOf world world.SessionA
        let b = diagnosticsOf world world.SessionB

        let countOf (json: string) =
            let node = JsonNode.Parse json
            node["count"].GetValue<int>()

        let countA = countOf a
        let countB = countOf b
        test <@ countA > 0 && countB > 0 @>
        test <@ a.Contains "string" && not (a.Contains "notDefinedAnywhere") @>
        test <@ b.Contains "notDefinedAnywhere" && not (b.Contains "string") @>)

[<Fact(Timeout = 300000)>]
let ``T6: a rediscovery in A moves A's project to a new generation and leaves B's where it was`` () =
    // ADR-057 (b): 683's "a change in A invalidates only A's project configurations; B
    // retains a demonstrable warm state".
    withWorld defaultRun (fun world ->
        let daemonA = (world.Host.Registry.TryGet world.SessionA).Value.Daemon

        let projectOf (worktree: ResolvedWorktree) =
            Path.Combine(worktree.Root.Value, "src", "Lib", "Lib.fsproj")

        let generation (worktree: ResolvedWorktree) =
            ProjectSnapshots.generationOf daemonA.Checker (projectOf worktree)

        let aBefore = generation world.A
        let bBefore = generation world.B
        let before = observeB world

        File.WriteAllText(
            projectOf world.A,
            project.Replace("<TargetFramework>", "<NoWarn>FS0025</NoWarn><TargetFramework>")
        )

        // As A's watcher would. The positive control: A's rediscovery reaches the checker.
        deliverTo[world.A.Root.Value](Events.ProjectChanged [ projectOf world.A ])
        waitUntil (fun () -> generation world.A <> aBefore) 120000
        scanAndWait world world.SessionA
        test <@ generation world.B = bBefore @>
        assertBUntouched world before)

[<Fact(Timeout = 300000)>]
let ``a beat B stamped before the observation may land after it, one stamped later may not (FSHW-197)`` () =
    withWorld defaultRun (fun world ->
        let before = observeB world

        let beatAt (at: DateTimeOffset) =
            Heartbeat.writeTo world.B.Root.Value (Heartbeat.render at.UtcDateTime)

        // B's own first scan was still running when its timer read the clock; the write came late.
        beatAt (before.At.AddSeconds -1.0)
        assertBUntouched world before

        // A beat stamped after the observation says something set B to work.
        beatAt (before.At.AddSeconds 2.0)
        raises<exn> <@ assertBUntouched world before @>

        // Every other file is still compared by its bytes.
        beatAt (before.At.AddSeconds -1.0)
        File.WriteAllText(Path.Combine(FsHwPaths.root world.B.Root.Value, "verdict.json"), "from A")
        raises<exn> <@ assertBUntouched world before @>)

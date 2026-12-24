/// The seams a repository host uses to run today's `Daemon` as one of several
/// sessions in its process: it serves through whatever the host hands it, watches
/// through the host's shared stream, and leaves process-wide state alone.
module FsHotWatch.Tests.DaemonHostingTests

// TransparentCompiler.CacheSizes is marked experimental; it is the checker's configuration.
#nowarn "57"

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Daemon
open FsHotWatch.Ipc
open FsHotWatch.Tests.TestHelpers

let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

let private inertWatcher: Watcher.FileWatcher =
    { Mode = Watcher.WatcherMode.NativeEvents
      Disposables = [] }

let private throwingFactory: Daemon.WatcherFactory =
    fun _ _ _ _ _ -> failwith "a hosted session must watch through the host's stream"

let private hostWatcher: Daemon.WatcherFactory = fun _ _ _ _ _ -> inertWatcher

/// Where a test is not about the checker: a daemon given its checker directly never asks.
let private unaskedCheckers: DaemonHosting.CheckerFactory =
    fun _ -> failwith "this daemon was given its checker"

let private sizes =
    FSharp.Compiler.CodeAnalysis.TransparentCompiler.CacheSizes.Create 100

/// A checker factory that counts its calls. The checker is a stand-in no test checks with.
let private countingCheckers () =
    let calls = ref 0

    let factory: DaemonHosting.CheckerFactory =
        fun _ ->
            Interlocked.Increment &calls.contents |> ignore
            nullChecker

    factory, calls

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a hosted session watches through the host's factory, never its own`` () =
    withTempDir "hosted-watcher" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let calls = ref 0

        let shared: Daemon.WatcherFactory =
            fun root _ _ _ _ ->
                Interlocked.Increment(&calls.contents) |> ignore
                test <@ root = tmpDir @>
                inertWatcher

        use _daemon =
            Daemon.createWithWatcherFactory
                nullChecker
                tmpDir
                { watchingDaemonOptions with
                    Hosting = DaemonHosting.hostedBy shared unaskedCheckers (WorkScheduler.Scheduler 1) }
                throwingFactory

        test <@ calls.Value = 1 @>)

[<Fact(Timeout = 5000)>]
let ``a standalone daemon keeps every process-wide behaviour`` () =
    let seams = DaemonHosting.seams (DaemonHosting.standalone ())
    test <@ seams.ResourceScope = DaemonHosting.ResourceScope.Process @>
    test <@ seams.MayForceGc @>
    // A standalone daemon builds its own watcher: the factory it was given runs.
    let own =
        Assert.Throws<exn>(fun () -> seams.Watcher throwingFactory "/r" ignore None [] 0.25 |> ignore)

    test <@ own.Message.Contains "host's stream" @>

[<Fact(Timeout = 5000)>]
let ``a hosted session subtracts exactly the process-wide behaviours, and watches through the host`` () =
    let calls = ref 0

    let shared: Daemon.WatcherFactory =
        fun _ _ _ _ _ ->
            calls.Value <- calls.Value + 1
            inertWatcher

    let seams =
        DaemonHosting.seams (DaemonHosting.hostedBy shared unaskedCheckers (WorkScheduler.Scheduler 1))

    test <@ seams.ResourceScope = DaemonHosting.ResourceScope.Host @>
    test <@ not seams.MayForceGc @>
    // The session's own factory is never asked; the host's is.
    seams.Watcher throwingFactory "/r" ignore None [] 0.25 |> ignore
    test <@ calls.Value = 1 @>

[<Fact(Timeout = 5000)>]
let ``a standalone daemon builds its own checker`` () =
    let own, ownCalls = countingCheckers ()
    let seams = DaemonHosting.seams (DaemonHosting.standalone ())
    seams.Checker own sizes |> ignore
    test <@ ownCalls.Value = 1 @>

[<Fact(Timeout = 5000)>]
let ``a hosted session checks through the host's partition`` () =
    let own, ownCalls = countingCheckers ()
    let shared, sharedCalls = countingCheckers ()

    let seams =
        DaemonHosting.seams (DaemonHosting.hostedBy hostWatcher shared (WorkScheduler.Scheduler 1))

    seams.Checker own sizes |> ignore
    test <@ ownCalls.Value = 0 && sharedCalls.Value = 1 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a hosted daemon is built on its partition's checker, a standalone one on its own`` () =
    withTempDir "hosted-checker" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let own, ownCalls = countingCheckers ()
        let shared, sharedCalls = countingCheckers ()

        using
            (Daemon.createUsing
                own
                tmpDir
                { oneShotDaemonOptions with
                    Hosting = DaemonHosting.hostedBy hostWatcher shared (WorkScheduler.Scheduler 1) })
            ignore

        test <@ ownCalls.Value = 0 && sharedCalls.Value = 1 @>

        using (Daemon.createUsing own tmpDir oneShotDaemonOptions) ignore
        test <@ ownCalls.Value = 1 && sharedCalls.Value = 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host's sessions check through its one scheduler, a standalone daemon through its own`` () =
    withTempDir "hosted-checks" (fun tmpDir ->
        let rootOf name =
            let root = Path.Combine(tmpDir, name)
            Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
            root

        let shared, _ = countingCheckers ()
        let checks = WorkScheduler.Scheduler 3

        let hosted name =
            Daemon.createUsing
                (fun _ -> nullChecker)
                (rootOf name)
                { oneShotDaemonOptions with
                    Hosting = DaemonHosting.hostedBy hostWatcher shared checks }

        use a = hosted "a"
        use b = hosted "b"

        use own =
            Daemon.createUsing (fun _ -> nullChecker) (rootOf "own") oneShotDaemonOptions

        test <@ obj.ReferenceEquals(a.Pipeline.Admission.Scheduler, checks) @>
        test <@ obj.ReferenceEquals(b.Pipeline.Admission.Scheduler, checks) @>
        test <@ not (obj.ReferenceEquals(a.Pipeline.Admission, b.Pipeline.Admission)) @>
        test <@ not (obj.ReferenceEquals(own.Pipeline.Admission.Scheduler, checks)) @>
        test <@ own.Pipeline.Admission.Scheduler.Capacity = Environment.ProcessorCount @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host's sessions launch test hosts through its one process scheduler, a standalone daemon through none`` () =
    withTempDir "hosted-processes" (fun tmpDir ->
        let rootOf name =
            let root = Path.Combine(tmpDir, name)
            Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
            root

        let shared, _ = countingCheckers ()
        let processes = WorkScheduler.Scheduler 2

        let hosted name =
            Daemon.createUsing
                (fun _ -> nullChecker)
                (rootOf name)
                { oneShotDaemonOptions with
                    Hosting =
                        DaemonHosting.hostedBy hostWatcher shared (WorkScheduler.Scheduler 1)
                        |> DaemonHosting.withProcesses processes }

        use a = hosted "a"
        use b = hosted "b"

        use own =
            Daemon.createUsing (fun _ -> nullChecker) (rootOf "own") oneShotDaemonOptions

        let schedulerOf (d: Daemon) =
            d.Processes |> Option.map (fun lane -> lane.Scheduler)

        test <@ schedulerOf a |> Option.exists (fun s -> obj.ReferenceEquals(s, processes)) @>
        test <@ schedulerOf b |> Option.exists (fun s -> obj.ReferenceEquals(s, processes)) @>
        test <@ not (obj.ReferenceEquals(a.Processes.Value, b.Processes.Value)) @>
        test <@ own.Processes.IsNone @>
        // A standalone hosting ignores a process scheduler: one bound per HOST.
        test
            <@
                (DaemonHosting.seams (DaemonHosting.standalone () |> DaemonHosting.withProcesses processes))
                    .Processes.IsNone
            @>)

[<Fact(Timeout = 5000)>]
let ``a hosted session's seam hands out the host's scheduler, a standalone one keeps its own`` () =
    let own = WorkScheduler.Scheduler 2
    let host = WorkScheduler.Scheduler 4

    let hosted =
        DaemonHosting.seams (DaemonHosting.hostedBy hostWatcher unaskedCheckers host)

    test <@ obj.ReferenceEquals(hosted.Checks own, host) @>
    test <@ obj.ReferenceEquals((DaemonHosting.seams (DaemonHosting.standalone ())).Checks own, own) @>

[<Fact(Timeout = 5000)>]
let ``hosting defaults to standalone`` () =
    test <@ (DaemonHosting.seams oneShotDaemonOptions.Hosting).ResourceScope = DaemonHosting.ResourceScope.Process @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a per-worktree daemon's checks are bounded in memory, a hosted session's are not`` () =
    // Hosted sessions share a checker: one session's release would drop what another's
    // running check uses.
    let boundOf (hosting: DaemonHosting.Hosting) (bound: int64 option) =
        (DaemonHosting.seams hosting).CheckMemory bound |> Option.map fst

    let hosted =
        DaemonHosting.hostedBy hostWatcher unaskedCheckers (WorkScheduler.Scheduler 1)

    test <@ boundOf (DaemonHosting.standalone ()) (Some 5L) = Some 5L @>
    test <@ boundOf (DaemonHosting.standalone ()) None = None @>
    test <@ boundOf hosted (Some 5L) = None @>

[<Fact(Timeout = 5000)>]
let ``a resource scope round-trips its wire spelling, and anything else is the process`` () =
    for scope in [ DaemonHosting.ResourceScope.Process; DaemonHosting.ResourceScope.Host ] do
        test <@ DaemonHosting.ResourceScope.parse (DaemonHosting.ResourceScope.render scope) = scope @>

    test <@ DaemonHosting.ResourceScope.parse "" = DaemonHosting.ResourceScope.Process @>
    test <@ DaemonHosting.ResourceScope.parse "elsewhere" = DaemonHosting.ResourceScope.Process @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunWith hands serve the daemon's RPC configuration and stops when cancelled`` () =
    withTempDir "run-with" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        use cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        let served = TaskCompletionSource<DaemonRpcConfig>()

        let serve (config: DaemonRpcConfig) (serveCts: CancellationTokenSource) =
            async {
                served.SetResult config

                do!
                    Task.Delay(Timeout.Infinite, serveCts.Token)
                    |> Async.AwaitTask
                    |> Async.Catch
                    |> Async.Ignore
            }

        let startedAt = DateTime.UtcNow.AddSeconds -3.0

        let run =
            Async.StartAsTask(daemon.RunWith(serve, TimeSpan.FromSeconds 5.0, startedAt, cts))

        let config = served.Task.Result
        test <@ obj.ReferenceEquals(config.Host, daemon.Host) @>

        let startup =
            daemon.Host.Phases.Snapshot DateTime.UtcNow
            |> List.filter (fun p -> p.Scope = DaemonPhases.Phase.scope DaemonPhases.Phase.Startup)

        test
            <@
                startup
                |> List.exists (fun p -> p.StartedAt = startedAt && p.Elapsed >= TimeSpan.FromSeconds 3.0)
            @>

        cts.Cancel()
        test <@ run.Wait(HangWait) @>)

[<Fact(Timeout = 60000)>]
let ``a daemon whose root is deleted stops on its own`` () =
    withTempDir "run-vanished" (fun tmpDir ->
        let root = Path.Combine(tmpDir, "r")
        Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
        use cts = new CancellationTokenSource()

        // A watcher plays no part: the root is looked for, not watched.
        let daemon =
            Daemon.createWithWatcherFactory
                nullChecker
                root
                { watchingDaemonOptions with
                    VanishedRootCheckEvery = TimeSpan.FromMilliseconds 100.0 }
                hostWatcher

        let served = TaskCompletionSource<bool>()

        // Deleted the moment the daemon serves, the earliest a client could act on it.
        let serve (_: DaemonRpcConfig) (serveCts: CancellationTokenSource) =
            async {
                served.SetResult(deleteWhileWritten root 10000)

                do!
                    Task.Delay(Timeout.Infinite, serveCts.Token)
                    |> Async.AwaitTask
                    |> Async.Catch
                    |> Async.Ignore
            }

        let run =
            Async.StartAsTask(daemon.RunWith(serve, TimeSpan.FromSeconds 5.0, DateTime.UtcNow, cts))

        try
            test <@ served.Task.Wait(HangWait) @>
            test <@ served.Task.Result @>
            test <@ run.Wait(HangWait) @>
            test <@ cts.IsCancellationRequested @>
        finally
            cts.Cancel()
            run.Wait(TimeSpan.FromSeconds 10.0) |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunWith waits for serve no longer than its bound`` () =
    withTempDir "run-with-bound" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        use cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions

        // A serve that ignores cancellation entirely.
        let serve (_: DaemonRpcConfig) (_: CancellationTokenSource) =
            Task.Delay(Timeout.Infinite) |> Async.AwaitTask

        let run =
            Async.StartAsTask(daemon.RunWith(serve, TimeSpan.FromMilliseconds 200.0, DateTime.UtcNow, cts))

        daemon.Ready.Wait(TimeSpan.FromSeconds 10.0) |> ignore
        cts.Cancel()
        test <@ run.Wait(HangWait) @>)

[<Fact(Timeout = 5000)>]
let ``a checked cohort's settle line keeps the shape benchmarks parse`` () =
    test <@ settledLine 7L (TimeSpan.FromMilliseconds 1234.9) 3 = "settled epoch=7 after=1234ms files=3" @>

// ---------------------------------------------------------------------------
// What a full rediscovery drops from the checker
// ---------------------------------------------------------------------------

/// A script project at `dir/name.fsx`, its options as the checker gives them.
let private scriptProject (checker: FSharp.Compiler.CodeAnalysis.FSharpChecker) (dir: string) (name: string) =
    let path = Path.Combine(dir, $"%s{name}.fsx")
    let source = $"module %s{name}\nlet value = 42\n"
    File.WriteAllText(path, source)

    let options, _ =
        scriptProjectOptions (checker, path, FSharp.Compiler.Text.SourceText.ofString source)
        |> Async.RunSynchronously

    path, options

let private contentHash (path: string) =
    Convert.ToHexString(Security.Cryptography.SHA256.HashData(File.ReadAllBytes path))

/// The check result for `path` in `options`. On a cache hit the checker hands back the
/// very object it computed before, so reference equality says whether the entry survived.
let private checkedResult checker (path: string) options =
    let openFile = ProjectSnapshots.readOpenFile contentHash path

    let snapshot =
        ProjectSnapshots.build (ProjectSnapshots.generationOf checker) contentHash None openFile options

    match ProjectSnapshots.parseAndCheck checker path snapshot |> Async.RunSynchronously with
    | _, FSharp.Compiler.CodeAnalysis.FSharpCheckFileAnswer.Succeeded results -> box results
    | _, other -> failwith $"check of %s{path} did not complete: %A{other}"

[<Fact(Timeout = 120000)>]
let ``a rediscovery re-checks the projects it is handed and leaves the others cached`` () =
    withTempDir "rediscovery-drop" (fun dir ->
        let checker = Daemon.createChecker ()
        let ownPath, own = scriptProject checker dir "Own"
        let siblingPath, sibling = scriptProject checker dir "Sibling"
        let ownBefore = checkedResult checker ownPath own
        let siblingBefore = checkedResult checker siblingPath sibling
        // The observation works: an untouched entry is served again.
        test <@ obj.ReferenceEquals(checkedResult checker siblingPath sibling, siblingBefore) @>

        Daemon.dropForRediscovery checker [ own ]

        test <@ not (obj.ReferenceEquals(checkedResult checker ownPath own, ownBefore)) @>
        test <@ obj.ReferenceEquals(checkedResult checker siblingPath sibling, siblingBefore) @>)

[<Fact(Timeout = 5000)>]
let ``a change batch names a model wait long enough to explain a slow settle`` () =
    test
        <@ captureWaitLine (TimeSpan.FromMilliseconds 1500.7) = Some "change batch waited 1500ms for the project model" @>

    test
        <@ captureWaitLine (TimeSpan.FromMilliseconds 100.0) = Some "change batch waited 100ms for the project model" @>

    test <@ captureWaitLine (TimeSpan.FromMilliseconds 99.0) = None @>

/// A host's reference placement: every reference into one store directory.
let private placed (path: string) =
    Some(Path.Combine("/store", Path.GetFileName path))

[<Fact(Timeout = 5000)>]
let ``a standalone daemon reads every reference where it is, a hosted session where its host places it`` () =
    let standalone = DaemonHosting.seams (DaemonHosting.standalone ())

    let hosted =
        DaemonHosting.seams (
            DaemonHosting.hostedWithImports
                hostWatcher
                unaskedCheckers
                PathFrame.realPaths
                placed
                (WorkScheduler.Scheduler 1)
        )

    test <@ standalone.Imports "/r/lib/X.dll" = None @>
    test <@ hosted.Imports "/r/lib/X.dll" = Some "/store/X.dll" @>

    test
        <@
            (DaemonHosting.seams (DaemonHosting.hostedBy hostWatcher unaskedCheckers (WorkScheduler.Scheduler 1)))
                .Imports
                "/r/lib/X.dll" = None
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a hosted daemon's checks place references where its host does`` () =
    withTempDir "hosted-imports" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let shared, _ = countingCheckers ()

        using
            (Daemon.createUsing
                unaskedCheckers
                tmpDir
                { oneShotDaemonOptions with
                    Hosting =
                        DaemonHosting.hostedWithImports
                            hostWatcher
                            shared
                            PathFrame.realPaths
                            placed
                            (WorkScheduler.Scheduler 1) })
            (fun daemon -> test <@ daemon.Pipeline.Imports "/r/lib/X.dll" = Some "/store/X.dll" @>)

        using (Daemon.createUsing shared tmpDir oneShotDaemonOptions) (fun daemon ->
            test <@ daemon.Pipeline.Imports "/r/lib/X.dll" = None @>))

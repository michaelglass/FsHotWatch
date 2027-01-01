[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.LogGlobalCollectionName)>]
module FsHotWatch.Tests.DaemonTests

// FS0057: `TransparentCompiler.CacheSizes` is marked experimental in FCS 43.*.
#nowarn "57"

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch
// `DiscoverySnapshot` is an alias for `ProjectModel.Counts`, so
// its record labels resolve from the ProjectModel module rather than from Daemon.
open FsHotWatch.ProjectModel
open FsHotWatch.Build
open FsHotWatch.Daemon
open FsHotWatch.FcsDiagnosticFilter
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.Tests.TestHelpers
open Ionide.ProjInfo

type private BlockingWorkspaceLoader(results: Types.ProjectOptions list) =
    let entered = new Threading.ManualResetEventSlim(false)
    let resume = new Threading.ManualResetEventSlim(false)
    let notifications = Event<Types.WorkspaceProjectState>()

    member _.Entered = entered
    member _.Resume() = resume.Set()

    member private _.Load() =
        entered.Set()
        resume.Wait()
        results :> seq<_>

    interface IWorkspaceLoader with
        member this.LoadProjects(_projectPaths) = this.Load()
        member this.LoadProjects(_projectPaths, _customProperties, _binaryLog) = this.Load()
        member this.LoadSln(_solutionPath) = this.Load()
        member this.LoadSln(_solutionPath, _customProperties, _binaryLog) = this.Load()

        [<CLIEvent>]
        member _.Notifications = notifications.Publish

type private SequencedWorkspaceLoader(resultsByAttempt: Types.ProjectOptions list list) =
    let entered =
        resultsByAttempt
        |> List.map (fun _ -> new Threading.ManualResetEventSlim(false))
        |> List.toArray

    let resume =
        resultsByAttempt
        |> List.map (fun _ -> new Threading.ManualResetEventSlim(false))
        |> List.toArray

    let notifications = Event<Types.WorkspaceProjectState>()
    let mutable attempt = -1

    member _.Entered(index: int) = entered[index]
    member _.Resume(index: int) = resume[index].Set()

    member private _.Load() =
        // Repeat the terminal outcome for later attempts. A daemon's real watcher may
        // legitimately queue another discovery (for example when restore materializes
        // project.assets.json); tests using this loader care about the transition from
        // the first outcome to the later stable outcome, not an exact call count.
        let requested = Threading.Interlocked.Increment(&attempt)
        let index = min requested (resultsByAttempt.Length - 1)

        entered[index].Set()
        resume[index].Wait()
        resultsByAttempt[index] :> seq<_>

    interface IWorkspaceLoader with
        member this.LoadProjects(_projectPaths) = this.Load()
        member this.LoadProjects(_projectPaths, _customProperties, _binaryLog) = this.Load()
        member this.LoadSln(_solutionPath) = this.Load()
        member this.LoadSln(_solutionPath, _customProperties, _binaryLog) = this.Load()

        [<CLIEvent>]
        member _.Notifications = notifications.Publish

/// Counts how many times the daemon actually evaluated the workspace. Used where the
/// question is "did a rediscovery happen at all", which no other seam answers.
///
/// `onLoad` runs inside each evaluation with its 1-based number: a write it makes lands
/// after the discovery began, as a restore running alongside one does.
type private CountingWorkspaceLoader(results: Types.ProjectOptions list, ?onLoad: int -> unit) =
    let notifications = Event<Types.WorkspaceProjectState>()
    let loads = ref 0

    member _.Loads = Threading.Volatile.Read(&loads.contents)

    member private _.Load() =
        let load = Threading.Interlocked.Increment(&loads.contents)
        onLoad |> Option.iter (fun run -> run load)
        results :> seq<_>

    interface IWorkspaceLoader with
        member this.LoadProjects(_projectPaths) = this.Load()
        member this.LoadProjects(_projectPaths, _customProperties, _binaryLog) = this.Load()
        member this.LoadSln(_solutionPath) = this.Load()
        member this.LoadSln(_solutionPath, _customProperties, _binaryLog) = this.Load()

        [<CLIEvent>]
        member _.Notifications = notifications.Publish

let private minimalLoadedProject (projectPath: string) : Types.ProjectOptions =
    { ProjectId = None
      ProjectFileName = projectPath
      TargetFramework = "net10.0"
      SourceFiles = []
      OtherOptions = []
      ReferencedProjects = []
      PackageReferences = []
      LoadTime = DateTime.UtcNow
      TargetPath = Path.ChangeExtension(projectPath, ".dll")
      TargetRefPath = None
      ProjectOutputType = Types.ProjectOutputType.Library
      ProjectSdkInfo =
        { IsTestProject = false
          Configuration = "Debug"
          IsPackable = false
          TargetFramework = "net10.0"
          TargetFrameworkIdentifier = ".NETCoreApp"
          TargetFrameworkVersion = "v10.0"
          MSBuildAllProjects = []
          MSBuildToolsVersion = "Current"
          ProjectAssetsFile = ""
          RestoreSuccess = true
          Configurations = [ "Debug" ]
          TargetFrameworks = [ "net10.0" ]
          RunArguments = None
          RunCommand = None
          IsPublishable = None }
      Items = []
      Properties = []
      CustomProperties = []
      AllProperties = Map.empty
      AllItems = Map.empty
      Analyzers = [] }

/// A null checker is fine for tests that don't perform actual compilation.
let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

/// Probe the watched directory until the daemon processes an event (proves watcher is live).
/// Uses repeated file writes so however long watcher setup takes doesn't cause timeouts.
/// Then waits for events to stabilize before returning.
[<WallClock("polling primitive: the interval between polls of a condition the caller then asserts on; never the claim, and the caller's budget reports a condition that never holds")>]
let private waitForDaemonReady (srcDir: string) (changeCount: unit -> int) =
    probeUntilEvent srcDir (fun () -> changeCount () > 0) 60000

    // Wait for event storm to settle (create + potential debounce events)
    let mutable lastCount = changeCount ()
    let mutable stable = 0

    while stable < 3 do
        Thread.Sleep(200)
        let c = changeCount ()

        if c = lastCount then
            stable <- stable + 1
        else
            lastCount <- c
            stable <- 0

/// Stops a daemon started with `daemon.Run cts.Token` however its test ends: a machine that delivers
/// no file events skips the test from inside a wait.
let private stoppedOnExit (cts: CancellationTokenSource) (run: System.Threading.Tasks.Task) =
    { new IDisposable with
        member _.Dispose() =
            cts.Cancel()

            try
                run.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
            with :? AggregateException ->
                () }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon starts and stops without error`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        let task = Async.StartAsTask(daemon.Run(cts.Token))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ task.IsCompleted @>)

// --- `RunMode` is the ONLY thing that decides watcher construction ---

/// A watcher factory that records how often the daemon asked for a watcher and
/// hands back one that observes nothing — no FSEvents, no `FileSystemWatcher`.
let private countingWatcherFactory (calls: int ref) : Daemon.WatcherFactory =
    fun _ _ _ _ _ ->
        Interlocked.Increment(&calls.contents) |> ignore

        let inert: FsHotWatch.Watcher.FileWatcher =
            { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
              Disposables = [] }

        inert

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a Watching daemon constructs its watcher exactly once`` () =
    // Positive control for the OneShot test below: the same construction path, the
    // default `RunMode`, and the factory IS reached — once, at construction.
    withTempDir "daemon-watching" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let calls = ref 0

        use _daemon =
            Daemon.createWithWatcherFactory nullChecker tmpDir watchingDaemonOptions (countingWatcherFactory calls)

        test <@ calls.Value = 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a OneShot daemon never touches the watcher factory`` () =
    // The factory THROWS: had construction reached it, `createWithWatcherFactory`
    // would raise and the test would fail on that exception, not on an assertion.
    withTempDir "daemon-oneshot" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let throwingFactory: Daemon.WatcherFactory =
            fun _ _ _ _ _ -> failwith "a OneShot host must never construct a file watcher"

        use daemon =
            Daemon.createWithWatcherFactory
                nullChecker
                tmpDir
                { watchingDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                throwingFactory

        // The host is a fully usable daemon in every other respect.
        test <@ daemon.GetScanState() = ScanIdle @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon Dispose kills tracked child processes`` () =
    // Regression: `dotnet fshw stop` used to leak in-flight test runners.
    withTrackedSleep 60 (fun proc ->
        withTempDir "daemon-stop" (fun tmpDir ->
            let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
            // Track manually against this daemon's registry — bypasses the AsyncLocal
            // path and directly verifies Dispose drains the registry it owns.
            daemon.ProcessRegistry.Track proc
            (daemon :> IDisposable).Dispose())

        proc.WaitForExit(5000) |> ignore
        test <@ proc.HasExited @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon suppresses watcher events for preprocessor-modified files`` () =
    withTempDir "daemon" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions

        let preprocessor =
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "test-formatter"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) (_repoRoot: string) =

                    let changedFiles = repoFiles |> List.map FsHotWatch.RepoFiles.path

                    Ok
                        { Modified = changedFiles
                          Considered = changedFiles.Length
                          Failures = []
                          Evidence = "test-formatter" }

                member _.Dispose() = () }

        daemon.RegisterPreprocessor(preprocessor)

        let mutable sourceChangedEvents: string list list = []

        let handler =
            { Name = PluginName.create "suppression-recorder"
              Init = ()
              Update =
                fun _ctx state event ->
                    async {
                        match event with
                        | FileChanged(SourceChanged files) -> sourceChangedEvents <- files :: sourceChangedEvents
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        daemon.RegisterHandler(handler)

        let host = daemon.Host
        let testFiles = [ Path.Combine(srcDir, "Fmt.fs") ]
        let modified = host.RunPreprocessors(testFiles).Modified
        test <@ modified.Length = testFiles.Length @>

        let status = host.GetStatus("test-formatter")
        test <@ status.IsSome @>

        cts.Cancel())

[<Fact(Timeout = 150000)>]
let ``a file a preprocessor rewrites joins the batch the plugins receive`` () =
    // A generator rewrites `Gen.fs` when `New.fs` changes. `Gen.fs` was never in the
    // batch, but it is what the build must now see, so it is dispatched with the batch.
    withTempDir "daemon-pre-join" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let genFile = Path.Combine(srcDir, "Gen.fs")
        let mutable receivedBatches: string list list = []
        let cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir watchingDaemonOptions

        daemon.RegisterPreprocessor(
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "generator"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                    let files = repoFiles |> List.map FsHotWatch.RepoFiles.path
                    File.WriteAllText(genFile, $"module Gen // {Guid.NewGuid():N}")

                    Ok
                        { Modified = [ FsHotWatch.CommandPreprocessor.realPathOf genFile ]
                          Considered = files.Length
                          Failures = []
                          Evidence = "generator" }

                member _.Dispose() = () }
        )

        let handler =
            { Name = PluginName.create "batch-recorder"
              Init = ()
              Update =
                fun _ctx state event ->
                    async {
                        match event with
                        | FileChanged(SourceChanged files) -> receivedBatches <- files :: receivedBatches
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        daemon.RegisterHandler(handler)

        let task = Async.StartAsTask(daemon.Run(cts.Token))
        use _stopped = stoppedOnExit cts task
        waitForDaemonReady srcDir (fun () -> receivedBatches.Length)
        receivedBatches <- []

        let newFile = Path.Combine(srcDir, "New.fs")

        // The watcher names paths in their real form (`/private/var/…` on macOS).
        let real = FsHotWatch.CommandPreprocessor.realPathOf

        let joined () =
            receivedBatches
            |> List.exists (fun batch ->
                let batch = batch |> List.map real
                List.contains (real newFile) batch && List.contains (real genFile) batch)

        probeLoop (fun n -> File.WriteAllText(newFile, $"module New // v{n}")) joined 60000

        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        Assert.True(joined (), $"no batch held both %s{newFile} and %s{genFile}; batches: %A{receivedBatches}"))

[<Fact(Timeout = 150000)>]
let ``daemon dispatches file change events to plugins`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let mutable receivedChanges: FileChangeKind list = []
        let cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir watchingDaemonOptions

        let handler =
            { Name = PluginName.create "test-recorder"
              Init = ()
              Update =
                fun _ctx state event ->
                    async {
                        match event with
                        | FileChanged change -> receivedChanges <- change :: receivedChanges
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        daemon.RegisterHandler(handler)

        let task = Async.StartAsTask(daemon.Run(cts.Token))
        use _stopped = stoppedOnExit cts task
        waitForDaemonReady (Path.Combine(tmpDir, "src")) (fun () -> receivedChanges.Length)
        receivedChanges <- []

        let newFile = Path.Combine(tmpDir, "src", "New.fs")
        // Probe-loop: keep writing New.fs until a FileChanged event fires.
        // After a large probe batch in waitForDaemonReady, events can lag;
        // repeated writes handle that.
        probeLoop
            (fun n -> File.WriteAllText(newFile, $"module New // v{n}"))
            (fun () -> receivedChanges.Length >= 1)
            60000

        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ receivedChanges.Length >= 1 @>)

[<Fact(Timeout = 150000)>]
let ``daemon debounces rapid file changes into one batch`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let mutable receivedChanges: FileChangeKind list = []
        let cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir watchingDaemonOptions

        let handler =
            { Name = PluginName.create "debounce-recorder"
              Init = ()
              Update =
                fun _ctx state event ->
                    async {
                        match event with
                        | FileChanged change -> receivedChanges <- change :: receivedChanges
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        daemon.RegisterHandler(handler)

        let task = Async.StartAsTask(daemon.Run(cts.Token))
        use _stopped = stoppedOnExit cts task
        waitForDaemonReady (Path.Combine(tmpDir, "src")) (fun () -> receivedChanges.Length)
        receivedChanges <- []

        let fileA = Path.Combine(tmpDir, "src", "A.fs")
        let fileB = Path.Combine(tmpDir, "src", "B.fs")
        let fileC = Path.Combine(tmpDir, "src", "C.fs")
        // Probe-loop: write all 3 files together each iteration so they're still
        // rapid-fire for debounce purposes, but we retry if fseventsd batches them.
        probeLoop
            (fun n ->
                File.WriteAllText(fileA, $"module A // v{n}")
                File.WriteAllText(fileB, $"module B // v{n}")
                File.WriteAllText(fileC, $"module C // v{n}"))
            (fun () ->
                let allFiles =
                    receivedChanges
                    |> List.collect (fun c ->
                        match c with
                        | SourceChanged files -> files
                        | _ -> [])

                allFiles.Length >= 3)
            60000

        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        let sourceChanges =
            receivedChanges
            |> List.choose (fun c ->
                match c with
                | SourceChanged files -> Some files
                | _ -> None)

        test <@ sourceChanges.Length >= 1 @>

        let allFiles = sourceChanges |> List.collect id
        test <@ allFiles.Length >= 3 @>)

[<Fact(Timeout = 150000)>]
let ``daemon handles ProjectChanged events`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let mutable receivedChanges: FileChangeKind list = []
        let cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir watchingDaemonOptions

        let handler =
            { Name = PluginName.create "project-recorder"
              Init = ()
              Update =
                fun _ctx state event ->
                    async {
                        match event with
                        | FileChanged change -> receivedChanges <- change :: receivedChanges
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        daemon.RegisterHandler(handler)

        let task = Async.StartAsTask(daemon.Run(cts.Token))
        use _stopped = stoppedOnExit cts task
        waitForDaemonReady (Path.Combine(tmpDir, "src")) (fun () -> receivedChanges.Length)
        receivedChanges <- []

        let projFile = Path.Combine(tmpDir, "src", "Test.fsproj")
        // Probe-loop: keep writing Test.fsproj until a ProjectChanged event fires.
        probeLoop
            (fun n -> File.WriteAllText(projFile, $"<Project Sdk=\"Microsoft.NET.Sdk\"><!-- v{n} --></Project>"))
            (fun () ->
                receivedChanges
                |> List.exists (fun c ->
                    match c with
                    | ProjectChanged _ -> true
                    | _ -> false))
            60000

        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        let projectChanges =
            receivedChanges
            |> List.exists (fun c ->
                match c with
                | ProjectChanged _ -> true
                | _ -> false)

        test <@ projectChanges @>)

[<Fact(Timeout = 150000)>]
let ``daemon handles SolutionChanged events`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let mutable receivedChanges: FileChangeKind list = []
        let cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir watchingDaemonOptions

        let handler =
            { Name = PluginName.create "solution-recorder"
              Init = ()
              Update =
                fun _ctx state event ->
                    async {
                        match event with
                        | FileChanged change -> receivedChanges <- change :: receivedChanges
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        daemon.RegisterHandler(handler)

        let task = Async.StartAsTask(daemon.Run(cts.Token))
        use _stopped = stoppedOnExit cts task
        waitForDaemonReady (Path.Combine(tmpDir, "src")) (fun () -> receivedChanges.Length)
        receivedChanges <- []

        let slnFile = Path.Combine(tmpDir, "Test.sln")
        // Probe-loop: keep writing Test.sln until a SolutionChanged event fires.
        probeLoop
            (fun n -> File.WriteAllText(slnFile, $"Microsoft Visual Studio Solution File <!-- v{n} -->"))
            (fun () ->
                receivedChanges
                |> List.exists (fun c ->
                    match c with
                    | SolutionChanged -> true
                    | _ -> false))
            60000

        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        let solutionChanges =
            receivedChanges
            |> List.exists (fun c ->
                match c with
                | SolutionChanged -> true
                | _ -> false)

        test <@ solutionChanges @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon Run completes when cancellation is immediate`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        cts.Cancel()
        let task = Async.StartAsTask(daemon.Run(cts.Token))

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ task.IsCompleted @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Daemon.create creates a working daemon with real checker`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let daemon = Daemon.create tmpDir oneShotDaemonOptions
        let task = Async.StartAsTask(daemon.Run(cts.Token))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ task.IsCompleted @>
        test <@ daemon.RepoRoot = tmpDir @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Daemon.create hands the configured cache size factor to the checker`` () =
    withTempDir "daemon-cache-sizes" (fun tmpDir ->
        let mutable captured = None

        let make (sizes: FSharp.Compiler.CodeAnalysis.TransparentCompiler.CacheSizes) =
            captured <- Some sizes
            nullChecker

        use daemon =
            Daemon.createUsing
                make
                tmpDir
                { oneShotDaemonOptions with
                    CheckerCacheSizeFactor = 10 }

        test <@ daemon.RepoRoot = tmpDir @>
        test <@ captured = Some(Daemon.checkerCacheSizes 10) @>

        test <@ captured <> Some(Daemon.checkerCacheSizes 100) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Daemon.create logs the effective cache size factor as one key=value config line`` () =
    // The bench harness scrapes this exact line from daemon.log to prove which factor
    // a record ran at, so its wording is an interface: `checker:` then `key=value` pairs.
    withTempDir "daemon-cache-sizes-log" (fun tmpDir ->
        let originalErr = Console.Error
        let originalLevel = Logging.logLevel
        use sw = new StringWriter()
        Console.SetError sw
        Logging.setLogLevel Logging.LogLevel.Info

        try
            use _daemon =
                Daemon.createUsing
                    (fun _ -> nullChecker)
                    tmpDir
                    { oneShotDaemonOptions with
                        CheckerCacheSizeFactor = 20 }

            ()
        finally
            Console.SetError originalErr
            Logging.setLogLevel originalLevel

        let lines =
            sw.ToString().Split('\n')
            |> Array.filter (fun l ->
                Text.RegularExpressions.Regex.IsMatch(l, @"^  \[config\] \S+ checker: cacheSizeFactor=20\r?$"))

        test <@ lines.Length = 1 @>)

/// The checks the daemon's pipeline admits at once, observed: `bound` acquisitions through its
/// admission lane are granted at once, the next waits, and a release hands it the freed slot.
/// No sleep: every acquisition below the bound is granted synchronously, and the one above it
/// is queued before `StartImmediateAsTask` returns.
let private observedCheckBound (daemon: Daemon) (bound: int) =
    let lane = daemon.Pipeline.Admission

    for _ in 1..bound do
        test <@ lane.Acquire CancellationToken.None |> Async.RunSynchronously @>

    let waiting = Async.StartImmediateAsTask(lane.Acquire CancellationToken.None)

    test <@ lane.Scheduler.Running = bound @>
    test <@ lane.Scheduler.Queued = 1 @>
    test <@ not waiting.IsCompleted @>
    lane.Release()
    test <@ waiting.Wait HangWait && waiting.Result @>
    test <@ lane.Scheduler.Running = bound @>

    for _ in 1..bound do
        lane.Release()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon admits no more checks at once than its configured maxConcurrentChecks`` () =
    withTempDir "daemon-check-bound" (fun tmpDir ->
        let bound = WorkScheduler.CheckConcurrency.tryCreate 2 |> Option.get

        use daemon =
            Daemon.createWith
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    MaxConcurrentChecks = bound }

        test <@ daemon.Pipeline.CheckConcurrencyBound = 2 @>
        observedCheckBound daemon 2)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon with no configured maxConcurrentChecks admits one check per processor, as before`` () =
    withTempDir "daemon-check-bound-default" (fun tmpDir ->
        use daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions

        test <@ daemon.Pipeline.CheckConcurrencyBound = Environment.ProcessorCount @>
        observedCheckBound daemon Environment.ProcessorCount)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Daemon.create logs the effective check bound as one key=value config line`` () =
    withTempDir "daemon-check-bound-log" (fun tmpDir ->
        let originalErr = Console.Error
        let originalLevel = Logging.logLevel
        use sw = new StringWriter()
        Console.SetError sw
        Logging.setLogLevel Logging.LogLevel.Info

        try
            use _daemon =
                Daemon.createUsing
                    (fun _ -> nullChecker)
                    tmpDir
                    { oneShotDaemonOptions with
                        MaxConcurrentChecks = WorkScheduler.CheckConcurrency.tryCreate 3 |> Option.get }

            ()
        finally
            Console.SetError originalErr
            Logging.setLogLevel originalLevel

        let lines =
            sw.ToString().Split('\n')
            |> Array.filter (fun l ->
                Text.RegularExpressions.Regex.IsMatch(l, @"^  \[config\] \S+ checker: maxConcurrentChecks=3\r?$"))

        test <@ lines.Length = 1 @>)

[<Fact(Timeout = 15000)>]
let ``DaemonOptions default cache size factor is the FCS default`` () =
    test <@ oneShotDaemonOptions.CheckerCacheSizeFactor = Daemon.DefaultCheckerCacheSizeFactor @>

    // FCS's own default (`CacheSizes.Default`, used when no sizes are passed) is
    // hidden by its signature file, so read it reflectively: leaving the key out must
    // change nothing, and this fails if an FCS upgrade moves the default.
    let fcsDefault =
        typeof<FSharp.Compiler.CodeAnalysis.TransparentCompiler.CacheSizes>
            .GetProperty("Default", Reflection.BindingFlags.Static ||| Reflection.BindingFlags.NonPublic)
            .GetValue(null)
        :?> FSharp.Compiler.CodeAnalysis.TransparentCompiler.CacheSizes

    test
        <@
            FSharp.Compiler.CodeAnalysis.TransparentCompiler.CacheSizes.Create Daemon.DefaultCheckerCacheSizeFactor = fcsDefault
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon RunWithIpc starts and stops cleanly`` () =
    withTempDir "daemon-ipc" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-test-{Guid.NewGuid():N}"
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ task.IsCompleted @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon RunWithIpc with idle-exit threshold arms the timer and stops cleanly`` () =
    // Exercises the RunWithIpc idle-exit timer construction path (IdleExitMin
    // Some) and confirms the daemon still starts/stops cleanly with the timer
    // armed. The 30min threshold is far beyond the test lifetime, so the timer
    // never fires here; the firing decision is unit-tested in IdleExitTests.
    withTempDir "daemon-idle-exit" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-test-{Guid.NewGuid():N}"

        let daemon =
            Daemon.createWith
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    IdleExitMin =
                        FsHotWatch.IdleExit.PositiveMinutes.tryCreate 30
                        |> Option.map FsHotWatch.IdleExit.IdleWindow.Fixed
                    PressureIdleFloorMin = FsHotWatch.IdleExit.PositiveMinutes.tryCreate 2 }

        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ task.IsCompleted @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon RunWithIpc idle-exit with pressure floor disabled arms the timer and stops cleanly`` () =
    // PressureIdleFloorMin None → pressure-shortening off, full window only. The
    // idle-exit timer still arms (IdleExitMin Some) and the daemon stops cleanly.
    // The pressure decision is unit-tested in IdleExitTests.
    withTempDir "daemon-idle-exit-nofloor" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-test-{Guid.NewGuid():N}"

        let daemon =
            Daemon.createWith
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    IdleExitMin =
                        FsHotWatch.IdleExit.PositiveMinutes.tryCreate 30
                        |> Option.map FsHotWatch.IdleExit.IdleWindow.Fixed
                    PressureIdleFloorMin = None }

        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ task.IsCompleted @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon RunWithIpc without idle-exit threshold creates no timer and stops cleanly`` () =
    // IdleExitMin None → no timer is constructed (the no-op disposable branch);
    // the daemon starts and stops cleanly as before.
    withTempDir "daemon-idle-exit-off" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-test-{Guid.NewGuid():N}"

        let daemon =
            Daemon.createWith
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    IdleExitMin = None }

        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ task.IsCompleted @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon RunWithIpc with idle-exit disabled by FSHW_IDLE_EXIT_MIN creates no timer and stops cleanly`` () =
    // IdleExitMin None from an Environment source → no timer, and the disabled line
    // (`IdleExit.disabledLine`, unit-tested in IdleExitTests) is logged instead.
    withTempDir "daemon-idle-exit-env-off" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-test-{Guid.NewGuid():N}"

        let daemon =
            Daemon.createWith
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    IdleExitMin = None
                    IdleExitSource = FsHotWatch.IdleExit.ThresholdSource.Environment }

        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ()

        test <@ task.IsCompleted @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon RunWithIpc responds to IPC queries`` () =
    withTempDir "daemon-ipc" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-test-{Guid.NewGuid():N}"
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions

        let handler =
            { Name = PluginName.create "ipc-test"
              Init = ()
              Update = fun _ctx state _event -> async { return state }
              Commands = []
              Subscriptions = PluginSubscriptions.none
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        daemon.RegisterHandler(handler)

        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore

        let result = FsHotWatch.Ipc.IpcClient.getStatus pipeName |> Async.RunSynchronously
        test <@ result.Contains("ipc-test") @>

        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
        with :? AggregateException ->
            ())

[<Fact(Timeout = 60000)>]
let ``check forces a from-disk scan: forceScanAndWait advances the scan generation, wait-only does not`` () =
    // Regression for the 221/224 disease: `check`/`confirm`'s first daemon step
    // must FORCE a from-disk scan, not merely WAIT for one. `WaitForScan -1L`
    // alone returns the last completed scan's generation IMMEDIATELY on a warm
    // daemon (`WaitForScanGeneration(-1L)` is already-satisfied once any scan has
    // run), so a watcher-missed idle edit is never re-read and a stale verdict is
    // replayed. `performScan` — the ONLY path that re-reads every file from disk —
    // is also the ONLY path that advances the scan generation, so a generation
    // bump is the direct observable that a fresh from-disk scan actually ran.
    // Fails against the pre-fix wait-only thunk (generation never advances); passes
    // with `forceScanAndWait` (Scan → performScan → generation++).
    withTempDir "force-scan" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        // Keep the pipe name short: on macOS the Unix-domain-socket path
        // (tempdir + "CoreFxPipe_" + name) must stay under the 104-char sun_path
        // limit, and the temp dir alone is already ~50 chars.
        let pipeName = $"fshw-{Guid.NewGuid():N}"
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore

        try
            // The scan a serving daemon starts on its own settles first, so no scan this
            // test did not ask for can land below. Scans run one at a time, in admission
            // order, so once this forced scan returns nothing is in flight.
            test <@ daemon.StartupScanSettled.Wait(HangWait) @>

            FsHotWatch.Cli.Program.forceScanAndWait FsHotWatch.Cli.Program.defaultIpcOps pipeName None
            |> ignore

            test <@ daemon.GetScanGeneration() >= 1L @>
            let genBaseline = daemon.GetScanGeneration()

            // Simulate a watcher-missed idle edit: change disk with no scan. The
            // real watcher's change path never advances the SCAN generation, so
            // this cannot perturb the measurement either way.
            File.WriteAllText(Path.Combine(tmpDir, "src", "Idle.fs"), "module Idle\nlet x = 1\n")

            // OLD behavior — wait only. Triggers NO scan: the generation is
            // unchanged, so the idle edit would never be re-read (the stale-verdict
            // bug this fix closes).
            FsHotWatch.Cli.Program.defaultIpcOps.WaitForScan pipeName -1L
            |> Async.RunSynchronously
            |> ignore

            test <@ daemon.GetScanGeneration() = genBaseline @>

            // FIXED behavior — forceScanAndWait forces a fresh from-disk
            // `performScan`, which advances the generation (and re-reads the edit).
            FsHotWatch.Cli.Program.forceScanAndWait FsHotWatch.Cli.Program.defaultIpcOps pipeName None
            |> ignore

            // Exactly one scan since the baseline: the forced one. Had the wait-only call
            // admitted a scan, it would have run first and this would read two.
            test <@ daemon.GetScanGeneration() = genBaseline + 1L @>
        finally
            cts.Cancel()

            try
                task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
            with :? AggregateException ->
                ())

[<Fact(Timeout = 90000)>]
let ``an edit no watcher reported reaches the build subscribers before check settles`` () =
    // AUTOMATION-675: a live daemon missed a source write, and the check that followed
    // read as "nothing to do". This daemon has NO watcher (OneShot), so every edit below
    // is one the watcher missed. `check`'s daemon sequence — the forced scan, then the
    // verdict settle — must still hand the edited bytes to the plugins that build, before
    // the settle returns.
    withTempDir "missed-edit" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Missed.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Missed.fs")
        File.WriteAllText(sourcePath, "module Missed\nlet value = 1\n")
        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")

        let loader =
            CountingWorkspaceLoader(
                [ { minimalLoadedProject projectPath with
                      SourceFiles = [ sourcePath ] } ]
            )

        let checker = sharedChecker.Value

        let fcsOptions =
            let options, _ =
                scriptProjectOptions (
                    checker,
                    sourcePath,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                )
                |> Async.RunSynchronously

            { options with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "this daemon must see no file events")

        // What a build subscriber read of the source each time it was told the source
        // changed.
        let seen = System.Collections.Concurrent.ConcurrentQueue<string>()
        let real = FsHotWatch.CommandPreprocessor.realPathOf

        daemon.RegisterHandler
            { Name = PluginName.create "build-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChanged(SourceChanged files) when
                            files |> List.exists (fun f -> real f = real sourcePath)
                            ->
                            seen.Enqueue(File.ReadAllText sourcePath)
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-{Guid.NewGuid():N}"
        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore

        try
            test <@ daemon.StartupScanSettled.Wait(HangWait) @>
            test <@ seen |> Seq.exists (fun text -> text.Contains "value = 1") @>

            File.WriteAllText(sourcePath, "module Missed\nlet value = 2\n")

            let ipc = FsHotWatch.Cli.Program.defaultIpcOps

            FsHotWatch.Cli.Program.forceScanAndWait ipc pipeName None |> ignore
            ipc.WaitForComplete pipeName -1 |> Async.RunSynchronously |> ignore

            test <@ seen |> Seq.exists (fun text -> text.Contains "value = 2") @>
        finally
            cts.Cancel()

            try
                task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
            with :? AggregateException ->
                ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``daemon RegisterProject stores options in pipeline`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let daemon = Daemon.createWith checker tmpDir oneShotDaemonOptions

        let sourceFile = Path.Combine(tmpDir, "src", "Lib.fs")
        File.WriteAllText(sourceFile, "module Lib\nlet x = 42\n")

        let absSource = Path.GetFullPath(sourceFile)

        let options, _ =
            scriptProjectOptions (
                checker,
                absSource,
                FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText absSource)
            )
            |> Async.RunSynchronously

        // Force-include absSource — GetProjectOptionsFromScript's SourceFiles
        // array varies across platforms for .fs (non-script) files.
        let options =
            { options with
                SourceFiles = Array.append options.SourceFiles [| absSource |] |> Array.distinct }

        daemon.RegisterProject("/tmp/Test.fsproj", options)

        // Assert the registration happened — independent of CheckFile's own
        // lookup, which was a Linux-only flake when the stored SourceFiles
        // entries didn't match what Path.GetFullPath produced for the lookup.
        test <@ daemon.Pipeline.GetProjectOptions("/tmp/Test.fsproj").IsSome @>

        test
            <@
                daemon.Pipeline.GetAllRegisteredFiles()
                |> List.contains (AbsFilePath.create absSource)
            @>)

// --- FormatScanStatus tests ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FormatScanStatus returns idle for ScanIdle`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        daemon.SetScanState(ScanIdle)
        test <@ daemon.FormatScanStatus() = "idle" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FormatScanStatus returns progress for Scanning`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        daemon.SetScanState(Scanning(10, 5, DateTime.UtcNow))
        let status = daemon.FormatScanStatus()
        test <@ status.Contains("5/10") @>
        test <@ status.Contains("50%") @>)

/// The scan-status RPC answering a poll mid-scan, with the daemon's own scan line, and
/// what it logged at Info while doing so.
let private scanStatusAnswered (state: ScanState) : string * string list =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        daemon.SetScanState(state)
        let logged = Collections.Concurrent.ConcurrentQueue<string>()

        use _sink =
            Logging.installSink
                { Write = logged.Enqueue
                  Level = Logging.LogLevel.Info
                  File = None }

        let target =
            Ipc.DaemonRpcTarget(
                { Host = daemon.Host
                  RequestShutdown = ignore
                  RequestStop = ignore
                  StopForMemory = ignore
                  LiveRunClaims = fun () -> []
                  Stopping = fun () -> None
                  RequestScan = ignore
                  InvocationReleased = fun _ -> System.Threading.CancellationToken.None
                  GetScanStatus = daemon.ScanProgress
                  GetScanGeneration = fun () -> 0L
                  TriggerBuild = fun () -> async { return () }
                  FormatAll = fun () -> async { return Ok "formatted 0 files" }
                  WaitForScanGeneration = fun _ -> Task.FromResult(())
                  WaitForAllTerminal = fun _ -> Task.FromResult(())
                  WaitForRest = fun _ -> Task.FromResult(())
                  WorkQuietFor = fun () -> TimeSpan.Zero
                  RerunPlugin = fun _ -> async { return Result.Ok() }
                  InvalidateCache = fun () -> Task.FromResult(())
                  GetUncheckedCount = fun () -> 0
                  GetProjectModel = fun () -> Observation.Unobserved
                  GetPublications = fun () -> FsHotWatch.ProjectModel.Publications.none
                  GetSnapshot = fun () -> FsHotWatch.SnapshotEpoch.Ledger([ "/" ]).Status
                  GetVcs = fun () -> FsHotWatch.VcsQuiet.Notice.Checking
                  Context = None }
            )

        let answer =
            match FsHotWatch.ScanProgress.parse (target.ScanStatus()) with
            | FsHotWatch.ScanProgress.Reading.Reported(_, progress) -> FsHotWatch.ScanProgress.render progress
            | FsHotWatch.ScanProgress.Reading.Unrecognised answer -> failwith $"unreadable scan status: %s{answer}"

        answer, List.ofSeq logged)

// A cold scan is the longest wait a client sits through, and `daemon.log` said nothing
// while it ran: the progress a client was told existed only in the client's terminal.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ScanStatus logs the progress it answers mid-scan at info`` () =
    let answer, logged = scanStatusAnswered (Scanning(10, 5, DateTime.UtcNow))

    test <@ answer.StartsWith "scanning: 5/10 files (50%), " @>

    test
        <@
            logged
            |> List.exists (fun l -> l.Contains "scan status answered in " && l.EndsWith $"ms: %s{answer}")
        @>

// A waiting client polls it repeatedly, so an idle or finished scan is not logged:
// only a scan in progress has something to say.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ScanStatus logs nothing when no scan is running`` () =
    let answer, logged = scanStatusAnswered ScanIdle

    test <@ answer = "idle" @>
    test <@ logged |> List.exists (fun l -> l.Contains "scan status answered") |> not @>

// FormatScanStatus now reads completeness LIVE (registered minus currently-
// checked) rather than from a frozen ScanComplete snapshot, so the count can no
// longer be injected through ScanState. The pure render function is unit-tested
// directly instead — same string shapes, live-supplied numbers.

/// The instant the pure scan-status renders below are read at.
let private scanNow = DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc)

let private cacheTally (hits: int64) (misses: int64) : CheckCacheTally.CacheTally =
    { CheckCacheTally.CacheTally.empty with
        Hits = hits
        Misses = Map.ofList [ "no entry", misses ] }

[<Fact(Timeout = 15000)>]
let ``formatScanStatusWith renders idle for ScanIdle`` () =
    test <@ formatScanStatusWith 0 0 scanNow (Some CheckCacheTally.CacheTally.empty) ScanIdle = "idle" @>

// A cold scan ran six to eight minutes behind a bare "Scanning…": the client could not
// tell a slow scan from a stuck one. The answer carries how long it has run and whether
// the check-result cache is serving it.
[<Fact(Timeout = 15000)>]
let ``formatScanStatusWith renders scanning progress with elapsed time and cache hits and misses`` () =
    let status =
        formatScanStatusWith 0 0 scanNow (Some(cacheTally 3L 2L)) (Scanning(10, 5, scanNow.AddSeconds -42.0))

    test <@ status = "scanning: 5/10 files (50%), 42s elapsed, cache 3 hit / 2 miss" @>

[<Fact(Timeout = 15000)>]
let ``formatScanStatusWith names the files a filed check record answered during the scan`` () =
    let tally =
        { cacheTally 0L 0L with
            Misses = Map.empty
            Replayed = 2744L }

    let status =
        formatScanStatusWith 0 0 scanNow (Some tally) (Scanning(2744, 2744, scanNow.AddSeconds -5.0))

    test <@ status = "scanning: 2744/2744 files (100%), 5s elapsed, cache 0 hit / 0 miss / 2744 replayed" @>

[<Fact(Timeout = 15000)>]
let ``formatScanStatusWith renders a long scan's elapsed time in minutes`` () =
    let status =
        formatScanStatusWith 0 0 scanNow (Some(cacheTally 0L 120L)) (Scanning(800, 120, scanNow.AddSeconds -372.0))

    test <@ status = "scanning: 120/800 files (15%), 6m 12s elapsed, cache 0 hit / 120 miss" @>

// A daemon with no check-result cache (none configured, or `cache.scope` leaves this
// checkout out) looks nothing up. "cache 0 hit / 0 miss" over a 46-minute cold scan read
// as a cache that is wired but never consulted; the line says there is none.
[<Fact(Timeout = 15000)>]
let ``formatScanStatusWith says the check-result cache is off when this daemon runs none`` () =
    let status =
        formatScanStatusWith 0 0 scanNow None (Scanning(2553, 20, scanNow.AddSeconds -874.0))

    test <@ status = "scanning: 20/2553 files (0%), 14m 34s elapsed, check-result cache off" @>

// Before discovery has registered a file, "0/0 files (0%)" reads as an empty tree.
[<Fact(Timeout = 15000)>]
let ``formatScanStatusWith names project discovery while no file is registered yet`` () =
    let status =
        formatScanStatusWith
            0
            0
            scanNow
            (Some CheckCacheTally.CacheTally.empty)
            (Scanning(0, 0, scanNow.AddSeconds -12.0))

    test <@ status = "scanning: discovering projects, 12s elapsed" @>

// Every per-file progress publish used to stamp `startedAt` with the moment of the
// publish, so the scan's start was lost on its first checked file.
[<Fact(Timeout = 15000)>]
let ``scanProgress keeps the scan's start across progress updates`` () =
    let started = scanNow.AddSeconds -42.0

    test <@ scanProgress (Scanning(10, 4, started)) 10 5 scanNow = Scanning(10, 5, started) @>
    test <@ scanProgress ScanIdle 10 0 scanNow = Scanning(10, 0, scanNow) @>

[<Fact(Timeout = 15000)>]
let ``formatScanStatusWith renders complete when nothing unchecked`` () =
    let status =
        formatScanStatusWith
            70
            0
            scanNow
            (Some CheckCacheTally.CacheTally.empty)
            (ScanComplete(TimeSpan.FromSeconds(15.5)))

    test <@ status = "complete: 70 files checked in 15.5s" @>

// The scan's retry and bound invariants are DependentChecksTests (ADR-056).

[<Fact(Timeout = 15000)>]
let ``formatScanStatusWith surfaces unchecked count as non-ok when incomplete`` () =
    let status =
        formatScanStatusWith
            70
            5
            scanNow
            (Some CheckCacheTally.CacheTally.empty)
            (ScanComplete(TimeSpan.FromSeconds(15.5)))

    // Must not read as clean: surfaces the unchecked files explicitly, with the
    // checked count as (registered - unchecked).
    test <@ status = "incomplete: 65 files checked, 5 unchecked in 15.5s" @>
    test <@ status.ToLowerInvariant().Contains("unchecked") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon shut down while it owns work records what it interrupted`` () =
    // AUTOMATION-670: `fshw stop` mid-work left damaged output and no trace of the
    // cause. The shutdown is a cancellation; at that instant the daemon names the work
    // it owned in `.fshw/interrupted.json`.
    withTempDir "daemon-interrupted" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "Blocked.fsproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let loader = BlockingWorkspaceLoader([])

        use daemon =
            Daemon.createWithWorkspaceLoader nullChecker tmpDir oneShotDaemonOptions loader (fun _ -> [])

        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-{Guid.NewGuid():N}"
        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))

        try
            // The startup scan is held in discovery: the daemon owns a scan.
            Assert.True(loader.Entered.Wait(HangWait), "the startup scan must enter discovery")
            Assert.Contains("scan", daemon.Host.BusyPluginNames())
            let earliest = DateTime.UtcNow.AddSeconds -1.0

            cts.Cancel()

            match FsHotWatch.Interruption.tryRead tmpDir with
            | Some record ->
                test <@ record.InFlight |> List.contains "scan" @>
                // Discovery writes no build output: the next scan has nothing to replace.
                test <@ record.Plugins = FsHotWatch.Interruption.NoneRunning @>
                test <@ record.Pid = Environment.ProcessId @>
                test <@ record.At >= earliest @>
            | None -> failwith "a shutdown that interrupted a scan must leave a record"
        finally
            loader.Resume()

            try
                task.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
            with :? AggregateException ->
                ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon shut down idle leaves no interruption record`` () =
    withTempDir "daemon-idle-stop" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-{Guid.NewGuid():N}"
        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))

        try
            test <@ daemon.StartupScanSettled.Wait(HangWait) @>
            Assert.True(SpinWait.SpinUntil((fun () -> not (daemon.Host.AnyPluginBusy())), HangWait))

            cts.Cancel()

            test <@ FsHotWatch.Interruption.tryRead tmpDir = None @>
        finally
            try
                task.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
            with :? AggregateException ->
                ())

[<Fact(Timeout = 90000)>]
let ``the scan after an interrupted shutdown dates back what the killed build wrote and leaves every source's time``
    ()
    =
    // The interrupted build may have left an output newer than its sources, which a
    // timestamp up-to-date check would trust. The next scan dates that output back, before
    // the build subscribers see the sources. It used to move the sources forward instead: every
    // file of the repository then read as edited, and the next `test-rerun` was refused over
    // assemblies the killed build never touched (FSHW-172). A source from outside the root (a
    // package's `_content`, in the NuGet cache every checkout shares) keeps its time as well.
    withTempDir "daemon-interrupted-repair" (fun tmpDir ->
        withTempDir "daemon-interrupted-repair-pkg" (fun nuget ->
            let srcDir = Path.Combine(tmpDir, "src")
            Directory.CreateDirectory(srcDir) |> ignore
            let projectPath = Path.Combine(srcDir, "Repaired.fsproj")
            File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
            let sourcePath = Path.Combine(srcDir, "Repaired.fs")
            File.WriteAllText(sourcePath, "module Repaired\nlet value = 1\n")
            let objDir = Path.Combine(srcDir, "obj")
            Directory.CreateDirectory(objDir) |> ignore
            File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")
            let stamped = DateTime.UtcNow.AddHours -1.0
            File.SetLastWriteTimeUtc(sourcePath, stamped)
            let packageSource = Path.Combine(nuget, "Package.fs")
            File.WriteAllText(packageSource, "module Package\nlet value = 1\n")
            File.SetLastWriteTimeUtc(packageSource, stamped)
            let linkTarget = Path.Combine(nuget, "Linked.fs")
            File.WriteAllText(linkTarget, "module Linked\nlet value = 1\n")
            File.SetLastWriteTimeUtc(linkTarget, stamped)
            // The directory is the link: a write time set on a linked file lands on the link itself.
            Directory.CreateSymbolicLink(Path.Combine(srcDir, "linked"), nuget) |> ignore
            let linkedSource = Path.Combine(srcDir, "linked", "Linked.fs")

            let shutdownAt = DateTime.UtcNow.AddMinutes -1.0
            let buildStartedAt = shutdownAt.AddMinutes -1.0

            let assembly (directory: string) (writtenAt: DateTime) =
                Directory.CreateDirectory directory |> ignore
                let path = Path.Combine(directory, "Repaired.dll")
                File.WriteAllText(path, "partial")
                File.SetLastWriteTimeUtc(path, writtenAt)
                path

            // What the killed build wrote, and what an earlier build had finished: the same
            // project's output for another framework.
            let compiled = Path.Combine(objDir, "Debug", "net10.0")
            let intermediate = assembly compiled (shutdownAt.AddSeconds -1.0)
            let published = assembly srcDir (shutdownAt.AddSeconds -1.0)

            let finishedBefore =
                assembly (Path.Combine(objDir, "Debug", "net8.0")) (buildStartedAt.AddMinutes -1.0)

            // Read back: the filesystem may keep less precision than was set.
            let untouched = [ sourcePath; packageSource; linkTarget; finishedBefore ]
            let untouchedStamps = untouched |> List.map File.GetLastWriteTimeUtc

            Directory.CreateDirectory(FsHwPaths.root tmpDir) |> ignore

            File.WriteAllText(
                FsHotWatch.Interruption.path tmpDir,
                $"""{{"at":"{shutdownAt:O}","pid":1,"inFlight":["build","scan"],"runningSince":"{buildStartedAt:O}"}}"""
            )

            let loader =
                CountingWorkspaceLoader(
                    [ { minimalLoadedProject projectPath with
                          SourceFiles = [ packageSource; linkedSource; sourcePath ] } ]
                )

            let checker = sharedChecker.Value

            let fcsOptions =
                let options, _ =
                    scriptProjectOptions (
                        checker,
                        sourcePath,
                        FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                    )
                    |> Async.RunSynchronously

                { options with
                    ProjectFileName = projectPath
                    OtherOptions = Array.append options.OtherOptions [| "-o:obj/Debug/net10.0/Repaired.dll" |]
                    SourceFiles = [| packageSource; linkedSource; sourcePath |] }

            use daemon =
                Daemon.createWithWorkspaceLoaderAndWatcher
                    checker
                    tmpDir
                    { oneShotDaemonOptions with
                        RunMode = Daemon.RunMode.OneShot }
                    loader
                    (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                    (fun _ _ _ _ _ -> failwith "this scan must not construct a watcher")

            // When a build subscriber is told about the source, the output must already be dated back.
            let stampsSeen = System.Collections.Concurrent.ConcurrentQueue<DateTime>()

            daemon.RegisterHandler
                { Name = PluginName.create "build-recorder"
                  Init = ()
                  Update =
                    fun _ state event ->
                        async {
                            match event with
                            | FileChanged(SourceChanged _) ->
                                stampsSeen.Enqueue(File.GetLastWriteTimeUtc intermediate)
                            | _ -> ()

                            return state
                        }
                  Commands = []
                  Subscriptions = Set.ofList [ SubscribeFileChanged ]
                  CacheKey = None
                  PrepareCommit = None
                  Teardown = None }

            daemon.ScanAll() |> Async.RunSynchronously

            test <@ untouched |> List.map File.GetLastWriteTimeUtc = untouchedStamps @>

            test
                <@
                    [ intermediate; published ]
                    |> List.forall (fun a -> File.GetLastWriteTimeUtc a < stamped)
                @>

            test <@ FsHotWatch.Interruption.tryRead tmpDir = None @>

            Assert.True(SpinWait.SpinUntil((fun () -> not stampsSeen.IsEmpty), TimeSpan.FromSeconds 10.0))
            test <@ stampsSeen |> Seq.forall (fun seen -> seen < stamped) @>))

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``blocked scan discovery remains owned and observable`` (readStatus: bool) =
    withTempDir "daemon-scan-owner" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "Blocked.fsproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let loader = BlockingWorkspaceLoader([])

        use daemon =
            Daemon.createWithWorkspaceLoader
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun _ -> [])

        let scan = Async.StartAsTask(daemon.ScanAll())
        let mutable observation: Task<ScanState * int64> option = None

        try
            Assert.True(loader.Entered.Wait(HangWait), "scan must enter controlled discovery")

            if readStatus then
                let reading = Task.Run(fun () -> daemon.GetScanState(), daemon.GetScanGeneration())

                observation <- Some reading
                Assert.True(reading.Wait(HangWait), "scan observation must not wait for the loader")
                let state, generation = reading.GetAwaiter().GetResult()

                match state with
                | Scanning _ -> ()
                | other -> failwithf "Expected a published active scan while discovery is blocked, got %A" other

                Assert.Equal(0L, generation)
            else
                Assert.True(daemon.Host.AnyPluginBusy(), "an admitted scan must be owned work")
                Assert.Contains("scan", daemon.Host.BusyPluginNames())
        finally
            loader.Resume()
            scan.WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()

            observation
            |> Option.iter (fun reading ->
                reading.WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult() |> ignore)

        Assert.Equal(1L, daemon.GetScanGeneration())
        Assert.False(daemon.Host.AnyPluginBusy(), "a settled scan must retire its own work"))

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``watcher change remains owned through debounce and blocked rediscovery`` (waitForDiscovery: bool) =
    withTempDir "daemon-change-owner" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "Blocked.fsproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let loader = BlockingWorkspaceLoader([])
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                nullChecker
                tmpDir
                watchingDaemonOptions
                loader
                (fun _ -> [])
                watcher

        let deliver = callback.Value |> Option.get

        try
            deliver SolutionChanged

            if waitForDiscovery then
                Assert.True(loader.Entered.Wait(HangWait), "the change must enter controlled discovery")

            Assert.True(
                daemon.Host.AnyPluginBusy(),
                "an accepted watcher change must be owned before any plugin receives work"
            )

            Assert.Contains("changes", daemon.Host.BusyPluginNames())
        finally
            loader.Resume()
            // One controlled change and an inert watcher make this completed phase an
            // exact witness that the real batch callback returned.
            Assert.True(
                SpinWait.SpinUntil(
                    (fun () ->
                        daemon.Host.Phases.Snapshot(DateTime.UtcNow)
                        |> List.exists (fun phase -> phase.Scope = "daemon.check" && phase.Detail <> Some "in flight")),
                    TimeSpan.FromSeconds 10.0
                ),
                "the controlled batch must drain before the fixture is disposed"
            ))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``disposed daemon rejects scan admission instead of abandoning its receipt`` () =
    withTempDir "daemon-scan-after-dispose" (fun tmpDir ->
        use daemon =
            Daemon.createWith
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }

        (daemon :> IDisposable).Dispose()
        use requestLifetime = new CancellationTokenSource()

        let request =
            Async.StartAsTask(daemon.ScanAll(), cancellationToken = requestLifetime.Token)

        try
            Assert.Throws<ObjectDisposedException>(fun () ->
                request.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult())
            |> ignore
        finally
            // A receipt nobody will answer would outlive this test: cancel the caller
            // and drain it, so a failing assertion leaves no waiter behind.
            requestLifetime.Cancel()

            try
                request.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()
            with
            | :? OperationCanceledException -> ()
            | :? ObjectDisposedException -> ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``failed scan receipt reaches IPC and a later scan recovers`` () =
    withTempDir "scan-failed-receipt" (fun tmpDir ->
        let sourceDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(sourceDir) |> ignore
        let projectPath = Path.Combine(sourceDir, "Probe.fsproj")
        File.WriteAllText(projectPath, "<Project />")
        let loaded = minimalLoadedProject projectPath
        let loader = SequencedWorkspaceLoader([ [ loaded ]; [ loaded ] ])
        loader.Resume(0)

        let options =
            { oneShotDaemonOptions with
                RunMode = Daemon.RunMode.OneShot }

        use daemon =
            Daemon.createWithWorkspaceLoader nullChecker tmpDir options loader (fun projects ->
                projects
                |> List.map (fun project -> makeProjectOptions project.ProjectFileName [] []))

        use serverLifetime = new CancellationTokenSource()
        use requestLifetime = new CancellationTokenSource()
        let pipeName = $"scanf-{Guid.NewGuid():N}"
        let server = Async.StartAsTask(daemon.RunWithIpc(pipeName, serverLifetime))

        try
            waitUntil (fun () -> daemon.GetScanGeneration() > 0L) 5000
            let before = daemon.GetScanGeneration()
            File.AppendAllText(projectPath, "<!-- force rediscovery -->")

            let scan =
                Async.StartAsTask(daemon.ScanAll(), cancellationToken = requestLifetime.Token)

            test <@ loader.Entered(1).Wait(HangWait) @>
            requestLifetime.Cancel()
            loader.Resume(1)

            let failedScan =
                Assert.ThrowsAny<Exception>(fun () ->
                    scan.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult())

            test <@ failedScan.GetBaseException() :? OperationCanceledException @>
            // Registered after the failure: the receipt must survive this ordinary RPC race.
            let waiter = Async.StartAsTask(FsHotWatch.Ipc.IpcClient.waitForScan pipeName before)

            let observed =
                Assert.ThrowsAny<Exception>(fun () ->
                    waiter.WaitAsync(TimeSpan.FromSeconds 3.0).GetAwaiter().GetResult() |> ignore)

            test <@ not (observed :? TimeoutException) @>
            test <@ daemon.GetScanGeneration() = before @>
            // The same sequence `fshw check` sends: request a scan, then wait for it. The
            // wait belongs to the new request, never to the earlier failure.
            FsHotWatch.Ipc.IpcClient.scan pipeName |> Async.RunSynchronously |> ignore

            let recovered =
                FsHotWatch.Ipc.IpcClient.waitForScan pipeName before
                |> Async.StartAsTask
                |> fun pending -> pending.WaitAsync(TimeSpan.FromSeconds 3.0).GetAwaiter().GetResult()

            test <@ recovered.Contains("complete") @>
            test <@ daemon.GetScanGeneration() > before @>
        finally
            loader.Resume(1)
            serverLifetime.Cancel()

            try
                server.Wait(TimeSpan.FromSeconds 5.0) |> ignore
            with _ ->
                ())

[<Fact(Timeout = 60000)>]
let ``a scan's checks take their slots as bulk work`` () =
    withTempDir "daemon-scan-bulk" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Admitted.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Admitted.fs")
        File.WriteAllText(sourcePath, $"module Admitted\nlet scanAdmission = \"%O{Guid.NewGuid()}\"\n")

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = [ sourcePath ] }

        let loader = SequencedWorkspaceLoader([ [ loaded ] ])
        loader.Resume(0)
        // A fresh assets marker, so the deps guard does not restore the minimal project.
        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")
        let checker = sharedChecker.Value

        let fcsOptions =
            let options, _ =
                scriptProjectOptions (
                    checker,
                    sourcePath,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                )
                |> Async.RunSynchronously

            { options with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "this scan must not construct an ambient watcher")

        daemon.ScanAll() |> Async.RunSynchronously

        let status = daemon.Pipeline.Admission.Status()
        test <@ status.Bulk.Granted >= 1L @>
        test <@ status.Interactive.Granted = 0L @>)

[<Fact(Timeout = 90000)>]
let ``a scan publishes no more results than its bound while a plugin has not committed them`` () =
    // ADR-054 (c): three files, a bound of one, and a subscriber that holds the first
    // result it receives. The scan publishes that one, and waits for its place.
    withTempDir "daemon-scan-live-results" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Live.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")

        let sources =
            [ for i in 1..3 ->
                  let path = Path.Combine(srcDir, $"Live%d{i}.fs")
                  File.WriteAllText(path, $"module Live%d{i}\nlet value = \"%O{Guid.NewGuid()}\"\n")
                  path ]

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = sources }

        let loader = SequencedWorkspaceLoader([ [ loaded ] ])
        loader.Resume(0)
        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")
        let checker = sharedChecker.Value

        let fcsOptions =
            let options, _ =
                scriptProjectOptions (
                    checker,
                    sources.Head,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sources.Head))
                )
                |> Async.RunSynchronously

            { options with
                ProjectFileName = projectPath
                SourceFiles = Array.ofList sources }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot
                    LiveResultBound = 1 }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "this scan must not construct an ambient watcher")

        let gate =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let received = ref 0

        daemon.RegisterHandler
            { Name = PluginName.create "slow-consumer"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked _ ->
                            Interlocked.Increment(&received.contents) |> ignore
                            do! Async.AwaitTask gate.Task
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let scan = Async.StartAsTask(daemon.ScanAll())

        try
            waitUntil (fun () -> daemon.Host.LiveResults.Status().Queued >= 1) 60000
            waitUntil (fun () -> received.Value = 1) 10000

            let held = daemon.Host.LiveResults.Status()
            test <@ held.Bound = 1 && held.Live = 1 && held.Admitted = 1L @>
            test <@ not scan.IsCompleted @>
        finally
            gate.TrySetResult() |> ignore

        test <@ scan.Wait(TimeSpan.FromSeconds 60.0) @>
        waitUntil (fun () -> received.Value = 3) 10000
        waitUntil (fun () -> daemon.Host.LiveResults.Status().Live = 0) 10000

        let final = daemon.Host.LiveResults.Status()
        test <@ final.Peak = 1 && final.Admitted = 3L @>)

[<Fact(Timeout = 120000)>]
let ``a scan that answers from check records publishes every replay while a plugin still holds the first`` () =
    // AUTOMATION-1437: a replayed result holds no FCS objects, so ADR-054's bound has
    // nothing to bound. A restart's replay used to go at the pace of the slowest plugin's
    // fold: on a real repository it waited 6 s behind one plugin's unrelated work, then ran
    // in lockstep with each plugin's per-file cache replay. Here a bound of one and a
    // subscriber that never lets go of its first result: every replay is still published.
    withTempDir "daemon-scan-replays-unbounded" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Replay.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")

        let sources =
            [ for i in 1..3 ->
                  let path = Path.Combine(srcDir, $"Replay%d{i}.fs")
                  File.WriteAllText(path, $"module Replay%d{i}\nlet value = \"%O{Guid.NewGuid()}\"\n")
                  path ]

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = sources }

        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")
        let checker = sharedChecker.Value

        let fcsOptions =
            let options, _ =
                scriptProjectOptions (
                    checker,
                    sources.Head,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sources.Head))
                )
                |> Async.RunSynchronously

            { options with
                ProjectFileName = projectPath
                SourceFiles = Array.ofList sources }

        let daemonOver () =
            let loader = SequencedWorkspaceLoader([ [ loaded ] ])
            loader.Resume(0)

            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot
                    LiveResultBound = 1
                    CheckRecords = true }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "this scan must not construct an ambient watcher")

        // The first daemon checks every file and files its records.
        do
            use first = daemonOver ()
            first.ScanAll() |> Async.RunSynchronously

            test
                <@
                    first.Pipeline.CheckRecordsTally = Some
                        "0 check(s) replayed from check records, 3 FCS check(s) started, 0 demanded by a plugin"
                @>

        use daemon = daemonOver ()

        let gate =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let received = ref 0

        daemon.RegisterHandler
            { Name = PluginName.create "slow-consumer"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked _ ->
                            Interlocked.Increment(&received.contents) |> ignore
                            do! Async.AwaitTask gate.Task
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let scan = Async.StartAsTask(daemon.ScanAll())

        try
            waitUntil (fun () -> received.Value = 1) 60000
            // The scan finishes with its plugin still holding the first replay.
            test <@ scan.Wait(TimeSpan.FromSeconds 30.0) @>
            test <@ received.Value = 1 @>

            // Every answer was a replay. The subscriber caches nothing, so the framework
            // demands a live check for each replay it folds (ADR-059 §17); that is its
            // own work and not the scan's.
            test
                <@
                    daemon.Pipeline.CheckRecordsTally
                    |> Option.exists (fun tally ->
                        tally.StartsWith("3 check(s) replayed from check records", StringComparison.Ordinal))
                @>

            // No place under the bound was taken for a replay.
            test <@ daemon.Host.LiveResults.Status().Admitted = 0L @>
        finally
            gate.TrySetResult() |> ignore

        waitUntil (fun () -> received.Value = 3) 10000)

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(false, false)>]
[<InlineData(true, false)>]
[<InlineData(true, true)>]
let ``scan waits for discovery and re-scans when its captured model is invalidated``
    (hasSource: bool, rediscoverAfterCapture: bool)
    =
    withTempDir "daemon-scan-discovery-race" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Stable.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Stable.fs")
        let sources = if hasSource then [ sourcePath ] else []

        if hasSource then
            File.WriteAllText(sourcePath, "module Stable\nlet value = 1\n")

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = sources }

        let loader = SequencedWorkspaceLoader([ [ loaded ]; [ loaded ] ])
        loader.Resume(0)

        // The injected loader supplies evaluated compiler options; give the
        // independent deps guard its fresh assets marker so this race test does
        // not attempt a real restore of the deliberately minimal project.
        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")
        let checker = sharedChecker.Value

        let fcsOptions =
            if hasSource then
                let options, _ =
                    scriptProjectOptions (
                        checker,
                        sourcePath,
                        FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                    )
                    |> Async.RunSynchronously

                { options with
                    ProjectFileName = projectPath
                    SourceFiles = [| sourcePath |] }
            else
                makeProjectOptions projectPath [] []

        let options =
            { oneShotDaemonOptions with
                RunMode = Daemon.RunMode.OneShot }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                options
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "controlled discovery race must not construct an ambient watcher")

        // This test owns every discovery admission. Native filesystem history
        // must not add a third writer before the controlled concurrency begins.
        // Establish both a healthy registry and the scan's unchanged fingerprint.
        daemon.ScanAll() |> Async.RunSynchronously
        test <@ daemon.Pipeline.GetRegisteredProjects().Length = 1 @>

        // Every seal published from here on. A scan that recovers must stamp its
        // cohort with the model it actually checked, never the superseded one.
        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "race-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let originalProject = File.ReadAllBytes(projectPath)
        let originalWriteTime = File.GetLastWriteTimeUtc(projectPath)
        use preprocessorEntered = new Threading.ManualResetEventSlim(false)
        use preprocessorResume = new Threading.ManualResetEventSlim(false)
        let mutable rediscovery: System.Threading.Tasks.Task<unit> option = None
        let mutable scan: System.Threading.Tasks.Task<unit> option = None

        if rediscoverAfterCapture then
            daemon.RegisterPreprocessor(
                { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                    member _.Name = "capture-barrier"

                    member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                        let files = repoFiles |> List.map FsHotWatch.RepoFiles.path
                        preprocessorEntered.Set()
                        preprocessorResume.Wait()

                        Ok
                            { Modified = []
                              Considered = files.Length
                              Failures = []
                              Evidence = "capture barrier released" }

                    member _.Dispose() = () }
            )

        try
            if rediscoverAfterCapture then
                scan <- Some(Async.StartAsTask(daemon.ScanAll()))
                test <@ preprocessorEntered.Wait(HangWait) @>

            rediscovery <- Some(Async.StartAsTask(daemon.DiscoverAndRegisterProjects()))
            test <@ loader.Entered(1).Wait(HangWait) @>
            test <@ daemon.Pipeline.GetRegisteredProjects().IsEmpty @>

            if not rediscoverAfterCapture then
                scan <- Some(Async.StartAsTask(daemon.ScanAll()))

            let runningScan = scan.Value
            preprocessorResume.Set()

            let first =
                System.Threading.Tasks.Task
                    .WhenAny(runningScan, System.Threading.Tasks.Task.Delay(1000))
                    .GetAwaiter()
                    .GetResult()

            let completedWhileCleared = obj.ReferenceEquals(first, runningScan)
            loader.Resume(1)
            rediscovery.Value.GetAwaiter().GetResult()
            runningScan.GetAwaiter().GetResult()

            // A mid-scan rediscovery is a legitimate event, not a reason to abandon
            // the caller's scan. The refusal to publish stale results stands; the
            // recovery from it is to capture the model that replaced it and scan again.
            test
                <@
                    daemon.Host.WorkSnapshot.OperationFaults
                    |> List.forall (fun (name, _) -> name <> "scan")
                @>

            test <@ File.ReadAllBytes(projectPath) = originalProject @>
            test <@ File.GetLastWriteTimeUtc(projectPath) = originalWriteTime @>
            test <@ daemon.Pipeline.GetRegisteredProjects().Length = 1 @>
            // Neither shape completes while the model is cleared: one waits for the
            // attempt in flight before capturing, the other waits for it before
            // re-capturing. A scan that finished here would have published against a
            // model no plugin can still see.
            test <@ not completedWhileCleared @>

            // The whole point of the refusal, stated positively: the cohort the scan
            // sealed is stamped with the generation the rediscovery installed (2),
            // not the one it originally captured.
            Assert.True(
                SpinWait.SpinUntil((fun () -> not seals.IsEmpty), TimeSpan.FromSeconds 10.0),
                "the completed scan must seal its cohort"
            )

            let sealed' = seals.ToArray() |> Array.last
            test <@ sealed'.ModelGeneration = Some 2L @>

            let scans =
                FsHotWatch.ScanMetrics.readSeries (FsHotWatch.ScanMetrics.recordPath tmpDir)

            test <@ scans.Length = 2 @>

            for sample in scans do
                test <@ sample.FilesRegistered = sources.Length @>
                test <@ sample.FilesChecked = sources.Length @>
                test <@ sample.FilesUnchecked = 0 @>
        finally
            preprocessorResume.Set()
            loader.Resume(1)
            rediscovery |> Option.iter (fun running -> running.GetAwaiter().GetResult())

            scan |> Option.iter (fun running -> running.GetAwaiter().GetResult()))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``observing project content answers the next echo of the same bytes as unchanged`` () =
    withTempDir "content-observe-projects" (fun root ->
        let directory = Path.Combine(root, "src")
        Directory.CreateDirectory directory |> ignore
        let kept = Path.Combine(directory, "Kept.fsproj")
        let edited = Path.Combine(directory, "Edited.fsproj")
        File.WriteAllText(kept, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(edited, "<Project Sdk=\"Microsoft.NET.Sdk\" />")

        // Restore's output for those projects. A build rewrites it, the watcher admits
        // it at the project tier, so the tracker needs a prior for it exactly as much
        // as for the `.fsproj` beside it.
        let objDirectory = Path.Combine(directory, "obj")
        Directory.CreateDirectory objDirectory |> ignore
        let assets = Path.Combine(objDirectory, "project.assets.json")
        File.WriteAllText(assets, "{}")

        let tracker = FsHotWatch.ContentDedup.Tracker()

        // An UNSEEDED tracker calls both of them changed — correct for a file it has
        // no prior for, and the false positive that re-discovered a cold workspace.
        let unseeded = FsHotWatch.ContentDedup.Tracker()
        test <@ unseeded.HasContentChanged kept @>
        test <@ unseeded.HasContentChanged assets @>

        let observed = FsHotWatch.Daemon.observeProjectContent root [] tracker
        test <@ List.sort observed = List.sort [ kept; edited ] @>

        test <@ not (tracker.HasContentChanged kept) @>
        test <@ not (tracker.HasContentChanged edited) @>

        // Seeded even though it sits under `obj/`, which every exclude filter drops.
        test <@ not (tracker.HasContentChanged assets) @>

        // Content, not identity: a real edit is still a change.
        File.WriteAllText(edited, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>")
        test <@ tracker.HasContentChanged edited @>
        test <@ not (tracker.HasContentChanged kept) @>

        // And a restore that genuinely changes the package graph is still a change.
        File.WriteAllText(assets, "{\"version\": 3}")
        test <@ tracker.HasContentChanged assets @>

        // A project file an exclude pattern hides is not observed, so nothing about it
        // is claimed: it keeps the no-prior answer.
        let excluded = FsHotWatch.ContentDedup.Tracker()
        // It names no project, either: none was observed.
        test <@ List.isEmpty (FsHotWatch.Daemon.observeProjectContent root [ "src" ] excluded) @>
        test <@ excluded.HasContentChanged kept @>

        // The assets file is derived from the project that owns it, so an excluded
        // project takes its restore output out of scope with it rather than leaving a
        // seeded orphan behind.
        test <@ excluded.HasContentChanged assets @>)

/// The package graph a restore writes, as `project.assets.json` text. `restoredBy`
/// only varies the `project.restore` block, which records how the restore was invoked
/// and not what it resolved.
let private assetsJson (package: string) (restoredBy: string) =
    $"""{{"version":3,"targets":{{"net10.0":{{"%s{package}/1.0.0":{{}}}}}},"project":{{"restore":{{"projectPath":"%s{restoredBy}"}}}}}}"""

// A scan evaluates its project model, then waits for the build before type-checking.
// On a cold tree that build is the first restore: it writes `obj/project.assets.json`
// after the model was evaluated without it, so every package reference is missing
// from the captured options. Checking under that model reports "The namespace or
// module 'Xunit' is not defined" for code that compiles. No watcher runs here, so
// the scan alone must notice the restore; the preprocessor stands in for it because
// it runs after the capture and before the checks, exactly where the build does.
[<Theory(Timeout = 60000)>]
[<InlineData("absent-then-restored")>]
[<InlineData("graph-changed")>]
[<InlineData("untouched")>]
[<InlineData("restore-metadata-only")>]
let ``a scan re-evaluates a project whose restore changed its package graph after the model was loaded``
    (transition: string)
    =
    withTempDir "daemon-scan-restore-under-model" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Restored.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Restored.fs")
        File.WriteAllText(sourcePath, "module Restored\nlet value = 1\n")
        let assets = Path.Combine(srcDir, "obj", "project.assets.json")
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore

        let before, after, reEvaluates =
            match transition with
            | "absent-then-restored" -> None, Some(assetsJson "Xunit" "first"), true
            | "graph-changed" -> Some(assetsJson "Xunit" "first"), Some(assetsJson "Expecto" "first"), true
            | "untouched" -> Some(assetsJson "Xunit" "first"), None, false
            | "restore-metadata-only" -> Some(assetsJson "Xunit" "first"), Some(assetsJson "Xunit" "second"), false
            | other -> failwith $"unknown transition %s{other}"

        before |> Option.iter (fun text -> File.WriteAllText(assets, text))

        let loader =
            CountingWorkspaceLoader(
                [ { minimalLoadedProject projectPath with
                      SourceFiles = [ sourcePath ] } ]
            )

        let checker = sharedChecker.Value

        let fcsOptions =
            let options, _ =
                scriptProjectOptions (
                    checker,
                    sourcePath,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                )
                |> Async.RunSynchronously

            { options with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "the scan must notice the restore without a watcher")

        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "seal-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let restored = ref false

        daemon.RegisterPreprocessor(
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "restore"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                    let files = repoFiles |> List.map FsHotWatch.RepoFiles.path
                    // Once: a re-captured attempt runs the preprocessors again, and a
                    // restore of an unchanged project writes nothing new.
                    if not restored.Value then
                        restored.Value <- true
                        after |> Option.iter (fun text -> File.WriteAllText(assets, text))

                    Ok
                        { Modified = []
                          Considered = files.Length
                          Failures = []
                          Evidence = "restore stand-in" }

                member _.Dispose() = () }
        )

        daemon.ScanAll() |> Async.RunSynchronously

        test <@ restored.Value @>

        test
            <@
                daemon.Host.WorkSnapshot.OperationFaults
                |> List.forall (fun (name, _) -> name <> "scan")
            @>

        Assert.True(
            SpinWait.SpinUntil((fun () -> not seals.IsEmpty), TimeSpan.FromSeconds 10.0),
            "the scan must seal its cohort"
        )

        // The sealed cohort was checked under the model evaluated AFTER the restore
        // when the restore changed the package graph, and under the only model there
        // was when it did not.
        let expectedLoads = if reEvaluates then 2 else 1
        test <@ loader.Loads = expectedLoads @>
        test <@ (seals.ToArray() |> Array.last).ModelGeneration = Some(int64 expectedLoads) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a project input a re-discovery already loaded is not re-evaluated again`` () =
    // A cohort admits a project change once and keeps that answer across its retries and,
    // owed, across a later request. A re-discovery that ran in between has applied it.
    withTempDir "daemon-absorbed-input" (fun root ->
        let directory = Path.Combine(root, "src", "App")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "App.fsproj")
        let source = Path.Combine(directory, "App.fs")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(source, "module App\nlet value = 1\n")

        let tracker = FsHotWatch.ContentDedup.Tracker()
        FsHotWatch.Daemon.observeProjectContent root [] tracker |> ignore

        // A checkout: nothing has loaded the new bytes yet.
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>")
        File.WriteAllText(source, "module App\nlet value = 2\n")
        test <@ not (FsHotWatch.Daemon.absorbedByDiscovery tracker project) @>

        // A re-discovery loads them: the project change is applied. A source edit is never
        // absorbed by a discovery, which does not check files.
        FsHotWatch.Daemon.observeProjectContent root [] tracker |> ignore
        test <@ FsHotWatch.Daemon.absorbedByDiscovery tracker project @>
        test <@ not (FsHotWatch.Daemon.absorbedByDiscovery tracker source) @>

        // A write after that re-discovery is pending again.
        File.WriteAllText(
            project,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><X>1</X></PropertyGroup></Project>"
        )

        test <@ not (FsHotWatch.Daemon.absorbedByDiscovery tracker project) @>

        // A project file that is gone, or was never observed, was not loaded from anything.
        File.Delete project
        test <@ not (tracker.ObservedAsCurrent project) @>
        test <@ not (tracker.ObservedAsCurrent(Path.Combine(root, "never-observed.fsproj"))) @>)

// A project the loader registers from OUTSIDE the discovery roots — a project
// reference under `packages/`, say — has an assets file no pre-load observation
// read. Answering "changed" for it on every scan re-discovered the workspace
// before each attempt, the rediscovery again recorded nothing for it, and the scan
// gave up after its attempt limit with SCAN MODEL KEPT CHANGING: no check could
// ever complete. Its bytes never changed. The same bytes must never re-discover
// twice, and a model reloaded from them is the one the scan checks.
[<Fact(Timeout = 60000)>]
let ``a scan converges on a project outside the discovery roots whose restore never changes`` () =
    withTempDir "daemon-scan-outside-roots" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Inside.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Inside.fs")
        File.WriteAllText(sourcePath, "module Inside\nlet value = 1\n")
        // Restored too. A project with no assets file fails the deps-freshness gate,
        // which then runs a real `dotnet restore`: an external process whose time is
        // the machine's, not this test's, and which has nothing to do with convergence.
        let insideAssets = Path.Combine(srcDir, "obj", "project.assets.json")
        Directory.CreateDirectory(Path.GetDirectoryName insideAssets) |> ignore
        File.WriteAllText(insideAssets, assetsJson "Xunit" "inside")

        let outsideDir = Path.Combine(tmpDir, "packages", "analyzers", "Outside")
        Directory.CreateDirectory(Path.Combine(outsideDir, "obj")) |> ignore
        let outsidePath = Path.Combine(outsideDir, "Outside.fsproj")
        File.WriteAllText(outsidePath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let outsideSource = Path.Combine(outsideDir, "Outside.fs")
        File.WriteAllText(outsideSource, "module Outside\nlet value = 1\n")
        File.WriteAllText(Path.Combine(outsideDir, "obj", "project.assets.json"), assetsJson "Xunit" "first")

        let loader =
            CountingWorkspaceLoader(
                [ { minimalLoadedProject projectPath with
                      SourceFiles = [ sourcePath ] }
                  { minimalLoadedProject outsidePath with
                      SourceFiles = [ outsideSource ] } ]
            )

        let checker = sharedChecker.Value

        let optionsFor (project: string) (source: string) =
            let options, _ =
                scriptProjectOptions (
                    checker,
                    source,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(source))
                )
                |> Async.RunSynchronously

            { options with
                ProjectFileName = project
                SourceFiles = [| source |] }

        let inside = optionsFor projectPath sourcePath
        let outside = optionsFor outsidePath outsideSource

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects ->
                    projects
                    |> List.map (fun p -> if p.ProjectFileName = outsidePath then outside else inside))
                (fun _ _ _ _ _ -> failwith "no watcher runs here")

        daemon.ScanAll() |> Async.RunSynchronously
        daemon.ScanAll() |> Async.RunSynchronously

        test
            <@
                daemon.Host.WorkSnapshot.OperationFaults
                |> List.forall (fun (name, _) -> name <> "scan")
            @>

        // The initial discovery, and at most one more to learn the outside project's
        // bytes; never one per attempt, and never again for bytes already learned.
        test <@ loader.Loads <= 2 @>
        // No restore ran: one would have rewritten these bytes.
        test <@ File.ReadAllText insideAssets = assetsJson "Xunit" "inside" @>)

/// A workspace like the one above: `src/Inside.fsproj`, and `packages/analyzers/Outside`
/// outside the discovery roots, both restored. `onLoad` is the loader's.
type private OutsideRootsWorkspace =
    { Root: string
      OutsideAssets: string
      Loader: CountingWorkspaceLoader
      MapOptions: Types.ProjectOptions list -> FSharp.Compiler.CodeAnalysis.FSharpProjectOptions list }

let private outsideRootsWorkspace (tmpDir: string) (onLoad: string -> int -> unit) : OutsideRootsWorkspace =
    let srcDir = Path.Combine(tmpDir, "src")
    Directory.CreateDirectory(Path.Combine(srcDir, "obj")) |> ignore
    let projectPath = Path.Combine(srcDir, "Inside.fsproj")
    File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
    let sourcePath = Path.Combine(srcDir, "Inside.fs")
    File.WriteAllText(sourcePath, "module Inside\nlet value = 1\n")
    File.WriteAllText(Path.Combine(srcDir, "obj", "project.assets.json"), assetsJson "Xunit" "inside")

    let outsideDir = Path.Combine(tmpDir, "packages", "analyzers", "Outside")
    Directory.CreateDirectory(Path.Combine(outsideDir, "obj")) |> ignore
    let outsidePath = Path.Combine(outsideDir, "Outside.fsproj")
    File.WriteAllText(outsidePath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
    let outsideSource = Path.Combine(outsideDir, "Outside.fs")
    File.WriteAllText(outsideSource, "module Outside\nlet value = 1\n")
    let outsideAssets = Path.Combine(outsideDir, "obj", "project.assets.json")
    File.WriteAllText(outsideAssets, assetsJson "Xunit" "first")
    // Restored long before this daemon started, as a cold start finds a warm tree: after
    // its project file was last written, so the deps-freshness gate reads it as current.
    File.SetLastWriteTimeUtc(outsidePath, DateTime.UtcNow.AddHours -2.0)
    File.SetLastWriteTimeUtc(outsideAssets, DateTime.UtcNow.AddHours -1.0)

    let checker = sharedChecker.Value

    let optionsFor (project: string) (source: string) =
        let options, _ =
            scriptProjectOptions (checker, source, FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(source)))
            |> Async.RunSynchronously

        { options with
            ProjectFileName = project
            SourceFiles = [| source |] }

    let inside = optionsFor projectPath sourcePath
    let outside = optionsFor outsidePath outsideSource

    { Root = tmpDir
      OutsideAssets = outsideAssets
      Loader =
        CountingWorkspaceLoader(
            [ { minimalLoadedProject projectPath with
                  SourceFiles = [ sourcePath ] }
              { minimalLoadedProject outsidePath with
                  SourceFiles = [ outsideSource ] } ],
            onLoad outsideAssets
        )
      MapOptions =
        fun projects ->
            projects
            |> List.map (fun p -> if p.ProjectFileName = outsidePath then outside else inside) }

let private scanOnceCold (workspace: OutsideRootsWorkspace) =
    use daemon =
        Daemon.createWithWorkspaceLoaderAndWatcher
            sharedChecker.Value
            workspace.Root
            { oneShotDaemonOptions with
                RunMode = Daemon.RunMode.OneShot }
            workspace.Loader
            workspace.MapOptions
            (fun _ _ _ _ _ -> failwith "no watcher runs here")

    daemon.ScanAll() |> Async.RunSynchronously

    test
        <@
            daemon.Host.WorkSnapshot.OperationFaults
            |> List.forall (fun (name, _) -> name <> "scan")
        @>

// A COLD daemon has no previous model to name a project the loader reaches outside the
// discovery roots, so nothing observed its assets file before the first scan asked about
// it. Bytes restored long before the daemon started are the bytes the loader read: the
// first scan must check the model it loaded, not replace it once and check the tree twice.
[<Fact(Timeout = 60000)>]
let ``a cold scan replaces no model for an outside-the-roots project whose restore predates it`` () =
    withTempDir "daemon-cold-outside-roots" (fun tmpDir ->
        let workspace = outsideRootsWorkspace tmpDir (fun _ _ -> ())

        scanOnceCold workspace

        test <@ workspace.Loader.Loads = 1 @>

        // Each file started once: no replaced model's checks to cancel and start again.
        let scans =
            FsHotWatch.ScanMetrics.readSeries (FsHotWatch.ScanMetrics.recordPath tmpDir)

        test <@ scans |> List.map (fun s -> s.FilesChecked, s.CheckStarts) = [ 2, 2L ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``after a discovery only assets written before it began are taken as read by it`` () =
    withTempDir "daemon-observe-unread-assets" (fun root ->
        let restored name =
            let directory = Path.Combine(root, "packages", name)
            Directory.CreateDirectory(Path.Combine(directory, "obj")) |> ignore
            Path.Combine(directory, $"%s{name}.fsproj"), Path.Combine(directory, "obj", "project.assets.json")

        let startedAt = DateTime.UtcNow
        let old, oldAssets = restored "Old"
        let fresh, freshAssets = restored "Fresh"
        let preRead, preReadAssets = restored "PreRead"
        let unrestored, _ = restored "Unrestored"

        for assets in [ oldAssets; freshAssets; preReadAssets ] do
            File.WriteAllText(assets, assetsJson "Xunit" "first")

        File.SetLastWriteTimeUtc(oldAssets, startedAt.AddHours -1.0)
        File.SetLastWriteTimeUtc(preReadAssets, startedAt.AddHours -1.0)
        // `freshAssets` keeps a write time after `startedAt`: a restore during the discovery.

        let tracker = FsHotWatch.ContentDedup.Tracker()
        let registered = [ old; fresh; preRead; unrestored ]

        FsHotWatch.Daemon.observeAssetsReadUnobserved tracker (Set.ofList [ preRead ]) startedAt registered

        // Old is taken as read; Fresh may not have been, so it still reports a change;
        // PreRead is the pre-load observation's to record, not this one's; Unrestored
        // has nothing to read.
        test <@ FsHotWatch.Daemon.restoredSinceDiscovery tracker registered = [ fresh; preRead ] @>
        // And the watcher's echo of Old's bytes is answered "unchanged".
        test <@ not (tracker.HasContentChanged oldAssets) @>)

// The safety property the cold-start observation must keep: an assets file written after
// the discovery began may hold bytes the loader never read, so it still replaces the model.
[<Fact(Timeout = 60000)>]
let ``a cold scan still replaces the model when an outside-the-roots restore lands during discovery`` () =
    withTempDir "daemon-cold-outside-roots-restored" (fun tmpDir ->
        let workspace =
            outsideRootsWorkspace tmpDir (fun outsideAssets load ->
                if load = 1 then
                    File.WriteAllText(outsideAssets, assetsJson "Expecto" "first"))

        scanOnceCold workspace

        test <@ workspace.Loader.Loads = 2 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``restore output is stale under a model when it appeared, changed or vanished since discovery read it`` () =
    withTempDir "daemon-restored-since-discovery" (fun root ->
        let directory = Path.Combine(root, "src", "App")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "App.fsproj")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let assets = Path.Combine(directory, "obj", "project.assets.json")
        let tracker = FsHotWatch.ContentDedup.Tracker()

        let stale () =
            FsHotWatch.Daemon.restoredSinceDiscovery tracker [ project ]

        // Never restored, and still not: the model was loaded from what is there.
        FsHotWatch.Daemon.observeProjectContent root [] tracker |> ignore
        test <@ List.isEmpty (stale ()) @>

        // The first restore, after the model was loaded without it.
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{\"targets\":{}}")
        test <@ stale () = [ project ] @>

        FsHotWatch.Daemon.observeProjectContent root [] tracker |> ignore
        test <@ List.isEmpty (stale ()) @>

        File.WriteAllText(assets, "{\"targets\":{\"net10.0\":{}}}")
        test <@ stale () = [ project ] @>

        FsHotWatch.Daemon.observeProjectContent root [] tracker |> ignore
        File.Delete assets
        test <@ stale () = [ project ] @>)

[<Fact(Timeout = 60000)>]
let ``a scan does not re-discover a project change a change batch already re-discovered`` () =
    // Production #5: a checkout's project changes were re-discovered by their change batch;
    // sixteen minutes later the next confirm's scan compared the project files against the
    // stamps IT had last seen, before the checkout, and re-discovered the same bytes again,
    // replacing the model mid-run.
    withTempDir "daemon-scan-stale-fingerprint" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Stamp.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")

        let loader = CountingWorkspaceLoader([ minimalLoadedProject projectPath ])
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                nullChecker
                tmpDir
                watchingDaemonOptions
                loader
                (fun _ -> [])
                watcher

        daemon.ScanAll() |> Async.RunSynchronously
        test <@ loader.Loads = 1 @>

        // The checkout: a real project change, re-discovered by its change batch.
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>")
        File.SetLastWriteTimeUtc(projectPath, DateTime.UtcNow.AddMinutes 1.0)
        (callback.Value |> Option.get) (ProjectChanged [ projectPath ])

        Assert.True(
            SpinWait.SpinUntil((fun () -> loader.Loads = 2), TimeSpan.FromSeconds 20.0),
            "the change batch must re-discover the project change"
        )

        // The next confirm's scan: nothing has changed since that re-discovery.
        daemon.ScanAll() |> Async.RunSynchronously
        test <@ loader.Loads = 2 @>

        // Positive control: a project write after it still re-discovers.
        File.WriteAllText(
            projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><X>1</X></PropertyGroup></Project>"
        )

        File.SetLastWriteTimeUtc(projectPath, DateTime.UtcNow.AddMinutes 2.0)
        daemon.ScanAll() |> Async.RunSynchronously
        test <@ loader.Loads = 3 @>)

[<Fact(Timeout = 60000)>]
let ``a cold daemon admits no change from a must-scan of files written before its stream started`` () =
    // Production: seconds after a cold scan, a build's obj/bin writes made FSEvents
    // coalesce into a must-scan of the root, and the daemon logged "Checking 2240 files
    // after change — 2238 changed" though no source had been written.
    withTempDir "daemon-coalesced-cold" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Cold.fsproj")
        let sourcePath = Path.Combine(srcDir, "Cold.fs")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(sourcePath, "module Cold")

        for path in [ projectPath; sourcePath ] do
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours -1.0)

        let loader = CountingWorkspaceLoader([ minimalLoadedProject projectPath ])
        let coalesced = ref None
        let admitted = Collections.Concurrent.ConcurrentQueue<FileChangeKind>()

        let native: FsHotWatch.Watcher.FileWatcher.NativeStreamFactory =
            fun _ _ _ onCoalesced _ ->
                coalesced.Value <- Some onCoalesced

                { new IDisposable with
                    member _.Dispose() = () }

        // The repository host's production factory, over a native stream driven by hand.
        let pool =
            SharedWatchPool.WatchPool(native, (fun _ _ _ _ -> failwith "the native stream was expected to start"))

        let poolFactory = pool.WatcherFactoryFor(tmpDir, true)

        let watcher: Daemon.WatcherFactory =
            fun root onChange isMacOS patterns latency ->
                poolFactory
                    root
                    (fun change ->
                        admitted.Enqueue change
                        onChange change)
                    isMacOS
                    patterns
                    latency

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                nullChecker
                tmpDir
                watchingDaemonOptions
                loader
                (fun _ -> [])
                watcher

        daemon.ScanAll() |> Async.RunSynchronously
        test <@ loader.Loads = 1 @>

        let rescan = coalesced.Value |> Option.get
        rescan tmpDir
        test <@ Seq.isEmpty admitted @>
        test <@ loader.Loads = 1 @>

        // Positive control: a source written after the stream started is admitted.
        File.WriteAllText(sourcePath, "module Cold\nlet x = 1")
        rescan tmpDir
        test <@ List.ofSeq admitted = [ SourceChanged [ sourcePath ] ] @>)

[<Fact(Timeout = 60000)>]
let ``a project change whose admission outlives the watcher's bound is still applied`` () =
    // Production: under heavy GC pressure the daemon's store writer took longer than the
    // watcher's 5 s admission bound, and five restore writes logged "change not admitted
    // ... gave up after 00:00:05". A refused project change that is lost leaves the model
    // stale until some later re-discovery notices, which can be the next confirm's, mid-run.
    withTempDir "daemon-late-admission" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Late.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")

        let loader = CountingWorkspaceLoader([ minimalLoadedProject projectPath ])
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                nullChecker
                tmpDir
                watchingDaemonOptions
                loader
                (fun _ -> [])
                watcher

        daemon.ScanAll() |> Async.RunSynchronously
        test <@ loader.Loads = 1 @>
        let deliver = callback.Value |> Option.get

        // A real project change.
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>")

        // Hold the store's writer past the admission bound.
        let blocker =
            daemon.Host.WorkStore.Register(
                "held writer",
                (),
                fun () -> FsHotWatch.PluginWorkOwner.RowStatus.ofWork false 0L None
            )

        use entered = new ManualResetEventSlim(false)
        use release = new ManualResetEventSlim(false)

        let held =
            daemon.Host.WorkStore.ChangeAsync(
                blocker,
                fun _ () ->
                    entered.Set()
                    release.Wait(TimeSpan.FromSeconds 20.0) |> ignore
                    (), ()
            )

        let lines = System.Collections.Concurrent.ConcurrentQueue<string>()

        try
            test <@ entered.Wait(HangWait) @>

            do
                use _sink =
                    FsHotWatch.Logging.installSink
                        { Write = lines.Enqueue
                          Level = FsHotWatch.Logging.LogLevel.Warning
                          File = None }

                deliver (ProjectChanged [ projectPath ])

            // Positive control: the watcher did give up waiting.
            test <@ lines |> Seq.exists (fun line -> line.Contains "change admission still pending") @>
        finally
            release.Set()
            held.GetAwaiter().GetResult()

        // The refused change is applied once the writer frees: the model is re-discovered.
        Assert.True(
            SpinWait.SpinUntil((fun () -> loader.Loads >= 2), TimeSpan.FromSeconds 20.0),
            "a project change refused at admission was never applied"
        ))

[<Fact(Timeout = 60000)>]
let ``a cold daemon does not re-discover on a watcher echo of an unchanged project file`` () =
    withTempDir "daemon-cold-project-echo" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Echo.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Echo.fs")
        File.WriteAllText(sourcePath, "module Echo\nlet value = 1\n")

        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = [ sourcePath ] }

        let loader = CountingWorkspaceLoader([ loaded ])
        let checker = sharedChecker.Value

        let fcsOptions =
            let scriptOptions, _ =
                scriptProjectOptions (
                    checker,
                    sourcePath,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                )
                |> Async.RunSynchronously

            { scriptOptions with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                watchingDaemonOptions
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                watcher

        // IN-SESSION cohorts only. The cold scan seals too, and counting that one would
        // let every wait below return before the watcher's batch had even been admitted.
        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "echo-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch ->
                            match batch.Trigger with
                            | InSessionBatch _ -> seals.Enqueue batch
                            | BootScan -> ()
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        // The cold scan — the daemon's first and only evaluation of this workspace.
        daemon.ScanAll() |> Async.RunSynchronously
        test <@ loader.Loads = 1 @>
        let deliver = callback.Value |> Option.get

        // The echo a cold `check` provokes on itself: the watcher reports the project
        // file, whose bytes are exactly the ones discovery has just read. The source
        // change behind it is genuinely new, so its cohort seals — and the queue is
        // FIFO, so that seal proves the project echo has already been dealt with.
        deliver (ProjectChanged [ projectPath ])
        deliver (SourceChanged [ sourcePath ])

        Assert.True(
            SpinWait.SpinUntil((fun () -> not seals.IsEmpty), TimeSpan.FromSeconds 20.0),
            "the source change must produce a sealed cohort"
        )

        test <@ loader.Loads = 1 @>

        // The same echo for restore's OUTPUT. `dotnet build` rewrites every project's
        // assets file, so of the paths the project tier admits this is the one a cold
        // `check` is guaranteed to provoke against itself — and it arrives while the
        // scan that triggered the build is still waiting for it to finish.
        File.WriteAllText(sourcePath, "module Echo\nlet value = 2\n")
        deliver (ProjectChanged [ Path.Combine(objDir, "project.assets.json") ])
        deliver (SourceChanged [ sourcePath ])

        Assert.True(
            SpinWait.SpinUntil((fun () -> seals.Count >= 2), TimeSpan.FromSeconds 20.0),
            "the second source change must produce a sealed cohort"
        )

        test <@ loader.Loads = 1 @>

        // And the suppression is about CONTENT, not about project files: the same path
        // with different bytes still re-discovers.
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>")
        deliver (ProjectChanged [ projectPath ])

        Assert.True(
            SpinWait.SpinUntil((fun () -> loader.Loads > 1), TimeSpan.FromSeconds 20.0),
            "a project file whose content really changed must re-discover"
        )

        test <@ loader.Loads = 2 @>)

// AUTOMATION-989: FSEvents reports real paths. A daemon whose root is spelled through a
// symbolic link (a macOS temp dir: `/var` is `/private/var`) seeded its project-content
// tracker under the root's own spelling, so the first echo of every project file was a
// first sighting under a different key, answered "changed", and re-discovered the
// workspace for bytes the model already held.
[<Fact(Timeout = 60000)>]
let ``a daemon under a symlinked root does not re-discover on a real-path echo of an unchanged project file`` () =
    withTempDir "daemon-symlinked-root-echo" (fun tmpDir ->
        let realRoot = Path.Combine(tmpDir, "real")
        let linkedRoot = Path.Combine(tmpDir, "linked")
        Directory.CreateDirectory(Path.Combine(realRoot, "src")) |> ignore
        Directory.CreateSymbolicLink(linkedRoot, realRoot) |> ignore

        // The daemon and its loader spell every path through the link, as a root
        // configured under `/var` does; the watcher reports the same files under the target.
        let projectPath = Path.Combine(linkedRoot, "src", "Echo.fsproj")
        let sourcePath = Path.Combine(linkedRoot, "src", "Echo.fs")
        let realProjectPath = CommandPreprocessor.realPathOf projectPath
        let realSourcePath = CommandPreprocessor.realPathOf sourcePath
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(sourcePath, "module Echo\nlet value = 1\n")
        let objDir = Path.Combine(linkedRoot, "src", "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = [ sourcePath ] }

        let loader = CountingWorkspaceLoader([ loaded ])
        let checker = sharedChecker.Value

        let fcsOptions =
            let scriptOptions, _ =
                scriptProjectOptions (
                    checker,
                    sourcePath,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                )
                |> Async.RunSynchronously

            { scriptOptions with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                linkedRoot
                watchingDaemonOptions
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                watcher

        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "symlink-echo-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch ->
                            match batch.Trigger with
                            | InSessionBatch _ -> seals.Enqueue batch
                            | BootScan -> ()
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        daemon.ScanAll() |> Async.RunSynchronously
        test <@ loader.Loads = 1 @>
        let deliver = callback.Value |> Option.get

        // The echo, under the real path, then a genuine source edit (also under the real
        // path). The queue is FIFO, so the source cohort's seal proves the project echo
        // has already been dealt with.
        File.WriteAllText(sourcePath, "module Echo\nlet value = 2\n")
        deliver (ProjectChanged [ realProjectPath ])
        deliver (SourceChanged [ realSourcePath ])

        Assert.True(
            SpinWait.SpinUntil((fun () -> not seals.IsEmpty), TimeSpan.FromSeconds 20.0),
            "the source change must produce a sealed cohort"
        )

        test <@ loader.Loads = 1 @>

        // Positive control: a real project edit, reported under the real path, re-discovers.
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>")
        deliver (ProjectChanged [ realProjectPath ])

        Assert.True(
            SpinWait.SpinUntil((fun () -> loader.Loads > 1), TimeSpan.FromSeconds 20.0),
            "a project file whose content really changed must re-discover"
        )

        test <@ loader.Loads = 2 @>)

[<Fact>]
let ``watcher paths under the real root are respelled under the configured root, and nothing else is`` () =
    let respell = Daemon.respellUnderRoot "/var/r" "/private/var/r/"

    test <@ respell (SourceChanged [ "/private/var/r/a.fs" ]) = SourceChanged [ "/var/r/a.fs" ] @>
    test <@ respell (ProjectChanged [ "/private/var/r/p.fsproj" ]) = ProjectChanged [ "/var/r/p.fsproj" ] @>
    // A path-segment boundary, not a string prefix; a path outside the root is kept.
    test
        <@
            respell (SourceChanged [ "/private/var/rx/a.fs"; "/elsewhere/b.fs" ]) = SourceChanged
                [ "/private/var/rx/a.fs"; "/elsewhere/b.fs" ]
        @>

    test <@ respell SolutionChanged = SolutionChanged @>
    // An unlinked root is its own spelling: nothing is rewritten.
    test <@ Daemon.respellUnderRoot "/r" "/r" (SourceChanged [ "/r/a.fs" ]) = SourceChanged [ "/r/a.fs" ] @>
    // A root that cannot be canonicalized is used as given.
    test <@ Daemon.watcherSpellingOf "/no/such/fshw-root" = "/no/such/fshw-root" @>

/// A one-project daemon whose project lists `sources` (relative to its directory; none of
/// them is written to disk), its project file edited once after the cold scan. Asserts the
/// change batch that re-discovers it seals the new model, and returns that seal.
let private sealOfModelReplacingBatch (name: string) (sources: string list) : BatchChecked =
    withTempDir name (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Empty.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePaths = sources |> List.map (fun source -> Path.Combine(srcDir, source))

        let loader =
            CountingWorkspaceLoader(
                [ { minimalLoadedProject projectPath with
                      SourceFiles = sourcePaths } ]
            )

        let checker = sharedChecker.Value

        let fcsOptions =
            let scriptPath = Path.Combine(srcDir, "Probe.fsx")

            let scriptOptions, _ =
                scriptProjectOptions (checker, scriptPath, FSharp.Compiler.Text.SourceText.ofString "")
                |> Async.RunSynchronously

            { scriptOptions with
                ProjectFileName = projectPath
                SourceFiles = Array.ofList sourcePaths }

        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                watchingDaemonOptions
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                watcher

        let bootSeals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()
        let batchSeals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "seal-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch ->
                            match batch.Trigger with
                            | InSessionBatch _ -> batchSeals.Enqueue batch
                            | BootScan -> bootSeals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        daemon.ScanAll() |> Async.RunSynchronously

        Assert.True(
            SpinWait.SpinUntil((fun () -> not bootSeals.IsEmpty), TimeSpan.FromSeconds 20.0),
            "the cold scan must seal its empty cohort"
        )

        let bootModel = (bootSeals.ToArray() |> Array.head).ModelGeneration
        test <@ bootModel.IsSome @>

        // A real edit of the project file: new bytes, so the batch re-discovers and the
        // model moves to a new generation — which still has no checkable files.
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>")
        let deliver = callback.Value |> Option.get
        deliver (ProjectChanged [ projectPath ])

        Assert.True(
            SpinWait.SpinUntil((fun () -> not batchSeals.IsEmpty), TimeSpan.FromSeconds 20.0),
            "a batch that replaced the model must seal the new model, even with nothing to check"
        )

        test <@ loader.Loads = 2 @>
        let seal = batchSeals.ToArray() |> Array.head
        test <@ seal.ModelGeneration.IsSome && seal.ModelGeneration > bootModel @>
        seal)

[<Fact(Timeout = 60000)>]
let ``a project change that replaces the model seals the new model even with no checkable files`` () =
    // The cold scan seals an EMPTY cohort, because "every checkable file of this model has
    // been dealt with" is an answer a model with no checkable files has too. A change batch
    // that re-discovers the project replaces that model with a new generation — and the new
    // one is owed the same answer. Unsealed, an analysis-only daemon never earns a receipt
    // for it and its check can never be green.
    let seal = sealOfModelReplacingBatch "daemon-empty-model-change" []
    test <@ seal.Files.IsEmpty @>

[<Fact(Timeout = 60000)>]
let ``a project change that replaces the model seals the new model even when no check completes`` () =
    // AUTOMATION-1393. The model change retires the previous seal, and the new model has a
    // checkable file whose check returns nothing (here: it is not on disk). The batch then
    // dispatched no result, and it skipped its seal, so the new model had none. A daemon
    // that runs tests grades its test evidence through the seal, and with none it graded
    // the run ungated: the file no analysis covered refused nothing. Sealed, the seal names
    // that file as a refusal.
    let seal =
        sealOfModelReplacingBatch "daemon-unchecked-model-change" [ "Missing.fs" ]

    test <@ seal.Files.IsEmpty @>

[<Fact(Timeout = 60000)>]
let ``a run-once scan reports its progress while it runs, as a daemon-backed check does`` () =
    // AUTOMATION-1395. `check` against a daemon prints the scan's progress line every
    // interval; `check --run-once` printed nothing until its scan was over. The discovery
    // here holds until a progress line has been reported (or 10s), so without the report
    // the run is slow and the assertion below fails.
    withTempDir "daemon-run-once-heartbeat" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Empty.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        use reported = new ManualResetEventSlim(false)

        let loader =
            CountingWorkspaceLoader(
                [ minimalLoadedProject projectPath ],
                fun _ -> reported.Wait(TimeSpan.FromSeconds 10.0) |> ignore
            )

        let checker = sharedChecker.Value

        let fcsOptions =
            let scriptOptions, _ =
                scriptProjectOptions (
                    checker,
                    Path.Combine(srcDir, "Probe.fsx"),
                    FSharp.Compiler.Text.SourceText.ofString ""
                )
                |> Async.RunSynchronously

            { scriptOptions with
                ProjectFileName = projectPath
                SourceFiles = [||] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "a run-once daemon watches nothing")

        let emitted = System.Collections.Concurrent.ConcurrentQueue<string>()

        let emit line =
            emitted.Enqueue line
            reported.Set()

        FsHotWatch.Cli.ScanHeartbeat.runOnceReporting (TimeSpan.FromMilliseconds 20.0) emit daemon
        |> ignore

        test <@ reported.IsSet @>

        test
            <@
                emitted
                |> Seq.forall (fun line -> line.StartsWith("scanning:", StringComparison.Ordinal))
            @>)

/// Two independent projects, `Changed` and `Untouched`, under an analysis-only TestPrune
/// daemon (no test configs, so the plugin mints analysis evidence). `Start` takes the
/// Untouched project's extra defines, read at every re-discovery, so a test can change
/// that project's options.
type private AnalysisOnlyFixture =
    { Root: string
      ChangedProject: string
      ChangedSource: string
      UntouchedSource: string
      Loader: CountingWorkspaceLoader
      Start: (unit -> string list) -> Daemon.Daemon * (FileChangeKind -> unit) * (unit -> int) }

let private withAnalysisOnlyFixture (name: string) (body: AnalysisOnlyFixture -> unit) =
    withTempDir name (fun tmpDir ->
        let project name =
            let dir = Path.Combine(tmpDir, "src", name)
            Directory.CreateDirectory(dir) |> ignore
            let projectPath = Path.Combine(dir, name + ".fsproj")
            File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
            let sourcePath = Path.Combine(dir, name + ".fs")
            File.WriteAllText(sourcePath, $"module %s{name}\nlet value = 1\n")
            projectPath, sourcePath

        let changedProject, changedSource = project "Changed"
        let untouchedProject, untouchedSource = project "Untouched"
        let checker = sharedChecker.Value

        let fcsOptionsFor (projectPath: string) (sourcePath: string) =
            let scriptOptions, _ =
                scriptProjectOptions (
                    checker,
                    sourcePath,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                )
                |> Async.RunSynchronously

            { scriptOptions with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        let optionsByProject =
            Map.ofList
                [ changedProject, fcsOptionsFor changedProject changedSource
                  untouchedProject, fcsOptionsFor untouchedProject untouchedSource ]

        let loader =
            CountingWorkspaceLoader(
                [ { minimalLoadedProject changedProject with
                      SourceFiles = [ changedSource ] }
                  { minimalLoadedProject untouchedProject with
                      SourceFiles = [ untouchedSource ] } ]
            )

        let start (untouchedDefines: unit -> string list) =
            let callback = ref None

            let watcher: Daemon.WatcherFactory =
                fun _ onChange _ _ _ ->
                    callback.Value <- Some onChange

                    { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                      Disposables = [] }

            let mapOptions (projects: Types.ProjectOptions list) =
                projects
                |> List.map (fun p ->
                    let options = optionsByProject[p.ProjectFileName]

                    if p.ProjectFileName = untouchedProject then
                        { options with
                            OtherOptions =
                                Array.append
                                    options.OtherOptions
                                    (untouchedDefines () |> List.map (sprintf "--define:%s") |> Array.ofList) }
                    else
                        options)

            let daemon =
                Daemon.createWithWorkspaceLoaderAndWatcher
                    checker
                    tmpDir
                    watchingDaemonOptions
                    loader
                    mapOptions
                    watcher

            let analysis =
                FsHotWatch.TestPrune.TestPrunePlugin.create
                    (Path.Combine(tmpDir, "analysis.db"))
                    tmpDir
                    None
                    None
                    None
                    None
                    None
                    []

            // Counts the FileChecked folds the plugin actually ran. A task-cache replay
            // skips `Update`, so it is not counted.
            let liveFolds = ref 0

            daemon.RegisterHandler
                { analysis with
                    Update =
                        fun ctx state event ->
                            match event with
                            | FileChecked _ -> Interlocked.Increment(&liveFolds.contents) |> ignore
                            | _ -> ()

                            analysis.Update ctx state event }

            daemon,
            (fun change -> (callback.Value |> Option.get) change),
            (fun () -> Volatile.Read(&liveFolds.contents))

        // A restore's output, newer than its project file, so the deps gate lets FCS check.
        let restored (projectPath: string) =
            let objDir = Path.Combine(Path.GetDirectoryName projectPath, "obj")
            Directory.CreateDirectory(objDir) |> ignore
            let assets = Path.Combine(objDir, "project.assets.json")
            File.WriteAllText(assets, "{}")
            File.SetLastWriteTimeUtc(assets, File.GetLastWriteTimeUtc(projectPath).AddSeconds 1.0)

        restored changedProject
        restored untouchedProject

        body
            { Root = tmpDir
              ChangedProject = changedProject
              ChangedSource = changedSource
              UntouchedSource = untouchedSource
              Loader = loader
              Start = start })

/// The daemon's current completed model generation.
let private currentModel (daemon: Daemon.Daemon) =
    match daemon.Host.WorkSnapshot.ProjectModel with
    | Observation.Available model -> Some model.Generation
    | other -> failwith $"expected an available model, got %A{other}"

/// Wait for, then return, the daemon's analysis receipt for `generation`. The receipt is
/// published with the fold that minted it, so its presence is the ordering signal.
let private analysisReceiptFor (daemon: Daemon.Daemon) (generation: int64 option) =
    let receipt () =
        daemon.Host.WorkSnapshot.AnalysisEvidence
        |> List.tryFind (fun proof -> Some proof.Generation = generation)

    Assert.True(
        SpinWait.SpinUntil((fun () -> (receipt ()).IsSome), TimeSpan.FromSeconds 30.0),
        $"no analysis receipt for model %A{generation}"
    )

    (receipt ()).Value

/// Record the in-session seals `daemon` publishes.
let private recordBatchSeals (daemon: Daemon.Daemon) =
    let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

    daemon.RegisterHandler
        { Name = PluginName.create "seal-recorder"
          Init = ()
          Update =
            fun _ state event ->
                async {
                    match event with
                    | BatchChecked({ Trigger = InSessionBatch _ } as batch) -> seals.Enqueue batch
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeBatchChecked ]
          CacheKey = None
          PrepareCommit = None
          Teardown = None }

    fun () ->
        Assert.True(
            SpinWait.SpinUntil((fun () -> not seals.IsEmpty), TimeSpan.FromSeconds 30.0),
            "the project change must seal its cohort"
        )

        seals.ToArray() |> Array.head

/// Edit the Changed project file with new bytes (and its restore), and deliver it.
let private editChangedProject (fixture: AnalysisOnlyFixture) deliver =
    File.WriteAllText(fixture.ChangedProject, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>")

    let assets =
        Path.Combine(Path.GetDirectoryName fixture.ChangedProject, "obj", "project.assets.json")

    File.WriteAllText(assets, "{}")
    File.SetLastWriteTimeUtc(assets, File.GetLastWriteTimeUtc(fixture.ChangedProject).AddSeconds 1.0)
    deliver (ProjectChanged [ fixture.ChangedProject ])

[<Fact(Timeout = 90000)>]
let ``a scoped project change leaves an analysis-only daemon a complete receipt for the new model`` () =
    // Editing one project file re-discovers the model (a new generation) but re-checks
    // only that project: the other keeps its warm checker. The receipt for the new model
    // must still vouch for every checkable file — the untouched project's inputs did not
    // change, so its analysis under the previous model stands for this one.
    withAnalysisOnlyFixture "daemon-scoped-analysis-receipt" (fun fixture ->
        let daemon, deliver, _ = fixture.Start(fun () -> [])
        use _ = daemon
        let nextSeal = recordBatchSeals daemon

        let bothFiles =
            Set.ofList
                [ AbsFilePath.create fixture.ChangedSource
                  AbsFilePath.create fixture.UntouchedSource ]

        daemon.ScanAll() |> Async.RunSynchronously
        let bootModel = currentModel daemon

        // Positive control: the cold scan's receipt covers both projects, with no refusal.
        let bootReceipt = analysisReceiptFor daemon bootModel
        test <@ bootReceipt.CheckedFiles = bothFiles @>
        test <@ List.isEmpty bootReceipt.FailureReasons @>

        editChangedProject fixture deliver
        let seal = nextSeal ()
        test <@ fixture.Loader.Loads = 2 @>
        test <@ seal.ModelGeneration.IsSome && seal.ModelGeneration > bootModel @>
        // The scoped path re-checked only the changed project, and carries the other.
        test <@ seal.Files = [ AbsFilePath.create fixture.ChangedSource ] @>

        test
            <@
                seal.Retained = Some
                    { FromModelGeneration = bootModel.Value
                      Files = Set.singleton (AbsFilePath.create fixture.UntouchedSource) }
            @>

        let receipt = analysisReceiptFor daemon seal.ModelGeneration
        test <@ receipt.CheckedFiles = bothFiles @>
        test <@ List.isEmpty receipt.FailureReasons @>)

[<Fact(Timeout = 90000)>]
let ``a scoped re-discovery that changes an untouched project's options re-checks it instead of carrying it`` () =
    // "Outside the changed project" is not the same as "unchanged": the re-discovery
    // evaluates every project, and one whose options moved cannot keep results produced
    // under the old ones.
    withAnalysisOnlyFixture "daemon-scoped-options-drift" (fun fixture ->
        // The Untouched project's options change at the second evaluation, and only there.
        let daemon, deliver, _ =
            fixture.Start(fun () -> if fixture.Loader.Loads >= 2 then [ "DRIFTED" ] else [])

        use _ = daemon
        let nextSeal = recordBatchSeals daemon

        daemon.ScanAll() |> Async.RunSynchronously
        let bootModel = currentModel daemon
        test <@ List.isEmpty (analysisReceiptFor daemon bootModel).FailureReasons @>

        editChangedProject fixture deliver
        let seal = nextSeal ()
        test <@ fixture.Loader.Loads = 2 @>

        test
            <@
                Set.ofList seal.Files = Set.ofList
                    [ AbsFilePath.create fixture.ChangedSource
                      AbsFilePath.create fixture.UntouchedSource ]
            @>

        test <@ seal.Retained |> Option.forall (fun carried -> carried.Files.IsEmpty) @>
        test <@ List.isEmpty (analysisReceiptFor daemon seal.ModelGeneration).FailureReasons @>)

[<Fact(Timeout = 120000)>]
let ``a restarted analysis-only daemon vouches for replayed files without re-analysing them`` () =
    // The task cache is on disk, so a second daemon over the same tree finds every
    // FileChecked already cached. A hit is a completed analysis of byte-identical inputs
    // (its key is the file, its source and its compiler result), so it must count as one
    // for the new model — without the work running again.
    withAnalysisOnlyFixture "daemon-restart-analysis-receipt" (fun fixture ->
        let scanOnce () =
            let daemon, _, liveFolds = fixture.Start(fun () -> [])

            try
                daemon.ScanAll() |> Async.RunSynchronously
                let receipt = analysisReceiptFor daemon (currentModel daemon)
                receipt, liveFolds ()
            finally
                (daemon :> IDisposable).Dispose()

        // Positive control: a cold cache analyses both files.
        let cold, coldFolds = scanOnce ()
        test <@ coldFolds = 2 @>
        test <@ cold.CheckedFiles.Count = 2 && List.isEmpty cold.FailureReasons @>

        // Unchanged tree: every file replays, and every file is vouched for.
        let restarted, restartedFolds = scanOnce ()
        test <@ restartedFolds = 0 @>
        test <@ restarted.CheckedFiles = cold.CheckedFiles @>
        test <@ List.isEmpty restarted.FailureReasons @>

        // Negative control: a changed source must not replay. Only that file is analysed.
        File.WriteAllText(fixture.ChangedSource, "module Changed\nlet value = 2\n")
        let edited, editedFolds = scanOnce ()
        test <@ editedFolds = 1 @>
        test <@ List.isEmpty edited.FailureReasons @>)

[<Fact(Timeout = 90000)>]
let ``a scan whose model changes on every attempt fails by name instead of looping`` () =
    withTempDir "daemon-scan-model-storm" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Storm.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Storm.fs")
        File.WriteAllText(sourcePath, "module Storm\nlet value = 1\n")

        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = [ sourcePath ] }

        // One outcome, repeated: the storm needs an unbounded number of successful
        // rediscoveries, and every one of them installs a NEW generation.
        let loader = SequencedWorkspaceLoader([ [ loaded ] ])
        loader.Resume(0)
        let checker = sharedChecker.Value

        let fcsOptions =
            let scriptOptions, _ =
                scriptProjectOptions (
                    checker,
                    sourcePath,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                )
                |> Async.RunSynchronously

            { scriptOptions with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        let options =
            { oneShotDaemonOptions with
                RunMode = Daemon.RunMode.OneShot }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                options
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "the scan storm must not construct an ambient watcher")

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
        test <@ daemon.Pipeline.GetRegisteredProjects().Length = 1 @>

        // Discovery alone publishes every project's options: no file has been checked yet (FSHW-229).
        test
            <@
                daemon.Host.WorkSnapshot.ProjectModelOptions
                |> Option.map (snd >> List.map _.ProjectFileName) = Some [ projectPath ]
            @>

        let attempts = ref 0

        // The preprocessor runs inside every scan attempt, AFTER that attempt captured
        // its model — exactly where a concurrent rediscovery lands in production. This
        // one replaces the model on every single attempt, so no attempt can ever publish.
        daemon.RegisterPreprocessor(
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "scan-model-storm"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                    let files = repoFiles |> List.map FsHotWatch.RepoFiles.path
                    Interlocked.Increment(&attempts.contents) |> ignore
                    daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously

                    Ok
                        { Modified = []
                          Considered = files.Length
                          Failures = []
                          Evidence = "storm barrier" }

                member _.Dispose() = () }
        )

        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "storm-seal-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let failure =
            Assert.ThrowsAny<Exception>(fun () -> daemon.ScanAll() |> Async.RunSynchronously)

        let cause =
            match failure with
            | :? AggregateException as aggregate -> aggregate.Flatten().InnerExceptions |> Seq.head
            | other -> other

        // The recovery TERMINATES, and says why in words an operator can act on. The
        // alternative it replaces is `Could not connect to daemon`, which sends the
        // reader to a pipe that was working the whole time.
        test <@ FsHotWatch.Daemon.isModelKeptChangingDuringScanMessage cause.Message @>
        test <@ cause.Message.Contains("replaced during each of 5 scan attempts") @>
        test <@ not (cause.Message.Contains("connect to daemon")) @>

        // Bounded: it retried, and it stopped at the bound rather than spinning.
        test <@ attempts.Value = FsHotWatch.Daemon.scanAttemptLimit @>

        // Nothing was published about any of the models it captured.
        Assert.Empty(seals.ToArray())

        test
            <@
                daemon.Host.WorkSnapshot.OperationFaults
                |> List.exists (fun (name, fault) ->
                    name = "scan"
                    && FsHotWatch.Daemon.isModelKeptChangingDuringScanMessage fault.Message)
            @>)

/// A project of `Early.fs` and `Late.fs`, which reads `Early.value`, on a daemon whose model
/// a test replaces while results are being published (FSHW-173).
type private PublicationFixture =
    {
        Daemon: Daemon
        Early: string
        /// Deliver a file event as the watcher would.
        Deliver: FileChangeKind -> unit
        Results: System.Collections.Concurrent.ConcurrentQueue<FileCheckResult>
        Seals: System.Collections.Concurrent.ConcurrentQueue<BatchChecked>
    }

/// `later` are the project's files after `Late.fs`, each reading `Early.value`.
let private withPublicationFixtureOf
    (daemonOptions: Daemon.DaemonOptions)
    (later: string list)
    (name: string)
    (body: PublicationFixture -> unit)
    =
    withTempDir name (fun root ->
        let directory = Path.Combine(root, "src")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "Probe.fsproj")
        let early = Path.Combine(directory, "Early.fs")
        let late = Path.Combine(directory, "Late.fs")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(early, "module Early\nlet value = 1\n")
        File.WriteAllText(late, "module Late\nlet other = Early.value + 1\n")

        let laterFiles =
            later
            |> List.map (fun moduleName ->
                let file = Path.Combine(directory, $"%s{moduleName}.fs")
                File.WriteAllText(file, $"module %s{moduleName}\nlet other = Early.value + 1\n")
                file)

        let sources = early :: late :: laterFiles
        let assets = FsHotWatch.DepsFreshness.assetsPath project
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{}")

        let checker =
            FSharp.Compiler.CodeAnalysis.FSharpChecker.Create(
                projectCacheSize = 200,
                keepAssemblyContents = true,
                keepAllBackgroundResolutions = true
            )

        let options, _ =
            scriptProjectOptions (checker, late, FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText late))
            |> Async.RunSynchronously

        let options =
            { options with
                ProjectFileName = project
                SourceFiles = Array.ofList sources }

        // One outcome, repeated: every rediscovery succeeds and installs a new generation.
        let loader =
            SequencedWorkspaceLoader(
                [ [ { minimalLoadedProject project with
                        SourceFiles = sources } ] ]
            )

        loader.Resume(0)
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        // One live result at a time: a result waits until the plugins are done with the last.
        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                root
                { daemonOptions with
                    LiveResultBound = 1 }
                loader
                (fun _ -> [ options ])
                watcher

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously

        let results = System.Collections.Concurrent.ConcurrentQueue<FileCheckResult>()
        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "publication-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked result -> results.Enqueue result
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked; SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        try
            body
                { Daemon = daemon
                  Early = early
                  Deliver = callback.Value |> Option.get
                  Results = results
                  Seals = seals }
        finally
            waitUntil (fun () -> not daemon.Host.WorkSnapshot.IsBusy) 15000)

let private withPublicationFixture =
    withPublicationFixtureOf watchingDaemonOptions []

/// The files of the results published about `generation`.
let private filesPublishedAbout generation (fixture: PublicationFixture) =
    fixture.Results.ToArray()
    |> Array.filter (fun result -> result.ModelGeneration = generation)
    |> Array.map (fun result -> Path.GetFileName(AbsFilePath.value result.File))
    |> Set.ofArray

let private sealedGenerations (fixture: PublicationFixture) =
    fixture.Seals.ToArray() |> Array.map (fun batch -> batch.ModelGeneration)

[<Fact(Timeout = 90000)>]
let ``a scan whose model is replaced as a result is published starts again on the new model`` () =
    withPublicationFixture "daemon-scan-publication-superseded" (fun fixture ->
        let daemon = fixture.Daemon
        let publications = ref 0

        daemon.HoldScanPublications(fun _ ->
            if Interlocked.Increment(&publications.contents) = 1 then
                daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously)

        let before = currentModel daemon
        daemon.ScanAll() |> Async.RunSynchronously
        let after = currentModel daemon
        test <@ after <> before @>

        waitUntil (fun () -> not fixture.Seals.IsEmpty && not daemon.Host.WorkSnapshot.IsBusy) 30000

        test <@ filesPublishedAbout after fixture = Set.ofList [ "Early.fs"; "Late.fs" ] @>
        test <@ sealedGenerations fixture = [| after |] @>)

/// What a client's wait for the scan is bounded from (FSHW-222).
[<Fact(Timeout = 90000)>]
let ``each file a scan checks counts as progress`` () =
    withPublicationFixture "daemon-scan-progress" (fun fixture ->
        let daemon = fixture.Daemon
        let lastPublication = ref DateTime.MinValue
        daemon.HoldScanPublications(fun _ -> lastPublication.Value <- daemon.Host.AwakeNow())

        daemon.ScanAll() |> Async.RunSynchronously

        test <@ lastPublication.Value > DateTime.MinValue @>
        test <@ daemon.Host.LastProgressAt() >= lastPublication.Value @>)

/// Scan nine files one at a time, `betweenFiles` passing on the scan's deadline as each is checked.
let private scanNineFilesSlowly (name: string) (betweenFiles: TimeSpan) (verify: PublicationFixture -> unit) =
    let timers = FakeClock.ManualTimers()

    let options =
        { watchingDaemonOptions with
            // Two checks at once could each pass the time before either counts as progress.
            MaxConcurrentChecks = FsHotWatch.WorkScheduler.CheckConcurrency.tryCreate 1 |> Option.get
            ScheduleDeadline = timers.Schedule }

    withPublicationFixtureOf options [ for n in 3..9 -> $"Later%d{n}" ] name (fun fixture ->
        fixture.Daemon.HoldScanPublications(fun _ -> timers.Advance betweenFiles)
        verify fixture)

// FSHW-228: a cold scan was cancelled 60 minutes after it began, while it was still checking files.
[<Fact(Timeout = 90000)>]
let ``a scan that checks a file every 10 minutes for 90 minutes checks every file`` () =
    scanNineFilesSlowly "daemon-scan-slow" (TimeSpan.FromMinutes 10.0) (fun fixture ->
        fixture.Daemon.ScanAll() |> Async.RunSynchronously
        waitUntil (fun () -> not fixture.Daemon.Host.WorkSnapshot.IsBusy) 30000

        let checkedFiles = fixture.Results |> Seq.map _.File |> Set.ofSeq
        test <@ checkedFiles.Count = 9 @>
        Assert.Empty fixture.Daemon.Host.WorkSnapshot.OperationFaults)

[<Fact(Timeout = 90000)>]
let ``a scan that checks no file for the length of its deadline is cancelled`` () =
    scanNineFilesSlowly "daemon-scan-stuck" (TimeSpan.FromMinutes 60.0) (fun fixture ->
        let failure =
            Assert.ThrowsAny<Exception>(fun () -> fixture.Daemon.ScanAll() |> Async.RunSynchronously)

        let gaveUp = Assert.IsType<TimeoutException>(failure.GetBaseException())
        test <@ gaveUp.Message.Contains "scan exceeded its 01:00:00 work deadline" @>)

[<Fact(Timeout = 90000)>]
let ``a scan whose model is replaced at every publication fails by name at the attempt limit`` () =
    withPublicationFixture "daemon-scan-publication-storm" (fun fixture ->
        let daemon = fixture.Daemon
        daemon.HoldScanPublications(fun _ -> daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously)

        let failure =
            Assert.ThrowsAny<Exception>(fun () -> daemon.ScanAll() |> Async.RunSynchronously)

        let message = failure.GetBaseException().Message
        test <@ FsHotWatch.Daemon.isModelKeptChangingDuringScanMessage message @>
        Assert.Empty(fixture.Seals.ToArray()))

[<Fact(Timeout = 90000)>]
let ``a change batch whose model is replaced as a dependent's result is published starts again on the new model`` () =
    withPublicationFixture "daemon-batch-publication-superseded" (fun fixture ->
        let daemon = fixture.Daemon
        daemon.ScanAll() |> Async.RunSynchronously
        waitUntil (fun () -> not fixture.Seals.IsEmpty && not daemon.Host.WorkSnapshot.IsBusy) 30000
        fixture.Results.Clear()
        fixture.Seals.Clear()

        // Early.fs's result holds the only live-result place while this replaces the model.
        // All the batch still has to publish then is Late.fs's result, which waits for that
        // place and so meets the new model.
        let replacements = ref 0

        daemon.RegisterHandler
            { Name = PluginName.create "model-replacer"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked _ when Interlocked.Increment(&replacements.contents) = 1 ->
                            do! daemon.DiscoverAndRegisterProjects()
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let before = currentModel daemon
        // A new declaration, so the batch re-checks Late.fs too.
        File.WriteAllText(fixture.Early, "module Early\nlet value = 1\nlet added = 2\n")
        fixture.Deliver(SourceChanged [ fixture.Early ])

        waitUntil (fun () -> Volatile.Read(&replacements.contents) > 0 && not daemon.Host.WorkSnapshot.IsBusy) 30000

        let after = currentModel daemon
        test <@ after <> before @>

        // The first attempt published Early.fs about the model it captured, and no seal.
        test <@ filesPublishedAbout before fixture = Set.ofList [ "Early.fs" ] @>
        test <@ filesPublishedAbout after fixture = Set.ofList [ "Early.fs"; "Late.fs" ] @>
        test <@ sealedGenerations fixture = [| after |] @>)

/// Old work finishes after new work: a change batch is admitted and captures model 1,
/// held inside preprocessing while a rediscovery settles model 2, then released. The
/// held attempt's publications are refused and its admitted source is retried against
/// model 2. `verify` reads the daemon, every recorded result and seal, and the number of
/// preprocessing attempts once the daemon has settled.
let private withSupersededChange
    (verify: Daemon -> string -> FileCheckResult array -> BatchChecked array -> int -> unit)
    =
    withTempDir "daemon-change-model-successor" (fun root ->
        let directory = Path.Combine(root, "src")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "Probe.fsproj")
        let source = Path.Combine(directory, "Probe.fs")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(source, "module Probe\nlet value = 1\n")
        let assets = FsHotWatch.DepsFreshness.assetsPath project
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{}")
        // Own script resolution and FCS caches: other fixtures use the shared
        // checker concurrently, while this test requires an actual full-check result.
        let checker =
            FSharp.Compiler.CodeAnalysis.FSharpChecker.Create(
                projectCacheSize = 200,
                keepAssemblyContents = true,
                keepAllBackgroundResolutions = true
            )

        let options, optionDiagnostics =
            scriptProjectOptions (checker, source, FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText source))
            |> Async.RunSynchronously

        Assert.Empty(
            optionDiagnostics
            |> List.filter (fun diagnostic ->
                diagnostic.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
        )

        let options =
            { options with
                ProjectFileName = project
                SourceFiles = [| source |] }

        let loaded =
            { minimalLoadedProject project with
                SourceFiles = [ source ] }

        let loader = SequencedWorkspaceLoader([ [ loaded ]; [ loaded ] ])
        loader.Resume(0)
        loader.Resume(1)
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                root
                watchingDaemonOptions
                loader
                (fun _ -> [ options ])
                watcher

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
        use admitted = new Threading.ManualResetEventSlim(false)
        use release = new Threading.ManualResetEventSlim(false)
        let mutable preprocessingAttempts = 0

        daemon.RegisterPreprocessor(
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "admitted-change-barrier"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                    let files = repoFiles |> List.map FsHotWatch.RepoFiles.path

                    if Threading.Interlocked.Increment(&preprocessingAttempts) = 1 then
                        admitted.Set()

                        Assert.True(
                            release.Wait(TimeSpan.FromSeconds 20.0),
                            "the controlled model replacement must release preprocessing"
                        )

                    Ok
                        { Modified = []
                          Considered = files.Length
                          Failures = []
                          Evidence = "admitted source released" }

                member _.Dispose() = () }
        )

        let results = System.Collections.Concurrent.ConcurrentQueue<FileCheckResult>()
        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "successor-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked result -> results.Enqueue result
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked; SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        try
            // The barrier is after both model capture and ContentTracker admission.
            // Deliver no second event: a retry that rechecks the dedup tracker loses this input.
            (callback.Value |> Option.get) (SourceChanged [ source ])
            Assert.True(admitted.Wait(HangWait), "the original change must be admitted")
            daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
            release.Set()

            Assert.True(
                SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0),
                "the original owned change and its current-model successor must settle"
            )

            verify daemon source (results.ToArray()) (seals.ToArray()) preprocessingAttempts
        finally
            release.Set()

            Assert.True(
                SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0),
                "all change ownership must retire before fixture disposal"
            ))

// AUTOMATION-1680. `.fshw.json` `"format": true` registers the format PREPROCESSOR, which
// rewrites an unformatted file in place. A scan — what `check` forces before it grades — ran
// it, recorded "rewrote 1 of N" as Completed, and the check then graded the REWRITTEN tree:
// green, while the commit it was asked about still held the unformatted bytes, and CI's
// `dotnet fantomas --check` went red on main three times. A rewrite inside a scan is the
// gate moving its own subject, so it fails the pass by name; a save, or `fshw format`, still
// rewrites as asked.
[<Fact(Timeout = 90000)>]
let ``a scan that rewrites a file fails the format pass instead of grading the rewritten tree`` () =
    withTempDir "daemon-scan-rewrite" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Fmt.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Fmt.fs")
        let unformatted = "module Fmt\nlet value = 1\n"
        File.WriteAllText(sourcePath, unformatted)

        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")

        Directory.CreateDirectory(Path.Combine(tmpDir, ".config")) |> ignore

        File.WriteAllText(
            Path.Combine(tmpDir, ".config", "dotnet-tools.json"),
            """{ "version": 1, "isRoot": true, "tools": { "fantomas": { "version": "7.0.5", "commands": ["fantomas"] } } }"""
        )

        let loader =
            SequencedWorkspaceLoader(
                [ [ { minimalLoadedProject projectPath with
                        SourceFiles = [ sourcePath ] } ] ]
            )

        loader.Resume(0)
        let checker = sharedChecker.Value

        let fcsOptions =
            let scriptOptions, _ =
                scriptProjectOptions (checker, sourcePath, FSharp.Compiler.Text.SourceText.ofString unformatted)
                |> Async.RunSynchronously

            { scriptOptions with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "no watcher runs here")

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously

        // The pinned Fantomas, as the tool behaves: it rewrites a file that is not
        // formatted (here: one without the trailing blank line) and leaves one that is.
        let formatted = unformatted + "\n"

        let rewritingFantomas: FsHotWatch.Fantomas.FantomasTool.Runner =
            fun _pin args _workDir _timeout ->
                if args.Contains sourcePath && File.ReadAllText sourcePath = unformatted then
                    File.WriteAllText(sourcePath, formatted)

                ProcessHelper.Succeeded(ProcessHelper.ProcessOutput.Drained "")

        daemon.RegisterPreprocessor(
            FsHotWatch.Fantomas.FormatCheckPlugin.FormatPreprocessor(runner = rewritingFantomas)
        )

        let formatStatus () = daemon.Host.GetStatus "format"

        daemon.ScanAll() |> Async.RunSynchronously

        // The tree the scan was asked about was not formatted: a FAILED pass naming the file.
        test <@ File.ReadAllText sourcePath = formatted @>

        test
            <@
                match formatStatus () with
                | Some(Failed(reason, _, _)) -> reason.Contains "src/Fmt.fs"
                | _ -> false
            @>

        // The rewrite's own watcher echo is a change batch over the now-formatted bytes. In
        // the reproduction (c12ac32f) that pass's "rewrote 0 of 1" replaced the scan's
        // status, so the check read green. Only a scan re-earns what a scan found.
        let echo = daemon.Host.RunPreprocessors [ sourcePath ]
        test <@ List.isEmpty echo.Modified @>

        test
            <@
                match formatStatus () with
                | Some(Failed(reason, _, _)) -> reason.Contains "src/Fmt.fs"
                | _ -> false
            @>

        // The next scan finds the bytes formatted, so it earns the green over them.
        daemon.ScanAll() |> Async.RunSynchronously

        test
            <@
                match formatStatus () with
                | Some(Completed _) -> true
                | _ -> false
            @>

        // Outside a scan (a save, `fshw format`) rewriting is what was asked for.
        File.WriteAllText(sourcePath, unformatted)
        let saved = daemon.Host.RunPreprocessors [ sourcePath ]
        test <@ saved.Modified = [ sourcePath ] @>

        test
            <@
                match formatStatus () with
                | Some(Completed _) -> true
                | _ -> false
            @>)

[<Fact(Timeout = 45000)>]
let ``superseded owned change retries its admitted source against the current model`` () =
    withSupersededChange (fun daemon source results seals preprocessingAttempts ->
        Assert.True(daemon.Host.WorkSnapshot.Faults.IsEmpty, "model supersession must not leave an owned failure")
        let completed = Assert.Single(seals)
        Assert.Equal(Some 2L, completed.ModelGeneration)
        Assert.Contains(AbsFilePath.create source, completed.Files)
        let checkedSource = Assert.Single(results)
        Assert.Equal(AbsFilePath.create source, checkedSource.File)
        Assert.Equal(Some 2L, checkedSource.ModelGeneration)

        match checkedSource.CheckResults with
        | FullCheck _ -> ()
        | Replayed _ -> failwith "a replayed check is not expected here (ADR-059 §17)"
        | ParseOnly _ -> failwith "the successor must publish actual completed FCS analysis"

        Assert.True(preprocessingAttempts >= 2, "the admitted source must reach the successor attempt"))

// The stale-publication oracle (AUTOMATION-681, ADR-044): the old attempt is refused at
// least once and counted, and nothing it captured under model 1 reaches a consumer.
[<Fact(Timeout = 45000)>]
let ``old work finishing after new work is counted as refused, and no stale publication is accepted`` () =
    withSupersededChange (fun daemon _ results seals _ ->
        let publications = daemon.Publications()
        test <@ publications.Refused >= 1L @>
        test <@ publications.Accepted >= 1L @>

        let acceptedStale =
            (results |> Array.filter (fun r -> r.ModelGeneration <> Some 2L)).Length
            + (seals |> Array.filter (fun s -> s.ModelGeneration <> Some 2L)).Length

        test <@ acceptedStale = 0 @>
        test <@ not (Array.isEmpty results) @>)

// AUTOMATION-681 slice 3 (ADR-045): an accepted change cohort advances the session's
// snapshot epoch, and the manifest hashes exactly the cohort's files plus what the cohort
// itself wrote (a preprocessor's rewrite) — never the rest of the tree.
[<Fact(Timeout = 45000)>]
let ``an accepted change cohort advances the snapshot epoch, hashing only the cohort and its rewrites`` () =
    withTempDir "daemon-snapshot-epoch" (fun root ->
        let src = Path.Combine(root, "src")
        Directory.CreateDirectory src |> ignore
        let edited = Path.Combine(src, "Edited.fs")
        let generated = Path.Combine(src, "Gen.fs")
        // Present in the tree, never in a cohort: hashing it would show in the byte count.
        File.WriteAllText(Path.Combine(src, "Untouched.fs"), String('x', 4096))
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWatcherFactory nullChecker root watchingDaemonOptions watcher

        daemon.RegisterPreprocessor(
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "generator"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                    let files = repoFiles |> List.map FsHotWatch.RepoFiles.path
                    File.WriteAllText(generated, $"module Gen // {Guid.NewGuid():N}")

                    Ok
                        { Modified = [ FsHotWatch.CommandPreprocessor.realPathOf generated ]
                          Considered = files.Length
                          Failures = []
                          Evidence = "generator" }

                member _.Dispose() = () }
        )

        test <@ daemon.Snapshot() = SnapshotEpoch.Manifest.empty @>

        let deliver () =
            (callback.Value |> Option.get) (SourceChanged [ edited ])

        let settledAt (epoch: int64) =
            SpinWait.SpinUntil(
                (fun () ->
                    daemon.Snapshot().Epoch = SnapshotEpoch.SnapshotEpoch epoch
                    && not daemon.Host.WorkSnapshot.IsBusy),
                TimeSpan.FromSeconds 15.0
            )

        let cohortBytes () =
            FileInfo(edited).Length + FileInfo(generated).Length

        File.WriteAllText(edited, "module Edited\nlet v = 1\n")
        deliver ()
        Assert.True(settledAt 1L, $"the first save must reach epoch 1; at %A{daemon.Snapshot().Epoch}")
        let first = daemon.Snapshot()
        let afterFirst = daemon.SnapshotHashed()

        test
            <@
                afterFirst = { SnapshotEpoch.Files = 2
                               SnapshotEpoch.Bytes = cohortBytes () }
            @>

        test
            <@
                first.Entries = Map.ofList
                    [ "src/Edited.fs", SnapshotEpoch.ManifestEntry.Content(ContentHash.ofFile edited)
                      "src/Gen.fs", SnapshotEpoch.ManifestEntry.Content(ContentHash.ofFile generated) ]
            @>

        File.WriteAllText(edited, "module Edited\nlet v = 22\n")
        deliver ()
        Assert.True(settledAt 2L, $"the second save must reach epoch 2; at %A{daemon.Snapshot().Epoch}")
        let afterSecond = daemon.SnapshotHashed()

        test
            <@
                afterSecond = { SnapshotEpoch.Files = afterFirst.Files + 2
                                SnapshotEpoch.Bytes = afterFirst.Bytes + cohortBytes () }
            @>

        test <@ daemon.Snapshot().Id <> first.Id @>
        // The epoch-1 manifest is a value: the second cohort replaced it, never mutated it.
        test <@ first.Entries["src/Edited.fs"] <> daemon.Snapshot().Entries["src/Edited.fs"] @>

        // The same bytes again admit nothing, so no cohort is accepted and nothing moves.
        deliver ()

        Assert.True(
            SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0),
            "the unchanged save must settle"
        )

        test <@ daemon.Snapshot().Epoch = SnapshotEpoch.SnapshotEpoch 2L @>
        test <@ daemon.SnapshotHashed() = afterSecond @>)

// AUTOMATION-681 slice 4 (ADR-046): a scan captures the session's epoch with its model. A
// save that lands while the scan is held is the next epoch, and the scan's check of the
// file's OLD bytes — old work finishing after new work — is refused and counted. Its
// result about a file no later epoch changed is still published.
[<Fact(Timeout = 60000)>]
let ``a scan's result about a file a later save re-checked is refused, and no stale result is accepted`` () =
    withTempDir "daemon-epoch-cas" (fun root ->
        let directory = Path.Combine(root, "src")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "Probe.fsproj")
        let early = Path.Combine(directory, "Early.fs")
        let late = Path.Combine(directory, "Late.fs")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(early, "module Early\nlet value = 1\n")
        File.WriteAllText(late, "module Late\nlet other = 1\n")
        let assets = FsHotWatch.DepsFreshness.assetsPath project
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{}")

        let checker =
            FSharp.Compiler.CodeAnalysis.FSharpChecker.Create(
                projectCacheSize = 200,
                keepAssemblyContents = true,
                keepAllBackgroundResolutions = true
            )

        let options, _ =
            scriptProjectOptions (checker, late, FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText late))
            |> Async.RunSynchronously

        let options =
            { options with
                ProjectFileName = project
                SourceFiles = [| early; late |] }

        let loaded =
            { minimalLoadedProject project with
                SourceFiles = [ early; late ] }

        let loader = SequencedWorkspaceLoader([ [ loaded ]; [ loaded ]; [ loaded ] ])
        loader.Resume(0)
        loader.Resume(1)
        loader.Resume(2)
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                root
                watchingDaemonOptions
                loader
                (fun _ -> [ options ])
                watcher

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
        use scanHeld = new Threading.ManualResetEventSlim(false)
        use release = new Threading.ManualResetEventSlim(false)
        let mutable holdNext = 0

        // The scan runs its preprocessors after it captured its model and epoch, so holding
        // the first pass holds the scan there. The change batch's pass is not held.
        daemon.RegisterPreprocessor(
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "scan-barrier"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                    let files = repoFiles |> List.map FsHotWatch.RepoFiles.path

                    if Threading.Interlocked.Exchange(&holdNext, 0) = 1 then
                        scanHeld.Set()
                        Assert.True(release.Wait(TimeSpan.FromSeconds 30.0), "the save must release the scan")

                    Ok
                        { Modified = []
                          Considered = files.Length
                          Failures = []
                          Evidence = "scan barrier" }

                member _.Dispose() = () }
        )

        let checkedFiles = System.Collections.Concurrent.ConcurrentQueue<string * string>()
        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "epoch-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked result -> checkedFiles.Enqueue(AbsFilePath.value result.File, result.Source)
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked; SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let resultsFor (file: string) =
            checkedFiles.ToArray()
            |> Array.filter (fun (path, _) ->
                CommandPreprocessor.realPathOf path = CommandPreprocessor.realPathOf file)

        try
            holdNext <- 1
            let scan = Async.StartAsTask(daemon.ScanAll())
            Assert.True(scanHeld.Wait(HangWait), "the scan must reach its preprocessors")
            let capturedEpoch = daemon.Snapshot().Epoch

            let saved = "module Late\nlet other = 2\n"
            File.WriteAllText(late, saved)
            (callback.Value |> Option.get) (SourceChanged [ late ])

            Assert.True(
                SpinWait.SpinUntil((fun () -> (resultsFor late).Length >= 1), TimeSpan.FromSeconds 30.0),
                "the save's batch must publish its check of the saved file"
            )

            test <@ daemon.Snapshot().Epoch <> capturedEpoch @>
            // The scan is old work: it reads the bytes the tree held before the save. They are
            // put back on disk without a watcher event, so the session's snapshot still says
            // the save's bytes, and the held scan checks the old ones.
            File.WriteAllText(late, "module Late\nlet other = 1\n")
            release.Set()
            Assert.True(scan.Wait(HangWait), "the released scan must complete")

            Assert.True(
                SpinWait.SpinUntil(
                    (fun () ->
                        not daemon.Host.WorkSnapshot.IsBusy
                        && seals.ToArray() |> Array.exists (fun s -> s.Trigger.IsBootScan)),
                    TimeSpan.FromSeconds 30.0
                ),
                "the scan's seal must reach the consumer"
            )

            // The save's check is the only one of Late.fs a consumer saw: the scan's check of
            // the old bytes was refused. Early.fs, which no epoch changed, was published.
            let lateResults = resultsFor late
            test <@ lateResults.Length = 1 @>
            test <@ snd lateResults[0] = saved @>
            test <@ (resultsFor early).Length = 1 @>
            test <@ daemon.SnapshotStatus().Refused >= 1L @>

            let scanSeal = seals.ToArray() |> Array.find (fun s -> s.Trigger.IsBootScan)

            test
                <@
                    scanSeal.Files
                    |> List.forall (fun f ->
                        CommandPreprocessor.realPathOf (AbsFilePath.value f)
                        <> CommandPreprocessor.realPathOf late)
                @>
        finally
            release.Set()

            SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0)
            |> ignore)

// AUTOMATION-681 slice 5 (ADR-047): a scan reads Early.fs and Late.fs, and its answers are
// held before publication. A save then changes Early.fs's declarations; its cohort reads
// and publishes both files. The scan's answers, read first and to other questions (old
// bytes, and an unchanged dependent typed against them), land after, and are refused.
[<Fact(Timeout = 60000)>]
let ``a scan's answers read before a save's cohort, landing after it, are refused, dependents included`` () =
    withTempDir "daemon-upstream-cas" (fun root ->
        let directory = Path.Combine(root, "src")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "Probe.fsproj")
        let early = Path.Combine(directory, "Early.fs")
        let late = Path.Combine(directory, "Late.fs")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(early, "module Early\nlet value = 1\n")
        File.WriteAllText(late, "module Late\nlet other = Early.value + 1\n")
        let assets = FsHotWatch.DepsFreshness.assetsPath project
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{}")

        let checker =
            FSharp.Compiler.CodeAnalysis.FSharpChecker.Create(
                projectCacheSize = 200,
                keepAssemblyContents = true,
                keepAllBackgroundResolutions = true
            )

        let options, _ =
            scriptProjectOptions (checker, late, FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText late))
            |> Async.RunSynchronously

        let options =
            { options with
                ProjectFileName = project
                SourceFiles = [| early; late |] }

        let loaded =
            { minimalLoadedProject project with
                SourceFiles = [ early; late ] }

        let loader = SequencedWorkspaceLoader([ [ loaded ]; [ loaded ]; [ loaded ] ])
        loader.Resume(0)
        loader.Resume(1)
        loader.Resume(2)
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                root
                watchingDaemonOptions
                loader
                (fun _ -> [ options ])
                watcher

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
        use scanHeld = new Threading.ManualResetEventSlim(false)
        use release = new Threading.ManualResetEventSlim(false)
        let heldReads = ref 0

        // The scan's answers are held after the pipeline read their inputs and before they
        // are published: old reads, kept back until a save's cohort has read and published.
        daemon.HoldScanPublications(fun _ ->
            if Threading.Interlocked.Increment(&heldReads.contents) = 2 then
                scanHeld.Set()

            Assert.True(release.Wait(HangWait), "the save must release the scan"))

        let checkedFiles = System.Collections.Concurrent.ConcurrentQueue<string * string>()
        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "epoch-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked result -> checkedFiles.Enqueue(AbsFilePath.value result.File, result.Source)
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked; SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let resultsFor (file: string) =
            checkedFiles.ToArray()
            |> Array.filter (fun (path, _) ->
                CommandPreprocessor.realPathOf path = CommandPreprocessor.realPathOf file)

        try
            let scan = Async.StartAsTask(daemon.ScanAll())
            Assert.True(scanHeld.Wait(HangWait), "the scan must have read both files")
            let capturedEpoch = daemon.Snapshot().Epoch

            // A new declaration: Early.fs's signature moves, so the batch re-checks Late.fs.
            File.WriteAllText(early, "module Early\nlet value = 1\nlet added = 2\n")
            (callback.Value |> Option.get) (SourceChanged [ early ])

            Assert.True(
                SpinWait.SpinUntil(
                    (fun () -> (resultsFor late).Length >= 1 && (resultsFor early).Length >= 1),
                    TimeSpan.FromSeconds 30.0
                ),
                "the save's batch must publish its checks of the saved file and its dependent"
            )

            test <@ daemon.Snapshot().Epoch <> capturedEpoch @>
            release.Set()
            Assert.True(scan.Wait(HangWait), "the released scan must complete")

            Assert.True(
                SpinWait.SpinUntil(
                    (fun () ->
                        not daemon.Host.WorkSnapshot.IsBusy
                        && seals.ToArray() |> Array.exists (fun s -> s.Trigger.IsBootScan)),
                    TimeSpan.FromSeconds 30.0
                ),
                "the scan's seal must reach the consumer"
            )

            // The save's checks are the only ones a consumer saw. The scan read Early.fs's old
            // bytes, and Late.fs against them, before the cohort read; both were refused.
            test <@ (resultsFor late).Length = 1 @>
            test <@ (resultsFor early).Length = 1 @>
            test <@ (resultsFor early |> Array.map snd) = [| "module Early\nlet value = 1\nlet added = 2\n" |] @>
            test <@ daemon.SnapshotStatus().Refused >= 2L @>
        finally
            release.Set()

            SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0)
            |> ignore)

// AUTOMATION-1591: a warm forced scan builds Probe's upstream table at its first file,
// before a save changes Early.fs's declarations. The scan then checks Early.fs's new bytes,
// recording their signature, and answers Late.fs from the table it built before the save:
// the old, clean result. The save's batch must still re-check Late.fs against the new
// declarations: the scan recorded them without re-checking anything after Early.fs.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a change batch cascades past a saved file whose new signature a scan recorded without its dependents`` () =
    withTempDir "daemon-cascade-recorded" (fun root ->
        let directory = Path.Combine(root, "src")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "Probe.fsproj")
        let first = Path.Combine(directory, "First.fs")
        let early = Path.Combine(directory, "Early.fs")
        let late = Path.Combine(directory, "Late.fs")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(first, "module First\nlet seed = 1\n")
        File.WriteAllText(early, "module Early\nlet value = 1\n")
        File.WriteAllText(late, "module Late\nlet other = Early.value + 1\n")
        let assets = FsHotWatch.DepsFreshness.assetsPath project
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{}")

        let checker =
            FSharp.Compiler.CodeAnalysis.FSharpChecker.Create(
                projectCacheSize = 200,
                keepAssemblyContents = true,
                keepAllBackgroundResolutions = true
            )

        let options, _ =
            scriptProjectOptions (checker, late, FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText late))
            |> Async.RunSynchronously

        let options =
            { options with
                ProjectFileName = project
                SourceFiles = [| first; early; late |] }

        let loaded =
            { minimalLoadedProject project with
                SourceFiles = [ first; early; late ] }

        let loader = SequencedWorkspaceLoader([ [ loaded ]; [ loaded ]; [ loaded ] ])
        loader.Resume(0)
        loader.Resume(1)
        loader.Resume(2)
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        let cache =
            FsHotWatch.InMemoryCheckCache.CheckCacheSetup.On(
                FsHotWatch.InMemoryCheckCache.InMemoryCheckCache(
                    FsHotWatch.InMemoryCheckCache.CacheCapacity.WorkingSet,
                    fun _ -> true
                ),
                None,
                None,
                FsHotWatch.InMemoryCheckCache.ReferencesKey.Off
            )

        // One check at a time, so the scan reaches Early.fs only after First.fs's answer.
        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                root
                { watchingDaemonOptions with
                    CheckCache = cache
                    Hosting = DaemonHosting.hostedBy watcher (fun _ -> checker) (WorkScheduler.Scheduler 1) }
                loader
                (fun _ -> [ options ])
                watcher

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
        // The warm cache: every file checked, every signature recorded, against the old bytes.
        daemon.ScanAll() |> Async.RunSynchronously

        let checkedFiles =
            System.Collections.Concurrent.ConcurrentQueue<string * FileCheckResult>()

        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "cascade-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked result -> checkedFiles.Enqueue(AbsFilePath.value result.File, result)
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked; SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let resultsFor (file: string) =
            checkedFiles.ToArray()
            |> Array.filter (fun (path, _) ->
                CommandPreprocessor.realPathOf path = CommandPreprocessor.realPathOf file)
            |> Array.map snd

        let hasError (result: FileCheckResult) =
            FileCheckResult.diagnostics result
            |> Option.exists (
                Array.exists (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
            )

        use scanHeld = new Threading.ManualResetEventSlim(false)
        use release = new Threading.ManualResetEventSlim(false)
        let heldReads = ref 0

        // Only the forced scan's first answer is held: its table for Probe is built by then.
        daemon.HoldScanPublications(fun _ ->
            if Threading.Interlocked.Increment(&heldReads.contents) = 1 then
                scanHeld.Set()
                Assert.True(release.Wait(HangWait), "the save must release the scan"))

        try
            let scan = Async.StartAsTask(daemon.ScanAll())
            Assert.True(scanHeld.Wait(HangWait), "the forced scan must have answered First.fs")

            // Early.value becomes a string: Late.fs's `Early.value + 1` no longer type-checks.
            File.WriteAllText(early, "module Early\nlet value = \"one\"\n")
            release.Set()
            Assert.True(scan.Wait(HangWait), "the released scan must complete")

            // The scan's return says its results were posted, not that the recorder has
            // handled them (AUTOMATION-1768). Its seal follows them through the same mailbox.
            Assert.True(
                SpinWait.SpinUntil(
                    (fun () -> seals.ToArray() |> Array.exists (fun s -> s.Trigger.IsBootScan)),
                    TimeSpan.FromSeconds 30.0
                ),
                "the forced scan's seal must reach the consumer"
            )

            // The scan read Early.fs's new bytes, and answered Late.fs from before the save.
            test <@ not (Array.isEmpty (resultsFor early)) @>
            test <@ not (Array.isEmpty (resultsFor late)) @>
            test <@ resultsFor early |> Array.exists (fun r -> r.Source.Contains "\"one\"") @>
            test <@ resultsFor late |> Array.forall (not << hasError) @>

            (callback.Value |> Option.get) (SourceChanged [ early ])

            Assert.True(
                SpinWait.SpinUntil(
                    (fun () ->
                        not daemon.Host.WorkSnapshot.IsBusy
                        && seals.ToArray() |> Array.exists (fun s -> s.Trigger.IsInSessionBatch)),
                    TimeSpan.FromSeconds 30.0
                ),
                "the save's batch must seal"
            )

            // The save's batch re-checked Late.fs against Early.fs's new declarations.
            let lateResults = resultsFor late
            test <@ hasError (Array.last lateResults) @>
        finally
            release.Set()

            SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0)
            |> ignore)

// Pins the invariant the scan supervisor must preserve: once ScanAll's receipt
// settles, the scan state is observable as ScanComplete (not stale ScanIdle) and the
// generation has advanced. The supervisor publishes the completed state before the
// request retires and before its receipt settles, so any later read observes it.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``GetScanState returns ScanComplete and generation advances after ScanAll`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        let gen0 = daemon.GetScanGeneration()
        daemon.ScanAll() |> Async.RunSynchronously
        let gen1 = daemon.GetScanGeneration()
        let state1 = daemon.GetScanState()

        test <@ gen1 = gen0 + 1L @>

        match state1 with
        | ScanComplete _ -> ()
        | other -> failwithf "Expected ScanComplete after ScanAll, got %A" other

        daemon.ScanAll() |> Async.RunSynchronously
        let gen2 = daemon.GetScanGeneration()
        test <@ gen2 = gen1 + 1L @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``RunOnce completes and returns plugin statuses`` () =
    withTempDir "daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions

        let handler =
            { Name = PluginName.create "runonce-test"
              Init = ()
              Update = fun _ctx state _event -> async { return state }
              Commands = []
              Subscriptions = PluginSubscriptions.none
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        daemon.RegisterHandler(handler)

        let statuses = Async.RunSynchronously(daemon.RunOnce(), timeout = 30000)
        test <@ statuses.ContainsKey("runonce-test") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DiscoverAndRegisterProjects warns when no projects are discovered`` () =
    withTempDir "daemon-zero-projects" (fun tmpDir ->
        // Empty src/ directory — no .fsproj files anywhere.
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions

        let originalLevel = FsHotWatch.Logging.logLevel
        let sb = System.Text.StringBuilder()
        let writer = new System.IO.StringWriter(sb)
        let prevErr = System.Console.Error

        try
            System.Console.SetError(writer)
            FsHotWatch.Logging.setLogLevel FsHotWatch.Logging.LogLevel.Warning
            Async.RunSynchronously(daemon.DiscoverAndRegisterProjects(), timeout = 25000)
            writer.Flush()
            let output = sb.ToString()

            test <@ output.Contains("No .fsproj files discovered") @>
            test <@ output.Contains("[discover]") @>
        finally
            System.Console.SetError(prevErr)
            FsHotWatch.Logging.setLogLevel originalLevel)

[<Fact(Timeout = 15000)>]
let ``completed discovery keeps loader mapping and registration counts distinct`` () =
    let coordinator = DiscoveryCoordinator()

    coordinator.Run(fun () ->
        async {
            return
                { Discovered = 1
                  Loaded = 1
                  OptionsMapped = 0
                  Registered = 0 },
                ()
        })
    |> Async.RunSynchronously

    let snapshot = coordinator.Completed |> Option.get
    test <@ snapshot.Discovered = 1 @>
    test <@ snapshot.Loaded = 1 @>
    test <@ snapshot.OptionsMapped = 0 @>
    test <@ snapshot.Registered = 0 @>
    test <@ totalDiscoveryFailure snapshot.Discovered snapshot.Loaded = None @>

[<Fact(Timeout = 15000)>]
let ``discovery coordinator starts without a completed epoch and recovers after work faults`` () =
    let coordinator = DiscoveryCoordinator()
    test <@ coordinator.Completed = None @>
    test <@ coordinator.WaitForCompletion().GetAwaiter().GetResult() = None @>

    let faulting: Async<DiscoverySnapshot * unit> =
        async { return raise (InvalidOperationException "loader exploded") }

    Assert.Throws<InvalidOperationException>(fun () -> coordinator.Run(fun () -> faulting) |> Async.RunSynchronously)
    |> ignore

    test <@ coordinator.Completed = None @>

    coordinator.Run(fun () ->
        async {
            return
                { Discovered = 1
                  Loaded = 1
                  OptionsMapped = 1
                  Registered = 1 },
                ()
        })
    |> Async.RunSynchronously

    test <@ coordinator.Completed.IsSome @>

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``stable discovery admission includes attempts queued behind the active loader`` () =
    let coordinator = DiscoveryCoordinator()
    let firstEntered = new Threading.ManualResetEventSlim(false)
    let firstResume = new Threading.ManualResetEventSlim(false)
    let secondEntered = new Threading.ManualResetEventSlim(false)
    let secondResume = new Threading.ManualResetEventSlim(false)

    let snapshot loaded =
        { Discovered = 1
          Loaded = loaded
          OptionsMapped = loaded
          Registered = loaded }

    let mutable first: System.Threading.Tasks.Task<unit> option = None
    let mutable second: System.Threading.Tasks.Task<unit> option = None

    try
        first <-
            Async.StartAsTask(
                coordinator.Run(fun () ->
                    async {
                        firstEntered.Set()
                        firstResume.Wait()
                        return snapshot 1, ()
                    })
            )
            |> Some

        test <@ firstEntered.Wait(HangWait) @>

        second <-
            Async.StartAsTask(
                coordinator.Run(fun () ->
                    async {
                        secondEntered.Set()
                        secondResume.Wait()
                        return snapshot 0, ()
                    })
            )
            |> Some

        test <@ waitUntilTrue (fun () -> coordinator.RequestedGeneration = 2L) 10000 @>
        let stable = coordinator.WaitForStableAdmission()
        firstResume.Set()
        test <@ secondEntered.Wait(HangWait) @>

        let premature =
            System.Threading.Tasks.Task.WhenAny(stable, System.Threading.Tasks.Task.Delay(1000))

        test <@ not (obj.ReferenceEquals(premature.GetAwaiter().GetResult(), stable)) @>

        secondResume.Set()
        let generation, completed = stable.GetAwaiter().GetResult()
        test <@ generation = 2L @>
        test <@ completed |> Option.map (fun value -> value.Loaded) = Some 0 @>
    finally
        firstResume.Set()
        secondResume.Set()

        for running in [ first; second ] |> List.choose id do
            try
                running.GetAwaiter().GetResult()
            with _ ->
                ()

[<Fact(Timeout = 15000)>]
let ``discovery failure marker rejects null and unrelated messages`` () =
    test <@ not (isTotalDiscoveryFailureMessage null) @>
    test <@ not (isTotalDiscoveryFailureMessage "some other configuration error") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``verdict admission waits while the real loader seam is between clear and completion`` () =
    withTempDir "daemon-discovery-race" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "Blocked.fsproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />")

        let loader = BlockingWorkspaceLoader([])

        // No native watcher: its late event for the `.fsproj` just written would start
        // a second discovery, and the completed outcome this test reads is hidden
        // while one is in flight (see the next test).
        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                nullChecker
                tmpDir
                watchingDaemonOptions
                loader
                (fun _ -> [])
                (fun _ _ _ _ _ ->
                    { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                      Disposables = [] })

        let mutable discovery: System.Threading.Tasks.Task<unit> option = None
        let mutable verdictWait: System.Threading.Tasks.Task option = None

        try
            discovery <- Async.StartAsTask(daemon.DiscoverAndRegisterProjects()) |> Some
            test <@ loader.Entered.Wait(HangWait) @>

            // The graph/pipeline have been cleared and the loader has not returned.
            // This exact window used to be misread as a completed zero-load result.
            let mutable ordinaryWaitCalled = false

            let runningVerdictWait =
                waitForVerdictUnlessDiscoveryFailed
                    daemon.WaitForDiscoveryAdmission
                    (fun _ ->
                        ordinaryWaitCalled <- true
                        System.Threading.Tasks.Task.FromResult(()))
                    (Ipc.WaitBound.After(TimeSpan.FromHours 1.0))

            verdictWait <- Some runningVerdictWait
            test <@ not runningVerdictWait.IsCompleted @>
            test <@ not ordinaryWaitCalled @>
            test <@ daemon.TotalDiscoveryFailure() = None @>

            loader.Resume()
            discovery.Value.GetAwaiter().GetResult()

            Assert.Throws<System.InvalidOperationException>(fun () -> runningVerdictWait.GetAwaiter().GetResult())
            |> ignore

            test <@ not ordinaryWaitCalled @>

            let expected: ProjectModel.Counts =
                { Discovered = 1
                  Loaded = 0
                  OptionsMapped = 0
                  Registered = 0 }

            test
                <@
                    daemon.ProjectModel() = ProjectModel.Observation.Unavailable(
                        { Generation = 1L; Counts = expected },
                        ProjectModel.UnavailableReason.LoadingFailed
                    )
                @>

            test <@ daemon.TotalDiscoveryFailure().IsSome @>
        finally
            loader.Resume()

            for running in
                [ discovery |> Option.map (fun task -> task :> System.Threading.Tasks.Task)
                  verdictWait ]
                |> List.choose id do
                try
                    running.GetAwaiter().GetResult()
                with _ ->
                    ())

// A watcher change arriving after an attempt completed starts another one, and while
// it is in flight there is no completed outcome to read: `DiscoverySnapshot` is
// `None` by design. The model says so as a value, so a reader waits instead of
// mistaking the absence for a missing or empty model.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a rediscovery in flight after a completed attempt reads as rediscovering, not as no model`` () =
    withTempDir "daemon-discovery-in-flight" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Blocked.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let loader = SequencedWorkspaceLoader([ []; [] ])
        let callback: (FileChangeKind -> unit) option ref = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                nullChecker
                tmpDir
                watchingDaemonOptions
                loader
                (fun _ -> [])
                watcher

        let failedLoad (generation: int64) =
            ProjectModel.Observation.Unavailable(
                { Generation = generation
                  Counts =
                    { Discovered = 1
                      Loaded = 0
                      OptionsMapped = 0
                      Registered = 0 } },
                ProjectModel.UnavailableReason.LoadingFailed
            )

        try
            loader.Resume(0)
            daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
            test <@ daemon.ProjectModel() = failedLoad 1L @>

            match callback.Value with
            | Some deliver -> deliver (ProjectChanged [ projectPath ])
            | None -> failwith "the daemon constructed no watcher"

            test <@ loader.Entered(1).Wait(HangWait) @>
            test <@ daemon.DiscoverySnapshot() = None @>
            test <@ daemon.ProjectModel() = ProjectModel.Observation.Rediscovering 2L @>

            loader.Resume(1)
            let failure = daemon.WaitForDiscoveryFailure().GetAwaiter().GetResult()
            test <@ failure.IsSome @>
            test <@ daemon.ProjectModel() = failedLoad 2L @>
        finally
            loader.Resume(1))

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``verdict admission restarts when discovery begins after the host wait starts`` (secondAttemptLoads: bool) =
    withTempDir "daemon-discovery-after-admission" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Blocked.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")

        let secondResult =
            if secondAttemptLoads then
                [ minimalLoadedProject projectPath ]
            else
                []

        let loader =
            SequencedWorkspaceLoader([ [ minimalLoadedProject projectPath ]; secondResult ])

        loader.Resume(0)

        // This test drives both discovery attempts explicitly. Keep the real macOS
        // watcher from racing a third project-change discovery into that sequence;
        // watcher behaviour has its own integration coverage.
        let daemonOptions =
            { oneShotDaemonOptions with
                FsEventsLatencySeconds = 60.0 }

        use daemon =
            Daemon.createWithWorkspaceLoader nullChecker tmpDir daemonOptions loader (fun _ -> [])

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously

        let hostWaitEntered = new Threading.ManualResetEventSlim(false)

        let hostWaitCompletion =
            System.Threading.Tasks.TaskCompletionSource<unit>(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
            )

        let verdictWait =
            waitForVerdictUnlessDiscoveryFailed
                daemon.WaitForDiscoveryAdmission
                (fun _ ->
                    hostWaitEntered.Set()
                    hostWaitCompletion.Task)
                (Ipc.WaitBound.After(TimeSpan.FromHours 1.0))

        let mutable rediscovery: System.Threading.Tasks.Task option = None

        try
            test <@ hostWaitEntered.Wait(HangWait) @>

            let running = Async.StartAsTask(daemon.DiscoverAndRegisterProjects())
            rediscovery <- Some(running :> System.Threading.Tasks.Task)
            test <@ loader.Entered(1).Wait(HangWait) @>

            // The loader began only after verdict admission. Releasing the already-running
            // host wait must not let the stale terminal host state win the race.
            hostWaitCompletion.SetResult()

            let premature =
                System.Threading.Tasks.Task.WhenAny(verdictWait, System.Threading.Tasks.Task.Delay(1000))

            let returnedBeforeDiscovery =
                obj.ReferenceEquals(premature.GetAwaiter().GetResult(), verdictWait)

            loader.Resume(1)
            running.GetAwaiter().GetResult()

            test <@ not returnedBeforeDiscovery @>

            if secondAttemptLoads then
                verdictWait.GetAwaiter().GetResult()
            else
                Assert.Throws<System.InvalidOperationException>(fun () -> verdictWait.GetAwaiter().GetResult())
                |> ignore
        finally
            hostWaitCompletion.TrySetResult(()) |> ignore
            loader.Resume(1)

            rediscovery
            |> Option.iter (fun running ->
                try
                    running.GetAwaiter().GetResult()
                with _ ->
                    ())

            try
                verdictWait.GetAwaiter().GetResult()
            with _ ->
                ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a loaded project that maps or registers as zero is not a loader failure`` () =
    withTempDir "daemon-mapping-distinct" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Loaded.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")

        let loader = BlockingWorkspaceLoader([ minimalLoadedProject projectPath ])
        loader.Resume()

        let daemon =
            Daemon.createWithWorkspaceLoader nullChecker tmpDir oneShotDaemonOptions loader (fun _ -> []) // Force the later mapping stage to produce nothing.

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
        let completed = daemon.DiscoverySnapshot() |> Option.get
        test <@ completed.Discovered = 1 @>
        test <@ completed.Loaded = 1 @>
        test <@ completed.OptionsMapped = 0 @>
        test <@ completed.Registered = 0 @>
        test <@ daemon.TotalDiscoveryFailure() = None @>)

[<Fact(Timeout = 15000)>]
let ``verdict wait fails immediately when total discovery failed`` () =
    let mutable ordinaryWaitCalled = false
    let reason = "PROJECT LOADING FAILED: loaded 0 of 18"

    let task =
        waitForVerdictUnlessDiscoveryFailed
            (fun () ->
                System.Threading.Tasks.Task.FromResult(
                    { Generation = 1L
                      Failure = Some reason }
                ))
            (fun _ ->
                ordinaryWaitCalled <- true
                System.Threading.Tasks.Task.FromResult(()))
            (Ipc.WaitBound.After(TimeSpan.FromHours 1.0))

    let ex =
        Assert.Throws<System.InvalidOperationException>(fun () -> task.GetAwaiter().GetResult())

    test <@ ex.Message = reason @>
    test <@ not ordinaryWaitCalled @>

[<Fact(Timeout = 15000)>]
let ``verdict wait uses the ordinary host wait when discovery loaded projects`` () =
    let mutable observed = None
    let expected = Ipc.WaitBound.WithoutProgress(TimeSpan.FromSeconds 37.0)

    let task =
        waitForVerdictUnlessDiscoveryFailed
            (fun () -> System.Threading.Tasks.Task.FromResult({ Generation = 1L; Failure = None }))
            (fun bound ->
                observed <- Some bound
                System.Threading.Tasks.Task.FromResult(()))
            expected

    task.GetAwaiter().GetResult()

    test <@ observed = Some expected @>

// ============================================================================
// isTruthyEnv tests
// ============================================================================

// The isTruthyEnv / countReferences / dumpProjectOptions tests below are pure
// synchronous micro-tests (env reads, string counting, small file writes) that
// finish in microseconds. Their Fact(Timeout) is only a backstop against a
// hypothetical hang. The former 1000ms cap was tight enough to be CANCELED on a
// slow / loaded CI runner (JIT + parallel-class contention), so it's raised to
// the suite's standard 15000ms — still bounds a true infinite loop without
// flaking under load.
[<Fact(Timeout = 15000)>]
let ``isTruthyEnv returns false when unset`` () =
    let var = "FSHW_TEST_TRUTHY_" + string (Guid.NewGuid())
    test <@ isTruthyEnv var = false @>

[<Fact(Timeout = 15000)>]
let ``isTruthyEnv returns false for empty string`` () =
    let var = "FSHW_TEST_TRUTHY_" + string (Guid.NewGuid())
    withEnv var (Some "") (fun () -> test <@ isTruthyEnv var = false @>)

[<Fact(Timeout = 15000)>]
let ``isTruthyEnv returns false for 0`` () =
    let var = "FSHW_TEST_TRUTHY_" + string (Guid.NewGuid())
    withEnv var (Some "0") (fun () -> test <@ isTruthyEnv var = false @>)

[<Fact(Timeout = 15000)>]
let ``isTruthyEnv returns false for false case-insensitive`` () =
    let var = "FSHW_TEST_TRUTHY_" + string (Guid.NewGuid())
    withEnv var (Some "FaLsE") (fun () -> test <@ isTruthyEnv var = false @>)

[<Fact(Timeout = 15000)>]
let ``isTruthyEnv returns true for 1`` () =
    let var = "FSHW_TEST_TRUTHY_" + string (Guid.NewGuid())
    withEnv var (Some "1") (fun () -> test <@ isTruthyEnv var = true @>)

[<Fact(Timeout = 15000)>]
let ``isTruthyEnv trims whitespace`` () =
    let var = "FSHW_TEST_TRUTHY_" + string (Guid.NewGuid())
    withEnv var (Some "  true  ") (fun () -> test <@ isTruthyEnv var = true @>)

// ============================================================================
// countReferences tests
// ============================================================================

[<Fact(Timeout = 15000)>]
let ``countReferences counts -r: prefixes`` () =
    let opts = [| "-r:/a.dll"; "--nowarn:42"; "-r:/b.dll"; "-r:/c.dll" |]
    test <@ countReferences opts = 3 @>

[<Fact(Timeout = 15000)>]
let ``countReferences returns 0 when no references`` () =
    test <@ countReferences [| "--nowarn:42" |] = 0 @>
    test <@ countReferences [||] = 0 @>

// ============================================================================
// dumpProjectOptions tests
// ============================================================================

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``dumpProjectOptions writes options file`` () =
    withTempDir "dump-opts" (fun tmp ->
        let opts =
            makeProjectOptions
                "/tmp/Foo.fsproj"
                [ "/tmp/A.fs"; "/tmp/B.fs" ]
                [ "-r:/nuget/A.dll"; "--nowarn:42"; "-r:/nuget/B.dll" ]

        dumpProjectOptions tmp opts
        let written = File.ReadAllText(Path.Combine(tmp, "Foo.opts.txt"))
        test <@ written.Contains "# Project: /tmp/Foo.fsproj" @>
        test <@ written.Contains "/tmp/A.fs" @>
        test <@ written.Contains "-r:/nuget/A.dll" @>
        test <@ written.Contains "--nowarn:42" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``dumpProjectOptions handles empty options`` () =
    withTempDir "dump-opts" (fun tmp ->
        let opts = makeProjectOptions "/tmp/Empty.fsproj" [] []
        dumpProjectOptions tmp opts
        test <@ File.Exists(Path.Combine(tmp, "Empty.opts.txt")) @>)

[<Fact(Timeout = 15000)>]
let ``dumpProjectOptions swallows IO errors`` () =
    // logDir does not exist and is not a directory — WriteAllLines will fail.
    let bogusDir =
        Path.Combine(FsHotWatch.TestRoots.TestRoot.freshPath "does-not-exist", "nope")

    let opts = makeProjectOptions "/tmp/X.fsproj" [] [ "-r:/a.dll" ]
    // Should not throw — errors are logged at debug level.
    dumpProjectOptions bogusDir opts

// ---------------------------------------------------------------------------
// formatElapsed / formatPluginWait — the [wait] log formatter
// ---------------------------------------------------------------------------
//
// Regression: a daemon stuck waiting on test-prune emitted
// `Waiting for plugins: test-prune (since 04/24/2026 19:00:39)` every 10s
// for 26+ minutes with no indication of WHICH test subprocess was still
// running. The new formatter includes subtask labels + per-task elapsed so a
// stuck daemon is diagnosable from a single log line.

[<Fact>]
let ``formatElapsed shows seconds under 1 minute`` () =
    test <@ FsHotWatch.Daemon.formatElapsed (TimeSpan.FromSeconds 45.0) = "45s" @>
    test <@ FsHotWatch.Daemon.formatElapsed (TimeSpan.FromSeconds 0.0) = "0s" @>

[<Fact>]
let ``formatElapsed shows minutes + seconds between 1 minute and 1 hour`` () =
    test <@ FsHotWatch.Daemon.formatElapsed (TimeSpan.FromSeconds 75.0) = "1m 15s" @>
    test <@ FsHotWatch.Daemon.formatElapsed (TimeSpan.FromSeconds 185.0) = "3m 5s" @>

[<Fact>]
let ``formatElapsed shows hours + minutes past 1 hour`` () =
    let ts = TimeSpan(1, 12, 30) // 1h 12m 30s
    test <@ FsHotWatch.Daemon.formatElapsed ts = "1h 12m" @>

[<Fact>]
let ``formatPluginWait shows only plugin name + elapsed when no subtasks`` () =
    let now = DateTime(2026, 4, 24, 19, 30, 0)
    let since = DateTime(2026, 4, 24, 19, 29, 15)

    let formatted = FsHotWatch.Daemon.formatPluginWait now "test-prune" since []
    test <@ formatted = "test-prune (45s)" @>

[<Fact>]
let ``formatPluginWait includes subtask labels + elapsed when present`` () =
    // The diagnostic line from a stuck daemon should show each in-flight
    // subtask so the user can tell what's still running.
    let now = DateTime(2026, 4, 24, 19, 30, 0)
    let since = DateTime(2026, 4, 24, 19, 0, 0) // 30m ago

    let subtasks =
        [ "Intelligence.Tests.Unit", DateTime(2026, 4, 24, 19, 18, 0) // 12m
          "Intelligence.Tests.Database", DateTime(2026, 4, 24, 19, 20, 0) ] // 10m

    let formatted = FsHotWatch.Daemon.formatPluginWait now "test-prune" since subtasks

    test <@ formatted.Contains("test-prune (30m 0s)") @>
    test <@ formatted.Contains("Intelligence.Tests.Unit 12m 0s") @>
    test <@ formatted.Contains("Intelligence.Tests.Database 10m 0s") @>

// ============================================================================
// F12 + F13 (audit 2026-05-02): mailbox-loop guards + processBatch/performScan
// broad catches in Daemon.fs. See docs/plans/2026-05-02-error-handling-audit.md
// ============================================================================

/// F12: ScanSignal's mailbox loop previously wrapped its typed pattern-match
/// in `with ex -> log; loop state`, silently swallowing programming bugs in a
/// daemon-internal control-plane component. The fix dropped that catch and
/// surfaces unhandled exceptions through the agent's Error event, exposed as
/// `AgentCrashed`. We inject a synthetic fault via the internal
/// `RaiseFaultForTest` seam (production messages don't have a natural failure
/// mode — the catch was guarding against future programming bugs) and assert
/// the event fires instead of being swallowed.
[<Fact(Timeout = 5000)>]
let ``F12: ScanSignal programming-bug surfaces via AgentCrashed instead of being swallowed`` () =
    let scanSignal = FsHotWatch.Daemon.ScanSignal()

    let crashed =
        System.Threading.Tasks.TaskCompletionSource<exn>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    use _ =
        scanSignal.AgentCrashed.Subscribe(fun ex -> crashed.TrySetResult(ex) |> ignore)

    let bug =
        InvalidOperationException("simulated programming bug inside ScanSignal loop")

    scanSignal.RaiseFaultForTest(bug)

    let observed = crashed.Task.Wait(TimeSpan.FromSeconds(2.0))
    test <@ observed @>
    test <@ obj.ReferenceEquals(crashed.Task.Result, bug) @>

/// F13: `runDaemonStep` is the single hoisted failure-handler that
/// `processBatch`/`performScan` call sites now route through, so the broad-
/// catch policy lives in one place rather than three inline `with ex ->` arms.
/// Two contracts to verify:
///   1. OperationCanceledException is NOT swallowed — cancellation is a normal
///      signal, not a daemon failure, and the inner code paths rely on it
///      bubbling to break out of async pipelines.
///   2. Other exceptions are admitted (logged + returned as `Error`) so the
///      caller can fall back to idle without crashing the daemon.
[<Fact(Timeout = 5000)>]
let ``F13: runDaemonStep lets OperationCanceledException propagate (cancellation is not failure)`` () =
    let cancelling: Async<int> =
        async { return raise (OperationCanceledException("simulated cancel")) }

    let work = FsHotWatch.Daemon.runDaemonStep "test-step" cancelling

    let ex =
        Assert.ThrowsAny<OperationCanceledException>(fun () -> Async.RunSynchronously(work) |> ignore)

    test <@ ex.Message.Contains("simulated cancel") @>

[<Fact(Timeout = 5000)>]
let ``F13: runDaemonStep returns Error for unexpected exceptions and admits the original instance`` () =
    let bug = InvalidOperationException("simulated processBatch bug")
    let failing: Async<int> = async { return raise bug }

    let result =
        Async.RunSynchronously(FsHotWatch.Daemon.runDaemonStep "test-step" failing)

    match result with
    | Ok _ -> Assert.Fail("expected Error result for unexpected exception")
    | Result.Error ex -> test <@ obj.ReferenceEquals(ex, bug) @>

[<Fact(Timeout = 5000)>]
let ``F13: runDaemonStep returns Ok with the work result on success`` () =
    let work: Async<int> = async { return 42 }

    let result =
        Async.RunSynchronously(FsHotWatch.Daemon.runDaemonStep "test-step" work)

    match result with
    | Ok v -> test <@ v = 42 @>
    | Result.Error ex -> Assert.Fail($"expected Ok 42, got Error {ex}")

// ===========================================================================
// resolveAffectedProjects — routes a project-tier change batch to the set of
// known projects whose FCS state should be scoped-invalidated, or None when a
// full re-discovery is the only safe response.
// ===========================================================================

[<Fact(Timeout = 5000)>]
let ``resolveAffectedProjects maps a known .fsproj edit to that project`` () =
    let known = [ "/repo/src/A/A.fsproj"; "/repo/src/B/B.fsproj" ]

    let result =
        FsHotWatch.Daemon.resolveAffectedProjects known [ "/repo/src/A/A.fsproj" ]

    match result with
    | Some [ one ] -> test <@ one.Replace('\\', '/').EndsWith("/A/A.fsproj") @>
    | other -> Assert.Fail($"expected Some [A.fsproj], got %A{other}")

[<Fact(Timeout = 5000)>]
let ``resolveAffectedProjects maps obj/project.assets.json to its owning project`` () =
    let known = [ "/repo/src/A/A.fsproj"; "/repo/src/B/B.fsproj" ]

    let result =
        FsHotWatch.Daemon.resolveAffectedProjects known [ "/repo/src/A/obj/project.assets.json" ]

    match result with
    | Some [ one ] -> test <@ one.Replace('\\', '/').EndsWith("/A/A.fsproj") @>
    | other -> Assert.Fail($"expected Some [A.fsproj], got %A{other}")

[<Fact(Timeout = 5000)>]
let ``resolveAffectedProjects returns None for a .props change (repo-wide)`` () =
    let known = [ "/repo/src/A/A.fsproj" ]
    test <@ FsHotWatch.Daemon.resolveAffectedProjects known [ "/repo/Directory.Build.props" ] = None @>

[<Fact(Timeout = 5000)>]
let ``resolveAffectedProjects returns None when any path is repo-wide even if others map`` () =
    let known = [ "/repo/src/A/A.fsproj" ]

    let changed = [ "/repo/src/A/A.fsproj"; "/repo/Directory.Build.props" ]

    test <@ FsHotWatch.Daemon.resolveAffectedProjects known changed = None @>

[<Fact(Timeout = 5000)>]
let ``resolveAffectedProjects returns None for an unknown (new) project`` () =
    let known = [ "/repo/src/A/A.fsproj" ]
    test <@ FsHotWatch.Daemon.resolveAffectedProjects known [ "/repo/src/New/New.fsproj" ] = None @>

[<Fact(Timeout = 5000)>]
let ``resolveAffectedProjects returns None for assets.json under an unknown project`` () =
    let known = [ "/repo/src/A/A.fsproj" ]

    test <@ FsHotWatch.Daemon.resolveAffectedProjects known [ "/repo/src/New/obj/project.assets.json" ] = None @>

[<Fact(Timeout = 5000)>]
let ``resolveAffectedProjects dedups .fsproj and its assets.json to one project`` () =
    let known = [ "/repo/src/A/A.fsproj" ]

    let changed = [ "/repo/src/A/A.fsproj"; "/repo/src/A/obj/project.assets.json" ]

    match FsHotWatch.Daemon.resolveAffectedProjects known changed with
    | Some [ _ ] -> ()
    | other -> Assert.Fail($"expected a single deduped project, got %A{other}")

// === Item 4: fsproj fingerprint vs discovery roots ===
//
// Reviewer claim (REFUTED): "repos with fsproj outside src/+tests/ get
// cold-scan fingerprint misses → full MSBuild re-evaluation every scan."
// The fingerprint is computed over the SAME discovery roots that
// discoverAndRegisterProjects enumerates, so a project under examples/ is
// invisible to both — the fingerprint is stable across scans and performScan's
// `currentFingerprint <> state.LastFingerprint` guard correctly skips
// re-evaluation. This test pins that stability.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``fsproj fingerprint is stable across scans when projects exist outside discovery roots`` () =
    withTempDir "fingerprint-stability" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src", "A")
        let examplesDir = Path.Combine(tmpDir, "examples", "B")
        Directory.CreateDirectory(srcDir) |> ignore
        Directory.CreateDirectory(examplesDir) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "A.fsproj"), "<Project />")
        File.WriteAllText(Path.Combine(examplesDir, "B.fsproj"), "<Project />")

        let fp1 = FsHotWatch.Daemon.fingerprintFsprojFiles tmpDir []
        let fp2 = FsHotWatch.Daemon.fingerprintFsprojFiles tmpDir []

        // Stable: a second scan over an unchanged repo sees the identical
        // fingerprint, so MSBuild re-evaluation is skipped (not "every scan").
        test <@ fp1 = fp2 @>
        // The in-roots project is fingerprinted...
        test <@ fp1 |> Set.exists (fun (p, _) -> p.EndsWith("A.fsproj")) @>
        // ...and the out-of-roots project is invisible to the fingerprint,
        // exactly as it is invisible to discovery (consistent, not a miss).
        test <@ fp1 |> Set.forall (fun (p, _) -> not (p.Contains("examples"))) @>)

// Real divergence found while characterizing the (refuted) claim above: the
// fingerprint used only the generated-path obj/bin filter while discovery
// applies the user's `.fshw.json` exclude patterns. A user-excluded fsproj was
// therefore fingerprinted, so editing it churned the fingerprint and triggered
// a spurious full MSBuild re-discovery of a project that discovery would never
// register. The fingerprint now shares discovery's exclude semantics.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``fsproj fingerprint applies user exclude patterns like discovery does`` () =
    withTempDir "fingerprint-excludes" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src", "A")
        let vendorDir = Path.Combine(tmpDir, "src", "Vendor")
        Directory.CreateDirectory(srcDir) |> ignore
        Directory.CreateDirectory(vendorDir) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "A.fsproj"), "<Project />")
        File.WriteAllText(Path.Combine(vendorDir, "V.fsproj"), "<Project />")

        let excludes = [ "src/Vendor/" ]
        let fp = FsHotWatch.Daemon.fingerprintFsprojFiles tmpDir excludes

        // The registered project is fingerprinted; the excluded one is not, so
        // editing it cannot trigger a spurious re-discovery.
        test <@ fp |> Set.exists (fun (p, _) -> p.EndsWith("A.fsproj")) @>
        test <@ fp |> Set.forall (fun (p, _) -> not (p.Contains("Vendor"))) @>

        // And the fingerprint must still react to edits of NON-excluded projects.
        File.WriteAllText(Path.Combine(srcDir, "A.fsproj"), "<Project><PropertyGroup /></Project>")
        let after = FsHotWatch.Daemon.fingerprintFsprojFiles tmpDir excludes
        test <@ fp <> after @>)

// A tool that rewrites a project file with the bytes it already held — a checkout, a
// restore, a formatter — changes nothing MSBuild evaluates. Read as a change, it
// re-discovered the workspace and replaced the model under a running scan.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``fsproj fingerprint ignores a rewrite of the same bytes and sees a content change`` () =
    withTempDir "fingerprint-content" (fun tmpDir ->
        let project = Path.Combine(tmpDir, "src", "A", "A.fsproj")
        Directory.CreateDirectory(Path.GetDirectoryName project) |> ignore
        File.WriteAllText(project, "<Project />")

        let before = FsHotWatch.Daemon.fingerprintFsprojFiles tmpDir []
        File.SetLastWriteTimeUtc(project, DateTime.UtcNow.AddMinutes 5.0)
        test <@ FsHotWatch.Daemon.fingerprintFsprojFiles tmpDir [] = before @>

        File.WriteAllText(project, "<Project><PropertyGroup /></Project>")
        test <@ FsHotWatch.Daemon.fingerprintFsprojFiles tmpDir [] <> before @>)

// AUTOMATION-1561: MSBuild evaluates more than the project files. A root build file
// (`VerdictInputs.ToolKnownRootFileNames`) or a Directory.Build file imported between a
// project and the root changes what every project compiles, so it moves the fingerprint; a
// file no project reads does not.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the fingerprint sees root build files and imported Directory.Build files, not other files`` () =
    withTempDir "fingerprint-build-files" (fun tmpDir ->
        let project = Path.Combine(tmpDir, "src", "A", "A.fsproj")
        Directory.CreateDirectory(Path.GetDirectoryName project) |> ignore
        File.WriteAllText(project, "<Project />")

        let write (relative: string) (text: string) =
            File.WriteAllText(Path.Combine(tmpDir, relative), text)

        write "Directory.Build.props" "<Project />"
        write "global.json" "{}"
        write "README.md" "a"
        write (Path.Combine("src", "Directory.Build.targets")) "<Project />"

        let fingerprint () =
            FsHotWatch.Daemon.fingerprintFsprojFiles tmpDir []

        let before = fingerprint ()

        // Negative control: a file no project compiles from moves nothing.
        write "README.md" "b"
        test <@ fingerprint () = before @>

        write "Directory.Build.props" "<Project><PropertyGroup /></Project>"
        let afterRootProps = fingerprint ()
        test <@ afterRootProps <> before @>

        write "global.json" "{ \"sdk\": {} }"
        let afterGlobalJson = fingerprint ()
        test <@ afterGlobalJson <> afterRootProps @>

        write (Path.Combine("src", "Directory.Build.targets")) "<Project><Target Name=\"X\" /></Project>"
        test <@ fingerprint () <> afterGlobalJson @>)

// AUTOMATION-1561, the daemon end to end: these tests run no watcher, so every edit below is
// one whose watcher event was missed. A forced scan after a root Directory.Build.props edit
// re-discovers (loads the workspace again), as it does after a project file edit; a file no
// project reads leaves the earlier discovery standing.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a forced scan re-discovers after an unreported root Directory.Build.props edit, as after a project edit`` () =
    withTempDir "rediscover-root-props" (fun tmpDir ->
        let sourceDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(sourceDir) |> ignore
        let projectPath = Path.Combine(sourceDir, "Probe.fsproj")
        File.WriteAllText(projectPath, "<Project />")
        let props = Path.Combine(tmpDir, "Directory.Build.props")
        File.WriteAllText(props, "<Project />")
        let readme = Path.Combine(tmpDir, "README.md")
        File.WriteAllText(readme, "a")
        let loader = CountingWorkspaceLoader([ minimalLoadedProject projectPath ])

        use daemon =
            Daemon.createWithWorkspaceLoader
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects ->
                    projects
                    |> List.map (fun project -> makeProjectOptions project.ProjectFileName [] []))

        daemon.ScanAll() |> Async.RunSynchronously
        let afterFirst = loader.Loads

        File.WriteAllText(readme, "b")
        daemon.ScanAll() |> Async.RunSynchronously
        let afterReadme = loader.Loads
        test <@ afterReadme = afterFirst @>

        File.WriteAllText(props, "<Project><PropertyGroup><X>1</X></PropertyGroup></Project>")
        daemon.ScanAll() |> Async.RunSynchronously
        let afterProps = loader.Loads
        test <@ afterProps = afterFirst + 1 @>

        // Positive control: a project file edit re-discovers too.
        File.WriteAllText(projectPath, "<Project><PropertyGroup /></Project>")
        daemon.ScanAll() |> Async.RunSynchronously
        let afterProject = loader.Loads
        test <@ afterProject = afterProps + 1 @>)

// ============================================================================
// the rename pruning that stops a vanished path being analysed
// ============================================================================

[<Fact>]
let ``a renamed file leaves the scan set — the old path is vanished, the new one is not`` () =
    // The actual trigger. Before the fix a rename left the old path
    // registered, FCS was asked to parse a file that cannot be opened, and the
    // resulting finding was keyed to a path nothing would ever check again — so
    // the gate stayed red until the daemon was stopped, which is the one command
    // the docs tell you not to run.
    let oldPath = "/repo/src/OldName.fs"
    let newPath = "/repo/src/NewName.fs"
    let onDisk = set [ newPath; "/repo/src/Untouched.fs" ]

    let files, vanished =
        partitionVanished onDisk.Contains [ oldPath; newPath; "/repo/src/Untouched.fs" ]

    // The property that matters: the scan never sees the dead path. Clearing
    // AFTER scanning would leave the finding standing, and a scan that saw the
    // path is a scan the clear did not precede — so this catches a reordering,
    // not merely a missing filter.
    test <@ not (List.contains oldPath files) @>
    test <@ List.contains oldPath vanished @>

    // And the rename's destination is scanned rather than swept out with it.
    test <@ List.contains newPath files @>
    test <@ not (List.contains newPath vanished) @>

[<Fact>]
let ``nothing vanishes when every registered file is still on disk`` () =
    // Without this, a partition that reported EVERYTHING as vanished would pass
    // the test above while clearing the findings of every file in the repository
    // on each scan — a far worse failure than the one being fixed, and invisible
    // from the refusal side alone.
    let registered = [ "/repo/src/A.fs"; "/repo/src/B.fs"; "/repo/tests/C.fs" ]
    let files, vanished = partitionVanished (fun _ -> true) registered

    test <@ files = registered @>
    test <@ List.isEmpty vanished @>

[<Fact>]
let ``a deleted file is pruned the same way a renamed one is`` () =
    // The fix is existence-based rather than rename-aware on purpose: the
    // fsproj-fingerprint path does not fire for a glob-matched file whose
    // removal leaves every project file byte-identical, so existence is the
    // backstop that does not depend on how the removal happened to touch them.
    let deleted = "/repo/src/Gone.fs"

    let files, vanished =
        partitionVanished (fun p -> p <> deleted) [ deleted; "/repo/src/Stays.fs" ]

    test <@ vanished = [ deleted ] @>
    test <@ files = [ "/repo/src/Stays.fs" ] @>

// --- a scan dispatches each file once, across tiers as well as within one ---

[<Fact>]
let ``a file reached through two different tiers is dispatched by the first of them`` () =
    // The defect this pins: the per-tier thunk dictionary collapses a file shared by
    // two projects in the SAME tier, and cannot see one shared across tiers, so the
    // file is checked and emitted twice and the scan reports checking more files than
    // it registered.
    let shared = AbsFilePath.create "/repo/tests/Unit/TestHelpers.fs"
    let ownFile = AbsFilePath.create "/repo/tests/Unit/UnitTests.fs"
    let downstream = AbsFilePath.create "/repo/tests/Integration/IntegrationTests.fs"

    // Tier 0 owns the shared helper.
    let tier0, afterTier0 = Daemon.freshForTier Set.empty [ ownFile; shared ]
    // Tier 1 links the same helper in via a Compile Include/Link.
    let tier1, _ = Daemon.freshForTier afterTier0 [ downstream; shared ]

    test <@ tier0 = [ ownFile; shared ] @>
    test <@ tier1 = [ downstream ] @>

    // The whole point, stated as the scan states it: dispatched never exceeds distinct.
    let dispatched = tier0 @ tier1
    test <@ dispatched.Length = 3 @>
    test <@ dispatched = List.distinct dispatched @>

[<Fact>]
let ``two projects in the same tier still collapse a file they share`` () =
    // A positive control for the behaviour that already worked: the fix must not be
    // purchased by breaking within-tier collapsing, which the thunk dictionary used to
    // provide on its own.
    let shared = AbsFilePath.create "/repo/src/Shared.fs"
    let a = AbsFilePath.create "/repo/src/A.fs"
    let b = AbsFilePath.create "/repo/src/B.fs"

    let firstProject, afterFirst = Daemon.freshForTier Set.empty [ a; shared ]
    let secondProject, _ = Daemon.freshForTier afterFirst [ b; shared ]

    test <@ firstProject = [ a; shared ] @>
    test <@ secondProject = [ b ] @>

[<Fact>]
let ``a tier of entirely new files dispatches all of them, in order`` () =
    // Without this, a helper that simply returned [] would satisfy every
    // no-duplicates assertion above while checking nothing at all — a far worse
    // failure than the one being fixed, and invisible from the duplicate side alone.
    let files =
        [ "/repo/src/A.fs"; "/repo/src/B.fs"; "/repo/src/C.fs" ]
        |> List.map AbsFilePath.create

    let fresh, seen = Daemon.freshForTier Set.empty files

    test <@ fresh = files @>
    test <@ Set.count seen = 3 @>

[<Fact>]
let ``a file an earlier tier never claimed is still available to a later one`` () =
    // The deps-freshness gate refuses whole projects. Those files are never
    // dispatched, so they must not be recorded as claimed either, or a later tier
    // whose project passes the gate would silently skip them and the scan would
    // report them unchecked.
    let refused = AbsFilePath.create "/repo/src/GatedOut.fs"
    let dispatched = AbsFilePath.create "/repo/src/Dispatched.fs"

    // Only the dispatched project's files are threaded through the claim set.
    let _, afterGatedTier = Daemon.freshForTier Set.empty [ dispatched ]
    let laterTier, _ = Daemon.freshForTier afterGatedTier [ refused ]

    test <@ laterTier = [ refused ] @>

[<Fact>]
let ``a file another project claimed is still checked in this project's context, for its record only`` () =
    // AUTOMATION-1606: a check record is keyed by the API signature of every earlier file
    // of ITS project. A shared file checked only under the project that claimed it has no
    // record in the other project's context, so nothing after it there could be filed.
    let shared = AbsFilePath.create "/repo/src/Shared.fs"
    let a = AbsFilePath.create "/repo/src/A.fs"
    let b = AbsFilePath.create "/repo/src/B.fs"

    let first = Daemon.claimForScan Set.empty [ shared; a ]
    let second = Daemon.claimForScan first.Claimed [ shared; b ]

    test <@ (first.Published, first.RecordOnly) = ([ shared; a ], []) @>
    test <@ (second.Published, second.RecordOnly) = ([ b ], [ shared ]) @>
    test <@ second.Claimed = Set.ofList [ shared; a; b ] @>

// --- a scoped invalidation says WHICH projects, not just how many ---

[<Fact>]
let ``a scoped invalidation names the projects it invalidated`` () =
    // "2 changed + 14 dependent" cost a reader on another machine a 45-minute
    // re-run at DEBUG to learn WHICH two, from paths this call site already holds.
    let rendered =
        Daemon.describeChangedProjects
            "/repo"
            [ "/repo/src/Intelligence/Intelligence.fsproj"
              "/repo/src/Shared/Shared.fsproj" ]

    test <@ rendered = " [src/Intelligence/Intelligence.fsproj, src/Shared/Shared.fsproj]" @>

[<Fact>]
let ``two projects sharing a file name stay distinguishable`` () =
    // Reported repo-relative rather than by file name on purpose. A basename that
    // merges two subjects is how a report becomes WRONG rather than merely coarse —
    // the same collision that puts a caveat on every basename-matched measurement.
    let rendered =
        Daemon.describeChangedProjects "/repo" [ "/repo/a/Tests.fsproj"; "/repo/b/Tests.fsproj" ]

    test <@ rendered = " [a/Tests.fsproj, b/Tests.fsproj]" @>

[<Fact>]
let ``a wide invalidation names some and says how many it elided`` () =
    // A tree-wide invalidation must not turn one log line into a screenful, and must
    // not truncate SILENTLY either — a reader who cannot tell a list was cut will
    // read the shown set as the whole set.
    let projects = [ for i in 1..12 -> $"/repo/p%d{i}/P%d{i}.fsproj" ]
    let rendered = Daemon.describeChangedProjects "/repo" projects

    test <@ rendered.Contains "p1/P1.fsproj" @>
    test <@ rendered.Contains "p8/P8.fsproj" @>
    test <@ not (rendered.Contains "p9/P9.fsproj") @>
    test <@ rendered.EndsWith ", and 4 more]" @>

[<Fact>]
let ``no changed projects renders nothing at all`` () =
    // The fragment is spliced into a sentence, so the empty case has to contribute
    // no text rather than an empty bracket pair.
    test <@ Daemon.describeChangedProjects "/repo" [] = "" @>

[<Fact>]
let ``a project outside the repo root keeps its absolute path`` () =
    // Relativising something outside the root yields a ladder of `..` segments that
    // is longer and harder to read than the path it replaced.
    let rendered = Daemon.describeChangedProjects "/repo" [ "/elsewhere/Other.fsproj" ]

    test <@ rendered = " [/elsewhere/Other.fsproj]" @>

// --- per-scan measurement is emitted and comparable ---

[<Fact(Timeout = 60000)>]
let ``five scan generations emit five parseable, fittable measurement records`` () =
    // The requirement is a measurement a LATER RUN CAN COMPARE, over at least
    // five generations. This drives the real scan path five times and reads the
    // record back the way a later run would: from
    // `<repoRoot>/.fshw/scan-metrics.jsonl`, through the same parser.
    withTempDir "scan-metrics-daemon" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        use daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions

        for _ in 1..5 do
            daemon.ScanAll() |> Async.RunSynchronously

        let series =
            FsHotWatch.ScanMetrics.readSeries (FsHotWatch.ScanMetrics.recordPath tmpDir)

        test <@ series |> List.map (fun s -> s.Generation) = [ 1L; 2L; 3L; 4L; 5L ] @>
        // The first scan is the cold one; every later scan is forced.
        test <@ series |> List.map (fun s -> s.Kind) = [ "cold"; "forced"; "forced"; "forced"; "forced" ] @>
        // Every record carries a live process reading, so the series is fittable.
        test <@ series |> List.forall (fun s -> s.RssBytes > 0L && s.ManagedBytes > 0L) @>
        // A quiet scan needs no retries at all — the amplification floor.
        test <@ series |> List.forall (fun s -> s.RetryRounds = 0 && s.FilesUnchecked = 0) @>

        // And the fit is a NUMBER, not an impression: with data present it is
        // never `NotEnoughData`, whichever side of the bound it lands on.
        match FsHotWatch.ScanMetrics.fitRetention FsHotWatch.ScanMetrics.DefaultRetentionBound series with
        | FsHotWatch.ScanMetrics.RetentionVerdict.NotEnoughData n ->
            failwith $"five generations fitted as NotEnoughData %d{n}"
        | FsHotWatch.ScanMetrics.RetentionVerdict.WithinBound(slope, bound)
        | FsHotWatch.ScanMetrics.RetentionVerdict.ExceedsBound(slope, bound) ->
            test <@ bound = FsHotWatch.ScanMetrics.DefaultRetentionBound @>
            test <@ Double.IsFinite slope @>)

[<Fact(Timeout = 60000)>]
let ``a scan's measurement record says whether the daemon ran a check-result cache`` () =
    // 0 hits / 0 misses is what both a cacheless daemon and an idle cache record; the
    // record has to carry which one it was.
    // A running cache nothing was looked up in still says why nothing missed: every
    // reason at 0, no moved outputs (AUTOMATION-1816).
    let idleCache: FsHotWatch.CheckCacheTally.CacheMissReasons =
        { NoKey = 0L
          NoEntry = 0L
          ParseOnly = 0L
          OutputsMoved = 0L
          TopMovedOutputs = [] }

    let runningWith referencesKey =
        FsHotWatch.InMemoryCheckCache.CheckCacheSetup.On(
            FsHotWatch.InMemoryCheckCache.InMemoryCheckCache(
                FsHotWatch.InMemoryCheckCache.CacheCapacity.WorkingSet,
                fun _ -> true
            ),
            None,
            None,
            referencesKey
        )

    let noAlternatives: FsHotWatch.CheckCacheTally.NoEntryAlternatives =
        { SignatureUnchanged = 0L
          ReferencesUnchanged = 0L
          Unknown = 0L }

    // With the references key in shadow, the daemon records what it verified (AUTOMATION-1816
    // step 2): nothing here, so every count at 0.
    let idleShadow: FsHotWatch.CheckCacheTally.ReferencesShadowScan =
        { Agreed = 0L
          Disagreements = []
          Unverified =
            { NoCachedVerdict = 0L
              NoColdVerdict = 0L }
          HeldBytesPeak = 0L }

    let cases =
        [ FsHotWatch.InMemoryCheckCache.CheckCacheSetup.Off, FsHotWatch.ScanMetrics.CheckCacheRecord.Off
          runningWith FsHotWatch.InMemoryCheckCache.ReferencesKey.Off,
          FsHotWatch.ScanMetrics.CheckCacheRecord.On(
              idleCache,
              noAlternatives,
              FsHotWatch.ScanMetrics.ReferencesShadowRecord.NotRun
          )
          runningWith (
              FsHotWatch.InMemoryCheckCache.ReferencesKey.Shadow FsHotWatch.InMemoryCheckCache.NightlyShadow.Off
          ),
          FsHotWatch.ScanMetrics.CheckCacheRecord.On(
              idleCache,
              noAlternatives,
              FsHotWatch.ScanMetrics.ReferencesShadowRecord.Ran idleShadow
          ) ]

    for setup, expected in cases do
        withTempDir "scan-metrics-cache-flag" (fun tmpDir ->
            Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

            use daemon =
                Daemon.createWith
                    nullChecker
                    tmpDir
                    { oneShotDaemonOptions with
                        CheckCache = setup }

            daemon.ScanAll() |> Async.RunSynchronously

            let series =
                FsHotWatch.ScanMetrics.readSeries (FsHotWatch.ScanMetrics.recordPath tmpDir)

            test <@ series |> List.map (fun s -> s.CheckCache) = [ expected ] @>)

// --- timing attribution rework: the scan and discovery are named phases ---

/// The cold scan is the largest phase a `check` waits on and no plugin owns it. After
/// a forced scan the daemon's ledger must carry it — and the startup before it — with
/// a scope the verdict can name and a non-zero elapsed. (Discovery is not provoked
/// here: the fixture has no `.fsproj`, so the fingerprint never changes; its bracket
/// is the same handle `DaemonPhasesTests` covers.)
[<Fact(Timeout = 60000)>]
let ``a forced scan records daemon.scan and daemon.startup phases on the ledger`` () =
    withTempDir "scan-phase" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let cts = new CancellationTokenSource()
        let pipeName = $"fshw-{Guid.NewGuid():N}"
        let daemon = Daemon.createWith nullChecker tmpDir oneShotDaemonOptions
        let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))
        daemon.Ready.Wait(TimeSpan.FromSeconds(10.0)) |> ignore

        try
            FsHotWatch.Cli.Program.forceScanAndWait FsHotWatch.Cli.Program.defaultIpcOps pipeName None
            |> ignore

            waitUntil (fun () -> daemon.GetScanGeneration() >= 1L) 20000

            let completedScans () =
                daemon.Host.Phases.Snapshot(DateTime.UtcNow)
                |> List.filter (fun r -> r.Scope = "daemon.scan" && r.Detail <> Some "in flight")

            waitUntil (fun () -> not (List.isEmpty (completedScans ()))) 20000

            match completedScans () with
            | scan :: _ ->
                test <@ scan.Elapsed > TimeSpan.Zero @>
                test <@ scan.Detail |> Option.exists (fun d -> d.Contains "scan: checked") @>
            | [] -> failwith "the forced scan left no daemon.scan phase on the ledger"

            let phases = daemon.Host.Phases.Snapshot(DateTime.UtcNow)

            test
                <@
                    phases
                    |> List.exists (fun r -> r.Scope = "daemon.startup" && r.Elapsed > TimeSpan.Zero)
                @>
        finally
            cts.Cancel()

            try
                task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
            with :? AggregateException ->
                ())

// `Completed` returns None both while an attempt is in flight and
// when nothing was ever discovered. A scan that cannot tell those apart reads an
// in-flight rediscovery as an empty project model and reports NO TESTS RAN, which
// a consumer can read as a pass. These pin that the two are now distinguishable.

[<Fact(Timeout = 15000)>]
let ``an unobserved coordinator is not the same answer as one that is rediscovering`` () =
    let coordinator = DiscoveryCoordinator()
    test <@ coordinator.Observation = ProjectModel.Observation.Unobserved @>

[<Fact(Timeout = 15000)>]
let ``THE RACE: a discovery in flight reports rediscovering, never an empty model`` () =
    let coordinator = DiscoveryCoordinator()

    let started =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let inFlight =
        coordinator.Run(fun () ->
            async {
                started.TrySetResult() |> ignore
                do! release.Task |> Async.AwaitTask

                return
                    { Discovered = 3
                      Loaded = 3
                      OptionsMapped = 3
                      Registered = 3 },
                    ()
            })
        |> Async.StartAsTask

    started.Task.GetAwaiter().GetResult()

    // Mid-flight: `Completed` is None — the pre-fix reading that looks like an
    // empty model. The observation says WHY it is None.
    test <@ coordinator.Completed = None @>

    match coordinator.Observation with
    | ProjectModel.Observation.Rediscovering generation -> test <@ generation > 0L @>
    | other -> failwith $"expected Rediscovering while discovery was in flight, got %A{other}"

    release.TrySetResult() |> ignore
    inFlight.GetAwaiter().GetResult()

    match coordinator.Observation with
    | ProjectModel.Observation.Available snapshot -> test <@ snapshot.Counts.Registered = 3 @>
    | other -> failwith $"expected Available once discovery completed, got %A{other}"

[<Fact(Timeout = 15000)>]
let ``a faulted discovery reports unobserved rather than a stale success`` () =
    let coordinator = DiscoveryCoordinator()

    coordinator.Run(fun () ->
        async {
            return
                { Discovered = 2
                  Loaded = 2
                  OptionsMapped = 2
                  Registered = 2 },
                ()
        })
    |> Async.RunSynchronously

    test <@ coordinator.Observation <> ProjectModel.Observation.Unobserved @>

    let faulting: Async<DiscoverySnapshot * unit> =
        async { return raise (InvalidOperationException "loader exploded") }

    Assert.Throws<InvalidOperationException>(fun () -> coordinator.Run(fun () -> faulting) |> Async.RunSynchronously)
    |> ignore

    test <@ coordinator.Observation = ProjectModel.Observation.Unobserved @>

[<Fact(Timeout = 15000)>]
let ``the coordinator announces rediscovery before it announces a settled model`` () =
    let announced =
        System.Collections.Concurrent.ConcurrentQueue<ProjectModel.Observation>()

    let coordinator = DiscoveryCoordinator(announced.Enqueue)

    coordinator.Run(fun () ->
        async {
            return
                { Discovered = 1
                  Loaded = 1
                  OptionsMapped = 1
                  Registered = 1 },
                ()
        })
    |> Async.RunSynchronously

    let observed = announced.ToArray() |> List.ofArray

    match observed with
    | [ ProjectModel.Observation.Rediscovering _; ProjectModel.Observation.Available snapshot ] ->
        test <@ snapshot.Counts.Registered = 1 @>
    | other -> failwith $"expected rediscovering then available, got %A{other}"

let private discoveredOne: DiscoverySnapshot =
    { Discovered = 1
      Loaded = 1
      OptionsMapped = 1
      Registered = 1 }

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cohort cannot capture a settled model before it is published`` () =
    use availableEntered = new ManualResetEventSlim(false)
    use releaseAvailable = new ManualResetEventSlim(false)

    let coordinator =
        DiscoveryCoordinator(fun observation ->
            match observation with
            | ProjectModel.Observation.Available _ ->
                availableEntered.Set()
                releaseAvailable.Wait()
            | _ -> ())

    let run =
        coordinator.Run(fun () -> async { return discoveredOne, () })
        |> Async.StartAsTask

    try
        Assert.True(availableEntered.Wait(HangWait), "the attempt must announce its model")
        let captured = coordinator.Capture id |> Async.StartAsTask
        let first = Task.WhenAny(captured, Task.Delay 500).GetAwaiter().GetResult()
        // A cohort captured now could be dispatched before any plugin can observe the
        // model it was captured against.
        Assert.False(obj.ReferenceEquals(first, captured), "a capture ran before the model was published")
        releaseAvailable.Set()
        test <@ captured.GetAwaiter().GetResult() = (1L, Some discoveredOne) @>
    finally
        releaseAvailable.Set()
        run.GetAwaiter().GetResult()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a captured model refuses publication once any later attempt begins or settles`` () =
    let coordinator = DiscoveryCoordinator()
    let succeed () = async { return discoveredOne, () }
    coordinator.Run succeed |> Async.RunSynchronously
    let captured = coordinator.Capture id |> Async.RunSynchronously
    test <@ modelGenerationOf captured = Some 1L @>
    test <@ coordinator.WithCurrent(captured, fun () -> 42) = 42 @>

    let refuses epoch =
        Assert.Throws<ModelSupersededException>(fun () -> coordinator.WithCurrent(epoch, ignore))
        |> ignore

    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let pending =
        coordinator.Run(fun () ->
            async {
                entered.Set()
                release.Wait()
                return discoveredOne, ()
            })
        |> Async.StartAsTask

    Assert.True(entered.Wait(HangWait))
    // Same counts, but an attempt is between clear and completion.
    refuses captured
    release.Set()
    pending.GetAwaiter().GetResult()
    // Identical counts from a later attempt are still a different model.
    refuses captured

    let failing: Async<DiscoverySnapshot * unit> =
        async { return raise (InvalidOperationException "loader exploded") }

    let beforeFailure = coordinator.Capture id |> Async.RunSynchronously

    Assert.Throws<InvalidOperationException>(fun () -> coordinator.Run(fun () -> failing) |> Async.RunSynchronously)
    |> ignore

    refuses beforeFailure
    // With no completed model the epoch carries no generation to stamp.
    let unobserved = coordinator.Capture id |> Async.RunSynchronously
    test <@ modelGenerationOf unobserved = None @>
    test <@ coordinator.WithCurrent(unobserved, fun () -> true) @>

[<Fact(Timeout = 15000)>]
let ``the coordinator counts each publication it accepts and each stale one it refuses`` () =
    let coordinator = DiscoveryCoordinator()
    let succeed () = async { return discoveredOne, () }
    coordinator.Run succeed |> Async.RunSynchronously
    let old = coordinator.Capture id |> Async.RunSynchronously
    test <@ coordinator.Publications = ProjectModel.Publications.none @>
    let written = ResizeArray<int64>()
    coordinator.WithCurrent(old, fun () -> written.Add(fst old))
    // New work settles model 2; the old cohort then tries to publish twice.
    coordinator.Run succeed |> Async.RunSynchronously
    let current = coordinator.Capture id |> Async.RunSynchronously

    for _ in 1..2 do
        Assert.Throws<ModelSupersededException>(fun () -> coordinator.WithCurrent(old, fun () -> written.Add(fst old)))
        |> ignore

    coordinator.WithCurrent(current, fun () -> written.Add(fst current))
    test <@ coordinator.Publications = { Accepted = 2L; Refused = 2L } @>
    // Nothing the old cohort tried after model 2 settled was written.
    test <@ List.ofSeq written = [ fst old; fst current ] @>

[<Fact(Timeout = 90000)>]
let ``a change batch whose model changes on every attempt fails by name and keeps its source owed`` () =
    withTempDir "daemon-change-model-storm" (fun root ->
        let directory = Path.Combine(root, "src")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "Probe.fsproj")
        let source = Path.Combine(directory, "Probe.fs")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(source, "module Probe\nlet value = 1\n")
        let assets = FsHotWatch.DepsFreshness.assetsPath project
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{}")
        let checker = sharedChecker.Value

        let options =
            let scriptOptions, _ =
                scriptProjectOptions (
                    checker,
                    source,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText source)
                )
                |> Async.RunSynchronously

            { scriptOptions with
                ProjectFileName = project
                SourceFiles = [| source |] }

        let loaded =
            { minimalLoadedProject project with
                SourceFiles = [ source ] }

        let loader = SequencedWorkspaceLoader([ [ loaded ]; [ loaded ] ])
        loader.Resume(0)
        loader.Resume(1)
        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                root
                watchingDaemonOptions
                loader
                (fun _ -> [ options ])
                watcher

        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
        let storming = ref true
        let attempts = ref 0

        // Every attempt of the storm replaces the model after the attempt captured it,
        // exactly as a rediscovery racing each retry would.
        daemon.RegisterPreprocessor(
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "model-storm"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                    let files = repoFiles |> List.map FsHotWatch.RepoFiles.path

                    if storming.Value then
                        Interlocked.Increment(&attempts.contents) |> ignore
                        daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously

                    Ok
                        { Modified = []
                          Considered = files.Length
                          Failures = []
                          Evidence = "storm barrier" }

                member _.Dispose() = () }
        )

        let results = System.Collections.Concurrent.ConcurrentQueue<FileCheckResult>()
        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "storm-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | FileChecked result -> results.Enqueue result
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChecked; SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let deliver = callback.Value |> Option.get

        let stormFailure () =
            daemon.Host.WorkSnapshot.OperationFaults
            |> List.tryFind (fun (name, failure) ->
                name = "changes"
                && failure.Message.Contains("model kept changing during the batch"))

        try
            deliver (SourceChanged [ source ])

            Assert.True(
                SpinWait.SpinUntil((fun () -> (stormFailure ()).IsSome), TimeSpan.FromSeconds 30.0),
                "a batch superseded on every attempt must end in a named failed receipt"
            )

            Assert.True(
                SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0),
                "the failed batch must retire its ownership"
            )

            let stormAttempts = attempts.Value
            Assert.True(stormAttempts > 1, "the batch must retry before it gives up")
            Assert.Empty(seals.ToArray())

            // The storm is over. The same bytes arrive again: the content tracker has
            // already seen them, so only the owed admission can still run the source.
            storming.Value <- false

            let generation =
                match daemon.ProjectModel() with
                | ProjectModel.Observation.Available model -> Some model.Generation
                | other -> failwith $"the storm must settle on an available model, got %A{other}"

            deliver (SourceChanged [ source ])

            Assert.True(
                SpinWait.SpinUntil((fun () -> not seals.IsEmpty), TimeSpan.FromSeconds 30.0),
                "the next stable model must run the owed source"
            )

            Assert.True(SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0))

            let completed = Assert.Single(seals.ToArray())
            Assert.Equal(generation, completed.ModelGeneration)
            Assert.Contains(AbsFilePath.create source, completed.Files)
            Assert.Equal(stormAttempts, attempts.Value)
            Assert.True((stormFailure ()).IsNone, "a successful batch clears the storm failure")
        finally
            storming.Value <- false

            Assert.True(
                SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 30.0),
                "all change ownership must retire before fixture disposal"
            ))

[<Theory(Timeout = 45000)>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``a scan seals its cohort exactly once, with files or without`` (hasSource: bool) =
    withTempDir "daemon-scan-seal-count" (fun root ->
        let directory = Path.Combine(root, "src")
        Directory.CreateDirectory directory |> ignore
        let project = Path.Combine(directory, "Probe.fsproj")
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let source = Path.Combine(directory, "Probe.fs")
        let sources = if hasSource then [ source ] else []

        if hasSource then
            File.WriteAllText(source, "module Probe\nlet value = 1\n")

        let assets = FsHotWatch.DepsFreshness.assetsPath project
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{}")
        let checker = sharedChecker.Value

        let options =
            if hasSource then
                let scriptOptions, _ =
                    scriptProjectOptions (
                        checker,
                        source,
                        FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText source)
                    )
                    |> Async.RunSynchronously

                { scriptOptions with
                    ProjectFileName = project
                    SourceFiles = [| source |] }
            else
                makeProjectOptions project [] []

        let loaded =
            { minimalLoadedProject project with
                SourceFiles = sources }

        let loader = SequencedWorkspaceLoader([ [ loaded ]; [ loaded ] ])
        loader.Resume(0)
        loader.Resume(1)

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                root
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun _ -> [ options ])
                (fun _ _ _ _ _ -> failwith "this scan fixture must not construct a watcher")

        let seals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "seal-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        daemon.ScanAll() |> Async.RunSynchronously

        Assert.True(
            SpinWait.SpinUntil((fun () -> not daemon.Host.WorkSnapshot.IsBusy), TimeSpan.FromSeconds 15.0),
            "the scan's dispatch must retire before the seals are counted"
        )

        // One seal per scan: the answer about the model, whether or not any file was
        // dispatched. An empty model still gets one; a non-empty one does not get two.
        let sealed' = Assert.Single(seals.ToArray())
        Assert.Equal(sources.Length, sealed'.Files.Length)
        Assert.Equal(Some 1L, sealed'.ModelGeneration)

        daemon.ScanAll() |> Async.RunSynchronously

        Assert.True(
            SpinWait.SpinUntil((fun () -> seals.Count = 2), TimeSpan.FromSeconds 15.0),
            "a second scan seals its own cohort"
        ))

// ---------------------------------------------------------------------------
// The wedge detector reads OWNED work, not completed dispatches alone. A scan that is
// legitimately inside its supervisor deadline is working, however long it takes; one
// that is past it with nothing moving is the wedge the detector exists to name.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 60000)>]
let ``a scan blocked in discovery beyond the stall threshold is not a wedge`` () =
    withTempDir "daemon-scan-not-wedged" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "Blocked.fsproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let loader = BlockingWorkspaceLoader([])

        use daemon =
            Daemon.createWithWorkspaceLoader
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun _ -> [])

        let scan = Async.StartAsTask(daemon.ScanAll())

        try
            Assert.True(loader.Entered.Wait(HangWait), "the scan must enter controlled discovery")

            // The scan owns work and no plugin dispatch is completing, which is exactly
            // the shape the old detector called WEDGED. It is inside its deadline, so the
            // wait must simply keep waiting: a timeout here, not a wedge.
            let waiting =
                waitForAllTerminalCore
                    daemon.Host
                    (TimeSpan.FromMilliseconds 900.0)
                    (TimeSpan.FromMilliseconds 150.0)
                    CancellationToken.None

            let failure =
                Assert.Throws<TimeoutException>(fun () -> waiting.GetAwaiter().GetResult())

            test <@ not (failure.Message.Contains "WEDGED") @>
            test <@ failure.Message.Contains "timed out" @>
        finally
            loader.Resume()
            scan.WaitAsync(TimeSpan.FromSeconds 15.0).GetAwaiter().GetResult())

[<Fact(Timeout = 60000)>]
let ``supervised work held past its own deadline still reads as wedged`` () =
    // The negative control for the test above: the bound is the supervisor's deadline, so
    // work that outlived it with nothing published is named, not waited on forever.
    let host =
        FsHotWatch.PluginHost.PluginHost.create nullChecker "/tmp/fshw-wedge-past-deadline"

    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let queue =
        SupervisedWork.Queue(
            host.WorkStore,
            "hung-operation",
            (),
            TimeSpan.FromMilliseconds 200.0,
            (fun state _ -> state),
            (fun state _ -> state),
            ignore,
            fun state (_: unit) _ _ ->
                async {
                    entered.Set()
                    release.Wait()
                    return state
                }
        )

    try
        queue.Submit((), CancellationToken.None) |> ignore
        Assert.True(entered.Wait(HangWait), "the controlled operation must start")

        let waiting =
            waitForAllTerminalCore
                host
                (TimeSpan.FromSeconds 20.0)
                (TimeSpan.FromMilliseconds 400.0)
                CancellationToken.None

        let failure =
            Assert.Throws<TimeoutException>(fun () -> waiting.GetAwaiter().GetResult())

        test <@ failure.Message.Contains "WEDGED" @>
        test <@ failure.Message.Contains "hung-operation" @>
    finally
        release.Set()

// ---------------------------------------------------------------------------
// Naming memory pressure when a daemon stops answering
// ---------------------------------------------------------------------------
//
// A daemon squeezed out by MACHINE memory pressure does not raise an
// out-of-memory error. It stops answering, or dies mid-scan, and the CLI reports
// the transport — "could not connect", "the daemon shut down" — which reads as an
// fshw bug and sends the reader to logs/daemon.log. Measured 2026-09-20 on a
// consumer repository: a 37 GB phys_footprint on a 32 GB box, on a tree grown
// from 745 files (last benchmarked at ~3 GB settled) to 2047. Four
// different-looking failures in one session had that single cause.

[<Fact>]
let ``no memory pressure adds nothing to a daemon-disconnect message`` () =
    // A genuine transport fault must not be given a memory story it does not
    // deserve — that would send the next reader chasing RAM for a broken pipe.
    test <@ IdleExit.disconnectPressureNote false = "" @>

[<Fact>]
let ``under memory pressure the disconnect message names the cause and the instrument`` () =
    let note = IdleExit.disconnectPressureNote true

    test <@ note <> "" @>

    // The three things a reader needs and cannot get from "could not connect":
    // that memory is the suspect, that fshw's footprint scales with the tree, and
    // which instrument answers (ps refuses the field; top's MEM is a different
    // number).
    test <@ note.Contains "memory pressure" @>
    test <@ note.Contains "scales with the size of the tree" @>
    test <@ note.Contains "footprint" @>

[<Fact>]
let ``the pressure note refuses to promise that a re-run helps`` () =
    // The surrounding message says "re-run `fshw check`". That advice is right for
    // a transport blip and wrong for a tree that does not fit, and following it is
    // how an afternoon disappears into identical failures. POSITIVE CONTROL for
    // the pairing: the no-pressure note must stay silent on re-running, so this
    // assertion cannot pass by the sentence being present unconditionally.
    test <@ (IdleExit.disconnectPressureNote true).Contains "a re-run will not help" @>
    test <@ not ((IdleExit.disconnectPressureNote false).Contains "re-run") @>

// ============================================================================
// Self-incompatible type diagnostics
//
// FCS can report a type mismatch whose two sides render to the SAME string:
//
//     This expression was expected to have type
//         'Intelligence.Domain.BriefEntryEditV3.Edit'
//     but here has type
//         'Intelligence.Domain.BriefEntryEditV3.Edit'
//
// One full `fshw confirm` produced 335 reddenedBy entries, 334 of this shape;
// `dotnet build` on the same tree produced 0 errors. Every one was phantom.
//
// These tests pin both directions. A self-identical render must never reach the
// ledger; a GENUINE mismatch ('int' vs 'string') must still redden. The second
// half is the one that matters most — a guard that swallows real errors is
// worse than the bug it was written for.
// ============================================================================

/// The real FS0001 text, with the multi-line layout and padding runs FCS emits.
let private expectedButHasMessage (expected: string) (actual: string) =
    $"This expression was expected to have type\n    '%s{expected}'    \nbut here has type\n    '%s{actual}'    "

let private fcsError (message: string) =
    FSharp.Compiler.Diagnostics.FSharpDiagnostic.Create(
        FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error,
        message,
        1,
        FSharp.Compiler.Text.Range.range0
    )

[<Fact(Timeout = 15000)>]
let ``a self-incompatible type diagnostic never becomes a ledger entry`` () =
    let diagnostic =
        fcsError (
            expectedButHasMessage
                "Intelligence.Domain.BriefEntryEditV3.Edit"
                "Intelligence.Domain.BriefEntryEditV3.Edit"
        )

    let reportable, selfIncompatible =
        Daemon.classifyFcsDiagnostics Set.empty [| diagnostic |]

    test <@ List.isEmpty reportable @>
    test <@ selfIncompatible |> List.map _.RenderedType = [ "Intelligence.Domain.BriefEntryEditV3.Edit" ] @>

[<Fact(Timeout = 15000)>]
let ``NEGATIVE CONTROL - a genuine int-vs-string mismatch still reddens`` () =
    let diagnostic = fcsError (expectedButHasMessage "int" "string")

    let reportable, selfIncompatible =
        Daemon.classifyFcsDiagnostics Set.empty [| diagnostic |]

    test <@ List.isEmpty selfIncompatible @>
    test <@ reportable |> List.map _.Severity = [ ErrorLedger.DiagnosticSeverity.Error ] @>

[<Fact(Timeout = 15000)>]
let ``NEGATIVE CONTROL - two same-named types from different assemblies still redden`` () =
    // Measured against FSharp.Compiler.Service 43.12.401: when two types share a
    // display name but come from different assemblies, the compiler appends the
    // assembly identity so a reader can tell them apart. That escalation is the
    // whole reason an IDENTICAL render is safe to treat as internal — so the
    // distinguished form must keep reddening.
    let diagnostic =
        fcsError (
            expectedButHasMessage
                "Dup.T (LibA, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null)"
                "Dup.T (LibB, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null)"
        )

    let reportable, selfIncompatible =
        Daemon.classifyFcsDiagnostics Set.empty [| diagnostic |]

    test <@ List.isEmpty selfIncompatible @>
    test <@ reportable |> List.length = 1 @>

[<Fact(Timeout = 15000)>]
let ``a self-incompatible diagnostic is dropped without taking real errors with it`` () =
    let phantom = fcsError (expectedButHasMessage "Foo.Bar" "Foo.Bar")
    let real = fcsError (expectedButHasMessage "int" "string")

    let reportable, selfIncompatible =
        Daemon.classifyFcsDiagnostics Set.empty [| phantom; real; phantom |]

    test <@ reportable |> List.length = 1 @>
    test <@ selfIncompatible |> List.length = 2 @>

[<Fact(Timeout = 15000)>]
let ``suppression wins over the self-incompatible classification`` () =
    // A code the operator already silenced must read as silenced, not as an
    // internal fault — otherwise the self-incompatible count stops being a
    // measure of how often FCS goes stale.
    let diagnostic = fcsError (expectedButHasMessage "Foo.Bar" "Foo.Bar")

    let reportable, selfIncompatible =
        Daemon.classifyFcsDiagnostics (Set.singleton 1) [| diagnostic |]

    test <@ List.isEmpty reportable @>
    test <@ List.isEmpty selfIncompatible @>

// --- the predicate itself -------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``every two-type message family is recognised when both sides match`` () =
    let messages =
        [ "This expression was expected to have type\n    'A.T'    \nbut here has type\n    'A.T'    "
          "Type mismatch. Expecting a\n    'A.T'    \nbut given a\n    'A.T'    \n"
          "Type constraint mismatch. The type \n    'A.T'    \nis not compatible with type\n    'A.T'    \n" ]

    test <@ messages |> List.map trySelfIncompatibleType = [ Some "A.T"; Some "A.T"; Some "A.T" ] @>

[<Fact(Timeout = 15000)>]
let ``every two-type message family is left alone when the sides differ`` () =
    let messages =
        [ "This expression was expected to have type\n    'int'    \nbut here has type\n    'string'    "
          "Type mismatch. Expecting a\n    'int'    \nbut given a\n    'string'    \n"
          "Type constraint mismatch. The type \n    'int'    \nis not compatible with type\n    'string'    \n" ]

    test <@ messages |> List.forall (isSelfIncompatibleTypeMessage >> not) @>

[<Fact(Timeout = 15000)>]
let ``a trailing constraint explanation defeats the guard`` () =
    // `{2}` in the templates is where the compiler puts the distinguishing
    // information when the two rendered names alone do not carry it. If it is
    // filled, the compiler DID say what differs, so the diagnostic is real and
    // must be reported.
    let message =
        "This expression was expected to have type\n    ''a'    \nbut here has type\n    ''a'    The type ''a' does not match the type ''b'"

    test <@ isSelfIncompatibleTypeMessage message = false @>

[<Fact(Timeout = 15000)>]
let ``tuple-shaped mismatch families are not treated as two renderings of one question`` () =
    // `ErrorFromAddingTypeEquation1Tuple` compares a type against a TUPLE of a
    // type; an identical render there does not mean what it means for the
    // equation families, so the guard must not claim it.
    let message =
        "This expression was expected to have type\n    'int'    \nbut is a tuple of type\n    'int'    "

    test <@ isSelfIncompatibleTypeMessage message = false @>

[<Fact(Timeout = 15000)>]
let ``unrelated diagnostics are never claimed by the guard`` () =
    let messages =
        [ "The value or constructor 'foo' is not defined."
          "Incomplete pattern matches on this expression."
          ""
          "This expression was expected to have type"
          "Type mismatch. Expecting a\n    'int'    " ]

    test <@ messages |> List.forall (isSelfIncompatibleTypeMessage >> not) @>

[<Fact(Timeout = 15000)>]
let ``a type name that itself ends in a prime still round-trips`` () =
    // `type Foo' = ...` is legal F#, so a rendered type can end with the same
    // character the template quotes with. The split must not mistake that for a
    // trailing explanation.
    let message = expectedButHasMessage "Foo'" "Foo'"

    test <@ trySelfIncompatibleType message = Some "Foo'" @>

[<Fact(Timeout = 15000)>]
let ``the stale-project retry is bounded to one per project per cooldown`` () =
    let cooldown = TimeSpan.FromMinutes 5.0
    let t0 = DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)

    let firstEver = shouldRecheckProject cooldown t0 None
    let insideCooldown = shouldRecheckProject cooldown (t0.AddMinutes 4.0) (Some t0)
    let atCooldown = shouldRecheckProject cooldown (t0.AddMinutes 5.0) (Some t0)

    test <@ firstEver @>
    test <@ insideCooldown = false @>
    test <@ atCooldown @>

// --- dropping stale checker state -----------------------------------------
//
// `recheckIfSelfIncompatible` is generic in the answer so the recovery can be driven
// without a compiler. FCS goes stale by accident, under load, in a warm
// long-lived daemon; nothing a test can write makes it happen on demand, so the
// alternative to a seam here is shipping the recovery path untested.

let private phantom = expectedButHasMessage "Foo.Bar" "Foo.Bar"
let private realMismatch = expectedButHasMessage "int" "string"

/// Drive `recheckIfSelfIncompatible` over lists of messages in a generation that has
/// not moved, recording whether the state was dropped. Returns (answer, drops).
let private runRecheck (budgetAllows: bool) (first: string list) (second: string list) =
    let retries = ref 0

    let decide () =
        if budgetAllows then
            incr retries
            RecheckOutcome.StateDropped
        else
            RecheckOutcome.BudgetSpent("Other.fs", DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc))

    let answer, _ =
        recheckIfSelfIncompatible
            Seq.ofList
            isSelfIncompatibleTypeMessage
            decide
            (fun () -> async { return second })
            first
        |> Async.RunSynchronously

    answer, retries.Value

[<Fact(Timeout = 15000)>]
let ``a self-incompatible answer is thrown away and the second ask is returned`` () =
    let answer, retries = runRecheck true [ phantom ] [ realMismatch ]

    test <@ answer = [ realMismatch ] @>
    test <@ retries = 1 @>

[<Fact(Timeout = 15000)>]
let ``a clean answer is returned untouched and spends no budget`` () =
    let answer, retries =
        runRecheck true [ realMismatch ] [ "should never be asked for" ]

    test <@ answer = [ realMismatch ] @>
    test <@ retries = 0 @>

[<Fact(Timeout = 15000)>]
let ``an answer with no diagnostics at all spends no budget`` () =
    let answer, retries = runRecheck true [] [ "should never be asked for" ]

    test <@ List.isEmpty answer @>
    test <@ retries = 0 @>

[<Fact(Timeout = 15000)>]
let ``a spent budget keeps the first answer rather than asking again`` () =
    // The bound is the point: the incident produced 334 of these in one run, and
    // one invalidation clears the stale entity for every file in the project.
    let answer, retries = runRecheck false [ phantom ] [ realMismatch ]

    test <@ answer = [ phantom ] @>
    test <@ retries = 0 @>

[<Fact(Timeout = 15000)>]
let ``one phantom among real errors is enough to drop the checker's state`` () =
    let answer, retries = runRecheck true [ realMismatch; phantom ] [ realMismatch ]

    test <@ answer = [ realMismatch ] @>
    test <@ retries = 1 @>

[<Fact(Timeout = 15000)>]
let ``the budget is spent before the second ask, so a failing re-check cannot spend it twice`` () =
    let retries = ref 0

    let attempt () =
        recheckIfSelfIncompatible
            Seq.ofList
            isSelfIncompatibleTypeMessage
            (fun () ->
                incr retries
                RecheckOutcome.StateDropped)
            (fun () -> async { return failwith "re-check exploded" })
            [ phantom ]
        |> Async.RunSynchronously
        |> ignore

    raises<exn> <@ attempt () @>
    test <@ retries.Value = 1 @>

/// Drive `recheckIfSelfIncompatible` over a phantom first answer with `decide` fixed.
let private recheckDecidedAs (outcome: RecheckOutcome) =
    recheckIfSelfIncompatible
        Seq.ofList
        isSelfIncompatibleTypeMessage
        (fun () -> outcome)
        (fun () -> async { return [ realMismatch ] })
        [ phantom ]
    |> Async.RunSynchronously

[<Fact(Timeout = 15000)>]
let ``an answer from a dropped generation is asked again in the current one`` () =
    let answer, outcome =
        recheckDecidedAs (RecheckOutcome.RecheckedInCurrentGeneration(3L, 4L))

    test <@ answer = [ realMismatch ] @>
    test <@ outcome = RecheckOutcome.RecheckedInCurrentGeneration(3L, 4L) @>

[<Fact(Timeout = 15000)>]
let ``a decision that no re-check is needed keeps the first answer`` () =
    let answer, outcome = recheckDecidedAs RecheckOutcome.NotNeeded

    test <@ answer = [ phantom ] @>
    test <@ outcome = RecheckOutcome.NotNeeded @>

[<Fact(Timeout = 15000)>]
let ``a trailing explanation that does not end in a quote is still a real diagnostic`` () =
    // The `{2}` slot is free text. It may end mid-sentence, which leaves the
    // second fragment not ending at a closing quote — the unquote must refuse it
    // rather than swallow the explanation into the type name.
    let message =
        "This expression was expected to have type\n    'Foo.Bar'    \nbut here has type\n    'Foo.Bar'    The types have incompatible constraints"

    test <@ tryRenderedTypePair message = None @>
    test <@ isSelfIncompatibleTypeMessage message = false @>

[<Fact(Timeout = 15000)>]
let ``a family message whose slots are not quoted at all is refused`` () =
    // Nothing FCS emits looks like this, which is the point: the parse must
    // refuse what it does not recognise instead of guessing at the boundaries.
    let messages =
        [ "Type mismatch. Expecting a\n    int    \nbut given a\n    int    "
          "Type mismatch. Expecting a\n        \nbut given a\n        " ]

    test <@ messages |> List.map tryRenderedTypePair = [ None; None ] @>

[<Fact(Timeout = 15000)>]
let ``the internal fault a self-incompatible diagnostic becomes says whose fault it is, at a severity that cannot redden``
    ()
    =
    let fault: FcsDiagnosticFilter.SelfIncompatibleDiagnostic =
        { RenderedType = "Foo.Bar"
          Line = 12
          Column = 4 }

    let entries = selfIncompatibleLedgerEntries "Widgets.fsproj" [ fault ]

    test <@ entries |> List.map _.Severity = [ ErrorLedger.DiagnosticSeverity.Info ] @>
    test <@ entries |> List.forall (fun e -> ErrorLedger.ErrorEntry.isFailing true e |> not) @>
    test <@ entries |> List.map _.Line = [ 12 ] @>
    test <@ entries.Head.Message.Contains "NOT an error in your code" @>
    test <@ entries.Head.Message.Contains "Widgets.fsproj" @>
    test <@ List.isEmpty (selfIncompatibleLedgerEntries "Widgets.fsproj" []) @>

[<Fact(Timeout = 15000)>]
let ``the warn lines name the project, the file and the type`` () =
    let fault: FcsDiagnosticFilter.SelfIncompatibleDiagnostic =
        { RenderedType = "Foo.Bar"
          Line = 12
          Column = 4 }

    let logged =
        selfIncompatibleLogLines "Widgets.fsproj" "Thing.fs" [ fault ]
        |> List.exactlyOne

    test <@ List.isEmpty (selfIncompatibleLogLines "Widgets.fsproj" "Thing.fs" []) @>

    test
        <@
            logged.Contains "Widgets.fsproj"
            && logged.Contains "Thing.fs(12,4)"
            && logged.Contains "Foo.Bar"
        @>

    test <@ logged.Contains "not an error in your code" @>

    let retryLine = recheckLogLine "Widgets.fsproj" "Thing.fs"

    test <@ retryLine.Contains "Widgets.fsproj" && retryLine.Contains "Thing.fs" @>
    test <@ retryLine.Contains "re-checking once" @>

[<Fact(Timeout = 15000)>]
let ``a fragment too short to be a quoted type is refused`` () =
    // The unquote must reject a fragment that cannot carry both quotes, not
    // index past its end.
    let message = "Type mismatch. Expecting a x but given a 'int'"

    test <@ tryRenderedTypePair message = None @>

[<Fact(Timeout = 15000)>]
let ``the per-project budget allows one drop, then holds until the cooldown`` () =
    let t0 = DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)
    let budget = FcsDiagnosticFilter.RecheckBudget(TimeSpan.FromMinutes 5.0)

    let drops = ref 0

    let decide project file (now: DateTime) =
        budget.Decide(project, file, now, 0L, (fun () -> 0L), (fun () -> incr drops))

    let first = decide "A.fsproj" "Admin.fs" t0
    let insideCooldown = decide "A.fsproj" "Jobs.fs" (t0.AddMinutes 4.0)
    let afterCooldown = decide "A.fsproj" "Jobs.fs" (t0.AddMinutes 5.0)
    // A spend on one project must not spend another's — each is invalidated on
    // its own, and a shared budget would leave the second one stale.
    let otherProject = decide "B.fsproj" "Other.fs" t0

    test <@ first = RecheckOutcome.StateDropped @>
    // A refusal names who spent the budget and when, for the log line that says so.
    test <@ insideCooldown = RecheckOutcome.BudgetSpent("Admin.fs", t0) @>
    test <@ afterCooldown = RecheckOutcome.StateDropped @>
    test <@ otherProject = RecheckOutcome.StateDropped @>
    test <@ drops.Value = 3 @>

[<Fact(Timeout = 15000)>]
let ``the internal fault states the observation and does not claim a cause`` () =
    // This guard exists because a cause WAS claimed once and retracted: a
    // `LoadTime`/`Stamp` defect reaching `AreSameForChecking`, measured to be on
    // a path TransparentCompiler never takes. The predicate never depended on
    // it — the argument is about what the compiler SAID — and the text a reader
    // sees must not re-acquire a mechanism nobody has established.
    let fault: FcsDiagnosticFilter.SelfIncompatibleDiagnostic =
        { RenderedType = "Foo.Bar"
          Line = 1
          Column = 1 }

    let shown =
        (selfIncompatibleLedgerEntries "W.fsproj" [ fault ] |> List.map _.Message)
        @ selfIncompatibleLogLines "W.fsproj" "T.fs" [ fault ]

    let claimsACause (text: string) =
        [ "FSharpEntity"
          "two entities"
          "assembly identity"
          "stale"
          "LoadTime"
          "Stamp" ]
        |> List.exists (fun claim -> text.Contains(claim, StringComparison.OrdinalIgnoreCase))

    test <@ List.isEmpty (shown |> List.filter claimsACause) @>
    // What it MUST say: not your fault, and that we do not know why.
    let says (phrase: string) (text: string) =
        text.Contains(phrase, StringComparison.OrdinalIgnoreCase)

    test <@ shown |> List.forall (says "not an error in your code") @>
    test <@ shown |> List.exists (says "not yet known") @>

[<Fact>]
let ``the two rendered types are found when FCS separates them with GROUP SEPARATOR`` () =
    // Released as alpha.58 and MISSED 64 real occurrences on a consuming repo.
    //
    // The predicate collapsed runs of `\s` before looking for the connective
    // phrase. .NET's `\s` is `[\f\n\r\t\v\x85\p{Z}]` — whitespace and Unicode
    // SEPARATORS. FCS joins the two rendered types with GROUP SEPARATOR
    // (U+001D), a CONTROL character in category Cc, which `\s` does not match.
    // The separator survived, the padded ` but here has type ` lookup missed,
    // and every one of those diagnostics was reported as an ordinary code error
    // on a tree whose 32,557 tests passed.
    //
    // Pinned with the real separator rather than a newline, because a newline
    // is exactly what made the original tests pass while the shipped guard did
    // not work.
    let gs = string (char 0x1D)

    let separatedBy (sep: string) (opening: string) (connective: string) (left: string) (right: string) =
        opening
        + sep
        + "    '"
        + left
        + "'    "
        + sep
        + connective
        + sep
        + "    '"
        + right
        + "'    "

    let selfIncompatible =
        separatedBy
            gs
            "This expression was expected to have type"
            "but here has type"
            "Intelligence.Lib.BriefPipelineDsl.Stage.StageContext"
            "Intelligence.Lib.BriefPipelineDsl.Stage.StageContext"

    test
        <@
            tryRenderedTypePair selfIncompatible = Some(
                "Intelligence.Lib.BriefPipelineDsl.Stage.StageContext",
                "Intelligence.Lib.BriefPipelineDsl.Stage.StageContext"
            )
        @>

    // NEGATIVE CONTROL: a genuine mismatch carried by the same separator must
    // still yield two DIFFERENT names, so the guard cannot swallow a real error.
    let genuine =
        separatedBy gs "This expression was expected to have type" "but here has type" "int" "string"

    test <@ tryRenderedTypePair genuine = Some("int", "string") @>

    // The other two families carry the same separator and must parse too.
    let constraintMismatch =
        separatedBy gs "Type constraint mismatch. The type" "is not compatible with type" "A.T" "A.T"

    test <@ tryRenderedTypePair constraintMismatch = Some("A.T", "A.T") @>

    let expectingA =
        separatedBy gs "Type mismatch. Expecting a" "but given a" "A.T" "A.T"

    test <@ tryRenderedTypePair expectingA = Some("A.T", "A.T") @>

[<Fact(Timeout = 5000)>]
let ``projectChangeLine names the write, and says when it was a restore`` () =
    let line =
        Daemon.projectChangeLine "/repo" [ "/repo/src/App/obj/project.assets.json"; "/repo/src/Lib/Lib.fsproj" ]

    test
        <@
            line = Some
                "project input content changed: 2 [src/App/obj/project.assets.json (restore rewrote the package graph), src/Lib/Lib.fsproj]"
        @>

[<Fact(Timeout = 5000)>]
let ``projectChangeLine says nothing when no project input changed`` () =
    test <@ Daemon.projectChangeLine "/repo" [] = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a scan re-discovery names each project file whose fingerprint moved`` () =
    withTempDir "fingerprint-change-line" (fun root ->
        let project name =
            let path = Path.Combine(root, "src", name, $"%s{name}.fsproj")
            Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
            path

        File.WriteAllText(project "A", "<Project />")
        File.WriteAllText(project "B", "<Project />")
        let before = Daemon.fingerprintFsprojFiles root []

        File.WriteAllText(project "A", "<Project><PropertyGroup /></Project>")
        File.Delete(project "B")
        File.WriteAllText(project "C", "<Project />")
        let after = Daemon.fingerprintFsprojFiles root []

        let line = Daemon.fingerprintChangeLine root before after
        test <@ line.Contains "3 project file(s) changed" @>
        test <@ line.Contains "src/A/A.fsproj (rewritten)" @>
        test <@ line.Contains "src/B/B.fsproj (removed)" @>
        test <@ line.Contains "src/C/C.fsproj (added)" @>

        test
            <@
                (Daemon.fingerprintChangeLine root Set.empty after).Contains
                    "no project model has been discovered in this daemon yet"
            @>)

[<Fact(Timeout = 5000)>]
let ``a re-evaluation says which projects' compile inputs it actually changed`` () =
    let before =
        Map.ofList [ "/repo/src/Tool/Tool.fsproj", "t1"; "/repo/tests/T/T.fsproj", "x" ]

    let after =
        Map.ofList [ "/repo/src/Tool/Tool.fsproj", "t1"; "/repo/tests/T/T.fsproj", "y" ]

    let line =
        Daemon.reEvaluationOutcomeLine
            "/repo"
            [ "/repo/src/Tool/Tool.fsproj"
              "/repo/tests/T/T.fsproj"
              "/repo/src/Tool/Tool.fsproj" ]
            before
            after

    test <@ line.Contains "changed the compile inputs of 1 project(s) [tests/T/T.fsproj]" @>
    test <@ line.Contains "left 1 unchanged [src/Tool/Tool.fsproj]" @>

/// A scan request admitted while another scan has not yet read the tree is answered by
/// that scan: every file it checks is read after the request arrived. `fshw check`
/// against a daemon still in its cold scan sends exactly that request, and running it
/// as a second full scan re-checked every registered file for nothing.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a scan requested before the running scan read the tree is answered by it`` () =
    withTempDir "scan-coalesce" (fun tmpDir ->
        let sourceDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(sourceDir) |> ignore
        let projectPath = Path.Combine(sourceDir, "Probe.fsproj")
        File.WriteAllText(projectPath, "<Project />")
        let loaded = minimalLoadedProject projectPath
        let loader = SequencedWorkspaceLoader([ [ loaded ] ])

        use daemon =
            Daemon.createWithWorkspaceLoader
                nullChecker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects ->
                    projects
                    |> List.map (fun project -> makeProjectOptions project.ProjectFileName [] []))

        let first = Async.StartAsTask(daemon.ScanAll())
        test <@ loader.Entered(0).Wait(HangWait) @>

        // Admitted while the first scan is still discovering — before it read any file.
        let second =
            daemon.AdmitScan().WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()

        loader.Resume(0)
        first.WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()
        second.WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()

        test <@ daemon.GetScanGeneration() = 1L @>

        // Control: a request admitted AFTER a scan read the tree is a real scan.
        daemon.ScanAll() |> Async.RunSynchronously
        test <@ daemon.GetScanGeneration() = 2L @>)

/// A daemon over one real source file whose FIRST scan is held after it began reading
/// the tree (preprocessors run after that point). `body` receives the daemon, the
/// project path, a task that completes once the first scan is held, and the action
/// that releases it.
let private withHeldFirstScan
    (name: string)
    (body: Daemon -> string -> Task<unit> -> (unit -> unit) -> Task<unit> -> unit)
    =
    withTempDir name (fun tmpDir ->
        let sourceDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(sourceDir) |> ignore
        let projectPath = Path.Combine(sourceDir, "Probe.fsproj")
        File.WriteAllText(projectPath, "<Project />")
        let source = Path.Combine(sourceDir, "A.fs")
        File.WriteAllText(source, "module A\nlet x = 1\n")

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = [ source ] }

        let loader = CountingWorkspaceLoader([ loaded ])
        // The deps guard's fresh-assets marker, so the minimal project is not restored.
        let assets = FsHotWatch.DepsFreshness.assetsPath projectPath
        Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
        File.WriteAllText(assets, "{}")
        let checker = sharedChecker.Value

        let scriptOptions, _ =
            scriptProjectOptions (checker, source, FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText source))
            |> Async.RunSynchronously

        use daemon =
            Daemon.createWithWorkspaceLoader checker tmpDir oneShotDaemonOptions loader (fun projects ->
                projects
                |> List.map (fun project ->
                    { scriptOptions with
                        ProjectFileName = project.ProjectFileName }))

        let entered =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        use resume = new ManualResetEventSlim(false)
        let calls = ref 0

        daemon.RegisterPreprocessor(
            { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                member _.Name = "mid-scan-barrier"

                member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =

                    let files = repoFiles |> List.map FsHotWatch.RepoFiles.path

                    if Interlocked.Increment calls = 1 then
                        entered.TrySetResult(()) |> ignore
                        resume.Wait(TimeSpan.FromSeconds 30.0) |> ignore

                    Ok
                        { Modified = []
                          Considered = files.Length
                          Failures = []
                          Evidence = "barrier" }

                member _.Dispose() = () }
        )

        let first = Async.StartAsTask(daemon.ScanAll())

        try
            body daemon projectPath entered.Task resume.Set first
        finally
            resume.Set())

/// Two `check` clients on one cold daemon each force a scan; the second request arrives
/// after the cold scan began reading the tree. When the tree is still exactly what that
/// scan checked, the scan answers it: one full scan, not two. A request admitted after
/// the scan completed is still a real scan.
[<Fact(Timeout = 120000)>]
let ``a scan requested mid-scan over the tree that scan checked is answered by it`` () =
    withHeldFirstScan "scan-mid-unchanged" (fun daemon _ entered release first ->
        test <@ entered.Wait(HangWait) @>

        let second =
            daemon.AdmitScan().WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()

        release ()
        first.WaitAsync(TimeSpan.FromSeconds 60.0).GetAwaiter().GetResult()
        second.WaitAsync(TimeSpan.FromSeconds 60.0).GetAwaiter().GetResult()
        test <@ daemon.GetScanGeneration() = 1L @>

        // Control: admitted after the scan completed — a real scan, tree unchanged or not.
        daemon.ScanAll() |> Async.RunSynchronously
        test <@ daemon.GetScanGeneration() = 2L @>)

/// The negative control: a project file edited after the running scan read it, before
/// the queued request runs, means the tree is not the one that scan checked.
[<Fact(Timeout = 120000)>]
let ``a scan requested mid-scan is a real scan when an input changed after the scan read it`` () =
    withHeldFirstScan "scan-mid-changed" (fun daemon projectPath entered release first ->
        test <@ entered.Wait(HangWait) @>

        let second =
            daemon.AdmitScan().WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()

        File.AppendAllText(projectPath, "<!-- edited -->")
        release ()
        first.WaitAsync(TimeSpan.FromSeconds 60.0).GetAwaiter().GetResult()
        second.WaitAsync(TimeSpan.FromSeconds 60.0).GetAwaiter().GetResult()
        test <@ daemon.GetScanGeneration() = 2L @>)

[<Fact(Timeout = 5000)>]
let ``the tree differs from a scan's stamp by model, membership, source text or reference bytes`` () =
    let stamp: Daemon.TreeStamp =
        { ModelEpoch = 3L
          Sources = Map.ofList [ "/r/A.fs", "hA"; "/r/B.fs", "hB" ]
          References =
            Map.ofList
                [ "/r/obj/ref/Lib.dll", "hL"
                  "/r/obj/ref/Gone.dll", Daemon.TreeStamp.AbsentFile ] }

    let texts = Map.ofList [ "/r/A.fs", "hA"; "/r/B.fs", "hB" ]

    let bytes =
        Map.ofList
            [ "/r/obj/ref/Lib.dll", "hL"
              "/r/obj/ref/Gone.dll", Daemon.TreeStamp.AbsentFile ]

    let registered = [ "/r/A.fs"; "/r/B.fs" ]

    let differ texts bytes epoch registered =
        Daemon.TreeStamp.firstDifference (fun p -> Map.find p texts) (fun p -> Map.find p bytes) epoch registered stamp

    test <@ differ texts bytes 3L registered = None @>
    test <@ differ texts bytes 4L registered = Some "the project model was re-discovered (epoch 3 -> 4)" @>
    test <@ differ texts bytes 3L [ "/r/A.fs" ] = Some "the registered files are not the ones the last scan checked" @>
    test <@ differ (Map.add "/r/B.fs" "changed" texts) bytes 3L registered = Some "B.fs changed since the last scan" @>

    test
        <@
            differ texts (Map.add "/r/obj/ref/Lib.dll" "rebuilt" bytes) 3L registered = Some
                "reference Lib.dll changed since the last scan"
        @>

    test
        <@
            differ texts (Map.add "/r/obj/ref/Gone.dll" "appeared" bytes) 3L registered = Some
                "reference Gone.dll changed since the last scan"
        @>

    // A file that cannot be read now is a difference, even against a stamp that could
    // not read it either.
    let unreadable = FsHotWatch.ContentHash.UnhashableContent

    let unreadableStamp =
        { stamp with
            References = Map.add "/r/obj/ref/Lib.dll" unreadable stamp.References }

    test
        <@
            Daemon.TreeStamp.firstDifference
                (fun p -> Map.find p texts)
                (fun p -> Map.find p (Map.add "/r/obj/ref/Lib.dll" unreadable bytes))
                3L
                registered
                unreadableStamp = Some "reference Lib.dll changed since the last scan"
        @>

    test
        <@
            Daemon.TreeStamp.inRepoReferences
                "/r"
                [ makeProjectOptions
                      "/r/P.fsproj"
                      []
                      [ "-r:/r/obj/ref/Lib.dll"
                        "-r:/nuget/Pkg.dll"
                        "--debug"
                        "-r:/r/obj/ref/Lib.dll" ] ] = [ "/r/obj/ref/Lib.dll" ]
        @>

/// A scan request can be answered without a new generation. A waiter bound to that
/// request resolves when it settles, or `WaitForScan G` sent after `Scan` would wait for
/// a generation nothing will make.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a waiter bound to a request answered without a new generation resolves when it settles`` () =
    let signal = FsHotWatch.Daemon.ScanSignal()
    signal.SignalGeneration 1L

    let receipt =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    signal.ObserveScan(receipt.Task, (fun () -> 1L))
    let waiter = signal.WaitForGeneration(1L, 1L)
    signal.Drained().Wait(TimeSpan.FromSeconds 2.0) |> ignore
    test <@ not waiter.IsCompleted @>

    receipt.SetResult(())

    test <@ waiter.Wait(HangWait) @>

// A cancelled scan receipt carries no exception of its own. Reading one as a failure
// crashed the scan-signal agent with a NullReferenceException, and every later
// `WaitForScan` hung: a loaded gate cancelled DaemonTests "check forces a from-disk
// scan…" at its 60 s cap after the agent stopped (AUTOMATION-1499).

/// A scan receipt that settles by cancellation, and the signal that observes it.
let private cancelledScan () =
    let signal = FsHotWatch.Daemon.ScanSignal()
    let crashed = Collections.Concurrent.ConcurrentQueue<exn>()
    signal.AgentCrashed.Add crashed.Enqueue

    let receipt =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    signal, crashed, receipt

/// Whether `waiter` settled within `HangWait`, faulted.
let private settledFaulted (waiter: Task<unit>) =
    try
        waiter.Wait(HangWait) |> ignore
        false
    with :? AggregateException ->
        waiter.IsFaulted

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a waiter that arrives after its scan request was cancelled is answered with the cancellation`` () =
    let signal, crashed, receipt = cancelledScan ()
    receipt.SetCanceled()
    signal.ObserveScan(receipt.Task, (fun () -> 0L))
    let waiter = signal.WaitForGeneration(5L, 0L)

    test <@ settledFaulted waiter @>
    test <@ crashed.IsEmpty @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a waiter bound to a scan request that is then cancelled is answered with the cancellation`` () =
    let signal, crashed, receipt = cancelledScan ()
    signal.ObserveScan(receipt.Task, (fun () -> 0L))
    let waiter = signal.WaitForGeneration(5L, 0L)
    test <@ signal.Drained().Wait(HangWait) @>
    test <@ not waiter.IsCompleted @>

    receipt.SetCanceled()

    test <@ settledFaulted waiter @>
    test <@ crashed.IsEmpty @>

// A client's `Scan` reply quotes generation G and admits its request R behind a scan
// already in flight. That scan completes as G+1 before the client's `WaitForScan G`
// arrives. The generation alone says "satisfied", but the evidence is the earlier scan's:
// the waiter must be answered by R, or R's failure reaches nobody and the host rests on
// the earlier scan's green.

/// A pending scan receipt.
let private pendingReceipt () =
    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

/// Whether `waiter` settled successfully within `HangWait`.
let private settledGreen (waiter: Task<unit>) =
    waiter.Wait(HangWait) && waiter.IsCompletedSuccessfully

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a waiter whose own scan failed is answered with that failure though the generation is past`` () =
    let signal = FsHotWatch.Daemon.ScanSignal()
    signal.SignalGeneration 6L
    let receipt = pendingReceipt ()
    signal.ObserveScan(receipt.Task, (fun () -> 6L))
    receipt.SetException(exn "boom")
    test <@ signal.Drained().Wait(HangWait) @>

    let waiter = signal.WaitForGeneration(5L, 6L)

    test <@ settledFaulted waiter @>
    test <@ waiter.Exception.GetBaseException().Message = "boom" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a waiter whose own scan is still pending waits for it though the generation is past`` () =
    let signal = FsHotWatch.Daemon.ScanSignal()
    signal.SignalGeneration 6L
    let receipt = pendingReceipt ()
    signal.ObserveScan(receipt.Task, (fun () -> 6L))
    let waiter = signal.WaitForGeneration(5L, 6L)
    test <@ signal.Drained().Wait(HangWait) @>
    test <@ not waiter.IsCompleted @>

    receipt.SetException(exn "boom")

    test <@ settledFaulted waiter @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a waiter whose own scan succeeded is answered at once when the generation is past`` () =
    let signal = FsHotWatch.Daemon.ScanSignal()
    signal.SignalGeneration 6L
    let receipt = pendingReceipt ()
    signal.ObserveScan(receipt.Task, (fun () -> 6L))
    receipt.SetResult(())
    test <@ signal.Drained().Wait(HangWait) @>

    test <@ settledGreen (signal.WaitForGeneration(5L, 6L)) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a waiter whose own pending scan then succeeds is answered green though the generation is past`` () =
    let signal = FsHotWatch.Daemon.ScanSignal()
    signal.SignalGeneration 6L
    let receipt = pendingReceipt ()
    signal.ObserveScan(receipt.Task, (fun () -> 6L))
    let waiter = signal.WaitForGeneration(5L, 6L)
    test <@ signal.Drained().Wait(HangWait) @>

    receipt.SetResult(())

    test <@ settledGreen waiter @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``another scan's failure does not fault a waiter whose own later scan succeeded`` () =
    let signal = FsHotWatch.Daemon.ScanSignal()
    let other = pendingReceipt ()
    signal.ObserveScan(other.Task, (fun () -> 5L))
    other.SetException(exn "another scan failed")
    let own = pendingReceipt ()
    signal.ObserveScan(own.Task, (fun () -> 6L))
    own.SetResult(())
    signal.SignalGeneration 6L
    test <@ signal.Drained().Wait(HangWait) @>

    test <@ settledGreen (signal.WaitForGeneration(5L, 6L)) @>

/// A project with no `obj/project.assets.json` is restored before it is checked. The
/// daemon restores through `DaemonOptions.Restore`, so a test daemon never runs a real
/// `dotnet restore`.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon restores a project without assets through the injected restore`` () =
    withTempDir "injected-restore" (fun tmpDir ->
        let sourceDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(sourceDir) |> ignore
        let projectPath = Path.Combine(sourceDir, "Unrestored.fsproj")
        let sourcePath = Path.Combine(sourceDir, "Lib.fs")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(sourcePath, "module Lib\nlet x = 1\n")
        let loader = SequencedWorkspaceLoader([ [ minimalLoadedProject projectPath ] ])
        loader.Resume(0)
        let restored = Collections.Concurrent.ConcurrentQueue<string * string>()

        let fakeRestore (repoRoot: string) : DepsFreshness.RestoreRunner =
            fun project ->
                restored.Enqueue((repoRoot, project))
                ProcessHelper.Failed(1, ProcessHelper.ProcessOutput.Drained "fake restore refused")

        use daemon =
            Daemon.createWithWorkspaceLoader
                sharedChecker.Value
                tmpDir
                { oneShotDaemonOptions with
                    Restore = fakeRestore }
                loader
                (fun projects ->
                    projects
                    |> List.map (fun project -> makeProjectOptions project.ProjectFileName [ sourcePath ] []))

        daemon.ScanAll() |> Async.RunSynchronously

        test <@ List.ofSeq restored = [ (tmpDir, projectPath) ] @>
        test <@ not (File.Exists(Path.Combine(sourceDir, "obj", "project.assets.json"))) @>

        let gateErrors =
            daemon.Host.GetErrorsByPlugin(DepsFreshness.PluginName)
            |> Map.toList
            |> List.collect snd

        test
            <@
                gateErrors
                |> List.exists (fun e -> (sprintf "%A" e).Contains "fake restore refused")
            @>)

/// Cold-scan `projectDirs` (each relative to the root, holding `<Name>.fsproj` with one
/// source and no restore output) through a restore that writes each project's assets.
/// The projects restored, in order, the loader's load count, and the scan's
/// `(FilesChecked, CheckStarts)`.
let private coldScanThroughRestore (projectDirs: string list) =
    withTempDir "restore-before-discovery" (fun tmpDir ->
        let projects =
            projectDirs
            |> List.map (fun relative ->
                let directory = Path.Combine(tmpDir, relative)
                let name = Path.GetFileName directory
                Directory.CreateDirectory(directory) |> ignore
                let projectPath = Path.Combine(directory, $"%s{name}.fsproj")
                let sourcePath = Path.Combine(directory, $"%s{name}.fs")
                File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
                File.WriteAllText(sourcePath, $"module %s{name}\nlet x = 1\n")
                projectPath, sourcePath)

        let sourceOf = Map.ofList projects

        let loader =
            CountingWorkspaceLoader(
                projects
                |> List.map (fun (projectPath, sourcePath) ->
                    { minimalLoadedProject projectPath with
                        SourceFiles = [ sourcePath ] })
            )

        let restored = Collections.Concurrent.ConcurrentQueue<string>()

        let fakeRestore (_: string) : DepsFreshness.RestoreRunner =
            fun project ->
                restored.Enqueue(Path.GetRelativePath(tmpDir, project).Replace('\\', '/'))

                let assets =
                    Path.Combine(Path.GetDirectoryName project, "obj", "project.assets.json")

                Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
                File.WriteAllText(assets, assetsJson "Xunit" "restore")
                ProcessHelper.Succeeded(ProcessHelper.ProcessOutput.Drained "restored")

        use daemon =
            Daemon.createWithWorkspaceLoader
                sharedChecker.Value
                tmpDir
                { oneShotDaemonOptions with
                    Restore = fakeRestore }
                loader
                (fun loaded ->
                    loaded
                    |> List.map (fun p -> makeProjectOptions p.ProjectFileName [ sourceOf[p.ProjectFileName] ] []))

        daemon.ScanAll() |> Async.RunSynchronously

        let scans =
            FsHotWatch.ScanMetrics.readSeries (FsHotWatch.ScanMetrics.recordPath tmpDir)

        List.ofSeq restored, loader.Loads, scans |> List.map (fun s -> s.FilesChecked, s.CheckStarts))

/// A cold scan of a tree whose projects need a restore restores them before it loads their
/// model. Restored after, each restore rewrote an assets file the model had been loaded
/// from: the scan replaced its model once per restored project and checked its files again.
[<Fact(Timeout = 60000)>]
let ``a cold scan restores stale projects before it loads their model`` () =
    let restored, loads, scans = coldScanThroughRestore [ "src/First"; "src/Second" ]

    test <@ List.sort restored = [ "src/First/First.fsproj"; "src/Second/Second.fsproj" ] @>
    // One discovery, after the restores: no model replaced.
    test <@ loads = 1 @>
    // Each file started once.
    test <@ scans = [ 2, 2L ] @>

/// A project the loader reaches outside the discovery roots cannot be restored before the
/// first discovery names it. It is restored, and the model loaded again, before any check
/// starts, so no check is cancelled and none runs twice.
[<Fact(Timeout = 60000)>]
let ``a cold scan restores a project found outside the discovery roots before it checks anything`` () =
    let restored, loads, scans =
        coldScanThroughRestore [ "src/Inside"; "packages/analyzers/Outside" ]

    test <@ restored = [ "src/Inside/Inside.fsproj"; "packages/analyzers/Outside/Outside.fsproj" ] @>
    test <@ loads = 2 @>
    test <@ scans = [ 2, 2L ] @>

/// AUTOMATION-1392: a change batch restores a project whose dep inputs it changed BEFORE
/// it re-discovers, as the scan does. Restored after, by the deps gate as each project's
/// tier came up, every restore rewrote an assets file the batch's model had just been
/// loaded from, so the next scan found "a restore changed the package graph" and
/// re-discovered the workspace a second time (land 10-27: 23 serial restores, then a
/// second full re-discovery).
[<Fact(Timeout = 60000)>]
let ``a change batch restores a project whose deps it changed before it re-discovers`` () =
    withTempDir "batch-restore-before-discovery" (fun tmpDir ->
        let directory = Path.Combine(tmpDir, "src", "App")
        Directory.CreateDirectory directory |> ignore
        let projectPath = Path.Combine(directory, "App.fsproj")
        let sourcePath = Path.Combine(directory, "App.fs")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(sourcePath, "module App\nlet x = 1\n")
        let assets = Path.Combine(directory, "obj", "project.assets.json")

        let loader =
            CountingWorkspaceLoader(
                [ { minimalLoadedProject projectPath with
                      SourceFiles = [ sourcePath ] } ]
            )

        // The model generation each restore ran under: 0 = before any discovery.
        let restoredAtLoad = Collections.Concurrent.ConcurrentQueue<int>()

        let fakeRestore (_: string) : DepsFreshness.RestoreRunner =
            fun _ ->
                restoredAtLoad.Enqueue loader.Loads
                Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
                // The first restore resolves Xunit; the one after the dep edit adds Expecto,
                // so a restore after the batch loaded its model moves the package graph.
                let package = if restoredAtLoad.Count = 1 then "Xunit" else "Expecto"
                File.WriteAllText(assets, assetsJson package "restore")
                ProcessHelper.Succeeded(ProcessHelper.ProcessOutput.Drained "restored")

        let callback = ref None

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                sharedChecker.Value
                tmpDir
                { watchingDaemonOptions with
                    Restore = fakeRestore }
                loader
                (fun loaded ->
                    loaded
                    |> List.map (fun p -> makeProjectOptions p.ProjectFileName [ sourcePath ] []))
                watcher

        let batchSeals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "seal-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch when batch.Trigger <> BootScan -> batchSeals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        daemon.ScanAll() |> Async.RunSynchronously
        test <@ List.ofSeq restoredAtLoad = [ 0 ] @>
        test <@ loader.Loads = 1 @>

        // A dep edit: the project file now names a package its assets were not restored for.
        File.SetLastWriteTimeUtc(assets, DateTime.UtcNow.AddMinutes -1.0)

        File.WriteAllText(
            projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Expecto\" /></ItemGroup></Project>"
        )

        (callback.Value |> Option.get) (ProjectChanged [ projectPath ])

        Assert.True(
            SpinWait.SpinUntil((fun () -> not batchSeals.IsEmpty), TimeSpan.FromSeconds 20.0),
            "the project change must produce a sealed cohort"
        )

        // Restored before the batch's one re-discovery loaded the model.
        test <@ List.ofSeq restoredAtLoad = [ 0; 1 ] @>
        test <@ loader.Loads = 2 @>

        // And the next scan has nothing to re-discover: no restore moved the package
        // graph under the model the batch loaded.
        daemon.ScanAll() |> Async.RunSynchronously
        test <@ loader.Loads = 2 @>)

/// FSHW-103: a serving daemon watches before its startup scan discovers, and the scan
/// restores first. The restore's write of `obj/project.assets.json` reached a change batch
/// while no model existed: the batch discovered the tree and checked every file, then the
/// scan checked them all again. On a fresh checkout with check records that was every
/// record replayed twice (8 against 4 in CI run 49870064349). The restore here holds until
/// the batch has had its chance to discover, so the race goes the bad way every time.
[<Fact(Timeout = 60000)>]
let ``a cold daemon's startup restore does not provoke a change batch that checks the tree before the scan`` () =
    withTempDir "startup-restore-echo" (fun tmpDir ->
        let directory = Path.Combine(tmpDir, "src", "App")
        Directory.CreateDirectory directory |> ignore
        let projectPath = Path.Combine(directory, "App.fsproj")
        let sourcePath = Path.Combine(directory, "App.fs")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        File.WriteAllText(sourcePath, "module App\nlet x = 1\n")
        let assets = Path.Combine(directory, "obj", "project.assets.json")

        let loader =
            CountingWorkspaceLoader(
                [ { minimalLoadedProject projectPath with
                      SourceFiles = [ sourcePath ] } ]
            )

        let callback = ref None
        let restores = ref 0

        let fakeRestore (_: string) : DepsFreshness.RestoreRunner =
            fun _ ->
                Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
                File.WriteAllText(assets, assetsJson "Xunit" "restore")

                if Interlocked.Increment &restores.contents = 1 then
                    // The watcher's echo of this write, while the scan is still restoring.
                    Assert.True(
                        SpinWait.SpinUntil((fun () -> callback.Value.IsSome), TimeSpan.FromSeconds 10.0),
                        "the daemon must watch before its startup scan restores"
                    )

                    (callback.Value |> Option.get) (ProjectChanged [ assets ])
                    // A batch that does not wait for the scan's discovery loads the model now.
                    SpinWait.SpinUntil((fun () -> loader.Loads > 0), TimeSpan.FromSeconds 3.0)
                    |> ignore

                ProcessHelper.Succeeded(ProcessHelper.ProcessOutput.Drained "restored")

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- Some onChange

                { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        let daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                sharedChecker.Value
                tmpDir
                { watchingDaemonOptions with
                    Restore = fakeRestore }
                loader
                (fun loaded ->
                    loaded
                    |> List.map (fun p -> makeProjectOptions p.ProjectFileName [ sourcePath ] []))
                watcher

        let batchSeals = System.Collections.Concurrent.ConcurrentQueue<BatchChecked>()

        daemon.RegisterHandler
            { Name = PluginName.create "seal-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch when batch.Trigger <> BootScan -> batchSeals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let cts = new CancellationTokenSource()
        let task = Async.StartAsTask(daemon.RunWithIpc($"fshw-{Guid.NewGuid():N}", cts))

        try
            test <@ daemon.StartupScanSettled.Wait(HangWait) @>
            // One discovery, the scan's.
            test <@ loader.Loads = 1 @>

            // An edit after the scan. Its batch runs after the echo's, in the one change
            // worker, so once it seals the echo's batch has run as well.
            File.WriteAllText(sourcePath, "module App\nlet x = 2\n")
            (callback.Value |> Option.get) (SourceChanged [ sourcePath ])

            Assert.True(
                SpinWait.SpinUntil((fun () -> not batchSeals.IsEmpty), TimeSpan.FromSeconds 20.0),
                "the edit must produce a sealed cohort"
            )

            // The echo was absorbed by the scan's discovery: no batch loaded the model again,
            // and the only cohort is the edit's.
            test <@ loader.Loads = 1 @>

            test
                <@
                    batchSeals
                    |> Seq.map (fun batch -> batch.Files |> List.map AbsFilePath.value)
                    |> List.ofSeq = [ [ sourcePath ] ]
                @>
        finally
            cts.Cancel()

            try
                task.Wait(TimeSpan.FromSeconds 10.0) |> ignore
            with :? AggregateException ->
                ())


[<Fact(Timeout = 5000)>]
let ``the batch line names the changed files that caused it and counts the dependents`` () =
    let triggers = [ for i in 1..12 -> $"/repo/src/F%d{i}.fs" ]

    test
        <@
            Daemon.checkingAfterChangeLine "/repo" triggers 40 = "Checking 40 files after change — 12 changed [src/F1.fs, src/F2.fs, src/F3.fs, src/F4.fs, src/F5.fs, src/F6.fs, src/F7.fs, src/F8.fs, src/F9.fs, src/F10.fs and 2 more], 28 dependent"
        @>

    test
        <@
            Daemon.checkingAfterChangeLine "/repo" [ "/repo/a/A.fs" ] 1 = "Checking 1 files after change — 1 changed [a/A.fs], 0 dependent"
        @>

// ============================================================================
// Re-checking suspect answers in this process
// ============================================================================

/// A daemon over one real, clean source file, scanned once. `body` receives the daemon
/// and the source path.
let private withScannedCleanProject (name: string) (body: Daemon -> string -> unit) =
    withTempDir name (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let projectPath = Path.Combine(srcDir, "Clean.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        let sourcePath = Path.Combine(srcDir, "Clean.fs")
        File.WriteAllText(sourcePath, "module Clean\nlet value = 1\n")

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = [ sourcePath ] }

        let loader = SequencedWorkspaceLoader([ [ loaded ] ])
        loader.Resume(0)

        // The deps guard reads the assets marker; the minimal project is never restored.
        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        File.WriteAllText(Path.Combine(objDir, "project.assets.json"), "{}")
        let checker = sharedChecker.Value

        let fcsOptions =
            let options, _ =
                scriptProjectOptions (
                    checker,
                    sourcePath,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText(sourcePath))
                )
                |> Async.RunSynchronously

            { options with
                ProjectFileName = projectPath
                SourceFiles = [| sourcePath |] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "this test drives every scan itself")

        daemon.ScanAll() |> Async.RunSynchronously

        // The file is clean only under options this fixture makes itself. Script options
        // assume the .NET Framework unless told otherwise, and a check under them reports
        // an error on this one-liner. It showed only when these tests ran alone or in a
        // filtered selection, never in the full suite, so the fixture states its
        // precondition rather than inheriting it from whichever tests ran first.
        test <@ daemon.Host.FailingReasons false |> Map.isEmpty @>
        body daemon sourcePath)

/// The entry a check that declared a type incompatible with itself leaves behind.
let private suspectEntry: ErrorLedger.ErrorEntry =
    { Message = "The type 'Clean.T' does not match the type 'Clean.T'"
      Severity = ErrorLedger.DiagnosticSeverity.Error
      Line = 2
      Column = 4
      Code = None
      Detail = None }

/// The settle a `check` grades after, with a bound fit for a test.
let private settleForVerdict (daemon: Daemon) =
    daemon.SettleForVerdict(Ipc.WaitBound.After(TimeSpan.FromSeconds 30.0), CancellationToken.None).Wait()

let private suspectEntries (daemon: Daemon) =
    daemon.Host.GetErrorsByPlugin(PluginActivity.FcsInternalPluginName)

[<Fact(Timeout = 60000)>]
let ``a check that settles holding a suspect answer re-checks it once and grades a clean ledger`` () =
    withScannedCleanProject "daemon-suspect-settle" (fun daemon sourcePath ->
        daemon.Host.ReportErrors(PluginActivity.FcsInternalPluginName, sourcePath, [ suspectEntry ])
        test <@ (suspectEntries daemon).ContainsKey sourcePath @>

        settleForVerdict daemon

        // Every check writes both ledger keys, so the entry is gone only because the file
        // was checked again and its new answer declared no type incompatible with itself.
        test <@ (suspectEntries daemon).IsEmpty @>)

[<Fact(Timeout = 60000)>]
let ``a tree is re-checked once: a suspect answer that returns on it stays for the verdict`` () =
    withScannedCleanProject "daemon-suspect-once" (fun daemon sourcePath ->
        daemon.Host.ReportErrors(PluginActivity.FcsInternalPluginName, sourcePath, [ suspectEntry ])
        settleForVerdict daemon
        test <@ (suspectEntries daemon).IsEmpty @>

        // The same tree, suspect again: its one re-check is spent, so the entry stays and
        // the verdict reads it as no verdict rather than retrying.
        daemon.Host.ReportErrors(PluginActivity.FcsInternalPluginName, sourcePath, [ suspectEntry ])

        let second =
            daemon.RecheckSuspectOnce(fun () -> daemon.Settle()) |> Async.RunSynchronously

        test <@ second = None @>
        test <@ (suspectEntries daemon).ContainsKey sourcePath @>)

let private withError severity message : ErrorLedger.ErrorEntry =
    { suspectEntry with
        Severity = severity
        Message = message }

let private fcsEntries (daemon: Daemon) =
    daemon.Host.GetErrorsByPlugin(PluginActivity.FcsPluginName)

let private holds (daemon: Daemon) (file: string) (message: string) =
    fcsEntries daemon
    |> Map.tryFind file
    |> Option.exists (List.exists (fun e -> e.Message = message))

[<Fact(Timeout = 60000)>]
let ``a diagnostic-only red in an untouched file is re-checked once before the verdict is graded`` () =
    withScannedCleanProject "daemon-diag-only" (fun daemon sourcePath ->
        daemon.Host.ReportErrors(
            PluginActivity.FcsPluginName,
            sourcePath,
            [ withError ErrorLedger.DiagnosticSeverity.Error "a stale diagnostic" ]
        )

        settleForVerdict daemon

        // Gone only because the file was checked again: every check rewrites its ledger
        // key, and the fixture's scripted options can add an entry of their own, so the
        // assertion names the entry this test planted.
        test <@ not (holds daemon sourcePath "a stale diagnostic") @>)

[<Fact(Timeout = 60000)>]
let ``the re-check files a receipt a later reader finds by tree`` () =
    withScannedCleanProject "daemon-diag-receipt" (fun daemon sourcePath ->
        daemon.Host.ReportErrors(
            PluginActivity.FcsPluginName,
            sourcePath,
            [ withError ErrorLedger.DiagnosticSeverity.Error "a stale diagnostic" ]
        )

        settleForVerdict daemon

        let root = daemon.RepoRoot
        let tree = (FsHotWatch.TreeHash.compute root []).Hash
        let store = OutcomeStore.openFor root ignore
        let relative = System.IO.Path.GetRelativePath(root, sourcePath).Replace('\\', '/')

        let filed = SuspectRecheck.Receipt.read store tree
        test <@ filed |> Option.map _.Tree = Some tree @>

        test <@ filed |> Option.map _.Rechecked = Some [ relative, SuspectRecheck.Reason.DiagnosticOnly ] @>)

[<Fact(Timeout = 60000)>]
let ``a diagnostic red in a file edited under this daemon is left for the verdict`` () =
    withScannedCleanProject "daemon-diag-edited" (fun daemon sourcePath ->
        daemon.NoteEdited [ SourceChanged [ sourcePath ] ]

        daemon.Host.ReportErrors(
            PluginActivity.FcsPluginName,
            sourcePath,
            [ withError ErrorLedger.DiagnosticSeverity.Error "a real error" ]
        )

        settleForVerdict daemon
        test <@ holds daemon sourcePath "a real error" @>)

[<Fact(Timeout = 60000)>]
let ``a diagnostic red beside a test failure is left for the verdict`` () =
    withScannedCleanProject "daemon-diag-beside" (fun daemon sourcePath ->
        daemon.Host.ReportErrors(
            PluginActivity.FcsPluginName,
            sourcePath,
            [ withError ErrorLedger.DiagnosticSeverity.Error "a real error" ]
        )

        daemon.Host.ReportErrors(
            PluginActivity.TestPrunePluginName,
            sourcePath + ".tests",
            [ withError ErrorLedger.DiagnosticSeverity.Error "a test failed" ]
        )

        settleForVerdict daemon
        test <@ holds daemon sourcePath "a real error" @>)

[<Fact(Timeout = 60000)>]
let ``a warning in an untouched file is not re-checked`` () =
    withScannedCleanProject "daemon-diag-warning" (fun daemon sourcePath ->
        daemon.Host.ReportErrors(
            PluginActivity.FcsPluginName,
            sourcePath,
            [ withError ErrorLedger.DiagnosticSeverity.Warning "a standing warning" ]
        )

        settleForVerdict daemon
        test <@ holds daemon sourcePath "a standing warning" @>)

type private HeldRunMsg = | HeldRunDone

[<Fact(Timeout = 60000)>]
let ``the settle re-check waits for a held test run and never interrupts it`` () =
    withScannedCleanProject "daemon-suspect-settle-held" (fun daemon sourcePath ->
        use workerGo = new ManualResetEventSlim(false)
        use claimed = new ManualResetEventSlim(false)
        let finished = ref false

        daemon.RegisterHandler
            { Name = PluginName.create "test-run"
              Init = ()
              Update =
                fun ctx state event ->
                    async {
                        match event with
                        | BuildCompleted _ ->
                            match
                                ctx.RunExclusive
                                    "tests"
                                    (async {
                                        claimed.Set()
                                        workerGo.Wait()
                                        return HeldRunDone
                                    })
                            with
                            | Claimed -> ()
                            | SlotBusy -> failwith "test setup: expected to claim the tests key"
                        | Custom HeldRunDone -> finished.Value <- true
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        try
            daemon.Host.ReportErrors(PluginActivity.FcsInternalPluginName, sourcePath, [ suspectEntry ])
            daemon.Host.EmitBuildCompleted(BuildSucceeded)
            Assert.True(claimed.Wait(HangWait), "the test run must start")

            // The wait the re-check makes while the run holds its key. What it sees is
            // recorded, then the run is allowed to finish on its own.
            let seenWhileHeld = ResizeArray<bool * bool>()

            let awaitQuiet () =
                async {
                    seenWhileHeld.Add((suspectEntries daemon).ContainsKey sourcePath, finished.Value)
                    workerGo.Set()
                    do! daemon.Settle()
                }

            let outcome = daemon.RecheckSuspectOnce awaitQuiet |> Async.RunSynchronously

            test <@ outcome = Some(SuspectRecheck.Settled.Cleared [ sourcePath ]) @>
            // First wait: the entry had not been dropped, and the run was still going.
            test <@ seenWhileHeld[0] = (true, false) @>
            // The run finished on its own, and the entry was then re-checked away.
            test <@ finished.Value @>
            test <@ (suspectEntries daemon).IsEmpty @>
        finally
            workerGo.Set())

/// Two source files of one project, checked by daemons that file and read check records.
/// `body` receives a function that starts a new daemon (a new checker, no in-memory
/// answer) over the same tree and store, the project's options and the file to suspect.
let private withRecordedProject
    (name: string)
    (suspectBody: string)
    (body: (unit -> Daemon) -> FSharp.Compiler.CodeAnalysis.FSharpProjectOptions -> string -> unit)
    =
    withTempDir name (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(Path.Combine(srcDir, "obj")) |> ignore
        let projectPath = Path.Combine(srcDir, "Recorded.fsproj")
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        // Newer than the project, or the deps guard restores it.
        File.WriteAllText(Path.Combine(srcDir, "obj", "project.assets.json"), "{}")
        let suspect = Path.Combine(srcDir, "Suspect.fs")
        let after = Path.Combine(srcDir, "After.fs")
        File.WriteAllText(suspect, $"module Suspect\n%s{suspectBody}\n")
        File.WriteAllText(after, "module After\nlet other = 2\n")

        let loaded =
            { minimalLoadedProject projectPath with
                SourceFiles = [ suspect; after ] }

        let fcsOptions =
            let options, _ =
                scriptProjectOptions (
                    sharedChecker.Value,
                    suspect,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText suspect)
                )
                |> Async.RunSynchronously

            { options with
                ProjectFileName = projectPath
                SourceFiles = [| suspect; after |] }

        let daemonOver () =
            let loader = SequencedWorkspaceLoader([ [ loaded ] ])
            loader.Resume(0)

            Daemon.createWithWorkspaceLoaderAndWatcher
                (Daemon.createChecker ())
                tmpDir
                { oneShotDaemonOptions with
                    RunMode = Daemon.RunMode.OneShot
                    CheckRecords = true }
                loader
                (fun projects -> projects |> List.map (fun _ -> fcsOptions))
                (fun _ _ _ _ _ -> failwith "this test drives every scan itself")

        body daemonOver fcsOptions suspect)

/// The record on file for `file`: its key and outputs.
let private recordOf (daemon: Daemon) (options: FSharp.Compiler.CodeAnalysis.FSharpProjectOptions) (file: string) =
    daemon.Pipeline.ReplayProject options
    |> List.pick (fun record ->
        if record.File = file then
            record.Outputs |> Option.map (fun outputs -> record.Key, outputs)
        else
            None)

[<Fact(Timeout = 120000)>]
let ``a false error on file as a check record is re-checked by the compiler, and the clean answer replaces it`` () =
    // FSHW-142: the re-check dropped the in-memory answer and then read the same record back.
    withRecordedProject "daemon-suspect-record" "let value = 1" (fun daemonOver options suspect ->
        let falseError =
            "The type 'Ionide.ProjInfo.Types.ProjectOptions list' is not compatible with the type 'Ionide.ProjInfo.Types.ProjectOptions seq'"

        // A daemon files clean records; then the suspect file's says what FCS once claimed.
        do
            use first = daemonOver ()
            first.ScanAll() |> Async.RunSynchronously
            test <@ first.Host.FailingReasons false |> Map.isEmpty @>
            let key, clean = recordOf first options suspect
            let store = OutcomeStore.openFor first.RepoRoot ignore

            let filed =
                CheckRecords.file
                    store
                    (CheckRecords.LastKeys.at store)
                    (Some first.RepoRoot)
                    "an earlier daemon"
                    options.ProjectFileName
                    suspect
                    key
                    { clean with
                        Diagnostics =
                            [ { FileName = suspect
                                StartLine = 2
                                StartColumn = 4
                                EndLine = 2
                                EndColumn = 9
                                ErrorNumber = 1
                                Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error
                                Subcategory = "typecheck"
                                Message = falseError } ]
                        ApiSignature = None }

            test <@ filed @>

        do
            use second = daemonOver ()
            second.ScanAll() |> Async.RunSynchronously
            // Precondition: the false error is replayed, so the re-check has work to do.
            test <@ holds second suspect falseError @>
            let startsBefore = second.Pipeline.CheckStarts

            let outcome =
                second.RecheckSuspectOnce(fun () -> second.Settle()) |> Async.RunSynchronously

            test <@ outcome = Some(SuspectRecheck.Settled.Cleared [ suspect ]) @>
            let logged = outcome |> Option.map SuspectRecheck.logLine

            test <@ logged = Some $"re-checked 1 suspect file(s) once for this tree: %s{suspect}; no survivor" @>

            test <@ second.Host.FailingReasons false |> Map.isEmpty @>
            // The compiler was asked about the suspect file and no other.
            test <@ second.Pipeline.CheckStarts = startsBefore + 1L @>

        use third = daemonOver ()
        test <@ (recordOf third options suspect |> snd).Diagnostics |> List.isEmpty @>
        third.ScanAll() |> Async.RunSynchronously
        test <@ third.Host.FailingReasons false |> Map.isEmpty @>)

[<Fact(Timeout = 120000)>]
let ``a type error the compiler still reports on the re-check stays red`` () =
    withRecordedProject "daemon-suspect-real" "let value: int = \"text\"" (fun daemonOver options suspect ->
        do
            use first = daemonOver ()
            first.ScanAll() |> Async.RunSynchronously
            test <@ (recordOf first options suspect |> snd).Diagnostics |> List.isEmpty |> not @>

        use second = daemonOver ()
        second.ScanAll() |> Async.RunSynchronously
        test <@ (fcsEntries second).ContainsKey suspect @>
        let startsBefore = second.Pipeline.CheckStarts

        let outcome =
            second.RecheckSuspectOnce(fun () -> second.Settle()) |> Async.RunSynchronously

        test <@ outcome |> Option.map SuspectRecheck.Settled.survivors = Some [ suspect ] @>
        test <@ (fcsEntries second).ContainsKey suspect @>
        // Red on two answers made now, the daemon's checker's and a fresh one's, not on the
        // saved one.
        test <@ second.Pipeline.CheckStarts = startsBefore + 2L @>

        test
            <@
                match outcome with
                | Some(SuspectRecheck.Settled.AskedFresh(_, [ compared ], _)) ->
                    not compared.Own.IsEmpty
                    && compared.Fresh = SuspectRecheck.FreshAnswer.Red compared.Own
                | _ -> false
            @>

        // The record on file still says so to the next daemon.
        use third = daemonOver ()
        test <@ (recordOf third options suspect |> snd).Diagnostics |> List.isEmpty |> not @>)

/// What a checker answers when it is asked to check one file.
type private CheckAnswer =
    FSharp.Compiler.CodeAnalysis.FSharpParseFileResults * FSharp.Compiler.CodeAnalysis.FSharpCheckFileAnswer

/// Make `daemon`'s own checker answer `falseAnswer` whenever it is asked about `suspect`,
/// however often and in whatever generation. Every other checker answers truly.
let private keepLying (daemon: Daemon) (suspect: string) (falseAnswer: CheckAnswer) =
    daemon.Pipeline.AskThrough(fun checker path snapshot ->
        if obj.ReferenceEquals(checker, daemon.Checker) && path = suspect then
            async.Return falseAnswer
        else
            ProjectSnapshots.parseAndCheck checker path snapshot)

[<Fact(Timeout = 120000)>]
let ``a false error the daemon's checker keeps giving is cleared by a fresh checker, whose record replaces it`` () =
    // FSHW-149: FSHW-129's land gate went red on a file that compiles. The error survived the
    // re-check, because the bad state was the checker's own.
    withRecordedProject "daemon-suspect-lying" "let value = 1" (fun daemonOver options suspect ->
        // What a checker says about the file when it holds other text for it.
        let falseAnswer =
            sharedChecker.Value.ParseAndCheckFileInProject(
                suspect,
                0,
                FSharp.Compiler.Text.SourceText.ofString "module Suspect\nlet value: int = \"text\"\n",
                options
            )
            |> Async.RunSynchronously

        do
            use first = daemonOver ()
            keepLying first suspect falseAnswer
            first.ScanAll() |> Async.RunSynchronously
            // Preconditions: the daemon is red, and so is the record it filed.
            test <@ (fcsEntries first).ContainsKey suspect @>
            test <@ (recordOf first options suspect |> snd).Diagnostics |> List.isEmpty |> not @>

            let outcome =
                first.RecheckSuspectOnce(fun () -> first.Settle()) |> Async.RunSynchronously

            test <@ first.Host.FailingReasons false |> Map.isEmpty @>

            match outcome with
            | Some(SuspectRecheck.Settled.AskedFresh(files, [ compared ], _) as settled) ->
                test <@ files = [ suspect ] && compared.File = suspect @>
                test <@ compared.Fresh = SuspectRecheck.FreshAnswer.Clean @>
                // The line the daemon logs holds both answers.
                let line = SuspectRecheck.logLine settled
                test <@ line.Contains "still reported [fcs line 2: " @>
                test <@ line.Contains "reported nothing" @>
            | other -> failwith $"expected a fresh checker's answer, got %A{other}"

            // The fresh checker is let go of, and its answer still stands on the next scan.
            first.ScanAll() |> Async.RunSynchronously
            test <@ first.Host.FailingReasons false |> Map.isEmpty @>

        use later = daemonOver ()
        test <@ (recordOf later options suspect |> snd).Diagnostics |> List.isEmpty @>
        later.ScanAll() |> Async.RunSynchronously
        test <@ later.Host.FailingReasons false |> Map.isEmpty @>)

[<Fact>]
let ``fshw format names each file the formatter could not process instead of counting it as formatted`` () =
    let run: PluginHost.PreprocessorsRun =
        { Modified = []
          Lines = []
          Evidence = [ "dotnet fantomas 7.0.5 (pinned in .config/dotnet-tools.json)" ]
          Refused = []
          Failures = [ "/r/Bad.fs", "Could not parse file." ] }

    test
        <@
            renderFormatAll [ "/r/Good.fs"; "/r/Bad.fs" ] run = "formatted 0 of 2 files, could not format 1 (/r/Bad.fs: Could not parse file.) — dotnet fantomas 7.0.5 (pinned in .config/dotnet-tools.json)"
        @>

    test
        <@
            renderFormatAll [ "/r/Good.fs" ] { run with Failures = [] } = "formatted 0 of 1 files — dotnet fantomas 7.0.5 (pinned in .config/dotnet-tools.json)"
        @>

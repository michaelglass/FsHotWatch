/// A daemon that has not yet begun its first discovery: the seconds between it starting
/// to serve and its startup scan reaching discovery, during which a client can already
/// have asked for a run.
module FsHotWatch.Tests.ColdDaemonDiscoveryTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Daemon
open FsHotWatch.ProjectModel
open FsHotWatch.PluginFramework
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.Tests.TestHelpers
open Ionide.ProjInfo

/// A workspace whose evaluation loads exactly these projects, at once.
type private FixedLoader(projects: Types.ProjectOptions list) =
    let notifications = Event<Types.WorkspaceProjectState>()

    interface IWorkspaceLoader with
        member _.LoadProjects(_projectPaths) = projects :> seq<_>
        member _.LoadProjects(_projectPaths, _customProperties, _binaryLog) = projects :> seq<_>
        member _.LoadSln(_solutionPath) = projects :> seq<_>
        member _.LoadSln(_solutionPath, _customProperties, _binaryLog) = projects :> seq<_>

        [<CLIEvent>]
        member _.Notifications = notifications.Publish

let private loadedProject (projectPath: string) : Types.ProjectOptions =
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

/// A project whose test command signals it started, then waits to be released.
let private heldProject (started: string) (release: string) : TestConfig =
    { Project = "ProjA"
      Command = "sh"
      Args = $"-c \"touch '%s{started}'; while [ ! -f '%s{release}' ]; do sleep 0.05; done; exit 0\""
      Group = "default"
      Environment = []
      FilterTemplate = None
      ClassJoin = " "
      TimeoutSec = None
      ReportVerificationFormat = Disabled
      Starvation = None
      CheckSkip = None
      NameHungTests = false
      Weight = 1.0
      AlwaysClasses = [] }

let private isAvailable (observation: Observation) =
    match observation with
    | Observation.Available _ -> true
    | Observation.Unobserved
    | Observation.Rediscovering _
    | Observation.Unavailable _ -> false

let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

/// The window a real daemon opens: it serves before its startup scan begins, and the scan
/// restores before it discovers. The serve callback is that window, so what it asks for
/// is what a client connecting first would have asked for.
[<Fact(Timeout = 60000)>]
let ``a run asked for before the first discovery has begun waits for the model and is not revoked`` () =
    withTempDir "cold-discovery" (fun repoRoot ->
        let srcDir = Path.Combine(repoRoot, "src")
        Directory.CreateDirectory(Path.Combine(srcDir, "obj")) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "obj", "project.assets.json"), "{}")
        File.WriteAllText(Path.Combine(srcDir, "Value.fs"), "module Value\nlet answer = 1\n")
        let projectPath = Path.Combine(srcDir, "Probe.fsproj")
        File.WriteAllText(projectPath, "<Project />")
        let started = Path.Combine(repoRoot, "started")
        let release = Path.Combine(repoRoot, "release")
        let lines = Collections.Concurrent.ConcurrentQueue<string>()

        use _sink =
            Logging.installSink
                { Write = lines.Enqueue
                  Level = Logging.LogLevel.Debug
                  File = None }

        let completion () =
            lines |> Seq.tryFind (fun l -> l.Contains " completed: launched under ")

        use daemon =
            Daemon.createWithWorkspaceLoader
                nullChecker
                repoRoot
                oneShotDaemonOptions
                (FixedLoader [ loadedProject projectPath ])
                (fun projects -> projects |> List.map (fun p -> makeProjectOptions p.ProjectFileName [] []))

        daemon.RegisterHandler(
            create ":memory:" repoRoot (Some [ heldProject started release ]) None None None None []
        )

        let serve (_: FsHotWatch.Ipc.DaemonRpcConfig) (_: CancellationTokenSource) =
            async {
                Task.Run(fun () ->
                    daemon.Host.RunCommand("run-tests", [| "{}" |])
                    |> Async.RunSynchronously
                    |> ignore)
                |> ignore

                // Held here, the startup scan has not begun: the launch has either
                // started its tests or said it is waiting.
                waitUntil
                    (fun () ->
                        File.Exists started
                        || lines |> Seq.exists (fun l -> l.Contains "is in flight; waiting"))
                    15000
            }

        use cts = new CancellationTokenSource()

        let running =
            Async.StartAsTask(daemon.RunWith(serve, TimeSpan.FromSeconds 5.0, DateTime.UtcNow, cts))

        try
            waitUntil (fun () -> isAvailable (daemon.ProjectModel())) 20000
            File.WriteAllText(release, "")
            waitUntil (fun () -> (completion ()).IsSome) 20000

            test
                <@
                    completion ()
                    |> Option.exists (fun l -> l.Contains "launched under project model generation 1,")
                @>

            test <@ completion () |> Option.exists (fun l -> l.Contains "receipt earned") @>
        finally
            File.WriteAllText(release, "")
            cts.Cancel()

            try
                running.Wait(TimeSpan.FromSeconds 10.0) |> ignore
            with _ ->
                ())

let private settled: DiscoverySnapshot =
    { Discovered = 1
      Loaded = 1
      OptionsMapped = 1
      Registered = 1 }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coordinator that expects a discovery tells a reader to wait before any attempt began`` () =
    let announced = Collections.Concurrent.ConcurrentQueue<Observation>()
    let coordinator = DiscoveryCoordinator(announced.Enqueue)

    coordinator.ExpectFirstDiscovery()

    test
        <@
            match coordinator.Observation with
            | Observation.Rediscovering _ -> true
            | _ -> false
        @>

    test <@ announced.Count = 1 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an expected discovery that arrives ends as its model, with nothing left to wait for`` () =
    let coordinator = DiscoveryCoordinator()
    coordinator.ExpectFirstDiscovery()

    coordinator.Run(fun () -> async { return settled, () })
    |> Async.RunSynchronously

    coordinator.FirstDiscoveryNoLongerExpected()

    test <@ isAvailable coordinator.Observation @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a startup scan that ends without discovering stops the wait`` () =
    let announced = Collections.Concurrent.ConcurrentQueue<Observation>()
    let coordinator = DiscoveryCoordinator(announced.Enqueue)
    coordinator.ExpectFirstDiscovery()

    coordinator.FirstDiscoveryNoLongerExpected()

    test <@ coordinator.Observation = Observation.Unobserved @>
    test <@ announced.ToArray() |> Array.last = Observation.Unobserved @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``expecting a discovery once a model exists changes nothing`` () =
    let coordinator = DiscoveryCoordinator()

    coordinator.Run(fun () -> async { return settled, () })
    |> Async.RunSynchronously

    coordinator.ExpectFirstDiscovery()

    test <@ isAvailable coordinator.Observation @>

/// Rewrites each offered file to "formatted".
let private rewritingFormatter =
    { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
        member _.Name = "format"

        member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =
            let files = repoFiles |> List.map FsHotWatch.RepoFiles.path

            for file in files do
                File.WriteAllText(file, "formatted")

            Ok
                { Modified = files
                  Considered = files.Length
                  Failures = []
                  Evidence = "test formatter" }

        member _.Dispose() = () }

/// What `fshw format` answers when it is the first thing asked of a daemon whose startup
/// scan has not begun, in a workspace of one project holding one unformatted file; and what
/// that file then holds.
let private formatAskedFirst (load: string -> Types.ProjectOptions list) : Result<string, string> * string =
    withTempDir "cold-format" (fun repoRoot ->
        let srcDir = Path.Combine(repoRoot, "src")
        Directory.CreateDirectory(Path.Combine(srcDir, "obj")) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "obj", "project.assets.json"), "{}")
        let source = Path.Combine(srcDir, "Value.fs")
        File.WriteAllText(source, "unformatted")
        let projectPath = Path.Combine(srcDir, "Probe.fsproj")
        File.WriteAllText(projectPath, "<Project />")
        let lines = Collections.Concurrent.ConcurrentQueue<string>()

        use _sink =
            Logging.installSink
                { Write = lines.Enqueue
                  Level = Logging.LogLevel.Info
                  File = None }

        use daemon =
            Daemon.createWithWorkspaceLoader
                nullChecker
                repoRoot
                oneShotDaemonOptions
                (FixedLoader(load projectPath))
                (fun projects ->
                    projects
                    |> List.map (fun p -> makeProjectOptions p.ProjectFileName [ source ] []))

        daemon.RegisterPreprocessor rewritingFormatter

        let answer =
            TaskCompletionSource<Result<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

        let serve (rpc: FsHotWatch.Ipc.DaemonRpcConfig) (_: CancellationTokenSource) =
            async {
                Task.Run(fun () -> rpc.FormatAll() |> Async.RunSynchronously |> answer.SetResult)
                |> ignore

                // Held here, the startup scan has not begun: the format has either
                // answered already or said it is waiting.
                waitUntil
                    (fun () ->
                        answer.Task.IsCompleted
                        || lines
                           |> Seq.exists (fun l -> l.Contains "waiting for the first project discovery"))
                    15000
            }

        use cts = new CancellationTokenSource()

        let running =
            Async.StartAsTask(daemon.RunWith(serve, TimeSpan.FromSeconds 5.0, DateTime.UtcNow, cts))

        try
            waitUntil (fun () -> answer.Task.IsCompleted) 20000
            answer.Task.Result, File.ReadAllText source
        finally
            cts.Cancel()

            try
                running.Wait(TimeSpan.FromSeconds 10.0) |> ignore
            with _ ->
                ())

[<Fact(Timeout = 60000)>]
let ``a format asked for before the first discovery has begun formats the unformatted file`` () =
    let answer, source = formatAskedFirst (fun project -> [ loadedProject project ])

    test <@ answer = Ok "formatted 1 of 1 files — test formatter" @>
    test <@ source = "formatted" @>

[<Fact(Timeout = 60000)>]
let ``a format whose discovery loaded no project is refused and names the loading failure`` () =
    let answer, source = formatAskedFirst (fun _ -> [])

    test
        <@
            match answer with
            | Result.Error why -> why.Contains "nothing was formatted" && why.Contains "PROJECT LOADING FAILED"
            | Ok _ -> false
        @>

    test <@ source = "unformatted" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``no files to format is an answer only under a completed discovery`` () =
    let refused: Result<string list, string> -> bool =
        function
        | Result.Error _ -> true
        | Ok _ -> false

    test <@ filesToFormat (ofCompleted 1L settled) [] = Ok [] @>

    test
        <@
            filesToFormat
                (ofCompleted
                    1L
                    { Discovered = 0
                      Loaded = 0
                      OptionsMapped = 0
                      Registered = 0 })
                [] = Ok []
        @>

    test <@ filesToFormat Observation.Unobserved [] |> refused @>
    test <@ filesToFormat (Observation.Rediscovering 1L) [] |> refused @>
    test <@ filesToFormat (ofCompleted 1L { settled with Registered = 0 }) [] |> refused @>
    test <@ filesToFormat Observation.Unobserved [ "/r/A.fs" ] = Ok [ "/r/A.fs" ] @>

/// Records each batch of changed sources a plugin named `name` is handed.
let private sourceRecorder (name: string) : PluginHandler<unit, obj> * (unit -> string list list) =
    let batches = Collections.Concurrent.ConcurrentQueue<string list>()

    let handler =
        { Name = PluginName.create name
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | FsHotWatch.Events.FileChanged(FsHotWatch.Events.SourceChanged files) -> batches.Enqueue files
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    handler, (fun () -> List.ofSeq batches)

/// FSHW-157: `test-rerun` prints `rerun build` as the remedy for stale build output. With no
/// daemon running that command starts one and asks first, before the startup scan has
/// discovered anything, and it was refused for having no source files registered.
[<Fact(Timeout = 60000)>]
let ``a plugin rerun asked for before the first discovery has begun waits for the sources and re-fires over them`` () =
    withTempDir "cold-rerun" (fun repoRoot ->
        let srcDir = Path.Combine(repoRoot, "src")
        Directory.CreateDirectory(Path.Combine(srcDir, "obj")) |> ignore
        File.WriteAllText(Path.Combine(srcDir, "obj", "project.assets.json"), "{}")
        let source = Path.Combine(srcDir, "Value.fs")
        File.WriteAllText(source, "module Value\nlet answer = 1\n")
        let projectPath = Path.Combine(srcDir, "Probe.fsproj")
        File.WriteAllText(projectPath, "<Project />")
        let lines = Collections.Concurrent.ConcurrentQueue<string>()

        use _sink =
            Logging.installSink
                { Write = lines.Enqueue
                  Level = Logging.LogLevel.Info
                  File = None }

        use daemon =
            Daemon.createWithWorkspaceLoader
                nullChecker
                repoRoot
                oneShotDaemonOptions
                (FixedLoader [ loadedProject projectPath ])
                (fun projects ->
                    projects
                    |> List.map (fun p -> makeProjectOptions p.ProjectFileName [ source ] []))

        let handler, batches = sourceRecorder "build-like"
        daemon.RegisterHandler handler

        let answer =
            TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

        let serve (rpc: FsHotWatch.Ipc.DaemonRpcConfig) (_: CancellationTokenSource) =
            async {
                Task.Run(fun () -> rpc.RerunPlugin "build-like" |> Async.RunSynchronously |> answer.SetResult)
                |> ignore

                // Held here, the startup scan has not begun: the rerun has either answered
                // already or said it is waiting.
                waitUntil
                    (fun () ->
                        answer.Task.IsCompleted
                        || lines
                           |> Seq.exists (fun l -> l.Contains "waiting for the first project discovery"))
                    15000
            }

        use cts = new CancellationTokenSource()

        let running =
            Async.StartAsTask(daemon.RunWith(serve, TimeSpan.FromSeconds 5.0, DateTime.UtcNow, cts))

        try
            waitUntil (fun () -> answer.Task.IsCompleted) 20000
            test <@ answer.Task.Result = Ok() @>

            // The startup scan announces the same sources once; the second batch is the rerun's.
            waitUntil (fun () -> (batches ()).Length >= 2) 20000
            test <@ batches () |> List.forall ((=) [ source ]) @>
        finally
            cts.Cancel()

            try
                running.Wait(TimeSpan.FromSeconds 10.0) |> ignore
            with _ ->
                ())

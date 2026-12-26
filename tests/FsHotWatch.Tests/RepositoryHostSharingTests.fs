/// Two worktrees checked under one virtual root, through one checker: a project whose
/// content is the same in both is checked once, and its results serve both sessions.
/// A project whose content differs is checked at its own worktree's paths.
module FsHotWatch.Tests.RepositoryHostSharingTests

open System
open System.Collections.Concurrent
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Analyzers
open FsHotWatch.AttachHandshake
open FsHotWatch.Events
open FsHotWatch.RepositoryIdentity
open FsHotWatch.SessionRegistry
open FsHotWatch.SessionScope
open FsHotWatch.Tests.TestHelpers

let private inertWatcher: Daemon.Daemon.WatcherFactory =
    fun _ _ _ _ _ ->
        { Mode = Watcher.WatcherMode.NativeEvents
          Disposables = [] }

/// A project at `src/<Name>/<Name>.fsproj` of one source file.
type private Project =
    {
        Name: string
        /// The source file, relative to the project's directory.
        File: string
        Source: string
        /// The names of the projects it references.
        References: string list
    }

let private projectText (project: Project) =
    let references =
        project.References
        |> List.map (fun name -> $"""<ProjectReference Include="../%s{name}/%s{name}.fsproj" />""")
        |> String.concat ""

    $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include="%s{project.File}" />%s{references}</ItemGroup></Project>"""

let private libSource = "module Lib\nlet answer: int = \"no\"\n"

/// What the worktrees of a world hold and run beside the defaults.
[<NoComparison; NoEquality>]
type private Setup =
    {
        Projects: Project list
        /// Writes a worktree's own files, given its root, before its session starts.
        Write: string -> unit
        /// Registers a session's plugins, given its root, before its first scan.
        Register: string -> Daemon.Daemon -> unit
    }

let private lib (source: string) : Project =
    { Name = "Lib"
      File = "Lib.fs"
      Source = source
      References = [] }

let private plain: Setup =
    { Projects = [ lib libSource ]
      Write = ignore
      Register = fun _ _ -> () }

let private writeWorktree (setup: Setup) (root: string) =
    let fsprojs =
        setup.Projects
        |> List.map (fun project ->
            let dir = Path.Combine(root, "src", project.Name)
            let source = Path.Combine(dir, project.File)
            let fsproj = Path.Combine(dir, $"%s{project.Name}.fsproj")
            Directory.CreateDirectory(Path.GetDirectoryName source) |> ignore
            File.WriteAllText(fsproj, projectText project)
            File.WriteAllText(source, project.Source)
            fsproj)

    setup.Write root

    for fsproj in fsprojs do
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

let private resolved (root: string) =
    match resolveWorktree root with
    | Ok r -> r
    | Error e -> failwith (IdentityError.describe e)

[<NoComparison; NoEquality>]
type private World =
    { A: ResolvedWorktree
      B: ResolvedWorktree
      VirtualRoot: string
      Registry: SessionRegistry
      SessionA: WorktreeSession
      SessionB: WorktreeSession
      Logged: ConcurrentQueue<string> }

let private start (registry: SessionRegistry) (worktree: ResolvedWorktree) =
    let id =
        { Repository = worktree.Repository
          Worktree = worktree.Worktree
          Incarnation = SessionIncarnation.mint () }

    let spec =
        { Worktree = worktree
          Config = ConfigDigest.ofText "sharing"
          Environment = SessionEnvironment.ofProcess worktree.Root.Value
          Sink =
            { Write = ignore
              Level = Logging.LogLevel.Info
              File = None }
          Owned = [] }

    match registry.Start(id, spec) with
    | Ok session -> session
    | Error e -> failwith e

/// Two sessions of identical worktrees, with the virtual root on or off.
let private withWorldOf (setup: Setup) (framesOn: bool) (body: World -> unit) =
    withTempDir "sharing" (fun dir ->
        let canonical =
            match canonicalize dir with
            | Ok c -> c.Value
            | Error e -> failwith (IdentityError.describe e)

        let rootA = Path.Combine(canonical, "r")
        Directory.CreateDirectory(Path.Combine(rootA, ".jj", "repo")) |> ignore
        let rootB = Path.Combine(rootA, ".workspaces", "b")
        Directory.CreateDirectory(Path.Combine(rootB, ".jj")) |> ignore
        File.WriteAllText(Path.Combine(rootB, ".jj", "repo"), "../../../.jj/repo")
        writeWorktree setup rootA
        writeWorktree setup rootB

        let virtualRoot = Path.Combine(canonical, "state", "virtual")

        let partitions =
            CheckerPartitions.Partitions Daemon.Daemon.createCheckerWithCacheSizes

        let checks = WorkScheduler.Scheduler Environment.ProcessorCount
        let canonicalProjects = CanonicalProjects.Registry()
        let logged = ConcurrentQueue<string>()

        let factory (spec: SessionSpec) =
            let root = spec.Worktree.Root.Value

            let daemon =
                Daemon.Daemon.createUsing
                    Daemon.Daemon.createCheckerWithCacheSizes
                    root
                    { watchingDaemonOptions with
                        Hosting =
                            DaemonHosting.hostedUnderFrames
                                inertWatcher
                                partitions.For
                                (if framesOn then
                                     SessionFrames.choice
                                         canonicalProjects
                                         (SessionFrames.Report())
                                         root
                                         virtualRoot
                                         logged.Enqueue
                                 else
                                     PathFrame.realPaths)
                                checks }

            setup.Register root daemon
            daemon

        use registry = new SessionRegistry(factory)
        let a = resolved rootA
        let b = resolved rootB
        let sessionA = start registry a
        test <@ waitUntilTrue (fun () -> sessionA.Daemon.GetScanGeneration() > 0L) 300000 @>
        let sessionB = start registry b
        test <@ waitUntilTrue (fun () -> sessionB.Daemon.GetScanGeneration() > 0L) 300000 @>

        body
            { A = a
              B = b
              VirtualRoot = virtualRoot
              Registry = registry
              SessionA = sessionA
              SessionB = sessionB
              Logged = logged })

let private withWorldUnder = withWorldOf plain

let private withWorld = withWorldUnder true

let private libOf (worktree: ResolvedWorktree) =
    AbsFilePath.create (Path.Combine(worktree.Root.Value, "src", "Lib", "Lib.fs"))

let private check (session: WorktreeSession) (file: AbsFilePath) =
    (session.Daemon.Pipeline.CheckFile file |> Async.RunSynchronously).Value

let private fullCheck (result: FileCheckResult) =
    match result.CheckResults with
    | FullCheck(_, results) -> results
    | Replayed _ -> failwith "a replayed check is not expected here (ADR-059 §17)"
    | ParseOnly _ -> failwith $"%s{AbsFilePath.value result.File} was only parsed"

let private messages (result: FileCheckResult) =
    (fullCheck result).Diagnostics |> Array.map _.Message |> List.ofArray

[<Fact(Timeout = 600000)>]
let ``identical worktrees are checked once, and the result serves both`` () =
    withWorld (fun world ->
        let a = check world.SessionA (libOf world.A)
        let b = check world.SessionB (libOf world.B)

        test <@ a.Frame.IsSome && b.Frame.IsSome @>
        // Each session's own result, for its own file…
        test <@ a.File = libOf world.A && b.File = libOf world.B @>
        // …served from one check: the checker handed both the object it computed once.
        test <@ obj.ReferenceEquals(fullCheck a, fullCheck b) @>
        // The shared result is the right one for each: the planted error, in both.
        test <@ messages a |> List.exists (fun m -> m.Contains "string") @>
        test <@ messages a = messages b @>
        // Nothing was ever written at the virtual root.
        test <@ not (Path.Exists world.VirtualRoot) @>)

[<Fact(Timeout = 600000)>]
let ``a worktree whose project differs is checked at its own paths, and its sibling keeps the virtual root`` () =
    withWorld (fun world ->
        let before = check world.SessionA (libOf world.A)
        File.WriteAllText(AbsFilePath.value (libOf world.B), "module Lib\nlet answer: int = 42\n")

        let b = check world.SessionB (libOf world.B)
        test <@ b.Frame.IsNone @>
        test <@ not (obj.ReferenceEquals(fullCheck b, fullCheck before)) @>
        test <@ List.isEmpty (messages b) @>

        let a = check world.SessionA (libOf world.A)
        test <@ a.Frame.IsSome @>
        test <@ messages a = messages before @>
        test <@ not (Path.Exists world.VirtualRoot) @>)

[<Fact(Timeout = 600000)>]
let ``without the virtual root, the same worktrees are checked twice`` () =
    // The control: one checker alone does not share a project's results. The virtual
    // root does.
    withWorldUnder false (fun world ->
        let a = check world.SessionA (libOf world.A)
        let b = check world.SessionB (libOf world.B)
        test <@ a.Frame.IsNone && b.Frame.IsNone @>
        test <@ not (obj.ReferenceEquals(fullCheck a, fullCheck b)) @>
        test <@ messages a = messages b @>)

/// Breaks FSharpLint's `interfaceNames` (no `I` prefix) and `wildcardRule`.
let private ruleBreaking (name: string) =
    $"module %s{name}\n\ntype Reader =\n    abstract Read: unit -> int\n\nlet orZero (value: int option) =\n    match value with\n    | Some n -> n\n    | _ -> 0\n"

let private rulesOff =
    "root = true\n[*.fs]\nfixture_wildcards = allowed\n", """{ "interfaceNames": { "enabled": false } }"""

let private rulesOn =
    "root = true\n[*.fs]\nfixture_wildcards = banned\n",
    """{ "interfaceNames": { "enabled": true, "config": { "naming": "PascalCase", "underscores": "None", "prefix": "I" } } }"""

let private writeConfigs (editorConfig: string, fsharpLint: string) (root: string) =
    File.WriteAllText(Path.Combine(root, ".editorconfig"), editorConfig)
    File.WriteAllText(Path.Combine(root, "fsharplint.json"), fsharpLint)

/// A rule that finds its setting as MichaelGlass.FSharp.Analyzers does: in the nearest
/// `.editorconfig` above the file it is told it analyzes.
let private wildcardRule (context: FSharp.Analyzers.SDK.CliContext) : FSharp.Analyzers.SDK.Message list =
    let rec allowed (dir: DirectoryInfo) =
        if isNull dir then
            false
        else
            let candidate = Path.Combine(dir.FullName, ".editorconfig")

            if File.Exists candidate then
                File.ReadAllLines candidate |> Array.contains "fixture_wildcards = allowed"
            else
                allowed dir.Parent

    if allowed (FileInfo(context.FileName).Directory) then
        []
    else
        [ { Type = "Wildcard"
            Message = "wildcard"
            Code = "WILD"
            Severity = FSharp.Analyzers.SDK.Severity.Warning
            Range =
              FSharp.Compiler.Text.Range.mkRange
                  context.FileName
                  (FSharp.Compiler.Text.Position.mkPos 9 6)
                  (FSharp.Compiler.Text.Position.mkPos 9 7)
            Fixes = [] } ]

/// The real FSharpLint shim, which reads `fsharplint.json`, and `wildcardRule`. `live` is
/// told each file analyzed rather than replayed from a store.
let private registerAnalyzers (live: string -> unit) (root: string) (daemon: Daemon.Daemon) =
    let shim =
        Path.Combine(AnalyzerFixtures.repoRoot, "tools", "fsharplint-shim", "bin", "Debug", "net10.0")

    let runner: AnalyzersPlugin.AnalyzerRunner =
        fun clients context ->
            async {
                live context.FileName
                let! linted = AnalyzersPlugin.runSafely clients context

                return
                    { FSharp.Analyzers.SDK.AnalysisResult.AnalyzerName = "Wildcard"
                      Output = Result.Ok(wildcardRule context |> List.map (reportedBy "Wildcard")) }
                    :: linted
            }

    daemon.RegisterHandler(
        AnalyzersPlugin.createWithSeams (Some root) [ shim ] None ErrorLedger.DiagnosticSeverity.Error None runner
    )

/// The codes of the findings the session's analyzers reported on its `Lib.fs`.
let private rulesReported (session: WorktreeSession) (worktree: ResolvedWorktree) =
    waitForQuiescent session.Daemon.Host 60000

    session.Daemon.Host.GetErrorsByPlugin "analyzers"
    |> Map.tryFind (AbsFilePath.value (libOf worktree))
    |> Option.defaultValue []
    |> List.choose _.Code
    |> List.sort

let private withAnalyzed (write: string -> unit) =
    withWorldOf
        { Projects = [ lib (ruleBreaking "Lib") ]
          Write = write
          Register = registerAnalyzers ignore }
        true

let private bothFramed (world: World) =
    (check world.SessionA (libOf world.A)).Frame.IsSome
    && (check world.SessionB (libOf world.B)).Frame.IsSome

[<Fact(Timeout = 600000)>]
let ``a rule the worktrees' configs switch off reports nothing for a project checked under the virtual root`` () =
    withAnalyzed (writeConfigs rulesOff) (fun world ->
        let framed = bothFramed world
        let inA = rulesReported world.SessionA world.A
        let inB = rulesReported world.SessionB world.B
        test <@ framed @>
        test <@ (inA, inB) = ([], []) @>)

[<Fact(Timeout = 600000)>]
let ``worktrees sharing a check are each analyzed under their own config`` () =
    let configs (root: string) =
        writeConfigs (if Path.GetFileName root = "b" then rulesOn else rulesOff) root

    withAnalyzed configs (fun world ->
        let framed = bothFramed world
        let inA = rulesReported world.SessionA world.A
        let inB = rulesReported world.SessionB world.B
        test <@ framed @>
        // The control: the same code breaks both rules where they are on.
        test <@ (inA, inB) = ([], [ "FL0036"; "WILD" ]) @>)

/// Every analyzer finding `host` holds for the checkout at `root`, whole, by relative path.
let private findingsUnder (root: string) (host: PluginHost.PluginHost) =
    waitForQuiescent host 60000

    host.GetErrorsByPlugin "analyzers"
    |> Map.toList
    |> List.collect (fun (file, entries) -> entries |> List.map (fun entry -> Path.GetRelativePath(root, file), entry))
    |> List.sortBy (fun (file, entry) -> file, entry.Code, entry.Line, entry.Column)

[<Fact(Timeout = 600000)>]
let ``the host reports the findings a daemon of its own reports, over several projects and nested configs`` () =
    // Off at the root, on again for all of App, and `.editorconfig` alone on again for a
    // directory inside Tool.
    let configs (root: string) =
        writeConfigs rulesOff root
        writeConfigs rulesOn (Path.Combine(root, "src", "App"))
        File.WriteAllText(Path.Combine(root, "src", "Tool", "Deep", ".editorconfig"), fst rulesOn)

    let live = ConcurrentQueue<string>()

    let setup =
        { Projects =
            [ lib (ruleBreaking "Lib")
              { Name = "App"
                File = "App.fs"
                Source = ruleBreaking "App"
                References = [ "Lib" ] }
              { Name = "Tool"
                File = Path.Combine("Deep", "Tool.fs")
                Source = ruleBreaking "Tool"
                References = [] } ]
          Write = configs
          Register = registerAnalyzers live.Enqueue }

    let sources (root: string) =
        setup.Projects
        |> List.map (fun project -> Path.Combine(root, "src", project.Name, project.File))
        |> Set.ofList

    // Answered by its own analyses, not from a store the other mode filled.
    let analyzedLive (root: string) =
        Set.isSubset (sources root) (Set.ofSeq live)

    withTempDir "solo" (fun dir ->
        let solo =
            match canonicalize dir with
            | Ok c -> c.Value
            | Error e -> failwith (IdentityError.describe e)

        Directory.CreateDirectory(Path.Combine(solo, ".jj", "repo")) |> ignore
        writeWorktree setup solo

        use daemon =
            Daemon.Daemon.createUsing Daemon.Daemon.createCheckerWithCacheSizes solo watchingDaemonOptions

        setup.Register solo daemon
        daemon.ScanAll() |> Async.RunSynchronously
        let expected = findingsUnder solo daemon.Host
        let soloLive = analyzedLive solo

        test <@ soloLive @>

        test
            <@
                expected |> List.map (fun (file, entry) -> file.Replace('\\', '/'), entry.Code) = [ "src/App/App.fs",
                                                                                                    Some "FL0036"
                                                                                                    "src/App/App.fs",
                                                                                                    Some "WILD"
                                                                                                    "src/Tool/Deep/Tool.fs",
                                                                                                    Some "WILD" ]
            @>

        withWorldOf setup true (fun world ->
            let framed (session: WorktreeSession) (worktree: ResolvedWorktree) =
                sources worktree.Root.Value
                |> Set.forall (fun file -> (check session (AbsFilePath.create file)).Frame.IsSome)

            let bothFramed = framed world.SessionA world.A && framed world.SessionB world.B
            let inA = findingsUnder world.A.Root.Value world.SessionA.Daemon.Host
            let inB = findingsUnder world.B.Root.Value world.SessionB.Daemon.Host
            let hostLive = analyzedLive world.A.Root.Value
            test <@ bothFramed @>
            test <@ hostLive @>
            test <@ inA = expected @>
            test <@ inB = expected @>))

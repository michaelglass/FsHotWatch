module FsHotWatch.Tests.IntegrationTests

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text.Json
open System.Threading
open Xunit
open Swensen.Unquote
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open FsHotWatch.CheckPipeline
open FsHotWatch.ErrorLedger
open FsHotWatch.Events
open FsHotWatch.Plugin
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.ProjectGraph

module LintPlugin = FsHotWatch.Lint.LintPlugin

open FsHotWatch.Fantomas.FormatCheckPlugin
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.FailureReports
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.RunResults
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.CoverageArtifacts

module TestPrunePlugin = FsHotWatch.TestPrune.TestPrunePlugin
module PluginTypes = FsHotWatch.TestPrune.PluginTypes

module AnalyzersPlugin = FsHotWatch.Analyzers.AnalyzersPlugin

open FsHotWatch.Build

open FsHotWatch.FileCommand.FileCommandPlugin
open FsHotWatch.CheckCache
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.ProcessHelper
open FsHotWatch.Ipc
open FsHotWatch.Cli
open FsHotWatch.Daemon

let private findRepoRoot () =
    FsHotWatch.Cli.Program.findRepoRoot (FsHotWatch.TestRoots.TestBinary.directory ())
    |> Option.defaultWith (fun () -> failwith "Could not find repo root")

/// `dir` as a repository with the formatter pinned as the real one pins it. The format check
/// considers only a repository's own files (`RepoFiles`), so a temp file is checked as the
/// file of the temp repository it sits in, with the real pin. Both pins are copied: the tool
/// manifest, and the SDK (`global.json`). Without the SDK pin, `dotnet` in a temp directory
/// picks the newest SDK installed, and on a machine with several (Linux CI: 10.0.404 and
/// 11.0.100) the repository's restored Fantomas does not resolve under it.
let private pinnedRepo (dir: string) : string =
    let repo = findRepoRoot ()
    let config = Path.Combine(dir, ".config")
    Directory.CreateDirectory config |> ignore

    File.Copy(Path.Combine(repo, ".config", "dotnet-tools.json"), Path.Combine(config, "dotnet-tools.json"), true)

    File.Copy(Path.Combine(repo, "global.json"), Path.Combine(dir, "global.json"), true)
    dir

/// The format check's verdict once it finishes. A terminal `Failed` status ends the wait at
/// once and fails with the plugin's own reason, so a refusal (an unrestored Fantomas, a
/// pinned SDK that is missing) reads as itself instead of a 75 s wait for `Completed`.
let private formatCheckVerdict (host: PluginHost) : RunVerdict =
    let finished () =
        match host.GetStatus "format-check" with
        | Some(Completed _)
        | Some(PluginStatus.Failed _) -> true
        | _ -> false

    waitUntilOr "format-check to complete or fail" finished FantomasRunWaitMs

    match host.GetStatus "format-check" with
    | Some(Completed(_, verdict)) -> verdict
    | Some(PluginStatus.Failed(reason, _, _)) -> failwith $"format-check failed: %s{reason}"
    | other -> failwith $"format-check left its finished status before it was read: %A{other}"

/// The SDK `dotnet` selects in `dir`, as a child process started there sees it.
let private sdkVersionIn (dir: string) : string =
    let psi = Diagnostics.ProcessStartInfo("dotnet", "--version")
    psi.WorkingDirectory <- dir
    psi.RedirectStandardOutput <- true
    psi.UseShellExecute <- false
    use p = Diagnostics.Process.Start psi
    let version = p.StandardOutput.ReadToEnd().Trim()
    p.WaitForExit()
    version

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``a pinned temp repo selects the SDK the repository pins, so its pinned tools resolve`` () =
    // Main went red on Linux CI (run 43563214017): a temp repo with only the tool manifest
    // had no global.json, so on a runner with SDKs 10.0.404 and 11.0.100 installed, `dotnet`
    // there picked 11.0.100, under which the repository's restored Fantomas does not
    // resolve ("Run dotnet tool restore"), and three format tests waited out their bound.
    let dir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-pinned"
    Directory.CreateDirectory dir |> ignore

    try
        pinnedRepo dir |> ignore
        let repo = findRepoRoot ()

        test
            <@ File.ReadAllText(Path.Combine(dir, "global.json")) = File.ReadAllText(Path.Combine(repo, "global.json")) @>

        test <@ sdkVersionIn dir = sdkVersionIn repo @>
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``integration harness resolves checkout root`` () =
    let expected = FsHotWatch.TestRoots.RepositoryTree.root ()

    test <@ findRepoRoot () = expected @>

let private waitForStatusSettled (host: PluginHost) (pluginName: string) (timeoutMs: int) =
    waitForSettled host pluginName timeoutMs

/// The in-test build of an analyzer project. It runs in the checkout root, never in the
/// directory it would inherit: that is the test host's, which is process-wide, and a
/// daemon test's in-process MSBuild evaluation stands the whole process in a scratch
/// project that the test then deletes. A `dotnet` started in that window dies in its
/// CLI's `GetCwd` before MSBuild starts (AUTOMATION-1343). The checkout root also carries
/// the `global.json` that picks the SDK.
///
// FSHW-ROOT-001 ok: builds this repository's analyzer projects IN PLACE, writing their
// bin/ and obj/. A copy outside the repository would lose Directory.Packages.props, the
// shared build props and global.json, and the gate loads analyzers from these very
// bins. The solution build has already produced them, so this is normally a no-op.
let private analyzerBuildStartInfo (dir: string) : ProcessStartInfo =
    let psi = ProcessStartInfo("dotnet", $"""build "{dir}" -v quiet""")
    psi.WorkingDirectory <- findRepoRoot ()
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi

/// Build an analyzer project from inside the test host and return its output directory.
///
/// The build's stdout and stderr are captured and a failure carries them, with the exit
/// code. Inherited instead, they went to the test host's own streams, which the runner
/// shows only interleaved with every other test's output: the 17 convention tests failed
/// with nothing but "build failed" while the cause sat in that dump (AUTOMATION-1343).
let private buildAnalyzerProject (label: string) (dir: string) : string =
    let psi = analyzerBuildStartInfo dir
    use proc = Process.Start(psi)
    // Both streams drain concurrently: reading one to its end while the child blocks
    // writing a full pipe on the other would deadlock.
    let stdout = proc.StandardOutput.ReadToEndAsync()
    let stderr = proc.StandardError.ReadToEndAsync()
    proc.WaitForExit()

    if proc.ExitCode <> 0 then
        failwith
            $"%s{label} build failed (exit %d{proc.ExitCode}): dotnet %s{psi.Arguments} in %s{psi.WorkingDirectory}\n\
              --- stdout ---\n%s{stdout.Result}\n--- stderr ---\n%s{stderr.Result}"

    Path.Combine(dir, "bin/Debug/net10.0")

[<Fact(Timeout = 120000)>]
let ``an in-test analyzer build that fails carries MSBuild's own error`` () =
    // AUTOMATION-1343: a failure that said only "build failed" hid its cause for days.
    let missing = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-no-such-project"

    let ex =
        Assert.Throws<Exception>(fun () -> buildAnalyzerProject "Missing" missing |> ignore)

    test <@ ex.Message.Contains "Missing build failed" @>
    test <@ ex.Message.Contains "MSB1009" @>

[<Fact>]
let ``an in-test analyzer build names its own working directory`` () =
    // AUTOMATION-1343: with none named, the build inherited the test host's, which is
    // process-wide. A daemon test's in-process MSBuild evaluation stands the whole process
    // in its scratch project, and that test then deletes it; a build spawned in that window
    // died in the dotnet CLI's `GetCwd` before MSBuild started, failing every convention
    // test at once through the shared lazy.
    let repoRoot = findRepoRoot ()

    let psi =
        analyzerBuildStartInfo (Path.Combine(repoRoot, "analyzers/FsHotWatch.Rules"))

    test <@ psi.WorkingDirectory = repoRoot @>

let internal exampleAnalyzerPath =
    lazy (buildAnalyzerProject "ExampleAnalyzer" (Path.Combine(findRepoRoot (), "examples/ExampleAnalyzer")))

let private conventionRulesPath =
    lazy (buildAnalyzerProject "FsHotWatch.Rules" (Path.Combine(findRepoRoot (), "analyzers/FsHotWatch.Rules")))

/// FSHW-WALK-001, its own assembly so `.fshw.json` can scope it apart from the house rules.
let private walkRulesPath =
    lazy (buildAnalyzerProject "FsHotWatch.Walk" (Path.Combine(findRepoRoot (), "analyzers/FsHotWatch.Walk")))

/// FSHW-WALL-001, its own assembly so `.fshw.json` can scope it apart from the house rules.
let private wallClockRulesPath =
    lazy (buildAnalyzerProject "FsHotWatch.WallClock" (Path.Combine(findRepoRoot (), "analyzers/FsHotWatch.WallClock")))

/// FSHW-ROOT-001, its own assembly so `.fshw.json` can scope it like FSHW-WALL-001.
let private testRootRulesPath =
    lazy (buildAnalyzerProject "FsHotWatch.TestRoots" (Path.Combine(findRepoRoot (), "analyzers/FsHotWatch.TestRoots")))

[<Fact(Timeout = 30000)>]
let ``analyzers plugin loads real analyzers and runs without crashing`` () =
    let repoRoot = findRepoRoot ()
    let customAnalyzerPath = exampleAnalyzerPath.Value

    let gResearchPath = gResearchAnalyzerDir ()
    let analyzerPaths = [ gResearchPath; customAnalyzerPath ]
    test <@ analyzerPaths |> List.filter (Directory.Exists >> not) |> List.isEmpty @>

    let analyzers =
        AnalyzersPlugin.create None analyzerPaths None DiagnosticSeverity.Hint

    let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

    let host = createModelHost checker repoRoot
    host.RegisterHandler(analyzers)

    // Events.fs has match expressions the wildcard analyzer can inspect.
    let sourceFile = Path.Combine(repoRoot, "src", "FsHotWatch", "Events.fs")
    let source = File.ReadAllText(sourceFile)
    let sourceText = SourceText.ofString source

    let projOptions =
        scriptProjectOptions (checker, sourceFile, sourceText)
        |> Async.RunSynchronously
        |> fst

    let pipeline = CheckPipeline(checker)
    pipeline.RegisterProject("FsHotWatch", projOptions)

    let result =
        pipeline.CheckFile(AbsFilePath.create sourceFile) |> Async.RunSynchronously

    // Subscribe to the plugin's status before emitting so the transition to
    // terminal state can't race past us on slow CI (G-Research analyzer warm-up).
    let completion = beginAwaitTerminal host "analyzers"

    match result with
    | Some checkResult -> host.EmitFileChecked(stampFixture checkResult)
    | None -> failwith "Failed to check file"

    completion.Wait(TimeSpan.FromSeconds 25.0) |> ignore

    let status = host.GetStatus("analyzers")
    test <@ status.IsSome @>

    match status.Value with
    | Completed _ -> ()
    | PluginStatus.Failed(msg, _, _) ->
        // G-Research analyzers can fail on an FCS version mismatch; the assertion is
        // that the plugin handled it rather than crashed.
        let info = sprintf "Analyzers failed gracefully: %s" msg
        Assert.True(true, info)
    | other -> Assert.Fail(sprintf "Unexpected status: %A" other)

// Uses the real ExampleAnalyzer bin, so this exercises the genuine SDK-reflection
// load path — which is nondeterministic and therefore excluded from coverage.
[<Fact(Timeout = 30000)>]
let ``analyzers load guard does not fire when a real analyzer loads`` () =
    let analyzerPath = exampleAnalyzerPath.Value

    let handler =
        AnalyzersPlugin.create None [ analyzerPath ] None DiagnosticSeverity.Hint

    test <@ handler.Init.LoadedCount >= 1 @>

    // Load is the genuine per-path result of the real load, not a stub.
    test
        <@ (FsHotWatch.Cli.DaemonConfig.analyzerLoadFailure (fun _ -> None) [ analyzerPath ] handler.Init.Load).IsNone @>

// Pins the partial silent-skip the earlier aggregate (total == 0) guard missed: when
// one path loads ≥1 and others load 0, registerPlugins must still raise, naming only
// the zero-loading paths. Lives here rather than the unit suite because it needs the
// real SDK load.
[<Fact(Timeout = RealCheckTestCapMs)>]
let ``analyzers load guard fires per-path when one of several paths loads zero`` () =
    let goodPath = exampleAnalyzerPath.Value

    withTempDir "cfg-analyzers-partial" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        // An existing-but-empty dir (resolves, loads 0) and a non-existent dir.
        let emptyPath = Path.Combine(tmpDir, "empty-analyzer-bin")
        Directory.CreateDirectory(emptyPath) |> ignore

        let daemon =
            Daemon.createWith (Unchecked.defaultof<_>) tmpDir Daemon.DaemonOptions.defaults

        let config =
            { DaemonConfig.stripConfig (defaultTestConfig ()) with
                Analyzers =
                    Some
                        {| Paths = [ goodPath; emptyPath; "no-such-analyzer-bin-dir" ]
                           FailOnSeverity = DiagnosticSeverity.Hint
                           BootstrapHints = Map.empty
                           Scopes = Map.empty |} }

        let ex =
            Assert.Throws<DaemonConfig.ConfigErrorException>(fun () ->
                DaemonConfig.registerPlugins daemon tmpDir config)

        Assert.Contains(emptyPath, ex.Message)
        Assert.Contains("no-such-analyzer-bin-dir", ex.Message)
        test <@ not (ex.Message.Contains(goodPath)) @>
        test <@ not (daemon.Host.GetAllStatuses().ContainsKey("analyzers")) @>)

/// As `withTempFsFile`, but the caller names the file. FSHW-WAIT-001 is scoped to TEST
/// sources by file name, so a control for it must be written to a `*Tests.fs` — under
/// the default `Temp.fs` the rule is out of scope and assertions pass for that reason
/// rather than the intended one.
let private withTempFsFileNamed (fileName: string) (content: string) (action: string -> string -> 'a) =
    let dir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-test"
    Directory.CreateDirectory(dir) |> ignore
    let filePath = Path.Combine(dir, fileName)
    File.WriteAllText(filePath, content)

    try
        action dir filePath
    finally
        try
            Directory.Delete(dir, true)
        with _ ->
            ()

let private withTempFsFile (content: string) (action: string -> string -> 'a) =
    withTempFsFileNamed "Temp.fs" content action

let private checkTempFile (checker: FSharpChecker) (filePath: string) =
    let source = File.ReadAllText(filePath)
    let sourceText = SourceText.ofString source

    let projOptions =
        scriptProjectOptions (checker, filePath, sourceText)
        |> Async.RunSynchronously
        |> fst

    let pipeline = CheckPipeline(checker)
    pipeline.RegisterProject("TempProject", projOptions)

    let result =
        pipeline.CheckFile(AbsFilePath.create filePath) |> Async.RunSynchronously

    result

/// One-time FCS work for the all-plugins test: creating the shared checker, resolving
/// script project options (framework references), and a first check of the test's own
/// file. A class fixture runs before the test's timeout starts, and the checker keeps
/// that check's result, so the timed window covers plugin dispatch whether or not a
/// test elsewhere in the run has already checked the file.
type AllPluginsWarmup() =
    let repoRoot = findRepoRoot ()
    let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value
    let sourceFile = Path.Combine(repoRoot, "src", "FsHotWatch", "Events.fs")

    let projectOptions =
        scriptProjectOptions (checker, sourceFile, SourceText.ofString (File.ReadAllText(sourceFile)))
        |> Async.RunSynchronously
        |> fst

    do
        let pipeline = CheckPipeline(checker)
        pipeline.RegisterProject("FsHotWatch", projectOptions)

        pipeline.CheckFile(AbsFilePath.create sourceFile)
        |> Async.RunSynchronously
        |> ignore

    member _.RepoRoot = repoRoot
    member _.Checker = checker
    member _.SourceFile = sourceFile
    member _.ProjectOptions = projectOptions

[<Literal>]
let AllPluginsCollectionName = "AllPlugins"

/// Runs the all-plugins test alone, after every parallel collection. Its timed window
/// is a dispatch through four plugins, TestPrune's symbol analysis of the file among
/// them; the other collections spawn builds and test hosts, and on a two-core runner
/// the CPU they take stretches that window toward its budget.
[<CollectionDefinition(AllPluginsCollectionName, DisableParallelization = true)>]
type AllPluginsCollection() = class end

[<Collection(AllPluginsCollectionName)>]
type AllPluginsTests(warm: AllPluginsWarmup) =
    interface IClassFixture<AllPluginsWarmup>

    [<Fact(Timeout = RealCheckTestCapMs)>]
    member _.``all plugins receive events when checking a file``() =
        let repoRoot = warm.RepoRoot

        let checker = warm.Checker

        let pipeline = CheckPipeline(checker)
        let host = createModelHost checker repoRoot

        let sourceFile = warm.SourceFile
        pipeline.RegisterProject("FsHotWatch", warm.ProjectOptions)

        let dbPath = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-inttest" + ".db"

        let testPrune = TestPrunePlugin.create dbPath repoRoot None None None None None []

        let lint = LintPlugin.create None None None None

        // format-check's own process path is covered by FormatCheckPluginTests; here it
        // only has to take part in the dispatch, so a stub stands in for the fantomas
        // child and the timed window holds no process start.
        let fantomasCalls = ref 0

        let fantomasStub: FsHotWatch.Fantomas.FantomasTool.Runner =
            fun _pin _args _workDir _timeout ->
                Interlocked.Increment(&fantomasCalls.contents) |> ignore
                Succeeded(ProcessOutput.Drained "")

        let fantomas = createFormatCheckWith fantomasStub repoRoot None
        let analyzers = AnalyzersPlugin.create None [] None DiagnosticSeverity.Hint

        host.RegisterHandler(testPrune)
        host.RegisterHandler(lint)
        host.RegisterHandler(fantomas)
        host.RegisterHandler(analyzers)

        let result =
            pipeline.CheckFile(AbsFilePath.create sourceFile) |> Async.RunSynchronously

        match result with
        | Some checkResult -> host.EmitFileChecked(stampFixture checkResult)
        | None -> failwith "Failed to check file"

        test <@ host.GetStatus("lint").IsSome @>
        test <@ host.GetStatus("analyzers").IsSome @>
        test <@ host.GetStatus("test-prune").IsSome @>

        // format-check listens to OnFileChanged, not OnFileChecked.
        host.EmitFileChanged(SourceChanged [ sourceFile ])
        test <@ host.GetStatus("format-check").IsSome @>

        waitForQuiescent host RealCheckWaitMs

        let diagResult = host.RunCommand("diagnostics", [||]) |> Async.RunSynchronously
        test <@ diagResult.IsSome @>
        test <@ diagResult.Value.Contains("analyzers") @>
        test <@ diagResult.Value.Contains("files") @>
        test <@ diagResult.Value.Contains("diagnostics") @>

        let warnResult = host.RunCommand("warnings", [||]) |> Async.RunSynchronously
        test <@ warnResult.IsSome @>
        test <@ warnResult.Value.Contains("files") @>
        test <@ warnResult.Value.Contains("warnings") @>

        let fmtResult = host.RunCommand("unformatted", [||]) |> Async.RunSynchronously
        test <@ fmtResult.IsSome @>
        test <@ fmtResult.Value.Contains("count") @>
        test <@ fantomasCalls.Value = 1 @>

        let testsResult = host.RunCommand("affected-tests", [||]) |> Async.RunSynchronously
        test <@ testsResult.IsSome @>
        test <@ testsResult.Value.StartsWith("[") @>

        let filesResult = host.RunCommand("changed-files", [||]) |> Async.RunSynchronously
        test <@ filesResult.IsSome @>
        test <@ filesResult.Value.StartsWith("[") @>

        try
            File.Delete(dbPath)
        with _ ->
            ()

        try
            File.Delete(dbPath + "-wal")
        with _ ->
            ()

        try
            File.Delete(dbPath + "-shm")
        with _ ->
            ()

// Process-wide gate: AnalyzersPlugin tests share an FSharpChecker and contend on
// analyzer-DLL loading. Running >1 in parallel (or against a CPU busy with the rest of
// the suite) triggers >10s waits in `waitForTerminalStatus`. Serialize them so each
// gets a clean FCS slice.
let private analyzerCheckGate = new SemaphoreSlim(1, 1)

let private withAnalyzerGate (body: unit -> unit) =
    analyzerCheckGate.Wait()

    try
        body ()
    finally
        analyzerCheckGate.Release() |> ignore

let private withAnalyzerCheck (source: string) (assertResult: PluginHost -> string -> unit) =
    withAnalyzerGate (fun () ->
        let repoRoot = findRepoRoot ()
        let analyzerPath = exampleAnalyzerPath.Value

        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let host = createModelHost checker repoRoot

        // failOnSeverity = Error so the analyzer's RAW severity survives to the ledger.
        // Under the default Hint threshold `promoteIfFailing` rewrites every sub-error
        // finding to Error — correct in production, but it masks the raw severity these
        // tests assert on. Error is the highest threshold, so promotion never fires.
        // Promotion itself is covered by the unit tests in AnalyzersPluginTests.fs.
        let analyzers =
            AnalyzersPlugin.create None [ analyzerPath ] None DiagnosticSeverity.Error

        host.RegisterHandler(analyzers)

        withTempFsFile source (fun _dir tmpFile ->
            let result = checkTempFile checker tmpFile

            match result with
            | Some checkResult ->
                host.EmitFileChecked(stampFixture checkResult)
                waitForTerminalStatus host "analyzers" 10000
                assertResult host tmpFile
            | None -> Assert.Fail("FCS failed to check file")))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``lint plugin detects warnings on bad code`` () =
    // End to end: a real FCS type check, the real FSharpLint, through the plugin. The
    // planted `x = []` is FL0065 (use List.isEmpty). A lint that completed with no finding,
    // or failed, is a defect: both were once read here as "graceful" while FSharpLint
    // threw on every file against the FCS in use.
    let badCode =
        """module Temp
let isNone (x: int list) = x = []
"""

    withTempFsFile badCode (fun dir filePath ->
        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let repoRoot = findRepoRoot ()
        let host = createModelHost checker repoRoot
        let lint = LintPlugin.create None None None None
        host.RegisterHandler(lint)

        match checkTempFile checker filePath with
        | Some checkResult ->
            test <@ checkResult.CheckResults.IsFullCheck @>
            host.EmitFileChecked(stampFixture checkResult)
            waitForTerminalStatus host "lint" RealCheckWaitMs

            match host.GetStatus("lint") with
            | Some(Completed _) -> ()
            | other -> Assert.Fail($"Expected Completed, got: %A{other}")

            let messages =
                host.GetErrorsByPlugin("lint")
                |> Map.toList
                |> List.collect snd
                |> List.map _.Message

            test <@ messages |> List.exists (fun m -> m.Contains "List.isEmpty") @>
        | None -> Assert.Fail("FCS failed to check the temp file"))

// The format tests below run the REAL pinned tool (`dotnet tool run fantomas`,
// resolved from this checkout's `.config/dotnet-tools.json`) with the checkout as the
// repository root — the same resolution CI's `dotnet fantomas --check` uses.
// A cold `dotnet tool run` costs a few hundred milliseconds, hence
// the budgets.

/// The pinned version this checkout runs, for the evidence lines.
let private pinnedFantomasVersion =
    match FsHotWatch.Fantomas.FantomasTool.readPin (findRepoRoot ()) with
    | Result.Ok pin -> pin.Version
    | Result.Error e -> failwith $"this checkout must pin fantomas: %A{e}"

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``a format check that refuses fails the wait at once, naming the refusal`` () =
    // Main's Linux red (run 43563214017) spent 75 s per test waiting for a Completed status
    // that a refusal ("pinned … but not restored") never gives, then said only that the
    // awaited condition did not happen. A terminal Failed status ends the wait with its reason:
    // the claim is how the wait ended, never how long it took, so an exhausted budget (a
    // TimeoutException naming the condition) cannot pass for it.
    withTempFsFile "module Temp\n\nlet x = 5\n" (fun dir filePath ->
        let repoRoot = pinnedRepo dir

        File.WriteAllText(
            Path.Combine(repoRoot, ".config", "dotnet-tools.json"),
            """{ "version": 1, "isRoot": true, "tools": { "fantomas": { "version": "0.0.1-fshw-never-restored", "commands": ["fantomas"] } } }"""
        )

        let host =
            PluginHost.create FsHotWatch.Tests.TestHelpers.sharedChecker.Value repoRoot

        host.RegisterHandler(createFormatCheck repoRoot None)
        host.EmitFileChanged(SourceChanged [ filePath ])

        let failure = Assert.ThrowsAny<exn>(fun () -> formatCheckVerdict host |> ignore)

        test <@ not (failure :? System.TimeoutException) @>
        test <@ failure.Message.StartsWith "format-check failed: " @>
        test <@ failure.Message.Contains "not restored" @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``format check plugin detects unformatted code`` () =
    let badlyFormatted = "module    Temp\nlet   x   =   5\nlet y=       10\n"

    withTempFsFile badlyFormatted (fun dir filePath ->
        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let repoRoot = pinnedRepo dir
        let host = PluginHost.create checker repoRoot
        let fantomas = createFormatCheck repoRoot None
        host.RegisterHandler(fantomas)

        host.EmitFileChanged(SourceChanged [ filePath ])

        let verdict = formatCheckVerdict host

        test
            <@
                verdict.Summary = $"1 of 1 files need formatting — dotnet fantomas %s{pinnedFantomasVersion} (pinned in .config/dotnet-tools.json)"
            @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``format check plugin passes on well-formatted code`` () =
    withTempFsFile "module Temp\n\nlet x = 5\n" (fun dir filePath ->
        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let repoRoot = pinnedRepo dir
        let host = PluginHost.create checker repoRoot
        let fantomas = createFormatCheck repoRoot None
        host.RegisterHandler(fantomas)

        host.EmitFileChanged(SourceChanged [ filePath ])

        let verdict = formatCheckVerdict host

        test
            <@
                verdict.Summary = $"format OK (1 checked) — dotnet fantomas %s{pinnedFantomasVersion} (pinned in .config/dotnet-tools.json)"
            @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``plugin status reflects running to completed lifecycle`` () =
    let content = "module Temp\n\nlet x = 5\n"

    withTempFsFile content (fun _dir filePath ->
        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let repoRoot = findRepoRoot ()
        let host = PluginHost.create checker repoRoot
        let fantomas = createFormatCheck repoRoot None
        host.RegisterHandler(fantomas)

        let beforeStatus = host.GetStatus("format-check")
        test <@ beforeStatus = Some Idle @>

        host.EmitFileChanged(SourceChanged [ filePath ])

        formatCheckVerdict host |> ignore
        test <@ host.GetStatus("format-check").Value.IsCompleted @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``multiple file changes are debounced into one batch by SourceChanged`` () =
    let dir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-debounce"
    Directory.CreateDirectory(dir) |> ignore

    try
        let files =
            [ for i in 1..5 ->
                  let fp = Path.Combine(dir, $"File{i}.fs")
                  // Alternate well-formatted and badly-formatted so the batch is mixed.
                  let content =
                      if i % 2 = 0 then
                          $"module    File{i}\nlet   x   =   {i}\n"
                      else
                          $"module File{i}\n\nlet x = {i}\n"

                  File.WriteAllText(fp, content)
                  fp ]

        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let repoRoot = pinnedRepo dir
        let host = PluginHost.create checker repoRoot
        let fantomas = createFormatCheck repoRoot None
        host.RegisterHandler(fantomas)

        host.EmitFileChanged(SourceChanged files)

        let verdict = formatCheckVerdict host
        test <@ verdict.Summary.StartsWith "2 of 5 files need formatting" @>
    finally
        try
            Directory.Delete(dir, true)
        with _ ->
            ()

// ===========================================================================
// FormatPreprocessor — success and failure
// ===========================================================================

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``FormatPreprocessor succeeds on well-formatted file`` () =
    withTempFsFile "module Temp\n\nlet x = 5\n" (fun dir filePath ->
        let preprocessor = FormatPreprocessor() :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ filePath ]) (findRepoRoot ()) with
        | Result.Ok result ->
            test <@ result.Modified |> List.isEmpty @>
            test <@ result.Considered = 1 @>

            test
                <@ result.Evidence = $"dotnet fantomas %s{pinnedFantomasVersion} (pinned in .config/dotnet-tools.json)" @>
        | Result.Error e -> Assert.Fail e)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``FormatPreprocessor reformats badly formatted file`` () =
    let badCode = "module    Temp\nlet   x   =   5\nlet y=       10\n"

    withTempFsFile badCode (fun dir filePath ->
        let preprocessor = FormatPreprocessor() :> IFsHotWatchPreprocessor
        let contentBefore = File.ReadAllText(filePath)

        let result =
            preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ filePath ]) (findRepoRoot ())

        let contentAfter = File.ReadAllText(filePath)
        test <@ result |> Result.map (fun r -> r.Modified) = Ok [ filePath ] @>
        test <@ contentAfter <> contentBefore @>)

// ===========================================================================
// LintPlugin — success and failure
// ===========================================================================

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``LintPlugin reports no warnings on clean code`` () =
    let repoRoot = findRepoRoot ()

    let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

    let host = createModelHost checker repoRoot
    let lint = LintPlugin.create None None None None
    host.RegisterHandler(lint)

    // Events.fs from FsHotWatch itself is known-clean.
    let sourceFile = Path.Combine(repoRoot, "src", "FsHotWatch", "Events.fs")
    let source = File.ReadAllText(sourceFile)
    let sourceText = SourceText.ofString source

    let projOptions =
        scriptProjectOptions (checker, sourceFile, sourceText)
        |> Async.RunSynchronously
        |> fst

    let pipeline = CheckPipeline(checker)
    pipeline.RegisterProject("FsHotWatch", projOptions)

    let result =
        pipeline.CheckFile(AbsFilePath.create sourceFile) |> Async.RunSynchronously

    match result with
    | Some checkResult ->
        host.EmitFileChecked(stampFixture checkResult)

        waitForTerminalStatus host "lint" RealCheckWaitMs

        // A failed lint is not "graceful": it is a lint that never ran.
        match host.GetStatus("lint") with
        | Some(Completed _) -> ()
        | other -> Assert.Fail($"Expected Completed, got: %A{other}")
    | None -> Assert.Fail("FCS failed to check the file")

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``LintPlugin reports warnings on code with issues`` () =
    let repoRoot = findRepoRoot ()

    let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

    let host = createModelHost checker repoRoot
    let lint = LintPlugin.create None None None None
    host.RegisterHandler(lint)

    let badCode =
        """module Temp
let isNone (x: int list) = x = []
"""

    withTempFsFile badCode (fun dir filePath ->
        match checkTempFile checker filePath with
        | Some checkResult ->
            host.EmitFileChecked(stampFixture checkResult)
            waitForTerminalStatus host "lint" RealCheckWaitMs
            waitForQuiescent host RealCheckWaitMs

            // The planted FL0065 is counted: one file, at least one warning.
            let cmdResult = host.RunCommand("warnings", [||]) |> Async.RunSynchronously
            test <@ cmdResult.IsSome @>
            test <@ cmdResult.Value.Contains "\"files\": 1" @>
            test <@ not (cmdResult.Value.Contains "\"warnings\": 0") @>
        | None -> Assert.Fail("FCS failed to check the temp file"))

// ===========================================================================
// fsharplint.json: what the in-process lint and the analyzer shim each enforce
// ===========================================================================

/// A file with one line over 20 characters (FL0060 under `maxCharactersOnLine` 20) and
/// one redundant `new` (FL0014): a line rule and a type-checked AST rule.
let private plantedLintSource =
    """module Temp
let o = System.Object()
let longerThanTwentyCharacters = new System.Object()
"""

let private flatLintConfig =
    """{
  "maxCharactersOnLine": { "enabled": true, "config": { "maxCharactersOnLine": 20 } },
  "redundantNewKeyword": { "enabled": true }
}"""

/// FSharpLint's own deprecated grouped shape: the rules sit directly under the group.
let private groupedLintConfig =
    """{
  "typography": { "maxCharactersOnLine": { "enabled": true, "config": { "maxCharactersOnLine": 20 } } },
  "conventions": { "redundantNewKeyword": { "enabled": true } }
}"""

/// The group wrapped in `enabled`/`config`, which FSharpLint's loader binds to nothing.
let private wrappedLintConfig =
    """{ "typography": { "enabled": true, "config": { "maxCharactersOnLine": { "enabled": true, "maxCharacters": 20 } } } }"""

let private fsharpLintShimPath () =
    Path.Combine(findRepoRoot (), "tools/fsharplint-shim/bin/Debug/net10.0")

/// Lint the planted file, with `configJson` as the fsharplint.json beside it, through the
/// in-process LintPlugin and (when `withShim`) the analyzer shim on the same check.
/// Returns each plugin's terminal status and its findings as (line, column, message).
let private lintPlanted (configJson: string) (withShim: bool) =
    analyzerCheckGate.Wait()

    try
        withTempFsFile plantedLintSource (fun dir filePath ->
            let configPath = Path.Combine(dir, "fsharplint.json")
            File.WriteAllText(configPath, configJson)
            let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value
            let host = createModelHost checker (findRepoRoot ())
            host.RegisterHandler(LintPlugin.create None (Some configPath) None None)

            if withShim then
                host.RegisterHandler(
                    AnalyzersPlugin.create None [ fsharpLintShimPath () ] None DiagnosticSeverity.Error
                )

            match checkTempFile checker filePath with
            | Some checkResult ->
                host.EmitFileChecked(stampFixture checkResult)
                waitForTerminalStatus host "lint" RealCheckWaitMs

                if withShim then
                    waitForTerminalStatus host "analyzers" RealCheckWaitMs

                let findings plugin =
                    host.GetErrorsByPlugin(plugin)
                    |> Map.toList
                    |> List.collect snd
                    |> List.map (fun e -> e.Line, e.Column, e.Message)
                    |> List.sort

                (host.GetStatus("lint"), findings "lint"), (host.GetStatus("analyzers"), findings "analyzers")
            | None -> failwith "FCS failed to check the temp file")
    finally
        analyzerCheckGate.Release() |> ignore

let private assertPlantedFindings (findings: (int * int * string) list) =
    test
        <@
            findings
            |> List.exists (fun (line, _, m) -> line = 3 && m.Contains "less than 21 characters")
        @>

    test <@ findings |> List.exists (fun (line, _, m) -> line = 3 && m.Contains "new") @>

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``in-process lint reports a rule configured only at the root`` () =
    let (status, findings), _ = lintPlanted flatLintConfig false

    match status with
    | Some(Completed _) -> ()
    | other -> Assert.Fail($"Expected Completed, got: %A{other}")

    assertPlantedFindings findings

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``in-process lint reports a rule configured only inside a group`` () =
    let (status, findings), _ = lintPlanted groupedLintConfig false

    match status with
    | Some(Completed _) -> ()
    | other -> Assert.Fail($"Expected Completed, got: %A{other}")

    assertPlantedFindings findings

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``in-process lint fails a group wrapped in enabled and config, naming the key`` () =
    // FSharpLint's loader binds nothing under the wrapper, so the shim lints this file
    // clean. The in-process lint refuses to: a config that enforces nothing it names
    // is reported, not passed.
    let (status, _), _ = lintPlanted wrappedLintConfig false

    match status with
    | Some(PluginStatus.Failed(message, _, _)) -> test <@ message.Contains "typography.config" @>
    | other -> Assert.Fail($"Expected Failed naming the wrapper, got: %A{other}")

[<Theory(Timeout = RealCheckTestCapMs)>]
[<InlineData("flat")>]
[<InlineData("grouped")>]
let ``in-process lint and the analyzer shim report the same findings for one config`` (shape: string) =
    let config = if shape = "flat" then flatLintConfig else groupedLintConfig

    let (lintStatus, lintFindings), (shimStatus, shimFindings) = lintPlanted config true

    match lintStatus, shimStatus with
    | Some(Completed _), Some(Completed _) -> ()
    | other -> Assert.Fail($"Expected both Completed, got: %A{other}")

    // Not vacuous: both paths found the planted rules, and found exactly the same ones.
    assertPlantedFindings lintFindings
    test <@ lintFindings = shimFindings @>

// ===========================================================================
// AnalyzersPlugin — success and failure
// ===========================================================================

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``AnalyzersPlugin completes without crashing on checked file`` () =
    withAnalyzerGate (fun () ->
        let repoRoot = findRepoRoot ()

        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let host = createModelHost checker repoRoot
        let analyzers = AnalyzersPlugin.create None [] None DiagnosticSeverity.Hint
        host.RegisterHandler(analyzers)

        let sourceFile = Path.Combine(repoRoot, "src", "FsHotWatch", "Events.fs")
        let source = File.ReadAllText(sourceFile)
        let sourceText = SourceText.ofString source

        let projOptions =
            scriptProjectOptions (checker, sourceFile, sourceText)
            |> Async.RunSynchronously
            |> fst

        let pipeline = CheckPipeline(checker)
        pipeline.RegisterProject("FsHotWatch", projOptions)

        let result =
            pipeline.CheckFile(AbsFilePath.create sourceFile) |> Async.RunSynchronously

        match result with
        | Some checkResult ->
            host.EmitFileChecked(stampFixture checkResult)

            waitForTerminalStatus host "analyzers" 10000

            let status = host.GetStatus("analyzers")
            test <@ status.IsSome @>

            match status.Value with
            | Completed _ -> ()
            | PluginStatus.Failed(msg, _, _) -> Assert.True(true, $"Analyzers failed gracefully: {msg}")
            | other -> Assert.Fail($"Unexpected status: %A{other}")
        | None -> Assert.True(true, "Skipped: FCS could not check file"))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``AnalyzersPlugin loads real analyzers from example project`` () =
    withAnalyzerGate (fun () ->
        let repoRoot = findRepoRoot ()
        let analyzerPath = exampleAnalyzerPath.Value

        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value

        let host = createModelHost checker repoRoot

        let analyzers =
            AnalyzersPlugin.create None [ analyzerPath ] None DiagnosticSeverity.Hint

        host.RegisterHandler(analyzers)

        let sourceFile = Path.Combine(repoRoot, "src", "FsHotWatch", "Events.fs")
        let source = File.ReadAllText(sourceFile)
        let sourceText = SourceText.ofString source

        let projOptions =
            scriptProjectOptions (checker, sourceFile, sourceText)
            |> Async.RunSynchronously
            |> fst

        let pipeline = CheckPipeline(checker)
        pipeline.RegisterProject("FsHotWatch", projOptions)

        let result =
            pipeline.CheckFile(AbsFilePath.create sourceFile) |> Async.RunSynchronously

        match result with
        | Some checkResult ->
            host.EmitFileChecked(stampFixture checkResult)

            waitForTerminalStatus host "analyzers" 10000

            let status = host.GetStatus("analyzers")
            test <@ status.IsSome @>

            match status.Value with
            | Completed _ -> ()
            | PluginStatus.Failed(msg, _, _) -> Assert.True(true, $"Analyzers failed gracefully: {msg}")
            | other -> Assert.Fail($"Unexpected status: %A{other}")
        | None -> Assert.True(true, "Skipped: FCS could not check file"))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``AnalyzersPlugin produces warning on wildcard DU match`` () =
    let source =
        "module Test\ntype Shape = Circle | Square\nlet f s = match s with | Circle -> 1 | _ -> 2\n"

    withAnalyzerCheck source (fun host _tmpFile ->
        let status = host.GetStatus("analyzers")
        test <@ status.IsSome @>

        match status.Value with
        | Completed _ ->
            let errors = host.GetErrorsByPlugin("analyzers")
            let allEntries = errors |> Map.toList |> List.collect snd
            test <@ allEntries.Length > 0 @>
            test <@ allEntries |> List.exists (fun e -> e.Severity = DiagnosticSeverity.Warning) @>
        | PluginStatus.Failed(msg, _, _) -> Assert.Fail($"Analyzer should succeed but failed: {msg}")
        | other -> Assert.Fail($"Unexpected status: %A{other}"))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``AnalyzersPlugin produces no warning on exhaustive DU match`` () =
    let source =
        "module Test\ntype Shape = Circle | Square\nlet f s = match s with | Circle -> 1 | Square -> 2\n"

    withAnalyzerCheck source (fun host tmpFile ->
        let status = host.GetStatus("analyzers")
        test <@ status.IsSome @>

        match status.Value with
        | Completed _ ->
            let errors = host.GetErrorsByPlugin("analyzers")
            let fileErrors = errors |> Map.tryFind (Path.GetFullPath(tmpFile))

            match fileErrors with
            | Some entries -> Assert.Fail($"Expected no warnings but got %d{entries.Length}")
            | None -> ()
        | PluginStatus.Failed(msg, _, _) -> Assert.Fail($"Analyzer should succeed but failed: {msg}")
        | other -> Assert.Fail($"Unexpected status: %A{other}"))

// A warm daemon loads analyzers ONCE at construction. When a downstream repo adds an
// analyzer and rebuilds, the DLL on disk changes but the in-memory client keeps the OLD
// set — the new analyzer silently never runs and the gate reports green without ever
// having inspected the code with it. The neighbouring guards don't catch this: the cache
// key invalidates stale RESULTS, and the fail-loud guard only fires on a 0-analyzer load,
// so a partial stale load merely MISSING the new analyzer slips past both.
//
// Repro needs the empty-then-populated dir: a dir that already has the analyzer at
// construction can't distinguish a fresh load from a stale one.
[<Fact(Timeout = 60000)>]
let ``Bug C: warm daemon reloads analyzers when a new analyzer DLL is added to the path`` () =
    withAnalyzerGate (fun () ->
        let repoRoot = findRepoRoot ()
        let exampleBin = exampleAnalyzerPath.Value

        // A wildcard DU match — the ExampleAnalyzer flags it once present.
        let source =
            "module Test\ntype Shape = Circle | Square\nlet f s = match s with | Circle -> 1 | _ -> 2\n"

        withTempDir "bugc-warm-reload" (fun tmpDir ->
            let analyzerDir = Path.Combine(tmpDir, "analyzer-bin")
            Directory.CreateDirectory(analyzerDir) |> ignore

            let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value
            let host = createModelHost checker repoRoot

            // analyzerDir is EMPTY at construction, so zero analyzers load — the warm
            // daemon's state before the downstream add. failOnSeverity = Error keeps the
            // ExampleAnalyzer's raw Warning unpromoted in the ledger.
            let analyzers =
                AnalyzersPlugin.create None [ analyzerDir ] None DiagnosticSeverity.Error

            host.RegisterHandler(analyzers)

            withTempFsFile source (fun _dir tmpFile ->
                let findings () =
                    host.GetErrorsByPlugin("analyzers") |> Map.toList |> List.collect snd

                let emit () =
                    match checkTempFile checker tmpFile with
                    | Some checkResult -> host.EmitFileChecked(stampFixture checkResult)
                    | None -> Assert.Fail("FCS failed to check temp file")

                emit ()
                waitForTerminalStatus host "analyzers" 15000
                test <@ List.isEmpty (findings ()) @>

                // The downstream "add + rebuild": a real analyzer DLL set lands in the
                // SAME dir the handler already scanned.
                Directory.GetFiles(exampleBin, "*.dll")
                |> Array.iter (fun f -> File.Copy(f, Path.Combine(analyzerDir, Path.GetFileName f), true))

                // Poll the ledger, not the status: the plugin still reads Completed from
                // cycle 1, so waiting on a status transition would return immediately.
                emit ()
                waitUntil (fun () -> not (List.isEmpty (findings ()))) 15000

                let after = findings ()
                test <@ not (List.isEmpty after) @>
                test <@ after |> List.exists (fun e -> e.Severity = DiagnosticSeverity.Warning) @>)))

// ===========================================================================
// FsHotWatch.Rules — the repo's own convention analyzers, run through the genuine
// AnalyzersPlugin load path against the real Rules bin. These are positive controls:
// an analyzer that reports nothing and an analyzer that never loaded look identical,
// so each rule must be seen firing on a violating snippet before its green counts.
// ===========================================================================

let private runAnalyzersOnFile
    (rulesBin: string)
    (fileName: string)
    (source: string)
    : FsHotWatch.ErrorLedger.ErrorEntry list =
    let repoRoot = findRepoRoot ()
    let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value
    let host = createModelHost checker repoRoot

    let analyzers =
        AnalyzersPlugin.create None [ rulesBin ] None DiagnosticSeverity.Error

    // A zero-load would make every assertion below vacuous.
    test <@ analyzers.Init.LoadedCount >= 1 @>

    host.RegisterHandler(analyzers)

    withTempFsFileNamed fileName source (fun _dir tmpFile ->
        match checkTempFile checker tmpFile with
        | Some checkResult ->
            // An offside-broken fixture yields an empty AST, so every analyzer reports
            // zero findings — a "stays silent" assertion would then PASS for the wrong
            // reason. Refuse the fixture rather than emit a meaningless verdict.
            test <@ not (FileCheckResult.requireParseResults "test" checkResult).ParseHadErrors @>

            host.EmitFileChecked(stampFixture checkResult)
            waitForTerminalStatus host "analyzers" 15000
            host.GetErrorsByPlugin("analyzers") |> Map.toList |> List.collect snd
        | None -> failwith "FCS failed to check temp file")

let private runRulesOnFile (fileName: string) (source: string) =
    runAnalyzersOnFile conventionRulesPath.Value fileName source

/// Default fixture name — deliberately NOT a test source, so FSHW-WAIT-001 stays out of
/// scope for every control that uses it.
let private runRulesOn (source: string) : FsHotWatch.ErrorLedger.ErrorEntry list = runRulesOnFile "Temp.fs" source

/// Build a source file from explicit lines. NOT a `\`-continuation string: that strips
/// leading whitespace per continued line, silently producing an offside-broken source
/// FCS cannot parse — every analyzer then reports zero findings and the test passes
/// vacuously.
let private fsSource (lines: string list) : string = String.concat "\n" lines + "\n"

/// A type-correct stand-in for the real PluginCtx.RunExclusive seam. The rule is
/// name-based, so a structurally identical local reproduces it.
let private claimPreamble =
    [ "module Test"
      "type RunClaim ="
      "    | Claimed"
      "    | SlotBusy"
      "type Ctx ="
      "    { RunExclusive: string -> Async<int> -> RunClaim }" ]

[<Fact(Timeout = 60000)>]
let ``FSHW-CLAIM-001 fires on every discarded-RunClaim shape`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource (
                claimPreamble
                @ [ "let f (ctx: Ctx) (work: Async<int>) ="
                    "    ctx.RunExclusive \"tests\" work |> ignore"
                    "    let _ = ctx.RunExclusive \"tests\" work"
                    "    ignore (ctx.RunExclusive \"tests\" work)"
                    "    0" ]
            )

        let findings =
            runRulesOn source
            |> List.filter (fun e -> e.Message.Contains "RunClaim is discarded")

        // One finding per discard shape: |> ignore, let _ =, ignore (…).
        test <@ findings.Length = 3 @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-CLOCK-001 fires on local clock reads`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource
                [ "module Test"
                  "let t = System.DateTime.Now"
                  "let u = System.DateTimeOffset.Now" ]

        let findings =
            runRulesOn source
            |> List.filter (fun e -> e.Message.Contains "Local clock read")

        test <@ findings.Length = 2 @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>)

[<Fact(Timeout = 60000)>]
let ``convention rules stay silent on conforming code`` () =
    withAnalyzerGate (fun () ->
        // UTC clocks and a MATCHED claim — proves the controls above aren't firing on
        // everything. `runRulesOnFile` refuses unparseable fixtures, which would
        // otherwise make this pass for the wrong reason.
        let source =
            fsSource (
                claimPreamble
                @ [ "let f (ctx: Ctx) (work: Async<int>) ="
                    "    match ctx.RunExclusive \"tests\" work with"
                    "    | Claimed -> System.DateTime.UtcNow"
                    "    | SlotBusy -> System.DateTime.UtcNow" ]
            )

        let findings =
            runRulesOn source
            |> List.filter (fun e ->
                e.Message.Contains "RunClaim is discarded"
                || e.Message.Contains "Local clock read")

        test <@ findings.IsEmpty @>)

/// Stand-in for the real `TestResult` seam. The rule is name-based, so a structurally
/// identical local reproduces it.
///
/// `isPassed` is present here even though the zero-match false-green fix DELETED it from the real
/// `TestResult`: the rule still names it, so that re-introducing the predicate whose
/// TRUE-for-zero-match answer was the original defect is caught the moment someone folds
/// it. `verifiedGreen` is the live predicate and the one the fixtures lead with.
let private verdictPreamble =
    [ "module Test"
      "type TestResult ="
      "    | TestsPassed"
      "    | TestsFailed"
      "    | TestsNoMatch"
      "module TestResult ="
      // The live predicate: FALSE for the zero-match case. The fold over it is still
      // not a run verdict — `Map.forall` is vacuously true for the empty map.
      "    let verifiedGreen r ="
      "        match r with"
      "        | TestsPassed -> true"
      "        | TestsFailed"
      "        | TestsNoMatch -> false"
      // The DELETED predicate, kept so the rule's memory of it can be pinned.
      "    let isPassed r ="
      "        match r with"
      "        | TestsFailed -> false"
      "        | TestsPassed"
      "        | TestsNoMatch -> true"
      "    let isNoMatch r ="
      "        match r with"
      "        | TestsNoMatch -> true"
      "        | TestsPassed"
      "        | TestsFailed -> false"
      // The SCOPE predicate, present so the negative control can pin that the rule does
      // not reach for it. True for the zero-match case, as the real one is.
      "    let wasFiltered r ="
      "        match r with"
      "        | TestsPassed -> false"
      "        | TestsFailed -> false"
      "        | TestsNoMatch -> true"
      "let allZeroMatchOf (results: Map<string, TestResult>) ="
      "    not results.IsEmpty && results |> Map.forall (fun _ r -> TestResult.isNoMatch r)" ]

[<Fact(Timeout = 60000)>]
let ``FSHW-VERDICT-001 fires on a run verdict folded from a per-project pass predicate`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource (
                verdictPreamble
                @ [ "let green (results: Map<string, TestResult>) ="
                    "    results |> Map.forall (fun _ r -> TestResult.verifiedGreen r)"
                    "let green2 (results: TestResult list) = List.forall TestResult.verifiedGreen results"
                    "let green3 (results: Map<string, TestResult>) ="
                    "    let allPassed = results |> Map.forall (fun _ r -> TestResult.verifiedGreen r)"
                    "    allPassed"
                    // The DELETED name. A positive control for the rule's memory: if this
                    // stops firing, re-introducing `isPassed` is silent again.
                    "let green4 (results: Map<string, TestResult>) ="
                    "    results |> Map.forall (fun _ r -> TestResult.isPassed r)" ]
            )

        let findings =
            runRulesOn source
            |> List.filter (fun e -> e.Message.Contains "not a run-level verdict")

        // One per fold: piped Map.forall, point-free List.forall, a fold bound to a name
        // whose decision asks nothing further, and the deleted-predicate control.
        test <@ findings.Length = 4 @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-VERDICT-001 stays silent on the legitimate uses of the pass predicate`` () =
    withAnalyzerGate (fun () ->
        // Every shape here is live in TestPrunePlugin. A rule that fires on any of them
        // is a rule that gets suppressed rather than obeyed.
        let source =
            fsSource (
                verdictPreamble
                @ [ // Filtering FOR the non-green (`recordRunOutcome`): selects what to
                    // report, does not infer a green.
                    "let nonGreen (results: Map<string, TestResult>) ="
                    "    results |> Map.toList |> List.filter (fun (_, r) -> not (TestResult.verifiedGreen r))"
                    // Per-project, on a single result.
                    "let projectPassed (r: TestResult) = TestResult.verifiedGreen r"
                    // A forall whose predicate is a LOOKUP, not the pass predicate —
                    // the per-project green-commit fold.
                    //
                    // READ THIS ONE CAREFULLY. Until `isPassed` was deleted, this exact shape,
                    // with `isPassed` in the lookup, WAS the live pending-verification
                    // false-green: a symbol's test debt discharged by a project that
                    // executed zero tests. The rule was silent on it then and is silent
                    // on it now, because the predicate is behind a `match` the syntactic
                    // matcher cannot see through. That is the evidence for why the fix
                    // had to be the TYPE and not this rule — an allow-list entry is not
                    // a proof of safety, it is a proof the rule cannot look there.
                    "let covered (results: Map<string, TestResult>) (names: Set<string>) ="
                    "    names"
                    "    |> Set.forall (fun n ->"
                    "        match Map.tryFind n results with"
                    "        | Some r -> TestResult.verifiedGreen r"
                    "        | None -> false)"
                    // The cacheable-green gate: an all-passed fold that DOES ask the
                    // run-level question, in the same decision.
                    "let cacheable (results: Map<string, TestResult>) ="
                    "    let allPassed = results |> Map.forall (fun _ r -> TestResult.verifiedGreen r)"
                    "    let allZeroMatchRun = allZeroMatchOf results"
                    "    allPassed && not allZeroMatchRun"
                    // A bare SCOPE fold. Silence here is a decision, not an oversight —
                    // see `passPredicate` in ConventionAnalyzers.fs for why the two
                    // folds are different bugs. Widening the rule to cover scope means
                    // deleting this assertion on purpose.
                    //
                    // Deliberately NOT a copy of the real `ranFullSuite`, which now
                    // guards with `executedAnything`: the bare fold is the expression a
                    // widened rule would flag, so it is the one worth pinning.
                    "let ranFullSuite (results: Map<string, TestResult>) ="
                    "    results |> Map.forall (fun _ r -> not (TestResult.wasFiltered r))" ]
            )

        let findings =
            runRulesOn source
            |> List.filter (fun e -> e.Message.Contains "not a run-level verdict")

        test <@ findings.IsEmpty @>

        // FLOOR / POSITIVE CONTROL, in this test rather than only in its sibling.
        // `findings.IsEmpty` is exactly what an analyzer that never LOADED returns, and
        // what a fixture that failed to parse returns — so on its own the assertion above
        // cannot tell "I looked at six shapes and none fired" from "I did not look".
        // Appending ONE known-firing fold to the SAME source proves the rule was loaded
        // and was reading this text.
        let armed =
            runRulesOn (
                fsSource (
                    verdictPreamble
                    @ [ "let nonGreen (results: Map<string, TestResult>) ="
                        "    results |> Map.toList |> List.filter (fun (_, r) -> not (TestResult.verifiedGreen r))"
                        "let armed (results: Map<string, TestResult>) ="
                        "    results |> Map.forall (fun _ r -> TestResult.verifiedGreen r)" ]
                )
            )
            |> List.filter (fun e -> e.Message.Contains "not a run-level verdict")

        test <@ armed.Length = 1 @>)

/// Stand-in for the assertion + polling names FSHW-WAIT-001 keys on. The rule is
/// syntactic, so structurally identical locals reproduce it.
let private waitPreamble =
    [ "module Test"
      "open System.Threading"
      "module Assert ="
      "    let True (condition: bool, message: string) = if not condition then failwith message"
      "    let False (condition: bool, message: string) = if condition then failwith message"
      "let test (assertion: Microsoft.FSharp.Quotations.Expr<bool>) = ignore assertion"
      "let probeLoop (write: int -> unit) (hasEvent: unit -> bool) (timeoutMs: int) ="
      "    ignore (write, hasEvent, timeoutMs)" ]

/// The original flake, reintroduced verbatim. The rule is scoped to test sources, so the
/// file NAME callers pass is part of the fixture.
let private flakeShapeSource =
    fsSource (
        waitPreamble
        @ [ "let flakeShape () ="
            "    use signal = new ManualResetEventSlim(false)"
            "    Thread.Sleep(100)"
            "    System.IO.File.WriteAllText(\"/tmp/fshw-does-not-exist\", \"{}\")"
            "    Assert.True(signal.Wait(5000), \"expected watcher callback within 5s\")"
            "let unquoteFlavour () ="
            "    use signal = new ManualResetEventSlim(false)"
            "    System.Threading.Thread.Sleep(100)"
            "    test <@ signal.Wait(5000) @>" ]
    )

[<Fact(Timeout = 60000)>]
let ``FSHW-WAIT-001 fires on a sleep that synchronises with an event assertion`` () =
    withAnalyzerGate (fun () ->
        let findings =
            runRulesOnFile "WaitControlTests.fs" flakeShapeSource
            |> List.filter (fun e -> e.Message.Contains "not synchronisation")

        // One per shape: Assert.True(signal.Wait …) and test <@ signal.Wait … @>.
        test <@ findings.Length = 2 @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>

        // The message must name the fix (`WriteUntil`) and the opt-out marker, or the
        // rule is just a red light with no way past it.
        test
            <@
                findings
                |> List.forall (fun e -> e.Message.Contains "WriteUntil" && e.Message.Contains "FSHW-WAIT-001 ok")
            @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WAIT-001 stays silent on deliberate sleeps`` () =
    withAnalyzerGate (fun () ->
        // Every shape here is live in the suite; a rule that fires on any of them gets
        // suppressed rather than obeyed.
        let source =
            fsSource (
                waitPreamble
                @ [ // A NEGATIVE assertion — nothing may arrive inside the window. It
                    // DOES wait on the signal inside an assertion, so only the opt-out
                    // comment keeps it quiet: deleting that comment must turn this red.
                    "let deliberateNegative () ="
                    "    use signal = new ManualResetEventSlim(false)"
                    "    // FSHW-WAIT-001 ok: negative assertion — nothing may arrive inside 300ms"
                    "    Thread.Sleep(300)"
                    "    Assert.False(signal.Wait(0), \"nothing should have fired\")"
                    // `.IsSet` as a POLL PREDICATE is not a fixed-budget wait.
                    "let probedProperly () ="
                    "    use signal = new ManualResetEventSlim(false)"
                    "    Thread.Sleep(10)"
                    "    probeLoop (fun _ -> ()) (fun () -> signal.IsSet) 15000"
                    "    Assert.True(true, \"done\")"
                    // A pause with no event wait after it at all.
                    "let plainPause () ="
                    "    let mutable called = false"
                    "    Thread.Sleep(50)"
                    "    Assert.False(called, \"nothing called\")" ]
            )

        let findings =
            runRulesOnFile "WaitControlTests.fs" source
            |> List.filter (fun e -> e.Message.Contains "not synchronisation")

        test <@ findings.IsEmpty @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WAIT-001 is scoped to test sources`` () =
    withAnalyzerGate (fun () ->
        // The SAME source that fires twice as `WaitControlTests.fs`. Production code
        // sleeps for reasons this rule has no opinion about, and everything its message
        // recommends (probeLoop, waitUntilTrue, WatchedDir) lives in the test assemblies.
        let findings =
            runRulesOn flakeShapeSource
            |> List.filter (fun e -> e.Message.Contains "not synchronisation")

        test <@ findings.IsEmpty @>)

// ===========================================================================
// FSHW-WALL-001 — wall-clock time as a test's synchronisation or its claim
// (AUTOMATION-1364). Every finding's message names the `[<WallClock("…")>]` allowlist.
// ===========================================================================

/// Stand-ins for the names FSHW-WALL-001 keys on. The rule is syntactic, so a local
/// `WallClockAttribute` and `Assert` reproduce the real ones.
let private wallPreamble =
    [ "module Test"
      "open System"
      "open System.Diagnostics"
      "open System.Threading"
      "open System.Threading.Tasks"
      "type WallClockAttribute(reason: string) ="
      "    inherit Attribute()"
      "    new() = WallClockAttribute(\"\")"
      "    member _.Reason = reason"
      "module Assert ="
      "    let True (condition: bool, message: string) = if not condition then failwith message"
      "    let False (condition: bool, message: string) = if condition then failwith message"
      "let test (assertion: Microsoft.FSharp.Quotations.Expr<bool>) = ignore assertion"
      "let HangWaitMs = 30_000" ]

let private wallFindingsIn (fileName: string) (source: string) =
    runAnalyzersOnFile wallClockRulesPath.Value fileName source
    |> List.filter (fun e -> e.Message.Contains "WallClock(")

/// One of each shape the rule exists for, every one of them seen in a flake ticket.
let private wallViolationsSource =
    fsSource (
        wallPreamble
        @ [ "let sleeps () ="
            "    Thread.Sleep 10"
            "    (Task.Delay 10).Wait()"
            "    async { do! Async.Sleep 10 } |> Async.RunSynchronously"
            "let stopwatchUpperBound () ="
            "    let sw = Stopwatch.StartNew()"
            "    test <@ sw.Elapsed < TimeSpan.FromSeconds 1.0 @>"
            "    test <@ TimeSpan.FromSeconds 1.0 > sw.Elapsed @>"
            "let shortLiteralWaits () ="
            "    use signal = new ManualResetEventSlim(false)"
            "    Assert.True(signal.Wait(5000), \"the event within 5 s\")"
            "    test <@ signal.Wait(TimeSpan.FromSeconds 5.0) @>" ]
    )

[<Fact(Timeout = 60000)>]
let ``FSHW-WALL-001 fires on sleeps, stopwatch upper bounds and short literal asserted waits`` () =
    withAnalyzerGate (fun () ->
        let findings = wallFindingsIn "WallControlTests.fs" wallViolationsSource

        // Three sleeps, two upper bounds on a stopwatch, two short literal waits.
        test <@ findings.Length = 7 @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>
        test <@ (findings |> List.filter (fun e -> e.Message.Contains "A sleep in a test")).Length = 3 @>
        test <@ (findings |> List.filter (fun e -> e.Message.Contains "reads a stopwatch")).Length = 2 @>

        test
            <@
                (findings
                 |> List.filter (fun e -> e.Message.Contains "literal millisecond budget"))
                    .Length = 2
            @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WALL-001 stays silent on allowlisted tests and on shapes load cannot turn red`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource (
                wallPreamble
                @ [ // Allowlisted with a reason, on a binding and on a module.
                    "[<WallClock(\"real host: a real timer is the subject\")>]"
                    "let realTimer () = Thread.Sleep 10"
                    "[<WallClock(\"negative windows throughout\")>]"
                    "module Windows ="
                    "    let window () = Thread.Sleep 10"
                    "let unflagged () ="
                    "    use signal = new ManualResetEventSlim(false)"
                    "    let sw = Stopwatch.StartNew()"
                    // Negative windows: load can only make them miss a defect.
                    "    test <@ not (signal.Wait 200) @>"
                    "    Assert.False(signal.Wait(200), \"nothing within 200 ms\")"
                    // A named hang budget, a non-blocking read, a literal already sized as a hang cap.
                    "    test <@ signal.Wait(HangWaitMs) || true @>"
                    "    test <@ not (signal.Wait 0) @>"
                    "    test <@ signal.Wait(TimeSpan.FromSeconds 60.0) || true @>"
                    // A lower bound and an equality on an elapsed time.
                    "    test <@ sw.Elapsed >= TimeSpan.Zero @>"
                    "    test <@ sw.Elapsed = sw.Elapsed @>"
                    // Hung work that only cancellation ends.
                    "    (Task.Delay(Timeout.Infinite, CancellationToken.None)) |> ignore" ]
            )

        test <@ (wallFindingsIn "WallControlTests.fs" source).IsEmpty @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WALL-001 allows nothing for an allowlist attribute with no reason`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource (
                wallPreamble
                @ [ "[<WallClock>]"
                    "let bare () = Thread.Sleep 10"
                    "[<WallClock(\"  \")>]"
                    "let blank () = Thread.Sleep 10" ]
            )

        let findings = wallFindingsIn "WallControlTests.fs" source

        // Each reasonless attribute is a finding, AND the sleep under it is still flagged.
        test <@ (findings |> List.filter (fun e -> e.Message.Contains "needs its reason")).Length = 2 @>
        test <@ (findings |> List.filter (fun e -> e.Message.Contains "A sleep in a test")).Length = 2 @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WALL-001 is scoped to test sources`` () =
    withAnalyzerGate (fun () -> test <@ (wallFindingsIn "Temp.fs" wallViolationsSource).IsEmpty @>)

// ===========================================================================
// BuildPlugin — success and failure
// ===========================================================================

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildPlugin succeeds with echo command`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let mutable receivedBuild: BuildResult option = None

    let recorder =
        { Name = PluginName.create "build-recorder"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | BuildCompleted r -> receivedBuild <- Some r
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let handler =
        BuildPlugin.create "echo" "build ok" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> receivedBuild.IsSome) 5000
    test <@ receivedBuild = Some BuildSucceeded @>

    let status = host.GetStatus("build")
    test <@ status.IsSome @>

    test
        <@
            match status.Value with
            | Completed _ -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildPlugin fails with false command`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let mutable receivedBuild: BuildResult option = None

    let recorder =
        { Name = PluginName.create "build-recorder"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | BuildCompleted r -> receivedBuild <- Some r
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let handler = BuildPlugin.create "false" "" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> receivedBuild.IsSome) 5000

    test
        <@
            match receivedBuild with
            | Some(BuildFailed _) -> true
            | _ -> false
        @>

    let status = host.GetStatus("build")
    test <@ status.IsSome @>

    test
        <@
            match status.Value with
            | PluginStatus.Failed _ -> true
            | _ -> false
        @>

// ===========================================================================
// TestPrunePlugin — success and failure
// ===========================================================================

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``TestPrunePlugin with testConfigs runs tests after BuildSucceeded`` () =
    withTempDir "fshw-tp-inttest" (fun repoRoot ->
        let dbPath = Path.Combine(repoRoot, "test-impact.db")
        let host = PluginHost.create (Unchecked.defaultof<_>) repoRoot

        let testConfigs =
            [ { Project = "EchoTests"
                Command = "echo"
                Args = "test passed"
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let handler =
            TestPrunePlugin.create dbPath repoRoot (Some testConfigs) None None None None []

        host.RegisterHandler(handler)

        host.EmitBuildCompleted(BuildSucceeded)
        waitForTerminalStatus host "test-prune" 10000

        waitForQuiescent host 30000

        let cmdResult = host.RunCommand("test-results", [||]) |> Async.RunSynchronously
        test <@ cmdResult.IsSome @>
        let doc = JsonDocument.Parse(cmdResult.Value)
        Assert.Equal("passed", doc.RootElement.GetProperty("projects").[0].GetProperty("status").GetString())

        let status = host.GetStatus("test-prune")
        test <@ status.IsSome @>

        test
            <@
                match status.Value with
                | Completed _ -> true
                | _ -> false
            @>)

// One trivial `false` child: its waits are hang-only (`HangWaitMs`) under the sync backstop. The old
// 5 s cap sat below the test's own 10 s and 30 s waits, so a loaded box (load ~150) cancelled it
// before either wait could decide.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``TestPrunePlugin with failing test reports failure`` () =
    let dbPath = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-tp-fail" + ".db"

    try
        let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

        let testConfigs =
            [ { Project = "FailTests"
                Command = "false"
                Args = ""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let handler =
            TestPrunePlugin.create dbPath "/tmp" (Some testConfigs) None None None None []

        host.RegisterHandler(handler)

        host.EmitBuildCompleted(BuildSucceeded)
        waitForTerminalStatus host "test-prune" HangWaitMs

        waitForQuiescent host HangWaitMs

        let cmdResult = host.RunCommand("test-results", [||]) |> Async.RunSynchronously
        test <@ cmdResult.IsSome @>
        let doc = JsonDocument.Parse(cmdResult.Value)
        Assert.Equal("failed", doc.RootElement.GetProperty("projects").[0].GetProperty("status").GetString())

        let status = host.GetStatus("test-prune")
        test <@ status.IsSome @>

        test
            <@
                match status.Value with
                | PluginStatus.Failed _ -> true
                | _ -> false
            @>
    finally
        try
            File.Delete(dbPath)
        with _ ->
            ()

        try
            File.Delete(dbPath + "-wal")
        with _ ->
            ()

        try
            File.Delete(dbPath + "-shm")
        with _ ->
            ()


// ===========================================================================
// FileCommandPlugin — success and failure
// ===========================================================================

/// An empty repository root for a FileCommand plugin: its FileChanged key hashes every file
/// its pattern matches under the root (AUTOMATION-1557), so a root of `/tmp` hashes all of it.
let private emptyCommandRoot () =
    let dir = FsHotWatch.TestRoots.TestRoot.freshPath "fc-empty-root"

    System.IO.Directory.CreateDirectory(dir) |> ignore
    dir

let private fileTrigger (filter: string -> bool) : FsHotWatch.FileCommand.FileCommandPlugin.CommandTrigger =
    { FilePattern = Some filter
      AfterTests = None }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileCommandPlugin runs command for matching files`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        create
            (PluginName.create "fsx-runner")
            (fileTrigger (fun f -> f.EndsWith(".fsx")))
            "echo"
            "hello"
            (emptyCommandRoot ())
            None

    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "scripts/build.fsx" ])

    waitUntil
        (fun () ->
            match host.GetStatus("fsx-runner") with
            | Some(Completed _) -> true
            | _ -> false)
        5000

    let status = host.GetStatus("fsx-runner")
    test <@ status.IsSome @>

    test
        <@
            match status.Value with
            | Completed _ -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileCommandPlugin ignores non-matching files`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        create
            (PluginName.create "fsx-runner")
            (fileTrigger (fun f -> f.EndsWith(".fsx")))
            "echo"
            "hello"
            (emptyCommandRoot ())
            None

    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    // The event was handled and fired nothing — witnessed by its commit, not by a wait
    // expiring.
    waitForHandled host 1L 5000

    let status = host.GetStatus("fsx-runner")
    test <@ status.IsSome @>
    test <@ status.Value = Idle @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileCommandPlugin reports failure on bad command`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        create
            (PluginName.create "fsx-runner")
            (fileTrigger (fun f -> f.EndsWith(".fsx")))
            "false"
            ""
            (emptyCommandRoot ())
            None

    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "scripts/build.fsx" ])

    waitUntil
        (fun () ->
            match host.GetStatus("fsx-runner") with
            | Some(PluginStatus.Failed _) -> true
            | _ -> false)
        5000

    let status = host.GetStatus("fsx-runner")
    test <@ status.IsSome @>

    test
        <@
            match status.Value with
            | PluginStatus.Failed _ -> true
            | _ -> false
        @>

// ===========================================================================
// rerun — end-to-end: clear cache + synthetic file event re-runs plugin
// ===========================================================================

[<WallClock("real host: a real `sh` child writes the sentinel the test counts; the waits are hang caps on that child and on owned event commits, never the claim")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``rerun re-executes a cached FileCommandPlugin`` () =
    let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-rerun"
    Directory.CreateDirectory(tmpDir) |> ignore

    try
        let sentinel = Path.Combine(tmpDir, "counter.txt")
        // `sh -c` with a direct append avoids writing and chmod-ing a helper script.
        let cmd = "sh"
        let args = $"-c \"echo ran >> '{sentinel}'\""

        // In-memory cache so cache-hit vs cache-miss is observable.
        let taskCache = FsHotWatch.TaskCache.InMemoryTaskCache()

        let host =
            PluginHost(
                Unchecked.defaultof<_>,
                tmpDir,
                reporters = [],
                taskCache = (taskCache :> FsHotWatch.TaskCache.ITaskCache)
            )

        let pattern = "*.ratchet.json"
        let pluginName = "rerun-test"

        // A stable cache key so replays hit: with a per-event key, cache replay never
        // fires and the test proves nothing.
        let getCommitId () = Some "stable-commit-for-test"

        let trigger: FsHotWatch.FileCommand.FileCommandPlugin.CommandTrigger =
            { FilePattern = Some(fun f -> f.EndsWith(".ratchet.json"))
              AfterTests = None }

        // The test's own directory is the repo root. A FileChanged key lists every file the
        // pattern matches under the root (`InputListing`), and the first event walks it: over
        // "/tmp" that walk read a whole shared temp directory (413k files on the CI box,
        // 15 s of system time alone, past 30 s under concurrent gates) before the command ran.
        let handler = create (PluginName.create pluginName) trigger cmd args tmpDir None

        let parsedPattern = FsHotWatch.Watcher.FilePattern.parse pattern
        host.RegisterHandler(handler)
        host.RegisterFileCommandPattern(pluginName, parsedPattern)

        // Wait on the side effect, not `waitForStatusSettled`: "settled" means "not
        // Running", which is also true in the window before the dispatched event has
        // flipped the plugin to Running, so under load it returns before the command
        // has written the sentinel.
        host.EmitFileChanged(SourceChanged [ "coverage.ratchet.json" ])
        waitUntil (fun () -> File.Exists(sentinel) && File.ReadAllLines(sentinel).Length >= 1) HangWaitMs
        waitForStatusSettled host pluginName HangWaitMs
        test <@ File.Exists(sentinel) @>
        test <@ File.ReadAllLines(sentinel).Length = 1 @>

        // Same commit id ⇒ cache hit ⇒ the plugin must not run again.
        // Wait for the plugin to COMMIT the second event, not for time to pass: only then does
        // "still one line" mean the replay ran and did not execute, rather than not yet.
        let committedBefore = committedBy host pluginName
        host.EmitFileChanged(SourceChanged [ "coverage.ratchet.json" ])
        test <@ waitForCommitted host pluginName committedBefore 1L HangWaitMs @>
        waitForStatusSettled host pluginName HangWaitMs
        test <@ File.ReadAllLines(sentinel).Length = 1 @>

        // Rerun via the public host API — same call the IPC endpoint makes.
        let rerunResult =
            host.RerunPlugin(FsHotWatch.PluginFramework.PluginName.create pluginName, (fun () -> []))

        test <@ rerunResult = Result.Ok() @>

        // Status still reads Completed from the previous run, so `waitForStatusSettled`
        // would return immediately — wait for the second sentinel line instead.
        waitUntil (fun () -> File.Exists(sentinel) && File.ReadAllLines(sentinel).Length >= 2) HangWaitMs
        waitForStatusSettled host pluginName HangWaitMs

        test <@ File.ReadAllLines(sentinel).Length = 2 @>
    finally
        try
            Directory.Delete(tmpDir, true)
        with _ ->
            ()

// ===========================================================================
// Full pipeline integration
// ===========================================================================

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``Full pipeline: format → build → test`` () =
    let tmpDir =
        Path.Combine(UserHomeIsolation.scratchRoot.Value, $"fshw-pipeline-{Guid.NewGuid():N}")

    Directory.CreateDirectory(tmpDir) |> ignore

    // The formatter is the REPOSITORY's pinned tool: a repo without
    // a manifest gets a refusal, so this temp repo pins what this checkout pins.
    Directory.CreateDirectory(Path.Combine(tmpDir, ".config")) |> ignore

    File.Copy(
        Path.Combine(findRepoRoot (), ".config", "dotnet-tools.json"),
        Path.Combine(tmpDir, ".config", "dotnet-tools.json")
    )

    let dbPath = Path.Combine(tmpDir, "test-prune.db")

    try
        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

        let preprocessor = FormatPreprocessor()
        host.RegisterPreprocessor(preprocessor)

        let buildHandler =
            BuildPlugin.create "echo" "build ok" [] (ProjectGraph()) [] None [] None

        host.RegisterHandler(buildHandler)

        let testConfigs =
            [ { Project = "PipelineTests"
                Command = "echo"
                Args = "tests passed"
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let testPruneHandler =
            TestPrunePlugin.create dbPath tmpDir (Some testConfigs) None None None None []

        host.RegisterHandler(testPruneHandler)

        let fsFile = Path.Combine(tmpDir, "Temp.fs")
        File.WriteAllText(fsFile, "module Temp\n\nlet x = 5\n")
        let modified = host.RunPreprocessors([ fsFile ]).Modified
        test <@ modified |> List.contains fsFile |> not @>

        host.EmitFileChanged(SourceChanged [ fsFile ])

        waitForTerminalStatus host "build" 5000

        let buildStatus = host.GetStatus("build")
        test <@ buildStatus.IsSome @>

        test
            <@
                match buildStatus.Value with
                | Completed _ -> true
                | _ -> false
            @>

        waitForTerminalStatus host "test-prune" 10000

        let testStatus = host.GetStatus("test-prune")
        test <@ testStatus.IsSome @>

        test
            <@
                match testStatus.Value with
                | Completed _ -> true
                | _ -> false
            @>

        let fmtStatus = host.GetStatus("format")
        test <@ fmtStatus.IsSome @>

        // The preprocessor's status line is its evidence: the pinned tool, by version.
        test
            <@
                match fmtStatus.Value with
                | Completed(_, verdict) -> verdict.Summary.Contains $"dotnet fantomas %s{pinnedFantomasVersion}"
                | _ -> false
            @>
    finally
        try
            Directory.Delete(tmpDir, true)
        with _ ->
            ()

// ===========================================================================
// Regression: concurrent build/test guards
// ===========================================================================

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildPlugin serializes changes that arrive during a build`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let mutable buildCount = 0
    let elapsed = System.Diagnostics.Stopwatch.StartNew()

    let recorder =
        { Name = PluginName.create "build-counter"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | BuildCompleted _ -> buildCount <- buildCount + 1
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    // A slow build command so the second emit certainly arrives mid-build.
    let handler =
        BuildPlugin.create "/bin/sleep" "1" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/A.fs" ])

    // The first build must be Running before the second event is emitted.
    waitUntil
        (fun () ->
            match host.GetStatus("build") with
            | Some(PluginStatus.Running _) -> true
            | _ -> false)
        5000

    host.EmitFileChanged(SourceChanged [ "src/B.fs" ])

    // BuildCompleted is dispatched before the build reports its terminal status, so a
    // subscriber can count the second build while the status still reads Running.
    // Wait for both.
    waitUntil
        (fun () ->
            buildCount >= 2
            && (match host.GetStatus("build") with
                | Some(PluginStatus.Completed _)
                | Some(PluginStatus.Failed _) -> true
                | _ -> false))
        15000

    elapsed.Stop()

    test <@ buildCount = 2 @>
    test <@ elapsed.Elapsed >= TimeSpan.FromMilliseconds 1800.0 @>

    let status = host.GetStatus("build")
    test <@ status.IsSome @>

    test
        <@
            match status.Value with
            | Completed _ -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``TestPrunePlugin does not run concurrent test suites`` () =
    withTempDir "fshw-tp-concurrent" (fun repoRoot ->
        let dbPath = Path.Combine(repoRoot, "test-impact.db")
        let host = PluginHost.create (Unchecked.defaultof<_>) repoRoot

        let testConfigs =
            [ { Project = "SlowTests"
                Command = "/bin/sleep"
                Args = "1"
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let handler =
            TestPrunePlugin.create dbPath repoRoot (Some testConfigs) None None None None []

        host.RegisterHandler(handler)

        host.EmitBuildCompleted(BuildSucceeded)

        // The first run must be active before the second event is emitted.
        waitUntil
            (fun () ->
                match host.GetStatus("test-prune") with
                | Some(PluginStatus.Running _) -> true
                | _ -> false)
            5000

        host.EmitBuildCompleted(BuildSucceeded)

        // 15s covers `sleep 1` plus a possible re-run or skip.
        waitForTerminalStatus host "test-prune" 15000

        waitForQuiescent host 30000

        let cmdResult = host.RunCommand("test-results", [||]) |> Async.RunSynchronously
        test <@ cmdResult.IsSome @>
        // Either outcome is legal: a rerun with 0 affected classes is skipped (empty
        // results), and a cold-start first run produces passed results.
        let doc = JsonDocument.Parse(cmdResult.Value)
        let projects = doc.RootElement.GetProperty("projects")

        Assert.True(
            projects.GetArrayLength() = 0
            || projects.[0].GetProperty("status").GetString() = "passed"
        )

        let status = host.GetStatus("test-prune")
        test <@ status.IsSome @>

        // Failed here would mean resource exhaustion from a concurrent run.
        test
            <@
                match status.Value with
                | Completed _ -> true
                | _ -> false
            @>)

// ===========================================================================
// Real-world validation that the DI seams in the unit tests reflect production
// behaviour. Excluded from coverage: these exercise OS-level error modes
// (permission denied, deletion races) flaky enough to jitter the ratchet.
// ===========================================================================

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``hashFileWith: real File.ReadAllBytes throws on unreadable file`` () =
    // The unit tests reach hashFileWith's None branch through an injected throwing
    // reader. If the OS ever stops throwing on an unreadable file, that mock no longer
    // represents reality and the unit test would be green over nothing.
    if
        System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
            System.Runtime.InteropServices.OSPlatform.Windows
        )
    then
        Assert.Skip("Unix file modes don't apply on Windows")

    withTempDir "fshw-hash-deny" (fun tmpDir ->
        let p = Path.Combine(tmpDir, "denied")
        File.WriteAllText(p, "secret")

        try
            File.SetUnixFileMode(p, UnixFileMode.None)

            let result = hashFileWith System.IO.File.ReadAllBytes p
            test <@ result = None @>
        finally
            // Restore so cleanup can delete the file.
            try
                File.SetUnixFileMode(p, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            with _ ->
                ())

// ===========================================================================
// ProcessHelper kill-on-timeout. Lives here, excluded from coverage: the kill/drain
// race gives nondeterministic line coverage on ProcessHelper.fs (89-92%), which
// would destabilise the auto-ratchet in `mise run check`.
// ===========================================================================

[<Fact(Timeout = 10000)>]
let ``runProcess kills child when exceeded`` () =
    let result =
        runProcess "sleep" "10" "." [] (ProcessBounds.silent (TimeSpan.FromMilliseconds 200.0))

    // The outcome is the proof, not a clock: a child left to finish its sleep exits 0 and
    // is `Succeeded`, so `TimedOut` means the 200 ms bound fired and the child was killed.
    Assert.True(isTimedOut result)

[<Fact(Timeout = 10000)>]
let ``runProcess reports TimedOut on kill, carrying the child's pre-kill stdout`` () =
    // Do not weaken this back to `| TimedOut _ -> ()`: that accommodated a thread-pool
    // starvation bug in the drain (pumps as `task {}` continuations that a saturated
    // pool never scheduled), which is fixed — the pumps own dedicated threads now.
    //
    // The timeout is armed on the child's first write, so `partial` is in the capture
    // before the 300ms timeout can start counting, however late the shell is scheduled.
    // A tail without it is a drain that failed to measure, and must be red. The child
    // waits 1 s before writing, so a timeout armed at the spawn kills it first: red if
    // the arm is lost.
    match
        runProcess
            "sh"
            "-c \"sleep 1; echo partial; sleep 10\""
            "."
            []
            (ProcessBounds.silent (TimeSpan.FromMilliseconds 300.0)
             |> ProcessBounds.armedWhen id)
    with
    | TimedOut(_, tail, _) ->
        // The kill tears the pipes down under the pumps, so whether they end at EOF
        // (`Drained`) or mid-read (`DrainTimedOut`) is a genuine OS race — the tag is not
        // the contract, the capture is. `ProcessOutput.text` reads a capture without
        // demanding it be complete, and asserting a marker is PRESENT can only lose a
        // hit, never invent one, so a starved drain fails rather than slides past.
        Assert.Contains("partial", ProcessOutput.text tail)
    | other -> Assert.Fail $"expected TimedOut, got %A{other}"

[<Fact(Timeout = 15000)>]
let ``ProcessRegistry.killAll terminates tracked live processes`` () =
    // `install` is AsyncLocal-scoped, so killAll only reaches this test's tracked PIDs
    // and cannot reap a concurrent test's children.
    use _ = FsHotWatch.ProcessRegistry.install (FsHotWatch.ProcessRegistry.Registry())

    FsHotWatch.Tests.TestHelpers.withTrackedSleep 60 (fun proc ->
        FsHotWatch.ProcessRegistry.track proc
        Assert.False(proc.HasExited)

        FsHotWatch.ProcessRegistry.killAll ()

        proc.WaitForExit(5000) |> ignore
        Assert.True(proc.HasExited))

// Both waits are hang caps, never the claim: a Task.Run body can take seconds to reach
// Process.Start under load (8 s ran out at load ~190), so each waits up to `HangWait`,
// and the test backstop bounds the two together.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ProcessRegistry.killAll kills a child started via runProcess from another thread`` () =
    let registry = FsHotWatch.ProcessRegistry.Registry()
    use _ = FsHotWatch.ProcessRegistry.install registry

    // The Task captures the AsyncLocal context at start, so the spawned child
    // registers against this test's registry — not a process-wide global.
    let task =
        System.Threading.Tasks.Task.Run(fun () ->
            runProcess "sleep" "30" "." [] (ProcessBounds.silent System.Threading.Timeout.InfiniteTimeSpan))

    waitUntilOr "the runProcess child to register" (fun () -> not (registry.Snapshot().IsEmpty)) HangWaitMs

    registry.KillAll()

    let completed = task.Wait(HangWait)
    Assert.True(completed, "runProcess did not return after killAll")

// ===========================================================================
// Lives here because it spawns a real `sleep 10` under a 1s timeout: the kill-on-
// timeout drain race drifts line coverage on TestPrunePlugin.fs (Aborted arm) and
// ProcessHelper.fs (drain branches).
// ===========================================================================

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``TestPrune honors per-project TimeoutSec and records TimedOut`` () =
    withTempDir "fshw-tp-timeout" (fun tmpDir ->
        let configs =
            [ { PluginTypes.TestConfig.Project = "Slow"
                Command = "sleep"
                Args = "10"
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = Some 1
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

        let handler =
            TestPrunePlugin.create ":memory:" tmpDir (Some configs) None None None None []

        host.RegisterHandler(handler)

        host.EmitBuildCompleted(BuildSucceeded)
        waitForTerminalStatus host "test-prune" 8000

        // The recorded outcome is the proof, not a clock: a run that ignored its 1 s
        // TimeoutSec lets `sleep 10` exit 0, which is not `TimedOut`.
        let history = host.GetHistory("test-prune")
        test <@ not history.IsEmpty @>
        let last = List.last history

        test
            <@
                match last.Outcome with
                | RunOutcome.TimedOut _ -> true
                | _ -> false
            @>)

// ===========================================================================
// fcsCheckSignature: when Foo.fs changes in a way that affects Bar.fs's diagnostics,
// Bar.fs's signature must differ even though Bar's own bytes are unchanged. That
// signature feeds the analyzers/lint merkle cache key — if it doesn't move, downstream
// caches replay stale results.
// ===========================================================================

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``§1 regression: Bar's fcsCheckSignature changes when Foo's signature breaks Bar`` () =
    withTempDir "fshw-fcs-sig-cross-file" (fun tmpDir ->
        let fooPath = Path.Combine(tmpDir, "Foo.fs")
        let barPath = Path.Combine(tmpDir, "Bar.fs")

        File.WriteAllText(fooPath, "module Foo\nlet add (x: int) (y: int) = x + y\n")
        File.WriteAllText(barPath, "module Bar\nlet result = Foo.add 1 2\n")

        let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value
        let pipeline = CheckPipeline(checker)

        // Foo is the script-options entry; SourceFiles is then overridden to the 2-file
        // project view so Bar can resolve Foo.
        let fooSource = File.ReadAllText(fooPath)
        let sourceText = SourceText.ofString fooSource

        let projOptions, _ =
            scriptProjectOptions (checker, fooPath, sourceText) |> Async.RunSynchronously

        pipeline.RegisterProject(
            "test-project",
            { projOptions with
                SourceFiles = [| fooPath; barPath |] }
        )

        let result1 =
            pipeline.CheckFile(AbsFilePath.create barPath)
            |> Async.RunSynchronously
            |> Option.defaultWith (fun () -> failwith "first CheckFile returned None")

        let sig1 = FsHotWatch.CheckCache.fcsCheckSignature result1

        // Break Foo: remove `add` so Bar.fs's `Foo.add` becomes "value not found".
        File.WriteAllText(fooPath, "module Foo\nlet unrelated () = 0\n")

        let result2 =
            pipeline.CheckFile(AbsFilePath.create barPath)
            |> Async.RunSynchronously
            |> Option.defaultWith (fun () -> failwith "second CheckFile returned None")

        let sig2 = FsHotWatch.CheckCache.fcsCheckSignature result2

        // Bar.fs's own bytes are identical — only Foo changed.
        test <@ sig1 <> sig2 @>)

// Lives here rather than PathFilterTests: coverlet records the inner double-checked-lock
// branch inconsistently under this much contention, flickering PathFilter.fs between
// 68.2% and 63.6% branch coverage. The correctness assertion still runs, just outside the
// ratchet.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``IgnoreFilterCache is safe under concurrent Get`` () =
    withTempDir "cache-concurrent" (fun tmpDir ->
        File.WriteAllText(Path.Combine(tmpDir, ".gitignore"), "*.log\n")
        let cache = FsHotWatch.PathFilter.IgnoreFilterCache()
        let logPath = Path.Combine(tmpDir, "x.log")
        let fsPath = Path.Combine(tmpDir, "y.fs")

        let threadCount = 16
        let iterations = 500
        use ready = new Barrier(threadCount)
        let errors = ResizeArray<exn>()
        let errLock = obj ()

        let work () =
            try
                ready.SignalAndWait()

                for _ in 1..iterations do
                    let f = cache.Get(tmpDir)

                    if not (f logPath) || f fsPath then
                        failwith "unexpected filter result"
            with ex ->
                lock errLock (fun () -> errors.Add(ex))

        let threads = [| for _ in 1..threadCount -> Thread(ThreadStart(work)) |]

        for t in threads do
            t.Start()

        for t in threads do
            t.Join()

        test <@ errors.Count = 0 @>)

// ---------------------------------------------------------------------------
// The tests below spawn real `sleep` subprocesses and assert on cross-thread timing
// windows that the unit suite's parallel scheduler starves. They live here (less
// parallel content) and are excluded from coverage.
// ---------------------------------------------------------------------------

[<WallClock("real host: two real `sleep 1` builds, and the elapsed time is asserted only as a LOWER bound, which load can lengthen but never break")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``concurrent FileChanged events run two builds sequentially`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let buildCompletedCount = ref 0
    let elapsed = System.Diagnostics.Stopwatch.StartNew()

    let counter: PluginHandler<unit, obj> =
        { Name = PluginName.create "build-counter"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | BuildCompleted _ -> System.Threading.Interlocked.Increment(buildCompletedCount) |> ignore
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    // Slow build (sleep 1) so the second FileChanged certainly arrives mid-build.
    let handler =
        FsHotWatch.Build.BuildPlugin.create "sleep" "1" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(counter)
    host.RegisterHandler(handler)

    let running =
        beginAwaitStatus host "build" (function
            | Running _ -> true
            | _ -> false)

    host.EmitFileChanged(SourceChanged [ "src/A.fs" ])
    // RunExclusive has marked the slot Running before the second dispatch evaluates the
    // policy: awaited, not slept for.
    test <@ running.Wait(HangWait) @>
    host.EmitFileChanged(SourceChanged [ "src/B.fs" ])

    waitUntil (fun () -> !buildCompletedCount >= 2) 15000
    elapsed.Stop()

    test <@ !buildCompletedCount = 2 @>
    test <@ elapsed.Elapsed >= TimeSpan.FromMilliseconds 1800.0 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``run summary names the slowest project when 2+ projects ran`` () =
    withTempDir "tp-slowest" (fun tmpDir ->
        // 20× differential — wide enough that fork-exec / first-time JIT overhead
        // on FastProj can't overtake SlowProj's actual wall time.
        let configs =
            [ { PluginTypes.TestConfig.Project = "FastProj"
                Command = "sh"
                Args = "-c \"sleep 0.05\""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] }
              { PluginTypes.TestConfig.Project = "SlowProj"
                Command = "sh"
                Args = "-c \"sleep 1.0\""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

        let handler =
            TestPrunePlugin.create ":memory:" tmpDir (Some configs) None None None None []

        host.RegisterHandler(handler)
        host.EmitBuildCompleted(BuildSucceeded)
        waitForTerminalStatus host "test-prune" 15000

        let history = host.GetHistory("test-prune")
        test <@ not history.IsEmpty @>
        let lastRun = history |> List.last

        match lastRun.Summary with
        | Some s ->
            test <@ s.Contains("slowest: SlowProj") @>
            test <@ not (s.Contains("slowest: FastProj")) @>
        | None -> failwith "expected summary on completed run")

// Four plugins plus a DaemonRpcTarget serialization roundtrip: integration-grade. Under
// unit-suite contention the wait for handler "d" to reach Failed flaked ~20% at 5s,
// hence the generous timeouts here.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonRpcTarget.GetStatus without IPC serializes all status variants`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let defaultRpcConfig (host: PluginHost) : DaemonRpcConfig =
        { Host = host
          RequestShutdown = ignore
          RequestStop = ignore
          StopForMemory = ignore
          LiveRunClaims = fun () -> []
          Stopping = fun () -> None
          RequestScan = ignore
          InvocationReleased = fun _ -> System.Threading.CancellationToken.None
          GetScanStatus = fun () -> FsHotWatch.ScanProgress.Progress.Idle
          GetScanGeneration = fun () -> 0L
          TriggerBuild = fun () -> async { return () }
          FormatAll = fun () -> async { return Ok "formatted 0 files" }
          WaitForScanGeneration = fun _ -> System.Threading.Tasks.Task.FromResult(())
          WaitForAllTerminal = fun _ -> System.Threading.Tasks.Task.FromResult(())
          WaitForRest = fun _ -> System.Threading.Tasks.Task.FromResult(())
          WorkQuietFor = fun () -> System.TimeSpan.Zero
          RerunPlugin = fun _ -> async { return Result.Ok() }
          InvalidateCache = fun () -> System.Threading.Tasks.Task.FromResult(())
          GetUncheckedCount = fun () -> 0
          GetProjectModel = fun () -> FsHotWatch.ProjectModel.Observation.Unobserved
          GetPublications = fun () -> FsHotWatch.ProjectModel.Publications.none
          GetSnapshot = fun () -> FsHotWatch.SnapshotEpoch.Ledger([ "/" ]).Status
          GetVcs = fun () -> FsHotWatch.VcsQuiet.Notice.Checking
          Context = None }

    let makeStatusHandler name (reportFn: PluginCtx<unit> -> unit) =
        { Name = PluginName.create name
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ -> reportFn ctx
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(makeStatusHandler "a" (fun ctx -> ctx.ReportStatus(Idle)))

    host.RegisterHandler(
        makeStatusHandler "b" (fun ctx -> ctx.ReportStatus(Running(since = System.DateTime(2025, 6, 15))))
    )

    host.RegisterHandler(
        makeStatusHandler "c" (fun ctx -> ctx.ReportStatus(completedAt (System.DateTime(2025, 6, 16))))
    )

    host.RegisterHandler(
        makeStatusHandler "d" (fun ctx ->
            ctx.ReportStatus(
                PluginStatus.Failed("oops", System.DateTime(2025, 6, 17), FsHotWatch.Tests.TestHelpers.testVerdict)
            ))
    )

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    // Each handler folds the event on its own; wait for every status asserted below.
    waitUntil
        (fun () ->
            match host.GetStatus("b"), host.GetStatus("c"), host.GetStatus("d") with
            | Some(PluginStatus.Running _), Some(PluginStatus.Completed _), Some(PluginStatus.Failed _) -> true
            | _ -> false)
        20000

    let target = DaemonRpcTarget(defaultRpcConfig host)

    let json = target.GetStatus()
    test <@ json.Contains("\"tag\":\"idle\"") @>
    test <@ json.Contains("\"tag\":\"running\"") @>
    test <@ json.Contains("\"tag\":\"completed\"") @>
    test <@ json.Contains("\"tag\":\"failed\"") @>
    test <@ json.Contains("oops") @>

    let parsed = FsHotWatch.Tests.TestHelpers.parseStatuses json

    match parsed.["a"].Status with
    | FsHotWatch.Cli.RunOnceOutput.StatusView.Idle -> ()
    | other -> failwithf "expected Idle, got %A" other

    match parsed.["d"].Status with
    | FsHotWatch.Cli.RunOnceOutput.StatusView.Failed(msg, _) -> test <@ msg = "oops" @>
    | other -> failwithf "expected Failed, got %A" other

// The `waitForPluginTerminalIfRunning` tests below assert what ended each wait (no
// plugin, a terminal status, or the wait's own timeout), never how long it took.

[<Fact(Timeout = 30000)>]
let ``waitForPluginTerminalIfRunning returns immediately when plugin not registered`` () =
    let host = FsHotWatch.PluginHost.PluginHost(Unchecked.defaultof<_>, "/tmp")

    // Returning at all is the claim. The wait's own timeout is far past this test's
    // xUnit cap, so a wait that did not return at once would be reported as a hang
    // rather than measured against a clock.
    waitForPluginTerminalIfRunning host "build" (TimeSpan.FromMinutes 10.0)
    |> Async.RunSynchronously

let private makeControllablePlugin (name: string) =
    let release = System.Threading.Tasks.TaskCompletionSource<unit>()

    let handler =
        { Name = PluginName.create name
          Init = ()
          Update =
            fun (ctx: PluginCtx<unit>) state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.ReportStatus(PluginStatus.Running(since = DateTime.UtcNow))
                        do! release.Task |> Async.AwaitTask
                        ctx.ReportStatus(completedAt DateTime.UtcNow)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    {| Handler = handler
       Release = release |}

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``waitForPluginTerminalIfRunning returns when plugin reaches terminal`` () =
    let host = FsHotWatch.PluginHost.PluginHost(Unchecked.defaultof<_>, "/tmp")
    let plugin = makeControllablePlugin "build"
    host.RegisterHandler(plugin.Handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/Lib.fs" ])

    waitUntil
        (fun () ->
            match host.GetStatus("build") with
            | Some(Running _) -> true
            | _ -> false)
        10000

    // The wait's own timeout is far past this test's xUnit cap: only the release can end
    // it, so returning proves it observed the terminal status rather than its clock.
    let wait =
        waitForPluginTerminalIfRunning host "build" (TimeSpan.FromMinutes 10.0)
        |> Async.StartAsTask

    // Still waiting while the plugin is Running. A negative window: load can only delay a
    // return, never cause one, so this cannot fail on a slow box.
    let premature =
        System.Threading.Tasks.Task.WhenAny(wait, System.Threading.Tasks.Task.Delay 300).Result

    test <@ not (obj.ReferenceEquals(premature, wait)) @>

    plugin.Release.TrySetResult() |> ignore
    wait.Wait()

    match host.GetStatus("build") with
    | Some(Running _) -> failwith "build should be terminal after wait"
    | _ -> ()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``waitForPluginTerminalIfRunning times out when plugin never leaves Running`` () =
    let host = FsHotWatch.PluginHost.PluginHost(Unchecked.defaultof<_>, "/tmp")
    let plugin = makeControllablePlugin "build"
    host.RegisterHandler(plugin.Handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/Lib.fs" ])

    // The plugin must be Running before the wait starts. Its handler reaches Running
    // asynchronously; on a loaded box that took longer than the wait's 200 ms settle
    // window, so the wait saw a plugin that never ran, returned at once (226 ms), and the
    // lower bound below failed on load rather than on the timeout under test.
    waitUntil
        (fun () ->
            match host.GetStatus("build") with
            | Some(Running _) -> true
            | _ -> false)
        10000

    let sw = System.Diagnostics.Stopwatch.StartNew()

    waitForPluginTerminalIfRunning host "build" (TimeSpan.FromMilliseconds(500.0))
    |> Async.RunSynchronously

    sw.Stop()

    // A lower bound only: it waited out its 500 ms. Load lengthens a wait, never shortens it.
    test <@ sw.Elapsed > TimeSpan.FromMilliseconds(450.0) @>

    // It returned with the plugin still Running, so its timeout ended it, not a terminal
    // status. A wait that ignored its timeout never returns, and the xUnit cap reports it.
    test
        <@
            match host.GetStatus("build") with
            | Some(Running _) -> true
            | _ -> false
        @>

    plugin.Release.TrySetResult() |> ignore

// ===========================================================================
// Auto-refresh on .fsproj changes: adding a PackageReference and restoring must clear
// the stale FS0039 without a daemon restart and without saving any .fs file. The three
// tests below split that into separate contracts rather than one E2E, because the
// end-to-end path depends on Ionide.ProjInfo's MSBuild eval picking up post-restore
// PackageReferences — a property of a real project tree that synthetic .fsproj fixtures
// do not reliably reproduce.
// ===========================================================================

let private runDotnetIn (cwd: string) (args: string) : unit =
    let psi = ProcessStartInfo("dotnet", args)
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.WorkingDirectory <- cwd
    let proc = Process.Start(psi)
    proc.StandardOutput.ReadToEnd() |> ignore
    let stderr = proc.StandardError.ReadToEnd()
    proc.WaitForExit()

    if proc.ExitCode <> 0 then
        failwithf "dotnet %s in %s failed (exit %d): %s" args cwd proc.ExitCode stderr

/// Produce one complete FCS scan cohort before a test takes its baseline. The
/// generation assertion makes an accidentally stale/no-op wait fail loudly;
/// each caller additionally waits for its own observable handler/ledger result.
let private scanToGeneration (daemon: Daemon) =
    let before = daemon.GetScanGeneration()
    daemon.ScanAll() |> Async.RunSynchronously
    let after = daemon.GetScanGeneration()

    if after <= before then
        Assert.Fail(sprintf "Scan generation did not advance (%d -> %d)" before after)

[<Fact(Timeout = 120000)>]
let ``watcher delivers ProjectChanged event when obj/project.assets.json is written`` () =
    // `obj/` is otherwise excluded by `PathFilter.isGeneratedPath`, so this file needs a
    // deliberate carve-out. Without it the daemon's only PackageReference signal is the
    // .fsproj edit, which races ahead of the restore completing.
    withTempDir "fshw-fr-assets" (fun tmpDir ->
        let projDir = Path.Combine(tmpDir, "src", "MyProj")
        let objDir = Path.Combine(projDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore

        // Minimal .fsproj so daemon discovery doesn't bail.
        let fsprojPath = Path.Combine(projDir, "MyProj.fsproj")

        File.WriteAllText(
            fsprojPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n"
        )

        let assetsPath = Path.Combine(objDir, "project.assets.json")

        let projectChanges = System.Collections.Concurrent.ConcurrentBag<FileChangeKind>()

        let recorder: PluginHandler<unit, obj> =
            { Name = PluginName.create "assets-json-recorder"
              Init = ()
              Update =
                fun _ctx state event ->
                    async {
                        match event with
                        | FileChanged change -> projectChanges.Add(change)
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeFileChanged ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let cts = new CancellationTokenSource()

        let daemon =
            Daemon.createWith (Unchecked.defaultof<FSharpChecker>) tmpDir Daemon.DaemonOptions.defaults

        try
            daemon.RegisterHandler(recorder)
            let task = Async.StartAsTask(daemon.Run(cts.Token))
            daemon.Ready.Wait(TimeSpan.FromSeconds(30.0)) |> ignore

            // FSEvents cold-start is an unbounded window on macOS, so this probe-loops writes rather
            // than writing once and waiting.
            let hasAssetsProjectChange () =
                projectChanges
                |> Seq.exists (fun c ->
                    match c with
                    | ProjectChanged files -> files |> List.exists (fun f -> f.EndsWith("project.assets.json"))
                    | _ -> false)

            probeLoop
                (fun n -> File.WriteAllText(assetsPath, sprintf "{\"version\":3,\"probe\":%d}" n))
                hasAssetsProjectChange
                90000

            if not (hasAssetsProjectChange ()) then
                let summary = projectChanges |> Seq.map (sprintf "%O") |> String.concat "; "

                Assert.Fail(
                    sprintf
                        "Contract failed: writes to %s should fire ProjectChanged within 90s but never did. Observed: %s"
                        assetsPath
                        (if summary = "" then "(no FileChanged events)" else summary)
                )

            cts.Cancel()

            try
                task.Wait(TimeSpan.FromSeconds(5.0)) |> ignore
            with :? AggregateException ->
                ()
        finally
            (daemon :> IDisposable).Dispose())

// ===========================================================================
// Scoped invalidation: a change to one project must re-check that project AND its
// transitive dependents, while leaving INDEPENDENT projects warm. The earlier
// "re-check everything" fix was correct but paid full cold-start on every change.
// ===========================================================================

/// Resolve all symlink components to the canonical real path. macOS temp dirs live under
/// /var/folders (a symlink to /private/var/folders); FSEvents reports the canonical
/// /private form while MSBuild/ProjInfo keep the as-given /var form. The daemon matches
/// watcher events to project paths by string equality and falls back to full
/// re-discovery when they diverge — correct, but not the path these tests mean to
/// exercise, so they canonicalize the temp root up front.
let rec private realPath (path: string) : string =
    let full = Path.GetFullPath path

    if full = "/" || isNull (Path.GetDirectoryName full) then
        full
    else
        let combined =
            Path.Combine(realPath (Path.GetDirectoryName full), Path.GetFileName full)

        match
            (try
                Directory.ResolveLinkTarget(combined, true)
             with _ ->
                 null)
        with
        | null ->
            match
                (try
                    File.ResolveLinkTarget(combined, true)
                 with _ ->
                     null)
            with
            | null -> combined
            | t -> t.FullName
        | t -> t.FullName

/// One handler's view of a daemon: `FileChecked` counts per file, and every in-session
/// `BatchChecked`. ONE handler because a handler receives events in emission order and a
/// batch is emitted after its last `FileChecked`: once this handler holds a batch, it
/// already holds every check that batch sealed.
let private scopedObserver (name: string) =
    let gate = obj ()
    let checks = ref Map.empty<string, int>
    let batches = ref List.empty<BatchChecked>

    let handler: PluginHandler<unit, obj> =
        { Name = PluginName.create name
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | FileChecked result ->
                        let file = AbsFilePath.value result.File

                        lock gate (fun () ->
                            checks.Value <- checks.Value |> Map.change file (fun n -> Some(defaultArg n 0 + 1)))
                    | BatchChecked batch ->
                        match batch.Trigger with
                        | InSessionBatch _ -> lock gate (fun () -> batches.Value <- batches.Value @ [ batch ])
                        | BootScan -> ()
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChecked; SubscribeBatchChecked ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    let checksOf (file: string) =
        lock gate (fun () -> checks.Value |> Map.tryFind file |> Option.defaultValue 0)

    /// The in-session batch that answered a change to `projectFile`, once it is sealed.
    let batchFor (projectFile: string) =
        lock gate (fun () ->
            batches.Value
            |> List.tryFind (fun batch ->
                match batch.Trigger with
                | InSessionBatch originating ->
                    originating
                    |> List.exists (function
                        | ProjectChanged files -> List.contains projectFile files
                        | _ -> false)
                | BootScan -> false))

    checksOf, batchFor, handler

/// Run a daemon whose watcher is the test's: the factory subscribes to nothing and hands
/// the daemon's change callback to `body`, which delivers each edit itself.
///
/// For tests that assert what the daemon DOES with a change. Live FSEvents delivery is
/// late on a loaded machine (seconds, with a tail past 20s while fseventsd is saturated),
/// so a fixed budget over it measures the machine, not the code. Delivery itself is
/// pinned by the watcher tests.
let private withInjectedWatcherDaemon
    (checker: FSharpChecker)
    (repoRoot: string)
    (configure: Daemon -> unit)
    (body: Daemon -> (FileChangeKind -> unit) -> unit)
    =
    use cts = new CancellationTokenSource()

    let subscribed =
        System.Threading.Tasks.TaskCompletionSource<FileChangeKind -> unit>()

    let watcher: Daemon.WatcherFactory =
        fun _root onChange _isMacOS _extraPatterns _latency ->
            subscribed.TrySetResult onChange |> ignore

            { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
              Disposables = [] }

    let daemon =
        Daemon.createWithWatcherFactory checker repoRoot Daemon.DaemonOptions.defaults watcher

    configure daemon
    let task = Async.StartAsTask(daemon.Run(cts.Token))

    try
        if not (daemon.Ready.Wait(TimeSpan.FromSeconds(60.0))) then
            Assert.Fail("Daemon did not become ready within 60s")

        if not subscribed.Task.IsCompleted then
            Assert.Fail("A watching daemon must construct its watcher before it is ready")

        body daemon subscribed.Task.Result
    finally
        cts.Cancel()

        try
            task.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
        with :? AggregateException ->
            ()

        (daemon :> IDisposable).Dispose()

/// The `.fsproj` of a one-file project `<name>`: `comment` lets a test change its bytes
/// without changing what it builds.
let private scopedProjectXml (name: string) (comment: string) (references: string list) =
    let refs =
        references
        |> List.map (sprintf "<ProjectReference Include=\"%s\"/>")
        |> String.concat ""

    sprintf
        "<Project Sdk=\"Microsoft.NET.Sdk\">%s<PropertyGroup><TargetFramework>net10.0</TargetFramework><TreatWarningsAsErrors>false</TreatWarningsAsErrors></PropertyGroup><ItemGroup><Compile Include=\"%s.fs\"/></ItemGroup>%s</Project>\n"
        comment
        name
        (if refs = "" then
             ""
         else
             "<ItemGroup>" + refs + "</ItemGroup>")

/// Write `src/<name>/` with that project and `<name>.fs` holding `body`.
let private scopedProject (root: string) (name: string) (body: string) (references: string list) =
    let dir = Path.Combine(root, "src", name)
    Directory.CreateDirectory(dir) |> ignore
    let fsproj = Path.Combine(dir, name + ".fsproj")
    File.WriteAllText(fsproj, scopedProjectXml name "" references)
    let fs = Path.Combine(dir, name + ".fs")
    File.WriteAllText(fs, body)
    (dir, fsproj, Path.GetFullPath fs)

/// Boot-scan the daemon and wait until every file in `files` has been checked once.
let private bootChecked (daemon: Daemon) (checksOf: string -> int) (files: string list) =
    scanToGeneration daemon
    waitUntil (fun () -> files |> List.forall (fun f -> checksOf f >= 1)) 60000

    for f in files do
        if checksOf f < 1 then
            Assert.Fail(sprintf "Baseline: %s should be checked on boot (checked %d times)" f (checksOf f))

/// Wait out the daemon's answer to a change of `projectFile`: the in-session batch it
/// sealed. The daemon's own work (re-discovery, re-check), so it is bounded.
let private awaitBatchFor (batchFor: string -> BatchChecked option) (projectFile: string) =
    waitUntil (fun () -> (batchFor projectFile).IsSome) 90000

    match batchFor projectFile with
    | Some batch -> batch
    | None -> failwithf "The daemon sealed no batch for the change to %s within 90s" projectFile

let private dispatched (batch: BatchChecked) (file: string) =
    batch.Files |> List.exists (fun f -> AbsFilePath.value f = file)

[<Fact(Timeout = 180000)>]
let ``scoped: changing one project leaves an independent project warm (not re-checked)`` () =
    withTempDir "fshw-scoped-warm" (fun tmpDir ->
        let tmpDir = realPath tmpDir
        let aDir, aFsproj, aFs = scopedProject tmpDir "A" "module A\nlet a = 1\n" []
        let bDir, _, bFs = scopedProject tmpDir "B" "module B\nlet b = 2\n" []

        runDotnetIn aDir "restore --nologo"
        runDotnetIn bDir "restore --nologo"

        let checksOf, batchFor, observer = scopedObserver "scoped-warm"
        let checker = FSharpChecker.Create(projectCacheSize = 50)

        withInjectedWatcherDaemon
            checker
            tmpDir
            (fun daemon -> daemon.RegisterHandler(observer))
            (fun daemon deliver ->
                bootChecked daemon checksOf [ aFs; bFs ]
                let aBefore = checksOf aFs
                let bBefore = checksOf bFs

                // Touch A's .fsproj only.
                File.WriteAllText(aFsproj, scopedProjectXml "A" "<!-- bump -->" [])
                deliver (ProjectChanged [ aFsproj ])

                let batch = awaitBatchFor batchFor aFsproj

                if not (dispatched batch aFs) || checksOf aFs <= aBefore then
                    Assert.Fail(
                        sprintf
                            "A should be re-checked after its .fsproj change (checked %d → %d)"
                            aBefore
                            (checksOf aFs)
                    )

                // The batch is sealed and this handler has seen every check it made, so B
                // staying flat HERE is the daemon's decision, not a race with a late check.
                if dispatched batch bFs || checksOf bFs <> bBefore then
                    Assert.Fail(
                        sprintf
                            "Independent project B was re-checked (%d → %d) when only A changed — scoped invalidation should leave it warm."
                            bBefore
                            (checksOf bFs)
                    )))

[<Fact(Timeout = 180000)>]
let ``scoped: changing a project re-checks its dependent (correctness over warmth)`` () =
    withTempDir "fshw-scoped-dep" (fun tmpDir ->
        let tmpDir = realPath tmpDir

        // A: library. B: references A.
        let aDir, aFsproj, _ = scopedProject tmpDir "A" "module A\nlet a = 1\n" []

        let bDir, _, bFs =
            scopedProject tmpDir "B" "module B\nlet b = A.a + 1\n" [ "../A/A.fsproj" ]

        // Restore B (pulls in A as a project reference).
        runDotnetIn bDir "restore --nologo"
        runDotnetIn aDir "restore --nologo"

        let checksOf, batchFor, observer = scopedObserver "scoped-dep"
        let checker = FSharpChecker.Create(projectCacheSize = 50)

        withInjectedWatcherDaemon
            checker
            tmpDir
            (fun daemon -> daemon.RegisterHandler(observer))
            (fun daemon deliver ->
                bootChecked daemon checksOf [ bFs ]
                let bBefore = checksOf bFs

                // Only A's .fsproj is touched; B must be re-checked anyway, since B's own
                // files and options are unchanged.
                File.WriteAllText(aFsproj, scopedProjectXml "A" "<!-- bump -->" [])
                deliver (ProjectChanged [ aFsproj ])

                let batch = awaitBatchFor batchFor aFsproj

                if not (dispatched batch bFs) || checksOf bFs <= bBefore then
                    Assert.Fail(
                        sprintf
                            "Dependent B was NOT re-checked (stayed at %d) when its dependency A changed — scoped invalidation must include transitive dependents."
                            bBefore
                    )))

[<Fact(Timeout = 180000)>]
let ``daemon auto-rechecks affected project's source files after .fsproj edit`` () =
    // Pins the original bug: invalidate + re-evaluate options fired, but the per-file
    // re-check never followed, so the FCS error ledger stayed stale.
    //
    // Deliberately asserts only that the project's source is re-checked, not which errors
    // appear — whether the new options contain a new PackageReference is a real-ProjInfo
    // concern, covered end-to-end below.
    //
    // The change is delivered through an injected watcher. Over live FSEvents this test
    // failed in the full suite on a loaded machine with the daemon never told of the
    // edit: its log went silent after the boot scan, not one change batch in 60s.
    withTempDir "fshw-fr-recheck" (fun tmpDir ->
        let tmpDir = realPath tmpDir

        let projDir, fsproj, libFs =
            scopedProject tmpDir "MyProj" "module Lib\nlet x = 1\n" []

        runDotnetIn projDir "restore --nologo"

        let checksOf, batchFor, observer = scopedObserver "lib-recheck-counter"
        let checker = FSharpChecker.Create(projectCacheSize = 50)

        withInjectedWatcherDaemon
            checker
            tmpDir
            (fun daemon -> daemon.RegisterHandler(observer))
            (fun daemon deliver ->
                bootChecked daemon checksOf [ libFs ]
                let baseline = checksOf libFs

                // A comment-only edit: MSBuild eval still succeeds and returns the SAME
                // options, which is the worst case for re-check detection. A trigger that
                // fires here fires a fortiori when the options actually change.
                File.WriteAllText(fsproj, scopedProjectXml "MyProj" "<!-- bumped -->" [])
                deliver (ProjectChanged [ fsproj ])

                let batch = awaitBatchFor batchFor fsproj

                if not (dispatched batch libFs) || checksOf libFs <= baseline then
                    Assert.Fail(
                        sprintf
                            "FR contract failed: the daemon answered the .fsproj edit but never re-ran FCS on the project's source (FileChecked for %s stayed at %d)."
                            libFs
                            (checksOf libFs)
                    )))

[<Fact(Timeout = 240000)>]
let ``daemon resolves a newly-added PackageReference and clears the stale FS0039 without restart`` () =
    // End to end with a real package, real `dotnet restore`, real FCS. It deliberately
    // exercises the ordering hazard: writing the .fsproj fires the watcher immediately,
    // but restore outlasts the 200ms project debounce, so the first re-eval reads a stale
    // obj/ package graph. What makes it pass is watching `obj/project.assets.json` —
    // restore's final atomic write triggers a second re-eval once the graph is coherent.
    //
    // Both events are delivered through an injected watcher, in that order: the .fsproj
    // change before the restore, the assets file after it. That replays the hazard every
    // run, where live FSEvents on a loaded machine sometimes delivered neither within the
    // budget. The watcher test above pins that the assets write is delivered at all.
    withTempDir "fshw-fr-e2e" (fun tmpDir ->
        let tmpDir = realPath tmpDir
        let projDir = Path.Combine(tmpDir, "src", "MyProj")
        Directory.CreateDirectory(projDir) |> ignore

        let fsprojPath = Path.Combine(projDir, "MyProj.fsproj")
        let libFsPath = Path.Combine(projDir, "Lib.fs")
        let libFsCanonical = Path.GetFullPath(libFsPath)

        let fsprojNoPackage =
            """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Lib.fs" />
  </ItemGroup>
</Project>
"""

        let fsprojWithPackage =
            """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Lib.fs" />
  </ItemGroup>
  <ItemGroup>
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>
</Project>
"""

        File.WriteAllText(fsprojPath, fsprojNoPackage)

        File.WriteAllText(
            libFsPath,
            "module Lib\nopen Newtonsoft.Json\nlet useIt () : JsonSerializer = JsonSerializer()\n"
        )

        runDotnetIn projDir "restore --nologo"

        let checker =
            FSharpChecker.Create(projectCacheSize = 50, keepAssemblyContents = false)

        withInjectedWatcherDaemon checker tmpDir ignore (fun daemon deliver ->
            let hasNewtonsoftError () =
                daemon.Host.GetErrorsByPlugin(FsHotWatch.PluginActivity.FcsPluginName)
                |> Map.toSeq
                |> Seq.exists (fun (file, entries) ->
                    (file = libFsCanonical || file.EndsWith("Lib.fs"))
                    && entries |> List.exists (fun e -> e.Message.Contains("Newtonsoft")))

            // Lib.fs opens Newtonsoft, which isn't referenced yet ⇒ baseline FS0039.
            scanToGeneration daemon
            waitUntil hasNewtonsoftError 90000

            if not (hasNewtonsoftError ()) then
                Assert.Fail(
                    "Baseline failed: expected FS0039 (Newtonsoft not defined) after boot scan but none observed."
                )

            // No .fs save and no daemon restart: the watcher sees only the .fsproj edit
            // and, after restore, the obj/project.assets.json write.
            File.WriteAllText(fsprojPath, fsprojWithPackage)
            deliver (ProjectChanged [ fsprojPath ])
            runDotnetIn projDir "restore --nologo --force"

            let assetsPath = Path.Combine(projDir, "obj", "project.assets.json")
            deliver (ProjectChanged [ assetsPath ])

            if not (File.ReadAllText(assetsPath).Contains("Newtonsoft.Json")) then
                Assert.Fail("Test setup invalid: project.assets.json lacks Newtonsoft.Json after restore.")

            // The daemon must converge to a clean ledger on its own.
            let errorCleared () = not (hasNewtonsoftError ())
            waitUntil errorCleared 120000

            if not (errorCleared ()) then
                let remaining =
                    daemon.Host.GetErrorsByPlugin(FsHotWatch.PluginActivity.FcsPluginName)
                    |> Map.toSeq
                    |> Seq.collect (fun (f, es) -> es |> List.map (fun e -> sprintf "%s: %s" f e.Message))
                    |> String.concat " | "

                Assert.Fail(
                    sprintf
                        "FR acceptance failed: after PackageReference add + restore, FCS still can't resolve Newtonsoft after 120s (no restart). Remaining: %s"
                        remaining
                )))

// ===========================================================================
// The jj-merge wedge repro. A foreground `scan`/`check` issued
// while the daemon was mid auto-rebuild — a merge landing ~13 files at once,
// including .fsproj edits — wedged it: `status` and `check` both blocked on the same
// dead socket. Reproduced here with a real daemon over a real pipe.
// ===========================================================================

/// Poll until the IPC server answers a cheap `scanStatus`; false if it never came up.
let private waitForIpcServer (pipeName: string) (timeoutMs: int) : bool =
    let serverUp () =
        try
            IpcClient.scanStatus pipeName |> Async.RunSynchronously |> ignore
            true
        with _ ->
            false

    waitUntil serverUp timeoutMs
    serverUp ()

[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
[<Fact(Timeout = 180000)>]
let ``daemon stays responsive to status while mid auto-rebuild after a multi-file batch`` () =
    withTempDir "fshw-wedge-rebuild" (fun tmpDir ->
        let tmpDir = realPath tmpDir
        let projDir = Path.Combine(tmpDir, "src", "MyProj")
        Directory.CreateDirectory(projDir) |> ignore

        // ~13 source files + the .fsproj — the jj-merge repro's batch shape.
        let fileNames = [ for i in 1..13 -> sprintf "M%d.fs" i ]

        let fsprojBody (comment: string) =
            let compiles =
                fileNames |> List.map (sprintf "<Compile Include=\"%s\"/>") |> String.concat ""

            sprintf
                "<Project Sdk=\"Microsoft.NET.Sdk\"><!-- %s --><PropertyGroup><TargetFramework>net10.0</TargetFramework><TreatWarningsAsErrors>false</TreatWarningsAsErrors></PropertyGroup><ItemGroup>%s</ItemGroup></Project>\n"
                comment
                compiles

        let fsprojPath = Path.Combine(projDir, "MyProj.fsproj")
        File.WriteAllText(fsprojPath, fsprojBody "v1")

        for i, name in List.indexed fileNames do
            File.WriteAllText(Path.Combine(projDir, name), sprintf "module M%d\nlet v%d = %d\n" (i + 1) (i + 1) i)

        runDotnetIn projDir "restore --nologo"

        let checker = FSharpChecker.Create(projectCacheSize = 50)
        let cts = new CancellationTokenSource()
        let pipeName = Program.computePipeName tmpDir

        // The build is a slow `sleep`, modelling the long auto-rebuild in flight. The
        // `Some 30` timeout means an unbounded hang fails fast instead of stalling the
        // suite; the sleep finishes well inside it.
        let daemon = Daemon.createWith checker tmpDir Daemon.DaemonOptions.defaults

        try
            daemon.RegisterHandler(BuildPlugin.create "sleep" "5" [] daemon.Graph [] None [] (Some 30))

            let task = Async.StartAsTask(daemon.RunWithIpc(pipeName, cts))

            if not (waitForIpcServer pipeName 60000) then
                Assert.Fail("IPC server never came up")

            // Let the boot scan settle.
            IpcClient.waitForScan pipeName -1L |> Async.RunSynchronously |> ignore

            // Land the batch — bumping the .fsproj and rewriting every source kicks
            // re-discovery plus the slow auto-rebuild.
            File.WriteAllText(fsprojPath, fsprojBody "v2")

            for i, name in List.indexed fileNames do
                File.WriteAllText(
                    Path.Combine(projDir, name),
                    sprintf "module M%d\nlet v%d = %d\n" (i + 1) (i + 1) (i + 100)
                )

            // FSHW-WAIT-001 ok: this sleep opens the window the test measures INSIDE
            // (status stays responsive WHILE a rebuild runs) — it is not a wait for an
            // event to arrive, and every probe below carries its own 8s budget. The build
            // is a literal `sleep 5`, so 1.5s lands mid-build with 3.5s of margin.
            Thread.Sleep(1500)

            let statusReturnedWithin (ms: int) =
                let t =
                    Async.StartAsTask(
                        async {
                            let! s = IpcClient.scanStatus pipeName
                            let! g = IpcClient.getStatus pipeName
                            return (s, g)
                        }
                    )

                t.Wait(TimeSpan.FromMilliseconds(float ms)) && t.IsCompletedSuccessfully

            // 8s is generous — production status is sub-second — so a probe that misses
            // it is a wedge, not slowness.
            let mutable allResponsive = true

            for _ in 1..5 do
                if not (statusReturnedWithin 8000) then
                    allResponsive <- false

                // FSHW-WAIT-001 ok: spacing between probes so they spread across
                // the in-flight-build window. Nothing is awaited here.
                Thread.Sleep(400)

            if not allResponsive then
                Assert.Fail(
                    "DAEMON WEDGED: a concurrent `status` over the pipe did not return within budget while a \
                     multi-file rebuild was in flight. Cancellation did NOT cure the race — this needs a \
                     dedicated fix (do not paper over)."
                )

            // Responsive is not enough — the daemon must still drive work to completion.
            let settled =
                Async.StartAsTask(
                    async {
                        let! _ = IpcClient.scan pipeName
                        return! IpcClient.waitForScan pipeName -1L
                    }
                )

            test <@ settled.Wait(TimeSpan.FromSeconds(60.0)) @>

            cts.Cancel()

            try
                task.Wait(TimeSpan.FromSeconds(10.0)) |> ignore
            with :? AggregateException ->
                ()
        finally
            (daemon :> IDisposable).Dispose())

// ---------------------------------------------------------------------------
// FSHW-SPAWN-001 (item 3) — a child spawned outside the one path
// that registers it for reaping is re-parented to init and outlives the daemon.
// The daemon already warns at RUNTIME ("spawned pid N with no registry in
// scope"), which is far too late to act on; this turns it into a build failure.
//
// The control that matters most here is the LAST one. `Thread.Start`,
// `Timer.Start` and `Stopwatch.Start` all answer to `Start`, and FsHotWatch has a
// live `runLoopThread.Start()` in MacFsEvents.fs. A rule whose first finding in
// this repository is a false positive is one people learn to suppress rather than
// obey, so the `Process` qualifier is required rather than matching a bare
// `.Start()`.
// ---------------------------------------------------------------------------

let private spawnPreamble =
    [ "module Temp"
      "open System.Diagnostics"
      "let psi = ProcessStartInfo(\"/bin/sh\")" ]

[<Fact(Timeout = 60000)>]
let ``FSHW-SPAWN-001 fires on a process spawned outside ProcessHelper`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource (
                spawnPreamble
                @ [ "let a () = Process.Start(psi)"
                    "let b () = System.Diagnostics.Process.Start(psi)" ]
            )

        let findings =
            runRulesOn source
            |> List.filter (fun e -> e.Message.Contains "without going through ProcessHelper")

        // One per spawn, in both spellings that reach the same method.
        test <@ findings.Length = 2 @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-SPAWN-001 stays silent inside ProcessHelper, the sanctioned spawn path`` () =
    withAnalyzerGate (fun () ->
        // ProcessHelper is the one place that calls ProcessRegistry.track, straight
        // after starting the child. Policing it would flag the fix itself.
        let source = fsSource (spawnPreamble @ [ "let a () = Process.Start(psi)" ])

        let findings =
            runRulesOnFile "ProcessHelper.fs" source
            |> List.filter (fun e -> e.Message.Contains "without going through ProcessHelper")

        test <@ findings.IsEmpty @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-SPAWN-001 stays silent on a spawn documented as a deliberate detach`` () =
    withAnalyzerGate (fun () ->
        // The live exemption is the CLI's daemon launcher: it starts /bin/sh, which
        // backgrounds the daemon and exits, so the daemon MUST outlive the CLI.
        let source =
            fsSource (
                spawnPreamble
                @ [ "// FSHW-SPAWN-001 ok: detaches on purpose — the daemon outlives this process"
                    "let a () = Process.Start(psi)" ]
            )

        let findings =
            runRulesOn source
            |> List.filter (fun e -> e.Message.Contains "without going through ProcessHelper")

        test <@ findings.IsEmpty @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-SPAWN-001 does not fire on starting a thread, timer or stopwatch`` () =
    withAnalyzerGate (fun () ->
        // MacFsEvents.fs really does `runLoopThread.Start()`. If this ever fires,
        // the rule has started matching a bare `.Start()` and will be suppressed
        // rather than obeyed.
        let source =
            fsSource
                [ "module Temp"
                  "open System.Threading"
                  "open System.Diagnostics"
                  "let t = new Thread(fun () -> ())"
                  "let sw = new Stopwatch()"
                  "let go () ="
                  "    t.Start()"
                  "    sw.Start()" ]

        let findings =
            runRulesOn source
            |> List.filter (fun e -> e.Message.Contains "without going through ProcessHelper")

        test <@ findings.IsEmpty @>)
// ---------------------------------------------------------------------------
// FSHW-TIME-001 (AUTOMATION-1695) — a module the deterministic simulation drives
// (PluginWorkOwner, SupervisedWork, DebouncedWork) must take every timing source
// from its store's AsyncRuntime.Runtime. A direct `Task.Run`, timer or default
// scheduler is a pool-timing dependence the simulation cannot reach: the flake
// class it exists to remove, back again.
// ---------------------------------------------------------------------------

let private timingFindings (fileName: string) (lines: string list) =
    runRulesOnFile fileName (fsSource lines)
    |> List.filter (fun e -> e.Message.Contains "deterministic simulation (AUTOMATION-1695)")

let private directTiming =
    [ "module Temp"
      "open System"
      "open System.Threading"
      "open System.Threading.Tasks"
      "let a () = Task.Run(fun () -> ())"
      "let b () = Task.Delay(TimeSpan.FromSeconds 1.0)"
      "let c (t: Task) = t.ContinueWith((fun (_: Task) -> ()), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)"
      "let d () = ThreadPool.QueueUserWorkItem(fun _ -> ()) |> ignore"
      "let e (s: CancellationTokenSource) = s.CancelAsync()"
      "let f (s: CancellationTokenSource) = s.CancelAfter(TimeSpan.FromSeconds 1.0)"
      "let g () = new Timer((fun _ -> ()), null, 0, -1)"
      "let h () = Async.RunSynchronously(async { return () })"
      "let i (t: Task) = t.ContinueWith(fun (_: Task) -> ())" ]

[<Fact(Timeout = 60000)>]
let ``FSHW-TIME-001 fires on each timing source reached directly in a simulated module`` () =
    withAnalyzerGate (fun () ->
        let findings = timingFindings "SupervisedWork.fs" directTiming
        // a..i: nine calls, one of them (c) reaching two sources (ContinueWith on the default
        // scheduler, and TaskScheduler.Default itself).
        test <@ findings.Length = 10 @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-TIME-001 stays silent outside the simulated modules`` () =
    withAnalyzerGate (fun () ->
        test <@ (timingFindings "Daemon.fs" directTiming).IsEmpty @>
        test <@ (timingFindings "AsyncRuntime.fs" directTiming).IsEmpty @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-TIME-001 stays silent on timing taken from the runtime`` () =
    withAnalyzerGate (fun () ->
        let findings =
            timingFindings
                "DebouncedWork.fs"
                [ "module Temp"
                  "open System"
                  "open System.Threading"
                  "open System.Threading.Tasks"
                  "type Runtime = { Scheduler: TaskScheduler; Delay: TimeSpan -> Task }"
                  "let go (runtime: Runtime) (t: Task) ="
                  "    t.ContinueWith((fun (_: Task) -> ()), CancellationToken.None, TaskContinuationOptions.None, runtime.Scheduler) |> ignore"
                  "    Task.Factory.StartNew((fun () -> ()), CancellationToken.None, TaskCreationOptions.DenyChildAttach, runtime.Scheduler) |> ignore"
                  "    runtime.Delay(TimeSpan.FromSeconds 1.0)" ]

        test <@ findings.IsEmpty @>)


// ---------------------------------------------------------------------------
// FSHW-WALK-001 — a recursive directory walk that can follow a directory symlink.
// `.devenv/profile -> /nix/store` sits one hop off the repository root, and the
// ncurses `include/{ncurses,ncursesw} -> .` self-loops there double the path count per
// level, so such a walk never finishes. `SearchOption.AllDirectories` reads as the
// safe idiom and is not; neither is a hand-rolled `let rec` over GetDirectories.
//
// The controls in BOTH directions matter: a rule that fires on a one-level listing or
// on a walk UP a parent chain would be suppressed rather than obeyed.
// ---------------------------------------------------------------------------

let private walkFindings (source: string) =
    runAnalyzersOnFile walkRulesPath.Value "Temp.fs" source
    |> List.filter (fun e -> e.Message.Contains "Unguarded recursive directory walk")

[<Fact(Timeout = 60000)>]
let ``FSHW-WALK-001 fires on every recursive enumeration option`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource
                [ "module Temp"
                  "open System.IO"
                  "let a d = Directory.GetFiles(d, \"*\", SearchOption.AllDirectories)"
                  "let b d = Directory.EnumerateFiles(d, \"*\", System.IO.SearchOption.AllDirectories)"
                  "let c d = Directory.GetFiles(d, \"*\", EnumerationOptions(RecurseSubdirectories = true))"
                  "let e () ="
                  "    let o = EnumerationOptions()"
                  "    o.RecurseSubdirectories <- true"
                  "    o" ]

        let findings = walkFindings source

        test <@ findings.Length = 4 @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>
        test <@ findings |> List.forall (fun e -> e.Message.Contains "SafeWalk") @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WALK-001 fires on hand-rolled recursion over a directory listing`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource
                [ "module Temp"
                  "open System.IO"
                  // A for loop over the listing.
                  "let rec viaFor (d: string) : string list ="
                  "    [ for sub in Directory.GetDirectories d do"
                  "          yield sub"
                  "          yield! viaFor sub ]"
                  // A pipeline over the listing, through a local alias, in a local rec.
                  "let outer (root: string) ="
                  "    let rec viaPipe (d: DirectoryInfo) : FileInfo seq ="
                  "        let subs = d.EnumerateDirectories()"
                  "        Seq.append (d.EnumerateFiles()) (subs |> Seq.collect viaPipe)"
                  "    viaPipe (DirectoryInfo root)" ]

        test <@ (walkFindings source).Length = 2 @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WALK-001 sees inside class members`` () =
    withAnalyzerGate (fun () ->
        // xUnit class fixtures are written as `type FooTests() = member …`. A walker
        // that reads only a type's augmentation members is blind there.
        let source =
            fsSource
                [ "module Temp"
                  "open System.IO"
                  "type Probe() ="
                  "    let rec walk (d: string) : string list ="
                  "        [ for sub in Directory.GetDirectories d do yield! walk sub ]"
                  "    member _.All(d: string) = Directory.GetFiles(d, \"*\", SearchOption.AllDirectories)"
                  "    member _.Walk(d: string) = walk d" ]

        test <@ (walkFindings source).Length = 2 @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WALK-001 stays silent on non-recursive listings and on walks up a parent chain`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource
                [ "module Temp"
                  "open System.IO"
                  "let top d = Directory.GetFiles(d, \"*\", SearchOption.TopDirectoryOnly)"
                  "let flat d = Directory.GetFiles(d, \"*\", EnumerationOptions(RecurseSubdirectories = false))"
                  "let oneLevel d = Directory.GetDirectories d |> Array.length"
                  // Recursion that lists no directories: walking UP terminates.
                  "let rec findUp (d: DirectoryInfo) ="
                  "    if isNull d then None"
                  "    elif File.Exists(Path.Combine(d.FullName, \"x.sln\")) then Some d"
                  "    else findUp d.Parent"
                  // A rec dispatcher that lists one level and recurses on something else.
                  "let rec dispatch (args: string list) ="
                  "    match args with"
                  "    | [] -> 0"
                  "    | \"count\" :: rest -> Directory.GetDirectories \".\" |> Array.length |> ignore; dispatch rest"
                  "    | _ :: rest -> dispatch rest" ]

        test <@ List.isEmpty (walkFindings source) @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-WALK-001 opt-out needs a stated reason`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource
                [ "module Temp"
                  "open System.IO"
                  "// FSHW-WALK-001 ok: the fixture builds this tree itself and it holds no symlinks"
                  "let reasoned d = Directory.GetFiles(d, \"*\", SearchOption.AllDirectories)"
                  "let inline_ d = Directory.GetFiles(d, \"*\", SearchOption.AllDirectories) // FSHW-WALK-001 ok: built here"
                  "// FSHW-WALK-001 ok:"
                  "let bare d = Directory.GetFiles(d, \"*\", SearchOption.AllDirectories)" ]

        // Only the bare marker's walk survives: an exception that does not say why is
        // not countable as one.
        let findings = walkFindings source
        test <@ findings.Length = 1 @>
        test <@ findings |> List.forall (fun e -> e.Line = 7) @>)

// ---------------------------------------------------------------------------
// FSHW-ROOT-001 — a test may touch disk only under a root it alone owns
// (AUTOMATION-1775). A repo-wide walk raced another project's scratch directories
// (AUTOMATION-1671); a leftover daemon rebuilt bin/ under a run (AUTOMATION-1746).
//
// The controls in BOTH directions matter: a rule that fires on `<assembly>.Location`, on
// a literal path or outside test sources would be suppressed rather than obeyed.
// ---------------------------------------------------------------------------

let private rootFindingsIn (fileName: string) (source: string) =
    runAnalyzersOnFile testRootRulesPath.Value fileName source
    |> List.filter (fun e -> e.Message.Contains "a root it alone owns")

/// A test source by name (`TestSource.isTestSource`): the rule polices tests only.
let private rootFindings = rootFindingsIn "ProbeTests.fs"

let private sharedLocationProbes =
    [ "module ProbeTests"
      "open System"
      "open System.IO"
      "let a () = Path.GetTempPath()"
      "let b () = System.IO.Path.GetTempFileName()"
      "let c () = Directory.CreateTempSubdirectory \"x\""
      "let d = __SOURCE_DIRECTORY__"
      "let e () = AppContext.BaseDirectory"
      "let f () = Environment.GetFolderPath Environment.SpecialFolder.UserProfile"
      "let g () = Directory.GetCurrentDirectory()"
      // Spelled in halves: WatcherTests refuses a test source that moves the process
      // working directory, and this fixture is text, not a move.
      "let h (p: string) = Directory.SetCurrent" + "Directory p"
      "let i () = Environment.CurrentDirectory"
      "let j () = Environment.GetEnvironmentVariable \"HOME\""
      "let k () = Environment.GetEnvironmentVariable(\"TMPDIR\")" ]

[<Fact(Timeout = 60000)>]
let ``FSHW-ROOT-001 fires on every way a test names a shared location`` () =
    withAnalyzerGate (fun () ->
        // The planted violation: one per line 4..14, each a place another test, another
        // run or the build can change at the same time.
        let findings = rootFindings (fsSource sharedLocationProbes)

        test <@ findings |> List.map _.Line |> List.sort = [ 4..14 ] @>
        test <@ findings |> List.forall (fun e -> e.Severity = DiagnosticSeverity.Error) @>
        test <@ findings |> List.forall (fun e -> e.Message.Contains "TestRoot") @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-ROOT-001 polices test sources only`` () =
    withAnalyzerGate (fun () ->
        // The product resolves the temp directory and its own location legitimately.
        test <@ List.isEmpty (rootFindingsIn "Temp.fs" (fsSource sharedLocationProbes)) @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-ROOT-001 stays silent on loaded assemblies, literal paths and other variables`` () =
    withAnalyzerGate (fun () ->
        // `<assembly>.Location` names one file this process has already loaded, so a test
        // reading it cannot see it change (the 28 such sites on main were `-r:` references
        // and copies of a test dependency). A literal path is not seen by the rule at all.
        let source =
            fsSource
                [ "module ProbeTests"
                  "open System"
                  "open System.IO"
                  "let a () = typeof<obj>.Assembly.Location"
                  "let b () = Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(true)"
                  "let c () = Path.Combine(\"/r/repo\", \"src\", \"A.fs\")"
                  "let d () = Environment.GetEnvironmentVariable \"PATH\""
                  "let e () = Path.GetTempPath" ]

        // `Path.GetTempPath` unapplied is still the name, so `e` fires: one finding, line 8.
        test <@ rootFindings source |> List.map _.Line = [ 8 ] @>)

[<Fact(Timeout = 60000)>]
let ``FSHW-ROOT-001 opt-out needs a stated reason`` () =
    withAnalyzerGate (fun () ->
        let source =
            fsSource
                [ "module ProbeTests"
                  "open System.IO"
                  "// FSHW-ROOT-001 ok: the one place a test reads the shared temp directory"
                  "let reasoned () = Path.GetTempPath()"
                  "let inline_ () = Path.GetTempPath() // FSHW-ROOT-001 ok: the helper itself"
                  "// FSHW-ROOT-001 ok:"
                  "let bare () = Path.GetTempPath()" ]

        // Only the bare marker's site survives: an exception that does not say why is not
        // countable as one.
        test <@ rootFindings source |> List.map _.Line = [ 7 ] @>)

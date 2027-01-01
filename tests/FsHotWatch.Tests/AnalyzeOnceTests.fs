/// FSHW-217: `fshw analyze`. The end-to-end run over a real analyzer is
/// `AnalyzeCommandTests` in the integration suite; these pin what it decides.
[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.LogGlobalCollectionName)>]
module FsHotWatch.Tests.AnalyzeOnceTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.ErrorLedger
open FsHotWatch.Cli
open FsHotWatch.Cli.DaemonConfig
open FsHotWatch.Cli.Program
open FsHotWatch.Tests.TestHelpers

let private entry severity code : ErrorEntry =
    { Message = "a message"
      Severity = severity
      Line = 3
      Column = 4
      Code = Some code
      Detail = None }

/// `f`'s result and what it wrote to stderr.
let private captureStderrOf (f: unit -> 'a) : string * 'a =
    let original = Console.Error
    use written = new StringWriter()
    Console.SetError written

    try
        let result = f ()
        written.ToString(), result
    finally
        Console.SetError original

let private finding = "/repo/src/A.fs", entry DiagnosticSeverity.Error "RULE-1"

let private answer outcome findings : Findings.Answer =
    { Findings.refused "" with
        Outcome = outcome
        Reasons = []
        Findings = findings }

let private ledger source severity =
    Map.ofList [ "/repo/src/B.fs", [ source, entry severity "FS0039" ] ]

[<Fact>]
let ``analyze is a one-shot host that brings no daemon up`` () =
    test <@ CommandTree.CommandTree.parse commandTree [| "analyze" |] = Ok Analyze @>
    test <@ runModeFor Analyze = FsHotWatch.Daemon.Daemon.RunMode.OneShot @>
    test <@ not (needsDaemon None Analyze) @>
    test <@ agentGateFor Analyze = AgentGate.OwnOutput @>
    test <@ commandToken Analyze = "analyze" @>

[<Fact>]
let ``analyze keeps the configured analyzers and drops every other plugin`` () =
    let config =
        parseConfig
            """{ "build": { "command": "dotnet", "args": "build" }, "format": true, "lint": true,
                 "analyzers": { "paths": ["rules/"], "failOnSeverity": "warning" },
                 "tests": { "projects": [ { "project": "T", "command": "dotnet", "args": "test" } ] },
                 "fileCommands": [ { "pattern": "*.fsx", "command": "echo", "args": "x" } ] }"""
            (defaultTestConfig ())

    let only = AnalyzeOnce.analyzersOnly config

    test <@ config.Analyzers.IsSome && only.Analyzers = config.Analyzers @>
    test <@ only.Format = FormatMode.Off @>
    test <@ countPlugins only = 1 @>

[<Fact>]
let ``a judged answer exits with its own code and names each finding's file, line and code`` () =
    let red =
        AnalyzeOnce.conclude Map.empty (answer (Findings.Outcome.Findings 1) [ finding ])

    test <@ AnalyzeOnce.exitCode red = 1 @>

    test
        <@
            AnalyzeOnce.render "/repo" red
            |> List.contains "src/A.fs(3,4): error RULE-1: a message"
        @>

    let clean = AnalyzeOnce.conclude Map.empty (answer Findings.Outcome.Clean [])
    test <@ AnalyzeOnce.exitCode clean = 0 @>
    test <@ (AnalyzeOnce.render "/repo" clean).Head.StartsWith "analyze: clean" @>

[<Fact>]
let ``a tree that does not type-check did not finish, and says so beside what was found`` () =
    let broken = ledger FsHotWatch.PluginActivity.FcsPluginName DiagnosticSeverity.Error

    let conclusion =
        AnalyzeOnce.conclude broken (answer (Findings.Outcome.Findings 1) [ finding ])

    let lines = AnalyzeOnce.render "/repo" conclusion
    test <@ AnalyzeOnce.exitCode conclusion = AnalyzeOnce.UnfinishedExitCode @>
    test <@ lines |> List.contains "src/B.fs(3,4): error FS0039: a message" @>
    test <@ lines |> List.contains "src/A.fs(3,4): error RULE-1: a message" @>

    let clean = AnalyzeOnce.conclude broken (answer Findings.Outcome.Clean [])
    test <@ AnalyzeOnce.exitCode clean = AnalyzeOnce.UnfinishedExitCode @>
    test <@ (AnalyzeOnce.render "/repo" clean).Length = 2 @>

[<Fact>]
let ``a compiler warning is not an analyzer finding, and a suspect check is no answer`` () =
    let conclusionOf source severity =
        AnalyzeOnce.conclude (ledger source severity) (answer Findings.Outcome.Clean [])
        |> AnalyzeOnce.exitCode

    test <@ conclusionOf FsHotWatch.PluginActivity.FcsPluginName DiagnosticSeverity.Warning = 0 @>

    test
        <@
            conclusionOf FsHotWatch.PluginActivity.FcsInternalPluginName DiagnosticSeverity.Info = AnalyzeOnce.UnfinishedExitCode
        @>

let private withAnalyzers (paths: string) =
    parseConfig $"""{{ "analyzers": {{ "paths": ["%s{paths}"] }} }}""" (defaultTestConfig ())

let private oneShot (root: string) =
    FsHotWatch.Daemon.Daemon.createWith
        (Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>)
        root
        oneShotDaemonOptions

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``with no analyzers configured it could not finish, and builds no host`` () =
    let stderr, exit =
        captureStderrOf (fun () ->
            AnalyzeOnce.run (fun _ -> failwith "no host is needed") true "/nowhere" (defaultTestConfig ()))

    test <@ exit = AnalyzeOnce.UnfinishedExitCode @>
    test <@ stderr.Contains "no analyzers are configured" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an analyzer path that loads nothing is a run that could not finish, not a clean one`` () =
    withTempDir "analyze-missing-path" (fun root ->
        let stderr, exit =
            captureStderrOf (fun () -> AnalyzeOnce.run oneShot true root (withAnalyzers "not-built/"))

        test <@ exit = AnalyzeOnce.UnfinishedExitCode @>
        test <@ stderr.Contains "not-built" @>)

[<Fact>]
let ``the refusal beside a live daemon names the reader that has the findings`` () =
    let lines = RunOnceBesideDaemon.analyzeRefusalLines 4242 |> String.concat "\n"
    test <@ lines.Contains "pid 4242" @>
    test <@ lines.Contains "fshw findings --wait" @>
    test <@ lines.Contains "fshw stop" @>

[<Fact>]
let ``mise run analyze runs the command and says to run it before a hand-in`` () =
    let mise = RepoTasks.miseToml (RepoTasks.repoRoot ())
    let task = RepoTasks.commandLines mise "analyze"
    test <@ task.Contains "-- analyze\"" @>
    test <@ task.Contains "before a hand-in" @>
    // The analyzers the check loads are built first.
    test <@ RepoTasks.dependsOf mise "analyze" |> List.contains "build" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a run over a project with nothing to analyze finishes clean and leaves no daemon or run record`` () =
    withTempDir "analyze-empty-project" (fun root ->
        let directory = Path.Combine(root, "src", "Acme")
        Directory.CreateDirectory directory |> ignore

        File.WriteAllText(
            Path.Combine(directory, "Acme.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"""
        )

        let rules = Path.Combine(AnalyzerFixtures.repoRoot, AnalyzerFixtures.rulesBinRel)

        let stderr, exit =
            captureStderrOf (fun () -> AnalyzeOnce.run oneShot true root (withAnalyzers rules))

        Assert.True((exit = 0), stderr)
        test <@ not (File.Exists(FsHotWatch.PidFile.daemonPath root)) @>
        test <@ not (File.Exists(Path.Combine(root, Verdict.RelativePath))) @>)

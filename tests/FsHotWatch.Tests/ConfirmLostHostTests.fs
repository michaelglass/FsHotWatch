/// `confirm` whose first run loses its test host (FSHW-148): the exit code of the whole
/// command, from the real run-once driver over the real TestPrune plugin and a real child
/// process, and what a run that leaves a symbol owed says about it.
module FsHotWatch.Tests.ConfirmLostHostTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.Cli
open FsHotWatch.Cli.DaemonConfig
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.CompletionStages
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.RunFinished
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport
open TestPrune.Database

let private ctrfReport =
    """{"results":{"summary":{"tests":1,"passed":1,"failed":0,"pending":0,"skipped":0,"other":0},"tests":[{"name":"ATests.fooTest","status":"passed","duration":1}]}}"""

/// A test host that counts its runs in `runs`, loses the first `lostRuns` of them (exit 7,
/// no report) and passes the rest with a report.
let private hostScript (runs: string) (lostRuns: int) =
    "#!/bin/sh\n"
    + $"printf 'run\\n' >> '%s{runs}'\n"
    + $"if [ $(wc -l < '%s{runs}') -le %d{lostRuns} ]; then exit 7; fi\n"
    + "name=''; dir=''\n"
    + "while [ $# -gt 0 ]; do\n"
    + "  case \"$1\" in\n"
    + "    --report-ctrf-filename) name=\"$2\"; shift ;;\n"
    + "    --results-directory) dir=\"$2\"; shift ;;\n"
    + "  esac\n"
    + "  shift\n"
    + "done\n"
    + $"printf '%%s' '%s{ctrfReport}' > \"$dir/$name\"\n"

/// `confirm --run-once` over a repository that owes `Lib.foo`, whose test host is lost for
/// the first `lostRuns` runs. Returns the exit code, the runs made and the queue left.
let private confirmLosing (lostRuns: int) =
    withTempDir "confirm-lost-host" (fun root ->
        // The run counter, the script and the index sit outside the repository, so a run
        // never reads as the tree moving under it.
        let repoRoot = Path.Combine(root, "repo")
        let srcDir = Path.Combine(repoRoot, "src")
        Directory.CreateDirectory srcDir |> ignore

        File.WriteAllText(
            Path.Combine(srcDir, "ProjA.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"""
        )

        let runs = Path.Combine(root, "runs")
        let script = Path.Combine(root, "host.sh")
        File.WriteAllText(script, hostScript runs lostRuns)

        let dbPath = Path.Combine(root, "impact.db")
        PendingQueueHelpers.seedCoveredSymbol (Database.create dbPath) "Lib.foo" "Lib.fs" "ProjA" "ATests" "fooTest"
        PendingVerification.save repoRoot (Set.ofList [ "Lib.foo" ])

        let createDaemon (daemonRoot: string) =
            let daemon =
                FsHotWatch.Daemon.Daemon.createWith
                    (Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>)
                    daemonRoot
                    oneShotDaemonOptions

            let config =
                { testConfigNamed "ProjA" with
                    Command = "sh"
                    Args = script
                    FilterTemplate = None
                    ReportVerificationFormat = Ctrf }

            daemon.Host.RegisterHandler(create dbPath daemonRoot (Some [ config ]) None None None None [])
            daemon

        // The scan's build: what launches the run `confirm` first reads.
        let runScan (daemon: FsHotWatch.Daemon.Daemon) =
            daemon.DiscoverAndRegisterProjects() |> Async.RunSynchronously
            emitBuildAndWaitTerminal daemon.Host
            daemon.Host.GetAllStatuses()

        let exitCode =
            RunOnceCheck.runOnceAndVerdictWith
                runScan
                (fun _ -> "")
                CheckVerdict.Confirmation
                false
                createDaemon
                repoRoot
                { defaultTestConfig () with
                    Build = None
                    Format = Off
                    Lint = false
                    Tests = None
                    Cache = NoCache }

        exitCode, File.ReadAllLines(runs).Length, PendingQueueHelpers.loadQueue repoRoot)

[<Fact(Timeout = InProcessEvaluationTestCapMs)>]
let ``confirm exits 0 when its full run passes after a run that lost its test host`` () =
    let exitCode, runs, queue = confirmLosing 1
    test <@ runs = 2 @>
    test <@ Set.isEmpty queue @>
    test <@ exitCode = 0 @>

[<Fact(Timeout = InProcessEvaluationTestCapMs)>]
let ``confirm does not go green when its second run loses the test host too`` () =
    let exitCode, runs, queue = confirmLosing 2
    test <@ runs = 2 @>
    test <@ queue = Set.ofList [ "Lib.foo" ] @>
    test <@ exitCode <> 0 @>

[<Fact(Timeout = 60000)>]
let ``a run that leaves a symbol owed names it and why, and does not say the tests did not run`` () =
    withTempDir "owed-after-partial" (fun root ->
        let dbPath = Path.Combine(root, "impact.db")
        PendingQueueHelpers.seedCoveredSymbol (Database.create dbPath) "Lib.foo" "Lib.fs" "ProjB" "BTests" "fooTest"
        PendingVerification.save root (Set.ofList [ "Lib.foo" ])

        let passing project =
            { testConfigNamed project with
                Command = "sh"
                Args = "-c true"
                FilterTemplate = None }

        let host = createModelHost (Unchecked.defaultof<_>) root

        host.RegisterHandler(create dbPath root (Some [ passing "ProjA"; passing "ProjB" ]) None None None None [])

        // Only ProjA: green, and it says nothing about what ProjB covers.
        host.RunCommand("run-tests", [| """{"projects":["ProjA"]}""" |])
        |> Async.RunSynchronously
        |> ignore

        waitForQuiescent host HangWaitMs

        match host.GetStatus "test-prune" with
        | Some(Failed _ as status) ->
            let text = $"%A{status}"
            test <@ text.Contains "Lib.foo" @>
            test <@ text.Contains "not the full suite" @>
            test <@ not (text.Contains "did not run") @>
        | other -> Assert.Fail $"expected the owed symbol to keep the run red, got %A{other}"

        test <@ PendingQueueHelpers.loadQueue root = Set.ofList [ "Lib.foo" ] @>)

let private resultsOf (results: (string * TestResult) list) : TestResults =
    { Results = Map.ofList results
      Elapsed = TimeSpan.FromSeconds 1.0 }

[<Fact>]
let ``a red for owed symbols gives each reason with its symbols`` () =
    let text =
        owedAfterRun
            (resultsOf [ "ProjA", TestsPassed("passed", false, TimeSpan.FromSeconds 1.0) ])
            (Map.ofList
                [ StillOwed.NotPassedIn(Set.ofList [ "ProjB"; "ProjC" ]), Set.ofList [ "Lib.a"; "Lib.b" ]
                  StillOwed.TreeMoved, Set.ofList [ "Lib.c" ]
                  StillOwed.NewerThanRun, Set.ofList [ "Lib.d" ]
                  StillOwed.ModelReplaced, Set.ofList [ "Lib.e" ] ])

    test <@ text.StartsWith("5 symbol(s) not verified by this run", StringComparison.Ordinal) @>
    test <@ text.Contains "covered by tests in ProjB, ProjC, which did not pass in this run: 2 [Lib.a; Lib.b]" @>
    test <@ text.Contains "an input file changed while the run was in flight: 1 [Lib.c]" @>
    test <@ text.Contains "found or edited after the run started: 1 [Lib.d]" @>
    test <@ text.Contains "the project model was replaced while the run was in flight: 1 [Lib.e]" @>

[<Fact>]
let ``a run that ran no project still says the tests did not run`` () =
    let text =
        owedAfterRun (resultsOf []) (Map.ofList [ StillOwed.NewerThanRun, Set.ofList [ "Lib.a" ] ])

    test <@ text = "1 symbol(s) waiting on build (tests did not run)" @>

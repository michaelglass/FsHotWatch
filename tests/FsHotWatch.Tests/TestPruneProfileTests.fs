/// The plugin end of `Profile`: every project of every run leaves a
/// `<Project>.profile.jsonl` in the run directory — including a project whose host was
/// killed at its timeout and wrote no report (AUTOMATION-1300).
module FsHotWatch.Tests.TestPruneProfileTests

open System.IO
open System.Text.Json
open Xunit
open Swensen.Unquote
open FsHotWatch.PluginHost
open FsHotWatch.PluginActivity
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport

let private projectOf (command: string) (args: string) (timeoutSec: int option) : TestConfig =
    { Project = "Profiled.Tests"
      Command = command
      Args = args
      Group = "default"
      Environment = []
      FilterTemplate = None
      ClassJoin = " "
      TimeoutSec = timeoutSec
      ReportVerificationFormat = Disabled
      Starvation = None
      CheckSkip = None
      NameHungTests = false
      Weight = 1.0
      AlwaysClasses = [] }

let private project (args: string) (timeoutSec: int option) : TestConfig = projectOf "sh" args timeoutSec

let private runIn (root: string) (config: TestConfig) : string * Profile.Line list =
    let host = PluginHost.create (Unchecked.defaultof<_>) root
    let handler = create ":memory:" root (Some [ config ]) None None None None []
    host.RegisterHandler(handler)

    let result = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
    test <@ result.IsSome @>

    use doc = JsonDocument.Parse(result.Value)

    let status =
        doc.RootElement.GetProperty("projects").[0].GetProperty("status").GetString()

    let runDir =
        Directory.GetDirectories(FsHotWatch.Ctrf.reportsDir root) |> Array.exactlyOne

    status, Profile.read (Profile.pathIn runDir config.Project)

let private runOnce (config: TestConfig) : string * Profile.Line list = runIn (isolatedRoot ()) config

[<Fact(Timeout = 120_000)>]
let ``a project killed at its timeout still leaves a profile with its start, host pid, end and why no classes`` () =
    let status, lines = runOnce (project "-c \"echo started; exec sleep 60\"" (Some 2))

    test <@ status = "timed-out" @>

    match lines with
    | Profile.Start("Profiled.Tests", _, cores, Some 2, _) :: _ -> test <@ cores >= 1 @>
    | other -> failwith $"no start line: %A{other}"

    test
        <@
            lines
            |> List.exists (function
                | Profile.Spawn(_, pid) -> pid > 0
                | _ -> false)
        @>

    let ends =
        lines
        |> List.choose (function
            | Profile.End(_, wall, _, _, outcome) -> Some(wall, outcome)
            | _ -> None)

    match ends with
    | [ (wall, "timed-out") ] -> test <@ wall >= 2000L @>
    | other -> failwith $"unexpected end lines: %A{other}"

    test
        <@
            lines
            |> List.exists (function
                | Profile.ClassesUnavailable _ -> true
                | _ -> false)
        @>

[<Fact(Timeout = 120_000)>]
let ``a passing project's profile ends passed`` () =
    let status, lines = runOnce (project "-c \"exit 0\"" None)

    test <@ status = "passed" @>

    test
        <@
            lines
            |> List.exists (function
                | Profile.End(_, _, _, _, "passed") -> true
                | _ -> false)
        @>

// A forced run (`run-tests`, what `confirm` escalates to) launches with no plugin context, and
// must still say it is progressing, or the daemon stops itself during a long one (FSHW-130).
[<Fact(Timeout = 120_000)>]
let ``a forced run reports progress for a test result while its host is still running`` () =
    let root = isolatedRoot ()
    let release = Path.Combine(root, "release")
    let clock = FakeClock.ManualClock()

    let host =
        PluginHost(Unchecked.defaultof<_>, root, awakeNow = FsHotWatch.HostClock.awakeUtcOn clock.Clock)

    let config =
        project
            $"-c \"until [ -e '%s{release}.1' ]; do sleep 0.05; done; echo 'passed A.B.one (4ms)'; until [ -e '%s{release}.2' ]; do sleep 0.05; done\""
            None

    host.RegisterHandler(create ":memory:" root (Some [ config ]) None None None None [])
    let run = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask

    let quiet () =
        match host.GetStatus TestPrunePluginName with
        | Some(FsHotWatch.Events.Running since) ->
            host.RunningClockOf(TestPrunePluginName, since)
            |> Option.bind (fun clock ->
                match clock.Phase with
                | RunPhase.Working quietFor -> Some quietFor
                | RunPhase.AwaitingAdmission _ -> None)
        | _ -> None

    let hour = System.TimeSpan.FromHours 1.0

    let hostSpawned () =
        Directory.Exists(FsHotWatch.Ctrf.reportsDir root)
        && Directory.GetDirectories(FsHotWatch.Ctrf.reportsDir root)
           |> Array.exists (fun dir ->
               Profile.read (Profile.pathIn dir config.Project)
               |> List.exists (function
                   | Profile.Spawn _ -> true
                   | _ -> false))

    try
        waitUntilOr "the forced run's host to start" hostSpawned HangWaitMs
        clock.Advance hour
        test <@ quiet () = Some hour @>
        File.WriteAllText(release + ".1", "")
        waitUntilOr "the test result to count as progress" (fun () -> quiet () = Some System.TimeSpan.Zero) HangWaitMs
    finally
        File.WriteAllText(release + ".1", "")
        File.WriteAllText(release + ".2", "")
        run.Wait HangWaitMs |> ignore

let private classLines (lines: Profile.Line list) =
    lines
    |> List.choose (function
        | Profile.Class(t, _, source) -> Some(t.Class, t.Tests, source)
        | _ -> None)

[<Fact(Timeout = 120_000)>]
let ``a host killed at its timeout still gets class lines from the results it printed before the kill`` () =
    let status, lines =
        runOnce (
            project
                "-c \"echo 'passed A.Slow.one (40ms)'; echo 'passed A.Slow.two (60ms)'; echo 'passed B.Fast.one (1ms)'; exec sleep 60\""
                (Some 2)
        )

    test <@ status = "timed-out" @>

    test
        <@
            classLines lines |> List.sortBy (fun (c, _, _) -> c) = [ ("A.Slow", 2, Profile.ClassSource.Console)
                                                                     ("B.Fast", 1, Profile.ClassSource.Console) ]
        @>

// THE DONE-CRITERION, on a real host: the xUnit v4 fixture's test host, two of whose classes
// finish while a third hangs, killed at a short timeout. It writes no CTRF report; the class
// lines come from the per-test results fshw asked it to print (`--output Detailed`).
//
// The timeout counts from the spawn, so the host is started from its apphost, not through
// `dotnet run`, whose MSBuild evaluation a loaded box has stretched toward 30 s
// (docs/wall-clock-bounds.md). `sh` drops the project file it is handed, which is there
// only so runner detection reads the fixture's restored xUnit major and injects the
// switches; everything fshw appends reaches the host. The quick tests finish milliseconds
// after the start, which is the one child this timeout must outlast: `HangWaitMs`, the
// bound for one trivial child on a loaded box (docs/wall-clock-bounds.md, rule 2). It is
// also this test's whole cost, once per case: the per-class lines need no opt-in, and the
// name of the hung test comes only with `nameHungTests` (AUTOMATION-1353). That case waits
// twice as long: xUnit reports the hung test 10 s after it starts, so within `HangWaitMs` a
// slow start left it 20 s, and a busy laptop killed the host before the report (FSHW-231).
[<Theory(Timeout = 300_000)>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``a real xUnit host killed at its timeout still gets per-class lines`` (nameHungTests: bool) =
    let repoRoot = FsHotWatch.TestRoots.RepositoryTree.root ()
    let fixtureDir = Path.Combine(repoRoot, "tests", "Fixtures", "Xunit4RunnerFixture")
    let fixtureProject = Path.Combine(fixtureDir, "Xunit4RunnerFixture.fsproj")

    let apphost =
        Path.Combine(fixtureDir, "bin", "Debug", "net10.0", "Xunit4RunnerFixture")

    let config =
        { projectOf
              "sh"
              $"-c \"shift; exec '%s{apphost}' \\\"$@\\\"\" sh \"%s{fixtureProject}\""
              (Some((if nameHungTests then 2 * HangWaitMs else HangWaitMs) / 1000)) with
            // `CI`: the host colours its output, as it does on every CI runner (GitHub sets it), so
            // this test reads what CI reads on every platform. Uncoloured output is pinned by
            // the parser tests.
            Environment = [ "FSHW_FIXTURE_HANG", "1"; "CI", "true" ]
            ReportVerificationFormat = AutoDetect
            NameHungTests = nameHungTests
            Weight = 1.0 }

    let status, lines = runOnce config

    test <@ status = "timed-out" @>

    let classes = classLines lines

    // `Quick` and the module's own fact finished and printed; `Hanging` never did, and the
    // test output `Quick` wrote (an indented `passed …` line) is no class.
    test
        <@
            classes
            |> List.contains ("Xunit4RunnerFixture.Tests+Quick", 2, Profile.ClassSource.Console)
        @>

    test
        <@
            classes
            |> List.contains ("Xunit4RunnerFixture.Tests", 1, Profile.ClassSource.Console)
        @>

    test
        <@
            classes
            |> List.forall (fun (c, _, _) -> c <> "Xunit4RunnerFixture.Tests+Hanging" && c <> "Not.A")
        @>

    // And, for a project that asks, the test that was running when the host was killed, from
    // xUnit's long-running report (`--long-running` and diagnostic messages on). A project
    // that does not ask gets no monitor, so nothing is named.
    let running =
        lines
        |> List.choose (function
            | Profile.Running(name, _) -> Some name
            | _ -> None)

    let expected =
        if nameHungTests then
            [ "Xunit4RunnerFixture.Tests+Hanging.hangs when asked" ]
        else
            []

    test <@ running = expected @>

// AUTOMATION-1353: a diagnostic must not change what the host runs with. xUnit's
// `--long-running` monitor holds one thread-pool thread for the whole run, which failed every
// test that caps the pool (intelligence's starvation tests, 3/3 on an idle box). The fixture's
// `PoolProbe` fails while any pool thread is held by other work; fshw's default launch of a
// project that declares a timeout (as every intelligence project does) must leave it green.
// The host passes in well under a second; the timeout only ends a hang.
[<Fact(Timeout = 300_000)>]
let ``fshw's default launch of a real xUnit host holds none of its thread-pool threads`` () =
    let repoRoot = FsHotWatch.TestRoots.RepositoryTree.root ()
    let fixtureDir = Path.Combine(repoRoot, "tests", "Fixtures", "Xunit4RunnerFixture")
    let fixtureProject = Path.Combine(fixtureDir, "Xunit4RunnerFixture.fsproj")

    let apphost =
        Path.Combine(fixtureDir, "bin", "Debug", "net10.0", "Xunit4RunnerFixture")

    let config =
        { projectOf "sh" $"-c \"shift; exec '%s{apphost}' \\\"$@\\\"\" sh \"%s{fixtureProject}\"" (Some 240) with
            Environment = [ "FSHW_FIXTURE_POOL_PROBE", "1" ]
            ReportVerificationFormat = AutoDetect }

    let status, _ = runOnce config

    test <@ status = "passed" @>

// Slice 5: the host's child processes, by command. The host keeps its child alive until a
// sample of its profile says the process table was read (AUTOMATION-1421): it waits on that
// reading, not on the sampling cadence, which a `ps` failing under load once outran.
[<Fact(Timeout = 120_000)>]
let ``a project's profile lists the child processes its host ran`` () =
    let root = isolatedRoot ()

    let config =
        { project
              "-c \"sleep 600 & until grep -qs 'processes.:[0-9]' $FSHW_TEST_RUNS/*/Profiled.Tests.profile.jsonl; do sleep 0.1; done; kill $!; exit 0\""
              None with
            Environment = [ "FSHW_TEST_RUNS", FsHotWatch.Ctrf.reportsDir root ] }

    let status, lines = runIn root config

    test <@ status = "passed" @>

    let commands =
        lines
        |> List.choose (function
            | Profile.Children c -> Some c.Command
            | _ -> None)

    test <@ commands |> List.contains "sleep" @>
    test <@ commands |> List.contains "sh" @>

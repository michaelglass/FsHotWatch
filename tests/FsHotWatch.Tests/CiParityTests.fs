/// `mise run ci` and GitHub Actions must run the same commands, and the integration
/// suite must be in both while staying out of `check` and `land-check`.
///
/// `.fshw.json` declares FsHotWatch.IntegrationTests out of the daemon's test slot, so
/// neither verb runs it and something else has to. For a long time that "something" was
/// claimed to be the reusable CI workflow's test step, which runs `*.Tests.fsproj` only
/// and never reached it: the suite was red on Linux, and nothing said so. These tests pin
/// where it runs now, to the files that run it.
module FsHotWatch.Tests.CiParityTests

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open Xunit
open Swensen.Unquote
open FsHotWatch.Tests.RepoTasks

let private integrationCommand =
    "dotnet test --project tests/FsHotWatch.IntegrationTests/FsHotWatch.IntegrationTests.fsproj --no-build"

/// How `ci` stops a daemon left running on the workspace before its confirm half (FSHW-25).
let private stopCommand =
    "dotnet run --project src/FsHotWatch.Cli --no-build -- stop"

let private ciYml root =
    File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))

/// The single-quoted `lint-cmd:` the build job hands the reusable workflow.
let private lintCmd (yml: string) =
    let m = Regex.Match(yml, @"^\s*lint-cmd:\s*'([^']*)'", RegexOptions.Multiline)
    test <@ m.Success @>
    m.Groups[1].Value

/// The lines of top-level job `job`, from its header to the next top-level job.
let private jobLines (yml: string) job =
    yml.Split('\n')
    |> Array.skipWhile (fun line -> line <> $"  %s{job}:")
    |> Array.skip 1
    |> Array.takeWhile (fun line -> not (Regex.IsMatch(line, @"^  [A-Za-z-]+:\s*$")))

/// The `run:` lines of top-level job `job`, in order.
let private jobRuns (yml: string) job =
    jobLines yml job
    |> Array.choose (fun line ->
        let m = Regex.Match(line, @"^\s*(?:- )?run:\s*(.+)$")
        if m.Success then Some(m.Groups[1].Value.Trim()) else None)
    |> Array.toList

/// The `timeout-minutes:` of top-level job `job`.
let private jobTimeoutMinutes (yml: string) job =
    jobLines yml job
    |> Array.pick (fun line ->
        let m = Regex.Match(line, @"^    timeout-minutes:\s*(\d+)\s*$")
        if m.Success then Some(int m.Groups[1].Value) else None)

/// The single-line `run = "..."` of a task.
let private runOf (mise: string) taskName =
    let m =
        Regex.Match(commandLines mise taskName, "^run\\s*=\\s*\"([^\"]*)\"", RegexOptions.Multiline)

    test <@ m.Success @>
    m.Groups[1].Value

[<Fact>]
let ``ci runs the confirm CI runs, then the integration suite CI runs`` () =
    let root = repoRoot ()
    let yml = ciYml root

    // Through scripts/ci-halves.sh and not `confirm && integration`: chained with `&&`, a red
    // confirm skipped the integration half, and nothing said per half what ran or was reused
    // (AUTOMATION-1689). The script runs both halves always; CiHalvesTests pins its contract.
    let confirmCommand = List.last (jobRuns yml "confirm")

    // The third command stops a daemon left on the workspace first (FSHW-25); CI holds none.
    test
        <@
            runOf (miseToml root) "ci" = $"bash scripts/ci-halves.sh '%s{confirmCommand}' '%s{integrationCommand}' '%s{stopCommand}'"
        @>

    test <@ List.last (jobRuns yml "integration") = integrationCommand @>

// FSHW-207. The factory names a suite by its report's file name.
[<Fact>]
let ``the integration half's report is named for the project it runs`` () =
    let project =
        integrationCommand.Split ' '
        |> Array.find (fun word -> word.EndsWith(".fsproj", StringComparison.Ordinal))
        |> Path.GetFileNameWithoutExtension

    let script = File.ReadAllText(Path.Combine(repoRoot (), "scripts", "ci-halves.sh"))

    test <@ script.Contains $" --report-xunit-ctrf-filename %s{project}%s{FsHotWatch.Ctrf.ReportSuffix} " @>

// FSHW-22. The reusable workflow stops its Lint step at 15 minutes, and the full-suite confirm
// took 10.5 to 14.5 minutes there on green runs before one hit the limit (run 49036671469). The
// confirm runs in a job of its own, whose timeout this repository sets, and the Lint step keeps
// only what fits in seconds.
[<Fact>]
let ``the full-suite confirm runs in its own job, not in the build job's 15-minute Lint step`` () =
    let yml = ciYml (repoRoot ())

    test <@ not ((lintCmd yml).Contains "confirm") @>
    test <@ (List.last (jobRuns yml "confirm")).Contains "-- confirm --run-once" @>
    test <@ jobTimeoutMinutes yml "confirm" >= 30 @>
    // RepositoryIdentityTests' real-jj case fails rather than skips without jj (AUTOMATION-1025).
    test <@ jobRuns yml "confirm" |> List.contains "bash scripts/install-jj.sh" @>

[<Fact>]
let ``the inner loop never runs the integration suite`` () =
    let root = repoRoot ()
    let mise = miseToml root

    let running =
        // The landing gate (`land-check`) is the inner loop's command too; AUTOMATION-1614 keeps
        // the integration suite out of both, and the post-land spot check (`ci`) runs it.
        Set.union (dependencyClosure mise "check") (dependencyClosure mise "land-check")
        |> Set.filter (fun task -> (commandLines mise task).Contains "FsHotWatch.IntegrationTests")

    test <@ Set.isEmpty running @>

[<Fact>]
let ``the integration suite is declared out of the daemon's test slot, with a reason that says where it runs`` () =
    use config =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot (), ".fshw.json")))

    let tests = config.RootElement.GetProperty("tests")

    let gated =
        tests.GetProperty("projects").EnumerateArray()
        |> Seq.map (fun p -> p.GetProperty("project").GetString())
        |> Seq.toList

    let reason =
        tests.GetProperty("excluded").EnumerateArray()
        |> Seq.tryFind (fun e -> e.GetProperty("project").GetString() = "tests/FsHotWatch.IntegrationTests")
        |> Option.map (fun e -> e.GetProperty("reason").GetString())

    test
        <@
            not (
                gated
                |> List.exists (fun p -> p.Contains("IntegrationTests", StringComparison.Ordinal))
            )
        @>

    test
        <@
            reason
            |> Option.exists (fun r -> r.Contains "`mise run ci`" && r.Contains "`integration` job")
        @>

/// The `tests.beforeRun` steps of this repository's `.fshw.json`, as written.
let private testBeforeRunSteps (tests: JsonElement) =
    match tests.TryGetProperty "beforeRun" with
    | true, step when step.ValueKind = JsonValueKind.String -> [ step.GetString() ]
    | true, steps when steps.ValueKind = JsonValueKind.Array ->
        steps.EnumerateArray() |> Seq.map (fun step -> step.GetString()) |> Seq.toList
    | _ -> []

[<Fact>]
let ``a test run does not repeat the build the build plugin ran before it`` () =
    // A test run starts on the build plugin's BuildSucceeded, so the tree it tests was
    // built by `build.command` already. A `tests.beforeRun` step that runs the same
    // command again re-evaluates every project of the solution before each run: 3.4 to
    // 6.9 s on every one-file edit, measured on this repository (AUTOMATION-943).
    use config =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot (), ".fshw.json")))

    let build = config.RootElement.GetProperty("build")

    let buildLine =
        $"""%s{build.GetProperty("command").GetString()} %s{build.GetProperty("args").GetString()}"""

    let repeated =
        testBeforeRunSteps (config.RootElement.GetProperty("tests"))
        |> List.filter (fun step -> step.Trim() = buildLine.Trim())

    test <@ List.isEmpty repeated @>

// AUTOMATION-1025. RepositoryIdentityTests' real-jj case is the only end-to-end proof that
// a colocated primary, a jj workspace and a git worktree resolve to one repository, and
// it needs jj on PATH. The build job's runner has none, so on CI it never ran.

/// The single-quoted `pre-build-cmd:` the build job hands the reusable workflow, if any.
let private preBuildCmd (yml: string) =
    let m = Regex.Match(yml, @"^\s*pre-build-cmd:\s*'([^']*)'", RegexOptions.Multiline)
    if m.Success then Some m.Groups[1].Value else None

[<Fact>]
let ``the CI build job installs jj before it builds and tests`` () =
    let root = repoRoot ()
    let installer = Path.Combine(root, "scripts", "install-jj.sh")
    test <@ File.Exists installer @>
    test <@ preBuildCmd (ciYml root) = Some "bash scripts/install-jj.sh" @>

[<Fact>]
let ``the nightly replay installs jj with the same script`` () =
    let root = repoRoot ()

    let nightly =
        File.ReadAllText(Path.Combine(root, ".github", "workflows", "nightly-replay.yml"))

    test <@ nightly.Contains "run: bash scripts/install-jj.sh" @>

// AUTOMATION-1695 (ADR-078): CI runs each deterministic simulation on a fixed band of seeds; the
// nightly explores fresh ones for every one of them, ten batches of 10,000.
[<Fact>]
let ``the nightly simulation explores fresh seeds for every simulation CI runs`` () =
    let nightly =
        File.ReadAllText(Path.Combine(repoRoot (), ".github", "workflows", "nightly-simulation.yml"))

    for simulation in
        [ "StoreSimulationTests"
          "SupervisedWorkSimulationTests"
          "DebouncedWorkSimulationTests"
          "FrameSimulationTests" ] do
        test <@ nightly.Contains("--filter-class FsHotWatch.Tests." + simulation) @>

    test <@ nightly.Contains "FSHW_SIM_SEED=$seed FSHW_SIM_HISTORIES=10000" @>
    test <@ nightly.Contains "for batch in $(seq 0 9)" @>

// AUTOMATION-1577 (ADR-074 (b)): the nightly audit reports LOOKUP AGREEMENT from the nightly
// workspace's shadow log, so 0% agreement or a lookup green on a red fails the night.
[<Fact>]
let ``the nightly audit reads lookup agreement from the nightly workspace's shadow log`` () =
    let nightly =
        File.ReadAllText(Path.Combine(repoRoot (), ".github", "workflows", "nightly-replay.yml"))

    test
        <@ nightly.Contains "--shadow-log \"$GITHUB_WORKSPACE/.workspaces/nightly/.fshw/shadow/lookup-verdict.jsonl\"" @>

// AUTOMATION-1680. CI's build job runs `dotnet fantomas <fantomas-paths> --check`, and main went
// red on it three times (c12ac32f, d6457cae, 05d7e16c) over trees both local gates had passed:
// the daemon's `format: true` pass REWRITES an unformatted file during the check rather than
// failing it, so the check certified the rewritten working copy while the commit kept the old
// bytes. The local gates now run CI's own command, read from the workflow, so they cannot drift.

/// The single-quoted `fantomas-paths:` the build job hands the reusable workflow.
let private fantomasPaths (yml: string) =
    let m = Regex.Match(yml, @"^\s*fantomas-paths:\s*'([^']*)'", RegexOptions.Multiline)
    test <@ m.Success @>
    m.Groups[1].Value

[<Fact>]
let ``land-check and ci run CI's exact format check`` () =
    let root = repoRoot ()
    let mise = miseToml root
    // The reusable workflow's "Format check" step, as scripts/ci-linux/steps.sh transcribes it.
    let ciCommand = $"dotnet fantomas %s{fantomasPaths (ciYml root)} --check"

    test <@ runOf mise "fantomas-check" = ciCommand @>
    test <@ dependsOf mise "land-check" |> List.contains "fantomas-check" @>
    test <@ dependsOf mise "ci" |> List.contains "fantomas-check" @>

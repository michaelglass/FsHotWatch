/// `mise run ci` runs two halves through scripts/ci-halves.sh: the full-suite `confirm`,
/// then the integration suite `.fshw.json` keeps out of the daemon's test slot. The
/// script runs the integration half WHATEVER the confirm half did, and ends with one
/// line per half saying what ran and what was reused.
///
/// AUTOMATION-1689: a post-land spot check printed confirm's "reused — this confirm ran no
/// tests" and its config notice "NOT RUN — tests/FsHotWatch.IntegrationTests", then exited
/// 0. The integration suite HAD run (151 passed, macOS); the notice was the declared
/// exclusion. Nothing in the log said which half ran what, so a reader could not tell. Each
/// test below fakes the commands, so it pins the script's contract, not the suites.
///
/// FSHW-25: a third command stops an fshw daemon left running on the workspace before the
/// confirm half, because `confirm --run-once` refuses to run beside one (RunOnceBesideDaemon).
/// A factory check of FSHW-22's attempt 2174 went red on exactly that refusal, and the
/// summary said only "produced no verdict of this run", so the rejection named no cause.
module FsHotWatch.Tests.CiHalvesTests

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch.Tests.RepoTasks
open FsHotWatch.Tests.TestHelpers

/// Start info for `bash <arguments>` with SIGHUP at its default action, whatever the test host
/// inherited. fshw starts its daemon through `nohup` (DetachedLaunch), so under the daemon the host
/// and all it starts can ignore SIGHUP, and bash cannot trap a signal ignored when it started: the
/// script then outlives every hang-up these tests send (FSHW-94). Perl resets it and becomes bash,
/// keeping the pid; bash has no way to do it itself.
let private bashThatCanHangUp (arguments: string list) =
    let start = ProcessStartInfo("perl")
    start.UseShellExecute <- false
    start.ArgumentList.Add "-e"
    start.ArgumentList.Add "$SIG{HUP} = 'DEFAULT'; exec @ARGV or die \"exec: $!\""
    start.ArgumentList.Add "bash"
    List.iter start.ArgumentList.Add arguments
    start

/// How long one run of the script may take. Each takes a few seconds; the rest is for a loaded machine.
/// Far below the 10 minutes after which the hang dump ends the whole suite without a failed test (FSHW-163).
let private scriptLimitMs = 120000

/// `scripts/<name>` through links in `dir`, so that the command line of each process running it names
/// the test it belongs to, also once it has lost its parent. ci-halves.sh starts the recorder from
/// its own directory, so both are linked.
let private scriptIn (dir: string) (name: string) =
    for script in [ "ci-halves.sh"; "record-sighup.pl" ] do
        let link = Path.Combine(dir, script)

        if not (File.Exists link) then
            File.CreateSymbolicLink(link, Path.Combine(repoRoot (), "scripts", script))
            |> ignore

    Path.Combine(dir, name)

/// The directory a factory check has its test reports left in (FSHW-207).
[<Literal>]
let private TestReportsVariable = "FACTORY_TEST_REPORTS"

/// `bashThatCanHangUp`, in `dir` and with the script's scratch directory in it: `tee` names that one.
/// Without the test reports directory of the check that runs these tests: a fake half is not its.
let private bashIn (dir: string) (arguments: string list) =
    let start = bashThatCanHangUp arguments
    start.WorkingDirectory <- dir
    start.Environment["TMPDIR"] <- dir
    start.Environment.Remove TestReportsVariable |> ignore
    start

/// The live processes of the test in `dir`: `root`, those whose command names `dir`, and all their
/// descendants, each with its line of `ps`.
let private processesOf (dir: string) (root: int) : (int * string) list =
    let start =
        ProcessStartInfo("ps", [ "-A"; "-ww"; "-o"; "pid=,ppid=,etime=,stat=,command=" ])

    start.UseShellExecute <- false
    start.RedirectStandardOutput <- true
    use ps = Process.Start start
    let rows = HangEvidence.parsePs (ps.StandardOutput.ReadToEnd())
    ps.WaitForExit()

    let own =
        rows
        |> List.filter (fun (pid, _, line) -> pid = root || line.Contains(dir, StringComparison.Ordinal))
        |> List.map (fun (pid, _, line) -> pid, line)

    own @ List.collect (fun (pid, _) -> HangEvidence.descendants pid rows) own
    |> List.distinctBy fst
    |> List.filter (fun (pid, _) ->
        FsHotWatch.ProcessHelper.isProcessAlive pid
        <> FsHotWatch.ProcessHelper.Liveness.Gone)

/// Kill the test's processes and fail with `what` and the state they were in.
let private failEnding (dir: string) (root: int) (what: string) : 'a =
    let left = processesOf dir root

    // Until none is left: one may start another between the look and the kill.
    let killed () =
        match processesOf dir root with
        | [] -> true
        | found ->
            use killer =
                Process.Start(ProcessStartInfo("kill", "-KILL" :: List.map (fst >> string) found))

            killer.WaitForExit()
            false

    let outcome =
        if waitUntilTrue killed 10000 then
            "now killed"
        else
            "still there 10 s after the first kill"

    let state = left |> List.map snd |> String.concat "\n"
    failwith $"%s{what}. Its processes, %s{outcome} (pid, parent, age, state, command):\n%s{state}"

/// What a run of the script left: its exit code and what it printed.
type private Ended =
    { Code: int
      Stdout: string
      Stderr: string }

/// Whether a run's end came in time.
let private withinLimit (ended: Task) = ended.Wait scriptLimitMs

/// Start `start`, run `meanwhile` (given the started process), and return its result and what the run
/// left once `inTime` says that the process has exited and its output is closed. When `inTime` says
/// it did not end, kill all its processes and fail with their state.
let private runToEnd (inTime: Task -> bool) (dir: string) (start: ProcessStartInfo) (meanwhile: Process -> 'a) =
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true
    use script = Process.Start start
    let stdout = script.StandardOutput.ReadToEndAsync()
    let stderr = script.StandardError.ReadToEndAsync()
    let result = meanwhile script

    // The output too: a process that outlives the script holds it open.
    if not (inTime (Task.WhenAll(script.WaitForExitAsync(), stdout, stderr))) then
        failEnding dir script.Id "the script did not end within its time limit"

    result,
    { Code = script.ExitCode
      Stdout = stdout.Result
      Stderr = stderr.Result }

/// Run the script in `dir` with the three commands; the exit code and everything it printed.
let private runHalvesStopping (dir: string) (confirm: string) (integration: string) (stop: string) =
    let start = bashIn dir [ scriptIn dir "ci-halves.sh"; confirm; integration; stop ]
    let (), ended = runToEnd withinLimit dir start ignore
    ended.Code, ended.Stdout + ended.Stderr

/// A stop command that only leaves a marker: the script must not run it unless a live daemon
/// is registered, and these tests register none.
let private stopThatMarks = "touch stop-ran"

/// Run the script with `stopThatMarks` as its stop command.
let private runHalves (dir: string) (confirm: string) (integration: string) =
    runHalvesStopping dir confirm integration stopThatMarks

/// The summary line the script prints for `half`.
let private summaryOf (half: string) (output: string) =
    output.Split('\n')
    |> Array.filter (fun line -> line.StartsWith($"ci: %s{half} ", StringComparison.Ordinal))
    |> Array.toList

/// A verdict.json with one run and the given suites. `producedAt` is literal text, so a
/// fake confirm can substitute the moment it ran (see `confirmThatRuns`).
let private verdictJson (runId: string) (producedAt: string) (suites: string list) =
    $"""{{ "runId": "%s{runId}", "producedAt": "%s{producedAt}", "outcome": {{ "kind": "green" }},
  "suites": [ %s{String.Join(", ", suites)} ] }}"""

let private suite (project: string) (total: int) =
    $"""{{ "project": "%s{project}", "total": %d{total}, "passed": %d{total}, "failed": 0, "skipped": 0 }}"""

let private reusedSuite (project: string) (total: int) (fromRun: string) =
    $"""{{ "project": "%s{project}", "total": %d{total}, "passed": %d{total}, "failed": 0, "skipped": 0,
  "reusedFrom": {{ "worktree": "/w", "runId": "%s{fromRun}", "earnedAt": "2026-01-01T00:00:00Z", "key": "k" }} }}"""

/// A fake `confirm` that writes `verdict` as THIS run's verdict, stamped now, and exits `code`.
let private confirmThatRuns (dir: string) (verdict: string) (code: int) =
    File.WriteAllText(Path.Combine(dir, "next-verdict.json"), verdict)

    "mkdir -p .fshw && sed \"s/PRODUCED_AT/$(date -u +%Y-%m-%dT%H:%M:%S.1234567Z)/\" next-verdict.json > .fshw/verdict.json"
    + $" && exit %d{code}"

/// A verdict published before this run started: what `confirm` answers an unchanged tree from.
let private earlierVerdict (dir: string) (verdict: string) =
    Directory.CreateDirectory(Path.Combine(dir, ".fshw")) |> ignore
    File.WriteAllText(Path.Combine(dir, ".fshw", "verdict.json"), verdict)

/// A fake integration run: prints MTP's summary block and leaves a marker that it ran.
let private integrationThatRuns (total: int) (failed: int) =
    let code = if failed = 0 then 0 else 2

    $"touch integration-ran && printf 'Test run summary: x\\n  total: %d{total}\\n  failed: %d{failed}\\n' && exit %d{code}"

[<Fact>]
let ``a reused confirm is named as reused, and the integration half still runs`` () =
    withTempDir "ci-halves-reused" (fun dir ->
        earlierVerdict dir (verdictJson "6bf6c9ad" "2026-11-14T05:47:00.0000000Z" [ suite "FsHotWatch.Tests" 8022 ])

        let code, output = runHalves dir "true" (integrationThatRuns 151 0)

        test <@ code = 0 @>
        test <@ File.Exists(Path.Combine(dir, "integration-ran")) @>

        test
            <@
                summaryOf "confirm" output = [ "ci: confirm      REUSED run 6bf6c9ad (2026-11-14T05:47:00.0000000Z) — this ci ran no confirm tests" ]
            @>

        test <@ summaryOf "integration" output = [ "ci: integration  ran 151 tests, 0 failed" ] @>)

[<Fact>]
let ``a confirm that runs is named with the tests it ran and the suites it reused`` () =
    withTempDir "ci-halves-ran" (fun dir ->
        let verdict =
            verdictJson
                "a5c98de0"
                "PRODUCED_AT"
                [ suite "FsHotWatch.Tests" 8022
                  suite "TestPrune.Tests" 1155
                  reusedSuite "TestPrune.Trace.Tests" 576 "11112222" ]

        let code, output =
            runHalves dir (confirmThatRuns dir verdict 0) (integrationThatRuns 151 0)

        test <@ code = 0 @>

        test
            <@
                summaryOf "confirm" output = [ "ci: confirm      ran 9177 tests in run a5c98de0; 1 suite(s) reused from earlier runs: TestPrune.Trace.Tests (run 11112222)" ]
            @>)

[<Fact>]
let ``tests skipped for a machine without file events are counted over both halves`` () =
    withTempDir "ci-halves-no-events" (fun dir ->
        let verdict = verdictJson "a5c98de0" "PRODUCED_AT" [ suite "FsHotWatch.Tests" 10 ]

        let skipping (name: string) =
            $"echo '%s{name}' >> \"${FileEventControl.SkipListVariable}\" && "

        let code, output =
            runHalves
                dir
                (skipping "Pool.owner only" + confirmThatRuns dir verdict 0)
                (skipping "Declared.an edit" + integrationThatRuns 151 0)

        test <@ code = 0 @>

        test
            <@
                summaryOf "file events" output = [ "ci: file events  2 test(s) SKIPPED: this machine delivered no file event (Pool.owner only; Declared.an edit)" ]
            @>)

[<Fact>]
let ``a check that skipped no test for want of file events says so`` () =
    withTempDir "ci-halves-events" (fun dir ->
        let _, output = runHalves dir "true" (integrationThatRuns 151 0)

        test
            <@ summaryOf "file events" output = [ "ci: file events  0 tests skipped for a machine that delivers none" ] @>)

[<Fact>]
let ``a confirm that timed out before any run completed says what it waited for, not zero tests`` () =
    withTempDir "ci-halves-timed-out" (fun dir ->
        let verdict =
            """{ "runId": null, "producedAt": "PRODUCED_AT", "suites": [],
  "outcome": { "kind": "incomplete", "reason": "WaitForComplete timed out: test-prune (Slow.Tests 6m 3s)" } }"""

        let code, output =
            runHalves dir (confirmThatRuns dir verdict 2) (integrationThatRuns 151 0)

        test <@ code = 2 @>

        test
            <@
                summaryOf "confirm" output = [ "ci: confirm      no test run completed; incomplete: WaitForComplete timed out: test-prune (Slow.Tests 6m 3s) — FAILED (exit 2)" ]
            @>)

[<Fact>]
let ``a red confirm still runs the integration half, and the run is red`` () =
    withTempDir "ci-halves-red-confirm" (fun dir ->
        let verdict = verdictJson "deadbeef" "PRODUCED_AT" [ suite "FsHotWatch.Tests" 10 ]

        let code, output =
            runHalves dir (confirmThatRuns dir verdict 1) (integrationThatRuns 151 0)

        test <@ code = 1 @>
        test <@ File.Exists(Path.Combine(dir, "integration-ran")) @>
        test <@ summaryOf "confirm" output = [ "ci: confirm      ran 10 tests in run deadbeef — FAILED (exit 1)" ] @>
        test <@ summaryOf "integration" output = [ "ci: integration  ran 151 tests, 0 failed" ] @>)

[<Fact>]
let ``a confirm that fails before it writes a verdict is not mistaken for a reuse`` () =
    withTempDir "ci-halves-no-verdict" (fun dir ->
        // A stale verdict on disk from earlier: the failing pre-step must not be read as it.
        earlierVerdict dir (verdictJson "6bf6c9ad" "2026-11-14T05:47:00.0000000Z" [ suite "FsHotWatch.Tests" 1 ])

        let code, output = runHalves dir "exit 3" (integrationThatRuns 151 0)

        test <@ code = 3 @>
        test <@ File.Exists(Path.Combine(dir, "integration-ran")) @>

        test
            <@ summaryOf "confirm" output = [ "ci: confirm      produced no verdict of this run — FAILED (exit 3)" ] @>)

[<Fact>]
let ``a red integration suite reds the run`` () =
    withTempDir "ci-halves-red-integration" (fun dir ->
        earlierVerdict dir (verdictJson "6bf6c9ad" "2026-11-14T05:47:00.0000000Z" [ suite "FsHotWatch.Tests" 1 ])

        let code, output = runHalves dir "true" (integrationThatRuns 151 3)

        test <@ code = 2 @>
        test <@ summaryOf "integration" output = [ "ci: integration  ran 151 tests, 3 failed — FAILED (exit 2)" ] @>)

[<Fact>]
let ``an integration half that reports no tests is NOT RUN, and the run is red`` () =
    withTempDir "ci-halves-integration-not-run" (fun dir ->
        earlierVerdict dir (verdictJson "6bf6c9ad" "2026-11-14T05:47:00.0000000Z" [ suite "FsHotWatch.Tests" 1 ])

        // Exit 0 with no test summary: a green that ran nothing must not pass.
        let code, output = runHalves dir "true" "echo nothing here"

        test <@ code = 1 @>

        test
            <@ summaryOf "integration" output = [ "ci: integration  NOT RUN — no test summary in its output (exit 0)" ] @>)

/// The arguments the script gives the integration command after its own, with `reports` as the
/// check's test reports directory.
let private argumentsAdded (dir: string) (reports: string option) =
    File.WriteAllText(
        Path.Combine(dir, "integration.sh"),
        "printf '%s\\n' \"$@\" > arguments; printf '  total: 171\\n  failed: 0\\n'"
    )

    let start =
        bashIn
            dir
            [ scriptIn dir "ci-halves.sh"
              "true"
              "bash integration.sh --no-build"
              stopThatMarks ]

    reports
    |> Option.iter (fun reports -> start.Environment[TestReportsVariable] <- reports)

    let (), ended = runToEnd withinLimit dir start ignore
    test <@ summaryOf "integration" ended.Stdout = [ "ci: integration  ran 171 tests, 0 failed" ] @>

    match File.ReadAllLines(Path.Combine(dir, "arguments")) |> Array.toList with
    | "--no-build" :: added -> added
    | other -> failwith $"the command lost its own argument: %A{other}"

// FSHW-207. The confirm half's reports are fshw's own; this suite runs outside fshw, so a factory
// check had no times for its tests.
[<Fact>]
let ``the integration half leaves its report, named for its project, in the check's reports directory`` () =
    withTempDir "ci-halves-reports" (fun dir ->
        // A space, so that a path the shell splits is seen.
        let reports = Path.Combine(dir, "test reports")

        test
            <@
                argumentsAdded dir (Some reports) = [ "--report-xunit-ctrf"
                                                      "--report-xunit-ctrf-filename"
                                                      "FsHotWatch.IntegrationTests.ctrf.json"
                                                      "--results-directory"
                                                      reports ]
            @>)

[<Fact>]
let ``without a reports directory the integration command runs as given`` () =
    withTempDir "ci-halves-no-reports" (fun dir ->
        test <@ argumentsAdded dir None |> List.isEmpty @>
        test <@ argumentsAdded dir (Some "") |> List.isEmpty @>)

/// A real process standing in for a daemon: `.fshw/daemon.pid` in `dir` names it. Killed
/// when the test ends, whatever the script did to it.
let private withRegisteredDaemon (dir: string) (body: int -> unit) =
    let start = ProcessStartInfo("sleep", "300")
    start.UseShellExecute <- false
    use daemon = Process.Start start
    Directory.CreateDirectory(Path.Combine(dir, ".fshw")) |> ignore
    File.WriteAllText(Path.Combine(dir, ".fshw", "daemon.pid"), string daemon.Id)

    try
        body daemon.Id
    finally
        if not daemon.HasExited then
            daemon.Kill()

        daemon.WaitForExit()

[<Fact>]
let ``a daemon left running on the workspace is stopped before the confirm half runs`` () =
    withTempDir "ci-halves-stops-daemon" (fun dir ->
        withRegisteredDaemon dir (fun pid ->
            let verdict = verdictJson "a5c98de0" "PRODUCED_AT" [ suite "FsHotWatch.Tests" 10 ]
            // The fake confirm refuses as `confirm --run-once` does while the daemon lives.
            let confirm =
                $"kill -0 %d{pid} 2>/dev/null && exit 2; %s{confirmThatRuns dir verdict 0}"

            // Like `fshw stop`, the fake returns once the process has left (bounded at 10 s).
            let stop =
                $"kill %d{pid} && for _ in $(seq 200); do kill -0 %d{pid} 2>/dev/null || break; sleep 0.05; done; touch stop-ran"

            let code, output = runHalvesStopping dir confirm (integrationThatRuns 151 0) stop

            test <@ code = 0 @>
            test <@ File.Exists(Path.Combine(dir, "stop-ran")) @>

            test
                <@
                    summaryOf "daemon" output = [ $"ci: daemon       stopped the fshw daemon (pid %d{pid}) left running on this workspace" ]
                @>

            test <@ summaryOf "confirm" output = [ "ci: confirm      ran 10 tests in run a5c98de0" ] @>))

[<Fact>]
let ``a confirm refused beside a daemon that outlived the stop names the daemon, not a missing verdict`` () =
    withTempDir "ci-halves-refused-beside-daemon" (fun dir ->
        withRegisteredDaemon dir (fun pid ->
            let code, output =
                runHalvesStopping dir "exit 2" (integrationThatRuns 151 0) "exit 1"

            test <@ code = 2 @>
            test <@ File.Exists(Path.Combine(dir, "integration-ran")) @>

            test
                <@
                    summaryOf "daemon" output = [ $"ci: daemon       could not stop the fshw daemon (pid %d{pid}) left running on this workspace: its stop exited 1" ]
                @>

            test
                <@
                    summaryOf "confirm" output = [ $"ci: confirm      confirm --run-once refused: a daemon (pid %d{pid}) is running on this workspace — FAILED (exit 2)" ]
                @>))

[<Fact>]
let ``a pid file naming a process that is gone stops nothing`` () =
    withTempDir "ci-halves-stale-pid" (fun dir ->
        let gone = Process.Start(ProcessStartInfo("true", UseShellExecute = false))
        gone.WaitForExit()
        Directory.CreateDirectory(Path.Combine(dir, ".fshw")) |> ignore
        File.WriteAllText(Path.Combine(dir, ".fshw", "daemon.pid"), string gone.Id)
        earlierVerdict dir (verdictJson "6bf6c9ad" "2026-11-14T05:47:00.0000000Z" [ suite "FsHotWatch.Tests" 1 ])

        let code, output = runHalves dir "true" (integrationThatRuns 151 0)

        test <@ code = 0 @>
        test <@ not (File.Exists(Path.Combine(dir, "stop-ran"))) @>
        test <@ List.isEmpty (summaryOf "daemon" output) @>)

/// FSHW-163: a case that hung held the suite until its hang dump, which named no failed test. The
/// time limit is up here as soon as the half runs. The recorder is found by its command, and the
/// half, in a session of its own, by its parent.
[<Fact>]
let ``a script that never ends fails its test with the state of its processes, and none is left`` () =
    withTempDir "ci-halves-never-ends" (fun dir ->
        let start =
            bashIn
                dir
                [ scriptIn dir "ci-halves.sh"
                  "true"
                  "touch half-started; exec sleep 300"
                  "true" ]

        let limitUp (_: Task) =
            waitUntil (fun () -> File.Exists(Path.Combine(dir, "half-started"))) scriptLimitMs
            false

        let mutable script = 0

        let failure =
            Assert.ThrowsAny<exn>(fun () -> runToEnd limitUp dir start (fun started -> script <- started.Id) |> ignore)

        test <@ failure.Message.Contains "did not end within its time limit" @>
        test <@ failure.Message.Contains "ci-halves.sh true" @>
        test <@ failure.Message.Contains "sleep 300" @>
        test <@ failure.Message.Contains "tee " @>
        test <@ List.isEmpty (processesOf dir script) @>)

/// FSHW-41: mise runs the script in a process group of its own and passes a SIGHUP it gets on
/// to that group, so the signal reaches the script AND the half. Twice a gate died so,
/// with no summary line: a red naming no failing step.
let private hangUpScriptAndHalf = "kill -HUP $PPID; kill -HUP $$"

/// FSHW-94: the nightly replay runs this suite under fshw's daemon, where SIGHUP arrives ignored.
/// An ordinary test run never does, so this test ignores it itself before starting the bash.
[<Fact>]
let ``a script started where SIGHUP is ignored can still be hung up`` () =
    let start = bashThatCanHangUp [ "-c"; "kill -HUP $$; exit 0" ]
    let launch = List.ofSeq start.ArgumentList
    let ignoring = ProcessStartInfo("bash", UseShellExecute = false)

    [ "-c"; "trap '' HUP; exec \"$@\""; "ignoring"; start.FileName ] @ launch
    |> List.iter ignoring.ArgumentList.Add

    use child = Process.Start ignoring
    child.WaitForExit()
    test <@ child.ExitCode = 129 @>

[<Fact>]
let ``a SIGHUP that ends the integration half is named as an infrastructure failure, not a red suite`` () =
    withTempDir "ci-halves-hangup" (fun dir ->
        earlierVerdict dir (verdictJson "6bf6c9ad" "2026-11-14T05:47:00.0000000Z" [ suite "FsHotWatch.Tests" 1 ])

        let code, output = runHalves dir "true" hangUpScriptAndHalf

        // 128 + SIGHUP(1): the script ends by the signal, which mise and the factory's check read.
        test <@ code = 129 @>

        test
            <@
                summaryOf "confirm" output = [ "ci: confirm      REUSED run 6bf6c9ad (2026-11-14T05:47:00.0000000Z) — this ci ran no confirm tests" ]
            @>

        test
            <@
                summaryOf "integration" output = [ "ci: integration  INFRASTRUCTURE FAILURE — killed by SIGHUP before it reported a result" ]
            @>)

[<Fact>]
let ``a red confirm stays red when a SIGHUP then ends the integration half`` () =
    withTempDir "ci-halves-red-then-hangup" (fun dir ->
        let verdict = verdictJson "deadbeef" "PRODUCED_AT" [ suite "FsHotWatch.Tests" 10 ]

        let code, output = runHalves dir (confirmThatRuns dir verdict 1) hangUpScriptAndHalf

        test <@ code = 1 @>
        test <@ summaryOf "confirm" output = [ "ci: confirm      ran 10 tests in run deadbeef — FAILED (exit 1)" ] @>)

/// The script passes a SIGHUP on to the half (FSHW-144), so a half that completes is one that
/// ignores it.
let private hangUpAndSurvive = "trap '' HUP; kill -HUP $PPID; "

[<Fact>]
let ``an integration half that completes through a SIGHUP keeps its own result`` () =
    withTempDir "ci-halves-survives-hangup" (fun dir ->
        earlierVerdict dir (verdictJson "6bf6c9ad" "2026-11-14T05:47:00.0000000Z" [ suite "FsHotWatch.Tests" 1 ])

        let green, _ = runHalves dir "true" (hangUpAndSurvive + integrationThatRuns 151 0)

        let red, output =
            runHalves dir "true" (hangUpAndSurvive + integrationThatRuns 151 3)

        test <@ green = 0 @>
        test <@ red = 2 @>
        test <@ summaryOf "integration" output = [ "ci: integration  ran 151 tests, 3 failed — FAILED (exit 2)" ] @>)

/// FSHW-80: a stand-in for mise, which runs the script in a process group of its own and passes a
/// SIGHUP on to that group. `set -m` gives each background job its own group, so the stand-in
/// leads one and the script another, and neither is the test host's.
///
/// FSHW-146: it looks every 0.1 s whether it was hung up and whether its task has gone, and calls
/// `wait` only then. Bash runs a trap for a signal that arrives just as it enters `wait` only once
/// the `wait` ends, so a stand-in waiting for its task passed the signal on when no task was left.
let private fakeMise =
    "set -m; hung_up=; trap 'hung_up=1' HUP; "
    + "bash \"$SCRIPT\" \"$CONFIRM\" \"$INTEGRATION\" true & task=$!; "
    + "echo $$ > mise.tmp; mv mise.tmp mise.pid; "
    + "while kill -0 $task 2>/dev/null; do "
    + "if [ -n \"$hung_up\" ]; then hung_up=; kill -HUP -- -$task; fi; sleep 0.1; done; "
    + "wait $task"

/// Run the script under `fakeMise` with a half that waits for the signal (it marks itself with
/// `half-started`), run `sender` (a bash command, given the stand-in's pid) once it does, and
/// return the sender's pid and what the gate printed on stdout and on stderr, apart: the merge
/// queue quotes the end of stderr only. `path` goes first on the gate's PATH.
let private hangUpUnderMise (dir: string) (path: string) (confirm: string) (integration: string) sender =
    let start =
        bashIn dir [ "-c"; "set -m; bash -c \"$FAKE_MISE\" fake-mise & wait $!" ]

    start.Environment["FAKE_MISE"] <- fakeMise
    start.Environment["SCRIPT"] <- scriptIn dir "ci-halves.sh"
    start.Environment["CONFIRM"] <- confirm
    start.Environment["INTEGRATION"] <- integration
    start.Environment["PATH"] <- path + ":" + Environment.GetEnvironmentVariable "PATH"

    let mutable started: Process option = None

    try
        let senderPid, ended =
            runToEnd withinLimit dir start (fun gate ->
                if not (waitUntilTrue (fun () -> File.Exists(Path.Combine(dir, "half-started"))) scriptLimitMs) then
                    failEnding dir gate.Id "the half did not start within the time limit"

                let misePid = int (File.ReadAllText(Path.Combine(dir, "mise.pid")))
                let start = ProcessStartInfo("bash", [ "-c"; sender misePid ])
                start.UseShellExecute <- false
                let sender = Process.Start start
                started <- Some sender
                sender.Id)

        senderPid, ended.Stdout, ended.Stderr
    finally
        started
        |> Option.iter (fun sender ->
            if not sender.HasExited then
                sender.Kill(entireProcessTree = true)

            sender.WaitForExit()
            sender.Dispose())

let private halfAwaitingHangUp = "touch half-started; exec sleep 60"

/// Signals the stand-in's whole group, then stays alive. The trailing `:` keeps bash itself
/// running rather than replaced by `sleep`, so its pid and command are the sender's.
let private hangUpGroupAndStay (misePid: int) =
    $"kill -HUP -- -%d{misePid}; sleep 60; :"

[<Fact>]
let ``a SIGHUP mise relays is traced to the process that sent it first`` () =
    withTempDir "ci-halves-sender" (fun dir ->
        let sender, output, _ =
            hangUpUnderMise dir dir "true" halfAwaitingHangUp hangUpGroupAndStay

        let misePid = int (File.ReadAllText(Path.Combine(dir, "mise.pid")))

        test
            <@
                summaryOf "SIGHUP" output = [ $"ci: SIGHUP       sent by pid %d{sender}: bash -c %s{hangUpGroupAndStay misePid}" ]
            @>)

/// FSHW-98: the merge queue joins a gate's stdout and then its stderr and quotes the last 15 lines,
/// so a sender named on stdout alone never reached the log sent back with a hung-up gate. The line
/// must be on stderr whichever half the signal came in.
[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``the SIGHUP line is on stderr too, where the merge queue quotes it`` (duringConfirm: bool) =
    withTempDir "ci-halves-sender-stderr" (fun dir ->
        let confirm, integration =
            if duringConfirm then
                halfAwaitingHangUp, integrationThatRuns 151 0
            else
                "true", halfAwaitingHangUp

        let sender, stdout, stderr =
            hangUpUnderMise dir dir confirm integration hangUpGroupAndStay

        let misePid = int (File.ReadAllText(Path.Combine(dir, "mise.pid")))

        let line =
            $"ci: SIGHUP       sent by pid %d{sender}: bash -c %s{hangUpGroupAndStay misePid}"

        test <@ summaryOf "SIGHUP" stderr = [ line ] @>
        test <@ summaryOf "SIGHUP" stdout = [ line ] @>)

/// FSHW-93: both recorders once said `ready` through one pipe. Recorder 1 still holding it let the
/// script stop waiting before recorder 2 was listening, and the SIGHUP was then blamed on the
/// relay, about half the time on two busy Linux cores. That race needs luck. This test shows the
/// same sharing without it: recorder 1 keeps its pipe open, recorder 2 cannot start, and a script
/// that reads recorder 2's answer from a shared pipe waits for recorder 1 instead.
[<Fact>]
let ``each recorder answers on its own pipe, so one that holds its pipe open cannot answer for the other`` () =
    withTempDir "ci-halves-recorder-pipes" (fun dir ->
        let perl = Path.Combine(dir, "perl")
        File.WriteAllText(perl, "#!/bin/sh\ncase \"$3\" in */own) echo ready; read -r _ ;; esac\nexit 1\n")
        File.SetUnixFileMode(perl, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

        let _, output, _ =
            hangUpUnderMise dir dir "true" halfAwaitingHangUp hangUpGroupAndStay

        test
            <@
                summaryOf "SIGHUP" output = [ "ci: SIGHUP       sender not recorded: no process group the gate watches was signalled" ]
            @>)

[<Fact>]
let ``a SIGHUP during the confirm half names its sender and starts no integration half`` () =
    withTempDir "ci-halves-sender-confirm" (fun dir ->
        let sender, output, _ =
            hangUpUnderMise dir dir halfAwaitingHangUp (integrationThatRuns 151 0) hangUpGroupAndStay

        let misePid = int (File.ReadAllText(Path.Combine(dir, "mise.pid")))

        test
            <@
                summaryOf "SIGHUP" output = [ $"ci: SIGHUP       sent by pid %d{sender}: bash -c %s{hangUpGroupAndStay misePid}" ]
            @>

        test <@ not (File.Exists(Path.Combine(dir, "integration-ran"))) @>)

/// Goes before the recorder's own code (`perl -MOvertakenHangUp`) and stands in for a busy macOS,
/// which keeps one sender per process, not per signal: a signal that arrives before a SIGHUP is
/// handled replaces its sender (5 of 150 when two processes signal together, FSHW-143). The race
/// needs luck, so this holds the SIGHUP until the script stops the recorder, and names the script
/// (the recorder's parent) as the sender when it was stopped by SIGTERM. Bounded at 10 s.
let private overtakenHangUp =
    """package OvertakenHangUp;
use POSIX ();
my $sigaction = \&POSIX::sigaction;
*POSIX::sigaction = sub {
    my ($signal, $action) = @_;
    my $handle = $action->handler;
    $action->handler(sub {
        my ($name, $info) = @_;
        my $stop = '';
        vec($stop, fileno(STDIN), 1) = 1;
        for (1 .. 500) {
            my $pending = POSIX::SigSet->new;
            POSIX::sigpending($pending);
            if ($pending->ismember(POSIX::SIGTERM())) { $info->{pid} = getppid(); last; }
            last if select(my $readable = $stop, undef, undef, 0.02) > 0;
        }
        $handle->($name, $info);
    });
    $sigaction->($signal, $action);
};
1;
"""

/// FSHW-143: the script stopped its recorders with SIGTERM, and one that had not run since the
/// SIGHUP then named the script as its sender.
[<Fact>]
let ``a recorder still to handle the SIGHUP when the script stops it names the sender, not the script`` () =
    withTempDir "ci-halves-sender-overtaken" (fun dir ->
        let perl = Path.Combine(dir, "perl")
        File.WriteAllText(Path.Combine(dir, "OvertakenHangUp.pm"), overtakenHangUp)
        File.WriteAllText(perl, "#!/bin/sh\nPATH=${PATH#*:} exec perl -I\"${0%/*}\" -MOvertakenHangUp \"$@\"\n")
        File.SetUnixFileMode(perl, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

        let sender, output, _ =
            hangUpUnderMise dir dir halfAwaitingHangUp (integrationThatRuns 151 0) hangUpGroupAndStay

        let misePid = int (File.ReadAllText(Path.Combine(dir, "mise.pid")))

        test
            <@
                summaryOf "SIGHUP" output = [ $"ci: SIGHUP       sent by pid %d{sender}: bash -c %s{hangUpGroupAndStay misePid}" ]
            @>)

/// Put `body` first on the gate's PATH as the program `name`, in `dir`.
let private standInFor (dir: string) (name: string) (body: string) =
    let path = Path.Combine(dir, name)
    File.WriteAllText(path, "#!/bin/sh\n" + body)
    File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

/// Run the script with `dir` first on its PATH, leading a process group of its own, so that it
/// starts both recorders. Its exit code and output.
let private runHalvesInOwnGroup (dir: string) (stop: string) =
    let start =
        bashIn dir [ "-c"; "set -m; bash \"$SCRIPT\" true 'echo total: 1' \"$STOP\" & wait $!" ]

    start.Environment["SCRIPT"] <- scriptIn dir "ci-halves.sh"
    start.Environment["STOP"] <- stop
    start.Environment["PATH"] <- dir + ":" + Environment.GetEnvironmentVariable "PATH"
    let (), ended = runToEnd withinLimit dir start ignore
    ended.Code, ended.Stdout + ended.Stderr

/// FSHW-143: a SIGHUP that interrupted the script while it opened a recorder's pipe left the
/// recorder blocked on that pipe for ever, and the script waiting for the recorder. The stand-in
/// for `mkfifo` makes the pipe and then sends the script SIGHUPs without a pause for half a second,
/// which covers every open after it. Stopping a daemon then holds the script for a second, so that
/// the SIGHUPs are over before it waits for its recorders: one more would end that wait and hide the
/// hang.
[<Fact>]
let ``SIGHUPs while the script starts its recorders end the gate`` () =
    withTempDir "ci-halves-hangup-at-start" (fun dir ->
        standInFor
            dir
            "mkfifo"
            ("PATH=${PATH#*:} mkfifo \"$@\" || exit 1\n"
             + "perl -MTime::HiRes=time,usleep -e 'my $end = time + 0.5; usleep 50 while time < $end && kill HUP => $ARGV[0]' \"$PPID\" >/dev/null 2>&1 &\n")

        withRegisteredDaemon dir (fun _ ->
            let code, _ = runHalvesInOwnGroup dir "sleep 1"
            test <@ code = 129 @>))

/// FSHW-143: whatever the recorders do, the gate ends. This one says nothing and never ends.
[<Fact>]
let ``a recorder that never answers does not hold the gate`` () =
    withTempDir "ci-halves-recorder-mute" (fun dir ->
        standInFor dir "perl" "trap '' TERM; exec sleep 300\n"

        let _, output = runHalvesInOwnGroup dir "true"
        test <@ summaryOf "integration" output = [ "ci: integration  ran 1 tests, 0 failed" ] @>)

/// FSHW-143: this one says it is ready and then ignores the script's stop.
[<Fact>]
let ``a recorder that ignores its stop does not hold a hung-up gate`` () =
    withTempDir "ci-halves-recorder-deaf" (fun dir ->
        standInFor dir "perl" "trap '' HUP TERM; echo ready; exec sleep 300\n"

        let _, output, _ =
            hangUpUnderMise dir dir "true" halfAwaitingHangUp hangUpGroupAndStay

        test
            <@
                summaryOf "SIGHUP" output = [ "ci: SIGHUP       sender not recorded: no process group the gate watches was signalled" ]
            @>)

[<Fact>]
let ``a sender that has gone by the time it is looked up is named by pid as exited`` () =
    withTempDir "ci-halves-sender-gone" (fun dir ->
        // Holds the recorder's lookup (the only `ps` call asking for `stat=`) until the sender is
        // gone, so the test does not depend on which of the two is faster. The recorder in the
        // script's own group looks up the stand-in for mise, which is waiting for the script.
        let ps = Path.Combine(dir, "ps")

        File.WriteAllText(
            ps,
            "#!/bin/sh\ncase \"$*\" in *stat=*) for last; do :; done; [ \"$last\" = \"$(cat \"${0%/*}/mise.pid\")\" ] || while kill -0 \"$last\" 2>/dev/null; do sleep 0.02; done ;; esac\nexec /bin/ps \"$@\"\n"
        )

        File.SetUnixFileMode(ps, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

        let sender, output, _ =
            hangUpUnderMise dir dir "true" halfAwaitingHangUp (fun misePid -> $"kill -HUP -- -%d{misePid}")

        test <@ summaryOf "SIGHUP" output = [ $"ci: SIGHUP       sent by pid %d{sender}, which had already exited" ] @>)

[<Fact>]
let ``a SIGHUP sent to mise alone is named as relayed, not blamed on mise`` () =
    withTempDir "ci-halves-sender-relay" (fun dir ->
        let _, output, _ =
            hangUpUnderMise dir dir "true" halfAwaitingHangUp (fun misePid -> $"kill -HUP %d{misePid}")

        let misePid = File.ReadAllText(Path.Combine(dir, "mise.pid")).Trim()

        match summaryOf "SIGHUP" output with
        | [ line ] ->
            test <@ line.StartsWith($"ci: SIGHUP       relayed by pid %s{misePid}: ", StringComparison.Ordinal) @>
            test <@ line.EndsWith("signalled alone, by a process the gate cannot see", StringComparison.Ordinal) @>
        | lines -> failwithf "expected one SIGHUP line, got %A in:\n%s" lines output)

/// `await <step> <condition>` for a test's shell script: repeat the condition until it holds. When it
/// has not after a minute, leave the step's name in `stuck` and end the script. An unbounded loop here
/// once held the test host until its hang dump, 11 minutes later, and named nothing.
let private awaitStep =
    "await() { local end=$((SECONDS + 60)); until eval \"$2\"; do "
    + "if [ $SECONDS -ge $end ]; then echo \"$1\" > stuck.tmp; mv stuck.tmp stuck; exit 1; fi; sleep 0.05; done; }; "

/// `awaitStep`, then a child, `$stopped`, that is stopped and killed when the script ends. The STOP is
/// sent again on every look: macOS loses about 1 in 100 of those sent to a process just forked.
let private stopAChild =
    awaitStep
    + "sleep 300 & stopped=$!; trap 'kill -KILL $stopped 2>/dev/null' EXIT; "
    + "await 'its child to stop' 'kill -STOP $stopped; ps -o stat= -p $stopped | grep -q T'; "

/// Start `start` in `dir` and wait until it has exited and `ended` holds, which processes that
/// outlive it bring about. Fails naming the step when an `await` in its script gave up. The bound is
/// longer than all of one script's `await`s together, so that they give up first.
let private runAwaiting (dir: string) (start: ProcessStartInfo) (ended: unit -> bool) =
    let boundMs = 240000
    let stuck = Path.Combine(dir, "stuck")
    use shell = Process.Start start

    if not (shell.WaitForExit boundMs) then
        failEnding dir shell.Id $"the shell that starts the script had not exited after %d{boundMs} ms"

    if not (waitUntilTrue (fun () -> File.Exists stuck || ended ()) boundMs) then
        failEnding dir shell.Id $"the script had not ended after %d{boundMs} ms"

    if File.Exists stuck then
        failEnding dir shell.Id $"the script gave up waiting for %s{File.ReadAllText(stuck).Trim()}"

/// FSHW-144: the gate's own tests hung it up, through the kernel. When the last member of a
/// process group with a parent in another group of the same session goes, or that parent does, and
/// a member of the group is stopped, the kernel sends the whole group SIGHUP. `Process.Kill` with
/// `entireProcessTree` stops each process it kills, and macOS miscounts the members left when
/// launchd adopts orphans of its own session, where a factory gate runs. That miscount needs
/// launchd's session; the parent going away applies the same rule in any session. So the half
/// stops a child of its own, then ends the stand-in for mise, the parent the gate's group has.
[<Fact>]
let ``a half with a stopped process does not get the gate hung up by the kernel`` () =
    withTempDir "ci-halves-kernel-hangup" (fun dir ->
        let integration =
            stopAChild
            + "await 'the pid of the stand-in for mise' '[ -s mise.pid ]'; "
            + "kill -KILL $(cat mise.pid); "
            // The hang-up, when there is one, comes as the parent exits.
            + "await 'the stand-in for mise to go' '! kill -0 $(cat mise.pid) 2>/dev/null'; sleep 0.2; "
            + integrationThatRuns 151 0

        // The gate outlives its parent here, so its output goes to a file, read once it has ended.
        let start =
            bashIn dir [ "-c"; "set -m; bash -c \"$FAKE_MISE\" fake-mise > gate.out 2>&1 & wait $!" ]

        start.Environment["FAKE_MISE"] <- fakeMise
        start.Environment["SCRIPT"] <- scriptIn dir "ci-halves.sh"
        start.Environment["CONFIRM"] <- "true"
        start.Environment["INTEGRATION"] <- integration

        let output () =
            File.ReadAllText(Path.Combine(dir, "gate.out"))

        runAwaiting dir start (fun () -> not (List.isEmpty (summaryOf "integration" (output ()))))

        test <@ summaryOf "integration" (output ()) = [ "ci: integration  ran 151 tests, 0 failed" ] @>
        test <@ List.isEmpty (summaryOf "SIGHUP" (output ())) @>)

/// FSHW-144: a half is no longer in the gate's process group, so a TERM that stops the gate reaches
/// it only through the script, which must not leave it running.
[<Fact>]
let ``a TERM that stops the gate stops the half too`` () =
    withTempDir "ci-halves-term" (fun dir ->
        let code, _ =
            runHalves dir "true" "echo $$ > half.pid; kill -TERM $PPID; exec sleep 60"

        let half = int (File.ReadAllText(Path.Combine(dir, "half.pid")))

        // 128 + SIGTERM(15)
        test <@ code = 143 @>
        test <@ FsHotWatch.ProcessHelper.isProcessAlive half = FsHotWatch.ProcessHelper.Liveness.Gone @>)

/// FSHW-144: the kernel's own hang-up arrives, on macOS, with the pid of a process that was only
/// exiting, and the gate's line called that process the sender. The recorder runs in a group that
/// has a stopped process and one parent outside it, and that parent is killed.
[<Fact>]
let ``a SIGHUP from the kernel is not blamed on the process that was exiting`` () =
    withTempDir "ci-halves-kernel-sender" (fun dir ->
        let group =
            "trap '' HUP; mkfifo stop; exec 9<>stop; perl \"$RECORDER\" $$ sender <&9 > ready & "
            + stopAChild
            + "await 'the recorder to say ready' '[ -s ready ]'; "
            + "kill -KILL $PPID; "
            + "await 'the recorder to name the sender' '[ -s sender ]'; "
            + "touch finished"

        let start =
            bashIn
                dir
                [ "-c"
                  "set -m; bash -c 'set -m; bash -c \"$GROUP\" & wait' > /dev/null 2>&1 & wait $!" ]

        start.Environment["GROUP"] <- group
        start.Environment["RECORDER"] <- scriptIn dir "record-sighup.pl"
        runAwaiting dir start (fun () -> File.Exists(Path.Combine(dir, "finished")))

        match File.ReadAllLines(Path.Combine(dir, "sender")) with
        | [| pid; sender |] ->
            test <@ pid = "0" @>
            test <@ sender.StartsWith("the kernel", StringComparison.Ordinal) @>
        | lines -> failwithf "expected a pid and a sender, got %A" lines)

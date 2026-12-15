/// A test host that ended without a result must say why where the reader is looking: in
/// `test-rerun`'s own output (FSHW-79). Four runs in one day ended in "no test report,
/// counts unknown", and the cause was only in a log file.
[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.LogGlobalCollectionName)>]
module FsHotWatch.Tests.TestHostAbortTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.ProcessHelper
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.FailureReports
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport

/// What `fshw test-rerun` prints for a `run-tests` reply, and its exit code.
let private rendered (json: string) : string * int =
    CliTests.captureBothStreams (fun () ->
        FsHotWatch.Cli.IpcOutput.renderIpcResult
            FsHotWatch.Cli.ProgressRenderer.Verbose
            (fun _ -> [])
            false
            (Ipc.commandOutputReply "run-tests" json))

let private renderedResult (result: TestResult) : string * int =
    { Results = Map.ofList [ "P", result ]
      Elapsed = TimeSpan.FromSeconds 1.0 }
    |> RunResults.formatTestResultsJson None Map.empty
    |> rendered

let private savedLog = RunLog.Ref.Written "/runs/P.output.log"

[<Fact(Timeout = 60000)>]
let ``a filter with a wildcard in the middle is reported in the host's own words, with no re-run advice`` () =
    // The real host: this test assembly's own runner, which checks its filters before it
    // discovers a test. Its wording and exit code are xUnit's and MTP's, not a fixture's.
    withTempDir "host-refusal" (fun tmpDir ->
        let testHost =
            Path.ChangeExtension(System.Reflection.Assembly.GetExecutingAssembly().Location, null)

        let outcome =
            runProcess testHost "--filter-class *Foo*Bar" tmpDir [] (ProcessBounds.silent (TimeSpan.FromSeconds 50.0))

        let result =
            classifyTestOutcome (ReportRequested(Error "no readable report")) true TimeSpan.Zero outcome

        match result with
        | TestsErrored(HostAbort.RefusedArguments _ as abort) ->
            let text, exitCode = renderedResult result
            test <@ exitCode = 3 @>
            test <@ text.Contains "'*Foo*Bar' is not valid: wildcards may only be at the beginning and/or end" @>
            test <@ not (text.Contains "headroom") @>
            // The 400 lines of usage the host prints after its error stay out.
            test <@ not (text.Contains "--diagnostic") @>

            // A `test-rerun` with no daemon also prints the abort report itself.
            let report =
                formatAbortReport "P" savedLog abort (outputOf outcome) |> String.concat "\n"

            test <@ report.Contains "wildcards may only be at the beginning and/or end" @>
            test <@ not (report.Contains "headroom") @>
            test <@ not (report.Contains "--diagnostic") @>
        | other -> Assert.Fail $"expected a refused command line, got %A{other}")

[<Fact(Timeout = 60000)>]
let ``a host that exits without a report has its last output lines printed by test-rerun`` () =
    withTempDir "host-no-report" (fun tmpDir ->
        let script = Path.Combine(tmpDir, "host.sh")

        File.WriteAllText(
            script,
            "i=1\nwhile [ $i -le 60 ]; do echo \"line $i.\"; i=$((i+1)); done\necho 'shard pool is already in use' >&2\nexit 3\n"
        )

        let config =
            { testConfigNamed "P" with
                Command = "sh"
                Args = script
                ReportVerificationFormat = Ctrf }

        let host = PluginHost.PluginHost.create (Unchecked.defaultof<_>) tmpDir
        host.RegisterHandler(create ":memory:" tmpDir (Some [ config ]) None None None None [])

        let reply = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
        let text, exitCode = rendered (Option.get reply)

        test <@ exitCode = 3 @>
        test <@ text.Contains "test host exited 3 but left no usable report" @>
        test <@ text.Contains "shard pool is already in use" @>
        test <@ text.Contains "| line 60." @>
        // The tail, not the transcript.
        test <@ not (text.Contains "| line 1.") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host that exits without a report and without a word says it wrote nothing`` () =
    for code in [ 3; InvalidCommandLineExitCode ] do
        let text, _ =
            ProcessOutcome.Failed(code, ProcessOutput.Drained "")
            |> classifyTestOutcome (ReportRequested(Error "no readable report")) true TimeSpan.Zero
            |> renderedResult

        test <@ text.Contains $"test host exited %d{code} but left no usable report" @>
        test <@ text.Contains "The test host wrote no output." @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host killed at its timeout without a report has its last output lines printed`` () =
    let output = [ 1..60 ] |> List.map (fun i -> $"line %d{i}.") |> String.concat "\n"

    let text, exitCode =
        renderedResult (TestsTimedOut(output, TimeSpan.FromSeconds 5.0, true, TimeSpan.FromSeconds 5.0))

    test <@ exitCode = 1 @>
    test <@ text.Contains "| line 60." @>
    test <@ not (text.Contains "| line 1.") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a deferred project prints why it did not run`` () =
    let text, exitCode = renderedResult (TestsDeferred "apphost not produced")
    test <@ exitCode = 3 @>
    test <@ text.Contains "| apphost not produced" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a passing project's output is not printed`` () =
    let text, exitCode =
        renderedResult (TestsPassed("chatter", true, TimeSpan.FromSeconds 1.0))

    test <@ exitCode = 0 @>
    test <@ not (text.Contains "chatter") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the ledger entry of a refused command line does not advise a re-run for headroom`` () =
    let detailOf (abort: HostAbort) =
        let results: TestResults =
            { Results = Map.ofList [ "P", TestsErrored abort ]
              Elapsed = TimeSpan.Zero }

        let entry =
            (TestReports.failuresOf (fun _ -> savedLog) (fun _ -> TestReports.ReportedFailures.none) Map.empty results
             |> List.exactlyOne)
                .Entry

        test <@ entry.Message.Contains(HostAbort.reason abort) @>
        Option.defaultValue "" entry.Detail

    test <@ not ((detailOf (HostAbort.RefusedArguments "bad filter")).Contains "headroom") @>
    // Positive control: a host that may have died of load still gets that advice.
    test <@ (detailOf (HostAbort.Ended("test host exited 3", ""))).Contains "headroom" @>

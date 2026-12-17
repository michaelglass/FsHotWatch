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
            classifyTestOutcome (ReportRequested(Error "no readable report")) true TimeSpan.Zero "" outcome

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

/// A host's stdout and stderr are two pipes read by two pumps, and the capture joins
/// their chunks in the order the pumps read them. Under load the stderr pump can read
/// the host's last words before the stdout pump reads stdout's last chunk, so the
/// capture holds them above the stdout lines the host wrote first (FSHW-113: a check at
/// load 23 printed lines 41-60 and not the stderr line written after them).
let private stdoutLines = [ 1..60 ] |> List.map (fun i -> $"line %d{i}.")

let private lastWords = "shard pool is already in use"

let private readStderrFirst =
    stdoutLines.[..29] @ [ lastWords ] @ stdoutLines.[30..] |> String.concat "\n"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an abort's last lines end with the host's stderr even when the capture read it before stdout's last lines`` () =
    let tail = (lastLinesOf readStderrFirst lastWords).Split('\n')

    test <@ Array.last tail = lastWords @>
    test <@ tail.Length = AbortTailLines @>
    test <@ tail.[tail.Length - 2] = "line 60." @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an abort's last lines are the capture's own when it already ends with the host's stderr`` () =
    let inOrder = stdoutLines @ [ lastWords ] |> String.concat "\n"
    let tail = (lastLinesOf inOrder lastWords).Split('\n')

    test <@ tail = Array.ofList (stdoutLines.[41..] @ [ lastWords ]) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an abort's last lines keep a stderr line the capture already holds where the host wrote it`` () =
    // The host complained, then went on writing: its stderr line is in the tail already,
    // so nothing is moved.
    let complainedEarly =
        stdoutLines.[..49] @ [ lastWords ] @ stdoutLines.[50..] |> String.concat "\n"

    let tail = (lastLinesOf complainedEarly lastWords).Split('\n')

    test <@ Array.last tail = "line 60." @>
    test <@ tail |> Array.contains lastWords @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host that exits without a report is quoted with its stderr last, whatever order the pumps read it in`` () =
    let text, _ =
        ProcessOutcome.Failed(3, ProcessOutput.Drained readStderrFirst)
        |> classifyTestOutcome (ReportRequested(Error "no readable report")) true TimeSpan.Zero lastWords
        |> renderedResult

    test <@ text.Contains lastWords @>
    test <@ text.Contains "| line 60." @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host that exits without a report and without a word says it wrote nothing`` () =
    for code in [ 3; InvalidCommandLineExitCode ] do
        let text, _ =
            ProcessOutcome.Failed(code, ProcessOutput.Drained "")
            |> classifyTestOutcome (ReportRequested(Error "no readable report")) true TimeSpan.Zero ""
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

/// The re-run of exactly the tests that ran into a time limit (FSHW-231, ADR-085).
///
/// A test that only ran out of time on a busy machine is no evidence against the code, and one
/// such test used to turn a whole check red. A project that declares
/// `"starvation": { "onTimeout": "rerun-tests" }` gets this instead:
///
///   * its red qualifies only when EVERY failure in its report ended at a time limit: xUnit's
///     own, or a message the project declared (`timeoutMessages`). One failed assertion keeps
///     the red, and nothing is run again. The load decides nothing; it is recorded;
///   * the timed-out tests, and only those, run ONCE more after every other project of the run
///     has finished;
///   * the project passes only when that second run is green and passed each of them. Its report
///     is then the first attempt's with those tests' rows replaced, so the run's scope and
///     counts are what they were;
///   * the run records each such test with both durations and the load during the first
///     attempt, and the verdict carries that record.
module FsHotWatch.TestPrune.TimeoutRerun

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.TestPrune.Starvation

/// A test of the first attempt that ended at a time limit.
type TimedOutTest =
    {
        /// Its name in the report, theory arguments included.
        Name: string
        /// `Class.method`, which the runner's method filter takes.
        Method: string
        Duration: TimeSpan
    }

/// A first attempt whose every failure was a timeout, held back until its re-run.
type FirstAttempt =
    { Output: string
      WasFiltered: bool
      Elapsed: TimeSpan
      Report: string
      Tests: TimedOutTest list }

type Decision =
    /// Run `FirstAttempt.Tests` once more, by themselves, after the rest of the run.
    | Rerun of FirstAttempt
    /// Report the result as it is. `Some` says why a red one is not run again.
    | Report of why: string option

/// Decide what the result of a project that declared `"rerun-tests"` becomes.
let decide (timeoutMessages: string list) (result: TestResult) (reportJson: string option) : Decision =
    match result, reportJson with
    | TestsFailed(output, wasFiltered, elapsed), Some report ->
        match timedOutRows timeoutMessages report with
        | Error why -> Report(Some $"not re-run: %s{why}")
        | Ok rows ->
            let tests =
                rows
                |> List.choose (fun row ->
                    row.FullMethod
                    |> Option.map (fun fullMethod ->
                        { Name = row.Name
                          Method = fullMethod
                          Duration = row.Duration }))

            if tests.Length = rows.Length then
                Rerun
                    { Output = output
                      WasFiltered = wasFiltered
                      Elapsed = elapsed
                      Report = report
                      Tests = tests }
            else
                Report(Some "not re-run: its report does not name the method of every timed-out test")
    | TestsFailed _, None -> Report(Some "not re-run: no report, so nothing shows every failure was a timeout")
    | TestsTimedOut _, _ ->
        Report(Some "not re-run: the whole project ran out of its `timeoutSec`, so no report names the tests that did")
    | TestsPassed _, _
    | TestsErrored _, _
    | TestsDeferred _, _
    | TestsNoMatch _, _ -> Report None

/// The runner arguments that select exactly the timed-out tests. A theory is one method, so
/// each of its cases runs.
let filterArgs (tests: TimedOutTest list) : string =
    let methods =
        tests
        |> List.map _.Method
        |> List.distinct
        |> List.map ProcessHelper.quoteArg
        |> String.concat " "

    $"--filter-method %s{methods}"

/// How a timed-out test came out the second time.
[<RequireQualifiedAccess>]
type SecondRun =
    | Passed of TimeSpan
    | Failed of TimeSpan
    /// The second run's report does not hold it: the run was refused, or its host ended early.
    | NotRun

/// One timed-out test and its two runs.
type TestRecord =
    { Name: string
      First: TimeSpan
      Second: SecondRun }

/// What a run records, and a verdict carries, about a project's re-run tests.
type Record =
    {
        /// Whether the re-run made the project green.
        Passed: bool
        /// The load average while the first attempt ran.
        Load: string
        Tests: TestRecord list
    }

module Record =
    let private seconds (span: TimeSpan) = $"%.1f{span.TotalSeconds}s"

    /// One test and both its runs, as words.
    let describeTest (test: TestRecord) : string =
        let second =
            match test.Second with
            | SecondRun.Passed took -> $"passed alone in %s{seconds took}"
            | SecondRun.Failed took -> $"failed alone after %s{seconds took}"
            | SecondRun.NotRun -> "did not run again"

        $"%s{test.Name} (timed out after %s{seconds test.First}, %s{second})"

    /// Every test, and the load, as words.
    let describe (record: Record) : string =
        let tests = record.Tests |> List.map describeTest |> String.concat ", "
        $"%s{tests}; %s{record.Load} during the first attempt"

    let toJson (record: Record) : JsonObject =
        let testJson (test: TestRecord) : JsonNode =
            let node = JsonObject()
            node["name"] <- JsonValue.Create test.Name
            node["firstMs"] <- JsonValue.Create(int64 test.First.TotalMilliseconds)

            match test.Second with
            | SecondRun.Passed took ->
                node["second"] <- JsonValue.Create "passed"
                node["secondMs"] <- JsonValue.Create(int64 took.TotalMilliseconds)
            | SecondRun.Failed took ->
                node["second"] <- JsonValue.Create "failed"
                node["secondMs"] <- JsonValue.Create(int64 took.TotalMilliseconds)
            | SecondRun.NotRun -> node["second"] <- JsonValue.Create "not-run"

            node

        let node = JsonObject()
        node["passed"] <- JsonValue.Create record.Passed
        node["load"] <- JsonValue.Create record.Load
        node["tests"] <- JsonArray(record.Tests |> List.map testJson |> Array.ofList)
        node

    /// Read `toJson` back; `None` for anything it does not write.
    let tryOfJson (element: JsonElement) : Record option =
        let ms (e: JsonElement) (name: string) =
            TimeSpan.FromMilliseconds(float (e.GetProperty(name).GetInt64()))

        try
            Some
                { Passed = element.GetProperty("passed").GetBoolean()
                  Load = element.GetProperty("load").GetString()
                  Tests =
                    [ for test in element.GetProperty("tests").EnumerateArray() ->
                          { Name = test.GetProperty("name").GetString()
                            First = ms test "firstMs"
                            Second =
                              match test.GetProperty("second").GetString() with
                              | "passed" -> SecondRun.Passed(ms test "secondMs")
                              | "failed" -> SecondRun.Failed(ms test "secondMs")
                              | "not-run" -> SecondRun.NotRun
                              | other -> raise (FormatException $"no such second run: %s{other}") } ] }
        with
        | :? Collections.Generic.KeyNotFoundException
        | :? InvalidOperationException
        | :? FormatException -> None

/// The record's file, beside the project's report.
let pathIn (runDir: string) (project: string) : string =
    Path.Combine(runDir, project + ".timeout-rerun.json")

/// Write `record` beside the project's report. A filesystem refusal is logged: losing the
/// record loses the annotation, never the result.
let write (runDir: string) (project: string) (record: Record) : unit =
    let path = pathIn runDir project

    try
        FsHwPaths.atomicWriteAllText
            path
            ((Record.toJson record).ToJsonString(JsonSerializerOptions(WriteIndented = true)))
    with ex when RunLog.isExpectedFileFailure ex ->
        Logging.warn "test-prune" $"%s{project}: could not write the timeout re-run record %s{path}: %s{ex.Message}"

/// Read a record back; `None` when there is none or it cannot be read.
let tryRead (path: string) : Record option =
    try
        if File.Exists path then
            use doc = JsonDocument.Parse(File.ReadAllText path)
            Record.tryOfJson doc.RootElement
        else
            None
    with
    | :? IOException
    | :? UnauthorizedAccessException
    | :? JsonException -> None

/// What the two attempts of a project come to.
type Conclusion =
    {
        Result: TestResult
        /// The run's report for the project.
        Report: string
        Record: Record
    }

/// Conclude a project from its first attempt and the second run of its timed-out tests. Green
/// only when the second run is green and its report passes every one of them; every other end
/// leaves the project failed.
let conclude (load: Reading) (first: FirstAttempt) (second: TestResult) (secondReport: string option) : Conclusion =
    let rows =
        secondReport
        |> Option.map Flakiness.parseCtrfRows
        |> Option.defaultValue []
        |> List.groupBy _.Name
        |> Map.ofList

    let tests =
        first.Tests
        |> List.map (fun test ->
            { Name = test.Name
              First = test.Duration
              Second =
                match Map.tryFind test.Name rows with
                | None -> SecondRun.NotRun
                | Some runs ->
                    let took =
                        runs |> List.map _.DurationMs |> List.max |> float |> TimeSpan.FromMilliseconds

                    if runs |> List.forall (fun r -> r.Outcome = TestRows.Outcome.Passed) then
                        SecondRun.Passed took
                    else
                        SecondRun.Failed took })

    let everyTestPassed =
        tests
        |> List.forall (fun t ->
            match t.Second with
            | SecondRun.Passed _ -> true
            | SecondRun.Failed _
            | SecondRun.NotRun -> false)

    let elapsed = first.Elapsed + TestResult.elapsed second
    let merged = secondReport |> Option.bind (Ctrf.withRowsOf first.Report)

    let record passed =
        { Passed = passed
          Load = Reading.range load
          Tests = tests }

    let red (output: string) =
        { Result = TestsFailed(output, first.WasFiltered, elapsed)
          Report =
            // A second run that failed without a row for it would merge into a clean report.
            merged
            |> Option.filter (fun json -> Ctrf.trySummary json |> Option.exists (fun s -> s.Failed + s.Other > 0))
            |> Option.defaultValue first.Report
          Record = record false }

    match second, merged with
    | TestsPassed _, Some report when everyTestPassed ->
        let record = record true

        { Result =
            TestsPassed(
                $"%d{tests.Length} test(s) timed out, then passed alone: %s{Record.describe record}",
                first.WasFiltered,
                elapsed
            )
          Report = report
          Record = record }
    // The second run's own output names what is still red; the first's names tests that passed.
    | TestsFailed(output, _, _), Some _ -> red output
    | _ -> red first.Output

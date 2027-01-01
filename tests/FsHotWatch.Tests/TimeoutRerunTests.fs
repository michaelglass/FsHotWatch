/// The re-run of exactly the tests that ran into a time limit (`TimeoutRerun`, FSHW-231):
/// what qualifies, what two attempts come to, and the whole path over a real xUnit host.
module FsHotWatch.Tests.TimeoutRerunTests

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.PluginHost
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.CoverageArtifacts
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport

// ---------------------------------------------------------------------------------------
// What qualifies, and what two attempts come to
// ---------------------------------------------------------------------------------------

/// A report row: its class and method, status, exception and message.
type private Row =
    { Method: string
      Status: string
      Exception: string
      Message: string
      Ms: int }

let private row (name: string) (status: string) =
    { Method = name
      Status = status
      Exception = ""
      Message = ""
      Ms = 10 }

let private timeoutRow (name: string) =
    { row name "failed" with
        Exception = "Xunit.Sdk.TestTimeoutException"
        Message = "Test execution timed out after 60000 milliseconds"
        Ms = 60_000 }

let private waitRow (name: string) =
    { row name "failed" with
        Exception = "System.TimeoutException"
        Message = "System.TimeoutException : the plugin to settle did not happen within 30000 ms" }

let private assertionRow (name: string) =
    { row name "failed" with
        Exception = "Xunit.Sdk.EqualException"
        Message = "Assert.Equal() Failure" }

let private reportOf (rows: Row list) =
    let count status =
        rows |> List.filter (fun r -> r.Status = status) |> List.length

    JsonSerializer.Serialize
        {| results =
            {| summary =
                {| tests = rows.Length
                   passed = count "passed"
                   failed = count "failed"
                   skipped = count "skipped"
                   pending = 0
                   other = 0 |}
               tests =
                rows
                |> List.map (fun r ->
                    {| name = $"A.Slow.%s{r.Method}"
                       status = r.Status
                       duration = r.Ms
                       message = r.Message
                       extra =
                        {| ``type`` = "A.Slow"
                           ``method`` = r.Method.Split('(')[0]
                           ``exception`` = r.Exception |} |}) |} |}

let private failed = TestsFailed("first output", false, TimeSpan.FromSeconds 90.0)
let private passed = TestsPassed("second output", true, TimeSpan.FromSeconds 2.0)

let private load: Starvation.Reading =
    { Cores = 12
      Samples =
        [ { At = DateTime(2026, 12, 30, 18, 0, 0, DateTimeKind.Utc)
            Load = 31.5 } ] }

let private heldBack (rows: Row list) =
    match TimeoutRerun.decide [ @"did not happen within \d+ ms" ] failed (Some(reportOf rows)) with
    | TimeoutRerun.Rerun first -> first
    | TimeoutRerun.Report why -> failwith $"expected a re-run, got %A{why}"

let private reported (result: TestResult) (report: string option) =
    match TimeoutRerun.decide [] result report with
    | TimeoutRerun.Report why -> why
    | TimeoutRerun.Rerun first -> failwith $"expected no re-run, got %A{first.Tests}"

[<Fact>]
let ``a red whose every failure ended at a limit is run again, naming each test, whatever the load`` () =
    let first =
        heldBack
            [ row "quick" "passed"
              timeoutRow "one"
              waitRow "two(x: 1)"
              row "off" "skipped" ]

    test <@ first.Tests |> List.map _.Name = [ "A.Slow.one"; "A.Slow.two(x: 1)" ] @>
    test <@ first.Tests |> List.map _.Method = [ "A.Slow.one"; "A.Slow.two" ] @>
    test <@ first.Tests.Head.Duration = TimeSpan.FromSeconds 60.0 @>

[<Fact>]
let ``one failed assertion beside the timeouts keeps the red and runs nothing again`` () =
    let why = reported failed (Some(reportOf [ timeoutRow "one"; assertionRow "two" ]))
    test <@ why.Value.Contains "an assertion failure is never re-run" @>

[<Fact>]
let ``a red that no report explains is not run again, and says why`` () =
    test <@ (reported failed None).Value.Contains "no report" @>

    let killed =
        TestsTimedOut("", TimeSpan.FromSeconds 600.0, false, TimeSpan.FromSeconds 600.0)

    test <@ (reported killed None).Value.Contains "timeoutSec" @>

    let nameless =
        """{"results":{"summary":{"tests":1,"failed":1},"tests":[{"name":"x","status":"failed","message":"Test execution timed out after 5 milliseconds"}]}}"""

    test <@ (reported failed (Some nameless)).Value.Contains "does not name the method" @>

[<Fact>]
let ``a result that is not a red is never run again`` () =
    for result in
        [ passed
          TestsDeferred "no apphost"
          TestsErrored(HostAbort.NotUsable "crashed")
          TestsNoMatch("", TimeSpan.Zero) ] do
        test <@ reported result None = None @>

[<Fact>]
let ``the filter names each method once, quoted, theory cases together`` () =
    let first =
        heldBack [ timeoutRow "a b(x: 1)"; timeoutRow "a b(x: 2)"; timeoutRow "c" ]

    test <@ TimeoutRerun.filterArgs first.Tests = "--filter-method \"A.Slow.a b\" A.Slow.c" @>

[<Fact>]
let ``every timed-out test passing alone turns the project green, its scope and counts kept`` () =
    let first = heldBack [ row "quick" "passed"; timeoutRow "one"; waitRow "two" ]

    let second =
        reportOf [ { row "one" "passed" with Ms = 1500 }; { row "two" "passed" with Ms = 200 } ]

    let conclusion = TimeoutRerun.conclude load first passed (Some second)

    match conclusion.Result with
    | TestsPassed(output, wasFiltered, elapsed) ->
        test <@ output.Contains "A.Slow.one (timed out after 60.0s, passed alone in 1.5s)" @>
        // The first attempt ran the whole project, and that is what this green covers.
        test <@ not wasFiltered @>
        test <@ elapsed = TimeSpan.FromSeconds 92.0 @>
    | other -> failwith $"expected a pass, got %A{other}"

    test <@ conclusion.Record.Passed @>
    test <@ conclusion.Record.Load = "load 31.5–31.5 on 12 cores" @>

    match Ctrf.tryVerdictReport conclusion.Report with
    | Ok report ->
        let summary = Ctrf.VerdictReport.summary report
        test <@ (summary.Total, summary.Passed, summary.Failed) = (3, 3, 0) @>
    | Error why -> failwith why

[<Fact>]
let ``a test that times out again, fails or does not run again leaves the project red`` () =
    let first = heldBack [ row "quick" "passed"; timeoutRow "one"; timeoutRow "two" ]
    let secondFailed = TestsFailed("second output", true, TimeSpan.FromSeconds 2.0)

    let secondRunOfTwo rows result =
        let conclusion =
            TimeoutRerun.conclude load first result (rows |> Option.map reportOf)

        test <@ not conclusion.Record.Passed @>
        test <@ not (TestResult.verifiedGreen conclusion.Result) @>
        test <@ (Ctrf.trySummary conclusion.Report).Value.Failed > 0 @>
        conclusion.Record.Tests[1].Second

    let limit = TimeSpan.FromSeconds 60.0

    test
        <@
            secondRunOfTwo (Some [ row "one" "passed"; timeoutRow "two" ]) secondFailed = TimeoutRerun.SecondRun.Failed
                limit
        @>

    test <@ secondRunOfTwo (Some [ row "one" "passed" ]) passed = TimeoutRerun.SecondRun.NotRun @>
    test <@ secondRunOfTwo None (TestsDeferred "stale build output") = TimeoutRerun.SecondRun.NotRun @>

[<Fact>]
let ``a second run that failed without a row for it is red, and so is its report`` () =
    let first = heldBack [ timeoutRow "one" ]

    let conclusion =
        TimeoutRerun.conclude
            load
            first
            (TestsFailed("second output", true, TimeSpan.Zero))
            (Some(reportOf [ row "one" "passed" ]))

    test <@ not (TestResult.verifiedGreen conclusion.Result) @>
    test <@ (Ctrf.trySummary conclusion.Report).Value.Failed = 1 @>

[<Fact>]
let ``a report that cannot be read merges into nothing`` () =
    let good = reportOf [ row "one" "passed" ]

    for bad in
        [ "{ not json"
          "[]"
          "{}"
          """{"results": 1}"""
          """{"results":{"summary":{},"tests":[{"status":"passed"}]}}""" ] do
        test <@ Ctrf.withRowsOf bad good = None @>
        test <@ Ctrf.withRowsOf good bad = None @>

[<Fact>]
let ``a record reads back as it was written, and anything else as none`` () =
    withTempDir "timeout-rerun-record" (fun dir ->
        let record: TimeoutRerun.Record =
            { Passed = false
              Load = "load 9.0–31.5 on 12 cores"
              Tests =
                [ { Name = "A.one"
                    First = TimeSpan.FromSeconds 60.0
                    Second = TimeoutRerun.SecondRun.Passed(TimeSpan.FromSeconds 1.0) }
                  { Name = "A.two"
                    First = TimeSpan.FromSeconds 60.0
                    Second = TimeoutRerun.SecondRun.Failed(TimeSpan.FromSeconds 5.0) }
                  { Name = "A.three"
                    First = TimeSpan.FromSeconds 60.0
                    Second = TimeoutRerun.SecondRun.NotRun } ] }

        let path = TimeoutRerun.pathIn dir "P"
        test <@ TimeoutRerun.tryRead path = None @>
        TimeoutRerun.write dir "P" record
        test <@ TimeoutRerun.tryRead path = Some record @>
        let described = TimeoutRerun.Record.describe record
        test <@ described.Contains "A.two (timed out after 60.0s, failed alone after 5.0s)" @>
        test <@ described.Contains "A.three (timed out after 60.0s, did not run again)" @>

        for bad in
            [ "{ torn"
              "{}"
              """{"passed":1,"load":"","tests":[]}"""
              """{"passed":true,"load":"","tests":[{"name":"x","firstMs":1,"second":"maybe"}]}""" ] do
            File.WriteAllText(path, bad)
            test <@ TimeoutRerun.tryRead path = None @>)

/// The re-run step over a scripted launch that passes every test: what the project comes to, what
/// the run collected, and how often it launched. `args` are the project's runner arguments.
let private rerunIn (runDir: string) (args: string) (wasFiltered: bool) =
    let collected = RunSupport.RunCollector()
    let mutable launches = 0

    let config: TestConfig =
        { Project = "P"
          Command = "true"
          Args = args
          Group = "default"
          Environment = []
          FilterTemplate = None
          ClassJoin = " "
          TimeoutSec = Some 60
          ReportVerificationFormat = AutoDetect
          Starvation = Some(Starvation.Declared.TimedOutTests [])
          CheckSkip = None
          NameHungTests = false
          Weight = 1.0
          AlwaysClasses = [] }

    let first =
        { heldBack [ timeoutRow "one" ] with
            WasFiltered = wasFiltered }

    collected.Update(fun c ->
        { c with
            HeldBack = [ RunSupport.HeldBack.TimedOutTests(config, first, load) ] })

    let env: RunGroups.RerunEnv =
        { RepoRoot = runDir
          RunDir = runDir
          Collected = collected
          LogToCtx = ignore
          LaunchSampled = fun _ _ -> failwith "the whole project must not be launched"
          LaunchTests =
            fun _ _ _ ->
                async {
                    launches <- launches + 1
                    return passed, Some(reportOf [ row "one" "passed" ])
                }
          CoveragePathsByProject =
            Map.ofList
                [ "P",
                  { Baseline = Path.Combine(runDir, BaselineName)
                    Partial = Path.Combine(runDir, PartialName)
                    Cobertura = Path.Combine(runDir, CoberturaName)
                    IncludeInRatchet = true
                    ArgsTemplate = ""
                    RuntimeSelection = SelectionMode.RuntimeDecides } ] }

    let results = RunGroups.rerunHeldBackWith env () |> Async.RunSynchronously
    snd (List.exactlyOne results), collected.Read id, launches

[<Fact>]
let ``the coverage a full first attempt did not leave is a coverage failure, not a silent gap`` () =
    withTempDir "timeout-rerun-coverage" (fun dir ->
        let result, collected, _ = rerunIn dir "" false
        test <@ TestResult.verifiedGreen result @>
        test <@ collected.CoverageInputs.IsEmpty @>
        test <@ collected.CoverageFailures |> List.map _.Project = [ "P" ] @>

        // A filtered run owes no full report.
        let _, filtered, _ = rerunIn dir "" true
        test <@ filtered.CoverageFailures.IsEmpty @>)

[<Fact>]
let ``a project whose build output cannot be certified again stays red, and nothing is launched`` () =
    withTempDir "timeout-rerun-stale" (fun dir ->
        // Built an hour ago; its source was edited since.
        let writeAt (path: string) (content: string) (at: DateTime) =
            Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
            File.WriteAllText(path, content)
            File.SetLastWriteTimeUtc(path, at)

        let builtAt = DateTime.UtcNow.AddHours -1.0
        let project = Path.Combine(dir, "Tests")
        let output = Path.Combine(project, "bin", "Debug", "net10.0")

        writeAt
            (Path.Combine(project, "Tests.fsproj"))
            "<Project Sdk=\"Microsoft.NET.Sdk\" />"
            (builtAt.AddMinutes -10.0)

        writeAt (Path.Combine(output, "Tests")) "" builtAt
        writeAt (Path.Combine(output, "Tests.dll")) "" builtAt
        writeAt (Path.Combine(project, "Tests.fs")) "module Tests" (builtAt.AddMinutes 30.0)

        let result, _, launches =
            rerunIn dir "run --project Tests/Tests.fsproj --no-build" false

        test <@ launches = 0 @>
        test <@ not (TestResult.verifiedGreen result) @>

        test
            <@
                TimeoutRerun.tryRead (TimeoutRerun.pathIn dir "P")
                |> Option.map (fun r -> r.Passed, r.Tests |> List.map _.Second) = Some(
                    false,
                    [ TimeoutRerun.SecondRun.NotRun ]
                )
            @>)

[<Fact>]
let ``a pass whose report cannot be written stays red, as the report on disk says`` () =
    withTempDir "timeout-rerun-unwritable" (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "P" + Ctrf.ReportSuffix)) |> ignore
        let result, _, launches = rerunIn dir "" false
        test <@ launches = 1 @>
        test <@ not (TestResult.verifiedGreen result) @>
        test <@ TimeoutRerun.tryRead (TimeoutRerun.pathIn dir "P") = None @>)

// ---------------------------------------------------------------------------------------
// The whole path, over the xUnit v4 fixture's real host
// ---------------------------------------------------------------------------------------

/// What one `run-tests` over the fixture left.
type private Ran =
    {
        Status: string
        RunDir: string
        /// The fixture tests that ran, in order, over both launches.
        Tests: string list
        Baseline: string
    }

/// Run the fixture's `TimingOut` class through the plugin with `env` on top of a time limit it
/// runs into. The host writes a coverage report too, through a stand-in for the collector: the
/// script writes one for each launch, whose covered line is the launch's number.
let private runFixture (declared: Starvation.Declared option) (env: (string * string) list) : Ran =
    let root = isolatedRoot ()
    let repoRoot = FsHotWatch.TestRoots.RepositoryTree.root ()
    let fixtureDir = Path.Combine(repoRoot, "tests", "Fixtures", "Xunit4RunnerFixture")
    let fixtureProject = Path.Combine(fixtureDir, "Xunit4RunnerFixture.fsproj")

    let apphost =
        Path.Combine(fixtureDir, "bin", "Debug", "net10.0", "Xunit4RunnerFixture")

    let ran = Path.Combine(root, "ran.txt")
    let script = Path.Combine(root, "runner.sh")

    // The project file comes first, for runner detection, and `--cov <path>` last: the host
    // knows neither. A launch with no filter of its own is narrowed to the one class.
    File.WriteAllText(
        script,
        $"shift\n\
          filter='--filter-class Xunit4RunnerFixture.Tests+TimingOut'\n\
          n=$(ls '%s{root}'/launch.* 2>/dev/null | wc -l)\n\
          n=$((n + 1)); touch '%s{root}'/launch.$n\n\
          for a in \"$@\"; do\n\
            shift\n\
            case \"$a\" in\n\
              --cov=*) printf '<coverage><packages><package name=\"C\"><classes><class name=\"C\" filename=\"C.fs\"><lines><line number=\"%%s\" hits=\"1\" /></lines></class></classes></package></packages></coverage>' $n > \"${{a#--cov=}}\"; continue ;;\n\
              --filter-method) filter='' ;;\n\
            esac\n\
            set -- \"$@\" \"$a\"\n\
          done\n\
          exec '%s{apphost}' $filter \"$@\"\n"
    )

    let config: TestConfig =
        { Project = "Fixture.Tests"
          Command = "sh"
          Args = $"\"%s{script}\" \"%s{fixtureProject}\""
          Group = "default"
          Environment =
            [ "FSHW_FIXTURE_TIMEOUT", Path.Combine(root, "timed-out-once")
              "FSHW_FIXTURE_RAN", ran ]
            @ env
          FilterTemplate = None
          ClassJoin = " "
          TimeoutSec = Some 240
          ReportVerificationFormat = AutoDetect
          Starvation = declared
          CheckSkip = None
          NameHungTests = false
          Weight = 1.0
          AlwaysClasses = [] }

    let baseline = Path.Combine(root, "coverage", BaselineName)

    let coveragePaths _ =
        Some
            { Baseline = baseline
              Partial = Path.Combine(root, "coverage", PartialName)
              Cobertura = Path.Combine(root, "coverage", CoberturaName)
              IncludeInRatchet = true
              ArgsTemplate = "\"--cov={output}\""
              RuntimeSelection = SelectionMode.RuntimeDecides }

    let host = PluginHost.create (Unchecked.defaultof<_>) root

    host.RegisterHandler(
        create (Path.Combine(root, "tp.db")) root (Some [ config ]) None None None (Some coveragePaths) []
    )

    let reply = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
    let project = (JsonNode.Parse reply.Value).["projects"].[0]

    { Status = project.["status"].GetValue<string>()
      RunDir = Directory.GetDirectories(Ctrf.reportsDir root) |> Array.exactlyOne
      Tests = File.ReadAllLines ran |> List.ofArray
      Baseline = baseline }

let private timedOutTests = Some(Starvation.Declared.TimedOutTests [])

let private recordOf (ran: Ran) =
    TimeoutRerun.tryRead (TimeoutRerun.pathIn ran.RunDir "Fixture.Tests")

let private limited =
    "Xunit4RunnerFixture.Tests+TimingOut.runs into its limit, when asked"

[<Fact(Timeout = 300_000)>]
let ``a test that times out once and then passes gives green, run again by itself and named with both durations`` () =
    let ran = runFixture timedOutTests []
    test <@ ran.Status = "passed" @>
    // Its neighbour ran once: the second launch held the timed-out test alone.
    test <@ ran.Tests |> List.countBy id |> Set.ofList = set [ "limited", 2; "neighbour", 1 ] @>
    test <@ List.last ran.Tests = "limited" @>

    match recordOf ran with
    | Some { Passed = true
             Load = load
             Tests = [ { Name = name
                         First = first
                         Second = TimeoutRerun.SecondRun.Passed _ } ] } ->
        test <@ name = limited @>
        test <@ first >= TimeSpan.FromSeconds 5.0 @>
        test <@ load.Contains "cores" @>
    | other -> failwith $"expected one test passed alone, got %A{other}"

    // The run's report is the whole project's, and is evidence for a verdict.
    match Ctrf.tryReadVerdictReport "r" (Path.Combine(ran.RunDir, "Fixture.Tests" + Ctrf.ReportSuffix)) with
    | Some report -> test <@ (report.Summary.Total, report.Summary.Passed, report.Summary.Failed) = (2, 2, 0) @>
    | None -> failwith "the merged report is not verdict evidence"

    // Both launches' coverage is graded: line 1 from the first, line 2 from the second.
    let graded =
        FsHotWatch.Coverage.Judgement.reportsForRun
            (Guid.ParseExact(Path.GetFileName ran.RunDir, "N"))
            (FsHotWatch.Coverage.Judgement.CoverageReports.OfRun(
                Path.GetFullPath(Path.Combine(ran.RunDir, "..", "..", "..")),
                [ "Fixture.Tests" ]
            ))

    match graded with
    | FsHotWatch.Coverage.Judgement.CoverageReports.Named paths ->
        let lines =
            paths |> List.map (fun p -> (File.ReadAllText p).Contains "number=\"1\"")

        test <@ lines = [ true; false ] @>
    | other -> failwith $"expected named reports, got %A{other}"

    test <@ (File.ReadAllText ran.Baseline).Contains "number=\"1\"" @>

[<Fact(Timeout = 300_000)>]
let ``a test that times out both times gives red`` () =
    let ran = runFixture timedOutTests [ "FSHW_FIXTURE_TIMEOUT_AGAIN", "1" ]
    test <@ ran.Status = "failed" @>
    test <@ ran.Tests |> List.filter ((=) "limited") |> List.length = 2 @>

    match recordOf ran with
    | Some { Passed = false
             Tests = [ { Second = TimeoutRerun.SecondRun.Failed _ } ] } -> ()
    | other -> failwith $"expected one test failed again, got %A{other}"

[<Fact(Timeout = 300_000)>]
let ``a failed assertion beside the timeout gives red without a second run`` () =
    let ran = runFixture timedOutTests [ "FSHW_FIXTURE_FAILS", "1" ]
    test <@ ran.Status = "failed" @>
    test <@ ran.Tests |> List.filter ((=) "limited") |> List.length = 1 @>
    test <@ recordOf ran = None @>

[<Fact(Timeout = 300_000)>]
let ``a project that declared nothing keeps its red, however briefly its test ran over`` () =
    let ran = runFixture None []
    test <@ ran.Status = "failed" @>
    test <@ ran.Tests |> List.filter ((=) "limited") |> List.length = 1 @>

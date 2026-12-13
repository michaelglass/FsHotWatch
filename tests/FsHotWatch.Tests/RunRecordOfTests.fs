/// AUTOMATION-2043: every `check`/`confirm` invocation leaves one line in
/// `.fshw/runs.jsonl`. These tests drive the real bracket (`withRunHooksCommandUsingSignals`)
/// with an action that publishes a verdict the way a transport does, and read the line it
/// left: a green run, a red compile, a gate run, a signalled run, and a run killed before
/// its finalizer, which the next invocation records from its claim.
module FsHotWatch.Tests.RunRecordOfTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.RunRecords
open FsHotWatch.Cli
open FsHotWatch.Cli.Program
open FsHotWatch.Cli.IpcParsing
open FsHotWatch.Tests.TestHelpers

let private freshRoot () =
    let path = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-run-records"
    Directory.CreateDirectory path |> ignore
    path

let private config = defaultTestConfig ()

let private noSignals =
    fun (_: RunSignal) (_: unit -> unit) (_: int -> unit) ->
        { new IDisposable with
            member _.Dispose() = () }

let private verdictOf
    (command: Verdict.Command)
    (scope: TestScope)
    (outcome: Verdict.Outcome)
    (exitCode: int)
    (plugins: Verdict.PluginVerdict list)
    (runs: Verdict.RunSuites list)
    (invocationId: string)
    (root: string)
    =
    Verdict.create
        command
        (BaselineFixtures.reportOf scope)
        (TreeHash.compute root [])
        (Some [])
        outcome
        exitCode
        plugins
        runs
        Verdict.CheckComparison.notRecorded
        []
        ProjectModelFixtures.available
        (fun _ -> Map.empty)
    |> Verdict.withAttribution
        { Hooks =
            [ { Scope = "run.beforeRun"
                StepIndex = 1
                StepCount = 1
                Command = "gate-lock acquire"
                ElapsedMs = 700L
                Outcome = "ok" } ]
          TimingSpans =
            [ { Scope = "plugin.build"
                StartOffsetMs = 0L
                ElapsedMs = 4L
                Detail = None }
              { Scope = "plugin.test-prune"
                StartOffsetMs = 4L
                ElapsedMs = 6L
                Detail = None } ]
          RefusedEvidence = []
          ObservedElapsedMs = Some 10L
          InvocationId = Some invocationId }

let private ok (name: string) : Verdict.PluginVerdict =
    { Name = name
      Outcome = Verdict.PluginOutcome.Ok
      ElapsedMs = Some 5L
      Summary = None }

let private failing (name: string) (summary: string) : Verdict.PluginVerdict =
    { Name = name
      Outcome = Verdict.PluginOutcome.Fail
      ElapsedMs = Some 5L
      Summary = Some summary }

let private green command invocationId root =
    verdictOf
        command
        (FullSuite(2, None))
        (Verdict.Green BaselineFixtures.baseline)
        0
        [ ok "build"; ok "test-prune" ]
        []
        invocationId
        root

let private records (root: string) = read (recordPath root)

let private finishedOnly (root: string) =
    records root
    |> List.choose (function
        | RunRecord.Finished r -> Some r
        | RunRecord.Killed _ -> None)

/// Publish a verdict as a transport does, then outlast its spans: the bracket keeps only
/// the spans inside the wall time it observed on the real clock.
[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
let private publishAndOutlast (root: string) (verdict: Verdict.Verdict) =
    Verdict.write root verdict
    Threading.Thread.Sleep 20

[<Fact(Timeout = 30000)>]
let ``a green check leaves one record of its phases, queue and tests`` () =
    let root = freshRoot ()
    let mutable id = ""

    let code =
        withRunHooksCommandUsingSignals
            RunRecordOf.Caller.unnamed
            noSignals
            Verdict.Check
            root
            config
            (fun invocation ->
                id <- invocation.Id
                green Verdict.Check invocation.Id root |> publishAndOutlast root
                0)

    test <@ code = 0 @>

    match finishedOnly root with
    | [ r ] ->
        test <@ r.RunId = id && r.Trigger = Trigger.Check && r.Command = "check" @>
        test <@ r.Host = Environment.MachineName @>
        test <@ r.Outcome = Outcome.Green @>
        test <@ r.Queue.BeforeRunMs = 700L @>

        test
            <@
                r.Phases = [ { Scope = "plugin.test-prune"; Ms = 6L }
                             { Scope = "plugin.build"; Ms = 4L } ]
            @>

        test <@ r.Tests.Scope = TestScope.Full 2 @>
        test <@ r.EndedAt >= r.StartedAt @>
    | other -> failwith $"expected one finished record, got %A{other}"

/// FSHW-15: the bracket records the caller it is handed, not the environment of the
/// process it runs in. A test host started by a gate inherits `FSHW_RUN_TRIGGER=gate`;
/// read there, every check these tests drive was recorded as the gate's.
[<Fact(Timeout = 30000)>]
let ``a run records the trigger and queue wait its caller named`` () =
    let root = freshRoot ()

    let caller: RunRecordOf.Caller =
        { Trigger = Some Trigger.Land
          WaitMs = Some 1500L }

    withRunHooksCommandUsingSignals caller noSignals Verdict.Check root config (fun invocation ->
        green Verdict.Check invocation.Id root |> Verdict.write root
        0)
    |> ignore

    test
        <@
            finishedOnly root |> List.map (fun r -> r.Trigger, r.Command, r.Queue.CallerMs) = [ Trigger.Land,
                                                                                                "check",
                                                                                                Some 1500L ]
        @>

[<Fact(Timeout = 30000)>]
let ``a red compile is recorded as a compile error in the build phase`` () =
    let root = freshRoot ()

    withRunHooksCommandUsingSignals RunRecordOf.Caller.unnamed noSignals Verdict.Check root config (fun invocation ->
        verdictOf
            Verdict.Check
            (NoTestsRun NoTestsReason.NoRunYet)
            Verdict.Red
            1
            [ failing "build" "error FS0001: type mismatch"; ok "test-prune" ]
            []
            invocation.Id
            root
        |> Verdict.write root

        1)
    |> ignore

    test <@ finishedOnly root |> List.map _.Outcome = [ Outcome.Red("build", FailureClass.CompileError) ] @>

[<Fact(Timeout = 30000)>]
let ``a confirm is a gate run`` () =
    let root = freshRoot ()

    withRunHooksCommandUsingSignals RunRecordOf.Caller.unnamed noSignals Verdict.Confirm root config (fun invocation ->
        green Verdict.Confirm invocation.Id root |> Verdict.write root
        0)
    |> ignore

    test <@ finishedOnly root |> List.map (fun r -> r.Trigger, r.Command) = [ Trigger.Gate, "confirm" ] @>

[<Fact(Timeout = 30000)>]
let ``a signalled run is recorded once, with the signal's code`` () =
    let root = freshRoot ()
    let captured: (RunSignal * (unit -> unit)) option ref = ref None

    let capture =
        fun (signal: RunSignal) (finalize: unit -> unit) (_: int -> unit) ->
            captured.Value <- Some(signal, finalize)

            { new IDisposable with
                member _.Dispose() = () }

    withRunHooksCommandUsingSignals RunRecordOf.Caller.unnamed capture Verdict.Check root config (fun _ ->
        match captured.Value with
        | Some(signal, finalize) -> onRunSignal signal finalize ignore 130
        | None -> failwith "no signal finalizer"

        0)
    |> ignore

    test <@ finishedOnly root |> List.map _.Outcome = [ Outcome.Signalled 130 ] @>

[<Fact(Timeout = 30000)>]
let ``a run killed before its finalizer is recorded as killed by the next invocation, once`` () =
    let root = freshRoot ()

    // A process that has exited: its pid is dead, as a SIGKILLed check's is.
    let deadPid =
        use p = Diagnostics.Process.Start("true")
        p.WaitForExit()
        p.Id

    let claim: RunClaim.Claim =
        { InvocationId = "killed-run"
          Pid = deadPid
          Host = Environment.MachineName
          Command = "confirm"
          StartedAtUtc = DateTime.UtcNow.AddMinutes -10.0 }

    Directory.CreateDirectory(RunClaim.dirPath root) |> ignore
    File.WriteAllText(Path.Combine(RunClaim.dirPath root, "killed-run.json"), RunClaim.serialize claim)

    let check () =
        withRunHooksCommandUsingSignals
            RunRecordOf.Caller.unnamed
            noSignals
            Verdict.Check
            root
            config
            (fun invocation ->
                green Verdict.Check invocation.Id root |> Verdict.write root
                0)
        |> ignore

    check ()
    check ()

    let shapes =
        records root
        |> List.map (function
            | RunRecord.Killed k -> $"killed:%s{k.RunId}:%s{k.Command}:%d{k.Pid}"
            | RunRecord.Finished f -> $"finished:%s{f.Command}")

    test <@ shapes = [ $"killed:killed-run:confirm:%d{deadPid}"; "finished:check"; "finished:check" ] @>

[<Fact>]
let ``a caller names the trigger; an unknown name falls back to the verb's`` () =
    let caller (value: string) =
        RunRecordOf.Caller.ofEnvironment (fun (name: string) -> if name = Trigger.EnvVar then value else null)

    test <@ RunRecordOf.triggerOf (caller "land") Verdict.Confirm = Trigger.Land @>
    test <@ RunRecordOf.triggerOf (caller " GATE ") Verdict.Check = Trigger.Gate @>
    test <@ RunRecordOf.triggerOf (caller "lunch") Verdict.Check = Trigger.Check @>
    test <@ RunRecordOf.triggerOf (caller null) Verdict.Confirm = Trigger.Gate @>

[<Fact>]
let ``a red's class comes from the most specific evidence`` () =
    let root = freshRoot ()

    let classOf plugins =
        verdictOf Verdict.Check (FullSuite(2, None)) Verdict.Red 1 plugins [] "inv" root
        |> RunRecordOf.failureOf

    test <@ classOf [ ok "build"; failing "test-prune" "2 failed" ] = ("test-prune", FailureClass.TestFailure) @>

    test
        <@
            classOf
                [ ok "build"
                  failing "test-prune" "test host was KILLED by SIGKILL (exit 137)" ] = ("test-prune",
                                                                                         FailureClass.OutOfMemory)
        @>

    test <@ classOf [ failing "lint" "3 findings" ] = ("lint", FailureClass.Unclassified) @>

[<Fact(Timeout = 30000)>]
let ``each launched project's wall, CPU and peak RSS come from its profile`` () =
    let root = freshRoot ()
    let runId = Guid.NewGuid()
    let dir = Ctrf.runDir root runId

    let profile =
        TestPrune.Profile.start
            dir
            "Core.Tests"
            None
            4
            (fun () -> None)
            (fun _ -> Some 1500.0)
            Threading.Timeout.InfiniteTimeSpan

    let sizes = Collections.Generic.Queue<int64 option>([ Some 400L; Some 1200L ])
    TestPrune.Profile.trackRss profile (fun () -> sizes.Dequeue())
    TestPrune.Profile.spawned profile 4242
    TestPrune.Profile.sampleNow profile
    TestPrune.Profile.sampleNow profile
    TestPrune.Profile.finish profile "passed" (Ok [])

    let v =
        verdictOf
            Verdict.Check
            (FullSuite(1, None))
            (Verdict.Green BaselineFixtures.baseline)
            0
            [ ok "test-prune" ]
            [ { RunId = Some runId; Suites = [] } ]
            "inv"
            root

    match RunRecordOf.projectsOf root v with
    | [ p ] ->
        test <@ p.Project = "Core.Tests" && p.Result = "passed" @>
        test <@ p.CpuMs = Some 1500.0 && p.PeakRssBytes = Some 1200L @>
    | other -> failwith $"expected one project, got %A{other}"

// `fshw runs`

let private noon = DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc)

[<Fact>]
let ``--since reads a span back from now or a UTC date`` () =
    test <@ RunsReport.parseSince noon "90m" = Ok(noon.AddMinutes -90.0) @>
    test <@ RunsReport.parseSince noon "6h" = Ok(noon.AddHours -6.0) @>
    test <@ RunsReport.parseSince noon "7d" = Ok(noon.AddDays -7.0) @>

    test <@ RunsReport.parseSince noon "2026-11-29" = Ok(DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc)) @>

    test <@ RunsReport.parseSince noon "2026-11-29T06:30Z" = Ok(DateTime(2026, 11, 29, 6, 30, 0, DateTimeKind.Utc)) @>

    test <@ Result.isError (RunsReport.parseSince noon "yesterday") @>

[<Fact(Timeout = 30000)>]
let ``the report lists each run and sums outcomes, wall and queue`` () =
    let root = freshRoot ()

    withRunHooksCommandUsingSignals RunRecordOf.Caller.unnamed noSignals Verdict.Check root config (fun invocation ->
        green Verdict.Check invocation.Id root |> publishAndOutlast root
        0)
    |> ignore

    let killed =
        RunRecord.Killed
            { RunId = "k"
              Workspace = root
              Command = "confirm"
              StartedAt = noon
              FoundAt = noon.AddMinutes 5.0
              Pid = 77
              Host = "box" }

    let lines = RunsReport.report (records root @ [ killed ])

    test <@ lines.Length = 5 @>

    test
        <@
            lines[0].Contains "check"
            && lines[0].Contains "green"
            && lines[0].Contains "full 2"
        @>

    test <@ lines[1].Contains "KILLED: pid 77 on box" @>
    test <@ lines[3] = "2 run(s): 1 green, 1 killed" @>
    test <@ lines[4].Contains "queued 0.7s" @>
    test <@ RunsReport.report [] = [ "no runs recorded in .fshw/runs.jsonl" ] @>
    test <@ RunsReport.jsonLines [ killed ] |> List.map tryParseLine = [ Some killed ] @>

[<Fact>]
let ``every outcome and scope has its words in the table`` () =
    test <@ RunsReport.describeOutcome Outcome.Green = "green" @>
    test <@ RunsReport.describeOutcome (Outcome.Red("build", FailureClass.CompileError)) = "red build:compile-error" @>
    test <@ RunsReport.describeOutcome (Outcome.Incomplete "x") = "incomplete" @>
    test <@ RunsReport.describeOutcome (Outcome.ModelUnavailable "x") = "model-unavailable" @>
    test <@ RunsReport.describeOutcome (Outcome.Signalled 143) = "signalled 143" @>
    test <@ RunsReport.describeOutcome (Outcome.Errored "x") = "errored" @>

    let finished scope phases callerMs =
        RunRecord.Finished
            { RunId = "r"
              Workspace = "/repo"
              Host = "box"
              Trigger = Trigger.Land
              Command = "confirm"
              StartedAt = noon
              EndedAt = noon.AddSeconds 90.0
              Queue =
                { BeforeRunMs = 1000L
                  CallerMs = callerMs }
              Phases = phases
              Projects = []
              Tests =
                { Scope = scope
                  Executed = 4
                  SuitesExecuted = 1
                  SuitesReused = 2 }
              Builds = []
              FilesChanged = 1
              Outcome = Outcome.Green }

    let impact =
        RunsReport.line (
            finished (RunRecords.TestScope.ImpactFiltered(2, 9)) [ { Scope = "plugin.build"; Ms = 4000L } ] (Some 2000L)
        )

    test
        <@
            impact.Contains "land"
            && impact.Contains "on box"
            && impact.Contains "impact 2/9, 4 run, 2 reused"
        @>

    test
        <@
            impact.Contains "queue    3.0s"
            && impact.Contains "most time in plugin.build 4.0s"
        @>

    test <@ (RunsReport.line (finished (RunRecords.TestScope.NoTests "none") [] None)).Contains "no tests" @>
    test <@ (RunsReport.line (finished (RunRecords.TestScope.Unknown "?") [] None)).Contains "scope unknown" @>
    test <@ Result.isError (RunsReport.parseSince noon "5") @>
    test <@ Result.isError (RunsReport.parseSince noon "-3h") @>

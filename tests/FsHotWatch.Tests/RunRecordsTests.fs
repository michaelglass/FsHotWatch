module FsHotWatch.Tests.RunRecordsTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.BuildTimings
open FsHotWatch.RunRecords

// The record exists to be READ BACK across a week of runs, so the property under test
// is the round trip: a record written is the record read, and a damaged line costs that
// line only.

let private at (text: string) =
    DateTime.Parse(text, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind)

let private green: FinishedRun =
    { RunId = "inv-1"
      Workspace = "/repo"
      Host = "box"
      Trigger = Trigger.Check
      Command = "check"
      StartedAt = at "2026-11-30T09:00:00.0000000Z"
      EndedAt = at "2026-11-30T09:01:30.0000000Z"
      Queue =
        { BeforeRunMs = 1200L
          CallerMs = Some 45000L }
      Phases =
        [ { Scope = "plugin.test-prune"
            Ms = 60000L }
          { Scope = "plugin.build"; Ms = 20000L } ]
      Projects =
        [ { Project = "Core.Tests"
            WallMs = 41000L
            CpuMs = Some 90500.5
            PeakRssBytes = Some 812000000L
            Result = "passed" }
          { Project = "Web.Tests"
            WallMs = 12000L
            CpuMs = None
            PeakRssBytes = None
            Result = "passed" } ]
      Tests =
        { Scope = TestScope.ImpactFiltered(2, 9)
          Executed = 311
          SuitesExecuted = 2
          SuitesReused = 1 }
      Builds =
        [ { EndedAt = at "2026-11-30T09:00:40.0000000Z"
            RestoreMs = Some 900L
            Compile = [ { Project = "Core"; Ms = 14000L }; { Project = "Web"; Ms = 3000L } ] }
          { EndedAt = at "2026-11-30T09:01:00.0000000Z"
            RestoreMs = None
            Compile = [] } ]
      FilesChanged = 3
      Outcome = Outcome.Green }

let private roundTrips (record: RunRecord) =
    test <@ tryParseLine (toJsonLine record) = Some record @>

[<Fact>]
let ``a green run reads back as written`` () = roundTrips (RunRecord.Finished green)

[<Fact>]
let ``a red compile reads back with its phase and class`` () =
    roundTrips (
        RunRecord.Finished
            { green with
                Trigger = Trigger.Gate
                Command = "confirm"
                Tests =
                    { green.Tests with
                        Scope = TestScope.NoTests "the build failed" }
                Outcome = Outcome.Red("build", FailureClass.CompileError) }
    )

[<Fact>]
let ``every outcome, scope and trigger reads back`` () =
    let outcomes =
        [ Outcome.Incomplete "tree moved"
          Outcome.ModelUnavailable "discovery in flight"
          Outcome.Signalled 130
          Outcome.Errored "boom"
          Outcome.Red("test-prune", FailureClass.Timeout)
          Outcome.Red("test-prune", FailureClass.OutOfMemory)
          Outcome.Red("run.beforeRun", FailureClass.HookFailure)
          Outcome.Red("fcs", FailureClass.CheckerFault)
          Outcome.Red("lint", FailureClass.Unclassified)
          Outcome.Red("test-prune", FailureClass.TestFailure) ]

    let scopes = [ TestScope.Full 9; TestScope.Unknown "no reply" ]

    let triggers =
        [ Trigger.Edit
          Trigger.Land
          Trigger.ColdStart FsHotWatch.DaemonLifecycle.StartCause.FirstStart
          Trigger.ForcedScan ]

    for outcome in outcomes do
        roundTrips (RunRecord.Finished { green with Outcome = outcome })

    for scope in scopes do
        roundTrips (
            RunRecord.Finished
                { green with
                    Tests = { green.Tests with Scope = scope } }
        )

    for trigger in triggers do
        roundTrips (RunRecord.Finished { green with Trigger = trigger })

[<Fact>]
let ``a killed run reads back with no measurements to claim`` () =
    let line =
        toJsonLine (
            RunRecord.Killed
                { RunId = "inv-2"
                  Workspace = "/repo"
                  Command = "confirm"
                  StartedAt = at "2026-11-30T08:00:00.0000000Z"
                  FoundAt = at "2026-11-30T08:40:00.0000000Z"
                  Pid = 4242
                  Host = "box" }
        )

    test <@ not (line.Contains "phases") && not (line.Contains "outcome") @>
    test <@ (tryParseLine line |> Option.map RunRecord.runId) = Some "inv-2" @>

[<Fact>]
let ``a half-written last line costs only itself`` () =
    let whole = toJsonLine (RunRecord.Finished green)
    let text = whole + "\n" + whole.Substring(0, whole.Length / 2)
    test <@ parseAll text = [ RunRecord.Finished green ] @>

[<Fact>]
let ``a line of another schema is skipped, not misread`` () =
    let line = (toJsonLine (RunRecord.Finished green)).Replace(Schema, "fshw-run-v2")

    test <@ tryParseLine line = None @>

[<Fact>]
let ``a phase's overlapping intervals count once, disjoint ones add`` () =
    let phases =
        phasesOf
            [ "plugin.build", 0L, 100L
              "plugin.build", 50L, 100L // overlaps: covers 50..150
              "plugin.build", 300L, 10L // disjoint
              "plugin.lint", 0L, 400L
              "plugin.empty", 10L, 0L ]

    test <@ phases = [ { Scope = "plugin.lint"; Ms = 400L }; { Scope = "plugin.build"; Ms = 160L } ] @>

[<Fact>]
let ``an interval inside another adds nothing`` () =
    test <@ phasesOf [ "s", 0L, 100L; "s", 10L, 20L ] = [ { Scope = "s"; Ms = 100L } ] @>

[<Fact>]
let ``the caller's queue wait is read only when it is a count of milliseconds`` () =
    let read (value: string) =
        QueueWait.callerOf (fun name -> if name = QueueWait.CallerEnvVar then value else null)

    test <@ read " 4500 " = Some 4500L @>
    test <@ read "-1" = None @>
    test <@ read "soon" = None @>
    test <@ read null = None @>

[<Fact>]
let ``records are appended as lines and read back oldest first`` () =
    let dir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-runs"

    try
        let path = Path.Combine(dir, ".fshw", "runs.jsonl")

        let later =
            { green with
                RunId = "inv-3"
                StartedAt = green.StartedAt.AddHours 1.0 }

        test <@ tryAppend path (RunRecord.Finished green) = Ok() @>
        test <@ tryAppend path (RunRecord.Finished later) = Ok() @>
        test <@ read path |> List.map RunRecord.runId = [ "inv-1"; "inv-3" ] @>
        test <@ read path |> since (green.StartedAt.AddMinutes 30.0) |> List.map RunRecord.runId = [ "inv-3" ] @>
    finally
        if Directory.Exists dir then
            Directory.Delete(dir, true)

[<Fact>]
let ``two concurrent writers of records over 4 KB leave every record whole`` () =
    let dir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-runs-concurrent"
    let path = Path.Combine(dir, ".fshw", "runs.jsonl")
    let perWriter = 200

    // The writers' records differ in length, so a write over another's bytes cannot
    // happen to leave two whole lines.
    let recordsOf (writer: string) (padding: int) =
        [ for i in 1..perWriter ->
              RunRecord.Finished
                  { green with
                      RunId = $"%s{writer}-%d{i}"
                      Workspace = "/" + String('w', padding) } ]

    let first = recordsOf "first" 5000
    let second = recordsOf "second" 9000

    let failures =
        [| first; second |]
        |> Array.Parallel.collect (List.map (tryAppend path) >> List.filter Result.isError >> Array.ofList)
        |> List.ofArray

    // Compared as counts and ids, so a failure does not print megabytes of padding.
    let lineCount = File.ReadAllLines(path).Length
    let found = read path
    let foundCount = found.Length

    let damagedOrLost =
        Set.difference (Set.ofList (first @ second)) (Set.ofList found)
        |> Set.toList
        |> List.map RunRecord.runId

    test <@ List.isEmpty failures @>
    test <@ List.isEmpty damagedOrLost @>
    test <@ (lineCount, foundCount) = (2 * perWriter, 2 * perWriter) @>

[<Fact>]
let ``a missing record file is no runs`` () =
    let missing =
        Path.Combine(FsHotWatch.TestRoots.TestRoot.freshPath "fshw-runs-missing", "runs.jsonl")

    test <@ List.isEmpty (read missing) @>

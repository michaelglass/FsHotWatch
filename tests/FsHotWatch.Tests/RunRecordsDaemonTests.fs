/// AUTOMATION-2043: the daemon's own runs in `.fshw/runs.jsonl` — its scans, and the
/// build and test runs an edit starts while no check is waiting on them.
module FsHotWatch.Tests.RunRecordsDaemonTests

open System
open System.IO
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.Plugin
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.RunRecords
open FsHotWatch.Tests.TestHelpers

let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

let private t0 = DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc)

[<Fact>]
let ``a cold scan that checked everything is a green cold start`` () =
    let r =
        scanRun "s1" "/repo" "box" (ScanTrigger.Cold DaemonLifecycle.StartCause.FirstStart) t0 (t0.AddSeconds 700.0) 0 0

    test
        <@
            r.Trigger = Trigger.ColdStart DaemonLifecycle.StartCause.FirstStart
            && r.Command = "scan"
            && r.Outcome = Outcome.Green
        @>

    test <@ r.Phases = [ { Scope = "daemon.scan"; Ms = 700_000L } ] @>
    test <@ r.Tests.Scope = TestScope.NoTests "a scan runs no tests" @>

[<Fact>]
let ``a forced scan that left files unchecked is incomplete, and says how many`` () =
    let r = scanRun "s2" "/repo" "box" ScanTrigger.Forced t0 (t0.AddSeconds 5.0) 3 1
    test <@ r.Trigger = Trigger.ForcedScan @>
    test <@ r.Outcome = Outcome.Incomplete "3 file(s) unchecked, 1 skipped" @>

[<Fact>]
let ``a plugin run's outcome classes by plugin, and a SIGKILLed host as memory`` () =
    test <@ pluginOutcome "build" CompletedRun = Outcome.Green @>
    test <@ pluginOutcome "build" (FailedRun "FS0001") = Outcome.Red("build", FailureClass.CompileError) @>
    test <@ pluginOutcome "test-prune" (FailedRun "2 failed") = Outcome.Red("test-prune", FailureClass.TestFailure) @>

    test
        <@
            pluginOutcome "test-prune" (FailedRun "test host was KILLED by SIGKILL (exit 137)") = Outcome.Red(
                "test-prune",
                FailureClass.OutOfMemory
            )
        @>

    test <@ pluginOutcome "test-prune" (TimedOut "600s") = Outcome.Red("test-prune", FailureClass.Timeout) @>
    test <@ pluginOutcome "build" (VerifiedNothing "nothing to build") = Outcome.Incomplete "nothing to build" @>

[<Fact>]
let ``an edit run records its plugin's interval as its one phase`` () =
    let r =
        editRun "e1" "/repo" "box" "test-prune" t0 (t0.AddSeconds 42.0) CompletedRun []

    test <@ r.Trigger = Trigger.Edit && r.Command = "test-prune" @>

    test
        <@
            r.Phases = [ { Scope = "plugin.test-prune"
                           Ms = 42_000L } ]
        @>

    test <@ tryParseLine (toJsonLine (RunRecord.Finished r)) = Some(RunRecord.Finished r) @>

[<Fact>]
let ``a run is a Running interval: a terminal with no Running before it is no run`` () =
    let at = t0.AddSeconds 42.0
    let running = Running(since = t0)
    // A replay's verdict carries the duration of the work it replays.
    let verdict = RunVerdict.create "analysed (cached)" (TimeSpan.FromSeconds 9.0)
    let completed = Completed(at, verdict)
    let failed = Failed("FS0001", at, verdict)

    test <@ PluginRunInterval.ended (Some running) completed = Some(t0, at, CompletedRun) @>
    test <@ PluginRunInterval.ended (Some running) failed = Some(t0, at, FailedRun "FS0001") @>

    for before in [ None; Some Idle; Some completed; Some failed ] do
        test <@ PluginRunInterval.ended before completed = None @>
        test <@ PluginRunInterval.ended before failed = None @>

    test <@ PluginRunInterval.ended (Some running) running = None @>
    test <@ PluginRunInterval.ended (Some running) Idle = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build an edit started, with no check waiting, leaves an edit record`` () =
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-edit-runs"
    Directory.CreateDirectory root |> ignore
    let host = PluginHost.create nullChecker root

    let handler =
        { Name = PluginName.create "build"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChanged _ ->
                        ctx.ReportStatus(Running(since = DateTime.UtcNow))
                        ctx.ReportStatus(Completed(DateTime.UtcNow, RunVerdict.create "built" TimeSpan.Zero))
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    let path = recordPath root

    let edits () =
        read path
        |> List.choose (function
            | RunRecord.Finished r when r.Trigger = Trigger.Edit -> Some(r.Command, r.Outcome)
            | _ -> None)

    let appeared =
        SpinWait.SpinUntil((fun () -> not (List.isEmpty (edits ()))), HangWait)

    test <@ appeared @>
    test <@ edits () = [ "build", Outcome.Green ] @>

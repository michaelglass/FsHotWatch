/// The pending-verification queue: its sidecar, the drain rules that make "0 affected
/// tests" mean "test-equivalent to the last green run", the convergence guarantee,
/// the unreadable-ledger boundary and outcome
/// classification.
///
/// Split out of `TestPrunePluginTests`; shared harness in `TestPrunePluginTestSupport`.
module FsHotWatch.Tests.TestPrunePendingVerificationTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Xunit
open Swensen.Unquote
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open FsHotWatch.CheckPipeline
open FsHotWatch.Events
open FsHotWatch.Plugin
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.ProjectLaunch
open FsHotWatch.TestPrune.RunGroups
open FsHotWatch.TestPrune.RunExecution
open FsHotWatch.TestPrune.IndexMaintenance
open FsHotWatch.TestPrune.TestReports
open FsHotWatch.TestPrune.FailureReports
open FsHotWatch.TestPrune.TestFilters
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.RunResults
open FsHotWatch.TestPrune.RunLaunch
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.CoverageArtifacts
open TestPrune.AstAnalyzer
open TestPrune.Coverage
open TestPrune.Database
open TestPrune.SymbolDiff
open FsHotWatch.Daemon
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.TestPrune
open FsHotWatch.Tests.TestPrunePluginTestSupport

// =============================================================================
// PendingVerification sidecar — deterministic unit tests for load/save/hash. These pin
// both sides of every branch in `load` (missing file, whitespace-only, corrupt JSON,
// well-formed) so branch coverage is stable run-to-run rather than depending on which
// states the end-to-end queue tests happen to leave the sidecar in.
// =============================================================================

module private LedgerHelpers =
    open FsHotWatch.TestPrune

    /// Write raw bytes to the sidecar — the only way to produce the torn/corrupt shapes
    /// `save` itself can never write.
    let writeRawSidecar (tmpDir: string) (contents: string) =
        let path = PendingVerification.sidecarPath tmpDir
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, contents)

    /// The queue, or a test failure naming the reason it could not be read.
    let expectLoaded (tmpDir: string) : Set<string> =
        match PendingVerification.load tmpDir with
        | PendingVerification.LoadedQueue.Loaded queue -> queue
        | PendingVerification.LoadedQueue.Unreadable reason -> failwith $"expected Loaded, got Unreadable: {reason}"

    /// Assert the ledger is UNREADABLE — the fact that must never be spelled with the same
    /// value as an empty queue.
    let expectUnreadable (tmpDir: string) : string =
        match PendingVerification.load tmpDir with
        | PendingVerification.LoadedQueue.Unreadable reason -> reason
        | PendingVerification.LoadedQueue.Loaded queue ->
            failwith
                $"expected Unreadable, got Loaded %A{queue} — an unreadable ledger read as an empty queue is itself the bug under test"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: load on a MISSING file is Loaded empty, never Unreadable`` () =
    withTempDir "pv-missing" (fun tmpDir ->
        // The fresh-clone boundary: nothing was ever queued, so nothing is owed — a
        // PROVABLE empty. `Unreadable` here would wedge every fresh clone into a
        // permanent full suite.
        test <@ Set.isEmpty (LedgerHelpers.expectLoaded tmpDir) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: save then load round-trips the queue`` () =
    withTempDir "pv-roundtrip" (fun tmpDir ->
        let original = Set.ofList [ "Lib.foo"; "Lib.bar"; "Mod.baz" ]
        FsHotWatch.TestPrune.PendingVerification.save tmpDir original
        test <@ LedgerHelpers.expectLoaded tmpDir = original @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: save empty then load is Loaded empty (a provable 'nothing owed')`` () =
    withTempDir "pv-empty" (fun tmpDir ->
        // `save` of an empty queue writes `[]`: well-formed, readable, and provably
        // "nothing is owed".
        FsHotWatch.TestPrune.PendingVerification.save tmpDir Set.empty
        test <@ Set.isEmpty (LedgerHelpers.expectLoaded tmpDir) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: an EMPTY file is Unreadable (a torn write, not an empty queue)`` () =
    withTempDir "pv-whitespace" (fun tmpDir ->
        // `save` writes through an atomic tmp+rename and always emits at least `[]`, so a
        // zero-byte/whitespace file is a TORN WRITE — and reading it as `empty` absorbs
        // whatever the ledger held.
        LedgerHelpers.writeRawSidecar tmpDir "   \n  "
        LedgerHelpers.expectUnreadable tmpDir |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: corrupt JSON is Unreadable, not empty (and never throws)`` () =
    withTempDir "pv-corrupt" (fun tmpDir ->
        LedgerHelpers.writeRawSidecar tmpDir "{ this is not valid json [[["
        // Must not throw — but the failure is REPORTED, not swallowed into an empty queue
        // a caller would read as "nothing owed".
        LedgerHelpers.expectUnreadable tmpDir |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: a TRUNCATED array is Unreadable, not empty`` () =
    withTempDir "pv-truncated" (fun tmpDir ->
        // The crash-mid-write shape: valid JSON right up to where it stops.
        LedgerHelpers.writeRawSidecar tmpDir "[\"Lib.foo\", \"Lib.ba"
        LedgerHelpers.expectUnreadable tmpDir |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: well-formed JSON that is not an array is Unreadable`` () =
    withTempDir "pv-not-array" (fun tmpDir ->
        // Parses cleanly, but it is not a queue: `AsArray` throws, and catching that to
        // return `empty` is the bug.
        LedgerHelpers.writeRawSidecar tmpDir "{\"pending\": [\"Lib.foo\"]}"
        LedgerHelpers.expectUnreadable tmpDir |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: a bare JSON null is Unreadable`` () =
    withTempDir "pv-null" (fun tmpDir ->
        LedgerHelpers.writeRawSidecar tmpDir "null"
        LedgerHelpers.expectUnreadable tmpDir |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: a NON-STRING entry makes the whole ledger Unreadable`` () =
    withTempDir "pv-bad-entry" (fun tmpDir ->
        // A `Seq.choose` here silently DROPS the entry it cannot read, absorbing that
        // symbol's debt while the rest of the queue looks healthy. A symbol we cannot name
        // is a symbol we cannot verify.
        LedgerHelpers.writeRawSidecar tmpDir "[\"Lib.foo\", 42, \"Lib.bar\"]"
        LedgerHelpers.expectUnreadable tmpDir |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``PendingVerification: a null entry makes the whole ledger Unreadable`` () =
    withTempDir "pv-null-entry" (fun tmpDir ->
        LedgerHelpers.writeRawSidecar tmpDir "[\"Lib.foo\", null]"
        LedgerHelpers.expectUnreadable tmpDir |> ignore)

[<Fact(Timeout = 15000)>]
let ``PendingVerification: hash is order-independent and empty-distinct`` () =
    let pv = FsHotWatch.TestPrune.PendingVerification.hash
    test <@ pv (Set.ofList [ "a"; "b"; "c" ]) = pv (Set.ofList [ "c"; "a"; "b" ]) @>
    test <@ pv (Set.ofList [ "a" ]) <> pv FsHotWatch.TestPrune.PendingVerification.empty @>

// =============================================================================
// The pending-verification queue: a changed symbol leaves it ONLY when a test run that
// covered it completed green, so that "0 affected tests" provably means "test-equivalent
// to the last green run". Three holes it closes:
//   1. The verdict ignored run outcome, so an Aborted run false-greened.
//   2. The queue drained unconditionally, so Aborted/failed runs forgot what still
//      needed testing.
//   3. Without a durable queue, a restart absorbed unverified symbols.
// These drive the real BuildCompleted → run → TestsFinished flow, seeding the symbol DB
// directly (deterministic, no FCS) and asserting against the on-disk
// `.fshw/test-prune/pending-verification.json`.
// =============================================================================

[<WallClock("simulated work: the sleep gives fake work a duration, or widens a race window, so events overlap; every outcome is awaited by an event or a named budget, not by the sleep")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
[<Trait("Regression", "LifecycleMailboxOrder")>]
let ``incident: a beforeRun throw aborts the run, is NOT green, and re-flags the symbols`` () =
    // A beforeRun throw propagates out of executeTests, `runTestsWithImpact` catches it,
    // and the completion carries Outcome = Aborted with Results = Map.empty. Empty results
    // trivially satisfy "failed = 0 && deferred = 0", so the verdict greened AND the queue
    // drained, permanently absorbing the symbol.
    withTempDir "tp-incident-abort" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"

        // Set directly; a restart that loaded this queue is the realistic source.
        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.foo" ])

        let configs =
            [ PendingQueueHelpers.flagConfig tmpDir "P1" (Path.Combine(tmpDir, "never")) ]

        let beforeRun = Some(fun _ _ -> failwith "beforeRun boom")

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let mutable startedId: Guid option = None
        let mutable completedId: Guid option = None

        let lifecycleRecorder: PluginHandler<unit, unit> =
            { Name = PluginName.create "abort-lifecycle-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | TestRunStarted started -> startedId <- Some started.RunId
                        | TestRunCompleted completed ->
                            // Keep the recorder behind the producer long enough to prove
                            // that observing TestPrune's terminal status does not imply a
                            // separate plugin mailbox has consumed the lifecycle event.
                            do! Async.Sleep 250
                            completedId <- Some completed.RunId
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeTestRunStarted; SubscribeTestRunCompleted ]
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        host.RegisterHandler(lifecycleRecorder)
        let handler = create dbPath tmpDir (Some configs) None beforeRun None None []
        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBuildCompleted(BuildSucceeded)
        // The run is in-process: beforeRun throws before any child is spawned. Both waits
        // only end a hang.
        test <@ await.Wait(TimeSpan.FromMilliseconds(float HangWaitMs)) @>

        // TestPrune publishes its terminal status from its own mailbox after queuing the
        // lifecycle event. The recorder consumes that event on another mailbox, so wait
        // for both mailboxes to drain before reading recorder-owned state.
        waitForQuiescent host HangWaitMs

        // An aborted run verified nothing.
        match host.GetStatus("test-prune") with
        | Some(Completed _) -> Assert.Fail("aborted run was reported as Completed (false green)")
        | Some(Failed _) -> ()
        | other -> Assert.Fail($"expected Failed for an aborted run, got %A{other}")

        // Still queued, so a subsequent run re-flags it.
        let queue = PendingQueueHelpers.loadQueue tmpDir
        test <@ queue.Contains("Lib.foo") @>

        // The abort closes the exact lifecycle opened before beforeRun. Consumers such
        // as Build use this identity to release their active-host deferral gate.
        test <@ startedId.IsSome @>
        test <@ completedId = startedId @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``incident: a beforeRun throw in the run-tests command surfaces as Failed, not a swallowed error`` () =
    // The `run-tests` command ran `executeTests` inside a try/with that, on a `beforeRun`
    // throw, returned a command-level JSON error and posted NOTHING back — leaving the
    // status at its prior, possibly green, value. A concurrent `fshw check` read the
    // daemon aggregate, saw no Failed status, and exited 0 while the preflight-guarded
    // suite never ran. The impact path's catch builds an Aborted lifecycle; the command
    // path must post the same one.
    withTempDir "tp-cmd-beforerun-throw" (fun tmpDir ->
        let configs =
            [ { Project = "TestProject"
                Command = "echo"
                Args = "ok"
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        // A preflight failure, modelling a real csrf-gate step.
        let beforeRun = Some(fun _ _ -> failwith "csrf-gate failed")

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create ":memory:" tmpDir (Some configs) None beforeRun None None []
        host.RegisterHandler(handler)

        // The command posts the Aborted TestsFinished asynchronously, so await the
        // terminal transition it drives before reading status.
        let await = beginAwaitNextTerminal host "test-prune"
        let result = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
        await.Wait(TimeSpan.FromSeconds 10.0) |> ignore

        // The direct caller still hears about it ...
        test <@ result.IsSome @>
        test <@ result.Value.Contains("csrf-gate failed") @>

        // ... and so does the seam `fshw check` reads: `anyPluginFailed`
        // (IpcOutput.hasFailures) keys off exactly this status, so a non-zero verdict
        // follows rather than a stale green.
        match host.GetStatus("test-prune") with
        | Some(Failed(msg, _, _)) -> test <@ msg.Contains("csrf-gate failed") @>
        | other -> Assert.Fail($"expected Failed with the hook output surfaced, got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``incident: a test child that never becomes a live process ends the run as verified-nothing, not a wedge or a green``
    ()
    =
    // The launch gap: between a config's spawn and its first sign of life nothing watched
    // the wait, so an overloaded box left an infinite `WaitForExit` hanging with no child
    // ever appearing — the plugin stayed Running and `check` streamed "Waiting for
    // plugins" for hours. `sleep 30` reproduces it: no output, no exit, so with a tiny
    // a handler-scoped launch deadline the watchdog kills the tree and raises
    // `LaunchStalledException`. That used to abort the whole run; since AUTOMATION-1320 it
    // is the stalled project's own `TestsErrored` result, so a run whose only project
    // stalled verified nothing — and says so — while a sibling keeps what it verified
    // (`TestPruneModelChangeTests`).
    //
    // The deadline is injected into THIS handler. A process-global env mutation here used
    // to retroactively shorten already-created handlers' deadlines while the full suite
    // ran in parallel, killing unrelated silent children on Linux and cascading into four
    // false state-machine failures.
    withTempDir "tp-launch-gap-stall" (fun tmpDir ->
        let configs =
            [ { Project = "TestProject"
                Command = "sleep"
                Args = "30"
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir

        let handler =
            createWithLaunchDeadline
                (TimeSpan.FromSeconds 1.0)
                None
                (fun () -> Map.empty)
                ":memory:"
                TestPrune.Domain.WalkPolicy.FollowAll
                tmpDir
                (Some configs)
                None
                None
                None
                None
                []
                None
                FsHotWatch.TestPrune.TestMode.initial

        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        let result = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
        await.Wait(TimeSpan.FromSeconds 10.0) |> ignore

        test <@ result.IsSome @>

        // Verified nothing, naming the config — not a stale green, and not a plugin stuck
        // Running.
        match host.GetStatus("test-prune") with
        | Some(Completed(_, outcome)) ->
            test
                <@
                    outcome.NothingVerified
                    |> Option.exists (fun detail -> detail.Contains "TestProject")
                @>
        | other -> Assert.Fail($"expected a verified-nothing terminal for a launch-stalled run, got %A{other}")

        // ... and the launch gap is what the error ledger says happened.
        let errors = host.GetErrorsByPlugin("test-prune") |> sprintf "%A"
        test <@ errors.Contains "no live process" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``run-tests command with a passing beforeRun runs normally and reports Completed`` () =
    // The pass-path pair for the failing-beforeRun regression above.
    withTempDir "tp-cmd-beforerun-ok" (fun tmpDir ->
        let ran = ref false

        let configs =
            [ { Project = "TestProject"
                Command = "echo"
                Args = "ok"
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let beforeRun = Some(fun _ _ -> ran.Value <- true)

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create ":memory:" tmpDir (Some configs) None beforeRun None None []
        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        let result = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
        await.Wait(TimeSpan.FromSeconds 10.0) |> ignore

        test <@ ran.Value @>
        test <@ result.IsSome @>
        let doc = JsonDocument.Parse(result.Value)
        let projects = doc.RootElement.GetProperty("projects")
        Assert.True(projects.GetArrayLength() > 0)
        Assert.Equal("passed", projects.[0].GetProperty("status").GetString())

        match host.GetStatus("test-prune") with
        | Some(Completed _) -> ()
        | other -> Assert.Fail($"expected Completed for a passing beforeRun run, got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``partial failure: symbols whose only covering project passed commit; symbols touching a failed project stay queued``
    ()
    =
    // SymA's tests live only in P1 (passes), SymB's only in P2 (fails). The whole queue
    // used to drain on any completion, regardless of per-project outcome.
    withTempDir "tp-partial-fail" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.symA" "A.fs" "P1" "P1Tests" "aTest"
        PendingQueueHelpers.seedCoveredSymbol db "Lib.symB" "B.fs" "P2" "P2Tests" "bTest"

        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.symA"; "Lib.symB" ])

        let p2flag = Path.Combine(tmpDir, "p2fail")
        File.WriteAllText(p2flag, "")

        let configs =
            [ PendingQueueHelpers.flagConfig tmpDir "P1" (Path.Combine(tmpDir, "never"))
              PendingQueueHelpers.flagConfig tmpDir "P2" p2flag ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBuildCompleted(BuildSucceeded)
        await.Wait(TimeSpan.FromSeconds 20.0) |> ignore
        // The terminal status is reported inside the fold; its debt reaches disk when
        // the fold is published, so wait for the owner to rest.
        waitForQuiescent host 15000

        let queue = PendingQueueHelpers.loadQueue tmpDir

        test <@ not (queue.Contains("Lib.symA")) @>
        test <@ queue.Contains("Lib.symB") @>)

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``mid-run change: a green run commits only its launch set; a symbol that arrives mid-run stays queued and triggers a rerun``
    ()
    =
    // Run 1 launches against {Lib.foo} and is held at a release gate. Mid-flight a real FCS
    // FileChecked changes `bar`, which the plugin enqueues through the genuine write-through
    // path, and a BuildCompleted queues a rerun. Run 1's launch SNAPSHOT was {Lib.foo}, so
    // its green completion commits only that; `bar` survives and the rerun covers it. No
    // file-rewrite simulation: the snapshot is captured at dispatch and the commit is
    // launch-set-scoped. The gate, not a sleep, makes the arrival mid-run: a sleep is a
    // window that a real check on a loaded box can outlast.
    withTempDir "tp-midrun" (fun tmpDir ->
        withReleaseGate tmpDir "midrun" (fun release ->
            let dbPath = Path.Combine(tmpDir, "tp.db")
            let libFile = Path.Combine(tmpDir, "Lib.fsx")
            let testsFile = Path.Combine(tmpDir, "Tests.fsx")
            let started = Path.Combine(tmpDir, "started")

            // One test per exported function, so a change to either selects its own test.
            let libSource1 = "module Lib\nlet foo (x: int) = x + 1\nlet bar (x: int) = x + 1\n"

            let testsSource =
                """module Tests
open Lib

type FactAttribute() = inherit System.Attribute()

[<Fact>]
let fooTest () = assert (foo 1 = 2)

[<Fact>]
let barTest () = assert (bar 1 = 2)
"""

            File.WriteAllText(libFile, libSource1)
            File.WriteAllText(testsFile, testsSource)

            let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value
            let pipeline = CheckPipeline(checker)
            let host = createModelHost checker tmpDir

            // Every run marks its start, then waits while the gate is closed. The gate is
            // open until run 1. 6000 polls at 20ms is past this test's cap; see `gatedWait`.
            File.WriteAllText(release, "")

            let configs =
                [ { Project = "Lib"
                    Command = "sh"
                    Args = "-c \"touch '" + started + "'; " + gatedWait tmpDir release 6000 + "\""
                    Group = "default"
                    Environment = []
                    FilterTemplate = None
                    ClassJoin = " "
                    TimeoutSec = None
                    ReportVerificationFormat = AutoDetect
                    Starvation = None
                    CheckSkip = None
                    NameHungTests = false
                    Weight = 1.0
                    AlwaysClasses = [] } ]

            let handler = create dbPath tmpDir (Some configs) None None None None []
            host.RegisterHandler(handler)

            let libOptions =
                getScriptOptions checker libFile libSource1 |> Async.RunSynchronously

            let projOptions =
                { libOptions with
                    SourceFiles = [| libFile; testsFile |] }

            pipeline.RegisterProject(libFile, projOptions)

            emitBuildAndWaitTerminal host

            for f in [ libFile; testsFile ] do
                match pipeline.CheckFile(AbsFilePath.create f) |> Async.RunSynchronously with
                | Some r -> host.EmitFileChecked(stampFixture r)
                | None -> failwith $"CheckFile failed for {f}"

            waitForPluginIdle host "test-prune" (float RealCheckWaitMs / 1000.0)
            emitBatchAndQuiesce host [ libFile; testsFile ]

            // Change `foo`'s body, so `fooTest` is the affected test.
            let libSource2 = "module Lib\nlet foo (x: int) = x + 2\nlet bar (x: int) = x + 1\n"
            File.WriteAllText(libFile, libSource2)

            match pipeline.CheckFile(AbsFilePath.create libFile) |> Async.RunSynchronously with
            | Some r -> host.EmitFileChecked(stampFixture r)
            | None -> failwith "lib CheckFile (foo change) failed"

            waitForPluginIdle host "test-prune" (float RealCheckWaitMs / 1000.0)

            // Run 1 covers fooTest, and is held until the mid-run change has been folded.
            File.Delete release
            File.Delete started
            host.EmitBuildCompleted(BuildSucceeded)
            waitUntilOr "run 1 starting" (fun () -> File.Exists started) RealCheckWaitMs

            // Mid-run, while run 1 is held: change `bar`'s body, so a real FileChecked
            // enqueues it, then a BuildCompleted queues a rerun. The FileChecked's own commit
            // is the witness that `bar` arrived during run 1.
            let libSource3 = "module Lib\nlet foo (x: int) = x + 2\nlet bar (x: int) = x + 99\n"
            File.WriteAllText(libFile, libSource3)

            let committedBefore = committedBy host "test-prune"

            match pipeline.CheckFile(AbsFilePath.create libFile) |> Async.RunSynchronously with
            | Some r -> host.EmitFileChecked(stampFixture r)
            | None -> failwith "lib CheckFile (bar change) failed"

            test <@ waitForCommitted host "test-prune" committedBefore 1L RealCheckWaitMs @>
            host.EmitBuildCompleted(BuildSucceeded)
            File.WriteAllText(release, "")

            // Wait for the CONVERGED state — empty queue AND Completed — not a single terminal
            // transition: the rerun re-enters Running between run 1's completion and the final
            // settle, so a one-shot terminal wait races it. The invariant that makes
            // convergence possible is that `bar` is not committed by run 1: had run 1
            // committed its non-launch-set arrival, the rerun would never have re-tested it.
            let converged () =
                let q = PendingQueueHelpers.loadQueue tmpDir

                let green =
                    match host.GetStatus("test-prune") with
                    | Some(Completed _) -> true
                    | _ -> false

                Set.isEmpty q && green

            waitUntil converged RealCheckWaitMs

            let queueFinal = PendingQueueHelpers.loadQueue tmpDir
            test <@ Set.isEmpty queueFinal @>

            match host.GetStatus("test-prune") with
            | Some(Completed _) -> ()
            | other ->
                Assert.Fail($"expected Completed after launch-set commit + rerun drained the queue, got %A{other}")))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a rerun queued for debt the active run clears preserves that run's evidence`` () =
    // The production lifecycle this pins is RED test -> production edit -> green retry.
    // While the retry is in flight, BatchChecked sees the same durable debt and queues a
    // rerun. The green retry then clears that debt. The queued rerun is stale now: if it
    // launches, it selects zero projects and its NoProjectsSelected completion overwrites
    // the passing evidence the gate was waiting for.
    withTempDir "tp-stale-rerun" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"
        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.singleton "Lib.foo")

        withReleaseGate tmpDir "rerun" (fun release ->
            let started = Path.Combine(tmpDir, "started")

            let configs =
                [ { Project = "P1"
                    Command = "sh"
                    // 3000 polls at 20ms is ~60s: twice this test's 30s xUnit budget, so a
                    // slow-but-correct run can never reach the cap. See `gatedWait`.
                    Args = "-c \"touch '" + started + "'; " + gatedWait tmpDir release 3000 + "\""
                    Group = "default"
                    Environment = []
                    FilterTemplate = None
                    ClassJoin = " "
                    TimeoutSec = None
                    ReportVerificationFormat = AutoDetect
                    Starvation = None
                    CheckSkip = None
                    NameHungTests = false
                    Weight = 1.0
                    AlwaysClasses = [] } ]

            let host = createModelHost (Unchecked.defaultof<_>) tmpDir
            let (getCompleted, recorder) = testRunCompletedRecorder ()
            host.RegisterHandler(recorder)

            let handler = create dbPath tmpDir (Some configs) None None None None []
            host.RegisterHandler(handler)

            host.EmitBuildCompleted(BuildSucceeded)
            waitUntil (fun () -> File.Exists started) 10000

            // Re-observe the same debt while its covering run is active. The run holds the
            // host busy, so the witness is the BatchChecked's own commit: once it lands,
            // the rerun is queued, and releasing the runner cannot race the setup.
            let committedBefore = committedBy host "test-prune"
            host.EmitBatchChecked(fakeBatchChecked [ "Lib.fs" ])
            test <@ waitForCommitted host "test-prune" committedBefore 1L 10000 @>

            File.WriteAllText(release, "")
            waitForQuiescent host 20000

            let completed = getCompleted ()
            Assert.Single(completed) |> ignore
            test <@ not (RunVerification.verifiedNothing completed.Head.Verification) @>

            let queue = PendingQueueHelpers.loadQueue tmpDir
            test <@ Set.isEmpty queue @>))

type private ScenarioOutcome =
    { RunCount: int
      Queue: Set<string>
      Status: PluginStatus option }

/// When the cohort seals relative to the cold full run that the build launched.
type private CohortSeal =
    /// While the run is held: the cohort folds before the run's result.
    | DuringRun
    /// After the run's result has folded: the scan finished checking after the suite did.
    | AfterRunFolded

let private runCohortScenarioWith scope seal name trigger testExitCode editAfterSeal restoreAfterEdit =
    withTempDir name (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        // Under a discovery root, so the sources are entries of the receipt input tree.
        let sourceDir = Directory.CreateDirectory(Path.Combine(tmpDir, "src")).FullName
        let libFile = Path.Combine(sourceDir, "Lib.fsx")
        let testsFile = Path.Combine(sourceDir, "Tests.fsx")
        let runMarker = Path.Combine(tmpDir, "runs")
        let started = Path.Combine(tmpDir, "started")

        withReleaseGate tmpDir "cohort" (fun release ->
            let checker = FsHotWatch.Tests.TestHelpers.sharedChecker.Value
            let pipeline = CheckPipeline(checker)

            let libSource1 = "module Lib\nlet foo (x: int) = x + 1\n"
            let libSource2 = "module Lib\nlet foo (x: int) = x + 2\n"

            let testsSource =
                """module Tests
open Lib

type FactAttribute() = inherit System.Attribute()

[<Fact>]
let fooTest () = assert (foo 1 = 2)
"""

            File.WriteAllText(libFile, libSource1)
            File.WriteAllText(testsFile, testsSource)

            let libOptions =
                getScriptOptions checker libFile libSource1 |> Async.RunSynchronously

            let projOptions =
                { libOptions with
                    SourceFiles = [| libFile; testsFile |] }

            pipeline.RegisterProject(libFile, projOptions)

            // Prime the persisted symbol graph in an analysis-only host. The second host is
            // the cold daemon: empty in-memory state over a warm on-disk impact database.
            let primingHost = createModelHost checker tmpDir
            primingHost.RegisterHandler(create dbPath tmpDir None None None None None [])
            primingHost.EmitBuildCompleted(BuildSucceeded)
            waitForPluginIdle primingHost "test-prune" 5.0

            for file in [ libFile; testsFile ] do
                match pipeline.CheckFile(AbsFilePath.create file) |> Async.RunSynchronously with
                | Some result -> primingHost.EmitFileChecked(stampFixture result)
                | None -> failwith $"priming check failed for {file}"

            emitBatchAndQuiesce primingHost [ libFile; testsFile ]

            let configs =
                [ { Project = "Lib"
                    Command = "sh"
                    // The run is held while the test makes real checks, so neither its own
                    // bound nor the gate's poll cap (7500 polls at 20ms, ~150s) may end it
                    // before this scenario's xUnit cap does. See `gatedWait`.
                    Args =
                      "-c \"printf 'run\\n' >> '"
                      + runMarker
                      + "'; touch '"
                      + started
                      + "'; "
                      + gatedWait tmpDir release 7500
                      + $"; exit {testExitCode}\""
                    Group = "default"
                    Environment = []
                    FilterTemplate = None
                    ClassJoin = " "
                    TimeoutSec = Some(RealCheckTestCapMs / 1000)
                    ReportVerificationFormat = AutoDetect
                    Starvation = None
                    CheckSkip = None
                    NameHungTests = false
                    Weight = 1.0
                    AlwaysClasses = [] } ]

            let host = createModelHost checker tmpDir
            host.RegisterHandler(create dbPath tmpDir (Some configs) None None None None [])

            match scope with
            | Some scope ->
                host.RunCommand("set-scope", [| $"{{\"scope\":\"%s{scope}\"}}" |])
                |> Async.RunSynchronously
                |> ignore
            | None -> ()

            File.WriteAllText(libFile, libSource2)
            host.EmitBuildCompleted(BuildSucceeded)
            waitUntil (fun () -> File.Exists started) RealCheckWaitMs

            match seal with
            | DuringRun -> ()
            | AfterRunFolded ->
                File.WriteAllText(release, "")
                waitForQuiescent host RealCheckWaitMs

            let committedBefore = committedBy host "test-prune"

            match pipeline.CheckFile(AbsFilePath.create libFile) |> Async.RunSynchronously with
            | Some result -> host.EmitFileChecked(stampFixture result)
            | None -> failwith "cold-scan changed-file check failed"

            host.EmitBatchChecked(
                { fakeBatchChecked [ libFile ] with
                    Trigger = trigger }
            )

            // Under `DuringRun` the run is held until the cohort seal has committed, so a
            // loaded runner cannot finish the run first and turn this into `AfterRunFolded`.
            test <@ waitForCommitted host "test-prune" committedBefore 2L RealCheckWaitMs @>

            // The cohort is sealed and the full run is still held. Edit the symbol again
            // (and optionally restore the sealed bytes); each edit waits until test-prune has
            // committed it, so the edit is observed before the run is released.
            if editAfterSeal then
                let sources =
                    [ "module Lib\nlet foo (x: int) = x + 3\n"
                      if restoreAfterEdit then
                          libSource2 ]

                for source in sources do
                    File.WriteAllText(libFile, source)
                    let committedBeforeEdit = committedBy host "test-prune"

                    match pipeline.CheckFile(AbsFilePath.create libFile) |> Async.RunSynchronously with
                    | Some result -> host.EmitFileChecked(stampFixture result)
                    | None -> failwith "post-seal changed-file check failed"

                    test <@ waitForCommitted host "test-prune" committedBeforeEdit 1L RealCheckWaitMs @>

            File.WriteAllText(release, "")

            waitForQuiescent host RealCheckWaitMs

            { RunCount = File.ReadAllLines(runMarker).Length
              Queue = PendingQueueHelpers.loadQueue tmpDir
              Status = host.GetStatus("test-prune") }))

let private runCohortScenario = runCohortScenarioWith (Some "full") DuringRun

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``boot-scan symbols discovered during a green full run are covered without a second run`` () =
    // The production change this catches is treating `BootScan` like `InSessionBatch`
    // when its cohort seal arrives during the full run that a cold confirm launched.
    // The scan is a baseline over the same built tree, so that full run covers its
    // symbols; queueing another run silently doubles CI.
    let outcome = runCohortScenario "tp-boot-scan" BootScan 0 false false
    Assert.Equal(1, outcome.RunCount)
    test <@ Set.isEmpty outcome.Queue @>

    match outcome.Status with
    | Some(Completed _) -> ()
    | other -> Assert.Fail($"expected the one full run to complete green, got %A{other}")

[<Theory(Timeout = RealCheckTestCapMs)>]
[<InlineData("check")>]
[<InlineData("confirm")>]
let ``a boot-scan cohort sealed after the green cold full run has folded is covered without a second run``
    (command: string)
    =
    // A cold daemon's build launches the full suite long before the cold FCS scan
    // finishes, so the scan's cohort usually seals after that run's result has folded:
    // there is no run in flight to attach to. The cohort describes the tree the green run
    // tested, so that run already covers it; launching another run re-runs the suite's
    // impact over an unchanged tree.
    let scope = if command = "confirm" then Some "full" else None

    let outcome =
        runCohortScenarioWith scope AfterRunFolded $"tp-boot-after-{command}" BootScan 0 false false

    Assert.Equal(1, outcome.RunCount)
    test <@ Set.isEmpty outcome.Queue @>

    match outcome.Status with
    | Some(Completed _) -> ()
    | other -> Assert.Fail($"expected the one full run to stay green, got %A{other}")

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``an in-session cohort discovered during a confirm's full run joins it`` () =
    // Under `set-scope full` no run may follow the full run, so every cohort attaches to
    // it. The tree did not move, so the one green run covers it. That `check` still
    // queues a rerun for an in-session cohort is pinned in
    // `TestPruneConfirmPassThroughTests`.
    let trigger = InSessionBatch [ SourceChanged [ "src/Lib.fsx" ] ]
    let outcome = runCohortScenario "tp-in-session" trigger 0 false false
    Assert.Equal(1, outcome.RunCount)
    test <@ Set.isEmpty outcome.Queue @>

    match outcome.Status with
    | Some(Completed _) -> ()
    | other -> Assert.Fail($"expected the one full run to complete green, got %A{other}")

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a failing full run cannot discharge boot-scan debt`` () =
    // Mutation caught: absorbing boot debt on the requested scope rather than the
    // completed run's actual green evidence would erase work that no passing test proved.
    let outcome = runCohortScenario "tp-failed-full" BootScan 1 false false
    Assert.Equal(1, outcome.RunCount)
    test <@ outcome.Queue.Contains "Lib.foo" @>

    match outcome.Status with
    | Some(Failed _) -> ()
    | other -> Assert.Fail($"expected the failed full run to stay red, got %A{other}")

[<Theory(Timeout = RealCheckTestCapMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``a source edit after a boot cohort seal cannot borrow the held full run`` restoreAfterEdit =
    // The full run attached the cohort's debt at the revision the seal captured. A later
    // edit is a new revision no successor cohort has selected, so the held run cannot
    // retire it, even when the edit restores the sealed bytes.
    let outcome =
        runCohortScenario "tp-boot-seal-edited" BootScan 0 true restoreAfterEdit

    Assert.Equal(1, outcome.RunCount)
    test <@ outcome.Queue.Contains "Lib.foo" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``restart persistence: a non-empty queue survives a daemon restart and is re-flagged`` () =
    // Session 1 queues Lib.foo (covered by P1) but never proves it green. Session 2 — a
    // fresh plugin over the same on-disk sidecar and DB — must load the queue, re-flag
    // Lib.foo and run P1 again. An in-memory-only queue dies with the daemon, so the
    // restart silent-greens.
    withTempDir "tp-restart" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"

        // Session-1 residue: a symbol never proven green.
        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.foo" ])

        // P1 passes this time, so the restart-driven run covers Lib.foo and commits it —
        // proving it was re-flagged and actually re-tested, not silently absorbed.
        let ranMarker = Path.Combine(tmpDir, "p1-ran")

        let configs =
            [ { Project = "P1"
                Command = "sh"
                Args = $"-c \"touch {ranMarker}; exit 0\""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBuildCompleted(BuildSucceeded)
        await.Wait(TimeSpan.FromSeconds 15.0) |> ignore
        // The terminal status is reported inside the fold; its debt reaches disk when
        // the fold is published, so wait for the owner to rest.
        waitForQuiescent host 15000

        test <@ File.Exists ranMarker @>

        let queue = PendingQueueHelpers.loadQueue tmpDir
        test <@ not (queue.Contains("Lib.foo")) @>

        match host.GetStatus("test-prune") with
        | Some(Completed _) -> ()
        | other -> Assert.Fail($"expected Completed after the re-flagged symbol tested green, got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``no-covering-test symbol drops from the queue at flush without wedging it`` () =
    // Retaining it would wedge the queue forever: every run selects zero tests, the queue
    // never empties, and the verdict is permanently non-green.
    withTempDir "tp-uncovered" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        // A covered symbol too, so the DB is non-empty and indexed.
        PendingQueueHelpers.seedCoveredSymbol db "Lib.covered" "Lib.fs" "P1" "P1Tests" "coveredTest"

        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.uncovered"; "Lib.covered" ])

        let configs =
            [ { Project = "P1"
                Command = "sh"
                Args = "-c \"exit 0\""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBuildCompleted(BuildSucceeded)
        await.Wait(TimeSpan.FromSeconds 15.0) |> ignore
        // The terminal status is reported inside the fold; its debt reaches disk when
        // the fold is published, so wait for the owner to rest.
        waitForQuiescent host 15000

        let queue = PendingQueueHelpers.loadQueue tmpDir

        // The uncovered symbol drops with no test to wait on; the covered one commits
        // because P1 passed. An empty queue is the not-wedged condition.
        test <@ not (queue.Contains("Lib.uncovered")) @>
        test <@ not (queue.Contains("Lib.covered")) @>
        test <@ Set.isEmpty queue @>

        match host.GetStatus("test-prune") with
        | Some(Completed _) -> ()
        | other -> Assert.Fail($"expected Completed (queue drained, not wedged), got %A{other}"))

// The FIFTH aggregator, and the one that survived the first fix.
//
// The per-symbol green-commit folded `TestResult.isPassed` over the covering projects.
// `isPassed` was TRUE for `TestsNoMatch`, so a symbol whose covering project ran under an
// impact-derived class filter that matched ZERO tests had its test debt DISCHARGED and
// left `pending-verification.json` — verified by a project that executed nothing. That is
// the harm `PendingVerification.fs`'s rule exists to prevent ("widen, never wipe"), one fold
// over, and the repo-local FSHW-VERDICT-001 analyzer cannot see it: the predicate sits
// behind a `match` in a lookup lambda.
//
// End to end rather than a unit fold, because the bug was in the WIRING: the fold looked
// correct in isolation and was wrong about which results it was folding over.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a covering project that matched ZERO tests does not discharge a pending symbol`` () =
    withTempDir "tp-nomatch-commit" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"

        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.foo" ])

        // POSITIVE CONTROL for the fixture itself. Without it, a run that never invoked
        // P1 at all would also leave `Lib.foo` queued and this test would pass having
        // proved nothing.
        let ranMarker = Path.Combine(tmpDir, "p1-ran")

        let configs =
            [ { Project = "P1"
                Command = "sh"
                // Exit 8 is Microsoft.Testing.Platform's "Zero tests ran". A
                // `FilterTemplate` is required for the run to count as FILTERED, which
                // is what makes exit 8 a zero MATCH rather than a plain failure.
                Args = $"-c \"touch {ranMarker}; exit 8\""
                Group = "default"
                Environment = []
                FilterTemplate = Some "--filter-class {classes}"
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBuildCompleted(BuildSucceeded)
        await.Wait(TimeSpan.FromSeconds 15.0) |> ignore

        // The runner really was invoked and really did report zero matches.
        test <@ File.Exists ranMarker @>

        // THE ASSERTION. The debt is still owed: nothing verified `Lib.foo`.
        let queue = PendingQueueHelpers.loadQueue tmpDir
        test <@ queue.Contains("Lib.foo") @>

        // And the run-level verdict says so too, rather than reporting a green over a
        // project that executed nothing.
        match host.GetStatus("test-prune") with
        | Some(Failed _) -> ()
        | other -> Assert.Fail($"expected a non-green terminal for a run that matched zero tests, got %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a selected project that matched ZERO tests denies the run a green beside one that passed`` () =
    // AUTOMATION-1571: the retired `test-prune` command read exit 8 as success. Here P2's
    // pass must not carry P1: none of the tests selected for `Lib.foo` ran (a renamed test
    // module, say), so the run is not green and the symbol stays owed.
    withTempDir "tp-nomatch-mixed" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"
        PendingQueueHelpers.seedCoveredSymbol db "Other.bar" "Other.fs" "P2" "P2Tests" "barTest"
        seedBaseline tmpDir [ "P1"; "P2" ]
        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.foo"; "Other.bar" ])

        let ranMarker project =
            Path.Combine(tmpDir, $"%s{project}-ran")

        // Exit 8 is Microsoft.Testing.Platform's "Zero tests ran".
        let config project exitCode =
            { PendingQueueHelpers.flagConfig tmpDir project (Path.Combine(tmpDir, "never")) with
                Args = $"-c \"touch {ranMarker project}; exit %d{exitCode}\""
                FilterTemplate = Some "--filter-class {classes}" }

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        host.RegisterHandler(create dbPath tmpDir (Some [ config "P1" 8; config "P2" 0 ]) None None None None [])
        emitBuildAndWaitTerminal host

        // Guard: both projects really ran, one of them matching nothing.
        test <@ File.Exists(ranMarker "P1") && File.Exists(ranMarker "P2") @>

        let queue = PendingQueueHelpers.loadQueue tmpDir
        // P2's pass discharged its own symbol, so the queue is not merely never drained.
        test <@ queue = Set.ofList [ "Lib.foo" ] @>

        match host.GetStatus("test-prune") with
        | Some(Failed _) -> ()
        | other -> Assert.Fail($"P1 was selected and ran no test, so the run must not be green, got %A{other}"))

// --- classifyTestOutcome: the structured report, not the process exit code, decides
// green/red; the exit code is a tie-break only when no report exists.

open FsHotWatch.ProcessHelper

/// `failuresOf` names the run log a project-level cause points at; these
/// tests are about severities and shapes, not the pointer, so none was saved.
let private noRunLog (_: string) : FsHotWatch.RunLog.Ref =
    FsHotWatch.RunLog.Ref.Unavailable "fixture: no run log"

/// No project wrote a CTRF report in this test.
let private noReport (_: string) = ReportedFailures.none


/// A report that passed `Ctrf.tryVerdictReport`, built the only way one can be: from CTRF
/// whose clean summary is accounted for by its rows. A red summary carries no rows, as a
/// raw-exception report may not.
let private rep total passed failed skipped other : Result<FsHotWatch.Ctrf.VerdictReport, string> =
    let rows =
        if failed > 0 || other > 0 then
            ""
        else
            List.replicate passed """{"name":"T.passes","status":"passed"}"""
            @ List.replicate skipped """{"name":"T.skips","status":"skipped"}"""
            |> String.concat ","

    let report =
        FsHotWatch.Ctrf.tryVerdictReport (
            sprintf
                """{"results":{"summary":{"tests":%d,"passed":%d,"failed":%d,"pending":0,"skipped":%d,"other":%d},"tests":[%s]}}"""
                total
                passed
                failed
                skipped
                other
                rows
        )

    match report with
    | Ok _ -> report
    | Error reason -> failwith $"fixture is not coherent evidence: %s{reason}"

let private missingReport: Result<FsHotWatch.Ctrf.VerdictReport, string> =
    Error "no readable report"

let private isFailed result =
    match result with
    | TestsFailed _ -> true
    | _ -> false

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: non-zero exit with a clean report is GREEN (the shutdown flake)`` () =
    // Exit 7 is MTP's dirty shutdown; the report shows zero failures and >= 1 test.
    let report = rep 12 12 0 0 0

    let result =
        classifyTestOutcome
            (ReportRequested report)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(7, ProcessOutput.Drained "host crashed during shutdown"))

    test <@ TestResult.verifiedGreen result @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: report with a failed test is RED even on exit 0`` () =
    let report = rep 3 2 1 0 0

    let result =
        classifyTestOutcome
            (ReportRequested report)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Succeeded(ProcessOutput.Drained ""))

    test <@ isFailed result @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: report with an other (raw-throw) result is RED`` () =
    let report = rep 3 2 0 0 1

    let result =
        classifyTestOutcome
            (ReportRequested report)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(2, ProcessOutput.Drained ""))

    test <@ isFailed result @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: non-zero exit with NO report from a capable runner is ERRORED, not failed`` () =
    let result =
        classifyTestOutcome
            (ReportRequested missingReport)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(7, ProcessOutput.Drained "aborted"))

    test <@ TestResult.isErrored result @>
    test <@ not (isFailed result) @>
    test <@ not (TestResult.verifiedGreen result) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: non-zero exit with no report from an UNKNOWN runner stays FAILED (no regression)`` () =
    // Under NoReportRequested the exit code is the only signal there is.
    let result =
        classifyTestOutcome
            NoReportRequested
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(1, ProcessOutput.Drained "boom"))

    test <@ isFailed result @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: clean exit with a missing requested report verifies nothing`` () =
    // The report was asked for and never arrived. A clean exit is not a substitute: the
    // process exit is only the tie-break for a runner nobody asked for a report.
    let result =
        classifyTestOutcome
            (ReportRequested missingReport)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Succeeded(ProcessOutput.Drained "ok"))

    test <@ TestResult.isErrored result @>
    test <@ not (TestResult.verifiedGreen result) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: clean exit with no report from an UNKNOWN runner is PASSED`` () =
    // POSITIVE CONTROL: with no report requested, the exit code is all the evidence there is.
    let result =
        classifyTestOutcome
            NoReportRequested
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Succeeded(ProcessOutput.Drained "ok"))

    test <@ TestResult.verifiedGreen result @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: clean unfiltered zero-test report verifies nothing`` () =
    // A coherent report of zero tests proves the runner wrote a file, not that a test ran.
    let result =
        classifyTestOutcome
            (ReportRequested(rep 0 0 0 0 0))
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Succeeded(ProcessOutput.Drained "no tests"))

    test <@ TestResult.isErrored result @>
    test <@ not (TestResult.verifiedGreen result) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``zero-match: a RED report outranks a "Zero tests ran" text under a filter`` () =
    // AUTOMATION-1569 A. The text marker must not decide before the report is read: a run
    // whose report counts a failure matched tests and failed one, whatever its output says.
    let report = rep 3 2 1 0 0

    let outcome =
        ProcessOutcome.Failed(2, ProcessOutput.Drained "  expected TestsNoMatch(\"Zero tests ran\")")

    test <@ not (isZeroMatchRun true (ReportRequested report) outcome) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``zero-match: a red report outranks even the zero-tests exit code`` () =
    let report = rep 3 2 0 0 1

    let outcome =
        ProcessOutcome.Failed(ZeroTestsExitCode, ProcessOutput.Drained "Zero tests ran")

    test <@ not (isZeroMatchRun true (ReportRequested report) outcome) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``zero-match: a filtered run with a clean zero-test report is still a zero match`` () =
    // POSITIVE CONTROL: the genuine fan-out case keeps reading as "this project has no
    // test matching the filter".
    let outcome =
        ProcessOutcome.Failed(ZeroTestsExitCode, ProcessOutput.Drained "Test run summary: Zero tests ran")

    test <@ isZeroMatchRun true (ReportRequested(rep 0 0 0 0 0)) outcome @>
    test <@ isZeroMatchRun true (ReportRequested missingReport) outcome @>
    test <@ isZeroMatchRun true NoReportRequested outcome @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: unfiltered zero-test report with non-zero exit is RED (empty suite is a problem)`` () =
    let report = rep 0 0 0 0 0

    let result =
        classifyTestOutcome
            (ReportRequested report)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(8, ProcessOutput.Drained "Zero tests ran"))

    test <@ isFailed result @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: a timeout is TimedOut regardless of a flushed report`` () =
    let report = rep 5 5 0 0 0

    let result =
        classifyTestOutcome
            (ReportRequested report)
            false
            (TimeSpan.FromSeconds 30.0)
            ""
            (ProcessOutcome.TimedOut(TimeSpan.FromSeconds 30.0, ProcessOutput.Drained "stuck", KillOutcome.Killed))

    test <@ TestResult.isTimedOut result @>

// ---------------------------------------------------------------------------
// A KILLED host is an abort, and a real red is still a red.
//
// Under CPU load the gate reported large numbers of 0ms "failures". A 0ms failure is a
// test that never ran: the host was killed and everything it had not reached was written
// out in the same shape as a test that ran and failed. That is a non-result rendered as a
// definite negative — the fail-open degrade inverted, and more expensive, because a red
// gets investigated where a green merely gets trusted.
//
// Every test in this block has a partner asserting the OTHER direction. A fix that made a
// genuine mass failure look like an abort would be the same lie with the sign flipped.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a SIGKILLed host is an ABORT even though it flushed a report full of failures`` () =
    // The exact shape recorded in the incident: the host dies mid-suite and MTP still leaves a
    // report behind whose rows for tests it never reached are marked failed at 0ms.
    // Reading that report as the verdict is what minted the phantom mass regression.
    let phantomMassRegression = rep 2171 2032 139 0 0

    let result =
        classifyTestOutcome
            (ReportRequested phantomMassRegression)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(137, ProcessOutput.Drained "failed FsHotWatch.Tests.AbsFilePath.roundtrips (0ms)"))

    test <@ TestResult.isErrored result @>
    test <@ not (isFailed result) @>
    test <@ not (TestResult.verifiedGreen result) @>
    // Never a pass and never a failure: NOTHING was verified.
    test <@ TestResult.verdict result = NothingVerified @>

    // And the reason SAYS what killed it, so nobody has to infer "0ms means never ran".
    let reason = TestResult.output result
    test <@ reason.Contains "SIGKILL" @>
    test <@ reason.Contains "137" @>
    test <@ reason.ToUpperInvariant().Contains "NOTHING" @>
    // The partial report is named as a transcript, with its counts, rather than hidden.
    test <@ reason.Contains "PARTIAL" @>
    test <@ reason.Contains "139" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a killed host's partial report is described by its ROWS, not by a summary that never arrived`` () =
    // xUnit v3 writes a row as each test finishes but takes its summary counters only from
    // the assembly-finished message, which a crashed host never sends. Its report therefore
    // lists every row it reached beside a summary of zero tests (`other` holds the crash).
    // Describing that report by `summary.tests` told the reader "0 row(s)" about a report
    // that listed thousands (AUTOMATION-294 / AUTOMATION-1110).
    let rows =
        [ """{"name":"T.a","status":"passed"}"""
          """{"name":"T.b","status":"passed"}"""
          """{"name":"T.c","status":"failed"}""" ]
        |> String.concat ","

    let crashedHostReport =
        FsHotWatch.Ctrf.tryVerdictReport (
            """{"results":{"summary":{"tests":0,"passed":0,"failed":0,"pending":0,"skipped":0,"other":1},"tests":["""
            + rows
            + "]}}"
        )

    test <@ Result.isOk crashedHostReport @>

    let result =
        classifyTestOutcome
            (ReportRequested crashedHostReport)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(137, ProcessOutput.Drained ""))

    test <@ TestResult.isErrored result @>
    let reason = TestResult.output result
    test <@ reason.Contains "3 row(s), 1 of them marked failed" @>
    test <@ not (reason.Contains "0 row(s)") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``THE OTHER DIRECTION — a real mass failure is still RED, not an abort`` () =
    // Same report, same counts, same 139 failures. The ONLY difference is that the runner
    // reached its own exit and chose the code (MTP's 2 = "at least one test failed")
    // instead of being killed. This must stay a red, or the fix has merely inverted the
    // lie: a gate that reported every genuine regression as "the machine was busy" would
    // be worse than the bug it replaced.
    let realMassRegression = rep 2171 2032 139 0 0

    let result =
        classifyTestOutcome
            (ReportRequested realMassRegression)
            false
            (TimeSpan.FromMinutes 4.0)
            ""
            (ProcessOutcome.Failed(2, ProcessOutput.Drained "failed FsHotWatch.Tests.Foo.bar (312ms)"))

    test <@ isFailed result @>
    test <@ not (TestResult.isErrored result) @>
    test <@ TestResult.verdict result = Refuted @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a SIGABRTed host is an abort even when it wrote a CLEAN report`` () =
    // The direction that must NOT go green. Exit 134 is what a real gate run produced
    // (an unhandled TimeoutException → the runtime aborts). A clean report from a process
    // that never reached its own exit describes the part of the suite it got through, and
    // outcome 2 ("a report showing zero failures beats the exit code") would have called
    // that a pass.
    let partialButClean = rep 812 812 0 0 0

    let result =
        classifyTestOutcome
            (ReportRequested partialButClean)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(134, ProcessOutput.Drained ""))

    test <@ not (TestResult.verifiedGreen result) @>
    test <@ TestResult.isErrored result @>
    test <@ (TestResult.output result).Contains "SIGABRT" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a SIGABRTed host is reported as having ABORTED itself, not as killed (AUTOMATION-1425)`` () =
    // SIGABRT is what a .NET host raises on itself when the runtime ends the process (a
    // failed exception dispatch, a fail-fast), often with nothing written first. "KILLED"
    // sends the reader looking for a killer that does not exist.
    let result =
        classifyTestOutcome
            (ReportRequested(rep 812 812 0 0 0))
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(134, ProcessOutput.Drained ""))

    let reason = TestResult.output result
    test <@ TestResult.isErrored result @>
    test <@ reason.Contains "ABORTED itself (SIGABRT, exit 134)" @>
    test <@ not (reason.Contains "KILLED") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``on macOS a host that died of a signal points at the crash report the OS kept`` () =
    let abort: TerminatingSignal = { Number = 6; Name = "SIGABRT" }
    let kill: TerminatingSignal = { Number = 9; Name = "SIGKILL" }

    test <@ (describeSignalDeath true abort).Contains "~/Library/Logs/DiagnosticReports" @>
    test <@ not ((describeSignalDeath false abort).Contains "DiagnosticReports") @>
    // A SIGKILL leaves no crash report: nothing to point at.
    test <@ not ((describeSignalDeath true kill).Contains "DiagnosticReports") @>
    test <@ (describeSignalDeath true kill).StartsWith "test host was KILLED by SIGKILL (exit 137)" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the dirty-shutdown flake (exit 7) is STILL green — no regression`` () =
    // The guard against over-reach. Exit 7 is MTP's dirty shutdown, a code the runner
    // CHOSE; it is not a signal death, so the clean report still decides. If the new arm
    // swallowed it, every dirty shutdown would stop being a pass.
    let clean = rep 12 12 0 0 0

    let result =
        classifyTestOutcome
            (ReportRequested clean)
            false
            TimeSpan.Zero
            ""
            (ProcessOutcome.Failed(7, ProcessOutput.Drained "host crashed during shutdown"))

    test <@ TestResult.verifiedGreen result @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an abort report never counts the killed run's transcript as failures`` () =
    // The CONSOLE half. A killed host's capture still holds per-test rows, and
    // `formatFailureReport` would head them "N test(s) failed" — which is the sentence
    // that sent people hunting a regression that was not there.
    let transcript =
        "Discovering: probe\nfailed FsHotWatch.Tests.AbsFilePath.roundtrips (0ms)\nfailed FsHotWatch.Tests.Foo.bar (0ms)"

    let abort =
        formatAbortReport
            "FsHotWatch.Tests"
            savedLog
            (HostAbort.Ended("test host was KILLED by SIGKILL (exit 137)", transcript))
            transcript
        |> String.concat "\n"

    test <@ abort.Contains "ABORTED" @>
    test <@ abort.Contains "SIGKILL" @>
    test <@ abort.ToUpperInvariant().Contains "NOTHING WAS VERIFIED" @>
    test <@ abort.Contains "NOT a test failure" @>
    // It must NEVER produce the count-of-failures headline.
    test <@ not (abort.Contains "test(s) failed") @>
    // The transcript is still shown — it is the only evidence of how far the run got.
    test <@ abort.Contains "AbsFilePath.roundtrips" @>

    // THE OTHER DIRECTION: the same lines through the FAILURE report still say "failed",
    // because for a run that finished they are findings.
    let failure =
        formatFailureReport RedRunEnding.Exited [] "FsHotWatch.Tests" savedLog transcript
        |> String.concat "\n"

    test <@ failure.Contains "2 test(s) failed" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an aborted project is a HostAborted ledger entry, and a failed one still Error`` () =
    // The VERDICT half. At `Error` severity the abort was counted by `failingDiagnostics`,
    // so the exit code said 1 and `verdict.json` said `red` about a run in which nothing
    // failed.
    let aborted: TestResults =
        { Results =
            Map.ofList [ "ProjA", TestsErrored(HostAbort.NotUsable "test host was KILLED by SIGKILL (exit 137)") ]
          Elapsed = TimeSpan.Zero }

    let entry =
        (failuresOf noRunLog noReport Map.empty aborted |> List.exactlyOne).Entry

    test <@ entry.Severity = FsHotWatch.ErrorLedger.HostAborted @>
    test <@ FsHotWatch.ErrorLedger.ErrorEntry.isRunnerAbort entry @>
    // Never a failure, under EITHER warn-fail policy.
    test <@ not (FsHotWatch.ErrorLedger.ErrorEntry.isFailing true entry) @>
    test <@ not (FsHotWatch.ErrorLedger.ErrorEntry.isFailing false entry) @>
    // And not a DEFER either: the remedies are opposite, and "re-run once the build
    // settles" is advice that never arrives for a host killed by a busy box.
    test <@ not (FsHotWatch.ErrorLedger.ErrorEntry.isWaitingOnBuild entry) @>
    test <@ entry.Message.ToLowerInvariant().Contains "aborted" @>

    // THE OTHER DIRECTION: a genuine failure is untouched — still Error, still failing.
    let failed: TestResults =
        { Results = Map.ofList [ "ProjB", TestsFailed("Some.Test FAILED", false, TimeSpan.Zero) ]
          Elapsed = TimeSpan.Zero }

    let realFailures = failuresOf noRunLog noReport Map.empty failed
    test <@ not realFailures.IsEmpty @>

    test
        <@
            realFailures
            |> List.forall (fun f ->
                f.Entry.Severity = FsHotWatch.ErrorLedger.Error
                && FsHotWatch.ErrorLedger.ErrorEntry.isFailing true f.Entry
                && not (FsHotWatch.ErrorLedger.ErrorEntry.isRunnerAbort f.Entry))
        @>

// The teardown boundary, seen from the plugin that consumes it.
//
// A per-project timeout whose TEARDOWN also failed still has to become a terminal project
// result, and it has to stay distinguishable from the two things it is not: a suite whose
// tests failed, and a run that reported nothing at all.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classify: a timeout whose teardown never answered is still terminal, and says so`` () =
    let result =
        classifyTestOutcome
            (ReportRequested missingReport)
            false
            (TimeSpan.FromSeconds 300.0)
            ""
            (ProcessOutcome.TimedOut(
                TimeSpan.FromSeconds 300.0,
                ProcessOutput.DrainTimedOut("", TimeSpan.FromSeconds 2.0),
                KillOutcome.KillTimedOut(TimeSpan.FromSeconds 10.0)
            ))

    // Terminal, and TIMED OUT — never `TestsFailed`. Conflating the two would put a
    // wedged runner in the same bucket as a suite that ran and went red.
    test <@ TestResult.isTimedOut result @>
    test <@ not (isFailed result) @>

    // ...and the leaked tree rides on the text the operator reads, so "the project timed
    // out" is not mistaken for "and the runaway is over".
    match result with
    | TestsTimedOut(output, _, _, _) ->
        test <@ output.Contains "KILL TIMED OUT" @>
        test <@ output.Contains "STILL RUNNING" @>
    | other -> failwith $"expected TestsTimedOut, got %A{other}"

// =============================================================================
// The check must CONVERGE, never rest on a verdict
// nobody earned. One defect, two polarities.
//
// The pending-verification queue had exactly ONE drain trigger, the `BuildCompleted`
// handler. But on a scan `performScan` awaits BuildPlugin before dispatching the FCS
// tiers, so every symbol the SCAN discovers lands in the queue strictly AFTER the only
// event that could have run its tests. `BatchChecked` flushed those symbols, even
// computed their affected tests, then returned without running anything — so the queue
// was never drained and `check` reported whatever terminal status test-prune happened to
// hold: a stale `Completed` is a false green with symbols pending; a stale `Failed` is a
// permanently stuck red whose work never runs. Live: `check` returned in one second,
// exit 0, zero daemon activity, while the plugin's own log said "24 affected tests".
//
// Whoever DISCOVERS unverified symbols is responsible for RUNNING them.
// =============================================================================

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BatchChecked drains a pending queue instead of resting on a stale verdict`` () =
    // BatchChecked is the cohort seal — the first moment the scan's symbols are known —
    // and so the only event left that can drain them.
    withTempDir "tp-batch-drain" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"

        // A symbol awaiting verification, as a scan's FileChecked pass would leave it.
        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.foo" ])

        let ranMarker = Path.Combine(tmpDir, "p1-ran")

        let configs =
            [ { Project = "P1"
                Command = "sh"
                Args = $"-c \"touch {ranMarker}; exit 0\""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        // Deliberately no BuildCompleted: on a scan it has come and gone before these
        // symbols existed.
        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBatchChecked(fakeBatchChecked [ "Lib.fs" ])
        await.Wait(TimeSpan.FromSeconds 15.0) |> ignore
        // The terminal status is reported inside the fold; its debt reaches disk when
        // the fold is published, so wait for the owner to rest.
        waitForQuiescent host 15000

        // It RAN the covering tests rather than reporting on them ...
        test <@ File.Exists ranMarker @>

        // ... and only then went green.
        let queue = PendingQueueHelpers.loadQueue tmpDir
        test <@ not (queue.Contains("Lib.foo")) @>

        match host.GetStatus("test-prune") with
        | Some(Completed _) -> ()
        | other -> Assert.Fail($"expected an EARNED Completed after the drain, got %A{other}"))

// =============================================================================
// An unreadable ledger is not an empty one.
//
// The queue file records what is still OWED, so when it cannot be READ the debt is
// UNKNOWN — and "unknown" is not "nothing". `load` swallowed a corrupt/truncated sidecar
// into `empty`, byte-identical to what a genuinely clean queue produces, so the entire
// outstanding test debt vanished into a `with _ -> empty` and the module broke its own
// stated invariant: the queue may only err toward OVER-testing.
//
// The boundary that keeps the fix honest: "the file does not exist" (first run, fresh
// clone) and "the file exists and I could not read it" are DIFFERENT facts. The first is
// legitimately empty; collapsing them either wedges every fresh clone into a permanent
// full suite or re-opens the hole. All three tests below pin that boundary.
// =============================================================================

/// The two-project runner these tests share. P1 covers `Lib.foo` and P2 covers `Lib.debt`,
/// so an impact-filtered selection driven by a changed `Lib.foo` runs P1 and SKIPS P2,
/// while a widened full-suite run touches both.
let private ledgerRunner (project: string) (marker: string) : TestConfig =
    { Project = project
      Command = "sh"
      Args = $"-c \"touch {marker}; exit 0\""
      Group = "default"
      Environment = []
      FilterTemplate = None
      ClassJoin = " "
      TimeoutSec = None
      ReportVerificationFormat = AutoDetect
      Starvation = None
      CheckSkip = None
      NameHungTests = false
      Weight = 1.0
      AlwaysClasses = [] }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an UNREADABLE ledger widens to the FULL suite rather than greening on nothing`` () =
    // The sidecar EXISTS but is truncated mid-array — a crashed/torn write — and it once
    // held real debt (Lib.debt, covered by P2, never proven green). Catching the parse
    // throw and returning `empty` makes the drain gate (`if Set.isEmpty pendingQueueRef
    // then return`) read "nothing owed", run ZERO tests, and rest on a green verdict.
    //
    // `Unreadable` is a DIFFERENT VALUE that cannot be mistaken for an empty queue, and a
    // selection made without the ledger cannot be trusted — so the run widens to every
    // configured project in full, the only scope that discharges a debt of unknown
    // membership.
    withTempDir "tp-ledger-unreadable" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"
        PendingQueueHelpers.seedCoveredSymbol db "Lib.debt" "Debt.fs" "P2" "P2Tests" "debtTest"

        // The file EXISTS: this is emphatically not a fresh clone.
        let path = FsHotWatch.TestPrune.PendingVerification.sidecarPath tmpDir
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, "[\"Lib.deb")

        let p1Ran = Path.Combine(tmpDir, "p1-ran")
        let p2Ran = Path.Combine(tmpDir, "p2-ran")
        let configs = [ ledgerRunner "P1" p1Ran; ledgerRunner "P2" p2Ran ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        // The cold-scan shape again: BatchChecked is the only event that can drain what
        // the scan discovered.
        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBatchChecked(fakeBatchChecked [ "Lib.fs" ])
        await.Wait(TimeSpan.FromSeconds 15.0) |> ignore
        // The terminal status is reported inside the fold; its debt reaches disk when
        // the fold is published, so wait for the owner to rest.
        waitForQuiescent host 15000

        // It RAN — an unreadable ledger owes MORE testing, never less ...
        test <@ File.Exists p1Ran @>
        // ... and it ran EVERYTHING. P2 is the project a filtered selection skips, and
        // the one holding the debt the corrupt file swallowed.
        test <@ File.Exists p2Ran @>

        // And it SELF-HEALS: a full suite passed every configured project, so every symbol
        // the lost ledger could have held is verified and the corrupt file is rewritten.
        // The next session loads a readable ledger and goes back to impact filtering
        // rather than grinding a full suite forever.
        test <@ Set.isEmpty (LedgerHelpers.expectLoaded tmpDir) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a MISSING ledger (fresh clone) is legitimately empty and does NOT force a full suite`` () =
    // The trade this fix must NOT make: fail-open swapped for a stuck full suite. A fresh
    // clone has no ledger at all, which is a provable "nothing owed" and must stay a fast
    // no-op.
    //
    // "fresh clone" here means a fresh LEDGER. A repository with no
    // full-suite baseline does widen — once, to earn it — which is a different rule with
    // its own tests; this one is about the missing-vs-unreadable ledger boundary, so the
    // baseline is given.
    withTempDir "tp-ledger-missing" (fun tmpDir ->
        seedBaseline tmpDir [ "P1"; "P2" ]
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"
        PendingQueueHelpers.seedCoveredSymbol db "Lib.debt" "Debt.fs" "P2" "P2Tests" "debtTest"

        test <@ not (File.Exists(FsHotWatch.TestPrune.PendingVerification.sidecarPath tmpDir)) @>

        let p1Ran = Path.Combine(tmpDir, "p1-ran")
        let p2Ran = Path.Combine(tmpDir, "p2-ran")
        let configs = [ ledgerRunner "P1" p1Ran; ledgerRunner "P2" p2Ran ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        host.EmitBatchChecked(fakeBatchChecked [ "Lib.fs" ])

        // The batch was handled, and in the window a run would need to start, none did.
        // The expiry IS the expected outcome here, so it is asserted rather than ignored.
        waitForHandled host 1L 5000
        test <@ not (waitUntilTrue (fun () -> File.Exists p1Ran || File.Exists p2Ran) 3000) @>
        test <@ not (File.Exists p1Ran) @>
        test <@ not (File.Exists p2Ran) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a genuinely EMPTY ledger stays a fast no-op (not a widened run)`` () =
    // The other half of the boundary. Misclassify `[]` as unreadable and every idle daemon
    // grinds a full suite forever.
    withTempDir "tp-ledger-empty" (fun tmpDir ->
        // Seed a baseline, so the only rule under test is the ledger's.
        seedBaseline tmpDir [ "P1"; "P2" ]
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.foo" "Lib.fs" "P1" "P1Tests" "fooTest"
        PendingQueueHelpers.seedCoveredSymbol db "Lib.debt" "Debt.fs" "P2" "P2Tests" "debtTest"

        FsHotWatch.TestPrune.PendingVerification.save tmpDir Set.empty
        test <@ File.Exists(FsHotWatch.TestPrune.PendingVerification.sidecarPath tmpDir) @>

        let p1Ran = Path.Combine(tmpDir, "p1-ran")
        let p2Ran = Path.Combine(tmpDir, "p2-ran")
        let configs = [ ledgerRunner "P1" p1Ran; ledgerRunner "P2" p2Ran ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        host.EmitBatchChecked(fakeBatchChecked [ "Lib.fs" ])

        waitForHandled host 1L 5000
        test <@ not (waitUntilTrue (fun () -> File.Exists p1Ran || File.Exists p2Ran) 3000) @>
        test <@ not (File.Exists p1Ran) @>
        test <@ not (File.Exists p2Ran) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a symbol covered only by an unconfigured project stays owed`` () =
    // The symbol DB indexes test methods from EVERY project it analyzed, which is not the
    // set of projects fshw is configured to run. A symbol whose only covering tests live
    // in such a project was once DROPPED from the queue, so a configured-suite green
    // discharged somebody else's tests. Nothing ran them; nothing proved them. Unless the
    // project is declared excluded with a reason, the debt stays owed and the verdict
    // names the project that owes it.
    withTempDir "tp-unrunnable" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let db = Database.create dbPath

        // Lib.orphan's ONLY covering test lives in P2, which is not in `configs`.
        PendingQueueHelpers.seedCoveredSymbol db "Lib.orphan" "Orphan.fs" "P2" "P2Tests" "orphanTest"
        // P2 is in this tree: its test source is here, so it can still owe (AUTOMATION-1717).
        File.WriteAllText(Path.Combine(tmpDir, "P2Tests.fs"), "module P2Tests\n")

        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.ofList [ "Lib.orphan" ])

        // Only P1 is runnable. P2 is indexed but will never execute.
        let configs =
            [ { Project = "P1"
                Command = "sh"
                Args = "-c \"exit 0\""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBuildCompleted(BuildSucceeded)
        await.Wait(TimeSpan.FromSeconds 15.0) |> ignore
        waitForQuiescent host 20000

        let queue = PendingQueueHelpers.loadQueue tmpDir
        Assert.Contains("Lib.orphan", queue)

        match host.GetStatus("test-prune") with
        | Some(PluginStatus.Failed(msg, _, _)) -> Assert.Contains("P2", msg)
        | other -> Assert.Fail($"unrunnable debt must deny green and name its project: %A{other}"))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a plugin with a test run in flight reports BUSY, so no verdict can resolve mid-run`` () =
    // The third facet: `check` handed back a verdict WHILE the run that would have
    // produced it was still executing. "Busy" meant only "has events queued in its
    // mailbox", blind to the background work a handler launches via RunExclusive and then
    // returns from — so the host saw an idle mailbox and WaitForComplete resolved mid-run.
    // Live: a run launched 11:30:17, still executing at 11:30:34, and the daemon logged
    // "all plugins already terminal" while `check` exited 0.
    withTempDir "tp-busy-during-run" (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")

        let configs =
            [ { Project = "P1"
                Command = "sh"
                Args = "-c \"sleep 2; exit 0\""
                Group = "default"
                Environment = []
                FilterTemplate = None
                ClassJoin = " "
                TimeoutSec = None
                ReportVerificationFormat = AutoDetect
                Starvation = None
                CheckSkip = None
                NameHungTests = false
                Weight = 1.0
                AlwaysClasses = [] } ]

        let host = createModelHost (Unchecked.defaultof<_>) tmpDir
        let handler = create dbPath tmpDir (Some configs) None None None None []
        host.RegisterHandler(handler)

        let await = beginAwaitNextTerminal host "test-prune"
        host.EmitBuildCompleted(BuildSucceeded)

        // By the time status reaches Running the BuildCompleted handler has returned, so
        // the MAILBOX is drained and the only thing that can keep the plugin busy is the
        // background run itself.
        let isRunning () =
            match host.GetStatus("test-prune") with
            | Some(Running _) -> true
            | _ -> false

        waitUntil isRunning 5000
        test <@ isRunning () @>

        test <@ host.AnyPluginBusy() @>

        await.Wait(TimeSpan.FromSeconds 15.0) |> ignore

        match host.GetStatus("test-prune") with
        | Some(Completed _) -> ()
        | other -> Assert.Fail($"expected Completed once the in-flight run finished, got %A{other}"))

// --- an unanalysable file must not vanish from the impact graph ---
//
// A file whose symbol analysis fails contributes NO symbols, and the `Error` branch
// simply `return state`d: the file was dropped, the impact graph never saw it, a change
// to it diffed against nothing and selected NO tests, and the check went green having run
// nothing relevant — silently. It now forces the COARSE selection (every test project, in
// full) and says so loudly. Safe over-selection beats silent under-selection.

let private threeProjects =
    [ testConfigNamed "Alpha.Tests"
      testConfigNamed "Beta.Tests"
      testConfigNamed "Gamma.Tests" ]

[<Fact(Timeout = 15000)>]
let ``coarseFallbackProjects is a no-op while every file analyses cleanly`` () =
    // A healthy tree pays nothing: the dependency-fanout set passes through untouched.
    let fanout = Set.ofList [ "Beta.Tests" ]

    let result = coarseFallbackProjects threeProjects Set.empty fanout

    test <@ result = fanout @>

[<Fact(Timeout = 15000)>]
let ``one unanalysable file force-runs EVERY test project`` () =
    // The file is invisible to the symbol graph, so no per-symbol selection can be trusted
    // to cover it, and the whole suite is the only sound response to "I cannot tell you
    // what is affected".
    let unanalyzable = Set.ofList [ "src/Lib/Broken.fs" ]

    let result = coarseFallbackProjects threeProjects unanalyzable Set.empty

    test <@ result = Set.ofList [ "Alpha.Tests"; "Beta.Tests"; "Gamma.Tests" ] @>

[<Fact(Timeout = 15000)>]
let ``the coarse fallback is a superset of the dependency fanout, never a replacement`` () =
    // Both widenings are safe directions; neither may cancel the other out.
    let unanalyzable = Set.ofList [ "src/Lib/Broken.fs" ]
    let fanout = Set.ofList [ "Beta.Tests" ]

    let result = coarseFallbackProjects threeProjects unanalyzable fanout

    test <@ Set.isSubset fanout result @>
    test <@ result = Set.ofList [ "Alpha.Tests"; "Beta.Tests"; "Gamma.Tests" ] @>

[<Fact(Timeout = 15000)>]
let ``a non-empty coarse fallback disables the zero-affected skip gate`` () =
    // The skip gate in `runTestsWithImpact` greens with 0 tests run when there are no
    // affected classes AND no force-run projects, so a non-empty force-run set is what
    // keeps an unanalysable file away from that verdict. Asserted through the same
    // emptiness predicate `confirm` reads.
    let forceRun =
        coarseFallbackProjects threeProjects (Set.ofList [ "src/Lib/Broken.fs" ]) Set.empty

    test <@ not (Set.isEmpty forceRun) @>

[<Fact(Timeout = 15000)>]
let ``an unanalysable file is reported LOUDLY, naming the file and the reason`` () =
    // A log line and a plugin status the next file's `Completed` overwrites is nothing a
    // consumer can see. The diagnostic must name the file, carry the reason, and be at
    // least Warning severity so the default warn-fail policy denies the check a green.
    let reason = "Parse errors: XML comment is not placed on a valid language element."

    let entry = unanalyzableFileDiagnostic "src/Lib/Broken.fs" reason

    test <@ entry.Severity = FsHotWatch.ErrorLedger.Warning @>
    test <@ entry.Message.Contains "src/Lib/Broken.fs" @>
    test <@ entry.Message.Contains "XML comment is not placed on a valid language element." @>
    test <@ FsHotWatch.ErrorLedger.ErrorEntry.isFailing true entry @>

    let detail = entry.Detail |> Option.defaultValue ""
    test <@ detail.Contains "INVISIBLE to the impact graph" @>

// --- the full-suite scope is part of the task cache key ---

[<Fact(Timeout = 10000)>]
let ``cacheKeyFor: a confirm cannot replay an impact-filtered run's cached verdict`` () =
    // Everything else about the tree is identical — same symbols, empty queue, same deps
    // — so without the scope in the key, the first thing `fshw confirm` does on an
    // unchanged tree is hit the entry an earlier impact-filtered `check` wrote, replay its
    // green, and never start a test process: a filtered verdict laundered into a merge
    // verdict with no run at all.
    let keyWithScope (fullSuiteScope: string option) =
        cacheKeyFor
            (fun () -> "same-symbols")
            (fun () -> None)
            (fun () -> None)
            (fun () -> "same-structure")
            (fun () -> fullSuiteScope)
            (fun () -> Some "tree")
            (fun () -> false)
            (fun () -> true)
            (BuildCompleted BuildSucceeded)

    let innerLoopKey = keyWithScope None
    let fullSuiteKey = keyWithScope (Some "full")

    test <@ innerLoopKey.IsSome @>
    test <@ fullSuiteKey.IsSome @>
    test <@ innerLoopKey <> fullSuiteKey @>

[<Fact(Timeout = 10000)>]
let ``cacheKeyFor: the inner-loop key is unchanged by the scope salt`` () =
    // `None` rather than "impact" for the inner loop keeps the merkle entry OMITTED, so
    // the ordinary key stays byte-identical to the pre-feature one and existing on-disk
    // entries keep hitting. `confirm` pays for its own scope; the fast loop pays nothing.
    let withScopeThunk =
        cacheKeyFor
            (fun () -> "s")
            (fun () -> None)
            (fun () -> Some "deps")
            (fun () -> "struct")
            (fun () -> None)
            (fun () -> Some "tree")
            (fun () -> false)
            (fun () -> true)
            (BuildCompleted BuildSucceeded)

    // The same inputs, hand-built with no full-suite-scope entry at all.
    let expected =
        FsHotWatch.TaskCache.merkleCacheKey
            [ "plugin-version", "test-prune-merkle-v2"
              "event", "BuildCompleted"
              "input-tree", "tree"
              "changed-symbols", "s"
              "project-structure", "struct"
              "build-outcome", "succeeded"
              "depends-on", "deps" ]

    test <@ withScopeThunk = Some expected @>

[<Fact(Timeout = 10000)>]
let ``cacheKeyFor: two full-suite runs over the same tree DO share a key`` () =
    // Determinism of the key is not equivalence of the world. Reading this as "a second
    // `confirm` over an unchanged tree may replay a run that genuinely WAS full-suite" is
    // the belief behind the no-evidence replay bug: the key does not pin the TREE, because on a
    // cold scan BuildCompleted is dispatched before the FCS pass and `changed-symbols` is
    // empty whatever the tree holds.
    //
    // Sharing the key is still right — it lets a WARM daemon skip a redundant in-session
    // run, and lets the entry a `TestsFinished` writes be found by the next
    // `BuildCompleted`. What must not follow is a REPLAY into a process with no run of its
    // own; the session-evidence gate below forbids that.
    let fullSuiteKey () =
        cacheKeyFor
            (fun () -> "same")
            (fun () -> None)
            (fun () -> None)
            (fun () -> "same-structure")
            (fun () -> Some "full")
            (fun () -> Some "tree")
            (fun () -> false)
            (fun () -> true)
            (BuildCompleted BuildSucceeded)

    test <@ fullSuiteKey () = fullSuiteKey () @>

[<Fact(Timeout = 10000)>]
let ``cacheKeyFor refuses BuildCompleted while the process has NO test evidence`` () =
    // A cached BuildCompleted entry ASSERTS a test result, and a process whose own state
    // records no run may not make that assertion. `None` means no replay and no write,
    // exactly as a non-empty pending queue and an outstanding failure already do.
    let keyWithEvidence (hasEvidence: bool) =
        cacheKeyFor
            (fun () -> "same")
            (fun () -> None)
            (fun () -> None)
            (fun () -> "same-structure")
            (fun () -> Some "full")
            (fun () -> Some "tree")
            (fun () -> false)
            (fun () -> hasEvidence)
            (BuildCompleted BuildSucceeded)

    test <@ (keyWithEvidence false).IsNone @>
    // Once a run has covered something, the warm in-session fast path is back.
    test <@ (keyWithEvidence true).IsSome @>

[<Fact(Timeout = 10000)>]
let ``the TestsFinished WRITE is not gated on session evidence`` () =
    // The WRITE mints the entry the next BuildCompleted hits, and it is computed at
    // DISPATCH time — before the run this message carries has been folded into state, so
    // there IS no evidence to see. Gating it would mean the cache is never written and the
    // warm in-session fast path dies with it. Safe, because this key is never used for a
    // LOOKUP: the framework does not replay over a `Custom` message, whose payload is not
    // in its key (see PluginFrameworkTests).
    let allPassed =
        Custom(
            TestsFinished(
                { RunId = Guid.NewGuid()
                  StartedAt = DateTime.UtcNow
                  Origin = TestRunOrigin.Launched },
                { RunId = Guid.NewGuid()
                  TotalElapsed = TimeSpan.Zero
                  Outcome = Normal
                  Results = Map.ofList [ "ProjA", TestsPassed("ok", false, TimeSpan.Zero) ]
                  Verification = Ran RunScope.FullSuite },
                fullSuiteLaunch [ "ProjA" ]
            )
        )

    let key =
        cacheKeyFor
            (fun () -> "same")
            (fun () -> None)
            (fun () -> None)
            (fun () -> "same-structure")
            (fun () -> Some "full")
            (fun () -> Some "tree")
            (fun () -> false)
            // No evidence yet — this run is the one about to provide it.
            (fun () -> false)
            allPassed

    test <@ key.IsSome @>

// --- `confirm`'s scope is a PROJECTION of RunCoverage ---
//
// `classifyRunScope` derived `confirm`'s scope independently from `LastResults`, while the
// ledger decided what a run may CLEAR from `RunCoverage` — two answers to one question
// with nothing making them agree, so `confirm` could go green on a scope the ledger would
// never have granted. `scopeOf` is a VIEW of the ledger's own value, so they cannot
// disagree by construction.

[<Fact(Timeout = 10000)>]
let ``scopeOf: every project executed in FULL is the only whole-suite scope`` () =
    let projects = [ "Alpha.Tests"; "Beta.Tests" ]

    let everything =
        Map.ofList [ "Alpha.Tests", CoveredWholeProject; "Beta.Tests", CoveredWholeProject ]

    test <@ scopeOf projects everything = ScopeFull 2 @>

[<Fact(Timeout = 10000)>]
let ``scopeOf: a class-filtered project makes the run a SUBSET, never full-suite`` () =
    let projects = [ "Alpha.Tests"; "Beta.Tests" ]

    let oneFiltered =
        Map.ofList
            [ "Alpha.Tests", CoveredClasses(Set.ofList [ "SomeTests" ])
              "Beta.Tests", CoveredWholeProject ]

    test <@ scopeOf projects oneFiltered = ScopeFiltered(2, 2) @>

[<Fact(Timeout = 10000)>]
let ``scopeOf: an unfiltered run that SKIPPED a project is a subset`` () =
    let projects = [ "Alpha.Tests"; "Beta.Tests" ]
    let oneMissing = Map.ofList [ "Alpha.Tests", CoveredWholeProject ]
    test <@ scopeOf projects oneMissing = ScopeFiltered(1, 2) @>

[<Fact(Timeout = 10000)>]
let ``scopeOf: the zero-affected skip's empty green is NO SCOPE, not a full suite`` () =
    // The trap: `RanFullSuite` is vacuously TRUE for an empty map, and a run whose
    // coverage is empty verified nothing. `ScopeNone` is what the CLI refuses to call
    // green in either mode.
    test <@ scopeOf [ "Alpha.Tests" ] RunCoverage.none = ScopeNone 1 @>

[<Fact(Timeout = 10000)>]
let ``scopeOf: a repo with no test projects is not a covered suite`` () =
    // There is no evidence in a run of nothing.
    test <@ scopeOf [] RunCoverage.none = ScopeNone 0 @>

// A test run the daemon cannot SEE is evidence it cannot judge. The `run-tests` IPC
// command called `executeTests` directly on the IPC thread: no `RunExclusive "tests"`
// slot, no `Running` status, no busy accounting. During such a run the daemon's whole
// model read "at rest", so `fshw check` could exit 0 while the test process was alive and
// any concurrent FileChecked stamped a terminal status over it (the "✓ test-prune,
// started: with no elapsed:" signature).

/// A single-project config whose command touches `started`, waits (bounded) for `release`,
/// then touches `done` — so the test controls the in-flight window deterministically. The
/// script lives in a file so no argument-quoting rules apply.
///
/// `polls` is the caller's cap, at 20ms apiece: roughly twice its own `[<Fact(Timeout)>]`
/// budget, so a slow-but-correct run can never reach it. A capped-out `gatedWait` exits
/// non-zero INSTEAD of falling through, so `done` cannot be forged by a wait that gave up
/// — which the hand-rolled 10s cap this replaced did, on tests budgeted at 30s.
let private gatedRunConfig (tmpDir: string) (release: string) (polls: int) =
    let started = Path.Combine(tmpDir, "started")
    let doneFile = Path.Combine(tmpDir, "done")
    let scriptPath = Path.Combine(tmpDir, "gated-run.sh")

    File.WriteAllText(scriptPath, $"touch {started}\n" + gatedWait tmpDir release polls + $"\ntouch {doneFile}\n")

    let config =
        { Project = "GatedProject"
          Command = "sh"
          Args = scriptPath
          Group = "default"
          Environment = []
          FilterTemplate = None
          ClassJoin = " "
          TimeoutSec = Some 30
          ReportVerificationFormat = AutoDetect
          Starvation = None
          CheckSkip = None
          NameHungTests = false
          Weight = 1.0
          AlwaysClasses = [] }

    config, started, doneFile

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``run-tests: an in-flight command-driven run is visible to the daemon model`` () =
    withTempDir "tp-cmd-visible" (fun tmpDir ->
        withReleaseGate tmpDir "cmd-visible" (fun release ->
            let config, started, _doneFile = gatedRunConfig tmpDir release 3000

            let host = createModelHost (Unchecked.defaultof<_>) tmpDir
            let handler = create ":memory:" tmpDir (Some [ config ]) None None None None []
            host.RegisterHandler(handler)

            let cmdTask = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask

            try
                waitUntil (fun () -> File.Exists started) 15000
                test <@ File.Exists started @>

                // The test process is running, so the plugin must hold the exclusive "tests"
                // slot and report Running — otherwise a concurrent `fshw check` sees "at rest"
                // and exits 0 mid-execution.
                test <@ host.AnyPluginBusy() @>

                let statusDuringRun = host.GetStatus("test-prune")

                test
                    <@
                        match statusDuringRun with
                        | Some(Running _) -> true
                        | _ -> false
                    @>
            finally
                File.WriteAllText(release, "")

            cmdTask.Wait(TimeSpan.FromSeconds 20.0) |> ignore
            test <@ cmdTask.IsCompleted @>
            // The results JSON is unchanged by the accounting.
            test <@ cmdTask.Result.IsSome @>
            test <@ cmdTask.Result.Value.Contains("projects") @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileChecked while a test run is in flight must not report a terminal status`` () =
    withTempDir "tp-midrun-stamp" (fun tmpDir ->
        withReleaseGate tmpDir "midrun-stamp" (fun release ->
            let config, started, doneFile = gatedRunConfig tmpDir release 3000

            let host = createModelHost (Unchecked.defaultof<_>) tmpDir
            let handler = create ":memory:" tmpDir (Some [ config ]) None None None None []
            host.RegisterHandler(handler)

            let cmdTask = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask

            try
                waitUntil (fun () -> File.Exists started) 15000
                test <@ File.Exists started @>

                // An editor save during a long suite. Whatever its analysis outcome, the run
                // owns the status until TestsFinished delivers the earned verdict — analysis
                // diagnostics still reach the error ledger, so nothing is lost by staying
                // Running.
                let srcFile = Path.Combine(tmpDir, "Lib.fs")
                File.WriteAllText(srcFile, "module Lib\nlet x = 1\n")

                // Subscribe BEFORE the mid-run event: the bug is a TRANSIENT terminal, stamped
                // and immediately overwritten, which a polling sampler misses entirely.
                let terminalDuringRun = beginAwaitNextTerminal host "test-prune"

                host.EmitFileChecked(
                    { fakeFileCheckResult srcFile with
                        Source = "module Lib\nlet x = 1\n" }
                )

                // The run is provably still gated (`done` unwritten), so any terminal
                // transition observed inside this window is the manufactured status.
                let stampedMidRun = terminalDuringRun.Wait(TimeSpan.FromSeconds 3.0)
                test <@ not (File.Exists doneFile) @>
                test <@ not stampedMidRun @>
            finally
                File.WriteAllText(release, "")

            cmdTask.Wait(TimeSpan.FromSeconds 20.0) |> ignore
            test <@ cmdTask.IsCompleted @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a green run's Completed status carries its verdict`` () =
    // A ✓ with nothing to say is unrepresentable: the status carries what the run did, and
    // the history record holds the SAME summary — one channel, host-routed.
    withTempDir "tp-verdict" (fun tmpDir ->
        let host, _sentinel = withSingleProjectHarness tmpDir "VerdictProject"
        emitBuildAndWaitTerminal host

        match host.GetStatus("test-prune") with
        | Some(PluginStatus.Completed(_, v)) ->
            test <@ v.Summary.Contains "1 passed" @>
            test <@ v.Summary.Contains "0 failed" @>

            let record = List.head (host.GetHistory("test-prune"))
            test <@ record.Summary = Some v.Summary @>
        | other -> Assert.Fail($"expected Completed carrying a verdict, got: %A{other}"))

// `test-rerun` is the repo's "prove it ran" verb: it must never report success without
// running, so a slot held by another run QUEUES the force-run rather than declining it.

/// Like `gatedRunConfig`, but the script appends one line per invocation to a `runs` file,
/// so a test can COUNT executions rather than trusting a status.
let private countingGatedRunConfig (tmpDir: string) (release: string) (polls: int) =
    let started = Path.Combine(tmpDir, "started")
    let runs = Path.Combine(tmpDir, "runs")
    let scriptPath = Path.Combine(tmpDir, "counting-gated-run.sh")

    File.WriteAllText(
        scriptPath,
        $"echo run >> {runs}\n"
        + $"touch {started}\n"
        + gatedWait tmpDir release polls
        + "\n"
    )

    let config =
        { Project = "GatedProject"
          Command = "sh"
          Args = scriptPath
          Group = "default"
          Environment = []
          FilterTemplate = None
          ClassJoin = " "
          TimeoutSec = Some 30
          ReportVerificationFormat = AutoDetect
          Starvation = None
          CheckSkip = None
          NameHungTests = false
          Weight = 1.0
          AlwaysClasses = [] }

    config, started, runs

let private runCount (runs: string) =
    if File.Exists runs then
        File.ReadAllLines(runs)
        |> Array.filter (fun l -> l.Trim() <> "")
        |> Array.length
    else
        0

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = 60000)>]
let ``run-tests refused the slot is QUEUED and still runs — never a green it did not earn`` () =
    withTempDir "tp-rerun-queued" (fun tmpDir ->
        withReleaseGate tmpDir "rerun-queued" (fun release ->
            let config, started, runs = countingGatedRunConfig tmpDir release 6000

            let host = createModelHost (Unchecked.defaultof<_>) tmpDir
            let handler = create ":memory:" tmpDir (Some [ config ]) None None None None []
            host.RegisterHandler(handler)

            // Run #1 claims the slot and blocks on the gate.
            let first = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask
            waitUntil (fun () -> File.Exists started) 20000
            test <@ runCount runs = 1 @>

            // Run #2 arrives while the slot is HELD. Replying `busy` here means exit 0 having
            // executed nothing.
            let second = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask

            // Still queued, and still owed a reply.
            Thread.Sleep 500
            test <@ runCount runs = 1 @>
            test <@ not second.IsCompleted @>

            File.WriteAllText(release, "")

            first.Wait(TimeSpan.FromSeconds 30.0) |> ignore
            second.Wait(TimeSpan.FromSeconds 30.0) |> ignore

            test <@ first.IsCompleted @>
            test <@ second.IsCompleted @>

            // The suite executed TWICE, and the second reply is a real results payload rather
            // than a "busy" non-verdict.
            waitUntil (fun () -> runCount runs = 2) 20000
            test <@ runCount runs = 2 @>

            test <@ second.Result.IsSome @>
            let json = second.Result.Value
            test <@ json.Contains("projects") @>
            test <@ not (json.Contains("\"busy\"")) @>))

[<Fact(Timeout = 60000)>]
let ``a queued run-tests reply resolves — a refused claim can never strand the IPC caller`` () =
    // The hang the RunClaim DU makes impossible: the reply TCS lives inside the work
    // async, so a silently-dropped claim resolved nothing and the command's
    // `Async.AwaitTask reply.Task` waited forever.
    withTempDir "tp-rerun-noStrand" (fun tmpDir ->
        withReleaseGate tmpDir "rerun-nostrand" (fun release ->
            let config, started, _runs = countingGatedRunConfig tmpDir release 6000

            let host = createModelHost (Unchecked.defaultof<_>) tmpDir
            let handler = create ":memory:" tmpDir (Some [ config ]) None None None None []
            host.RegisterHandler(handler)

            let first = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask
            waitUntil (fun () -> File.Exists started) 20000

            // Three force-runs pile up behind the in-flight one; none may be stranded.
            let queued =
                [ for _ in 1..3 -> host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask ]

            File.WriteAllText(release, "")

            first.Wait(TimeSpan.FromSeconds 30.0) |> ignore

            for t in queued do
                t.Wait(TimeSpan.FromSeconds 30.0) |> ignore
                test <@ t.IsCompleted @>
                test <@ t.Result.IsSome @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``run-tests bounds its wait: a run that outlives the budget reports busy, never a verdict`` () =
    // The last unbounded seam is the reply wait. A 1-second budget against a gated,
    // never-releasing run must return the DISTINCT `busy` status, which the CLI maps to a
    // non-zero exit so it can never read as a pass the run did not produce.
    withTempDir "tp-rerun-bounded" (fun tmpDir ->
        withReleaseGate tmpDir "rerun-bounded" (fun release ->
            let config, started, _runs = countingGatedRunConfig tmpDir release 3000

            let host = createModelHost (Unchecked.defaultof<_>) tmpDir
            let handler = create ":memory:" tmpDir (Some [ config ]) None None None None []
            host.RegisterHandler(handler)

            try
                let json =
                    host.RunCommand("run-tests", [| """{"waitSec":1}""" |])
                    |> Async.RunSynchronously

                test <@ json.IsSome @>
                test <@ json.Value.Contains("\"busy\"") @>
                test <@ not (json.Value.Contains("\"projects\"")) @>
                // `busy` must describe a run that is really in flight. Its process may start
                // after the 1-second budget on a loaded machine, so wait for it, bounded.
                test <@ waitUntilTrue (fun () -> File.Exists started) 15000 @>
            finally
                // Let the daemon-side run finish so the temp dir can be cleaned.
                File.WriteAllText(release, "")
                waitUntil (fun () -> not (host.AnyPluginBusy())) 30000))

[<Fact(Timeout = 10000)>]
let ``cacheKeyFor: two trees with the same symbols and structure no longer share a key`` () =
    // ADR-059 §4: the key used to pin no tree. On a cold scan `changed-symbols` is empty
    // whatever the tree holds, so a comment edit computed the key of the green it followed.
    let keyOver (tree: string option) =
        cacheKeyFor
            (fun () -> "same-symbols")
            (fun () -> None)
            (fun () -> None)
            (fun () -> "same-structure")
            (fun () -> None)
            (fun () -> tree)
            (fun () -> false)
            (fun () -> true)
            (BuildCompleted BuildSucceeded)

    test <@ (keyOver (Some "sha256:t1")).IsSome @>
    test <@ keyOver (Some "sha256:t1") = keyOver (Some "sha256:t1") @>
    test <@ keyOver (Some "sha256:t1") <> keyOver (Some "sha256:t2") @>
    // A tree that cannot be read is uncacheable, never keyed on a placeholder.
    test <@ keyOver None = None @>

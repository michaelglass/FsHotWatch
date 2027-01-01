module FsHotWatch.Tests.VerdictEvidenceTests

open System
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.FakeClock

let private completed runId results =
    { RunId = runId
      TotalElapsed = TimeSpan.Zero
      Outcome = Normal
      Results = results
      Verification = RunVerification.ofResults results }

let private fullRun runId =
    completed runId (Map.ofList [ "Tests.fsproj", TestsPassed("one passed", false, TimeSpan.Zero) ])

/// A project model naming `projects` (each its own `.fsproj`): a project the model does not
/// name is never recorded as covered (AUTOMATION-1617).
let private modelOf (projects: string seq) =
    projects |> Seq.map (fun p -> p, p) |> Map.ofSeq

let private oneOpen =
    [ OpenObligation.Symbol("Library.changed", Set.singleton "Tests") ]

/// Mint evidence for the single configured project `Tests.fsproj`.
let private earn launchGeneration currentGeneration pending baseline (completion: TestRunCompleted) =
    EarnedEvidence.fromCompletion
        completion.RunId
        launchGeneration
        currentGeneration
        None
        (modelOf [ "Tests.fsproj" ])
        (Set.singleton "Tests.fsproj")
        pending
        baseline
        completion

[<Fact>]
let ``a refusal for what is still owed counts each kind and names the first few with their project`` () =
    let runtime = [ for n in 1..5 -> OpenObligation.Runtime($"src/F%d{n}.fs", "Unit") ]

    let owed =
        [ OpenObligation.Symbol("Lib.a", Set.ofList [ "Unit"; "Database" ])
          OpenObligation.Symbol("Lib.b", Set.empty) ]
        @ runtime
        @ [ OpenObligation.UnanalyzableFile "src/Broken.fs"
            OpenObligation.Failure("UnitTests.red", "Unit")
            OpenObligation.CoverageNotIngested("Database", "report missing")
            OpenObligation.Recovery "a ledger could not be read" ]

    let proof =
        earn (Some 1L) (Some 1L) owed None (fullRun (Guid.NewGuid())) |> Option.get

    Assert.Equal<string list>(
        [ "11 verification obligation(s) remain pending: "
          + "symbols 2 [Lib.a (Database, Unit); Lib.b (no covering project indexed)]; "
          + "runtime 5 [src/F1.fs (Unit); src/F2.fs (Unit); src/F3.fs (Unit); … +2 more]; "
          + "unanalyzable files 1 [src/Broken.fs]; "
          + "failures 1 [UnitTests.red (Unit)]; "
          + "coverage not ingested 1 [Database: report missing]; "
          + "recovery 1 [a ledger could not be read]" ],
        proof.FailureReasons
    )

[<Fact>]
let ``only actual current completion with discharged obligations earns evidence`` () =
    let result = fullRun (Guid.NewGuid())
    let proof = earn (Some 3L) (Some 3L) [] None result |> Option.get
    Assert.Equal(result.RunId, proof.RunId)
    Assert.Empty proof.FailureReasons
    // A launch with no model, or selected under a replaced one, earns nothing.
    Assert.True((earn None (Some 3L) [] None result).IsNone)
    Assert.True((earn (Some 2L) (Some 3L) [] None result).IsNone)
    // Remaining debt is a refusal the evidence carries, not a reason to drop it.
    Assert.NotEmpty((earn (Some 3L) (Some 3L) oneOpen None result |> Option.get).FailureReasons)

    // A completion cannot be claimed by a different launch.
    Assert.True(
        (EarnedEvidence.fromCompletion
            (Guid.NewGuid())
            (Some 3L)
            (Some 3L)
            None
            Map.empty
            (Set.singleton "Tests.fsproj")
            []
            None
            result)
            .IsNone
    )

[<Fact>]
let ``filtered completion requires the same model whole-project baseline`` () =
    let baseline =
        fullRun (Guid.NewGuid()) |> earn (Some 3L) (Some 3L) [] None |> Option.get

    let filtered =
        completed (Guid.NewGuid()) (Map.ofList [ "Tests.fsproj", TestsPassed("one passed", true, TimeSpan.Zero) ])

    let withoutBaseline = earn (Some 3L) (Some 3L) [] None filtered |> Option.get
    Assert.NotEmpty withoutBaseline.FailureReasons

    let withBaseline =
        earn (Some 3L) (Some 3L) [] (Some baseline) filtered |> Option.get

    Assert.Empty withBaseline.FailureReasons
    // A baseline from a replaced model vouches for nothing in the current one.
    let staleBaseline =
        earn (Some 4L) (Some 4L) [] (Some baseline) filtered |> Option.get

    Assert.NotEmpty staleBaseline.FailureReasons

[<Fact>]
let ``missing and errored outcomes remain refusal evidence`` () =
    let mixed =
        completed
            (Guid.NewGuid())
            (Map.ofList
                [ "Tests.fsproj", TestsPassed("passed", false, TimeSpan.Zero)
                  "Integration.fsproj", TestsErrored(HostAbort.NotUsable "host exited without a report") ])

    let proof = earn (Some 1L) (Some 1L) [] None mixed |> Option.get
    Assert.Contains(proof.FailureReasons, fun reason -> reason.Contains "Integration.fsproj")
    let missing = completed (Guid.NewGuid()) Map.empty
    Assert.NotEmpty((earn (Some 1L) (Some 1L) [] None missing |> Option.get).FailureReasons)

[<Fact>]
let ``a red full suite is no whole-project baseline: a filtered recovery refuses until a whole project passes`` () =
    let red =
        completed (Guid.NewGuid()) (Map.ofList [ "Tests.fsproj", TestsFailed("one failed", false, TimeSpan.Zero) ])
        |> earn (Some 1L) (Some 1L) oneOpen None
        |> Option.get

    let rerun =
        completed
            (Guid.NewGuid())
            (Map.ofList [ "Tests.fsproj", TestsPassed("fixed test passed", true, TimeSpan.Zero) ])

    // The red run is evidence of what it ran, and it refuses a green.
    Assert.NotEmpty red.FailureReasons
    // A red project never counts as covered (AUTOMATION-1581): a host that stopped early
    // reported only the tests it reached, so a filtered green still lacks a baseline.
    let afterRed = earn (Some 1L) (Some 1L) [] (Some red) rerun |> Option.get
    Assert.Contains(afterRed.FailureReasons, fun reason -> reason.Contains "without a whole-project baseline")

    // Positive control: coverage a green whole-project run earned is carried through a
    // later red run, so the same filtered green is accepted once nothing is owed...
    let green =
        fullRun (Guid.NewGuid()) |> earn (Some 1L) (Some 1L) [] None |> Option.get

    let redAfterGreen =
        completed (Guid.NewGuid()) (Map.ofList [ "Tests.fsproj", TestsFailed("one failed", false, TimeSpan.Zero) ])
        |> earn (Some 1L) (Some 1L) oneOpen (Some green)
        |> Option.get

    Assert.Empty((earn (Some 1L) (Some 1L) [] (Some redAfterGreen) rerun |> Option.get).FailureReasons)
    // ...and refused while the red is still owed.
    Assert.NotEmpty((earn (Some 1L) (Some 1L) oneOpen (Some redAfterGreen) rerun |> Option.get).FailureReasons)

[<Theory>]
[<InlineData("aborted", "run aborted")>]
[<InlineData("no-obligations", "no project obligations")>]
[<InlineData("unexpected-failure", "Unexpected.fsproj")>]
[<InlineData("unexpected-timeout", "Unexpected.fsproj")>]
[<InlineData("no-match", "no tests verified")>]
let ``actual completion preserves every independent refusal reason`` (kind: string, expected: string) =
    let result =
        match kind with
        | "unexpected-failure" -> TestsFailed("failure", false, TimeSpan.Zero)
        | "unexpected-timeout" -> TestsTimedOut("timed out", TimeSpan.FromSeconds 1.0, false, TimeSpan.Zero)
        | "no-match" -> TestsNoMatch("no match", TimeSpan.Zero)
        | _ -> TestsPassed("passed", false, TimeSpan.Zero)

    let project =
        if kind.StartsWith("unexpected-", StringComparison.Ordinal) then
            "Unexpected.fsproj"
        else
            "Tests.fsproj"

    let completion = completed (Guid.NewGuid()) (Map.ofList [ project, result ])

    let completion =
        if kind = "aborted" then
            { completion with
                Outcome = Aborted "shutdown" }
        else
            completion

    let expectedProjects =
        if kind = "no-obligations" then
            Set.empty
        else
            Set.singleton "Tests.fsproj"

    let proof =
        EarnedEvidence.fromCompletion
            completion.RunId
            (Some 1L)
            (Some 1L)
            None
            Map.empty
            expectedProjects
            []
            None
            completion
        |> Option.get

    Assert.Contains(proof.FailureReasons, fun reason -> reason.Contains expected)

[<Fact>]
let ``same-model baseline accounts untouched and no-match siblings without hiding current failures`` () =
    let expected = Set.ofList [ "Tests.fsproj"; "Sibling.fsproj" ]

    let baselineCompletion =
        completed
            (Guid.NewGuid())
            (Map.ofList
                [ "Tests.fsproj", TestsPassed("passed", false, TimeSpan.Zero)
                  "Sibling.fsproj", TestsPassed("passed", false, TimeSpan.Zero) ])

    let mint baseline (completion: TestRunCompleted) =
        EarnedEvidence.fromCompletion
            completion.RunId
            (Some 1L)
            (Some 1L)
            None
            (modelOf expected)
            expected
            []
            baseline
            completion
        |> Option.get

    let baseline = mint None baselineCompletion

    for sibling in [ None; Some(TestsNoMatch("filter found no matching tests", TimeSpan.Zero)) ] do
        let results =
            let current =
                Map.ofList [ "Tests.fsproj", TestsPassed("passed", true, TimeSpan.Zero) ]

            match sibling with
            | None -> current
            | Some result -> Map.add "Sibling.fsproj" result current

        let current = completed (Guid.NewGuid()) results
        Assert.Empty((mint (Some baseline) current).FailureReasons)
        Assert.NotEmpty((mint None current).FailureReasons)

    let refused =
        completed
            (Guid.NewGuid())
            (Map.ofList
                [ "Tests.fsproj", TestsPassed("passed", true, TimeSpan.Zero)
                  "Sibling.fsproj", TestsDeferred "input changed" ])
        |> mint (Some baseline)

    Assert.Contains(refused.FailureReasons, fun reason -> reason.Contains "input changed")

[<NoEquality; NoComparison>]
type private EvidenceDomain =
    { Proof: EarnedEvidence option }

    interface IEarnedEvidenceState with
        member this.EarnedEvidence = this.Proof

[<Fact>]
let ``evidence and event retirement share the same immutable publication`` () =
    let store = FsHotWatch.PluginWorkOwner.Store()
    let owner = FsHotWatch.PluginWorkOwner.Owner({ Proof = None }, store, "tests")
    let identity = owner.AdmitEvent()
    let before = store.Snapshot
    let proof = fullRun (Guid.NewGuid()) |> earn (Some 1L) (Some 1L) [] None
    owner.CommitEvent(identity, { Proof = proof })
    let after = store.Snapshot
    Assert.True before.IsBusy
    Assert.Empty before.Evidence
    Assert.False after.IsBusy
    Assert.Single after.Evidence |> ignore
    // A pinned publication never learns later evidence.
    Assert.True before.IsBusy
    Assert.Empty before.Evidence

[<Fact>]
let ``client observation inhibits idle exit without keeping observed work busy`` () =
    let store = FsHotWatch.PluginWorkOwner.Store()
    let before = store.Snapshot
    let lease = store.Observe()
    let observed = store.Snapshot
    // A watching client is a reason not to exit, and no reason to call the host busy:
    // the work it observes is exactly as finished as it was a moment ago.
    Assert.Equal(0, before.ObserverCount)
    Assert.Equal(1, observed.ObserverCount)
    Assert.False observed.IsBusy
    lease.Dispose()
    // Releasing twice is the ordinary shape of a `use` inside a task that also faults.
    lease.Dispose()
    Assert.Equal(0, store.Snapshot.ObserverCount)
    // A pinned publication keeps the count it was published with.
    Assert.Equal(1, observed.ObserverCount)

/// A host that publishes a model and registers the analysis-only TestPrune: it MINTS
/// evidence, so a verdict wait may ask it for some.
let private evidenceMintingHost (repoRoot: string) =
    let host = FsHotWatch.PluginHost.PluginHost.create sharedChecker.Value repoRoot
    host.WorkStore.PublishProjectModelWithFiles(fixtureModel, Set.empty)

    host.RegisterHandler(
        FsHotWatch.TestPrune.TestPrunePlugin.create
            (System.IO.Path.Combine(repoRoot, "wait.db"))
            repoRoot
            None
            None
            None
            None
            None
            []
    )

    host

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a reported terminal status cannot mint evidence after its event drains`` () =
    withTempDir "verdict-wait-unearned" (fun repoRoot ->
        let host = evidenceMintingHost repoRoot

        // A plugin that CLAIMS success. The claim carries no run, no coverage and no
        // discharged obligations — it must remain legal to report progress without
        // gaining the ability to end a verdict wait.
        host.RegisterHandler
            { Name = PluginName.create "claims-success"
              Init = ()
              Update =
                fun ctx state _ ->
                    async {
                        ctx.ReportStatus(
                            Completed(System.DateTime.UtcNow, RunVerdict.create "claimed success" System.TimeSpan.Zero)
                        )

                        return state
                    }
              Commands = []
              Subscriptions = Set.singleton SubscribeFileChanged
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        host.EmitFileChanged(SourceChanged [ "Unverified.fs" ])
        waitForQuiescent host 10000

        // Positive controls: the claim really was published, and the event really drained.
        Assert.True(
            host.GetAllStatuses()
            |> Map.exists (fun _ status -> PluginStatus.isTerminal status)
        )

        Assert.False(host.AnyPluginBusy())
        // Nothing earned it: no receipt exists for the published model.
        Assert.Empty host.WorkSnapshot.Evidence
        Assert.Empty host.WorkSnapshot.AnalysisEvidence

        let waiting =
            FsHotWatch.Daemon.waitForVerdict
                host
                (FsHotWatch.Ipc.WaitBound.After(System.TimeSpan.FromSeconds 1.0))
                CancellationToken.None

        Assert.Throws<System.TimeoutException>(fun () -> waiting.GetAwaiter().GetResult())
        |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a verdict wait ends on the analysis receipt its cohort seal earned`` () =
    withTempDir "verdict-wait-earned" (fun repoRoot ->
        let host = evidenceMintingHost repoRoot

        host.EmitBatchChecked
            { fakeBatchChecked [] with
                ModelGeneration = Some fixtureModelGeneration }

        waitForQuiescent host 10000
        Assert.Single host.WorkSnapshot.AnalysisEvidence |> ignore

        // The control for the test above: with evidence for the current model, the same
        // wait resolves instead of timing out.
        FsHotWatch.Daemon.waitForVerdict
            host
            (FsHotWatch.Ipc.WaitBound.After(System.TimeSpan.FromSeconds 5.0))
            CancellationToken.None
        |> fun waiting -> waiting.GetAwaiter().GetResult())

// ---------------------------------------------------------------------------
// A build that FAILED is an answer about the model it failed under.
// ---------------------------------------------------------------------------

[<Fact>]
let ``a completed build failure is evidence about the model it failed under`` () =
    let failure =
        CompletedBuildFailure.fromFailure (Some 3L) "Build failed: FS0039" |> Option.get

    Assert.Equal(3L, failure.Generation)
    Assert.NotEmpty failure.FailureReasons

    // Nothing to be evidence ABOUT: a build that ran under no model says nothing about
    // the model the verdict is graded against.
    Assert.True((CompletedBuildFailure.fromFailure None "Build failed: FS0039").IsNone)
    Assert.True((CompletedBuildFailure.fromFailure (Some -1L) "Build failed: FS0039").IsNone)
    // A failure that names nothing is not a proof that anything failed.
    Assert.True((CompletedBuildFailure.fromFailure (Some 3L) "   ").IsNone)

/// A plugin state that owns a completed build failure, as `BuildPlugin`'s does. Minting
/// stays first-party; this is the fixture that proves the OWNER publishes it and the wait
/// consumes it, without spawning MSBuild.
type private FailedBuildState =
    { Failure: CompletedBuildFailure option }

    interface ICompletedBuildFailureState with
        member this.CompletedBuildFailure = this.Failure

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a verdict wait ends on a completed build failure, which mints no other receipt`` () =
    withTempDir "verdict-wait-red-build" (fun repoRoot ->
        let host = evidenceMintingHost repoRoot

        host.RegisterHandler
            { Name = PluginName.create "red-build"
              Init = { Failure = None }
              Update =
                fun _ _ _ ->
                    async {
                        return
                            { Failure = CompletedBuildFailure.fromFailure (Some fixtureModelGeneration) "Build failed" }
                    }
              Commands = []
              Subscriptions = Set.singleton SubscribeFileChanged
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        host.EmitFileChanged(SourceChanged [ "Broken.fs" ])
        waitForQuiescent host 10000

        // The point of the case: a red build leaves NO test receipt and NO analysis
        // receipt, so before this the evidence wait had nothing to end on and hung until
        // its timeout — on the one tree where the answer was already known.
        Assert.Empty host.WorkSnapshot.Evidence
        Assert.Empty host.WorkSnapshot.AnalysisEvidence
        Assert.NotEmpty host.WorkSnapshot.CompletedFailures

        FsHotWatch.Daemon.waitForVerdict
            host
            (FsHotWatch.Ipc.WaitBound.After(System.TimeSpan.FromSeconds 5.0))
            CancellationToken.None
        |> fun waiting -> waiting.GetAwaiter().GetResult())

// ---------------------------------------------------------------------------
// A configuration that turns every plugin off registers none.
// ---------------------------------------------------------------------------

/// A host as a daemon configured with no plugins builds it: a published model, an empty
/// registry.
let private pluginFreeHost (repoRoot: string) =
    let host = FsHotWatch.PluginHost.PluginHost.create sharedChecker.Value repoRoot
    host.WorkStore.PublishProjectModelWithFiles(fixtureModel, Set.empty)
    host

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a verdict wait over a host with no plugins registered resolves at once`` () =
    withTempDir "verdict-wait-no-plugins" (fun repoRoot ->
        let host = pluginFreeHost repoRoot

        // Nothing owns work and nothing owes a receipt, so the answer exists the moment
        // the wait starts. Waiting on would be waiting for evidence no plugin can produce.
        test <@ host.GetAllStatuses() |> Map.isEmpty @>
        test <@ not host.WorkSnapshot.IsBusy @>
        test <@ not host.WorkSnapshot.OffersEvidence @>

        FsHotWatch.Daemon.waitForVerdict
            host
            (FsHotWatch.Ipc.WaitBound.After(TimeSpan.FromSeconds 5.0))
            CancellationToken.None
        |> fun waiting -> waiting.GetAwaiter().GetResult())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a host with no plugins still waits for the work it owns, and names it`` () =
    withTempDir "verdict-wait-no-plugins-owned" (fun repoRoot ->
        // The control for the test above: an empty registry settles because it owns
        // nothing, not because an empty registry is waved through.
        let host = pluginFreeHost repoRoot
        let scan = host.WorkStore.BeginOperation "scan"

        let failure =
            Assert.Throws<TimeoutException>(fun () ->
                FsHotWatch.Daemon.waitForVerdict
                    host
                    (FsHotWatch.Ipc.WaitBound.After(TimeSpan.FromSeconds 1.0))
                    CancellationToken.None
                |> fun waiting -> waiting.GetAwaiter().GetResult())

        test <@ failure.Message.Contains "no plugins are registered" @>
        test <@ failure.Message.Contains "scan" @>

        host.WorkStore.EndOperation scan

        FsHotWatch.Daemon.waitForVerdict
            host
            (FsHotWatch.Ipc.WaitBound.After(TimeSpan.FromSeconds 5.0))
            CancellationToken.None
        |> fun waiting -> waiting.GetAwaiter().GetResult())

// ---------------------------------------------------------------------------
// A plugin that can only report a failed build owes no receipt.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a verdict wait over a green build with no receipt-minting plugin resolves at once`` () =
    withTempDir "verdict-wait-green-build-only" (fun repoRoot ->
        // A daemon configured with build and lint but no tests: `BuildPlugin` can hold a
        // completed failure, and nothing here can mint a test or analysis receipt. A green
        // build mints nothing, so a wait that asked this host for evidence could only end
        // at its deadline (an hour, from `check`) with every plugin already terminal.
        let host = pluginFreeHost repoRoot

        host.RegisterHandler
            { Name = PluginName.create "green-build"
              Init = { Failure = None }
              Update = fun _ state _ -> async { return state }
              Commands = []
              Subscriptions = Set.singleton SubscribeFileChanged
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        host.EmitFileChanged(SourceChanged [ "Green.fs" ])
        waitForQuiescent host 10000

        test <@ not host.WorkSnapshot.IsBusy @>
        test <@ List.isEmpty host.WorkSnapshot.CompletedFailures @>

        FsHotWatch.Daemon.waitForVerdict
            host
            (FsHotWatch.Ipc.WaitBound.After(TimeSpan.FromSeconds 5.0))
            CancellationToken.None
        |> fun waiting -> waiting.GetAwaiter().GetResult()

        // Owing nothing, it is asked for nothing — the same rule the CLI's receipt gate
        // applies to `modelReceipts`.
        test <@ not host.WorkSnapshot.OffersEvidence @>)

// ---------------------------------------------------------------------------
// A failure is committed, not resting: it neither ends the wait early nor is lost.
// ---------------------------------------------------------------------------

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``a committed failure waits for other owned cleanup and retains its identity at the deadline``
    (reachDeadline: bool)
    =
    withTempDir "verdict-wait-owned-failure" (fun repoRoot ->
        let host = pluginFreeHost repoRoot

        let entered =
            System.Threading.Tasks.TaskCompletionSource<unit>(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
            )

        let release =
            System.Threading.Tasks.TaskCompletionSource<unit>(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
            )

        let failure = InvalidOperationException("failed-owner original failure")

        let handler name update : PluginHandler<unit, unit> =
            { Name = PluginName.create name
              Init = ()
              Update = update
              Commands = []
              Subscriptions = Set.singleton SubscribeFileChanged
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        host.RegisterHandler(
            handler "held-owner" (fun _ state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged [ "hold.fs" ]) ->
                        entered.TrySetResult(()) |> ignore
                        do! release.Task |> Async.AwaitTask
                    | _ -> ()

                    return state
                })
        )

        host.RegisterHandler(
            handler "failed-owner" (fun _ state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged [ "fail.fs" ]) -> return raise failure
                    | _ -> return state
                })
        )

        let failedOwner () =
            host.FailedWork() |> List.filter (fun (name, _) -> name = "failed-owner")

        try
            host.EmitFileChanged(SourceChanged [ "hold.fs" ])
            entered.Task.WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()
            host.EmitFileChanged(SourceChanged [ "fail.fs" ])
            Assert.True(SpinWait.SpinUntil((fun () -> not (failedOwner ()).IsEmpty), TimeSpan.FromSeconds 10.0))

            // Positive control: the failure is committed while the sibling still owns work.
            Assert.True(host.AnyPluginBusy())
            test <@ host.BusyPluginNames() |> List.contains "held-owner" @>
            test <@ not (host.BusyPluginNames() |> List.contains "failed-owner") @>
            test <@ host.FaultedPlugins() |> List.isEmpty @>

            let timeout =
                if reachDeadline then
                    TimeSpan.FromMilliseconds 300.0
                else
                    TimeSpan.FromSeconds 10.0

            let waiting =
                FsHotWatch.Daemon.waitForAllTerminal host timeout CancellationToken.None

            if reachDeadline then
                let timedOut =
                    Assert.Throws<TimeoutException>(fun () -> waiting.GetAwaiter().GetResult())

                // The deadline names the work that held it, not the failure that did not.
                Assert.Contains("held-owner", timedOut.Message)
                Assert.True(host.AnyPluginBusy())
            else
                Assert.False(
                    waiting.Wait(TimeSpan.FromMilliseconds 300.0),
                    "a failed sibling cannot retire still-owned cleanup"
                )

            // At the deadline, or while still waiting, the failure keeps its owner and
            // the exact exception its fold raised.
            let name, recorded = Assert.Single(failedOwner ())
            Assert.Equal("failed-owner", name)
            Assert.Same(failure, recorded)

            release.TrySetResult(()) |> ignore

            let settled =
                if reachDeadline then
                    FsHotWatch.Daemon.waitForAllTerminal host (TimeSpan.FromSeconds 10.0) CancellationToken.None
                else
                    waiting

            settled.GetAwaiter().GetResult()
            Assert.False(host.AnyPluginBusy())

            // Rest does not launder the failure: it is still there, with the same identity.
            let name, recorded = Assert.Single(failedOwner ())
            Assert.Equal("failed-owner", name)
            Assert.Same(failure, recorded)
        finally
            release.TrySetResult(()) |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an in-flight verdict wait IS the client observation that inhibits idle exit`` () =
    withTempDir "verdict-wait-observed" (fun repoRoot ->
        // The counter this replaces lived beside the publication rather than in it: the
        // daemon incremented `activeVerdictWaits` around the RPC, and idle-exit read that
        // integer while reading the host's work from somewhere else. Two readings of one
        // fact can disagree. The lease is published with the work, so "a client is
        // waiting" and "the host owns nothing" are answered by the same snapshot.
        let host = evidenceMintingHost repoRoot
        Assert.Equal(0, host.WorkSnapshot.ObserverCount)

        let waiting =
            FsHotWatch.Daemon.waitForVerdict
                host
                (FsHotWatch.Ipc.WaitBound.After(TimeSpan.FromSeconds 2.0))
                CancellationToken.None

        Assert.True(waitUntilTrue (fun () -> host.WorkSnapshot.ObserverCount = 1) 5000)
        // A watcher is not work: it inhibits the exit and leaves the host at rest.
        Assert.False host.WorkSnapshot.IsBusy

        Assert.Throws<System.TimeoutException>(fun () -> waiting.GetAwaiter().GetResult())
        |> ignore

        // Released on EVERY exit, timeout included — the `finally` the counter needed.
        Assert.True(waitUntilTrue (fun () -> host.WorkSnapshot.ObserverCount = 0) 5000))

/// A state that owns ONLY analysis evidence — no test receipt, no build failure.
type private AnalysisOnlyState =
    { Analysis: AnalysisEvidence option }

    interface IAnalysisEvidenceState with
        member this.AnalysisEvidence = this.Analysis

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a plugin that mints only analysis evidence still offers receipts`` () =
    withTempDir "verdict-analysis-only-offer" (fun repoRoot ->
        // Each of the three evidence interfaces has to be able to answer "this host offers
        // receipts" ON ITS OWN. TestPrune implements two of them at once, so the
        // analysis-only arm was never the deciding one, and an embedder registering a
        // plugin that mints only analysis evidence would have been read as offering none —
        // which is the one reading that ungates a green without evidence (ADR-033).
        let host = FsHotWatch.PluginHost.PluginHost.create sharedChecker.Value repoRoot
        host.WorkStore.PublishProjectModelWithFiles(fixtureModel, Set.empty)

        host.RegisterHandler
            { Name = PluginName.create "analysis-only"
              Init = { Analysis = None }
              Update = fun _ state _ -> async { return state }
              Commands = []
              Subscriptions = Set.singleton SubscribeFileChanged
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        host.EmitFileChanged(SourceChanged [ "Analysed.fs" ])
        waitForQuiescent host 10000

        test <@ host.WorkSnapshot.OffersEvidence @>
        // It offers them and holds none, which is the refusal, not silence.
        test <@ List.isEmpty host.WorkSnapshot.AnalysisEvidence @>
        test <@ List.isEmpty host.WorkSnapshot.Evidence @>
        test <@ List.isEmpty host.WorkSnapshot.CompletedFailures @>)

/// A TestPrune host running `GatedTests`, a suite that passes once `release` exists and
/// blocks until then.
let private gatedTestHost (repoRoot: string) (release: string) =
    let host = FsHotWatch.PluginHost.PluginHost.create sharedChecker.Value repoRoot
    host.WorkStore.PublishProjectModelWithFiles(fixtureModel, Set.empty)

    host.RegisterHandler(
        FsHotWatch.TestPrune.TestPrunePlugin.create
            (System.IO.Path.Combine(repoRoot, "verdict.db"))
            repoRoot
            (Some
                [ { FsHotWatch.TestPrune.PluginTypes.TestConfig.Project = "GatedTests"
                    Command = "sh"
                    Args = "-c \"" + gatedWait repoRoot release 1500 + "\""
                    Group = "default"
                    Environment = []
                    FilterTemplate = None
                    ClassJoin = " "
                    TimeoutSec = None
                    ReportVerificationFormat = FsHotWatch.TestPrune.PluginTypes.AutoDetect
                    Starvation = None
                    CheckSkip = None
                    NameHungTests = false
                    Weight = 1.0
                    AlwaysClasses = [] } ])
            None
            None
            None
            None
            []
    )

    host

/// Start a forced run for a client, wait until it is running, then let the client go.
let private cancelForcedRun (host: FsHotWatch.PluginHost.PluginHost) =
    use client = new CancellationTokenSource()

    let run =
        Async.StartAsTask(host.RunCommand("run-tests", [| "{}" |]), cancellationToken = client.Token)

    run.ContinueWith(fun (t: System.Threading.Tasks.Task<string option>) -> t.Exception |> ignore)
    |> ignore

    let running () =
        match host.GetStatus "test-prune" with
        | Some(Running _) -> true
        | _ -> false

    Assert.True(waitUntilTrue running 10000, "the forced run never started")
    client.Cancel()
    Assert.True(waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 20000, "the host must come to rest")

/// A forced run cancelled because its client went away earns nothing: with no earlier
/// evidence, a verdict asked for afterwards finds no receipt to grade and refuses.
[<Fact(Timeout = 60000)>]
let ``a verdict after a cancelled forced run refuses when nothing else vouches for a green`` () =
    withTempDir "verdict-after-cancelled-run" (fun repoRoot ->
        withReleaseGate repoRoot "test-host" (fun release ->
            let host = gatedTestHost repoRoot release

            cancelForcedRun host

            Assert.True(host.WorkSnapshot.OffersEvidence)
            Assert.Empty host.WorkSnapshot.Evidence

            let waiting =
                FsHotWatch.Daemon.waitForVerdict
                    host
                    (FsHotWatch.Ipc.WaitBound.After(TimeSpan.FromSeconds 1.0))
                    CancellationToken.None

            Assert.Throws<TimeoutException>(fun () -> waiting.GetAwaiter().GetResult())
            |> ignore))

/// A cancelled forced run adds nothing to the evidence and takes nothing from it: the
/// receipt an earlier completed run earned is exactly what remains.
[<Fact(Timeout = 60000)>]
let ``a cancelled forced run leaves the evidence exactly as it found it`` () =
    withTempDir "evidence-after-cancelled-run" (fun repoRoot ->
        withReleaseGate repoRoot "test-host" (fun release ->
            let host = gatedTestHost repoRoot release

            // Positive control: an uncancelled forced run DOES earn a receipt here.
            System.IO.File.WriteAllText(release, "")
            host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously |> ignore
            waitForQuiescent host 20000

            let earned =
                host.WorkSnapshot.Evidence |> List.map (fun e -> e.RunId, e.FailureReasons)

            Assert.NotEmpty earned

            System.IO.File.Delete release
            cancelForcedRun host

            let remaining =
                host.WorkSnapshot.Evidence |> List.map (fun e -> e.RunId, e.FailureReasons)

            Assert.Equal<(Guid * string list) list>(earned, remaining)))

// ---------------------------------------------------------------------------
// Evidence across a re-evaluation: per-project compile-input identities.
// ---------------------------------------------------------------------------

[<Fact>]
let ``a project's input identity moves with its own options and its reference closure only`` () =
    let references =
        Map.ofList [ "Tests.fsproj", [ "Lib.fsproj" ]; "Lib.fsproj", []; "Tool.fsproj", [] ]

    let identities (own: Map<string, string>) =
        FsHotWatch.ProjectModel.ProjectInputs.compute
            [ "Tests.fsproj"; "Lib.fsproj"; "Tool.fsproj" ]
            (fun project -> Map.tryFind project own)
            (fun project -> Map.tryFind project references |> Option.defaultValue [])

    let before =
        identities (Map.ofList [ "Tests.fsproj", "t"; "Lib.fsproj", "l"; "Tool.fsproj", "x" ])

    let toolMoved =
        identities (Map.ofList [ "Tests.fsproj", "t"; "Lib.fsproj", "l"; "Tool.fsproj", "y" ])

    let libMoved =
        identities (Map.ofList [ "Tests.fsproj", "t"; "Lib.fsproj", "l2"; "Tool.fsproj", "x" ])

    // An unreferenced project moving leaves the test project where it was.
    test <@ before["Tests.fsproj"] = toolMoved["Tests.fsproj"] @>
    test <@ before["Tool.fsproj"] <> toolMoved["Tool.fsproj"] @>
    // A referenced project moving moves everything that compiles against it.
    test <@ before["Tests.fsproj"] <> libMoved["Tests.fsproj"] @>

    // Unknown options: no identity for the project or anything referencing it.
    let unknownLib = identities (Map.ofList [ "Tests.fsproj", "t"; "Tool.fsproj", "x" ])

    test
        <@
            not (unknownLib.ContainsKey "Lib.fsproj")
            && not (unknownLib.ContainsKey "Tests.fsproj")
        @>

    test <@ unknownLib.ContainsKey "Tool.fsproj" @>

    // A reference cycle has no identity.
    let cyclic =
        FsHotWatch.ProjectModel.ProjectInputs.compute [ "A.fsproj"; "B.fsproj" ] (fun _ -> Some "same") (fun project ->
            if project = "A.fsproj" then
                [ "B.fsproj" ]
            else
                [ "A.fsproj" ])

    test <@ Map.isEmpty cyclic @>

[<Fact>]
let ``two checkouts holding the same compile inputs publish the same identities`` () =
    // The test-evidence key reads these identities, so one that names a checkout's own
    // path can never match another checkout's: a test project's identity folds in those of
    // the projects it references, and must name them relatively too.
    let identities (root: string) =
        let p (rel: string) = System.IO.Path.Combine(root, rel)

        let references =
            Map.ofList [ p "tests/T/T.fsproj", [ p "src/Lib/Lib.fsproj" ]; p "src/Lib/Lib.fsproj", [] ]

        FsHotWatch.Daemon.portableProjectInputs
            root
            [ p "tests/T/T.fsproj"; p "src/Lib/Lib.fsproj" ]
            (fun project -> Some("options of " + System.IO.Path.GetRelativePath(root, project)))
            (fun project -> Map.tryFind project references |> Option.defaultValue [])
        |> Map.toList
        |> List.map (fun (project, identity) -> System.IO.Path.GetRelativePath(root, project), identity)

    test <@ identities "/work/ws-a" = identities "/work/ws-b" @>
    test <@ (identities "/work/ws-a").Length = 2 @>

/// Evidence for `Tests` (and `Other`) earned under generation 1, with their identities.
let private earnedUnder (expected: string list) (inputs: Map<string, string> option) =
    let results =
        expected
        |> List.map (fun project -> project, TestsPassed("passed", false, TimeSpan.Zero))
        |> Map.ofList

    let completion = completed (Guid.NewGuid()) results

    EarnedEvidence.fromCompletion
        completion.RunId
        (Some 1L)
        (Some 1L)
        inputs
        (expected |> List.map (fun project -> project, project + ".fsproj") |> Map.ofList)
        (Set.ofList expected)
        []
        None
        completion
    |> Option.get

[<Fact>]
let ``evidence is carried to a later model only for the projects whose inputs did not move`` () =
    let before = Map.ofList [ "Tests.fsproj", "t"; "Other.fsproj", "o" ]
    let evidence = earnedUnder [ "Tests"; "Other" ] (Some before)

    // Unchanged: carried whole, re-stamped, and the same run.
    let carried =
        EarnedEvidence.forModel 2L (Some(before |> Map.add "Tool.fsproj" "x")) evidence

    test <@ carried |> Option.map (fun e -> e.Generation, e.RunId) = Some(2L, evidence.RunId) @>
    test <@ EarnedEvidence.forModel 1L None evidence = Some evidence @>

    // One project moved: not carried as a whole, and it drops out of the coverage.
    let otherMoved = before |> Map.add "Other.fsproj" "o2"
    test <@ EarnedEvidence.forModel 2L (Some otherMoved) evidence = None @>
    test <@ EarnedEvidence.carriedCoverage (Some 2L) (Some otherMoved) (Some evidence) = Set.ofList [ "Tests" ] @>

    test
        <@
            EarnedEvidence.wholeProjectGap (Some 2L) (Some otherMoved) (Set.ofList [ "Tests"; "Other" ]) (Some evidence) = Set.ofList
                [ "Other" ]
        @>

    // Nothing to compare: carried nowhere.
    test <@ EarnedEvidence.forModel 2L None evidence = None @>
    test <@ EarnedEvidence.carriedCoverage (Some 2L) None (Some evidence) = Set.empty @>
    test <@ EarnedEvidence.carriedCoverage None (Some before) (Some evidence) = Set.empty @>

    // Evidence earned without identities vouches for its own model only.
    let blind = earnedUnder [ "Tests" ] None
    test <@ EarnedEvidence.forModel 2L (Some before) blind = None @>

    // An expected project whose `.fsproj` has no identity leaves the evidence blind too.
    let partial =
        earnedUnder [ "Tests"; "Other" ] (Some(Map.ofList [ "Tests.fsproj", "t" ]))

    test <@ EarnedEvidence.forModel 2L (Some before) partial = None @>

    // The retention rules read the carried evidence.
    test
        <@
            EarnedEvidence.retainedForZeroSelection (Some 2L) (Some before) (Some evidence)
            |> Option.isSome
        @>

    test
        <@
            EarnedEvidence.retainedForRun (Some 2L) (Some before) evidence.RunId (Some evidence)
            |> Option.isSome
        @>

    test <@ EarnedEvidence.retainedForRun (Some 2L) (Some before) (Guid.NewGuid()) (Some evidence) = None @>
    test <@ EarnedEvidence.retainedForZeroSelection None (Some before) (Some evidence) = None @>

[<Fact>]
let ``a sibling run in full but not expected is covered under its own model only`` () =
    // The run executed `Sibling` in full beside the one project it was launched for. That
    // covers `Sibling` under this model, but only expected projects have their identity
    // recorded, so nothing can show `Sibling` compiles from the same inputs later.
    let before = Map.ofList [ "Tests.fsproj", "t"; "Sibling.fsproj", "s" ]

    let completion =
        completed
            (Guid.NewGuid())
            (Map.ofList
                [ "Tests", TestsPassed("passed", false, TimeSpan.Zero)
                  "Sibling", TestsPassed("passed", false, TimeSpan.Zero) ])

    let evidence =
        EarnedEvidence.fromCompletion
            completion.RunId
            (Some 1L)
            (Some 1L)
            (Some before)
            (Map.ofList [ "Tests", "Tests.fsproj"; "Sibling", "Sibling.fsproj" ])
            (Set.ofList [ "Tests" ])
            []
            None
            completion
        |> Option.get

    test
        <@ EarnedEvidence.carriedCoverage (Some 1L) (Some before) (Some evidence) = Set.ofList [ "Tests"; "Sibling" ] @>

    test <@ EarnedEvidence.carriedCoverage (Some 2L) (Some before) (Some evidence) = Set.ofList [ "Tests" ] @>

[<Fact>]
let ``the host reads evidence from an earlier model as evidence about an unchanged current one`` () =
    withTempDir "verdict-evidence-carried" (fun repoRoot ->
        let host = FsHotWatch.PluginHost.PluginHost.create sharedChecker.Value repoRoot
        let before = Map.ofList [ "Tests.fsproj", "t" ]
        host.WorkStore.PublishProjectModelWithInputs(fixtureModelOf 1L, Set.empty, Some before)
        test <@ host.WorkSnapshot.ProjectModelInputs = Some(1L, before) @>

        // An unavailable model carries no identities.
        host.WorkStore.PublishProjectModelWithInputs(
            FsHotWatch.ProjectModel.Observation.Rediscovering 2L,
            Set.empty,
            Some before
        )

        test <@ host.WorkSnapshot.ProjectModelInputs = None @>
        host.WorkStore.PublishProjectModelWithFiles(fixtureModelOf 2L, Set.empty)
        test <@ host.WorkSnapshot.ProjectModelInputs = None @>)

[<Fact>]
let ``the host publishes a model's project options with the model, and none once it is gone`` () =
    withTempDir "verdict-evidence-options" (fun repoRoot ->
        let host = FsHotWatch.PluginHost.PluginHost.create sharedChecker.Value repoRoot
        let options = [ fixtureOptions () ]

        let published () =
            host.WorkSnapshot.ProjectModelOptions
            |> Option.map (fun (generation, projects) -> generation, projects |> List.map _.ProjectFileName)

        host.WorkStore.PublishProjectModelWithInputs(fixtureModelOf 1L, Set.empty, None, options = options)
        test <@ published () = Some(1L, options |> List.map _.ProjectFileName) @>

        host.WorkStore.PublishProjectModelWithInputs(
            FsHotWatch.ProjectModel.Observation.Rediscovering 2L,
            Set.empty,
            None,
            options = options
        )

        test <@ published () = None @>
        host.WorkStore.PublishProjectModelWithFiles(fixtureModelOf 2L, Set.empty)
        test <@ published () = None @>)

[<Fact>]
let ``evidence is carried to a new generation only while that generation's model is available`` () =
    let later: FsHotWatch.ProjectModel.Snapshot =
        { Generation = 2L
          Counts =
            { Discovered = 1
              Loaded = 0
              OptionsMapped = 0
              Registered = 0 } }

    for observation in
        [ FsHotWatch.ProjectModel.Observation.Unobserved
          FsHotWatch.ProjectModel.Observation.Rediscovering 2L
          FsHotWatch.ProjectModel.Observation.Unavailable(
              later,
              FsHotWatch.ProjectModel.UnavailableReason.LoadingFailed
          ) ] do
        let store = FsHotWatch.PluginWorkOwner.Store()
        let owner = FsHotWatch.PluginWorkOwner.Owner({ Proof = None }, store, "tests")
        let identity = owner.AdmitEvent()
        let proof = fullRun (Guid.NewGuid()) |> earn (Some 1L) (Some 1L) [] None
        owner.CommitEvent(identity, { Proof = proof })

        store.PublishProjectModelWithInputs(
            observation,
            Set.empty,
            Some(Map.ofList [ "Tests.fsproj", "t" ]),
            options = [ fixtureOptions () ]
        )

        let snapshot = store.Snapshot

        // No current model: nothing to carry the evidence to, so it keeps the generation it was earned under.
        test <@ snapshot.ProjectModelInputs = None @>
        test <@ snapshot.ProjectModelOptions.IsNone @>
        test <@ snapshot.Evidence |> List.map (fun evidence -> evidence.Generation) = [ 1L ] @>

// ---------------------------------------------------------------------------
// A host that ends idle with no evidence is answered, not waited on (FSHW-119).
// Time moves only on a `ManualClock`, so the grace is crossed when the test says.
// ---------------------------------------------------------------------------

/// How the one plugin of `unearnedHost` ends up: run by a change, reporting a status while
/// keeping no evidence, or never triggered at all (left `Idle`, FSHW-126).
type private UnearnedEnd =
    | ReportsOnChange of PluginStatus
    | NeverTriggered

/// A host whose one plugin offers analysis evidence and never earns any: the completion
/// path that publishes nothing.
let private unearnedHostOn (awakeNow: unit -> DateTime) (repoRoot: string) (ending: UnearnedEnd) =
    let host =
        FsHotWatch.PluginHost.PluginHost(sharedChecker.Value, repoRoot, awakeNow = awakeNow)

    host.WorkStore.PublishProjectModelWithFiles(fixtureModel, Set.empty)

    let report =
        match ending with
        | ReportsOnChange status -> fun (ctx: PluginCtx<_>) -> ctx.ReportStatus status
        | NeverTriggered -> ignore

    host.RegisterHandler
        { Name = PluginName.create "publishes-nothing"
          Init = { Analysis = None }
          Update =
            fun ctx state _ ->
                async {
                    report ctx
                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChanged
          CacheKey = None
          PrepareCommit = None
          Teardown = None }

    match ending with
    | ReportsOnChange _ ->
        host.EmitFileChanged(SourceChanged [ "Unearned.fs" ])
        waitForQuiescent host 10000
    | NeverTriggered -> ()

    // The state FSHW-109's hang ended in: no work owned, a host that offers evidence and
    // holds none for the current model.
    test <@ not host.WorkSnapshot.IsBusy @>
    test <@ host.WorkSnapshot.OffersEvidence @>
    test <@ not (FsHotWatch.Daemon.hasEvidenceForCurrentModel host.WorkSnapshot) @>
    host

let private unearnedHost = unearnedHostOn FsHotWatch.HostClock.awakeUtc

let private evidenceGrace = TimeSpan.FromSeconds 60.0

/// The verdict wait on `clock`, with a timeout the test never advances to unless it says.
let private verdictWaitWithin (bound: FsHotWatch.Ipc.WaitBound) (clock: ManualClock) host =
    FsHotWatch.Daemon.waitForEvidenceCore
        (FsHotWatch.HostClock.awakeUtcOn clock.Clock)
        host
        bound
        FsHotWatch.Daemon.waitForAllTerminalBusyStallThreshold
        evidenceGrace
        CancellationToken.None

let private verdictWaitOn clock host (timeout: TimeSpan) =
    verdictWaitWithin (FsHotWatch.Ipc.WaitBound.After timeout) clock host

/// The wait holds until the grace has passed on its clock, then returns, far inside its
/// ten-minute bound. The answer refuses: the wait minted nothing, so the receipt gate still
/// finds no evidence to grade a green on.
let private answeredOnceTheGraceRunsOut host =
    let clock = ManualClock()
    let wait = verdictWaitOn clock host (TimeSpan.FromMinutes 10.0)

    // The grace starts at the first idle sample.
    clock.AwaitSamples wait
    clock.Advance(evidenceGrace - TimeSpan.FromSeconds 1.0)
    clock.AwaitSamples wait
    test <@ not wait.IsCompleted @>

    clock.AdvanceSeconds 1.0
    waitUntilOr "the verdict wait answering once the grace ran out" (fun () -> wait.IsCompleted) HangWaitMs

    wait.GetAwaiter().GetResult()
    test <@ not (FsHotWatch.Daemon.hasEvidenceForCurrentModel host.WorkSnapshot) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a verdict wait over an idle host with no evidence is answered within the grace, not the timeout`` () =
    withTempDir "verdict-wait-idle-unearned" (fun repoRoot ->
        let host =
            unearnedHost
                repoRoot
                (ReportsOnChange(
                    Completed(DateTime.UtcNow, RunVerdict.create "completed, published nothing" TimeSpan.Zero)
                ))

        test
            <@
                host.GetAllStatuses()
                |> Map.forall (fun _ status -> PluginStatus.isTerminal status)
            @>

        answeredOnceTheGraceRunsOut host)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a verdict wait over a plugin left Idle with no work owned is answered within the grace`` () =
    withTempDir "verdict-wait-idle-never-ran" (fun repoRoot ->
        let host = unearnedHost repoRoot NeverTriggered
        test <@ host.GetAllStatuses() |> Map.forall (fun _ status -> status = Idle) @>
        answeredOnceTheGraceRunsOut host)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the grace does not answer for a plugin that is still Running`` () =
    withTempDir "verdict-wait-running-unearned" (fun repoRoot ->
        // The control: owning no work is not enough. A plugin still reporting `Running` may
        // yet publish its answer, so the wait keeps to its bound.
        let host = unearnedHost repoRoot (ReportsOnChange(Running DateTime.UtcNow))
        let clock = ManualClock()
        let timeout = TimeSpan.FromMinutes 10.0
        let wait = verdictWaitOn clock host timeout

        clock.AwaitSamples wait
        clock.Advance(evidenceGrace + TimeSpan.FromSeconds 1.0)
        clock.AwaitSamples wait
        clock.AwaitSamples wait
        test <@ not wait.IsCompleted @>

        clock.Advance timeout

        let failure =
            Assert.Throws<TimeoutException>(fun () -> wait.GetAwaiter().GetResult())

        test <@ failure.Message.Contains "timed out" @>)

/// A verdict wait, bounded at ten minutes by `boundOf`, over a plugin that stays Running and
/// reports progress every nine minutes: the wait, and the clock that drives it.
let private overProgressingRun
    (boundOf: TimeSpan -> FsHotWatch.Ipc.WaitBound)
    (judge: ManualClock -> Threading.Tasks.Task<unit> -> unit)
    =
    withTempDir "verdict-wait-progress" (fun repoRoot ->
        let clock = ManualClock()

        let host =
            unearnedHostOn
                (FsHotWatch.HostClock.awakeUtcOn clock.Clock)
                repoRoot
                (ReportsOnChange(Running DateTime.UtcNow))

        let wait = verdictWaitWithin (boundOf (TimeSpan.FromMinutes 10.0)) clock host
        clock.AwaitSamples wait

        clock.Advance(TimeSpan.FromMinutes 9.0)
        host.NoteProgress "publishes-nothing"
        clock.Advance(TimeSpan.FromMinutes 9.0)
        judge clock wait)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a check's wait outlasts its bound while a plugin progresses, and gives up a bound after the last progress`` () =
    overProgressingRun FsHotWatch.Ipc.WaitBound.WithoutProgress (fun clock wait ->
        clock.AwaitSamples wait
        clock.AwaitSamples wait
        test <@ not wait.IsCompleted @>

        clock.Advance(TimeSpan.FromMinutes 1.0)

        let failure =
            Assert.Throws<TimeoutException>(fun () -> wait.GetAwaiter().GetResult())

        test <@ failure.Message.Contains "WaitForComplete timed out after 00:10:00 without progress" @>
        test <@ failure.Message.Contains "publishes-nothing" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a client's own timeout is counted from the call, progress or not`` () =
    overProgressingRun FsHotWatch.Ipc.WaitBound.After (fun _ wait ->
        let failure =
            Assert.Throws<TimeoutException>(fun () -> wait.GetAwaiter().GetResult())

        test <@ not (failure.Message.Contains "without progress") @>)

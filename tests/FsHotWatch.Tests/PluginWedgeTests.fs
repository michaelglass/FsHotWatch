module FsHotWatch.Tests.PluginWedgeTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.IdleExit
open FsHotWatch.PluginHost
open FsHotWatch.PluginWedge
open FsHotWatch.Tests.TestHelpers

// a plugin `started:` with no completion past the bound is BY
// DEFINITION wedged. The daemon must say so periodically, in words, and recover —
// never serve a stale state forever.

let private now = DateTime(2026, 7, 14, 12, 0, 0, DateTimeKind.Utc)

let private bound = TimeSpan.FromMinutes 60.0
let private resultBound = TimeSpan.FromMinutes 5.0
let private escalate = TimeSpan.FromMinutes 5.0

/// A Running plugin that has reported no progress since it started.
let private silent (plugin: string, since: DateTime) : RunningStamp =
    { Plugin = plugin
      StartedAt = since
      Phase = PhaseStamp.Working since }

let private inputs running busy lastActivity =
    { Now = now
      RunningPlugins = running |> List.map silent
      QueuedResults = []
      AnyBusy = busy
      LastActivityAt = lastActivity }

/// A tick's inputs for one Running plugin whose result has been queued since `queuedAt`.
let private queued plugin since queuedAt =
    { Now = now
      RunningPlugins = [ silent (plugin, since) ]
      QueuedResults = [ plugin, queuedAt ]
      AnyBusy = true
      LastActivityAt = now }

// ---------------------------------------------------------------------------
// resolveBound — precedence, and no way to configure "never".
// ---------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``resolveBound uses the explicit wedge override when positive`` () =
    test <@ resolveBound (Some "10") None = TimeSpan.FromSeconds 10.0 @>

[<Fact(Timeout = 15000)>]
let ``resolveBound falls back to verdict deadline plus grace`` () =
    let expected = TimeSpan.FromMinutes 60.0 + WedgeGrace
    test <@ resolveBound None None = expected @>
    // Unparseable / non-positive overrides fall back too: there is deliberately no
    // way to disable the detector.
    test <@ resolveBound (Some "nope") None = expected @>
    test <@ resolveBound (Some "0") None = expected @>
    test <@ resolveBound (Some "-5") None = expected @>

[<Fact(Timeout = 15000)>]
let ``resolveBound derives from an overridden verdict deadline`` () =
    test <@ resolveBound None (Some "120") = TimeSpan.FromSeconds 120.0 + WedgeGrace @>

// ---------------------------------------------------------------------------
// classify — never healthy-by-default.
// ---------------------------------------------------------------------------

/// `age` and `quietFor` in minutes.
let private clockOf (age: float) (quietFor: float) : RunningClock =
    { Age = TimeSpan.FromMinutes age
      Phase = RunPhase.Working(TimeSpan.FromMinutes quietFor) }

[<Fact(Timeout = 15000)>]
let ``classify judges the time since the last progress, not the time since the start`` () =
    let since = now - TimeSpan.FromMinutes 300.0

    test
        <@
            classify bound since (clockOf 300.0 1.0) = RunningHealth.StillRunning(
                TimeSpan.FromMinutes 300.0,
                TimeSpan.FromMinutes 1.0
            )
        @>

    test <@ classify bound since (clockOf 300.0 60.0) = RunningHealth.Wedged(since, TimeSpan.FromMinutes 60.0) @>

[<Fact(Timeout = 15000)>]
let ``classify under the bound is StillRunning — cannot tell, says so`` () =
    let since = now - TimeSpan.FromMinutes 12.0

    test
        <@
            classify bound since (clockOf 12.0 12.0) = RunningHealth.StillRunning(
                TimeSpan.FromMinutes 12.0,
                TimeSpan.FromMinutes 12.0
            )
        @>

[<Fact(Timeout = 15000)>]
let ``classify past the bound is Wedged by definition`` () =
    let since = now - TimeSpan.FromMinutes 65.0

    test <@ classify bound since (clockOf 65.0 65.0) = RunningHealth.Wedged(since, TimeSpan.FromMinutes 65.0) @>

[<Fact(Timeout = 15000)>]
let ``the monitor ages a future since at zero, so it escalates nothing and declares no wedge`` () =
    let actions, buckets =
        decideTick
            bound
            bound
            (TimeSpan.FromMinutes 5.0)
            { Now = now
              RunningPlugins = [ silent ("p", now + TimeSpan.FromMinutes 3.0) ]
              QueuedResults = []
              AnyBusy = true
              LastActivityAt = now }
            Map.empty

    test <@ List.isEmpty actions @>
    test <@ buckets |> Map.toList |> List.map snd = [ 0 ] @>

// ---------------------------------------------------------------------------
// Wording — the exact words both surfaces share.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``wedgedText names the start time and the absent completion`` () =
    let since = DateTime(2026, 7, 14, 11, 38, 39, DateTimeKind.Utc)
    let text = wedgedText since (TimeSpan.FromMinutes 12.0)
    test <@ text = "WEDGED: started 11:38:39, no progress and no completion in 12m 0s" @>

[<Fact(Timeout = 15000)>]
let ``stillRunningText states the absence explicitly and names the bound`` () =
    let text =
        stillRunningText "analyzers" (TimeSpan.FromMinutes 5.0) (TimeSpan.FromMinutes 2.0) bound

    test <@ text.Contains "analyzers still running after 5m 0s" @>
    test <@ text.Contains "no completion posted" @>
    test <@ text.Contains "last progress 2m 0s ago; treated as wedged after 1h 0m without progress" @>

[<Fact(Timeout = 15000)>]
let ``wedgeRecoveryMessage says what the daemon found AND what it did`` () =
    let since = DateTime(2026, 7, 14, 11, 38, 39, DateTimeKind.Utc)
    let msg = wedgeRecoveryMessage "analyzers" since (TimeSpan.FromMinutes 65.0)
    test <@ msg.Contains "daemon was wedged on 'analyzers'" @>
    test <@ msg.Contains "WEDGED: started 11:38:39" @>
    test <@ msg.Contains "restarted it" @>

[<Fact(Timeout = 15000)>]
let ``unobservableWedgeMessage admits it cannot name the plugin`` () =
    let msg = unobservableWedgeMessage (TimeSpan.FromMinutes 70.0)
    test <@ msg.Contains "cannot tell which plugin" @>
    test <@ msg.Contains "failing closed" @>

// ---------------------------------------------------------------------------
// decideTick — escalation cadence, wedge declaration, honest limits.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``decideTick does nothing for a quiet idle host`` () =
    let actions, buckets =
        decideTick bound resultBound escalate (inputs [] false now) Map.empty

    test <@ List.isEmpty actions @>
    test <@ Map.isEmpty buckets @>

[<Fact(Timeout = 15000)>]
let ``decideTick logs one escalation per interval crossed, not one per tick`` () =
    let since = now - TimeSpan.FromMinutes 6.0
    let running = [ "test-prune", since ]

    let actions1, buckets1 =
        decideTick bound resultBound escalate (inputs running false now) Map.empty

    test
        <@ actions1 = [ TickAction.LogStillRunning("test-prune", TimeSpan.FromMinutes 6.0, TimeSpan.FromMinutes 6.0) ] @>

    // Same interval on the next tick: silent, the bucket is already logged.
    let actions2, _ =
        decideTick bound resultBound escalate (inputs running false now) buckets1

    test <@ List.isEmpty actions2 @>

[<Fact(Timeout = 15000)>]
let ``decideTick stays silent before the first escalation interval`` () =
    let running = [ "build", now - TimeSpan.FromMinutes 2.0 ]

    let actions, _ =
        decideTick bound resultBound escalate (inputs running false now) Map.empty

    test <@ List.isEmpty actions @>

[<Fact(Timeout = 15000)>]
let ``decideTick resets escalations for a NEW run of the same plugin`` () =
    let oldSince = now - TimeSpan.FromMinutes 20.0

    let _, buckets =
        decideTick bound resultBound escalate (inputs [ "build", oldSince ] false now) Map.empty

    // A NEW run 6 minutes ago escalates afresh — the old run's bucket must not
    // suppress it.
    let newSince = now - TimeSpan.FromMinutes 6.0

    let actions, newBuckets =
        decideTick bound resultBound escalate (inputs [ "build", newSince ] false now) buckets

    test <@ actions = [ TickAction.LogStillRunning("build", TimeSpan.FromMinutes 6.0, TimeSpan.FromMinutes 6.0) ] @>
    // ...and the retired run's bucket is pruned, not accumulated.
    test <@ newBuckets.Count = 1 @>

[<Fact(Timeout = 15000)>]
let ``decideTick declares a wedge past the bound`` () =
    let since = now - TimeSpan.FromMinutes 65.0

    let actions, _ =
        decideTick bound resultBound escalate (inputs [ "analyzers", since ] false now) Map.empty

    test <@ actions = [ TickAction.DeclareWedged("analyzers", since, TimeSpan.FromMinutes 65.0) ] @>

[<Fact(Timeout = 15000)>]
let ``decideTick spares a run past the bound that is still progressing, and says how long ago it progressed`` () =
    let stamp =
        { Plugin = "test-prune"
          StartedAt = now - TimeSpan.FromMinutes 71.0
          Phase = PhaseStamp.Working(now - TimeSpan.FromSeconds 20.0) }

    let actions, _ =
        decideTick
            bound
            resultBound
            escalate
            { inputs [] true now with
                RunningPlugins = [ stamp ] }
            Map.empty

    test
        <@ actions = [ TickAction.LogStillRunning("test-prune", TimeSpan.FromMinutes 71.0, TimeSpan.FromSeconds 20.0) ] @>

    let line =
        stillRunningText "test-prune" (TimeSpan.FromMinutes 71.0) (TimeSpan.FromSeconds 20.0) bound

    test <@ line.Contains "last progress 20s ago" @>

[<Fact(Timeout = 15000)>]
let ``decideTick declares a run wedged at the bound after its last progress`` () =
    let started = now - TimeSpan.FromMinutes 200.0

    let stamp =
        { Plugin = "test-prune"
          StartedAt = started
          Phase = PhaseStamp.Working(now - bound) }

    let actions, _ =
        decideTick
            bound
            resultBound
            escalate
            { inputs [] true now with
                RunningPlugins = [ stamp ] }
            Map.empty

    test <@ actions = [ TickAction.DeclareWedged("test-prune", started, bound) ] @>

[<Fact(Timeout = 15000)>]
let ``decideTick fails closed on busy-with-no-running-plugin past the bound`` () =
    // Work in flight, nothing Running, host silent for the whole bound: the
    // detector cannot NAME the plugin — it says that, and still recovers.
    let lastActivity = now - TimeSpan.FromMinutes 70.0

    let actions, _ =
        decideTick bound resultBound escalate (inputs [] true lastActivity) Map.empty

    test <@ actions = [ TickAction.DeclareUnobservableWedge(TimeSpan.FromMinutes 70.0) ] @>

[<Fact(Timeout = 15000)>]
let ``decideTick does NOT fail closed while busy host activity is recent`` () =
    // Busy with fresh activity is the normal dispatch window, not a wedge.
    let actions, _ =
        decideTick bound resultBound escalate (inputs [] true (now - TimeSpan.FromSeconds 30.0)) Map.empty

    test <@ List.isEmpty actions @>

[<Fact(Timeout = 15000)>]
let ``decideTick never declares a run that waits for admission, and logs since when it waits`` () =
    let queuedAt = now - TimeSpan.FromMinutes 180.0

    let stamp =
        { Plugin = "build"
          StartedAt = now - TimeSpan.FromMinutes 181.0
          Phase = PhaseStamp.AwaitingAdmission(AwaitedRun.Itself, queuedAt, queuedAt) }

    let actions, _ =
        decideTick
            bound
            resultBound
            escalate
            { inputs [] true now with
                RunningPlugins = [ stamp ] }
            Map.empty

    let wait =
        { Awaited = AwaitedRun.Itself
          Since = queuedAt
          WaitedFor = TimeSpan.FromMinutes 180.0 }

    test <@ actions = [ TickAction.LogAwaitingAdmission("build", wait) ] @>
    let since = queuedAt.ToLocalTime().ToString "HH:mm:ss"
    test <@ (admissionWaitText wait).StartsWith $"waiting for admission since %s{since} (3h 0m)" @>

// ---------------------------------------------------------------------------
// runTick — the live wiring: at-most-once recovery, escalations to the log.
// ---------------------------------------------------------------------------

let private deps
    (bound: TimeSpan)
    (running: unit -> (string * DateTime) list)
    (log: ResizeArray<string>)
    (wedges: ResizeArray<string>)
    : MonitorDeps =
    { Bound = bound
      ResultQueuedBound = resultBound
      EscalateEvery = escalate
      Now = fun () -> DateTime.UtcNow
      RunningPlugins = running >> List.map silent
      QueuedResults = fun () -> []
      Awaiting = fun _ -> ""
      AnyBusy = fun () -> false
      LastActivityAt = fun () -> DateTime.UtcNow
      Log = log.Add
      OnWedged = wedges.Add }

[<Fact(Timeout = 15000)>]
let ``runTick fires OnWedged AT MOST ONCE across ticks`` () =
    let log = ResizeArray()
    let wedges = ResizeArray()
    let since = DateTime.UtcNow - TimeSpan.FromMinutes 90.0
    let d = deps bound (fun () -> [ "analyzers", since ]) log wedges
    let latch = FireLatch.create ()
    let buckets = ref Map.empty

    test <@ runTick d latch buckets @>
    test <@ not (runTick d latch buckets) @>
    test <@ wedges.Count = 1 @>
    test <@ wedges.[0].Contains "wedged on 'analyzers'" @>
    test <@ wedges.[0].Contains "WEDGED" @>

[<Fact(Timeout = 15000)>]
let ``runTick routes escalations to the log without recovering`` () =
    let log = ResizeArray()
    let wedges = ResizeArray()
    let since = DateTime.UtcNow - TimeSpan.FromMinutes 6.0
    let d = deps bound (fun () -> [ "test-prune", since ]) log wedges
    let latch = FireLatch.create ()

    test <@ not (runTick d latch (ref Map.empty)) @>
    test <@ wedges.Count = 0 @>
    test <@ log.Count = 1 @>
    test <@ log.[0].Contains "still running after" @>
    test <@ log.[0].Contains "no completion posted" @>

[<Fact(Timeout = 15000)>]
let ``runTick never throws out of a tick — failures are logged`` () =
    let log = ResizeArray()

    let d =
        { deps bound (fun () -> failwith "boom") log (ResizeArray()) with
            Log = log.Add }

    test <@ not (runTick d (FireLatch.create ()) (ref Map.empty)) @>
    test <@ log.Count = 1 @>
    test <@ log.[0].Contains "tick failed" @>

// ---------------------------------------------------------------------------
// Breadcrumb — "say what it did" surviving the restart.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``writeBreadcrumb then consumeBreadcrumb returns the message once`` () =
    withTempDir "wedge-breadcrumb" (fun tmpDir ->
        writeBreadcrumb tmpDir "daemon was wedged on 'analyzers' — restarted it"

        test <@ consumeBreadcrumb tmpDir = Some "daemon was wedged on 'analyzers' — restarted it" @>
        test <@ consumeBreadcrumb tmpDir = None @>
        test <@ not (File.Exists(breadcrumbPath tmpDir)) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``consumeBreadcrumb is None when absent or empty`` () =
    withTempDir "wedge-breadcrumb-empty" (fun tmpDir ->
        test <@ consumeBreadcrumb tmpDir = None @>
        Directory.CreateDirectory(Path.Combine(tmpDir, ".fshw")) |> ignore
        File.WriteAllText(breadcrumbPath tmpDir, "   ")
        test <@ consumeBreadcrumb tmpDir = None @>)

// ---------------------------------------------------------------------------
// formatElapsed cadence + the remaining arms.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``formatElapsed renders seconds, minutes, and hours`` () =
    test <@ formatElapsed (TimeSpan.FromSeconds 45.0) = "45s" @>
    test <@ formatElapsed (TimeSpan.FromSeconds 63.0) = "1m 3s" @>
    test <@ formatElapsed (TimeSpan.FromMinutes 72.0) = "1h 12m" @>

[<Fact(Timeout = 15000)>]
let ``escalationBucket is zero when the interval is non-positive`` () =
    // A zero/negative interval must not divide by zero or log on every tick.
    test <@ escalationBucket TimeSpan.Zero (TimeSpan.FromMinutes 30.0) = 0 @>
    test <@ escalationBucket (TimeSpan.FromMinutes -1.0) (TimeSpan.FromMinutes 30.0) = 0 @>

[<Fact(Timeout = 15000)>]
let ``escalationBucket counts whole intervals elapsed`` () =
    let five = TimeSpan.FromMinutes 5.0
    test <@ escalationBucket five (TimeSpan.FromMinutes 4.0) = 0 @>
    test <@ escalationBucket five (TimeSpan.FromMinutes 5.0) = 1 @>
    test <@ escalationBucket five (TimeSpan.FromMinutes 12.0) = 2 @>

[<Fact(Timeout = 15000)>]
let ``ambientBound agrees with resolveBound over the live environment`` () =
    let env name =
        Environment.GetEnvironmentVariable(name: string) |> Option.ofObj

    let expected = resolveBound (env WedgeBoundEnvVar) (env "FSHW_VERDICT_DEADLINE_SEC")
    test <@ ambientBound () = expected @>
    // Whatever the environment says, the bound is always a positive window.
    test <@ ambientBound () > TimeSpan.Zero @>

[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
[<Fact(Timeout = 15000)>]
let ``createMonitor fires the recovery on a wedged plugin and stops after disposal`` () =
    let wedges = ResizeArray<string>()
    let since = DateTime.UtcNow - TimeSpan.FromHours 2.0

    let deps: MonitorDeps =
        { Bound = TimeSpan.FromMinutes 60.0
          ResultQueuedBound = TimeSpan.FromMinutes 5.0
          EscalateEvery = TimeSpan.FromMinutes 5.0
          Now = fun () -> DateTime.UtcNow
          RunningPlugins = fun () -> [ silent ("analyzers", since) ]
          QueuedResults = fun () -> []
          Awaiting = fun _ -> ""
          AnyBusy = fun () -> false
          LastActivityAt = fun () -> DateTime.UtcNow
          Log = ignore
          OnWedged = fun m -> lock wedges (fun () -> wedges.Add m) }

    let monitor = createMonitorWith (TimeSpan.FromMilliseconds 50.0) deps

    let deadline = Deadline.After(TimeSpan.FromSeconds 5.0)

    while lock wedges (fun () -> wedges.Count = 0) && deadline.Remains do
        Threading.Thread.Sleep 25

    monitor.Dispose()

    let count = lock wedges (fun () -> wedges.Count)
    // Exactly once despite many ticks: the latch is atomic.
    test <@ count = 1 @>
    test <@ (lock wedges (fun () -> wedges.[0])).Contains "wedged on 'analyzers'" @>

[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
[<Fact(Timeout = 15000)>]
let ``createMonitor leaves a healthy daemon completely alone`` () =
    // The over-correction guard: with nothing Running and nothing busy the monitor
    // must never fire, or every idle daemon gets restarted and its warm FCS cache
    // thrown away.
    let wedges = ResizeArray<string>()
    let logs = ResizeArray<string>()

    let deps: MonitorDeps =
        { Bound = TimeSpan.FromMinutes 60.0
          ResultQueuedBound = TimeSpan.FromMinutes 5.0
          EscalateEvery = TimeSpan.FromMinutes 5.0
          Now = fun () -> DateTime.UtcNow
          RunningPlugins = fun () -> []
          QueuedResults = fun () -> []
          Awaiting = fun _ -> ""
          AnyBusy = fun () -> false
          LastActivityAt = fun () -> DateTime.UtcNow
          Log = fun m -> lock logs (fun () -> logs.Add m)
          OnWedged = fun m -> lock wedges (fun () -> wedges.Add m) }

    use _monitor = createMonitorWith (TimeSpan.FromMilliseconds 25.0) deps
    Threading.Thread.Sleep 400

    test <@ lock wedges (fun () -> wedges.Count) = 0 @>
    test <@ lock logs (fun () -> logs.Count) = 0 @>

[<Fact(Timeout = 15000)>]
let ``writeBreadcrumb never throws on an unwritable path`` () =
    // The breadcrumb is a diagnostic: failing to write it must never take down the
    // shutdown it is describing.
    writeBreadcrumb "/nonexistent-root-dir/nope" "wedged on 'x' — restarted it"
    test <@ consumeBreadcrumb "/nonexistent-root-dir/nope" = None @>

// ---------------------------------------------------------------------------
// A queued result — a run that has finished, whose result waits in the mailbox.
// A running host is measured against the wedge bound; a result that is already
// computed is measured against its own, shorter bound, and is named, not recovered.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``a result queued under its bound is not mentioned`` () =
    let since = now - TimeSpan.FromMinutes 12.0
    let queuedAt = now - TimeSpan.FromMinutes 4.0

    let actions, _ =
        decideTick bound resultBound escalate (queued "test-prune" since queuedAt) Map.empty

    test
        <@
            actions
            |> List.forall (function
                | TickAction.LogResultQueued _ -> false
                | _ -> true)
        @>

[<Fact(Timeout = 15000)>]
let ``a result queued past its bound is named once at the bound, then once per interval`` () =
    let since = now - TimeSpan.FromMinutes 20.0
    let queuedAt = now - resultBound

    let inputsAt (later: TimeSpan) =
        { queued "test-prune" since queuedAt with
            Now = now + later }

    let queuedLines actions =
        actions
        |> List.choose (function
            | TickAction.LogResultQueued(plugin, queuedFor) -> Some(plugin, queuedFor)
            | _ -> None)

    let actions1, buckets1 =
        decideTick bound resultBound escalate (inputsAt TimeSpan.Zero) Map.empty

    test <@ queuedLines actions1 = [ "test-prune", resultBound ] @>

    // Same interval, another tick: nothing new to say.
    let actions2, buckets2 =
        decideTick bound resultBound escalate (inputsAt (TimeSpan.FromMinutes 2.0)) buckets1

    test <@ List.isEmpty (queuedLines actions2) @>

    // The next interval past the bound earns one more line.
    let actions3, _ = decideTick bound resultBound escalate (inputsAt escalate) buckets2

    test <@ queuedLines actions3 = [ "test-prune", resultBound + escalate ] @>

[<Fact(Timeout = 15000)>]
let ``a queued result never declares a wedge by itself`` () =
    // The run started well under the wedge bound; only its result is overdue. A restart
    // here would discard the very result that is waiting.
    let since = now - TimeSpan.FromMinutes 30.0
    let queuedAt = now - TimeSpan.FromMinutes 25.0

    let actions, _ =
        decideTick bound resultBound escalate (queued "test-prune" since queuedAt) Map.empty

    test
        <@
            actions
            |> List.forall (function
                | TickAction.DeclareWedged _
                | TickAction.DeclareUnobservableWedge _ -> false
                | _ -> true)
        @>

    test
        <@
            actions
            |> List.exists (function
                | TickAction.LogResultQueued("test-prune", _) -> true
                | _ -> false)
        @>

[<Fact(Timeout = 15000)>]
let ``a queued result escalates on its own key, not the run's`` () =
    // The run's own "still running" cadence and the result's are tracked apart, so
    // logging one never silences the other.
    let since = now - TimeSpan.FromMinutes 10.0
    let queuedAt = now - TimeSpan.FromMinutes 6.0

    let actions, buckets =
        decideTick bound resultBound escalate (queued "test-prune" since queuedAt) Map.empty

    test
        <@
            actions
            |> List.exists (function
                | TickAction.LogStillRunning("test-prune", _, _) -> true
                | _ -> false)
        @>

    test
        <@
            actions
            |> List.exists (function
                | TickAction.LogResultQueued("test-prune", _) -> true
                | _ -> false)
        @>

    test <@ Map.count buckets = 2 @>

[<Fact(Timeout = 15000)>]
let ``resultQueuedText names the mailbox, not the run, and keeps the recovery bound`` () =
    let text = resultQueuedText "test-prune" (TimeSpan.FromMinutes 17.0) bound
    test <@ text.StartsWith "test-prune finished its run 17m 0s ago" @>
    test <@ text.Contains "the plugin's mailbox, not its run" @>
    test <@ text.Contains "treated as wedged after 1h 0m without progress" @>

[<Fact(Timeout = 15000)>]
let ``runTick logs a queued result through the monitor's log sink`` () =
    let log = ResizeArray<string>()
    let wedges = ResizeArray<string>()
    let since = DateTime.UtcNow - TimeSpan.FromMinutes 10.0
    let queuedAt = DateTime.UtcNow - TimeSpan.FromMinutes 6.0

    let d =
        { deps bound (fun () -> [ "test-prune", since ]) log wedges with
            QueuedResults = fun () -> [ "test-prune", queuedAt ] }

    let fired = runTick d (FireLatch.create ()) (ref Map.empty)
    test <@ not fired @>
    test <@ wedges.Count = 0 @>

    test
        <@
            log
            |> Seq.exists (fun line -> line.Contains "result is still queued behind the plugin's own events")
        @>

// ---------------------------------------------------------------------------
// What a Running plugin is on — every line about a duration names the thing the
// duration was spent on, from the three things the host can see.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``describeAwaiting names subtasks, bounded work with its bound, and the backlog`` () =
    let text =
        describeAwaiting
            now
            [ "tests result queued", now - TimeSpan.FromMinutes 16.0 - TimeSpan.FromSeconds 40.0 ]
            [ "impact selection", now - TimeSpan.FromMinutes 12.0, Some(TimeSpan.FromMinutes 20.0) ]
            17

    test
        <@
            text = "tests result queued 16m 40s; bounded work: impact selection 12m 0s of 20m 0s; 17 event(s) admitted and not yet folded"
        @>

[<Fact(Timeout = 15000)>]
let ``describeAwaiting is empty when the host knows nothing more than Running`` () =
    test <@ describeAwaiting now [] [] 0 = "" @>
    test <@ awaitingSuffix "" = "" @>
    test <@ awaitingSuffix "primary 3m 2s" = " — on: primary 3m 2s" @>

[<Fact(Timeout = 15000)>]
let ``describeAwaiting reports bounded work without a declared deadline by elapsed alone`` () =
    let text =
        describeAwaiting now [] [ "dispatch", now - TimeSpan.FromSeconds 42.0, None ] 0

    test <@ text = "bounded work: dispatch 42s" @>

[<Fact(Timeout = 15000)>]
let ``runTick appends what the plugin is on to its still-running and wedge lines`` () =
    let log = ResizeArray<string>()
    let wedges = ResizeArray<string>()
    let since = DateTime.UtcNow - TimeSpan.FromMinutes 10.0

    let d =
        { deps bound (fun () -> [ "test-prune", since ]) log wedges with
            Awaiting = fun plugin -> $"%s{plugin}: primary 9m 58s; 3 event(s) admitted and not yet folded" }

    runTick d (FireLatch.create ()) (ref Map.empty) |> ignore
    test <@ log.Count = 1 @>
    test <@ log.[0].EndsWith " — on: test-prune: primary 9m 58s; 3 event(s) admitted and not yet folded" @>

    let wedgedSince = DateTime.UtcNow - TimeSpan.FromMinutes 90.0

    let w =
        { deps bound (fun () -> [ "test-prune", wedgedSince ]) log wedges with
            Awaiting = fun _ -> "tests result queued 80m 0s" }

    runTick w (FireLatch.create ()) (ref Map.empty) |> ignore
    test <@ wedges.Count = 1 @>
    test <@ wedges.[0].Contains "wedged on 'test-prune'" @>
    test <@ wedges.[0].EndsWith " — on: tests result queued 80m 0s" @>

// ---------------------------------------------------------------------------
// A clock that steps backwards — a future start, a future hand-off, a future
// activity stamp, or a later tick reading an earlier `Now`. Every duration clamps
// at zero, and an escalation already logged is never logged again.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``describeAwaiting clamps work that started in the future to zero elapsed`` () =
    let later = now + TimeSpan.FromMinutes 3.0

    let text =
        describeAwaiting now [ "primary", later ] [ "dispatch", later, Some(TimeSpan.FromMinutes 20.0) ] 0

    test <@ text = "primary 0s; bounded work: dispatch 0s of 20m 0s" @>

[<Fact(Timeout = 15000)>]
let ``a result handed to the mailbox in the future is queued for zero and not mentioned`` () =
    let since = now - TimeSpan.FromMinutes 2.0
    let queuedAt = now + TimeSpan.FromMinutes 30.0

    let actions, buckets =
        decideTick bound resultBound escalate (queued "test-prune" since queuedAt) Map.empty

    test <@ List.isEmpty actions @>
    test <@ buckets |> Map.forall (fun _ bucket -> bucket = 0) @>

[<Fact(Timeout = 15000)>]
let ``decideTick does NOT fail closed when the last activity is stamped in the future`` () =
    let actions, _ =
        decideTick bound resultBound escalate (inputs [] true (now + TimeSpan.FromMinutes 90.0)) Map.empty

    test <@ List.isEmpty actions @>

[<Fact(Timeout = 15000)>]
let ``a tick whose clock stepped back keeps the escalations already logged and repeats none`` () =
    let since = now - TimeSpan.FromMinutes 20.0
    let queuedAt = now - TimeSpan.FromMinutes 15.0

    let actions1, buckets1 =
        decideTick bound resultBound escalate (queued "test-prune" since queuedAt) Map.empty

    test <@ List.length actions1 = 2 @>

    // Ten minutes earlier: both the run and its result fall into lower buckets.
    let earlier =
        { queued "test-prune" since queuedAt with
            Now = now - TimeSpan.FromMinutes 10.0 }

    let actions2, buckets2 = decideTick bound resultBound escalate earlier buckets1

    test <@ List.isEmpty actions2 @>
    test <@ buckets2 = buckets1 @>

[<Fact(Timeout = 15000)>]
let ``runTick recovers from an unobservable wedge AT MOST ONCE across ticks`` () =
    let log = ResizeArray<string>()
    let wedges = ResizeArray<string>()
    let quietSince = DateTime.UtcNow - TimeSpan.FromMinutes 90.0

    let d =
        { deps bound (fun () -> []) log wedges with
            AnyBusy = fun () -> true
            LastActivityAt = fun () -> quietSince }

    let latch = FireLatch.create ()
    let buckets = ref Map.empty

    test <@ runTick d latch buckets @>
    test <@ not (runTick d latch buckets) @>
    test <@ wedges.Count = 1 @>
    test <@ wedges.[0].Contains "cannot tell which plugin" @>
    test <@ log.Count = 0 @>

[<Fact(Timeout = 30000)>]
let ``a tick in flight when the monitor is disposed recovers before the daemon's source is disposed`` () =
    let since = DateTime.UtcNow - TimeSpan.FromHours 2.0

    let seen =
        cancelAcrossTeardown (fun hold shutdown ->
            createMonitorWith
                (TimeSpan.FromMilliseconds 100.0)
                { Bound = TimeSpan.FromMinutes 60.0
                  ResultQueuedBound = TimeSpan.FromMinutes 5.0
                  EscalateEvery = TimeSpan.FromMinutes 5.0
                  Now = fun () -> DateTime.UtcNow
                  RunningPlugins =
                    fun () ->
                        hold ()
                        [ silent ("analyzers", since) ]
                  QueuedResults = fun () -> []
                  Awaiting = fun _ -> ""
                  AnyBusy = fun () -> false
                  LastActivityAt = fun () -> DateTime.UtcNow
                  Log = ignore
                  OnWedged = fun _ -> shutdown () })

    test <@ seen = None @>

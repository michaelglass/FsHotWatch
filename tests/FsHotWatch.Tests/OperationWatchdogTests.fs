module FsHotWatch.Tests.OperationWatchdogTests

open System
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch.OperationWatchdog
open FsHotWatch.Tests.TestHelpers

// --- Pure decision functions ---

let private t0 = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
let private threshold = TimeSpan.FromSeconds(120.0)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``isWedgedAt false before threshold`` () =
    let op =
        { Name = "WaitForComplete"
          StartedAt = t0 }

    test <@ not (isWedgedAt (t0.AddSeconds 119.0) threshold op) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``isWedgedAt true at and past threshold`` () =
    let op =
        { Name = "WaitForComplete"
          StartedAt = t0 }

    test <@ isWedgedAt (t0.AddSeconds 120.0) threshold op @>
    test <@ isWedgedAt (t0.AddSeconds 300.0) threshold op @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``overrunLogRecord names op + threshold + elapsed in a stable shape`` () =
    let op =
        { Name = "RunCommand:run-tests"
          StartedAt = t0 }

    let record = overrunLogRecord (t0.AddSeconds 200.0) threshold op
    // The shape is greppable; other tests below match on the "operation exceeded" prefix.
    test <@ record = "operation exceeded 120s: RunCommand:run-tests running 200s" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``wedgeReport None when nothing in flight`` () =
    let state = { InFlight = []; Threshold = threshold }

    test <@ wedgeReport (t0.AddSeconds 500.0) state = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``wedgeReport None when in flight but under threshold`` () =
    let state =
        { InFlight = [ { Name = "Scan"; StartedAt = t0 } ]
          Threshold = threshold }

    test <@ wedgeReport (t0.AddSeconds 10.0) state = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``wedgeReport Some with WEDGED prefix, stuck op, elapsed, and inline recovery`` () =
    let state =
        { InFlight =
            [ { Name = "TriggerBuild"
                StartedAt = t0 } ]
          Threshold = threshold }

    match wedgeReport (t0.AddSeconds 240.0) state with
    | None -> Assert.Fail "expected a wedge report"
    | Some msg ->
        test <@ msg.StartsWith("WEDGED:") @>
        test <@ msg.Contains("TriggerBuild") @>
        test <@ msg.Contains("running 240s") @>
        test <@ msg.Contains("exceeded 120s threshold") @>
        // Inline recovery action so the consumer needn't look it up.
        test <@ msg.Contains("fshw stop") @>
        test <@ msg.Contains(recoveryAction ()) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``heartbeatLine reports idle when nothing in flight`` () =
    let state = { InFlight = []; Threshold = threshold }

    test <@ heartbeatLine t0 state = "heartbeat: idle" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``heartbeatLine names the in-flight op and elapsed`` () =
    let state =
        { InFlight = [ { Name = "WaitForScan"; StartedAt = t0 } ]
          Threshold = threshold }

    test <@ heartbeatLine (t0.AddSeconds 7.0) state = "heartbeat: in-flight WaitForScan running 7s" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``heartbeatLine names the OLDEST op and the count when several are in flight`` () =
    // Three acceptors is the IPC server's design, so several in flight is normal.
    // The heartbeat must not pretend there is only one — nor pick an arbitrary one.
    let state =
        { InFlight =
            [ { Name = "GetDiagnostics"
                StartedAt = t0.AddSeconds 5.0 }
              { Name = "WaitForComplete"
                StartedAt = t0 }
              { Name = "FormatAll"
                StartedAt = t0.AddSeconds 2.0 } ]
          Threshold = threshold }

    test <@ heartbeatLine (t0.AddSeconds 9.0) state = "heartbeat: 3 in-flight, oldest WaitForComplete running 9s" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``gcPauseSuffix renders the pause share of the window, the pause and the window`` () =
    test
        <@
            gcPauseSuffix (TimeSpan.FromMilliseconds 300.0) (TimeSpan.FromSeconds 30.0) = "; gc-pause 1.00% (300ms of 30s)"
        @>

    test <@ gcPauseSuffix TimeSpan.Zero (TimeSpan.FromSeconds 30.0) = "; gc-pause 0.00% (0ms of 30s)" @>

    test
        <@ gcPauseSuffix (TimeSpan.FromMilliseconds 1.5) (TimeSpan.FromSeconds 60.0) = "; gc-pause 0.00% (1ms of 60s)" @>

    test
        <@
            gcPauseSuffix (TimeSpan.FromSeconds 12.345) (TimeSpan.FromSeconds 30.0) = "; gc-pause 41.15% (12345ms of 30s)"
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``gcPauseSuffix is empty for a window with no length`` () =
    test <@ gcPauseSuffix (TimeSpan.FromMilliseconds 5.0) TimeSpan.Zero = "" @>

let private steadyResources: ResourceReading =
    { LoadAverage = Some 1.0
      FootprintBytes = Some 2147483648L
      HeapBytes = 1073741824L
      CommittedBytes = 1610612736L
      Gen0 = 100
      Gen1 = 50
      Gen2 = 20
      Threads = 42
      PendingWorkItems = 0L }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog heartbeat carries the GC pause accrued since the previous heartbeat`` () =
    let logged = System.Collections.Concurrent.ConcurrentQueue<string>()
    let clock = ref t0
    let pause = ref (TimeSpan.FromSeconds 5.0)

    use _w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromSeconds(30.0),
            now = (fun () -> clock.Value),
            log = logged.Enqueue,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0),
            gcPauseTotal = (fun () -> pause.Value),
            resources = (fun () -> steadyResources)
        )

    let heartbeats () =
        logged |> Seq.filter (fun line -> line.StartsWith "heartbeat:") |> List.ofSeq

    let steady = resourceSuffix steadyResources steadyResources

    // The pause total before the watchdog started is not attributed to any window.
    pause.Value <- TimeSpan.FromSeconds 5.3
    clock.Value <- t0.AddSeconds 30.0
    waitUntil (fun () -> not (List.isEmpty (heartbeats ()))) 5000
    test <@ heartbeats () = [ "heartbeat: idle; gc-pause 1.00% (300ms of 30s)" + steady ] @>

    pause.Value <- TimeSpan.FromSeconds 5.9
    clock.Value <- t0.AddSeconds 90.0
    waitUntil (fun () -> heartbeats().Length = 2) 5000

    test
        <@
            heartbeats () = [ "heartbeat: idle; gc-pause 1.00% (300ms of 30s)" + steady
                              "heartbeat: idle; gc-pause 1.00% (600ms of 60s)" + steady ]
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog heartbeat carries load, heap and the collections since the previous heartbeat`` () =
    let logged = System.Collections.Concurrent.ConcurrentQueue<string>()
    let clock = ref t0
    let reading = ref steadyResources

    use _w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromSeconds(30.0),
            now = (fun () -> clock.Value),
            log = logged.Enqueue,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0),
            gcPauseTotal = (fun () -> TimeSpan.Zero),
            resources = (fun () -> reading.Value)
        )

    reading.Value <-
        { LoadAverage = Some 7.5
          FootprintBytes = Some(33L * 1073741824L)
          HeapBytes = 8L * 1073741824L
          CommittedBytes = 30L * 1073741824L
          Gen0 = 112
          Gen1 = 53
          Gen2 = 22
          Threads = 313
          PendingWorkItems = 7L }

    clock.Value <- t0.AddSeconds 30.0

    waitUntil (fun () -> logged |> Seq.exists (fun line -> line.StartsWith "heartbeat:")) 5000

    let line = logged |> Seq.find (fun line -> line.StartsWith "heartbeat:")

    test
        <@
            line = "heartbeat: idle; gc-pause 0.00% (0ms of 30s); load 7.50; footprint 33.00 GB; heap 8.00 GB; gc committed 30.00 GB; collections gen0 +12, gen1 +3, gen2 +2; threads 313; pool queue 7"
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resourceSuffix says when the platform has no load average`` () =
    test
        <@
            resourceSuffix
                steadyResources
                { steadyResources with
                    LoadAverage = None } = "; load n/a; footprint 2.00 GB; heap 1.00 GB; gc committed 1.50 GB; collections gen0 +0, gen1 +0, gen2 +0; threads 42; pool queue 0"
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resourceSuffix says when the platform reports no footprint`` () =
    let suffix =
        resourceSuffix
            steadyResources
            { steadyResources with
                FootprintBytes = None }

    test <@ suffix.StartsWith "; load 1.00; footprint n/a; heap 1.00 GB; " @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``readResources reads this process's heap and collection counts`` () =
    let reading = readResources ()
    test <@ reading.HeapBytes > 0L @>
    test <@ reading.Gen0 >= reading.Gen1 && reading.Gen1 >= reading.Gen2 @>
    test <@ reading.Threads > 0 @>
    test <@ reading.FootprintBytes |> Option.exists (fun bytes -> bytes > 0L) @>

    if not (OperatingSystem.IsWindows()) then
        test <@ reading.LoadAverage |> Option.exists (fun load -> load >= 0.0) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``oldestOverrun picks the longest-running WEDGED op, ignoring young ones`` () =
    let ops =
        [ { Name = "young"
            StartedAt = t0.AddSeconds 200.0 } // 40s old at the observation time — fine
          { Name = "oldest-wedged"
            StartedAt = t0 } // 240s — wedged
          { Name = "also-wedged"
            StartedAt = t0.AddSeconds 30.0 } ] // 210s — wedged, but younger

    match oldestOverrun (t0.AddSeconds 240.0) threshold ops with
    | Some op -> test <@ op.Name = "oldest-wedged" @>
    | None -> Assert.Fail "expected an overrun"

    test <@ oldestOverrun (t0.AddSeconds 10.0) threshold ops = None @>

// --- Live Watchdog: Begin/End state tracking ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog tracks the in-flight op via Begin and clears via End`` () =
    let clock = ref t0

    use w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromSeconds(30.0),
            now = (fun () -> clock.Value),
            log = ignore,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(50.0)
        )

    test <@ List.isEmpty w.State.InFlight @>
    let token = w.Begin "WaitForComplete"

    match w.State.InFlight with
    | [ op ] -> test <@ op.Name = "WaitForComplete" @>
    | other -> Assert.Fail $"expected exactly one in-flight op after Begin, got %A{other}"

    w.End token
    test <@ List.isEmpty w.State.InFlight @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog WedgeReport fires once the injected clock crosses threshold`` () =
    let clock = ref t0

    use w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromSeconds(30.0),
            now = (fun () -> clock.Value),
            log = ignore,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(50.0)
        )

    w.Begin "stuck-op" |> ignore
    test <@ w.WedgeReport() = None @>
    clock.Value <- t0.AddSeconds 130.0

    match w.WedgeReport() with
    | Some msg -> test <@ msg.Contains("stuck-op") @>
    | None -> Assert.Fail "expected a wedge report after threshold"

// --- Live Watchdog: injected stuck op makes the timer emit the overrun record ---

[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog timer emits the structured overrun record exactly once for a stuck op`` () =
    let logged = System.Collections.Concurrent.ConcurrentBag<string>()
    // The op's StartedAt is captured from this clock at Begin.
    let clock = ref t0

    use w =
        new Watchdog(
            TimeSpan.FromSeconds(1.0),
            heartbeatEvery = TimeSpan.FromHours(1.0), // suppress heartbeat noise here
            now = (fun () -> clock.Value),
            log = logged.Add,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0)
        )

    w.Begin "wedged-rpc" |> ignore
    // Advance the clock past the threshold so subsequent ticks see a wedge.
    clock.Value <- t0.AddSeconds 100.0

    let overrunsSoFar () =
        logged |> Seq.filter (fun l -> l.StartsWith("operation exceeded")) |> Seq.toList

    // Poll rather than sleep a fixed time: the 20ms tick can be delayed under
    // parallel-suite CPU pressure. Once seen, let a few more ticks pass and assert
    // it stays at exactly one — once per episode, not once per tick.
    waitUntil (fun () -> not (overrunsSoFar ()).IsEmpty) 5000
    Thread.Sleep(200)

    let overruns = overrunsSoFar ()
    test <@ overruns.Length = 1 @>
    test <@ overruns.Head.Contains("wedged-rpc") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog re-arms the overrun record for a new op after End`` () =
    let logged = System.Collections.Concurrent.ConcurrentBag<string>()
    // StartedAt is captured from this clock at Begin, and we then jump it well past
    // the 1s threshold, so each op reads as wedged the moment a tick observes it.
    let clock = ref t0

    use w =
        new Watchdog(
            TimeSpan.FromSeconds(1.0),
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now = (fun () -> clock.Value),
            log = logged.Add,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0)
        )

    let logcontains (needle: string) =
        logged
        |> Seq.exists (fun l -> l.StartsWith("operation exceeded") && l.Contains(needle))

    let first = w.Begin "first-op" // StartedAt = t0
    clock.Value <- t0.AddSeconds 100.0 // now wedged
    // Wait for the first op's overrun before ending it, so the episode boundary is
    // observed deterministically instead of racing a fixed sleep.
    waitUntil (fun () -> logcontains "first-op") 5000
    w.End first
    clock.Value <- t0.AddSeconds 200.0
    w.Begin "second-op" |> ignore // StartedAt = t0+200s
    clock.Value <- t0.AddSeconds 340.0 // wedged again
    waitUntil (fun () -> logcontains "second-op") 5000

    test <@ logcontains "first-op" @>
    test <@ logcontains "second-op" @>

[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
[<Fact(Timeout = 10000)>]
let ``Watchdog does not emit overrun for an op that ends before threshold`` () =
    let logged = System.Collections.Concurrent.ConcurrentBag<string>()
    let clock = ref t0

    use w =
        new Watchdog(
            TimeSpan.FromSeconds(60.0),
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now = (fun () -> clock.Value),
            log = logged.Add,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0)
        )

    let token = w.Begin "fast-op"
    Thread.Sleep(150) // clock never advances → never wedged
    w.End token
    Thread.Sleep(100)

    test <@ logged |> Seq.forall (fun l -> not (l.StartsWith("operation exceeded"))) @>

// ---------------------------------------------------------------------------
// finding 4 — CONCURRENT ops must not corrupt each other.
// ---------------------------------------------------------------------------
//
// Pins the regression where the watchdog held ONE `InFlightOp`: `Begin` overwrote
// it and `End()` cleared it unconditionally. The IPC server runs three acceptors
// concurrently and two parallel `fshw check` clients are routine, so op B's `Begin`
// erased op A's record and A's `End` erased B's. A genuinely wedged op then
// heartbeat as `idle` and `WedgeReport()` returned `None` — the wedge diagnostic
// went blind under exactly the concurrency it was built for.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a wedged op stays visible when a concurrent op begins and ends over it`` () =
    let clock = ref t0

    use w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now = (fun () -> clock.Value),
            log = ignore,
            stopForMemory = ignore,
            tick = TimeSpan.FromHours(1.0) // no timer noise; we drive the clock
        )

    // A wedges: a `check` client blocked on WaitForComplete.
    w.Begin "WaitForComplete" |> ignore
    clock.Value <- t0.AddSeconds 340.0
    test <@ (w.WedgeReport() |> Option.isSome) @>

    // B is a SECOND client's short op on a free acceptor. Under the old single-slot
    // watchdog, this pair of calls silently erased A.
    let b = w.Begin "GetDiagnostics"
    w.End b

    match w.WedgeReport() with
    | Some msg -> test <@ msg.Contains("WaitForComplete") @>
    | None -> Assert.Fail "the wedged op vanished when a concurrent op ended — the watchdog is blind"

    test <@ w.State.InFlight |> List.map (fun o -> o.Name) = [ "WaitForComplete" ] @>
    test <@ heartbeatLine clock.Value w.State <> "heartbeat: idle" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadAverageOf reads one sample, and has none on Windows or when the read returned none`` () =
    test <@ loadAverageOf false (fun () -> 1, 3.25) = Some 3.25 @>
    test <@ loadAverageOf false (fun () -> -1, 0.0) = None @>
    test <@ loadAverageOf true (fun () -> failwith "Windows must not read a load average") = None @>

// --- Heap valve: a backstop compacting collection ---

let private gib (n: float) = int64 (n * 1073741824.0)

let private valvePolicy =
    { Threshold = gib 4.0
      Quiet = TimeSpan.FromMinutes 2.0 }

let private bloated =
    { steadyResources with
        HeapBytes = gib 12.0 }

let private startState =
    { Gen2 = bloated.Gen2
      Gen2MovedAt = t0
      LastFired = None
      Floor = None }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the heap valve holds while the heap is under its threshold`` () =
    let small = { bloated with HeapBytes = gib 3.0 }
    test <@ not (heapValveFires valvePolicy startState (t0.AddMinutes 10.0) small) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the heap valve holds while gen2 collections are still running`` () =
    let now = t0.AddMinutes 10.0
    let moved = observeGen2 startState now { bloated with Gen2 = bloated.Gen2 + 1 }

    let justUnder = now.AddSeconds 119.0

    test <@ moved.Gen2MovedAt = now @>
    test <@ not (heapValveFires valvePolicy moved justUnder bloated) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the heap valve fires on a heap over its threshold that no gen2 has touched for the quiet interval`` () =
    let state = observeGen2 startState (t0.AddSeconds 120.0) bloated

    test <@ state.Gen2MovedAt = t0 @>
    test <@ heapValveFires valvePolicy state (t0.AddSeconds 120.0) bloated @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the heap valve fires at most once per quiet interval`` () =
    let fired =
        { startState with
            LastFired = Some(t0.AddMinutes 5.0) }

    test <@ not (heapValveFires valvePolicy fired (t0.AddMinutes 6.0) bloated) @>
    test <@ heapValveFires valvePolicy fired (t0.AddMinutes 7.0) bloated @>

// A daemon whose LIVE set sits above the threshold had every forced collection reclaim
// nothing, and the valve fired again each quiet interval. Measured on one long-lived
// daemon: 842 firings in 44 h, 825 of them freeing under 0.5 GB, each a multi-second
// blocking compaction of the whole heap (median pause 3.6 s).

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``after a firing that reclaimed little, the valve waits for the heap to grow past what it left`` () =
    let fired = { startState with LastFired = Some t0 }

    let unproductive = afterHeapValveFiring fired (gib 12.0) (gib 11.5)

    test <@ unproductive.Floor = Some(gib 11.5) @>

    // Long past the quiet interval with no gen2, still near the heap the collection
    // left: forcing another one would reclaim nothing again.
    test <@ not (heapValveFires valvePolicy unproductive (t0.AddMinutes 30.0) { bloated with HeapBytes = gib 12.0 }) @>

    // Grown by more than a quarter over what the collection left: new garbage to take.
    test <@ heapValveFires valvePolicy unproductive (t0.AddMinutes 30.0) { bloated with HeapBytes = gib 14.5 } @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``after a firing that reclaimed real garbage, the valve keeps its plain threshold`` () =
    let fired =
        { startState with
            LastFired = Some t0
            Floor = Some(gib 11.5) }

    let productive = afterHeapValveFiring fired (gib 12.0) (gib 1.5)

    test <@ productive.Floor = None @>
    test <@ heapValveFires valvePolicy productive (t0.AddMinutes 30.0) bloated @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the valve log line says when a firing reclaimed little and what the next one waits for`` () =
    let firing =
        { At = t0
          HeapBefore = gib 8.39
          HeapAfter = gib 8.39
          QuietFor = TimeSpan.FromSeconds 130.0
          Count = 400 }

    let line = heapValveLogLine { valvePolicy with Threshold = gib 8.0 } firing

    test <@ line.StartsWith "HEAP VALVE FIRED (#400): heap 8.39 GB above 8.00 GB" @>
    test <@ line.Contains "reclaimed under 10%" @>
    test <@ line.Contains "until the heap passes 10.49 GB" @>

    let productive = heapValveLogLine valvePolicy { firing with HeapAfter = gib 1.5 }
    test <@ not (productive.Contains "reclaimed under 10%") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog does not refire the heap valve on a live set its collection cannot shrink`` () =
    let logged = System.Collections.Concurrent.ConcurrentQueue<string>()
    let clock = ref t0
    let reading = ref bloated
    let collections = ref 0

    // A compacting gen2 that frees nothing: the heap is all live.
    let collect () =
        Interlocked.Increment collections |> ignore

        reading.Value <-
            { reading.Value with
                Gen2 = reading.Value.Gen2 + 1 }

    use _w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromSeconds(30.0),
            now = (fun () -> clock.Value),
            log = logged.Enqueue,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0),
            gcPauseTotal = (fun () -> TimeSpan.Zero),
            resources = (fun () -> reading.Value),
            heapValve = valvePolicy,
            collect = collect
        )

    let heartbeats () =
        logged |> Seq.filter (fun l -> l.StartsWith "heartbeat:") |> Seq.length

    clock.Value <- t0.AddSeconds 150.0
    waitUntil (fun () -> collections.Value = 1) 5000

    // Several quiet intervals later, the heap unchanged: the old valve fired every one.
    // (A collection runs after its tick's heartbeat is logged, so the last step is only
    // there to let the step before it finish.)
    for minutes in [ 5.0; 8.0; 11.0; 14.0; 14.6 ] do
        let seen = heartbeats ()
        clock.Value <- t0.AddMinutes minutes
        waitUntil (fun () -> heartbeats () > seen) 5000

    test <@ collections.Value = 1 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog fires the heap valve once, logs it loudly and reports it for status`` () =
    let logged = System.Collections.Concurrent.ConcurrentQueue<string>()
    let clock = ref t0
    let reading = ref bloated
    let collections = ref 0

    // A compacting gen2 that frees most of the heap, as a storm's garbage does.
    let collect () =
        Interlocked.Increment collections |> ignore

        reading.Value <-
            { reading.Value with
                HeapBytes = gib 1.5
                Gen2 = reading.Value.Gen2 + 1 }

    use w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromSeconds(30.0),
            now = (fun () -> clock.Value),
            log = logged.Enqueue,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0),
            gcPauseTotal = (fun () -> TimeSpan.Zero),
            resources = (fun () -> reading.Value),
            heapValve = valvePolicy,
            collect = collect
        )

    let valveLines () =
        logged
        |> Seq.filter (fun line -> line.StartsWith "HEAP VALVE FIRED")
        |> List.ofSeq

    // Bloated, but gen2 last seen moving at t0: within the quiet interval, nothing.
    clock.Value <- t0.AddSeconds 60.0
    waitUntil (fun () -> logged |> Seq.exists (fun l -> l.StartsWith "heartbeat:")) 5000
    test <@ collections.Value = 0 @>
    test <@ w.HeapValveReport() = None @>

    clock.Value <- t0.AddSeconds 150.0
    waitUntil (fun () -> not (List.isEmpty (valveLines ()))) 5000

    test <@ collections.Value = 1 @>
    test <@ (valveLines ()).Head.Contains "heap 12.00 GB above 4.00 GB" @>
    test <@ (valveLines ()).Head.Contains "heap now 1.50 GB" @>

    match w.HeapValveReport() with
    | Some report -> test <@ report.Contains "fired 1 time(s)" && report.Contains "12.00 GB -> 1.50 GB" @>
    | None -> Assert.Fail "expected a heap-valve report once it fired"

    // Bloated again at once, but the valve's own collection just ran: no second one.
    reading.Value <-
        { reading.Value with
            HeapBytes = gib 12.0 }

    clock.Value <- t0.AddSeconds 200.0
    waitUntil (fun () -> (logged |> Seq.filter (fun l -> l.StartsWith "heartbeat:") |> Seq.length) >= 3) 5000
    test <@ collections.Value = 1 @>

    // Still bloated, and no gen2 since the valve's own for the quiet interval: it fires
    // again, and the report counts both.
    reading.Value <-
        { reading.Value with
            HeapBytes = gib 12.0 }

    clock.Value <- t0.AddSeconds 340.0
    waitUntil (fun () -> (valveLines ()).Length = 2) 5000

    test <@ collections.Value = 2 @>
    test <@ w.HeapValveReport() |> Option.exists (fun r -> r.Contains "fired 2 time(s)") @>

[<Fact(Timeout = 30000)>]
let ``compactingCollect runs a full blocking collection`` () =
    let before = GC.CollectionCount 2
    compactingCollect ()
    test <@ GC.CollectionCount 2 > before @>

// --- Host suspension: the wall clock runs through a sleep, the awake clock does not ---

[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog logs a host suspension once, when the wall clock outruns the awake clock`` () =
    let logged = System.Collections.Concurrent.ConcurrentQueue<string>()

    // Both fake clocks move in ONE write: a tick between two separate writes would see the
    // wall clock jump without the awake clock and log a suspension that never happened.
    // A tick reads `now` and then `awake`, so `now` pins the snapshot `awake` answers
    // from, and `awake` consumes it. An `awake` with no pin means the watchdog changed its
    // read order and the race is back: recorded in `misread` and asserted on below, since a
    // throw on the watchdog's timer thread need not reach the test.
    let clocks: FsHotWatch.HostClock.Reading ref =
        ref
            { Wall = t0
              Awake = TimeSpan.FromSeconds 1000.0 }

    let pinned: FsHotWatch.HostClock.Reading option ref = ref None
    let misread = System.Collections.Concurrent.ConcurrentQueue<string>()
    // How many ticks have read the wall clock at each reading. Ticks never overlap
    // (AUTOMATION-1330), so a second tick that reads a reading means the first one to read it
    // has recorded it.
    let reads = System.Collections.Concurrent.ConcurrentDictionary<DateTime, int>()

    let awakeFromPin () =
        match pinned.Value with
        | Some reading ->
            pinned.Value <- None
            reading.Awake
        | None ->
            let message = "awake() was read without a now() pinning its snapshot first"
            misread.Enqueue message
            failwith message

    use _w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now =
                (fun () ->
                    let reading = clocks.Value
                    pinned.Value <- Some reading
                    reads.AddOrUpdate(reading.Wall, 1, fun _ n -> n + 1) |> ignore
                    reading.Wall),
            log = logged.Enqueue,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0),
            awake = awakeFromPin
        )

    let suspensions () =
        logged
        |> Seq.filter (fun line -> line.StartsWith "host was suspended")
        |> List.ofSeq

    // Awake time keeping pace with the wall clock is not a suspension.
    clocks.Value <-
        { Wall = t0.AddSeconds 30.0
          Awake = TimeSpan.FromSeconds 1030.0 }

    // A tick has recorded this reading, so the suspension below is measured from it. A fixed
    // sleep here let a loaded host skip every tick of it, and the suspension was then
    // measured from t0 (GitHub CI run 40753750026).
    let readsOf (wall: DateTime) =
        match reads.TryGetValue wall with
        | true, n -> n
        | false, _ -> 0

    waitUntil (fun () -> readsOf (t0.AddSeconds 30.0) >= 2) 5000
    test <@ misread.IsEmpty @>
    test <@ List.isEmpty (suspensions ()) @>

    // The lid closes: 394s of wall clock pass, 2s of them awake.
    clocks.Value <-
        { Wall = t0.AddSeconds 424.0
          Awake = TimeSpan.FromSeconds 1032.0 }

    waitUntil (fun () -> not (List.isEmpty (suspensions ()))) 5000
    Thread.Sleep 200

    test
        <@
            suspensions () = [ "host was suspended ~392s since the previous watchdog tick (wall clock advanced 394s, awake 2s)" ]
        @>

    test <@ misread.IsEmpty @>

// AUTOMATION-1330: under load the 20ms timer fires again while a tick is still running.
// A tick that read the clocks BEFORE the lid closed but recorded them AFTER a later tick
// had logged the suspension rewound the previous-tick reading, and the next tick logged
// the same suspension a second time. This forces that interleaving: one tick reads the
// pre-sleep clocks and is held; the clocks move; the held tick is released.
[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``Watchdog logs a host suspension once when a tick that read the clocks before it finishes after it`` () =
    let logged = System.Collections.Concurrent.ConcurrentQueue<string>()

    let clocks: FsHotWatch.HostClock.Reading ref =
        ref
            { Wall = t0.AddSeconds 30.0
              Awake = TimeSpan.FromSeconds 1030.0 }

    // Each tick's `now` pins its own snapshot for its `awake`: concurrent ticks must not
    // read each other's.
    let pinned = new ThreadLocal<FsHotWatch.HostClock.Reading>()
    let armed = ref 0
    use held = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let awake () =
        let reading = pinned.Value

        if Interlocked.Exchange(&armed.contents, 0) = 1 then
            held.Set()
            release.Wait(TimeSpan.FromSeconds 5.0) |> ignore

        reading.Awake

    use _w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromHours(1.0),
            now =
                (fun () ->
                    let reading = clocks.Value
                    pinned.Value <- reading
                    reading.Wall),
            log = logged.Enqueue,
            stopForMemory = ignore,
            tick = TimeSpan.FromMilliseconds(20.0),
            awake = awake
        )

    let suspensions () =
        logged
        |> Seq.filter (fun line -> line.StartsWith "host was suspended")
        |> List.ofSeq

    // A tick reads the awake-paced clocks (the ones the watchdog started from) and is
    // held before it records them.
    armed.Value <- 1
    test <@ held.Wait(HangWait) @>

    // The lid closes while it is held. Other ticks may see it in the meantime.
    clocks.Value <-
        { Wall = t0.AddSeconds 424.0
          Awake = TimeSpan.FromSeconds 1032.0 }

    waitUntilTrue (fun () -> not (List.isEmpty (suspensions ()))) 500 |> ignore

    // The held tick finishes with its stale reading; later ticks read the current clocks.
    release.Set()
    waitUntil (fun () -> not (List.isEmpty (suspensions ()))) 5000
    Thread.Sleep 300

    test
        <@
            suspensions () = [ "host was suspended ~392s since the previous watchdog tick (wall clock advanced 394s, awake 2s)" ]
        @>

// --- Client waits are judged by the work they wait on (AUTOMATION-1520) ---

let private waitWatchdog (clock: DateTime ref) (logged: ResizeArray<string>) =
    new Watchdog(
        threshold,
        heartbeatEvery = TimeSpan.FromHours(1.0),
        now = (fun () -> clock.Value),
        log = logged.Add,
        stopForMemory = ignore,
        tick = TimeSpan.FromMilliseconds(20.0)
    )

// A healthy cold scan held `WaitForScan` for 500 s and `status` told the reader to stop
// the daemon, discarding the scan's work.
[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a wait on work that keeps moving is never reported wedged, however long it runs`` () =
    let clock = ref t0
    let logged = ResizeArray<string>()
    use watchdog = waitWatchdog clock logged

    let quietFor = ref (TimeSpan.FromSeconds 5.0)
    let token = watchdog.BeginWait("WaitForScan", fun () -> quietFor.Value)
    clock.Value <- t0.AddSeconds 500.0
    Thread.Sleep 100

    test <@ watchdog.WedgeReport() = None @>
    test <@ logged |> Seq.exists (fun l -> l.StartsWith "operation exceeded") |> not @>
    watchdog.End token

// The positive control: the same wait, on work that has stopped, is still reported.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a wait on work that has stopped moving is reported wedged with its recovery`` () =
    let clock = ref t0
    let logged = ResizeArray<string>()
    use watchdog = waitWatchdog clock logged

    let token = watchdog.BeginWait("WaitForScan", fun () -> WaitStallBound)
    clock.Value <- t0.AddSeconds 700.0

    match watchdog.WedgeReport() with
    | None -> Assert.Fail "a stuck scan must still be reported"
    | Some report ->
        test <@ report.StartsWith "WEDGED: WaitForScan" @>
        test <@ report.Contains "fshw stop" @>

    watchdog.End token

// The threshold still applies to a wait whose work stalls only later: the wait was
// healthy, then the work stopped.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a wait turns wedged when the work it waits on stops moving`` () =
    let clock = ref t0
    let logged = ResizeArray<string>()
    use watchdog = waitWatchdog clock logged

    let quietFor = ref TimeSpan.Zero
    let token = watchdog.BeginWait("WaitForComplete", fun () -> quietFor.Value)
    clock.Value <- t0.AddSeconds 500.0
    test <@ watchdog.WedgeReport() = None @>

    quietFor.Value <- WaitStallBound.Add(TimeSpan.FromSeconds 1.0)

    test
        <@
            (watchdog.WedgeReport()
             |> Option.map (fun r -> r.StartsWith "WEDGED: WaitForComplete")) = Some true
        @>

    watchdog.End token

// Plain ops keep the age rule: this is not a watchdog that went quiet everywhere.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an op that is not a wait is still wedged by its age alone`` () =
    let clock = ref t0
    let logged = ResizeArray<string>()
    use watchdog = waitWatchdog clock logged

    let token = watchdog.Begin "TriggerBuild"
    clock.Value <- t0.AddSeconds 500.0

    test
        <@
            (watchdog.WedgeReport()
             |> Option.map (fun r -> r.StartsWith "WEDGED: TriggerBuild")) = Some true
        @>

    watchdog.End token

// --- Footprint valve: free regions the GC keeps, which the heap figure does not show (FSHW-132) ---

let private footprintPolicy: FootprintValvePolicy =
    { Bound = gib 16.0
      Cap = gib 64.0
      Drain = TimeSpan.FromMinutes 2.0 }

/// The policy of a 32 GB machine.
let private laptopPolicy = { footprintPolicy with Cap = gib 32.0 }

/// The incident: a 33 GB process whose heap read 6.67 GB.
let private incident =
    { steadyResources with
        FootprintBytes = Some(gib 33.0)
        HeapBytes = gib 6.67
        CommittedBytes = gib 32.5 }

let private holding (footprint: float) (committed: float) =
    { incident with
        FootprintBytes = Some(gib footprint)
        CommittedBytes = gib committed }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the footprint valve fires on a footprint over its bound with a small heap, and not otherwise`` () =
    let step = footprintValveStep footprintPolicy FootprintValveState.Armed t0

    test <@ step incident = FootprintValveStep.Fire(gib 33.0) @>
    test <@ step (holding 15.0 14.0) = FootprintValveStep.Hold @>
    // A heap that explains the footprint is the heap valve's to judge.
    test <@ step { incident with HeapBytes = gib 20.0 } = FootprintValveStep.Hold @>
    test <@ step { incident with FootprintBytes = None } = FootprintValveStep.Hold @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the footprint valve reads its result only once the memory had time to drain`` () =
    let step minutes reading =
        footprintValveStep footprintPolicy (FootprintValveState.Draining(t0, gib 33.0)) (t0.AddMinutes minutes) reading

    let settled footprint result =
        FootprintValveStep.Settle(gib 33.0, gib footprint, result)

    test <@ step 1.9 incident = FootprintValveStep.Hold @>
    test <@ step 2.0 (holding 8.0 32.0) = settled 8.0 FootprintValveResult.Freed @>
    test <@ step 2.0 (holding 20.0 19.0) = settled 20.0 FootprintValveResult.Freed @>
    test <@ step 2.0 (holding 32.0 31.0) = settled 32.0 FootprintValveResult.Reused @>
    test <@ step 2.0 (holding 32.0 7.0) = settled 32.0 FootprintValveResult.OutsideGc @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``memory outside the GC is not collected for again until the footprint regrows`` () =
    let step reading =
        footprintValveStep footprintPolicy (FootprintValveState.OutsideGc(gib 32.0)) (t0.AddHours 1.0) reading

    test <@ step (holding 39.0 7.0) = FootprintValveStep.Hold @>
    test <@ step (holding 41.0 7.0) = FootprintValveStep.Fire(gib 41.0) @>

/// The incident of 2026-12-23: 102 GB of footprint, 20 GB of it the GC's, on a 32 GB machine.
let private overCap =
    { holding 102.0 20.0 with
        HeapBytes = gib 20.0 }

let private breach: MemoryCapBreach =
    { Footprint = gib 102.0
      Heap = gib 20.0
      Committed = gib 20.0
      MemoryCap = gib 32.0 }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``after memory was found outside the GC, a footprint over the cap stops the daemon`` () =
    let step reading =
        footprintValveStep laptopPolicy (FootprintValveState.OutsideGc(gib 102.0)) (t0.AddHours 1.0) reading

    test <@ step overCap = FootprintValveStep.Stop breach @>
    test <@ step (holding 31.0 7.0) = FootprintValveStep.Hold @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``over the cap the footprint valve fires even when the heap explains the footprint`` () =
    let step footprint heap =
        footprintValveStep
            laptopPolicy
            FootprintValveState.Armed
            t0
            { holding footprint heap with
                HeapBytes = gib heap }

    test <@ step 40.0 36.0 = FootprintValveStep.Fire(gib 40.0) @>
    test <@ step 31.0 28.0 = FootprintValveStep.Hold @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the default cap is the memory the runtime sees, above the valve's bound`` () =
    let policy = defaultFootprintValvePolicy ()
    test <@ policy.Cap = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes @>
    test <@ policy.Bound < policy.Cap @>

/// What a driven `Watchdog` did: its valve and cap lines, how many times it collected, and the
/// breaches it stopped the daemon for.
[<NoComparison>]
type private Driven =
    { Lines: string list
      Collections: int
      Stops: MemoryCapBreach list }

/// Drives a `Watchdog` whose process reads `found`, then `drained` from the valve's first
/// collection on, through a firing, its drain time and two more heartbeats.
let private drive (policy: FootprintValvePolicy) (found: ResourceReading) (drained: ResourceReading) : Driven =
    let logged = System.Collections.Concurrent.ConcurrentQueue<string>()
    let clock = ref t0
    let reading = ref found
    let collections = ref 0
    let stops = System.Collections.Concurrent.ConcurrentQueue<MemoryCapBreach>()

    use _w =
        new Watchdog(
            threshold,
            heartbeatEvery = TimeSpan.FromSeconds(30.0),
            now = (fun () -> clock.Value),
            log = logged.Enqueue,
            stopForMemory = stops.Enqueue,
            tick = TimeSpan.FromMilliseconds(20.0),
            gcPauseTotal = (fun () -> TimeSpan.Zero),
            resources = (fun () -> reading.Value),
            // Never the heap valve: it shares `collect`.
            heapValve =
                { Threshold = Int64.MaxValue
                  Quiet = TimeSpan.FromMinutes 2.0 },
            footprintValve = policy,
            collect =
                (fun () ->
                    Interlocked.Increment collections |> ignore
                    reading.Value <- drained),
            age = ignore
        )

    let count (prefix: string) =
        logged |> Seq.filter (fun l -> l.StartsWith prefix) |> Seq.length

    clock.Value <- t0.AddSeconds 30.0
    waitUntil (fun () -> count "FOOTPRINT VALVE" = 1) 5000
    clock.Value <- t0.AddSeconds 150.0
    waitUntil (fun () -> count "FOOTPRINT VALVE" = 2) 5000

    let lines () =
        logged
        |> Seq.filter (fun l -> l.StartsWith "FOOTPRINT VALVE" || l.StartsWith "MEMORY CAP")
        |> List.ofSeq

    // Ticks never overlap, so the second heartbeat from here shows the first one's step done.
    let beats = count "heartbeat"
    clock.Value <- t0.AddSeconds 180.0
    waitUntil (fun () -> count "heartbeat" > beats) 5000
    clock.Value <- t0.AddSeconds 210.0
    waitUntil (fun () -> count "heartbeat" > beats + 1) 5000

    { Lines = lines ()
      Collections = collections.Value
      Stops = List.ofSeq stops }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon with a small heap in a huge process says so and frees the memory`` () =
    let driven = drive footprintPolicy incident (holding 7.0 6.8)

    test <@ driven.Lines[0].Contains "holds 33.00 GB, above 16.00 GB, while its heap is 6.67 GB" @>
    test <@ driven.Lines[1].Contains "33.00 GB -> 7.00 GB, memory freed" @>
    test <@ driven.Collections = 1 @>
    test <@ List.isEmpty driven.Stops @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon whose memory cannot be freed says where it is`` () =
    let outside = drive footprintPolicy incident (holding 32.0 7.0)

    test
        <@
            outside.Lines[1].Contains "outside the GC"
            && outside.Lines[1].Contains "passes 40.00 GB"
        @>

    let reused = drive footprintPolicy incident (holding 32.0 31.0)
    test <@ reused.Lines[1].Contains "allocating as fast as the memory is freed" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the valve logs the GC's figures from right after its first collection beside those from before`` () =
    // Memory grew since the last collection: the footprint has it, the GC's figures do not.
    let grown =
        (drive footprintPolicy (holding 24.72 9.96) (holding 24.5 23.9)).Lines[0]

    test <@ grown.Contains "holds 24.72 GB" && grown.Contains "(gc committed 9.96 GB)" @>
    test <@ grown.Contains "read together: footprint 24.50 GB; heap 6.67 GB; gc committed 23.90 GB" @>

    // Nothing allocated since: the figures from before the collection stand.
    let steady = (drive footprintPolicy incident incident).Lines[0]
    test <@ steady.Contains "holds 33.00 GB" && steady.Contains "(gc committed 32.50 GB)" @>
    test <@ steady.Contains "read together: footprint 33.00 GB; heap 6.67 GB; gc committed 32.50 GB" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon still over the cap once the valve has settled is stopped, once`` () =
    let outside = drive laptopPolicy overCap overCap
    test <@ outside.Stops = [ breach ] @>
    test <@ outside.Collections = 1 @>
    test <@ outside.Lines.Length = 3 @>

    test
        <@
            outside.Lines[1].Contains "outside the GC"
            && outside.Lines[1].EndsWith "still above the memory cap"
        @>

    test <@ outside.Lines[2].StartsWith "MEMORY CAP: " @>

    for figure in [ "102.00 GB"; "cap of 32.00 GB"; "heap 20.00 GB"; "gc committed 20.00 GB" ] do
        test <@ outside.Lines[2].Contains figure @>

    // A tenth was freed, and it is still over the cap.
    let freed = drive laptopPolicy overCap (holding 60.0 20.0)
    test <@ freed.Stops |> List.map _.Footprint = [ gib 60.0 ] @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a daemon the valve brings under the cap is not stopped`` () =
    let driven = drive laptopPolicy (holding 40.0 38.0) (holding 20.0 19.0)
    test <@ List.isEmpty driven.Stops @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ageFreeRegions collects often enough to age free regions out`` () =
    let gen1 = GC.CollectionCount 1
    ageFreeRegions ()
    // The runtime keeps a free region for 20 collections.
    test <@ GC.CollectionCount 1 - gen1 > 20 @>

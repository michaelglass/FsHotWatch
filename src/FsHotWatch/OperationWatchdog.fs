module FsHotWatch.OperationWatchdog

open System
open System.Collections.Generic
open System.Threading

/// Diagnostic-only watchdog over the daemon's in-flight RPC operations: tracks
/// ops in flight and reports a wedge via `status`; it kills nothing — wedges are
/// prevented by bounded, cancellable ops (ProcessHelper) and the deadline at
/// Ipc's `trackedTask` seam. Ops are keyed by `OpToken` so concurrent `Begin`s
/// can't clobber one another (the IPC server runs several acceptors at once).
/// Decision logic (is-wedged, log/heartbeat text) is pure and unit-tested; the
/// live timer + clock are injected.
///
/// A single in-flight operation: its name and when it started (UTC).
[<NoComparison>]
type InFlightOp = { Name: string; StartedAt: DateTime }

/// Identifies ONE tracked operation. Minted by `Begin`, retired by `End`, so an
/// `End` retires only the op its own `Begin` started.
[<Struct>]
type OpToken = internal OpToken of id: int64

/// A snapshot of the watchdog's current view, used to render diagnostics.
[<NoComparison>]
type WatchdogState =
    {
        /// Every operation currently executing. Routinely more than one: the IPC
        /// server keeps three acceptors live so a `status` poll can be served
        /// while another op is stuck.
        InFlight: InFlightOp list
        /// Awake-time threshold past which an in-flight op is treated as wedged.
        Threshold: TimeSpan
    }

/// Default threshold past which an in-flight daemon op is treated as wedged and
/// the watchdog emits its structured overrun record. Chosen to sit comfortably
/// above any legitimately long single RPC (a cold `WaitForComplete` blocks on
/// the daemon's own bounded plugin waits, which already log their own progress
/// every 10s) so the watchdog only fires on a genuine stall.
let DefaultThreshold = TimeSpan.FromSeconds(120.0)

/// How long the work a client wait depends on may show no movement before the wait
/// counts as stuck. A wait (`WaitForScan`, `WaitForComplete`, `WaitForRest`) lasts as long
/// as the work it waits on, so its own age says nothing: a healthy cold scan holds one for
/// many minutes. Only silence from that work does. Well above the longest gap between
/// two checked files on a cold scan, and well below the verdict deadline, because a
/// stuck scan should say so long before a client gives up.
let WaitStallBound = TimeSpan.FromMinutes 10.0

/// Whether work that has been quiet for `quietFor` still counts as moving.
let isAdvancing (quietFor: TimeSpan) : bool = quietFor < WaitStallBound

/// True when `op` has been in flight for at least `threshold` as of `now`.
let isWedgedAt (now: DateTime) (threshold: TimeSpan) (op: InFlightOp) : bool = now - op.StartedAt >= threshold

/// The LONGEST-RUNNING op that has overrun the threshold, if any. The oldest is
/// the right one to report: it is the likeliest to actually BE the wedge (the
/// others may simply be queued behind it), and it stays stable across ticks while
/// shorter ops come and go.
let oldestOverrun (now: DateTime) (threshold: TimeSpan) (ops: InFlightOp list) : InFlightOp option =
    match ops |> List.filter (isWedgedAt now threshold) with
    | [] -> None
    | wedged -> Some(wedged |> List.minBy (fun op -> op.StartedAt))

/// The longest-running op in flight, wedged or not — what the heartbeat names.
let private oldestInFlight (ops: InFlightOp list) : InFlightOp option =
    match ops with
    | [] -> None
    | ops -> Some(ops |> List.minBy (fun op -> op.StartedAt))

/// The structured one-line record the watchdog emits when an op overruns the
/// threshold. Stable, greppable shape: `operation exceeded Ns: <op> running Ms`.
/// (`Ns` = threshold seconds, `Ms` = actual elapsed seconds.)
let overrunLogRecord (now: DateTime) (threshold: TimeSpan) (op: InFlightOp) : string =
    let elapsed = now - op.StartedAt
    $"operation exceeded %d{int threshold.TotalSeconds}s: %s{op.Name} running %d{int elapsed.TotalSeconds}s"

/// The inline recovery action printed in every wedge report, naming the log this
/// context writes to (`Logging.logPointer`).
let recoveryAction () =
    $"recover with `fshw stop` then re-run (the next command auto-restarts the daemon); check %s{Logging.logPointer ()} for the stuck op"

/// Wedge-aware `status` line. `None` when nothing is in flight or every in-flight
/// op is still within threshold (the caller renders normal status). `Some message`
/// when an op has exceeded the threshold — naming the OLDEST such op, its elapsed
/// time, and the inline recovery action. Stable `WEDGED:` prefix so consumers can
/// detect it with a cheap `StartsWith`.
let wedgeReport (now: DateTime) (state: WatchdogState) : string option =
    match oldestOverrun now state.Threshold state.InFlight with
    | Some op ->
        let elapsed = now - op.StartedAt

        Some
            $"WEDGED: %s{op.Name} running %d{int elapsed.TotalSeconds}s, exceeded %d{int state.Threshold.TotalSeconds}s threshold — %s{recoveryAction ()}"
    | None -> None

/// Heartbeat line: the default-on periodic diagnostic. Names the longest-running
/// in-flight op + its elapsed time so a stuck daemon is diagnosable from a single log
/// line, or "idle" when nothing is running. The count is carried when several ops are
/// in flight — a `status` poll landing on a free acceptor while a check is wedged is
/// the normal case.
let heartbeatLine (now: DateTime) (state: WatchdogState) : string =
    match oldestInFlight state.InFlight with
    | None -> "heartbeat: idle"
    | Some op ->
        let elapsed = now - op.StartedAt
        let running = $"%s{op.Name} running %d{int elapsed.TotalSeconds}s"

        match state.InFlight.Length with
        | 1 -> $"heartbeat: in-flight %s{running}"
        | n -> $"heartbeat: %d{n} in-flight, oldest %s{running}"

/// The heartbeat's GC cost: the share of the heartbeat `window` the runtime spent with
/// threads paused for garbage collection (`GC.GetTotalPauseDuration` over the window),
/// as a suffix for `heartbeatLine`. Empty for a window with no length.
let gcPauseSuffix (paused: TimeSpan) (window: TimeSpan) : string =
    if window <= TimeSpan.Zero then
        ""
    else
        let percent = 100.0 * paused.TotalMilliseconds / window.TotalMilliseconds

        $"; gc-pause %.2f{percent}%% (%d{int64 paused.TotalMilliseconds}ms of %d{int64 window.TotalSeconds}s)"

let private gb (bytes: int64) = float bytes / 1073741824.0

/// What the heartbeat reads about the machine, the process and the managed heap: the
/// 1-minute load average (`None` where the platform has none), the process footprint, the GC
/// heap size, and the cumulative gen0/gen1/gen2 collection counts.
[<NoComparison>]
type ResourceReading =
    {
        LoadAverage: float option
        /// What the operating system charges the process (`ProcessFootprint.read`), read now;
        /// `None` where it does not say.
        FootprintBytes: int64 option
        /// The GC heap as the LAST collection left it: what was allocated since is not in it.
        HeapBytes: int64
        /// The memory the GC held from the operating system at the last collection, used or not.
        CommittedBytes: int64
        Gen0: int
        Gen1: int
        Gen2: int
        /// The process's thread count: a pool grown by starvation shows here first.
        Threads: int
        /// Work items queued for the thread pool: with `Threads`, what tells pool starvation
        /// from a backlog of real work.
        PendingWorkItems: int64
    }

module private Native =
    [<Runtime.InteropServices.DllImport("libc", SetLastError = false)>]
    extern int getloadavg(double[] loadavg, int nelem)

/// `getloadavg` for one sample: how many samples it returned, and the 1-minute value.
let private nativeLoad () : int * float =
    let values = Array.zeroCreate<double> 1
    let returned = Native.getloadavg (values, 1)
    returned, values[0]

/// The load average `read` reports, or `None` on Windows (no such figure) or when the
/// read returned no sample. `read` is injected so every outcome is testable here.
let internal loadAverageOf (isWindows: bool) (read: unit -> int * float) : float option =
    if isWindows then
        None
    else
        match read () with
        | 1, value -> Some value
        | _ -> None

/// The 1-minute load average, or `None` on Windows or when the call fails.
let loadAverage () : float option =
    loadAverageOf (OperatingSystem.IsWindows()) nativeLoad

/// How many threads this process has.
let private threadCount () : int =
    let self = Diagnostics.Process.GetCurrentProcess()

    try
        self.Threads.Count
    finally
        self.Dispose()

/// The process's current `ResourceReading`.
let readResources () : ResourceReading =
    let gc = GC.GetGCMemoryInfo()

    { LoadAverage = loadAverage ()
      FootprintBytes = ProcessFootprint.read ()
      HeapBytes = gc.HeapSizeBytes
      CommittedBytes = gc.TotalCommittedBytes
      Gen0 = GC.CollectionCount 0
      Gen1 = GC.CollectionCount 1
      Gen2 = GC.CollectionCount 2
      Threads = threadCount ()
      PendingWorkItems = Threading.ThreadPool.PendingWorkItemCount }

let private footprintText (reading: ResourceReading) : string =
    match reading.FootprintBytes with
    | Some bytes -> $"footprint %.2f{gb bytes} GB"
    | None -> "footprint n/a"

/// The heartbeat's resource suffix: load average, process footprint, GC heap and committed
/// size, and how many gen0/1/2 collections ran since the previous heartbeat. The footprint
/// stands beside the heap because the heap alone hid a 39 GB process behind "6.28 GB"
/// (FSHW-132). A GC share near 100% with gen2 counts climbing and the heap flat says the live set is at the heap's limit — the reading the
/// gc-pause figure alone could not distinguish from a burst of short-lived garbage.
let resourceSuffix (previous: ResourceReading) (current: ResourceReading) : string =
    let load =
        match current.LoadAverage with
        | Some value -> $"load %.2f{value}"
        | None -> "load n/a"

    $"; %s{load}; %s{footprintText current}; heap %.2f{gb current.HeapBytes} GB; gc committed %.2f{gb current.CommittedBytes} GB; collections gen0 +%d{current.Gen0 - previous.Gen0}, gen1 +%d{current.Gen1 - previous.Gen1}, gen2 +%d{current.Gen2 - previous.Gen2}; threads %d{current.Threads}; pool queue %d{current.PendingWorkItems}"

/// When the heap valve (see `Watchdog`) forces a collection: the heap is above
/// `Threshold` and no gen2 collection has run for `Quiet`.
[<NoComparison>]
type HeapValvePolicy = { Threshold: int64; Quiet: TimeSpan }

/// The default valve: a quarter of the memory the GC may use, and two minutes without a
/// gen2. A daemon whose live set is a few GB never comes near it; the incident it backs
/// up was a 32 GB heap of garbage that no gen2 had touched for minutes.
let defaultHeapValvePolicy () : HeapValvePolicy =
    { Threshold = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4L
      Quiet = TimeSpan.FromMinutes 2.0 }

/// What the valve has seen: the gen2 count at the last reading and when it last moved,
/// when the valve last fired, and `Floor` — the heap its last firing could not get
/// below, when that firing reclaimed little (see `afterHeapValveFiring`).
[<NoComparison>]
type HeapValveState =
    { Gen2: int
      Gen2MovedAt: DateTime
      LastFired: DateTime option
      Floor: int64 option }

/// A firing reclaimed little when it freed less than a tenth of the heap it found.
let private reclaimedLittle (heapBefore: int64) (heapAfter: int64) =
    heapBefore - heapAfter < heapBefore / 10L

/// After an unproductive firing, the heap has to grow by a quarter over what that
/// firing left before the valve fires again.
let private regrown (floor: int64) = floor + floor / 4L

/// `state` after a firing that found `heapBefore` and left `heapAfter`. A firing that
/// reclaimed little measured the live set itself above the threshold: forcing the same
/// collection every quiet interval would reclaim nothing again, at a multi-second
/// blocking compaction (and, on a host that has paged the idle heap out, a page-in of
/// all of it) each time. So it records that heap as the `Floor`, and the valve waits for
/// the heap to grow past `regrown floor`. A firing that reclaimed real garbage clears it.
let afterHeapValveFiring (state: HeapValveState) (heapBefore: int64) (heapAfter: int64) : HeapValveState =
    { state with
        Floor =
            if reclaimedLittle heapBefore heapAfter then
                Some heapAfter
            else
                None }

/// `state` updated with `reading`, taken at `now`.
let observeGen2 (state: HeapValveState) (now: DateTime) (reading: ResourceReading) : HeapValveState =
    if reading.Gen2 <> state.Gen2 then
        { state with
            Gen2 = reading.Gen2
            Gen2MovedAt = now }
    else
        state

/// Whether the valve fires on `reading` at `now`, given `state` already updated with it:
/// the heap is above the threshold (and above `regrown` of the last unproductive firing's
/// `Floor`), no gen2 has run for the quiet interval, and the valve itself has not fired
/// within it — so it can never collect in a loop.
let heapValveFires (policy: HeapValvePolicy) (state: HeapValveState) (now: DateTime) (reading: ResourceReading) : bool =
    reading.HeapBytes > policy.Threshold
    && (match state.Floor with
        | Some floor -> reading.HeapBytes > regrown floor
        | None -> true)
    && now - state.Gen2MovedAt >= policy.Quiet
    && (match state.LastFired with
        | Some fired -> now - fired >= policy.Quiet
        | None -> true)

/// One firing of the valve, for the log and `status`.
[<NoComparison>]
type HeapValveFiring =
    { At: DateTime
      HeapBefore: int64
      HeapAfter: int64
      QuietFor: TimeSpan
      Count: int }

/// The loud line the valve logs when it fires.
let heapValveLogLine (policy: HeapValvePolicy) (firing: HeapValveFiring) : string =
    let fired =
        $"HEAP VALVE FIRED (#%d{firing.Count}): heap %.2f{gb firing.HeapBefore} GB above %.2f{gb policy.Threshold} GB with no gen2 collection for %d{int firing.QuietFor.TotalSeconds}s; forced one compacting gen2, heap now %.2f{gb firing.HeapAfter} GB."

    if reclaimedLittle firing.HeapBefore firing.HeapAfter then
        $"%s{fired} It reclaimed under 10%%: the live set itself is above the threshold, so the valve holds until the heap passes %.2f{gb (regrown firing.HeapAfter)} GB"
    else
        $"%s{fired} This is a backstop: the check bound, the shared snapshots or the GC configuration has regressed"

/// The `status` line for the valve, once it has fired.
let heapValveReport (firing: HeapValveFiring) : string =
    let at = firing.At.ToString("yyyy-MM-ddTHH:mm:ssZ")

    $"HEAP VALVE: fired %d{firing.Count} time(s), last at %s{at} (heap %.2f{gb firing.HeapBefore} GB -> %.2f{gb firing.HeapAfter} GB) — the daemon's allocation has regressed; see %s{Logging.logPointer ()}"

/// One blocking, compacting collection of every generation, the large-object heap included.
let compactingCollect () : unit =
    Runtime.GCSettings.LargeObjectHeapCompactionMode <- Runtime.GCLargeObjectHeapCompactionMode.CompactOnce
    GC.Collect(2, GCCollectionMode.Forced, true, true)

/// When the footprint valve frees memory: the process footprint is above `Bound` while the
/// heap is under half of it. The heap valve cannot see that case. It reads the heap as the
/// last collection left it, and the memory is free regions the GC keeps beyond that heap.
/// `Drain` is how long a firing is given before its result is read: the runtime returns
/// free regions over time (about 170 MB/s measured), not during the collection.
///
/// `Cap` is the footprint no daemon may keep. Above it the valve fires whatever the heap's
/// share, and a footprint still above it once the valve has settled stops the daemon
/// (FSHW-147).
[<NoComparison>]
type FootprintValvePolicy =
    { Bound: int64
      Cap: int64
      Drain: TimeSpan }

/// The default bound: half the memory the GC may use, so 16 GB on a 32 GB machine. Two
/// minutes drain about 20 GB. The cap is all of that memory: the machine's physical memory,
/// or a container's or the runtime's own limit when that is lower.
let defaultFootprintValvePolicy () : FootprintValvePolicy =
    let available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes

    { Bound = available / 2L
      Cap = available
      Drain = TimeSpan.FromMinutes 2.0 }

/// A process footprint above the memory cap, and the GC's figures read beside it: how much
/// of the memory the GC accounts for.
type MemoryCapBreach =
    { Footprint: int64
      Heap: int64
      Committed: int64
      MemoryCap: int64 }

module MemoryCapBreach =
    /// The breach as a clause.
    let describe (breach: MemoryCapBreach) : string =
        $"the daemon's footprint is %.2f{gb breach.Footprint} GB, above its memory cap of %.2f{gb breach.MemoryCap} GB (heap %.2f{gb breach.Heap} GB, gc committed %.2f{gb breach.Committed} GB)"

/// The breach `reading` shows, if its footprint is above the cap.
let memoryCapBreach (policy: FootprintValvePolicy) (reading: ResourceReading) : MemoryCapBreach option =
    match reading.FootprintBytes with
    | Some footprint when footprint > policy.Cap ->
        Some
            { Footprint = footprint
              Heap = reading.HeapBytes
              Committed = reading.CommittedBytes
              MemoryCap = policy.Cap }
    | _ -> None

/// What the footprint valve is waiting for.
[<NoComparison; RequireQualifiedAccess>]
type FootprintValveState =
    /// A footprint above the bound.
    | Armed
    /// The memory its firing at `firedAt`, on a footprint of `before`, set free.
    | Draining of firedAt: DateTime * before: int64
    /// A footprint above `regrown floor`: the memory was outside the GC, where a collection
    /// frees nothing. Above the cap it stops the daemon instead.
    | OutsideGc of floor: int64
    /// Nothing: the daemon was told to stop.
    | Stopping

/// What a firing achieved, read once its drain time is over.
[<NoComparison; RequireQualifiedAccess>]
type FootprintValveResult =
    /// The footprint fell by a tenth or more, or to the bound.
    | Freed
    /// Little was freed and the GC still holds the memory: the daemon allocated it again.
    | Reused
    /// Little was freed and most of the footprint is not the GC's.
    | OutsideGc

/// What the footprint valve does on one heartbeat.
[<NoComparison; RequireQualifiedAccess>]
type FootprintValveStep =
    | Hold
    | Fire of footprint: int64
    | Settle of before: int64 * footprint: int64 * FootprintValveResult
    /// Stop the daemon: it is over the cap and a collection is known to free nothing.
    | Stop of MemoryCapBreach

/// The step on `reading` at `now`. Pure.
let footprintValveStep
    (policy: FootprintValvePolicy)
    (state: FootprintValveState)
    (now: DateTime)
    (reading: ResourceReading)
    : FootprintValveStep =
    let fireAbove (limit: int64) (footprint: int64) =
        if
            footprint > policy.Cap
            || (footprint > limit && reading.HeapBytes < footprint / 2L)
        then
            FootprintValveStep.Fire footprint
        else
            FootprintValveStep.Hold

    match reading.FootprintBytes, state with
    | None, _
    | _, FootprintValveState.Stopping -> FootprintValveStep.Hold
    | Some footprint, FootprintValveState.Armed -> fireAbove policy.Bound footprint
    | Some footprint, FootprintValveState.OutsideGc floor ->
        match memoryCapBreach policy reading with
        | Some breach -> FootprintValveStep.Stop breach
        | None -> fireAbove (max policy.Bound (regrown floor)) footprint
    | Some _, FootprintValveState.Draining(firedAt, _) when now - firedAt < policy.Drain -> FootprintValveStep.Hold
    | Some footprint, FootprintValveState.Draining(_, before) ->
        let result =
            if footprint <= policy.Bound || not (reclaimedLittle before footprint) then
                FootprintValveResult.Freed
            elif footprint - reading.CommittedBytes > footprint / 2L then
                FootprintValveResult.OutsideGc
            else
                FootprintValveResult.Reused

        FootprintValveStep.Settle(before, footprint, result)

/// The loud line the footprint valve logs when it fires. `before` is the reading it fired on,
/// whose GC figures date from the last collection: what was allocated since is in its
/// footprint and in neither GC figure. `after` was read right after the valve's first
/// collection, so its three figures describe one moment, and its footprint less its
/// committed memory is what lies outside the GC (FSHW-147).
let footprintValveFiredLine
    (policy: FootprintValvePolicy)
    (footprint: int64)
    (before: ResourceReading)
    (after: ResourceReading)
    : string =
    $"FOOTPRINT VALVE FIRED: the process holds %.2f{gb footprint} GB, above %.2f{gb policy.Bound} GB, while its heap is %.2f{gb before.HeapBytes} GB (gc committed %.2f{gb before.CommittedBytes} GB), the GC figures as the last collection before the valve left them. Right after the valve's first collection, read together: %s{footprintText after}; heap %.2f{gb after.HeapBytes} GB; gc committed %.2f{gb after.CommittedBytes} GB. The memory the GC holds unused now drains back to the system"

/// The line it logs once the drain time is over.
let footprintValveSettledLine
    (policy: FootprintValvePolicy)
    (before: int64)
    (footprint: int64)
    (result: FootprintValveResult)
    : string =
    let moved =
        $"FOOTPRINT VALVE: footprint %.2f{gb before} GB -> %.2f{gb footprint} GB"

    let found, next =
        match result with
        | FootprintValveResult.Freed -> ", memory freed", ""
        | FootprintValveResult.Reused ->
            ": the daemon is allocating as fast as the memory is freed",
            "; the valve fires again while the footprint stays above its bound"
        | FootprintValveResult.OutsideGc ->
            ": the memory is outside the GC, so collecting cannot free it",
            $"; `fshw stop` does. The valve holds until the footprint passes %.2f{gb (regrown footprint)} GB"

    if footprint > policy.Cap then
        $"%s{moved}%s{found}; it is still above the memory cap"
    else
        $"%s{moved}%s{found}%s{next}"

/// The loud line the watchdog logs as it stops the daemon for its memory.
let memoryCapLine (breach: MemoryCapBreach) : string =
    $"MEMORY CAP: %s{MemoryCapBreach.describe breach}, and the footprint valve did not bring it under; stopping the daemon. The next fshw command starts a fresh one"

/// How many collections a free region must sit through before the runtime gives it back:
/// `AGE_IN_FREE_TO_DECOMMIT_BASIC` in .NET 10's `gcpriv.h` is 20 (or the heap count, if
/// larger), and two more cover the regions the full collection itself frees.
let private agingCollections = max 20 Environment.ProcessorCount + 2

/// After a compacting collection, run enough gen1 collections (36 ms for 22 of them,
/// measured) to age the regions it freed past the runtime's threshold, so the runtime gives
/// them back. The full collection alone returned almost nothing under Server GC, in
/// `GCCollectionMode.Aggressive` as well (FSHW-132: 3.38 GB before, and 25 s after).
let ageFreeRegions () : unit =
    for _ in 1..agingCollections do
        GC.Collect(1, GCCollectionMode.Forced, true)

/// Live watchdog over the daemon's in-flight RPC operations.
///
/// `Begin` mints an `OpToken` and records the op; `End token` retires exactly that
/// op. A background timer fires every `tick`; on each tick, every in-flight op that
/// has overrun the threshold logs the structured overrun record ONCE (not every
/// tick, and not once globally — once PER OP, so a second wedged op is not masked
/// by the first), plus a heartbeat at a coarser cadence. Thread-safe: mutations and
/// timer reads share one lock, and ticks never overlap (a tick due while one runs is
/// skipped).
///
/// Each heartbeat carries `gcPauseSuffix` for the time since the previous one.
///
/// Every tick compares the wall clock (`now`) with the awake clock (`awake`) since the
/// previous tick and logs `host was suspended ~Ns` when the host slept in between
/// (`HostClock.suspensionLine`), so a log gap or an overrun that spans a sleep says so.
///
/// `stopForMemory` stops the daemon: called once, when its footprint is above the memory cap
/// after the footprint valve has settled, whatever the daemon is doing.
///
/// Injected deps keep it testable: `now` (clock), `log` (sink), `gcPauseTotal`
/// (the process's cumulative GC pause) and `awake` (time the host has been awake).
/// Production passes `DateTime.UtcNow`, `Logging.info "watchdog"` and the defaults,
/// `GC.GetTotalPauseDuration` and `HostClock.system.AwakeNow`.
type Watchdog
    (
        threshold: TimeSpan,
        heartbeatEvery: TimeSpan,
        now: unit -> DateTime,
        log: string -> unit,
        stopForMemory: MemoryCapBreach -> unit,
        ?tick: TimeSpan,
        ?gcPauseTotal: unit -> TimeSpan,
        ?resources: unit -> ResourceReading,
        ?heapValve: HeapValvePolicy,
        ?collect: unit -> unit,
        ?footprintValve: FootprintValvePolicy,
        ?age: unit -> unit,
        ?awake: unit -> TimeSpan
    ) =
    let gcPauseTotal = defaultArg gcPauseTotal GC.GetTotalPauseDuration
    let resources = defaultArg resources readResources
    let heapValve = defaultArg heapValve (defaultHeapValvePolicy ())
    let collect = defaultArg collect compactingCollect

    let footprintValve = defaultArg footprintValve (defaultFootprintValvePolicy ())

    let age = defaultArg age ageFreeRegions
    // Without an awake clock, `now` is the only clock: no suspension can be seen, and the
    // durations below are read on it. Production passes `HostClock.system.AwakeNow`.
    let awake =
        defaultArg
            awake
            (let origin = now ()
             fun () -> now () - origin)

    // `now` is the wall clock: what a suspension is measured against, and the time a heap-valve
    // firing is stamped with. Every duration the watchdog decides on (an overrun, the heartbeat
    // cadence, how long the heap has been quiet) is awake time, so a sleep of the box is none
    // of them (AUTOMATION-1488).
    let wallNow = now
    let clock: HostClock.Clock = { WallNow = wallNow; AwakeNow = awake }
    // Both clocks, wall first, read as one pair: a tick never reads one without the other.
    let readBoth () = HostClock.read clock
    let origin = readBoth ()

    let awakeDate (reading: HostClock.Reading) =
        origin.Wall + (reading.Awake - origin.Awake)

    let now () = awakeDate (readBoth ())
    let gate = Lock()
    let inFlight = Dictionary<int64, InFlightOp>()
    // Ops whose overrun record has already been emitted, so a long op logs its overrun
    // once.
    let overrunLogged = HashSet<int64>()
    // The waits among the in-flight ops: each reads how long the work it waits on has
    // shown no movement.
    let waits = Dictionary<int64, unit -> TimeSpan>()

    /// An in-flight wait whose work is still moving. Its age says nothing (`WaitStallBound`).
    let isAdvancingWait (id: int64) =
        match waits.TryGetValue id with
        | true, quietFor -> isAdvancing (quietFor ())
        | _ -> false

    let mutable nextId = 0L
    let mutable lastHeartbeat = now ()
    let mutable lastGcPause = gcPauseTotal ()
    let mutable lastResources = resources ()
    let mutable lastTick: HostClock.Reading = origin

    let mutable valveState =
        { Gen2 = lastResources.Gen2
          Gen2MovedAt = now ()
          LastFired = None
          Floor = None }

    let mutable lastFiring: HeapValveFiring option = None

    // Read and written by ticks only, which never overlap.
    let mutable footprintValveState = FootprintValveState.Armed

    let stopOverCap (breach: MemoryCapBreach) =
        footprintValveState <- FootprintValveState.Stopping
        log (memoryCapLine breach)
        stopForMemory breach

    /// Step the footprint valve on a heartbeat's `reading`, taken at `at`. Called outside the
    /// lock, like the heap valve's collection: a firing blocks for seconds.
    let stepFootprintValve (at: DateTime) (reading: ResourceReading) =
        match footprintValveStep footprintValve footprintValveState at reading with
        | FootprintValveStep.Hold -> ()
        | FootprintValveStep.Fire footprint ->
            collect ()
            let collected = resources ()
            age ()
            footprintValveState <- FootprintValveState.Draining(at, footprint)
            log (footprintValveFiredLine footprintValve footprint reading collected)
        | FootprintValveStep.Settle(before, footprint, result) ->
            log (footprintValveSettledLine footprintValve before footprint result)

            match memoryCapBreach footprintValve reading with
            | Some breach -> stopOverCap breach
            | None ->
                footprintValveState <-
                    match result with
                    | FootprintValveResult.Freed
                    | FootprintValveResult.Reused -> FootprintValveState.Armed
                    | FootprintValveResult.OutsideGc -> FootprintValveState.OutsideGc footprint
        | FootprintValveStep.Stop breach -> stopOverCap breach

    let snapshotOps () = inFlight.Values |> List.ofSeq

    let snapshot () =
        Locking.locked gate (fun () ->
            { InFlight = snapshotOps ()
              Threshold = threshold })

    let onTick () =
        let clocks = readBoth ()
        let n = awakeDate clocks
        let wall = clocks.Wall
        // Read + decide under the lock so Begin/End can't mutate mid-read.
        let valve = ref None
        let heartbeatReading = ref None

        let toLog =
            Locking.locked gate (fun () ->
                let logs = List<string>()

                // The timer counts awake time, so the first tick after the host wakes
                // sees the whole suspension as wall time the awake clock did not see.
                HostClock.suspensionLine "since the previous watchdog tick" lastTick clocks
                |> Option.iter logs.Add

                lastTick <- clocks

                for KeyValue(id, op) in inFlight do
                    if isWedgedAt n threshold op && not (isAdvancingWait id) && overrunLogged.Add id then
                        logs.Add(overrunLogRecord n threshold op)

                // Heartbeat at its own cadence regardless of wedge state.
                if n - lastHeartbeat >= heartbeatEvery then
                    let gcPause = gcPauseTotal ()
                    let pauseSuffix = gcPauseSuffix (gcPause - lastGcPause) (n - lastHeartbeat)
                    let reading = resources ()
                    let resourcePart = resourceSuffix lastResources reading
                    lastHeartbeat <- n
                    lastGcPause <- gcPause
                    lastResources <- reading
                    heartbeatReading.Value <- Some reading
                    valveState <- observeGen2 valveState n reading

                    if heapValveFires heapValve valveState n reading then
                        valveState <- { valveState with LastFired = Some n }
                        valve.Value <- Some(reading.HeapBytes, n - valveState.Gen2MovedAt)

                    logs.Add(
                        heartbeatLine
                            n
                            { InFlight = snapshotOps ()
                              Threshold = threshold }
                        + pauseSuffix
                        + resourcePart
                    )

                logs |> List.ofSeq)

        for line in toLog do
            log line

        // Outside the lock: a blocking full collection takes seconds, and `Begin`/`End`
        // must not wait on it.
        match valve.Value with
        | Some(heapBefore, quietFor) ->
            collect ()

            let firing =
                { At = wall
                  HeapBefore = heapBefore
                  HeapAfter = (resources ()).HeapBytes
                  QuietFor = quietFor
                  Count =
                    (match Volatile.Read(&lastFiring) with
                     | Some previous -> previous.Count + 1
                     | None -> 1) }

            Locking.locked gate (fun () ->
                valveState <- afterHeapValveFiring valveState firing.HeapBefore firing.HeapAfter)

            Volatile.Write(&lastFiring, Some firing)
            log (heapValveLogLine heapValve firing)
        | None -> heartbeatReading.Value |> Option.iter (stepFootprintValve n)

    // 1 while a tick runs. `Timer` starts the next callback on schedule even when the
    // previous one has not returned (a loaded host, a slow `log`, the valve's blocking
    // collection), and `onTick` reads the clocks before it takes the lock: a tick that read
    // them before a suspension but recorded `lastTick` after a later tick logged it rewound
    // `lastTick`, and the next tick logged the same suspension again (AUTOMATION-1330). A
    // tick that finds one running is skipped; the next one catches up.
    let mutable ticking = 0

    let tickOnce () =
        if Interlocked.CompareExchange(&ticking, 1, 0) = 0 then
            try
                onTick ()
            finally
                Volatile.Write(&ticking, 0)

    let timer =
        let interval = defaultArg tick (TimeSpan.FromSeconds(5.0))
        new Timer((fun _ -> tickOnce ()), null, interval, interval)

    /// Record `name` as in flight (capturing its start time) and return the token
    /// that retires it.
    member _.Begin(name: string) : OpToken =
        Locking.locked gate (fun () ->
            nextId <- nextId + 1L
            let id = nextId
            inFlight[id] <- { Name = name; StartedAt = now () }
            OpToken id)

    /// Record a client wait on daemon work. `quietFor` reads how long that work has shown no
    /// movement; a wait is judged by it, not by its own age (`WaitStallBound`).
    member this.BeginWait(name: string, quietFor: unit -> TimeSpan) : OpToken =
        let token = this.Begin name
        let (OpToken id) = token
        Locking.locked gate (fun () -> waits[id] <- quietFor)
        token

    /// Retire the operation `token` identified (it completed or faulted). Retiring
    /// an already-retired token is a no-op, so a double-`End` cannot erase a
    /// sibling op's record.
    member _.End(OpToken id) =
        Locking.locked gate (fun () ->
            inFlight.Remove id |> ignore
            waits.Remove id |> ignore
            overrunLogged.Remove id |> ignore)

    /// Current state snapshot — for `status`/tests.
    member _.State = snapshot ()

    /// The wedge report for `status`, or `None` when not wedged.
    member _.WedgeReport() =
        Locking.locked gate (fun () ->
            wedgeReport
                (now ())
                { InFlight =
                    [ for KeyValue(id, op) in inFlight do
                          if not (isAdvancingWait id) then
                              op ]
                  Threshold = threshold })

    /// The heap valve's report for `status`, or `None` when it has never fired.
    member _.HeapValveReport() : string option =
        Volatile.Read(&lastFiring) |> Option.map heapValveReport

    interface IDisposable with
        member _.Dispose() = timer.Dispose()

module FsHotWatch.PluginWedge

open System
open System.IO
open FsHotWatch.Logging

/// Plugin wedge detection: a plugin that reported `Running` and has neither completed nor
/// made progress for a bound is by definition wedged. Progress is a finished subtask, a test
/// result, or a test host using CPU (`PluginHost.NoteProgress`), so a slow run that is still
/// working is never stopped for its age (FSHW-130). There is no cap on a progressing run
/// here: each test host has its own timeout. Nor is a run stopped while its work waits for
/// admission outside fshw, as a build in heavy-run's queue does: it has not started, and the
/// bound counts from its admission (FSHW-218). The same holds for a run queued behind that
/// one, as a test run is behind the build whose outputs it needs (FSHW-238).
///   1. Report — `fshw status` and the daemon log both use `wedgedText`. Under the
///      bound the verdict is "still running … (no completion posted)": the detector
///      cannot yet tell, and never claims healthy by default.
///   2. Recover — past the bound the monitor writes the last-wedge breadcrumb and
///      gracefully shuts the daemon down (the same `cts.Cancel()` path as `fshw stop`,
///      so tracked child processes are reaped and SQLite is never killed mid-write).
///      The next fshw command starts a fresh daemon and prints the breadcrumb.
///   3. Don't over-correct — the bound sits above the verdict deadline (the longest
///      a client waits without seeing progress) plus grace, so a client blocked
///      on `WaitForComplete` gets its own more specific TimeoutException first.
///
/// Format elapsed as "5m 3s" / "45s" / "1h 12m". Daemon.formatElapsed delegates here
/// so the daemon's wait logs and the wedge wording cannot drift.
let formatElapsed (ts: TimeSpan) =
    if ts.TotalHours >= 1.0 then
        $"%d{int ts.TotalHours}h %d{ts.Minutes}m"
    elif ts.TotalMinutes >= 1.0 then
        $"%d{int ts.TotalMinutes}m %d{ts.Seconds}s"
    else
        $"%d{ts.Seconds}s"

/// Grace added on top of the verdict deadline before a Running plugin is
/// treated as wedged. A client blocked on `WaitForComplete` gets its own
/// TimeoutException (naming the plugin) at the verdict deadline FIRST — the
/// daemon-side recovery is the backstop for when no client is waiting at all.
let WedgeGrace = TimeSpan.FromMinutes 5.0

/// Env var that overrides the wedge bound directly (seconds). Wins over the
/// verdict-deadline derivation; used by tests/operators to shorten the bound.
[<Literal>]
let WedgeBoundEnvVar = "FSHW_PLUGIN_WEDGE_SEC"

/// How often a still-Running plugin earns a fresh "still running …" log line.
let DefaultEscalateEvery = TimeSpan.FromMinutes 5.0

/// How long a finished exclusive run's result may sit in its plugin's mailbox, behind
/// the events admitted ahead of it, before the monitor starts saying so. The wedge
/// bound above is sized for a run that is still executing — a long suite is not a
/// wedge — so it says nothing about a result that is already computed and is waiting
/// only for the plugin's own folds. That wait is minutes when the plugin is healthy;
/// past this bound each escalation names the mailbox, not the run, as what is not
/// progressing. Naming only: the recovery stays at the wedge bound, because a restart
/// discards the result that is waiting.
let DefaultResultQueuedBound = TimeSpan.FromMinutes 5.0

/// Resolve the wedge bound. Precedence: a positive `FSHW_PLUGIN_WEDGE_SEC`
/// wins; otherwise the verdict deadline (`FSHW_VERDICT_DEADLINE_SEC`, default
/// 60 min — resolved by `Ipc.resolveVerdictDeadline`, the ONE deadline notion)
/// plus `WedgeGrace`. Pure so precedence is unit-testable.
let resolveBound (wedgeOverrideSec: string option) (verdictOverrideSec: string option) : TimeSpan =
    let fallback () =
        Ipc.resolveVerdictDeadline verdictOverrideSec + WedgeGrace

    ProcessHelper.tryPositiveSeconds wedgeOverrideSec |> Option.defaultWith fallback

/// The ambient wedge bound from process env. Read by both the daemon monitor
/// and the CLI status renderer, so the two surfaces agree on when "running"
/// becomes "wedged".
let ambientBound () : TimeSpan =
    let env name =
        Environment.GetEnvironmentVariable(name: string) |> Option.ofObj

    resolveBound (env WedgeBoundEnvVar) (env "FSHW_VERDICT_DEADLINE_SEC")

/// When the daemon's wedge monitor calls a run wedged, and how often it looks.
type MonitorTiming =
    {
        /// A Running plugin with no progress for this long is wedged (`resolveBound`).
        Bound: TimeSpan
        /// The monitor's tick period.
        Every: TimeSpan
    }

/// The monitor's tick period in a daemon.
let DefaultMonitorEvery = TimeSpan.FromSeconds 30.0

/// The daemon's timing from process env: `ambientBound`, ticking every `DefaultMonitorEvery`.
let ambientTiming () : MonitorTiming =
    { Bound = ambientBound ()
      Every = DefaultMonitorEvery }

/// Health of one Running plugin at `now`. Not healthy-by-default: under the bound the
/// verdict is only that no completion has been posted yet.
[<RequireQualifiedAccess>]
type RunningHealth =
    /// Under the bound: running, no completion posted — cannot tell yet.
    | StillRunning of elapsed: TimeSpan * quietFor: TimeSpan
    /// Its work has not started: it waits for its admission, or for that of the run it is
    /// queued behind, however long that takes.
    | AwaitingAdmission of elapsed: TimeSpan * wait: PluginHost.AdmissionWait
    /// No progress for the bound: by definition wedged.
    | Wedged of since: DateTime * quietFor: TimeSpan

/// Classify one Running plugin that started at `since`, on how long it has been silent. Its
/// age decides nothing: a run past the bound that is still progressing is running.
///
/// The clock is the caller's to measure, on a clock that does not count a sleep of the box:
/// the daemon's monitor on `HostClock.awakeUtc`, the CLI from the awake age the status
/// reply carries (AUTOMATION-1489). A wall-clock age read as running time is how a plugin
/// still running after a laptop sleep was called WEDGED.
let classify (bound: TimeSpan) (since: DateTime) (clock: PluginHost.RunningClock) : RunningHealth =
    match clock.Phase with
    | PluginHost.RunPhase.AwaitingAdmission wait -> RunningHealth.AwaitingAdmission(clock.Age, wait)
    | PluginHost.RunPhase.Working quietFor when quietFor >= bound -> RunningHealth.Wedged(since, quietFor)
    | PluginHost.RunPhase.Working quietFor -> RunningHealth.StillRunning(clock.Age, quietFor)

/// The one wedge sentence, used verbatim by `fshw status` and the daemon log.
let wedgedText (since: DateTime) (quietFor: TimeSpan) : string =
    $"""WEDGED: started %s{since.ToString "HH:mm:ss"}, no progress and no completion in %s{formatElapsed quietFor}"""

/// The one sentence for a run whose work waits for admission, used by `fshw status`, a check's
/// progress lines and the daemon log, with the time of day it began on the reader's clock.
let admissionWaitText (wait: PluginHost.AdmissionWait) : string =
    let since = wait.Since.ToLocalTime().ToString "HH:mm:ss"

    let behind =
        match wait.Awaited with
        | PluginHost.AwaitedRun.Itself -> ""
        | PluginHost.AwaitedRun.HeldBy plugin -> $"waiting for %s{plugin}, which is "

    $"%s{behind}waiting for admission since %s{since} (%s{formatElapsed wait.WaitedFor}): queued, its work has not started"

/// The clause a wait line adds for a run that waits for admission; nothing for any other.
let admissionSuffix (clock: PluginHost.RunningClock) : string =
    match clock.Phase with
    | PluginHost.RunPhase.AwaitingAdmission wait -> $" — %s{admissionWaitText wait}"
    | PluginHost.RunPhase.Working _ -> ""

/// The full recovery message: logged by the daemon as it restarts itself, and written
/// to the last-wedge breadcrumb the next CLI command prints.
let wedgeRecoveryMessage (plugin: string) (since: DateTime) (quietFor: TimeSpan) : string =
    $"daemon was wedged on '%s{plugin}' (%s{wedgedText since quietFor}) — restarted it; the next fshw command starts a fresh daemon"

/// The can't-tell recovery message: work was in flight but no plugin reported Running
/// for the whole bound, so the detector cannot name the plugin. Fails closed.
let unobservableWedgeMessage (quietFor: TimeSpan) : string =
    $"daemon was wedged: work was in flight for %s{formatElapsed quietFor} with no plugin reporting Running — cannot tell which plugin; failing closed and restarting the daemon"

/// Periodic escalation line for a Running plugin under the bound. States the absence
/// explicitly, and names when the daemon will treat the run as wedged.
let stillRunningText (plugin: string) (elapsed: TimeSpan) (quietFor: TimeSpan) (bound: TimeSpan) : string =
    $"%s{plugin} still running after %s{formatElapsed elapsed} (no completion posted; last progress %s{formatElapsed quietFor} ago; treated as wedged after %s{formatElapsed bound} without progress)"

/// Periodic escalation line for a plugin whose exclusive run has finished and whose
/// result has been queued in its mailbox past `DefaultResultQueuedBound`. Names what is
/// actually not progressing — the plugin's own event folds ahead of the result — so a
/// reader does not go looking for a hung test host, and says what the recovery bound
/// counts from.
let resultQueuedText (plugin: string) (queuedFor: TimeSpan) (bound: TimeSpan) : string =
    $"%s{plugin} finished its run %s{formatElapsed queuedFor} ago and the result is still queued behind the plugin's own events — the plugin's mailbox, not its run, is what is not progressing (treated as wedged after %s{formatElapsed bound} without progress)"

/// What a Running plugin is on right now, in one clause list, from the three things the
/// host can see about it: its live subtasks (a test host by project, a hook step, a
/// result waiting to fold), the bounded work it declared over itself (with how far into
/// the bound it is), and the events admitted to it and not yet folded (the backlog its
/// next fold waits behind). Empty when the host sees none of the three, so a caller can
/// tell "nothing known" from "nothing running".
let describeAwaiting
    (now: DateTime)
    (subtasks: (string * DateTime) list)
    (boundedWork: (string * DateTime * TimeSpan option) list)
    (pendingEvents: int)
    : string =
    let elapsedSince (startedAt: DateTime) =
        if now > startedAt then now - startedAt else TimeSpan.Zero

    // List.map rather than `for … in` inside a list expression: the latter compiles to
    // an enumerator with a null-guarded Dispose whose null arm no list can reach.
    let subtaskClauses =
        subtasks
        |> List.map (fun (key, startedAt) -> $"%s{key} %s{formatElapsed (elapsedSince startedAt)}")

    let boundedClauses =
        boundedWork
        |> List.map (fun (name, startedAt, deadline) ->
            match deadline with
            | Some bound ->
                $"bounded work: %s{name} %s{formatElapsed (elapsedSince startedAt)} of %s{formatElapsed bound}"
            | None -> $"bounded work: %s{name} %s{formatElapsed (elapsedSince startedAt)}")

    let backlogClause =
        if pendingEvents > 0 then
            [ $"%d{pendingEvents} event(s) admitted and not yet folded" ]
        else
            []

    subtaskClauses @ boundedClauses @ backlogClause |> String.concat "; "

/// The clause appended to a still-running or wedge line: what the plugin is on, or
/// nothing when the host knows nothing more than that it is Running.
let awaitingSuffix (awaiting: string) : string =
    if String.IsNullOrWhiteSpace awaiting then
        ""
    else
        $" — on: %s{awaiting}"

// ---------------------------------------------------------------------------
// Tick decision — pure, so the monitor's behaviour is deterministic in tests.
// ---------------------------------------------------------------------------

/// What one monitor tick decided to do.
[<RequireQualifiedAccess; NoComparison>]
type TickAction =
    /// Periodic escalation log for a Running plugin under the bound.
    | LogStillRunning of plugin: string * elapsed: TimeSpan * quietFor: TimeSpan
    /// The same log's line for a run whose work waits for admission.
    | LogAwaitingAdmission of plugin: string * wait: PluginHost.AdmissionWait
    /// Periodic escalation log for a finished run whose result has been queued in its
    /// plugin's mailbox past the result bound.
    | LogResultQueued of plugin: string * queuedFor: TimeSpan
    /// A Running plugin showed no progress for the bound — recover.
    | DeclareWedged of plugin: string * since: DateTime * quietFor: TimeSpan
    /// Busy with no Running plugin and no host activity for the whole bound:
    /// the detector cannot name the plugin — fail closed and recover.
    | DeclareUnobservableWedge of quietFor: TimeSpan

/// Live inputs for one tick.
[<NoComparison; NoEquality>]
type TickInputs =
    {
        Now: DateTime
        /// Every plugin currently reporting `Running`.
        RunningPlugins: PluginHost.RunningStamp list
        /// Every Running plugin whose exclusive run has finished and whose result is
        /// waiting in its mailbox, with when the result was handed to the mailbox.
        QueuedResults: (string * DateTime) list
        /// True when any plugin has work in flight (mailbox events or an
        /// exclusive background run) — `PluginHost.AnyPluginBusy`.
        AnyBusy: bool
        /// UTC of the most recent host activity — `PluginHost.LastActivityAt`.
        LastActivityAt: DateTime
    }

/// Start stamps taken on the wall clock (a queued result), each re-read once on the awake
/// clock, so a sleep of the box is not counted whole (AUTOMATION-1488). Running plugins no
/// longer go through it: the monitor reads the host's own stamps (`monitoredRunning`).
///
/// A stamp seen for the first time is given the awake age it can have had: its wall age,
/// but no more than the awake time since the previous read, because it was not there
/// then. That is exact when the box did not sleep. When it did, the age is bounded by the
/// awake time since the previous read, which can include awake time from before the stamp:
/// a stamp 20 s old after a sleep, first seen 40 s of awake time after the previous read,
/// reads as 40 s (AUTOMATION-1489). Once anchored, a stamp keeps its awake stamp, so its age grows
/// only with awake time. A stamp no longer listed is forgotten.
///
/// `awakeNow` is the awake clock as a `DateTime` (`HostClock.awakeUtcOn`), so the stamps
/// it returns are read against it, never against the wall clock.
let internal anchorStamps
    (previous: HostClock.Reading)
    (current: HostClock.Reading)
    (awakeNow: DateTime)
    (anchored: Map<string * int64, DateTime>)
    (stamps: (string * DateTime) list)
    : (string * DateTime) list * Map<string * int64, DateTime> =
    let sincePrevious = max TimeSpan.Zero (current.Awake - previous.Awake)

    let read =
        stamps
        |> List.map (fun (name, stamp: DateTime) ->
            let key = name, stamp.Ticks

            match Map.tryFind key anchored with
            | Some awake -> key, (name, awake)
            | None ->
                let wallAge = max TimeSpan.Zero (current.Wall - stamp)
                key, (name, awakeNow - min wallAge sincePrevious))

    read |> List.map snd, read |> List.map (fun (key, (_, awake)) -> key, awake) |> Map.ofList

/// `anchorStamps` over a live list, on `clock`: each `Read` anchors what `stamps` lists now.
/// `awakeNow` is `clock`'s awake time as a `DateTime` (`HostClock.awakeUtcOn clock`, or the
/// process-wide `HostClock.awakeUtc` in production, which other stamps are taken on).
type internal AwakeAnchors(clock: HostClock.Clock, awakeNow: unit -> DateTime, stamps: unit -> (string * DateTime) list)
    =
    let gate = obj ()
    let mutable previous = HostClock.read clock
    let mutable anchored = Map.empty

    /// The listed stamps, each on the awake clock.
    member _.Read() : (string * DateTime) list =
        lock gate (fun () ->
            let current = HostClock.read clock
            let read, next = anchorStamps previous current (awakeNow ()) anchored (stamps ())
            previous <- current
            anchored <- next
            read)

    /// The awake clock these stamps are read against.
    member _.Now() : DateTime = awakeNow ()

/// The Running plugins the wedge monitor judges, each with when its run began and last made
/// progress on the host's awake clock, which the monitor's `Now` must read too (`HostClock.awakeUtc` in
/// production).
///
/// They are the host's own stamps (`PluginHost.RunningStamps`), the ones the status
/// reply's `quietElapsedMs` is read from, so the daemon restarts itself over a wedge at the
/// same silence at which `fshw status` and the verdict call it WEDGED (AUTOMATION-1489).
/// `AwakeAnchors` re-read wall-clock stamps a tick later, and could not see when a run
/// began inside an interval that held a sleep: a run 20 s old after a sleep read as 40 s.
let internal monitoredRunning (host: PluginHost.PluginHost) : unit -> PluginHost.RunningStamp list = host.RunningStamps

/// Escalation bucket: how many whole `escalateEvery` intervals have elapsed.
/// A plugin logs one escalation line per bucket, not one per tick.
let internal escalationBucket (escalateEvery: TimeSpan) (elapsed: TimeSpan) : int =
    if escalateEvery <= TimeSpan.Zero then
        0
    else
        int (elapsed.Ticks / escalateEvery.Ticks)

/// Per-run key for escalation tracking: a NEW run of the same plugin (new
/// `since`) starts its escalations from scratch.
let private runKey (plugin: string) (since: DateTime) = $"%s{plugin}|%d{since.Ticks}"

/// Per-result key for escalation tracking, distinct from the run's own key so the
/// two escalations of one plugin never share a bucket.
let private resultKey (plugin: string) (queuedAt: DateTime) = $"%s{plugin}|result|%d{queuedAt.Ticks}"

/// Escalation bucket for a queued result: 0 under `resultBound`, then one per
/// `escalateEvery` crossed past it, so the first line lands AT the bound and the
/// rest follow the running plugin's cadence.
let internal resultEscalationBucket (resultBound: TimeSpan) (escalateEvery: TimeSpan) (queuedFor: TimeSpan) : int =
    if queuedFor < resultBound then
        0
    else
        1 + escalationBucket escalateEvery (queuedFor - resultBound)

/// Decide one tick's actions. `loggedBuckets` carries the last escalation
/// bucket already logged per in-flight run and per queued result; the returned map
/// is pruned to the ones still in flight, so retired runs don't accumulate.
let decideTick
    (bound: TimeSpan)
    (resultBound: TimeSpan)
    (escalateEvery: TimeSpan)
    (inputs: TickInputs)
    (loggedBuckets: Map<string, int>)
    : TickAction list * Map<string, int> =
    let mutable actions = []
    let mutable newBuckets = Map.empty

    for running in inputs.RunningPlugins do
        let plugin = running.Plugin
        let since = running.StartedAt

        // The line a run that is not wedged earns once per escalation interval.
        let escalation =
            // `Now` and the stamps are all on the awake clock.
            match classify bound since (PluginHost.RunningStamp.clockAt inputs.Now running) with
            | RunningHealth.Wedged(s, e) -> Error(TickAction.DeclareWedged(plugin, s, e))
            | RunningHealth.StillRunning(elapsed, quietFor) ->
                Ok(elapsed, TickAction.LogStillRunning(plugin, elapsed, quietFor))
            | RunningHealth.AwaitingAdmission(elapsed, wait) ->
                Ok(elapsed, TickAction.LogAwaitingAdmission(plugin, wait))

        match escalation with
        | Error wedged -> actions <- wedged :: actions
        | Ok(elapsed, line) ->
            let key = runKey plugin since
            let bucket = escalationBucket escalateEvery elapsed
            let alreadyLogged = Map.tryFind key loggedBuckets |> Option.defaultValue 0

            if bucket > alreadyLogged then
                actions <- line :: actions

            newBuckets <- Map.add key (max bucket alreadyLogged) newBuckets

    // A queued result is named, never recovered from here: the run that produced it
    // is still judged by the loop above, and a restart at this bound
    // would throw the result away.
    for (plugin, queuedAt) in inputs.QueuedResults do
        let queuedFor =
            if inputs.Now > queuedAt then
                inputs.Now - queuedAt
            else
                TimeSpan.Zero

        let key = resultKey plugin queuedAt
        let bucket = resultEscalationBucket resultBound escalateEvery queuedFor
        let alreadyLogged = Map.tryFind key loggedBuckets |> Option.defaultValue 0

        if bucket > alreadyLogged then
            actions <- TickAction.LogResultQueued(plugin, queuedFor) :: actions

        newBuckets <- Map.add key (max bucket alreadyLogged) newBuckets

    // The can't-tell wedge: busy, nothing Running, and the host has been
    // silent for the entire bound. If anything HAD happened (an event, a
    // status transition) LastActivityAt would be fresh.
    if inputs.RunningPlugins.IsEmpty && inputs.AnyBusy then
        let quietFor =
            if inputs.Now > inputs.LastActivityAt then
                inputs.Now - inputs.LastActivityAt
            else
                TimeSpan.Zero

        if quietFor >= bound then
            actions <- TickAction.DeclareUnobservableWedge quietFor :: actions

    List.rev actions, newBuckets

// ---------------------------------------------------------------------------
// Last-wedge breadcrumb — how "the tool says what it did" survives the restart.
// ---------------------------------------------------------------------------

/// Path of the breadcrumb the daemon writes when it restarts itself over a
/// wedge. The next CLI command prints it (⚠ …) and deletes it.
let breadcrumbPath (repoRoot: string) : string =
    Path.Combine(FsHwPaths.root repoRoot, "last-wedge")

/// Write the recovery message (atomic, torn-write safe). Failures are logged,
/// never thrown — the shutdown must proceed regardless.
let writeBreadcrumb (repoRoot: string) (message: string) : unit =
    try
        FsHwPaths.atomicWriteAllText (breadcrumbPath repoRoot) message
    with ex ->
        debug "wedge" $"could not write the last-wedge breadcrumb: %s{ex.GetType().Name}: %s{ex.Message}"

/// Read AND delete the breadcrumb. `None` when absent/empty/unreadable.
let consumeBreadcrumb (repoRoot: string) : string option =
    let path = breadcrumbPath repoRoot

    if not (File.Exists path) then
        None
    else
        try
            let content = File.ReadAllText(path).Trim()
            File.Delete path
            if content = "" then None else Some content
        with ex ->
            debug "wedge" $"could not consume the last-wedge breadcrumb: %s{ex.GetType().Name}: %s{ex.Message}"
            None

// ---------------------------------------------------------------------------
// Live monitor — a 30s timer around the pure tick, mirroring IdleExit's shape.
// ---------------------------------------------------------------------------

/// Dependencies for the live monitor, all injectable so the wiring is
/// unit-testable without a PluginHost or a real timer.
[<NoComparison; NoEquality>]
type MonitorDeps =
    {
        Bound: TimeSpan
        /// See `DefaultResultQueuedBound`.
        ResultQueuedBound: TimeSpan
        EscalateEvery: TimeSpan
        Now: unit -> DateTime
        RunningPlugins: unit -> PluginHost.RunningStamp list
        /// See `TickInputs.QueuedResults`.
        QueuedResults: unit -> (string * DateTime) list
        /// What a plugin is on right now (`describeAwaiting`), or "" when nothing is
        /// known. Appended to every line the monitor writes about that plugin, so a
        /// duration never appears without the thing it was spent on.
        Awaiting: string -> string
        AnyBusy: unit -> bool
        LastActivityAt: unit -> DateTime
        /// Escalation log sink ("still running …" lines) — info-level in prod.
        Log: string -> unit
        /// Fired AT MOST ONCE (atomic latch), with the full recovery message.
        /// Production: error-log + write the breadcrumb + cancel the daemon's
        /// lifetime (graceful shutdown; the next command starts fresh).
        OnWedged: string -> unit
    }

/// Run one monitor tick. Returns true iff this tick declared a wedge (fired
/// `OnWedged`). Exceptions are logged, never propagated out of a timer tick.
let runTick (deps: MonitorDeps) (latch: IdleExit.FireLatch) (buckets: Map<string, int> ref) : bool =
    try
        let inputs =
            { Now = deps.Now()
              RunningPlugins = deps.RunningPlugins()
              QueuedResults = deps.QueuedResults()
              AnyBusy = deps.AnyBusy()
              LastActivityAt = deps.LastActivityAt() }

        let actions, newBuckets =
            decideTick deps.Bound deps.ResultQueuedBound deps.EscalateEvery inputs buckets.Value

        buckets.Value <- newBuckets

        let mutable fired = false

        for action in actions do
            match action with
            | TickAction.LogStillRunning(plugin, elapsed, quietFor) ->
                deps.Log(
                    stillRunningText plugin elapsed quietFor deps.Bound
                    + awaitingSuffix (deps.Awaiting plugin)
                )
            | TickAction.LogAwaitingAdmission(plugin, wait) ->
                deps.Log($"%s{plugin} is %s{admissionWaitText wait} (this time does not count toward the wedge bound)")
            | TickAction.LogResultQueued(plugin, queuedFor) ->
                deps.Log(
                    resultQueuedText plugin queuedFor deps.Bound
                    + awaitingSuffix (deps.Awaiting plugin)
                )
            | TickAction.DeclareWedged(plugin, since, quietFor) ->
                if IdleExit.FireLatch.tryFire latch then
                    deps.OnWedged(
                        wedgeRecoveryMessage plugin since quietFor
                        + awaitingSuffix (deps.Awaiting plugin)
                    )

                    fired <- true
            | TickAction.DeclareUnobservableWedge quietFor ->
                if IdleExit.FireLatch.tryFire latch then
                    deps.OnWedged(unobservableWedgeMessage quietFor)
                    fired <- true

        fired
    with ex ->
        deps.Log $"wedge-monitor tick failed: %s{ex.ToString()}"
        false

/// Create the live monitor timer with an explicit period. The caller owns
/// disposal; once it returns, no tick is running and none will, so the caller may
/// then dispose what `deps.OnWedged` uses. All effects come through `deps`.
let createMonitorWith (period: TimeSpan) (deps: MonitorDeps) : IDisposable =
    let latch = IdleExit.FireLatch.create ()
    let buckets = ref Map.empty
    DrainedTimer.every period (fun () -> runTick deps latch buckets |> ignore)

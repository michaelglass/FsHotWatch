module FsHotWatch.PluginHost

open System.Collections.Concurrent
open FSharp.Compiler.CodeAnalysis
open FsHotWatch.ErrorLedger
open FsHotWatch.Events
open FsHotWatch.Logging
open FsHotWatch.Plugin

/// What one pass of every registered preprocessor did, for the caller that needs more
/// than the rewritten files: `fshw format` renders `Lines` as its reply and `Refused`
/// as its failure, so the reply names the formatter that ran — or the reason none did.
type PreprocessorsRun =
    {
        /// Union of every preprocessor's `Modified` — whose content the daemon records as seen.
        Modified: string list
        /// One status line per preprocessor that ran (`format: rewrote 0 of 12 file(s) — …`).
        Lines: string list
        /// What each preprocessor that ran actually ran — its `PreprocessResult.Evidence`.
        Evidence: string list
        /// `(name, reason)` for every preprocessor that could not run at all.
        Refused: (string * string) list
        /// `(file, reason)` for every file a preprocessor that ran could not process.
        Failures: (string * string) list
    }

/// `file: reason; file: reason` for the files a preprocessor could not process, each
/// file shown repository-relative with forward slashes.
let private describeFailures (repoRoot: string) (failed: (string * string) list) : string =
    failed
    |> List.map (fun (file, why) ->
        let shown = System.IO.Path.GetRelativePath(repoRoot, file).Replace('\\', '/')
        $"%s{shown}: %s{why}")
    |> String.concat "; "

/// Why a pass is running, which decides what a rewrite MEANS (AUTOMATION-1680).
[<RequireQualifiedAccess>]
type PreprocessPass =
    /// A save's change batch, or `fshw format`: rewriting is what was asked for.
    | Apply
    /// A scan, which `check` forces before it grades. The check is about the tree as it
    /// was handed over, so a file rewritten here was NOT in the state the check is about
    /// to certify: the pass fails, naming it, until a later scan finds nothing to rewrite.
    | Judge

/// The reason a file rewritten during a scan fails its preprocessor.
let private rewrittenDuringScan (name: string) =
    $"%s{name} rewrote it during this check's scan; include it in the change and run the check again"

/// The clause a failed preprocessor's summary carries while its last scan's rewrites stand.
let private scanRewroteClause (repoRoot: string) (files: string list) =
    let shown =
        files
        |> List.map (fun file -> System.IO.Path.GetRelativePath(repoRoot, file).Replace('\\', '/'))
        |> String.concat ", "

    $"; these files were rewritten: %s{shown}; include them in the change and run the check again"

/// A plugin re-run, resolved: the ONE registered plugin it re-fires, and the change it re-fires
/// that plugin with (AUTOMATION-1726). Only `PluginHost.RerunPlugin` makes one, from a
/// `PluginName` it found registered, and the only thing done with one is to dispatch its change
/// to its plugin. A re-run aimed at no plugin, or at every plugin, cannot be written: the start's
/// re-run of a file command was once a broadcast "that everyone else cache-hits", and a build
/// plugin with an empty project graph did not.
[<NoEquality; NoComparison>]
type Rerun =
    private
        { Target: PluginFramework.RegisteredPlugin
          Refire: FileChangeKind }

/// Whose admission a run waits for.
[<RequireQualifiedAccess>]
type AwaitedRun =
    /// Its own.
    | Itself
    /// That of the `plugin` whose run holds the shared resource this run is queued for, as the
    /// build holds the outputs a test run needs (FSHW-238).
    | HeldBy of plugin: string

/// A run's wait for an admission by something outside fshw (`PluginCtx.AwaitAdmission`).
type AdmissionWait =
    {
        /// Whose admission.
        Awaited: AwaitedRun
        /// When the wait began, on the wall clock: only ever shown, as a time of day.
        Since: System.DateTime
        /// How long it has lasted, in awake time.
        WaitedFor: System.TimeSpan
    }

/// What a Running plugin's silence means.
[<RequireQualifiedAccess>]
type RunPhase =
    /// At work, and without progress for `quietFor` of awake time. A run that has reported
    /// none has been quiet since it started.
    | Working of quietFor: System.TimeSpan
    /// Not started: its work waits for admission (FSHW-218), so its silence says nothing.
    | AwaitingAdmission of AdmissionWait

/// How long a Running plugin has run, in awake time, and what it is doing.
type RunningClock =
    { Age: System.TimeSpan
      Phase: RunPhase }

/// `RunPhase` as stamps on the awake clock.
[<RequireQualifiedAccess>]
type PhaseStamp =
    | Working of lastProgressAt: System.DateTime
    /// `since` is the wall-clock time of day the wait began; `awakeSince` is when, on the awake clock.
    | AwaitingAdmission of awaited: AwaitedRun * since: System.DateTime * awakeSince: System.DateTime

/// A Running plugin, with when its run began on the awake clock, and its phase.
type RunningStamp =
    { Plugin: string
      StartedAt: System.DateTime
      Phase: PhaseStamp }

module RunningStamp =
    /// The run's clock at `now`, on the awake clock the stamps were taken on. A stamp in the
    /// future clamps to zero rather than going negative.
    let clockAt (now: System.DateTime) (stamp: RunningStamp) : RunningClock =
        let since (at: System.DateTime) = max System.TimeSpan.Zero (now - at)

        { Age = since stamp.StartedAt
          Phase =
            match stamp.Phase with
            | PhaseStamp.Working at -> RunPhase.Working(since at)
            | PhaseStamp.AwaitingAdmission(awaited, wall, awake) ->
                RunPhase.AwaitingAdmission
                    { Awaited = awaited
                      Since = wall
                      WaitedFor = since awake } }

/// Manages plugin lifecycle, event dispatch, command registration, and status tracking.
type PluginHost
    (
        checker: FSharpChecker,
        repoRoot: string,
        ?reporters: IErrorReporter list,
        ?taskCache: TaskCache.ITaskCache,
        ?fcsSuppressedCodes: Set<int>,
        // This session's lane of its repository host's process scheduler, handed to every
        // plugin as `PluginCtx.Processes` (AUTOMATION-682). `None` for a per-worktree daemon.
        ?processes: WorkScheduler.Lane,
        // How many `FileChecked` results the plugins may hold at once (AUTOMATION-683,
        // ADR-054). `LiveResults.DefaultBound` when absent.
        ?liveResultBound: int,
        // The awake clock as a `DateTime` that host activity and each Running plugin's age are
        // measured on. `HostClock.awakeUtc` when absent; a test passes a hand-moved one.
        ?awakeNow: unit -> System.DateTime,
        // Arms the deadline of each scan and change batch: calls the function once the time has
        // passed, unless disposed first. The thread pool's timer when absent.
        ?scheduleDeadline: System.TimeSpan -> (unit -> unit) -> System.IDisposable
    ) =
    // Every task-cache lookup that missed, by plugin and reason (AUTOMATION-1607). The
    // plugins see the same cache; this only counts its misses.
    let taskCacheMisses = CheckCacheTally.MissTallyCounter()

    let taskCache =
        taskCache
        |> Option.map (fun inner -> TaskCache.MissTallyingTaskCache(inner, taskCacheMisses) :> TaskCache.ITaskCache)

    let awakeNow = defaultArg awakeNow HostClock.awakeUtc
    let fcsSuppressedCodes = defaultArg fcsSuppressedCodes Set.empty

    let liveResults =
        LiveResults.Bound(defaultArg liveResultBound LiveResults.DefaultBound)

    let statusChanged = Event<string * PluginStatus>()

    let ledger = ErrorLedger(?reporters = reporters)
    let normalizedRepoRoot = System.IO.Path.GetFullPath(repoRoot)
    let commands = ConcurrentDictionary<string, Plugin.ReplySchema * CommandHandler>()
    // Registration order is run order: a generator registered before the formatter runs
    // before it, and the formatter is offered what the generator wrote.
    let preprocessors = ResizeArray<IFsHotWatchPreprocessor>()

    let preprocessorsSnapshot () =
        lock preprocessors (fun () -> List.ofSeq preprocessors)

    let fileCommandPatterns = ConcurrentDictionary<string, Watcher.FilePattern>()
    let activity = PluginActivity.State()
    // Wall-time attribution rework. Every phase the daemon spends wall time in — its own
    // (startup, discovery, scans, change batches) and every plugin's `Running` →
    // terminal interval, superseded runs included — so a verdict can cover what the
    // check observed instead of only each plugin's surviving `lastRun`.
    let phases = DaemonPhases.Ledger()
    let sharedRunScheduler = PluginFramework.SharedRunScheduler()

    // Read-only project-graph accessor threaded into every plugin's
    // `PluginCtx.ProjectGraph`. Starts as the no-op accessor; the daemon installs
    // the live graph via `SetProjectGraph` before plugins are registered (so the
    // closure captured into each plugin's `services` sees the live one). Volatile
    // because it's set from the daemon construction thread and read from plugin
    // agent threads.
    let mutable projectGraphAccessor = PluginFramework.ProjectGraphAccessor.none

    /// How many replayed checks each plugin demanded live, by plugin name (AUTOMATION-1482).
    let demandsByPlugin =
        System.Collections.Concurrent.ConcurrentDictionary<string, int>(System.StringComparer.Ordinal)

    /// How the nightly shadow's spot-check gets a live check of a file (AUTOMATION-1816 step 2b). Until
    /// the daemon installs its pipeline's, no check completes.
    let mutable recheck: ReferencesShadowReport.Recheck =
        fun _ _ -> async { return None }

    /// How a plugin with no cached answer for a replayed check gets a real one (ADR-059 §17).
    /// Until the daemon installs its pipeline's, asking is a defect, and says so.
    let mutable checkDemand: FileCheckResult -> Async<FileCheckResult option> =
        fun result ->
            async {
                return
                    raise (
                        ReplayedResultException(
                            "the plugin host (no checker installed to demand a check from)",
                            AbsFilePath.value result.File
                        )
                    )
            }

    // The one publication of owned work: every registered plugin's owner row, plus the
    // host's own operations (dispatch fan-out, preprocessor passes). Busy, progress and
    // fault answers are read from one pinned snapshot of it.
    let workStore =
        PluginWorkOwner.Store(
            { AsyncRuntime.pool with
                Schedule = defaultArg scheduleDeadline AsyncRuntime.pool.Schedule }
        )

    // Ticks of the most recent host-level activity (event dispatch, plugin status change,
    // preprocessor run) on the AWAKE clock (`HostClock.awakeUtc`). Idle-exit and the wedge
    // diagnostic measure from it against the same clock, so a sleep of the box is never
    // idleness or a stall (AUTOMATION-1488). It is not an ownership record, and
    // `WaitForComplete` does not consult it.
    let mutable lastActivityAtTicks = awakeNow().Ticks

    // Live "checked files" coverage set: the files that currently hold a valid FULL
    // type-check result. A request-time completeness signal, NOT the stale
    // ScanComplete snapshot — incremental checks update it too.
    //
    // Both the cold scan and the incremental batch path flow through
    // `EmitFileChecked`, and invalidation flows through `EmitFileChanged`, so an
    // edited-but-not-yet-rechecked file counts as unchecked until its next
    // successful FULL check re-adds it.
    //
    // `unit`-valued so it acts as a thread-safe set; membership ops are O(1) —
    // this is the hot check path.
    let checkedFiles = ConcurrentDictionary<AbsFilePath, unit>()

    let touchActivity () =
        System.Threading.Volatile.Write(&lastActivityAtTicks, awakeNow().Ticks)

    // statusChanged.Trigger dispatch is owned by its own agent: `setStatus` posts
    // the (name, status) pair here AFTER publishing the mutation, and this loop
    // fires the trigger serially, in mutation order, OUTSIDE the status write
    // lock. Two invariants hang off that:
    //   1. A subscriber that writes a status from inside the trigger callback
    //      cannot deadlock — no status write is in progress inside the trigger.
    //   2. By the time a trigger fires, the mutation is already published, so a
    //      re-entrant read observes the new value (or newer).
    // A subscriber that throws must not kill this loop (it would silently stop
    // ALL future status notifications), so the exception is logged and the loop
    // continues.
    let triggerAgent =
        MailboxProcessor<string * PluginStatus>.Start(fun inbox ->
            let rec loop () =
                async {
                    let! (name, status) = inbox.Receive()

                    try
                        statusChanged.Trigger(name, status)
                    with ex ->
                        Logging.error "plugin-host" $"OnStatusChanged subscriber failed: %s{ex.ToString()}"

                    return! loop ()
                }

            loop ())

    /// preprocessor name → the files its last SCAN pass rewrote, with the reason each fails.
    /// Only a scan writes or clears an entry. A save's pass (the rewrite's own watcher echo,
    /// first of all) over the now-rewritten bytes finds nothing to do, and must not replace
    /// the scan's failure with a green the check would then read.
    let rewrittenByScan = ConcurrentDictionary<string, (string * string) list>()

    /// Record what a pass of `name` rewrote under `kind`, and return the scan rewrites that
    /// still fail it. A scan replaces what the last scan found; any other pass leaves it.
    let standingRewrites (kind: PreprocessPass) (name: string) (modified: string list) : (string * string) list =
        match kind, modified with
        | PreprocessPass.Judge, [] -> rewrittenByScan.TryRemove name |> ignore
        | PreprocessPass.Judge, rewritten ->
            rewrittenByScan[name] <- rewritten |> List.map (fun file -> file, rewrittenDuringScan name)
            let named = String.concat ", " rewritten
            Logging.warn name $"rewrote %d{rewritten.Length} file(s) during a scan: %s{named}"
        | PreprocessPass.Apply, _ -> ()

        match rewrittenByScan.TryGetValue name with
        | true, rewritten -> rewritten
        | false, _ -> []

    /// preprocessor name → the outcome of its last pass that was offered at least one file it
    /// processes (AUTOMATION-1840). A pass offered none (a change batch of only non-F# files, for
    /// the formatter) says nothing about the tree, so its status names this line instead of
    /// reading "rewrote 0 of 0 file(s)" where the scan before it had judged the whole tree.
    let lastPassOverFiles = ConcurrentDictionary<string, string>()

    /// The status line of a pass of `name` that returned `result`, recording it as the last
    /// pass over files when it considered any.
    let passSummary (name: string) (result: PreprocessResult) : string =
        let outcome =
            match result.Failures with
            | [] -> $"rewrote %d{result.Modified.Length} of %d{result.Considered} file(s) — %s{result.Evidence}"
            | failed ->
                $"could not process %d{failed.Length} of %d{result.Considered} file(s), rewrote %d{result.Modified.Length} — %s{result.Evidence}"

        match result.Considered, result.Failures with
        | 0, [] when result.Modified.IsEmpty ->
            match lastPassOverFiles.TryGetValue name with
            | true, prior -> $"%s{name}: this pass had no file to process; its last pass over files: %s{prior}"
            | false, _ ->
                $"%s{name}: this pass had no file to process, and no pass has had one yet — %s{result.Evidence}"
        | _ ->
            lastPassOverFiles[name] <- outcome
            $"%s{name}: %s{outcome}"

    // Plugin statuses are one immutable map, replaced wholesale under `statusGate`
    // and published with a volatile write. Readers take no lock and post no message:
    // they read the last published map. The scan's build wait, `WaitForComplete`,
    // the RPC status and the wedge monitor all read it on the gate's path, so no read
    // depends on a thread-pool thread being scheduled for it: under a saturated pool
    // that dependence turns a healthy daemon's reads into timeouts.
    //
    // Writers apply the mutation on their own thread inside the lock, so a status is
    // visible to the next read on any thread as soon as `setStatus` returns. The lock
    // guards a map insert and two leaf-locked records; nothing inside it waits on
    // another thread.
    let statusGate = obj ()
    let mutable statuses: Map<string, PluginStatus> = Map.empty

    let readStatuses () =
        System.Threading.Volatile.Read(&statuses)

    // Where each plugin's current `Running` interval began on the awake clock, with the
    // interval's wall-clock `since` it belongs to (AUTOMATION-1489). The status reply sends
    // the age read from it, so a CLI never has to subtract the daemon's wall-clock `since`
    // from its own wall clock, which counts a sleep of the box as running time. Written
    // under `statusGate` before the status it belongs to is published, so a reader that
    // sees a `Running since` finds its stamp.
    let mutable runningAwake: Map<string, System.DateTime * System.DateTime> = Map.empty

    // When each plugin last reported progress, on the awake clock (FSHW-130): a finished
    // subtask, a test result, or `ReportProgress`. What the wedge bound is measured from.
    let progressAt =
        ConcurrentDictionary<string, System.DateTime>(System.StringComparer.Ordinal)

    // The latest progress of any plugin, a run's start and end included, or of the scan, on the
    // awake clock.
    let mutable lastProgressTicks = awakeNow().Ticks

    let touchProgress () =
        System.Threading.Volatile.Write(&lastProgressTicks, awakeNow().Ticks)

    let noteProgress (name: string) =
        progressAt[name] <- awakeNow ()
        touchProgress ()

    // The plugins whose run waits for admission, with when the wait began on the wall clock
    // and on the awake clock (`PluginCtx.AwaitAdmission`).
    let admissionWaits =
        ConcurrentDictionary<string, System.DateTime * System.DateTime>(System.StringComparer.Ordinal)

    let awaitAdmission (name: string) : System.IDisposable =
        admissionWaits[name] <- (System.DateTime.UtcNow, awakeNow ())

        { new System.IDisposable with
            member _.Dispose() =
                // Progress first: a reader between the two would otherwise charge the whole
                // wait to the run as silence, or to a run queued behind it.
                noteProgress name
                sharedRunScheduler.QueuedBehind name |> List.iter noteProgress
                admissionWaits.TryRemove name |> ignore }

    /// The admission a run of `name` waits for: its own, or that of a run it is queued behind.
    let admissionAwaitedBy (name: string) : PhaseStamp option =
        let waitOf (awaited: AwaitedRun) (plugin: string) =
            match admissionWaits.TryGetValue plugin with
            | true, (since, awakeSince) -> Some(PhaseStamp.AwaitingAdmission(awaited, since, awakeSince))
            | false, _ -> None

        waitOf AwaitedRun.Itself name
        |> Option.orElseWith (fun () ->
            sharedRunScheduler.HoldersAheadOf name
            |> List.tryPick (fun holder -> waitOf (AwaitedRun.HeldBy holder) holder))

    /// A run's phase. Its last progress is its start, until it reports some. A stamp an
    /// earlier run of the plugin left is older than this run's start.
    let phaseOf (name: string) (startedAt: System.DateTime) : PhaseStamp =
        match admissionAwaitedBy name with
        | Some waiting -> waiting
        | None ->
            match progressAt.TryGetValue name with
            | true, at -> PhaseStamp.Working(max at startedAt)
            | false, _ -> PhaseStamp.Working startedAt

    // A `Running` with the `since` already stamped is the same interval reported again, and
    // keeps its stamp: restamping it would let a plugin that re-reports `Running` hide a
    // wedge. A new `since` is a new interval, which starts at zero.
    let stampRunning (name: string) (since: System.DateTime) =
        match Map.tryFind name runningAwake with
        | Some(stamped, _) when stamped = since -> ()
        | _ ->
            System.Threading.Volatile.Write(&runningAwake, Map.add name (since, awakeNow ()) runningAwake)
            touchProgress ()

    let applyStatus (name: string) (status: PluginStatus) =
        let prev = Map.tryFind name statuses

        touchActivity ()

        // Every terminal status carries its verdict, so the run record
        // derives startedAt from it rather than guessing.
        match status with
        | Completed(at, verdict) ->
            let outcome = RunOutcome.ofCompletedVerdict verdict
            activity.RecordTerminal(name, outcome, at - verdict.Elapsed, at)
            touchProgress ()
        | Failed(err, at, verdict) ->
            activity.RecordTerminal(name, FailedRun err, at - verdict.Elapsed, at)
            touchProgress ()
        | Idle -> ()
        | Running since -> stampRunning name since

        // The plugin's WHOLE `Running` interval, not the run it measured itself:
        // test-prune is `Running` through symbol analysis and selection long before
        // `executeTests` starts its stopwatch, and a check blocked on
        // `WaitForComplete` waits for all of it. Recorded for EVERY terminal
        // transition, so a run a later re-run supersedes is still on the ledger when
        // the verdict asks.
        match prev, status with
        | Some(Running since), Completed(at, verdict)
        | Some(Running since), Failed(_, at, verdict) ->
            phases.Record(DaemonPhases.Phase.PluginRun name, since, at - since, Some verdict.Summary)
        | _, Completed(at, verdict)
        | _, Failed(_, at, verdict) ->
            phases.Record(
                DaemonPhases.Phase.PluginRun name,
                at - verdict.Elapsed,
                verdict.Elapsed,
                Some verdict.Summary
            )
        | _, Idle
        | _, Running _ -> ()

        // An edit run's record (AUTOMATION-2043): a build or test run that ended while no
        // check held a claim on this repository. A run a check waited on is in that
        // check's own record, so it is not recorded twice. Off this lock: the claim
        // survey and the append touch the disk.
        if RunRecords.EditRunPlugins.Contains name then
            match RunRecords.PluginRunInterval.ended prev status with
            | Some(startedAt, endedAt, outcome) ->
                System.Threading.Tasks.Task.Run(fun () ->
                    if List.isEmpty (RunClaim.live normalizedRepoRoot) then
                        let record =
                            RunRecords.editRun
                                (System.Guid.NewGuid().ToString("N"))
                                normalizedRepoRoot
                                System.Environment.MachineName
                                name
                                startedAt
                                endedAt
                                outcome
                                (BuildTimings.within (BuildTimings.recordPath normalizedRepoRoot) startedAt endedAt)

                        match
                            RunRecords.tryAppend
                                (RunRecords.recordPath normalizedRepoRoot)
                                (RunRecords.RunRecord.Finished record)
                        with
                        | Ok() -> ()
                        | Result.Error message -> Logging.debug "runs" $"run record append failed: %s{message}")
                |> ignore
            | None -> ()

        System.Threading.Volatile.Write(&statuses, Map.add name status statuses)

        // Posted inside the lock so notifications keep mutation order.
        triggerAgent.Post(name, status)

    let setStatus (name: string) status =
        // Route the verdict's summary into the activity log here, at the one
        // choke point every status flows through, so the run record's summary and
        // the reported verdict can never disagree. Set BEFORE the status post:
        // RecordTerminal (fired by the status agent when it applies the mutation)
        // consumes the pending summary.
        match status with
        | Completed(_, verdict)
        | Failed(_, _, verdict) -> activity.SetSummary(name, verdict.Summary)
        | Idle
        | Running _ -> ()

        // Called from plugin agent threads (via ReportStatus inside handler Update
        // bodies). The write never waits for another thread to be scheduled: it is
        // applied here, under a lock whose holders only update memory.
        lock statusGate (fun () -> applyStatus name status)

    let setPluginStatus (name: PluginFramework.PluginName) status =
        setStatus (PluginFramework.PluginName.value name) status

    let registeredPlugins = ResizeArray<PluginFramework.RegisteredPlugin>()

    /// Dispatch an event to all registered plugins (filtering is built into each plugin's Dispatch).
    ///
    /// The fan-out is a host operation of its own until every recipient has admitted the
    /// event, so no reader of the publication can see rest between two admissions.
    let dispatchToAll (event: PluginFramework.PluginDispatchEvent) =
        touchActivity ()
        let fanOut = workStore.BeginOperation "dispatch"

        try
            // `Dispatch` never throws: a plugin whose executor has stopped drops the event,
            // and the remaining recipients still receive it.
            for p in registeredPlugins do
                p.Dispatch event
        finally
            workStore.EndOperation fanOut

    /// Dispatch a re-run's change to its plugin alone, which is that plugin's business and no
    /// other's (AUTOMATION-1726). An operation of its own, as a fan-out is. It takes a `Rerun`,
    /// so the one-plugin dispatch exists only for a re-run resolved to a registered plugin.
    let rerunDispatch (rerun: Rerun) =
        touchActivity ()
        let delivery = workStore.BeginOperation "dispatch"

        try
            rerun.Target.Dispatch(PluginFramework.DispatchFileChanged rerun.Refire)
        finally
            workStore.EndOperation delivery

    /// Install the read-only project-graph accessor exposed to every plugin via
    /// `PluginCtx.ProjectGraph`. The daemon calls this once, with closures over its
    /// live `ProjectGraph`, before registering plugins.
    member _.SetProjectGraph(accessor: PluginFramework.ProjectGraphAccessor) = projectGraphAccessor <- accessor

    /// Install how a replayed check is turned into a real one (`PluginHostServices.DemandCheck`).
    member _.SetCheckDemand(demand: FileCheckResult -> Async<FileCheckResult option>) = checkDemand <- demand

    /// Install how the nightly shadow's spot-check gets a live check (`Recheck`).
    member _.SetRecheck(live: ReferencesShadowReport.Recheck) = recheck <- live

    /// A live check of a file under its options, never from a filed check record, for the nightly
    /// shadow's spot-check (AUTOMATION-1816 step 2b). Reads the installed check at each call, so a
    /// plugin may be wired to it before the daemon installs its pipeline's. Not counted as any plugin's demand.
    member _.Recheck(file: AbsFilePath, options: FSharp.Compiler.CodeAnalysis.FSharpProjectOptions) =
        recheck file options

    /// Each plugin's demanded live checks so far, as `name n` pairs by name, comma-separated;
    /// empty when none demanded any (AUTOMATION-1482).
    member _.DemandTally: string =
        demandsByPlugin
        |> Seq.sortBy _.Key
        |> Seq.map (fun pair -> $"%s{pair.Key} %d{pair.Value}")
        |> String.concat ", "

    /// This session's lane of its host's process scheduler; `None` for a per-worktree daemon.
    member _.Processes: WorkScheduler.Lane option = processes

    /// The bound on the `FileChecked` results this host's plugins hold at once (ADR-054).
    /// A producer takes a place with `Hold` and publishes with `EmitFileChecked(result, place)`.
    member _.LiveResults: LiveResults.Bound = liveResults

    /// Register a declarative framework-managed plugin handler.
    member this.RegisterHandler<'State, 'Msg>(handler: PluginFramework.PluginHandler<'State, 'Msg>) =
        let services: PluginFramework.PluginHostServices =
            { Checker = checker
              RepoRoot = repoRoot
              ReportStatus =
                fun name status ->
                    setPluginStatus name status
                    let nameStr = PluginFramework.PluginName.value name

                    Logging.debug
                        nameStr
                        (match status with
                         | Idle -> "Idle"
                         | Running _ -> "Running"
                         | Completed _ -> "Completed"
                         | Failed(e, _, _) -> $"Failed: %s{e.Substring(0, min 80 e.Length)}")
              ReportErrors =
                fun name file entries -> ledger.Report(PluginFramework.PluginName.value name, file, entries)
              ClearErrors = fun name file -> ledger.Clear(PluginFramework.PluginName.value name, file)
              ClearPlugin = fun name -> ledger.ClearPlugin(PluginFramework.PluginName.value name)
              EmitBuildCompleted = fun result -> dispatchToAll (PluginFramework.DispatchBuildCompleted result)
              EmitTestRunStarted = fun started -> dispatchToAll (PluginFramework.DispatchTestRunStarted started)
              EmitTestProgress =
                fun progress ->
                    noteProgress (PluginFramework.PluginName.value handler.Name)
                    dispatchToAll (PluginFramework.DispatchTestProgress progress)
              EmitTestRunCompleted = fun completed -> dispatchToAll (PluginFramework.DispatchTestRunCompleted completed)
              EmitCommandCompleted = fun result -> dispatchToAll (PluginFramework.DispatchCommandCompleted result)
              RegisterCommand = fun (name, schema, handler) -> commands[name] <- (schema, handler)
              TaskCache = taskCache
              StartSubtask =
                fun name key label -> activity.StartSubtask(PluginFramework.PluginName.value name, key, label)
              UpdateSubtask =
                fun name key label -> activity.UpdateSubtask(PluginFramework.PluginName.value name, key, label)
              EndSubtask = fun name key -> this.EndSubtask(PluginFramework.PluginName.value name, key)
              ReportProgress = fun name -> noteProgress (PluginFramework.PluginName.value name)
              AwaitAdmission = fun name -> awaitAdmission (PluginFramework.PluginName.value name)
              Log =
                fun name msg ->
                    let nameStr = PluginFramework.PluginName.value name
                    activity.Log(nameStr, msg)
                    Logging.info nameStr msg
              SetNextTerminalOutcome =
                fun name outcome -> activity.SetNextTerminalOutcome(PluginFramework.PluginName.value name, outcome)
              FcsSuppressedCodes = fcsSuppressedCodes
              Processes = processes
              // Each closure re-reads the mutable holder per call, so a plugin
              // registered before the daemon installed the live graph still sees it.
              ProjectGraph =
                // Plugins observe the model this host publishes, whoever supplied the graph.
                { ObserveModel = fun () -> workStore.Snapshot.ProjectModel
                  ObserveCheckableFiles = fun () -> workStore.Snapshot.ProjectModelFiles
                  ObserveProjectInputs = fun () -> workStore.Snapshot.ProjectModelInputs
                  ObserveProjectOptions = fun () -> workStore.Snapshot.ProjectModelOptions
                  GetAllProjects = fun () -> projectGraphAccessor.GetAllProjects()
                  GetTransitiveDependentProjects = fun p -> projectGraphAccessor.GetTransitiveDependentProjects p
                  GetProjectReferences = fun p -> projectGraphAccessor.GetProjectReferences p
                  GetCanonicalDllPath = fun p -> projectGraphAccessor.GetCanonicalDllPath p
                  GetProjectsForFile = fun file -> projectGraphAccessor.GetProjectsForFile file }
              StartAsync = Async.Start
              ClaimOrQueueSharedRun =
                fun key start ->
                    sharedRunScheduler.ClaimOrQueue(PluginFramework.PluginName.value handler.Name, key, start)
              ReleaseSharedRun = fun key state -> sharedRunScheduler.Release(key, state)
              DemandCheck =
                fun result ->
                    let name = PluginFramework.PluginName.value handler.Name
                    demandsByPlugin.AddOrUpdate(name, 1, fun _ n -> n + 1) |> ignore

                    Logging.debug
                        name
                        $"demanded a live check of %s{AbsFilePath.value result.File}: no cached answer for its replay"

                    checkDemand result }

        let plugin = PluginFramework.registerHandlerWithOwner workStore services handler

        if registeredPlugins |> Seq.exists (fun p -> p.Name = plugin.Name) then
            Logging.warn
                "plugin-host"
                $"Plugin name '%s{PluginFramework.PluginName.value plugin.Name}' is already registered — commands and status may be overwritten"

        setPluginStatus plugin.Name Idle
        registeredPlugins.Add(plugin)

    /// Register a command the host itself answers, under `name`, beside the plugins' commands.
    member internal _.RegisterHostCommand(name: string, schema: Plugin.ReplySchema, handler: CommandHandler) =
        commands[name] <- (schema, handler)

    /// Register a preprocessor (runs before events are dispatched).
    member _.RegisterPreprocessor(preprocessor: IFsHotWatchPreprocessor) =
        setStatus preprocessor.Name Idle
        lock preprocessors (fun () -> preprocessors.Add(preprocessor))

    /// The registered preprocessors' names, in run order.
    member _.PreprocessorNames() : string list =
        preprocessorsSnapshot () |> List.map (fun p -> p.Name)

    /// Run all preprocessors on the given files, in registration order. Each pass is
    /// offered the files plus every file an earlier pass rewrote, so a formatter
    /// registered last formats what a generator produced.
    ///
    /// Each preprocessor's status line is its own evidence — `formatted 0 of 12 files —
    /// dotnet fantomas 7.0.5 (pinned in .config/dotnet-tools.json)` — and a pass that
    /// could not run (`Error`) or threw is a FAILED status carrying the reason, so it can
    /// never be read as "nothing needed rewriting".
    /// A pass that ran but could not process some files (a formatter that cannot parse
    /// one) is FAILED too, naming each file repository-relative with the tool's reason.
    ///
    /// `kind` decides what a rewrite means: under `Judge` (a scan) a rewritten file FAILS
    /// the pass, and that failure stands through every `Apply` pass until a later scan
    /// rewrites nothing (`PreprocessPass`).
    member _.RunPreprocessorsFor(kind: PreprocessPass, files: string list) : PreprocessorsRun =
        // The pass, and each preprocessor inside it, is owned host work until its outcome
        // is published: the host is not at rest while a formatter is rewriting files.
        let pass = workStore.BeginOperation "preprocessors"

        try
            let mutable modifiedFiles = []
            let mutable lines = []
            let mutable evidence = []
            let mutable refused = []
            let mutable failures = []

            for preprocessor in preprocessorsSnapshot () do
                let operation = workStore.BeginOperation preprocessor.Name

                try
                    let startedAt = System.DateTime.UtcNow
                    setStatus preprocessor.Name (Running(since = startedAt))
                    // Parsed here, once: a preprocessor is offered only the repository's own
                    // files (`RepoFiles`), never a package source a project compiles in from
                    // the shared NuGet cache, a file behind a link out of the tree, an ignored
                    // file or build output.
                    let offered = RepoFiles.parseAll repoRoot (files @ modifiedFiles)

                    // MGA-ERROR-REPORT-001:ok — a throwing preprocessor becomes a Failed status and a `Refused` entry
                    try
                        match preprocessor.Process offered repoRoot with
                        | Result.Ok result ->
                            modifiedFiles <- result.Modified @ modifiedFiles
                            let finishedAt = System.DateTime.UtcNow

                            let summary = passSummary preprocessor.Name result

                            lines <- summary :: lines
                            evidence <- result.Evidence :: evidence
                            let standing = standingRewrites kind preprocessor.Name result.Modified

                            // The status summary is what `check` prints and verdict.json records
                            // for a failed plugin, so it names the scan's rewrites and the remedy.
                            let summary =
                                match standing with
                                | [] -> summary
                                | rewritten -> summary + scanRewroteClause repoRoot (List.map fst rewritten)

                            match result.Failures, standing with
                            | [], [] ->
                                setStatus
                                    preprocessor.Name
                                    (Completed(finishedAt, RunVerdict.create summary (finishedAt - startedAt)))
                            | failed, rewritten ->
                                // A file the pass could not process has not been shown to be
                                // formatted: the pass FAILED, naming every such file, never
                                // "rewrote 0 of N". Its rewrites above still stand. So did a
                                // file a scan had to rewrite (`PreprocessPass.Judge`).
                                failures <- failures @ failed

                                let reason = describeFailures repoRoot (failed @ rewritten)

                                Logging.error preprocessor.Name $"%s{summary}: %s{reason}"

                                workStore.FailOperation(operation, System.InvalidOperationException(summary))
                                |> ignore

                                setStatus
                                    preprocessor.Name
                                    (Failed(reason, finishedAt, RunVerdict.create summary (finishedAt - startedAt)))
                        | Result.Error reason ->
                            let finishedAt = System.DateTime.UtcNow
                            let summary = $"%s{preprocessor.Name} refused: %s{reason}"
                            refused <- (preprocessor.Name, reason) :: refused
                            Logging.error preprocessor.Name summary

                            workStore.FailOperation(operation, System.InvalidOperationException(summary))
                            |> ignore

                            setStatus
                                preprocessor.Name
                                (Failed(reason, finishedAt, RunVerdict.create summary (finishedAt - startedAt)))
                    with ex ->
                        let finishedAt = System.DateTime.UtcNow
                        refused <- (preprocessor.Name, ex.Message) :: refused
                        workStore.FailOperation(operation, ex) |> ignore

                        setStatus
                            preprocessor.Name
                            (Failed(
                                ex.ToString(),
                                finishedAt,
                                RunVerdict.create $"preprocessor failed: %s{ex.Message}" (finishedAt - startedAt)
                            ))
                finally
                    workStore.EndOperation operation

            { Modified = modifiedFiles |> List.distinct
              Lines = List.rev lines
              Evidence = List.rev evidence
              Refused = List.rev refused
              Failures = failures }
        finally
            workStore.EndOperation pass

    /// A save's change batch, or `fshw format`: rewriting is what was asked for.
    member this.RunPreprocessors(files: string list) : PreprocessorsRun =
        this.RunPreprocessorsFor(PreprocessPass.Apply, files)

    /// A scan, which `check` forces before it grades: a rewritten file fails its pass.
    member this.JudgePreprocessors(files: string list) : PreprocessorsRun =
        this.RunPreprocessorsFor(PreprocessPass.Judge, files)

    /// Emit a file change event to all registered plugins.
    ///
    /// Side effect on the live coverage set: each changed source/project file is
    /// removed from `checkedFiles` so it counts as unchecked until its next
    /// successful FULL check re-adds it (via `EmitFileChecked`). A `SolutionChanged`
    /// can add, remove, or retarget projects — invalidating every file's options —
    /// so nothing is treated as known-checked until the following re-scan re-adds
    /// each file. Clearing the whole set also prevents removed files from lingering.
    ///
    /// A broadcast, for what changed on disk: internal, so no consumer of the library can re-fire
    /// a plugin through it. A re-run of one plugin goes through `RerunPlugin`, which reaches that
    /// plugin alone (AUTOMATION-1726, AUTOMATION-1739).
    member internal _.EmitFileChanged(change: FileChangeKind) =
        match change with
        | SourceChanged files
        | ProjectChanged files ->
            for f in files do
                checkedFiles.TryRemove(AbsFilePath.create f) |> ignore
        | SolutionChanged -> checkedFiles.Clear()

        dispatchToAll (PluginFramework.DispatchFileChanged change)

    /// Emit a build completed event to all registered plugins.
    member _.EmitBuildCompleted(result: BuildResult) =
        dispatchToAll (PluginFramework.DispatchBuildCompleted result)

    /// Report errors to the ledger on behalf of a named source (e.g., "fcs").
    member _.ReportErrors(pluginName: string, filePath: string, entries: ErrorEntry list, ?version: int64) =
        ledger.Report(pluginName, filePath, entries, ?version = version)

    /// Clear errors in the ledger for a named source + file.
    member _.ClearErrors(pluginName: string, filePath: string, ?version: int64) =
        ledger.Clear(pluginName, filePath, ?version = version)

    /// clear a file's findings from EVERY plugin, not one.
    ///
    /// For a file that no longer exists there is no such thing as a per-plugin
    /// answer: the path is gone, so every finding keyed to it is about nothing.
    /// Clearing only one plugin's view (which is what the removed-file path used
    /// to do, for `fcs` alone) leaves the others reporting a parse failure in a
    /// file that cannot be opened — a permanently red gate about code that does
    /// not exist, recoverable only by stopping the daemon.
    ///
    /// Reads the plugin names OUT OF THE LEDGER rather than from the registered
    /// plugin list. The ledger is keyed by whatever name reported, so asking the
    /// registry instead would clear only what happens to be registered right now
    /// — and would clear nothing at all in any context where findings outlive
    /// their reporter. The findings themselves are the authority on who reported
    /// them.
    member _.ClearFilesEverywhere(filePaths: string list) =
        if not filePaths.IsEmpty then
            let wanted = Set.ofList filePaths
            let all = ledger.GetAll()

            for KeyValue(file, entries) in all do
                if wanted.Contains file then
                    for (pluginName, _) in entries do
                        ledger.Clear(pluginName, file)

    /// Remove diagnostics keyed to repository files that no longer exist.
    ///
    /// Keys outside the repository and angle-bracket pseudo-keys (for example
    /// `<build>`) are opaque plugin identities, not files owned by this host.
    /// Relative keys are repository-relative file paths. The ledger revision in
    /// the snapshot makes deletion conditional: a report that arrives while the
    /// filesystem is inspected survives the atomic compare-and-remove.
    member internal _.PruneVanishedErrors(fileExists: string -> bool) =
        let tryRepoFile (key: string) =
            if
                key.StartsWith("<", System.StringComparison.Ordinal)
                && key.EndsWith(">", System.StringComparison.Ordinal)
            then
                None
            else
                try
                    let fullPath =
                        if System.IO.Path.IsPathRooted(key) then
                            System.IO.Path.GetFullPath(key)
                        else
                            System.IO.Path.GetFullPath(key, normalizedRepoRoot)

                    let relative = System.IO.Path.GetRelativePath(normalizedRepoRoot, fullPath)

                    if
                        relative = ".."
                        || relative.StartsWith(
                            $"..%c{System.IO.Path.DirectorySeparatorChar}",
                            System.StringComparison.Ordinal
                        )
                        || System.IO.Path.IsPathRooted(relative)
                    then
                        None
                    else
                        Some fullPath
                with
                | :? System.ArgumentException
                | :? System.NotSupportedException
                | :? System.IO.PathTooLongException -> None

        let snapshots = ledger.SnapshotKeys()

        let existence =
            snapshots
            |> Seq.map (fun snapshot -> snapshot.File)
            |> Seq.distinct
            |> Seq.choose (fun key -> tryRepoFile key |> Option.map (fun fullPath -> key, fileExists fullPath))
            |> Map.ofSeq

        let vanished =
            snapshots
            |> List.filter (fun snapshot -> Map.tryFind snapshot.File existence = Some false)

        ledger.PruneIfCurrent(vanished)

    /// Single-file convenience over `ClearFilesEverywhere`.
    member this.ClearFileEverywhere(filePath: string) = this.ClearFilesEverywhere [ filePath ]

    /// Emit a file checked event to all registered plugins.
    ///
    /// Side effect on the live coverage set: a FULL check result adds the file to
    /// `checkedFiles`. A ParseOnly/aborted check does NOT count as checked — the
    /// file stays unchecked until a full check succeeds.
    member _.EmitFileChecked(result: FileCheckResult) =
        match result.CheckResults with
        // A replay is a completed check of exactly these inputs (ADR-059 §17).
        | FullCheck _
        | Replayed _ -> checkedFiles[result.File] <- ()
        | ParseOnly _ -> ()

        dispatchToAll (PluginFramework.DispatchFileChecked result)

    /// `EmitFileChecked`, holding `place` (from `LiveResults.Hold`) until every plugin that
    /// subscribes has committed the result or failed it (ADR-054). With no subscriber the
    /// place is given back at once. A plugin that refuses the event, because its executor
    /// has stopped, holds nothing, and the remaining plugins still receive it.
    member _.EmitFileChecked(result: FileCheckResult, place: LiveResults.Place) =
        match result.CheckResults with
        // A replay is a completed check of exactly these inputs (ADR-059 §17).
        | FullCheck _
        | Replayed _ -> checkedFiles[result.File] <- ()
        | ParseOnly _ -> ()

        touchActivity ()
        let fanOut = workStore.BeginOperation "dispatch"
        let completions = ResizeArray<System.Threading.Tasks.Task>()

        try
            for p in registeredPlugins do
                try
                    p.DispatchTracked(PluginFramework.DispatchFileChecked result)
                    |> Option.iter (fun receipt -> completions.Add receipt.Completion)
                with failure ->
                    Logging.error
                        (PluginFramework.PluginName.value p.Name)
                        $"refused a dispatched event: %s{failure.Message}"
        finally
            place.ReleaseWhen(List.ofSeq completions)
            workStore.EndOperation fanOut

    /// True if `file` currently holds a valid FULL type-check result (i.e. a
    /// `FullCheck` was emitted for it via `EmitFileChecked` and it hasn't been
    /// invalidated by a subsequent `EmitFileChanged`). The daemon's
    /// `GetUncheckedCount` is `registered files minus those for which this is
    /// true`.
    member _.IsFileChecked(file: AbsFilePath) : bool = checkedFiles.ContainsKey(file)

    /// Count of files that currently hold a valid FULL type-check result.
    /// Diagnostic counterpart to `IsFileChecked`.
    member _.CheckedFileCount() : int = checkedFiles.Count

    /// Emit a batch-checked event to all registered plugins. Fired by the
    /// daemon once after a defined cohort of `FileChecked` events has finished
    /// (boot scan or in-session debounce batch).
    member _.EmitBatchChecked(batch: BatchChecked) =
        dispatchToAll (PluginFramework.DispatchBatchChecked batch)

    /// `EmitFileChanged` on behalf of `consumers`: the work it sets off is theirs, and
    /// cooperative-safe runs among it are cancelled once all of them have gone.
    member internal this.EmitFileChangedFor(consumers: PluginWorkOwner.ConsumerLeases, change: FileChangeKind) =
        PluginWorkOwner.ConsumerLeases.onBehalfOf consumers (fun () -> this.EmitFileChanged change)

    /// `EmitFileChecked` on behalf of `consumers` (see `EmitFileChangedFor`).
    member internal this.EmitFileCheckedFor(consumers: PluginWorkOwner.ConsumerLeases, result: FileCheckResult) =
        PluginWorkOwner.ConsumerLeases.onBehalfOf consumers (fun () -> this.EmitFileChecked result)

    /// `EmitFileChecked(result, place)` on behalf of `consumers` (see `EmitFileChangedFor`).
    member internal this.EmitFileCheckedFor
        (consumers: PluginWorkOwner.ConsumerLeases, result: FileCheckResult, place: LiveResults.Place)
        =
        PluginWorkOwner.ConsumerLeases.onBehalfOf consumers (fun () -> this.EmitFileChecked(result, place))

    /// `EmitBatchChecked` on behalf of `consumers` (see `EmitFileChangedFor`).
    member internal this.EmitBatchCheckedFor(consumers: PluginWorkOwner.ConsumerLeases, batch: BatchChecked) =
        PluginWorkOwner.ConsumerLeases.onBehalfOf consumers (fun () -> this.EmitBatchChecked batch)

    /// Emit the start of a test run to all registered plugins.
    member _.EmitTestRunStarted(started: TestRunStarted) =
        dispatchToAll (PluginFramework.DispatchTestRunStarted started)

    /// Emit progress for a running test run (one or more groups just completed).
    member _.EmitTestProgress(progress: TestProgress) =
        dispatchToAll (PluginFramework.DispatchTestProgress progress)

    /// Emit the end of a test run.
    member _.EmitTestRunCompleted(completed: TestRunCompleted) =
        dispatchToAll (PluginFramework.DispatchTestRunCompleted completed)

    /// Emit a command completed event to all registered plugins.
    member _.EmitCommandCompleted(result: CommandCompletedResult) =
        dispatchToAll (PluginFramework.DispatchCommandCompleted result)

    /// Run a registered command by name. Returns None if the command is unknown.
    member this.RunCommand(name: string, args: string array) : Async<string option> =
        async {
            let! reply = this.RunCommandReply(name, args)
            return reply |> Option.map snd
        }

    /// `RunCommand`, with the schema the command declares its reply has.
    member _.RunCommandReply(name: string, args: string array) : Async<(Plugin.ReplySchema * string) option> =
        async {
            match commands.TryGetValue(name) with
            | true, (schema, handler) ->
                let! result = handler args
                return Some(schema, result)
            | false, _ -> return None
        }

    /// Get the status of a specific plugin by name.
    member _.GetStatus(pluginName: string) : PluginStatus option =
        readStatuses () |> Map.tryFind pluginName

    /// Get all plugin statuses as an immutable map.
    member _.GetAllStatuses() : Map<string, PluginStatus> = readStatuses ()

    /// Each registered plugin's event subscriptions, by name: what can make it run.
    member internal _.RegisteredSubscriptions() : Map<string, PluginFramework.PluginSubscriptions> =
        registeredPlugins
        |> Seq.map (fun p -> PluginFramework.PluginName.value p.Name, p.Subscriptions)
        |> Map.ofSeq

    /// How long the `Running since` interval of `pluginName` has run, and how long since it
    /// last made progress or that it waits for admission, in awake time: time the box slept is not counted
    /// (AUTOMATION-1489). `None` when `since` is not the plugin's current interval.
    member _.RunningClockOf(pluginName: string, since: System.DateTime) : RunningClock option =
        match Map.tryFind pluginName (System.Threading.Volatile.Read(&runningAwake)) with
        | Some(stamped, startedAt) when stamped = since ->
            Some(
                RunningStamp.clockAt
                    (awakeNow ())
                    { Plugin = pluginName
                      StartedAt = startedAt
                      Phase = phaseOf pluginName startedAt }
            )
        | _ -> None

    /// The plugin's age in awake time (`RunningClockOf`) when it is Running.
    member this.RunningAwakeAge(pluginName: string) : System.TimeSpan option =
        match this.GetStatus pluginName with
        | Some(Running since) -> this.RunningClockOf(pluginName, since) |> Option.map _.Age
        | _ -> None

    /// Every Running plugin with when its run began and last made progress on the awake clock:
    /// the stamps the status reply's ages are read from, so the wedge monitor that judges these and
    /// `fshw status` read one age. Statuses are read before stamps, and a stamp is written
    /// before its status is published, so a Running plugin always has one; at worst it is
    /// a newer run's, which is younger.
    member _.RunningStamps() : RunningStamp list =
        let running = readStatuses ()
        let stamps = System.Threading.Volatile.Read(&runningAwake)

        running
        |> Map.toList
        |> List.choose (fun (name, status) ->
            match status, Map.tryFind name stamps with
            | Running _, Some(_, startedAt) ->
                Some
                    { Plugin = name
                      StartedAt = startedAt
                      Phase = phaseOf name startedAt }
            | _ -> None)

    /// Test seam: hold the status write lock on another thread until `release` is set,
    /// and return once it is held — a writer that cannot finish, for proving that reads
    /// do not wait for one.
    member internal _.HoldStatusWritesForTest(release: System.Threading.ManualResetEventSlim) =
        // `try/finally`, not `use`: this seam must not add a null-check branch to the
        // file's coverage that no test can take.
        let held = new System.Threading.ManualResetEventSlim(false)

        try
            let holder =
                System.Threading.Thread(
                    (fun () ->
                        lock statusGate (fun () ->
                            held.Set()
                            release.Wait())),
                    IsBackground = true
                )

            holder.Start()
            held.Wait()
        finally
            held.Dispose()

    /// The most recent host activity on the awake clock (`HostClock.awakeUtc`), never a time
    /// of day: an event dispatch or a plugin status transition. Idle-exit measures idleness from it and the wedge
    /// diagnostic reports how long the host has been quiet. Rest is never read from
    /// it: an event emitted but not yet processed is already owned in `WorkSnapshot`.
    member _.LastActivityAt() : System.DateTime =
        System.DateTime(System.Threading.Volatile.Read(&lastActivityAtTicks), System.DateTimeKind.Utc)

    /// The one immutable publication of owned work. Pin it once to answer several
    /// questions about the same instant.
    member internal _.WorkSnapshot: PluginWorkOwner.HostSnapshot = workStore.Snapshot

    /// The store behind `WorkSnapshot`. The daemon's scan and change-batch supervisors
    /// publish their rows into it, so one publication answers for them and the plugins.
    member internal _.WorkStore: PluginWorkOwner.Store = workStore

    /// True if the publication holds any owned work: an admitted event not yet
    /// committed, a queued command, an exclusive run from claim until its result is
    /// committed, or a host operation (dispatch fan-out, preprocessor pass).
    member _.AnyPluginBusy() : bool = workStore.Snapshot.IsBusy

    /// The plugins holding an exclusive run right now (`PluginCtx.RunExclusive`),
    /// counting a finished run whose result fold has not committed.
    member _.ExclusiveHolders() : string list = workStore.Snapshot.ExclusiveHolders

    /// WHICH plugins and host operations own work, from the same publication as
    /// `AnyPluginBusy`, so a `WaitForComplete` that times out can say what blocked it.
    member _.BusyPluginNames() : string list = workStore.Snapshot.BusyNames

    /// Total events every plugin has committed. The stall detector compares this
    /// across polls: if it moved, work is being done, whatever the busy set looks like.
    member _.CompletedDispatches() : int64 = workStore.Snapshot.CompletedEvents

    /// Plugins whose executor has stopped, with the fault that stopped it. The fault
    /// stays after the plugin's last live worker settles: no busy work is not evidence
    /// of a healthy executor. Empty in every healthy daemon.
    member _.FaultedPlugins() : (string * exn) list = workStore.Snapshot.ExecutorFaults

    /// Every failure the publication records: failed events, commits and exclusive
    /// runs, executor faults, and failed host operations.
    member _.FailedWork() : (string * exn) list = workStore.Snapshot.Faults

    /// Failed host operations, such as a refused preprocessor pass.
    member _.FailedOperations() : (string * exn) list = workStore.Snapshot.OperationFaults

    member _.StartSubtask(pluginName: string, key: string, label: string) =
        activity.StartSubtask(pluginName, key, label)

    member _.UpdateSubtask(pluginName: string, key: string, label: string) =
        activity.UpdateSubtask(pluginName, key, label)

    member _.EndSubtask(pluginName: string, key: string) =
        activity.EndSubtask(pluginName, key)
        noteProgress pluginName

    /// Note that `pluginName` just made progress: its run is not wedged as of now.
    member _.NoteProgress(pluginName: string) = noteProgress pluginName

    /// Note that the daemon's scan just finished checking a file. It belongs to no plugin, so
    /// it moves `LastProgressAt` alone: no plugin's silence is judged by it.
    member _.NoteScanProgress() = touchProgress ()

    /// The awake clock this host's stamps are taken on.
    member _.AwakeNow() : System.DateTime = awakeNow ()

    /// When any plugin or the scan last made progress, on the awake clock: a plugin started or
    /// ended a run, finished a subtask, reported a test result, or said so (`NoteProgress`), or
    /// the scan finished checking a file (`NoteScanProgress`). What a check's own waits are
    /// bounded from (`Ipc.WaitBound.WithoutProgress`). It is now for as long as a
    /// run waits for admission: a check that gave up on a queued build would lose its place (FSHW-218).
    member _.LastProgressAt() : System.DateTime =
        if admissionWaits.IsEmpty then
            System.DateTime(System.Threading.Volatile.Read(&lastProgressTicks), System.DateTimeKind.Utc)
        else
            awakeNow ()

    /// Append an activity log line and route to Logging.info.
    member _.LogActivity(pluginName: string, message: string) =
        activity.Log(pluginName, message)
        Logging.info pluginName message

    member _.SetSummary(pluginName: string, summary: string) =
        activity.SetSummary(pluginName, summary)

    member _.GetActivitySnapshot(pluginName: string) : PluginActivity.Snapshot = activity.GetSnapshot(pluginName)

    /// Build an IActivitySink bound to a plugin name. Used by the check pipeline.
    member this.ActivitySinkFor(pluginName: string) : PluginActivity.IActivitySink =
        { new PluginActivity.IActivitySink with
            member _.StartSubtask(key, label) =
                this.StartSubtask(pluginName, key, label)

            member _.UpdateSubtask(key, label) =
                this.UpdateSubtask(pluginName, key, label)

            member _.EndSubtask(key) = this.EndSubtask(pluginName, key)
            member _.Log(msg) = this.LogActivity(pluginName, msg)
            member _.SetSummary(s) = this.SetSummary(pluginName, s) }

    member _.GetSubtasks(pluginName: string) : Subtask list = activity.GetSubtasks(pluginName)

    member _.GetActivityTail(pluginName: string) : string list = activity.GetActivityTail(pluginName)

    member _.GetHistory(pluginName: string) : RunRecord list = activity.GetHistory(pluginName)

    /// The daemon's phase ledger, kept for verdict wall-time attribution — see `DaemonPhases`.
    member _.Phases: DaemonPhases.Ledger = phases

    /// Get all errors grouped by file path.
    member _.GetErrors() = ledger.GetAll()

    /// Get errors for a specific plugin only.
    member _.GetErrorsByPlugin(name) = ledger.GetByPlugin(name)

    /// Per-plugin error/warning counts from the ledger, in a single roundtrip.
    member _.GetDiagnosticCountsByPlugin() = ledger.GetCountsByPlugin()

    /// True if any failing entries exist (Error, or Warning when warningsAreFailures=true).
    member _.HasFailingReasons(warningsAreFailures: bool) =
        ledger.HasFailingReasons(warningsAreFailures)

    /// Get all failing entries grouped by file path, filtered by severity.
    member _.FailingReasons(warningsAreFailures: bool) =
        ledger.FailingReasons(warningsAreFailures)

    /// Event fired when any plugin's status changes.
    member _.OnStatusChanged = statusChanged.Publish

    /// The task-cache misses, by plugin and reason, since the last call (AUTOMATION-1607).
    member internal _.DrainTaskCacheMisses() : CheckCacheTally.MissTally = taskCacheMisses.Drain()

    /// Clear all task cache entries.
    member _.ClearTaskCache() =
        match taskCache with
        | Some c -> c.Clear()
        | None -> ()

    /// Clear task cache entries for a specific plugin.
    member _.ClearTaskCachePlugin(plugin: string) =
        match taskCache with
        | Some c -> c.ClearPlugin(plugin)
        | None -> ()

    /// The spelling the task cache knows a file by. Entries are keyed by the
    /// repo-relative identity (so they are portable between checkouts), so a caller
    /// naming a file by its absolute path must be translated before it can clear
    /// anything — otherwise `fshw cache clear --file=...` silently matches nothing.
    member private _.TaskCacheFileKey(file: string) =
        CachePathIdentity.ofPath repoRoot file |> CachePathIdentity.toKey

    /// Clear task cache entries for a specific file.
    member this.ClearTaskCacheFile(file: string) =
        match taskCache with
        | Some c -> c.ClearFile(this.TaskCacheFileKey file)
        | None -> ()

    /// Clear a specific plugin+file task cache entry.
    member this.ClearTaskCachePluginFile(plugin: string, file: string) =
        match taskCache with
        | Some c -> c.ClearPluginFile plugin (this.TaskCacheFileKey file)
        | None -> ()

    /// Register a FileCommandPlugin's parsed file pattern by plugin name.
    /// Used by `RerunFileCommandPlugin` to synthesize a fake file event whose
    /// path matches the plugin's filter.
    member _.RegisterFileCommandPattern(name: string, pattern: Watcher.FilePattern) =
        fileCommandPatterns[name] <- pattern

    /// Look up a registered FileCommandPlugin pattern by plugin name.
    member _.GetFileCommandPattern(name: string) : Watcher.FilePattern option =
        match fileCommandPatterns.TryGetValue(name) with
        | true, p -> Some p
        | false, _ -> None

    /// Force a plugin to re-run from a cleared task cache.
    ///
    /// A FileCommand plugin with a registered pattern gets a synthetic `FileChanged`
    /// whose path matches its pattern. Any other plugin subscribed to `FileChanged`
    /// (format-check) gets a `SourceChanged` over `sourceFiles ()` — the daemon's
    /// registered source set, the same files a cold scan would deliver — with its cache
    /// cleared first, so the run it produces is a fresh one over the real tree, not a replay.
    ///
    /// Either event goes to the named plugin ALONE (AUTOMATION-1726). A broadcast relied on
    /// every other subscriber answering from its task cache, and a build plugin at a
    /// daemon's start has nothing cached for its still-empty project graph: the start's
    /// re-run of a file command (ADR-074) set off `dotnet build` ahead of discovery, and the
    /// options evaluation it raced filed no record. Nothing changed on disk, so no other
    /// plugin has anything to do, and no file's check is unset by a re-run.
    ///
    /// Returns `Error` with the reason when nothing can be re-fired: no such plugin (a
    /// pattern included), a plugin that does not consume file changes (a FileCommand
    /// configured only with `afterTests`, a build-triggered plugin), a preprocessor (which
    /// has no cached state to refresh — `fshw format` re-runs it over every registered
    /// file), or a registered source set that is still empty. The caller waits for plugins
    /// to settle before inspecting status.
    member this.RerunPlugin
        (target: PluginFramework.PluginName, sourceFiles: unit -> string list)
        : Result<unit, string> =
        this.ResolveRerun(target, sourceFiles)
        |> Result.map (fun rerun ->
            this.ClearTaskCachePlugin(PluginFramework.PluginName.value rerun.Target.Name)
            rerunDispatch rerun)

    /// The `Rerun` for `target`, or why nothing can be re-fired (see `RerunPlugin`).
    member private this.ResolveRerun
        (target: PluginFramework.PluginName, sourceFiles: unit -> string list)
        : Result<Rerun, string> =
        let name = PluginFramework.PluginName.value target

        let registered =
            registeredPlugins
            |> Seq.tryFind (fun p -> PluginFramework.PluginName.value p.Name = name)

        let isPreprocessor =
            preprocessorsSnapshot () |> List.exists (fun p -> p.Name = name)

        match this.GetFileCommandPattern(name), registered with
        | Some pattern, Some p ->
            Result.Ok
                { Target = p
                  Refire = SourceChanged [ Watcher.FilePattern.syntheticPath normalizedRepoRoot pattern ] }
        | Some _, None ->
            Result.Error
                $"'%s{name}' has a registered file pattern but no registered plugin of that name, so there is nothing to re-run"
        | None, Some p when p.Subscriptions.Contains PluginFramework.SubscribeFileChanged ->
            match sourceFiles () with
            | [] ->
                Result.Error
                    $"Plugin '%s{name}' consumes file changes, but no source files are registered yet — run `fshw scan` first"
            | files ->
                Result.Ok
                    { Target = p
                      Refire = SourceChanged files }
        | None, Some _ ->
            Result.Error
                $"Plugin '%s{name}' has no registered file pattern and does not consume file changes, so there is no event to re-fire (only FileCommand plugins with a pattern and FileChanged subscribers support rerun)"
        | None, None when isPreprocessor ->
            Result.Error
                $"'%s{name}' is a preprocessor, not a plugin: it keeps no cached state to refresh — `fshw format` re-runs it over every registered file and reports what ran"
        | None, None -> Result.Error $"Plugin '%s{name}' has no registered file pattern and is not a registered plugin"

    /// Tear down all plugins that have a Teardown function.
    member _.Teardown() =
        for p in registeredPlugins do
            match p.Teardown with
            | Some teardown ->
                // Plugin Teardown is a third-party-extension boundary; the broad
                // catch keeps one misbehaving plugin from preventing the rest from
                // cleaning up. Logged as ex.ToString() so the type and stack trace
                // survive for diagnosing the offending plugin.
                try
                    teardown ()
                with ex ->
                    Logging.error (PluginFramework.PluginName.value p.Name) $"Teardown failed: %s{ex.ToString()}"
            | None -> ()

        fileCommandPatterns.Clear()


/// Curried construction of a `PluginHost` with no reporters, task cache or suppressed codes.
[<RequireQualifiedAccess>]
module PluginHost =
    let create (checker: FSharpChecker) (repoRoot: string) = PluginHost(checker, repoRoot)

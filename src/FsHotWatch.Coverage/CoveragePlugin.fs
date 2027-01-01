module FsHotWatch.Coverage.CoveragePlugin

open FsHotWatch.ErrorLedger
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open CoverageRatchet.Cobertura
open CoverageRatchet.Thresholds
open CoverageRatchet.Ratchet
// Last, so its `judge`, `Passed` and `Failed` shadow CoverageRatchet's.
open FsHotWatch.Coverage.Judgement

/// One floors file and the reports it grades. A repository whose test projects measure
/// different modules keeps one floors file per project, and a check grades every set.
type FloorSet =
    {
        /// The coverage-ratchet floors file.
        ConfigPath: string
        /// Where a check reads the reports these floors grade.
        Reports: CoverageReports
    }

/// The run whose reports a check reads: when it started (a named report older than
/// that was not written by it) and its id (a run-scoped report lives in its directory).
/// For a run the task cache replayed it is the run that was repeated, never the replay,
/// which wrote nothing.
type OwedRun =
    { StartedAt: System.DateTime
      RunId: System.Guid }

[<NoComparison; NoEquality>]
type CoverageMsg =
    | CheckDone of judgement: CoverageJudgement * elapsed: System.TimeSpan
    /// A `coverage-ratchet` IPC command asking the MAILBOX to rewrite the
    /// thresholds config. The rewrite runs under the SAME "coverage-check"
    /// exclusive slot as a check, because a check READS the config the ratchet
    /// rewrites, so running the two concurrently would let them race. `reply`
    /// carries the outcome back to the awaiting IPC command; every path must
    /// resolve it.
    | RatchetRequested of cfgPath: string * reply: System.Threading.Tasks.TaskCompletionSource<string>
    /// Completion of a `RatchetRequested` run — reports the terminal status
    /// (the framework reported Running at the claim).
    | RatchetDone of message: string * elapsed: System.TimeSpan

/// What the plugin carries between events.
///
/// `Owed` exists because the "coverage-check" key is held from the claim until the
/// run's RESULT FOLD commits — not until the worker finishes. A `TestRunCompleted`
/// folded in that window has its claim refused while no check is live, and a refused
/// trigger that is merely logged is work that silently vanishes: nothing re-requests
/// it, so the latest test run's coverage is never judged. A refused claim keeps the
/// trigger here and the fold that holds the key drains it.
type CoverageState =
    {
        /// The last COMMITTED check verdict — the answer `coverage-status` gives.
        /// `None` until a check has run; a ratchet rewrite never touches it.
        LastCheckPassed: bool option
        /// The scope of a trigger whose claim was refused, newest wins. A check reads
        /// whatever Cobertura XML is on disk when it runs, which is the newest run's
        /// output, so the newest run's scope is the one that describes what it reads.
        /// Cleared the moment a check for it is claimed.
        Owed: (RunScope * OwedRun) option
        /// For each run announced and not yet completed (`TestRunStarted`), by the id it
        /// was announced under: the run whose reports its completion is judged on.
        Started: Map<System.Guid, OwedRun>
    }

[<RequireQualifiedAccess>]
module CoverageState =

    /// No check has run and nothing is owed.
    let initial =
        { LastCheckPassed = None
          Owed = None
          Started = Map.empty }

/// Wait this many milliseconds between two looks for a report: `Async.Sleep`, or a test's own.
type internal Pause = int -> Async<unit>

let private pollForFiles (pause: Pause) (searchDir: string) (maxAttempts: int) (delayMs: int) =
    async {
        let mutable result = []
        let mutable attempt = 0

        while List.isEmpty result && attempt < maxAttempts do
            let files = findCoverageFiles searchDir

            if not (List.isEmpty files) then
                result <- files
            else
                do! pause delayMs
                attempt <- attempt + 1

        return result
    }

/// One coverage check: find this run's Cobertura output, judge it, and gate the raw
/// result by the scope the run PROVED.
let private checkWork (pause: Pause) (sets: FloorSet list) (scope: RunScope) (run: OwedRun) =
    async {
        let checkStarted = System.DateTime.UtcNow
        let judgements = ResizeArray()

        for set in sets do
            let reports = reportsForRun run.RunId set.Reports

            let! found =
                match reports with
                | CoverageReports.SearchUnder dir -> pollForFiles pause dir 50 100
                // Named: `reportsForRun` has already resolved a run-scoped set to these.
                | _ -> async { return [] }

            judgements.Add(set.ConfigPath, judge set.ConfigPath reports scope run.StartedAt found)

        let judgement = combine (List.ofSeq judgements)

        // No baseline to refresh here: the TestPrune DB is the coverage
        // high-watermark, ingested (max-merged across projects) per run, and emits
        // the shared cobertura.
        return CheckDone(judgement, System.DateTime.UtcNow - checkStarted)
    }

/// Launch a check for a run of `scope` that started at `runStartedAt`, returning what
/// the launch leaves OWED.
///
/// A claim the framework accepted owns the trigger, so nothing is owed. A refused one
/// means "coverage-check" is held — by a live check, or by a finished check whose
/// result fold has not committed yet (`SlotHolder.Fold`).
/// Either way the holder's fold drains what is kept here, so the trigger waits rather
/// than disappearing.
let private startCheck
    (pause: Pause)
    (ctx: PluginCtx<CoverageMsg>)
    (sets: FloorSet list)
    (scope: RunScope)
    (run: OwedRun)
    : (RunScope * OwedRun) option =
    let launchedAt = System.DateTime.UtcNow

    // A check that throws (a report that is not Cobertura, a floor file that cannot be
    // loaded) still folds: as an unreadable verdict, which is red, and which drains a
    // trigger retained behind it exactly as any other verdict does.
    let work =
        checkWork pause sets scope run
        |> PluginWork.onFailure (fun failure ->
            CheckDone(
                Judged(Unreadable $"the coverage check faulted: %s{failure.GetType().Name}: %s{failure.Message}"),
                System.DateTime.UtcNow - launchedAt
            ))

    match ctx.RunExclusive "coverage-check" work with
    | Claimed -> None
    | SlotBusy ->
        ctx.Log "coverage-check slot held — keeping this trigger for the holder's result fold to run"
        Some(scope, run)

/// Run whatever a refused claim left owed. Called from the folds that HOLD
/// "coverage-check": a result fold may claim the next run under its own key before it
/// commits, so this is the one place the retained trigger can actually start.
let private drainOwed
    (pause: Pause)
    (ctx: PluginCtx<CoverageMsg>)
    (sets: FloorSet list)
    (state: CoverageState)
    : CoverageState =
    match state.Owed with
    | None -> state
    | Some(scope, run) ->
        { state with
            Owed = startCheck pause ctx sets scope run }

/// `createSets`, waiting for a report with `pause`.
let internal createSetsPausing (pause: Pause) (sets: FloorSet list) : PluginHandler<CoverageState, CoverageMsg> =
    if List.isEmpty sets then
        invalidArg (nameof sets) "the coverage plugin needs at least one floor set"

    let configPath = sets.Head.ConfigPath

    // The reports `coverage-ratchet` rewrites `cfgPath` from: its own set's, or the
    // first set's for a path no set names.
    let reportsFor (cfgPath: string) =
        sets
        |> List.tryFind (fun set -> set.ConfigPath = cfgPath)
        |> Option.defaultValue sets.Head
        |> _.Reports

    { Name = PluginName.create "coverage"
      Init = CoverageState.initial
      Subscriptions = Set.ofList [ SubscribeTestRunStarted; SubscribeTestRunCompleted ]
      CacheKey = None
      Teardown = None
      PrepareCommit = None
      Commands =
        [ "coverage-ratchet",
          PluginCommand.Request(fun ctx args ->
              async {
                  // The rewrite must NOT run here on the IPC thread: a
                  // concurrent `RunExclusive "coverage-check"` run reads the
                  // very config this rewrites. Post to the mailbox; the
                  // handler claims the same slot, serialising the two.
                  let cfgPath =
                      if args.Length > 0 && args.[0] <> "" then
                          args.[0]
                      else
                          configPath

                  let reply =
                      System.Threading.Tasks.TaskCompletionSource<string>(
                          System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                      )

                  ctx.Post(RatchetRequested(cfgPath, reply))

                  // Bounded await: the ratchet itself is quick, but the slot may
                  // be held by a full coverage check.
                  let! winner =
                      System.Threading.Tasks.Task.WhenAny(
                          reply.Task,
                          System.Threading.Tasks.Task.Delay(System.TimeSpan.FromMinutes 5.0)
                      )
                      |> Async.AwaitTask

                  if winner = (reply.Task :> System.Threading.Tasks.Task) then
                      return reply.Task.Result
                  else
                      return CoverageReplies.RatchetReply.serialize CoverageReplies.RatchetReply.TimedOut
              })
          |> PluginCommand.typed CoverageReplies.RatchetSchema

          "coverage-status",
          PluginCommand.Observe(fun _ctx state _args ->
              async {
                  let status =
                      match state.LastCheckPassed with
                      | None -> CoverageReplies.CoverageStatus.NotChecked
                      | Some true -> CoverageReplies.CoverageStatus.Passed
                      | Some false -> CoverageReplies.CoverageStatus.Failed

                  return CoverageReplies.CoverageStatus.serialize status
              })
          |> PluginCommand.typed CoverageReplies.StatusSchema ]
      Update =
        fun ctx state event ->
            match event with
            | TestRunStarted started ->
                let wroteReports =
                    match started.Origin with
                    | TestRunOrigin.Launched -> started.RunId
                    | TestRunOrigin.ReplayOf runId -> runId

                let run =
                    { StartedAt = started.StartedAt
                      RunId = wroteReports }

                async {
                    return
                        { state with
                            Started = state.Started |> Map.add started.RunId run }
                }

            | TestRunCompleted trc ->
                // The run's own start bounds which reports it wrote. A run whose start
                // was not seen falls back to its completion less its elapsed time.
                let run =
                    state.Started
                    |> Map.tryFind trc.RunId
                    |> Option.defaultWith (fun () ->
                        { StartedAt = System.DateTime.UtcNow - trc.TotalElapsed
                          RunId = trc.RunId })

                let state =
                    { state with
                        Started = state.Started |> Map.remove trc.RunId }

                match trc.Outcome, RunVerification.scope trc.Verification with
                | Aborted _, _ -> async { return state }
                | Normal, None ->
                    // No scope established because the run executed nothing, so it
                    // produced no coverage and there is nothing to judge. Declining is
                    // the same move `Aborted` above makes, for the same reason.
                    ctx.Log "coverage check skipped — the run executed no tests, so it produced no coverage to judge"
                    async { return state }
                | Normal, Some scope ->
                    let notJudged =
                        sets |> List.map (fun set -> set.ConfigPath, notJudgedReason set.Reports scope)

                    match notJudged |> List.forall (snd >> Option.isSome), notJudged with
                    | true, (_, Some reason) :: _ ->
                        ctx.Log $"coverage not judged: %s{reason}"
                        async { return state }
                    | _ ->
                        // A refused claim (a check or a ratchet rewrite holds the key, or
                        // a finished one's result fold still does) KEEPS this trigger
                        // owed; the holder's fold runs it. `startCheck` answers with what
                        // is left owed, so a claim that succeeded clears any older debt
                        // this run supersedes.
                        async {
                            return
                                { state with
                                    Owed = startCheck pause ctx sets scope run }
                        }

            | Custom(RatchetRequested(cfgPath, reply)) ->
                let work =
                    async {
                        let runStarted = System.DateTime.UtcNow

                        try
                            try
                                let reports = reportsFor cfgPath
                                let xmlPaths = existingReports reports

                                let ratchet =
                                    if List.isEmpty xmlPaths then
                                        match reports with
                                        | CoverageReports.SearchUnder _ -> CoverageReplies.RatchetReply.NoReportFound
                                        | CoverageReports.Named _
                                        | CoverageReports.OfRun _ -> CoverageReplies.RatchetReply.NoNamedReportExists
                                    else
                                        match readCoverage cfgPath xmlPaths with
                                        | Result.Error reason -> CoverageReplies.RatchetReply.Failed reason
                                        | Ok coverage ->
                                            let raw = loadRawConfig cfgPath
                                            saveRawConfig cfgPath (ratchetRaw raw coverage).Config
                                            CoverageReplies.RatchetReply.Updated cfgPath

                                let message = CoverageReplies.RatchetReply.serialize ratchet

                                reply.TrySetResult(message) |> ignore
                                return RatchetDone(message, System.DateTime.UtcNow - runStarted)
                            with ex ->
                                let message =
                                    CoverageReplies.RatchetReply.serialize (
                                        CoverageReplies.RatchetReply.Failed ex.Message
                                    )

                                reply.TrySetResult(message) |> ignore
                                return RatchetDone(message, System.DateTime.UtcNow - runStarted)
                        finally
                            // Cancellation (daemon teardown) skips `with` but runs
                            // `finally`: never leave the IPC client awaiting a
                            // reply that cannot come. No-op if already set.
                            reply.TrySetResult("coverage-ratchet: daemon shut down before it completed")
                            |> ignore
                    }

                match ctx.RunExclusive "coverage-check" work with
                | Claimed -> ()
                | SlotBusy ->
                    // A coverage check is running and READS the config this
                    // would rewrite — refuse rather than race; the caller
                    // retries once the check settles.
                    reply.TrySetResult("coverage-ratchet: a coverage check is in flight; retry once it settles")
                    |> ignore

                async { return state }

            | Custom(RatchetDone(message, elapsed)) ->
                async {
                    ctx.Log message
                    // Terminal for the ratchet run (the framework reported
                    // Running at the claim). The state (last CHECK outcome) is
                    // untouched — a ratchet is not a check.
                    ctx.ReportStatus(PluginStatus.Completed(System.DateTime.UtcNow, RunVerdict.create message elapsed))

                    // This fold holds "coverage-check" until it commits, so a trigger
                    // refused while the ratchet ran starts here.
                    return drainOwed pause ctx sets state
                }

            | Custom(CheckDone(NotJudged reason, elapsed)) ->
                async {
                    ctx.Log $"coverage not judged: %s{reason}"

                    ctx.ReportStatus(
                        PluginStatus.Completed(
                            System.DateTime.UtcNow,
                            RunVerdict.create $"coverage not judged: %s{reason}" elapsed
                        )
                    )

                    return drainOwed pause ctx sets state
                }

            | Custom(CheckDone(Judged Passed, elapsed)) ->
                async {
                    ctx.ClearAllErrors()

                    ctx.ReportStatus(
                        PluginStatus.Completed(
                            System.DateTime.UtcNow,
                            RunVerdict.create "coverage floors passed" elapsed
                        )
                    )

                    // The terminal is reported BEFORE the owed trigger is drained: a
                    // claim makes this fold hold a live run again, and the status funnel
                    // drops a terminal reported while one is in flight.
                    return
                        drainOwed
                            pause
                            ctx
                            sets
                            { state with
                                LastCheckPassed = Some true }
                }

            | Custom(CheckDone(Judged(NotGatedFiltered belowFloorCount), elapsed)) ->
                async {
                    let summary =
                        if belowFloorCount = 0 then
                            "coverage floors held in the impact-filtered view, not gated (run a full suite to gate coverage)"
                        else
                            $"%d{belowFloorCount} file(s) below floor not gated (impact-filtered run; run a full suite to gate coverage)"

                    ctx.Log $"coverage: %s{summary}"

                    match state.LastCheckPassed with
                    // A filtered run gates nothing, so it refutes nothing: the last red
                    // (a full-suite shortfall, or a report nobody could read) stands, its
                    // ledger entries kept, until a run that gates replaces it. Clearing it
                    // here turned a full-suite red green on the next filtered run.
                    | Some false ->
                        let reason =
                            $"the last coverage red stands: an impact-filtered run cannot clear it (%s{summary})"

                        ctx.ReportStatus(PluginStatus.failedNow reason "coverage red stands" elapsed)
                        return drainOwed pause ctx sets state
                    | Some true
                    | None ->
                        // Nothing red to keep: a deterministic ✓ on an unchanged commit,
                        // and the notice above keeps the gap visible. A real regression is
                        // caught by the next full-suite run, which gates.
                        ctx.ClearAllErrors()

                        ctx.ReportStatus(
                            PluginStatus.Completed(System.DateTime.UtcNow, RunVerdict.create summary elapsed)
                        )

                        return
                            drainOwed
                                pause
                                ctx
                                sets
                                { state with
                                    LastCheckPassed = Some true }
                }

            | Custom(CheckDone(Judged(Failed failures), elapsed)) ->
                async {
                    let details = FloorFailures.details failures

                    for file, detail in details do
                        ctx.ReportErrors file [ ErrorEntry.error $"coverage: %s{detail}" ]

                    let error =
                        details
                        |> List.map (fun (file, detail) -> $"%s{file}: %s{detail}")
                        |> String.concat "; "

                    ctx.ReportStatus(PluginStatus.failedNow error (FloorFailures.summary details) elapsed)

                    return
                        drainOwed
                            pause
                            ctx
                            sets
                            { state with
                                LastCheckPassed = Some false }
                }

            | Custom(CheckDone(Judged(Unreadable reason), elapsed)) ->
                async {
                    ctx.ReportErrors configPath [ ErrorEntry.error $"coverage: %s{reason}" ]
                    let summary = "coverage not readable"
                    ctx.ReportStatus(PluginStatus.failedNow reason summary elapsed)

                    return
                        drainOwed
                            pause
                            ctx
                            sets
                            { state with
                                LastCheckPassed = Some false }
                }

            | _ -> async { return state } }

/// <summary>Create a CoveragePlugin handler that checks per-file coverage floors (line and
/// branch percentages, and covered-line and covered-branch counts) after each
/// <c>TestRunCompleted</c> event, grading every floor set in <paramref name="sets"/>
/// against the reports that set names. The check fails when any set falls short.</summary>
/// <param name="sets">The floors files and the reports each one grades; the first is
/// the one <c>coverage-ratchet</c> rewrites when it is given no path.</param>
let createSets (sets: FloorSet list) : PluginHandler<CoverageState, CoverageMsg> = createSetsPausing Async.Sleep sets

/// <summary>Create a CoveragePlugin handler that checks one floors file against the reports
/// <paramref name="reports"/> names.</summary>
/// <param name="configPath">Path to the coverage-ratchet.json thresholds config.</param>
/// <param name="reports">Where each check reads the run's Cobertura reports.</param>
let createWith (configPath: string) (reports: CoverageReports) : PluginHandler<CoverageState, CoverageMsg> =
    createSets
        [ { ConfigPath = configPath
            Reports = reports } ]

/// <summary>Create a CoveragePlugin handler that checks per-file coverage floors after each
/// <c>TestRunCompleted</c> event, reading every <c>coverage.cobertura.xml</c> under
/// <paramref name="searchDir"/>.</summary>
/// <param name="configPath">Path to the coverage-ratchet.json thresholds config.</param>
/// <param name="searchDir">Directory tree to search for <c>coverage.cobertura.xml</c> files.</param>
let create (configPath: string) (searchDir: string) : PluginHandler<CoverageState, CoverageMsg> =
    createWith configPath (CoverageReports.SearchUnder searchDir)

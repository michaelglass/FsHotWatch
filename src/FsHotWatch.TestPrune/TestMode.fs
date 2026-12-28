/// The one place TestPrune's behaviour depends on how a verdict is being earned.
///
/// `check` and `confirm` share one run lifecycle: claim the "tests" key, launch, run,
/// fold the result, record its evidence, baseline, coverage and flakiness history, and
/// write every cache. `confirm` runs every test by definition, so it SUBTRACTS the work
/// that only exists to pick a subset — the named, typed set `PassThroughSkip` — and
/// nothing else. Everything not in that set runs in both modes by default.
///
/// The cases of `TestMode` are named only in this file. Elsewhere, code asks this module
/// a question (`skips`, `requestsFullSuite`), so a new feature cannot silently land on
/// one side of a mode branch: adding to the skip set is an edit here, in view.
/// `TestModeSeamTests` scans `src/` and fails on any other branch on the mode.
namespace FsHotWatch.TestPrune

/// How the plugin earns a verdict, set by `set-scope`.
type TestMode =
    /// `check`: each run is the impact selection of what is owed.
    | ImpactSelection
    /// `confirm`: every launch runs every configured project in full.
    | PassThrough
    /// `confirm --from-records`: `PassThrough`, except that a project whose full green is on
    /// record at its current key, from a run a verdict graded green, is taken from that record
    /// instead of launched (FSHW-204).
    | RecordedOrWhole
    /// `test-rerun` with no daemon and no valid full-suite baseline: only the runs a
    /// command requests launch. What a build leaves owed stays owed and is not launched,
    /// so a narrowed rerun is not widened into the full suite the missing baseline would
    /// otherwise demand. A run requested here is filtered, so it never earns the baseline,
    /// and this mode backs no verdict. Set only at construction, never by `set-scope`.
    | RequestedOnly
    /// A daemon `test-rerun` started: `RequestedOnly` until a command asks for the run the
    /// session owes, then `ImpactSelection`. The full suite a missing baseline demands so
    /// neither widens nor holds back the rerun, and still runs for the first `check` or
    /// `confirm` (FSHW-221). Set only at construction, never by `set-scope`.
    | HeldUntilAsked

/// Which greens on record a launch may take in place of running a project.
[<RequireQualifiedAccess>]
type EvidenceTaken =
    /// None: every project the launch selects runs.
    | Nothing
    /// Any green in the test-evidence store that no newer fail refuses.
    | AnyGreen
    /// Only a green whose run a verdict graded green (`GradedRun`).
    | GradedGreen

/// Work `PassThrough` and `RecordedOrWhole` remove from the shared lifecycle, because
/// a run that owes every project in full has no use for it.
///
/// Never a cache READ or WRITE, and never evidence: the symbol index, file freshness,
/// sidecars, pending-verification state, task-cache entries, coverage and flakiness
/// history are populated in both modes, so a `confirm` leaves a fully warm daemon.
type PassThroughSkip =
    /// The flush's impact selection: the affected-tests query, the poisoned-seed and
    /// attribution diagnostics, and the per-symbol covering classification that drops
    /// uncovered symbols. The launch still asks one grouped affected-tests query, for the
    /// check-reach sample of what `check` would have selected.
    | FlushSelection
    /// The launch's per-symbol capture of which projects cover each launched symbol.
    | LaunchCoveringCapture
    /// The poisoned-seed age counters, which measure how long a seed keeps widening a
    /// selection. No seed widens a run that selects nothing.
    | SeedAgeing
    /// Queueing another run behind the one in flight. Debt that arrives while a full run
    /// is in flight attaches to it instead; the run covers it only over an unchanged tree.
    | RerunIntents

[<RequireQualifiedAccess>]
module TestMode =
    /// A daemon session starts in `check`'s mode.
    let initial = ImpactSelection

    /// The mode a `set-scope` scope argument asks for: `"full"` is `confirm`'s, `"records"`
    /// is `confirm --from-records`'s.
    let ofScope (scope: string) =
        match scope with
        | "full" -> PassThrough
        | "records" -> RecordedOrWhole
        | _ -> ImpactSelection

    /// Every skip, in one place.
    let skipped (mode: TestMode) : Set<PassThroughSkip> =
        match mode with
        | ImpactSelection
        | RequestedOnly
        | HeldUntilAsked -> Set.empty
        | PassThrough
        | RecordedOrWhole -> Set.ofList [ FlushSelection; LaunchCoveringCapture; SeedAgeing; RerunIntents ]

    /// Whether `mode` removes `work` from the lifecycle.
    let skips (work: PassThroughSkip) (mode: TestMode) = Set.contains work (skipped mode)

    /// The mode once a run launched under `launchedUnder` has concluded; `executedAny`
    /// says whether it executed at least one project to a verdict. Pass-through lasts
    /// for the confirm's run: a run that executed something ends it, so a later `check`
    /// in the same daemon is back under impact selection. A run that executed nothing
    /// (every project deferred on stale build output, its results revoked by a
    /// project-model move, an aborted setup, a launch that found no artifacts or test
    /// host) has not run the suite the scope asked for, so the scope stands and the next
    /// launch is the confirm's.
    ///
    /// `home` is the mode the session started in, and the one a request's run returns it
    /// to: a daemon that runs tests only on request (`RequestedOnly`) was armed by the
    /// request (`armOwedRun`, or `set-scope full`), and a run that executed something has
    /// answered it, so the session holds again. A run that executed nothing leaves the
    /// request standing, as it leaves confirm's scope. A scope set while the run was in
    /// flight is not spent by it. Nor is a `PassThrough` scope by a run that took projects
    /// from records: that run is not the one a plain `confirm` asked for.
    ///
    /// A session held only until asked (`HeldUntilAsked`) does not hold again: the run that
    /// answered the request returns it to `check`'s mode.
    let afterRunIn (home: TestMode) (launchedUnder: TestMode) (executedAny: bool) (current: TestMode) =
        let home =
            match home with
            | HeldUntilAsked -> ImpactSelection
            | ImpactSelection
            | PassThrough
            | RecordedOrWhole
            | RequestedOnly -> home

        match launchedUnder, current with
        | PassThrough, _ when executedAny -> home
        | RecordedOrWhole, RecordedOrWhole when executedAny -> home
        | ImpactSelection, ImpactSelection when executedAny -> home
        | PassThrough, _
        | RecordedOrWhole, _
        | ImpactSelection, _
        | RequestedOnly, _
        | HeldUntilAsked, _ -> current

    /// `afterRunIn` a daemon session's starting mode, `initial`.
    let afterRun (launchedUnder: TestMode) (executedAny: bool) (current: TestMode) =
        afterRunIn initial launchedUnder executedAny current

    /// The mode once a command asks for the run a session owes (`set-scope owed`, which
    /// `check` sends). It arms a session that launches only requested runs, so the owed
    /// run launches under `check`'s mode, and leaves the other modes as they are: a
    /// session already launching owed runs needs no arming, and a confirm's pending
    /// full-suite scope is not narrowed by a check asking for its run.
    let armOwedRun (current: TestMode) =
        match current with
        | RequestedOnly
        | HeldUntilAsked -> ImpactSelection
        | ImpactSelection
        | PassThrough
        | RecordedOrWhole -> current

    /// Why every launch under `mode` covers every configured project in full, or `None` when
    /// the mode does not ask for that.
    let fullSuiteRequest (mode: TestMode) : FullSuiteCause option =
        match mode with
        | PassThrough -> Some FullSuiteCause.Requested
        | RecordedOrWhole -> Some FullSuiteCause.RecordsRequested
        | ImpactSelection
        | RequestedOnly
        | HeldUntilAsked -> None

    /// Whether every launch covers every configured project in full, unfiltered.
    let requestsFullSuite (mode: TestMode) = Option.isSome (fullSuiteRequest mode)

    /// The greens on record a launch under `mode` may take in place of running a project.
    let evidenceTaken (mode: TestMode) : EvidenceTaken =
        match mode with
        | PassThrough -> EvidenceTaken.Nothing
        | RecordedOrWhole -> EvidenceTaken.GradedGreen
        | ImpactSelection
        | RequestedOnly
        | HeldUntilAsked -> EvidenceTaken.AnyGreen

    /// Whether the plugin launches the runs a build or an edit leaves owed. `false` only
    /// under `RequestedOnly` and `HeldUntilAsked`, where a command's request is the only thing
    /// that launches.
    let launchesOwedRuns (mode: TestMode) =
        match mode with
        | ImpactSelection
        | PassThrough
        | RecordedOrWhole -> true
        | RequestedOnly
        | HeldUntilAsked -> false

    /// The mode a session starts in: `initial` when it launches the runs a build leaves
    /// owed (a daemon), `RequestedOnly` when only a command's request launches one.
    let startingWith (launchesOwedRuns: bool) =
        if launchesOwedRuns then initial else RequestedOnly

    /// The mode a daemon started with `--hold-owed-runs` starts in: it launches no owed run
    /// until a command asks for one, and every owed run after that.
    let heldUntilAsked = HeldUntilAsked

    /// Whether a run launched under `mode` records per-test traces. `full-runs` records only
    /// where every project runs in full (confirm/nightly); `every-run` also records the
    /// impact-selected subset, which refreshes exactly the traces of the tests it ran.
    let recordsTraces (policy: TraceRecordPolicy) (mode: TestMode) =
        match policy with
        | RecordEveryRun -> true
        | RecordFullRuns -> requestsFullSuite mode

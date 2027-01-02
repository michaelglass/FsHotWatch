module FsHotWatch.CheckPipeline

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open FsHotWatch.Events
open FsHotWatch.Logging
open FsHotWatch.CheckCache
open FsHotWatch.CheckCacheTally

let private cancelAndDispose (cts: CancellationTokenSource) =
    try
        cts.Cancel()
        cts.Dispose()
    with :? ObjectDisposedException ->
        ()

let private noopSink =
    { new PluginActivity.IActivitySink with
        member _.StartSubtask(_, _) = ()
        member _.UpdateSubtask(_, _) = ()
        member _.EndSubtask _ = ()
        member _.Log _ = ()
        member _.SetSummary _ = () }

/// Pure cache-lookup decision: the entry when it is a FullCheck none of whose recorded
/// project outputs has moved from the bytes it was typed against (`movedOutputs` names
/// the ones that have), else why not. ParseOnly entries are misses so the file is
/// re-checked. Exposed so cache-invalidation logic can be tested without disk or FCS.
let lookupCachedFullCheck
    (movedOutputs: (string * string) list -> string list)
    (backend: ICheckCacheBackend)
    (key: CacheKey option)
    : Result<FileCheckResult, CacheMiss> =
    match key with
    | None -> Error CacheMiss.NoKey
    | Some k ->
        match backend.TryGet k with
        | Some { Result = { CheckResults = FullCheck _ } as r
                 ProjectOutputs = outputs } ->
            match movedOutputs outputs with
            | [] -> Ok r
            | moved -> Error(CacheMiss.OutputsMoved moved)
        | Some _ -> Error CacheMiss.ParseOnly
        | None -> Error CacheMiss.NoEntry

/// `lookupCachedFullCheck` as an option, with `outputsHold` saying whether every
/// recorded output still holds; None also when there is no backend.
let tryGetCachedFullCheck
    (outputsHold: (string * string) list -> bool)
    (backend: ICheckCacheBackend option)
    (key: CacheKey option)
    : FileCheckResult option =
    let movedOutputs outputs =
        if outputsHold outputs then [] else List.map fst outputs

    backend
    |> Option.bind (fun b -> lookupCachedFullCheck movedOutputs b key |> Result.toOption)

/// The diagnostic messages a parse+check answer carries. `Aborted` carries none:
/// a check that did not finish said nothing about any type.
let internal answerMessages (answer: FSharpCheckFileAnswer) : string seq =
    match answer with
    | FSharpCheckFileAnswer.Succeeded r -> r.Diagnostics |> Seq.map (fun d -> d.Message)
    | FSharpCheckFileAnswer.Aborted -> Seq.empty

/// Whether a finished check with these diagnostic messages may be stored in the
/// check-result cache.
///
/// Not when any of them declares a type incompatible with ITSELF: that answer is not a
/// reading of the code (`FcsDiagnosticFilter`). The cache key is the file's content and
/// options, so a stored suspect answer is replayed by every later check of the unchanged
/// file, and the fault outlives the checker state that produced it until the process
/// exits.
let internal cacheableAnswer (messages: string seq) : bool =
    not (Seq.exists FcsDiagnosticFilter.isSelfIncompatibleTypeMessage messages)

/// Where a check's answer came from: the generation of its project's checker state
/// and the key of the snapshot it asked FCS about (`ProjectSnapshots.snapshotKey`).
/// Two checks logging the same pair asked for the same project type-check.
type internal CheckOrigin =
    { Generation: int64
      SnapshotKey: string }

let private originText (project: string) (origin: CheckOrigin) =
    $"%s{project} generation %d{origin.Generation}, snapshot %s{origin.SnapshotKey}"

/// The line logged when a file's FCS check begins, so the log shows whether a slow
/// result was slow to start or slow to finish, and which generation and snapshot it
/// asked about.
let internal checkStartLine (fileName: string) (project: string) (origin: CheckOrigin) : string =
    $"check start %s{fileName} (%s{originText project origin})"

/// The line logged when a file's FCS check succeeds: its total time, split between
/// building the project snapshot and the checker's parse and type-check, and the
/// generation and snapshot the answer it kept came from.
let internal checkedLine
    (fileName: string)
    (project: string)
    (origin: CheckOrigin)
    (total: TimeSpan)
    (snapshot: TimeSpan)
    (fcs: TimeSpan)
    : string =
    let ms (span: TimeSpan) = int64 span.TotalMilliseconds

    $"checked %s{fileName} in %d{ms total}ms (snapshot %d{ms snapshot}ms, fcs %d{ms fcs}ms; %s{originText project origin})"

/// When `file` (a file, or a file under one project: a `CheckSlot`) has a check in flight
/// that other in-flight checks share — the same project, generation and snapshot, so the
/// same project type-check — its project, origin and how many others share it.
let internal sharedInFlight<'key when 'key: equality>
    (inFlight: seq<Collections.Generic.KeyValuePair<'key, string * CheckOrigin>>)
    (file: 'key)
    : (string * CheckOrigin * int) option =
    inFlight
    |> Seq.tryFind (fun kv -> kv.Key = file)
    |> Option.bind (fun mine ->
        let project, origin = mine.Value

        match
            inFlight
            |> Seq.filter (fun kv -> kv.Key <> file && kv.Value = mine.Value)
            |> Seq.length
        with
        | 0 -> None
        | sharers -> Some(project, origin, sharers))

/// Who asked for a check — `scan`, `change batch` — so the log can say which caller
/// joined or superseded which, and what kind of job its checks are, so the scheduler can
/// rank them (AUTOMATION-682). Ambient, because the check API is shared by callers that
/// never pass it; unset reads as `unnamed caller`, an interactive job.
module CheckCaller =
    [<NoComparison>]
    type private Caller =
        { Name: string
          Job: WorkScheduler.JobSpec }

    let private ambient = AsyncLocal<Caller option>()

    let private runAs (caller: Caller) (work: Async<'a>) : Async<'a> =
        async {
            let previous = ambient.Value
            ambient.Value <- Some caller

            try
                return! work
            finally
                ambient.Value <- previous
        }

    /// Run `work` with checks it starts attributed to `caller`, as interactive jobs.
    let within (caller: string) (work: Async<'a>) : Async<'a> =
        runAs
            { Name = caller
              Job = WorkScheduler.JobSpec.interactive }
            work

    /// Run `work` with checks it starts attributed to `caller`, as bulk jobs: a scan's
    /// tiers, which give way to interactive checks until they have waited the aging bound.
    let withinBulk (caller: string) (work: Async<'a>) : Async<'a> =
        runAs
            { Name = caller
              Job = WorkScheduler.JobSpec.bulk }
            work

    /// The caller checks started here are attributed to.
    let current () : string =
        match ambient.Value with
        | Some caller -> caller.Name
        | None -> "unnamed caller"

    /// The kind of job checks started here are.
    let job () : WorkScheduler.JobSpec =
        match ambient.Value with
        | Some caller -> caller.Job
        | None -> WorkScheduler.JobSpec.interactive

/// One file checked under one project: the key of the pipeline's running-check registry.
///
/// A file compiled into two projects (a linked `Compile Include`) is checked under each
/// project's options, and the two checks ask FCS different questions. Keyed by the file
/// alone, the second project's check found the first's running, read its other project as
/// a changed snapshot and cancelled it, so one project's answer for the file was dropped
/// on every change batch that reached both (AUTOMATION-1030). Joining, superseding and
/// giving way are decided between checks of the same slot only.
[<Struct>]
type internal CheckSlot = { File: AbsFilePath; Project: string }

/// A check that is running: what it asked FCS, who started it and its answer.
///
/// It is one producer that its callers lease. The caller that starts it holds the first
/// lease and each caller that joins it takes another; a caller gives its lease back when
/// it has the answer or gives up waiting. Nobody leaving cancels it: FCS is not handed
/// a token, because cancelling a check mid-way is not cooperative-safe (ADR-003 records
/// an FCS internal-error storm under cancellation churn). Only a newer check of a
/// different snapshot, or a rediscovery, cancels it, and that only drops its answer.
[<NoComparison; NoEquality>]
type internal RunningCheck =
    {
        Project: string
        Origin: CheckOrigin
        Caller: string
        Ticket: int64
        Cts: CancellationTokenSource
        /// Callers waiting on the answer now. Read and written under the pipeline's gate.
        Leases: int ref
        Task: Threading.Tasks.Task<(FileCheckResult * (string * string) list) option>
    }

/// What a check call does about the check of its file that is already running.
[<NoComparison; NoEquality>]
type internal CheckDecision =
    /// The running check asks the identical question: wait for its answer.
    | Join of RunningCheck
    /// A newer call already started a check of this file: this one gives way.
    | GiveWay
    /// Start a check, superseding the running one (a different snapshot) if any.
    | Start of started: RunningCheck * superseded: RunningCheck option

/// Why a check that had started returned no answer.
[<RequireQualifiedAccess>]
type internal CheckCancellation =
    /// The caller's own token was cancelled: a superseded scan, a shut-down daemon.
    | ByCaller of caller: string
    /// A newer call had already started a check of the file, so this one gave way.
    | GaveWay
    /// The running check this call waited on was cancelled by a newer check of a
    /// different snapshot of the file.
    | Superseded

/// The line logged when a started check returns no answer: who cancelled it, and what that
/// does to the verdict. A bare "The operation was canceled." read as a defect, and said
/// neither.
let internal cancellationLine (absPath: string) (cancellation: CheckCancellation) : string =
    match cancellation with
    | CheckCancellation.ByCaller caller ->
        $"Check of %s{absPath} cancelled by %s{caller} before it finished; no answer. Verdict: a scan re-runs the file and counts it unchecked if it never finishes; a change batch leaves it to the file's next check."
    | CheckCancellation.GaveWay ->
        $"Check of %s{absPath} gave way to a newer check of the same file; that check's answer replaces this one. Verdict: unaffected."
    | CheckCancellation.Superseded ->
        $"Check of %s{absPath} was superseded by a newer check of the same file; that check's answer replaces this one. Verdict: unaffected."

/// The line logged when a check call joins the identical running check of its file.
let internal joinLine (fileName: string) (runningCaller: string) (joiningCaller: string) (origin: string) : string =
    $"joining the in-flight check of %s{fileName} (%s{origin}) started by %s{runningCaller}, for %s{joiningCaller}: same snapshot, one FCS check"

/// The line logged when a check finishes after every caller of it gave up: the FCS work
/// was spent for nobody. Counting these lines is how to tell whether cancelling such a
/// check (were FCS safe to cancel) would pay.
let internal unwantedLine (fileName: string) (origin: string) : string =
    $"check of %s{fileName} (%s{origin}) finished with no caller waiting for it; FCS is not cancelled mid-check, so it ran to the end, and nothing is published"

/// The line logged when a newer check supersedes a running check of a DIFFERENT snapshot:
/// both callers, both origins, and whether the keys matched (they cannot, or it would
/// have joined — said anyway, because the log is where that claim gets checked).
let internal supersedeLine
    (fileName: string)
    (runningProject: string)
    (runningCaller: string)
    (running: CheckOrigin)
    (newCaller: string)
    (next: CheckOrigin)
    (sharers: int)
    : string =
    let keys =
        if running.SnapshotKey = next.SnapshotKey then
            "same snapshot key, different generation"
        else
            $"snapshot key changed %s{running.SnapshotKey} -> %s{next.SnapshotKey}"

    $"cancelling the in-flight check of %s{fileName} (%s{originText runningProject running}) started by %s{runningCaller}, for %s{newCaller} (generation %d{next.Generation}): %s{keys}; %d{sharers} other in-flight check(s) share the cancelled project type-check"

/// A check whose inputs held while it ran, waiting to be filed as a `check` record
/// (`CheckPipeline.PersistCheckRecords`): what it read, and what it reported.
[<NoComparison; NoEquality>]
type internal PendingRecord =
    {
        Options: FSharpProjectOptions
        ContentHash: string
        OptionsHash: string
        /// `CheckCache.upstreamFingerprints`' entry for the file when it was checked: exact
        /// and history-free, so "still holds" is a comparison.
        ContentUpstream: string
        /// Each project output the check read (absolute), with its content hash then.
        ProjectOutputs: (string * string) list
        Outputs: CheckOutputs
    }

/// How `CheckPipeline.CheckFileCore` came by an answer.
[<NoComparison; NoEquality>]
type internal CoreAnswer =
    /// FCS answered, this call's question or an identical one already running.
    | Checked of FileCheckResult
    /// A check that finished while this call waited for a slot had asked the same question.
    | AnsweredMeanwhile of CheckOutputs

/// An entry stored since the pipeline last settled, waiting for the upstreams it was typed
/// against to be recorded under AUTOMATION-1816's alternative keys (measurement only).
[<NoComparison; NoEquality>]
type internal StoredForAlternatives =
    {
        Options: FSharpProjectOptions
        ContentHash: string
        /// The key it is stored under: recorded only while the disk still reads the same.
        ContentKey: CacheKey
        /// The files its check resolved symbols in, absolute (`CacheInputs.usedDeclarationFiles`).
        References: string list
    }

/// Whether the nightly shadow (AUTOMATION-1816 step 2b) collects the files the references key
/// would have served, and where.
[<NoComparison; NoEquality>]
type internal NightlyCollection =
    | NotCollecting
    /// By repository-relative path; a later settle's finding for a file replaces an earlier one.
    | Collecting of ConcurrentDictionary<string, ReferencesShadowReport.ServableFile>

/// How AUTOMATION-1816's alternative keys run in a pipeline, and the state each needs.
[<NoComparison; NoEquality>]
type internal AlternativeMeasurement =
    /// Step 1, the references key off: each stored entry's upstreams are recorded in the
    /// store, and each `NoEntry` miss is classified against them.
    | Measure of store: AlternativeKeys.IAlternativeKeyStore
    /// Step 2, the references key in shadow: as `Measure`, and each stored entry's record
    /// carries its verdict, held in `coldVerdicts` (by slot, with the content hash it was
    /// checked at) from the check until the next settle records it and verifies every miss
    /// the references key would have served against it.
    | Shadow of
        store: AlternativeKeys.IAlternativeKeyStore *
        coldVerdicts: ConcurrentDictionary<struct (string * string), struct (string * AlternativeKeys.CheckVerdict)> *
        nightly: NightlyCollection

module internal AlternativeMeasurement =
    let store (measurement: AlternativeMeasurement) =
        match measurement with
        | Measure store
        | Shadow(store, _, _) -> store

/// A walk of the check records for one project, read for replays.
[<NoComparison; NoEquality>]
type internal ReplayWalk =
    {
        /// Each file's canonical key and record, in compile order.
        Records: CheckRecords.FileRecord list
        ByFile: Map<string, CheckRecords.FileRecord>
        /// The project's files named by a check of this pipeline not yet filed.
        FromPending: Set<string>
        /// The pipeline's count of pending checks when the walk began.
        Version: int64
    }

/// What a replay that missed does next (`CheckPipeline`'s early cutoff).
[<RequireQualifiedAccess; NoComparison; NoEquality>]
type internal AfterMiss =
    /// Check the file in FCS.
    | Check
    /// Walk the records again: an earlier file's check is pending since the walk.
    | WalkAgain
    /// Wait for an earlier file's dispatched check, then walk again.
    | WaitFor of Tasks.Task

/// A checker asked about files whose answer from the pipeline's own checker is not trusted
/// (`CheckPipeline.AskAfresh`), and the files it has answered for.
type internal SecondOpinion(checker: FSharpChecker) =
    let answered = ConcurrentDictionary<CheckSlot, unit>()

    member _.Checker = checker
    member _.NoteAnswered(slot: CheckSlot) = answered[slot] <- ()
    member _.HasAnswered(slot: CheckSlot) : bool = answered.ContainsKey slot

/// Manages project options and performs incremental file checking with the warm FSharpChecker.
type CheckPipeline
    (
        checker: FSharpChecker,
        ?cacheBackend: ICheckCacheBackend,
        ?cacheKeyProvider: ICacheKeyProvider,
        ?activity: PluginActivity.IActivitySink,
        ?repoRoot: string,
        ?recheckCooldown: TimeSpan,
        ?frames: PathFrame.FrameChoice,
        ?imports: ProjectSnapshots.ReferencePlacement,
        ?maxConcurrentChecks: WorkScheduler.CheckConcurrency,
        ?admission: WorkScheduler.Lane,
        ?checkRecords: OutcomeStore.Store,
        ?checkToolchain: string,
        ?memory: int64 * CheckMemory.Seams
    ) =
    /// The checker build `check` records are keyed by: this process's, unless a test
    /// stands in another.
    let checkToolchain = defaultArg checkToolchain toolchainIdentity
    let activity = defaultArg activity noopSink

    /// How many checks may build their snapshot or run in FCS at once. A caller asks
    /// for a whole tier or batch of files at once (`WorkScheduler.parallelWithin` this
    /// bound), and a snapshot build blocks its thread, so without a bound here the thread pool
    /// grew by starvation to hundreds of threads, each building snapshots and holding
    /// their garbage live. Waiting for a slot holds no thread.
    ///
    /// The slots come from `admission`'s scheduler. Alone, a pipeline has its own with
    /// `maxConcurrentChecks` slots; a repository host's sessions share the host's, so
    /// the bound is the host's and a session with a long queue takes turns with the rest.
    let admission =
        match admission with
        | Some lane -> lane
        | None ->
            (WorkScheduler.Scheduler(
                WorkScheduler.CheckConcurrency.value (
                    defaultArg maxConcurrentChecks WorkScheduler.CheckConcurrency.processorCount
                )
            ))
                .Lane
                "pipeline"

    let maxConcurrentChecks = admission.Scheduler.Capacity

    let projectOptionsByProject = ConcurrentDictionary<string, FSharpProjectOptions>()

    /// Drop everything the checker keeps for this pipeline's projects. The next check of a
    /// file computes again what it needs of the files before it. Called with no check running.
    let releaseCheckerState () =
        let projects = List.ofSeq projectOptionsByProject.Values

        for each in CheckerPartitions.membersOf checker do
            each.ClearCache projects

    let mutable checksInSlots = 0
    let mutable checksInSlotsPeak = 0
    let mutable checkStarts = 0L
    // ADR-059 §17: answers served from check records, and live checks a plugin demanded.
    let mutable recordReplays = 0L
    let mutable checkDemands = 0L

    let enterSlot () =
        let now = Interlocked.Increment &checksInSlots
        let mutable seen = Volatile.Read &checksInSlotsPeak

        while now > seen && Interlocked.CompareExchange(&checksInSlotsPeak, now, seen) <> seen do
            seen <- Volatile.Read &checksInSlotsPeak

    /// Pauses the checks and releases what the checker keeps once the managed heap passes
    /// the bound (FSHW-158). None in a repository host: its sessions share the checker.
    let memoryGate =
        memory
        |> Option.map (fun (bound, seams) -> CheckMemory.Gate(bound, releaseCheckerState, seams))

    let leaveMemory () =
        memoryGate |> Option.iter (fun gate -> gate.Leave())

    let leaveSlot () =
        Interlocked.Decrement &checksInSlots |> ignore
        leaveMemory ()
        admission.Release()

    /// Wait for a check slot without holding a thread: true once one is held, false
    /// when `ct` gave up first.
    /// `unclaimed` is set to 1 under the scheduler's lock at the moment a slot is granted.
    let waitForSlot (ct: CancellationToken) (unclaimed: int ref) : Async<bool> =
        admission.Acquire(CheckCaller.job (), ct, (fun () -> unclaimed.Value <- 1))

    /// Wait, holding a slot, until memory allows a check: true once it does, false when `ct`
    /// gave up first. `uncounted` is set to 1 at the moment the gate counts the check.
    let waitForMemory (ct: CancellationToken) (uncounted: int ref) : Async<bool> =
        match memoryGate with
        | Some gate -> gate.Enter(ct, (fun () -> uncounted.Value <- 1))
        | None -> async.Return true

    // Which frame each project is checked under: its own paths unless a repository host
    // checks its worktrees under one virtual root.
    let frames = defaultArg frames PathFrame.realPaths
    /// Each store path a check here read a reference from, and the path it was given as.
    let placedBack = ConcurrentDictionary<string, string>()

    let imports: ProjectSnapshots.ReferencePlacement =
        let place = defaultArg imports ProjectSnapshots.inPlace

        fun path ->
            let placed = place path
            placed |> Option.iter (fun stored -> placedBack[stored] <- path)
            placed

    /// See `FcsDiagnosticFilter.shouldRecheckProject`. Injectable so the
    /// cooldown can be collapsed in tests without waiting five minutes.
    let recheckCooldown =
        defaultArg recheckCooldown FcsDiagnosticFilter.defaultRecheckCooldown

    /// Bounds the cure for stale checker state to one project re-typecheck per
    /// project per cooldown.
    let recheckBudget = FcsDiagnosticFilter.RecheckBudget(recheckCooldown)


    /// Present, the project-options hash names in-repo paths relatively, so the hash
    /// is identical across two checkouts of one repository. See
    /// `CheckCache.getProjectOptionsHashRelativeTo`.
    let repoRoot = repoRoot

    let keyProvider =
        defaultArg cacheKeyProvider (TimestampCacheKeyProvider() :> ICacheKeyProvider)

    let projectOptionsByFile =
        ConcurrentDictionary<AbsFilePath, FSharpProjectOptions list>()

    let projectOptionsHashCache = ConcurrentDictionary<string, string>()
    /// The check of each file under each project (`CheckSlot`) that is running now, joined
    /// by an identical request and superseded by a newer different one. See `CheckFileCore`.
    let running = ConcurrentDictionary<CheckSlot, RunningCheck>()
    /// Tokens handed out by `CancelPreviousCheck`, cancelled by the next one for the
    /// same file and by `PrepareForRediscovery`.
    let fileTokens = ConcurrentDictionary<AbsFilePath, CancellationTokenSource>()
    /// The ticket of the newest check started for each file under each project; an older
    /// call for the same slot gives way.
    let lastStarted = ConcurrentDictionary<CheckSlot, int64>()
    /// Every call takes a ticket on entry, so "newer" means entered later.
    let mutable nextTicket = 0L
    /// A call that entered before the last rediscovery gives way: its options are gone.
    let mutable rediscoveredAt = 0L
    /// Serializes the join-or-start decision; held for dictionary updates only.
    let gate = obj ()

    /// The checks between building their snapshot and returning, with where each one's
    /// answer is coming from. Read only to say, when a check is cancelled, how many
    /// others share its project type-check.
    let inFlight = ConcurrentDictionary<CheckSlot, string * CheckOrigin>()
    let upstreamFingerprints = UpstreamFingerprints(repoRoot)

    /// Content hashes shared by the upstream fingerprints and the snapshot versions,
    /// so a file is read and hashed once per change for both.
    let hashFile = upstreamFingerprints.HashFile

    /// The project snapshots every check of this pipeline shares: each project's is
    /// built once per distinct inputs, not once per file checked.
    let snapshots = ProjectSnapshots.SnapshotMemo()

    /// The checker a project is checked through: `checker`, or the sibling that checks
    /// projects whose `TcGlobals` options differ from the first project's. FCS shares one
    /// `TcGlobals` per framework references, built from whichever project it bootstrapped
    /// first, so one checker reported one project's `--reflectionfree` against another
    /// (AUTOMATION-1656; `CheckerPartitions.globalsOptions`). Only the FCS call goes to
    /// it; generations and frames are kept under `checker` alone.
    let checkerFor (family: FSharpChecker) (options: FSharpProjectOptions) =
        CheckerPartitions.forOptions family options.OtherOptions

    /// The files being checked through another checker than `checker` (`AskAfresh`).
    let secondOpinions = ConcurrentDictionary<CheckSlot, SecondOpinion>()

    let mutable parseAndCheck = ProjectSnapshots.parseAndCheck

    let mutable nextVersion = 0L
    // ADR-047: the read sequence `CheckedAgainst.ReadAt` is drawn from.
    let mutable nextRead = 0L

    /// A check canceled outside CheckFileCore's guarded body: logged at debug level,
    /// and the check returns no result. Cancellation is observed through
    /// `IsCancellationRequested` rather than thrown, so a superseded check costs no
    /// exception unwind.
    let logCanceled (absPath: string) =
        Logging.debug "check" $"Cancelled: %s{Path.GetFileName absPath}"

    /// A check canceled inside CheckFileCore's guarded body: logged at info, naming what
    /// cancelled it and what that does to the verdict (`cancellationLine`). Not an error:
    /// a cancelled check is a decision some caller made, and the scan's own accounting of
    /// unchecked files is what can redden a verdict.
    let logCancellation (absPath: string) (cancellation: CheckCancellation) =
        Logging.info "check" (cancellationLine absPath cancellation)

    /// Once a started check's FCS work is done: take it out of the registry, so its
    /// answer (and the typed tree it holds) lives only as long as a caller holding it,
    /// and say so when no caller is left to take it. `cts` names the check: a newer
    /// check of the file may already have replaced it in the registry.
    let retireCheck (slot: CheckSlot) (cts: CancellationTokenSource) (leases: int ref) (unwanted: string) =
        let nobodyWaiting =
            lock gate (fun () ->
                match running.TryGetValue slot with
                | true, current when obj.ReferenceEquals(current.Cts, cts) -> running.TryRemove slot |> ignore
                | _ -> ()

                leases.Value = 0 && not cts.IsCancellationRequested)

        if nobodyWaiting then
            activity.Log unwanted
            Logging.info "check" unwanted

    let mutable lastFitWarning: string option = None

    let optionsHashOf (options: FSharpProjectOptions) =
        match projectOptionsHashCache.TryGetValue(options.ProjectFileName) with
        | true, hash -> hash
        | false, _ -> getProjectOptionsHashRelativeTo repoRoot options

    // GetFileHash returns None when the file is unreadable. That None propagates so
    // the cache lookup is bypassed and the next call (after the transient lock
    // clears) produces a fresh read instead of poisoning the cache with a
    // synthesized key.

    /// The lookup key: upstream fingerprint from this generation's per-project table.
    let makeCacheKeyFast (filePath: AbsFilePath) (options: FSharpProjectOptions) : CacheKey option =
        let path = AbsFilePath.value filePath
        let optionsHash = optionsHashOf options

        let upstream = upstreamFingerprints.For(path, options, optionsHash)

        // The options without the source list, and the file's position (AUTOMATION-1613).
        let keyed = upstreamFingerprints.KeyedOptions(path, options, optionsHash)
        makeCacheKeyWith keyProvider toolchainIdentity keyed upstream path

    /// The key by API signature: the upstream named by the earlier files' recorded
    /// signatures (`CheckCache.apiUpstreamFingerprintsWith`). Results are stored under
    /// `makeCacheKeyFast`'s content key; `apiIndex` maps this key to it.
    let makeApiCacheKey (filePath: AbsFilePath) (options: FSharpProjectOptions) : CacheKey option =
        let path = AbsFilePath.value filePath
        let optionsHash = optionsHashOf options
        let upstream = upstreamFingerprints.ForApi(path, options, optionsHash)
        let keyed = upstreamFingerprints.KeyedOptions(path, options, optionsHash)
        makeCacheKeyWith keyProvider toolchainIdentity keyed ("api:" + upstream) path

    /// For each (file, project) slot, the API key its stored entry answers for and the
    /// content key it is stored under. Refreshed on every store and every content-key hit,
    /// so an entry stored before the signatures above it were recorded is found by them
    /// from the next lookup on. One per slot, as the cache holds one entry per slot.
    let apiIndex =
        ConcurrentDictionary<struct (string * string), struct (CacheKey * CacheKey)>()

    /// The slots indexed since the last `SettleApiIndex`, with the options they were for.
    let indexedSinceSettle =
        ConcurrentDictionary<struct (string * string), FSharpProjectOptions>()

    /// Record the API signature a check of `absPath` declared, unless a record for exactly
    /// these inputs is already held. `contentHash` is the hash of the bytes checked.
    let recordSignature
        (absPath: string)
        (options: FSharpProjectOptions)
        (contentHash: string)
        (result: FileCheckResult)
        =
        let optionsHash = optionsHashOf options
        let apiUpstream = upstreamFingerprints.ForApi(absPath, options, optionsHash)
        let contentUpstream = upstreamFingerprints.For(absPath, options, optionsHash)

        if not (upstreamFingerprints.HasSignatureFor(absPath, options, contentHash, apiUpstream, contentUpstream)) then
            upstreamFingerprints.RecordSignature(
                absPath,
                options,
                contentHash,
                apiUpstream,
                contentUpstream,
                ApiSignature.ofResult repoRoot result
            )

    /// A project output as an entry records it: repository-relative, so a sibling
    /// worktree's identical output verifies it too.
    let outputName (path: string) = relativizeOption repoRoot path

    /// `path` relative to the repository, `/`-separated, as the plugins name a file (step 2b).
    let repoRelative (path: string) =
        match repoRoot with
        | Some root -> Path.GetRelativePath(root, path).Replace('\\', '/')
        | None -> path

    /// The path an entry's recorded output names in this worktree.
    let outputPath (name: string) =
        repoRoot
        |> Option.fold (fun (path: string) root -> path.Replace(RepoRootPlaceholder, Path.GetFullPath root)) name

    /// The outputs an entry recorded that no longer hold the bytes it was typed against.
    let movedOutputs (outputs: (string * string) list) =
        outputs
        |> List.filter (fun (name, hash) -> hashFile (outputPath name) <> hash)
        |> List.map fst

    /// Every lookup and store this pipeline's cache has made, by outcome.
    let cacheTally = CacheTallyCounter()

    /// Where AUTOMATION-1816's alternative upstreams are recorded and read, and whether the
    /// references key shadows (`MeasureAlternativeKeys`, `ShadowReferencesKey`). Nothing is
    /// keyed or served by them. Without one every `NoEntry` miss is compared with nothing:
    /// unknown.
    let mutable alternativeKeys: AlternativeMeasurement option = None

    /// The nightly shadow setting `ShadowReferencesKey` was given, for `ReferencesKey` to report.
    let mutable nightlyShadow = FsHotWatch.InMemoryCheckCache.NightlyShadow.Off

    /// The `NoEntry` misses since the last settle, to compare under the alternative keys:
    /// (file, options, the content hash the lookup read).
    let noEntryMisses =
        ConcurrentQueue<struct (string * FSharpProjectOptions * string)>()

    /// Entries stored since the last settle, by (file, project), whose alternative upstreams
    /// are recorded at the next one.
    let storedForAlternatives =
        ConcurrentDictionary<struct (string * string), StoredForAlternatives>()

    /// What a record of `path`'s alternative upstreams is filed under: its bytes, its keyed
    /// options (`UpstreamFingerprints.KeyedOptions`) and the toolchain, as the key names them.
    let alternativeRecordKey (path: string) (options: FSharpProjectOptions) (contentHash: string) =
        AlternativeKeys.recordKey
            (outputName path)
            (outputName options.ProjectFileName)
            contentHash
            (upstreamFingerprints.KeyedOptions(path, options, optionsHashOf options))
            toolchainIdentity

    /// The verdict of the cold check of `slot` at `contentHash`, held for the shadow.
    let coldVerdictOf
        (coldVerdicts: ConcurrentDictionary<struct (string * string), struct (string * AlternativeKeys.CheckVerdict)>)
        (slot: struct (string * string))
        (contentHash: string)
        =
        match coldVerdicts.TryGetValue slot with
        | true, struct (checkedAt, verdict) when checkedAt = contentHash -> Some verdict
        | _ -> None

    /// Compare each `NoEntry` miss since the last settle with the record for its inputs, then
    /// record the entries stored since. Called by `SettleApiIndex` in a fresh generation, once
    /// the cohort's signatures are recorded: a lookup's own generation can name an earlier
    /// file by content only because its check had not finished yet. The comparisons run
    /// first, so a miss is compared with the record from before its own entry was stored.
    ///
    /// With the references key in shadow, a miss it would have served is verified too: the
    /// verdict its record holds against the cold check's (`AlternativeKeys.verify`). Then
    /// each record carries its entry's verdict, and the verdicts held since the last settle
    /// are accounted for and dropped.
    let measureAlternatives () =
        let started = Diagnostics.Stopwatch.GetTimestamp()

        let rec compare (compared: int) =
            match noEntryMisses.TryDequeue() with
            | true, struct (path, options, contentHash) ->
                match alternativeKeys with
                // The file moved since the lookup: what it missed on is gone.
                | Some measurement when hashFile path = contentHash ->
                    let optionsHash = optionsHashOf options

                    let recorded =
                        (AlternativeMeasurement.store measurement)
                            .TryRead(alternativeRecordKey path options contentHash)

                    let outcome =
                        AlternativeKeys.classify
                            (recorded |> Option.map AlternativeKeys.AlternativeRecord.upstreams)
                            (upstreamFingerprints.ForApi(path, options, optionsHash))
                            (fun references ->
                                upstreamFingerprints.ReferencesFor(
                                    path,
                                    options,
                                    optionsHash,
                                    references |> List.map outputPath
                                ))

                    cacheTally.ComparedAlternative outcome

                    match measurement, recorded with
                    | Shadow(_, coldVerdicts, nightly), Some recorded when AlternativeKeys.referencesKeyServes outcome ->
                        cacheTally.Shadowed(
                            AlternativeKeys.verify
                                (outputName path)
                                recorded
                                (coldVerdictOf coldVerdicts (struct (path, options.ProjectFileName)) contentHash)
                        )

                        // Step 2b: what reuse would key each plugin by, for the nightly to look up.
                        match nightly, recorded with
                        | Collecting servable, AlternativeKeys.AlternativeRecord.WithVerdict(_, cached) ->
                            let file = repoRelative path

                            servable[file] <-
                                ReferencesShadowReport.ServableFile.ofVerdict
                                    file
                                    (repoRelative options.ProjectFileName)
                                    cached
                        | _ -> ()
                    | _ -> ()
                | _ -> cacheTally.ComparedAlternative NoEntryAlternative.Unknown

                compare (compared + 1)
            | _ -> compared

        let compared = compare 0

        let record (entry: Collections.Generic.KeyValuePair<struct (string * string), StoredForAlternatives>) =
            let slot, stored = entry.Key, entry.Value
            storedForAlternatives.TryRemove slot |> ignore
            let struct (path, _) = slot

            match alternativeKeys, makeCacheKeyFast (AbsFilePath.create path) stored.Options with
            | Some measurement, Some content when content = stored.ContentKey ->
                let optionsHash = optionsHashOf stored.Options

                let upstreams: AlternativeKeys.AlternativeUpstreams =
                    { Signature = upstreamFingerprints.ForApi(path, stored.Options, optionsHash)
                      References = stored.References |> List.map outputName
                      ReferencesFingerprint =
                        upstreamFingerprints.ReferencesFor(path, stored.Options, optionsHash, stored.References) }

                let record =
                    match measurement with
                    | Measure _ -> AlternativeKeys.AlternativeRecord.Upstreams upstreams
                    | Shadow(_, coldVerdicts, _) ->
                        match coldVerdictOf coldVerdicts slot stored.ContentHash with
                        | Some verdict -> AlternativeKeys.AlternativeRecord.WithVerdict(upstreams, verdict)
                        | None -> AlternativeKeys.AlternativeRecord.Upstreams upstreams

                (AlternativeMeasurement.store measurement).Write
                    (alternativeRecordKey path stored.Options stored.ContentHash)
                    record

                1
            // The entry no longer describes the disk: what it was typed against is unknown.
            | _ -> 0

        let recorded = List.ofSeq storedForAlternatives |> List.sumBy record

        // Everything the shadow held since the last settle, then dropped: its whole addition
        // to the daemon's memory between settles.
        let held =
            match alternativeKeys with
            | Some(Shadow(_, coldVerdicts, _)) ->
                let held =
                    List.ofSeq coldVerdicts
                    |> List.sumBy (fun entry ->
                        coldVerdicts.TryRemove entry.Key |> ignore
                        let struct (_, verdict) = entry.Value
                        AlternativeKeys.CheckVerdict.heldBytes verdict)

                cacheTally.ShadowHeld held
                $", shadow held %d{held} byte(s)"
            | Some(Measure _)
            | None -> ""

        if compared + recorded > 0 then
            let elapsed = Diagnostics.Stopwatch.GetElapsedTime started

            Logging.info
                "cache"
                $"alternative keys (measurement): compared %d{compared} no-entry miss(es), recorded %d{recorded} entr(y/ies)%s{held} in %d{int64 elapsed.TotalMilliseconds}ms"

    /// Report the registered working set to a scoped backend.
    let ensureCacheCoversWorkingSet () =
        match cacheBackend with
        | Some(:? IScopedCheckCache as scoped) ->
            projectOptionsByProject
            |> Seq.map (fun kv ->
                kv.Value.ProjectFileName,
                kv.Value.SourceFiles
                |> Array.filter (not << PathFilter.isGeneratedFor kv.Value.ProjectFileName)
                |> Array.length)
            |> Seq.toList
            |> scoped.ObserveWorkingSet
        | _ -> ()

    /// The backend to use for `options`' project: None when it does not admit it.
    let backendFor (options: FSharpProjectOptions) =
        match cacheBackend with
        | Some(:? IScopedCheckCache as scoped) when not (scoped.Admits options.ProjectFileName) -> None
        | other -> other

    /// Checks whose inputs held while they ran, waiting to be filed as `check` records
    /// (`CheckRecords`), by (file, project). Filed in compile order by
    /// `PersistCheckRecords`, which is what makes their keys canonical.
    let pendingRecords = ConcurrentDictionary<struct (string * string), PendingRecord>()

    /// The files, by (file, project), whose last answer was dropped as suspect
    /// (`DropAnswer`) and whose `check` record may hold that answer. Until a check made since
    /// is filed in the record's place, FCS is asked and the record is never replayed for them.
    let suspectRecords = ConcurrentDictionary<struct (string * string), unit>()

    /// Whether a pending check still describes the disk: the same bytes, the same
    /// content upstream (`contentTableOf`, one table per project) and options, and every
    /// project output it read unchanged.
    let pendingHolds
        (contentTableOf: FSharpProjectOptions -> Collections.Generic.IReadOnlyDictionary<string, string> * string)
        (options: FSharpProjectOptions)
        (file: string)
        (pending: PendingRecord)
        =
        let table, whole = contentTableOf options

        let contentUpstream =
            match table.TryGetValue file with
            | true, fingerprint -> fingerprint
            | false, _ -> whole

        pending.ContentHash = hashFile file
        && pending.OptionsHash = getProjectOptionsHashRelativeTo repoRoot options
        && pending.ContentUpstream = contentUpstream
        && pending.ProjectOutputs
           |> List.forall (fun (output, hash) -> hashFile output = hash)

    /// Bumped each time a check becomes pending: a walk taken before it named that file by
    /// its content, where a walk taken now names it by the API signature it declared.
    let mutable pendingVersion = 0L

    /// After the last `PersistCheckRecords`: each file with no record that held checks back
    /// from filing, and how many (AUTOMATION-1606).
    let mutable provisional: (string * int) list = []

    /// What the store answered for each key this generation, shared by every replay walk:
    /// an early cutoff walks a project again for each file that waited (`CheckRecords.Walk`).
    let storeReads = ConcurrentDictionary<string, CheckOutputs option>()

    /// A walk of `options`' project for replays. A file the store has no record of is named
    /// by a check of this pipeline that is pending and still holds, exactly as
    /// `PersistCheckRecords` would file it, so the files after it are keyed by its API
    /// signature before anything is filed: the early cutoff of ADR-059 §14 (AUTOMATION-1507).
    let walkForReplay (store: OutcomeStore.Store) (options: FSharpProjectOptions) : ReplayWalk =
        // Read first: a check that becomes pending during the walk makes it older than now.
        let version = Volatile.Read &pendingVersion
        let tables = Collections.Generic.Dictionary<string, _>()
        let fromPending = Collections.Generic.HashSet<string>()

        let contentTableOf (opts: FSharpProjectOptions) =
            let memoKey =
                $"%s{opts.ProjectFileName}|%s{getProjectOptionsHashRelativeTo repoRoot opts}"

            match tables.TryGetValue memoKey with
            | true, table -> table
            | false, _ ->
                let table = CheckCache.upstreamFingerprints hashFile repoRoot opts
                tables[memoKey] <- table
                table

        let fromPendingCheck: CheckRecords.Filer =
            fun opts file _ ->
                match pendingRecords.TryGetValue(struct (file, opts.ProjectFileName)) with
                | true, pending when pendingHolds contentTableOf opts file pending ->
                    if opts.ProjectFileName = options.ProjectFileName then
                        fromPending.Add file |> ignore

                    Some pending.Outputs
                | _ -> None

        let records =
            CheckRecords.Walk(store, checkToolchain, repoRoot, hashFile, fromPendingCheck, storeReads).Project(options)

        { Records = records
          ByFile = records |> List.map (fun record -> record.File, record) |> Map.ofList
          FromPending = Set.ofSeq fromPending
          Version = version }

    /// Each project's walk of the store, once per generation (`BeginGeneration`), as the
    /// upstream tables are: a walk is O(files), and a scan asks once per file.
    let replayWalks = ConcurrentDictionary<string, Lazy<ReplayWalk>>()

    /// Each project's newest walk taken after a wait (`replayAwaiting`), with the
    /// `pendingVersion` it was taken at: the files that waited for one check share it.
    let rewalks = ConcurrentDictionary<string, int64 * Lazy<ReplayWalk>>()

    let walkKeyOf (options: FSharpProjectOptions) =
        $"%s{options.ProjectFileName}|%s{getProjectOptionsHashRelativeTo repoRoot options}"

    /// The generation's walk of `options`' project.
    let replayWalkOf (store: OutcomeStore.Store) (options: FSharpProjectOptions) =
        replayWalks.GetOrAdd(walkKeyOf options, fun _ -> lazy (walkForReplay store options)).Value

    /// A walk of `options`' project at least as new as every check pending now.
    let rewalkOf (store: OutcomeStore.Store) (options: FSharpProjectOptions) =
        let version = Volatile.Read &pendingVersion

        let _, walk =
            rewalks.AddOrUpdate(
                walkKeyOf options,
                (fun _ -> version, lazy (walkForReplay store options)),
                fun _ (taken, walk) ->
                    if taken >= version then
                        taken, walk
                    else
                        version, lazy (walkForReplay store options)
            )

        walk.Value

    /// The checks a caller dispatched together (`ExpectChecks`), by (file, project), each
    /// completed when that file's check returns.
    let expectedChecks =
        ConcurrentDictionary<struct (string * string), Tasks.TaskCompletionSource<unit>>()

    /// What a file whose walk missed does before it is checked in FCS. It looks at the
    /// first file before it in its project with no record, when the file before that one
    /// was answered from the store:
    /// - that file's check is pending now, and the walk is older than it: walk again;
    /// - its check is dispatched (`ExpectChecks`) and has not returned: wait for it, then
    ///   walk again.
    /// When that check declared the API signature its record had, the file is keyed as
    /// before and replays. When it declared another, the next miss has a pending file
    /// before it, so nothing waits for it: the files after an API change are checked at
    /// once, as without check records. A miss at a project's first file, or after a file
    /// that is not in the store, waits for nothing and walks no more, so a cold scan, with
    /// no record at all, costs what it did.
    let afterMiss (walk: ReplayWalk) (absPath: string) (options: FSharpProjectOptions) =
        let before = walk.Records |> List.takeWhile (fun record -> record.File <> absPath)

        if before.Length = walk.Records.Length then
            AfterMiss.Check
        else
            let before = Array.ofList before

            match before |> Array.tryFindIndex (fun record -> record.Outputs.IsNone) with
            | Some index when index > 0 && not (walk.FromPending.Contains before[index - 1].File) ->
                let slot = struct (before[index].File, options.ProjectFileName)

                match expectedChecks.TryGetValue slot with
                | true, expected when not expected.Task.IsCompleted -> AfterMiss.WaitFor expected.Task
                | _ when pendingRecords.ContainsKey slot && walk.Version < Volatile.Read &pendingVersion ->
                    AfterMiss.WalkAgain
                | _ -> AfterMiss.Check
            | _ -> AfterMiss.Check

    /// `outputs`, answered for the bytes `openFile` holds without asking FCS.
    let replayedResult (openFile: ProjectSnapshots.OpenFile) (options: FSharpProjectOptions) (outputs: CheckOutputs) =
        Interlocked.Increment &recordReplays |> ignore

        { File = AbsFilePath.create openFile.Path
          Source = openFile.Text
          CheckResults = Replayed outputs
          ProjectOptions = options
          Version = Interlocked.Increment(&nextVersion)
          ModelGeneration = None
          Frame = None
          Placed = Map.empty
          Upstream = None }

    /// What a filed `check` record answers for `absPath`, as a `Replayed` result; None
    /// without a store or a record, or when the bytes on disk are not the bytes it keys.
    let replayFrom (walk: ReplayWalk) (absPath: string) (options: FSharpProjectOptions) (contentHash: string) =
        match Map.tryFind absPath walk.ByFile with
        | Some { Key = key; Outputs = Some outputs } when key.Inputs |> List.contains ("content", contentHash) ->
            let openFile = ProjectSnapshots.readOpenFile hashFile absPath

            // The walk keyed these bytes; a file that moved since is a miss, not a replay.
            if openFile.Version = contentHash then
                Some(replayedResult openFile options outputs)
            else
                None
        | _ -> None

    /// What a check of this pipeline that is not filed yet answers for `absPath`, when
    /// everything it read is still what the disk holds. Nothing is filed behind a file with
    /// no record, and `walkForReplay` cannot name what is behind one either, so without this
    /// each change batch, and the scan after them, asked FCS the same question again (FSHW-208).
    let unfiledAnswer
        (absPath: string)
        (options: FSharpProjectOptions)
        (contentHash: string)
        (contentUpstream: string)
        : CheckOutputs option =
        match pendingRecords.TryGetValue(struct (absPath, options.ProjectFileName)) with
        | true, pending when
            pending.ContentHash = contentHash
            && pending.ContentUpstream = contentUpstream
            && pending.OptionsHash = getProjectOptionsHashRelativeTo repoRoot options
            && hashFile absPath = contentHash
            && pending.ProjectOutputs
               |> List.forall (fun (output, hash) -> hashFile output = hash)
            // Last: it reads every file upstream, where `contentUpstream` is this generation's.
            && upstreamFingerprints.Fresh(absPath, options) = contentUpstream
            ->
            Some pending.Outputs
        | _ -> None

    /// Every check-record miss, by project and why (AUTOMATION-1607).
    let recordMisses = CheckCacheTally.MissTallyCounter()

    /// Say why `absPath`'s record did not answer, in one log line, and count it. Reads at
    /// most one small side-index entry (`CheckRecords.LastKeys`); decides nothing.
    let noteRecordMiss
        (store: OutcomeStore.Store)
        (walk: ReplayWalk)
        (absPath: string)
        (options: FSharpProjectOptions)
        =
        match Map.tryFind absPath walk.ByFile with
        // Not checked on its own (a generated item): no record was looked up.
        | None -> ()
        | Some record ->
            let miss =
                match record.Outputs with
                // The walk read a record for other bytes than the file holds now.
                | Some _ -> CheckRecords.RecordMiss.Moved [ "content" ]
                | None -> CheckRecords.explain (CheckRecords.LastKeys.at store) repoRoot options.ProjectFileName record

            let project = CheckRecords.shown repoRoot options.ProjectFileName
            let reason = CheckRecords.RecordMiss.describe miss
            recordMisses.Missed(project, reason)

            Logging.debug "check-records" $"miss %s{CheckRecords.shown repoRoot absPath} in %s{project}: %s{reason}"

    /// `replayFrom` the generation's walk; on a miss behind a dispatched check of an
    /// earlier file (`blockingCheck`), wait for that check and look again.
    let replayAwaiting (absPath: string) (options: FSharpProjectOptions) (contentHash: string) (ct: CancellationToken) =
        match checkRecords with
        | None -> async.Return None
        | Some store ->
            // `walkedAgain`: one walk again per wait, so pending checks that keep arriving
            // cannot keep a file walking.
            let rec attempt (walk: ReplayWalk) (walkedAgain: bool) =
                async {
                    match replayFrom walk absPath options contentHash with
                    | Some replayed -> return Some replayed
                    | None ->
                        match afterMiss walk absPath options with
                        | AfterMiss.Check ->
                            noteRecordMiss store walk absPath options
                            return None
                        | AfterMiss.WalkAgain when walkedAgain ->
                            noteRecordMiss store walk absPath options
                            return None
                        | AfterMiss.WalkAgain -> return! attempt (rewalkOf store options) true
                        | AfterMiss.WaitFor earlier ->
                            do! Async.AwaitTask(earlier.WaitAsync ct)
                            return! attempt (rewalkOf store options) false
                }

            attempt (replayWalkOf store options) false

    /// The check of `absPath` in `projectFile` has returned: whatever waits for it looks again.
    let settleExpected (absPath: string) (projectFile: string) =
        match expectedChecks.TryGetValue(struct (absPath, projectFile)) with
        | true, expected -> expected.TrySetResult() |> ignore
        | _ -> ()

    member _.NextVersion() = Interlocked.Increment(&nextVersion)

    /// Declare checks about to be dispatched together, by file and project file. A file
    /// whose record misses only because an earlier file of its project has none waits for
    /// that file's check, when it is one of these, and then looks again (AUTOMATION-1507).
    /// Call `EndExpectedChecks` once the dispatch is over, however it ended.
    member _.ExpectChecks(slots: (AbsFilePath * string) list) : unit =
        for file, projectFile in slots do
            expectedChecks.TryAdd(
                struct (AbsFilePath.value file, projectFile),
                Tasks.TaskCompletionSource<unit>(Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
            )
            |> ignore

    /// End every expectation `ExpectChecks` declared: a file still waiting for a check
    /// that never ran looks again and, missing, is checked.
    member _.EndExpectedChecks() : unit =
        for KeyValue(_, expected) in expectedChecks do
            expected.TrySetResult() |> ignore

        expectedChecks.Clear()

    /// File every pending check whose inputs still hold as a `check` record, each project
    /// after the projects it references and each file after the files before it, so each
    /// record is keyed by its earlier files' records (`CheckRecords`). A pending check
    /// whose inputs moved is dropped. Returns how many records were filed; 0 with no store.
    member _.PersistCheckRecords() : int =
        match checkRecords with
        | None -> 0
        | Some store ->
            let snapshot = pendingRecords.ToArray()
            let mutable filed = 0
            let tables = Collections.Generic.Dictionary<string, _>()

            let contentTableOf (options: FSharpProjectOptions) =
                let memoKey =
                    $"%s{options.ProjectFileName}|%s{getProjectOptionsHashRelativeTo repoRoot options}"

                match tables.TryGetValue memoKey with
                | true, table -> table
                | false, _ ->
                    let table = CheckCache.upstreamFingerprints hashFile repoRoot options
                    tables[memoKey] <- table
                    table

            // Each slot the walk reached with every file before it known.
            let reached = Collections.Generic.HashSet<struct (string * string)>()

            let filer: CheckRecords.Filer =
                fun options file key ->
                    let slot = struct (file, options.ProjectFileName)
                    reached.Add slot |> ignore

                    match pendingRecords.TryGetValue slot with
                    | true, pending when pendingHolds contentTableOf options file pending ->
                        if
                            CheckRecords.file
                                store
                                (CheckRecords.LastKeys.at store)
                                repoRoot
                                checkToolchain
                                options.ProjectFileName
                                file
                                key
                                pending.Outputs
                        then
                            filed <- filed + 1
                            suspectRecords.TryRemove slot |> ignore
                            Some pending.Outputs
                        else
                            None
                    | _ -> None

            // A suspect file's record is replaced by the check made since. The newest record
            // under a key answers, so the replaced one stays on file as history. With no such
            // check to file, the record still names the file for the files after it.
            let superseded (options: FSharpProjectOptions) (file: string) =
                let slot = struct (file, options.ProjectFileName)

                suspectRecords.ContainsKey slot
                && (match pendingRecords.TryGetValue slot with
                    | true, pending -> pendingHolds contentTableOf options file pending
                    | false, _ -> false)

            let walk =
                CheckRecords.Walk(store, checkToolchain, repoRoot, hashFile, filer, superseded = superseded)

            for KeyValue(struct (file, projectFile), pending) in snapshot do
                for record in walk.Project pending.Options do
                    if record.File = file && record.Outputs.IsSome then
                        reached.Add(struct (file, projectFile)) |> ignore

            // Whether `pending` was checked under its project's options as registered now.
            let current (pending: PendingRecord) =
                match projectOptionsByProject.TryGetValue pending.Options.ProjectFileName with
                | true, registered -> getProjectOptionsHashRelativeTo repoRoot registered = pending.OptionsHash
                | false, _ -> false

            // Filed, found filed already, moved, or checked under options since replaced: none
            // of these is waiting any more. A check behind an earlier file with no record yet
            // waits, while its inputs hold, to be filed once that file is known
            // (AUTOMATION-1606). A newer check of the same file replaced its entry and stays.
            //
            // The bound: one entry per (file, registered project), each holding the check's
            // `CheckOutputs` (diagnostics and three hashes), never its FCS objects. An entry
            // behind a file that never resolves is held for the daemon's life within that bound,
            // and counted in `ProvisionalAfterFiling`; dropping it would cost only its filing.
            let held = Collections.Generic.Dictionary<string, int>()

            for entry in snapshot do
                let struct (file, _) = entry.Key

                if
                    reached.Contains entry.Key
                    || not (current entry.Value)
                    || not (pendingHolds contentTableOf entry.Value.Options file entry.Value)
                then
                    pendingRecords.TryRemove entry |> ignore
                else
                    walk.Unknown entry.Value.Options
                    |> Option.iter (fun unknown ->
                        held[unknown] <-
                            match held.TryGetValue unknown with
                            | true, count -> count + 1
                            | false, _ -> 1)

            provisional <- [ for KeyValue(unknown, count) in held -> unknown, count ] |> List.sortBy fst

            // New records: the next replay walks the store again.
            if filed > 0 then
                storeReads.Clear()
                replayWalks.Clear()
                rewalks.Clear()

            filed

    /// What a filed `check` record says about `filePath` in `options`' project, keyed by
    /// the files on disk now; None when the store holds no record for these inputs (or no
    /// store is configured). Reads the store only: no FCS.
    member _.ReplayCheck(filePath: AbsFilePath, options: FSharpProjectOptions) : CheckOutputs option =
        match checkRecords with
        | None -> None
        | Some store ->
            CheckRecords
                .Walk(store, checkToolchain, repoRoot, hashFile, CheckRecords.readOnly)
                .File(AbsFilePath.value filePath, options)
            |> Option.bind _.Outputs

    /// `ReplayCheck` for every file of `options`' project in one walk, in compile order.
    member _.ReplayProject(options: FSharpProjectOptions) : CheckRecords.FileRecord list =
        match checkRecords with
        | None -> []
        | Some store ->
            CheckRecords.Walk(store, checkToolchain, repoRoot, hashFile, CheckRecords.readOnly).Project(options)

    /// After the last `PersistCheckRecords`: each file with no record that held checks back
    /// from filing, with how many checks it held (AUTOMATION-1606).
    member internal _.ProvisionalAfterFiling: (string * int) list = provisional

    /// How many checks wait to be filed (`PersistCheckRecords`).
    member internal _.PendingRecordCount: int = pendingRecords.Count

    /// The most checks this pipeline has had building a snapshot or in FCS at once.
    member internal _.CheckConcurrencyPeak: int = Volatile.Read &checksInSlotsPeak

    /// How many times this pipeline released its checker's state for memory (`CheckMemory`).
    member internal _.MemoryReleases: int =
        memoryGate |> Option.map _.Releases |> Option.defaultValue 0

    /// How many checks this pipeline has started in FCS, cumulative: one per
    /// `check start` line, whether the check then completed or was cancelled.
    member internal _.CheckStarts: int64 = Volatile.Read &checkStarts

    /// What this pipeline answered from check records, what it started in FCS and how many
    /// of those checks a plugin demanded (ADR-059 §17), as a daemon logs it when it stops.
    /// None with no store: there is nothing to tally.
    member internal _.CheckRecordsTally: string option =
        match checkRecords with
        | None -> None
        | Some _ ->
            Some
                $"%d{Volatile.Read &recordReplays} check(s) replayed from check records, %d{Volatile.Read &checkStarts} FCS check(s) started, %d{Volatile.Read &checkDemands} demanded by a plugin"

    /// Re-key the slots indexed since the last call by the signatures recorded since.
    ///
    /// A file is keyed when its check starts, and the files before it in the same cohort
    /// are often still being checked then: its API key names them by content, while the
    /// next lookup, after their signatures are recorded, names them by signature. Called
    /// once the cohort is done (a change batch, a scan), this moves each such slot to the
    /// key its next lookup will compute, provided its entry still describes the files on
    /// disk: the content key must not have moved. A slot whose inputs moved since keeps
    /// its old key, which can only cost a check.
    member internal _.SettleApiIndex() =
        match cacheBackend with
        | None -> indexedSinceSettle.Clear()
        | Some _ ->
            // Fresh tables, from every signature recorded so far.
            upstreamFingerprints.BeginGeneration()
            measureAlternatives ()

            for KeyValue(slot, options) in List.ofSeq indexedSinceSettle do
                indexedSinceSettle.TryRemove slot |> ignore
                let struct (path, _) = slot
                let file = AbsFilePath.create path

                match apiIndex.TryGetValue slot, makeCacheKeyFast file options, makeApiCacheKey file options with
                | (true, struct (_, stored)), Some content, Some api when stored = content ->
                    apiIndex[slot] <- struct (api, content)
                | _ -> ()

    /// Record each stored entry's alternative upstreams in `store`, and compare each
    /// `NoEntry` miss with them, when the pipeline settles (AUTOMATION-1816, measurement
    /// only). Set once, before the first check.
    member internal _.MeasureAlternativeKeys(store: AlternativeKeys.IAlternativeKeyStore) =
        alternativeKeys <- Some(Measure store)

    /// As `MeasureAlternativeKeys`, with the references key in shadow (AUTOMATION-1816 step
    /// 2): each record carries its entry's verdict, and each miss the references key would
    /// have served is verified against the cold check that answered it. Never serves. Set
    /// once, before the first check.
    /// With `nightly` on (step 2b), each settle also collects the files the references key would
    /// have served, with the signatures their records name (`ServableFiles`); nothing else changes.
    member internal _.ShadowReferencesKey
        (store: AlternativeKeys.IAlternativeKeyStore, nightly: FsHotWatch.InMemoryCheckCache.NightlyShadow)
        =
        let collection =
            match nightly with
            | FsHotWatch.InMemoryCheckCache.NightlyShadow.Off -> NotCollecting
            | FsHotWatch.InMemoryCheckCache.NightlyShadow.OnLandHost _ -> Collecting(ConcurrentDictionary())

        alternativeKeys <- Some(Shadow(store, ConcurrentDictionary(), collection))
        nightlyShadow <- nightly

    /// The files the references key would have served since this pipeline started, as the
    /// nightly shadow collected them; empty unless it runs (step 2b).
    member internal _.ServableFiles: ReferencesShadowReport.ServableFile list =
        match alternativeKeys with
        | Some(Shadow(_, _, Collecting servable)) -> servable.Values |> List.ofSeq
        | Some(Shadow(_, _, NotCollecting))
        | Some(Measure _)
        | None -> []

    /// Whether the references key runs in shadow here.
    member internal _.ReferencesKey: FsHotWatch.InMemoryCheckCache.ReferencesKey =
        match alternativeKeys with
        | Some(Shadow _) -> FsHotWatch.InMemoryCheckCache.ReferencesKey.Shadow nightlyShadow
        | Some(Measure _)
        | None -> FsHotWatch.InMemoryCheckCache.ReferencesKey.Off

    /// What `file` declared in `projectFile` before the bytes on disk now: see
    /// `CheckCache.PriorDeclaration`.
    member internal _.PriorDeclaration(file: AbsFilePath, projectFile: string) : PriorDeclaration =
        let path = AbsFilePath.value file

        upstreamFingerprints.LastSignature(path, projectFile)
        |> PriorDeclaration.ofRecord (hashFile path)

    /// The API signature recorded for `file` in `projectFile` when that record is for the
    /// bytes on disk now; None when there is none, or the file declares no signature of its own.
    member internal _.SettledSignature(file: AbsFilePath, projectFile: string) : string option =
        let path = AbsFilePath.value file

        match upstreamFingerprints.LastSignature(path, projectFile) with
        | Some(content, signature) when content = hashFile path -> signature
        | _ -> None

    /// What this pipeline's check-result cache has done, cumulative; `CacheTally.since`
    /// two of these is one scan's. Empty while no cache is configured.
    member internal _.CacheTally: CacheTally = cacheTally.Snapshot

    /// Every check-record miss so far, by project and why (AUTOMATION-1607);
    /// `MissTally.since` two of these is one scan's.
    member internal _.RecordMisses: CheckCacheTally.MissTally = recordMisses.Snapshot

    /// Whether this pipeline runs a check-result cache at all: false when none is
    /// configured or `cache.scope` leaves this checkout out, so its tally stays empty.
    member internal _.HasCheckCache: bool = cacheBackend.IsSome

    /// This pipeline's turn at the slots its checks are admitted by.
    member internal _.Admission: WorkScheduler.Lane = admission

    /// The project bootstraps this pipeline's checker has computed (`FcsBootstraps`).
    /// Summed over its checker and the siblings that check projects with other
    /// `TcGlobals` options (`CheckerPartitions.forOptions`).
    member internal _.FcsBootstraps: FcsBootstraps.Counts =
        CheckerPartitions.membersOf checker
        |> List.map FcsBootstraps.countsOf
        |> List.fold
            (fun (total: FcsBootstraps.Counts) counts ->
                { Started = total.Started + counts.Started
                  Projects = total.Projects + counts.Projects })
            { Started = 0L; Projects = 0 }

    /// Where this pipeline's checks read an in-repository reference from.
    member internal _.Imports: ProjectSnapshots.ReferencePlacement = imports

    /// How many checks may run at once (see `maxConcurrentChecks`).
    member internal _.CheckConcurrencyBound: int = maxConcurrentChecks

    /// How many project snapshots this pipeline has built, as opposed to reused.
    member internal _.SnapshotBuilds: int64 = snapshots.Builds

    /// Start a generation — one scan or one change batch. Upstream fingerprints are
    /// then computed once per project for the generation instead of once per file;
    /// see `CheckCache.UpstreamFingerprints`. Call it after preprocessors have
    /// rewritten files and before dispatching the generation's checks.
    ///
    /// Also where a cache too small for its working set says so: projects register
    /// one at a time, so only once a generation starts is the count it names final.
    /// Logged once per distinct warning.
    member _.BeginGeneration() =
        upstreamFingerprints.BeginGeneration()
        storeReads.Clear()
        replayWalks.Clear()
        rewalks.Clear()

        match cacheBackend with
        | Some(:? IScopedCheckCache as scoped) ->
            match scoped.FitWarning with
            | Some warning when Some warning <> Volatile.Read(&lastFitWarning) ->
                Volatile.Write(&lastFitWarning, Some warning)
                Logging.warn "cache" warning
            | _ -> ()
        | _ -> ()

    /// The fit warning last logged, if any.
    member _.LastFitWarning = Volatile.Read(&lastFitWarning)

    /// How many checks are registered as running: started, not yet retired.
    member internal _.RunningChecks: int = running.Count

    /// Clear all registered projects, file mappings, and per-file cancellation tokens.
    ///
    /// `clearCheckCache` (default `true`) controls whether the check-result cache is
    /// also dropped. The project→options maps are always rebuilt — they're cheap and
    /// membership may have changed. Retaining the check-result cache is safe because it
    /// is keyed by `(file content hash, project-options hash)`: changed options get a
    /// new key (miss → recompute), unchanged ones keep their warm entry. Pass `false`
    /// from the scoped project-change path (which separately invalidates the affected
    /// project + its dependents); leave `true` for repo-wide re-discovery, where
    /// per-project staleness cannot be reasoned about.
    member _.PrepareForRediscovery(?clearCheckCache: bool) =
        let clearCheckCache = defaultArg clearCheckCache true

        lock gate (fun () ->
            rediscoveredAt <- Interlocked.Increment(&nextTicket)

            for kvp in running do
                kvp.Value.Cts.Cancel()

            running.Clear())

        for kvp in fileTokens do
            cancelAndDispose kvp.Value

        fileTokens.Clear()

        projectOptionsByFile.Clear()
        projectOptionsByProject.Clear()
        projectOptionsHashCache.Clear()

        storeReads.Clear()
        replayWalks.Clear()
        rewalks.Clear()

        if clearCheckCache then
            cacheBackend |> Option.iter (fun b -> b.Clear())

    /// Invalidate the cache entry for a file so the next CheckFile call re-runs FCS.
    member _.InvalidateFile(filePath: AbsFilePath) =
        match cacheBackend with
        | Some backend ->
            match projectOptionsByFile.TryGetValue(filePath) with
            | true, optionsList ->
                for options in optionsList do
                    apiIndex.TryRemove(struct (AbsFilePath.value filePath, options.ProjectFileName))
                    |> ignore

                    match makeCacheKeyFast filePath options with
                    | Some key -> backend.Invalidate(key)
                    | None ->
                        // File unreadable; nothing to invalidate (no key was
                        // ever produced). The next CheckFile will re-try on
                        // disk read.
                        ()

                Logging.debug "check" $"Cache invalidated: %s{System.IO.Path.GetFileName(AbsFilePath.value filePath)}"
            | _ -> ()
        | None -> ()

    /// Distrust `filePath`'s last answer: drop its cached result, its check not yet filed,
    /// and the checker state its project was type-checked under (a new generation, as
    /// `ProjectSnapshots.invalidateShared` starts), and stop replaying its `check` record
    /// until a new check replaces it (`suspectRecords`). The next check of the file asks the
    /// checker afresh instead of replaying the answer that was dropped.
    member this.DropAnswer(filePath: AbsFilePath) =
        this.InvalidateFile filePath

        match projectOptionsByFile.TryGetValue(filePath) with
        | true, optionsList ->
            for options in optionsList do
                let slot = struct (AbsFilePath.value filePath, options.ProjectFileName)
                pendingRecords.TryRemove slot |> ignore

                if checkRecords.IsSome then
                    suspectRecords[slot] <- ()

                ProjectSnapshots.invalidateShared checker options
        | false, _ -> ()

    /// `DropAnswer` for each of `files`, then run `scan` with their checks going to `fresh`
    /// instead of this pipeline's checker, and return the files `fresh` answered for (in every
    /// project that compiles them). Every other file's check, and every check once `scan` has
    /// ended, goes to the pipeline's own checker, so `fresh` can be collected then. Its answers
    /// are cached and filed like any other, which is what keeps the pipeline's own checker
    /// from being asked again about an unchanged file.
    member internal this.AskAfresh
        (fresh: FSharpChecker, files: AbsFilePath list, scan: Async<unit>)
        : Async<Set<AbsFilePath>> =
        async {
            let opinion = SecondOpinion fresh

            let slotsOf (file: AbsFilePath) : CheckSlot list =
                match projectOptionsByFile.TryGetValue file with
                | true, optionsList ->
                    [ for options in optionsList ->
                          { File = file
                            Project = options.ProjectFileName } ]
                | false, _ -> []

            let asked = [ for file in files -> file, slotsOf file ]

            try
                // Before the drop: a check in the generation it starts is `fresh`'s.
                for _, slots in asked do
                    for slot in slots do
                        secondOpinions[slot] <- opinion

                files |> List.iter this.DropAnswer
                do! scan
            finally
                for _, slots in asked do
                    for slot in slots do
                        secondOpinions.TryRemove slot |> ignore

            return
                asked
                |> List.filter (fun (_, slots) -> not slots.IsEmpty && slots |> List.forall opinion.HasAnswered)
                |> List.map fst
                |> Set.ofList
        }

    /// Test seam: put each question for FCS to `ask`, given the checker it was meant for.
    member internal _.AskThrough
        (ask: FSharpChecker -> string -> FSharpProjectSnapshot -> Async<FSharpParseFileResults * FSharpCheckFileAnswer>)
        =
        parseAndCheck <- ask

    /// Register project options for a project. Maps each of its checkable source files
    /// to these options; the generated files in obj/ and bin/ are compiled but never
    /// checked on their own, so they are not mapped.
    ///
    /// The options themselves are kept whole. The checker sees a project with the same
    /// source files whether one of its own files is being checked or a project
    /// downstream of it is (which reaches it through `ReferencedProjects`, unfiltered).
    /// Two source lists for one project would be two versions of every type-check the
    /// checker caches for it, and computing either demotes the other.
    ///
    /// Re-registering a project REPLACES its compile-item set: a file the prior options
    /// listed and these do not stops mapping to this project, and stops being registered at
    /// all when no other project lists it. Without that, a file removed
    /// from the project survived in the per-file map with the project's OLD options, and
    /// every later check and scan of the registered set kept reaching for it.
    member _.RegisterProject(projectPath: string, options: FSharpProjectOptions) =
        let checkable (o: FSharpProjectOptions) =
            o.SourceFiles
            |> Array.filter (fun f -> not (PathFilter.isGeneratedFor o.ProjectFileName f))
            |> Set.ofArray

        let removedFiles =
            match projectOptionsByProject.TryGetValue(projectPath) with
            | true, prior -> Set.difference (checkable prior) (checkable options)
            | false, _ -> Set.empty

        for removed in removedFiles do
            let key = AbsFilePath.create removed

            match projectOptionsByFile.TryGetValue(key) with
            | true, existing ->
                match existing |> List.filter (fun o -> o.ProjectFileName <> options.ProjectFileName) with
                | [] -> projectOptionsByFile.TryRemove(key) |> ignore
                | remaining -> projectOptionsByFile[key] <- remaining
            | false, _ -> ()

        projectOptionsByProject[projectPath] <- options
        projectOptionsHashCache[projectPath] <- getProjectOptionsHashRelativeTo repoRoot options

        for sourceFile in checkable options do
            projectOptionsByFile.AddOrUpdate(
                AbsFilePath.create sourceFile,
                [ options ],
                fun _ existing ->
                    if existing |> List.exists (fun o -> o.ProjectFileName = options.ProjectFileName) then
                        existing
                        |> List.map (fun o ->
                            if o.ProjectFileName = options.ProjectFileName then
                                options
                            else
                                o)
                    else
                        options :: existing
            )
            |> ignore

        ensureCacheCoversWorkingSet ()

    /// Get project options by project path.
    member _.GetProjectOptions(projectPath: string) : FSharpProjectOptions option =
        match projectOptionsByProject.TryGetValue(projectPath) with
        | true, opts -> Some opts
        | false, _ -> None

    /// Get all registered project paths.
    member _.GetRegisteredProjects() : string list =
        projectOptionsByProject.Keys |> Seq.toList

    /// Get all registered source files across all projects.
    member _.GetAllRegisteredFiles() : AbsFilePath list = projectOptionsByFile.Keys |> Seq.toList

    /// Supersede whatever check of `filePath` is running, under any project, and return a new
    /// CancellationTokenSource, linked to `ct` when one is given.
    ///
    /// A newer check of a file wins: the running one is cancelled and any older call that
    /// has not yet started its check returns nothing, so a slow scan-side check can never
    /// emit a stale FileChecked AFTER the batch-side check emitted the fresh one. `CheckFile`
    /// no longer calls this on entry — it supersedes only a running check whose snapshot
    /// differs from its own, and joins one whose snapshot is the same (see `CheckFileCore`).
    member _.CancelPreviousCheck(filePath: AbsFilePath, ?ct: CancellationToken) : CancellationTokenSource =
        let ct = defaultArg ct CancellationToken.None

        let newCts =
            if ct = CancellationToken.None then
                new CancellationTokenSource()
            else
                CancellationTokenSource.CreateLinkedTokenSource(ct)

        let ticket = Interlocked.Increment(&nextTicket)

        // Every slot of the file: each project it is registered under, and any running.
        let registered =
            match projectOptionsByFile.TryGetValue filePath with
            | true, options -> options |> List.map (fun o -> o.ProjectFileName)
            | false, _ -> []

        lock gate (fun () ->
            let runningSlots =
                running.Keys |> Seq.filter (fun slot -> slot.File = filePath) |> List.ofSeq

            for project in registered do
                lastStarted[({ File = filePath; Project = project }: CheckSlot)] <- ticket

            for slot in runningSlots do
                lastStarted[slot] <- ticket

                match running.TryGetValue slot with
                | true, previous -> previous.Cts.Cancel()
                | false, _ -> ())

        fileTokens.AddOrUpdate(
            filePath,
            newCts,
            fun _ existing ->
                cancelAndDispose existing
                newCts
        )
        |> ignore

        newCts

    /// The FCS half of a check: parse+check `openFile` against the snapshot already built,
    /// honouring `cts` before and after FCS. Run once per (file, project, generation,
    /// snapshot) no matter how many callers wait on it.
    member private this.RunCheck
        (
            openFile: ProjectSnapshots.OpenFile,
            options: FSharpProjectOptions,
            framed: ProjectSnapshots.Framed,
            startOrigin: CheckOrigin,
            snapshotTime: TimeSpan,
            sw: Diagnostics.Stopwatch,
            framedNow: unit -> ProjectSnapshots.Framed * CheckOrigin,
            generationNow: unit -> int64,
            cts: CancellationTokenSource
        ) : Async<(FileCheckResult * (string * string) list) option> =
        async {
            let absPath = openFile.Path
            let source = openFile.Text
            let version = this.NextVersion()
            let checkedFile = AbsFilePath.create absPath
            let fileName = Path.GetFileName absPath
            let project = options.ProjectFileName

            let slot: CheckSlot =
                { File = checkedFile
                  Project = project }

            let secondOpinion =
                match secondOpinions.TryGetValue slot with
                | true, opinion -> Some opinion
                | false, _ -> None

            // FCS checks through the checker of this project's `TcGlobals` options
            // (AUTOMATION-1656). Generations and frames stay `checker`'s, the family's
            // one bookkeeping: they name snapshot versions, not checker state.
            let fcs =
                checkerFor (secondOpinion |> Option.map _.Checker |> Option.defaultValue checker) options

            let projectName = Path.GetFileName project

            // Only this check's own entry: a newer check of the file may have replaced it.
            let forget entry =
                inFlight.TryRemove(Collections.Generic.KeyValuePair(slot, entry)) |> ignore

            let started = ref None

            try
                activity.Log(checkStartLine fileName projectName startOrigin)
                Interlocked.Increment &checkStarts |> ignore
                inFlight[slot] <- (project, startOrigin)
                started.Value <- Some(project, startOrigin)

                // What FCS may type against beyond the snapshot's versions, read before it does.
                let outputs =
                    framed.RealProjectOutputs |> List.map (fun output -> output, hashFile output)

                // The name FCS knows the file by: under the virtual root when its project is.
                let checkedPath =
                    match framed.Frame with
                    | Some frame ->
                        ProjectSnapshots.recordFrame
                            checker
                            options.ProjectFileName
                            (PathFrame.toVirtual frame options.ProjectFileName)

                        PathFrame.toVirtual frame absPath
                    | None -> absPath

                let! firstParse, firstAnswer = parseAndCheck fcs checkedPath framed.Snapshot

                // A diagnostic that declares a type incompatible with ITSELF is not
                // code feedback — the compiler renders two types so they can be told
                // apart, so an identical render means it found no difference to tell.
                // What produces it is not known (see `FcsDiagnosticFilter`), so the
                // file is asked again, once: in the current generation of the
                // project's checker state if another check has already dropped the
                // one this answer came from, and otherwise in a new generation this
                // check starts (`ProjectSnapshots.invalidateShared`, since a suspect
                // entry under a virtual root is every sharing session's) — at most
                // once per project per cooldown, so a pathological tree cannot turn
                // every file into a project re-typecheck. Never trusted to have
                // worked: a survivor is reported as our fault, not swallowed.
                let answeredFrom = ref startOrigin

                let recheck () =
                    async {
                        let framed, origin = framedNow ()
                        answeredFrom.Value <- origin
                        inFlight[slot] <- (project, origin)
                        started.Value <- Some(project, origin)
                        return! parseAndCheck fcs checkedPath framed.Snapshot
                    }

                let! (parseResults, checkAnswer), _ =
                    FcsDiagnosticFilter.recheckWithBudget
                        recheckBudget
                        project
                        fileName
                        (fun () -> DateTime.UtcNow)
                        (Logging.warn "check")
                        (snd >> answerMessages)
                        startOrigin.Generation
                        generationNow
                        (fun () -> ProjectSnapshots.invalidateShared checker options)
                        recheck
                        (firstParse, firstAnswer)

                sw.Stop()
                started.Value |> Option.iter forget

                if cts.IsCancellationRequested then
                    return None
                else
                    if sw.Elapsed.TotalSeconds > 2.0 then
                        Logging.debug "check" $"SLOW: %s{fileName} took %.1f{sw.Elapsed.TotalSeconds}s"

                    let checkResults =
                        match checkAnswer with
                        | FSharpCheckFileAnswer.Succeeded checkResults ->
                            secondOpinion |> Option.iter _.NoteAnswered(slot)

                            activity.Log(
                                checkedLine
                                    fileName
                                    projectName
                                    answeredFrom.Value
                                    sw.Elapsed
                                    snapshotTime
                                    (sw.Elapsed - snapshotTime)
                            )

                            FullCheck(parseResults, checkResults)
                        | FSharpCheckFileAnswer.Aborted -> ParseOnly parseResults

                    return
                        Some(
                            { File = checkedFile
                              Source = source
                              CheckResults = checkResults
                              ProjectOptions = options
                              Version = version
                              ModelGeneration = None
                              Frame = framed.Frame
                              Placed = Map.ofSeq (placedBack |> Seq.map (fun kv -> kv.Key, kv.Value))
                              Upstream = None },
                            outputs
                        )
            with ex ->
                started.Value |> Option.iter forget
                Logging.error "check" $"Failed to check %s{absPath}: %s{ex.Message}"
                return None
        }

    /// FCS-only check: takes already-read source text, performs parse+check,
    /// returns the result. Pure of disk I/O and cache concerns so it can be
    /// composed by callers that manage caching separately.
    ///
    /// JOINS a running check of the same file whose project, checker generation and
    /// snapshot key equal this call's: both callers ask FCS the identical question, so
    /// they share one answer. Cancelling it and asking again — what every second check of
    /// a file used to do — threw away finished FCS work: on a cold scan that a build's
    /// change batch overlapped, about half of all checks were cancelled and re-asked for the
    /// same snapshot. A running check of a DIFFERENT snapshot is superseded (cancelled)
    /// when this call is newer, and this call gives way when it is older.
    ///
    /// `answered` is asked once this call has its slot: the wait for one can outlast another
    /// check of the same question. `keep` stores the answer, and for a check this call starts
    /// it runs before that check stops counting as running, so whoever asks next finds the
    /// running check or the kept answer, never neither.
    member private this.CheckFileCore
        (
            openFile: ProjectSnapshots.OpenFile,
            options: FSharpProjectOptions,
            ct: CancellationToken,
            ticket: int64,
            answered: unit -> CheckOutputs option,
            keep: FileCheckResult * (string * string) list -> unit
        ) : Async<CoreAnswer option> =
        async {
            let absPath = openFile.Path

            if ct.IsCancellationRequested then
                logCanceled absPath
                return None
            else
                let checkedFile = AbsFilePath.create absPath
                let fileName = Path.GetFileName absPath
                let project = options.ProjectFileName

                let slot: CheckSlot =
                    { File = checkedFile
                      Project = project }

                let projectName = Path.GetFileName project
                let caller = CheckCaller.current ()
                let sw = Diagnostics.Stopwatch.StartNew()

                let generationNow () =
                    let (ProjectSnapshots.Generation n) = ProjectSnapshots.generationOf checker project
                    n

                // Built per check, so a check after `ProjectSnapshots.invalidate` is in the
                // project's new generation. A generation never changes the frame.
                // Returned with the generation read BEFORE the build: if the project
                // advances mid-build, the check is attributed to the older one, which
                // can only cost a re-check, never skip one.
                let framedNow () =
                    let generation = generationNow ()

                    let framed =
                        ProjectSnapshots.buildFramedWith
                            snapshots
                            (ProjectSnapshots.generationOf checker)
                            hashFile
                            repoRoot
                            frames
                            imports
                            openFile
                            options

                    framed,
                    { Generation = generation
                      SnapshotKey = framed.SnapshotKey }

                // The snapshot build and the FCS check hold a slot; joining another
                // check's answer or giving way does not.
                // 1 while this call holds a slot nobody has taken charge of yet: set under the
                // scheduler's lock at the grant (AUTOMATION-682), so a cancellation observed
                // between the grant and the code below cannot strand the slot. Once the code
                // below takes the slot, it gives it back itself (or hands it to the check it
                // starts), and the `finally` does nothing.
                let unclaimed = ref 0
                // The same for the memory gate's count of running checks.
                let uncounted = ref 0

                try
                    let! slotHeld = waitForSlot ct unclaimed

                    let! entered =
                        if slotHeld then
                            waitForMemory ct uncounted
                        else
                            async.Return false

                    if not entered then
                        logCanceled absPath
                        return None
                    else
                        // This call takes charge of its slot.
                        Interlocked.Exchange(&unclaimed.contents, 0) |> ignore
                        Interlocked.Exchange(&uncounted.contents, 0) |> ignore
                        enterSlot ()
                        // Timed from here: the wait for a slot is queueing, not checking.
                        sw.Restart()
                        let handedOff = ref false

                        let outcome =
                            try
                                match
                                    (try
                                        match answered () with
                                        | Some outputs -> Ok(Choice1Of2 outputs)
                                        | None -> Ok(Choice2Of2(framedNow ()))
                                     with ex ->
                                         Result.Error ex)
                                with
                                | Result.Error ex -> Result.Error ex
                                | Ok(Choice1Of2 outputs) -> Ok(Choice1Of2 outputs)
                                | Ok(Choice2Of2(framed, origin)) ->
                                    let snapshotTime = sw.Elapsed

                                    lock gate (fun () ->
                                        let alive =
                                            match running.TryGetValue slot with
                                            | true, r when not r.Cts.IsCancellationRequested && not r.Task.IsCompleted ->
                                                Some r
                                            | _ -> None

                                        let newerStarted =
                                            ticket < rediscoveredAt
                                            || (match lastStarted.TryGetValue slot with
                                                | true, latest -> latest > ticket
                                                | false, _ -> false)

                                        match alive with
                                        | Some r when r.Project = project && r.Origin = origin ->
                                            r.Leases.Value <- r.Leases.Value + 1
                                            Ok(Choice2Of2(origin, Join r))
                                        | _ when newerStarted -> Ok(Choice2Of2(origin, GiveWay))
                                        | _ ->
                                            let cts = new CancellationTokenSource()
                                            let leases = ref 1

                                            let unwanted = unwantedLine fileName (originText projectName origin)

                                            // The started check owns the slot from here and
                                            // gives it back however it ends.
                                            let task =
                                                Async.StartAsTask(
                                                    async {
                                                        try
                                                            let! answer =
                                                                this.RunCheck(
                                                                    openFile,
                                                                    options,
                                                                    framed,
                                                                    origin,
                                                                    snapshotTime,
                                                                    sw,
                                                                    framedNow,
                                                                    generationNow,
                                                                    cts
                                                                )

                                                            Option.iter keep answer
                                                            return answer
                                                        finally
                                                            try
                                                                retireCheck slot cts leases unwanted
                                                            finally
                                                                leaveSlot ()
                                                    }
                                                )

                                            handedOff.Value <- true

                                            let started =
                                                { Project = project
                                                  Origin = origin
                                                  Caller = caller
                                                  Ticket = ticket
                                                  Cts = cts
                                                  Leases = leases
                                                  Task = task }

                                            lastStarted[slot] <- ticket
                                            running[slot] <- started
                                            Ok(Choice2Of2(origin, Start(started, alive))))
                            finally
                                if not handedOff.Value then
                                    leaveSlot ()

                        match outcome with
                        | Result.Error ex ->
                            Logging.error "check" $"Failed to check %s{absPath}: %s{ex.Message}"
                            return None
                        | Ok(Choice1Of2 outputs) -> return Some(CoreAnswer.AnsweredMeanwhile outputs)
                        | Ok(Choice2Of2(_, GiveWay)) ->
                            logCancellation absPath CheckCancellation.GaveWay
                            return None
                        | Ok(Choice2Of2(_, Join r)) ->
                            let line = joinLine fileName r.Caller caller (originText projectName r.Origin)

                            activity.Log line
                            Logging.debug "check" line
                            let! answer = this.AwaitRunning(r, absPath, ct)
                            Option.iter keep answer
                            return answer |> Option.map (fst >> CoreAnswer.Checked)
                        | Ok(Choice2Of2(origin, Start(started, superseded))) ->
                            match superseded with
                            | Some previous ->
                                let sharers =
                                    match sharedInFlight inFlight slot with
                                    | Some(_, _, sharers) -> sharers
                                    | None -> 0

                                Logging.info
                                    "check"
                                    (supersedeLine
                                        fileName
                                        (Path.GetFileName previous.Project)
                                        previous.Caller
                                        previous.Origin
                                        caller
                                        origin
                                        sharers)

                                previous.Cts.Cancel()
                            | None -> ()

                            let! answer = this.AwaitRunning(started, absPath, ct)
                            return answer |> Option.map (fst >> CoreAnswer.Checked)
                finally
                    if Interlocked.Exchange(&uncounted.contents, 0) = 1 then
                        leaveMemory ()

                    if Interlocked.Exchange(&unclaimed.contents, 0) = 1 then
                        admission.Release()
        }

    /// Wait for a running check on a lease, without throwing, however the wait ends. A
    /// caller whose own token is cancelled leaves at once, giving its lease back while the
    /// check runs on for any other caller; it, like a caller whose check was superseded,
    /// gets nothing.
    member private _.AwaitRunning
        (r: RunningCheck, absPath: string, ct: CancellationToken)
        : Async<(FileCheckResult * (string * string) list) option> =
        async {
            let gaveUp =
                Threading.Tasks.TaskCompletionSource(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)

            do!
                async {
                    use _ = ct.Register(fun () -> gaveUp.TrySetResult() |> ignore)

                    let! _ =
                        Threading.Tasks.Task.WhenAny(r.Task :> Threading.Tasks.Task, gaveUp.Task)
                        |> Async.AwaitTask

                    return ()
                }

            lock gate (fun () -> r.Leases.Value <- r.Leases.Value - 1)

            if ct.IsCancellationRequested then
                logCancellation absPath (CheckCancellation.ByCaller(CheckCaller.current ()))
                return None
            elif r.Cts.IsCancellationRequested then
                logCancellation absPath CheckCancellation.Superseded
                return None
            else
                return r.Task.Result
        }

    /// Cache-aware wrapper: looks up the cache, on miss reads disk and calls
    /// CheckFileCore, then stores FullCheck results back into the cache.
    ///
    /// The lookup tries the content key first and the API-signature key second (through
    /// `apiIndex`): the API key is the one that survives a comment or body edit upstream.
    /// Every result, served or checked, records the API signature it declares
    /// (`ApiSignature.ofResult`), so the files after it can be keyed by it, with or without
    /// a cache.
    /// `CheckFileCachedCore`, and once it returns, however it ends, whatever waits for this
    /// file's check (`ExpectChecks`) looks again.
    member private this.CheckFileCached
        (absPath: string, options: FSharpProjectOptions, ct: CancellationToken, ticket: int64, replay: bool)
        : Async<FileCheckResult option> =
        async {
            try
                return! this.CheckFileCachedCore(absPath, options, ct, ticket, replay)
            finally
                settleExpected absPath options.ProjectFileName
        }

    member private this.CheckFileCachedCore
        (absPath: string, options: FSharpProjectOptions, ct: CancellationToken, ticket: int64, replay: bool)
        : Async<FileCheckResult option> =
        async {
            if ct.IsCancellationRequested then
                logCanceled absPath
                return None
            else

                let filePath = AbsFilePath.create absPath
                let cacheBackend = backendFor options
                // What the signature record and the stored entry are taken against: read
                // before the check, and held only if the disk still reads the same after it.
                // ADR-047: taken before this lookup reads the file or its upstream, so of two
                // answers about one file the later read has the higher number.
                let readAt = Interlocked.Increment(&nextRead)
                // What a cached answer is reported as: later than every check started before this
                // read, whose answer it replaces, and earlier than every check started after it.
                let hitVersion = this.NextVersion()
                let contentHash = hashFile absPath

                let contentUpstream =
                    upstreamFingerprints.For(absPath, options, optionsHashOf options)

                // The same, in the terms of the session's snapshot: sources only (ADR-047).
                let snapshotUpstream =
                    upstreamFingerprints.ForSnapshot(absPath, options, optionsHashOf options)

                let slot = struct (absPath, options.ProjectFileName)

                let apiKey = cacheBackend |> Option.bind (fun _ -> makeApiCacheKey filePath options)

                let cacheKey =
                    cacheBackend |> Option.bind (fun _ -> makeCacheKeyFast filePath options)

                let index () =
                    match apiKey, cacheKey with
                    | Some api, Some content ->
                        apiIndex[slot] <- struct (api, content)
                        indexedSinceSettle[slot] <- options
                    | _ -> ()

                // By content first; failing that, by API signature, through the content key
                // the slot's entry is stored under. The API key names the file's own bytes
                // and options too, so an index hit is a result for exactly this file.
                let cached =
                    match cacheBackend with
                    | Some b ->
                        match lookupCachedFullCheck movedOutputs b cacheKey with
                        | Ok cached ->
                            index ()
                            Ok cached
                        | Error miss ->
                            match apiKey, apiIndex.TryGetValue slot with
                            | Some api, (true, struct (indexed, stored)) when indexed = api ->
                                match lookupCachedFullCheck movedOutputs b (Some stored) with
                                | Ok cached -> Ok cached
                                | Error _ -> Error miss
                            | _ -> Error miss
                        |> Some
                    | None -> None

                let miss =
                    match cached with
                    | Some(Error miss) -> Some miss
                    | _ -> None

                let cached =
                    match cached with
                    | Some(Ok cached) ->
                        cacheTally.LookedUp CacheLookupOutcome.Hit
                        // Not the version of the check that stored it: the ledger drops a write
                        // older than the last it accepted for the file (AUTOMATION-1566).
                        Some { cached with Version = hitVersion }
                    | _ -> None

                // Missed in memory: a filed `check` record for exactly these inputs answers
                // without FCS (ADR-059 §17), unless the caller demands a live check or the
                // record may hold an answer dropped as suspect (`DropAnswer`).
                let mayReplay () =
                    replay && not (suspectRecords.ContainsKey slot)

                let unfiled () =
                    if mayReplay () then
                        unfiledAnswer absPath options contentHash contentUpstream
                    else
                        None

                let! cached =
                    match cached with
                    | None ->
                        match unfiled () with
                        | Some outputs ->
                            let openFile = ProjectSnapshots.readOpenFile hashFile absPath

                            if openFile.Version = contentHash then
                                async.Return(Some(replayedResult openFile options outputs))
                            else
                                async.Return None
                        | None when mayReplay () -> replayAwaiting absPath options contentHash ct
                        | None -> async.Return None
                    | some -> async.Return some

                // A replay is not a miss: no FCS check runs for it (AUTOMATION-1520).
                match cached, miss with
                | Some { CheckResults = Replayed _ }, _ -> cacheTally.LookedUp CacheLookupOutcome.Replayed
                | _, Some miss ->
                    cacheTally.LookedUp(CacheLookupOutcome.Miss miss)

                    match miss with
                    | CacheMiss.NoEntry -> noEntryMisses.Enqueue(struct (absPath, options, contentHash))
                    | CacheMiss.NoKey
                    | CacheMiss.ParseOnly
                    | CacheMiss.OutputsMoved _ -> ()
                | _ -> ()

                // Served for this lookup's upstream: the answer it keys (ADR-047).
                let served (answer: FileCheckResult) =
                    Logging.debug "check" $"Cache hit: %s{Path.GetFileName(absPath)}"
                    recordSignature absPath options contentHash answer

                    Some
                        { answer with
                            Upstream =
                                Some
                                    { ReadAt = readAt
                                      Fingerprint = Some snapshotUpstream } }

                match cached with
                | Some cached -> return served cached
                | None ->
                    let openFile = ProjectSnapshots.readOpenFile hashFile absPath

                    // The check read the bytes `contentHash` names, against the upstream it
                    // was keyed by: nothing it depends on moved while it ran.
                    let inputsHeld (outputs: (string * string) list) =
                        openFile.Version = contentHash
                        && hashFile absPath = contentHash
                        && upstreamFingerprints.Fresh(absPath, options) = contentUpstream
                        && outputs |> List.forall (fun (output, hash) -> hashFile output = hash)

                    let heldInputs = ref false

                    // Store what FCS answered under what it was asked (`CheckFileCore`'s `keep`).
                    let keep (r: FileCheckResult, outputs: (string * string) list) =
                        let held = inputsHeld outputs
                        heldInputs.Value <- held

                        match r.CheckResults with
                        | FullCheck(_, results) when
                            not (cacheableAnswer (results.Diagnostics |> Seq.map (fun d -> d.Message)))
                            ->
                            if cacheBackend.IsSome then
                                cacheTally.Stored CacheStore.Uncacheable

                            Logging.debug
                                "check"
                                $"Not caching %s{Path.GetFileName absPath}: its answer declared a type incompatible with itself"
                        | FullCheck _ when held ->
                            recordSignature absPath options contentHash r

                            if checkRecords.IsSome then
                                CheckRecords.CheckOutputs.ofResult repoRoot r
                                |> Option.iter (fun checkOutputs ->
                                    pendingRecords[slot] <-
                                        { Options = options
                                          ContentHash = contentHash
                                          OptionsHash = getProjectOptionsHashRelativeTo repoRoot options
                                          ContentUpstream = contentUpstream
                                          ProjectOutputs = outputs
                                          Outputs = checkOutputs }

                                    Interlocked.Increment &pendingVersion |> ignore)

                            match cacheBackend, cacheKey with
                            | Some backend, Some key ->
                                backend.Set
                                    key
                                    { Result = r
                                      ProjectOutputs = [ for output, hash in outputs -> outputName output, hash ] }

                                index ()
                                cacheTally.Stored CacheStore.Stored

                                // Only with a store to record in: the walk is free when the
                                // check record or a plugin already took it, not otherwise.
                                match alternativeKeys with
                                | Some measurement ->
                                    CacheInputs.usedDeclarationFiles repoRoot r.ProjectOptions r.CheckResults
                                    |> Option.iter (fun references ->
                                        storedForAlternatives[slot] <-
                                            { Options = options
                                              ContentHash = contentHash
                                              ContentKey = key
                                              References = references |> List.map (FileCheckResult.textToReal r) })

                                    // The cold verdict, for the next settle to verify a
                                    // would-be-served miss of this check against and to
                                    // record with its entry.
                                    match measurement with
                                    | Shadow(_, coldVerdicts, _) ->
                                        CheckRecords.CheckOutputs.ofResult repoRoot r
                                        |> Option.iter (fun outputs ->
                                            coldVerdicts[slot] <-
                                                struct (contentHash,
                                                        AlternativeKeys.CheckVerdict.ofOutputs repoRoot outputs))
                                    | Measure _ -> ()
                                | None -> ()
                            | _ -> ()
                        | FullCheck _ ->
                            if cacheBackend.IsSome then
                                cacheTally.Stored CacheStore.InputsMoved

                            Logging.debug
                                "check"
                                $"Not caching %s{Path.GetFileName absPath}: its inputs moved during the check"
                        | ParseOnly _ -> ()
                        // CheckFileCore asks FCS; a replay here would be a defect, not an answer.
                        | Replayed _ -> raise (ReplayedResultException("CheckPipeline (an FCS check)", absPath))

                    let! answer = this.CheckFileCore(openFile, options, ct, ticket, unfiled, keep)

                    // The upstream the check was keyed by, when nothing it depends on moved
                    // while it ran; otherwise which upstream it read is unknown (ADR-047).
                    return
                        match answer with
                        | Some(CoreAnswer.Checked r) ->
                            Some
                                { r with
                                    Upstream =
                                        Some
                                            { ReadAt = readAt
                                              Fingerprint = if heldInputs.Value then Some snapshotUpstream else None } }
                        | Some(CoreAnswer.AnsweredMeanwhile outputs) -> served (replayedResult openFile options outputs)
                        | None -> None
        }

    /// Check a single file using the warm checker. Returns FileCheckResult if successful.
    /// Cancels any previous in-flight check for the same file before starting.
    /// For files in multiple projects, uses the first registered project's options.
    member this.CheckFile(filePath: AbsFilePath, ?ct: CancellationToken) : Async<FileCheckResult option> =
        async {
            let ct = defaultArg ct CancellationToken.None
            let absPath = AbsFilePath.value filePath
            let ticket = Interlocked.Increment(&nextTicket)
            let fileToken = ct

            try
                if fileToken.IsCancellationRequested then
                    logCanceled absPath
                    return None
                else

                    match projectOptionsByFile.TryGetValue(filePath) with
                    | false, _ ->
                        Logging.debug "check" $"No project options for: %s{absPath}"
                        return None
                    | true, (options :: _) -> return! this.CheckFileCached(absPath, options, fileToken, ticket, true)
                    | true, [] ->
                        Logging.debug "check" $"No project options for: %s{absPath}"
                        return None
            with :? OperationCanceledException ->
                logCanceled absPath
                return None
        }

    /// Check a file with explicit project options.
    /// Use this for shared files that need checking in multiple project contexts.
    member this.CheckFileWithOptions
        (filePath: AbsFilePath, options: FSharpProjectOptions, ?ct: CancellationToken)
        : Async<FileCheckResult option> =
        async {
            let ct = defaultArg ct CancellationToken.None
            let absPath = AbsFilePath.value filePath
            let ticket = Interlocked.Increment(&nextTicket)
            let fileToken = ct

            try
                if fileToken.IsCancellationRequested then
                    logCanceled absPath
                    return None
                elif PathFilter.isGeneratedFor options.ProjectFileName absPath then
                    // MSBuild's generated compile items (obj/…AssemblyInfo.fs and the like)
                    // are compiled with their project and never checked on their own — the
                    // same rule `RegisterProject` applies, which this explicit-options
                    // entry point bypasses. In a fresh workspace they do not exist yet, and
                    // checking one logged "Unable to find file" as a failure.
                    Logging.debug "check" $"Not checked on its own (a generated compile item): %s{absPath}"
                    return None
                else
                    return! this.CheckFileCached(absPath, options, fileToken, ticket, true)
            with :? OperationCanceledException ->
                logCanceled absPath
                return None
        }

    /// `CheckFileWithOptions`, never answered from a filed `check` record: what a plugin
    /// with no cached answer for a `Replayed` result demands (ADR-059 §17). The in-memory
    /// cache still answers, with the FCS objects it holds.
    member this.CheckFileLive
        (filePath: AbsFilePath, options: FSharpProjectOptions, ?ct: CancellationToken)
        : Async<FileCheckResult option> =
        async {
            let ct = defaultArg ct CancellationToken.None
            let absPath = AbsFilePath.value filePath
            let ticket = Interlocked.Increment(&nextTicket)

            try
                if ct.IsCancellationRequested then
                    logCanceled absPath
                    return None
                else
                    Interlocked.Increment &checkDemands |> ignore
                    return! this.CheckFileCached(absPath, options, ct, ticket, false)
            with :? OperationCanceledException ->
                logCanceled absPath
                return None
        }

    /// Check all registered files for a project. Returns results keyed by file path.
    member this.CheckProject(projectPath: string, ?ct: CancellationToken) : Async<ProjectCheckResult option> =
        async {
            match projectOptionsByProject.TryGetValue(projectPath) with
            | false, _ -> return None
            | true, options ->
                let projectKey = Path.GetFileName projectPath
                activity.StartSubtask(projectKey, $"checking {projectKey}")
                let results = System.Collections.Generic.Dictionary<string, FileCheckResult>()

                try
                    for sourceFile in
                        options.SourceFiles
                        |> Array.filter (not << PathFilter.isGeneratedFor options.ProjectFileName) do
                        let! result = this.CheckFile(AbsFilePath.create sourceFile, ?ct = ct)

                        match result with
                        | Some r -> results[sourceFile] <- r
                        | None -> ()
                finally
                    activity.EndSubtask(projectKey)

                activity.SetSummary($"checked {results.Count} files in {projectKey}")

                return
                    Some
                        { Project = projectPath
                          FileResults = results |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq }
        }

module FsHotWatch.Watcher

open System
open System.IO
open System.Threading
open FsHotWatch.Events

/// How the repository is being observed. Decided once, at watcher construction.
[<RequireQualifiedAccess>]
type WatcherMode =
    /// Kernel-delivered events: FSEvents on macOS, `FileSystemWatcher` elsewhere.
    | NativeEvents
    /// A non-refusal setup fault (a `FileSystemWatcher` that would not start, a
    /// callback that would not pin); a 1-second content-snapshot poller carries the
    /// same observation contract. `reason` is the setup error, for startup diagnostics.
    /// A native stream macOS REFUSED past the retry budget never lands here — that is
    /// `NativeStreamRefusedPastBudgetException`, and the daemon fails closed on it.
    | ContentPolling of reason: string

/// How the native FSEvents stream was refused: macOS said no on every
/// attempt of the retry budget. A persistent failure, not a transient one — nothing
/// was built, and the daemon's startup diagnosis names these three facts.
type NativeStartRefusal =
    {
        /// Attempts made: one per backoff entry, plus the first.
        Attempts: int
        /// Backoff actually waited, in milliseconds, across all retries.
        BackoffSpentMs: int
        /// The last refusal's message (`FSEventStreamStart returned false — ...`).
        LastRefusal: string
    }

module NativeStartRefusal =
    /// The one sentence the daemon prints for a refused start: what was refused,
    /// how much of the budget was spent, and what macOS said last.
    let describe (refusal: NativeStartRefusal) =
        $"macOS refused the native FSEvents stream on all %d{refusal.Attempts} attempts (%d{refusal.BackoffSpentMs} ms of backoff spent; last: %s{refusal.LastRefusal})"

/// Watcher construction did NOT produce a watcher: the native FSEvents stream was
/// refused past the retry budget. Raised out of `FileWatcher.create` on macOS with no
/// partial resource left behind; the polling fallback is never the answer to it.
type NativeStreamRefusedPastBudgetException(refusal: NativeStartRefusal) =
    inherit Exception(NativeStartRefusal.describe refusal)
    member _.Refusal = refusal

/// Holds disposable watchers monitoring a repository for F# file changes.
[<NoComparison; NoEquality>]
type FileWatcher =
    { Mode: WatcherMode
      Disposables: IDisposable list }

    interface IDisposable with
        member this.Dispose() =
            for d in this.Disposables do
                d.Dispose()

/// True if the file is `project.assets.json` — dotnet restore's materialized
/// package graph. Lives under `obj/`, so this check intentionally bypasses
/// `isGeneratedPath` (every other obj/ entry stays excluded).
let internal isProjectAssetsJson (path: string) =
    Path.GetFileName(path).Equals("project.assets.json", StringComparison.OrdinalIgnoreCase)

/// Returns true if the file path has a relevant extension and is not in obj/ or bin/.
/// `project.assets.json` is the documented exception: it lives in obj/ but is the
/// canonical post-`dotnet restore` signal that a project's package graph changed.
/// See docs/fr-auto-refresh-fsproj-changes.md.
let private isRelevantWith (isGenerated: string -> bool) (path: string) =
    if isProjectAssetsJson path then
        true
    else
        let ext = Path.GetExtension(path).ToLowerInvariant()

        let isRelevantExt =
            ext = ".fs"
            || ext = ".fsi"
            || ext = ".fsx"
            || ext = ".fsproj"
            || ext = ".sln"
            || ext = ".slnx"
            || ext = ".props"
            || ext = ".targets"

        isRelevantExt && not (isGenerated path)

/// `isRelevantFile` with the generated-output test read from the WHOLE path. For a
/// repo-relative path; a watcher over a root uses `isRelevantFileUnder`.
let internal isRelevantFile (path: string) =
    isRelevantWith PathFilter.isGeneratedPath path

/// `isRelevantFile` for a path under `root`: only the `obj/` and `bin/` below `root`
/// are build output (`PathFilter.isGeneratedUnder`).
let internal isRelevantFileUnder (root: string) (path: string) =
    isRelevantWith (PathFilter.isGeneratedUnder root) path

/// A root-level file fshw knows decides what every project compiles (`VerdictInputs.ToolKnownRootFileNames`:
/// Directory.Build.props/targets, global.json, nuget.config, the dependency lock files).
/// Outside the discovery roots, so nothing else admits it.
let internal isToolKnownRootFile (root: string) (path: string) =
    String.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetDirectoryName path),
        Path.TrimEndingDirectorySeparator root,
        StringComparison.Ordinal
    )
    && VerdictInputs.ToolKnownRootFileNames.Contains((Path.GetFileName path).ToLowerInvariant())

/// How a FileCommandPlugin pattern string matches paths (`WatchScope.FilePattern`, in
/// FsHotWatch.Core, where a pure lookup keys a plugin by the files it matches).
type FilePattern = WatchScope.FilePattern

module FilePattern =
    /// `WatchScope.FilePattern.parse`.
    let parse (pattern: string) : FilePattern = WatchScope.FilePattern.parse pattern

    /// `WatchScope.FilePattern.toString`.
    let toString (pattern: FilePattern) : string = WatchScope.FilePattern.toString pattern

    /// `WatchScope.FilePattern.matches`.
    let matches (pattern: FilePattern) (path: string) : bool =
        WatchScope.FilePattern.matches pattern path

    /// `WatchScope.FilePattern.syntheticPath`.
    let syntheticPath (root: string) (pattern: FilePattern) : string =
        WatchScope.FilePattern.syntheticPath root pattern

/// Like `isRelevantFile`, but also accepts files matching any of the given
/// FileCommandPlugin patterns (for non-source extensions like `.ratchet.json`).
let internal isRelevantFileOrExtra (root: string) (extraPatterns: FilePattern list) (path: string) =
    if isRelevantFileUnder root path then
        true
    else
        let matchesExtra =
            extraPatterns |> List.exists (fun p -> FilePattern.matches p path)

        matchesExtra && not (PathFilter.isGeneratedUnder root path)

/// Classify a file path as a solution, project, or source change.
/// `obj/project.assets.json` routes through `ProjectChanged` so the daemon
/// reacts to it identically to a raw `.fsproj` edit — same dispatch path,
/// same downstream invalidation + re-check semantics.
let internal classifyChange (path: string) =
    let ext = Path.GetExtension(path).ToLowerInvariant()

    if ext = ".sln" || ext = ".slnx" then
        SolutionChanged
    elif
        ext = ".fsproj"
        || ext = ".props"
        || ext = ".targets"
        || isProjectAssetsJson path
        || VerdictInputs.ToolKnownRootFileNames.Contains((Path.GetFileName path).ToLowerInvariant())
    then
        ProjectChanged [ path ]
    else
        SourceChanged [ path ]

/// Top-level directories whose events FSEvents drops in the kernel (`WatchScope.kernelExcludedDirs`).
let internal kernelExcludedDirs = WatchScope.kernelExcludedDirs

/// The exclusion prefixes for a native stream over `root` (at most
/// `MacFsEvents.MaxExclusionPaths`).
let internal kernelExclusions (root: string) =
    kernelExcludedDirs |> List.map (fun name -> Path.Combine(root, name))

/// What a stream over the whole of `root` passes on: F# inputs under the discovery
/// roots, solutions at the top level, and FileCommand patterns anywhere outside
/// build output.
let internal acceptsUnderRoot (root: string) (extraPatterns: FilePattern list) : string -> bool =
    let discoveryRoots = Discovery.discoveryRoots root

    fun path ->
        let ext = Path.GetExtension(path).ToLowerInvariant()

        (discoveryRoots |> List.exists (fun d -> WatchRouter.isWithin d path)
         && isRelevantFileOrExtra root extraPatterns path)
        || ((ext = ".sln" || ext = ".slnx") && Path.GetDirectoryName path = root)
        || isToolKnownRootFile root path
        || (extraPatterns |> List.exists (fun p -> FilePattern.matches p path)
            && not (PathFilter.isGeneratedUnder root path))

/// The part of `scope` a must-scan of `dir` covers: `dir` when it lies inside `scope`, all of
/// `scope` when `dir` contains it. `None` when they do not meet, or nothing is there.
let private rescanned (dir: string) (scope: string) : string option =
    if WatchRouter.isWithin scope dir then Some dir
    elif WatchRouter.isWithin dir scope then Some scope
    else None
    |> Option.filter Directory.Exists

/// The files a must-scan of `dir` finds that `acceptsUnderRoot` accepts: F# inputs under
/// `root`'s discovery roots, the solutions and root build files at its top level, and the
/// files its FileCommand patterns match.
let internal rescanUnderRoot (root: string) (extraPatterns: FilePattern list) (dir: string) : string seq =
    let accepts = acceptsUnderRoot root extraPatterns

    let sources (target: string) =
        SafeWalk.bestEffortFilePaths SafeWalk.SourceExcludedDirs "*" target

    seq {
        for target in Discovery.discoveryRoots root |> List.choose (rescanned dir) do
            yield! sources target
            // The one input that lives in build output.
            yield! SafeWalk.bestEffortFilePaths SafeWalk.ToolingExcludedDirs "project.assets.json" target

        if WatchRouter.isWithin dir root then
            yield! SafeWalk.filesIn root "*" |> Result.defaultValue [||]

        if not extraPatterns.IsEmpty then
            yield! rescanned dir root |> Option.toList |> Seq.collect sources
    }
    |> Seq.filter accepts

/// What the stream over one root passes on, and what a must-scan of it finds: the fixed
/// rules (`acceptsUnderRoot`), and the files the tests under `root` declare they depend on
/// (`DeclaredTestInputs`), which can be any file of the repository. No editor writes those
/// through an F# source, so without this rule an edit to one waited for a forced scan
/// (AUTOMATION-1597). One in a kernel-excluded directory still does.
type internal RootRules(root: string, extraPatterns: FilePattern list) =
    let fixedRules = acceptsUnderRoot root extraPatterns
    let declared = DeclaredTestInputs.Watched root

    /// Whether to look at `path`, which an event named.
    member _.Accepts(path: string) : bool =
        if fixedRules path then
            if DeclaredTestInputs.isSource path then
                declared.SourcesMoved()

            true
        else
            declared.Accepts path

    /// The files a must-scan of `dir` has to look at.
    member _.Rescan(dir: string) : string seq =
        // The events it stands for were lost, and any of them may have been a source's.
        declared.SourcesMoved()

        let targets =
            (DeclaredTestInputs.ofRepo root).Declarations |> DeclaredTestInputs.resolve root

        Seq.append (rescanUnderRoot root extraPatterns dir) (targets.Files |> Seq.filter (WatchRouter.isWithin dir))
        |> Seq.distinct

/// The one question both watchers ask of a path: have its BYTES changed since we
/// last looked at it?
///
/// A kernel notification does not answer that. FSEvents and `FileSystemWatcher`
/// both fire for a touch, for an open-for-write that wrote nothing, for a rewrite
/// with identical content, and for every path named in a coalesced batch. One
/// predicate, used by the native watcher and the polling one, is what keeps the two
/// from disagreeing about what a change is.
module internal ContentChange =
    /// True when `current` must be reported as a change against `previous`.
    /// `None` on either side means the file was not there, so absent-then-present
    /// and present-then-absent stay real changes instead of collapsing into
    /// "the hash differs".
    ///
    /// An unreadable file differs from everything, itself included: `ContentHash`'s
    /// sentinel is fail-closed, and a file nobody could read is never evidence that
    /// nothing happened.
    let differs (previous: string option) (current: string option) : bool =
        match previous, current with
        | None, None -> false
        | Some prior, Some latest ->
            not (ContentHash.isReadable latest)
            || not (String.Equals(prior, latest, StringComparison.Ordinal))
        | Some _, None
        | None, Some _ -> true

/// How far before a native stream started a file's last write must lie for a
/// coalesced rescan to record its first sighting without reporting it. File times
/// come from a coarser clock than `DateTime.UtcNow` (whole seconds on some
/// filesystems), so a write just after the start can be stamped just before it.
let internal coalescedFirstSightMargin = TimeSpan.FromSeconds 2.0

/// Whether a coalesced rescan's FIRST sighting of a file last written at
/// `lastWriteUtc` is one the stream started at `streamStartedAt` cannot owe anyone.
///
/// FSEvents coalesces or drops only events that happened after its stream started,
/// and any write since then moves the file's time past that start (less
/// `coalescedFirstSightMargin`). A file whose time lies before it was not written
/// while the stream ran; it is part of the tree the daemon's cold scan reads. With no
/// stream start recorded, nothing predates it.
///
/// Residual risk: a tool that writes a never-seen file with an OLD time (`cp -p`,
/// `tar -x`, `touch -t`) is missed by a coalesced rescan until that file's next write.
let internal predatesStream (streamStartedAt: DateTime option) (lastWriteUtc: DateTime) : bool =
    match streamStartedAt with
    | Some started -> lastWriteUtc < started - coalescedFirstSightMargin
    | None -> false

/// What a `ContentLedger` last knew of a path.
[<RequireQualifiedAccess>]
type private Sighting =
    /// A file was there when the watcher started. Its bytes were not read.
    | Listed
    /// It held these bytes (`ContentHash`).
    | Holding of hash: string
    /// Nothing was there.
    | Gone

/// What a watcher last saw at each path it reported on.
///
/// Starts with the NAMES of the files that are there (`StreamStarting`), so a file deleted
/// while the watcher runs is missed by nobody, and with none of their bytes: the first
/// notification for a path has nothing to compare against and emits, whether the file is
/// there or gone. That costs one redundant change per path over a daemon's lifetime, and
/// it errs toward reporting rather than toward missing an edit made before the watcher
/// existed.
///
/// A coalesced rescan is the exception (`Rescan`): it names every file under a root, so a
/// ledger without bytes would report the whole tree as created. There, a first sighting of
/// a file last written before the stream started is recorded silently (`predatesStream`).
///
/// FSEvents callbacks arrive on their own thread, so read-hash-record is one step
/// under the lock rather than three racing ones.
type internal ContentLedger() =
    let syncRoot = obj ()
    let mutable known: Map<string, Sighting> = Map.empty
    let mutable streamStartedAt: DateTime option = None

    // `silentFirstSight` sees a path whose bytes the ledger never read, holding a readable
    // file; true records its hash without reporting a change.
    let observe (silentFirstSight: string -> bool) (path: string) : bool =
        lock syncRoot (fun () ->
            let previous = Map.tryFind path known

            let current =
                if File.Exists(path) then
                    Some(ContentHash.ofFile path)
                else
                    None

            let now =
                match current with
                | Some hash -> Sighting.Holding hash
                | None -> Sighting.Gone

            known <- Map.add path now known

            match previous, current with
            | (None | Some Sighting.Listed), Some hash when ContentHash.isReadable hash && silentFirstSight path ->
                false
            // A path nobody had recorded and nothing is at was deleted before it was ever seen.
            | (None | Some Sighting.Listed), _ -> true
            | Some Sighting.Gone, _ -> ContentChange.differs None current
            | Some(Sighting.Holding prior), _ -> ContentChange.differs (Some prior) current)

    // `Observe` for a path a coalesced rescan found: a first sighting of a file last written
    // before the stream started is recorded without reporting a change. The bytes are read
    // BEFORE the write time, so a write landing between the two moves the time past the start
    // and is reported.
    let observeRescanned =
        observe (fun path -> predatesStream streamStartedAt (File.GetLastWriteTimeUtc path))

    /// Record that the native stream feeding this ledger is starting now, over a tree that
    /// holds `files`. Called before the stream is created, so the recorded time is never
    /// later than the stream's real start. A start tried again keeps what is recorded.
    member _.StreamStarting(files: string seq) =
        let listed = List.ofSeq files

        lock syncRoot (fun () ->
            streamStartedAt <- Some DateTime.UtcNow

            for path in listed do
                if not (known.ContainsKey path) then
                    known <- known.Add(path, Sighting.Listed))

    /// Read `path`, record what is there now, and report whether it differs from
    /// the last recorded observation.
    member _.Observe(path: string) : bool = observe (fun _ -> false) path

    /// The paths that changed under `dir`, given the files a must-scan of it found: each of
    /// those whose bytes changed, and each file recorded there that is there no longer, which
    /// no walk of the tree can name.
    member _.Rescan (dir: string) (found: string seq) : string list =
        let found = List.ofSeq found

        let recorded =
            lock syncRoot (fun () -> known)
            |> Map.toList
            |> List.choose (fun (path, sighting) ->
                match sighting with
                | Sighting.Gone -> None
                | Sighting.Listed
                | Sighting.Holding _ -> if WatchRouter.isWithin dir path then Some path else None)

        let missing = List.except found recorded
        found @ missing |> List.filter observeRescanned

/// One content-addressed view of the files a polling watcher is responsible for.
type internal PollingSnapshot =
    { Files: Map<string, string>
      UnreadableFiles: Set<string>
      Holes: Set<string> }

/// Assets live under obj, but bin can never contain a restore graph input.
let internal pollingAssetsExcludedDirs =
    SafeWalk.ToolingExcludedDirs |> Set.add "bin"

[<NoComparison; NoEquality>]
type internal PollTimer =
    { Arm: int -> unit
      Dispose: unit -> unit }

type internal PollTimerFactory = (unit -> unit) -> PollTimer

let internal takePollingSnapshotWith
    (walk: Set<string> -> string -> string -> SafeWalk.WalkResult)
    (topLevelSolutions: string -> string list * Set<string>)
    (repoRoot: string)
    (roots: string list)
    (extraPatterns: FilePattern list)
    =
    let files = ResizeArray<string>()
    let holes = ResizeArray<string>()

    let collect (accept: string -> bool) (walked: SafeWalk.WalkResult) =
        walked.Files
        |> List.iter (fun file ->
            if accept file.FullName then
                files.Add(file.FullName))

        walked.Skipped |> List.iter (fun skipped -> holes.Add(skipped.Path))

    for root in roots do
        // One source walk prunes every generated subtree. A second narrow walk
        // admits obj solely for project.assets.json while still pruning bin.
        walk SafeWalk.SourceExcludedDirs "*" root
        |> collect (isRelevantFileUnder repoRoot)

        walk pollingAssetsExcludedDirs "project.assets.json" root
        |> collect isProjectAssetsJson

    for extra in extraPatterns do
        let accept path =
            FilePattern.matches extra path
            && not (PathFilter.isGeneratedUnder repoRoot path)

        walk SafeWalk.SourceExcludedDirs (FilePattern.toString extra) repoRoot
        |> collect accept

    let solutions, solutionHoles = topLevelSolutions repoRoot
    files.AddRange(solutions)
    holes.AddRange(solutionHoles)

    // What the sources just found declare they depend on, wherever it lives.
    let declared =
        (DeclaredTestInputs.ofFiles files).Declarations
        |> DeclaredTestInputs.resolve repoRoot

    files.AddRange(declared.Files)

    let hashes =
        files
        |> Seq.distinct
        |> Seq.map (fun path -> path, ContentHash.ofFile path)
        |> Map.ofSeq

    { Files = hashes
      UnreadableFiles =
        hashes
        |> Map.toSeq
        |> Seq.choose (fun (path, hash) -> if ContentHash.isReadable hash then None else Some path)
        |> Set.ofSeq
      Holes = holes |> Set.ofSeq }

/// A deterministic snapshot watcher used when macOS cannot start its native
/// FSEvents stream. The first snapshot is only a baseline.
type internal PollingFileWatcher
    (
        repoRoot: string,
        onChange: FileChangeKind -> unit,
        extraPatterns: FilePattern list,
        startAutomatically: bool,
        snapshotOverride: (unit -> PollingSnapshot) option,
        timerFactoryOverride: PollTimerFactory option
    ) =
    let syncRoot = obj ()
    let roots = Discovery.existingDiscoveryRoots repoRoot
    let mutable disposed = false
    let mutable polling = false
    let mutable timer: PollTimer option = None

    let takeFilesystemSnapshot () =
        let topLevelSolutions rootPath =
            try
                let root = DirectoryInfo(rootPath)

                [ for pattern in [ "*.sln"; "*.slnx" ] do
                      yield!
                          root.GetFiles(pattern, SearchOption.TopDirectoryOnly)
                          |> Array.map (fun file -> file.FullName)
                  // The root-level build and toolchain files, which no discovery root holds.
                  yield!
                      root.GetFiles("*", SearchOption.TopDirectoryOnly)
                      |> Array.map (fun file -> file.FullName)
                      |> Array.filter (isToolKnownRootFile root.FullName) ],
                Set.empty
            with
            | :? IOException
            | :? UnauthorizedAccessException -> [], Set.singleton rootPath

        takePollingSnapshotWith SafeWalk.walk topLevelSolutions repoRoot roots extraPatterns

    let takeSnapshot = defaultArg snapshotOverride takeFilesystemSnapshot
    let mutable previous = (takeSnapshot ()).Files

    let emit change =
        if not disposed then
            try
                onChange change
            with ex ->
                Logging.warn "polling-watcher" $"change callback failed: %s{ex.Message}"

    let pollUnsafe () =
        let current = takeSnapshot ()

        let createdOrModified =
            current.Files
            |> Map.toSeq
            |> Seq.choose (fun (path, hash) ->
                if ContentChange.differs (Map.tryFind path previous) (Some hash) then
                    Some path
                else
                    None)
            |> Set.ofSeq

        let deleted =
            previous
            |> Map.toSeq
            |> Seq.choose (fun (path, _) ->
                if Map.containsKey path current.Files then
                    None
                else
                    Some path)
            |> Set.ofSeq

        previous <- current.Files

        Set.unionMany [ createdOrModified; deleted; current.UnreadableFiles ]
        |> Set.iter (classifyChange >> emit)

        if not current.Holes.IsEmpty then
            for hole in current.Holes do
                Logging.warn "polling-watcher" $"snapshot could not read %s{hole}; requesting conservative full refresh"

            emit SolutionChanged

    let tryPoll () =
        if Monitor.TryEnter(syncRoot) then
            try
                if not disposed && not polling then
                    polling <- true

                    try
                        pollUnsafe ()
                    finally
                        polling <- false
            finally
                Monitor.Exit(syncRoot)

    let scheduleNext () =
        lock syncRoot (fun () ->
            if not disposed then
                timer |> Option.iter (fun handle -> handle.Arm(1000)))

    do
        if startAutomatically then
            let defaultTimerFactory onTick =
                let systemTimer =
                    new Timer(TimerCallback(fun _ -> onTick ()), null, Timeout.Infinite, Timeout.Infinite)

                { Arm = fun dueMs -> systemTimer.Change(dueMs, Timeout.Infinite) |> ignore
                  Dispose = systemTimer.Dispose }

            let timerFactory = defaultArg timerFactoryOverride defaultTimerFactory

            timer <-
                Some(
                    timerFactory (fun () ->
                        try
                            tryPoll ()
                        with ex ->
                            Logging.warn "polling-watcher" $"snapshot failed: %s{ex.Message}"

                        scheduleNext ())
                )

            scheduleNext ()

    /// Run one snapshot/diff cycle. Overlapping or re-entrant polls are skipped.
    member _.Poll() = tryPoll ()

    interface IDisposable with
        member _.Dispose() =
            lock syncRoot (fun () ->
                if not disposed then
                    disposed <- true

                    timer |> Option.iter (fun handle -> handle.Dispose())
                    timer <- None)

/// Functions for creating file watchers.
module FileWatcher =
    /// Opens a native stream: directories, kernel exclusions, file handler, must-scan
    /// handler, latency in seconds.
    type internal NativeStreamFactory =
        string list -> string list -> (string -> unit) -> (string -> unit) -> float -> IDisposable

    type internal SystemWatcherSpec =
        { Directory: string
          IncludeSubdirectories: bool
          Filters: string list }

    /// What a system watcher tells its owner.
    [<NoComparison; NoEquality>]
    type internal SystemWatcherEvents =
        {
            /// Something happened at this path.
            OnPath: string -> unit
            /// Events were lost, a full kernel buffer among the causes: nothing says which.
            OnLost: exn -> unit
        }

    type internal SystemWatcherFactory = SystemWatcherEvents -> SystemWatcherSpec -> IDisposable
    type internal PollingWatcherFactory = string -> (FileChangeKind -> unit) -> FilePattern list -> IDisposable

    /// Bounded backoff for a native stream macOS transiently refuses.
    /// `BackoffMs` is the whole budget: one wait per retry, so an empty list means a
    /// single attempt. Only a `MacFsEvents.NativeStreamRefusedException` spends it.
    [<NoComparison; NoEquality>]
    type internal NativeStartRetry =
        { BackoffMs: int list
          Sleep: int -> unit }

    module internal NativeStartRetry =
        /// Waits doubling from `firstMs`, each capped at `capMs`, for as long as their
        /// total stays within `budgetMs`. Never shrinking: no short wait tacked on the end.
        let exponential (firstMs: int) (capMs: int) (budgetMs: int) : int list =
            let rec waits next spent =
                let wait = min next capMs

                if spent + wait > budgetMs then
                    []
                else
                    wait :: waits (min (wait * 2) capMs) (spent + wait)

            waits firstMs 0

        /// Sized from the refusals actually observed: macOS refused the stream for 50 s
        /// and 71 s, and a 1.3 s budget rescued neither. Exponential from 100 ms (a brief
        /// refusal costs a brief wait), each wait capped at 15 s, at most 90 s in total
        /// (85.5 s: 12 retries, 13 attempts), then the daemon fails closed. A healthy
        /// start pays none of it.
        let defaults =
            { BackoffMs = exponential 100 15_000 90_000
              Sleep = Thread.Sleep }

        /// One attempt, no waiting.
        let none = { BackoffMs = []; Sleep = ignore }

    /// What driving the native factory through the retry budget produced. A DU, not
    /// an exception the caller has to remember to re-raise: the fallback that handles
    /// `Faulted` cannot be reached by `RefusedPastBudget`.
    [<NoComparison; NoEquality>]
    type internal NativeStartOutcome =
        /// The stream started (on the first attempt or after a transient refusal).
        | Started of IDisposable
        /// Every attempt was refused. Persistent: the daemon must fail closed.
        | RefusedPastBudget of NativeStartRefusal
        /// A non-refusal fault. The generic polling fallback's case, unchanged.
        | Faulted of exn

    /// Run the native factory, retrying a refused start through the budget. Only a
    /// `MacFsEvents.NativeStreamRefusedException` is retried; any other exception is
    /// `Faulted` at once, and a refusal on the last attempt is `RefusedPastBudget`.
    let private startNativeWithRetry (retry: NativeStartRetry) (start: unit -> IDisposable) : NativeStartOutcome =
        let budgetMs = List.sum retry.BackoffMs
        let totalAttempts = retry.BackoffMs.Length + 1

        let rec attempt n spentMs backoff =
            let started =
                try
                    Started(start ())
                with
                | :? MacFsEvents.NativeStreamRefusedException as ex ->
                    RefusedPastBudget
                        { Attempts = n
                          BackoffSpentMs = spentMs
                          LastRefusal = ex.Message }
                | ex -> Faulted ex

            match started, backoff with
            | RefusedPastBudget refusal, delay :: rest ->
                Logging.warn
                    "watcher"
                    $"native FSEvents setup refused (attempt %d{n} of %d{totalAttempts}: %s{refusal.LastRefusal}); retrying in %d{delay} ms (%d{spentMs + delay} of %d{budgetMs} ms of backoff)"

                retry.Sleep delay
                attempt (n + 1) (spentMs + delay) rest
            | Started _, _ when n > 1 ->
                Logging.info
                    "watcher"
                    $"native FSEvents stream started on attempt %d{n} after %d{spentMs} ms of backoff"

                started
            | outcome, _ -> outcome

        attempt 1 0 retry.BackoffMs

    /// Whether a system watcher built from `spec` passes `path` on. The native
    /// subscription is one broad `*`; this is the exact pattern set, applied in-process.
    let internal specAccepts (spec: SystemWatcherSpec) (path: string) =
        let fileName = Path.GetFileName(path)

        spec.Filters
        |> List.exists (fun filter ->
            System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(filter, fileName, true))

    /// Start `watcher` on what `spec` names, telling `events`. Disposes it if it will not start.
    let internal startSystemWatcher (watcher: FileSystemWatcher) (events: SystemWatcherEvents) spec : IDisposable =
        try
            watcher.NotifyFilter <- NotifyFilters.LastWrite ||| NotifyFilters.FileName
            watcher.IncludeSubdirectories <- spec.IncludeSubdirectories
            // FileSystemWatcher.Filters silently misses later patterns on some
            // platforms. One broad native subscription keeps the handle/buffer
            // footprint constant; apply the exact pattern set in-process.
            watcher.Filter <- "*"

            let handleEvent (event: FileSystemEventArgs) =
                if specAccepts spec event.FullPath then
                    events.OnPath event.FullPath

            watcher.Changed.Add(handleEvent)
            watcher.Created.Add(handleEvent)
            watcher.Deleted.Add(handleEvent)
            // A rename names both ends, and the old one is a deletion.
            watcher.Renamed.Add(fun renamed ->
                if specAccepts spec renamed.OldFullPath then
                    events.OnPath renamed.OldFullPath

                handleEvent renamed)

            watcher.Error.Add(fun failed -> events.OnLost(failed.GetException()))
            watcher.EnableRaisingEvents <- true
            watcher :> IDisposable
        with ex ->
            watcher.Dispose()
            raise ex

    let private defaultSystemWatcherFactory events spec =
        startSystemWatcher (new FileSystemWatcher(spec.Directory)) events spec

    let private defaultPollingWatcherFactory repoRoot onChange extraPatterns =
        new PollingFileWatcher(repoRoot, onChange, extraPatterns, true, None, None) :> IDisposable

    /// One native stream over the whole worktree root, its tooling directories and
    /// nested checkouts excluded in the kernel, routing F# inputs under the discovery
    /// roots, top-level solutions and FileCommand patterns. One stream is one fseventsd
    /// client; a `FileSystemWatcher` per solution or pattern would each be another
    /// recursive, per-file client over the same root that no exclusion reaches.
    let private createMacOS
        (repoRoot: string)
        (onChange: FileChangeKind -> unit)
        (extraPatterns: FilePattern list)
        (latencySeconds: float)
        (nativeStartRetry: NativeStartRetry)
        (nativeStreamFactory: NativeStreamFactory)
        (pollingWatcherFactory: PollingWatcherFactory)
        : FileWatcher =
        // A notification names a path; it does not establish that the path changed.
        // One ledger for the per-file and must-scan callbacks, so a coalesced batch
        // and a single-file event agree about a given path.
        let ledger = ContentLedger()

        // FSEvents reports real paths. A root spelled through a symlink (`/var` is
        // `/private/var`) is watched at its real path and matched under both spellings.
        let watchRoot =
            match RepositoryIdentity.canonicalize repoRoot with
            | Ok canonical -> canonical.Value
            | Error _ -> repoRoot

        let roots = List.distinct [ repoRoot; watchRoot ]
        let rules = roots |> List.map (fun root -> RootRules(root, extraPatterns))

        let handle path =
            if rules |> List.exists _.Accepts(path) && ledger.Observe path then
                onChange (classifyChange path)

        // A coalesced native event means Apple requires a recursive scan of that subtree.
        let onCoalesced dirPath =
            rules
            |> Seq.collect _.Rescan(dirPath)
            |> ledger.Rescan dirPath
            |> List.iter (classifyChange >> onChange)

        // Once, before the first start: a file deleted while a refused start is retried is gone
        // from the tree, and no stream saw it go.
        let filesAtStart =
            List.zip roots rules
            |> List.collect (fun (root, rules) -> rules.Rescan root |> List.ofSeq)

        // Matched OUTSIDE any exception handler: the refusal is a value here, so
        // the polling fallback below cannot catch it (case 2).
        match
            startNativeWithRetry nativeStartRetry (fun () ->
                ledger.StreamStarting filesAtStart
                nativeStreamFactory [ watchRoot ] (kernelExclusions watchRoot) handle onCoalesced latencySeconds)
        with
        | Started nativeStream ->
            { Mode = WatcherMode.NativeEvents
              Disposables = [ nativeStream ] }
        | Faulted ex ->
            // The generic fallback: a non-refusal fault demotes this daemon to polling.
            Logging.warn
                "watcher"
                $"macOS file-event setup failed (%s{ex.Message}); using a 1-second content-snapshot polling watcher"

            { Mode = WatcherMode.ContentPolling ex.Message
              Disposables = [ pollingWatcherFactory repoRoot onChange extraPatterns ] }
        | RefusedPastBudget refusal ->
            // Nothing was built, so there is nothing to roll back; the daemon owns
            // the pidfile and lock and releases them.
            Logging.error "watcher" (NativeStartRefusal.describe refusal)
            raise (NativeStreamRefusedPastBudgetException refusal)

    /// macOS construction seam used by deterministic failure-path tests.
    let internal createWithNativeStream
        (repoRoot: string)
        (onChange: FileChangeKind -> unit)
        (extraPatterns: FilePattern list)
        (latencySeconds: float)
        (nativeStartRetry: NativeStartRetry)
        (nativeStreamFactory: NativeStreamFactory)
        =
        createMacOS
            repoRoot
            onChange
            extraPatterns
            latencySeconds
            nativeStartRetry
            nativeStreamFactory
            defaultPollingWatcherFactory

    /// Complete setup seam: native stream and polling fallback both injected.
    let internal createWithFactories
        (repoRoot: string)
        (onChange: FileChangeKind -> unit)
        (extraPatterns: FilePattern list)
        (latencySeconds: float)
        (nativeStartRetry: NativeStartRetry)
        (nativeStreamFactory: NativeStreamFactory)
        (pollingWatcherFactory: PollingWatcherFactory)
        =
        createMacOS
            repoRoot
            onChange
            extraPatterns
            latencySeconds
            nativeStartRetry
            nativeStreamFactory
            pollingWatcherFactory

    /// Where a system watcher must sit to see a declaration's files: the directory, whether
    /// the files may lie below it, and the name filter.
    let private declaredSpec (repoRoot: string) (declaration: DeclaredTestInputs.Declaration) : SystemWatcherSpec =
        match declaration with
        | DeclaredTestInputs.Declaration.File path ->
            let file = Path.Combine(repoRoot, path)

            { Directory = Path.GetDirectoryName file
              IncludeSubdirectories = false
              Filters = [ Path.GetFileName file ] }
        | DeclaredTestInputs.Declaration.Glob pattern ->
            { Directory = Path.TrimEndingDirectorySeparator(Path.Combine(repoRoot, DeclaredTestInputs.globRoot pattern))
              IncludeSubdirectories = true
              Filters = [ "*" ] }

    /// The system watchers over the files the tests declare they depend on. inotify watches
    /// directories, so each declaration outside what is watched needs a watcher of its own,
    /// opened when a source first declares it and kept until the daemon stops. A directory that
    /// does not exist yet gets one at the first source edit after it does.
    type private DeclaredSystemWatchers
        (
            repoRoot: string,
            onChange: FileChangeKind -> unit,
            onLost: exn -> unit,
            systemWatcherFactory: SystemWatcherFactory
        ) =
        let gate = obj ()
        let declared = DeclaredTestInputs.Watched repoRoot
        let mutable opened: Map<SystemWatcherSpec, IDisposable> = Map.empty
        let mutable disposed = false

        // A path the other watchers report is left to them.
        let reportedElsewhere path =
            isRelevantFileUnder repoRoot path
            && Discovery.discoveryRoots repoRoot
               |> List.exists (fun root -> WatchRouter.isWithin root path)

        let handle path =
            if not (reportedElsewhere path) && declared.Accepts path then
                onChange (classifyChange path)

        /// Read the declarations again and open what they now need.
        member _.SourcesMoved() =
            declared.SourcesMoved()

            let wanted =
                (DeclaredTestInputs.ofRepo repoRoot).Declarations
                |> List.map (declaredSpec repoRoot)
                |> List.distinct
                |> List.filter (fun spec -> Directory.Exists spec.Directory)

            lock gate (fun () ->
                if not disposed then
                    for spec in wanted do
                        if not (opened.ContainsKey spec) then
                            opened <- opened.Add(spec, systemWatcherFactory { OnPath = handle; OnLost = onLost } spec))

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    disposed <- true
                    opened |> Map.iter (fun _ watcher -> watcher.Dispose())
                    opened <- Map.empty)

    /// The non-macOS layout: one recursive system watcher per existing discovery
    /// root, one for top-level solutions, one per extra pattern, and those the tests'
    /// declared files need (`DeclaredSystemWatchers`). The factory is a parameter so the layout and routing are testable without live file events.
    let internal createPortable
        (repoRoot: string)
        (onChange: FileChangeKind -> unit)
        (extraPatterns: FilePattern list)
        (systemWatcherFactory: SystemWatcherFactory)
        : FileWatcher =
        // Nothing names the lost events' paths, so everything is looked at again, as the
        // polling watcher asks for what it could not read.
        let requestRefresh (failure: exn) =
            Logging.warn
                "watcher"
                $"file events were lost (%s{failure.Message}); requesting a conservative full refresh"

            onChange SolutionChanged

        let declaredWatchers =
            new DeclaredSystemWatchers(repoRoot, onChange, requestRefresh, systemWatcherFactory)

        let handle (path: string) =
            if DeclaredTestInputs.isSource path then
                declaredWatchers.SourcesMoved()

            if
                isRelevantFileOrExtra repoRoot extraPatterns path
                || isToolKnownRootFile repoRoot path
            then
                onChange (classifyChange path)

        let events =
            { OnPath = handle
              OnLost =
                fun failure ->
                    // One of the lost events may have been a source's.
                    declaredWatchers.SourcesMoved()
                    requestRefresh failure }

        // Top level: solutions, and the root build and toolchain files.
        let slnWatcher =
            systemWatcherFactory
                events
                { Directory = repoRoot
                  IncludeSubdirectories = false
                  Filters = [ "*.sln"; "*.slnx" ] @ (VerdictInputs.ToolKnownRootFileNames |> Set.toList) }

        // Each FileCommandPlugin pattern gets its own recursive watcher at the
        // repo root. .NET handles wildcard and literal filter forms.
        let extraWatchers =
            extraPatterns
            |> List.map (fun pattern ->
                systemWatcherFactory
                    events
                    { Directory = repoRoot
                      IncludeSubdirectories = true
                      Filters = [ FilePattern.toString pattern ] })

        let createFsw (dir: string) =
            if Directory.Exists(dir) then
                Some(
                    systemWatcherFactory
                        events
                        { Directory = dir
                          IncludeSubdirectories = true
                          Filters =
                            [ "*.fs"
                              "*.fsi"
                              "*.fsx"
                              "*.fsproj"
                              "*.props"
                              "*.targets"
                              "project.assets.json" ] }
                )
            else
                None

        let watchers =
            (Discovery.discoveryRoots repoRoot |> List.map createFsw) @ [ Some slnWatcher ]
            |> List.choose id

        declaredWatchers.SourcesMoved()

        { Mode = WatcherMode.NativeEvents
          Disposables = watchers @ extraWatchers @ [ declaredWatchers :> IDisposable ] }

    /// Create a FileWatcher that monitors src/ and tests/ for F#-relevant file changes,
    /// plus any files matching `extraPatterns` (from FileCommandPlugin patterns) across
    /// the full repo root. Patterns support both wildcard-suffix form (`*.ratchet.json`)
    /// and literal filenames (`coverage-ratchet.json`).
    /// Pass isMacOSOverride to force a specific code path (useful for testing).
    /// `latencySeconds` is the macOS FSEvents coalescing window (ignored on
    /// non-macOS, where .NET FileSystemWatcher has no equivalent knob).
    let create
        (repoRoot: string)
        (onChange: FileChangeKind -> unit)
        (isMacOSOverride: bool option)
        (extraPatterns: FilePattern list)
        (latencySeconds: float)
        : FileWatcher =
        let isMacOS =
            defaultArg
                isMacOSOverride
                (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                    System.Runtime.InteropServices.OSPlatform.OSX
                ))

        if isMacOS then
            createMacOS
                repoRoot
                onChange
                extraPatterns
                latencySeconds
                NativeStartRetry.defaults
                (fun dirs exclusions onFile onCoalesced latency ->
                    MacFsEvents.createExcluding dirs exclusions onFile onCoalesced latency :> IDisposable)
                defaultPollingWatcherFactory
        else
            createPortable repoRoot onChange extraPatterns defaultSystemWatcherFactory

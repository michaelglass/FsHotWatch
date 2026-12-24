/// The managed heap a daemon's type-checks may grow to before they pause (FSHW-158).
///
/// The checker keeps every current per-file type-check (`Daemon.checkerCacheSizes`), so a
/// cold scan's heap grows with the files it has checked. Above a bound on the heap the gate
/// holds back new checks, waits for the running ones to end, releases what the checker
/// keeps, and lets the checks go on. The checks after it compute again what they need of
/// the files before them.
///
/// The bound is on the heap and not on the process footprint: a release frees nothing
/// outside the GC, so growth there would pause the checks for nothing. That growth is not
/// covered here; the memory cap (`OperationWatchdog`) is what stops it.
module FsHotWatch.CheckMemory

open System
open System.Threading
open System.Threading.Tasks

let private gb (bytes: int64) = float bytes / 1073741824.0

/// The environment variable that overrides a daemon's bound, in GB.
[<Literal>]
let OverrideEnvVar = "FSHW_CHECK_MEMORY_GB"

/// The default bound for a process that may use `available` bytes: three eighths of them,
/// and at most 12 GB. The checks still running when it is passed add to it.
let defaultBound (available: int64) : int64 =
    min (12L * 1073741824L) (available / 8L * 3L)

/// A daemon's bound in bytes, from `FSHW_CHECK_MEMORY_GB` read through `getEnv` over
/// `defaultBound available`, with the warning to log when the variable is not a bound.
let resolveBound (getEnv: string -> string) (available: int64) : int64 * string option =
    let raw = getEnv OverrideEnvVar

    if String.IsNullOrWhiteSpace raw then
        defaultBound available, None
    else
        match
            Double.TryParse(raw.Trim(), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture)
        with
        | true, size when size > 0.0 && size < 1_000_000.0 -> int64 (size * 1073741824.0), None
        | _ ->
            let fallback = defaultBound available

            fallback,
            Some
                $"%s{OverrideEnvVar}=%s{raw} is not a positive number of GB; using the default bound %.1f{gb fallback} GB"

/// The heap size the next release waits for, after one that left `after`: the bound, or a
/// quarter above `after` when that is higher. What a release could not free is not the
/// checker's, and pausing again at the same size would free nothing again.
let limitAfter (bound: int64) (after: int64) : int64 = max bound (after + after / 4L)

/// Whether the `since` checks after a release are too few to release again, when the release
/// came `before` checks after the one before it. The checks after a release compute again
/// the files above their own, so the heap can be back at the bound within a few of them,
/// and releasing at each crossing did so 22 times in a scan of 120 files.
let tooSoon (before: int64) (since: int64) : bool = since * 2L < before

/// The heap size the gate acts above. It rises at most once between two releases, so what
/// the checker keeps stays bounded however long the daemon runs.
type private Limit =
    | AsReleased of int64
    /// A quarter above the heap that crossed the limit too soon after a release.
    | Raised of int64

    member this.Bytes =
        match this with
        | AsReleased bytes
        | Raised bytes -> bytes

/// What the gate reads and does.
[<NoComparison; NoEquality>]
type Seams =
    {
        /// The managed heap in bytes as the last collection left it, the heartbeat's `heap`.
        Heap: unit -> int64
        /// Collect what a release set free, so that `Heap` reads without it.
        Collect: unit -> Async<unit>
        Log: string -> unit
    }

/// How long after the first collection of a release the second one runs.
let private unwindMs = 100

/// The seams of a daemon that owns its process.
///
/// Two collections: a check gives its place back in its last step, so its stack can still
/// hold what it was checked against when the first one runs. Measured over 11 releases, the
/// first left 57 to 305 MB, and one 100 ms later 57 to 61 MB in all of them.
let processSeams: Seams =
    { Heap = fun () -> GC.GetGCMemoryInfo().HeapSizeBytes
      Collect =
        fun () ->
            async {
                OperationWatchdog.compactingCollect ()
                do! Async.Sleep unwindMs
                OperationWatchdog.compactingCollect ()
                OperationWatchdog.ageFreeRegions ()
            }
      Log = Logging.warn "check-memory" }

[<NoComparison; NoEquality>]
type private State =
    | Open
    /// No check starts. `drained` completes when the last running check ends, `reopened`
    /// when checks may start again.
    | Paused of drained: TaskCompletionSource * reopened: TaskCompletionSource

/// Admits checks while the managed heap is under `bound`, and above it runs `release`
/// with no check running. `release` drops the references; `seams.Collect` collects.
[<Sealed>]
type Gate(bound: int64, release: unit -> unit, seams: Seams) =
    let sync = Lock()
    let mutable state = Open
    let mutable running = 0
    let mutable limit = AsReleased bound
    let mutable releases = 0
    /// Checks admitted since the last release, and how many came between it and the one before.
    let mutable since = 0L
    let mutable before = 0L

    let signal () =
        TaskCompletionSource TaskCreationOptions.RunContinuationsAsynchronously

    /// Runs on its own, not in the check that found the heap over the limit: that check
    /// may be cancelled while it waits, and the others still need the gate reopened.
    let relieve (heapBefore: int64) (finishing: int) (drained: Task) (reopened: TaskCompletionSource) =
        async {
            try
                try
                    seams.Log
                        $"CHECK MEMORY: managed heap %.2f{gb heapBefore} GB is above %.2f{gb limit.Bytes} GB; pausing new checks while %d{finishing} finish, then releasing the checker's state"

                    do! Async.AwaitTask drained
                    release ()
                    do! seams.Collect()
                    let after = seams.Heap()
                    let next = limitAfter bound after

                    Locking.locked sync (fun () ->
                        limit <- AsReleased next
                        before <- since
                        since <- 0L
                        releases <- releases + 1)

                    seams.Log
                        $"CHECK MEMORY: released the checker's state, managed heap %.2f{gb heapBefore} GB -> %.2f{gb after} GB; checks go on, next pause above %.2f{gb next} GB. Growth outside the GC is not covered by this"
                with ex ->
                    // The gate must reopen, or no file is ever checked again.
                    Locking.locked sync (fun () -> limit <- AsReleased(limitAfter bound heapBefore))
                    seams.Log $"CHECK MEMORY: releasing the checker's state failed, checks go on: %s{ex.Message}"
            finally
                Locking.locked sync (fun () -> state <- Open)
                reopened.TrySetResult() |> ignore
        }

    /// Wait until a check may start: true once this one counts as running, false when `ct`
    /// gave up first. A check that got true calls `Leave` when it ends. `onEnter` runs under
    /// the lock at the moment it counts as running, so a caller cancelled right after knows
    /// that it owes a `Leave`: without one the gate would wait for it for ever.
    member this.Enter(ct: CancellationToken, onEnter: unit -> unit) : Async<bool> =
        // Under the lock.
        let start () =
            running <- running + 1
            since <- since + 1L
            onEnter ()

        async {
            let wait =
                Locking.locked sync (fun () ->
                    match state with
                    | Paused(_, reopened) -> Some reopened.Task
                    | Open ->
                        let heap = seams.Heap()

                        match limit with
                        | _ when heap <= limit.Bytes ->
                            start ()
                            None
                        | AsReleased crossed when tooSoon before since ->
                            let next = limitAfter bound heap

                            seams.Log
                                $"CHECK MEMORY: managed heap %.2f{gb heap} GB is above %.2f{gb crossed} GB only %d{since} check(s) after the last release: the files being checked need that much, so the next release waits until it passes %.2f{gb next} GB"

                            limit <- Raised next
                            start ()
                            None
                        | AsReleased _
                        | Raised _ ->
                            let drained, reopened = signal (), signal ()
                            state <- Paused(drained, reopened)

                            if running = 0 then
                                drained.TrySetResult() |> ignore

                            Async.Start(relieve heap running drained.Task reopened)
                            Some reopened.Task)

            match wait with
            | None -> return true
            | Some reopened ->
                let gaveUp = signal ()

                do!
                    async {
                        use _ = ct.Register(fun () -> gaveUp.TrySetResult() |> ignore)
                        let! _ = Task.WhenAny(reopened, gaveUp.Task) |> Async.AwaitTask
                        ()
                    }

                if ct.IsCancellationRequested then
                    return false
                else
                    return! this.Enter(ct, onEnter)
        }

    /// A check that `Enter` admitted has ended.
    member _.Leave() : unit =
        Locking.locked sync (fun () ->
            running <- running - 1

            match state with
            | Paused(drained, _) when running = 0 -> drained.TrySetResult() |> ignore
            | Paused _
            | Open -> ())

    /// How many times the checker's state was released.
    member _.Releases: int = Locking.locked sync (fun () -> releases)

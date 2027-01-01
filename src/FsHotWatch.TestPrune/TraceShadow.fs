/// Trace-based selection in shadow (`tests.traces.select: "shadow"`): beside a run,
/// compute which tests each traced project's recorded traces say must run, compare that
/// with the static selection the run actually launches, and log one line per project; once
/// the run has completed too, store the comparison and every failed test the trace selection
/// left out (a verified-failure miss) in the shadow store (`shadowStorePath`), which every
/// checkout of the repository shares.
///
/// No run waits for its shadow (FSHW-177: 6 of the 23 minutes of one check of Thellma). The
/// launch only pins the two databases as they are, which takes no copy; the rest runs on a
/// thread of its own, and a run that completes first leaves its row to be stored when the
/// shadow is done. A daemon that stops before then loses that row.
///
/// Shadow never changes a run: nothing here feeds the selection, the verdict, the
/// evidence or any cache, and every failure is one log line and a missing row.
namespace FsHotWatch.TestPrune

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open TestPrune.AstAnalyzer
open TestPrune.Trace

/// One project's shadow comparison, computed from the inputs of the launch.
type ShadowReading =
    {
        /// The environment fingerprint whose traces were read: the one predicted for the run.
        Fingerprint: string
        Selection: TraceSelect.Selection
        Comparison: TraceSelect.Comparison
        SelectMs: int64
    }

/// What R6 and R7 read at launch beside the traces, from the static selection's own inputs.
type ShadowFallbacks =
    {
        /// The seeds the static selection walked from.
        Seeds: string list
        /// The files changed since the last run, repo-relative.
        ChangedFiles: string list
        /// The static walk from seeds (the static selection's own query).
        StaticWalk: string list -> TestMethodInfo list
        /// The static file rules over changed files; `None` selects every test.
        FileFallback: string list -> TestMethodInfo list option
        /// Whether a file is an indexed source.
        IsIndexed: string -> bool
        /// A symbol's attribute names in the index.
        AttributesOf: string -> string list
    }

/// Fallback inputs that add nothing: no seed and no changed file.
[<RequireQualifiedAccess>]
module ShadowFallbacks =
    let none: ShadowFallbacks =
        { Seeds = []
          ChangedFiles = []
          StaticWalk = fun _ -> []
          FileFallback = fun _ -> Some []
          IsIndexed = fun _ -> false
          AttributesOf = fun _ -> [] }

/// What a shadow reads of the symbol index.
type ShadowIndex =
    {
        /// A project's indexed tests.
        UniverseOf: string -> TestMethodInfo list
        /// The symbol version hashes (`TraceIngest.versionHashes`).
        Versions: Map<string, string>
        Fallbacks: ShadowFallbacks
    }

/// The symbol index held as it was at a launch, until it is disposed.
type IPinnedIndex =
    inherit IDisposable
    /// Read the index as it was when it was pinned. Asked at most once.
    abstract Read: unit -> ShadowIndex

/// The inputs of one launch's shadow.
type ShadowLaunch =
    {
        Settings: TraceSettings
        RepoRoot: string
        Projects: string list
        StaticSelection: TestMethodInfo list
        /// Pin the symbol index as it is now. Called on the launch's own path, so it must be quick.
        PinIndex: unit -> IPinnedIndex
        /// Whether the tree on disk is still the one the run launched from.
        TreeHolds: unit -> bool
        /// The fingerprint a project's run will record (`FingerprintPrediction`), whose traces
        /// are the only ones read. `Error` says why it cannot be predicted.
        Predict: string -> Result<string, string>
        /// The environment a project's run is launched with (`TracedLaunch.hostEnvironment`), which
        /// the variables its traces name are compared with.
        HostEnvironment: string -> Map<string, string>
        Log: string -> unit
    }

/// Computes the shadows of one plugin instance beside its runs, one at a time, so launches
/// that follow each other quickly cannot pile up minutes of work.
type ShadowWorker() =
    let gate = obj ()
    let mutable computing: Task = Task.CompletedTask

    /// Run `work` on a thread of its own. `None`, without calling `pin`, while an earlier one is
    /// still being computed. `pin` runs on the caller's thread, `work` on what it returned.
    member _.TryStart (pin: unit -> 'pinned) (work: 'pinned -> 'result) : Task<'result> option =
        lock gate (fun () ->
            if computing.IsCompleted then
                let pinned = pin ()

                let task =
                    Task.Factory.StartNew(
                        (fun () -> work pinned),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    )

                computing <- task
                Some task
            else
                None)

[<RequireQualifiedAccess>]
module TraceShadow =
    /// The trace key of an indexed test: the compiled method name xUnit reports.
    let keyOf (t: TestMethodInfo) =
        TraceIngest.testKey t.TestProject t.TestClass (canonicalShortName t.TestMethod)

    /// The trace key of a failed test, from its project, class and method.
    let failureKey (project: string) (cls: string) (meth: string) = TraceIngest.testKey project cls meth

    let private dbPath (settings: TraceSettings) (repoRoot: string) = Path.Combine(repoRoot, settings.DbPath)

    /// Where shadow rows and misses are stored: `tests.traces.shadowDb` resolved against the
    /// repository root, else the repository's box-wide shadow store
    /// (`<shared cache>/cache/trace-shadow/<repository namespace>/shadow.db`). The traces
    /// stay in each checkout's own database; the measurement is shared, because a window
    /// needs more runs over more days than any one short-lived checkout sees.
    let shadowStorePath (settings: TraceSettings) (repoRoot: string) =
        match settings.ShadowDbPath with
        | Some path -> Path.Combine(repoRoot, path)
        | None ->
            Path.Combine(
                FsHotWatch.FsHwPaths.sharedCacheHome (),
                "cache",
                "trace-shadow",
                FsHotWatch.RepoIdentity.namespaceOf repoRoot,
                "shadow.db"
            )

    /// Keep `inputs` under `fingerprint` in the checkout's trace store, beside the ones ingestion
    /// keeps for what the run recorded, so a miss can name what differed (AUTOMATION-1497). A
    /// store that cannot be written loses only that name: the prediction stands.
    let private keepInputs (settings: TraceSettings) (repoRoot: string) (fingerprint: string) inputs =
        try
            using (TraceStore.Store.Open(dbPath settings repoRoot)) (fun store ->
                store.RecordFingerprintInputs(fingerprint, Fingerprint.toJson inputs))
        with _ ->
            ()

    /// The fingerprint `target`'s traced run will record (`FingerprintPrediction`), launched
    /// with the project's own environment: its `DOTNET_ROOT` and `DOTNET_ROLL_FORWARD` when it
    /// sets them, else this process's (`hostDotnetRoot`, `TracedLaunch.dotnetRootOfThisProcess`).
    /// `Error` says why it cannot be predicted.
    let predictFingerprint
        (settings: TraceSettings)
        (weave: TraceWeaveTests)
        (repoRoot: string)
        (target: ArtifactFreshness.RunnerTarget option)
        (projectEnv: (string * string) list)
        (hostDotnetRoot: unit -> string option)
        : Result<string, string> =
        let own (name: string) =
            projectEnv
            |> List.tryFind (fun (k, _) -> k = name)
            |> Option.map snd
            |> Option.orElse (Option.ofObj (Environment.GetEnvironmentVariable name))
            |> Option.filter (String.IsNullOrEmpty >> not)

        let dotnetRoot =
            projectEnv
            |> List.tryFind (fun (k, _) -> k = "DOTNET_ROOT")
            |> Option.map snd
            |> Option.orElseWith hostDotnetRoot

        match target, dotnetRoot with
        | None, _ -> Error "no-derivable-project"
        | _, None -> Error "no-dotnet-root"
        | Some t, Some root ->
            FingerprintPrediction.predict
                { RepoRoot = repoRoot
                  ProjectDir = t.ProjectDir
                  AssemblyName = t.AssemblyName
                  Files = settings.FingerprintInputs
                  Env = settings.FingerprintEnv
                  WeaveTests = TraceRun.weaveMode weave
                  DotnetRoot = root
                  RollForwardEnv = own "DOTNET_ROLL_FORWARD" }
            |> Result.map (fun inputs ->
                let fingerprint = Fingerprint.compute inputs
                keepInputs settings repoRoot fingerprint inputs
                fingerprint)

    /// A traced project whose tree-dependent inputs have been read: what is left reads only
    /// the two pinned databases.
    type private PreparedProject =
        {
            Project: string
            Fingerprint: string
            /// (kind, key) of every input the project's traces hold under `Fingerprint`.
            ClaimedInputs: (string * string) list
            /// The environment the project's run is launched with.
            HostEnvironment: Map<string, string>
            PrepareMs: int64
        }

    /// One project's reading against the traces recorded under its fingerprint: the one the
    /// launched run is predicted to record. An empty fingerprint (no prediction) reads no
    /// trace, so every test is selected.
    let private readingOf
        (store: TraceStore.Store)
        (index: ShadowIndex)
        (inputNow: string * string -> string option)
        (staticSelection: TestMethodInfo list)
        (prepared: PreparedProject)
        : ShadowReading =
        let clock = Stopwatch.StartNew()
        let project = prepared.Project
        let fingerprint = prepared.Fingerprint
        let fallbacks = index.Fallbacks

        let universe = index.UniverseOf project |> List.map keyOf

        let selection =
            TraceSelect.select
                project
                universe
                (store.ReadByScope(universe, fingerprint))
                index.Versions.TryFind
                inputNow
            |> TraceSelect.withFallbacks
                { Seeds = fallbacks.Seeds
                  ChangedFiles = fallbacks.ChangedFiles
                  Facts = store.SymbolFacts(project, fingerprint)
                  ClaimedInputs = prepared.ClaimedInputs
                  IsIndexed = fallbacks.IsIndexed
                  AttributesOf = fallbacks.AttributesOf
                  StaticWalk = fallbacks.StaticWalk >> List.map keyOf
                  FileFallback = fallbacks.FileFallback >> Option.map (List.map keyOf)
                  FileGaps = store.FileGaps project }

        let staticKeys =
            staticSelection
            |> List.filter (fun t -> t.TestProject = project)
            |> List.map keyOf

        { Fingerprint = fingerprint
          Selection = selection
          Comparison = TraceSelect.compare staticKeys selection
          SelectMs = prepared.PrepareMs + clock.ElapsedMilliseconds }

    /// Whether a stored input, as (kind, key), is an environment variable.
    let private isVariable (kind: string, _: string) =
        kind = TestPrune.Trace.Recorder.Contract.EnvironmentVariableKind

    /// The trace selection of every project of `launch` that has a recorded run, next to its
    /// static selection. What depends on the tree (the predicted fingerprints and the hashes of
    /// the inputs the traces name) is read first, and used only when the tree is still the
    /// launch's once all of it has been read; an edit after that changes nothing here.
    let private compute (launch: ShadowLaunch) (store: TraceStore.Store) (pinned: IPinnedIndex) : ShadowReading list =
        let inputNow = Collections.Generic.Dictionary<string * string, string option>()

        let prepare project =
            let clock = Stopwatch.StartNew()

            let fingerprint =
                match launch.Predict project with
                | Ok fingerprint -> fingerprint
                | Error why ->
                    launch.Log $"trace-shadow: %s{project} fingerprint not predicted, no trace read: %s{why}"
                    ""

            let claimed = store.ClaimedInputs(project, fingerprint)

            let environment = launch.HostEnvironment project

            // A file is hashed once for every project; a variable is each project's own.
            for input in claimed do
                if not (isVariable input || inputNow.ContainsKey input) then
                    inputNow.[input] <- TraceIngest.currentInputHash launch.RepoRoot environment input

            { Project = project
              Fingerprint = fingerprint
              ClaimedInputs = claimed
              HostEnvironment = environment
              PrepareMs = clock.ElapsedMilliseconds }

        let prepared =
            launch.Projects
            |> List.filter (fun project -> store.Runs project |> List.exists (fun r -> r.Status = TraceStore.Recorded))
            |> List.map prepare

        if prepared.IsEmpty then
            []
        elif not (launch.TreeHolds()) then
            launch.Log
                "trace-shadow: not computed: the tree moved after the launch, before the inputs the traces name were hashed"

            []
        else
            let index = pinned.Read()

            prepared
            |> List.map (fun project ->
                let hashNow input =
                    if isVariable input then
                        TraceIngest.currentInputHash launch.RepoRoot project.HostEnvironment input
                    else
                        inputNow.[input]

                let r = readingOf store index hashNow launch.StaticSelection project

                launch.Log(TraceSelect.logLine r.Selection r.Comparison r.SelectMs)
                r)

    let private logSkipped (log: string -> unit) (ex: exn) =
        log $"trace-shadow: skipped — %s{ex.GetType().Name}: %s{ex.Message}"

    /// Start computing `launch`'s shadow on `worker`, from the trace store and the symbol index
    /// pinned as they are now, and return at once. `None` when there is none to wait for:
    /// `select` is off, the shadow of an earlier run is still being computed, or a database
    /// could not be opened (the last two are logged). The task never faults: a shadow that fails
    /// is one log line and no reading.
    let atLaunch (worker: ShadowWorker) (launch: ShadowLaunch) : Task<ShadowReading list> option =
        match launch.Settings.Select with
        | SelectOff -> None
        | SelectShadow ->
            let pin () =
                let store = TraceStore.Store.OpenSnapshot(dbPath launch.Settings launch.RepoRoot)

                try
                    store, launch.PinIndex()
                with _ ->
                    (store :> IDisposable).Dispose()
                    reraise ()

            let work (store: TraceStore.Store, index: IPinnedIndex) =
                try
                    using store (fun store -> using index (compute launch store))
                with ex ->
                    logSkipped launch.Log ex
                    []

            try
                let started = worker.TryStart pin work

                if started.IsNone then
                    launch.Log "trace-shadow: not computed: the shadow of an earlier run is still being computed"

                started
            with ex ->
                logSkipped launch.Log ex
                None

    /// The fingerprint the run recorded `project`'s traces under, read from the checkout's
    /// trace database (ingestion has finished by completion), and whether anything was ever
    /// stored under `predicted`. `None` when the run recorded no traces for the project.
    let private recordedFingerprint (settings: TraceSettings) (repoRoot: string) (runId: string) (r: ShadowReading) =
        let path = dbPath settings repoRoot

        if File.Exists path then
            using (TraceStore.Store.Open path) (fun traces ->
                let project = r.Selection.TestProject

                let actual =
                    traces.Runs project
                    |> List.tryFind (fun run -> run.RunId = runId && run.Status = TraceStore.Recorded)
                    |> Option.map _.EnvFingerprint

                // A miss names the inputs that differed, from what was kept under each side.
                let missed =
                    actual
                    |> Option.filter (fun a -> r.Fingerprint <> "" && a <> r.Fingerprint)
                    |> Option.map (fun a ->
                        a,
                        match traces.FingerprintInputs r.Fingerprint, traces.FingerprintInputs a with
                        | Some predicted, Some recorded ->
                            "differs in: " + String.concat ", " (Fingerprint.diffJson predicted recorded)
                        | _ -> "inputs not kept")

                actual, not (traces.TestKeysOf(project, r.Fingerprint)).IsEmpty, missed)
        else
            None, false, None

    /// Store each reading under `runId`, with the tests of `failedKeys` its selection left
    /// out as verified-failure misses (each also logged). `ranInFull` says whether a project
    /// ran every test in this run: its row is a full-run row and records the trace
    /// selection's recall over the run's failures. `failedKeys` is `None` when the run left
    /// no complete report: nothing is judged, and a full row's recall is not measurable.
    /// Never throws.
    let atCompletion
        (settings: TraceSettings)
        (repoRoot: string)
        (readings: ShadowReading list)
        (runId: string)
        (ranInFull: string -> bool)
        (failedKeys: string list option)
        (log: string -> unit)
        : unit =
        if not readings.IsEmpty then
            try
                let recordPolicy =
                    match settings.Record with
                    | RecordFullRuns -> "full-runs"
                    | RecordEveryRun -> "every-run"

                let fingerprints =
                    readings |> List.map (recordedFingerprint settings repoRoot runId)

                using (TraceStore.Store.Open(shadowStorePath settings repoRoot)) (fun store ->
                    let at = DateTimeOffset.UtcNow
                    let failed = failedKeys |> Option.defaultValue []

                    List.zip readings fingerprints
                    |> List.iter (fun (r, (actual, predictedHadTraces, missed)) ->
                        let full = ranInFull r.Selection.TestProject

                        missed
                        |> Option.iter (fun (recorded, what) ->
                            log
                                $"trace-shadow: %s{r.Selection.TestProject} fingerprint prediction missed (predicted %s{r.Fingerprint}, recorded %s{recorded}): %s{what}")

                        let recall =
                            match full, failedKeys with
                            | false, _ -> "n/a: impact run"
                            | true, None -> "n/a: no complete report"
                            | true, Some keys -> TraceSelect.traceRecall r.Selection keys

                        let facts: TraceSelect.RowFacts =
                            { RunId = runId
                              Mode =
                                (if full then
                                     TraceStore.FullSuiteRun
                                 else
                                     TraceStore.ImpactRun)
                              RecordPolicy = recordPolicy
                              Fingerprint = r.Fingerprint
                              ActualFingerprint = actual
                              PredictedHadTraces = predictedHadTraces
                              RecordedAt = at
                              SelectMs = r.SelectMs
                              TraceRecall = recall }

                        store.RecordShadow(TraceSelect.row facts r.Selection r.Comparison)
                        let unknown = TraceSelect.unknownFailures r.Selection failed

                        if not unknown.IsEmpty then
                            let names = String.concat ", " unknown

                            log
                                $"trace-shadow: %d{unknown.Length} failed test(s) in %s{r.Selection.TestProject} that no traced key names: %s{names} — not judged as misses"

                        let misses = TraceSelect.verifiedFailureMisses r.Selection failed

                        if not misses.IsEmpty then
                            let names = String.concat ", " misses
                            store.RecordShadowMisses(runId, r.Selection.TestProject, at, misses)

                            log
                                $"trace-shadow: %d{misses.Length} verified-failure miss(es) in %s{r.Selection.TestProject}: %s{names} — failed while their traces said nothing they ran changed"))
            with ex ->
                log $"trace-shadow: not stored — %s{ex.GetType().Name}: %s{ex.Message}"

    /// `atCompletion` for a shadow that may still be computing: it runs once `readings` is there.
    /// The completed run does not wait for the task this returns.
    let storeWhenComputed
        (settings: TraceSettings)
        (repoRoot: string)
        (readings: Task<ShadowReading list>)
        (runId: string)
        (ranInFull: string -> bool)
        (failedKeys: string list option)
        (log: string -> unit)
        : Task =
        readings.ContinueWith(
            (fun (computed: Task<ShadowReading list>) ->
                atCompletion settings repoRoot computed.Result runId ranInFull failedKeys log),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default
        )

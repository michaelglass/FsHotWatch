module FsHotWatch.Daemon

// FS0057: `TransparentCompiler.CacheSizes` is marked experimental in FCS 43.*.
#nowarn "57"

open System
open System.IO
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open FSharp.Compiler.CodeAnalysis
open Ionide.ProjInfo
open System.Text.Json
open FsHotWatch.CheckCache
open FsHotWatch.CheckPipeline
open FsHotWatch.ErrorLedger
open FsHotWatch.Events
open FsHotWatch.FcsDiagnosticFilter
open FsHotWatch.Ipc
open FsHotWatch.Logging
open FsHotWatch.Plugin
open FsHotWatch.Watcher
open FsHotWatch.PluginHost
open FsHotWatch.ProjectGraph

/// Extract FCS diagnostics from check results and report to the error ledger.
/// Reports all severity levels (Error, Warning, Info, Hidden) with configurable
/// suppressed diagnostic codes.
let internal mapFcsSeverity =
    function
    | FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error -> DiagnosticSeverity.Error
    | FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Warning -> DiagnosticSeverity.Warning
    | FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Info -> DiagnosticSeverity.Info
    | FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Hidden -> DiagnosticSeverity.Hint

/// The projection that `reportFcsDiagnostics` reports FROM: FCS diagnostics in,
/// ledger entries plus self-incompatible faults out. Split out of the reporting
/// function rather than inlined there so the guarantee that matters can be
/// asserted against REAL `FSharpDiagnostic` values, instead of against a
/// re-implementation of the same mapping inside a test.
///
/// The guarantee: nothing in the returned `ErrorEntry list` was classified
/// `SelfIncompatible`. No filter here enforces that. It holds because
/// `FcsDiagnosticClass.SelfIncompatible` carries a `SelfIncompatibleDiagnostic`
/// and there is no function anywhere that produces an `ErrorEntry` from one.
let internal classifyFcsDiagnostics
    (suppressedCodes: Set<int>)
    (diagnostics: FSharp.Compiler.Diagnostics.FSharpDiagnostic[])
    : ErrorEntry list * FcsDiagnosticFilter.SelfIncompatibleDiagnostic list =
    let classified =
        diagnostics
        |> Array.map (fun d ->
            classifyDiagnostic
                (suppressedCodes.Contains d.ErrorNumber)
                d.Message
                (mapFcsSeverity d.Severity)
                d.StartLine
                d.StartColumn)

    let reportable =
        classified
        |> Array.choose (function
            | FcsDiagnosticClass.Reportable entry -> Some entry
            | FcsDiagnosticClass.Suppressed
            | FcsDiagnosticClass.SelfIncompatible _ -> None)
        |> Array.toList

    let selfIncompatible =
        classified
        |> Array.choose (function
            | FcsDiagnosticClass.SelfIncompatible d -> Some d
            | _ -> None)
        |> Array.toList

    reportable, selfIncompatible

/// What one file's FCS diagnostics write to the ledger, by key.
type internal FcsLedgerWrites =
    {
        /// Under `fcs`: findings about the reader's code.
        Findings: ErrorEntry list
        /// Under `fcs-internal`: faults in fshw's own checking.
        Internal: ErrorEntry list
        /// The self-incompatible diagnostics, for the warn lines.
        SelfIncompatible: FcsDiagnosticFilter.SelfIncompatibleDiagnostic list
    }

/// The ledger writes one file's FCS diagnostics become. Pure, and over real
/// `FSharpDiagnostic` values, so what reaches the verdict is asserted against the
/// function the daemon reports through rather than a re-implementation of it.
///
/// A file whose diagnostics include ANY self-incompatible one is a SUSPECT check:
/// every other diagnostic it produced goes under `fcs-internal` too (see
/// `FcsDiagnosticFilter.suspectCheckEntries` for why at its own severity, and never
/// as `Info`), so `Findings` is empty for it.
let internal fcsLedgerWrites
    (suppressedCodes: Set<int>)
    (toReal: string -> string)
    (project: string)
    (diagnostics: FSharp.Compiler.Diagnostics.FSharpDiagnostic[])
    : FcsLedgerWrites =
    let reportable, selfIncompatible =
        classifyFcsDiagnostics suppressedCodes diagnostics

    // Checked under a virtual root, or against a reference read from the import store,
    // a diagnostic can name a path in its text: the reader gets the worktree's
    // (`FileCheckResult.textToReal`).
    let reportable =
        reportable
        |> List.map (fun entry ->
            { entry with
                Message = toReal entry.Message
                Detail = entry.Detail |> Option.map toReal })

    match selfIncompatible with
    | [] ->
        { Findings = reportable
          Internal = []
          SelfIncompatible = [] }
    | _ ->
        { Findings = []
          Internal =
            selfIncompatibleLedgerEntries project selfIncompatible
            @ suspectCheckEntries reportable
          SelfIncompatible = selfIncompatible }

/// Log why `what`'s lookups missed: one line per project or plugin (AUTOMATION-1607).
let private logMissSummary (what: string) (misses: CheckCacheTally.MissTally) =
    for line in CheckCacheTally.MissTally.describe misses do
        Logging.info "cache" $"%s{what} miss: %s{line}"

/// File the checks a scan or change batch completed as `check` records (ADR-059 §17), and
/// say how many and how long it took. A no-op when check records are off.
let private persistCheckRecords (pipeline: CheckPipeline) =
    let sw = Diagnostics.Stopwatch.StartNew()
    let filed = pipeline.PersistCheckRecords()

    if filed > 0 then
        Logging.info "check-records" $"filed %d{filed} check record(s) in %d{sw.ElapsedMilliseconds} ms"

    // Checks whose key is provisional behind a file with no record: not filed, so a later
    // start re-checks them until that file is checked and filed (AUTOMATION-1606).
    for unknown, held in pipeline.ProvisionalAfterFiling do
        Logging.info
            "check-records"
            $"%d{held} check(s) not filed: provisional behind %s{unknown}, which has no check record in its project"

let private reportFcsDiagnostics (suppressedCodes: Set<int>) (host: PluginHost) (checkResult: Events.FileCheckResult) =
    // Live or replayed (ADR-059 §17): a replay reports the diagnostics its check filed.
    match FileCheckResult.diagnostics checkResult with
    | None -> ()
    | Some diagnostics ->
        // Only the host's configured codes are silenced here; the file's own `#nowarn` is
        // the compiler's to apply. TestPrunePlugin's `hasFcsErrors` cache-poisoning gate and
        // the analysis evidence a receipt is graded from (`FcsSuppression`) silence the same
        // codes, so the user-visible diagnostic stream, the gate and the receipt agree on
        // which are noise.
        //
        // The self-incompatible guard is deliberately NOT shared with that gate.
        // The gate's job is to REFUSE to trust a check that looks wrong, and a
        // self-incompatible diagnostic is exactly that signal; teaching the gate
        // to ignore it would make it flush symbols from the one run it most needs
        // to distrust. This path's job is the opposite: never tell a reader their
        // code is wrong on evidence that says nothing about it. The asymmetry
        // matters more now than when it was written — with the cause unknown,
        // this guard is the only thing between those diagnostics and a red gate,
        // so the conservative side must stay conservative.
        let fileName = AbsFilePath.value checkResult.File
        let project = Path.GetFileName checkResult.ProjectOptions.ProjectFileName

        let writes =
            fcsLedgerWrites suppressedCodes (FileCheckResult.textToReal checkResult) project diagnostics

        // A self-incompatible diagnostic still here is a fault in THIS process. The
        // check that produced it may have been re-checked once in `CheckPipeline`, or
        // may not have been (the daemon log says which); either way it survived. Say
        // so, loudly enough to be counted — the point of the guard is to MEASURE how
        // often this happens, not to make it invisible, and with the cause unknown
        // (see `FcsDiagnosticFilter`) the count is the only evidence anyone will
        // have to work from.
        selfIncompatibleLogLines project (Path.GetFileName fileName) writes.SelfIncompatible
        |> List.iter (Logging.warn "fcs")

        // Both ledger keys are written on EVERY check, one of them usually with
        // an empty list. That is the point: a key left alone keeps whatever the
        // previous check put there, so a fault that has since been cured would
        // outlive its cause under `fcs-internal` exactly as a fixed compile error
        // would under `fcs`.
        for plugin, entries in
            [ PluginActivity.FcsPluginName, writes.Findings
              PluginActivity.FcsInternalPluginName, writes.Internal ] do
            if entries.IsEmpty then
                host.ClearErrors(plugin, fileName, version = checkResult.Version)
            else
                host.ReportErrors(plugin, fileName, entries, version = checkResult.Version)

/// Apply the deps-freshness gate to one project before its files are checked.
/// Returns `true` when FCS analysis should proceed for the project, `false`
/// when it must be skipped (stale assets that couldn't be auto-recovered, or a
/// still-stale state we already attempted). On a fail-fast, exactly one Error
/// diagnostic is reported through the ledger under the `deps` plugin so the
/// aggregate verdict is non-zero and the phantom error-storm is never produced.
/// `None` gate (test daemons) always proceeds. Pure of FCS — only consults the
/// injected gate and reports/clears via the host.
let internal applyDepsGate
    (gate: (string -> DepsFreshness.GateResult) option)
    (host: PluginHost)
    (projPath: string)
    : bool =
    match gate with
    | None -> true
    | Some g ->
        match g projPath with
        | DepsFreshness.Proceed ->
            host.ClearErrors(DepsFreshness.PluginName, projPath)
            true
        | DepsFreshness.RecoveredOk ->
            Logging.info "deps" $"%s{Path.GetFileName projPath}: deps were stale — auto-restored OK"
            host.ClearErrors(DepsFreshness.PluginName, projPath)
            true
        | DepsFreshness.SkipAlreadyAttempted ->
            // Skipping is right — a project whose deps will not restore must not be
            // type-checked against an empty reference set, which produces a phantom
            // "namespace not found" storm. Skipping SILENTLY is not: this drops every
            // file of the project from the scan, and the scan still publishes its
            // generation. The diagnostic used to be assumed — inherited from the
            // `FailFast` of the first recovery attempt — but nothing keeps that entry
            // alive across a re-discovery, so the project could leave the scan with
            // nothing said about it at all.
            let message =
                $"%s{Path.GetFileName projPath}: deps still stale (recovery already attempted) — skipping FCS analysis"

            Logging.warn "deps" message

            let detail =
                "Every file in this project was left unchecked, so this scan did not cover the whole tree. "
                + "Restore the project's dependencies and re-run; the gate re-arms once its deps are observed fresh."

            host.ReportErrors(
                DepsFreshness.PluginName,
                projPath,
                [ ErrorLedger.ErrorEntry.errorWithDetail message detail ]
            )

            false
        | DepsFreshness.FailFast(message, detail) ->
            Logging.error "deps" message

            let entry =
                if System.String.IsNullOrEmpty detail then
                    ErrorLedger.ErrorEntry.error message
                else
                    ErrorLedger.ErrorEntry.errorWithDetail message detail

            host.ReportErrors(DepsFreshness.PluginName, projPath, [ entry ])
            false

/// Fingerprint fsproj files by path + content hash. Used by ScanAll to skip
/// expensive MSBuild re-evaluation when no project files have changed.
///
/// Content, not last-write time: a tool that rewrites a project file with the same
/// bytes (a checkout, a restore, a formatter) changes nothing MSBuild would evaluate,
/// and a stamp read as a change re-discovered the workspace and replaced the model
/// under a running scan. A file unreadable at the moment of the walk is left out, as a
/// file that vanished between the walk and the read is.
///
/// Shares both the discovery roots (`Discovery.findFsprojFiles`) and the exclude
/// semantics (`PathFilter.isExcludedPath`) with `discoverAndRegisterProjects`, so
/// the fingerprint tracks exactly the set of projects discovery would register: an
/// edit to a user-excluded fsproj must not churn it and trigger a spurious full
/// MSBuild re-evaluation.
///
/// AUTOMATION-1561: the project files are not all MSBuild evaluates. A root
/// `Directory.Build.props`/`.targets`, `global.json`, `nuget.config` or package manifest
/// (`VerdictInputs.ToolKnownRootFileNames`) and every `Directory.Build.props`/`.targets`
/// MSBuild imports on the way from a project up to the repo root change what every project
/// compiles. When such an edit's watcher event was missed, a fingerprint of `.fsproj` files
/// alone stayed equal, so `fshw check` neither re-discovered nor stopped answering from the
/// earlier scan. They are fingerprinted with the projects.
let internal fingerprintFsprojFiles (repoRoot: string) (excludePatterns: string list) =
    let isExcluded = PathFilter.isExcludedPath repoRoot excludePatterns

    let projects =
        Discovery.findFsprojFiles repoRoot |> List.filter (fun f -> not (isExcluded f))

    let root = (Path.GetFullPath repoRoot).TrimEnd(Path.DirectorySeparatorChar)

    // MGA-ERROR-REPORT-001:ok — an unreadable repo root lists nothing here; discovery reports it.
    let rootFiles =
        try
            Directory.EnumerateFiles root
            |> Seq.filter (fun f ->
                VerdictInputs.ToolKnownRootFileNames.Contains((Path.GetFileName f).ToLowerInvariant()))
            |> List.ofSeq
        with _ ->
            []

    // The Directory.Build files MSBuild imports between a project and the repo root (the
    // root's own are in `rootFiles`).
    let importedOnTheWay (project: string) =
        let rec up (dir: string) (found: string list) =
            if
                isNull dir
                || not (dir.StartsWith(root, StringComparison.Ordinal))
                || dir.Length <= root.Length
            then
                found
            else
                let here =
                    [ "Directory.Build.props"; "Directory.Build.targets" ]
                    |> List.map (fun name -> Path.Combine(dir, name))
                    |> List.filter File.Exists

                up (Path.GetDirectoryName dir) (here @ found)

        up (Path.GetDirectoryName(Path.GetFullPath project)) []

    projects @ rootFiles @ (projects |> List.collect importedOnTheWay)
    |> List.distinct
    |> List.choose (fun f ->
        ContentDedup.currentHash f
        |> Option.map (fun hash -> f, Convert.ToHexString hash))
    |> Set.ofList

/// Why a scan re-discovers: the project files whose content differs from the
/// hashes the last successful re-discovery (on any path) read, each named with what happened to
/// it. A re-discovery replaces the project model, and every run launched under the old
/// model has to account for that, so the log must say which write did it.
let internal fingerprintChangeLine
    (repoRoot: string)
    (previous: Set<string * string>)
    (current: Set<string * string>)
    : string =
    if Set.isEmpty previous then
        "Scan re-discovery: no project model has been discovered in this daemon yet"
    else
        let paths (fingerprint: Set<string * string>) = fingerprint |> Seq.map fst |> Set.ofSeq
        let before = paths previous
        let after = paths current

        let describe (path: string) =
            let rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/')

            if not (Set.contains path before) then $"%s{rel} (added)"
            elif not (Set.contains path after) then $"%s{rel} (removed)"
            else $"%s{rel} (rewritten)"

        let changed =
            Set.union (Set.difference current previous |> Set.map fst) (Set.difference previous current |> Set.map fst)
            |> Set.toList
            |> List.map describe

        let named = String.concat ", " changed
        $"Scan re-discovery: %d{changed.Length} project file(s) changed since the last discovery [%s{named}]"

/// After a scoped re-discovery, which of the projects it re-evaluated came back with
/// different compiler options. A re-evaluation that changed nothing still replaces the
/// model generation; saying so tells a spurious trigger (a restore that rewrote a file
/// with the same meaning) from a real compile-input change.
let internal reEvaluationOutcomeLine
    (repoRoot: string)
    (reEvaluated: string list)
    (before: Map<string, string>)
    (after: Map<string, string>)
    : string =
    let rel (path: string) =
        Path.GetRelativePath(repoRoot, path).Replace('\\', '/')

    let changed, unchanged =
        reEvaluated
        |> List.distinct
        |> List.partition (fun project -> Map.tryFind project before <> Map.tryFind project after)

    let names projects =
        projects |> List.map rel |> String.concat ", "

    $"Re-evaluation changed the compile inputs of %d{changed.Length} project(s) [%s{names changed}] and left %d{unchanged.Length} unchanged [%s{names unchanged}]"

/// `<projDir>/obj/project.assets.json` for a project file — restore's materialized
/// package graph, and the path `resolveAffectedProjects` maps back to this same
/// `.fsproj`. Both directions derive the shape here so neither can start naming a
/// path the other does not.
///
/// `None` when the project path has no directory part, which no discovered project
/// has.
let internal projectAssetsFileFor (fsproj: string) : string option =
    let directory = Path.GetDirectoryName(fsproj: string)

    if String.IsNullOrEmpty directory then
        None
    else
        Some(Path.Combine(directory, "obj", "project.assets.json"))

/// The daemon's root in the spelling the filesystem uses (`RepositoryIdentity.canonicalize`),
/// or the root as given when it cannot be canonicalized.
let internal watcherSpellingOf (repoRoot: string) : string =
    match RepositoryIdentity.canonicalize repoRoot with
    | Result.Ok canonical -> canonical.Value
    | Result.Error _ -> repoRoot

/// `path` spelled under `repoRoot` when it lies under `watcherRoot` (the root as a native
/// watcher reports it), so the daemon holds ONE spelling of each file. A path outside
/// `watcherRoot` is left as it is.
///
/// FSEvents reports real paths. A root spelled through a symbolic link (`/var` is
/// `/private/var` on macOS) is therefore reported under a spelling the daemon never wrote:
/// the project-content tracker (`observeProjectContent`), the loader's options and the
/// registered files all use the root as configured. Unrespelled, the first echo of each
/// project file was a first sighting under a new key, answered "changed", and re-discovered
/// the workspace for bytes the model already held; a source edit was checked twice, once
/// under each spelling.
///
/// A preprocessor may name the files it rewrote in either spelling (`CommandPreprocessor`
/// matches the batch it was handed). Their content is recorded as seen under that name, so
/// those names are respelled the same way, or the echo of a rewrite would re-trigger it.
let internal respellPathUnderRoot (repoRoot: string) (watcherRoot: string) (path: string) : string =
    let configured = repoRoot.TrimEnd Path.DirectorySeparatorChar
    let reported = watcherRoot.TrimEnd Path.DirectorySeparatorChar

    if configured = reported || configured = "" || reported = "" then
        path
    elif WatchRouter.isWithin reported path then
        configured + path.Substring reported.Length
    else
        path

/// `change` with every path respelled by `respellPathUnderRoot`.
let internal respellUnderRoot (repoRoot: string) (watcherRoot: string) (change: FileChangeKind) : FileChangeKind =
    let respell = respellPathUnderRoot repoRoot watcherRoot

    match change with
    | SourceChanged files -> SourceChanged(List.map respell files)
    | ProjectChanged files -> ProjectChanged(List.map respell files)
    | SolutionChanged -> SolutionChanged

/// Record the discovered project files' current content in `tracker`, so a watcher
/// echo carrying the SAME bytes the model was just built from is not admitted as a
/// change.
///
/// `ContentDedup.Tracker` answers "changed" for a path it has never seen. For a source
/// file that is the only honest answer — there is no prior. For a project file the
/// daemon is about to load its model from, a prior exists, and not supplying it costs a
/// full rediscovery: on a COLD daemon the tracker is empty, so the first `ProjectChanged`
/// for every `.fsproj` re-discovered the workspace and advanced the model generation,
/// whatever the file actually said. A cold `check` provokes exactly those echoes itself
/// — its `beforeRun` restore/build touches project state before the first scan — and the
/// generation that advanced underneath that scan is what superseded it.
///
/// TAKEN BEFORE THE LOADER READS, never after, and the ordering is the entire safety
/// argument. A write landing between this read and the loader's leaves the tracker
/// holding the OLDER bytes, so the echo still reports a change and the model is
/// re-discovered: that race costs a redundant rediscovery, never a missed one. Seeding
/// AFTER the load would invert it — the tracker would hold bytes the model was not built
/// from, and the one event that would have repaired it would be swallowed.
///
/// COVERS `obj/project.assets.json` as well as `.fsproj`. `Watcher.isRelevantFile`
/// admits both at the project tier, and a build's restore rewrites every project's
/// assets file — so seeding only `.fsproj` left the input a cold `check` is GUARANTEED
/// to touch with no prior at all. One redundant echo per project file is a bounded
/// cost; a scoped invalidation of every project in the tree, arriving while the initial
/// scan is still blocked on the build that provoked it, cancels that scan's in-flight
/// checks and buys a second full pass over the workspace.
///
/// Returns the projects it observed, so a caller can tell which projects a discovery
/// registered without this read (`observeAssetsReadUnobserved`).
let internal observeProjectContent
    (repoRoot: string)
    (excludePatterns: string list)
    (tracker: ContentDedup.Tracker)
    : string list =
    let isExcluded = PathFilter.isExcludedPath repoRoot excludePatterns

    let projects =
        Discovery.findFsprojFiles repoRoot |> List.filter (fun f -> not (isExcluded f))

    projects |> List.iter tracker.Observe

    // Seeded WITHOUT the exclude filter, because every assets file lives under `obj/`
    // and `isExcludedPath` excludes that whole subtree. `Watcher.isProjectAssetsJson`
    // bypasses the same filter, for the same reason and in the same direction: the
    // watcher admits these paths, so the tracker has to hold a prior for them or the
    // first echo of each is answered "changed" on its content-free default.
    projects |> List.choose projectAssetsFileFor |> List.iter tracker.Observe
    projects

/// How far before a discovery began an assets file's last write must lie for
/// `observeAssetsReadUnobserved` to count it as read by that discovery. File times come
/// from a coarser clock than `DateTime.UtcNow` (a kernel tick on Linux, whole seconds on
/// some filesystems), so a write just after the start can be stamped just before it.
let internal assetsWriteMargin = TimeSpan.FromSeconds 2.0

/// After a discovery, record the assets file of every project it registered that
/// no pre-load observation read (`preObserved`), when that file was last written before
/// the discovery began (`discoveryStartedAt`, less `assetsWriteMargin`).
///
/// The loader follows references out of the discovery roots — a `.sln` naming
/// `packages/analyzers/X.fsproj`, say — and `observeProjectContent` reads only inside
/// them. On a COLD daemon there is no previous model to name such a project either, so
/// its assets file had no prior and `restoredSinceDiscovery` answered "changed" for
/// bytes nothing had touched: the first scan replaced its model once, cancelling the
/// checks in flight and checking the tree twice.
///
/// Keeps the observe-before-read argument: a file written before the discovery began
/// holds the bytes the loader read. A file written after it may not, and stays
/// unobserved, so it still reports a change.
let internal observeAssetsReadUnobserved
    (tracker: ContentDedup.Tracker)
    (preObserved: Set<string>)
    (discoveryStartedAt: DateTime)
    (registered: string list)
    : unit =
    let cutoff = discoveryStartedAt - assetsWriteMargin

    registered
    |> List.filter (fun project -> not (Set.contains project preObserved))
    |> List.choose projectAssetsFileFor
    |> List.iter (fun assets -> tracker.ObserveIfWrittenBefore(assets, cutoff) |> ignore)

/// The projects whose `obj/project.assets.json` no longer holds the package graph the
/// discovery that loaded their model read (`observeProjectContent`). Their options
/// name the references that restore resolved THEN; checking under them reports every
/// type from a package the restore has since added as "not defined".
///
/// A cold tree has no assets file when discovery reads it, and the build a scan waits
/// on before checking is its first restore. The project-file fingerprint cannot see
/// that: no `.fsproj` changed. Compared by `ContentDedup.comparableHash`, so a restore
/// that rewrote only how it was invoked re-evaluates nothing.
let internal restoredSinceDiscovery (tracker: ContentDedup.Tracker) (projects: string list) : string list =
    projects
    |> List.filter (fun project -> projectAssetsFileFor project |> Option.exists tracker.ChangedSinceObserved)

[<Literal>]
let internal ProjInfoBinlogEnvVar = "FSHW_PROJINFO_BINLOG"

let internal projInfoLogDir (repoRoot: string) =
    Path.Combine(FsHwPaths.root repoRoot, "logs", "projinfo")

let internal isTruthyEnv (name: string) =
    match Environment.GetEnvironmentVariable(name) with
    | null
    | "" -> false
    | v ->
        let v = v.Trim()

        not (v.Equals("0", StringComparison.OrdinalIgnoreCase))
        && not (v.Equals("false", StringComparison.OrdinalIgnoreCase))

let internal countReferences (otherOptions: string[]) =
    otherOptions |> Array.sumBy (fun o -> if o.StartsWith("-r:") then 1 else 0)

/// Dumps source files, OtherOptions, and referenced project outputs to
/// `<logDir>/<ProjectName>.opts.txt` for diffing vs `dotnet build`.
let internal dumpProjectOptions (logDir: string) (fcsOptions: FSharpProjectOptions) : unit =
    try
        let name = Path.GetFileNameWithoutExtension(fcsOptions.ProjectFileName)
        let file = Path.Combine(logDir, $"%s{name}.opts.txt")

        let lines =
            seq {
                yield $"# Project: %s{fcsOptions.ProjectFileName}"
                yield $"# SourceFiles ({fcsOptions.SourceFiles.Length}):"
                yield! fcsOptions.SourceFiles |> Seq.map (fun f -> $"  %s{f}")
                yield $"# OtherOptions ({fcsOptions.OtherOptions.Length}):"
                yield! fcsOptions.OtherOptions |> Seq.map (fun o -> $"  %s{o}")
                yield $"# ReferencedProjects ({fcsOptions.ReferencedProjects.Length}):"
                yield! fcsOptions.ReferencedProjects |> Seq.map (fun r -> $"  %s{r.OutputFile}")
            }

        File.WriteAllLines(file, lines)
    with ex ->
        Logging.debug "discover" $"Could not dump options for %s{fcsOptions.ProjectFileName}: %s{ex.Message}"

/// TOTAL DISCOVERY FAILURE: `.fsproj` files were found on disk
/// and MSBuild evaluation loaded NONE of them.
///
/// WHAT HAPPENED. A transitive downgrade of `Microsoft.NET.StringTools` in a
/// published CLI made `LoadProject` throw `Method not found: 'Boolean
/// Microsoft.NET.StringTools.SpanBasedStringBuilder.Equals(System.String,
/// System.StringComparison)'` for all 18 projects of the consuming repo.
/// Discovery registered zero projects, so no plugin ever reported, and `confirm`
/// spent the FULL 60-minute verdict deadline waiting for a quiescence that could
/// not arrive — then blamed a wedged plugin and reported `coverage could not be
/// confirmed` with `plugins: []`. Every user-visible message pointed AWAY from
/// the cause; only `LoadProject FAILED` in the daemon log named it. An hour of
/// wall clock and a misdirecting reason string were most of the cost.
///
/// WHY `RunOnceOutput.failIfNoProjects` CANNOT SEE THIS, and why this is a second
/// guard rather than a fix to that one. That guard counts `.fsproj` files ON DISK
/// before any daemon work, and all 18 existed — it is structurally blind to a
/// load failure. The two ask different questions and both are worth asking: "is
/// there anything to load?" and "did any of it load?".
///
/// `None` for BOTH healthy states, and the first is deliberate: a tree with no
/// project files at all belongs to `failIfNoProjects` (and is already warned
/// about at the top of discovery), not here. Reporting it here would name a load
/// failure that did not happen — the exact sin this guard exists to end.
let internal totalDiscoveryFailure (fsprojFilesFound: int) (projectsLoaded: int) : string option =
    if fsprojFilesFound > 0 && projectsLoaded = 0 then
        Some
            $"PROJECT LOADING FAILED: MSBuild evaluation loaded 0 of %d{fsprojFilesFound} discovered project(s). \
              Nothing is registered, so no plugin can report and no test can run. This is NOT a \
              coverage, quiescence or wedged-plugin problem, whatever a later verdict says. \
              Read the per-project reason from the `LoadProject FAILED` lines in \
              %s{Logging.logPointer ()}. A silently downgraded app-local MSBuild support \
              assembly is one known cause."
    else
        None

/// Recognize the terminal across the JSON-RPC exception boundary, which does not
/// preserve the concrete `ConfigErrorException` type. The prefix is deliberately the same
/// stable phrase the human/log/verdict surfaces carry.
let internal isTotalDiscoveryFailureMessage (message: string) : bool =
    not (isNull message)
    && message.Contains("PROJECT LOADING FAILED:", StringComparison.Ordinal)

/// A captured cohort cannot publish after discovery admits a newer model.
type internal ModelSupersededException(generation: int64) =
    inherit
        InvalidOperationException(
            $"The captured project model generation {generation} was invalidated before scan publication."
        )

/// The generation a captured epoch stamps on its results: `Some` only when a
/// completed model was captured.
let internal modelGenerationOf ((epoch, snapshot): int64 * ProjectModel.Counts option) : int64 option =
    snapshot |> Option.map (fun _ -> epoch)

/// The verdict-wait admission decision. Kept separate from the RPC closure so
/// both branches are deterministic unit-testable: a known total loader failure
/// must never enter the potentially hour-long host wait.
type internal DiscoveryAdmission =
    { Generation: int64
      Failure: string option }

let internal waitForVerdictUnlessDiscoveryFailed
    (discoveryAdmission: unit -> Task<DiscoveryAdmission>)
    (waitForVerdict: Ipc.WaitBound -> Task<unit>)
    (bound: Ipc.WaitBound)
    : Task<unit> =
    task {
        let failIfNeeded admission =
            match admission.Failure with
            | Some reason -> raise (InvalidOperationException reason)
            | None -> ()

        let! admitted = discoveryAdmission ()
        failIfNeeded admitted
        let mutable admittedGeneration = admitted.Generation
        let mutable settled = false

        while not settled do
            do! waitForVerdict bound
            let! afterWait = discoveryAdmission ()
            failIfNeeded afterWait

            if afterWait.Generation = admittedGeneration then
                settled <- true
            else
                admittedGeneration <- afterWait.Generation
    }

/// The four distinct facts at the project-discovery boundary. `Loaded` is the
/// number returned by Ionide/MSBuild into the project graph; `Registered` is the
/// later FCS pipeline count. Keeping both prevents a registration defect from
/// being mislabeled as a loader failure.
/// The same four counts `ProjectModel` classifies, so a coordinator outcome and
/// a published observation can never disagree about what was discovered.
type internal DiscoverySnapshot = ProjectModel.Counts

/// Serializes every clear/load/map/register transaction and publishes only one
/// immutable, completed outcome. `InProgress` deliberately hides the preceding
/// outcome: a check arriving while a repair discovery is running must wait for
/// that attempt, not fail from either transient empty stores or stale failure.
type internal DiscoveryCoordinator(?publish: ProjectModel.Observation -> unit) =
    // A scan reading project state while rediscovery is clearing
    // it sees an empty model and reports NO TESTS RAN, which a consumer can read
    // as a pass. `Completed` already hides the preceding outcome while an attempt
    // is pending, but hiding it makes IN-FLIGHT and NOTHING-DISCOVERED the same
    // answer. Publishing the observation says WHICH, so a reader can wait instead
    // of concluding.
    let announce =
        match publish with
        | Some f -> f
        | None -> ignore

    let admission = new SemaphoreSlim(1, 1)
    let stateGate = Lock()
    let mutable generation = 0L
    let mutable completed: (int64 * DiscoverySnapshot) option = None
    let mutable pendingAttempts = 0
    // Held by a daemon that is going to discover, until its first attempt begins or its
    // startup scan ends without one, when it resolves. See `ExpectFirstDiscovery`.
    let mutable firstDiscoveryExpected: TaskCompletionSource option = None
    let mutable quiescence: TaskCompletionSource<unit> option = None
    // ADR-044: how `WithCurrent` publications ended. Written and read under `stateGate`.
    let mutable publications = ProjectModel.Publications.none

    // Announcements are published outside `stateGate`, so two of them can race. Each
    // takes its place in line under `stateGate`; one that arrives after a later
    // announcement was published is dropped rather than overwriting the newer answer.
    let announcementGate = Lock()
    let mutable announcementsIssued = 0L
    let mutable announcementPublished = 0L

    let issueAnnouncement () =
        announcementsIssued <- announcementsIssued + 1L
        announcementsIssued

    let publishInOrder (place: int64) (observation: ProjectModel.Observation) =
        Locking.locked announcementGate (fun () ->
            if place > announcementPublished then
                announcementPublished <- place
                announce observation)

    // Called under `stateGate`; the waiters' continuations run elsewhere.
    let endFirstDiscoveryExpectation () =
        firstDiscoveryExpected |> Option.iter _.SetResult()
        firstDiscoveryExpected <- None

    let waitForStableAdmission () : Task<int64 * DiscoverySnapshot option> =
        task {
            let mutable searching = true
            let mutable stable = 0L, None

            while searching do
                let observed =
                    Locking.locked stateGate (fun () ->
                        if pendingAttempts = 0 then
                            let snapshot = completed |> Option.map snd
                            Choice1Of2(generation, snapshot)
                        else
                            Choice2Of2(quiescence.Value.Task))

                match observed with
                | Choice1Of2 completed ->
                    stable <- completed
                    searching <- false
                | Choice2Of2 pending ->
                    let! _ = pending
                    ()

            return stable
        }

    // The epoch a cohort captures: the completed attempt and its counts, or the
    // requested generation with no completed model.
    let currentEpoch () =
        match completed with
        | Some(attempt, snapshot) -> attempt, Some snapshot
        | None -> generation, None

    member _.Completed =
        Locking.locked stateGate (fun () ->
            if pendingAttempts = 0 then
                completed |> Option.map snd
            else
                None)

    member _.RequestedGeneration = Locking.locked stateGate (fun () -> generation)

    /// How this coordinator's `WithCurrent` publications ended: accepted, or refused as stale.
    member _.Publications: ProjectModel.Publications =
        Locking.locked stateGate (fun () -> publications)

    /// What a reader should believe about the project model right
    /// now, as a value rather than an absence. `Completed` returns `None` both
    /// when an attempt is in flight and when nothing was ever observed; this
    /// distinguishes them, so a scan can wait for `Rediscovering` instead of
    /// treating it as an empty model.
    member _.Observation: ProjectModel.Observation =
        Locking.locked stateGate (fun () ->
            if pendingAttempts > 0 || (firstDiscoveryExpected.IsSome && completed.IsNone) then
                ProjectModel.Observation.Rediscovering generation
            else
                match completed with
                | Some(epoch, snapshot) -> ProjectModel.ofCompleted epoch snapshot
                | None -> ProjectModel.Observation.Unobserved)

    /// Declare that a discovery is coming: from here until the first attempt begins, a
    /// reader sees `Rediscovering` rather than `Unobserved`, which also describes a host that
    /// never discovers. A daemon serves before its startup scan begins, and the scan restores
    /// before it discovers, so without this a client that connects first is told there is
    /// no model, not to wait for one.
    member _.ExpectFirstDiscovery() =
        let announcement =
            Locking.locked stateGate (fun () ->
                if pendingAttempts = 0 && completed.IsNone && firstDiscoveryExpected.IsNone then
                    firstDiscoveryExpected <-
                        Some(TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))

                    Some(generation, issueAnnouncement ())
                else
                    None)

        announcement
        |> Option.iter (fun (attempt, place) -> publishInOrder place (ProjectModel.Observation.Rediscovering attempt))

    /// The startup scan ended. If it never reached a discovery, none is coming on its
    /// account: a reader waiting on the expectation is told so instead of waiting out its bound.
    member _.FirstDiscoveryNoLongerExpected() =
        let announcement =
            Locking.locked stateGate (fun () ->
                if firstDiscoveryExpected.IsSome then
                    endFirstDiscoveryExpectation ()

                    if pendingAttempts = 0 && completed.IsNone then
                        Some(issueAnnouncement ())
                    else
                        None
                else
                    None)

        announcement
        |> Option.iter (fun place -> publishInOrder place ProjectModel.Observation.Unobserved)

    /// Resolves once no first discovery is merely expected: its attempt has begun (wait for
    /// that with `WaitForStableAdmission` or `Capture`), or the startup scan ended without one.
    member _.WaitForFirstDiscoveryToBegin() : Task =
        Locking.locked stateGate (fun () ->
            match firstDiscoveryExpected with
            | Some expected -> expected.Task
            | None -> Task.CompletedTask)

    member _.WaitForCompletion() : Task<DiscoverySnapshot option> =
        task {
            let! _, completed = waitForStableAdmission ()
            return completed
        }

    member _.WaitForStableAdmission() = waitForStableAdmission ()

    /// Capture the model a cohort will publish against. Waits until no attempt is
    /// pending, then reads under the admission lease so no writer is between clear and
    /// completion while `read` copies state. `read` must only copy: an attempt admitted
    /// while it runs is found by `WithCurrent` at publication. A pending attempt that
    /// fails fails the capture with its error, as it fails verdict admission.
    member _.Capture<'T>(read: int64 * DiscoverySnapshot option -> 'T) : Async<'T> =
        let rec attempt () =
            async {
                let! _ = waitForStableAdmission () |> Async.AwaitTask
                let! ct = Async.CancellationToken
                do! admission.WaitAsync(ct) |> Async.AwaitTask

                let captured =
                    try
                        Locking.locked stateGate (fun () -> if pendingAttempts = 0 then Some(currentEpoch ()) else None)
                        |> Option.map read
                    finally
                        admission.Release() |> ignore

                match captured with
                | Some value -> return value
                | None -> return! attempt ()
            }

        attempt ()

    /// Publish only while the captured epoch is still the completed model and no
    /// attempt is pending. Validation and `write` share `stateGate`, so no attempt can
    /// begin between them. `write` must be a short publication that never waits on this
    /// coordinator.
    member _.WithCurrent<'T>(captured: int64 * DiscoverySnapshot option, write: unit -> 'T) : 'T =
        Locking.locked stateGate (fun () ->
            if pendingAttempts <> 0 || currentEpoch () <> captured then
                publications <-
                    { publications with
                        Refused = publications.Refused + 1L }

                raise (ModelSupersededException(fst captured))

            let written = write ()

            publications <-
                { publications with
                    Accepted = publications.Accepted + 1L }

            written)

    member _.Run<'T>(work: unit -> Async<DiscoverySnapshot * 'T>) : Async<'T> =
        async {
            let attempt, place =
                Locking.locked stateGate (fun () ->
                    generation <- generation + 1L
                    pendingAttempts <- pendingAttempts + 1
                    endFirstDiscoveryExpectation ()

                    if pendingAttempts = 1 then
                        quiescence <-
                            Some(TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously))

                    generation, issueAnnouncement ())

            // Announced OUTSIDE `stateGate`: a subscriber that reads the
            // coordinator back would deadlock against the lock it was published
            // under.
            publishInOrder place (ProjectModel.Observation.Rediscovering attempt)

            do! admission.WaitAsync() |> Async.AwaitTask

            try
                try
                    let! snapshot, result = work ()

                    let completion =
                        Locking.locked stateGate (fun () ->
                            completed <- Some(attempt, snapshot)
                            pendingAttempts <- pendingAttempts - 1

                            if pendingAttempts = 0 then
                                let completion = quiescence
                                quiescence <- None
                                Some(completion, issueAnnouncement ())
                            else
                                None)

                    // Only the attempt that quiesced the coordinator announces a
                    // settled model. While others are still pending the honest
                    // answer is still `Rediscovering`, which `Observation` reports.
                    // The announcement is made while this attempt still holds admission,
                    // so no cohort can capture the model before it is published.
                    match completion with
                    | Some(waiters, place) ->
                        waiters |> Option.iter (fun pending -> pending.TrySetResult() |> ignore)
                        publishInOrder place (ProjectModel.ofCompleted attempt snapshot)
                    | None -> ()

                    return result
                with ex ->
                    let completion =
                        Locking.locked stateGate (fun () ->
                            pendingAttempts <- pendingAttempts - 1

                            if pendingAttempts = 0 then
                                completed <- None
                                let completion = quiescence
                                quiescence <- None
                                Some(completion, issueAnnouncement ())
                            else
                                None)

                    // A failed attempt that quiesced the coordinator clears the
                    // completed outcome, so the honest published answer is that
                    // nothing has been observed — never a stale success.
                    match completion with
                    | Some(waiters, place) ->
                        waiters |> Option.iter (fun pending -> pending.TrySetException(ex) |> ignore)
                        publishInOrder place ProjectModel.Observation.Unobserved
                    | None -> ()

                    return raise ex
            finally
                admission.Release() |> ignore
        }

/// MSBuild evaluating in this process stands the PROCESS in each project it evaluates
/// and, when done, puts back the directory it found. Two evaluations overlapping in one
/// process (a repository host's sessions, a test host's daemons) put back each other's:
/// the later one to finish leaves the process standing in the earlier one's project, and
/// once that directory is deleted every relative path and every `Process.Start` in the
/// process fails. So evaluations run one at a time, each putting back where it started.
let private inProcessEvaluation = obj ()

// The trees in play between evaluations and deletions, and the monitor each side waits
// on for the other. Only a deletion and an evaluation in the same tree wait for each other.
let private trees = obj ()
/// The project directories of the evaluation in flight.
let mutable private evaluatingIn: string list = []
/// The directory the evaluation in flight puts the process back in when it finishes.
let mutable private returningTo: string option = None
/// The repository roots of the discoveries in flight, one entry per discovery.
let mutable private discoveringIn: string list = []
/// The roots being deleted.
let mutable private deleting: string list = []
let mutable private waitingOnTrees = 0

let private normalized (path: string) =
    // Symlinks resolved where the path still exists: the process reports where it stands
    // as `/private/var/…` on macOS for a directory created as `/var/…`.
    match RepositoryIdentity.canonicalize path with
    | Result.Ok canonical -> canonical.Value
    | Result.Error _ -> Path.TrimEndingDirectorySeparator(Path.GetFullPath path)

/// Whether `path` is `dir` or inside it.
let private inside (dir: string) (path: string) =
    let dir = normalized dir
    let path = normalized path

    path = dir
    || path.StartsWith(dir + string Path.DirectorySeparatorChar, StringComparison.Ordinal)

/// Whether a tree in `xs` and one in `ys` share directories: one is inside the other.
let private overlap (xs: string list) (ys: string list) =
    xs
    |> List.exists (fun x -> ys |> List.exists (fun y -> inside x y || inside y x))

/// Whether `path` is inside one of `roots`.
let private underAny (roots: string list) (path: string) =
    roots |> List.exists (fun root -> inside root path)

/// Wait on `trees`, whose lock the caller holds, until `blocked` is false.
let private waitOnTrees (blocked: unit -> bool) =
    while blocked () do
        waitingOnTrees <- waitingOnTrees + 1

        try
            Monitor.Wait trees |> ignore
        finally
            waitingOnTrees <- waitingOnTrees - 1

/// `xs` without one occurrence of each of `ys`.
let private withoutEach (ys: string list) (xs: string list) =
    ys
    |> List.fold
        (fun rest y ->
            match List.tryFindIndex ((=) y) rest with
            | Some i -> List.removeAt i rest
            | None -> rest)
        xs

/// Evaluate the projects in `projectDirs` alone in this process, putting back the
/// directory the process stood in. An evaluation whose projects, or that directory, are
/// in a tree being deleted waits for the deletion; a deletion of its projects' trees, or
/// of the directory it will put the process back in, waits for it.
let internal evaluateInProcessIn (projectDirs: string list) (load: unit -> 'a) : 'a =
    lock inProcessEvaluation (fun () ->
        let found =
            lock trees (fun () ->
                // Read and published at once: a deletion moves the process out of its
                // tree only while that tree is registered as deleting.
                waitOnTrees (fun () ->
                    overlap projectDirs deleting
                    || underAny deleting (Directory.GetCurrentDirectory()))

                let found = Directory.GetCurrentDirectory()
                evaluatingIn <- projectDirs
                returningTo <- Some found
                found)

        try
            load ()
        finally
            Directory.SetCurrentDirectory found

            lock trees (fun () ->
                evaluatingIn <- []
                returningTo <- None
                Monitor.PulseAll trees))

/// Run `discover`, which discovers the projects of the repository at `repoRoot`, with that
/// tree held against deletion. Discovery keeps writing in its tree after the evaluation
/// returns (registering the options, dumping them into `.fshw/logs/projinfo`), so a
/// deletion that waited for the evaluation alone deleted the tree under those writes, and
/// a loaded gate found the tree still there afterwards (FSHW-108). A discovery in a tree
/// being deleted waits for the deletion, as an evaluation does.
let internal discoveringUnder (repoRoot: string) (discover: Async<'a>) : Async<'a> =
    async {
        lock trees (fun () ->
            waitOnTrees (fun () -> overlap [ repoRoot ] deleting)
            discoveringIn <- repoRoot :: discoveringIn)

        try
            return! discover
        finally
            lock trees (fun () ->
                discoveringIn <- withoutEach [ repoRoot ] discoveringIn
                Monitor.PulseAll trees)
    }

/// Run `action` while no in-process evaluation runs: one in flight finishes first, and
/// none starts until `action` returns. An evaluation whose project directory is deleted
/// under it never returns, and leaves the process standing in a directory that no longer
/// exists, so whatever deletes a tree a daemon may still be evaluating in does it here.
let internal whileNoEvaluationRuns (action: unit -> 'a) : 'a = lock inProcessEvaluation action

/// Run `action`, which deletes the trees at `roots`, while no evaluation stands in them:
/// an evaluation in one of them, or one that will put the process back in one, finishes
/// first, as does a discovery in one of them (`discoveringUnder`), and none starts in one
/// until `action` returns. An evaluation elsewhere neither
/// waits nor is waited for, so deleting a tree no daemon evaluates in is not held behind
/// other evaluations, which have no bound.
let internal whileNoEvaluationRunsUnder (roots: string list) (action: unit -> 'a) : 'a =
    lock trees (fun () ->
        waitOnTrees (fun () ->
            overlap roots evaluatingIn
            || overlap roots discoveringIn
            || returningTo |> Option.exists (underAny roots))

        deleting <- roots @ deleting)

    try
        action ()
    finally
        lock trees (fun () ->
            deleting <- withoutEach roots deleting
            Monitor.PulseAll trees)

/// How many evaluations and deletions are waiting for each other's trees right now.
let internal treeWaiters () : int = lock trees (fun () -> waitingOnTrees)

/// Discover .fsproj files and register them with the graph and pipeline.
/// Uses Ionide.ProjInfo for MSBuild design-time evaluation to get real
/// assembly references, NuGet packages, and compiler flags.
let private discoverAndRegisterProjects
    (repoRoot: string)
    (loader: IWorkspaceLoader)
    (mapOptions: Types.ProjectOptions list -> FSharpProjectOptions list)
    (graph: ProjectGraph)
    (pipeline: CheckPipeline)
    (phases: DaemonPhases.Ledger)
    (excludePatterns: string list)
    (clearCheckCache: bool)
    : Async<DiscoverySnapshot> =
    discoveringUnder repoRoot
    <| async {
        // Discovery is wall time a `check` blocks on — 8 s
        // cold, 47 s when a project-file change provokes it mid-run — and no plugin
        // owns it. Recorded on every exit, with the evaluation's own summary line.
        use phase = phases.Begin DaemonPhases.Phase.Discover
        let isExcluded = PathFilter.isExcludedPath repoRoot excludePatterns

        let fsprojFiles =
            Discovery.findFsprojFiles repoRoot |> List.filter (fun f -> not (isExcluded f))

        if List.isEmpty fsprojFiles then
            // Surface zero-project discoveries: this is almost always a
            // misconfiguration (wrong working directory, an over-eager
            // .fshw.json `exclude` pattern, or an empty repo) and silently
            // running with no work to do hides the problem from users.
            let searched =
                Discovery.existingDiscoveryRoots repoRoot
                |> List.map (fun d -> Path.GetFileName(d.TrimEnd('/')))
                |> String.concat ", "

            let searched = if searched = "" then "src/, tests/" else searched

            Logging.warn
                "discover"
                $"No .fsproj files discovered under %s{searched} of %s{repoRoot}. Check `.fshw.json` exclude patterns or working directory."

        graph.PrepareForRediscovery()
        pipeline.PrepareForRediscovery(clearCheckCache = clearCheckCache)

        let logDir = projInfoLogDir repoRoot
        Directory.CreateDirectory(logDir) |> ignore

        let binlogDir =
            if isTruthyEnv ProjInfoBinlogEnvVar then
                let dir = Path.Combine(logDir, "binlogs")
                Directory.CreateDirectory(dir) |> ignore
                Some(DirectoryInfo(dir))
            else
                None

        // Subscribe to per-project load notifications so failures (ProjectNotRestored,
        // ReferencesNotLoaded, etc.) surface instead of being silently dropped from the
        // LoadProjects return seq. Without this, a project that fails design-time eval
        // just doesn't appear in `loaded` — callers never learn why references are missing.
        use _sub =
            loader.Notifications.Subscribe(fun state ->
                match state with
                | Types.WorkspaceProjectState.Failed(proj, reason) ->
                    Logging.error "discover" $"LoadProject FAILED for %s{Path.GetFileName proj}: %A{reason}"
                | Types.WorkspaceProjectState.Loading proj ->
                    Logging.debug "discover" $"Loading %s{Path.GetFileName proj}"
                | Types.WorkspaceProjectState.Loaded _ -> ())

        let sw = System.Diagnostics.Stopwatch.StartNew()
        Logging.info "discover" "Loading project options via MSBuild evaluation..."

        let mutable loadedCount = 0
        let mutable optionsMappedCount = 0
        let mutable registeredCount = 0

        try
            let loaded: Types.ProjectOptions list =
                evaluateInProcessIn (fsprojFiles |> List.map Path.GetDirectoryName) (fun () ->
                    match binlogDir with
                    | Some dir ->
                        Logging.info "discover" $"Binlog capture enabled: %s{dir.FullName}"

                        loader.LoadProjects(fsprojFiles, [], BinaryLogGeneration.Within dir)
                        |> Seq.toList
                    | None -> loader.LoadProjects(fsprojFiles) |> Seq.toList)

            loadedCount <- loaded.Length

            // Register projects in the graph using Ionide-derived data (not XML parse)
            // so source file lists match what FCS sees (handles globs, conditionals, generated files)
            for proj in loaded do
                if not (isExcluded proj.ProjectFileName) then
                    let absProject = AbsProjectPath.create proj.ProjectFileName
                    let sourceFiles = proj.SourceFiles |> List.map AbsFilePath.create

                    let references =
                        proj.ReferencedProjects
                        |> List.map (fun r -> AbsProjectPath.create r.ProjectFileName)

                    graph.RegisterProject(absProject, sourceFiles, references)

                    // Record MSBuild's OWN output path. Without it
                    // `GetCanonicalDllPath` returns None for every project in a live
                    // daemon — the TFM it needs arrives only via `RegisterFromFsproj`,
                    // which nothing in `src/` calls — so artifact examination has never
                    // run in production. `TargetPath` also survives a custom
                    // `<AssemblyName>`, which the filename-based inference cannot.
                    graph.RegisterProjectOutput(absProject, proj.TargetPath)

            let fcsOptionsList = mapOptions loaded
            optionsMappedCount <- fcsOptionsList.Length
            sw.Stop()

            Logging.info
                "discover"
                $"MSBuild evaluation complete: %d{loadedCount} loaded, %d{optionsMappedCount} options mapped in %.1f{sw.Elapsed.TotalSeconds}s"

            phase.Complete(Some $"MSBuild evaluation: %d{loadedCount} loaded, %d{optionsMappedCount} options mapped")

            // The line above reports the LOADED count and then the
            // loop below iterates it — and an empty list iterates zero times, which
            // is why total discovery failure used to read exactly like a repository
            // with nothing to do. This is the assertion that tells those two apart,
            // at ERROR so it is the loudest line in the one file the diagnosis has
            // to open anyway.
            match totalDiscoveryFailure fsprojFiles.Length loadedCount with
            | Some message -> Logging.error "discover" message
            | None -> ()

            for fcsOptions in fcsOptionsList do
                if not (isExcluded fcsOptions.ProjectFileName) then
                    try
                        let absProject = Path.GetFullPath(fcsOptions.ProjectFileName)
                        pipeline.RegisterProject(absProject, fcsOptions)
                        registeredCount <- registeredCount + 1
                        dumpProjectOptions logDir fcsOptions
                        let refCount = countReferences fcsOptions.OtherOptions

                        Logging.info
                            "discover"
                            $"Registered %s{Path.GetFileName fcsOptions.ProjectFileName} (%d{fcsOptions.SourceFiles.Length} files, %d{fcsOptions.OtherOptions.Length} opts, %d{refCount} refs)"
                    with ex ->
                        Logging.error
                            "discover"
                            $"Failed to register %s{Path.GetFileName fcsOptions.ProjectFileName}: %s{ex.Message}"
        with ex ->
            sw.Stop()
            Logging.error "discover" $"MSBuild evaluation failed (%.1f{sw.Elapsed.TotalSeconds}s): %s{ex.Message}"
            phase.Complete(Some $"MSBuild evaluation failed: %s{ex.Message}")

        return
            { Discovered = fsprojFiles.Length
              Loaded = loadedCount
              OptionsMapped = optionsMappedCount
              Registered = registeredCount }
    }

/// How many changed projects a scoped-invalidation line names before eliding.
[<Literal>]
let internal ScopedChangeNamesLogged = 8

/// The assembly the compiler writes for a project, from its `-o:` argument.
let private compiledAssembly (options: FSharpProjectOptions) : string option =
    options.OtherOptions
    |> Array.tryPick (fun argument ->
        if argument.StartsWith("-o:", StringComparison.Ordinal) then
            Some(Path.GetFullPath(argument.Substring 3, Path.GetDirectoryName options.ProjectFileName))
        else
            None)

/// Render the changed projects for the scoped-invalidation log line.
///
/// The COUNT is not the actionable fact; the NAMES are. "2 changed + 14 dependent"
/// tells a reader that something rewrote two project inputs mid-scan and refuses to
/// say which two — and the paths are in hand at the call site, emitted one line
/// earlier at DEBUG, which is the level nobody runs a long gate at. Recovering them
/// meant re-running the whole gate with logging raised.
///
/// Repo-relative rather than by file name: two projects in different directories can
/// share a `.fsproj` name, and a name that silently merges two subjects is how a
/// count becomes wrong rather than merely coarse.
///
/// Elides past `ScopedChangeNamesLogged` so a tree-wide invalidation cannot turn one
/// line into a screenful, and SAYS it elided rather than truncating silently.
let internal describeChangedProjects (repoRoot: string) (projects: string list) : string =
    let relative (path: string) =
        let rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/')

        if rel.StartsWith("..", StringComparison.Ordinal) then
            path
        else
            rel

    match projects with
    | [] -> ""
    | _ ->
        let shown = projects |> List.truncate ScopedChangeNamesLogged |> List.map relative
        let elided = projects.Length - shown.Length
        let names = String.concat ", " shown

        if elided > 0 then
            $" [%s{names}, and %d{elided} more]"
        else
            $" [%s{names}]"

/// Map a batch of changed project-tier paths (`.fsproj`, `.props`, or
/// `obj/project.assets.json`) to the set of *known* `.fsproj` paths whose FCS
/// state should be scoped-invalidated.
///
/// Returns `None` when the change is repo-wide and a full re-discovery is the
/// only safe response:
///   - any `.props` file (Directory.Build.props et al. affect every project),
///   - a `project.assets.json` or `.fsproj` under a directory that doesn't
///     match a currently-known project (a brand-new project the graph hasn't
///     registered yet — needs full discovery to pick up).
///
/// `Some projects` lists the affected known projects; the caller still expands
/// to transitive dependents before invalidating/re-checking. Order is not
/// significant.
let internal resolveAffectedProjects (knownProjects: string list) (changedPaths: string list) : string list option =
    let normalize (p: string) = Path.GetFullPath(p).Replace('\\', '/')

    let knownNorm = knownProjects |> List.map normalize

    let projDirToFsproj =
        knownNorm
        |> List.map (fun p -> (Path.GetDirectoryName(p: string)), p)
        |> Map.ofList

    let rec loop (acc: string list) (remaining: string list) =
        match remaining with
        | [] -> Some(List.distinct acc)
        | path :: rest ->
            let basename = Path.GetFileName(path: string)

            if basename.EndsWith(".props", StringComparison.OrdinalIgnoreCase) then
                None
            elif basename.Equals("project.assets.json", StringComparison.OrdinalIgnoreCase) then
                // <projDir>/obj/project.assets.json → owning <projDir>/<name>.fsproj
                let objDir = Path.GetDirectoryName(path: string)

                if isNull objDir then
                    None
                else
                    let projDir = normalize (Path.GetDirectoryName(objDir: string))

                    match Map.tryFind projDir projDirToFsproj with
                    | Some fsproj -> loop (fsproj :: acc) rest
                    | None -> None
            elif basename.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) then
                let norm = normalize path

                if List.contains norm knownNorm then
                    loop (norm :: acc) rest
                else
                    None
            else
                // Unexpected non-project path in a project-tier batch — be safe.
                None

    loop [] changedPaths

/// Re-discover projects and clear FCS errors for any files that were removed.
/// `clearCheckCache` controls whether the full check-result cache is dropped:
///   - `true` (full re-discovery): the conservative behavior — every cached
///     check result is discarded, so the subsequent re-check recomputes
///     everything. Used when the change is repo-wide (`.props`, solution,
///     new/removed project) and we can't reason about which projects are stale.
///   - `false` (scoped re-discovery): the project→options maps are rebuilt
///     (so file/project membership is fresh) but cached check results are
///     kept. Projects whose options didn't change keep their warm cache; the
///     caller is responsible for explicitly invalidating the affected project
///     and its transitive dependents (see `InvalidateProjectFiles`).
/// Returns the set of removed files.
/// Every registered project's compile-input identity under the model the pipeline holds
/// now: its options hash folded with the identities of the projects it references.
///
/// The options hash names paths inside the repository RELATIVELY, so two checkouts of one
/// repository holding the same compile inputs publish the same identity — what lets a
/// green earned in one be recognised in another (`TestEvidenceKey`). Within one checkout
/// the relative spelling is as distinguishing as the absolute one.
/// Per-project compile-input identities that name every in-repository path relatively —
/// a project's own options (by the caller's `ownHash`) and the projects it references —
/// so two checkouts holding the same compile inputs publish the same identities.
let internal portableProjectInputs
    (repoRoot: string)
    (projects: string list)
    (ownHash: string -> string option)
    (references: string -> string list)
    : Map<string, string> =
    ProjectModel.ProjectInputs.computeLabelled (CachePathIdentity.keyOf (Some repoRoot)) projects ownHash references

let internal registeredProjectInputs
    (repoRoot: string)
    (pipeline: CheckPipeline)
    (graph: ProjectGraph)
    : Map<string, string> =
    portableProjectInputs
        repoRoot
        (pipeline.GetRegisteredProjects())
        (fun project ->
            pipeline.GetProjectOptions project
            |> Option.map (CheckCache.getProjectOptionsHashRelativeTo (Some repoRoot)))
        (fun project ->
            graph.GetReferences(AbsProjectPath.create project)
            |> List.map AbsProjectPath.value)

let private rediscoverAndClearRemoved
    (repoRoot: string)
    (loader: IWorkspaceLoader)
    (mapOptions: Types.ProjectOptions list -> FSharpProjectOptions list)
    (discovery: DiscoveryCoordinator)
    (graph: ProjectGraph)
    (pipeline: CheckPipeline)
    (host: PluginHost)
    (logTag: string)
    (excludePatterns: string list)
    (contentTracker: ContentDedup.Tracker)
    (discoveredFingerprint: Set<string * string> option ref)
    (clearCheckCache: bool)
    =
    discovery.Run(fun () ->
        async {
            let oldFiles = graph.GetAllFiles() |> Set.ofList

            // Before the loader reads them — see `observeProjectContent`. Hashes taken
            // earlier than the read can only be older, which costs a redundant
            // re-discovery on the next scan, never a missed one.
            let discoveryStartedAt = DateTime.UtcNow
            let fingerprint = fingerprintFsprojFiles repoRoot excludePatterns
            let inRoots = observeProjectContent repoRoot excludePatterns contentTracker

            // And every project the model being replaced held. The loader follows
            // project references out of the discovery roots, and a project it reached
            // that way is registered, so `restoredSinceDiscovery` asks about its assets
            // file, but `observeProjectContent` never reads it. Unobserved, that file
            // answers "changed" for good: each scan re-discovered, the re-discovery again
            // recorded nothing, and the scan ran out of attempts with the bytes
            // untouched. Recorded here, the same bytes re-discover at most once.
            let previousModel = pipeline.GetRegisteredProjects()

            previousModel
            |> List.choose projectAssetsFileFor
            |> List.iter contentTracker.Observe

            let! completed =
                discoverAndRegisterProjects
                    repoRoot
                    loader
                    mapOptions
                    graph
                    pipeline
                    host.Phases
                    excludePatterns
                    clearCheckCache

            // And what neither read: a project first reached outside the roots.
            observeAssetsReadUnobserved
                contentTracker
                (Set.ofList (inRoots @ previousModel))
                discoveryStartedAt
                (pipeline.GetRegisteredProjects())

            // A total loader failure is retryable with unchanged bytes, so it records no
            // stamps a scan would then skip on.
            if totalDiscoveryFailure completed.Discovered completed.Loaded |> Option.isNone then
                discoveredFingerprint.Value <- Some fingerprint

            let newFiles = graph.GetAllFiles() |> Set.ofList
            let removedFiles = Set.difference oldFiles newFiles

            // EVERY plugin, not just `fcs`. The phantom finding that
            // makes a renamed file a permanently red gate is TestPrune's
            // "symbol analysis failed — Parse errors", and clearing only the FCS
            // ledger left it standing.
            for file in removedFiles do
                host.ClearFileEverywhere(AbsFilePath.value file)

            if not removedFiles.IsEmpty then
                Logging.info logTag $"Cleared errors for %d{removedFiles.Count} removed files"

            return completed, (completed, removedFiles)
        })

/// Manages TaskCompletionSource instances for signal-based WaitForScan.
[<NoComparison; NoEquality>]
type private ScanSignalMsg =
    | WaitFor of afterGen: int64 * TaskCompletionSource<unit>
    | Signal of newGen: int64
    /// A scan request was admitted. Waiters registered from now on belong to it.
    | ObserveScan of Task<unit>
    /// That request's receipt settled: its completed generation, or its failure.
    | ScanSettled of Task<unit> * Result<int64, exn>
    /// Test seam: resolves once every message posted before it has been handled.
    | Drained of TaskCompletionSource<unit>
    /// Test seam: see ErrorLedger.LedgerMsg.RaiseFaultForTest
    /// for the rationale. Production messages don't have a natural failure
    /// mode, so this is the only realistic way to verify the agent surfaces
    /// programming bugs instead of swallowing them.
    | RaiseFaultForTest of exn

/// The failure a settled, unsuccessful scan receipt stands for. One cancelled rather than
/// failed carries no exception of its own, so it stands for its cancellation; reading
/// its `Exception` crashed the scan-signal agent and left every later waiter hanging.
let private scanFailure (settled: Task<unit>) : exn =
    match settled.Exception with
    | null -> OperationCanceledException "the scan request was cancelled before it settled" :> exn
    | failure -> failure.GetBaseException()

/// Wakes `WaitForScan` callers. A waiter bound to a scan request resolves when that
/// request settles, and receives its failure if it fails, instead of hanging on a
/// generation that request will never produce. An unbound waiter resolves when the scan
/// generation passes the one it asked about.
type ScanSignal(?cancellationToken: CancellationToken) =
    // The most recently admitted request, read without the mailbox by
    // `WaitForGeneration`'s fast path. Written before its `ObserveScan` is posted, so a
    // caller whose request was admitted before it asked always sees it.
    let mutable latestObserved: Task<unit> = null

    let satisfied afterGeneration generation =
        if afterGeneration >= 0L then
            generation > afterGeneration
        else
            generation > 0L

    let agent =
        MailboxProcessor.Start(
            (fun inbox ->
                // latestGeneration latches the most recent SignalGeneration so a
                // WaitFor that arrives after the signal can resolve immediately.
                // Without this, a race between a scan signalling completion and the
                // client posting WaitFor leaves the waiter hanging. latestReceipt is
                // the most recently admitted scan request, kept after it fails so a
                // waiter that registers late still learns why.
                let rec loop
                    (latestGeneration: int64)
                    (latestReceipt: Task<unit> option)
                    (waiters: (int64 * Task<unit> option * TaskCompletionSource<unit>) list)
                    =
                    async {
                        let! msg = inbox.Receive()

                        // No inner try/with: the body is a typed match over messages
                        // we own, so anything that throws is a programming bug and
                        // must surface via `agent.Error` (exposed as `AgentCrashed`)
                        // rather than silently looping in the original state.
                        match msg with
                        | WaitFor(afterGeneration, tcs) ->
                            let pending =
                                latestReceipt
                                |> Option.filter (fun receipt -> not receipt.IsCompletedSuccessfully)

                            // The caller's own request answers before the generation does.
                            // A generation already past the one quoted can be another scan's,
                            // completed while this request waited behind it; resolving on it
                            // would hand that scan's evidence to this caller and drop this
                            // request's failure.
                            match pending with
                            | Some receipt when receipt.IsCompleted ->
                                // A completed unsuccessful receipt failed or was cancelled;
                                // `scanFailure` names either.
                                tcs.TrySetException(scanFailure receipt) |> ignore
                                return! loop latestGeneration latestReceipt waiters
                            | None when satisfied afterGeneration latestGeneration ->
                                Logging.debug
                                    "scan-signal"
                                    $"WaitFor(%d{afterGeneration}) — already satisfied (latest=%d{latestGeneration}), resolving"

                                tcs.TrySetResult(()) |> ignore
                                return! loop latestGeneration latestReceipt waiters
                            | _ ->
                                Logging.debug "scan-signal" $"WaitFor(%d{afterGeneration}) — registering waiter"

                                return!
                                    loop latestGeneration latestReceipt ((afterGeneration, pending, tcs) :: waiters)

                        | ObserveScan receipt ->
                            // A waiter already bound to an unsettled request keeps it: a
                            // recovery queued behind a failing scan cannot turn that
                            // failure green.
                            let bound =
                                waiters
                                |> List.map (fun (afterGeneration, previous, tcs) ->
                                    match previous with
                                    | Some earlier when not earlier.IsCompletedSuccessfully ->
                                        afterGeneration, previous, tcs
                                    | _ -> afterGeneration, Some receipt, tcs)

                            return! loop latestGeneration (Some receipt) bound

                        | ScanSettled(receipt, Result.Error failure) ->
                            let failed, remaining =
                                waiters
                                |> List.partition (fun (_, bound, _) ->
                                    bound |> Option.exists (fun task -> obj.ReferenceEquals(task, receipt)))

                            for _, _, tcs in failed do
                                tcs.TrySetException(failure) |> ignore

                            return! loop latestGeneration latestReceipt remaining

                        | ScanSettled(receipt, Ok newGeneration) ->
                            // A waiter bound to a request resolves when that request
                            // settles, whatever generation it asked about: a request can
                            // be answered by a scan that already completed, without a new
                            // generation.
                            return!
                                resolve latestGeneration latestReceipt waiters newGeneration (fun bound ->
                                    obj.ReferenceEquals(bound, receipt))

                        | Signal newGeneration ->
                            return! resolve latestGeneration latestReceipt waiters newGeneration (fun _ -> false)

                        | Drained tcs ->
                            tcs.TrySetResult(()) |> ignore
                            return! loop latestGeneration latestReceipt waiters

                        | RaiseFaultForTest ex -> raise ex
                    }

                // Resolves the unbound waiters `newGeneration` satisfies and the bound
                // ones whose request `settled` names.
                and resolve latestGeneration latestReceipt waiters newGeneration settled =
                    let toSignal, remaining =
                        waiters
                        |> List.partition (fun (afterGen, bound, _) ->
                            match bound with
                            | Some receipt -> settled receipt
                            | None -> satisfied afterGen newGeneration)

                    Logging.debug
                        "scan-signal"
                        $"SignalGeneration(%d{newGeneration}) — resolving %d{toSignal.Length} waiters, %d{remaining.Length} remaining"

                    for _, _, tcs in toSignal do
                        tcs.TrySetResult(()) |> ignore

                    loop (max latestGeneration newGeneration) latestReceipt remaining

                loop 0L None []),
            ?cancellationToken = cancellationToken
        )

    do
        agent.Error.Add(fun ex ->
            // An unhandled exception inside the agent loop is a programming bug.
            // Logged with the full stack trace (ex.ToString(), not ex.Message); the
            // agent stops and pending waiters' WaitForGeneration tasks remain
            // unresolved, which is a visible hang at the next caller.
            Logging.error "scan-signal" $"Mailbox loop crashed (programming bug, agent stopped): %s{ex.ToString()}")

    /// Register a waiter that resolves when generation exceeds afterGeneration.
    /// If afterGeneration < 0, resolves on the next generation increment. A waiter bound
    /// to a scan request that fails receives that failure. While the latest admitted
    /// request is unsettled or has failed, a generation already past `afterGeneration`
    /// does not answer: the waiter is that request's.
    member _.WaitForGeneration(afterGeneration: int64, currentGeneration: int64) : Task<unit> =
        let observed = Volatile.Read &latestObserved

        let requestSettledGreen = isNull observed || observed.IsCompletedSuccessfully

        if requestSettledGreen && satisfied afterGeneration currentGeneration then
            Logging.debug
                "scan-signal"
                $"WaitForGeneration(%d{afterGeneration}, %d{currentGeneration}) — already satisfied, returning immediately"

            Task.FromResult(())
        else
            let tcs =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            agent.Post(WaitFor(afterGeneration, tcs))
            tcs.Task

    /// Bind later waiters to an admitted scan request, and settle them with its outcome
    /// once `receipt` settles, whether or not the requesting caller is still waiting.
    member _.ObserveScan(receipt: Task<unit>, generation: unit -> int64) =
        Volatile.Write(&latestObserved, receipt)
        agent.Post(ObserveScan receipt)

        receipt.ContinueWith(
            (fun (settled: Task<unit>) ->
                let outcome =
                    if settled.IsCompletedSuccessfully then
                        Ok(generation ())
                    else
                        Result.Error(scanFailure settled)

                agent.Post(ScanSettled(receipt, outcome))),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> ignore

    /// Signal all waiters whose afterGeneration is now satisfied.
    member _.SignalGeneration(newGeneration: int64) = agent.Post(Signal newGeneration)

    /// Unhandled exceptions inside the mailbox loop surface here. Subscribe to
    /// observe programming bugs.
    member _.AgentCrashed: IEvent<exn> = agent.Error

    /// Test seam: deterministically raise inside the agent loop. See
    /// `ErrorLedger.RaiseFaultForTest` for rationale.
    member internal _.RaiseFaultForTest(ex: exn) = agent.Post(RaiseFaultForTest ex)

    /// Test seam: completes once every message posted before this call has been handled,
    /// so a test can order a scan's outcome after its waiters are bound.
    member internal _.Drained() : Task<unit> =
        let tcs =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        agent.Post(Drained tcs)
        tcs.Task

/// What a completed scan read, so a request queued while it ran can tell whether the
/// tree is still exactly that: the project model it was captured under, the
/// `ContentHash` of the text of every source it emitted a result for, and of the bytes of
/// every in-repository reference its checks typed against.
type internal TreeStamp =
    { ModelEpoch: int64
      Sources: Map<string, string>
      References: Map<string, string> }

module internal TreeStamp =
    /// Stands for a reference that did not exist, as distinct from one that could not be
    /// read: only the second fails closed.
    [<Literal>]
    let AbsentFile = "absent"

    /// `path`'s text hash now, as a check reads it.
    let readTextHash (path: string) : string =
        try
            ContentHash.ofText (File.ReadAllText path)
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ContentHash.UnhashableContent

    /// `path`'s bytes hash now, or `AbsentFile`.
    let readBytesHash (path: string) : string =
        if File.Exists path then
            ContentHash.ofFile path
        else
            AbsentFile

    /// The `-r:` references of `options` inside `repoRoot`: the project outputs a
    /// build rewrites. Package and framework references outside the repository move
    /// only with a restore, which the scan's restore check sees instead.
    let inRepoReferences (repoRoot: string) (options: FSharpProjectOptions list) : string list =
        options
        |> List.collect (fun o ->
            o.OtherOptions
            |> Array.toList
            |> List.choose (fun arg ->
                if arg.StartsWith("-r:", StringComparison.Ordinal) then
                    Some(arg.Substring 3)
                else
                    None))
        |> List.filter (fun path -> not (PathFilter.isOutsideRepo repoRoot path))
        |> List.distinct

    /// The first way the tree differs from `stamp`, or `None` when it is the same tree:
    /// the same model epoch, the same registered files, each with the text the scan
    /// checked, and each in-repository reference with the bytes it typed against. A file
    /// that cannot be read is a difference.
    let firstDifference
        (readText: string -> string)
        (readBytes: string -> string)
        (epoch: int64)
        (registered: string list)
        (stamp: TreeStamp)
        : string option =
        let firstChanged read prefix (hashes: Map<string, string>) =
            hashes
            |> Map.toSeq
            |> Seq.tryPick (fun (path, hash) ->
                let now = read path

                if now = hash && ContentHash.isReadable now then
                    None
                else
                    Some $"%s{prefix}%s{Path.GetFileName path} changed since the last scan")

        if epoch <> stamp.ModelEpoch then
            Some $"the project model was re-discovered (epoch %d{stamp.ModelEpoch} -> %d{epoch})"
        elif Set.ofList registered <> (stamp.Sources |> Map.keys |> Set.ofSeq) then
            Some "the registered files are not the ones the last scan checked"
        else
            firstChanged readText "" stamp.Sources
            |> Option.orElse (firstChanged readBytes "reference " stamp.References)

/// The last completed scan that checked every file it dispatched.
type private LastScan =
    {
        /// When it began reading the tree (`Stopwatch` ticks).
        ReadFrom: int64
        /// When it completed (`Stopwatch` ticks).
        CompletedAt: int64
        /// Its completed state.
        State: ScanState
        /// What it read, when it attempted every registered file.
        Stamp: TreeStamp option
    }

/// The scan's published state. Discovery and checks never run in its writer.
type private ScanAgentState =
    {
        ScanState: ScanState
        Generation: int64
        LastFingerprint: Set<string * string>
        /// Answers the requests admitted while it ran — see `answeredByLastScan`.
        LastScan: LastScan option
        /// The check-result cache's tally when the running (or last) scan began, so a
        /// progress answer counts that scan's hits and misses only.
        CacheAtScanStart: CheckCacheTally.CacheTally
    }

[<NoComparison; NoEquality>]
type private ScanRequest =
    /// A scan request and the moment it was admitted (`Stopwatch` ticks).
    | RunScan of admittedAt: int64 * consumers: PluginWorkOwner.ConsumerLeases
    /// Test seam: replace the published scan state.
    | SetScanState of ScanState

/// The scan supervisor and the signal its waiters use. Reads come from the published row
/// and never wait for a scan.
[<NoComparison; NoEquality>]
type ScanAgent = private ScanAgent of SupervisedWork.Queue<ScanAgentState, ScanRequest> * ScanSignal

/// Admit a scan request and bind later `WaitForScan` waiters to it. Returns the request's
/// receipt once the admission is published.
let private admitScan (ScanAgent(owner, signal)) consumers ct : Async<Task<unit>> =
    async {
        match!
            owner.SubmitAsync(RunScan(Diagnostics.Stopwatch.GetTimestamp(), consumers), ct)
            |> Async.AwaitTask
        with
        | Ok receipt ->
            signal.ObserveScan(receipt, fun () -> owner.State.Generation)
            return receipt
        | Result.Error failure -> return raise failure
    }

/// Admit a scan and wait for its receipt, raising the scan's own failure.
let private requestScan scanAgent ct =
    async {
        let! receipt = admitScan scanAgent PluginWorkOwner.HeldByDaemon ct
        let! settled = receipt.ContinueWith(fun (settled: Task<unit>) -> settled) |> Async.AwaitTask

        if not settled.IsCompletedSuccessfully then
            raise (scanFailure settled)
    }

let private getScanGeneration (ScanAgent(owner, _)) = owner.State.Generation

let private getScanStatus (ScanAgent(owner, _)) = owner.State.ScanState

let private getScanRow (ScanAgent(owner, _)) = owner.State

let private setScanStatus (ScanAgent(owner, _)) state =
    owner.Submit(SetScanState state, CancellationToken.None)
    |> SupervisedWork.waitWithin AsyncRuntime.pool SupervisedWork.AdmissionBound

let private closeScan (ScanAgent(owner, _)) = owner.Close()

/// Centralized failure handler for daemon batch/scan steps. `processBatch` and
/// `performScan` transitively call FCS, MSBuild, and arbitrary plugin Update
/// functions — there isn't a smaller exception type that captures "anything from
/// this layer", so the broad `Exception` catch is justified at this boundary. The
/// policy lives here rather than inlined at three call sites:
///   - `OperationCanceledException` is NOT a failure: it's the cancellation
///     signal threaded through `CancellationToken`. Re-raise so async
///     pipelines unwind; the caller decides whether to enter idle.
///   - Anything else is logged with `ex.ToString()` (full stack + inner
///     chain — `ex.Message` alone strips the diagnostic trail) and returned
///     as `Error`. Callers fall back to idle to keep the daemon responsive.
let internal runDaemonStep (label: string) (work: Async<'T>) : Async<Result<'T, exn>> =
    async {
        try
            let! r = work
            return Ok r
        with
        | :? OperationCanceledException as ex ->
            Logging.debug "daemon" $"%s{label} cancelled"
            return raise ex
        | ex ->
            Logging.error "daemon" $"%s{label} failed: %s{ex.ToString()}"
            return Result.Error ex
    }

/// Dependencies for processBatch, bundled to avoid a long closure capture list.
[<NoComparison; NoEquality>]
type internal BatchContext =
    {
        Host: PluginHost
        /// Global FCS invalidation — drops every project's checker state plus
        /// the language-service root caches. Used by the full re-discovery
        /// path (repo-wide `.props` / solution / new-project changes).
        InvalidateFcs: (unit -> unit) option
        /// Scoped FCS invalidation — drops just the given projects' checker
        /// configurations, leaving every other project's state warm. Used by
        /// the scoped project-change path. Receives each affected project's
        /// *current* (pre-re-discovery) `FSharpProjectOptions`. `None` disables
        /// the scoped path (test daemons with a null checker).
        InvalidateFcsForProjects: (FSharpProjectOptions list -> unit) option
        RepoRoot: string
        /// `RepoRoot` as a native watcher reports it (`watcherSpellingOf`): a preprocessor's
        /// rewritten paths are respelled from it before their content is recorded as seen.
        WatcherRoot: string
        Loader: IWorkspaceLoader
        MapOptions: Types.ProjectOptions list -> FSharpProjectOptions list
        Discovery: DiscoveryCoordinator
        Graph: ProjectGraph.ProjectGraph
        Pipeline: CheckPipeline
        DaemonCt: CancellationToken ref
        FcsSuppressedCodes: Set<int>
        ExcludePatterns: string list
        /// Per-daemon content-dedup tracker. Scoped per instance so a hash
        /// written by one daemon never suppresses a genuine first-observation
        /// change event in another daemon sharing the process (keys are absolute
        /// paths, so a stale global entry would collide exactly). See
        /// `ContentDedup.Tracker`.
        ContentTracker: ContentDedup.Tracker
        /// The project-file hashes (`fingerprintFsprojFiles`) the last successful
        /// re-discovery read, whichever path ran it. A scan compares against this, so a
        /// change a change batch already re-discovered is not re-discovered again.
        DiscoveredFingerprint: Set<string * string> option ref
        /// Monotonic counter bumped per `InSessionBatch` `BatchChecked` emitted
        /// from `processBatch`. Per-trigger generation lets subscribers dedup
        /// "latest in-session cohort" without colliding with scan generations
        /// (which use the scan supervisor's own counter). Boxed `ref` so the
        /// long-lived BatchContext shares state across batches.
        InSessionBatchGen: int64 ref
        /// Deps-freshness gate: given a project's `.fsproj` path, decides
        /// whether its restored `obj/project.assets.json` is in sync with its
        /// declared deps (running a one-shot restore to recover) before FCS
        /// analysis. `None` disables the gate (test daemons with a null
        /// checker). See `DepsFreshness.evaluateProject`.
        DepsGate: (string -> DepsFreshness.GateResult) option
        /// This session's snapshot epoch and manifest, advanced only by its own accepted
        /// change cohorts (ADR-045).
        Snapshots: SnapshotEpoch.Ledger
        /// Test seam (ADR-047): called with each answer a scan is about to publish, after the
        /// pipeline read its inputs and before its publication. `ignore` outside tests.
        BeforeScanPublication: (FileCheckResult -> unit) ref
        /// What this daemon does differently as a session of a repository host.
        Seams: DaemonHosting.HostingSeams
        /// Why this daemon started, named on its cold scan's run record (FSHW-1). `NoDaemon`
        /// until `RunWith` reads the lifecycle file as it starts serving: a daemon that is
        /// scanned but never served is a one-shot run.
        StartCause: DaemonLifecycle.StartCause ref
        /// Where a change batch leaves its files while a scan beside a build is under way.
        Intake: ScanIntake.Intake
    }

/// One cohort of watcher changes, and the `fshw format` requests flushed with it.
[<NoComparison; NoEquality>]
type private ChangeRequest =
    {
        Changes: FileChangeKind list
        FormatReplies: TaskCompletionSource<Result<string, string>> list
        /// Client requests that wake a daemon a VCS operation quieted (`VcsQuiet`).
        ClientRequests: VcsQuiet.ClientAsked list
        /// When the watcher reported the earliest change in this request.
        SeenAt: DateTime
    }

/// The line a checked change cohort writes: its in-session epoch, how long after the
/// watcher reported its first change it was checked, and how many files it checked.
/// Benchmarks read settle latency from it, so its shape is kept stable.
let internal settledLine (epoch: int64) (after: TimeSpan) (files: int) : string =
    $"settled epoch=%d{epoch} after=%d{int64 after.TotalMilliseconds}ms files=%d{files}"

/// How long a change batch waited for a settled project model before checking
/// anything, when that wait is long enough to explain a slow settle.
let internal captureWaitLine (waited: TimeSpan) : string option =
    if waited >= TimeSpan.FromMilliseconds 100.0 then
        Some $"change batch waited %d{int64 waited.TotalMilliseconds}ms for the project model"
    else
        None

/// The files `fshw format` offers the formatter, or why it has none to offer (FSHW-83).
/// No files is an answer only under a completed discovery: one that has not completed, or
/// that failed, leaves the same empty list as a workspace with nothing to format.
let internal filesToFormat (model: ProjectModel.Observation) (registered: string list) : Result<string list, string> =
    match registered, model with
    | [], ProjectModel.Observation.Unavailable(_, ProjectModel.UnavailableReason.NoProjectsDiscovered) -> Ok []
    | [], _ ->
        match ProjectModel.failure (Logging.logPointer ()) model with
        | Some why -> Result.Error $"nothing was formatted: no files were offered to the formatter. %s{why}"
        | None -> Ok []
    | files, _ -> Ok files

/// The reply `fshw format` prints. It names the set that was offered, and the formatter
/// that ran over it — or the reason none did. `formatted 0 files` on its own was the
/// defect: the same text for "every registered file is clean" and "no
/// formatter was consulted", and no version to compare against CI's.
let renderFormatAll (offered: string list) (run: PluginHost.PreprocessorsRun) : string =
    match run.Refused with
    | [] ->
        match run.Evidence with
        | [] ->
            $"formatted 0 of %d{offered.Length} files — no preprocessor is registered (`format` is off in .fshw.json)"
        | evidence ->
            // A file the formatter could not process is named, never folded into a count
            // that reads as "already formatted".
            let failed =
                match run.Failures with
                | [] -> ""
                | failures ->
                    let named =
                        failures
                        |> List.map (fun (file, why) -> $"%s{file}: %s{why}")
                        |> String.concat "; "

                    $", could not format %d{failures.Length} (%s{named})"

            $"formatted %d{run.Modified.Length} of %d{offered.Length} files%s{failed} — "
            + String.concat "; " evidence
    | refused ->
        let reasons =
            refused
            |> List.map (fun (name, reason) -> $"%s{name}: %s{reason}")
            |> String.concat "; "

        $"format refused — %s{reasons}"

/// How many paths a log line names before it summarizes the rest.
let private namedPathLimit = 10

/// What a change batch says of its files: how many are to be checked and the
/// changed files that caused it (the rest are dependents), repository-relative, the first
/// `namedPathLimit` by name. Info level, because a batch that re-checks a thousand files
/// is the question the log has to answer, and at debug it answered nothing.
let private changedFilesClause (repoRoot: string) (triggers: string list) (total: int) : string =
    let rel (path: string) =
        Path.GetRelativePath(repoRoot, path).Replace('\\', '/')

    let named =
        triggers |> List.truncate namedPathLimit |> List.map rel |> String.concat ", "

    let more =
        if triggers.Length > namedPathLimit then
            $" and %d{triggers.Length - namedPathLimit} more"
        else
            ""

    $"%d{total} files after change — %d{triggers.Length} changed [%s{named}%s{more}], %d{max 0 (total - triggers.Length)} dependent"

/// The line a change batch writes before it checks.
let internal checkingAfterChangeLine (repoRoot: string) (triggers: string list) (total: int) : string =
    $"Checking %s{changedFilesClause repoRoot triggers total}"

/// The line a change batch writes when it checks nothing itself (`ScanIntake`).
let internal leftToScanLine (repoRoot: string) (triggers: string list) (total: int) : string =
    $"Leaving to the scan under way: %s{changedFilesClause repoRoot triggers total}"

/// The line naming the project inputs whose content changed, repository-relative, or
/// `None` when none did. An `obj/project.assets.json` is a restore's write (package
/// graph), a `.fsproj` / `.props` an edit of the project itself.
let internal projectChangeLine (repoRoot: string) (changed: string list) : string option =
    match changed with
    | [] -> None
    | paths ->
        let describe (path: string) =
            let rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/')

            if Path.GetFileName(path).Equals("project.assets.json", StringComparison.OrdinalIgnoreCase) then
                $"%s{rel} (restore rewrote the package graph)"
            else
                rel

        let named = paths |> List.map describe |> String.concat ", "
        Some $"project input content changed: %d{paths.Length} [%s{named}]"

/// The checkable files after each changed file in the compile order of every project
/// that compiles it. F# types a file against the files before it, so an edit can change
/// what the later ones type-check to. Dependent projects are covered separately.
let internal laterFilesInOwnProjects
    (sourceFilesOf: AbsProjectPath -> string list)
    (projectsOf: AbsFilePath -> AbsProjectPath list)
    (changed: AbsFilePath list)
    : string list =
    [ for file in changed do
          for project in projectsOf file do
              match sourceFilesOf project |> List.skipWhile ((<>) (AbsFilePath.value file)) with
              | _ :: later ->
                  yield!
                      later
                      |> List.filter (not << PathFilter.isGeneratedFor (AbsProjectPath.value project))
              | [] -> () ]
    |> List.distinct

/// The files a change to `changed` can reach: the later files of their own projects, and
/// every file of the projects downstream of `ownProjects`.
let private reachedFiles
    (graph: ProjectGraph.ProjectGraph)
    (changed: AbsFilePath list)
    (ownProjects: AbsProjectPath list)
    : AbsFilePath list =
    let later =
        laterFilesInOwnProjects (graph.GetSourceFiles >> List.map AbsFilePath.value) graph.GetProjectsForFile changed
        |> List.map AbsFilePath.create

    // A project is its own first transitive dependent; its later files are above.
    // A changed project downstream of another changed one is reached in full.
    let downstream =
        ownProjects
        |> List.collect (fun p -> graph.GetTransitiveDependents(p) |> List.filter ((<>) p))
        |> List.distinct
        |> List.collect graph.GetSourceFiles

    later @ downstream |> List.distinct

/// What one tier's bounded check/retry loop settled on (`runDependentChecks`).
///
/// The bound existed; the OUTCOME of reaching it did not. A
/// scan that gave up is a different event from a scan that converged, and the
/// difference belongs in the type so the log line and the scan-completeness
/// count cannot disagree about which happened.
[<RequireQualifiedAccess>]
type ScanCheckOutcome =
    /// Every file produced a result. Carries how many EXTRA rounds beyond the
    /// first pass were needed — 0 on a clean scan, and the direct measure of
    /// the cancellation amplification this retry loop bounds.
    | AllChecked of extraRounds: int
    /// The retry budget ran out with files still unchecked. Carries the files,
    /// the extra rounds spent, and the budget that was exhausted.
    | BudgetExhausted of unchecked: AbsFilePath list * extraRounds: int * budget: int

/// Accessors over `ScanCheckOutcome`, so callers read the two numbers a scan
/// summary needs without re-matching the union at each site.
module ScanCheckOutcome =
    /// Files left unchecked (0 for `AllChecked`).
    let uncheckedCount (outcome: ScanCheckOutcome) : int =
        match outcome with
        | ScanCheckOutcome.AllChecked _ -> 0
        | ScanCheckOutcome.BudgetExhausted(unchecked, _, _) -> List.length unchecked

    /// Extra retry rounds beyond the first pass.
    let extraRounds (outcome: ScanCheckOutcome) : int =
        match outcome with
        | ScanCheckOutcome.AllChecked rounds -> rounds
        | ScanCheckOutcome.BudgetExhausted(_, rounds, _) -> rounds

/// What publishing a check's answer left of its file (`runDependentChecks`).
[<RequireQualifiedAccess>]
type internal Publication =
    /// The file has its answer.
    | Settled
    /// The file still has no full check, so it is checked again while rounds are left, and is
    /// then reported unchecked: FCS aborted the check (`ParseOnly`), or the answer was refused
    /// as stale and nothing newer has been published.
    | StillUnchecked

/// The files of a tier that no earlier tier has already claimed, paired with the
/// extended claim set for the next tier.
///
/// The scan walks dependency-ordered tiers and resolves each tier's files to check
/// thunks in a PER-TIER dictionary. A file compiled into two projects in the SAME
/// tier collapses in that dictionary. One reached through projects in DIFFERENT
/// tiers does not: it gets a thunk in each, and is checked and emitted twice. That
/// is how a scan comes to report checking more files than it registered, while
/// missing none.
///
/// The FIRST tier to reach a file wins it. Tiers are dependency-ordered, so that is
/// the more upstream project — a helper linked from its owning project into a
/// downstream one is checked in the project that owns it. Either project's options
/// would type-check the file; ordering makes WHICH of them deterministic rather than
/// "whichever tier happened to run last". Within a tier the first project in ordinal path
/// order wins (`ProjectGraph.GetParallelTiers`), so every daemon picks the same one to
/// publish it (AUTOMATION-1432). Each other project compiling it checks it for its own
/// check record only (`claimForScan`, AUTOMATION-1606).
///
/// Pure, and threaded by the caller, so the cross-tier invariant is testable without
/// a daemon, a checker or a project graph.
let internal freshForTier
    (claimed: Set<AbsFilePath>)
    (candidates: AbsFilePath list)
    : AbsFilePath list * Set<AbsFilePath> =
    let fresh, seen =
        (([], claimed), candidates)
        ||> List.fold (fun (fresh, seen) file ->
            if Set.contains file seen then
                (fresh, seen)
            else
                (file :: fresh, Set.add file seen))

    (List.rev fresh, seen)

/// One project's share of a scan's files (`claimForScan`).
type internal ScanClaim =
    {
        /// The files this project claimed first: checked here and published.
        Published: AbsFilePath list
        /// The files another project claimed first: checked here too, for this project's
        /// check record only, and never published.
        RecordOnly: AbsFilePath list
        /// Every file claimed so far, this project's included.
        Claimed: Set<AbsFilePath>
    }

/// A project's files in a scan, given the files claimed before it (`freshForTier`). A file
/// another project claimed is checked once more here, unpublished: a check record is keyed
/// by the API signature of every earlier file of ITS project, so without a check in this
/// project's context nothing after the file here could be filed (AUTOMATION-1606).
let internal claimForScan (claimed: Set<AbsFilePath>) (candidates: AbsFilePath list) : ScanClaim =
    let fresh, seen = freshForTier claimed candidates
    let published = Set.ofList fresh

    { Published = fresh
      RecordOnly = candidates |> List.filter (published.Contains >> not) |> List.distinct
      Claimed = seen }

/// What one of a scan's checks returned: a result to publish, or a check made only so its
/// project's context has a record (`ScanClaim.RecordOnly`).
[<RequireQualifiedAccess; NoComparison; NoEquality>]
type internal ScanCheck =
    | Published of FileCheckResult
    | RecordOnly

/// One project's share of a scan or change batch (ADR-056): its key, the projects whose
/// checks must all finish before any of its own start, and its files.
type internal DependentWork<'k> =
    { Key: 'k
      After: 'k list
      Files: AbsFilePath list }

/// Check each project's files once the projects it waits for have finished (ADR-056).
///
/// The tiers used to be barriers: no file of a tier started until every file of the
/// tier before had finished, so one slow project held back every project after it,
/// whether or not they referenced it. Here a project waits only for the projects in
/// its `After` that are part of `work`.
///
/// One queue of runnable checks, in the order of `work` (tier order), with at most
/// `maxInFlight` started and unfinished at once across every project. A project's
/// round ends when its last check returns. Its files whose `check` returned `None`, or whose
/// `emit` said `StillUnchecked`, are then retried in a new round, up to `maxRetries` extra
/// rounds. After its last round, the project is done: its unchecked files are reported, and
/// each dependent whose last reference it was is released. `emit` runs as each result
/// arrives, and a check whose `emit` is waiting still counts against `maxInFlight`.
///
/// The first check that throws, or a cancellation of the caller, cancels the checks
/// still running, starts nothing more, and is raised.
///
/// Why retry at all: while the cold scan runs, BuildPlugin's `dotnet build` touches
/// `obj/**/ref/*.dll`, the watcher fires, `processBatch` re-checks the affected files, and
/// `CancelPreviousCheck` cancels the scan's in-flight check of the same file. That check
/// returns `None`. Dropped, the file would be neither reported nor cleared while the scan
/// read as complete. A retry calls the SAME thunk, which re-reads the file, so a newer
/// edit is observed rather than duplicated, and it waits for the round so the batch's
/// check of the file has finished. A file is emitted again only after `emit` said
/// `StillUnchecked`, and an exhausted budget is reported, never folded into a count.
let internal runDependentChecks
    (maxRetries: int)
    (maxInFlight: int)
    (check: 'k -> AbsFilePath -> Async<'r option>)
    (emit: 'r -> Async<Publication>)
    (work: DependentWork<'k> list)
    : Async<ScanCheckOutcome> =
    async {
        if work.IsEmpty then
            return ScanCheckOutcome.AllChecked 0
        else
            let! callerCt = Async.CancellationToken
            // Stops the checks this run started. Never disposed: a check still in flight when
            // the run returns (its caller cancelled, or a sibling failed) cancels it from its own
            // continuation later, and a disposed source would throw there, on a pool thread,
            // ending the process (GitHub CI run 40782595728). It is linked to nothing, so it holds
            // no registration that disposal would release.
            let stop = new CancellationTokenSource()
            let maxInFlight = max 1 maxInFlight
            let gate = obj ()

            let keys =
                work |> List.map (fun node -> node.Key) |> System.Collections.Generic.HashSet

            let byKey = System.Collections.Generic.Dictionary<'k, DependentWork<'k>>()
            let waitingOn = System.Collections.Generic.Dictionary<'k, int>()
            let dependents = System.Collections.Generic.Dictionary<'k, ResizeArray<'k>>()
            let roundLeft = System.Collections.Generic.Dictionary<'k, int>()

            let roundMissed =
                System.Collections.Generic.Dictionary<'k, ResizeArray<AbsFilePath>>()

            let roundsRun = System.Collections.Generic.Dictionary<'k, int>()
            let runnable = System.Collections.Generic.Queue<'k * AbsFilePath>()
            let unchecked = ResizeArray<AbsFilePath>()
            let mutable extraRounds = 0
            let mutable inFlight = 0
            let mutable unfinished = work.Length
            let mutable stopped = false

            // Completes with the first failure as a value: `Async.AwaitTask` raises a faulted
            // task's failure wrapped in an `AggregateException`, and both callers start again
            // on `ModelSupersededException` itself (FSHW-173).
            let finished =
                TaskCompletionSource<Result<unit, ExceptionDispatchInfo>>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                )

            for node in work do
                byKey[node.Key] <- node
                dependents[node.Key] <- ResizeArray()

            for node in work do
                let after = node.After |> List.distinct |> List.filter keys.Contains
                waitingOn[node.Key] <- after.Length

                for reference in after do
                    dependents[reference].Add node.Key

            // Under `gate`, as is everything that follows up to `launch`.
            let rec startRound (key: 'k) (files: AbsFilePath list) =
                roundLeft[key] <- files.Length
                roundMissed[key] <- ResizeArray()

                if files.IsEmpty then
                    complete key
                else
                    for f in files do
                        runnable.Enqueue((key, f))

            and complete (key: 'k) =
                unfinished <- unfinished - 1

                for dependent in dependents[key] do
                    waitingOn[dependent] <- waitingOn[dependent] - 1

                    if waitingOn[dependent] = 0 then
                        roundsRun[dependent] <- 0
                        startRound dependent byKey[dependent].Files

                if unfinished = 0 then
                    finished.TrySetResult(Ok()) |> ignore

            let returned (key: 'k) (f: AbsFilePath) (publication: Publication) =
                inFlight <- inFlight - 1

                match publication with
                | Publication.Settled -> ()
                | Publication.StillUnchecked -> roundMissed[key].Add f

                roundLeft[key] <- roundLeft[key] - 1

                if roundLeft[key] = 0 then
                    let missed = List.ofSeq roundMissed[key]

                    if missed.IsEmpty then
                        complete key
                    elif roundsRun[key] < maxRetries then
                        roundsRun[key] <- roundsRun[key] + 1
                        extraRounds <- extraRounds + 1
                        startRound key missed
                    else
                        unchecked.AddRange missed
                        complete key

            let fail (failure: exn) =
                stopped <- true
                runnable.Clear()

                finished.TrySetResult(Result.Error(ExceptionDispatchInfo.Capture failure))
                |> ignore

            // The checks to start now, taken under `gate`.
            let takeRunnable () =
                [ while not stopped && inFlight < maxInFlight && runnable.Count > 0 do
                      inFlight <- inFlight + 1
                      runnable.Dequeue() ]

            let rec launch (starts: ('k * AbsFilePath) list) =
                for key, f in starts do
                    let job =
                        async {
                            // Off the caller's thread: a check that returns at once would
                            // otherwise start the next from inside this one, ever deeper.
                            do! Async.SwitchToThreadPool()

                            match! check key f with
                            | Some result -> return! emit result
                            | None -> return Publication.StillUnchecked
                        }

                    Async.StartWithContinuations(
                        job,
                        (fun publication ->
                            launch (
                                lock gate (fun () ->
                                    returned key f publication
                                    takeRunnable ())
                            )),
                        (fun failure ->
                            lock gate (fun () -> fail failure)
                            stop.Cancel()),
                        (fun cancelled ->
                            lock gate (fun () -> fail cancelled)
                            stop.Cancel()),
                        stop.Token
                    )

            // The caller's cancellation stops the run. Disposed when the run returns, which
            // waits for a callback already running.
            use _ =
                callerCt.Register(fun () ->
                    lock gate (fun () -> fail (OperationCanceledException callerCt))
                    stop.Cancel())

            launch (
                lock gate (fun () ->
                    // The roots are chosen before any starts: an empty root completes at once
                    // and releases its dependents, which must not then start a second time.
                    let roots = work |> List.filter (fun node -> waitingOn[node.Key] = 0)

                    for node in roots do
                        roundsRun[node.Key] <- 0
                        startRound node.Key node.Files

                    takeRunnable ())
            )

            match! Async.AwaitTask finished.Task with
            | Ok() -> ()
            | Result.Error failure -> failure.Throw()

            if unchecked.Count = 0 then
                return ScanCheckOutcome.AllChecked extraRounds
            else
                return ScanCheckOutcome.BudgetExhausted(List.ofSeq unchecked, extraRounds, maxRetries)
    }

/// The seal of change cohort `changes`, whose files' answers are all published. Called where
/// the cohort's model is known to be current.
let private emitChangeSeal
    (ctx: BatchContext)
    (modelGeneration: int64 option)
    (seenAt: DateTime)
    (startedAt: DateTime)
    (changes: FileChangeKind list)
    (retained: RetainedResults option)
    (files: AbsFilePath list)
    =
    let nextGen =
        System.Threading.Interlocked.Increment(&ctx.InSessionBatchGen.contents)

    let completedAt = System.DateTime.UtcNow

    ctx.Host.EmitBatchChecked
        { Trigger = InSessionBatch changes
          Files = files
          Generation = nextGen
          ModelGeneration = modelGeneration
          Retained = retained
          StartedAt = startedAt
          CompletedAt = completedAt }

    Logging.info "check" (settledLine nextGen (completedAt - seenAt) files.Length)

/// Process a batch of debounced file changes: filter, re-discover projects if needed,
/// run preprocessors, emit events, and check files. Raises `ModelSupersededException`
/// when a publication meets a model newer than the one the attempt captured. Calls
/// `noteRewritten` with the files the preprocessors rewrote, before anything reads them.
let private processBatchAttempt
    (ctx: BatchContext)
    (seenAt: DateTime)
    (changes: FileChangeKind list)
    (hasContentChanged: string -> bool)
    (noteRewritten: string list -> unit)
    (advanceSnapshot: string list -> unit)
    =
    async {
        // A daemon watches before its startup scan discovers, and that scan restores
        // first, so the restore's own write of an assets file reaches a batch while no
        // model exists. Captured then, the batch discovered the tree and checked every file,
        // and the scan checked them all again (FSHW-103: a fresh checkout's daemon replayed
        // each check record twice). Admitted after that discovery has loaded those bytes,
        // the write is absorbed (`absorbedByDiscovery`), and the scan checks each file once.
        let firstDiscovery = ctx.Discovery.WaitForFirstDiscoveryToBegin()

        if not firstDiscovery.IsCompleted then
            Logging.info "daemon" "change batch is waiting for the first project discovery"

        do! firstDiscovery.WaitAsync(ctx.DaemonCt.Value) |> Async.AwaitTask
        // An incremental batch — the FCS re-check a file
        // change provokes while a check is already waiting — is daemon wall time no
        // plugin owns. One record per batch, on every exit.
        use batchPhase = ctx.Host.Phases.Begin DaemonPhases.Phase.Check
        // The cohort reads the live graph, and publishes only while the model it
        // captured is still current. An in-batch rediscovery captures its own result.
        let captureModel () = ctx.Discovery.Capture id
        let captureStarted = System.Diagnostics.Stopwatch.StartNew()
        let! initialModel = captureModel ()
        captureWaitLine captureStarted.Elapsed |> Option.iter (Logging.debug "daemon")
        let mutable batchModel = initialModel
        // What the seal carries from the model this cohort replaced. See `RetainedResults`.
        let mutable retained: RetainedResults option = None

        // What the deps gate answered for the projects this batch re-discovers, asked
        // BEFORE the re-discovery loads their model (see `DepsFreshness.preflight`). Asked
        // after, as each project's tier came up, a restore rewrote an assets file the
        // batch's model had just been loaded from, and the next scan re-discovered the
        // workspace a second time (AUTOMATION-1392).
        let mutable batchPreflight: Map<string, DepsFreshness.GateResult> = Map.empty

        let preflightBeforeDiscovery (projects: string list) =
            match ctx.DepsGate with
            | None -> ()
            | Some gate ->
                let answers = DepsFreshness.preflight gate projects

                let restoredOk =
                    answers
                    |> Map.filter (fun _ result -> result = DepsFreshness.RecoveredOk)
                    |> Map.keys
                    |> List.ofSeq

                if not restoredOk.IsEmpty then
                    Logging.info
                        "deps"
                        $"Restored %d{restoredOk.Length} project(s) before the batch's re-discovery%s{describeChangedProjects ctx.RepoRoot restoredOk}"

                batchPreflight <- answers

        let publishCurrent write =
            ctx.Discovery.WithCurrent(batchModel, write)

        let mutable sourceFiles = []
        let mutable projFiles = []
        let mutable hasSolution = false

        for c in changes do
            match c with
            | SourceChanged files -> sourceFiles <- files @ sourceFiles
            | ProjectChanged files -> projFiles <- files @ projFiles
            | SolutionChanged -> hasSolution <- true

        Logging.debug
            "daemon"
            $"processChanges: %d{sourceFiles.Length} source, %d{projFiles.Length} project, solution=%b{hasSolution}"

        for f in sourceFiles do
            Logging.debug "daemon" $"source: %s{f}"

        for f in projFiles do
            Logging.debug "daemon" $"project: %s{f}"

        // A file a preprocessor rewrote was recorded as seen with the bytes it wrote
        // (`noteRewritten`), so its echo is unchanged content here, and any other bytes are not.
        let mutable allSourceFiles =
            sourceFiles
            |> List.distinct
            |> List.filter (fun f ->
                let changed = hasContentChanged f

                if not changed then
                    Logging.debug "daemon" $"content unchanged: %s{f}"

                changed)

        let projFilesChanged =
            projFiles
            |> List.distinct
            |> List.filter (fun f ->
                let changed = hasContentChanged f

                if not changed then
                    Logging.debug "daemon" $"content unchanged: %s{f}"

                changed)

        // The WRITE that made a project look changed, named by its own path. The scoped
        // line below names the `.fsproj` a change maps to, which for an
        // `obj/project.assets.json` rewrite is a file nobody touched.
        projectChangeLine ctx.RepoRoot projFilesChanged
        |> Option.iter (Logging.info "daemon")

        if hasSolution then
            Logging.info "daemon" "project input changed: a solution file was written"
            publishCurrent (fun () -> ctx.Host.EmitFileChanged(SolutionChanged))

        if not projFilesChanged.IsEmpty || hasSolution then
            // Generated obj/ files (MSBuild's AssemblyInfo / AssemblyAttributes)
            // are in the ProjectGraph (it stores the raw ProjInfo SourceFiles)
            // but the CheckPipeline filters them out of its options, so feeding
            // them to FCS yields a spurious "not part of the project" error.
            // The pipeline's source list is authoritative for what's checkable.
            let checkableFilesOf (projects: AbsProjectPath list) =
                projects
                |> List.collect (fun project ->
                    ctx.Graph.GetSourceFiles project
                    |> List.map AbsFilePath.value
                    |> List.filter (fun f -> not (PathFilter.isGeneratedFor (AbsProjectPath.value project) f)))
                |> List.distinct

            // Decide scoped vs. full. Scoped applies only when every changed
            // path maps to a known project (no `.props`, no new project, no
            // solution edit) AND a scoped FCS invalidator is wired.
            let scopedProjects =
                if hasSolution then
                    None
                else
                    resolveAffectedProjects (ctx.Pipeline.GetRegisteredProjects()) projFilesChanged

            match scopedProjects, ctx.InvalidateFcsForProjects with
            | Some affectedFsprojs, Some invalidateScoped when not (List.isEmpty affectedFsprojs) ->
                // ── Scoped path ──────────────────────────────────────────────
                // Re-check the affected projects AND their transitive
                // dependents (a dependent's compilation can break when the
                // changed project's public surface changes). Everything else
                // keeps its warm FCS + cached check results.
                let recheckProjects =
                    affectedFsprojs
                    |> List.map AbsProjectPath.create
                    |> List.collect ctx.Graph.GetTransitiveDependents
                    |> List.distinct

                // Snapshot current options BEFORE re-discovery — these are the
                // configs FCS currently holds and the keys the cache currently
                // uses. Used for FCS invalidation and (via InvalidateFile) cache
                // eviction so dependents whose options-hash is unchanged still
                // recompute instead of serving a stale cached result.
                let oldOpts =
                    recheckProjects
                    |> List.choose (fun p -> ctx.Pipeline.GetProjectOptions(AbsProjectPath.value p))

                // Every registered project's options, so the projects this path leaves warm
                // can be shown to be unchanged by the re-discovery rather than assumed to be.
                let registeredOptions () =
                    ctx.Pipeline.GetRegisteredProjects()
                    |> List.choose (fun p ->
                        ctx.Pipeline.GetProjectOptions p
                        |> Option.map (fun options -> AbsProjectPath.create p, options))
                    |> Map.ofList

                let optionsBefore = registeredOptions ()

                for f in checkableFilesOf recheckProjects |> List.map AbsFilePath.create do
                    ctx.Pipeline.InvalidateFile f

                invalidateScoped oldOpts

                Logging.info
                    "daemon"
                    $"Scoped project change — %d{affectedFsprojs.Length} changed%s{describeChangedProjects ctx.RepoRoot affectedFsprojs} + %d{recheckProjects.Length - affectedFsprojs.Length} dependent project(s) invalidated; rest stay warm"

                // A dependent's dep signature covers its references (ADR-060), so the
                // whole re-check set is asked, not only the changed projects.
                preflightBeforeDiscovery (affectedFsprojs @ (recheckProjects |> List.map AbsProjectPath.value))

                let! _ =
                    rediscoverAndClearRemoved
                        ctx.RepoRoot
                        ctx.Loader
                        ctx.MapOptions
                        ctx.Discovery
                        ctx.Graph
                        ctx.Pipeline
                        ctx.Host
                        "daemon"
                        ctx.ExcludePatterns
                        ctx.ContentTracker
                        ctx.DiscoveredFingerprint
                        false // keep unrelated projects' check cache

                let! refreshedModel = captureModel ()
                batchModel <- refreshedModel

                let hashesOf (options: Map<AbsProjectPath, _>) =
                    options
                    |> Map.toList
                    |> List.map (fun (project, opts) ->
                        AbsProjectPath.value project, CheckCache.getProjectOptionsHash opts)
                    |> Map.ofList

                Logging.info
                    "daemon"
                    (reEvaluationOutcomeLine
                        ctx.RepoRoot
                        (affectedFsprojs @ (recheckProjects |> List.map AbsProjectPath.value))
                        (hashesOf optionsBefore)
                        (hashesOf (registeredOptions ())))

                // A project outside the re-check set whose options the re-discovery changed
                // (or which it newly registered) cannot keep its results: it joins the
                // re-check. Every other one kept its options, and so its results.
                let recheckSet = Set.ofList recheckProjects
                let optionsHash = CheckCache.getProjectOptionsHash

                let drifted, unchanged =
                    registeredOptions ()
                    |> Map.toList
                    |> List.filter (fun (project, _) -> not (Set.contains project recheckSet))
                    |> List.partition (fun (project, options) ->
                        Map.tryFind project optionsBefore |> Option.map optionsHash
                        <> Some(optionsHash options))

                if not drifted.IsEmpty then
                    Logging.info
                        "daemon"
                        $"Scoped re-discovery changed the options of %d{drifted.Length} project(s) outside the change; re-checking them too"

                    let driftedProjects = drifted |> List.map fst

                    for f in checkableFilesOf driftedProjects |> List.map AbsFilePath.create do
                        ctx.Pipeline.InvalidateFile f

                    invalidateScoped (driftedProjects |> List.choose (fun p -> Map.tryFind p optionsBefore))

                if not projFilesChanged.IsEmpty then
                    publishCurrent (fun () -> ctx.Host.EmitFileChanged(ProjectChanged projFilesChanged))

                // Re-derive source files from the refreshed graph (membership
                // may have shifted) for the same project set.
                allSourceFiles <-
                    (allSourceFiles @ checkableFilesOf (recheckProjects @ List.map fst drifted))
                    |> List.distinct

                retained <-
                    modelGenerationOf initialModel
                    |> Option.map (fun generation ->
                        { FromModelGeneration = generation
                          Files =
                            checkableFilesOf (List.map fst unchanged)
                            |> List.map AbsFilePath.create
                            |> Set.ofList })

            | _ ->
                // ── Full path ────────────────────────────────────────────────
                // Repo-wide change (.props / solution), a project the graph
                // doesn't know yet, or no scoped invalidator (null-checker test
                // daemon). Drop everything and re-check the whole graph.
                Logging.info "daemon" "Project/solution change detected — full re-discovery"

                ctx.InvalidateFcs |> Option.iter (fun invalidate -> invalidate ())

                // Every project the re-discovery will read, as the scan asks: the ones on
                // disk and the ones the current model holds.
                let isExcluded = PathFilter.isExcludedPath ctx.RepoRoot ctx.ExcludePatterns

                preflightBeforeDiscovery (
                    (Discovery.findFsprojFiles ctx.RepoRoot |> List.filter (isExcluded >> not))
                    @ ctx.Pipeline.GetRegisteredProjects()
                )

                let! _ =
                    rediscoverAndClearRemoved
                        ctx.RepoRoot
                        ctx.Loader
                        ctx.MapOptions
                        ctx.Discovery
                        ctx.Graph
                        ctx.Pipeline
                        ctx.Host
                        "daemon"
                        ctx.ExcludePatterns
                        ctx.ContentTracker
                        ctx.DiscoveredFingerprint
                        true

                let! refreshedModel = captureModel ()
                batchModel <- refreshedModel

                Logging.info
                    "daemon"
                    $"Re-discovery complete: %d{ctx.Graph.GetAllProjects().Length} projects, %d{ctx.Pipeline.GetAllRegisteredFiles().Length} files"

                if not projFilesChanged.IsEmpty then
                    publishCurrent (fun () -> ctx.Host.EmitFileChanged(ProjectChanged projFilesChanged))

                allSourceFiles <-
                    (allSourceFiles @ checkableFilesOf (ctx.Graph.GetAllProjects()))
                    |> List.distinct

        let batchStartedAt = System.DateTime.UtcNow
        let dispatchedFiles = ResizeArray<AbsFilePath>()

        let seal () =
            publishCurrent (fun () ->
                emitChangeSeal
                    ctx
                    (modelGenerationOf batchModel)
                    seenAt
                    batchStartedAt
                    changes
                    retained
                    (List.ofSeq dispatchedFiles))

        if not allSourceFiles.IsEmpty then
            let modifiedByPreprocessors =
                ctx.Host.RunPreprocessors(allSourceFiles).Modified
                |> List.map (respellPathUnderRoot ctx.RepoRoot ctx.WatcherRoot)

            noteRewritten modifiedByPreprocessors
            // The cohort's content is the next snapshot (ADR-045), taken before any of its
            // results is published (ADR-046).
            advanceSnapshot modifiedByPreprocessors
            // A file a preprocessor rewrote is what the build must now see, whether or not
            // the batch held it: a generated source joins the batch it was produced for.
            allSourceFiles <- (allSourceFiles @ modifiedByPreprocessors) |> List.distinct
            // After the preprocessors' rewrites, before any check. See `BeginGeneration`.
            ctx.Pipeline.BeginGeneration()

            let absSourceFiles = allSourceFiles |> List.map AbsFilePath.create

            // Beside a scan and a build the batch checks nothing: the build this edit sets off
            // would make its checks void. The scan checks these files once the build is done
            // (`ScanIntake`). What the changed files now declare is not known before a check,
            // so every file they can reach is announced and left.
            let leaveToScan () =
                let edit: ScanIntake.LeftEdit =
                    { Changes = changes
                      Changed = Set.ofList absSourceFiles
                      Dependents =
                        absSourceFiles
                        |> List.collect ctx.Graph.GetProjectsForFile
                        |> List.distinct
                        |> reachedFiles ctx.Graph absSourceFiles
                        |> Set.ofList
                      SeenAt = seenAt
                      LeftAt = batchStartedAt }

                let files = edit.Files |> Set.toList |> List.map AbsFilePath.value

                let left =
                    publishCurrent (fun () ->
                        ctx.Intake.TryLeave(
                            fst batchModel,
                            edit,
                            fun () -> ctx.Host.EmitFileChanged(SourceChanged files)
                        ))

                if left then
                    Logging.info "daemon" (leftToScanLine ctx.RepoRoot allSourceFiles files.Length)

                left

            if leaveToScan () then
                batchPhase.Complete(Some "change batch: left to the scan under way")
            else
                // What each changed file declared before this batch: the cascade below reaches
                // past a changed file only when its check declares something else. Read before
                // any check, from a record of its earlier bytes only (`PriorDeclaration`).
                let declaredBefore =
                    [ for file in absSourceFiles do
                          for project in ctx.Graph.GetProjectsForFile file do
                              (file, project), ctx.Pipeline.PriorDeclaration(file, AbsProjectPath.value project) ]

                let tiers = ctx.Graph.GetParallelTiers()
                let mutable checkedFiles = Set.empty
                // One deps-gate decision per project per batch, whichever cohort reaches it first.
                let gated = System.Collections.Generic.Dictionary<string, bool>()

                // A failed preflight restore keeps its failure as the project's answer.
                let depsGate =
                    ctx.DepsGate |> Option.map (DepsFreshness.withPreflight batchPreflight)

                let depsAllow projPath =
                    match gated.TryGetValue projPath with
                    | true, allowed -> allowed
                    | false, _ ->
                        let allowed = applyDepsGate depsGate ctx.Host projPath
                        gated[projPath] <- allowed
                        allowed

                // Each project's tier, so a project waits only for references in an earlier
                // tier (ADR-056). A reference cycle shares one final tier, so no edge runs inside it.
                let tierOf =
                    tiers
                    |> List.mapi (fun index tier -> tier |> List.map (fun proj -> proj, index))
                    |> List.concat
                    |> Map.ofList

                // Check `cohort`, each project once the projects it references have been checked
                // (ADR-056). With no `publish`, return the results unpublished. With one, publish
                // each result as its own check returns and return none (ADR-055): a result waiting
                // for a place among the live results holds back the projects still to start, and
                // nothing is kept until the cohort ends.
                let checkCohort (cohort: Set<AbsFilePath>) (publish: (FileCheckResult -> Async<unit>) option) =
                    async {
                        let kept = System.Collections.Concurrent.ConcurrentQueue<FileCheckResult>()

                        let options =
                            System.Collections.Generic.Dictionary<AbsProjectPath, FSharpProjectOptions option>()

                        let work =
                            [ for tier in tiers do
                                  for proj in tier do
                                      let projPath = AbsProjectPath.value proj

                                      let projFiles = ctx.Graph.GetSourceFiles(proj) |> List.filter cohort.Contains

                                      checkedFiles <- Set.union checkedFiles (Set.ofList projFiles)

                                      let after =
                                          ctx.Graph.GetReferences proj
                                          |> List.filter (fun reference ->
                                              match Map.tryFind reference tierOf with
                                              | Some tier -> tier < tierOf[proj]
                                              | None -> false)

                                      // Deps-freshness gate — see `applyDepsGate`.
                                      let files =
                                          if not projFiles.IsEmpty && depsAllow projPath then
                                              options[proj] <- ctx.Pipeline.GetProjectOptions(projPath)
                                              projFiles
                                          else
                                              []

                                      { Key = proj
                                        After = after
                                        Files = files } ]

                        let check (proj: AbsProjectPath) (file: AbsFilePath) =
                            match options[proj] with
                            | Some projectOptions ->
                                ctx.Pipeline.CheckFileWithOptions(file, projectOptions, ctx.DaemonCt.Value)
                            | None -> ctx.Pipeline.CheckFile(file, ctx.DaemonCt.Value)

                        let publishOrKeep =
                            match publish with
                            | Some publish -> publish
                            | None -> fun result -> async { kept.Enqueue result }

                        // A batch never checks a file again, nor counts one unchecked (see `emitResults`).
                        let emit result =
                            async {
                                do! publishOrKeep result
                                return Publication.Settled
                            }

                        let! _ =
                            runDependentChecks 0 ctx.Pipeline.CheckConcurrencyBound check emit work
                            |> CheckCaller.within "change batch"

                        return List.ofSeq kept
                    }

                // The changed files first: their checks record what each now declares.
                let changedSet = Set.ofList absSourceFiles
                let! changedResults = checkCohort changedSet None

                // A changed file whose declarations moved — or whose check did not finish, or
                // that declares no signature of its own, or whose earlier declarations no record
                // names — reaches every later file of its projects and every project downstream.
                // One whose declarations did not move reaches nothing: no later file can
                // type-check differently against it. A batch that changed a project or the
                // solution can move a dependent's options with no declaration moving, so there
                // every changed file reaches as before.
                let structural = not projFilesChanged.IsEmpty || hasSolution

                let moved =
                    declaredBefore
                    |> List.filter (fun ((file, project), before) ->
                        match before with
                        | PriorDeclaration.Unknown -> true
                        | PriorDeclaration.Declared signature ->
                            let after = ctx.Pipeline.SettledSignature(file, AbsProjectPath.value project)
                            structural || after <> Some signature)
                    |> List.map fst

                let movedFiles = moved |> List.map fst |> List.distinct
                let movedProjects = moved |> List.map snd |> List.distinct

                // The changed files were checked above.
                let cascade =
                    reachedFiles ctx.Graph movedFiles movedProjects
                    |> List.filter (not << changedSet.Contains)

                let allFilesToCheck = absSourceFiles @ cascade |> List.distinct

                publishCurrent (fun () ->
                    ctx.Host.EmitFileChanged(SourceChanged(allFilesToCheck |> List.map AbsFilePath.value)))

                Logging.info "daemon" (checkingAfterChangeLine ctx.RepoRoot allSourceFiles allFilesToCheck.Length)
                let filesToCheckSet = allFilesToCheck |> Set.ofList

                // A file this cohort checks is not carried, even if its check never completes:
                // its standing result may describe content or dependencies this cohort changed.
                retained <-
                    retained
                    |> Option.map (fun carried ->
                        { carried with
                            Files = Set.difference carried.Files filesToCheckSet })

                // Each result waits for a place among the live results (ADR-054) outside the
                // publication lock, so a batch whose plugins have fallen behind waits for them.
                // A replayed result holds no FCS objects and takes no place (`HoldFor`).
                let emitResults (results: FileCheckResult option array) =
                    async {
                        for result in results do
                            match result with
                            | Some checkResult ->
                                Logging.debug
                                    "daemon"
                                    $"EmitFileChecked: %s{Path.GetFileName(AbsFilePath.value checkResult.File)}"

                                do!
                                    ctx.Host.LiveResults.HoldFor(
                                        checkResult,
                                        fun place ->
                                            publishCurrent (fun () ->
                                                let checkResult =
                                                    { checkResult with
                                                        ModelGeneration = modelGenerationOf batchModel }

                                                dispatchedFiles.Add(checkResult.File)
                                                // ADR-047: what a scan that captured an earlier epoch is judged against.
                                                ctx.Snapshots.RecordPublished(
                                                    AbsFilePath.value checkResult.File,
                                                    ContentHash.ofText checkResult.Source,
                                                    checkResult.Upstream
                                                )

                                                ctx.Host.EmitFileChecked(checkResult, place)
                                                reportFcsDiagnostics ctx.FcsSuppressedCodes ctx.Host checkResult)
                                    )
                            // Unlike the cold scan (see `runDependentChecks`), the batch
                            // path does NOT retry a cancelled (`None`) check. Batch
                            // cancellations are self-healing: `CancelPreviousCheck` only
                            // cancels an in-flight check when a NEWER event's check of the
                            // same file supersedes it, so that newer check (or the next
                            // debounced batch) covers the file. The cold scan has no such
                            // later event, which is why the retry lives there, not here.
                            | None -> ()
                    }

                do! emitResults [| for result in changedResults -> Some result |]

                if not cascade.IsEmpty then
                    // A new generation, so the cascade is keyed by the signatures just recorded.
                    ctx.Pipeline.BeginGeneration()
                    // Published as each check returns (ADR-055), so concurrently: every write in
                    // `emitResults` is inside `publishCurrent`.
                    do!
                        checkCohort (Set.ofList cascade) (Some(fun result -> emitResults [| Some result |]))
                        |> Async.Ignore

                // Check files not belonging to any project (e.g. standalone .fsx files)
                let uncovered = Set.difference filesToCheckSet checkedFiles |> Set.toList

                if not uncovered.IsEmpty then
                    let! results =
                        uncovered
                        |> List.map (fun file -> ctx.Pipeline.CheckFile(file, ctx.DaemonCt.Value))
                        |> WorkScheduler.parallelWithin ctx.Pipeline.CheckConcurrencyBound
                        |> CheckCaller.within "change batch"

                    do! emitResults results

                // Empty cohorts (every file filtered as content-unchanged or no
                // results from the pipeline) skip the emit — there's nothing to
                // "flush and decide" against — unless the batch REPLACED the model
                // (AUTOMATION-1393). The replacement retired the previous seal, and the
                // new model is owed one even when none of its checks completed: a daemon
                // that runs tests grades its test evidence through the seal, and with no
                // seal it graded the run ungated, so a file no analysis covered refused
                // nothing. Sealed, every such file is a refusal that names it.
                if dispatchedFiles.Count > 0 then
                    ctx.Pipeline.SettleApiIndex()
                    persistCheckRecords ctx.Pipeline
                    seal ()
                elif modelGenerationOf batchModel <> modelGenerationOf initialModel then
                    seal ()

                batchPhase.Complete(Some $"change batch: %d{dispatchedFiles.Count} file(s) checked")
        else
            // A batch that REPLACED the model with one that has no checkable files still
            // owes the new model its seal, exactly as the cold scan seals an empty cohort:
            // "every checkable file of this generation has been dealt with" is true of an
            // empty model too. Unsealed, the previous generation's seal no longer describes
            // the model, an analysis-only daemon earns no receipt for the new one, and its
            // check reports "no evidence receipt" (exit 2) until something else re-scans.
            if modelGenerationOf batchModel <> modelGenerationOf initialModel then
                seal ()

            // No source to check: the cohort's content (project inputs) is the next snapshot.
            advanceSnapshot []
    }

/// How many attempts a change cohort makes before a model that keeps changing fails it.
let internal changeBatchAttemptLimit = 5

/// The changes of a cohort that has not completed, with the paths whose content it already
/// admitted. The content tracker answers "changed" once per content, so these paths would
/// otherwise be dropped as unchanged when the same bytes arrive again.
type internal OwedChanges =
    {
        /// Never empty.
        Changes: FileChangeKind list
        Admitted: Set<string>
    }

module internal OwedChanges =
    /// What is owed once `changes` arrive behind `earlier`; `None` when nothing is.
    let join (earlier: OwedChanges option) (changes: FileChangeKind list) : OwedChanges option =
        match earlier, changes with
        | None, [] -> None
        | None, changes ->
            Some
                { Changes = changes
                  Admitted = Set.empty }
        | Some owed, changes ->
            Some
                { owed with
                    // A batch that keeps failing is often sent the same change again.
                    Changes = List.distinct (owed.Changes @ changes) }

/// A cohort whose model was replaced on every attempt.
type internal ModelKeptChangingException(attempts: int) =
    inherit
        InvalidOperationException(
            $"The project model kept changing during the batch: it was replaced during each of %d{attempts} attempts. Its changes stay owed to the next batch."
        )

/// The change worker's state: the changes no batch has completed yet, and whether batches
/// check at once or wait for a client.
[<NoComparison; NoEquality>]
type private ChangeWorkerState =
    { Owed: OwedChanges option
      Gate: VcsQuiet.Gate }

/// Record the bytes the sources among `rewritten` hold now as seen: a preprocessor wrote
/// them, so the watcher's echo of that write is unchanged content, while an edit that shares
/// the echo's event is not. A rewritten project input is left out: its echo is what
/// re-discovers the projects it changes.
let private markRewritesSeen (tracker: ContentDedup.Tracker) (rewritten: string list) : unit =
    for path in rewritten do
        match Watcher.classifyChange path with
        | SourceChanged _ -> tracker.HasContentChanged path |> ignore
        | ProjectChanged _
        | SolutionChanged -> ()

/// Whether a re-discovery has already loaded `path`'s current bytes, so the model holds
/// them and a change batch has nothing left to re-evaluate. Only a project input
/// (`.fsproj`, `.props`, `.sln`, `project.assets.json`) can be absorbed this way: every
/// re-discovery reads every project file, and records what it read in the tracker. A
/// cohort admits its paths once and keeps that answer across its retries and, owed,
/// across a later request; a re-discovery that ran in between (the one that superseded
/// it, or the next confirm's scan) has already applied the change, and re-evaluating it
/// would replace the model again — under a running test suite — for bytes it holds.
let internal absorbedByDiscovery (tracker: ContentDedup.Tracker) (path: string) : bool =
    match Watcher.classifyChange path with
    | ProjectChanged _
    | SolutionChanged -> tracker.ObservedAsCurrent path
    | SourceChanged _ -> false

/// Run a change cohort against the current model. A superseded attempt may have published
/// some results, but never its seal; the next attempt runs the same changes against the
/// model that replaced it, inside the same owned request. After
/// `changeBatchAttemptLimit` superseded attempts the cohort fails with
/// `ModelKeptChangingException`.
///
/// Before it ends, whichever way, it calls `noteOwed` with the cohort and every path it
/// admitted: what has to run again if this request does not count as completed. A success
/// calls it too, because a deadline can still pass before the request has ended.
let internal processBatch
    (ctx: BatchContext)
    (seenAt: DateTime)
    (cohort: OwedChanges)
    (noteOwed: OwedChanges -> unit)
    : Async<unit> =
    // Asking the tracker again on a retry would drop exactly the inputs this cohort admitted.
    let admitted =
        System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal)

    for path in cohort.Admitted do
        admitted[path] <- true

    let admittedPaths () =
        admitted
        |> Seq.choose (fun entry -> if entry.Value then Some entry.Key else None)
        |> Set.ofSeq

    // What the preprocessors of the current attempt rewrote.
    let rewrites = ref List.empty<string>

    let noteRewritten (paths: string list) =
        rewrites.Value <- paths
        markRewritesSeen ctx.ContentTracker paths

    // An attempt that ends early has not checked what its preprocessors wrote, and a retry finds
    // those files already rewritten. Their echoes must then count as changes.
    let forgetRewrites () =
        List.iter ctx.ContentTracker.Forget rewrites.Value
        rewrites.Value <- []

    let hasContentChanged path =
        if not (admitted.GetOrAdd(path, ctx.ContentTracker.HasContentChanged)) then
            false
        elif absorbedByDiscovery ctx.ContentTracker path then
            Logging.info
                "changes"
                $"project input %s{Path.GetRelativePath(ctx.RepoRoot, path)} was already loaded by a re-discovery since it was admitted; not re-evaluated again"

            false
        else
            true

    // The cohort is this session's next snapshot (ADR-045). Its paths are the ones whose
    // content it admitted, owed ones included, and the files its preprocessors wrote, whose
    // watcher echoes are dropped as unchanged and so would otherwise never reach the manifest.
    // Nothing else is read. Taken before the attempt publishes any result (ADR-046); a
    // retried attempt takes it again, and an unchanged manifest keeps its epoch.
    let advanceSnapshot (rewritten: string list) =
        ctx.Snapshots.Advance(Set.toList (admittedPaths ()) @ rewritten)
        |> Option.iter (fun advance ->
            Logging.debug
                "snapshot"
                $"epoch=%d{advance.Manifest.Epoch.Value} manifest=%s{advance.Manifest.Id} hashed=%d{advance.Hashed.Files} file(s), %d{advance.Hashed.Bytes} bytes")

    let rec completeCurrent attempt =
        async {
            ctx.DaemonCt.Value.ThrowIfCancellationRequested()

            try
                do! processBatchAttempt ctx seenAt cohort.Changes hasContentChanged noteRewritten advanceSnapshot
            with :? ModelSupersededException when attempt < changeBatchAttemptLimit ->
                forgetRewrites ()
                Logging.debug "changes" "model superseded; running the cohort against the current model"
                return! completeCurrent (attempt + 1)
        }

    async {
        let! outcome =
            async {
                try
                    do! completeCurrent 1
                    // A request whose deadline passed has failed, though its last attempt ended well.
                    ctx.DaemonCt.Value.ThrowIfCancellationRequested()
                    return Ok()
                with failure ->
                    forgetRewrites ()
                    return Result.Error failure
            }

        let admittedNow = admittedPaths ()

        noteOwed { cohort with Admitted = admittedNow }

        match outcome with
        | Ok() -> ()
        // The model that replaced this one was loaded from the cohort's project inputs.
        | Result.Error(:? ModelSupersededException) -> return raise (ModelKeptChangingException changeBatchAttemptLimit)
        | Result.Error failure ->
            // This cohort's own re-discovery may have recorded its project inputs as loaded, and
            // nothing was checked against them: absorbed, they would never be evaluated again.
            Set.iter ctx.ContentTracker.ForgetObserved admittedNow
            return raise failure
    }

/// Format elapsed as human-readable "5m 3s" / "45s" / "1h 12m". Public so
/// consumers + tests can share the same cadence. Delegates to
/// `PluginWedge.formatElapsed` — ONE definition, so the daemon's wait logs and
/// the wedge wording can never drift apart.
let formatElapsed (ts: System.TimeSpan) = PluginWedge.formatElapsed ts

/// Pure formatter for "Waiting for plugins" log line. Includes plugin elapsed
/// time + each active subtask's label + elapsed, so a stuck daemon is
/// diagnosable from a single log line.
///
/// Example output: `test-prune (25m 12s) [Intelligence.Tests.Unit 12m 3s, Intelligence.Tests.Database 10m 1s]`
/// The operations among `operations` that `plugin` declared over itself, by the label it
/// declared (`SupervisedWork.declare` names them `<plugin>: <label>`).
let private declaredBy (plugin: string) (operations: (string * System.DateTime * System.TimeSpan option) list) =
    let prefix = $"%s{plugin}: "

    operations
    |> List.choose (fun (name, startedAt, deadline) ->
        if name.StartsWith(prefix, System.StringComparison.Ordinal) then
            Some(name.Substring prefix.Length, startedAt, deadline)
        else
            None)

/// The bounded work `plugin` declared over itself and still has in flight.
let internal boundedWorkOf (work: PluginWorkOwner.HostSnapshot) (plugin: string) =
    declaredBy plugin work.OperationsInFlight

/// The bounded work `plugin` declared over itself that has OVERRUN its deadline and not
/// yet returned (`HostSnapshot.OverranOperations`), by its declared label.
let internal overranWorkOf (work: PluginWorkOwner.HostSnapshot) (plugin: string) =
    declaredBy plugin work.OverranOperations

/// The wedge failure for a wait whose stalled plugins hold declared work past its bound.
///
/// The generic wedge describes a lost hand-off: an event whose handler never returned
/// with nothing saying what it was doing. Work that DECLARED itself is a different
/// failure with a different remedy — the fold is inside a call it named, which has run
/// past the bound it stated (a write blocked on a lock another process holds, a call that
/// hangs) — so it is named as that work, with how long it has run against its bound.
/// `None` when no stalled plugin overran a declaration: the generic wording stands.
/// `log` is where the reader finds that work's last line (`Logging.logPointer`).
let internal overranWedgeMessage
    (log: string)
    (now: System.DateTime)
    (work: PluginWorkOwner.HostSnapshot)
    (busy: string list)
    : string option =
    let clauses =
        busy
        |> List.collect (fun plugin ->
            overranWorkOf work plugin
            |> List.map (fun (label, startedAt, deadline) ->
                let ran = formatElapsed (now - startedAt)

                match deadline with
                | Some bound -> $"%s{plugin}: %s{label} %s{ran} of %s{formatElapsed bound}"
                | None -> $"%s{plugin}: %s{label} %s{ran}"))

    if clauses.IsEmpty then
        None
    else
        let inFlight =
            busy
            |> List.map (fun plugin ->
                PluginWedge.describeAwaiting now [] (boundedWorkOf work plugin) (work.PendingEventsOf plugin))
            |> List.filter (fun clause -> clause <> "")

        let inside =
            if inFlight.IsEmpty then
                ""
            else
                let joined = String.concat "; " inFlight
                $" Still inside its bound: %s{joined}."

        let overran = String.concat "; " clauses

        Some(
            $"WaitForComplete: plugin(s) WEDGED — declared bounded work OVERRAN its deadline without returning: %s{overran}.%s{inside} "
            + "The work named itself and stated how long it would take, so this is that call blocked or hung (a lock another process holds, I/O that never completes), not a lost hand-off. "
            + $"Inspect %s{log} for the last line that work wrote, then `fshw stop` to reclaim the daemon."
        )

/// A plugin whose message loop crashed. `log` is where its full stack was written
/// (`Logging.logPointer`).
let internal deadPluginMessage (log: string) (name: string) (crash: exn) : string =
    $"WaitForComplete: plugin '%s{name}' is DEAD — its message loop crashed, so it will report work in flight forever and this wait can never resolve. "
    + $"The crash: %s{crash.Message}. "
    + $"This is a bug in fshw, not in the tree being checked. See %s{log} for the full stack, then `fshw stop` to reclaim the daemon."

/// The failure a wait raises for a DEAD plugin: logged here, so the daemon has a line of its
/// own for what the client is about to be told.
let internal deadPluginFailure (name: string) (crash: exn) : exn =
    let message = deadPluginMessage (Logging.logPointer ()) name crash

    // The message points the reader at the log, so the log holds it.
    Logging.error "wait" message
    System.TimeoutException message

let formatPluginWait
    (now: System.DateTime)
    (pluginName: string)
    (since: System.DateTime)
    (subtasks: (string * System.DateTime) list)
    : string =
    let elapsed = formatElapsed (now - since)

    let subtaskPart =
        match subtasks with
        | [] -> ""
        | ts ->
            let joined =
                ts
                |> List.map (fun (label, startedAt) -> $"%s{label} %s{formatElapsed (now - startedAt)}")
                |> String.concat ", "

            $" [%s{joined}]"

    $"%s{pluginName} (%s{elapsed}){subtaskPart}"

/// How long "nothing is Running, yet some plugin still reports work in flight"
/// may persist before the wait declares that plugin WEDGED and fails.
///
/// That state is legitimate only for the hand-off between a run finishing and its
/// completion message being handled — milliseconds. While a run is genuinely
/// executing the plugin's status is `Running`, a different branch entirely, so a
/// long test suite never trips this.
///
/// The alternative is a plugin whose inflight count never drains holding
/// `WaitForComplete` for the full hour-long timeout and then reporting "all
/// terminal but quiescence check failed". Failing in five minutes and naming the
/// plugin is the point.
let internal waitForAllTerminalBusyStallThreshold = System.TimeSpan.FromMinutes(5.0)

/// What the wedge detector knows about progress: how much work the host had FINISHED
/// when that count last moved, and when that was.
///
/// Keyed on progress, NOT on busy-set identity: one plugin draining a long
/// `FileChecked` backlog is busy continuously with nothing Running, and the busy set
/// stays exactly `["test-prune"]` for the whole drain, so a clock keyed on that set
/// never resets and fires on a healthy check of a large repo (observed: three
/// uninterrupted minutes of it on a green run). `CompletedDispatches` moves on every
/// event a plugin finishes, so a drain can never look stalled and a stopped agent
/// always does.
///
/// Pure over its samples, so whether a sequence of samples is a stall does not depend on
/// how quickly a scheduler delivers them.
type internal StallWatch =
    { Finished: int64
      Since: System.DateTime }

module internal StallWatch =
    /// No count seen yet: the first sample always moves it.
    let start (now: System.DateTime) : StallWatch = { Finished = -1L; Since = now }

    /// Fold in one sample of the finished count. A count that moved restarts the clock.
    let observe (finished: int64) (now: System.DateTime) (watch: StallWatch) : StallWatch =
        if finished <> watch.Finished then
            { Finished = finished; Since = now }
        else
            watch

    /// Fold in a sample taken while supervised work is live inside its deadline. That work
    /// is progress however quiet it looks, so the clock restarts: when it ends, whatever
    /// the host still owns gets the full threshold from that moment, rather than whatever
    /// was left of a threshold that ran down while the supervised work did.
    let working (now: System.DateTime) (watch: StallWatch) : StallWatch = { watch with Since = now }

    /// Has nothing finished for `threshold`, as of `now`?
    let stalled (threshold: System.TimeSpan) (now: System.DateTime) (watch: StallWatch) : bool =
        now - watch.Since >= threshold

/// Does this publication hold evidence for the model it was taken under?
///
/// Three ways to have an answer about the current model: a test run earned a receipt, an
/// analysis-only cohort sealed one, or a build failed and said so. A host whose plugins
/// mint no evidence is asked nothing — the same rule the CLI's receipt gate uses, for the
/// same reason: "nobody owes a receipt" is not "a receipt is missing". A model that is not
/// available is not waited on either: the verdict refuses a green on it anyway, and
/// blocking here would hide that answer behind a timeout.
let internal hasEvidenceForCurrentModel (snapshot: PluginWorkOwner.HostSnapshot) =
    match snapshot.ProjectModel with
    | ProjectModel.Observation.Available model when snapshot.OffersEvidence ->
        let forModel generation = generation = model.Generation

        (snapshot.Evidence |> List.exists (fun evidence -> forModel evidence.Generation))
        || (snapshot.AnalysisEvidence
            |> List.exists (fun analysis -> forModel analysis.Generation))
        || (snapshot.CompletedFailures
            |> List.exists (fun failure -> forModel failure.Generation))
    | ProjectModel.Observation.Available _
    | ProjectModel.Observation.Unobserved
    | ProjectModel.Observation.Rediscovering _
    | ProjectModel.Observation.Unavailable _ -> true

/// What a wait asks of the host beyond owning no work.
type internal RestQuestion =
    /// Settling rest: nothing further.
    | Settled
    /// Evidence for the current model (`hasEvidenceForCurrentModel`). A host that has
    /// owned no work, with no plugin `Running`, for `grace` and still holds none is
    /// answered without it (FSHW-119): nothing left can earn it, so waiting on is waiting
    /// for the bound. The answer refuses all the same, since the receipt gate finds
    /// nothing to grade a green on.
    | EvidenceWithin of grace: System.TimeSpan

/// How long a verdict wait gives an idle host with no evidence for the current model before
/// answering without it. Owned work covers every hand-off between plugins, so evidence that
/// has not arrived by the time the host is idle is not coming; the grace is a margin for a
/// completion path that publishes a moment after it goes terminal, not a measured gap.
let internal verdictEvidenceGrace = System.TimeSpan.FromSeconds 60.0

/// Where an evidence wait's grace stands: counting from when the host was last seen idle
/// (no work owned, no plugin `Running`) with no evidence, or not counting.
type private EvidenceGrace =
    | Counting of idleSince: System.DateTime
    | NotCounting

/// A sample's reading of the grace: keep waiting, or answer, having been idle this long.
type private GraceReading =
    | KeepWaiting
    | RanOut of idleFor: System.TimeSpan

/// Sentinel message for shutdown-driven cancellation. Anything that surfaces
/// this is a daemon-teardown event, not a plugin failure.
[<Literal>]
let internal DaemonShuttingDownMessage = "daemon shutting down"

/// Wait for all plugins to settle: one pinned publication of the host's owned work
/// holds none and answers the caller's `question`. There is no time window.
///
/// Rest is read from the owner publication, never from reported statuses: an event is
/// owned from admission until its state is committed, an exclusive run from its claim
/// until its result fold commits, and a dispatch fan-out until every recipient has
/// admitted its event. A plugin that merely reports `Running` owns nothing. Work the
/// daemon has not yet handed to the host (a scan between two files) is owned by the
/// scan and change-batch supervisors, which publish into the same store. Times out
/// with TimeoutException after the specified timeout.
///
/// `ct` is the daemon's shutdown token. When it fires mid-wait, the returned
/// task faults with OperationCanceledException so the in-flight WaitForComplete
/// RPC propagates to the client as an error — without this, foreground
/// processes blocked on the daemon could either hang (in-process callers) or
/// race the OS pipe teardown for a clean exit.
///
/// The one wait loop. `question` is the caller's EXTRA condition on the same pinned
/// publication that answers rest — nothing for a settling wait, evidence for the current
/// model for the verdict-bearing one, which the wait stops asking once the host has sat
/// idle without it for the question's grace.
///
/// `stallClock` is the clock the wedge detector reads, and only it: a threshold is a
/// duration of silence, so a caller that must decide whether a given silence is a wedge
/// (a test with a deliberately short threshold) drives it, and a descheduled thread cannot
/// pass for a stalled host. The deadline and every rendered elapsed time stay on real time.
let private waitCoreWith
    (question: RestQuestion)
    // The wait's own clock: its timeout, its log cadence and its stall detector all read it.
    // Production passes `HostClock.awakeUtc`, which does not count a sleep of the box
    // (AUTOMATION-1488).
    (stallClock: unit -> System.DateTime)
    (host: PluginHost)
    (bound: Ipc.WaitBound)
    (stallThreshold: System.TimeSpan)
    (ct: CancellationToken)
    : Task<unit> =
    // ONE reading of `stallClock` per sample, here and in `loop`: a test that moves the clock
    // waits for two reads (`ManualClock.AwaitSamples`) and takes that as a whole sample having
    // seen the move. With three reads a tick, the move could land after the stall sample and
    // be "seen" by the deadline and log reads alone (AUTOMATION-1646).
    let started = stallClock ()

    // Why the wait gives up at `now`, or `None` to keep waiting. Compared as a duration:
    // `TimeSpan.MaxValue` signals "no timeout", and adding it to a time overflows.
    let expired (now: System.DateTime) : string option =
        match bound with
        | Ipc.WaitBound.After timeout when now - started >= timeout -> Some $"timed out after %O{timeout}"
        | Ipc.WaitBound.WithoutProgress timeout when now - max started (host.LastProgressAt()) >= timeout ->
            Some $"timed out after %O{timeout} without progress"
        | Ipc.WaitBound.After _
        | Ipc.WaitBound.WithoutProgress _ -> None

    let mutable lastLogTime = started

    let restRequires (snapshot: PluginWorkOwner.HostSnapshot) =
        match question with
        | Settled -> true
        | EvidenceWithin _ -> hasEvidenceForCurrentModel snapshot

    let getRunningPlugins () =
        let now = System.DateTime.UtcNow
        let work = host.WorkSnapshot

        host.GetAllStatuses()
        |> Map.toList
        |> List.choose (fun (name, s) ->
            match s with
            | Running since ->
                let subtasks =
                    host.GetActivitySnapshot(name).Subtasks
                    |> List.map (fun t -> t.Key, t.StartedAt)

                // The subtasks are already in the wait form; the bounded work and the
                // backlog are what the form did not say, and what a reader of a long
                // wait needs to see the plugin is on.
                let beyondSubtasks =
                    PluginWedge.describeAwaiting now [] (boundedWorkOf work name) (work.PendingEventsOf name)

                let admission =
                    host.RunningClockOf(name, since)
                    |> Option.map PluginWedge.admissionSuffix
                    |> Option.defaultValue ""

                let rendered = formatPluginWait now name since subtasks + admission

                Some(
                    if beyondSubtasks = "" then
                        rendered
                    else
                        $"%s{rendered} — %s{beyondSubtasks}"
                )
            | _ -> None)

    /// Is anything Running? `getRunningPlugins` answers this too, but pays for a
    /// per-plugin activity snapshot (up to 64 log lines and a 16-element history
    /// array) plus a formatted wait string, all of which the 50ms poll loop throws
    /// away.
    let anyRunning () =
        host.GetAllStatuses()
        |> Map.exists (fun _ s ->
            match s with
            | Running _ -> true
            | _ -> false)

    let formatTimeoutDetail () =
        match getRunningPlugins () with
        | [] ->
            // Nothing is Running, so the wait died on one of the two legs
            // `allPluginsAtRest` requires: owned work that never retires, or — for the
            // verdict-bearing wait — a model nothing has earned an answer about. Name the
            // one that actually blocked rather than reporting both at once.
            let busy = host.BusyPluginNames()
            let statuses = host.GetAllStatuses()
            let snapshot = host.WorkSnapshot

            if statuses.IsEmpty then
                // A plugin-free host owes no evidence, so only work the host itself owns
                // (a scan, a discovery) can hold it — name that work.
                let owned = String.concat ", " snapshot.BusyNames
                $"no plugins are registered, but the host still owns work: %s{owned}"
            else
                // Each owner with what it is on: declared bounded work names itself and how
                // far into its bound it is, so "still working inside a stated bound" never
                // reads as the bare name a stuck fold also shows.
                let now = System.DateTime.UtcNow

                let busyNames =
                    busy
                    |> List.map (fun name ->
                        name
                        + PluginWedge.awaitingSuffix (
                            PluginWedge.describeAwaiting
                                now
                                []
                                (boundedWorkOf snapshot name)
                                (snapshot.PendingEventsOf name)
                        ))
                    |> String.concat ", "

                let reasons =
                    [ if not busy.IsEmpty then
                          $"work still OWNED (an event not yet committed, a queued command, or an exclusive run before its result commits): %s{busyNames}"

                      // Only the verdict-bearing wait can block here, and only on a host
                      // that mints evidence: say WHICH model went unanswered, because the
                      // ordinary cause is a run that was superseded by a newer model
                      // rather than anything being stuck.
                      if not (restRequires snapshot) then
                          match snapshot.ProjectModel with
                          | ProjectModel.Observation.Available model ->
                              $"nothing has earned evidence for project model generation %d{model.Generation}: no test receipt, no analysis receipt and no completed build failure names it"
                          | other -> $"no evidence, and no available project model to earn it for (%A{other})" ]

                match reasons with
                | [] ->
                    // Every named leg looks satisfiable, yet the loop did not exit:
                    // report the raw state rather than a reassuring summary.
                    let dump =
                        statuses
                        |> Map.toList
                        |> List.map (fun (n, s) -> $"%s{n}=%A{s}")
                        |> String.concat ", "

                    $"all legs appear satisfied yet the wait did not resolve — statuses: %s{dump}"
                | rs -> "nothing running, but " + String.concat "; " rs
        | running -> $"""still running: %s{String.concat ", " running}"""

    let logRunningPlugins (now: System.DateTime) =
        if (now - lastLogTime).TotalSeconds >= 10.0 then
            lastLogTime <- now

            // "still running: X" is progress, which is what someone watching a
            // check wants, so it stays at info. The "nothing running, but ..."
            // breakdown is a DIAGNOSTIC at debug: a healthy run emits it for
            // minutes at a stretch while a plugin drains a large FileChecked
            // backlog, and it is not the wedge signature (a dead agent is
            // identified by `FaultedPlugins`). It is still printed in full where it
            // decides something — the timeout message and the wedge failure below.
            //
            // `Logging.debug` takes an ALREADY-BUILT string, so guard the debug arm
            // on the level: at the default Info level the whole detail would
            // otherwise be computed every 10s and thrown away — a status
            // round-trip, an activity snapshot per running plugin, and in the
            // all-legs-satisfied case a reflection-based `%A` dump of every status.
            // Declared bounded work is progress a watcher needs to see too: a fold inside
            // one (a test-impact DB write) has nothing Running, and at debug its line would
            // leave a long silence that reads exactly like a wedge.
            let declaredInFlight () =
                host.WorkSnapshot.OperationsInFlight
                |> List.exists (fun (_, _, deadline) -> deadline.IsSome)

            if anyRunning () || declaredInFlight () then
                Logging.info "wait" (formatTimeoutDetail ())
            elif Logging.isEnabled Logging.LogLevel.Debug then
                Logging.debug "wait" (formatTimeoutDetail ())

    let allPluginsAtRest () =
        // ONE publication answers it. An event is owned from admission until its state is
        // committed, an exclusive run from its claim until its result fold commits, and a
        // dispatch fan-out until every recipient has admitted its event — so a handoff
        // from one owner to the next can never be read as rest between two reads, and
        // there is nothing left for a quiescence window to cover.
        //
        // A host with no plugins registered is at rest once it owns nothing: every
        // caller registers its plugins before it can wait, so an empty registry is the
        // configuration, not a host that has not started yet.
        let snapshot = host.WorkSnapshot

        not snapshot.IsBusy && restRequires snapshot

    // Wedge detection state, keyed on `CompletedDispatches` — see `StallWatch`.
    let mutable progress = StallWatch.start started

    let mutable evidenceGrace = NotCounting

    // Called only when the host is not at rest. Has it owned no work, with no plugin
    // `Running`, for the whole grace? Then it is not at rest for want of evidence alone, and
    // nothing left in it can earn that evidence. A plugin left `Idle` counts as idle
    // (FSHW-126): with nothing owned, no event is on its way to start it. `Running` does
    // not: the plugin says it is still working, and may yet publish its answer.
    let readGrace (now: System.DateTime) =
        match question with
        | Settled -> KeepWaiting
        | EvidenceWithin grace ->
            let idle =
                not host.WorkSnapshot.IsBusy
                && host.GetAllStatuses()
                   |> Map.forall (fun _ status ->
                       match status with
                       | Running _ -> false
                       | Idle
                       | Completed _
                       | Failed _ -> true)

            match idle, evidenceGrace with
            | false, _ ->
                evidenceGrace <- NotCounting
                KeepWaiting
            | true, NotCounting ->
                evidenceGrace <- Counting now
                KeepWaiting
            | true, Counting idleSince when now - idleSince >= grace -> RanOut(now - idleSince)
            | true, Counting _ -> KeepWaiting

    let checkForWedgedPlugin (stallNow: System.DateTime) =
        // A plugin whose message loop died reports work in flight forever, so
        // waiting on it can only time out. This is the cheapest check and the only
        // certain one — no threshold, no inference from silence. Everything below
        // is the heuristic backstop for a stall nobody reported.
        match host.FaultedPlugins() with
        | (name, ex) :: _ -> raise (deadPluginFailure name ex)
        | [] ->

            // Cheapest test first, and the one that is almost always false.
            // `AnyPluginBusy` is N volatile reads with short-circuiting and no
            // allocation; everything below it costs a blocking round-trip to the
            // status agent, and this runs 20x a second for a wait designed to last
            // up to an hour (~72,000 round-trips, each copying every running
            // plugin's activity tail).
            let busy = if host.AnyPluginBusy() then host.BusyPluginNames() else []

            let now = System.DateTime.UtcNow
            let work = host.WorkSnapshot

            // A BOUNDED operation that is live and inside its deadline is working: a cold
            // discovery or an impact selection owns work for minutes while no plugin event
            // completes anywhere, which is byte-for-byte the signature of a stuck inflight
            // count. The difference is not in how it looks but in what will happen — that
            // work has a deadline which will fail it, and an event fold that never returns
            // has nothing. So every sample taken while it is live restarts the clock, and
            // the rest of the fold it was part of gets the full threshold once it ends.
            progress <-
                StallWatch.observe (host.CompletedDispatches()) stallNow progress
                |> fun watch ->
                    if work.SupervisedWorkInFlight then
                        StallWatch.working stallNow watch
                    else
                        watch

            // Past its deadline, declared work has its own failure recorded and stops
            // counting as live. It said how long it would take, so the overrun is the
            // verdict: no further threshold is owed before naming it.
            let overran =
                busy |> List.exists (fun plugin -> not (overranWorkOf work plugin).IsEmpty)

            // Only meaningful when NOTHING is Running: a busy plugin that is also
            // Running is simply working. `anyRunning` is checked LAST because it is
            // the dearest of the three and, given no progress for the threshold, the
            // rarest to change the answer.
            let busyOutsideSupervisedWork = not busy.IsEmpty && not work.SupervisedWorkInFlight

            if
                busyOutsideSupervisedWork
                && (overran || StallWatch.stalled stallThreshold stallNow progress)
                && not (anyRunning ())
            then
                let joined = String.concat ", " busy

                // Read in the context the message is logged from below, so the file it
                // names is the one that holds it.
                let log = Logging.logPointer ()

                let message =
                    match overranWedgeMessage log now host.WorkSnapshot busy with
                    | Some overran -> overran
                    | None ->
                        $"WaitForComplete: plugin(s) WEDGED — %s{joined} reported work in flight for %s{formatElapsed stallThreshold} with nothing Running and no event finishing anywhere in the host. "
                        + "That hand-off should take milliseconds, so this is a stuck inflight count (an event whose handler never returned, or an exclusive run whose completion was never posted), not slow work. "
                        + $"Inspect %s{log} around this timestamp, then `fshw stop` to reclaim the daemon."

                // The message points the reader at `log`, so the log holds it.
                Logging.error "wait" message
                raise (System.TimeoutException message)

    let rec loop () =
        async {
            // Catches the race between cancellation and the first Async.Sleep —
            // see waitForAllTerminal's doc-comment for the full contract.
            if ct.IsCancellationRequested then
                raise (System.OperationCanceledException(DaemonShuttingDownMessage, ct))

            let now = stallClock ()
            checkForWedgedPlugin now

            match expired now with
            | Some why -> raise (System.TimeoutException($"WaitForComplete %s{why} — %s{formatTimeoutDetail ()}"))
            | None -> ()

            if allPluginsAtRest () then
                return ()
            else
                match readGrace now with
                | RanOut idleFor ->
                    // The client grades this as a refusal (no receipt for the current
                    // model); the daemon's log says which model went unanswered.
                    Logging.warn
                        "wait"
                        $"WaitForComplete: answering without a verdict — no plugin Running and no work owned for %s{formatElapsed idleFor}: %s{formatTimeoutDetail ()}"

                    return ()
                | KeepWaiting ->
                    logRunningPlugins now
                    do! Async.Sleep 50
                    return! loop ()
        }

    Async.StartAsTask(loop (), cancellationToken = ct)

/// Settling wait: the host owns no work. Used by the in-process `RunOnce`/scan path,
/// which needs "everything admitted has been committed" and asks nothing about evidence.
/// Settling rest: the host owns no work, and nothing further is asked of it.
let internal waitForAllTerminalCoreOn
    (stallClock: unit -> System.DateTime)
    (host: PluginHost)
    (timeout: System.TimeSpan)
    (stallThreshold: System.TimeSpan)
    (ct: CancellationToken)
    : Task<unit> =
    waitCoreWith Settled stallClock host (Ipc.WaitBound.After timeout) stallThreshold ct

/// `waitForAllTerminalCoreOn` with the wedge detector on real time.
let internal waitForAllTerminalCore
    (host: PluginHost)
    (timeout: System.TimeSpan)
    (stallThreshold: System.TimeSpan)
    (ct: CancellationToken)
    : Task<unit> =
    waitForAllTerminalCoreOn HostClock.awakeUtc host timeout stallThreshold ct

let internal waitForAllTerminal (host: PluginHost) (timeout: System.TimeSpan) (ct: CancellationToken) : Task<unit> =
    waitForAllTerminalCore host timeout waitForAllTerminalBusyStallThreshold ct

/// Verdict-bearing wait, used ONLY by the `WaitForComplete` RPC path: the host owns no
/// work AND holds evidence for the model it is answering about. A cold daemon that has
/// simply never run therefore cannot resolve as a vacuous clean — not because a status
/// says so, but because nothing earned a receipt yet.
/// Evidence-bearing rest: the host owns no work AND holds an answer about the model it
/// would be answering for. A host that sits idle, no work owned and no plugin `Running`,
/// for `evidenceGrace` without one is answered anyway (FSHW-119), and the receipt gate
/// refuses that answer rather than grading it green.
///
/// `clock` is the wait's own clock (its timeout, its grace and its stall detector):
/// production passes `HostClock.awakeUtc`, a test a `ManualClock` it moves by hand.
let internal waitForEvidenceCore
    (clock: unit -> System.DateTime)
    (host: PluginHost)
    (bound: Ipc.WaitBound)
    (stallThreshold: System.TimeSpan)
    (evidenceGrace: System.TimeSpan)
    (ct: CancellationToken)
    : Task<unit> =
    // THE WAIT IS THE OBSERVATION. A client blocked here is a reason not to exit for
    // idleness, and the lease says so in the same publication that answers whether the
    // host owns any work — so the two facts are read together and cannot disagree. This
    // replaces a counter the daemon incremented around the RPC and idle-exit read
    // separately: a watcher is not work, so the lease never makes the host busy.
    //
    // Taken HERE rather than at the RPC so every exit releases it — verdict, timeout and
    // shutdown cancellation alike — instead of relying on a `finally` at one call site.
    task {
        use _observation = host.WorkStore.Observe()

        return! waitCoreWith (EvidenceWithin evidenceGrace) clock host bound stallThreshold ct
    }

let internal waitForVerdict (host: PluginHost) (bound: Ipc.WaitBound) (ct: CancellationToken) : Task<unit> =
    waitForEvidenceCore HostClock.awakeUtc host bound waitForAllTerminalBusyStallThreshold verdictEvidenceGrace ct

/// The scan state a progress update publishes: the new counts, and the start of the scan
/// `prior` describes. A scan that is already running keeps its start, so the elapsed time
/// a reader is shown spans the whole scan, discovery included.
let internal scanProgress (prior: ScanState) (total: int) (completed: int) (now: System.DateTime) : ScanState =
    match prior with
    | Scanning(_, _, startedAt) -> Scanning(total, completed, startedAt)
    | ScanIdle
    | ScanComplete _ -> Scanning(total, completed, now)

/// The scan's progress from a LIVE completeness reading. `registered` and `unchecked` come
/// from the host's coverage set at read time (registered minus currently-checked), so the
/// `complete:`/`incomplete:` numbers never rot after incremental edits. A running scan also
/// says how long it has run (read against `now`) and what the check-result cache has done for
/// it (`cache`, counted from the scan's start; None when this daemon runs no check-result
/// cache).
let internal scanProgressWith
    (registered: int)
    (unchecked: int)
    (now: System.DateTime)
    (cache: CheckCacheTally.CacheTally option)
    (scanState: ScanState)
    : ScanProgress.Progress =
    match scanState with
    | ScanIdle -> ScanProgress.Progress.Idle
    | Scanning(0, 0, startedAt) -> ScanProgress.Progress.Discovering(now - startedAt)
    | Scanning(total, completed, startedAt) ->
        let counts =
            cache
            |> Option.map (fun cache ->
                ({ Hits = cache.Hits
                   Misses = CheckCacheTally.CacheTally.misses cache
                   Replayed = cache.Replayed }
                : ScanProgress.CacheCounts))

        ScanProgress.Progress.Checking(completed, total, now - startedAt, counts)
    | ScanComplete elapsed -> ScanProgress.Progress.Complete(registered, unchecked, elapsed)

/// `scanProgressWith`, as the line it is shown as (`ScanProgress.render`).
let internal formatScanStatusWith
    (registered: int)
    (unchecked: int)
    (now: System.DateTime)
    (cache: CheckCacheTally.CacheTally option)
    (scanState: ScanState)
    : string =
    ScanProgress.render (scanProgressWith registered unchecked now cache scanState)

/// The daemon ties together a warm FSharpChecker, file watcher, check pipeline, and plugin host.
/// It runs until the provided CancellationToken is cancelled.
type Daemon
    internal
    (
        host: PluginHost,
        watcher: FileWatcher option,
        pipeline: CheckPipeline,
        graph: ProjectGraph,
        repoRoot: string,
        workspaceLoader: IWorkspaceLoader,
        mapProjectOptions: Types.ProjectOptions list -> FSharpProjectOptions list,
        discovery: DiscoveryCoordinator,
        scanAgent: ScanAgent,
        cancellationTokenRef: CancellationToken ref,
        ready: ManualResetEventSlim,
        scanSignal: ScanSignal,
        _fcsSuppressedCodes: Set<int>,
        lifetime: CancellationTokenSource,
        formatAll: unit -> Async<Result<string, string>>,
        excludePatterns: string list,
        idleExitMin: IdleExit.IdleWindow option,
        idleExitSource: IdleExit.ThresholdSource,
        pressureIdleFloorMin: IdleExit.PositiveMinutes option,
        // How often a running daemon checks that its root still exists (`VanishedRoot`).
        vanishedRootCheckEvery: TimeSpan,
        // When the wedge monitor calls a Running plugin wedged, and how often it looks.
        wedgeMonitor: PluginWedge.MonitorTiming,
        // Live scan-activity leases, shared with the scan supervisor that takes them.
        // Read by the idle-exit scheduler and the heartbeat so
        // a cold or forced scan is never mistaken for idleness.
        scanLeases: ScanActivity.ScanLeases,
        // The files the watcher has reported an edit to (`SuspectRecheck.EditedFiles`), shared
        // with the change-batch worker that records them.
        editedFiles: SuspectRecheck.EditedFiles,
        // Per-daemon process registry. Plugin-spawned children (test runners,
        // playwright drivers, file-command processes) register against it, and
        // Dispose kills everything still tracked — that is how `fshw stop` and
        // the wedge self-heal reap in-flight children instead of orphaning them.
        //
        // Taken as a PARAMETER, never constructed here: `createWith` must install
        // it before anything captures an ExecutionContext (see the comment there),
        // and a parameter makes that ordering the only constructible one.
        processRegistry: ProcessRegistry.Registry,
        // Closes watcher input and the change-batch worker.
        closeChanges: unit -> unit,
        // Posts a client request to the change-batch worker: it wakes a daemon a VCS
        // operation quieted (`VcsQuiet`). Resolves once the worker has run it.
        clientAsked: string -> Task<unit>,
        // What `status` reports about the VCS gate (`VcsQuiet.Notice`).
        vcsNotice: unit -> VcsQuiet.Notice,
        // The checker this daemon checks through: its own, or its partition's in a host.
        checker: FSharpChecker,
        // This session's snapshot epoch and manifest (ADR-045), shared with its change batches.
        snapshots: SnapshotEpoch.Ledger,
        // The test seam scans call before each publication (ADR-047).
        beforeScanPublication: (FileCheckResult -> unit) ref,
        // What lint reads of the task-cache entries its writes displaced, for the nightly shadow
        // (AUTOMATION-1816 step 2b; `DisplacementCapturingTaskCache`).
        displacement: TaskCache.DisplacementCapture,
        // Why this daemon started (FSHW-1), shared with the scans that record it: set by
        // `RunWith` from the lifecycle file before its cold scan starts.
        startCause: DaemonLifecycle.StartCause ref,
        // Builds the checker a file is asked of when its error survived the re-check
        // (`SuspectRecheck`): one that shares no state with `checker`.
        freshChecker: unit -> FSharpChecker
    ) =

    // 0 until the first Dispose claims it. `Run`, `RunWithIpc` and the owner's `use` all
    // dispose, possibly at once (a shutdown's `finally` beside the caller's): exactly one
    // of them runs the teardown.
    let disposeClaimed = ref 0

    // Settles when the scan `RunWithIpc` starts on serving has settled, however it ended.
    let startupScanSettled =
        System.Threading.Tasks.TaskCompletionSource(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    // The trees this daemon has already re-checked suspect answers for (`SuspectRecheck`).
    let retriedTrees = SuspectRecheck.RetriedTrees()

    // The first cause this daemon was asked to stop for, logged as it stops (`DaemonStop`).
    let stopRecord = DaemonStop.StopRecord()

    // This daemon's mark on its root (`VanishedRoot`), made once: by `MarkRoot` when
    // someone can learn of the daemon before it runs, otherwise by `RunWith`.
    let rootMark = lazy (VanishedRoot.mark repoRoot (Logging.warn "daemon"))

    // Expose a read-only view of the live project graph to plugins (via
    // PluginCtx.ProjectGraph) BEFORE DaemonConfig.registerPlugins runs, so the
    // TestPrune plugin can compute dependency fingerprints + fan out to dependent
    // test projects. All paths are absolute .fsproj strings.
    // `GetTransitiveDependents` includes the project itself; we drop it here so
    // the accessor's contract ("dependents, excluding self") holds.
    do
        host.SetProjectGraph
            { ObserveModel = fun () -> host.WorkSnapshot.ProjectModel
              ObserveCheckableFiles = fun () -> host.WorkSnapshot.ProjectModelFiles
              ObserveProjectInputs = fun () -> host.WorkSnapshot.ProjectModelInputs
              ObserveProjectOptions = fun () -> host.WorkSnapshot.ProjectModelOptions
              GetAllProjects = fun () -> graph.GetAllProjects() |> List.map AbsProjectPath.value
              GetTransitiveDependentProjects =
                fun fsproj ->
                    let self = AbsProjectPath.create fsproj

                    graph.GetTransitiveDependents(self)
                    |> List.filter (fun p -> p <> self)
                    |> List.map AbsProjectPath.value
              GetProjectReferences =
                fun fsproj ->
                    graph.GetReferences(AbsProjectPath.create fsproj)
                    |> List.map AbsProjectPath.value
              GetCanonicalDllPath = fun fsproj -> graph.GetCanonicalDllPath(AbsProjectPath.create fsproj)
              GetProjectsForFile =
                fun file ->
                    graph.GetProjectsForFile(AbsFilePath.create file)
                    |> List.map AbsProjectPath.value }

    /// The single live-coverage computation reused by every "incomplete" consumer
    /// (`status`/`WaitForScan`/logs via FormatScanStatus, and `check` via the
    /// IPC GetUnchecked closure). Both `host` and `pipeline` are in scope
    /// here, which is why it lives at this seam. Returns
    /// (registeredCount, uncheckedFiles) where unchecked = registered files that
    /// currently lack a valid FULL check in the host's live coverage set. The
    /// pipeline's registered-files denominator already excludes generated
    /// obj/bin files.
    let liveCoverage () =
        let registered = pipeline.GetAllRegisteredFiles()
        registered.Length, registered |> List.filter (host.IsFileChecked >> not)

    /// The live completeness signal as `(registered, unchecked files)`.
    ///
    /// THE SAME `liveCoverage` the IPC `GetUnchecked` closure serves to `fshw
    /// check` — exposed, not re-derived, so the daemon-backed check and the
    /// in-process `--run-once` check answer "did we actually check every file?" from
    /// ONE computation that cannot disagree with itself.
    member _.LiveCoverage() : int * AbsFilePath list = liveCoverage ()

    /// The last atomically completed project-discovery attempt. `None` means no
    /// attempt has completed or one is currently between clear and completion.
    member internal _.DiscoverySnapshot() : DiscoverySnapshot option = discovery.Completed

    /// The project model as a value rather than an absence:
    /// `Rediscovering` while an attempt is in flight, `Unobserved` before any attempt
    /// completed (or after the settling one faulted), and otherwise the classified
    /// completed outcome. The one reading a verdict may be green on is `Available`.
    member _.ProjectModel() : ProjectModel.Observation = discovery.Observation

    /// How this daemon's model-guarded publications ended (ADR-044): each `FileChanged`,
    /// `FileChecked` and `BatchChecked` a scan or change batch emits through `WithCurrent`.
    member _.Publications() : ProjectModel.Publications = discovery.Publications

    /// This session's current snapshot (ADR-045): its epoch, advanced only by its own
    /// accepted change cohorts, and the manifest of every path they changed.
    member _.Snapshot() : SnapshotEpoch.Manifest = snapshots.Current

    /// How much content this session's snapshots hashed, summed over its cohorts.
    member _.SnapshotHashed() : SnapshotEpoch.Hashed = snapshots.Hashed

    /// This session's epoch, manifest id and stale-refusal count (ADR-046).
    member _.SnapshotStatus() : SnapshotEpoch.SnapshotStatus = snapshots.Status

    /// Test seam (ADR-047): call `hold` with each answer a scan is about to publish, after
    /// the pipeline read its inputs and before its publication.
    member internal _.HoldScanPublications(hold: FileCheckResult -> unit) = beforeScanPublication.Value <- hold

    /// Only TOTAL loader failure is terminal here. A project that loaded but did
    /// not register is a distinct later-stage defect and must not be called an
    /// MSBuild evaluation failure.
    member internal this.TotalDiscoveryFailure() : string option =
        this.DiscoverySnapshot()
        |> Option.bind (fun snapshot -> totalDiscoveryFailure snapshot.Discovered snapshot.Loaded)

    member internal _.WaitForDiscoveryFailure() : Task<string option> =
        task {
            let! completed = discovery.WaitForCompletion()

            return
                completed
                |> Option.bind (fun snapshot -> totalDiscoveryFailure snapshot.Discovered snapshot.Loaded)
        }

    member internal _.WaitForDiscoveryAdmission() : Task<DiscoveryAdmission> =
        task {
            let! generation, completed = discovery.WaitForStableAdmission()

            return
                { Generation = generation
                  Failure =
                    completed
                    |> Option.bind (fun snapshot -> totalDiscoveryFailure snapshot.Discovered snapshot.Loaded) }
        }

    /// The plugin host that manages plugin lifecycle and event dispatch.
    member _.Host = host

    /// What a plugin reads of the task-cache entries its writes displaced: captured with
    /// `cache.nightlyShadow` on (AUTOMATION-1816 step 2b), off otherwise.
    member _.Displacement = displacement

    /// The checker this daemon checks through. In a repository host, sessions of one
    /// checker configuration share it.
    member _.Checker: FSharpChecker = checker

    member internal _.ProcessRegistry = processRegistry

    /// The check pipeline that performs incremental file checking.
    member _.Pipeline = pipeline

    /// This session's lane of its repository host's process scheduler, which admits its
    /// test hosts and builds; `None` for a per-worktree daemon.
    member _.Processes: WorkScheduler.Lane option = host.Processes

    /// The project dependency graph.
    member _.Graph = graph

    /// The repository root directory.
    member _.RepoRoot = repoRoot

    /// Mark the root as this daemon's now, not when its run begins (`VanishedRoot.mark`).
    /// A repository host answers an attach before the session's run is scheduled, and a
    /// client may delete the worktree as soon as it has the answer: a root deleted before
    /// it is marked cannot be told from one this daemon never owned, so the session would
    /// never end (AUTOMATION-1486). Idempotent; `RunWith` keeps the first mark.
    member internal _.MarkRoot() : unit = rootMark.Force() |> ignore

    /// Stop this daemon's run `cts` for `cause`. The first cause asked for is the one the
    /// daemon logs as it stops; every way a serving daemon ends goes through here.
    member _.Stop(cause: DaemonStop.StopCause, cts: CancellationTokenSource) : unit = stopRecord.Request(cause, cts)

    /// What stopped this daemon (`DaemonStop.Cancelled` while nothing has).
    member _.StopCause: DaemonStop.StopCause = stopRecord.Cause

    /// Signalled when the daemon is ready to accept file change events.
    member _.Ready = ready

    /// Completes once the scan a serving daemon starts on its own has settled: every scan
    /// admitted after it waits behind it, so a test that awaits this knows no unseen scan
    /// is still to land.
    member internal _.StartupScanSettled: System.Threading.Tasks.Task =
        startupScanSettled.Task

    interface IDisposable with
        member this.Dispose() =
            if Interlocked.Exchange(disposeClaimed, 1) = 0 then
                // Close admission first. Queued requests settle and live work is asked to
                // cancel, so nothing can launch a child after the registry reaps. Live
                // callbacks stay owned until they actually return.
                for close in [ closeChanges; (fun () -> closeScan scanAgent) ] do
                    try
                        close ()
                    with failure ->
                        Logging.error "daemon" $"closing supervised work failed: %O{failure}"

                // Call directly on the daemon's own registry rather than the
                // AsyncLocal current one — Dispose may run from a different
                // async context than the one that installed it.
                processRegistry.KillAll()
                lifetime.Cancel()
                lifetime.Dispose()
                watcher |> Option.iter (fun w -> (w :> IDisposable).Dispose())

                // ADR-059 §17: what check records saved this daemon, and what they did not.
                pipeline.CheckRecordsTally
                |> Option.iter (fun tally -> Logging.info "check-records" $"this daemon: %s{tally}")

                logMissSummary "task cache" (host.DrainTaskCacheMisses())

                match host.DemandTally with
                | "" -> ()
                | tally -> Logging.info "check-records" $"live checks demanded, by plugin: %s{tally}"

    /// Register a declarative framework-managed plugin handler.
    ///
    /// Registration starts the plugin's worker, which captures the current context: the
    /// daemon's process scope is installed for it, so what the plugin spawns is the
    /// daemon's to reap, whoever registers it.
    member _.RegisterHandler<'State, 'Msg>(handler: PluginFramework.PluginHandler<'State, 'Msg>) =
        use _processScope = ProcessRegistry.install processRegistry
        host.RegisterHandler(handler)

    /// Register a preprocessor (e.g., formatter) that runs before events are dispatched.
    member _.RegisterPreprocessor(preprocessor: IFsHotWatchPreprocessor) = host.RegisterPreprocessor(preprocessor)

    /// Register a project's options so its files can be checked incrementally.
    member _.RegisterProject(projectPath: string, options: FSharpProjectOptions) =
        pipeline.RegisterProject(projectPath, options)

    /// Get current scan state. Read from the published scan row; never waits for a scan.
    member _.GetScanState() = getScanStatus scanAgent

    /// Get current scan generation (incremented after each completed scan).
    member _.GetScanGeneration() = getScanGeneration scanAgent

    /// Set scan state (internal, for testing).
    member internal _.SetScanState(state: ScanState) = setScanStatus scanAgent state

    /// Once per tree, before a verdict is graded: re-check every file whose latest check
    /// left an `fcs-internal` entry, and every diagnostic-only red in a file no edit touched
    /// (`SuspectRecheck.settle`), and ask a fresh checker about each one still red.
    /// `awaitQuiet` waits until the host owns no work; it is what a held test run is waited
    /// for with, and what the re-check's own scans are settled with.
    member internal this.RecheckSuspectOnce(awaitQuiet: unit -> Async<unit>) : Async<SuspectRecheck.Settled option> =
        let internalSuspects () =
            host.GetErrorsByPlugin(PluginActivity.FcsInternalPluginName)
            |> Map.toList
            |> List.filter (fun (_, entries) -> not entries.IsEmpty)
            |> List.map fst

        SuspectRecheck.settle
            retriedTrees
            { Recheck =
                { ExclusiveHolders = host.ExclusiveHolders
                  SuspectFiles =
                    fun () ->
                        internalSuspects ()
                        @ SuspectRecheck.diagnosticOnlyReds (host.FailingReasons false) editedFiles.Contains
                        |> List.distinct
                  StillSuspect =
                    fun () ->
                        let failing = host.FailingReasons false

                        // At any severity: an entry under this key is a fault of the check.
                        let faults =
                            host.GetErrorsByPlugin(PluginActivity.FcsInternalPluginName)
                            |> Map.map (fun _ entries ->
                                entries |> List.map (fun entry -> PluginActivity.FcsInternalPluginName, entry))

                        internalSuspects () @ List.ofSeq failing.Keys
                        |> List.distinct
                        |> List.map (fun file ->
                            file,
                            [ failing; faults ]
                            |> List.collect (Map.tryFind file >> Option.defaultValue [])
                            |> List.distinct
                            |> List.map (fun (plugin, entry) ->
                                $"%s{plugin} line %d{entry.Line}: %s{entry.Message.ReplaceLineEndings(string ' ')}"))
                        |> Map.ofList
                  Drop = fun file -> pipeline.DropAnswer(AbsFilePath.create file)
                  Recheck = this.ScanAll
                  AskFresh =
                    fun files ->
                        async {
                            let took = Diagnostics.Stopwatch.StartNew()

                            let! answered =
                                pipeline.AskAfresh(
                                    freshChecker (),
                                    files |> List.map AbsFilePath.create,
                                    this.ScanAll()
                                )

                            return
                                { Answered = answered |> Set.map AbsFilePath.value
                                  Took = took.Elapsed }
                        } }
              TreeHash =
                fun () ->
                    try
                        Some (FsHotWatch.TreeHash.compute repoRoot excludePatterns).Hash
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException -> None
              AwaitQuiet = awaitQuiet
              Log = Logging.info "daemon"
              Reasons =
                fun () ->
                    internalSuspects ()
                    |> List.map (fun file -> file, SuspectRecheck.Reason.FcsInternal)
                    |> Map.ofList
              FileReceipt =
                SuspectRecheck.Receipt.file
                    (OutcomeStore.openFor repoRoot (Logging.info "suspect-recheck"))
                    (DaemonIdentity.BinaryIdentity.render (DaemonIdentity.currentIdentity ()))
                    repoRoot }

    /// A client asked for work: a daemon a VCS operation quieted checks the changes it
    /// held (`VcsQuiet`). Resolves once the change worker has run the request.
    member internal _.ClientAsked(request: string) : Task<unit> = clientAsked request

    /// Whether change batches check as they arrive, or wait for a client after a VCS operation.
    member internal _.VcsNotice() : VcsQuiet.Notice = vcsNotice ()

    /// Note that the watcher reported these changes (`editedFiles`).
    member internal _.NoteEdited(changes: FileChangeKind list) = editedFiles.Note changes

    /// The wait a `check` grades after: settle, re-check suspect answers once for this
    /// tree, and settle again when it did.
    member internal this.SettleForVerdict(bound: Ipc.WaitBound, ct: CancellationToken) : Task<unit> =
        task {
            let settleNow () =
                waitForVerdictUnlessDiscoveryFailed
                    this.WaitForDiscoveryAdmission
                    (fun bound -> waitForVerdict host bound ct)
                    bound

            do! settleNow ()

            let! _ =
                this.RecheckSuspectOnce(fun () -> settleNow () |> Async.AwaitTask)
                |> Async.StartAsTask

            ()
        }

    /// Scan all registered files — check each one and emit events to plugins.
    /// Completes when this request's scan has settled; a scan already running finishes
    /// first. Raises the scan's failure, or `ObjectDisposedException` once the daemon is
    /// disposed. Cancelling the caller cancels this request's scan.
    member _.ScanAll() =
        async {
            let! ct = Async.CancellationToken

            do! requestScan scanAgent ct
        }

    /// Admit a scan without waiting for it. The result resolves once the request is
    /// published and bound to later `WaitForScan` waiters, and carries its receipt.
    member internal _.AdmitScan(?consumers: PluginWorkOwner.ConsumerLeases) : Task<Task<unit>> =
        let consumers = defaultArg consumers PluginWorkOwner.HeldByDaemon
        Async.StartAsTask(admitScan scanAgent consumers CancellationToken.None)

    /// Run a single full scan in-process without watcher or IPC.
    /// Discovers projects, scans all files, waits for plugins to complete, returns statuses.
    member this.RunOnce() =
        async {
            do! this.ScanAll()

            do! this.Settle()

            return host.GetAllStatuses()
        }

    /// Block until every plugin reaches a terminal state — the settle half of
    /// `RunOnce`, WITHOUT the scan.
    ///
    /// Exposed for run-once `confirm`, which forces a full test
    /// run through the plugin host after the scan has already settled and must then
    /// wait out THAT run — a second `RunOnce` would re-scan and rebuild the world just
    /// to wait for a run that is already in flight.
    ///
    /// Tolerates an all-Idle host (plugins with no work this cycle) — it must never
    /// hang on a legitimately never-run plugin, so it asks only for rest, never for
    /// earned evidence.
    member _.Settle() =
        waitForAllTerminal host (System.TimeSpan.FromMinutes(30.0)) lifetime.Token
        |> Async.AwaitTask

    /// Run the daemon until cancellation is requested.
    member this.Run(cancellationToken: CancellationToken) =
        async {
            ready.Set()

            try
                let tcs = System.Threading.Tasks.TaskCompletionSource<unit>()

                use _reg = cancellationToken.Register(fun () -> tcs.TrySetResult() |> ignore)

                do! tcs.Task |> Async.AwaitTask
            finally
                ready.Dispose()
                (this :> IDisposable).Dispose()
        }
        |> ProcessRegistry.withRegistryAsync processRegistry

    /// Discover .fsproj files in src/ and tests/ and register them with the pipeline.
    member _.DiscoverAndRegisterProjects() =
        discovery.Run(fun () ->
            async {
                let! completed =
                    discoverAndRegisterProjects
                        repoRoot
                        workspaceLoader
                        mapProjectOptions
                        graph
                        pipeline
                        host.Phases
                        excludePatterns
                        true

                return completed, ()
            })

    /// The scan's progress. Completeness is read LIVE from the host's coverage set
    /// (registered minus currently-checked) so the numbers agree with `fshw check` and never
    /// rot after incremental edits — only the scan marker comes from the scan supervisor's
    /// published row.
    member _.ScanProgress() : ScanProgress.Progress =
        let (registered, unchecked) = liveCoverage ()
        let row = getScanRow scanAgent

        scanProgressWith
            registered
            unchecked.Length
            System.DateTime.UtcNow
            (if pipeline.HasCheckCache then
                 Some(CheckCacheTally.CacheTally.since row.CacheAtScanStart pipeline.CacheTally)
             else
                 None)
            row.ScanState

    /// `ScanProgress`, as the line it is shown as (`ScanProgress.render`).
    member this.FormatScanStatus() =
        ScanProgress.render (this.ScanProgress())

    /// Run the daemon with IPC server on the given pipe name.
    /// Discovers projects, performs initial scan, then watches for changes.
    /// Serve this daemon until `cts` is cancelled, then dispose it.
    ///
    /// `serve` is handed the daemon's RPC configuration and must run until `cts` is
    /// cancelled: a per-worktree daemon serves its own pipe (`RunWithIpc`), a session
    /// of a repository host registers with the host's endpoint. After cancellation the
    /// daemon waits at most `serveBound` for `serve` to finish. `startedAt` is when this
    /// daemon's start began — the process start for a per-worktree daemon, the attach
    /// for a hosted session — and is what the Startup phase is measured from.
    member this.RunWith
        (
            serve: DaemonRpcConfig -> CancellationTokenSource -> Async<unit>,
            serveBound: TimeSpan,
            startedAt: DateTime,
            cts: CancellationTokenSource
        ) =
        // What this starts runs in the daemon's process scope, and the caller's is
        // untouched however it is started.
        async {
            try
                // Why this daemon started (FSHW-1): what the daemon before it left, read
                // before this one marks itself running and before its cold scan records
                // the cause. Whether runs were recorded is read before this daemon adds any.
                let cause, marked =
                    DaemonLifecycle.start
                        repoRoot
                        Environment.ProcessId
                        (System.IO.File.Exists(RunRecords.recordPath repoRoot))

                startCause.Value <- cause

                match marked with
                | Ok() -> ()
                | Result.Error message -> Logging.warn "daemon" $"could not mark this daemon running: %s{message}"

                // Admitted before the `Scan` RPC replies, so the `WaitForScan` a client
                // sends next is bound to this request rather than to an earlier one
                // that failed. The scan itself runs on without the caller; what it sets
                // off is held through the caller's run claim, when it has one, so test
                // runs only that caller wanted are cancelled once it has gone.
                let onScan (invocation: string option) =
                    // `fshw check` asks through here, so it is what wakes a daemon a VCS
                    // operation quieted. The scan does not wait for the held batch: both
                    // are owned work, and the verdict settles after both.
                    try
                        this.ClientAsked "scan"
                        |> _.ContinueWith(
                            (fun (failed: Task<unit>) ->
                                Logging.debug
                                    "vcs"
                                    $"client wake settled with %s{failed.Exception.GetBaseException().Message}"),
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted,
                            TaskScheduler.Default
                        )
                        |> ignore
                    with failure ->
                        // As for a watcher change: the admission stays queued on the store.
                        Logging.warn "vcs" $"client wake still pending: %s{failure.Message}"

                    this.AdmitScan(RunClaim.leaseFor repoRoot invocation)
                    |> SupervisedWork.waitWithin AsyncRuntime.pool SupervisedWork.AdmissionBound
                    |> ignore

                let triggerBuild () =
                    async {
                        let files = pipeline.GetAllRegisteredFiles() |> List.map AbsFilePath.value

                        if not files.IsEmpty then
                            host.EmitFileChanged(SourceChanged files)
                    }

                let rerunPlugin (name: string) =
                    async {
                        // `fshw rerun` starts a daemon when none runs, and the daemon serves
                        // before its startup scan discovers: asked first, it has no sources to
                        // re-fire over until that discovery completes.
                        let firstDiscovery = discovery.WaitForFirstDiscoveryToBegin()

                        if not firstDiscovery.IsCompleted then
                            Logging.info "daemon" $"rerun of %s{name} is waiting for the first project discovery"

                        do! firstDiscovery.WaitAsync(cts.Token) |> Async.AwaitTask

                        // Captured: a re-discovery clears the registered files while it runs.
                        let! sources =
                            discovery.Capture(fun _ -> pipeline.GetAllRegisteredFiles() |> List.map AbsFilePath.value)

                        return host.RerunPlugin(PluginFramework.PluginName.create name, (fun () -> sources))
                    }

                // Request-time completeness signal for `check`'s exit code. ONE
                // definition of "registered minus checked" — shared with
                // FormatScanStatus via the daemon-level `liveCoverage`.
                let getUnchecked () =
                    liveCoverage () |> snd |> UncheckedFiles.ofFiles repoRoot

                // How many clients are watching this host: every in-flight verdict wait
                // holds an observation lease, published with the work it is waiting on
                // (`waitForEvidenceCore`). Feeds idle-exit and the heartbeat below, so the
                // daemon is NEVER treated as idle while a client is blocked on a verdict —
                // a client can be waiting while every plugin is momentarily quiet, and
                // idle-exit firing mid-wait drops it with a connection error instead of a
                // verdict. Read from the same publication that answers whether the host
                // owns work, rather than from a counter kept beside it.
                let observingClients () = host.WorkSnapshot.ObserverCount

                let rpcConfig: DaemonRpcConfig =
                    { Host = host
                      RequestShutdown = fun () -> this.Stop(DaemonStop.InProcessCaller, cts)
                      RequestStop = fun request -> this.Stop(DaemonStop.RpcStop request, cts)
                      StopForMemory = fun breach -> this.Stop(DaemonStop.MemoryCap breach, cts)
                      LiveRunClaims = fun () -> RunClaim.live repoRoot |> List.map RunClaim.describe
                      Stopping =
                        fun () ->
                            if cts.IsCancellationRequested then
                                Some stopRecord.Cause
                            else
                                None
                      RequestScan = onScan
                      InvocationReleased = RunClaim.releasedFor repoRoot
                      GetScanStatus = this.ScanProgress
                      GetScanGeneration = this.GetScanGeneration
                      TriggerBuild = triggerBuild
                      FormatAll = formatAll
                      WaitForScanGeneration =
                        fun afterGen ->
                            // Race the scan-signal waiter against daemon shutdown so
                            // `fshw stop` faults the in-flight RPC. The linked CTS
                            // is disposed on every path so the inner `Task.Delay`'s
                            // registration on `cts.Token` doesn't outlive the call.
                            task {
                                use linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token)

                                let waiter =
                                    scanSignal.WaitForGeneration(afterGen, this.GetScanGeneration()) :> Task

                                let cancel = Task.Delay(System.Threading.Timeout.Infinite, linked.Token)
                                let! winner = Task.WhenAny([| waiter; cancel |])

                                if obj.ReferenceEquals(winner, cancel) then
                                    raise (System.OperationCanceledException(DaemonShuttingDownMessage, cts.Token))

                                linked.Cancel()
                                // The waiter may have settled with its scan's failure.
                                do! waiter
                            }
                      // The WaitForComplete RPC path: it must not report a vacuous clean on
                      // a cold / never-ran daemon, so it waits for EVIDENCE about the
                      // current model, not for a reported status. The wait takes the
                      // observation lease itself, so an in-flight client wait inhibits
                      // idle-exit on every exit path (verdict, timeout, or shutdown
                      // cancellation) without a bracket at this call site to forget.
                      //
                      // A check that settles holding suspect answers re-checks them once
                      // for this tree before it is graded (`SettleForVerdict`).
                      WaitForAllTerminal = fun bound -> this.SettleForVerdict(bound, cts.Token)
                      // A reader's wait (`fshw findings`): settle, nothing else.
                      WaitForRest = fun timeout -> waitForAllTerminal host timeout cts.Token
                      WorkQuietFor =
                        fun () ->
                            if host.AnyPluginBusy() then
                                System.TimeSpan.Zero
                            else
                                max System.TimeSpan.Zero (HostClock.awakeUtc () - host.LastActivityAt())
                      RerunPlugin = rerunPlugin
                      InvalidateCache =
                        fun () ->
                            task { do! System.Threading.Tasks.Task.Run(System.Action(fun () -> host.ClearTaskCache())) }
                      GetUnchecked = getUnchecked
                      GetProjectModel = this.ProjectModel
                      GetPublications = this.Publications
                      GetSnapshot = fun () -> snapshots.Status
                      GetVcs = vcsNotice
                      // Captured here, with this daemon's process scope installed: in a
                      // repository host the session's endpoint is served from the host's
                      // context, and the session's RPCs still run in the session's.
                      Context = Option.ofObj (ExecutionContext.Capture()) }

                // Everything before the daemon serves — runtime boot (per-worktree),
                // config and analyzer loading, the singleton lock — is wall time a cold
                // `check` waits on.
                host.Phases.Record(
                    DaemonPhases.Phase.Startup,
                    startedAt,
                    DateTime.UtcNow - startedAt,
                    Some "daemon start to serving"
                )

                // Marked before the daemon serves: a client that sees it serving may
                // delete the root at once, and a root deleted before it is marked
                // cannot be told from one this daemon never owned. A hosted session was
                // marked earlier, before its attach was answered (`MarkRoot`).
                let rootPresent = rootMark.Force()

                // Every way this daemon ends is `cts.Cancel()`: a stop request, a signal, a
                // `.fshw.json` edit, idle exit, a vanished root, a wedged plugin, the memory cap. The work it
                // owns at that instant is killed where it stands, so name it on disk for
                // whoever meets what it left (`Interruption`), with the cause `StopRecord`
                // recorded before it cancelled (FSHW-128: without it a wedge self-stop read
                // as a requested stop). Idle exit owns nothing and records nothing.
                use _interruption =
                    cts.Token.Register(fun () ->
                        let owned = host.BusyPluginNames()

                        if not owned.IsEmpty then
                            let started =
                                host.GetAllStatuses()
                                |> Map.toList
                                |> List.choose (fun (_, status) ->
                                    match status with
                                    | Running since -> Some since
                                    | Idle
                                    | Completed _
                                    | Failed _ -> None)

                            let interrupted: Interruption.Record =
                                { At = DateTime.UtcNow
                                  Pid = Environment.ProcessId
                                  InFlight = owned
                                  Plugins =
                                    match started with
                                    | [] -> Interruption.NoneRunning
                                    | _ -> Interruption.RunningSince(List.min started)
                                  Cause = Interruption.Stopped stopRecord.Cause }

                            Interruption.record repoRoot interrupted

                            Logging.warn
                                "daemon"
                                $"Shutting down with work in flight: %s{Interruption.describe interrupted}")

                // Before the first client can connect: a run it asks for must wait for the model
                // the startup scan is about to discover, not launch without one.
                discovery.ExpectFirstDiscovery()

                // Started on this thread: a server creates its listening instances
                // before its first wait, so the daemon accepts connections before this
                // method goes on. Queued to the thread pool instead, a loaded box could
                // hold the start back while a client probing for the daemon finds none.
                let ipcTask = Async.StartImmediateAsTask(serve rpcConfig cts)

                // Idle-exit scheduler. When a threshold is configured, arm a 30s
                // timer that gracefully shuts the daemon down once it has been idle
                // for the window, via the SAME `cts.Cancel()` path the IPC Shutdown
                // request uses: that unblocks the wait below, runs this method's
                // `finally` (Dispose: KillAll + lifetime.Cancel + watcher dispose),
                // and lets the CLI clean up the pidfile — no `Environment.Exit`.
                // The next `fshw` command auto-restarts the daemon.
                //
                // The decision logic lives in the pure, unit-tested `IdleExit`
                // module; injected here are the live clock/busy/activity/pressure
                // and the shutdown action. Memory pressure (`readMemoryPressure`:
                // the macOS kernel level, else the GC mark) SHORTENS the window to
                // `min(N, pressureFloor)` per tick so a tight machine sheds idle
                // workspace daemons fast; the default workspace stays exempt
                // because its `idleExitMin` is `None` and pressure never creates a
                // window.
                use _idleExitTimer: IDisposable =
                    match idleExitMin with
                    | Some window ->
                        let deps: IdleExit.IdleExitDeps =
                            { Window = window
                              // AUTO's window follows what a restart would select, as the
                              // test plugin last published it (AUTOMATION-1623, ADR-069).
                              RestartSelection = fun () -> Restart.read repoRoot
                              Source = idleExitSource
                              PressureFloorMin = pressureIdleFloorMin
                              Pressure = IdleExit.readPressure
                              Now = HostClock.awakeUtc
                              // Inhibited by plugin work in flight (mailbox events
                              // or an exclusive background run), a client blocked
                              // on a verdict wait, or a scan in flight. The wait
                              // leg keeps idle-exit from firing out from under a
                              // connected `fshw check` that is blocked waiting for
                              // evidence; the scan leg covers the
                              // cold FCS analysis that raises neither of the other
                              // two and used to be terminated as "idle".
                              Inhibitors =
                                fun () ->
                                    IdleExit.idleInhibitors
                                        (host.AnyPluginBusy())
                                        (observingClients ())
                                        (ScanActivity.ScanLeases.inFlight scanLeases)
                              LastActivityAt = host.LastActivityAt
                              Shutdown = fun window -> this.Stop(DaemonStop.IdleExit window, cts)
                              Log = fun message -> Logging.info "idle-exit" message }

                        IdleExit.createTimer deps
                    | _ ->
                        IdleExit.disabledLine idleExitSource |> Option.iter (Logging.info "idle-exit")

                        // No-op disposable when idle-exit is off.
                        { new IDisposable with
                            member _.Dispose() = () }

                // A deleted root ends the daemon through the same `cts.Cancel()` path.
                // Nothing else would: a detached daemon and a host's session outlive
                // whatever started them, and a host never idles while a session lives.
                use _vanishedRoot =
                    VanishedRoot.watch
                        vanishedRootCheckEvery
                        rootPresent
                        (fun () -> this.Stop(DaemonStop.RootVanished, cts))
                        (Logging.warn "daemon")

                // Activity heartbeat. Publishes `<repoRoot>/.fshw/heartbeat` — Unix
                // epoch seconds, rewritten every 15s — for exactly as long as a run
                // is in progress, and NEVER while idle. That "only while running"
                // property is the value: a daemon that is alive but wedged does not
                // beat, so process liveness and activity can be told apart. Beat
                // failures are logged and swallowed inside `runTick` — the daemon
                // must never die for failing to announce itself.
                use _heartbeat: IDisposable =
                    Heartbeat.createBeat
                        { Now = fun () -> System.DateTime.UtcNow
                          // Same two live signals idle-exit reads. `AnyPluginBusy`
                          // is the leg that spans long quiet phases: a plugin's
                          // inflight count is held for the whole lifetime of an
                          // exclusive run, so a ten-minute silent browser suite
                          // keeps beating without emitting anything.
                          RunActive =
                            fun () ->
                                Heartbeat.runActive
                                    (host.AnyPluginBusy())
                                    (observingClients ())
                                    (ScanActivity.ScanLeases.anyInFlight scanLeases)
                          Write = Heartbeat.writeTo repoRoot
                          Log = Logging.warn "heartbeat"
                          Cadence = Heartbeat.DefaultCadence }

                // Plugin-wedge monitor. A plugin that reported Running and neither completes
                // nor makes progress for the bound is wedged (FSHW-130). The monitor logs escalating
                // "still running … (no completion posted)" lines every 5 min so a
                // silent log is not mistaken for a healthy idle daemon; past the
                // bound it names the wedge, writes the last-wedge breadcrumb (the
                // next CLI command prints what happened), and gracefully restarts
                // the daemon via the SAME `cts.Cancel()` path as `fshw stop`, so
                // children are reaped and SQLite is never killed mid-write. The
                // bound sits above the verdict deadline plus grace, so a client
                // blocked on WaitForComplete gets its own more specific
                // TimeoutException first. A long run that still progresses is never restarted.
                // Every age the monitor judges is awake time (AUTOMATION-1488): its clock is
                // `HostClock.awakeUtc`, the clock `LastActivityAt` and the host's Running stamps
                // are taken on, so a box that slept through a run is not restarted as wedged
                // when it wakes. Running ages are the host's own stamps, the ones `fshw status`
                // reads, so the two agree on a wedge (AUTOMATION-1489); queued results are still
                // anchored from their wall-clock stamps.
                let runningPlugins = PluginWedge.monitoredRunning host

                let queuedAnchors =
                    PluginWedge.AwakeAnchors(
                        HostClock.system,
                        HostClock.awakeUtc,
                        fun () ->
                            host.GetAllStatuses()
                            |> Map.toList
                            |> List.collect (fun (name, s) ->
                                match s with
                                | Running _ ->
                                    host.GetActivitySnapshot(name).Subtasks
                                    |> List.filter (fun t -> PluginFramework.QueuedResult.isSubtaskKey t.Key)
                                    |> List.map (fun t -> name, t.StartedAt)
                                | _ -> [])
                    )

                use _wedgeMonitor: IDisposable =
                    PluginWedge.createMonitorWith
                        wedgeMonitor.Every
                        { Bound = wedgeMonitor.Bound
                          ResultQueuedBound = PluginWedge.DefaultResultQueuedBound
                          EscalateEvery = PluginWedge.DefaultEscalateEvery
                          Now = HostClock.awakeUtc
                          RunningPlugins = runningPlugins
                          QueuedResults = queuedAnchors.Read
                          Awaiting =
                            fun name ->
                                let work = host.WorkSnapshot

                                PluginWedge.describeAwaiting
                                    System.DateTime.UtcNow
                                    (host.GetActivitySnapshot(name).Subtasks
                                     |> List.map (fun t -> t.Key, t.StartedAt))
                                    (boundedWorkOf work name)
                                    (work.PendingEventsOf name)
                          AnyBusy = fun () -> host.AnyPluginBusy()
                          LastActivityAt = host.LastActivityAt
                          Log = Logging.info "wedge"
                          OnWedged =
                            fun message ->
                                Logging.error "wedge" message
                                PluginWedge.writeBreadcrumb repoRoot message
                                this.Stop(DaemonStop.Wedged message, cts) }

                cancellationTokenRef.Value <- cts.Token
                ready.Set()

                // Register cancellation before starting the scan so that cancellation during
                // the initial scan unblocks RunWithIpc immediately rather than waiting for the
                // scan to complete. This prevents test-process hangs when cts is cancelled while
                // the scan is still running (e.g. under thread-pool contention in test suites).
                //
                // Continuations run asynchronously: `cts.Cancel()` is called from inside
                // RPC handlers (`Shutdown`), and an inline continuation would run this
                // whole teardown — including the wait for the IPC server, which waits for
                // that very handler's connection — before the handler could reply.
                let tcs =
                    System.Threading.Tasks.TaskCompletionSource<unit>(
                        System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                    )

                use _reg = cts.Token.Register(fun () -> tcs.TrySetResult() |> ignore)

                // Race against cancellation so a slow scan doesn't block shutdown.
                let scanTask = Async.StartAsTask(this.ScanAll())

                scanTask.ContinueWith(fun (_: System.Threading.Tasks.Task) ->
                    discovery.FirstDiscoveryNoLongerExpected()
                    startupScanSettled.TrySetResult() |> ignore)
                |> ignore

                do!
                    [| scanTask :> System.Threading.Tasks.Task
                       tcs.Task :> System.Threading.Tasks.Task |]
                    |> System.Threading.Tasks.Task.WhenAny
                    |> Async.AwaitTask
                    |> Async.Ignore

                do! tcs.Task |> Async.AwaitTask

                // One line naming what stopped this daemon, ahead of the caller's
                // "Daemon stopped." (AUTOMATION-1675).
                Logging.warn "daemon" (DaemonStop.line this.StopCause)

                // The reason the next daemon's cold start names (FSHW-1). A CLI that
                // restarted this daemon may have left its own first; `leave` keeps it.
                match DaemonLifecycle.leave repoRoot (DaemonLifecycle.ExitReason.ofStopCause this.StopCause) with
                | Ok() -> ()
                | Result.Error message -> Logging.warn "daemon" $"could not leave the stop reason: %s{message}"

                let! _ =
                    System.Threading.Tasks.Task.WhenAny(ipcTask, System.Threading.Tasks.Task.Delay serveBound)
                    |> Async.AwaitTask

                if ipcTask.IsFaulted then
                    Logging.debug "daemon" $"IPC shutdown: %s{ipcTask.Exception.GetBaseException().Message}"
            finally
                ready.Dispose()
                (this :> IDisposable).Dispose()
        }
        |> ProcessRegistry.withRegistryAsync processRegistry

    /// Serve this daemon on its own pipe until `cts` is cancelled.
    member this.RunWithIpc(pipeName: string, cts: CancellationTokenSource) =
        // Measured from the process start, the earliest instant this process can
        // vouch for.
        let processStartedAt =
            try
                System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()
            with _ ->
                DateTime.UtcNow

        // The server drains its connections, then waits for its pipe name to be
        // released; a daemon disposed before that could hand a CLI a pipe that still
        // accepts connections but has no daemon behind it.
        let serverBound =
            IpcServer.ConnectionDrainBound
            + IpcServer.ReleaseBound
            + System.TimeSpan.FromSeconds(1.0)

        this.RunWith(IpcServer.start pipeName, serverBound, processStartedAt, cts)

/// Execute the full scan logic, returning the updated agent state.
/// split the registered set into what can still be scanned and
/// what has vanished, with existence injected so the decision is testable
/// without touching a disk.
///
/// Extracted from `performScan` because the pruning had no test of its own: the
/// clearing primitive was covered on a synthetic ledger, and the partition that
/// decides WHAT to clear — the half a rename actually exercises — was not.
///
/// The property worth pinning is the SECOND element never reaching the scan.
/// `performScan` clears the vanished paths before scanning, and the ordering is
/// load-bearing: clearing afterwards would leave a finding keyed to a path
/// nothing will look at again, which is the wedge this ordering exists to close.
/// A test asserting the scan list excludes a vanished path catches a reordering,
/// because a scan that saw the path is a scan the clear did not precede.
let internal partitionVanished (exists: string -> bool) (registered: string list) : string list * string list =
    registered |> List.partition exists

/// Whether the last completed scan answers a scan request admitted at `admittedAt`: the
/// line saying so and that scan's completed state, or `None` for a real scan.
///
/// A scan request asks for every registered file to be checked as it is on disk NOW.
/// `fshw check` against a daemon still in its cold scan sends such a request, and
/// running it as a second full scan re-asks FCS the questions that scan just answered.
///
/// - Admitted before the scan began reading the tree: every file it checked was read
///   after the request arrived, so it answers the request.
/// - Admitted while it was reading: it answers the request when the tree is still
///   exactly the one it checked — the same project fingerprint, no restore since
///   discovery, the same model, every registered source with the text it checked, and
///   every in-repository reference with the bytes it typed against, all read from disk
///   NOW. Any difference is logged and runs a real scan.
/// - Admitted after it completed: a real scan, so a forced scan on an idle daemon still
///   re-checks the tree.
let private answeredByLastScan
    (ctx: BatchContext)
    (state: ScanAgentState)
    (admittedAt: int64)
    : Async<(string * ScanState) option> =
    async {
        match state.LastScan with
        | Some last when admittedAt < last.ReadFrom ->
            return
                Some(
                    "Scan request answered by the scan that read the tree after it was admitted — not scanning again",
                    last.State
                )
        | Some({ Stamp = Some stamp } as last) when admittedAt < last.CompletedAt ->
            let! difference =
                if fingerprintFsprojFiles ctx.RepoRoot ctx.ExcludePatterns <> state.LastFingerprint then
                    async.Return(Some "project files changed since the last scan")
                elif not (restoredSinceDiscovery ctx.ContentTracker (ctx.Pipeline.GetRegisteredProjects())).IsEmpty then
                    async.Return(Some "a restore changed the package graph since the last scan")
                else
                    async {
                        // `Capture` only copies; the files are read after it releases.
                        let! epoch, registered =
                            ctx.Discovery.Capture(fun (epoch, _) ->
                                epoch, ctx.Pipeline.GetAllRegisteredFiles() |> List.map AbsFilePath.value)

                        return
                            TreeStamp.firstDifference
                                TreeStamp.readTextHash
                                TreeStamp.readBytesHash
                                epoch
                                registered
                                stamp
                    }

            match difference with
            | Some difference ->
                Logging.info "scan" $"Scan request queued during the last scan: %s{difference} — scanning"
                return None
            | None ->
                return
                    Some(
                        $"Scan request queued during the last scan answered by it: %d{stamp.Sources.Count} source(s) and %d{stamp.References.Count} in-repository reference(s) verified unchanged on disk — not scanning again",
                        last.State
                    )
        | _ -> return None
    }

/// Which kind of scan this is, for the activity lease and the metrics record.
/// Generation 0 means nothing has completed yet, so this is the daemon's cold
/// scan — the phase the idle exit used to terminate.
let private scanKindFor (state: ScanAgentState) =
    if state.Generation = 0L then
        ScanActivity.ScanKind.Cold
    else
        ScanActivity.ScanKind.Forced

/// How many times a scan re-captures the project model before a model that keeps
/// being replaced fails it. The same bound, for the same reason, as
/// `changeBatchAttemptLimit`: a mid-scan rediscovery is a normal event and one
/// retry almost always settles it, but "capture the current model" is not a
/// convergent loop on a repository something is rewriting continuously, and an
/// unbounded scan is a check that never returns.
let internal scanAttemptLimit = 5

/// A scan whose captured model was replaced on every attempt. Named, because the
/// alternative an operator saw was `Could not connect to daemon` — the daemon was
/// answering perfectly well and the fault is in the tree, not the pipe.
type internal ModelKeptChangingDuringScanException(attempts: int) =
    inherit
        InvalidOperationException(
            $"SCAN MODEL KEPT CHANGING: the project model was replaced during each of %d{attempts} scan attempts, \
              so no scan could publish results about the model it had checked. Nothing was published and no \
              results are being withheld. Something rewrote project files throughout the scan — a build, \
              restore or code generator running alongside the check is the usual cause; the `Rediscovering` \
              lines in %s{Logging.logPointer ()} name each replacement and what triggered it."
        )

/// Recognize the terminal across the JSON-RPC exception boundary, which does not
/// preserve the concrete type. Same stable-prefix technique as
/// `isTotalDiscoveryFailureMessage`, for the same reason.
let internal isModelKeptChangingDuringScanMessage (message: string) : bool =
    not (isNull message)
    && message.Contains("SCAN MODEL KEPT CHANGING:", StringComparison.Ordinal)

/// Returns once the build plugin owns no work: no event it was sent and has not finished with,
/// and no build. A scan's checks wait for it (FSHW-208). A build rewrites the outputs they read,
/// so a check beside it answers for inputs the finished build has replaced: it is asked again,
/// and its record is filed under a key nobody looks up.
///
/// The wait has no bound of its own: a check started because a wait ran out (the scan's did,
/// after 10 minutes) is void all the same. The build's `timeoutSec` and the scan's own deadline,
/// which counts from the last file it checked, end it. A change batch does not wait here: beside a
/// test run its save would then not reach the build plugin until that run ended
/// (`HostedCheckSemanticsTests`). It leaves its files to the scan (`ScanIntake`), or, with no scan
/// under way, checks them at once.
let private buildAtRest (host: PluginHost) (ct: CancellationToken) : Async<unit> =
    async {
        while host.WorkSnapshot.IsPluginBusy "build" do
            do! Task.Delay(50, ct) |> Async.AwaitTask
    }

let private performScan
    (ctx: BatchContext)
    (scanLeases: ScanActivity.ScanLeases)
    // Has a change batch check these files, whose content an earlier batch already admitted.
    (giveBack: Set<AbsFilePath> -> unit)
    // The clients this scan runs for: what it dispatches is held by them.
    (consumers: PluginWorkOwner.ConsumerLeases)
    (state: ScanAgentState)
    (ct: CancellationToken)
    // Publishes the scan's progress into its supervisor row while the scan runs, and restarts
    // its deadline at each file checked (FSHW-228).
    (live: SupervisedWork.Live<ScanAgentState>)
    =
    // Survives a re-capture. An attempt that already re-discovered and memoized the
    // project fingerprint must not pay a second MSBuild evaluation on the next one:
    // a supersession whose cause was a real `.fsproj` edit changes the hashes too,
    // so the next attempt still re-discovers when — and only when — it must.
    let fingerprintMemo = ref state.LastFingerprint
    // The pipeline's check-start count when the scan began, set once by `scanBody` so it
    // spans every attempt: a replaced model's cancelled checks are this scan's cost too.
    let checkStartsAtScanStart = ref 0L
    // The cache's tally then, likewise: the scan's own hits and misses are the difference.
    let cacheTallyAtScanStart = ref CheckCacheTally.CacheTally.empty
    // The check-record misses then, likewise (AUTOMATION-1607).
    let recordMissesAtScanStart = ref CheckCacheTally.MissTally.empty

    let scanAttempt =
        async {
            let host = ctx.Host
            let pipeline = ctx.Pipeline
            let graph = ctx.Graph

            // The scan is the single largest phase a cold
            // `check` waits on (12 min of FCS tiers on a 22-project repository) and
            // the one `WaitForScan` blocks on without any plugin owning it. One
            // record for the WHOLE scan — discovery admission, build settlement and
            // the check tiers — so the verdict can cover that wait by name.
            use scanPhase =
                host.Phases.Begin(DaemonPhases.Phase.Scan(ScanActivity.ScanKind.describe (scanKindFor state)))

            // Re-discover projects before scanning so that removed files/projects
            // are cleared before results are returned to the client. Without this,
            // a concurrent processChanges re-discovery (triggered by the file watcher
            // with debounce delay) may complete AFTER the scan signals waiters,
            // leaving stale FCS errors visible for one cycle.
            // Guarded by fsproj fingerprint to skip expensive MSBuild evaluation
            // when no project files have changed.
            let currentFingerprint = fingerprintFsprojFiles ctx.RepoRoot ctx.ExcludePatterns

            // The newest hashes any re-discovery read, not only this scan's: a change batch
            // that re-discovered a checkout has already applied it.
            let mutable lastFingerprint =
                ctx.DiscoveredFingerprint.Value |> Option.defaultValue fingerprintMemo.Value
            // See `answeredByLastScan`; set once this attempt starts reading the tree.
            let mutable readFrom: int64 option = None
            // See `TreeStamp`: what this attempt's checks read.
            let mutable referenceHashes: Map<string, string> = Map.empty

            let checkedSources =
                Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal)

            // Restore what needs it before the discovery below loads the model — see
            // `DepsFreshness.preflight`. The projects discovery will read, and the ones
            // the current model holds.
            let preflightOf (projects: string list) =
                match ctx.DepsGate with
                | None -> Map.empty
                | Some gate ->
                    let answers = DepsFreshness.preflight gate projects

                    let restoredOk =
                        answers |> Map.filter (fun _ result -> result = DepsFreshness.RecoveredOk)

                    if not restoredOk.IsEmpty then
                        Logging.info
                            "deps"
                            $"Restored %d{restoredOk.Count} project(s) before discovery%s{describeChangedProjects ctx.RepoRoot (restoredOk |> Map.keys |> List.ofSeq)}"

                    answers

            let preflightedProjects =
                let isExcluded = PathFilter.isExcludedPath ctx.RepoRoot ctx.ExcludePatterns

                (Discovery.findFsprojFiles ctx.RepoRoot
                 |> List.filter (fun f -> not (isExcluded f)))
                @ pipeline.GetRegisteredProjects()
                |> Set.ofList

            let mutable preflighted = preflightOf (Set.toList preflightedProjects)

            // A second pass only for a project the discovery reached outside its roots
            // and the preflight could not name, when the gate restored it.
            let mutable discoveryPasses = 0

            while discoveryPasses < 2 do
                discoveryPasses <- discoveryPasses + 1

                let restored =
                    restoredSinceDiscovery ctx.ContentTracker (pipeline.GetRegisteredProjects())

                if currentFingerprint <> lastFingerprint || not restored.IsEmpty then
                    if currentFingerprint <> lastFingerprint then
                        Logging.info "daemon" (fingerprintChangeLine ctx.RepoRoot lastFingerprint currentFingerprint)
                    else
                        Logging.info
                            "daemon"
                            $"Scan re-discovery: a restore changed the package graph of %d{restored.Length} project(s) since their model was loaded%s{describeChangedProjects ctx.RepoRoot restored}"

                    let! completed, _ =
                        rediscoverAndClearRemoved
                            ctx.RepoRoot
                            ctx.Loader
                            ctx.MapOptions
                            ctx.Discovery
                            graph
                            pipeline
                            host
                            "scan"
                            ctx.ExcludePatterns
                            ctx.ContentTracker
                            ctx.DiscoveredFingerprint
                            true

                    // A total loader failure is retryable even when no .fsproj bytes
                    // changed (for example after repairing an app-local assembly). Do
                    // not memoize the failed fingerprint and suppress the next attempt.
                    if totalDiscoveryFailure completed.Discovered completed.Loaded |> Option.isNone then
                        lastFingerprint <- currentFingerprint
                        fingerprintMemo.Value <- currentFingerprint

                if discoveryPasses = 1 then
                    let outside =
                        pipeline.GetRegisteredProjects()
                        |> List.filter (fun project -> not (Set.contains project preflightedProjects))

                    let outsideAnswers = preflightOf outside

                    preflighted <-
                        Map.fold (fun acc project result -> Map.add project result acc) preflighted outsideAnswers

                    if
                        not (
                            outsideAnswers
                            |> Map.exists (fun _ result -> result = DepsFreshness.RecoveredOk)
                        )
                    then
                        discoveryPasses <- 2

            let depsGate = ctx.DepsGate |> Option.map (DepsFreshness.withPreflight preflighted)

            // A fingerprint hit skips OUR discovery, not a concurrent writer's. Capture
            // membership, dependency tiers and options together once no writer is
            // between clear and completion; every publication below is refused if a
            // later attempt replaced this model.
            let! capturedModel, registeredProjects, registeredFiles, scanTiers, projectAssemblies, capturedSnapshot =
                ctx.Discovery.Capture(fun epoch ->
                    let tiers =
                        graph.GetParallelTiers()
                        |> List.map (
                            List.map (fun project ->
                                project,
                                graph.GetSourceFiles(project) |> List.map AbsFilePath.value,
                                pipeline.GetProjectOptions(AbsProjectPath.value project),
                                graph.GetReferences project)
                        )

                    epoch,
                    pipeline.GetRegisteredProjects(),
                    pipeline.GetAllRegisteredFiles() |> List.map AbsFilePath.value,
                    tiers,
                    tiers
                    |> List.concat
                    |> List.collect (fun (project, _, options, _) ->
                        Option.toList (graph.GetCanonicalDllPath project)
                        @ (options |> Option.bind compiledAssembly |> Option.toList)),
                    // ADR-046: the session's snapshot this scan checks against. A result
                    // that read bytes a later cohort replaced is refused at publication.
                    ctx.Snapshots.Current.Epoch)

            let modelGeneration = modelGenerationOf capturedModel

            let publishCurrent write =
                ctx.Discovery.WithCurrent(capturedModel, write)

            // PRUNE VANISHED PATHS BEFORE SCANNING.
            //
            // A file that is no longer on disk cannot be analyzed, and analyzing it
            // anyway produces a finding about nothing: "symbol analysis failed —
            // Parse errors" for a path that cannot be opened. That finding is keyed
            // to the dead path, so nothing later clears it and the gate stays red
            // until the daemon is stopped — the one command the docs tell you not to
            // run. Renames are routine here (the compiler is the migration
            // checklist), so this taxed exactly the refactoring the codebase asks for.
            //
            // The removed-file clearing above does NOT cover this on its own: it is
            // gated on the fsproj fingerprint changing, so a rename that leaves every
            // `.fsproj` byte-identical — a glob-matched file — never reaches it.
            // Checking existence here is the backstop that does not depend on how the
            // rename happened to touch the project files.
            // The moment this scan starts reading the tree for its checks, taken
            // BEFORE the existence probe and every source read. Kept only when the
            // project files still match the fingerprint the model was captured under:
            // discovery read them before this moment, so a changed fingerprint means a
            // request admitted in between is NOT answered by this scan.
            let readStartedAt = Diagnostics.Stopwatch.GetTimestamp()

            readFrom <-
                if fingerprintFsprojFiles ctx.RepoRoot ctx.ExcludePatterns = lastFingerprint then
                    Some readStartedAt
                else
                    None

            let files, vanished = partitionVanished System.IO.File.Exists registeredFiles

            if not vanished.IsEmpty then
                // Clear first, THEN scan: a finding left behind here outlives the
                // scan that would have replaced it, because nothing will check that
                // path again.
                host.ClearFilesEverywhere vanished

                Logging.info
                    "scan"
                    $"Dropped %d{vanished.Length} registered file(s) that no longer exist (renamed or deleted) and cleared their findings"

            let total = files.Length
            Logging.info "scan" $"%d{registeredProjects.Length} projects, %d{total} files registered"
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let scanStartedAt = System.DateTime.UtcNow

            // Every progress publish below carries the scan's cache baseline and keeps the
            // start the scan was admitted at (see `scanProgress`).
            let scanning =
                { state with
                    ScanState = scanProgress state.ScanState total 0 scanStartedAt
                    CacheAtScanStart = cacheTallyAtScanStart.Value }

            live.Publish scanning

            let dispatchedFiles = ResizeArray<AbsFilePath>()
            // Files whose check never returned Some, even after the bounded
            // scan-retry budget (the silent-truncation race: a scan-side check
            // cancelled by processBatch's same-file re-check, or a hard failure).
            // Surfaced in the scan-complete state and log so a truncated scan can
            // never read as clean. See `runDependentChecks`.
            let mutable uncheckedCount = 0
            // Extra retry rounds beyond each tier's first pass, summed. The direct
            // measure of the cold-scan cancellation amplification the retry budget
            // bounds; recorded in the per-scan metrics below.
            let mutable retryRounds = 0
            // Files that produced a result and were emitted, hoisted out of the
            // `if` so the metrics record can read it on an empty scan too.
            let mutable checkedTotal = 0
            // Files the scan never attempted, and the subset of those dropped because
            // the deps-freshness gate refused their project. Hoisted for the same
            // reason, and recorded because a scan that silently covered a third of the
            // tree was otherwise indistinguishable in the ledger from a complete one.
            let mutable skippedTotal = 0
            let mutable depsGatedTotal = 0
            // Cohort files that reached no tier at all. The incremental path
            // reconciles this category (`uncovered`, ~line 1406); the scan path does
            // not dispatch them, so without this they were invisible in every count.
            let mutable uncoveredTotal = 0

            if not files.IsEmpty then
                // Run preprocessors (e.g., formatter) before dispatching. A scan JUDGES: what it has
                // to rewrite fails the pass, because `check` grades the tree a scan leaves behind
                // (AUTOMATION-1680).
                let modified = host.JudgePreprocessors(files).Modified

                if modified.Length > 0 then
                    Logging.info "scan" $"Preprocessors modified %d{modified.Length} files (watcher may re-trigger)"

                // Before the build subscribers see the sources: a shutdown that killed a
                // build may have left an output newer than its sources, and a timestamp
                // up-to-date check would trust it (`Interruption`).
                Interruption.tryRead ctx.RepoRoot
                |> Option.iter (fun interrupted ->
                    let datedBack = Interruption.repair ctx.RepoRoot interrupted projectAssemblies

                    Logging.warn
                        "scan"
                        $"marked %d{datedBack.Length} assembly file(s) the interrupted shutdown may have left incomplete as out of date, so the next build replaces them: %s{Interruption.describe interrupted}")

                publishCurrent (fun () ->
                    // Without a build plugin nothing makes a batch's checks void, and an edit is
                    // answered sooner by its own batch.
                    if host.RegisteredSubscriptions().ContainsKey "build" then
                        ctx.Intake.Open(fst capturedModel, files |> List.map AbsFilePath.create |> Set.ofList)

                    host.EmitFileChangedFor(consumers, SourceChanged files))

                // The build this set off rewrites the outputs the checks read (`buildAtRest`).
                if host.WorkSnapshot.IsPluginBusy "build" then
                    let waited = System.Diagnostics.Stopwatch.StartNew()
                    Logging.info "scan" "waiting for the build before checking"
                    do! buildAtRest host ct
                    Logging.info "scan" $"waited %.1f{waited.Elapsed.TotalSeconds}s for the build"

                // After the preprocessors' rewrites and the build, before any check: one
                // upstream fingerprint table per project for the whole scan.
                pipeline.BeginGeneration()

                // After the build settled, before any check: the reference bytes the
                // checks below type against.
                referenceHashes <-
                    scanTiers
                    |> List.collect (List.choose (fun (_, _, options, _) -> options))
                    |> TreeStamp.inRepoReferences ctx.RepoRoot
                    |> List.toArray
                    |> Array.Parallel.map (fun path -> path, TreeStamp.readBytesHash path)
                    |> Map.ofArray

                // By file: one an edit reached after its check is checked again.
                let completed = System.Collections.Generic.HashSet<AbsFilePath>()
                let dispatched = System.Collections.Generic.HashSet<AbsFilePath>()

                let mutable skippedCount = 0
                let mutable depsGatedCount = 0

                let filesToCheckSet = Set.ofList files
                // Every cohort file a tier claimed, whether it was then dispatched or
                // refused by the deps gate. What remains is the uncovered set.
                let tierCovered = System.Collections.Generic.HashSet<string>()
                // Scan-scoped, where `tierThunks` below is per-tier. See `freshForTier`.
                let mutable claimedInScan: Set<AbsFilePath> = Set.empty

                // Check each project once the projects it references have been checked
                // (ADR-056). Tiers no longer bar the way: a project waits for its own
                // references, never for an unrelated project of the tier before it.
                let tiers = scanTiers

                // Bounded retry budget for cancelled/aborted/failed scan checks.
                // The common case (a single processBatch race per file) converges
                // in one retry; the budget caps work for files under continuous
                // concurrent edit, which are then honestly reported as unchecked.
                let scanRetryBudget = 3

                // Each project's tier, so a project waits only for references in an
                // earlier tier. A reference cycle shares one final tier, so no edge runs
                // inside it.
                let tierOf =
                    tiers
                    |> List.mapi (fun index tier -> tier |> List.map (fun (proj, _, _, _) -> proj, index))
                    |> List.concat
                    |> Map.ofList

                // Each checkable file's check thunk, honouring the deps-freshness gate and
                // per-project options. A thunk is re-runnable (an Async description), so a
                // retry round can re-invoke it on a cancelled result. Every file is claimed,
                // and published, by one project at most (`claimForScan`); another project
                // compiling it checks it for its own record only.
                let thunks =
                    System.Collections.Generic.Dictionary<AbsProjectPath * AbsFilePath, Async<ScanCheck option>>()

                let afterBuild (check: Async<FileCheckResult option>) =
                    async {
                        // An edit during the scan sets off another build.
                        do! buildAtRest host ct
                        return! check
                    }

                let published (file: AbsFilePath) (check: Async<FileCheckResult option>) =
                    // Asked again after `Starting`: an edit left just before it has already
                    // given the build work, and would otherwise be checked beside that build.
                    let rec atRest () =
                        async {
                            do! buildAtRest host ct
                            ctx.Intake.Starting file

                            if host.WorkSnapshot.IsPluginBusy "build" then
                                return! atRest ()
                            else
                                let! result = check
                                return result |> Option.map ScanCheck.Published
                        }

                    atRest ()

                // Each dispatched file with its project, declared to the pipeline before any
                // check starts: a file whose record misses only for want of an earlier file's
                // signature waits for that file's check (`CheckPipeline.ExpectChecks`).
                let expected = ResizeArray<AbsFilePath * string>()

                // Decided for every project before any check starts, in tier order, so the
                // first project to claim a file is still the most upstream one.
                let work =
                    [ for tier in tiers do
                          for proj, projectFiles, projectOptions, references in tier do
                              let projPath = AbsProjectPath.value proj
                              let projFiles = projectFiles |> List.filter filesToCheckSet.Contains
                              skippedCount <- skippedCount + (projectFiles.Length - projFiles.Length)

                              for claimed in projFiles do
                                  tierCovered.Add claimed |> ignore

                              let after =
                                  references
                                  |> List.filter (fun reference ->
                                      match Map.tryFind reference tierOf with
                                      | Some tier -> tier < tierOf[proj]
                                      | None -> false)

                              // Deps-freshness gate — see `applyDepsGate`.
                              if applyDepsGate depsGate host projPath then
                                  // The build this scan waited on, or the deps gate just now,
                                  // may have restored the project after its options were
                                  // captured. Re-capturing re-discovers it first.
                                  if not (restoredSinceDiscovery ctx.ContentTracker [ projPath ]).IsEmpty then
                                      Logging.info
                                          "scan"
                                          $"A restore changed the package graph after the model was loaded%s{describeChangedProjects ctx.RepoRoot [ projPath ]}; its options are stale"

                                      raise (ModelSupersededException(fst capturedModel))

                                  // Claimed only where the file is actually dispatched, so a
                                  // file whose project the deps gate refuses stays available
                                  // to a later project that passes it.
                                  let claim = projFiles |> List.map AbsFilePath.create |> claimForScan claimedInScan

                                  claimedInScan <- claim.Claimed

                                  for absFile in claim.Published do
                                      thunks[(proj, absFile)] <-
                                          match projectOptions with
                                          | Some options ->
                                              expected.Add((absFile, options.ProjectFileName))

                                              pipeline.CheckFileWithOptions(absFile, options, ct) |> published absFile
                                          | None -> pipeline.CheckFile(absFile, ct) |> published absFile

                                  // A file another project claimed, checked here for this
                                  // project's record only: never published, retried or
                                  // counted unchecked. A miss costs a later check, not a verdict.
                                  match projectOptions with
                                  | Some options ->
                                      for absFile in claim.RecordOnly do
                                          expected.Add((absFile, options.ProjectFileName))

                                          thunks[(proj, absFile)] <-
                                              async {
                                                  let! _ =
                                                      pipeline.CheckFileWithOptions(absFile, options, ct) |> afterBuild

                                                  return Some ScanCheck.RecordOnly
                                              }
                                  | None -> ()

                                  { Key = proj
                                    After = after
                                    Files =
                                      projFiles
                                      |> List.map AbsFilePath.create
                                      |> List.distinct
                                      |> List.filter (fun file -> thunks.ContainsKey((proj, file))) }
                              else
                                  skippedCount <- skippedCount + projFiles.Length
                                  depsGatedCount <- depsGatedCount + projFiles.Length

                                  // Nothing to check, but its dependents still wait for it
                                  // to be decided, as they waited for its tier.
                                  { Key = proj
                                    After = after
                                    Files = [] } ]

                // Called concurrently by the tier's checks: every write below is
                // inside `publishCurrent`, which holds the discovery state lock. It
                // first waits for a place among the live results (ADR-054), outside
                // that lock, so a scan whose plugins have fallen behind waits for them
                // instead of piling its results into their mailboxes. A replayed result
                // holds no FCS objects, so it takes no place and never waits (`HoldFor`).
                let emitChecked (checkResult: FileCheckResult) =
                    let sourceHash = ContentHash.ofText checkResult.Source
                    ctx.BeforeScanPublication.Value checkResult

                    host.LiveResults.HoldFor(
                        checkResult,
                        fun place ->
                            publishCurrent (fun () ->
                                let checkResult =
                                    { checkResult with
                                        ModelGeneration = modelGeneration }

                                // ADR-046: a cohort at a later epoch changed this file, and this
                                // check read bytes the snapshot no longer holds. The cohort
                                // publishes the current answer; this one is old work finishing
                                // after new work: counted, not published. Until the cohort has
                                // published, the file is unchecked and this scan asks again.
                                if
                                    ctx.Snapshots.Accepts(
                                        capturedSnapshot,
                                        AbsFilePath.value checkResult.File,
                                        sourceHash,
                                        checkResult.Upstream
                                    )
                                then
                                    if dispatched.Add checkResult.File then
                                        dispatchedFiles.Add(checkResult.File)

                                    ctx.Intake.Answered checkResult.File
                                    checkedSources[AbsFilePath.value checkResult.File] <- sourceHash
                                    host.EmitFileCheckedFor(consumers, checkResult, place)
                                    reportFcsDiagnostics ctx.FcsSuppressedCodes host checkResult

                                completed.Add checkResult.File |> ignore

                                live.Publish
                                    { scanning with
                                        ScanState =
                                            scanProgress
                                                scanning.ScanState
                                                total
                                                completed.Count
                                                System.DateTime.UtcNow }

                                match checkResult.CheckResults with
                                | FullCheck _
                                | Replayed _ when host.IsFileChecked checkResult.File -> Publication.Settled
                                | FullCheck _
                                | Replayed _
                                | ParseOnly _ -> Publication.StillUnchecked)
                    )

                let mutable uncheckedFiles: Set<AbsFilePath> = Set.empty

                let run (work: DependentWork<AbsProjectPath> list) =
                    async {
                        let files = work |> Seq.collect _.Files |> Set.ofSeq

                        expected
                        |> Seq.filter (fun (file, _) -> files.Contains file)
                        |> List.ofSeq
                        |> pipeline.ExpectChecks

                        let! outcome =
                            async {
                                try
                                    return!
                                        runDependentChecks
                                            scanRetryBudget
                                            ctx.Pipeline.CheckConcurrencyBound
                                            (fun proj f -> thunks[(proj, f)])
                                            (fun check ->
                                                async {
                                                    let! publication =
                                                        match check with
                                                        | ScanCheck.Published result -> emitChecked result
                                                        | ScanCheck.RecordOnly -> async.Return Publication.Settled

                                                    host.NoteScanProgress()
                                                    live.NoteProgress()
                                                    return publication
                                                })
                                            work
                                        |> CheckCaller.withinBulk "scan"
                                finally
                                    pipeline.EndExpectedChecks()
                            }

                        let missed =
                            match outcome with
                            | ScanCheckOutcome.AllChecked _ -> Set.empty
                            | ScanCheckOutcome.BudgetExhausted(unchecked, rounds, budget) ->
                                // Say it once, explicitly, naming the bound
                                // that was reached. The alternative this replaces was adding
                                // a number to a total and moving on, which is how repeated
                                // self-cancellation stayed invisible for a whole gate run.
                                let named =
                                    unchecked |> List.truncate 5 |> List.map AbsFilePath.value |> String.concat ", "

                                Logging.warn
                                    "scan"
                                    $"Retry budget exhausted after %d{rounds} extra round(s) of %d{budget}: %d{unchecked.Length} file(s) still unchecked (%s{named})"

                                Set.ofList unchecked

                        uncheckedFiles <- Set.union (Set.difference uncheckedFiles files) missed
                        retryRounds <- retryRounds + ScanCheckOutcome.extraRounds outcome
                    }

                do! run work

                // The edits change batches left to this scan (`ScanIntake`): a file whose check
                // had started before the edit is checked again, once the edit's build is done.
                let mutable closing = ScanIntake.Closing.MoreToCheck

                while closing.IsMoreToCheck do
                    let toCheck = ctx.Intake.TakeToCheck()

                    if not toCheck.IsEmpty then
                        Logging.info
                            "scan"
                            $"checking %d{toCheck.Count} file(s) again: edited, or reached by an edit, since their check started"

                        do! buildAtRest host ct
                        pipeline.BeginGeneration()

                        do!
                            work
                            |> List.map (fun node ->
                                { node with
                                    Files = node.Files |> List.filter toCheck.Contains })
                            |> run

                    // Before the edits' seal, as before every seal.
                    pipeline.SettleApiIndex()
                    persistCheckRecords pipeline

                    // The close and the edits' seal are one publication, so no batch can
                    // leave a file in between. The seal is a change cohort's own, before
                    // the scan's: a subscriber tells an edit from the tree the scan found.
                    closing <-
                        publishCurrent (fun () ->
                            let closing = ctx.Intake.TryClose()

                            match closing with
                            | ScanIntake.Closing.Closed settled when not settled.Answered.IsEmpty ->
                                emitChangeSeal
                                    ctx
                                    modelGeneration
                                    (settled.Edits |> List.map _.SeenAt |> List.min)
                                    (settled.Edits |> List.map _.LeftAt |> List.min)
                                    (settled.Edits |> List.collect _.Changes)
                                    None
                                    (Set.toList settled.Answered)
                            | ScanIntake.Closing.Closed _
                            | ScanIntake.Closing.MoreToCheck -> ()

                            closing)

                    match closing with
                    | ScanIntake.Closing.Closed settled -> giveBack settled.GivenBack
                    | ScanIntake.Closing.MoreToCheck -> ()

                // Counted as the verdict counts (`liveCoverage`): a file a change batch has
                // checked since is checked.
                uncheckedCount <- uncheckedFiles |> Set.filter (host.IsFileChecked >> not) |> Set.count

                // Keep the existing "Checked N files (T tiers), skipped M" prefix
                // intact (external tooling greps it); append the unchecked count so
                // a truncated scan is never silently green in the log either.
                Logging.info
                    "scan"
                    $"Checked %d{dispatched.Count} files (%d{tiers.Length} tiers), skipped %d{skippedCount}, unchecked %d{uncheckedCount}"

                // What the scan cost the checker: a peak at the bound with builds near
                // the project count is the healthy shape; builds near the file count
                // mean snapshots stopped being shared.
                Logging.info
                    "scan"
                    $"Check concurrency peak %d{pipeline.CheckConcurrencyPeak} of %d{pipeline.CheckConcurrencyBound}; project snapshots built so far: %d{pipeline.SnapshotBuilds}"

                uncoveredTotal <- files |> List.filter (tierCovered.Contains >> not) |> List.length

                if uncoveredTotal > 0 then
                    // Named rather than folded into a total: these files belong to no
                    // project the scan walked, so no retry round and no gate decision
                    // will ever account for them.
                    Logging.warn
                        "scan"
                        $"%d{uncoveredTotal} registered file(s) belonged to no project in this scan's tiers and were never dispatched"

                checkedTotal <- dispatched.Count
                // The cohort files the scan did not attempt. `skippedCount` also
                // counts project files OUTSIDE the cohort, which is right for its log
                // line and wrong for coverage arithmetic, so the metric is built from
                // the two cohort reasons instead.
                depsGatedTotal <- depsGatedCount
                skippedTotal <- depsGatedCount + uncoveredTotal

            sw.Stop()
            let finalScanState = ScanComplete(sw.Elapsed)

            scanPhase.Complete(
                Some
                    $"%s{ScanActivity.ScanKind.describe (scanKindFor state)} scan: checked %d{checkedTotal} of %d{total} registered file(s), unchecked %d{uncheckedCount}"
            )

            let newGeneration = state.Generation + 1L

            // Emit BatchChecked before the scan returns: the generation is signalled
            // only after the supervisor publishes this scan's completed state, so
            // WaitForScanGeneration callers (IPC) can assume BatchChecked has already
            // been dispatched by the time `fshw scan --wait` returns. Empty cohorts (no
            // registered files) skip — there's nothing to "flush and decide" against.
            // The seal is guarded even when there is nothing to seal: a scan whose model
            // was replaced must not complete as though it had checked that model.
            //
            // An EMPTY cohort is sealed too. The seal is the scan's answer about the whole
            // model — "every checkable file of this generation has been dealt with" — and a
            // model with no checkable files has that answer just as much as one with 2,000.
            // Without it an analysis-only repository earns no receipt and can never be
            // green, and a plugin waiting for the cohort waits forever.
            pipeline.SettleApiIndex()
            persistCheckRecords pipeline

            publishCurrent (fun () ->
                host.EmitBatchCheckedFor(
                    consumers,
                    { Trigger = BootScan
                      Files = dispatchedFiles |> List.ofSeq
                      Generation = newGeneration
                      ModelGeneration = modelGeneration
                      Retained = None
                      StartedAt = scanStartedAt
                      CompletedAt = System.DateTime.UtcNow }
                ))

            // One measurement record per completed scan generation,
            // appended to `.fshw/scan-metrics.jsonl`. A later run reads the same file
            // and compares; `ScanMetrics.fitRetention` turns the RSS series into a
            // slope. A write failure is logged, never fatal.
            let reading =
                ScanMetrics.readResources (
                    ctx.Seams.MayForceGc
                    && ScanMetrics.forceGcEnabled Environment.GetEnvironmentVariable
                )

            let directSpawns, helperSpawns = ProcessHelper.spawnCounts ()
            let bootstraps = pipeline.FcsBootstraps

            let cacheScan =
                CheckCacheTally.CacheTally.since cacheTallyAtScanStart.Value pipeline.CacheTally

            if
                cacheScan.Hits
                + CheckCacheTally.CacheTally.misses cacheScan
                + cacheScan.Replayed > 0L
            then
                Logging.info "cache" (CheckCacheTally.describeCacheTally cacheScan)

            // Why this scan's check records and plugin task-cache entries missed, one line
            // per project or plugin (AUTOMATION-1607). A plugin's lookups can trail the
            // scan, so its tally is what missed since the last summary.
            logMissSummary
                "check records"
                (CheckCacheTally.MissTally.since recordMissesAtScanStart.Value pipeline.RecordMisses)

            logMissSummary "task cache" (host.DrainTaskCacheMisses())

            let sample: ScanMetrics.ScanSample =
                { Generation = newGeneration
                  Kind = ScanActivity.ScanKind.describe (scanKindFor state)
                  DurationMs = sw.Elapsed.TotalMilliseconds
                  FilesRegistered = total
                  FilesChecked = checkedTotal
                  FilesUnchecked = uncheckedCount
                  FilesSkipped = skippedTotal
                  FilesDepsGated = depsGatedTotal
                  FilesUncovered = uncoveredTotal
                  CheckStarts = pipeline.CheckStarts - checkStartsAtScanStart.Value
                  CacheHits = cacheScan.Hits
                  CacheMisses = CheckCacheTally.CacheTally.misses cacheScan
                  CacheReplays = cacheScan.Replayed
                  CheckCache =
                    ScanMetrics.CheckCacheRecord.ofScan
                        (if pipeline.HasCheckCache then
                             ScanMetrics.ScanCache.On pipeline.ReferencesKey
                         else
                             ScanMetrics.ScanCache.Off)
                        cacheScan
                  RetryRounds = retryRounds
                  RssBytes = reading.RssBytes
                  ManagedBytes = reading.ManagedBytes
                  ForcedGc = reading.ForcedGc
                  Gen2Collections = reading.Gen2Collections
                  DirectSpawns = directSpawns
                  HelperSpawns = helperSpawns
                  FcsBootstrapStarts = bootstraps.Started
                  FcsBootstrapProjects = bootstraps.Projects
                  Scope = ctx.Seams.ResourceScope
                  SampledAt = System.DateTime.UtcNow }

            match ScanMetrics.tryAppend (ScanMetrics.recordPath ctx.RepoRoot) sample with
            | Ok() -> ()
            | Result.Error message -> Logging.debug "scan" $"scan-metrics append failed: %s{message}"

            // The scan as a run record (AUTOMATION-2043): the cold start a check waits on
            // is a run like any other in `.fshw/runs.jsonl`.
            let scanEnded = System.DateTime.UtcNow

            let scanRecord =
                RunRecords.scanRun
                    (System.Guid.NewGuid().ToString("N"))
                    ctx.RepoRoot
                    System.Environment.MachineName
                    (match scanKindFor state with
                     | ScanActivity.ScanKind.Cold -> RunRecords.ScanTrigger.Cold ctx.StartCause.Value
                     | ScanActivity.ScanKind.Forced -> RunRecords.ScanTrigger.Forced)
                    (scanEnded - sw.Elapsed)
                    scanEnded
                    uncheckedCount
                    skippedTotal

            match
                RunRecords.tryAppend (RunRecords.recordPath ctx.RepoRoot) (RunRecords.RunRecord.Finished scanRecord)
            with
            | Ok() -> ()
            | Result.Error message -> Logging.debug "scan" $"run record append failed: %s{message}"

            return
                { ScanState = finalScanState
                  Generation = newGeneration
                  LastFingerprint = lastFingerprint
                  CacheAtScanStart = cacheTallyAtScanStart.Value
                  LastScan =
                    match readFrom with
                    | Some started when uncheckedCount = 0 ->
                        Some
                            { ReadFrom = started
                              CompletedAt = Diagnostics.Stopwatch.GetTimestamp()
                              State = finalScanState
                              Stamp =
                                if skippedTotal = 0 then
                                    Some
                                        { ModelEpoch = fst capturedModel
                                          Sources = checkedSources |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq
                                          References = referenceHashes }
                                else
                                    None }
                    | _ -> None }
        }

    // A rediscovery that lands mid-scan is a NORMAL event — on a cold `check` the
    // run's own beforeRun build is usually what causes it — and `WithCurrent` is
    // right to refuse the stale publication. What it must not do is end the
    // caller's scan: the recovery is to capture the model that replaced this one
    // and scan it, which is the same shape `processBatch` gives a change cohort.
    // Every attempt publishes only under the epoch it captured, so the refusal's
    // guarantee is untouched: no results about a superseded model ever escape.
    let rec completeCurrent attempt =
        async {
            ct.ThrowIfCancellationRequested()

            try
                return! scanAttempt
            with :? ModelSupersededException when attempt < scanAttemptLimit ->
                Logging.info
                    "scan"
                    $"Project model replaced mid-scan; re-capturing and scanning it (attempt %d{attempt + 1} of %d{scanAttemptLimit})"

                return! completeCurrent (attempt + 1)
        }

    let scanBody =
        async {
            checkStartsAtScanStart.Value <- ctx.Pipeline.CheckStarts
            cacheTallyAtScanStart.Value <- ctx.Pipeline.CacheTally
            recordMissesAtScanStart.Value <- ctx.Pipeline.RecordMisses

            try
                try
                    return! completeCurrent 1
                with :? ModelSupersededException ->
                    return raise (ModelKeptChangingDuringScanException scanAttemptLimit)
            finally
                // A scan that failed or was cancelled answers for no edit left to it.
                giveBack (ctx.Intake.Abandon().GivenBack)
        }

    // Hold an activity lease for the WHOLE scan, released by
    // `withLease`'s finally on completion, exception, and cancellation alike.
    // Everything in `scanBody` (re-discovery, preprocessors, build settlement,
    // the FCS tiers, verdict signalling) runs inside it — every attempt of it, so
    // a scan recovering from a superseded model is not mistaken for idleness
    // between attempts by the idle-exit scheduler or the heartbeat.
    ScanActivity.withLease scanLeases (scanKindFor state) scanBody

/// Functions for creating and managing daemons.
module Daemon =
    let private sourceDebounceMs = 500
    let private projectDebounceMs = 200

    /// Whether the daemon keeps observing the repository after its first scan.
    /// Decided by the command that constructs the host, so a one-shot run cannot
    /// reach watcher construction by accident: a `--run-once`
    /// check used to inherit the persistent daemon's FSEvents startup and fail
    /// there, in a stream it would never have read from.
    [<RequireQualifiedAccess>]
    type RunMode =
        /// Persistent daemon: a `FileWatcher` (native events, or the polling
        /// fallback) feeds edits into the change-batch supervisor for the daemon's lifetime.
        | Watching
        /// One shot (`--run-once`): a single scan settles the verdict and the host
        /// is disposed. No native FSEvents stream, `FileSystemWatcher`, or polling
        /// thread is ever constructed — `ExtraWatchPatterns` and
        /// `FsEventsLatencySeconds` are watcher inputs and have nothing to act on.
        | OneShot

    /// Constructs the repository watcher for a `Watching` daemon. The arguments
    /// are `FileWatcher.create`'s; the seam exists so a test can prove a
    /// `OneShot` host never calls it.
    type WatcherFactory = DaemonHosting.WatcherFactory

    /// The TransparentCompiler cache size factor when `.fshw.json` sets none: FCS's
    /// own default (its internal `TransparentCompiler.CacheSizes.Default` is `Create 100`).
    ///
    /// The factor scales ENTRY counts, not bytes. At 100 the checker keeps roughly
    /// 5,000 parse results, and 100 strong plus 200 weak full check results. A smaller
    /// factor holds less and re-typechecks more, so it trades memory for CPU.
    /// FsAutoComplete runs at 10. The per-file type-check intermediates are the
    /// exception: every current one is kept whatever the factor, because releasing
    /// some of a project's and keeping others is not a trade but a wrong answer. See
    /// `checkerCacheSizes`.
    [<Literal>]
    let DefaultCheckerCacheSizeFactor = 100

    /// Options controlling daemon construction. Callers use `DaemonOptions.defaults`
    /// and modify only what they need.
    [<NoComparison; NoEquality>]
    type DaemonOptions =
        {
            /// `Watching` (the default) for a persistent daemon; `OneShot` for a
            /// `--run-once` host, which then constructs no file watcher at all.
            RunMode: RunMode
            /// The check-result cache, and what the startup log says about it.
            CheckCache: FsHotWatch.InMemoryCheckCache.CheckCacheSetup
            /// FCS diagnostic codes to suppress globally. `None` means no
            /// daemon-level suppression — projects opt in via `<NoWarn>` in
            /// their fsproj or `#nowarn "code"` in source.
            FcsSuppressedCodes: int list option
            /// `PathFilter.isExcludedPath` patterns applied during project discovery.
            ExcludePatterns: string list
            /// Extra file patterns from FileCommandPlugin configs that the watcher
            /// should monitor beyond the default F# source/project set.
            ExtraWatchPatterns: FilePattern list
            /// macOS FSEvents coalescing window in seconds, passed through to
            /// `MacFsEvents.createExcluding`. Resolved by the caller from the
            /// `fsEventsLatencyMs` config key (`float ms / 1000.0`). Default 0.25
            /// (250 ms). Ignored on non-macOS. See `DaemonConfiguration`.
            FsEventsLatencySeconds: float
            /// Resolved idle-exit threshold in minutes. `Some n` arms a 30s timer
            /// that gracefully shuts the daemon down after `n` minutes of
            /// idleness (no events, no running work); the next `fshw` command
            /// auto-restarts. `None` (the default) disables it — no timer is
            /// created. Resolution from the `idleExitMin` config + repo path is
            /// done by the caller (`IdleExit.resolveThreshold`).
            IdleExitMin: IdleExit.IdleWindow option
            /// Where `IdleExitMin` came from (`IdleExit.resolveIdleExit`): named on the
            /// `[idle-exit] enabled:` line, and an `Environment` source that disables
            /// idle-exit logs that it did.
            IdleExitSource: IdleExit.ThresholdSource
            /// Resolved memory-pressure idle floor (minutes). When idle-exit is
            /// eligible (`IdleExitMin = Some n`) AND the machine is under memory
            /// pressure, the effective idle window is shortened to `min(n,
            /// PressureIdleFloorMin)` so a tight machine sheds idle daemons fast.
            /// `None` disables pressure-shortening (the full window is always
            /// used). Pressure NEVER makes a non-eligible daemon (`IdleExitMin =
            /// None`, e.g. the default workspace) eligible. Resolution from the
            /// `pressureIdleFloorMin` config is done by the caller
            /// (`IdleExit.resolvePressureFloor`).
            PressureIdleFloorMin: IdleExit.PositiveMinutes option
            /// How often a running daemon checks that its root still exists; it shuts
            /// down once it does not (`VanishedRoot`).
            VanishedRootCheckEvery: TimeSpan
            /// When the wedge monitor calls a Running plugin wedged and stops the daemon, and
            /// how often it looks. `PluginWedge.ambientTiming ()` by default, so
            /// `FSHW_PLUGIN_WEDGE_SEC` sets the bound.
            WedgeMonitor: PluginWedge.MonitorTiming
            /// TransparentCompiler cache size factor, from the `checker.cacheSizeFactor`
            /// config key. See `DefaultCheckerCacheSizeFactor`.
            CheckerCacheSizeFactor: int
            /// `DaemonHosting.standalone ()` (the default) for a per-worktree daemon;
            /// `DaemonHosting.hostedBy` for a session of a repository host.
            Hosting: DaemonHosting.Hosting
            /// Given the repository root, what restores one project whose
            /// `obj/project.assets.json` is missing or stale before it is checked.
            /// `DepsFreshness.productionRestoreRunner` (the default) runs `dotnet restore`.
            Restore: string -> DepsFreshness.RestoreRunner
            /// How many `FileChecked` results this daemon's plugins may hold at once
            /// (ADR-054). A check whose result would exceed it waits to publish.
            /// `LiveResults.DefaultBound` by default; `FSHW_LIVE_RESULTS` overrides it.
            LiveResultBound: int
            /// How many checks a per-worktree daemon admits at once, from `.fshw.json`'s
            /// `checker.maxConcurrentChecks`; one per processor by default. A repository
            /// host's sessions share the host's bound instead (`DaemonHosting`).
            MaxConcurrentChecks: WorkScheduler.CheckConcurrency
            /// The managed heap, in bytes, above which a per-worktree daemon pauses its
            /// checks and releases what its checker keeps (`CheckMemory`, FSHW-158). `None`, the
            /// default, never does; the CLI sets it. A repository host's sessions have none:
            /// one session's release would drop what its siblings' running checks use.
            CheckMemoryBound: int64 option
            /// Whether checks are filed as `check` records and answered from them across
            /// restarts (ADR-059 §17, AUTOMATION-1361). OFF by default: `"checkRecords": true`.
            CheckRecords: bool
            /// Whether each evaluation of the projects' options is filed, and replayed by a
            /// restart whose every input is byte-identical, instead of evaluating again
            /// (ADR-059 §18, AUTOMATION-1372). OFF by default: `"optionsRecords": true`.
            OptionsRecords: bool
            /// Whether options records are also filed through the checkout-root token, and each
            /// evaluation compared with what such a record would have replayed (AUTOMATION-1602 (b)).
            /// OFF by default; `Shadow` never serves a replay. Only with `OptionsRecords`.
            OptionsPortable: OptionsPortable.Mode
            /// What a `Watching` daemon does with the changes a VCS operation rewrote: check them at
            /// once (`CheckUnasked`, the default) or hold them until a client asks (`WaitForClient`).
            /// `.fshw.json` `afterVcsOperation` (`VcsQuiet`, AUTOMATION-1705).
            AfterVcsOperation: VcsQuiet.AfterVcsOperation
            /// How a `Watching` daemon reads its checkout's VCS position between change batches, so
            /// a batch a VCS operation caused is held until a client asks (`VcsQuiet`,
            /// AUTOMATION-1705). Given the repository root. A seam: tests move the position by hand.
            VcsProbe: string -> VcsPosition.Probe
            /// Arms the deadline of each scan and change batch: calls the function once the time
            /// has passed, unless disposed first. A seam: tests move the time by hand.
            ScheduleDeadline: TimeSpan -> (unit -> unit) -> IDisposable
        }

    module DaemonOptions =
        let defaults: DaemonOptions =
            { RunMode = RunMode.Watching
              CheckCache = FsHotWatch.InMemoryCheckCache.CheckCacheSetup.Off
              FcsSuppressedCodes = None
              ExcludePatterns = []
              ExtraWatchPatterns = []
              FsEventsLatencySeconds = 0.25
              IdleExitMin = None
              IdleExitSource = IdleExit.ThresholdSource.Auto
              PressureIdleFloorMin = None
              VanishedRootCheckEvery = VanishedRoot.DefaultCheckEvery
              WedgeMonitor = PluginWedge.ambientTiming ()
              CheckerCacheSizeFactor = DefaultCheckerCacheSizeFactor
              Hosting = DaemonHosting.standalone ()
              Restore = DepsFreshness.productionRestoreRunner
              LiveResultBound = LiveResults.DefaultBound
              MaxConcurrentChecks = WorkScheduler.CheckConcurrency.processorCount
              CheckMemoryBound = None
              CheckRecords = false
              OptionsRecords = false
              OptionsPortable = OptionsPortable.Mode.Off
              AfterVcsOperation = VcsQuiet.AfterVcsOperation.CheckUnasked
              VcsProbe = VcsPosition.probeFor
              ScheduleDeadline = AsyncRuntime.pool.Schedule }

    /// Resolve the configured FCS-suppression option to the runtime `Set<int>`.
    /// `None` resolves to `Set.empty` — fshw deliberately ships no built-in
    /// suppressions. Projects that need to silence a code declare it via
    /// `<NoWarn>` in the fsproj or `#nowarn "code"` in source.
    let resolveFcsSuppressedCodes (configured: int list option) : Set<int> =
        configured |> Option.defaultValue [] |> Set.ofList

    /// What a full rediscovery drops from the checker: every project it is handed moves
    /// to a new generation (`ProjectSnapshots.invalidate`), so the checks after it
    /// type-check them again under new cache keys while the checks already under way
    /// finish against the entries they started with. Nothing is removed from the
    /// checker's caches — `InvalidateAll` and
    /// `ClearLanguageServiceRootCachesAndCollectAndFinalizeAllTransients` both replace
    /// them under the running checks. The previous generation's entries are demoted to
    /// weak references as the new generation recomputes them, and released by the next
    /// collection (see `ProjectSnapshots.invalidate`). A hosted session is
    /// handed only its own projects, so its siblings' entries stay warm.
    let internal dropForRediscovery (checker: FSharpChecker) (projects: FSharpProjectOptions list) =
        for options in projects do
            ProjectSnapshots.invalidate checker options

    /// Build the daemon, with `processRegistry` installed (see `createWithCore`).
    /// The SDK MSBuild evaluates `repoRoot`'s projects from, located for this process.
    let internal msbuildToolsPath (repoRoot: string) : Types.ToolsPath =
        // Init.init writes the muxer it is given into this process's
        // DOTNET_HOST_PATH when that is unset, and in-process FCS finds the SDK
        // as dirname(DOTNET_HOST_PATH). Its own lookup returns the first PATH
        // entry as spelled, so hand it the installed muxer instead.
        let muxer =
            Paths.dotnetRoot.Value
            |> Option.map (fun exe -> FileInfo(ProcessHelper.installedDotnet exe.FullName))

        match muxer with
        | None -> Init.init (DirectoryInfo(repoRoot)) None
        | Some exe ->
            // MSBuild runs in this process, so it must come from an SDK this runtime can
            // host (AUTOMATION-1621): `SdkChoice` keeps `dotnet`'s own pick unless that is a
            // newer major no global.json asked for. `Init.init` would take that pick as is.
            let evaluateWith (sdk: SdkChoice.Sdk) =
                Init.setupForSdkVersion (DirectoryInfo sdk.Path) exe
                Types.ToolsPath(Path.Combine(sdk.Path, "MSBuild.dll"))

            match SdkChoice.forCheckout Environment.Version.Major exe repoRoot with
            | SdkChoice.Resolved sdk -> evaluateWith sdk
            | SdkChoice.Substituted(sdk, resolved) ->
                Logging.info
                    "discover"
                    $"`dotnet` resolves SDK %O{resolved} at %s{repoRoot}, whose MSBuild this .NET %d{Environment.Version.Major} \
                      process cannot host, and no global.json selects it: evaluating with SDK %O{sdk.Version} instead"

                evaluateWith sdk
            | SdkChoice.Refused reason -> raise (InvalidOperationException reason)

    /// The MSBuild workspace loader a daemon evaluates `repoRoot`'s projects with when none
    /// is injected. A test that wraps it holds a real evaluation where it chooses.
    let internal msbuildWorkspaceLoader (repoRoot: string) : IWorkspaceLoader =
        WorkspaceLoader.Create(msbuildToolsPath repoRoot, [])

    /// The checkout's commit as jj names `@` at its last snapshot, or git's `HEAD`, for the
    /// portable shadow's log (AUTOMATION-1602 (b)): its trust criterion spans commits. Never
    /// snapshots the working copy.
    let internal workingCopyCommit (repoRoot: string) : string option =
        let bounds = ProcessHelper.ProcessBounds.silent (TimeSpan.FromSeconds 10.0)

        let commitIn (command: string) (args: string) =
            match ProcessHelper.runProcess command args repoRoot [] bounds with
            | ProcessHelper.Succeeded output ->
                (ProcessHelper.ProcessOutput.text output).Split('\n')
                |> Array.map _.Trim()
                |> Array.tryFindBack (fun line -> line.Length = 40 && line |> Seq.forall Uri.IsHexDigit)
            | _ -> None

        if Directory.Exists(Path.Combine(repoRoot, ".jj")) then
            commitIn "jj" "log -r @ --no-graph --ignore-working-copy -T commit_id"
        else
            commitIn "git" "rev-parse HEAD"

    /// The daemon's MSBuild loader with options records (ADR-059 §18, AUTOMATION-1372): an
    /// evaluation is filed in `repoRoot`'s outcome store, and replayed by a later daemon
    /// for as long as every input it read is byte-identical.
    ///
    /// `wrap` is handed the MSBuild loader and returns the one evaluations run through, and the
    /// evaluations are filed in `store`: the daemon passes `id` and `repoRoot`'s store, and a
    /// test wraps the real evaluation to run a build beside it (AUTOMATION-1740).
    let internal optionsRecordsLoaderOver
        (wrap: IWorkspaceLoader -> IWorkspaceLoader)
        (store: OutcomeStore.Store)
        (repoRoot: string)
        (portable: OptionsPortable.Mode)
        : IWorkspaceLoader =
        let (Types.ToolsPath sdk) = msbuildToolsPath repoRoot
        let inner = wrap (WorkspaceLoader.Create(Types.ToolsPath sdk, []))
        let root = Path.GetFullPath repoRoot
        let toolchain = OptionsInputs.toolchain ()

        let globalProperties =
            [ for KeyValue(name, value) in ProjectLoader.getGlobalProps None [] Set.empty -> name, value ]

        let shadow =
            match portable with
            | OptionsPortable.Mode.Off -> None
            | OptionsPortable.Mode.Shadow ->
                OptionsPortable.shadow
                    store
                    (Path.TrimEndingDirectorySeparator root)
                    (OptionsPortable.logPathFor store.Root)
                    (DaemonIdentity.versionOf typeof<OptionsPortable.Mode>.Assembly
                     |> Option.defaultValue "unknown")
                    (fun () -> workingCopyCommit repoRoot)
                    (Logging.info "options-records")

        OptionsRecords.CachingLoader(
            inner,
            OptionsInputs.list,
            store,
            (fun projects ->
                { Root = root
                  Projects = projects |> List.map Path.GetFullPath
                  Toolchain = toolchain
                  Sdk = sdk
                  GlobalProperties = globalProperties }),
            OptionsRecords.processEnvironment,
            Logging.info "options-records",
            ?shadow = shadow
        )
        :> IWorkspaceLoader

    /// `optionsRecordsLoaderOver` as the daemon runs it: the MSBuild loader itself, filing in
    /// `repoRoot`'s outcome store.
    let internal optionsRecordsLoader (repoRoot: string) (portable: OptionsPortable.Mode) : IWorkspaceLoader =
        optionsRecordsLoaderOver id (OutcomeStore.openFor repoRoot (Logging.info "options-records")) repoRoot portable

    /// The warm checker a daemon runs on.
    ///
    /// `keepAssemblyContents = true` is what lets an analyzer walk a TYPED TREE:
    /// `AnalyzersPlugin` reads `ImplementationFile` off the check results and hands
    /// it to the SDK as `CliContext.TypedTree`. An analyzer that needs typed
    /// information and receives `None` returns no findings rather than failing, so
    /// dropping this flag would not surface as an error — it would silently weaken
    /// every typed-tree rule. The retention is therefore a capability, and its cost
    /// is the thing to measure, not the thing to assume.
    ///
    /// Named rather than inlined into `create` so that capability has a test: a test
    /// checks a file through this checker and asserts implementation contents came
    /// back.
    /// `keepAllBackgroundResolutions = false` because nothing reads them.
    ///
    /// That flag retains every symbol-use resolution for a project so that
    /// `GetAllUsesOfAllSymbolsInFile`, `GetUsesOfSymbolInFile` and the semantic
    /// classification APIs can be answered later, for files other than the one just
    /// checked. This daemon asks only about the file just checked: the analyzers key
    /// reads `GetAllUsesOfAllSymbolsInFile` off that file's own foreground result
    /// (`CacheInputs.usedShapes`), which answers with the flag off. Otherwise the
    /// daemon reads `checkResults.Diagnostics` and `.ImplementationFile`, and the
    /// second is fed by `keepAssemblyContents`, not by this.
    ///
    /// Retained resolutions are held for the whole project graph, so on a 2000-file
    /// tree this is retention proportional to the repository for a capability with
    /// no consumer. Scans on that tree were recorded at a 9.4 GB median RSS and a
    /// 26.6 GB managed peak.
    ///
    /// If a future feature needs symbol uses — a rename, a find-references, a
    /// semantic highlight — turn this back on WITH that feature, and measure it
    /// then. It is cheap to restore and expensive to leave on speculatively.
    ///
    /// `cacheSizes` bounds the TransparentCompiler's caches; see
    /// `DefaultCheckerCacheSizeFactor`.
    ///
    /// Its project bootstraps are counted from the start (`FcsBootstraps`), so each
    /// scan's record says how many import graphs the checker has computed.
    ///
    /// Projects whose `TcGlobals` options differ from the first project's check through
    /// siblings of the same configuration (`CheckerPartitions.adopt`, AUTOMATION-1656).
    ///
    /// `shareImports` is FCS's `shareImportedAssemblies`, its default for a warm checker; see
    /// `createUnsharedChecker`.
    let private buildChecker (shareImports: bool) (cacheSizes: TransparentCompiler.CacheSizes) =
        let create () =
            let checker =
                FSharpChecker.Create(
                    keepAssemblyContents = true,
                    keepAllBackgroundResolutions = false,
                    parallelReferenceResolution = true,
                    useTransparentCompiler = true,
                    transparentCompilerCacheSizes = cacheSizes,
                    shareImportedAssemblies = shareImports
                )

            FcsBootstraps.attach checker
            checker

        let checker = create ()
        CheckerPartitions.adopt checker create
        checker

    /// The checker a daemon runs on, with FCS sharing imported assemblies between projects.
    let createCheckerWithCacheSizes (cacheSizes: TransparentCompiler.CacheSizes) = buildChecker true cacheSizes

    /// A checker with the settings of the daemon's own that shares no imported assembly, with
    /// another checker or between its own projects: what a suspect answer is checked against
    /// (`SuspectRecheck`, FSHW-149). It costs a cold check of the file's project and of every
    /// project that one references, so build it only for that and let go of it.
    let internal createUnsharedChecker (cacheSizes: TransparentCompiler.CacheSizes) = buildChecker false cacheSizes

    /// The checker's cache sizes at `factor`: FCS's own, except that the per-file
    /// type-checks (`TcIntermediate`) are never released while they are current.
    ///
    /// Before dotnet/fsharp#20643 FCS keyed a file's type-check by the content of the file
    /// and of the files before it, not by the type-check results it was computed from, so a
    /// cached file held the types of one particular computation of each file above it. When
    /// an upstream file's entry was released and a downstream one kept, the next check
    /// computed the upstream file again and folded the kept entry, which named the first
    /// declaration of its types, into an environment holding the second: the compiler
    /// reported a type as incompatible with itself. Our FCS carries the fix
    /// (docs/upstream-fcs.md, `CheckerEvictionTests`); a release now costs a recomputation
    /// of every file below it instead. Entries go in least-recently-used order and a check
    /// reaches a project's files in dependency order, so once the checked files outnumber
    /// the entries kept strongly (20 × factor), the top of the largest project goes first
    /// and the next collection frees it.
    ///
    /// Unbounded is still bounded: the cache keeps one version of each (file, project)
    /// strongly and demotes the others when a new one is computed, so it holds one
    /// type-check per file the daemon checks — what a full check computes anyway. The
    /// factor keeps bounding every other cache, including the superseded versions.
    let checkerCacheSizes (factor: int) : TransparentCompiler.CacheSizes =
        { TransparentCompiler.CacheSizes.Create factor with
            TcIntermediateKeepStrongly = Int32.MaxValue }

    let private constructDaemon
        (processRegistry: ProcessRegistry.Registry)
        (checker: FSharpChecker)
        (repoRoot: string)
        (opts: DaemonOptions)
        (workspaceLoader: IWorkspaceLoader option)
        (mapProjectOptions: Types.ProjectOptions list -> FSharpProjectOptions list)
        (watcherIsMacOSOverride: bool option)
        (watcherFactory: WatcherFactory)
        =
        let seams = DaemonHosting.seams opts.Hosting
        let watcherFactory = seams.Watcher watcherFactory

        let cacheBackend, cacheKeyProvider =
            FsHotWatch.InMemoryCheckCache.CheckCacheSetup.components opts.CheckCache

        let fcsSuppressedCodes = resolveFcsSuppressedCodes opts.FcsSuppressedCodes

        let excludePatterns = opts.ExcludePatterns
        let extraWatchPatterns = opts.ExtraWatchPatterns
        let fsEventsLatencySeconds = opts.FsEventsLatencySeconds
        let lifetime = new CancellationTokenSource()

        try
            let errorDir = Path.Combine(FsHwPaths.root repoRoot, "errors")

            let fileReporter: IErrorReporter =
                FsHotWatch.FileErrorReporter.FileErrorReporter(errorDir)

            fileReporter.ClearAll()
            // TWO stores, and which one a plugin's entries land in is decided by
            // `CacheResidency`, not by whichever directory happens to be handy.
            //
            // The workspace-local store keeps its historical home inside `.fshw/`. It
            // holds every verdict that asserts something about THIS checkout — a build's
            // artifacts, a test run that happened.
            //
            // The shared store lives OUTSIDE any checkout, namespaced by the repository
            // (not the workspace), so a freshly created workspace starts warm: its
            // entries are keyed purely on content, and a store under `.fshw/` would be
            // destroyed by the very act this exists to make cheap.
            let stores = FsHotWatch.CacheResidency.openPersistedStores repoRoot
            let sharedTaskCacheDir = FsHotWatch.CacheResidency.sharedStoreDir repoRoot
            // Scoped to the .NET toolchain this process resolves, so a verdict earned
            // under one SDK (a "compatible SDK not found" build, say) is never replayed
            // under another. One `dotnet --version` per process, not per task.
            let toolchain = FsHotWatch.DotnetToolchain.identity repoRoot

            // AUTOMATION-1816 step 2b: with the nightly shadow on, lint's entries a fresh write
            // displaces are kept with their keys (lint keeps one entry per file, so the one reuse
            // would have read is gone once this run's lint writes). Below the toolchain scope, so
            // the keys kept are the keys the store holds. Record only: nothing read or served moves.
            let routed, displacement =
                match opts.CheckCache with
                | FsHotWatch.InMemoryCheckCache.CheckCacheSetup.On(_,
                                                                   _,
                                                                   _,
                                                                   FsHotWatch.InMemoryCheckCache.ReferencesKey.Shadow(FsHotWatch.InMemoryCheckCache.NightlyShadow.OnLandHost _)) ->
                    let entriesOf (compositeKey: FsHotWatch.TaskCache.CompositeKey) =
                        match FsHotWatch.CacheResidency.of_ compositeKey.Plugin with
                        | FsHotWatch.CacheResidency.Residency.SharedAcrossCheckouts ->
                            stores.Shared.EntriesOf compositeKey
                        | FsHotWatch.CacheResidency.Residency.WorkspaceLocal _ -> stores.Local.EntriesOf compositeKey

                    let capturing =
                        FsHotWatch.TaskCache.DisplacementCapturingTaskCache(
                            stores.Routed,
                            entriesOf,
                            Set.ofList [ "lint" ]
                        )

                    capturing :> FsHotWatch.TaskCache.ITaskCache,
                    FsHotWatch.TaskCache.DisplacementCapture.Captured
                        { Displaced = capturing.Displaced
                          Stored = FsHotWatch.TaskCache.scopeToToolchain toolchain }
                | _ -> stores.Routed :> FsHotWatch.TaskCache.ITaskCache, FsHotWatch.TaskCache.DisplacementCapture.Off

            let taskCache =
                FsHotWatch.TaskCache.ToolchainScopedTaskCache(routed, toolchain) :> FsHotWatch.TaskCache.ITaskCache

            Logging.info "task-cache" $"Task keys scoped to toolchain: %s{toolchain.Replace('\n', ' ')}"
            let stats = stores.Local.Stats
            let sharedStats = stores.Shared.Stats

            Logging.info
                "task-cache"
                $"Workspace cache: %d{stats.EntryCount} entries, %.1f{float stats.SizeBytes / 1024.0 / 1024.0} MB"

            let sharedPluginList = String.concat ", " FsHotWatch.CacheResidency.sharedPlugins

            Logging.info
                "task-cache"
                $"Shared cache (%s{sharedTaskCacheDir}): %d{sharedStats.EntryCount} entries, %.1f{float sharedStats.SizeBytes / 1024.0 / 1024.0} MB — shared plugins: %s{sharedPluginList}"

            let host =
                PluginHost(
                    checker,
                    repoRoot,
                    reporters = [ fileReporter ],
                    taskCache = taskCache,
                    fcsSuppressedCodes = fcsSuppressedCodes,
                    // This session's turn at the test hosts and builds its host admits (AUTOMATION-682).
                    ?processes = (seams.Processes |> Option.map (fun processes -> processes.Lane repoRoot)),
                    liveResultBound = opts.LiveResultBound,
                    scheduleDeadline = opts.ScheduleDeadline
                )

            let fcsSink = host.ActivitySinkFor(PluginActivity.FcsPluginName)

            // This daemon's turn at the checks its host admits; a per-worktree daemon
            // admits its own, `opts.MaxConcurrentChecks` at once (AUTOMATION-1779).
            let checks =
                (seams.Checks(WorkScheduler.Scheduler(WorkScheduler.CheckConcurrency.value opts.MaxConcurrentChecks)))
                    .Lane
                    repoRoot

            // The bound in effect, which in a repository host is the host's, not this
            // worktree's: the line an operator reads to see what `checker.maxConcurrentChecks` did.
            Logging.info "config" $"checker: maxConcurrentChecks=%d{checks.Scheduler.Capacity}"

            // ADR-059 §17: the box-wide outcome store, when check records are on.
            let checkRecordStore =
                if opts.CheckRecords then
                    Some(OutcomeStore.openFor repoRoot (Logging.info "check-records"))
                else
                    None

            let pipeline =
                match cacheBackend, cacheKeyProvider with
                | Some b, Some kp ->
                    CheckPipeline(
                        checker,
                        cacheBackend = b,
                        cacheKeyProvider = kp,
                        activity = fcsSink,
                        repoRoot = repoRoot,
                        frames = seams.Frames,
                        imports = seams.Imports,
                        admission = checks,
                        ?checkRecords = checkRecordStore,
                        ?memory = seams.CheckMemory opts.CheckMemoryBound
                    )
                | Some b, None ->
                    CheckPipeline(
                        checker,
                        cacheBackend = b,
                        activity = fcsSink,
                        repoRoot = repoRoot,
                        frames = seams.Frames,
                        imports = seams.Imports,
                        admission = checks,
                        ?checkRecords = checkRecordStore,
                        ?memory = seams.CheckMemory opts.CheckMemoryBound
                    )
                | _ ->
                    CheckPipeline(
                        checker,
                        activity = fcsSink,
                        repoRoot = repoRoot,
                        frames = seams.Frames,
                        imports = seams.Imports,
                        admission = checks,
                        ?checkRecords = checkRecordStore,
                        ?memory = seams.CheckMemory opts.CheckMemoryBound
                    )

            // AUTOMATION-1816, measurement only: what each stored entry was typed against under
            // the alternative keys, kept in the box-wide outcome store so a later daemon
            // (a land's starts cold, and the nightly runs in another workspace) can say whether its no-entry misses would have hit.
            // With `cache.referencesKey: "shadow"` each record carries its verdict too, and
            // every miss the references key would have served is verified; nothing is served.
            match opts.CheckCache with
            | FsHotWatch.InMemoryCheckCache.CheckCacheSetup.On(_, _, _, referencesKey) ->
                // Box-wide (step 2b): any daemon on this host reads what a land daemon filed. The
                // per-workspace directory steps 1 and 2 kept is moved in once.
                let store =
                    FsHotWatch.AlternativeKeys.OutcomeAlternativeKeyStore(
                        OutcomeStore.openFor repoRoot (Logging.info "alternative-keys"),
                        repoRoot,
                        HostClock.system
                    )

                let moved =
                    FsHotWatch.AlternativeKeys.OutcomeAlternativeKeyStore.ImportLegacy
                        (Path.Combine(FsHwPaths.root repoRoot, "cache", "alternative-keys"))
                        store

                if moved > 0 then
                    Logging.info "cache" $"alternative upstreams: moved %d{moved} record(s) into the outcome store"

                match referencesKey with
                | FsHotWatch.InMemoryCheckCache.ReferencesKey.Off -> pipeline.MeasureAlternativeKeys store
                | FsHotWatch.InMemoryCheckCache.ReferencesKey.Shadow nightly ->
                    pipeline.ShadowReferencesKey(store, nightly)

                    // Step 2b: the files the references key would have served, for the nightly
                    // shadow's comparison after a fresh confirm.
                    match nightly with
                    | FsHotWatch.InMemoryCheckCache.NightlyShadow.OnLandHost _ ->
                        host.RegisterHostCommand(
                            ReferencesShadowJson.ServableCommand,
                            Plugin.ReplySchema.Typed ReferencesShadowJson.ServableSchema,
                            fun _ -> async { return ReferencesShadowJson.Servable.toJson pipeline.ServableFiles }
                        )
                    | FsHotWatch.InMemoryCheckCache.NightlyShadow.Off -> ()
            | FsHotWatch.InMemoryCheckCache.CheckCacheSetup.Off
            | FsHotWatch.InMemoryCheckCache.CheckCacheSetup.OffInThisCheckout _ -> ()

            Logging.info "cache" (FsHotWatch.InMemoryCheckCache.describeCheckCache opts.CheckCache)

            let graph = ProjectGraph()

            let loader =
                match workspaceLoader with
                | Some loader -> loader
                | None when opts.OptionsRecords -> optionsRecordsLoader repoRoot opts.OptionsPortable
                | None -> msbuildWorkspaceLoader repoRoot

            // Plugins read the model from the host publication. A settled model is
            // announced while its attempt still holds discovery admission, so the
            // registered files it publishes are that attempt's membership.
            let discovery =
                DiscoveryCoordinator(
                    publish =
                        fun observation ->
                            // Identities describe a settled model; one still being
                            // re-discovered has none to publish.
                            let inputs =
                                match observation with
                                | ProjectModel.Observation.Available _ ->
                                    Some(registeredProjectInputs repoRoot pipeline graph)
                                | ProjectModel.Observation.Unobserved
                                | ProjectModel.Observation.Rediscovering _
                                | ProjectModel.Observation.Unavailable _ -> None

                            // Read whatever the observation: an unavailable model's are not published.
                            host.WorkStore.PublishProjectModelWithInputs(
                                observation,
                                pipeline.GetAllRegisteredFiles() |> Set.ofList,
                                inputs,
                                options = (pipeline.GetRegisteredProjects() |> List.choose pipeline.GetProjectOptions)
                            )
                )

            let daemonCtRef = ref CancellationToken.None

            // ADR-059 §17: a plugin with no cached answer for a replayed check gets a live one.
            host.SetCheckDemand(fun replayed ->
                pipeline.CheckFileLive(replayed.File, replayed.ProjectOptions, daemonCtRef.Value))

            // AUTOMATION-1816 step 2b: the nightly shadow's spot-check recomputes on a live check too.
            host.SetRecheck(fun file options -> pipeline.CheckFileLive(file, options, daemonCtRef.Value))

            let delayForChange change =
                match change with
                | ProjectChanged _
                | SolutionChanged -> projectDebounceMs
                | SourceChanged _ -> sourceDebounceMs

            // Resolved once: every watcher path, and every path a preprocessor says it
            // rewrote, is respelled under the configured root before anything compares it
            // (`respellPathUnderRoot`).
            let watcherRoot = watcherSpellingOf repoRoot

            let snapshots =
                SnapshotEpoch.Ledger(List.distinct [ repoRoot; CommandPreprocessor.realPathOf repoRoot ])

            let beforeScanPublication = ref ignore

            let startCause = ref DaemonLifecycle.StartCause.NoDaemon

            let editedFiles = SuspectRecheck.EditedFiles()

            let batchCtx: BatchContext =
                { Host = host
                  InvalidateFcs =
                    if isNull (box checker) then
                        None
                    else
                        Some(fun () ->
                            pipeline.GetRegisteredProjects()
                            |> List.choose pipeline.GetProjectOptions
                            |> dropForRediscovery checker)
                  InvalidateFcsForProjects =
                    if isNull (box checker) then
                        None
                    else
                        Some(fun optsList ->
                            // The changed projects only; the full path hands
                            // `dropForRediscovery` every registered project.
                            for opts in optsList do
                                ProjectSnapshots.invalidate checker opts)
                  RepoRoot = repoRoot
                  WatcherRoot = watcherRoot
                  Loader = loader
                  MapOptions = mapProjectOptions
                  Discovery = discovery
                  Graph = graph
                  Pipeline = pipeline
                  DaemonCt = daemonCtRef
                  FcsSuppressedCodes = fcsSuppressedCodes
                  ExcludePatterns = excludePatterns
                  ContentTracker = ContentDedup.Tracker()
                  DiscoveredFingerprint = ref None
                  InSessionBatchGen = ref 0L
                  Seams = seams
                  Snapshots = snapshots
                  BeforeScanPublication = beforeScanPublication
                  StartCause = startCause
                  Intake = ScanIntake.Intake()
                  DepsGate =
                    if isNull (box checker) then
                        // No FCS analysis happens with a null checker (test
                        // daemons), so the gate would have nothing to guard.
                        None
                    else
                        let tracker = DepsFreshness.trackerFor repoRoot
                        let runner = opts.Restore repoRoot

                        Some(fun projPath ->
                            DepsFreshness.evaluateProject
                                (DepsFreshness.detectProjectFreshness repoRoot)
                                (DepsFreshness.depRelevantSignature repoRoot)
                                DepsFreshness.assetsState
                                runner
                                tracker
                                projPath) }

            // Change batches run one at a time under a supervisor. The worker's state is the
            // changes no batch has completed, which run ahead of the next request, and the
            // VCS gate: in a repository that waits for a client after a VCS operation
            // (`VcsQuiet`), a batch one caused waits. Only a watching daemon has batches to gate.
            let initialGate =
                match opts.RunMode with
                | RunMode.Watching -> VcsQuiet.startFor opts.AfterVcsOperation (fun () -> opts.VcsProbe repoRoot)
                | RunMode.OneShot -> VcsQuiet.Gate.Ungated

            // What `status` reports about the gate; the change worker is its only writer.
            let vcsNotice = ref (VcsQuiet.Notice.ofGate initialGate)

            let changeWorker =
                SupervisedWork.Queue(
                    host.WorkStore,
                    "changes",
                    { Owed = None; Gate = initialGate },
                    Ipc.ambientRpcDeadline (),
                    (fun state (_: ChangeRequest) -> state),
                    // Whatever the failure, the deadline included: the work published what it
                    // owes before it ended.
                    (fun state _ -> state),
                    ignore,
                    (fun state request ct live ->
                        async {
                            // The request's changes meet the gate first; a client request in
                            // it then wakes the gate, which hands back what it held.
                            let gate, admission =
                                VcsQuiet.decide state.Gate request.Changes request.ClientRequests

                            vcsNotice.Value <- VcsQuiet.Notice.ofGate gate

                            // Published as it changes, so a request that fails at any point
                            // leaves what is still owed, and what the gate holds.
                            let publishOwed owed =
                                live.Publish { Owed = owed; Gate = gate }

                            let owed =
                                match admission with
                                | VcsQuiet.Admission.Check admitted -> OwedChanges.join state.Owed admitted
                                | VcsQuiet.Admission.Hold -> state.Owed

                            publishOwed owed

                            let! owedAfter =
                                match admission, owed with
                                // Held, a failed batch's owed changes stay owed: they run when a
                                // client wakes the gate, with what it held.
                                | VcsQuiet.Admission.Hold, _
                                | VcsQuiet.Admission.Check _, None -> async.Return owed
                                | VcsQuiet.Admission.Check _, Some cohort ->
                                    async {
                                        editedFiles.Note cohort.Changes

                                        // Failure policy lives in `runDaemonStep`.
                                        match!
                                            runDaemonStep
                                                "processChanges"
                                                (processBatch
                                                    { batchCtx with DaemonCt = ref ct }
                                                    request.SeenAt
                                                    cohort
                                                    (Some >> publishOwed))
                                        with
                                        | Ok() ->
                                            // A format below that fails does not owe them again.
                                            publishOwed None
                                            return None
                                        | Result.Error failure -> return raise failure
                                    }

                            match request.FormatReplies with
                            | [] -> return { Owed = owedAfter; Gate = gate }
                            | replies ->
                                ct.ThrowIfCancellationRequested()

                                // Captured: a re-discovery clears the registered files
                                // while it runs, so read beside one they can be none.
                                let! offered =
                                    discovery.Capture(fun (epoch, completed) ->
                                        let model =
                                            match completed with
                                            | Some counts -> ProjectModel.ofCompleted epoch counts
                                            | None -> ProjectModel.Observation.Unobserved

                                        pipeline.GetAllRegisteredFiles()
                                        |> List.map AbsFilePath.value
                                        |> filesToFormat model)

                                let answer, modified =
                                    match offered with
                                    | Ok files ->
                                        let run = host.RunPreprocessors(files)
                                        Ok(renderFormatAll files run), run.Modified
                                    | Result.Error why -> Result.Error why, []

                                modified
                                |> List.map (respellPathUnderRoot repoRoot watcherRoot)
                                |> markRewritesSeen batchCtx.ContentTracker

                                for reply in replies do
                                    reply.TrySetResult(answer) |> ignore

                                return { Owed = owedAfter; Gate = gate }
                        })
                )

            // Watcher input is owned from the callback onward: while it debounces, while
            // it waits for the worker, and while the worker runs it.
            let changeInput =
                DebouncedWork.Queue(
                    host.WorkStore,
                    "changes",
                    changeWorker,
                    (fun earlier later ->
                        { Changes = earlier.Changes @ later.Changes
                          FormatReplies = earlier.FormatReplies @ later.FormatReplies
                          ClientRequests = earlier.ClientRequests @ later.ClientRequests
                          SeenAt = min earlier.SeenAt later.SeenAt })
                )

            let onChange reported =
                let change = respellUnderRoot repoRoot watcherRoot reported
                Logging.debug "watcher" $"%O{change}"

                try
                    let receipt =
                        changeInput.Post(
                            { Changes = [ change ]
                              FormatReplies = []
                              ClientRequests = []
                              SeenAt = DateTime.UtcNow },
                            TimeSpan.FromMilliseconds(float (delayForChange change))
                        )

                    // The batch logged its own failure; a receipt nobody else awaits is
                    // observed here so it is never an unobserved task exception.
                    receipt.ContinueWith(
                        (fun (failed: Task<unit>) ->
                            Logging.debug
                                "watcher"
                                $"change batch settled with %s{failed.Exception.GetBaseException().Message}"),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default
                    )
                    |> ignore
                with failure ->
                    // A bound on THIS thread's wait, not on the change: the admission stays
                    // queued on the store and is applied when the store's writer frees.
                    Logging.warn
                        "watcher"
                        $"change admission still pending (%O{change}): %s{failure.Message}; it stays queued and is applied when the daemon's store frees"

            // The tracker has admitted these bytes, so without `Forget` the batch would drop
            // the files as unchanged. A daemon that is stopping checks nothing more.
            let giveBack (files: Set<AbsFilePath>) =
                if not files.IsEmpty && not lifetime.IsCancellationRequested then
                    Logging.info "scan" $"%d{files.Count} edited file(s) left to the scan go back to a change batch"
                    let paths = files |> Set.toList |> List.map AbsFilePath.value
                    List.iter batchCtx.ContentTracker.Forget paths
                    onChange (SourceChanged paths)

            // A zero delay flushes pending watcher input first, so what a quiet gate held
            // and what arrived since are checked together.
            let clientAsked (request: string) =
                changeInput.Post(
                    { Changes = []
                      FormatReplies = []
                      ClientRequests = [ VcsQuiet.ClientAsked request ]
                      SeenAt = DateTime.UtcNow },
                    TimeSpan.Zero
                )

            // The ONLY place a watcher can come from. A `OneShot` host never reaches
            // the factory, so its verdict cannot depend on native watcher startup.
            let watcher =
                match opts.RunMode with
                | RunMode.Watching ->
                    Some(
                        watcherFactory
                            repoRoot
                            onChange
                            watcherIsMacOSOverride
                            extraWatchPatterns
                            fsEventsLatencySeconds
                    )
                | RunMode.OneShot -> None

            let scanSignal = ScanSignal(cancellationToken = lifetime.Token)

            // One lease set per daemon: every scan takes a lease for its span, the
            // idle-exit scheduler and heartbeat read it.
            let scanLeases = ScanActivity.ScanLeases.create ()

            // Scans run one at a time under a supervisor. `ScanStatus` and the
            // generation read its published row, so they never wait for discovery.
            let scanOwner =
                SupervisedWork.Queue(
                    host.WorkStore,
                    "scan",
                    { ScanState = ScanIdle
                      Generation = 0L
                      LastFingerprint = Set.empty
                      LastScan = None
                      CacheAtScanStart = CheckCacheTally.CacheTally.empty },
                    Ipc.ambientRpcDeadline (),
                    (fun state request ->
                        match request with
                        | RunScan _ ->
                            { state with
                                ScanState = Scanning(0, 0, DateTime.UtcNow) }
                        | SetScanState _ -> state),
                    (fun state _ -> { state with ScanState = ScanIdle }),
                    // Waiters wake only after the completed generation is published.
                    (fun state -> scanSignal.SignalGeneration state.Generation),
                    (fun state request ct live ->
                        async {
                            match request with
                            | SetScanState value -> return { state with ScanState = value }
                            | RunScan(admittedAt, consumers) ->
                                match! answeredByLastScan batchCtx state admittedAt with
                                | Some(line, completedState) ->
                                    Logging.info "scan" line

                                    return
                                        { state with
                                            ScanState = completedState }
                                | None ->
                                    // Failure policy lives in `runDaemonStep`.
                                    match!
                                        runDaemonStep
                                            "performScan"
                                            (performScan batchCtx scanLeases giveBack consumers state ct live)
                                    with
                                    | Ok next -> return next
                                    | Result.Error failure -> return raise failure
                        })
                )

            let formatAllViaAgent () =
                async {
                    let reply =
                        TaskCompletionSource<Result<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

                    try
                        // A daemon serves before its startup scan discovers, and the scan
                        // restores first. Waited for here, not in the worker, so the changes
                        // queued meanwhile are not held behind it.
                        let firstDiscovery = discovery.WaitForFirstDiscoveryToBegin()

                        if not firstDiscovery.IsCompleted then
                            Logging.info "daemon" "format request is waiting for the first project discovery"

                        do! firstDiscovery.WaitAsync(lifetime.Token) |> Async.AwaitTask

                        // A zero delay flushes pending watcher input first, so formatting
                        // runs after the changes that preceded it.
                        let receipt =
                            changeInput.Post(
                                { Changes = []
                                  FormatReplies = [ reply ]
                                  ClientRequests = []
                                  SeenAt = DateTime.UtcNow },
                                TimeSpan.Zero
                            )

                        do! receipt |> Async.AwaitTask
                        return! reply.Task |> Async.AwaitTask
                    with failure ->
                        Logging.error "daemon" $"format request failed: %O{failure}"
                        return Result.Error $"format failed: %s{failure.GetBaseException().Message}"
                }

            new Daemon(
                host,
                watcher,
                pipeline,
                graph,
                repoRoot,
                loader,
                mapProjectOptions,
                discovery,
                ScanAgent(scanOwner, scanSignal),
                daemonCtRef,
                new ManualResetEventSlim(false),
                scanSignal,
                fcsSuppressedCodes,
                lifetime,
                formatAllViaAgent,
                excludePatterns,
                opts.IdleExitMin,
                opts.IdleExitSource,
                opts.PressureIdleFloorMin,
                opts.VanishedRootCheckEvery,
                opts.WedgeMonitor,
                scanLeases,
                editedFiles,
                processRegistry,
                changeInput.Close,
                clientAsked,
                (fun () -> vcsNotice.Value),
                checker,
                snapshots,
                beforeScanPublication,
                displacement,
                startCause,
                (fun () -> createUnsharedChecker (checkerCacheSizes opts.CheckerCacheSizeFactor))
            )
        with _ ->
            lifetime.Dispose()
            reraise ()

    /// Build a daemon, its process registry installed while it is built and not after.
    ///
    /// The registry is scoped by an `AsyncLocal`, and an AsyncLocal value is only
    /// visible to ExecutionContexts captured AFTER it is set. Construction captures
    /// every context the daemon works in: the PluginHost's agents, the change/scan
    /// supervisors, the plugin handlers registered later. So the registry is installed
    /// first, and a plugin's spawned child resolves to it; installed any later, the
    /// child would resolve NO registry, `KillAll` would reap nothing, and a wedged
    /// plugin's process would outlive the daemon as an init-reparented orphan.
    ///
    /// Once built, the caller's own registry is back. The daemon's is the daemon's: left
    /// in the caller's context, a spawn the caller makes later would land in it, and
    /// after the daemon is disposed be refused by a registry that has shut down.
    let private createWithCore
        (checker: FSharpChecker)
        (repoRoot: string)
        (opts: DaemonOptions)
        (workspaceLoader: IWorkspaceLoader option)
        (mapProjectOptions: Types.ProjectOptions list -> FSharpProjectOptions list)
        (watcherIsMacOSOverride: bool option)
        (watcherFactory: WatcherFactory)
        =
        let processRegistry = ProcessRegistry.Registry()

        using (ProcessRegistry.install processRegistry) (fun _ ->
            constructDaemon
                processRegistry
                checker
                repoRoot
                opts
                workspaceLoader
                mapProjectOptions
                watcherIsMacOSOverride
                watcherFactory)

    /// Create a daemon with the given checker (internal, for testing).
    let internal createWith (checker: FSharpChecker) (repoRoot: string) (opts: DaemonOptions) =
        createWithCore
            checker
            repoRoot
            opts
            None
            (Ionide.ProjInfo.FCS.mapManyOptions >> Seq.toList)
            None
            FileWatcher.create

    /// Deterministic watcher-construction seam: proves `RunMode.OneShot` never
    /// invokes the factory and `RunMode.Watching` invokes it exactly once.
    let internal createWithWatcherFactory
        (checker: FSharpChecker)
        (repoRoot: string)
        (opts: DaemonOptions)
        (watcherFactory: WatcherFactory)
        =
        createWithCore checker repoRoot opts None (Ionide.ProjInfo.FCS.mapManyOptions >> Seq.toList) None watcherFactory

    /// Deterministic watcher-platform seam for daemon integration tests. Native
    /// FSEvents behavior has dedicated tests; scoped daemon tests use the
    /// FileSystemWatcher path so stale pre-subscription events cannot enter their
    /// project-selection assertions.
    let internal createWithWatcherPlatform
        (checker: FSharpChecker)
        (repoRoot: string)
        (opts: DaemonOptions)
        (isMacOSOverride: bool option)
        =
        createWithCore
            checker
            repoRoot
            opts
            None
            (Ionide.ProjInfo.FCS.mapManyOptions >> Seq.toList)
            isMacOSOverride
            FileWatcher.create

    /// Deterministic loader/mapping seam for discovery concurrency tests.
    let internal createWithWorkspaceLoader
        (checker: FSharpChecker)
        (repoRoot: string)
        (opts: DaemonOptions)
        (loader: IWorkspaceLoader)
        (mapProjectOptions: Types.ProjectOptions list -> FSharpProjectOptions list)
        =
        createWithCore checker repoRoot opts (Some loader) mapProjectOptions None FileWatcher.create

    /// Loader and watcher seam: a test holds discovery and delivers watcher changes
    /// itself, with no native watcher behind them.
    let internal createWithWorkspaceLoaderAndWatcher
        (checker: FSharpChecker)
        (repoRoot: string)
        (opts: DaemonOptions)
        (loader: IWorkspaceLoader)
        (mapProjectOptions: Types.ProjectOptions list -> FSharpProjectOptions list)
        (watcherFactory: WatcherFactory)
        =
        createWithCore checker repoRoot opts (Some loader) mapProjectOptions None watcherFactory

    /// `createCheckerWithCacheSizes` at `DefaultCheckerCacheSizeFactor`.
    let createChecker () =
        createCheckerWithCacheSizes (checkerCacheSizes DefaultCheckerCacheSizeFactor)

    /// `create` with the checker constructor as a parameter, so a test can see the
    /// cache sizes that `opts.CheckerCacheSizeFactor` turns into.
    let internal createUsing
        (makeChecker: TransparentCompiler.CacheSizes -> FSharpChecker)
        (repoRoot: string)
        (opts: DaemonOptions)
        =
        Logging.info "config" $"checker: cacheSizeFactor=%d{opts.CheckerCacheSizeFactor}"

        let makeChecker = (DaemonHosting.seams opts.Hosting).Checker makeChecker

        let checker = makeChecker (checkerCacheSizes opts.CheckerCacheSizeFactor)

        createWith checker repoRoot opts

    /// Create a new daemon for the given repository root with a warm FSharpChecker.
    /// Pass `DaemonOptions.defaults` and override only the fields you need.
    let create (repoRoot: string) (opts: DaemonOptions) =
        createUsing createCheckerWithCacheSizes repoRoot opts

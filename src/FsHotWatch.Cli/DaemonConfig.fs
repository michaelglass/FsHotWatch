module FsHotWatch.Cli.DaemonConfig

open System
open System.IO
open System.Text.Json
open FsHotWatch
open FsHotWatch.CheckCache
open FsHotWatch.ErrorLedger
open FsHotWatch.Daemon
open FsHotWatch.Events
open FsHotWatch.Plugin
open FsHotWatch.ProcessHelper
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.FailureReports
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.EvidenceReceipts
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.CoverageArtifacts

/// Cache backend for the FCS check pipeline.
///
/// There is no file backend: FCS check results are not serializable (a deserialized
/// entry always reconstructs as `ParseOnly`, which `CheckPipeline.tryGetCachedFullCheck`
/// treats as a MISS), so it could never hit. A config value selecting the removed
/// `"cache": "file"` / `"jj"` backend is a hard `ConfigErrorException` — dead config fails the
/// load rather than warning and carrying on, because a warning inside a long gate is
/// indistinguishable from noise and lets the dead key survive indefinitely.
type CacheBackendConfig =
    /// No check-result cache. This is the DEFAULT: the cache holds live FCS results
    /// (about 250 KB per file beyond what the checker keeps), so a repository opts in.
    | NoCache
    /// In-memory cache (lost on restart), holding the live `FileCheckResult`.
    | InMemory of InMemoryCacheSettings

/// `cache.maxEntries`.
and [<RequireQualifiedAccess>] CacheSize =
    /// A fixed budget. Below the number of files cached, a scan gets ~0 hits (it is
    /// warned about at startup).
    | Entries of int
    /// `"all"`: every file the cache admits — the size a repeated scan needs.
    | All

/// `cache.scope`: which checkouts of the repository run a cache.
and [<RequireQualifiedAccess>] CacheScope =
    /// `"all"`: every checkout.
    | AllCheckouts
    /// `"default-workspace"`: only the jj default workspace / git main checkout, so
    /// short-lived task workspaces (jj secondary workspaces, git worktrees) do not each
    /// hold a full cache. Read from the filesystem, not from config, since every
    /// workspace shares the tracked `.fshw.json`.
    | DefaultWorkspaceOnly

/// `"cache": { "maxEntries", "scope", "include", "exclude" }`.
and InMemoryCacheSettings =
    {
        MaxEntries: CacheSize
        Scope: CacheScope
        /// Gitignore-style globs over repo-relative PROJECT paths; empty = every project.
        Include: string list
        /// Globs over repo-relative project paths never cached; wins over `Include`.
        Exclude: string list
        /// `referencesKey`: `"off"` (the default) or `"shadow"`, AUTOMATION-1816's references
        /// key verified against every cold check and never served.
        ReferencesKey: FsHotWatch.InMemoryCheckCache.ReferencesKey
    }

/// `"cache": "memory"` / `true`: every file, every checkout, every project.
let defaultInMemoryCache =
    { MaxEntries = CacheSize.All
      Scope = CacheScope.AllCheckouts
      Include = []
      Exclude = []
      ReferencesKey = FsHotWatch.InMemoryCheckCache.ReferencesKey.Off }

/// Whether `config` runs AUTOMATION-1816 step 2b's nightly shadow, which exists only inside
/// the references key's shadow.
let nightlyShadowOf (config: CacheBackendConfig) : FsHotWatch.InMemoryCheckCache.NightlyShadow =
    match config with
    | InMemory { ReferencesKey = FsHotWatch.InMemoryCheckCache.ReferencesKey.Shadow nightly } -> nightly
    | InMemory _
    | NoCache -> FsHotWatch.InMemoryCheckCache.NightlyShadow.Off

/// What `resolveWorktree` read this checkout as, for a startup line.
let private describeCheckout
    (kind: Result<FsHotWatch.RepositoryIdentity.CheckoutKind, FsHotWatch.RepositoryIdentity.IdentityError>)
    : string =
    match kind with
    | Result.Ok kind -> FsHotWatch.RepositoryIdentity.CheckoutKind.describe kind
    | Result.Error error ->
        $"a checkout whose layout cannot be read (%s{FsHotWatch.RepositoryIdentity.IdentityError.describe error})"

/// Whether `scope` runs a cache in a checkout of `kind`, and the scope and detected
/// checkout the startup line names. A checkout whose layout cannot be read is not
/// provably the default workspace, so `"default-workspace"` leaves it off.
let resolveCacheScope
    (scope: CacheScope)
    (kind: Result<FsHotWatch.RepositoryIdentity.CheckoutKind, FsHotWatch.RepositoryIdentity.IdentityError>)
    : bool * string =
    let detected = describeCheckout kind

    let secondaryOrUnknown =
        kind
        |> Result.map FsHotWatch.RepositoryIdentity.CheckoutKind.isSecondary
        |> Result.defaultValue true

    match scope with
    | CacheScope.AllCheckouts -> true, $"cache.scope is \"all\"; this checkout is %s{detected}"
    | CacheScope.DefaultWorkspaceOnly ->
        not secondaryOrUnknown, $"cache.scope is \"default-workspace\" and this is %s{detected}"

/// Which projects the cache holds: a project path (absolute) is admitted when it
/// matches an `include` glob (or `include` is empty) and no `exclude` glob. Globs are
/// gitignore-style, relative to the repository root.
let cacheAdmits (repoRoot: string) (includes: string list) (excludes: string list) : string -> bool =
    let matcher (patterns: string list) : string -> bool =
        let rules = (Ignore.Ignore(), patterns) ||> List.fold (fun ig p -> ig.Add(p))
        rules.IsIgnored

    let included =
        if List.isEmpty includes then
            (fun _ -> true)
        else
            matcher includes

    let excluded =
        if List.isEmpty excludes then
            (fun _ -> false)
        else
            matcher excludes

    fun projectPath ->
        let relative = Path.GetRelativePath(repoRoot, projectPath).Replace('\\', '/')

        if relative.StartsWith("../", System.StringComparison.Ordinal) then
            List.isEmpty includes
        else
            included relative && not (excluded relative)

/// A running in-memory cache of `settings`' size and project filter; `scope` is the
/// reason its startup line gives for running here.
let private inMemorySetup
    (repoRoot: string)
    (settings: InMemoryCacheSettings)
    (scope: string)
    : FsHotWatch.InMemoryCheckCache.CheckCacheSetup =
    let capacity =
        match settings.MaxEntries with
        | CacheSize.Entries n -> FsHotWatch.InMemoryCheckCache.CacheCapacity.Entries n
        | CacheSize.All -> FsHotWatch.InMemoryCheckCache.CacheCapacity.WorkingSet

    let cache =
        FsHotWatch.InMemoryCheckCache.InMemoryCheckCache(
            capacity,
            cacheAdmits repoRoot settings.Include settings.Exclude
        )

    FsHotWatch.InMemoryCheckCache.CheckCacheSetup.On(
        cache,
        Some(TimestampCacheKeyProvider() :> ICacheKeyProvider),
        Some scope,
        settings.ReferencesKey
    )

/// The check-result cache `config` runs in `repoRoot`. Logs nothing: the daemon states
/// the result in one startup line (`describeCheckCache`).
let createCacheComponents
    (repoRoot: string)
    (config: CacheBackendConfig)
    : FsHotWatch.InMemoryCheckCache.CheckCacheSetup =
    match config with
    | NoCache -> FsHotWatch.InMemoryCheckCache.CheckCacheSetup.Off
    | InMemory settings ->
        let on, scope =
            resolveCacheScope
                settings.Scope
                (FsHotWatch.RepositoryIdentity.resolveWorktree repoRoot |> Result.map _.Kind)

        if not on then
            FsHotWatch.InMemoryCheckCache.CheckCacheSetup.OffInThisCheckout scope
        else
            inMemorySetup repoRoot settings scope

/// The environment variable that overrides `.fshw.json`'s `cache.scope` for the one
/// daemon started with it. `.fshw.json` is shared by every checkout, and an edit to it
/// stops every daemon of the repository ("config changed, stopping"), so one workspace
/// cannot be given the cache there without giving it to all of them. Read once, when the
/// daemon starts; it is not a file, so setting it never triggers that restart.
[<Literal>]
let CheckCacheEnvVar = "FSHW_CHECK_CACHE"

/// What `FSHW_CHECK_CACHE` holds.
[<RequireQualifiedAccess>]
type CheckCacheOverride =
    /// Not set, or blank: `.fshw.json` decides.
    | Unset
    /// `on`: run the check-result cache in this checkout whatever `cache.scope` says.
    | ForcedOn
    /// `off`: run no check-result cache.
    | ForcedOff
    /// Anything else. Ignored (`.fshw.json` decides), and warned about.
    | Invalid of string

/// Parse `FSHW_CHECK_CACHE`: `on`/`true`/`1` and `off`/`false`/`0`, case-insensitive,
/// surrounding whitespace ignored.
let parseCheckCacheOverride (raw: string) : CheckCacheOverride =
    if System.String.IsNullOrWhiteSpace raw then
        CheckCacheOverride.Unset
    else
        let value = raw.Trim()

        match value.ToLowerInvariant() with
        | "on"
        | "true"
        | "1" -> CheckCacheOverride.ForcedOn
        | "off"
        | "false"
        | "0" -> CheckCacheOverride.ForcedOff
        | _ -> CheckCacheOverride.Invalid value

/// The warning a daemon logs for an `FSHW_CHECK_CACHE` it could not read.
let checkCacheOverrideWarning (cacheOverride: CheckCacheOverride) : string option =
    match cacheOverride with
    | CheckCacheOverride.Invalid value ->
        Some $"ignoring %s{CheckCacheEnvVar}=%s{value}: expected on or off; using .fshw.json"
    | CheckCacheOverride.Unset
    | CheckCacheOverride.ForcedOn
    | CheckCacheOverride.ForcedOff -> None

/// `createCacheComponents` under `FSHW_CHECK_CACHE`. `ForcedOn` runs the configured
/// cache (its size and project filter) in this checkout whatever its scope, or the
/// default in-memory cache when `.fshw.json` configures none; `ForcedOff` runs none.
/// Either way the startup line names the variable as the source. `Unset` and `Invalid`
/// leave the file's answer exactly as it was.
let createCacheComponentsWith
    (cacheOverride: CheckCacheOverride)
    (repoRoot: string)
    (config: CacheBackendConfig)
    : FsHotWatch.InMemoryCheckCache.CheckCacheSetup =
    match cacheOverride with
    | CheckCacheOverride.Unset
    | CheckCacheOverride.Invalid _ -> createCacheComponents repoRoot config
    | CheckCacheOverride.ForcedOff ->
        FsHotWatch.InMemoryCheckCache.CheckCacheSetup.OffInThisCheckout
            $"%s{CheckCacheEnvVar}=off in this daemon's environment (overrides .fshw.json \"cache\")"
    | CheckCacheOverride.ForcedOn ->
        let settings, overridden =
            match config with
            | InMemory settings ->
                let scope =
                    match settings.Scope with
                    | CacheScope.AllCheckouts -> "all"
                    | CacheScope.DefaultWorkspaceOnly -> "default-workspace"

                settings, $"cache.scope \"%s{scope}\""
            | NoCache -> defaultInMemoryCache, "no cache in .fshw.json (running the default in-memory cache)"

        let checkout =
            describeCheckout (FsHotWatch.RepositoryIdentity.resolveWorktree repoRoot |> Result.map _.Kind)

        inMemorySetup
            repoRoot
            settings
            $"%s{CheckCacheEnvVar}=on in this daemon's environment overrides %s{overridden}; this checkout is %s{checkout}"

/// Every `check-result cache:` line a daemon started on `config` in `repoRoot` logs:
/// `createCacheComponents` logs nothing, and the daemon logs `describeCheckCache` of
/// the setup it was given, once. A checkout the scope leaves out therefore gets the
/// scope's line alone, not the scope's line followed by the generic "OFF … enables it".
let startupCacheLines (repoRoot: string) (config: CacheBackendConfig) : string list =
    [ FsHotWatch.InMemoryCheckCache.describeCheckCache (createCacheComponents repoRoot config) ]

/// Resolves which paths from `paths` exist, retrying with short backoff for the case
/// where the daemon starts immediately after `jj workspace add`: workspace population
/// is async, so `dirExists` can transiently return false for directories that are
/// about to appear. ~300 ms worst case (3 × 100 ms) is invisible in normal operation
/// but prevents a silent "0 paths resolved → plugin doesn't register" failure in a
/// fresh workspace.
///
/// Injectable `dirExists` and `sleep` for unit testing without timing or disk
/// dependencies.
let resolveExistingPathsWithRetry (dirExists: string -> bool) (sleep: int -> unit) (paths: string list) : string list =
    let resolveAttempt () = paths |> List.filter dirExists
    let mutable resolved = resolveAttempt ()
    let mutable attempts = 0

    while resolved.Length < paths.Length && attempts < 3 do
        attempts <- attempts + 1
        sleep 100
        resolved <- resolveAttempt ()

    resolved

/// Fail-loud guard: analyzers are treated like test failures — EVERY configured
/// `analyzers.paths` entry must contribute ≥1 analyzer, else the check goes RED.
///
/// PER PATH, not just in aggregate: a `.fshw.json` with several analyzer paths where ONE
/// points at a bin dir that doesn't exist in CI (built in the wrong configuration) or is
/// empty loads 0 from that path yet would stay green because the OTHERS loaded. Every
/// per-path failure mode collapses to a count of 0; `AnalyzerPathDiagnosis` then reads
/// the filesystem to say which one each path is.
///
/// Input is the per-ORIGINAL-configured-path (absolute path, contributed count) list and
/// the bootstrap hint for each absolute path. Returns `Some message` naming each
/// zero-loading path with its classification when any exists, `None` otherwise —
/// unconfigured (empty list), or every path loaded ≥1.
let analyzerPathFailuresWith (hintFor: string -> string option) (loadedByPath: (string * int) list) : string option =
    let zeroPaths =
        loadedByPath |> List.filter (fun (_, count) -> count = 0) |> List.map fst

    match zeroPaths with
    | [] -> None
    | paths -> Some(AnalyzerPathDiagnosis.render (AnalyzerPathDiagnosis.diagnose hintFor paths))

/// `analyzerPathFailuresWith` for a configuration that declares no bootstrap hints.
let analyzerPathFailures (loadedByPath: (string * int) list) : string option =
    analyzerPathFailuresWith (fun _ -> None) loadedByPath

/// Why the daemon must not start over the analyzers handler's `load` of `configuredPaths`
/// (absolute, as configured), or None: the fail-loud guard over each configured path, a
/// path dropped before loading counting 0. A set refused for its FSharp.Compiler.Service
/// band is NOT a startup failure: the handler registers, and every run is red with the
/// refusal, which names each assembly, its FCS and the host's (AUTOMATION-1706).
let analyzerLoadFailure
    (hintFor: string -> string option)
    (configuredPaths: string list)
    (load: FsHotWatch.Analyzers.AnalyzersPlugin.AnalyzerSetLoad)
    : string option =
    match load with
    | FsHotWatch.Analyzers.AnalyzersPlugin.AnalyzerSetLoad.RefusedFcsMismatch _ -> None
    | FsHotWatch.Analyzers.AnalyzersPlugin.AnalyzerSetLoad.Loaded byPath ->
        let countByPath = Map.ofList byPath

        configuredPaths
        |> List.map (fun path -> path, (Map.tryFind path countByPath |> Option.defaultValue 0))
        |> analyzerPathFailuresWith hintFor


/// Default global per-operation timeout (seconds) applied when neither a
/// per-entry `timeoutSec` nor the global `.fshw.json` `timeoutSec` is set.
///
/// This bounds process-spawning plugins (build / tests / fileCommands): without a
/// default they fall back to `Timeout.InfiniteTimeSpan`, so an op that hung (a
/// deadlocked `dotnet build`, a test runner stuck on a socket) would hang the daemon
/// with no recovery short of `fshw stop` + cold restart. With a non-`None` default an
/// unbounded op becomes `TimedOut`: the process tree is killed and the daemon stays
/// responsive.
///
/// 1200s (20 min) is derived, not picked: the slowest cold `dotnet build` on record for
/// the largest repository this daemon is run against took 999s, and the previous 600s
/// default killed builds that were still making progress. 1200s is that worst case plus
/// a fifth, so it only ever fires on a genuine hang — a bound on hangs, not a
/// performance budget. Tune per repo via the global `timeoutSec` key or a per-entry
/// `timeoutSec` (on `build`, `tests.projects[]`, `fileCommands[]`, `preprocessors[]`),
/// which take precedence; an overrunning build's report names the budget it was given.
[<Literal>]
let DefaultGlobalTimeoutSec = 1200

/// Where the daemon writes `daemon.log` when `.fshw.json` says nothing. Relative to the
/// repo root; `logDir` overrides it, and may be absolute. ONE definition, because every
/// message that points a reader at the log has to name the same place the daemon writes
/// it — see `DaemonLog`.
///
/// Under `.fshw/`, which every native stream excludes in the kernel
/// (`Watcher.kernelExclusions`) and the polling walk never visits: a log in the watched
/// tree comes back to the daemon as file events, one per flush, that fseventsd queues for
/// every client of the checkout until each drains (AUTOMATION-1543). Until 2026-11 the
/// default was `logs`; set `"logDir": "logs"` to keep that location.
[<Literal>]
let DefaultLogDir = ".fshw/logs"

/// Where the daemon log was written by default before AUTOMATION-1543.
[<Literal>]
let LegacyDefaultLogDir = "logs"

/// Configuration for a single test project.
///
/// `CoverageArgsTemplate` is the command-line template the daemon appends
/// when collecting coverage. `{output}` is substituted with the per-run
/// baseline or partial file path, and `{repoRoot}` with the absolute repository
/// root (`coverageArgsTemplateFor`). `None` means use the MTP-cobertura default
/// (`FsHotWatch.TestPrune.CoverageArtifacts.DefaultCoverageArgsTemplate`).
/// For other test runners (coverlet.collector, AltCover, etc.), provide
/// your own template.
type TestProjectConfig =
    {
        Project: string
        Command: string
        Args: string
        Group: string
        Environment: (string * string) list
        FilterTemplate: string option
        ClassJoin: string
        /// Collect runner coverage for TestPrune impact attribution.
        CollectCoverage: bool
        /// Include this project's contribution in the consumer coverage ratchet.
        Coverage: bool
        /// `runtimeSelection`: who decides what runs for the files runtime coverage reached,
        /// and what is recorded (`"runtime"`, the default; `"runtime/record-static"`;
        /// `"static/log-runtime"`; AUTOMATION-1645, AUTOMATION-1686).
        RuntimeSelection: FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode
        CoverageArgsTemplate: string option
        TimeoutSec: int option
        /// How to obtain the structured test report the verdict is derived from
        /// (`reportVerificationFormat` in `.fshw.json`). Default `AutoDetect`.
        ReportVerificationFormat: ReportVerificationFormat
        /// `alwaysClasses`: test classes every impact-filtered run of this project
        /// includes. Empty when absent.
        AlwaysClasses: string list
        /// Whether this project takes part in `tests.traces` recording. Default true;
        /// `"traces": false` opts it out.
        Traces: bool
        /// This project's own `traces.weaveTests` (`"traces": { "weaveTests": ... }`);
        /// `None` takes `tests.traces.weaveTests`.
        TraceWeave: FsHotWatch.TestPrune.TraceWeaveTests option
        /// `starvation`: what a timeout means for this project. `None` when absent: every timeout is reported as it is.
        Starvation: FsHotWatch.TestPrune.Starvation.Declared option
        /// `checkSkipClasses` (+ `checkSkipOn`, `excludeFilterTemplate`): the classes a
        /// widened `check` leaves out. `None` when absent.
        CheckSkip: FsHotWatch.TestPrune.CheckSkip option
        /// `nameHungTests`: ask xUnit for long-running reports so a killed host names the
        /// test it was running. `false` when absent (AUTOMATION-1353).
        NameHungTests: bool
        /// `weight`: how heavily this project's test host is charged for its process slot. A
        /// positive number, 1 when absent (AUTOMATION-1299, ADR-053).
        Weight: float
    }

/// Configuration for Falco route attribution.
type FalcoExtensionConfig = { Project: string; TestDir: string }

/// Configuration for SqlHydra table attribution.
type SqlHydraExtensionConfig = { GeneratedModulePrefix: string }

/// A configured TestPrune extension. Each case carries only the fields its
/// factory consumes, so malformed combinations cannot survive parsing.
type TestExtensionConfig =
    | FalcoExtension of FalcoExtensionConfig
    | SqlExtension
    | SqlHydraExtension of SqlHydraExtensionConfig
    /// Links tests to handlers they reach by a string name, from `[<DispatchedAs>]`
    /// registrations and `[<DispatchTemplate>]` shapes declared in the tree.
    | NamedDispatchExtension

/// `tests.runOn`: when a daemon launches the test runs its builds leave owed.
[<RequireQualifiedAccess>]
type TestRunTrigger =
    /// On every change: each build launches the run it leaves owed (the default).
    | OnChange
    /// Only when a command asks — `check`, `confirm`, `test-rerun`. A build still
    /// records what it leaves owed; the run is held until then. For daemons in shared or
    /// pooled workspaces, where a run nobody asked for (a cold daemon's full-suite
    /// widening, say) competes with the work that was asked for.
    | OnRequest

/// Format mode configuration.
type FormatMode =
    /// No format plugin
    | Off
    /// Register FormatPreprocessor (auto-format on save)
    | Auto
    /// Register read-only format check (reports errors without modifying)
    | Check

/// A verb the run-level `beforeRun`/`afterRun` hooks can bracket, selected by
/// the top-level `runHookCommands` key.
///
/// Exists so a consumer can say "bracket `confirm` only". A box-wide gate that
/// serialises heavy runs across workspaces usually wants to guard the MERGE
/// verdict — `confirm`, unfiltered, expensive — while leaving the inner loop
/// (`check`, impact-scoped, run constantly) free. Bracketing both makes every
/// save-triggered check queue behind someone else's full suite.
[<RequireQualifiedAccess>]
type RunHookCommand =
    | Check
    | Confirm

/// Default for `runHookCommands`: BOTH verbs. Absent, wrongly-typed, and wholly
/// unrecognised values all resolve here, so un-gating is always something a config asked
/// for out loud — a typo must never cause it.
let DefaultRunHookCommands: Set<RunHookCommand> =
    Set.ofList [ RunHookCommand.Check; RunHookCommand.Confirm ]

/// One `preprocessors` entry as written: paths still repo-relative, the timeout still
/// unresolved against the global default. `registerPlugins` resolves both.
[<NoComparison>]
type PreprocessorConfig =
    {
        Name: string
        Command: string
        Args: string
        /// `cwd`: repo-relative or absolute. Absent → the repository root.
        WorkDir: string option
        /// `triggers`: absent → before every run.
        Trigger: FsHotWatch.CommandPreprocessor.Trigger
        /// `writes`: repo-relative paths the command may rewrite.
        Writes: string list
        TimeoutSec: int option
    }

/// Parsed daemon configuration from .fshw.json.
type DaemonConfiguration =
    {
        Build:
            {| Command: string
               Args: string
               BuildTemplate: string option
               DependsOn: string list
               TimeoutSec: int option |} list option
        Format: FormatMode
        Lint: bool
        Cache: CacheBackendConfig
        /// `"checkRecords": true` files checks as `check` records and answers from them
        /// across restarts (ADR-059 §17, AUTOMATION-1361). Off when absent.
        CheckRecords: bool
        /// `"optionsRecords": true` files each evaluation of the projects' options and replays it
        /// on a restart whose every input is byte-identical (ADR-059 §18, AUTOMATION-1372).
        /// Off when absent.
        OptionsRecords: bool
        /// `"analyzerRecords"`: `"off"`, `"shadow"` or `"on"` (AUTOMATION-1585). Files each analysis
        /// as an `analyze` record box-wide; `on` also answers from them. On when absent.
        AnalyzerRecords: FsHotWatch.Analyzers.AnalyzeRecords.RecordMode
        /// `"optionsRecordsPortable": "shadow"` also files each evaluation through the checkout-root
        /// token and logs what such a record would have replayed in another checkout, serving none
        /// (AUTOMATION-1602 (b)). Only with `optionsRecords`. `"off"` when absent; `"on"` is refused
        /// until the shadow period has run.
        OptionsPortable: FsHotWatch.OptionsPortable.Mode
        /// `"afterVcsOperation"`: `"checkUnasked"` checks what a VCS operation rewrote at once, as an
        /// edit; `"waitForClient"` holds it until a client asks (`VcsQuiet.AfterVcsOperation`,
        /// AUTOMATION-1705). `"checkUnasked"` when absent.
        AfterVcsOperation: FsHotWatch.VcsQuiet.AfterVcsOperation
        Analyzers:
            {| Paths: string list
               FailOnSeverity: DiagnosticSeverity
               BootstrapHints: Map<string, string>
               // `analyzers.scope`, keyed by the configured path.
               Scopes: Map<string, FsHotWatch.Analyzers.AnalyzersPlugin.AnalyzerScope> |} option
        Tests:
            {| BeforeRun: string list option
               Extensions: TestExtensionConfig list
               Selection: TestPrune.Domain.WalkPolicy
               Projects: TestProjectConfig list
               Excluded: SolutionScope.Exclusion list
               Solution: string option
               CoverageDir: string
               DependsOn: string list
               Traces: FsHotWatch.TestPrune.TraceSettings option
               RunOn: TestRunTrigger
               MaxParallelProjects: int option
               // `tests.restartFromBoxBaseline` (AUTOMATION-1793 step 2). Off unless set.
               RestartFrom: FsHotWatch.TestPrune.RestartBaselines |} option
        FileCommands:
            {| PluginName: string
               Pattern: string option
               AfterTests: FsHotWatch.FileCommand.FileCommandPlugin.TestFilter option
               Command: string
               Args: string
               TimeoutSec: int option |} list
        /// The `preprocessors` array: commands that rewrite files in place before the
        /// build and the checks see them, run in this order, ahead of the built-in
        /// formatter. See `FsHotWatch.CommandPreprocessor`.
        Preprocessors: PreprocessorConfig list
        /// The `coverage` floor sets, one per floors file (`coverage` may be one object
        /// or an array of them). Empty: no coverage plugin.
        Coverage:
            {| ConfigPath: string
               SearchDir: string
               Reports: string list option
               Projects: string list option |} list
        Exclude: string list
        /// When false (default), the report-producing plugins (analyzers, lint) skip
        /// compile items that resolve OUTSIDE the repo root — e.g. NuGet-injected
        /// `_content` source (xunit's `DefaultRunnerReporters.fs`) or files above/beside
        /// the repo. Such third-party source is compiled in but is not ours to lint. Set
        /// `includeOutsideRepo: true` to report on them anyway. (obj/bin is always skipped
        /// regardless — see `PathFilter.isGeneratedPath`.)
        IncludeOutsideRepo: bool
        /// Directory (relative to repoRoot or absolute) for daemon.log. Defaults to `DefaultLogDir`.
        LogDir: string
        /// Global default timeout (seconds). Used when no per-entry override set.
        TimeoutSec: int option
        /// Idle-exit configuration from the `idleExitMin` key. Absent → AUTO
        /// (enabled at 30min only for non-default `/.workspaces/` checkouts);
        /// `0`/`false` → disabled everywhere; positive N → enabled at N minutes
        /// everywhere. See `FsHotWatch.IdleExit`.
        IdleExitMin: IdleExit.IdleExitConfig
        /// Pressure-shortened idle-exit floor from the `pressureIdleFloorMin`
        /// key. When idle-exit is eligible AND the machine is under memory
        /// pressure, the effective idle window is shortened to `min(idleExitMin,
        /// this)`. Absent → 2 min (default-on); `0`/`false` → pressure-shortening
        /// disabled; positive N → floor at N min. Pressure never makes a
        /// non-eligible daemon eligible. See `FsHotWatch.IdleExit`.
        PressureIdleFloorMin: IdleExit.PressureFloorConfig
        /// macOS FSEvents coalescing latency in milliseconds, from the
        /// `fsEventsLatencyMs` key. The native `FSEventStreamCreate` batches
        /// filesystem events within this window before delivering them. Default
        /// 250. `0` is valid (no coalescing). Higher = more event coalescing and
        /// lower fseventsd load per change, at the cost of slightly higher
        /// change-to-rebuild latency. Only affects the macOS FSEvents watcher.
        FsEventsLatencyMs: int
        /// TransparentCompiler cache size factor, from `checker.cacheSizeFactor`.
        /// A positive integer; anything else is a `ConfigErrorException`. Absent →
        /// `Daemon.DefaultCheckerCacheSizeFactor` (FCS's own default, 100).
        CheckerCacheSizeFactor: int
        /// How many checks the daemon admits at once, from `checker.maxConcurrentChecks`.
        /// A positive integer; anything else is a `ConfigErrorException`. Absent →
        /// one per processor (`CheckConcurrency.processorCount`), resolved here so the
        /// daemon only ever sees a concrete bound.
        MaxConcurrentChecks: FsHotWatch.WorkScheduler.CheckConcurrency
        /// Run-level `beforeRun` hook, from the top-level
        /// `beforeRun` key. A shell command run ONCE at the very start of a
        /// `check`/`confirm` run — BEFORE the daemon is contacted — as a
        /// FAIL-CLOSED preflight: a non-zero exit aborts the run with exit 2 and
        /// runs no plugin work. DISTINCT from `tests.beforeRun`, which the daemon
        /// runs per test run inside the tests slot; this one brackets the WHOLE
        /// run. The first consumer, a large private downstream repository, uses it to
        /// acquire a box-wide gate-lock. Absent / `false` → None.
        BeforeRun: string option
        /// Run-level `afterRun` hook, from the top-level
        /// `afterRun` key. A shell command run ONCE at the END of a
        /// `check`/`confirm` run as a `finally` — it fires on success, on a red
        /// verdict, AND on abort (including SIGINT/SIGTERM). Its own exit code is
        /// BEST-EFFORT: a non-zero `afterRun` is logged loudly but NEVER changes
        /// the run's verdict (a lock-release hiccup must not flip green↔red). The
        /// first consumer uses it to release the gate-lock its `beforeRun`
        /// acquired. Absent / `false` → None.
        AfterRun: string option
        /// Timeout (seconds) bounding EACH run-level hook (`beforeRun`/`afterRun`),
        /// from the top-level `runHookTimeoutSec` key. Resolution chain: this →
        /// global `timeoutSec` → `DefaultGlobalTimeoutSec`; a run-level hook is
        /// ALWAYS bounded — even when the global timeout is disabled — because a
        /// lock hook that hangs forever is worse than the lock it guards. A
        /// `number` → Some; `false` / absent → None (fall through the chain),
        /// mirroring the global `timeoutSec` tristate.
        RunHookTimeoutSec: int option
        /// Which verbs the run-level hooks bracket, from the top-level
        /// `runHookCommands` key (e.g. `["confirm"]`). Absent → BOTH verbs.
        ///
        /// A verb not in this set runs completely unwrapped — no latch, no signal
        /// handlers, no shell-out — the same straight `action ()` taken when no
        /// hook is configured at all.
        ///
        /// An explicitly EMPTY array is legal and means "bracket nothing",
        /// consistent with the opt-out idiom the other run-hook keys already use;
        /// it is warned about at load, because silently un-gating is the dangerous
        /// direction.
        RunHookCommands: Set<RunHookCommand>
        /// Agent mode, from the top-level `agent` key: `true` renders every command's
        /// output for an agent, as `--agent` does, without anyone passing the flag.
        /// Absent / `false` / `null` → `false`. Precedence, resolved in the CLI
        /// (`Program.resolveAgentMode`): `--agent` / `--no-agent` > their env vars
        /// (`FS_HOT_WATCH_AGENT` / `FS_HOT_WATCH_NO_AGENT`) > this key > off.
        AgentMode: bool
    }

let private defaultConfig () =
    { Build =
        Some
            [ {| Command = "dotnet"
                 Args = "build"
                 BuildTemplate = None
                 DependsOn = []
                 TimeoutSec = None |} ]
      Format = Auto
      Lint = true
      Cache = NoCache
      CheckRecords = false
      OptionsRecords = false
      AnalyzerRecords = FsHotWatch.Analyzers.AnalyzeRecords.RecordMode.Default
      OptionsPortable = FsHotWatch.OptionsPortable.Mode.Off
      AfterVcsOperation = FsHotWatch.VcsQuiet.AfterVcsOperation.CheckUnasked
      Analyzers = None
      Tests = None
      FileCommands = []
      Preprocessors = []
      Coverage = []
      Exclude = []
      IncludeOutsideRepo = false
      LogDir = DefaultLogDir
      TimeoutSec = Some DefaultGlobalTimeoutSec
      IdleExitMin = IdleExit.IdleExitConfig.Absent
      PressureIdleFloorMin = IdleExit.PressureFloorConfig.Absent
      FsEventsLatencyMs = 250
      CheckerCacheSizeFactor = FsHotWatch.Daemon.Daemon.DefaultCheckerCacheSizeFactor
      MaxConcurrentChecks = FsHotWatch.WorkScheduler.CheckConcurrency.processorCount
      BeforeRun = None
      AfterRun = None
      RunHookTimeoutSec = None
      RunHookCommands = DefaultRunHookCommands
      AgentMode = false }

/// Raised when `.fshw.json` cannot be read, parsed, or validated.
/// Carries a user-facing message.
exception ConfigErrorException of message: string

/// The user-facing text of a JSON value in a config message: a string's contents,
/// otherwise its raw JSON (`5`, `false`, `{...}`).
let private describeValue (v: JsonElement) =
    if v.ValueKind = JsonValueKind.String then
        v.GetString()
    else
        v.GetRawText()

/// Refuse a value outside a key's enumerated set, naming the value and every
/// accepted one (`accepted` holds JSON literals: `"\"check\""`, `"true"`). An unknown
/// enumerated value is a `ConfigErrorException`, never a warning and a fall-back to the
/// default: a warning scrolls past inside a long gate, so a typo would silently select
/// behaviour the config never asked for.
let private refuseUnknown (key: string) (bad: string) (accepted: string list) : 'a =
    let choices = String.concat ", " accepted
    raise (ConfigErrorException $"%s{key}: unknown value '%s{bad}' — expected one of %s{choices}")

/// JSON string literals, for `refuseUnknown`'s accepted list.
let private jsonStrings (values: string list) = values |> List.map (sprintf "\"%s\"")

/// The top-level `agent` key of a parsed `.fshw.json`: `true` → on; `false` or `null`
/// → off; absent → `fallback`. Any other value, a string `"true"` included, is refused:
/// a mistyped mode must fail the load, not quietly render for the wrong reader.
let private parseAgentMode (root: JsonElement) (fallback: bool) : bool =
    match root.TryGetProperty "agent" with
    | false, _ -> fallback
    | true, v when v.ValueKind = JsonValueKind.True -> true
    | true, v when v.ValueKind = JsonValueKind.False || v.ValueKind = JsonValueKind.Null -> false
    | true, v -> refuseUnknown "agent" (describeValue v) [ "true"; "false" ]

/// Whether `.fshw.json`'s text sets `"agent": true`, for a command that renders without
/// loading the configuration (a root-level plugin passthrough). Empty, malformed or
/// invalid text reads as `false`: the next command that loads the configuration
/// refuses it with the full message.
let agentConfigured (configText: string) : bool =
    if String.IsNullOrWhiteSpace configText then
        false
    else
        try
            use doc = JsonDocument.Parse configText

            doc.RootElement.ValueKind = JsonValueKind.Object
            && parseAgentMode doc.RootElement false
        with _ ->
            false

/// A `weaveTests` value at `key`: `"sites"` or `"full"` (case-insensitive), else refused.
let private parseWeaveTests (key: string) (v: JsonElement) =
    let parsed =
        if v.ValueKind = JsonValueKind.String then
            FsHotWatch.TestPrune.TraceSettings.parseWeaveTests (v.GetString())
        else
            None

    match parsed with
    | Some weave -> weave
    | None -> refuseUnknown key (describeValue v) (jsonStrings [ "sites"; "full" ])

/// The edge sources `tests.selection.testScopedSources` accepts: the sources of the SQL
/// coupling edges, whose writer→reader coupling a test observes only by running the
/// writer when every test starts from its own database state.
let private testScopedSourceNames: string list =
    [ TestPrune.Sql.SqlCoupling.Source; TestPrune.Sql.SqlCoupling.SqlHydraSource ]

/// `tests.selection`: `{ "testScopedSources": [...] }` as the impact walk's policy. Every
/// malformed shape and every name outside `testScopedSourceNames` is a `ConfigErrorException`: a
/// typo must not fall back to following every edge, nor to some other policy.
let private parseSelection (v: JsonElement) : TestPrune.Domain.WalkPolicy =
    if v.ValueKind <> JsonValueKind.Object then
        raise (ConfigErrorException "tests.selection must be an object")

    for property in v.EnumerateObject() do
        if property.Name <> "testScopedSources" then
            raise (
                ConfigErrorException
                    $"tests.selection: unknown key '%s{property.Name}' — expected \"testScopedSources\""
            )

    match v.TryGetProperty("testScopedSources") with
    | true, sources when sources.ValueKind = JsonValueKind.Array ->
        let names =
            sources.EnumerateArray()
            |> Seq.map (fun source ->
                if source.ValueKind <> JsonValueKind.String then
                    raise (ConfigErrorException "tests.selection.testScopedSources must be an array of strings")

                let name = source.GetString()

                if not (List.contains name testScopedSourceNames) then
                    refuseUnknown "tests.selection.testScopedSources" name (jsonStrings testScopedSourceNames)

                name)
            |> Set.ofSeq

        { TestPrune.Domain.WalkPolicy.TestScopedSources = names }
    | true, _ -> raise (ConfigErrorException "tests.selection.testScopedSources must be an array")
    | _ -> TestPrune.Domain.WalkPolicy.FollowAll

/// One `tests.projects[]` entry. Every malformed value is a `ConfigErrorException`.
let private parseTestProject (p: JsonElement) : TestProjectConfig =
    let project =
        match p.TryGetProperty("project") with
        | true, v -> v.GetString()
        | _ -> "unknown"

    let command =
        match p.TryGetProperty("command") with
        | true, v -> v.GetString()
        | _ -> "dotnet"

    let args =
        match p.TryGetProperty("args") with
        | true, v -> v.GetString()
        | _ -> $"test --project %s{project}"

    let group =
        match p.TryGetProperty("group") with
        | true, v -> v.GetString()
        | _ -> "default"

    let env =
        match p.TryGetProperty("environment") with
        | true, envObj ->
            envObj.EnumerateObject()
            |> Seq.map (fun prop -> prop.Name, prop.Value.GetString())
            |> Seq.toList
        | _ -> []

    let filterTemplate =
        match p.TryGetProperty("filterTemplate") with
        | true, v -> Some(v.GetString())
        | _ -> None

    let classJoin =
        match p.TryGetProperty("classJoin") with
        | true, v -> v.GetString()
        | _ -> " "

    // `alwaysClasses`: classes every impact-filtered run includes.
    // Refused unless it is an array of non-blank strings: read as
    // "none", a typo would silently stop running the very tests the
    // key exists to keep running.
    let alwaysClasses =
        let key = $"tests.projects[%s{project}].alwaysClasses"

        match p.TryGetProperty("alwaysClasses") with
        | true, v when v.ValueKind = JsonValueKind.Array ->
            v.EnumerateArray()
            |> Seq.map (fun item ->
                if
                    item.ValueKind = JsonValueKind.String
                    && not (String.IsNullOrWhiteSpace(item.GetString()))
                then
                    item.GetString()
                else
                    refuseUnknown key (describeValue item) [ "a non-blank class name" ])
            |> Seq.distinct
            |> Seq.toList
        | true, v -> refuseUnknown key (describeValue v) [ "an array of class names" ]
        | false, _ -> []

    // `coverage` may be bool (collect + enforce together) or an
    // object. `collectForImpact` decouples TestPrune collection
    // from consumer-ratchet participation (`enabled`).
    let collectCoverage, coverage, coverageArgsTemplate =
        match p.TryGetProperty("coverage") with
        | true, v when v.ValueKind = JsonValueKind.False -> false, false, None
        | true, v when v.ValueKind = JsonValueKind.True -> true, true, None
        | true, v when v.ValueKind = JsonValueKind.Object ->
            let enabled =
                match v.TryGetProperty("enabled") with
                | true, e when e.ValueKind = JsonValueKind.False -> false
                | _ -> true

            let collectForImpact =
                match v.TryGetProperty("collectForImpact") with
                | true, e when e.ValueKind = JsonValueKind.True -> true
                | true, e when e.ValueKind = JsonValueKind.False -> false
                | _ -> enabled

            let tmpl =
                match v.TryGetProperty("argsTemplate") with
                | true, t when t.ValueKind = JsonValueKind.String -> Some(t.GetString())
                | _ -> None

            collectForImpact, enabled, tmpl
        | _ -> true, true, None

    // `runtimeSelection` (AUTOMATION-1645, AUTOMATION-1686, ADR-070): who decides what
    // runs for the files runtime coverage reached, and what is recorded beside the run.
    // Refused unless it parses: read as "runtime", a typo would silently drop the record or
    // the log it asked for. A mode that reads runtime coverage without deciding by it, on a
    // project that collects nothing for impact, is refused too: there would be nothing to
    // compute, log or record, so the declaration could not be honoured. "decide" and
    // "shadow" are the old spellings, kept as aliases for one release.
    let runtimeSelection =
        let key = $"tests.projects[%s{project}].runtimeSelection"

        let accepted =
            jsonStrings [ "runtime"; "runtime/record-static"; "static/log-runtime" ]

        let needingCoverage (value: string) mode =
            if collectCoverage then
                mode
            else
                raise (
                    ConfigErrorException
                        $"%s{key}: \"%s{value}\" needs runtime coverage collected for impact, and this project collects none (`coverage` is false, or `coverage.collectForImpact` is false)"
                )

        match p.TryGetProperty("runtimeSelection") with
        | false, _ -> FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.RuntimeDecides
        | true, v when v.ValueKind = JsonValueKind.String ->
            match v.GetString() with
            | "runtime"
            | "decide" -> FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.RuntimeDecides
            | "runtime/record-static" as value ->
                needingCoverage value FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.RuntimeDecidesStaticRecorded
            | "static/log-runtime"
            | "shadow" as value ->
                needingCoverage value FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.StaticDecidesRuntimeLogged
            | other -> refuseUnknown key other accepted
        | true, v -> refuseUnknown key (describeValue v) accepted

    let timeoutSec =
        match p.TryGetProperty("timeoutSec") with
        | true, t when t.ValueKind = JsonValueKind.Number -> Some(t.GetInt32())
        | _ -> None

    // `nameHungTests`: ask xUnit for long-running reports so a killed host names its hung
    // test. Refused unless a boolean: read as "off", a typo would silently drop the very
    // name the key exists to get.
    let nameHungTests =
        match p.TryGetProperty("nameHungTests") with
        | true, v when v.ValueKind = JsonValueKind.True -> true
        | true, v when v.ValueKind = JsonValueKind.False -> false
        | true, v -> refuseUnknown $"tests.projects[%s{project}].nameHungTests" (describeValue v) [ "true"; "false" ]
        | false, _ -> false

    // `weight`: how heavily this project's test host is charged for its process slot
    // (AUTOMATION-1299, ADR-053). Refused unless a positive finite number: read as 1, a typo
    // would silently drop the declaration the key exists to make.
    let weight =
        match p.TryGetProperty("weight") with
        | false, _ -> 1.0
        | true, v when
            v.ValueKind = JsonValueKind.Number
            && v.GetDouble() > 0.0
            && Double.IsFinite(v.GetDouble())
            ->
            v.GetDouble()
        | true, v ->
            raise (
                ConfigErrorException
                    $"tests.projects[%s{project}].weight: '%s{describeValue v}' is not a weight; expected a number greater than 0"
            )

    // `reportVerificationFormat`: how fshw obtains the structured
    // test report the verdict is derived from. Absent → AutoDetect.
    let reportVerificationFormat =
        let refuse (v: JsonElement) =
            refuseUnknown
                $"tests.projects[%s{project}].reportVerificationFormat"
                (describeValue v)
                (jsonStrings [ "auto"; "autodetect"; "detect"; "ctrf"; "off"; "none"; "disabled"; "false" ])

        match p.TryGetProperty("reportVerificationFormat") with
        | true, v when v.ValueKind = JsonValueKind.String ->
            match v.GetString().ToLowerInvariant() with
            | "ctrf" -> Ctrf
            | "auto"
            | "autodetect"
            | "detect" -> AutoDetect
            | "off"
            | "none"
            | "disabled"
            | "false" -> Disabled
            | _ -> refuse v
        | true, v when v.ValueKind <> JsonValueKind.Null -> refuse v
        | _ -> AutoDetect

    // `traces`: every project takes part in `tests.traces`
    // recording unless it says `"traces": false`. An object takes
    // part and may set the project's own `weaveTests`. Any other
    // value is refused: read as "take part", a typo'd object would
    // silently record with a weave the config never asked for.
    let traces, traceWeave =
        let key = $"tests.projects[%s{project}].traces"

        match p.TryGetProperty("traces") with
        | false, _ -> true, None
        | true, t when t.ValueKind = JsonValueKind.True -> true, None
        | true, t when t.ValueKind = JsonValueKind.False -> false, None
        | true, t when t.ValueKind = JsonValueKind.Object ->
            let weave =
                t.EnumerateObject()
                |> Seq.map (fun prop ->
                    match prop.Name with
                    | "weaveTests" -> parseWeaveTests $"%s{key}.weaveTests" prop.Value
                    | other ->
                        raise (ConfigErrorException $"%s{key}: unknown key '%s{other}' — expected only \"weaveTests\""))
                |> Seq.tryLast

            true, weave
        | true, t -> refuseUnknown key (describeValue t) [ "true"; "false"; "{ \"weaveTests\": \"sites\" | \"full\" }" ]

    // `evidence`: how far this project's runtime reads reach, for the
    // test-evidence key. TestPrune reads it itself
    // (`TestEvidenceKey.configsOf`); refused HERE, at load, so a narrowing
    // nobody can honour is never silently the default.
    let evidence =
        match p.TryGetProperty("evidence") with
        | true, e -> Some e
        | false, _ -> None

    match FsHotWatch.TestEvidenceKey.parseConfig evidence with
    | Result.Ok _ -> ()
    | Result.Error e -> raise (ConfigErrorException $"tests.projects[%s{project}].%s{e}")

    // `starvation`: a timeout is re-run once, as a whole project under measured CPU
    // starvation or test by test (`Starvation.Declared`). Refused unless it parses: a typo read as "no declaration"
    // would silently report every starved timeout red, the defect it exists to fix.
    let starvation =
        match p.TryGetProperty("starvation") with
        | false, _ -> None
        | true, v ->
            match FsHotWatch.TestPrune.Starvation.Declared.parse $"tests.projects[%s{project}].starvation" v with
            | Result.Ok declared -> Some declared
            | Result.Error e -> raise (ConfigErrorException e)

    // `checkSkipClasses`: refused unless the whole declaration parses — a skip
    // nobody can honour is never silently "run everything".
    let checkSkip =
        match FsHotWatch.TestPrune.CheckSkip.parse project p with
        | Result.Ok skip -> skip
        | Result.Error e -> raise (ConfigErrorException e)

    { Project = project
      Command = command
      Args = args
      Group = group
      Environment = env
      FilterTemplate = filterTemplate
      ClassJoin = classJoin
      CollectCoverage = collectCoverage
      Coverage = coverage
      CoverageArgsTemplate = coverageArgsTemplate
      RuntimeSelection = runtimeSelection
      TimeoutSec = timeoutSec
      ReportVerificationFormat = reportVerificationFormat
      AlwaysClasses = alwaysClasses
      Traces = traces
      TraceWeave = traceWeave
      Starvation = starvation
      CheckSkip = checkSkip
      NameHungTests = nameHungTests
      Weight = weight }

/// A record flag as `variable` overrides it: `1`/`true` on, `0`/`false` off, anything else
/// the configured value. So one daemon can be measured with it on without editing a tracked
/// `.fshw.json`.
let private resolveRecordFlag (variable: string) (configured: bool) (env: string -> string) : bool =
    match env variable with
    | "1"
    | "true" -> true
    | "0"
    | "false" -> false
    | _ -> configured

/// Whether check records run (ADR-059 §17): `FSHW_CHECK_RECORDS` overrides `checkRecords`.
let resolveCheckRecords (configured: bool) (env: string -> string) : bool =
    resolveRecordFlag "FSHW_CHECK_RECORDS" configured env

/// Whether options records run (ADR-059 §18): `FSHW_OPTIONS_RECORDS` overrides `optionsRecords`.
let resolveOptionsRecords (configured: bool) (env: string -> string) : bool =
    resolveRecordFlag "FSHW_OPTIONS_RECORDS" configured env

/// Whether analyses are filed as `analyze` records, and answered from (AUTOMATION-1585):
/// `FSHW_ANALYZER_RECORDS` (`off`, `shadow`, `on`) overrides `analyzerRecords`; any other
/// value leaves the configured mode.
let resolveAnalyzerRecords
    (configured: FsHotWatch.Analyzers.AnalyzeRecords.RecordMode)
    (env: string -> string)
    : FsHotWatch.Analyzers.AnalyzeRecords.RecordMode =
    match env "FSHW_ANALYZER_RECORDS" with
    | null -> configured
    | value ->
        FsHotWatch.Analyzers.AnalyzeRecords.RecordMode.tryParse value
        |> Option.defaultValue configured

/// The portable options mode (AUTOMATION-1602 (b)): `FSHW_OPTIONS_PORTABLE` (`off` or `shadow`)
/// overrides `optionsRecordsPortable`; any other value keeps it.
let resolveOptionsPortable (configured: FsHotWatch.OptionsPortable.Mode) (env: string -> string) =
    match env "FSHW_OPTIONS_PORTABLE" with
    | null -> configured
    | value ->
        FsHotWatch.OptionsPortable.Mode.tryParse (value.Trim().ToLowerInvariant())
        |> Option.defaultValue configured

/// Whether the format preprocessor files its records (AUTOMATION-1436), ON unless
/// `FSHW_FORMAT_RECORDS` turns it off. Unlike check and options records it has no config
/// key: a record only says "the pinned tool left these bytes unchanged", and the variable
/// exists to measure a restart with and without it.
let resolveFormatRecords (configured: bool) (env: string -> string) : bool =
    resolveRecordFlag "FSHW_FORMAT_RECORDS" configured env

/// Parse a JSON string into a DaemonConfiguration, using defaults for missing fields.
/// The top-level keys `.fshw.json` may carry. Read by `parseConfig`, except `verdictInputs`
/// (`VerdictInputs`), `repositoryHost` (`RepositoryHostMode`) and `testRowsLog`
/// (`TestRowsLog.Retention`, read where the outcome store opens), which other readers own; this
/// still refuses a `testRowsLog` they would not read.
let internal KnownTopLevelKeys =
    set
        [ "afterRun"
          FsHotWatch.VcsQuiet.AfterVcsOperation.ConfigKey
          "agent"
          "analyzerRecords"
          "analyzers"
          "beforeRun"
          "build"
          "cache"
          "checkRecords"
          "checker"
          "coverage"
          "exclude"
          "fileCommands"
          "format"
          "fsEventsLatencyMs"
          "idleExitMin"
          "includeOutsideRepo"
          "lint"
          "logDir"
          "optionsRecords"
          "optionsRecordsPortable"
          "preprocessors"
          "pressureIdleFloorMin"
          "repositoryHost"
          "runHookCommands"
          "runHookTimeoutSec"
          "tests"
          "testRowsLog"
          "timeoutSec"
          "verdictInputs" ]

/// Refuse a top-level key nothing reads. Ignoring one let a typo switch configuration off
/// silently: `"test"` for `"tests"` configured no tests, and a check ran none and went
/// green. A key starting with `_` is a comment and `$schema` an editor hint; neither is
/// configuration.
let private refuseUnknownTopLevelKeys (root: JsonElement) =
    if root.ValueKind = JsonValueKind.Object then
        for property in root.EnumerateObject() do
            let name = property.Name

            if
                not (
                    name.StartsWith("_", StringComparison.Ordinal)
                    || name = "$schema"
                    || KnownTopLevelKeys.Contains name
                )
            then
                let expected = KnownTopLevelKeys |> Set.toList |> String.concat ", "

                raise (
                    ConfigErrorException
                        $"unknown top-level key '%s{name}' — expected one of %s{expected} (a key starting with _ is a comment)"
                )

let parseConfig (json: string) (defaults: DaemonConfiguration) : DaemonConfiguration =
    use doc = JsonDocument.Parse(json)
    let root = doc.RootElement
    refuseUnknownTopLevelKeys root

    match FsHotWatch.TestRowsLog.Retention.parse json with
    | Result.Error why -> raise (ConfigErrorException why)
    | Result.Ok _ -> ()

    let parseBuildEntry (v: JsonElement) =
        let cmd =
            match v.TryGetProperty("command") with
            | true, c -> c.GetString()
            | _ -> "dotnet"

        let args =
            match v.TryGetProperty("args") with
            | true, a -> a.GetString()
            | _ -> "build"

        let buildTemplate =
            match v.TryGetProperty("buildTemplate") with
            | true, t -> Some(t.GetString())
            | _ -> None

        let dependsOn =
            match v.TryGetProperty("dependsOn") with
            | true, arr -> arr.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> Seq.toList
            | _ -> []

        let timeoutSec =
            match v.TryGetProperty("timeoutSec") with
            | true, t when t.ValueKind = JsonValueKind.Number -> Some(t.GetInt32())
            | _ -> None

        {| Command = cmd
           Args = args
           BuildTemplate = buildTemplate
           DependsOn = dependsOn
           TimeoutSec = timeoutSec |}

    let build =
        match root.TryGetProperty("build") with
        | true, v when v.ValueKind = JsonValueKind.False -> Some []
        | true, v when v.ValueKind = JsonValueKind.Object -> Some [ parseBuildEntry v ]
        | true, v when v.ValueKind = JsonValueKind.Array ->
            Some(v.EnumerateArray() |> Seq.map parseBuildEntry |> Seq.toList)
        | _ -> defaults.Build

    let format =
        let refuse (v: JsonElement) =
            refuseUnknown
                "format"
                (describeValue v)
                (jsonStrings [ "check"; "auto"; "off"; "false" ] @ [ "true"; "false" ])

        match root.TryGetProperty("format") with
        | true, v when v.ValueKind = JsonValueKind.String ->
            match v.GetString().ToLowerInvariant() with
            | "check" -> Check
            | "auto" -> Auto
            | "off"
            | "false" -> Off
            | _ -> refuse v
        | true, v when v.ValueKind = JsonValueKind.True -> Auto
        | true, v when v.ValueKind = JsonValueKind.False -> Off
        | true, v when v.ValueKind <> JsonValueKind.Null -> refuse v
        | _ -> Auto

    let lint =
        match root.TryGetProperty("lint") with
        | true, v -> v.GetBoolean()
        | _ -> true

    let checkRecords =
        match root.TryGetProperty("checkRecords") with
        | true, v when v.ValueKind = JsonValueKind.True -> true
        | true, v when v.ValueKind = JsonValueKind.False || v.ValueKind = JsonValueKind.Null -> false
        | true, v -> raise (ConfigErrorException $"checkRecords: %s{describeValue v} is not true or false")
        | false, _ -> false

    let optionsRecords =
        match root.TryGetProperty("optionsRecords") with
        | true, v when v.ValueKind = JsonValueKind.True -> true
        | true, v when v.ValueKind = JsonValueKind.False || v.ValueKind = JsonValueKind.Null -> false
        | true, v -> raise (ConfigErrorException $"optionsRecords: %s{describeValue v} is not true or false")
        | false, _ -> false

    let analyzerRecords =
        match root.TryGetProperty("analyzerRecords") with
        | true, v when v.ValueKind = JsonValueKind.String ->
            match FsHotWatch.Analyzers.AnalyzeRecords.RecordMode.tryParse (v.GetString()) with
            | Some mode -> mode
            | None ->
                raise (
                    ConfigErrorException $"analyzerRecords: %s{describeValue v} is not \"off\", \"shadow\" or \"on\""
                )
        | true, v when v.ValueKind = JsonValueKind.Null -> FsHotWatch.Analyzers.AnalyzeRecords.RecordMode.Default
        | true, v ->
            raise (ConfigErrorException $"analyzerRecords: %s{describeValue v} is not \"off\", \"shadow\" or \"on\"")
        | false, _ -> FsHotWatch.Analyzers.AnalyzeRecords.RecordMode.Default

    let optionsPortable =
        match root.TryGetProperty("optionsRecordsPortable") with
        | true, v when v.ValueKind = JsonValueKind.Null -> FsHotWatch.OptionsPortable.Mode.Off
        | true, v when v.ValueKind = JsonValueKind.String ->
            match v.GetString() with
            | "on" ->
                raise (
                    ConfigErrorException
                        "optionsRecordsPortable: \"on\" is not built yet: options records replay across checkouts only once the shadow has earned it (AUTOMATION-1602); use \"shadow\""
                )
            | text ->
                match FsHotWatch.OptionsPortable.Mode.tryParse text with
                | Some mode -> mode
                | None ->
                    raise (
                        ConfigErrorException $"optionsRecordsPortable: %s{describeValue v} is not \"off\" or \"shadow\""
                    )
        | true, v ->
            raise (ConfigErrorException $"optionsRecordsPortable: %s{describeValue v} is not \"off\" or \"shadow\"")
        | false, _ -> FsHotWatch.OptionsPortable.Mode.Off

    // Two named behaviours, never a bool: `true` would not say which one it turns on.
    let afterVcsOperation =
        let key = FsHotWatch.VcsQuiet.AfterVcsOperation.ConfigKey

        match root.TryGetProperty key with
        | false, _ -> FsHotWatch.VcsQuiet.AfterVcsOperation.CheckUnasked
        | true, v ->
            let parsed =
                if v.ValueKind = JsonValueKind.String then
                    FsHotWatch.VcsQuiet.AfterVcsOperation.tryParse (v.GetString())
                else
                    None

            match parsed with
            | Some setting -> setting
            | None ->
                refuseUnknown
                    key
                    (describeValue v)
                    (FsHotWatch.VcsQuiet.AfterVcsOperation.spellings |> List.map fst |> jsonStrings)

    let cache =
        let refuse (detail: string) =
            raise (ConfigErrorException $"cache: %s{detail}")

        let refuseValue (v: JsonElement) =
            refuseUnknown
                "cache"
                (describeValue v)
                (jsonStrings [ "memory"; "none"; "false" ] @ [ "true"; "false"; "{ ... }" ])

        let globs (settings: JsonElement) (name: string) =
            match settings.TryGetProperty name with
            | true, v when v.ValueKind = JsonValueKind.Array ->
                v.EnumerateArray()
                |> Seq.map (fun e ->
                    if e.ValueKind = JsonValueKind.String then
                        e.GetString()
                    else
                        refuse $"%s{name} must be a list of glob strings")
                |> Seq.toList
            | true, _ -> refuse $"%s{name} must be a list of glob strings, e.g. [\"src/Libs/\"]"
            | false, _ -> []

        match root.TryGetProperty("cache") with
        | true, v when v.ValueKind = JsonValueKind.False -> NoCache
        | true, v when v.ValueKind = JsonValueKind.True -> InMemory defaultInMemoryCache
        | true, v when v.ValueKind = JsonValueKind.Object ->
            let maxEntries =
                match v.TryGetProperty "maxEntries" with
                | false, _ -> CacheSize.All
                | true, m when m.ValueKind = JsonValueKind.String && m.GetString() = "all" -> CacheSize.All
                | true, m when m.ValueKind = JsonValueKind.Number ->
                    match m.TryGetInt32() with
                    | true, n when n > 0 -> CacheSize.Entries n
                    | _ -> refuse "maxEntries must be a positive whole number or \"all\""
                | true, _ -> refuse "maxEntries must be a positive whole number or \"all\""

            let scope =
                match v.TryGetProperty "scope" with
                | false, _ -> CacheScope.AllCheckouts
                | true, s when s.ValueKind = JsonValueKind.String ->
                    match s.GetString() with
                    | "all" -> CacheScope.AllCheckouts
                    | "default-workspace" -> CacheScope.DefaultWorkspaceOnly
                    | other -> refuse $"scope '%s{other}' is not \"all\" or \"default-workspace\""
                | true, _ -> refuse "scope must be \"all\" or \"default-workspace\""

            // `{"landHost": "<host>"}`: the host whose lands file the alternative-upstreams records.
            let nightlyShadow () =
                match v.TryGetProperty "nightlyShadow" with
                | false, _ -> FsHotWatch.InMemoryCheckCache.NightlyShadow.Off
                | true, n when n.ValueKind = JsonValueKind.Object ->
                    match n.TryGetProperty "landHost" with
                    | true, h when h.ValueKind = JsonValueKind.String && h.GetString() <> "" ->
                        FsHotWatch.InMemoryCheckCache.NightlyShadow.OnLandHost(h.GetString())
                    | _ -> refuse "nightlyShadow.landHost must name the land host, e.g. \"build-box\""
                | true, _ -> refuse "nightlyShadow must be an object: {\"landHost\": \"<host>\"}"

            let referencesKey =
                match v.TryGetProperty "referencesKey" with
                | false, _ -> FsHotWatch.InMemoryCheckCache.ReferencesKey.Off
                | true, k when k.ValueKind = JsonValueKind.String ->
                    match k.GetString() with
                    | "off" -> FsHotWatch.InMemoryCheckCache.ReferencesKey.Off
                    | "shadow" -> FsHotWatch.InMemoryCheckCache.ReferencesKey.Shadow(nightlyShadow ())
                    // Serving from it is not built: nothing else may start a daemon.
                    | other -> refuse $"referencesKey '%s{other}' is not \"off\" or \"shadow\""
                | true, _ -> refuse "referencesKey must be \"off\" or \"shadow\""

            // AUTOMATION-1816 step 2b exists only inside the references key's shadow: a
            // nightlyShadow beside any other referencesKey compares nothing, so it is refused.
            match referencesKey, v.TryGetProperty "nightlyShadow" with
            | FsHotWatch.InMemoryCheckCache.ReferencesKey.Off, (true, _) ->
                refuse "nightlyShadow needs referencesKey \"shadow\": it compares what that shadow would have served"
            | _ -> ()

            InMemory
                { MaxEntries = maxEntries
                  Scope = scope
                  Include = globs v "include"
                  Exclude = globs v "exclude"
                  ReferencesKey = referencesKey }
        | true, v when v.ValueKind = JsonValueKind.String ->
            match v.GetString().ToLowerInvariant() with
            | "memory" -> InMemory defaultInMemoryCache
            | "none"
            | "false" -> NoCache
            | ("file" | "jj") as removed ->
                // FAIL, don't warn — see `CacheBackendConfig` for why the backend is
                // gone. A warning here scrolled past inside a 10-minute gate, so the
                // dead key survived in a real repo's `.fshw.json` for weeks.
                raise (
                    ConfigErrorException(
                        $"cache: '%s{removed}' has been REMOVED — the on-disk FCS check cache could never "
                        + "produce a hit (FCS results aren't serializable, so every lookup returned ParseOnly, "
                        + "which the check pipeline treats as a miss) and only wrote dead JSON. It was already "
                        + "behaving as no cache at all. Fix .fshw.json: delete the \"cache\" key, or set "
                        + "\"cache\": \"memory\" for a real (in-process) cache."
                    )
                )
            | _ -> refuseValue v
        | true, v when v.ValueKind <> JsonValueKind.Null -> refuseValue v
        | _ -> defaults.Cache

    let analyzers =
        match root.TryGetProperty("analyzers") with
        | true, v ->
            let paths =
                match v.TryGetProperty("paths") with
                | true, arr -> arr.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> Seq.toList
                | _ -> []

            let failOnSeverity =
                match v.TryGetProperty("failOnSeverity") with
                | true, s when s.ValueKind = JsonValueKind.Null -> DiagnosticSeverity.Hint
                | true, s ->
                    let fromConfig =
                        if s.ValueKind = JsonValueKind.String then
                            match s.GetString() with
                            | "error"
                            | "warning"
                            | "info"
                            | "hint" as str -> DiagnosticSeverity.fromString str
                            | _ -> None
                        else
                            None

                    match fromConfig with
                    | Some severity -> severity
                    | None ->
                        refuseUnknown
                            "analyzers.failOnSeverity"
                            (describeValue s)
                            (jsonStrings [ "error"; "warning"; "info"; "hint" ])
                | _ -> DiagnosticSeverity.Hint

            let bootstrapHints =
                match v.TryGetProperty("bootstrapHints") with
                | true, hints when hints.ValueKind = JsonValueKind.Object ->
                    hints.EnumerateObject()
                    |> Seq.map (fun hint ->
                        if not (List.contains hint.Name paths) then
                            raise (
                                ConfigErrorException(
                                    $"analyzers.bootstrapHints names '%s{hint.Name}', which is not an analyzers.paths entry \
                                      — a hint for an unconfigured path could never be shown"
                                )
                            )

                        match hint.Value.ValueKind with
                        | JsonValueKind.String when not (String.IsNullOrWhiteSpace(hint.Value.GetString())) ->
                            hint.Name, hint.Value.GetString()
                        | _ ->
                            raise (
                                ConfigErrorException(
                                    $"analyzers.bootstrapHints['%s{hint.Name}'] must be a non-blank string command"
                                )
                            ))
                    |> Map.ofSeq
                | true, hints when hints.ValueKind = JsonValueKind.Null -> Map.empty
                | true, _ -> raise (ConfigErrorException "analyzers.bootstrapHints must be an object of path → command")
                | _ -> Map.empty

            // `scope`: { "<configured path>": { "include" | "exclude": [globs] } } — which
            // files that path's analyzers run on. Exactly one key per path, a non-empty list of
            // strings, and only for a path `paths` configures: anything else is refused, since
            // a typo read as "no scope" would run a set on code it was never written for.
            let scopes =
                match v.TryGetProperty("scope") with
                | true, scope when scope.ValueKind = JsonValueKind.Object ->
                    scope.EnumerateObject()
                    |> Seq.map (fun entry ->
                        let refuse (why: string) =
                            raise (ConfigErrorException $"analyzers.scope['%s{entry.Name}'] %s{why}")

                        if not (List.contains entry.Name paths) then
                            refuse "names a path that is not an analyzers.paths entry"

                        let globsOf (list: JsonElement) =
                            if list.ValueKind <> JsonValueKind.Array then
                                refuse "must hold a list of glob strings"

                            let globs =
                                list.EnumerateArray()
                                |> Seq.map (fun glob ->
                                    if glob.ValueKind = JsonValueKind.String then
                                        glob.GetString()
                                    else
                                        refuse "must hold a list of glob strings")
                                |> Seq.toList

                            if globs.IsEmpty then
                                refuse "must name at least one glob"

                            globs

                        let keys =
                            if entry.Value.ValueKind = JsonValueKind.Object then
                                entry.Value.EnumerateObject() |> Seq.toList
                            else
                                []

                        match keys with
                        | [ only ] when only.Name = "include" ->
                            entry.Name, FsHotWatch.Analyzers.AnalyzersPlugin.Include(globsOf only.Value)
                        | [ only ] when only.Name = "exclude" ->
                            entry.Name, FsHotWatch.Analyzers.AnalyzersPlugin.Exclude(globsOf only.Value)
                        | _ -> refuse "must be an object with exactly one of \"include\" or \"exclude\"")
                    |> Map.ofSeq
                | true, scope when scope.ValueKind = JsonValueKind.Null -> Map.empty
                | true, _ -> raise (ConfigErrorException "analyzers.scope must be an object of path → scope")
                | _ -> Map.empty

            if paths.IsEmpty then
                None
            else
                Some
                    {| Paths = paths
                       FailOnSeverity = failOnSeverity
                       BootstrapHints = bootstrapHints
                       Scopes = scopes |}
        | _ -> None

    let tests =
        match root.TryGetProperty("tests") with
        | true, v ->
            // a STRING (one step, back-compatible) or an ARRAY
            // of steps. The array form is what makes per-step attribution
            // possible at all — a single `a && b && c` string is one opaque
            // process to the runner, so when it dies there is nothing to name.
            let beforeRun =
                match v.TryGetProperty("beforeRun") with
                | true, br when br.ValueKind = JsonValueKind.Array ->
                    let steps =
                        br.EnumerateArray()
                        |> Seq.map (fun e ->
                            if e.ValueKind = JsonValueKind.String then
                                e.GetString()
                            else
                                refuseUnknown "tests.beforeRun[]" (describeValue e) [ "a command string" ])
                        |> Seq.filter (fun c -> not (String.IsNullOrWhiteSpace c))
                        |> Seq.toList

                    if steps.IsEmpty then None else Some steps
                | true, br when br.ValueKind = JsonValueKind.String -> Some [ br.GetString() ]
                | true, br when br.ValueKind = JsonValueKind.False || br.ValueKind = JsonValueKind.Null -> None
                // Any other shape used to read as no hook, and the steps it named never ran.
                | true, br ->
                    refuseUnknown
                        "tests.beforeRun"
                        (describeValue br)
                        [ "a command string"; "an array of command strings"; "false" ]
                | _ -> None

            let extensions =
                match v.TryGetProperty("extensions") with
                | true, arr when arr.ValueKind = JsonValueKind.Array ->
                    arr.EnumerateArray()
                    |> Seq.map (fun e ->
                        let requiredNonBlank (propertyName: string) =
                            match e.TryGetProperty(propertyName) with
                            | true, value when value.ValueKind = JsonValueKind.String ->
                                let parsed = value.GetString()

                                if String.IsNullOrWhiteSpace(parsed) then
                                    raise (
                                        ConfigErrorException($"tests.extensions.%s{propertyName} must be non-blank")
                                    )

                                parsed
                            | _ -> raise (ConfigErrorException($"tests.extensions.%s{propertyName} is required"))

                        match (requiredNonBlank "type").ToLowerInvariant() with
                        | "falco" ->
                            FalcoExtension
                                { Project = requiredNonBlank "project"
                                  TestDir = requiredNonBlank "testDir" }
                        | "sql" -> SqlExtension
                        | "sql-hydra"
                        | "sqlhydra" ->
                            SqlHydraExtension { GeneratedModulePrefix = requiredNonBlank "generatedModulePrefix" }
                        | "named-dispatch" -> NamedDispatchExtension
                        | other -> raise (ConfigErrorException($"tests.extensions has unknown type '%s{other}'")))
                    |> Seq.toList
                | true, _ -> raise (ConfigErrorException("tests.extensions must be an array"))
                | _ -> []

            let selection =
                match v.TryGetProperty("selection") with
                | true, value -> parseSelection value
                | _ -> TestPrune.Domain.WalkPolicy.FollowAll

            let projects =
                match v.TryGetProperty("projects") with
                | true, arr -> arr.EnumerateArray() |> Seq.map parseTestProject |> Seq.toList
                | _ -> []

            // Results, CTRF paths and every selection map are keyed by project name, so
            // of two entries with one name the first result won: a passing entry hid a
            // failing one.
            match projects |> List.countBy _.Project |> List.filter (fun (_, n) -> n > 1) with
            | [] -> ()
            | duplicates ->
                let names = duplicates |> List.map (fst >> sprintf "'%s'") |> String.concat ", "

                raise (
                    ConfigErrorException
                        $"tests.projects: %s{names} named by more than one entry — each project may appear once (results and reports are keyed by its name)"
                )

            // `tests.excluded` — first-class, and the only
            // sanctioned way a solution test project may be outside the gate's
            // scope. Parsed by `SolutionScope.exclusionsOf`, the same function the
            // verdict writer reads them with, so the config that is VALIDATED and
            // the config that is RECORDED cannot be two different readings.
            let excluded = SolutionScope.exclusionsOf v

            let solution =
                match v.TryGetProperty("solution") with
                | true, s when s.ValueKind = JsonValueKind.String -> Some(s.GetString())
                | _ -> None

            let coverageDir =
                match v.TryGetProperty("coverageDir") with
                | true, cd when cd.ValueKind = JsonValueKind.String -> cd.GetString()
                | _ -> "coverage"

            // `tests.dependsOn`: repo-root-relative globs naming external inputs
            // (DB migrations, generated files, schemas) that test-prune's
            // symbol-diff can't see. Mirrors `build.dependsOn`'s string-array
            // shape. Absent → []  (no salt; cache behaves exactly as before).
            let dependsOn =
                match v.TryGetProperty("dependsOn") with
                | true, arr when arr.ValueKind = JsonValueKind.Array ->
                    arr.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> Seq.toList
                | _ -> []

            // `tests.traces`: opt-in per-test trace recording. Absent or `record: off` → None (off,
            // byte-for-byte today's behaviour). An unknown `record` value is a
            // ConfigErrorException: a typo would otherwise switch tracing off unnoticed.
            let traces =
                match v.TryGetProperty("traces") with
                | true, t when t.ValueKind = JsonValueKind.Object ->
                    let str (name: string) =
                        match t.TryGetProperty(name) with
                        | true, s when s.ValueKind = JsonValueKind.String -> Some(s.GetString())
                        | _ -> None

                    let strs (name: string) =
                        match t.TryGetProperty(name) with
                        | true, arr when arr.ValueKind = JsonValueKind.Array ->
                            arr.EnumerateArray()
                            |> Seq.filter (fun e -> e.ValueKind = JsonValueKind.String)
                            |> Seq.map (fun e -> e.GetString())
                            |> Seq.toList
                        | _ -> []

                    // An unknown `weaveTests` is refused like an unknown `record`, even when
                    // nothing records: read as the default, a typo'd "full" would record call
                    // sites only, unnoticed.
                    let weaveTests =
                        match t.TryGetProperty("weaveTests") with
                        | false, _ -> FsHotWatch.TestPrune.WeaveTestSites
                        | true, w -> parseWeaveTests "tests.traces.weaveTests" w

                    let verifyTimeoutSec =
                        match t.TryGetProperty("verifyTimeoutSec") with
                        | true, n when n.ValueKind = JsonValueKind.Number -> n.GetInt32()
                        | _ -> FsHotWatch.TestPrune.TraceSettings.DefaultVerifyTimeoutSec

                    // `record` and `select` together: `record` off is no settings at all, and
                    // an unknown value (including `select: live`, which this release does not
                    // implement) or a shadow selection without recording is refused.
                    match FsHotWatch.TestPrune.TraceSettings.parseRecording (str "record") (str "select") with
                    | Result.Error why -> raise (ConfigErrorException why)
                    | Ok None -> None
                    | Ok(Some(record, select)) ->
                        let settings: FsHotWatch.TestPrune.TraceSettings =
                            { Select = select
                              Record = record
                              DbPath = str "db" |> Option.defaultValue FsHotWatch.TestPrune.TraceSettings.DefaultDbPath
                              WeaveTests = weaveTests
                              FingerprintInputs = strs "fingerprintInputs"
                              FingerprintEnv = strs "fingerprintEnv"
                              VerifyTimeoutSec = verifyTimeoutSec
                              ShadowDbPath = str "shadowDb" }

                        Some settings
                | _ -> None

            // `tests.runOn`: an unknown value is refused, not read as the default — a typo
            // would otherwise launch the runs the setting exists to hold.
            let runOn =
                match v.TryGetProperty("runOn") with
                | false, _ -> TestRunTrigger.OnChange
                | true, r when r.ValueKind = JsonValueKind.String && r.GetString() = "change" -> TestRunTrigger.OnChange
                | true, r when r.ValueKind = JsonValueKind.String && r.GetString() = "request" ->
                    TestRunTrigger.OnRequest
                | true, r -> refuseUnknown "tests.runOn" (describeValue r) (jsonStrings [ "change"; "request" ])

            // `tests.maxParallelProjects`: at most this many test groups run at once,
            // longest-expected first. Absent → every group at once, as before the option.
            // Anything but a positive whole number is refused: read as "unbounded", a
            // typo would silently bring back the load the setting exists to cap.
            let maxParallelProjects =
                let refuse (n: JsonElement) =
                    raise (
                        ConfigErrorException
                            $"tests.maxParallelProjects must be a whole number of at least 1, got %s{n.GetRawText()}"
                    )

                match v.TryGetProperty("maxParallelProjects") with
                | false, _ -> None
                | true, n when n.ValueKind = JsonValueKind.Number ->
                    match n.TryGetInt32() with
                    | true, cap when cap >= 1 -> Some cap
                    | _ -> refuse n
                | true, n -> refuse n

            // `tests.restartFromBoxBaseline`: a checkout with no full pass of its own restarts
            // from the box's retained green baseline (AUTOMATION-1793 step 2). Off unless set;
            // anything but a boolean is refused, so a typo never switches it on or off unseen.
            let restartFrom =
                match v.TryGetProperty("restartFromBoxBaseline") with
                | false, _ -> FsHotWatch.TestPrune.RestartBaselines.OwnCheckoutOnly
                | true, b when b.ValueKind = JsonValueKind.True ->
                    FsHotWatch.TestPrune.RestartBaselines.RetainedBoxBaselines
                | true, b when b.ValueKind = JsonValueKind.False ->
                    FsHotWatch.TestPrune.RestartBaselines.OwnCheckoutOnly
                | true, b -> refuseUnknown "tests.restartFromBoxBaseline" (describeValue b) [ "true"; "false" ]

            if projects.IsEmpty then
                None
            else
                Some
                    {| BeforeRun = beforeRun
                       Extensions = extensions
                       Selection = selection
                       Projects = projects
                       Excluded = excluded
                       Solution = solution
                       CoverageDir = coverageDir
                       DependsOn = dependsOn
                       Traces = traces
                       RunOn = runOn
                       MaxParallelProjects = maxParallelProjects
                       RestartFrom = restartFrom |}
        | _ -> None

    let fileCommands =
        match root.TryGetProperty("fileCommands") with
        | true, arr ->
            arr.EnumerateArray()
            |> Seq.map (fun fc ->
                let name =
                    match fc.TryGetProperty("name") with
                    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                    | _ -> None

                let pattern =
                    match fc.TryGetProperty("pattern") with
                    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                    | _ -> None

                let afterTests =
                    match fc.TryGetProperty("afterTests") with
                    | true, v when v.ValueKind = JsonValueKind.True ->
                        Some FsHotWatch.FileCommand.FileCommandPlugin.AnyTest
                    | true, v when v.ValueKind = JsonValueKind.False -> None
                    | true, v when v.ValueKind = JsonValueKind.Array ->
                        let projects = v.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> Set.ofSeq

                        if projects.IsEmpty then
                            Logging.warn "config" "fileCommands entry has empty afterTests list; treating as absent"

                            None
                        else
                            Some(FsHotWatch.FileCommand.FileCommandPlugin.TestProjects projects)
                    | _ -> None

                let args =
                    match fc.TryGetProperty("args") with
                    | true, v -> v.GetString()
                    | _ -> ""

                if pattern.IsNone && afterTests.IsNone then
                    raise (ConfigErrorException "fileCommands entry must specify `pattern` or `afterTests`")

                if afterTests.IsSome && name.IsNone then
                    raise (ConfigErrorException "fileCommands entries with `afterTests` require an explicit `name`")

                // Required. A missing `command` used to default to `echo`, which always
                // succeeds: the gate the entry was written to run reported green unrun.
                let command =
                    match fc.TryGetProperty("command") with
                    | true, v when
                        v.ValueKind = JsonValueKind.String
                        && not (String.IsNullOrWhiteSpace(v.GetString()))
                        ->
                        v.GetString()
                    | true, v ->
                        refuseUnknown "fileCommands[].command" (describeValue v) [ "a non-blank command string" ]
                    | _ -> raise (ConfigErrorException "fileCommands entry must specify `command`")

                // Validate the pattern shape at config-load so unsupported
                // globs (embedded `*`) fail with a clean `fshw: config error:`
                // exit instead of an unhandled ArgumentException later, at
                // plugin-registration time.
                match pattern with
                | Some p ->
                    try
                        FsHotWatch.Watcher.FilePattern.parse p |> ignore
                    with :? System.ArgumentException as ex ->
                        raise (ConfigErrorException $"fileCommands pattern invalid: %s{ex.Message}")
                | None -> ()

                // Derive the effective plugin name up-front so registration is
                // a straight mapping. Uses the explicit `name` when given, else
                // falls back to a pattern-derived name (guaranteed Some here by
                // the validation above).
                let pluginName =
                    match name with
                    | Some n -> n
                    | None -> $"file-cmd-%s{Option.get pattern}"

                let timeoutSec =
                    match fc.TryGetProperty("timeoutSec") with
                    | true, t when t.ValueKind = JsonValueKind.Number -> Some(t.GetInt32())
                    | _ -> None

                {| PluginName = pluginName
                   Pattern = pattern
                   AfterTests = afterTests
                   Command = command
                   Args = args
                   TimeoutSec = timeoutSec |})
            |> Seq.toList
        | _ -> []

    // `preprocessors`: every shape mistake is a `ConfigErrorException`, because an entry that
    // silently did not register is a generator that silently did not run.
    let preprocessors =
        let entry (index: int) (e: JsonElement) : PreprocessorConfig =
            let at = $"preprocessors[%d{index}]"

            let requiredString (key: string) =
                match e.TryGetProperty(key) with
                | true, v when v.ValueKind = JsonValueKind.String && v.GetString().Trim() <> "" -> v.GetString()
                | _ -> raise (ConfigErrorException $"%s{at} must have a non-empty string `%s{key}`")

            let optionalString (key: string) =
                match e.TryGetProperty(key) with
                | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                | true, _ -> raise (ConfigErrorException $"%s{at}.%s{key} must be a string")
                | _ -> None

            let stringList (key: string) =
                match e.TryGetProperty(key) with
                | true, v when v.ValueKind = JsonValueKind.Array ->
                    v.EnumerateArray()
                    |> Seq.map (fun item ->
                        if item.ValueKind = JsonValueKind.String then
                            item.GetString()
                        else
                            raise (ConfigErrorException $"%s{at}.%s{key} must be an array of strings"))
                    |> Seq.toList
                    |> Some
                | true, _ -> raise (ConfigErrorException $"%s{at}.%s{key} must be an array of strings")
                | _ -> None

            let trigger =
                match stringList "triggers" with
                | None
                | Some [] -> FsHotWatch.CommandPreprocessor.Trigger.Always
                | Some patterns ->
                    patterns
                    |> List.map (fun pattern ->
                        try
                            FsHotWatch.Watcher.FilePattern.parse pattern
                        with :? System.ArgumentException as ex ->
                            raise (ConfigErrorException $"%s{at}.triggers pattern invalid: %s{ex.Message}"))
                    |> FsHotWatch.CommandPreprocessor.Trigger.Matching

            let timeoutSec =
                match e.TryGetProperty("timeoutSec") with
                | true, t when t.ValueKind = JsonValueKind.Number && t.GetInt32() > 0 -> Some(t.GetInt32())
                | true, _ -> raise (ConfigErrorException $"%s{at}.timeoutSec must be a positive whole number")
                | _ -> None

            { Name = requiredString "name"
              Command = requiredString "command"
              Args = optionalString "args" |> Option.defaultValue ""
              WorkDir = optionalString "cwd"
              Trigger = trigger
              Writes = stringList "writes" |> Option.defaultValue []
              TimeoutSec = timeoutSec }

        match root.TryGetProperty("preprocessors") with
        | true, arr when arr.ValueKind = JsonValueKind.Array ->
            let entries = arr.EnumerateArray() |> Seq.mapi entry |> Seq.toList

            entries
            |> List.countBy (fun p -> p.Name)
            |> List.iter (fun (name, count) ->
                if count > 1 then
                    raise (
                        ConfigErrorException
                            $"preprocessors: the name '%s{name}' is used %d{count} times; names must be unique"
                    ))

            entries
        | true, _ -> raise (ConfigErrorException "preprocessors must be an array of entries")
        | _ -> []

    // `coverage`: one floor set, or an array of them. Each names its floors file and ONE
    // source of reports: `searchDir` (the default), `reports` (exact files) or `projects`
    // (each project's report from the run being judged, in that run's own directory).
    let coverageSet (v: JsonElement) =
        let configPath =
            match v.TryGetProperty("configPath") with
            | true, cp when cp.ValueKind = JsonValueKind.String -> cp.GetString()
            | _ -> "coverage-ratchet.json"

        let searchDir =
            match v.TryGetProperty("searchDir") with
            | true, sd when sd.ValueKind = JsonValueKind.String -> sd.GetString()
            | _ -> "."

        let stringArray (key: string) =
            match v.TryGetProperty(key) with
            | false, _ -> None
            | true, r when
                r.ValueKind = JsonValueKind.Array
                && r.GetArrayLength() > 0
                && (r.EnumerateArray() |> Seq.forall (fun e -> e.ValueKind = JsonValueKind.String))
                ->
                Some(r.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> Seq.toList)
            | true, r ->
                let what =
                    if key = "reports" then
                        "a non-empty array of report paths"
                    else
                        "a non-empty array of test project names"

                raise (ConfigErrorException $"coverage.%s{key}: expected %s{what}, got '%s{describeValue r}'")

        // `reports`: the exact report files a check reads, a full-suite run's own
        // runner output. They replace the search, so the two cannot both be given.
        let reports = stringArray "reports"
        let projects = stringArray "projects"

        match reports, v.TryGetProperty("searchDir") with
        | Some _, (true, _) ->
            raise (
                ConfigErrorException
                    "coverage: give either searchDir or reports, not both — reports names the exact files a check reads"
            )
        | _ -> ()

        match projects, reports, v.TryGetProperty("searchDir") with
        | Some _, Some _, _
        | Some _, _, (true, _) ->
            raise (
                ConfigErrorException
                    "coverage: give projects alone — it names the run's own reports, so a searchDir or reports beside it would be a second source"
            )
        | _ -> ()

        {| ConfigPath = configPath
           SearchDir = searchDir
           Reports = reports
           Projects = projects |}

    let coverage =
        match root.TryGetProperty("coverage") with
        | true, v when v.ValueKind = JsonValueKind.Object -> [ coverageSet v ]
        | true, v when
            v.ValueKind = JsonValueKind.Array
            && v.GetArrayLength() > 0
            && (v.EnumerateArray() |> Seq.forall (fun e -> e.ValueKind = JsonValueKind.Object))
            ->
            v.EnumerateArray() |> Seq.map coverageSet |> Seq.toList
        | true, v when v.ValueKind = JsonValueKind.Array ->
            raise (
                ConfigErrorException
                    $"coverage: expected a floor set or a non-empty array of floor sets, got '%s{describeValue v}'"
            )
        | _ -> []

    // A floor set graded on a project's run report needs a project that writes one:
    // otherwise every full-suite run is red, or the set gets dropped to make it green.
    let collecting =
        tests
        |> Option.map (fun t -> t.Projects |> List.filter _.CollectCoverage |> List.map _.Project)
        |> Option.defaultValue []
        |> Set.ofList

    for set in coverage do
        for project in set.Projects |> Option.defaultValue [] do
            if not (collecting.Contains project) then
                raise (
                    ConfigErrorException
                        $"coverage.projects: '%s{project}' is not a tests.projects entry that collects coverage, so no run writes its report"
                )

    let exclude =
        match root.TryGetProperty("exclude") with
        | true, arr when arr.ValueKind = JsonValueKind.Array ->
            arr.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> Seq.toList
        | _ -> defaults.Exclude

    let includeOutsideRepo =
        match root.TryGetProperty("includeOutsideRepo") with
        | true, v when v.ValueKind = JsonValueKind.True -> true
        | true, v when v.ValueKind = JsonValueKind.False -> false
        | _ -> defaults.IncludeOutsideRepo

    let logDir =
        match root.TryGetProperty("logDir") with
        | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | _ -> defaults.LogDir

    // `timeoutSec` (global default per-operation timeout, seconds):
    //   absent          → the baked-in default (`DefaultGlobalTimeoutSec`, see defaults);
    //   positive N      → N seconds;
    //   `0` / `false`   → DISABLED (no global default; ops fall back to each
    //                     plugin's own behaviour — `Infinite` for the
    //                     process-spawning plugins). An explicit opt-out for
    //                     repos that genuinely need unbounded ops.
    // Per-entry `timeoutSec` (build/tests.projects/fileCommands) still overrides
    // this global value.
    let timeoutSec =
        match root.TryGetProperty("timeoutSec") with
        | true, v when v.ValueKind = JsonValueKind.Number ->
            let n = v.GetInt32()
            if n > 0 then Some n else None
        | true, v when v.ValueKind = JsonValueKind.False -> None
        | _ -> defaults.TimeoutSec

    // `fsEventsLatencyMs`: absent → default (250); a non-negative integer is used
    // verbatim (0 is valid — no coalescing); anything else is a `ConfigErrorException`, like
    // `checker.cacheSizeFactor` — a mistyped latency silently falling back would run
    // the default while the config claimed otherwise.
    let fsEventsLatencyMs =
        match root.TryGetProperty("fsEventsLatencyMs") with
        | false, _ -> defaults.FsEventsLatencyMs
        | true, v when v.ValueKind = JsonValueKind.Null -> defaults.FsEventsLatencyMs
        | true, v ->
            let ms =
                if v.ValueKind = JsonValueKind.Number then
                    match v.TryGetInt32() with
                    | true, ms when ms >= 0 -> Some ms
                    | _ -> None
                else
                    None

            match ms with
            | Some ms -> ms
            | None ->
                raise (
                    ConfigErrorException
                        $"fsEventsLatencyMs must be a non-negative whole number of milliseconds (e.g. 250), got %s{v.GetRawText()}"
                )

    // `checker.cacheSizeFactor`: a positive integer, else a hard ConfigErrorException — a
    // mistyped factor silently falling back would make a benchmark row measure the
    // default while claiming otherwise.
    //
    // `checker.maxConcurrentChecks` (AUTOMATION-1779): how many checks the daemon admits at
    // once, the same way: a positive integer, else refused, and absent → one per processor.
    let checkerCacheSizeFactor, maxConcurrentChecks =
        /// `checker.<key>`, a whole number `parse` accepts: `absent` when the key is not set,
        /// and a ConfigErrorException naming the key and `example` for anything else.
        let positiveKey
            (checker: JsonElement)
            (key: string)
            (example: int)
            (absent: 'T)
            (parse: int -> 'T option)
            : 'T =
            let parsed =
                match checker.TryGetProperty key with
                | false, _ -> Some absent
                | true, f when f.ValueKind = JsonValueKind.Number ->
                    match f.TryGetInt32() with
                    | true, n -> parse n
                    | false, _ -> None
                | true, _ -> None

            match parsed with
            | Some value -> value
            | None ->
                raise (
                    ConfigErrorException("checker." + key + " must be a positive whole number, e.g. " + string example)
                )

        match root.TryGetProperty("checker") with
        | false, _ -> defaults.CheckerCacheSizeFactor, defaults.MaxConcurrentChecks
        | true, v when v.ValueKind = JsonValueKind.Object ->
            positiveKey v "cacheSizeFactor" 10 defaults.CheckerCacheSizeFactor (fun n -> if n > 0 then Some n else None),
            positiveKey
                v
                "maxConcurrentChecks"
                4
                defaults.MaxConcurrentChecks
                FsHotWatch.WorkScheduler.CheckConcurrency.tryCreate
        | true, _ -> raise (ConfigErrorException "checker must be an object, e.g. {\"cacheSizeFactor\": 10}")

    // Parse a `number | false` tristate, shared by the two idle-exit windows:
    // positive N → `minutes N`; a non-positive number / `false` / `true` →
    // `disabled` (`true` is rejected rather than treated as an implicit window —
    // documented as `number | false`); absent or any other kind → `fallback`.
    let parseTristateMinutes
        (key: string)
        (minutes: IdleExit.PositiveMinutes -> 'a)
        (disabled: 'a)
        (fallback: 'a)
        : 'a =
        match root.TryGetProperty(key) with
        | true, v when v.ValueKind = JsonValueKind.Number ->
            match IdleExit.PositiveMinutes.tryCreate (v.GetInt32()) with
            | Some window -> minutes window
            | None -> disabled
        | true, v when v.ValueKind = JsonValueKind.False -> disabled
        | true, v when v.ValueKind = JsonValueKind.True -> disabled
        | _ -> fallback

    // `idleExitMin`: absent → AUTO (30min for /.workspaces/ checkouts);
    // `0`/`false` → disabled; positive N → N minutes in any workspace.
    let idleExitMin =
        parseTristateMinutes
            "idleExitMin"
            IdleExit.IdleExitConfig.Minutes
            IdleExit.IdleExitConfig.Disabled
            defaults.IdleExitMin

    // `pressureIdleFloorMin`: absent → default-on at 2min; `0`/`false` →
    // pressure-shortening disabled; positive N → floor at N min.
    let pressureIdleFloorMin =
        parseTristateMinutes
            "pressureIdleFloorMin"
            IdleExit.PressureFloorConfig.Minutes
            IdleExit.PressureFloorConfig.Disabled
            defaults.PressureIdleFloorMin

    // Run-level hooks: deliberately TOP-LEVEL keys, kept separate from
    // `tests.beforeRun` (a different scope/cadence: inside the daemon, per test run).
    // Both are shell-command STRINGS; a present `false` or an absent key → None, so a
    // repo can opt a hook out without deleting it.
    let parseRunHook (key: string) : string option =
        match root.TryGetProperty(key) with
        | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
        | true, v when v.ValueKind = JsonValueKind.False || v.ValueKind = JsonValueKind.Null -> None
        // Any other shape used to read as no hook, and the step it named never ran.
        | true, v -> refuseUnknown key (describeValue v) [ "a command string"; "false" ]
        | _ -> None

    let beforeRun = parseRunHook "beforeRun"
    let afterRun = parseRunHook "afterRun"

    // `runHookTimeoutSec`: the same `number | false` tristate as the global
    // `timeoutSec`. A positive `number` → Some N; `0` / `false` / absent → None,
    // which `withRunHooks` resolves through global `timeoutSec` → the baked-in
    // default (a run-level hook is always bounded).
    let runHookTimeoutSec =
        match root.TryGetProperty("runHookTimeoutSec") with
        | true, v when v.ValueKind = JsonValueKind.Number ->
            let n = v.GetInt32()
            if n > 0 then Some n else None
        | _ -> None

    // `agent`: render for an agent without the flag. See `parseAgentMode`.
    let agentMode = parseAgentMode root defaults.AgentMode

    // `runHookCommands`: which verbs the run-level hooks bracket. An unknown verb or a
    // wrong shape is a `ConfigErrorException`: dropping a typo used to un-bracket the verb it was
    // meant to name, silently but for a warning. Only an explicitly empty array can
    // disable bracketing, and that is announced.
    let runHookCommands =
        let accepted = jsonStrings [ "check"; "confirm" ]

        let parseVerb (e: JsonElement) =
            let verb =
                if e.ValueKind = JsonValueKind.String then
                    e.GetString().Trim().ToLowerInvariant()
                else
                    ""

            match verb with
            | "check" -> RunHookCommand.Check
            | "confirm" -> RunHookCommand.Confirm
            | _ -> refuseUnknown "runHookCommands" (describeValue e) accepted

        match root.TryGetProperty("runHookCommands") with
        | true, v when v.ValueKind = JsonValueKind.Array ->
            let entries = v.EnumerateArray() |> Seq.toList

            if List.isEmpty entries then
                // Explicit `[]`. Honoured — the config said it plainly — but never
                // silently, because this disables the bracket for EVERY verb.
                Logging.warn
                    "config"
                    "runHookCommands is empty — the run-level beforeRun/afterRun hooks will not bracket ANY command"

                Set.empty
            else
                entries |> List.map parseVerb |> Set.ofList
        | true, v when
            v.ValueKind = JsonValueKind.String
            || v.ValueKind = JsonValueKind.Number
            || v.ValueKind = JsonValueKind.Object
            ->
            raise (
                ConfigErrorException
                    $"runHookCommands must be an array of \"check\" / \"confirm\", e.g. [\"confirm\"], got %s{v.GetRawText()}"
            )
        // Absent, `null`, `false`, `true` → the default. `false` reads as "I am not
        // using this key", the same opt-out spirit as `runHookTimeoutSec`.
        | _ -> DefaultRunHookCommands

    { Build = build
      Format = format
      Lint = lint
      Cache = cache
      CheckRecords = checkRecords
      OptionsRecords = optionsRecords
      AnalyzerRecords = analyzerRecords
      OptionsPortable = optionsPortable
      AfterVcsOperation = afterVcsOperation
      Analyzers = analyzers
      Tests = tests
      FileCommands = fileCommands
      Preprocessors = preprocessors
      Coverage = coverage
      Exclude = exclude
      IncludeOutsideRepo = includeOutsideRepo
      LogDir = logDir
      TimeoutSec = timeoutSec
      IdleExitMin = idleExitMin
      PressureIdleFloorMin = pressureIdleFloorMin
      FsEventsLatencyMs = fsEventsLatencyMs
      CheckerCacheSizeFactor = checkerCacheSizeFactor
      MaxConcurrentChecks = maxConcurrentChecks
      BeforeRun = beforeRun
      AfterRun = afterRun
      RunHookTimeoutSec = runHookTimeoutSec
      RunHookCommands = runHookCommands
      AgentMode = agentMode }

/// WHERE THE DAEMON LOG IS — one answer, taken from the configuration.
///
/// The daemon's log is `daemon.log` inside `logDir` (see `DefaultLogDir`), and every
/// sentence that sends a reader there has to agree with that. A sentence that hard-codes
/// a directory is a guess about someone else's configuration, and the guess loses
/// silently: the red-cause pointer once shipped naming `.fshw/logs/daemon.log` while the
/// default was `logs/`, so a reader with nothing else to go on was sent to a file that was
/// never there.
module DaemonLog =
    [<Literal>]
    let FileName = "daemon.log"

    /// The log file under `logDir`, as a message SHOWS it: forward slashes, relative
    /// left relative. A pointer for a human to follow, not a path to open — `ensureDaemon`
    /// resolves the real one against the repo root.
    let under (logDir: string) : string =
        let dir = (if isNull logDir then "" else logDir).Replace('\\', '/').TrimEnd('/')

        if dir = "" then FileName else $"%s{dir}/%s{FileName}"

    /// The log file a process under `root` writes, as a path to open: `logDir` taken
    /// relative to `root` unless it is rooted. The one resolution the launcher's
    /// redirect, a repository-host session's sink and an in-process host's sink share.
    let file (root: string) (logDir: string) : string =
        let dir =
            if Path.IsPathRooted logDir then
                logDir
            else
                Path.Combine(root, logDir)

        Path.Combine(dir, FileName)

    /// Set by the launcher on a daemon it starts, naming the file it redirected the
    /// daemon's stderr into, so the daemon can name its own log without a second guess.
    [<Literal>]
    let LaunchedEnvVar = "FSHW_DAEMON_LOG"

    /// The log file of one repo, resolved by `file` from the `logDir` in that repo's own
    /// `.fshw.json` — read through `parseConfig`, the same parser the daemon loads with, so
    /// there is no second reading of the key to drift. For a caller with no configuration
    /// in hand; one that has it calls `file` directly.
    ///
    /// Deliberately NOT `loadConfig`: naming a log file must not validate a configuration,
    /// log a line, or throw. A repo whose config cannot be read gets the default, because
    /// this is a courtesy inside an error message and may never become the reason a
    /// verdict cannot be read.
    let forRepo (repoRoot: string) : string =
        try
            let configPath = Path.Combine(repoRoot, ".fshw.json")

            if File.Exists configPath then
                file repoRoot (parseConfig (File.ReadAllText configPath) (defaultConfig ())).LogDir
            else
                file repoRoot DefaultLogDir
        with _ ->
            file repoRoot DefaultLogDir

/// Strip a config down to a minimal base for run-once subcommands.
/// Disables all plugins except format preprocessor. Caller overrides specific fields.
///
/// The run-level `BeforeRun`/`AfterRun`/`RunHookTimeoutSec`/`RunHookCommands` settings
/// are DELIBERATELY preserved: `--run-once` is the transport CI uses, so the box-wide
/// gate-lock those hooks bracket must fire there too, and must bracket the SAME verbs,
/// or the verb policy would mean something different in CI than locally.
let stripConfig (config: DaemonConfiguration) : DaemonConfiguration =
    { config with
        Build = Some []
        Lint = false
        Analyzers = None
        Tests = None
        FileCommands = [] }

/// Reconcile the configured test scope with the solution and
/// raise `ConfigErrorException` on any disagreement.
///
/// Runs on EVERY config load — which is every fshw invocation, in the CLI
/// process — rather than once when a daemon boots. That placement is the whole
/// guarantee: a test project added to the solution without a matching
/// `.fshw.json` edit fails the very next `check` / `confirm`, even against a
/// warm daemon that has not reloaded anything since before the project existed.
///
/// Only fires when the config CLAIMS a test scope. A repo that configures no test
/// projects makes no full-suite claim to be incomplete: its scope is
/// `NoTestsRun`/`ScopeUnknown` and `confirm` already refuses to build a merge
/// verdict from either. So there is nothing here to fail closed about, and
/// failing a lint-only repo over test projects it never asked fshw to run would
/// be noise, not safety.
let internal validateTestScope (repoRoot: string) (config: DaemonConfiguration) : unit =
    match config.Tests with
    | None -> ()
    | Some t ->
        let gated =
            t.Projects
            |> List.map (fun p ->
                { SolutionScope.GatedProject.Project = p.Project
                  SolutionScope.GatedProject.Args = p.Args })

        match SolutionScope.reconcile repoRoot t.Solution gated t.Excluded with
        | [] ->
            // The declared gaps are LOGGED on the green path too. A declaration
            // that only ever appears inside a config file nobody re-reads is one
            // refactor away from being the silence again.
            for e in t.Excluded do
                Logging.warn "config" $"NOT RUN — %s{e.Project}: %s{e.Reason}"
        | findings ->
            raise (
                ConfigErrorException(
                    SolutionScope.describeFindings (SolutionScope.solutionNameFor repoRoot t.Solution) findings
                )
            )

/// `verdictInputs` decides WHICH FILES the verdict is
/// content-addressed by, so a declaration this build cannot honour AS WRITTEN is a
/// hard failure. The alternative is the defect this validation prevents: a repo that
/// believes it is gated on its coverage floors and its analyzer rules, is not, and is
/// told nothing.
///
/// `notInputs` is validated but never filters: it is a STATED DECISION that a file
/// cannot change an answer, reviewable in the config. A declaration that could REMOVE
/// files from the hash would be a supported way to weaken the gate silently, which is
/// the wrong half of the feature to build.
let private validateVerdictInputs (repoRoot: string) (json: string) : unit =
    let declaration = VerdictInputs.parse json

    match declaration.Errors with
    | [] -> ()
    | errors -> raise (ConfigErrorException("verdictInputs — " + String.concat "; " errors))

    // A declared path that matches nothing is NOT fatal: an analyzer assembly a repo
    // declares does not exist until the first build, and refusing to start would wedge
    // exactly the command that creates it. It is still said out loud, and it still moves
    // the tree hash (`VerdictInputs.AbsentDeclaration`), so no verdict can quietly apply
    // as though the file had been hashed.
    let resolved = VerdictInputs.resolve repoRoot declaration

    for path in resolved.Absent do
        Logging.warn
            "config"
            $"verdictInputs.hashed declares '%s{path}' but nothing on disk matches it — it is hashed as ABSENT (the tree hash moves when it appears), and until then this repo is NOT gating on that file"

    for path in resolved.Unreadable do
        Logging.warn
            "config"
            $"verdictInputs.hashed reaches '%s{path}', which could not be read — it is hashed as a HOLE, and no verdict covers what is in it"

    if not (List.isEmpty declaration.Hashed) then
        Logging.info
            "config"
            $"verdictInputs: %d{List.length declaration.Hashed} declared, %d{List.length resolved.Files} file(s) folded into the tree hash, %d{List.length resolved.Absent} absent"

/// Say which test declarations (`[<DependsOnFile>]`, `[<DependsOnGlob>]`) put no file in the
/// tree hash. As with a `verdictInputs` path that matches nothing, none is fatal: the file may
/// not have been generated yet.
let private warnOfDeclaredTestInputs (repoRoot: string) : unit =
    let declared = DeclaredTestInputs.ofRepo repoRoot

    for source, why in declared.Unreadable do
        Logging.warn
            "config"
            $"%s{Path.GetRelativePath(repoRoot, source)}: a DependsOnFile/DependsOnGlob declaration was not read: %s{why}. The file it names is NOT in the tree hash unless it is under src/ or tests/, and an edit to it is not watched"

    let resolved = DeclaredTestInputs.resolve repoRoot declared.Declarations

    for path in resolved.Absent do
        Logging.warn
            "config"
            $"a test declares that it depends on '%s{path}' but nothing on disk matches it — it is hashed as ABSENT (the tree hash moves when it appears)"

/// Load config from .fshw.json in repoRoot, together with the exact text that was
/// parsed (`""` when there is no file). The text is what a daemon's loaded-config
/// identity is computed from: re-reading the file later could describe an edit the
/// daemon never loaded. Returns defaults if no file exists.
/// Raises ConfigErrorException on read / parse / validation failure.
let loadConfigWithSource (repoRoot: string) : DaemonConfiguration * string =
    let configPath = Path.Combine(repoRoot, ".fshw.json")

    let defaults = defaultConfig ()

    if not (File.Exists configPath) then
        Logging.info "config" "No .fshw.json found, using defaults (build + format + lint)"
        defaults, ""
    else
        let json =
            try
                File.ReadAllText(configPath)
            with ex ->
                raise (ConfigErrorException $"Cannot read .fshw.json: %s{ex.Message}")

        try
            let config = parseConfig json defaults
            validateVerdictInputs repoRoot json
            warnOfDeclaredTestInputs repoRoot
            validateTestScope repoRoot config
            Logging.info "config" "Loaded .fshw.json"
            config, json
        with
        | ConfigErrorException _ -> reraise ()
        | ex -> raise (ConfigErrorException $".fshw.json: %s{ex.Message}")

/// Load config from .fshw.json in repoRoot. Returns defaults if no file exists.
/// Raises ConfigErrorException on read / parse / validation failure.
let loadConfig (repoRoot: string) : DaemonConfiguration = loadConfigWithSource repoRoot |> fst

/// The bound a repository host admits checks at, across all its sessions: the
/// `checker.maxConcurrentChecks` of the worktree it was launched from. A config that cannot
/// be loaded leaves one check per processor and is logged; the session that loads it
/// refuses it with its own message.
let hostCheckConcurrency (launchRoot: string) : FsHotWatch.WorkScheduler.CheckConcurrency =
    try
        (loadConfig launchRoot).MaxConcurrentChecks
    with ConfigErrorException message ->
        Logging.warn
            "config"
            ("host checks: one per processor, the launch worktree's config was refused: "
             + message)

        FsHotWatch.WorkScheduler.CheckConcurrency.processorCount

/// The plugins a green requires of `json`, a `.fshw.json`'s text, each with what its outcome is a
/// function of: `RequiredConfig.ofJson`, the ONE definition (AUTOMATION-1695, AUTOMATION-1577), so
/// the daemon and a pure lookup can never disagree on it. The test plugin is required as well as
/// `test:<project>` because it can fail with no project carrying the failure (an index flush, an
/// impact DB that will not open, a wedged plugin); without it, passing test records an earlier
/// publication of the same tree filed would answer green over that failure (AUTOMATION-1568
/// rework). `RequiredConfigParityTests` holds it to what `registerPlugins` registers.
let requiredPlugins (json: string) : PluginInputs.RequiredPlugin list = (RequiredConfig.ofJson json).Plugins

/// The names of `requiredPlugins`.
let requiredPluginNames (json: string) : string list = requiredPlugins json |> List.map _.Name

/// What `repoRoot`'s `.fshw.json` requires of a green (`RequiredConfig.ofJson`): the file is first
/// parsed the way `loadConfig` parses it, so a configuration the daemon refuses is refused here too;
/// the defaults when there is no file. It neither validates the test scope nor logs. Raises
/// ConfigErrorException when the file cannot be parsed.
let configuredRequirements (repoRoot: string) : RequiredConfig.Required =
    let path = FsHwPaths.configFile repoRoot

    if File.Exists path then
        let json = File.ReadAllText path
        parseConfig json (defaultConfig ()) |> ignore
        RequiredConfig.ofJson json
    else
        RequiredConfig.defaults

/// The plugins `repoRoot`'s `.fshw.json` requires of a green (`configuredRequirements`), by name.
let configuredPlugins (repoRoot: string) : string list =
    (configuredRequirements repoRoot).Plugins |> List.map _.Name

/// Count the plugins that would be registered for a given configuration.
/// Used by `fshw config check` to report how many plugins are configured.
let countPlugins (config: DaemonConfiguration) : int =
    let buildCount =
        match config.Build with
        | Some builds -> List.length builds
        | None -> 0

    let lintCount = if config.Lint then 1 else 0
    let analyzerCount = if config.Analyzers.IsSome then 1 else 0
    let testsCount = if config.Tests.IsSome then 1 else 0
    let fcCount = List.length config.FileCommands
    buildCount + lintCount + analyzerCount + testsCount + fcCount

/// Invoke `onChange reason`; if it throws, surface the failure via `logError`.
/// Extracted (rather than inlined into `watchConfigFile`) so the boundary's behaviour is
/// unit-testable without a process-global `Console.SetError` capture, which races across
/// parallel tests.
///
/// Reraising from the config poller's timer callback would crash the process via
/// unhandled-threadpool-exception, so the failure goes to the error log and execution
/// continues — the user sees it instead of the daemon mysteriously ignoring config edits.
let invokeOnChangeWith (logError: string -> unit) (onChange: string -> unit) (reason: string) : unit =
    try
        onChange reason
    with ex ->
        logError $"onChange callback failed (config edit not propagated): %s{ex.ToString()}"

/// Debounce decision for the config watcher: true when `now` is more than
/// `window` past the previous accepted fire (and records it as the new last
/// fire). Extracted (like `invokeOnChangeWith` above) so BOTH arms are
/// unit-testable with an injected clock: the suppressed arm only executes when
/// the poller looks more often than the window.
let internal debounceShouldFire (gate: obj) (lastFire: DateTime ref) (window: TimeSpan) (now: DateTime) : bool =
    lock gate (fun () ->
        if now - lastFire.Value > window then
            lastFire.Value <- now
            true
        else
            false)

/// Compute the human-readable reason for a config-file change by re-parsing
/// the file: distinguishes "config changed" from "config invalid". Extracted
/// for the same deterministic-coverage reason as `debounceShouldFire` — both
/// arms are pinned by direct unit tests instead of depending on what the
/// poller happens to see.
let internal configChangeReason (configPath: string) (defaults: DaemonConfiguration) : string =
    try
        parseConfig (File.ReadAllText configPath) defaults |> ignore
        "config changed, stopping (restart to apply)"
    with ex ->
        $"config invalid, stopping: %s{ex.Message}"

/// One observed config change: debounce, compute the reason, dispatch.
/// `now` is injected so the debounce path is unit-testable; the poller in
/// `watchConfigFileEvery` passes `DateTime.UtcNow`.
let internal onConfigFsEvent
    (gate: obj)
    (lastFire: DateTime ref)
    (window: TimeSpan)
    (configPath: string)
    (defaults: DaemonConfiguration)
    (logError: string -> unit)
    (onChange: string -> unit)
    (now: DateTime)
    : unit =
    if debounceShouldFire gate lastFire window now then
        invokeOnChangeWith logError onChange (configChangeReason configPath defaults)

/// What the config poller compares between looks: the file's last write time and
/// length, or `None` while it is absent or unreadable.
let internal configStamp (configPath: string) : (DateTime * int64) option =
    try
        let info = FileInfo configPath

        if info.Exists then
            Some(info.LastWriteTimeUtc, info.Length)
        else
            None
    with
    | :? IOException
    | :? UnauthorizedAccessException -> None

/// One look of the config poller: read the stamp, compare it with the last one and keep
/// it. True when the look saw a write, creation or rename into place. An empty file is
/// skipped and compared on the next look, and a missing one is never a change.
///
/// The read is under the lock that keeps it. Looks are Timer callbacks, and one that
/// outlasts the interval runs beside the next: read outside the lock, a look that read
/// the file before a deletion could keep its stamp after a later look kept "gone", and
/// that stale stamp then read as a change.
let internal configLook
    (readStamp: unit -> (DateTime * int64) option)
    (stampGate: obj)
    (lastStamp: (DateTime * int64) option ref)
    : bool =
    lock stampGate (fun () ->
        let current = readStamp ()

        match current with
        | Some(_, 0L) -> false
        | _ ->
            let changed = current <> lastStamp.Value
            lastStamp.Value <- current
            changed && current.IsSome)

/// Look at `configPath` every `interval` and invoke the callback with a
/// human-readable reason when it was written, created or renamed into place since
/// the last look. Re-parses the file to distinguish "config changed" from "config
/// invalid, stopping". A deletion is not a change, and neither is an empty file:
/// an in-place save truncates before it writes, so the poller skips the empty file
/// and compares the next look against the last non-empty one.
///
/// A poll, not a `FileSystemWatcher`: on macOS each `FileSystemWatcher` is an
/// FSEvents stream over the whole directory — for `.fshw.json`, the repository
/// root — recursive in the kernel whatever the filter, so fseventsd would queue
/// every file event in the repository for a watcher that wants one file.
let internal watchConfigFileEvery (interval: TimeSpan) (configPath: string) (onChange: string -> unit) : IDisposable =
    let defaults = defaultConfig ()
    let lastFire = ref DateTime.MinValue
    let gate = obj ()
    let window = TimeSpan.FromMilliseconds(200.0)
    let stampGate = obj ()
    let lastStamp = ref (configStamp configPath)

    let look _ =
        if configLook (fun () -> configStamp configPath) stampGate lastStamp then
            onConfigFsEvent
                gate
                lastFire
                window
                configPath
                defaults
                (FsHotWatch.Logging.error "config-watcher")
                onChange
                DateTime.UtcNow

    new System.Threading.Timer(look, null, interval, interval) :> IDisposable

/// `watchConfigFileEvery` at half a second: a config edit restarts the daemon, so
/// half a second of latency is invisible next to the restart.
let watchConfigFile (configPath: string) (onChange: string -> unit) : IDisposable =
    watchConfigFileEvery (TimeSpan.FromMilliseconds 500.0) configPath onChange

/// Watch `.fshw.json` at `repoRoot` if it exists, otherwise return a
/// no-op disposable. Keeps the `start` call-site tidy and gives tests a
/// direct entry point.
let watchRepoConfigFile (repoRoot: string) (onChange: string -> unit) : IDisposable =
    let configPath = Path.Combine(repoRoot, ".fshw.json")

    if File.Exists configPath then
        watchConfigFile configPath onChange
    else
        { new IDisposable with
            member _.Dispose() = () }


/// Split the (command, args) pair a shell hook should actually invoke.
/// Runs the user's command string through `/bin/sh -c` so shell features
/// (`&&`, pipes, globs, env-var interpolation) work as written in
/// `.fshw.json`. Unix-only — Windows isn't a supported platform.
/// Exposed for unit-testability.
let shellInvocation (cmd: string) : string * string =
    // Escape embedded double quotes so the outer `"..."` around the -c
    // argument stays balanced for /bin/sh.
    let escaped = cmd.Replace("\"", "\\\"")
    "/bin/sh", "-c \"" + escaped + "\""

/// Wrap a shell command string into a callback that runs it as a bounded child.
///
/// This runs INSIDE the `RunExclusive "tests"` slot, so a hook that hangs — a `dotnet
/// restore` stuck on the network, or one that EXITS while a grandchild MSBuild node
/// still holds the inherited stdout pipe — would hold the tests slot for good (the
/// plugin stays `Running`, every later `check` burns its full deadline). Hence a
/// `ProcessBounds.silent` child (`dotnet restore --verbosity quiet` prints nothing, so
/// output cannot prove liveness) bounded by `timeoutSec`: a hung hook TIMES OUT into
/// `Failed`/`Aborted` with a legible diagnostic.
/// why a hook step failed, in a form that CANNOT be empty.
///
/// The old path logged `$"%s{label} failed:\n%s{output}"`. When the failing
/// process wrote nothing to either stream — which is exactly what happened on a
/// healthy box, four `confirm` runs in a row — that rendered as the literal text
/// `beforeRun failed:` and nothing else. No step, no exit code, no output. The
/// only way to find the culprit was to run all nine commands by hand, and it
/// very nearly misattributed the blame to the change under test.
///
/// So the reason is a RECORD, not a string. Every field a reader needs is
/// required to build one, which is what makes the empty message unconstructible
/// rather than merely discouraged.
type internal HookFailure =
    {
        Label: string
        /// 1-based position in the chain, with the total, so "which link broke" is
        /// answerable without counting.
        StepIndex: int
        StepCount: int
        /// The exact command that failed — not the whole chain.
        Command: string
        Outcome: ProcessOutcome
    }

module internal HookFailure =

    /// The operator-facing message. Non-empty by construction: even a process
    /// that wrote nothing still yields the step, its position and its
    /// disposition, and says SO EXPLICITLY that there was no output rather than
    /// trailing off after a colon.
    let describe (f: HookFailure) : string =
        let where =
            if f.StepCount > 1 then
                $"step %d{f.StepIndex}/%d{f.StepCount}"
            else
                "the command"

        let disposition =
            match f.Outcome with
            | Succeeded _ -> "reported success but was treated as failed (this is a bug in the hook runner)"
            | Failed(code, _) -> $"exited %d{code}"
            | TimedOut(after, _, _) -> $"timed out after %d{int after.TotalSeconds}s"

        let output =
            match outputOf f.Outcome with
            | o when String.IsNullOrWhiteSpace o -> "(no output on stdout or stderr)"
            | o -> o.TrimEnd()

        $"%s{f.Label} failed at %s{where}: %s{disposition}\n  command: %s{f.Command}\n  output:\n%s{output}"

/// One shell-hook step that ACTUALLY RAN, with when and how long.
/// Steps after a failed one are deliberately absent: fail-fast attribution must
/// never imply work happened.
type internal HookStepTiming =
    {
        Label: string
        StepIndex: int
        StepCount: int
        Command: string
        StartedAtUtc: DateTime
        ElapsedMs: int64
        /// `"ok"` or `"fail"`.
        Outcome: string
    }

/// `tests.beforeRun` runs INSIDE the daemon, per test run; the verdict
/// is published by the CLI on the other side of the IPC boundary. The run directory
/// (`.fshw/test-runs/<runId>/`) is already the shared ground between them — the CTRF
/// reports cross the same way — so each run's hook timings are filed there, keyed by
/// the run id the verdict carries. A missing or malformed file reads as "no hook
/// evidence", never as a crash: attribution is an additional surface, not a new way
/// for a check to fail.
module internal HookTimings =
    [<Literal>]
    let private FileName = "hook-timings.json"

    let private path (repoRoot: string) (runId: Guid) =
        Path.Combine(Ctrf.runDir repoRoot runId, FileName)

    let record (repoRoot: string) (runId: Guid) (timings: HookStepTiming list) : unit =
        let payload =
            [ for t in timings ->
                  {| label = t.Label
                     stepIndex = t.StepIndex
                     stepCount = t.StepCount
                     command = t.Command
                     startedAtUtc = t.StartedAtUtc.ToString("O")
                     elapsedMs = t.ElapsedMs
                     outcome = t.Outcome |} ]

        try
            FsHwPaths.atomicWriteAllText (path repoRoot runId) (JsonSerializer.Serialize payload + "\n")
        with
        | :? IOException
        | :? UnauthorizedAccessException as ex ->
            let run = runId.ToString "N"
            Logging.warn "beforeRun" $"could not record hook timings for run %s{run}: %s{ex.Message}"

    let read (repoRoot: string) (runId: Guid option) : HookStepTiming list =
        match runId with
        | Some id when File.Exists(path repoRoot id) ->
            try
                use document = JsonDocument.Parse(File.ReadAllText(path repoRoot id))

                document.RootElement.EnumerateArray()
                |> Seq.map (fun item ->
                    { Label = item.GetProperty("label").GetString()
                      StepIndex = item.GetProperty("stepIndex").GetInt32()
                      StepCount = item.GetProperty("stepCount").GetInt32()
                      Command = item.GetProperty("command").GetString()
                      StartedAtUtc =
                        DateTime.Parse(
                            item.GetProperty("startedAtUtc").GetString(),
                            Globalization.CultureInfo.InvariantCulture,
                            Globalization.DateTimeStyles.AdjustToUniversal
                        )
                      ElapsedMs = item.GetProperty("elapsedMs").GetInt64()
                      Outcome = item.GetProperty("outcome").GetString() })
                |> Seq.toList
            with
            | :? JsonException
            | :? FormatException
            | :? InvalidOperationException
            | :? Collections.Generic.KeyNotFoundException
            | :? IOException
            | :? UnauthorizedAccessException -> []
        | _ -> []

/// The result of running a hook chain. A DU rather than `Result<unit, _>`
/// because `Error` is already a `DiagnosticSeverity` case in this file, and the
/// collision made every neighbouring match ambiguous.
///
/// Both cases carry the timings of every step that RAN, in chain
/// order — on failure, up to and including the step that failed.
type internal HookOutcome =
    | HookOk of HookStepTiming list
    | HookFailed of HookStepTiming list * HookFailure

/// Run an ordered chain of shell steps, stopping at the first failure and
/// reporting WHICH one broke. One step is the degenerate case of the same path,
/// so the string and array config forms share every line of this.
///
/// Each step is handed to `track` once its child is running and released once the
/// child has exited, however it exits, so a wait that falls inside the chain names
/// the step it is on.
let internal runShellSteps
    (label: string)
    (timeoutSec: int option)
    (repoRoot: string)
    (track: HookStep.Tracker)
    (steps: string list)
    : HookOutcome =
    let bound = timeoutSec |> Option.map (fun s -> TimeSpan.FromSeconds(float s))

    let bounds =
        ProcessBounds.silent (bound |> Option.defaultValue Threading.Timeout.InfiniteTimeSpan)

    let count = List.length steps

    // Timings accumulate newest-first while folding and are reversed once at the end.
    steps
    |> List.indexed
    |> List.fold
        (fun acc (i, cmd) ->
            match acc with
            | HookFailed _ -> acc // first failure wins; do not run the rest
            | HookOk timings ->
                Logging.info label $"Running %s{label} step %d{i + 1}/%d{count}: %s{cmd}"
                let (command, args) = shellInvocation cmd
                let startedAt = DateTime.UtcNow
                let stopwatch = Diagnostics.Stopwatch.StartNew()
                let held: IDisposable option ref = ref None

                let onStarted pid =
                    let step: HookStep.Running =
                        { Label = label
                          StepIndex = i + 1
                          StepCount = count
                          Command = cmd
                          Pid = pid
                          Bound = bound }

                    Logging.info label $"Started %s{HookStep.describe step}"
                    held.Value <- Some(track step)

                let outcome =
                    try
                        runProcessObserved onStarted command args repoRoot [] bounds
                    finally
                        held.Value |> Option.iter _.Dispose()

                stopwatch.Stop()

                let timing =
                    { Label = label
                      StepIndex = i + 1
                      StepCount = count
                      Command = cmd
                      StartedAtUtc = startedAt
                      ElapsedMs = stopwatch.ElapsedMilliseconds
                      Outcome = if isSucceeded outcome then "ok" else "fail" }

                Logging.info
                    label
                    $"Completed %s{label} step %d{i + 1}/%d{count} in %d{timing.ElapsedMs}ms (%s{timing.Outcome}): %s{cmd}"

                if isSucceeded outcome then
                    HookOk(timing :: timings)
                else
                    HookFailed(
                        List.rev (timing :: timings),
                        { Label = label
                          StepIndex = i + 1
                          StepCount = count
                          Command = cmd
                          Outcome = outcome }
                    ))
        (HookOk [])
    |> function
        | HookOk timings -> HookOk(List.rev timings)
        | failed -> failed

/// Run one shell hook, returning whether it succeeded and what it wrote.
/// `stopped` says whether the hook was ended by its run's signal rather than by its own
/// failure: a stopped hook is logged as stopped, not blamed.
/// `relay`, when given, receives the hook's output as the hook writes it, besides the
/// capture returned at its end (AUTOMATION-668): a hook that waits, as a heavy-gate
/// acquire does, is otherwise silent until it exits, whether it is waiting or dead.
let internal makeShellHookWithResult
    (label: string)
    (relay: (string -> unit) option)
    (timeoutSec: int option)
    (repoRoot: string)
    (stopped: unit -> bool)
    (cmd: string)
    : unit -> bool * string =
    let bound = timeoutSec |> Option.map (fun s -> TimeSpan.FromSeconds(float s))

    let bounds =
        ProcessBounds.silent (bound |> Option.defaultValue Threading.Timeout.InfiniteTimeSpan)

    fun () ->
        Logging.info label $"Running %s{label}: %s{cmd}"
        let (command, args) = shellInvocation cmd

        // The pid and bound, logged the moment the child runs: this hook runs outside
        // any plugin, so its start line is what a hang inside it is traced from.
        let onStarted pid =
            let step: HookStep.Running =
                { Label = label
                  StepIndex = 1
                  StepCount = 1
                  Command = cmd
                  Pid = pid
                  Bound = bound }

            Logging.info label $"Started %s{HookStep.describe step}"

        // `runProcessObserved` with the relay as its sink: the same spawn, helper included.
        let result =
            (runProcessCore true false None relay onStarted command args repoRoot [] bounds).Outcome

        let success = isSucceeded result
        let output = outputOf result

        if not success && stopped () then
            Logging.info label $"%s{label} was stopped by the run's signal: %s{cmd}"
        elif not success then
            // the RUN-level hook had the same empty-reason bug as
            // `tests.beforeRun` — it interpolated the output, so a step that wrote
            // nothing logged `<label> failed:` and stopped. Same fix, same renderer.
            Logging.error
                label
                (HookFailure.describe
                    { Label = label
                      StepIndex = 1
                      StepCount = 1
                      Command = cmd
                      Outcome = result })

        success, output

/// Wrap a shell command string into a fire-and-forget callback.
/// If failOnError is true, raises on failure; otherwise only logs.
let private makeShellHook
    (label: string)
    (failOnError: bool)
    (timeoutSec: int option)
    (repoRoot: string)
    (cmd: string)
    : unit -> unit =
    let hook =
        makeShellHookWithResult label None timeoutSec repoRoot (fun () -> false) cmd

    fun () ->
        let (success, output) = hook ()

        if not success && failOnError then
            // Surface the captured output in the raised message, not just the
            // command string: a failing `beforeRun` throw propagates through
            // TestPrune's Aborted lifecycle into the plugin's Failed status, so
            // including the hook's stdout/stderr here is what makes `fshw check`
            // / `fshw errors` show WHY the preflight failed, rather than only
            // that it did.
            failwith $"%s{label} failed: %s{cmd}\n%s{output}"

/// Construct configured TestPrune extensions against the plugin-owned database.
/// Construction fails closed: attribution participates in the gate's recall
/// claim, so an invalid extension must not silently become an empty graph.
let internal buildTestExtensions
    (db: TestPrune.Database.Database)
    (configs: TestExtensionConfig list)
    : TestPrune.Extensions.ITestPruneExtension list =
    configs
    |> List.map (function
        | FalcoExtension config ->
            let routeStore = TestPrune.Falco.RouteStore(TestPrune.Ports.toPluginStore db)

            TestPrune.Falco.FalcoRouteExtension(config.Project, config.TestDir, routeStore)
            :> TestPrune.Extensions.ITestPruneExtension
        | SqlExtension -> TestPrune.Sql.AutoSqlExtension() :> TestPrune.Extensions.ITestPruneExtension
        | SqlHydraExtension config ->
            TestPrune.SqlHydra.SqlHydraExtension(config.GeneratedModulePrefix)
            :> TestPrune.Extensions.ITestPruneExtension
        | NamedDispatchExtension ->
            TestPrune.NamedDispatch.NamedDispatchExtension() :> TestPrune.Extensions.ITestPruneExtension)

/// Where TestPrune keeps a worktree's test-impact index.
let testImpactDbPath (repoRoot: string) =
    Path.Combine(FsHotWatch.FsHwPaths.root repoRoot, "test-impact.db")

/// The placeholder a `coverage.argsTemplate` may use for the repository root.
[<Literal>]
let RepoRootPlaceholder = "{repoRoot}"

/// The coverage args template a test project runs with: its configured
/// `coverage.argsTemplate`, or the MTP-cobertura default, with every `{repoRoot}`
/// replaced by the absolute repository root (no trailing separator). `{output}` is left
/// for the TestPrune plugin to fill on each run.
let coverageArgsTemplateFor (repoRoot: string) (configured: string option) : string =
    let template =
        configured
        |> Option.defaultValue FsHotWatch.TestPrune.CoverageArtifacts.DefaultCoverageArgsTemplate

    if template.Contains(RepoRootPlaceholder) then
        template.Replace(RepoRootPlaceholder, Path.TrimEndingDirectorySeparator(Path.GetFullPath repoRoot))
    else
        template

/// Register plugins on the daemon based on the loaded configuration, with the test-prune
/// session starting in `testMode`.
let registerPluginsIn
    (testMode: FsHotWatch.TestPrune.TestMode)
    (daemon: Daemon)
    (repoRoot: string)
    (config: DaemonConfiguration)
    =
    // Configured preprocessors, in config order, BEFORE the built-in formatter: what a
    // generator writes is then formatted by the pinned formatter in the same pass.
    let absoluteUnder (p: string) =
        if Path.IsPathRooted(p) then
            p
        else
            Path.GetFullPath(Path.Combine(repoRoot, p))

    for p in config.Preprocessors do
        let timeoutSec =
            p.TimeoutSec
            |> Option.orElse config.TimeoutSec
            |> Option.defaultValue DefaultGlobalTimeoutSec

        let spec: FsHotWatch.CommandPreprocessor.Spec =
            { Name = p.Name
              Command = p.Command
              Args = p.Args
              WorkDir = p.WorkDir |> Option.map absoluteUnder |> Option.defaultValue repoRoot
              Trigger = p.Trigger
              Writes = p.Writes |> List.map absoluteUnder
              Timeout = TimeSpan.FromSeconds(float timeoutSec) }

        Logging.info "config" $"Registering preprocessor %s{p.Name}: %s{p.Command} %s{p.Args}"
        daemon.RegisterPreprocessor(FsHotWatch.CommandPreprocessor.create spec)

    // Format plugin. Both shapes run the repository's PINNED `dotnet fantomas`;
    // say which one at registration so the daemon log carries the
    // version before any file is touched, and say loudly when there is none — the
    // plugin will refuse every run until the pin exists, and that must not read as
    // a formatter that found nothing to do.
    let logFormatPin () =
        match FsHotWatch.Fantomas.FantomasTool.readPin repoRoot with
        | Result.Ok pin -> Logging.info "config" $"format: %s{FsHotWatch.Fantomas.FantomasTool.describe repoRoot pin}"
        | Result.Error e ->
            Logging.error
                "config"
                $"format: %s{FsHotWatch.Fantomas.FantomasTool.PinError.render e} — the format plugin refuses every run until then"

    match config.Format with
    | Auto ->
        Logging.info "config" "Registering FormatPreprocessor"
        logFormatPin ()

        // A preprocessor runs inside a change batch AND inside the scan, so an
        // unbounded one is the worse of the two to leave uncapped.
        // AUTOMATION-1436: what the formatter proved about a file's bytes is filed in the
        // outcome store, so a restart over an unchanged tree hands the tool nothing.
        // `FSHW_FORMAT_RECORDS=0` keeps the memo per process (for measuring the difference).
        let store =
            if resolveFormatRecords true Environment.GetEnvironmentVariable then
                Some(FsHotWatch.OutcomeStore.openFor repoRoot (Logging.info "format-records"))
            else
                None

        daemon.RegisterPreprocessor(
            FsHotWatch.Fantomas.FormatCheckPlugin.FormatPreprocessor(
                ?timeoutSec = config.TimeoutSec,
                ?store = (store |> Option.map (fun s -> s :> FsHotWatch.OutcomeRecords.IOutcomeStore))
            )
        )
    | Check ->
        Logging.info "config" "Registering FormatCheckPlugin (read-only)"
        logFormatPin ()
        daemon.RegisterHandler(FsHotWatch.Fantomas.FormatCheckPlugin.createFormatCheck repoRoot config.TimeoutSec)
    | Off -> ()

    // When includeOutsideRepo is false (default), the report-producing plugins
    // (analyzers, lint) skip compile items outside repoRoot (NuGet-injected
    // `_content` etc.); None disables the skip. obj/bin is always skipped
    // independently (PathFilter.isGeneratedPath).
    let outsideRepoScope = if config.IncludeOutsideRepo then None else Some repoRoot

    // Lint plugin
    if config.Lint then
        let lintConfigPath =
            let p = Path.Combine(repoRoot, "fsharplint.json")
            if File.Exists(p) then Some p else None

        match lintConfigPath with
        | Some path -> Logging.info "config" $"Registering LintPlugin with config: %s{path}"
        | None -> Logging.info "config" "Registering LintPlugin (no fsharplint.json found)"

        daemon.RegisterHandler(
            FsHotWatch.Lint.LintPlugin.createWith
                (match daemon.Displacement with
                 | FsHotWatch.TaskCache.DisplacementCapture.Captured displaced ->
                     FsHotWatch.Lint.LintPlugin.Shadow.On(
                         displaced,
                         (fun file options -> daemon.Host.Recheck(file, options))
                     )
                 | FsHotWatch.TaskCache.DisplacementCapture.Off -> FsHotWatch.Lint.LintPlugin.Shadow.Off)
                outsideRepoScope
                lintConfigPath
                None
                config.TimeoutSec
        )

    // Analyzers plugin
    match config.Analyzers with
    | Some a ->
        let toAbsolute (p: string) =
            if Path.IsPathRooted(p) then
                p
            else
                Path.GetFullPath(Path.Combine(repoRoot, p))

        let absolutePaths = a.Paths |> List.map toAbsolute

        let hintByAbsolutePath =
            a.BootstrapHints
            |> Map.toList
            |> List.map (fun (p, hint) -> toAbsolute p, hint)
            |> Map.ofList

        let resolvedPaths =
            resolveExistingPathsWithRetry Directory.Exists System.Threading.Thread.Sleep absolutePaths

        if resolvedPaths.Length < absolutePaths.Length then
            let missing =
                absolutePaths |> List.filter (Directory.Exists >> not) |> String.concat ", "

            Logging.warn
                "config"
                $"Analyzers: %d{resolvedPaths.Length}/%d{absolutePaths.Length} paths resolved (missing after retry: %s{missing})"

        // Build the handler unconditionally (even when resolvedPaths is empty) so
        // its per-path load result is known: that is what the fail-loud guard
        // inspects. The factory loads analyzers eagerly, so Init.Load is
        // the real per-path result.
        let scopeByAbsolutePath =
            a.Scopes
            |> Map.toList
            |> List.map (fun (p, scope) -> toAbsolute p, scope)
            |> Map.ofList

        // AUTOMATION-1585: each analysis is filed box-wide as an `analyze` record, so daemons
        // at different trees stop evicting each other's analyses. Records name files under
        // the repository root, so with `includeOutsideRepo` (no root to scope to) there are none.
        let records =
            match
                resolveAnalyzerRecords config.AnalyzerRecords Environment.GetEnvironmentVariable, outsideRepoScope
            with
            | FsHotWatch.Analyzers.AnalyzeRecords.Off, _ -> None
            | _, None ->
                Logging.warn "config" "analyzerRecords: off, because includeOutsideRepo leaves no repository root"
                None
            | mode, Some _ ->
                Logging.info
                    "config"
                    $"analyzerRecords: %s{FsHotWatch.Analyzers.AnalyzeRecords.RecordMode.toString mode}"

                let wiring: FsHotWatch.Analyzers.AnalyzeRecords.Wiring =
                    { Store = FsHotWatch.OutcomeStore.openFor repoRoot (Logging.info "analyze-records")
                      RecordMode = mode
                      Toolchain = FsHotWatch.DotnetToolchain.identity repoRoot
                      Log = Logging.warn "analyze-records"
                      Trace = Logging.debug "analyze-records"
                      // AUTOMATION-1816 step 2b: the nightly shadow rebuilds the key reuse
                      // would have read from each file's key parts.
                      ReuseKeys =
                        match nightlyShadowOf config.Cache with
                        | FsHotWatch.InMemoryCheckCache.NightlyShadow.OnLandHost _ ->
                            FsHotWatch.Analyzers.AnalyzeRecords.ReuseKeys.Kept(fun file options ->
                                daemon.Host.Recheck(file, options))
                        | FsHotWatch.InMemoryCheckCache.NightlyShadow.Off ->
                            FsHotWatch.Analyzers.AnalyzeRecords.ReuseKeys.NotKept }

                Some wiring

        let handler =
            FsHotWatch.Analyzers.AnalyzersPlugin.createRecorded
                records
                outsideRepoScope
                resolvedPaths
                scopeByAbsolutePath
                config.TimeoutSec
                a.FailOnSeverity

        // Fail-loud — see `analyzerLoadFailure`. Every ORIGINAL configured path counts: 0 if
        // it was dropped during resolution (missing after retry), else the plugin's count.
        match analyzerLoadFailure (fun p -> Map.tryFind p hintByAbsolutePath) absolutePaths handler.Init.Load with
        | Some message -> raise (ConfigErrorException message)
        | None ->
            // Every configured path loaded ≥1 here, or the set was refused for its FCS band
            // (0 loaded; the plugin logged the refusal and turns every run red with it).
            let loadedCount = handler.Init.LoadedCount

            Logging.info
                "config"
                $"Registering AnalyzersPlugin with %d{resolvedPaths.Length} paths (%d{loadedCount} analyzers loaded)"

            daemon.RegisterHandler(handler)
    | None -> ()

    // Build plugin(s)
    match config.Build with
    | Some builds when not builds.IsEmpty ->
        let testProjectNames =
            match config.Tests with
            | Some t -> t.Projects |> List.map (fun p -> p.Project)
            | None -> []

        for b in builds do
            Logging.info "config" $"Registering BuildPlugin: %s{b.Command} %s{b.Args}"

            let buildTimeout = b.TimeoutSec |> Option.orElse config.TimeoutSec

            daemon.RegisterHandler(
                // Case 1 promotes the corrected issue
                // detector: a cached or freshly returned success must describe the
                // current graph outputs, not a deleted, older, or divergent artifact.
                FsHotWatch.Build.BuildPlugin.create
                    b.Command
                    b.Args
                    []
                    daemon.Graph
                    testProjectNames
                    b.BuildTemplate
                    b.DependsOn
                    buildTimeout
            )
    | _ -> ()

    // TestPrune plugin
    match config.Tests with
    | Some t ->
        let dbPath = testImpactDbPath repoRoot
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)) |> ignore

        let testConfigs =
            t.Projects
            |> List.map (fun p ->
                { TestConfig.Project = p.Project
                  Command = p.Command
                  Args = p.Args
                  Group = p.Group
                  Environment = p.Environment
                  FilterTemplate = p.FilterTemplate
                  ClassJoin = p.ClassJoin
                  TimeoutSec = p.TimeoutSec
                  ReportVerificationFormat = p.ReportVerificationFormat
                  AlwaysClasses = p.AlwaysClasses
                  Starvation = p.Starvation
                  CheckSkip = p.CheckSkip
                  NameHungTests = p.NameHungTests
                  Weight = p.Weight })

        // fail LOUD and SPECIFIC. `runShellSteps` names the step,
        // its exit code and its output; raising `describe` means the plugin's
        // `runTests failed: …` wrapper now carries that instead of a bare colon.
        // The plugin hands over the run id so the steps' timings are
        // filed under that run, where the CLI's verdict publisher reads them back —
        // including the failing step of a fail-fast chain, which ran and cost time.
        let beforeRun =
            t.BeforeRun
            |> Option.map (fun steps ->
                fun (runId: Guid) (track: HookStep.Tracker) ->
                    match runShellSteps "beforeRun" config.TimeoutSec repoRoot track steps with
                    | HookOk timings -> HookTimings.record repoRoot runId timings
                    | HookFailed(timings, failure) ->
                        HookTimings.record repoRoot runId timings
                        let message = HookFailure.describe failure
                        Logging.error "beforeRun" message
                        failwith message)

        // Coverage paths — resolve per-project artifact locations (respecting per-project opt-out).
        // TestPrune itself decides whether a given run writes baseline.json or partial.json
        // and performs the merge step; this function only exposes the three paths per project.
        let projectsByName = t.Projects |> List.map (fun p -> p.Project, p) |> Map.ofList

        let coverageCollectionExcludedProjects =
            t.Projects
            |> List.filter (fun p -> not p.CollectCoverage)
            |> List.map (fun p -> p.Project)
            |> Set.ofList

        // Coverage artifacts live under <repoRoot>/<tests.coverageDir>/<project>/
        // so external coverage tools (e.g. coverageratchet invoked via a
        // fileCommands afterTests entry) can read the cobertura output. The
        // output directory is configurable via `tests.coverageDir` (default
        // `"coverage"`). Per-project collection opt-out is honored separately
        // from consumer-ratchet participation.
        // The ArgsTemplate is per-project (defaults to the MTP-cobertura template),
        // so alternate test runners can swap in their own coverage invocation
        // without patching the plugin.
        let coveragePaths =
            Some(fun (project: string) ->
                if coverageCollectionExcludedProjects.Contains(project) then
                    None
                else
                    let outputDir = Path.Combine(repoRoot, t.CoverageDir, project)
                    Directory.CreateDirectory(outputDir) |> ignore

                    let argsTemplate =
                        Map.tryFind project projectsByName
                        |> Option.bind (fun p -> p.CoverageArgsTemplate)
                        |> coverageArgsTemplateFor repoRoot

                    Some
                        { FsHotWatch.TestPrune.CoverageArtifacts.CoveragePaths.Baseline =
                            Path.GetFullPath(
                                Path.Combine(outputDir, FsHotWatch.TestPrune.CoverageArtifacts.BaselineName)
                            )
                          Partial =
                            Path.GetFullPath(
                                Path.Combine(outputDir, FsHotWatch.TestPrune.CoverageArtifacts.PartialName)
                            )
                          // Single SHARED cobertura for EVERY project: the TestPrune DB
                          // unions coverage across all test projects, then emits once to
                          // this one file (no per-project subdir) — what coverageratchet checks.
                          Cobertura =
                            Path.GetFullPath(
                                Path.Combine(
                                    repoRoot,
                                    t.CoverageDir,
                                    FsHotWatch.TestPrune.CoverageArtifacts.CoberturaName
                                )
                            )
                          IncludeInRatchet = projectsByName.[project].Coverage
                          ArgsTemplate = argsTemplate
                          RuntimeSelection = projectsByName.[project].RuntimeSelection })

        // Extension factories — invoked by the plugin with its own DB, so the
        // RouteStore/SymbolStore an extension captures is guaranteed to be the
        // same DB the plugin queries against.
        let buildExtensions =
            match t.Extensions with
            | [] -> None
            | exts -> Some(fun db -> buildTestExtensions db exts)

        Logging.info "config" $"Registering TestPrunePlugin with %d{testConfigs.Length} test projects"

        // `tests.excluded`, resolved to the project identities the symbol index keys
        // tests by, against the solution and the CURRENT discovered projects. A declared,
        // reasoned exclusion is what lets debt covered only by that project leave the
        // queue; any other unconfigured covering project keeps it owed.
        let excludedProjects =
            SolutionScope.createExclusionResolver repoRoot t.Solution t.Excluded (fun () ->
                daemon.Graph.GetAllProjects() |> List.map AbsProjectPath.value)

        // `tests.traces`: recorded per project unless it says `"traces": false`. `None`
        // (the key absent) launches every project exactly as it does without traces.
        let untracedProjects =
            t.Projects
            |> List.filter (fun p -> not p.Traces)
            |> List.map (fun p -> p.Project)
            |> Set.ofList

        let weaveOverrides =
            t.Projects
            |> List.choose (fun p -> p.TraceWeave |> Option.map (fun weave -> p.Project, weave))
            |> Map.ofList

        let handler =
            createWithTracesIn
                config.Exclude
                testMode
                t.MaxParallelProjects
                t.RestartFrom
                t.Traces
                untracedProjects
                weaveOverrides
                excludedProjects
                dbPath
                t.Selection
                repoRoot
                (Some testConfigs)
                buildExtensions
                beforeRun
                None
                coveragePaths
                t.DependsOn

        daemon.RegisterHandler(handler)
    | None -> ()

    // File commands
    for fc in config.FileCommands do
        let parsedPattern = fc.Pattern |> Option.map FsHotWatch.Watcher.FilePattern.parse

        let trigger: FsHotWatch.FileCommand.FileCommandPlugin.CommandTrigger =
            { FilePattern =
                parsedPattern
                |> Option.map (fun p -> fun (path: string) -> FsHotWatch.Watcher.FilePattern.matches p path)
              AfterTests = fc.AfterTests }

        Logging.info "config" $"Registering FileCommandPlugin: %s{fc.PluginName} → %s{fc.Command} %s{fc.Args}"

        let fcTimeout = fc.TimeoutSec |> Option.orElse config.TimeoutSec

        daemon.RegisterHandler(
            FsHotWatch.FileCommand.FileCommandPlugin.create
                (FsHotWatch.PluginFramework.PluginName.create fc.PluginName)
                trigger
                fc.Command
                fc.Args
                repoRoot
                fcTimeout
        )

        // Expose the parsed pattern to the host so the rerun IPC endpoint
        // can synthesize a matching fake file path.
        match parsedPattern with
        | Some pattern -> daemon.Host.RegisterFileCommandPattern(fc.PluginName, pattern)
        | None -> ()

    // Coverage plugin: one handler grading every floor set.
    let floorSet
        (cov:
            {| ConfigPath: string
               SearchDir: string
               Reports: string list option
               Projects: string list option |})
        =
        let absolute (path: string) =
            if Path.IsPathRooted path then
                path
            else
                Path.GetFullPath(Path.Combine(repoRoot, path))

        let absConfigPath = absolute cov.ConfigPath

        if not (File.Exists absConfigPath) then
            Logging.warn "config" $"CoveragePlugin: configPath does not exist: %s{absConfigPath}"

        let reports =
            match cov.Projects, cov.Reports with
            | Some projects, _ -> FsHotWatch.Coverage.Judgement.CoverageReports.OfRun(repoRoot, projects)
            | None, Some paths ->
                paths
                |> List.map absolute
                |> FsHotWatch.Coverage.Judgement.CoverageReports.Named
            | None, None ->
                let absSearchDir = absolute cov.SearchDir

                if not (Directory.Exists absSearchDir) then
                    Logging.warn "config" $"CoveragePlugin: searchDir does not exist: %s{absSearchDir}"

                FsHotWatch.Coverage.Judgement.CoverageReports.SearchUnder absSearchDir

        let source =
            match reports with
            | FsHotWatch.Coverage.Judgement.CoverageReports.Named paths ->
                let listed = String.concat ", " paths
                $"reports=%s{listed}"
            | FsHotWatch.Coverage.Judgement.CoverageReports.OfRun(_, projects) ->
                let listed = String.concat ", " projects
                $"run reports of %s{listed}"
            | FsHotWatch.Coverage.Judgement.CoverageReports.SearchUnder dir -> $"searchDir=%s{dir}"

        Logging.info "config" $"Registering CoveragePlugin: config=%s{absConfigPath} %s{source}"

        ({ ConfigPath = absConfigPath
           Reports = reports }
        : FsHotWatch.Coverage.CoveragePlugin.FloorSet)

    match config.Coverage with
    | [] -> ()
    | sets -> daemon.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.createSets (sets |> List.map floorSet))

/// The environment variable that overrides `tests.runOn` for one daemon: `"change"` or
/// `"request"`, read when the daemon starts. Whatever starts a daemon sets it — a worker
/// pool, say — so one checkout's daemons can hold their runs while the shared
/// `.fshw.json` keeps every other checkout's default. Unset or empty, the config decides.
[<Literal>]
let TestsRunOnEnvVar = "FSHW_TESTS_RUN_ON"

/// `tests.runOn`, overridden by `env` (`TestsRunOnEnvVar`'s value). An unknown value is
/// refused, not read as the default: a typo would launch the runs the override exists to hold.
let resolveTestRunTrigger (env: string option) (configured: TestRunTrigger) : TestRunTrigger =
    match env |> Option.map (fun value -> value.Trim()) with
    | None
    | Some "" -> configured
    | Some "change" -> TestRunTrigger.OnChange
    | Some "request" -> TestRunTrigger.OnRequest
    | Some other -> refuseUnknown TestsRunOnEnvVar other (jsonStrings [ "change"; "request" ])

/// What a daemon does with the test runs its builds leave owed before any command has asked
/// for one.
[<RequireQualifiedAccess>]
type OwedRuns =
    /// What `tests.runOn` says.
    | AsConfigured
    /// None launches until `check` or `confirm` asks; from then on, what `tests.runOn` says
    /// (`--hold-owed-runs`, FSHW-221).
    | Held

/// The mode a daemon session's test runs start in, given `env` (`TestsRunOnEnvVar`'s
/// value): `tests.runOn` or its override says whether its builds launch the runs they
/// leave owed (`TestMode.initial`), or only a command does. `owedRuns` holds those of a
/// daemon that would launch them.
let daemonTestModeWith
    (owedRuns: OwedRuns)
    (env: string option)
    (config: DaemonConfiguration)
    : FsHotWatch.TestPrune.TestMode =
    match config.Tests, owedRuns with
    | Some t, _ when resolveTestRunTrigger env t.RunOn = TestRunTrigger.OnRequest ->
        FsHotWatch.TestPrune.TestMode.startingWith false
    | _, OwedRuns.Held -> FsHotWatch.TestPrune.TestMode.heldUntilAsked
    | _, OwedRuns.AsConfigured -> FsHotWatch.TestPrune.TestMode.initial

/// `daemonTestModeWith` this process's `TestsRunOnEnvVar`.
let daemonTestMode (owedRuns: OwedRuns) (config: DaemonConfiguration) : FsHotWatch.TestPrune.TestMode =
    daemonTestModeWith owedRuns (Environment.GetEnvironmentVariable TestsRunOnEnvVar |> Option.ofObj) config

/// Register plugins on the daemon based on the loaded configuration, for a daemon session.
let registerPlugins (daemon: Daemon) (repoRoot: string) (config: DaemonConfiguration) =
    registerPluginsIn (daemonTestMode OwedRuns.AsConfigured config) daemon repoRoot config

/// Register plugins for a `--run-once` session. The command that runs it asked for its
/// runs, so its builds launch them whatever `tests.runOn` says.
let registerRunOncePlugins (daemon: Daemon) (repoRoot: string) (config: DaemonConfiguration) =
    registerPluginsIn FsHotWatch.TestPrune.TestMode.initial daemon repoRoot config

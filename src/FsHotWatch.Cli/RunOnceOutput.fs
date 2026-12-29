module FsHotWatch.Cli.RunOnceOutput

open System
open System.Text
open CommandTree
open FsHotWatch.Events
open FsHotWatch.ErrorLedger
open FsHotWatch.PluginHost

/// CLI-side view of a plugin's status. The wire deliberately carries only the
/// state tag, timestamps, and the failure diagnosis — the verdict (summary +
/// elapsed) travels exclusively in the run record (`lastRun`), the ONE channel
/// the renderer reads. Parsing into the daemon's `PluginStatus` would force
/// the CLI to fabricate a `RunVerdict` from untrusted wire input — the content-free
/// ✓ that `RunVerdict` exists to prevent — so the CLI has its own verdict-free shape
/// instead.
[<RequireQualifiedAccess; NoComparison>]
type StatusView =
    | Idle
    /// `since` is the daemon's wall-clock start stamp, shown as a time of day. `clock` is how
    /// long the run has gone on, and been without progress, in the daemon's awake time, which
    /// the wedge is judged on (AUTOMATION-1489, FSHW-130); `None` from an older daemon that does not send it.
    | Running of since: DateTime * clock: RunningClock option
    | Completed of at: DateTime
    | Failed of error: string * at: DateTime
    /// The daemon SENT a status and this build could not read it — an unrecognized
    /// tag, a `since` that will not parse, a status that is not even an object.
    ///
    /// Its own case, because the alternatives all fail OPEN. Rounding it to `Idle`
    /// makes the plugin quiescent, clean and INVISIBLE — `Verdict.pluginVerdicts`
    /// omits an idle plugin with no run record, so it vanishes from `plugins[]`
    /// altogether, and a verdict over a clean ledger goes green. Dropping the plugin
    /// from the map is worse still.
    ///
    /// A live cross-version hazard: an "old CLI, new daemon" pairing can carry status
    /// tags the CLI has no name for. Same policy as `Verdict.read` — an unknown state
    /// is not a passing state.
    | Unreadable of reason: string

module StatusView =
    /// Project the daemon's in-process status (run-once path) to the CLI view.
    ///
    /// Total, and note there is no `Unreadable` here: in-process we hold the daemon's
    /// own `PluginStatus` value, not a wire encoding of it. Absence of an answer is not
    /// a possible state, so it is not a representable one.
    ///
    /// `clockOf` is the host's `PluginHost.RunningClockOf` for this plugin.
    let ofPluginStatus (clockOf: DateTime -> RunningClock option) (status: PluginStatus) : StatusView =
        match status with
        | Idle -> StatusView.Idle
        | Running since -> StatusView.Running(since, clockOf since)
        | Completed(at, _) -> StatusView.Completed at
        | Failed(error, at, _) -> StatusView.Failed(error, at)

    /// How long a Running plugin has run and been without progress, as its wedge is judged: on
    /// the daemon's awake clock.
    ///
    /// The one place the CLI takes a Running plugin's age from its own wall clock: an older
    /// daemon's reply carries no clock (`clock = None`), nor any word of progress, so the whole
    /// age counts as silence. The wall age counts any sleep
    /// of the box, so it is never shorter than the awake age: the fallback can call a
    /// running plugin wedged after a sleep, as every CLI did before AUTOMATION-1489, but can
    /// never hide a wedge. A verb that brings the daemon up (`ensureDaemon`) restarts a
    /// daemon of another binary first, so an older reply mostly reaches observers such as
    /// `fshw status`.
    let runningClock (now: DateTime) (since: DateTime) (clock: RunningClock option) : RunningClock =
        match clock with
        | Some measured -> measured
        | None ->
            let age = if now > since then now - since else TimeSpan.Zero

            { Age = age
              Phase = RunPhase.Working age }

    /// How long a Running plugin has run (`runningClock`).
    let runningAge (now: DateTime) (since: DateTime) (clock: RunningClock option) : TimeSpan =
        (runningClock now since clock).Age

type ParsedPluginStatus =
    { Status: StatusView
      Subtasks: Subtask list
      ActivityTail: string list
      LastRun: RunRecord option
      Diagnostics: DiagnosticCounts }

module ParsedPluginStatus =
    /// Did the run behind this status VERIFY NOTHING — did it complete having executed
    /// no test at all?
    ///
    /// Read off the run record's OUTCOME: `RunOutcome.VerifiedNothing` is the case the
    /// daemon records for it, so this is a structural question, not a
    /// match on the summary's words. THE definition, so the three surfaces that must
    /// refuse a `✓` for it — compact, verbose, and `pluginOutcomeOf` (which drives both
    /// agent mode and `plugins[]` in the verdict file) — cannot disagree about which
    /// runs those are.
    ///
    /// FALSE when there is no run record: that absence is its own fail-closed rule
    /// (`CompletedNoRecordText`), with its own words, and answering "verified nothing"
    /// here would put the wrong sentence on it.
    let verifiedNothing (parsed: ParsedPluginStatus) : bool =
        match parsed.LastRun with
        | Some { Outcome = VerifiedNothing _ } -> true
        | _ -> false

/// Describes a FileCommand-style plugin run for staleness detection: when did
/// it last start, and what input files (relative to repoRoot) does it depend on?
type PluginRunInfo =
    { Name: string
      LastRunStarted: System.DateTime
      RepoRoot: string
      Args: string }

/// For each plugin, return the input files modified after the plugin's last
/// run started. A non-empty list signals that the plugin's reported errors
/// (or absence thereof) may not reflect current input — typically because the
/// daemon has cached output keyed without the changed file.
///
/// Defense-in-depth against cache-key gaps. Even if a plugin's salt covers
/// its inputs (as FileCommandPlugin's now does), this surfaces the same hint
/// for plugins that don't.
let detectStalePluginInputs (plugins: PluginRunInfo list) : (string * string list) list =
    plugins
    |> List.choose (fun p ->
        let stale =
            FsHotWatch.FileCommand.FileCommandPlugin.argsStalerThan p.RepoRoot p.Args p.LastRunStarted

        if stale.IsEmpty then None else Some(p.Name, stale))

/// The run info of each configured file command whose plugin has a last run in
/// `statuses`. A file command that never ran has no run for its inputs to be newer than.
let runInfoOfFileCommands
    (repoRoot: string)
    (config: DaemonConfig.DaemonConfiguration)
    (statuses: Map<string, ParsedPluginStatus>)
    : PluginRunInfo list =
    config.FileCommands
    |> List.choose (fun fc ->
        Map.tryFind fc.PluginName statuses
        |> Option.bind (fun p -> p.LastRun)
        |> Option.map (fun lastRun ->
            { Name = fc.PluginName
              LastRunStarted = lastRun.StartedAt
              RepoRoot = repoRoot
              Args = fc.Args }))

/// The warning for `stale` inputs; `None` when nothing is stale.
let formatStalenessWarning (stale: (string * string list) list) : string option =
    if List.isEmpty stale then
        None
    else
        let sb = StringBuilder()

        sb.AppendLine($"%s{Color.yellow}warning%s{Color.reset}: cached output may be stale")
        |> ignore

        for (plugin, files) in stale do
            for file in files do
                sb.AppendLine($"  [%s{plugin}] %s{file} modified after last run") |> ignore

            sb.AppendLine($"  → run `fshw rerun %s{plugin}` to refresh") |> ignore

        Some(sb.ToString().TrimEnd('\n', '\r'))

/// The label a rendered entry carries, or `None` for a severity that is not rendered.
let private actionableLabel (severity: DiagnosticSeverity) : string option =
    match severity with
    | Error -> Some $"%s{Color.red}error%s{Color.reset}: "
    | Warning -> Some $"%s{Color.yellow}warning%s{Color.reset}: "
    // A "waiting on build" deferral is actionable context worth showing (it explains a
    // non-green run), so render it too — and an abort all the more so: it is the whole
    // reason the run has no verdict. It has its own label, never `error`, so a reader
    // can tell a dead runner from a broken test at a glance.
    | Deferred -> Some $"%s{Color.yellow}waiting on build%s{Color.reset}: "
    | HostAborted -> Some $"%s{Color.yellow}ABORTED (nothing verified)%s{Color.reset}: "
    | Info
    | Hint -> None

/// Format the errors section with colored severity labels.
/// Groups errors by file with colored severity.
let formatErrors (errors: Map<string, (string * ErrorEntry) list>) : string =
    let actionable =
        errors
        |> Map.map (fun _ entries ->
            entries
            |> List.choose (fun (pluginName, e) ->
                actionableLabel e.Severity |> Option.map (fun label -> pluginName, e, label)))
        |> Map.filter (fun _ entries -> not entries.IsEmpty)

    if actionable.IsEmpty then
        $"%s{Color.green}No errors%s{Color.reset}"
    else
        let sb = StringBuilder()
        let mutable errorCount = 0
        let mutable warnCount = 0

        for KeyValue(file, entries) in actionable do
            sb.AppendLine() |> ignore
            sb.AppendLine($"%s{Color.bold}%s{file}%s{Color.reset}") |> ignore

            for (pluginName, entry, severityLabel) in entries do
                match entry.Severity with
                | Error -> errorCount <- errorCount + 1
                | Warning -> warnCount <- warnCount + 1
                | _ -> ()

                sb.AppendLine(
                    $"  %s{Color.dim}[%s{pluginName}]%s{Color.reset} L%d{entry.Line}: %s{severityLabel}%s{entry.Message}"
                )
                |> ignore

        sb.AppendLine() |> ignore
        let fileCount = actionable.Count

        let summary =
            match
                DiagnosticCounts.summary
                    { Errors = errorCount
                      Warnings = warnCount }
            with
            | "" -> "No errors"
            | s -> s

        sb.Append($"%s{summary} in %d{fileCount} file(s)") |> ignore
        sb.ToString().TrimEnd('\n', '\r')

/// The most build errors `test-rerun` lists. An agent envelope carries 40 lines, and a
/// rerun's notices come before these.
[<Literal>]
let MaxListedBuildErrors = 20

/// Where the build plugin's errors are on disk, relative to the repository root.
let BuildErrorsRelativePath =
    ".fshw/errors/" + FsHotWatch.FileErrorReporter.errorFileName "build" "<build>"

/// The errors of a failed build, one line each as the build printed them, then their count
/// and the file that holds them all when the list is cut. MSBuild prints an error once as it
/// happens and again in its summary, so repeats are dropped.
let buildErrorLines (entries: ErrorEntry list) : string list =
    let errors =
        entries
        |> List.filter (fun e -> e.Severity = DiagnosticSeverity.Error)
        |> List.map (fun e -> e.Detail |> Option.defaultValue e.Message)
        |> List.distinct

    let shown =
        errors |> List.truncate MaxListedBuildErrors |> List.map (fun e -> $"  %s{e}")

    if errors.Length > MaxListedBuildErrors then
        shown
        @ [ $"  %d{MaxListedBuildErrors} of %d{errors.Length} errors listed; %s{BuildErrorsRelativePath} holds them all" ]
    else
        shown

/// Verify at least one discoverable `.fsproj` exists before any expensive
/// daemon work. Returns `Some 2` (config-error exit code) and emits a
/// clear stderr message when no project would be discovered — the caller
/// is expected to exit with that code rather than continue. Returns
/// `None` when at least one project would be picked up.
///
/// Used by both daemon-mode startup (`fshw start`) and the run-once paths
/// (`fshw check --run-once`, `fshw build --run-once`, etc.) so every entry point
/// fails fast on misconfiguration. Zero projects almost always means a wrong working
/// directory or an over-eager `.fshw.json` exclude pattern, and the daemon has no
/// useful behavior to provide in that state.
let failIfNoProjects (repoRoot: string) (excludePatterns: string list) : int option =
    let isExcluded = FsHotWatch.PathFilter.isExcludedPath repoRoot excludePatterns

    // SafeWalk (not `SearchOption.AllDirectories`): symlink-safe + depth-capped,
    // and LAZY — `Seq.exists` stops at the first project instead of materialising
    // every .fsproj in the repo just to answer "is there at least one?".
    let hasProject =
        [ "src"; "tests" ]
        |> List.map (fun d -> System.IO.Path.Combine(repoRoot, d))
        |> List.filter System.IO.Directory.Exists
        |> List.exists (fun dir ->
            FsHotWatch.SafeWalk.bestEffortFilePaths FsHotWatch.SafeWalk.ToolingExcludedDirs "*.fsproj" dir
            |> Seq.exists (fun f -> not (isExcluded f)))

    if hasProject then
        None
    else
        eprintfn
            "fshw: no projects discovered under %s. Check `.fshw.json` exclude patterns or working directory."
            repoRoot

        Some 2

/// Run `run` under the run-once progress display: a spinner on a terminal, nothing else.
let withRunOnceDisplay (run: unit -> 'a) : 'a =
    if UI.isInteractive then
        UI.withSpinnerQuiet "Running checks" run
    else
        run ()

/// Build a parsed-status map from the daemon's host, for use by the progress renderer.
let snapshotHost (host: FsHotWatch.PluginHost.PluginHost) (statuses: Map<string, PluginStatus>) =
    let counts = host.GetDiagnosticCountsByPlugin()

    statuses
    |> Map.map (fun name status ->
        let snap = host.GetActivitySnapshot(name)

        { Status = StatusView.ofPluginStatus (fun since -> host.RunningClockOf(name, since)) status
          Subtasks = snap.Subtasks
          ActivityTail = snap.ActivityTail
          LastRun = snap.LastRun
          Diagnostics = Map.tryFind name counts |> Option.defaultValue DiagnosticCounts.empty })

/// Run a daemon in run-once mode through `runOnce` (`ScanHeartbeat.runOnceWithProgress`,
/// as every other run-once path), and report results.
let runOnceAndReport
    (runOnce: FsHotWatch.Daemon.Daemon -> Map<string, PluginStatus>)
    (renderSummary: Map<string, ParsedPluginStatus> -> string)
    (noWarnFail: bool)
    (createDaemon: string -> FsHotWatch.Daemon.Daemon)
    (repoRoot: string)
    (config: DaemonConfig.DaemonConfiguration)
    (pluginName: string option)
    : int =
    match failIfNoProjects repoRoot config.Exclude with
    | Some exitCode -> exitCode
    | None ->

        let daemon = createDaemon repoRoot
        DaemonConfig.registerRunOncePlugins daemon repoRoot config
        let statuses = runOnce daemon
        daemon.Host.PruneVanishedErrors(System.IO.File.Exists) |> ignore

        let allErrors =
            match pluginName with
            | Some name ->
                daemon.Host.GetErrorsByPlugin(name)
                |> Map.map (fun _ entries -> entries |> List.map (fun e -> name, e))
            | None -> daemon.Host.GetErrors()

        let failCount =
            allErrors
            |> Map.toList
            |> List.collect snd
            |> List.filter (fun (_, e) -> ErrorEntry.isFailing (not noWarnFail) e)
            |> List.length

        let parsed = snapshotHost daemon.Host statuses
        let summary = renderSummary parsed

        if summary <> "" then
            eprintfn "%s" summary

        eprintfn "%s" (formatErrors allErrors)

        // Defense-in-depth against cache-key gaps — see `detectStalePluginInputs`.
        let staleInputs =
            runInfoOfFileCommands repoRoot config parsed |> detectStalePluginInputs

        formatStalenessWarning staleInputs |> Option.iter (eprintfn "%s")

        if failCount > 0 then 1 else 0

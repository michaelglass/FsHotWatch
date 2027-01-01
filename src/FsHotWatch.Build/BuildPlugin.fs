module FsHotWatch.Build.BuildPlugin

open System
open System.IO
open FsHotWatch.Events
open FsHotWatch.ErrorLedger
open FsHotWatch.Logging
open FsHotWatch.ProcessHelper
open FsHotWatch.Lifecycle
open FsHotWatch.PluginFramework
open FsHotWatch.StaleArtifacts
open FsHotWatch.StringHelpers

type BuildOutcome =
    /// `rebuilt` is how many of the projects the output names this build re-emitted,
    /// or `None` when that was not measured. MSBuild names every project it visited,
    /// up-to-date ones included, so the named count alone is the solution's size.
    | BuildPassed of output: string * rebuilt: int option
    /// Build subprocess returned success but post-build verification found one
    /// or more stale DLLs (MSBuild's incremental cache likely lied). Demoted
    /// here so downstream plugins receive BuildFailed and never run against
    /// stale artifacts. Carries the structured stale-artifact list so cache
    /// replay reproduces the same diagnostic deterministically.
    | BuildArtifactsStale of stale: StaleArtifact list * output: string
    | BuildOutputFailed of outputs: string list
    /// The build answered nothing about its inputs: it was stopped (its budget ran out,
    /// something killed it), could not be run, left a copy undone, or failed without one
    /// error line. Red for this check, and never stored: the next check of the same tree
    /// builds again (FSHW-190, FSHW-187). `cause` is the one-line reason.
    | BuildStopped of cause: string * outputs: string list

/// A `force-rebuild` request, stamped so only a build LAUNCHED after it can spend it.
///
/// A bare flag has no identity: any `BuildDone` looks like the one that answered it. A
/// build already in flight when the request folds read its inputs and wrote `bin/`
/// before anyone asked, yet its completion would spend the request and the next lookup
/// would replay the very cache the request exists to refuse. Stamps make that
/// unrepresentable: requests count up, a build records the count it launched under,
/// and its completion can spend no request newer than that.
///
/// One record suffices for the in-flight build because the framework single-flights
/// "build" and holds the slot until the result folds: no second build can launch (and
/// overwrite `LaunchedUnder`) between a build finishing and its `BuildDone` folding.
type ForceRebuildStamp =
    {
        /// How many requests have arrived. Monotonic; the newest request's stamp.
        Requested: int64
        /// The `Requested` count when the in-flight (or last) build was launched.
        LaunchedUnder: int64
        /// The newest request a COMPLETED build answered.
        Spent: int64
    }

    /// A request is owed that no completed build has answered.
    member this.Pending = this.Requested > this.Spent

module ForceRebuildStamp =
    let none =
        { Requested = 0L
          LaunchedUnder = 0L
          Spent = 0L }

    /// A new request, newer than every build launched so far.
    let request (stamp: ForceRebuildStamp) =
        { stamp with
            Requested = stamp.Requested + 1L }

    /// A build launched now answers every request made so far — and none made later.
    let launched (stamp: ForceRebuildStamp) =
        { stamp with
            LaunchedUnder = stamp.Requested }

    /// The in-flight build completed: it spends what it launched under, never more.
    /// `max` because a completion can never un-spend an older answer.
    let completed (stamp: ForceRebuildStamp) =
        { stamp with
            Spent = max stamp.Spent stamp.LaunchedUnder }

/// The build plugin has no in-flight build of its own (the framework's
/// `RunExclusive "build"` owns single-flighting). `PendingFiles` buffers
/// file changes that arrived before this plugin's `dependsOn` were satisfied.
/// Every source change — test files included — drives a real build; skipping it
/// for test-only changes leaves a stale on-disk test DLL for
/// `dotnet run --no-build` to execute (see ADR-012). `LastBuild` carries the most
/// recent build's lifecycle.
type BuildState =
    {
        LastBuild: Lifecycle<Idle, BuildOutcome option>
        PendingFiles: FileChangeKind list
        SatisfiedDeps: Set<string>
        /// Test/coverage hosts instrument binaries in place. File changes remain
        /// owed, but MSBuild must not rewrite those outputs until every active run
        /// has emitted its matching completion boundary.
        ActiveTestRuns: Set<Guid>
        /// The next build must run for real, not replay, while `ForceRebuild.Pending`.
        /// Requested by the `force-rebuild` intent and spent only by the completion of a
        /// build launched after the request — see `ForceRebuildStamp`.
        ForceRebuild: ForceRebuildStamp
        /// What the last completed build EARNED, when it failed: a red build runs no
        /// tests and analyses nothing, so it mints neither receipt, and an evidence wait
        /// had nothing to end on over a tree whose answer was already on the screen.
        /// `None` after a build that passed — a green build is not evidence of itself; the
        /// runs it enables earn that.
        BuildFailure: FsHotWatch.Events.CompletedBuildFailure option
        /// When the most recently launched build started. An input written after that
        /// moment may have been read by that build BEFORE the write, while its output is
        /// stamped after it — see `restampEditedSince`.
        LastBuildStartedAt: DateTime option
    }

    interface FsHotWatch.Events.ICompletedBuildFailureState with
        member this.CompletedBuildFailure = this.BuildFailure

/// Internal message posted from the async build runner back to the plugin's
/// own mailbox. Carries the outcome AND the parsed diagnostic entries so the
/// synchronous Custom handler can apply them to the error ledger and emit
/// BuildCompleted within the framework's per-event capture window — required
/// for the task cache to record errors and downstream emissions on terminal
/// status. The summary is deliberately NOT carried: the handler derives it from
/// the outcome via `buildSummary`, the same pure helper the worker logs with, so
/// the two can never disagree.
type BuildMsg =
    /// `launchedUnder` is the build key of the inputs as they were when the command started,
    /// the only key its result may be stored under: an edit that lands while it runs is in the
    /// tree by the time this message folds, and not in what was built. `None` when the command
    /// never started, or its inputs could not be read then: such a result is not stored.
    | BuildDone of
        outcome: BuildOutcome *
        entries: ErrorEntry list *
        elapsed: TimeSpan *
        launchedUnder: ContentHash option
    /// The `force-rebuild` command's intent. The command acknowledges once the state
    /// this message folds into is committed.
    | ForceRebuildRequested

/// Whether a build worker's result leaves the shared artifacts usable. A worker only
/// returns `BuildDone`; any other message says nothing about artifacts, so it cannot
/// vouch for them.
let internal classifyBuildMsg (summary: BuildOutcome -> ErrorEntry list -> string) (message: BuildMsg) =
    match message with
    | BuildDone(BuildPassed _, _, _, _) -> Ready
    | BuildDone(BuildArtifactsStale(stale, _), _, _, _) -> Invalid(Unusable.StaleOutputs stale)
    | BuildDone((BuildOutputFailed _ | BuildStopped _) as outcome, entries, _, _) ->
        Invalid(Unusable.Failed(summary outcome entries))
    | ForceRebuildRequested -> Invalid(Unusable.Failed "a build worker returned a command instead of a build outcome")

/// Diagnostic for the "MSBuild exited non-zero but produced no parseable
/// diagnostics" failure mode (typically a bail during evaluation/restore).
/// Surfaces exit code, output size, and any "Time Elapsed" tail to give the
/// next debugging session a starting point.
let formatSilentFailureDiagnostic (exitCode: int) (output: string) : string =
    let elapsed =
        let m =
            System.Text.RegularExpressions.Regex.Match(output, @"Time Elapsed ([\d:.]+)")

        if m.Success then $" elapsed={m.Groups.[1].Value}" else ""

    $"MSBuild aborted before producing diagnostics: exit=%d{exitCode} output=%d{output.Length} bytes%s{elapsed}"

/// An MSBuild error line with a code, positioned or not: `Foo.fs(3,1): error FS0039: …`,
/// `Foo.fsproj : error NU1101: …`, `MSBUILD : error MSB1009: …`.
let private codedErrorLine =
    System.Text.RegularExpressions.Regex(
        @"\berror\s+[A-Za-z]+\d+\s*:",
        System.Text.RegularExpressions.RegexOptions.Compiled
    )

/// An error line without a code: `Foo.targets(5,5): error : …`, `Foo.fs(3,1): error …`.
let private uncodedErrorLine =
    System.Text.RegularExpressions.Regex(
        @":\s+error\s*:|\(\d+,\d+\):\s+error\s",
        System.Text.RegularExpressions.RegexOptions.Compiled
    )

/// Whether a failed build's output holds an error line about what it built. MSB4166 is not
/// one: MSBuild prints it when a build node died, as it does when heavy-run stops a build at
/// its limit, so it names no fault in the inputs.
// slop: allow line scan over CLI output: the build command is the user's own, and its output
// is all it gives; MSBuild's error lines have a fixed form.
let internal reportsInputError (output: string) : bool =
    output.Split('\n')
    |> Array.exists (fun line ->
        not (line.Contains("error MSB4166:", StringComparison.Ordinal))
        && (codedErrorLine.IsMatch line || uncodedErrorLine.IsMatch line))

/// The token a `buildTemplate` names its project by. A template build runs the template
/// once per root project, with this token replaced by that root's path.
[<Literal>]
let TemplatePlaceholder = "{project}"

/// How many coded error lines, or trailing output lines, a failure description keeps.
[<Literal>]
let FailureDescriptionLines = 20

/// What went wrong in a build that exited with `exitCode`: its coded MSBuild error lines,
/// or its last output lines when it printed none, then the exit code. The first line is
/// the most specific one, because a one-line view shows only that.
let describeBuildFailure (exitCode: int) (output: string) : string =
    let lines =
        output.Split('\n')
        |> Array.map (fun line -> line.TrimEnd('\r').Trim())
        |> Array.filter (fun line -> line.Length > 0)

    let errorLines = lines |> Array.filter codedErrorLine.IsMatch |> Array.distinct

    let shown =
        if errorLines.Length > 0 then
            errorLines |> Array.truncate FailureDescriptionLines
        else
            lines |> Array.skip (max 0 (lines.Length - FailureDescriptionLines))

    Array.append shown [| $"exit code %d{exitCode}" |] |> String.concat "\n"

/// A build's outcome and ledger entries. A failure with a known `exitCode` carries its
/// `describeBuildFailure` ahead of the raw output, and when no positioned error parsed, that
/// description is the ledger's error rather than the raw output, whose first line is
/// usually restore progress.
let decideBuildOutcome (success: bool) (exitCode: int option) (output: string) : BuildOutcome * ErrorEntry list =
    let parsed = BuildDiagnostics.parseMSBuildDiagnostics output

    if success then
        BuildPassed(output, None), parsed
    else
        let outputs, fallback =
            match exitCode with
            | Some code ->
                let description = describeBuildFailure code output
                [ description; output ], description
            | None -> [ output ], output

        let entries =
            if parsed |> List.exists (fun e -> e.Severity = DiagnosticSeverity.Error) then
                parsed
            else
                ErrorEntry.error fallback :: parsed

        BuildOutputFailed outputs, entries

/// Overrun reports lead a build's error entries. Interrupting a build makes MSBuild print
/// its own cancellation errors; without this they would stand in for the report that
/// says what overran, what was running and what was killed. An entry that IS a report
/// (the no-diagnostics fallback) is not repeated.
let internal leadWithOverruns (reports: string list) (entries: ErrorEntry list) : ErrorEntry list =
    let isReport (entry: ErrorEntry) = List.contains entry.Message reports

    (reports |> List.map ErrorEntry.error)
    @ (entries |> List.filter (isReport >> not))

/// How many of the outputs a build's `Project -> path.dll` lines name were written
/// after `buildStarted`. MSBuild prints that line for every project it visits, and
/// an up-to-date project keeps its output's timestamp, so this is the count the
/// build actually re-emitted. `writtenAt` is `None` for an output that is not there.
let internal countRebuilt (writtenAt: string -> DateTime option) (buildStarted: DateTime) (output: string) : int =
    BuildDiagnostics.parseDllPaths output
    |> Map.filter (fun _ path ->
        match writtenAt path with
        | Some written -> written >= buildStarted
        | None -> false)
    |> Map.count

/// A passed outcome with its rebuilt count measured; any other outcome as it was.
let internal withRebuiltCount
    (writtenAt: string -> DateTime option)
    (buildStarted: DateTime)
    (outcome: BuildOutcome)
    : BuildOutcome =
    match outcome with
    | BuildPassed(output, _) -> BuildPassed(output, Some(countRebuilt writtenAt buildStarted output))
    | BuildArtifactsStale _
    | BuildOutputFailed _
    | BuildStopped _ -> outcome

let private outputWrittenAt (path: string) : DateTime option =
    if File.Exists path then
        Some(File.GetLastWriteTimeUtc path)
    else
        None

/// The one-line verdict for a passed build. It never calls a project "built" that
/// the build only visited.
let internal describeBuildPassed (output: string) (rebuilt: int option) : string =
    match BuildDiagnostics.parseDllPaths output |> Map.count, rebuilt with
    | 0, _ -> "build succeeded"
    | named, Some 0 -> $"%d{named} projects up to date"
    | named, Some count -> $"rebuilt %d{count} of %d{named} projects"
    | named, None -> $"%d{named} projects built or up to date"

/// A retryable MSBuild copy warning retains the exact files whose relationship must
/// be checked after the subprocess exits. MSB3026 is not itself a failure: MSBuild
/// commonly emits it before a later retry succeeds.
type CopyRetryWarning =
    { Source: string
      Destination: string
      Project: string option }

let private copyRetryWarningRegex =
    System.Text.RegularExpressions.Regex(
        @"warning\s+MSB3026:\s+Could not copy ""([^""]+)"" to ""([^""]+)""\.(?<tail>[^\r\n]*)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase
        ||| System.Text.RegularExpressions.RegexOptions.Compiled
    )

let private projectSuffixRegex =
    System.Text.RegularExpressions.Regex(
        @"\[([^\[\]]+\.(?:fs|cs|vb)proj)\]\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase
        ||| System.Text.RegularExpressions.RegexOptions.Compiled
    )

/// Parse only MSBuild's structured retry warning. Other warnings retain their normal
/// diagnostics policy and never enter the copy-resolution gate.
let parseCopyRetryWarnings (output: string) : CopyRetryWarning list =
    copyRetryWarningRegex.Matches(output)
    |> Seq.cast<System.Text.RegularExpressions.Match>
    |> Seq.map (fun m ->
        let projectMatch = projectSuffixRegex.Match(m.Groups.["tail"].Value)

        { Source = m.Groups.[1].Value
          Destination = m.Groups.[2].Value
          Project =
            if projectMatch.Success then
                Some projectMatch.Groups.[1].Value
            else
                None })
    |> Seq.distinct
    |> Seq.toList

let private resolveCopyRetryPath (repoRoot: string) (warning: CopyRetryWarning) (path: string) : string =
    if Path.IsPathRooted path then
        Path.GetFullPath path
    else
        let baseDirectory =
            match warning.Project with
            | Some project ->
                let projectPath =
                    if Path.IsPathRooted project then
                        project
                    else
                        Path.Combine(repoRoot, project)

                Path.GetDirectoryName(Path.GetFullPath projectPath)
            | None -> repoRoot

        Path.GetFullPath(Path.Combine(baseDirectory, path))

/// After a nominally successful build, distinguish an MSB3026 retry that recovered
/// from one that left its destination absent, unreadable, or holding different bytes.
/// Hashing is injected so the filesystem boundary is deterministic in unit tests.
let verifyCopyRetryWarningsWith
    (hashFile: string -> string)
    (repoRoot: string)
    (outcome: BuildOutcome)
    (entries: ErrorEntry list)
    : BuildOutcome * ErrorEntry list =
    match outcome with
    | BuildPassed(output, _) ->
        let unresolved =
            parseCopyRetryWarnings output
            |> List.choose (fun warning ->
                let source = resolveCopyRetryPath repoRoot warning warning.Source
                let destination = resolveCopyRetryPath repoRoot warning warning.Destination
                let sourceHash = hashFile source
                let destinationHash = hashFile destination

                if
                    not (FsHotWatch.ContentHash.isReadable sourceHash)
                    || not (FsHotWatch.ContentHash.isReadable destinationHash)
                    || sourceHash <> destinationHash
                then
                    Some(source, destination)
                else
                    None)

        match unresolved with
        | [] -> outcome, entries
        | warnings ->
            let diagnostic =
                "Build subprocess reported success, but an MSB3026 copy is still unresolved after all retries:\n"
                + (warnings
                   |> List.map (fun (source, destination) -> $"%s{source} -> %s{destination}")
                   |> String.concat "\n")

            // A fact about the outputs, not the inputs: whatever held the file can let go of it
            // while no source changes.
            let source, destination = List.head warnings

            BuildStopped($"copy unresolved after all retries: %s{source} -> %s{destination}", [ diagnostic ]),
            entries @ [ ErrorEntry.error diagnostic ]
    | BuildArtifactsStale _
    | BuildOutputFailed _
    | BuildStopped _ -> outcome, entries

let private verifyCopyRetryWarnings repoRoot =
    verifyCopyRetryWarningsWith FsHotWatch.ContentHash.ofFile repoRoot

/// stable merkle key for the build cache, independent of the cold-start
/// guard. Pure function — exposed `internal` so unit tests can assert the key
/// responds to its inputs without driving a full plugin lifecycle to flip the
/// guard. Production use goes through the closure in `create` below.
let internal computeBuildCacheKey
    (buildCommand: string)
    (buildArgs: string)
    (dependsOn: string list)
    (inputsHash: string)
    : ContentHash =
    FsHotWatch.TaskCache.merkleCacheKey
        // v4: a v3 store can hold a build under the key of an edit it never read. A v2 store
        // can hold the red of a build that was stopped (FSHW-190), a v1 store a
        // stale-artifact red. This version writes none of them.
        [ "plugin-version", "build-merkle-v4"
          "command", buildCommand
          "args", buildArgs
          "depends-on", String.concat "," (List.sort dependsOn)
          "inputs", inputsHash ]

/// build all-inputs merkle. Hashes the on-disk CONTENT of every source
/// file the project graph knows about, plus every project file and what it imports or names
/// in an item (`ProjectInputs.declaredBy`) — every input, every `Compute`, with no memo.
///
/// A compile item the build generates (`obj/…/App.AssemblyInfo.fs`) is an output, not an
/// input: hashed, it would move the key between a build's launch and the next lookup, and no
/// first build would ever be replayed.
///
/// Do NOT reintroduce a memo keyed on mtime. `rsync -a`/`cp -p`/`tar -x`/a git
/// checkout restoring an old mtime all change CONTENT while PRESERVING mtime, so a
/// `(path, mtime)` key never moves, the merkle never moves, and the task cache
/// replays a stale `BuildDone` forever. `(path, size, mtime)` is fooled by the same
/// rewrite. See docs/adr-008-mtime-is-not-a-content-oracle.md.
///
/// The cost is real but small: `Compute` runs once per build TRIGGER (not per file
/// event), and SHA-256 over source text is dominated by the `dotnet build` it gates.
type internal BuildInputsHasher(graph: FsHotWatch.ProjectGraph.IProjectGraphReader) =
    // Honest "missing" sentinel for non-existent files; let real IO exceptions
    // (UnauthorizedAccessException, IOException for locked files, etc.) propagate
    // up to decideBuildOutcome instead of folding "read-error" into the merkle.
    let hashFile (path: string) : string option =
        if not (File.Exists path) then
            None
        else
            // The bytes, not the text: an embedded resource may be no text at all.
            Some(FsHotWatch.ContentHash.ofBytes (File.ReadAllBytes path))

    member _.Compute() : string =
        let sourceFiles =
            graph.GetAllFiles()
            |> List.filter (fun file ->
                graph.GetProjectsForFile file
                |> List.exists (fun project ->
                    FsHotWatch.PathFilter.isGeneratedFor (AbsProjectPath.value project) (AbsFilePath.value file))
                |> not)
            |> List.map AbsFilePath.value

        let projectFiles = graph.GetAllProjects() |> List.map AbsProjectPath.value

        // case 2. MSBuild's IMPLICIT IMPORTS — `Directory.Build.props`,
        // `Directory.Build.targets`, `Directory.Packages.props` — are inputs to the
        // build that no project NAMES, so they appear in neither list above: they are
        // not compile items (so not in `GetAllFiles`) and not projects (so not in
        // `GetAllProjects`). A `<Compile Include=…>` in one of them adds a file to every
        // project beneath it while leaving every project file and every already-known
        // source file byte-identical — the merkle does not move, the task cache replays
        // "built N projects (cached)", and the new file is never compiled. That is case
        // 2's exact shape (a cached build hiding a real compile error), reached through
        // the one door the project-file merkle left open.
        //
        // Found per project by MSBuild's own nearest-ancestor rule
        // (`StructureFiles.implicitImportsFor`), so a file MSBuild would not import
        // cannot invalidate a build it could not have affected. `declaredBy` follows what
        // those and the project import in turn, and adds the files their items name.
        let declared = projectFiles |> List.collect FsHotWatch.ProjectInputs.declaredBy

        let allInputs =
            (sourceFiles @ projectFiles @ declared) |> List.distinct |> List.sort

        let sb = System.Text.StringBuilder()

        for path in allInputs do
            let h =
                match hashFile path with
                | Some h -> h
                | None -> "missing" // distinct from any real sha256 hash

            sb.Append(path.Length) |> ignore
            sb.Append(':') |> ignore
            sb.Append(path) |> ignore
            sb.Append('@') |> ignore
            sb.Append(h) |> ignore
            sb.Append('\n') |> ignore

        FsHotWatch.CheckCache.sha256Hex (sb.ToString())

/// Why a project contributed nothing — or only half — to an artifact-freshness pass.
type UnexaminedProject =
    /// The graph could name no build output for this project, so NOTHING about it is
    /// verified. `GetCanonicalDllPath` answers from MSBuild's recorded `TargetPath`, or
    /// failing that from a parsed `<TargetFramework>` — so a project lands here when
    /// discovery reported no `TargetPath` for it (an evaluation that failed) AND its
    /// project file declares no framework of its own, e.g. inheriting one from a
    /// `Directory.Build.props`.
    | NoOutputDerivable of project: string
    /// The output was found, but no source file of this project is on disk to compare
    /// it against, so only its EXISTENCE was checked, never whether it is CURRENT.
    | NoSourceToCompare of project: string

/// What ONE project contributed to an artifact-freshness pass. THE three-way answer,
/// taken once, because two consumers need different halves of it and they may not
/// disagree about where the lines fall.
///
/// `verifyArtifactsFresh` wants the STALE arm — it drives the post-build demotion and the
/// cache-REPLAY gate. `artifactCoverageGap` wants the NOT-EXAMINED arm. Those used to be
/// two hand-written walks over the same graph, each carrying its own copy of the
/// non-obvious rule: a DERIVABLE path whose DLL is missing WAS examined, because that IS
/// the finding (`DllMissing`), so it is not a gap. Two copies of a rule that has to agree
/// is exactly how this gate degrades silently — the stale list goes empty because nothing
/// could be looked at, while the floor that exists to say so has drifted about what
/// "looked at" means.
type internal ArtifactExamination =
    /// The output was located and no source on disk is newer than it. Nothing to report.
    | ExaminedFresh
    /// The output was located and found stale — the finding `verifyArtifactsFresh`
    /// returns, and the reason a cache replay is refused.
    | ExaminedStale of StaleArtifact
    /// Nothing, or only half, could be checked — see `UnexaminedProject`.
    | NotExamined of UnexaminedProject

/// Classify ONE project's build output against its sources.
///
/// mtime IS the right signal HERE, unlike the content-hashed build-input merkle,
/// because the question is strictly temporal: "was the DLL regenerated *after* the
/// newest source?" — i.e. did MSBuild's incremental cache skip relinking an artifact a
/// real edit should have rebuilt. In that failure mode the edit bumped the source mtime,
/// so a DLL older than its source is the tell. There is no "expected DLL content" to hash
/// against, so a content check is not even expressible here; the merkle is the content
/// guard and this is its temporal complement.
/// See docs/adr-008-mtime-is-not-a-content-oracle.md.
///
/// It is right only over AUTHORED sources, which is `GetNewestSource`'s contract and
/// not a free property of MSBuild's compile-item list: that list includes generated
/// files under `obj/` which every design-time evaluation restamps, and a restamp is not
/// an edit.
let internal examineArtifact
    (graph: FsHotWatch.ProjectGraph.IProjectGraphReader)
    (proj: AbsProjectPath)
    : ArtifactExamination =
    let stem = Path.GetFileNameWithoutExtension(AbsProjectPath.value proj)

    match graph.GetCanonicalDllPath(proj) with
    | None -> NotExamined(NoOutputDerivable stem)
    | Some dllPath when not (File.Exists dllPath) ->
        ExaminedStale
            { Project = stem
              Reason = DllMissing dllPath }
    | Some dllPath ->
        let dll = StampedFile.read dllPath

        match graph.GetNewestSource(proj) with
        | Some source when dll.WrittenAt < source.WrittenAt ->
            ExaminedStale
                { Project = stem
                  Reason = DllOlderThanSource(dll, source) }
        | Some _ -> ExaminedFresh
        | None -> NotExamined(NoSourceToCompare stem)

/// Every project in the graph, classified once. THE walk — a caller must never look at
/// the stale projects and the unexamined ones through two separate traversals of a graph
/// (and a filesystem) that can move in between.
let internal examineArtifacts (graph: FsHotWatch.ProjectGraph.IProjectGraphReader) : ArtifactExamination list =
    graph.GetAllProjects() |> List.map (examineArtifact graph)

/// The repository's own files among the inputs `owed` names. A project also compiles in files
/// from outside the repository (a package's `_content` source in the shared NuGet cache).
let internal ownInputs (repoRoot: string) (owed: FileChangeKind list) : FsHotWatch.RepoFiles.RepoFile list =
    owed
    |> List.collect (function
        | SourceChanged files
        | ProjectChanged files -> files
        | SolutionChanged -> [])
    |> FsHotWatch.RepoFiles.parseAll repoRoot

/// Re-stamp every one of `inputs` written at or after `since` — the start of the previous
/// build — to now, and return the paths re-stamped.
///
/// A build that was running when an input changed may have read it BEFORE the write and
/// still written its output AFTER it. That output is then newer than the source it does
/// not reflect, so a timestamp up-to-date check (MSBuild's) skips the project on the next
/// build and the stale assembly survives every build that follows. Re-stamping the input
/// makes it newer than any output that build wrote, so the next build recompiles it. An
/// input the previous build happened to read after its write costs one extra compile,
/// never a wrong one.
///
/// It cannot loop: the watcher reports content changes, not touches, so a re-stamp emits
/// no file event.
let internal restampEditedSince (since: DateTime) (inputs: FsHotWatch.RepoFiles.RepoFile list) : string list =
    let edited =
        inputs
        |> List.map FsHotWatch.RepoFiles.path
        |> List.filter (fun path -> File.Exists path && File.GetLastWriteTimeUtc path >= since)

    let now = DateTime.UtcNow

    let restamped =
        edited
        |> List.filter (fun path ->
            try
                File.SetLastWriteTimeUtc(path, now)
                true
            with ex ->
                warn "build" $"could not re-stamp %s{path}, edited during the previous build: %s{ex.Message}"
                false)

    if not restamped.IsEmpty then
        info
            "build"
            $"re-stamped %d{restamped.Length} input(s) edited while the previous build ran, so this build recompiles them"

    restamped

/// Whether a build that started at `started` already compiled `change`: every file it
/// names exists and was last written strictly before that start, so the build read the
/// bytes it has now. A change buffered behind an in-flight build is usually exactly that:
/// `fshw check`'s scan re-announces every registered source while the watcher's build of
/// the same edit is still running (AUTOMATION-1512).
///
/// Everything it cannot prove is kept, and costs one more build at most: a project or
/// solution change (evaluation, not just compilation, may differ), a file that is gone, a
/// write at or after the start, and a whole-second mtime, which may be a coarse
/// filesystem's truncation of a write made after the start.
let internal coveredByBuild (started: DateTime) (change: FileChangeKind) : bool =
    let readBeforeStart (path: string) =
        File.Exists path
        && (let written = File.GetLastWriteTimeUtc path
            written < started && written.Ticks % TimeSpan.TicksPerSecond <> 0L)

    match change with
    | SourceChanged files -> not files.IsEmpty && files |> List.forall readBeforeStart
    | ProjectChanged _
    | SolutionChanged -> false

/// The stale findings out of a classified walk.
let internal staleArtifactsOf (examinations: ArtifactExamination list) : StaleArtifact list =
    examinations
    |> List.choose (function
        | ExaminedStale stale -> Some stale
        | ExaminedFresh
        | NotExamined _ -> None)

/// The gaps out of a classified walk.
let internal unexaminedOf (examinations: ArtifactExamination list) : UnexaminedProject list =
    examinations
    |> List.choose (function
        | NotExamined unexamined -> Some unexamined
        | ExaminedFresh
        | ExaminedStale _ -> None)

/// `artifactCoverageGap`'s sentence, over an ALREADY-classified walk — so the plugin can
/// report the gap from the very list it took its stale projects from. See
/// `artifactCoverageGap` below for what the gap MEANS and why it reports rather than
/// refuses.
let internal describeCoverageGap (examinations: ArtifactExamination list) : string option =
    let unexamined = unexaminedOf examinations

    let noOutput =
        unexamined
        |> List.choose (function
            | NoOutputDerivable p -> Some p
            | NoSourceToCompare _ -> None)

    let noSource =
        unexamined
        |> List.choose (function
            | NoSourceToCompare p -> Some p
            | NoOutputDerivable _ -> None)

    if List.isEmpty examinations then
        // The most complete degradation there is, and the quietest: with no projects the
        // stale list is empty (so the gate vouches for everything) AND the merkle hashes
        // an empty input (so every such repo shares one constant cache key). Nothing
        // downstream can tell that apart from a small, clean tree. Written while
        // measuring this very change with a path filter that excluded every project by
        // accident — the count is the only thing that showed it.
        Some
            "artifact freshness examined NOTHING: the project graph holds no projects at all, so every stale-artifact \
             check passes vacuously and the build merkle hashes an empty input. If this repo has .fsproj files, \
             project discovery is broken."
    elif List.isEmpty unexamined then
        None
    else
        let noOutputNames = String.concat ", " noOutput
        let noSourceNames = String.concat ", " noSource

        let clauses =
            [ if not (List.isEmpty noOutput) then
                  $"the graph names no build output for %s{noOutputNames} (no TargetFramework is registered for \
                    them), so NOTHING about those projects is verified"
              if not (List.isEmpty noSource) then
                  $"%s{noSourceNames} has an output but no source file on disk to compare it against, so only its \
                    existence was checked, never whether it is current" ]

        let examined = List.length examinations - List.length unexamined

        let lead =
            if examined = 0 then
                $"artifact freshness examined 0 of %d{List.length examinations} project(s) — NOT ONE build output \
                  could be located, so every stale-artifact check passes vacuously and a cache replay is gated on \
                  nothing: "
            else
                $"artifact freshness fully examined %d{examined} of %d{List.length examinations} project(s) — this \
                  tree is NOT fully protected against stale build output, on the post-build path or at cache replay: "

        Some(lead + String.concat "; " clauses + ".")

/// THE FLOOR: a freshness pass that examined nothing is not a fresh tree.
///
/// `verifyArtifactsFresh` reports the projects it found STALE, and drives both the
/// post-build demotion and the cache-REPLAY gate. An empty
/// result is "every artifact is current". It is also, value for value, "no artifact
/// could be examined". The two are indistinguishable to every caller, so a graph that
/// stopped yielding build outputs would switch the whole guard off while every run
/// stayed green: the silent-degradation shape this repo has removed elsewhere, and that
/// the test-prune stale-artifact preflight names for its own gate.
///
/// The door is not hypothetical, and it is not narrow. It stood wide open for two
/// releases: `GetCanonicalDllPath` answered `None` without a registered TargetFramework,
/// a framework only ever reached the graph through `RegisterFromFsproj`, and nothing in
/// `src/` called it — so every live daemon examined nothing while every test stayed
/// green. Discovery now records MSBuild's `TargetPath`, but the gap still opens for a
/// project whose evaluation FAILED (no `TargetPath` reported) that also centralises
/// `<TargetFramework>` in a `Directory.Build.props` — the exact file class the
/// `VerdictInputs` tree-hash rule established is an invisible build input — and for any host that
/// populates the graph without recording an output.
///
/// It REPORTS rather than refuses, for the reason the stale-artifact preflight's floor gives: a graph
/// with no derivable outputs is a legitimate configuration, and bypassing the cache on
/// every lookup there would trade one wedge class for the rebuild-every-time regression
/// this gate must not introduce. Naming the gap costs nothing and makes a total
/// regression loud.
///
/// `None` means every project in the graph was fully examined — there is nothing to say.
let artifactCoverageGap (graph: FsHotWatch.ProjectGraph.IProjectGraphReader) : string option =
    describeCoverageGap (examineArtifacts graph)

// ---------------------------------------------------------------------------
// The side log: fshw's own binary log of a dotnet build, whatever console verbosity the
// configured command chose. MSBuild takes `-bl` from `MSBUILD_LOGGING_ARGS`, so it reaches
// a `dotnet build` inside a shell wrapper without the configured command line changing.
// MSBuild writes the file only when it shuts down in order — a SIGKILL leaves it empty —
// so an overrunning build is interrupted first (`runProcessAccounted`'s interrupt grace),
// then its log is replayed to text and read for the targets still running.

/// The environment variable MSBuild reads `-bl` (and nothing but `-bl`/`-check`) from.
[<Literal>]
let internal SideLogVariable = "MSBUILD_LOGGING_ARGS"

/// How long an interrupted build gets to cancel and write its binary log before the
/// tree is killed. MSBuild cancels in well under a second; a task that ignores
/// cancellation is what this bounds.
let internal InterruptGrace = TimeSpan.FromSeconds 15.0

/// How long replaying one binary log to text may take.
let internal ReplayBudget = TimeSpan.FromSeconds 60.0



/// Whether fshw attaches its binary log to a build, and if not, why not.
[<RequireQualifiedAccess>]
type internal SideLog =
    | Attached of dir: string
    | NotAttached of reason: string

/// A fresh directory for one build's side logs, under the system temp directory. Not
/// under the state directory: a binlog is a diagnostic, read once when the build
/// overruns and deleted with its directory when the build is done (`discardSideLog`).
let internal sideLogDir () =
    Path.Combine(Path.GetTempPath(), "fshw-build-binlog-" + Guid.NewGuid().ToString("N"))

/// Delete a build's side-log directory with everything in it: its binlogs and their text
/// replays. A directory that cannot be deleted stays behind in the temp directory; that
/// never fails the build.
let internal discardSideLog (sideLog: SideLog) =
    match sideLog with
    | SideLog.Attached dir ->
        try
            if Directory.Exists dir then
                Directory.Delete(dir, true)
        with ex ->
            warn "build" $"could not delete side-log directory %s{dir}: %s{ex.GetType().Name}: %s{ex.Message}"
    | SideLog.NotAttached _ -> ()

/// Detach the side log when this process has SIGINT ignored (`interruptIgnored`): every
/// build inherits that, so no interrupt could make MSBuild write the log, and an overrun
/// would wait out the grace for nothing. A disposition that cannot be read leaves the
/// log attached; the interrupt is tried and its report says what happened.
let internal requireInterruptible (ignored: Result<bool, string>) (sideLog: SideLog) : SideLog =
    match ignored, sideLog with
    | Ok true, SideLog.Attached _ ->
        SideLog.NotAttached
            "fshw's own process has SIGINT ignored and every build inherits that, so no interrupt could make MSBuild write it"
    | _ -> sideLog

/// Attach the side log to a command line that invokes dotnet, unless the child's
/// environment (`env`, else the daemon's own value, `inherited`) already sets
/// `MSBUILD_LOGGING_ARGS` — that is the user's, and MSBuild takes only one.
let internal sideLogFor
    (command: string)
    (args: string)
    (env: (string * string) list)
    (inherited: string option)
    (dir: string)
    : SideLog =
    let existing =
        env
        |> List.tryFind (fun (key, _) -> key = SideLogVariable)
        |> Option.map snd
        |> Option.orElse inherited
        |> Option.filter (String.IsNullOrWhiteSpace >> not)

    match existing with
    | _ when not (invokesDotnet command args) ->
        SideLog.NotAttached "the build command never names dotnet, so there is no MSBuild to attach it to"
    | Some value ->
        SideLog.NotAttached $"%s{SideLogVariable} is already set (`%s{value}`), and fshw does not override it"
    | None -> SideLog.Attached dir

/// Create an empty side-log directory for a new build, so only this build's logs are read.
/// A directory that cannot be prepared detaches the log rather than failing the build.
let internal prepareSideLog (sideLog: SideLog) : SideLog =
    match sideLog with
    | SideLog.Attached dir ->
        try
            if Directory.Exists dir then
                Directory.Delete(dir, true)

            Directory.CreateDirectory dir |> ignore
            sideLog
        with ex ->
            SideLog.NotAttached $"its directory %s{dir} could not be prepared (%s{ex.GetType().Name}: %s{ex.Message})"
    | SideLog.NotAttached _ -> sideLog

/// The `MSBUILDDISABLENODEREUSE` value `runProcess` puts in the child's env: the
/// configured one, the `1` fshw injects when the command line invokes dotnet, or none.
let internal nodeReuseFor (env: (string * string) list) (command: string) (args: string) : string option =
    mergeDotnetEnv command args env
    |> List.tryFind (fun (key, _) -> key = "MSBUILDDISABLENODEREUSE")
    |> Option.map snd

/// The interrupt grace for a build: only a build whose side log is attached is
/// interrupted, because the interrupt exists to make MSBuild write that log. Anything
/// else is killed outright, as before — a shell's background job ignores SIGINT and
/// would hold the teardown for the whole grace for nothing.
let internal interruptGraceFor (sideLog: SideLog) : TimeSpan option =
    match sideLog with
    | SideLog.Attached _ -> Some InterruptGrace
    | SideLog.NotAttached _ -> None

/// The environment entry that attaches the side log: one binlog per MSBuild invocation
/// (`{}` is MSBuild's own unique name, so a nested `dotnet build` cannot overwrite the
/// outer one), imports left out to keep it small.
let internal sideLogEnv (sideLog: SideLog) : (string * string) list =
    match sideLog with
    | SideLog.Attached dir ->
        let binlog = Path.Combine(dir, "{}.binlog")
        [ SideLogVariable, $"-bl:%s{binlog};ProjectImports=None" ]
    | SideLog.NotAttached _ -> []

/// A target MSBuild had started and not finished when fshw interrupted the build.
type internal InFlightTarget =
    {
        Target: string
        Project: string
        /// How long it had been running at the interrupt.
        Running: TimeSpan
    }

// A replayed binlog at detailed verbosity with ShowTimestamp: `HH:mm:ss.fff  1:2>Target
// "Name" in [file "..." from ]project "/path"` and `... 1:2>Done building target "Name" in
// project "file"`. The `1:2>` context prefix pairs a start with its done.
let private targetStartedLine =
    Text.RegularExpressions.Regex(
        @"^(\d\d:\d\d:\d\d\.\d{3})\s+(?:(\d+(?::\d+)?)>)?Target ""([^""]+)"" in (?:file ""[^""]*"" from )?project ""([^""]+)"""
    )

let private targetDoneLine =
    Text.RegularExpressions.Regex(
        @"^(\d\d:\d\d:\d\d\.\d{3})\s+(?:(\d+(?::\d+)?)>)?Done building target ""([^""]+)"" in project "
    )

let private timeOfDay (text: string) =
    TimeSpan.ParseExact(text, @"hh\:mm\:ss\.fff", Globalization.CultureInfo.InvariantCulture)

/// `until - from` for two times of day, taken the short way round midnight.
let private dayDelta (from: TimeSpan) (until: TimeSpan) =
    let delta = until - from

    if delta < TimeSpan.FromHours -12.0 then
        delta + TimeSpan.FromDays 1.0
    elif delta > TimeSpan.FromHours 12.0 then
        delta - TimeSpan.FromDays 1.0
    else
        delta

/// The targets running at `interruptedAt` (local time of day), read from a replayed
/// binlog: started at or before it, and finished at or after it or never. Cancelling
/// the build finishes every running target, so "finished after the interrupt" is how a
/// target that was in flight shows up in a log MSBuild completed.
let internal inFlightTargets (interruptedAt: TimeSpan) (log: string) : InFlightTarget list =
    let atOrBefore (time: TimeSpan) =
        dayDelta time interruptedAt >= TimeSpan.Zero

    let before (time: TimeSpan) =
        dayDelta time interruptedAt > TimeSpan.Zero

    let step (running: Map<string * string, (TimeSpan * string) list>, inFlight) (line: string) =
        let started = targetStartedLine.Match line
        let fin = targetDoneLine.Match line

        if started.Success then
            let key = started.Groups[2].Value, started.Groups[3].Value
            let at = timeOfDay started.Groups[1].Value
            let stack = running |> Map.tryFind key |> Option.defaultValue []
            running |> Map.add key ((at, started.Groups[4].Value) :: stack), inFlight
        elif fin.Success then
            let key = fin.Groups[2].Value, fin.Groups[3].Value

            match running |> Map.tryFind key |> Option.defaultValue [] with
            | (startedAt, project) :: rest ->
                let doneAt = timeOfDay fin.Groups[1].Value

                let inFlight =
                    if atOrBefore startedAt && not (before doneAt) then
                        { Target = snd key
                          Project = project
                          Running = dayDelta startedAt interruptedAt }
                        :: inFlight
                    else
                        inFlight

                running |> Map.add key rest, inFlight
            | [] -> running, inFlight
        else
            running, inFlight

    let running, finishedLate = log.Split('\n') |> Array.fold step (Map.empty, [])

    let neverFinished =
        [ for KeyValue((_, target), stack) in running do
              for startedAt, project in stack do
                  if atOrBefore startedAt then
                      { Target = target
                        Project = project
                        Running = dayDelta startedAt interruptedAt } ]

    finishedLate @ neverFinished |> List.sortByDescending _.Running

let private clip (text: string) =
    if text.Length <= 160 then
        text
    else
        text.Substring(0, 157) + "..."

/// Replay one binlog to a detailed text log with `dotnet msbuild <binlog>`, run by the
/// same SDK the build used (the repository root's `global.json` applies), in English so
/// the lines `inFlightTargets` reads are the ones it knows.
let internal replayBinlogWith (dotnet: string) (repoRoot: string) (binlog: string) : Result<string, string> =
    let text = Path.ChangeExtension(binlog, ".log")

    let fileLogger = $"-flp:logfile=%s{text};verbosity=detailed;ShowTimestamp"
    let args = $"msbuild %s{quoteArg binlog} -noconlog -nologo %s{quoteArg fileLogger}"

    let outcome =
        runProcess dotnet args repoRoot [ "DOTNET_CLI_UI_LANGUAGE", "en" ] (ProcessBounds.silent ReplayBudget)

    if File.Exists text then
        Ok(File.ReadAllText text)
    else
        Result.Error $"`%s{dotnet} %s{args}` wrote no log (%s{clip (outputOf outcome)})"

/// What the side log said about an overrun.
[<RequireQualifiedAccess>]
type internal SideLogReading =
    /// Nothing to read, and why.
    | Unavailable of reason: string
    /// Each binlog found, with the targets it shows in flight or why it could not be read.
    | Read of (string * Result<InFlightTarget list, string>) list

/// Read the side log of an overrun: the binlogs in its directory (`list`), each replayed
/// (`replay`) and searched for what was running at the interrupt.
let internal readSideLog
    (list: string -> string list)
    (replay: string -> Result<string, string>)
    (sideLog: SideLog)
    (interrupt: TreeInterrupt option)
    : SideLogReading =
    match sideLog, interrupt with
    | SideLog.NotAttached reason, _ -> SideLogReading.Unavailable $"not attached: %s{reason}"
    | SideLog.Attached _, None ->
        SideLogReading.Unavailable "the build was not interrupted, so MSBuild never wrote its binary log"
    | SideLog.Attached dir, Some interrupted ->
        let at = interrupted.At.ToLocalTime().TimeOfDay

        match list dir with
        | [] ->
            SideLogReading.Unavailable
                $"no binary log in %s{dir}: MSBuild writes it only when it shuts down, and nothing did within \
                  %s{renderBudget interrupted.Waited} of the interrupt (or this MSBuild predates %s{SideLogVariable})"
        | binlogs -> SideLogReading.Read [ for b in binlogs -> b, replay b |> Result.map (inFlightTargets at) ]

/// The binlogs in a side-log directory, oldest name first; none when it is missing.
let internal listBinlogs (dir: string) : string list =
    if Directory.Exists dir then
        Directory.GetFiles(dir, "*.binlog") |> Array.sort |> Array.toList
    else
        []

/// What an overrunning build was building, as far as fshw can say.
[<RequireQualifiedAccess>]
type internal BuildScope =
    /// The configured build command, run as one unit: fshw does not scope it to
    /// projects, so the command IS the answer to "what was it building".
    | WholeCommand of commandLine: string
    /// One root of a `buildTemplate` build: the root in flight, the roots that
    /// finished before it (with how long each took) and the roots still queued.
    | TemplateRoot of commandLine: string * root: string * finished: (string * TimeSpan) list * queued: string list

/// The build's timing (`BuildTimings`) from the binlogs in an attached side log, as one
/// build: every MSBuild invocation the command made, summed. `None` with no side log or
/// no binlog; a binlog that cannot be read is logged and left out.
let internal buildTimingOf
    (list: string -> string list)
    (read: string -> Result<FsHotWatch.BuildTimings.BuildTiming, string>)
    (endedAt: DateTime)
    (sideLog: SideLog)
    : FsHotWatch.BuildTimings.BuildTiming option =
    match sideLog with
    | SideLog.NotAttached _ -> None
    | SideLog.Attached dir ->
        match list dir with
        | [] -> None
        | binlogs ->
            let timings =
                binlogs
                |> List.choose (fun binlog ->
                    match read binlog with
                    | Ok timing -> Some timing
                    | Result.Error why ->
                        debug "build" $"build timing not read: %s{why}"
                        None)

            match timings with
            | [] -> None
            | _ -> Some(FsHotWatch.BuildTimings.combine endedAt timings)

/// Append the build's timing to `.fshw/build-timings.jsonl`. Never fails the build.
let internal recordBuildTiming (repoRoot: string) (sideLog: SideLog) : unit =
    let endedAt = DateTime.UtcNow

    match buildTimingOf listBinlogs (FsHotWatch.BuildTimings.ofBinlog endedAt) endedAt sideLog with
    | Some timing ->
        match FsHotWatch.BuildTimings.tryAppend (FsHotWatch.BuildTimings.recordPath repoRoot) timing with
        | Ok() -> ()
        | Result.Error why -> debug "build" $"build timing not recorded: %s{why}"
    | None -> ()

let private finishedProjectLine =
    Text.RegularExpressions.Regex(@"^[ \t]*(\S+) -> \S", Text.RegularExpressions.RegexOptions.Multiline)

/// The last project MSBuild reported FINISHING (`  Name -> path/Name.dll`). Not the
/// project in flight — MSBuild names a project when it is done, and a quiet build names
/// nothing at all — so it is reported as exactly what it is.
let internal lastFinishedProject (output: string) : string option =
    finishedProjectLine.Matches(output)
    |> Seq.tryLast
    |> Option.map (fun m -> m.Groups[1].Value)

let private renderRow (row: ProcessRow) =
    $"pid %d{row.Pid} `%s{clip row.Command}`"

let private renderRows (rows: ProcessRow list) =
    rows |> List.map renderRow |> String.concat ", "

let private seconds (span: TimeSpan) = $"%.1f{span.TotalSeconds}s"

/// What heavy-run, the wrapper a build's `dotnet` goes through to queue for a slot on the
/// machine, says of that command. It says at once that it queued, and that it was admitted
/// just before the command starts.
[<RequireQualifiedAccess>]
type internal QueueWord =
    | Queued
    | Admitted
    | KilledWhileQueued

/// The word one line of a build's output holds, if it is heavy-run's.
// slop: allow line scan over CLI output: heavy-run's lines come mixed into the build's own
// output, and it prints no structured line for a job that is queued.
let internal queueWordOf (line: string) : QueueWord option =
    let says (words: string) =
        line.Contains(words, StringComparison.Ordinal)

    if not (line.StartsWith("heavy-run: ", StringComparison.Ordinal)) then
        None
    elif says " admitted after " then
        Some QueueWord.Admitted
    elif says " killed while queued " then
        Some QueueWord.KilledWhileQueued
    elif says " queued behind " then
        Some QueueWord.Queued
    else
        None

/// Whether a build that was stopped never started: it was still in heavy-run's queue.
let internal neverAdmitted (output: string) : bool =
    let words = output.Split('\n') |> Array.choose queueWordOf
    words.Length > 0 && not (Array.contains QueueWord.Admitted words)

/// Where a build stands with heavy-run while it runs.
[<RequireQualifiedAccess; NoComparison; NoEquality>]
type private QueueWatch =
    /// Not queued, as far as it has said.
    | Outside
    /// Queued, with the handle that tells the host so.
    | InQueue of wait: IDisposable
    /// The build has ended: a late chunk changes nothing.
    | Ended

/// Reads a build's output as it arrives, and holds `awaitAdmission`'s handle for as long as
/// heavy-run says the build is queued (FSHW-218). Dispose it once the build has ended.
type internal AdmissionWatch(awaitAdmission: unit -> IDisposable) =
    let gate = obj ()
    let mutable unfinishedLine = ""
    let mutable state = QueueWatch.Outside

    let hear (word: QueueWord) =
        match state, word with
        | QueueWatch.Outside, QueueWord.Queued -> state <- QueueWatch.InQueue(awaitAdmission ())
        | QueueWatch.InQueue wait, (QueueWord.Admitted | QueueWord.KilledWhileQueued) ->
            wait.Dispose()
            state <- QueueWatch.Outside
        // heavy-run says it again while the build waits, or speaks of a build that never waited.
        | QueueWatch.InQueue _, QueueWord.Queued
        | QueueWatch.Outside, (QueueWord.Admitted | QueueWord.KilledWhileQueued)
        | QueueWatch.Ended, _ -> ()

    /// The next chunk of the build's output, which may end inside a line.
    member _.Write(chunk: string) : unit =
        lock gate (fun () ->
            let lines = (unfinishedLine + chunk).Split('\n')
            unfinishedLine <- Array.last lines

            for line in lines[.. lines.Length - 2] do
                queueWordOf line |> Option.iter hear)

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                match state with
                | QueueWatch.InQueue wait -> wait.Dispose()
                | QueueWatch.Outside
                | QueueWatch.Ended -> ()

                state <- QueueWatch.Ended)

/// Whether MSBuild said it was cancelled. An interrupted `dotnet build` exits 1, as a compile
/// error does, so its exit code cannot tell: it announces the cancel, and warns MSB5021 for
/// each tool it stopped.
// slop: allow text match over CLI output: MSBuild reports a cancel nowhere else.
let internal msbuildCancelled (output: string) : bool =
    output.Contains("warning MSB5021:", StringComparison.Ordinal)
    || output.Contains("Attempting to cancel the build...", StringComparison.Ordinal)

/// Why a build that exited by itself, after `elapsed`, gave no answer about its inputs:
/// something killed or cancelled it, it never left heavy-run's queue, or it failed without an
/// error line, as one that heavy-run stops at its limit does (exit 124). `None`: its exit is its answer.
let internal whyNoAnswer (elapsed: TimeSpan) (result: ProcessOutcome) : string option =
    match result with
    | Failed(_, output) when neverAdmitted (ProcessOutput.text output) ->
        Some $"never ran: queued for %s{seconds elapsed}, then stopped"
    | Failed(_, output) when msbuildCancelled (ProcessOutput.text output) -> Some $"cancelled after %s{seconds elapsed}"
    | _ ->
        match terminatingSignalOf result, result with
        | Some signal, _ -> Some $"terminated by %s{signal.Name} after %s{seconds elapsed}"
        | None, Failed(code, output) when not (reportsInputError (ProcessOutput.text output)) ->
            let lastLine =
                (ProcessOutput.text output).Split('\n')
                |> Array.map _.Trim()
                |> Array.tryFindBack (fun line -> line.Length > 0)

            let said =
                match lastLine with
                | Some line -> $"; its last output line: %s{clip line}"
                | None -> ", nor any other output"

            Some $"exited with code %d{code} after %s{seconds elapsed} without an error line%s{said}"
        | None, _ -> None

/// The report for a build that overran its budget: `(summary, report)`. The summary is
/// the one line a status shows; the report answers, one line each, what the budget was
/// and where it is set, what was being built, how far it got, which process tree the
/// kill was aimed at, what the kill call did, and what was still running after it.
///
/// "killed" is said only when the process table was re-read after the kill and none of
/// the tree was left. A kill call that returned has sent signals; it has not shown
/// anything is gone.
let internal describeBuildOverrun
    (nodeReuse: string option)
    (sideLog: SideLogReading)
    (scope: BuildScope)
    (budget: TimeSpan)
    (elapsed: FsHotWatch.HostClock.Reading * FsHotWatch.HostClock.Reading)
    (output: string)
    (teardown: TreeTeardown option)
    (kill: KillOutcome)
    : string * string =
    let budgetText = renderBudget budget

    let subject =
        match scope with
        | BuildScope.WholeCommand commandLine -> $"`%s{clip commandLine}`"
        | BuildScope.TemplateRoot(_, root, _, _) -> $"template build of %s{root}"

    let treeBrief =
        match teardown with
        | None -> (renderKillBrief kill).Trim()
        | Some t ->
            match t.Tree, t.Survivors with
            | _, Result.Error _ -> "tree termination UNKNOWN"
            | Ok tree, Ok survivors when List.isEmpty survivors ->
                if List.isEmpty tree then
                    "it had already exited"
                else
                    $"killed pid %d{t.RootPid} and its tree (%d{tree.Length} process(es)), none left running"
            | _, Ok survivors -> $"LEAKED %s{renderRows survivors}"

    let inFlight =
        match sideLog with
        | SideLogReading.Read binlogs ->
            binlogs
            |> List.collect (fun (_, read) -> read |> Result.defaultValue [])
            |> List.sortBy _.Running
        | SideLogReading.Unavailable _ -> []

    // The innermost target — the one started last — is what the build was doing.
    let whileIn =
        match inFlight with
        | [] -> ""
        | innermost :: rest ->
            let others =
                if List.isEmpty rest then
                    ""
                else
                    $" and %d{rest.Length} other target(s)"

            $" while in target %s{innermost.Target} (%s{Path.GetFileName innermost.Project})%s{others}"

    let started, stopped = elapsed
    let awake = stopped.Awake - started.Awake
    let neverRan = neverAdmitted output

    let summary =
        [ (if neverRan then
               $"never ran: queued for %s{seconds awake}, all of its %s{budgetText} budget: %s{subject}"
           else
               $"timed out: %s{subject} overran its %s{budgetText} budget%s{whileIn}")
          treeBrief ]
        |> List.filter (String.IsNullOrWhiteSpace >> not)
        |> String.concat "; "

    let building =
        match scope with
        | BuildScope.WholeCommand commandLine ->
            $"  building: `%s{commandLine}` — the whole configured command, which fshw runs as one unit"
        | BuildScope.TemplateRoot(commandLine, root, finished, queued) ->
            let finishedText =
                if List.isEmpty finished then
                    "none"
                else
                    finished
                    |> List.map (fun (r, took) -> $"%s{r} (%s{seconds took})")
                    |> String.concat ", "

            let queuedText =
                if List.isEmpty queued then
                    "none"
                else
                    String.concat ", " queued

            $"  building: template root %s{root} via `%s{commandLine}`; finished before it: %s{finishedText}; queued after it: %s{queuedText}"

    let sideLogLines =
        match sideLog with
        | SideLogReading.Unavailable reason ->
            [ $"  in flight: unknown — fshw's side binary log is unavailable: %s{reason}" ]
        | SideLogReading.Read binlogs ->
            let targetLines =
                inFlight
                |> List.map (fun t -> $"    target %s{t.Target} in %s{t.Project} — running %s{seconds t.Running}")

            let unreadable =
                binlogs
                |> List.choose (fun (binlog, read) ->
                    match read with
                    | Result.Error reason -> Some $"    %s{binlog} could not be read: %s{reason}"
                    | Ok _ -> None)

            let lead =
                if List.isEmpty targetLines then
                    $"  in flight: none of %d{binlogs.Length} side binary log(s) shows a target running at the interrupt"
                else
                    "  in flight when fshw interrupted the build (from its side binary log), innermost first:"

            lead :: targetLines @ unreadable

    let progress =
        match lastFinishedProject output with
        | Some project -> $"  last project the build reported finishing: %s{project}"
        | None -> "  last project the build reported finishing: none"

    let lastLine =
        output.Split('\n')
        |> Array.map _.Trim()
        |> Array.filter (String.IsNullOrWhiteSpace >> not)
        |> Array.tryLast
        |> function
            | Some line -> $"  last output line: %s{clip line}"
            | None -> "  last output line: none — the build printed nothing before it was stopped"

    let killLine (took: TimeSpan option) =
        let tookText =
            took
            |> Option.map (fun t -> $" in %d{int t.TotalMilliseconds}ms")
            |> Option.defaultValue ""

        match kill with
        | KillOutcome.Killed ->
            $"  kill: sent the tree kill; the call returned%s{tookText} (what that achieved is the next line)"
        | KillOutcome.AlreadyExited -> $"  kill: the root had already exited when the kill landed%s{tookText}"
        | KillOutcome.KillFailed reason ->
            $"  kill: KILL FAILED%s{tookText} — %s{reason.GetType().Name}: %s{reason.Message}"
        | KillOutcome.KillTimedOut b ->
            $"  kill: KILL TIMED OUT — the kill call did not return within %s{renderBudget b}"

    let treeLines =
        match teardown with
        | None -> [ "  process tree: not recorded"; killLine None; (renderKill kill).Trim() ]
        | Some t ->
            let aimedAt =
                match t.Tree with
                | Ok tree when List.isEmpty tree ->
                    $"  process tree the kill was aimed at: root pid %d{t.RootPid}, no longer in the process table"
                | Ok tree -> $"  process tree the kill was aimed at (root pid %d{t.RootPid}): %s{renderRows tree}"
                | Result.Error reason ->
                    $"  process tree the kill was aimed at: root pid %d{t.RootPid}; its descendants are UNKNOWN — %s{reason}"

            let after =
                match t.Tree, t.Survivors with
                | _, Result.Error reason -> $"  after the kill: UNKNOWN whether anything is still running — %s{reason}"
                | Ok tree, Ok survivors when List.isEmpty survivors ->
                    if List.isEmpty tree then
                        "  after the kill: nothing in the tree was left to outlive it"
                    else
                        $"  after the kill: none of the %d{tree.Length} process(es) in the tree was still running"
                | _, Ok survivors ->
                    $"  after the kill: LEAKED — still running and no longer watched: %s{renderRows survivors}. \
                      They may hold obj/ locks the next build trips over; kill them by hand."

            let interruptLine =
                t.Interrupt
                |> Option.map (fun i ->
                    let refused =
                        i.Refused
                        |> List.map (fun (pid, reason) -> $"pid %d{pid} (%s{reason})")
                        |> String.concat ", "

                    let refusedText =
                        if List.isEmpty i.Refused then
                            ""
                        else
                            $"; could not signal %s{refused}"

                    let result =
                        if i.Exited then
                            $"the tree exited %s{seconds i.Waited} later"
                        elif List.isEmpty i.Signalled then
                            "nothing was signalled, so nothing was waited for"
                        else
                            $"it had not exited after %s{seconds i.Waited}, so it was killed"

                    $"  interrupt: sent SIGINT to %d{i.Signalled.Length} process(es) so MSBuild could cancel and \
                      write its logs; %s{result}%s{refusedText}")

            [ aimedAt
              yield! Option.toList interruptLine
              killLine (Some t.KillTook)
              after ]

    // The budget counts AWAKE time (`ProcessHelper` bounds a child on `AwakeNow`), so the
    // figure set against it is awake time too. Across a host suspension the wall clock
    // ran on, and the report names both, with the gap (AUTOMATION-1391).
    let overran =
        let suspended = FsHotWatch.HostClock.suspendedBetween started stopped

        if neverRan then
            $"Build never ran: queued for %s{seconds awake} in heavy-run, so its %s{budgetText} budget ended before it started."
        elif suspended >= FsHotWatch.HostClock.SuspensionFloor then
            let wall = stopped.Wall - started.Wall

            $"Build overran its %s{budgetText} budget after %s{seconds awake} awake (%s{seconds wall} wall clock: \
              the host was suspended ~%d{int suspended.TotalSeconds}s while it ran) and was stopped."
        else
            $"Build overran its %s{budgetText} budget after %s{seconds awake} and was stopped."

    let report =
        [ overran
          $"  budget: %s{budgetText} — `timeoutSec` on this build entry in .fshw.json (unset: the top-level `timeoutSec`)"
          building
          // A dotnet reusing an MSBuild node from an earlier build is one way a build
          // overruns; this is the value fshw SET for the child. A wrapper script can
          // still override it for what it launches.
          (match nodeReuse with
           | Some value ->
               $"  environment: MSBUILDDISABLENODEREUSE=%s{value} set for the child (the command invokes dotnet, so \
                 a dotnet inside a shell wrapper inherits it unless the wrapper changes it)"
           | None ->
               "  environment: MSBUILDDISABLENODEREUSE not set by fshw — the command never names dotnet, so a \
                dotnet started by a script it runs gets only what that script sets")
          yield! sideLogLines
          progress
          lastLine
          yield! treeLines ]
        |> List.filter (String.IsNullOrWhiteSpace >> not)
        |> String.concat "\n"

    summary, report

/// `work`, holding one of the repository host's process slots for as long as it runs
/// (AUTOMATION-682, ADR-052). Builds and test hosts take turns at the same bound. `None`,
/// a per-worktree daemon, is `work` itself.
let internal admitted (processes: FsHotWatch.WorkScheduler.Lane option) (work: Async<'T>) : Async<'T> =
    match processes with
    | None -> work
    | Some lane -> lane.Run(FsHotWatch.WorkScheduler.JobSpec.interactive, work)

/// `createWith`, with the moment the build's timeout starts counting injected
/// (`ProcessBounds.armedWhen`). The plugin arms it at the spawn; a test whose claim is
/// where an overrunning build was stalled arms it once the build has reached the stall,
/// so a slow start cannot spend the budget in an earlier target.
let internal createArmedWith
    (timeoutArmed: bool -> bool)
    (_artifactGateReddens: bool)
    (command: string)
    (args: string)
    (environment: (string * string) list)
    (graph: FsHotWatch.ProjectGraph.IProjectGraphReader)
    (testProjectNames: string list)
    (buildTemplate: string option)
    (dependsOn: string list)
    (timeoutSec: int option)
    =
    let buildCommand = command
    let buildArgs = args

    let testProjectNameSet = testProjectNames |> Set.ofList

    let buildTimeout =
        match timeoutSec with
        | Some s -> TimeSpan.FromSeconds(float s)
        | None -> System.Threading.Timeout.InfiniteTimeSpan

    // A build command is a SILENT child: `dotnet build -v q` prints nothing until
    // it finishes, and a `sh -c "dotnet build 2> log; cat log"` wrapper (the shape
    // real repos use) buffers everything to the very end. So its output proves
    // nothing about liveness and a launch deadline would false-kill a healthy slow
    // build — `buildTimeout` is the bound.
    let buildBounds =
        ProcessBounds.silent buildTimeout |> ProcessBounds.armedWhen timeoutArmed

    // Named in the overrun report.
    let nodeReuseOf command args = nodeReuseFor environment command args

    /// A build's subtask, run holding one of the session's process slots: a build is one
    /// heavy child at a time, its template roots included, so it holds one slot throughout.
    let admittedSubtask (ctx: PluginCtx<BuildMsg>) key label work =
        PluginCtxHelpers.withSubtask ctx key label (admitted ctx.Processes work)

    /// Run one build spawn of `command args` with its side log: attached, read when the
    /// build overran, and deleted before this returns. A build that did not overrun has
    /// its log deleted unread; its reading is never reported.
    let runWithSideLog (ctx: PluginCtx<BuildMsg>) command args =
        let repoRoot = ctx.RepoRoot

        let sideLog =
            sideLogFor
                command
                args
                environment
                (Option.ofObj (Environment.GetEnvironmentVariable SideLogVariable))
                (sideLogDir ())
            |> requireInterruptible (interruptIgnored ())
            |> prepareSideLog

        try
            let result, teardown =
                use watch = new AdmissionWatch(ctx.AwaitAdmission)

                runProcessAccounted
                    (interruptGraceFor sideLog)
                    (Some watch.Write)
                    command
                    args
                    repoRoot
                    (environment @ sideLogEnv sideLog)
                    buildBounds

            let reading =
                match result with
                | TimedOut _ ->
                    readSideLog
                        listBinlogs
                        (replayBinlogWith "dotnet" repoRoot)
                        sideLog
                        (teardown |> Option.bind _.Interrupt)
                | _ -> SideLogReading.Unavailable "the build did not overrun"

            // Where the build's time went, project by project, for the run records
            // (AUTOMATION-2043): read from the side log before it is deleted.
            match result with
            | TimedOut _ -> ()
            | _ -> recordBuildTiming repoRoot sideLog

            result, teardown, reading
        finally
            discardSideLog sideLog

    // Path normalization happens once at the SourceChanged → AbsFilePath boundary
    // (callers inject `AbsFilePath.create` per file).
    let isTestFile (file: AbsFilePath) =
        graph.GetProjectsForFile(file)
        |> List.exists (
            AbsProjectPath.value
            >> Path.GetFileNameWithoutExtension
            >> testProjectNameSet.Contains
        )

    let isTestProject (proj: AbsProjectPath) =
        testProjectNameSet.Contains(Path.GetFileNameWithoutExtension(AbsProjectPath.value proj))

    /// The coverage gap, at most ONCE per plugin instance.
    ///
    /// What it reports is a property of the project GRAPH — which projects declare a
    /// TargetFramework, which have sources on disk — not of a run, so it is the same
    /// sentence on every lookup. Repeating it per dispatched event would bury the one
    /// thing it exists to make loud, and the latch is set BEFORE the walk so the second
    /// caller onwards pays nothing at all.
    let coverageGapReported = ref false

    let reportCoverageGapOnce (examinations: ArtifactExamination list) =
        if not coverageGapReported.Value then
            coverageGapReported.Value <- true

            match describeCoverageGap examinations with
            | Some gap -> warn "build" gap
            | None -> ()

    /// ONE classified walk, with the coverage floor reported off it. Every gate in this
    /// plugin starts here and is handed the RESULT, so no two of them can be looking at
    /// a different filesystem, the stale projects and the coverage gap are `List.choose`d
    /// out of the same classification, and the floor cannot disagree with the gate about
    /// which projects were examined at all. See `examineArtifact` for why mtime is the
    /// right signal here.
    let examineNow () : ArtifactExamination list =
        let examinations = examineArtifacts graph
        reportCoverageGapOnce examinations
        examinations

    /// Whether the copy gate has anything to look at, said out loud ONCE per plugin
    /// instance.
    ///
    /// Not decoration. Two shipped gates in this file examined NOTHING in every live
    /// daemon for two releases and stayed green in every test, because the fixtures
    /// registered projects by a path production does not take. A count is the one
    /// reading that tells those apart from the outside, and it is what the last QA pass
    /// on the copy gate had to reconstruct from `grep -c` over a daemon log. Zero pairs
    /// is legitimate (a single-project repo, or nothing built yet) — which is exactly why
    /// it must be reported rather than assumed.
    let copyCoverageReported = ref false

    let reportCopyCoverageOnce (pairs: FsHotWatch.OutputCopyFreshness.CopyPair list) =
        if not copyCoverageReported.Value then
            copyCoverageReported.Value <- true

            let consumers = pairs |> List.map (fun p -> p.Consumer) |> List.distinct

            info
                "build"
                $"artifact copy check: %d{List.length pairs} dependency copies across %d{List.length consumers} \
                  consumer project(s) of %d{List.length (graph.GetAllProjects())} in the graph."

    let allDependencyCopies () =
        let pairs = FsHotWatch.OutputCopyFreshness.dependencyCopies graph
        reportCopyCoverageOnce pairs
        pairs

    /// The dependency copies MSBuild's own incremental copy would still re-emit.
    ///
    /// Cheap by construction — `File.Exists` plus two `stat`s per pair, no file body is
    /// read — so it can sit on the cache-key lookup beside the mtime walk. The CONTENT
    /// question costs orders of magnitude more (157 MB across 37 pairs in one consuming
    /// repo, ~107 ms warm) and answers a question a rebuild cannot act on, so it is
    /// asked once per real build in `verifyPendingCopiesAfterBuild`, never here.
    let pendingCopies () : FsHotWatch.OutputCopyFreshness.CopyPair list =
        allDependencyCopies () |> List.filter FsHotWatch.OutputCopyFreshness.isPending

    let copyFinding (pair: FsHotWatch.OutputCopyFreshness.CopyPair) : StaleArtifact =
        { Project = pair.Consumer
          Reason =
            CopyPendingFromOrigin(StampedFile.read pair.PrimaryOrigin, pair.OtherOrigins, StampedFile.read pair.Copy) }

    let pendingCopyFindings () : StaleArtifact list =
        pendingCopies () |> List.map copyFinding

    let refFinding (pair: FsHotWatch.RefAssemblyFreshness.RefPair) : StaleArtifact =
        { Project = pair.Project
          Reason = RefAssemblyStale(StampedFile.read pair.Intermediate, StampedFile.read pair.Published) }

    /// The projects' published reference assemblies that are not what the compiler last
    /// wrote. Stat-first, so a lookup reads file bodies only for a project whose `refint`
    /// was rewritten since its `ref` was copied (`RefAssemblyFreshness.isStale`).
    let staleRefPairs () =
        graph.GetAllProjects()
        |> List.map AbsProjectPath.value
        |> FsHotWatch.RefAssemblyFreshness.stalePairs

    /// Copy every stale reference assembly's intermediate over it, which is what
    /// `CopyRefAssembly` skipped. Returns the pairs it repaired; one it could not repair
    /// stays stale, so `verifyAndDemote` still refuses the build.
    let settleRefAssemblies () : FsHotWatch.RefAssemblyFreshness.RefPair list =
        match staleRefPairs () with
        | [] -> []
        | stale ->
            let failed = FsHotWatch.RefAssemblyFreshness.repair stale

            for pair, reason in failed do
                warn "build" $"could not repair the reference assembly %s{pair.Published}: %s{reason}"

            let failedPaths = failed |> List.map (fun (p, _) -> p.Published) |> Set.ofList

            let repaired =
                stale |> List.filter (fun p -> not (failedPaths.Contains p.Published))

            for pair in repaired do
                info
                    "build"
                    $"%s{pair.Published} was not the reference assembly the compiler wrote (%s{pair.Intermediate}); \
                      copied it, so dependents compile against the current API."

            repaired

    /// The most rebuilds a repair may ask for: one per project in the graph.
    let maxRefRepairRebuilds () = graph.GetAllProjects() |> List.length

    /// One build spawn with the published reference assemblies settled around it.
    ///
    /// Before: a stale one left by an earlier build (fshw's or anyone's) is repaired, so
    /// this build already compiles dependents against the current API. After: a build that
    /// itself left one stale compiled its dependents against the old API (or skipped
    /// them, their inputs unchanged), so whatever it said is not the answer. The repair
    /// makes those dependents out of date, and the build runs again; what the last run
    /// leaves stale `verifyAndDemote` refuses. An overrun is reported as it is.
    ///
    /// Again and not once: a repair recompiles the repaired project's dependents, and a
    /// recompile can rewrite THEIR reference assembly under an unchanged MVID, so the
    /// staleness climbs the dependency graph one tier per build (AUTOMATION-1518: a version
    /// bump over an incremental tree left 10, then 7, then 1). Each rebuild can reach only
    /// one tier further, so the graph's project count bounds what a converging repair needs.
    let runSettled (ctx: PluginCtx<BuildMsg>) command args : ProcessOutcome * TreeTeardown option * SideLogReading =
        settleRefAssemblies () |> ignore

        let rec settle rebuildsLeft (latest: ProcessOutcome * TreeTeardown option * SideLogReading) =
            match latest with
            | TimedOut _, _, _ -> latest
            | _ when rebuildsLeft = 0 -> latest
            | _ ->
                match settleRefAssemblies () with
                | [] -> latest
                | repaired ->
                    info
                        "build"
                        $"the build left %d{List.length repaired} reference assembly copies stale; building again \
                          against the repaired ones."

                    settle (rebuildsLeft - 1) (runWithSideLog ctx command args)

        settle (maxRefRepairRebuilds ()) (runWithSideLog ctx command args)

    /// Post-build contract enforcement, over a walk the caller already took. For every
    /// project the graph knows about, compare the canonical DLL's mtime against the max
    /// source mtime. Returns the stale projects so the worker can demote BuildPassed to
    /// BuildArtifactsStale and downstream plugins (TestPrune) receive a BuildFailed
    /// signal instead of running against artifacts MSBuild's incremental cache silently
    /// failed to update.
    ///
    /// Case 1: this is now an invariant, not an observation mode.
    let verifyArtifactsFresh (examinations: ArtifactExamination list) : StaleArtifact list =
        staleArtifactsOf examinations

    /// The attributable findings that refuse a cache replay.
    ///
    /// All three findings are attributable to concrete graph outputs. The corrected
    /// source walk excludes generated `bin/` and `obj/` compile items, so an authored
    /// source newer than its DLL is no longer confused with discovery churn. Dependency
    /// copies use MSBuild's incremental-copy predicate (`SkipUnchangedFiles`: same size
    /// and mtime): a pending copy forces one real build, after which
    /// `verifyPendingCopiesAfterBuild` distinguishes benign metadata drift from content
    /// that the build failed to repair. A divergent or unreadable copy therefore cannot
    /// mint or retain cached success.
    ///
    let replayBlockers () : StaleArtifact list =
        (examineNow () |> staleArtifactsOf)
        @ pendingCopyFindings ()
        @ (staleRefPairs () |> List.map refFinding)

    /// After a build that PASSED: whatever dependency copies it left pending, it did not
    /// settle — and THIS is where the byte comparison earns its cost, because a build
    /// that ran and did not settle a copy means two very different things depending on
    /// the bytes, and they need opposite words.
    ///
    ///   * The bytes MATCH an origin. The run will load correct code; the disagreement
    ///     is size-or-timestamp bookkeeping, not staleness. Said quietly, because it is
    ///     the benign half and it fires once per file at most.
    ///
    ///   * The bytes DIFFER. The build reported success while still owing a copy of code
    ///     that has moved on — so `built N projects` was true of the projects the build
    ///     command names and false of this destination. The usual cause is a consumer
    ///     outside the solution the build verb builds. It remains stale until repaired
    ///     with `dotnet build --no-incremental`, or by deleting the named copy and
    ///     building again.
    let verifyPendingCopiesAfterBuild () : StaleArtifact list =
        let pending = pendingCopies ()

        pending
        |> List.choose (fun pair ->
            match
                FsHotWatch.OutputCopyFreshness.verdict
                    FsHotWatch.ContentHash.ofFile
                    pair.Copy
                    pair.PrimaryOrigin
                    pair.OtherOrigins
            with
            | FsHotWatch.OutputCopyFreshness.MatchesAnOrigin ->
                info
                    "build"
                    $"%s{pair.Copy} already holds %s{pair.Producer}'s current bytes but disagrees with it on \
                      size or timestamp — the run loads correct code, so this is bookkeeping rather than staleness."

                None
            | FsHotWatch.OutputCopyFreshness.DiffersFromOrigins origin ->
                warn
                    "build"
                    $"the build reported success but still owes the copy of %s{origin} to %s{pair.Copy}, which \
                      holds different bytes. Run `dotnet build --no-incremental`, or delete the named copy and \
                      build again."

                Some(copyFinding pair)
            | FsHotWatch.OutputCopyFreshness.CopyUnreadable path
            | FsHotWatch.OutputCopyFreshness.OriginUnreadable path ->
                warn
                    "build"
                    $"the build left %s{pair.Copy} disagreeing with %s{pair.PrimaryOrigin}, and %s{path} could not \
                      be read to verify the bytes."

                Some(copyFinding pair))

    let depNames = dependsOn |> Set.ofList
    let allDepsSatisfied deps = Set.isSubset depNames deps

    /// A stale-artifact list phrased as a cache-BYPASS diagnostic.
    ///
    /// Distinct from `staleDiagnostic`, which condemns a build that just RAN. This one
    /// explains why no stored result was served, and it says the recovery out loud:
    /// the rebuild it triggers IS the fix. The wedge this closes cost ~90 minutes of a
    /// night to the belief that `dotnet fshw stop` was required (it is not, and the
    /// on-disk task cache survives a restart anyway — so that folklore was never even
    /// a reliable cure).
    let replayBypassDiagnostic (stale: StaleArtifact list) : string =
        "Build cache bypassed: a stored result may not be replayed over outputs it no\n"
        + "longer describes. Rebuilding now — no daemon restart is needed.\n\n"
        + FsHotWatch.StaleArtifacts.describeAll stale

    /// Wrap a stale-artifact list in a "MSBuild lied" diagnostic suitable for
    /// the error ledger / BuildFailed payload.
    let staleDiagnostic (stale: StaleArtifact list) : string =
        let whyNotRepaired =
            if
                stale
                |> List.exists (fun s ->
                    match s.Reason with
                    | RefAssemblyStale _ -> true
                    | _ -> false)
            then
                $"\n\nfshw repaired the reference assemblies above and rebuilt up to %d{maxRefRepairRebuilds ()} time(s), \
                  the longest chain a repair can climb through this graph, and they are still not what the compiler \
                  wrote: a build keeps rewriting them, or the repair could not write them (see the log)."
            else
                ""

        $"The build reported success but left %d{stale.Length} stale artifact(s):\n"
        + FsHotWatch.StaleArtifacts.describeAll stale
        + "\n\nCompile the named projects, then run the command again. A project that this build command does not \
           build has to be compiled by the command that does. If one stays stale, delete its bin/ and obj/."
        + whyNotRepaired

    /// The one-line human verdict for each outcome. Pure, shared by the async
    /// worker's live log line and the synchronous BuildDone handler's terminal
    /// verdict, so what the log said and what the status carries can never
    /// disagree.
    let buildSummary (outcome: BuildOutcome) (entries: ErrorEntry list) : string =
        match outcome with
        | BuildPassed(out, rebuilt) -> describeBuildPassed out rebuilt
        | BuildArtifactsStale(stale, _) ->
            let projects = stale |> List.map _.Project |> List.distinct |> String.concat ", "
            $"build failed: %d{stale.Length} stale artifacts (%s{projects})"
        | BuildOutputFailed _ ->
            let errCount =
                entries
                |> List.filter (fun e -> e.Severity = DiagnosticSeverity.Error)
                |> List.length

            $"build failed: %d{errCount} errors"
        | BuildStopped(cause, _) -> $"build did not finish: %s{cause}"

    /// Run from the async build worker. Logging happens here (live UI), but
    /// the *captured* operations (ReportErrors / ClearErrors /
    /// EmitBuildCompleted / the terminal status) are deferred to the
    /// synchronous Custom BuildDone handler so the framework's per-event
    /// capture window records them for the task cache. Returns the completion
    /// message; the framework posts it back via RunExclusive.
    let applyBuildOutcome
        (ctx: PluginCtx<BuildMsg>)
        (outcome: BuildOutcome)
        (entries: ErrorEntry list)
        (elapsed: TimeSpan)
        (launchedUnder: ContentHash option)
        =
        match outcome with
        | BuildPassed _ -> ctx.Log(buildSummary outcome entries)
        | BuildArtifactsStale(stale, _) ->
            // Each artifact by path and time, not just the count in the summary.
            ctx.Log(staleDiagnostic stale)
            error "build" (staleDiagnostic stale)
        | BuildOutputFailed _
        | BuildStopped _ -> ()

        BuildDone(outcome, entries, elapsed, launchedUnder)

    /// Run verifyArtifactsFresh on a BuildPassed outcome and demote to
    /// BuildArtifactsStale if any project's DLL is stale. Other outcomes
    /// pass through. Worker-side: keeps the per-project mtime stat calls off
    /// the synchronous handler's capture window and lets cache replay re-emit
    /// the identical structured stale list.
    let verifyAndDemote (outcome: BuildOutcome) : BuildOutcome =
        match outcome with
        | BuildPassed(out, _) ->
            // ONE walk answers both: what this build left stale, and what it declined
            // to produce at all. Taken here rather than at `BuildDone` so the stat
            // calls stay off the synchronous handler's capture window, and because a
            // build that FAILED is not evidence about either question.
            let examinations = examineNow ()

            let stale =
                verifyArtifactsFresh examinations
                @ verifyPendingCopiesAfterBuild ()
                @ (staleRefPairs () |> List.map refFinding)

            match stale with
            | [] -> outcome
            | stale -> BuildArtifactsStale(stale, out)
        | _ -> outcome

    let inputsHasher = lazy BuildInputsHasher(graph)

    /// The build key of the inputs as they are on disk now.
    let inputsKey () : ContentHash =
        computeBuildCacheKey buildCommand buildArgs dependsOn (inputsHasher.Value.Compute())

    /// `inputsKey`, read just before a build's command starts (`BuildDone`). An input that
    /// cannot be read does not stop the build, which may not need it or will say so itself.
    let keyAtLaunch () : ContentHash option =
        try
            Some(inputsKey ())
        with ex ->
            warn "build" $"this build's result will not be cached, its inputs could not be read: %s{ex.Message}"
            None

    /// The outcome of a build whose command, or fshw's own work around it, threw.
    let couldNotRun (ex: exn) : BuildOutcome =
        BuildStopped($"could not run: %s{ex.Message}", [ ex.Message ])

    /// What a launch leaves owed. A claim the framework accepted owns the input. A
    /// refused one means "build" is held — by a finished build's result fold whenever
    /// `SlotHolder "build"` did not read `LiveRun` — and that fold runs `launchPending` when it is
    /// folded, so the input is kept for it to build rather than dropped.
    let retainedOn (claim: SharedRunClaim) (owed: FileChangeKind list) =
        match claim with
        | SharedClaimed
        | SharedQueued -> []
        | LocalSlotBusy ->
            info "build" "Build slot held by a finished build — keeping this change for its result to build"
            owed

    /// A claim the framework accepted is a build launched NOW, so it answers every
    /// `force-rebuild` requested so far. A refused one launched nothing and answers none:
    /// the build holding the slot keeps the stamp it launched under.
    let launchedOn (claim: SharedRunClaim) (force: ForceRebuildStamp) =
        match claim with
        | SharedClaimed
        | SharedQueued -> ForceRebuildStamp.launched force
        | LocalSlotBusy -> force

    /// When the latest launched build started: a claim the framework accepted launched
    /// one at `started`; a refused one launched nothing, so the previous start stands.
    let startedOn (claim: SharedRunClaim) (started: DateTime) (previous: DateTime option) =
        match claim with
        | SharedClaimed
        | SharedQueued -> Some started
        | LocalSlotBusy -> previous

    /// Re-stamp what `owed` names that was written since the previous build started
    /// (`restampEditedSince`). `None`: no build has run yet, so nothing can have raced one.
    let restampRaced (repoRoot: string) (previousStart: DateTime option) (owed: FileChangeKind list) =
        previousStart
        |> Option.iter (fun since -> restampEditedSince since (ownInputs repoRoot owed) |> ignore)

    /// `owed` is the input this build is for. A refused claim keeps it owed: see
    /// `retainedOn`. `previousStart` is when the build before this one started; every
    /// owed input written since then is re-stamped first (`restampRaced`).
    let startBuild
        (ctx: PluginCtx<BuildMsg>)
        (idle: Lifecycle<Idle, BuildOutcome option>)
        (force: ForceRebuildStamp)
        (previousStart: DateTime option)
        (owed: FileChangeKind list)
        =
        restampRaced ctx.RepoRoot previousStart owed
        let buildStarted = DateTime.UtcNow
        ctx.Log $"Running: %s{buildCommand} %s{buildArgs}"

        // RunExclusive "build": the framework guarantees only one build runs at a
        // time (and reports Running at the claim). A trigger whose claim is refused
        // keeps its input owed (`retainedOn`).
        let claim =
            ctx.RunExclusiveShared
                "build"
                "build-artifacts"
                (fun _ ->
                    admittedSubtask
                        ctx
                        "build"
                        "dotnet build"
                        (async {
                            try
                                let launchedUnder = keyAtLaunch ()
                                let ranFrom = FsHotWatch.HostClock.read FsHotWatch.HostClock.system

                                let result, teardown, sideLogReading = runSettled ctx buildCommand buildArgs

                                let overrun =
                                    match result with
                                    | TimedOut(after, tail, kill) ->
                                        let summary, report =
                                            describeBuildOverrun
                                                (nodeReuseOf buildCommand buildArgs)
                                                sideLogReading
                                                (BuildScope.WholeCommand $"%s{buildCommand} %s{buildArgs}")
                                                after
                                                (ranFrom, FsHotWatch.HostClock.read FsHotWatch.HostClock.system)
                                                (ProcessOutput.text tail)
                                                teardown
                                                kill

                                        Some(summary, report, $"%s{report}\n%s{renderOutput tail}")
                                    | _ -> None

                                let outputText =
                                    match overrun with
                                    | Some(_, _, text) -> text
                                    | None -> outputOf result

                                let exitCode =
                                    match result with
                                    | Failed(code, _) -> Some code
                                    | _ -> None

                                let (decidedOutcome, parsedEntries) =
                                    decideBuildOutcome (isSucceeded result) exitCode outputText

                                // Why the build was stopped, and what heads its entries.
                                let stopped =
                                    match overrun with
                                    | Some(summary, _, text) -> Some(summary, text)
                                    | None ->
                                        whyNoAnswer (DateTime.UtcNow - buildStarted) result
                                        |> Option.map (fun cause -> cause, $"Build did not finish: %s{cause}")

                                let rawOutcome, entries =
                                    match stopped, decidedOutcome with
                                    | Some(cause, lead), BuildOutputFailed outputs ->
                                        BuildStopped(cause, outputs), leadWithOverruns [ lead ] parsedEntries
                                    | _ -> decidedOutcome, parsedEntries

                                let copyVerifiedOutcome, verifiedEntries =
                                    verifyCopyRetryWarnings ctx.RepoRoot rawOutcome entries

                                let outcome =
                                    verifyAndDemote copyVerifiedOutcome
                                    |> withRebuiltCount outputWrittenAt buildStarted

                                match outcome, result, overrun with
                                | BuildStopped _, _, Some(summary, report, _) ->
                                    // The full report rides in `entries` (it heads `outputText`)
                                    // and in the log; the summary is the status one-liner. Both
                                    // name the command, the budget and what the kill left behind.
                                    ctx.Log report
                                    error "build" report
                                    ctx.CompleteWithTimeout summary
                                | BuildStopped(cause, _), _, None ->
                                    ctx.Log $"Build did not finish: %s{cause}"
                                    error "build" $"Build did not finish: %s{cause}"

                                    match result with
                                    | Failed(exitCode, output) when
                                        BuildDiagnostics.parseMSBuildDiagnostics (ProcessOutput.text output)
                                        |> List.isEmpty
                                        ->
                                        // A failure without diagnostics is precisely the shape an
                                        // unfinished drain fakes, so this line renders the
                                        // capture, which NAMES the incomplete read rather than
                                        // letting a silence we never heard read as a silent build.
                                        let detail = formatSilentFailureDiagnostic exitCode (renderOutput output)
                                        ctx.Log detail
                                        error "build" detail
                                    | _ -> ()
                                | BuildOutputFailed _, _, _ ->
                                    ctx.Log "Build FAILED"
                                    error "build" "Build FAILED"
                                | _ -> ()

                                return
                                    applyBuildOutcome
                                        ctx
                                        outcome
                                        verifiedEntries
                                        (DateTime.UtcNow - buildStarted)
                                        launchedUnder
                            with ex ->
                                let crashEntry = ErrorEntry.error ex.Message
                                // ReportErrors / EmitBuildCompleted belong to the synchronous
                                // BuildDone handler, not here — see `applyBuildOutcome`.
                                return BuildDone(couldNotRun ex, [ crashEntry ], DateTime.UtcNow - buildStarted, None)
                        }))
                (classifyBuildMsg buildSummary)
                (fun ex ->
                    BuildDone(couldNotRun ex, [ ErrorEntry.error ex.Message ], DateTime.UtcNow - buildStarted, None))

        // State carries the prior idle lifecycle. The synchronous BuildDone
        // handler advances Lifecycle.start ▸ complete when the framework posts
        // the completion message back. "is the build running" is owned by
        // ctx.SlotHolder "build".
        { LastBuild = idle
          PendingFiles = retainedOn claim owed
          SatisfiedDeps = Set.empty
          ActiveTestRuns = Set.empty
          ForceRebuild = launchedOn claim force
          // A build that is starting has not completed, so it has earned nothing yet: the
          // previous failure stops being the current answer the moment a new build runs.
          BuildFailure = None
          LastBuildStartedAt = startedOn claim buildStarted previousStart }

    let startTemplateBuild
        (ctx: PluginCtx<BuildMsg>)
        (idle: Lifecycle<Idle, BuildOutcome option>)
        (force: ForceRebuildStamp)
        (previousStart: DateTime option)
        (template: string)
        (files: AbsFilePath list)
        (owed: FileChangeKind list)
        =
        let nonTestFiles = files |> List.filter (fun f -> not (isTestFile f))

        let affected = graph.GetAffectedProjects(nonTestFiles)

        let buildable = affected |> List.filter (fun p -> not (isTestProject p))

        if buildable.IsEmpty then
            startBuild ctx idle force previousStart owed
        else
            restampRaced ctx.RepoRoot previousStart owed
            let buildableSet = buildable |> Set.ofList

            let roots =
                buildable
                |> List.filter (fun proj ->
                    let dependents = graph.GetDependents(proj)
                    dependents |> List.exists (fun d -> buildableSet.Contains(d)) |> not)

            let buildStarted = DateTime.UtcNow

            let claim =
                ctx.RunExclusiveShared
                    "build"
                    "build-artifacts"
                    (fun _ ->
                        admittedSubtask
                            ctx
                            "build"
                            $"dotnet build ({roots.Length} roots)"
                            (async {
                                try
                                    let launchedUnder = keyAtLaunch ()
                                    let mutable failures = []
                                    let mutable outputs = []

                                    let mutable finished = []
                                    let mutable overruns = []
                                    // Why each root that gave no answer gave none.
                                    let mutable stops = []

                                    for index, root in List.indexed roots do
                                        let rootStr = AbsProjectPath.value root
                                        let rendered = template.Replace(TemplatePlaceholder, rootStr)
                                        let (cmd, cmdArgs) = splitCommand rendered
                                        ctx.Log $"Running template: %s{cmd} %s{cmdArgs}"
                                        let rootStarted = DateTime.UtcNow
                                        let rootRanFrom = FsHotWatch.HostClock.read FsHotWatch.HostClock.system

                                        try
                                            let result, teardown, sideLogReading = runSettled ctx cmd cmdArgs

                                            match result with
                                            | Succeeded _ -> outputs <- outputOf result :: outputs
                                            | TimedOut(after, tail, kill) ->
                                                let queued =
                                                    roots |> List.skip (index + 1) |> List.map AbsProjectPath.value

                                                let summary, report =
                                                    describeBuildOverrun
                                                        (nodeReuseOf cmd cmdArgs)
                                                        sideLogReading
                                                        (BuildScope.TemplateRoot(
                                                            $"%s{cmd} %s{cmdArgs}",
                                                            rootStr,
                                                            List.rev finished,
                                                            queued
                                                        ))
                                                        after
                                                        (rootRanFrom,
                                                         FsHotWatch.HostClock.read FsHotWatch.HostClock.system)
                                                        (ProcessOutput.text tail)
                                                        teardown
                                                        kill

                                                let output = $"%s{report}\n%s{renderOutput tail}"
                                                overruns <- output :: overruns
                                                stops <- summary :: stops
                                                outputs <- output :: outputs
                                                ctx.Log report
                                                error "build" report
                                                ctx.CompleteWithTimeout summary
                                                failures <- output :: failures
                                            | Failed _ ->
                                                whyNoAnswer (DateTime.UtcNow - rootStarted) result
                                                |> Option.iter (fun cause ->
                                                    stops <- $"%s{rootStr} %s{cause}" :: stops)

                                                let output = outputOf result
                                                outputs <- output :: outputs
                                                ctx.Log $"Template build FAILED for %s{rootStr}"
                                                error "build" $"Template build FAILED for %s{rootStr}"
                                                failures <- output :: failures

                                            finished <- (rootStr, DateTime.UtcNow - rootStarted) :: finished
                                        with ex ->
                                            ctx.Log $"Template build exception for %s{rootStr}: %s{ex.Message}"
                                            error "build" $"Template build exception for %s{rootStr}: %s{ex.Message}"
                                            failures <- ex.Message :: failures
                                            stops <- $"%s{rootStr} could not run: %s{ex.Message}" :: stops

                                    let failedOutputs = failures |> List.rev

                                    let (rawOutcome, entries) =
                                        if failures.IsEmpty then
                                            let combinedOutput = outputs |> List.rev |> String.concat "\n"
                                            decideBuildOutcome true None combinedOutput
                                        else
                                            let failedText = failedOutputs |> String.concat "\n"
                                            let parsed = BuildDiagnostics.parseMSBuildDiagnostics failedText

                                            let entries =
                                                if parsed.IsEmpty then
                                                    failedOutputs |> List.map ErrorEntry.error
                                                else
                                                    parsed

                                            // One root without an answer leaves the whole build without
                                            // one, though another root failed on its own.
                                            let outcome =
                                                match List.rev stops with
                                                | [] -> BuildOutputFailed failedOutputs
                                                | causes -> BuildStopped(String.concat "; " causes, failedOutputs)

                                            outcome, leadWithOverruns (List.rev overruns) entries

                                    let copyVerifiedOutcome, verifiedEntries =
                                        verifyCopyRetryWarnings ctx.RepoRoot rawOutcome entries

                                    return
                                        applyBuildOutcome
                                            ctx
                                            (verifyAndDemote copyVerifiedOutcome
                                             |> withRebuiltCount outputWrittenAt buildStarted)
                                            verifiedEntries
                                            (DateTime.UtcNow - buildStarted)
                                            launchedUnder
                                with ex ->
                                    error "build" $"Unexpected error: %s{ex.Message}"

                                    return
                                        BuildDone(
                                            couldNotRun ex,
                                            [ ErrorEntry.error ex.Message ],
                                            DateTime.UtcNow - buildStarted,
                                            None
                                        )
                            }))
                    (classifyBuildMsg buildSummary)
                    (fun ex ->
                        BuildDone(
                            couldNotRun ex,
                            [ ErrorEntry.error ex.Message ],
                            DateTime.UtcNow - buildStarted,
                            None
                        ))

            { LastBuild = idle
              PendingFiles = retainedOn claim owed
              SatisfiedDeps = Set.empty
              ActiveTestRuns = Set.empty
              ForceRebuild = launchedOn claim force
              BuildFailure = None
              LastBuildStartedAt = startedOn claim buildStarted previousStart }

    let handleSourceChanged
        (ctx: PluginCtx<BuildMsg>)
        (state: BuildState)
        (idle: Lifecycle<Idle, BuildOutcome option>)
        (files: AbsFilePath list)
        (owed: FileChangeKind list)
        =
        // A test-file-only change is NOT a build no-op: the changed test project is
        // run by test-prune via `dotnet run --no-build`, which executes the on-disk
        // assembly, and only MSBuild re-emits that assembly — FCS's in-memory
        // `BatchChecked` type-check signal does not. Skipping the build for such a
        // change leaves a stale DLL for `--no-build` to run → false green (ADR-012).
        match buildTemplate with
        | Some template ->
            { (startTemplateBuild ctx idle state.ForceRebuild state.LastBuildStartedAt template files owed) with
                SatisfiedDeps = state.SatisfiedDeps
                ActiveTestRuns = state.ActiveTestRuns }
        | None ->
            { (startBuild ctx idle state.ForceRebuild state.LastBuildStartedAt owed) with
                SatisfiedDeps = state.SatisfiedDeps
                ActiveTestRuns = state.ActiveTestRuns }

    let handleProjectChanged
        (ctx: PluginCtx<BuildMsg>)
        (state: BuildState)
        (idle: Lifecycle<Idle, BuildOutcome option>)
        (owed: FileChangeKind list)
        =
        { (startBuild ctx idle state.ForceRebuild state.LastBuildStartedAt owed) with
            SatisfiedDeps = state.SatisfiedDeps
            ActiveTestRuns = state.ActiveTestRuns }

    let launchPending (ctx: PluginCtx<BuildMsg>) (state: BuildState) =
        if
            ctx.SlotHolder "build" = SlotHolder.LiveRun
            || not state.ActiveTestRuns.IsEmpty
            || not (allDepsSatisfied state.SatisfiedDeps)
        then
            state
        else
            let hasProjectChange =
                state.PendingFiles
                |> List.exists (function
                    | ProjectChanged _ -> true
                    | _ -> false)

            let sourceFiles =
                state.PendingFiles
                |> List.collect (function
                    | SourceChanged files -> files
                    | _ -> [])
                |> List.map AbsFilePath.create
                |> List.distinct

            match hasProjectChange, sourceFiles with
            | true, _ -> handleProjectChanged ctx state state.LastBuild state.PendingFiles
            | _, _ :: _ -> handleSourceChanged ctx state state.LastBuild sourceFiles state.PendingFiles
            | _ -> state

    { Name = PluginName.create "build"
      Init =
        { LastBuild = Lifecycle.create None
          PendingFiles = []
          SatisfiedDeps = Set.empty
          ActiveTestRuns = Set.empty
          ForceRebuild = ForceRebuildStamp.none
          // A build that is starting has not completed, so it has earned nothing yet: the
          // previous failure stops being the current answer the moment a new build runs.
          BuildFailure = None
          LastBuildStartedAt = None }
      Update =
        fun ctx state event ->
            async {
                match event with
                | TestRunStarted started ->
                    let activeTestRuns = Set.add started.RunId state.ActiveTestRuns

                    return
                        { state with
                            ActiveTestRuns = activeTestRuns }

                | TestRunCompleted completed ->
                    let activeTestRuns = Set.remove completed.RunId state.ActiveTestRuns

                    let updated =
                        { state with
                            ActiveTestRuns = activeTestRuns }

                    return launchPending ctx updated

                // --- CommandCompleted: track dependency satisfaction ---
                | CommandCompleted result when depNames.Contains(result.Name) ->
                    match result.Outcome with
                    | FsHotWatch.Events.CommandFailed _ ->
                        ctx.ReportStatus(
                            PluginStatus.failedNow
                                $"dependency failed: %s{result.Name}"
                                $"dependency failed: %s{result.Name}"
                                TimeSpan.Zero
                        )

                        return state
                    | FsHotWatch.Events.CommandSucceeded _ ->
                        let newDeps = Set.add result.Name state.SatisfiedDeps

                        if allDepsSatisfied newDeps then
                            let updatedState = { state with SatisfiedDeps = newDeps }
                            return launchPending ctx updatedState
                        else
                            return { state with SatisfiedDeps = newDeps }

                // Coverage/test hosts instrument output DLLs in place. Preserve
                // every observed input change, but do not let the resulting cache
                // replay miss launch MSBuild into a live host.
                | FileChanged change when not state.ActiveTestRuns.IsEmpty ->
                    info "build" "Deferring file change until the active test host completes"

                    return
                        { state with
                            PendingFiles = state.PendingFiles @ [ change ] }

                // --- FileChanged: buffer if deps not yet satisfied ---
                | FileChanged change when not depNames.IsEmpty && not (allDepsSatisfied state.SatisfiedDeps) ->
                    info "build" "Buffering file change — waiting for dependencies"

                    return
                        { state with
                            PendingFiles = state.PendingFiles @ [ change ] }

                // A busy local slot may mean either a running build or one queued
                // behind a test host's artifact lease. Preserve every later change:
                // template builds close over the roots selected at claim time, so a
                // second root arriving while queued is not covered by that work.
                | FileChanged change when ctx.SlotHolder "build" = SlotHolder.LiveRun ->
                    info "build" "Buffering file change — build already running or queued"

                    return
                        { state with
                            PendingFiles = state.PendingFiles @ [ change ] }

                // --- FileChanged: normal handling (no deps or all satisfied) ---
                | FileChanged(SourceChanged files as change) ->
                    return
                        handleSourceChanged
                            ctx
                            state
                            state.LastBuild
                            (files |> List.map AbsFilePath.create)
                            (state.PendingFiles @ [ change ])
                | FileChanged(ProjectChanged _ as change) ->
                    return handleProjectChanged ctx state state.LastBuild (state.PendingFiles @ [ change ])
                | Custom ForceRebuildRequested ->
                    return
                        { state with
                            ForceRebuild = ForceRebuildStamp.request state.ForceRebuild }
                | Custom(BuildDone(outcome, entries, elapsed, _)) ->
                    // The completion message arrives carrying the pre-build idle
                    // lifecycle; advance it through Running ▸ Completed for
                    // activity-log bookkeeping.
                    let prevIdle = state.LastBuild

                    let idle = Lifecycle.complete (Some outcome) (Lifecycle.start prevIdle)

                    // Minted HERE, in the fold that records the outcome, so the answer is
                    // published with the work it belongs to and cannot be reported by
                    // anything that did not run a build. The generation is the host's
                    // current model: a failure under no model, or one this build cannot
                    // name, is not an answer about the model the verdict is graded
                    // against, and `fromFailure` refuses it.
                    let buildFailure =
                        match outcome with
                        | BuildPassed _ -> None
                        | BuildArtifactsStale _
                        | BuildOutputFailed _
                        | BuildStopped _ ->
                            let generation =
                                match ctx.ProjectGraph.ObserveModel() with
                                | FsHotWatch.ProjectModel.Observation.Available model -> Some model.Generation
                                | FsHotWatch.ProjectModel.Observation.Unobserved
                                | FsHotWatch.ProjectModel.Observation.Rediscovering _
                                | FsHotWatch.ProjectModel.Observation.Unavailable _ -> None

                            FsHotWatch.Events.CompletedBuildFailure.fromFailure
                                generation
                                (buildSummary outcome entries)

                    // Apply captured operations within this synchronous handler so
                    // the framework's cache-write window records them; replay of
                    // a cached BuildDone re-fires them via EmittedEvents + Errors.
                    //
                    // Contract: BuildSucceeded means every project's DLL is
                    // up-to-date with its sources. The async worker already demoted
                    // BuildPassed to BuildArtifactsStale where it wasn't, so this
                    // handler only dispatches the terminal cases — each
                    // carrying the same `buildSummary` line the worker logged, so
                    // log and status can never disagree.
                    match outcome with
                    | BuildPassed _ ->
                        if entries.IsEmpty then
                            ctx.ClearErrors "<build>"
                        else
                            ctx.ReportErrors "<build>" entries

                        ctx.EmitBuildCompleted(BuildSucceeded)

                        PluginCtxHelpers.completeWith ctx (buildSummary outcome entries) elapsed
                    | BuildArtifactsStale(stale, _) ->
                        let detail = staleDiagnostic stale
                        let entry = ErrorEntry.error detail
                        ctx.ReportErrors "<build>" (entry :: entries)
                        ctx.EmitBuildCompleted(BuildFailed [ detail ])

                        ctx.ReportStatus(PluginStatus.failedNow detail (buildSummary outcome entries) elapsed)
                    | BuildOutputFailed outputs ->
                        ctx.ReportErrors "<build>" entries
                        ctx.EmitBuildCompleted(BuildFailed outputs)
                        // The head is the failure's description when one was made; the raw output follows.
                        let errorDetail =
                            outputs |> List.tryHead |> Option.defaultValue "" |> truncateOutput 5

                        ctx.ReportStatus(
                            PluginStatus.failedNow
                                $"Build failed: %s{errorDetail}"
                                (buildSummary outcome entries)
                                elapsed
                        )
                    | BuildStopped(_, outputs) ->
                        let summary = buildSummary outcome entries
                        ctx.ReportErrors "<build>" entries
                        ctx.EmitBuildCompleted(BuildFailed outputs)
                        ctx.ReportStatus(PluginStatus.failedNow summary summary elapsed)

                    // A manual/forced test can overlap this build. Any changes observed
                    // under that live host remain owed when this older build completes;
                    // keep them until the host boundary permits a subsequent build.
                    let completedState =
                        { state with
                            LastBuild = idle
                            SatisfiedDeps =
                                if state.PendingFiles.IsEmpty then
                                    Set.empty
                                else
                                    state.SatisfiedDeps
                            ActiveTestRuns = state.ActiveTestRuns
                            // A build has now actually run, which is what `force-rebuild`
                            // asked for. Spent HERE rather than where the cache key read
                            // it, so a lookup that never reached a build (a suppressed or
                            // superseded dispatch) cannot spend the request and leave the
                            // artifacts stale anyway. And spent only up to the stamp this
                            // build LAUNCHED under: a build already in flight when the
                            // request folded never saw it, so it cannot answer it.
                            ForceRebuild = ForceRebuildStamp.completed state.ForceRebuild
                            BuildFailure = buildFailure }

                    // A PASSED build answers every change buffered behind it that it had
                    // already read (`coveredByBuild`); building those again rebuilds nothing.
                    // Anything it cannot prove covered, or a build that failed or still owes
                    // a `force-rebuild`, keeps every change owed.
                    let completedState =
                        match outcome, completedState.LastBuildStartedAt with
                        | BuildPassed _, Some started when not completedState.ForceRebuild.Pending ->
                            let covered, owed =
                                completedState.PendingFiles |> List.partition (coveredByBuild started)

                            if not covered.IsEmpty then
                                info
                                    "build"
                                    $"%d{covered.Length} change(s) buffered behind this build predate its start, so it already built them; not building again"

                            { completedState with
                                PendingFiles = owed
                                SatisfiedDeps =
                                    if owed.IsEmpty then
                                        Set.empty
                                    else
                                        completedState.SatisfiedDeps }
                        | _ -> completedState

                    return launchPending ctx completedState

                | _ -> return state
            }
      PrepareCommit = None
      Commands =
        [ // Idempotent and cheap: it sets a flag in owner state, it does not build. The
          // next cache LOOKUP folded after it misses, so the build runs for real and
          // re-emits the artifacts TestPrune gates on. `confirm` calls it because the
          // unfiltered verb does not get to trust a cache when its job is to be the thing
          // you trust. The reply waits for the intent's committed state: until then a
          // lookup could still replay.
          //
          // Its own intent key, not "build": a request queued behind a running build
          // would hold the caller for the length of that build.
          //
          // The literal, not a shared constant: plugins live BELOW the CLI, so
          // `IpcParsing.ForceRebuildCommand` is not visible here. Same split as
          // "set-scope"/"run-tests" in TestPrunePlugin. The CLI-side constant
          // carries the contract doc; a test pins the two spellings together.
          "force-rebuild",
          PluginCommand.Request(fun ctx _args ->
              async {
                  do!
                      ctx.EnqueueExclusiveIntent "force-rebuild" (Some "force-rebuild") ForceRebuildRequested
                      |> Async.AwaitTask

                  return BuildReplies.ForceRebuild.serialize BuildReplies.ForceRebuild.Forced
              })
          |> PluginCommand.typed BuildReplies.ForceRebuildSchema
          "build-status",
          PluginCommand.Observe(fun _ctx state _args ->
              async {
                  let status =
                      match Lifecycle.value state.LastBuild with
                      | Some(BuildPassed(output, _)) -> BuildReplies.BuildStatus.Passed(truncateOutput 200 output)
                      | Some(BuildArtifactsStale(stale, _)) ->
                          BuildReplies.BuildStatus.Failed(staleDiagnostic stale |> truncateOutput 200)
                      | Some(BuildOutputFailed outputs)
                      | Some(BuildStopped(_, outputs)) ->
                          BuildReplies.BuildStatus.Failed(outputs |> String.concat "\n" |> truncateOutput 200)
                      | None -> BuildReplies.BuildStatus.NotRun

                  return BuildReplies.BuildStatus.serialize status
              })
          |> PluginCommand.typed BuildReplies.BuildStatusSchema ]
      Subscriptions =
        // Deliberately NOT `BatchChecked`: every source change drives a real
        // MSBuild build, so there is no test-only-skip phase to wait on the FCS
        // cohort signal for. TestPrune keeps its own subscription (AffectedTests).
        Set.ofList (
            [ SubscribeFileChanged; SubscribeTestRunStarted; SubscribeTestRunCompleted ]
            @ (if dependsOn.IsEmpty then
                   []
               else
                   [ SubscribeCommandCompleted ])
        )
      CacheKey =
        // content-merkle key over all build-relevant files in the project graph.
        // A Custom BuildDone carries the key its build was launched under, which is what a
        // FileChanged over those same inputs computes, so the stored result is found. The
        // merkle hashes EVERY source file (test files included), so a test-file edit moves
        // the key → cache miss → a real build runs and re-emits the test DLL before it's
        // executed.
        let cacheKey (state: BuildState) (event: PluginEvent<BuildMsg>) : ContentHash option =
            match event with
            // THE STORE, and the only event that is one. A `Custom BuildDone` is this
            // plugin's own post — the delivery of a build that HAS run — and the
            // framework never READS the cache on a `Custom` (its dispatch loop nulls the
            // replay key for them), so this arm exists solely to mint the entry the next
            // lookup hits. Both gates below therefore skip it: suppressing the write
            // would leave every recovered build permanently uncacheable, turning two
            // correctness fixes into a standing inner-loop regression.
            //
            // Except a stale-artifact red, which is a fact about the OUTPUTS and not about
            // the inputs this key names. Stored under the merkle it outlives its cause:
            // delete `bin/`, rebuild outside fshw, and the next lookup finds nothing stale
            // and replays the red (AUTOMATION-1518). Unstored, the red is simply re-earned
            // by the next build for as long as it stays true.
            //
            // Except, too, a build that was stopped: it says nothing about the inputs, and
            // stored it made a queue two hours gone fail a green tree (FSHW-190).
            | Custom(BuildDone((BuildArtifactsStale _ | BuildStopped _), _, _, _)) -> None
            | Custom(BuildDone((BuildPassed _ | BuildOutputFailed _), _, _, launchedUnder)) -> launchedUnder
            | Custom ForceRebuildRequested -> None

            // Only events that can actually launch a build are reads, and both gates
            // belong to those reads. Test lifecycle events are state notifications;
            // letting them read replays BuildCompleted and creates a test-run loop.
            //
            // These arms used to match `FileChanged` alone, which is only the whole story
            // for a plugin with no `dependsOn`. With one, a `FileChanged` arriving before
            // the dependencies are satisfied is BUFFERED into `PendingFiles` and the
            // build is launched by the `CommandCompleted` that satisfies the last one —
            // so for exactly the repos that use `dependsOn`, the event that starts the
            // build fell through to an ungated `inputsKey()`. `confirm`'s force-rebuild
            // and the artifact re-verification below were both bypassed
            // on the only lookup that could have applied them.
            //
            // While the supplied state asks for a forced rebuild the LOOKUP must miss so a
            // real build runs.
            // `None` is the framework's documented "outputs missing" bypass — skip the
            // cache, run Update.
            | FileChanged _ when not state.ActiveTestRuns.IsEmpty -> None
            | CommandCompleted result when depNames.Contains result.Name && not state.ActiveTestRuns.IsEmpty -> None
            | FileChanged _ when state.ForceRebuild.Pending -> None
            | CommandCompleted result when depNames.Contains result.Name && state.ForceRebuild.Pending -> None

            // Re-verify the ARTIFACTS at cache-replay time, not only after a real
            // build.
            //
            // Two correct answers, deadlocked. The key below is a content merkle over
            // SOURCES, so it is structurally blind to what happened to the OUTPUTS —
            // a `bin/` deleted, half-written, produced by another workspace, or a
            // source rewritten to byte-identical content with a NEW mtime all leave it
            // unmoved, and the entry replays "built N projects (cached)" without
            // looking at a single artifact. TestPrune's freshness gate then compares
            // MTIMES, correctly finds the output older than the source, and refuses to
            // run `--no-build` on stale code. Both are right; together they never move,
            // and re-running `check` reproduces it verbatim because nothing in the loop
            // is a function of the previous attempt.
            //
            // `replayBlockers` is the arbiter because outputs are the ground truth for
            // a claim ABOUT outputs: a cache hit may not assert freshness it has never
            // confirmed. It is the same walk the real-build path runs
            // (`verifyAndDemote`), so cache-hit and real-build become genuinely
            // indistinguishable downstream.
            //
            // Case 1 removes the old report-only split: the same
            // attributable findings govern replay and the post-build verdict.
            //
            // Cheap on the hot path, and it reads no file CONTENTS: two stats per
            // project (canonical DLL) and per graph source (`GetNewestSource` walks
            // every source of every project), so ~2 × (projects + sources), plus two
            // more per dependency COPY (37 of them in the consuming repo whose wedges
            // were observed). The copy check is stat-only for the same reason the
            // rest of the gate is — the byte comparison is 157 MB / ~107 ms there, and
            // it answers a question a rebuild cannot act on. See `replayBlockers`.
            //
            // MEASURED on this repo's own graph (12 projects / 135 files, min of 50
            // interleaved lookups, apple silicon): the gate alone is 0.40 ms
            // (0.404/0.395/0.411 across three runs) against a merkle that SHA-256s the
            // same tree in 9.7-11.4 ms. So a warm lookup grows by ~4% — and end to end
            // the difference is not even recoverable by subtraction, because the
            // merkle's own run-to-run spread (±1.5 ms) is wider than the whole gate.
            // An earlier note here put the merkle at 30-40 ms; that was overstated by
            // 3-4x, and the gate's 0.46 ms held up.
            //
            // Ordered BEFORE the merkle so a bypass skips that hash entirely: the
            // WEDGE path is now cheaper than the warm path, not dearer.
            | FileChanged _ ->
                match replayBlockers () with
                | [] -> Some(inputsKey ())
                | stale ->
                    info "build" (replayBypassDiagnostic stale)
                    None

            | CommandCompleted result when depNames.Contains result.Name ->
                match result.Outcome with
                | CommandSucceeded _ ->
                    match replayBlockers () with
                    | [] -> Some(inputsKey ())
                    | stale ->
                        info "build" (replayBypassDiagnostic stale)
                        None
                | CommandFailed _ -> None

            // Test lifecycle events exist only to maintain ActiveTestRuns. They must
            // reach Update; replaying a cached BuildCompleted here launches another
            // test run and feeds the same lifecycle events back forever. Irrelevant
            // CommandCompleted events likewise cannot trigger a build.
            | _ -> None

        Some cacheKey
      // There is NO cold-start gate in the framework — a comment here used to claim
      // one ("replay is suppressed until this plugin completes once in-session"), and
      // nothing in `PluginFramework`/`PluginHost` implements it. The task cache is
      // file-backed (`FileTaskCache`), so it also survives `fshw stop`: the FIRST
      // dispatch of a brand-new daemon can and does replay a stored build. The gate
      // above is the only thing standing between a stored verdict and a `bin/` that
      // never earned it.
      Teardown = None }

/// Case 1 promotes the corrected detector. The boolean
/// remains in this compatibility entry point so existing callers still compile, but
/// there is no longer an unsafe report-only mode: attributable stale output always
/// prevents both cache replay and a newly minted success.
let createWith
    (artifactGateReddens: bool)
    (command: string)
    (args: string)
    (environment: (string * string) list)
    (graph: FsHotWatch.ProjectGraph.IProjectGraphReader)
    (testProjectNames: string list)
    (buildTemplate: string option)
    (dependsOn: string list)
    (timeoutSec: int option)
    =
    createArmedWith
        armedAtSpawn
        artifactGateReddens
        command
        args
        environment
        graph
        testProjectNames
        buildTemplate
        dependsOn
        timeoutSec

/// The ordinary enforcing constructor. `createWith` retains its former boolean only
/// for source compatibility; promoting the corrected detector removed the unsafe report-only behavior.
let create
    (command: string)
    (args: string)
    (environment: (string * string) list)
    (graph: FsHotWatch.ProjectGraph.IProjectGraphReader)
    (testProjectNames: string list)
    (buildTemplate: string option)
    (dependsOn: string list)
    (timeoutSec: int option)
    =
    createWith true command args environment graph testProjectNames buildTemplate dependsOn timeoutSec

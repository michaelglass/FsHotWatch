/// Core event and status types for the FsHotWatch daemon.
module FsHotWatch.Events

open System.IO
open FSharp.Compiler.CodeAnalysis

/// The process working directory was deleted while the process still stood in it, so a
/// relative path has nothing to resolve against. Names the directory the process was last
/// seen in — the cause — rather than surfacing as a missing file at every call site.
type WorkingDirectoryMissingException(lastKnownDirectory: string option, inner: exn) =
    inherit
        DirectoryNotFoundException(
            (match lastKnownDirectory with
             | Some dir -> $"The process working directory '{dir}' no longer exists"
             | None -> "The process working directory no longer exists (it was never read successfully)")
            + "; relative paths cannot be resolved until the process is restarted in a directory that exists.",
            inner
        )

    /// The working directory as last read successfully by this process, if it ever was.
    member _.LastKnownDirectory = lastKnownDirectory

/// Resolves paths to absolute form against the working directory `getCwd` reads, without
/// letting a vanished working directory hide: it remembers the last directory read, so
/// the failure can name the directory that went away.
type internal WorkingDirectoryReader(getCwd: unit -> string) =
    [<VolatileField>]
    let mutable lastKnown: string option = None

    member _.Read() =
        try
            let dir = getCwd ()
            lastKnown <- Some dir
            dir
        with :? FileNotFoundException as ex ->
            raise (WorkingDirectoryMissingException(lastKnown, ex))

    /// A fully qualified path is only normalized and never consults the working directory;
    /// a relative one resolves against it.
    member this.Resolve(path: string) =
        if Path.IsPathFullyQualified path then
            Path.GetFullPath path
        else
            Path.GetFullPath(path, this.Read())

/// The process's own working directory.
module private AbsolutePath =
    let private processWorkingDirectory =
        WorkingDirectoryReader(Directory.GetCurrentDirectory)

    let resolve (path: string) = processWorkingDirectory.Resolve path

/// Absolute file path — normalized at construction time via Path.GetFullPath.
/// Raises WorkingDirectoryMissingException for a relative path once the working directory is gone.
[<Struct>]
type AbsFilePath = private AbsFilePath of string

module AbsFilePath =
    let create (path: string) = AbsFilePath(AbsolutePath.resolve path)
    let value (AbsFilePath p) = p

/// Absolute project path (.fsproj) — normalized at construction time via Path.GetFullPath.
/// Raises WorkingDirectoryMissingException for a relative path once the working directory is gone.
[<Struct>]
type AbsProjectPath = private AbsProjectPath of string

module AbsProjectPath =
    let create (path: string) =
        AbsProjectPath(AbsolutePath.resolve path)

    let value (AbsProjectPath p) = p

/// Opaque content hash — wraps raw hash strings to prevent mixing with other strings.
[<Struct>]
type ContentHash = private ContentHash of string

module ContentHash =
    let create (hash: string) = ContentHash hash
    let value (ContentHash h) = h

/// Identifies a check result in the cache
type CacheKey =
    {
        /// Content hash of the file being checked (from file size + mtime).
        FileHash: ContentHash
        /// Hash of project options (dependencies, compiler flags)
        ProjectOptionsHash: ContentHash
    }

/// Describes what kind of file change was detected by the watcher.
type FileChangeKind =
    /// F# source files (.fs, .fsx) changed.
    | SourceChanged of files: string list
    /// Project files (.fsproj, .props, project.assets.json) changed.
    | ProjectChanged of files: string list
    /// Solution file (.sln, .slnx) changed.
    | SolutionChanged

/// Result of a build operation.
type BuildResult =
    | BuildSucceeded
    | BuildFailed of errors: string list

/// One FCS diagnostic as a `check` record keeps it (`CheckRecords`, ADR-059 §17): every
/// field a consumer reads, paths as the worktree reads them.
type StoredDiagnostic =
    {
        FileName: string
        StartLine: int
        StartColumn: int
        EndLine: int
        EndColumn: int
        ErrorNumber: int
        /// Filed as its `%A` spelling, as `CheckCache.fcsCheckSignature` spells it
        /// (`StoredDiagnostic.severityToken`), and parsed back by `severityOfToken`.
        Severity: FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity
        Subcategory: string
        Message: string
    }

module StoredDiagnostic =
    open FSharp.Compiler.Diagnostics

    /// A severity as a `check` record files it: its `%A` spelling.
    let severityToken (severity: FSharpDiagnosticSeverity) : string = $"%A{severity}"

    /// The severity a `check` record names; `None` for a name FCS has no severity for.
    let severityOfToken (token: string) : FSharpDiagnosticSeverity option =
        match token with
        | "Error" -> Some FSharpDiagnosticSeverity.Error
        | "Warning" -> Some FSharpDiagnosticSeverity.Warning
        | "Info" -> Some FSharpDiagnosticSeverity.Info
        | "Hidden" -> Some FSharpDiagnosticSeverity.Hidden
        | _ -> None

/// What a file's check produced, without FCS objects: what a `check` record files and a
/// `Replayed` result carries.
type CheckOutputs =
    {
        Diagnostics: StoredDiagnostic list
        /// `CheckCache.fcsCheckSignature` of the check.
        FcsSignature: string
        /// `CacheInputs.usedSignaturesHash` of the check; None when it could not be described.
        UsedSignatures: string option
        /// `ApiSignature.ofResult`: None when the file has no signature of its own.
        ApiSignature: string option
    }

/// Whether a file was fully type-checked, only parsed (check aborted), or answered from a
/// filed `check` record (ADR-059 §17). Each case carries exactly the FCS objects it has: a
/// live check its parse and typed results, an aborted one its parse, a replay neither.
[<NoComparison>]
type FileCheckState =
    | FullCheck of parse: FSharpParseFileResults * check: FSharpCheckFileResults
    | ParseOnly of parse: FSharpParseFileResults
    /// The outputs of a check filed earlier for exactly these inputs. Carries NO FCS
    /// objects. A plugin never receives one
    /// in `Update` — the framework serves it from the plugin's cache or demands a real
    /// check (`PluginHostServices.DemandCheck`) — and code that needs the typed tree must
    /// match it and fail loudly (`FileCheckResult.requireTypedTree`), never assume.
    | Replayed of CheckOutputs

/// When a check read its inputs, and what it typed against (ADR-047).
type CheckedAgainst =
    {
        /// The check pipeline's read sequence, taken before the lookup read the file and
        /// its upstream: of two answers about one file, the one with the higher `ReadAt`
        /// read later. Monotonic per pipeline, so per session.
        ReadAt: int64
        /// The source fingerprint of everything before the file that the check typed
        /// against: the files before it in its project and the projects it references
        /// (`CheckCache.UpstreamFingerprints.ForSnapshot`: sources only, never a build
        /// output). `None` when the inputs moved while the check ran.
        Fingerprint: string option
    }

/// Result of type-checking a single file with the warm FSharpChecker.
[<NoComparison>]
type FileCheckResult =
    {
        /// Absolute path to the checked file.
        File: AbsFilePath
        /// Source text of the file at check time.
        Source: string
        /// FCS results: the parse and type check, the parse alone if the check was aborted,
        /// or a filed record's outputs.
        CheckResults: FileCheckState
        /// FSharpProjectOptions used when checking this file.
        ProjectOptions: FSharpProjectOptions
        /// Monotonic version counter — higher means newer.
        Version: int64
        /// The completed project-model generation this result was published against.
        /// `None` when no daemon discovery captured it (a bare pipeline check).
        ModelGeneration: int64 option
        /// The frame the file was checked under, when it was checked at a virtual root:
        /// paths inside `CheckResults` are then virtual, and this maps
        /// them to the worktree. `None`: they are the worktree's own.
        Frame: PathFrame.PathFrame option
        /// Each referenced assembly the check read from the repository's import store:
        /// its store path, and the worktree path it stands for. Empty when the check read
        /// every reference where it is.
        Placed: Map<string, string>
        /// When the answer read its inputs, and what it typed against (ADR-047). `None`
        /// when the producer did not say.
        Upstream: CheckedAgainst option
    }

/// A consumer asked a replayed check result (`FileCheckState.Replayed`) for FCS objects it
/// does not have. Thrown, never absorbed: a consumer that silently assumed a full check
/// would otherwise degrade to a wrong answer (ADR-059 §17).
type ReplayedResultException(consumer: string, file: string) =
    inherit
        System.InvalidOperationException(
            $"%s{consumer} asked a REPLAYED check result of %s{file} for FCS objects it does not carry; \
              it must demand a real check instead (ADR-059 §17)"
        )

    member _.Consumer = consumer
    member _.File = file

module FileCheckResult =
    /// `text` from `result`'s check (a diagnostic's message) as the worktree reads it:
    /// its virtual paths made real, and each store path of a placed reference replaced
    /// by the worktree path that reference was given as.
    let textToReal (result: FileCheckResult) (text: string) : string =
        result.Placed
        |> Map.fold
            (fun (rendered: string) stored original -> rendered.Replace(stored, original))
            (PathFrame.textFrom result.Frame text)

    /// FCS diagnostics rebuilt from what a `check` record kept: the same severity, number,
    /// range, subcategory and message, so every consumer of `FSharpDiagnostic` (the ledger,
    /// `FcsSuppression.blockingErrors`, the seal) reads a replay exactly as it read the check.
    let diagnosticsOfOutputs (outputs: CheckOutputs) : FSharp.Compiler.Diagnostics.FSharpDiagnostic[] =
        [| for d in outputs.Diagnostics ->
               let range =
                   FSharp.Compiler.Text.Range.mkRange
                       d.FileName
                       (FSharp.Compiler.Text.Position.mkPos d.StartLine d.StartColumn)
                       (FSharp.Compiler.Text.Position.mkPos d.EndLine d.EndColumn)

               FSharp.Compiler.Diagnostics.FSharpDiagnostic.Create(
                   d.Severity,
                   d.Message,
                   d.ErrorNumber,
                   range,
                   subcategory = d.Subcategory
               ) |]

    /// The diagnostics a check reported, live or replayed; None for a check that did not
    /// complete.
    let diagnostics (result: FileCheckResult) : FSharp.Compiler.Diagnostics.FSharpDiagnostic[] option =
        match result.CheckResults with
        | FullCheck(_, results) -> Some results.Diagnostics
        | Replayed outputs -> Some(diagnosticsOfOutputs outputs)
        | ParseOnly _ -> None

    /// The typed tree of a full check, for `consumer`; None for an aborted check. A
    /// replayed result has none, and asking for it is a defect in the caller, not a
    /// degraded answer: it throws `ReplayedResultException` naming the consumer.
    let requireTypedTree (consumer: string) (result: FileCheckResult) : FSharpCheckFileResults option =
        match result.CheckResults with
        | FullCheck(_, results) -> Some results
        | ParseOnly _ -> None
        | Replayed _ -> raise (ReplayedResultException(consumer, AbsFilePath.value result.File))

    /// The parse tree of a live check, full or aborted, for `consumer`. A replayed result has
    /// none, and asking for it throws `ReplayedResultException`, as `requireTypedTree` does.
    let requireParseResults (consumer: string) (result: FileCheckResult) : FSharpParseFileResults =
        match result.CheckResults with
        | FullCheck(parse, _)
        | ParseOnly parse -> parse
        | Replayed _ -> raise (ReplayedResultException(consumer, AbsFilePath.value result.File))

/// Result of checking all files in a project.
[<NoComparison>]
type ProjectCheckResult =
    {
        /// Project file path.
        Project: string
        /// Per-file check results keyed by absolute file path.
        FileResults: Map<string, FileCheckResult>
    }

/// The words a run that VERIFIED NOTHING is shown with. Pure DISPLAY: nothing reads
/// this text back to decide anything — the fact itself is `RunVerdict.NothingVerified`
/// on the verdict and `RunOutcome.VerifiedNothing` on the run record.
/// Before that it was a marked prefix on the summary that three surfaces parsed; a
/// case is what the compiler enforces at every fold, a prefix is what drifts.
module RunSummary =
    /// Leads the summary, so the fact survives truncation and so the reader meets it
    /// before any count. Upper-case because it is the headline, not a footnote.
    [<Literal>]
    let private NothingVerifiedPrefix = "NOTHING VERIFIED: "

    /// The summary line for a run that proved nothing. `detail` states what it did
    /// instead — e.g. "0 test project(s) ran, no test executed".
    let nothingVerified (detail: string) : string = NothingVerifiedPrefix + detail

/// The evidence every terminal status carries: what the run did and how long it
/// took. The representation is private and the `RunVerdict` module holds the only
/// constructors; both reject an empty summary, so no call site can build a
/// content-free `✓`.
///
/// A run can finish without failing and still prove nothing — no test project was
/// selected, so no test binary was invoked. The STATUS for that is `Completed`:
/// nothing FAILED, and reporting `Failed` would both claim a failure that did not
/// happen and turn `check`'s honest exit 3 ("NO VERDICT — NO TESTS RAN — nothing was
/// verified") into an exit 1 ("failures found"). But no surface may render it as a
/// bare `✓` either: a reader scanning plugin glyphs would see success for a run that
/// executed nothing. `NothingVerified` is that fact, as a value: the
/// host records it on the run as `RunOutcome.VerifiedNothing`, and every renderer
/// keys its glyph off the case rather than off the summary's words.
[<NoComparison>]
type RunVerdict =
    private
        { summary: string
          elapsed: System.TimeSpan
          nothingVerified: string option }

    /// Human-readable statement of what the run did — e.g.
    /// "6 passed, 0 failed in 6 projects". Rendered by `fshw status`/`check`
    /// and recorded as the run's history summary. Non-empty by construction.
    member this.Summary = this.summary

    /// The plugin's own measurement of the run's duration. Drives the run
    /// record's elapsed (the host derives startedAt from `at - Elapsed`), so a
    /// terminal that never went through `Running` still renders honest timing.
    /// `TimeSpan.Zero` is the conventional "no measurable work ran" value.
    member this.Elapsed = this.elapsed

    /// `Some detail` when the run EXECUTED NOTHING — the detail says what it did
    /// instead. `None` is a run whose summary is evidence of what it verified.
    member this.NothingVerified = this.nothingVerified

module RunVerdict =
    let private requireSummary (summary: string) =
        if System.String.IsNullOrWhiteSpace summary then
            invalidArg
                (nameof summary)
                "a RunVerdict summary must state what the run did — empty/whitespace is the content-free ✓ this type exists to kill"

    /// The verdict of a run that verified what its summary says. Throws on a
    /// null/empty/whitespace summary.
    let create (summary: string) (elapsed: System.TimeSpan) : RunVerdict =
        requireSummary summary

        { summary = summary
          elapsed = elapsed
          nothingVerified = None }

    /// The verdict of a run that VERIFIED NOTHING: no file compared, no test run, no
    /// project selected. `detail` states what it did instead and must be non-empty;
    /// the summary is `RunSummary.nothingVerified detail`, so the one sentence every
    /// surface shows is built here and nowhere else.
    let verifiedNothing (detail: string) (elapsed: System.TimeSpan) : RunVerdict =
        if System.String.IsNullOrWhiteSpace detail then
            invalidArg
                (nameof detail)
                "a verified-nothing verdict must say what the run did instead — an unexplained absence of evidence is not a verdict"

        { summary = RunSummary.nothingVerified detail
          elapsed = elapsed
          nothingVerified = Some detail }

/// Current status of a plugin or preprocessor.
[<NoComparison>]
type PluginStatus =
    /// Plugin is registered but hasn't processed any events yet.
    | Idle
    /// Plugin is currently processing.
    | Running of since: System.DateTime
    /// Plugin finished processing successfully, carrying the verdict it earned.
    | Completed of at: System.DateTime * verdict: RunVerdict
    /// Plugin encountered an error. `error` is the diagnosis; the verdict still
    /// carries the run's one-line summary and measured duration, so a failure
    /// can never record a fabricated zero-length run.
    | Failed of error: string * at: System.DateTime * verdict: RunVerdict

module PluginStatus =
    /// Completed at the current UTC instant, carrying the verdict.
    let completedNow (summary: string) (elapsed: System.TimeSpan) : PluginStatus =
        Completed(System.DateTime.UtcNow, RunVerdict.create summary elapsed)

    /// Completed at the current UTC instant, carrying a verdict that says the run
    /// VERIFIED NOTHING (`RunVerdict.verifiedNothing`). `Completed`, not `Failed`:
    /// nothing broke, and a failure would turn an honest "no verdict" into "failures
    /// found". The run record it produces carries `RunOutcome.VerifiedNothing`.
    let verifiedNothingNow (detail: string) (elapsed: System.TimeSpan) : PluginStatus =
        Completed(System.DateTime.UtcNow, RunVerdict.verifiedNothing detail elapsed)

    /// Failed at the current UTC instant. `error` is the full diagnosis;
    /// `summary` is the one-line human verdict recorded in run history.
    let failedNow (error: string) (summary: string) (elapsed: System.TimeSpan) : PluginStatus =
        Failed(error, System.DateTime.UtcNow, RunVerdict.create summary elapsed)

    let inline isTerminal status =
        match status with
        | Idle
        | Running _ -> false
        | Completed _
        | Failed _ -> true

    // Idle counts as quiescent for status-aggregation callers that query after
    // WaitForScan: Idle there means "not triggered by this scan", not "pending".
    let inline isQuiescent status =
        match status with
        | Running _ -> false
        | Idle
        | Completed _
        | Failed _ -> true

/// A named, timestamped unit of concurrent work within a plugin run.
type Subtask =
    { Key: string
      Label: string
      StartedAt: System.DateTime }

/// Outcome of a completed plugin run.
type RunOutcome =
    | CompletedRun
    | FailedRun of error: string
    | TimedOut of reason: string
    /// The run completed — nothing failed — having EXECUTED NOTHING: no test run, no
    /// file compared, no project selected. `detail` says what it did instead. Its
    /// status is `Completed` (so `check` keeps its honest exit 3, never an exit 1), and
    /// no surface may render it as a pass (made a case by
    | VerifiedNothing of detail: string

module RunOutcome =
    /// The outcome the host records for a `Completed` status: the verdict decides
    /// whether the run verified what it says or nothing at all. THE one mapping from
    /// verdict to run record, so the two cannot disagree.
    let ofCompletedVerdict (verdict: RunVerdict) : RunOutcome =
        match verdict.NothingVerified with
        | Some detail -> VerifiedNothing detail
        | None -> CompletedRun

/// Whether a run's activity log outgrew its byte share, so its OLDEST lines were
/// dropped to keep the daemon's memory bounded. Only `Trimmed` has a count, and it is
/// at least 1. Lines that merely scrolled out of the fixed-length tail are not counted:
/// the tail is a tail by design.
type ActivityTrim =
    | Untrimmed
    | Trimmed of droppedLines: int

/// Record of a single completed or failed plugin run.
type RunRecord =
    { StartedAt: System.DateTime
      Elapsed: System.TimeSpan
      Outcome: RunOutcome
      Summary: string option
      ActivityTail: string list
      ActivityTrim: ActivityTrim }


/// Why a launched test project produced no usable result, with what its host said about it.
[<RequireQualifiedAccess>]
type HostAbort =
    /// The host refused its command line (an invalid `--filter-*`, an unknown option) and
    /// ran no test. `error` is the host's own message. The same arguments are refused every
    /// time, so this is never a matter of load.
    | RefusedArguments of error: string
    /// The host ended without a usable result. `lastOutput` is the tail of what it wrote,
    /// empty when it wrote nothing.
    | Ended of reason: string * lastOutput: string
    /// fshw itself could not use the run (the launch never came alive, its coverage receipt
    /// could not be ingested): `reason` is fshw's, and the host's output says nothing of it.
    | NotUsable of reason: string

module HostAbort =
    /// What happened, on one line.
    let reason =
        function
        | HostAbort.RefusedArguments error -> $"test host refused its command line, so no test ran: %s{error}"
        | HostAbort.Ended(reason, _)
        | HostAbort.NotUsable reason -> reason

    /// `reason`, then the host's last output lines when it ended without a result.
    let describe (abort: HostAbort) : string =
        match abort with
        | HostAbort.Ended(reason, "") -> $"%s{reason}\nThe test host wrote no output."
        | HostAbort.Ended(reason, lastOutput) -> $"%s{reason}\nLast lines of the test host's output:\n%s{lastOutput}"
        | HostAbort.RefusedArguments _
        | HostAbort.NotUsable _ -> reason abort

/// Result of a single test project execution. The `wasFiltered` flag indicates
/// whether the run was reduced by impact analysis (true) or covered the full
/// project suite (false). Downstream coverage merging uses this to decide
/// baseline vs partial output paths.
/// `elapsed` is the wall-clock time the runner ran for. Captured even on
/// failure/timeout so adaptive bounds (e.g. timeout = 2 × last-success) and
/// timing display can use it. `TimeSpan.Zero` is the conventional "no data"
/// value (e.g. for cached results from prior versions that didn't carry it).
type TestResult =
    | TestsPassed of output: string * wasFiltered: bool * elapsed: System.TimeSpan
    | TestsFailed of output: string * wasFiltered: bool * elapsed: System.TimeSpan
    /// The runner exceeded its configured `timeoutSec` and was killed. Distinct
    /// from `TestsFailed` so consumers can react to "stuck" runs (e.g. flag the
    /// whole run TimedOut) without grepping the output for a magic prefix.
    | TestsTimedOut of output: string * after: System.TimeSpan * wasFiltered: bool * elapsed: System.TimeSpan
    /// The project's tests NEVER RAN because its apphost wasn't produced yet (a
    /// build-ordering race: `dotnet run --no-build` fired before the build
    /// settled). `verdict` is `NothingVerified` — a project that didn't run cannot
    /// count toward a green verdict — but it is not a real test failure either, so
    /// the verdict surfaces it as "waiting on build — tests did not run". `reason`
    /// documents why (e.g. "apphost not produced"). Carries no
    /// elapsed/wasFiltered — nothing executed — so it never lowers a coverage
    /// baseline.
    | TestsDeferred of reason: string
    /// The runner STARTED but aborted before producing a usable result: a
    /// non-zero exit with NO parseable report (the test host crashed or was
    /// killed during shutdown — e.g. the Microsoft.Testing.Platform exit-7
    /// shutdown flake — before flushing its CTRF report). `verdict` is
    /// `NothingVerified` (nothing was verified) but no test was shown to fail
    /// either, so it surfaces as "errored — re-run". Carries no
    /// elapsed/wasFiltered so it never lowers a coverage baseline, and it is
    /// UNCACHEABLE by construction (the cacheKey gate admits only `Verified`
    /// and zero-match results), so a transient abort is never replayed as a
    /// stale verdict. `abort` documents what aborted and what the host said.
    | TestsErrored of abort: HostAbort
    /// The runner RAN, discovered the project's tests, and the active filter matched
    /// NONE of them — Microsoft.Testing.Platform's exit 8 / "Zero tests ran". Nothing
    /// executed, so nothing was verified.
    ///
    /// A case rather than a magic output-string prefix, so folds tell it apart
    /// structurally rather than by string comparison.
    ///
    /// Its `verdict` is `NothingVerified`, alongside Deferred and Errored: this project
    /// proved nothing. That is NOT the same as saying it failed — per PROJECT, a filter
    /// matching nothing is not that project's fault, and an impact selection naming no
    /// class in the Integration project must not turn that project red. The two
    /// statements are different questions with different answers, which is exactly why
    /// there is no single boolean here that answers both.
    | TestsNoMatch of output: string * elapsed: System.TimeSpan

/// What a single project's result ESTABLISHES — the closed set of three answers a
/// fold over `TestResult` can need.
///
/// Exists because one boolean could not honestly answer both questions folds ask:
/// "did this project verify its tests green?" and "is this project a failure to
/// report?". A zero match answers NO to both, and the predicate that used to serve
/// both (`TestResult.isPassed`) had to pick one — it said TRUE, so
/// `Map.forall isPassed` over a run where every project executed nothing
/// type-checked, was total, and folded to a green. Four aggregators had to remember
/// to re-derive the missing fact; two forgot, and a fifth was found later
///
/// A DU rather than a bool, so the compiler ENUMERATES the decision at every fold
/// instead of leaving `NothingVerified` to be silently swept into whichever side the
/// author had in mind. Adding a `TestResult` case breaks `TestResult.verdict`, and
/// adding a `ProjectVerdict` case breaks every fold — which is the list this DU
/// buys.
type ProjectVerdict =
    /// The runner executed AT LEAST ONE test and every one passed. The ONLY case
    /// that discharges anything: a cacheable green, a symbol's test debt, a green run
    /// verdict. If you are writing a fold that lets something through, this is the
    /// case you want and the other two are not it.
    | Verified
    /// The runner executed tests and at least one failed, or was killed at its
    /// timeout. The only case that is this project's OWN fault, and the only one a
    /// "which projects failed?" report should list.
    | Refuted
    /// NOTHING was verified: the filter matched no test (`TestsNoMatch`), the apphost
    /// was never built (`TestsDeferred`), or the host aborted before writing a report
    /// (`TestsErrored`). Neither a pass nor a failure — the case whose absence from
    /// the boolean was the defect.
    | NothingVerified

module TestResult =
    /// The magic output prefix a zero-match result used to be encoded with, before
    /// `TestsNoMatch` existed.
    ///
    /// Retained ONLY because entries already written to `.fshw`'s task cache carry it,
    /// stored as `"passed"`: reading one back as a plain `TestsPassed` would replay a
    /// run that executed nothing as a genuine green. `FileTaskCache` reconstructs the
    /// case from this prefix on read. Nothing constructs it any more — delete once no
    /// cache in the wild can predate the change.
    [<Literal>]
    let LegacyZeroMatchMarker = "[fshw:no-tests-matched] "

    let output =
        function
        | TestsPassed(o, _, _)
        | TestsFailed(o, _, _)
        | TestsTimedOut(o, _, _, _) -> o
        | TestsNoMatch(o, _) -> o
        | TestsDeferred reason -> reason
        | TestsErrored abort -> HostAbort.describe abort

    let wasFiltered =
        function
        | TestsPassed(_, w, _)
        | TestsFailed(_, w, _)
        | TestsTimedOut(_, _, w, _) -> w
        // A deferred or errored project produced no usable run; treat it as
        // filtered so `ranFullSuite` can't class the run as a full suite that
        // would lower a coverage baseline.
        | TestsDeferred _
        | TestsErrored _ -> true
        // A zero match arises ONLY under a filter, and reporting it as filtered is
        // the safe direction: `ranFullSuite` must never class a run that executed
        // nothing as a full suite entitled to overwrite a coverage baseline.
        | TestsNoMatch _ -> true

    let elapsed =
        function
        | TestsPassed(_, _, e)
        | TestsFailed(_, _, e)
        | TestsTimedOut(_, _, _, e) -> e
        // The runner really did start and discover this project's tests, so unlike
        // the two cases below there IS a genuine wall-clock duration to report.
        | TestsNoMatch(_, e) -> e
        // Nothing usable ran, so there's no wall-clock duration to report.
        | TestsDeferred _
        | TestsErrored _ -> System.TimeSpan.Zero

    /// THE per-project derivation. Every fold over a `TestResult` routes here, so
    /// there is exactly one place in the tree where these six cases are told apart.
    ///
    /// Deliberately exhaustive, with NO wildcard: a wildcard would silently assign the
    /// next `TestResult` case to whichever arm it fell into, where writing every case
    /// out makes it a compile error here instead.
    ///
    /// There is deliberately no `isPassed` any more. It returned TRUE for
    /// `TestsNoMatch`, which made "we ran nothing" a sub-case of "we passed" at every
    /// fold that reached for it. If you want a bool, `verifiedGreen`
    /// below is the only one offered, and its name says which of the two questions it
    /// answers.
    let verdict =
        function
        | TestsPassed _ -> Verified
        | TestsFailed _
        | TestsTimedOut _ -> Refuted
        // A project that matched nothing (NoMatch), never ran (Deferred), or aborted
        // before producing evidence (Errored) verified NOTHING. None of the three may
        // count toward a green — otherwise a mis-aimed filter, a build-ordering race
        // or a host crash produces a silent false-green CI verdict — and none of the
        // three is a test failure to report either.
        | TestsNoMatch _
        | TestsDeferred _
        | TestsErrored _ -> NothingVerified

    /// Did this project EXECUTE tests and find them all green? The one bool offered
    /// over `verdict`, and the safe direction by construction: it is TRUE only for
    /// `Verified`, so a fold that reaches for it can never let a project that ran
    /// nothing through.
    ///
    /// It is NOT the negation of "failed". `not (verifiedGreen r)` is true for a
    /// zero-match project as well as a red one — which is correct for a gate
    /// (nothing was proved) and wrong for a failure REPORT (nothing failed). A report
    /// must match on `Refuted` rather than negate this.
    let verifiedGreen (r: TestResult) : bool = verdict r = Verified

    /// True for the `TestsNoMatch` case: the project's runner ran and its filter
    /// matched no test. Distinct from the other two `NothingVerified` cases, which
    /// is why it survives `verdict` as its own question: a zero match is a mis-aimed
    /// FILTER (diagnosable, and not this project's fault), where Deferred/Errored are
    /// this project failing to produce a result it owed.
    let isNoMatch =
        function
        | TestsNoMatch _ -> true
        | TestsPassed _
        | TestsFailed _
        | TestsTimedOut _
        | TestsDeferred _
        | TestsErrored _ -> false

    /// Did this project actually EXECUTE at least one test?
    ///
    /// The per-project half of "was anything verified". Broader than `verifiedGreen`
    /// in exactly one direction: a project whose tests ran and FAILED executed
    /// plenty, and a run that produced a red has still proved something.
    ///
    /// Derived from `verdict` rather than re-matching the cases, so the two can never
    /// disagree about which results count as having run.
    let executedTests (r: TestResult) : bool =
        match verdict r with
        | Verified
        | Refuted -> true
        // Nothing ran: no match under the filter, apphost never built, host aborted
        // before producing a verdict.
        | NothingVerified -> false

    let isTimedOut =
        function
        | TestsTimedOut _ -> true
        | _ -> false

    /// True for the `TestsDeferred` case: the project's tests didn't run
    /// (apphost not produced). Distinct from a real failure so the verdict can
    /// surface an honest "waiting on build" diagnostic rather than claiming a test
    /// broke.
    let isDeferred =
        function
        | TestsDeferred _ -> true
        | _ -> false

    /// True for the `TestsErrored` case: the runner aborted before producing a
    /// usable result (non-zero exit + no parseable report). Distinct from a real
    /// failure (no test was shown to fail) and from a pass (nothing verified) so
    /// the verdict surfaces an honest "errored — re-run" diagnostic.
    let isErrored =
        function
        | TestsErrored _ -> true
        | _ -> false

    /// Did this run EXECUTE anything? The run-level half of `executedTests`.
    /// `RunVerification.ofResults` is the answer callers should reach for; this is
    /// its building block, and is here for the rare caller that only needs the yes/no.
    let executedAnything (results: Map<string, TestResult>) : bool =
        results |> Map.exists (fun _ r -> executedTests r)

    /// True iff no project was reduced by impact analysis. Says NOTHING about
    /// whether anything ran, which is why it is not the scope answer on its own —
    /// `Map.forall` is vacuously true for an empty map. `RunVerification.ofResults`
    /// is the total answer; this is the conjunct it uses once everything else has
    /// been ruled out.
    let noneFiltered (results: Map<string, TestResult>) : bool =
        results |> Map.forall (fun _ r -> not (wasFiltered r))

/// Aggregate test results snapshot. Used as a plain value type by TestPrune's
/// internals and afterRun hooks — NOT dispatched as an event. Subscribers
/// consume `TestRunCompleted` (which wraps the final Results plus Outcome).
type TestResults =
    { Results: Map<string, TestResult>
      Elapsed: System.TimeSpan }

/// How much of the suite a run that DID execute covered.
///
/// Only reachable from `RunVerification.Ran`, which is the point: asking about scope
/// requires first establishing that something ran. A free-standing `RanFullSuite:
/// bool` had no honest value for a run that executed nothing.
type RunScope =
    /// At least one project was reduced by impact analysis. Un-run files cannot be
    /// told apart from genuine zeros, so a shortfall must not gate on this.
    | Partial
    /// Every project executed, none impact-filtered — the entire suite ran. The only
    /// state that may lower a coverage baseline or tighten a ratchet.
    | FullSuite

/// What a run actually VERIFIED — the run-level answer to "did this prove anything?".
///
/// Lives here, in core, rather than inside TestPrune, because BOTH ends of the wire
/// need it: TestPrune produces the token and the CLI consumes it. With the type on
/// only one side the other hand-wrote the string literals, so a rename on the producer
/// was silent on the consumer, whose `else` branch mapped every unrecognized token to
/// `Tests passed`, exit 0. The token is parsed, never compared.
type RunVerification =
    /// No project was selected — nothing was invoked.
    | NoProjectsSelected
    /// Projects ran; every one matched zero tests under the active filter.
    | AllZeroMatch of projectCount: int
    /// Projects reported, but not one executed a test — every result was deferred,
    /// errored, or a zero match mixed among them.
    | NothingExecuted
    /// At least one project executed at least one test. Carries how much of the
    /// suite it covered — the only place scope is representable.
    | Ran of scope: RunScope

[<RequireQualifiedAccess>]
module RunVerification =

    /// Stable wire token. The ONLY place these strings are written.
    ///
    /// `Ran` serialises per scope rather than as a bare "ran" plus a second field,
    /// so a reader cannot obtain a scope without having read that the run ran.
    let token (c: RunVerification) : string =
        match c with
        | NoProjectsSelected -> "no-projects-selected"
        | AllZeroMatch _ -> "all-zero-match"
        | NothingExecuted -> "nothing-executed"
        | Ran Partial -> "ran-partial"
        | Ran FullSuite -> "ran-full-suite"

    /// Read a token off the wire. `None` means "this build cannot interpret it" —
    /// which a caller must treat as NO VERDICT, never as a pass. Deliberately not a
    /// total function with a default: a default here is precisely how an unknown
    /// reading becomes a green one.
    ///
    /// The bare "ran" of the older wire format is deliberately NOT accepted: it
    /// asserted that tests executed while saying nothing about scope. Refusing it
    /// costs one no-verdict on a daemon/CLI version skew, which fails closed.
    let tryParse (s: string) : RunVerification option =
        match s with
        | "no-projects-selected" -> Some NoProjectsSelected
        // The count is carried separately on the wire; the parsed case exists to say
        // WHICH shape this is, and callers that need the number read it alongside.
        | "all-zero-match" -> Some(AllZeroMatch 0)
        | "nothing-executed" -> Some NothingExecuted
        | "ran-partial" -> Some(Ran Partial)
        | "ran-full-suite" -> Some(Ran FullSuite)
        | _ -> None

    /// True when the run verified NOTHING — the property every gate cares about.
    let verifiedNothing (c: RunVerification) : bool =
        match c with
        | NoProjectsSelected
        | AllZeroMatch _
        | NothingExecuted -> true
        | Ran _ -> false

    /// The scope a run established, if it established one. `None` is not "partial":
    /// it is "this run proved nothing about breadth", and a caller that needs to act
    /// must decide what to do with that rather than receive a fabricated boolean.
    let scope (c: RunVerification) : RunScope option =
        match c with
        | Ran s -> Some s
        | NoProjectsSelected
        | AllZeroMatch _
        | NothingExecuted -> None

    /// True only for a run that executed AND covered the whole suite. The single
    /// question the coverage ratchet and the baseline refresh are asking.
    let ranFullSuite (c: RunVerification) : bool = scope c = Some FullSuite

    /// The verification a per-project result map establishes. TOTAL, and the ONLY
    /// derivation in the tree — TestPrune, the plugins and the cache all route here,
    /// so there is one place where these five cases are told apart.
    ///
    /// Order matters and is the honest one: emptiness first (nothing was invoked),
    /// then all-zero-match (projects ran and discovered tests, the filter matched
    /// none — diagnosable, so it keeps its count), then nothing-executed (they
    /// reported but not one ran a test), and only then may scope be asked at all.
    let ofResults (results: Map<string, TestResult>) : RunVerification =
        if results.IsEmpty then
            NoProjectsSelected
        elif results |> Map.forall (fun _ r -> TestResult.isNoMatch r) then
            AllZeroMatch results.Count
        elif not (TestResult.executedAnything results) then
            NothingExecuted
        elif TestResult.noneFiltered results then
            Ran FullSuite
        else
            Ran Partial

/// Outcome of a complete test run.
type TestRunOutcome =
    /// Run executed to natural completion (inspect Results for per-project pass/fail).
    | Normal
    /// Run was cut short (cancelled, timed out, crashed). Results may be incomplete.
    | Aborted of reason: string

/// Where a test run a subscriber is told of comes from.
[<RequireQualifiedAccess>]
type TestRunOrigin =
    /// The plugin that owns the tests launched it, and whatever it wrote is in the
    /// directory of its own run id.
    | Launched
    /// The task cache answered with an earlier run, so nothing ran now. The replay is
    /// announced under a run id of its own, which no directory has: what the run wrote is in
    /// the directory of `runId`, the run that is repeated.
    | ReplayOf of runId: System.Guid

/// Emitted once at the start of every test run. Gives subscribers a clear
/// lifecycle boundary to reset run-scoped state (e.g. idempotency sentinels).
type TestRunStarted =
    {
        RunId: System.Guid
        /// When the tests were launched: for a replay, when the run it repeats was.
        StartedAt: System.DateTime
        Origin: TestRunOrigin
    }

/// Emitted each time a group of tests completes within a run. Pure delta —
/// carries only projects whose execution just finished. Subscribers that need
/// cumulative run-wide state fold deltas locally, keyed by RunId.
type TestProgress =
    { RunId: System.Guid
      NewResults: Map<string, TestResult> }

/// Emitted once at the end of every run (including aborts). Canonical summary
/// for subscribers that don't want to listen to TestProgress. Also the only
/// event emitted on cache-replay — cached runs skip the per-group progress
/// stream and go straight from TestRunStarted to TestRunCompleted.
type TestRunCompleted =
    {
        RunId: System.Guid
        TotalElapsed: System.TimeSpan
        Outcome: TestRunOutcome
        /// Final cumulative state. Equivalent to the fold of every TestProgress
        /// for this RunId; materialized here so late subscribers can skip
        /// progress events entirely.
        Results: Map<string, TestResult>
        /// What this run VERIFIED, and — only if it verified something — how much of
        /// the suite it covered.
        ///
        /// Gate baseline refreshes and ratchet tightening on `Ran FullSuite` — via
        /// `RunVerification.ranFullSuite` — never on "not Partial".
        Verification: RunVerification
    }

/// One thing a passing run still has to verify before a green can stand on it.
[<RequireQualifiedAccess>]
type OpenObligation =
    /// A changed symbol, and the test projects that cover it.
    | Symbol of name: string * coveredBy: Set<string>
    /// A changed file that runtime coverage says `project` executes.
    | Runtime of file: string * project: string
    /// A file whose symbols could not be read, so its tests cannot be selected.
    | UnanalyzableFile of file: string
    /// A test, or a whole project, that is red and has not passed since.
    | Failure of test: string * project: string
    /// A project whose runtime coverage could not be stored.
    | CoverageNotIngested of project: string * reason: string
    /// A record of what is owed that could not be trusted.
    | Recovery of cause: string

module OpenObligation =
    /// How many obligations of one kind a refusal names.
    [<Literal>]
    let private Named = 3

    let private kindOf (obligation: OpenObligation) =
        match obligation with
        | OpenObligation.Symbol _ -> "symbols"
        | OpenObligation.Runtime _ -> "runtime"
        | OpenObligation.UnanalyzableFile _ -> "unanalyzable files"
        | OpenObligation.Failure _ -> "failures"
        | OpenObligation.CoverageNotIngested _ -> "coverage not ingested"
        | OpenObligation.Recovery _ -> "recovery"

    let private name (obligation: OpenObligation) =
        match obligation with
        | OpenObligation.Symbol(symbol, projects) when projects.IsEmpty -> $"%s{symbol} (no covering project indexed)"
        | OpenObligation.Symbol(symbol, projects) ->
            let coveredBy = String.concat ", " projects
            $"%s{symbol} (%s{coveredBy})"
        | OpenObligation.Runtime(file, project) -> $"%s{file} (%s{project})"
        | OpenObligation.UnanalyzableFile file -> file
        | OpenObligation.Failure(test, project) -> $"%s{test} (%s{project})"
        | OpenObligation.CoverageNotIngested(project, reason) -> $"%s{project}: %s{reason}"
        | OpenObligation.Recovery cause -> cause

    /// The refusal `obligations` amount to: how many of each kind, naming the first few.
    /// `None` when nothing is open.
    let refusal (obligations: OpenObligation list) : string option =
        match obligations with
        | [] -> None
        | _ ->
            let kinds =
                obligations
                |> List.groupBy kindOf
                |> List.map (fun (kind, open') ->
                    $"%s{kind} %s{StringHelpers.describeManyWith Named (List.map name open')}")
                |> String.concat "; "

            Some $"%d{obligations.Length} verification obligation(s) remain pending: %s{kinds}"

/// What a completed test run earned for one project model: the run, the projects it
/// verified in full (itself or through a same-model baseline), and every reason it cannot
/// support a green. Only an owner's result fold constructs one.
type EarnedEvidence =
    private
        {
            Completion: TestRunCompleted
            ModelGeneration: int64
            ExpectedProjects: Set<string>
            WholeProjectCoverage: Set<string>
            /// Every reason other than `Open` the run cannot support a green.
            Refusals: string list
            /// What was still owed when this evidence was last graded.
            Open: OpenObligation list
            /// Each expected project's `.fsproj` and compile-input identity under the model
            /// this was earned under (`ProjectModel.ProjectInputs`), keyed by project name.
            /// `None` when any expected project's identity was not known: then this vouches
            /// for its own model only.
            Inputs: Map<string, string * string> option
        }

    member this.RunId = this.Completion.RunId
    /// What each project of the run that earned this found, by project name.
    member this.Results = this.Completion.Results
    member this.Generation = this.ModelGeneration

    member this.FailureReasons =
        Option.toList (OpenObligation.refusal this.Open) @ this.Refusals

module internal EarnedEvidence =
    /// Is `project`'s entry in `inputs` (its `.fsproj` and identity) the identity
    /// `current` holds for that `.fsproj`?
    let private unchangedIn (current: Map<string, string>) (inputs: Map<string, string * string>) (project: string) =
        match Map.tryFind project inputs with
        | Some(fsproj, identity) -> Map.tryFind fsproj current = Some identity
        | None -> false

    /// The projects `evidence` covered in full that it still vouches for under the model at
    /// `currentGeneration`: all of them under the model it was earned under; under a later
    /// one, those whose compile inputs are unchanged between the two (`currentInputs`, by
    /// `.fsproj`). A project whose inputs moved, or whose identity is not known on either
    /// side, is not covered.
    let carriedCoverage
        (currentGeneration: int64 option)
        (currentInputs: Map<string, string> option)
        (evidence: EarnedEvidence option)
        : Set<string> =
        match evidence, currentGeneration with
        | Some earned, Some current when earned.ModelGeneration = current -> earned.WholeProjectCoverage
        | Some earned, Some _ ->
            match earned.Inputs, currentInputs with
            | Some inputs, Some now -> earned.WholeProjectCoverage |> Set.filter (unchangedIn now inputs)
            | _ -> Set.empty
        | _ -> Set.empty

    /// Each project `evidence` covered in full whose compile-input identity under the model
    /// it was earned under is known: its `.fsproj` and identity, by project name. What a
    /// record of the evidence must keep for `restored` to recognise it in another daemon.
    let wholeProjectInputs (evidence: EarnedEvidence) : Map<string, string * string> =
        match evidence.Inputs with
        | Some inputs ->
            inputs
            |> Map.filter (fun project _ -> Set.contains project evidence.WholeProjectCoverage)
        | None -> Map.empty

    /// Whole-project coverage recorded by an earlier daemon (`wholeProjectInputs`), as
    /// evidence that vouches for a project only while its compile inputs are the ones
    /// recorded (`carriedCoverage`). It belongs to no model this daemon publishes, so it
    /// never matches a generation; and it refuses, so it cannot support a green on its own:
    /// a run of this daemon must still earn that. `None` when nothing was recorded.
    let restored (inputs: Map<string, string * string>) : EarnedEvidence option =
        if Map.isEmpty inputs then
            None
        else
            let projects = inputs |> Map.keys |> Set.ofSeq

            Some
                { Completion =
                    { RunId = System.Guid.Empty
                      TotalElapsed = System.TimeSpan.Zero
                      Outcome = Normal
                      Results = Map.empty
                      Verification = NoProjectsSelected }
                  ModelGeneration = System.Int64.MinValue
                  ExpectedProjects = projects
                  WholeProjectCoverage = projects
                  Refusals = [ "recorded by an earlier daemon: it vouches for whole-project coverage, not for a green" ]
                  Open = []
                  Inputs = Some inputs }

    /// `evidence` as evidence about the model at `generation`: itself under the model it
    /// was earned under, and — re-stamped, every refusal kept — under a later model in
    /// which every project it expected compiles from the same inputs. `None` when any of
    /// them changed, or the identities that would show they did not are unknown.
    let forModel (generation: int64) (currentInputs: Map<string, string> option) (evidence: EarnedEvidence) =
        if evidence.ModelGeneration = generation then
            Some evidence
        else
            match evidence.Inputs, currentInputs with
            | Some inputs, Some now when
                not evidence.ExpectedProjects.IsEmpty
                && evidence.ExpectedProjects |> Set.forall (unchangedIn now inputs)
                ->
                Some
                    { evidence with
                        ModelGeneration = generation }
            | _ -> None

    /// A launch with no model, one selected under a replaced model, or a completion that
    /// belongs to a different launch earns nothing. Everything else is evidence of what
    /// ran, carrying every reason it cannot support a green.
    let fromCompletion
        (launchRunId: System.Guid)
        (launchModelGeneration: int64 option)
        (currentModelGeneration: int64 option)
        (currentInputs: Map<string, string> option)
        // Each project the model names, with its `.fsproj`: what its identity is looked up
        // by. A project absent here is never recorded as covered.
        (projectFiles: Map<string, string>)
        (expectedProjects: Set<string>)
        (openObligations: OpenObligation list)
        (baseline: EarnedEvidence option)
        (completed: TestRunCompleted)
        : EarnedEvidence option =
        match launchModelGeneration, currentModelGeneration with
        | Some launched, Some current when
            launched = current
            && launchRunId <> System.Guid.Empty
            && launchRunId = completed.RunId
            ->
            let baselineProjects = carriedCoverage currentModelGeneration currentInputs baseline

            // Only a project that PASSED unfiltered ran every test. A red one is never
            // covered (AUTOMATION-1581): a host that ends early, as xUnit v3 does under
            // `--stop-on-fail on`, reports only the tests it reached.
            let ranWhole =
                completed.Results
                |> Map.toSeq
                |> Seq.choose (fun (project, result) ->
                    match completed.Outcome, result with
                    | Normal, TestsPassed(_, false, _) -> Some project
                    | _ -> None)
                |> Set.ofSeq

            // A project the model does not name (a configured test project outside the
            // discovery roots, AUTOMATION-1617) vouches for THIS completion when it ran
            // whole, but is never recorded as covered: nothing identifies its inputs and
            // nothing re-selects it, so carrying it would hide every later edit to it. It
            // is owed a whole run on every launch instead (`wholeProjectGap`).
            //
            // Judged only against a model that names projects at all: one that names none
            // tells no project apart from another, and the tree hash already names a
            // configured project it cannot locate.
            let modelled (project: string) =
                projectFiles.IsEmpty || projectFiles.ContainsKey project

            let wholeProjectCoverage =
                Set.union ranWhole baselineProjects |> Set.filter modelled

            let vouchedHere = Set.union ranWhole wholeProjectCoverage

            let refusals =
                [ match completed.Outcome with
                  | Normal -> ()
                  | Aborted reason -> yield $"run aborted: %s{reason}"

                  if expectedProjects.IsEmpty then
                      yield "no project obligations were selected"

                  for project in expectedProjects do
                      match Map.tryFind project completed.Results with
                      | None when Set.contains project baselineProjects -> ()
                      | None -> yield $"%s{project}: no result or baseline for an admitted obligation"
                      | Some result ->
                          match TestResult.verdict result with
                          | Verified when Set.contains project vouchedHere -> ()
                          | Verified -> yield $"%s{project}: filtered execution without a whole-project baseline"
                          | Refuted -> yield $"%s{project}: tests failed or timed out"
                          | NothingVerified when TestResult.isNoMatch result && Set.contains project baselineProjects ->
                              ()
                          | NothingVerified -> yield $"%s{project}: no tests verified"

                  // A passing selected project cannot hide an errored or failing sibling.
                  for KeyValue(project, result) in completed.Results do
                      match result with
                      | TestsDeferred reason -> yield $"%s{project}: %s{reason}"
                      | TestsErrored abort -> yield $"%s{project}: %s{HostAbort.reason abort}"
                      | TestsFailed _
                      | TestsTimedOut _ when not (Set.contains project expectedProjects) ->
                          yield $"%s{project}: tests failed or timed out"
                      | _ -> ()

                  if not (TestResult.executedAnything completed.Results) then
                      yield "the completion executed no tests" ]

            let inputs =
                currentInputs
                |> Option.bind (fun now ->
                    let known =
                        expectedProjects
                        |> Set.toList
                        |> List.choose (fun project ->
                            Map.tryFind project projectFiles
                            |> Option.bind (fun fsproj ->
                                Map.tryFind fsproj now
                                |> Option.map (fun identity -> project, (fsproj, identity))))

                    if known.Length = Set.count expectedProjects then
                        Some(Map.ofList known)
                    else
                        None)

            Some
                { Completion = completed
                  ModelGeneration = current
                  ExpectedProjects = expectedProjects
                  WholeProjectCoverage = wholeProjectCoverage
                  Refusals = List.distinct refusals
                  Open = openObligations
                  Inputs = inputs }
        | _ -> None

    /// The runnable projects `evidence` does not cover with a whole-project run under the
    /// current model: a filtered result for any of them, or no result at all, is a refusal
    /// in the evidence the next completion earns. A launch that runs these in full can earn
    /// a receipt that supports a green; one that filters or skips them cannot, however
    /// often it is repeated.
    ///
    /// Empty when there is no current model, since no completion earns evidence then.
    let wholeProjectGap
        (currentModelGeneration: int64 option)
        (currentInputs: Map<string, string> option)
        (runnable: Set<string>)
        (evidence: EarnedEvidence option)
        : Set<string> =
        match currentModelGeneration with
        | None -> Set.empty
        | Some _ -> Set.difference runnable (carriedCoverage currentModelGeneration currentInputs evidence)

    /// The evidence `runId` earned, while it belongs to the current model: what a run that
    /// leaves an earlier run's receipt standing keeps, so the receipt and the evidence
    /// the verdict looks it up by name the same run.
    let retainedForRun
        (currentModelGeneration: int64 option)
        (currentInputs: Map<string, string> option)
        (runId: System.Guid)
        (previous: EarnedEvidence option)
        =
        match previous, currentModelGeneration with
        | Some evidence, Some current when evidence.RunId = runId -> forModel current currentInputs evidence
        | _ -> None

    /// `evidence`, graded against what is owed now in place of what was owed before.
    let withOpen (obligations: OpenObligation list) (evidence: EarnedEvidence) : EarnedEvidence =
        { evidence with Open = obligations }

    /// `evidence`, refusing for `reasons` as well.
    let withRefusals (reasons: string list) (evidence: EarnedEvidence) : EarnedEvidence =
        { evidence with
            Refusals = List.distinct (evidence.Refusals @ reasons) }

    /// A completion that selected nothing because everything was already verified keeps the
    /// evidence it was verified by, provided that evidence belongs to the current model.
    let retainedForZeroSelection
        (currentModelGeneration: int64 option)
        (currentInputs: Map<string, string> option)
        (previous: EarnedEvidence option)
        =
        match previous, currentModelGeneration with
        | Some evidence, Some current -> forModel current currentInputs evidence
        | _ -> None

/// Checkable files of a model that a cohort did not re-check, because nothing that
/// decides their results changed since the model named here: their project's compiler
/// options are identical across the re-discovery and no change in the cohort reached them.
/// Their results under that model stand for this one.
type RetainedResults =
    {
        /// The completed model generation the files' standing results were produced under.
        FromModelGeneration: int64
        Files: Set<AbsFilePath>
    }

/// One file's completed analysis, kept as evidence without its compiler trees.
type AnalysisFileEvidence =
    private
        { File: AbsFilePath
          ModelGeneration: int64 option
          Refusals: string list }

module internal AnalysisFileEvidence =
    /// A result plus what the analysis of it concluded. Compiler errors and a failed
    /// symbol analysis are refusals; warnings are not, and neither is an error that
    /// `suppressedCodes` names (`FcsSuppression.blockingErrors`).
    let fromResult (suppressedCodes: Set<int>) (result: FileCheckResult) (symbolAnalysis: Result<unit, string>) =
        let refusals =
            // Live or replayed (ADR-059 §17): the same blocking errors either way.
            [ match FileCheckResult.diagnostics result with
              | None -> yield "type checking did not complete"
              | Some diagnostics ->
                  for diagnostic in FcsSuppression.blockingErrors suppressedCodes diagnostics do
                      yield diagnostic.Message

              match symbolAnalysis with
              | Ok() -> ()
              | Error reason -> yield reason ]

        { File = result.File
          ModelGeneration = result.ModelGeneration
          Refusals = List.distinct refusals }

    /// The outcomes produced under `modelGeneration`. Retiring a replaced model's analysis
    /// keeps these: a replayed `FileChecked` records its outcome for the current model
    /// without passing through the fold that retires, so the current model's outcomes can
    /// already be present when the retirement runs, and nothing re-analyses them after it.
    let forModel
        (modelGeneration: int64 option)
        (outcomes: Map<AbsFilePath, AnalysisFileEvidence>)
        : Map<AbsFilePath, AnalysisFileEvidence> =
        match modelGeneration with
        | Some _ ->
            outcomes
            |> Map.filter (fun _ outcome -> outcome.ModelGeneration = modelGeneration)
        | None -> Map.empty

    /// The outcomes a seal carries into its own model: every retained file whose outcome
    /// was produced under the model the seal names as unchanged is re-stamped with the
    /// seal's model. An outcome from any other model is left as it is, and stays a refusal.
    let carryInto
        (modelGeneration: int64)
        (retained: RetainedResults)
        (outcomes: Map<AbsFilePath, AnalysisFileEvidence>)
        : Map<AbsFilePath, AnalysisFileEvidence> =
        outcomes
        |> Map.map (fun file outcome ->
            if
                Set.contains file retained.Files
                && outcome.ModelGeneration = Some retained.FromModelGeneration
            then
                { outcome with
                    ModelGeneration = Some modelGeneration }
            else
                outcome)

/// What a cohort seal earned for one model: the checkable files of that model, and every
/// reason the analysis cannot support a green. It makes no test claim: an analysis-only
/// daemon publishes it as its receipt, and a daemon that runs tests refuses through it.
type AnalysisEvidence =
    private
        { ModelGeneration: int64
          Files: Set<AbsFilePath>
          Refusals: string list }

    member this.Generation = this.ModelGeneration
    member this.CheckedFiles = this.Files
    member this.FailureReasons = this.Refusals

module internal AnalysisEvidence =
    /// What a cohort seal earned: the expected files are the model's checkable membership,
    /// never the subset that happened to be observed, so a file with no completed analysis
    /// is a refusal, not an absence. Minted whether or not tests are configured: an
    /// analysis-only daemon publishes it as its receipt, and a daemon that runs tests
    /// grades its test evidence through it (`refuseThrough`). `None` when no model was
    /// captured.
    let fromCompleted
        (modelGeneration: int64 option)
        (expectedFiles: Set<AbsFilePath>)
        (outcomes: Map<AbsFilePath, AnalysisFileEvidence>)
        : AnalysisEvidence option =
        match modelGeneration with
        | Some generation when generation >= 0L ->
            let refusals =
                [ for file in expectedFiles do
                      match Map.tryFind file outcomes with
                      | Some outcome when outcome.File = file && outcome.ModelGeneration = Some generation ->
                          for reason in outcome.Refusals do
                              yield $"%s{AbsFilePath.value file}: %s{reason}"
                      | Some _
                      | None -> yield $"%s{AbsFilePath.value file}: no completed analysis for the current model" ]

            Some
                { ModelGeneration = generation
                  Files = expectedFiles
                  Refusals = refusals }
        | Some _
        | None -> None

    /// `evidence`, refusing as well for every reason `seal` refuses. A test run is
    /// selected from the symbols the scan analysed, so a checkable file the scan left
    /// without a completed analysis is one the run cannot vouch for, however clean the
    /// run itself was. Applied when the seal is about the model the evidence was earned
    /// under or a later one, which evidence carried forward is graded under. A seal about
    /// an older model than the evidence says nothing about the tree the run selected from.
    let refuseThrough (seal: AnalysisEvidence option) (evidence: EarnedEvidence) : EarnedEvidence =
        match seal with
        | Some seal when seal.ModelGeneration >= evidence.Generation && not seal.Refusals.IsEmpty ->
            EarnedEvidence.withRefusals seal.Refusals evidence
        | Some _
        | None -> evidence

/// A BUILD THAT FAILED IS AN ANSWER.
///
/// A red build mints no test receipt and no analysis receipt — the run never happened —
/// so an evidence wait over a broken tree had nothing to end on and blocked until its
/// timeout, on the one tree where the answer was already known and already printed. This
/// is that answer as evidence: the model the build failed under, and what it said.
///
/// It carries no input-tree hash, unlike a test receipt. A receipt's hash exists to bind a
/// RUN to the tree it selected against, because a run can be replayed and a selection can
/// go stale. A build failure is not replayed: the next change rebuilds and mints a new
/// answer under the model that change produced, so there is no second reading for a hash
/// to keep apart.
type CompletedBuildFailure =
    private
        { ModelGeneration: int64
          Reason: string }

    member this.Generation = this.ModelGeneration
    /// Never empty — a failure that names nothing is not minted at all.
    member this.FailureReasons = [ this.Reason ]

module internal CompletedBuildFailure =
    /// `None` when the build ran under no model, or under one this build cannot name: a
    /// failure that is not ABOUT the graded model answers nothing about it. `None` too for
    /// a blank reason — a proof that something failed and cannot say what is a status, and
    /// the whole point of evidence is that it is not one.
    let fromFailure (modelGeneration: int64 option) (reason: string) : CompletedBuildFailure option =
        match modelGeneration with
        | Some generation when generation >= 0L && not (System.String.IsNullOrWhiteSpace reason) ->
            Some
                { ModelGeneration = generation
                  Reason = reason.Trim() }
        | Some _
        | None -> None

/// Implemented by a plugin state that owns a completed build failure. Projected by the
/// work owner in the same publication as the fold that recorded it, exactly like the two
/// receipts above.
type internal ICompletedBuildFailureState =
    abstract CompletedBuildFailure: CompletedBuildFailure option

/// Implemented by a plugin state that owns analysis-only evidence. Published by the same
/// owner retirement as the file-analysis fold that minted it.
type internal IAnalysisEvidenceState =
    abstract AnalysisEvidence: AnalysisEvidence option

/// Implemented by a plugin state that owns earned test evidence. The work owner projects it
/// in the same publication as the state's work, so evidence and retirement cannot disagree.
type internal IEarnedEvidenceState =
    abstract EarnedEvidence: EarnedEvidence option

/// Current state of the daemon's scan operation.
type ScanState =
    /// No scan in progress or completed.
    | ScanIdle
    /// Scan is running.
    | Scanning of total: int * completed: int * startedAt: System.DateTime
    /// Scan completed and took `elapsed` wall-clock time. This is only a marker
    /// that a scan finished; completeness (registered vs. currently-checked) is
    /// always computed LIVE from the host's coverage set at read time, never
    /// frozen into this snapshot — so an incremental edit + re-check after a scan
    /// keeps `status`/`check` in agreement instead of rotting a stale count.
    | ScanComplete of elapsed: System.TimeSpan

/// Outcome of a command execution.
type CommandOutcome =
    | CommandSucceeded of output: string
    | CommandFailed of output: string

/// Result of a command execution (e.g., file command plugin completing a shell command).
type CommandCompletedResult =
    { Name: string
      Outcome: CommandOutcome }

/// What triggered a `BatchChecked` event — the boot scan or an in-session
/// debounce-batch from the watcher. Subscribers that need to distinguish
/// (e.g. for warm-up logic specific to boot scan) match on this; most just
/// treat both uniformly as "the cohort is done; flush and decide."
type BatchCheckedTrigger =
    /// The boot-scan cohort over every registered file.
    | BootScan
    /// A debounce-batch cohort from `processBatch` — typically a small set
    /// after a save. `originating` is the union of FileChangeKind values the
    /// watcher reported in this debounce window.
    | InSessionBatch of originating: FileChangeKind list

/// Emitted once after a defined cohort of `FileChecked` events has finished —
/// strictly *after* the last `FileChecked` for the cohort, and before any
/// subsequent event that depends on the cohort being complete (e.g. a
/// `BuildCompleted` derived from the same change). Subscribers consume this
/// instead of bookkeeping per-`FileChecked` state to know when a batch is done.
type BatchChecked =
    {
        Trigger: BatchCheckedTrigger
        /// Files actually dispatched into `pipeline.CheckFile` for this batch.
        /// May be smaller than the project graph (in-session batch) or equal to
        /// it (boot scan).
        Files: AbsFilePath list
        /// Monotonic generation counter — same as `Daemon.GetScanGeneration` for
        /// `BootScan`-triggered events; bumped per `InSessionBatch` as well so
        /// subscribers can identify "the latest cohort."
        Generation: int64
        /// The completed project-model generation the cohort was captured and sealed
        /// against. `None` when no daemon discovery captured it.
        ModelGeneration: int64 option
        /// Files whose results the cohort carries from the model it replaced, without
        /// re-checking them. `None` unless the cohort re-discovered the model on the scoped
        /// path, which re-checks only the projects a change can reach.
        Retained: RetainedResults option
        /// Wall-clock start of the cohort (first `CheckFile` dispatched).
        StartedAt: System.DateTime
        /// Wall-clock end (last `FileChecked` emitted before this `BatchChecked`).
        CompletedAt: System.DateTime
    }

/// Events routed to plugins by the framework.
[<NoComparison; NoEquality>]
type PluginEvent<'Msg> =
    | FileChanged of FileChangeKind
    | FileChecked of FileCheckResult
    | BatchChecked of BatchChecked
    | BuildCompleted of BuildResult
    | TestRunStarted of TestRunStarted
    | TestProgress of TestProgress
    | TestRunCompleted of TestRunCompleted
    | CommandCompleted of CommandCompletedResult
    | Custom of 'Msg

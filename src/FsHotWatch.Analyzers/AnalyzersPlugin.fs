module FsHotWatch.Analyzers.AnalyzersPlugin

open System
open System.IO
open System.Threading
open FSharp.Analyzers.SDK
open FSharp.Compiler.Text
open FsHotWatch.ErrorLedger
open FsHotWatch.Events
open FsHotWatch.Logging
open FsHotWatch.PluginActivity
open FsHotWatch.PluginFramework
open FsHotWatch.ProcessHelper

/// Default per-event analyzer timeout (seconds). Used when no override is
/// configured. Chosen to match DaemonConfig.AnalyzersTimeoutDefaultSec.
[<Literal>]
let AnalyzersTimeoutDefaultSec = 120

type AnalyzersMsg =
    | AnalysisComplete of file: string * entries: ErrorEntry list
    | AnalysisFailed of file: string * error: string

/// An analyzer that raised instead of returning findings. The SDK hands the exception
/// back as that analyzer's result; folded to "no findings" it would read as a clean
/// file with the rule silently off.
type AnalyzerCrash =
    {
        /// The analyzer's name as the SDK reports it.
        Analyzer: string
        /// Exception type and message, e.g. `MissingMethodException: Method not found: …`.
        Cause: string
        /// The full exception, stack included.
        Trace: string
    }

/// The ledger entry for a crash: an Error at line 1 of the file, which no failure
/// threshold demotes, naming the analyzer so the verdict says which rule is off.
let internal crashFinding (crash: AnalyzerCrash) : ErrorEntry =
    { Message = $"analyzer %s{crash.Analyzer} crashed: %s{crash.Cause}"
      Severity = DiagnosticSeverity.Error
      Line = 1
      Column = 0
      Code = None
      Detail = Some crash.Trace }

/// The crash a ledger entry records, when it is one `crashFinding` wrote. A replayed
/// result carries only its ledger entries, so this is how a replay recovers the crashes.
let internal crashOfFinding (entry: ErrorEntry) : AnalyzerCrash option =
    let prefix = "analyzer "
    let separator = " crashed: "

    match entry.Detail with
    | Some trace when
        entry.Severity = DiagnosticSeverity.Error
        && entry.Line = 1
        && entry.Column = 0
        && entry.Message.StartsWith(prefix, StringComparison.Ordinal)
        ->
        match entry.Message.IndexOf(separator, prefix.Length, StringComparison.Ordinal) with
        | -1 -> None
        | at ->
            Some
                { Analyzer = entry.Message.Substring(prefix.Length, at - prefix.Length)
                  Cause = entry.Message.Substring(at + separator.Length)
                  Trace = trace }
    | _ -> None

/// The stamp of an analysis of `result` under `analyzerSet` and the config chain whose
/// digest is `configDigest`.
let internal stampOf
    (result: FileCheckResult)
    (analyzerSet: string option)
    (configDigest: string)
    : FsHotWatch.Analyzers.AnalyzerFindings.AnalyzedFile =
    { SourceHash = FsHotWatch.Analyzers.AnalyzerFindings.sourceHashOf result.Source
      ModelGeneration = result.ModelGeneration
      AnalyzerSet = analyzerSet
      ConfigDigest = configDigest
      Typed =
        match result.CheckResults with
        // A replay stands for the full check it filed (ADR-059 §17).
        | FullCheck _
        | Replayed _ -> true
        | ParseOnly _ -> false }

/// The inputs a cache key named for each file, handed from the key computation to the
/// fold that records a replay of it. A replayed analysis IS the analysis its key names,
/// so its stamp is the key's analyzer set and config chain; the replay fold has no
/// other route to them, since the state cannot read the handler's closure.
[<Sealed>]
type ReplayStamps internal () =
    let pending =
        Collections.Concurrent.ConcurrentDictionary<string, string option * string>(StringComparer.Ordinal)

    member internal _.Put(file: string, analyzerSet: string option, configDigest: string) =
        pending[file] <- (analyzerSet, configDigest)

    member internal _.Take(file: string) : (string option * string) option =
        match pending.TryRemove file with
        | true, inputs -> Some inputs
        | false, _ -> None

/// Each file's latest analysis key parts and the options it was checked under, kept only for the
/// nightly shadow, with how its spot-check gets a live check.
[<NoComparison; NoEquality>]
type internal ReuseParts =
    | NotKept
    | Kept of
        Collections.Concurrent.ConcurrentDictionary<
            string,
            AnalyzeRecords.KeyParts * FSharp.Compiler.CodeAnalysis.FSharpProjectOptions
         > *
        FsHotWatch.ReferencesShadowReport.Recheck

/// A key as a weak table holds it: the table's values must be reference types.
[<Sealed>]
type internal KeyHolder(key: FsHotWatch.ActionKey.ActionKey) =
    member _.Key = key

/// One handler's analysis records (AUTOMATION-1585): the `analyze` key each event's
/// result is filed under, computed beside its task-cache key on the plugin's loop, and
/// what the state's framework hooks ask of the store. Inert without a wiring, in `Off`,
/// or without a repository root to name paths under.
[<Sealed>]
type AnalyzeRecordBook internal (records: AnalyzeRecords.Wiring option, root: string option) =
    let wiring =
        match records, root with
        | Some w, Some r when w.RecordMode <> AnalyzeRecords.Off -> Some(w, r)
        | _ -> None

    let keys =
        Runtime.CompilerServices.ConditionalWeakTable<FileCheckResult, KeyHolder>()

    // A record `CanAnswer` read, handed to the `Update` that follows it on the same loop.
    let answers =
        Runtime.CompilerServices.ConditionalWeakTable<FileCheckResult, ErrorEntry list>()

    let keyOf (result: FileCheckResult) =
        match keys.TryGetValue result with
        | true, holder -> Some holder.Key
        | false, _ -> None

    /// Each file's latest key parts, by repository-relative path, when the nightly shadow keeps
    /// them (AUTOMATION-1816 step 2b).
    let reuseParts =
        match wiring with
        | Some(w, _) ->
            match w.ReuseKeys with
            | AnalyzeRecords.ReuseKeys.Kept recheck ->
                ReuseParts.Kept(
                    Collections.Concurrent.ConcurrentDictionary<
                        string,
                        AnalyzeRecords.KeyParts * FSharp.Compiler.CodeAnalysis.FSharpProjectOptions
                     >(),
                    recheck
                )
            | AnalyzeRecords.ReuseKeys.NotKept -> ReuseParts.NotKept
        | None -> ReuseParts.NotKept

    /// Whether records are filed (and so the task cache is guarded).
    member internal _.Active = wiring.IsSome

    /// Remember the key `result`'s analysis is filed under; None forgets it (no key).
    member internal _.Put(result: FileCheckResult, key: FsHotWatch.ActionKey.ActionKey option) =
        match key with
        | Some key -> keys.AddOrUpdate(result, KeyHolder key)
        | None -> keys.Remove result |> ignore

    /// Keep the key parts `result`'s analysis was keyed by, for the nightly shadow; nothing
    /// when it is off.
    member internal _.KeepParts(result: FileCheckResult, parts: AnalyzeRecords.KeyParts) =
        match wiring, reuseParts with
        | Some(_, root), ReuseParts.Kept(byFile, _) ->
            byFile[Path.GetRelativePath(root, AbsFilePath.value result.File).Replace('\\', '/')] <-
                (parts, result.ProjectOptions)
        | _ -> ()

    /// AUTOMATION-1816 step 2b: per servable file, what reuse would have handed the analyzers
    /// against `fresh`, this run's findings for the file. Every file is unverifiable when the
    /// key parts are not kept: nothing names the key reuse would have read.
    member internal _.CompareReused
        (servable: FsHotWatch.ReferencesShadowReport.ServableFile list, fresh: string -> ErrorEntry list)
        : FsHotWatch.ReferencesShadowReport.PluginComparison =
        let reused =
            match wiring, reuseParts with
            | Some(w, root), ReuseParts.Kept(byFile, _) ->
                fun (file: FsHotWatch.ReferencesShadowReport.ServableFile) ->
                    let parts =
                        match byFile.TryGetValue file.File with
                        | true, (parts, _) -> Some parts
                        | false, _ -> None

                    AnalyzeRecords.reused w.Store root parts file
            | _ ->
                fun _ ->
                    FsHotWatch.ReferencesShadowReport.Reused.Unverifiable
                        FsHotWatch.ReferencesShadowReport.UnverifiableReason.NoReusedKey

        FsHotWatch.ReferencesShadowReport.comparePlugin "analyzers" reused fresh servable

    /// AUTOMATION-1816 step 2b: a live check of `file` (repository-relative) under the options this
    /// run checked it with, for the spot-check to analyse it again; why not, when there is none.
    member internal _.LiveCheck(file: string) : Async<Result<FileCheckResult, string>> =
        async {
            match wiring, reuseParts with
            | Some(_, root), ReuseParts.Kept(byFile, recheck) ->
                match byFile.TryGetValue file with
                | true, (_, options) ->
                    match! recheck (AbsFilePath.create (Path.Combine(root, file))) options with
                    | Some({ CheckResults = FullCheck _ } as live) -> return Result.Ok live
                    | Some _ -> return Result.Error "the live check did not complete fully"
                    | None -> return Result.Error "the live check did not complete"
                | false, _ -> return Result.Error "this run analysed no check of the file"
            | _ -> return Result.Error "the nightly shadow is off"
        }

    /// The key `result`'s analysis is filed under, when one was computed for it.
    member internal _.KeyOf(result: FileCheckResult) = keyOf result

    /// AUTOMATION-1609's rule: the task cache answers a file only once its record is
    /// filed, so a workspace answered by its own cache still leaves the record for others.
    member internal _.MayReadFileCache(result: FileCheckResult) =
        match wiring with
        | None -> true
        | Some(w, _) -> AnalyzeRecords.mayAnswerLocally (Some w.Store) (keyOf result)

    /// In `On`, whether a record answers `result` (reading it: a corrupt one is a miss).
    member internal _.CanAnswer(result: FileCheckResult) =
        match wiring, keyOf result with
        | Some(w, root), Some key when w.RecordMode = AnalyzeRecords.On ->
            match AnalyzeRecords.lookup w.Store root key with
            | Some entries ->
                answers.AddOrUpdate(result, entries)
                true
            | None -> false
        | _ -> false

    /// In `On`, the record that answers `result`: the one `CanAnswer` read, else a lookup.
    member internal _.Answer(result: FileCheckResult) : ErrorEntry list option =
        match wiring with
        | Some(w, root) when w.RecordMode = AnalyzeRecords.On ->
            match answers.TryGetValue result with
            | true, entries ->
                answers.Remove result |> ignore
                Some entries
            | false, _ -> keyOf result |> Option.bind (AnalyzeRecords.lookup w.Store root)
        | _ -> None

    /// After a completed live analysis of `result` that found `entries`: in `Shadow`, compare
    /// it with the record its key holds and say whether they agree; with no readable record,
    /// file it (once per key, AUTOMATION-1596).
    member internal _.Settle(result: FileCheckResult, entries: ErrorEntry list) =
        match wiring, keyOf result with
        | Some(w, root), Some key ->
            let relPath =
                Path.GetRelativePath(root, AbsFilePath.value result.File).Replace('\\', '/')

            match AnalyzeRecords.lookup w.Store root key with
            | Some recorded ->
                if w.RecordMode = AnalyzeRecords.Shadow then
                    match AnalyzeRecords.disagreement recorded entries with
                    | None -> w.Trace $"analyze records (shadow): agree on %s{relPath}"
                    | Some field ->
                        w.Log $"analyze records (shadow): disagree on %s{relPath} under %s{key.Value.Text}: %s{field}"
            | None -> AnalyzeRecords.fileIfAbsent w.Store root relPath key entries |> ignore
        | _ -> ()

/// The analyzer set as a handler loaded it at construction (AUTOMATION-1706).
[<RequireQualifiedAccess>]
type AnalyzerSetLoad =
    /// Per configured path, in configured order, how many analyzers it contributed. The
    /// count is 0 when the path doesn't exist OR exists but contains no analyzer DLLs —
    /// both are silent-skip cases the fail-loud guard catches.
    | Loaded of byPath: (string * int) list
    /// Refused whole, before any of it loaded: the analyzer SDK or an analyzer DLL was
    /// compiled against another FSharp.Compiler.Service band than the host runs. Every
    /// run is red with `AnalyzerLoad.describeFcsRefusal` of these until a reload lifts it.
    | RefusedFcsMismatch of AnalyzerLoad.FcsMismatch * AnalyzerLoad.FcsMismatch list

/// Whether the analyzer set a handler holds can judge a file.
[<RequireQualifiedAccess; NoComparison; NoEquality>]
type internal SetReadiness =
    | Ready of AnalyzerLoad.LoadedPath list
    /// Every run is red with `reason`, and `summary` is its one line, until a reload lifts it.
    | CannotRun of reason: string * summary: string

/// Render the analyzer run summary from the LIVE per-file diagnostic map — the
/// SAME `DiagnosticsByFile` set that backs `reportOrClearFile` → ErrorLedger →
/// the pass/fail verdict for the current cycle.
///
/// The count must never be a monotonic accumulator carried across cycles: a file
/// that re-checks clean must drop to 0. The file's entry is REPLACED (with []) when
/// it passes, so summing the map always reflects the current gated set. `✓` ⇒
/// `0 findings`; any non-zero count ⇒ the verdict gates.
///
/// It also states its evidence: how many files this handler analyzed, how many were
/// replayed from cache instead, and which analyzer set ran. `0 findings` over files
/// nobody examined must not read like `0 findings` over files that were.
///
/// Crashes are counted per (file, analyzer) and are included in `findings`, since each
/// is an Error finding in the ledger. Each crashed analyzer is then named ONCE, with the
/// number of files it crashed on and its first cause: an analyzer that raises on every
/// file is one fact, and a thousand copies of it would bury the rest of the line.
let internal summarize
    (analyzed: int)
    (replayed: int)
    (analyzerSet: string)
    (diagnosticsByFile: Map<AbsFilePath, ErrorEntry list>)
    (crashesByFile: Map<AbsFilePath, AnalyzerCrash list>)
    : string =
    // `findings` is the total across ALL severities (incl. Info/Hint), so it stays
    // its own count rather than being derived from the severity tally.
    let allEntries = diagnosticsByFile |> Map.toList |> List.collect snd
    let counts = DiagnosticCounts.ofEntries allEntries
    let findings = List.length allEntries
    let crashes = crashesByFile |> Map.toList |> List.collect snd

    let crashed =
        match crashes with
        | [] -> "0 analyzer crashes"
        | _ ->
            let perAnalyzer =
                crashes
                |> List.groupBy _.Analyzer
                |> List.map (fun (analyzer, occurrences) ->
                    $"%s{analyzer} on %d{List.length occurrences} files: %s{(List.head occurrences).Cause}")
                |> String.concat "; "

            $"%d{List.length crashes} analyzer crashes (%s{perAnalyzer})"

    $"analyzed %d{analyzed} files, replayed %d{replayed} from cache, %d{findings} findings (%d{counts.Errors} errors, %d{counts.Warnings} warnings), %s{crashed} — %s{analyzerSet}"

/// The label of the analyzer set the handler holds NOW (`analyzerSetLabel`), read when a
/// summary renders: a reload replaces the set, and the state cannot read the handler's
/// closure, so it holds this reader instead.
[<Sealed>]
type AnalyzerSetLabel internal (read: unit -> string) =
    member internal _.Current: string = read ()

/// The ledger key an analyzer set that cannot run reports under: one entry for the set, never
/// one per file. Angle brackets mark it as no file (`PluginHost.PruneVanishedErrors`).
[<Literal>]
let FcsRefusalLedgerKey = "<analyzer-set>"

type AnalyzersState =
    {
        /// Every entry this plugin reported to the ledger for each file: the analyzers'
        /// findings and one Error finding per analyzer that crashed on the file.
        DiagnosticsByFile: Map<AbsFilePath, ErrorEntry list>
        /// The analyzers that crashed on each file, replaced per file like
        /// `DiagnosticsByFile` so a file that stops crashing drops out of the tally.
        CrashesByFile: Map<AbsFilePath, AnalyzerCrash list>
        /// The analyzer set as this handler loaded it at construction.
        Load: AnalyzerSetLoad
        RunAnalyzed: int
        /// The inputs each file's `DiagnosticsByFile` entry was computed from — what
        /// `fshw findings` compares with the disk before it trusts the entry. A file
        /// whose latest analysis did not complete (timed out) has none.
        AnalyzedByFile: Map<AbsFilePath, FsHotWatch.Analyzers.AnalyzerFindings.AnalyzedFile>
        /// See `ReplayStamps`.
        Stamps: ReplayStamps
        /// See `AnalyzeRecordBook`.
        Records: AnalyzeRecordBook
        /// See `AnalyzerSetLabel`.
        SetLabel: AnalyzerSetLabel
    }

    /// How many analyzers this handler loaded at construction: none from a refused set.
    member this.LoadedCount: int =
        match this.Load with
        | AnalyzerSetLoad.Loaded byPath -> byPath |> List.sumBy snd
        | AnalyzerSetLoad.RefusedFcsMismatch _ -> 0

    // Out-of-repo compile items are never analyzed (see the `FileChecked` arm).
    interface ISkipsOutOfRepoFiles

    // AUTOMATION-1609, for `analyze` records: the task cache answers a file only once the
    // store holds its record. A refusal runs `Update`, which analyses and files it.
    interface IFileCacheReadGuard with
        member this.MayReadFileCache result = this.Records.MayReadFileCache result

    // AUTOMATION-1585: with records `on`, a replayed check whose analysis is filed is
    // answered from the record, with no live check demanded.
    interface IReplayedCheckReader with
        member this.CanAnswer result = this.Records.CanAnswer result

    // A replayed analysis is recorded by the rule a live fold applies: only a result
    // published against the model published now is analyzed (see `notCurrent`), and a
    // completed analysis replaces the file's entries and crashes with the ones it
    // reported. `RunAnalyzed` counts what this handler analyzed, so a replay leaves it.
    interface IFileReplayState<AnalyzersState> with
        // The live summary (`summarize`) over this run's tally: a hit says what a run says.
        member this.ReplaySummary tally =
            summarize tally.Examined tally.Replayed this.SetLabel.Current this.DiagnosticsByFile this.CrashesByFile

        member this.Replayed _ currentModel result analysis =
            match analysis with
            | Result.Ok entries when result.ModelGeneration.IsSome && result.ModelGeneration = currentModel ->
                let analyzed =
                    match this.Stamps.Take(AbsFilePath.value result.File) with
                    | Some(analyzerSet, configDigest) ->
                        this.AnalyzedByFile
                        |> Map.add result.File (stampOf result analyzerSet configDigest)
                    | None -> this.AnalyzedByFile |> Map.remove result.File

                { this with
                    DiagnosticsByFile = this.DiagnosticsByFile |> Map.add result.File entries
                    CrashesByFile =
                        this.CrashesByFile
                        |> Map.add result.File (entries |> List.choose crashOfFinding)
                    AnalyzedByFile = analyzed }
            | Result.Ok _
            | Result.Error _ -> this

/// Name the crash of `analyzer` by exception type and message.
let internal crashOf (analyzer: string) (ex: exn) : AnalyzerCrash =
    { Analyzer = analyzer
      Cause = $"%s{ex.GetType().Name}: %s{ex.Message}"
      Trace = ex.ToString() }

/// Split one file's analyzer results into what the analyzers found and which of them
/// crashed. `toEntry` renders a message; the crashes are left to `crashFinding`.
let internal foldResults
    (toEntry: Message -> ErrorEntry)
    (results: AnalysisResult list)
    : ErrorEntry list * AnalyzerCrash list =
    let findings =
        results
        |> List.collect (fun r ->
            match r.Output with
            | Result.Ok messages -> messages |> List.map (fun reported -> toEntry reported.Message)
            | Result.Error _ -> [])

    let crashes =
        results
        |> List.choose (fun r ->
            match r.Output with
            | Result.Ok _ -> None
            | Result.Error ex -> Some(crashOf r.AnalyzerName ex))

    findings, crashes

/// Assembly-name prefixes we always skip when loading analyzers. Analyzer
/// packages (e.g. FSharpLintAnalyzerShim) ship bundled BCL/FCS deps that aren't
/// analyzers; reflecting over them wastes startup and risks version mismatches.
let internal knownNonAnalyzerPrefixes =
    [| "FSharp.Compiler.Service"
       "FSharp.Compiler.Interactive"
       "FSharp.Core"
       "FSharp.Analyzers.SDK"
       "FSharp.DependencyManager"
       "FSharp.Control.Reactive"
       "FSharpx."
       "FParsec"
       "Ionide."
       "McMaster."
       "Microsoft."
       "System."
       "Newtonsoft."
       "SemanticVersioning" |]

/// True if `assemblyName` starts with any of the given non-analyzer prefixes.
/// Kept out of the `ExcludeFilter` closure so both branches can be unit-tested
/// deterministically rather than depending on which analyzer assemblies happen to
/// ship with the SDK.
let internal isKnownNonAnalyzerPrefix (prefixes: string array) (assemblyName: string) : bool =
    prefixes
    |> Array.exists (fun p -> assemblyName.StartsWith(p, StringComparison.Ordinal))

/// The DLLs the loader inspects: every `*.dll` in each existing configured path,
/// in configured order, minus the known-non-analyzer prefixes — excluding those keeps
/// the identity from churning on unrelated bundled-dep refreshes. A missing path
/// contributes nothing here; the 0-analyzer guard reports it.
let internal analyzerCandidates (prefixes: string array) (paths: string list) : string list =
    paths
    |> List.collect (fun path ->
        if Directory.Exists path then
            Directory.GetFiles(path, "*.dll")
            |> Array.filter (fun dll -> not (isKnownNonAnalyzerPrefix prefixes (Path.GetFileNameWithoutExtension dll)))
            |> Array.sort
            |> Array.toList
        else
            [])

/// What the plugin knows about the analyzer set on disk at one moment.
///
/// `Inputs` is the `analyzer-inputs` cache-key slot: the set's SEMANTIC identity
/// (`AnalyzerIdentity`), which a first-party analyzer keeps across checkouts because
/// it is derived from the compiler's receipt rather than from bytes fsc salted with
/// the PDB path. `Error` carries why no such identity exists right now — a DLL whose
/// sources have drifted, a missing PDB — in which case the analyzers still run but
/// nothing is read from or written to the cache: a verdict that cannot be named
/// cannot be replayed.
///
/// `Materialization` is the raw-byte digest of the same DLLs. It drives
/// reload-if-stale: a rebuild whose receipt is unchanged (same sources, new bytes —
/// the cross-workspace case) swaps the loaded set in the process but keeps every
/// cache entry.
type internal AnalyzerSetSnapshot =
    { Inputs: Result<string, AnalyzerIdentity.Refusal list>
      Materialization: string }

/// The raw-byte digest of the candidate DLLs; the one thing a snapshot needs that
/// never depends on the tree. An unreadable DLL yields a digest of the refusal, so a
/// transient lock is a change to observe rather than a throw that aborts the event.
let private materializationOf (candidates: string list) : string =
    match AnalyzerIdentity.ofPaths None candidates with
    | Result.Ok identity -> identity.MaterializationDigest
    | Result.Error refusals -> FsHotWatch.CheckCache.sha256Hex $"unreadable:%A{refusals}"

let internal snapshotAnalyzerSet
    (repoRoot: string option)
    (prefixes: string array)
    (paths: string list)
    : AnalyzerSetSnapshot =
    let candidates = analyzerCandidates prefixes paths

    match AnalyzerIdentity.ofPaths repoRoot candidates with
    | Result.Ok identity ->
        { Inputs = Result.Ok identity.SemanticKey
          Materialization = identity.MaterializationDigest }
    | Result.Error refusals ->
        { Inputs = Result.Error refusals
          Materialization = materializationOf candidates }

/// How a summary names the analyzer set: the head of the `analyzer-inputs` cache-key
/// slot, so the set a summary names and the set its cache entries are keyed under are
/// one value. A set with no identity has its cache off, and says so.
let internal analyzerSetLabel (inputs: Result<string, AnalyzerIdentity.Refusal list>) : string =
    match inputs with
    | Result.Ok key -> $"analyzer set %s{key.Substring(0, min 12 key.Length)}"
    | Result.Error _ -> "analyzer set unidentified (cache off)"

/// One line per refusal, for the warning that explains why the analyzer cache is
/// off. Hashes are left out: the reader needs the file and the cause, not 64 hex
/// digits, and the line doubles as the de-duplication signature below.
let internal describeRefusals (refusals: AnalyzerIdentity.Refusal list) : string =
    refusals
    |> List.map (fun refusal ->
        match refusal with
        | AnalyzerIdentity.Refusal.Unreadable(dll, reason) -> $"%s{dll}: unreadable (%s{reason})"
        | AnalyzerIdentity.Refusal.MissingPdb dll -> $"%s{dll}: no portable PDB beside a first-party build"
        | AnalyzerIdentity.Refusal.PdbMismatch(dll, pdb) -> $"%s{dll}: %s{pdb} is not the PDB this build wrote"
        | AnalyzerIdentity.Refusal.UnverifiableChecksum(file, algorithm) ->
            $"%s{file}: checksum algorithm %O{algorithm} cannot be recomputed"
        | AnalyzerIdentity.Refusal.DocumentMissing file -> $"%s{file}: named by the PDB, absent from the tree"
        | AnalyzerIdentity.Refusal.DocumentDrift(file, _, _) ->
            $"%s{file}: differs from what the analyzer was compiled from"
        | AnalyzerIdentity.Refusal.ProducerNotFound dll -> $"%s{dll}: no unique *.fsproj above it in the repository"
        | AnalyzerIdentity.Refusal.OutputOlderThanProject(dll, project) -> $"%s{dll}: older than %s{project}")
    |> String.concat "; "

/// Build the `AnalyzerProjectOptions` instance the SDK's CliContext expects.
/// The SDK's constructor shape is reflected at startup (`apoCtor`); kept separate
/// so the `None` fallback and the `Invoke`-throws recovery path are unit-testable
/// without depending on which SDK version is loaded in-process.
///
/// `projectOptions` must be non-null — reflecting its type happens OUTSIDE the
/// try/with so a null-deref propagates to the analyzer wrapper's crash handler
/// instead of being silently swallowed.
let internal buildAnalyzerProjectOptions
    (apoCtor: System.Reflection.ConstructorInfo option)
    (projectOptions: obj)
    : obj =
    let poType = projectOptions.GetType()

    match apoCtor with
    | None -> null
    | Some c ->
        let getField name =
            poType.GetProperty(name).GetValue(projectOptions)

        try
            let sourceFiles = getField "SourceFiles" :?> string array |> Array.toList
            let otherOptions = getField "OtherOptions" :?> string array |> Array.toList
            let projectFileName = getField "ProjectFileName" :?> string

            c.Invoke(
                [| box 0 // tag for BackgroundCompilerOptions
                   box projectFileName
                   box None // projectId
                   box sourceFiles
                   box ([]: string list) // referencedProjectsPath
                   box DateTime.UtcNow
                   box otherOptions |]
            )
        with ex ->
            warn "analyzers" $"AnalyzerProjectOptions ctor failed: %s{ex.Message}"
            null

/// The configuration files analyzers find by walking up from the analyzed file, as
/// (file name, cache-key label). Each one found between the repository root and the
/// file is an input to the verdict.
let internal analyzerConfigFiles = FsHotWatch.Analyzers.AnalyzerFindings.configFiles

let private isFSharpLintAssembly (name: string) =
    name.Contains("FSharpLint", StringComparison.OrdinalIgnoreCase)

/// Which analyzer assemblies read each config file in `analyzerConfigFiles`, by label
/// and DLL file name: `fsharplint.json` is the FSharpLint shim's, and `.editorconfig`
/// is every other analyzer's (MichaelGlass.FSharp.Analyzers reads its `mga_*` keys
/// there). A config edit reloads only the paths holding one of its readers.
let internal analyzerConfigReaders: (string * (string -> bool)) list =
    [ "editorconfig", (isFSharpLintAssembly >> not)
      "fsharplint", isFSharpLintAssembly ]

/// Whether `loaded` holds an analyzer that reads the config file labelled `label`.
let internal readsConfig (label: string) (loaded: AnalyzerLoad.LoadedPath) : bool =
    analyzerConfigReaders
    |> List.exists (fun (reader, reads) -> reader = label && List.exists reads loaded.Assemblies)

/// The labels of the config files whose content differs from what `observed` last
/// saw. A candidate never seen before is not a change: nothing has read it yet. A
/// file created where one was seen absent is.
let internal changedConfigLabels
    (observed: Map<string, string option>)
    (chain: (string * (string * string option) list) list)
    : string list =
    chain
    |> List.filter (fun (_, candidates) ->
        candidates
        |> List.exists (fun (key, digest) ->
            match Map.tryFind key observed with
            | Some seen -> seen <> digest
            | None -> false))
    |> List.map fst

/// A finding at or above the failure threshold becomes an Error, and the message
/// records what it was BEFORE promotion so the provenance is not lost.
///
/// The prefix must say "promoted from", not the bare severity name: a record
/// carrying `severity: error` whose text began `[warning]` got a build-blocking
/// finding triaged as non-urgent.
let internal promoteIfFailing (threshold: DiagnosticSeverity) (entry: ErrorEntry) : ErrorEntry =
    if entry.Severity = DiagnosticSeverity.Error then
        entry
    elif DiagnosticSeverity.order entry.Severity >= DiagnosticSeverity.order threshold then
        { entry with
            Severity = DiagnosticSeverity.Error
            Message = $"[promoted from {DiagnosticSeverity.toString entry.Severity}] {entry.Message}" }
    else
        entry

/// Creates a framework plugin handler that hosts F# analyzers in-process
/// using the warm checker's results.
///
/// CliContext is constructed by REFLECTION to bypass an FCS type mismatch between the
/// analyzer SDK and this host at compile time (the types are structurally identical).
// Cache invariant reflection artifacts lazily (CliContext ctor signature never changes at runtime,
// but the SDK assembly may not be fully loaded at plugin construction time in tests)
let internal cachedReflection =
    lazy
        let ctor = typeof<CliContext>.GetConstructors().[0]
        let ctorParams = ctor.GetParameters()

        if ctorParams.Length <> 8 then
            failwith
                $"CliContext constructor has %d{ctorParams.Length} params (expected 8) — FSharp.Analyzers.SDK may have changed"

        let ignoreRangesType = ctorParams.[7].ParameterType
        let keyType = ignoreRangesType.GetGenericArguments().[0]
        let valueType = ignoreRangesType.GetGenericArguments().[1]

        // Get Map.empty from the same FSharp.Core assembly as the SDK uses.
        // Map<_,_> has no static Empty property — it lives in MapModule.
        let emptyIgnoreRanges =
            let mapModuleType =
                ignoreRangesType.Assembly.GetType("Microsoft.FSharp.Collections.MapModule")

            let emptyMethod =
                mapModuleType.GetMethods()
                |> Array.find (fun m -> m.Name = "Empty" && m.IsGenericMethodDefinition)

            emptyMethod.MakeGenericMethod(keyType, valueType).Invoke(null, null)

        let apoCtor = ctorParams.[6].ParameterType.GetConstructors() |> Array.tryHead
        (ctor, ctorParams, emptyIgnoreRanges, apoCtor)

/// Construct CliContext via reflection to bypass FCS version mismatch.
/// All params are obj to prevent JIT from binding to wrong FCS assembly version.
///
/// `fileName` is the file's own path in its worktree, also when it was checked under a
/// virtual root: analyzers find `.editorconfig` and `fsharplint.json` by walking up from
/// it, and nothing exists at the virtual path. The ranges in `parseResults` and
/// `checkResults` then name the file by its virtual path, so an analyzer must not compare
/// a range's file name with the context's.
let internal createCliContext
    (fileName: obj)
    (sourceText: obj)
    (parseResults: obj)
    (checkResults: obj)
    (typedTree: obj)
    (projectOptions: obj)
    : CliContext =
    let (ctor, _, emptyIgnoreRanges, apoCtor) = cachedReflection.Value
    let analyzerProjectOptions = buildAnalyzerProjectOptions apoCtor projectOptions

    ctor.Invoke(
        [| fileName
           sourceText
           parseResults
           checkResults
           typedTree
           null // checkProjectResults
           analyzerProjectOptions
           emptyIgnoreRanges |]
    )
    :?> CliContext

/// The SDK's `CliContext.TypedTree` when no typed tree is being offered.
let internal noTypedTree: obj =
    box (None: FSharp.Compiler.Symbols.FSharpImplementationFileContents option)

/// The typed implementation contents an analyzer walks, boxed as the SDK's
/// `CliContext.TypedTree` (an `FSharpImplementationFileContents option`).
///
/// Supplying this is what keeps typed-tree rules ALIVE. An analyzer that needs type
/// information and receives `None` returns no findings rather than failing, so a
/// host that withholds it does not break — it quietly reports clean, which is a
/// check that cannot fail.
///
/// `ImplementationFile` RAISES when the checker was built without
/// `keepAssemblyContents`, so the access is guarded: such a host still analyzes,
/// with typed-tree rules quiet and every other rule running, rather than losing the
/// whole analyzer stage to an exception it cannot act on.
///
/// The tree is offered to every analyzer on every file. An analyzer compiled against a
/// different FCS raises once it walks it (`MissingMethodException`, `TypeLoadException`);
/// that raise is its result for the file, and `crashFinding` reports it as an Error. It
/// is never answered by withholding the tree: an analyzer handed `None` returns no
/// findings, and the gate would go green with its typed rules off.
let internal typedTreeOf (checkResults: FileCheckState) : obj =
    match checkResults with
    | ParseOnly _ -> noTypedTree
    | Replayed _ -> raise (ReplayedResultException("analyzers (typed tree)", "(a replayed check)"))
    | FullCheck(_, results) ->
        try
            box results.ImplementationFile
        with :? InvalidOperationException ->
            noTypedTree

/// The generation of the model the host currently publishes, when it is available.
/// `None` while no model is observable (never discovered, mid-rediscovery, or
/// unavailable): membership never outlives its model, so nothing can be shown to
/// belong to the model in force.
let private currentModelGeneration (ctx: PluginCtx<'Msg>) =
    match ctx.ProjectGraph.ObserveModel() with
    | FsHotWatch.ProjectModel.Observation.Available model -> Some model.Generation
    | FsHotWatch.ProjectModel.Observation.Unobserved
    | FsHotWatch.ProjectModel.Observation.Rediscovering _
    | FsHotWatch.ProjectModel.Observation.Unavailable _ -> None

/// Which files one configured analyzer path runs on (`.fshw.json` `analyzers.scope`).
/// Globs are gitignore-style and repository-relative. A repository that hosts two
/// products whose analyzer sets were written for their own code scopes each set to it.
type AnalyzerScope =
    /// Only the files a glob matches.
    | Include of globs: string list
    /// Every file no glob matches.
    | Exclude of globs: string list

/// Whether the analyzers loaded from `path` run on `file` (both absolute). A path with no
/// scope runs on every file; a file outside the repository matches no glob.
let runsOn (repoRoot: string option) (scopes: Map<string, AnalyzerScope>) : string -> string -> bool =
    let root =
        repoRoot |> Option.defaultWith Directory.GetCurrentDirectory |> Path.GetFullPath

    let matcher (globs: string list) =
        let rules =
            (Ignore.Ignore(), globs) ||> List.fold (fun rules glob -> rules.Add glob)

        fun (file: string) ->
            not (FsHotWatch.PathFilter.isOutsideRepo root file)
            && rules.IsIgnored(Path.GetRelativePath(root, file).Replace('\\', '/'))

    let predicates =
        scopes
        |> Map.map (fun _ scope ->
            match scope with
            | Include globs -> matcher globs
            | Exclude globs -> matcher globs >> not)

    fun path file ->
        match Map.tryFind path predicates with
        | Some admits -> admits file
        | None -> true

/// Runs the loaded analyzer set — one Client per configured path — over one file's
/// context. Production uses the SDK's `RunAnalyzers`, which hands a raising
/// analyzer's exception back as that analyzer's result instead of throwing.
type internal AnalyzerRunner = Client<CliAnalyzerAttribute, CliContext> list -> CliContext -> Async<AnalysisResult list>

let internal runSafely: AnalyzerRunner =
    fun clients context ->
        async {
            let! perPath =
                clients
                |> List.map (fun client -> client.RunAnalyzers context)
                |> Async.Parallel

            return List.concat perPath
        }

/// What fshw's analyzer host contributes to an analyzers task-cache key: how it runs the
/// analyzers over a check (which load, the context it builds, how it filters, promotes and
/// renders their findings) and how it files the result (the key's terms, the entry's
/// format). A cached entry is stored AFTER all of that, so it is the host's answer, not
/// only the analyzers'.
///
/// BUMP IT BY HAND for any change that makes an entry an older fshw filed wrong for this
/// one: a filtering or promotion rule, a change to the context the analyzers see, a new or
/// re-spelled key term. It stands where fshw's own assembly identity would, which moves
/// with every build (AUTOMATION-1616, AUTOMATION-1629). `AnalyzerCacheKeyTests`' golden key
/// fails on any change to how the key is computed and says to bump this.
///
/// v9 (FSHW-191) orphans what a repository host filed for files it checked under a virtual
/// root: their analyzers read no config file, and the key did not say so.
/// v8 (AUTOMATION-1629) adds the checker build and the analyzer SDK release, and orphans
/// every entry keyed without them; v7 added the shape of what the file resolved upstream.
[<Literal>]
let AnalyzerTaskSchema = "analyzers-merkle-v9"

/// The host an analysis runs under: every component of an analyzers task-cache key that
/// is neither the analyzers nor the file. fshw's own build is NOT one: it moves with every
/// release, and `TaskSchema` carries its duty.
type AnalyzerHost =
    {
        /// `AnalyzerTaskSchema`. Keyed.
        TaskSchema: string
        /// The checker build (`CheckCache.toolchainIdentity`): FCS and FSharp.Core exactly,
        /// and the check-record schema. The analyzers read the typed tree FCS built, which
        /// an FCS or FSharp.Core build can change without moving the file's diagnostics.
        /// Keyed.
        Checker: string
        /// The analyzer SDK fshw hosts the analyzers with, by release (`sdkIdentityOf`):
        /// it builds the context they run against. Keyed.
        AnalyzerSdk: string
    }

module AnalyzerHost =
    /// An SDK build as a key names it: `name@release`, the release being its informational
    /// version without build metadata, or its assembly version when it states none. A
    /// release, not a module version id: a rebuild of the same release replays.
    let sdkIdentityOf (name: string) (version: Version) (informational: string option) : string =
        AnalyzeRecords.sdkIdentityOf name version informational

    let private analyzerSdkIdentity: string = AnalyzeRecords.analyzerSdkIdentity

    /// This process's host.
    let current: AnalyzerHost =
        { TaskSchema = AnalyzerTaskSchema
          Checker = AnalyzeRecords.checkerIdentity
          AnalyzerSdk = analyzerSdkIdentity }

    /// The host's terms of an analyzers task-cache key.
    let keyTerms (host: AnalyzerHost) : (string * string) list =
        [ "plugin-version", host.TaskSchema
          "checker", host.Checker
          "analyzer-sdk", host.AnalyzerSdk ]

/// An analyzers task-cache key: the host's terms, then the analysis's own.
let taskKeyWith (host: AnalyzerHost) (terms: (string * string) list) : ContentHash =
    FsHotWatch.TaskCache.merkleCacheKey (AnalyzerHost.keyTerms host @ terms)

/// The handler under a given `host` (the analyzers task-cache key's host terms) and `records`
/// (the box-wide analyze records, AUTOMATION-1585; `None` files none), with two
/// test seams: `slowHook` is invoked inside the timeout-guarded region before the analyzers
/// One analyzer message on `result`'s file as a ledger entry.
let internal entryOf (result: FileCheckResult) (m: Message) : ErrorEntry =
    { Message = FileCheckResult.textToReal result m.Message
      Severity =
        match m.Severity with
        | Severity.Error -> DiagnosticSeverity.Error
        | Severity.Warning -> DiagnosticSeverity.Warning
        | Severity.Info -> DiagnosticSeverity.Info
        | Severity.Hint -> DiagnosticSeverity.Hint
      Line = m.Range.StartLine
      Column = m.Range.StartColumn
      Code = if String.IsNullOrEmpty m.Code then None else Some m.Code
      Detail = None }

/// run, and `runAnalyzersOver` stands in for the SDK's run so a test can supply analyzers
/// without loading an assembly. Every keyed analysis is also observed by `shadow` as a Need
/// trace under `oracles` (AUTOMATION-1636); the shadow decides nothing.
let internal createShadowedWithSeams
    (shadow: AnalyzeNeeds.Shadow)
    (oracles: FsHotWatch.Core.Oracles)
    (host: AnalyzerHost)
    (records: FsHotWatch.Analyzers.AnalyzeRecords.Wiring option)
    (repoRoot: string option)
    (analyzerPaths: string list)
    (scopes: Map<string, AnalyzerScope>)
    (timeoutSec: int option)
    (failOnSeverity: DiagnosticSeverity)
    (slowHook: (unit -> unit) option)
    (runAnalyzersOver: AnalyzerRunner)
    : PluginHandler<AnalyzersState, AnalyzersMsg> =
    let concurrencyLimit = 4
    let recordBook = AnalyzeRecordBook(records, repoRoot)
    let admits = runsOn repoRoot scopes
    let semaphore = new SemaphoreSlim(concurrencyLimit, concurrencyLimit)
    // Only one synchronous analyzer callback may be alive at a time. Normal
    // FileChecked delivery is serialized already; this fence matters after a
    // timeout, when a token-ignoring callback can outlive its event handler.
    let executionFence = new SemaphoreSlim(1, 1)
    let cts = new CancellationTokenSource()



    // One Client per configured path, each in its own collectible load contexts (see
    // `AnalyzerLoad`), so a path reloads alone and what it replaced is unloaded. A
    // reload swaps in a FRESH Client rather than re-loading the existing one: it
    // picks up a newly-added analyzer, and can never replay a now-removed/changed
    // analyzer instance — or the statics it built from a config since edited. Volatile
    // per the plugin's thread-safety convention.
    //
    // Every load is held to the host's FSharp.Compiler.Service band first: a set with an
    // assembly built against another band is refused whole, before any of it loads, and
    // reports that once per run instead of crashing on every file (AUTOMATION-1706).
    let exclude = isKnownNonAnalyzerPrefix knownNonAnalyzerPrefixes

    let loadAll () =
        let set = AnalyzerLoad.loadSet AnalyzerLoad.hostFcs exclude analyzerPaths

        match set with
        | AnalyzerLoad.AnalyzerSet.Loaded paths ->
            info "analyzers" $"Loaded %d{paths |> List.sumBy _.Count} analyzers from %d{analyzerPaths.Length} paths"
        | AnalyzerLoad.AnalyzerSet.RefusedFcsMismatch(first, rest) ->
            error "analyzers" (AnalyzerLoad.describeFcsRefusal first rest)

        set

    let mutable loaded = loadAll ()

    // Per-path load result (path, count). A non-existent path counts 0 without
    // touching the loader; both 0-cases are silent-skips the fail-loud guard
    // turns RED.
    let initialLoad =
        match loaded with
        | AnalyzerLoad.AnalyzerSet.Loaded paths ->
            AnalyzerSetLoad.Loaded(paths |> List.map (fun path -> path.Path, path.Count))
        | AnalyzerLoad.AnalyzerSet.RefusedFcsMismatch(first, rest) -> AnalyzerSetLoad.RefusedFcsMismatch(first, rest)

    /// Load the paths `stale` selects again, swap the fresh Clients in, and unload the
    /// ones they replace. Returns how many analyzers the reloaded paths now hold.
    let reloadWhere (stale: AnalyzerLoad.LoadedPath -> bool) : int =
        let reload =
            AnalyzerLoad.reloadWhere AnalyzerLoad.hostFcs exclude stale (Volatile.Read(&loaded))

        Volatile.Write(&loaded, reload.Set)
        reload.Retired |> List.iter AnalyzerLoad.unload
        reload.Reloaded

    /// Load the whole set again through the band check (which a refused set can pass
    /// once its analyzers are rebuilt), swap it in, and unload what it replaces.
    /// Returns how many analyzers the set now holds.
    let reloadAll () : int =
        let retired = AnalyzerLoad.loadedPaths (Volatile.Read(&loaded))
        let next = loadAll ()
        Volatile.Write(&loaded, next)
        retired |> List.iter AnalyzerLoad.unload
        AnalyzerLoad.loadedPaths next |> List.sumBy _.Count

    // The paths that have held an analyzer since this handler was made. One of them holding
    // none is an emptied path, never a path that had none to begin with: the daemon's start
    // guard judges those.
    let mutable everHeld: Set<string> = Set.empty

    /// Whether the set held now can judge a file. An emptied path (its DLLs deleted, or
    /// rebuilt to nothing) fails the whole set, as it refuses a start: what it would have
    /// found is missing, and the files checked meanwhile would read as clean.
    let readiness () : SetReadiness =
        match Volatile.Read(&loaded) with
        | AnalyzerLoad.AnalyzerSet.RefusedFcsMismatch(first, rest) ->
            SetReadiness.CannotRun(
                AnalyzerLoad.describeFcsRefusal first rest,
                "analyzer set refused: built against another FSharp.Compiler.Service"
            )
        | AnalyzerLoad.AnalyzerSet.Loaded paths ->
            let holding = paths |> List.filter (fun path -> path.Count > 0) |> List.map _.Path
            Volatile.Write(&everHeld, Set.union (Volatile.Read(&everHeld)) (Set.ofList holding))

            match
                paths
                |> List.map _.Path
                |> List.filter (fun path ->
                    (Volatile.Read(&everHeld)).Contains path && not (List.contains path holding))
            with
            | [] -> SetReadiness.Ready paths
            | emptied ->
                let named = String.concat ", " emptied

                SetReadiness.CannotRun(
                    $"Analyzer set incomplete, no analyzer ran: %s{named} held analyzers and now holds none. Build them again.",
                    "analyzer set incomplete: a path that held analyzers now holds none"
                )

    readiness () |> ignore

    // The refusal the ledger holds under `FcsRefusalLedgerKey`, so the first event of a
    // set that loads again clears it, and no other event writes the ledger for it.
    let mutable reportedRefusal: string option = None

    // A long-lived (warm) daemon loads analyzers ONCE at construction, so when a
    // downstream repo ADDS an analyzer and the gate's build refreshes the DLL on
    // disk, the in-memory `client` still holds the old set: the new analyzer never
    // runs and the gate reports green without ever applying it. Neither existing
    // guard catches that — the cache key only invalidates stale RESULTS for the
    // loaded set, and the fail-loud guard only fires on a 0-analyzer load.
    //
    // So track a snapshot of the analyzer set and refresh it when the bytes on disk
    // move: reload the client into a FRESH instance and recompute the cache-key slot.
    // While the slot is refused, the snapshot is retaken on every event instead —
    // a refusal can clear without any byte moving (an edited source reverted, a
    // touched project file rebuilt to the same bytes), and a daemon that only
    // watched bytes would stay uncached for its whole life. Volatile-guarded per the
    // plugin convention.
    let mutable snapshot =
        snapshotAnalyzerSet repoRoot knownNonAnalyzerPrefixes analyzerPaths

    // The refusal warning is emitted once per distinct refusal SET (by file and
    // cause, not by hash), not once per file checked: a thousand FileChecked events
    // under one drifted analyzer are one fact.
    let mutable warnedRefusals: string option = None

    // Files served from cache instead of analyzed. The framework computes this
    // handler's key and then EITHER replays the entry OR runs `Update`, one event at a
    // time on the plugin's loop — so a keyed event that `Update` never saw was
    // replayed. The key marks its result pending, `Update` clears the mark, and
    // whichever key computation comes next counts a mark still standing. A key computed
    // again for the same result (`DispatchBatch`: a miss keyed afresh) is not a replay of it.
    let mutable replayPending: obj = null
    let mutable replayedFiles = 0

    let countPendingReplay (current: obj) =
        let pending = Volatile.Read(&replayPending)

        if not (isNull pending) && not (obj.ReferenceEquals(pending, current)) then
            Volatile.Write(&replayedFiles, Volatile.Read(&replayedFiles) + 1)

        Volatile.Write(&replayPending, null)

    let summarizeRun analyzed diagnosticsByFile crashesByFile =
        summarize
            analyzed
            (Volatile.Read(&replayedFiles))
            (analyzerSetLabel (Volatile.Read(&snapshot)).Inputs)
            diagnosticsByFile
            crashesByFile

    // Each crashing analyzer is logged the first time it raises, not once per file:
    // an analyzer that raises on every file is one fact.
    let mutable loggedCrashes: Set<string> = Set.empty

    let logCrashOnce (fileStr: string) (crash: AnalyzerCrash) =
        if not (Volatile.Read(&loggedCrashes) |> Set.contains crash.Analyzer) then
            Volatile.Write(&loggedCrashes, Volatile.Read(&loggedCrashes) |> Set.add crash.Analyzer)
            error "analyzers" $"Analyzer %s{crash.Analyzer} crashed on %s{fileStr}: %s{crash.Trace}"

    let warnOnce (refusals: AnalyzerIdentity.Refusal list) =
        let signature = describeRefusals refusals

        if Volatile.Read(&warnedRefusals) <> Some signature then
            Volatile.Write(&warnedRefusals, Some signature)

            warn
                "analyzers"
                $"Analyzer cache is off — no checkout-independent identity for the analyzer set: %s{signature}"

    match snapshot.Inputs with
    | Result.Error refusals -> warnOnce refusals
    | Result.Ok _ -> ()

    let refreshAnalyzerSet () =
        let candidates = analyzerCandidates knownNonAnalyzerPrefixes analyzerPaths
        let onDisk = materializationOf candidates
        let current = Volatile.Read(&snapshot)

        if onDisk <> current.Materialization then
            // Load the current set into FRESH clients and swap them in, so the added
            // analyzer is live (and any removed/changed one is gone) before we analyze.
            let reloadedCount = reloadAll ()

            info
                "analyzers"
                $"Analyzer assembly set changed on disk — reloaded %d{reloadedCount} analyzers from %d{analyzerPaths.Length} paths"

        if onDisk <> current.Materialization || Result.isError current.Inputs then
            let retaken = snapshotAnalyzerSet repoRoot knownNonAnalyzerPrefixes analyzerPaths

            Volatile.Write(&snapshot, retaken)

            match retaken.Inputs with
            | Result.Error refusals -> warnOnce refusals
            | Result.Ok _ -> ()

    // Every config file the analyzers could read, as the walk-up from each analyzed
    // file found it: label, then (`label:<repo-relative path>`, content if present).
    let configChain (file: string) : (string * (string * string option) list) list =
        // Analyzers read configuration by walking up from the file, not by being told:
        // MichaelGlass.FSharp.Analyzers reads `mga_*` keys from `.editorconfig`, and the
        // FSharpLint shim reads `fsharplint.json`. Without a repository root the walk
        // has no floor, so it runs to the filesystem root.
        // The same walk `fshw findings` reads the disk with (`AnalyzerFindings.configChain`).
        FsHotWatch.Analyzers.AnalyzerFindings.configChain repoRoot file

    // What each candidate held when last seen, as a digest (None = absent). Kept for
    // the REPOSITORY's config set, not per file: the key below hashes each file's own
    // chain, and two files under different nested `.editorconfig`s must not read as an
    // edit to each other.
    let mutable observedConfigs: Map<string, string option> = Map.empty

    // An analyzer may cache what it read from its config in a static (the FSharpLint
    // shim did), so a re-run under the new cache key can still answer from the old
    // config. Never rely on an analyzer noticing: when a config it reads changes,
    // reload the paths that read it into fresh load contexts, and only those.
    //
    // Returns the chain it read, so the cache key is computed from the same bytes.
    let refreshConfigs (file: string) : (string * (string * string option) list) list =
        let found = configChain file

        let chain =
            found
            |> List.map (fun (label, candidates) ->
                label,
                candidates
                |> List.map (fun (key, content) -> key, content |> Option.map FsHotWatch.CheckCache.sha256Hex))

        let observed = Volatile.Read(&observedConfigs)
        let changed = changedConfigLabels observed chain

        Volatile.Write(
            &observedConfigs,
            chain
            |> List.collect snd
            |> List.fold (fun seen (key, digest) -> Map.add key digest seen) observed
        )

        if not (List.isEmpty changed) then
            let stopwatch = Diagnostics.Stopwatch.StartNew()

            let reloadedCount =
                reloadWhere (fun path -> changed |> List.exists (fun label -> readsConfig label path))

            info
                "analyzers"
                $"""Analyzer config changed (%s{String.concat ", " changed}) — reloaded %d{reloadedCount} analyzers that read it in %d{stopwatch.ElapsedMilliseconds}ms"""

        found

    let stamps = ReplayStamps()

    let analyzerTimeout =
        let secs = defaultArg timeoutSec AnalyzersTimeoutDefaultSec
        TimeSpan.FromSeconds(float secs)

    /// The ledger entries for one run of the analyzers on `result`, and the crashes among them:
    /// the findings promoted at `failOnSeverity`, then one entry per crashed analyzer.
    let entriesFrom (result: FileCheckResult) (results: AnalysisResult list) =
        let findings, crashes = foldResults (entryOf result) results

        (findings |> List.map (promoteIfFailing failOnSeverity))
        @ (crashes |> List.map crashFinding),
        crashes

    /// AUTOMATION-1816 step 2b, the spot-check: the analyzers run again on the live check `result`,
    /// as a live analysis runs them, with no record, task cache, ledger or status touched.
    // MGA-ERROR-REPORT-001:ok — an analyzer that throws on the re-run is that file's answer (not
    // recomputed, named by its exception); it decides nothing.
    let analyseAgain (result: FileCheckResult) : Result<ErrorEntry list, string> =
        match readiness (), result.CheckResults with
        | SetReadiness.CannotRun _, _ -> Result.Error "the analyzer set cannot run"
        | SetReadiness.Ready paths, FullCheck(parseResults, checkResults) ->
            let fileStr = AbsFilePath.value result.File

            let activeClients =
                paths |> List.filter (fun path -> admits path.Path fileStr) |> List.map _.Client

            let context =
                createCliContext
                    (box fileStr)
                    (box (SourceText.ofString result.Source))
                    (box parseResults)
                    (box checkResults)
                    (typedTreeOf result.CheckResults)
                    (box result.ProjectOptions)

            let run (workCt: Threading.CancellationToken) =
                try
                    Result.Ok(
                        Async.RunSynchronously(runAnalyzersOver activeClients context, cancellationToken = workCt)
                    )
                with ex ->
                    Result.Error ex

            match fst (runWithCancellableTimeoutTracked analyzerTimeout run) with
            | WorkTimedOut after -> Result.Error $"timed out after %d{int after.TotalSeconds}s"
            | WorkCompleted(Result.Ok results) -> Result.Ok(fst (entriesFrom result results))
            | WorkCompleted(Result.Error ex) -> Result.Error ex.Message
        | SetReadiness.Ready _, _ -> Result.Error "the live check did not complete fully"

    { Name = PluginName.create FsHotWatch.PluginActivity.AnalyzersPluginName
      Init =
        { DiagnosticsByFile = Map.empty
          CrashesByFile = Map.empty
          Load = initialLoad
          RunAnalyzed = 0
          AnalyzedByFile = Map.empty
          Stamps = stamps
          Records = recordBook
          SetLabel = AnalyzerSetLabel(fun () -> analyzerSetLabel (Volatile.Read(&snapshot)).Inputs) }
      Update =
        fun ctx state event ->
            async {
                match event with
                | FileChecked _ -> Volatile.Write(&replayPending, null)
                | _ -> ()

                let modelGeneration = currentModelGeneration ctx

                // Analyze only a result published against the model this host publishes
                // NOW. One from a replaced model was admitted before the replacement,
                // and one with no model was captured against none, so it cannot
                // describe this one.
                let notCurrent (published: int64 option) =
                    published.IsNone || published <> modelGeneration

                match event with
                // A rediscovery that drops a file clears that file's findings in every
                // plugin ledger, and it clears them BEFORE the new model is published.
                // Nothing checks a dropped path again, so an old-model result folded
                // after that clear re-reports a finding for a file that is no longer in
                // the build and nothing will ever clear it again. A file the new model
                // still has is re-checked against it and republishes, so refusing costs
                // that file nothing.
                | FileChecked result when notCurrent result.ModelGeneration ->
                    info
                        "analyzers"
                        $"ignoring FileChecked for %s{AbsFilePath.value result.File} from model %A{result.ModelGeneration}; current %A{modelGeneration}"

                    return state
                | FileChecked result ->
                    let fileStr = AbsFilePath.value result.File

                    // Never analyze compile items outside the repo.
                    // Packages inject F# source into a consumer via
                    // contentFiles/_content (e.g. xunit.v3.core.mtp-v1's
                    // `_content/DefaultRunnerReporters.fs` from the ~/.nuget cache),
                    // which FCS type-checks and fires FileChecked for. That source is
                    // third-party — not ours to lint — and running FSharpLint over it
                    // crashed the analyzer host.
                    if FsHotWatch.PathFilter.isOutsideRepoScoped repoRoot fileStr then
                        debug "analyzers" $"Skipping out-of-repo compile item %s{fileStr}"
                        return state
                    else

                        refreshAnalyzerSet ()
                        let chain = refreshConfigs fileStr

                        // What this analysis is computed from, recorded with its findings.
                        // Read now, beside the refresh: the set this event's analyzers run with.
                        let analyzedUnder = (Volatile.Read(&snapshot)).Inputs |> Result.toOption

                        let stamp () =
                            stampOf result analyzedUnder (FsHotWatch.Analyzers.AnalyzerFindings.configDigestOf chain)

                        // AUTOMATION-1585, records `on`: the analysis this event's key names is
                        // filed, so it answers in place of a live one. A replayed check reaches
                        // here only this way (`CanAnswer`), so it is never demanded live. The
                        // record's entries are what the live analysis reported, failures
                        // included: a cached red stays red.
                        // A set that cannot run (`readiness`) analyses nothing: the run is red with the
                        // reason, one ledger entry for the set, and no file is analysed or answered.
                        // The first event of a set that loads again clears that entry.
                        let clearRefusal () =
                            if (Volatile.Read(&reportedRefusal)).IsSome then
                                Volatile.Write(&reportedRefusal, None)
                                ctx.ClearErrors FcsRefusalLedgerKey

                        match readiness (), recordBook.Answer result with
                        | SetReadiness.CannotRun(refusal, summary), _ ->
                            let elapsed = PluginCtxHelpers.beginRun ctx
                            Volatile.Write(&reportedRefusal, Some refusal)
                            ctx.ReportErrors FcsRefusalLedgerKey [ ErrorEntry.error refusal ]

                            PluginCtxHelpers.failedWith ctx refusal summary (elapsed ())

                            return state
                        | SetReadiness.Ready _, Some entries ->
                            clearRefusal ()
                            let elapsed = PluginCtxHelpers.beginRun ctx
                            PluginCtxHelpers.reportOrClearFile ctx fileStr entries
                            let updated = state.DiagnosticsByFile |> Map.add result.File entries

                            let crashesByFile =
                                state.CrashesByFile
                                |> Map.add result.File (entries |> List.choose crashOfFinding)

                            Volatile.Write(&replayedFiles, Volatile.Read(&replayedFiles) + 1)

                            PluginCtxHelpers.completeWith
                                ctx
                                (summarizeRun state.RunAnalyzed updated crashesByFile)
                                (elapsed ())

                            return
                                { state with
                                    DiagnosticsByFile = updated
                                    CrashesByFile = crashesByFile
                                    AnalyzedByFile = state.AnalyzedByFile |> Map.add result.File (stamp ()) }
                        | SetReadiness.Ready paths, None ->
                            clearRefusal ()

                            let checkResultsObj =
                                match result.CheckResults with
                                | FullCheck(_, cr) -> box cr
                                | Replayed _ -> raise (ReplayedResultException("analyzers", fileStr))
                                | ParseOnly _ ->
                                    debug "analyzers" $"Running parse-only analyzers for %s{fileStr}"
                                    null

                            let typedTreeObj = typedTreeOf result.CheckResults

                            // Run analysis inline (awaited) so the framework's per-event
                            // cache-write window sees the final terminal status. Semaphore
                            // still bounds concurrency across plugins; per-plugin events
                            // are already serialized by the MailboxProcessor.
                            //
                            // Returns Some entries on success, None on timeout (terminal status
                            // already reported), or raises on crash (caught below as failure).
                            let! elapsed, analysisOutcome =
                                async {
                                    do! semaphore.WaitAsync(cts.Token) |> Async.AwaitTask
                                    do! executionFence.WaitAsync(cts.Token) |> Async.AwaitTask
                                    let elapsed = PluginCtxHelpers.beginRun ctx
                                    ctx.StartSubtask PrimarySubtaskKey $"analyzing {Path.GetFileName fileStr}"
                                    let mutable releaseExecutionFenceOnExit = true

                                    try
                                        let! outcome =
                                            PluginCtxHelpers.withSubtask
                                                ctx
                                                fileStr
                                                $"analyzing {Path.GetFileName fileStr}"
                                                (async {
                                                    try
                                                        let runAnalyzers (workCt: Threading.CancellationToken) =
                                                            match slowHook with
                                                            | Some h -> h ()
                                                            | None -> ()

                                                            let sourceText = result.Source |> SourceText.ofString

                                                            // Drive the run under the timeout's token so a stuck
                                                            // analyzer is actually cancelled on expiry rather than
                                                            // orphaned holding the semaphore slot.
                                                            // A scoped path's analyzers run only on the files its
                                                            // scope admits (`analyzers.scope`).
                                                            let activeClients =
                                                                paths
                                                                |> List.filter (fun path -> admits path.Path fileStr)
                                                                |> List.map _.Client

                                                            let context =
                                                                createCliContext
                                                                    (box fileStr)
                                                                    (box sourceText)
                                                                    (box (
                                                                        FileCheckResult.requireParseResults
                                                                            "analyzers"
                                                                            result
                                                                    ))
                                                                    checkResultsObj
                                                                    typedTreeObj
                                                                    (box result.ProjectOptions)

                                                            Async.RunSynchronously(
                                                                runAnalyzersOver activeClients context,
                                                                cancellationToken = workCt
                                                            )

                                                        let outcome, actualCompletion =
                                                            runWithCancellableTimeoutTracked
                                                                analyzerTimeout
                                                                runAnalyzers

                                                        match outcome with
                                                        | WorkTimedOut after ->
                                                            // Cancellation is cooperative. A synchronous analyzer
                                                            // callback can ignore the token and keep executing after
                                                            // the wall-clock timeout. Retain this permit until that
                                                            // callback really exits; otherwise the mailbox starts the
                                                            // next file alongside it and each timeout multiplies the
                                                            // runaway analyzer work.
                                                            releaseExecutionFenceOnExit <- false

                                                            actualCompletion.ContinueWith(
                                                                (fun (_: Threading.Tasks.Task) ->
                                                                    executionFence.Release() |> ignore),
                                                                Threading.CancellationToken.None,
                                                                Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                                                                Threading.Tasks.TaskScheduler.Default
                                                            )
                                                            |> ignore

                                                            let reason = $"timed out after %d{int after.TotalSeconds}s"

                                                            error
                                                                "analyzers"
                                                                $"Analyzers TIMED OUT for %s{fileStr}: %s{reason}"

                                                            ctx.EndSubtask PrimarySubtaskKey

                                                            PluginCtxHelpers.timedOutOnFiles
                                                                ctx
                                                                "analyzers"
                                                                [ fileStr ]
                                                                reason
                                                                after

                                                            return Choice1Of3()
                                                        | WorkCompleted results ->
                                                            let entries, crashes = entriesFrom result results

                                                            crashes |> List.iter (logCrashOnce fileStr)

                                                            debug
                                                                "analyzers"
                                                                $"Analyzed %s{Path.GetFileName fileStr}: %d{entries.Length} diagnostics, %d{crashes.Length} analyzer crashes"

                                                            return Choice2Of3(entries, crashes)
                                                    // Analyzers are third-party assemblies and may
                                                    // raise anything. The broad catch keeps one buggy
                                                    // analyzer from taking down the whole pass;
                                                    // `ex.ToString()` preserves type + stack so the
                                                    // offending analyzer is diagnosable.
                                                    with ex ->
                                                        error
                                                            "analyzers"
                                                            $"Error analyzing %s{fileStr}: %s{ex.ToString()}"

                                                        return Choice3Of3(ex.ToString())
                                                })

                                        return elapsed, outcome
                                    finally
                                        if releaseExecutionFenceOnExit then
                                            executionFence.Release() |> ignore

                                        semaphore.Release() |> ignore
                                }

                            match analysisOutcome with
                            | Choice1Of3() ->
                                // Timed out — terminal status already reported. The file's
                                // previous entries stay in the ledger, but no analysis of THESE
                                // inputs completed, so it keeps no stamp: `fshw findings` reads
                                // it as missing rather than as an answer about its new bytes.
                                return
                                    { state with
                                        AnalyzedByFile = state.AnalyzedByFile |> Map.remove result.File }
                            | Choice2Of3(entries, crashes) ->
                                // completeWith must run inside this event's window so the
                                // framework writes the cache for FileChecked.
                                PluginCtxHelpers.reportOrClearFile ctx fileStr entries

                                // Replace (not merge) this file's entries so a re-check that
                                // passes drops to []; see `summarize`.
                                let updated = state.DiagnosticsByFile |> Map.add result.File entries
                                let crashesByFile = state.CrashesByFile |> Map.add result.File crashes
                                let analyzed = state.RunAnalyzed + 1

                                // AUTOMATION-1585: file the analysis box-wide (or, in shadow,
                                // compare it with the one filed). A crash says nothing about
                                // the file, only about the analyzer, so it is never filed.
                                if List.isEmpty crashes then
                                    recordBook.Settle(result, entries)

                                ctx.EndSubtask PrimarySubtaskKey

                                PluginCtxHelpers.completeWith
                                    ctx
                                    (summarizeRun analyzed updated crashesByFile)
                                    (elapsed ())

                                return
                                    { state with
                                        DiagnosticsByFile = updated
                                        CrashesByFile = crashesByFile
                                        RunAnalyzed = analyzed
                                        AnalyzedByFile = state.AnalyzedByFile |> Map.add result.File (stamp ()) }
                            | Choice3Of3 errMsg ->
                                let entries = [ ErrorEntry.error $"Analyzer crashed: %s{errMsg}" ]
                                ctx.ReportErrors fileStr entries
                                ctx.EndSubtask PrimarySubtaskKey

                                PluginCtxHelpers.completeWith
                                    ctx
                                    $"analyzer crashed on {Path.GetFileName fileStr}"
                                    (elapsed ())

                                // The file's entries are what the ledger now holds for it — the
                                // crash — so the summary and the `diagnostics` command count it,
                                // and a replay of this result leaves the same state.
                                return
                                    { state with
                                        DiagnosticsByFile = state.DiagnosticsByFile |> Map.add result.File entries
                                        CrashesByFile = state.CrashesByFile |> Map.add result.File []
                                        AnalyzedByFile = state.AnalyzedByFile |> Map.add result.File (stamp ()) }
                | Custom(AnalysisComplete(file, entries)) ->
                    // Report/clear so the gated ledger set and the summary agree, and
                    // replace this file's map entry — see `summarize`.
                    PluginCtxHelpers.reportOrClearFile ctx file entries

                    let updated = state.DiagnosticsByFile |> Map.add (AbsFilePath.create file) entries
                    let crashesByFile = state.CrashesByFile |> Map.remove (AbsFilePath.create file)
                    let analyzed = state.RunAnalyzed + 1

                    ctx.EndSubtask PrimarySubtaskKey

                    // Legacy test-driving arm: the analysis ran outside this
                    // handler, so there is no duration to swear to — Zero renders
                    // as "no timing shown", never a fabricated measurement.
                    PluginCtxHelpers.completeWith ctx (summarizeRun analyzed updated crashesByFile) TimeSpan.Zero

                    // Analyzed outside this handler, from inputs it cannot name: no stamp.
                    return
                        { state with
                            DiagnosticsByFile = updated
                            CrashesByFile = crashesByFile
                            RunAnalyzed = analyzed
                            AnalyzedByFile = state.AnalyzedByFile |> Map.remove (AbsFilePath.create file) }
                | Custom(AnalysisFailed(file, error)) ->
                    ctx.ReportErrors file [ ErrorEntry.error $"Analyzer crashed: %s{error}" ]

                    ctx.EndSubtask PrimarySubtaskKey
                    PluginCtxHelpers.completeWith ctx $"analyzer crashed on {Path.GetFileName file}" TimeSpan.Zero

                    return
                        { state with
                            AnalyzedByFile = state.AnalyzedByFile |> Map.remove (AbsFilePath.create file) }
                | _ -> return state
            }
      PrepareCommit = None
      Commands =
        [ // AUTOMATION-1816 step 2b: each sampled `sameKey` file (the request:
          // `FsHotWatch.ReferencesShadowJson.SpotCheckRequest`) analysed again on a live check, records
          // and task cache bypassed, against what this run served. Nothing analysed here is reported,
          // filed or served.
          FsHotWatch.ReferencesShadowJson.AnalyzersSpotCheckCommand,
          PluginCommand.Observe(fun _ctx (state: AnalyzersState) args ->
              async {
                  let files =
                      match
                          args
                          |> Array.tryHead
                          |> Option.bind FsHotWatch.ReferencesShadowJson.SpotCheckRequest.tryOfJson
                      with
                      | Some files -> files
                      | None ->
                          invalidArg
                              "args"
                              "expects the sampled files (FsHotWatch.ReferencesShadowJson.SpotCheckRequest)"

                  let recompute (file: string) =
                      async {
                          match! state.Records.LiveCheck file with
                          | Result.Ok live -> return analyseAgain live
                          | Result.Error reason -> return Result.Error reason
                      }

                  let cached (file: string) =
                      match repoRoot with
                      | Some root ->
                          state.DiagnosticsByFile
                          |> Map.tryFind (AbsFilePath.create (Path.Combine(root, file)))
                          |> Option.defaultValue []
                      | None -> []

                  let! outcomes = FsHotWatch.ReferencesShadowReport.SpotCheck.run files recompute cached
                  return FsHotWatch.ReferencesShadowJson.SpotCheckReply.toJson outcomes
              })
          |> PluginCommand.typed FsHotWatch.ReferencesShadowJson.SpotCheckReplySchema
          // AUTOMATION-1816 step 2b: what reuse would have handed this plugin for each servable
          // file (the request: `FsHotWatch.ReferencesShadowJson.Servable`), against what it found here.
          FsHotWatch.ReferencesShadowJson.AnalyzersCommand,
          PluginCommand.Observe(fun _ctx (state: AnalyzersState) args ->
              async {
                  let servable =
                      match
                          args
                          |> Array.tryHead
                          |> Option.bind FsHotWatch.ReferencesShadowJson.Servable.tryOfJson
                      with
                      | Some servable -> servable
                      | None ->
                          invalidArg "args" "expects the servable files (FsHotWatch.ReferencesShadowJson.Servable)"

                  let fresh (file: string) =
                      match repoRoot with
                      | Some root ->
                          state.DiagnosticsByFile
                          |> Map.tryFind (AbsFilePath.create (Path.Combine(root, file)))
                          |> Option.defaultValue []
                      | None -> []

                  return
                      FsHotWatch.ReferencesShadowJson.PluginReply.toJson (state.Records.CompareReused(servable, fresh))
              })
          |> PluginCommand.typed FsHotWatch.ReferencesShadowJson.PluginReplySchema
          "diagnostics",
          PluginCommand.Observe(fun _ctx (state: AnalyzersState) _args ->
              async {
                  let totalDiags =
                      state.DiagnosticsByFile
                      |> Map.toList
                      |> List.sumBy (fun (_, entries) -> entries.Length)

                  return
                      AnalyzerReplies.Diagnostics.serialize
                          { Analyzers = state.LoadedCount
                            Files = state.DiagnosticsByFile.Count
                            Diagnostics = totalDiags }
              })
          |> PluginCommand.typed AnalyzerReplies.DiagnosticsSchema
          // `fshw findings`: every stamped analysis with its entries, the files the current
          // model says must be accounted for, and the analyzer set on disk NOW — read, not
          // reloaded, so observing changes nothing the next analysis will see.
          FsHotWatch.Analyzers.AnalyzerFindings.CommandName,
          PluginCommand.Observe(fun ctx (state: AnalyzersState) _args ->
              async {
                  let generation, expected =
                      match ctx.ProjectGraph.ObserveCheckableFiles() with
                      | Some(generation, files) ->
                          Some generation,
                          files
                          |> Seq.map AbsFilePath.value
                          |> Seq.filter (FsHotWatch.PathFilter.isOutsideRepoScoped repoRoot >> not)
                          |> Seq.sort
                          |> Seq.toList
                      | None -> None, []

                  let onDisk = snapshotAnalyzerSet repoRoot knownNonAnalyzerPrefixes analyzerPaths

                  return
                      FsHotWatch.Analyzers.AnalyzerFindings.serializeReply
                          { ModelGeneration = generation
                            Expected = expected
                            AnalyzerSet = onDisk.Inputs |> Result.mapError describeRefusals
                            FailOnSeverity = failOnSeverity
                            ScopeRoot = repoRoot
                            AnalyzerCount = state.LoadedCount
                            Files =
                              state.AnalyzedByFile
                              |> Map.toList
                              |> List.map (fun (file, analyzed) ->
                                  { File = AbsFilePath.value file
                                    Analyzed = analyzed
                                    Entries = state.DiagnosticsByFile |> Map.tryFind file |> Option.defaultValue [] }) }
              })
          |> PluginCommand.typed FsHotWatch.Analyzers.AnalyzerFindings.ReplySchema ]
      Subscriptions = Set.ofList [ SubscribeFileChecked ]
      CacheKey =
        // pure-content cache key: the analyzer set's identity and failure threshold, the
        // config files the analyzers discover, the file, its source, the shape of what its
        // check resolved in other files, and its fcs-signature.
        // REPO-RELATIVE, like every other path in this key: an analyzer directory
        // inside the repository (`analyzers/`, the usual layout) named absolutely made
        // the key workspace-specific for no analytical reason. The CONTENT of the
        // assemblies is what decides the verdict, and that is the next slot down.
        // A scope decides which analyzers run on a file, so it is part of the set's
        // identity; an unscoped config keys exactly as it did before scopes existed.
        let scopeDescription =
            scopes
            |> Map.toList
            |> List.map (fun (path, scope) ->
                let kind, globs =
                    match scope with
                    | Include globs -> "include", globs
                    | Exclude globs -> "exclude", globs

                sprintf "%s=%s:%s" (FsHotWatch.CachePathIdentity.keyOf repoRoot path) kind (String.concat "," globs))
            |> List.sort

        let analyzerPathsHash =
            FsHotWatch.CheckCache.sha256Hex (
                String.concat
                    "|"
                    ((analyzerPaths
                      |> List.map (FsHotWatch.CachePathIdentity.keyOf repoRoot)
                      |> List.sort)
                     @ scopeDescription)
            )

        // The present config files of a file's chain, by repo-relative path and content —
        // the digest `fshw findings` compares a file's stamp with.
        let analyzerConfigHash = FsHotWatch.Analyzers.AnalyzerFindings.configDigestOf

        // The dispatch batch the analyzer set was last read in (`DispatchBatch`). Reading it
        // hashes every analyzer DLL, which was most of a cache replay: a restart replaying
        // thousands of files read the same bytes once per file (AUTOMATION-1437).
        let mutable setReadIn = FsHotWatch.PluginFramework.DispatchBatchScope.Outside

        let cacheKey (event: PluginEvent<AnalyzersMsg>) : ContentHash option =
            countPendingReplay (
                match event with
                | FileChecked result -> box result
                | _ -> null
            )

            match event with
            | FileChecked result ->
                let file = AbsFilePath.value result.File

                // The key is computed once per event on the plugin's own loop, before
                // the lookup and the run, so refreshing here is what makes the entry
                // looked up and the analyzers that run describe the same set on disk —
                // and, for a config edit, analyzers loaded since it. Within one dispatch
                // batch the set is read once: the events after the first say they reused
                // that read, and a miss among them is keyed afresh before it runs.
                let scope = FsHotWatch.PluginFramework.DispatchBatch.Current

                let readInThisBatch =
                    match scope with
                    | FsHotWatch.PluginFramework.DispatchBatchScope.InBatch _ -> scope = Volatile.Read(&setReadIn)
                    | FsHotWatch.PluginFramework.DispatchBatchScope.Outside -> false

                if readInThisBatch then
                    FsHotWatch.PluginFramework.DispatchBatch.Reuse()
                else
                    refreshAnalyzerSet ()
                    Volatile.Write(&setReadIn, scope)

                let chain = refreshConfigs file

                let key =
                    // A set that cannot run analyses nothing, so it files and replays nothing:
                    // every event reaches `Update`, which reports why.
                    match (Volatile.Read(&snapshot)).Inputs, readiness () with
                    | Result.Error _, _
                    | _, SetReadiness.CannotRun _ -> None
                    | Result.Ok analyzerInputs, SetReadiness.Ready _ ->
                        Volatile.Write(&replayPending, box result)
                        let configDigest = analyzerConfigHash chain
                        // A hit on this key replays the analysis it names; its stamp is this.
                        stamps.Put(file, Some analyzerInputs, configDigest)

                        // A shape that cannot be described leaves no key: the analyzers
                        // run and nothing is read from or written to the cache.
                        FsHotWatch.CacheInputs.usedSignaturesHash repoRoot result.ProjectOptions result.CheckResults
                        |> Option.map (fun usedSignatures ->
                            let fileIdentity = FsHotWatch.CachePathIdentity.keyOf repoRoot file
                            let fcsSignature = FsHotWatch.CheckCache.fcsCheckSignature result
                            let threshold = DiagnosticSeverity.toString failOnSeverity

                            // AUTOMATION-1585: the same analysis as a box-wide record, keyed
                            // by the task key's terms plus the checker build and the project
                            // options, so a replay is exactly the analysis its key names.
                            match records, repoRoot with
                            | Some wiring, Some root when recordBook.Active ->
                                let parts: AnalyzeRecords.KeyParts =
                                    { RecordSchema = AnalyzeRecords.AnalyzeRecordSchema
                                      Checker = host.Checker
                                      AnalyzerSdk = host.AnalyzerSdk
                                      Toolchain = wiring.Toolchain
                                      Options = AnalyzeRecords.optionsHashOf root result.ProjectOptions
                                      AnalyzerPaths = analyzerPathsHash
                                      AnalyzerInputs = analyzerInputs
                                      FailOnSeverity = threshold
                                      AnalyzerConfig = configDigest
                                      File = fileIdentity
                                      Source = FsHotWatch.ContentHash.ofText result.Source
                                      UsedSignatures = usedSignatures
                                      FcsSignature = fcsSignature }

                                recordBook.KeepParts(result, parts)
                                let recordKey = AnalyzeRecords.keyWith parts
                                recordBook.Put(result, Some recordKey)
                            | _ -> ()

                            let terms =
                                [ "analyzer-paths", analyzerPathsHash
                                  "analyzer-inputs", analyzerInputs
                                  // Entries are stored AFTER promotion, so the same finding is
                                  // a failure under one threshold and a pass under another.
                                  "fail-on-severity", threshold
                                  "analyzer-config", configDigest
                                  "file", fileIdentity
                                  "source", result.Source
                                  // A typed analyzer sees the types this file resolved in
                                  // other files; its own diagnostics do not move when one
                                  // changes shape and the file still compiles.
                                  "used-signatures", usedSignatures
                                  // Typed analyzers can read the file's own diagnostics.
                                  "fcs-signature", fcsSignature ]

                            // AUTOMATION-1636: the same analysis as a Need trace, compared
                            // with today's key in shadow. It never changes the key below.
                            let repoFile =
                                repoRoot
                                |> Option.bind (fun root ->
                                    match FsHotWatch.CachePathIdentity.ofPath root file with
                                    | FsHotWatch.CachePathIdentity.RepoRelative relative ->
                                        FsHotWatch.Core.RepoRelativePath.parse relative
                                        |> Result.toOption
                                        |> Option.map (fun parsed -> root, parsed)
                                    | FsHotWatch.CachePathIdentity.ExternalAbsolute _ -> None)

                            match repoFile with
                            | Some(root, file) ->
                                // Guarded: whatever the shadow throws is logged, never raised.
                                shadow.Guard(
                                    file,
                                    fun () ->
                                        let inputs: AnalyzeNeeds.AnalysisInputs =
                                            { File = file
                                              Source = result.Source
                                              FcsSignature = fcsSignature
                                              UsedSignatures = usedSignatures
                                              Options = AnalyzeRecords.optionsHashOf root result.ProjectOptions
                                              AnalyzerPaths = analyzerPathsHash
                                              AnalyzerInputs = analyzerInputs
                                              AnalyzerConfig = configDigest
                                              FailOnSeverity = threshold
                                              Checker = host.Checker
                                              AnalyzerSdk = host.AnalyzerSdk }

                                        AnalyzeNeeds.observe oracles inputs (AnalyzerHost.keyTerms host @ terms)
                                )
                            | None -> ()

                            taskKeyWith host terms)

                // No task key, no record key: nothing is read or filed for this result.
                if key.IsNone then
                    recordBook.Put(result, None)

                key
            | _ -> None

        Some(fun _state event -> cacheKey event)
      Teardown =
        Some(fun () ->
            // Cancellation is cooperative. Do not dispose tokens/semaphores while
            // a token-ignoring synchronous analyzer may still be unwinding: its
            // completion continuation owns the retained execution-fence permit.
            // These small managed objects become collectible with the handler.
            cts.Cancel()
            // A handler replaced by a config reload must not keep its analyzers loaded.
            // Unloading is cooperative too: a still-running analyzer keeps its context
            // alive until it returns.
            AnalyzerLoad.loadedPaths (Volatile.Read(&loaded))
            |> List.iter AnalyzerLoad.unload) }

/// `createShadowedWithSeams` with this process's shadow: disagreements logged at warning
/// under the `analyzers` tag, the oracles answered live for the repository.
let internal createHostedWithSeams
    (host: AnalyzerHost)
    (records: FsHotWatch.Analyzers.AnalyzeRecords.Wiring option)
    (repoRoot: string option)
    (analyzerPaths: string list)
    (scopes: Map<string, AnalyzerScope>)
    (timeoutSec: int option)
    (failOnSeverity: DiagnosticSeverity)
    (slowHook: (unit -> unit) option)
    (runAnalyzersOver: AnalyzerRunner)
    : PluginHandler<AnalyzersState, AnalyzersMsg> =
    let root = repoRoot |> Option.defaultWith Directory.GetCurrentDirectory

    createShadowedWithSeams
        (AnalyzeNeeds.Shadow(warn "analyzers"))
        (AnalyzeNeeds.liveOracles (fun () -> FsHotWatch.DotnetToolchain.identity root) root)
        host
        records
        repoRoot
        analyzerPaths
        scopes
        timeoutSec
        failOnSeverity
        slowHook
        runAnalyzersOver

/// `createHostedWithSeams` under this process's host (`AnalyzerHost.current`), filing each
/// analysis as `records` says (AUTOMATION-1585).
let internal createRecordedWithSeams
    (records: FsHotWatch.Analyzers.AnalyzeRecords.Wiring option)
    (repoRoot: string option)
    (analyzerPaths: string list)
    (scopes: Map<string, AnalyzerScope>)
    (timeoutSec: int option)
    (failOnSeverity: DiagnosticSeverity)
    (slowHook: (unit -> unit) option)
    (runAnalyzersOver: AnalyzerRunner)
    : PluginHandler<AnalyzersState, AnalyzersMsg> =
    createHostedWithSeams
        AnalyzerHost.current
        records
        repoRoot
        analyzerPaths
        scopes
        timeoutSec
        failOnSeverity
        slowHook
        runAnalyzersOver

/// `createRecordedWithSeams` with no analyze records.
let internal createScopedWithSeams
    (repoRoot: string option)
    (analyzerPaths: string list)
    (scopes: Map<string, AnalyzerScope>)
    (timeoutSec: int option)
    (failOnSeverity: DiagnosticSeverity)
    (slowHook: (unit -> unit) option)
    (runAnalyzersOver: AnalyzerRunner)
    : PluginHandler<AnalyzersState, AnalyzersMsg> =
    createRecordedWithSeams None repoRoot analyzerPaths scopes timeoutSec failOnSeverity slowHook runAnalyzersOver

/// `createScopedWithSeams` with no scope: every analyzer runs on every file.
let internal createWithSeams
    (repoRoot: string option)
    (analyzerPaths: string list)
    (timeoutSec: int option)
    (failOnSeverity: DiagnosticSeverity)
    (slowHook: (unit -> unit) option)
    (runAnalyzersOver: AnalyzerRunner)
    : PluginHandler<AnalyzersState, AnalyzersMsg> =
    createScopedWithSeams repoRoot analyzerPaths Map.empty timeoutSec failOnSeverity slowHook runAnalyzersOver

/// Creates a framework plugin handler that hosts F# analyzers in-process
/// using the warm checker's results. Per-event work is bounded by
/// `runWithCancellableTimeout`; on expiry the run is recorded as `TimedOut` and
/// the in-flight analyzer is cancelled rather than left holding its slot.
let create
    (repoRoot: string option)
    (analyzerPaths: string list)
    (timeoutSec: int option)
    (failOnSeverity: DiagnosticSeverity)
    : PluginHandler<AnalyzersState, AnalyzersMsg> =
    createWithSeams repoRoot analyzerPaths timeoutSec failOnSeverity None runSafely

/// `create`, with `analyzers.scope`: each configured path's analyzers run only on the files
/// its scope admits (keyed by the same, absolute, path).
let createScoped
    (repoRoot: string option)
    (analyzerPaths: string list)
    (scopes: Map<string, AnalyzerScope>)
    (timeoutSec: int option)
    (failOnSeverity: DiagnosticSeverity)
    : PluginHandler<AnalyzersState, AnalyzersMsg> =
    createScopedWithSeams repoRoot analyzerPaths scopes timeoutSec failOnSeverity None runSafely

/// `createScoped`, filing each analysis as an `analyze` record in `records`' store and,
/// as its mode says, answering from them (AUTOMATION-1585).
let createRecorded
    (records: FsHotWatch.Analyzers.AnalyzeRecords.Wiring option)
    (repoRoot: string option)
    (analyzerPaths: string list)
    (scopes: Map<string, AnalyzerScope>)
    (timeoutSec: int option)
    (failOnSeverity: DiagnosticSeverity)
    : PluginHandler<AnalyzersState, AnalyzersMsg> =
    createRecordedWithSeams records repoRoot analyzerPaths scopes timeoutSec failOnSeverity None runSafely

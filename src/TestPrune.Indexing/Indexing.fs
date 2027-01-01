/// Builds a repository's symbol index, `.test-prune.db`: every project under src/ and tests/,
/// analysed from source, without an fshw daemon. `test-prune-traces index` is its command.
module TestPrune.Indexing

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open FSharp.Compiler.CodeAnalysis
open TestPrune.AstAnalyzer
open TestPrune.AuditSink
open TestPrune.Database
open TestPrune.Domain
open TestPrune.Ports
open TestPrune.ProjectLoader

/// Walk up from startDir looking for .jj or .git directory.
let findRepoRoot (startDir: string) : string option =
    let rec walk (dir: string) =
        if
            Directory.Exists(Path.Combine(dir, ".jj"))
            || Directory.Exists(Path.Combine(dir, ".git"))
        then
            Some dir
        else
            let parent = Directory.GetParent(dir)

            if isNull parent then None else walk parent.FullName

    walk startDir

/// Discover all .fsproj files in src/ and tests/ directories.
///
/// Build output is pruned by SafeWalk during traversal (bin/ and obj/ subtrees
/// are never entered), so there is no post-filter here: the walker owns that
/// concern. A caller-side "/bin/"-substring filter would be dead code.
let findProjectFiles (repoRoot: string) : string list =
    [ "src"; "tests" ]
    |> List.collect (fun dir ->
        let fullDir = Path.Combine(repoRoot, dir)

        if Directory.Exists(fullDir) then
            SafeWalk.enumerateFiles "*.fsproj" fullDir
        else
            [])

/// Builds the solution. Returns exit code (0 = success).
type BuildRunner = string -> int

/// Gets FSharpProjectOptions for a project file.
type ProjectOptionsProvider = FSharpChecker -> string -> FSharpProjectOptions

/// Compute a cache key for a single source file based on path, size, and modification time.
let computeFileKey (filePath: string) : string =
    let info = FileInfo(filePath)
    let mtime = info.LastWriteTimeUtc.ToString("o")
    $"%s{filePath}:%d{info.Length}:%s{mtime}"

/// Compute a fingerprint for a project's source files based on paths, sizes, and modification times.
let computeProjectHash (sourceFiles: string list) : string =
    let entries =
        sourceFiles
        |> List.map FileInfo
        |> List.filter (fun fi -> fi.Exists)
        |> List.sortBy (fun fi -> fi.FullName)
        |> List.map (fun fi ->
            let mtime = fi.LastWriteTimeUtc.ToString("o")
            $"%s{fi.FullName}:%d{fi.Length}:%s{mtime}")

    let combined = String.concat "\n" entries
    let bytes = SHA256.HashData(Encoding.UTF8.GetBytes(combined))
    Convert.ToHexStringLower(bytes)

/// Create an FSharpChecker configured for TestPrune indexing.
/// Callers can reuse a single instance across multiple index runs to benefit
/// from FCS's internal IncrementalBuilder caches.
let createChecker () =
    FSharpChecker.Create(
        projectCacheSize = 200,
        keepAssemblyContents = true,
        keepAllBackgroundResolutions = true,
        parallelReferenceResolution = true,
        useTransparentCompiler = true
    )

/// Outcome of walking a project's files. `AllFilesCached` means every file hit the
/// file-level cache and nothing needs writing back; `Analyzed` means at least one
/// file was re-analyzed and `Results` must be persisted. The count is part of the
/// `Analyzed` case so "analyzed > 0" and "have Results" cannot disagree.
///
/// `Results` holds ONE `AnalysisResult` PER SOURCE FILE, never a per-project merge:
/// `Database.RebuildProjects` credits each fact to the file whose result carried it.
type AnalysisOutcome =
    | AllFilesCached
    | Analyzed of Results: AnalysisResult list * Count: int

type IndexedData =
    { Outcome: AnalysisOutcome
      FileKeys: (string * string) list
      ProjectKey: string * string
      SymbolCount: int
      DepCount: int
      TestCount: int
      SkippedFiles: int
      TotalFiles: int }

type ProjectOutcome =
    | Cached of totalFiles: int
    | Indexed of IndexedData
    | Failed

type ProjectResult =
    { ProjectName: string
      ProjectPath: string
      Outcome: ProjectOutcome
      Events: AnalysisEvent list }

exception private ProjectAnalysisFailedException of file: string * message: string

exception private ProjectOptionsEmptyException of message: string

/// `indexProject`'s fold over one project's source files, in compile order. The lists
/// are built newest first and reversed once the fold ends.
type private FileFold =
    {
        NextIndex: int
        AnalyzedCount: int
        /// The compile-order index of the first file that was re-analyzed: every later
        /// file is re-analyzed too, since its symbols may resolve against the changed one.
        FirstChangedAt: int option
        KeysOfAnalyzed: (string * string) list
        SkippedCount: int
        FileEvents: AnalysisEvent list
        FileResults: AnalysisResult list
    }

/// The index command's fold over every project's result: what is persisted and reported.
type private IndexTotals =
    { AllResults: AnalysisResult list
      AllFileKeys: (string * string) list
      AllProjectKeys: (string * string) list
      SymbolTotal: int
      DepTotal: int
      TestTotal: int
      SkippedProjects: int
      SkippedFileTotal: int }

/// Reconcile a project's static `<Compile Include>` list with the source files of its
/// LOADED project options — MSBuild's evaluated compile list, conditions applied.
/// A static item whose `Condition` excluded it is absent from the evaluated list and is
/// neither analyzed nor handed to the checker, which does not know it and would fail the
/// whole project. Returns (the files to analyze, in compile order and spelled as the
/// project options spell them; the static items the evaluation excluded).
let private evaluatedCompileFiles
    (compileFiles: string list)
    (evaluatedSources: string array)
    : string list * string list =
    let normalize (path: string) = Path.GetFullPath path

    let evaluatedByPath =
        evaluatedSources
        |> Array.map (fun source -> normalize source, source)
        |> Array.distinctBy fst
        |> Map.ofArray

    let kept, excluded =
        compileFiles
        |> List.partition (fun file -> evaluatedByPath.ContainsKey(normalize file))

    kept |> List.map (fun file -> evaluatedByPath[normalize file]), excluded

/// Sort project infos into topological levels based on project references.
let topoLevels
    (projectPathSet: Set<string>)
    (projectInfos: (string * string list * string list) list)
    : (string * string list * string list) list list =
    let rec loop remaining (processedSet: Set<string>) =
        if remaining |> List.isEmpty then
            []
        else
            let ready, blocked =
                remaining
                |> List.partition (fun (_, _, refs) ->
                    refs |> List.filter projectPathSet.Contains |> List.forall processedSet.Contains)

            if ready.IsEmpty then
                [ remaining ]
            else
                let newSet = ready |> List.fold (fun s (p, _, _) -> Set.add p s) processedSet

                ready :: loop blocked newSet

    loop projectInfos Set.empty

/// Index a single project, returning its analysis results.
let indexProject
    (repoRoot: string)
    (store: SymbolStore)
    (getOptions: ProjectOptionsProvider)
    (checker: FSharpChecker)
    (reindexedSet: Set<string>)
    (forceFullReindex: bool)
    (fsprojPath: string, compileFiles: string list, projectRefs: string list)
    : ProjectResult =
    let projName = Path.GetFileNameWithoutExtension(fsprojPath)

    try
        // The project is evaluated before its key is computed, and the key hashes the
        // EVALUATED compile list. An MSBuild condition can flip with no file changing
        // (a sibling checkout appearing), and only evaluation sees it; a key over the
        // static list kept a stale index (AUTOMATION-1427). Evaluation is a design-time
        // build, small next to the `dotnet build` every index run starts with.
        let projOptions = getOptions checker fsprojPath

        let filesToAnalyze, excludedFiles =
            evaluatedCompileFiles compileFiles projOptions.SourceFiles

        let hash = computeProjectHash filesToAnalyze

        // A file's edges resolve against the projects it references, so a changed dependency
        // re-analyzes every file here, not only the project-level hit: a per-file cache entry
        // is keyed on the file alone and would serve edges to symbols that are gone.
        let depReindexed = projectRefs |> List.exists reindexedSet.Contains

        match store.GetProjectKey(projName) with
        | Some stored when stored = hash && not depReindexed && not forceFullReindex ->
            eprintfn $"  %s{projName}: unchanged, skipping"

            { ProjectName = projName
              ProjectPath = fsprojPath
              Outcome = Cached compileFiles.Length
              Events = [ ProjectCacheHitEvent projName ] }
        | _ ->
            if not excludedFiles.IsEmpty then
                let names =
                    excludedFiles
                    |> List.map (fun f -> Path.GetRelativePath(repoRoot, f).Replace('\\', '/'))
                    |> String.concat ", "

                eprintfn
                    $"  %s{projName}: %d{excludedFiles.Length} compile item(s) excluded by the evaluated project (MSBuild condition), not analyzed: %s{names}"

            if filesToAnalyze.IsEmpty && compileFiles |> List.exists File.Exists then
                raise (
                    ProjectOptionsEmptyException
                        $"the loaded project lists none of its %d{compileFiles.Length} compile item(s) as a source file"
                )

            let projSnapshot =
                lazy (createProjectSnapshot projOptions |> Async.RunSynchronously)

            let analyzeFile (sourceFile: string) =
                try
                    let source = File.ReadAllText(sourceFile)

                    analyzeSourceWithSnapshot checker sourceFile source (projSnapshot.Force()) projName
                    |> Async.RunSynchronously
                with ex ->
                    Error ex.Message

            let cachedResult (relPath: string) : AnalysisResult =
                { Symbols = store.GetSymbolsInFile(relPath)
                  Dependencies = store.GetDependenciesFromFile(relPath)
                  TestMethods = store.GetTestMethodsInFile(relPath)
                  // The rebuild deletes this file's attribute rows before writing what
                  // it is handed, so a cached result must carry them (AUTOMATION-1453).
                  Attributes = store.GetAttributesInFile(relPath)
                  ParentLinks = store.GetParentLinksInFile(relPath)
                  Diagnostics = AnalysisDiagnostics.Zero }

            let analyzedResult (acc: FileFold) (relPath: string) (fileKey: string) (result: AnalysisResult) =
                let symbols = normalizeSymbolPaths repoRoot result.Symbols

                if result.Diagnostics.DroppedEdges > 0 then
                    eprintfn
                        $"    %s{relPath}: %d{result.Diagnostics.DroppedEdges} dropped edges (findEnclosing returned None)"

                { acc with
                    NextIndex = acc.NextIndex + 1
                    AnalyzedCount = acc.AnalyzedCount + 1
                    FirstChangedAt = acc.FirstChangedAt |> Option.orElse (Some acc.NextIndex)
                    KeysOfAnalyzed = (relPath, fileKey) :: acc.KeysOfAnalyzed
                    FileEvents =
                        FileAnalyzedEvent(
                            relPath,
                            symbols.Length,
                            result.Dependencies.Length,
                            result.TestMethods.Length
                        )
                        :: acc.FileEvents
                    FileResults = { result with Symbols = symbols } :: acc.FileResults }

            let step (acc: FileFold) (sourceFile: string) : FileFold =
                if not (File.Exists(sourceFile)) then
                    { acc with
                        NextIndex = acc.NextIndex + 1 }
                else
                    let relPath = Path.GetRelativePath(repoRoot, sourceFile).Replace('\\', '/')

                    let fileKey = computeFileKey sourceFile

                    let forcedByCompilationOrder =
                        match acc.FirstChangedAt with
                        | Some firstIdx when acc.NextIndex > firstIdx -> true
                        | _ -> false

                    let cached =
                        not forceFullReindex
                        && not depReindexed
                        && not forcedByCompilationOrder
                        && match store.GetFileKey(relPath) with
                           | Some stored when stored = fileKey -> true
                           | _ -> false

                    if cached then
                        { acc with
                            NextIndex = acc.NextIndex + 1
                            SkippedCount = acc.SkippedCount + 1
                            FileEvents = FileCacheHitEvent(relPath, "file unchanged") :: acc.FileEvents
                            FileResults = cachedResult relPath :: acc.FileResults }
                    else
                        match analyzeFile sourceFile with
                        | Ok result -> analyzedResult acc relPath fileKey result
                        | Error msg -> raise (ProjectAnalysisFailedException(relPath, msg))

            let finalAcc =
                filesToAnalyze
                |> List.fold
                    step
                    { NextIndex = 0
                      AnalyzedCount = 0
                      FirstChangedAt = None
                      KeysOfAnalyzed = []
                      SkippedCount = 0
                      FileEvents = []
                      FileResults = [] }

            let analyzedFiles = finalAcc.AnalyzedCount
            let localFileKeys = finalAcc.KeysOfAnalyzed
            let localSkippedFiles = finalAcc.SkippedCount
            let localEvents = finalAcc.FileEvents

            let results = finalAcc.FileResults |> List.rev

            let symbolCount = results |> List.sumBy _.Symbols.Length
            let depCount = results |> List.sumBy _.Dependencies.Length
            let testCount = results |> List.sumBy _.TestMethods.Length

            let fileCount = filesToAnalyze.Length

            eprintfn
                $"  %s{projName}: %d{symbolCount} symbols, %d{depCount} deps, %d{testCount} tests (%d{analyzedFiles}/%d{fileCount} files analyzed)"

            let allEvents =
                (ProjectIndexedEvent(projName, fileCount) :: localEvents) |> List.rev

            { ProjectName = projName
              ProjectPath = fsprojPath
              Outcome =
                Indexed
                    { Outcome =
                        if analyzedFiles > 0 then
                            Analyzed(results, analyzedFiles)
                        else
                            AllFilesCached
                      FileKeys = localFileKeys |> List.rev
                      ProjectKey = (projName, hash)
                      SymbolCount = symbolCount
                      DepCount = depCount
                      TestCount = testCount
                      SkippedFiles = localSkippedFiles
                      TotalFiles = fileCount }
              Events = allEvents }
    with ex ->
        match ex with
        | ProjectAnalysisFailedException(file, message) ->
            eprintfn $"  Error analyzing %s{file} (project %s{projName}): %s{message}"
        | ProjectOptionsEmptyException message -> eprintfn $"  Error loading %s{projName}: %s{message}"
        | _ -> eprintfn $"  Error processing %s{projName}: %s{ex.Message}"

        { ProjectName = projName
          ProjectPath = fsprojPath
          Outcome = Failed
          Events = [] }

/// Run the index command with injectable build runner and project options provider.
let internal runOwnedIndexWith
    (buildRunner: BuildRunner)
    (getOptions: ProjectOptionsProvider)
    (repoRoot: string)
    (checker: FSharpChecker)
    (parallelism: int)
    (auditSink: AuditSink)
    : int =
    let dbPath = Path.Combine(repoRoot, ".test-prune.db")
    let db = Database.create dbPath
    let store = toSymbolStore db
    let sink = toSymbolSink db
    let recoveringIncompleteIndex = db.IsIndexIncomplete()

    // Set before build or analysis begins. A crash or early return must leave selection
    // fail-closed; only final successful persistence below clears this marker.
    let indexAttemptToken = db.MarkIndexIncomplete()

    let projectFiles = findProjectFiles repoRoot
    eprintfn $"Found %d{projectFiles.Length} projects"

    eprintfn "Building projects..."
    let buildExitCode = buildRunner repoRoot

    if buildExitCode <> 0 then
        eprintfn "Build failed — cannot index"
        1
    else
        let projectInfos, parseFailures =
            projectFiles
            |> List.fold
                (fun (infos, failures) fsprojPath ->
                    try
                        let fullPath = Path.GetFullPath(fsprojPath)
                        let compileFiles, projectRefs = parseProjectFile fsprojPath
                        ((fullPath, compileFiles, projectRefs) :: infos, failures)
                    with ex ->
                        eprintfn $"  Error parsing %s{fsprojPath}: %s{ex.Message}"
                        (infos, fsprojPath :: failures))
                ([], [])

        let projectInfos = List.rev projectInfos

        let projectPathSet = projectInfos |> List.map (fun (p, _, _) -> p) |> Set.ofList

        let levels = topoLevels projectPathSet projectInfos

        auditSink.Post(timestamp (IndexStartedEvent projectInfos.Length))

        let mutable allProjectResults = []
        let mutable reindexedSet = Set.empty

        for level in levels do
            let levelResults =
                if level.Length = 1 then
                    [ indexProject repoRoot store getOptions checker reindexedSet recoveringIncompleteIndex level.Head ]
                else
                    level
                    |> List.map (fun proj ->
                        async {
                            return
                                indexProject
                                    repoRoot
                                    store
                                    getOptions
                                    checker
                                    reindexedSet
                                    recoveringIncompleteIndex
                                    proj
                        })
                    |> fun tasks -> Async.Parallel(tasks, maxDegreeOfParallelism = parallelism)
                    |> Async.RunSynchronously
                    |> Array.toList

            for r in levelResults do
                for event in r.Events do
                    auditSink.Post(timestamp event)

            let newReindexed =
                levelResults
                |> List.choose (fun r ->
                    match r.Outcome with
                    | Indexed _ -> Some r.ProjectPath
                    | Cached _
                    | Failed -> None)
                |> Set.ofList

            reindexedSet <- Set.union reindexedSet newReindexed
            allProjectResults <- levelResults :: allProjectResults

        let allProjectResults = allProjectResults |> List.rev |> List.collect id

        let failedProjects =
            allProjectResults
            |> List.filter (fun result ->
                match result.Outcome with
                | Failed -> true
                | Cached _
                | Indexed _ -> false)

        let totals =
            allProjectResults
            |> List.fold
                (fun (acc: IndexTotals) r ->
                    match r.Outcome with
                    | Indexed d ->
                        { AllResults =
                            match d.Outcome with
                            | Analyzed(perFile, _) -> List.rev perFile @ acc.AllResults
                            | AllFilesCached -> acc.AllResults
                          AllFileKeys = d.FileKeys @ acc.AllFileKeys
                          AllProjectKeys = d.ProjectKey :: acc.AllProjectKeys
                          SymbolTotal = acc.SymbolTotal + d.SymbolCount
                          DepTotal = acc.DepTotal + d.DepCount
                          TestTotal = acc.TestTotal + d.TestCount
                          SkippedProjects = acc.SkippedProjects
                          SkippedFileTotal = acc.SkippedFileTotal + d.SkippedFiles }
                    | Cached _ ->
                        { acc with
                            SkippedProjects = acc.SkippedProjects + 1 }
                    | Failed -> acc)
                { AllResults = []
                  AllFileKeys = []
                  AllProjectKeys = []
                  SymbolTotal = 0
                  DepTotal = 0
                  TestTotal = 0
                  SkippedProjects = 0
                  SkippedFileTotal = 0 }

        let allFileKeys = totals.AllFileKeys
        let allProjectKeys = totals.AllProjectKeys
        let totalSymbols = totals.SymbolTotal
        let totalDeps = totals.DepTotal
        let totalTests = totals.TestTotal
        let skippedProjects = totals.SkippedProjects
        let skippedFiles = totals.SkippedFileTotal

        let allResults = totals.AllResults |> List.rev

        if not allResults.IsEmpty then
            sink.RebuildProjects
                allResults
                { FileKeys = allFileKeys
                  ProjectKeys = allProjectKeys }

        eprintfn $"Indexed %d{totalSymbols} symbols, %d{totalDeps} dependencies, %d{totalTests} test methods"

        let totalDroppedEdges =
            allResults |> List.sumBy (fun r -> r.Diagnostics.DroppedEdges)

        let totalFilteredSymbols =
            allResults |> List.sumBy (fun r -> r.Diagnostics.FilteredSymbols)

        if totalDroppedEdges > 0 then
            eprintfn $"Warning: %d{totalDroppedEdges} dependency edge(s) dropped (no enclosing binding found)"

        if totalFilteredSymbols > 0 then
            let totalDefs = allResults |> List.sumBy (fun r -> r.Diagnostics.TotalDefinitions)

            eprintfn
                $"Filtered %d{totalFilteredSymbols}/%d{totalDefs} local symbol(s) (not module-level or type member)"

        if skippedProjects > 0 then
            eprintfn $"Skipped %d{skippedProjects} unchanged project(s)"

        if skippedFiles > 0 then
            eprintfn $"Skipped %d{skippedFiles} unchanged file(s)"

        if failedProjects.IsEmpty && parseFailures.IsEmpty then
            if db.CompleteIndex indexAttemptToken then
                auditSink.Post(timestamp (IndexCompletedEvent(totalSymbols, totalDeps, totalTests)))
                0
            else
                eprintfn "Index attempt was superseded by a concurrent index; selection remains fail-closed"
                1
        else
            let names = failedProjects |> List.map _.ProjectName |> String.concat ", "

            eprintfn $"Indexing failed for %d{failedProjects.Length + parseFailures.Length} project(s): %s{names}"

            1

/// Run one index attempt at a time. Graph persistence spans several SQLite
/// transactions, so the process-wide file lease is the ownership boundary: a later
/// attempt cannot publish or complete while an older attempt is still writing.
let internal withIndexLease (repoRoot: string) (runOwned: unit -> int) : int =
    let lockPath = Path.Combine(repoRoot, ".test-prune.index.lock")

    let lease =
        try
            Some(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        with :? IOException ->
            None

    match lease with
    | None ->
        eprintfn "Another index attempt is already running; selection remains fail-closed"
        1
    | Some indexLease ->
        use _indexLease = indexLease
        runOwned ()

let runIndexWith
    (buildRunner: BuildRunner)
    (getOptions: ProjectOptionsProvider)
    (repoRoot: string)
    (checker: FSharpChecker)
    (parallelism: int)
    (auditSink: AuditSink)
    : int =
    withIndexLease repoRoot (fun () -> runOwnedIndexWith buildRunner getOptions repoRoot checker parallelism auditSink)

let private buildTimeoutMs = 600_000

/// Default build runner: runs `dotnet build` on the solution with a 10-minute timeout.
/// Reads stdout and stderr asynchronously to avoid deadlock when buffers fill.
let dotnetBuildRunner: BuildRunner =
    fun (repoRoot: string) ->
        let slnFiles =
            [| "*.slnx"; "*.sln" |]
            |> Array.collect (fun pattern -> Directory.GetFiles(repoRoot, pattern))

        let slnPath = if slnFiles.Length > 0 then slnFiles.[0] else repoRoot

        let buildPsi = ProcessStartInfo("dotnet", $"build \"%s{slnPath}\" -v quiet")
        buildPsi.UseShellExecute <- false
        buildPsi.RedirectStandardOutput <- true
        buildPsi.RedirectStandardError <- true

        use buildProc = Process.Start(buildPsi)
        let sw = Stopwatch.StartNew()

        // Read async to avoid deadlock if a buffer fills while waiting for the other.
        let stdoutTask = buildProc.StandardOutput.ReadToEndAsync()
        let stderrTask = buildProc.StandardError.ReadToEndAsync()

        let completed = buildProc.WaitForExit(buildTimeoutMs)

        if not completed then
            buildProc.Kill(entireProcessTree = true)
            eprintfn $"Build timed out after {buildTimeoutMs / 60_000} minutes — aborting index"
            1
        else
            // Bound the post-exit drain: `dotnet build` spawns MSBuild-worker / VBCSCompiler
            // grandchildren that inherit stdout and can outlive the direct build process,
            // wedging an unbounded read forever. The verdict here is the EXIT CODE, so a
            // drain-timeout keeps the same exit-code path with the partial output (the helper
            // emits its own diagnostic) — it must NOT turn a successful build into a failure.
            let drain =
                TestRunner.drainOutputWithin TestRunner.drainOutputTimeoutMs "dotnet build" stdoutTask stderrTask

            let stdoutOutput, stderrOutput = drain.Stdout, drain.Stderr

            sw.Stop()

            if buildProc.ExitCode <> 0 then
                if not (String.IsNullOrWhiteSpace(stdoutOutput)) then
                    eprintfn "%s" stdoutOutput

                if not (String.IsNullOrWhiteSpace(stderrOutput)) then
                    eprintfn "%s" stderrOutput

            eprintfn $"[dotnet build] \u2192 exit %d{buildProc.ExitCode} in %.1f{sw.Elapsed.TotalSeconds}s"
            buildProc.ExitCode

let private createAuditSinkForRepo (repoRoot: string) =
    let dbPath = Path.Combine(repoRoot, ".test-prune.db")

    if File.Exists(dbPath) then
        let db = Database.create dbPath
        let runId = Guid.NewGuid().ToString("N").[..7]
        createSqliteSink db.InsertEvent runId
    else
        createNoopSink ()

/// Run `command` with `sink`, then flush the sink so the events the command queued are
/// persisted before the process exits — also when the command throws, whose exception then
/// surfaces: the failure path is where the audit record matters most. The flush is bounded
/// (`FlushWithin`). A flush that times out is reported on stderr; the command's exit code
/// stands, because a missing audit record does not change what the command did. The flush
/// is a parameter so tests can use a short bound.
let runWithAuditSink (flush: AuditSink -> FlushOutcome) (sink: AuditSink) (command: AuditSink -> int) : int =
    try
        command sink
    finally
        match flush sink with
        | Flushed -> ()
        | FlushTimedOut _ ->
            eprintfn "Warning: the audit sink did not finish writing; audit events for this run may be missing"

/// Run `command` with the repo's audit sink, flushed within the sink's production bound.
let withRepoAuditSink (repoRoot: string) (command: AuditSink -> int) : int =
    runWithAuditSink (fun sink -> sink.Flush()) (createAuditSinkForRepo repoRoot) command

/// Run the index command: build projects, then parse with real project options.
let runIndex (repoRoot: string) (parallelism: int) : int =
    withIndexLease repoRoot (fun () ->
        // The lease covers Database.create in the audit sink too: on first upgrade that
        // call may recreate the entire v12 cache before runOwnedIndexWith opens it.
        let checker = createChecker ()
        withRepoAuditSink repoRoot (runOwnedIndexWith dotnetBuildRunner getProjectOptions repoRoot checker parallelism))

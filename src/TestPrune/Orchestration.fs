module TestPrune.Orchestration

open System
open System.IO
open System.Security.Cryptography
open System.Text
open FSharp.Compiler.CodeAnalysis
open TestPrune.AstAnalyzer
open TestPrune.AuditSink
open TestPrune.Database
open TestPrune.DiffParser
open TestPrune.Domain
open TestPrune.ImpactAnalysis
open TestPrune.DeadCode
open TestPrune.Ports
open TestPrune.Indexing
open TestPrune.TestRunner

let defaultEntryPatterns =
    [ "*.main"; "*.Program.*"; "*.Routes.*"; "*.Scheduler.*" ]

/// Parse a single F# source or signature file with FCS, returning analysis or an error.
let parseFile (checker: FSharpChecker) (filePath: string) : Result<AnalysisResult, string> =
    try
        let source = File.ReadAllText(filePath)
        let fileName = Path.GetFullPath(filePath)

        let projOptions = getScriptOptions checker fileName source |> Async.RunSynchronously
        let projectName = Path.GetFileNameWithoutExtension(filePath)

        analyzeSource checker fileName source projOptions projectName
        |> Async.RunSynchronously
    with ex ->
        Error $"Exception reading %s{filePath}: %s{ex.Message}"

type DiffProvider = unit -> Result<string, string>

/// Injectable test execution dependencies for runRunWith.
type TestExecutor =
    { DiscoverTestProjects: string -> string list
      FindTestDll: string -> string
      RunAllTests: string -> TestResult
      RunFilteredTests: string -> string list -> TestResult }

/// Determine test selection from current jj diff.
let analyzeChanges
    (getDiff: DiffProvider)
    (repoRoot: string)
    (store: SymbolStore)
    (checker: FSharpChecker)
    (auditSink: AuditSink)
    : Result<TestSelection * string list, string> =
    match getDiff () with
    | Error msg -> Error msg
    | Ok diffText ->
        let changedFiles = parseChangedPaths diffText
        let startingState = store.GetIndexState()

        auditSink.Post(timestamp (DiffParsedEvent changedFiles))

        match startingState with
        | IndexState.Incomplete ->
            Ok(RunAll(AnalysisFailedFallback "previous index attempt was incomplete"), changedFiles)
        | IndexState.Complete startingGeneration ->
            let selectionResult =
                if changedFiles.IsEmpty then
                    RunSubset []
                else
                    let mutable parseFailures = []

                    let currentSymbolsByFile =
                        changedFiles
                        |> List.filter (fun f ->
                            f.EndsWith(".fs", StringComparison.OrdinalIgnoreCase)
                            || f.EndsWith(".fsi", StringComparison.OrdinalIgnoreCase))
                        |> List.choose (fun relPath ->
                            let fullPath = Path.Combine(repoRoot, relPath)

                            if File.Exists(fullPath) then
                                match parseFile checker fullPath with
                                | Ok result -> Some(relPath, normalizeSymbolPaths repoRoot result.Symbols)
                                | Error msg ->
                                    eprintfn $"  Warning: could not parse %s{relPath}: %s{msg}"
                                    parseFailures <- relPath :: parseFailures
                                    None
                            else
                                None)
                        |> Map.ofList

                    if not parseFailures.IsEmpty then
                        let failedFiles = parseFailures |> List.rev |> String.concat ", "
                        RunAll(AnalysisFailedFallback failedFiles)
                    else
                        let selection, events = selectTests store changedFiles currentSymbolsByFile

                        for event in events do
                            auditSink.Post(timestamp event)

                        selection

            match store.GetIndexState() with
            | IndexState.Complete endingGeneration when endingGeneration = startingGeneration ->
                Ok(selectionResult, changedFiles)
            | _ -> Ok(RunAll(AnalysisFailedFallback "index changed while selecting tests"), changedFiles)

let private withAnalysis
    (getDiff: DiffProvider)
    (repoRoot: string)
    (auditSink: AuditSink)
    (f: Database -> TestSelection * string list -> int)
    : int =
    let dbPath = Path.Combine(repoRoot, ".test-prune.db")

    if not (File.Exists(dbPath)) then
        eprintfn "No index found. Run 'test-prune index' first."
        1
    else
        let db = Database.create dbPath
        let store = toSymbolStore db
        let checker = createChecker ()

        match analyzeChanges getDiff repoRoot store checker auditSink with
        | Error msg ->
            eprintfn $"Error: %s{msg}"
            1
        | Ok result -> f db result

/// Run the status command with an injectable diff provider.
let runStatusWith (getDiff: DiffProvider) (repoRoot: string) (auditSink: AuditSink) : int =
    withAnalysis getDiff repoRoot auditSink (fun db (selection, changedFiles) ->
        printfn $"Changed files: %d{changedFiles.Length}"

        for f in changedFiles do
            printfn $"  %s{f}"

        match selection with
        | RunSubset [] ->
            printfn "No tests affected."
            0
        | RunSubset tests ->
            let changedSymbolNames =
                changedFiles
                |> List.collect (fun f -> db.GetSymbolsInFile f |> List.map (fun s -> s.FullName))

            let sources = db.QueryEdgeSourcesForTest(changedSymbolNames)

            let sourceTag =
                if sources.IsEmpty || sources = [ CoreSource ] then
                    ""
                else
                    let s = sources |> List.sort |> String.concat ", "
                    $"  [sources: %s{s}]"

            printfn $"Would run %d{tests.Length} test(s):%s{sourceTag}"

            let byProject = tests |> List.groupBy (fun t -> t.TestProject)

            for (projName, projTests) in byProject do
                printfn $"  %s{projName}:"

                let byClass = projTests |> List.groupBy (fun t -> t.TestClass)

                for (cls, methods) in byClass do
                    printfn $"    %s{cls}"

                    for m in methods do
                        printfn $"      - %s{m.TestMethod}"

            0
        | RunAll reason ->
            printfn $"Would run ALL tests (reason: %s{SelectionReason.describe reason})"
            0)

let private runAndReport (runTests: string -> TestRunner.TestResult) (dll: string) : int =
    let result = runTests dll
    printfn "%s" result.Stdout

    if not (String.IsNullOrWhiteSpace(result.Stderr)) then
        eprintfn "%s" result.Stderr

    result.ExitCode

/// Default test executor using real process invocations.
let defaultTestExecutor: TestExecutor =
    { DiscoverTestProjects = discoverTestProjects
      FindTestDll = findTestDll
      RunAllTests = runAllTests
      RunFilteredTests = runFilteredTests }

/// Run the run command with injectable diff provider and test executor.
let runRunWithExecutor
    (executor: TestExecutor)
    (getDiff: DiffProvider)
    (repoRoot: string)
    (auditSink: AuditSink)
    : int =
    withAnalysis getDiff repoRoot auditSink (fun _db (selection, _changedFiles) ->
        match selection with
        | RunSubset [] ->
            printfn "No tests affected — nothing to run."
            0
        | RunAll reason ->
            eprintfn $"Running ALL tests (reason: %s{SelectionReason.describe reason})"
            let testProjects = executor.DiscoverTestProjects repoRoot

            testProjects
            |> List.fold
                (fun worstExit projPath ->
                    let dll = executor.FindTestDll projPath
                    eprintfn $"Running: %s{Path.GetFileName(projPath)}"
                    max worstExit (runAndReport executor.RunAllTests dll))
                0
        | RunSubset tests ->
            let byProject = tests |> List.groupBy (fun t -> t.TestProject)
            let projects = executor.DiscoverTestProjects repoRoot

            byProject
            |> List.fold
                (fun worstExit (projName, projTests) ->
                    let classes = projTests |> List.map (fun t -> t.TestClass) |> List.distinct

                    match
                        projects
                        |> List.tryFind (fun p -> Path.GetFileNameWithoutExtension(p) = projName)
                    with
                    | Some projPath ->
                        let dll = executor.FindTestDll projPath
                        eprintfn $"Running %d{classes.Length} class(es) in %s{projName}"
                        max worstExit (runAndReport (fun d -> executor.RunFilteredTests d classes) dll)
                    | None ->
                        eprintfn $"WARNING: project %s{projName} not found"
                        worstExit)
                0)

/// Run the run command with an injectable diff provider.
let runRunWith (getDiff: DiffProvider) (repoRoot: string) (auditSink: AuditSink) : int =
    runRunWithExecutor defaultTestExecutor getDiff repoRoot auditSink

/// Run the dead-code command: detect unreachable symbols from entry points.
let runDeadCode
    (repoRoot: string)
    (entryPatterns: string list)
    (includeTests: bool)
    (verbose: bool)
    (auditSink: AuditSink)
    : int =
    let dbPath = Path.Combine(repoRoot, ".test-prune.db")

    if not (File.Exists(dbPath)) then
        eprintfn "No index found. Run 'test-prune index' first."
        1
    else
        let db = Database.create dbPath
        let store = toSymbolStore db
        let allSymbols = store.GetAllSymbols()
        let allNames = store.GetAllSymbolNames()
        let entryPoints = findEntryPoints allNames entryPatterns
        let reachable = store.GetReachableSymbols(entryPoints)
        let testMethodNames = store.GetTestMethodSymbolNames()

        let getIncomingBatch =
            if verbose then
                store.GetIncomingEdgesBatch
            else
                fun _ -> Map.empty

        let result, events =
            findDeadCodeVerbose allSymbols reachable testMethodNames includeTests getIncomingBatch

        for event in events do
            auditSink.Post(timestamp event)

        printfn "Dead code analysis:"
        printfn $"  Total symbols: %d{result.Base.TotalSymbols}"
        printfn $"  Reachable: %d{result.Base.ReachableSymbols}"
        printfn $"  Potentially unreachable: %d{result.UnreachableSymbols.Length}"

        if not result.UnreachableSymbols.IsEmpty then
            printfn ""

            let byFile =
                result.UnreachableSymbols
                |> List.groupBy (fun u -> u.Symbol.SourceFile)
                |> List.sortBy fst

            for (file, symbols) in byFile do
                printfn $"  %s{file} (%d{symbols.Length} unreachable):"

                for u in symbols |> List.sortBy (fun u -> u.Symbol.LineStart) do
                    if verbose then
                        let reason =
                            match u.Reason with
                            | NoIncomingEdges -> "no incoming edges"
                            | DisconnectedFromEntryPoints sources ->
                                let truncated =
                                    if sources.Length > 3 then
                                        (sources |> List.take 3 |> String.concat ", ") + ", ..."
                                    else
                                        sources |> String.concat ", "

                                $"has edges from: %s{truncated}"

                        printfn
                            $"    - %s{u.Symbol.FullName} (%A{u.Symbol.Kind}, line %d{u.Symbol.LineStart}) \u2014 %s{reason}"
                    else
                        printfn $"    - %s{u.Symbol.FullName} (%A{u.Symbol.Kind}, line %d{u.Symbol.LineStart})"

        0

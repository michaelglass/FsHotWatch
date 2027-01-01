module TestPrune.Tests.ProgramTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open TestPrune.AuditSink
open TestPrune.Program
open TestPrune.Indexing
open TestPrune.Orchestration
open TestPrune.AstAnalyzer
open TestPrune.Database
open TestPrune.Domain
open TestPrune.ImpactAnalysis
open TestPrune.Ports
open TestPrune.ProjectLoader
open System.Reflection
open FSharp.Compiler.CodeAnalysis
open TestPrune.TestRunner

/// Collection definition that serializes tests mutating global Console state.
[<CollectionDefinition("Console", DisableParallelization = true)>]
type ConsoleCollection() = class end

module ``parseArgs`` =

    let private cmd args =
        parseArgs args |> Result.map (fun p -> p.Command)

    let private repoRoot args =
        parseArgs args |> Result.map (fun p -> p.RepoRoot)

    [<Fact>]
    let ``empty args returns Help`` () = test <@ cmd [||] = Ok Help @>

    [<Fact>]
    let ``index command`` () =
        test <@ cmd [| "index" |] = Ok(Index System.Environment.ProcessorCount) @>

    [<Fact>]
    let ``run command`` () = test <@ cmd [| "run" |] = Ok Run @>

    [<Fact>]
    let ``status command`` () =
        test <@ cmd [| "status" |] = Ok Status @>

    [<Fact>]
    let ``help command`` () = test <@ cmd [| "help" |] = Ok Help @>

    [<Fact>]
    let ``--help flag`` () = test <@ cmd [| "--help" |] = Ok Help @>

    [<Fact>]
    let ``-h flag`` () = test <@ cmd [| "-h" |] = Ok Help @>

    [<Fact>]
    let ``dead-code command with defaults`` () =
        test
            <@
                cmd [| "dead-code" |] = Ok(
                    DeadCodeCmd
                        { EntryPatterns = defaultEntryPatterns
                          IncludeTests = false
                          Verbose = false }
                )
            @>

    [<Fact>]
    let ``dead-code command with custom entry patterns`` () =
        let result = cmd [| "dead-code"; "--entry"; "*.main"; "--entry"; "*.Routes.*" |]

        test
            <@
                result = Ok(
                    DeadCodeCmd
                        { EntryPatterns = [ "*.main"; "*.Routes.*" ]
                          IncludeTests = false
                          Verbose = false }
                )
            @>

    [<Fact>]
    let ``dead-code command with --include-tests`` () =
        test
            <@
                cmd [| "dead-code"; "--include-tests" |] = Ok(
                    DeadCodeCmd
                        { EntryPatterns = defaultEntryPatterns
                          IncludeTests = true
                          Verbose = false }
                )
            @>

    [<Fact>]
    let ``dead-code command with --entry and --include-tests`` () =
        let result = cmd [| "dead-code"; "--entry"; "*.main"; "--include-tests" |]

        test
            <@
                result = Ok(
                    DeadCodeCmd
                        { EntryPatterns = [ "*.main" ]
                          IncludeTests = true
                          Verbose = false }
                )
            @>

    [<Fact>]
    let ``dead-code --verbose sets Verbose and keeps the default entry patterns`` () =
        test
            <@
                cmd [| "dead-code"; "--verbose" |] = Ok(
                    DeadCodeCmd
                        { EntryPatterns = defaultEntryPatterns
                          IncludeTests = false
                          Verbose = true }
                )
            @>

    [<Fact>]
    let ``dead-code command with unknown flag returns Error`` () =
        let result = cmd [| "dead-code"; "--bogus" |]
        test <@ Result.isError result @>

    [<Fact>]
    let ``unknown command returns Error`` () =
        let result = cmd [| "bogus" |]
        test <@ Result.isError result @>

    [<Fact>]
    let ``--repo flag sets RepoRoot`` () =
        let result = parseArgs [| "--repo"; "/some/path"; "index" |]

        test
            <@
                result = Ok
                    { Command = Index System.Environment.ProcessorCount
                      RepoRoot = Some "/some/path" }
            @>

    [<Fact>]
    let ``--parallelism flag sets parallelism`` () =
        let result = parseArgs [| "--parallelism"; "4"; "index" |]

        match result with
        | Ok parsed -> test <@ parsed.Command = Index 4 @>
        | Error msg -> failwith msg

    [<Fact>]
    let ``--parallelism with invalid value returns error`` () =
        let result = parseArgs [| "--parallelism"; "abc"; "index" |]

        match result with
        | Error _ -> ()
        | Ok _ -> failwith "Expected error"

    [<Fact>]
    let ``--parallelism with zero returns error`` () =
        let result = parseArgs [| "--parallelism"; "0"; "index" |]

        match result with
        | Error _ -> ()
        | Ok _ -> failwith "Expected error"

    [<Fact>]
    let ``--parallelism with negative returns error`` () =
        let result = parseArgs [| "--parallelism"; "-1"; "index" |]

        match result with
        | Error _ -> ()
        | Ok _ -> failwith "Expected error"

    [<Fact>]
    let ``no --repo flag leaves RepoRoot as None`` () =
        test <@ repoRoot [| "index" |] = Ok None @>

module ``findRepoRoot`` =

    [<Fact>]
    let ``finds repo with .jj directory`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"
        let child = Path.Combine(tmp, "a", "b")

        try
            Directory.CreateDirectory(Path.Combine(tmp, ".jj")) |> ignore
            Directory.CreateDirectory(child) |> ignore
            test <@ findRepoRoot child = Some tmp @>
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

    [<Fact>]
    let ``finds repo with .git directory`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"
        let child = Path.Combine(tmp, "sub")

        try
            Directory.CreateDirectory(Path.Combine(tmp, ".git")) |> ignore
            Directory.CreateDirectory(child) |> ignore
            test <@ findRepoRoot child = Some tmp @>
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

    [<Fact>]
    let ``returns None when no marker exists`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"

        try
            Directory.CreateDirectory(tmp) |> ignore
            // Walk up will eventually reach filesystem root with no .jj/.git
            // We can't guarantee None on machines that have a repo at root,
            // but an isolated temp dir with a unique name is safe enough.
            let result = findRepoRoot tmp
            // The temp dir itself has no .jj or .git, so if a parent does
            // the result won't equal Some tmp. We verify it's not Some tmp.
            test <@ result <> Some tmp @>
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

module ``findProjectFiles`` =

    [<Fact>]
    let ``finds fsproj, excludes ones in obj`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"

        try
            let goodProj = Path.Combine(tmp, "src", "MyProj", "MyProj.fsproj")
            let testProj = Path.Combine(tmp, "tests", "MyProj.Tests", "MyProj.Tests.fsproj")
            let objProj = Path.Combine(tmp, "src", "MyProj", "obj", "MyProj.fsproj")

            for f in [ goodProj; testProj; objProj ] do
                Directory.CreateDirectory(Path.GetDirectoryName(f)) |> ignore
                File.WriteAllText(f, "<Project/>")

            let result = findProjectFiles tmp

            test
                <@
                    result
                    |> List.exists (fun p -> p.Contains("MyProj.fsproj") && not (p.Contains("/obj/")))
                @>

            test <@ result |> List.exists (fun p -> p.Contains("MyProj.Tests.fsproj")) @>
            test <@ result |> List.forall (fun p -> not (p.Contains("/obj/"))) @>
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

    [<Fact>]
    let ``handles missing directories`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"

        try
            Directory.CreateDirectory(tmp) |> ignore
            test <@ findProjectFiles tmp |> List.isEmpty @>
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

[<Collection("Console")>]
module ``analyzeChanges`` =

    let private makeChecker () = FSharpChecker.Create()

    [<Fact>]
    let ``diff error returns Error`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"

        try
            Directory.CreateDirectory(tmp) |> ignore
            let dbPath = Path.Combine(tmp, ".test-prune.db")
            let db = Database.create dbPath
            db.MarkIndexIncomplete() |> db.CompleteIndex |> ignore
            let checker = makeChecker ()
            let fakeDiff: DiffProvider = fun () -> Error "not a repo"

            let store = toSymbolStore db
            let result = analyzeChanges fakeDiff tmp store checker (createNoopSink ())
            test <@ Result.isError result @>

            match result with
            | Error msg -> test <@ msg = "not a repo" @>
            | Ok _ -> failwith "expected Error"
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

    [<Fact>]
    let ``empty diff returns empty subset`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"

        try
            Directory.CreateDirectory(tmp) |> ignore
            let dbPath = Path.Combine(tmp, ".test-prune.db")
            let db = Database.create dbPath
            let checker = makeChecker ()
            let fakeDiff: DiffProvider = fun () -> Ok ""
            let store = toSymbolStore db
            db.MarkIndexIncomplete() |> db.CompleteIndex |> ignore

            let result = analyzeChanges fakeDiff tmp store checker (createNoopSink ())

            match result with
            | Ok(RunSubset [], _) -> ()
            | other -> failwith $"expected Ok(RunSubset [], _) but got %A{other}"
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

    [<Fact>]
    let ``fsproj change triggers RunAll`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"

        try
            Directory.CreateDirectory(tmp) |> ignore
            let dbPath = Path.Combine(tmp, ".test-prune.db")
            let db = Database.create dbPath
            let checker = makeChecker ()

            let fsprojDiff =
                "diff --git a/src/MyProj/MyProj.fsproj b/src/MyProj/MyProj.fsproj\n"
                + "--- a/src/MyProj/MyProj.fsproj\n"
                + "+++ b/src/MyProj/MyProj.fsproj\n"
                + "@@ -1,3 +1,4 @@\n"
                + " <Project Sdk=\"Microsoft.NET.Sdk\">\n"
                + "+  <PropertyGroup />\n"
                + " </Project>\n"

            let fakeDiff: DiffProvider = fun () -> Ok fsprojDiff
            let store = toSymbolStore db

            let result = analyzeChanges fakeDiff tmp store checker (createNoopSink ())

            match result with
            | Ok(RunAll _, _) -> ()
            | other -> failwith $"expected Ok(RunAll _, _) but got %A{other}"
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

    let private analyzeDeclaredDependency attributeName pattern oldPath newPath =
        let dependentSymbol =
            { FullName = "Tests.dependent"
              Kind = Function
              Location = InSource("tests/Tests.fs", 1, 3, "v1") }

        let graph =
            { AnalysisResult.Create(
                  [ dependentSymbol ],
                  [],
                  [ { SymbolFullName = dependentSymbol.FullName
                      TestProject = "Tests"
                      TestClass = "Tests"
                      TestMethod = "dependent" } ]
              ) with
                Attributes =
                    [ { SymbolFullName = dependentSymbol.FullName
                        AttributeName = attributeName
                        ArgsJson = $"""["%s{pattern}"]""" } ] }

        let store = TestPrune.InMemoryStore.fromAnalysisResults [ graph ]

        let diff =
            $"diff --git a/%s{oldPath} b/%s{newPath}\n"
            + $"--- a/%s{oldPath}\n"
            + $"+++ b/%s{newPath}\n"

        let fakeDiff: DiffProvider = fun () -> Ok diff
        analyzeChanges fakeDiff "" store (makeChecker ()) (createNoopSink ())

    [<Fact>]
    let ``renamed declared file selects its dependent test from the old path`` () =
        let result =
            analyzeDeclaredDependency
                "DependsOnFileAttribute"
                "tests/snapshots/old.snap.json"
                "tests/snapshots/old.snap.json"
                "tests/snapshots/new.snap.json"

        match result with
        | Ok(RunSubset [ selected ], changedPaths) ->
            test <@ selected.TestMethod = "dependent" @>

            test <@ changedPaths = [ "tests/snapshots/old.snap.json"; "tests/snapshots/new.snap.json" ] @>
        | other -> failwith $"expected the declared-file test, got %A{other}"

    [<Fact>]
    let ``renamed declared file selects its dependent test from the new path`` () =
        let result =
            analyzeDeclaredDependency
                "DependsOnFileAttribute"
                "tests/snapshots/new.snap.json"
                "tests/snapshots/old.snap.json"
                "tests/snapshots/new.snap.json"

        match result with
        | Ok(RunSubset [ selected ], _) -> test <@ selected.TestMethod = "dependent" @>
        | other -> failwith $"expected the declared-file test, got %A{other}"

    [<Theory>]
    [<InlineData("migrations/*.sql", "migrations/001-add-user.sql")>]
    [<InlineData("tests/fixtures/**/*.yaml", "tests/fixtures/deep/nested/case.yaml")>]
    let ``declared glob selects its dependent test through orchestration`` (pattern: string) (changedPath: string) =
        let result =
            analyzeDeclaredDependency "DependsOnGlobAttribute" pattern changedPath changedPath

        match result with
        | Ok(RunSubset [ selected ], _) -> test <@ selected.TestMethod = "dependent" @>
        | other -> failwith $"expected the declared-glob test, got %A{other}"

    [<Fact>]
    let ``parse failure on changed file triggers RunAll with AnalysisFailedFallback`` () =
        let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "tmp"

        try
            Directory.CreateDirectory(tmp) |> ignore
            let dbPath = Path.Combine(tmp, ".test-prune.db")
            let db = Database.create dbPath
            db.MarkIndexIncomplete() |> db.CompleteIndex |> ignore
            let checker = makeChecker ()

            // Create a .fs file that exists but has invalid content
            let badDir = Path.Combine(tmp, "src", "Bad")
            Directory.CreateDirectory(badDir) |> ignore
            File.WriteAllText(Path.Combine(badDir, "Broken.fs"), "this is not valid F# {{{")

            let fsDiff =
                "diff --git a/src/Bad/Broken.fs b/src/Bad/Broken.fs\n"
                + "--- a/src/Bad/Broken.fs\n"
                + "+++ b/src/Bad/Broken.fs\n"
                + "@@ -1 +1 @@\n"
                + "-old\n"
                + "+this is not valid F# {{{\n"

            let fakeDiff: DiffProvider = fun () -> Ok fsDiff
            let store = toSymbolStore db

            let sw = new StringWriter()
            let oldErr = Console.Error
            Console.SetError(sw)

            try
                let result = analyzeChanges fakeDiff tmp store checker (createNoopSink ())

                match result with
                | Ok(RunAll(AnalysisFailedFallback _), _) -> ()
                | Ok(RunAll(NewFileNotIndexed _), _) -> ()
                | other -> failwith $"expected AnalysisFailedFallback or NewFileNotIndexed, got %A{other}"
            finally
                Console.SetError(oldErr)
        finally
            if Directory.Exists(tmp) then
                Directory.Delete(tmp, true)

[<Collection("Console")>]
module ``showHelp`` =
    [<Fact>]
    let ``prints usage information`` () =
        let sw = new System.IO.StringWriter()
        let oldOut = System.Console.Out
        System.Console.SetOut(sw)

        try
            showHelp ()
            let output = sw.ToString()
            test <@ output.Contains("TestPrune") @>
            test <@ output.Contains("index") @>
            test <@ output.Contains("dead-code") @>
        finally
            System.Console.SetOut(oldOut)

[<Collection("Console")>]
module ``runDeadCode`` =
    [<Fact>]
    let ``returns 1 when no index exists`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        try
            test <@ runDeadCode tmpDir [ "*.main" ] false false (createNoopSink ()) = 1 @>
        finally
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``returns 0 with empty database`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        Database.create dbPath |> ignore
        let sw = new System.IO.StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            test <@ runDeadCode tmpDir [ "*.main" ] false false (createNoopSink ()) = 0 @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

    let private makeDbWithSymbols (tmpDir: string) (symbols: SymbolInfo list) (deps: Dependency list) =
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        let db = Database.create dbPath

        let result: AnalysisResult =
            { Symbols = symbols
              Dependencies = deps
              TestMethods = []
              Attributes = []
              ParentLinks = []
              Diagnostics = AnalysisDiagnostics.Zero }

        db.RebuildProjects([ result ])
        db.MarkIndexIncomplete() |> db.CompleteIndex |> ignore
        db

    [<Fact>]
    let ``prints unreachable symbols in non-verbose mode`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        let symbols =
            [ { FullName = "Lib.entryFunc"
                Kind = Function
                Location = InSource("src/Lib.fs", 1, 3, "") }
              { FullName = "Lib.deadFunc"
                Kind = Function
                Location = InSource("src/Lib.fs", 5, 8, "") } ]

        makeDbWithSymbols tmpDir symbols [] |> ignore
        let sw = new System.IO.StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            let result = runDeadCode tmpDir [ "Lib.entryFunc" ] false false (createNoopSink ())
            let output = sw.ToString()
            test <@ result = 0 @>
            test <@ output.Contains("deadFunc") @>
            // Non-verbose: no "no incoming edges" or "has edges from" text
            test <@ not (output.Contains("no incoming edges")) @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``verbose mode shows NoIncomingEdges reason`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        let symbols =
            [ { FullName = "Lib.entryFunc"
                Kind = Function
                Location = InSource("src/Lib.fs", 1, 3, "") }
              { FullName = "Lib.orphan"
                Kind = Function
                Location = InSource("src/Lib.fs", 5, 8, "") } ]

        makeDbWithSymbols tmpDir symbols [] |> ignore
        let sw = new System.IO.StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            let result = runDeadCode tmpDir [ "Lib.entryFunc" ] false true (createNoopSink ())
            let output = sw.ToString()
            test <@ result = 0 @>
            test <@ output.Contains("orphan") @>
            test <@ output.Contains("no incoming edges") @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``verbose mode shows DisconnectedFromEntryPoints reason`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        let symbols =
            [ { FullName = "Lib.entryFunc"
                Kind = Function
                Location = InSource("src/Lib.fs", 1, 3, "") }
              { FullName = "Lib.caller"
                Kind = Function
                Location = InSource("src/Lib.fs", 5, 8, "") }
              { FullName = "Lib.target"
                Kind = Function
                Location = InSource("src/Lib.fs", 10, 13, "") } ]

        let deps =
            [ { FromSymbol = "Lib.caller"
                ToSymbol = "Lib.target"
                Kind = Calls
                Source = "core" } ]

        makeDbWithSymbols tmpDir symbols deps |> ignore
        let sw = new System.IO.StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            // entryFunc is reachable; caller and target are disconnected islands
            let result = runDeadCode tmpDir [ "Lib.entryFunc" ] false true (createNoopSink ())
            let output = sw.ToString()
            test <@ result = 0 @>
            // target has an incoming edge from caller, so reason is DisconnectedFromEntryPoints
            test <@ output.Contains("has edges from") @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``verbose mode truncates long incoming edge lists`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        let symbols =
            [ { FullName = "Lib.entryFunc"
                Kind = Function
                Location = InSource("src/Lib.fs", 1, 3, "") }
              { FullName = "Lib.target"
                Kind = Function
                Location = InSource("src/Lib.fs", 5, 8, "") }
              { FullName = "Lib.callerA"
                Kind = Function
                Location = InSource("src/Lib.fs", 10, 13, "") }
              { FullName = "Lib.callerB"
                Kind = Function
                Location = InSource("src/Lib.fs", 14, 17, "") }
              { FullName = "Lib.callerC"
                Kind = Function
                Location = InSource("src/Lib.fs", 18, 21, "") }
              { FullName = "Lib.callerD"
                Kind = Function
                Location = InSource("src/Lib.fs", 22, 25, "") } ]

        // 4 callers -> target (more than 3, so truncation kicks in)
        let deps =
            [ { FromSymbol = "Lib.callerA"
                ToSymbol = "Lib.target"
                Kind = Calls
                Source = "core" }
              { FromSymbol = "Lib.callerB"
                ToSymbol = "Lib.target"
                Kind = Calls
                Source = "core" }
              { FromSymbol = "Lib.callerC"
                ToSymbol = "Lib.target"
                Kind = Calls
                Source = "core" }
              { FromSymbol = "Lib.callerD"
                ToSymbol = "Lib.target"
                Kind = Calls
                Source = "core" } ]

        makeDbWithSymbols tmpDir symbols deps |> ignore
        let sw = new System.IO.StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            let result = runDeadCode tmpDir [ "Lib.entryFunc" ] false true (createNoopSink ())
            let output = sw.ToString()
            test <@ result = 0 @>
            // >3 incoming edges should result in truncated list with "..."
            test <@ output.Contains("...") @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

[<Collection("Console")>]
module ``runStatusWith`` =

    [<Fact>]
    let ``returns 1 when no index exists`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let fakeDiff: DiffProvider = fun () -> Ok ""

        try
            let sw = new StringWriter()
            let oldErr = Console.Error
            Console.SetError(sw)

            try
                test <@ runStatusWith fakeDiff tmpDir (createNoopSink ()) = 1 @>
            finally
                Console.SetError(oldErr)
        finally
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``returns 0 with empty diff and empty db`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        Database.create dbPath |> ignore
        let fakeDiff: DiffProvider = fun () -> Ok ""
        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            test <@ runStatusWith fakeDiff tmpDir (createNoopSink ()) = 0 @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``returns 1 when diff fails`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        Database.create dbPath |> ignore
        let fakeDiff: DiffProvider = fun () -> Error "not a repo"
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            test <@ runStatusWith fakeDiff tmpDir (createNoopSink ()) = 1 @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

[<Collection("Console")>]
module ``runRunWith`` =

    [<Fact>]
    let ``returns 1 when no index exists`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let fakeDiff: DiffProvider = fun () -> Ok ""
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            test <@ runRunWith fakeDiff tmpDir (createNoopSink ()) = 1 @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``returns 0 with no changes`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        Database.create dbPath |> ignore
        let fakeDiff: DiffProvider = fun () -> Ok ""
        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            test <@ runRunWith fakeDiff tmpDir (createNoopSink ()) = 0 @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

[<Collection("Console")>]
module ``runStatusWith RunSubset`` =

    let private makeDbWithTestGraph
        (tmpDir: string)
        (symbols: SymbolInfo list)
        (deps: Dependency list)
        (testMethods: TestMethodInfo list)
        =
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        let db = Database.create dbPath

        let result: AnalysisResult =
            { Symbols = symbols
              Dependencies = deps
              TestMethods = testMethods
              Attributes = []
              ParentLinks = []
              Diagnostics = AnalysisDiagnostics.Zero }

        db.RebuildProjects([ result ])
        db.MarkIndexIncomplete() |> db.CompleteIndex |> ignore
        db

    [<Fact>]
    let ``analyzeChanges returns RunSubset with affected tests`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        try
            let libDir = Path.Combine(tmpDir, "src", "Lib")
            Directory.CreateDirectory(libDir) |> ignore
            File.WriteAllText(Path.Combine(libDir, "Lib.fs"), "module Lib\nlet helper x = x + 1\n")

            let symbols =
                [ { FullName = "Lib.helper"
                    Kind = Function
                    Location = InSource("src/Lib/Lib.fs", 2, 2, "old-hash-that-will-not-match") } ]

            let testSymbols =
                [ { FullName = "MyTests.Tests.testHelper"
                    Kind = Function
                    Location = InSource("tests/MyTests/Tests.fs", 3, 5, "test-hash") } ]

            let deps =
                [ { FromSymbol = "MyTests.Tests.testHelper"
                    ToSymbol = "Lib.helper"
                    Kind = Calls
                    Source = "core" } ]

            let testMethods =
                [ { SymbolFullName = "MyTests.Tests.testHelper"
                    TestProject = "MyTests"
                    TestClass = "MyTests.Tests"
                    TestMethod = "testHelper" } ]

            makeDbWithTestGraph tmpDir (symbols @ testSymbols) deps testMethods |> ignore

            let fsDiff =
                "diff --git a/src/Lib/Lib.fs b/src/Lib/Lib.fs\n"
                + "--- a/src/Lib/Lib.fs\n"
                + "+++ b/src/Lib/Lib.fs\n"
                + "@@ -1,2 +1,2 @@\n"
                + " module Lib\n"
                + "-let helper x = x\n"
                + "+let helper x = x + 1\n"

            let fakeDiff: DiffProvider = fun () -> Ok fsDiff
            let dbPath = Path.Combine(tmpDir, ".test-prune.db")
            let db = Database.create dbPath
            let store = toSymbolStore db
            let checker = FSharpChecker.Create()

            let errSw = new StringWriter()
            let oldErr = Console.Error
            Console.SetError(errSw)

            try
                let result = analyzeChanges fakeDiff tmpDir store checker (createNoopSink ())

                match result with
                | Ok(RunSubset tests, _changedFiles) ->
                    test <@ tests.Length = 1 @>
                    test <@ tests.[0].TestProject = "MyTests" @>
                    test <@ tests.[0].TestClass = "MyTests.Tests" @>
                    test <@ tests.[0].TestMethod = "testHelper" @>
                | other -> failwith $"expected Ok(RunSubset [...], _) but got %A{other}"
            finally
                Console.SetError(oldErr)
        finally
            if Directory.Exists(tmpDir) then
                Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``RunSubset displays project, class, and method grouping`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        try
            let libDir = Path.Combine(tmpDir, "src", "Lib")
            Directory.CreateDirectory(libDir) |> ignore
            File.WriteAllText(Path.Combine(libDir, "Lib.fs"), "module Lib\nlet helper x = x + 1\n")

            let symbols =
                [ { FullName = "Lib.helper"
                    Kind = Function
                    Location = InSource("src/Lib/Lib.fs", 2, 2, "old-hash-that-will-not-match") } ]

            let testSymbols =
                [ { FullName = "MyTests.Tests.testHelper"
                    Kind = Function
                    Location = InSource("tests/MyTests/Tests.fs", 3, 5, "test-hash") } ]

            let deps =
                [ { FromSymbol = "MyTests.Tests.testHelper"
                    ToSymbol = "Lib.helper"
                    Kind = Calls
                    Source = "core" } ]

            let testMethods =
                [ { SymbolFullName = "MyTests.Tests.testHelper"
                    TestProject = "MyTests"
                    TestClass = "MyTests.Tests"
                    TestMethod = "testHelper" } ]

            makeDbWithTestGraph tmpDir (symbols @ testSymbols) deps testMethods |> ignore

            let fsDiff =
                "diff --git a/src/Lib/Lib.fs b/src/Lib/Lib.fs\n"
                + "--- a/src/Lib/Lib.fs\n"
                + "+++ b/src/Lib/Lib.fs\n"
                + "@@ -1,2 +1,2 @@\n"
                + " module Lib\n"
                + "-let helper x = x\n"
                + "+let helper x = x + 1\n"

            let fakeDiff: DiffProvider = fun () -> Ok fsDiff

            let sw = new StringWriter()
            let oldOut = Console.Out
            Console.SetOut(sw)
            let errSw = new StringWriter()
            let oldErr = Console.Error
            Console.SetError(errSw)

            try
                let exitCode = runStatusWith fakeDiff tmpDir (createNoopSink ())
                let output = sw.ToString()
                test <@ exitCode = 0 @>
                test <@ output.Contains("Would run") @>
                test <@ output.Contains("1 test(s)") @>
                test <@ output.Contains("MyTests:") @>
                test <@ output.Contains("MyTests.Tests") @>
                test <@ output.Contains("testHelper") @>
            finally
                Console.SetOut(oldOut)
                Console.SetError(oldErr)
        finally
            if Directory.Exists(tmpDir) then
                Directory.Delete(tmpDir, true)

[<Collection("Console")>]
module ``runRunWithExecutor`` =

    let private makeDbWithTestGraph
        (tmpDir: string)
        (symbols: SymbolInfo list)
        (deps: Dependency list)
        (testMethods: TestMethodInfo list)
        =
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        let db = Database.create dbPath

        let result: AnalysisResult =
            { Symbols = symbols
              Dependencies = deps
              TestMethods = testMethods
              Attributes = []
              ParentLinks = []
              Diagnostics = AnalysisDiagnostics.Zero }

        db.RebuildProjects([ result ])
        db.MarkIndexIncomplete() |> db.CompleteIndex |> ignore
        db

    [<Fact>]
    let ``empty subset returns 0 and prints no tests affected`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        let db = Database.create dbPath
        db.MarkIndexIncomplete() |> db.CompleteIndex |> ignore
        let fakeDiff: DiffProvider = fun () -> Ok ""

        let fakeExecutor: TestExecutor =
            { DiscoverTestProjects = fun _ -> []
              FindTestDll = fun p -> p.Replace(".fsproj", ".dll")
              RunAllTests =
                fun _ ->
                    { ExitCode = 0
                      Stdout = ""
                      Stderr = "" }
              RunFilteredTests =
                fun _ _ ->
                    { ExitCode = 0
                      Stdout = ""
                      Stderr = "" } }

        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            let exitCode = runRunWithExecutor fakeExecutor fakeDiff tmpDir (createNoopSink ())
            let output = sw.ToString()
            test <@ exitCode = 0 @>
            test <@ output.Contains("No tests affected") @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``RunAll invokes executor RunAllTests on each discovered project`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        Database.create dbPath |> ignore

        let fsprojDiff =
            "diff --git a/src/MyProj/MyProj.fsproj b/src/MyProj/MyProj.fsproj\n"
            + "--- a/src/MyProj/MyProj.fsproj\n"
            + "+++ b/src/MyProj/MyProj.fsproj\n"
            + "@@ -1 +1 @@\n"
            + "-old\n"
            + "+new\n"

        let fakeDiff: DiffProvider = fun () -> Ok fsprojDiff

        let mutable calls = []

        let fakeExecutor: TestExecutor =
            { DiscoverTestProjects = fun _ -> [ "/tmp/tests/A/A.fsproj"; "/tmp/tests/B/B.fsproj" ]
              FindTestDll = fun p -> p.Replace(".fsproj", ".dll")
              RunAllTests =
                fun dll ->
                    calls <- ("all", dll) :: calls

                    { ExitCode = 0
                      Stdout = ""
                      Stderr = "" }
              RunFilteredTests =
                fun _ _ ->
                    { ExitCode = 0
                      Stdout = ""
                      Stderr = "" } }

        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)
        let errSw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(errSw)

        try
            let exitCode = runRunWithExecutor fakeExecutor fakeDiff tmpDir (createNoopSink ())
            test <@ exitCode = 0 @>
            test <@ calls |> List.exists (fun (kind, dll) -> kind = "all" && dll.Contains("A.dll")) @>
            test <@ calls |> List.exists (fun (kind, dll) -> kind = "all" && dll.Contains("B.dll")) @>
        finally
            Console.SetOut(oldOut)
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``RunAll propagates worst exit code`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let dbPath = Path.Combine(tmpDir, ".test-prune.db")
        Database.create dbPath |> ignore

        let fsprojDiff =
            "diff --git a/src/MyProj/MyProj.fsproj b/src/MyProj/MyProj.fsproj\n"
            + "--- a/src/MyProj/MyProj.fsproj\n"
            + "+++ b/src/MyProj/MyProj.fsproj\n"
            + "@@ -1 +1 @@\n"
            + "-old\n"
            + "+new\n"

        let fakeDiff: DiffProvider = fun () -> Ok fsprojDiff

        let fakeExecutor: TestExecutor =
            { DiscoverTestProjects = fun _ -> [ "/tmp/tests/A/A.fsproj"; "/tmp/tests/B/B.fsproj" ]
              FindTestDll = fun p -> p.Replace(".fsproj", ".dll")
              RunAllTests =
                fun dll ->
                    if dll.Contains("A") then
                        { ExitCode = 0
                          Stdout = ""
                          Stderr = "" }
                    else
                        { ExitCode = 3
                          Stdout = ""
                          Stderr = "" }
              RunFilteredTests =
                fun _ _ ->
                    { ExitCode = 0
                      Stdout = ""
                      Stderr = "" } }

        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)
        let errSw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(errSw)

        try
            let exitCode = runRunWithExecutor fakeExecutor fakeDiff tmpDir (createNoopSink ())
            test <@ exitCode = 3 @>
        finally
            Console.SetOut(oldOut)
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``RunSubset invokes executor RunFilteredTests with correct classes`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        try
            let libDir = Path.Combine(tmpDir, "src", "Lib")
            Directory.CreateDirectory(libDir) |> ignore
            File.WriteAllText(Path.Combine(libDir, "Lib.fs"), "module Lib\nlet helper x = x + 1\n")

            let symbols =
                [ { FullName = "Lib.helper"
                    Kind = Function
                    Location = InSource("src/Lib/Lib.fs", 2, 2, "old-hash-will-differ") }
                  { FullName = "MyTests.Tests.testHelper"
                    Kind = Function
                    Location = InSource("tests/MyTests/Tests.fs", 3, 5, "test-hash") } ]

            let deps =
                [ { FromSymbol = "MyTests.Tests.testHelper"
                    ToSymbol = "Lib.helper"
                    Kind = Calls
                    Source = "core" } ]

            let testMethods =
                [ { SymbolFullName = "MyTests.Tests.testHelper"
                    TestProject = "MyTests"
                    TestClass = "MyTests.Tests"
                    TestMethod = "testHelper" } ]

            makeDbWithTestGraph tmpDir symbols deps testMethods |> ignore

            let fsDiff =
                "diff --git a/src/Lib/Lib.fs b/src/Lib/Lib.fs\n"
                + "--- a/src/Lib/Lib.fs\n"
                + "+++ b/src/Lib/Lib.fs\n"
                + "@@ -1,2 +1,2 @@\n"
                + " module Lib\n"
                + "-let helper x = x\n"
                + "+let helper x = x + 1\n"

            let fakeDiff: DiffProvider = fun () -> Ok fsDiff

            let mutable filteredCalls: (string * string list) list = []

            let fakeExecutor: TestExecutor =
                { DiscoverTestProjects = fun _ -> [ "/tmp/tests/MyTests/MyTests.fsproj" ]
                  FindTestDll = fun p -> p.Replace(".fsproj", ".dll")
                  RunAllTests =
                    fun _ ->
                        { ExitCode = 0
                          Stdout = ""
                          Stderr = "" }
                  RunFilteredTests =
                    fun dll classes ->
                        filteredCalls <- (dll, classes) :: filteredCalls

                        { ExitCode = 0
                          Stdout = ""
                          Stderr = "" } }

            let sw = new StringWriter()
            let oldOut = Console.Out
            Console.SetOut(sw)
            let errSw = new StringWriter()
            let oldErr = Console.Error
            Console.SetError(errSw)

            try
                let exitCode = runRunWithExecutor fakeExecutor fakeDiff tmpDir (createNoopSink ())
                test <@ exitCode = 0 @>
                test <@ filteredCalls.Length = 1 @>

                let (dll, classes) = filteredCalls.Head
                test <@ dll.Contains("MyTests.dll") @>
                test <@ classes |> List.contains "MyTests.Tests" @>
            finally
                Console.SetOut(oldOut)
                Console.SetError(oldErr)
        finally
            if Directory.Exists(tmpDir) then
                Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``RunSubset propagates worst exit code from multiple projects`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        try
            let libDir = Path.Combine(tmpDir, "src", "Lib")
            Directory.CreateDirectory(libDir) |> ignore
            File.WriteAllText(Path.Combine(libDir, "Lib.fs"), "module Lib\nlet helper x = x + 1\n")

            let symbols =
                [ { FullName = "Lib.helper"
                    Kind = Function
                    Location = InSource("src/Lib/Lib.fs", 2, 2, "old-hash-will-differ") }
                  { FullName = "ProjA.Tests.testA"
                    Kind = Function
                    Location = InSource("tests/ProjA/Tests.fs", 3, 5, "test-hash-a") }
                  { FullName = "ProjB.Tests.testB"
                    Kind = Function
                    Location = InSource("tests/ProjB/Tests.fs", 3, 5, "test-hash-b") } ]

            let deps =
                [ { FromSymbol = "ProjA.Tests.testA"
                    ToSymbol = "Lib.helper"
                    Kind = Calls
                    Source = "core" }
                  { FromSymbol = "ProjB.Tests.testB"
                    ToSymbol = "Lib.helper"
                    Kind = Calls
                    Source = "core" } ]

            let testMethods =
                [ { SymbolFullName = "ProjA.Tests.testA"
                    TestProject = "ProjA"
                    TestClass = "ProjA.Tests"
                    TestMethod = "testA" }
                  { SymbolFullName = "ProjB.Tests.testB"
                    TestProject = "ProjB"
                    TestClass = "ProjB.Tests"
                    TestMethod = "testB" } ]

            makeDbWithTestGraph tmpDir symbols deps testMethods |> ignore

            let fsDiff =
                "diff --git a/src/Lib/Lib.fs b/src/Lib/Lib.fs\n"
                + "--- a/src/Lib/Lib.fs\n"
                + "+++ b/src/Lib/Lib.fs\n"
                + "@@ -1,2 +1,2 @@\n"
                + " module Lib\n"
                + "-let helper x = x\n"
                + "+let helper x = x + 1\n"

            let fakeDiff: DiffProvider = fun () -> Ok fsDiff

            let fakeExecutor: TestExecutor =
                { DiscoverTestProjects = fun _ -> [ "/tmp/tests/ProjA/ProjA.fsproj"; "/tmp/tests/ProjB/ProjB.fsproj" ]
                  FindTestDll = fun p -> p.Replace(".fsproj", ".dll")
                  RunAllTests =
                    fun _ ->
                        { ExitCode = 0
                          Stdout = ""
                          Stderr = "" }
                  RunFilteredTests =
                    fun dll _ ->
                        if dll.Contains("ProjB") then
                            { ExitCode = 5
                              Stdout = ""
                              Stderr = "" }
                        else
                            { ExitCode = 0
                              Stdout = ""
                              Stderr = "" } }

            let sw = new StringWriter()
            let oldOut = Console.Out
            Console.SetOut(sw)
            let errSw = new StringWriter()
            let oldErr = Console.Error
            Console.SetError(errSw)

            try
                let exitCode = runRunWithExecutor fakeExecutor fakeDiff tmpDir (createNoopSink ())
                test <@ exitCode = 5 @>
            finally
                Console.SetOut(oldOut)
                Console.SetError(oldErr)
        finally
            if Directory.Exists(tmpDir) then
                Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``RunSubset with unknown project prints warning`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        try
            let libDir = Path.Combine(tmpDir, "src", "Lib")
            Directory.CreateDirectory(libDir) |> ignore
            File.WriteAllText(Path.Combine(libDir, "Lib.fs"), "module Lib\nlet helper x = x + 1\n")

            let symbols =
                [ { FullName = "Lib.helper"
                    Kind = Function
                    Location = InSource("src/Lib/Lib.fs", 2, 2, "old-hash-will-differ") }
                  { FullName = "MissingProj.Tests.testHelper"
                    Kind = Function
                    Location = InSource("tests/MissingProj/Tests.fs", 3, 5, "test-hash") } ]

            let deps =
                [ { FromSymbol = "MissingProj.Tests.testHelper"
                    ToSymbol = "Lib.helper"
                    Kind = Calls
                    Source = "core" } ]

            let testMethods =
                [ { SymbolFullName = "MissingProj.Tests.testHelper"
                    TestProject = "MissingProj"
                    TestClass = "MissingProj.Tests"
                    TestMethod = "testHelper" } ]

            makeDbWithTestGraph tmpDir symbols deps testMethods |> ignore

            let fsDiff =
                "diff --git a/src/Lib/Lib.fs b/src/Lib/Lib.fs\n"
                + "--- a/src/Lib/Lib.fs\n"
                + "+++ b/src/Lib/Lib.fs\n"
                + "@@ -1,2 +1,2 @@\n"
                + " module Lib\n"
                + "-let helper x = x\n"
                + "+let helper x = x + 1\n"

            let fakeDiff: DiffProvider = fun () -> Ok fsDiff

            let fakeExecutor: TestExecutor =
                { DiscoverTestProjects = fun _ -> []
                  FindTestDll = fun p -> p.Replace(".fsproj", ".dll")
                  RunAllTests =
                    fun _ ->
                        { ExitCode = 0
                          Stdout = ""
                          Stderr = "" }
                  RunFilteredTests =
                    fun _ _ ->
                        { ExitCode = 0
                          Stdout = ""
                          Stderr = "" } }

            let sw = new StringWriter()
            let oldOut = Console.Out
            Console.SetOut(sw)
            let errSw = new StringWriter()
            let oldErr = Console.Error
            Console.SetError(errSw)

            try
                let exitCode = runRunWithExecutor fakeExecutor fakeDiff tmpDir (createNoopSink ())
                let errOutput = errSw.ToString()
                test <@ exitCode = 0 @>
                test <@ errOutput.Contains("WARNING") @>
                test <@ errOutput.Contains("MissingProj") @>
            finally
                Console.SetOut(oldOut)
                Console.SetError(oldErr)
        finally
            if Directory.Exists(tmpDir) then
                Directory.Delete(tmpDir, true)

[<Collection("Console")>]
module ``runIndexWith`` =

    let private testChecker = createChecker ()

    /// Fake build runner that always succeeds.
    let successBuild: BuildRunner = fun _ -> 0

    /// Fake build runner that always fails.
    let failBuild: BuildRunner = fun _ -> 1

    /// Fake project options provider using script options (no MSBuild needed). Like a
    /// loaded project, its source files are the project's whole compile list.
    let scriptOptions: ProjectOptionsProvider =
        fun checker fsprojPath ->
            // Parse the fsproj to find source files, use script options for the first one
            let compileFiles, _ = parseProjectFile fsprojPath

            match compileFiles with
            | firstFile :: _ when File.Exists(firstFile) ->
                let source = File.ReadAllText(firstFile)

                let options = getScriptOptions checker firstFile source |> Async.RunSynchronously

                { options with
                    SourceFiles = compileFiles |> List.filter File.Exists |> List.toArray }
            | _ ->
                // Return minimal options
                { ProjectFileName = fsprojPath
                  ProjectId = None
                  SourceFiles = [||]
                  OtherOptions = [||]
                  ReferencedProjects = [||]
                  IsIncompleteTypeCheckEnvironment = false
                  UseScriptResolutionRules = true
                  LoadTime = DateTime.Now
                  UnresolvedReferences = None
                  OriginalLoadReferences = []
                  Stamp = None }

    /// Project options whose source files are the project's own compile list, in order.
    let private compileListOptions: ProjectOptionsProvider =
        fun checker fsprojPath ->
            let compileFiles, _ = parseProjectFile fsprojPath
            let first = List.head compileFiles

            let options =
                getScriptOptions checker first (File.ReadAllText first)
                |> Async.RunSynchronously

            { options with
                SourceFiles = List.toArray compileFiles }

    [<Fact>]
    let ``index credits a signature file's edges to the signature, not its implementation`` () =
        // `index` must hand the store one AnalysisResult per file. Merged per project, the
        // signature's `val` edge was credited to `Library.fs` (the last file declaring the
        // shared name), and re-indexing `Library.fs` alone would then delete it.
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let projectDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(projectDir) |> ignore

        File.WriteAllText(
            Path.Combine(projectDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="Library.fsi" /><Compile Include="Library.fs" /></ItemGroup></Project>"""
        )

        File.WriteAllText(
            Path.Combine(projectDir, "Library.fsi"),
            "module Library\ntype Token =\n    { Value: int }\nval calculate:\n    Token -> int\n"
        )

        File.WriteAllText(
            Path.Combine(projectDir, "Library.fs"),
            "module Library\ntype Token = { Value: int }\nlet calculate (token: Token) = token.Value + 1\n"
        )

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith successBuild compileListOptions tmpDir testChecker 1 (createNoopSink ())

            Console.SetError(oldErr)
            test <@ exitCode = 0 @>

            let db = Database.create (Path.Combine(tmpDir, ".test-prune.db"))

            let owns file target =
                db.GetDependenciesFromFile file
                |> List.exists (fun edge -> edge.FromSymbol = "Library.calculate" && edge.ToSymbol = target)

            test <@ owns "src/Lib/Library.fsi" "Library.Token" @>
            test <@ owns "src/Lib/Library.fs" "Microsoft.FSharp.Core.Operators.(+)" @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    /// A test project whose middle compile item carries an MSBuild `Condition` that
    /// evaluates false, and does not type-check on its own (it references a project
    /// that is absent, the way an optional sibling checkout would be).
    let private writeConditionalProject (tmpDir: string) =
        let projectDir = Path.Combine(tmpDir, "tests", "T")
        Directory.CreateDirectory(projectDir) |> ignore

        File.WriteAllText(
            Path.Combine(projectDir, "T.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="Lib.fs" /><Compile Include="Optional.fs" Condition="Exists('../../../Absent/Absent.fsproj')" /><Compile Include="Tests.fs" /></ItemGroup></Project>"""
        )

        File.WriteAllText(Path.Combine(projectDir, "Lib.fs"), "module Lib\nlet add a b = a + b\n")

        File.WriteAllText(
            Path.Combine(projectDir, "Optional.fs"),
            "module Optional\nlet routes = Absent.Route.enumerate ()\n"
        )

        File.WriteAllText(
            Path.Combine(projectDir, "Tests.fs"),
            "module Tests\ntype FactAttribute() =\n    inherit System.Attribute()\n[<Fact>]\nlet ``adds`` () = Lib.add 1 2 |> ignore\n"
        )

        projectDir

    /// What MSBuild evaluates for the project above: the conditional item is excluded.
    let private conditionEvaluatedOptions (projectDir: string) : ProjectOptionsProvider =
        fun checker fsprojPath ->
            let options = scriptOptions checker fsprojPath

            { options with
                SourceFiles = [| Path.Combine(projectDir, "Lib.fs"); Path.Combine(projectDir, "Tests.fs") |] }

    [<Fact>]
    let ``a compile item an MSBuild condition excludes is skipped and the project's tests are still indexed`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let projectDir = writeConditionalProject tmpDir
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith
                    successBuild
                    (conditionEvaluatedOptions projectDir)
                    tmpDir
                    testChecker
                    1
                    (createNoopSink ())

            Console.SetError(oldErr)
            let stderr = sw.ToString()
            test <@ exitCode = 0 @>

            let db = Database.create (Path.Combine(tmpDir, ".test-prune.db"))

            test <@ db.GetTestMethodsInFile "tests/T/Tests.fs" |> List.map _.TestMethod = [ "adds" ] @>

            test <@ db.GetSymbolsInFile "tests/T/Optional.fs" |> List.isEmpty @>
            test <@ stderr.Contains "not analyzed: tests/T/Optional.fs" @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    /// AUTOMATION-1427. A compile item whose MSBuild condition flips with no source edit
    /// (a sibling checkout appearing) changes what the project compiles. The project's
    /// cache key hashed the STATIC compile list, so the project counted as unchanged and
    /// kept an index without the item.
    [<Fact>]
    let ``a condition flip with no source edit re-indexes the project`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let projectDir = Path.Combine(tmpDir, "tests", "F")
        Directory.CreateDirectory(projectDir) |> ignore

        File.WriteAllText(
            Path.Combine(projectDir, "F.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="Lib.fs" /><Compile Include="Extra.fs" Condition="Exists('../../../Sibling/Sibling.fsproj')" /><Compile Include="Tests.fs" /></ItemGroup></Project>"""
        )

        File.WriteAllText(Path.Combine(projectDir, "Lib.fs"), "module Lib\nlet add a b = a + b\n")

        File.WriteAllText(
            Path.Combine(projectDir, "Extra.fs"),
            "module Extra\ntype FactAttribute() =\n    inherit System.Attribute()\n[<Fact>]\nlet ``extra`` () = Lib.add 2 3 |> ignore\n"
        )

        File.WriteAllText(
            Path.Combine(projectDir, "Tests.fs"),
            "module Tests\ntype FactAttribute() =\n    inherit System.Attribute()\n[<Fact>]\nlet ``adds`` () = Lib.add 1 2 |> ignore\n"
        )

        // What MSBuild evaluates: Extra.fs only while the sibling checkout exists.
        let mutable siblingPresent = false

        let evaluated: ProjectOptionsProvider =
            fun checker fsprojPath ->
                let options = scriptOptions checker fsprojPath

                let sources =
                    [ yield Path.Combine(projectDir, "Lib.fs")
                      if siblingPresent then
                          yield Path.Combine(projectDir, "Extra.fs")
                      yield Path.Combine(projectDir, "Tests.fs") ]

                { options with
                    SourceFiles = Array.ofList sources }

        let index () =
            runIndexWith successBuild evaluated tmpDir testChecker 1 (createNoopSink ())

        let oldErr = Console.Error
        Console.SetError(new StringWriter())

        try
            test <@ index () = 0 @>
            let db = Database.create (Path.Combine(tmpDir, ".test-prune.db"))
            test <@ db.GetTestMethodsInFile "tests/F/Extra.fs" |> List.isEmpty @>

            siblingPresent <- true
            test <@ index () = 0 @>

            let db = Database.create (Path.Combine(tmpDir, ".test-prune.db"))
            test <@ db.GetTestMethodsInFile "tests/F/Extra.fs" |> List.map _.TestMethod = [ "extra" ] @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``a file that cannot be analyzed fails the index naming the file and the reason`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let projectDir = writeConditionalProject tmpDir
        let testsFile = Path.Combine(projectDir, "Tests.fs")

        // The file is in the evaluated project, but it cannot be read.
        File.SetUnixFileMode(testsFile, UnixFileMode.None)
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith
                    successBuild
                    (conditionEvaluatedOptions projectDir)
                    tmpDir
                    testChecker
                    1
                    (createNoopSink ())

            Console.SetError(oldErr)
            let stderr = sw.ToString()
            test <@ exitCode = 1 @>
            test <@ stderr.Contains "Error analyzing tests/T/Tests.fs (project T): " @>
            test <@ stderr.Contains "denied" @>
            test <@ stderr.Contains "Indexing failed for 1 project(s): T" @>
            test <@ Database.create(Path.Combine(tmpDir, ".test-prune.db")).IsIndexIncomplete() @>
        finally
            Console.SetError(oldErr)
            File.SetUnixFileMode(testsFile, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``a loaded project listing none of its compile items fails the index`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        writeConditionalProject tmpDir |> ignore

        let noSources: ProjectOptionsProvider =
            fun checker fsprojPath ->
                { scriptOptions checker fsprojPath with
                    SourceFiles = [||] }

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith successBuild noSources tmpDir testChecker 1 (createNoopSink ())

            Console.SetError(oldErr)
            test <@ exitCode = 1 @>

            test
                <@
                    sw.ToString().Contains
                        "Error loading T: the loaded project lists none of its 3 compile item(s) as a source file"
                @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``returns 1 when build fails`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            test <@ runIndexWith failBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()) = 1 @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``concurrent index cannot write or complete ahead of the active owner`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        use enteredBuild = new Threading.ManualResetEventSlim(false)
        use releaseBuild = new Threading.ManualResetEventSlim(false)

        let blockingBuild: BuildRunner =
            fun _ ->
                enteredBuild.Set()
                releaseBuild.Wait()
                0

        try
            let first =
                Threading.Tasks.Task.Run(fun () ->
                    runIndexWith blockingBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()))

            test <@ enteredBuild.Wait(TestHelpers.HangWait) @>

            let second =
                runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())

            test <@ second = 1 @>
            test <@ Database.create(Path.Combine(tmpDir, ".test-prune.db")).IsIndexIncomplete() @>

            releaseBuild.Set()
            test <@ first.Result = 0 @>

            test
                <@
                    Database.create(Path.Combine(tmpDir, ".test-prune.db")).IsIndexIncomplete()
                    |> not
                @>
        finally
            releaseBuild.Set()
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``selection widens when completed index generation changes during its snapshot`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore

        try
            test <@ runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()) = 0 @>

            let inner =
                Database.create (Path.Combine(tmpDir, ".test-prune.db")) |> toSymbolStore

            let generationReads = ref 0

            let interleaved =
                { inner with
                    GetIndexState =
                        fun () ->
                            generationReads.Value <- generationReads.Value + 1

                            if generationReads.Value = 1 then
                                IndexState.Complete "generation-1"
                            else
                                IndexState.Complete "generation-2" }

            match analyzeChanges (fun () -> Ok "") tmpDir interleaved testChecker (createNoopSink ()) with
            | Ok(RunAll(AnalysisFailedFallback reason), _) ->
                test <@ reason.Contains("changed while selecting", StringComparison.Ordinal) @>
            | other -> failwith $"changed generation must force RunAll, got %A{other}"
        finally
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``indexes a simple project with one source file`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(srcDir) |> ignore

        // Create a minimal .fsproj
        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <Compile Include="Lib.fs" />
  </ItemGroup>
</Project>"""
        )

        // Create a source file
        let libSource = "module Lib\nlet add x y = x + y\nlet multiply x y = x * y\n"
        File.WriteAllText(Path.Combine(srcDir, "Lib.fs"), libSource)

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())

            test <@ exitCode = 0 @>

            // Verify the DB was populated
            let dbPath = Path.Combine(tmpDir, ".test-prune.db")
            let db = Database.create dbPath
            let symbols = db.GetAllSymbolNames()
            test <@ symbols.Count > 0 @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``analysis failure fails indexing and preserves the last complete project graph`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(srcDir) |> ignore

        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <Compile Include="Lib.fs" />
  </ItemGroup>
</Project>"""
        )

        let sourceFile = Path.Combine(srcDir, "Lib.fs")
        File.WriteAllText(sourceFile, "module Lib\nlet preservedSymbol = 42\n")

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            test <@ runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()) = 0 @>

            let dbPath = Path.Combine(tmpDir, ".test-prune.db")
            let beforeFailure = Database.create(dbPath).GetAllSymbolNames() |> Set.ofSeq

            test
                <@
                    beforeFailure
                    |> Set.exists _.EndsWith("preservedSymbol", StringComparison.Ordinal)
                @>

            File.WriteAllText(sourceFile, "module Lib\nlet definitelyBroken =\n")

            let failedExit =
                runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())

            let afterFailure = Database.create(dbPath).GetAllSymbolNames() |> Set.ofSeq

            test <@ failedExit = 1 @>
            test <@ afterFailure = beforeFailure @>
            test <@ sw.ToString().Contains("indexing failed", StringComparison.OrdinalIgnoreCase) @>

            let failedDb = Database.create dbPath
            test <@ failedDb.IsIndexIncomplete() @>

            let upstreamOnlyDiff =
                "diff --git a/src/Upstream.fs b/src/Upstream.fs\n--- a/src/Upstream.fs\n+++ b/src/Upstream.fs\n"

            match
                analyzeChanges
                    (fun () -> Ok upstreamOnlyDiff)
                    tmpDir
                    (toSymbolStore failedDb)
                    testChecker
                    (createNoopSink ())
            with
            | Ok(RunAll(AnalysisFailedFallback reason), _) ->
                test <@ reason.Contains("previous index", StringComparison.OrdinalIgnoreCase) @>
            | other -> failwith $"incomplete index must force RunAll, got %A{other}"

            File.WriteAllText(sourceFile, "module Lib\nlet preservedSymbol = 43\n")
            test <@ runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()) = 0 @>
            test <@ Database.create(dbPath).IsIndexIncomplete() |> not @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``retry after a failed dependency-forced project bypasses matching cache keys`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let aDir = Path.Combine(tmpDir, "src", "A")
        let bDir = Path.Combine(tmpDir, "src", "B")
        Directory.CreateDirectory(aDir) |> ignore
        Directory.CreateDirectory(bDir) |> ignore

        File.WriteAllText(
            Path.Combine(aDir, "A.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="A.fs" /></ItemGroup></Project>"""
        )

        File.WriteAllText(
            Path.Combine(bDir, "B.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="B.fs" /><ProjectReference Include="../A/A.fsproj" /></ItemGroup></Project>"""
        )

        let aSource = Path.Combine(aDir, "A.fs")
        let bSource = Path.Combine(bDir, "B.fs")
        File.WriteAllText(aSource, "module A\nlet value = 1\n")
        File.WriteAllText(bSource, "module B\nlet value = 2\n")

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            test <@ runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()) = 0 @>

            let db = Database.create (Path.Combine(tmpDir, ".test-prune.db"))
            let bRelative = Path.GetRelativePath(tmpDir, bSource).Replace('\\', '/')

            use conn = db.OpenConnection()
            use deleteKey = conn.CreateCommand()
            deleteKey.CommandText <- "DELETE FROM file_keys WHERE source_file = @sourceFile"
            deleteKey.Parameters.AddWithValue("@sourceFile", bRelative) |> ignore
            deleteKey.ExecuteNonQuery() |> ignore

            File.WriteAllText(aSource, "module A\nlet value = 1000\n")

            let failB: ProjectOptionsProvider =
                fun checker fsprojPath ->
                    if Path.GetFileNameWithoutExtension(fsprojPath) = "B" then
                        failwith "deterministic B analysis failure"
                    else
                        scriptOptions checker fsprojPath

            test <@ runIndexWith successBuild failB tmpDir testChecker 1 (createNoopSink ()) = 1 @>
            test <@ Database.create(Path.Combine(tmpDir, ".test-prune.db")).IsIndexIncomplete() @>

            let mutable bWasReanalyzed = false

            let trackB: ProjectOptionsProvider =
                fun checker fsprojPath ->
                    if Path.GetFileNameWithoutExtension(fsprojPath) = "B" then
                        bWasReanalyzed <- true

                    scriptOptions checker fsprojPath

            test <@ runIndexWith successBuild trackB tmpDir testChecker 1 (createNoopSink ()) = 0 @>
            test <@ bWasReanalyzed @>

            test
                <@
                    Database.create(Path.Combine(tmpDir, ".test-prune.db")).IsIndexIncomplete()
                    |> not
                @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``a project whose dependency changed re-analyses its unchanged files`` () =
        // AUTOMATION-1571, item F: the changed dependency missed the project-level cache, and
        // then every file was served from its own cache entry, edges to the old symbols and all.
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let libDir = Path.Combine(tmpDir, "src", "Lib")
        let testsDir = Path.Combine(tmpDir, "tests", "LibTests")
        Directory.CreateDirectory libDir |> ignore
        Directory.CreateDirectory testsDir |> ignore

        File.WriteAllText(
            Path.Combine(libDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="Lib.fs" /></ItemGroup></Project>"""
        )

        File.WriteAllText(
            Path.Combine(testsDir, "LibTests.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="LibTests.fs" /><ProjectReference Include="../../src/Lib/Lib.fsproj" /></ItemGroup></Project>"""
        )

        let libSource = Path.Combine(libDir, "Lib.fs")
        File.WriteAllText(libSource, "module Lib\nlet value = 1\n")
        File.WriteAllText(Path.Combine(testsDir, "LibTests.fs"), "module LibTests\nlet check = 2\n")

        let analysedBy () =
            let analysed = System.Collections.Concurrent.ConcurrentQueue<string>()

            let sink =
                createAuditSink (fun event ->
                    async {
                        match event.Event with
                        | FileAnalyzedEvent(path, _, _, _) -> analysed.Enqueue path
                        | _ -> ()
                    })

            test <@ runIndexWith successBuild scriptOptions tmpDir testChecker 1 sink = 0 @>
            test <@ sink.Flush() = Flushed @>
            Set.ofSeq analysed

        let oldErr = Console.Error
        Console.SetError(new StringWriter())

        try
            let both = set [ "src/Lib/Lib.fs"; "tests/LibTests/LibTests.fs" ]
            test <@ analysedBy () = both @>
            // Guard: with nothing changed the cache serves both.
            test <@ analysedBy () = Set.empty @>

            File.WriteAllText(libSource, "module Lib\nlet value = 1000\n")
            test <@ analysedBy () = both @>
        finally
            Console.SetError oldErr
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``returns 0 with no projects`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            test <@ runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()) = 0 @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    /// An unchanged project is still evaluated, because only evaluation sees an MSBuild
    /// condition flip (AUTOMATION-1427), and then skipped: none of its files is analyzed.
    [<Fact>]
    let ``an unchanged project is evaluated and then skipped`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(srcDir) |> ignore

        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <Compile Include="Lib.fs" />
  </ItemGroup>
</Project>"""
        )

        File.WriteAllText(Path.Combine(srcDir, "Lib.fs"), "module Lib\nlet add x y = x + y\n")

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            // First index populates the hash
            runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())
            |> ignore

            // Second index: the project is evaluated, its evaluated compile list is
            // unchanged, so it is skipped.
            let mutable getOptionsCalled = false

            let trackingOptions: ProjectOptionsProvider =
                fun checker fsprojPath ->
                    getOptionsCalled <- true
                    scriptOptions checker fsprojPath

            let second = new StringWriter()
            Console.SetError(second)

            let exitCode =
                runIndexWith successBuild trackingOptions tmpDir testChecker 1 (createNoopSink ())

            Console.SetError(oldErr)
            test <@ exitCode = 0 @>
            test <@ getOptionsCalled @>
            test <@ second.ToString().Contains "Lib: unchanged, skipping" @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``skips unchanged files when project hash changes`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(srcDir) |> ignore

        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <Compile Include="Lib.fs" />
  </ItemGroup>
</Project>"""
        )

        File.WriteAllText(Path.Combine(srcDir, "Lib.fs"), "module Lib\nlet add x y = x + y\n")

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            // First index: analyzes Lib.fs
            runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())
            |> ignore

            let dbPath = Path.Combine(tmpDir, ".test-prune.db")
            let db = Database.create dbPath

            let relPath =
                Path.GetRelativePath(tmpDir, Path.Combine(srcDir, "Lib.fs")).Replace('\\', '/')

            let originalFileKey = db.GetFileKey(relPath)
            test <@ originalFileKey.IsSome @>

            // Add a second file to change the project hash, but don't touch Lib.fs
            File.WriteAllText(
                Path.Combine(srcDir, "Lib.fsproj"),
                """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <Compile Include="Lib.fs" />
    <Compile Include="Lib2.fs" />
  </ItemGroup>
</Project>"""
            )

            File.WriteAllText(Path.Combine(srcDir, "Lib2.fs"), "module Lib2\nlet mul x y = x * y\n")

            // Second index: project hash changed (new file), but Lib.fs unchanged
            runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())
            |> ignore

            // Lib.fs file key should be unchanged (it was loaded from cache, not re-analyzed)
            test <@ db.GetFileKey(relPath) = originalFileKey @>

            // Lib.fs should still have symbols
            let symbols = db.GetSymbolsInFile(relPath)
            test <@ symbols |> List.isEmpty |> not @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``a project rebuild keeps the attributes of the files it did not re-analyse`` () =
        // AUTOMATION-1453. A later file of the project changes, so the project is rebuilt
        // with the unchanged earlier file's results read from the store. Those results had
        // no attributes, and the rebuild deletes the file's attribute rows before writing
        // what it is handed, so a CompositionRoot or Inline barrier vanished.
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(srcDir) |> ignore

        let writeProject (files: string list) =
            let items =
                files
                |> List.map (fun f -> $"""    <Compile Include="%s{f}" />""")
                |> String.concat "\n"

            File.WriteAllText(
                Path.Combine(srcDir, "Lib.fsproj"),
                $"""<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
%s{items}
  </ItemGroup>
</Project>"""
            )

        writeProject [ "Lib.fs" ]

        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fs"),
            "module Lib\n\ntype CompositionRootAttribute() =\n    inherit System.Attribute()\n\n[<CompositionRoot>]\nlet wire () = 1\n"
        )

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let dbPath = Path.Combine(tmpDir, ".test-prune.db")
            let db = Database.create dbPath

            let barrierOnWire () =
                db.GetAttributesForSymbol "Lib.wire"
                |> List.exists (fun (name, _) -> name = "CompositionRootAttribute")

            test <@ runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()) = 0 @>
            // Positive control: the live analysis stored the barrier.
            test <@ barrierOnWire () @>

            // A second, later file changes the project; Lib.fs is unchanged and comes
            // from the store.
            writeProject [ "Lib.fs"; "Lib2.fs" ]
            File.WriteAllText(Path.Combine(srcDir, "Lib2.fs"), "module Lib2\nlet mul x y = x * y\n")

            test <@ runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ()) = 0 @>
            // Positive control: only Lib2.fs was analysed; Lib.fs's result came from the store.
            test <@ sw.ToString().Contains "(1/2 files analyzed)" @>
            test <@ barrierOnWire () @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``prints warning when dropped edges occur`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(srcDir) |> ignore

        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <Compile Include="Lib.fs" />
  </ItemGroup>
</Project>"""
        )

        // Module-level "do" expression references x but isn't inside a let binding,
        // so findEnclosing returns None and the edge is dropped.
        File.WriteAllText(Path.Combine(srcDir, "Lib.fs"), "module Lib\nlet x = 1\ndo printfn \"%d\" x\n")

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())

            test <@ exitCode = 0 @>
            let errOutput = sw.ToString()
            test <@ errOutput.Contains("dropped") @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``prints warning when filtered symbols occur`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(srcDir) |> ignore

        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <Compile Include="Lib.fs" />
  </ItemGroup>
</Project>"""
        )

        // Local let binding inside a function gets filtered (not module-level or type member).
        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fs"),
            "module Lib\nlet outer () =\n    let inner x = x + 1\n    inner 42\n"
        )

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())

            test <@ exitCode = 0 @>
            let errOutput = sw.ToString()
            test <@ errOutput.Contains("Filtered") @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``invalid fsproj fails indexing and retains incomplete marker`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Bad")
        Directory.CreateDirectory(srcDir) |> ignore

        // Invalid XML in .fsproj causes parseProjectFile to throw
        File.WriteAllText(Path.Combine(srcDir, "Bad.fsproj"), "not valid xml")

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())

            test <@ exitCode = 1 @>
            let errOutput = sw.ToString()
            test <@ errOutput.Contains("Error parsing") @>
            test <@ Database.create(Path.Combine(tmpDir, ".test-prune.db")).IsIndexIncomplete() @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``skips missing source files listed in fsproj`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        let srcDir = Path.Combine(tmpDir, "src", "Lib")
        Directory.CreateDirectory(srcDir) |> ignore

        File.WriteAllText(
            Path.Combine(srcDir, "Lib.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <Compile Include="Exists.fs" />
    <Compile Include="Missing.fs" />
  </ItemGroup>
</Project>"""
        )

        // Only create Exists.fs, not Missing.fs
        File.WriteAllText(Path.Combine(srcDir, "Exists.fs"), "module Exists\nlet y = 42\n")

        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            let exitCode =
                runIndexWith successBuild scriptOptions tmpDir testChecker 1 (createNoopSink ())

            test <@ exitCode = 0 @>

            // Verify the existing file was still indexed
            let dbPath = Path.Combine(tmpDir, ".test-prune.db")
            let db = Database.create dbPath
            let symbols = db.GetAllSymbolNames()
            test <@ symbols.Count > 0 @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

[<Collection("Console")>]
module ``runCommand`` =

    [<Fact>]
    let ``Help command returns 0`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(Path.Combine(tmpDir, ".jj")) |> ignore
        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            let parsed =
                { Command = Help
                  RepoRoot = Some tmpDir }

            test <@ runCommand parsed = 0 @>
            test <@ sw.ToString().Contains("TestPrune") @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``Help command with explicit repo root`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(Path.Combine(tmpDir, ".jj")) |> ignore
        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            let parsed =
                { Command = Help
                  RepoRoot = Some tmpDir }

            let result = runCommand parsed
            test <@ result = 0 @>
        finally
            Console.SetOut(oldOut)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``outside any repository returns 1 without exiting the process`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)

        try
            // Precondition: nothing above the temp dir is a jj/git repository.
            test <@ findRepoRoot tmpDir = None @>

            let parsed = { Command = Status; RepoRoot = None }

            // Reaching the assertions at all proves the process was not hard-exited.
            test <@ runCommandFrom tmpDir parsed = 1 @>
            test <@ sw.ToString().Contains("Error: not in a jj or git repository") @>
        finally
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

    [<Fact>]
    let ``Help outside any repository prints usage and returns 0`` () =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-test"
        Directory.CreateDirectory(tmpDir) |> ignore
        let out = new StringWriter()
        let err = new StringWriter()
        let oldOut = Console.Out
        let oldErr = Console.Error
        Console.SetOut(out)
        Console.SetError(err)

        try
            // Precondition: nothing above the temp dir is a jj/git repository.
            test <@ findRepoRoot tmpDir = None @>

            let parsed = { Command = Help; RepoRoot = None }

            test <@ runCommandFrom tmpDir parsed = 0 @>
            test <@ out.ToString().Contains("TestPrune") @>
            test <@ not (err.ToString().Contains("not in a jj or git repository")) @>
        finally
            Console.SetOut(oldOut)
            Console.SetError(oldErr)
            Directory.Delete(tmpDir, true)

[<Collection("Console")>]
module ``main`` =

    [<Fact>]
    let ``help returns 0`` () =
        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            test <@ main [| "help" |] = 0 @>
        finally
            Console.SetOut(oldOut)

    [<Fact>]
    let ``--help returns 0`` () =
        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            test <@ main [| "--help" |] = 0 @>
        finally
            Console.SetOut(oldOut)

    [<Fact>]
    let ``-h returns 0`` () =
        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            test <@ main [| "-h" |] = 0 @>
        finally
            Console.SetOut(oldOut)

    [<Fact>]
    let ``empty args returns 0 (shows help)`` () =
        let sw = new StringWriter()
        let oldOut = Console.Out
        Console.SetOut(sw)

        try
            test <@ main [||] = 0 @>
        finally
            Console.SetOut(oldOut)

    [<Fact>]
    let ``unknown command returns 1`` () =
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)
        let oldOut = Console.Out
        Console.SetOut(new StringWriter())

        try
            test <@ main [| "unknown" |] = 1 @>
            let errOutput = sw.ToString()
            test <@ errOutput.Contains("Error") @>
        finally
            Console.SetError(oldErr)
            Console.SetOut(oldOut)

    [<Fact>]
    let ``invalid parallelism returns 1`` () =
        let sw = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(sw)
        let oldOut = Console.Out
        Console.SetOut(new StringWriter())

        try
            test <@ main [| "--parallelism"; "abc"; "index" |] = 1 @>
        finally
            Console.SetError(oldErr)
            Console.SetOut(oldOut)

[<Collection("Console")>]
module ``Example solution integration`` =

    let private exampleChecker = createChecker ()

    /// Fake build runner that always succeeds.
    let private successBuild: BuildRunner = fun _ -> 0

    /// Fake project options provider using script options (no MSBuild needed).
    /// Gets script options from the first file, then overrides SourceFiles to include all compile files.
    let private scriptOptions: ProjectOptionsProvider =
        fun checker fsprojPath ->
            let compileFiles, _ = parseProjectFile fsprojPath
            let existingFiles = compileFiles |> List.filter File.Exists

            match existingFiles with
            | firstFile :: _ ->
                let source = File.ReadAllText(firstFile)

                let baseOptions =
                    getScriptOptions checker firstFile source |> Async.RunSynchronously

                { baseOptions with
                    SourceFiles = existingFiles |> Array.ofList }
            | _ ->
                { ProjectFileName = fsprojPath
                  ProjectId = None
                  SourceFiles = [||]
                  OtherOptions = [||]
                  ReferencedProjects = [||]
                  IsIncompleteTypeCheckEnvironment = false
                  UseScriptResolutionRules = true
                  LoadTime = DateTime.Now
                  UnresolvedReferences = None
                  OriginalLoadReferences = []
                  Stamp = None }

    let private findRepoRootFromAssembly () =
        let assemblyLocation = Assembly.GetExecutingAssembly().Location
        let assemblyDir = Path.GetDirectoryName(assemblyLocation)

        match findRepoRoot assemblyDir with
        | Some root -> root
        | None -> failwith "Could not find repo root from test assembly location"

    let private exampleSource () =
        Path.Combine(findRepoRootFromAssembly (), "examples", "SampleSolution")

    /// Copy the example solution's sources to a unique temp directory so tests can run in parallel.
    let private copyDir (sourceDir: string) (destDir: string) =
        for filePath in TestPrune.SafeWalk.enumerateFiles "*" sourceDir do
            let copy = filePath.Replace(sourceDir, destDir)
            Directory.CreateDirectory(Path.GetDirectoryName copy) |> ignore
            File.Copy(filePath, copy, true)

    let private withExampleCopy (f: string -> unit) =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "tp-example"
        Directory.CreateDirectory(tmpDir) |> ignore
        copyDir (exampleSource ()) tmpDir

        try
            f tmpDir
        finally
            if Directory.Exists(tmpDir) then
                Directory.Delete(tmpDir, true)

    let private suppressError (f: unit -> 'a) =
        let oldErr = Console.Error
        Console.SetError(new StringWriter())

        try
            f ()
        finally
            Console.SetError(oldErr)

    let private indexExample (root: string) =
        suppressError (fun () -> runIndexWith successBuild scriptOptions root exampleChecker 1 (createNoopSink ()))
        |> ignore

    [<Fact>]
    let ``runIndexWith indexes the example solution`` () =
        withExampleCopy (fun root ->
            let exitCode =
                suppressError (fun () ->
                    runIndexWith successBuild scriptOptions root exampleChecker 1 (createNoopSink ()))

            test <@ exitCode = 0 @>

            let dbPath = Path.Combine(root, ".test-prune.db")
            let db = Database.create dbPath
            let symbols = db.GetAllSymbolNames()
            test <@ symbols.Count > 0 @>

            // Verify it found symbols from Math.fs
            let hasAdd =
                symbols
                |> Seq.exists (fun s -> s.Contains("add", StringComparison.OrdinalIgnoreCase))

            let hasMultiply =
                symbols
                |> Seq.exists (fun s -> s.Contains("multiply", StringComparison.OrdinalIgnoreCase))

            test <@ hasAdd @>
            test <@ hasMultiply @>)

    [<Fact>]
    let ``runStatusWith after indexing shows no affected tests for empty diff`` () =
        withExampleCopy (fun root ->
            indexExample root

            let fakeDiff: DiffProvider = fun () -> Ok ""

            let exitCode =
                suppressError (fun () -> runStatusWith fakeDiff root (createNoopSink ()))

            test <@ exitCode = 0 @>)

    [<Fact>]
    let ``runStatusWith with fsproj diff triggers RunAll`` () =
        withExampleCopy (fun root ->
            indexExample root

            let fsprojDiff =
                "diff --git a/src/SampleLib/SampleLib.fsproj b/src/SampleLib/SampleLib.fsproj\n"
                + "--- a/src/SampleLib/SampleLib.fsproj\n"
                + "+++ b/src/SampleLib/SampleLib.fsproj\n"
                + "@@ -1 +1 @@\n"
                + "-old\n"
                + "+new\n"

            let fakeDiff: DiffProvider = fun () -> Ok fsprojDiff

            let exitCode =
                suppressError (fun () -> runStatusWith fakeDiff root (createNoopSink ()))

            test <@ exitCode = 0 @>)

    [<Fact>]
    let ``runRunWith with no changes prints nothing to run`` () =
        withExampleCopy (fun root ->
            indexExample root

            let fakeDiff: DiffProvider = fun () -> Ok ""

            let exitCode =
                suppressError (fun () -> runRunWith fakeDiff root (createNoopSink ()))

            test <@ exitCode = 0 @>)

module ``runBoundedDiff`` =

    // `jjDiffProvider` delegates to
    // `runBoundedDiff jjDiffTimeoutMs drainOutputTimeoutMs "jj" "diff --git"`.
    // The command, the WaitForExit bound, AND the post-exit drain bound are injectable so
    // both wedge paths (a hung `jj` and a grandchild-held stdout pipe) are testable with
    // stub commands instead of a real `jj`, which is absent on CI runners. Stubs mirror
    // the sibling TestRunner.runProcessWith `sleep` tests.

    // Happy path: a command that exits 0 within the bound returns Ok with its stdout.
    // `sleep 0` exits 0 immediately with empty stdout, so Ok "" exercises the normal
    // read + zero-exit-code branch without shelling out to jj.
    [<Fact>]
    let ``a command that exits 0 within the bound returns Ok with its stdout`` () =
        test <@ runBoundedDiff 30_000 drainOutputTimeoutMs "sleep" "0" = Ok "" @>

    // A process that outlives the bound is killed and reported as a timeout, NOT waited
    // out. Mirrors the TestRunner `sleep 30` test.
    [<Fact>]
    let ``bounds a wedged diff: kills it and returns a timeout Error`` () =
        // A `sleep 30` left to finish exits 0 and is `Ok ""`, so the timeout Error alone proves
        // it was killed, not waited out: no stopwatch, which a loaded box can push past any bound.
        let result = runBoundedDiff 200 drainOutputTimeoutMs "sleep" "30"

        match result with
        | Error msg -> test <@ msg.Contains "timed out" @>
        | Ok _ -> failwith "expected a timeout Error"

    // Non-zero exit within the bound maps to the jj-diff-failed Error. `sleep` with an
    // invalid interval exits non-zero on both GNU and BSD sleep.
    [<Fact>]
    let ``a command that exits non-zero returns a jj-diff-failed Error`` () =
        match runBoundedDiff 30_000 drainOutputTimeoutMs "sleep" "not-a-number" with
        | Error msg -> test <@ msg.Contains "jj diff failed" @>
        | Ok _ -> failwith "expected a failure Error"

    // A command that cannot be started (missing binary) is caught and surfaced as an Error
    // rather than crashing the CLI.
    [<Fact>]
    let ``a missing binary is caught and returns an Error`` () =
        match runBoundedDiff 30_000 drainOutputTimeoutMs "testprune-no-such-binary-xyz" "" with
        | Error msg -> test <@ msg.Contains "Failed to run jj" @>
        | Ok _ -> failwith "expected a caught Error"

    // The process exits 0 but a grandchild keeps the stdout pipe open, so the post-exit
    // drain never reaches EOF and times out with a non-empty-but-unclosed stream ("done\n"
    // is buffered, EOF never arrives). Returning that as Ok "" would flow on as "zero
    // changed files" and run ZERO tests green, so this asserts Error, not a silent empty
    // Ok. The grandchild shape is driven from a temp script so `/bin/sh <path>` needs no
    // arguments-string quoting, and the drain bound is injected small (500ms) so the wedge
    // surfaces fast instead of at 30s.
    [<Fact>]
    let ``a grandchild-wedged drain surfaces as Error, never a silent empty Ok`` () =
        let script = (FsHotWatch.TestRoots.TestRoot.freshFile "tmp")
        File.WriteAllText(script, "sleep 30 2>/dev/null & echo done\n")

        try
            let result = runBoundedDiff 30_000 500 "/bin/sh" script

            match result with
            | Error msg -> test <@ msg.Contains "drain" @>
            | Ok o -> failwithf "a wedged drain must surface as Error, not a silent Ok %A" o
        finally
            File.Delete script

[<Collection("Console")>]
module ``runWithAuditSink`` =
    open System.Threading.Tasks
    open TestPrune.Tests.TestHelpers

    // The CLI returns straight after the command, and the process exits with it. Before the
    // flush, events still queued in the sink's mailbox at that point were lost. Every insert
    // opens its own SQLite connection, so 200 events are still queued when an unflushed
    // command returns.
    [<Fact>]
    let ``events queued by the command are persisted before it returns`` () =
        withDb (fun db ->
            let sink = createSqliteSink db.InsertEvent "cli-run"

            let exitCode =
                runWithAuditSink (fun s -> s.Flush()) sink (fun s ->
                    for i in 1..200 do
                        s.Post(timestamp (IndexStartedEvent i))

                    3)

            test <@ exitCode = 3 @>
            test <@ (db.GetEvents "cli-run").Length = 200 @>)

    [<Fact>]
    let ``a flush timeout is reported and keeps the command's exit code`` () =
        let release = TaskCompletionSource()
        let sink = createAuditSink (fun _ -> Async.AwaitTask release.Task)
        let stderr = new StringWriter()
        let oldErr = Console.Error
        Console.SetError(stderr)

        try
            let exitCode =
                runWithAuditSink (fun s -> s.FlushWithin 50) sink (fun s ->
                    s.Post(timestamp (IndexStartedEvent 1))
                    0)

            test <@ exitCode = 0 @>
            test <@ stderr.ToString().Contains("audit events for this run may be missing") @>
        finally
            Console.SetError(oldErr)
            release.SetResult()

    // AUTOMATION-1095: a command that throws still has its queued events flushed — the
    // failure path is where the audit record matters most — and its exception still surfaces.
    [<Fact>]
    let ``a command that throws still has its queued events persisted, and the exception surfaces`` () =
        withDb (fun db ->
            let sink = createSqliteSink db.InsertEvent "cli-throw"

            let raised =
                try
                    runWithAuditSink (fun s -> s.Flush()) sink (fun s ->
                        for i in 1..200 do
                            s.Post(timestamp (IndexStartedEvent i))

                        invalidOp "the command failed")
                    |> ignore

                    None
                with :? InvalidOperationException as ex ->
                    Some ex.Message

            test <@ raised = Some "the command failed" @>
            test <@ (db.GetEvents "cli-throw").Length = 200 @>)

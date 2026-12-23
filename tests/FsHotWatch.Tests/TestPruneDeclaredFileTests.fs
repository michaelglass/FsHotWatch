/// Live selection of the classes that declare a file with `[<DependsOnFile>]` or
/// `[<DependsOnGlob>]` (AUTOMATION-1597). The runner writes the filter each launch carries, so
/// every case below reads what really ran: the declaring class alone for an edit to its file,
/// and every project in full for an edit no declaration answers for.
module FsHotWatch.Tests.TestPruneDeclaredFileTests

open System.IO
open Xunit
open Swensen.Unquote
open TestPrune.AstAnalyzer
open TestPrune.ImpactAnalysis
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.PluginHost
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.DeclaredFiles
open FsHotWatch.TestPrune.InputTrees
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport
open FsHotWatch.Cli.IpcParsing

let private symbol name file : SymbolInfo =
    { FullName = name
      Kind = SymbolKind.Value
      Location = InSource(file, 1, 1, $"%s{name}-hash") }

let private testOf project cls : TestMethodInfo =
    { SymbolFullName = $"%s{cls}.works"
      TestProject = project
      TestClass = cls
      TestMethod = "works" }

/// The declarations of the repository below: a file at the root, one under `tests/`, one in
/// build output, and a glob.
let private attributes =
    [ "DataTests", "DependsOnFile", "data/x.json"
      "FixtureTests", "DependsOnFile", "tests/P1/fixture.json"
      "GeneratedTests", "DependsOnFile", "tests/P1/bin/gen.json"
      "GlobTests", "DependsOnGlob", "data/sql/**/*.sql" ]

let private testSource =
    attributes
    |> List.map (fun (cls, attribute, target) ->
        $"[<%s{attribute}(\"%s{target}\")>]\ntype %s{cls}() =\n    member _.works() = ()\n")
    |> String.concat "\n"
    |> (+) "module P1.Tests\n\n"

let private seedIndex (dbPath: string) =
    let db = TestPrune.Database.Database.create dbPath
    let classes = "LibTests" :: (attributes |> List.map (fun (cls, _, _) -> cls))

    db.RebuildProjects(
        [ { AnalysisResult.Create(
                symbol "Lib.f" "src/Lib.fs"
                :: (classes |> List.map (fun cls -> symbol $"%s{cls}.works" "tests/P1/Tests.fs")),
                [ { FromSymbol = "LibTests.works"
                    ToSymbol = "Lib.f"
                    Kind = DependencyKind.Calls
                    Source = "core" } ],
                classes |> List.map (testOf "P1")
            ) with
              Attributes =
                  attributes
                  |> List.map (fun (cls, attribute, target) ->
                      { SymbolFullName = $"%s{cls}.works"
                        AttributeName = attribute + "Attribute"
                        ArgsJson = $"[\"%s{target}\"]" }) } ]
    )

    clearSqlitePoolForDb db

type private Repo =
    { Host: PluginHost
      Root: string
      Runs: string }

let private write (root: string) (rel: string) (text: string) =
    let path = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

/// Land one build and wait for the plugin to settle on it, whether it ran or replayed.
let private landBuild (repo: Repo) =
    let terminal = beginAwaitNextTerminal repo.Host "test-prune"
    repo.Host.EmitBuildCompleted BuildSucceeded
    Assert.True(terminal.Wait(HangWait), "test-prune never reported a terminal status")
    waitForQuiescent repo.Host 20000

let private runsOf (repo: Repo) =
    File.ReadAllLines repo.Runs |> List.ofArray

/// A repository with a green full run behind it, and the plugin's `dependsOn` globs.
let private withVerifiedRepo (dependsOn: string list) (body: Repo -> unit) =
    withTempDir "tp-declared" (fun root ->
        write root "src/Lib.fs" "module Lib\n\n// original\nlet f () = 1\n"
        write root "tests/P1/Tests.fs" testSource

        for rel in
            [ "data/x.json"
              "data/undeclared.json"
              "data/sql/a/q.sql"
              "tests/P1/fixture.json"
              "tests/P1/notes.txt"
              "tests/P1/bin/gen.json" ] do
            write root rel "original"

        let runs = Path.Combine(root, "p1-runs")
        seedBaseline root [ "P1" ]
        let dbPath = Path.Combine(root, "tp.db")
        seedIndex dbPath

        let config =
            { PendingQueueHelpers.flagConfig root "P1" (Path.Combine(root, "never")) with
                // `$0 $1` is the filter `--filter-class <classes>`, or `sh` for a whole-project run.
                Args = $"-c \"echo $0 $1 >> {runs}; exit 0\""
                FilterTemplate = Some "--filter-class {classes}"
                ClassJoin = "," }

        let host =
            PluginHost(
                Unchecked.defaultof<_>,
                root,
                taskCache = (FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache)
            )

        let compiled =
            [ "src/Lib.fs"; "tests/P1/Tests.fs" ]
            |> List.map (fun rel -> AbsFilePath.create (Path.Combine(root, rel)))

        host.WorkStore.PublishProjectModelWithFiles(fixtureModel, Set.ofList compiled)
        host.RegisterHandler(create dbPath root (Some [ config ]) None None None None dependsOn)

        let repo =
            { Host = host
              Root = root
              Runs = runs }

        try
            // The cold scan's checks, which seal the index at the tree the daemon started on.
            emitBatchAndQuiesce host [ Path.Combine(root, "src/Lib.fs") ]
            landBuild repo
            // Positive control: the session's first run takes P1 whole.
            test <@ runsOf repo = [ "sh" ] @>
            body repo
        finally
            host.Teardown())

/// A data-file edit reaches the plugin as a build and nothing else: no file is checked, so no
/// batch seals the index at the new tree.
let private editAndBuild (repo: Repo) (rels: string list) =
    for rel in rels do
        write repo.Root rel "edited"

    landBuild repo

[<Theory(Timeout = 60000)>]
// At the repository root (path B), under a discovery root, in build output (path E), and by glob.
[<InlineData("data/x.json", "DataTests")>]
[<InlineData("tests/P1/fixture.json", "FixtureTests")>]
[<InlineData("tests/P1/bin/gen.json", "GeneratedTests")>]
[<InlineData("data/sql/a/q.sql", "GlobTests")>]
let ``a lone edit to a declared file runs only the class that declares it`` (edited: string, cls: string) =
    withVerifiedRepo [] (fun repo ->
        editAndBuild repo [ edited ]
        test <@ runsOf repo = [ "sh"; $"--filter-class %s{cls}" ] @>

        // The edited tree is verified, and the next edit is measured from it.
        landBuild repo
        test <@ (runsOf repo).Length = 2 @>)

[<Fact(Timeout = 60000)>]
let ``a plugin-level dependsOn over the declared file does not skip its class`` () =
    // Path C: the glob forces a cache miss, and the zero-affected skip then compared trees
    // the edit was in neither of.
    withVerifiedRepo [ "data/x.json" ] (fun repo ->
        editAndBuild repo [ "data/x.json" ]
        test <@ runsOf repo = [ "sh"; "--filter-class DataTests" ] @>)

[<Fact(Timeout = 60000)>]
let ``creating and deleting a declared file each run its class`` () =
    withVerifiedRepo [] (fun repo ->
        File.Delete(Path.Combine(repo.Root, "data/x.json"))
        landBuild repo
        test <@ runsOf repo = [ "sh"; "--filter-class DataTests" ] @>
        editAndBuild repo [ "data/x.json" ]
        test <@ runsOf repo = [ "sh"; "--filter-class DataTests"; "--filter-class DataTests" ] @>)

[<Fact(Timeout = 60000)>]
let ``an undeclared file outside the roots stays unknown`` () =
    withVerifiedRepo [] (fun repo ->
        editAndBuild repo [ "data/undeclared.json" ]
        test <@ runsOf repo = [ "sh" ] @>)

[<Fact(Timeout = 60000)>]
let ``an undeclared file moved beside a declared one runs every project in full`` () =
    withVerifiedRepo [] (fun repo ->
        editAndBuild repo [ "data/x.json"; "tests/P1/notes.txt" ]
        test <@ runsOf repo = [ "sh"; "sh" ] @>)

[<Fact(Timeout = 60000)>]
let ``a symbol-free source edit beside a declared file runs what covers each`` () =
    withVerifiedRepo [] (fun repo ->
        write repo.Root "src/Lib.fs" "module Lib\n\n// edited\nlet f () = 1\n"
        write repo.Root "data/x.json" "edited"
        emitBatchAndQuiesce repo.Host [ Path.Combine(repo.Root, "src/Lib.fs") ]
        landBuild repo
        test <@ runsOf repo = [ "sh"; "--filter-class LibTests,DataTests" ] @>

        let causes =
            match repo.Host.RunCommand("test-scope", [||]) |> Async.RunSynchronously with
            | Some reply -> (parseTestRunReport reply).SelectedBy
            | None -> failwith "no test-scope command"
            |> Option.defaultValue []
            |> List.collect (fun entry -> entry.Causes |> List.map SelectionCause.token)

        test <@ causes = [ "symbol-free-edit"; "declared-file-edit" ] @>)

// --- DeclaredFileEdit.between: what a declaration answers for ---

let private tree (entries: (string * string) list) : ReceiptTree =
    { Identity =
        entries
        |> List.map (fun (path, hash) -> $"%s{path}=%s{hash}")
        |> String.concat ";"
      Entries = entries }

let private index: Index =
    { Dependencies =
        fileDependencies (
            Map.ofList
                [ "DataTests.works", [ "DependsOnFileAttribute", """["data/x.json"]""" ]
                  "BuildTests.works", [ "DependsOnFileAttribute", """["src/P.fsproj"]""" ]
                  "Helper.f", [ "DependsOnFileAttribute", """["data/helper.json"]""" ] ]
        )
      Affected =
        fun seeds ->
            [ for seed, cls in [ "DataTests.works", "DataTests"; "BuildTests.works", "BuildTests" ] do
                  if List.contains seed seeds then
                      testOf "P1" cls ]
            |> AffectedSelection.ofTests
      IsBuildInput = fun rel -> rel.EndsWith ".fsproj" }

let private moved (path: string) =
    DeclaredFileEdit.between index (tree [ path, "1" ]) (tree [ path, "2" ])

[<Fact>]
let ``a declared build input runs its class and is still owed the rest`` () =
    // The project file changes more than the test that reads it, so its move stays in the tree
    // the other rules answer for.
    let edit = moved "src/P.fsproj"
    let current = tree [ "src/P.fsproj", "2" ]
    test <@ DeclaredFileEdit.classesOf edit = Map.ofList [ "P1", [ "BuildTests" ] ] @>
    test <@ DeclaredFileEdit.withoutAnswered edit current = current @>

[<Fact>]
let ``a declaration no runnable test covers answers for nothing`` () =
    test <@ moved "data/helper.json" = DeclaredFileEdit.NotAnswered @>

[<Fact>]
let ``one unreadable declaration answers for nothing, since it may name any file`` () =
    let unreadable =
        { index with
            Dependencies =
                fileDependencies (
                    Map.ofList
                        [ "DataTests.works", [ "DependsOnFileAttribute", """["data/x.json"]""" ]
                          "OtherTests.works", [ "DependsOnGlobAttribute", "[]" ] ]
                ) }

    test
        <@
            DeclaredFileEdit.between unreadable (tree [ "data/x.json", "1" ]) (tree [ "data/x.json", "2" ]) = DeclaredFileEdit.NotAnswered
        @>

[<Fact>]
let ``a project already selected whole stays whole`` () =
    let edit = moved "data/x.json"
    test <@ DeclaredFileEdit.addTo (Map.ofList [ "P1", [] ]) edit = Map.ofList [ "P1", [] ] @>

    test
        <@
            DeclaredFileEdit.addTo (Map.ofList [ "P1", [ "LibTests" ] ]) edit = Map.ofList
                [ "P1", [ "LibTests"; "DataTests" ] ]
        @>

// --- Beside a symbol edit, through the handler ---

[<Fact(Timeout = 60000)>]
let ``the index seal carries over a data edit and not over a source edit`` () =
    withTempDir "tp-carry" (fun root ->
        write root "tests/P1/data.json" "original"
        write root "src/Lib.fs" "module Lib\n"
        let sealedAt = ReceiptInputTree.readTree root
        let disk = ref (sealedAt |> Option.map _.Identity)

        let carry (state: PluginState.TestPruneState) =
            CheckHandlers.carrySeal
                (fun () rel -> rel.EndsWith ".fs")
                (fun () -> disk.Value)
                (fun seal -> disk.Value <- seal)
                (ReceiptInputTree.readTree root)
                state

        let state =
            { (create (Path.Combine(root, "tp.db")) root None None None None None []).Init with
                SealedTree = sealedAt }

        write root "tests/P1/data.json" "edited"
        let carried = carry state
        test <@ carried.SealedTree = ReceiptInputTree.readTree root @>
        test <@ disk.Value = (carried.SealedTree |> Option.map _.Identity) @>

        write root "src/Lib.fs" "module Lib\nlet f () = 1\n"
        test <@ (carry carried).SealedTree = carried.SealedTree @>

        // A flush cleared the seal on disk: the index has rows no seal covers.
        write root "src/Lib.fs" "module Lib\n"
        write root "tests/P1/data.json" "third"
        disk.Value <- None
        test <@ (carry carried).SealedTree = carried.SealedTree @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``with no seal to carry the index is not read`` () =
    // Reading it throws on an index that was never created, and the build that asked then
    // launched nothing.
    withTempDir "tp-no-seal" (fun root ->
        write root "src/Lib.fs" "module Lib\n"
        let tree = ReceiptInputTree.readTree root

        let carry (state: PluginState.TestPruneState) =
            CheckHandlers.carrySeal
                (fun () -> failwith "the index was read")
                (fun () -> None)
                (fun _ -> failwith "a seal was written")
                tree
                state

        let unsealed =
            (create (Path.Combine(root, "tp.db")) root None None None None None []).Init

        test <@ (carry unsealed).SealedTree.IsNone @>
        // Sealed at this very tree already.
        test <@ (carry { unsealed with SealedTree = tree }).SealedTree = tree @>)

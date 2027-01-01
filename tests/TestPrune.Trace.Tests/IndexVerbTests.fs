/// `test-prune-traces index`: the symbol index `--index` reads, built without a daemon.
module TestPrune.Trace.Tests.IndexVerbTests

open System
open System.Diagnostics
open System.IO
open Xunit
open Swensen.Unquote
open TestPrune.Database
open TestPrune.Trace.Cli

/// The real measurements, with the index build replaced by `build`.
let private runWith (build: string -> int) (cwd: string) (args: string list) =
    Program.runWith { Program.measures with Index = build } cwd args

/// A scratch repository: a `.git` marker and one buildable library under src/.
let private scratchRepo () =
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "tp-index-verb"
    let lib = Path.Combine(root, "src", "Lib")
    Directory.CreateDirectory(Path.Combine(root, ".git")) |> ignore
    Directory.CreateDirectory lib |> ignore

    File.WriteAllText(
        Path.Combine(lib, "Lib.fsproj"),
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include=\"Lib.fs\" /></ItemGroup></Project>"
    )

    // `dotnet build <root>` needs one project or solution there.
    File.WriteAllText(
        Path.Combine(root, "Scratch.slnx"),
        "<Solution><Project Path=\"src/Lib/Lib.fsproj\" /></Solution>"
    )

    File.WriteAllText(Path.Combine(lib, "Lib.fs"), "module Lib\nlet add x y = x + y\nlet twice x = add x x\n")
    root

[<Fact>]
let ``index builds the index of the repository around the working directory and returns its exit code`` () =
    let root = scratchRepo ()
    let mutable indexed = []

    let build (repoRoot: string) =
        indexed <- repoRoot :: indexed
        1

    let o = runWith build (Path.Combine(root, "src", "Lib")) [ "index" ]
    test <@ o.Exit = 1 && indexed = [ root ] @>

[<Fact>]
let ``index --help exits 0 and builds nothing, so a caller can ask whether the verb exists`` () =
    let o = runWith (fun _ -> failwith "built") (scratchRepo ()) [ "index"; "--help" ]
    test <@ o.Exit = 0 && o.Stdout = Program.indexUsage + "\n" @>

[<Fact>]
let ``index refuses an unknown argument and a directory outside a repository`` () =
    let refuse _ = failwith "built"
    let unknown = runWith refuse (scratchRepo ()) [ "index"; "--nope" ]

    test
        <@
            unknown.Exit = 2
            && unknown.Stderr.StartsWith "unknown argument --nope\nusage: test-prune-traces index"
        @>

    let outside =
        runWith refuse (Path.GetPathRoot Environment.CurrentDirectory) [ "index" ]

    test <@ outside.Exit = 2 && outside.Stderr.Contains "is not in a jj or git repository" @>

/// Run a tool built beside these tests in `cwd`, as its own process: the index loads the
/// repository's MSBuild, which a test host must not.
let private runTool (dll: string) (cwd: string) (args: string list) =
    let psi =
        ProcessStartInfo("dotnet", WorkingDirectory = cwd, UseShellExecute = false)

    psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, dll))
    args |> List.iter psi.ArgumentList.Add
    use p = Process.Start psi
    p.WaitForExit()
    p.ExitCode

/// What an index holds: its symbols, and the edges out of the one source file.
let private contents (root: string) =
    let db = Database.create (Path.Combine(root, ".test-prune.db"))
    Set.ofList (db.GetAllSymbols()), Set.ofList (db.GetDependenciesFromFile "src/Lib/Lib.fs")

[<Fact>]
let ``index builds the index the test-prune command builds`` () =
    let root = scratchRepo ()
    test <@ runTool "TestPrune.Trace.Cli.dll" root [ "index" ] = 0 @>
    let symbols, edges = contents root
    test <@ symbols |> Set.exists (fun s -> s.FullName = "Lib.add") && not edges.IsEmpty @>

    for file in Directory.GetFiles(root, ".test-prune.db*") do
        File.Delete file

    test <@ runTool "TestPrune.dll" root [ "index" ] = 0 @>
    test <@ contents root = (symbols, edges) @>

/// `[<DependsOnFile>]` and `[<DependsOnGlob>]` through the real CLI, daemon, watcher, build and
/// test runner (AUTOMATION-1597): an edit to a declared file runs the class that declares it,
/// with no command asking for a scan, and no other class.
module FsHotWatch.Tests.DeclaredFileCommandTests

open System.IO
open Xunit
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

/// Three classes that each record that they ran. The attributes are declared here, since
/// TestPrune matches them by name.
let private source =
    """namespace TestPrune

type DependsOnFileAttribute(path: string) =
    inherit System.Attribute()
    member _.Path = path

[<System.AttributeUsage(System.AttributeTargets.All)>]
type DependsOnGlobAttribute(pattern: string) =
    inherit System.Attribute()
    member _.Pattern = pattern

namespace ColdProbe

open System.IO
open TestPrune
open Xunit

module Receipts =
    let record (name: string) =
        let directory = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "fixture-receipts"))
        Directory.CreateDirectory directory |> ignore
        File.AppendAllText(Path.Combine(directory, "ran.txt"), name + "\n")

module Paths =
    [<Literal>]
    let Data = "data"

[<DependsOnFile(Paths.Data + "/x.json")>]
type DataTests() =
    [<Fact>]
    member _.Reads() = Receipts.record "DataTests"

type GlobTests() =
    [<Fact; DependsOnGlob("sql/**/*.sql")>]
    member _.Reads() = Receipts.record "GlobTests"

type OtherTests() =
    [<Fact>]
    member _.Adds() =
        Receipts.record "OtherTests"
        Assert.Equal(2, ColdProbe.Value.answer ())
"""

let private write (root: string) (rel: string) (text: string) =
    let path = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

[<Fact(Timeout = 900000)>]
let ``an edit to a declared file outside the roots runs only its class, with no command asking`` () =
    let clock = budget ()

    withTempDir "fshw-declared-file" (fun root ->
        write root "tests/ColdProbe/ColdProbe.fsproj" project
        write root ".fshw.json" config
        write root "tests/ColdProbe/Tests.fs" source
        writeValue (Path.Combine(root, "tests", "ColdProbe")) "ColdProbe" "2"
        write root "data/x.json" "original"
        write root "sql/a/q.sql" "original"
        write root "data/undeclared.json" "original"
        initialize clock root

        let ran () =
            File.ReadAllLines(Path.Combine(root, "fixture-receipts", "ran.txt"))
            |> Array.toList

        withDaemon clock root (fun cli ->
            assertGreen (check clock root cli)
            let first = ran ()
            Assert.Equal<string list>([ "DataTests"; "GlobTests"; "OtherTests" ], List.sort first)

            /// The classes that run after an edit nothing but the watcher reports.
            let ranAfterEditing (rel: string) =
                let before = (ran ()).Length
                write root rel "edited"

                Assert.True(
                    waitUntilTrue (fun () -> (ran ()).Length > before) (remaining clock 180000),
                    $"no test ran after %s{rel} was edited"
                )

                // The verdict covers the edited tree without running anything more.
                let _, _, verdict as checkedTree = check clock root cli
                assertGreen checkedTree
                Assert.Equal("filtered", verdict.GetProperty("scope").GetProperty("kind").GetString())
                ran () |> List.skip before

            Assert.Equal<string list>([ "DataTests" ], ranAfterEditing "data/x.json")
            Assert.Equal<string list>([ "GlobTests" ], ranAfterEditing "sql/a/q.sql")

            // Undeclared and outside the roots: unknown to fshw, so the green still applies.
            let before = ran ()
            write root "data/undeclared.json" "edited"
            assertGreen (check clock root cli)
            Assert.Equal<string list>(before, ran ())))

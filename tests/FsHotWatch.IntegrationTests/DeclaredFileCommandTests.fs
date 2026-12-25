/// `[<DependsOnFile>]` and `[<DependsOnGlob>]` through the real CLI, daemon, watcher, build and
/// test runner (AUTOMATION-1597): an edit to a declared file runs the class that declares it,
/// with no command asking for a scan, and no other class.
module FsHotWatch.Tests.DeclaredFileCommandTests

open System.IO
open Xunit
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

/// Three classes that each record that they ran, in a file of its own per run: the classes run
/// in parallel, and appends to one shared file overwrote each other. The attributes are declared here, since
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
        File.WriteAllText(Path.Combine(directory, $"{name}.{System.Guid.NewGuid()}"), "")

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

/// How long the watcher may take to report an edit. No bound of fshw's stands behind it: macOS
/// delivers the event, and on 2026-12-24 fseventsd delivered none to any process for 203 s
/// (FSHW-170). The daemon warns of such a stall after 10 s, in the log a failure prints. A stall
/// that outlasts this wait skips the test (`FileEventControl`).
let private deliveryWaitMs = 360000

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

        let receipts () =
            Directory.GetFiles(Path.Combine(root, "fixture-receipts"))
            |> Array.map Path.GetFileName
            |> Set.ofArray

        /// The classes that ran since `before`, once per run.
        let ranSince (before: Set<string>) =
            Set.difference (receipts ()) before
            |> Set.toList
            |> List.map (fun receipt -> receipt.Split('.')[0])

        withDaemon clock root (fun cli ->
            assertGreen (check clock root cli)
            Assert.Equal<string list>([ "DataTests"; "GlobTests"; "OtherTests" ], ranSince Set.empty)

            /// The classes that run after an edit nothing but the watcher reports.
            let ranAfterEditing (rel: string) =
                let before = receipts ()
                write root rel "edited"

                Assert.True(
                    FileEventControl.waitForFileEvent
                        (fun () -> not (List.isEmpty (ranSince before)))
                        (remaining clock deliveryWaitMs),
                    $"no test ran after %s{rel} was edited. Whether macOS delivered any file event is in the daemon's [fsevents] lines below"
                )

                // The verdict covers the edited tree without running anything more.
                let _, _, verdict as checkedTree = check clock root cli
                assertGreen checkedTree
                Assert.Equal("filtered", verdict.GetProperty("scope").GetProperty("kind").GetString())
                ranSince before

            Assert.Equal<string list>([ "DataTests" ], ranAfterEditing "data/x.json")
            Assert.Equal<string list>([ "GlobTests" ], ranAfterEditing "sql/a/q.sql")

            // Undeclared and outside the roots: unknown to fshw, so the green still applies.
            let before = receipts ()
            write root "data/undeclared.json" "edited"
            assertGreen (check clock root cli)
            Assert.Empty(ranSince before)))

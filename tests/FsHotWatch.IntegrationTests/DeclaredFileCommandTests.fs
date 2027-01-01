/// `[<DependsOnFile>]` and `[<DependsOnGlob>]` through the real CLI, daemon, watcher, build and
/// test runner (AUTOMATION-1597): an edit to a declared file runs the class that declares it,
/// with no command asking for a scan, and no other class.
module FsHotWatch.Tests.DeclaredFileCommandTests

open System
open System.IO
open Xunit
open FsHotWatch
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
/// that outlasts this wait skips the test when the independent control got nothing either
/// (`FileEventControl`); the daemon's log is then only quoted (`withDaemonLog`).
let private deliveryWaitMs = 360000

/// `withEnv` changes this process's environment.
[<Collection(LogGlobalCollectionName)>]
type SkipDecisionTests() =
    [<Fact(Timeout = SyncHangBackstopMs)>]
    member _.``the control alone decides between skip and fail, and an unresolved stall in the log is only quoted``() =
        let stall =
            StreamCanary.overdueLine
                "/r/src, /r/tests"
                (TimeSpan.FromSeconds 20.0)
                (StreamCanary.WitnessAnswer.Silent(TimeSpan.FromSeconds 10.0))

        let after line =
            line "/r/src, /r/tests" (TimeSpan.FromSeconds 90.0)

        let late = after StreamCanary.lateLine StreamCanary.Arrival.Event
        let dropped = after StreamCanary.lateLine StreamCanary.Arrival.MustScan
        let never = after StreamCanary.neverLine
        let log lines = String.concat "\n" ("started" :: lines)

        /// How a wait that ended so ends its test, beside this log.
        let ended (ending: FileEventControl.Ending) (lines: string list) =
            let mutable result = None

            // The skip is this test's subject, so it stays off the check's list of skipped tests.
            withEnv FileEventControl.SkipListVariable None (fun () ->
                try
                    Assert.True(FileEventControl.concluded ending, "no test ran")
                with failure ->
                    result <- Some(withDaemonLog (log lines) failure))

            result.Value

        let silence: FileEventControl.Silence =
            { Waited = TimeSpan.FromSeconds 360.0
              ControlWaited = TimeSpan.FromSeconds 350.0
              ControlWrites = 175 }

        let unresolved = [ [ stall ]; [ stall; never ]; [ stall; late; stall ] ]
        let settled = [ []; [ stall; late ]; [ stall; dropped ] ]

        for lines in unresolved @ settled do
            let skipped = ended (FileEventControl.Ending.MachineSilent silence) lines
            Assert.IsType<Xunit.Sdk.SkipException> skipped |> ignore
            // One marker, at the start, or xUnit does not read a skip or shows the marker in its reason.
            Assert.Equal(0, skipped.Message.LastIndexOf Xunit.v3.DynamicSkipToken.Value)
            Assert.Contains(FileEventControl.skipReason silence, skipped.Message)
            Assert.Equal(List.contains lines unresolved, skipped.Message.Contains stall)

            let failed = ended FileEventControl.Ending.TimedOut lines
            Assert.IsNotType<Xunit.Sdk.SkipException> failed |> ignore
            Assert.Contains(log lines, failed.Message)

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

        /// The classes that ran since `before`, however often each did.
        let ranSince (before: Set<string>) =
            Set.difference (receipts ()) before
            |> Set.map (fun receipt -> receipt.Split('.')[0])
            |> Set.toList

        withDaemonLogging clock root (fun cli logged ->
            assertGreen (check clock root cli)
            Assert.Equal<string list>([ "DataTests"; "GlobTests"; "OtherTests" ], ranSince Set.empty)

            /// The classes that run after edits nothing but the watcher reports. One edit is not
            /// enough: on a loaded machine macOS can lose a single FSEvents event for good
            /// (FSHW-237). So the file is edited every 2 s, with new content each time, until the
            /// daemon logs that it noticed. The edits stop there, before the class runs: one made
            /// during the run revokes the run's receipt, and the next check is then a full one.
            let ranAfterEditing (rel: string) =
                let before = receipts ()

                Assert.True(
                    FileEventControl.writeUntilEvent
                        (fun n -> write root rel $"edited %d{n}")
                        (fun () -> logged (Daemon.checkingAfterChangeLine root [ Path.Combine(root, rel) ] 1))
                        (remaining clock deliveryWaitMs),
                    $"the daemon did not notice that %s{rel} was edited. Whether macOS delivered any file event is in the daemon's [fsevents] lines below"
                )

                waitUntilOr
                    $"a test run after the daemon noticed the edit of %s{rel}"
                    (fun () -> not (List.isEmpty (ranSince before)))
                    (remaining clock Int32.MaxValue)

                // The verdict covers the last edit too, and says the declaration selected the run.
                let _, _, verdict as checkedTree = check clock root cli
                assertGreen checkedTree
                Assert.Equal("filtered", verdict.GetProperty("scope").GetProperty("kind").GetString())

                Assert.Contains(
                    TestPrune.SelectionCause.token TestPrune.SelectionCause.DeclaredFileEdit,
                    [ for project in verdict.GetProperty("scope").GetProperty("selectedBy").EnumerateArray() do
                          for cause in project.GetProperty("causes").EnumerateArray() -> cause.GetString() ]
                )

                ranSince before

            Assert.Equal<string list>([ "DataTests" ], ranAfterEditing "data/x.json")
            Assert.Equal<string list>([ "GlobTests" ], ranAfterEditing "sql/a/q.sql")

            // Undeclared and outside the roots: unknown to fshw, so the green still applies.
            let before = receipts ()
            write root "data/undeclared.json" "edited"
            assertGreen (check clock root cli)
            Assert.Empty(ranSince before)))

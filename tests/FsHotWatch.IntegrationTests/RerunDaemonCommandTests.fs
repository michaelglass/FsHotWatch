/// FSHW-221. A filtered `test-rerun` in a workspace with no full-suite baseline and no daemon
/// starts the daemon it leaves running, and that daemon runs only the tests asked for. The
/// full suite it owes waits for `check`. Real commands over an unbuilt two-project tree.
module FsHotWatch.Tests.RerunDaemonCommandTests

open System.IO
open Xunit
open FsHotWatch.Cli
open FsHotWatch.Ipc
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

[<Theory(Timeout = 900000)>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``a filtered rerun's daemon runs no other project until check asks, and check grades them all`` otherPasses =
    let clock = budget ()

    withTempDir "fshw-rerun-daemon" (fun root ->
        // No `beforeRun`: only the daemon's own build produces the test hosts.
        ColdCheckCommandTests.preparePairWith None clock root

        if not otherPasses then
            writeValue (Path.Combine(root, "tests", "ColdB")) "ColdB" "3"

        let cli = cliAssembly ()
        let physical = (run clock root "/bin/pwd" [ "-P" ] |> snd).Trim()
        let pipe = Program.computePipeName physical

        try
            // The idle window is what leaves the daemon running. `env` sets it for this child alone.
            let code, text =
                run
                    clock
                    root
                    "/usr/bin/env"
                    [ "FSHW_IDLE_EXIT_MIN=30"
                      "dotnet"
                      cli
                      "test-rerun"
                      "--project"
                      "ColdA"
                      "--filter-class"
                      "ColdA.Tests" ]

            Assert.True((code = 0), text)
            Assert.True(File.Exists(markerPath root "ColdA"), text)
            Assert.False(File.Exists(markerPath root "ColdB"), text)
            Assert.True(IpcClient.isRunning pipe, $"the rerun left no daemon running:\n%s{text}")

            // Nor does the daemon go on to the full suite once it has answered.
            let rest =
                Async.RunSynchronously(IpcClient.waitForRest pipe (remaining clock 300000), remaining clock 310000)

            Assert.Equal("rest", rest)
            Assert.Single(snapshotRunIds root) |> ignore

            let checkedCode, checkedText, verdict = check clock root cli
            assertScope "full" 2 2 verdict
            assertSuite "ColdA" 1 0 verdict

            if otherPasses then
                assertGreen (checkedCode, checkedText, verdict)
                assertSuite "ColdB" 1 0 verdict
            else
                Assert.True((checkedCode = 1), checkedText)
                assertSuite "ColdB" 0 1 verdict
        finally
            run (budget ()) root "dotnet" [ cli; "stop" ] |> ignore)

/// FSHW-221. A filtered `test-rerun` in a workspace with no full-suite baseline and no daemon
/// starts the daemon it leaves running, and that daemon runs only the tests asked for. The
/// full suite it owes waits for `check`. Real commands over an unbuilt two-project tree.
///
/// FSHW-225. A rerun whose build failed names the compile errors and asks for no test run.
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

/// A hook that leaves a marker in `root` and refuses, as a consumer's stale-assembly gate does.
let private refusingHook root =
    File.WriteAllText(
        Path.Combine(root, "gate.sh"),
        "mkdir -p fixture-receipts\necho ran >> fixture-receipts/gate.txt\necho 'fixture-gate: 1 disagreement' >&2\nexit 1\n"
    )

let private hookRan root =
    File.Exists(Path.Combine(root, "fixture-receipts", "gate.txt"))

/// `fshw <flags> test-rerun` of ColdA's class. An idle window of `idleMin` minutes leaves its
/// daemon running; with `0` and no daemon, the rerun is in-process.
let private rerunColdA idleMin clock root cli flags =
    run
        clock
        root
        "/usr/bin/env"
        ([ $"FSHW_IDLE_EXIT_MIN=%d{idleMin}"; "dotnet"; cli ]
         @ flags
         @ [ "test-rerun"; "--project"; "ColdA"; "--filter-class"; "ColdA.Tests" ])

[<Fact(Timeout = 900000)>]
let ``a rerun whose build failed names the file, line and message, and starts no beforeRun hook`` () =
    let clock = budget ()

    withTempDir "fshw-rerun-broken" (fun root ->
        refusingHook root
        ColdCheckCommandTests.preparePairWith (Some "sh gate.sh") clock root
        let source = Path.Combine(root, "tests", "ColdA")
        writeValue source "ColdA" "notDefinedAnywhere"
        let cli = cliAssembly ()

        let assertNamesTheError (text: string) =
            Assert.Contains("Value.fs(2,", text)
            Assert.Contains("FS0039", text)
            Assert.Contains("notDefinedAnywhere", text)
            Assert.DoesNotContain("fixture-gate", text)
            Assert.False(hookRan root, text)

        try
            let inProcessCode, inProcessText = rerunColdA 0 clock root cli []
            Assert.True((inProcessCode = 1), inProcessText)
            Assert.Contains("in-process", inProcessText)
            assertNamesTheError inProcessText

            // The daemon this rerun starts builds while the rerun waits.
            let code, text = rerunColdA 30 clock root cli []
            Assert.True((code = 1), text)
            assertNamesTheError text

            // The same daemon, asked again with the failure already on record.
            let agentCode, agentText = rerunColdA 30 clock root cli [ "--agent" ]
            Assert.True((agentCode = 1), agentText)
            assertNamesTheError agentText

            // Fixed on disk: the old failure does not answer for the new tree.
            writeValue source "ColdA" "2"
            let _, fixedText = rerunColdA 30 clock root cli []
            Assert.True(hookRan root, fixedText)
            Assert.DoesNotContain("FS0039", fixedText)
        finally
            run (budget ()) root "dotnet" [ cli; "stop" ] |> ignore)

/// The control: with a green build, the hook's refusal is the answer.
[<Fact(Timeout = 900000)>]
let ``a beforeRun hook that refuses after a green build is still reported`` () =
    let clock = budget ()

    withTempDir "fshw-rerun-gate" (fun root ->
        refusingHook root
        ColdCheckCommandTests.preparePairWith (Some "sh gate.sh") clock root
        let cli = cliAssembly ()

        try
            let code, text = rerunColdA 30 clock root cli []
            Assert.True((code <> 0), text)
            Assert.True(hookRan root, text)
            Assert.Contains("fixture-gate: 1 disagreement", text)
            Assert.DoesNotContain("the build failed", text)
            Assert.False(File.Exists(markerPath root "ColdA"), text)
        finally
            run (budget ()) root "dotnet" [ cli; "stop" ] |> ignore)

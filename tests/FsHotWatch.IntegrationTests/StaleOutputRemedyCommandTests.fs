module FsHotWatch.Tests.StaleOutputRemedyCommandTests

open System
open System.IO
open Xunit
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

// FSHW-157: `test-rerun` refuses build output older than its source and prints
// `dotnet fshw rerun build` as the remedy. Real commands only, and no daemon running when each
// one starts: the remedy has to work in the state its reader is in.

/// `ColdCheckFixture.config` without `beforeRun`, whose own build would repair the output
/// before the tests ran and so hide a remedy that built nothing.
let private configWithoutBeforeRun =
    """{
  "build": { "command": "dotnet", "args": "build tests/ColdProbe/ColdProbe.fsproj --disable-build-servers" },
  "format": false,
  "lint": false,
  "tests": {
    "projects": [{
      "project": "ColdProbe",
      "command": "dotnet",
      "args": "run --project tests/ColdProbe/ColdProbe.fsproj --no-build --",
      "filterTemplate": "--filter-class {classes}",
      "classJoin": " "
    }]
  }
}
"""

let private prepare clock root =
    let directory = Path.Combine(root, "tests", "ColdProbe")
    Directory.CreateDirectory directory |> ignore
    File.WriteAllText(Path.Combine(directory, "ColdProbe.fsproj"), project)
    File.WriteAllText(Path.Combine(root, ".fshw.json"), configWithoutBeforeRun)
    writeValue directory "ColdProbe" "2"
    File.WriteAllText(Path.Combine(directory, "Tests.fs"), testSource "ColdProbe")
    initialize clock root

    let code, text =
        run clock root "dotnet" [ "build"; "tests/ColdProbe/ColdProbe.fsproj"; "--disable-build-servers" ]

    Assert.True((code = 0), text)
    directory

let private assertNoDaemon root =
    Assert.False(File.Exists(Path.Combine(root, ".fshw", "daemon.pid")), "a daemon is still running")

[<Fact(Timeout = 900000)>]
let ``with no daemon running, rerun build rebuilds output older than its unchanged source and test-rerun then runs``
    ()
    =
    let clock = budget ()

    withTempDir "fshw-stale-remedy" (fun root ->
        let directory = prepare clock root
        let cli = cliAssembly ()

        let fshw arguments =
            run clock root "dotnet" (cli :: arguments)

        // The full-suite baseline a worker's workspace has. The daemon is stopped after it.
        withDaemon clock root (fun cli -> confirm clock root cli [] |> assertGreen)

        try
            // The same bytes under a newer time: stale to a time comparison, unchanged to a hash.
            let source = Path.Combine(directory, "Value.fs")
            let assembly = Path.Combine(directory, "bin", "Debug", "net10.0", "ColdProbe.dll")
            let touched = DateTime.UtcNow
            File.SetLastWriteTimeUtc(source, touched)
            Assert.True(File.GetLastWriteTimeUtc assembly < touched)
            assertNoDaemon root

            let remedyCode, remedyText = fshw [ "rerun"; "build" ]
            Assert.True((remedyCode = 0), $"the remedy exited {remedyCode}:\n{remedyText}")
            Assert.True(File.GetLastWriteTimeUtc assembly > touched, $"the remedy rebuilt nothing:\n{remedyText}")
            assertNoDaemon root

            let marker = markerPath root "ColdProbe"
            File.Delete marker
            let rerunCode, rerunText = fshw [ "test-rerun"; "--project"; "ColdProbe" ]
            Assert.True((rerunCode = 0), $"test-rerun after the remedy exited {rerunCode}:\n{rerunText}")
            Assert.True(File.Exists marker, $"test-rerun after the remedy did not run the test:\n{rerunText}")
        finally
            // Each command stops the daemon it started; this reaps one a failure left behind.
            fshw [ "stop" ] |> ignore)

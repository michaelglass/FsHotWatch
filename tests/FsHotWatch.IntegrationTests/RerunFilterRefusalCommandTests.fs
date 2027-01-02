/// FSHW-251. xUnit takes a wildcard only at the start or the end of a filter value. A
/// `test-rerun` given one in the middle used to start a daemon, build, and run every
/// `beforeRun` hook before each test host refused the filter. Real commands, over a tree that
/// nothing has built.
module FsHotWatch.Tests.RerunFilterRefusalCommandTests

open System.IO
open Xunit
open FsHotWatch.Cli
open FsHotWatch.Ipc
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

/// `test-rerun` with an idle window, so that a filter that is let through leaves the daemon
/// it started for the test to see. `host` opts in to the repository host, which a command
/// attaches to before it starts anything of its own.
let private rerun clock root cli host filter =
    run
        clock
        root
        "/usr/bin/env"
        ([ "FSHW_IDLE_EXIT_MIN=30"
           $"FSHW_STATE_HOME=%s{root}/state"
           $"%s{RepositoryHostMode.EnvVar}=%s{host}"
           "dotnet"
           cli
           "test-rerun" ]
         @ filter)

[<Theory(Timeout = 900000)>]
[<InlineData("0")>]
[<InlineData("1")>]
let ``a wildcard in the middle of a filter is refused before a daemon, a host, a build or a hook`` host =
    let clock = budget ()

    withTempDir "fshw-rerun-refusal" (fun root ->
        let hook = Path.Combine(root, "hook-ran")
        File.WriteAllText(Path.Combine(root, "gate.sh"), "echo ran > hook-ran\n")
        ColdCheckCommandTests.preparePairWith (Some "sh gate.sh") clock root
        let cli = cliAssembly ()
        let physical = (run clock root "/bin/pwd" [ "-P" ] |> snd).Trim()

        try
            let code, text = rerun clock root cli host [ "--filter-class"; "*Cold*Tests" ]

            Assert.True((code = 3), text)

            Assert.Contains("'*Cold*Tests' is not valid: wildcards may only be at the beginning and/or end", text)

            Assert.False(IpcClient.isRunning (Program.computePipeName physical), text)
            Assert.False(File.Exists(Path.Combine(root, ".fshw", "daemon.pid")), text)
            Assert.False(Directory.Exists(Path.Combine(root, "state")), text)
            Assert.False(Directory.Exists(Path.Combine(root, "tests", "ColdA", "bin")), text)
            Assert.False(File.Exists hook, text)
        finally
            // Only a filter that got through leaves one of these running.
            for stop in [ [ "stop" ]; [ "stop"; "--repository" ] ] do
                run
                    (budget ())
                    root
                    "/usr/bin/env"
                    ([ $"FSHW_STATE_HOME=%s{root}/state"
                       $"%s{RepositoryHostMode.EnvVar}=%s{host}"
                       "dotnet"
                       cli ]
                     @ stop)
                |> ignore)

module FsHotWatch.Tests.CpuLoadTests

// FSHW-123: a SIGTERM to an integration test host while `CpuLoad.withLoad` ran left its
// busy loops running under pid 1, because the `finally` that stops them never runs when the
// host dies by a signal. A real .NET host runs the real `withLoad` here and is stopped the
// same way.

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open Xunit
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ProcessTable

[<DllImport("libc", EntryPoint = "kill", SetLastError = true)>]
extern int private signal(int pid, int signal)

[<Literal>]
let private SIGTERM = 15

[<Literal>]
let private SIGKILL = 9

[<WallClock("a real host is stopped by a real signal and its children must end on their own; the assertions are on which processes outlive it, never on a duration")>]
[<Fact(Timeout = 60000)>]
let ``a host stopped by SIGTERM while withLoad runs leaves no busy loop running`` () =
    withTempDir "cpu-load-host" (fun root ->
        // The fixture is built beside this test project, in its configuration and tfm.
        let fixture =
            FsHotWatch.TestRoots.BuildOutput.path
                "tests/Fixtures/CpuLoadHostFixture"
                "FsHotWatch.CpuLoadHostFixture.dll"

        Assert.True(File.Exists fixture, $"the referenced fixture project must be built: %s{fixture}")
        let receipt = Path.Combine(root, "loops.pids")

        let info =
            ProcessStartInfo(
                Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet")),
                [ fixture; receipt ]
            )

        // The fixture's own directory, never the inherited one, which a parallel daemon
        // test can stand in a scratch project it then deletes (AUTOMATION-1343).
        info.WorkingDirectory <- root
        info.UseShellExecute <- false
        use host = Process.Start info
        let mutable loops: int list = []

        try
            Assert.True(
                waitUntilTrue (fun () -> File.Exists receipt) 20000,
                "positive control: the host must start its loops and announce them"
            )

            loops <- File.ReadAllLines receipt |> Array.map int |> List.ofArray
            Assert.True(loops.Length >= 2, $"withLoad starts at least two loops, the receipt names %A{loops}")
            Assert.True(loops |> List.forall alive, "positive control: the loops run before the signal")

            Assert.Equal(0, signal (host.Id, SIGTERM))
            Assert.True(host.WaitForExit HangWaitMs, "the host must die of the signal")

            let ended = waitUntilTrue (fun () -> loops |> List.forall (alive >> not)) 10000
            let states = describePids (loops |> List.map (fun pid -> ("busy loop", pid)))
            Assert.True(ended, $"the host's busy loops outlived it: %s{states}")
        finally
            // Whatever the verdict, nothing this test started keeps burning the box.
            if not host.HasExited then
                host.Kill()

            loops
            |> List.filter alive
            |> List.iter (fun pid -> signal (pid, SIGKILL) |> ignore))

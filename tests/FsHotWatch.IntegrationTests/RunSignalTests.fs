module FsHotWatch.Tests.RunSignalTests

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch.Tests.TestHelpers

[<DllImport("libc", EntryPoint = "kill", SetLastError = true)>]
extern int private signal(int pid, int signal)

[<Literal>]
let private SIGHUP = 1

[<Literal>]
let private SIGKILL = 9

/// `pid`'s state letter, parent and command, as the OS reports them: `/proc/<pid>/stat`
/// on Linux, `ps` elsewhere. `None` when no such process exists.
let private processState (pid: int) : (string * int * string) option =
    if OperatingSystem.IsLinux() then
        try
            // `pid (comm) state ppid …`; comm may hold spaces and parentheses, so split at
            // the LAST `)`.
            let stat = File.ReadAllText $"/proc/%d{pid}/stat"
            let close = stat.LastIndexOf ')'
            let comm = stat.Substring(stat.IndexOf '(' + 1, close - stat.IndexOf '(' - 1)
            let rest = stat.Substring(close + 2).Split ' '
            Some(rest[0], int rest[1], comm)
        with :? IOException ->
            None
    else
        let info = ProcessStartInfo("ps", [ "-o"; "stat=,ppid=,comm="; "-p"; string pid ])
        // The test assembly's directory outlives every test; the inherited one may not
        // (AUTOMATION-1343).
        info.WorkingDirectory <- FsHotWatch.TestRoots.TestBinary.directory ()
        info.RedirectStandardOutput <- true
        use ps = Process.Start info
        let line = ps.StandardOutput.ReadToEnd().Trim()
        ps.WaitForExit()

        match line.Split([| ' '; '\t' |], 3, StringSplitOptions.RemoveEmptyEntries) with
        | [| state; ppid; comm |] -> Some(state, int ppid, comm)
        | _ -> None

/// Whether `pid` is still running. `kill(pid, 0)` also succeeds for a ZOMBIE — a process
/// that has exited and only waits for its parent (or, orphaned, the reaper it was
/// re-parented to) to collect its status. A zombie runs nothing and holds no resource,
/// so it has not outlived the run.
let private alive (pid: int) =
    signal (pid, 0) = 0
    && (processState pid
        |> Option.forall (fun (state, _, _) -> not (state.StartsWith "Z")))

/// What the OS says about each pid, for a failure message.
let private describePids (pids: (string * int) list) =
    pids
    |> List.map (fun (name, pid) ->
        match processState pid with
        | Some(state, ppid, comm) -> $"%s{name} pid %d{pid}: state %s{state}, parent %d{ppid}, `%s{comm}`"
        | None -> $"%s{name} pid %d{pid}: gone")
    |> String.concat "; "

let private cliAssembly () =
    let assembly =
        FsHotWatch.TestRoots.BuildOutput.path "src/FsHotWatch.Cli" "FsHotWatch.Cli.dll"

    Assert.True(File.Exists assembly, $"build the real CLI before running this integration test: %s{assembly}")
    assembly

let private dotnetHost () =
    Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"))

let private readPid (path: string) =
    match Int32.TryParse((if File.Exists path then File.ReadAllText path else "").Trim()) with
    | true, pid when pid > 0 -> Some pid
    | _ -> None

/// `git init` of a fixture checkout, standing in the fixture: a child given no working
/// directory inherits the test host's, which a parallel daemon test can stand in a scratch
/// project it then deletes (AUTOMATION-1343).
let private gitInitStartInfo (root: string) : ProcessStartInfo =
    ProcessStartInfo("git", [ "init"; "--quiet"; root ], WorkingDirectory = root)

[<Fact>]
let ``a fixture's git init runs in the fixture's own directory`` () =
    // AUTOMATION-1343: a child given no working directory inherits the test host's, which
    // is process-wide and which a parallel daemon test can stand in a scratch project it
    // then deletes.
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-git-init-fixture"
    test <@ (gitInitStartInfo root).WorkingDirectory = root @>

/// A terminal that closes sends SIGHUP. The run must end the way SIGINT and SIGTERM end
/// it: the hook it was interrupted in is reaped, a verdict says the run was signalled,
/// and the exit code is 128 + SIGHUP(1).
[<Fact(Timeout = 120000)>]
let ``SIGHUP during a beforeRun hook reaps the hook and exits 129`` () =
    withTempDir "run-sighup" (fun root ->
        use init = Process.Start(gitInitStartInfo root)
        Assert.True(init.WaitForExit HangWaitMs && init.ExitCode = 0, "git init must make the fixture a checkout")

        let shellPid = Path.Combine(root, "shell.pid")
        let sleepPid = Path.Combine(root, "sleep.pid")

        // The hook's tree is three deep: fshw's shell, the `sh -c` it runs, and the
        // `sleep` that one backgrounds.
        File.WriteAllText(
            Path.Combine(root, ".fshw.json"),
            """{ "beforeRun": "sh -c 'echo $$ > shell.pid; sleep 300 & echo $! > sleep.pid; wait'" }"""
        )

        let info = ProcessStartInfo(dotnetHost ())
        info.WorkingDirectory <- root
        info.UseShellExecute <- false
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true

        for arg in [ cliAssembly (); "check"; "--run-once" ] do
            info.ArgumentList.Add arg

        use cli = Process.Start info
        let stdout = cli.StandardOutput.ReadToEndAsync()
        let stderr = cli.StandardError.ReadToEndAsync()

        try
            Assert.True(
                waitUntilTrue (fun () -> (readPid shellPid).IsSome && (readPid sleepPid).IsSome) 60000,
                "positive control: the beforeRun hook must start and announce its processes"
            )

            let hookShell = (readPid shellPid).Value
            let hookSleep = (readPid sleepPid).Value
            Assert.True(alive hookSleep, "positive control: the hook's child is alive before the signal")

            Assert.Equal(0, signal (cli.Id, SIGHUP))
            Assert.True(cli.WaitForExit HangWaitMs, "the CLI must exit after SIGHUP")

            let output = stdout.Result + "\n" + stderr.Result
            Assert.True((cli.ExitCode = 129), $"expected exit 129, got %d{cli.ExitCode}:\n%s{output}")

            let reaped =
                waitUntilTrue (fun () -> not (alive hookSleep) && not (alive hookShell)) 10000

            let states = describePids [ ("hook shell", hookShell); ("hook sleep", hookSleep) ]
            Assert.True(reaped, $"the hook's process tree must not outlive the run (%s{states}):\n%s{output}")

            let verdict = File.ReadAllText(Path.Combine(root, ".fshw", "verdict.json"))
            Assert.Contains("the run was signalled before the check could finish", verdict)

            // The signal stopped the hook; the hook did not fail, and the record says so.
            Assert.DoesNotContain("beforeRun hook failed", output)
            use record = System.Text.Json.JsonDocument.Parse verdict
            Assert.Equal(129, record.RootElement.GetProperty("exitCode").GetInt32())

            let hookOutcomes =
                [ for h in record.RootElement.GetProperty("hooks").EnumerateArray() ->
                      h.GetProperty("outcome").GetString() ]

            Assert.Equal<string list>([ "signalled" ], hookOutcomes)
        finally
            if not cli.HasExited then
                cli.Kill true
                cli.WaitForExit 10000 |> ignore

            // Only the processes this test's own hook announced.
            [ readPid sleepPid; readPid shellPid ]
            |> List.choose id
            |> List.filter alive
            |> List.iter (fun pid -> signal (pid, SIGKILL) |> ignore))

[<Literal>]
let private SIGTERM = 15

/// FSHW-68: a slot limit stopped `confirm --fresh` with SIGTERM, and the signal's finalizer
/// crashed the process with a stack overflow, waiting for the verdict writer lock while
/// another writer held it. Here the test holds that lock across two SIGTERMs (a group
/// signal and the one a parent forwards). The run must wait for the lock without growing
/// its stack, publish its interrupted verdict, and exit 128 + SIGTERM(15).
[<Fact(Timeout = 120000)>]
[<WallClock("a real CLI process signalled while the test holds the real verdict lock: the hold must span real time for the finalizer to retry against it; the assertions are on the exit code and the verdict, never on a duration")>]
let ``SIGTERM during confirm --fresh while the verdict lock is held waits for it and exits 143`` () =
    withTempDir "run-sigterm-locked" (fun root ->
        use init = Process.Start(gitInitStartInfo root)
        Assert.True(init.WaitForExit HangWaitMs && init.ExitCode = 0, "git init must make the fixture a checkout")

        let shellPid = Path.Combine(root, "shell.pid")

        File.WriteAllText(
            Path.Combine(root, ".fshw.json"),
            """{ "beforeRun": "sh -c 'echo $$ > shell.pid; sleep 300'" }"""
        )

        let info = ProcessStartInfo(dotnetHost ())
        info.WorkingDirectory <- root
        info.UseShellExecute <- false
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true

        for arg in [ cliAssembly (); "confirm"; "--fresh"; "--run-once" ] do
            info.ArgumentList.Add arg

        use cli = Process.Start info
        let stdout = cli.StandardOutput.ReadToEndAsync()
        let stderr = cli.StandardError.ReadToEndAsync()
        let fshwDir = Path.Combine(root, ".fshw")

        try
            Assert.True(
                waitUntilTrue (fun () -> (readPid shellPid).IsSome) 60000,
                "positive control: the beforeRun hook must start and announce itself"
            )

            // The lock every verdict write takes: held here, the signal's finalizer has to
            // wait for it, as it waited for the writer that held it on the crashed run.
            Directory.CreateDirectory fshwDir |> ignore

            let held =
                new FileStream(
                    Path.Combine(fshwDir, "verdict.write.lock"),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None
                )

            try
                Assert.Equal(0, signal (cli.Id, SIGTERM))
                Assert.Equal(0, signal (cli.Id, SIGTERM))
                // Most of the writer's 5 s budget: long enough to overflow a stack that
                // grows with every retry, short enough that the wait ends in the write.
                Thread.Sleep 4000

                if cli.HasExited then
                    let output = stdout.Result + "\n" + stderr.Result

                    failwith
                        $"the run must wait for the verdict lock, not exit without its verdict (exit %d{cli.ExitCode}):\n%s{output}"
            finally
                held.Dispose()

            Assert.True(cli.WaitForExit HangWaitMs, "the CLI must exit after SIGTERM")
            let output = stdout.Result + "\n" + stderr.Result
            Assert.True((cli.ExitCode = 143), $"expected exit 143, got %d{cli.ExitCode}:\n%s{output}")
            Assert.DoesNotContain("Stack overflow", output)

            let verdict = File.ReadAllText(Path.Combine(fshwDir, "verdict.json"))
            Assert.Contains("the run was signalled before the check could finish", verdict)
            use record = System.Text.Json.JsonDocument.Parse verdict
            Assert.Equal(143, record.RootElement.GetProperty("exitCode").GetInt32())
            Assert.Equal("incomplete", record.RootElement.GetProperty("outcome").GetProperty("kind").GetString())
        finally
            if not cli.HasExited then
                cli.Kill true
                cli.WaitForExit 10000 |> ignore

            readPid shellPid
            |> Option.filter alive
            |> Option.iter (fun pid -> signal (pid, SIGKILL) |> ignore))

/// A daemon run in the foreground under a supervisor (`timeout`, a service manager) is
/// ended with SIGTERM. The test host it spawned may sit outside the daemon's process
/// group, so a group signal does not reach it: the daemon itself must take its spawned
/// trees down through its process registry, and say so in its log.
[<Fact(Timeout = 180000)>]
let ``SIGTERM to a daemon reaps its spawned test host and logs the shutdown`` () =
    withTempDir "daemon-sigterm" (fun root ->
        use init = Process.Start(gitInitStartInfo root)
        Assert.True(init.WaitForExit HangWaitMs && init.ExitCode = 0, "git init must make the fixture a checkout")

        let hostPid = Path.Combine(root, "host.pid")
        let childPid = Path.Combine(root, "child.pid")
        let project = Path.Combine(root, "tests", "Probe")
        Directory.CreateDirectory project |> ignore

        File.WriteAllText(
            Path.Combine(project, "Probe.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><Compile Include="Probe.fs" /></ItemGroup>
</Project>
"""
        )

        File.WriteAllText(Path.Combine(project, "Probe.fs"), "module Probe\nlet answer = 2\n")

        // fshw splits `args` on whitespace without a shell's quoting, so both fakes
        // are scripts. The build writes the output fshw verifies after a build; the
        // test host is two deep, the shell fshw runs and the `sleep` it backgrounds,
        // and never finishes on its own inside the test's budget.
        File.WriteAllText(
            Path.Combine(root, "build.sh"),
            "#!/bin/sh\nmkdir -p tests/Probe/bin/Debug/net10.0 && touch tests/Probe/bin/Debug/net10.0/Probe.dll\n"
        )

        File.WriteAllText(
            Path.Combine(root, "host.sh"),
            "#!/bin/sh\necho $$ > host.pid\nsleep 300 &\necho $! > child.pid\nwait\n"
        )

        File.WriteAllText(
            Path.Combine(root, ".fshw.json"),
            """{
  "build": { "command": "sh", "args": "build.sh" },
  "format": false,
  "lint": false,
  "tests": { "projects": [{ "project": "Probe", "command": "sh", "args": "host.sh" }] }
}
"""
        )

        let start (args: string list) =
            let info = ProcessStartInfo(dotnetHost ())
            info.WorkingDirectory <- root
            info.UseShellExecute <- false
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true
            info.Environment["MSBUILDDISABLENODEREUSE"] <- "1"
            info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] <- "0"

            for arg in cliAssembly () :: args do
                info.ArgumentList.Add arg

            Process.Start info

        // The daemon this test owns, in the foreground: its stderr is its log.
        use daemon = start [ "start" ]
        let daemonOut = daemon.StandardOutput.ReadToEndAsync()
        let daemonErr = daemon.StandardError.ReadToEndAsync()
        let daemonPidFile = Path.Combine(root, ".fshw", "daemon.pid")
        let mutable client: Process option = None

        try
            Assert.True(
                waitUntilTrue (fun () -> daemon.HasExited || readPid daemonPidFile = Some daemon.Id) 60000,
                "positive control: the daemon must start and record its pid"
            )

            Assert.False(daemon.HasExited, "positive control: the daemon must still be running")

            // A check makes the daemon run its test host. The client is only the trigger:
            // it is ended before the signal, so nothing but the daemon owns the host.
            let checkClient = start [ "check"; "--agent" ]
            client <- Some checkClient

            Assert.True(
                waitUntilTrue (fun () -> (readPid hostPid).IsSome && (readPid childPid).IsSome) 120000,
                "positive control: the daemon must start the fake test host"
            )

            let host = (readPid hostPid).Value
            let child = (readPid childPid).Value
            Assert.True(alive host && alive child, "positive control: the test host tree is alive before the signal")

            checkClient.Kill true
            checkClient.WaitForExit 10000 |> ignore
            Assert.True(alive host && alive child, "the test host must outlive the check client that triggered it")

            Assert.Equal(0, signal (daemon.Id, SIGTERM))
            Assert.True(daemon.WaitForExit 60000, "the daemon must exit after SIGTERM")
            daemon.WaitForExit()

            let log = daemonOut.Result + "\n" + daemonErr.Result

            let reaped = waitUntilTrue (fun () -> not (alive host) && not (alive child)) 10000

            let states = describePids [ ("test host", host); ("test host child", child) ]
            Assert.True(reaped, $"the daemon's test host tree must not outlive the daemon (%s{states}):\n%s{log}")

            let shutdownLine =
                log.Split '\n'
                |> Array.tryFind (fun line -> line.Contains "shutdown: signal=SIGTERM")

            Assert.True(shutdownLine.IsSome, $"the daemon must log its shutdown and the signal:\n%s{log}")
            Assert.Contains(string host, shutdownLine.Value)

            Assert.True(
                (daemon.ExitCode = 143),
                $"expected exit 143 (128 + SIGTERM), got %d{daemon.ExitCode}:\n%s{log}"
            )
        finally
            client
            |> Option.iter (fun c ->
                if not c.HasExited then
                    c.Kill true

                c.Dispose())

            if not daemon.HasExited then
                daemon.Kill true
                daemon.WaitForExit 10000 |> ignore

            // Only the processes this test's own fake host announced.
            [ readPid childPid; readPid hostPid ]
            |> List.choose id
            |> List.filter alive
            |> List.iter (fun pid -> signal (pid, SIGKILL) |> ignore))

/// A repository host serves several worktrees, each session with its own process
/// registry. A host ended by SIGTERM must reap every session's spawned trees, not only
/// one, log the shutdown naming them, release its control state, and exit 128 + SIGTERM.
[<Fact(Timeout = 240000)>]
let ``SIGTERM to a repository host reaps every session's test host and logs the shutdown`` () =
    withTempDir "host-sigterm" (fun dir ->
        let git (cwd: string) (args: string list) =
            let info = ProcessStartInfo("git", args)
            info.WorkingDirectory <- cwd
            info.UseShellExecute <- false
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true
            use p = Process.Start info
            let err = p.StandardError.ReadToEndAsync()
            p.StandardOutput.ReadToEnd() |> ignore

            let command = String.concat " " args

            Assert.True(p.WaitForExit HangWaitMs && p.ExitCode = 0, $"git %s{command} must succeed: %s{err.Result}")

        let main = Path.Combine(dir, "main")
        let second = Path.Combine(dir, "second")
        let stateHome = Path.Combine(dir, "state")
        Directory.CreateDirectory main |> ignore
        git main [ "init"; "--quiet" ]

        let project = Path.Combine(main, "tests", "Probe")
        Directory.CreateDirectory project |> ignore

        File.WriteAllText(
            Path.Combine(project, "Probe.fsproj"),
            """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><Compile Include="Probe.fs" /></ItemGroup>
</Project>
"""
        )

        File.WriteAllText(Path.Combine(project, "Probe.fs"), "module Probe\nlet answer = 2\n")

        // As in the daemon test: the build writes the output fshw verifies, and the
        // fake test host is two deep and never finishes inside the test's budget. Each
        // worktree's host announces its pids in that worktree.
        File.WriteAllText(
            Path.Combine(main, "build.sh"),
            "#!/bin/sh\nmkdir -p tests/Probe/bin/Debug/net10.0 && touch tests/Probe/bin/Debug/net10.0/Probe.dll\n"
        )

        File.WriteAllText(
            Path.Combine(main, "host.sh"),
            "#!/bin/sh\necho $$ > host.pid\nsleep 300 &\necho $! > child.pid\nwait\n"
        )

        File.WriteAllText(Path.Combine(main, ".gitignore"), "*.pid\nbin/\nobj/\n.fshw/\n")

        File.WriteAllText(
            Path.Combine(main, ".fshw.json"),
            """{
  "build": { "command": "sh", "args": "build.sh" },
  "format": false,
  "lint": false,
  "tests": { "projects": [{ "project": "Probe", "command": "sh", "args": "host.sh" }] }
}
"""
        )

        git main [ "add"; "-A" ]

        git
            main
            [ "-c"
              "user.email=t@example.com"
              "-c"
              "user.name=t"
              "-c"
              "commit.gpgsign=false"
              "commit"
              "--quiet"
              "-m"
              "fixture" ]

        git main [ "worktree"; "add"; "--quiet"; second ]

        let start (cwd: string) (args: string list) =
            let info = ProcessStartInfo(dotnetHost ())
            info.WorkingDirectory <- cwd
            info.UseShellExecute <- false
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true
            info.Environment["MSBUILDDISABLENODEREUSE"] <- "1"
            info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] <- "0"
            // This test's own host: its control state lives under the test's directory,
            // never beside a real host's.
            info.Environment["FSHW_STATE_HOME"] <- stateHome
            info.Environment["FSHW_REPOSITORY_HOST"] <- "1"

            for arg in cliAssembly () :: args do
                info.ArgumentList.Add arg

            Process.Start info

        let hostPidFile () =
            if Directory.Exists stateHome then
                FsHotWatch.SafeWalk.bestEffortFilePaths Set.empty "host.pid" stateHome
                |> Seq.tryHead
            else
                None

        // The host this test owns, in the foreground: its stderr is its log.
        use host = start main [ "host"; main ]
        let hostOut = host.StandardOutput.ReadToEndAsync()
        let hostErr = host.StandardError.ReadToEndAsync()
        let worktrees = [ main; second ]
        let clients = ResizeArray<Process>()

        let announced name =
            worktrees |> List.choose (fun w -> readPid (Path.Combine(w, name)))

        try
            Assert.True(
                waitUntilTrue
                    (fun () -> host.HasExited || (hostPidFile () |> Option.bind readPid) = Some host.Id)
                    60000,
                "positive control: the host must start and record its pid"
            )

            Assert.False(host.HasExited, "positive control: the host must still be running")
            let pidFile = (hostPidFile ()).Value

            // One check per worktree attaches a session to this host, and each session
            // runs its own test host. The clients are only triggers: they are ended
            // before the signal, so nothing but the host's sessions owns the test hosts.
            for worktree in worktrees do
                clients.Add(start worktree [ "check"; "--agent" ])

            Assert.True(
                waitUntilTrue
                    (fun () ->
                        announced "host.pid" |> List.length = 2
                        && announced "child.pid" |> List.length = 2)
                    150000,
                "positive control: both sessions must start their fake test host"
            )

            let testHosts = announced "host.pid"
            let children = announced "child.pid"
            let all = testHosts @ children

            Assert.True(all |> List.forall alive, "positive control: both test host trees are alive before the signal")

            for client in clients do
                client.Kill true
                client.WaitForExit 10000 |> ignore

            Assert.True(all |> List.forall alive, "the test hosts must outlive the check clients that triggered them")

            Assert.Equal(0, signal (host.Id, SIGTERM))
            Assert.True(host.WaitForExit 60000, "the repository host must exit after SIGTERM")
            host.WaitForExit()

            let log = hostOut.Result + "\n" + hostErr.Result

            let reaped = waitUntilTrue (fun () -> all |> List.forall (alive >> not)) 10000

            let states =
                describePids (
                    (testHosts |> List.map (fun pid -> ("test host", pid)))
                    @ (children |> List.map (fun pid -> ("test host child", pid)))
                )

            Assert.True(reaped, $"no session's test host tree may outlive the repository host (%s{states}):\n%s{log}")

            let shutdownLine =
                log.Split '\n'
                |> Array.tryFind (fun line -> line.Contains "shutdown: signal=SIGTERM")

            Assert.True(shutdownLine.IsSome, $"the host must log its shutdown and the signal:\n%s{log}")

            for pid in testHosts do
                Assert.Contains(string pid, shutdownLine.Value)

            Assert.False(File.Exists pidFile, $"the host must remove its pidfile:\n%s{log}")

            Assert.True((host.ExitCode = 143), $"expected exit 143 (128 + SIGTERM), got %d{host.ExitCode}:\n%s{log}")
        finally
            for client in clients do
                if not client.HasExited then
                    client.Kill true

                client.Dispose()

            if not host.HasExited then
                host.Kill true
                host.WaitForExit 10000 |> ignore

            // Only the processes this test's own fake hosts announced.
            announced "child.pid" @ announced "host.pid"
            |> List.filter alive
            |> List.iter (fun pid -> signal (pid, SIGKILL) |> ignore))

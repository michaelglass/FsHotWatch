/// The `dotnet` every child of this test host starts: the muxer of the runtime the host
/// runs on, put first on the host's PATH before any test runs.
///
/// Why: a factory worker's PATH leads with the heavy-run shim, which queues a `dotnet`
/// started outside the box-wide slot behind every gate, land and build there. A test's
/// `dotnet` child (a restore, `dotnet tool run fantomas`, the toolchain probe
/// `DotnetToolchain.identity` runs, a scenario's configured build) is nested work, but
/// nothing marks it so, and at load 30+ its queue wait alone outlasted the test's bound:
/// FormatCheckPluginTests' fantomas runs timed out, and RepositoryHostParityTests' modes
/// keyed their tasks on a probe that answered the version in one mode and a timeout in
/// another (FSHW-24). With the muxer first, a test's bound is its child's own run time.
///
/// Set on the process environment, so it reaches every child a test starts: bare commands
/// resolve on it, and `SessionEnvironment.ofProcess` copies it into a session's. A test
/// that builds a PATH of its own still decides what that PATH holds. TestPrune.Tests
/// starts its muxer by path instead (FSHW-20). FsHotWatch.IntegrationTests installs it too:
/// its scenarios own the `dotnet` they start by pid, and a shim's pid is never the daemon's
/// (FSHW-107).
module FsHotWatch.Tests.RuntimeDotnet

open System
open System.IO
open System.Runtime.InteropServices

/// The runtime's muxer: three levels above its directory (…/shared/Microsoft.NETCore.App/<v>/).
let muxer: string =
    let executable =
        if OperatingSystem.IsWindows() then
            "dotnet.exe"
        else
            "dotnet"

    Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", executable))

/// `path` (a PATH value) with the muxer's directory ahead of everything on it.
let ahead (path: string) : string =
    let dir = Path.GetDirectoryName muxer

    if String.IsNullOrEmpty path then
        dir
    else
        $"%s{dir}%c{Path.PathSeparator}%s{path}"

/// Put the muxer first on this process's PATH. Called once, before any test.
let install () =
    Environment.SetEnvironmentVariable("PATH", ahead (Environment.GetEnvironmentVariable "PATH"))

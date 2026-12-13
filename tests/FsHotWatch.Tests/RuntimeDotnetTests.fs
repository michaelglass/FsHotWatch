module FsHotWatch.Tests.RuntimeDotnetTests

open System
open System.IO
open Swensen.Unquote
open Xunit
open FsHotWatch
open FsHotWatch.ProcessHelper
open FsHotWatch.SessionScope
open FsHotWatch.Tests.TestHelpers

[<Fact(Timeout = 15000)>]
let ``a dotnet a test starts from PATH is the test runtime's muxer, not a heavy-run shim ahead of it`` () =
    let path = Environment.GetEnvironmentVariable "PATH"
    test <@ tryResolveOnPath path "dotnet" = Some RuntimeDotnet.muxer @>

/// A stand-in heavy-run shim in `dir`: a `dotnet` that records it was asked, then waits
/// 35 s (an admission queue on a loaded box, past `DotnetToolchain`'s 30 s bound) before
/// running the real one. Returns the record's path: it exists once anything ran the shim.
let private writeSlowShim (dir: string) : string =
    let asked = Path.Combine(dir, "asked")
    let shim = Path.Combine(dir, "dotnet")
    File.WriteAllText(shim, $"#!/bin/sh\ntouch '%s{asked}'\nsleep 35\nexec '%s{RuntimeDotnet.muxer}' \"$@\"\n")
    File.SetUnixFileMode(shim, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
    asked

// The parity scenario's red under load (FSHW-24): each mode resolves the toolchain identity
// with its own `dotnet --version` from PATH, bounded at 30 s, so a mode whose ask waited in
// the shim's queue keyed every task on a timeout instead of the version.
[<Fact(Timeout = 120000)>]
let ``the toolchain a test's daemon resolves is the process's, not a slow shim's timeout, once the muxer is ahead of it``
    ()
    =
    withTempDir "slow-shim" (fun dir ->
        let shimDir = Directory.CreateDirectory(Path.Combine(dir, "shim")).FullName
        let asked = writeSlowShim shimDir
        let processPath = Environment.GetEnvironmentVariable "PATH"
        let variables = SessionEnvironment.variables (SessionEnvironment.ofProcess dir)

        let path = RuntimeDotnet.ahead $"%s{shimDir}%c{Path.PathSeparator}%s{processPath}"

        // What this process's own daemons resolve here (the legacy mode's answer).
        let ofProcess = DotnetToolchain.identity dir

        use _ =
            SessionEnvironment.install (SessionEnvironment.create dir (Map.add "PATH" path variables))

        test <@ DotnetToolchain.identity dir = ofProcess @>
        test <@ not (File.Exists asked) @>)

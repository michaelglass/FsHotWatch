module FsHotWatch.Tests.RuntimeDotnetStartupTests

open System
open Swensen.Unquote
open Xunit
open FsHotWatch.ProcessHelper
open FsHotWatch.Tests

// The scenarios here own the `dotnet` they start by its pid (ColdCheckFixture compares it
// with .fshw/daemon.pid). From a worker tab that `dotnet` was the heavy-run shim, whose pid
// is never the daemon's, so every CheckRecordsRestartTests scenario failed (FSHW-107).
[<Fact(Timeout = 15000)>]
let ``a dotnet an integration test starts from PATH is the test runtime's muxer, not a heavy-run shim ahead of it`` () =
    let path = Environment.GetEnvironmentVariable "PATH"
    test <@ tryResolveOnPath path "dotnet" = Some RuntimeDotnet.muxer @>

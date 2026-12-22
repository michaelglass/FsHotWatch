module FsHotWatch.Tests.InterruptionTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Tests.TestHelpers

let private at = DateTime(2026, 10, 30, 22, 40, 20, DateTimeKind.Utc)

let private building =
    { Interruption.Record.At = at
      Interruption.Record.Pid = 4242
      Interruption.Record.InFlight = [ "build"; "scan" ]
      Interruption.Record.Cause = Interruption.Stopped(DaemonStop.Signal DaemonStop.SigTerm) }

/// The recovery message a wedge self-stop records (`PluginWedge.wedgeRecoveryMessage`, with
/// the clause `describeAwaiting` adds).
let private wedgeMessage =
    PluginWedge.wedgeRecoveryMessage "test-prune" at (TimeSpan.FromMinutes 65.0)
    + " — awaiting test host Lib.Tests"

let private wedged =
    { building with
        Cause = Interruption.Stopped(DaemonStop.Wedged wedgeMessage) }

[<Fact>]
let ``a shutdown that interrupted work is recorded and read back`` () =
    withTempDir "interruption-roundtrip" (fun repoRoot ->
        Interruption.record repoRoot building

        test <@ Interruption.tryRead repoRoot = Some building @>)

[<Fact>]
let ``a daemon that owned no work leaves no record`` () =
    withTempDir "interruption-idle" (fun repoRoot ->
        Interruption.record repoRoot { building with InFlight = [] }

        test <@ not (File.Exists(Interruption.path repoRoot)) @>
        test <@ Interruption.tryRead repoRoot = None @>)

[<Fact>]
let ``an unreadable record reads as none`` () =
    withTempDir "interruption-unreadable" (fun repoRoot ->
        Directory.CreateDirectory(FsHwPaths.root repoRoot) |> ignore
        File.WriteAllText(Interruption.path repoRoot, "{ not json")

        test <@ Interruption.tryRead repoRoot = None @>)

[<Fact>]
let ``the description names the shutdown, the work and that its output may be incomplete`` () =
    let text = Interruption.describe building

    test <@ text.Contains "shut down" @>
    test <@ text.Contains "build, scan" @>
    test <@ text.Contains "4242" @>
    test <@ text.Contains "not a crash" @>
    test <@ text.Contains "incomplete" @>

[<Fact>]
let ``every stop cause is written with the record and read back`` () =
    // FSHW-128: the record named no cause, so a wedge self-stop read as a requested stop.
    let client: DaemonStop.StopClient =
        { Command = "fshw stop"
          Pid = 7
          Cwd = "/w" }

    let causes =
        [ DaemonStop.RpcStop
              { Rpc = DaemonStop.Shutdown
                Caller = DaemonStop.Described client }
          DaemonStop.RpcStop
              { Rpc = DaemonStop.ReleaseIfSole
                Caller = DaemonStop.UnknownClient }
          DaemonStop.Signal DaemonStop.SigInt
          DaemonStop.Signal DaemonStop.SigTerm
          DaemonStop.Signal DaemonStop.SigHup
          DaemonStop.ConfigChanged
          DaemonStop.IdleExit DaemonStop.IdleExitWindow.Full
          DaemonStop.IdleExit(
              DaemonStop.IdleExitWindow.PressureShortened (DaemonStop.PressureShortening.tryCreate 30 2).Value
          )
          DaemonStop.RootVanished
          DaemonStop.Wedged wedgeMessage
          DaemonStop.InProcessCaller
          DaemonStop.Cancelled ]

    for cause in causes do
        withTempDir "interruption-cause" (fun repoRoot ->
            let record =
                { building with
                    Cause = Interruption.Stopped cause }

            Interruption.record repoRoot record

            test <@ Interruption.tryRead repoRoot = Some record @>)

[<Fact>]
let ``a record an older daemon wrote, without a cause, still reads`` () =
    withTempDir "interruption-older" (fun repoRoot ->
        Directory.CreateDirectory(FsHwPaths.root repoRoot) |> ignore

        File.WriteAllText(
            Interruption.path repoRoot,
            """{"at":"2026-10-30T22:40:20Z","pid":4242,"inFlight":["build","scan"]}"""
        )

        test
            <@
                Interruption.tryRead repoRoot = Some
                    { building with
                        Cause = Interruption.Unrecorded }
            @>)

[<Fact>]
let ``a cause this build cannot read leaves the rest of the record readable`` () =
    // A kind a newer fshw added, or a field of a known kind that is missing or malformed.
    let unreadable =
        [ """{"kind":"teleported"}"""
          """{"pid":1}"""
          "\"wedged\""
          """{"kind":"signal","signal":"SIGKILL"}"""
          """{"kind":"signal","signal":15}"""
          """{"kind":"rpc","rpc":"Restart"}"""
          """{"kind":"rpc","rpc":"Shutdown","caller":{"command":"fshw stop","pid":"7","cwd":"/w"}}"""
          """{"kind":"idle-exit","fullMin":30}"""
          """{"kind":"idle-exit","fullMin":2,"windowMin":30}"""
          """{"kind":"wedged"}""" ]

    for cause in unreadable do
        withTempDir "interruption-unreadable-cause" (fun repoRoot ->
            Directory.CreateDirectory(FsHwPaths.root repoRoot) |> ignore

            File.WriteAllText(
                Interruption.path repoRoot,
                $"""{{"at":"2026-10-30T22:40:20Z","pid":4242,"inFlight":["build","scan"],"cause":%s{cause}}}"""
            )

            test
                <@
                    Interruption.tryRead repoRoot = Some
                        { building with
                            Cause = Interruption.Unrecorded }
                @>)

[<Fact>]
let ``a record whose cause is unrecorded is written without one and reads back the same`` () =
    withTempDir "interruption-write-unrecorded" (fun repoRoot ->
        let record =
            { building with
                Cause = Interruption.Unrecorded }

        Interruption.record repoRoot record

        test <@ not (File.ReadAllText(Interruption.path repoRoot).Contains "cause") @>
        test <@ Interruption.tryRead repoRoot = Some record @>)

[<Fact>]
let ``a wedge self-stop is described as the wedge it was, naming the plugin and what it waited on`` () =
    let text = Interruption.describe wedged

    test <@ text.Contains "'test-prune'" @>
    test <@ text.Contains "WEDGED: started" @>
    test <@ text.Contains "awaiting test host Lib.Tests" @>
    test <@ not (text.Contains "requested stop") @>
    test <@ text.Contains "build, scan" @>

[<Fact>]
let ``a signalled stop names its signal and an RPC stop names its caller`` () =
    let signalled = Interruption.describe building

    let rpc =
        Interruption.describe
            { building with
                Cause =
                    Interruption.Stopped(
                        DaemonStop.RpcStop
                            { Rpc = DaemonStop.Shutdown
                              Caller =
                                DaemonStop.Described
                                    { Command = "fshw stop"
                                      Pid = 99
                                      Cwd = "/w" } }
                    ) }

    test <@ signalled.Contains "SIGTERM" @>
    test <@ rpc.Contains "pid=99" && rpc.Contains "command=fshw stop" @>

[<Fact>]
let ``a record without a cause does not claim one`` () =
    let text =
        Interruption.describe
            { building with
                Cause = Interruption.Unrecorded }

    test <@ text.Contains "did not record" @>
    test <@ not (text.Contains "a requested stop") @>

[<Fact>]
let ``only a shutdown at or after the moment asked about is that moment's`` () =
    test <@ Interruption.since at (Some building) = Some building @>
    test <@ Interruption.since (at.AddSeconds -1.0) (Some building) = Some building @>
    test <@ Interruption.since (at.AddSeconds 1.0) (Some building) = None @>
    test <@ Interruption.since at None = None @>

/// A shutdown two minutes ago, whose killed work wrote its last output one second before it.
let private recently = DateTime.UtcNow.AddMinutes -2.0

let private interruptedRecently = { building with At = recently }

[<Fact>]
let ``repair re-stamps the sources past any output the killed work wrote, then clears the record`` () =
    withTempDir "interruption-repair" (fun repoRoot ->
        let source = Path.Combine(repoRoot, "Lib.fs")
        File.WriteAllText(source, "module Lib\n")
        // The half-written output the killed build left, newer than the source.
        let output = Path.Combine(repoRoot, "Lib.dll")
        File.WriteAllText(output, "partial")
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours -1.0)
        File.SetLastWriteTimeUtc(output, recently.AddSeconds -1.0)
        Interruption.record repoRoot interruptedRecently

        let repaired = Interruption.repair repoRoot [ source ]

        test <@ repaired = Some interruptedRecently @>
        test <@ File.GetLastWriteTimeUtc source > File.GetLastWriteTimeUtc output @>
        test <@ File.ReadAllText source = "module Lib\n" @>
        test <@ Interruption.tryRead repoRoot = None @>)

[<Fact>]
let ``an artifact compiled after the shutdown is still newer than its source once repaired`` () =
    // FSHW-95: the repair stamped the sources with the present, so a compile that ended
    // between the shutdown and the next scan read as stale the moment it was done.
    withTempDir "interruption-compiled-since" (fun repoRoot ->
        let source = Path.Combine(repoRoot, "Lib.fs")
        File.WriteAllText(source, "module Lib\n")
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours -1.0)
        let output = Path.Combine(repoRoot, "Lib.dll")
        File.WriteAllText(output, "compiled")
        File.SetLastWriteTimeUtc(output, recently.AddMinutes 1.0)
        Interruption.record repoRoot interruptedRecently

        test <@ Interruption.repair repoRoot [ source ] = Some interruptedRecently @>
        test <@ File.GetLastWriteTimeUtc source > recently @>
        test <@ File.GetLastWriteTimeUtc source < File.GetLastWriteTimeUtc output @>)

[<Fact>]
let ``a source edited after the shutdown keeps its own time`` () =
    withTempDir "interruption-edited-since" (fun repoRoot ->
        let source = Path.Combine(repoRoot, "Lib.fs")
        File.WriteAllText(source, "module Lib\n")
        let editedAt = recently.AddMinutes 1.0
        File.SetLastWriteTimeUtc(source, editedAt)
        Interruption.record repoRoot interruptedRecently

        Interruption.repair repoRoot [ source ] |> ignore

        test <@ File.GetLastWriteTimeUtc source = editedAt @>)

[<Fact>]
let ``a repair right after the shutdown never stamps a source in the future`` () =
    withTempDir "interruption-just-now" (fun repoRoot ->
        let source = Path.Combine(repoRoot, "Lib.fs")
        File.WriteAllText(source, "module Lib\n")
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours -1.0)
        let shutdownAt = DateTime.UtcNow
        Interruption.record repoRoot { building with At = shutdownAt }

        Interruption.repair repoRoot [ source ] |> ignore

        let stampedAt = File.GetLastWriteTimeUtc source
        let repairedBy = DateTime.UtcNow
        test <@ stampedAt >= shutdownAt && stampedAt <= repairedBy @>)

[<Fact>]
let ``with no record owed, repair touches nothing`` () =
    withTempDir "interruption-no-repair" (fun repoRoot ->
        let source = Path.Combine(repoRoot, "Lib.fs")
        File.WriteAllText(source, "module Lib\n")
        let stamped = DateTime.UtcNow.AddHours -1.0
        File.SetLastWriteTimeUtc(source, stamped)

        test <@ Interruption.repair repoRoot [ source ] = None @>
        test <@ File.GetLastWriteTimeUtc source = stamped @>)

[<Fact>]
let ``a source that vanished does not stop the repair`` () =
    withTempDir "interruption-vanished" (fun repoRoot ->
        let source = Path.Combine(repoRoot, "Lib.fs")
        File.WriteAllText(source, "module Lib\n")
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours -1.0)
        let before = File.GetLastWriteTimeUtc source
        Interruption.record repoRoot interruptedRecently

        let repaired =
            Interruption.repair repoRoot [ Path.Combine(repoRoot, "Gone.fs"); source ]

        test <@ repaired = Some interruptedRecently @>
        test <@ File.GetLastWriteTimeUtc source > before @>
        test <@ Interruption.tryRead repoRoot = None @>)

[<Fact>]
let ``a record that cannot be written does not throw out of a stopping daemon`` () =
    withTempDir "interruption-unwritable" (fun repoRoot ->
        // `.fshw` is a file, so nothing can be written under it.
        File.WriteAllText(FsHwPaths.root repoRoot, "not a directory")

        Interruption.record repoRoot building

        test <@ Interruption.tryRead repoRoot = None @>)

[<Fact>]
let ``a root that has gone is not recreated to hold the record`` () =
    withTempDir "interruption-gone" (fun parent ->
        let repoRoot = Path.Combine(parent, "deleted")

        Interruption.record repoRoot building

        test <@ not (Directory.Exists repoRoot) @>)

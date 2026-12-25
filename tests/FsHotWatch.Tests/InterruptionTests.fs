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
      Interruption.Record.Plugins = Interruption.RunningSince(at.AddMinutes -1.0)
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
          DaemonStop.MemoryCap
              { Footprint = 109521666048L
                Heap = 21474836480L
                Committed = 21474836480L
                MemoryCap = 34359738368L }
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
                        Plugins = Interruption.StartUnrecorded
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
                            Plugins = Interruption.StartUnrecorded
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

/// A shutdown two minutes ago that killed a build which had run for one minute.
let private recently = DateTime.UtcNow.AddMinutes -2.0

let private buildStarted = recently.AddMinutes -1.0

let private interruptedRecently =
    { building with
        At = recently
        Plugins = Interruption.RunningSince buildStarted }

/// Repair `assemblies` as the scan does: from the record on disk.
let private repair (repoRoot: string) (assemblies: string list) =
    let owed = Interruption.tryRead repoRoot |> Option.get
    Interruption.repair repoRoot owed assemblies

let private written (path: string) (at: DateTime) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, "assembly")
    File.SetLastWriteTimeUtc(path, at)
    path

let private isDatedBack (path: string) =
    Interruption.wasLeftIncomplete (File.GetLastWriteTimeUtc path)

[<Fact>]
let ``repair dates back what the killed build wrote, for every framework, then clears the record`` () =
    withTempDir "interruption-repair" (fun repoRoot ->
        let source = Path.Combine(repoRoot, "Lib.fs")
        File.WriteAllText(source, "module Lib\n")
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours -1.0)
        let sourceTime = File.GetLastWriteTimeUtc source

        let under (directory: string) =
            Path.Combine(repoRoot, directory, "Lib.dll")

        let net10 = written (under "obj/Debug/net10.0") (recently.AddSeconds -1.0)
        // A write already under way when the processes were killed.
        let net9 = written (under "obj/Debug/net9.0") (recently.AddSeconds 1.0)
        Interruption.record repoRoot interruptedRecently

        let datedBack = repair repoRoot [ net10; under "bin/Debug/net10.0" ]

        test <@ Set.ofList datedBack = Set.ofList [ net10; net9 ] @>
        test <@ isDatedBack net10 && isDatedBack net9 @>
        test <@ File.GetLastWriteTimeUtc source = sourceTime @>
        test <@ Interruption.tryRead repoRoot = None @>)

[<Fact>]
let ``what was finished before the killed build, or compiled after the shutdown, keeps its time`` () =
    // FSHW-95 is the second half: a compile that ended between the shutdown and the next scan
    // read as stale the moment it was done.
    withTempDir "interruption-outside-window" (fun repoRoot ->
        for writtenAt in [ buildStarted.AddMinutes -1.0; recently.AddMinutes 1.0 ] do
            let assembly = written (Path.Combine(repoRoot, "bin", "Lib.dll")) writtenAt
            Interruption.record repoRoot interruptedRecently

            test <@ List.isEmpty (repair repoRoot [ assembly ]) @>
            test <@ not (isDatedBack assembly) @>)

[<Fact>]
let ``a shutdown that stopped no plugin dates nothing back`` () =
    // FSHW-172: a daemon released during its startup scan made the whole repository read as edited.
    withTempDir "interruption-scan-only" (fun repoRoot ->
        let assembly =
            written (Path.Combine(repoRoot, "bin", "Lib.dll")) (recently.AddSeconds -1.0)

        let scanning =
            { interruptedRecently with
                InFlight = [ "scan" ]
                Plugins = Interruption.NoneRunning }

        Interruption.record repoRoot scanning

        test <@ Interruption.tryRead repoRoot = Some scanning @>
        test <@ List.isEmpty (repair repoRoot [ assembly ]) @>
        test <@ not ((Interruption.describe scanning).Contains "may be incomplete") @>)

[<Fact>]
let ``a record an older daemon wrote dates back everything up to its shutdown`` () =
    withTempDir "interruption-older-repair" (fun repoRoot ->
        let assembly =
            written (Path.Combine(repoRoot, "bin", "Lib.dll")) (recently.AddHours -1.0)

        let owed =
            { interruptedRecently with
                Plugins = Interruption.StartUnrecorded }

        test <@ Interruption.repair repoRoot owed [ assembly ] = [ assembly ] @>)

[<Fact>]
let ``a reference assembly keeps its time`` () =
    // MSBuild leaves `ref/X.dll` as it is when a recompile did not change the API, so its dependents
    // would read as compiled since.
    withTempDir "interruption-reference" (fun repoRoot ->
        let under (directory: string) =
            written (Path.Combine(repoRoot, "obj/Debug/net10.0", directory, "Lib.dll")) (recently.AddSeconds -1.0)

        let compiled = under "osx-arm64"
        let published = under "ref"
        let intermediate = under "refint"

        test <@ Interruption.repair repoRoot interruptedRecently [ compiled ] = [ compiled ] @>
        test <@ not (isDatedBack published || isDatedBack intermediate) @>)

[<Fact>]
let ``an assembly outside the repository keeps its time`` () =
    // FSHW-131: a write there reaches every checkout on the machine.
    withTempDir "interruption-outside" (fun parent ->
        let repoRoot = Path.Combine(parent, "repo")
        Directory.CreateDirectory repoRoot |> ignore

        let outside =
            written (Path.Combine(parent, "elsewhere", "bin", "Lib.dll")) (recently.AddSeconds -1.0)

        test <@ List.isEmpty (Interruption.repair repoRoot interruptedRecently [ outside ]) @>
        test <@ not (isDatedBack outside) @>)

[<Fact>]
let ``a shutdown before the last one's repair keeps the earlier start`` () =
    // The second daemon was stopped in its startup scan, before it repaired what the first left.
    let plugins earlier later =
        withTempDir "interruption-twice" (fun repoRoot ->
            Interruption.record
                repoRoot
                { interruptedRecently with
                    Plugins = earlier }

            Interruption.record
                repoRoot
                { interruptedRecently with
                    At = recently.AddMinutes 1.0
                    Plugins = later }

            let kept = (Interruption.tryRead repoRoot).Value
            test <@ kept.At = recently.AddMinutes 1.0 @>
            kept.Plugins)

    let early = Interruption.RunningSince buildStarted
    let late = Interruption.RunningSince recently

    test <@ plugins early Interruption.NoneRunning = early @>
    test <@ plugins Interruption.NoneRunning late = late @>
    test <@ plugins early late = early @>
    test <@ plugins Interruption.StartUnrecorded late = Interruption.StartUnrecorded @>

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

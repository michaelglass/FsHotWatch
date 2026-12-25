/// The record a daemon leaves when it is shut down while it still owns work.
///
/// `fshw stop`, a signal and a `.fshw.json` edit all end a daemon by cancelling it, and
/// cancelling a build kills the compiler wherever it was. What it was writing stays
/// half-written — a 132-byte assembly in `obj/`, a test output directory missing one
/// copy — and nothing on disk said why. The agents that met that damage read it as an
/// out-of-memory kill, or as their own daemon dying unprompted.
///
/// So the daemon writes `.fshw/interrupted.json` at the instant it is cancelled, naming
/// the work it owned and what stopped it (FSHW-128), and only when it owned some: an idle
/// daemon that stops leaves nothing behind. Three readers use it. `fshw stop` says what it interrupted. A `check`
/// whose daemon went away under it names the shutdown as its reason. And the next
/// daemon's first scan repairs the damage: it dates back every project assembly the killed work
/// may have been writing, so that none is newer than the sources it was built
/// from. A timestamp up-to-date check (MSBuild's, and fshw's artifact-freshness gate)
/// then rebuilds instead of trusting it. No source is touched (FSHW-172). The record is removed
/// once that is done.
module FsHotWatch.Interruption

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

/// Why the daemon that wrote a record stopped.
type RecordedCause =
    /// The cause its `DaemonStop.StopRecord` held when its run was cancelled.
    | Stopped of DaemonStop.StopCause
    /// The record names no cause this build reads: an fshw older than FSHW-128 wrote none,
    /// or a newer one wrote a kind this build does not know.
    | Unrecorded

/// The plugins that were running when the daemon stopped: only their processes write build output.
/// A scan writes none itself.
type RunningPlugins =
    | NoneRunning
    /// When the run that had been going longest began (UTC).
    | RunningSince of DateTime
    /// The record is from an fshw older than FSHW-172, which did not write it.
    | StartUnrecorded

/// What a daemon was doing when it was shut down.
type Record =
    {
        /// When the shutdown was requested (UTC).
        At: DateTime
        /// The daemon's process id.
        Pid: int
        /// The work it owned at that instant: plugin names, and `scan` for a scan.
        InFlight: string list
        /// Which build output that work may have left incomplete.
        Plugins: RunningPlugins
        /// What stopped it. Before FSHW-128 every record read as "a requested stop", a wedge
        /// self-stop included, so the hang behind a wedge could not be traced from it.
        Cause: RecordedCause
    }

/// `.fshw/interrupted.json`.
let path (repoRoot: string) : string =
    Path.Combine(FsHwPaths.root repoRoot, "interrupted.json")

/// What stopped the daemon, in the words a reader of a gate log needs.
let private causeText (cause: RecordedCause) : string =
    match cause with
    | Stopped(DaemonStop.Wedged recovery) -> $"it stopped itself because a plugin wedged: %s{recovery}"
    | Stopped(DaemonStop.MemoryCap breach) ->
        $"it stopped itself for its memory: %s{OperationWatchdog.MemoryCapBreach.describe breach}"
    | Stopped stop -> $"what stopped it: %s{DaemonStop.describe stop}"
    | Unrecorded ->
        "the daemon did not record what stopped it (an fshw older than this one): `fshw stop`, \
         a signal, a .fshw.json edit or a wedged plugin's self-stop"

/// What the interruption means for the build output, as a sentence without its full stop.
let aftermath (record: Record) : string =
    match record.Plugins with
    | NoneRunning -> "No plugin was running, so no build output was left incomplete"
    | RunningSince _
    | StartUnrecorded ->
        "Output that work was writing may be incomplete; the next scan marks it out of date so the next \
         build replaces it"

/// One sentence naming the shutdown and its cause, for a log line or a verdict reason.
let describe (record: Record) : string =
    let work = String.concat ", " record.InFlight
    let at = record.At.ToString("o")

    $"the daemon (pid %d{record.Pid}) was shut down at %s{at} while %s{work} was running — \
      %s{causeText record.Cause}; not a crash or an out-of-memory kill. \
      %s{aftermath record}"

// The cause on disk. Each kind is written here and read back by `parseCause`, nowhere else.

let private rpcToken (rpc: DaemonStop.StopRpc) : string =
    match rpc with
    | DaemonStop.Shutdown -> "Shutdown"
    | DaemonStop.ReleaseIfSole -> "ReleaseIfSole"

let private causeNode (cause: DaemonStop.StopCause) : JsonObject =
    let node = JsonObject()
    let kind (name: string) = node["kind"] <- JsonValue.Create name

    match cause with
    | DaemonStop.RpcStop request ->
        kind "rpc"
        node["rpc"] <- JsonValue.Create(rpcToken request.Rpc)

        match request.Caller with
        | DaemonStop.Described client ->
            let caller = JsonObject()
            caller["command"] <- JsonValue.Create client.Command
            caller["pid"] <- JsonValue.Create client.Pid
            caller["cwd"] <- JsonValue.Create client.Cwd
            node["caller"] <- caller
        | DaemonStop.UnknownClient -> ()
    | DaemonStop.Signal signal ->
        kind "signal"
        node["signal"] <- JsonValue.Create(DaemonStop.DaemonSignal.name signal)
    | DaemonStop.ConfigChanged -> kind "config-changed"
    | DaemonStop.IdleExit DaemonStop.IdleExitWindow.Full -> kind "idle-exit"
    | DaemonStop.IdleExit(DaemonStop.IdleExitWindow.PressureShortened shortening) ->
        kind "idle-exit"
        node["fullMin"] <- JsonValue.Create(DaemonStop.PressureShortening.fullMin shortening)
        node["windowMin"] <- JsonValue.Create(DaemonStop.PressureShortening.windowMin shortening)
    | DaemonStop.RootVanished -> kind "root-vanished"
    | DaemonStop.Wedged recovery ->
        kind "wedged"
        node["recovery"] <- JsonValue.Create recovery
    | DaemonStop.MemoryCap breach ->
        kind "memory-cap"
        node["footprintBytes"] <- JsonValue.Create breach.Footprint
        node["heapBytes"] <- JsonValue.Create breach.Heap
        node["gcCommittedBytes"] <- JsonValue.Create breach.Committed
        node["capBytes"] <- JsonValue.Create breach.MemoryCap
    | DaemonStop.InProcessCaller -> kind "in-process-caller"
    | DaemonStop.Cancelled -> kind "cancelled"

    node

/// The cause a record names. slop: allow the file is a boundary another fshw version may
/// have written, so a kind or field this build does not know reads as `Unrecorded` and
/// leaves the rest of the record readable.
let private parseCause (root: JsonElement) : RecordedCause =
    let text (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
        | _ -> None

    let number (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Number -> Some(value.GetInt32())
        | _ -> None

    let bytes (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Number -> Some(value.GetInt64())
        | _ -> None

    let signalNamed (name: string) =
        [ DaemonStop.SigInt; DaemonStop.SigTerm; DaemonStop.SigHup ]
        |> List.tryFind (fun signal -> DaemonStop.DaemonSignal.name signal = name)

    let rpcNamed (name: string) =
        [ DaemonStop.Shutdown; DaemonStop.ReleaseIfSole ]
        |> List.tryFind (fun rpc -> rpcToken rpc = name)

    let caller (cause: JsonElement) : DaemonStop.StopCaller option =
        match cause.TryGetProperty "caller" with
        | false, _ -> Some DaemonStop.UnknownClient
        | true, client ->
            match text client "command", number client "pid", text client "cwd" with
            | Some command, Some pid, Some cwd ->
                Some(
                    DaemonStop.Described
                        { Command = command
                          Pid = pid
                          Cwd = cwd }
                )
            | _ -> None

    let parsed =
        match root.TryGetProperty "cause" with
        | true, cause when cause.ValueKind = JsonValueKind.Object ->
            match text cause "kind" with
            | Some "rpc" ->
                match text cause "rpc" |> Option.bind rpcNamed, caller cause with
                | Some rpc, Some from -> Some(DaemonStop.RpcStop { Rpc = rpc; Caller = from })
                | _ -> None
            | Some "signal" -> text cause "signal" |> Option.bind signalNamed |> Option.map DaemonStop.Signal
            | Some "config-changed" -> Some DaemonStop.ConfigChanged
            | Some "idle-exit" ->
                match number cause "fullMin", number cause "windowMin" with
                | Some fullMin, Some windowMin ->
                    DaemonStop.PressureShortening.tryCreate fullMin windowMin
                    |> Option.map (DaemonStop.IdleExitWindow.PressureShortened >> DaemonStop.IdleExit)
                | None, None -> Some(DaemonStop.IdleExit DaemonStop.IdleExitWindow.Full)
                | _ -> None
            | Some "root-vanished" -> Some DaemonStop.RootVanished
            | Some "wedged" -> text cause "recovery" |> Option.map DaemonStop.Wedged
            | Some "memory-cap" ->
                match
                    bytes cause "footprintBytes",
                    bytes cause "heapBytes",
                    bytes cause "gcCommittedBytes",
                    bytes cause "capBytes"
                with
                | Some footprint, Some heap, Some committed, Some cap ->
                    Some(
                        DaemonStop.MemoryCap
                            { Footprint = footprint
                              Heap = heap
                              Committed = committed
                              MemoryCap = cap }
                    )
                | _ -> None
            | Some "in-process-caller" -> Some DaemonStop.InProcessCaller
            | Some "cancelled" -> Some DaemonStop.Cancelled
            | _ -> None
        | _ -> None

    parsed |> Option.map Stopped |> Option.defaultValue Unrecorded

/// Which plugins a record says were running. Absent from an older fshw's record.
let private parsePlugins (root: JsonElement) : RunningPlugins =
    match root.TryGetProperty "runningSince" with
    | true, started when started.ValueKind = JsonValueKind.Null -> NoneRunning
    | true, started -> RunningSince(started.GetDateTime().ToUniversalTime())
    | false, _ -> StartUnrecorded

/// The record the last interrupted shutdown left, if any. `None` when absent or unreadable.
let tryRead (repoRoot: string) : Record option =
    try
        use doc = JsonDocument.Parse(File.ReadAllText(path repoRoot))
        let root = doc.RootElement

        Some
            { At = root.GetProperty("at").GetDateTime().ToUniversalTime()
              Pid = root.GetProperty("pid").GetInt32()
              InFlight =
                root.GetProperty("inFlight").EnumerateArray()
                |> Seq.map (fun name -> name.GetString())
                |> Seq.toList
              Plugins = parsePlugins root
              Cause = parseCause root }
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> None
    | ex ->
        Logging.debug "daemon" $"could not read the interruption record: %s{ex.GetType().Name}: %s{ex.Message}"
        None

/// The running plugins of two shutdowns, the earlier one's output not repaired yet.
let private both (earlier: RunningPlugins) (later: RunningPlugins) : RunningPlugins =
    match earlier, later with
    | StartUnrecorded, _
    | _, StartUnrecorded -> StartUnrecorded
    | NoneRunning, plugins
    | plugins, NoneRunning -> plugins
    | RunningSince a, RunningSince b -> RunningSince(min a b)

/// Write the record when the daemon owned work. Never throws: the daemon is stopping.
/// A root that has gone is not recreated to hold it.
///
/// A record still on disk is one no scan has repaired: this daemon stopped before its first scan got
/// that far. Its running plugins are carried into the new record, or what they left would be trusted.
let record (repoRoot: string) (record: Record) : unit =
    if not record.InFlight.IsEmpty && Directory.Exists repoRoot then
        try
            let node = JsonObject()
            node["at"] <- JsonValue.Create(record.At.ToUniversalTime())
            node["pid"] <- JsonValue.Create record.Pid
            let inFlight = JsonArray()

            for name in record.InFlight do
                inFlight.Add(JsonValue.Create name :> JsonNode)

            node["inFlight"] <- inFlight

            let plugins =
                match tryRead repoRoot with
                | Some unrepaired -> both unrepaired.Plugins record.Plugins
                | None -> record.Plugins

            match plugins with
            | NoneRunning -> node["runningSince"] <- null
            | RunningSince started -> node["runningSince"] <- JsonValue.Create(started.ToUniversalTime())
            | StartUnrecorded -> ()

            match record.Cause with
            | Stopped cause -> node["cause"] <- causeNode cause
            | Unrecorded -> ()

            FsHwPaths.atomicWriteAllText (path repoRoot) (node.ToJsonString())
        with ex ->
            Logging.warn "daemon" $"could not record the interrupted shutdown: %s{ex.GetType().Name}: %s{ex.Message}"

/// The record, when it describes a shutdown at or after `since`.
let since (since: DateTime) (record: Record option) : Record option =
    record |> Option.filter (fun r -> r.At >= since.ToUniversalTime())

/// How long after a shutdown was requested its killed work may still have written. The
/// processes are killed, so this covers a write already under way and the disk's clock.
let WriteGrace = TimeSpan.FromSeconds 5.0

/// The write time `repair` gives an assembly the killed work may have left incomplete: older
/// than any source, so every timestamp up-to-date check rebuilds it. A reader that shows an
/// output's time says what this one means (`wasLeftIncomplete`).
let IncompleteStamp = DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)

/// Is `writtenAt` the time `repair` gives an assembly?
let wasLeftIncomplete (writtenAt: DateTime) : bool = writtenAt = IncompleteStamp

/// `assembly` and the same file for each other target framework: the framework is the name of
/// the directory it is in (`bin/Debug/net10.0/X.dll`, `obj/Debug/net10.0/X.dll`). Those that exist.
///
/// Never a reference assembly (`ref/`, `refint/`), which sits beside a runtime identifier's
/// directory. MSBuild leaves `ref/X.dll` alone when a recompile did not change the API, so one
/// dated back would stay so, and a dependent that has yet to compile against it would read as
/// up to date.
let private acrossFrameworks (assembly: string) : string list =
    let directory = Path.GetDirectoryName assembly
    let name = Path.GetFileName assembly

    let siblings =
        match SafeWalk.subdirectories (Path.GetDirectoryName directory) with
        | Ok directories ->
            directories
            |> Array.toList
            |> List.filter (fun sibling ->
                match Path.GetFileName sibling with
                | "ref"
                | "refint" -> false
                | _ -> true)
            |> List.map (fun sibling -> Path.Combine(sibling, name))
        | Error hole ->
            Logging.warn
                "scan"
                $"could not look for the other frameworks of %s{assembly}: %s{SafeWalk.describeSkip hole}"

            []

    assembly :: siblings |> List.distinct |> List.filter File.Exists

/// May the killed work have been writing a file last written at `writtenAt`?
let private mayBeIncomplete (owed: Record) (writtenAt: DateTime) : bool =
    writtenAt <= owed.At + WriteGrace
    && match owed.Plugins with
       | NoneRunning -> false
       | RunningSince started -> writtenAt >= started
       | StartUnrecorded -> not (wasLeftIncomplete writtenAt)

/// Date back each of `assemblies` that the killed work `owed` names may have left incomplete, for
/// every target framework, and remove its record. Returns the paths dated back. A file that cannot
/// be dated back is logged and skipped.
///
/// `assemblies` are the projects' own: what each compiles to and what it copies that to. The copies
/// in dependents' output directories need nothing, since a build copies again when the time of
/// the original changed.
///
/// The outputs are dated back and never the sources forward (FSHW-172). A source nobody edited
/// that reads as newer than every build makes `test-rerun` refuse assemblies the killed work never
/// touched. Only the files written between the first running plugin's start and the shutdown plus
/// `WriteGrace` qualify: what an earlier build finished is whole, and so is what a later compile
/// wrote (FSHW-95).
///
/// Only files inside the repository (FSHW-131).
let repair (repoRoot: string) (owed: Record) (assemblies: string list) : string list =
    let incomplete =
        assemblies
        |> List.collect acrossFrameworks
        |> List.distinct
        |> List.filter (fun assembly ->
            mayBeIncomplete owed (File.GetLastWriteTimeUtc assembly)
            && not (PathFilter.resolvesOutsideRepo repoRoot assembly))

    let datedBack =
        incomplete
        |> List.filter (fun assembly ->
            try
                File.SetLastWriteTimeUtc(assembly, IncompleteStamp)
                true
            with ex ->
                Logging.warn "scan" $"could not date back %s{assembly} after an interrupted shutdown: %s{ex.Message}"
                false)

    try
        File.Delete(path repoRoot)
    with ex ->
        Logging.warn "scan" $"could not clear the interruption record: %s{ex.GetType().Name}: %s{ex.Message}"

    datedBack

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
/// daemon's first scan repairs the damage: it re-stamps every repository source it dispatches, so
/// that no output written by the killed work is newer than the sources it was built
/// from. A timestamp up-to-date check (MSBuild's, and fshw's artifact-freshness gate)
/// then rebuilds instead of trusting it. The record is removed once that is done.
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

/// What a daemon was doing when it was shut down.
type Record =
    {
        /// When the shutdown was requested (UTC).
        At: DateTime
        /// The daemon's process id.
        Pid: int
        /// The work it owned at that instant: plugin names, and `scan` for a scan.
        InFlight: string list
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

/// One sentence naming the shutdown and its cause, for a log line or a verdict reason.
let describe (record: Record) : string =
    let work = String.concat ", " record.InFlight
    let at = record.At.ToString("o")

    $"the daemon (pid %d{record.Pid}) was shut down at %s{at} while %s{work} was running — \
      %s{causeText record.Cause}; not a crash or an out-of-memory kill. \
      Output that work was writing may be incomplete; the next scan re-stamps the sources so the next \
      build replaces it"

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

/// Write the record when the daemon owned work. Never throws: the daemon is stopping.
/// A root that has gone is not recreated to hold it.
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

            match record.Cause with
            | Stopped cause -> node["cause"] <- causeNode cause
            | Unrecorded -> ()

            FsHwPaths.atomicWriteAllText (path repoRoot) (node.ToJsonString())
        with ex ->
            Logging.warn "daemon" $"could not record the interrupted shutdown: %s{ex.GetType().Name}: %s{ex.Message}"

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
              Cause = parseCause root }
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> None
    | ex ->
        Logging.debug "daemon" $"could not read the interruption record: %s{ex.GetType().Name}: %s{ex.Message}"
        None

/// The record, when it describes a shutdown at or after `since`.
let since (since: DateTime) (record: Record option) : Record option =
    record |> Option.filter (fun r -> r.At >= since.ToUniversalTime())

/// How long after a shutdown was requested its killed work may still have written. The
/// processes are killed, so this covers a write already under way and the disk's clock.
let WriteGrace = TimeSpan.FromSeconds 5.0

/// Re-stamp `files` past anything the killed work `owed` names wrote, and remove its record. A
/// file that cannot be re-stamped is logged and skipped.
///
/// Only the repository's own files: a project also compiles in package sources from the NuGet
/// cache, and a write there reaches every checkout on the machine (FSHW-131).
///
/// The stamp is the shutdown's own moment plus `WriteGrace`, never the present: an output
/// a later compile wrote is newer than it and stays fresh. Stamped "now", every artifact
/// a compile had written since the shutdown read as stale, and a project fshw's own build
/// command does not cover stayed so (FSHW-95). A source written after that moment keeps its
/// own, newer time.
let repair (repoRoot: string) (owed: Record) (files: RepoFiles.RepoFile list) : unit =
    let stamp = min DateTime.UtcNow (owed.At + WriteGrace)

    for file in files |> List.map RepoFiles.path do
        try
            if File.Exists file && File.GetLastWriteTimeUtc file < stamp then
                File.SetLastWriteTimeUtc(file, stamp)
        with ex ->
            Logging.warn "scan" $"could not re-stamp %s{file} after an interrupted shutdown: %s{ex.Message}"

    try
        File.Delete(path repoRoot)
    with ex ->
        Logging.warn "scan" $"could not clear the interruption record: %s{ex.GetType().Name}: %s{ex.Message}"

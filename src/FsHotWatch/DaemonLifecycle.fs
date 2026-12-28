/// Why a daemon started (FSHW-1). A cold start costs a whole scan, and the run record of
/// that scan said only `cold-start`; a reader blaming it on a cause had to guess from the
/// run before, or read the daemon log to find an idle exit.
///
/// So the daemon keeps one small file, `.fshw/daemon-lifecycle.json`, saying where it is
/// in its life. It marks the file `running` as it starts serving, and `left` with its
/// reason as it stops (`leave`). A CLI that restarts a daemon (a changed `.fshw.json`, a
/// different binary) leaves its reason first, and the daemon's own `leave` keeps it: the
/// first reason written wins, as the first stop cause does in `DaemonStop.StopRecord`.
///
/// The next daemon reads the file before it marks it (`start`), and the cold-start run
/// record carries what it read:
/// - no file, and no run ever recorded here: no daemon ever ran here;
/// - no file, but runs were recorded: a daemon from before this file ran here;
/// - `running`: the daemon before never left a reason, so it crashed or was killed;
/// - `left`: the reason it left.
///
/// Measurement, never a verdict input: a write that fails is logged by the caller and the
/// daemon carries on.
module FsHotWatch.DaemonLifecycle

open System
open System.IO
open System.Text.Json.Nodes

/// Who asked a daemon to stop.
[<RequireQualifiedAccess>]
type StopRequester =
    /// A client, with this RPC: `Shutdown` is `fshw stop`, `ReleaseIfSole` a one-shot verb
    /// ending the daemon it started (FSHW-214).
    | Rpc of DaemonStop.StopRpc
    /// A caller in the daemon's own process.
    | InProcess
    /// The record does not say: an fshw from before FSHW-214 wrote it, or one that knows a
    /// requester this build does not.
    | Unrecorded

/// The reason a daemon left, as it or the CLI that stopped it wrote it.
[<RequireQualifiedAccess>]
type ExitReason =
    /// No activity for the idle window (`IdleExit`), on the window it fired on: the full
    /// one, or one memory pressure shortened (FSHW-87).
    | IdleExit of DaemonStop.IdleExitWindow
    /// `.fshw.json` changed: the daemon saw the edit, or a CLI found the hash it was
    /// started with stale and restarted it.
    | ConfigChanged
    /// A CLI found the daemon running another fshw binary and restarted it.
    | BinaryChanged
    /// Asked to stop: `fshw stop`, a one-shot verb's release, an in-process caller.
    | StopRequested of StopRequester
    /// A signal the daemon handles (SIGINT, SIGTERM, SIGHUP); SIGKILL leaves no reason.
    | Signalled of DaemonStop.DaemonSignal
    /// A plugin stopped making progress past its bound and the daemon restarted itself.
    | Wedged
    /// Its footprint stayed above the memory cap and the daemon stopped itself (FSHW-147).
    | MemoryCap
    /// The repository root it served was deleted.
    | RootVanished
    /// Its run was cancelled by something that named no cause: a repository host ending
    /// its session, or a test.
    | Cancelled

module ExitReason =
    /// The reason a daemon stopping for `cause` leaves.
    let ofStopCause (cause: DaemonStop.StopCause) : ExitReason =
        match cause with
        | DaemonStop.RpcStop request -> ExitReason.StopRequested(StopRequester.Rpc request.Rpc)
        | DaemonStop.InProcessCaller -> ExitReason.StopRequested StopRequester.InProcess
        | DaemonStop.Signal signal -> ExitReason.Signalled signal
        | DaemonStop.ConfigChanged -> ExitReason.ConfigChanged
        | DaemonStop.IdleExit window -> ExitReason.IdleExit window
        | DaemonStop.RootVanished -> ExitReason.RootVanished
        | DaemonStop.Wedged _ -> ExitReason.Wedged
        | DaemonStop.MemoryCap _ -> ExitReason.MemoryCap
        | DaemonStop.Cancelled -> ExitReason.Cancelled

    /// The reason's token on the wire.
    let token (reason: ExitReason) : string =
        match reason with
        | ExitReason.IdleExit DaemonStop.IdleExitWindow.Full -> "idle-exit"
        | ExitReason.IdleExit(DaemonStop.IdleExitWindow.PressureShortened _) -> "memory-pressure-idle-exit"
        | ExitReason.ConfigChanged -> "config-change"
        | ExitReason.BinaryChanged -> "binary-change"
        | ExitReason.StopRequested _ -> "stop-requested"
        | ExitReason.Signalled _ -> "signal"
        | ExitReason.Wedged -> "wedged"
        | ExitReason.MemoryCap -> "memory-cap"
        | ExitReason.RootVanished -> "root-vanished"
        | ExitReason.Cancelled -> "cancelled"

    /// The key beside `stop-requested` that names who asked. The token itself stays the same
    /// for every requester, so a reader that knows only the token still reads the record.
    let private requesterKey = "requestedBy"

    let private inProcessToken = "in-process"

    let private requesterOf (node: JsonNode) : StopRequester =
        match node[requesterKey] with
        | null -> StopRequester.Unrecorded
        | value ->
            match value.GetValue<string>() with
            | text when text = inProcessToken -> StopRequester.InProcess
            | text ->
                DaemonStop.StopRpc.tryOfName text
                |> Option.map StopRequester.Rpc
                |> Option.defaultValue StopRequester.Unrecorded

    /// Write `reason` into `node`: its token as `kindKey`, a signal's name or a stop's
    /// requester beside it, and
    /// beside a pressure-shortened idle exit its full window, the window it exited on and how
    /// far that brought the exit forward (`forwardMs`, written for readers and not read back).
    let writeTo (node: JsonObject) (kindKey: string) (reason: ExitReason) : unit =
        node[kindKey] <- JsonValue.Create(token reason)

        match reason with
        | ExitReason.Signalled signal -> node["signal"] <- JsonValue.Create(DaemonStop.DaemonSignal.name signal)
        | ExitReason.StopRequested(StopRequester.Rpc rpc) ->
            node[requesterKey] <- JsonValue.Create(DaemonStop.StopRpc.name rpc)
        | ExitReason.StopRequested StopRequester.InProcess -> node[requesterKey] <- JsonValue.Create inProcessToken
        | ExitReason.IdleExit(DaemonStop.IdleExitWindow.PressureShortened shortening) ->
            node["fullWindowMin"] <- JsonValue.Create(DaemonStop.PressureShortening.fullMin shortening)
            node["windowMin"] <- JsonValue.Create(DaemonStop.PressureShortening.windowMin shortening)

            node["forwardMs"] <-
                JsonValue.Create(int64 (DaemonStop.PressureShortening.forward shortening).TotalMilliseconds)
        | ExitReason.IdleExit DaemonStop.IdleExitWindow.Full
        | ExitReason.ConfigChanged
        | ExitReason.BinaryChanged
        | ExitReason.StopRequested StopRequester.Unrecorded
        | ExitReason.Wedged
        | ExitReason.MemoryCap
        | ExitReason.RootVanished
        | ExitReason.Cancelled -> ()

    let private signalOf (name: string) : DaemonStop.DaemonSignal option =
        [ DaemonStop.SigInt; DaemonStop.SigTerm; DaemonStop.SigHup ]
        |> List.tryFind (fun s -> DaemonStop.DaemonSignal.name s = name)

    /// The reason `writeTo` wrote under `kindKey`; `None` for a token or signal this build
    /// does not know.
    let tryReadFrom (node: JsonNode) (kindKey: string) : ExitReason option =
        match node[kindKey].GetValue<string>() with
        | "idle-exit" -> Some(ExitReason.IdleExit DaemonStop.IdleExitWindow.Full)
        | "memory-pressure-idle-exit" ->
            match node["fullWindowMin"], node["windowMin"] with
            | null, _
            | _, null -> None
            | fullMin, windowMin ->
                DaemonStop.PressureShortening.tryCreate (fullMin.GetValue<int>()) (windowMin.GetValue<int>())
                |> Option.map (DaemonStop.IdleExitWindow.PressureShortened >> ExitReason.IdleExit)
        | "config-change" -> Some ExitReason.ConfigChanged
        | "binary-change" -> Some ExitReason.BinaryChanged
        | "stop-requested" -> Some(ExitReason.StopRequested(requesterOf node))
        | "signal" ->
            match node["signal"] with
            | null -> None
            | name -> signalOf (name.GetValue<string>()) |> Option.map ExitReason.Signalled
        | "wedged" -> Some ExitReason.Wedged
        | "memory-cap" -> Some ExitReason.MemoryCap
        | "root-vanished" -> Some ExitReason.RootVanished
        | "cancelled" -> Some ExitReason.Cancelled
        | _ -> None

/// Why the daemon whose cold start a run record describes started.
[<RequireQualifiedAccess>]
type StartCause =
    /// No daemon ever ran here: no lifecycle file and no run recorded.
    | FirstStart
    /// A daemon ran here before it recorded why it left (an fshw before FSHW-1), or the
    /// record predates the cause.
    | Unrecorded
    /// The daemon before marked itself running and never left a reason: it crashed or
    /// was killed (SIGKILL, an out-of-memory kill, power loss).
    | CrashOrKill
    /// The daemon before left for this reason.
    | After of ExitReason
    /// No daemon: a one-shot run (`check --run-once`) scanned in its own process.
    | NoDaemon

module StartCause =
    let private kindKey = "kind"

    /// The cause as a JSON object: `{"kind": …}`, with what `ExitReason.writeTo` puts beside it.
    let toJson (cause: StartCause) : JsonObject =
        let node = JsonObject()

        match cause with
        | StartCause.FirstStart -> node[kindKey] <- JsonValue.Create "first-start"
        | StartCause.Unrecorded -> node[kindKey] <- JsonValue.Create "unrecorded"
        | StartCause.CrashOrKill -> node[kindKey] <- JsonValue.Create "crash-or-kill"
        | StartCause.NoDaemon -> node[kindKey] <- JsonValue.Create "no-daemon"
        | StartCause.After reason -> ExitReason.writeTo node kindKey reason

        node

    /// The cause `toJson` wrote. Throws on one this build does not know, as every field of
    /// a run record does (`RunRecords.tryParseLine` drops the line).
    let ofJson (node: JsonNode) : StartCause =
        match node[kindKey].GetValue<string>() with
        | "first-start" -> StartCause.FirstStart
        | "unrecorded" -> StartCause.Unrecorded
        | "crash-or-kill" -> StartCause.CrashOrKill
        | "no-daemon" -> StartCause.NoDaemon
        | other ->
            match ExitReason.tryReadFrom node kindKey with
            | Some reason -> StartCause.After reason
            | None -> failwith $"unknown start cause %s{other}"

/// What the lifecycle file says.
[<RequireQualifiedAccess>]
type Mark =
    /// A daemon is serving, or was until it died without leaving a reason.
    | Running of pid: int
    /// The daemon left, for this reason.
    | Left of ExitReason

/// The wire schema of the lifecycle file.
[<Literal>]
let Schema = "fshw-lifecycle-v1"

/// `.fshw/daemon-lifecycle.json` under `repoRoot`.
let path (repoRoot: string) : string =
    Path.Combine(FsHwPaths.root repoRoot, "daemon-lifecycle.json")

let private render (mark: Mark) : string =
    let node = JsonObject()
    node["schema"] <- JsonValue.Create Schema

    match mark with
    | Mark.Running pid ->
        node["state"] <- JsonValue.Create "running"
        node["pid"] <- JsonValue.Create pid
    | Mark.Left reason ->
        node["state"] <- JsonValue.Create "left"
        ExitReason.writeTo node "reason" reason

    node.ToJsonString()

/// What the file at `file` says. `Ok None` when there is no file; `Error` when it cannot
/// be read or holds what this build cannot parse.
// MGA-ERROR-REPORT-001:ok — an unreadable file is an answer here (`Error`), which `start`
// reads as a daemon that never left a reason.
let private tryRead (file: string) : Result<Mark option, string> =
    try
        if not (File.Exists file) then
            Ok None
        else
            let node = JsonNode.Parse(File.ReadAllText file)

            match node with
            | null -> Error "empty"
            | node when node["schema"].GetValue<string>() <> Schema -> Error "another schema"
            | node ->
                match node["state"].GetValue<string>() with
                | "running" -> Ok(Some(Mark.Running(node["pid"].GetValue<int>())))
                | "left" ->
                    match ExitReason.tryReadFrom node "reason" with
                    | Some reason -> Ok(Some(Mark.Left reason))
                    | None -> Error "an unknown reason"
                | other -> Error $"an unknown state %s{other}"
    with ex ->
        Error ex.Message

/// Write `mark`, replacing the file whole. Returns the failure rather than throwing.
// MGA-ERROR-REPORT-001:ok — the failure is the returned `Error`; the lifecycle file is
// measurement and never stops a daemon.
let private write (file: string) (mark: Mark) : Result<unit, string> =
    try
        FsHwPaths.atomicWriteAllText file (render mark)
        Ok()
    with
    | :? IOException as ex -> Error ex.Message
    | :? UnauthorizedAccessException as ex -> Error ex.Message

/// Pure: the start cause a lifecycle file's contents give, and whether runs were recorded
/// here before.
let causeOf (read: Result<Mark option, string>) (runsRecorded: bool) : StartCause =
    match read with
    | Ok(Some(Mark.Left reason)) -> StartCause.After reason
    | Ok(Some(Mark.Running _))
    // A file that cannot be read was torn or written by something else: no reason left.
    | Error _ -> StartCause.CrashOrKill
    | Ok None when runsRecorded -> StartCause.Unrecorded
    | Ok None -> StartCause.FirstStart

/// A daemon starting in `repoRoot`: read why the daemon before it went, then mark this
/// one (`pid`) running. `runsRecorded` is whether `.fshw/runs.jsonl` exists, read before
/// this daemon writes any run. Returns the cause, and the failure to mark when there was one.
let start (repoRoot: string) (pid: int) (runsRecorded: bool) : StartCause * Result<unit, string> =
    let file = path repoRoot
    let cause = causeOf (tryRead file) runsRecorded
    cause, write file (Mark.Running pid)

/// A daemon in `repoRoot` leaving for `reason`, written by the daemon as it stops or by a
/// CLI about to stop it. A reason already left is kept: whoever wrote it knew first why
/// this daemon is going (a CLI restarting it for a changed config sends a plain Shutdown).
let leave (repoRoot: string) (reason: ExitReason) : Result<unit, string> =
    let file = path repoRoot

    match tryRead file with
    | Ok(Some(Mark.Left _)) -> Ok()
    | Ok(Some(Mark.Running _))
    | Ok None
    | Error _ -> write file (Mark.Left reason)

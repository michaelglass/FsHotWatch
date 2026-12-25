/// What a launched child leaves running once it has exited, and how a launch ends it
/// (AUTOMATION-1734). A process the child started is re-parented when the child exits, so it is
/// outside `Process.Kill(true)`'s tree; one that inherited the child's output pipes holds them
/// open, and a launch waiting for them to close would wait for it.
module TestPrune.Trace.Leftovers

open System
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Runtime.InteropServices
open System.Threading

/// Names a launch in its child's environment, which everything the child starts inherits.
[<Literal>]
let LaunchIdEnv = "TESTPRUNE_LAUNCH_ID"

[<DllImport("libc", EntryPoint = "kill", SetLastError = true)>]
extern int private sysKill(int pid, int signal)

[<Literal>]
let private SigTerm = 15

[<Literal>]
let private SigKill = 9

/// How long a process asked to stop (TERM) has before it is killed (KILL).
let TermGrace = TimeSpan.FromMilliseconds 500.0

/// How long a process sent KILL has to be gone before `terminate` reports it still running.
let KillGrace = TimeSpan.FromMilliseconds 500.0

/// Where a launch looks for the processes it left: the machine's process table.
type ProcessTable =
    /// A `/proc` tree at `root`, as Linux has.
    | Proc of root: string
    /// `ps` and `lsof` at these paths, as macOS has.
    | Tools of ps: string * lsof: string

/// This machine's process table: the one choice made by platform.
let current: ProcessTable =
    if OperatingSystem.IsLinux() then
        Proc "/proc"
    else
        Tools("/bin/ps", "/usr/sbin/lsof")

let private pidOf (text: string) =
    match Int32.TryParse(text.Trim()) with
    | true, pid -> Some pid
    | _ -> None

/// What `read` reads of another process's state, or nothing when it cannot be read: the process
/// exited since it was listed, or belongs to another user. Either way it is not one to stop.
let private readable (read: unit -> 'T) : 'T option =
    try
        Some(read ())
    with _ ->
        None

/// Whether `pid`, in a `/proc` tree at `root`, is a zombie: it has exited and closed its descriptors,
/// and waits for its parent (or the reaper it was re-parented to) to collect it. Its state is the
/// field after the last parenthesis of its `stat`, since the command name in parentheses may hold
/// spaces and parentheses itself.
let internal isZombieIn (root: string) (pid: int) : bool =
    readable (fun () -> File.ReadAllText(Path.Combine(root, string pid, "stat")))
    |> Option.exists (fun stat -> stat.Substring(stat.LastIndexOf ')' + 1).TrimStart().StartsWith 'Z')

/// Whether `pid` still runs on `table`'s machine: signal 0 reaches it and, where a `/proc` tree can
/// say, it is not a zombie. A zombie holds no descriptor and does nothing more; only its reaper can
/// make it vanish, and a slow one must not make a stopped process look alive.
let isRunning (table: ProcessTable) (pid: int) : bool =
    sysKill (pid, 0) = 0
    && (match table with
        | Proc root -> not (isZombieIn root pid)
        | Tools _ -> true)

/// Run a tool to its end: its standard output, or why it could not be run.
let private tool (exe: string) (args: string list) : Result<string, string> =
    let psi =
        ProcessStartInfo(exe, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

    args |> List.iter psi.ArgumentList.Add

    try
        using (Process.Start psi) (fun p ->
            let err = p.StandardError.ReadToEndAsync()
            let text = p.StandardOutput.ReadToEnd()
            p.WaitForExit()
            err.Wait()
            Ok text)
    with e ->
        Error $"%s{exe} could not be run: %s{e.Message}"

/// The pids named by the directories directly under a `/proc` tree.
let private procPids (root: string) : int list =
    Directory.GetDirectories root
    |> Array.choose (fun dir -> pidOf (Path.GetFileName dir))
    |> List.ofArray

/// The pids `ps -axww -E -o pid=,command=` lists with `needle` among their environment.
let internal psCarrying (needle: string) (listing: string) : int list =
    listing.Split '\n'
    |> Array.choose (fun line ->
        let line = line.Trim()

        match line.IndexOf ' ' with
        | -1 -> None
        | at when (" " + line.Substring(at + 1) + " ").Contains($" %s{needle} ") -> pidOf (line.Substring(0, at))
        | _ -> None)
    |> List.ofArray

/// The processes other than this one whose environment carries `launchId` (`LaunchIdEnv`).
/// A `/proc` tree gives each process's `environ`; `ps -E` prints the environment of each of this
/// user's processes that exec'd. A forked process that never exec'd shows none there, so `Tools`
/// misses it; `holders` finds it while it holds the output.
let carrying (table: ProcessTable) (launchId: string) : Result<int list, string> =
    let needle = $"%s{LaunchIdEnv}=%s{launchId}"

    match table with
    | Proc root ->
        procPids root
        |> List.filter (fun pid ->
            readable (fun () -> File.ReadAllText(Path.Combine(root, string pid, "environ")))
            |> Option.exists (fun environ -> environ.Split '\000' |> Array.contains needle))
        |> Ok
    | Tools(ps, _) ->
        tool ps [ "-axww"; "-E"; "-o"; "pid=,command=" ]
        |> Result.map (psCarrying needle)

/// The file descriptor under a stream this process reads a child's output from.
let private fdOf (stream: Stream) : Result<int, string> =
    match stream with
    | :? PipeStream as p -> Ok(int (p.SafePipeHandle.DangerousGetHandle()))
    | :? FileStream as f -> Ok(int (f.SafeFileHandle.DangerousGetHandle()))
    | other -> Error $"the output is a %s{other.GetType().Name}, not a pipe"

/// The peers `lsof -F n` names for our read ends (`n->0x…`): the pipes' write ends.
let internal lsofPeers (listing: string) : Result<Set<string>, string> =
    match
        listing.Split '\n'
        |> Array.choose (fun line ->
            if line.StartsWith "n->" then
                Some(line.Substring 3)
            else
                None)
        |> Set.ofArray
    with
    | ends when ends.IsEmpty -> Error "lsof named no peer for the output pipes"
    | ends -> Ok ends

/// The processes other than `self` that `lsof -F pd` lists with a descriptor on one of `ends`.
let internal lsofHolders (ends: Set<string>) (self: int) (listing: string) : int list =
    listing.Split '\n'
    |> Array.fold
        (fun (owner, found) line ->
            if line.StartsWith "p" then
                pidOf (line.Substring 1), found
            elif line.StartsWith "d" && ends.Contains(line.Substring 1) then
                match owner with
                | Some pid when pid <> self -> owner, Set.add pid found
                | _ -> owner, found
            else
                owner, found)
        (None, Set.empty)
    |> snd
    |> Set.toList

/// The target a `/proc` fd link names (`pipe:[…]`), when it can be read.
let private linkTarget (link: string) : string option =
    readable (fun () -> FileInfo(link).LinkTarget) |> Option.bind Option.ofObj

/// The processes other than this one holding the pipes this process reads through `streams`,
/// matched by the pipes' identity, never by a process's name: in a `/proc` tree, any descriptor
/// naming the same pipe; with `lsof`, any descriptor on the write end it names as our read end's
/// peer.
let holders (table: ProcessTable) (streams: Stream list) : Result<int list, string> =
    let self = Environment.ProcessId

    streams
    |> List.fold
        (fun fds stream -> fds |> Result.bind (fun fds -> fdOf stream |> Result.map (fun fd -> fd :: fds)))
        (Ok [])
    |> Result.bind (fun fds ->
        match table with
        | Proc root ->
            let pipes =
                fds
                |> List.choose (fun fd -> linkTarget (Path.Combine(root, string self, "fd", string fd)))
                |> Set.ofList

            procPids root
            |> List.filter (fun pid ->
                pid <> self
                && readable (fun () -> Directory.GetFiles(Path.Combine(root, string pid, "fd")))
                   |> Option.exists (Array.exists (fun link -> linkTarget link |> Option.exists pipes.Contains)))
            |> Ok
        | Tools(_, lsof) ->
            tool
                lsof
                [ "-a"
                  "-p"
                  string self
                  "-d"
                  fds |> List.map string |> String.concat ","
                  "-F"
                  "n" ]
            |> Result.bind lsofPeers
            |> Result.bind (fun ends ->
                tool lsof [ "-u"; Environment.UserName; "-F"; "pd" ]
                |> Result.map (lsofHolders ends self)))

/// What `terminate` did with the processes it was given that were alive.
[<RequireQualifiedAccess>]
type Termination =
    /// Every one is gone: `stopped` of them.
    | Stopped of stopped: int
    /// `survivor`, and `others`, still run after TERM, KILL and `KillGrace`; `stopped` are gone.
    | StillRunning of stopped: int * survivor: int * others: int list

module Termination =
    /// How many of the processes were stopped.
    let stopped (termination: Termination) : int =
        match termination with
        | Termination.Stopped n
        | Termination.StillRunning(n, _, _) -> n

    /// What is still running, for a note: nothing, or `; still running after KILL: 12, 13`.
    let survivorsNote (termination: Termination) : string =
        match termination with
        | Termination.Stopped _ -> ""
        | Termination.StillRunning(_, survivor, others) ->
            "; still running after KILL: "
            + (survivor :: others |> List.map string |> String.concat ", ")

/// How `terminate` reaches processes: whether one still runs, and sending it a signal. The seam a
/// test drives a process through whose death it controls.
type internal Signals =
    { IsRunning: int -> bool
      Send: int -> int -> unit }

/// The time `terminate` waits by, which a test moves itself, so that how soon the machine wakes a
/// paused thread decides nothing (FSHW-189).
type internal Time =
    {
        /// Time the box has been awake, from any origin: a sleep of the box must not spend a grace
        /// (AUTOMATION-1488).
        AwakeNow: unit -> TimeSpan
        Pause: TimeSpan -> unit
    }

/// From one look at whether a signalled process still runs to the next.
let private lookEvery = TimeSpan.FromMilliseconds 50.0

/// `terminate` through `signals`, on `time`.
let internal terminateWith (time: Time) (signals: Signals) (pids: int list) : Termination =
    let isAlive = signals.IsRunning
    let living = pids |> List.distinct |> List.filter isAlive

    /// Until every one of `signalled` is gone, or `grace` has passed.
    let awaitGone (grace: TimeSpan) (signalled: int list) =
        let sent = time.AwakeNow()

        while time.AwakeNow() - sent < grace && signalled |> List.exists isAlive do
            time.Pause lookEvery

    living |> List.iter (fun pid -> signals.Send pid SigTerm)
    awaitGone TermGrace living

    let killed = living |> List.filter isAlive
    killed |> List.iter (fun pid -> signals.Send pid SigKill)

    // A kill takes effect some time after it is sent: wait for each to be gone, as for TERM.
    awaitGone KillGrace killed

    match killed |> List.filter isAlive with
    | [] -> Termination.Stopped living.Length
    | survivor :: others -> Termination.StillRunning(living.Length - 1 - others.Length, survivor, others)

/// This machine's time.
let private realTime: Time =
    { AwakeNow = fun () -> Stopwatch.GetElapsedTime 0L
      Pause = fun by -> Thread.Sleep by }

/// The signals of the machine whose process table `table` is.
let private signalsOn (table: ProcessTable) : Signals =
    { IsRunning = isRunning table
      Send = fun pid signal -> sysKill (pid, signal) |> ignore }

/// Stop each of `pids` still running on `table`'s machine: TERM, then KILL once `TermGrace` has
/// passed for any that ignored it, then wait up to `KillGrace` for the killed to be gone. What
/// still runs then is a survivor, named in the result, never assumed dead.
let terminate (table: ProcessTable) (pids: int list) : Termination =
    terminateWith realTime (signalsOn table) pids

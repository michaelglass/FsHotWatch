/// What the OS says about a pid: its state, its parent, whether it still runs. Shared by the
/// tests that signal a process and then check what outlived it.
module FsHotWatch.Tests.ProcessTable

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices

[<DllImport("libc", EntryPoint = "kill", SetLastError = true)>]
extern int private signal(int pid, int signal)

/// `pid`'s state letter, parent and command, as the OS reports them: `/proc/<pid>/stat`
/// on Linux, `ps` elsewhere. `None` when no such process exists.
let processState (pid: int) : (string * int * string) option =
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
let alive (pid: int) =
    signal (pid, 0) = 0
    && (processState pid
        |> Option.forall (fun (state, _, _) -> not (state.StartsWith "Z")))

/// What the OS says about each pid, for a failure message.
let describePids (pids: (string * int) list) =
    pids
    |> List.map (fun (name, pid) ->
        match processState pid with
        | Some(state, ppid, comm) -> $"%s{name} pid %d{pid}: state %s{state}, parent %d{ppid}, `%s{comm}`"
        | None -> $"%s{name} pid %d{pid}: gone")
    |> String.concat "; "

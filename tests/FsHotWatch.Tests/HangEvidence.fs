/// Evidence for a test whose bounded wait on real child processes expired.
///
/// A fixture that drives real `dotnet` children (restore, build, a nested test run) and
/// waits a few minutes for them loses everything when the wait expires: the test throws,
/// `withTempDir` deletes the worktree, and with it the children's own logs. What the
/// stuck child was doing is then unknowable, and the failure reads as "timed out" and
/// nothing more. `onExpiry` captures, before the timeout propagates, what is needed to
/// answer that: this process's child tree, each child's stacks (`sample` on macOS for
/// native frames, `createdump --triage` for managed ones), and the logs the fixture
/// names, into a directory the CALLER names, which outlives the worktree it captures from.
/// It used to be `.fshw/diagnostics/` of the real repository, the live daemon's state
/// directory (AUTOMATION-1775). The timeout's message names where the evidence is.
///
/// Capture is best-effort and never masks the timeout: a step that fails is recorded in
/// `capture-errors.txt` and the rest go on.
module FsHotWatch.Tests.HangEvidence

open System
open System.IO
open System.Runtime.InteropServices
open FsHotWatch

/// Why a command gave no output to use. `detail` is for a person to read.
type RunFailure =
    /// It was still running at the runner's limit, and was stopped there.
    | OutOfTime of detail: string
    /// It ended, and said no.
    | Refused of detail: string

/// Runs `command args` to completion and returns its output, or why it did not.
type Runner = string -> string -> Result<string, RunFailure>

/// A command that takes a child's stacks.
type StackTool =
    | Sample
    | Createdump

/// A part of a capture that failed.
type CaptureError =
    /// The stacks of a child that was still running.
    | StacksNotTaken of tool: StackTool * pid: int * failure: RunFailure
    /// Any other step: the process listing, the tree file, a kept log.
    | StepFailed of step: string * reason: string

let private detail (failure: RunFailure) : string =
    match failure with
    | OutOfTime detail
    | Refused detail -> detail

/// The line `capture-errors.txt` holds for `error`.
let describe (error: CaptureError) : string =
    match error with
    | StacksNotTaken(Sample, pid, failure) -> $"sample %d{pid}: %s{detail failure}"
    | StacksNotTaken(Createdump, pid, failure) -> $"createdump %d{pid}: %s{detail failure}"
    | StepFailed(step, reason) -> $"%s{step}: %s{reason}"

/// At most this many children get stacks taken: a stuck tree is a handful of processes,
/// and a dump each is not free.
[<Literal>]
let MaxStacked = 6

/// `ps -A -o pid=,ppid=,etime=,stat=,command=` rows as (pid, ppid, the whole line).
let parsePs (text: string) : (int * int * string) list =
    text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun line ->
        match line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries) with
        | [| pid; ppid; _ |] ->
            match Int32.TryParse pid, Int32.TryParse ppid with
            | (true, p), (true, pp) -> Some(p, pp, line.Trim())
            | _ -> None
        | _ -> None)
    |> Array.toList

/// Every descendant of `root` in `rows`, children before grandchildren.
let descendants (root: int) (rows: (int * int * string) list) : (int * string) list =
    let rec walk (frontier: int list) (seen: Set<int>) (acc: (int * string) list) =
        match frontier with
        | [] -> List.rev acc
        | parent :: rest ->
            let children =
                rows
                |> List.filter (fun (pid, ppid, _) -> ppid = parent && not (seen.Contains pid))

            let pids = children |> List.map (fun (pid, _, _) -> pid)

            walk
                (rest @ pids)
                (Set.union seen (Set.ofList pids))
                (List.rev (children |> List.map (fun (pid, _, line) -> pid, line)) @ acc)

    walk [ root ] (Set.singleton root) []

/// Whether a child's command line names a .NET process, which `createdump` can read.
let private isDotnet (line: string) =
    line.Contains "dotnet" || line.Contains ".dll" || line.Contains "testhost"

/// The `.log` files under `path` (or `path` itself when it is a file), each with the
/// name it is kept under.
let private keptFiles (path: string) : (string * string) list =
    if File.Exists path then
        [ path, Path.GetFileName path ]
    elif Directory.Exists path then
        FsHotWatch.SafeWalk.bestEffortFilePaths Set.empty "*.log" path
        |> Seq.map (fun f -> f, Path.GetRelativePath(path, f).Replace('/', '_').Replace('\\', '_'))
        |> Seq.toList
    else
        []

/// Capture into `dir`: the child tree of `rootPid`, stacks for up to `MaxStacked` of
/// those children, and the `.log` files under each of `keep`. Returns the errors met,
/// also written to `capture-errors.txt`; children that exited before their stacks were
/// taken (`alive` says no) are listed in `capture-skips.txt` instead.
/// `captureTo` on a given platform: `onMac` takes native stacks with `sample`, which only
/// macOS has; every platform dumps .NET processes with `createdump`.
let captureToOn
    (onMac: bool)
    (run: Runner)
    (alive: int -> bool)
    (dir: string)
    (rootPid: int)
    (keep: string list)
    : CaptureError list =
    Directory.CreateDirectory dir |> ignore
    let errors = ResizeArray<CaptureError>()
    let skips = ResizeArray<string>()

    // A stack step that fails for a child no longer running lost a race the capture
    // expects (the tree holds other tests' short-lived children too): a skip, not an
    // error. One still running whose stacks could not be taken is a real failure.
    let stackStep (tool: StackTool) (pid: int) (result: Result<string, RunFailure>) =
        match result with
        | Ok _ -> ()
        | Error _ when not (alive pid) ->
            if not (skips.Contains $"%d{pid} exited before its stacks were taken") then
                skips.Add $"%d{pid} exited before its stacks were taken"
        | Error failure -> errors.Add(StacksNotTaken(tool, pid, failure))

    let attempt (what: string) (step: unit -> unit) =
        try
            step ()
        with ex ->
            errors.Add(StepFailed(what, ex.Message))

    let tree =
        match run "ps" "-A -o pid=,ppid=,etime=,stat=,command=" with
        | Ok text ->
            descendants rootPid (parsePs text)
            |> List.filter (fun (_, line) -> not (line.Contains "ps -A -o pid="))
        | Error failure ->
            errors.Add(StepFailed("ps", detail failure))
            []

    attempt "tree" (fun () -> File.WriteAllLines(Path.Combine(dir, "tree.txt"), tree |> List.map snd))

    let createdump =
        Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "createdump")

    for pid, line in List.truncate MaxStacked tree do
        let sampleFile = Path.Combine(dir, $"sample-%d{pid}.txt")
        let dumpFile = Path.Combine(dir, $"dump-%d{pid}.dmp")

        if onMac then
            stackStep Sample pid (run "sample" $"%d{pid} 2 -file %s{sampleFile}")

        if isDotnet line then
            stackStep Createdump pid (run createdump $"--triage -f %s{dumpFile} %d{pid}")

    for source in keep do
        for file, name in keptFiles source do
            attempt $"keep %s{file}" (fun () -> File.Copy(file, Path.Combine(dir, name), true))

    if errors.Count > 0 then
        File.WriteAllLines(Path.Combine(dir, "capture-errors.txt"), errors |> Seq.map describe)

    if skips.Count > 0 then
        File.WriteAllLines(Path.Combine(dir, "capture-skips.txt"), skips)

    List.ofSeq errors

/// `captureToOn` this platform.
let captureTo (run: Runner) (alive: int -> bool) (dir: string) (rootPid: int) (keep: string list) : CaptureError list =
    captureToOn (RuntimeInformation.IsOSPlatform OSPlatform.OSX) run alive dir rootPid keep

/// What a runner answers for a command that ended as `outcome`.
let answer (outcome: ProcessHelper.ProcessOutcome) : Result<string, RunFailure> =
    match outcome with
    | ProcessHelper.Succeeded output -> Ok(ProcessHelper.ProcessOutput.text output)
    | ProcessHelper.TimedOut _ -> Error(OutOfTime $"%A{outcome}")
    | ProcessHelper.Failed _ -> Error(Refused $"%A{outcome}")

/// The real runner: the command, bounded at 20 seconds.
let realRunner: Runner =
    fun command args ->
        ProcessHelper.runProcess
            command
            args
            (FsHotWatch.TestRoots.TestBinary.directory ())
            []
            (ProcessHelper.ProcessBounds.silent (TimeSpan.FromSeconds 20.0))
        |> answer

/// Whether process `pid` is still running.
let private running (pid: int) =
    try
        use p = Diagnostics.Process.GetProcessById pid
        not p.HasExited
    with :? ArgumentException ->
        false

/// Capture this process's child tree and `keep` under a fresh directory in `home` named
/// for `label`, and return that directory.
let capture (home: string) (label: string) (keep: string list) : string =
    let dir =
        Path.Combine(home, $"""hang-%s{DateTime.UtcNow.ToString "yyyyMMddTHHmmss"}-%s{label}""")

    captureTo realRunner running dir Environment.ProcessId keep |> ignore
    dir

let rec private isTimeout (ex: exn) =
    match ex with
    | :? TimeoutException -> true
    | :? AggregateException as agg -> agg.InnerExceptions |> Seq.exists isTimeout
    | _ -> false

/// `onExpiry` with the capture supplied.
let onExpiryWith
    (captureWith: string -> string list -> string)
    (label: string)
    (keep: unit -> string list)
    (work: unit -> 'T)
    : 'T =
    try
        work ()
    with ex when isTimeout ex ->
        let dir = captureWith label (keep ())
        raise (TimeoutException($"%s{ex.Message} — evidence captured in %s{dir}", ex))

/// Run `work`; if it times out, capture evidence into `home` (`capture home label (keep ())`)
/// first and rethrow as a `TimeoutException` naming where it is.
let onExpiry (home: string) (label: string) (keep: unit -> string list) (work: unit -> 'T) : 'T =
    onExpiryWith (capture home) label keep work

module FsHotWatch.ProcessHelper

open System
open System.Diagnostics
open System.Text
open System.Threading
open System.Threading.Tasks

/// What a spawned child ACTUALLY said — tagged with whether we managed to hear all
/// of it.
///
/// A child's output is read by stream pumps that end at EOF. When the drain window
/// closes with a pump still open, an empty capture means "we read nothing", which is
/// a different fact from "the child printed nothing" — so the two are different
/// VALUES. A caller that only renders text can use `ProcessOutput.text`; a caller
/// that decides anything must match and handle `DrainTimedOut` explicitly.
[<RequireQualifiedAccess>]
type ProcessOutput =
    /// Both pumps reached EOF inside the drain window: `text` is the child's
    /// COMPLETE stdout+stderr (trimmed). The only capture you may assert against.
    | Drained of text: string
    /// We never saw EOF on both streams — either the drain window elapsed with a
    /// pump still blocked on a pipe a GRANDCHILD holds open (see
    /// `PostExitDrainWindow`), or a pump's read DIED on a pipe torn down by the
    /// timeout-kill. `captured` is whatever bytes had arrived by then; `""` here
    /// means "we read nothing", NEVER "the child printed nothing".
    | DrainTimedOut of captured: string * window: TimeSpan

[<RequireQualifiedAccess>]
module ProcessOutput =

    /// The captured bytes, untagged — for callers that only SEARCH the text for a
    /// marker they either find or don't (a runner's "Zero tests ran" line), where a
    /// short capture can only ever cost a hit, never invent one.
    ///
    /// Do NOT use this to conclude something from an ABSENCE. If the emptiness (or
    /// the exact value) of the output is what you are deciding on, match the
    /// `ProcessOutput` and treat `DrainTimedOut` as the non-answer that it is.
    let text (output: ProcessOutput) : string =
        match output with
        | ProcessOutput.Drained text -> text
        | ProcessOutput.DrainTimedOut(captured, _) -> captured

/// What happened when we tried to tear down a timed-out child's process tree.
/// "I could not kill it" must never be spelled the same way as "I killed it": a
/// caller who reads `TimedOut` as a promise the tree is dead walks away from a
/// runaway that may still hold a lock, a port or a pipe.
///
/// `NoComparison`: this carries the failing `exn` itself, and exceptions do not
/// order. Equality still holds, which is all any call site asks of it.
[<RequireQualifiedAccess; NoComparison>]
type KillOutcome =
    /// `Kill(entireProcessTree = true)` returned: the tree is dead. Also the outcome of a
    /// kill that did not return when escalation then established every member is gone.
    | Killed
    /// The child had ALREADY exited when the kill landed — the documented race
    /// between the timeout firing and the child's natural exit
    /// (`isExpectedKillException`). Nobody had to kill it and the tree is dead
    /// either way, so this is benign: a kill we did not need, NOT a kill we failed.
    | AlreadyExited
    /// The kill FAILED, for a reason that is not the already-exited race. As far as
    /// we know the child — and every grandchild it spawned — is STILL RUNNING, and
    /// we are about to stop watching it. This is the case that may never be silent.
    | KillFailed of reason: exn
    /// The kill CALL never RETURNED inside the teardown budget: no success, no
    /// refusal, no answer at all. We stopped waiting so this run could still reach a
    /// verdict — an unbounded wait here is a phase that cannot finish, and a phase
    /// that cannot finish cannot report.
    ///
    /// Distinct from `KillFailed`: that is the OS telling us no, this is the OS
    /// telling us nothing. Both leave the tree unaccounted for and both fail closed,
    /// but only one of them has a reason to give.
    | KillTimedOut of budget: TimeSpan

/// Outcome of running an external process. Tagged so callers can tell a
/// nonzero exit from a timeout-induced kill without parsing the output.
///
/// The VERDICT rides on the exit code, never on stream EOF — a child that exits 0
/// while a grandchild holds its stdout pipe has still succeeded. So a drain that
/// could not finish does not change the case; it is carried INSIDE the output.
///
/// `NoComparison` follows from `KillOutcome`'s.
[<NoComparison>]
type ProcessOutcome =
    /// Process exited with code 0. `output` is combined stdout+stderr (trimmed).
    | Succeeded of output: ProcessOutput
    /// Process exited with a nonzero code. `output` is combined stdout+stderr.
    | Failed of exitCode: int * output: ProcessOutput
    /// Process did not exit within the timeout, so we killed its tree. `tail` is
    /// whatever stdout+stderr we drained before the kill — best-effort, and
    /// typically a `DrainTimedOut` because the kill tears the pipes down under the
    /// pumps.
    ///
    /// `kill` is whether the teardown ACTUALLY happened. It rides on the value
    /// rather than in a log line, because "timed out, tree killed" and "timed out,
    /// tree still running" are different facts.
    | TimedOut of after: TimeSpan * tail: ProcessOutput * kill: KillOutcome

/// Outcome of an in-process unit of work bounded by a wall-clock timeout.
type WorkOutcome<'a> =
    | WorkCompleted of 'a
    | WorkTimedOut of after: TimeSpan

let isSucceeded =
    function
    | Succeeded _ -> true
    | _ -> false

let isTimedOut =
    function
    | TimedOut _ -> true
    | _ -> false

/// A child that did NOT choose its exit code — the OS terminated it.
///
/// The distinction is the whole point. A test runner's exit code is normally
/// EVIDENCE: 0 means the suite passed, Microsoft.Testing.Platform's small codes say
/// which way it failed. For a SIGNALLED child it is evidence of nothing about the
/// tests — whatever the runner had written when the signal landed is a partial
/// transcript, not a result. The bug this fixes: a saturated box that gets its test
/// host killed used to report the transcript's half-written per-test rows as a mass
/// regression, which is a non-result rendered as a definite negative.
type TerminatingSignal =
    {
        /// The POSIX signal number (`SIGKILL` = 9).
        Number: int
        /// Its conventional name (`"SIGKILL"`).
        Name: string
    }

module TerminatingSignal =
    /// The signals whose delivery is recognised as "this child was killed".
    ///
    /// A NAMED, CLOSED list, not the whole `129..160` band. Two reasons, and they pull
    /// the same way:
    ///
    ///   * every number here means the SAME signal on Linux and on macOS, so the name
    ///     reported is never a platform guess. The ones that differ (SIGBUS is 10 on
    ///     macOS and 7 on Linux; 10 is SIGUSR1 on Linux) are deliberately ABSENT — an
    ///     unrecognised code falls through to the pre-existing behaviour, which is a
    ///     red, so the omission costs a wrong-but-still-non-green verdict rather than
    ///     inventing a signal name;
    ///   * every number here is far outside the exit codes a test runner CHOOSES.
    ///     MTP's documented codes are single digits, so nothing a runner deliberately
    ///     returns can be mistaken for a signal death. That is the direction that
    ///     matters: a REAL mass failure must never be reported as an abort.
    let private named =
        Map
            [ 1, "SIGHUP"
              2, "SIGINT"
              3, "SIGQUIT"
              4, "SIGILL"
              6, "SIGABRT"
              8, "SIGFPE"
              9, "SIGKILL"
              11, "SIGSEGV"
              13, "SIGPIPE"
              15, "SIGTERM"
              24, "SIGXCPU"
              25, "SIGXFSZ" ]

    /// The shell convention .NET follows on Unix: a child terminated by signal N is
    /// reported through `Process.ExitCode` as `128 + N`.
    [<Literal>]
    let SignalExitBase = 128

    /// Was this exit code produced by a SIGNAL rather than chosen by the program?
    /// `None` for every ordinary exit code, including every code a test runner emits.
    ///
    /// Pure and total, so both directions are assertable without killing a real
    /// process — and `ProcessHelperTests` additionally kills one, so the `128 + N`
    /// convention is a MEASURED fact about this runtime and not a remembered one.
    ///
    /// The convention is POSIX; on Windows nothing produces these codes and a program
    /// that returned one anyway would be reported as an abort rather than a red. Both
    /// are non-green, so the gate still refuses — this can never manufacture a pass.
    let tryOfExitCode (exitCode: int) : TerminatingSignal option =
        named
        |> Map.tryFind (exitCode - SignalExitBase)
        |> Option.map (fun name ->
            { Number = exitCode - SignalExitBase
              Name = name })

/// Was this the SDK refusing to run a local tool that is not restored, rather than the tool
/// speaking? The SDK has no exit code of its own for it, only this advice.
let isToolNotRestored (output: string) : bool =
    output.Contains("dotnet tool restore", StringComparison.OrdinalIgnoreCase)

/// Was this process TERMINATED by a signal? The `ProcessOutcome`-level form of
/// `TerminatingSignal.tryOfExitCode`.
///
/// `TimedOut` answers `None` deliberately, even though we killed that child ourselves:
/// a timeout already HAS its own outcome, carrying who killed it and whether the kill
/// landed. Folding it in here would replace a specific fact ("it overran its budget")
/// with a vaguer one ("something killed it").
let terminatingSignalOf (outcome: ProcessOutcome) : TerminatingSignal option =
    match outcome with
    | Failed(code, _) -> TerminatingSignal.tryOfExitCode code
    | Succeeded _
    | TimedOut _ -> None

/// Render a capture for a HUMAN — a log line, a plugin status, an error entry. An
/// incomplete drain is NAMED in the rendered text. (`ProcessOutput.text` is the
/// untagged form for text-searching.)
let renderOutput (output: ProcessOutput) : string =
    match output with
    | ProcessOutput.Drained text -> text
    | ProcessOutput.DrainTimedOut(captured, window) ->
        $"%s{captured}\n[fshw] OUTPUT INCOMPLETE: the child exited but its streams never reached EOF within \
          %d{int window.TotalSeconds}s (a grandchild is holding the pipe open, or the read died with it). The text \
          above is what we caught, not what the child said."

/// Render a teardown budget the way an operator reads it: whole seconds when it is at
/// least one, milliseconds when it is shorter. A 250 ms budget rendered as `int
/// TotalSeconds` is the string "0s" — a diagnostic that hides its own number, and
/// reads as "we did not wait at all".
let internal renderBudget (budget: TimeSpan) : string =
    if budget.TotalSeconds >= 1.0 then
        $"%d{int budget.TotalSeconds}s"
    else
        $"%d{int budget.TotalMilliseconds}ms"

/// The operator-facing note for a kill that did NOT happen — empty string when the
/// tree is dead (whether we killed it or it beat us to it).
///
/// Callers that render `outputOf` get it for free; callers that compose their OWN
/// timeout message (DepsFreshness, the plugins) must append it, so a leaked process
/// tree is reported whichever site phrased the timeout.
let renderKill (kill: KillOutcome) : string =
    match kill with
    | KillOutcome.Killed
    | KillOutcome.AlreadyExited -> ""
    | KillOutcome.KillFailed reason ->
        $"\n[fshw] KILL FAILED: %s{reason.GetType().Name}: %s{reason.Message} — we could NOT tear down this process \
          tree, so the child (and any grandchild it spawned) is STILL RUNNING and is no longer being watched. It may \
          hold a lock, a port or a pipe; kill it by hand."
    | KillOutcome.KillTimedOut budget ->
        $"\n[fshw] KILL TIMED OUT: tearing down this process tree did not return within %s{renderBudget budget}, \
          so we stopped waiting in order to report this run at all. We never \
          established that the child (or any grandchild it spawned) is dead, and it is no longer being watched — \
          assume it is STILL RUNNING. It may hold a lock, a port or a pipe; kill it by hand."

/// The SHORT form of `renderKill`, for the one-line summaries and verdicts a plugin
/// puts on a status line (`"tests: timed out after 30s"`), where the paragraph above
/// will not fit. Empty when the tree is dead. A bare "timed out after 30s" would read
/// as "the runaway is over", which a failed kill makes false.
let renderKillBrief (kill: KillOutcome) : string =
    match kill with
    | KillOutcome.Killed
    | KillOutcome.AlreadyExited -> ""
    | KillOutcome.KillFailed _ -> " (KILL FAILED — process tree STILL RUNNING)"
    | KillOutcome.KillTimedOut _ -> " (KILL TIMED OUT — process tree UNACCOUNTED FOR)"

/// Combined output regardless of outcome — for callers that just want the text
/// to render in a status line. Names a kill we FAILED to perform: every plugin
/// surfaces its diagnostic through here, so this one site reaches an operator no
/// matter which spawn leaked the tree.
let outputOf (outcome: ProcessOutcome) : string =
    match outcome with
    | Succeeded out -> renderOutput out
    | Failed(_, out) -> renderOutput out
    | TimedOut(after, tail, kill) ->
        $"timed out after %d{int after.TotalSeconds}s%s{renderKill kill}\n%s{renderOutput tail}"

/// Exception classes we treat as benign on the timeout-kill path. `Process.Kill`
/// raises InvalidOperationException only when the process has already exited (a
/// race between WaitForExit's timeout and the child's natural exit). Anything else
/// (Win32Exception permission failure, NullReferenceException, etc.) is a real
/// problem and propagates.
let isExpectedKillException (ex: exn) : bool =
    match ex with
    | :? InvalidOperationException -> true
    | _ -> false

/// Exception classes we treat as benign on the post-kill drain path. Task.WaitAll
/// bundles task failures as AggregateException; the underlying stream reads can
/// raise IOException (pipe broken after kill) or ObjectDisposedException (stream
/// closed by the kill). All are expected. Anything else propagates.
let isExpectedDrainException (ex: exn) : bool =
    match ex with
    | :? AggregateException -> true
    | :? IO.IOException -> true
    | :? ObjectDisposedException -> true
    | _ -> false

/// Did a stream pump that has STOPPED reading do so at EOF?
///
/// `None` — the read loop ran to EOF: the stream is exhausted and what we captured
/// from it is complete.
///
/// `Some ex` — the read DIED. On the timeout-kill path that is expected (the kill
/// tears the pipe down under the pump) and means the capture is not provably
/// complete, so this reports `false` and the drain is classified as timed-out.
/// Anything OUTSIDE the expected classes is re-raised on the pump's task rather than
/// laundered into "the child printed nothing".
///
/// Pure so all three arms are covered deterministically — the live paths need a
/// torn-down pipe (exercised end-to-end in FsHotWatch.IntegrationTests).
let internal pumpReachedEof (failure: exn option) : bool =
    match failure with
    | None -> true
    | Some ex when isExpectedDrainException ex -> false
    | Some ex -> raise ex

/// THE SECOND BUDGET. A run's own timeout bounds how long the child may take; this
/// bounds how long TEARING IT DOWN may take, and it exists because those are
/// different failures with the same symptom.
///
/// `Process.Kill(entireProcessTree = true)` is not a signal, it is a WALK: the
/// runtime enumerates the tree (a `/proc` scan on Linux, a `sysctl` process-table
/// snapshot on macOS) and kills it from the leaves up. A walk over a starved box, or
/// over a table the kernel is contending on, can take arbitrarily long — and an
/// arbitrarily long teardown makes every phase downstream of it arbitrarily long too:
/// the project task never returns, `Async.Parallel` never completes, the plugin never
/// emits `TestRunCompleted`, and the only thing that eventually ends the run is the
/// daemon's hour-scale wedge watchdog, which reports nothing about what happened.
///
/// 10s is far past any healthy teardown (a real tree dies in milliseconds) and far
/// short of the watchdog. A kill that has not returned in 10s is not coming back, and
/// waiting longer buys evidence nobody will read.
let internal TeardownBudget = TimeSpan.FromSeconds 10.0

/// A floor under the bounds an accounted teardown waits on the OS with: the process-table
/// read that names the tree, the grace a stopped tree gets to exit, and the step a member
/// left at the bottom of it gets to exit on its own (AUTOMATION-1414).
///
/// Production installs none. A test of a real teardown on a real OS installs a hang cap:
/// each of these waits ends the moment its event happens (`ps` exits, the tree is gone),
/// so a correct teardown is decided by the event and only a wedged one reaches the bound.
/// Without it, a saturated box (load ~240) let `ps` miss the 10 s `TeardownBudget`, and the
/// tests asserting what a teardown found read "tree termination UNKNOWN", or found a tree
/// killed outright instead of stopped from the bottom up.
///
/// Scoped by an `AsyncLocal`, like `ProcessRegistry`, so it reaches the work started in
/// the scope that installed it and no other.
[<RequireQualifiedAccess>]
module internal TeardownPatience =
    let private floor = AsyncLocal<TimeSpan>()

    /// `bound`, or the patience installed in this scope when that is longer.
    let atLeast (bound: TimeSpan) : TimeSpan =
        let patience = floor.Value
        if patience > bound then patience else bound

    /// A stop's `(grace, step)` under the installed patience: the step is at least the
    /// patience, and the grace at least the patience plus however much the step grew, so
    /// a member that reaches the bottom of the tree late still gets its whole step.
    let stop (grace: TimeSpan) (step: TimeSpan) : TimeSpan * TimeSpan =
        let step' = atLeast step
        atLeast grace + (step' - step), step'

    /// Give every teardown started in this scope at least `patience` per wait, until the
    /// result is disposed.
    let install (patience: TimeSpan) : IDisposable =
        let previous = floor.Value
        floor.Value <- patience

        { new IDisposable with
            member _.Dispose() = floor.Value <- previous }

/// What the kill CALL did — the raw, unclassified fact, separated from what it MEANS
/// so `classifyKill` can stay pure and total.
[<RequireQualifiedAccess; NoComparison>]
type internal KillCall =
    /// The call returned without throwing.
    | Returned
    /// The call threw. Whether that is benign is `isExpectedKillException`'s call.
    | Threw of exn
    /// The call did not return inside `budget`. We are no longer waiting on it, and
    /// the thread it is running on is abandoned.
    | DidNotReturn of budget: TimeSpan

/// Run a process-tree kill under a wall-clock budget and report what the CALL did.
///
/// The kill runs on a DEDICATED thread (`LongRunning`), never a pool item. The whole
/// reason this bound exists is a box loaded flat enough that a walk of the process
/// table stalls — exactly the state in which a queued pool item may never be
/// scheduled at all. Reporting "the kill did not return" for a kill that never
/// STARTED would be a different lie in the same shape as the one we are fixing.
///
/// A budget that expires ABANDONS the thread rather than aborting it: there is no
/// safe way to interrupt a thread inside a syscall, and the caller's problem is that
/// it needs to report NOW, not that the kill must stop. If the OS eventually answers,
/// nobody is listening — which is why the tree is booked as leaked either way.
let internal callKillWithin (budget: TimeSpan) (kill: unit -> unit) : KillCall =
    let attempt =
        Task.Factory.StartNew(
            (fun () ->
                try
                    kill ()
                    None
                with ex ->
                    Some ex),
            TaskCreationOptions.LongRunning
        )

    if attempt.Wait(int budget.TotalMilliseconds) then
        match attempt.Result with
        | None -> KillCall.Returned
        | Some ex -> KillCall.Threw ex
    else
        KillCall.DidNotReturn budget

/// Classify what the kill CALL did into what it means for the tree.
/// `isExpectedKillException` decides which throw is the benign already-exited race
/// and which is a real failure.
///
/// Pure, so all four arms — including the failure arm, which live-fire would need a
/// process we are genuinely forbidden to kill, and the no-answer arm, which would
/// need an unkillable one — are covered deterministically.
let internal classifyKill (call: KillCall) : KillOutcome =
    match call with
    | KillCall.Returned -> KillOutcome.Killed
    | KillCall.Threw ex when isExpectedKillException ex -> KillOutcome.AlreadyExited
    | KillCall.Threw ex -> KillOutcome.KillFailed ex
    | KillCall.DidNotReturn budget -> KillOutcome.KillTimedOut budget


/// The `ps` arguments that print the process table `parseProcessTable` reads.
///
/// STATE comes FIRST because it is the one column a `ps` may leave blank: the procps
/// that nix ships on macOS prints only the modifier flags (`s`, `+`, `N`), so an
/// ordinary un-niced process gets an empty STATE. Between PPID and COMMAND a blank is
/// indistinguishable from a command whose first word is short and state-like (`R`,
/// `S`); in front of PID it is unambiguous, because a state is never an integer and a
/// pid always is. That keeps the parse independent of which `ps` is first on PATH.
let internal processTableArgs = "-A -o stat=,pid=,ppid=,command="

/// One row of the OS process table, as `ps` prints it with `processTableArgs`.
///
/// The COMMAND rides along with the pid because a pid alone cannot tell "the same
/// process, still running" from "a recycled pid, somebody else's process" — and a
/// report that names a stranger as our leak sends an operator to kill the wrong thing.
type internal ProcessRow =
    {
        Pid: int
        ParentPid: int
        /// Exited but not yet reaped. Dead: it holds no lock, port or pipe.
        Zombie: bool
        Command: string
        /// The process group this process is in, when the source of the row knew it.
        ProcessGroup: int option
    }

/// The first whitespace-separated word of `text` and everything after it.
let private splitWord (text: string) : string * string =
    let text = text.TrimStart(' ', '\t')

    match text.IndexOfAny [| ' '; '\t' |] with
    | -1 -> text, ""
    | i -> text.Substring(0, i), text.Substring i

/// Parse `ps` output printed with `processTableArgs`: an optional state, then two
/// integers and a command. A blank state is a live process, not a zombie. Lines without
/// both integers and a command are skipped — a header, a blank line, a truncated tail.
let internal parseProcessTable (text: string) : ProcessRow list =
    text.Split('\n')
    |> Array.choose (fun line ->
        let first, afterFirst = splitWord line

        let stat, afterStat =
            match Int32.TryParse first with
            | true, _ -> "", line
            | false, _ -> first, afterFirst

        let pid, afterPid = splitWord afterStat
        let ppid, command = splitWord afterPid

        match Int32.TryParse pid, Int32.TryParse ppid, command.Trim() with
        | (true, p), (true, pp), command when command <> "" ->
            Some
                { Pid = p
                  ParentPid = pp
                  Zombie = stat.StartsWith "Z"
                  Command = command
                  ProcessGroup = None }
        | _ -> None)
    |> Array.toList

/// The root (when it is still in the table) followed by every process descended from
/// it by parent pid, transitively — the tree `Kill(entireProcessTree = true)` aims at.
///
/// A descendant that was re-parented away BEFORE this snapshot (a double fork) is not
/// in it: the table no longer links it to the root, and nothing else does either.
let internal treeOf (rootPid: int) (rows: ProcessRow list) : ProcessRow list =
    let children = rows |> List.groupBy _.ParentPid |> Map.ofList

    let rec below pid =
        match Map.tryFind pid children with
        | Some kids -> kids |> List.collect (fun kid -> kid :: below kid.Pid)
        | None -> []

    let root = rows |> List.filter (fun r -> r.Pid = rootPid)
    // A zombie has already exited: nothing to aim a kill at, nothing that can leak.
    root @ below rootPid |> List.filter (fun r -> not r.Zombie)

/// A process we own, named by the identity that survives pid recycling: the pid AND the
/// moment the OS started it. A pid alone is a number the OS hands out again; a pid whose
/// start time has changed is somebody else's process, and is never signalled.
[<NoComparison>]
type internal OwnedPid = { Pid: int; StartedAt: DateTime }

/// What escalating a tree whose kill did not return established. `Survivors` empty means
/// every member we could find is gone (exited, or a zombie: exited, holding nothing).
[<NoComparison>]
type internal Escalation =
    {
        Root: int
        /// Every signal sent, in order: pid, signal name, and whether it was delivered.
        Sent: (int * string * Result<unit, string>) list
        /// Members gone by the end: absent from the process table, or zombies.
        Exited: int list
        /// Pids that now belong to a different process. Left alone, never signalled.
        Recycled: int list
        /// Members still running and still ours after SIGKILL, or whose state or
        /// ownership could not be established, with why. These stay LEAKED.
        Survivors: (int * string) list
    }

/// The OS operations escalation needs, injected so the hang, the refusal and the recycled
/// pid are all deterministic in tests.
[<NoComparison; NoEquality>]
type internal EscalationOps =
    {
        ReadTable: unit -> Result<ProcessRow list, string>
        /// The start time of the process that holds `pid` NOW.
        StartTimeOf: int -> Result<DateTime, string>
        /// Send signal `signum` to `pid`.
        Signal: int -> int -> Result<unit, string>
        /// Send signal `signum` to every member of process group `pgid`.
        SignalGroup: int -> int -> Result<unit, string>
        Pause: unit -> unit
        /// Liveness polls per signal before escalating (or giving up).
        Attempts: int
    }

/// A member escalation follows: its pid, and the start time recorded for it (or why none
/// could be).
[<NoComparison>]
type private Tracked =
    { Pid: int
      Identity: Result<DateTime, string> }

/// One member's state in one process-table read.
[<RequireQualifiedAccess>]
type private MemberState =
    /// Absent from the table, or a zombie: exited, and holding nothing. Its parent (or,
    /// once the parent dies, init) reaps it; a pid we did not start is not ours to wait on.
    | Gone
    /// Running, and its start time still matches the one we recorded.
    | Ours
    /// Running, but the pid now belongs to a process started at another time.
    | Recycled
    /// Running (as far as we can tell), but nothing proves it is ours. Never signalled,
    /// and polled again: a member that exited between two reads resolves to `Gone`.
    | Unproven of reason: string

let private stateIn (ops: EscalationOps) (rows: ProcessRow list) (m: Tracked) : MemberState =
    match rows |> List.tryFind (fun r -> r.Pid = m.Pid) with
    | None -> MemberState.Gone
    | Some r when r.Zombie -> MemberState.Gone
    | Some _ ->
        match m.Identity with
        | Error reason ->
            MemberState.Unproven
                $"its ownership could not be established: its start time could not be read when the tree was \
                  recorded (%s{reason})"
        | Ok recorded ->
            match ops.StartTimeOf m.Pid with
            | Ok startedAt when startedAt = recorded -> MemberState.Ours
            | Ok _ -> MemberState.Recycled
            | Error reason ->
                MemberState.Unproven
                    $"its ownership could not be re-established: its start time could not be read (%s{reason})"

/// Everything escalation has established so far, newest first in each list.
[<NoComparison>]
type private Ledger =
    { Sent: (int * string * Result<unit, string>) list
      Exited: int list
      Recycled: int list }

/// The members one sweep found still running: ours, and unproven with why.
[<NoComparison>]
type private Sweep =
    {
        Ours: Tracked list
        Unproven: (Tracked * string) list
        /// Members of the root's process group still running in this read. Empty when the
        /// group cannot be proven ours or the table could not be read.
        Group: int list
        /// Why this read had to rest on start times alone, when it did: such a member is
        /// proven ours, but whether it is still running is not known.
        Unreadable: string option
    }

let private pendingIn (s: Sweep) : Tracked list = s.Ours @ List.map fst s.Unproven

/// The live members of `root`'s process group, which `kill(-pgid, ...)` will reach, in one
/// table read. A group outlives its leader, and the kernel does not hand out a pid while a
/// group of that id still exists, so members with no leader row are still ours. A leader
/// row whose start time is not the recorded one is a recycled pid, and its group is
/// somebody else's: never signalled.
let private groupIn (ops: EscalationOps) (root: OwnedPid) (rows: ProcessRow list) : int list =
    let leaderIsOurs =
        match rows |> List.tryFind (fun r -> r.Pid = root.Pid) with
        | None -> true
        | Some r when r.Zombie -> true
        | Some _ ->
            match ops.StartTimeOf root.Pid with
            | Ok startedAt -> startedAt = root.StartedAt
            | Error _ -> false

    if leaderIsOurs then
        rows
        |> List.filter (fun r -> r.ProcessGroup = Some root.Pid && not r.Zombie)
        |> List.map _.Pid
    else
        []

/// A member's state with no table to read: its start time alone. A match proves it is
/// still the process we recorded, so a table nobody can read does not strand the tree.
let private stateWithoutTable (ops: EscalationOps) (why: string) (m: Tracked) : MemberState =
    match m.Identity with
    | Error reason -> MemberState.Unproven $"%s{why}; its start time could not be recorded either (%s{reason})"
    | Ok recorded ->
        match ops.StartTimeOf m.Pid with
        | Ok startedAt when startedAt = recorded -> MemberState.Ours
        | Ok _ -> MemberState.Recycled
        | Error reason -> MemberState.Unproven $"%s{why}; its start time could not be read either (%s{reason})"

/// File `members` by their state in one fresh table read. `Gone` and `Recycled` are final
/// and go to the ledger; the rest are returned to be polled again.
let private sweep (ops: EscalationOps) (root: OwnedPid) (members: Tracked list) (ledger: Ledger) : Sweep * Ledger =
    let file (stateOf: Tracked -> MemberState) =
        members
        |> List.fold
            (fun (s: Sweep, l: Ledger) m ->
                match stateOf m with
                | MemberState.Ours -> { s with Ours = m :: s.Ours }, l
                | MemberState.Unproven reason ->
                    { s with
                        Unproven = (m, reason) :: s.Unproven },
                    l
                | MemberState.Gone -> s, { l with Exited = m.Pid :: l.Exited }
                | MemberState.Recycled ->
                    s,
                    { l with
                        Recycled = m.Pid :: l.Recycled })
            ({ Ours = []
               Unproven = []
               Group = []
               Unreadable = None },
             ledger)

    let finish (s: Sweep, l: Ledger) (group: int list) (unreadable: string option) =
        { Ours = List.rev s.Ours
          Unproven = List.rev s.Unproven
          Group = group
          Unreadable = unreadable },
        l

    match ops.ReadTable() with
    | Error reason ->
        let why =
            $"the process table could not be read (%s{reason}), so its state is unknown"

        finish (file (stateWithoutTable ops why)) [] (Some why)
    | Ok rows -> finish (file (stateIn ops rows)) (groupIn ops root rows) None

/// Send `signal` to every member a fresh sweep proves is still ours, then poll until
/// nothing is left running or the attempts run out. `observe` is told what is established
/// before every pause.
let private signalRound
    (ops: EscalationOps)
    (root: OwnedPid)
    (observe: Ledger -> Tracked list -> unit)
    (signum: int, name: string)
    (members: Tracked list)
    (ledger: Ledger)
    : Sweep * Ledger =
    let before, ledger = sweep ops root members ledger

    // One `kill(-pgid, ...)` reaches every member of the group, including one forked after
    // this read. A member that has left the group is signalled by its own pid.
    let groupSent =
        if List.isEmpty before.Group then
            []
        else
            [ root.Pid, $"%s{name} to process group", ops.SignalGroup root.Pid signum ]

    let individually =
        before.Ours |> List.filter (fun m -> not (List.contains m.Pid before.Group))

    let sent =
        groupSent
        @ (individually |> List.map (fun m -> m.Pid, name, ops.Signal m.Pid signum))

    let ledger =
        { ledger with
            Sent = List.rev sent @ ledger.Sent }

    let rec poll attempt (left: Tracked list) (l: Ledger) =
        let s, l = sweep ops root left l

        if List.isEmpty (pendingIn s) || attempt >= ops.Attempts then
            s, l
        else
            observe l (pendingIn s)
            ops.Pause()
            poll (attempt + 1) (pendingIn s) l

    poll 1 (pendingIn before) ledger

/// Escalate a tree whose kill did not return: SIGTERM, then SIGKILL, to every member still
/// running AND still ours, each followed by a bounded liveness poll.
///
/// Ownership is the recorded identity, never a name or a path: the root must still have
/// the start time recorded when we launched it, and its descendants are the processes the
/// table links to it at that moment, each recorded with its own start time. Every signal is
/// preceded by a fresh check, so a pid the OS hands to somebody else mid-escalation is
/// dropped, not signalled. A member whose start time cannot be read is never signalled; it
/// is polled until it is gone, and stays a survivor if it is not.
///
/// The root leads its own process group (`ownProcessGroup`), so one `kill(-pgid, ...)` also
/// reaches members the table no longer links to it: a double fork, or a child orphaned
/// when its parent died, including when the root has already gone. Only a member that left
/// the group (`setsid`) and is no longer linked by the table is not found.
let internal escalateObservedWith (ops: EscalationOps) (observe: Escalation -> unit) (root: OwnedPid) : Escalation =
    let ledger =
        { Sent = []
          Exited = []
          Recycled = [] }

    let rootTracked =
        { Pid = root.Pid
          Identity = Ok root.StartedAt }

    let tracked, ledger =
        match ops.ReadTable() with
        | Error _ -> [ rootTracked ], ledger
        | Ok rows ->
            let groupMembers () =
                groupIn ops root rows
                |> List.map (fun pid ->
                    { Pid = pid
                      Identity = ops.StartTimeOf pid })

            match stateIn ops rows rootTracked with
            // The root has left, but its group may still hold live members re-parented away.
            | MemberState.Gone -> groupMembers (), { ledger with Exited = [ root.Pid ] }
            | MemberState.Recycled -> [], { ledger with Recycled = [ root.Pid ] }
            | MemberState.Unproven _ -> [ rootTracked ], ledger
            | MemberState.Ours ->
                let descendants =
                    treeOf root.Pid rows
                    |> List.filter (fun r -> r.Pid <> root.Pid)
                    |> List.map (fun r ->
                        { Pid = r.Pid
                          Identity = ops.StartTimeOf r.Pid })

                let groupOnly =
                    groupMembers ()
                    |> List.filter (fun m -> m.Pid <> root.Pid && descendants |> List.forall (fun d -> d.Pid <> m.Pid))

                rootTracked :: descendants @ groupOnly, ledger

    // What is established so far, for `observe`: the members still running are pending.
    let progress (l: Ledger) (pending: Tracked list) =
        observe
            { Root = root.Pid
              Sent = List.rev l.Sent
              Exited = List.rev l.Exited
              Recycled = List.rev l.Recycled
              Survivors = pending |> List.map (fun m -> m.Pid, "not yet accounted for") }

    let final, ledger =
        if List.isEmpty tracked then
            { Ours = []
              Unproven = []
              Group = []
              Unreadable = None },
            ledger
        else
            let afterTerm, ledger = signalRound ops root progress (15, "SIGTERM") tracked ledger

            match pendingIn afterTerm with
            | [] -> afterTerm, ledger
            | left -> signalRound ops root progress (9, "SIGKILL") left ledger

    let refusals pid =
        ledger.Sent
        |> List.rev
        |> List.choose (fun (p, name, r) ->
            match r with
            | Error reason when p = pid -> Some $"%s{name} refused: %s{reason}"
            | _ -> None)

    let survivors =
        (final.Ours
         |> List.map (fun m ->
             m.Pid,
             String.concat "; " ("still running after SIGKILL" :: Option.toList final.Unreadable @ refusals m.Pid)))
        @ (final.Unproven |> List.map (fun (m, why) -> m.Pid, why))

    { Root = root.Pid
      Sent = List.rev ledger.Sent
      Exited = List.rev ledger.Exited
      Recycled = List.rev ledger.Recycled
      Survivors = survivors }

/// `escalateObservedWith`, observing nothing.
let internal escalateWith (ops: EscalationOps) (root: OwnedPid) : Escalation = escalateObservedWith ops ignore root

/// An escalation still under way, as a sentence fragment: what was sent, what is gone,
/// and the members not yet accounted for (`Survivors`, mid-flight).
let internal describeEscalationProgress (e: Escalation) : string =
    let pids (xs: int list) =
        xs |> List.map string |> String.concat ", "

    let sent =
        e.Sent |> List.map (fun (p, name, _) -> $"%s{name}→%d{p}") |> String.concat ", "

    $"sent [%s{sent}]; exited [%s{pids e.Exited}]; recycled, left alone [%s{pids e.Recycled}]; not yet accounted \
      for [%s{pids (List.map fst e.Survivors)}]"

/// Tear down a child's process tree WITHIN `budget` and SAY what happened — the whole
/// of the kill policy, with the actual `Process.Kill` injected.
///
/// `kill` is a parameter because the two arms that matter are the one where the OS
/// refuses us and the one where it never answers, and no test can conjure a process
/// that is unkillable — or slow to kill — reliably on every platform.
///
/// `pid` is passed as data as well as appearing inside `describe ()`: a tree we could
/// not account for is registered with `ProcessRegistry` so shutdown can name it, and
/// a pid buried in prose cannot be registered.
///
/// Instrumented at both ends. The begin line is what the original report's evidence was
/// missing: with only "the project timed out" retained, a run that stopped inside the
/// teardown is indistinguishable from one that stopped before reaching it, and the
/// blocked project cannot be named from the log after the fact.
///
/// `escalate` is what to do when the kill call does not return: `None` books the tree
/// as leaked, `Some` escalates against the recorded identity first (`escalateWith`). A
/// tree the escalation saw leave reports `Killed`; every member it left running, or
/// could not prove ours or gone, is booked as leaked by its own pid and the outcome
/// stays `KillTimedOut`. A kill that returns never escalates.
let internal killTreeEscalatingWith
    (budget: TimeSpan)
    (pid: int)
    (describe: unit -> string)
    (kill: unit -> unit)
    (escalate: (unit -> Escalation) option)
    : KillOutcome =
    let what = describe ()

    Logging.info "process" $"killing process tree for %s{what} (teardown budget %s{renderBudget budget})"

    let clock = Stopwatch.StartNew()
    let outcome = classifyKill (callKillWithin budget kill)
    let took = int clock.ElapsedMilliseconds

    // The returned value carries the outcome to the caller; these lines are so it
    // also reaches a human who is only reading stderr — and so the DURATION of the
    // teardown survives in the log whether or not the run produced a verdict.
    match outcome with
    | KillOutcome.Killed ->
        Logging.info "process" $"killed the process tree for %s{what} in %d{took}ms"
        outcome
    | KillOutcome.AlreadyExited ->
        Logging.info "process" $"process tree for %s{what} had already exited (%d{took}ms) — nothing to kill"
        outcome
    | KillOutcome.KillFailed reason ->
        Logging.error
            "process"
            $"FAILED to kill the process tree for %s{what} after %d{took}ms: %s{reason.GetType().Name}: \
              %s{reason.Message}. The child and any grandchildren it spawned are STILL RUNNING, and we are about to \
              stop tracking them — they may hold a lock, a port or a pipe. Kill them by hand."

        ProcessRegistry.reportLeak pid what $"the kill was refused (%s{reason.GetType().Name}: %s{reason.Message})"
        outcome
    | KillOutcome.KillTimedOut _ ->
        match escalate with
        | None ->
            Logging.error
                "process"
                $"TIMED OUT killing the process tree for %s{what}: the kill did not return within \
                  %s{renderBudget budget}. We are no longer waiting on it, so this run can still report a verdict, \
                  but we never established that the child or its grandchildren are dead — assume they are STILL RUNNING. \
                  They may hold a lock, a port or a pipe. Kill them by hand."

            ProcessRegistry.reportLeak pid what $"the kill did not return within %s{renderBudget budget}"
            outcome
        | Some escalateNow ->
            Logging.warn
                "process"
                $"TIMED OUT killing the process tree for %s{what}: the kill did not return within \
                  %s{renderBudget budget}. Escalating: SIGTERM, then SIGKILL, to every member still running and \
                  still ours (pid and start time)."

            // Noted in the scope, so a shutdown that lands before it finishes names the
            // tree and what was established (`ProcessRegistry.beginEscalation`).
            let e =
                use _ = ProcessRegistry.beginEscalation pid what
                escalateNow ()

            let pids (xs: int list) =
                xs |> List.map string |> String.concat ", "

            let sent =
                e.Sent |> List.map (fun (p, name, _) -> $"%s{name}→%d{p}") |> String.concat ", "

            if List.isEmpty e.Survivors then
                Logging.warn
                    "process"
                    $"ESCALATED the process tree for %s{what}: it is gone. Sent [%s{sent}]; exited [%s{pids e.Exited}]; \
                      recycled, left alone [%s{pids e.Recycled}]."

                KillOutcome.Killed
            else
                let named =
                    e.Survivors
                    |> List.map (fun (p, why) -> $"pid %d{p} (%s{why})")
                    |> String.concat "; "

                Logging.error
                    "process"
                    $"process tree for %s{what} SURVIVED escalation: %s{named}. Sent [%s{sent}]. These are STILL \
                      RUNNING and no longer watched — they may hold a lock, a port or a pipe. Kill them by hand."

                for p, why in e.Survivors do
                    ProcessRegistry.reportLeak
                        p
                        $"pid %d{p}, in the tree of %s{what}"
                        $"the kill did not return within %s{renderBudget budget}, and escalation left it: %s{why}"

                outcome

/// `killTreeEscalatingWith` with no escalation: a kill that does not return is booked as leaked.
let internal killTreeWith (budget: TimeSpan) (pid: int) (describe: unit -> string) (kill: unit -> unit) : KillOutcome =
    killTreeEscalatingWith budget pid describe kill None

/// What asking a timed-out tree to stop (a stop signal to every member) established
/// before it was killed. An orderly stop lets a child do what it only does on shutdown —
/// MSBuild flushes its binary log, a coverage collector restores the assemblies it
/// instrumented — which a SIGKILL throws away.
[<NoComparison>]
type internal TreeInterrupt =
    {
        /// The signal sent, by name (`SIGINT`, `SIGTERM`).
        Signal: string
        /// When the first signal was sent (UTC).
        At: DateTime
        /// Members the signal was delivered to.
        Signalled: int list
        /// Members it could not be sent to, and why.
        Refused: (int * string) list
        /// How long the tree was given to exit.
        Waited: TimeSpan
        /// Every signalled member was gone before the grace ran out.
        Exited: bool
    }

/// What tearing down a timed-out child's tree ESTABLISHED, as data a caller can put in
/// its report — the kill outcome alone says what the kill CALL did, not what is left.
[<NoComparison>]
type internal TreeTeardown =
    {
        RootPid: int
        /// The interrupt sent before the kill, when the caller asked for one and the
        /// tree could be read.
        Interrupt: TreeInterrupt option
        /// The root and its descendants read from the process table immediately BEFORE
        /// the kill. `Error` = the table could not be read, so the tree is unknown.
        Tree: Result<ProcessRow list, string>
        /// How long the kill call took (or was waited on, for `KillTimedOut`).
        KillTook: TimeSpan
        Kill: KillOutcome
        /// Members of `Tree` still alive once the settle window is spent. `Error` = we
        /// could not establish it either way — never to be read as "none".
        Survivors: Result<ProcessRow list, string>
    }

/// What a liveness probe established about a pid.
[<RequireQualifiedAccess>]
type internal Liveness =
    /// A process holds the pid, whether or not it is ours to signal.
    | Alive
    /// No process holds the pid.
    | Gone
    /// The probe could not answer, with why. Every caller leans this toward "still
    /// running": a false "it stopped" is the failure the probe exists to prevent.
    | Unknown of reason: string

/// Snapshot the tree, kill it, then poll each member's liveness until every one is
/// gone or `settleAttempts` polls have been spent (`pause` between them) — and name
/// whatever is left. A kill that RETURNED has only delivered signals; the poll is what
/// establishes that the processes are actually gone, and it stops the moment they are.
///
/// The tree must be read BEFORE the kill: afterwards a surviving descendant has been
/// re-parented to init and no walk from the root can find it.
///
/// A member still alive after the window is reported even if it is only a zombie its
/// parent has not reaped — a parent that is not reaping is itself a survivor, and a
/// false "nothing leaked" is the failure this exists to prevent. A pid recycled inside
/// the (sub-second) window would read as alive; that errs the same way.
///
/// `interrupt` runs between the snapshot and the kill, on the snapshot: a member that
/// exits on the interrupt has left descendants re-parented, and only the snapshot still
/// names them.
///
/// The table reader, the liveness probe, the pause, the interrupt and the kill are
/// injected so the throwing, blocking and survivor arms are all deterministic.
let internal accountTeardownWith
    (readTable: unit -> Result<ProcessRow list, string>)
    (isAlive: int -> Liveness)
    (settleAttempts: int)
    (pause: unit -> unit)
    (rootPid: int)
    (interrupt: ProcessRow list -> TreeInterrupt option)
    (kill: unit -> KillOutcome)
    : TreeTeardown =
    let tree = readTable () |> Result.map (treeOf rootPid)

    let interrupted =
        match tree with
        | Ok members when not (List.isEmpty members) -> interrupt members
        | _ -> None

    let clock = Stopwatch.StartNew()
    let outcome = kill ()
    let took = clock.Elapsed

    let rec stillAlive (members: ProcessRow list) (alive: ProcessRow list) =
        match members with
        | [] -> Ok(List.rev alive)
        | m :: rest ->
            match isAlive m.Pid with
            | Liveness.Alive -> stillAlive rest (m :: alive)
            | Liveness.Gone -> stillAlive rest alive
            | Liveness.Unknown reason -> Error $"could not tell whether pid %d{m.Pid} is still running (%s{reason})"

    let rec settle attempt (members: ProcessRow list) =
        match stillAlive members [] with
        | Error reason -> Error reason
        | Ok left when List.isEmpty left || attempt >= settleAttempts -> Ok left
        | Ok left ->
            pause ()
            settle (attempt + 1) left

    let survivors =
        match tree with
        | Error reason -> Error $"the process table could not be read before the kill (%s{reason})"
        | Ok members -> settle 1 members

    { RootPid = rootPid
      Interrupt = interrupted
      Tree = tree
      KillTook = took
      Kill = outcome
      Survivors = survivors }

/// `accountTeardownWith` with no interrupt: the tree is killed outright.
let internal accountTeardown
    (readTable: unit -> Result<ProcessRow list, string>)
    (isAlive: int -> Liveness)
    (settleAttempts: int)
    (pause: unit -> unit)
    (rootPid: int)
    (kill: unit -> KillOutcome)
    : TreeTeardown =
    accountTeardownWith readTable isAlive settleAttempts pause rootPid (fun _ -> None) kill

/// Send the stop signal (`signalName`, delivered by `signal`) to every member of
/// `members`, then poll the signalled ones until all are gone or `attempts` polls are
/// spent (`pause` between them). A liveness probe that cannot answer counts as still
/// running: the wait errs toward the kill that follows, never toward "it stopped".
let internal signalTree
    (signalName: string)
    (signal: int -> Result<unit, string>)
    (isAlive: int -> Liveness)
    (attempts: int)
    (pause: unit -> unit)
    (members: ProcessRow list)
    : TreeInterrupt =
    let at = DateTime.UtcNow
    let clock = Stopwatch.StartNew()
    let sent = members |> List.map (fun m -> m.Pid, signal m.Pid)

    let signalled =
        sent |> List.choose (fun (pid, r) -> if Result.isOk r then Some pid else None)

    let refused =
        sent
        |> List.choose (fun (pid, r) ->
            match r with
            | Error reason -> Some(pid, reason)
            | Ok() -> None)

    let running pid = isAlive pid <> Liveness.Gone

    let rec wait attempt =
        let left = signalled |> List.filter running

        if List.isEmpty left then
            true
        elif attempt >= attempts then
            false
        else
            pause ()
            wait (attempt + 1)

    let exited = not (List.isEmpty signalled) && wait 1

    { Signal = signalName
      At = at
      Signalled = signalled
      Refused = refused
      Waited = clock.Elapsed
      Exited = exited }

/// `signalTree` with SIGINT: the interrupt a build's teardown sends.
let internal interruptTree
    (signal: int -> Result<unit, string>)
    (isAlive: int -> Liveness)
    (attempts: int)
    (pause: unit -> unit)
    (members: ProcessRow list)
    : TreeInterrupt =
    signalTree "SIGINT" signal isAlive attempts pause members

/// The members of `alive` with no child among them: the deepest processes still running,
/// by the snapshot's parent links.
let internal frontierOf (alive: ProcessRow list) : ProcessRow list =
    let parents = alive |> List.map _.ParentPid |> Set.ofList
    alive |> List.filter (fun m -> not (parents.Contains m.Pid))

/// Stop `members` from the bottom up: send the stop signal (`signalName`, delivered by
/// `signal`) to the deepest members only, and leave each parent to exit on its own once
/// its children are gone. A parent signalled together with its child loses what it does
/// AFTER that child ends: a coverage controller restores the assemblies it instrumented
/// (`X.dll.orig` back over `X.dll`) only once its test host has exited, and a SIGTERM
/// that reaches it first ends it before the restore. Signalling the controller alone is
/// worse: its test host is orphaned and runs on.
///
/// A member whose children are all gone and that has still not exited `step` polls later
/// is signalled in turn (a test host whose own child — a browser driver — was the deepest
/// member). Polls until the whole tree is gone or `attempts` polls are spent (`pause`
/// between them). A liveness probe that cannot answer counts as still running, and so
/// does a member the signal could not be sent to: the wait errs toward the kill that
/// follows, never toward "it stopped". `Exited` = every member is gone.
let internal stopDeepestFirst
    (signalName: string)
    (signal: int -> Result<unit, string>)
    (isAlive: int -> Liveness)
    (attempts: int)
    (step: int)
    (pause: unit -> unit)
    (members: ProcessRow list)
    : TreeInterrupt =
    let at = DateTime.UtcNow
    let clock = Stopwatch.StartNew()
    let running (m: ProcessRow) = isAlive m.Pid <> Liveness.Gone

    // `deepestSince`: the poll each member was first seen on the frontier. `sent`: every
    // signal sent, newest first.
    let rec poll attempt (deepestSince: Map<int, int>) (sent: (int * Result<unit, string>) list) =
        let alive = members |> List.filter running

        if List.isEmpty alive then
            true, sent
        else
            let frontier = frontierOf alive

            let deepestSince =
                frontier
                |> List.fold
                    (fun (since: Map<int, int>) m ->
                        if since.ContainsKey m.Pid then
                            since
                        else
                            since.Add(m.Pid, attempt))
                    deepestSince

            // The first frontier is the tree's own leaves, signalled at once; a member
            // that reached the frontier later gets `step` polls to exit on its own.
            let due =
                frontier
                |> List.filter (fun m ->
                    not (sent |> List.exists (fun (pid, _) -> pid = m.Pid))
                    && (deepestSince[m.Pid] = 1 || attempt - deepestSince[m.Pid] >= step))

            let sent = due |> List.fold (fun acc m -> (m.Pid, signal m.Pid) :: acc) sent

            if attempt >= attempts then
                false, sent
            else
                pause ()
                poll (attempt + 1) deepestSince sent

    let exited, sent =
        if List.isEmpty members then
            false, []
        else
            poll 1 Map.empty []

    let sent = List.rev sent

    { Signal = signalName
      At = at
      Signalled = sent |> List.choose (fun (pid, r) -> if Result.isOk r then Some pid else None)
      Refused =
        sent
        |> List.choose (fun (pid, r) ->
            match r with
            | Error reason -> Some(pid, reason)
            | Ok() -> None)
      Waited = clock.Elapsed
      Exited = exited && not (List.isEmpty sent) }

[<RequireQualifiedAccess>]
module private Libc =
    [<System.Runtime.InteropServices.DllImport("libc", SetLastError = true)>]
    extern int kill(int pid, int signal)

    [<System.Runtime.InteropServices.DllImport("libc", SetLastError = true)>]
    extern int sigaction(int signum, nativeint act, nativeint oldact)

    [<System.Runtime.InteropServices.DllImport("libc", SetLastError = true)>]
    extern nativeint signal(int signum, nativeint handler)

/// What a `kill(pid, 0)` result establishes, with the call and `errno` injected so every
/// row is testable without a process: 0 = it exists; ESRCH = no such process; EPERM = it
/// exists but is not ours to signal (alive); any other failure is unknown.
///
/// A pid that is not positive is never probed: `kill` reads 0 as this process group and
/// -1 as every process it may signal, so its answer is about no one recorded process.
let internal livenessFrom (probe: int -> int) (lastError: unit -> int) (pid: int) : Liveness =
    if pid <= 0 then
        Liveness.Unknown $"pid %d{pid} names no single process"
    elif probe pid = 0 then
        Liveness.Alive
    else
        match lastError () with
        | 3 -> Liveness.Gone // ESRCH
        | 1 -> Liveness.Alive // EPERM
        | errno -> Liveness.Unknown $"kill(%d{pid}, 0) failed with errno %d{errno}"

/// THE process-alive probe (AUTOMATION-1456): every question fshw asks about whether a
/// pid it recorded is still running goes through here, and each caller reads `Unknown` by
/// a policy stated next to it (`RepositoryHost.isLive`, `RunClaim.isRunning`,
/// `Program.daemonAlive`). Before, the repository host and the run claims asked
/// `Process.GetProcessById`, which found a process for pid -1 on macOS and threw on
/// Linux, and each read an undecidable answer its own way without saying so.
///
/// `kill(pid, 0)`: signal 0 delivers nothing and only checks the pid. A zombie (exited,
/// not yet reaped) still holds its pid and reads `Alive` until its parent reaps it.
///
/// Not `ps -p <pid>`: on macOS its EXIT CODE is 1 for a live pid it is not entitled to
/// inspect, which would read a survivor as dead. Called directly, not via `kill -0`,
/// so the settle poll spawns nothing on a box that is already overloaded.
let internal isProcessAlive (pid: int) : Liveness =
    try
        livenessFrom (fun p -> Libc.kill (p, 0)) System.Runtime.InteropServices.Marshal.GetLastPInvokeError pid
    with ex ->
        Liveness.Unknown $"kill(2) is unavailable: %s{ex.GetType().Name}: %s{ex.Message}"

/// `kill(pid, SIGINT)`: the signal a terminal's Ctrl+C sends, which MSBuild answers by
/// cancelling the build and shutting its loggers down in order.
let internal sendInterrupt (pid: int) : Result<unit, string> =
    try
        if Libc.kill (pid, 2) = 0 then
            Ok()
        else
            Error
                $"kill(%d{pid}, SIGINT) failed with errno %d{System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}"
    with ex ->
        Error $"kill(2) is unavailable: %s{ex.GetType().Name}: %s{ex.Message}"

/// `kill(pid, SIGTERM)`: the polite request to terminate that service managers send, and
/// the one the .NET runtime answers by running its process-exit handlers before it exits.
let internal sendTerminate (pid: int) : Result<unit, string> =
    try
        if Libc.kill (pid, 15) = 0 then
            Ok()
        else
            Error
                $"kill(%d{pid}, SIGTERM) failed with errno %d{System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}"
    with ex ->
        Error $"kill(2) is unavailable: %s{ex.GetType().Name}: %s{ex.Message}"

/// `SIG_IGN`, the ignored disposition (1 on macOS and Linux alike).
let private sigIgn = 1n

/// Whether a SIGINT handler read from `sigaction` is the ignored disposition.
let internal isIgnoredDisposition (handler: nativeint) = handler = sigIgn

/// Room for a `struct sigaction` on macOS (16 bytes) and Linux (152 on glibc). Both put
/// the handler first, and it is the only field read.
[<Literal>]
let private SigactionBytes = 256

/// This process's SIGINT handler, from `sigaction(SIGINT, NULL, &old)`.
let private interruptHandler () : Result<nativeint, string> =
    let buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal SigactionBytes

    try
        try
            for offset in 0 .. SigactionBytes - 1 do
                System.Runtime.InteropServices.Marshal.WriteByte(buffer, offset, 0uy)

            if Libc.sigaction (2, 0n, buffer) = 0 then
                Ok(System.Runtime.InteropServices.Marshal.ReadIntPtr buffer)
            else
                Error
                    $"sigaction(SIGINT) failed with errno %d{System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}"
        with ex ->
            Error $"sigaction(2) is unavailable: %s{ex.GetType().Name}: %s{ex.Message}"
    finally
        System.Runtime.InteropServices.Marshal.FreeHGlobal buffer

/// `signal(SIGINT, SIG_DFL)`.
let private defaultInterrupt () : Result<unit, string> =
    try
        if Libc.signal (2, 0n) = -1n then
            Error
                $"signal(SIGINT, SIG_DFL) failed with errno %d{System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}"
        else
            Ok()
    with ex ->
        Error $"signal(3) is unavailable: %s{ex.GetType().Name}: %s{ex.Message}"

/// Whether this process has SIGINT ignored. Every child it starts inherits that: an
/// ignored disposition survives fork and exec, and `Process.Start` keeps it.
let internal interruptIgnored () : Result<bool, string> =
    interruptHandler () |> Result.map isIgnoredDisposition

/// `restoreInterruptDefault` with the read and the reset injected. `Ok true` = SIGINT was
/// ignored and is now at its default; `Ok false` = it was not ignored and is untouched.
let internal restoreInterruptWith
    (read: unit -> Result<nativeint, string>)
    (reset: unit -> Result<unit, string>)
    : Result<bool, string> =
    match read () with
    | Ok handler when isIgnoredDisposition handler -> reset () |> Result.map (fun () -> true)
    | Ok _ -> Ok false
    | Error reason -> Error reason

/// Put SIGINT back to its default disposition if this process has it ignored, so the
/// children it starts can be interrupted. A shell starts its background jobs with SIGINT
/// ignored, and the detached launch backgrounds the daemon, so without this no build a
/// daemon runs would answer the overrun interrupt (`interruptTree`).
///
/// Called before the runtime sets up its own signal handling — first thing in a
/// process — the runtime then installs its SIGINT handler as it does for a process
/// started from a terminal. Called after, the process itself is stopped by a SIGINT
/// rather than ignoring it. A handled SIGINT is left alone.
let restoreInterruptDefault () : Result<bool, string> =
    restoreInterruptWith interruptHandler defaultInterrupt

/// The pause between polls while an interrupted tree shuts down.
let internal InterruptPoll = TimeSpan.FromMilliseconds 100.0

/// How many `InterruptPoll`s fit in `grace` (at least one).
let internal interruptAttempts (grace: TimeSpan) =
    max 1 (int (Math.Ceiling(grace.TotalMilliseconds / InterruptPoll.TotalMilliseconds)))

let internal interruptPause () = Thread.Sleep InterruptPoll

/// The signal an accounted teardown sends before its kill, asking the tree to stop.
[<RequireQualifiedAccess>]
type internal StopSignal =
    /// SIGINT — Ctrl+C. MSBuild cancels the build and flushes its loggers.
    | Interrupt
    /// SIGTERM.
    | Terminate

    member this.Name =
        match this with
        | Interrupt -> "SIGINT"
        | Terminate -> "SIGTERM"

    member this.Send: int -> Result<unit, string> =
        match this with
        | Interrupt -> sendInterrupt
        | Terminate -> sendTerminate

/// Which members of a timed-out tree the stop signal is sent to.
[<RequireQualifiedAccess>]
type internal StopOrder =
    /// Every member at once (`signalTree`): a build, whose MSBuild nodes each cancel and
    /// flush on their own.
    | WholeTree
    /// The deepest members first, each parent left to exit on its own
    /// (`stopDeepestFirst`): a test host, whose coverage controller restores what it
    /// instrumented only after the host below it has gone.
    | DeepestFirst

/// How an accounted teardown asks a timed-out tree to stop before it kills it.
[<NoComparison>]
type internal TreeStop =
    {
        Signal: StopSignal
        Order: StopOrder
        /// How long the tree gets to exit before the kill.
        Grace: TimeSpan
    }

/// How long a member of a deepest-first stop whose children are gone gets to exit on its
/// own before it is signalled too. A coverage controller restores and exits in well
/// under a second once its test host is gone; this is the bound on one that does not.
let internal DeepestFirstStep = TimeSpan.FromSeconds 5.0

/// The stop step of an accounted teardown: none without a stop; with one, signal the
/// snapshotted tree in the stop's order and wait up to its grace for it to exit.
let internal stopWith (stop: TreeStop option) : ProcessRow list -> TreeInterrupt option =
    match stop with
    | Some s ->
        let grace, step = TeardownPatience.stop s.Grace DeepestFirstStep
        let attempts = interruptAttempts grace

        match s.Order with
        | StopOrder.WholeTree ->
            fun members -> Some(signalTree s.Signal.Name s.Signal.Send isProcessAlive attempts interruptPause members)
        | StopOrder.DeepestFirst ->
            fun members ->
                Some(
                    stopDeepestFirst
                        s.Signal.Name
                        s.Signal.Send
                        isProcessAlive
                        attempts
                        (interruptAttempts step)
                        interruptPause
                        members
                )
    | None -> fun _ -> None

/// The interrupt step of a build's accounted teardown: SIGINT to the whole tree.
let internal interruptWith (grace: TimeSpan option) : ProcessRow list -> TreeInterrupt option =
    stopWith (
        grace
        |> Option.map (fun g ->
            { Signal = StopSignal.Interrupt
              Order = StopOrder.WholeTree
              Grace = g })
    )

let mutable private directSpawns = 0L
let mutable private helperSpawns = 0L

/// Children started so far by this process: `(direct, throughHelper)`. `direct` counts
/// every fork this process made itself; `throughHelper` counts children a spawn helper
/// started for it. Cumulative, so a reader takes differences between two readings.
let spawnCounts () : int64 * int64 =
    Interlocked.Read &directSpawns, Interlocked.Read &helperSpawns

/// Count a child and log one `spawn via=… cmd=… pid=…` line for it, so forks can be
/// counted from the log.
let private recordSpawn (throughHelper: bool) (command: string) (pid: int) =
    let via =
        if throughHelper then
            Interlocked.Increment &helperSpawns |> ignore
            "helper"
        else
            Interlocked.Increment &directSpawns |> ignore
            "direct"

    Logging.info "process" $"spawn via=%s{via} cmd=%s{IO.Path.GetFileName command} pid=%d{pid}"

/// Read the process table with `ps`, bounded by `budget`. Spawned directly rather than
/// through `runProcess`: this runs INSIDE a teardown — possibly one the process registry
/// is performing at shutdown, when it refuses new admissions.
///
/// A teardown reads with `TeardownBudget`, the bound the kill it brackets already has.
/// `ps` answers in milliseconds, so a read that misses 10 s means a box too loaded to
/// report the tree at all; a shorter budget turned a merely slow read into "tree unknown".
let internal readProcessTableWithin (budget: TimeSpan) : Result<ProcessRow list, string> =
    try
        let psi =
            ProcessStartInfo(
                "ps",
                processTableArgs,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            )

        // try/finally rather than `use`: `use` guards Dispose with a null check that a
        // started `ps`, whose output is redirected, can never take.
        let ps = Process.Start psi

        try
            recordSpawn false "ps" ps.Id
            let text = ps.StandardOutput.ReadToEndAsync()

            if ps.WaitForExit(int budget.TotalMilliseconds) && text.Wait budget then
                if ps.ExitCode = 0 then
                    Ok(parseProcessTable text.Result)
                else
                    Error $"`ps` exited %d{ps.ExitCode}"
            else
                (try
                    ps.Kill true
                 with _ ->
                     ())

                Error $"`ps` did not answer within %s{renderBudget budget}"
        finally
            ps.Dispose()
    with ex ->
        Error $"`ps` could not run: %s{ex.GetType().Name}: %s{ex.Message}"

/// Settle window after a tree kill: up to `SettleAttempts` liveness polls, `SettlePause`
/// apart, ending early the moment the tree is gone. A SIGKILLed process is gone in
/// milliseconds; one still alive after ~2s is not dying.
let internal SettleAttempts = 40
let internal SettlePause = TimeSpan.FromMilliseconds 50.0

/// The pause between settle polls in production. A named function, not a lambda at the
/// call site: that lambda ran only when a SIGKILLed tree member still answered the
/// first liveness poll (a zombie its parent had not yet reaped), so whether it ever
/// executed was a race — and so was its coverage. Here it is testable directly.
let internal settlePause () = Thread.Sleep SettlePause

/// `kill(pid, signum)`: deliver one signal to one pid.
let internal signalPid (pid: int) (signum: int) : Result<unit, string> =
    try
        if Libc.kill (pid, signum) = 0 then
            Ok()
        else
            Error
                $"kill(%d{pid}, %d{signum}) failed with errno %d{System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}"
    with ex ->
        Error $"kill(2) is unavailable: %s{ex.GetType().Name}: %s{ex.Message}"

/// `kill(-pgid, signum)`: deliver one signal to every member of a process group, in one
/// call the kernel performs. Never for a pgid of 0 or 1: `kill` reads those as "this
/// group" and "every process".
let internal signalGroup (pgid: int) (signum: int) : Result<unit, string> =
    if pgid <= 1 then
        Error $"pgid %d{pgid} names no process group"
    else
        signalPid -pgid signum

/// When the OS started the process that holds `pid` now (UTC). With the pid, this is the
/// identity escalation re-checks before every signal (`OwnedPid`).
let internal processStartTime (pid: int) : Result<DateTime, string> =
    try
        use p = Process.GetProcessById pid
        Ok(p.StartTime.ToUniversalTime())
    with ex ->
        Error $"%s{ex.GetType().Name}: %s{ex.Message}"

/// Record `pid` with its start time, while it is certainly ours: just after we started it.
let internal recordOwnedPid (pid: int) : Result<OwnedPid, string> =
    processStartTime pid
    |> Result.map (fun startedAt -> { Pid = pid; StartedAt = startedAt })

/// The kernel's process table as escalation's rows.
let private inProcessEscalationTable () : Result<ProcessRow list, string> =
    InProcessProcessTable.read ()
    |> Result.map (
        List.map (fun row ->
            { Pid = row.Pid
              ParentPid = row.ParentPid
              Zombie = row.Zombie
              Command = row.Command
              ProcessGroup = row.ProcessGroup })
    )

/// The table escalation reads: in process first, because a kill that hangs is exactly
/// when the box is too loaded for a `ps` we start to answer, and a table nobody can read
/// leaves the whole tree LEAKED. `ps` remains for a platform with no in-process reader.
let internal readEscalationTable
    (inProcess: unit -> Result<ProcessRow list, string>)
    (ps: unit -> Result<ProcessRow list, string>)
    : Result<ProcessRow list, string> =
    match inProcess () with
    | Ok rows -> Ok rows
    | Error _ -> ps ()

/// The real OS behind `escalateWith`.
let internal liveEscalationOps: EscalationOps =
    { ReadTable =
        fun () ->
            readEscalationTable inProcessEscalationTable (fun () ->
                readProcessTableWithin ProcessRegistry.EscalationTableBudget)
      StartTimeOf = processStartTime
      Signal = signalPid
      SignalGroup = signalGroup
      Pause = fun () -> Thread.Sleep ProcessRegistry.EscalationPause
      Attempts = ProcessRegistry.EscalationAttempts }

/// The escalation for a child recorded at launch against `ops`, or `None` when its
/// identity could not be recorded: without it, no signal could be proven to reach OUR
/// process.
let internal escalationWith (ops: EscalationOps) (owned: Result<OwnedPid, string>) : (unit -> Escalation) option =
    match owned with
    | Ok root ->
        // Progress goes to the current scope, for a shutdown that lands mid-escalation.
        let observe e =
            ProcessRegistry.reportEscalationProgress root.Pid (describeEscalationProgress e)

        Some(fun () -> escalateObservedWith ops observe root)
    | Error _ -> None

/// `escalationWith` the real OS.
let internal escalationFor (owned: Result<OwnedPid, string>) : (unit -> Escalation) option =
    escalationWith liveEscalationOps owned

/// What the registry runs when a shutdown's kill of this child does not return
/// (`ProcessRegistry.IOwnedChild.Escalate`), against `ops`: the escalation's survivors.
/// `None` without a recorded identity, exactly as for `escalationWith`.
let internal shutdownEscalationWith
    (ops: EscalationOps)
    (owned: Result<OwnedPid, string>)
    : (unit -> (int * string) list) option =
    escalationWith ops owned
    |> Option.map (fun escalate -> fun () -> (escalate ()).Survivors)

/// `shutdownEscalationWith` the real OS.
let internal shutdownEscalationFor (owned: Result<OwnedPid, string>) : (unit -> (int * string) list) option =
    shutdownEscalationWith liveEscalationOps owned

/// Classify the bounded post-exit drain. The capture is the child's COMPLETE output
/// only if the wait returned inside the window AND both pumps ended at EOF; anything
/// else is a capture we cannot vouch for.
///
/// The EOF flags are THUNKS because they are backed by `Task.Result`, which blocks
/// on a pump that is still running: they may only be forced once `waitReturned`
/// proves both pumps are done. `&&` short-circuits, so the types enforce the order.
let internal classifyDrain
    (waitReturned: bool)
    (stdoutReachedEof: unit -> bool)
    (stderrReachedEof: unit -> bool)
    (captured: string)
    (window: TimeSpan)
    : ProcessOutput =
    if waitReturned && stdoutReachedEof () && stderrReachedEof () then
        ProcessOutput.Drained captured
    else
        ProcessOutput.DrainTimedOut(captured, window)

/// True when the command IS `dotnet` (matching `dotnet`, `dotnet.exe`, or paths
/// ending in either).
let isDotnetCommand (command: string) =
    let basename = System.IO.Path.GetFileName(command)
    basename = "dotnet" || basename = "dotnet.exe"

/// What ends a word on a shell command line: whitespace, quotes, and the operators that
/// separate one command from the next.
let private commandLineSeparators =
    [| ' '; '\t'; '\r'; '\n'; '"'; '\''; '`'; ';'; '&'; '|'; '('; ')'; '<'; '>' |]

/// True when the command line names `dotnet`: the command itself, or any word of its
/// arguments — so `sh -c "dotnet build 2> log"` and `env X=1 dotnet build` count, and
/// `sh -c "make all"` does not. A wrapper that reaches dotnet only through a script it
/// runs is not detected; such a script sets what its own `dotnet` needs.
let invokesDotnet (command: string) (args: string) =
    isDotnetCommand command
    || args.Split(commandLineSeparators, StringSplitOptions.RemoveEmptyEntries)
       |> Array.exists isDotnetCommand

/// Env keys that are only meaningful to the parent's in-process hosts (the .NET
/// host, the in-process MSBuild ProjInfo stood up) and poison spawned children if
/// inherited. Stripped unconditionally on every spawn: they're a no-op for
/// non-dotnet children, and a spawned `dotnet` re-resolves the correct values from
/// its own argv[0] / SDK. Caller-supplied overrides still win — the strip runs
/// before the env overlay.
///
/// Arch-specific DOTNET_ROOT_* — the .NET host writes these into its parent's env
/// from argv[0]'s dir so child apphosts inherit the same runtime. On Nix-wrapped
/// SDKs (and similar shims) that dir lacks shared/Microsoft.NETCore.App, so a child
/// dotnet trusts the value and fails to find the runtime.
///
/// Ionide.ProjInfo MSBuild discovery (MSBUILD_EXE_PATH / MSBuildExtensionsPath /
/// MSBuildSDKsPath) — `Init.init` writes these into the daemon's OWN process
/// environment for in-process design-time evaluation, pinning MSBuild at the SDK
/// band ProjInfo selected at startup. Inherited by a spawned `dotnet build`, they
/// force the child's MSBuild to that band even when the muxer resolves a different
/// (or, on a multi-SDK box, incomplete) one — restore-graph generation then fails
/// with exit 1 and ZERO diagnostics ("Build FAILED / 0 Error(s)") while a
/// plain-shell build of the same tree is clean. See docs/leaked-msbuild-env-bug.md.
let private sanitizedChildEnvKeys =
    [
      // arch-specific DOTNET_ROOT_*
      "DOTNET_ROOT_ARM64"
      "DOTNET_ROOT_X64"
      "DOTNET_ROOT_X86"
      // Ionide.ProjInfo MSBuild discovery
      "MSBUILD_EXE_PATH"
      "MSBuildExtensionsPath"
      "MSBuildSDKsPath" ]

/// The prefix of the trace recorder's variables (TestPrune.Trace: where a traced process
/// writes its dump, which scope a child records into). A child inherits none of them: a
/// process fshw runs inside a traced test (a test run, a build) is not part of that test's
/// trace, and one that wrote a dump into the parent's directory would pose as it. A traced
/// launch passes its own explicitly, which the overlay keeps.
[<Literal>]
let TraceRecorderEnvPrefix = "TESTPRUNE_TRACE_"

/// The environment a child fshw starts inherits, before its own overlay: its session's when a
/// repository host spawns for a client (`SessionScope.SessionEnvironment`), else this process's,
/// without what no child inherits (`sanitizedChildEnvKeys`, the trace recorder's variables).
/// The ONE source for both the spawn (`makeChildProcessStartInfo`) and the test-evidence key
/// (`TestEvidenceKey.childKeyedEnvironment`): a key read from anywhere else describes a
/// process that never ran (AUTOMATION-1749).
let inheritedEnvironment () : (string * string) list =
    let source =
        match SessionScope.SessionEnvironment.current () with
        | Some session -> SessionScope.SessionEnvironment.variables session |> Map.toList
        | None ->
            [ for entry in Environment.GetEnvironmentVariables() |> Seq.cast<Collections.DictionaryEntry> ->
                  string entry.Key, string entry.Value ]

    source
    |> List.filter (fun (key, _) ->
        not (List.contains key sanitizedChildEnvKeys)
        && not (key.StartsWith(TraceRecorderEnvPrefix, StringComparison.Ordinal)))


/// Merge `MSBUILDDISABLENODEREUSE=1` into the env of a child whose command line
/// invokes `dotnet` (`invokesDotnet`), unless the caller already set the key. A shell
/// wrapper that runs `dotnet` gets it, so its descendant `dotnet` inherits it; a
/// wrapper that never names `dotnet` is left alone. See docs/msbuild-node-reuse-bug.md.
let mergeDotnetEnv (command: string) (args: string) (env: (string * string) list) : (string * string) list =
    if
        invokesDotnet command args
        && not (env |> List.exists (fun (k, _) -> k = "MSBUILDDISABLENODEREUSE"))
    then
        ("MSBUILDDISABLENODEREUSE", "1") :: env
    else
        env

// ---------------------------------------------------------------------------
// The child's argument string.
//
// `ProcessStartInfo.Arguments` is ONE string the runtime word-splits: double quotes
// group, a backslash escapes only a following quote (2n backslashes + `"` is n
// backslashes then a quote boundary; 2n+1 is n backslashes and a literal quote),
// everything else is literal. A value containing whitespace — a backticked
// sentence-style test module name, say — MUST be quoted by that rule or it lands on
// the child as several arguments. `quoteArg` is the writer and `splitArgs` the
// reader for that one rule; every builder of a runner arg string uses `quoteArg`.
// ---------------------------------------------------------------------------

/// Quote ONE argument for `ProcessStartInfo.Arguments`. An argument with no
/// whitespace and no double quote is returned byte-for-byte unchanged; anything else
/// (the empty string included) is wrapped in double quotes with embedded quotes and
/// the backslashes that precede them escaped so `splitArgs` yields it back verbatim.
let quoteArg (arg: string) : string =
    let needsQuotes =
        arg.Length = 0 || arg |> Seq.exists (fun c -> Char.IsWhiteSpace c || c = '"')

    if not needsQuotes then
        arg
    else
        let sb = StringBuilder()
        sb.Append('"') |> ignore
        let mutable index = 0

        while index < arg.Length do
            let start = index

            while index < arg.Length && arg[index] = '\\' do
                index <- index + 1

            let slashCount = index - start

            if index = arg.Length then
                // Trailing backslashes precede the closing quote: double them so
                // they stay literal instead of escaping it.
                sb.Append('\\', slashCount * 2) |> ignore
            elif arg[index] = '"' then
                sb.Append('\\', slashCount * 2 + 1).Append('"') |> ignore
                index <- index + 1
            else
                sb.Append('\\', slashCount).Append(arg[index]) |> ignore
                index <- index + 1

        sb.Append('"').ToString()

/// Split a `ProcessStartInfo.Arguments` string into the tokens the child receives —
/// the inverse of `quoteArg`. Single quotes are ordinary characters. An unfinished
/// quote is not a partial command line, so the split fails closed (`None`).
let splitArgs (args: string) : string[] option =
    if String.IsNullOrWhiteSpace args then
        Some [||]
    else
        let tokens = ResizeArray<string>()
        let token = StringBuilder()
        let mutable tokenStarted = false
        let mutable inQuotes = false
        let mutable index = 0

        let flush () =
            if tokenStarted then
                tokens.Add(token.ToString())
                token.Clear() |> ignore
                tokenStarted <- false

        while index < args.Length do
            match args[index] with
            | '\\' ->
                let start = index

                while index < args.Length && args[index] = '\\' do
                    index <- index + 1

                let slashCount = index - start

                if index < args.Length && args[index] = '"' then
                    token.Append('\\', slashCount / 2) |> ignore
                    tokenStarted <- true

                    if slashCount % 2 = 0 then
                        inQuotes <- not inQuotes
                    else
                        token.Append('"') |> ignore

                    index <- index + 1
                else
                    token.Append('\\', slashCount) |> ignore
                    tokenStarted <- true
            | '"' ->
                tokenStarted <- true
                inQuotes <- not inQuotes
                index <- index + 1
            | character when Char.IsWhiteSpace character && not inQuotes ->
                flush ()
                index <- index + 1
            | character ->
                token.Append(character) |> ignore
                tokenStarted <- true
                index <- index + 1

        if inQuotes then
            None
        else
            flush ()
            Some(tokens.ToArray())

/// True when `path` is a file this user may execute.
/// Whether an existing file may be run: on Windows any file (it has no execute bit),
/// elsewhere one with an execute bit set. Decided once for the platform.
let private runnable: string -> bool =
    if OperatingSystem.IsWindows() then
        fun _ -> true
    else
        let execute =
            IO.UnixFileMode.UserExecute
            ||| IO.UnixFileMode.GroupExecute
            ||| IO.UnixFileMode.OtherExecute

        fun path -> IO.File.GetUnixFileMode path &&& execute <> IO.UnixFileMode.None

let private isExecutableFile (path: string) = IO.File.Exists path && runnable path

/// The executable a bare `command` names on `path` (a PATH value): the first
/// directory holding an executable file of that name. `None` when `command` is bare and
/// nothing on `path` matches; a command that names a location is its own answer.
let tryResolveOnPath (path: string) (command: string) : string option =
    if IO.Path.GetFileName command <> command then
        Some command
    else
        path.Split(IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun dir -> IO.Path.Combine(dir, command))
        |> Array.tryFind isExecutableFile

/// `tryResolveOnPath`, leaving an unresolved command as it was.
let resolveOnPath (path: string) (command: string) : string =
    tryResolveOnPath path command |> Option.defaultValue command

/// The command a child is started with. Inside a session of a repository host, a bare
/// command is looked up on the SESSION's PATH: the runtime would look it up on this
/// process's own, which belongs to whichever worktree launched the host, and a
/// worktree's wrappers (its toolchain-bin, say) would silently be another's.
let private sessionCommand (command: string) : string =
    match SessionScope.SessionEnvironment.current () with
    | None -> command
    | Some session ->
        let path =
            SessionScope.SessionEnvironment.variables session
            |> Map.tryFind "PATH"
            |> Option.defaultValue ""

        match tryResolveOnPath path command with
        | Some resolved -> resolved
        | None ->
            raise (
                System.ComponentModel.Win32Exception(2, $"%s{command}: not found on this worktree's PATH (%s{path})")
            )

/// A `dotnet` muxer path at its real location: every symlink resolved, so
/// dirname(path) is the install directory holding `sdk/` and `shared/`. Readers of
/// DOTNET_HOST_PATH derive the install from that dirname — a child muxer its runtime,
/// in-process FCS the SDK a script is resolved against — and a PATH entry that is a
/// symlink (a Nix wrapper's `bin/`, mise, Homebrew) has neither beside it. A path that
/// is missing or is no symlink is returned unchanged.
let installedDotnet (path: string) : string =
    try
        match System.IO.File.ResolveLinkTarget(path, returnFinalTarget = true) with
        | null -> path
        | resolved -> resolved.FullName
    with _ ->
        path

/// The perl program a child runs first: join its own process group, then become the real
/// command by `exec`, keeping its pid and start time. .NET offers no way to place a child
/// in its own group, and `setsid(1)` does not exist on macOS, while `perl` does on every
/// host fshw runs on. The first argument is the file to run and the rest its argv, so the
/// child's argv[0] is the name the caller gave it, as with a direct start. `die` only runs
/// if `exec` could not.
[<Literal>]
let internal GroupLeaderProgram =
    "setpgrp(0,0);$p=shift;exec{$p}@ARGV;die qq($p: $!)"

/// The absolute path of the file `command` would start, or `None` when nothing startable is
/// there. `perl` always starts, so a command it could not `exec` would surface as a child
/// that exited, not as the `Win32Exception` a spawn failure raises: such a command is not
/// wrapped, and `Process.Start` refuses it as before.
let internal startableCommand (command: string) : string option =
    let path =
        Environment.GetEnvironmentVariable "PATH"
        |> Option.ofObj
        |> Option.defaultValue ""

    tryResolveOnPath path command
    |> Option.filter isExecutableFile
    |> Option.map IO.Path.GetFullPath

/// `psi`, made to start as the leader of its own process group (for the spawns that are
/// accounted, `runProcessCore`), so an escalation can
/// signal every member of its tree with `kill(-pgid, ...)` even once the root has gone or
/// re-parented them. Left alone with no `perl`, for a command that cannot be started (escalation then falls back to the pid
/// sweep), and when the caller holds a terminal: a child in its own group would no longer
/// get the terminal's Ctrl+C, and a background group reading the terminal stops.
let internal ownProcessGroupWith
    (perl: string option)
    (interactive: bool)
    (resolve: string -> string option)
    (psi: ProcessStartInfo)
    : ProcessStartInfo =
    match perl, resolve psi.FileName with
    | Some interpreter, Some resolved when not interactive ->
        let quote (text: string) =
            text.Replace("\\", "\\\\").Replace("\"", "\\\"")

        psi.Arguments <-
            $"-e \"%s{GroupLeaderProgram}\" -- \"%s{quote resolved}\" \"%s{quote psi.FileName}\" %s{psi.Arguments}"

        psi.FileName <- interpreter
        psi
    | _ -> psi

let private groupLeaderInterpreter =
    lazy
        (if System.IO.File.Exists "/usr/bin/perl" then
             Some "/usr/bin/perl"
         else
             Logging.warn
                 "process"
                 "no /usr/bin/perl: children stay in this process's group, so a kill escalation can only reach the \
                  members the process table still links to the root."

             None)

/// `ownProcessGroupWith` for this host.
let internal ownProcessGroup (psi: ProcessStartInfo) : ProcessStartInfo =
    ownProcessGroupWith groupLeaderInterpreter.Value (not Console.IsInputRedirected) startableCommand psi

/// Build the `ProcessStartInfo` for a spawned child: redirected stdio, the
/// working directory, the sanitized+overlaid environment, and the realpath'd
/// `DOTNET_HOST_PATH`. Shared by every spawn path (`runProcessWithTimeout` and
/// `runProcessWithLaunchWatchdog`) so the child-env contract lives in ONE place.
let private makeChildProcessStartInfo
    (command: string)
    (args: string)
    (workDir: string)
    (env: (string * string) list)
    : ProcessStartInfo =
    let psi = ProcessStartInfo(sessionCommand command, args)
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.UseShellExecute <- false
    psi.WorkingDirectory <- workDir

    // A session of a repository host spawns from ITS client's environment, not from the host
    // process's, which belongs to whichever worktree launched the host. Stripped before the
    // overlay, so a caller-supplied entry in `env` survives.
    psi.Environment.Clear()

    for (key, value) in inheritedEnvironment () do
        psi.Environment[key] <- value

    for (key, value) in mergeDotnetEnv command args env do
        psi.Environment[key] <- value

    // Realpath DOTNET_HOST_PATH (`installedDotnet`). A no-op on normal installs. On
    // Nix-wrapped SDKs the wrapper bin/ has no shared/ sibling but the unwrapped target
    // does — without this, child apphosts die with "apphost_version not found" because
    // the muxer reads DOTNET_HOST_PATH literally.
    //
    // Applied AFTER the explicit env overlay so callers passing DOTNET_HOST_PATH
    // explicitly also get the symlink resolved — which lets tests exercise the
    // contract via explicit env rather than mutating process env, which would race
    // other tests' subprocess spawns.
    match psi.Environment.TryGetValue "DOTNET_HOST_PATH" with
    | true, hostPath when not (String.IsNullOrEmpty hostPath) ->
        psi.Environment["DOTNET_HOST_PATH"] <- installedDotnet hostPath
    | _ -> ()

    psi

// ---------------------------------------------------------------------------
// ONE spawn primitive.
//
// `runProcess` is the ONLY spawn: it always polls `HasExited` and always bounds
// the post-exit drain, closing two wedges an unbounded wait leaves open:
//
//   * `WaitForExit(-1)` never returns if a machine sleep kills the child
//     mid-launch — nothing raises, the plugin stays `Running` forever.
//   * `Task.WaitAll(stdout, stderr)` on the SUCCESS path never returns if the
//     child exited but a GRANDCHILD (an MSBuild node, a Playwright driver)
//     inherited the stdout pipe and outlives it — EOF never comes. Reachable from
//     any hook / build / fileCommand.
//
// What varies per call site is `ProcessBounds`, which cannot express "wait forever
// with no escape".
// ---------------------------------------------------------------------------

/// Raised when a launched child never becomes a live, progressing process: no
/// output and no exit within the launch deadline. The message names the elapsed
/// launch budget; TestPrune catches it and drives the run's `Aborted` lifecycle so
/// `check` exits non-green with a "re-run when quiet" diagnostic rather than wedging.
///
/// `Message` is overridden to return the raw diagnostic (not F#'s default
/// `LaunchStalledException "..."` repr) so the string that flows through
/// `abortedRunLifecycle ex.Message` into the plugin's Failed status — and thence
/// to `fshw check` / `fshw errors` — is clean.
exception LaunchStalledException of string with
    override this.Message = this.Data0

/// The next action for one launch-watchdog poll. `KeepWaiting` loops; the other
/// three map onto the terminal `LaunchOutcome`.
[<RequireQualifiedAccess>]
type LaunchStep =
    /// The process ended — drain its output and classify by exit code.
    | Exited
    /// The overall (per-config) timeout elapsed — kill the tree, report TimedOut.
    | TimedOut
    /// No sign of life within the launch deadline — kill the tree, report a stall.
    | Stalled
    | KeepWaiting

/// The terminal verdict of the launch-watchdog loop. Distinct from `LaunchStep` so
/// the loop's result can never be `KeepWaiting` and the production match has no
/// dead arm.
[<RequireQualifiedAccess>]
type LaunchOutcome =
    | Exited
    | TimedOut
    | Stalled

/// Pure launch-liveness decision for one poll. Ordering is load-bearing:
///  1. a process that EXITED wins over everything (natural completion, even if
///     it raced the launch deadline);
///  2. then the overall timeout (a hard cap the caller asked for);
///  3. a process that has produced ANY output is "alive & progressing" — only
///     the overall timeout can end it, NEVER the launch deadline (this is what
///     protects a long DB suite that streams output for many minutes);
///  4. only a process that has neither exited nor produced a byte, past the
///     launch deadline, is a stall.
let decideLaunchStep
    (launchDeadlineReached: bool)
    (overallTimeoutReached: bool)
    (exited: bool)
    (sawOutput: bool)
    : LaunchStep =
    if exited then LaunchStep.Exited
    elif overallTimeoutReached then LaunchStep.TimedOut
    elif sawOutput then LaunchStep.KeepWaiting
    elif launchDeadlineReached then LaunchStep.Stalled
    else LaunchStep.KeepWaiting

/// The product's timeout arm: the overall timeout counts from the first poll, which is
/// the spawn.
let internal armedAtSpawn (_sawOutput: bool) = true

/// Injectable launch-watchdog loop. Polls `observe` (returns `exited, sawOutput`)
/// against the launch deadline and the optional overall timeout, sleeping between
/// polls, until a terminal `LaunchOutcome` is reached. All effects (observe /
/// clock / sleep) are injected so the loop is deterministically testable without
/// spawning a real process.
///
/// Both deadlines count the host's AWAKE time (`HostClock.Clock.AwakeNow`), not the
/// wall clock: time the host spent suspended counts against neither, so a run that a
/// sleep interrupted is not killed on wake for time it never had.
///
/// Either deadline may be `InfiniteTimeSpan`, which DISABLES that one:
///  * `overallTimeout = Infinite` — no total cap (the common TestPrune case),
///    leaving the launch deadline as the sole escape from an infinite wait.
///  * `launchDeadline = Infinite` — output cannot prove liveness for this child
///    (a silent `dotnet build`), so a no-output window means nothing and only the
///    overall timeout can end the wait. `ProcessBounds.silent` is the only way to
///    ask for this, and it demands a finite total timeout in exchange.
///
/// The `Infinite` handling must be explicit: `InfiniteTimeSpan` is -1 ms, so
/// `origin + launchDeadline` would land in the PAST and stall every spawn on its
/// first poll.
///
/// The moment the overall timeout starts counting is injected. `armed sawOutput` is
/// asked on every poll until it first answers true; the overall timeout then counts
/// from that poll. Until then only an exit or the launch deadline (which always counts
/// from the spawn) can end the wait.
///
/// The product arms at the spawn (`armedAtSpawn`). A test that asserts what a child said
/// before its timeout arms on an event the child controls, so the timeout cannot fire
/// before the child has spoken however late it is scheduled (`ProcessBounds.armedWhen`).
let internal armedWatchdogLoopWith
    (armed: bool -> bool)
    (observe: unit -> bool * bool)
    (clock: HostClock.Clock)
    (sleep: int -> unit)
    (pollMs: int)
    (launchDeadline: TimeSpan)
    (overallTimeout: TimeSpan)
    : LaunchOutcome =
    // Both deadlines count awake time: a suspension must not use up a child's budget
    // and then kill it in bulk on wake.
    let now () = clock.AwakeNow()

    let deadlineFrom (origin: TimeSpan) (span: TimeSpan) =
        if span = Threading.Timeout.InfiniteTimeSpan then
            None
        else
            Some(origin + span)

    let launchDeadlineAt = deadlineFrom (now ()) launchDeadline

    let reached (at: TimeSpan option) =
        match at with
        | Some t -> now () >= t
        | None -> false

    // `None` until armed; then the overall deadline, itself `None` when infinite.
    let rec loop (overallTimeoutAt: TimeSpan option option) =
        let exited, sawOutput = observe ()

        let overallTimeoutAt =
            match overallTimeoutAt with
            | None when armed sawOutput -> Some(deadlineFrom (now ()) overallTimeout)
            | unchanged -> unchanged

        let launchReached = reached launchDeadlineAt
        let overallReached = overallTimeoutAt |> Option.exists reached

        match decideLaunchStep launchReached overallReached exited sawOutput with
        | LaunchStep.Exited -> LaunchOutcome.Exited
        | LaunchStep.TimedOut -> LaunchOutcome.TimedOut
        | LaunchStep.Stalled -> LaunchOutcome.Stalled
        | LaunchStep.KeepWaiting ->
            sleep pollMs
            loop overallTimeoutAt

    loop None

/// The launch watchdog with the overall timeout counting from the spawn.
let launchWatchdogLoopWith
    (observe: unit -> bool * bool)
    (clock: HostClock.Clock)
    (sleep: int -> unit)
    (pollMs: int)
    (launchDeadline: TimeSpan)
    (overallTimeout: TimeSpan)
    : LaunchOutcome =
    armedWatchdogLoopWith armedAtSpawn observe clock sleep pollMs launchDeadline overallTimeout

/// A deadline override from an optional string (an `FSHW_*_SEC` env value): a
/// positive integer count of seconds, else `None` (absent, unparseable,
/// non-positive). The one reading every env-configured deadline shares, so there is
/// intentionally no spelling for "infinite".
let tryPositiveSeconds (overrideSec: string option) : TimeSpan option =
    overrideSec
    |> Option.bind (fun s ->
        match Int32.TryParse(s: string) with
        | true, n when n > 0 -> Some(TimeSpan.FromSeconds(float n))
        | _ -> None)

/// Default launch deadline: the window in which a spawned test child must show
/// its first sign of life. Deliberately generous — a real runner emits its
/// discovery/progress banner within seconds, so 5 min only ever trips on a
/// genuinely-wedged spawn, never on a slow-but-alive suite.
let DefaultLaunchDeadline = TimeSpan.FromMinutes 5.0

/// Resolve the launch deadline from an optional override string (the
/// `FSHW_LAUNCH_DEADLINE_SEC` env value). A positive integer count of seconds
/// wins; anything else (absent, unparseable, non-positive) falls back to
/// `DefaultLaunchDeadline`. Pure so the precedence is unit-testable without
/// touching process env.
let resolveLaunchDeadline (overrideSec: string option) : TimeSpan =
    tryPositiveSeconds overrideSec |> Option.defaultValue DefaultLaunchDeadline

/// Bounded post-exit drain window. Once `HasExited` is true the exit CODE is
/// available immediately, but the redirected streams may not have reached EOF —
/// and if the child spawned a grandchild (an MSBuild/vstest node) that inherited
/// the stdout pipe and outlives it, EOF NEVER comes. An unbounded `WaitForExit()`
/// blocks forever on that pipe even though the process itself is gone. So we drain
/// only for a bounded window, then proceed with whatever output was captured; the
/// verdict rides on the exit code, not on stream EOF.
///
/// A wall clock is the only sound bound here: a pipe a grandchild holds open has no
/// work left to wait for, so no work-completion signal can arrive. The clock measures
/// the PIPE rather than the thread pool only because the pumps own dedicated threads
/// (below) — a saturated pool would otherwise starve the reader and expire the window
/// having read nothing. An expired window reports `ProcessOutput.DrainTimedOut`, not
/// `""`.
let internal PostExitDrainWindow = TimeSpan.FromSeconds 2.0

/// The bounds ONE spawned child runs under. Construct only via
/// `ProcessBounds.streaming` / `ProcessBounds.silent` — the fields are private so a
/// call site cannot assemble "no bound at all" out of two `InfiniteTimeSpan`s.
///
/// The two constructors encode a property of the CHILD (does its output prove it is
/// alive?), not two safety levels — every spawn, either way, polls `HasExited` and
/// bounds its post-exit drain.
[<NoComparison; NoEquality>]
type ProcessBounds =
    private
        {
            /// Hard cap on total run duration; `InfiniteTimeSpan` = no total cap.
            Timeout: TimeSpan
            /// Window in which the child must show its first sign of life;
            /// `InfiniteTimeSpan` = output does not prove liveness for this child,
            /// so no launch bound applies.
            LaunchDeadline: TimeSpan
            /// When `Timeout` starts counting, given whether the child has written yet
            /// (`armedWatchdogLoopWith`). `armedAtSpawn` everywhere but a test's seam.
            TimeoutArmed: bool -> bool
        }

[<RequireQualifiedAccess>]
module ProcessBounds =

    /// A child that STREAMS as it works — a test runner printing its discovery
    /// banner, a compiler at normal verbosity. Its FIRST byte (or its exit) is a
    /// sound liveness proof, so a `launchDeadline` of silence means the spawn went
    /// nowhere: the tree is killed and `LaunchStalledException` is raised. Once a
    /// byte arrives the launch deadline never fires again, so a slow-but-alive
    /// suite is never launch-killed — only `timeout` (which MAY be infinite here,
    /// because the launch deadline is already an escape from an infinite wait) can
    /// end it.
    let streaming (timeout: TimeSpan) (launchDeadline: TimeSpan) : ProcessBounds =
        { Timeout = timeout
          LaunchDeadline = launchDeadline
          TimeoutArmed = armedAtSpawn }

    /// A child that may be SILENT for its entire run — `dotnet build -v q`, or a
    /// `sh -c "cmd > /tmp/log; echo done"` wrapper that buffers everything until
    /// the end. Output proves NOTHING about liveness here, so applying a launch
    /// deadline would false-kill a healthy slow build. The finite `timeout` is
    /// therefore the bound, and passing `InfiniteTimeSpan` is the one way left to
    /// ask for an unbounded wait — so it must be a DELIBERATE act (an explicit
    /// `"timeoutSec": false` in `.fshw.json`), never an omission. A child spawned under
    /// such bounds is named in a warning when it is spawned (`runProcessCore`).
    let silent (timeout: TimeSpan) : ProcessBounds =
        { Timeout = timeout
          LaunchDeadline = Threading.Timeout.InfiniteTimeSpan
          TimeoutArmed = armedAtSpawn }

    /// `bounds` with its timeout counting from the first poll at which `armed sawOutput`
    /// is true, rather than from the spawn. `armedWhen id` arms it on the child's first
    /// write, which `runProcessCore` has captured (and handed to the sink) before the
    /// watchdog can see it. A seam for tests whose claim is what a child said before it
    /// was killed: armed at the spawn, a child not scheduled within the timeout says
    /// nothing, and the claim fails on load instead of on behaviour.
    let internal armedWhen (armed: bool -> bool) (bounds: ProcessBounds) : ProcessBounds =
        { bounds with TimeoutArmed = armed }

/// Everything between admitting a child and the watchdog's decision about it runs
/// under this guard. A failure there (a pump that cannot start, an observation that
/// throws) tears the child down before propagating, instead of leaving an admitted
/// child running with nothing left watching it. After the decision, every arm owns
/// the child itself.
let internal killIfUndecided (kill: unit -> 'Killed) (decide: unit -> 'T) : 'T =
    try
        decide ()
    with _ ->
        kill () |> ignore
        reraise ()

/// Read `reader` to its end on a DEDICATED thread (`LongRunning`), synchronously,
/// handing each chunk to `onChunk`.
///
/// A `task {}` over `ReadAsync` schedules every continuation on the thread pool,
/// and under a saturated pool — a `check` running the full suite in parallel,
/// exactly when a spawn's output matters most — the reader may never run, the 2 s
/// drain window expires having read zero bytes, and the child's output comes back
/// as `""`: the clock measuring the POOL, not the process.
///
/// Returns TRUE iff the loop ended at EOF — the stream is exhausted and what we
/// captured from it is all there ever was. See `pumpReachedEof`.
///
/// The pump runs on `TaskScheduler.Default`, never the CALLER's scheduler. A
/// parameterless `StartNew` inherits `TaskScheduler.Current`, and a caller running
/// on a scheduler it is itself blocking — `runProcessCore` parks it in the watchdog
/// loop — would never start it: the child's output would go unread and a healthy
/// run would come back as a drain timeout.
let private pumpReader
    (reader: IO.StreamReader)
    (stream: SpawnHelper.ChildStream)
    (onChunk: SpawnHelper.ChildStream -> string -> unit)
    : Task<bool> =
    Task.Factory.StartNew(
        (fun () ->
            let mutable failure = None

            try
                let buf = Array.zeroCreate<char> 4096
                let mutable go = true

                while go do
                    let n = reader.Read(buf, 0, buf.Length)

                    if n = 0 then
                        go <- false
                    else
                        onChunk stream (String(buf, 0, n))
            with ex ->
                failure <- Some ex

            pumpReachedEof failure),
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default
    )

/// A launched child as `runProcessCore` watches it: one this process started, or one a
/// spawn helper started on its behalf (`SpawnHelper`). Everything the watchdog, the
/// drain and the teardown do to the child goes through here.
[<NoComparison; NoEquality>]
type internal Launched =
    {
        Pid: int
        /// The registry's key and view of the child (`ProcessRegistry.admitChildOrRefuse`).
        Key: obj
        Owned: ProcessRegistry.IOwnedChild
        HasExited: unit -> bool
        /// A bounded wait for exit: the watchdog poll's "sleep".
        WaitForExit: int -> unit
        ExitCode: unit -> int
        KillTree: unit -> unit
        /// Start delivering the child's stdout and stderr to the handler, each chunk
        /// tagged with the stream it was read from. Each task completes when its stream
        /// stops, `true` only at end of stream.
        Pump: (SpawnHelper.ChildStream -> string -> unit) -> Task<bool> * Task<bool>
        /// Let go of the child's handle.
        Release: unit -> unit
    }

let private launchDirect (psi: ProcessStartInfo) : Launched =
    let proc = Process.Start psi

    { Pid = proc.Id
      Key = proc
      Owned = ProcessRegistry.ownedProcess proc
      HasExited = fun () -> proc.HasExited
      WaitForExit = fun ms -> proc.WaitForExit(ms: int) |> ignore
      ExitCode = fun () -> proc.ExitCode
      KillTree = fun () -> proc.Kill(entireProcessTree = true)
      Pump =
        fun onChunk ->
            pumpReader proc.StandardOutput SpawnHelper.ChildStream.Stdout onChunk,
            pumpReader proc.StandardError SpawnHelper.ChildStream.Stderr onChunk
      Release = proc.Dispose }

/// Start `psi` through the helper. The helper receives the child's complete
/// environment; it resolves a bare command on its own PATH, which it inherited from
/// the daemon.
let private launchViaHelper (connection: SpawnHelper.Connection) (psi: ProcessStartInfo) : Launched =
    let env = [ for KeyValue(key, value) in psi.Environment -> key, value ]

    let child =
        connection.Start(psi.FileName, psi.Arguments, psi.WorkingDirectory, env, SpawnHelper.StartBudget)

    { Pid = child.Pid
      Key = child
      Owned = child
      HasExited = fun () -> child.HasExited
      WaitForExit = fun ms -> child.WaitForExit ms |> ignore
      ExitCode = fun () -> child.ExitCode
      KillTree = child.KillTree
      Pump =
        fun onChunk ->
            let drained = child.Attach onChunk
            drained, drained
      Release = child.Dispose }

/// A child `runProcessCore` outlived: its outcome, and what it wrote to stderr alone.
[<NoComparison; NoEquality>]
type internal Spawned =
    {
        Outcome: ProcessOutcome
        /// The child's stderr as its pump read it, apart from `Outcome`'s capture, which
        /// joins stdout and stderr in the order the two pumps READ them: under load that
        /// is not the order the child wrote them (FSHW-113). Complete exactly when the
        /// capture is `ProcessOutput.Drained`.
        Stderr: string
        /// Which tree a timeout's teardown aimed at and what survived it, for an
        /// accounted teardown that ran (`TreeTeardown`).
        Teardown: TreeTeardown option
    }

/// THE spawn. Polls `HasExited` (never a single blocking `WaitForExit(-1)`, which
/// a machine sleep turns into a permanent wait) and ALWAYS bounds the post-exit
/// drain (never an unbounded `Task.WaitAll` on the redirected streams, which a
/// grandchild holding the inherited stdout pipe turns into a permanent wait —
/// even on the SUCCESS path, even for a child that already exited cleanly).
///
/// A process that EXITS — for any reason, with any code — is classified by its exit
/// code: a nonzero exit with no output is a genuine test failure / zero-match,
/// indistinguishable from a spawn-death at the process boundary, so it must NOT be
/// force-aborted. Only a `ProcessBounds.streaming` child that has neither exited nor
/// emitted a byte within its launch deadline raises `LaunchStalledException`.
///
/// Reads stdout/stderr incrementally so the FIRST byte is observed as liveness.
/// For a command line that invokes `dotnet`, injects `MSBUILDDISABLENODEREUSE=1`
/// unless the caller already set it (via `makeChildProcessStartInfo`).
///
/// `sink`, when given, receives every chunk AS IT ARRIVES, on the pump thread,
/// before the call returns. That ordering is the point: the returned `ProcessOutcome`
/// only exists for a child we outlived, so it is unavailable exactly where evidence
/// matters most — a child SIGKILLed on timeout, whose capture the kill truncates
/// (`DrainTimedOut`), and a daemon that dies mid-run and returns nothing at all.
///
/// A throwing sink is DISABLED, never fatal and never laundered into the capture:
/// it may not turn a complete drain into a `DrainTimedOut` (the pump's own
/// `failure` latch means "the STREAM died"), and a full disk may not fail a test
/// run. The first throw is logged; the rest are silent.
///
/// `accounted`: when true, a timeout's teardown also snapshots the process tree before
/// the kill and names its survivors after it (`accountTeardown`), returned alongside
/// the outcome. `runProcessTo` passes false; `runProcessAccounted` passes true.
///
/// `stop` (accounted teardowns only): signal the snapshotted tree as it says first and
/// give it its grace to exit before the kill (`stopWith`).
///
/// `viaHelper`: when true and a spawn helper is installed in this scope
/// (`SpawnHelper.install`), the helper starts the child and this process does not fork.
/// Ownership, bounds, output and teardown are the same either way. Once the helper is
/// lost, spawns start directly again: the fork a helper was avoiding is still cheaper
/// than a check that cannot run.
///
/// `onStarted` receives the child's pid once it is admitted, before the call waits on
/// it: the one moment a caller can say which process it is waiting on while it waits.
/// A throwing observer is logged and otherwise ignored, like a throwing sink — the child
/// is already running and must stay watched.
let internal runProcessCore
    (viaHelper: bool)
    (accounted: bool)
    (stop: TreeStop option)
    (sink: (string -> unit) option)
    (onStarted: int -> unit)
    (command: string)
    (args: string)
    (workDir: string)
    (env: (string * string) list)
    (bounds: ProcessBounds)
    : Spawned =
    let timeout = bounds.Timeout
    let launchDeadline = bounds.LaunchDeadline

    // Said at the spawn, naming the child: said when the bounds were built, it named no
    // command and appeared at a plugin's registration, before any child existed.
    if
        timeout = Threading.Timeout.InfiniteTimeSpan
        && launchDeadline = Threading.Timeout.InfiniteTimeSpan
    then
        Logging.warn
            "process"
            $"spawning `%s{IO.Path.GetFileName command}` with NO timeout: no clock can end the wait, so \
              a hung child holds this operation until the daemon is restarted. Set `timeoutSec` in \
              .fshw.json to bound it."

    // A process scope that has shut down refuses the launch BEFORE the target can have
    // any side effect. Admission re-checks after the spawn, for a shutdown in between.
    //
    // The reservation is held until the child is admitted or refused and reaped, so a
    // scope shutting down meanwhile waits for this launch instead of returning while
    // its child runs unseen.
    let launch = ProcessRegistry.beginLaunch $"`%s{command} %s{args}`"

    let helper =
        SpawnHelper.current ()
        |> Option.filter (fun connection -> viaHelper && not connection.IsLost)

    let child =
        try
            let psi =
                makeChildProcessStartInfo command args workDir env
                // Only the trees whose teardown is accounted for (builds and test hosts) lead
                // their own group: the wrapper turns an exec the OS refuses into an exit, and a
                // plain spawn's caller may be retrying on exactly that refusal.
                |> if accounted then ownProcessGroup else id

            match helper with
            | Some connection -> launchViaHelper connection psi
            | None -> launchDirect psi
        with _ ->
            launch.Dispose()
            reraise ()

    use _release =
        { new IDisposable with
            member _.Dispose() = child.Release() }

    // Read ONCE, while the handle is certainly live: this is what an operator needs
    // to hunt down a tree we failed to kill, and it must still be reportable on the
    // path where everything else about the child has gone wrong.
    let pid = child.Pid

    // The identity escalation re-checks before it signals anything (`OwnedPid`), recorded
    // while the child is certainly ours: it was started a moment ago.
    let owned = recordOwnedPid pid

    try
        recordSpawn helper.IsSome command pid

        // Register so shutdown can tear down in-flight children. A scope that shut down
        // while this child was starting refuses it here, and reaps it before the
        // reservation is released.
        // Admitted with its identity, so a shutdown whose kill of it hangs escalates
        // against the same pid and start time this run's own teardown would.
        ProcessRegistry.admitChildOrRefuse
            child.Key
            (ProcessRegistry.escalatingWith (shutdownEscalationFor owned) child.Owned)
            $"`%s{command} %s{args}` (pid %d{pid})"
    finally
        launch.Dispose()

    try
        onStarted pid
    with ex ->
        Logging.warn
            "process"
            $"start observer for `%s{command}` (pid %d{pid}) failed: %s{ex.GetType().Name}: %s{ex.Message}"

    // Incremental output capture via explicit stream pumps. The event API
    // (`BeginOutputReadLine`) is not usable here: draining it requires the
    // parameterless `WaitForExit()` (the timed overload does NOT flush the async
    // handlers), which is the unbounded grandchild-pipe-wedging wait we must avoid.
    // A chunk-at-a-time `Read` loop gives a Task handle we can bound-wait AND flips
    // a latch on the FIRST byte — the liveness signal the launch deadline keys off
    // (`ReadToEnd` only returns at EOF, which a wedged launch never reaches).
    let output = StringBuilder()
    // The stderr chunks again, on their own: `output` joins the two streams in the order
    // the pumps READ them, which under load is not the order the child wrote them.
    let stderr = StringBuilder()
    let outputLock = Lock()
    let mutable sawOutput = 0
    let mutable sinkBroken = false

    // Fed from inside `outputLock`, so the sink sees the chunks in the SAME order
    // the in-memory capture does and the two pumps' writes are serialised against
    // each other — a caller's file and `ProcessOutput.text` can never disagree
    // about what the child said or in what order.
    let emit (chunk: string) =
        match sink with
        | None -> ()
        | Some write when not sinkBroken ->
            try
                write chunk
            with ex ->
                sinkBroken <- true

                Logging.warn
                    "process"
                    $"output sink for `%s{command}` failed and is now DISABLED for this run: \
                      %s{ex.GetType().Name}: %s{ex.Message}. The in-memory capture is unaffected, but whatever \
                      the sink was writing (a streamed run log) is now INCOMPLETE."
        | Some _ -> ()

    // Each chunk joins the capture and the sink, then marks the child alive. In that
    // order, so a timeout armed on the first write (`ProcessBounds.armedWhen`) only
    // starts once that write is in both.
    let onChunk (stream: SpawnHelper.ChildStream) (chunk: string) =
        Locking.locked outputLock (fun () ->
            output.Append(chunk) |> ignore

            match stream with
            | SpawnHelper.ChildStream.Stderr -> stderr.Append(chunk) |> ignore
            | SpawnHelper.ChildStream.Stdout -> ()

            emit chunk)

        Volatile.Write(&sawOutput, 1)

    let drainedOutput () =
        Locking.locked outputLock (fun () -> output.ToString().Trim())

    // A killed tree still needs draining so partial output is reported. The
    // kill's OUTCOME is returned, never discarded: a tree we could not tear down
    // is still running. The policy — including the teardown budget that keeps a
    // blocked kill from wedging the whole run — lives in `killTreeWith`.
    let describe () = $"`%s{command} %s{args}` (pid %d{pid})"

    let plainKill () : KillOutcome =
        killTreeEscalatingWith TeardownBudget pid describe child.KillTree (escalationFor owned)

    let teardown: TreeTeardown option ref = ref None

    // The accounted kill: same policy, bracketed by process-table reads so the caller
    // can NAME the tree and what survived it. Survivors are booked with the registry,
    // exactly like a kill that failed outright — they are just as unwatched.
    let killTree () : KillOutcome =
        if accounted then
            let t =
                accountTeardownWith
                    (fun () -> readProcessTableWithin (TeardownPatience.atLeast TeardownBudget))
                    isProcessAlive
                    SettleAttempts
                    settlePause
                    pid
                    (stopWith stop)
                    plainKill

            match t.Survivors with
            | Ok survivors ->
                for s in survivors do
                    ProcessRegistry.reportLeak
                        s.Pid
                        $"`%s{s.Command}` (pid %d{s.Pid}, in the tree of %s{describe ()})"
                        "it was still running after the tree kill"
            | Error _ -> ()

            teardown.Value <- Some t
            t.Kill
        else
            plainKill ()

    let pollMs = 250

    let outcome =
        try
            let stdoutTask, stderrTask, outcome =
                killIfUndecided killTree (fun () ->
                    let stdoutTask, stderrTask = child.Pump onChunk

                    // The "sleep" between polls IS a bounded `WaitForExit`: it wakes early
                    // the instant the child exits (so completion is observed promptly) but
                    // caps at `pollMs` so the launch/overall deadlines are still checked
                    // regularly. `observe` reads the independent liveness handle
                    // (`HasExited`) — the poll that closes the machine-sleep hole where a
                    // single blocking wait never returned.
                    let observe () =
                        child.HasExited(), (Volatile.Read &sawOutput = 1)

                    let sleep ms = child.WaitForExit ms

                    let started = HostClock.read HostClock.system

                    let outcome =
                        armedWatchdogLoopWith
                            bounds.TimeoutArmed
                            observe
                            HostClock.system
                            sleep
                            pollMs
                            launchDeadline
                            timeout

                    // The bounds above did not count a suspension; say there was one,
                    // so a slow run is not misread as a slow child.
                    HostClock.suspensionLine $"while %s{describe ()} ran" started (HostClock.read HostClock.system)
                    |> Option.iter (Logging.info "process")

                    stdoutTask, stderrTask, outcome)

            // BOUNDED drain of the stream pumps. A normal process's pipes reach EOF the
            // instant it exits (returns in ms); only a grandchild holding the pipe makes
            // this block, and then only for the window. An expired window rides out on the
            // value as `DrainTimedOut` so it cannot be mistaken for a child that said
            // nothing.
            let drainPumps () : ProcessOutput =
                let waitReturned =
                    Task.WaitAll(
                        [| stdoutTask :> Task; stderrTask :> Task |],
                        int PostExitDrainWindow.TotalMilliseconds
                    )

                classifyDrain
                    waitReturned
                    (fun () -> stdoutTask.Result)
                    (fun () -> stderrTask.Result)
                    (drainedOutput ())
                    PostExitDrainWindow

            match outcome with
            | LaunchOutcome.Exited ->
                let out = drainPumps ()

                match child.ExitCode() with
                | 0 -> Succeeded out
                | exitCode -> Failed(exitCode, out)
            | LaunchOutcome.TimedOut ->
                let killed = killTree ()
                TimedOut(timeout, drainPumps (), killed)
            | LaunchOutcome.Stalled ->
                // The exception below is the diagnostic; a kill that FAILED here is
                // still logged by `killTree` itself, so the leaked tree is reported even
                // though this arm throws.
                killTree () |> ignore

                // A stall is DEFINED as "not one byte within the launch deadline", so
                // there is no capture to report: this runs only to let the pumps close
                // their pipes, and the (necessarily empty) result is discarded.
                drainPumps () |> ignore

                raise (
                    LaunchStalledException(
                        $"launch produced no live process within %d{int launchDeadline.TotalSeconds}s — box overloaded or process died at spawn; re-run when quiet"
                    )
                )
        finally
            ProcessRegistry.untrackChild child.Key

    { Outcome = outcome
      Stderr = Locking.locked outputLock (fun () -> stderr.ToString())
      Teardown = teardown.Value }

/// See `runProcessCore`.
let runProcessTo
    (sink: (string -> unit) option)
    (command: string)
    (args: string)
    (workDir: string)
    (env: (string * string) list)
    (bounds: ProcessBounds)
    : ProcessOutcome =
    (runProcessCore false false None sink ignore command args workDir env bounds).Outcome

/// `runProcess`, plus — when the child overran and was torn down — WHICH tree the
/// kill was aimed at and which of its members survived (`TreeTeardown`). For callers
/// whose timeout report must name what it killed and what it leaked.
///
/// `interruptGrace`: when given, the overrunning tree is interrupted first and given
/// that long to exit before it is killed (`TreeTeardown.Interrupt`).
///
/// `sink` receives the child's output as it arrives, as in `runProcessCore`.
let internal runProcessAccounted
    (interruptGrace: TimeSpan option)
    (sink: (string -> unit) option)
    (command: string)
    (args: string)
    (workDir: string)
    (env: (string * string) list)
    (bounds: ProcessBounds)
    : ProcessOutcome * TreeTeardown option =
    runProcessCore
        false
        true
        (interruptGrace
         |> Option.map (fun g ->
             { Signal = StopSignal.Interrupt
               Order = StopOrder.WholeTree
               Grace = g }))
        sink
        ignore
        command
        args
        workDir
        env
        bounds
    |> fun spawned -> spawned.Outcome, spawned.Teardown

/// `runProcessTo` with an accounted teardown that asks the tree to stop before killing it:
/// a child that overruns is signalled as `stop` says, given its grace to exit, and only
/// then killed — with what was signalled, what exited and what survived returned
/// (`TreeTeardown`).
///
/// For a child whose shutdown does work a SIGKILL would lose: a test host collecting
/// coverage restores the assemblies it instrumented only when it is allowed to stop.
///
/// `onStarted` receives the child's pid, as in `runProcessCore` (a test run's profile
/// samples the host's CPU time by it).
///
/// Returns the child's stderr apart from its capture (`Spawned.Stderr`): a test host's
/// abort report ends with it.
let internal runProcessToStopping
    (stop: TreeStop)
    (sink: (string -> unit) option)
    (onStarted: int -> unit)
    (command: string)
    (args: string)
    (workDir: string)
    (env: (string * string) list)
    (bounds: ProcessBounds)
    : Spawned =
    runProcessCore false true (Some stop) sink onStarted command args workDir env bounds


/// THE spawn, with no output sink — `runProcessTo None`. This is the shape every
/// caller that only wants the child's verdict and its capture should use.
let runProcess
    (command: string)
    (args: string)
    (workDir: string)
    (env: (string * string) list)
    (bounds: ProcessBounds)
    : ProcessOutcome =
    runProcessTo None command args workDir env bounds

/// `runProcess`, telling `onStarted` the child's pid as soon as it is running — for a
/// caller that has to name the process it is waiting on while it waits.
///
/// The one spawn routed through an installed spawn helper (`SpawnHelper.install`): the
/// hook steps, the most frequent spawns in a scan, go through here.
let runProcessObserved
    (onStarted: int -> unit)
    (command: string)
    (args: string)
    (workDir: string)
    (env: (string * string) list)
    (bounds: ProcessBounds)
    : ProcessOutcome =
    (runProcessCore true false None None onStarted command args workDir env bounds).Outcome

/// The expiry policy of `runWithCancellableTimeoutTracked`, with the deadline wait and
/// the worker pool injected: `awaitWork task` returns true iff the work finished inside
/// the deadline, and `after` is the budget a timeout reports. Injected so the expiry can
/// be fired at an exact point in the work rather than raced against a wall clock, and so
/// a test can count the threads one pool creates.
let internal runWithCancellableDeadlineOn
    (pool: DeadlineWorkers.Pool)
    (awaitWork: Task -> bool)
    (after: TimeSpan)
    (work: CancellationToken -> 'a)
    : WorkOutcome<'a> * Task =
    let cts = new CancellationTokenSource()

    // Continuations run synchronously on the worker as it publishes, as they did on the
    // dedicated thread this replaces; the worker already counts itself idle by then.
    let completion = TaskCompletionSource<'a>()

    // The worker is a long-lived thread, so the caller's async-local state (its process
    // scope above all) is carried explicitly, as `Task.Factory.StartNew` carried it.
    let callerContext = ExecutionContext.Capture()

    let run () =
        try
            let value = ProcessRegistry.withChildScope cts.Token (fun () -> work cts.Token)
            fun () -> completion.TrySetResult value |> ignore
        with ex ->
            fun () -> completion.TrySetException ex |> ignore

    pool.Post(fun () ->
        match callerContext with
        | null -> run ()
        | context ->
            let publish = ref ignore
            ExecutionContext.Run(context, (fun _ -> publish.Value <- run ()), null)
            publish.Value)

    let task = completion.Task

    let mutable completionOwnsCts = false

    try
        if awaitWork task then
            WorkCompleted task.Result, Task.CompletedTask
        else
            // Signal the work to unwind so it stops holding any lock, and tear down
            // the children its scope owns. We do NOT block on the orphan after
            // cancelling — a cooperative unit observes the token and exits promptly;
            // a non-cooperative one would hang us here, which is precisely what we
            // must avoid. Keep the CTS alive until the work really exits: an Async
            // may register against the token after the timeout signal, and disposing
            // it here turns that legitimate late observation into
            // ObjectDisposedException.
            cts.Cancel()

            let completion =
                task.ContinueWith(
                    (fun (completed: Task<'a>) ->
                        try
                            completed.GetAwaiter().GetResult() |> ignore
                        finally
                            cts.Dispose()),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                )

            completionOwnsCts <- true
            WorkTimedOut after, completion
    finally
        // A synchronously completed or faulted task has no continuation to
        // own cleanup. A timed-out task transfers ownership before returning.
        if not completionOwnsCts then
            cts.Dispose()

/// `runWithCancellableDeadlineOn` the daemon-wide deadline workers.
let internal runWithCancellableDeadline
    (awaitWork: Task -> bool)
    (after: TimeSpan)
    (work: CancellationToken -> 'a)
    : WorkOutcome<'a> * Task =
    runWithCancellableDeadlineOn DeadlineWorkers.shared awaitWork after work

/// Run a synchronous unit of work with a wall-clock timeout, threading a
/// `CancellationToken` into the work so a timed-out unit is ACTUALLY cancelled
/// rather than orphaned. The token is cancelled the instant the wait expires;
/// cooperative work (anything that polls `ct.IsCancellationRequested` or calls
/// `ct.ThrowIfCancellationRequested()`, or an `Async` driven under the token)
/// then unwinds and releases whatever lock it held — closing the "stuck unit
/// times out the WAIT but the runaway thread keeps holding a lock → daemon
/// stays wedged" hole.
///
/// Work that ignores the token (a tight non-cooperative CPU loop, a P/Invoke
/// that can't observe cancellation) still cannot be force-killed in-process —
/// that is a .NET limitation, not a bug here — but the common cases (FCS /
/// Fantomas / analyzer work that honour their token, or `Thread.Sleep`-style
/// waits replaced by `ct.WaitHandle.WaitOne`) now release on timeout.
///
/// The work runs on a long-lived `DeadlineWorkers` thread rather than a thread-pool
/// worker. Plugin work can be CPU-heavy (FCS, analyzers) and the timeout-test path
/// injects a cooperative wait to force expiry; both starve the default thread pool
/// under parallel test load and caused 5s xUnit timeouts to fire spuriously on
/// unrelated tests. The workers are reused, so a scan does not create and retire a
/// thread per file, and a new one is added whenever none is idle, so work abandoned at
/// its deadline never holds up the next call.
///
/// The work runs in a process scope of its own (`ProcessRegistry.withChildScope`).
/// Cancellation cannot stop an OS child, so on expiry the scope tears down the
/// children THIS work spawned, and refuses any it tries to start afterwards, while
/// siblings in the caller's scope are left alone. Work that returns while one of its
/// children's termination could not be established does not complete successfully.
let runWithCancellableTimeoutTracked (timeout: TimeSpan) (work: CancellationToken -> 'a) : WorkOutcome<'a> * Task =
    if timeout = Threading.Timeout.InfiniteTimeSpan then
        WorkCompleted(ProcessRegistry.withChildScope CancellationToken.None (fun () -> work CancellationToken.None)),
        Task.CompletedTask
    else
        runWithCancellableDeadline (fun task -> task.Wait(timeout)) timeout work

let runWithCancellableTimeout (timeout: TimeSpan) (work: CancellationToken -> 'a) : WorkOutcome<'a> =
    runWithCancellableTimeoutTracked timeout work |> fst

/// Run a synchronous unit of work with a wall-clock timeout. Back-compat
/// shim over `runWithCancellableTimeout` for work that cannot observe
/// cancellation. PREFER `runWithCancellableTimeout` for new call sites so a
/// timed-out unit actually releases its locks instead of running on as an
/// orphan thread.
let runWithTimeout (timeout: TimeSpan) (work: unit -> 'a) : WorkOutcome<'a> =
    runWithCancellableTimeout timeout (fun _ct -> work ())

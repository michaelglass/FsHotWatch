/// A `check`/`confirm` invocation as a run record (AUTOMATION-2043, ADR-083): what the
/// bracket in `Program` appends to `.fshw/runs.jsonl` when the invocation ends, read from
/// the verdict that invocation published and the profiles its test runs wrote.
///
/// The verdict is the source because it already IS this run's account: its timing spans,
/// its hooks, its runs and suites, its outcome. The record restates it in the shape a week
/// of runs is counted in, and adds what the verdict does not keep: the trigger, the queue,
/// each project's CPU and peak memory, and why a red was red as a class.
module FsHotWatch.Cli.RunRecordOf

open System
open System.IO
open FsHotWatch
open FsHotWatch.RunRecords

module Profile = FsHotWatch.TestPrune.Profile

/// How the invocation ended, as its bracket saw it.
[<RequireQualifiedAccess>]
type Ending =
    /// The action returned; the verdict on disk (if this invocation owns it) says how.
    | Returned
    /// A signal ended the run, with the exit code the process returns.
    | Signalled of exitCode: int
    /// The action threw.
    | Threw of message: string

/// What the process that started the run said about it: the trigger it named in
/// `FSHW_RUN_TRIGGER` and the wait it reported in `FSHW_QUEUE_WAIT_MS`. Read once, where
/// the CLI starts the run, and handed to the bracket (FSHW-15): read inside the bracket, a
/// test host started by a gate inherited `FSHW_RUN_TRIGGER=gate` and recorded the checks
/// its tests drive as the gate's.
type Caller =
    {
        /// `None` when the caller named no trigger this build knows: the verb's own applies.
        Trigger: Trigger option
        /// `None` when the caller reported no wait.
        WaitMs: int64 option
    }

module Caller =
    /// The caller as the environment names it. A name this build does not know is not a
    /// trigger.
    let ofEnvironment (getEnv: string -> string) : Caller =
        { Trigger =
            match getEnv Trigger.EnvVar with
            | null -> None
            | text -> Trigger.tryParse (text.Trim().ToLowerInvariant())
          WaitMs = QueueWait.callerOf getEnv }

    /// A caller that named nothing: the verb's own trigger, no reported wait.
    let unnamed: Caller = { Trigger = None; WaitMs = None }

/// The run's trigger: what the caller named, else the verb's own (`check` → check,
/// `confirm` → gate).
let triggerOf (caller: Caller) (command: Verdict.Command) : Trigger =
    match caller.Trigger, command with
    | Some trigger, _ -> trigger
    | None, Verdict.Check -> Trigger.Check
    | None, Verdict.Confirm -> Trigger.Gate

/// The verdict's test scope in the record's terms.
let scopeOf (scope: IpcParsing.TestScope) : TestScope =
    match scope with
    | IpcParsing.FullSuite(projects, _) -> TestScope.Full projects
    | IpcParsing.ImpactFiltered(ran, total) -> TestScope.ImpactFiltered(ran, total)
    | IpcParsing.NoTestsRun reason -> TestScope.NoTests(IpcParsing.NoTestsReason.describe reason)
    | IpcParsing.ScopeUnknown -> TestScope.Unknown "the daemon did not report a test scope"
    | IpcParsing.ScopeUnreadable reason -> TestScope.Unknown reason

/// The sources whose about-this-tree diagnostics are the compiler's.
let private compilerSources = set [ "build"; "fcs" ]

/// A test host killed by SIGKILL says `(exit 137)` (`FailureReports.describeSignalDeath`):
/// on these boxes that is the OOM killer or the box's memory guard.
let private saysKilledForMemory (text: string) =
    text.Contains("(exit 137)", StringComparison.Ordinal)

/// Why a red verdict was red: the phase it came from and its class, most specific first.
let failureOf (v: Verdict.Verdict) : string * FailureClass =
    let failingPlugins =
        v.Plugins |> List.filter (fun p -> Verdict.PluginOutcome.isFailing p.Outcome)

    let failingNamed (name: string) =
        failingPlugins |> List.exists (fun p -> p.Name = name)

    let texts =
        (v.RedCauses |> List.map (fun c -> Verdict.RedCauseMessage.value c.Message))
        @ (failingPlugins |> List.choose _.Summary)

    let compileCause =
        v.RedCauses
        |> List.tryFind (fun c -> compilerSources.Contains c.Source && Verdict.RedCauseKind.isAboutThisTree c.Kind)

    match v.Hooks |> List.tryFind (fun h -> h.Outcome = "fail") with
    | Some hook -> hook.Scope, FailureClass.HookFailure
    | None when not v.TimedOut.IsEmpty -> "test-prune", FailureClass.Timeout
    | None when texts |> List.exists saysKilledForMemory -> "test-prune", FailureClass.OutOfMemory
    | None when failingNamed "build" -> "build", FailureClass.CompileError
    | None when compileCause.IsSome -> compileCause.Value.Source, FailureClass.CompileError
    | None when
        not v.RedCauses.IsEmpty
        && v.RedCauses |> List.forall (fun c -> c.Kind = Verdict.RedCauseKind.CheckerFault)
        ->
        "fcs", FailureClass.CheckerFault
    | None when failingNamed "test-prune" || v.Suites |> List.exists (fun s -> s.Failed > 0) ->
        "test-prune", FailureClass.TestFailure
    | None ->
        match failingPlugins, v.RedCauses with
        | plugin :: _, _ -> plugin.Name, FailureClass.Unclassified
        | [], cause :: _ -> cause.Source, FailureClass.Unclassified
        | [], [] -> "unknown", FailureClass.Unclassified

/// The run's outcome. A failed hook makes any non-green a red of that hook's phase: the
/// terminal verdict a failed `beforeRun` writes is `incomplete`, and its cause is the hook.
let outcomeOf (ending: Ending) (owned: Verdict.Verdict option) : Outcome =
    match ending, owned with
    | Ending.Signalled code, _ -> Outcome.Signalled code
    | Ending.Threw message, _ -> Outcome.Errored message
    | Ending.Returned, None -> Outcome.Incomplete "this invocation published no verdict"
    | Ending.Returned, Some v ->
        let failedHook = v.Hooks |> List.exists (fun h -> h.Outcome = "fail")

        match v.Outcome with
        | Verdict.Green _ -> Outcome.Green
        | Verdict.Red -> Outcome.Red(failureOf v)
        | _ when failedHook -> Outcome.Red(failureOf v)
        | Verdict.Incomplete reason -> Outcome.Incomplete reason
        | Verdict.ModelUnavailable reason -> Outcome.ModelUnavailable reason

/// Every project a test run of `v` launched, from the profiles in its run directories: a
/// host killed before it wrote a report still has its profile. A reused suite launched
/// nothing and has none.
let projectsOf (repoRoot: string) (v: Verdict.Verdict) : ProjectRun list =
    v.Runs
    |> List.choose _.RunId
    |> List.distinct
    |> List.collect (fun runId ->
        let dir = Ctrf.runDir repoRoot runId

        let profiles =
            try
                if Directory.Exists dir then
                    Directory.GetFiles(dir, "*" + Profile.Suffix) |> Array.sort |> List.ofArray
                else
                    []
            with
            | :? IOException
            | :? UnauthorizedAccessException -> []

        profiles
        |> List.choose (fun path ->
            let lines = Profile.read path
            let name = Path.GetFileName path
            let project = name.Substring(0, name.Length - Profile.Suffix.Length)

            lines
            |> List.tryPick (function
                | Profile.End(_, wall, cpu, _, outcome) -> Some(wall, cpu, outcome)
                | _ -> None)
            |> Option.map (fun (wall, cpu, outcome) ->
                { Project = project
                  WallMs = wall
                  CpuMs = cpu
                  PeakRssBytes = Profile.peakRssBytes lines
                  Result = outcome })))

/// The tests `v`'s runs executed and the suites they reused.
let testsOf (v: Verdict.Verdict) : TestCounts =
    let executed, reused = v.Suites |> List.partition (fun s -> s.ReusedFrom.IsNone)

    { Scope = scopeOf v.Scope
      Executed = executed |> List.sumBy _.Total
      SuitesExecuted = executed.Length
      SuitesReused = reused.Length }

/// The record of one invocation. `owned` is the verdict on disk when this invocation
/// published it (or kept it); `None` when it published none.
let build
    (repoRoot: string)
    (host: string)
    (trigger: Trigger)
    (callerWaitMs: int64 option)
    (command: Verdict.Command)
    (invocation: Verdict.Invocation)
    (endedAt: DateTime)
    (ending: Ending)
    (owned: Verdict.Verdict option)
    : FinishedRun =
    let beforeRunMs (v: Verdict.Verdict) =
        v.Hooks
        |> List.filter (fun h -> h.Scope = "run.beforeRun")
        |> List.sumBy _.ElapsedMs

    { RunId = invocation.Id
      Workspace = repoRoot
      Host = host
      Trigger = trigger
      Command = Verdict.Command.token command
      StartedAt = invocation.OriginUtc
      EndedAt = endedAt
      Queue =
        { BeforeRunMs = owned |> Option.map beforeRunMs |> Option.defaultValue 0L
          CallerMs = callerWaitMs }
      Phases =
        owned
        |> Option.map (fun v ->
            v.TimingSpans
            |> List.map (fun s -> s.Scope, s.StartOffsetMs, s.ElapsedMs)
            |> phasesOf)
        |> Option.defaultValue []
      Projects = owned |> Option.map (projectsOf repoRoot) |> Option.defaultValue []
      Tests =
        match owned with
        | Some v -> testsOf v
        | None ->
            { Scope = TestScope.Unknown "this invocation published no verdict"
              Executed = 0
              SuitesExecuted = 0
              SuitesReused = 0 }
      Builds = BuildTimings.within (BuildTimings.recordPath repoRoot) invocation.OriginUtc endedAt
      FilesChanged = owned |> Option.map _.TriggerCount |> Option.defaultValue 0
      Outcome = outcomeOf ending owned }

/// The verdict on disk, when it is this invocation's answer: published under its id, or
/// kept by it (`Invocation.KeptPriorVerdict`).
let ownedVerdict (repoRoot: string) (invocation: Verdict.Invocation) : Verdict.Verdict option =
    match Verdict.read repoRoot with
    | Verdict.Reading.Found v when invocation.KeptPriorVerdict || v.InvocationId = Some invocation.Id -> Some v
    | _ -> None

/// The claims of runs whose process died without answering, as `killed` records, for
/// those `known` does not already hold. The claims themselves stay: whether a died claim
/// still matters is the verdict reader's call (`RunClaim.survey`).
let killedSince (repoRoot: string) (now: DateTime) (died: RunClaim.Claim list) (known: Set<string>) : RunRecord list =
    died
    |> List.filter (fun c -> c.Pid > 0 && not (known.Contains c.InvocationId))
    |> List.map (fun c ->
        RunRecord.Killed
            { RunId = c.InvocationId
              Workspace = repoRoot
              Command = c.Command
              StartedAt = c.StartedAtUtc
              FoundAt = now
              Pid = c.Pid
              Host = c.Host })

/// Append a `killed` record for every died claim not yet recorded. Reads the record file
/// only when there is a died claim, which is rare, so a run pays nothing for this.
let recordKilled (repoRoot: string) (now: DateTime) : unit =
    match (RunClaim.survey repoRoot (fun _ -> false)).Died with
    | [] -> ()
    | died ->
        let path = recordPath repoRoot
        let known = read path |> List.map RunRecord.runId |> Set.ofList

        for record in killedSince repoRoot now died known do
            match tryAppend path record with
            | Ok() -> ()
            | Error why -> Logging.warn "runs" $"could not record a killed run in %s{RelativePath}: %s{why}"

/// Append this invocation's record. Never throws: a run must not fail over its record.
let record
    (repoRoot: string)
    (caller: Caller)
    (command: Verdict.Command)
    (invocation: Verdict.Invocation)
    (ending: Ending)
    : unit =
    try
        let finished =
            build
                repoRoot
                Environment.MachineName
                (triggerOf caller command)
                caller.WaitMs
                command
                invocation
                DateTime.UtcNow
                ending
                (ownedVerdict repoRoot invocation)

        match tryAppend (recordPath repoRoot) (RunRecord.Finished finished) with
        | Ok() -> ()
        | Error why -> Logging.warn "runs" $"could not append this run to %s{RelativePath}: %s{why}"
    with
    | :? IOException as ex -> Logging.warn "runs" $"could not record this run: %s{ex.Message}"
    | :? UnauthorizedAccessException as ex -> Logging.warn "runs" $"could not record this run: %s{ex.Message}"

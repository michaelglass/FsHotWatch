/// One structured record per build, check and test run, appended as JSON Lines to
/// `<repoRoot>/.fshw/runs.jsonl` (AUTOMATION-2043, ADR-083).
///
/// The verdict answers WHETHER a tree is sound and is overwritten by the next run; the
/// daemon log answers what happened, in prose. Neither answers the questions the delivery
/// loop asks of a week of runs: where the wall time went (queued, or working, and in which
/// phase), how much of the suite each run selected, what each run cost, and why the red
/// ones were red. A record per run, kept, answers those by reading one file.
///
/// A run that is KILLED never reaches its own finalizer, so it cannot write its record.
/// Its in-flight claim (`RunClaim`) survives it, and the next invocation turns that claim
/// into a `killed` record. The two shapes are two cases, not one record with optional
/// fields: a killed run measured no phases and ran no tests, and its record cannot say
/// otherwise.
///
/// Measurement, never a verdict input: a failed append is returned, not thrown, and
/// nothing reads this file to decide a run.
module FsHotWatch.RunRecords

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

/// The wire schema of one line. A line of another schema is skipped by readers, so a
/// later shape is a declared break rather than a misparse.
[<Literal>]
let Schema = "fshw-run-v1"

/// Path of the record file for a repository.
let recordPath (repoRoot: string) : string =
    Path.Combine(repoRoot, ".fshw", "runs.jsonl")

/// The repository-relative path, for messages and documentation.
[<Literal>]
let RelativePath = ".fshw/runs.jsonl"

/// What started the run.
[<RequireQualifiedAccess>]
type Trigger =
    /// A watcher event: the daemon re-ran work for files that changed.
    | Edit
    /// `fshw check`, the inner loop.
    | Check
    /// `fshw confirm`, or a caller that names its run a gate.
    | Gate
    /// A caller that names its run a land (`FSHW_RUN_TRIGGER=land`).
    | Land
    /// The daemon's first full scan after it started, and why it started (FSHW-1). Only
    /// a cold start has a cause: a warm run's record cannot carry one.
    | ColdStart of cause: DaemonLifecycle.StartCause
    /// A full scan someone asked for (`fshw scan`).
    | ForcedScan

module Trigger =
    let token (trigger: Trigger) : string =
        match trigger with
        | Trigger.Edit -> "edit"
        | Trigger.Check -> "check"
        | Trigger.Gate -> "gate"
        | Trigger.Land -> "land"
        | Trigger.ColdStart _ -> "cold-start"
        | Trigger.ForcedScan -> "forced-scan"

    /// A trigger named by its token alone. `cold-start` is not one: its cause is read
    /// beside it (`startCause` in a record), and a caller cannot name its run a daemon's
    /// cold start.
    let tryParse (token: string) : Trigger option =
        match token with
        | "edit" -> Some Trigger.Edit
        | "check" -> Some Trigger.Check
        | "gate" -> Some Trigger.Gate
        | "land" -> Some Trigger.Land
        | "forced-scan" -> Some Trigger.ForcedScan
        | _ -> None

    /// The variable a caller names its run's trigger in (`gate`, `land`, ...).
    [<Literal>]
    let EnvVar = "FSHW_RUN_TRIGGER"

/// Why a red run was red, as a class a week of runs can be counted by.
[<RequireQualifiedAccess>]
type FailureClass =
    | CompileError
    | TestFailure
    /// A test project ran past its timeout.
    | Timeout
    /// A process was killed for memory (exit 137, or the OS said so).
    | OutOfMemory
    /// A configured `beforeRun`/`afterRun` hook failed.
    | HookFailure
    /// The checker faulted (an FCS internal error): no finding about the code.
    | CheckerFault
    /// A failing plugin or diagnostic none of the above describes.
    | Unclassified

module FailureClass =
    let token (failure: FailureClass) : string =
        match failure with
        | FailureClass.CompileError -> "compile-error"
        | FailureClass.TestFailure -> "test-failure"
        | FailureClass.Timeout -> "timeout"
        | FailureClass.OutOfMemory -> "oom"
        | FailureClass.HookFailure -> "hook-failure"
        | FailureClass.CheckerFault -> "checker-fault"
        | FailureClass.Unclassified -> "unclassified"

    let tryParse (token: string) : FailureClass option =
        match token with
        | "compile-error" -> Some FailureClass.CompileError
        | "test-failure" -> Some FailureClass.TestFailure
        | "timeout" -> Some FailureClass.Timeout
        | "oom" -> Some FailureClass.OutOfMemory
        | "hook-failure" -> Some FailureClass.HookFailure
        | "checker-fault" -> Some FailureClass.CheckerFault
        | "unclassified" -> Some FailureClass.Unclassified
        | _ -> None

/// How a run that reached its finalizer ended.
[<RequireQualifiedAccess>]
type Outcome =
    | Green
    /// `phase` is the plugin or stage the failure came from (`build`, `test-prune`, `fcs`).
    | Red of phase: string * failure: FailureClass
    | Incomplete of reason: string
    | ModelUnavailable of reason: string
    /// A signal ended the run; the exit code the process returned.
    | Signalled of exitCode: int
    /// The run threw before it could finish.
    | Errored of message: string

/// Wall time spent waiting before the run could work.
type QueueWait =
    {
        /// The run-level `beforeRun` hook: where a consumer takes its gate slot.
        BeforeRunMs: int64
        /// What the caller says it waited before it started fshw (`FSHW_QUEUE_WAIT_MS`,
        /// e.g. a heavy-run admission). `None` when the caller did not say.
        CallerMs: int64 option
    }

module QueueWait =
    /// The variable a caller reports its own wait in, in milliseconds.
    [<Literal>]
    let CallerEnvVar = "FSHW_QUEUE_WAIT_MS"

    /// The caller's reported wait. Not a non-negative integer is not a report.
    let callerOf (getEnv: string -> string) : int64 option =
        match getEnv CallerEnvVar with
        | null -> None
        | text ->
            match Int64.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, ms -> Some ms
            | false, _ -> None

/// The wall time one phase scope covered in a run: the union of its intervals, so
/// overlapping intervals of one scope are not counted twice.
type PhaseTime = { Scope: string; Ms: int64 }

/// One test project's execution in a run, from its profile (`<Project>.profile.jsonl`).
type ProjectRun =
    {
        Project: string
        WallMs: int64
        /// CPU time of the host's process tree. `None` when the OS would not say.
        CpuMs: float option
        /// Largest resident size the host's process tree was sampled at. `None` when no
        /// sample read one.
        PeakRssBytes: int64 option
        /// `passed`, `failed`, `timed-out`, ... as the profile's `end` line says.
        Result: string
    }

/// What the run's tests covered.
[<RequireQualifiedAccess>]
type TestScope =
    | Full of projects: int
    | ImpactFiltered of ranProjects: int * totalProjects: int
    | NoTests of reason: string
    | Unknown of reason: string

/// The tests a run executed and the evidence it reused instead.
type TestCounts =
    {
        Scope: TestScope
        /// Tests this run's own executions reported.
        Executed: int
        /// Suites this run launched.
        SuitesExecuted: int
        /// Suites answered from filed evidence instead of launched: the test cache's hits.
        SuitesReused: int
    }

/// A run that reached its finalizer.
type FinishedRun =
    {
        RunId: string
        Workspace: string
        /// The machine the run ran on (`Environment.MachineName`), as a killed run's claim names it.
        Host: string
        Trigger: Trigger
        /// The verb that ran (`check`, `confirm`, `scan`, a plugin name for an edit run).
        Command: string
        StartedAt: DateTime
        EndedAt: DateTime
        Queue: QueueWait
        Phases: PhaseTime list
        Projects: ProjectRun list
        Tests: TestCounts
        /// The changed files that started the run's test selection.
        /// The builds that ended inside the run: restore and each project's compile.
        Builds: BuildTimings.BuildTiming list
        FilesChanged: int
        Outcome: Outcome
    }

/// A run whose process died without answering: SIGKILL, an OOM kill, power loss.
type KilledRun =
    {
        RunId: string
        Workspace: string
        Command: string
        StartedAt: DateTime
        /// When a later invocation found the run's claim with its process gone.
        FoundAt: DateTime
        Pid: int
        Host: string
    }

[<RequireQualifiedAccess>]
type RunRecord =
    | Finished of FinishedRun
    | Killed of KilledRun

module RunRecord =
    let runId (record: RunRecord) : string =
        match record with
        | RunRecord.Finished r -> r.RunId
        | RunRecord.Killed r -> r.RunId

    let startedAt (record: RunRecord) : DateTime =
        match record with
        | RunRecord.Finished r -> r.StartedAt
        | RunRecord.Killed r -> r.StartedAt

/// The union of `[start, start + elapsed)` intervals per scope, in milliseconds, largest
/// first. Spans of one scope overlap when a plugin ran twice and a later run superseded
/// the first; summing them would count the same wall time twice.
let phasesOf (spans: (string * int64 * int64) list) : PhaseTime list =
    spans
    |> List.filter (fun (_, _, elapsed) -> elapsed > 0L)
    |> List.groupBy (fun (scope, _, _) -> scope)
    |> List.map (fun (scope, intervals) ->
        let covered, _ =
            intervals
            |> List.map (fun (_, start, elapsed) -> start, start + elapsed)
            |> List.sortBy fst
            |> List.fold
                (fun (total, reach) (start, stop) ->
                    let from = max start reach
                    (if stop > from then total + (stop - from) else total), max reach stop)
                (0L, Int64.MinValue)

        { Scope = scope; Ms = covered })
    |> List.sortBy (fun p -> -p.Ms, p.Scope)

let private iso (at: DateTime) : string =
    at.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)

let private outcomeNode (outcome: Outcome) : JsonObject =
    let node = JsonObject()

    let set (key: string) (value: JsonNode) = node[key] <- value

    match outcome with
    | Outcome.Green -> set "result" (JsonValue.Create "green")
    | Outcome.Red(phase, failure) ->
        set "result" (JsonValue.Create "red")
        set "phase" (JsonValue.Create phase)
        set "class" (JsonValue.Create(FailureClass.token failure))
    | Outcome.Incomplete reason ->
        set "result" (JsonValue.Create "incomplete")
        set "reason" (JsonValue.Create reason)
    | Outcome.ModelUnavailable reason ->
        set "result" (JsonValue.Create "model-unavailable")
        set "reason" (JsonValue.Create reason)
    | Outcome.Signalled code ->
        set "result" (JsonValue.Create "signalled")
        set "exitCode" (JsonValue.Create code)
    | Outcome.Errored message ->
        set "result" (JsonValue.Create "errored")
        set "reason" (JsonValue.Create message)

    node

let private scopeNode (scope: TestScope) : JsonObject =
    let node = JsonObject()

    match scope with
    | TestScope.Full projects ->
        node["kind"] <- JsonValue.Create "full"
        node["ranProjects"] <- JsonValue.Create projects
        node["totalProjects"] <- JsonValue.Create projects
    | TestScope.ImpactFiltered(ran, total) ->
        node["kind"] <- JsonValue.Create "impact-filtered"
        node["ranProjects"] <- JsonValue.Create ran
        node["totalProjects"] <- JsonValue.Create total
    | TestScope.NoTests reason ->
        node["kind"] <- JsonValue.Create "no-tests"
        node["reason"] <- JsonValue.Create reason
    | TestScope.Unknown reason ->
        node["kind"] <- JsonValue.Create "unknown"
        node["reason"] <- JsonValue.Create reason

    node

let private optionNode (value: 'T option) : JsonNode =
    match value with
    | Some v -> JsonValue.Create v :> JsonNode
    | None -> null

/// Render one record as a single JSON line (no trailing newline).
let toJsonLine (record: RunRecord) : string =
    let node = JsonObject()
    node["schema"] <- JsonValue.Create Schema

    match record with
    | RunRecord.Finished r ->
        node["kind"] <- JsonValue.Create "finished"
        node["runId"] <- JsonValue.Create r.RunId
        node["workspace"] <- JsonValue.Create r.Workspace
        node["host"] <- JsonValue.Create r.Host
        node["trigger"] <- JsonValue.Create(Trigger.token r.Trigger)

        match r.Trigger with
        | Trigger.ColdStart cause -> node["startCause"] <- DaemonLifecycle.StartCause.toJson cause
        | Trigger.Edit
        | Trigger.Check
        | Trigger.Gate
        | Trigger.Land
        | Trigger.ForcedScan -> ()

        node["command"] <- JsonValue.Create r.Command
        node["startedAt"] <- JsonValue.Create(iso r.StartedAt)
        node["endedAt"] <- JsonValue.Create(iso r.EndedAt)
        node["wallMs"] <- JsonValue.Create(int64 (r.EndedAt - r.StartedAt).TotalMilliseconds)

        node["queue"] <-
            JsonObject(
                [ Collections.Generic.KeyValuePair("beforeRunMs", JsonValue.Create r.Queue.BeforeRunMs :> JsonNode)
                  Collections.Generic.KeyValuePair("callerMs", optionNode r.Queue.CallerMs) ]
            )

        node["phases"] <-
            JsonArray(
                r.Phases
                |> List.map (fun p ->
                    JsonObject(
                        [ Collections.Generic.KeyValuePair("scope", JsonValue.Create p.Scope :> JsonNode)
                          Collections.Generic.KeyValuePair("ms", JsonValue.Create p.Ms :> JsonNode) ]
                    )
                    :> JsonNode)
                |> Array.ofList
            )

        node["projects"] <-
            JsonArray(
                r.Projects
                |> List.map (fun p ->
                    JsonObject(
                        [ Collections.Generic.KeyValuePair("project", JsonValue.Create p.Project :> JsonNode)
                          Collections.Generic.KeyValuePair("wallMs", JsonValue.Create p.WallMs :> JsonNode)
                          Collections.Generic.KeyValuePair("cpuMs", optionNode p.CpuMs)
                          Collections.Generic.KeyValuePair("peakRssBytes", optionNode p.PeakRssBytes)
                          Collections.Generic.KeyValuePair("result", JsonValue.Create p.Result :> JsonNode) ]
                    )
                    :> JsonNode)
                |> Array.ofList
            )

        let tests = JsonObject()
        tests["scope"] <- scopeNode r.Tests.Scope
        tests["executed"] <- JsonValue.Create r.Tests.Executed
        tests["suitesExecuted"] <- JsonValue.Create r.Tests.SuitesExecuted
        tests["suitesReused"] <- JsonValue.Create r.Tests.SuitesReused
        node["tests"] <- tests

        node["builds"] <-
            JsonArray(
                r.Builds
                |> List.map (fun b -> BuildTimings.toJson b :> JsonNode)
                |> Array.ofList
            )

        node["filesChanged"] <- JsonValue.Create r.FilesChanged
        node["outcome"] <- outcomeNode r.Outcome
    | RunRecord.Killed r ->
        node["kind"] <- JsonValue.Create "killed"
        node["runId"] <- JsonValue.Create r.RunId
        node["workspace"] <- JsonValue.Create r.Workspace
        node["command"] <- JsonValue.Create r.Command
        node["startedAt"] <- JsonValue.Create(iso r.StartedAt)
        node["foundAt"] <- JsonValue.Create(iso r.FoundAt)
        node["pid"] <- JsonValue.Create r.Pid
        node["host"] <- JsonValue.Create r.Host

    node.ToJsonString()

// The reader is all-or-nothing per line: a missing or mistyped key throws inside
// `tryParseLine` and the line is dropped, so a half-written last line (the writer was
// killed mid-append) or a line of another schema never becomes half a record.

let private str (node: JsonNode) (key: string) : string = node[key].GetValue<string>()
let private int64Of (node: JsonNode) (key: string) : int64 = node[key].GetValue<int64>()
let private intOf (node: JsonNode) (key: string) : int = node[key].GetValue<int>()

let private optional (node: JsonNode) (key: string) (read: JsonNode -> 'T) : 'T option =
    match node[key] with
    | null -> None
    | value -> Some(read value)

let private timeOf (node: JsonNode) (key: string) : DateTime =
    DateTime.Parse(str node key, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)

let private parseOutcome (node: JsonNode) : Outcome =
    match str node "result" with
    | "green" -> Outcome.Green
    | "red" ->
        let failure =
            FailureClass.tryParse (str node "class")
            |> Option.defaultWith (fun () -> failwith "unknown failure class")

        Outcome.Red(str node "phase", failure)
    | "incomplete" -> Outcome.Incomplete(str node "reason")
    | "model-unavailable" -> Outcome.ModelUnavailable(str node "reason")
    | "signalled" -> Outcome.Signalled(intOf node "exitCode")
    | "errored" -> Outcome.Errored(str node "reason")
    | other -> failwith $"unknown result %s{other}"

let private parseScope (node: JsonNode) : TestScope =
    match str node "kind" with
    | "full" -> TestScope.Full(intOf node "ranProjects")
    | "impact-filtered" -> TestScope.ImpactFiltered(intOf node "ranProjects", intOf node "totalProjects")
    | "no-tests" -> TestScope.NoTests(str node "reason")
    | "unknown" -> TestScope.Unknown(str node "reason")
    | other -> failwith $"unknown scope %s{other}"

let private parseFinished (node: JsonNode) : FinishedRun =
    let trigger =
        match str node "trigger" with
        | "cold-start" ->
            // A cold start recorded before FSHW-1 named no cause.
            optional node "startCause" DaemonLifecycle.StartCause.ofJson
            |> Option.defaultValue DaemonLifecycle.StartCause.Unrecorded
            |> Trigger.ColdStart
        | token ->
            Trigger.tryParse token
            |> Option.defaultWith (fun () -> failwith "unknown trigger")

    let queue = node["queue"]
    let tests = node["tests"]

    { RunId = str node "runId"
      Workspace = str node "workspace"
      Host = str node "host"
      Trigger = trigger
      Command = str node "command"
      StartedAt = timeOf node "startedAt"
      EndedAt = timeOf node "endedAt"
      Queue =
        { BeforeRunMs = int64Of queue "beforeRunMs"
          CallerMs = optional queue "callerMs" (fun v -> v.GetValue<int64>()) }
      Phases =
        node["phases"].AsArray()
        |> Seq.map (fun p ->
            { Scope = str p "scope"
              Ms = int64Of p "ms" })
        |> List.ofSeq
      Projects =
        node["projects"].AsArray()
        |> Seq.map (fun p ->
            { Project = str p "project"
              WallMs = int64Of p "wallMs"
              CpuMs = optional p "cpuMs" (fun v -> v.GetValue<float>())
              PeakRssBytes = optional p "peakRssBytes" (fun v -> v.GetValue<int64>())
              Result = str p "result" })
        |> List.ofSeq
      Tests =
        { Scope = parseScope tests["scope"]
          Executed = intOf tests "executed"
          SuitesExecuted = intOf tests "suitesExecuted"
          SuitesReused = intOf tests "suitesReused" }
      Builds = node["builds"].AsArray() |> Seq.map BuildTimings.ofJson |> List.ofSeq
      FilesChanged = intOf node "filesChanged"
      Outcome = parseOutcome node["outcome"] }

let private parseKilled (node: JsonNode) : KilledRun =
    { RunId = str node "runId"
      Workspace = str node "workspace"
      Command = str node "command"
      StartedAt = timeOf node "startedAt"
      FoundAt = timeOf node "foundAt"
      Pid = intOf node "pid"
      Host = str node "host" }

/// Parse one line. `None` for a blank line, malformed JSON, another schema, or a record
/// missing a field.
// MGA-ERROR-REPORT-001:ok — a malformed line is a normal input here (a writer killed
// mid-append leaves one), reported as `None`; the caller keeps the rest of the file.
let tryParseLine (line: string) : RunRecord option =
    if String.IsNullOrWhiteSpace line then
        None
    else
        try
            match JsonNode.Parse line with
            | null -> None
            | node when str node "schema" <> Schema -> None
            | node ->
                match str node "kind" with
                | "finished" -> Some(RunRecord.Finished(parseFinished node))
                | "killed" -> Some(RunRecord.Killed(parseKilled node))
                | _ -> None
        with _ ->
            None

/// Parse a whole file's text, dropping lines that do not parse.
let parseAll (text: string) : RunRecord list =
    text.Split('\n') |> Array.toList |> List.choose tryParseLine

/// Every record in `path`, oldest first. A missing file is no runs yet.
// MGA-ERROR-REPORT-001:ok — an unreadable record file reads as no records: the file is
// measurement, and its reader (`fshw runs`) says how many it found.
let read (path: string) : RunRecord list =
    try
        if File.Exists path then
            parseAll (File.ReadAllText path)
        else
            []
    with
    | :? IOException
    | :? UnauthorizedAccessException -> []

/// Append one record to `path`, creating the directory. One write of one line, so
/// concurrent writers in one workspace interleave whole lines. Returns the failure
/// rather than throwing: a run must not fail because its record could not be written.
// MGA-ERROR-REPORT-001:ok — the failure is the returned `Error`; measurement is never
// load-bearing for a verdict.
let tryAppend (path: string) (record: RunRecord) : Result<unit, string> =
    try
        match Path.GetDirectoryName path with
        | null
        | "" -> ()
        | dir -> Directory.CreateDirectory dir |> ignore

        File.AppendAllText(path, toJsonLine record + "\n")
        Ok()
    with
    | :? IOException as ex -> Error ex.Message
    | :? UnauthorizedAccessException as ex -> Error ex.Message

/// The records started at or after `since`, oldest first.
let since (cutoff: DateTime) (records: RunRecord list) : RunRecord list =
    records
    |> List.filter (fun r -> (RunRecord.startedAt r).ToUniversalTime() >= cutoff.ToUniversalTime())

// ---------------------------------------------------------------------------------------
// The daemon's own runs: scans, and edit runs outside any check
// ---------------------------------------------------------------------------------------

/// The plugins whose runs are build and test runs: an edit run is recorded for these
/// only. The analyzers and lint plugins report a terminal status per file, and their time
/// is in a check's phases when a check waits on them.
let EditRunPlugins: Set<string> = set [ "build"; "test-prune" ]

let private noTests (reason: string) : TestCounts =
    { Scope = TestScope.NoTests reason
      Executed = 0
      SuitesExecuted = 0
      SuitesReused = 0 }

/// How a plugin run's error classes: a SIGKILLed host is memory; otherwise by plugin.
let pluginFailure (plugin: string) (error: string) : FailureClass =
    if error.Contains("(exit 137)", StringComparison.Ordinal) then
        FailureClass.OutOfMemory
    else
        match plugin with
        | "build" -> FailureClass.CompileError
        | "test-prune" -> FailureClass.TestFailure
        | _ -> FailureClass.Unclassified

/// A plugin run's outcome in the record's terms.
let pluginOutcome (plugin: string) (outcome: FsHotWatch.Events.RunOutcome) : Outcome =
    match outcome with
    | FsHotWatch.Events.CompletedRun -> Outcome.Green
    | FsHotWatch.Events.VerifiedNothing detail -> Outcome.Incomplete detail
    | FsHotWatch.Events.FailedRun error -> Outcome.Red(plugin, pluginFailure plugin error)
    | FsHotWatch.Events.TimedOut _ -> Outcome.Red(plugin, FailureClass.Timeout)

/// When a plugin's status transition ends a run.
///
/// A run is the interval from `Running` to a terminal status. A terminal with no `Running`
/// before it is an answer, not a run: one checked file's symbol analysis, or a cached result
/// replayed. A replay's verdict carries the duration of the work it replays, so counting it
/// recorded that time again for every unchanged file of every scan (FSHW-67).
module PluginRunInterval =
    open FsHotWatch.Events

    /// The run `status` ends, as its start, end and outcome.
    let ended (previous: PluginStatus option) (status: PluginStatus) : (DateTime * DateTime * RunOutcome) option =
        match previous, status with
        | Some(Running since), Completed(at, verdict) -> Some(since, at, RunOutcome.ofCompletedVerdict verdict)
        | Some(Running since), Failed(error, at, _) -> Some(since, at, FailedRun error)
        | (None | Some(Idle | Completed _ | Failed _)), (Completed _ | Failed _)
        | _, (Idle | Running _) -> None

/// One plugin's run that a watcher event started and no check was waiting on. Its tests,
/// if it ran any, are in its `.fshw/test-runs/` directory; the record keeps its time and
/// outcome.
let editRun
    (runId: string)
    (workspace: string)
    (host: string)
    (plugin: string)
    (startedAt: DateTime)
    (endedAt: DateTime)
    (outcome: FsHotWatch.Events.RunOutcome)
    (builds: BuildTimings.BuildTiming list)
    : FinishedRun =
    { RunId = runId
      Workspace = workspace
      Host = host
      Trigger = Trigger.Edit
      Command = plugin
      StartedAt = startedAt
      EndedAt = endedAt
      Queue = { BeforeRunMs = 0L; CallerMs = None }
      Phases =
        [ { Scope = "plugin." + plugin
            Ms = max 0L (int64 (endedAt - startedAt).TotalMilliseconds) } ]
      Projects = []
      Tests =
        { Scope = TestScope.Unknown "an edit run's tests are in its .fshw/test-runs directory"
          Executed = 0
          SuitesExecuted = 0
          SuitesReused = 0 }
      Builds = builds
      FilesChanged = 0
      Outcome = pluginOutcome plugin outcome }

/// Which scan a scan record is for.
[<RequireQualifiedAccess>]
type ScanTrigger =
    /// The daemon's first, and why the daemon started.
    | Cold of DaemonLifecycle.StartCause
    /// One someone asked for.
    | Forced

/// One full scan: the daemon's first (`Cold`) or a requested one. Green when it checked
/// every registered file; else incomplete, saying how many it did not.
let scanRun
    (runId: string)
    (workspace: string)
    (host: string)
    (scan: ScanTrigger)
    (startedAt: DateTime)
    (endedAt: DateTime)
    (filesUnchecked: int)
    (filesSkipped: int)
    : FinishedRun =
    { RunId = runId
      Workspace = workspace
      Host = host
      Trigger =
        match scan with
        | ScanTrigger.Cold cause -> Trigger.ColdStart cause
        | ScanTrigger.Forced -> Trigger.ForcedScan
      Command = "scan"
      StartedAt = startedAt
      EndedAt = endedAt
      Queue = { BeforeRunMs = 0L; CallerMs = None }
      Phases =
        [ { Scope = "daemon.scan"
            Ms = max 0L (int64 (endedAt - startedAt).TotalMilliseconds) } ]
      Projects = []
      Tests = noTests "a scan runs no tests"
      Builds = []
      FilesChanged = 0
      Outcome =
        if filesUnchecked = 0 && filesSkipped = 0 then
            Outcome.Green
        else
            Outcome.Incomplete $"%d{filesUnchecked} file(s) unchecked, %d{filesSkipped} skipped" }

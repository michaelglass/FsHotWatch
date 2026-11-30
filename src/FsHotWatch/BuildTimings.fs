/// Where each build's time went, project by project: its restore and each project's
/// compile (`CoreCompile`), read from the binary log the build plugin attaches to every
/// dotnet build (AUTOMATION-2043, ADR-083). One line per build in
/// `<repoRoot>/.fshw/build-timings.jsonl`; a run record carries the builds that ended
/// inside it.
///
/// Read IN PROCESS with MSBuild's own replay source, the SDK's `Microsoft.Build` this
/// project already compiles against (`OptionsInputs`). Replaying the log to text instead
/// cost 1.9 s and 114 MB for a 54 s build; the in-process read costs about 100 ms, and the
/// project times in MSBuild's performance summary are inclusive of the projects each waits
/// on, so they cannot say what one project's compile cost.
module FsHotWatch.BuildTimings

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text.Json.Nodes

/// One project's compile in one build.
type ProjectCompile = { Project: string; Ms: int64 }

/// One build: when it ended, its restore, and each compiled project, longest first.
type BuildTiming =
    {
        EndedAt: DateTime
        /// The `Restore` target's time; `None` when the build ran no restore.
        RestoreMs: int64 option
        Compile: ProjectCompile list
    }

/// Path of the build timing file for a repository.
let recordPath (repoRoot: string) : string =
    Path.Combine(repoRoot, ".fshw", "build-timings.jsonl")

/// One finished target: its name, its project file and how long it ran.
type TargetRun =
    { Target: string
      ProjectFile: string
      Ms: float }

/// The build's timing from its finished targets: `Restore` summed, `CoreCompile` summed
/// per project, longest first.
let timingOf (endedAt: DateTime) (targets: TargetRun list) : BuildTiming =
    let restores =
        targets |> List.filter (fun t -> t.Target = "Restore") |> List.map _.Ms

    { EndedAt = endedAt
      RestoreMs =
        match restores with
        | [] -> None
        | ms -> Some(int64 (List.sum ms))
      Compile =
        targets
        |> List.filter (fun t -> t.Target = "CoreCompile")
        |> List.groupBy (fun t -> Path.GetFileNameWithoutExtension t.ProjectFile)
        |> List.map (fun (project, runs) ->
            { Project = project
              Ms = int64 (runs |> List.sumBy _.Ms) })
        |> List.sortBy (fun p -> -p.Ms, p.Project) }

/// Every finished target in one binary log, paired with its start by its build event
/// context, through MSBuild's own replay source. The only code here that touches MSBuild:
/// not inlined, so a process with no loadable MSBuild fails in this call, inside the
/// caller's `try`, and not when the caller is compiled.
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private replayTargets (binlog: string) : TargetRun list =
    let source = Microsoft.Build.Logging.BinaryLogReplayEventSource()
    let started = Dictionary<struct (int * int * int), DateTime>()
    let finished = ResizeArray<TargetRun>()

    let key (context: Microsoft.Build.Framework.BuildEventContext) =
        struct (context.NodeId, context.ProjectInstanceId, context.TargetId)

    source.TargetStarted.Add(fun e -> started[key e.BuildEventContext] <- e.Timestamp)

    source.TargetFinished.Add(fun e ->
        match started.TryGetValue(key e.BuildEventContext) with
        | true, at ->
            finished.Add
                { Target = e.TargetName
                  ProjectFile = e.ProjectFile
                  Ms = (e.Timestamp - at).TotalMilliseconds }
        | false, _ -> ())

    source.Replay binlog
    List.ofSeq finished

/// The timing of one binary log (`timingOf` over `replayTargets`).
// MGA-ERROR-REPORT-001:ok — a log MSBuild could not replay (truncated by a kill, written
// by another MSBuild, or no MSBuild loadable in this process) is a returned `Error`: the
// timing is measurement, and its absence must never fail the build it describes.
let ofBinlog (endedAt: DateTime) (binlog: string) : Result<BuildTiming, string> =
    try
        Ok(timingOf endedAt (replayTargets binlog))
    with ex ->
        Error $"%s{Path.GetFileName binlog}: %s{ex.GetType().Name}: %s{ex.Message}"

/// One build made of several MSBuild invocations (a `buildTemplate` build, a nested
/// `dotnet build`): restores and per-project compiles summed.
let combine (endedAt: DateTime) (timings: BuildTiming list) : BuildTiming =
    { EndedAt = endedAt
      RestoreMs =
        match timings |> List.choose _.RestoreMs with
        | [] -> None
        | restores -> Some(List.sum restores)
      Compile =
        timings
        |> List.collect _.Compile
        |> List.groupBy _.Project
        |> List.map (fun (project, parts) ->
            { Project = project
              Ms = parts |> List.sumBy _.Ms })
        |> List.sortBy (fun p -> -p.Ms, p.Project) }

/// The JSON object of one build.
let toJson (timing: BuildTiming) : JsonObject =
    let node = JsonObject()
    node["endedAt"] <- JsonValue.Create(timing.EndedAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture))

    node["restoreMs"] <-
        match timing.RestoreMs with
        | Some ms -> JsonValue.Create ms :> JsonNode
        | None -> null

    node["compile"] <-
        JsonArray(
            timing.Compile
            |> List.map (fun p ->
                let o = JsonObject()
                o["project"] <- JsonValue.Create p.Project
                o["ms"] <- JsonValue.Create p.Ms
                o :> JsonNode)
            |> Array.ofList
        )

    node

/// Parse one build's object; throws on a missing or mistyped key (the callers catch).
let ofJson (node: JsonNode) : BuildTiming =
    { EndedAt =
        DateTime.Parse(node["endedAt"].GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
      RestoreMs =
        match node["restoreMs"] with
        | null -> None
        | value -> Some(value.GetValue<int64>())
      Compile =
        node["compile"].AsArray()
        |> Seq.map (fun p ->
            { Project = p["project"].GetValue<string>()
              Ms = p["ms"].GetValue<int64>() })
        |> List.ofSeq }

/// Append one build to `path`. Returns the failure rather than throwing.
// MGA-ERROR-REPORT-001:ok — the failure is the returned `Error`; measurement never fails
// the build it describes.
let tryAppend (path: string) (timing: BuildTiming) : Result<unit, string> =
    try
        match Path.GetDirectoryName path with
        | null
        | "" -> ()
        | dir -> Directory.CreateDirectory dir |> ignore

        File.AppendAllText(path, (toJson timing).ToJsonString() + "\n")
        Ok()
    with
    | :? IOException as ex -> Error ex.Message
    | :? UnauthorizedAccessException as ex -> Error ex.Message

/// How much of the end of the file a reader of recent builds reads: the file is
/// append-only and a run asks only for the builds inside it.
[<Literal>]
let TailBytes = 262_144L

/// The builds in the last `TailBytes` of `path` that ended in `[from, until]`, oldest
/// first. A missing or unreadable file, and any line that does not parse, is no build.
// MGA-ERROR-REPORT-001:ok — an unreadable timing file reads as no builds: the record that
// asks says only what it found.
let within (path: string) (from: DateTime) (until: DateTime) : BuildTiming list =
    try
        if not (File.Exists path) then
            []
        else
            use stream =
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)

            let start = max 0L (stream.Length - TailBytes)
            stream.Seek(start, SeekOrigin.Begin) |> ignore
            use reader = new StreamReader(stream)
            let text = reader.ReadToEnd()

            // A seek into the middle of the file lands mid-line: that first piece is not a line.
            let lines =
                text.Split('\n')
                |> Array.toList
                |> fun all -> if start > 0L then List.tail all else all

            let fromUtc = from.ToUniversalTime()
            let untilUtc = until.ToUniversalTime()

            lines
            |> List.choose (fun line ->
                if String.IsNullOrWhiteSpace line then
                    None
                else
                    try
                        match JsonNode.Parse line with
                        | null -> None
                        | node -> Some(ofJson node)
                    with _ ->
                        None)
            |> List.filter (fun t ->
                let ended = t.EndedAt.ToUniversalTime()
                ended >= fromUtc && ended <= untilUtc)
    with
    | :? IOException
    | :? UnauthorizedAccessException -> []

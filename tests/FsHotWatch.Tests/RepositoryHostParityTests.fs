/// One scenario, run twice: once as a per-worktree daemon and once as the single session
/// of a repository host. Hosting subtracts a named set of process-wide behaviours and
/// must not change anything a consumer observes. So the two runs must agree on the
/// diagnostics and receipts, every plugin's status and last run, the sequence of status
/// transitions, the build, the test runs and their history, the full-suite baseline, the
/// coverage, and every file written under `.fshw`, except the fields `modeOwned` names.
///
/// Both runs use the same worktree path, one after the other, each with its own empty
/// shared cache, so a difference can only come from the mode. What differs between ANY
/// two runs (run ids, clocks, durations) is removed before comparing, and says so.
[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.LogGlobalCollectionName)>]
module FsHotWatch.Tests.RepositoryHostParityTests

// TransparentCompiler.CacheSizes is marked experimental; it is the checker's configuration.
#nowarn "57"

open System
open System.Collections.Concurrent
open System.IO
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.AttachHandshake
open FsHotWatch.Ipc
open FsHotWatch.RepositoryIdentity
open FsHotWatch.SessionRegistry
open FsHotWatch.SessionScope
open FsHotWatch.Tests.TestHelpers

/// What the modes may differ in, and nothing else:
///
/// - `host-session.json`: a hosted worktree records the host that serves it.
/// - `heartbeat`: a wall-clock beat, rewritten while work runs.
/// - `root-witness`: a token each daemon writes for itself (`VanishedRoot`).
/// - `scan-metrics.jsonl`'s process figures (memory, collections, spawn counts), its
///   checker's bootstrap counts, and `scope`: a host reports its own totals, and its
///   sessions share a checker.
///   Every other field of each record must agree.
/// - `runs.jsonl` and `build-timings.jsonl` (AUTOMATION-2043): wall times, ids and the
///   order asynchronous appends land in. Their presence is compared; what the runs
///   concluded is in the files compared byte for byte.
/// Where a hang's evidence goes: a place this process alone owns, which outlives the
/// worktree a test captures from (AUTOMATION-1775).
let private evidenceHome = FsHotWatch.TestRoots.TestRoot.freshPath "hang-evidence"

let private modeOwned =
    {| Files = set [ "host-session.json"; "heartbeat"; VanishedRoot.WitnessFile ]
       ScanMetricsFields =
        set
            [ "scope"
              "rssBytes"
              "managedBytes"
              "gen2Collections"
              "forcedGc"
              "sampledAt"
              "durationMs"
              "directSpawns"
              "helperSpawns"
              "fcsBootstrapStarts"
              "fcsBootstrapProjects" ] |}

let private inertWatcher: Daemon.Daemon.WatcherFactory =
    fun _ _ _ _ _ ->
        { Mode = Watcher.WatcherMode.NativeEvents
          Disposables = [] }

let private libProject =
    """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include="Lib.fs" /></ItemGroup></Project>"""

let private testProject =
    """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <IsPackable>false</IsPackable>
    <UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>
  </PropertyGroup>
  <ItemGroup><Compile Include="Tests.fs" /></ItemGroup>
  <ItemGroup><ProjectReference Include="../../src/Lib/Lib.fsproj" /></ItemGroup>
  <ItemGroup>
    <PackageReference Include="xunit.v3" Version="4.0.0" />
    <PackageReference Include="xunit.v3.mtp-v2" Version="4.0.0" />
    <PackageReference Include="Microsoft.Testing.Extensions.CodeCoverage" Version="18.9.0" />
  </ItemGroup>
</Project>"""

let private tests =
    """module LibTests

open Xunit

[<Fact>]
let ``add adds`` () = Assert.Equal(3, Lib.add 1 2)
"""

/// The scenario's configuration. Its commands start the test runtime's muxer, not the
/// `dotnet` on PATH, so the run's three-minute wait is the builds' and tests' own time, not
/// a heavy-run shim's queue wait on a loaded box (FSHW-24).
let private config =
    let dotnet = Text.Json.JsonSerializer.Serialize(dotnetMuxer ())

    $$"""{
  "build": { "command": {{dotnet}}, "args": "build --no-restore" },
  "format": false,
  "lint": true,
  "tests": {
    "projects": [
      {
        "project": "Lib.Tests",
        "command": {{dotnet}},
        "args": "run --project tests/Lib.Tests --no-build --",
        "filterTemplate": "--filter-class {classes}",
        "classJoin": " "
      }
    ]
  }
}"""

/// The projects whose `obj/` holds the restore's output.
let private restoredProjects = [ "src/Lib"; "tests/Lib.Tests" ]

/// Copy a restore's output (the top-level files of each project's `obj/`: the assets
/// file, the NuGet cache stamp, the generated props and targets) from `from` to `into`.
/// Only valid at the SAME path: those files name their project by absolute path, which
/// is why every mode reuses one worktree path. Build output under `obj/` is not copied,
/// so each mode still builds from nothing.
let private copyRestore (from: string) (into: string) =
    for project in restoredProjects do
        let source = Path.Combine(from, project, "obj")
        let target = Path.Combine(into, project, "obj")
        Directory.CreateDirectory target |> ignore

        for file in Directory.GetFiles source do
            File.Copy(file, Path.Combine(target, Path.GetFileName file), true)

/// A worktree with a library, an xUnit test project covering it, and every plugin
/// that runs, tests, and records coverage. Restores it unless a restore's output is
/// already in place (`copyRestore`), and says whether it did: a real restore is the
/// fixture's slowest and least bounded step under load, so each worktree path pays for
/// one. The configured build runs with `--no-restore`.
let private writeWorktree (root: string) : bool =
    let write (relative: string) (text: string) =
        let path = Path.Combine(root, relative)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, text)

    write "src/Lib/Lib.fsproj" libProject
    write "src/Lib/Lib.fs" "module Lib\nlet add a b = a + b\n"
    write "tests/Lib.Tests/Lib.Tests.fsproj" testProject
    write "tests/Lib.Tests/Tests.fs" tests
    write ".fshw.json" config

    write
        "Lib.slnx"
        """<Solution>
  <Project Path="src/Lib/Lib.fsproj" />
  <Project Path="tests/Lib.Tests/Lib.Tests.fsproj" />
</Solution>"""

    let fsproj = Path.Combine(root, "tests", "Lib.Tests", "Lib.Tests.fsproj")

    if File.Exists(Path.Combine(root, "tests", "Lib.Tests", "obj", "project.assets.json")) then
        false
    else

        // Normal verbosity: a restore that stalls says in its tail which step it stalled in.
        // The test runtime's muxer, so the bound is the restore's own run time, not a
        // heavy-run shim's queue wait (FSHW-24).
        match
            ProcessHelper.runProcess
                (dotnetMuxer ())
                $"restore \"%s{fsproj}\" --verbosity normal"
                root
                []
                (ProcessHelper.ProcessBounds.silent (TimeSpan.FromMinutes 3.0))
        with
        | ProcessHelper.Succeeded _ -> true
        | ProcessHelper.TimedOut _ as timedOut ->
            let evidence = HangEvidence.capture evidenceHome "restore" [ root ]
            failwith $"restore failed: %A{timedOut} — evidence captured in %s{evidence}"
        | other -> failwith $"restore failed: %A{other}"

/// Build the worktree's daemon as the CLI does: its configuration, its plugins.
let private build
    (hosting: DaemonHosting.Hosting)
    (checker: FSharp.Compiler.CodeAnalysis.FSharpChecker)
    (transitions: ConcurrentQueue<string * string>)
    (root: string)
    =
    let config = Cli.DaemonConfig.loadConfig root

    let daemon =
        Daemon.Daemon.createWithWatcherFactory
            checker
            root
            { watchingDaemonOptions with
                ExcludePatterns = config.Exclude
                Hosting = hosting }
            inertWatcher

    daemon.Host.OnStatusChanged.Add(fun (name, status) ->
        let tag =
            match status with
            | Events.Idle -> "idle"
            | Events.Running _ -> "running"
            | Events.Completed _ -> "completed"
            | Events.Failed _ -> "failed"

        transitions.Enqueue(name, tag))

    Cli.DaemonConfig.registerPlugins daemon root config
    daemon

type private KeyInputs = (string * Map<string, string>) list

/// What each task-cache entry under `root`'s state was keyed on: the entry's name
/// without its key hash, and the labelled input digests it records (`keyInputs`). An
/// entry's name carries only a hash of its key, so two modes that key one tree
/// differently show up in `StateFiles` as a pair of opaque hashes; compared through
/// this, they name the input. test-prune's whole-run entry is left out, as in
/// `observe`: whether it is written is interleaving, not mode.
let private keyInputsOf (root: string) : KeyInputs =
    let tasks = Path.Combine(FsHwPaths.root root, "cache", "tasks")

    if Directory.Exists tasks then
        allFilesUnder "*.json" tasks
        |> Array.ofList
        |> Array.map (fun f ->
            let name = Path.GetFileNameWithoutExtension f

            let inputs =
                match JsonNode.Parse(File.ReadAllText f)["keyInputs"] with
                | null -> Map.empty
                | node ->
                    node.AsObject()
                    |> Seq.map (fun kv -> kv.Key, kv.Value.GetValue<string>())
                    |> Map.ofSeq

            name.Substring(0, name.LastIndexOf '@'), inputs)
        |> Array.filter (fun (entry, _) -> entry <> "test-prune")
        |> Array.sort
        |> List.ofArray
    else
        []

/// What `drive` saw: each settle point's statuses, and the key inputs at the first.
type private Driven =
    { Phases: (string * string * bool) list list
      FirstKeyInputs: KeyInputs }

/// The scenario: settle the first scan (build, tests, coverage), make an edit the tests
/// cover, settle again. Returns, for each settle point, every plugin's status there and
/// whether it ran in the phase that led to it.
let private drive
    (root: string)
    (config: DaemonRpcConfig)
    (generation: unit -> int64)
    (transitions: ConcurrentQueue<string * string>)
    =
    let settle () =
        HangEvidence.onExpiry evidenceHome "settle" (fun () -> [ root ]) (fun () ->
            (config.WaitForAllTerminal(TimeSpan.FromMinutes 3.0)).Wait())

    let mutable seen = 0

    let snapshot () =
        let all = transitions.ToArray()
        let phase = all[seen..]
        seen <- all.Length

        let ran =
            phase
            |> Array.filter (fun (_, tag) -> tag = "running")
            |> Array.map fst
            |> Set.ofArray

        config.Host.GetAllStatuses()
        |> Map.toList
        |> List.map (fun (name, status) ->
            let tag =
                match status with
                | Events.Idle -> "idle"
                | Events.Running _ -> "running"
                | Events.Completed _ -> "completed"
                | Events.Failed _ -> "failed"

            name, tag, ran.Contains name)

    config.WaitForScanGeneration(0L).Wait()
    settle ()
    let first = snapshot ()
    // The store keeps one entry per plugin and file, so the edit's re-key replaces the
    // first: what the first keys were made of is read before it.
    let firstKeyInputs = keyInputsOf root
    File.WriteAllText(Path.Combine(root, "src", "Lib", "Lib.fs"), "module Lib\nlet add a b = b + a\n")
    let before = generation ()
    config.RequestScan None
    config.WaitForScanGeneration(before).Wait()
    settle ()

    { Phases = [ first; snapshot () ]
      FirstKeyInputs = firstKeyInputs }

/// Everything a consumer observes, with this worktree's root spelled `<root>`.
let private observe (root: string) (config: DaemonRpcConfig) (driven: Driven) =
    // Error files are named after the path they report, with `/` spelled `-`.
    let normalize (text: string) =
        text.Replace(root, "<root>").Replace(root.Replace('/', '-'), "<root>")

    let diagnostics = JsonNode.Parse(DaemonRpcTarget(config).GetDiagnostics "")

    let text (node: JsonNode) =
        match node with
        | null -> "null"
        | n -> normalize (n.ToJsonString())

    let statuses =
        diagnostics["statuses"].AsObject()
        |> Seq.map (fun kv ->
            let s = kv.Value

            let lastRun =
                match s["lastRun"] with
                | null -> "none"
                | run ->
                    let outcome = run["outcome"]
                    let summary = run["summary"]
                    text outcome + " " + text summary

            let status = s["status"]
            let tag = status["tag"]
            let error = status["error"]
            let counts = s["diagnostics"]
            kv.Key, text tag, text error, lastRun, text counts)
        |> List.ofSeq
        |> List.sort

    // Different between any two runs, whatever the mode: when, how long, which run, and
    // how many times a run was repeated. TestPrune re-runs a project after a transient
    // state, and whether it does is timing: a control of legacy against legacy differs in
    // it. So runs, history entries and cache entries are compared as distinct results.
    let runOwned =
        set
            [ "durationMs"
              "runStartedAt"
              "runId"
              "earnedAt"
              "lastCleanCheckAt"
              "reportId"
              "timestamp"
              "start"
              "stop"
              "duration"
              "generatedBy"
              "environment"
              "id"
              "extra"
              "tool" ]

    let rec strip (node: JsonNode) : string =
        match node with
        | :? JsonObject as o ->
            o
            |> Seq.filter (fun kv -> not (runOwned.Contains kv.Key))
            |> Seq.sortBy (fun kv -> kv.Key)
            |> Seq.map (fun kv -> $"%s{kv.Key}=%s{strip kv.Value}")
            |> String.concat ","
            |> sprintf "{%s}"
        | :? JsonArray as a ->
            a
            |> Seq.map strip
            |> Seq.distinct
            |> Seq.sort
            |> String.concat ","
            |> sprintf "[%s]"
        | null -> "null"
        | v -> text v

    let jsonOf (path: string) =
        strip (JsonNode.Parse(File.ReadAllText path))

    let state = FsHwPaths.root root

    let relative (f: string) =
        normalize (Path.GetRelativePath(state, f).Replace('\\', '/'))

    // test-prune's whole-run task-cache entry is written only when its event reached a
    // terminal status WITHOUT launching another run in the same window
    // (`launchedRunInWindow`, PluginFramework). Whether a completion lands in such a
    // window depends on how the scan's events interleave, which differs from run to run
    // in either mode, so the entry's presence says nothing about the mode: it is left out,
    // as run ids and clocks are. Its per-file entries are still compared.
    let interleavingOwned (rel: string) =
        rel.StartsWith("cache/tasks/test-prune@", StringComparison.Ordinal)

    let all =
        allFilesUnder "*" state
        |> Array.ofList
        |> Array.filter (Path.GetFileName >> modeOwned.Files.Contains >> not)
        |> Array.filter (relative >> interleavingOwned >> not)

    // Every file under .fshw, by kind: its meaning where a run leaves ids and clocks in
    // it, its bytes otherwise, its name only where the bytes are an engine's own
    // (SQLite's journal) or a raw tool transcript.
    let files =
        all
        |> Array.map (fun f ->
            let rel = relative f

            let content =
                if rel.StartsWith "test-runs/" then
                    // The run directory is a fresh id per run; which runs happened is the
                    // CTRF report's content.
                    "(run file)"
                elif rel.StartsWith "cache/tasks/" then
                    "(cache entry)"
                elif rel = "runs.jsonl" || rel = "build-timings.jsonl" then
                    "(run measurement)"
                elif rel.EndsWith ".json" && rel <> "scan-metrics.jsonl" then
                    jsonOf f
                elif rel.StartsWith "test-impact.db" then
                    "(sqlite)"
                elif rel = "scan-metrics.jsonl" then
                    "(compared by field)"
                else
                    normalize (File.ReadAllText f)

            let name =
                if rel.StartsWith "test-runs/" then
                    "test-runs/<run>/" + Path.GetFileName rel
                else
                    rel

            name, content)
        |> Array.distinct
        |> Array.sort
        |> List.ofArray

    let cacheKeyInputs = keyInputsOf root

    let testRuns =
        all
        |> Array.filter (fun f -> f.EndsWith ".ctrf.json")
        |> Array.map (fun f ->
            let report = JsonNode.Parse(File.ReadAllText f)
            let results = report["results"]
            strip results["summary"] + " " + strip results["tests"])
        |> Array.distinct
        |> Array.sort
        |> List.ofArray

    let coverage =
        let dir = Path.Combine(root, "coverage")

        if Directory.Exists dir then
            allFilesUnder "*.xml" dir
            |> Array.ofList
            |> Array.map (fun f ->
                let xml = Xml.Linq.XDocument.Load f

                let lines =
                    xml.Descendants(Xml.Linq.XName.Get "class")
                    |> Seq.collect (fun c ->
                        let file = normalize (c.Attribute(Xml.Linq.XName.Get "filename").Value)

                        c.Descendants(Xml.Linq.XName.Get "line")
                        |> Seq.map (fun l ->
                            let number = l.Attribute(Xml.Linq.XName.Get "number").Value
                            let hits = l.Attribute(Xml.Linq.XName.Get "hits").Value
                            $"%s{file}:%s{number}=%s{hits}"))
                    |> Seq.sort
                    |> String.concat ";"

                relative f, lines)
            |> Array.sort
            |> List.ofArray
        else
            []

    let scanMetrics =
        File.ReadAllLines(Path.Combine(state, "scan-metrics.jsonl"))
        |> Array.map (fun line ->
            let node = JsonNode.Parse(line).AsObject()

            node
            |> Seq.filter (fun kv -> not (modeOwned.ScanMetricsFields.Contains kv.Key))
            |> Seq.map (fun kv -> kv.Key, text kv.Value)
            |> List.ofSeq)
        |> List.ofArray

    let receipts =
        match diagnostics["modelReceipts"] with
        | null -> "null"
        | node -> strip node

    // A plugin command, answered by the session's own plugin host.
    let pluginCommand =
        normalize (DaemonRpcTarget(config).RunCommand("warnings", "").GetAwaiter().GetResult())

    {| Count = text diagnostics["count"]
       Files = text diagnostics["files"]
       Unchecked = text diagnostics["unchecked"]
       ProjectModel = text diagnostics["projectModel"]
       Receipts = receipts
       Statuses = statuses
       // Not the full transition sequence: a control of legacy against legacy differs
       // there in 2 of 3 runs (test-prune's transient states interleave with the build
       // differently), so it cannot tell the modes apart. Where each plugin stands at
       // every settle point, and whether it ran to get there, is stable and is compared.
       Phases = driven.Phases
       StateFiles = files
       CacheKeyInputs = cacheKeyInputs
       FirstKeyInputs = driven.FirstKeyInputs
       TestRuns = testRuns
       Coverage = coverage
       ScanMetrics = scanMetrics
       PluginCommand = pluginCommand |}

let private serveInto (served: TaskCompletionSource<DaemonRpcConfig>) =
    fun (config: DaemonRpcConfig) (cts: CancellationTokenSource) ->
        async {
            served.TrySetResult config |> ignore
            let stopped = TaskCompletionSource()
            use _ = cts.Token.Register(fun () -> stopped.TrySetResult() |> ignore)
            do! stopped.Task |> Async.AwaitTask
        }

let private runLegacy (root: string) =
    let transitions = ConcurrentQueue()

    let daemon =
        build (DaemonHosting.standalone ()) (Daemon.Daemon.createChecker ()) transitions root

    use cts = new CancellationTokenSource()
    let served = TaskCompletionSource<DaemonRpcConfig>()

    let run =
        Async.StartAsTask(daemon.RunWith(serveInto served, TimeSpan.FromSeconds 5.0, DateTime.UtcNow, cts))

    let config = served.Task.Result
    let driven = drive root config daemon.GetScanGeneration transitions
    let observed = observe root config driven
    cts.Cancel()
    run.Wait(TimeSpan.FromSeconds 60.0) |> ignore
    // The per-worktree daemon's process would exit here, and its pooled database
    // connections with it. This one shares the test process, so release them as the
    // exit would (a host does the same when a session ends: `SessionResources`).
    clearSqlitePool (Cli.DaemonConfig.testImpactDbPath root)
    observed

/// Run `body` with `name` set to `value` in the process environment, restoring it after.
/// Process-global, hence the serialized collection this module runs in.
let private withEnvValue (name: string) (value: string) (body: unit -> 'T) : 'T =
    let prior = Environment.GetEnvironmentVariable name
    Environment.SetEnvironmentVariable(name, value)

    try
        body ()
    finally
        Environment.SetEnvironmentVariable(name, prior)

let private resolvedOrFail (root: string) =
    match resolveWorktree root with
    | Ok w -> w
    | Error e -> failwith (IdentityError.describe e)

/// Start the session for `root` in `registry`.
let private startSession (registry: SessionRegistry) (root: string) =
    let worktree = resolvedOrFail root

    let id =
        { Repository = worktree.Repository
          Worktree = worktree.Worktree
          Incarnation = SessionIncarnation.mint () }

    let spec =
        { Worktree = worktree
          Config = ConfigDigest.ofText "parity"
          Environment = SessionEnvironment.ofProcess root
          Sink =
            { Write = ignore
              Level = Logging.LogLevel.Info
              File = None }
          // What the host gives every session (`SessionResources`): its pooled test-impact
          // connections go when it ends. Each mode reuses this worktree's path, and a
          // pooled connection would otherwise carry the last mode's database into the next.
          Owned =
            [ { new IDisposable with
                  member _.Dispose() =
                      FsHotWatch.TestPrune.ImpactDbPool.clear (Cli.DaemonConfig.testImpactDbPath root) } ] }

    match registry.Start(id, spec) with
    | Ok s -> id, s
    | Error e -> failwith e

/// The session's checker is its own: no sibling shares it.
let private unshared: DaemonHosting.CheckerFactory =
    fun _ -> failwith "this session was given its checker"

let private runHosted (root: string) =
    let transitions = ConcurrentQueue()

    use registry =
        new SessionRegistry(fun spec ->
            build
                (DaemonHosting.hostedBy inertWatcher unshared (WorkScheduler.Scheduler Environment.ProcessorCount))
                (Daemon.Daemon.createChecker ())
                transitions
                spec.Worktree.Root.Value)

    let id, session = startSession registry root
    let config = session.Serving.Result
    let driven = drive root config session.Daemon.GetScanGeneration transitions
    let observed = observe root config driven
    test <@ registry.Detach id @>
    observed

/// A hosted session whose checker, and whose projects' results, are shared with a
/// sibling under one virtual root: a second worktree of the
/// same repository, the same content at another path, that has checked everything once
/// and then sits idle while the observed session runs the scenario. Sharing is then
/// exercised, not merely configured: the sibling's projects are in the checker the
/// observed session checks through.
let private runHostedBesideASibling (root: string) =
    let sibling = Path.Combine(Path.GetDirectoryName root, "sibling")
    let siblingJj = Path.Combine(sibling, ".jj")
    Directory.CreateDirectory siblingJj |> ignore

    File.WriteAllText(
        Path.Combine(siblingJj, "repo"),
        Path.GetRelativePath(siblingJj, Path.Combine(root, ".jj", "repo"))
    )

    // Its own path, so its own restore: a restore's output names its project absolutely.
    let siblingRestored = writeWorktree sibling
    test <@ siblingRestored @>

    let partitions =
        CheckerPartitions.Partitions Daemon.Daemon.createCheckerWithCacheSizes

    let checks = WorkScheduler.Scheduler Environment.ProcessorCount

    let shared =
        partitions.For(Daemon.Daemon.checkerCacheSizes Daemon.Daemon.DefaultCheckerCacheSizeFactor)

    // Both worktrees under one virtual root: the observed session's projects are the
    // sibling's, so its checks are served from the sibling's.
    let canonicalProjects = CanonicalProjects.Registry()
    let virtualRoot = Path.Combine(Path.GetDirectoryName root, "state", "virtual")
    let transitions = ConcurrentQueue()
    // The sibling's own statuses: never part of what the observed session is compared on.
    let siblingTransitions = ConcurrentQueue()

    use registry =
        new SessionRegistry(fun spec ->
            let worktreeRoot = spec.Worktree.Root.Value

            let queue =
                if worktreeRoot = root then
                    transitions
                else
                    siblingTransitions

            let frames =
                SessionFrames.choice canonicalProjects (SessionFrames.Report()) worktreeRoot virtualRoot ignore

            build (DaemonHosting.hostedUnderFrames inertWatcher partitions.For frames checks) shared queue worktreeRoot)

    // The sibling shares the observed session's task cache as well as its checker, so
    // lint's content-keyed results reach the observed session from the sibling's run.
    let siblingId, siblingSession = startSession registry sibling
    let siblingConfig = siblingSession.Serving.Result

    test <@ waitUntilTrue (fun () -> siblingSession.Daemon.GetScanGeneration() > 0L) 300000 @>

    HangEvidence.onExpiry evidenceHome "sibling-settle" (fun () -> [ sibling; root ]) (fun () ->
        (siblingConfig.WaitForAllTerminal(TimeSpan.FromMinutes 3.0)).Wait())

    // Sharing is exercised, not merely configured: before the observed session starts,
    // the store it will read already holds the sibling's lint results. The parity
    // assertions then show a run served from them reports what a cold run reports.
    let sharedStore =
        Path.Combine(FsHwPaths.sharedCacheHome (), "cache", "tasks", RepoIdentity.namespaceOf root)

    test <@ FsHotWatch.FileTaskCache.FileTaskCache(sharedStore).Stats.EntryCount > 0 @>

    let id, session = startSession registry root
    test <@ obj.ReferenceEquals(session.Daemon.Checker, siblingSession.Daemon.Checker) @>
    // The observed session's project is the canonical content the sibling claimed.
    test <@ (canonicalProjects.CanonicalHash "src/Lib/Lib.fsproj").IsSome @>
    let config = session.Serving.Result
    let driven = drive root config session.Daemon.GetScanGeneration transitions
    let observed = observe root config driven
    test <@ registry.Detach id @>
    test <@ registry.Detach siblingId @>
    observed

/// The key inputs on which two runs' task-cache entries disagree, as `<entry>: <label>`.
/// An entry is keyed more than once over the scenario (the edit re-keys the build), so
/// each of its labels is compared as the set of digests it was minted with. An entry
/// recording no inputs is left out: `KeyFingerprints` is a bounded process-wide registry,
/// and an entry whose fingerprint it evicted records none, which says nothing about the mode.
/// `StateFiles` still compares every entry's name and key hash.
let private divergentKeyInputs (expected: KeyInputs) (actual: KeyInputs) : string list =
    let recorded (entries: KeyInputs) =
        entries
        |> List.filter (fun (_, inputs) -> not (Map.isEmpty inputs))
        |> List.groupBy fst
        |> Map.ofList
        |> Map.map (fun _ group -> List.map snd group)

    let sides = [ recorded expected; recorded actual ]

    let keyings entry side =
        Map.tryFind entry side |> Option.defaultValue []

    let digests entry label side =
        keyings entry side |> List.map (Map.tryFind label) |> Set.ofList

    sides
    |> List.collect (Map.keys >> List.ofSeq)
    |> List.distinct
    |> List.sort
    |> List.collect (fun entry ->
        sides
        |> List.collect (keyings entry >> List.collect (Map.keys >> List.ofSeq))
        |> List.distinct
        |> List.sort
        |> List.filter (fun label -> (sides |> List.map (digests entry label) |> List.distinct).Length > 1)
        |> List.map (fun label -> $"%s{entry}: %s{label}"))

/// The digests `entry`'s keys were minted with under `label`, over the whole run.
let private keyedWith (entry: string) (label: string) (observed: KeyInputs) =
    observed
    |> List.filter (fun (name, _) -> name = entry)
    |> List.choose (snd >> Map.tryFind label)
    |> Set.ofList

[<Fact(Timeout = 15000)>]
let ``divergent key inputs name the entry and the label, and nothing that agrees`` () =
    let keyed (pairs: (string * string) list) = Map.ofList pairs

    let legacy: KeyInputs =
        [ "build", keyed [ "inputs", "a"; "dotnet-toolchain", "t1" ]
          "build", keyed [ "inputs", "b"; "dotnet-toolchain", "t1" ]
          "test-prune--repo:x", keyed [ "source", "s" ]
          "lint--repo:y", Map.empty ]

    let hosted: KeyInputs =
        [ "build", keyed [ "inputs", "b"; "dotnet-toolchain", "t2" ]
          "build", keyed [ "inputs", "a"; "dotnet-toolchain", "t2" ]
          "test-prune--repo:x", keyed [ "source", "s" ] ]

    test <@ divergentKeyInputs legacy hosted = [ "build: dotnet-toolchain" ] @>
    test <@ List.isEmpty (divergentKeyInputs legacy legacy) @>

    test
        <@ divergentKeyInputs legacy [] = [ "build: dotnet-toolchain"; "build: inputs"; "test-prune--repo:x: source" ] @>

    test <@ keyedWith "build" "inputs" legacy = set [ "a"; "b" ] @>

[<Fact(Timeout = 600000)>]
let ``the fixture's restore starts no dotnet from PATH, so a heavy-run shim's queue wait is outside its bound`` () =
    withTempDir "parity-shim" (fun dir ->
        withSlowDotnetShimOnPath (fun asked ->
            test <@ writeWorktree (Path.Combine(dir, "w")) @>
            test <@ not (File.Exists asked) @>))

[<Fact(Timeout = 900000)>]
let ``a legacy daemon, a hosted session, and one sharing its checker observe the same run`` () =
    withTempDir "parity" (fun dir ->
        let canonical =
            match canonicalize dir with
            | Ok c -> c.Value
            | Error e -> failwith (IdentityError.describe e)

        let root = Path.Combine(canonical, "w")

        // The previous mode's finished worktree, and whether each mode restored.
        let previous = ref None
        let restored = ResizeArray<string * bool>()

        /// A fresh worktree at the same path, and a fresh shared cache, for each mode.
        /// The restore's output carries over from the previous mode; nothing else does.
        let inFreshWorktree (mode: string) (run: string -> 'T) : 'T =
            Directory.CreateDirectory(Path.Combine(root, ".jj", "repo")) |> ignore
            previous.Value |> Option.iter (fun finished -> copyRestore finished root)
            restored.Add((mode, writeWorktree root))
            // Each mode builds and runs on a context of its own: a per-worktree daemon
            // installs its process registry into the context that constructs it, which
            // in the CLI is a process of its own.
            let observed = isolated (fun () -> run root)
            let finished = Path.Combine(canonical, $"done-%s{mode}")
            Directory.Move(root, finished)
            previous.Value <- Some finished
            observed

        let legacy =
            withEnvValue "FSHW_CACHE_HOME" (Path.Combine(canonical, "cache-legacy")) (fun () ->
                inFreshWorktree "legacy" runLegacy)

        let hosted =
            withEnvValue "FSHW_CACHE_HOME" (Path.Combine(canonical, "cache-hosted")) (fun () ->
                inFreshWorktree "hosted" runHosted)

        // Without test evidence: the sibling tests the same bytes first, so the observed
        // session's first run would reuse the sibling's greens instead of running
        // (AUTOMATION-1508, pinned in TestEvidenceRunTests). What is compared here is the
        // run a shared checker observes, so both sessions run their own tests.
        let besideASibling =
            withEnvValue "FSHW_CACHE_HOME" (Path.Combine(canonical, "cache-shared")) (fun () ->
                withEnvValue TestEvidenceStore.KillSwitchEnvVar "0" (fun () ->
                    inFreshWorktree "shared" runHostedBesideASibling))

        // One restore for the worktree path, not one per mode.
        test <@ List.ofSeq restored = [ "legacy", true; "hosted", false; "shared", false ] @>

        // A vacuous agreement is not parity: the scenario must have built, tested and
        // measured coverage.
        let names = legacy.Statuses |> List.map (fun (name, _, _, _, _) -> name)
        test <@ names |> List.contains "build" && names |> List.contains "test-prune" @>
        test <@ not (List.isEmpty legacy.TestRuns) @>

        test
            <@
                legacy.Phases
                |> List.forall (List.exists (fun (name, _, ran) -> name = "test-prune" && ran))
            @>

        test <@ legacy.TestRuns |> List.forall (fun r -> r.Contains "passed=1") @>
        test <@ not (List.isEmpty legacy.Coverage) @>
        test <@ not (List.isEmpty legacy.ScanMetrics) @>

        test <@ hosted.Count = legacy.Count @>
        test <@ hosted.Files = legacy.Files @>
        test <@ hosted.Unchecked = legacy.Unchecked @>
        test <@ hosted.ProjectModel = legacy.ProjectModel @>
        test <@ hosted.Receipts = legacy.Receipts @>
        test <@ hosted.Statuses = legacy.Statuses @>
        test <@ hosted.Phases = legacy.Phases @>
        test <@ hosted.TestRuns = legacy.TestRuns @>
        test <@ hosted.Coverage = legacy.Coverage @>
        // Before the entry names: keys minted from different inputs fail here naming the
        // input, rather than below as a pair of hashes.
        test <@ List.isEmpty (divergentKeyInputs legacy.CacheKeyInputs hosted.CacheKeyInputs) @>

        // The inputs are compared, not merely recorded alike: in every mode the edit
        // re-keyed the build on its content, under one toolchain.
        for observed in [ legacy; hosted; besideASibling ] do
            let keyings = observed.FirstKeyInputs @ observed.CacheKeyInputs
            test <@ (keyedWith "build" "inputs" keyings).Count = 2 @>
            test <@ (keyedWith "build" FsHotWatch.TaskCache.ToolchainLabel keyings).Count = 1 @>

        test <@ hosted.StateFiles = legacy.StateFiles @>
        test <@ hosted.ScanMetrics = legacy.ScanMetrics @>

        test
            <@
                (match FsHotWatch.Ipc.CommandReply.parse legacy.PluginCommand with
                 | FsHotWatch.Ipc.ReplyReading.Tagged(FsHotWatch.Ipc.CommandReply.Output(_, _, output)) ->
                     output.StartsWith "{\"files\""
                 | _ -> false)
            @>

        test <@ hosted.PluginCommand = legacy.PluginCommand @>

        // The same run through a checker a sibling session shares.
        test <@ besideASibling.Count = legacy.Count @>
        test <@ besideASibling.Files = legacy.Files @>
        test <@ besideASibling.Unchecked = legacy.Unchecked @>
        test <@ besideASibling.ProjectModel = legacy.ProjectModel @>
        test <@ besideASibling.Receipts = legacy.Receipts @>
        test <@ besideASibling.Statuses = legacy.Statuses @>
        test <@ besideASibling.PluginCommand = legacy.PluginCommand @>
        // The one observable difference is the sharing itself: the sibling already linted
        // this content, so the observed session's first scan replays lint instead of
        // running it. Every later phase, and every final status, is the legacy run's.
        let lintRanFirst (phases: (string * string * bool) list list) =
            phases |> List.head |> List.exists (fun (name, _, ran) -> name = "lint" && ran)

        let lintReplayedFirst (phases: (string * string * bool) list list) =
            phases
            |> List.mapi (fun index phase ->
                if index = 0 then
                    phase |> List.map (fun (name, tag, ran) -> name, tag, ran && name <> "lint")
                else
                    phase)

        test <@ lintRanFirst legacy.Phases @>
        test <@ not (lintRanFirst besideASibling.Phases) @>
        test <@ besideASibling.Phases = lintReplayedFirst legacy.Phases @>
        test <@ besideASibling.TestRuns = legacy.TestRuns @>
        test <@ besideASibling.Coverage = legacy.Coverage @>
        test <@ List.isEmpty (divergentKeyInputs legacy.CacheKeyInputs besideASibling.CacheKeyInputs) @>
        // The scenario runs this mode with test evidence off (above), so its plugin has no
        // outcome store and publishes that a restart would run the full suite (AUTOMATION-1623,
        // ADR-069); the modes with evidence publish that it selects correctly. Pinned exactly,
        // and every other state file is compared as it is.
        let isRestartSelection (name: string, _: string) = name = "restart-selection"
        let siblingSelection = besideASibling.StateFiles |> List.tryFind isRestartSelection

        let siblingRest =
            besideASibling.StateFiles |> List.filter (isRestartSelection >> not)

        let legacyRest = legacy.StateFiles |> List.filter (isRestartSelection >> not)

        test <@ siblingSelection = Some("restart-selection", "would-run-full-suite no outcome store is wired") @>
        test <@ siblingRest = legacyRest @>
        test <@ besideASibling.ScanMetrics = legacy.ScanMetrics @>)

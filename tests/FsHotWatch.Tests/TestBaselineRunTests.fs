/// AUTOMATION-1587 step 2, end to end: a real test-prune daemon over a small repository,
/// wired to a box-wide outcome store, files a shadow `test-baseline` record only when a
/// completion earned the full-suite baseline, every runnable project holds a full-pass K_P
/// record (this run's, or one it replayed from another checkout, AUTOMATION-1682), and the index was sealed at the receipt tree. Every completion
/// says, in one countable log line, whether it wrote one and if not why. Nothing reads the
/// record: the last test runs the same checks with and without it and compares.
module FsHotWatch.Tests.TestBaselineRunTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.PluginQueries
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport

/// Logs the project it was started for and writes a CTRF report where fshw asked. Fails
/// when `src/<lib>/fail` exists, and waits while `hold-runs` does; with `src/<lib>/stop-on-fail` it fails the way an xUnit v3
/// host under `--stop-on-fail on` does: the report names only the failing test.
let private runner =
    """#!/bin/sh
proj="$1"; shift
name=''; dir=''
while [ $# -gt 0 ]; do
  case "$1" in
    --report-ctrf-filename) name="$2"; shift ;;
    --results-directory) dir="$2"; shift ;;
  esac
  shift
done
printf '%s\n' "$proj" >> runs.log
while [ -f hold-runs ]; do sleep 0.05; done
lib="src/${proj#T}"
code=0
if [ -n "$dir" ] && [ -n "$name" ]; then
  if [ -f "$lib/fail" ]; then
    printf '{"results":{"summary":{"tests":2,"passed":1,"failed":1,"pending":0,"skipped":0,"other":0},"tests":[{"name":"%s.a","status":"passed"},{"name":"%s.b","status":"failed"}]}}' "$proj" "$proj" > "$dir/$name"
    code=1
  elif [ -f "$lib/stop-on-fail" ]; then
    printf '{"results":{"summary":{"tests":1,"passed":0,"failed":1,"pending":0,"skipped":0,"other":0},"tests":[{"name":"%s.a","status":"failed"}]}}' "$proj" > "$dir/$name"
    code=1
  else
    printf '{"results":{"summary":{"tests":2,"passed":2,"failed":0,"pending":0,"skipped":0,"other":0},"tests":[{"name":"%s.a","status":"passed"},{"name":"%s.b","status":"passed"}]}}' "$proj" "$proj" > "$dir/$name"
  fi
fi
exit $code
"""

let private write (root: string) (rel: string) (text: string) =
    let path = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private libs = [ "X"; "Y" ]
let private testProjects = [ "TX"; "TY" ]

let private fsprojOf (root: string) (name: string) =
    if name.StartsWith "T" then
        Path.Combine(root, "tests", name, name + ".fsproj")
    else
        Path.Combine(root, "src", name, name + ".fsproj")

let private populate (root: string) =
    write root "runner.sh" runner

    for lib in libs do
        write root $"src/%s{lib}/%s{lib}.fsproj" "<Project Sdk=\"Microsoft.NET.Sdk\" />"
        write root $"src/%s{lib}/Lib.fs" $"module %s{lib}\nlet value = 1\n"

    for t in testProjects do
        write root $"tests/%s{t}/%s{t}.fsproj" "<Project Sdk=\"Microsoft.NET.Sdk\" />"
        write root $"tests/%s{t}/Tests.fs" $"module %s{t}\n"

let private configs =
    testProjects
    |> List.map (fun t ->
        { Project = t
          Command = "sh"
          Args = $"runner.sh %s{t}"
          Group = "default"
          Environment = []
          FilterTemplate = None
          ClassJoin = " "
          TimeoutSec = Some 30
          ReportVerificationFormat = Ctrf
          Starvation = None
          CheckSkip = None
          NameHungTests = false
          Weight = 1.0
          AlwaysClasses = [] })

let private graphHiding (hidden: string list) (root: string) : ProjectGraphAccessor =
    let all =
        (libs @ testProjects)
        |> List.filter (fun p -> not (List.contains p hidden))
        |> List.map (fsprojOf root)

    { ProjectGraphAccessor.none with
        GetAllProjects = fun () -> all
        GetProjectReferences =
            fun fsproj ->
                match Path.GetFileNameWithoutExtension fsproj with
                | "TX" -> [ fsprojOf root "X" ]
                | "TY" -> [ fsprojOf root "Y" ]
                | _ -> []
        GetTransitiveDependentProjects =
            fun fsproj ->
                match Path.GetFileNameWithoutExtension fsproj with
                | "X" -> [ fsprojOf root "TX" ]
                | "Y" -> [ fsprojOf root "TY" ]
                | _ -> []
        GetProjectsForFile =
            fun file ->
                all
                |> List.filter (fun fsproj -> Path.GetDirectoryName fsproj = Path.GetDirectoryName file) }

let private identitiesOf (root: string) =
    (libs @ testProjects)
    |> List.map (fun name -> fsprojOf root name, "identity:" + name)
    |> Map.ofList

/// One repository's box-wide stores: the evidence store and the outcome store.
type private Stores =
    { Evidence: TestEvidenceStore.Store
      Outcomes: OutcomeStore.Store }

let private storesIn (dir: string) =
    { Evidence =
        TestEvidenceStore.Store(
            { Root = Path.Combine(dir, "evidence")
              Ttl = TimeSpan.FromHours 72.0
              MaxBytes = 64L * 1024L * 1024L
              Now = fun () -> DateTimeOffset.UtcNow
              Log = ignore }
        )
      Outcomes =
        OutcomeStore.Store(
            { Root = Path.Combine(dir, "outcomes")
              Ttl = TimeSpan.FromDays 14.0
              MaxBytes = 64L * 1024L * 1024L
              Log = ignore }
        ) }

let private wiringFor (stores: Stores) : TestEvidenceRun.Wiring =
    { Store = stores.Evidence
      Configs =
        testProjects
        |> List.map (fun t ->
            t,
            { TestEvidenceKey.defaultConfig with
                Reads = TestEvidenceKey.Reads.Closure })
        |> Map.ofList
      Toolchain = lazy "test-toolchain"
      Loaded = TestEvidenceKey.LoadedEnvironment.empty
      ProducerHash = "test-producer"
      ExcludePatterns = []
      Outcomes = Some(FsHotWatch.OutcomeStore.Wired.disk stores.Outcomes ignore) }

/// One checkout's daemon, what it completed, and every log line it wrote.
type private Checkout =
    { Root: string
      Host: PluginHost
      Completions: Collections.Concurrent.ConcurrentQueue<TestRunCompleted>
      Lines: Collections.Concurrent.ConcurrentQueue<string> }

let private completionRecorder (completions: Collections.Concurrent.ConcurrentQueue<TestRunCompleted>) =
    { Name = PluginName.create "baseline-completion-recorder"
      Init = ()
      Update =
        fun _ state event ->
            async {
                match event with
                | TestRunCompleted completed -> completions.Enqueue completed
                | _ -> ()

                return state
            }
      Commands = []
      Subscriptions = Set.ofList [ SubscribeTestRunCompleted ]
      PrepareCommit = None
      CacheKey = None
      Teardown = None }
    : PluginHandler<unit, obj>

/// A long-lived checkout (it holds a full-suite baseline already), so its first run is
/// the ordinary full run that earns one.
let private checkoutSeeding (seed: bool) (hidden: string list) (stores: Stores) (root: string) =
    if seed then
        seedBaseline root testProjects

    let lines = Collections.Concurrent.ConcurrentQueue<string>()

    let sink: Logging.LogSink =
        { Write = lines.Enqueue
          Level = Logging.LogLevel.Info
          File = None }

    // Installed before the host exists, so its work carries the sink with it.
    Logging.installSink sink |> ignore
    let host = createModelHost Unchecked.defaultof<_> root
    host.SetProjectGraph(graphHiding hidden root)
    host.WorkStore.PublishProjectModelWithInputs(fixtureModel, Set.empty, Some(identitiesOf root))
    let completions = Collections.Concurrent.ConcurrentQueue<TestRunCompleted>()
    host.RegisterHandler(completionRecorder completions)

    host.RegisterHandler(
        createWithEvidenceAndQueries
            (Some(wiringFor stores))
            ImpactQueries.ofDatabase
            (TimeSpan.FromMinutes 5.0)
            None
            RestartBaselines.OwnCheckoutOnly
            (fun () -> Map.empty)
            (Path.Combine(root, "test-prune.db"))
            TestPrune.Domain.WalkPolicy.FollowAll
            root
            (Some configs)
            None
            None
            None
            None
            []
            None
            TestMode.initial
    )

    { Root = root
      Host = host
      Completions = completions
      Lines = lines }

let private checkoutHiding = checkoutSeeding true

let private checkout = checkoutHiding []

/// A new daemon over a checkout an earlier one left, its ledger as that one wrote it.
let private restartOf = checkoutSeeding false []

let private launches (c: Checkout) =
    let log = Path.Combine(c.Root, "runs.log")

    if File.Exists log then
        File.ReadAllLines log |> List.ofArray
    else
        []

[<Literal>]
let private RunsTestCapMs = 3 * SyncHangBackstopMs

/// Seal the index at the tree as it stands: the boot scan's cohort folds.
let private seal (c: Checkout) = emitBatchAndQuiesce c.Host []

/// Run one check: the projects it launched and the completion it reported.
let private run (c: Checkout) =
    let before = launches c |> List.length
    let completedBefore = c.Completions.Count
    emitBuildAndWaitTerminal c.Host
    waitUntilOr "the run's completion to be recorded" (fun () -> c.Completions.Count > completedBefore) HangWaitMs
    let launched = launches c |> List.skip before |> List.sort
    launched, Seq.last c.Completions

/// The completion's one baseline line.
let private baselineLine (c: Checkout) (completed: TestRunCompleted) =
    let runId = completed.RunId.ToString("N")

    waitUntilOr
        "the completion's test-baseline line"
        (fun () ->
            c.Lines
            |> Seq.exists (fun l -> l.Contains $"test-baseline: " && l.Contains $"run=%s{runId}"))
        HangWaitMs

    c.Lines
    |> Seq.filter (fun l -> l.Contains "test-baseline: " && l.Contains $"run=%s{runId}")
    |> List.ofSeq

let private treeOf (root: string) =
    (InputTrees.ReceiptInputTree.readTree root).Value

let private withRepo (body: Stores -> (string -> string) -> 'a) : 'a =
    withTempDir "baseline-run" (fun dir ->
        let stores = storesIn (Path.Combine(dir, "store"))

        let rootNamed (name: string) =
            let root = Path.Combine(dir, name)
            Directory.CreateDirectory root |> ignore
            populate root
            root

        body stores rootNamed)

[<Fact(Timeout = RunsTestCapMs)>]
let ``an all-pass full run over a sealed index files one baseline and one index entry`` () =
    withRepo (fun stores rootNamed ->
        let c = checkout stores (rootNamed "a")
        seal c
        let launched, completed = run c
        test <@ launched = testProjects @>
        test <@ completed.Verification = Ran FullSuite @>

        let tree = treeOf c.Root
        let key = TestBaseline.keyOf tree.Identity
        let lines = baselineLine c completed
        test <@ lines.Length = 1 @>
        test <@ lines.Head.Contains "test-baseline: written" && lines.Head.Contains "bytes=" @>
        test <@ stores.Outcomes.History key |> List.length = 1 @>

        test
            <@
                TestBaseline.readIndex stores.Outcomes |> List.map (fun e -> e.Tree, e.RunId) = [ tree.Identity,
                                                                                                  completed
                                                                                                      .RunId
                                                                                                      .ToString("N") ]
            @>)

[<Fact(Timeout = RunsTestCapMs)>]
[<Trait("Issue", "AUTOMATION-2329")>]
let ``a full run files the checkout's own runtime coverage in its tree's test-baseline`` () =
    withRepo (fun stores rootNamed ->
        let c = checkout stores (rootNamed "a")
        seal c
        let project = List.head testProjects
        let db = TestPrune.Database.Database.create (Path.Combine(c.Root, "test-prune.db"))
        db.ReplaceRuntimeCoverage(project, "coverage-run", [ "src/Lib.fs" ])
        let own = db.GetCompleteRuntimeCoverage()
        test <@ own |> Map.keys |> List.ofSeq = [ project ] @>

        let _, completed = run c
        test <@ (baselineLine c completed).Head.Contains "test-baseline: written" @>

        test
            <@
                TestBaseline.checkoutRecordFor stores.Outcomes (treeOf c.Root).Identity
                |> Result.map _.RuntimeCoverage = Ok own
            @>)

[<Fact(Timeout = RunsTestCapMs)>]
let ``a red full run files no baseline and names why`` () =
    withRepo (fun stores rootNamed ->
        let root = rootNamed "a"
        write root "src/Y/fail" ""
        let c = checkout stores root
        seal c
        let launched, completed = run c
        test <@ launched = testProjects @>
        let lines = baselineLine c completed
        test <@ lines.Length = 1 && lines.Head.Contains "reason=not-earned" @>
        test <@ stores.Outcomes.Lookup(TestBaseline.keyOf (treeOf root).Identity) = None @>
        test <@ List.isEmpty (TestBaseline.readIndex stores.Outcomes) @>)

[<Fact(Timeout = RunsTestCapMs)>]
let ``a stop-on-fail full run, whose report names only the failure, files no baseline`` () =
    withRepo (fun stores rootNamed ->
        let root = rootNamed "a"
        write root "src/X/stop-on-fail" ""
        let c = checkout stores root
        seal c
        let launched, completed = run c
        test <@ launched = testProjects @>
        let lines = baselineLine c completed
        test <@ lines.Length = 1 && lines.Head.Contains "reason=not-earned" @>
        test <@ stores.Outcomes.Lookup(TestBaseline.keyOf (treeOf root).Identity) = None @>
        test <@ List.isEmpty (TestBaseline.readIndex stores.Outcomes) @>)

[<Fact(Timeout = RunsTestCapMs)>]
let ``an index not sealed at the receipt tree files no baseline and logs both trees`` () =
    withRepo (fun stores rootNamed ->
        let root = rootNamed "a"
        let c = checkout stores root
        seal c
        let sealedTree = (treeOf root).Identity
        // A compile input moves after the seal: the run's receipt describes bytes no fold has
        // seen. A project file, since this model names no checkable source, and a move only in
        // paths no build compiles leaves the seal standing for the receipt tree (AUTOMATION-1682).
        File.AppendAllText(Path.Combine(root, "src", "X", "X.fsproj"), "<!-- moved -->\n")
        let _, completed = run c
        let receipt = (treeOf root).Identity
        test <@ receipt <> sealedTree @>
        let lines = baselineLine c completed
        test <@ lines.Length = 1 && lines.Head.Contains "reason=not-sealed" @>

        test
            <@
                lines.Head.Contains $"sealed=%s{sealedTree}"
                && lines.Head.Contains $"receipt=%s{receipt}"
            @>

        test <@ stores.Outcomes.Lookup(TestBaseline.keyOf receipt) = None @>)

[<Fact(Timeout = RunsTestCapMs)>]
let ``a seal that lags the receipt tree only by paths no build compiles still files that tree's test-baseline`` () =
    // AUTOMATION-1682, as measured on alpha.148: `beforeRun` generated a bundle after the
    // run's seal, the receipt rebound to the tree after it, and the full pass filed nothing
    // (reason=not-sealed). The index's rows are the same for both trees.
    withRepo (fun stores rootNamed ->
        let root = rootNamed "a"
        let c = checkout stores root
        seal c
        let sealedTree = (treeOf root).Identity
        write root "src/Web/wwwroot/js/app.js" "console.log('bundled');\n"
        let _, completed = run c
        let receipt = (treeOf root).Identity
        test <@ receipt <> sealedTree @>
        let lines = baselineLine c completed
        test <@ lines.Length = 1 && lines.Head.Contains "test-baseline: written" @>
        test <@ lines.Head.Contains $"tree=%s{receipt}" @>
        test <@ (stores.Outcomes.Lookup(TestBaseline.keyOf receipt)).IsSome @>)

[<Fact(Timeout = RunsTestCapMs)>]
let ``a second checkout whose first full run replays a project files its own tree's test-baseline`` () =
    // AUTOMATION-1682: the measured case. Checkout b is a second workspace whose tree differs
    // from a's only beside library Y, so TX's K_P matches a's and b's first full run
    // replays TX's pass from a while TY runs. It earned the ledger baseline but filed no
    // test-baseline ("its full-scope pass is from run … in …/a, not this run"), so a restarted daemon in b
    // after an edit had nothing to diff from and ran every project in full.
    withRepo (fun stores rootNamed ->
        let a = checkout stores (rootNamed "a")
        seal a
        let _, completedA = run a
        test <@ (baselineLine a completedA).Head.Contains "test-baseline: written" @>

        let rootB = rootNamed "b"
        write rootB "src/Y/notes.md" "a file only TY's closure holds\n"
        test <@ (treeOf rootB).Identity <> (treeOf a.Root).Identity @>
        let b = checkout stores rootB
        seal b
        let launchedB, completedB = run b
        test <@ launchedB = [ "TY" ] @>
        let lines = baselineLine b completedB
        test <@ lines.Length = 1 @>
        test <@ lines.Head.Contains "test-baseline: written" && lines.Head.Contains "replayed=1" @>

        let treeB = (treeOf rootB).Identity
        let record = stores.Outcomes.Lookup(TestBaseline.keyOf treeB)
        test <@ record |> Option.exists (fun r -> r.Producer.Worktree = Path.GetFullPath rootB) @>

        // And so a restarted daemon in b, after an edit, has b's last full pass to diff from.
        File.AppendAllText(Path.Combine(rootB, "src", "Y", "Lib.fs"), "let edited = 2\n")

        let ledger =
            match FullSuiteBaseline.load rootB with
            | FullSuiteBaseline.LoadedBaseline.Loaded baseline -> baseline
            | FullSuiteBaseline.LoadedBaseline.Unreadable why -> failwith why

        let found =
            PluginSteps.checkoutBaselineIn
                (Some(wiringFor stores))
                (Path.Combine(rootB, "test-prune.db"))
                ledger
                (treeOf rootB).Identity

        test <@ found |> Result.map _.Tree = Ok treeB @>)

/// What a check decided, as far as the daemon shows it: what it launched, how it verified,
/// and what each project reported.
let private decided (launched: string list, completed: TestRunCompleted) =
    let outcome (r: TestResult) =
        match r with
        | TestsPassed(output, filtered, _) ->
            let reused = output.StartsWith("reused:", StringComparison.Ordinal)
            $"passed filtered=%b{filtered} reused=%b{reused}"
        | other -> other.GetType().Name

    launched, completed.Verification, completed.Results |> Map.map (fun _ r -> outcome r)

[<Fact(Timeout = RunsTestCapMs)>]
let ``selection and the skip decide the same with and without a baseline record present`` () =
    // Two identical repositories. In one the first run's baseline record and index stay;
    // in the other they are deleted. Every later check — an edit, an unchanged tree, a
    // restarted daemon over the moved tree — must decide exactly the same.
    let scenario (keepRecord: bool) =
        withRepo (fun stores rootNamed ->
            let root = rootNamed "a"
            let c = checkout stores root
            seal c
            let first = run c
            let tree = (treeOf root).Identity
            let filed = stores.Outcomes.Lookup(TestBaseline.keyOf tree)
            test <@ filed.IsSome @>

            if not keepRecord then
                for key in [ TestBaseline.keyOf tree; TestBaseline.indexKey ] do
                    Directory.Delete(stores.Outcomes.DirectoryOf key, true)

                test <@ stores.Outcomes.Lookup(TestBaseline.keyOf tree) = None @>

            File.AppendAllText(Path.Combine(root, "src", "Y", "Lib.fs"), "let edited = 2\n")
            let afterEdit = run c
            let unchanged = run c
            let restarted = checkout stores root
            let afterRestart = run restarted

            [ first; afterEdit; unchanged; afterRestart ] |> List.map decided)

    let withRecord = scenario true
    let withoutRecord = scenario false
    test <@ withRecord.Length = 4 @>
    test <@ withRecord = withoutRecord @>

[<Fact(Timeout = RunsTestCapMs)>]
[<Trait("Issue", "FSHW-184")>]
let ``a configured project the project model does not name is left out of the baseline, and the line names it`` () =
    // FsHotWatch's own FsHotWatch.Bench.Tests is configured in `tests.projects` but lives
    // under bench/, outside the discovery roots, so the model never names it and it has no K_P.
    withRepo (fun stores rootNamed ->
        let c = checkoutHiding [ "TY" ] stores (rootNamed "a")
        seal c
        let _, completed = run c
        let lines = baselineLine c completed
        test <@ lines.Length = 1 && lines.Head.Contains "test-baseline: written" @>

        test
            <@
                lines.Head.Contains "TY (no K_P"
                && lines.Head.Contains "not in the project model"
            @>

        let record = TestBaseline.checkoutRecordFor stores.Outcomes (treeOf c.Root).Identity

        test <@ record |> Result.map (_.FullKeys >> Map.keys >> List.ofSeq) = Ok [ "TX" ] @>)

// ---------------------------------------------------------------------------
// AUTOMATION-1587, end to end: a restarted daemon over the very tree its checkout's last
// full suite passed does NOT wait for the scan's fold. The skip on records answers that
// tree from the records at its inputs, so a wait would only cost time.
// ---------------------------------------------------------------------------

[<Fact(Timeout = RunsTestCapMs)>]
let ``a restarted daemon over the unchanged tree its full suite passed skips at once, without waiting`` () =
    withRepo (fun stores rootNamed ->
        let root = rootNamed "a"
        let first = checkout stores root
        seal first
        let _, earned = run first
        test <@ (baselineLine first earned).Head.Contains "test-baseline: written" @>

        // A new daemon over the same checkout. No fold arrives: it must not need one.
        let restarted = restartOf stores root
        let launched, completed = run restarted

        test <@ List.isEmpty launched @>
        test <@ FsHotWatch.Tests.TestEvidenceRunTests.allGreen completed @>

        let waits =
            restarted.Lines |> Seq.filter (fun l -> l.Contains "diff-wait:") |> List.ofSeq

        test <@ waits |> List.exists (fun l -> l.Contains "held=no") @>
        test <@ not (waits |> List.exists (fun l -> l.Contains "holding")) @>
        test <@ waits |> List.exists (fun l -> l.Contains "the tree has not moved") @>)

// --- The additive-model shadow of a cold start (FSHW-229) ------------------------------------

/// `project`'s compiler options as its model describes it: its own directory's sources, in name order.
let private optionsOf (root: string) (project: string) : FSharp.Compiler.CodeAnalysis.FSharpProjectOptions =
    let baseOptions, sdk = sdkProjectOptions.Value
    let fsproj = fsprojOf root project

    { baseOptions with
        ProjectFileName = fsproj
        SourceFiles = Directory.GetFiles(Path.GetDirectoryName fsproj, "*.fs") |> Array.sort
        OtherOptions = sdk
        UseScriptResolutionRules = false
        ProjectId = None
        Stamp = None }

/// Publish the model of `projects` whole, as discovery does before any file is checked.
let private publishModel (c: Checkout) (projects: string list) =
    let named = projects |> List.map (fsprojOf c.Root) |> Set.ofList

    c.Host.WorkStore.PublishProjectModelWithInputs(
        fixtureModel,
        Set.empty,
        Some(identitiesOf c.Root |> Map.filter (fun fsproj _ -> named.Contains fsproj)),
        options = (projects |> List.map (optionsOf c.Root))
    )

/// Check every source of `projects`, as the cold scan does, and hand each result to the plugins.
let private checkSources (c: Checkout) (projects: string list) =
    for project in projects do
        let options = optionsOf c.Root project

        for file in options.SourceFiles do
            let source = File.ReadAllText file

            let parse, answer =
                daemonChecker.Value.ParseAndCheckFileInProject(
                    file,
                    0,
                    FSharp.Compiler.Text.SourceText.ofString source,
                    options
                )
                |> Async.RunSynchronously

            match answer with
            | FSharp.Compiler.CodeAnalysis.FSharpCheckFileAnswer.Succeeded check ->
                c.Host.EmitFileChecked(
                    { fakeFileCheckResult file with
                        Source = source
                        CheckResults = FullCheck(parse, check)
                        ProjectOptions = options }
                )
            | FSharp.Compiler.CodeAnalysis.FSharpCheckFileAnswer.Aborted ->
                failwith $"the check of %s{file} was aborted"

/// The additive-model lines `c` logged, oldest first.
let private shadowLines (c: Checkout) =
    c.Lines |> Seq.filter (fun l -> l.Contains "additive-model:") |> List.ofSeq

let private allProjects = libs @ testProjects

/// A checkout that checked its whole tree and passed it in full, so the box retains a
/// baseline: that baseline's tree.
let private fileBaselineFrom (stores: Stores) (root: string) =
    let c = checkout stores root
    publishModel c allProjects
    checkSources c allProjects
    seal c
    let _, completed = run c
    test <@ (baselineLine c completed).Head.Contains "test-baseline: written" @>
    (treeOf c.Root).Identity

/// When a cold start's scan has checked every file and sealed the index. Never before the run
/// launches: that is as soon as the build is done.
type private ScanEnds =
    | WhileTestsRun
    | AfterTheRun

/// A fresh workspace's cold start over `projects`, up to its first shadow line.
let private coldStart (stores: Stores) (root: string) (projects: string list) (scanEnds: ScanEnds) : string =
    let c = checkoutSeeding false [] stores root
    publishModel c projects
    let hold = Path.Combine(root, "hold-runs")
    File.WriteAllText(hold, "")
    c.Host.EmitBuildCompleted BuildSucceeded
    waitUntilOr "the run to launch before any file is checked" (fun () -> not (launches c).IsEmpty) HangWaitMs

    let scan () =
        checkSources c projects
        c.Host.EmitBatchChecked(fakeBatchChecked [])

        waitUntilOr
            "the scan to seal the index"
            (fun () -> (IndexSeal.load (Path.Combine(root, "test-prune.db"))).IsSome)
            HangWaitMs

    let finishRun () =
        File.Delete hold
        waitUntilOr "the run's completion" (fun () -> not c.Completions.IsEmpty) HangWaitMs

    match scanEnds with
    | WhileTestsRun ->
        scan ()
        finishRun ()
    | AfterTheRun ->
        finishRun ()
        scan ()

    waitUntilOr "the shadow's line" (fun () -> not (shadowLines c).IsEmpty) HangWaitMs
    (shadowLines c).Head

[<Fact(Timeout = RunsTestCapMs)>]
[<Trait("Issue", "FSHW-229")>]
let ``the shadow of a cold start names the one source file the change adds, whenever the scan ends`` () =
    for scanEnds in [ WhileTestsRun; AfterTheRun ] do
        withRepo (fun stores rootNamed ->
            let tree = fileBaselineFrom stores (rootNamed "a")
            let root = rootNamed "b"
            write root "src/X/New.fs" "module New\nlet added = 1\n"
            let line = coldStart stores root allProjects scanEnds

            test
                <@
                    line.Contains
                        $"additive-model: would-narrow projects=X checked=TX,X added=src/X/New.fs tree=%s{tree}"
                @>)

[<Fact(Timeout = RunsTestCapMs)>]
[<Trait("Issue", "FSHW-229")>]
let ``the shadow of a cold start names the one project the change removes`` () =
    withRepo (fun stores rootNamed ->
        fileBaselineFrom stores (rootNamed "a") |> ignore
        let root = rootNamed "b"
        Directory.Delete(Path.Combine(root, "src/Y"), true)

        let line =
            coldStart stores root (allProjects |> List.filter ((<>) "Y")) WhileTestsRun

        test <@ line.Contains "reason=projects-added-or-removed added= removed=Y tree=" @>)

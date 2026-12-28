/// Selection attribution: which cause put each test project in a run.
///
/// A run's selection is the union of the symbol-precise classes and every widening
/// (dependency fanout, the coarse fallback, evidence gaps, runtime coverage, outstanding
/// reds, always-classes, the full-suite scope). Before attribution they were unioned
/// before anything was reported, so a wide selection could not be told from an honest
/// one without reading the impact database by hand. These tests pin that the launch
/// names every cause per project, widest first, and that `test-scope` carries it.
module FsHotWatch.Tests.TestPruneSelectionAttributionTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open TestPrune.AstAnalyzer
open TestPrune.Database
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.PluginQueries
open FsHotWatch.TestPrune.OutstandingFailures
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.ReceiptTransitions
open FsHotWatch.TestPrune.RunLaunch
open FsHotWatch.TestPrune.ImpactLaunch
open FsHotWatch.TestPrune.PluginState
open FsHotWatch.TestPrune.EvidenceReceipts
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport

// --- the vocabulary --------------------------------------------------------------

[<Fact(Timeout = 10000)>]
let ``every selection cause has a distinct token that reads back as itself`` () =
    let tokens = SelectionCause.all |> List.map SelectionCause.token
    test <@ List.distinct tokens = tokens @>

    for cause in SelectionCause.all do
        test <@ SelectionCause.tryOfToken (SelectionCause.token cause) = Some cause @>

    test <@ SelectionCause.tryOfToken "a-cause-from-another-version" = None @>

[<Fact(Timeout = 10000)>]
let ``an attribution describes each project and its causes in one log clause`` () =
    let attribution =
        [ ProjectAttribution.ofCauses "ProjA" [ SelectionCause.DependencyFanout; SelectionCause.ChangedSymbols ]
          ProjectAttribution.ofCauses "ProjB" [ SelectionCause.AlwaysClasses ] ]

    test
        <@
            ProjectAttribution.describe attribution = "ProjA <- dependency-fanout, changed-symbols; ProjB <- always-classes"
        @>

    let wire = JsonSerializer.Serialize(ProjectAttribution.wire attribution.Head)
    test <@ wire = """{"causes":["dependency-fanout","changed-symbols"],"project":"ProjA"}""" @>

[<Fact(Timeout = 10000)>]
let ``an attribution writes the classes each cause named and how the project ran`` () =
    let entry =
        { ProjectAttribution.ofCauses
              "ProjA"
              [ SelectionCause.RuntimeCoverage
                SelectionCause.ChangedSymbols
                SelectionCause.AlwaysClasses ] with
            NamedClasses =
                Map.ofList
                    [ SelectionCause.AlwaysClasses, [ "ProjA.TreeTests" ]
                      SelectionCause.ChangedSymbols, [ "ProjA.LibTests"; "ProjA.AppTests" ] ]
            Ran = Some ProjectRun.InFull }

    let wire = JsonSerializer.Serialize(ProjectAttribution.wire entry)

    test
        <@
            wire = """{"causes":["runtime-coverage","changed-symbols","always-classes"],"namedClasses":{"changed-symbols":["ProjA.LibTests","ProjA.AppTests"],"always-classes":["ProjA.TreeTests"]},"project":"ProjA","ran":"in-full"}"""
        @>

// --- the pure attribution --------------------------------------------------------

let private sources: SelectionSources =
    { SelectionSources.none with
        DependencyFanout = Set.ofList [ "ProjA" ]
        ChangedSymbols = Set.ofList [ "ProjA"; "ProjB" ]
        AlwaysClasses = Set.ofList [ "ProjB"; "ProjC" ]
        OutstandingFailure = Set.ofList [ "ProjD" ]
        NamedClasses =
            Map.ofList
                [ SelectionCause.ChangedSymbols,
                  Map.ofList [ "ProjA", [ "ProjA.LibTests" ]; "ProjB", [ "ProjB.SomeTests" ] ]
                  SelectionCause.AlwaysClasses,
                  Map.ofList [ "ProjB", [ "ProjB.TreeTests" ]; "ProjC", [ "ProjC.TreeTests" ] ] ] }

[<Fact(Timeout = 10000)>]
let ``each selected project names every source that selected it, widest first`` () =
    let byProject =
        Map.ofList [ "ProjA", []; "ProjB", [ "ProjB.SomeTests" ]; "ProjC", [ "ProjC.TreeTests" ] ]

    let selection =
        Map.ofList
            [ "ProjA", ProjectInFull
              "ProjB", ProjectClasses(Set.ofList [ "ProjB.SomeTests" ])
              "ProjC", ProjectClasses(Set.ofList [ "ProjC.TreeTests" ]) ]

    test
        <@
            SelectionAttribution.attribute sources byProject selection
            |> List.map (fun a -> a.Project, a.Causes) = [ "ProjA",
                                                           [ SelectionCause.DependencyFanout
                                                             SelectionCause.ChangedSymbols ]
                                                           "ProjB",
                                                           [ SelectionCause.ChangedSymbols
                                                             SelectionCause.AlwaysClasses ]
                                                           "ProjC", [ SelectionCause.AlwaysClasses ] ]
        @>

[<Fact(Timeout = 10000)>]
let ``each cause keeps the classes it named, so a project run in full for one cause still shows what another named``
    ()
    =
    let byProject =
        Map.ofList [ "ProjA", []; "ProjB", [ "ProjB.SomeTests" ]; "ProjC", [ "ProjC.TreeTests" ] ]

    let selection =
        Map.ofList
            [ "ProjA", ProjectInFull
              "ProjB", ProjectClasses(Set.ofList [ "ProjB.SomeTests"; "ProjB.TreeTests" ])
              "ProjC", ProjectClasses(Set.ofList [ "ProjC.TreeTests" ]) ]

    let attributed =
        SelectionAttribution.attribute sources byProject selection
        |> List.map (fun a -> a.Project, (a.NamedClasses, a.Ran))
        |> Map.ofList

    // ProjA: dependency fanout took it whole, and the symbol edit still named its class.
    test
        <@
            attributed["ProjA"] = (Map.ofList [ SelectionCause.ChangedSymbols, [ "ProjA.LibTests" ] ],
                                   Some ProjectRun.InFull)
        @>

    test
        <@
            attributed["ProjB"] = (Map.ofList
                                       [ SelectionCause.ChangedSymbols, [ "ProjB.SomeTests" ]
                                         SelectionCause.AlwaysClasses, [ "ProjB.TreeTests" ] ],
                                   Some ProjectRun.Filtered)
        @>

    test
        <@
            attributed["ProjC"] = (Map.ofList [ SelectionCause.AlwaysClasses, [ "ProjC.TreeTests" ] ],
                                   Some ProjectRun.Filtered)
        @>

[<Fact(Timeout = 10000)>]
let ``a source naming a project the run did not select attributes nothing to it`` () =
    let byProject = Map.ofList [ "ProjA", [] ]
    let selection = Map.ofList [ "ProjA", ProjectInFull ]

    let attributed =
        SelectionAttribution.attribute sources byProject selection |> List.map _.Project

    test <@ attributed = [ "ProjA" ] @>

[<Fact(Timeout = 10000)>]
let ``an empty selection that still launched names the empty selection, not a source`` () =
    let selection = Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectInFull ]

    test
        <@
            SelectionAttribution.attribute sources Map.empty selection = [ { ProjectAttribution.ofCauses
                                                                                 "ProjA"
                                                                                 [ SelectionCause.EmptySelection ] with
                                                                               Ran = Some ProjectRun.InFull }
                                                                           { ProjectAttribution.ofCauses
                                                                                 "ProjB"
                                                                                 [ SelectionCause.EmptySelection ] with
                                                                               Ran = Some ProjectRun.InFull } ]
        @>

[<Fact(Timeout = 10000)>]
let ``every source maps to its own cause`` () =
    let all = Set.ofList [ "P" ]

    let every: SelectionSources =
        { FullSuite = all
          CoarseFallback = all
          EvidenceGap = all
          DependencyFanout = all
          RuntimeCoverage = all
          OutstandingFailure = all
          ChangedSymbols = all
          SymbolFreeEdit = all
          DeclaredFileEdit = all
          AlwaysClasses = all
          CompositionRootRestored = all
          NamedClasses = Map.empty }

    let causes =
        SelectionAttribution.attribute every (Map.ofList [ "P", [] ]) (Map.ofList [ "P", ProjectInFull ])
        |> List.collect _.Causes

    test
        <@
            causes = [ SelectionCause.FullSuite
                       SelectionCause.CoarseFallback
                       SelectionCause.EvidenceGap
                       SelectionCause.DependencyFanout
                       SelectionCause.RuntimeCoverage
                       SelectionCause.OutstandingFailure
                       SelectionCause.CompositionRootRestored
                       SelectionCause.ChangedSymbols
                       SelectionCause.SymbolFreeEdit
                       SelectionCause.DeclaredFileEdit
                       SelectionCause.AlwaysClasses ]
        @>

// --- the launch ------------------------------------------------------------------

let private config (project: string) (always: string list) : TestConfig =
    { Project = project
      Command = "sh"
      Args = "-c \"exit 0\""
      Group = "default"
      Environment = []
      FilterTemplate = Some "-- --filter-class {classes}"
      ClassJoin = "|"
      TimeoutSec = None
      ReportVerificationFormat = AutoDetect
      Starvation = None
      CheckSkip = None
      NameHungTests = false
      Weight = 1.0
      AlwaysClasses = always }

let private configs =
    [ config "ProjA" []; config "ProjB" [ "ProjB.GuardTests" ]; config "ProjC" [] ]

let private counts: FsHotWatch.ProjectModel.Counts =
    { Discovered = 3
      Loaded = 3
      OptionsMapped = 3
      Registered = 3 }

type private Fixture =
    { Handler: PluginHandler<TestPruneState, TestPruneMsg>
      Ctx: PluginCtx<TestPruneMsg>
      Scheduled: (SharedResourceState -> Async<TestPruneMsg>) option ref }

/// A plugin over an index in which `Lib.f` is covered by `ProjA.FreshTests` only, with
/// launches captured rather than started.
let private fixtureWithTraces (queriesOf: (Database -> ImpactQueries) option) (traces: TraceWiring option) =
    let root = isolatedRoot ()
    let dbPath = Path.Combine(root, "tp.db")
    let db = Database.create dbPath
    PendingQueueHelpers.seedCoveredSymbol db "Lib.f" "src/Lib.fs" "ProjA" "ProjA.FreshTests" "covers f"

    let handler =
        match queriesOf, traces with
        | None, None -> create dbPath root (Some configs) None None None None []
        | queriesOf, traces ->
            let queriesOf = queriesOf |> Option.defaultValue ImpactQueries.ofDatabase

            createWithQueries
                queriesOf
                (TimeSpan.FromMinutes 5.0)
                None
                (fun () -> Map.empty)
                dbPath
                TestPrune.Domain.WalkPolicy.FollowAll
                root
                (Some configs)
                None
                None
                None
                None
                []
                traces
                TestMode.initial

    let scheduled = ref None

    let ctx: PluginCtx<TestPruneMsg> =
        { ReportStatus = ignore
          ReportErrors = fun _ _ -> ()
          ClearErrors = ignore
          ClearAllErrors = ignore
          EmitBuildCompleted = ignore
          EmitTestRunStarted = ignore
          EmitTestProgress = ignore
          EmitTestRunCompleted = ignore
          EmitCommandCompleted = ignore
          Checker = Unchecked.defaultof<_>
          RepoRoot = root
          Post = ignore
          EnqueueExclusiveIntent = fun _ _ _ -> Task.FromResult(())
          StartSubtask = fun _ _ -> ()
          UpdateSubtask = fun _ _ -> ()
          EndSubtask = ignore
          ReportProgress = ignore
          AwaitAdmission = FsHotWatch.PluginFramework.Admission.unobserved
          Log = ignore
          CompleteWithTimeout = ignore
          WithholdFromCache = ignore
          RunExclusive = fun _ _ -> Claimed
          Processes = None
          RunExclusiveShared =
            fun _ _ work _ _ ->
                scheduled.Value <- Some work
                SharedClaimed
          SlotHolder = fun _ -> SlotHolder.Free
          DeclareBoundedWork = BoundedWork.undeclared
          FcsSuppressedCodes = Set.empty
          ProjectGraph =
            { ProjectGraphAccessor.none with
                ObserveModel = fun () -> FsHotWatch.ProjectModel.ofCompleted 1L counts } }

    { Handler = handler
      Ctx = ctx
      Scheduled = scheduled }

let private fixtureWith (queriesOf: (Database -> ImpactQueries) option) = fixtureWithTraces queriesOf None

let private fixture () = fixtureWith None

let private update (f: Fixture) state event =
    f.Handler.Update f.Ctx state event |> Async.RunSynchronously

let private finishedGreen (launch: TestRunLaunch) =
    let results =
        launch.Selection
        |> Map.map (fun _ selection ->
            match selection with
            | ProjectInFull -> TestsPassed("ok", false, TimeSpan.FromSeconds 1.0)
            | ProjectClasses _
            | ProjectExcept _ -> TestsPassed("ok", true, TimeSpan.FromSeconds 1.0))

    let runId = Guid.NewGuid()

    let started: TestRunStarted =
        { RunId = runId
          StartedAt = DateTime.UtcNow
          Origin = TestRunOrigin.Launched }

    let completed: TestRunCompleted =
        { RunId = runId
          TotalElapsed = TimeSpan.FromSeconds 1.0
          Outcome = Normal
          Results = results
          Verification = RunVerification.ofResults results }

    Custom(TestsFinished(started, completed, launch))

let private verified (f: Fixture) =
    let full =
        { fullSuiteLaunch [ "ProjA"; "ProjB"; "ProjC" ] with
            ModelGeneration = Some 1L }

    let state = update f f.Handler.Init (finishedGreen full)
    Assert.True(state.Earned.IsSome, "positive control: the full run earned evidence")
    state

let private buildAndLaunch (f: Fixture) state =
    f.Scheduled.Value <- None
    let launched = update f state (BuildCompleted BuildSucceeded)
    Assert.True(f.Scheduled.Value.IsSome, "the build must reach a launch")

    match f.Scheduled.Value.Value Ready |> Async.RunSynchronously with
    | TestsFinished(_, _, launch) -> launched, launch
    | other -> failwith $"expected TestsFinished, got %A{other}"

let private owing (symbol: string) (state: TestPruneState) =
    { state with
        ChangedSymbols = [ symbol ]
        Debt =
            { state.Debt with
                PendingQueue = Set.singleton symbol } }

let private testScope (f: Fixture) state =
    let command = f.Handler.Commands |> List.find (fst >> (=) "test-scope") |> snd

    let ctx: CommandCtx<TestPruneMsg> =
        { RepoRoot = f.Ctx.RepoRoot
          Log = ignore
          Post = ignore
          EnqueueExclusiveIntent = fun _ _ _ -> Task.FromResult(())
          IsRunning = fun _ -> false
          ProjectGraph = f.Ctx.ProjectGraph }

    PluginCommand.invoke command ctx state [||] |> Async.RunSynchronously

[<Fact(Timeout = 30000)>]
let ``a filtered launch attributes the covering project to the change and the declared one to its always-classes`` () =
    let f = fixture ()
    let state = verified f

    let _, launch = buildAndLaunch f (owing "Lib.f" state)

    // Each cause names the classes it selected, so the verdict can count them apart.
    test
        <@
            launch.SelectedBy = [ { ProjectAttribution.ofCauses "ProjA" [ SelectionCause.ChangedSymbols ] with
                                      NamedClasses =
                                          Map.ofList [ SelectionCause.ChangedSymbols, [ "ProjA.FreshTests" ] ]
                                      Ran = Some ProjectRun.Filtered }
                                  { ProjectAttribution.ofCauses "ProjB" [ SelectionCause.AlwaysClasses ] with
                                      NamedClasses = Map.ofList [ SelectionCause.AlwaysClasses, [ "ProjB.GuardTests" ] ]
                                      Ran = Some ProjectRun.Filtered } ]
        @>

[<Fact(Timeout = 30000)>]
let ``a cold launch attributes every project to the full-suite widening first`` () =
    let f = fixture ()

    let _, launch = buildAndLaunch f (owing "Lib.f" f.Handler.Init)

    test <@ launch.SelectedBy |> List.map _.Project = [ "ProjA"; "ProjB"; "ProjC" ] @>

    test
        <@
            launch.SelectedBy
            |> List.forall (fun e -> List.head e.Causes = SelectionCause.FullSuite)
        @>

[<Fact(Timeout = 30000)>]
let ``test-scope carries the attribution of the run it grades`` () =
    let f = fixture ()
    let state = verified f
    let launched, launch = buildAndLaunch f (owing "Lib.f" state)
    let completed = update f launched (finishedGreen launch)

    use reply = JsonDocument.Parse(testScope f completed)
    let root = reply.RootElement
    let kind = root.GetProperty("kind").GetString()
    test <@ kind = "filtered" @>

    let selectedBy =
        root.GetProperty("selectedBy").EnumerateArray()
        |> Seq.map (fun e ->
            e.GetProperty("project").GetString(),
            e.GetProperty("causes").EnumerateArray() |> Seq.map _.GetString() |> List.ofSeq)
        |> List.ofSeq

    test <@ selectedBy = [ "ProjA", [ "changed-symbols" ]; "ProjB", [ "always-classes" ] ] @>

[<Fact(Timeout = 30000)>]
let ``test-scope carries the attribution of a full run too`` () =
    let f = fixture ()
    let launched, launch = buildAndLaunch f (owing "Lib.f" f.Handler.Init)
    let completed = update f launched (finishedGreen launch)

    use reply = JsonDocument.Parse(testScope f completed)
    let root = reply.RootElement
    let kind = root.GetProperty("kind").GetString()
    let attributed = root.GetProperty("selectedBy").GetArrayLength()
    test <@ kind = "full" @>
    test <@ attributed = 3 @>

// --- what a launch is priced at, carried to the verdict's reply ------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a launch is priced from the recorded runs, and a project none recorded is named`` () =
    let root = isolatedRoot ()

    let priced = pricedSelectionIn root (fullSuiteLaunch [ "ProjA" ])

    test
        <@
            priced.Price = Some
                { SelectionPrice.Reading.EstimateMs = 0.0
                  SelectionPrice.Reading.PricedClasses = 0
                  SelectionPrice.Reading.UnpricedClasses = 0
                  SelectionPrice.Reading.UnpricedProjects = [ "ProjA" ] }
        @>

[<Fact(Timeout = 30000)>]
let ``test-scope carries the price of the run it grades`` () =
    let f = fixture ()
    let launched, launch = buildAndLaunch f (owing "Lib.f" (verified f))

    test
        <@
            launch.Price
            |> Option.exists (fun p -> p.UnpricedProjects = [ "ProjA"; "ProjB" ])
        @>

    let completed = update f launched (finishedGreen launch)

    use reply = JsonDocument.Parse(testScope f completed)
    let price = reply.RootElement.GetProperty("price")

    let unpriced =
        price.GetProperty("unpricedProjects").EnumerateArray()
        |> Seq.map _.GetString()
        |> List.ofSeq

    test <@ unpriced = [ "ProjA"; "ProjB" ] @>
    let estimate = price.GetProperty("estimateMs").GetDouble()
    test <@ estimate = 0.0 @>

// --- the top seeds by fanout -----------------------------------------------------

[<Fact(Timeout = 10000)>]
let ``a wide selection names its seeds by the tests each alone selects, widest first, at most five`` () =
    let alone =
        Map.ofList [ "a", 10; "b", 700; "c", 700; "d", 1; "e", 40; "f", 90; "g", 5 ]

    let reading =
        SeedFanoutReading.ofSelection
            WideSelectionTests
            MaxSeedsToAttribute
            800
            (Map.keys alone |> List.ofSeq)
            (fun s -> alone.[s])

    test
        <@
            reading = SeedFanoutReading.Top
                [ { Seed = "b"; Tests = 700 }
                  { Seed = "c"; Tests = 700 }
                  { Seed = "f"; Tests = 90 }
                  { Seed = "e"; Tests = 40 }
                  { Seed = "a"; Tests = 10 } ]
        @>

[<Fact(Timeout = 10000)>]
let ``a selection too narrow to attribute, or with too many seeds, says so and walks no seed`` () =
    let walked = ref 0

    let count (_: string) : int =
        walked.Value <- walked.Value + 1
        1

    test
        <@
            SeedFanoutReading.ofSelection WideSelectionTests MaxSeedsToAttribute WideSelectionTests [ "a" ] count = SeedFanoutReading.Narrow
        @>

    let many = [ for i in 0..MaxSeedsToAttribute -> $"s%d{i}" ]

    test
        <@
            SeedFanoutReading.ofSelection WideSelectionTests MaxSeedsToAttribute (WideSelectionTests + 1) many count = SeedFanoutReading
                .OverBudget(MaxSeedsToAttribute + 1)
        @>

    test <@ walked.Value = 0 @>

[<Fact(Timeout = 10000)>]
let ``every fanout reading has a wire kind`` () =
    let kinds =
        [ SeedFanoutReading.NoSelection
          SeedFanoutReading.Narrow
          SeedFanoutReading.OverBudget 3
          SeedFanoutReading.Top [ { Seed = "Lib.hub"; Tests = 9 } ] ]
        |> List.map (fun r -> JsonSerializer.Serialize(SeedFanoutReading.wire r))

    test
        <@
            kinds = [ """{"kind":"no-selection"}"""
                      """{"kind":"narrow"}"""
                      """{"kind":"over-budget","seeds":3}"""
                      """{"kind":"top","seeds":[{"seed":"Lib.hub","tests":9}]}""" ]
        @>

/// The index's `Lib.f` selects `count` tests in `ProjA`, one class each.
let private selecting (count: int) (db: Database) : ImpactQueries =
    { ImpactQueries.ofDatabase db with
        AffectedTests =
            fun _ ->
                [ for i in 1..count ->
                      { SymbolFullName = $"ProjA.T%d{i}.t"
                        TestProject = "ProjA"
                        TestClass = $"ProjA.T%d{i}"
                        TestMethod = "t" } ]
                |> TestPrune.AstAnalyzer.AffectedSelection.ofTests }

[<Fact(Timeout = 30000)>]
let ``a wide launch carries its top seeds by fanout, and test-scope sends them`` () =
    let f = fixtureWith (Some(selecting (WideSelectionTests + 100)))
    let state = verified f
    let launched, launch = buildAndLaunch f (owing "Lib.f" state)

    test
        <@
            launch.SeedFanout = SeedFanoutReading.Top
                [ { Seed = "Lib.f"
                    Tests = WideSelectionTests + 100 } ]
        @>

    let completed = update f launched (finishedGreen launch)
    use reply = JsonDocument.Parse(testScope f completed)
    let fanout = reply.RootElement.GetProperty("seedFanout")
    let kind = fanout.GetProperty("kind").GetString()
    let topSeed = fanout.GetProperty("seeds").[0].GetProperty("seed").GetString()
    test <@ kind = "top" @>
    test <@ topSeed = "Lib.f" @>

[<Fact(Timeout = 30000)>]
let ``a narrow launch says its fanout was not measured`` () =
    let f = fixture ()
    let state = verified f
    let _, launch = buildAndLaunch f (owing "Lib.f" state)
    test <@ launch.SeedFanout = SeedFanoutReading.Narrow @>

// --- shadow trace selection never changes a launch (AUTOMATION-975) -------------------

/// `tests.traces.select: "shadow"`, with a store at `.fshw/test-traces.db`.
let private shadowWiring: TraceWiring =
    { Policy =
        { Record = RecordEveryRun
          DbPath = ".fshw/test-traces.db"
          WeaveTests = WeaveTestSites
          FingerprintInputs = []
          FingerprintEnv = []
          VerifyTimeoutSec = 60
          Select = SelectShadow
          ShadowDbPath = Some ".fshw/shadow.db" }
      OptedOut = Set.empty
      WeaveOverrides = Map.empty
      Decide = fun _ _ _ _ _ -> Untraced None
      PredictFingerprint = fun _ _ _ -> Ok "E" }

/// A recorded run of ProjA whose complete trace of `ProjA.FreshTests.covers f` executed
/// nothing: the trace selection leaves the test out, where the static walk from `Lib.f`
/// selects it.
let private recordQuietTrace (root: string) =
    use store =
        TestPrune.Trace.TraceStore.Store.Open(Path.Combine(root, ".fshw", "test-traces.db"))

    store.RecordRun(
        { RunId = "r1"
          TestProject = "ProjA"
          TreeHash = "tree"
          EnvFingerprint = "E"
          RecordedAt = DateTimeOffset.UtcNow
          Kind = TestPrune.Trace.TraceStore.FullRun
          Status = TestPrune.Trace.TraceStore.Recorded
          Reason = ""
          StatsJson = "{}" },
        [ { Key = "T:1"
            Symbols = []
            Inputs = [] } ],
        [ { TestKey = TestPrune.Trace.TraceIngest.testKey "ProjA" "ProjA.FreshTests" "covers f"
            Status = Some TestPrune.Trace.Model.Passed
            Reasons = []
            ScopeKeys = [ "T:1" ] } ]
    )

    // Lib.f is probed: a change to it is one traces can verify, so R6 does not walk it.
    store.RecordSymbolFacts("ProjA", "E", TestPrune.Trace.TraceStore.ProbedFact, [ "Lib.f" ])

[<Fact(Timeout = 30000)>]
let ``an impact launch selects the same tests with shadow trace selection on as with it off`` () =
    let plain = fixture ()
    let _, without = buildAndLaunch plain (owing "Lib.f" (verified plain))

    let shadowed = fixtureWithTraces None (Some shadowWiring)
    recordQuietTrace shadowed.Ctx.RepoRoot
    let _, withShadow = buildAndLaunch shadowed (owing "Lib.f" (verified shadowed))

    // Positive control: shadow ran, and disagreed with the static selection.
    let reading = withShadow.TraceShadow.Value.Result |> List.exactlyOne

    test
        <@
            reading.Comparison.StaticOnly = set
                [ TestPrune.Trace.TraceIngest.testKey "ProjA" "ProjA.FreshTests" "covers f" ]
        @>

    // The pin: the launch is the one it would have been without shadow.
    test <@ withShadow.Selection = without.Selection @>
    test <@ withShadow.SelectedBy = without.SelectedBy @>
    test <@ without.TraceShadow.IsNone @>

/// How long a shadow held back by a test waits before it goes on by itself.
let private shadowHold = TimeSpan.FromSeconds 10.0

[<Fact(Timeout = 60000)>]
let ``a run starts its tests while a slow trace shadow is still being computed`` () =
    use testsStarted = new ManualResetEventSlim(false)
    use shadowDone = new ManualResetEventSlim(false)
    let startedFirst = ref false

    // The shadow asks for the fingerprint, and gets it only once the tests have started: a run
    // that waits for its shadow sits out the whole hold and starts them after it.
    let slow =
        { shadowWiring with
            PredictFingerprint =
                fun _ _ _ ->
                    startedFirst.Value <- testsStarted.Wait shadowHold
                    shadowDone.Set()
                    Ok "E" }

    let f = fixtureWithTraces None (Some slow)
    recordQuietTrace f.Ctx.RepoRoot
    let state = verified f

    let f =
        { f with
            Ctx =
                { f.Ctx with
                    EmitTestRunStarted = fun _ -> testsStarted.Set() } }

    buildAndLaunch f (owing "Lib.f" state) |> ignore

    test <@ shadowDone.Wait shadowHold @>
    test <@ startedFirst.Value @>

[<Fact(Timeout = 60000)>]
let ``a run completes while its trace shadow is still being computed`` () =
    use completed = new ManualResetEventSlim(false)
    let completedFirst = ref false

    let slow =
        { shadowWiring with
            PredictFingerprint =
                fun _ _ _ ->
                    completedFirst.Value <- completed.Wait shadowHold
                    Ok "E" }

    let f = fixtureWithTraces None (Some slow)
    recordQuietTrace f.Ctx.RepoRoot
    let launched, launch = buildAndLaunch f (owing "Lib.f" (verified f))
    update f launched (finishedGreen launch) |> ignore
    completed.Set()

    test <@ launch.TraceShadow.Value.Result.Length = 1 @>
    test <@ completedFirst.Value @>

// --- the composition-root fail-safe ----------------------------------------------

/// `App.handler` reaches `ProjA` directly and through the fixture boot, and `ProjC` only
/// through the boot. With the marker, the barrier narrows `ProjA` to `ProjA.Direct` and
/// empties `ProjC`, so the fail-safe restores `ProjC` whole; without it nothing is cut.
let private indexRestoringGraph (f: Fixture) (marked: bool) =
    let symbol name file : TestPrune.AstAnalyzer.SymbolInfo =
        { FullName = name
          Kind = TestPrune.AstAnalyzer.Function
          Location = TestPrune.AstAnalyzer.InSource(file, 1, 5, "") }

    let edge from target : TestPrune.AstAnalyzer.Dependency =
        { FromSymbol = from
          ToSymbol = target
          Kind = TestPrune.AstAnalyzer.Calls
          Source = "core" }

    let testIn project cls : TestPrune.AstAnalyzer.TestMethodInfo =
        { SymbolFullName = $"%s{cls}.t"
          TestProject = project
          TestClass = cls
          TestMethod = "t" }

    let analysis: TestPrune.AstAnalyzer.AnalysisResult =
        { Symbols =
            [ symbol "App.handler" "src/App.fs"
              symbol "App.routes" "src/App.fs"
              symbol "Fixture.boot" "tests/Fixture.fs"
              symbol "ProjA.Direct.t" "tests/ProjA.fs"
              symbol "ProjA.Booted.t" "tests/ProjA.fs"
              symbol "ProjC.Booted.t" "tests/ProjC.fs" ]
          Dependencies =
            [ edge "App.routes" "App.handler"
              edge "Fixture.boot" "App.routes"
              edge "ProjA.Direct.t" "App.handler"
              edge "ProjA.Booted.t" "Fixture.boot"
              edge "ProjC.Booted.t" "Fixture.boot" ]
          TestMethods =
            [ testIn "ProjA" "ProjA.Direct"
              testIn "ProjA" "ProjA.Booted"
              testIn "ProjC" "ProjC.Booted" ]
          Attributes =
            if marked then
                [ { SymbolFullName = "App.routes"
                    AttributeName = "CompositionRootAttribute"
                    ArgsJson = "[]" } ]
            else
                []
          ParentLinks = []
          Diagnostics = TestPrune.AstAnalyzer.AnalysisDiagnostics.Zero }

    let db = Database.create (Path.Combine(f.Ctx.RepoRoot, "tp.db"))
    db.RebuildProjects([ analysis ])

let private causesOnTheWire (reply: string) (project: string) =
    let scope =
        reply
        |> FsHotWatch.Cli.IpcParsing.parseTestRunReport
        |> VerdictFixtures.scopeOnTheWire

    scope.["selectedBy"].AsArray()
    |> Seq.find (fun e -> e.["project"].GetValue<string>() = project)
    |> fun e -> e.["causes"].AsArray() |> Seq.map (fun c -> c.GetValue<string>()) |> List.ofSeq

[<Fact(Timeout = 30000)>]
let ``a project the barrier emptied is attributed to the fail-safe in the verdict, and one it narrowed is not`` () =
    let f = fixture ()
    let state = verified f
    indexRestoringGraph f true

    let launched, launch = buildAndLaunch f (owing "App.handler" state)

    test
        <@
            launch.SelectedBy |> List.map (fun a -> a.Project, a.Causes, a.NamedClasses) = [ "ProjA",
                                                                                             [ SelectionCause.ChangedSymbols ],
                                                                                             Map.ofList
                                                                                                 [ SelectionCause.ChangedSymbols,
                                                                                                   [ "ProjA.Direct" ] ]
                                                                                             "ProjB",
                                                                                             [ SelectionCause.AlwaysClasses ],
                                                                                             Map.ofList
                                                                                                 [ SelectionCause.AlwaysClasses,
                                                                                                   [ "ProjB.GuardTests" ] ]
                                                                                             "ProjC",
                                                                                             [ SelectionCause.CompositionRootRestored
                                                                                               SelectionCause.ChangedSymbols ],
                                                                                             Map.ofList
                                                                                                 [ SelectionCause.CompositionRootRestored,
                                                                                                   [ "ProjC.Booted" ]
                                                                                                   SelectionCause.ChangedSymbols,
                                                                                                   [ "ProjC.Booted" ] ] ]
        @>

    // The barrier really narrowed ProjA: what it cut is out of the run.
    test <@ launch.Selection["ProjA"] = ProjectClasses(Set.singleton "ProjA.Direct") @>
    test <@ launch.Selection["ProjC"] = ProjectClasses(Set.singleton "ProjC.Booted") @>

    let reply = testScope f (update f launched (finishedGreen launch))
    test <@ causesOnTheWire reply "ProjC" = [ "composition-root-restored"; "changed-symbols" ] @>
    test <@ causesOnTheWire reply "ProjA" = [ "changed-symbols" ] @>

[<Fact(Timeout = 30000)>]
let ``an unbarriered selection never reports the fail-safe`` () =
    let f = fixture ()
    let state = verified f
    indexRestoringGraph f false

    let launched, launch = buildAndLaunch f (owing "App.handler" state)

    // Positive control: without the marker the same seed still selects both projects, so
    // the absence below is about the barrier and not about a launch that selects nothing.
    test
        <@
            launch.SelectedBy
            |> List.filter (fun e -> e.Project <> "ProjB")
            |> List.map (fun e -> e.Project, e.Causes) = [ "ProjA", [ SelectionCause.ChangedSymbols ]
                                                           "ProjC", [ SelectionCause.ChangedSymbols ] ]
        @>

    let reply = testScope f (update f launched (finishedGreen launch))
    test <@ not (reply.Contains "composition-root-restored") @>

[<Fact(Timeout = 30000)>]
let ``a fixture edited beside a symbol edit runs every project, not only the symbol's selection`` () =
    // The defect: the tree delta was consulted only when NOTHING was selected. A
    // non-symbol input (a fixture under a test project) edited alongside any symbol edit
    // ran only the symbol's classes, and the receipt that run earned spoke for the whole
    // new tree, the fixture's readers included, though none of them ran.
    let f = fixture ()
    let root = f.Ctx.RepoRoot
    let lib = Path.Combine(root, "src", "Lib.fs")
    let data = Path.Combine(root, "tests", "ProjC", "fixtures", "data.json")
    Directory.CreateDirectory(Path.GetDirectoryName lib) |> ignore
    Directory.CreateDirectory(Path.GetDirectoryName data) |> ignore
    File.WriteAllText(lib, "module Lib\nlet f () = 1\n")
    File.WriteAllText(data, """{ "expected": 1 }""")

    let tree = InputTrees.ReceiptInputTree.readTree root
    Assert.True(tree.IsSome, "positive control: the tree is readable")

    let full =
        { fullSuiteLaunch [ "ProjA"; "ProjB"; "ProjC" ] with
            ModelGeneration = Some 1L
            InputTree = tree }

    let state = update f f.Handler.Init (finishedGreen full)
    Assert.True(state.Earned.IsSome, "positive control: the full run earned evidence")

    File.WriteAllText(lib, "module Lib\nlet f () = 2\n")
    File.WriteAllText(data, """{ "expected": 2 }""")

    let _, launch = buildAndLaunch f (owing "Lib.f" state)

    test <@ launch.Selection |> Map.tryFind "ProjC" = Some ProjectInFull @>

[<Fact(Timeout = 30000)>]
let ``a declared file edited beside a symbol edit adds only its declaring class`` () =
    // The same edit as above, with the fixture declared: the declaration says who reads it,
    // so the other projects are not run for it (AUTOMATION-1597).
    let f = fixture ()
    let root = f.Ctx.RepoRoot
    let lib = Path.Combine(root, "src", "Lib.fs")
    let data = Path.Combine(root, "tests", "ProjC", "fixtures", "data.json")
    let db = Database.create (Path.Combine(root, "tp.db"))

    let reader: TestPrune.AstAnalyzer.TestMethodInfo =
        { SymbolFullName = "ProjC.DataTests.reads"
          TestProject = "ProjC"
          TestClass = "ProjC.DataTests"
          TestMethod = "reads" }

    db.RebuildProjects(
        [ { TestPrune.AstAnalyzer.AnalysisResult.Create(
                [ { FullName = reader.SymbolFullName
                    Kind = TestPrune.AstAnalyzer.SymbolKind.Value
                    Location = TestPrune.AstAnalyzer.InSource("tests/ProjC/Tests.fs", 1, 1, "h") } ],
                [],
                [ reader ]
            ) with
              Attributes =
                  [ { SymbolFullName = reader.SymbolFullName
                      AttributeName = "DependsOnFileAttribute"
                      ArgsJson = """["tests/ProjC/fixtures/data.json"]""" } ] } ]
    )

    Directory.CreateDirectory(Path.GetDirectoryName lib) |> ignore
    Directory.CreateDirectory(Path.GetDirectoryName data) |> ignore
    File.WriteAllText(lib, "module Lib\nlet f () = 1\n")
    File.WriteAllText(data, """{ "expected": 1 }""")

    let full =
        { fullSuiteLaunch [ "ProjA"; "ProjB"; "ProjC" ] with
            ModelGeneration = Some 1L
            InputTree = InputTrees.ReceiptInputTree.readTree root }

    let state = update f f.Handler.Init (finishedGreen full)
    Assert.True(state.Earned.IsSome, "positive control: the full run earned evidence")

    File.WriteAllText(lib, "module Lib\nlet f () = 2\n")
    File.WriteAllText(data, """{ "expected": 2 }""")

    // The checked batch of `Lib.fs` sealed the index at this tree.
    let checkedState =
        { owing "Lib.f" state with
            SealedTree = InputTrees.ReceiptInputTree.readTree root }

    let _, launch = buildAndLaunch f checkedState

    test <@ launch.Selection |> Map.tryFind "ProjA" = Some(ProjectClasses(set [ "ProjA.FreshTests" ])) @>
    test <@ launch.Selection |> Map.tryFind "ProjC" = Some(ProjectClasses(set [ "ProjC.DataTests" ])) @>

    test
        <@
            launch.SelectedBy
            |> List.find (fun entry -> entry.Project = "ProjC")
            |> _.Causes = [ SelectionCause.DeclaredFileEdit ]
        @>

/// `f` with a project graph: ProjC references `src/Data/Data.fsproj`, and ProjA references
/// `src/Lib/Lib.fsproj`, and nothing references `src/Tool/Tool.fsproj`. Every project file is on disk.
let private withProjectGraph (f: Fixture) : Fixture =
    let at (rel: string) =
        Path.GetFullPath(Path.Combine(f.Ctx.RepoRoot, rel))

    let dependents =
        Map.ofList
            [ at "src/Data/Data.fsproj", [ at "tests/ProjC/ProjC.fsproj" ]
              at "src/Lib/Lib.fsproj", [ at "tests/ProjA/ProjA.fsproj" ]
              at "src/Tool/Tool.fsproj", []
              at "tests/ProjA/ProjA.fsproj", []
              at "tests/ProjB/ProjB.fsproj", []
              at "tests/ProjC/ProjC.fsproj", [] ]

    for fsproj in dependents.Keys do
        Directory.CreateDirectory(Path.GetDirectoryName fsproj) |> ignore
        File.WriteAllText(fsproj, "<Project />")

    { f with
        Ctx =
            { f.Ctx with
                ProjectGraph =
                    { f.Ctx.ProjectGraph with
                        GetAllProjects = fun () -> dependents.Keys |> List.ofSeq
                        GetTransitiveDependentProjects =
                            fun fsproj -> Map.tryFind fsproj dependents |> Option.defaultValue [] } } }

/// The launch after a full green over the tree, then an edit of `symbol` in `src/Lib.fs`
/// beside an edit of each of `moved`. The index is sealed at the edited tree and holds `ProjB.DataTests`
/// declaring `tests/ProjB/data.json`.
let private launchAfterEditing (symbol: string) (moved: string list) =
    let f = fixture () |> withProjectGraph
    let root = f.Ctx.RepoRoot

    let write (rel: string) (text: string) =
        let path = Path.Combine(root, rel)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, text)

    let reader: TestMethodInfo =
        { SymbolFullName = "ProjB.DataTests.reads"
          TestProject = "ProjB"
          TestClass = "ProjB.DataTests"
          TestMethod = "reads" }

    (Database.create (Path.Combine(root, "tp.db")))
        .RebuildProjects(
            [ { AnalysisResult.Create(
                    [ { FullName = reader.SymbolFullName
                        Kind = SymbolKind.Value
                        Location = InSource("tests/ProjB/Tests.fs", 1, 1, "h") }
                      { FullName = "Unused.f"
                        Kind = SymbolKind.Function
                        Location = InSource("src/Unused.fs", 1, 1, "h") } ],
                    [],
                    [ reader ]
                ) with
                  Attributes =
                      [ { SymbolFullName = reader.SymbolFullName
                          AttributeName = "DependsOnFileAttribute"
                          ArgsJson = """["tests/ProjB/data.json"]""" } ] } ]
        )

    write "src/Lib.fs" "module Lib\nlet f () = 1\n"

    for rel in moved do
        write rel "<Project><!-- 1 --></Project>"

    let full =
        { fullSuiteLaunch [ "ProjA"; "ProjB"; "ProjC" ] with
            ModelGeneration = Some 1L
            InputTree = InputTrees.ReceiptInputTree.readTree root }

    let state = update f f.Handler.Init (finishedGreen full)
    Assert.True(state.Earned.IsSome, "positive control: the full run earned evidence")

    write "src/Lib.fs" "module Lib\nlet f () = 2\n"

    for rel in moved do
        write rel "<Project><!-- 2 --></Project>"

    let _, launch =
        buildAndLaunch
            f
            { owing symbol state with
                SealedTree = InputTrees.ReceiptInputTree.readTree root }

    launch

let private launchAfterMoving = launchAfterEditing "Lib.f"

[<Fact(Timeout = 30000)>]
let ``a project file and a declared file edited beside a symbol edit add only their readers`` () =
    // The land check of 2026-12-18 22:23Z in small (FSHW-174): 71 tests were selected, and a
    // `.fsproj` beside them made it 24,384.
    let launch = launchAfterMoving [ "src/Data/Data.fsproj"; "tests/ProjB/data.json" ]

    test
        <@
            launch.Selection = Map.ofList
                [ "ProjA", ProjectClasses(set [ "ProjA.FreshTests" ])
                  "ProjB", ProjectClasses(set [ "ProjB.GuardTests"; "ProjB.DataTests" ])
                  "ProjC", ProjectInFull ]
        @>

[<Fact(Timeout = 30000)>]
let ``a test project's own project file edited beside a symbol edit runs that project in full`` () =
    let launch = launchAfterMoving [ "tests/ProjA/ProjA.fsproj" ]

    test
        <@ launch.Selection = Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectClasses(set [ "ProjB.GuardTests" ]) ] @>

[<Fact(Timeout = 30000)>]
let ``a path no project is known to read still runs every project, and the log names that path alone`` () =
    let unknown = "tests/ProjC/fixtures/read-by-nobody-known.json"
    let lines = Collections.Concurrent.ConcurrentQueue<string>()

    let launch =
        use _ =
            FsHotWatch.Logging.installSink
                { Write = lines.Enqueue
                  Level = FsHotWatch.Logging.LogLevel.Info
                  File = None }

        launchAfterMoving [ "src/Data/Data.fsproj"; unknown ]

    test <@ launch.Selection = Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectInFull; "ProjC", ProjectInFull ] @>

    let named = lines |> Seq.filter (fun line -> line.Contains unknown) |> List.ofSeq

    test <@ named.Length = 1 @>
    test <@ named.Head.Contains "running every project in full" @>
    test <@ not (named.Head.Contains "Data.fsproj") @>

[<Fact(Timeout = 30000)>]
let ``a symbol edit alone stays the symbol's selection`` () =
    // Control for the test above: an edit that moved only an F# source file is answered
    // by its symbols, and must not widen to every project.
    let f = fixture ()
    let root = f.Ctx.RepoRoot
    let lib = Path.Combine(root, "src", "Lib.fs")
    Directory.CreateDirectory(Path.GetDirectoryName lib) |> ignore
    File.WriteAllText(lib, "module Lib\nlet f () = 1\n")

    let full =
        { fullSuiteLaunch [ "ProjA"; "ProjB"; "ProjC" ] with
            ModelGeneration = Some 1L
            InputTree = InputTrees.ReceiptInputTree.readTree root }

    let state = update f f.Handler.Init (finishedGreen full)
    Assert.True(state.Earned.IsSome, "positive control: the full run earned evidence")

    File.WriteAllText(lib, "module Lib\nlet f () = 2\n")

    let _, launch = buildAndLaunch f (owing "Lib.f" state)

    test <@ launch.Selection |> Map.containsKey "ProjC" |> not @>
    test <@ launch.Selection |> Map.tryFind "ProjA" = Some(ProjectClasses(set [ "ProjA.FreshTests" ])) @>

[<Fact(Timeout = 5000)>]
let ``movedBesideSymbols names every moved path that is not a compiled F# source file`` () =
    let tree (entries: (string * string) list) : InputTrees.ReceiptTree =
        { Identity = String.concat ";" (entries |> List.map (fun (p, h) -> p + "=" + h))
          Entries = entries }

    let before =
        tree
            [ "src/A.fs", "1"
              "src/Gone.fs", "1"
              "src/Tool.fsx", "1"
              "tests/P/data.json", "1"
              "tests/P/old.txt", "1" ]

    let after =
        tree
            [ "src/A.fs", "2"
              "src/New.fs", "1"
              "src/Script.fs", "1"
              "src/Tool.fsx", "2"
              "tests/P/data.json", "2" ]

    let compiled =
        Some(fun (rel: string) -> rel <> "src/Script.fs" && rel <> "src/Tool.fsx")

    // The symbol index holds `Tool.fsx` (a script the diff analyses, which no project
    // compiles), and not `Script.fs`.
    let indexed (rel: string) = rel = "src/Tool.fsx"

    // A compiled edit (`A.fs`), a compiled addition (`New.fs`), an indexed script (`Tool.fsx`)
    // and a removed `.fs` are the symbol diff's; an uncompiled, unindexed `.fs`, a fixture
    // and a removed non-source are not.
    let withModel =
        SymbolFreeEdit.movedBesideSymbols (Some before) (Some after) compiled indexed

    test <@ withModel = [ "src/Script.fs"; "tests/P/data.json"; "tests/P/old.txt" ] @>

    // No model publishing its files: an F# source path (`.fs`, `.fsi`, `.fsx`) is taken as
    // compiled.
    let withoutModel =
        SymbolFreeEdit.movedBesideSymbols (Some before) (Some after) None indexed

    test <@ withoutModel = [ "tests/P/data.json"; "tests/P/old.txt" ] @>

    // A tree that is not held names nothing.
    let notHeld = SymbolFreeEdit.movedBesideSymbols None (Some after) compiled indexed
    test <@ List.isEmpty notHeld @>

[<Fact(Timeout = 5000)>]
let ``a moved path costs its known readers, and one with none known costs every project`` () =
    // `src/Tool/Tool.fsproj` is a project no test project depends on: known, and read by none.
    let readers =
        Map.ofList
            [ "src/Lib/Lib.fsproj", set [ "P1"; "P2" ]
              "tests/P3/P3.fsproj", set [ "P3" ]
              "src/Tool/Tool.fsproj", Set.empty ]

    let costOf = MovedBesideSymbols.costOf (fun path -> Map.tryFind path readers)
    let known = [ "src/Lib/Lib.fsproj"; "tests/P3/P3.fsproj" ]
    let tool = [ "src/Tool/Tool.fsproj" ]

    test <@ costOf [] = MovedBesideSymbols.Nothing @>
    test <@ costOf known = MovedBesideSymbols.ReadBy(known, set [ "P1"; "P2"; "P3" ]) @>
    test <@ costOf tool = MovedBesideSymbols.ReadBy(tool, Set.empty) @>

    test
        <@
            costOf ("data/x.json" :: "src/Gone/Gone.fsproj" :: known) = MovedBesideSymbols.ReadersUnknown
                [ "data/x.json"; "src/Gone/Gone.fsproj" ]
        @>

[<Fact(Timeout = 5000)>]
let ``a project file's readers are known only from an available project model`` () =
    let graph =
        { ProjectGraphAccessor.none with
            ObserveModel = fun () -> FsHotWatch.ProjectModel.ofCompleted 1L counts
            GetAllProjects = fun () -> [ "/r/src/Lib/Lib.fsproj"; "/r/tests/P1/P1.fsproj"; "/r/tests/P2/P2.fsproj" ]
            GetTransitiveDependentProjects =
                fun fsproj ->
                    if fsproj = "/r/src/Lib/Lib.fsproj" then
                        [ "/r/src/App/App.fsproj"; "/r/tests/P1/P1.fsproj" ]
                    else
                        [] }

    let readersOf graph =
        projectFileReaders "/r" graph (set [ "P1"; "P2" ])

    test <@ readersOf graph "src/Lib/Lib.fsproj" = Some(set [ "P1" ]) @>
    test <@ readersOf graph "tests/P2/P2.fsproj" = Some(set [ "P2" ]) @>
    test <@ readersOf graph "src/Lib/data.json" = None @>

    // Between two models the graph may hold a project and not yet its dependents.
    let rediscovering =
        { graph with
            ObserveModel = fun () -> FsHotWatch.ProjectModel.Observation.Rediscovering 2L }

    test <@ readersOf rediscovering "src/Lib/Lib.fsproj" = None @>

[<Fact(Timeout = 30000)>]
let ``a project file beside a symbol the index does not hold never narrows the run to its readers`` () =
    // Nothing is selected for such a symbol, and an empty selection runs every project:
    // the readers of the project file must not become the whole selection.
    let launch = launchAfterEditing "Lib.notIndexed" [ "src/Data/Data.fsproj" ]

    test <@ launch.Selection = Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectInFull; "ProjC", ProjectInFull ] @>

[<Fact(Timeout = 30000)>]
let ``a path moved beside symbols no test covers still runs its readers`` () =
    // The "nothing to verify" skip speaks for the symbols alone. It used to end this launch
    // green with no test run, right after the log said every project would run.
    let projectFile = launchAfterEditing "Unused.f" [ "src/Data/Data.fsproj" ]

    test
        <@
            projectFile.Selection = Map.ofList
                [ "ProjB", ProjectClasses(set [ "ProjB.GuardTests" ]); "ProjC", ProjectInFull ]
        @>

    let unknown = launchAfterEditing "Unused.f" [ "tests/ProjC/fixtures/unknown.json" ]

    test <@ unknown.Selection = Map.ofList [ "ProjA", ProjectInFull; "ProjB", ProjectInFull; "ProjC", ProjectInFull ] @>

[<Fact(Timeout = 30000)>]
let ``a project file no test project depends on adds nothing beside symbols no test covers`` () =
    // Only the declared always-classes are left to run.
    let launch = launchAfterEditing "Unused.f" [ "src/Tool/Tool.fsproj" ]

    test <@ launch.Selection = Map.ofList [ "ProjB", ProjectClasses(set [ "ProjB.GuardTests" ]) ] @>

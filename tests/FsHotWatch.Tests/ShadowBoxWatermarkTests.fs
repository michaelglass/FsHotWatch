/// AUTOMATION-2212: a checkout with no full pass of its own restarts from the box's retained
/// green baseline (`tests.restartFromBoxBaseline`, AUTOMATION-1793), and its ledger then records
/// that pass, filed by ANOTHER checkout, as the watermark (`FullSuiteBaseline.Origin.Box`).
/// Today's check was green relative to it. The shadow filed baselines only from a watermark
/// run whose suites the publication held, so the per-checkout store held no `test-baseline`
/// for a project this checkout never passed in full, and the lookup read it as missing: 12
/// `stricter` check lines in intelligence's worker workspaces, 2026-12-10 to 12-14, each a few
/// minutes after a `box-baseline: adopted` line. Every time is a value the test chose.
module FsHotWatch.Tests.ShadowBoxWatermarkTests

open System
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Cli
open FsHotWatch.Cli.ShadowVerdict
open FsHotWatch.Tests.TestHelpers

let private t0 = DateTimeOffset(2026, 12, 14, 0, 18, 0, TimeSpan.Zero)

let private projects = [ "A.Tests"; "B.Tests" ]

/// What the configuration requires: the lint the verdict reports, and both projects.
let private configured: Configured =
    { RequiredPlugins = [ PluginInputs.RequiredPlugin.wholeTree "lint" "lint reads the whole tree" ]
      TestProjects = projects }

let private withStore (body: string -> OutcomeStore.Store -> unit) =
    withTempDir "box-watermark" (fun repo ->
        body
            repo
            (OutcomeStore.Store(
                { Root = storeRoot repo
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = 100_000_000L
                  Log = ignore }
            )))

/// The ledger a box-baseline restart writes: the retained pass of `passed`, run
/// `BaselineFixtures.runId`, earned in another checkout.
let private saveLedger (repo: string) (origin: FsHotWatch.TestPrune.FullSuiteBaseline.Origin) (passed: string list) =
    FsHotWatch.TestPrune.FullSuiteBaseline.save
        repo
        { RunId = BaselineFixtures.runId
          EarnedAt = BaselineFixtures.earnedAt
          Projects = Set.ofList passed
          Tree = Some "sha256:box-t"
          EarlierTrees = []
          Origin = origin }

/// A green check relative to `BaselineFixtures.baseline`, the run the ledger records.
let private greenCheck () =
    Verdict.create
        Verdict.Check
        (BaselineFixtures.reportOf (IpcParsing.ImpactFiltered(1, 2)))
        ({ Hash = "sha256:t1"
           FileCount = 1
           SkippedCount = 0
           DeclaredCount = 0
           AbsentDeclarationCount = 0 }
        : TreeHash.Tree)
        (Some [])
        (Verdict.Green BaselineFixtures.baseline)
        0
        [ { Name = "lint"
            Outcome = Verdict.PluginOutcome.Ok
            ElapsedMs = Some 1L
            Summary = None } ]
        []
        Verdict.CheckComparison.notRecorded
        []
        ProjectModelFixtures.available
        (fun _ -> Map.empty)

let private impactPass run project : Suite =
    { RunId = Some run
      Project = project
      Counts =
        { Total = 1
          Passed = 1
          Failed = 0
          Skipped = 0 }
      Passed = true
      FailedTests = Some []
      PassedTests = Set.empty
      Report = None }

/// What `ofVerdict` observes of that check, with the impact run r2 it graded: A ran one test
/// and passed, B was not selected.
let private observed (repo: string) : Observation =
    { ofVerdict repo (greenCheck ()) with
        Producer = "fshw 1"
        GradedRunId = Some "r2"
        Scope = GradedScope.ImpactFiltered
        Suites = [ impactPass "r2" "A.Tests" ]
        RunOrder = [ "r2" ]
        RecordedAt = t0 }

[<Fact>]
let ``a check green relative to the box's adopted pass is looked up green in a checkout that never passed in full`` () =
    withStore (fun repo store ->
        saveLedger repo FsHotWatch.TestPrune.FullSuiteBaseline.Origin.Box projects

        test
            <@ observeWith repo store None (collectDue store) configured (observed repo) = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``a box-adopted ledger that the green is relative to is observed as the box's pass of every project it names`` () =
    withTempDir "box-watermark" (fun repo ->
        saveLedger repo FsHotWatch.TestPrune.FullSuiteBaseline.Origin.Box projects

        let expected =
            Some(Watermark.BoxPass(BaselineFixtures.runId.ToString "N", Set.ofList projects))

        test <@ (ofVerdict repo (greenCheck ())).Watermark = expected @>)

// ---------------------------------------------------------------------------
// Never looser.
// ---------------------------------------------------------------------------

[<Fact>]
let ``an own watermark run the publication does not hold still files no baseline (positive control)`` () =
    // An own watermark may be a red full suite "accounted for": a run the publication does not
    // hold says nothing about which of its projects passed.
    withStore (fun repo store ->
        saveLedger repo FsHotWatch.TestPrune.FullSuiteBaseline.Origin.OwnRun projects
        let expected = Some(Watermark.Run(BaselineFixtures.runId.ToString "N"))
        test <@ (observed repo).Watermark = expected @>

        test
            <@
                observeWith repo store None (collectDue store) configured (observed repo) = LookupVerdict.Answer.Missing
                    [ "test:A.Tests"; "test:B.Tests" ]
            @>)

[<Fact>]
let ``a box ledger for another run than the green's is not the green's watermark`` () =
    withStore (fun repo store ->
        FsHotWatch.TestPrune.FullSuiteBaseline.save
            repo
            { RunId = Guid.Parse "c0000000-2212-4000-8000-000000002212"
              EarnedAt = BaselineFixtures.earnedAt
              Projects = Set.ofList projects
              Tree = Some "sha256:box-t"
              EarlierTrees = []
              Origin = FsHotWatch.TestPrune.FullSuiteBaseline.Origin.Box }

        let expected = Some(Watermark.Run(BaselineFixtures.runId.ToString "N"))
        test <@ (observed repo).Watermark = expected @>

        test
            <@
                observeWith repo store None (collectDue store) configured (observed repo) = LookupVerdict.Answer.Missing
                    [ "test:A.Tests"; "test:B.Tests" ]
            @>)

[<Fact>]
let ``a configured project the box's pass does not name earns no baseline from it`` () =
    withStore (fun repo store ->
        saveLedger repo FsHotWatch.TestPrune.FullSuiteBaseline.Origin.Box [ "A.Tests" ]

        test
            <@
                observeWith repo store None (collectDue store) configured (observed repo) = LookupVerdict.Answer.Missing
                    [ "test:B.Tests" ]
            @>)

[<Fact>]
let ``confirm never answers from the box's baselines`` () =
    // A baseline names no tree: it satisfies only `check`'s impact alternative. `confirm`
    // requires a full record of this tree, which the box's pass at another tree is not.
    withStore (fun repo store ->
        saveLedger repo FsHotWatch.TestPrune.FullSuiteBaseline.Origin.Box projects

        observeWith repo store None (collectDue store) configured (observed repo)
        |> ignore

        let confirmRead =
            { observed repo with
                Command = Verdict.Confirm
                Today = Class.Missing
                TodayOutcome = "stale"
                Suites = []
                GradedRunId = None
                Watermark = None
                Scope = GradedScope.Unscoped
                RecordedAt = t0.AddMinutes 1.0 }

        test
            <@
                observeReadWith repo store None configured confirmRead = LookupVerdict.Answer.Missing
                    [ "test:A.Tests"; "test:B.Tests" ]
            @>)

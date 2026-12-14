/// ADR-059 §7: the shadow files what a concluded publication established, looks the tree
/// up from the configured requirements, and logs how that compares with today's verdict.
/// Every time below is a value the test chose; nothing reads the wall clock.
module FsHotWatch.Tests.ShadowVerdictTests

open System
open System.IO
open System.Text.Json
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Cli
open FsHotWatch.Cli.ShadowVerdict
open FsHotWatch.Tests.TestHelpers

let private t0 = DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero)

let private counts total failed : OutcomeStore.Counts =
    { Total = total
      Passed = total - failed
      Failed = failed
      Skipped = 0 }

let private suite run project failed : Suite =
    { RunId = Some run
      Project = project
      Counts = counts 3 failed
      Passed = failed = 0
      FailedTests = Some [ for i in 1..failed -> $"%s{project}.t%d{i}" ]
      PassedTests = Set.empty
      Report = None }

/// A green confirm over tree T1 that ran both configured projects in full.
let private confirmGreen: Observation =
    { Command = Verdict.Confirm
      Tree = "sha256:t1"
      Producer = "fshw 1"
      Worktree = "/w"
      Today = Class.Green
      TodayOutcome = "green"
      ExitCode = 0
      Plugins =
        [ "build", Some OutcomeStore.Outcome.Pass
          "lint", Some OutcomeStore.Outcome.Pass ]
      DiagnosticsFailed = false
      GradedRunId = Some "r1"
      Watermark = None
      Scope = GradedScope.FullSuite
      Suites = [ suite "r1" "A.Tests" 0; suite "r1" "B.Tests" 0 ]
      RunOrder = []
      RecordedAt = t0
      OutcomeKeys = Map.empty }

let private projects = [ "A.Tests"; "B.Tests" ]

/// What the configuration requires: the plugins the observation reports, and both projects.
let private configured: Configured =
    { RequiredPlugins =
        [ PluginInputs.RequiredPlugin.wholeTree "build" "build reads the whole tree"
          PluginInputs.RequiredPlugin.wholeTree "lint" "lint reads the whole tree" ]
      TestProjects = projects }

let private withStore (body: string -> OutcomeStore.Store -> unit) =
    withTempDir "shadow" (fun repo ->
        let store =
            OutcomeStore.Store(
                { Root = storeRoot repo
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = 100_000_000L
                  Log = ignore }
            )

        body repo store)

let private at (path: string list) (n: Nodes.JsonNode) =
    path |> List.fold (fun (x: Nodes.JsonNode) (k: string) -> x[k]) n

let private str path n = (at path n).GetValue<string>()
let private flag path n = (at path n).GetValue<bool>()
let private num path n = (at path n).GetValue<int>()

let private logLines (repo: string) =
    File.ReadAllLines(logPath repo)
    |> Array.map (fun line -> Nodes.JsonNode.Parse(line, Nullable(), Text.Json.JsonDocumentOptions()))
    |> List.ofArray

[<Fact>]
let ``a green confirm is looked up green from what it recorded, and the log says they agree`` () =
    withStore (fun repo store ->
        let answer = observeWith repo store None (collectDue store) configured confirmGreen
        test <@ answer = LookupVerdict.Answer.Green @>
        let line = logLines repo |> List.exactlyOne
        test <@ (str [ "schema" ] line) = LogSchema @>
        test <@ (flag [ "agree" ] line) @>
        test <@ (str [ "direction" ] line) = "agree" @>
        test <@ (str [ "today"; "outcome" ] line) = "green" @>
        test <@ (str [ "lookup"; "outcome" ] line) = "green" @>
        // two plugins, diagnostics, two full suites and their two baselines
        test <@ (num [ "recorded" ] line) = 7 @>)

[<Fact>]
let ``a later publication that ran nothing answers from the records already on file`` () =
    // The restart case: a new daemon, nothing in memory, the same bytes. Today's verdict
    // could not conclude; the lookup still knows the tree was verified.
    withStore (fun repo store ->
        observeWith repo store None (collectDue store) configured confirmGreen |> ignore

        let ranNothing =
            { confirmGreen with
                Today = Class.Missing
                TodayOutcome = "incomplete"
                ExitCode = 3
                Suites = []
                GradedRunId = None
                RecordedAt = t0.AddMinutes 5.0 }

        test <@ observeWith repo store None (collectDue store) configured ranNothing = LookupVerdict.Answer.Green @>
        let line = logLines repo |> List.last
        test <@ (str [ "direction" ] line) = "looser" @>
        test <@ (num [ "recorded" ] line) = 0 @>)

[<Fact>]
let ``a store opened afresh over the same directory gives the same answer`` () =
    withStore (fun repo store ->
        observeWith repo store None (collectDue store) configured confirmGreen |> ignore

        let reopened =
            OutcomeStore.Store(
                { Root = storeRoot repo
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = 100_000_000L
                  Log = ignore }
            )

        let ranNothing =
            { confirmGreen with
                Today = Class.Missing
                Suites = [] }

        test
            <@ observeWith repo reopened None (collectDue reopened) configured ranNothing = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``another tree finds none of those records`` () =
    withStore (fun repo store ->
        observeWith repo store None (collectDue store) configured confirmGreen |> ignore

        let otherTree =
            { confirmGreen with
                Tree = "sha256:t2"
                Today = Class.Missing
                Suites = [] }

        test
            <@
                observeWith repo store None (collectDue store) configured otherTree = LookupVerdict.Answer.Missing
                    [ "plugin:build"; "plugin:lint"; "diagnostics"; "test:A.Tests"; "test:B.Tests" ]
            @>)

[<Fact>]
let ``a confirm that did not run a configured project is missing it, whatever today said`` () =
    withStore (fun repo store ->
        let onlyA =
            { confirmGreen with
                Suites = [ suite "r1" "A.Tests" 0 ] }

        test
            <@
                observeWith repo store None (collectDue store) configured onlyA = LookupVerdict.Answer.Missing
                    [ "test:B.Tests" ]
            @>

        test <@ (str [ "direction" ] (logLines repo |> List.last)) = "stricter" @>)

[<Fact>]
let ``a failed suite is red and records no baseline`` () =
    withStore (fun repo store ->
        let red =
            { confirmGreen with
                Today = Class.Red
                TodayOutcome = "red"
                ExitCode = 1
                Suites = [ suite "r1" "A.Tests" 1; suite "r1" "B.Tests" 0 ] }

        test
            <@
                observeWith repo store None (collectDue store) configured red = LookupVerdict.Answer.Red
                    [ "test:A.Tests" ]
            @>

        test <@ store.Lookup(baselineKey "A.Tests") = None @>
        test <@ store.Lookup(baselineKey "B.Tests") <> None @>)

[<Fact>]
let ``a failing plugin and a red diagnostic are both red`` () =
    withStore (fun repo store ->
        let red =
            { confirmGreen with
                Today = Class.Red
                Plugins =
                    [ "build", Some OutcomeStore.Outcome.Pass
                      "lint", Some OutcomeStore.Outcome.Fail ]
                DiagnosticsFailed = true }

        test
            <@
                observeWith repo store None (collectDue store) configured red = LookupVerdict.Answer.Red
                    [ "plugin:lint"; "diagnostics" ]
            @>)

[<Fact>]
let ``a plugin still running records nothing and is missing`` () =
    withStore (fun repo store ->
        let running =
            { confirmGreen with
                Plugins = [ "build", Some OutcomeStore.Outcome.Pass; "lint", None ] }

        test
            <@
                observeWith repo store None (collectDue store) configured running = LookupVerdict.Answer.Missing
                    [ "plugin:lint" ]
            @>)

[<Fact>]
let ``an impact-filtered check is green on its selection plus each project's full baseline`` () =
    withStore (fun repo store ->
        // A full green on an earlier tree earns each project's baseline.
        observeWith repo store None (collectDue store) configured { confirmGreen with Tree = "sha256:t0" }
        |> ignore

        let check =
            { confirmGreen with
                Command = Verdict.Check
                Tree = "sha256:t1"
                GradedRunId = Some "r2"
                Scope = GradedScope.ImpactFiltered
                Suites = [ suite "r2" "A.Tests" 0 ]
                RecordedAt = t0.AddMinutes 1.0 }

        // B.Tests had nothing selected: an impact pass of zero tests, under its baseline.
        test <@ observeWith repo store None (collectDue store) configured check = LookupVerdict.Answer.Green @>

        test
            <@
                (store.Lookup(testKey check "B.Tests" ImpactScope))
                |> Option.bind _.Counts
                |> Option.map _.Total = Some 0
            @>)

[<Fact>]
let ``an impact-filtered check with no full baseline is missing, as today's exit 3 is`` () =
    withStore (fun repo store ->
        let check =
            { confirmGreen with
                Command = Verdict.Check
                Today = Class.Missing
                TodayOutcome = "incomplete"
                ExitCode = 3
                Scope = GradedScope.ImpactFiltered
                Suites = [ suite "r1" "A.Tests" 0 ] }

        test <@ classOf (observeWith repo store None (collectDue store) configured check) = Class.Missing @>
        test <@ (flag [ "agree" ] (logLines repo |> List.last)) @>)

[<Fact>]
let ``an impact batch never stands in for the full suite under confirm`` () =
    withStore (fun repo store ->
        // A confirm whose graded run was full, plus an earlier impact batch of B only.
        let o =
            { confirmGreen with
                Suites = [ suite "r0" "B.Tests" 0; suite "r1" "A.Tests" 0 ] }

        test
            <@
                observeWith repo store None (collectDue store) configured o = LookupVerdict.Answer.Missing
                    [ "test:B.Tests" ]
            @>)

[<Fact>]
let ``direction names which side is greener`` () =
    test <@ direction Class.Green Class.Green = Direction.Agree @>
    test <@ direction Class.Missing Class.Green = Direction.Looser @>
    test <@ direction Class.Red Class.Green = Direction.Looser @>
    test <@ direction Class.Green Class.Missing = Direction.Stricter @>
    test <@ direction Class.Green Class.Red = Direction.Stricter @>
    test <@ direction Class.Red Class.Missing = Direction.RedVsMissing @>
    test <@ direction Class.Missing Class.Red = Direction.RedVsMissing @>

[<Fact>]
let ``the kill switch is 0 and only 0`` () =
    test <@ enabledBy null @>
    test <@ enabledBy "" @>
    test <@ enabledBy "1" @>
    test <@ not (enabledBy "0") @>
    test <@ not (enabledBy " 0 ") @>

[<Fact>]
let ``observe reads the configured test projects and never throws`` () =
    withTempDir "shadow-observe" (fun repo ->
        Directory.CreateDirectory(Path.Combine(repo, ".fshw")) |> ignore

        File.WriteAllText(
            Path.Combine(repo, ".fshw.json"),
            """{ "lint": true, "format": false, "tests": { "projects": [ { "project": "A.Tests" }, { "project": "B.Tests" } ] } }"""
        )

        test <@ configuredTestProjects repo = Ok [ "A.Tests"; "B.Tests" ] @>

        // Tests are configured, so the test plugin is required too.
        let withTestPrune =
            { confirmGreen with
                Plugins =
                    confirmGreen.Plugins
                    @ [ PluginActivity.TestPrunePluginName, Some OutcomeStore.Outcome.Pass ] }

        observe repo withTestPrune
        let line = logLines repo |> List.exactlyOne
        test <@ (str [ "lookup"; "outcome" ] line) = "green" @>

        // An unreadable config is never thrown, and is logged as a line that compared nothing.
        File.WriteAllText(Path.Combine(repo, ".fshw.json"), "{ not json")
        observe repo confirmGreen
        test <@ logLines repo |> List.length = 2 @>
        test <@ (str [ "direction" ] (logLines repo |> List.last)) = "not-compared" @>)

// ---------------------------------------------------------------------------
// `fshw verdict` reads (ADR-059 §7): the CURRENT tree looked up beside what the read reports.
// ---------------------------------------------------------------------------

let private publishedVerdictWith
    (lint: Verdict.PluginOutcome)
    (command: Verdict.Command)
    (outcome: Verdict.Outcome)
    (exitCode: int)
    =
    Verdict.create
        command
        (BaselineFixtures.reportOf (IpcParsing.FullSuite(2, None)))
        ({ Hash = "sha256:published"
           FileCount = 1
           SkippedCount = 0
           DeclaredCount = 0
           AbsentDeclarationCount = 0 }
        : TreeHash.Tree)
        (Some [])
        outcome
        exitCode
        [ { Name = "lint"
            Outcome = lint
            ElapsedMs = Some 1L
            Summary = None } ]
        []
        Verdict.CheckComparison.notRecorded
        []
        ProjectModelFixtures.available
        (fun _ -> Map.empty)

let private publishedVerdict = publishedVerdictWith Verdict.PluginOutcome.Ok

let private publishedRed () =
    publishedVerdictWith Verdict.PluginOutcome.Fail Verdict.Check Verdict.Red 1

let private greenConfirm () =
    publishedVerdict Verdict.Confirm (Verdict.Green BaselineFixtures.baseline) 0

[<Fact>]
let ``a read with no verdict on disk has nothing to compare`` () =
    test <@ ofRead "/w" (Verdict.Report.NoVerdict "none") "sha256:t1" "fshw 1" t0 = None @>

[<Fact>]
let ``a read that applies keeps the verdict's class, judged against the current tree and binary`` () =
    let o =
        ofRead "/w" (Verdict.Report.Applies(greenConfirm ())) "sha256:now" "fshw 2" t0
        |> Option.get

    test <@ o.Today = Class.Green @>
    test <@ o.TodayOutcome = "applies:green" @>
    test <@ o.Tree = "sha256:now" @>
    test <@ o.Producer = "fshw 2" @>
    test <@ o.Command = Verdict.Confirm @>
    test <@ List.isEmpty o.Suites @>
    test <@ o.RecordedAt = t0 @>

[<Fact>]
let ``a stale or in-flight read is no answer today`` () =
    let stale =
        ofRead "/w" (Verdict.Report.Stale(greenConfirm (), "moved")) "sha256:now" "fshw 1" t0
        |> Option.get

    let inFlight =
        ofRead "/w" (Verdict.Report.InFlight(greenConfirm (), "running")) "sha256:now" "fshw 1" t0
        |> Option.get

    test <@ (stale.Today, stale.TodayOutcome, stale.ExitCode) = (Class.Missing, "stale", 4) @>
    test <@ (inFlight.Today, inFlight.TodayOutcome, inFlight.ExitCode) = (Class.Missing, "in-flight", 6) @>

[<Fact>]
let ``a read answers from what publications filed, labels its line verdict, and files nothing`` () =
    withStore (fun repo store ->
        observeWith repo store None (collectDue store) configured confirmGreen |> ignore
        let before = List.length (allFilesUnder "*.json" (storeRoot repo))

        let read =
            { confirmGreen with
                Suites = []
                RecordedAt = t0.AddMinutes 3.0 }

        test <@ observeReadWith repo store None configured read = LookupVerdict.Answer.Green @>
        let line = logLines repo |> List.last
        test <@ (str [ "command" ] line) = "verdict" @>
        test <@ (str [ "direction" ] line) = "agree" @>
        test <@ (num [ "recorded" ] line) = 0 @>
        let after = List.length (allFilesUnder "*.json" (storeRoot repo))
        test <@ after = before @>)

[<Fact>]
let ``a stale read of a tree the store already verified is looser, not a disagreement about the code`` () =
    withStore (fun repo store ->
        observeWith repo store None (collectDue store) configured confirmGreen |> ignore

        let staleRead =
            { confirmGreen with
                Today = Class.Missing
                TodayOutcome = "stale"
                ExitCode = 4
                Suites = [] }

        test <@ observeReadWith repo store None configured staleRead = LookupVerdict.Answer.Green @>
        test <@ (str [ "direction" ] (logLines repo |> List.last)) = "looser" @>)

[<Fact>]
let ``observeRead with no tree hashed logs nothing`` () =
    withTempDir "shadow-read" (fun repo ->
        observeRead repo (Verdict.Report.NoVerdict "none") None
        test <@ not (File.Exists(logPath repo)) @>)

[<Fact>]
let ``observeRead logs a verdict line for a read with a tree, and a not-compared line when the config is unreadable``
    ()
    =
    withTempDir "shadow-read-io" (fun repo ->
        Directory.CreateDirectory(Path.Combine(repo, ".fshw")) |> ignore

        File.WriteAllText(
            Path.Combine(repo, ".fshw.json"),
            """{ "tests": { "projects": [ { "project": "A.Tests" } ] } }"""
        )

        let tree: TreeHash.Tree =
            { Hash = "sha256:now"
              FileCount = 1
              SkippedCount = 0
              DeclaredCount = 0
              AbsentDeclarationCount = 0 }

        observeRead repo (Verdict.Report.Stale(greenConfirm (), "moved")) (Some tree)
        let line = logLines repo |> List.exactlyOne
        test <@ (str [ "command" ] line) = "verdict" @>
        test <@ (str [ "tree" ] line) = "sha256:now" @>
        test <@ (str [ "today"; "outcome" ] line) = "stale" @>

        // No verdict to read: nothing to compare, nothing logged.
        observeRead repo (Verdict.Report.NoVerdict "none") (Some tree)
        test <@ logLines repo |> List.length = 1 @>

        // An unreadable config is never thrown, and is logged as a line that compared nothing.
        File.WriteAllText(Path.Combine(repo, ".fshw.json"), "{ not json")
        observeRead repo (Verdict.Report.Applies(greenConfirm ())) (Some tree)
        test <@ logLines repo |> List.length = 2 @>
        test <@ (str [ "direction" ] (logLines repo |> List.last)) = "not-compared" @>)

[<Fact>]
let ``a shadow that cannot write its log is logged and never thrown, on publication and read`` () =
    withTempDir "shadow-unwritable" (fun repo ->
        Directory.CreateDirectory(Path.Combine(repo, ".fshw")) |> ignore

        File.WriteAllText(
            Path.Combine(repo, ".fshw.json"),
            """{ "tests": { "projects": [ { "project": "A.Tests" } ] } }"""
        )

        // A FILE where the shadow directory belongs: every write under it fails.
        File.WriteAllText(directory repo, "in the way")

        let tree: TreeHash.Tree =
            { Hash = "sha256:now"
              FileCount = 1
              SkippedCount = 0
              DeclaredCount = 0
              AbsentDeclarationCount = 0 }

        observe repo confirmGreen
        observeRead repo (Verdict.Report.Applies(greenConfirm ())) (Some tree)
        test <@ File.Exists(directory repo) @>)

[<Fact>]
let ``a plugin still running in a read verdict records nothing and is required`` () =
    let v =
        Verdict.create
            Verdict.Check
            (BaselineFixtures.reportOf (IpcParsing.FullSuite(1, None)))
            ({ Hash = "sha256:published"
               FileCount = 1
               SkippedCount = 0
               DeclaredCount = 0
               AbsentDeclarationCount = 0 }
            : TreeHash.Tree)
            (Some [])
            (Verdict.Incomplete "still running")
            2
            [ { Name = "lint"
                Outcome = Verdict.PluginOutcome.Running
                ElapsedMs = None
                Summary = None }
              { Name = "build"
                Outcome = Verdict.PluginOutcome.TimedOut
                ElapsedMs = Some 1L
                Summary = None } ]
            []
            Verdict.CheckComparison.notRecorded
            []
            ProjectModelFixtures.available
            (fun _ -> Map.empty)

    let o =
        ofRead "/w" (Verdict.Report.Applies v) "sha256:now" "fshw 1" t0 |> Option.get

    test <@ o.Plugins = [ "lint", None; "build", Some OutcomeStore.Outcome.Fail ] @>
    test <@ o.TodayOutcome = "applies:incomplete" @>

// ---------------------------------------------------------------------------
// Step 7b: the daemon's K_P outcome keys (ADR-059 §16).
// ---------------------------------------------------------------------------

let private kpRecord (key: ActionKey.ActionKey) (outcome: OutcomeStore.Outcome) : OutcomeStore.Record =
    { Key = key
      Subject = "kp"
      Outcome = outcome
      Counts = None
      DurationMs = None
      Producer =
        { Binary = "fshw 1"
          Worktree = "/elsewhere"
          RunId = Some "r9" }
      RecordedAt = t0 }

let private withKpStore (body: string -> OutcomeStore.Store -> OutcomeStore.Store -> unit) =
    withStore (fun repo store ->
        let kp =
            OutcomeStore.Store(
                { Root = Path.Combine(repo, "kp-store")
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = 100_000_000L
                  Log = ignore }
            )

        body repo store kp)

let private kpA = ActionKey.create "test" [ "kp", "A" ]
let private kpB = ActionKey.create "test" [ "kp", "B" ]

/// A configuration with no plugins, for the observations below that report none.
let private pluginless = { configured with RequiredPlugins = [] }

/// A confirm over a tree no publication recorded, the daemon naming each project's K_P key.
let private freshTree =
    { confirmGreen with
        Today = Class.Missing
        Tree = "sha256:fresh"
        Suites = []
        Plugins = []
        OutcomeKeys = Map.ofList [ "A.Tests", kpA.Value; "B.Tests", kpB.Value ] }

[<Fact>]
let ``a project's K_P record satisfies its test requirement on a tree no publication recorded`` () =
    withKpStore (fun repo store kp ->
        kp.Record(kpRecord kpA OutcomeStore.Outcome.Pass) |> ignore
        kp.Record(kpRecord kpB OutcomeStore.Outcome.Pass) |> ignore

        // Every test is satisfied from the box-wide store; only the tree's own diagnostics
        // are still owed.
        test
            <@
                observeWith repo store (Some kp) (collectDue store) pluginless freshTree = LookupVerdict.Answer.Missing
                    [ "diagnostics" ]
            @>)

[<Fact>]
let ``a K_P fail is red, and a project the daemon named no key for is still missing`` () =
    withKpStore (fun repo store kp ->
        kp.Record(kpRecord kpA OutcomeStore.Outcome.Fail) |> ignore

        let onlyA =
            { freshTree with
                OutcomeKeys = Map.ofList [ "A.Tests", kpA.Value ] }

        test
            <@
                observeWith repo store (Some kp) (collectDue store) pluginless onlyA = LookupVerdict.Answer.Red
                    [ "test:A.Tests" ]
            @>)

[<Fact>]
let ``with no K_P store the named keys decide nothing`` () =
    withKpStore (fun repo store _ ->
        test
            <@
                observeWith repo store None (collectDue store) pluginless freshTree = LookupVerdict.Answer.Missing
                    [ "diagnostics"; "test:A.Tests"; "test:B.Tests" ]
            @>)

[<Fact>]
let ``a read looks the K_P keys up as well, and files nothing in either store`` () =
    withKpStore (fun repo store kp ->
        kp.Record(kpRecord kpA OutcomeStore.Outcome.Pass) |> ignore
        kp.Record(kpRecord kpB OutcomeStore.Outcome.Pass) |> ignore

        test
            <@
                observeReadWith repo store (Some kp) pluginless freshTree = LookupVerdict.Answer.Missing
                    [ "diagnostics" ]
            @>

        test <@ List.length (allFilesUnder "*.json" (Path.Combine(repo, "kp-store"))) = 2 @>)

[<Fact>]
let ``the K_P store is opened only when the daemon named keys to look up`` () =
    test <@ (kpStoreFor "/w" freshTree).IsSome @>
    test <@ (kpStoreFor "/w" confirmGreen).IsNone @>

// ---------------------------------------------------------------------------
// AUTOMATION-1428: the stricter disagreements seen on intelligence.
// ---------------------------------------------------------------------------

let private named run project (failed: string list) (passed: string list) : Suite =
    { RunId = Some run
      Project = project
      Counts =
        { Total = failed.Length + passed.Length
          Passed = passed.Length
          Failed = failed.Length
          Skipped = 0 }
      Passed = List.isEmpty failed
      FailedTests = Some failed
      PassedTests = Set.ofList passed
      Report = None }

/// An impact check over T1 graded from `r2`, after a full green over T0 earned both baselines.
let private checkAfterBaseline repo store (suites: Suite list) (order: string list) =
    observeWith repo store None (collectDue store) configured { confirmGreen with Tree = "sha256:t0" }
    |> ignore

    observeWith
        repo
        store
        None
        (collectDue store)
        configured
        { confirmGreen with
            Command = Verdict.Check
            Tree = "sha256:t1"
            GradedRunId = Some "r2"
            Scope = GradedScope.ImpactFiltered
            Suites = suites
            RunOrder = order
            RecordedAt = t0.AddMinutes 1.0 }

[<Fact>]
let ``a failure a later run of the same check passed again is superseded, as the outstanding-failure ledger clears it``
    ()
    =
    // Class (b): server land 2026-10-31 01:38, 08:07 and 09:10. Run r1 failed A.x; the
    // outstanding failure was re-selected and passed in r2, which today graded green. Both
    // records were filed at the publication's instant, and a tie goes to fail.
    withStore (fun repo store ->
        let suites =
            [ named "r1" "A.Tests" [ "A.x" ] [ "A.y" ]; named "r2" "A.Tests" [] [ "A.x" ] ]

        test <@ checkAfterBaseline repo store suites [ "r1"; "r2" ] = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``a later run that did not run the failed test again leaves the failure standing`` () =
    withStore (fun repo store ->
        let suites =
            [ named "r1" "A.Tests" [ "A.x" ] [ "A.y" ]; named "r2" "A.Tests" [] [ "A.y" ] ]

        test <@ checkAfterBaseline repo store suites [ "r1"; "r2" ] = LookupVerdict.Answer.Red [ "test:A.Tests" ] @>)

[<Fact>]
let ``a failure in the later run is never superseded by an earlier pass`` () =
    withStore (fun repo store ->
        let suites =
            [ named "r1" "A.Tests" [ "A.x" ] [ "A.y" ]; named "r2" "A.Tests" [] [ "A.x" ] ]

        test <@ checkAfterBaseline repo store suites [ "r2"; "r1" ] = LookupVerdict.Answer.Red [ "test:A.Tests" ] @>)

[<Fact>]
let ``a failure the report does not name is never superseded`` () =
    withStore (fun repo store ->
        let suites =
            [ { named "r1" "A.Tests" [ "A.x" ] [] with
                  FailedTests = None }
              named "r2" "A.Tests" [] [ "A.x" ] ]

        test <@ checkAfterBaseline repo store suites [ "r1"; "r2" ] = LookupVerdict.Answer.Red [ "test:A.Tests" ] @>)

[<Fact>]
let ``with no run order no run is later than another, and the failure stands`` () =
    withStore (fun repo store ->
        let suites =
            [ named "r1" "A.Tests" [ "A.x" ] [ "A.y" ]; named "r2" "A.Tests" [] [ "A.x" ] ]

        test <@ checkAfterBaseline repo store suites [] = LookupVerdict.Answer.Red [ "test:A.Tests" ] @>)

[<Fact>]
let ``an earlier impact failure is superseded by a later full run that passed it`` () =
    // Class (b), laptop land 2026-10-31 14:40: r1 (impact) failed A.x, then the graded r2
    // ran the whole suite green. The impact fail sat under another key than the full pass.
    withStore (fun repo store ->
        let check =
            { confirmGreen with
                Command = Verdict.Check
                GradedRunId = Some "r2"
                Suites =
                    [ named "r1" "A.Tests" [ "A.x" ] [ "A.y" ]
                      named "r2" "A.Tests" [] [ "A.x"; "A.y" ]
                      named "r2" "B.Tests" [] [ "B.x" ] ]
                RunOrder = [ "r1"; "r2" ] }

        test <@ observeWith repo store None (collectDue store) configured check = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``a baseline earned under one fshw binary still vouches for an impact check under the next`` () =
    // Class (a): server land 2026-10-31 17:22 and 18:10, the first checks on alpha.132 after
    // the baselines alpha.130 filed at 15:53. Today's full-suite watermark is not per binary.
    withStore (fun repo store ->
        observeWith repo store None (collectDue store) configured { confirmGreen with Tree = "sha256:t0" }
        |> ignore

        let check =
            { confirmGreen with
                Command = Verdict.Check
                Tree = "sha256:t1"
                Producer = "fshw 2"
                GradedRunId = Some "r2"
                Scope = GradedScope.ImpactFiltered
                Suites = [ suite "r2" "A.Tests" 0 ]
                RecordedAt = t0.AddMinutes 1.0 }

        test <@ observeWith repo store None (collectDue store) configured check = LookupVerdict.Answer.Green @>)

[<Fact>]
let ``a full-suite run whose publication did not conclude still earns each passing project's baseline`` () =
    // Class (a): server land 2026-10-30 22:49, run 248f25ac earned today's watermark and its
    // publication was incomplete, so the shadow filed nothing and every later check missed.
    withStore (fun repo store ->
        let incomplete =
            { confirmGreen with
                Tree = "sha256:t0"
                Today = Class.Missing
                TodayOutcome = "incomplete"
                ExitCode = 2
                Suites = [ suite "r1" "A.Tests" 0; suite "r1" "B.Tests" 1 ] }

        let records = recordsOf incomplete projects
        test <@ records |> List.map (fun r -> r.Key.Kind, r.Subject) = [ "test-baseline", "A.Tests" ] @>
        observeWith repo store None (collectDue store) configured incomplete |> ignore

        let check =
            { confirmGreen with
                Command = Verdict.Check
                Tree = "sha256:t1"
                GradedRunId = Some "r2"
                Scope = GradedScope.ImpactFiltered
                Suites = [ suite "r2" "A.Tests" 0; suite "r2" "B.Tests" 0 ]
                RecordedAt = t0.AddMinutes 1.0 }

        // B's full run failed, so only A has a baseline; B is missing, not green.
        test
            <@
                observeWith repo store None (collectDue store) configured check = LookupVerdict.Answer.Missing
                    [ "test:B.Tests" ]
            @>)

[<Fact>]
let ``an unconcluded impact-filtered publication files nothing at all`` () =
    let o =
        { confirmGreen with
            Today = Class.Missing
            Scope = GradedScope.ImpactFiltered }

    test <@ List.isEmpty (recordsOf o projects) @>

[<Fact>]
let ``a check's runs are ordered oldest first, a graded run it did not produce before them all`` () =
    let g n = Guid(sprintf "%032x" n)
    let token (n: int) = (g n).ToString "N"
    test <@ runOrder (Some(g 2)) [ g 1; g 2; g 3 ] = [ token 1; token 2; token 3 ] @>
    test <@ runOrder (Some(g 9)) [ g 1; g 2 ] = [ token 9; token 1; token 2 ] @>
    test <@ runOrder None [ g 1 ] = [ token 1 ] @>

[<Fact>]
let ``a report's test names are read by status, and an unnamed failure reads as none`` () =
    let report rows =
        $"""{{ "results": {{ "summary": {{ "tests": 3 }}, "tests": [ %s{rows} ] }} }}"""

    let names =
        Ctrf.tryTestNames (
            report
                """{ "name": "A.x", "status": "failed" }, { "name": "A.y", "status": "passed" }, { "name": "A.z", "status": "skipped" }"""
        )

    test
        <@
            names = Some
                { Failed = [ "A.x" ]
                  Passed = set [ "A.y" ] }
        @>

    test <@ Ctrf.tryTestNames (report """{ "status": "failed" }""") = None @>
    test <@ Ctrf.tryTestNames """{ "results": { "summary": {} } }""" = None @>
    test <@ Ctrf.tryTestNames "not json" = None @>
    test <@ Ctrf.tryTestNames "null" = None @>

[<Fact>]
let ``test names read a flattened report, skip rows they cannot read, and refuse an unnamed failure`` () =
    // No `results` wrapper; a passed row with no name, a numeric name, a non-object row and a
    // non-string status are each left out rather than read.
    let flat =
        """{ "tests": [ { "name": "A.y", "status": "passed" }, { "status": "passed" }, { "name": 7, "status": "passed" }, 3, { "name": "A.z", "status": 1 } ] }"""

    test <@ Ctrf.tryTestNames flat = Some { Failed = []; Passed = set [ "A.y" ] } @>
    test <@ Ctrf.tryTestNames """{ "tests": [ { "name": "", "status": "failed" } ] }""" = None @>
    test <@ Ctrf.tryTestNames """{ "tests": [ { "name": 1, "status": "failed" } ] }""" = None @>
    test <@ Ctrf.tryTestNames """{ "tests": {} }""" = None @>
    test <@ Ctrf.tryTestNames "[ 1 ]" = None @>

[<Fact>]
let ``test names are read from a report on disk, and a missing report reads as none`` () =
    withTempDir "ctrf-names" (fun dir ->
        let path = Path.Combine(dir, "A.Tests.ctrf.json")
        File.WriteAllText(path, """{ "results": { "tests": [ { "name": "A.x", "status": "failed" } ] } }""")

        test
            <@
                Ctrf.tryReadTestNames path = Some
                    { Failed = [ "A.x" ]
                      Passed = Set.empty }
            @>

        test <@ Ctrf.tryReadTestNames (Path.Combine(dir, "absent.ctrf.json")) = None @>
        test <@ Ctrf.tryReadTestNames dir = None @>)

[<Fact>]
let ``a publication files each record once`` () =
    // An impact check with an unselected project: its zero-test impact pass was listed twice,
    // so the line's `recorded` count named one record two times.
    let check =
        { confirmGreen with
            Command = Verdict.Check
            Scope = GradedScope.ImpactFiltered
            Suites = [ suite "r1" "A.Tests" 0 ] }

    let records = recordsOf check projects
    test <@ records |> List.countBy id |> List.forall (fun (_, n) -> n = 1) @>

[<Fact>]
let ``a direction and a class read back from their own tokens, and nothing else does`` () =
    for d in
        [ Direction.Agree
          Direction.Looser
          Direction.Stricter
          Direction.RedVsMissing ] do
        test <@ Direction.tryParse (Direction.token d) = Some d @>

    for c in [ Class.Green; Class.Red; Class.Missing ] do
        test <@ Class.tryParse (Class.token c) = Some c @>

    test <@ Direction.tryParse "sideways" = None @>
    test <@ Class.tryParse "amber" = None @>

// ---------------------------------------------------------------------------
// A watermark run with one red project earned no baselines at all (AUTOMATION-1536). Its
// own publication was red, so it named no run; the later green publication named the run
// but did not carry its suites. The projects that passed read as missing.
// ---------------------------------------------------------------------------

[<Fact>]
let ``a red publication names the run the watermark records`` () =
    withStore (fun repo _ ->
        let runId = Guid.NewGuid()

        FsHotWatch.TestPrune.FullSuiteBaseline.save
            repo
            { RunId = runId
              EarnedAt = DateTime.UtcNow
              Projects = Set.ofList projects
              Tree = None
              EarlierTrees = []
              Origin = FsHotWatch.TestPrune.FullSuiteBaseline.Origin.OwnRun }

        let observation = ofVerdict repo (publishedRed ())
        let expected = Some(Watermark.Run(runId.ToString "N"))
        test <@ observation.Watermark = expected @>)

[<Fact>]
let ``a red publication with no watermark names no run (positive control)`` () =
    withStore (fun repo _ ->
        let observation = ofVerdict repo (publishedRed ())
        test <@ observation.Watermark = None @>)

[<Fact>]
let ``a watermark run's passing project earns a baseline from a red publication, its red project none`` () =
    withStore (fun repo store ->
        let red =
            { confirmGreen with
                Command = Verdict.Check
                Tree = "sha256:t0"
                Today = Class.Red
                TodayOutcome = "red"
                ExitCode = 1
                GradedRunId = Some "r2"
                Watermark = Some(Watermark.Run "r1")
                Scope = GradedScope.ImpactFiltered
                Suites = [ suite "r1" "A.Tests" 0; suite "r1" "B.Tests" 1; suite "r2" "B.Tests" 1 ] }

        observeWith repo store None (collectDue store) configured red |> ignore

        let check =
            { confirmGreen with
                Command = Verdict.Check
                Tree = "sha256:t1"
                GradedRunId = Some "r3"
                Scope = GradedScope.ImpactFiltered
                Suites = [ suite "r3" "A.Tests" 0; suite "r3" "B.Tests" 0 ]
                RecordedAt = t0.AddMinutes 1.0 }

        test
            <@
                observeWith repo store None (collectDue store) configured check = LookupVerdict.Answer.Missing
                    [ "test:B.Tests" ]
            @>)

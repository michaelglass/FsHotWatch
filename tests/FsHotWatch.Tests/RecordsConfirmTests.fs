/// `confirm --from-records` (FSHW-204): each test project with a full green on record at its
/// current key, from a run a verdict graded green, is taken from that record, and every other
/// project runs whole. The verdicts are published by the CLI's own publisher, and the runs are
/// those of `TestEvidenceRunTests`' checkouts, which count what was LAUNCHED.
module FsHotWatch.Tests.RecordsConfirmTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.TestPrune
open FsHotWatch.Cli
open FsHotWatch.Cli.IpcParsing
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestEvidenceRunTests

/// The xUnit cap of a test here: up to three runs, each two `HangWaitMs` waits over in-process
/// work and a trivial child, so only a hang reaches it.
[<Literal>]
let private RecordsTestCapMs = 3 * SyncHangBackstopMs

/// The fshw build whose verdicts the publisher files: this process.
let private thisBuild = ContentHash.ofText CheckCache.producerIdentity

/// An earlier checkout's records: checkout `earner`, wired to the stores its verdicts are filed
/// in, and what a later checkout of the same bytes is wired to read.
type private Records =
    { Wiring: TestEvidenceRun.Wiring
      RootNamed: string -> string }

let private withRecords (body: Records -> string -> unit) =
    withRepo (fun store rootNamed ->
        let earner = rootNamed "earner"

        body
            { Wiring =
                { wiringFor store with
                    ProducerHash = thisBuild
                    Outcomes = Some(OutcomeStore.Wired.disk (OutcomeStore.openFor earner ignore) ignore) }
              RootNamed = rootNamed }
            earner)

let private setScope (scope: string) (c: Checkout) =
    c.Host.RunCommand("set-scope", [| scope |]) |> Async.RunSynchronously |> ignore

let private readRun (c: Checkout) =
    ScopeCommands.readTestRun (ScopeCommands.inProcess c.Host)

/// What a red verdict here is red for: a check other than the tests.
let private lintError: Verdict.RedCause =
    { Source = "lint"
      File = "src/X/Lib.fs"
      Severity = "error"
      Message = Verdict.RedCauseMessage.ofLedger "daemon.log" "lint" "src/X/Lib.fs" "a lint error"
      Kind = Verdict.AboutThisTree }

/// Publish `outcome` as the verdict on what `c`'s daemon reports now, as `check` or `confirm`
/// would, and return the report it graded and the verdict on disk.
let private publish (mode: CheckVerdict.CheckMode) (outcome: CheckVerdict.CheckOutcome) (c: Checkout) =
    let report = readRun c

    IpcOutput.publishVerdict
        c.Root
        []
        mode
        false
        report
        Verdict.NoReading
        Map.empty
        (match outcome with
         | CheckVerdict.CheckOutcome.FailuresFound -> [ lintError ]
         | _ -> [])
        ProjectModelFixtures.available
        (IpcOutput.SettledTree.capture c.Root [])
        outcome
    |> ignore

    match Verdict.read c.Root with
    | Verdict.Reading.Found v -> report, v
    | other -> failwith $"expected the published verdict, got %A{other}"

let private green = CheckVerdict.CheckOutcome.Clean BaselineFixtures.baseline

let private refused =
    CheckVerdict.CheckOutcome.Incomplete CheckVerdict.Unverified.Unconfirmed

/// Run a `check` in `root` and return its checkout and completion.
let private checkIn (records: Records) (root: string) =
    let c = checkout root (Some records.Wiring) false
    let _, completed = run c
    c, completed

/// The projects a `confirm --from-records` of `root` launched, and what it completed with.
let private confirmFromRecords (wiring: TestEvidenceRun.Wiring) (root: string) =
    let c = checkout root (Some wiring) false
    setScope RecordsScopeArgs c
    let launched, completed = run c
    c, launched, completed

[<Fact(Timeout = RecordsTestCapMs)>]
let ``with a graded full green on record for every project it launches nothing, and its full-scope verdict cites the run behind each``
    ()
    =
    withRecords (fun records earner ->
        let earned, completedEarned = checkIn records earner
        publish CheckVerdict.InnerLoop green earned |> ignore

        let c, launched, completed =
            confirmFromRecords records.Wiring (records.RootNamed "b")

        test <@ List.isEmpty launched @>
        test <@ reusedIn completed = testProjects @>
        test <@ completed.Verification = Ran RunScope.FullSuite @>

        let _, verdict = publish CheckVerdict.Confirmation green c
        test <@ verdict.Scope = FullSuite(3, Some FullSuiteCause.RecordsRequested) @>
        test <@ Verdict.isFullSuiteGreen verdict @>

        let cited =
            verdict.Suites
            |> List.map (fun suite -> suite.Project, suite.ReusedFrom |> Option.map _.RunId)
            |> List.sort

        let earnedBy = Some(completedEarned.RunId.ToString "N")
        test <@ cited = (testProjects |> List.map (fun project -> project, earnedBy)) @>)

[<Fact(Timeout = RecordsTestCapMs)>]
let ``a project with no record runs, whole and unfiltered, and no other does`` () =
    withRecords (fun records earner ->
        let earned, _ = checkIn records earner
        publish CheckVerdict.InnerLoop green earned |> ignore
        let b = records.RootNamed "b"
        edit b "Z" "let z = 2"
        let _, launched, completed = confirmFromRecords records.Wiring b
        test <@ launched = [ "TZ" ] @>
        test <@ reusedIn completed = [ "TX"; "TY" ] @>

        test
            <@
                match completed.Results["TZ"] with
                | TestsPassed(_, wasFiltered, _) -> not wasFiltered
                | _ -> false
            @>

        test <@ completed.Verification = Ran RunScope.FullSuite @>)

[<Fact(Timeout = RecordsTestCapMs)>]
let ``a project with a newer failure at its key runs`` () =
    withRecords (fun records earner ->
        let earned, _ = checkIn records earner
        publish CheckVerdict.InnerLoop green earned |> ignore
        // The same bytes, run in full elsewhere: TX fails there (the marker is in no closure).
        // That checkout files its greens in a store of its own, so TY's and TZ's stay graded.
        let flaky = records.RootNamed "flaky"
        write flaky "flake-TX" ""

        withRepo (fun ownStore _ ->
            run (checkout flaky (Some { records.Wiring with Store = ownStore }) true)
            |> ignore)

        let _, launched, completed =
            confirmFromRecords records.Wiring (records.RootNamed "b")

        test <@ launched = [ "TX" ] @>
        test <@ reusedIn completed = [ "TY"; "TZ" ] @>)

/// Why a green in the evidence store has no verdict vouching for its run.
type Ungraded =
    | NoVerdict = 0
    | Refused = 1
    | Red = 2
    | RefusedThenGreen = 3
    | OtherFshwBuild = 4
    | OtherConfiguration = 5
    | NoOutcomeStore = 6

[<Theory(Timeout = RecordsTestCapMs)>]
[<InlineData(Ungraded.NoVerdict)>]
[<InlineData(Ungraded.Refused)>]
[<InlineData(Ungraded.Red)>]
[<InlineData(Ungraded.RefusedThenGreen)>]
[<InlineData(Ungraded.OtherFshwBuild)>]
[<InlineData(Ungraded.OtherConfiguration)>]
[<InlineData(Ungraded.NoOutcomeStore)>]
let ``a green counts only from a run graded green by the same fshw build under the same configuration``
    (ungraded: Ungraded)
    =
    withRecords (fun records earner ->
        let earned, _ = checkIn records earner

        let verdicts =
            match ungraded with
            | Ungraded.NoVerdict -> []
            | Ungraded.Refused -> [ refused ]
            | Ungraded.Red -> [ CheckVerdict.CheckOutcome.FailuresFound ]
            | Ungraded.RefusedThenGreen -> [ refused; green ]
            | _ -> [ green ]

        for outcome in verdicts do
            publish CheckVerdict.InnerLoop outcome earned |> ignore

        let wiring =
            match ungraded with
            | Ungraded.OtherFshwBuild ->
                { records.Wiring with
                    ProducerHash = "another build" }
            | Ungraded.NoOutcomeStore -> { records.Wiring with Outcomes = None }
            | _ -> records.Wiring

        let rootWith (name: string) =
            let root = records.RootNamed name

            if ungraded = Ungraded.OtherConfiguration then
                write root ".fshw.json" """{ "format": false }"""

            root

        // Positive control: the greens ARE on record at this checkout's keys, and an ordinary
        // check takes every one of them. Another configuration is another key, so there it
        // takes none.
        let launchedByCheck, _ = run (checkout (rootWith "control") (Some wiring) false)

        let takesNone = ungraded = Ungraded.OtherConfiguration
        test <@ launchedByCheck = (if takesNone then testProjects else []) @>

        let _, launched, completed = confirmFromRecords wiring (rootWith "b")
        test <@ launched = testProjects @>
        test <@ List.isEmpty (reusedIn completed) @>
        test <@ allGreen completed @>)

[<Fact>]
let ``a verdict record that cannot be read refuses the green, though a readable one graded it green`` () =
    // The unreadable record may be the verdict that refused the run.
    let store = OutcomeRecords.InMemoryOutcomeStore()

    let grading: GradedRun.Grading =
        { RunId = "run-1"
          Binary = "fshw-build" }

    let fullKey = (ActionKey.create "test" [ "project", "TX" ]).Value

    GradedRun.file store grading "/w" DateTimeOffset.UnixEpoch OutcomeStore.Outcome.Pass (Map.ofList [ "TX", fullKey ])
    test <@ GradedRun.refusal store grading fullKey = None @>

    store.PlantUnreadable((GradedRun.keyOf grading fullKey).Value, "torn.json", "permission denied")

    test
        <@
            GradedRun.refusal store grading fullKey = Some
                "what the verdict on run run-1 said could not be read: torn.json could not be read: permission denied"
        @>

[<Fact(Timeout = RecordsTestCapMs)>]
let ``a file the scan finds changed after the launch leaves no usable record`` () =
    // A cold daemon launches before its scan has checked a file. The verdict comes after the
    // scan, over a tree the run did not see, so it vouches for none of the run's greens.
    withRecords (fun records earner ->
        let earned, _ = checkIn records earner
        edit earner "X" "let found = 2"
        publish CheckVerdict.InnerLoop green earned |> ignore

        let _, launched, completed =
            confirmFromRecords records.Wiring (records.RootNamed "b")

        test <@ launched = testProjects @>
        test <@ List.isEmpty (reusedIn completed) @>)

[<Fact(Timeout = RecordsTestCapMs)>]
let ``an unreadable verification ledger takes nothing from records`` () =
    withRecords (fun records earner ->
        let earned, _ = checkIn records earner
        publish CheckVerdict.InnerLoop green earned |> ignore
        let b = records.RootNamed "b"
        write b ".fshw/test-prune/pending-verification.json" "{ not json"
        let _, launched, _ = confirmFromRecords records.Wiring b
        test <@ launched = testProjects @>)

[<Fact(Timeout = RecordsTestCapMs)>]
let ``plain confirm and confirm --fresh still launch every project over graded records`` () =
    withRecords (fun records earner ->
        let earned, _ = checkIn records earner
        publish CheckVerdict.InnerLoop green earned |> ignore

        for freshness in [ CheckVerdict.Freshness.MayReuse; CheckVerdict.Freshness.RequireNewRun ] do
            let c = checkout (records.RootNamed $"%A{freshness}") (Some records.Wiring) false
            ScopeCommands.requestConfirmScope freshness (ScopeCommands.inProcess c.Host)
            let launched, completed = run c
            test <@ launched = testProjects @>
            test <@ List.isEmpty (reusedIn completed) @>
            test <@ (readRun c).Scope = FullSuite(3, Some FullSuiteCause.Requested) @>)

[<Fact(Timeout = RecordsTestCapMs)>]
let ``on a warm daemon with nothing to launch the run it forces answers from records, and a plain confirm's does not``
    ()
    =
    withRecords (fun records earner ->
        let c, _ = checkIn records earner
        publish CheckVerdict.InnerLoop green c |> ignore

        let forced (freshness: CheckVerdict.Freshness) =
            let before = launches c |> List.length
            let completions = c.Completions.Count
            ScopeCommands.requestConfirmRun freshness (ScopeCommands.inProcess c.Host)
            waitUntilOr "the forced run's completion" (fun () -> c.Completions.Count > completions) HangWaitMs
            launches c |> List.skip before |> List.sort, Seq.last c.Completions

        let launched, completed = forced CheckVerdict.Freshness.RecordedOrNewRun
        test <@ List.isEmpty launched @>
        test <@ reusedIn completed = testProjects @>
        let report = readRun c
        test <@ report.RunId = Some completed.RunId @>
        test <@ report.Scope = FullSuite(3, Some FullSuiteCause.RecordsRequested) @>

        let launchedPlain, completedPlain = forced CheckVerdict.Freshness.MayReuse
        test <@ launchedPlain = testProjects @>
        test <@ List.isEmpty (reusedIn completedPlain) @>
        test <@ (readRun c).Scope = FullSuite(3, Some FullSuiteCause.ForceRun) @>)

[<Fact(Timeout = RecordsTestCapMs)>]
let ``the records scope ends with the run it was asked for`` () =
    withRecords (fun records earner ->
        let earned, _ = checkIn records earner
        publish CheckVerdict.InnerLoop green earned |> ignore
        let c, _, _ = confirmFromRecords records.Wiring (records.RootNamed "b")
        // A later check in the same daemon is impact-selected again: one edit, one project.
        edit c.Root "Z" "let z = 3"
        let launched, _ = run c
        test <@ launched = [ "TZ" ] @>
        test <@ (readRun c).Scope <> FullSuite(3, Some FullSuiteCause.RecordsRequested) @>)

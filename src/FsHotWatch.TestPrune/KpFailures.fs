/// The failures a full run filed at the K_P a project has NOW, which no run since has passed
/// (AUTOMATION-2211).
///
/// The test runner files every full run in the box-wide outcome store, under the K_P of the
/// inputs it ran over (ADR-059 §16). Another checkout's run at the same inputs files there too.
/// A check's outstanding-failure ledger holds only this checkout's reds, so a failure another
/// checkout's full run found at these very inputs was never re-run. The lookup read it and was
/// red while today was green (the land check of 2026-12-12T06:38Z on intelligence).
///
/// A check therefore re-selects, at launch, each test such a fail names. The run that passes
/// them files the fail's clearance (`TestFailureClearance`), and from then on nothing is
/// re-selected. A run that fails one is red today, as the lookup already was. These failures are
/// launch input only and never join the ledger: the store, not this checkout, remembers them.
module FsHotWatch.TestPrune.KpFailures

open FsHotWatch
open FsHotWatch.TestPrune.PluginTypes

/// The tests the newest record at a project's full-run key `full` names as failed, when it is a
/// fail no clearance names (`TestFailureClearance.lookupForCheck`). Empty for a pass, a cleared
/// fail, no record, and a fail whose report did not name every failure it counted. That last
/// case names no test to re-select, so it is left to the lookup.
let unclearedNamed (store: OutcomeRecords.IOutcomeStore) (full: ActionKey.KeyValue) : string list =
    match TestFailureClearance.lookupForCheck store full with
    | Some OutcomeStore.Outcome.Fail ->
        OutcomeStore.Through.lookupWithOutputs store full
        |> Option.bind (snd >> TestFailureClearance.failedTestsOf)
        |> Option.defaultValue []
    | Some OutcomeStore.Outcome.Pass
    | None -> []

/// The failures a launch re-selects: for each project's full-run key over the tree now
/// (`fullKeys`), the tests `unclearedNamed` names there. Each name is split at the test classes
/// `classesOf` gives for those projects (`TestReports.splitTestName`), so a method whose name
/// holds a dot still re-selects its own class.
let atLaunch
    (store: OutcomeRecords.IOutcomeStore)
    (classesOf: string list -> Set<string>)
    (fullKeys: Map<string, ActionKey.KeyValue>)
    : OutstandingFailure list =
    let named =
        fullKeys
        |> Map.toList
        |> List.map (fun (project, full) -> project, unclearedNamed store full)
        |> List.filter (snd >> List.isEmpty >> not)

    match named with
    | [] -> []
    | named ->
        let classes = classesOf (List.map fst named)

        [ for project, tests in named do
              for name in tests do
                  let className, methodName = TestReports.splitTestName classes name

                  { Project = project
                    Class = Some className
                    Method = Some methodName
                    File = $"<tests/%s{project}>"
                    Entry =
                      ErrorLedger.ErrorEntry.error
                          $"failed %s{name}: a full run at this project's current inputs failed it, and no run there has passed it since" } ]

/// `prior` with each failure of `fromKp` it does not already owe (the same test of the same
/// project).
let merge (prior: OutstandingFailure list) (fromKp: OutstandingFailure list) : OutstandingFailure list =
    let owed = prior |> List.map (fun f -> f.Project, f.Class, f.Method) |> Set.ofList

    prior
    @ (fromKp
       |> List.filter (fun f -> not (owed.Contains(f.Project, f.Class, f.Method))))

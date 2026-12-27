/// What the verdict that graded a test run said, on record beside what the run filed
/// (FSHW-204).
///
/// A project's green is filed when its RUN completes, before anyone has graded the run: the
/// check around it may still refuse it, end red or never finish. An ordinary reuse does not
/// ask. `confirm --from-records` does: it takes a project's green only when a verdict graded
/// the run that earned it, and every such verdict was green.
///
/// One record per graded run and configured project, in the box-wide outcome store: a pass
/// when the verdict was green, a fail for every other verdict. Its key names
///   * the run;
///   * the project's full-run key as the daemon computed it FOR THE VERDICT, once the scan had
///     settled. `.fshw.json` is an input of that key;
///   * the fshw build that gave the verdict.
/// So a green vouches for exactly one run of one project over one set of inputs, and a question
/// about any other finds nothing on record. A run launched while a cold daemon was still
/// scanning is vouched for only when the tree it ran on is the tree the verdict was given over:
/// on any other the daemon names no run, and nothing is filed.
module FsHotWatch.TestPrune.GradedRun

open System
open FsHotWatch

/// The record kind a run's grading is filed under.
[<Literal>]
let Kind = "graded-run"

/// A run, with the fshw build it is graded under.
type Grading =
    {
        RunId: string
        /// The fshw build (`Wiring.ProducerHash`).
        Binary: string
    }

/// The key of what a verdict said of `grading`'s run for the project whose full-run key is
/// `fullKey`.
let keyOf (grading: Grading) (fullKey: ActionKey.KeyValue) : ActionKey.ActionKey =
    ActionKey.create Kind [ "run", grading.RunId; "test", fullKey.Text; "binary", grading.Binary ]

/// File what a verdict given at `gradedAt` in `worktree` said of `grading`'s run, for each
/// project of `fullKeys` (project to full-run key, as computed for that verdict). A record that
/// cannot be filed costs a later `confirm --from-records` a run of the project, nothing here.
let file
    (store: OutcomeRecords.IOutcomeStore)
    (grading: Grading)
    (worktree: string)
    (gradedAt: DateTimeOffset)
    (said: OutcomeStore.Outcome)
    (fullKeys: Map<string, ActionKey.KeyValue>)
    : unit =
    fullKeys
    |> Map.iter (fun project fullKey ->
        let record: OutcomeStore.Record =
            { Key = keyOf grading fullKey
              Subject = project
              Outcome = said
              Counts = None
              DurationMs = None
              Producer =
                { Binary = grading.Binary
                  Worktree = worktree
                  RunId = Some grading.RunId }
              RecordedAt = gradedAt }

        OutcomeStore.Through.file store record None |> ignore)

/// Why no verdict vouches for the green `grading`'s run earned under `fullKey`, or `None` when
/// one does: a verdict on record graded it green, and none graded it otherwise. A record that
/// cannot be read may be the one that did, so it refuses.
let refusal (store: OutcomeRecords.IOutcomeStore) (grading: Grading) (fullKey: ActionKey.KeyValue) : string option =
    match OutcomeStore.Through.tryHistory store (keyOf grading fullKey).Value with
    | Error why -> Some $"what the verdict on run %s{grading.RunId} said could not be read: %s{why}"
    | Ok [] -> Some $"no verdict on record grades run %s{grading.RunId} at this key, by this fshw build"
    | Ok history when history |> List.exists (fun r -> r.Outcome <> OutcomeStore.Outcome.Pass) ->
        Some $"a verdict that graded run %s{grading.RunId} was not green"
    | Ok _ -> None

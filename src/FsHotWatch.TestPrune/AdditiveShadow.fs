/// AUTOMATION-1900 step 3: SHADOW mode for the additive project-model narrowing. Where a run
/// launched projects whole for want of a whole-project run under the current project model
/// (`SelectionCause.EvidenceGap`), this computes what `AdditiveModelChange.judge` WOULD decide
/// and logs it as one `additive-model:` line. It changes nothing: the whole-project runs stay
/// exactly as they are, and the land shadow reads the line from the daemon log.
///
/// It judges once the index is sealed at the tree, not at the launch (FSHW-229): a cold start
/// launches as soon as the build is done, when the index lacks the tree's analyses, or still
/// holds those of the baseline it was rebuilt from, which would agree with T whatever the
/// addition rebound. So the run's completion judges, before it files a baseline of its own; or,
/// when the scan outlasts the run, the seal that follows it does (`PluginState.ShadowOwed`).
///
/// The baseline is the retained box tree nearest the working files (`BoxBaseline.nearest`; a box
/// restart takes a farther one when it vouches for more projects), read whether or not
/// `tests.restartFromBoxBaseline` is on:
///   * BEFORE: T's compile model, filed with its `test-baseline` record (`CompileModel`);
///   * AFTER: every project's shape under the current model (`shapesIn`);
///   * the DIFF: T's manifest against the working tree;
///   * uses NOW: the impact index's core edges for the file;
///   * uses AT T: the analysis record T pinned for the file;
///   * the BLIND SPOTS (`BlindSpots`, log fields only): dropped edges in the relied-on files'
///     analyses at T, and whether one uses a member any analysis at T defines more than once.
module FsHotWatch.TestPrune.AdditiveShadow

open FsHotWatch
open FsHotWatch.TestPrune.AdditiveModelChange
open FsHotWatch.TestPrune.InputTrees

/// Why the shadow could not judge.
[<RequireQualifiedAccess>]
type NotJudged =
    | NoStore
    | NoTree
    /// The store retains no baseline this build can read: each one its index names, newest
    /// first, and why not.
    | NoRetainedBaseline of unreadable: (string * string) list
    /// The host publishes no project model.
    | NoModel
    /// T's record was filed before compile models were recorded, or its model did not read.
    | NoCompileModelAtT of tree: string
    | Failed of reason: string

/// A judgement against T: what `judge` decides, and the blind spots of the files it relied on
/// (log fields only).
type Judgement =
    { Tree: string
      Verdict: Verdict
      BlindSpots: BlindSpots }

/// What the shadow concluded for one launch.
[<RequireQualifiedAccess>]
type Outcome =
    | Judged of Judgement
    | NotJudged of NotJudged

/// What the shadow reads.
type Env =
    {
        Store: OutcomeRecords.IOutcomeStore option
        Root: string
        /// The working tree, which the index describes.
        Current: ReceiptTree option
        /// `shapesIn` now.
        ShapesNow: Map<string, ProjectShape> option
        /// A project's transitive dependents under the current model, by name.
        Dependents: string -> Set<string>
        /// The impact index's analysis identity per repo-relative path (`file_keys`).
        FileKeys: Map<string, string>
        /// The impact index's uses of a file now.
        UsesNow: string -> Set<SymbolUse>
    }

/// Every project's shape under the model `graph` publishes, by project name, under the checkout
/// `root`: the whole model as soon as it is discovered, whether or not a file of a project has
/// been checked. `None` when no model is available.
let shapesIn
    (root: string)
    (graph: FsHotWatch.PluginFramework.ProjectGraphAccessor)
    : Map<string, ProjectShape> option =
    graph.ObserveProjectOptions()
    |> Option.map (fun (_, projects) ->
        projects
        |> List.map (fun options ->
            AnalysisRecords.projectNameOf options.ProjectFileName, ProjectShape.ofOptions root options)
        |> Map.ofList)

/// `project`'s transitive dependents under `graph`, by name: none for a project it does not name.
let dependentsIn (graph: FsHotWatch.PluginFramework.ProjectGraphAccessor) (project: string) : Set<string> =
    match Map.tryFind project (FsHotWatch.TestPrune.ReceiptTransitions.ObservedModel.projectFiles graph) with
    | Some fsproj ->
        graph.GetTransitiveDependentProjects fsproj
        |> List.map System.IO.Path.GetFileNameWithoutExtension
        |> Set.ofList
    | None -> Set.empty

/// The uses among an index's edges for a file that the compiler resolved: the core analyser's.
/// An analysis record holds only those, and an extension's edges are no use the compiler made.
let coreUses (dependencies: TestPrune.AstAnalyzer.Dependency list) : Set<SymbolUse> =
    dependencies
    |> List.filter (fun d -> d.Source = TestPrune.AstAnalyzer.CoreSource)
    |> SymbolUses.ofDependencies

/// The paths whose content differs between T's manifest and the working tree, either way.
let private diffOf (manifest: (string * string) list) (current: (string * string) list) : Set<string> =
    let atT = Map.ofList manifest
    let now = Map.ofList current

    Seq.append
        (manifest |> Seq.filter (fun (path, hash) -> Map.tryFind path now <> Some hash))
        (current |> Seq.filter (fun (path, _) -> not (atT.ContainsKey path)))
    |> Seq.map fst
    |> Set.ofSeq

/// The analysis T pinned for `path`, or `None` when T pinned none or its record no longer reads.
let private analysisAtT
    (env: Env)
    (store: OutcomeRecords.IOutcomeStore)
    (record: TestBaseline.CheckoutRecord)
    (path: string)
    : TestPrune.AstAnalyzer.AnalysisResult option =
    match Map.tryFind path record.Analyses with
    | Some(TestBaseline.RowAnalysis.Pinned(identity, project, pinned)) ->
        let key = AnalysisRecords.keyOf identity path project

        if key.Value.Text <> pinned then
            None
        else
            AnalysisRecords.lookup store env.Root key
    | Some(TestBaseline.RowAnalysis.Unpinned _)
    | None -> None

/// What `judge` decides for the model change between T and now, and the blind spots of the
/// files it relied on.
let observe (env: Env) : Outcome =
    match env.Store, env.Current, env.ShapesNow with
    | None, _, _ -> Outcome.NotJudged NotJudged.NoStore
    | Some _, None, _ -> Outcome.NotJudged NotJudged.NoTree
    | Some _, Some _, None -> Outcome.NotJudged NotJudged.NoModel
    | Some store, Some current, Some shapesNow ->
        match BoxBaseline.nearest store env.Root current with
        | Error unreadable -> Outcome.NotJudged(NotJudged.NoRetainedBaseline unreadable)
        | Ok(record, _) when record.CompileModel.IsEmpty -> Outcome.NotJudged(NotJudged.NoCompileModelAtT record.Tree)
        | Ok(record, _) ->
            let projects =
                Seq.append (Map.keys record.CompileModel) (Map.keys shapesNow) |> Seq.distinct

            let models =
                { Before = record.CompileModel
                  After = shapesNow
                  Dependents = projects |> Seq.map (fun p -> p, env.Dependents p) |> Map.ofSeq
                  UsesAtT = Map.empty
                  UsesNow = Map.empty
                  Diff = diffOf record.Entries current.Entries }

            // The files whose uses decide it. With none, no analysis is read: a run that moved
            // no project's shape, the common one, costs its completion only the models.
            let relied = BlindSpots.reliedOn models

            // Every compiled file's analysis at T: the uses the comparison reads, and the
            // definitions an overload is detected from, in any project of T.
            let analysesAtT =
                if relied.IsEmpty then
                    Map.empty
                else
                    record.CompileModel
                    |> Map.values
                    |> Seq.collect _.CompileItems
                    |> Seq.distinct
                    |> Seq.choose (fun path -> analysisAtT env store record path |> Option.map (fun a -> path, a))
                    |> Map.ofSeq

            let change =
                { models with
                    UsesAtT =
                        relied
                        |> List.choose (fun path ->
                            Map.tryFind path analysesAtT
                            |> Option.map (fun analysis -> path, SymbolUses.ofAnalysis analysis))
                        |> Map.ofList
                    UsesNow =
                        relied
                        |> List.filter env.FileKeys.ContainsKey
                        |> List.map (fun path -> path, env.UsesNow path)
                        |> Map.ofList }

            Outcome.Judged
                { Tree = record.Tree
                  Verdict = judge change
                  BlindSpots = BlindSpots.ofAnalyses relied analysesAtT }

/// The outcome's one log line: `AdditiveModelChange.describe`'s for a verdict, with the tree it
/// was judged against and the blind-spot fields (`BlindSpots.describe`), or
/// `additive-model: not-judged reason=<token>`.
let describe (outcome: Outcome) : string =
    match outcome with
    | Outcome.Judged judged ->
        $"%s{AdditiveModelChange.describe judged.Verdict} tree=%s{judged.Tree} %s{BlindSpots.describe judged.BlindSpots}"
    | Outcome.NotJudged why ->
        let reason =
            match why with
            | NotJudged.NoStore -> "no-store"
            | NotJudged.NoTree -> "no-tree"
            | NotJudged.NoRetainedBaseline [] -> "no-retained-baseline unreadable=0"
            | NotJudged.NoRetainedBaseline((newest, why) :: _ as unreadable) ->
                $"no-retained-baseline unreadable=%d{unreadable.Length} newest=%s{newest} — %s{why}"
            | NotJudged.NoModel -> "no-project-model"
            | NotJudged.NoCompileModelAtT tree -> $"no-compile-model-at-t tree=%s{tree}"
            | NotJudged.Failed message -> $"error — %s{message}"

        $"additive-model: not-judged reason=%s{reason}"

/// The line `observer` concludes over `env`, never throwing: a shadow that fails is a line
/// saying so, not a failed completion.
let lineWith (observer: Env -> Outcome) (env: unit -> Env) : string =
    let outcome =
        try
            observer (env ())
        with ex ->
            Outcome.NotJudged(NotJudged.Failed $"%s{ex.GetType().Name}: %s{ex.Message}")

    describe outcome

/// AUTOMATION-1793 step 2 (intelligence ADR 0651, revised): a checkout with no full pass of
/// its own restarts from the box's retained green baseline, behind `tests.restartFromBoxBaseline`.
///
/// A land checks out a new merge every time, so its own suite has passed no tree and
/// `PluginSteps.restartBaselineIn` refuses: the land runs every project in full. Any checkout
/// that passed a tree T in full filed T's `test-baseline` record, pinning the analysis record
/// of every analysable file (step 1), and GC keeps those of the newest `RetainedTrees`. So:
///
///   1. CHOOSE, among those retained trees, the T whose pass vouches for the most projects now
///      (`judge`), and of those the one whose manifest differs least from the working files
///      (`distance`, FSHW-205). Trees are content identities: any green T is sound, and the
///      choice only decides how much runs. VCS ancestry plays no part.
///   2. RESOLVE every analysable file of T (`BaselineRebuild.resolveWith`), or pass T over for
///      the next best. With none left there is no baseline.
///   3. REBUILD the index at T: each resolved analysis written exactly as the cold scan writes a
///      live one (`FileCheckedHandler.indexedAnalysisOf`, `IndexMaintenance.writeAnalyses`), in
///      one transaction, with the `file_keys` identities T's manifest names; then SEAL it at T.
///   4. ADOPT T's runtime coverage for each project T's pass vouches for (AUTOMATION-2329), or
///      runtime selection would find no complete baseline and widen each to every test.
///
/// The restart then diffs T to T' through the existing path, as a daemon that had passed T
/// would. Every failure leaves the index not sealed at T, and is no baseline.
module FsHotWatch.TestPrune.BoxBaseline

open System
open System.IO
open FsHotWatch
open FsHotWatch.Events
open TestPrune.AstAnalyzer
open TestPrune.Domain
open FsHotWatch.TestPrune.InputTrees
open FsHotWatch.TestPrune.PluginState

/// The extensions of an F# source: a working file the manifest lacks counts as a source
/// difference only with one of these.
let private sourceExtensions = set [ ".fs"; ".fsi"; ".fsx" ]

/// Whether git ignores a repo-relative path under `root`, by the `.gitignore` files there.
let private gitIgnores (root: string) : string -> bool =
    let ignores = PathFilter.GitIgnores root

    fun path ->
        let absolute = Path.GetFullPath(Path.Combine(root, path))

        ignores.IsIgnored(absolute, false)
        || ignores.IsUnderIgnored(Path.GetDirectoryName absolute)

/// How far `record`'s manifest is from the working files `current` (path, content hash, as the
/// receipt tree hashes them): every manifest path whose hash differs or that the working files
/// lack, and every working file the manifest lacks, but for the paths `ignored` by git. Those
/// are generated (a build in T's checkout left them, a fresh one has none yet), so they say
/// nothing of how near two trees are, and 188 of them drowned the real differences (FSHW-205).
/// A path is a source when T analysed it, or, absent from T, when it is an F# source; every
/// other difference is non-source.
let distance
    (ignored: string -> bool)
    (record: TestBaseline.CheckoutRecord)
    (current: (string * string) list)
    : BoxDistance =
    let working = Map.ofList current
    let manifest = Map.ofList record.Entries

    let differing =
        (record.Entries
         |> List.filter (fun (path, hash) -> Map.tryFind path working <> Some hash)
         |> List.map fst)
        @ (current
           |> List.filter (fun (path, _) -> not (manifest.ContainsKey path))
           |> List.map fst)
        |> List.filter (ignored >> not)

    let isSource (path: string) =
        record.Analyses.ContainsKey path
        || (not (manifest.ContainsKey path)
            && sourceExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))

    { Differing = differing.Length
      NonSource = differing |> List.filter (isSource >> not) |> List.length }

/// The retained baselines (`TestBaseline.readRetained`), newest first: each tree with its
/// record, when that reads as a pass from this analyser build and its manifest hashes to its
/// tree, or why not. READ-ONLY.
let private readings
    (store: OutcomeRecords.IOutcomeStore)
    : (string * Result<TestBaseline.CheckoutRecord, string>) list =
    TestBaseline.readRetained store
    |> List.map (fun (tree, reading) ->
        tree,
        reading
        |> Result.bind (fun record ->
            if TreeHash.hashEntries record.Entries = record.Tree then
                Ok record
            else
                Error "its manifest does not hash to its tree"))

let private readable (readings: (string * Result<TestBaseline.CheckoutRecord, string>) list) =
    readings |> List.choose (snd >> Result.toOption)

/// The baselines a restart may rebuild from, newest first (`readings`). READ-ONLY.
let retained (store: OutcomeRecords.IOutcomeStore) : TestBaseline.CheckoutRecord list = readings store |> readable

/// `records` (newest first), nearest to `current` first: fewest non-source differences, then
/// fewest differences, then the newest.
let private nearestFirst
    (ignored: string -> bool)
    (records: TestBaseline.CheckoutRecord list)
    (current: ReceiptTree)
    : (TestBaseline.CheckoutRecord * BoxDistance) list =
    records
    |> List.map (fun record -> record, distance ignored record current.Entries)
    // A stable sort: of two as near, the newer stays first.
    |> List.sortBy (fun (_, d) -> d.NonSource, d.Differing)

/// Of `records` (newest first), the one nearest `current`, by its files alone: what a reader
/// with no projects to judge (`predict`, `AdditiveShadow`) takes for the one a restart rebuilds
/// from. `rebuild` also asks what each vouches for.
let choose
    (ignored: string -> bool)
    (records: TestBaseline.CheckoutRecord list)
    (current: ReceiptTree)
    : (TestBaseline.CheckoutRecord * BoxDistance) option =
    nearestFirst ignored records current |> List.tryHead

/// `choose` among the baselines `store` retains, for the checkout at `root`; or, with none that
/// reads here, each one its index names, newest first, and why it does not.
let nearest
    (store: OutcomeRecords.IOutcomeStore)
    (root: string)
    (current: ReceiptTree)
    : Result<TestBaseline.CheckoutRecord * BoxDistance, (string * string) list> =
    let found = readings store

    let unreadable =
        found
        |> List.choose (fun (tree, reading) ->
            match reading with
            | Ok _ -> None
            | Error why -> Some(tree, why))

    match choose (gitIgnores root) (readable found) current with
    | Some chosen -> Ok chosen
    | None -> Error unreadable

/// The K_P labels that digest only the verdict tree's file contents: the files under the
/// closure's project directories, under no project, and under other projects. A move in any
/// of them between T and the working tree is a path of the T to T' diff, which the restart
/// selects from (symbols) or widens for (a moved non-symbol path). Every other label
/// (toolchain, test configuration, options, packages, declared reads, environment, scope) is
/// outside that diff, so a move there refuses the project.
let treeContentLabels = set [ "closure"; "shared"; "otherProjects" ]

/// The K_P a full-run outcome record was filed under, read back from its key's labelled
/// inputs (`TestEvidenceRun.testActionKey`: each K_P label as `kp:<label>`, the K_P as `kp`).
/// `None` for a record whose key carries no K_P.
let private kpOf (record: OutcomeStore.Record) : TestEvidenceKey.Key option =
    let labels =
        record.Key.Inputs
        |> List.filter (fun (label, _) -> label.StartsWith("kp:", StringComparison.Ordinal))
        |> List.map (fun (label, digest) -> label.Substring 3, digest)

    record.Key.Inputs
    |> List.tryFind (fun (label, _) -> label = "kp")
    |> Option.map (fun (_, value) -> { Value = value; Labels = labels })

/// Every entry (path, digest) a project's content labels (`treeContentLabels`) are digested
/// from, as its K_P computes them: the closure's files, the shared files and other projects'
/// files, holes and known inputs included.
let contentInputs (inputs: TestEvidenceKey.Inputs) : (string * string) list =
    inputs.Closure @ inputs.Shared @ inputs.OtherProjects

/// Whether the T to T' diff answers a content input of `record`'s tree: a path T's manifest
/// names; a path the working tree `current` names, which that diff sees as added when T lacked
/// it (`SymbolFreeEdit.movedBesideSymbols` compares the two manifests, AUTOMATION-2044); or a
/// known input neither manifest holds whose digest is the one T recorded.
let covers (record: TestBaseline.CheckoutRecord) (current: ReceiptTree) : string -> string -> bool =
    let manifest = record.Entries @ current.Entries |> List.map fst |> Set.ofList

    fun path digest -> manifest.Contains path || Map.tryFind path record.KnownInputs = Some digest

/// A declared runtime read as a K_P holds it.
[<RequireQualifiedAccess>]
type private DeclaredRead =
    | Held of digest: string
    /// Nothing exists where the declaration points.
    | Absent

/// A K_P's `declared` entries by the path declared, a declaration nothing matches included.
let private declaredReads (entries: (string * string) list) : Map<string, DeclaredRead> =
    entries
    |> List.map (fun (path, digest) ->
        if digest = VerdictInputs.AbsentDeclaration then
            path.Replace(VerdictInputs.SentinelPrefix, ""), DeclaredRead.Absent
        else
            path, DeclaredRead.Held digest)
    |> Map.ofList

/// Every declared read that differs between T and now, in path order, and how.
let private declaredMoves (atT: (string * string) list) (now: (string * string) list) : string list =
    let before = declaredReads atT
    let after = declaredReads now

    Seq.append (Map.keys before) (Map.keys after)
    |> Seq.distinct
    |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b))
    |> Seq.choose (fun path ->
        match Map.tryFind path before, Map.tryFind path after with
        | b, a when b = a -> None
        | Some(DeclaredRead.Held _), Some(DeclaredRead.Held _) -> Some $"%s{path} changed"
        | Some(DeclaredRead.Held _), _ -> Some $"%s{path} went away"
        | _, Some(DeclaredRead.Held _) -> Some $"%s{path} added"
        | None, _ -> Some $"%s{path} newly declared, and absent"
        | Some DeclaredRead.Absent, _ -> Some $"%s{path} no longer declared, and absent at T")
    |> List.ofSeq

/// The label `declared` of a project whose declared reads moved, with every one that did
/// (FSHW-213). `atT` is what T's baseline recorded of them, and names them only when it digests
/// to the label of the K_P T passed at (`kp`): the baseline reads them in a later walk than
/// the run keyed them in. Without that (a baseline filed before they were recorded, too), the label alone.
let private declaredMoved
    (atT: Map<string, string> option)
    (kp: TestEvidenceKey.Key)
    (now: (string * string) list)
    : string =
    match atT |> Option.map Map.toList with
    | Some atT when
        kp.Labels
        |> List.contains (TestEvidenceKey.DeclaredLabel, TestEvidenceKey.digestEntries atT)
        ->
        let named = String.concat ", " (declaredMoves atT now)
        $"%s{TestEvidenceKey.DeclaredLabel} [%s{named}]"
    | _ -> TestEvidenceKey.DeclaredLabel

/// Whether T's full pass vouches for `project` now (`BoxProject`). Every K_P refusal is
/// re-checked here, through the reuse path's own `TestEvidenceRun.reuseRefusal`: the record
/// at the K_P T's baseline names must be the newest there and a pass, no newer fail may stand
/// at that K_P or at the project's CURRENT one, and nothing but the tree's file contents may
/// have moved between the two (`treeContentLabels`).
///
/// That last allowance holds only while the T to T' diff sees every input those labels digest.
/// The diff compares T's manifest with the working tree, so every entry the project's content
/// labels are computed from NOW (`contentInputs` of its `TestEvidenceKey.Inputs`, the very
/// entries the K_P is computed from) must be one `covered` accepts (`covers`): a path either
/// manifest names, or a known input unchanged since T. Any other refuses the project.
///
/// `declaredAtT` is each project's declared reads as T's baseline recorded them: a refusal names
/// the moved ones from it (`declaredMoved`), and nothing is refused or accepted by it.
let judgeProject
    (store: OutcomeRecords.IOutcomeStore)
    (fullKeys: Map<string, string>)
    (declaredAtT: Map<string, Map<string, string>>)
    (covered: string -> string -> bool)
    (currentInputs: Map<string, Result<TestEvidenceKey.Inputs, string>>)
    (compileInputs: Map<string, string * string>)
    (project: string)
    : BoxProject =
    let atT =
        match Map.tryFind project fullKeys |> Option.bind ActionKey.KeyValue.tryParse with
        | None -> Error "T's baseline names no full-run K_P for it"
        | Some key ->
            match OutcomeStore.Through.lookup store key with
            | None -> Error "no full-scope record at the K_P T's baseline names"
            | Some record when record.Outcome <> OutcomeStore.Outcome.Pass ->
                Error "its newest full-scope record at the K_P T's baseline names is not a pass"
            | Some record ->
                match kpOf record with
                | None -> Error "the record at the K_P T's baseline names carries no K_P"
                | Some kp -> Ok(kp, record.RecordedAt)

    let vouched =
        atT
        |> Result.bind (fun (kp, passedAt) ->
            match TestEvidenceRun.reuseRefusal (Some store) kp passedAt with
            | Some why -> Error $"at the K_P T's baseline names: %s{why}"
            | None -> Ok(kp, passedAt))
        |> Result.bind (fun (kp, passedAt) ->
            match Map.tryFind project currentInputs with
            | None -> Error "no current K_P: the project model does not name it as a configured test project"
            | Some(Error why) -> Error $"no current K_P: %s{why}"
            | Some(Ok inputs) -> Ok(kp, passedAt, inputs))
        |> Result.bind (fun (kp, passedAt, inputs) ->
            match
                contentInputs inputs
                |> List.filter (fun (path, digest) -> not (covered path digest))
                |> List.map fst
            with
            | [] -> Ok(kp, passedAt, inputs)
            | outside ->
                let paths = String.concat ", " outside
                Error $"its K_P covers inputs outside the baseline manifest: %s{paths}")
        |> Result.bind (fun (kp, passedAt, inputs) ->
            let now = TestEvidenceKey.compute inputs

            match
                TestEvidenceKey.moved kp.Labels now.Labels
                |> List.filter (treeContentLabels.Contains >> not)
            with
            | [] -> Ok(now, passedAt)
            | moved ->
                let names =
                    moved
                    |> List.map (fun label ->
                        if label = TestEvidenceKey.DeclaredLabel then
                            declaredMoved (Map.tryFind project declaredAtT) kp inputs.Declared
                        else
                            label)
                    |> String.concat ", "

                Error $"its K_P moved beyond the tree's file contents since T (%s{names})")
        |> Result.bind (fun (now, passedAt) ->
            match TestEvidenceRun.reuseRefusal (Some store) now passedAt with
            | Some why -> Error $"at its current K_P: %s{why}"
            | None -> Ok())
        |> Result.bind (fun () ->
            match Map.tryFind project compileInputs with
            | None -> Error "the project model publishes no compile-input identity for it"
            | Some inputs -> Ok inputs)

    match vouched with
    | Ok(fsproj, identity) -> BoxProject.Vouched(fsproj, identity)
    | Error why -> BoxProject.Refused why

/// `judgeProject` for every project T's baseline names, one it left out for want of a K_P
/// included (FSHW-184), and every one the current model configures: a project T never passed,
/// or passed without a K_P, is refused, and runs whole. `current` is the working
/// tree the restart diffs T to.
let judge
    (store: OutcomeRecords.IOutcomeStore)
    (currentInputs: Map<string, Result<TestEvidenceKey.Inputs, string>>)
    (compileInputs: Map<string, string * string>)
    (current: ReceiptTree)
    (record: TestBaseline.CheckoutRecord)
    : Map<string, BoxProject> =
    let covered = covers record current

    Seq.concat [ Map.keys record.FullKeys; Map.keys record.Unkeyed; Map.keys currentInputs ]
    |> Seq.distinct
    |> Seq.map (fun project ->
        project, judgeProject store record.FullKeys record.Declared covered currentInputs compileInputs project)
    |> Map.ofSeq

/// T's full pass as this checkout's ledger records an own one (`FullSuiteBaseline`): its run,
/// when it was filed, the projects it passed and T. Those include the ones T's baseline leaves
/// out for want of a K_P (FSHW-184): the run did execute them, and leaving them out here would
/// read as `tests.projects` having grown since (`FullSuiteBaseline.staleness`) and widen every
/// adopting checkout to the full suite. Nothing of them is skipped on that account, since
/// `judge` refuses them and a refused project runs whole. T's run must be a run id, as every
/// test run's is.
let private ledgerOf (record: TestBaseline.CheckoutRecord) : Result<FullSuiteBaseline.Baseline, string> =
    match Guid.TryParse record.RunId with
    | true, runId ->
        Ok
            { RunId = runId
              EarnedAt = record.FiledAt.UtcDateTime
              Projects = Seq.append (Map.keys record.FullKeys) (Map.keys record.Unkeyed) |> Set.ofSeq
              Tree = Some record.Tree
              EarlierTrees = []
              Origin = FullSuiteBaseline.Origin.Box }
    | false, _ -> Error $"T's baseline names run %s{record.RunId}, which is not a run id"

/// What T's full pass vouches for per project, judged over the current model with the
/// evidence wiring and outcome store (`judge`, as `PluginSteps.boxJudgeIn` wires it). Given the
/// working tree it reads the projects' inputs, once; the judge it answers with is then asked
/// about each retained baseline.
type Judge =
    TestEvidenceRun.Wiring
        -> OutcomeRecords.IOutcomeStore
        -> ReceiptTree
        -> (TestBaseline.CheckoutRecord -> Map<string, BoxProject>)

/// What a rebuild reads and writes.
type RebuildEnv =
    {
        /// The box-wide outcome store: the index, the baselines and the analysis records.
        Store: OutcomeRecords.IOutcomeStore
        /// This checkout's root, which the records are read and the analyses named under.
        Root: string
        /// This checkout's project model: every project a repo-relative path compiles in.
        ProjectsOf: string -> string list
        /// The impact index, whose seal the rebuild writes.
        DbPath: string
        /// Write analyses (one per file) and their `file_keys` identities to the index in one
        /// transaction, or throw having written none (`IndexMaintenance.writeAnalyses`).
        Write: AnalysisResult list -> (string * string) list -> unit
        /// Give the index other checkouts' complete runtime-coverage baselines, per project
        /// (`Database.AdoptRuntimeCoverage`), or throw having adopted none.
        AdoptCoverage: Map<string, RuntimeCoverageBaseline> -> unit
        /// What a baseline's full pass vouches for per project now (`judge` over the current
        /// model and the working tree it is diffed to). Applied to the tree once (`Judge`).
        Judge: ReceiptTree -> (TestBaseline.CheckoutRecord -> Map<string, BoxProject>)
        Log: string -> unit
    }

/// One line naming T and the misses that refused it.
let private describeMisses (tree: string) (misses: BaselineRebuild.Miss list) : string =
    let noProject, noRecord =
        misses
        |> List.partition (fun miss ->
            match miss with
            | BaselineRebuild.Miss.NoProject _ -> true
            | BaselineRebuild.Miss.NoRecord _ -> false)

    $"box-baseline: tree %s{tree} does not resolve: %d{misses.Length} analysable file(s) missed "
    + $"(no-project=%d{noProject.Length}, no-record=%d{noRecord.Length})"

/// Write every resolved analysis of T into the index exactly as the cold scan writes a live
/// one, then seal it at T; or say why not, the index not sealed at T. The write is one
/// transaction, so a failed one leaves the rows and seal as they were; a seal that does not
/// read back as T is no baseline.
let private writeAndSeal
    (env: RebuildEnv)
    (record: TestBaseline.CheckoutRecord)
    (resolved: BaselineRebuild.Resolved list)
    : Result<unit, string> =
    let written =
        try
            env.Write
                (resolved
                 |> List.map (fun r -> FileCheckedHandler.indexedAnalysisOf env.Root r.Project r.Analysis))
                (resolved |> List.map (fun r -> r.Path, r.Identity))

            Ok()
        with ex ->
            Error $"rebuilding the index at %s{record.Tree} failed: %s{ex.GetType().Name}: %s{ex.Message}"

    written
    |> Result.bind (fun () ->
        IndexSeal.save env.Log env.DbPath (Some record.Tree)

        if IndexSeal.load env.DbPath = Some record.Tree then
            Ok()
        else
            Error $"the index was rebuilt at %s{record.Tree} but its seal could not be written")

/// The projects among `projects` a baseline's pass vouches for.
let private vouchedFor (projects: Map<string, BoxProject>) : Map<string, BoxProject> =
    projects
    |> Map.filter (fun _ project ->
        match project with
        | BoxProject.Vouched _ -> true
        | BoxProject.Refused _ -> false)

/// Adopt T's runtime coverage for every project T's pass vouches for, and log which got it.
/// A refused project runs whole, and that run measures its coverage again, so it takes none.
/// A write that fails leaves the index without it: those projects widen, as they would with
/// no recorded coverage, and the rebuilt baseline stands.
let private adoptCoverage
    (env: RebuildEnv)
    (record: TestBaseline.CheckoutRecord)
    (projects: Map<string, BoxProject>)
    : unit =
    let vouched = vouchedFor projects

    let adopted =
        record.RuntimeCoverage
        |> Map.filter (fun project _ -> vouched.ContainsKey project)

    let without =
        vouched
        |> Map.keys
        |> Seq.filter (adopted.ContainsKey >> not)
        |> String.concat ", "

    try
        env.AdoptCoverage adopted

        env.Log
            $"box-baseline: runtime coverage of tree %s{record.Tree} adopted for %d{adopted.Count} of %d{vouched.Count} vouched project(s); not recorded for: %s{without}"
    with ex ->
        env.Log
            $"box-baseline: runtime coverage of tree %s{record.Tree} not adopted: %s{ex.GetType().Name}: %s{ex.Message}"

/// The baselines `records` a restart over `current` may rebuild from, nearest first; or why
/// none: there is none, or one IS `current`.
let private candidates
    (root: string)
    (records: TestBaseline.CheckoutRecord list)
    (current: ReceiptTree)
    : Result<(TestBaseline.CheckoutRecord * BoxDistance) list, string> =
    if List.isEmpty records then
        Error "no retained test-baseline reads as a pass of this analyser build"
    elif records |> List.exists (fun record -> record.Tree = current.Identity) then
        Error $"the tree has not moved from the retained baseline %s{current.Identity} (the skip on records answers it)"
    else
        Ok(nearestFirst (gitIgnores root) records current)

/// The first of `ranked` that `resolve` answers, with its answer and, best first, the trees
/// before it with why each did not resolve; or every one's reason. A baseline that does not
/// resolve is passed over for the next, not the end of the restart.
let private firstResolving
    (resolve: TestBaseline.CheckoutRecord -> Result<'r, string>)
    (ranked: (TestBaseline.CheckoutRecord * 'a) list)
    : Result<TestBaseline.CheckoutRecord * 'a * 'r * (string * string) list, string> =
    let rec go (missed: (string * string) list) (ranked: (TestBaseline.CheckoutRecord * 'a) list) =
        match ranked with
        | [] -> Error(missed |> List.rev |> List.map snd |> String.concat "; ")
        | (record, facts) :: rest ->
            match resolve record with
            | Ok answer -> Ok(record, facts, answer, List.rev missed)
            | Error why -> go ((record.Tree, why) :: missed) rest

    go [] ranked

/// Every analysis of a baseline's manifest, or the line naming its misses. One reader serves
/// every baseline a restart tries: they pin nearly the same analyses, so each is read once and
/// trying the next baseline costs only the analyses it does not share.
let private resolver (store: OutcomeRecords.IOutcomeStore) (root: string) =
    let read = ArtifactFreshness.OnceMemo<string, AnalysisResult option>()

    let lookup (key: ActionKey.ActionKey) =
        read.GetOrAdd(key.Value.Text, (fun _ -> AnalysisRecords.lookup store root key))

    fun (projectsOf: string -> string list) (record: TestBaseline.CheckoutRecord) ->
        BaselineRebuild.resolveWith lookup projectsOf record
        |> Result.mapError (describeMisses record.Tree)

/// The retained tree a restart over `current` would rebuild from, and how far it is; or why
/// none. READ-ONLY, and by the files alone: it judges no project, so where a farther tree
/// vouches for more projects `rebuild` takes that one instead. A row resolves here
/// through the project its record pinned; whether the restarted daemon's model still
/// compiles the file there is the restart's own check.
let predict
    (store: OutcomeRecords.IOutcomeStore)
    (root: string)
    (current: ReceiptTree)
    : Result<TestBaseline.CheckoutRecord * BoxDistance, string> =
    let resolve = resolver store root

    let resolveAsPinned (record: TestBaseline.CheckoutRecord) =
        let pinned =
            record.Analyses
            |> Map.toList
            |> List.choose (fun (path, analysis) ->
                match analysis with
                | TestBaseline.RowAnalysis.Pinned(_, project, _) -> Some(path, [ project ])
                | TestBaseline.RowAnalysis.Unpinned _ -> None)
            |> Map.ofList

        resolve (fun path -> Map.tryFind path pinned |> Option.defaultValue []) record

    candidates root (retained store) current
    |> Result.bind (firstResolving resolveAsPinned)
    |> Result.map (fun (record, chosenDistance, _, _) -> record, chosenDistance)

/// What one candidate offers a restart: how near it is, and what its pass vouches for now.
type private Offer =
    { Distance: BoxDistance
      Projects: Map<string, BoxProject> }

module private Offer =
    let vouches (offer: Offer) = (vouchedFor offer.Projects).Count

/// The one line naming the baseline chosen and every retained one passed over, with why: it
/// did not read here, did not resolve, vouches for fewer projects, differs more, or is as near
/// and older.
let private describeChoice
    (unread: (string * string) list)
    (unresolved: (string * string) list)
    (ranked: (TestBaseline.CheckoutRecord * Offer) list)
    (record: TestBaseline.CheckoutRecord)
    (chosen: Offer)
    : string =
    let vouches = Offer.vouches chosen
    let missed = Map.ofList unresolved

    let whyNot (tree: string) (offer: Offer) =
        match Map.tryFind tree missed with
        | Some why -> why
        | None when Offer.vouches offer < vouches -> $"vouches for %d{Offer.vouches offer} project(s), not %d{vouches}"
        | None when offer.Distance <> chosen.Distance ->
            $"vouches for as many projects, but differs more: differing=%d{offer.Distance.Differing} non-source=%d{offer.Distance.NonSource}"
        | None -> "as near, and older"

    let passedOver =
        (ranked
         |> List.filter (fun (other, _) -> other.Tree <> record.Tree)
         |> List.map (fun (other, offer) -> other.Tree, whyNot other.Tree offer))
        @ unread

    let named =
        passedOver
        |> List.map (fun (tree, why) -> $"%s{tree} (%s{why})")
        |> String.concat "; "

    $"box-baseline: chose tree %s{record.Tree} (vouches for %d{vouches} of %d{chosen.Projects.Count} project(s), "
    + $"differing=%d{chosen.Distance.Differing} non-source=%d{chosen.Distance.NonSource}, git-ignored paths not counted); "
    + $"passed over %d{passedOver.Length}: %s{named}"

/// Rebuild this checkout's index at the retained tree that vouches for the most projects over
/// `current` (of those the nearest, then the newest) and seal it there, returning the baseline
/// the restart diffs from; or why there is none. Every refusal leaves
/// the index not sealed at T: the seal it had before, or none.
let rebuild (env: RebuildEnv) (current: ReceiptTree) : Result<BoxRebuilt, string> =
    let readings = readings env.Store
    let resolve = resolver env.Store env.Root

    let usable (record: TestBaseline.CheckoutRecord) =
        ledgerOf record
        |> Result.bind (fun ledger ->
            resolve env.ProjectsOf record
            |> Result.map (fun resolved -> ledger, resolved)
            |> Result.mapError (fun line ->
                env.Log line
                line))

    candidates env.Root (readable readings) current
    |> Result.bind (fun nearest ->
        let judge = env.Judge current

        let ranked =
            nearest
            |> List.map (fun (record, distance) ->
                record,
                { Distance = distance
                  Projects = judge record })
            // A stable sort: of those that vouch for as many projects, the nearest stays first.
            |> List.sortByDescending (snd >> Offer.vouches)

        firstResolving usable ranked
        |> Result.bind (fun (record, offer, (ledger, resolved), unresolved) ->
            let unread =
                readings
                |> List.choose (fun (tree, reading) ->
                    match reading with
                    | Ok _ -> None
                    | Error why -> Some(tree, why))

            env.Log(describeChoice unread unresolved ranked record offer)

            writeAndSeal env record resolved
            |> Result.map (fun () ->
                adoptCoverage env record offer.Projects

                { Baseline =
                    { Tree = record.Tree
                      Key = record.Key
                      RunId = record.RunId
                      Manifest =
                        { Identity = record.Tree
                          Entries = record.Entries } }
                  Distance = offer.Distance
                  Ledger = ledger
                  Projects = offer.Projects })))

/// `state` once it restarts from the box baseline `rebuilt` (AUTOMATION-1793 step 2b), as it
/// would after an own full pass at T: T's pass becomes the ledger's full-suite baseline (the
/// debt a ledger with none owes), and each project it vouches for counts as whole-project
/// evidence beside any this checkout recorded itself, which wins where both name a project.
/// The ledger is replaced only when T's pass vouches for at least every project the ledger
/// names (it always names every runnable project at T): a ledger that already vouches for
/// more is kept, and the restart still diffs from T.
/// A refused project has neither, and runs whole. Logs one line naming both.
let internal adopt (rebuilt: BoxRebuilt) (state: TestPruneState) : TestPruneState =
    let projects = Map.toList rebuilt.Projects

    let inputs =
        projects
        |> List.choose (fun (name, project) ->
            match project with
            | BoxProject.Vouched(fsproj, identity) -> Some(name, (fsproj, identity))
            | BoxProject.Refused _ -> None)
        |> Map.ofList

    let refused =
        projects
        |> List.choose (fun (name, project) ->
            match project with
            | BoxProject.Refused why -> Some $"%s{name} (%s{why})"
            | BoxProject.Vouched _ -> None)

    let own =
        state.RestoredEvidence
        |> Option.map EarnedEvidence.wholeProjectInputs
        |> Option.defaultValue Map.empty

    let refusedText = String.concat "; " refused

    Logging.info
        "test-prune"
        $"box-baseline: adopted tree %s{rebuilt.Baseline.Tree} run %s{rebuilt.Baseline.RunId} as the full-suite baseline; vouches for %d{inputs.Count} project(s); refused %d{refused.Length}: %s{refusedText}"

    { state with
        Debt =
            { state.Debt with
                Baseline =
                    match state.Debt.Baseline with
                    | Some own when not (Set.isSubset own.Projects rebuilt.Ledger.Projects) -> Some own
                    | Some _
                    | None -> Some(FullSuiteBaseline.succeed state.Debt.Baseline rebuilt.Ledger) }
        RestoredEvidence = EarnedEvidence.restored (Map.fold (fun acc name entry -> Map.add name entry acc) inputs own) }

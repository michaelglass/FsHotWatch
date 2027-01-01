/// The `test-baseline` record (AUTOMATION-1587, design §4.1): "every runnable project passed
/// full-scope on tree T" (naming apart those it cannot key, below), filed box-wide in the
/// ADR-059 outcome store under T's receipt identity, with what a neighbour tree would need to
/// diff against T.
///
/// Step 2 wrote these records in shadow, to be counted and measured (records per land,
/// bytes). Their one reader is `checkoutRecordFor` (steps 4-5): a restarted daemon whose
/// index is sealed at a tree T its own checkout passed in full (ADR-071) holds its first
/// launch for the cold scan's diff T to T' and selects from it, with T's manifest as the
/// evidence the tree moved from. No skip, cache or verdict consults them.
///
/// A record is filed only when all of these hold at a run's completion:
///   * the completion EARNED the full-suite baseline (`earnsBaseline`: a full run that passed
///     every runnable project — never a red or stop-on-fail run, AUTOMATION-1581);
///   * every KEYED runnable project's newest full-scope record at its CURRENT K_P is a pass,
///     filed by this run or REPLAYED by it from another run: K_P names the project's inputs as
///     they are now, so either says the same (AUTOMATION-1682, ADR-071). A runnable project
///     with no K_P is left out and named (`unkeyed`, FSHW-184): the run passed it, but nothing
///     identifies its inputs, so the record vouches for nothing of it and it runs whole;
///   * the impact index is sealed at the receipt tree (`SealedTree` = T): the per-file
///     analysis identities read from it describe T's bytes, not an earlier tree's.
///
/// Its outputs name the run, the K_P full-run key each project rests on (and, for a replayed
/// pass, the run and checkout that filed it), the analyser build,
/// and T's manifest: per file, its content hash and, for a file the index analysed, the
/// analysis identity it held (`file_keys`) with the project and key of the exact analysis
/// record that holds that analysis (`AnalysisRecords`): what another checkout rebuilds its
/// index at T from (`BaselineRebuild`). A tree some analysable file of which resolves to no
/// single record files no baseline (AUTOMATION-1793 step 1, amendment 2).
///
/// One INDEX record per repository store names the newest `IndexCapacity` baselines. It is
/// rewritten in place (`OutcomeStore.Store.Supersede`), never appended: appended, each
/// pointer would supersede the last and GC would trim exactly the older candidates. GC keeps
/// every baseline the live index names (`OutcomeStore.keepsOf`), and the analysis records the
/// newest `RetainedTrees` of them pinned. Measured on the box 2026-11-24: with the store over
/// its budget, GC evicted 44-52 of each tree's analyses, and an unchanged file's analysis is
/// never re-filed (`AnalysisRecords.fileIfAbsent`), so without the pins no baseline resolved.
module FsHotWatch.TestPrune.TestBaseline

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Nodes
open FsHotWatch
open TestPrune.Domain

/// The kind of a baseline record.
[<Literal>]
let Kind = "test-baseline"

/// The kind of the per-repository index record.
[<Literal>]
let IndexKind = "test-baseline-index"

/// The format of a baseline record's outputs.
[<Literal>]
let Schema = "fshw-test-baseline-v1"

/// The format of the index record's outputs. Any other is read as an empty index.
[<Literal>]
let IndexSchema = "fshw-test-baseline-index-v1"

/// How many baselines the index names, newest first (design §7, Q1).
[<Literal>]
let IndexCapacity = 20

/// How many of the index's newest baselines, of those this analyser build can read, a restart
/// may choose from and keep their analysis records alive (AUTOMATION-1793 step 1, amendment 2).
/// Lands add a baseline every hour or so, so this is most of a day of them: at 3, the baseline
/// nearest a fresh workspace had left the window (FSHW-205). Trees share nearly every analysis:
/// one more tree of the same analyser build pinned 0.4 to 7 MB more, beside 360 MB for the first
/// (measured on the box 2026-12-26). The index record keeps the exact analysis keys these
/// baselines pinned (`appendIndex`); an older baseline keeps only its own record, may lose its analyses to GC,
/// and then simply does not resolve (`BaselineRebuild`). Never each baseline's own keeps: that
/// would pin the analyses of every baseline the store still holds.
[<Literal>]
let RetainedTrees = 10

/// The key T's baseline is filed under: T's receipt identity (ADR-013 content address).
let keyOf (tree: string) : ActionKey.ActionKey = ActionKey.create Kind [ "tree", tree ]

/// The one fixed key of the index. The store is already namespaced by repository.
let indexKey: ActionKey.ActionKey =
    ActionKey.create IndexKind [ "index", IndexSchema ]

/// What a completion knows when it asks for a baseline.
type Facts =
    {
        /// The completed run, as the outcome records name it (`Guid.ToString "N"`).
        RunId: string
        EarnsBaseline: bool
        RunnableProjects: Set<string>
        /// The receipt identity of the tree the last `BatchChecked` folded over.
        SealedTree: string option
        /// The receipt tree read at completion: its identity and per-file entries.
        ReceiptTree: (string * (string * string) list) option
        /// Every project's shape under the model as the run completed (`AdditiveShadow.shapesIn`),
        /// none when no model was available: filed as T's compile model, the "before" side of the
        /// additive-model shadow (AUTOMATION-1900).
        CompileModel: Map<string, AdditiveModelChange.ProjectShape>
    }

/// The K_P inputs of the projects at T that its record keeps beside the manifest, read in one
/// walk of the tree.
type ProjectInputs =
    {
        /// Every content input (path, digest) of every project (`BoxBaseline.contentInputs`).
        Content: (string * string) list
        /// Each project's declared runtime reads (`TestEvidenceKey.Inputs.Declared`): each path
        /// and its digest.
        Declared: Map<string, Map<string, string>>
    }

/// Why no baseline was filed. Each names the condition that failed.
[<RequireQualifiedAccess>]
type Refusal =
    /// No outcome store is wired.
    | NoStore
    /// The completion did not earn the full-suite baseline.
    | NotEarned
    /// The tree could not be read at completion.
    | NoReceiptTree
    /// The index was sealed at another tree, or never sealed.
    | NotSealed of sealedTree: string option * receiptTree: string
    /// A keyed runnable project's newest full-scope record at its current K_P is missing or a
    /// fail; or no runnable project has a K_P at all, so there is nothing to vouch for.
    | LacksFullPass of project: string * why: string
    /// Analysable files with no single analysis record in the store under any project that
    /// compiles them: none filed (or evicted), or a linked file whose projects' records hold
    /// different analyses. A baseline must name the exact record every analysable file's
    /// analysis is read from, or a rebuild at its tree could not be whole.
    | AnalysesUnresolved of paths: string list
    /// The store did not file the record.
    | NotFiled of why: string

/// One entry of the index.
type IndexEntry =
    { Tree: string
      Baseline: string
      RunId: string
      At: DateTimeOffset }

/// The run and checkout a replayed full pass was earned in (AUTOMATION-1682). Every K_P
/// full-scope record a test run files names that run; one that names none is no run's pass
/// and is refused before it gets here (`fullPasses`).
type ReplayedFrom = { RunId: string; Worktree: string }

/// What a project's newest full-scope record at its current K_P is, when it is a pass.
[<RequireQualifiedAccess>]
type FullPass =
    /// Filed by the run that completed.
    | EarnedHere of key: string
    /// Filed by another run, which this one replayed: the record is keyed to the project's
    /// inputs as they are now, so it says what a pass of this run would (AUTOMATION-1682).
    | Replayed of key: string * from: ReplayedFrom

module FullPass =
    let key (pass: FullPass) =
        match pass with
        | FullPass.EarnedHere key
        | FullPass.Replayed(key, _) -> key

/// What a filed baseline amounted to, for the log.
type Written =
    {
        Key: ActionKey.KeyValue
        Tree: string
        Projects: int
        Files: int
        /// Manifest rows pinned to an analysis record (source files the index holds).
        Identified: int
        Bytes: int64
        IndexEntries: int
        IndexBytes: int64
        /// The projects whose full pass this run replayed from another run, and whose.
        Replayed: Map<string, ReplayedFrom>
        /// The runnable projects left out for want of a K_P, and why each has none (FSHW-184).
        Unkeyed: Map<string, string>
    }

/// Who files, and when.
type Producer =
    { Binary: string
      Worktree: string
      Now: DateTimeOffset }

let private recordOf (key: ActionKey.ActionKey) (subject: string) (runId: string option) (producer: Producer) =
    { OutcomeStore.Record.ofAction key subject OutcomeStore.Outcome.Pass producer.Binary producer.Worktree producer.Now with
        Producer =
            { Binary = producer.Binary
              Worktree = producer.Worktree
              RunId = runId } }

let private parseIndex (outputs: string) : IndexEntry list =
    try
        use doc = JsonDocument.Parse outputs
        let o = doc.RootElement

        match Json.tryString o "schema", Json.tryProp o "entries" with
        | Some schema, Some entries when schema = IndexSchema && entries.ValueKind = JsonValueKind.Array ->
            [ for e in entries.EnumerateArray() do
                  match
                      Json.tryString e "tree",
                      Json.tryString e "baseline",
                      Json.tryString e "runId",
                      Json.tryString e "at"
                  with
                  | Some tree, Some baseline, Some runId, Some at ->
                      match DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.None) with
                      | true, at ->
                          yield
                              { Tree = tree
                                Baseline = baseline
                                RunId = runId
                                At = at }
                      | _ -> ()
                  | _ -> () ]
        | _ -> []
    with :? JsonException ->
        []

/// The index's entries, newest first; empty when there is none or it cannot be read.
let readIndex (store: OutcomeRecords.IOutcomeStore) : IndexEntry list =
    match OutcomeStore.Through.lookupWithOutputs store indexKey.Value with
    | Some(_, Some outputs) -> parseIndex outputs
    | _ -> []

/// The analysis an analysable manifest row names (AUTOMATION-1793 step 1, amendment 2).
[<RequireQualifiedAccess>]
type RowAnalysis =
    /// The exact analysis record filing found the file's analysis under: the analysis
    /// identity the index held for it, the project whose record it is, and that record's key
    /// (`AnalysisRecords.keyOf identity path project`). Its record is kept alive while the
    /// baseline is among the index's newest `RetainedTrees`.
    | Pinned of identity: string * project: string * key: string
    /// A row from a record filed before keys were pinned: only the identity. Its analyses
    /// were never kept alive for it, so nothing may be rebuilt from it.
    | Unpinned of identity: string

/// A checkout's own baseline, as its `test-baseline` record names it: what a restarted daemon
/// may diff its tree from (AUTOMATION-1587).
type CheckoutRecord =
    {
        Tree: string
        /// The record's key, as the log and the launch cite it.
        Key: string
        /// The run that filed it.
        RunId: string
        /// T's manifest: each path and its content hash.
        Entries: (string * string) list
        /// The analysis each analysable file of T names (a project file or other unanalysed
        /// entry has none): what another checkout rebuilds its index at T from
        /// (`BaselineRebuild`, AUTOMATION-1793).
        Analyses: Map<string, RowAnalysis>
        /// Each runnable project at T and the full-run K_P key its pass rests on: what a box
        /// baseline re-checks per project at restart (AUTOMATION-1793 step 2b).
        FullKeys: Map<string, string>
        /// Each runnable project the run at T passed without a K_P, and why it had none
        /// (FSHW-184). T's pass executed it and vouches for nothing of it. Empty for a record
        /// filed when such a project still refused the whole baseline.
        Unkeyed: Map<string, string>
        /// The K_P inputs a test run depends on that T's manifest never holds
        /// (`TestEvidenceKey.EvidenceKnownInputs`), each with its digest at T: a box baseline
        /// accepts such an input of a project's content labels only while it is unchanged.
        KnownInputs: Map<string, string>
        /// Each project's declared runtime reads at T, each with its digest
        /// (`ProjectInputs.Declared`, FSHW-213): what a refusal names the moved ones from. A
        /// project with none declared has an empty map; every project of a record filed before
        /// they were recorded is absent.
        Declared: Map<string, Map<string, string>>
        /// When the record was filed.
        FiledAt: DateTimeOffset
        /// Each project's shape at T (`Facts.CompileModel`). Empty for a record filed before
        /// it was recorded, or one whose shapes did not read.
        CompileModel: Map<string, AdditiveModelChange.ProjectShape>
        /// Each project's complete runtime-coverage baseline in the index T was filed from
        /// (AUTOMATION-2329): what a checkout that rebuilds its index at T starts with, so
        /// runtime coverage selects there as it would here. A project that had none, and every
        /// project of a record filed before it was recorded, is absent and widens as before.
        RuntimeCoverage: Map<string, RuntimeCoverageBaseline>
    }

/// One cell of a manifest row, as JSON holds it.
type private Cell =
    | Text of string
    | Null
    | Other

let private cellOf (e: JsonElement) : Cell =
    match e.ValueKind with
    | JsonValueKind.String -> Text(e.GetString())
    | JsonValueKind.Null -> Null
    | _ -> Other

/// A manifest row: `[path, hash]` and the analysis cells. An unanalysed row carries none, or
/// nulls (3 cells before keys were pinned, 5 since); an analysed one its identity (3 cells,
/// `Unpinned`) or its identity, project and key (5 cells, `Pinned`). Anything else is
/// malformed.
let private rowOf (r: JsonElement) : (string * string * RowAnalysis option) option =
    if r.ValueKind = JsonValueKind.Array then
        match [ for c in r.EnumerateArray() -> cellOf c ] with
        | [ Text path; Text hash ]
        | [ Text path; Text hash; Null ]
        | [ Text path; Text hash; Null; Null; Null ] -> Some(path, hash, None)
        | [ Text path; Text hash; Text identity ] -> Some(path, hash, Some(RowAnalysis.Unpinned identity))
        | [ Text path; Text hash; Text identity; Text project; Text key ] ->
            Some(path, hash, Some(RowAnalysis.Pinned(identity, project, key)))
        | _ -> None
    else
        None

/// The record's object `name` of string values as a map: `projects` (each project and the K_P
/// key text its pass rests on), `unkeyed` and `knownInputs`. A record without the object names
/// none, and a value that is not a string is no entry.
let private stringsOf (o: JsonElement) (name: string) : Map<string, string> =
    match Json.tryProp o name with
    | Some named when named.ValueKind = JsonValueKind.Object ->
        named.EnumerateObject()
        |> Seq.filter (fun p -> p.Value.ValueKind = JsonValueKind.String)
        |> Seq.map (fun p -> p.Name, p.Value.GetString())
        |> Map.ofSeq
    | _ -> Map.empty

/// The record's `declared`: each project's declared runtime reads and their digests at T. Only
/// what a refusal says is read from them (`BoxBaseline.judgeProject`), never whether it refuses.
let private declaredOf (o: JsonElement) : Map<string, Map<string, string>> =
    match Json.tryProp o "declared" with
    | Some projects when projects.ValueKind = JsonValueKind.Object ->
        projects.EnumerateObject()
        |> Seq.map (fun p -> p.Name, stringsOf projects p.Name)
        |> Map.ofSeq
    | _ -> Map.empty

/// The record's `runtimeCoverage`: each project's complete runtime-coverage baseline. A
/// project whose entry does not read whole is left out: a partial file list would read as
/// files its tests never reach.
let private runtimeCoverageOf (o: JsonElement) : Map<string, RuntimeCoverageBaseline> =
    let filesOf (e: JsonElement) =
        match e.ValueKind with
        | JsonValueKind.Array ->
            let cells = [ for file in e.EnumerateArray() -> cellOf file ]

            let files =
                cells
                |> List.choose (fun cell ->
                    match cell with
                    | Text file -> Some file
                    | Null
                    | Other -> None)

            if files.Length = cells.Length then
                Some(Set.ofList files)
            else
                None
        | _ -> None

    let baselineOf (e: JsonElement) : RuntimeCoverageBaseline option =
        match
            Json.tryString e "runId", Json.tryString e "observedAt", Json.tryProp e "files" |> Option.bind filesOf
        with
        | Some runId, Some observedAt, Some files ->
            match DateTimeOffset.TryParse(observedAt, CultureInfo.InvariantCulture, DateTimeStyles.None) with
            | true, observedAt ->
                Some
                    { RunId = runId
                      ObservedAt = observedAt
                      SourceFiles = files }
            | false, _ -> None
        | _ -> None

    match Json.tryProp o "runtimeCoverage" with
    | Some projects when projects.ValueKind = JsonValueKind.Object ->
        projects.EnumerateObject()
        |> Seq.filter (fun p -> p.Value.ValueKind = JsonValueKind.Object)
        |> Seq.choose (fun p -> baselineOf p.Value |> Option.map (fun baseline -> p.Name, baseline))
        |> Map.ofSeq
    | _ -> Map.empty

/// The record's `compileModel`: each project's shape at T. A record without it, or with any
/// shape that does not read, has none: a partial model would read as projects removed.
let private compileModelOf (o: JsonElement) : Map<string, AdditiveModelChange.ProjectShape> =
    let strings (e: JsonElement) =
        if e.ValueKind = JsonValueKind.Array then
            let values = [ for v in e.EnumerateArray() -> v ]

            if values |> List.forall (fun v -> v.ValueKind = JsonValueKind.String) then
                Some(values |> List.map _.GetString())
            else
                None
        else
            None

    let shapeOf (e: JsonElement) : AdditiveModelChange.ProjectShape option =
        match
            Json.tryProp e "items" |> Option.bind strings,
            Json.tryProp e "defines" |> Option.bind strings,
            Json.tryString e "references",
            Json.tryString e "options"
        with
        | Some items, Some defines, Some references, Some options ->
            Some
                { CompileItems = items
                  Defines = defines
                  References = references
                  Options = options }
        | _ -> None

    match Json.tryProp o "compileModel" with
    | Some model when model.ValueKind = JsonValueKind.Object ->
        let shapes =
            [ for p in model.EnumerateObject() ->
                  if p.Value.ValueKind = JsonValueKind.Object then
                      shapeOf p.Value |> Option.map (fun shape -> p.Name, shape)
                  else
                      None ]

        if shapes |> List.forall Option.isSome then
            shapes |> List.choose id |> Map.ofList
        else
            Map.empty
    | _ -> Map.empty

/// A filed record's outputs: always JSON, since the store files nothing else.
let private parseRecord
    (tree: string)
    (key: string)
    (filedAt: DateTimeOffset)
    (outputs: string)
    : Result<CheckoutRecord, string> =
    use doc = JsonDocument.Parse outputs
    let o = doc.RootElement

    let field name =
        Json.tryString o name |> Option.defaultValue ""

    let schema = field "schema"
    let named = field "tree"

    if schema <> Schema then
        Error $"the record is of schema %s{schema}, not %s{Schema}"
    elif not (String.Equals(named, tree, StringComparison.Ordinal)) then
        Error $"the record names tree %s{named}"
    elif field "analyzer" <> AnalysisRecords.analyzerIdentity then
        Error "the record was filed by a different analyser build"
    else
        match Json.tryString o "runId", Json.tryProp o "manifest" with
        | Some runId, Some manifest when manifest.ValueKind = JsonValueKind.Array ->
            let rows = [ for r in manifest.EnumerateArray() -> rowOf r ]

            if rows |> List.exists Option.isNone then
                Error "the record's manifest has a malformed row"
            else
                let rows = List.choose id rows

                Ok
                    { Tree = tree
                      Key = key
                      RunId = runId
                      Entries = rows |> List.map (fun (path, hash, _) -> path, hash)
                      Analyses =
                        rows
                        |> List.choose (fun (path, _, analysis) -> analysis |> Option.map (fun a -> path, a))
                        |> Map.ofList
                      FullKeys = stringsOf o "projects"
                      Unkeyed = stringsOf o "unkeyed"
                      KnownInputs = stringsOf o "knownInputs"
                      Declared = declaredOf o
                      FiledAt = filedAt
                      CompileModel = compileModelOf o
                      RuntimeCoverage = runtimeCoverageOf o }
        | _ -> Error "the record has no run or no manifest"

/// The `test-baseline` record for exactly `tree`, when it is still the store's passing
/// answer for that tree, was filed by this analyser build, and carries a readable manifest;
/// otherwise why not. READ-ONLY. Every failure is a miss. The store's reads never throw: a
/// record it cannot read is one it does not hold.
let checkoutRecordFor (store: OutcomeRecords.IOutcomeStore) (tree: string) : Result<CheckoutRecord, string> =
    let key = keyOf tree

    match OutcomeStore.Through.lookupWithOutputs store key.Value with
    | None -> Error "no test-baseline record for that tree"
    | Some(record, _) when record.Outcome <> OutcomeStore.Outcome.Pass ->
        Error "the test-baseline record for that tree is not a pass"
    | Some(_, None) -> Error "the test-baseline record for that tree has no outputs"
    | Some(record, Some outputs) -> parseRecord tree key.Value.Text record.RecordedAt outputs

/// `entries` (newest first) read, each tree with its record or why it does not read here, up to
/// the `RetainedTrees`th that does. One filed by another analyser build takes no place: two
/// builds file into one index while an upgrade rolls out, and the other's baselines would
/// otherwise crowd out every one this build can restart from (FSHW-205).
let private readings
    (store: OutcomeRecords.IOutcomeStore)
    (entries: IndexEntry list)
    : (string * Result<CheckoutRecord, string>) list =
    let rec read (places: int) (entries: IndexEntry list) =
        match entries with
        | entry :: rest when places > 0 ->
            let record = checkoutRecordFor store entry.Tree

            (entry.Tree, record)
            :: read (if Result.isOk record then places - 1 else places) rest
        | _ -> []

    read RetainedTrees entries

/// The baselines a restart may choose from, newest first: each indexed tree with its record, or
/// why it does not read here, up to the `RetainedTrees`th that does. READ-ONLY.
let readRetained (store: OutcomeRecords.IOutcomeStore) : (string * Result<CheckoutRecord, string>) list =
    readings store (readIndex store)

/// The analysis keys a baseline pinned; none for one filed before keys were pinned.
let private pinnedKeysOf (record: CheckoutRecord) : string list =
    record.Analyses
    |> Map.toList
    |> List.choose (fun (_, analysis) ->
        match analysis with
        | RowAnalysis.Pinned(_, _, key) -> Some key
        | RowAnalysis.Unpinned _ -> None)

/// The index's outputs: its entries, and as `keeps` every baseline it names plus `pinned`, the
/// analysis keys of the retained ones (`readings`).
let private indexOutputs (entries: IndexEntry list) (pinned: string list) : string =
    let o = JsonObject()
    o["schema"] <- IndexSchema
    let keeps = JsonArray()
    let rows = JsonArray()

    for e in entries do
        keeps.Add(JsonValue.Create e.Baseline)
        let row = JsonObject()
        row["tree"] <- e.Tree
        row["baseline"] <- e.Baseline
        row["runId"] <- e.RunId
        row["at"] <- e.At.ToString("o", CultureInfo.InvariantCulture)
        rows.Add row

    for key in pinned do
        keeps.Add(JsonValue.Create key)

    o[OutcomeStore.KeepsField] <- keeps
    o["entries"] <- rows
    o.ToJsonString()

/// Put `entry` at the front of the index, drop any older entry for the same tree, keep the
/// newest `IndexCapacity`, and rewrite the index as its key's one record, keeping alive every
/// baseline it names and the analysis records the retained ones pinned (`readings`).
/// Returns the entry count and the record's bytes, or `None` when it could not be filed.
let appendIndex (store: OutcomeRecords.IOutcomeStore) (producer: Producer) (entry: IndexEntry) : (int * int64) option =
    let entries =
        entry :: (readIndex store |> List.filter (fun e -> e.Tree <> entry.Tree))
        |> List.truncate IndexCapacity

    let pinned =
        readings store entries
        |> List.collect (fun (_, record) -> record |> Result.map pinnedKeysOf |> Result.defaultValue [])
        |> List.distinct

    OutcomeStore.Through.supersede store (recordOf indexKey "index" None producer) (Some(indexOutputs entries pinned))
    |> Option.map (fun bytes -> entries.Length, bytes)

/// What a completed run says of one runnable project.
[<RequireQualifiedAccess>]
type private Judged =
    | Passed of FullPass
    /// It has no K_P, so there is no record to look for.
    | Unkeyed of why: string
    /// It has a K_P whose newest full-scope record is no pass of a run.
    | NotPassed of why: string

/// The runnable projects of a run whose every keyed project passed.
type private FullPasses =
    { Passed: Map<string, FullPass>
      Unkeyed: Map<string, string> }

/// Each runnable project's full pass at its current K_P, or why it has none. The newest
/// full-scope record at K_P decides, whichever run filed it. K_P names the project's inputs
/// as they are now (its closure, packages, toolchain, loaded environment and scope), so a
/// pass another run filed there says what a pass of this run would, and it is the very
/// record this run's own green replayed (AUTOMATION-1682, ADR-071). A newer fail there
/// refuses; a record at another K_P is no record. A project with no K_P refuses nothing
/// (FSHW-184), unless no project has one.
let private fullPasses
    (store: OutcomeRecords.IOutcomeStore)
    (runId: string)
    (runnable: Set<string>)
    (fullKeys: Map<string, Result<string, string>>)
    : Result<FullPasses, Refusal list> =
    let passAt (text: string) =
        match ActionKey.KeyValue.tryParse text with
        | None -> Judged.NotPassed $"%s{text} is not a key"
        | Some key ->
            match OutcomeStore.Through.lookup store key with
            | None -> Judged.NotPassed "no full-scope record at its current K_P"
            | Some r when r.Outcome = OutcomeStore.Outcome.Fail ->
                Judged.NotPassed "its newest full-scope record is a fail"
            | Some r ->
                match r.Producer.RunId with
                | None ->
                    Judged.NotPassed
                        $"its full-scope pass, filed in %s{r.Producer.Worktree}, names no run (every test run names itself)"
                | Some earner when earner = runId -> Judged.Passed(FullPass.EarnedHere key.Text)
                | Some earner ->
                    Judged.Passed(
                        FullPass.Replayed(
                            key.Text,
                            { RunId = earner
                              Worktree = r.Producer.Worktree }
                        )
                    )

    let judged =
        [ for project in runnable ->
              project,
              match Map.tryFind project fullKeys with
              | None ->
                  Judged.Unkeyed
                      "no K_P: the project model does not name it (not in the project model; a test project outside the daemon's discovery roots is never modelled)"
              | Some(Error why) -> Judged.Unkeyed $"no K_P: %s{why}"
              | Some(Ok text) -> passAt text ]

    let pick (chooser: Judged -> 'a option) =
        judged
        |> List.choose (fun (project, j) -> chooser j |> Option.map (fun value -> project, value))

    let passed =
        pick (fun j ->
            match j with
            | Judged.Passed pass -> Some pass
            | Judged.Unkeyed _
            | Judged.NotPassed _ -> None)

    let unkeyed =
        pick (fun j ->
            match j with
            | Judged.Unkeyed why -> Some why
            | Judged.Passed _
            | Judged.NotPassed _ -> None)

    let notPassed =
        pick (fun j ->
            match j with
            | Judged.NotPassed why -> Some why
            | Judged.Passed _
            | Judged.Unkeyed _ -> None)

    match passed, notPassed with
    | _ :: _, [] ->
        Ok
            { Passed = Map.ofList passed
              Unkeyed = Map.ofList unkeyed }
    | _, _ :: _ -> Error(notPassed |> List.map Refusal.LacksFullPass)
    | [], [] -> Error(unkeyed |> List.map Refusal.LacksFullPass)

/// A manifest row as filing writes it.
type private FiledRow =
    /// A file the index holds no analysis of (a project file, a non-source input).
    | Unanalysed of path: string * hash: string
    /// An analysable file, with the exact analysis record its analysis is read from.
    | Pinned of path: string * hash: string * identity: string * project: string * key: string

/// Each manifest entry as a row, every analysable one (a path with an identity in `keys`)
/// pinned to the exact analysis record that holds it in `store`, read under `root`: its key
/// under each project that compiles the file (`projectsOf`, more than one for a linked
/// file). One hit, or several holding equal analyses, pins the first; none, or hits holding
/// different analyses, leave the file unresolved, and any unresolved file refuses the
/// baseline, naming every one.
let private pinRows
    (store: OutcomeRecords.IOutcomeStore)
    (root: string)
    (projectsOf: string -> string list)
    (entries: (string * string) list)
    (keys: Map<string, string>)
    : Result<FiledRow list, Refusal list> =
    let rows =
        entries
        |> List.map (fun (path, hash) ->
            match Map.tryFind path keys with
            | None -> Ok(FiledRow.Unanalysed(path, hash))
            | Some identity ->
                let hits =
                    projectsOf path
                    |> List.choose (fun project ->
                        let key = AnalysisRecords.keyOf identity path project

                        AnalysisRecords.lookup store root key
                        |> Option.map (fun analysis -> project, key, analysis))

                match hits with
                | (project, key, analysis) :: others when others |> List.forall (fun (_, _, other) -> other = analysis) ->
                    Ok(FiledRow.Pinned(path, hash, identity, project, key.Value.Text))
                | _ -> Error path)

    match
        rows
        |> List.choose (fun row ->
            match row with
            | Error path -> Some path
            | Ok _ -> None)
    with
    | [] -> Ok(rows |> List.choose Result.toOption)
    | unresolved -> Error [ Refusal.AnalysesUnresolved unresolved ]

let private baselineOutputs
    (facts: Facts)
    (tree: string)
    (rows: FiledRow list)
    (passes: FullPasses)
    (knownInputs: (string * string) list)
    (declared: Map<string, Map<string, string>>)
    (runtimeCoverage: Map<string, RuntimeCoverageBaseline>)
    : string =
    let o = JsonObject()
    o["schema"] <- Schema
    o["runId"] <- facts.RunId
    o["tree"] <- tree
    o["analyzer"] <- AnalysisRecords.analyzerIdentity
    let p = JsonObject()
    let replayed = JsonObject()

    for KeyValue(project, pass) in passes.Passed do
        p[project] <- FullPass.key pass

        match pass with
        | FullPass.EarnedHere _ -> ()
        | FullPass.Replayed(_, from) ->
            let r = JsonObject()
            r["runId"] <- from.RunId
            r["worktree"] <- from.Worktree
            replayed[project] <- r

    o["projects"] <- p
    o["replayed"] <- replayed
    let unkeyed = JsonObject()

    for KeyValue(project, why) in passes.Unkeyed do
        unkeyed[project] <- why

    o["unkeyed"] <- unkeyed
    let known = JsonObject()

    for path, digest in knownInputs do
        known[path] <- digest

    o["knownInputs"] <- known
    let declaredReads = JsonObject()

    for KeyValue(project, digests) in declared do
        let d = JsonObject()

        for KeyValue(path, digest) in digests do
            d[path] <- digest

        declaredReads[project] <- d

    o["declared"] <- declaredReads
    let model = JsonObject()

    let strings (values: string list) =
        JsonArray(values |> List.map (fun v -> JsonValue.Create v :> JsonNode) |> List.toArray)

    for KeyValue(project, shape) in facts.CompileModel do
        let s = JsonObject()
        s["items"] <- strings shape.CompileItems
        s["defines"] <- strings shape.Defines
        s["references"] <- shape.References
        s["options"] <- shape.Options
        model[project] <- s

    o["compileModel"] <- model
    let coverage = JsonObject()

    for KeyValue(project, baseline) in runtimeCoverage do
        let c = JsonObject()
        c["runId"] <- baseline.RunId
        c["observedAt"] <- baseline.ObservedAt.ToString("o", CultureInfo.InvariantCulture)
        c["files"] <- strings (Set.toList baseline.SourceFiles)
        coverage[project] <- c

    o["runtimeCoverage"] <- coverage
    let manifest = JsonArray()

    let text (value: string) = JsonValue.Create value :> JsonNode

    for row in rows do
        match row with
        | FiledRow.Unanalysed(path, hash) -> manifest.Add(JsonArray(text path, text hash, null, null, null))
        | FiledRow.Pinned(path, hash, identity, project, key) ->
            manifest.Add(JsonArray(text path, text hash, text identity, text project, text key))

    o["manifest"] <- manifest
    o.ToJsonString()

/// The inputs T records beside its manifest (AUTOMATION-2044): the evidence-known inputs
/// (`TestEvidenceKey.knownInputDigests`), and every K_P content input of a project at T
/// (`contentInputs`, path and digest) the manifest does not hold, such as a declared read
/// (CHANGELOG.md, a fixture). A box baseline accepts such an input while its digest is still
/// T's; without it, every project whose K_P digests one was refused at restart and ran in full.
let internal knownInputsAt
    (root: string)
    (entries: (string * string) list)
    (contentInputs: (string * string) list)
    : (string * string) list =
    let manifest = entries |> List.map fst |> Set.ofList

    TestEvidenceKey.knownInputDigests root
    @ (contentInputs |> List.filter (fun (path, _) -> not (manifest.Contains path)))
    |> List.distinctBy fst

/// File T's baseline and name it in the index, or say which conditions refused it. The
/// cheap conditions are judged first and all of them reported; the projects' K_P keys
/// (`fullKeys`, which hashes the tree) and the index's file keys are read only once those
/// hold. A project with no K_P is left out and named, as long as another has one. Every
/// analysable file is pinned to its analysis record in `store`, read under `root` through each project `projectsOf` says compiles it (`pinRows`), or nothing is filed.
/// The index's complete runtime coverage (`runtimeCoverage`) and each project's declared reads
/// (`projectInputs`) are filed for the projects T passed.
/// Never throws for a store that cannot be written: that is `NotFiled`.
let file
    (store: OutcomeRecords.IOutcomeStore option)
    (root: string)
    (projectsOf: string -> string list)
    (fullKeys: unit -> Map<string, Result<string, string>>)
    (projectInputs: unit -> ProjectInputs)
    (fileKeys: unit -> Map<string, string>)
    (runtimeCoverage: unit -> Map<string, RuntimeCoverageBaseline>)
    (producer: Producer)
    (facts: Facts)
    : Result<Written, Refusal list> =
    let cheap =
        [ if store.IsNone then
              Refusal.NoStore
          if not facts.EarnsBaseline then
              Refusal.NotEarned
          match facts.ReceiptTree with
          | None -> Refusal.NoReceiptTree
          | Some(tree, _) when facts.SealedTree <> Some tree -> Refusal.NotSealed(facts.SealedTree, tree)
          | Some _ -> () ]

    match cheap, store, facts.ReceiptTree with
    | [], Some store, Some(tree, entries) ->
        fullPasses store facts.RunId facts.RunnableProjects (fullKeys ())
        |> Result.bind (fun passes ->
            pinRows store root projectsOf entries (fileKeys ())
            |> Result.map (fun rows -> passes, rows))
        |> Result.bind (fun (passes, rows) ->
            let key = keyOf tree
            let inputs = projectInputs ()

            let passed project _ = passes.Passed.ContainsKey project

            let outputs =
                baselineOutputs
                    facts
                    tree
                    rows
                    passes
                    (knownInputsAt root entries inputs.Content)
                    (inputs.Declared |> Map.filter passed)
                    (runtimeCoverage () |> Map.filter passed)

            match
                OutcomeStore.Through.supersede store (recordOf key tree (Some facts.RunId) producer) (Some outputs)
            with
            | None -> Error [ Refusal.NotFiled "the outcome store did not file the baseline" ]
            | Some bytes ->
                let entry =
                    { Tree = tree
                      Baseline = key.Value.Text
                      RunId = facts.RunId
                      At = producer.Now }

                let indexEntries, indexBytes =
                    appendIndex store producer entry |> Option.defaultValue (0, 0L)

                Ok
                    { Key = key.Value
                      Tree = tree
                      Projects = passes.Passed.Count
                      Files = entries.Length
                      Identified =
                        rows
                        |> List.filter (fun row ->
                            match row with
                            | FiledRow.Pinned _ -> true
                            | FiledRow.Unanalysed _ -> false)
                        |> List.length
                      Bytes = bytes
                      IndexEntries = indexEntries
                      IndexBytes = indexBytes
                      Unkeyed = passes.Unkeyed
                      Replayed =
                        passes.Passed
                        |> Map.toList
                        |> List.choose (fun (project, pass) ->
                            match pass with
                            | FullPass.EarnedHere _ -> None
                            | FullPass.Replayed(_, from) -> Some(project, from))
                        |> Map.ofList })
    | refusals, _, _ -> Error refusals

let private token (refusal: Refusal) =
    match refusal with
    | Refusal.NoStore -> "no-store"
    | Refusal.NotEarned -> "not-earned"
    | Refusal.NoReceiptTree -> "no-receipt-tree"
    | Refusal.NotSealed _ -> "not-sealed"
    | Refusal.LacksFullPass _ -> "lacks-full-pass"
    | Refusal.NotFiled _ -> "not-filed"
    | Refusal.AnalysesUnresolved _ -> "analyses-unresolved"

let private detail (refusal: Refusal) =
    match refusal with
    | Refusal.NoStore -> "no outcome store is wired"
    | Refusal.NotEarned -> "the run did not earn the full-suite baseline (not a full run that passed every project)"
    | Refusal.NoReceiptTree -> "the tree could not be read at completion"
    | Refusal.NotSealed(sealedTree, receipt) ->
        let sealedText = sealedTree |> Option.defaultValue "none"
        $"index not sealed at the receipt tree: sealed=%s{sealedText}, receipt=%s{receipt}"
    | Refusal.LacksFullPass(project, why) -> $"project %s{project} lacks a full-pass K_P record: %s{why}"
    | Refusal.NotFiled why -> why
    | Refusal.AnalysesUnresolved paths ->
        let named = String.concat ", " paths

        $"%d{paths.Length} analysable file(s) resolve to no single analysis record under any project that compiles them: %s{named}"

/// The completion's one log line. Every line starts `test-baseline: written` or
/// `test-baseline: not written`, carries `run=`, and a refusal names each failed condition
/// as a `reason=` token, so a daemon log can be counted by grep. A written line names each
/// project the baseline leaves out, and why.
let describe (runId: string) (elapsedMs: int64) (outcome: Result<Written, Refusal list>) : string =
    match outcome with
    | Ok w ->
        let leftOut =
            if Map.isEmpty w.Unkeyed then
                ""
            else
                let named =
                    w.Unkeyed
                    |> Map.toList
                    |> List.map (fun (project, why) -> $"%s{project} (%s{why})")
                    |> String.concat "; "

                $" — left out, so not vouched for: %s{named}"

        $"test-baseline: written run=%s{runId} tree=%s{w.Tree} projects=%d{w.Projects} files=%d{w.Files} "
        + $"identities=%d{w.Identified} bytes=%d{w.Bytes} index=%d{w.IndexEntries}/%d{IndexCapacity} "
        + $"index-bytes=%d{w.IndexBytes} replayed=%d{w.Replayed.Count} left-out=%d{w.Unkeyed.Count} ms=%d{elapsedMs}%s{leftOut}"
    | Error refusals ->
        let tokens = refusals |> List.map token |> List.distinct |> String.concat ","
        let details = refusals |> List.map detail |> String.concat "; "
        $"test-baseline: not written run=%s{runId} reason=%s{tokens} ms=%d{elapsedMs} — %s{details}"

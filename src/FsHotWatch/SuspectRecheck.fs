/// Re-check, in this process and before a verdict is graded, the files whose latest
/// check the daemon could not trust.
///
/// A check that declared a type incompatible with ITSELF is not a reading of the code
/// (`FcsDiagnosticFilter`), and its errors are reported under `fcs-internal`, which the
/// verdict counts as a checker fault: alone they give no verdict. Clearing them used to
/// take `fshw stop`, because the suspect answer sat in the in-memory check-result cache
/// and every later scan of the unchanged file replayed it. Stopping the daemon also
/// discards everything else it holds, including the test evidence a completed run
/// earned for this exact tree, so the next check re-ran the suite to re-earn it.
///
/// When a check settles holding such entries, the daemon drops only the suspect answers
/// (each file's cached result and its project's checker generation), scans once, and
/// settles again before the verdict is read. The scan asks the checker about those files,
/// never their saved `check` records, and its answers replace the records (FSHW-142). Test
/// evidence is not touched, and the scan re-earns nothing on an unchanged tree. The re-check
/// happens at most once per tree, so an answer that stays suspect is reported, not retried
/// forever.
///
/// A file still red after that scan is checked once more, through a new checker that shares
/// nothing with the daemon's (`Seams.AskFresh`): a new generation does not reach every state a
/// checker holds, and one false type error survived it into a land gate (FSHW-149). The new
/// checker's answer is the one the verdict reads and the one filed. Only survivors pay for the
/// new checker, once per tree, and it is let go of afterwards.
///
/// The same re-check covers any other diagnostic-only red in a file the change did not
/// touch (`diagnosticOnlyReds`), and each one files a `Receipt` in the outcome store.
module FsHotWatch.SuspectRecheck

open System
open System.IO
open System.Text.Json.Nodes

/// What one re-check through the daemon's own checker did.
[<RequireQualifiedAccess>]
type Outcome =
    /// An exclusive run (a test run, a build) is in flight, held by `holders`. Nothing
    /// was dropped or re-checked: its result folds against the checker state it started
    /// under, and a re-check under it would race that fold.
    | Refused of holders: string list
    /// Every file in `files` had its answer dropped and was checked again. `survivors`
    /// still hold a suspect answer after the re-check.
    | Rechecked of files: string list * survivors: string list

/// What a fresh checker made of a file the daemon's own checker still held red.
[<RequireQualifiedAccess>]
type FreshAnswer =
    /// Nothing is held against the file any more.
    | Clean
    /// It is red on the fresh answer too: what is held against it.
    | Red of said: string list
    /// The fresh checker did not answer (its check failed or was cancelled), so what the
    /// daemon's own checker said still stands.
    | NoAnswer

/// Both checkers' answers about one file.
type Compared =
    { File: string
      Own: string list
      Fresh: FreshAnswer }

/// How the automatic re-check of one tree ended.
[<RequireQualifiedAccess>]
type Settled =
    /// Nothing was re-checked: `holders` never let go of an exclusive run.
    | Refused of holders: string list
    /// The daemon's own checker cleared every file it was asked about again.
    | Cleared of files: string list
    /// `files` were re-checked, and each one still red was asked of a fresh checker.
    | AskedFresh of files: string list * survivors: Compared list * took: TimeSpan
    /// `survivors` of `files` stayed red, and no fresh checker could be asked: `holders`
    /// started an exclusive run after the re-check and never let go of it.
    | FreshRefused of files: string list * survivors: string list * holders: string list

module Settled =
    /// The files that were re-checked.
    let files =
        function
        | Settled.Refused _ -> []
        | Settled.Cleared files
        | Settled.AskedFresh(files, _, _)
        | Settled.FreshRefused(files, _, _) -> files

    /// The files still red after it.
    let survivors =
        function
        | Settled.Refused _
        | Settled.Cleared _ -> []
        | Settled.FreshRefused(_, survivors, _) -> survivors
        | Settled.AskedFresh(_, compared, _) ->
            compared
            |> List.choose (fun one ->
                match one.Fresh with
                | FreshAnswer.Clean -> None
                | FreshAnswer.Red _
                | FreshAnswer.NoAnswer -> Some one.File)

/// Why a file was re-checked.
[<RequireQualifiedAccess>]
type Reason =
    /// Its check declared a type incompatible with itself.
    | FcsInternal
    /// It held a failing diagnostic, no other kind of red was on the ledger, and this
    /// daemon saw no edit to it.
    | DiagnosticOnly

module Reason =
    let token =
        function
        | Reason.FcsInternal -> "fcs-internal"
        | Reason.DiagnosticOnly -> "diagnostic-only"

    let tryOfToken =
        function
        | "fcs-internal" -> Some Reason.FcsInternal
        | "diagnostic-only" -> Some Reason.DiagnosticOnly
        | _ -> None

/// The plugins whose ledger entries are statements about a source file. A red from
/// anything else (a build, a test run) is evidence of its own.
let private diagnosticPlugins =
    Set.ofList
        [ PluginActivity.FcsPluginName
          PluginActivity.FcsInternalPluginName
          PluginActivity.AnalyzersPluginName
          "lint" ]

/// The files holding a diagnostic-only red in a file the change did not touch: `failing`
/// is every failing ledger entry by file, `edited` says whether this daemon saw an edit.
///
/// A red beside any other kind of red selects nothing. A real compile error fails the
/// build, so it never reaches this as diagnostics alone, and a test failure means the
/// run is red whatever the diagnostics say. Pass only ERROR-severity entries: a warning
/// is deterministic, and a standing one would pay for a re-check on every tree.
let diagnosticOnlyReds
    (failing: Map<string, (string * ErrorLedger.ErrorEntry) list>)
    (edited: string -> bool)
    : string list =
    let onlyDiagnostics =
        failing
        |> Map.forall (fun _ entries -> entries |> List.forall (fun (plugin, _) -> diagnosticPlugins.Contains plugin))

    if onlyDiagnostics then
        failing
        |> Map.toList
        |> List.map fst
        |> List.filter (fun file -> Path.IsPathRooted file && not (edited file))
    else
        []

/// What a fresh checker did when asked.
type FreshPass =
    {
        /// The files it gave an answer for.
        Answered: Set<string>
        /// How long asking it took.
        Took: TimeSpan
    }

/// The daemon operations a re-check is made of, injected so the order is testable.
[<NoComparison; NoEquality>]
type Seams =
    {
        /// The names holding an exclusive run right now; empty when none does.
        ExclusiveHolders: unit -> string list
        /// Files to re-check: those whose latest check left a failing `fcs-internal` entry,
        /// and diagnostic-only reds in files the change did not touch (`diagnosticOnlyReds`).
        SuspectFiles: unit -> string list
        /// Files still holding a failing diagnostic, and what each one holds. Read after a re-check, when the rule
        /// `SuspectFiles` selects by no longer applies: a file does not stop being red
        /// because some other kind of red has joined it.
        StillSuspect: unit -> Map<string, string list>
        /// Drop one file's cached answer, distrust its saved `check` record and start a new
        /// checker generation for its project, so the next check of it asks the checker afresh.
        Drop: string -> unit
        /// Check the registered files and report their diagnostics.
        Recheck: unit -> Async<unit>
        /// `Drop` these files, then `Recheck` with their checks going to a new checker that
        /// shares no state with the daemon's own, and let go of that checker.
        AskFresh: string list -> Async<FreshPass>
    }

/// Refuse while an exclusive run is held; otherwise drop every suspect file's answer,
/// re-check once, and report which of those files are still suspect. A file that first
/// turns suspect during the re-check was not dropped here, so it is not reported as
/// this re-check's survivor; the next verdict still sees its entry.
let run (seams: Seams) : Async<Outcome> =
    async {
        match seams.ExclusiveHolders() with
        | _ :: _ as holders -> return Outcome.Refused holders
        | [] ->
            match seams.SuspectFiles() with
            | [] -> return Outcome.Rechecked([], [])
            | files ->
                files |> List.iter seams.Drop
                do! seams.Recheck()
                let still = seams.StillSuspect()
                return Outcome.Rechecked(files, files |> List.filter still.ContainsKey)
    }

/// The files this daemon's watcher has reported an edit to: what "the change touched" means
/// to a re-check. Monotonic for the daemon's life, so a once-edited file is left alone
/// rather than re-checked on a guess.
type EditedFiles() =
    let files = System.Collections.Concurrent.ConcurrentDictionary<string, unit>()

    member _.Note(changes: Events.FileChangeKind list) =
        for change in changes do
            match change with
            | Events.SourceChanged edited ->
                for file in edited do
                    files[file] <- ()
            | Events.ProjectChanged _
            | Events.SolutionChanged -> ()

    member _.Contains(file: string) : bool = files.ContainsKey file

/// The trees an automatic re-check has already run for. One per daemon: a tree gets one
/// re-check, whichever check first settled on it, and a check of a different tree gets
/// its own.
type RetriedTrees() =
    let claimed = System.Collections.Concurrent.ConcurrentDictionary<string, unit>()

    /// Claim the one re-check `treeHash` is allowed. `false` when it was already claimed.
    member _.TryClaim(treeHash: string) : bool = claimed.TryAdd(treeHash, ())

/// A re-check that has waited this many times for exclusive runs to finish stops waiting.
/// Each wait is a full settle under its own deadline, so this bounds only a host that
/// keeps starting new exclusive runs.
[<Literal>]
let MaxExclusiveWaits = 20

/// The record of one settled re-check.
type Receipt =
    {
        /// The content address of the tree it ran for.
        Tree: string
        /// Every file re-checked, and why.
        Rechecked: (string * Reason) list
        /// The files still red after it.
        Survivors: string list
    }

module Receipt =
    let private keyOf (tree: string) =
        ActionKey.create "suspect-recheck" [ "tree", tree ]

    let toJson (receipt: Receipt) : JsonNode =
        let o = JsonObject()
        o["tree"] <- JsonValue.Create receipt.Tree

        o["rechecked"] <-
            receipt.Rechecked
            |> List.map (fun (file, reason) ->
                JsonObject(
                    dict
                        [ "file", JsonValue.Create file :> JsonNode
                          "why", JsonValue.Create(Reason.token reason) :> JsonNode ]
                )
                :> JsonNode)
            |> Array.ofList
            |> JsonArray

        o["survivors"] <-
            receipt.Survivors
            |> List.map (fun file -> JsonValue.Create file :> JsonNode)
            |> Array.ofList
            |> JsonArray

        o

    /// `None` for anything this build cannot read.
    let tryOfJson (node: JsonNode) : Receipt option =
        try
            let rechecked =
                node["rechecked"].AsArray()
                |> Seq.map (fun e -> e["file"].GetValue<string>(), Reason.tryOfToken (e["why"].GetValue<string>()))
                |> List.ofSeq

            if rechecked |> List.exists (snd >> Option.isNone) then
                None
            else
                Some
                    { Tree = node["tree"].GetValue<string>()
                      Rechecked = rechecked |> List.map (fun (file, reason) -> file, Option.get reason)
                      Survivors = node["survivors"].AsArray() |> Seq.map _.GetValue<string>() |> List.ofSeq }
        with _ ->
            None

    /// File `receipt` with repo-relative paths: the store is shared across checkouts,
    /// and a key is a content address that speaks for any of them.
    let file (store: OutcomeRecords.IOutcomeStore) (binary: string) (repoRoot: string) (receipt: Receipt) : unit =
        let relative (file: string) =
            Path.GetRelativePath(repoRoot, file).Replace('\\', '/')

        let stored =
            { receipt with
                Rechecked = receipt.Rechecked |> List.map (fun (file, reason) -> relative file, reason)
                Survivors = receipt.Survivors |> List.map relative }

        let outcome =
            if List.isEmpty receipt.Survivors then
                OutcomeStore.Outcome.Pass
            else
                OutcomeStore.Outcome.Fail

        OutcomeStore.Through.fileComputed
            store
            (OutcomeStore.justRan
                (OutcomeStore.Record.ofAction
                    (keyOf receipt.Tree)
                    "suspect-recheck"
                    outcome
                    binary
                    repoRoot
                    DateTimeOffset.UtcNow)
                (Some((toJson stored).ToJsonString())))
        |> ignore

    /// The newest receipt filed for `tree`, from any process.
    let read (store: OutcomeRecords.IOutcomeStore) (tree: string) : Receipt option =
        match OutcomeStore.Through.lookupWithOutputs store (keyOf tree).Value with
        | Some(_, Some outputs) -> JsonNode.Parse outputs |> tryOfJson
        | _ -> None

/// What the automatic re-check needs beyond `Seams`.
[<NoComparison; NoEquality>]
type SettleSeams =
    {
        Recheck: Seams
        /// The content address of the tree being settled; `None` when it cannot be read.
        TreeHash: unit -> string option
        /// Wait until the host owns no work: every exclusive run finished and folded.
        AwaitQuiet: unit -> Async<unit>
        Log: string -> unit
        /// Why each currently suspect file is suspect; a file absent here is
        /// `Reason.DiagnosticOnly`. Read once, before anything is dropped.
        Reasons: unit -> Map<string, Reason>
        /// File the receipt of a re-check that ran.
        FileReceipt: Receipt -> unit
    }

/// The one line the automatic re-check logs.
let logLine (settled: Settled) : string =
    let named (parts: string list) = String.concat ", " parts

    let rechecked (files: string list) =
        $"re-checked %d{files.Length} suspect file(s) once for this tree: %s{named files}"

    let left =
        match Settled.survivors settled with
        | [] -> "no survivor"
        | survivors -> $"%d{survivors.Length} survivor(s), still suspect: %s{named survivors}"

    match settled with
    | Settled.Refused holders ->
        $"suspect re-check skipped: %s{named holders} still held an exclusive run after %d{MaxExclusiveWaits} waits"
    | Settled.Cleared files -> $"%s{rechecked files}; %s{left}"
    | Settled.FreshRefused(files, _, holders) ->
        $"%s{rechecked files}; %s{left}; no fresh checker was asked: %s{named holders} still held an exclusive run after %d{MaxExclusiveWaits} waits"
    | Settled.AskedFresh(files, compared, took) ->
        let said (messages: string list) = String.concat " | " messages

        let answers =
            compared
            |> List.map (fun one ->
                let fresh =
                    match one.Fresh with
                    | FreshAnswer.Clean -> "reported nothing"
                    | FreshAnswer.Red messages -> $"reported [%s{said messages}]"
                    | FreshAnswer.NoAnswer -> "gave no answer"

                $"%s{one.File}: this daemon's checker still reported [%s{said one.Own}], a fresh checker (%.1f{took.TotalSeconds}s) %s{fresh}")

        let answers = String.concat "; " answers
        $"%s{rechecked files}; %s{answers}; %s{left}"

/// Before a verdict is graded: when the settled check holds suspect entries and this tree
/// has not been re-checked yet, re-check them once (waiting for exclusive runs to finish,
/// never interrupting one), settle again, ask a fresh checker about the files still red and
/// settle once more, log the outcome and file its receipt. `None` when nothing was re-checked.
let settle (retried: RetriedTrees) (seams: SettleSeams) : Async<Settled option> =
    async {
        match seams.Recheck.SuspectFiles() with
        | [] -> return None
        | _ ->
            match seams.TreeHash() with
            | None ->
                seams.Log "suspect re-check skipped: the tree could not be read, so its one re-check cannot be counted"
                return None
            | Some tree when not (retried.TryClaim tree) -> return None
            | Some tree ->
                let reasons = seams.Reasons()

                // `run` refuses while an exclusive run is held; each refusal waits for the
                // host to finish its work, so a test run is never interrupted.
                let rec recheck waits =
                    async {
                        match! run seams.Recheck with
                        | Outcome.Refused _ when waits < MaxExclusiveWaits ->
                            do! seams.AwaitQuiet()
                            return! recheck (waits + 1)
                        | outcome -> return outcome
                    }

                // The same rule for the fresh checker's scan.
                let rec askFresh survivors waits =
                    async {
                        match seams.Recheck.ExclusiveHolders() with
                        | [] ->
                            let! pass = seams.Recheck.AskFresh survivors
                            return Ok pass
                        | _ :: _ when waits < MaxExclusiveWaits ->
                            do! seams.AwaitQuiet()
                            return! askFresh survivors (waits + 1)
                        | holders -> return Error holders
                    }

                let! settled =
                    async {
                        match! recheck 0 with
                        | Outcome.Refused holders -> return Settled.Refused holders
                        | Outcome.Rechecked(files, _) ->
                            // A plugin's ledger write can land after the scan the re-check
                            // waited for, so what survived is read only once it has settled.
                            do! seams.AwaitQuiet()
                            let own = seams.Recheck.StillSuspect()

                            match files |> List.filter own.ContainsKey with
                            | [] -> return Settled.Cleared files
                            | survivors ->
                                match! askFresh survivors 0 with
                                | Error holders -> return Settled.FreshRefused(files, survivors, holders)
                                | Ok pass ->
                                    do! seams.AwaitQuiet()
                                    let still = seams.Recheck.StillSuspect()

                                    let compared =
                                        survivors
                                        |> List.map (fun file ->
                                            { File = file
                                              Own = own[file]
                                              Fresh =
                                                match still.TryFind file with
                                                | None -> FreshAnswer.Clean
                                                | Some said when pass.Answered.Contains file -> FreshAnswer.Red said
                                                | Some _ -> FreshAnswer.NoAnswer })

                                    return Settled.AskedFresh(files, compared, pass.Took)
                    }

                seams.Log(logLine settled)

                match Settled.files settled with
                | [] -> ()
                | files ->
                    seams.FileReceipt
                        { Tree = tree
                          Rechecked =
                            files
                            |> List.map (fun file ->
                                file, reasons |> Map.tryFind file |> Option.defaultValue Reason.DiagnosticOnly)
                          Survivors = Settled.survivors settled }

                return Some settled
    }

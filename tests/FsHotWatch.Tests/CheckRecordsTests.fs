/// The persisted check-result store (ADR-059 §14, AUTOMATION-1361 phase 1): a check
/// filed in one process is served to a later one only while every input it was typed
/// against is unchanged, and what is served equals what a forced re-check reports.
module FsHotWatch.Tests.CheckRecordsTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open FsHotWatch
open FsHotWatch.CheckPipeline
open FsHotWatch.Events
open FsHotWatch.Tests.TestHelpers

/// Counts the checks a pipeline actually ran in FCS: a replay logs no start.
type private CheckCounter() =
    let mutable started = 0
    member _.Started = started

    interface FsHotWatch.PluginActivity.IActivitySink with
        member _.StartSubtask(_, _) = ()
        member _.UpdateSubtask(_, _) = ()
        member _.EndSubtask _ = ()

        member _.Log line =
            if line.StartsWith "check start " then
                started <- started + 1

        member _.SetSummary _ = ()

/// Library A (A1.fs, A2.fs) and B (B1.fs, B2.fs), B referencing A as an F# project.
/// A2 carries a type error and B2 a warning, so the store is exercised on diagnostics
/// that are not empty.
type private Tree =
    { Root: string
      A1: string
      A2: string
      B1: string
      B2: string
      ADll: string
      Framework: string array
      Base: FSharpProjectOptions }

    member this.A = this.Project "A" [ this.A1; this.A2 ] [] []

    member this.B = this.BWith []

    member this.BWith(extra: string list) =
        this.Project "B" [ this.B1; this.B2 ] [ this.ADll, this.A ] extra

    member this.Project name (files: string list) refs (extra: string list) =
        { this.Base with
            ProjectFileName = Path.Combine(this.Root, $"%s{name}.fsproj")
            SourceFiles = Array.ofList files
            OtherOptions =
                Array.concat
                    [ this.Framework
                      [| for out, _ in refs -> $"-r:%s{out}" |]
                      Array.ofList extra ]
            ReferencedProjects = [| for out, o in refs -> FSharpReferencedProject.FSharpReference(out, o) |]
            UseScriptResolutionRules = false
            ProjectId = None
            Stamp = None }

let private a1Text = [| "module A1"; "let v : int = 1" |]

let private a2Text =
    [| "module A2"; "let w : int = A1.v + 1"; "let bad : int = \"s\"" |]

let private b1Text = [| "module B1"; "let y : int = A1.v + A2.w" |]

let private b2Text =
    [| "module B2"; "let f (x: int) ="; "    match x with"; "    | 1 -> B1.y" |]

let private treeIn (checker: FSharpChecker) (root: string) =
    Directory.CreateDirectory root |> ignore
    let path name = Path.Combine(root, name)
    File.WriteAllLines(path "A1.fs", a1Text)
    File.WriteAllLines(path "A2.fs", a2Text)
    File.WriteAllLines(path "B1.fs", b1Text)
    File.WriteAllLines(path "B2.fs", b2Text)
    let baseScript = path "Base.fsx"
    File.WriteAllLines(baseScript, [| "let placeholder = 0" |])

    let baseOptions, _ =
        scriptProjectOptions (checker, baseScript, SourceText.ofString (File.ReadAllText baseScript))
        |> Async.RunSynchronously

    let aDll = Path.Combine(root, "A", "bin", "A.dll")
    Directory.CreateDirectory(Path.GetDirectoryName aDll) |> ignore

    { Root = root
      A1 = path "A1.fs"
      A2 = path "A2.fs"
      B1 = path "B1.fs"
      B2 = path "B2.fs"
      ADll = aDll
      Framework = baseOptions.OtherOptions |> Array.filter (fun o -> not (o.EndsWith ".fsx"))
      Base = baseOptions }

let private storeIn (dir: string) =
    OutcomeStore.Store(
        { Root = Path.Combine(dir, "outcomes")
          Ttl = OutcomeStore.defaultTtl
          MaxBytes = OutcomeStore.defaultMaxBytes
          Log = ignore }
    )

/// A fresh process's view: a new checker, a new pipeline, the same store on disk.
let private restart (tree: Tree) (store: OutcomeStore.Store option) (toolchain: string) (b: FSharpProjectOptions) =
    let checker = FsHotWatch.Daemon.Daemon.createChecker ()
    let counter = CheckCounter()

    let pipeline =
        match store with
        | Some store ->
            CheckPipeline(
                checker,
                activity = counter,
                repoRoot = tree.Root,
                checkRecords = store,
                checkToolchain = toolchain
            )
        | None -> CheckPipeline(checker, activity = counter, repoRoot = tree.Root)

    pipeline.RegisterProject(tree.A.ProjectFileName, tree.A)
    pipeline.RegisterProject(b.ProjectFileName, b)
    pipeline, counter

let private toolchain = "toolchain-under-test"

let private optionsFor (tree: Tree) (file: string) =
    if file = tree.A1 || file = tree.A2 then tree.A else tree.B

/// Check `files` in order through `pipeline` and return each one's projection.
let private checkAll (tree: Tree) (pipeline: CheckPipeline) (files: string list) =
    [ for file in files do
          match pipeline.CheckFile(AbsFilePath.create file) |> Async.RunSynchronously with
          | Some result -> file, CheckRecords.CheckOutputs.ofResult (Some tree.Root) result
          | None -> failwith $"no check result for %s{file}" ]

/// What a forced check reports: a new checker, no store, nothing cached.
let private forced (tree: Tree) (b: FSharpProjectOptions) (files: string list) =
    let pipeline, _ = restart tree None toolchain b
    checkAll tree pipeline files |> Map.ofList

let private replay (tree: Tree) (pipeline: CheckPipeline) (b: FSharpProjectOptions) (file: string) =
    let options =
        if file = tree.B1 || file = tree.B2 then
            b
        else
            optionsFor tree file

    pipeline.ReplayCheck(AbsFilePath.create file, options)

/// Check every file and file the records under `toolchain`: the state a daemon leaves behind.
let private seededUnder (toolchain: string) (dir: string) =
    let checker = FsHotWatch.Daemon.Daemon.createChecker ()
    let tree = treeIn checker (Path.Combine(dir, "repo"))
    let store = storeIn dir
    let pipeline, _ = restart tree (Some store) toolchain tree.B
    let files = [ tree.A1; tree.A2; tree.B1; tree.B2 ]
    let checkedNow = checkAll tree pipeline files |> Map.ofList
    let filed = pipeline.PersistCheckRecords()
    tree, store, files, checkedNow, filed

/// Check every file and file the records: the state a daemon leaves behind.
let private seeded (dir: string) = seededUnder toolchain dir

/// fshw build N's checker build, and N+1's: the same FCS, FSharp.Core and record schema,
/// a new fshw version and module id (AUTOMATION-1616).
let private buildN: CheckCache.CheckerBuild =
    { Fcs = "FSharp.Compiler.Service@43.12.402.0/11111111-1111-1111-1111-111111111111"
      FSharpCore = "FSharp.Core@10.0.0.0/22222222-2222-2222-2222-222222222222"
      Fshw = "FsHotWatch@0.10.0.110/33333333-3333-3333-3333-333333333333"
      RecordSchema = CheckCache.CheckRecordSchema }

let private buildNPlus1 =
    { buildN with
        Fshw = "FsHotWatch@0.10.0.111/44444444-4444-4444-4444-444444444444" }

[<Fact(Timeout = 240000)>]
let ``records filed by one fshw build replay under the next when FCS, FSharp.Core and the schema are unchanged`` () =
    withTempDir "check-records-next-build" (fun dir ->
        let tree, store, files, _, filed =
            seededUnder (CheckCache.CheckerBuild.keyIdentity buildN) dir

        test <@ filed = 4 @>

        let next, counter =
            restart tree (Some store) (CheckCache.CheckerBuild.keyIdentity buildNPlus1) tree.B

        for file in files do
            test <@ replay tree next tree.B file |> Option.isSome @>

        test <@ counter.Started = 0 @>)

[<Fact(Timeout = 240000)>]
let ``a schema bump, an FCS version or an FSharp.Core version re-keys every record`` () =
    withTempDir "check-records-rekey" (fun dir ->
        let tree, store, files, _, _ =
            seededUnder (CheckCache.CheckerBuild.keyIdentity buildN) dir

        let rekeyed =
            [ { buildNPlus1 with
                  RecordSchema = CheckCache.CheckRecordSchema + "-bumped" }
              { buildNPlus1 with
                  Fcs = "FSharp.Compiler.Service@43.12.403.0/11111111-1111-1111-1111-111111111111" }
              { buildNPlus1 with
                  FSharpCore = "FSharp.Core@10.0.1.0/22222222-2222-2222-2222-222222222222" } ]

        for build in rekeyed do
            let pipeline, _ =
                restart tree (Some store) (CheckCache.CheckerBuild.keyIdentity build) tree.B

            for file in files do
                test <@ replay tree pipeline tree.B file = None @>)

[<Fact(Timeout = 240000)>]
let ``a restart replays every filed check, equal to a forced re-check, without running FCS`` () =
    withTempDir "check-records-replay" (fun dir ->
        let tree, store, files, checkedNow, filed = seeded dir
        test <@ filed = 4 @>

        // Positive controls: the store is exercised on an error and a warning.
        let severities file =
            match checkedNow[file] with
            | Some outputs -> outputs.Diagnostics |> List.map _.Severity
            | None -> []

        test
            <@
                severities tree.A2
                |> List.contains FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error
            @>

        test
            <@
                severities tree.B2
                |> List.contains FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Warning
            @>

        let pipeline, counter = restart tree (Some store) toolchain tree.B

        let replayed =
            [ for file in files -> file, replay tree pipeline tree.B file ] |> Map.ofList

        test <@ counter.Started = 0 @>
        test <@ replayed |> Map.forall (fun _ outputs -> outputs.IsSome) @>

        let fresh = forced tree tree.B files

        for file in files do
            test <@ replayed[file] = fresh[file] @>)

[<Fact(Timeout = 240000)>]
let ``an edited file misses and a comment edit upstream is cut off once the edited file is re-checked`` () =
    withTempDir "check-records-comment" (fun dir ->
        let tree, store, files, _, _ = seeded dir
        File.AppendAllLines(tree.A1, [| "// a comment changes the bytes, not the API" |])

        let pipeline, counter = restart tree (Some store) toolchain tree.B
        test <@ replay tree pipeline tree.B tree.A1 = None @>

        // Lazily, in dependency order: re-check the miss, file it, and walk on.
        checkAll tree pipeline [ tree.A1 ] |> ignore
        test <@ pipeline.PersistCheckRecords() = 1 @>
        let checks = counter.Started

        let replayed =
            [ for file in files -> file, replay tree pipeline tree.B file ] |> Map.ofList

        test <@ counter.Started = checks @>
        test <@ replayed |> Map.forall (fun _ outputs -> outputs.IsSome) @>
        let fresh = forced tree tree.B files

        for file in files do
            test <@ replayed[file] = fresh[file] @>)

[<Fact(Timeout = 240000)>]
let ``an API edit upstream misses every file after it, in its project and downstream`` () =
    withTempDir "check-records-api" (fun dir ->
        let tree, store, files, _, _ = seeded dir
        // `v` changes type: A2 and B1 now report errors they did not before.
        File.WriteAllLines(tree.A1, [| "module A1"; "let v : string = \"one\"" |])

        let pipeline, _ = restart tree (Some store) toolchain tree.B
        checkAll tree pipeline [ tree.A1 ] |> ignore
        test <@ pipeline.PersistCheckRecords() = 1 @>
        test <@ replay tree pipeline tree.B tree.A1 |> Option.isSome @>

        for file in [ tree.A2; tree.B1; tree.B2 ] do
            test <@ replay tree pipeline tree.B file = None @>

        // Re-checked and filed in order, they are served again, and equal a forced check.
        checkAll tree pipeline [ tree.A2; tree.B1; tree.B2 ] |> ignore
        test <@ pipeline.PersistCheckRecords() = 3 @>
        let fresh = forced tree tree.B files

        for file in files do
            test <@ replay tree pipeline tree.B file = fresh[file] @>)

[<Fact(Timeout = 240000)>]
let ``a changed project option, toolchain or referenced output misses exactly the files it reaches`` () =
    withTempDir "check-records-inputs" (fun dir ->
        let tree, store, files, _, _ = seeded dir

        // A define on B reaches B's files only.
        let defined = tree.BWith [ "--define:EXTRA" ]
        let pipeline, _ = restart tree (Some store) toolchain defined
        test <@ replay tree pipeline defined tree.A1 |> Option.isSome @>
        test <@ replay tree pipeline defined tree.A2 |> Option.isSome @>
        test <@ replay tree pipeline defined tree.B1 = None @>
        test <@ replay tree pipeline defined tree.B2 = None @>

        // Another checker build reaches every file.
        let other, _ = restart tree (Some store) "another-toolchain" tree.B

        for file in files do
            test <@ replay tree other tree.B file = None @>

        // A's output appearing (or its bytes changing) reaches B, whose check may type
        // against it, and not A.
        File.WriteAllText(tree.ADll, "not the bytes B was checked against")
        let rebuilt, _ = restart tree (Some store) toolchain tree.B
        test <@ replay tree rebuilt tree.B tree.A1 |> Option.isSome @>
        test <@ replay tree rebuilt tree.B tree.B1 = None @>
        test <@ replay tree rebuilt tree.B tree.B2 = None @>)

[<Fact(Timeout = 240000)>]
let ``a check whose input moved before it was filed is not filed`` () =
    withTempDir "check-records-moved" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let store = storeIn dir
        let pipeline, _ = restart tree (Some store) toolchain tree.B
        checkAll tree pipeline [ tree.A1; tree.A2 ] |> ignore
        // A1 edited after its check and before the records are filed.
        File.AppendAllLines(tree.A1, [| "let later = 2" |])
        test <@ pipeline.PersistCheckRecords() = 0 @>

        let restarted, _ = restart tree (Some store) toolchain tree.B
        test <@ replay tree restarted tree.B tree.A1 = None @>
        test <@ replay tree restarted tree.B tree.A2 = None @>)

[<Fact(Timeout = 240000)>]
let ``a reverted edit is served again: the store is addressed by content`` () =
    withTempDir "check-records-revert" (fun dir ->
        let tree, store, files, _, _ = seeded dir
        let original = File.ReadAllText tree.B1
        File.WriteAllText(tree.B1, original + "\nlet z = 3\n")
        let edited, _ = restart tree (Some store) toolchain tree.B
        test <@ replay tree edited tree.B tree.B1 = None @>
        File.WriteAllText(tree.B1, original)
        let reverted, _ = restart tree (Some store) toolchain tree.B

        for file in files do
            test <@ replay tree reverted tree.B file |> Option.isSome @>)

// ---------------------------------------------------------------------------
// Early cutoff at a restart (AUTOMATION-1507): the edited file is checked first, and
// the files after it, in its project and downstream, are looked up again by its API
// signature before any of them is checked in FCS.
// ---------------------------------------------------------------------------

/// Project C: three files, each using the one before it, the middle one the edit; and D,
/// one file, referencing C. C3 carries a type error, so C's records hold a diagnostic.
type private Cut =
    {
        C: FSharpProjectOptions
        D: FSharpProjectOptions
        /// C1, C2, C3.
        Files: string list
        D1: string
    }

let private projectC (tree: Tree) : Cut =
    let path name = Path.Combine(tree.Root, name)
    File.WriteAllLines(path "C1.fs", [| "module C1"; "let one () : int = 1" |])
    File.WriteAllLines(path "C2.fs", [| "module C2"; "let two () : int = C1.one () + 1" |])
    File.WriteAllLines(path "C3.fs", [| "module C3"; "let three () : int = C2.two () + 1"; "let bad : int = \"s\"" |])
    File.WriteAllLines(path "D1.fs", [| "module D1"; "let four () : int = C3.three () + 1" |])
    let files = [ path "C1.fs"; path "C2.fs"; path "C3.fs" ]
    let c = tree.Project "C" files [] []

    { C = c
      D = tree.Project "D" [ path "D1.fs" ] [ Path.Combine(tree.Root, "C", "bin", "C.dll"), c ] []
      Files = files
      D1 = path "D1.fs" }

/// A pipeline over C and D, with the store `store`.
let private pipelineC (tree: Tree) (store: OutcomeStore.Store option) (cut: Cut) =
    let checker = FsHotWatch.Daemon.Daemon.createChecker ()
    let counter = CheckCounter()

    let pipeline =
        match store with
        | Some store ->
            CheckPipeline(
                checker,
                activity = counter,
                repoRoot = tree.Root,
                checkRecords = store,
                checkToolchain = toolchain
            )
        | None -> CheckPipeline(checker, activity = counter, repoRoot = tree.Root)

    pipeline.RegisterProject(cut.C.ProjectFileName, cut.C)
    pipeline.RegisterProject(cut.D.ProjectFileName, cut.D)
    pipeline, counter

/// `file` checked through `pipeline` as a scan dispatches it: with its project's options.
let private checkIn (pipeline: CheckPipeline) (cut: Cut) (file: string) =
    async {
        let options = if file = cut.D1 then cut.D else cut.C

        match! pipeline.CheckFileWithOptions(AbsFilePath.create file, options) with
        | Some result -> return file, result
        | None -> return failwith $"no check result for %s{file}"
    }

let private outputsOf (tree: Tree) (result: FileCheckResult) =
    CheckRecords.CheckOutputs.ofResult (Some tree.Root) result

/// C and D checked and filed: what a daemon leaves behind. Returns what each file reported.
let private seededC (dir: string) =
    let checker = FsHotWatch.Daemon.Daemon.createChecker ()
    let tree = treeIn checker (Path.Combine(dir, "repo"))
    let store = storeIn dir
    let cut = projectC tree
    let seeding, _ = pipelineC tree (Some store) cut

    let seeded =
        [ for file in cut.Files @ [ cut.D1 ] ->
              let _, result = checkIn seeding cut file |> Async.RunSynchronously
              file, outputsOf tree result ]
        |> Map.ofList

    test <@ seeding.PersistCheckRecords() = 4 @>
    tree, store, cut, seeded

let private isReplayed (result: FileCheckResult) =
    match result.CheckResults with
    | Replayed _ -> true
    | _ -> false

/// What every file of C and D reports, checked in FCS by a pipeline with no store.
let private forcedC (tree: Tree) (cut: Cut) =
    let pipeline, _ = pipelineC tree None cut

    [ for file in cut.Files @ [ cut.D1 ] ->
          let _, result = checkIn pipeline cut file |> Async.RunSynchronously
          file, outputsOf tree result ]
    |> Map.ofList

/// C2 edited in its body: `two` returns another value of the same type.
let private editBody (cut: Cut) =
    File.WriteAllLines(cut.Files[1], [| "module C2"; "let two () : int = C1.one () + 2" |])

/// Check `files` at once, after declaring them dispatched together, as a scan does.
let private dispatched (pipeline: CheckPipeline) (cut: Cut) (files: string list) =
    pipeline.ExpectChecks [ for file in files -> AbsFilePath.create file, cut.C.ProjectFileName ]

    let results =
        files
        |> List.map (checkIn pipeline cut)
        |> Async.Parallel
        |> Async.RunSynchronously
        |> Map.ofArray

    pipeline.EndExpectedChecks()
    results

[<Fact(Timeout = 240000)>]
let ``a body-only edit is cut off at the edited file, in its project and downstream`` () =
    withTempDir "check-records-cutoff" (fun dir ->
        let tree, store, cut, _ = seededC dir
        editBody cut
        let pipeline, counter = pipelineC tree (Some store) cut
        let _, first = checkIn pipeline cut cut.Files[0] |> Async.RunSynchronously
        let _, edited = checkIn pipeline cut cut.Files[1] |> Async.RunSynchronously
        test <@ isReplayed first @>
        test <@ not (isReplayed edited) @>
        test <@ counter.Started = 1 @>

        // Nothing is filed yet: the cutoff reads the check this pipeline just ran.
        let _, after = checkIn pipeline cut cut.Files[2] |> Async.RunSynchronously
        let _, downstream = checkIn pipeline cut cut.D1 |> Async.RunSynchronously
        test <@ isReplayed after @>
        test <@ isReplayed downstream @>
        test <@ counter.Started = 1 @>
        let fresh = forcedC tree cut
        test <@ outputsOf tree after = fresh[cut.Files[2]] @>
        test <@ outputsOf tree downstream = fresh[cut.D1] @>)

[<Fact(Timeout = 240000)>]
let ``an edit to a file with errors cuts nothing off: it has no API signature to key by`` () =
    withTempDir "check-records-cutoff-errors" (fun dir ->
        let tree, store, files, _, _ = seeded dir
        // A2 reports an error, so its signature is unknown and the files after it are
        // keyed by its content, which moved.
        File.WriteAllLines(tree.A2, [| "module A2"; "let w : int = A1.v + 2"; "let bad : int = \"s\"" |])
        let pipeline, counter = restart tree (Some store) toolchain tree.B
        checkAll tree pipeline [ tree.A1; tree.A2 ] |> ignore
        test <@ counter.Started = 1 @>

        let downstream =
            [ for file in [ tree.B1; tree.B2 ] ->
                  (pipeline.CheckFile(AbsFilePath.create file) |> Async.RunSynchronously).Value ]

        test <@ downstream |> List.forall (isReplayed >> not) @>
        test <@ counter.Started = 3 @>
        let fresh = forced tree tree.B files

        for result in downstream do
            test <@ outputsOf tree result = fresh[AbsFilePath.value result.File] @>)

[<Fact(Timeout = 240000)>]
let ``files dispatched together wait for the edited file before them, then replay`` () =
    withTempDir "check-records-cutoff-together" (fun dir ->
        let tree, store, cut, _ = seededC dir
        editBody cut
        let pipeline, counter = pipelineC tree (Some store) cut
        // The last file first: it must not decide before the edited file is checked.
        let results = dispatched pipeline cut (List.rev cut.Files)
        test <@ counter.Started = 1 @>
        test <@ not (isReplayed results[cut.Files[1]]) @>
        test <@ isReplayed results[cut.Files[2]] @>
        test <@ isReplayed results[cut.Files[0]] @>
        test <@ outputsOf tree results[cut.Files[2]] = (forcedC tree cut)[cut.Files[2]] @>)

[<Fact(Timeout = 240000)>]
let ``an API edit still re-checks every file after it, though they were dispatched together`` () =
    withTempDir "check-records-cutoff-api" (fun dir ->
        let tree, store, cut, seededOutputs = seededC dir
        // `two` now returns a string: C3 reports a new error.
        File.WriteAllLines(cut.Files[1], [| "module C2"; "let two () : string = \"two\"" |])
        let pipeline, counter = pipelineC tree (Some store) cut
        let results = dispatched pipeline cut (List.rev cut.Files)
        test <@ counter.Started = 2 @>
        test <@ not (isReplayed results[cut.Files[2]]) @>
        let _, downstream = checkIn pipeline cut cut.D1 |> Async.RunSynchronously
        test <@ not (isReplayed downstream) @>
        let fresh = forcedC tree cut
        test <@ outputsOf tree results[cut.Files[2]] = fresh[cut.Files[2]] @>
        test <@ outputsOf tree downstream = fresh[cut.D1] @>
        // The positive control: C3's answer really differs from the one on file.
        test <@ fresh[cut.Files[2]] <> seededOutputs[cut.Files[2]] @>)

[<Fact(Timeout = 240000)>]
let ``a wait for a dispatched check that never runs ends when the dispatch ends`` () =
    withTempDir "check-records-cutoff-abandoned" (fun dir ->
        let tree, store, cut, _ = seededC dir
        editBody cut
        let pipeline, counter = pipelineC tree (Some store) cut
        pipeline.ExpectChecks [ for file in cut.Files -> AbsFilePath.create file, cut.C.ProjectFileName ]
        // C2 is dispatched but never checked; C3 is checked while the dispatch is open.
        let pending = checkIn pipeline cut cut.Files[2] |> Async.StartAsTask
        pipeline.EndExpectedChecks()
        let _, after = pending.Result
        test <@ not (isReplayed after) @>
        test <@ counter.Started = 1 @>)

[<Fact(Timeout = 240000)>]
let ``with nothing on file, files dispatched together are all checked and none waits`` () =
    withTempDir "check-records-cutoff-cold" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let cut = projectC tree
        let pipeline, counter = pipelineC tree (Some(storeIn dir)) cut
        let results = dispatched pipeline cut (List.rev cut.Files)
        test <@ counter.Started = 3 @>
        test <@ results |> Map.forall (fun _ result -> not (isReplayed result)) @>)

// ---------------------------------------------------------------------------
// A record's key does not depend on which records existed when it was filed
// (AUTOMATION-1606). An earlier file is named by the API signature its check declared;
// a file filed before an earlier one had a record must not be keyed by that file's
// content, or the earlier file's record, filed later, orphans it.
// ---------------------------------------------------------------------------

let private checkEach (pipeline: CheckPipeline) (cut: Cut) (files: string list) =
    for file in files do
        checkIn pipeline cut file |> Async.RunSynchronously |> ignore

[<Fact(Timeout = 240000)>]
let ``a record filed late for an earlier file lets every file after it replay`` () =
    withTempDir "check-records-late" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let store = storeIn dir
        let cut = projectC tree
        let pipeline, _ = pipelineC tree (Some store) cut
        // C2 has no check yet: C1, C3 and D1 do, and are filed first.
        checkEach pipeline cut [ cut.Files[0]; cut.Files[2]; cut.D1 ]
        pipeline.PersistCheckRecords() |> ignore
        // C2 is checked and filed later, by the same daemon.
        checkEach pipeline cut [ cut.Files[1] ]
        pipeline.PersistCheckRecords() |> ignore

        // A new process reads every file from the store, the files after C2 included.
        let restarted, counter = pipelineC tree (Some store) cut

        let results =
            [ for file in cut.Files @ [ cut.D1 ] -> checkIn restarted cut file |> Async.RunSynchronously ]
            |> Map.ofList

        test <@ results |> Map.forall (fun _ result -> isReplayed result) @>
        test <@ counter.Started = 0 @>
        let fresh = forcedC tree cut

        for KeyValue(file, result) in results do
            test <@ outputsOf tree result = fresh[file] @>)

[<Fact(Timeout = 240000)>]
let ``a record filed late after an API edit does not let the files checked before the edit replay`` () =
    withTempDir "check-records-late-api" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let store = storeIn dir
        let cut = projectC tree
        let pipeline, _ = pipelineC tree (Some store) cut
        checkEach pipeline cut [ cut.Files[0]; cut.D1 ]
        let _, before = checkIn pipeline cut cut.Files[2] |> Async.RunSynchronously
        pipeline.PersistCheckRecords() |> ignore
        // C2's API changes before it is checked: C3 and D1 were checked against the old one.
        File.WriteAllLines(cut.Files[1], [| "module C2"; "let two () : string = \"two\"" |])
        checkEach pipeline cut [ cut.Files[1] ]
        pipeline.PersistCheckRecords() |> ignore

        let restarted, _ = pipelineC tree (Some store) cut
        test <@ restarted.ReplayCheck(AbsFilePath.create cut.Files[1], cut.C) |> Option.isSome @>
        test <@ restarted.ReplayCheck(AbsFilePath.create cut.Files[2], cut.C) = None @>
        test <@ restarted.ReplayCheck(AbsFilePath.create cut.D1, cut.D) = None @>
        // The positive control: C3's answer really moved with C2's API.
        test <@ (forcedC tree cut)[cut.Files[2]] <> outputsOf tree before @>)

[<Fact(Timeout = 240000)>]
let ``checks behind a file that never gets a record are reported as provisional behind it, and not filed`` () =
    withTempDir "check-records-provisional" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let store = storeIn dir
        let cut = projectC tree
        let pipeline, _ = pipelineC tree (Some store) cut
        // C2 is never checked in this daemon: C3, and D1 downstream, wait behind it.
        checkEach pipeline cut [ cut.Files[0]; cut.Files[2]; cut.D1 ]
        test <@ pipeline.PersistCheckRecords() = 1 @>
        test <@ pipeline.ProvisionalAfterFiling = [ cut.Files[1], 2 ] @>

        let restarted, _ = pipelineC tree (Some store) cut
        test <@ restarted.ReplayCheck(AbsFilePath.create cut.Files[2], cut.C) = None @>
        test <@ restarted.ReplayCheck(AbsFilePath.create cut.D1, cut.D) = None @>

        // The control: a file with errors is not unknown. C3 reports one, and is filed with
        // D1 after it, keyed by its content.
        checkEach pipeline cut [ cut.Files[1] ]
        test <@ pipeline.PersistCheckRecords() = 3 @>
        test <@ List.isEmpty pipeline.ProvisionalAfterFiling @>)

[<Fact(Timeout = 240000)>]
let ``checks held behind an unknown file are bounded by one per file and current project`` () =
    withTempDir "check-records-held" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let store = storeIn dir
        let cut = projectC tree
        let pipeline, _ = pipelineC tree (Some store) cut
        checkEach pipeline cut [ cut.Files[0]; cut.Files[2]; cut.D1 ]
        pipeline.PersistCheckRecords() |> ignore
        test <@ pipeline.PendingRecordCount = 2 @>

        // A re-check replaces its slot's entry: the set does not grow with checks.
        checkEach pipeline cut [ cut.Files[2]; cut.Files[2]; cut.D1 ]
        pipeline.PersistCheckRecords() |> ignore
        test <@ pipeline.PendingRecordCount = 2 @>

        // C's options are replaced: an entry checked under the old ones is released, though
        // its file's bytes still hold.
        let redefined =
            { cut.C with
                OtherOptions = Array.append cut.C.OtherOptions [| "--define:REDEFINED" |] }

        pipeline.RegisterProject(redefined.ProjectFileName, redefined)
        pipeline.PersistCheckRecords() |> ignore
        test <@ pipeline.PendingRecordCount = 1 @>
        test <@ pipeline.ProvisionalAfterFiling = [ cut.Files[1], 1 ] @>)

[<Fact(Timeout = 240000)>]
let ``a check answered and not yet filed answers the same question again, until an input moves`` () =
    // FSHW-208: behind a file with no record nothing is filed, and a cold daemon asked FCS the
    // same question once per change batch and once more for its scan.
    withTempDir "check-records-unfiled" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let cut = projectC tree
        let pipeline, counter = pipelineC tree (Some(storeIn dir)) cut
        // C2 is never checked: C3, and D1 downstream, wait behind it.
        let behind = [ cut.Files[2]; cut.D1 ]

        let first =
            [ for file in behind -> checkIn pipeline cut file |> Async.RunSynchronously ]

        pipeline.PersistCheckRecords() |> ignore
        test <@ counter.Started = 2 @>

        let again =
            [ for file in behind -> checkIn pipeline cut file |> Async.RunSynchronously ]

        test <@ counter.Started = 2 @>

        for (_, asked), (_, answered) in List.zip first again do
            test <@ isReplayed answered && outputsOf tree answered = outputsOf tree asked @>

        // A live check is still a live check.
        let live =
            pipeline.CheckFileLive(AbsFilePath.create cut.D1, cut.D)
            |> Async.RunSynchronously

        test <@ live |> Option.exists (isReplayed >> not) @>
        test <@ counter.Started = 3 @>

        // C1, before both of them, moves: neither answer describes the files on disk.
        File.WriteAllLines(cut.Files[0], [| "module C1"; "let one () : int = 2" |])

        for file in behind do
            let _, result = checkIn pipeline cut file |> Async.RunSynchronously
            test <@ not (isReplayed result) @>

        test <@ counter.Started = 5 @>)

[<Fact(Timeout = 240000)>]
let ``a check that waited for a slot while another answered its question starts nothing`` () =
    withTempDir "check-records-queued" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let cut = projectC tree
        let counter = CheckCounter()

        let concurrency =
            match WorkScheduler.CheckConcurrency.tryCreate 1 with
            | Some one -> one
            | None -> failwith "one check at a time is a valid bound"

        let pipeline =
            CheckPipeline(
                checker,
                activity = counter,
                repoRoot = tree.Root,
                maxConcurrentChecks = concurrency,
                checkRecords = storeIn dir,
                checkToolchain = toolchain
            )

        pipeline.RegisterProject(cut.C.ProjectFileName, cut.C)
        let answering = new Threading.ManualResetEventSlim(false)

        pipeline.AskThrough(fun checker path snapshot ->
            async {
                do! Async.AwaitWaitHandle answering.WaitHandle |> Async.Ignore
                return! ProjectSnapshots.parseAndCheck checker path snapshot
            })

        let first = checkIn pipeline cut cut.Files[0] |> Async.StartAsTask
        waitUntil (fun () -> counter.Started = 1) 60000
        // The only slot is taken, so this one queues before it can see the running check.
        let queued = checkIn pipeline cut cut.Files[0] |> Async.StartAsTask
        waitUntil (fun () -> pipeline.Admission.Scheduler.Queued = 1) 60000
        answering.Set()
        test <@ not (isReplayed (snd first.Result)) @>
        test <@ isReplayed (snd queued.Result) @>
        test <@ counter.Started = 1 @>)

/// Projects E and F, each compiling Shared.fs and then a file of its own that uses it.
let private sharedProjects (tree: Tree) =
    let path name = Path.Combine(tree.Root, name)
    File.WriteAllLines(path "Shared.fs", [| "module Shared"; "let one () : int = 1" |])
    File.WriteAllLines(path "E1.fs", [| "module E1"; "let e () : int = Shared.one () + 1" |])
    File.WriteAllLines(path "F1.fs", [| "module F1"; "let f () : int = Shared.one () + 2" |])
    let e = tree.Project "E" [ path "Shared.fs"; path "E1.fs" ] [] []
    let f = tree.Project "F" [ path "Shared.fs"; path "F1.fs" ] [] []
    e, f, path "Shared.fs", path "E1.fs", path "F1.fs"

[<Fact(Timeout = 240000)>]
let ``a file compiled into two projects is filed, and replayed, in each project's context`` () =
    withTempDir "check-records-shared" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let store = storeIn dir
        let e, f, shared, e1, f1 = sharedProjects tree
        let slots = [ e, shared; e, e1; f, shared; f, f1 ]

        let pipelineEF () =
            let counter = CheckCounter()

            let pipeline =
                CheckPipeline(
                    FsHotWatch.Daemon.Daemon.createChecker (),
                    activity = counter,
                    repoRoot = tree.Root,
                    checkRecords = store,
                    checkToolchain = toolchain
                )

            pipeline.RegisterProject(e.ProjectFileName, e)
            pipeline.RegisterProject(f.ProjectFileName, f)
            pipeline, counter

        let checkWith (pipeline: CheckPipeline) (options: FSharpProjectOptions) (file: string) =
            (pipeline.CheckFileWithOptions(AbsFilePath.create file, options)
             |> Async.RunSynchronously)
                .Value

        let seeding, _ = pipelineEF ()

        for options, file in slots do
            checkWith seeding options file |> ignore

        test <@ seeding.PersistCheckRecords() = 4 @>

        let restarted, counter = pipelineEF ()
        let results = [ for options, file in slots -> checkWith restarted options file ]
        test <@ results |> List.forall isReplayed @>
        test <@ counter.Started = 0 @>)

let private sampleOutputs (root: string) : CheckOutputs =
    let bFile = Path.Combine(root, "src", "B.fs")

    { Diagnostics =
        [ { FileName = Path.Combine(root, "src", "A.fs")
            StartLine = 3
            StartColumn = 4
            EndLine = 3
            EndColumn = 9
            ErrorNumber = 1
            Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error
            Subcategory = "typecheck"
            Message = $"The type in %s{bFile} does not match \"int\"" }
          { FileName = "/elsewhere/C.fs"
            StartLine = 1
            StartColumn = 0
            EndLine = 1
            EndColumn = 1
            ErrorNumber = 25
            Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Warning
            Subcategory = "typecheck"
            Message = "Incomplete pattern matches" } ]
      FcsSignature = "fcs"
      UsedSignatures = Some "used"
      ApiSignature = None }

[<Fact>]
let ``outputs name in-repository paths relatively and are read back in the reading checkout`` () =
    let rootA =
        Path.GetFullPath(Path.Combine(FsHotWatch.TestRoots.TestRoot.pathOnlyBase, "fshw-records-a"))

    let rootB =
        Path.GetFullPath(Path.Combine(FsHotWatch.TestRoots.TestRoot.pathOnlyBase, "fshw-records-b"))

    let text = CheckRecords.CheckOutputs.toJson (Some rootA) (sampleOutputs rootA)
    test <@ not (text.Contains rootA) @>
    test <@ CheckRecords.CheckOutputs.tryOfJson (Some rootA) text = Some(sampleOutputs rootA) @>
    test <@ CheckRecords.CheckOutputs.tryOfJson (Some rootB) text = Some(sampleOutputs rootB) @>

    let noRoot = sampleOutputs rootA
    test <@ CheckRecords.CheckOutputs.tryOfJson None (CheckRecords.CheckOutputs.toJson None noRoot) = Some noRoot @>

[<Fact>]
let ``outputs of another schema, or malformed, are a miss`` () =
    let text = CheckRecords.CheckOutputs.toJson None (sampleOutputs "/r")
    test <@ CheckRecords.CheckOutputs.tryOfJson None (text.Replace(CheckRecords.OutputsSchema, "other")) = None @>
    test <@ CheckRecords.CheckOutputs.tryOfJson None "{" = None @>
    test <@ CheckRecords.CheckOutputs.tryOfJson None $"""{{"schema":"%s{CheckRecords.OutputsSchema}"}}""" = None @>
    // A severity FCS does not have is a miss where the record is read, never a throw where a
    // replay is consumed.
    test <@ CheckRecords.CheckOutputs.tryOfJson None (text.Replace("\"Warning\"", "\"Loud\"")) = None @>
    test <@ CheckRecords.CheckOutputs.hasErrors (sampleOutputs "/r") @>

    test
        <@
            not (
                CheckRecords.CheckOutputs.hasErrors
                    { sampleOutputs "/r" with
                        Diagnostics = [] }
            )
        @>

[<Fact>]
let ``a pipeline with no store files and replays nothing`` () =
    withTempDir "check-records-none" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let pipeline, _ = restart tree None toolchain tree.B
        test <@ pipeline.PersistCheckRecords() = 0 @>
        test <@ pipeline.ReplayCheck(AbsFilePath.create tree.A1, tree.A) = None @>
        test <@ List.isEmpty (pipeline.ReplayProject tree.A) @>
        // No store, nothing to summarise: a daemon without check records logs no tally.
        test <@ pipeline.CheckRecordsTally = None @>)

/// What a consumer of `FSharpDiagnostic` reads of each diagnostic.
let private seenBy (diagnostics: FSharp.Compiler.Diagnostics.FSharpDiagnostic[]) =
    [ for d in diagnostics ->
          {| File = d.FileName
             Start = d.StartLine, d.StartColumn
             End = d.EndLine, d.EndColumn
             Number = d.ErrorNumber
             Severity = d.Severity
             Subcategory = d.Subcategory
             Message = d.Message |} ]

[<Fact(Timeout = 240000)>]
let ``a restarted pipeline answers every filed file as Replayed, read by consumers exactly as the live check`` () =
    withTempDir "check-records-pipeline" (fun dir ->
        let tree, store, files, _, _ = seeded dir
        let pipeline, counter = restart tree (Some store) toolchain tree.B

        let replayed =
            [ for file in files -> file, (pipeline.CheckFile(AbsFilePath.create file) |> Async.RunSynchronously).Value ]
            |> Map.ofList

        test <@ counter.Started = 0 @>

        test
            <@
                replayed
                |> Map.forall (fun _ r ->
                    match r.CheckResults with
                    | Replayed _ -> true
                    | _ -> false)
            @>

        // A live check of each, demanded past the store, through a fresh pipeline.
        let live, liveCounter = restart tree (Some store) toolchain tree.B

        for file in files do
            let liveResult =
                (live.CheckFileLive(AbsFilePath.create file, optionsFor tree file)
                 |> Async.RunSynchronously)
                    .Value

            test
                <@
                    match liveResult.CheckResults with
                    | FullCheck _ -> true
                    | _ -> false
                @>

            test <@ liveResult.Source = replayed[file].Source @>

            test
                <@
                    (FileCheckResult.diagnostics replayed[file] |> Option.map seenBy) = (FileCheckResult.diagnostics
                                                                                             liveResult
                                                                                         |> Option.map seenBy)
                @>

            test <@ CheckCache.fcsCheckSignature replayed[file] = CheckCache.fcsCheckSignature liveResult @>

            test
                <@
                    CacheInputs.usedSignaturesHash
                        (Some tree.Root)
                        replayed[file].ProjectOptions
                        replayed[file].CheckResults = CacheInputs.usedSignaturesHash
                        (Some tree.Root)
                        liveResult.ProjectOptions
                        liveResult.CheckResults
                @>

            test
                <@
                    ApiSignature.ofResult (Some tree.Root) replayed[file] = ApiSignature.ofResult
                        (Some tree.Root)
                        liveResult
                @>

        test <@ liveCounter.Started = files.Length @>

        // What a daemon logs as it stops (ADR-059 §17): every answer replayed, then every
        // live check demanded and started.
        test
            <@
                pipeline.CheckRecordsTally = Some
                    "4 check(s) replayed from check records, 0 FCS check(s) started, 0 demanded by a plugin"
            @>

        test
            <@
                live.CheckRecordsTally = Some
                    "0 check(s) replayed from check records, 4 FCS check(s) started, 4 demanded by a plugin"
            @>)

[<Fact(Timeout = 240000)>]
let ``a replayed result refuses, loudly, to stand in for a typed tree`` () =
    withTempDir "check-records-loud" (fun dir ->
        let tree, store, _, _, _ = seeded dir
        let pipeline, _ = restart tree (Some store) toolchain tree.B

        let replayed =
            (pipeline.CheckFile(AbsFilePath.create tree.A1) |> Async.RunSynchronously).Value

        raises<ReplayedResultException> <@ FileCheckResult.requireTypedTree "a test" replayed @>
        raises<ReplayedResultException> <@ ApiSignature.signatureText (Some tree.Root) replayed @>)

/// What a walk keys B's files by in `tree`, with A's output written as an F# build of it
/// in `tree`'s own checkout (AUTOMATION-1478).
let private keysOfB (dir: string) (tree: Tree) (b: FSharpProjectOptions) =
    let store = storeIn dir

    CheckRecords
        .Walk(store, toolchain, Some tree.Root, CheckCache.FileContentHasher().Hash, CheckRecords.readOnly)
        .Project(b)
    |> List.map (fun record -> Path.GetFileName record.File, record.Key)

let private input (label: string) (key: ActionKey.ActionKey) =
    key.Inputs |> List.find (fun (name, _) -> name = label) |> snd

/// Two checkouts of one tree at roots of different lengths, so a path the pickler writes
/// behind a one-byte length in one is behind a two-byte length in the other; A built in each.
let private twoCheckouts (dir: string) =
    let checker = FsHotWatch.Daemon.Daemon.createChecker ()
    let short = treeIn checker (Path.Combine(dir, "c"))
    let long = treeIn checker (Path.Combine(dir, "checkout-" + String('w', 90)))

    for tree in [ short; long ] do
        FakeFSharpAssembly.write tree.ADll (FakeFSharpAssembly.spec "A" tree.Root)

    short, long

[<Fact(Timeout = 240000)>]
let ``two checkouts of one tree key every check record the same, though A's output embeds each checkout's path`` () =
    withTempDir "check-records-checkouts" (fun dir ->
        let short, long = twoCheckouts dir
        // Positive control: the outputs really differ, and each names its own checkout.
        test <@ File.ReadAllBytes short.ADll <> File.ReadAllBytes long.ADll @>

        let shortKeys = keysOfB (Path.Combine(dir, "store-short")) short short.B
        let longKeys = keysOfB (Path.Combine(dir, "store-long")) long long.B
        test <@ shortKeys.Length = 2 @>

        for (file, shortKey), (_, longKey) in List.zip shortKeys longKeys do
            test <@ (file, input "project-outputs" shortKey) = (file, input "project-outputs" longKey) @>
            test <@ shortKey.Value = longKey.Value @>)

[<Fact(Timeout = 240000)>]
let ``a real change to a referenced output still moves its key across checkouts`` () =
    withTempDir "check-records-output-change" (fun dir ->
        let short, long = twoCheckouts dir
        let baseline = keysOfB (Path.Combine(dir, "store-short")) short short.B

        let projectOutputs (keys: (string * ActionKey.ActionKey) list) =
            keys |> List.map (snd >> input "project-outputs")

        let rebuiltLong (change: FakeFSharpAssembly.Spec -> FakeFSharpAssembly.Spec) =
            FakeFSharpAssembly.write long.ADll (change (FakeFSharpAssembly.spec "A" long.Root))
            projectOutputs (keysOfB (Path.Combine(dir, $"store-%d{Guid.NewGuid().GetHashCode()}")) long long.B)

        // Positive control: unchanged, the other checkout keys alike.
        test <@ rebuiltLong id = projectOutputs baseline @>

        // Content: an entity added to the signature data, a method added, a source added.
        test
            <@
                rebuiltLong (fun s ->
                    { s with
                        Entities = s.Entities @ [ "added" ] })
                <> projectOutputs baseline
            @>

        test
            <@
                rebuiltLong (fun s ->
                    { s with
                        Methods = s.Methods @ [ "added" ] })
                <> projectOutputs baseline
            @>

        test
            <@
                rebuiltLong (fun s ->
                    { s with
                        Sources = s.Sources @ [ "src/A/A3.fs" ] })
                <> projectOutputs baseline
            @>

        // A different binary: another assembly's build, or bytes that are no assembly at all.
        test <@ rebuiltLong (fun s -> { s with Name = "Other" }) <> projectOutputs baseline @>
        File.WriteAllText(long.ADll, "not an assembly")

        let garbage =
            projectOutputs (keysOfB (Path.Combine(dir, "store-garbage")) long long.B)

        test <@ garbage <> projectOutputs baseline @>)

[<Fact(Timeout = 240000)>]
let ``a different referenced project moves the key, though its bytes are the same`` () =
    withTempDir "check-records-other-project" (fun dir ->
        let short, _ = twoCheckouts dir
        let baseline = keysOfB (Path.Combine(dir, "store-a")) short short.B
        // The same bytes at another project's output path.
        let otherDll = Path.Combine(short.Root, "Other", "bin", "A.dll")
        Directory.CreateDirectory(Path.GetDirectoryName otherDll) |> ignore
        File.Copy(short.ADll, otherDll)

        let other =
            short.Project
                "B"
                [ short.B1; short.B2 ]
                [ otherDll, short.Project "Other" [ short.A1; short.A2 ] [] [] ]
                []

        let moved = keysOfB (Path.Combine(dir, "store-other")) short other

        for (_, before), (_, after) in List.zip baseline moved do
            test <@ input "project-outputs" before <> input "project-outputs" after @>)

/// A's generated AssemblyInfo, compiled before its sources as the F# SDK does, with the given
/// version attributes.
let private withAssemblyInfo (tree: Tree) (informational: string) (version: string) =
    let info =
        Path.Combine(tree.Root, "A", "obj", "Debug", "net10.0", "A.AssemblyInfo.fs")

    Directory.CreateDirectory(Path.GetDirectoryName info) |> ignore

    File.WriteAllLines(
        info,
        [| "namespace FSharp"
           "open System.Reflection"
           $"[<assembly: AssemblyInformationalVersionAttribute(\"%s{informational}\")>]"
           $"[<assembly: AssemblyVersionAttribute(\"%s{version}\")>]"
           "do ()" |]
    )

    let a =
        { tree.A with
            SourceFiles = Array.append [| info |] tree.A.SourceFiles }

    a,
    { tree.B with
        ReferencedProjects = [| FSharpReferencedProject.FSharpReference(tree.ADll, a) |] }

let private keysOf (dir: string) (tree: Tree) (options: FSharpProjectOptions) =
    CheckRecords
        .Walk(storeIn dir, toolchain, Some tree.Root, CheckCache.FileContentHasher().Hash, CheckRecords.readOnly)
        .Project(options)
    |> List.map (fun record -> Path.GetFileName record.File, record.Key.Value)

[<Fact(Timeout = 240000)>]
let ``a commit id in the generated AssemblyInfo moves no record's key, and a version does`` () =
    // AUTOMATION-1480: on a git checkout SourceLink stamps each commit's id there.
    withTempDir "check-records-commit-id" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))

        let keysAt (informational: string) (version: string) =
            let a, b = withAssemblyInfo tree informational version

            keysOf (Path.Combine(dir, "store")) tree a
            @ keysOf (Path.Combine(dir, "store")) tree b

        let first = keysAt ("1.0.0+" + String('a', 40)) "1.0.0.0"
        // Positive control: A's two files and B's two files are keyed.
        test <@ first.Length = 4 @>
        test <@ keysAt ("1.0.0+" + String('b', 40)) "1.0.0.0" = first @>
        test <@ keysAt ("1.1.0+" + String('a', 40)) "1.0.0.0" <> first @>
        test <@ keysAt ("1.0.0+" + String('a', 40)) "1.1.0.0" <> first @>)

/// B listing A as a project reference whose output it does not compile against, as MSBuild's
/// `ReferenceOutputAssembly="false"` leaves it: in `ReferencedProjects`, with no `-r:`.
let private bNotCompilingAgainstA (tree: Tree) =
    { tree.B with
        OtherOptions = tree.B.OtherOptions |> Array.filter (fun o -> o <> $"-r:%s{tree.ADll}") }

[<Fact(Timeout = 240000)>]
let ``FCS does not type a project against a referenced project it passes no -r: for`` () =
    // The guard for AUTOMATION-1479: a key may leave such a reference out only because no
    // check can read it.
    withTempDir "check-records-unreferenced-fcs" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))

        let errorsIn (b: FSharpProjectOptions) =
            let pipeline, _ = restart tree None toolchain b

            match pipeline.CheckFile(AbsFilePath.create tree.B1) |> Async.RunSynchronously with
            | Some result ->
                CheckRecords.CheckOutputs.ofResult (Some tree.Root) result
                |> Option.map (fun outputs ->
                    outputs.Diagnostics
                    |> List.filter (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
                    |> List.length)
            | None -> None

        // Positive control: with its `-r:`, B1 types against A and is clean.
        test <@ errorsIn tree.B = Some 0 @>
        // Without it, B1 cannot see A1 or A2.
        test <@ errorsIn (bNotCompilingAgainstA tree) |> Option.exists (fun n -> n > 0) @>)

[<Fact(Timeout = 240000)>]
let ``a project reference a project does not compile against moves none of its keys`` () =
    // AUTOMATION-1479: FsHotWatch.Tests lists an xUnit fixture project with
    // ReferenceOutputAssembly="false", whose build is different in every checkout.
    withTempDir "check-records-unreferenced" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let b = bNotCompilingAgainstA tree
        FakeFSharpAssembly.write tree.ADll (FakeFSharpAssembly.spec "A" tree.Root)
        let before = keysOf (Path.Combine(dir, "store")) tree b
        test <@ before.Length = 2 @>
        // A's output and A's sources both change.
        FakeFSharpAssembly.write tree.ADll (FakeFSharpAssembly.spec "A" (tree.Root + "-elsewhere"))
        File.AppendAllLines(tree.A2, [| "let more = 1" |])
        test <@ keysOf (Path.Combine(dir, "store")) tree b = before @>
        // Positive control: compiled against, the same changes move B's keys.
        let compiled = keysOf (Path.Combine(dir, "store")) tree tree.B
        File.AppendAllLines(tree.A2, [| "let evenMore = 2" |])
        test <@ keysOf (Path.Combine(dir, "store")) tree tree.B <> compiled @>)

// AUTOMATION-1520: the check-result cache has nothing on a restart, but a filed record
// answers: the tally counts the replay, and the cache's empty lookup is not a miss.
[<Fact(Timeout = 240000)>]
let ``a restart served from check records tallies replays, with no miss, through a check-result cache`` () =
    withTempDir "check-records-tally" (fun dir ->
        let tree, store, files, _, _ = seeded dir
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let counter = CheckCounter()

        let pipeline =
            CheckPipeline(
                checker,
                cacheBackend =
                    (FsHotWatch.InMemoryCheckCache.InMemoryCheckCache(100) :> FsHotWatch.CheckCache.ICheckCacheBackend),
                activity = counter,
                repoRoot = tree.Root,
                checkRecords = store,
                checkToolchain = toolchain
            )

        pipeline.RegisterProject(tree.A.ProjectFileName, tree.A)
        pipeline.RegisterProject(tree.B.ProjectFileName, tree.B)

        for file in files do
            pipeline.CheckFile(AbsFilePath.create file) |> Async.RunSynchronously |> ignore

        let tally = pipeline.CacheTally

        test <@ counter.Started = 0 @>
        test <@ tally.Replayed = int64 files.Length @>
        test <@ CheckCacheTally.CacheTally.misses tally = 0L @>)

[<Fact(Timeout = 240000)>]
let ``the clean-recompute audit agrees with real FCS records filed by two independent checkers`` () =
    // AUTOMATION-1633's positive control on real checks: a second checker with nothing
    // cached files the same tree into an empty store, and every record it shares with the
    // first agrees, field by field. A comparison that reds here would red every night.
    withTempDir "check-records-audit" (fun dir ->
        let tree, store, files, _, filed = seeded dir
        test <@ filed = 4 @>
        let clean = storeIn (Path.Combine(dir, "clean"))
        let pipeline, counter = restart tree (Some clean) toolchain tree.B
        checkAll tree pipeline files |> ignore
        test <@ pipeline.PersistCheckRecords() = 4 @>
        test <@ counter.Started = 4 @>

        let report =
            RecordAudit.audit
                store.Root
                clean.Root
                { RecordAudit.Options.defaults with
                    Sample = None }

        test <@ List.isEmpty report.Mismatches @>
        test <@ report.Kinds |> List.map (fun k -> k.Shared, k.Audited) = [ 4, 4 ] @>
        test <@ report.Verdict = RecordAudit.Verdict.Agree @>)

// AUTOMATION-1607: a record that missed says WHY — which key component moved since the
// last record filed for the file, or which earlier file it waited behind.

[<Fact(Timeout = 240000)>]
let ``a record miss names the key component that moved, and the files behind it name the file they wait on`` () =
    withTempDir "check-records-why" (fun dir ->
        let tree, store, files, _, _ = seeded dir

        // A define on B moves B's options (and so its upstream chain); A is untouched.
        let defined = tree.BWith [ "--define:EXTRA" ]
        let pipeline, _ = restart tree (Some store) toolchain defined
        checkAll tree pipeline files |> ignore

        test
            <@
                pipeline.RecordMisses = Map
                    [ "B.fsproj", Map [ "key moved: options, upstream", 1L; "behind B1.fs", 1L ] ]
            @>)

[<Fact(Timeout = 240000)>]
let ``a record miss under another checker build names the toolchain`` () =
    withTempDir "check-records-why-toolchain" (fun dir ->
        let tree, store, _, _, _ = seeded dir
        let pipeline, _ = restart tree (Some store) "another-toolchain" tree.B
        checkAll tree pipeline [ tree.A1 ] |> ignore

        test <@ pipeline.RecordMisses = Map [ "A.fsproj", Map [ "key moved: toolchain", 1L ] ] @>)

[<Fact(Timeout = 240000)>]
let ``a file with no earlier record remembered says so, and nothing is explained while every record replays`` () =
    withTempDir "check-records-why-never" (fun dir ->
        let checker = FsHotWatch.Daemon.Daemon.createChecker ()
        let tree = treeIn checker (Path.Combine(dir, "repo"))
        let store = storeIn dir
        let pipeline, _ = restart tree (Some store) toolchain tree.B
        checkAll tree pipeline [ tree.A1 ] |> ignore
        test <@ pipeline.RecordMisses = Map [ "A.fsproj", Map [ "no earlier record remembered", 1L ] ] @>

        let tree, store, files, _, _ = seeded (Path.Combine(dir, "seeded"))
        let replaying, _ = restart tree (Some store) toolchain tree.B
        checkAll tree replaying files |> ignore
        test <@ replaying.RecordMisses = Map.empty @>)

let private keyOf (content: string) =
    ActionKey.create
        CheckRecords.CheckKind
        [ "toolchain", toolchain
          "options", "o"
          "file", "f"
          "content", content
          "upstream", "u"
          "project-outputs", "p" ]

let private unread (file: string) (key: ActionKey.ActionKey) : CheckRecords.FileRecord =
    { File = file
      Key = key
      Outputs = None
      Behind = None }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a miss whose last filed inputs are its own says the store no longer holds the record`` () =
    withTempDir "check-records-why-not-held" (fun dir ->
        let store = storeIn dir
        let root = Some dir
        let project = Path.Combine(dir, "P.fsproj")
        let file = Path.Combine(dir, "A.fs")
        let subject = CheckRecords.LastKeys.subjectOf root project file
        CheckRecords.LastKeys.remember (CheckRecords.LastKeys.at store) subject (keyOf "c1")

        let explain key =
            CheckRecords.explain (CheckRecords.LastKeys.at store) root project (unread file key)
            |> CheckRecords.RecordMiss.describe

        test <@ explain (keyOf "c1") = "filed under these inputs, not held now" @>
        test <@ explain (keyOf "c2") = "key moved: content" @>

        // Without a repository root a file is named as given.
        let behind =
            { unread file (keyOf "c1") with
                Behind = Some "/elsewhere/Z.fs" }

        test
            <@
                CheckRecords.explain (CheckRecords.LastKeys.at store) None project behind = CheckRecords.RecordMiss.Behind
                    "/elsewhere/Z.fs"
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unreadable or foreign side-index entry explains nothing, and a failed write never throws`` () =
    withTempDir "check-records-why-unreadable" (fun dir ->
        let store = storeIn dir
        let subject = "P.fsproj|A.fs"
        let path = CheckRecords.LastKeys.pathOf (CheckRecords.LastKeys.at store) subject
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore

        for text in
            [ "not json"
              """{"subject":"another","inputs":{"content":"c"}}"""
              """{"subject":"P.fsproj|A.fs","inputs":["content"]}""" ] do
            File.WriteAllText(path, text)
            test <@ CheckRecords.LastKeys.tryRead (CheckRecords.LastKeys.at store) subject = None @>

        // The index's directory cannot be made: the write is lost, quietly.
        let blocked = storeIn (Path.Combine(dir, "blocked"))
        Directory.CreateDirectory blocked.Root |> ignore
        File.WriteAllText(Path.Combine(blocked.Root, "last-keys"), "a file where a directory goes")
        CheckRecords.LastKeys.remember (CheckRecords.LastKeys.at blocked) subject (keyOf "c1")
        test <@ CheckRecords.LastKeys.tryRead (CheckRecords.LastKeys.at blocked) subject = None @>)

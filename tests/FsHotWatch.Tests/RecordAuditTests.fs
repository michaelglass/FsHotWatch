/// The clean-recompute audit (ADR-059 §35 Change 1a, AUTOMATION-1633): a stored record that
/// differs from a clean recompute under the same key is a key that missed an input.
///
/// The keys here are the REAL check-record keys (`CheckRecords.Walk`); only the check is a
/// stand-in (its outputs are a function of the file's bytes), because what the audit judges
/// is the key, not FCS. The mandatory control plants a key that leaves an input out.
module FsHotWatch.Tests.RecordAuditTests

open System
open System.IO
open System.Text.Json
open Xunit
open Swensen.Unquote
open FSharp.Compiler.CodeAnalysis
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.Tests.TestHelpers

let private toolchain = "toolchain-under-test"

let private storeAt (root: string) =
    OutcomeStore.Store(
        { Root = root
          Ttl = OutcomeStore.defaultTtl
          MaxBytes = OutcomeStore.defaultMaxBytes
          Log = ignore }
    )

/// One project of `count` files, File1.fs .. FileN.fs, under `root`.
let private project (root: string) (count: int) : FSharpProjectOptions * string list =
    Directory.CreateDirectory root |> ignore

    let files =
        [ for i in 1..count ->
              let path = Path.Combine(root, $"File%d{i}.fs")
              File.WriteAllText(path, $"module File%d{i}\nlet v%d{i} : int = %d{i}\n")
              path ]

    { ProjectFileName = Path.Combine(root, "Audit.fsproj")
      ProjectId = None
      SourceFiles = Array.ofList files
      OtherOptions = [| "--target:library" |]
      ReferencedProjects = [||]
      IsIncompleteTypeCheckEnvironment = false
      UseScriptResolutionRules = false
      LoadTime = DateTime.UnixEpoch
      UnresolvedReferences = None
      OriginalLoadReferences = []
      Stamp = None },
    files

/// The stand-in check: an error for a file whose bytes say `bad`, and an API signature of
/// its first line (so a body edit keeps the next file's key, as the real cutoff does).
let private checkOf (file: string) : CheckOutputs =
    let text = File.ReadAllText file

    { Diagnostics =
        if text.Contains "bad" then
            [ { FileName = file
                StartLine = 2
                StartColumn = 0
                EndLine = 2
                EndColumn = 3
                ErrorNumber = 1
                Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error
                Subcategory = "typecheck"
                Message = "bad" } ]
        else
            []
      FcsSignature = ContentHash.ofText text
      UsedSignatures = None
      ApiSignature = Some(ContentHash.ofText (text.Split('\n')[0])) }

/// What a daemon leaves behind: every file of `options` checked and filed in `store`,
/// keyed by the real check-record walk over `hashFile`.
let private fileAll (store: OutcomeStore.Store) (repoRoot: string) (hashFile: string -> string) options =
    let filer: CheckRecords.Filer =
        fun (projectOptions: FSharpProjectOptions) file key ->
            let outputs = checkOf file

            CheckRecords.file
                store
                (CheckRecords.LastKeys.at store)
                (Some repoRoot)
                toolchain
                projectOptions.ProjectFileName
                file
                key
                outputs
            |> ignore

            Some outputs

    CheckRecords.Walk(store, toolchain, Some repoRoot, hashFile, filer).Project(options)

let private realHash = CheckCache.FileContentHasher().Hash

/// A key that LEAVES OUT AN INPUT: `planted`'s bytes never reach its key.
let private plantedHash (planted: string) =
    fun (path: string) -> if path = planted then "planted-constant" else realHash path

/// Tree v1 filed into the audited store, then one file edited (`bad` fixed) and tree v2
/// recomputed into an empty clean store, both under `hashFor`. Returns both roots and the
/// edited file.
let private auditedThenClean (dir: string) (hashFor: string -> string -> string) =
    let repo = Path.Combine(dir, "repo")
    let options, files = project repo 6
    let edited = files[3]
    File.WriteAllText(edited, "module File4\nlet v4 : int = bad\n")
    let hash = hashFor edited
    let auditedRoot = Path.Combine(dir, "audited")
    fileAll (storeAt auditedRoot) repo hash options |> ignore
    // The edit a later tree makes: the same first line, so only this file's bytes move.
    File.WriteAllText(edited, "module File4\nlet v4 : int = 4\n")
    let cleanRoot = Path.Combine(dir, "clean")
    fileAll (storeAt cleanRoot) repo hash options |> ignore
    auditedRoot, cleanRoot, edited, repo

let private everyKey =
    { RecordAudit.Options.defaults with
        Sample = None }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``CONTROL: a planted key that leaves out a file's bytes is caught as a mismatch on that file`` () =
    withTempDir "audit-planted" (fun dir ->
        let auditedRoot, cleanRoot, edited, repo = auditedThenClean dir plantedHash

        let report = RecordAudit.audit auditedRoot cleanRoot everyKey

        test <@ report.Verdict = RecordAudit.Verdict.Mismatch @>
        test <@ RecordAudit.exitCode report.Verdict = 1 @>

        let subject = CachePathIdentity.keyOf (Some repo) edited
        test <@ report.Mismatches |> List.map _.Subject = [ subject ] @>

        let mismatch = report.Mismatches.Head
        test <@ mismatch.Kind = "check" @>
        test <@ mismatch.IsAnswer @>
        test <@ mismatch.Fields = [ "outcome"; "diagnostics"; "fcsSignature" ] @>
        test <@ mismatch.Stored.Outcome = "fail" && mismatch.Clean.Outcome = "pass" @>

        let check = report.Kinds |> List.exactlyOne
        test <@ check.Shared = 6 && check.Audited = 6 && check.Mismatched = 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``positive control: the real key moves with the edit, so the same history agrees`` () =
    withTempDir "audit-sound" (fun dir ->
        let auditedRoot, cleanRoot, _, _ = auditedThenClean dir (fun _ -> realHash)

        let report = RecordAudit.audit auditedRoot cleanRoot everyKey

        test <@ List.isEmpty report.Mismatches @>
        test <@ report.Verdict = RecordAudit.Verdict.Agree @>
        test <@ RecordAudit.exitCode report.Verdict = 0 @>
        let check = report.Kinds |> List.exactlyOne
        // The edited file's key moved: five of six keys are shared, and they agree.
        test <@ check.CleanKeys = 6 && check.Shared = 5 && check.Audited = 5 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``sampling is seeded: the same seed audits the same keys, a smaller sample a prefix of them`` () =
    withTempDir "audit-seeded" (fun dir ->
        let repo = Path.Combine(dir, "repo")
        let options, _ = project repo 30
        let auditedRoot = Path.Combine(dir, "audited")
        let cleanRoot = Path.Combine(dir, "clean")
        fileAll (storeAt auditedRoot) repo realHash options |> ignore
        fileAll (storeAt cleanRoot) repo realHash options |> ignore

        let keysWith seed sample =
            let report =
                RecordAudit.audit
                    auditedRoot
                    cleanRoot
                    { RecordAudit.Options.defaults with
                        Seed = seed
                        Sample = Some sample }

            report.AuditedKeys |> List.exactlyOne |> snd

        let first = keysWith "night-1" 10
        test <@ first.Length = 10 @>
        test <@ keysWith "night-1" 10 = first @>
        test <@ keysWith "night-1" 4 = List.truncate 4 first @>
        test <@ keysWith "night-2" 10 <> first @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a kind with no key in both stores is vacuous, never agreement`` () =
    withTempDir "audit-vacuous" (fun dir ->
        let repo = Path.Combine(dir, "repo")
        let options, _ = project repo 3
        let cleanRoot = Path.Combine(dir, "clean")
        fileAll (storeAt cleanRoot) repo realHash options |> ignore
        let empty = Path.Combine(dir, "audited")
        Directory.CreateDirectory empty |> ignore

        let report = RecordAudit.audit empty cleanRoot everyKey

        test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>
        test <@ RecordAudit.exitCode report.Verdict = 3 @>

        let otherKind =
            RecordAudit.audit
                cleanRoot
                cleanRoot
                { everyKey with
                    Kinds = [ RecordAudit.RecordKind.OptionsInputs ] }

        test <@ otherKind.Verdict = RecordAudit.Verdict.Vacuous @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a named key is audited on demand, and a key one store lacks is reported, not agreed`` () =
    withTempDir "audit-key" (fun dir ->
        let auditedRoot, cleanRoot, edited, _ = auditedThenClean dir plantedHash

        let plantedKey =
            (RecordAudit.audit auditedRoot cleanRoot everyKey).Mismatches.Head.Key
            |> ActionKey.KeyValue.tryParse
            |> Option.get

        let named =
            RecordAudit.audit auditedRoot cleanRoot { everyKey with Keys = [ plantedKey ] }

        test <@ named.Verdict = RecordAudit.Verdict.Mismatch @>
        test <@ named.Kinds |> List.map _.Audited = [ 1 ] @>
        test <@ named.Sample = None @>
        ignore edited

        let absent = ActionKey.create "check" [ "file", "nowhere" ]

        let missing =
            RecordAudit.audit
                auditedRoot
                cleanRoot
                { everyKey with
                    Keys = [ absent.Value ] }

        test <@ missing.Unmatched = [ absent.Value.Text ] @>
        test <@ missing.Verdict = RecordAudit.Verdict.Vacuous @>)

let private recordAt (key: ActionKey.ActionKey) (outcome: OutcomeStore.Outcome) (at: DateTimeOffset) =
    OutcomeStore.Record.ofAction key "subject" outcome "binary" "/worktree" at

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an older stored record that differs is a mismatch too, flagged as history`` () =
    withTempDir "audit-history" (fun dir ->
        let key = ActionKey.create "check" [ "file", "a" ]
        let audited = storeAt (Path.Combine(dir, "audited"))
        let clean = storeAt (Path.Combine(dir, "clean"))
        let t0 = DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero)

        let outputs (signature: string) =
            Some $"""{{"schema":"fshw-check-outputs-v1","diagnostics":[],"fcsSignature":"%s{signature}"}}"""

        audited.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass t0, outputs "old")
        |> ignore

        audited.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass (t0.AddMinutes 1.0), outputs "new")
        |> ignore

        clean.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass t0, outputs "new")
        |> ignore

        let report = RecordAudit.audit audited.Root clean.Root everyKey

        test <@ report.Kinds |> List.map _.Records = [ 2 ] @>
        test <@ report.Mismatches |> List.map (fun m -> m.IsAnswer, m.Fields) = [ false, [ "fcsSignature" ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a kind without a comparison of its own is compared by outcome and outputs digest`` () =
    withTempDir "audit-generic" (fun dir ->
        let key = ActionKey.create "format" [ "file", "a" ]
        let audited = storeAt (Path.Combine(dir, "audited"))
        let clean = storeAt (Path.Combine(dir, "clean"))
        let t0 = DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero)

        audited.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass t0, Some """{"x":1}""")
        |> ignore

        clean.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Fail t0, Some """{"x":2}""")
        |> ignore

        let report =
            RecordAudit.audit
                audited.Root
                clean.Root
                { everyKey with
                    Kinds = [ RecordAudit.RecordKind.Format ] }

        test <@ report.Mismatches |> List.map _.Fields = [ [ "outcome"; "outputs" ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the audit reads the audited store without quarantining what it cannot read`` () =
    withTempDir "audit-readonly" (fun dir ->
        let key = ActionKey.create "check" [ "file", "a" ]
        let audited = storeAt (Path.Combine(dir, "audited"))
        let keyDir = audited.DirectoryOf key
        Directory.CreateDirectory keyDir |> ignore
        let torn = Path.Combine(keyDir, "torn.json")
        File.WriteAllText(torn, "{ not a record")

        let records, unreadable = OutcomeStore.readKeyAt audited.Root key.Value

        test <@ List.isEmpty records && unreadable = 1 @>
        test <@ File.Exists torn @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a store is never audited against itself`` () =
    withTempDir "audit-self" (fun dir ->
        test <@ RecordAudit.validateStores dir (dir + "/") |> Result.isError @>
        test <@ RecordAudit.validateStores dir (Path.Combine(dir, "absent")) |> Result.isError @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the JSON report carries the verdict, the exit code, the seed and every mismatch`` () =
    withTempDir "audit-json" (fun dir ->
        let auditedRoot, cleanRoot, _, _ = auditedThenClean dir plantedHash

        let report = RecordAudit.audit auditedRoot cleanRoot { everyKey with Seed = "s1" }

        use doc = JsonDocument.Parse(RecordAudit.toJson report)
        let root = doc.RootElement
        let schema = root.GetProperty("schema").GetString()
        let verdict = root.GetProperty("verdict").GetString()
        let exit = root.GetProperty("exitCode").GetInt32()
        let seed = root.GetProperty("seed").GetString()
        let mismatches = root.GetProperty("mismatches").GetArrayLength()
        let audited = root.GetProperty("auditedKeys").GetProperty("check").GetArrayLength()
        test <@ schema = RecordAudit.ReportSchema @>
        test <@ verdict = "mismatch" && exit = 1 && seed = "s1" @>
        test <@ mismatches = 1 && audited = 6 @>

        let lines = RecordAudit.render report
        test <@ lines |> List.exists (fun l -> l.Contains "MISMATCH check") @>
        test <@ (List.last lines).StartsWith "audit: MISMATCH" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``keys with a preferred input label are audited first`` () =
    withTempDir "audit-prefer" (fun dir ->
        let audited = storeAt (Path.Combine(dir, "audited"))
        let clean = storeAt (Path.Combine(dir, "clean"))
        let t0 = DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero)

        let keys =
            [ for i in 1..20 ->
                  if i % 5 = 0 then
                      ActionKey.create "check" [ "file", string i; "position", "p" ]
                  else
                      ActionKey.create "check" [ "file", string i ] ]

        for key in keys do
            for store in [ audited; clean ] do
                store.Record(recordAt key OutcomeStore.Outcome.Pass t0) |> ignore

        let report =
            RecordAudit.audit
                audited.Root
                clean.Root
                { RecordAudit.Options.defaults with
                    Sample = Some 4
                    PreferInput = Some "position" }

        let preferred =
            keys
            |> List.filter (fun k -> k.Inputs |> List.exists (fun (l, _) -> l = "position"))
            |> List.map _.Value.Text
            |> Set.ofList

        test <@ report.AuditedKeys |> List.exactlyOne |> snd |> Set.ofList = preferred @>)

let private checkOutputs (used: string) (api: string) =
    Some
        $"""{{"schema":"fshw-check-outputs-v1","diagnostics":[],"fcsSignature":"f","usedSignatures":"%s{used}","apiSignature":"%s{api}"}}"""

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a check record names each signature that moved, and outputs it cannot read`` () =
    withTempDir "audit-fields" (fun dir ->
        let audited = storeAt (Path.Combine(dir, "audited"))
        let clean = storeAt (Path.Combine(dir, "clean"))
        let t0 = DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero)

        let file (name: string) (stored: string option) (recomputed: string option) =
            let key = ActionKey.create "check" [ "file", name ]

            audited.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass t0, stored)
            |> ignore

            clean.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass t0, recomputed)
            |> ignore

            key.Value.Text

        let used = file "used" (checkOutputs "u1" "a") (checkOutputs "u2" "a")
        let api = file "api" (checkOutputs "u" "a1") (checkOutputs "u" "a2")

        let unreadable =
            file "unreadable" (Some """{"schema":"other"}""") (checkOutputs "u" "a")

        let report = RecordAudit.audit audited.Root clean.Root everyKey

        let fieldsOf key =
            report.Mismatches |> List.filter (fun m -> m.Key = key) |> List.collect _.Fields

        test <@ fieldsOf used = [ "usedSignatures" ] @>
        test <@ fieldsOf api = [ "apiSignature" ] @>
        test <@ fieldsOf unreadable = [ "outputs-unreadable" ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``named keys that agree, beside one that is missing, are still not agreement`` () =
    withTempDir "audit-partial-keys" (fun dir ->
        let auditedRoot, cleanRoot, _, _ = auditedThenClean dir (fun _ -> realHash)

        let shared =
            (RecordAudit.audit auditedRoot cleanRoot everyKey).AuditedKeys
            |> List.exactlyOne
            |> snd
            |> List.head

        let request =
            { RecordAudit.Request.empty with
                Clean = Some cleanRoot
                Store = Some auditedRoot
                Keys = [ shared; (ActionKey.create "check" [ "file", "gone" ]).Value.Text ] }

        let setup = RecordAudit.resolve dir request |> Result.toOption |> Option.get
        test <@ setup.Options.Keys.Length = 2 @>

        let report = RecordAudit.execute setup |> Result.toOption |> Option.get

        test <@ List.isEmpty report.Mismatches && report.Kinds |> List.map _.Audited = [ 1 ] @>
        test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>

        let lines = RecordAudit.render report
        test <@ lines |> List.exists (fun l -> l.StartsWith "  not in both stores: ") @>
        test <@ (List.last lines).StartsWith "audit: VACUOUS" @>
        test <@ (RecordAudit.toJson report).Contains "\"verdict\": \"vacuous\"" @>)

// AUTOMATION-1684: a kind that compared nothing is a finding of its own, in the text and the
// JSON, not only the exit code. Its line used to read like a clean kind's ("mismatched 0").
[<Fact(Timeout = 10000)>]
let ``a kind that compared nothing is marked vacuous in the text and the JSON, beside a kind that compared`` () =
    let tally kind cleanKeys shared audited : RecordAudit.KindTally =
        { Kind = kind
          CleanKeys = cleanKeys
          Shared = shared
          Audited = audited
          Records = audited
          Mismatched = 0 }

    let report: RecordAudit.Report =
        { Seed = "s"
          Sample = Some 0
          AuditedStore = "/a"
          CleanStore = "/c"
          Kinds =
            [ tally "check" 5 5 5
              tally "options" 1 0 0
              tally "options-inputs" 0 0 0
              tally "analyze" 2 2 0 ]
          NotAudited = []
          Mismatches = []
          AuditedKeys = []
          Unmatched = []
          UnreadableClean = 0
          UnreadableAudited = 0
          Agreement = RecordAudit.LookupAgreement.NotAsked
          Quarantine = { Noted = []; Unnoted = 0 } }

    test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>
    test <@ RecordAudit.exitCode report.Verdict = 3 @>

    let lines = RecordAudit.render report

    let lineOf (kind: string) =
        lines |> List.find (fun l -> l.StartsWith $"  %-20s{kind} ")

    test <@ not ((lineOf "check").Contains "VACUOUS") @>
    test <@ (lineOf "options").Contains "VACUOUS: clean keys 1, shared 0, nothing compared" @>
    test <@ (lineOf "options-inputs").Contains "VACUOUS: clean keys 0, shared 0, nothing compared" @>

    let json = JsonDocument.Parse(RecordAudit.toJson report).RootElement

    let kinds =
        json.GetProperty("kinds").EnumerateArray()
        |> Seq.map (fun k -> k.GetProperty("kind").GetString(), k.GetProperty("vacuous").GetBoolean())
        |> List.ofSeq

    let vacuousKinds =
        json.GetProperty("vacuousKinds").EnumerateArray()
        |> Seq.map (fun k -> k.GetString())
        |> List.ofSeq

    let reasons =
        json.GetProperty("kinds").EnumerateArray()
        |> Seq.filter (fun k -> k.GetProperty("vacuous").GetBoolean())
        |> Seq.map (fun k -> k.GetProperty("vacuousReason").GetString())
        |> List.ofSeq

    test <@ kinds = [ "check", false; "options", true; "options-inputs", true; "analyze", true ] @>
    test <@ vacuousKinds = [ "options"; "options-inputs"; "analyze" ] @>

    test
        <@
            reasons = [ "the audited store holds none of its clean keys"
                        "the clean store holds no key of this kind"
                        "no shared key holds a readable record" ]
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a report with no kind at all is vacuous`` () =
    let report: RecordAudit.Report =
        { Seed = "s"
          Sample = None
          AuditedStore = "/a"
          CleanStore = "/c"
          Kinds = []
          NotAudited = []
          Mismatches = []
          AuditedKeys = []
          Unmatched = []
          UnreadableClean = 0
          UnreadableAudited = 0
          Agreement = RecordAudit.LookupAgreement.NotAsked
          Quarantine = { Noted = []; Unnoted = 0 } }

    test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>
    test <@ (List.last (RecordAudit.render report)).StartsWith "audit: VACUOUS" @>

    let positive =
        RecordAudit.resolve
            "/repo"
            { RecordAudit.Request.empty with
                Clean = Some "/c"
                Sample = Some 5 }

    test <@ positive |> Result.map _.Options.Sample = Ok(Some 5) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``runRequest prints the JSON report or the human one, writes the report, and names the unreadable`` () =
    withTempDir "audit-run" (fun dir ->
        let auditedRoot, cleanRoot, _, _ = auditedThenClean dir (fun _ -> realHash)
        // A torn file in the clean store: counted, never read as a record.
        let torn = Path.Combine(cleanRoot, "records", "00", "00" + String('0', 62))
        Directory.CreateDirectory torn |> ignore
        File.WriteAllText(Path.Combine(torn, "torn.json"), "{")

        let request =
            { RecordAudit.Request.empty with
                Clean = Some cleanRoot
                Store = Some auditedRoot
                Sample = Some 0 }

        let printed = Collections.Generic.List<string>()
        let out = Path.Combine(dir, "reports", "audit.json")

        let json = RecordAudit.runRequest dir request true (Some out) printed.Add ignore

        test <@ json = 0 @>
        test <@ printed.Count = 1 && printed[0].Contains "\"verdict\": \"agree\"" @>
        test <@ File.Exists out @>

        printed.Clear()
        let human = RecordAudit.runRequest dir request false None printed.Add ignore
        test <@ human = 0 @>

        test
            <@
                printed
                |> Seq.exists (fun l -> l.Contains "unreadable files: clean 1, audited 0")
            @>

        test <@ (Seq.last printed).StartsWith "audit: AGREE" @>
        test <@ printed |> Seq.exists (fun l -> l.Contains "sample every shared key") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a history mismatch is rendered as history`` () =
    withTempDir "audit-history-render" (fun dir ->
        let key = ActionKey.create "check" [ "file", "a" ]
        let audited = storeAt (Path.Combine(dir, "audited"))
        let clean = storeAt (Path.Combine(dir, "clean"))
        let t0 = DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero)

        audited.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass t0, checkOutputs "u" "old")
        |> ignore

        audited.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass (t0.AddMinutes 1.0), checkOutputs "u" "new")
        |> ignore

        clean.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass t0, checkOutputs "u" "new")
        |> ignore

        let lines = RecordAudit.render (RecordAudit.audit audited.Root clean.Root everyKey)
        test <@ lines |> List.exists (fun l -> l.Contains "(history): apiSignature") @>)

// --- per-kind comparators (AUTOMATION-1633, second slice) ---

/// One key filed in both stores: `stored` by checkout `storedAt`, `clean` by `cleanAt`.
let private pair
    (dir: string)
    (kind: RecordAudit.RecordKind)
    (stored: OutcomeStore.Record -> OutcomeStore.Record)
    (storedOutputs: string option)
    (clean: OutcomeStore.Record -> OutcomeStore.Record)
    (cleanOutputs: string option)
    =
    let key = ActionKey.create (RecordAudit.RecordKind.name kind) [ "file", "a" ]
    let audited = storeAt (Path.Combine(dir, "audited"))
    let cleanStore = storeAt (Path.Combine(dir, "clean"))
    let t0 = DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero)
    let base' = recordAt key OutcomeStore.Outcome.Pass t0
    audited.RecordWithOutputs(stored base', storedOutputs) |> ignore
    cleanStore.RecordWithOutputs(clean base', cleanOutputs) |> ignore

    RecordAudit.audit audited.Root cleanStore.Root { everyKey with Kinds = [ kind ] }
    |> fun report -> report.Mismatches |> List.collect _.Fields, report.Verdict

let private inCheckout (worktree: string) (record: OutcomeStore.Record) =
    { record with
        Producer =
            { record.Producer with
                Worktree = worktree } }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``CONTROL testprune-analysis: a path-only difference agrees, a planted real one does not`` () =
    let analysis (path: string) =
        Some $"""{{"schema":"fshw-testprune-analysis-v1","symbols":[["%s{path}",26]]}}"""

    withTempDir "audit-tp-path" (fun dir ->
        let fields, verdict =
            pair
                dir
                RecordAudit.RecordKind.TestPruneAnalysis
                (inCheckout "/w/a")
                (analysis "/w/a/tests/T.fs")
                (inCheckout "/w/b")
                (analysis "/w/b/tests/T.fs")

        test <@ List.isEmpty fields && verdict = RecordAudit.Verdict.Agree @>)

    withTempDir "audit-tp-real" (fun dir ->
        let fields, _ =
            pair
                dir
                RecordAudit.RecordKind.TestPruneAnalysis
                (inCheckout "/w/a")
                (analysis "/w/a/tests/T.fs")
                (inCheckout "/w/b")
                (analysis "/w/b/tests/U.fs")

        test <@ fields = [ "outputs" ] @>)

    // The shape test-prune files: the path inside a string that holds JSON, so the store
    // escapes its quotes (\u0022) and only the decoded string shows the path's boundary.
    let span (path: string) =
        Some $"""{{"schema":"fshw-testprune-analysis-v1","spans":["[\"%s{path}\",26]"]}}"""

    withTempDir "audit-tp-escaped" (fun dir ->
        let fields, verdict =
            pair
                dir
                RecordAudit.RecordKind.TestPruneAnalysis
                (inCheckout "/w/a")
                (span "/w/a/T.fs")
                (inCheckout "/w/b")
                (span "/w/b/T.fs")

        test <@ List.isEmpty fields && verdict = RecordAudit.Verdict.Agree @>)

    // A sibling of the root is a different file, not the root: never a token.
    withTempDir "audit-tp-sibling" (fun dir ->
        let fields, _ =
            pair
                dir
                RecordAudit.RecordKind.TestPruneAnalysis
                (inCheckout "/w/a")
                (analysis "/w/a-old/T.fs")
                (inCheckout "/w/b")
                (analysis "/w/b-old/T.fs")

        test <@ fields = [ "outputs" ] @>)

let private optionsInputs (root: string) (reads: string list) (envNames: string list) =
    let strings (xs: string list) =
        xs |> List.map (sprintf "\"%s\"") |> String.concat ","

    Some
        $"""{{"schema":"s","optionsKey":"k","reads":[%s{strings reads}],"probes":[],"listings":[{{"directory":"%s{root}/src","kind":"files"}}],"envNames":[%s{strings envNames}]}}"""

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``CONTROL options-inputs: its sets in another order, case or checkout agree; a missing read does not`` () =
    withTempDir "audit-oi-order" (fun dir ->
        let fields, verdict =
            pair
                dir
                RecordAudit.RecordKind.OptionsInputs
                (inCheckout "/w/a")
                (optionsInputs "/w/a" [ "/w/a/x.fsproj"; "/w/a/Directory.Build.props" ] [ "NoWarn"; "Configuration" ])
                (inCheckout "/w/b")
                (optionsInputs "/w/b" [ "/w/b/Directory.Build.props"; "/w/b/x.fsproj" ] [ "configuration"; "NoWarn" ])

        test <@ List.isEmpty fields && verdict = RecordAudit.Verdict.Agree @>)

    withTempDir "audit-oi-real" (fun dir ->
        let fields, _ =
            pair
                dir
                RecordAudit.RecordKind.OptionsInputs
                (inCheckout "/w/a")
                (optionsInputs "/w/a" [ "/w/a/x.fsproj"; "/w/a/Directory.Build.props" ] [ "NoWarn" ])
                (inCheckout "/w/b")
                (optionsInputs "/w/b" [ "/w/b/x.fsproj" ] [ "NoWarn" ])

        test <@ fields = [ "reads" ] @>)

    withTempDir "audit-oi-unreadable" (fun dir ->
        let fields, _ =
            pair dir RecordAudit.RecordKind.OptionsInputs id (Some "[1]") id (optionsInputs "/w/b" [] [])

        test <@ fields = [ "outputs-unreadable" ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``CONTROL test: a duration differs and agrees; the counts differ and do not`` () =
    let counts passed : OutcomeStore.Counts option =
        Some
            { Total = 10
              Passed = passed
              Failed = 10 - passed
              Skipped = 0 }

    let run passed (ms: int64) (record: OutcomeStore.Record) =
        { record with
            Counts = counts passed
            DurationMs = Some ms }

    withTempDir "audit-test-duration" (fun dir ->
        let fields, verdict =
            pair dir RecordAudit.RecordKind.Test (run 10 100L) None (run 10 900L) None

        test <@ List.isEmpty fields && verdict = RecordAudit.Verdict.Agree @>)

    withTempDir "audit-test-counts" (fun dir ->
        let fields, _ =
            pair dir RecordAudit.RecordKind.Test (run 10 100L) None (run 9 100L) None

        test <@ fields = [ "counts" ] @>)

// --- index kinds (AUTOMATION-1841) ---

/// What an evaluation read, as an options index record names it.
let private indexOf (reads: string list) =
    let strings = reads |> List.map (sprintf "\"%s\"") |> String.concat ","
    $"""{{"schema":"s","optionsKey":"k","reads":[%s{strings}],"probes":[],"listings":[],"envNames":[]}}"""

let private olderTree = indexOf [ "/w/a/x.fsproj" ]

let private newerTree = indexOf [ "/w/a/x.fsproj"; "/w/a/Directory.Build.props" ]

/// One key of the index kind `kind`: `history` filed in the audited store oldest first, a minute
/// apart, and `clean` in the clean store a day later. Returns both stores.
let private indexHistory (dir: string) (kind: RecordAudit.RecordKind) (history: string list) (clean: string) =
    let key =
        ActionKey.create (RecordAudit.RecordKind.name kind) [ "root", "/w/a"; "projects", "p" ]

    let audited = storeAt (Path.Combine(dir, "audited"))
    let cleanStore = storeAt (Path.Combine(dir, "clean"))
    let t0 = DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero)

    history
    |> List.iteri (fun i outputs ->
        audited.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass (t0.AddMinutes(float i)), Some outputs)
        |> ignore)

    cleanStore.RecordWithOutputs(recordAt key OutcomeStore.Outcome.Pass (t0.AddDays 1.0), Some clean)
    |> ignore

    audited, cleanStore

let private indexKinds =
    [ RecordAudit.RecordKind.OptionsInputs
      RecordAudit.RecordKind.OptionsPortableInputs ]

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an index kind's older record describing an older tree never counts as a mismatch`` () =
    for kind in indexKinds do
        withTempDir "audit-index-history" (fun dir ->
            let audited, clean = indexHistory dir kind [ olderTree; newerTree ] newerTree

            let report =
                RecordAudit.audit audited.Root clean.Root { everyKey with Kinds = [ kind ] }

            test <@ List.isEmpty report.Mismatches @>
            test <@ report.Verdict = RecordAudit.Verdict.Agree @>
            // Only the answer is judged: the superseded record is not compared at all.
            test <@ report.Kinds |> List.map (fun k -> k.Audited, k.Records) = [ 1, 1 ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a difference in an index kind's newest record always counts, and only it is reported`` () =
    for kind in indexKinds do
        // An older record that agrees does not excuse the newest.
        withTempDir "audit-index-newest" (fun dir ->
            let audited, clean = indexHistory dir kind [ newerTree; olderTree ] newerTree

            let report =
                RecordAudit.audit audited.Root clean.Root { everyKey with Kinds = [ kind ] }

            test <@ report.Verdict = RecordAudit.Verdict.Mismatch @>
            test <@ report.Mismatches |> List.map _.IsAnswer = [ true ] @>)

        // Every record differs: one mismatch, the answer's; the history is not judged.
        withTempDir "audit-index-all-differ" (fun dir ->
            let audited, clean =
                indexHistory dir kind [ olderTree; indexOf [ "/w/a/y.fsproj" ] ] newerTree

            let report =
                RecordAudit.audit audited.Root clean.Root { everyKey with Kinds = [ kind ] }

            test <@ report.Mismatches |> List.map _.IsAnswer = [ true ] @>)

    withTempDir "audit-index-fields" (fun dir ->
        let audited, clean =
            indexHistory dir RecordAudit.RecordKind.OptionsInputs [ newerTree; olderTree ] newerTree

        let report =
            RecordAudit.audit
                audited.Root
                clean.Root
                { everyKey with
                    Kinds = [ RecordAudit.RecordKind.OptionsInputs ] }

        test <@ report.Mismatches |> List.map _.Fields = [ [ "reads" ] ] @>)

/// The nightly's shape: an `options` record only the clean store holds (its key names an
/// absolute root no other store shares), beside options-inputs records under one request key.
let private optionsBesideIndex (dir: string) (history: string list) =
    let audited, clean =
        indexHistory dir RecordAudit.RecordKind.OptionsInputs history newerTree

    let options = ActionKey.create "options" [ "request", "r"; "file", "x" ]

    clean.RecordWithOutputs(
        recordAt options OutcomeStore.Outcome.Pass (DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero)),
        Some "{}"
    )
    |> ignore

    RecordAudit.audit
        audited.Root
        clean.Root
        { everyKey with
            Kinds = [ RecordAudit.RecordKind.Options; RecordAudit.RecordKind.OptionsInputs ] }

let private vacuousKindsOf (report: RecordAudit.Report) =
    JsonDocument.Parse(RecordAudit.toJson report).RootElement.GetProperty("vacuousKinds").EnumerateArray()
    |> Seq.map (fun k -> k.GetString())
    |> List.ofSeq

let private recordsLine (report: RecordAudit.Report) =
    RecordAudit.render report |> List.find (fun l -> l.StartsWith "records: ")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``options vacuous is its own finding, never hidden in or mistaken for a mismatch`` () =
    // Older options-inputs records describe older trees: the night is options-vacuous, not a mismatch.
    withTempDir "audit-options-vacuous" (fun dir ->
        let report = optionsBesideIndex dir [ olderTree; newerTree ]

        test <@ List.isEmpty report.Mismatches @>
        test <@ report.RecordsVerdict = RecordAudit.Verdict.Vacuous @>
        test <@ RecordAudit.exitCode report.Verdict = 3 @>
        test <@ vacuousKindsOf report = [ "options" ] @>

        test
            <@
                report.Kinds |> List.map (fun k -> k.Kind, RecordAudit.KindTally.finding k) = [ "options",
                                                                                                RecordAudit.KindFinding.Vacuous
                                                                                                    "the audited store holds none of its clean keys"
                                                                                                "options-inputs",
                                                                                                RecordAudit.KindFinding.Compared ]
            @>

        test <@ (recordsLine report).StartsWith "records: VACUOUS" @>)

    // A newest record that differs is a mismatch, and the vacuous kind is still named beside it.
    withTempDir "audit-options-vacuous-and-mismatch" (fun dir ->
        let report = optionsBesideIndex dir [ newerTree; olderTree ]

        test <@ report.RecordsVerdict = RecordAudit.Verdict.Mismatch @>
        test <@ report.Mismatches |> List.map _.Kind = [ "options-inputs" ] @>
        test <@ vacuousKindsOf report = [ "options" ] @>
        let line = recordsLine report
        test <@ line.StartsWith "records: MISMATCH" @>

        test <@ line.Contains "; also VACUOUS: options (the audited store holds none of its clean keys)" @>)

// The only kinds keyed by the request rather than by content are the two options indexes; every
// content-keyed kind keeps judging its whole history (the history test above, for check).
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``only the options index kinds judge their answer alone; every content-keyed kind judges every record`` () =
    let answerOnly =
        RecordAudit.RecordKind.all
        |> List.filter (fun k -> (RecordAudit.AuditKind.find k).Judged = RecordAudit.Judged.AnswerOnly)

    test <@ answerOnly = indexKinds @>

    test
        <@
            (RecordAudit.AuditKind.ofStoredName "a-kind-this-build-does-not-know").Judged = RecordAudit.Judged.EveryRecord
        @>

/// A test-evidence entry as `TestEvidenceStore` files it, under `root`.
let private fileEvidence
    (root: string)
    (key: string)
    (worktree: string)
    (runId: string)
    (passed: int)
    (tests: (string * string) list)
    =
    let ctrfTests =
        tests
        |> List.map (fun (name, status) ->
            $"""{{"name":"%s{name}","status":"%s{status}","duration":%d{name.Length * 7},"start":1,"stop":2}}""")
        |> String.concat ","

    let entry: TestEvidenceStore.Entry =
        { Key = key
          Project = "tests/T/T.fsproj"
          KeyInputs = [ "toolchain", "sha256:t" ]
          Producer =
            { Worktree = worktree
              RunId = runId
              TreeHash = "sha256:" + runId
              ProducerHash = "p"
              EarnedAt = DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero) }
          Summary =
            { Tests = tests.Length
              Passed = passed
              Failed = 0
              Skipped = tests.Length - passed
              DurationMs = int64 (runId.Length * 1000) }
          Report =
            $"""{{"reportFormat":"CTRF","reportId":"%s{runId}","timestamp":"%s{runId}","results":{{"tests":[%s{ctrfTests}]}}}}"""
          Coverage =
            Some
                { Path = $".fshw/test-runs/%s{runId}/T.coverage.cobertura.xml"
                  Content = TestEvidenceStore.PackedReport.ofReader worktree (new StringReader(runId)) } }

    let path = Path.Combine(root, key.Substring(0, 2), key + ".json")
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, TestEvidenceStore.envelope entry)

let private evidenceAudit (dir: string) (fileBoth: string -> string -> unit) =
    let auditedEvidence = Path.Combine(dir, "audited-evidence")
    let cleanEvidence = Path.Combine(dir, "clean-evidence")
    fileBoth auditedEvidence cleanEvidence

    RecordAudit.auditStores
        { Audited = Path.Combine(dir, "audited")
          Clean = Path.Combine(dir, "clean")
          AuditedEvidence = RecordAudit.EvidenceStore.At auditedEvidence
          CleanEvidence = RecordAudit.EvidenceStore.At cleanEvidence }
        { everyKey with
            Kinds = [ RecordAudit.RecordKind.TestEvidence ] }

let private evidenceKey = String('e', 64)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``CONTROL test-evidence: another run's producer, durations, report id and coverage agree; a test's status does not``
    ()
    =
    let tests = [ "A.one", "passed"; "A.two", "passed" ]

    withTempDir "audit-ev-run" (fun dir ->
        let report =
            evidenceAudit dir (fun audited clean ->
                fileEvidence audited evidenceKey "/w/a" "run-1" 2 tests
                fileEvidence clean evidenceKey "/w/b" "run-22" 2 (List.rev tests))

        test <@ report.Kinds |> List.map (fun k -> k.Shared, k.Audited) = [ 1, 1 ] @>
        test <@ report.Verdict = RecordAudit.Verdict.Agree @>)

    withTempDir "audit-ev-status" (fun dir ->
        let report =
            evidenceAudit dir (fun audited clean ->
                fileEvidence audited evidenceKey "/w/a" "run-1" 2 tests
                fileEvidence clean evidenceKey "/w/b" "run-2" 1 [ "A.one", "passed"; "A.two", "skipped" ])

        test <@ report.Mismatches |> List.collect _.Fields = [ "counts"; "tests" ] @>
        test <@ report.Verdict = RecordAudit.Verdict.Mismatch @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``test evidence with no evidence store is NOT AUDITED, not vacuous, and its unreadable files are counted`` () =
    withTempDir "audit-ev-none" (fun dir ->
        let report =
            RecordAudit.audit
                (Path.Combine(dir, "a"))
                (Path.Combine(dir, "c"))
                { everyKey with
                    Kinds = [ RecordAudit.RecordKind.TestEvidence ] }

        test <@ List.isEmpty report.Kinds @>
        test <@ report.NotAudited |> List.map _.Name = [ "test-evidence" ] @>
        test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>)

    withTempDir "audit-ev-torn" (fun dir ->
        let report =
            evidenceAudit dir (fun audited clean ->
                fileEvidence clean evidenceKey "/w/b" "run-2" 1 [ "A.one", "passed" ]
                let torn = Path.Combine(audited, "ee", evidenceKey + ".json")
                Directory.CreateDirectory(Path.GetDirectoryName torn) |> ignore
                File.WriteAllText(torn, "{")
                let cleanTorn = Path.Combine(clean, "ff", String('f', 64) + ".json")
                Directory.CreateDirectory(Path.GetDirectoryName cleanTorn) |> ignore
                File.WriteAllText(cleanTorn, "{")
                // The project index is not an entry.
                Directory.CreateDirectory(Path.Combine(clean, "projects")) |> ignore)

        test <@ report.UnreadableClean = 1 && report.UnreadableAudited = 1 @>
        test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a report with an unreadable CTRF report names it`` () =
    withTempDir "audit-ev-report" (fun dir ->
        let report =
            evidenceAudit dir (fun audited clean ->
                fileEvidence audited evidenceKey "/w/a" "run-1" 1 [ "A.one", "passed" ]
                fileEvidence clean evidenceKey "/w/b" "run-2" 1 [ "A.one", "passed" ]
                // Rewrite the clean entry's report as text no CTRF reader can parse.
                let path = Path.Combine(clean, "ee", evidenceKey + ".json")

                match TestEvidenceStore.decode (File.ReadAllText path) with
                | TestEvidenceStore.Decoded.Entry entry ->
                    File.WriteAllText(path, TestEvidenceStore.envelope { entry with Report = "{}" })
                | _ -> failwith "the entry did not read back")

        test <@ report.Mismatches |> List.collect _.Fields = [ "report-unreadable" ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a clean home names its evidence store, the box-wide store brings its own, and --kind all is every kind`` () =
    let resolved (request: RecordAudit.Request) =
        RecordAudit.resolve "/repo" request |> Result.toOption |> Option.get

    let fromHome =
        resolved
            { RecordAudit.Request.empty with
                CleanHome = Some "/h"
                Kinds = [ "all" ] }

    test <@ fromHome.CleanEvidence = RecordAudit.EvidenceStore.At(RecordAudit.evidenceUnderCacheHome "/h" "/repo") @>
    test <@ fromHome.AuditedEvidence = RecordAudit.EvidenceStore.At(TestEvidenceStore.directoryFor "/repo") @>
    test <@ fromHome.Options.Kinds = RecordAudit.AuditKind.all @>

    // AUTOMATION-1767: a store a cache home files brings the evidence store beside it, on
    // either side; any other directory names none, and says what to pass instead.
    let homed =
        resolved
            { RecordAudit.Request.empty with
                Clean = Some(RecordAudit.storeUnderCacheHome "/c" "/repo")
                Store = Some(RecordAudit.storeUnderCacheHome "/s" "/repo") }

    test <@ homed.CleanEvidence = RecordAudit.EvidenceStore.At(RecordAudit.evidenceUnderCacheHome "/c" "/repo") @>
    test <@ homed.AuditedEvidence = RecordAudit.EvidenceStore.At(RecordAudit.evidenceUnderCacheHome "/s" "/repo") @>

    let named =
        resolved
            { RecordAudit.Request.empty with
                Clean = Some "/c"
                Store = Some "/s" }

    let why =
        function
        | RecordAudit.EvidenceStore.Unnamed why -> why
        | RecordAudit.EvidenceStore.At dir -> failwith $"named %s{dir}"

    test <@ (why named.CleanEvidence).StartsWith "--clean /c is not a cache home's outcome store" @>
    test <@ (why named.CleanEvidence).EndsWith "pass --clean-home <its cache home>" @>
    test <@ (why named.AuditedEvidence).StartsWith "--store /s is not a cache home's outcome store" @>
    test <@ (why named.AuditedEvidence).EndsWith "pass --evidence <its evidence store>" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``--evidence names the audited evidence store, whatever --store says`` () =
    let audited (store: string option) =
        RecordAudit.resolve
            "/repo"
            { RecordAudit.Request.empty with
                CleanHome = Some "/h"
                Store = store
                Evidence = Some "/e" }
        |> Result.map (fun s -> s.AuditedStore, s.AuditedEvidence)

    test <@ audited (Some "/s") = Ok("/s", RecordAudit.EvidenceStore.At "/e") @>

    test
        <@
            audited (Some(RecordAudit.storeUnderCacheHome "/s" "/repo")) = Ok(
                RecordAudit.storeUnderCacheHome "/s" "/repo",
                RecordAudit.EvidenceStore.At "/e"
            )
        @>

    test <@ audited None = Ok(OutcomeStore.directoryFor "/repo", RecordAudit.EvidenceStore.At "/e") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cache home's store parses back to its home, area and namespace; any other shape does not`` () =
    let home = Path.GetFullPath "/h"
    let outcomes = RecordAudit.storeUnderCacheHome home "/repo"

    let parsed =
        RecordAudit.CacheHomeStore.tryParse (outcomes + string Path.DirectorySeparatorChar)

    test <@ parsed |> Option.map RecordAudit.CacheHomeStore.path = Some outcomes @>
    test <@ parsed |> Option.map _.Area = Some RecordAudit.StoreArea.Outcomes @>

    test
        <@
            RecordAudit.CacheHomeStore.evidenceBesideOutcomes outcomes = Some(
                RecordAudit.evidenceUnderCacheHome home "/repo"
            )
        @>

    // An evidence store is a cache home's store, but has no evidence store beside it.
    let evidence = RecordAudit.evidenceUnderCacheHome home "/repo"

    test <@ RecordAudit.CacheHomeStore.tryParse evidence |> Option.map _.Area = Some RecordAudit.StoreArea.Evidence @>

    test <@ RecordAudit.CacheHomeStore.evidenceBesideOutcomes evidence = None @>

    for other in
        [ "/s"
          "/h/cache/other/ns/v1"
          "/h/cache/outcomes/ns/v2"
          "/h/stash/outcomes/ns/v1"
          "/v1" ] do
        test <@ RecordAudit.CacheHomeStore.tryParse other = None @>

/// The stores of the AUTOMATION-1767 audits: two cache homes' outcome and evidence stores, the
/// clean one's outcome store present (`validateStores`), and what `file` puts in the evidence.
let private homedAudit
    (dir: string)
    (request: RecordAudit.Request -> RecordAudit.Request)
    (file: string -> string -> unit)
    =
    let repo = Path.Combine(dir, "repo")
    let auditedHome = Path.Combine(dir, "audited-home")
    let cleanHome = Path.Combine(dir, "clean-home")

    Directory.CreateDirectory(RecordAudit.storeUnderCacheHome cleanHome repo)
    |> ignore

    file (RecordAudit.evidenceUnderCacheHome auditedHome repo) (RecordAudit.evidenceUnderCacheHome cleanHome repo)

    RecordAudit.resolve
        repo
        (request
            { RecordAudit.Request.empty with
                CleanHome = Some cleanHome
                Store = Some(RecordAudit.storeUnderCacheHome auditedHome repo)
                Kinds = [ "test-evidence" ] })
    |> Result.bind RecordAudit.execute
    |> Result.toOption
    |> Option.get

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``--evidence is the audited evidence store an audit reads`` () =
    withTempDir "audit-ev-flag" (fun dir ->
        let elsewhere = Path.Combine(dir, "elsewhere")
        let tests = [ "A.one", "passed" ]

        let report =
            homedAudit
                dir
                (fun r ->
                    { r with
                        Store = Some(Path.Combine(dir, "plain-store"))
                        Evidence = Some elsewhere })
                (fun _ clean ->
                    fileEvidence elsewhere evidenceKey "/w/a" "run-1" 1 tests
                    fileEvidence clean evidenceKey "/w/b" "run-2" 1 tests)

        test <@ report.Kinds |> List.map (fun k -> k.Shared, k.Audited) = [ 1, 1 ] @>
        test <@ report.Verdict = RecordAudit.Verdict.Agree @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a --store that names no evidence store leaves test-evidence NOT AUDITED, exit 3, apart from vacuous`` () =
    withTempDir "audit-ev-unnamed" (fun dir ->
        let report =
            homedAudit
                dir
                (fun r ->
                    { r with
                        Store = Some(Path.Combine(dir, "plain-store")) })
                (fun audited clean ->
                    fileEvidence audited evidenceKey "/w/a" "run-1" 1 [ "A.one", "passed" ]
                    fileEvidence clean evidenceKey "/w/b" "run-2" 1 [ "A.one", "passed" ])

        test <@ List.isEmpty report.Kinds @>
        test <@ report.NotAudited |> List.map _.Name = [ "test-evidence" ] @>
        test <@ report.NotAudited |> List.forall _.Why.StartsWith("audited side: --store ") @>
        test <@ report.RecordsVerdict = RecordAudit.Verdict.Vacuous @>
        test <@ RecordAudit.exitCode report.Verdict = 3 @>

        let json = JsonDocument.Parse(RecordAudit.toJson report).RootElement

        let notAudited =
            json.GetProperty("notAuditedKinds").EnumerateArray()
            |> Seq.map (fun k -> k.GetProperty("kind").GetString(), k.GetProperty("reason").GetString().Length > 0)
            |> List.ofSeq

        test <@ notAudited = [ "test-evidence", true ] @>

        let vacuousKinds, kinds, exit =
            json.GetProperty("vacuousKinds").GetArrayLength(),
            json.GetProperty("kinds").GetArrayLength(),
            json.GetProperty("exitCode").GetInt32()

        test <@ (vacuousKinds, kinds, exit) = (0, 0, 3) @>

        let lines = RecordAudit.render report

        test
            <@
                lines
                |> List.exists _.Contains("test-evidence        NOT AUDITED: audited side: --store ")
            @>

        test <@ lines |> List.exists _.Contains("VACUOUS:") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``either side without an evidence store says which side`` () =
    let unnamed side =
        RecordAudit.EvidenceStore.Unnamed $"%s{side} has none"

    let named = RecordAudit.EvidenceStore.At "/nowhere"

    let reason (clean, audited) =
        withTempDir "audit-ev-sides" (fun dir ->
            let report =
                RecordAudit.auditStores
                    { Audited = Path.Combine(dir, "a")
                      Clean = Path.Combine(dir, "c")
                      AuditedEvidence = audited
                      CleanEvidence = clean }
                    { everyKey with
                        Kinds = [ RecordAudit.RecordKind.TestEvidence ] }

            report.NotAudited |> List.map _.Why)

    test <@ reason (unnamed "clean", named) = [ "clean side: clean has none" ] @>
    test <@ reason (named, unnamed "audited") = [ "audited side: audited has none" ] @>

    test
        <@
            reason (unnamed "clean", unnamed "audited") = [ "clean side: clean has none; audited side: audited has none" ]
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a derived evidence store whose clean side is empty is still VACUOUS, an alarm`` () =
    withTempDir "audit-ev-empty" (fun dir ->
        let report =
            homedAudit dir id (fun audited _ ->
                fileEvidence audited evidenceKey "/w/a" "run-1" 1 [ "A.one", "passed" ])

        test <@ List.isEmpty report.NotAudited @>

        test
            <@
                report.Kinds |> List.map RecordAudit.KindTally.finding = [ RecordAudit.KindFinding.Vacuous
                                                                               "the clean store holds no key of this kind" ]
            @>

        test <@ RecordAudit.exitCode report.Verdict = 3 @>)

/// AUTOMATION-1767: the nightly test-kinds audit passes `--store <a cache home's outcome store>`
/// and `--clean-home`. Evidence sat beside both outcome stores, yet test-evidence read VACUOUS
/// "the clean store holds no key": `--store` dropped the audited evidence store.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``--store under a cache home audits the evidence store beside it`` () =
    withTempDir "audit-ev-store" (fun dir ->
        let repo = Path.Combine(dir, "repo")
        let auditedHome = Path.Combine(dir, "audited-home")
        let cleanHome = Path.Combine(dir, "clean-home")
        let auditedStore = RecordAudit.storeUnderCacheHome auditedHome repo

        Directory.CreateDirectory(RecordAudit.storeUnderCacheHome cleanHome repo)
        |> ignore

        let tests = [ "A.one", "passed" ]
        fileEvidence (RecordAudit.evidenceUnderCacheHome auditedHome repo) evidenceKey "/w/a" "run-1" 1 tests
        fileEvidence (RecordAudit.evidenceUnderCacheHome cleanHome repo) evidenceKey "/w/b" "run-2" 1 tests

        let report =
            RecordAudit.resolve
                repo
                { RecordAudit.Request.empty with
                    CleanHome = Some cleanHome
                    Store = Some auditedStore
                    Kinds = [ "test-evidence" ] }
            |> Result.bind RecordAudit.execute
            |> Result.toOption
            |> Option.get

        test
            <@
                report.Kinds |> List.map (fun k -> k.Kind, k.CleanKeys, k.Shared, k.Audited) = [ "test-evidence",
                                                                                                 1,
                                                                                                 1,
                                                                                                 1 ]
            @>

        test <@ report.Verdict = RecordAudit.Verdict.Agree @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a CTRF report that is torn JSON has no results to compare`` () =
    test <@ RecordAudit.AuditKind.ctrfResults "{" = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``test evidence names a different project, and evidence stores that do not exist compare nothing`` () =
    let side (project: string) (worktree: string) =
        let entry: TestEvidenceStore.Entry =
            { Key = evidenceKey
              Project = project
              KeyInputs = []
              Producer =
                { Worktree = worktree
                  RunId = "r"
                  TreeHash = "t"
                  ProducerHash = "p"
                  EarnedAt = DateTimeOffset.UnixEpoch }
              Summary =
                { Tests = 0
                  Passed = 0
                  Failed = 0
                  Skipped = 0
                  DurationMs = 0L }
              Report = """{"results":{"tests":[]}}"""
              Coverage = None }

        RecordAudit.evidenceSide entry |> Option.get

    let fields =
        RecordAudit.AuditKind.testEvidence.Differences (side "tests/A/A.fsproj" "/w/a") (side "tests/B/B.fsproj" "/w/b")

    test <@ fields = [ "project" ] @>

    withTempDir "audit-ev-absent" (fun dir ->
        let report =
            RecordAudit.auditStores
                { Audited = Path.Combine(dir, "a")
                  Clean = Path.Combine(dir, "c")
                  AuditedEvidence = RecordAudit.EvidenceStore.At(Path.Combine(dir, "ae"))
                  CleanEvidence = RecordAudit.EvidenceStore.At(Path.Combine(dir, "ce")) }
                { everyKey with
                    Kinds = [ RecordAudit.RecordKind.TestEvidence ] }

        test <@ report.Kinds |> List.map _.CleanKeys = [ 0 ] @>
        test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``outputs are tokenized in every string, keeping nulls, numbers and booleans, and text that is not JSON`` () =
    let side (outputs: string) : RecordAudit.Side =
        { Record =
            OutcomeStore.Record.ofAction
                (ActionKey.create "k" [ "f", "a" ])
                "a"
                OutcomeStore.Outcome.Pass
                "b"
                "/w/a"
                DateTimeOffset.UnixEpoch
          Outputs = Some outputs }

    let normalized text =
        RecordAudit.AuditKind.normalizedOutputs (side text)

    test
        <@
            normalized """{"a":null,"b":[null,1,true,"/w/a/x.fs"],"c":{"d":"/w/a"}}""" = Some
                """{"a":null,"b":[null,1,true,"${repo}/x.fs"],"c":{"d":"${repo}"}}"""
        @>

    test <@ normalized "null" = Some "null" @>
    test <@ normalized "/w/a/x.fs {" = Some "${repo}/x.fs {" @>

// ---- Lookup agreement (AUTOMATION-1577, ADR-074 night count (b)) ----------------------------

/// One shadow-log line: what today's daemon concluded and what the lookup answered.
let private shadowLine (command: string) (today: string) (lookup: string) =
    $"""{{"schema":"fshw-shadow-v1","command":"%s{command}","today":{{"outcome":"%s{today}","class":"%s{today}","exit":0}},"lookup":{{"outcome":"%s{lookup}"}}}}"""

let private agreementOf (lines: string list) =
    RecordAudit.AgreementTally.ofLines [ "log" ] lines

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``agreement counts publications only: daemon greens the lookup also answered green, and lookup greens on red`` () =
    let tally =
        agreementOf
            [ shadowLine "check" "green" "green"
              shadowLine "confirm" "green" "missing"
              shadowLine "check" "green" "red"
              shadowLine "check" "red" "green" // a false green: the lookup answered green where the daemon was red
              shadowLine "check" "red" "red"
              shadowLine "verdict" "green" "green" // a read, not a publication
              """{"command":"check","today":{"class":"green"},"lookup":{"outcome":"not-compared"}}"""
              """{"command":5,"today":{"class":"green"},"lookup":{"outcome":"green"}}"""
              """{"command":"check","today":"green","lookup":{"outcome":"green"}}"""
              """{"command":"check","today":{"class":"green"}}"""
              "{ torn" ]

    test <@ tally.Publications = 5 @>
    test <@ tally.DaemonGreen = 3 @>
    test <@ tally.LookupGreen = 1 @>
    test <@ tally.LookupGreenOnRed = 1 @>
    test <@ tally.Unreadable = 1 @>

let private reportWith (agreement: RecordAudit.LookupAgreement) : RecordAudit.Report =
    { Seed = "s"
      Sample = Some 0
      AuditedStore = "/a"
      CleanStore = "/c"
      Kinds =
        [ { Kind = "check"
            CleanKeys = 1
            Shared = 1
            Audited = 1
            Records = 1
            Mismatched = 0 } ]
      NotAudited = []
      Mismatches = []
      AuditedKeys = []
      Unmatched = []
      UnreadableClean = 0
      UnreadableAudited = 0
      Agreement = agreement
      Quarantine = { Noted = []; Unnoted = 0 } }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``no agreement asked for leaves the verdict alone; some agreement does too`` () =
    test <@ (reportWith RecordAudit.LookupAgreement.NotAsked).Verdict = RecordAudit.Verdict.Agree @>

    let partly =
        agreementOf [ shadowLine "check" "green" "green"; shadowLine "check" "green" "missing" ]

    let report = reportWith (RecordAudit.LookupAgreement.Tallied partly)
    test <@ report.Verdict = RecordAudit.Verdict.Agree @>

    test
        <@
            RecordAudit.render report
            |> List.exists (fun l ->
                l.Contains "lookup agreement: 1 of 2 daemon-green publication(s) answered green by the lookup (50.0%)")
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``zero agreement is an alarm of the vacuous class, in the text and the JSON`` () =
    let none =
        agreementOf [ shadowLine "check" "green" "missing"; shadowLine "check" "green" "missing" ]

    let report = reportWith (RecordAudit.LookupAgreement.Tallied none)
    test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>

    test
        <@
            RecordAudit.render report
            |> List.exists (fun l -> l.Contains "LOOKUP AGREEMENT 0%")
        @>

    let json = JsonDocument.Parse(RecordAudit.toJson report).RootElement
    let agreement = json.GetProperty "lookupAgreement"
    let daemonGreen = agreement.GetProperty("daemonGreen").GetInt32()
    let lookupGreen = agreement.GetProperty("lookupGreen").GetInt32()
    let alarm = agreement.GetProperty("alarm").GetString()
    test <@ daemonGreen = 2 && lookupGreen = 0 && alarm = "no-agreement" @>

    // No daemon green at all is no answer either: nothing was compared.
    let nothing = agreementOf [ shadowLine "check" "red" "red" ]
    test <@ (reportWith (RecordAudit.LookupAgreement.Tallied nothing)).Verdict = RecordAudit.Verdict.Vacuous @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a lookup green on a daemon red is a mismatch: the lookup would have passed a red tree`` () =
    let falseGreen =
        agreementOf [ shadowLine "check" "green" "green"; shadowLine "check" "red" "green" ]

    let report = reportWith (RecordAudit.LookupAgreement.Tallied falseGreen)
    test <@ report.Verdict = RecordAudit.Verdict.Mismatch @>

    test
        <@
            RecordAudit.render report
            |> List.exists (fun l -> l.Contains "LOOKUP GREEN ON RED: 1")
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a request names its shadow logs, and the audit reads them`` () =
    withTempDir "audit-agreement" (fun dir ->
        let log = Path.Combine(dir, "lookup-verdict.jsonl")
        File.WriteAllLines(log, [ shadowLine "check" "green" "green" ])

        let resolved =
            RecordAudit.resolve
                "/repo"
                { RecordAudit.Request.empty with
                    Clean = Some "/c"
                    ShadowLogs = [ log ] }

        test <@ resolved |> Result.map _.Options.ShadowLogs = Ok [ Path.GetFullPath log ] @>

        match RecordAudit.LookupAgreement.read [ log ] with
        | RecordAudit.LookupAgreement.Tallied t -> test <@ t.DaemonGreen = 1 && t.LookupGreen = 1 @>
        | RecordAudit.LookupAgreement.NotAsked -> failwith "a named log is read"

        test <@ RecordAudit.LookupAgreement.read [] = RecordAudit.LookupAgreement.NotAsked @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an agreement alarm never reads as a records verdict: the records count on their own`` () =
    let none = agreementOf [ shadowLine "check" "green" "missing" ]
    let report = reportWith (RecordAudit.LookupAgreement.Tallied none)

    // ADR-074: night count (a) is the records' verdict, which agrees here; (b) is the alarm.
    test <@ report.RecordsVerdict = RecordAudit.Verdict.Agree @>
    test <@ report.Verdict = RecordAudit.Verdict.Vacuous @>

    let lines = RecordAudit.render report

    test
        <@
            lines
            |> List.contains "records: AGREE: every audited record equals its clean recompute"
        @>

    test
        <@
            List.last lines = "audit: LOOKUP AGREEMENT 0%: the lookup answered none of 1 daemon-green publication(s) green"
        @>

    let json = JsonDocument.Parse(RecordAudit.toJson report).RootElement
    let recordsVerdict = json.GetProperty("recordsVerdict").GetString()
    let verdict = json.GetProperty("verdict").GetString()
    test <@ recordsVerdict = "agree" && verdict = "vacuous" @>

/// The JSON `lookupAgreement` of a report over `lines`: (agreementPercent, alarm or null).
let private alarmOf (lines: string list) =
    let report = reportWith (RecordAudit.LookupAgreement.Tallied(agreementOf lines))

    let agreement =
        JsonDocument.Parse(RecordAudit.toJson report).RootElement.GetProperty "lookupAgreement"

    let alarm = agreement.GetProperty "alarm"

    agreement.GetProperty("agreementPercent").GetDouble(),
    (if alarm.ValueKind = JsonValueKind.Null then
         None
     else
         Some(alarm.GetString()))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every agreement finding has its JSON alarm, and its line`` () =
    test <@ alarmOf [ shadowLine "check" "green" "green" ] = (100.0, None) @>
    test <@ alarmOf [ shadowLine "check" "red" "red" ] = (0.0, Some "no-daemon-green") @>
    test <@ alarmOf [ shadowLine "check" "green" "missing" ] = (0.0, Some "no-agreement") @>
    test <@ alarmOf [ shadowLine "check" "red" "green" ] = (0.0, Some "lookup-green-on-red") @>

    let nothing =
        reportWith (RecordAudit.LookupAgreement.Tallied(agreementOf [ shadowLine "check" "red" "red" ]))

    test
        <@
            RecordAudit.render nothing
            |> List.exists (fun l -> l.Contains "LOOKUP AGREEMENT VACUOUS")
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a shadow log that is absent or unreadable contributes no line, and is still named`` () =
    withTempDir "audit-agreement-unreadable" (fun dir ->
        let absent = Path.Combine(dir, "absent.jsonl")
        let unreadable = Path.Combine(dir, "unreadable.jsonl")
        File.WriteAllLines(unreadable, [ shadowLine "check" "green" "green" ])
        File.SetUnixFileMode(unreadable, UnixFileMode.None)

        try
            match RecordAudit.LookupAgreement.read [ absent; unreadable ] with
            | RecordAudit.LookupAgreement.Tallied t -> test <@ t.Publications = 0 && t.Logs = [ absent; unreadable ] @>
            | RecordAudit.LookupAgreement.NotAsked -> failwith "named logs are read"
        finally
            File.SetUnixFileMode(unreadable, UnixFileMode.UserRead ||| UnixFileMode.UserWrite))

/// AUTOMATION-1701 (ADR-072): a quarantined file stays visible. The audit reads the audited store's
/// quarantine and names every file by key, by whom (a read, or a writer of which kind) and when,
/// in the person's report and the JSON the nightly reads; and a moved file with no note still counts.
[<Fact>]
let ``the audit names every quarantined file by kind, key and when`` () =
    let at = DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero)

    let report: RecordAudit.Report =
        { Seed = "s"
          Sample = Some 0
          AuditedStore = "/a"
          CleanStore = "/c"
          Kinds = []
          NotAudited = []
          Mismatches = []
          AuditedKeys = []
          Unmatched = []
          UnreadableClean = 0
          UnreadableAudited = 0
          Agreement = RecordAudit.LookupAgreement.NotAsked
          Quarantine =
            { Noted =
                [ { File = "f1.json"
                    Key = "ak1:k1"
                    Mover = OutcomeStore.Mover.Writer "check"
                    Why = "could not be read: denied"
                    At = at }
                  { File = "f2.json"
                    Key = "ak1:k2"
                    Mover = OutcomeStore.Mover.Read
                    Why = "checksum mismatch"
                    At = at } ]
              Unnoted = 1 } }

    let lines = RecordAudit.render report

    test
        <@
            lines
            |> List.contains "  quarantined files in the audited store: 3 (1 without a note)"
        @>

    test
        <@
            lines
            |> List.exists (fun l ->
                l.StartsWith "  QUARANTINED ak1:k1 f1.json by writer of check at 2026-11-14T12:00:00")
        @>

    test
        <@
            lines
            |> List.exists (fun l -> l.StartsWith "  QUARANTINED ak1:k2 f2.json by read at")
        @>

    let json = RecordAudit.toJson report
    test <@ json.Contains "\"quarantinedUnnoted\": 1" @>
    test <@ json.Contains "\"kind\": \"check\"" && json.Contains "\"by\": \"writer\"" @>

/// ADR-059 §2: the outcome store answers only with a record it can read back exactly as
/// written, under the key asked about. A record is immutable; several outcomes for one key
/// are history, not overwrites; anything torn, foreign or mis-keyed is a miss and is moved
/// aside. GC can only turn a hit into a miss. No test here reads the wall clock: every time
/// is a value the test chose.
module FsHotWatch.Tests.OutcomeStoreTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.OutcomeStore
open FsHotWatch.Tests.TestHelpers

let private t0 = DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero)

let private keyFor (tree: string) =
    ActionKey.create "test" [ "tree", tree; "project", "tests/A/A.fsproj"; "scope", "full" ]

let private recordOf (key: ActionKey.ActionKey) (outcome: Outcome) (at: DateTimeOffset) =
    { Key = key
      Subject = "tests/A/A.fsproj"
      Outcome = outcome
      Counts =
        Some
            { Total = 3
              Passed = (if outcome = Outcome.Pass then 3 else 2)
              Failed = (if outcome = Outcome.Pass then 0 else 1)
              Skipped = 0 }
      DurationMs = Some 1200L
      Producer =
        { Binary = "fshw-1"
          Worktree = "ws-a"
          RunId = Some "run-1" }
      RecordedAt = at }

let private withStore (maxBytes: int64) (body: string -> (unit -> string list) -> Store -> unit) =
    withTempDir "outcomes" (fun dir ->
        let log = Collections.Concurrent.ConcurrentQueue<string>()

        let store =
            Store(
                { Root = dir
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = maxBytes
                  Log = log.Enqueue }
            )

        body dir (fun () -> List.ofSeq log) store)

let private recordFiles (dir: string) =
    let records = Path.Combine(dir, "records")

    if Directory.Exists records then
        allFilesUnder "*.json" records
    else
        []

[<Fact>]
let ``a recorded outcome is found under its key and nowhere else`` () =
    withStore 1_000_000L (fun _ _ store ->
        let key = keyFor "sha256:t1"
        test <@ store.Record(recordOf key Outcome.Pass t0) @>
        test <@ store.Lookup key |> Option.map _.Outcome = Some Outcome.Pass @>
        test <@ store.Lookup(keyFor "sha256:t2") = None @>)

[<Fact>]
let ``a record reads back exactly as it was written`` () =
    withStore 1_000_000L (fun _ _ store ->
        let record = recordOf (keyFor "sha256:t1") Outcome.Fail t0
        store.Record record |> ignore
        test <@ store.Lookup record.Key = Some record @>)

[<Fact>]
let ``a store opened afresh over the same directory gives the same answer`` () =
    withStore 1_000_000L (fun dir _ store ->
        let record = recordOf (keyFor "sha256:t1") Outcome.Pass t0
        store.Record record |> ignore

        let reopened =
            Store(
                { Root = dir
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = 1_000_000L
                  Log = ignore }
            )

        test <@ reopened.Lookup record.Key = Some record @>)

[<Fact>]
let ``re-recording an identical outcome writes nothing new`` () =
    withStore 1_000_000L (fun dir _ store ->
        let record = recordOf (keyFor "sha256:t1") Outcome.Pass t0
        test <@ store.Record record @>
        test <@ store.Record record @>
        test <@ List.length (recordFiles dir) = 1 @>)

[<Fact>]
let ``two outcomes for one key are history and the newest is the answer`` () =
    withStore 1_000_000L (fun _ _ store ->
        let key = keyFor "sha256:t1"
        store.Record(recordOf key Outcome.Fail t0) |> ignore
        store.Record(recordOf key Outcome.Pass (t0.AddMinutes 1.0)) |> ignore
        test <@ store.Lookup key |> Option.map _.Outcome = Some Outcome.Pass @>

        test <@ store.History key |> List.map _.Outcome = [ Outcome.Fail; Outcome.Pass ] @>)

[<Fact>]
let ``a fail and a pass recorded at the same instant answer fail`` () =
    withStore 1_000_000L (fun _ _ store ->
        let key = keyFor "sha256:t1"
        store.Record(recordOf key Outcome.Pass t0) |> ignore
        store.Record(recordOf key Outcome.Fail t0) |> ignore
        test <@ store.Lookup key |> Option.map _.Outcome = Some Outcome.Fail @>)

[<Fact>]
let ``a torn record is a miss and is quarantined`` () =
    withStore 1_000_000L (fun dir log store ->
        let key = keyFor "sha256:t1"
        store.Record(recordOf key Outcome.Pass t0) |> ignore
        let file = recordFiles dir |> List.exactlyOne
        File.WriteAllText(file, (File.ReadAllText file).Substring(0, 40))
        test <@ store.Lookup key = None @>
        test <@ List.isEmpty (recordFiles dir) @>
        test <@ Directory.GetFiles(Path.Combine(dir, "quarantine")).Length = 1 @>
        test <@ log () |> List.exists (fun l -> l.Contains "quarantined") @>)

[<Fact>]
let ``a record whose payload does not match its checksum is a miss`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = keyFor "sha256:t1"
        store.Record(recordOf key Outcome.Fail t0) |> ignore
        let file = recordFiles dir |> List.exactlyOne
        let envelope = Text.Json.Nodes.JsonNode.Parse(File.ReadAllText file).AsObject()
        let payload = envelope["payload"].GetValue<string>()
        test <@ payload.Contains "\"fail\"" @>
        envelope["payload"] <- Text.Json.Nodes.JsonValue.Create(payload.Replace("\"fail\"", "\"pass\""))
        File.WriteAllText(file, envelope.ToJsonString())
        test <@ store.Lookup key = None @>)

[<Fact>]
let ``a record filed under a key its inputs do not fold to is a miss`` () =
    withStore 1_000_000L (fun dir _ store ->
        let honest = keyFor "sha256:t1"
        let other = keyFor "sha256:t2"
        store.Record(recordOf honest Outcome.Pass t0) |> ignore
        let file = recordFiles dir |> List.exactlyOne
        // Move the honest record under another key's directory, as a buggy writer might.
        let target = (store.DirectoryOf other)
        Directory.CreateDirectory target |> ignore
        File.Move(file, Path.Combine(target, Path.GetFileName file))
        test <@ store.Lookup other = None @>)

[<Fact>]
let ``a record with an unknown schema is a miss`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = keyFor "sha256:t1"
        store.Record(recordOf key Outcome.Pass t0) |> ignore
        let file = recordFiles dir |> List.exactlyOne
        File.WriteAllText(file, (File.ReadAllText file).Replace(Schema, "fshw-outcome-v0"))
        test <@ store.Lookup key = None @>)

[<Fact>]
let ``a value that is not a key finds nothing`` () =
    withStore 1_000_000L (fun _ _ _ -> test <@ ActionKey.KeyValue.tryParse "../../etc" = None @>)

[<Fact>]
let ``gc evicts keys whose newest record is older than the ttl`` () =
    withStore 1_000_000L (fun _ _ store ->
        let old = keyFor "sha256:old"
        let fresh = keyFor "sha256:fresh"
        store.Record(recordOf old Outcome.Pass t0) |> ignore
        store.Record(recordOf fresh Outcome.Pass (t0.AddDays 10.0)) |> ignore
        let evicted = store.Gc(t0.AddDays 15.0, Set.empty)
        test <@ evicted = [ old.Value ] @>
        test <@ store.Lookup old = None @>
        test <@ store.Lookup fresh <> None @>)

[<Fact>]
let ``gc evicts the oldest keys until the store fits its byte budget, sparing the kept ones`` () =
    withStore 1L (fun _ _ store ->
        let a = keyFor "sha256:a"
        let b = keyFor "sha256:b"
        let c = keyFor "sha256:c"
        store.Record(recordOf a Outcome.Pass t0) |> ignore
        store.Record(recordOf b Outcome.Pass (t0.AddMinutes 1.0)) |> ignore
        store.Record(recordOf c Outcome.Pass (t0.AddMinutes 2.0)) |> ignore
        let evicted = store.Gc(t0.AddMinutes 3.0, Set.ofList [ a.Value ])
        test <@ evicted = [ b.Value; c.Value ] @>
        test <@ store.Lookup a <> None @>)

[<Fact>]
let ``the store directory is namespaced per repository under the shared cache`` () =
    let dir = directoryFor "/some/repo"
    test <@ dir.Contains(Path.Combine("cache", "outcomes")) @>
    test <@ dir.EndsWith(Path.Combine(RepoIdentity.namespaceOf "/some/repo", "v1")) @>

[<Fact>]
let ``a record's outputs are read back as filed, and a record without outputs has none`` () =
    withStore defaultMaxBytes (fun _ _ store ->
        let withOutputs = keyFor "tree-outputs"
        let without = keyFor "tree-no-outputs"
        let outputs = """{"schema":"x","diagnostics":[{"message":"a \"quoted\" <b>"}]}"""
        test <@ store.RecordWithOutputs(recordOf withOutputs Outcome.Pass t0, Some outputs) @>
        test <@ store.Record(recordOf without Outcome.Pass t0) @>

        let read (key: ActionKey.ActionKey) =
            store.LookupWithOutputs key |> Option.map snd

        let roundTripped = read withOutputs |> Option.flatten

        test
            <@
                roundTripped
                |> Option.map Text.Json.Nodes.JsonNode.Parse
                |> Option.map _.ToJsonString() = Some(Text.Json.Nodes.JsonNode.Parse(outputs).ToJsonString())
            @>

        test <@ read without = Some None @>
        test <@ store.Lookup(withOutputs) = Some(recordOf withOutputs Outcome.Pass t0) @>
        test <@ ActionKey.KeyValue.tryParse "not a key" = None @>)

// --- AUTOMATION-1368: the read-only scan analytics reads ---

[<Fact>]
let ``readAll returns every readable record of every key, oldest first, and moves nothing`` () =
    withStore 1_000_000L (fun dir _ store ->
        let a = keyFor "sha256:a"
        let b = keyFor "sha256:b"
        store.Record(recordOf a Outcome.Pass (t0.AddMinutes 2.0)) |> ignore
        store.Record(recordOf b Outcome.Fail t0) |> ignore
        store.Record(recordOf a Outcome.Fail (t0.AddMinutes 1.0)) |> ignore
        let c = keyFor "sha256:c"
        store.Record(recordOf c Outcome.Pass (t0.AddMinutes 3.0)) |> ignore
        let tornFile = Directory.GetFiles(store.DirectoryOf c) |> Array.exactlyOne

        File.WriteAllText(tornFile, (File.ReadAllText tornFile).Substring(0, 40))

        let scan = readAll dir

        test
            <@
                scan.Records |> List.map (fun r -> r.Key.Value, r.Outcome) = [ b.Value, Outcome.Fail
                                                                               a.Value, Outcome.Fail
                                                                               a.Value, Outcome.Pass ]
            @>

        test <@ scan.Unreadable = 1 @>
        // A read for analytics never quarantines: the torn file is still where it was.
        test <@ File.Exists tornFile @>
        test <@ not (Directory.Exists(Path.Combine(dir, "quarantine"))) @>)

[<Fact>]
let ``readAll of a directory that holds no store is empty`` () =
    withTempDir "outcomes-none" (fun dir ->
        let scan = readAll (Path.Combine(dir, "absent"))
        test <@ List.isEmpty scan.Records && scan.Unreadable = 0 @>)

[<Fact>]
let ``an action's record carries no test counts, duration or run, and what it was given`` () =
    let key = keyFor "sha256:t"
    let r = Record.ofAction key "src/A.fs" Outcome.Fail "fshw 1" "/w" t0

    test
        <@
            r = { Key = key
                  Subject = "src/A.fs"
                  Outcome = Outcome.Fail
                  Counts = None
                  DurationMs = None
                  Producer =
                    { Binary = "fshw 1"
                      Worktree = "/w"
                      RunId = None }
                  RecordedAt = t0 }
        @>

// AUTOMATION-1506: GC's evictions were silent. Both callers discard the evicted keys, so on
// intelligence a cold daemon's first-tier TestPrune analyses were filed, then evicted for
// bytes within minutes, and a fresh workspace demanded all 119 of them live with nothing in
// any log to say why.
[<Fact>]
let ``gc says in the store's log what it evicted, why, and by kind`` () =
    withStore 1L (fun _ logged store ->
        let a = keyFor "sha256:a"
        let b = keyFor "sha256:b"
        store.Record(recordOf a Outcome.Pass t0) |> ignore
        store.Record(recordOf b Outcome.Pass (t0.AddMinutes 1.0)) |> ignore
        store.Gc(t0.AddMinutes 2.0, Set.empty) |> ignore
        let lines = logged () |> List.filter (fun l -> l.Contains "evicted")
        test <@ lines.Length = 1 @>
        test <@ lines.Head.Contains "evicted 2 key(s)" @>
        test <@ lines.Head.Contains "0 past the ttl, 2 over the byte budget" @>
        test <@ lines.Head.Contains "test 2" @>)

[<Fact>]
let ``gc that evicts nothing logs nothing`` () =
    withStore 1_000_000L (fun _ logged store ->
        store.Record(recordOf (keyFor "sha256:a") Outcome.Pass t0) |> ignore
        store.Gc(t0.AddMinutes 1.0, Set.empty) |> ignore
        test <@ logged () |> List.filter (fun l -> l.Contains "evicted") |> List.isEmpty @>)

// AUTOMATION-1506, measured on intelligence (2731 checked files) at fshotwatch.cli
// 0.14.0-alpha.137: one tree's TestPrune analysis records alone are about 250 MB on disk
// (about 120 KB a file), so with check, format and options records one tree is about 300 MB,
// over the 256 MB budget before a single check finished. GC then evicted the oldest keys of
// the very tree the daemon had just filed. The budget must hold several such trees, because
// workspaces of the same repository at different trees share the store.
[<Fact>]
let ``the default byte budget holds four intelligence-sized trees`` () =
    let oneTree = 340L * 1024L * 1024L
    test <@ defaultMaxBytes >= 4L * oneTree @>

// --- AUTOMATION-1583: one byte budget across kinds must not let one kind starve another ---
//
// Measured on intelligence's store (thellma-and-louisa, 2026-11-11): testprune-analysis held
// 2.12 GB on disk of a 2 GiB budget, check 15.5 MB. GC evicted the keys with the oldest newest
// record whatever their kind, so one GC evicted 13,504 check keys to pay for analyses. And
// 16,752 of the 18,087 analysis records (92%) were superseded history: the same key re-filed
// by every checkout, the newest record per key holding only 162 MB.

let private actionKey (kind: string) (name: string) = ActionKey.create kind [ "file", name ]

let private fileAction (store: Store) (kind: string) (name: string) (outputBytes: int) (at: DateTimeOffset) =
    let key = actionKey kind name
    let outputs = $"""{{"blob":"%s{String('x', outputBytes)}"}}"""
    let record = Record.ofAction key name Outcome.Pass "fshw" $"ws-%d{at.Minute}" at
    test <@ store.RecordWithOutputs(record, Some outputs) @>
    key

let private bytesUnder (path: string) =
    if Directory.Exists path then
        allFilesUnder "*" path |> List.sumBy (fun f -> FileInfo(f).Length)
    else
        0L

/// The same store directory under another byte budget.
let private withBudget (dir: string) (maxBytes: int64) (log: string -> unit) =
    Store(
        { Root = dir
          Ttl = TimeSpan.FromDays 14.0
          MaxBytes = maxBytes
          Log = log }
    )

[<Fact>]
let ``gc over budget reclaims from the kind over its share and evicts no record of a kind under its share`` () =
    withStore 1_000_000_000L (fun dir _ store ->
        // The small kinds are filed FIRST, so their newest records are the oldest in the store:
        // a budget walk by age alone takes them before any analysis.
        let checks =
            [ for i in 0..5 -> fileAction store "check" $"src/C%d{i}.fs" 200 (t0.AddMinutes(float i)) ]

        let format = fileAction store "format" "src/F.fs" 100 (t0.AddMinutes 6.0)
        let options = fileAction store "options" "src/A.fsproj" 2_000 (t0.AddMinutes 7.0)
        let small = bytesUnder (Path.Combine(dir, "records"))

        let analyses =
            [ for i in 0..7 ->
                  fileAction store "testprune-analysis" $"src/C%d{i}.fs" 20_000 (t0.AddMinutes(10.0 + float i)) ]

        let oneAnalysis = bytesUnder (store.DirectoryOf(List.head analyses))
        let budget = small + 3L * oneAnalysis + oneAnalysis / 2L
        let evicted = (withBudget dir budget ignore).Gc(t0.AddMinutes 30.0, Set.empty)

        test <@ checks |> List.forall (fun k -> store.Lookup k <> None) @>
        test <@ store.Lookup format <> None && store.Lookup options <> None @>
        test <@ evicted = (analyses |> List.take 5 |> List.map _.Value) @>
        test <@ bytesUnder (Path.Combine(dir, "records")) <= budget @>)

[<Fact>]
let ``gc trims the superseded records of the kind over its share before evicting any of its keys`` () =
    withStore 1_000_000_000L (fun dir _ store ->
        let check = fileAction store "check" "src/C.fs" 200 t0

        // One analysis re-filed by five checkouts: four superseded records and the answer.
        let refiled =
            [ for i in 1..5 -> fileAction store "testprune-analysis" "src/A.fs" 20_000 (t0.AddMinutes(float i)) ]
            |> List.head

        let other =
            fileAction store "testprune-analysis" "src/B.fs" 20_000 (t0.AddMinutes 9.0)

        let answer = store.Lookup refiled
        let oneRecord = bytesUnder (store.DirectoryOf other)
        let budget = bytesUnder (Path.Combine(dir, "records")) - 3L * oneRecord
        let logged = Collections.Concurrent.ConcurrentQueue<string>()

        let evicted =
            (withBudget dir budget logged.Enqueue).Gc(t0.AddMinutes 30.0, Set.empty)

        test <@ List.isEmpty evicted @>
        test <@ store.Lookup refiled = answer && store.Lookup other <> None @>
        test <@ store.Lookup check <> None @>
        test <@ store.History refiled |> List.map _.RecordedAt = [ t0.AddMinutes 4.0; t0.AddMinutes 5.0 ] @>
        test <@ bytesUnder (Path.Combine(dir, "records")) <= budget @>

        test
            <@
                logged
                |> Seq.exists (fun l -> l.Contains "evicted 0 key(s)" && l.Contains "3 superseded record(s)")
            @>)

[<Fact>]
let ``gc reclaims a small kind that is over its own share, oldest first, and spares the others`` () =
    withStore 1_000_000_000L (fun dir _ store ->
        let checks =
            [ for i in 0..9 -> fileAction store "check" $"src/C%d{i}.fs" 2_000 (t0.AddMinutes(10.0 + float i)) ]

        let format = fileAction store "format" "src/F.fs" 100 t0
        let total = bytesUnder (Path.Combine(dir, "records"))
        let oneCheck = bytesUnder (store.DirectoryOf(List.head checks))
        let budget = total - 2L * oneCheck - oneCheck / 2L
        let evicted = (withBudget dir budget ignore).Gc(t0.AddMinutes 30.0, Set.empty)

        test <@ evicted = (checks |> List.take 3 |> List.map _.Value) @>
        test <@ store.Lookup format <> None @>
        test <@ bytesUnder (Path.Combine(dir, "records")) <= budget @>)

[<Fact>]
let ``the ttl still evicts every kind, including a kind under its share`` () =
    withStore 1_000_000_000L (fun _ _ store ->
        let oldCheck = fileAction store "check" "src/C.fs" 200 t0
        let oldFormat = fileAction store "format" "src/F.fs" 100 t0
        let oldAnalysis = fileAction store "testprune-analysis" "src/A.fs" 2_000 t0
        let fresh = fileAction store "check" "src/D.fs" 200 (t0.AddDays 10.0)
        let evicted = store.Gc(t0.AddDays 15.0, Set.empty) |> Set.ofList

        test <@ evicted = Set.ofList [ oldCheck.Value; oldFormat.Value; oldAnalysis.Value ] @>
        test <@ store.Lookup fresh <> None @>)

[<Fact>]
let ``when the kind over its share is all kept, gc still meets the total budget from the rest`` () =
    withStore 1_000_000_000L (fun dir _ store ->
        let checks =
            [ for i in 0..3 -> fileAction store "check" $"src/C%d{i}.fs" 200 (t0.AddMinutes(float i)) ]

        let analyses =
            [ for i in 0..3 ->
                  fileAction store "testprune-analysis" $"src/A%d{i}.fs" 20_000 (t0.AddMinutes(10.0 + float i)) ]

        let oneCheck = bytesUnder (store.DirectoryOf(List.head checks))
        let budget = bytesUnder (Path.Combine(dir, "records")) - oneCheck - oneCheck / 2L
        let keep = analyses |> List.map _.Value |> Set.ofList
        let evicted = (withBudget dir budget ignore).Gc(t0.AddMinutes 30.0, keep)

        test <@ evicted = (checks |> List.take 2 |> List.map _.Value) @>
        test <@ analyses |> List.forall (fun k -> store.Lookup k <> None) @>
        test <@ bytesUnder (Path.Combine(dir, "records")) <= budget @>)

[<Fact>]
let ``a superseded record gc cannot delete is logged, and the answer stays`` () =
    withStore 1_000_000_000L (fun dir _ store ->
        let key =
            [ for i in 1..2 -> fileAction store "testprune-analysis" "src/A.fs" 20_000 (t0.AddMinutes(float i)) ]
            |> List.head

        let answer = store.Lookup key
        let keyDir = store.DirectoryOf key
        let budget = bytesUnder (Path.Combine(dir, "records")) - 100L
        let logged = Collections.Concurrent.ConcurrentQueue<string>()
        let writable = File.GetUnixFileMode keyDir
        File.SetUnixFileMode(keyDir, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

        try
            (withBudget dir budget logged.Enqueue).Gc(t0.AddMinutes 30.0, Set.ofList [])
            |> ignore
        finally
            File.SetUnixFileMode(keyDir, writable)

        test <@ logged |> Seq.exists (fun l -> l.Contains "could not trim") @>
        test <@ store.Lookup key = answer @>)

// AUTOMATION-1568 (B): a record that could not be READ is not a record that was read and found
// wrong. A torn or mis-keyed file is evidence of nothing and is moved aside; an unreadable one
// (a transient IO error, a GC's `Directory.Delete` mid-flight) may well be the newest fail, so
// answering the key from the rest would return the older pass, and quarantining it would make
// that answer permanent. `TestEvidenceStore.Lookup` already separates the two: unreadable is a
// miss, and nothing is moved.
let private unreadable (file: string) (body: unit -> unit) =
    File.SetUnixFileMode(file, UnixFileMode.None)

    try
        // The control must be real: a reader that can still read the file (root) proves nothing.
        let readable =
            try
                File.ReadAllText file |> ignore
                true
            with :? UnauthorizedAccessException ->
                false

        test <@ not readable @>
        body ()
    finally
        // A store that quarantines it has moved it aside; then there is nothing to restore.
        if File.Exists file then
            File.SetUnixFileMode(file, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

[<Fact>]
let ``an unreadable newest fail is a miss for its key, not the older pass, and is not quarantined`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = keyFor "sha256:t1"
        store.Record(recordOf key Outcome.Pass t0) |> ignore
        let passFile = recordFiles dir |> List.exactlyOne
        store.Record(recordOf key Outcome.Fail (t0.AddMinutes 1.0)) |> ignore
        let failFile = recordFiles dir |> List.except [ passFile ] |> List.exactlyOne

        unreadable failFile (fun () ->
            test <@ store.Lookup key = None @>
            test <@ store.LookupWithOutputs key = None @>
            test <@ List.isEmpty (store.History key) @>
            test <@ File.Exists failFile @>
            test <@ not (Directory.Exists(Path.Combine(dir, "quarantine"))) @>)

        // Once it reads again, the fail it always was is the answer.
        test <@ store.Lookup key |> Option.map _.Outcome = Some Outcome.Fail @>)

[<Fact>]
let ``a key whose records are all readable still answers with its newest beside an unreadable other key`` () =
    withStore 1_000_000L (fun dir _ store ->
        let good = keyFor "sha256:good"
        let bad = keyFor "sha256:bad"
        store.Record(recordOf good Outcome.Pass t0) |> ignore
        let goodFile = recordFiles dir |> List.exactlyOne
        store.Record(recordOf bad Outcome.Fail t0) |> ignore
        let badFile = recordFiles dir |> List.except [ goodFile ] |> List.exactlyOne

        unreadable badFile (fun () ->
            test <@ store.Lookup good |> Option.map _.Outcome = Some Outcome.Pass @>
            test <@ store.Lookup bad = None @>))

// AUTOMATION-1701 (ADR-072): a reader still moves nothing unreadable (1568). A WRITER that has just
// COMPUTED a record of a deterministic action moves every file under its key that cannot be read,
// or is not a record of it, into quarantine, by rename, and files again if its own name was one of
// them. A test run's record never does: a newer flaky fail could be the unreadable file.

/// A deterministic action's record (a check, an analysis): no counts, no run.
let private actionRecordAt (key: ActionKey.ActionKey) (outcome: Outcome) (at: DateTimeOffset) =
    Record.ofAction key "src/A.fs" outcome "fshw-1" "ws-a" at

let private fileComputed (store: Store) (record: Record) =
    (store :> OutcomeRecords.IOutcomeStore).FileComputed(OutcomeStore.justRan record None)

let private quarantineNotes (dir: string) =
    let notes = Path.Combine(dir, QuarantineWhyDirectory)

    if Directory.Exists notes then
        Directory.GetFiles(notes, "*.json")
        |> Array.map File.ReadAllText
        |> List.ofArray
    else
        []

[<Fact>]
let ``a computed deterministic record moves an unreadable sibling aside, and the key answers`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = actionKey "check" "A.fs"
        store.Record(actionRecordAt key Outcome.Pass t0) |> ignore
        let older = recordFiles dir |> List.exactlyOne
        let fresh = actionRecordAt key Outcome.Pass (t0.AddMinutes 1.0)

        unreadable older (fun () ->
            test <@ store.Lookup key = None @>
            test <@ fileComputed store fresh = OutcomeRecords.Filing.Filed @>
            test <@ store.Lookup key = Some fresh @>
            test <@ not (File.Exists older) @>)

        test <@ Directory.GetFiles(Path.Combine(dir, "quarantine")).Length = 1 @>

        let note = quarantineNotes dir |> List.exactlyOne

        test
            <@
                note.Contains key.Value.Text
                && note.Contains "\"by\":\"writer\""
                && note.Contains "\"kind\":\"check\""
            @>

        // What `fshw audit` reports from (ADR-072): never out of sight.
        let census = readQuarantine dir
        test <@ census.Unnoted = 0 @>
        test <@ census.Noted |> List.map (fun n -> n.Key, n.Mover) = [ key.Value.Text, Mover.Writer "check" ] @>)

[<Fact>]
let ``a computed deterministic record replaces an unreadable file of its own name`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = actionKey "check" "A.fs"
        let record = actionRecordAt key Outcome.Pass t0
        test <@ store.Record record @>
        let file = recordFiles dir |> List.exactlyOne

        unreadable file (fun () ->
            test <@ store.Lookup key = None @>
            test <@ fileComputed store record = OutcomeRecords.Filing.Filed @>
            // Answered while the old file's mode would still forbid it: it was moved aside.
            test <@ store.Lookup key = Some record @>)

        test <@ recordFiles dir = [ file ] @>)

[<Fact>]
let ``a computed deterministic record moves a torn file of its own name aside`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = actionKey "check" "A.fs"
        let record = actionRecordAt key Outcome.Fail t0
        store.Record record |> ignore
        let file = recordFiles dir |> List.exactlyOne
        let whole = File.ReadAllText file
        File.WriteAllText(file, whole.Substring(0, whole.Length / 2))

        test <@ fileComputed store record = OutcomeRecords.Filing.Filed @>
        test <@ File.ReadAllText file = whole @>
        test <@ store.Lookup key = Some record @>)

[<Fact>]
let ``a computed record leaves a readable file of the same bytes untouched`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = actionKey "check" "A.fs"
        let record = actionRecordAt key Outcome.Pass t0
        store.Record record |> ignore
        let file = recordFiles dir |> List.exactlyOne
        File.SetLastWriteTimeUtc(file, (File.GetLastWriteTimeUtc file).AddMinutes -5.0)
        let before = File.GetLastWriteTimeUtc file

        test <@ fileComputed store record = OutcomeRecords.Filing.AlreadyFiled @>
        test <@ File.GetLastWriteTimeUtc file = before @>
        test <@ not (Directory.Exists(Path.Combine(dir, "quarantine"))) @>)

/// The pin on the exclusion (ADR-072): a TEST run's key keeps AUTOMATION-1568 as it was. A newer
/// flaky fail could be the unreadable file; moving it aside would let this pass answer.
[<Fact>]
let ``a computed test-run record never moves an unreadable sibling, and the key stays a miss`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = keyFor "sha256:t1"
        store.Record(recordOf key Outcome.Fail t0) |> ignore
        let fail = recordFiles dir |> List.exactlyOne
        let pass = recordOf key Outcome.Pass (t0.AddMinutes 1.0)

        unreadable fail (fun () ->
            test <@ fileComputed store pass = OutcomeRecords.Filing.Filed @>
            test <@ store.Lookup key = None @>
            test <@ File.Exists fail @>
            test <@ not (Directory.Exists(Path.Combine(dir, "quarantine"))) @>))

/// A replayed or copied record (`File`) never moves anything, whatever its kind: only a record
/// computed here may (supervisor condition 1).
[<Fact>]
let ``a record filed without being computed never moves an unreadable sibling`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = actionKey "check" "A.fs"
        store.Record(actionRecordAt key Outcome.Pass t0) |> ignore
        let older = recordFiles dir |> List.exactlyOne

        unreadable older (fun () ->
            test <@ store.Record(actionRecordAt key Outcome.Pass (t0.AddMinutes 1.0)) @>
            test <@ store.Lookup key = None @>
            test <@ File.Exists older @>))

[<Fact>]
let ``a quarantine that cannot be written leaves the key a miss, and nothing throws`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = actionKey "check" "A.fs"
        let record = actionRecordAt key Outcome.Pass t0
        store.Record record |> ignore
        let file = recordFiles dir |> List.exactlyOne
        let keyDir = store.DirectoryOf key
        let writable = File.GetUnixFileMode keyDir

        unreadable file (fun () ->
            File.SetUnixFileMode(keyDir, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

            try
                fileComputed store (actionRecordAt key Outcome.Pass (t0.AddMinutes 1.0))
                |> ignore

                test <@ store.Lookup key = None @>
                test <@ File.Exists file @>
            finally
                File.SetUnixFileMode(keyDir, writable)))

// AUTOMATION-1615: a reader that must not take "could not be read" for "nothing on file" (an
// evidence reuse asking whether a newer fail is filed) gets the two apart.
[<Fact>]
let ``TryHistory tells an unreadable key from an empty one, and answers a readable one in order`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = keyFor "sha256:t1"
        test <@ store.TryHistory key.Value = Ok [] @>
        store.Record(recordOf key Outcome.Pass t0) |> ignore
        let passFile = recordFiles dir |> List.exactlyOne
        store.Record(recordOf key Outcome.Fail (t0.AddMinutes 1.0)) |> ignore

        test <@ store.TryHistory key.Value |> Result.map (List.map _.Outcome) = Ok [ Outcome.Pass; Outcome.Fail ] @>

        unreadable passFile (fun () ->
            test <@ Result.isError (store.TryHistory key.Value) @>
            test <@ File.Exists passFile @>))

// --- AUTOMATION-1587 step 2: a record that is rewritten in place, and records that keep others ---

[<Fact>]
let ``a superseding record is its key's only record, and a lookup answers with it`` () =
    withStore 1_000_000_000L (fun _ _ store ->
        let key = actionKey "test-baseline-index" "index"

        let filed =
            [ for i in 1..5 ->
                  let record =
                      Record.ofAction key "index" Outcome.Pass "fshw" "ws" (t0.AddMinutes(float i))

                  store.Supersede(record, Some $"""{{"n":%d{i}}}""") ]

        test
            <@
                filed
                |> List.forall (fun size -> size |> Option.exists (fun bytes -> bytes > 0L))
            @>

        test <@ store.History key |> List.map _.RecordedAt = [ t0.AddMinutes 5.0 ] @>
        test <@ store.LookupWithOutputs key |> Option.bind snd = Some """{"n":5}""" @>
        test <@ Directory.GetFiles(store.DirectoryOf key, "*.json").Length = 1 @>
        // The size is the filed record's own.
        test <@ filed |> List.last = Some(FileInfo(Directory.GetFiles(store.DirectoryOf key, "*.json")[0]).Length) @>)

[<Fact>]
let ``gc keeps every key the newest record of a live key names in its keeps, and only those`` () =
    withStore 1_000_000_000L (fun _ _ store ->
        let named = fileAction store "test-baseline" "tree-1" 100 t0
        let dropped = fileAction store "test-baseline" "tree-0" 100 t0
        let index = actionKey "test-baseline-index" "index"

        let older = Record.ofAction index "index" Outcome.Pass "fshw" "ws" (t0.AddDays 9.0)

        // A superseded record's keeps keep nothing: only the answer speaks for the key.
        store.RecordWithOutputs(older, Some $"""{{"keeps":["%s{dropped.Value.Text}"]}}""")
        |> ignore

        let live = Record.ofAction index "index" Outcome.Pass "fshw" "ws" (t0.AddDays 10.0)

        store.RecordWithOutputs(live, Some $"""{{"keeps":["%s{named.Value.Text}","not-a-key"]}}""")
        |> ignore

        let evicted = store.Gc(t0.AddDays 15.0, Set.empty)

        test <@ evicted = [ dropped.Value ] @>
        test <@ store.Lookup named <> None @>
        test <@ store.Lookup index <> None @>)

/// AUTOMATION-1665: a GC reads every record in the box-wide store, so it costs O(store) and
/// took 110 s of a 125 s post-run tail. A run asks for a GC only when none has completed
/// within the interval; eviction is never urgent at run granularity (a 14-day TTL).
[<Fact>]
let ``gc if due runs the first time and records when it ran`` () =
    withStore 1_000_000L (fun _ _ store ->
        let old = keyFor "sha256:old"
        store.Record(recordOf old Outcome.Pass t0) |> ignore

        match store.GcIfDue(t0.AddDays 15.0, Set.empty, TimeSpan.FromHours 6.0) with
        | GcRun.Ran evicted -> test <@ evicted = [ old.Value ] @>
        | other -> failwith $"expected a GC, got %A{other}")

[<Fact>]
let ``gc if due within the interval does not run and evicts nothing`` () =
    withStore 1_000_000L (fun _ _ store ->
        let now = t0.AddDays 15.0
        store.GcIfDue(now, Set.empty, TimeSpan.FromHours 6.0) |> ignore
        let old = keyFor "sha256:old"
        store.Record(recordOf old Outcome.Pass t0) |> ignore

        match store.GcIfDue(now.AddHours 5.0, Set.empty, TimeSpan.FromHours 6.0) with
        | GcRun.NotDue lastRanAt -> test <@ lastRanAt = now @>
        | other -> failwith $"expected not due, got %A{other}"

        test <@ store.Lookup old <> None @>)

[<Fact>]
let ``gc if due runs again once the interval has passed`` () =
    withStore 1_000_000L (fun _ _ store ->
        let now = t0.AddDays 15.0
        store.GcIfDue(now, Set.empty, TimeSpan.FromHours 6.0) |> ignore
        let old = keyFor "sha256:old"
        store.Record(recordOf old Outcome.Pass t0) |> ignore

        match store.GcIfDue(now.AddHours 6.0, Set.empty, TimeSpan.FromHours 6.0) with
        | GcRun.Ran evicted -> test <@ evicted = [ old.Value ] @>
        | other -> failwith $"expected a GC, got %A{other}")

[<Fact>]
let ``an unreadable gc stamp counts as never having run`` () =
    withStore 1_000_000L (fun dir _ store ->
        Directory.CreateDirectory dir |> ignore
        File.WriteAllText(Path.Combine(dir, GcStampFile), "not a time")

        match store.GcIfDue(t0, Set.empty, TimeSpan.FromHours 6.0) with
        | GcRun.Ran _ -> ()
        | other -> failwith $"expected a GC, got %A{other}")

// --- FSHW-180: a GC runs beside the runs that file into the store ---

/// A store over `dir` that calls `onLog` with each line it logs, on the thread that logs it: the
/// tests below act in the middle of a GC from there.
let private storeLogging (dir: string) (onLog: string -> unit) = withBudget dir 1_000_000_000L onLog

[<Fact>]
let ``a record filed under a key after gc read it is not evicted, and nothing under the key is`` () =
    withTempDir "outcomes-beside" (fun dir ->
        let filer = storeLogging dir ignore
        let first = keyFor "sha256:first"
        let second = keyFor "sha256:second"
        filer.Record(recordOf first Outcome.Pass t0) |> ignore
        filer.Record(recordOf second Outcome.Pass (t0.AddMinutes 1.0)) |> ignore
        let now = t0.AddDays 15.0

        // Both keys are expired and `first` is evicted first. Its directory refuses the deletion,
        // which GC logs: by then it has read `second`, and has yet to evict it.
        let filed = ref false

        let store =
            storeLogging dir (fun line ->
                if line.Contains "could not evict" then
                    filed.Value <- filer.Record(recordOf second Outcome.Fail now))

        let firstDir = filer.DirectoryOf first
        let writable = File.GetUnixFileMode firstDir
        File.SetUnixFileMode(firstDir, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

        let evicted =
            try
                store.Gc(now, Set.empty)
            finally
                File.SetUnixFileMode(firstDir, writable)

        test <@ filed.Value && List.isEmpty evicted @>
        test <@ filer.History second |> List.map _.Outcome = [ Outcome.Pass; Outcome.Fail ] @>
        // Nothing holds the key any more: the next GC takes it once it has expired.
        let later = filer.Gc(now.AddDays 15.0, Set.empty)
        test <@ later |> List.contains second.Value @>)

[<Fact>]
let ``a key whose record is replaced while gc reads it is not taken for an unreadable one`` () =
    withTempDir "outcomes-beside" (fun dir ->
        let filer = storeLogging dir ignore
        let key = keyFor "sha256:t1"
        let now = t0.AddDays 15.0
        filer.Record(recordOf key Outcome.Pass t0) |> ignore
        let old = recordFiles dir |> List.exactlyOne

        let store =
            storeLogging dir (fun line ->
                if line.Contains "could not be read" then
                    filer.Supersede(recordOf key Outcome.Pass now, None) |> ignore)

        File.SetUnixFileMode(old, UnixFileMode.None)
        test <@ List.isEmpty (store.Gc(now, Set.empty)) @>
        test <@ not (File.Exists old) @>
        test <@ filer.Lookup key |> Option.map _.RecordedAt = Some now @>)

/// The write and the eviction race for the key's directory here, in no fixed order: whichever wins,
/// a record the store says it filed is there afterwards. Each round has a store of its own: in a shared
/// one every collection reads the keys of all the rounds before it (FSHW-196).
[<Fact>]
let ``a record filed while gc evicts its key is there afterwards`` () =
    withTempDir "outcomes-beside" (fun dir ->
        let key = keyFor "sha256:t1"
        let now = t0.AddDays 15.0

        for i in 1..100 do
            let store = storeLogging (Path.Combine(dir, $"round-%d{i}")) ignore
            store.Record(recordOf key Outcome.Pass t0) |> ignore
            use together = new Barrier(2)

            let collection =
                Task.Factory.StartNew(
                    (fun () ->
                        together.SignalAndWait()
                        store.Gc(now, Set.empty) |> ignore),
                    TaskCreationOptions.LongRunning
                )

            together.SignalAndWait()
            let filed = store.Record(recordOf key Outcome.Fail now)
            collection.Wait()
            test <@ filed && store.Lookup key |> Option.map _.Outcome = Some Outcome.Fail @>)

[<Fact>]
let ``one process runs one gc of a store at a time, and stamps it only once it is done`` () =
    withTempDir "outcomes-beside" (fun dir ->
        use reached = new ManualResetEventSlim(false)
        use release = new ManualResetEventSlim(false)
        let interval = TimeSpan.FromHours 6.0
        let now = t0.AddDays 15.0
        let old = keyFor "sha256:old"
        let stamp = Path.Combine(dir, GcStampFile)

        let store =
            storeLogging dir (fun line ->
                if line.Contains "gc evicted" then
                    reached.Set()
                    release.Wait())

        store.Record(recordOf old Outcome.Pass t0) |> ignore

        let collection =
            Task.Factory.StartNew((fun () -> store.GcIfDue(now, Set.empty, interval)), TaskCreationOptions.LongRunning)

        try
            Assert.True(reached.Wait HangWait, "positive control: the gc is under way")
            test <@ not (File.Exists stamp) @>
            // Another checkout's store of the same root, as a repository host opens one.
            test <@ (storeLogging dir ignore).GcIfDue(now, Set.empty, interval) = GcRun.AlreadyRunning @>
        finally
            release.Set()

        test <@ collection.Result = GcRun.Ran [ old.Value ] @>
        test <@ File.Exists stamp @>
        test <@ store.GcIfDue(now, Set.empty, interval) = GcRun.NotDue now @>)

[<Fact>]
let ``a gc that is cut off leaves no stamp, so the next run asks again`` () =
    withTempDir "outcomes-beside" (fun dir ->
        let interval = TimeSpan.FromHours 6.0
        let now = t0.AddDays 15.0

        let cutOff =
            storeLogging dir (fun line ->
                if line.Contains "gc evicted" then
                    invalidOp "cut off")

        cutOff.Record(recordOf (keyFor "sha256:old") Outcome.Pass t0) |> ignore

        raises<InvalidOperationException> <@ cutOff.GcIfDue(now, Set.empty, interval) @>
        test <@ not (File.Exists(Path.Combine(dir, GcStampFile))) @>
        test <@ (storeLogging dir ignore).GcIfDue(now, Set.empty, interval) = GcRun.Ran [] @>)

[<Fact>]
let ``a store wired beside its runs collects on a background thread, which a stopping daemon does not wait for`` () =
    withStore 1_000_000L (fun _ _ store ->
        let seen = TaskCompletionSource<int * bool>()

        (Wired.diskBeside store ignore)
            .RunCollection(fun () ->
                seen.SetResult(Environment.CurrentManagedThreadId, Thread.CurrentThread.IsBackground))

        Assert.True(seen.Task.Wait HangWait, "the collection ran")
        let thread, isBackground = seen.Task.Result
        test <@ thread <> Environment.CurrentManagedThreadId && isBackground @>)

// AUTOMATION-1744: a test run's per-test rows are filed beside its record, under its key, so they
// live and die with it under the store's own TTL and byte budget.

let private rowsOf (count: int) : TestRows.RunRows =
    let rows =
        [ for i in 1..count ->
              ({ Name = $"A.Tests.%s{Guid.NewGuid().ToString()}"
                 Outcome =
                   (if i % 2 = 0 then
                        TestRows.Outcome.Passed
                    else
                        TestRows.Outcome.TimedOut)
                 DurationMs = int64 i }
              : TestRows.Row) ]

    { RunId = "run-1"
      Tree = "sha256:tree"
      Machine = "box"
      Rows = (FsHotWatch.Core.NonEmpty.ofList rows).Value }

/// File a run's record and its rows as the runner does; the record's path and the rows' path.
let private fileRun (store: Store) (key: ActionKey.ActionKey) (outcome: Outcome) (at: DateTimeOffset) rows =
    let computed = justRan (recordOf key outcome at) None
    let outcomes = store :> OutcomeRecords.IOutcomeStore
    test <@ outcomes.FileComputed computed = OutcomeRecords.Filing.Filed @>
    test <@ Through.fileTestRows outcomes computed rows @>

    let recordPath =
        Path.Combine(
            store.DirectoryOf key,
            OutcomeRecords.RecordCodec.fileName (
                OutcomeRecords.RecordCodec.encodePayload (OutcomeRecords.Computed.record computed)
            )
        )

    recordPath, Path.Combine(store.DirectoryOf key, TestRows.fileNameFor recordPath), computed

[<Fact>]
let ``a run's rows are filed beside its record, and no record read sees them`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = keyFor "sha256:t"
        let rows = rowsOf 3
        let recordPath, rowsPath, computed = fileRun store key Outcome.Fail t0 rows

        test
            <@
                File.Exists rowsPath
                && Path.GetDirectoryName rowsPath = Path.GetDirectoryName recordPath
            @>

        test <@ recordFiles dir = [ recordPath ] @>
        test <@ (store.History key).Length = 1 && store.HoldsKey key @>
        test <@ (readAll dir).Unreadable = 0 @>

        let expected =
            OutcomeRecords.TestRowsOf.index (OutcomeRecords.Computed.record computed) rows

        test
            <@
                readAllTestRows dir = { Indexes = [ expected ]
                                        Unreadable = 0 }
            @>

        test
            <@
                (store :> OutcomeRecords.IOutcomeStore).FileTestRows(computed, rows) = OutcomeRecords.Filing.AlreadyFiled
            @>)

[<Fact>]
let ``gc evicts a key's rows with it`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = keyFor "sha256:old"
        let _, rowsPath, _ = fileRun store key Outcome.Pass t0 (rowsOf 3)
        test <@ store.Gc(t0.AddDays 15.0, Set.empty) = [ key.Value ] @>
        test <@ not (File.Exists rowsPath) @>
        test <@ (let scan = readAllTestRows dir in List.isEmpty scan.Indexes && scan.Unreadable = 0) @>)

[<Fact>]
let ``a run's rows count toward the store's byte budget`` () =
    withStore 1_000_000_000L (fun dir _ store ->
        let older = keyFor "sha256:a"
        let newer = keyFor "sha256:b"
        let _, olderRows, _ = fileRun store older Outcome.Pass t0 (rowsOf 200)
        fileRun store newer Outcome.Pass (t0.AddMinutes 1.0) (rowsOf 200) |> ignore
        let records = recordFiles dir |> List.sumBy (fun f -> FileInfo(f).Length)
        let total = bytesUnder (Path.Combine(dir, "records"))
        // The records alone fit; with their rows they do not.
        test <@ records < total - 1L @>
        let evicted = (withBudget dir (total - 1L) ignore).Gc(t0.AddMinutes 2.0, Set.empty)
        test <@ evicted = [ older.Value ] @>
        test <@ not (File.Exists olderRows) @>)

[<Fact>]
let ``trimming a superseded record deletes its rows and counts their bytes`` () =
    withStore 1_000_000_000L (fun dir _ store ->
        let key = keyFor "sha256:t"
        let olderRecord, olderRows, _ = fileRun store key Outcome.Fail t0 (rowsOf 200)

        let _, newerRows, _ =
            fileRun store key Outcome.Pass (t0.AddMinutes 1.0) (rowsOf 200)

        let total = bytesUnder (Path.Combine(dir, "records"))
        // Trimming the superseded record alone does not fit the budget; with its rows it does.
        let budget = total - FileInfo(olderRecord).Length - 1L
        let evicted = (withBudget dir budget ignore).Gc(t0.AddMinutes 2.0, Set.empty)
        test <@ List.isEmpty evicted @>
        test <@ not (File.Exists olderRecord) && not (File.Exists olderRows) @>
        test <@ File.Exists newerRows @>
        test <@ (store.Lookup key |> Option.map _.Outcome) = Some Outcome.Pass @>)

[<Fact>]
let ``superseding a key drops the rows of the records it drops`` () =
    withStore 1_000_000L (fun _ _ store ->
        let key = keyFor "sha256:t"
        let _, olderRows, _ = fileRun store key Outcome.Fail t0 (rowsOf 3)

        let _, newerRows, newer =
            fileRun store key Outcome.Pass (t0.AddMinutes 1.0) (rowsOf 3)

        (store :> OutcomeRecords.IOutcomeStore).Supersede(OutcomeRecords.Computed.record newer)
        |> ignore

        test <@ not (File.Exists olderRows) && File.Exists newerRows @>)

[<Fact>]
let ``a file under a key that is not an index is counted unreadable by the scan, and left`` () =
    withStore 1_000_000L (fun dir _ store ->
        test <@ (let scan = readAllTestRows dir in List.isEmpty scan.Indexes && scan.Unreadable = 0) @>
        let key = keyFor "sha256:t"
        let _, rowsPath, _ = fileRun store key Outcome.Pass t0 (rowsOf 3)
        let torn = Path.Combine(store.DirectoryOf key, "torn" + TestRows.Suffix)
        File.WriteAllText(torn, "not gzip")
        test <@ (readAllTestRows dir).Unreadable = 1 && (readAllTestRows dir).Indexes.Length = 1 @>
        let readable = File.GetUnixFileMode rowsPath
        File.SetUnixFileMode(rowsPath, UnixFileMode.None)

        try
            test <@ (let scan = readAllTestRows dir in List.isEmpty scan.Indexes && scan.Unreadable = 2) @>
        finally
            File.SetUnixFileMode(rowsPath, readable)

        test <@ File.Exists torn @>)

[<Fact>]
let ``rows that cannot be filed are logged and not filed, and the record stands`` () =
    withStore 1_000_000L (fun _ logs store ->
        let key = keyFor "sha256:t"
        let computed = justRan (recordOf key Outcome.Pass t0) None
        let outcomes = store :> OutcomeRecords.IOutcomeStore
        outcomes.FileComputed computed |> ignore
        let keyDir = store.DirectoryOf key
        let writable = File.GetUnixFileMode keyDir
        File.SetUnixFileMode(keyDir, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

        try
            test <@ not (Through.fileTestRows outcomes computed (rowsOf 3)) @>
        finally
            File.SetUnixFileMode(keyDir, writable)

        test <@ logs () |> List.exists (fun l -> l.Contains "could not file the test rows") @>
        test <@ store.Lookup key <> None @>)

// KNOWN GAP (AUTOMATION-1744): a read that quarantines a record moves the record file only. Its
// rows index stays under the key, orphaned (no record names it), until GC evicts the key. This
// pins the CURRENT behaviour; a fix that moves or deletes the index with its record changes it.
[<Fact>]
let ``known gap: a record quarantined on read leaves its rows index orphaned until its key is evicted`` () =
    withStore 1_000_000L (fun dir _ store ->
        let key = keyFor "sha256:t"
        let recordPath, rowsPath, _ = fileRun store key Outcome.Fail t0 (rowsOf 3)
        File.WriteAllText(recordPath, (File.ReadAllText recordPath).Replace(Schema, "fshw-outcome-v0"))

        test <@ store.Lookup key = None @>
        test <@ not (File.Exists recordPath) @>
        test <@ File.Exists rowsPath @>
        test <@ (readAllTestRows dir).Indexes.Length = 1 @>

        test <@ store.Gc(t0.AddDays 15.0, Set.empty) = [ key.Value ] @>
        test <@ not (File.Exists rowsPath) @>)

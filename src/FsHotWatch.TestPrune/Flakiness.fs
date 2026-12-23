/// Per-test flakiness tracking. Captures individual test pass/fail/duration
/// records from CTRF reports emitted by Microsoft Testing Platform runners
/// (xUnit v3, etc.), persists rolling history per test, and computes a
/// flakiness score over the recent N runs.
module FsHotWatch.TestPrune.Flakiness

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

/// Outcome of a single test invocation. `Other` covers CTRF statuses we don't
/// recognise (the spec is open-ended) so a runner update can't crash parsing.
type TestOutcome =
    | Passed
    | Failed
    | Skipped
    | Other

/// Single test execution captured from a CTRF report. `Name` is the fully-
/// qualified test identifier (e.g. `Mod.Type.Method`); we key history by it.
type TestRunRecord =
    { Name: string
      Outcome: TestOutcome
      DurationMs: int
      RunStartedAt: DateTime }

let private parseOutcome =
    function
    | "passed" -> Passed
    | "failed" -> Failed
    | "skipped"
    | "pending" -> Skipped
    | _ -> Other

let private outcomeToString =
    function
    | Passed -> "passed"
    | Failed -> "failed"
    | Skipped -> "skipped"
    | Other -> "other"

let private tryGetString (o: JsonNode) (key: string) : string option =
    match o.[key] with
    | null -> None
    | n ->
        try
            Some(n.GetValue<string>())
        with _ ->
            None

let private tryGetNumber (o: JsonNode) (key: string) : float option =
    match o.[key] with
    | null -> None
    | n ->
        try
            Some(n.GetValue<float>())
        with _ ->
            None

/// The per-test array in a real Microsoft.Testing.Platform / xUnit.v3 CTRF
/// report is nested under `results.tests` (confirmed against captured output;
/// `specVersion` "0.0.0"). Older / hand-authored documents put it at the top
/// level (`tests`). Try the spec-nested location first, then fall back, so a
/// runner-variant or a flattened fixture both parse. Returns null when neither
/// holds a JSON array.
let private asJsonArray (node: JsonNode) : JsonArray =
    match node with
    | :? JsonArray as arr -> arr
    | _ -> null

let private ctrfTestsArray (root: JsonNode) : JsonArray =
    let nested =
        match root.["results"] with
        | null -> null
        | results -> asJsonArray results.["tests"]

    match nested with
    | null -> asJsonArray root.["tests"]
    | arr -> arr

/// The exception xUnit v3 writes in a failed row's `extra.exception` for a test stopped at its
/// own timeout (seen on real reports: "Test execution timed out after N milliseconds").
let private timedOutException = "Xunit.Sdk.TestTimeoutException"

/// The exceptions a failed row names for a test stopped by a cancellation: what the runner
/// prints as `failed (canceled)` (`TestReports.parseFailedTestsAgainst`).
let private cancelledExceptions =
    set
        [ "System.OperationCanceledException"
          "System.Threading.Tasks.TaskCanceledException" ]

/// How the CTRF row `node` with `status` came out (AUTOMATION-1744). A failed row stopped at its
/// timeout or by a cancellation is told apart from one that failed, by the exception it names.
let private rowOutcome (node: JsonNode) (status: string) : FsHotWatch.TestRows.Outcome =
    match status with
    | "passed" -> FsHotWatch.TestRows.Outcome.Passed
    | "failed" ->
        match node.["extra"] with
        | :? JsonObject as extra ->
            match tryGetString extra "exception" with
            | Some ex when ex = timedOutException -> FsHotWatch.TestRows.Outcome.TimedOut
            | Some ex when cancelledExceptions.Contains ex -> FsHotWatch.TestRows.Outcome.Cancelled
            | _ -> FsHotWatch.TestRows.Outcome.Failed
        | _ -> FsHotWatch.TestRows.Outcome.Failed
    | "skipped"
    | "pending" -> FsHotWatch.TestRows.Outcome.Skipped
    | _ -> FsHotWatch.TestRows.Outcome.Other

/// What `pick` takes from each row of a CTRF report that has a name and a status, given the row,
/// its name and its status. The one CTRF row traversal, with the tolerance `parseCtrfTests` states.
let private chooseCtrfRows (pick: JsonNode -> string -> string -> 'row option) (json: string) : 'row list =
    try
        match FsHotWatch.Ctrf.parseReport json with
        | null -> []
        | root ->
            match ctrfTestsArray root with
            | null -> []
            | arr ->
                arr
                |> Seq.choose (fun node ->
                    if isNull node then
                        None
                    else
                        match tryGetString node "name", tryGetString node "status" with
                        | Some name, Some status -> pick node name status
                        | _ -> None)
                |> Seq.toList
    with _ ->
        []

/// Each row of a CTRF report: its name, its outcome with a timeout and a cancellation kept apart
/// from a failure (`rowOutcome`), and its duration (0 when it has none).
/// `parseCtrfTests` folds it for the flakiness history, and the outcome store files it as a run's
/// per-test rows (AUTOMATION-1744). The same tolerance as `parseCtrfTests`.
let internal parseCtrfRows (json: string) : FsHotWatch.TestRows.Row list =
    json
    |> chooseCtrfRows (fun node name status ->
        Some(
            { Name = name
              Outcome = rowOutcome node status
              DurationMs = tryGetNumber node "duration" |> Option.map int64 |> Option.defaultValue 0L }
            : FsHotWatch.TestRows.Row
        ))

/// A failed row of a CTRF report, with what it says about the failure. `None` is a field the row
/// does not hold.
type internal FailedRow =
    { Name: string
      Message: string option
      DurationMs: int64 option }

/// The failed rows of a CTRF report, a timed-out and a cancelled one included. The same tolerance
/// as `parseCtrfTests`.
let internal parseCtrfFailedRows (json: string) : FailedRow list =
    json
    |> chooseCtrfRows (fun node name status ->
        match parseOutcome status with
        | Failed ->
            Some
                { Name = name
                  Message = tryGetString node "message"
                  DurationMs = tryGetNumber node "duration" |> Option.map int64 }
        | Passed
        | Skipped
        | Other -> None)

/// Parse a CTRF (Common Test Report Format) JSON document and extract per-
/// test records. Returns [] when the document has no `tests` array or is
/// unparseable — silent failure is the right behaviour for an opportunistic
/// post-test step that shouldn't crash the test runner if the report is
/// missing or malformed. Entries missing `name` or `status` are dropped.
///
/// NOTE: a real report OMITS per-test entries for tests that threw a raw
/// (non-assertion) exception while still counting them in the summary — so
/// this array is NOT a reliable run total. Use `Ctrf.tryVerdictReport` for the
/// pass/fail verdict; this array is only for flakiness history.
/// Timed-out and cancelled rows fold into `Failed` here, as the history always kept them.
let internal parseCtrfTests (json: string) : TestRunRecord list =
    parseCtrfRows json
    |> List.map (fun row ->
        { Name = row.Name
          Outcome =
            match row.Outcome with
            | FsHotWatch.TestRows.Outcome.Passed -> Passed
            | FsHotWatch.TestRows.Outcome.Failed
            | FsHotWatch.TestRows.Outcome.TimedOut
            | FsHotWatch.TestRows.Outcome.Cancelled -> Failed
            | FsHotWatch.TestRows.Outcome.Skipped -> Skipped
            | FsHotWatch.TestRows.Outcome.Other -> Other
          DurationMs = int row.DurationMs
          RunStartedAt = DateTime.UtcNow })

/// The test classes a CTRF report declares. xUnit writes each row's `suite` as a path
/// ending in the row's class and method, so a row whose `name` is that class, `.`, that
/// method (theory arguments may follow) names its class exactly — which the `name`
/// alone cannot, because a backticked method or class keeps every `.` written between
/// its backticks. A row without such a path declares nothing; an unparseable document
/// declares nothing.
let internal parseCtrfDeclaredClasses (json: string) : Set<string> =
    try
        match FsHotWatch.Ctrf.parseReport json with
        | null -> Set.empty
        | root ->
            match ctrfTestsArray root with
            | null -> Set.empty
            | arr ->
                arr
                |> Seq.choose (fun node ->
                    if isNull node then
                        None
                    else
                        match tryGetString node "name", asJsonArray node.["suite"] with
                        | Some name, suite when not (isNull suite) && suite.Count >= 2 ->
                            let segment (i: int) =
                                match suite.[i] with
                                | null -> None
                                | n ->
                                    try
                                        Some(n.GetValue<string>())
                                    with _ ->
                                        None

                            match segment (suite.Count - 2), segment (suite.Count - 1) with
                            | Some cls, Some meth when
                                cls <> "" && name.StartsWith($"%s{cls}.%s{meth}", StringComparison.Ordinal)
                                ->
                                Some cls
                            | _ -> None
                        | _ -> None)
                |> Set.ofSeq
    with _ ->
        Set.empty

/// Compute a flakiness score in [0.0, 1.0] over a sequence of outcomes ordered
/// most-recent-first. Skipped runs are filtered out before counting (a skip
/// isn't a real outcome flip — collapse to the surrounding outcomes). The
/// formula is `transitions / (n - 1)` over the remaining Pass/Fail/Other
/// outcomes — alternating P/F scores 1.0; all-pass (or all-fail) scores 0.0.
/// Returns 0.0 when fewer than 2 effective outcomes are available.
let internal computeFlakiness (history: TestOutcome list) : float =
    let effective = history |> List.filter (fun o -> o <> Skipped)

    if effective.Length < 2 then
        0.0
    else
        let transitions =
            effective |> List.pairwise |> List.sumBy (fun (a, b) -> if a = b then 0 else 1)

        float transitions / float (effective.Length - 1)

// Persistence: a single JSON file keyed by test name → records list, with
// most-recent-first ordering inside each list.

let private serializeRecord (r: TestRunRecord) : JsonObject =
    let o = JsonObject()
    o.["name"] <- JsonValue.Create(r.Name)
    o.["outcome"] <- JsonValue.Create(outcomeToString r.Outcome)
    o.["durationMs"] <- JsonValue.Create(r.DurationMs)
    o.["runStartedAt"] <- JsonValue.Create(r.RunStartedAt.ToString("o"))
    o

let private deserializeRecord (o: JsonObject) : TestRunRecord option =
    match tryGetString o "name", tryGetString o "outcome", tryGetString o "runStartedAt" with
    | Some name, Some outcome, Some startedAt ->
        try
            Some
                { Name = name
                  Outcome = parseOutcome outcome
                  DurationMs = tryGetNumber o "durationMs" |> Option.map int |> Option.defaultValue 0
                  RunStartedAt = DateTime.Parse(startedAt).ToUniversalTime() }
        with _ ->
            None
    | _ -> None

/// Read the history file. Returns Map.empty when the file is missing or
/// unparseable; per-test entries that fail to deserialize individually are
/// dropped silently so a single corrupted record can't shadow the rest.
let internal loadHistory (path: string) : Map<string, TestRunRecord list> =
    try
        if not (File.Exists path) then
            Map.empty
        else
            let json = File.ReadAllText path

            match JsonNode.Parse(json) with
            | :? JsonObject as root ->
                root
                |> Seq.choose (fun kvp ->
                    match kvp.Value with
                    | :? JsonArray as arr ->
                        let records =
                            arr
                            |> Seq.choose (fun node ->
                                match node with
                                | :? JsonObject as o -> deserializeRecord o
                                | _ -> None)
                            |> Seq.toList

                        Some(kvp.Key, records)
                    | _ -> None)
                |> Map.ofSeq
            | _ -> Map.empty
    with _ ->
        Map.empty

/// How long a test's history survives after its LAST recorded run.
///
/// `keepN` bounds each test's record list, but nothing bounds the set of test
/// NAMES: without this, a renamed, deleted or one-off-parameterised test keeps its
/// entry forever, so the file only grows (5.5 MB observed live) and every write
/// re-parses and re-serialises all of it.
let DefaultHistoryRetention = TimeSpan.FromDays 30.0

/// Drop tests whose NEWEST run is older than `retention` as of `now`, and drop
/// tests left with no records at all. Pure, so the retention rule is testable
/// without touching disk.
let internal expireHistory
    (now: DateTime)
    (retention: TimeSpan)
    (history: Map<string, TestRunRecord list>)
    : Map<string, TestRunRecord list> =
    let cutoff = now - retention

    history
    |> Map.filter (fun _ recs ->
        match recs with
        | [] -> false
        | recs -> recs |> List.exists (fun r -> r.RunStartedAt >= cutoff))

/// Where a repository's per-test run history lives (`.fshw/test-history.json`).
let historyPath (repoRoot: string) =
    Path.Combine(FsHotWatch.FsHwPaths.root repoRoot, "test-history.json")

/// Merge `records` into `history`, keeping each test's `keepN` most-recent
/// entries (most-recent-first), then expire tests whose newest run predates
/// `retention`. Pure — `appendRecords` is this plus the file I/O.
let internal mergeRecords
    (now: DateTime)
    (retention: TimeSpan)
    (keepN: int)
    (records: TestRunRecord list)
    (history: Map<string, TestRunRecord list>)
    : Map<string, TestRunRecord list> =
    (history, records)
    ||> List.fold (fun acc r ->
        let prior = Map.tryFind r.Name acc |> Option.defaultValue []
        let trimmed = (r :: prior) |> List.truncate (max 1 keepN)
        Map.add r.Name trimmed acc)
    |> expireHistory now retention

/// Append the given records to the history file, trim each per-test list to
/// `keepN` most-recent entries, and expire tests that have not run in
/// `DefaultHistoryRetention`. Atomic via temp + rename so a daemon crash
/// mid-write can't corrupt the on-disk file.
///
/// Call this ONCE PER RUN, with every project's records, AFTER the parallel
/// section. It is a full `loadHistory` + full rewrite, so per-test-config calls
/// would both cost a parse+rewrite per project and race themselves — test configs
/// run under `Async.Parallel`, so two finishing together load the same `existing`
/// and the second write drops the first's records.
let internal appendRecords (path: string) (keepN: int) (records: TestRunRecord list) : unit =
    let merged =
        loadHistory path
        |> mergeRecords DateTime.UtcNow DefaultHistoryRetention keepN records

    let root = JsonObject()

    for KeyValue(name, recs) in merged do
        let arr = JsonArray()

        for r in recs do
            arr.Add(serializeRecord r)

        root.[name] <- arr

    FsHotWatch.FsHwPaths.atomicWriteAllText path (root.ToJsonString())

/// Top-K flakiest tests by score, descending. Tests with score 0.0 are
/// excluded — a zero-flakiness test is by definition not interesting here.
let internal topFlaky (k: int) (history: Map<string, TestRunRecord list>) : (string * float) list =
    history
    |> Map.toList
    |> List.map (fun (name, recs) ->
        let outcomes = recs |> List.map (fun r -> r.Outcome)
        name, computeFlakiness outcomes)
    |> List.filter (fun (_, score) -> score > 0.0)
    |> List.sortByDescending snd
    |> List.truncate (max 0 k)

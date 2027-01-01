/// Entry point of the `test-prune-traces` tool.
module TestPrune.Trace.Cli.Program

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open Microsoft.Data.Sqlite
open TestPrune.Trace

/// The usage line printed for an unknown or missing verb.
let usage =
    "usage: test-prune-traces index|census|audit|overhead|file-census|mutate|recall|shadow-report [options]"

/// The usage of the census verb.
let censusUsage =
    "usage: test-prune-traces census [--db <path>] [--run <runId>] [--json]\n"
    + "  exit 0 when every project meets the phase-1 bars, 1 otherwise, 2 on a usage error or an unreadable database"

/// What a verb printed and its exit code.
type Outcome =
    { Exit: int
      Stdout: string
      Stderr: string }

let private fail code (message: string) =
    { Exit = code
      Stdout = ""
      Stderr = message + "\n" }

/// fshw's trace database when it exists under `cwd`, else the CLI's.
let private defaultDb (cwd: string) =
    let fshw = Path.Combine(cwd, ".fshw", "test-traces.db")

    if File.Exists fshw then
        fshw
    else
        Path.Combine(cwd, ".test-prune-traces.db")

type private CensusArgs =
    { Db: string option
      Run: string option
      Json: bool }

let rec private parseCensus (acc: CensusArgs) (args: string list) : Result<CensusArgs, string> =
    match args with
    | [] -> Ok acc
    | "--db" :: v :: rest when not (v.StartsWith "--") -> parseCensus { acc with Db = Some v } rest
    | "--run" :: v :: rest when not (v.StartsWith "--") -> parseCensus { acc with Run = Some v } rest
    | "--json" :: rest -> parseCensus { acc with Json = true } rest
    | ("--db" | "--run") as flag :: _ -> Error $"%s{flag} needs a value"
    | other :: _ -> Error $"unknown argument %s{other}"

let private census (cwd: string) (args: string list) : Outcome =
    match parseCensus { Db = None; Run = None; Json = false } args with
    | Error why -> fail 2 $"%s{why}\n%s{censusUsage}"
    | Ok a ->
        let db = a.Db |> Option.defaultWith (fun () -> defaultDb cwd)

        try
            match Census.latest db a.Run with
            | [] ->
                let which = a.Run |> Option.map (sprintf "run %s") |> Option.defaultValue "any run"

                fail 1 $"no trace run (%s{which}) in %s{db}: nothing to measure"
            | cs ->
                let bars = Census.defaultBars

                { Exit = if cs |> List.exists (Census.fails bars) then 1 else 0
                  Stdout =
                    if a.Json then
                        JsonSerializer.Serialize(cs |> List.map (Census.report bars)) + "\n"
                    else
                        Census.render cs
                  Stderr = "" }
        with e ->
            match e with
            | :? FileNotFoundException
            | TraceStore.TraceSchemaNewerThanConsumer _
            | :? SqliteException -> fail 2 e.Message
            // Unexpected content (a stats_json this version cannot read): keep the whole trace.
            | _ -> fail 2 $"%s{db}: %O{e}"

/// The usage of the recall verb.
let recallUsage =
    "usage: test-prune-traces recall --index <test-prune index db> --test-scoped <source>[,<source>...]\n"
    + "  [--db <trace db>] [--run <runId>] [--jobs 4] [--limit 50] [--json]\n"
    + "  checks every complete trace against the index under WalkPolicy.FollowAll and under a policy\n"
    + "  that does not follow the --test-scoped edge sources (sql,sql-hydra is SqlCoupling.reachabilityGated)\n"
    + "  exit 0 when the narrower policy adds no miss, 1 when it does, 2 on a usage error,\n"
    + "  an unreadable database or nothing to check"

type private RecallArgs =
    { Index: string option
      TestScoped: string list
      Db: string option
      Run: string option
      Jobs: int
      Limit: int
      Json: bool }

/// A whole number, or why `v` is not one.
let private whole (flag: string) (v: string) : Result<int, string> =
    match Int32.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture) with
    | true, n -> Ok n
    | _ -> Error $"%s{flag} needs a whole number, got %s{v}"

/// A positive whole number, or why `v` is not one.
let private positiveWhole (flag: string) (v: string) : Result<int, string> =
    match Int32.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture) with
    | true, n when n > 0 -> Ok n
    | _ -> Error $"%s{flag} needs a positive whole number, got %s{v}"

/// A positive, finite number, or why `v` is not one.
let private positiveNumber (flag: string) (v: string) : Result<float, string> =
    match Double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture) with
    | true, n when n > 0.0 && Double.IsFinite n -> Ok n
    | _ -> Error $"%s{flag} needs a positive number, got %s{v}"

let private positive (flag: string) (set: int -> RecallArgs -> RecallArgs) (v: string) (a: RecallArgs) =
    positiveWhole flag v |> Result.map (fun n -> set n a)

/// Every valued flag of the recall verb and how it sets its argument.
let private recallSetters: Map<string, string -> RecallArgs -> Result<RecallArgs, string>> =
    Map
        [ "--index", (fun v a -> Ok { a with Index = Some v })
          "--db", (fun v a -> Ok { a with Db = Some v })
          "--run", (fun v a -> Ok { a with Run = Some v })
          "--test-scoped",
          (fun v a ->
              Ok
                  { a with
                      TestScoped =
                          v.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                          |> List.ofArray })
          "--jobs", positive "--jobs" (fun n a -> { a with Jobs = n })
          "--limit", positive "--limit" (fun n a -> { a with Limit = n }) ]

let rec private parseRecall (acc: RecallArgs) (args: string list) : Result<RecallArgs, string> =
    match args with
    | [] -> Ok acc
    | "--json" :: rest -> parseRecall { acc with Json = true } rest
    | flag :: v :: rest when recallSetters.ContainsKey flag && not (v.StartsWith "--") ->
        recallSetters.[flag] v acc |> Result.bind (fun a -> parseRecall a rest)
    | flag :: _ when recallSetters.ContainsKey flag -> Error $"%s{flag} needs a value"
    | other :: _ -> Error $"unknown argument %s{other}"

/// Why the index at `path` cannot be read as it is, if it cannot: missing, or written by
/// another schema. Probed read-only, because opening an older index through
/// `Database.create` would recreate it empty.
let private unreadableIndex (path: string) : string option =
    if not (File.Exists path) then
        Some $"no index at %s{path}"
    else
        // Disposed in `finally`, not by `use`: a `use` adds a null check on a value that is
        // never null, a branch no input can take.
        let conn = new SqliteConnection($"Data Source=%s{path};Mode=ReadOnly")

        try
            conn.Open()
            let cmd = conn.CreateCommand()
            cmd.CommandText <- "PRAGMA user_version"
            let found = cmd.ExecuteScalar() :?> int64 |> int
            cmd.Dispose()

            if found = TestPrune.Database.SchemaVersion then
                None
            else
                Some
                    $"%s{path} has index schema v%d{found}; this test-prune-traces reads v%d{TestPrune.Database.SchemaVersion}. Re-index with a matching TestPrune."
        finally
            SqliteConnection.ClearPool conn
            conn.Dispose()

let private recall (cwd: string) (args: string list) : Outcome =
    let defaults =
        { Index = None
          TestScoped = []
          Db = None
          Run = None
          Jobs = 4
          Limit = 50
          Json = false }

    let parsed =
        parseRecall defaults args
        |> Result.bind (fun a ->
            match a.Index, a.TestScoped with
            | Some index, (_ :: _ as sources) -> Ok(a, Path.GetFullPath(index, cwd), Set.ofList sources)
            | _ -> Error "--index and --test-scoped are required")

    match parsed with
    | Error why -> fail 2 $"%s{why}\n%s{recallUsage}"
    | Ok(a, index, sources) ->
        let db =
            a.Db
            |> Option.map (fun d -> Path.GetFullPath(d, cwd))
            |> Option.defaultWith (fun () -> defaultDb cwd)

        match unreadableIndex index with
        | Some why -> fail 2 why
        | None when not (File.Exists db) -> fail 2 $"no trace database at %s{db}"
        | None ->
            try
                let store = TraceStore.Store.Open db

                let traces =
                    try
                        Recall.tracesIn store a.Run
                    finally
                        (store :> IDisposable).Dispose()

                let storeOf policy =
                    TestPrune.Ports.toSymbolStore (TestPrune.Database.Database.create (index, policy))

                let report =
                    Recall.check
                        a.Jobs
                        (storeOf TestPrune.Domain.WalkPolicy.FollowAll)
                        (storeOf { TestScopedSources = sources })
                        traces

                { Exit =
                    if report.Pairs = 0 then 2
                    elif Recall.passes report then 0
                    else 1
                  Stdout =
                    if a.Json then
                        JsonSerializer.Serialize(Recall.toJson report) + "\n"
                    else
                        Recall.render a.Limit report
                  Stderr = "" }
            // A trace store of a newer schema, a file that is not a database, an index
            // that fails mid-query: nothing was measured, whichever it was.
            with e ->
                fail 2 $"recall measured nothing: %s{e.Message}"

/// `Mutation.runWith`: request, app args, samples, union samples, seed, target filter, included
/// targets, change, timeout, judgement.
type MutateMeasure =
    TraceSession.PrepareRequest
        -> string list
        -> int
        -> int
        -> int
        -> string list
        -> string list
        -> Map<string, (int * int) list> option
        -> TimeSpan
        -> Mutation.Judge
        -> Result<Mutation.MutationReport, string>

/// The process-driving measurements the verbs run (substituted in tests).
type Measures =
    {
        Audit:
            TraceSession.PrepareRequest -> string list -> float -> int -> TimeSpan -> Result<Audit.AuditReport, string>
        Overhead:
            TraceSession.PrepareRequest -> string list -> int -> TimeSpan -> Result<Overhead.OverheadReport, string>
        FileCensus:
            TraceSession.PrepareRequest -> string list -> TimeSpan -> Result<FileCensus.FileCensusReport, string>
        Mutate: MutateMeasure
        /// Builds the index of the repository at this root and returns its exit code.
        Index: string -> int
    }

/// The real measurements.
let measures =
    { Audit = Audit.run
      Overhead = Overhead.run
      FileCensus = FileCensus.run
      Mutate = Mutation.runWith
      Index = fun repoRoot -> TestPrune.Indexing.runIndex repoRoot Environment.ProcessorCount }

let private measureTail =
    "  [--repo <root>] [--weave-tests sites|full] [--timeout-min 30] [--keep <dir>] [--json] [-- <app args>]\n"
    + "  --keep runs in <dir> and leaves its dumps and CTRF reports there instead of deleting them\n"
    + "  exit 0 when the project meets the bar, 1 when it does not, 2 on a usage error or a project that cannot be measured"

/// The usage of the audit verb.
let auditUsage =
    "usage: test-prune-traces audit --project-dir <dir> --assembly <name> [--sample 0.01] [--seed 1]\n"
    + measureTail

/// The usage of the overhead verb.
let overheadUsage =
    "usage: test-prune-traces overhead --project-dir <dir> --assembly <name> [--reps 3]\n"
    + measureTail

/// The usage of the mutate verb.
let mutateUsage =
    "usage: test-prune-traces mutate --project-dir <dir> --assembly <name> [--samples 20] [--union-samples 5] [--seed 1] [--only <text>]... [--index <db>]\n"
    + "  [--diff <unified diff>] [--db <shadow store>] [--project <test project>]\n"
    + "  makes one sampled repository method throw per run and checks every test it breaks is one its trace selects\n"
    + "  --diff samples only the methods a real change touched (its new-side lines, e.g. jj diff --git or git diff -U0);\n"
    + "  --db stores every sample there under --project (default: the assembly), for shadow-report\n"
    + "  --index <test-impact db> judges each mutant against trace selection for \"its symbol changed\" (R1-R4, R6)\n"
    + "  [--judge probe|symbol|static] [--always-class <class>]... [--include <text>]...\n"
    + "  --judge static judges against fshw's static selection instead: the index's walk from the method's\n"
    + "    symbols, each selected class run whole, plus every --always-class (needs --index)\n"
    + "  --include always mutates the methods whose name contains it, besides the --samples drawn\n"
    + "  --union-samples draws union-type mutants (reflection over one union throws) from the unions a test reflected over\n"
    + measureTail

/// The usage of the file-census verb.
let fileCensusUsage =
    "usage: test-prune-traces file-census --project-dir <dir> --assembly <name> [--db <trace store>] [--project <test project>]\n"
    + "  --db stores the tests that depend on the repository and read nothing (the gaps) there under --project\n"
    + "  (default: the assembly), replacing the earlier ones: R7 selects them when a file no trace claims changes\n"
    + measureTail

/// The judgement `--judge` names, parsed where the flag is read.
type private JudgeKind =
    | Probe
    | Symbol
    | Static

type private MeasureArgs =
    { ProjectDir: string option
      Assembly: string option
      Repo: string option
      WeaveTests: Model.WeaveMode
      Sample: float
      Seed: int
      Reps: int
      Samples: int
      UnionSamples: int
      Only: string list
      Includes: string list
      Judge: JudgeKind option
      AlwaysClasses: string list
      Diff: string option
      Db: string option
      Project: string option
      IndexPath: string option
      TimeoutMin: float
      Keep: string option
      Json: bool
      AppArgs: string list }

/// How the test assembly is woven: its sites only (the default), or fully, as every other
/// repository assembly is.
let private weaveMode (v: string) (a: MeasureArgs) =
    match v with
    | "sites" -> Ok { a with WeaveTests = Model.SitesOnly }
    | "full" -> Ok { a with WeaveTests = Model.Full }
    | _ -> Error $"--weave-tests needs sites or full, got %s{v}"

/// Every valued flag of the measurement verbs and how it sets its argument.
let private setters: Map<string, string -> MeasureArgs -> Result<MeasureArgs, string>> =
    Map
        [ "--project-dir", (fun v a -> Ok { a with ProjectDir = Some v })
          "--assembly", (fun v a -> Ok { a with Assembly = Some v })
          "--repo", (fun v a -> Ok { a with Repo = Some v })
          "--weave-tests", weaveMode
          "--sample", (fun v a -> positiveNumber "--sample" v |> Result.map (fun n -> { a with Sample = n }))
          "--seed", (fun v a -> whole "--seed" v |> Result.map (fun n -> { a with Seed = n }))
          "--reps", (fun v a -> positiveWhole "--reps" v |> Result.map (fun n -> { a with Reps = n }))
          "--samples", (fun v a -> positiveWhole "--samples" v |> Result.map (fun n -> { a with Samples = n }))
          "--union-samples",
          (fun v a ->
              whole "--union-samples" v
              |> Result.bind (fun n ->
                  if n < 0 then
                      Error $"--union-samples needs a whole number of at least 0, got %s{v}"
                  else
                      Ok { a with UnionSamples = n }))
          "--only", (fun v a -> Ok { a with Only = a.Only @ [ v ] })
          "--include", (fun v a -> Ok { a with Includes = a.Includes @ [ v ] })
          "--judge",
          (fun v a ->
              match v with
              | "probe" -> Ok { a with Judge = Some Probe }
              | "symbol" -> Ok { a with Judge = Some Symbol }
              | "static" -> Ok { a with Judge = Some Static }
              | other -> Error $"--judge needs probe, symbol or static, got %s{other}")
          "--always-class",
          (fun v a ->
              Ok
                  { a with
                      AlwaysClasses = a.AlwaysClasses @ [ v ] })
          "--timeout-min",
          (fun v a ->
              positiveNumber "--timeout-min" v
              |> Result.map (fun n -> { a with TimeoutMin = n }))
          "--keep", (fun v a -> Ok { a with Keep = Some v })
          "--diff", (fun v a -> Ok { a with Diff = Some v })
          "--db", (fun v a -> Ok { a with Db = Some v })
          "--project", (fun v a -> Ok { a with Project = Some v })
          "--index", (fun v a -> Ok { a with IndexPath = Some v }) ]

let private common =
    [ "--project-dir"
      "--assembly"
      "--repo"
      "--weave-tests"
      "--timeout-min"
      "--keep" ]

let rec private parseMeasure (flags: Set<string>) (acc: MeasureArgs) (args: string list) =
    match args with
    | [] -> Ok acc
    | "--" :: rest -> Ok { acc with AppArgs = rest }
    | "--json" :: rest -> parseMeasure flags { acc with Json = true } rest
    | flag :: v :: rest when flags.Contains flag && not (v.StartsWith "--") ->
        setters.[flag] v acc |> Result.bind (fun a -> parseMeasure flags a rest)
    | flag :: _ when flags.Contains flag -> Error $"%s{flag} needs a value"
    | other :: _ -> Error $"unknown argument %s{other}"

let private jsonOptions =
    JsonSerializerOptions(NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)

/// Parse a measurement verb's arguments, run it in a scratch run directory, and print
/// its report (or JSON) with the verdict as the exit code.
let private measure
    (cwd: string)
    (verbUsage: string)
    (flags: string list)
    (args: string list)
    (go: TraceSession.PrepareRequest -> MeasureArgs -> Result<'report, string>)
    (passes: 'report -> bool)
    (render: 'report -> string)
    // What `--json` serializes: the report itself, or plain data where it holds a union.
    (toJson: 'report -> obj)
    : Outcome =
    let defaults =
        { ProjectDir = None
          Assembly = None
          Repo = None
          WeaveTests = Model.SitesOnly
          Sample = 0.01
          Seed = 1
          Reps = 3
          Samples = 20
          UnionSamples = 5
          Only = []
          Includes = []
          Judge = None
          AlwaysClasses = []
          Diff = None
          Db = None
          Project = None
          IndexPath = None
          TimeoutMin = 30.0
          Keep = None
          Json = false
          AppArgs = [] }

    let parsed =
        parseMeasure (Set.ofList (common @ flags)) defaults args
        |> Result.bind (fun a ->
            match a.ProjectDir, a.Assembly with
            | Some dir, Some name -> Ok(a, dir, name)
            | _ -> Error "--project-dir and --assembly are required")

    match parsed with
    | Error why -> fail 2 $"%s{why}\n%s{verbUsage}"
    | Ok(a, dir, name) ->
        let runDir =
            match a.Keep with
            | Some dir -> Directory.CreateDirectory(Path.GetFullPath(dir, cwd)).FullName
            | None -> Directory.CreateTempSubdirectory("test-prune-traces-").FullName

        let kept =
            match a.Keep with
            | Some _ -> $"kept the run directory %s{runDir}\n"
            | None -> ""

        let timeout = TimeSpan.FromMinutes a.TimeoutMin

        let req: TraceSession.PrepareRequest =
            { RepoRoot = Path.GetFullPath(defaultArg a.Repo ".", cwd)
              ProjectDir = Path.GetFullPath(dir, cwd)
              AssemblyName = name
              TestProject = name
              WeaveTests = a.WeaveTests
              RunDir = runDir
              VerifyTimeout = timeout }

        try
            let outcome =
                match go req a with
                | Error why -> fail 2 why
                | Ok report ->
                    { Exit = if passes report then 0 else 1
                      Stdout =
                        if a.Json then
                            JsonSerializer.Serialize(toJson report, jsonOptions) + "\n"
                        else
                            render report
                      Stderr = "" }

            { outcome with
                Stderr = outcome.Stderr + kept }
        finally
            if a.Keep.IsNone then
                Directory.Delete(runDir, true)

/// The usage of the shadow-report verb.
let shadowReportUsage =
    "usage: test-prune-traces shadow-report --project <test project> --db <shadow store> [--db <shadow store> ...]\n"
    + "  [--since <n>d | <ISO date>] [--json]\n"
    + "  evaluates the phase-2 promotion bar over the project's shadow rows, misses and mutation samples.\n"
    + "  fshw keeps one shadow store per repository, <shared cache>/cache/trace-shadow/<repository>/shadow.db\n"
    + "  (tests.traces.shadowDb overrides it); every --db is read and a run recorded twice counts once.\n"
    + "  exit 0 when every bar passes, 1 when one fails, 2 on a usage error or an unreadable store"

type private ShadowReportArgs =
    { Project: string option
      Dbs: string list
      Since: DateTimeOffset option
      Json: bool }

/// `<n>d` (that many days before `now`) or an ISO date, or why `v` is neither.
let private sinceOf (now: DateTimeOffset) (v: string) : Result<DateTimeOffset, string> =
    let days =
        if v.EndsWith "d" then
            match Int32.TryParse(v.TrimEnd 'd', NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, n -> Some n
            | _ -> None
        else
            None

    match days with
    | Some n -> Ok(now.AddDays(float -n))
    | None ->
        match
            DateTimeOffset.TryParse(
                v,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
            )
        with
        | true, t -> Ok t
        | _ -> Error $"--since needs <n>d or an ISO date, got %s{v}"

let rec private parseShadowReport (now: DateTimeOffset) (acc: ShadowReportArgs) (args: string list) =
    match args with
    | [] -> Ok acc
    | "--project" :: v :: rest when not (v.StartsWith "--") -> parseShadowReport now { acc with Project = Some v } rest
    | "--db" :: v :: rest when not (v.StartsWith "--") -> parseShadowReport now { acc with Dbs = acc.Dbs @ [ v ] } rest
    | "--since" :: v :: rest when not (v.StartsWith "--") ->
        sinceOf now v
        |> Result.bind (fun t -> parseShadowReport now { acc with Since = Some t } rest)
    | "--json" :: rest -> parseShadowReport now { acc with Json = true } rest
    | ("--project" | "--db" | "--since") as flag :: _ -> Error $"%s{flag} needs a value"
    | other :: _ -> Error $"unknown argument %s{other}"

/// The report as plain data for `JsonSerializer`.
type ShadowReportJson =
    { Project: string
      Rows: int
      Passes: bool
      Bars: ShadowReport.BarResult list }

/// One store's rows, misses and samples for `project`, or why the store cannot be read,
/// naming it. A missing file is refused rather than created empty: an empty store would
/// read as a report with nothing in it.
let private readShadowStore (project: string) (path: string) =
    if not (File.Exists path) then
        Error $"%s{path}: no shadow store there"
    else
        try
            using (TraceStore.Store.Open path) (fun store ->
                Ok(store.ShadowRows project, store.ShadowMisses project, store.MutationSamples project))
        with e ->
            // Not a trace database, or one a newer schema wrote: either way, unreadable here.
            Error $"%s{path}: %s{e.Message}"

let private shadowReport (cwd: string) (args: string list) : Outcome =
    let empty =
        { Project = None
          Dbs = []
          Since = None
          Json = false }

    match parseShadowReport DateTimeOffset.UtcNow empty args with
    | Error why -> fail 2 $"%s{why}\n%s{shadowReportUsage}"
    | Ok { Project = None } -> fail 2 $"--project is required\n%s{shadowReportUsage}"
    | Ok { Dbs = [] } -> fail 2 $"at least one --db is required\n%s{shadowReportUsage}"
    | Ok({ Project = Some project } as a) ->
        let read =
            a.Dbs |> List.map (fun db -> readShadowStore project (Path.Combine(cwd, db)))

        match
            read
            |> List.tryPick (function
                | Error why -> Some why
                | Ok _ -> None)
        with
        | Some why -> fail 2 why
        | None ->
            let read = read |> List.choose Result.toOption

            let rows =
                read
                |> List.collect (fun (rows, _, _) -> rows)
                |> List.distinctBy _.RunId
                |> List.sortBy _.RecordedAt
                |> ShadowReport.since a.Since

            let misses = read |> List.collect (fun (_, misses, _) -> misses) |> List.distinct

            let samples =
                read
                |> List.collect (fun (_, _, samples) -> samples)
                |> List.distinct
                |> List.filter (fun s -> a.Since |> Option.forall (fun t -> s.RecordedAt >= t))

            let results = ShadowReport.evaluate ShadowReport.defaults rows misses samples

            { Exit = if ShadowReport.passes results then 0 else 1
              Stdout =
                if a.Json then
                    JsonSerializer.Serialize(
                        { Project = project
                          Rows = rows.Length
                          Passes = ShadowReport.passes results
                          Bars = results },
                        JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)
                    )
                    + "\n"
                else
                    ShadowReport.render results rows
              Stderr = "" }

/// `--diff`'s changed spans and a name for what was sampled (`diff:<sha256 prefix>`), or
/// (`None`, "") without one; `Error` naming the file when it cannot be read.
let private changeOf (cwd: string) (diff: string option) =
    match diff with
    | None -> Ok(None, "")
    | Some file ->
        let path = Path.GetFullPath(file, cwd)

        if File.Exists path then
            let text = File.ReadAllText path

            let hash =
                Convert
                    .ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes text))
                    .Substring(0, 16)
                    .ToLowerInvariant()

            Ok(Some(Mutation.changedSpans text), "diff:" + hash)
        else
            Error $"--diff: no file at %s{path}"

/// Store every sample of `report` under `project` in the store at `db`, when one is given.
let private storeSamples (cwd: string) (db: string option) (project: string) (treeHash: string) report =
    match db with
    | None -> Ok report
    | Some db ->
        try
            using (TraceStore.Store.Open(Path.GetFullPath(db, cwd))) (fun store ->
                for s in Mutation.toSamples project DateTimeOffset.UtcNow treeHash report do
                    store.RecordMutationSample s)

            Ok report
        with e ->
            Error $"--db %s{db}: %s{e.Message}"

/// The index `--index` names, checked read-only first (`unreadableIndex`): `None` without the
/// flag, which judges mutants by probe.
let private indexOf (cwd: string) (repoRoot: string) (path: string option) =
    match path with
    | None -> Ok None
    | Some p ->
        let full = Path.GetFullPath(p, cwd)

        match unreadableIndex full with
        | Some why -> Error $"--index: %s{why}"
        | None ->
            Ok(
                Some
                    { Mutation.Index.Symbols =
                        TestPrune.Ports.toSymbolStore (
                            TestPrune.Database.Database.create (full, TestPrune.Domain.WalkPolicy.FollowAll)
                        )
                      Mutation.Index.Root = repoRoot }
            )

/// What `--judge` asks each mutant to be judged against: without it, by symbol with an index
/// and by probe without one. A symbol or static judgement reads the index, and only a static
/// one takes `--always-class`.
let private judgeOf (index: Mutation.Index option) (a: MeasureArgs) : Result<Mutation.Judge, string> =
    let judge =
        match a.Judge, index with
        | None, None
        | Some Probe, _ -> Ok Mutation.JudgeByProbe
        | None, Some ix
        | Some Symbol, Some ix -> Ok(Mutation.JudgeBySymbol ix)
        | Some Static, Some ix -> Ok(Mutation.JudgeByStatic(ix, a.AlwaysClasses))
        | Some Symbol, None -> Error "--judge symbol needs --index"
        | Some Static, None -> Error "--judge static needs --index"

    match judge with
    | Ok(Mutation.JudgeByStatic _) -> judge
    | Ok _ when not a.AlwaysClasses.IsEmpty -> Error "--always-class needs --judge static"
    | _ -> judge

/// Store a census's gaps (`FileCensus.gaps`) under `project` in the trace store at `db`, when
/// one is given, replacing the project's earlier ones. R7 reads them from there.
let private storeGaps (cwd: string) (db: string option) (project: string) (report: FileCensus.FileCensusReport) =
    match db with
    | None -> Ok report
    | Some db ->
        try
            using (TraceStore.Store.Open(Path.GetFullPath(db, cwd))) (fun store ->
                store.RecordFileGaps(project, FileCensus.gaps report))

            Ok report
        with e ->
            Error $"--db %s{db}: %s{e.Message}"

/// The usage of the index verb.
let indexUsage =
    "usage: test-prune-traces index\n"
    + "  builds the repository, then its symbol index .test-prune.db at the root, for --index\n"
    + "  exit 0 when the index is complete, 1 when it is not, 2 on a usage error or outside a repository"

/// The index writes its progress to stderr as it goes, so the outcome carries only its code.
let private index (build: string -> int) (cwd: string) (args: string list) : Outcome =
    match args, TestPrune.Indexing.findRepoRoot cwd with
    | [ "--help" ], _ ->
        { Exit = 0
          Stdout = indexUsage + "\n"
          Stderr = "" }
    | other :: _, _ -> fail 2 $"unknown argument %s{other}\n%s{indexUsage}"
    | [], None -> fail 2 $"%s{cwd} is not in a jj or git repository\n%s{indexUsage}"
    | [], Some root ->
        { Exit = build root
          Stdout = ""
          Stderr = "" }

/// Runs a verb against `cwd` with the given measurements, returning its output rather
/// than printing it.
let runWith (m: Measures) (cwd: string) (args: string list) : Outcome =
    match args with
    | "index" :: rest -> index m.Index cwd rest
    | "census" :: rest -> census cwd rest
    | "recall" :: rest -> recall cwd rest
    | "audit" :: rest ->
        measure
            cwd
            auditUsage
            [ "--sample"; "--seed" ]
            rest
            (fun req a -> m.Audit req a.AppArgs a.Sample a.Seed (TimeSpan.FromMinutes a.TimeoutMin))
            Audit.passes
            Audit.render
            box
    | "overhead" :: rest ->
        measure
            cwd
            overheadUsage
            [ "--reps" ]
            rest
            (fun req a -> m.Overhead req a.AppArgs a.Reps (TimeSpan.FromMinutes a.TimeoutMin))
            Overhead.passes
            Overhead.render
            box
    | "file-census" :: rest ->
        measure
            cwd
            fileCensusUsage
            [ "--db"; "--project" ]
            rest
            (fun req a ->
                m.FileCensus req a.AppArgs (TimeSpan.FromMinutes a.TimeoutMin)
                |> Result.bind (storeGaps cwd a.Db (a.Project |> Option.defaultValue req.TestProject)))
            FileCensus.passes
            FileCensus.render
            box
    | "shadow-report" :: rest -> shadowReport cwd rest
    | "mutate" :: rest ->
        measure
            cwd
            mutateUsage
            [ "--samples"
              "--union-samples"
              "--seed"
              "--only"
              "--include"
              "--judge"
              "--always-class"
              "--diff"
              "--db"
              "--project"
              "--index" ]
            rest
            (fun req a ->
                indexOf cwd req.RepoRoot a.IndexPath
                |> Result.bind (fun index -> judgeOf index a)
                |> Result.bind (fun judge ->
                    changeOf cwd a.Diff
                    |> Result.bind (fun (changed, treeHash) ->
                        m.Mutate
                            req
                            a.AppArgs
                            a.Samples
                            a.UnionSamples
                            a.Seed
                            a.Only
                            a.Includes
                            changed
                            (TimeSpan.FromMinutes a.TimeoutMin)
                            judge
                        |> Result.bind (
                            storeSamples cwd a.Db (a.Project |> Option.defaultValue req.TestProject) treeHash
                        ))))
            Mutation.passes
            Mutation.render
            (Mutation.toJson >> box)
    | _ -> fail 2 usage

/// Runs a verb against `cwd`, returning its output rather than printing it.
let run (cwd: string) (args: string list) : Outcome = runWith measures cwd args

/// Dispatches a verb; prints the usage and returns 2 for an unknown one.
[<EntryPoint>]
let main (argv: string array) =
    let o = run Environment.CurrentDirectory (List.ofArray argv)
    Console.Out.Write o.Stdout
    Console.Error.Write o.Stderr
    o.Exit

module TestPrune.Database

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text.Json
open Microsoft.Data.Sqlite
open TestPrune.AstAnalyzer

let private schema =
    """
    CREATE TABLE IF NOT EXISTS symbols (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        full_name TEXT NOT NULL UNIQUE,
        kind TEXT NOT NULL,
        is_extern INTEGER NOT NULL DEFAULT 0,
        extern_file TEXT,
        parent_symbol_id INTEGER REFERENCES symbols(id) ON DELETE SET NULL,
        CONSTRAINT symbols_full_name_is_qualified
            CHECK (kind = 'Module' OR full_name LIKE '%.%')
    );

    CREATE TABLE IF NOT EXISTS symbol_occurrences (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        symbol_id INTEGER NOT NULL REFERENCES symbols(id) ON DELETE CASCADE,
        source_file TEXT NOT NULL,
        line_start INTEGER NOT NULL,
        line_end INTEGER NOT NULL,
        content_hash TEXT NOT NULL DEFAULT '',
        indexed_at TEXT NOT NULL,
        UNIQUE (symbol_id, source_file)
    );

    CREATE TABLE IF NOT EXISTS source_files (
        id INTEGER PRIMARY KEY,
        path TEXT NOT NULL UNIQUE
    );

    CREATE TABLE IF NOT EXISTS dependencies (
        from_symbol_id INTEGER NOT NULL REFERENCES symbols(id) ON DELETE CASCADE,
        to_symbol_id INTEGER NOT NULL REFERENCES symbols(id) ON DELETE CASCADE,
        dep_kind TEXT NOT NULL,
        source TEXT NOT NULL DEFAULT 'core',
        source_file_id INTEGER NOT NULL REFERENCES source_files(id),
        PRIMARY KEY (from_symbol_id, to_symbol_id, dep_kind, source_file_id)
    );

    CREATE TABLE IF NOT EXISTS test_methods (
        symbol_id INTEGER PRIMARY KEY REFERENCES symbols(id) ON DELETE CASCADE,
        test_project TEXT NOT NULL,
        test_class TEXT NOT NULL,
        test_method TEXT NOT NULL,
        source_file TEXT NOT NULL
    );

    CREATE TABLE IF NOT EXISTS project_keys (
        project_name TEXT PRIMARY KEY,
        key TEXT NOT NULL
    );

    CREATE TABLE IF NOT EXISTS file_keys (
        source_file TEXT PRIMARY KEY,
        key TEXT NOT NULL
    );

    CREATE TABLE IF NOT EXISTS index_metadata (
        key TEXT PRIMARY KEY,
        value TEXT NOT NULL
    );

    CREATE TABLE IF NOT EXISTS analysis_events (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        run_id TEXT NOT NULL,
        timestamp TEXT NOT NULL,
        event_type TEXT NOT NULL,
        event_data TEXT NOT NULL
    );

    CREATE TABLE IF NOT EXISTS symbol_attributes (
        symbol_id INTEGER NOT NULL REFERENCES symbols(id) ON DELETE CASCADE,
        attribute_name TEXT NOT NULL,
        args_json TEXT NOT NULL DEFAULT '[]',
        source_file TEXT NOT NULL,
        PRIMARY KEY (symbol_id, attribute_name, args_json, source_file)
    );

    CREATE TABLE IF NOT EXISTS coverage_points (
        occurrence_id INTEGER NOT NULL REFERENCES symbol_occurrences(id) ON DELETE CASCADE,
        line_offset INTEGER NOT NULL,
        kind TEXT NOT NULL DEFAULT 'line',
        hits INTEGER NOT NULL DEFAULT 0,
        PRIMARY KEY (occurrence_id, line_offset, kind)
    );

    CREATE TABLE IF NOT EXISTS runtime_coverage (
        test_project TEXT NOT NULL,
        source_file TEXT NOT NULL,
        PRIMARY KEY (test_project, source_file)
    );

    CREATE TABLE IF NOT EXISTS runtime_coverage_baselines (
        test_project TEXT PRIMARY KEY,
        run_id TEXT NOT NULL,
        observed_at TEXT NOT NULL
    );

    CREATE INDEX IF NOT EXISTS idx_occurrences_by_file ON symbol_occurrences (source_file, line_start);
    CREATE INDEX IF NOT EXISTS idx_occurrences_by_symbol ON symbol_occurrences (symbol_id);
    CREATE INDEX IF NOT EXISTS idx_deps_by_file ON dependencies (source_file_id);
    CREATE INDEX IF NOT EXISTS idx_test_methods_by_file ON test_methods (source_file);
    CREATE INDEX IF NOT EXISTS idx_symbol_attrs_by_file ON symbol_attributes (source_file);
    CREATE INDEX IF NOT EXISTS idx_symbols_by_parent ON symbols (parent_symbol_id);
    CREATE INDEX IF NOT EXISTS idx_deps_to ON dependencies (to_symbol_id, from_symbol_id);
    CREATE INDEX IF NOT EXISTS idx_events_run_id ON analysis_events(run_id);
    CREATE INDEX IF NOT EXISTS idx_events_type ON analysis_events(event_type);
    CREATE INDEX IF NOT EXISTS idx_symbol_attrs_by_symbol ON symbol_attributes (symbol_id);
    CREATE INDEX IF NOT EXISTS idx_coverage_by_occurrence ON coverage_points (occurrence_id);
    CREATE INDEX IF NOT EXISTS idx_runtime_coverage_by_file ON runtime_coverage (source_file);
    """

let private symbolKindToString (kind: SymbolKind) =
    match kind with
    | Function -> "Function"
    | Type -> "Type"
    | DuCase -> "DuCase"
    | Module -> "Module"
    | Value -> "Value"
    | Property -> "Property"
    | ExternRef -> "ExternRef"

let private stringToSymbolKind (warned: HashSet<string>) (s: string) =
    match s with
    | "Function" -> Function
    | "Type" -> Type
    | "DuCase" -> DuCase
    | "Module" -> Module
    | "Value" -> Value
    | "Property" -> Property
    | "ExternRef" -> ExternRef
    | unknown ->
        if warned.Add($"SymbolKind:%s{unknown}") then
            eprintfn $"Warning: unknown SymbolKind '%s{unknown}' in database, defaulting to Value"

        Value

let private depKindToString =
    function
    | Calls -> "calls"
    | UsesType -> "uses_type"
    | PatternMatches -> "pattern_matches"
    | References -> "references"
    | SharedState -> "shared_state"
    | SharedLiteral -> "shared_literal"
    | StaticInit -> "static_init"

let private stringToDepKind (warned: HashSet<string>) =
    function
    | "calls" -> Calls
    | "uses_type" -> UsesType
    | "pattern_matches" -> PatternMatches
    | "references" -> References
    | "shared_state" -> SharedState
    | "shared_literal" -> SharedLiteral
    | "static_init" -> StaticInit
    | unknown ->
        if warned.Add($"DependencyKind:%s{unknown}") then
            eprintfn $"Warning: unknown DependencyKind '%s{unknown}' in database, defaulting to References"

        References

let private readAll (reader: SqliteDataReader) (f: SqliteDataReader -> 'T) : 'T list =
    let mutable results = []

    while reader.Read() do
        results <- f reader :: results

    results |> List.rev

/// A `TestMethodInfo` from four consecutive columns starting at `offset`: symbol full name,
/// test project, test class, test method.
let private readTestMethodAt (offset: int) (r: SqliteDataReader) : TestMethodInfo =
    { SymbolFullName = r.GetString(offset)
      TestProject = r.GetString(offset + 1)
      TestClass = r.GetString(offset + 2)
      TestMethod = r.GetString(offset + 3) }

/// A `SymbolInfo` from the columns full_name, kind, source_file, line_start, line_end,
/// content_hash, is_extern, in that order.
let private readSymbol (warnedUnknownKinds: HashSet<string>) (r: SqliteDataReader) : SymbolInfo =
    { FullName = r.GetString(0)
      Kind = stringToSymbolKind warnedUnknownKinds (r.GetString(1))
      Location =
        SymbolLocation.ofRow (r.GetString(2)) (r.GetInt32(3)) (r.GetInt32(4)) (r.GetString(5)) (r.GetInt32(6) = 1) }

/// The right-hand side of an `IN (...)` membership test over a caller-supplied set of
/// names, as a subquery over ONE bound parameter carrying the whole set as a JSON array.
/// Pair it with `bindNameSetNamed` under the same prefix.
///
/// The obvious spelling — `IN (@p0, @p1, ..., @pN)` — spends one SQLite HOST PARAMETER
/// per name, and SQLite caps those per prepared statement at `SQLITE_MAX_VARIABLE_NUMBER`:
/// 32766 in the `SQLitePCLRaw.lib.e_sqlite3` build this package pins, which is not a number
/// to take on faith — `SELECT sqlite_compileoption_get(n)` reports it, and
/// `SqliteVariableLimitTests` reads it back from the loaded library rather than asserting a
/// remembered constant. Every such query therefore carried a ceiling set by REPOSITORY SIZE
/// rather than by anything its caller could see, which is exactly why it survived: the
/// impact-filtered path passes a handful of changed symbols, and only a full unfiltered
/// pass passes the whole graph. One over a 64,913-symbol index did, and the flush died with
/// `SQLite Error 1: 'too many SQL variables'`.
///
/// One parameter per SET rather than per name removes the ceiling by construction: no list
/// length changes the parameter count, so there is no longer a length at which these
/// queries begin to fail. Chunking would have raised the ceiling without removing it.
///
/// This is not a performance trade either way; see
/// `docs/adr/0003-name-sets-travel-as-one-json-parameter.md` for the measurement and for
/// the per-connection temp table that was the other candidate.
///
/// The prefix exists so one command can carry two independent sets without their parameter
/// names colliding.
let private nameSetNamed (prefix: string) =
    $"SELECT value FROM json_each(@%s{prefix})"

let private bindNameSetNamed (prefix: string) (cmd: SqliteCommand) (names: 'T list) =
    cmd.Parameters.AddWithValue($"@%s{prefix}", JsonSerializer.Serialize names)
    |> ignore

/// The default-prefix pair. A command needing two independent sets uses
/// `nameSetNamed`/`bindNameSetNamed` with distinct prefixes instead.
let private nameSet = nameSetNamed "p"

let private bindNameSet (cmd: SqliteCommand) (names: string list) = bindNameSetNamed "p" cmd names

/// The `source_files` id of each of `paths`, storing the paths not yet stored. An edge
/// names its owner file by this id; the path text lives once, here. A path's row is never
/// deleted, so its id is stable for the life of the index: a file that loses all its edges
/// keeps one small row, and a schema rebuild starts the table afresh.
let private internSourceFiles
    (conn: SqliteConnection)
    (txn: SqliteTransaction)
    (paths: string list)
    : IReadOnlyDictionary<string, int64> =
    let paths = List.distinct paths

    use insert = conn.CreateCommand()
    insert.Transaction <- txn
    insert.CommandText <- $"INSERT OR IGNORE INTO source_files (path) %s{nameSet}"
    bindNameSet insert paths
    insert.ExecuteNonQuery() |> ignore

    use select = conn.CreateCommand()
    select.Transaction <- txn
    select.CommandText <- $"SELECT path, id FROM source_files WHERE path IN (%s{nameSet})"
    bindNameSet select paths
    use reader = select.ExecuteReader()
    let ids = Dictionary<string, int64>()

    while reader.Read() do
        ids[reader.GetString 0] <- reader.GetInt64 1

    ids

/// `WHERE` text matching the edges owned by any file in the bound name set.
let private ownedByAnyOf =
    $"source_file_id IN (SELECT id FROM source_files WHERE path IN (%s{nameSet}))"

/// Run `sql` on `conn` for its effect.
let private execute (conn: SqliteConnection) (sql: string) =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    cmd.ExecuteNonQuery() |> ignore

/// Run `sql` on `conn` and read the integer it selects.
let private scalarInt64 (conn: SqliteConnection) (sql: string) : int64 =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    cmd.ExecuteScalar() :?> int64

let private readUserVersion (conn: SqliteConnection) : int =
    scalarInt64 conn "PRAGMA user_version;" |> int

/// How long a connection waits on a lock another connection holds before the statement
/// fails with `SQLITE_BUSY` ("database is locked"). Set explicitly on every connection this
/// module opens (Microsoft.Data.Sqlite's `Default Timeout`, which bounds its busy retry), so
/// the bound is a named fact rather than the library default, and a write that runs out of
/// it raises `DatabaseBusyException` naming it.
let BusyTimeout = TimeSpan.FromSeconds 30.0

/// A write refused because another connection held `dbPath`'s lock for the whole of
/// `busyTimeout` (`BusyTimeout` unless the caller chose another bound). It IS the
/// `SqliteException` SQLite raised, with the same error codes, so a caller that catches a
/// lock by `SqliteErrorCode` still does; only the message says more.
type DatabaseBusyException(dbPath: string, busyTimeout: TimeSpan, cause: SqliteException) =
    inherit
        SqliteException(
            $"%s{dbPath} stayed locked by another connection for the whole %g{busyTimeout.TotalSeconds}s busy timeout, so the write was refused (%s{cause.Message}).",
            cause.SqliteErrorCode,
            cause.SqliteExtendedErrorCode
        )

    /// The database whose lock was held.
    member _.DbPath = dbPath

    /// The bound the write waited for before giving up.
    member _.BusyTimeout = busyTimeout

/// Run `write` against `dbPath`, re-raising a lock it waited out (`SQLITE_BUSY` 5,
/// `SQLITE_LOCKED` 6) as `DatabaseBusyException` naming the database and `busyTimeout`.
/// Every other failure passes through untouched.
let private namingBusy (dbPath: string) (busyTimeout: TimeSpan) (write: unit -> 'T) : 'T =
    try
        write ()
    with :? SqliteException as busy when busy.SqliteErrorCode = 5 || busy.SqliteErrorCode = 6 ->
        raise (DatabaseBusyException(dbPath, busyTimeout, busy))

/// Open a connection to `dbPath` (WAL, foreign keys on) whose statements wait
/// `busyTimeout` on a lock another connection holds. The bound is set on the connection,
/// not in its connection string, so the string (Microsoft.Data.Sqlite's pool key) stays
/// `Data Source=<path>` and a caller clearing that pool still reaches these connections.
let private openConnectionWaiting (busyTimeout: TimeSpan) (dbPath: string) =
    let conn = new SqliteConnection($"Data Source=%s{dbPath}")
    conn.DefaultTimeout <- int (Math.Ceiling busyTimeout.TotalSeconds)

    try
        conn.Open()
        execute conn "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;"
        conn
    with _ ->
        conn.Dispose()
        reraise ()

/// Increment this whenever the schema changes in a backwards-incompatible way.
/// An OLDER file has its core tables dropped and recreated in place (`rebuildCoreTables`);
/// a NEWER one (written by a later TestPrune.Core) is refused with `SchemaNewerThanConsumerException` before any DDL.
///
/// Every added column or table needs a bump: `CREATE TABLE IF NOT EXISTS` does not
/// migrate an existing table, so without one a stale DB survives open and throws
/// "no such column"/"no such table" on the first write. A recreate loses nothing
/// durable — the index is regenerated on the next scan.
///
/// v1..v2 — pre-extern cross-project schema
/// v3     — ExternRef + extern symbols (2.0.0)
/// v4     — `dependencies.source`, `symbol_attributes`, `symbols.is_extern` (3.0.0)
/// v5     — `symbols.parent_symbol_id` (self-referential nullable FK) for aggregate-type
///          invalidation: a change to any member of a type lifts the "changed" set to
///          include the type and its sibling members, so tests that touched any part of
///          the type are selected.
/// v6     — `coverage_points` table, keyed by `(symbol_id, line_offset)` so coverage
///          survives source edits: a moved symbol's coverage follows via the derived
///          `line_start + line_offset`, a changed symbol's coverage is purged.
/// v7     — nullable `route_handlers.handler_function`, scoping route edges to the
///          specific handler function serving each route instead of the whole file.
/// v8     — removed `route_handlers` from the core schema. HTTP routes are not a core
///          concept: the table (and the `RouteHandlerEntry` type that shaped it) belong
///          to TestPrune.Falco, which owns them through the `PluginStore` seam
///          (`Ports.toPluginStore`). A v7 DB is still readable by this schema, but the
///          bump keeps `user_version` an honest description of what core manages, and
///          the recreate is free: the plugin re-creates and re-seeds its table.
/// v9     — `CHECK (kind = 'Module' OR full_name LIKE '%.%')` on `symbols`. An
///          unqualified `full_name` is never a real symbol, and because `full_name` is
///          UNIQUE with `ON CONFLICT DO UPDATE`, every same-named thing in the repo
///          UPSERTs onto that ONE row: a single row named `name` acquired 413 dependents
///          and selected 2,837 tests per run. SQLite has no `ALTER TABLE ADD
///          CONSTRAINT`, so the constraint can only arrive by rebuilding the table.
///
///          `kind = 'Module'` is scoping the constraint needs, not a loophole: a
///          top-level single-segment module (`module Alpha`) has NO qualifier to have —
///          FCS reports its `FullName` as `Alpha` — so an unconditional constraint would
///          hard-fail indexing on any project containing one. That is the ONLY
///          unqualified category.
/// v10    — no schema text change; a REBUILD, because v9 shipped the constraint inert and
///          the rows it should have rejected are still in every v9 database.
///
///          v9's extern placeholder pass chose a kind from the shape of the string — no
///          dot, therefore a module — so every unqualified name was relabelled into the
///          one kind the CHECK exempts and no input could fail it. Measured on a v9 index
///          of a ~9,300-test repo: 32 such rows, all `Module`, all computation-expression
///          query keywords (`where` with 451 direct dependents reaching 1,828 test
///          methods, `select` 337/1,826, `entity`, `set`, `take`, `orderBy`, …).
///
///          Two changes retire them. `AstAnalyzer.qualifyThroughDeclaringEntity` names a
///          custom operation after the member it resolves to (`SqlHydra.Query...Where`,
///          the name the definition side already records) instead of after the keyword,
///          and the placeholder pass now takes `Module` only on evidence that FCS
///          classified that name as a module. Neither reaches an existing row: an extern
///          row's `source_file` is never in a re-indexed set, so orphan cleanup cannot
///          collect it and the junk would outlive the fix in place. The recreate is what
///          removes it.
/// v11    — `SharedLiteral` dependency edges and their synthetic literal nodes. Existing
///          files may otherwise remain cache hits forever, leaving the new graph edges
///          absent even though the executable understands them. Rebuilding guarantees
///          that every indexed file was analyzed under the same literal-edge semantics.
/// v12    — project-attributed runtime coverage. `coverage_points` deliberately merges
///          every report into a run-independent high-water mark and therefore cannot
///          answer which test project executed a file. The two runtime-coverage tables
///          retain that provenance plus the last complete baseline run per project.
/// v13    — durable index-attempt metadata. Selection must remain fail-closed across
///          failed, crashed, or concurrent indexing attempts, so older caches are
///          recreated before the completion protocol is used.
/// v14    — `symbol_occurrences`: a symbol is ONE row with one source occurrence per
///          declaring file. A `.fsi` declaration and its `.fs` implementation share one
///          compiler identity, and a single `source_file`/`content_hash` per row made the
///          last-indexed file overwrite the other. Occurrences carry the location and
///          hash; dependencies, test methods and attributes carry the `source_file` that
///          contributed them, so re-indexing one file replaces only that file's facts;
///          coverage points belong to the occurrence whose lines they were measured on.
///          See ADR 0004, which supersedes ADR 0002's synthetic signature nodes.
/// v15    — extension edges are owned by their extension (`extensionEdgeOwner`) and
///          replaced whole on every refresh (`ReplaceExtensionEdges`). Earlier hosts wrote
///          them through `RebuildProjects` as `ExternSourceFile` rows that nothing ever
///          deleted, so an existing index holds whatever mix of edges its build history
///          left behind. The recreate drops those rows; the next refresh writes the
///          current set.
/// v16    — no schema text change; a REBUILD, because stored content hashes changed
///          meaning. A Type's hash now covers only its header — the definition with each
///          union case and member replaced by its name — and a union case's covers its
///          own attributes and payload rather than the line its name is on. A file not
///          re-indexed would otherwise keep old-style hashes, and its first edit would
///          report every type in it as modified and purge their coverage.
/// v17    — no schema text change; a REBUILD, because stored NAMES changed meaning. A
///          type rooted in the global namespace, with its members and union cases, is
///          now named under `AstAnalyzer.GlobalNamespaceQualifier` (`<global>.StartupHook`,
///          `<global>.StartupHook.Initialize`). Its bare type name was rejected by
///          `symbols_full_name_is_qualified`, failing the flush that defined it, but its
///          members' and cases' names were already qualified (`StartupHook.Initialize`)
///          and could be stored by any other flush that referenced them — an extern
///          placeholder, and the edges to it. A file not re-indexed would keep edges to
///          that old name, which the renamed definition no longer reaches, so a change
///          to the type would silently not select its tests.
/// v18    — no schema text change; a REBUILD, because the graph gained symbols and edges
///          an unchanged file would never get. An F# `exception` declaration is now a
///          `Type` symbol hashed over its header (name and fields; its members apart), and
///          every `raise`/match of it is an edge to it. Before, it was not indexed at all,
///          so a file not re-indexed would keep no edge to an exception it raises, and a
///          change to the exception's fields would silently not select its tests.
/// v19    — no schema text change; a REBUILD. Inline members carry the TestPrune.Inline
///          attribute. A file not re-indexed would keep none, so its inline members would
///          look like ordinary ones to every reader of the attribute index.
/// v20    — no schema text change; a REBUILD, because stored names and hashes changed
///          meaning for generic types. A case of a generic union is named under the
///          union's own name (`M.Lookup`1.Found`), not FCS's display form
///          (`M.Lookup<_>.Found`), which neither the union's symbol nor the CLR type a
///          runtime trace records uses. And a generic type's hash now covers its header;
///          before, its arity-suffixed name matched no declaration in the syntax tree, so
///          the hash covered only the line naming the type. A file not re-indexed would
///          keep the old case names, the edges to them, and header hashes that miss edits.
/// v21    — `dependencies.source_file` (TEXT) became `source_file_id`, an integer into the
///          new `source_files` table, which holds each owner path once. The path was
///          stored three times per edge (the row, the primary-key index and
///          `idx_deps_by_file`), which made the edge tables most of the file. The
///          redundant `idx_deps_from` is gone: the primary key starts with
///          `from_symbol_id` and serves the same lookups.
/// v22    — no schema text change; a REBUILD, because stored hashes changed meaning for
///          properties. A property declared with `with get`/`and set` or as `member val`
///          now hashes its whole text, and is cut out of its type's header like a method.
///          Before, its hash covered only the line naming it, so an edit to an accessor
///          body or initializer below that line changed no property hash. A file not
///          re-indexed would keep those one-line hashes.
/// v23    — no schema text change; a REBUILD, because `symbol_attributes.args_json` is now
///          written by a JSON writer (`AttributeArgs`). It was assembled by hand with no
///          escaping, so an argument holding a backslash or a quote stored a payload no
///          reader could parse, and its `DependsOnFile` declaration seeded nothing. A file
///          not re-indexed would keep those payloads, which selection now reports as
///          unreadable and answers by running everything.
/// v24    — `symbols.extern_file`: the repository file that declares an extern symbol
///          (a `DllImport`), NULL for a placeholder. The symbol was stored as a bare
///          extern row and read back at `ExternSourceFile`, while the in-memory store kept
///          its real file, so dead-code analysis saw different inputs per store.
/// v25    — no schema text change; a REBUILD, because stored test identities changed. A test
///          name holding a `.` was cut at its last dot (``.fshw.json loads`` was indexed as
///          `json loads`` `), and a class name holding a CLR-reserved character (`,` `+` `&`
///          `*` `[` `]` `\`) was stored unescaped, so its `--filter-class` ran no test. A
///          file not re-indexed would keep those names (AUTOMATION-1496).
/// v26    — no schema text change; a REBUILD, because stored test identities changed. A test
///          declared on an abstract base class was stored under the base class, which xUnit
///          never runs, so its `--filter-class` ran no test; it is now stored once per
///          concrete class that inherits it. A file not re-indexed would keep the base row
///          and lack the derived ones (AUTOMATION-1569).
/// v27    — no schema text change; a REBUILD, because the graph gained edges an unchanged file
///          would never get. A module-level value now has a `static_init` edge to the other
///          values of its file, whose one static initializer the first read of any of them
///          runs (AUTOMATION-1733). A file not re-indexed would keep none, so a change to a type
///          one of its values constructs would not select the readers of the file's other
///          values.
/// v28    — no schema text change; a REBUILD, because stored hashes changed meaning and the
///          graph gained symbols and edges an unchanged file would never get. Overloads
///          share one hash of all their bodies, a pattern `let` is indexed under each name it
///          binds, and each module has a scope symbol (`AstAnalyzer.SyntheticScopePrefix`)
///          for its `open`s, `do`s and attributes, which its definitions depend on
///          (AUTOMATION-1572). A file not re-indexed would report no edit to any of these.
///
/// A `SchemaVersion` bump rebuilds the tables core's DDL creates and nothing else
/// (FsHotWatch ADR-059 §5). Every other table in the file (a plugin's, a host's such as FsHotWatch's)
/// keeps its rows, except those its own foreign keys cascade from the dropped core rows:
/// core ids are renumbered by a rebuild, so a row keyed on one is not kept pointing at a
/// stranger. Only when that rebuild cannot run (a non-core table's foreign key forbids
/// the drop) is the file deleted, so a plugin store must still issue its own
/// `CREATE TABLE IF NOT EXISTS` before every use (see `Ports.PluginStore`).
///
/// Public so external read-only consumers (e.g. FsHotWatch's `fshw dead-code`) can probe
/// a live DB's `PRAGMA user_version` for compatibility BEFORE opening via
/// `Database.create`, whose recreate-on-older would wipe a daemon's symbol graph. A
/// consumer hardcoding this value instead would have its protection silently invert on
/// the next bump: an old-version DB would pass the stale probe and then be recreated by
/// the newer open path. A consumer that only needs its own plugin table needs no probe:
/// `Ports.pluginStoreAt` opens the file without core's version check or DDL.
[<Literal>]
let SchemaVersion = 28

/// The `source_files.path` that owns the edges an extension contributes
/// (see `Database.ReplaceExtensionEdges`). The leading underscore keeps it out of the
/// space of repo-relative paths, like `AstAnalyzer.ExternSourceFile`.
let extensionEdgeOwner (extensionName: string) = $"_extension:%s{extensionName}"


/// The TestPrune.Core package version this process links, for the schema-skew message: a
/// consumer reading "upgrade TestPrune.Core" needs to know which one it is running. The
/// assembly version is the package's `<Version>` with a fourth `.0`, so its first three
/// fields are the package version.
let private packageVersion =
    System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString(3)

/// Raised by `Database.create` when the file at `dbPath` carries a `PRAGMA user_version`
/// above this TestPrune.Core's `SchemaVersion`: a newer TestPrune.Core wrote it. This
/// version's DDL was written against an older schema, so it is never run against such a
/// file (`CREATE ... IF NOT EXISTS` fails outright once the newer schema has moved a
/// column the older DDL indexes), and the file is left exactly as it was found. The
/// remedy is on the consumer's side, so the message names both versions and the package
/// to upgrade.
exception SchemaNewerThanConsumerException of dbPath: string * foundVersion: int * supportedVersion: int with
    override this.Message =
        $"%s{this.dbPath} was written by TestPrune.Core schema v%d{this.foundVersion}; "
        + $"this TestPrune.Core (%s{packageVersion}) supports schema v%d{this.supportedVersion} and did not open it. "
        + $"Upgrade TestPrune.Core to the release that introduced schema v%d{this.foundVersion}, or newer: "
        + $"the TestPrune.Core CHANGELOG names it under \"SchemaVersion %d{this.foundVersion - 1} -> %d{this.foundVersion}\"."

/// Delete the SQLite database file at `dbPath` along with its WAL mode
/// sidecars (`-wal`, `-shm`). Deleting only the main file leaves stale
/// sidecars that a later SQLite connection may attempt to "recover"
/// against a freshly-created empty DB, producing a 0-byte main DB with
/// no tables. Consumers recovering from schema drift should call this,
/// not `File.Delete` directly.
let deleteCacheFiles (dbPath: string) =
    if File.Exists(dbPath) then
        File.Delete(dbPath)

    for ext in [ "-wal"; "-shm" ] do
        let p = dbPath + ext

        if File.Exists(p) then
            File.Delete(p)

let private hasUserTables (conn: SqliteConnection) =
    scalarInt64 conn "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';" > 0L

/// The tables core's `schema` creates, in the order it creates them. A table is core's
/// because this DDL creates it, so the list cannot drift from the schema. Parents precede
/// the tables that reference them, so dropping in reverse never trips a core foreign key.
let private coreTables =
    Text.RegularExpressions.Regex.Matches(schema, @"CREATE TABLE IF NOT EXISTS (\w+)")
    |> Seq.map (fun m -> m.Groups[1].Value)
    |> List.ofSeq

/// Drop and recreate core's tables in `conn`'s file, in one transaction, and stamp
/// `SchemaVersion`; every other table is kept (see `SchemaVersion`). Foreign keys are on,
/// so a kept table's own `ON DELETE` actions run against the dropped core rows. `Error`
/// when SQLite refuses the drop (a kept table's NO ACTION key still points at a core
/// row); the transaction is rolled back and the file is exactly as it was found.
let private rebuildCoreTables (conn: SqliteConnection) : Result<unit, SqliteException> =
    execute conn "BEGIN IMMEDIATE;"

    try
        // Another process may have rebuilt the file between the version read and this
        // write lock; a second rebuild would only throw its fresh index away.
        if readUserVersion conn < SchemaVersion then
            for table in List.rev coreTables do
                execute conn $"DROP TABLE IF EXISTS \"%s{table}\";"

            execute conn schema
            execute conn $"PRAGMA user_version = %d{SchemaVersion};"

        execute conn "COMMIT;"
        Ok()
    // `BEGIN IMMEDIATE` (outside this `try`) is where a lock another connection holds
    // surfaces; once it is held, a WAL-mode writer has nothing left to wait on.
    with :? SqliteException as ex ->
        execute conn "ROLLBACK;"
        Error ex

/// Open a connection, rebuilding core's tables in place if the schema is older than this
/// version's (`rebuildCoreTables`; the file is deleted and recreated only when that is
/// refused), and refusing the file if newer. Returns `(connection, wasFresh)`; see
/// `Database.WasRecreated` for what `wasFresh` obliges a caller with a derived cache to do.
let private openCheckedConnection (busyTimeout: TimeSpan) (dbPath: string) : SqliteConnection * bool =
    let openConnection = openConnectionWaiting busyTimeout

    if File.Exists(dbPath) then
        let conn = openConnection dbPath
        let version = readUserVersion conn

        let release () =
            SqliteConnection.ClearPool(conn)
            conn.Dispose()

        // `version > SchemaVersion` means a NEWER TestPrune.Core wrote this DB. This
        // version must neither delete it (a consumer's build tool pinned behind a daemon
        // would wipe the daemon's index before every run) nor run its own DDL against it:
        // `CREATE ... IF NOT EXISTS` is a no-op only while the newer schema is a superset
        // of this one, and a schema that MOVES a column (v14 took `symbols.source_file`
        // into `symbol_occurrences`) fails this version's `CREATE INDEX` with "no such
        // column". Refuse before any DDL, naming the version to upgrade to.
        if version > SchemaVersion then
            release ()
            raise (SchemaNewerThanConsumerException(dbPath, version, SchemaVersion))

        // `user_version = 0` on a file with existing tables is a pre-versioning stale
        // DB (or one a plugin seeded first) — CREATE TABLE IF NOT EXISTS won't migrate
        // its schema, so rebuild.
        let isIncompatible =
            if version = SchemaVersion then false
            elif version = 0 then hasUserTables conn
            else true

        if isIncompatible then
            eprintfn
                $"Schema version mismatch (found v%d{version}, expected v%d{SchemaVersion}). Rebuilding the index tables; other tables are kept."

            match rebuildCoreTables conn with
            | Ok() -> (conn, true)
            | Error refused ->
                eprintfn $"The in-place rebuild was refused (%s{refused.Message}). Recreating database."

                release ()
                deleteCacheFiles dbPath
                (openConnection dbPath, true)
        else
            (conn, false)
    else
        // First-ever creation: no prior symbols, so any sibling cache is stale too.
        (openConnection dbPath, true)

/// Open a connection to the cache file at `dbPath` (WAL, foreign keys on) with no
/// schema-version check and no core DDL, creating the file when it is absent. The caller
/// disposes it. This is the seam behind `Ports.pluginStoreAt`: a plugin's table has no
/// stake in core's schema, so a process that only touches its own table can open a file of
/// ANY core schema version, including one newer than this TestPrune.Core, which
/// `Database.create` refuses. Core tables are not for this connection; nothing here checks
/// that they exist or match this version.
let openPluginConnection (dbPath: string) : SqliteConnection =
    openConnectionWaiting BusyTimeout dbPath

/// SQLite-backed dependency graph storage. `policy` says which stored edges the
/// affected-test walk follows (`QueryAffectedTests`, `QueryCoveringProjectsBySeed`); every
/// other query sees every edge.
type Database internal (dbPath: string, policy: Domain.WalkPolicy, busyTimeout: TimeSpan) =
    // Every connection this instance opens waits `busyTimeout` on a lock; every write
    // that runs out of it says so (`namingBusy`).
    let openConnection = openConnectionWaiting busyTimeout
    let writing (write: unit -> 'T) : 'T = namingBusy dbPath busyTimeout write

    let warnedUnknownKinds = HashSet<string>()
    let mutable wasRecreated = false

    // Recursive graph walks this instance has run. Read by tests that pin how many walks a
    // query costs, which is the property the grouped seed query exists for.
    let mutable recursiveWalks = 0L

    // The walk's edge filter under `policy`: a conjunct on dependency row `alias`, empty
    // when the walk follows every edge, so `WalkPolicy.FollowAll` runs the historical SQL.
    let unfollowed (alias: string) =
        if policy.TestScopedSources.IsEmpty then
            ""
        else
            $"AND %s{alias}.source NOT IN (SELECT value FROM json_each(@scopedSources))"

    let bindUnfollowed (cmd: SqliteCommand) =
        if not policy.TestScopedSources.IsEmpty then
            cmd.Parameters.AddWithValue("@scopedSources", JsonSerializer.Serialize(Set.toList policy.TestScopedSources))
            |> ignore

    do
        writing (fun () ->
            let openedConn, fresh = openCheckedConnection busyTimeout dbPath
            wasRecreated <- fresh
            use conn = openedConn
            execute conn schema
            let currentVersion = readUserVersion conn

            // Stamp when the file was unversioned or just recreated. A file stamped newer
            // than `SchemaVersion` never reaches this point: `openCheckedConnection` refuses
            // it, so the marker a newer process relies on is never downgraded.
            if currentVersion < SchemaVersion then
                execute conn $"PRAGMA user_version = %d{SchemaVersion};")

    /// True when this DB had no usable prior state when opened — the file did not exist,
    /// or an incompatible schema (a `SchemaVersion` bump) forced core's tables to be
    /// rebuilt (non-core tables are kept; see `SchemaVersion`). A
    /// consumer with a sibling cache derived from this DB's symbols (e.g. an FCS check
    /// cache that decides which files to re-index) should invalidate it when this is true:
    /// the recreated DB has lost every symbol the stale cache assumes is still indexed.
    member _.WasRecreated = wasRecreated

    /// A database whose affected-test walk follows `policy`, waiting `BusyTimeout` on a lock.
    new(dbPath: string, policy: Domain.WalkPolicy) = Database(dbPath, policy, BusyTimeout)

    /// A database whose walk follows every edge (`WalkPolicy.FollowAll`).
    new(dbPath: string) = Database(dbPath, Domain.WalkPolicy.FollowAll)

    /// Create a Database instance, initializing the schema if needed. The walk follows
    /// every edge (`WalkPolicy.FollowAll`).
    // Public API: consumers call `Database.create`, and renaming it breaks every one of them.
    // fsharplint:disable-next-line MemberNames
    static member create(dbPath: string) = Database(dbPath)

    /// Create a Database instance whose affected-test walk follows `policy`.
    // Public API: consumers call `Database.create`, and renaming it breaks every one of them.
    // fsharplint:disable-next-line MemberNames
    static member create(dbPath: string, policy: Domain.WalkPolicy) = Database(dbPath, policy)

    /// `create`, with connections that wait `busyTimeout` on a lock instead of `BusyTimeout`.
    // Public API: consumers call `Database.create`, and renaming it breaks every one of them.
    // fsharplint:disable-next-line MemberNames
    static member create(dbPath: string, policy: Domain.WalkPolicy, busyTimeout: TimeSpan) =
        Database(dbPath, policy, busyTimeout)

    /// The policy `QueryAffectedTests` walks under.
    member _.WalkPolicy = policy

    /// Open a fresh connection to the cache database (WAL, foreign keys on); the caller
    /// disposes it. This is the storage seam for extensions that must persist facts core
    /// knows nothing about — data the AST cannot see and that is seeded from outside
    /// (e.g. TestPrune.Falco's HTTP route table). Reach it through `Ports.toPluginStore`
    /// (a plugin store obtained from a live `Database` has gone through the
    /// `SchemaVersion` check first) or `Ports.pluginStoreAt` (no check, no core DDL, for
    /// a process that never touches core's tables), never by constructing a connection
    /// string.
    ///
    /// A plugin owns its tables; core owns its own. A `SchemaVersion` mismatch rebuilds
    /// core's tables only and keeps the plugin's, so a plugin table survives a bump. A row
    /// keyed on a core id should declare `ON DELETE CASCADE` (or `SET NULL`): the rebuild
    /// renumbers core ids, and a NO ACTION key makes the rebuild fall back to deleting the
    /// file. A plugin must still issue idempotent `CREATE TABLE IF NOT EXISTS` DDL before
    /// every use: the file may be absent, freshly created, or deleted by that fallback.
    member _.OpenConnection() : SqliteConnection = openConnection dbPath

    /// Capture the literal nodes that point at changed production symbols in the
    /// currently persisted graph. Call this before replacing those symbols with a
    /// fresh analysis, then include the returned names in the subsequent impact query.
    ///
    /// A message edit removes the producer's OLD literal edge during rebuild, while an
    /// unchanged test still points at that old literal. Seeding the old node carries
    /// precisely that pre-change evidence across the rebuild without retaining a stale
    /// producer edge in the graph. The seed is caller-owned and therefore lasts only as
    /// long as the caller's ordinary pending-verification lifecycle.
    member _.GetPriorSharedLiteralSeeds(changedSymbolNames: string list) : string list =
        if changedSymbolNames.IsEmpty then
            []
        else
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                $"""
                SELECT DISTINCT literal.full_name
                FROM dependencies dependency
                JOIN symbols literal ON literal.id = dependency.from_symbol_id
                JOIN symbols producer ON producer.id = dependency.to_symbol_id
                WHERE dependency.dep_kind = 'shared_literal'
                  AND producer.full_name IN (%s{nameSet})
                ORDER BY literal.full_name
                """

            bindNameSet cmd changedSymbolNames

            use reader = cmd.ExecuteReader()
            let seeds = ResizeArray<string>()

            while reader.Read() do
                seeds.Add(reader.GetString(0))

            List.ofSeq seeds

    /// Clear and re-insert symbols, dependencies, and test methods.
    ///
    /// Pass ONE `AnalysisResult` PER SOURCE FILE. Each edge, test method and attribute is
    /// owned by the file whose result carried it (`AstAnalyzer.factOwner`), and re-indexing
    /// a file replaces exactly the facts it owns. Do not merge a project's results into
    /// one: a result declaring the same name in two files (a `.fsi` and its `.fs`) is
    /// rejected with an `ArgumentException`, because the owner of that name's facts would
    /// be ambiguous.
    ///
    /// All symbols are inserted before any dependencies, so cross-project edges resolve correctly.
    /// When called with a subset of projects, dependency edges to symbols in other projects will
    /// only resolve if those symbols already exist in the database from a prior call.
    /// Optional fileKeys/projectKeys are written in the same transaction for atomicity.
    ///
    /// Symbol row ids are preserved across re-indexing (UPSERT on full_name), so incoming
    /// dependency edges from files NOT being re-analyzed survive. This is essential for
    /// cross-file impact analysis: changing Lib.fs must not cascade-delete edges from
    /// Tests.fs → Lib.fs symbols, or QueryAffectedTests would miss the dependent tests.
    member _.RebuildProjects
        (results: AnalysisResult list, ?fileKeys: (string * string) list, ?projectKeys: (string * string) list)
        =
        writing (fun () ->
            let sourceFiles =
                results
                |> List.collect (fun r -> r.Symbols |> List.map (fun s -> s.SourceFile))
                |> List.distinct
                |> List.filter (fun f -> f <> ExternSourceFile)

            use conn = openConnection dbPath

            use txn = conn.BeginTransaction()

            try
                // Clear the facts each re-indexed file contributed — its edges, test methods
                // and attributes, whichever symbol they hang off (`AstAnalyzer.factOwner`).
                // Facts another file contributed survive, including edges INTO these files'
                // symbols (row ids are preserved by the UPSERT below) and a signature file's
                // edges when only its implementation is re-indexed, or vice versa.
                if not sourceFiles.IsEmpty then
                    for table, ownedBy in
                        [ "dependencies", ownedByAnyOf
                          "test_methods", $"source_file IN (%s{nameSet})"
                          "symbol_attributes", $"source_file IN (%s{nameSet})" ] do
                        use delCmd = conn.CreateCommand()
                        delCmd.Transaction <- txn

                        delCmd.CommandText <- $"DELETE FROM %s{table} WHERE %s{ownedBy}"

                        bindNameSet delCmd sourceFiles
                        delCmd.ExecuteNonQuery() |> ignore

                let now = DateTime.UtcNow.ToString("o")

                // A symbol is one row per name; each declaring file has its own occurrence
                // row carrying location and hash. UPSERT preserves both ids on conflict, so
                // incoming foreign-key references (edges, coverage) remain valid.
                //
                // A real occurrence marks its symbol real. An extern placeholder is a symbol
                // row with no occurrence at all and never overwrites a real one.
                use realSymbolCmd = conn.CreateCommand()
                realSymbolCmd.Transaction <- txn

                realSymbolCmd.CommandText <-
                    """
                    INSERT INTO symbols (full_name, kind, is_extern)
                    VALUES (@fullName, @kind, 0)
                    ON CONFLICT(full_name) DO UPDATE SET
                        kind = excluded.kind,
                        is_extern = 0,
                        extern_file = NULL
                    RETURNING id
                    """

                use externSymbolCmd = conn.CreateCommand()
                externSymbolCmd.Transaction <- txn

                externSymbolCmd.CommandText <-
                    """
                    INSERT INTO symbols (full_name, kind, is_extern, extern_file)
                    VALUES (@fullName, @kind, 1, @externFile)
                    ON CONFLICT(full_name) DO UPDATE SET
                        kind = excluded.kind,
                        extern_file = excluded.extern_file
                    WHERE symbols.is_extern = 1 AND excluded.extern_file IS NOT NULL
                    """

                let pExternFile = externSymbolCmd.Parameters.Add("@externFile", SqliteType.Text)

                for cmd in [ realSymbolCmd; externSymbolCmd ] do
                    cmd.Parameters.Add("@fullName", SqliteType.Text) |> ignore
                    cmd.Parameters.Add("@kind", SqliteType.Text) |> ignore

                use occurrenceCmd = conn.CreateCommand()
                occurrenceCmd.Transaction <- txn

                occurrenceCmd.CommandText <-
                    """
                    INSERT INTO symbol_occurrences (symbol_id, source_file, line_start, line_end, content_hash, indexed_at)
                    VALUES (@symbolId, @sourceFile, @lineStart, @lineEnd, @contentHash, @indexedAt)
                    ON CONFLICT(symbol_id, source_file) DO UPDATE SET
                        line_start = excluded.line_start,
                        line_end = excluded.line_end,
                        content_hash = excluded.content_hash,
                        indexed_at = excluded.indexed_at
                    """

                let pOccSymbol = occurrenceCmd.Parameters.Add("@symbolId", SqliteType.Integer)
                let pOccFile = occurrenceCmd.Parameters.Add("@sourceFile", SqliteType.Text)
                let pOccStart = occurrenceCmd.Parameters.Add("@lineStart", SqliteType.Integer)
                let pOccEnd = occurrenceCmd.Parameters.Add("@lineEnd", SqliteType.Integer)
                let pOccHash = occurrenceCmd.Parameters.Add("@contentHash", SqliteType.Text)
                occurrenceCmd.Parameters.AddWithValue("@indexedAt", now) |> ignore

                // Must run BEFORE the upsert overwrites each occurrence's stored content_hash.
                // A changed hash means the stored coverage offsets were computed against the
                // old body and are now invalid, so purge them; the impact re-run re-ingests
                // fresh coverage. A MOVED occurrence (same hash, shifted line_start) keeps its
                // coverage — offsets are stable and GetFileCoverage re-derives the absolute
                // line. New occurrences and removed ones (CASCADE via the coverage_points FK on
                // the orphan DELETE below) need nothing here.
                use purgeCovCmd = conn.CreateCommand()
                purgeCovCmd.Transaction <- txn

                purgeCovCmd.CommandText <-
                    """
                    DELETE FROM coverage_points
                    WHERE occurrence_id IN (
                        SELECT o.id FROM symbol_occurrences o
                        JOIN symbols s ON s.id = o.symbol_id
                        WHERE s.full_name = @fullName
                          AND o.source_file = @sourceFile
                          AND o.content_hash <> @contentHash
                    )
                    """

                let pPurgeFullName = purgeCovCmd.Parameters.Add("@fullName", SqliteType.Text)
                let pPurgeFile = purgeCovCmd.Parameters.Add("@sourceFile", SqliteType.Text)
                let pPurgeHash = purgeCovCmd.Parameters.Add("@contentHash", SqliteType.Text)

                // Only an index that has ingested coverage has anything to purge; skipping the
                // per-occurrence probe otherwise keeps a plain re-index at one write per row.
                let hasCoverage =
                    use probe = conn.CreateCommand()
                    probe.Transaction <- txn
                    probe.CommandText <- "SELECT EXISTS(SELECT 1 FROM coverage_points)"

                    match probe.ExecuteScalar() with
                    | :? int64 as n -> n <> 0L
                    | _ -> true

                for result in results do
                    for sym in result.Symbols do
                        if hasCoverage && not sym.IsExtern then
                            pPurgeFullName.Value <- sym.FullName
                            pPurgeFile.Value <- sym.SourceFile
                            pPurgeHash.Value <- sym.ContentHash
                            purgeCovCmd.ExecuteNonQuery() |> ignore

                // A re-indexed file declares only the externs it is handed now: one it no
                // longer declares falls back to a placeholder (a DllImport name is qualified,
                // so its placeholder is an ExternRef), as the in-memory store has it.
                if not sourceFiles.IsEmpty then
                    use clearExternFiles = conn.CreateCommand()
                    clearExternFiles.Transaction <- txn

                    clearExternFiles.CommandText <-
                        $"UPDATE symbols SET extern_file = NULL, kind = 'ExternRef' WHERE extern_file IN (%s{nameSet})"

                    bindNameSet clearExternFiles sourceFiles
                    clearExternFiles.ExecuteNonQuery() |> ignore

                for result in results do
                    for sym in result.Symbols do
                        let cmd = if sym.IsExtern then externSymbolCmd else realSymbolCmd
                        cmd.Parameters["@fullName"].Value <- sym.FullName
                        cmd.Parameters["@kind"].Value <- symbolKindToString sym.Kind

                        pExternFile.Value <-
                            match sym.Location with
                            | Extern(Some file) -> box file
                            | Extern None
                            | InSource _ -> box DBNull.Value

                        // SQLite reports only the constraint name
                        // (`symbols_full_name_is_qualified`), never the offending row. Since the
                        // whole point of the constraint is to surface a bad name, the failure
                        // has to carry that name and its file — and, because the reader is
                        // usually someone whose test run just went red for a reason that is not
                        // theirs, what it means and what to do about it.
                        //
                        // It stays a hard failure of the whole flush rather than a skipped row:
                        // a dropped symbol silently loses its edges, and an index that quietly
                        // under-selects looks exactly like one that is right.
                        let symbolId =
                            try
                                cmd.ExecuteScalar()
                            with :? SqliteException as ex ->
                                raise (
                                    SqliteException(
                                        $"Symbol '%s{sym.FullName}' (kind %A{sym.Kind}, from %s{sym.SourceFile}) was rejected by the symbols table: %s{ex.Message}. "
                                        + "Every indexed name except a module's must be qualified (contain a '.'): an unqualified one would merge "
                                        + "every same-named symbol in the repo into one node, so nothing from this flush was stored. "
                                        + "This is a TestPrune analyzer bug, not a problem in your code: report it at "
                                        + $"https://github.com/michaelglass/TestPrune/issues with the declaration of '%s{sym.FullName}' in %s{sym.SourceFile}. "
                                        + "Until it is fixed, this index cannot select tests; run the full test suite.",
                                        ex.SqliteErrorCode,
                                        ex.SqliteExtendedErrorCode
                                    )
                                )

                        if not sym.IsExtern then
                            pOccSymbol.Value <- symbolId
                            pOccFile.Value <- sym.SourceFile
                            pOccStart.Value <- sym.LineStart
                            pOccEnd.Value <- sym.LineEnd
                            pOccHash.Value <- sym.ContentHash
                            occurrenceCmd.ExecuteNonQuery() |> ignore

                // Orphan cleanup: every occurrence touched by this pass had its indexed_at
                // bumped to `now`. An occurrence in the re-indexed files still carrying an older
                // timestamp wasn't in the new analysis — delete it (CASCADE takes its coverage).
                // A symbol survives while ANY file still declares it; a real symbol whose every
                // occurrence is such a stale one was removed from the code, so delete it and
                // CASCADE its edges. Only symbols with a stale occurrence are candidates, so a
                // one-file re-index does not scan the whole symbol table.
                if not sourceFiles.IsEmpty then
                    use delUndeclared = conn.CreateCommand()
                    delUndeclared.Transaction <- txn

                    delUndeclared.CommandText <-
                        $"""
                        DELETE FROM symbols
                        WHERE is_extern = 0
                          AND id IN (
                              SELECT symbol_id FROM symbol_occurrences
                              WHERE source_file IN (%s{nameSet}) AND indexed_at < @now
                          )
                          AND NOT EXISTS (
                              SELECT 1 FROM symbol_occurrences o
                              WHERE o.symbol_id = symbols.id
                                AND (o.indexed_at >= @now OR o.source_file NOT IN (%s{nameSet}))
                          )
                        """

                    bindNameSet delUndeclared sourceFiles
                    delUndeclared.Parameters.AddWithValue("@now", now) |> ignore
                    delUndeclared.ExecuteNonQuery() |> ignore

                    use delOrphan = conn.CreateCommand()
                    delOrphan.Transaction <- txn

                    delOrphan.CommandText <-
                        $"DELETE FROM symbol_occurrences WHERE source_file IN (%s{nameSet}) AND indexed_at < @now"

                    bindNameSet delOrphan sourceFiles
                    delOrphan.Parameters.AddWithValue("@now", now) |> ignore
                    delOrphan.ExecuteNonQuery() |> ignore

                // Reset parent links for re-indexed files before re-populating below. Parent links
                // from non-re-indexed files are untouched (their row ids were preserved by the
                // symbol UPSERT). Clearing first handles the case where a member moved to a
                // different type or out of a type entirely.
                if not sourceFiles.IsEmpty then
                    use clrParent = conn.CreateCommand()
                    clrParent.Transaction <- txn

                    clrParent.CommandText <-
                        $"UPDATE symbols SET parent_symbol_id = NULL WHERE id IN (SELECT symbol_id FROM symbol_occurrences WHERE source_file IN (%s{nameSet}))"

                    bindNameSet clrParent sourceFiles
                    clrParent.ExecuteNonQuery() |> ignore

                // Populate parent_symbol_id from analyzer-supplied links. Only members of
                // non-module types produce links, so module bindings stay with NULL parents
                // and aggregate-type invalidation doesn't fan out across module siblings.
                use plCmd = conn.CreateCommand()
                plCmd.Transaction <- txn

                plCmd.CommandText <-
                    """
                    UPDATE symbols
                    SET parent_symbol_id = (SELECT id FROM symbols p WHERE p.full_name = @parent)
                    WHERE full_name = @child
                    """

                let pPlChild = plCmd.Parameters.Add("@child", SqliteType.Text)
                let pPlParent = plCmd.Parameters.Add("@parent", SqliteType.Text)

                for result in results do
                    for link in result.ParentLinks do
                        pPlChild.Value <- link.Child
                        pPlParent.Value <- link.Parent
                        plCmd.ExecuteNonQuery() |> ignore

                // Dependencies are inserted after all symbols so cross-project edges resolve
                use depCmd = conn.CreateCommand()
                depCmd.Transaction <- txn

                depCmd.CommandText <-
                    """
                    INSERT OR IGNORE INTO dependencies (from_symbol_id, to_symbol_id, dep_kind, source, source_file_id)
                    SELECT f.id, t.id, @depKind, @source, @sourceFileId
                    FROM symbols f, symbols t
                    WHERE f.full_name = @fromSymbol AND t.full_name = @toSymbol
                    """

                let pFromSymbol = depCmd.Parameters.Add("@fromSymbol", SqliteType.Text)
                let pToSymbol = depCmd.Parameters.Add("@toSymbol", SqliteType.Text)
                let pDepKind = depCmd.Parameters.Add("@depKind", SqliteType.Text)
                let pSource = depCmd.Parameters.Add("@source", SqliteType.Text)
                let pDepFile = depCmd.Parameters.Add("@sourceFileId", SqliteType.Integer)

                let ownedDeps =
                    results
                    |> List.collect (fun result ->
                        let owner = factOwner result
                        result.Dependencies |> List.map (fun dep -> dep, owner (dependencyAnchor dep)))

                let fileIds = internSourceFiles conn txn (ownedDeps |> List.map snd)

                for dep, ownerFile in ownedDeps do
                    pFromSymbol.Value <- dep.FromSymbol
                    pToSymbol.Value <- dep.ToSymbol
                    pDepKind.Value <- depKindToString dep.Kind
                    pSource.Value <- dep.Source
                    pDepFile.Value <- fileIds[ownerFile]
                    depCmd.ExecuteNonQuery() |> ignore

                // A literal node is shared by every test/producer that contains its decoded
                // value, so no one file owns its row. Collect it only after every fresh edge
                // has been inserted, and only when neither side of any edge still mentions it.
                // Prefix + is_extern keeps this sweep away from ordinary extern placeholders.
                use delUnusedLiteralNodes = conn.CreateCommand()
                delUnusedLiteralNodes.Transaction <- txn

                delUnusedLiteralNodes.CommandText <-
                    """
                    DELETE FROM symbols
                    WHERE is_extern = 1
                      AND substr(full_name, 1, length(@literalPrefix)) = @literalPrefix
                      AND NOT EXISTS (
                          SELECT 1 FROM dependencies
                          WHERE from_symbol_id = symbols.id OR to_symbol_id = symbols.id
                      )
                    """

                delUnusedLiteralNodes.Parameters.AddWithValue("@literalPrefix", SyntheticLiteralPrefix)
                |> ignore

                delUnusedLiteralNodes.ExecuteNonQuery() |> ignore

                use tmCmd = conn.CreateCommand()
                tmCmd.Transaction <- txn

                tmCmd.CommandText <-
                    """
                    INSERT OR REPLACE INTO test_methods (symbol_id, test_project, test_class, test_method, source_file)
                    SELECT id, @testProject, @testClass, @testMethod, @sourceFile
                    FROM symbols WHERE full_name = @symbolFullName
                    """

                let pSymbolFullName = tmCmd.Parameters.Add("@symbolFullName", SqliteType.Text)
                let pTestProject = tmCmd.Parameters.Add("@testProject", SqliteType.Text)
                let pTestClass = tmCmd.Parameters.Add("@testClass", SqliteType.Text)
                let pTestMethod = tmCmd.Parameters.Add("@testMethod", SqliteType.Text)
                let pTestFile = tmCmd.Parameters.Add("@sourceFile", SqliteType.Text)

                for result in results do
                    let owner = factOwner result

                    for tm in result.TestMethods do
                        pSymbolFullName.Value <- tm.SymbolFullName
                        pTestProject.Value <- tm.TestProject
                        pTestClass.Value <- tm.TestClass
                        pTestMethod.Value <- tm.TestMethod
                        pTestFile.Value <- owner tm.SymbolFullName
                        tmCmd.ExecuteNonQuery() |> ignore

                use attrCmd = conn.CreateCommand()
                attrCmd.Transaction <- txn

                attrCmd.CommandText <-
                    """
                    INSERT OR IGNORE INTO symbol_attributes (symbol_id, attribute_name, args_json, source_file)
                    SELECT id, @attrName, @argsJson, @sourceFile
                    FROM symbols WHERE full_name = @symbolFullName
                    """

                let pAttrSymbol = attrCmd.Parameters.Add("@symbolFullName", SqliteType.Text)
                let pAttrName = attrCmd.Parameters.Add("@attrName", SqliteType.Text)
                let pArgsJson = attrCmd.Parameters.Add("@argsJson", SqliteType.Text)
                let pAttrFile = attrCmd.Parameters.Add("@sourceFile", SqliteType.Text)

                for result in results do
                    let owner = factOwner result

                    for attr in result.Attributes do
                        pAttrSymbol.Value <- attr.SymbolFullName
                        pAttrName.Value <- attr.AttributeName
                        pArgsJson.Value <- attr.ArgsJson
                        pAttrFile.Value <- owner attr.SymbolFullName
                        attrCmd.ExecuteNonQuery() |> ignore

                // Cache keys go in this same transaction, so they can never claim a file is
                // indexed when its symbols rolled back.
                match fileKeys with
                | Some keys when not keys.IsEmpty ->
                    use fkCmd = conn.CreateCommand()
                    fkCmd.Transaction <- txn

                    fkCmd.CommandText <-
                        "INSERT OR REPLACE INTO file_keys (source_file, key) VALUES (@sourceFile, @key)"

                    let pFkFile = fkCmd.Parameters.Add("@sourceFile", SqliteType.Text)
                    let pFkKey = fkCmd.Parameters.Add("@key", SqliteType.Text)

                    for (file, key) in keys do
                        pFkFile.Value <- file
                        pFkKey.Value <- key
                        fkCmd.ExecuteNonQuery() |> ignore
                | _ -> ()

                match projectKeys with
                | Some keys when not keys.IsEmpty ->
                    use pkCmd = conn.CreateCommand()
                    pkCmd.Transaction <- txn

                    pkCmd.CommandText <-
                        "INSERT OR REPLACE INTO project_keys (project_name, key) VALUES (@projectName, @key)"

                    let pPkName = pkCmd.Parameters.Add("@projectName", SqliteType.Text)
                    let pPkKey = pkCmd.Parameters.Add("@key", SqliteType.Text)

                    for (name, key) in keys do
                        pPkName.Value <- name
                        pPkKey.Value <- key
                        pkCmd.ExecuteNonQuery() |> ignore
                | _ -> ()

                txn.Commit()
            with _ ->
                txn.Rollback()
                reraise ())

    /// Replace every edge `extensionName` contributed with `edges`, in one transaction.
    ///
    /// An extension's edges are owned by the extension (`extensionEdgeOwner`), not by a
    /// source file, so re-indexing a file neither deletes them nor is needed to refresh
    /// them. Each call is the extension's complete answer for the current tree: an edge
    /// it no longer returns is removed, and the stored set never depends on what earlier
    /// calls returned. Edges naming a symbol the index does not hold are skipped, exactly
    /// as `RebuildProjects` skips them.
    ///
    /// Only the difference is written. A whole-tree answer is usually the same as the
    /// last one, and rewriting tens of thousands of unchanged rows on every build would
    /// cost more than computing them.
    member _.ReplaceExtensionEdges(extensionName: string, edges: Dependency list) =
        writing (fun () ->
            let owner = extensionEdgeOwner extensionName

            let wanted =
                edges
                |> List.map (fun dep -> dep.FromSymbol, dep.ToSymbol, depKindToString dep.Kind, dep.Source)
                |> HashSet

            use conn = openConnection dbPath
            use txn = conn.BeginTransaction()

            try
                let ownerId = (internSourceFiles conn txn [ owner ])[owner]

                let stored =
                    use readCmd = conn.CreateCommand()
                    readCmd.Transaction <- txn

                    readCmd.CommandText <-
                        """
                        SELECT d.from_symbol_id, d.to_symbol_id, d.dep_kind, d.source, f.full_name, t.full_name
                        FROM dependencies d
                        JOIN symbols f ON f.id = d.from_symbol_id
                        JOIN symbols t ON t.id = d.to_symbol_id
                        WHERE d.source_file_id = @ownerId
                        """

                    readCmd.Parameters.AddWithValue("@ownerId", ownerId) |> ignore
                    use reader = readCmd.ExecuteReader()

                    [ while reader.Read() do
                          yield
                              (reader.GetInt64 0, reader.GetInt64 1, reader.GetString 2),
                              (reader.GetString 4, reader.GetString 5, reader.GetString 2, reader.GetString 3) ]

                use delCmd = conn.CreateCommand()
                delCmd.Transaction <- txn

                delCmd.CommandText <-
                    """
                    DELETE FROM dependencies
                    WHERE from_symbol_id = @fromId AND to_symbol_id = @toId
                      AND dep_kind = @depKind AND source_file_id = @ownerId
                    """

                let pFromId = delCmd.Parameters.Add("@fromId", SqliteType.Integer)
                let pToId = delCmd.Parameters.Add("@toId", SqliteType.Integer)
                let pDelKind = delCmd.Parameters.Add("@depKind", SqliteType.Text)
                delCmd.Parameters.AddWithValue("@ownerId", ownerId) |> ignore

                let kept = HashSet()

                for (fromId, toId, depKind), key in stored do
                    if wanted.Contains key then
                        kept.Add key |> ignore
                    else
                        pFromId.Value <- fromId
                        pToId.Value <- toId
                        pDelKind.Value <- depKind
                        delCmd.ExecuteNonQuery() |> ignore

                use insCmd = conn.CreateCommand()
                insCmd.Transaction <- txn

                insCmd.CommandText <-
                    """
                    INSERT OR IGNORE INTO dependencies (from_symbol_id, to_symbol_id, dep_kind, source, source_file_id)
                    SELECT f.id, t.id, @depKind, @source, @ownerId
                    FROM symbols f, symbols t
                    WHERE f.full_name = @fromSymbol AND t.full_name = @toSymbol
                    """

                let pFromSymbol = insCmd.Parameters.Add("@fromSymbol", SqliteType.Text)
                let pToSymbol = insCmd.Parameters.Add("@toSymbol", SqliteType.Text)
                let pInsKind = insCmd.Parameters.Add("@depKind", SqliteType.Text)
                let pSource = insCmd.Parameters.Add("@source", SqliteType.Text)
                insCmd.Parameters.AddWithValue("@ownerId", ownerId) |> ignore

                for (fromSymbol, toSymbol, depKind, source) as key in wanted do
                    if not (kept.Contains key) then
                        pFromSymbol.Value <- fromSymbol
                        pToSymbol.Value <- toSymbol
                        pInsKind.Value <- depKind
                        pSource.Value <- source
                        insCmd.ExecuteNonQuery() |> ignore

                txn.Commit()
            with _ ->
                txn.Rollback()
                reraise ())

    /// Find test methods transitively depending on the given changed symbol names,
    /// ignoring `[<TestPrune.CompositionRoot>]` markers. `QueryAffectedTests` uses it for
    /// an index without markers, and answers an empty list itself; with markers,
    /// `SeedCoverage.affectedTests` answers.
    member private _.QueryAffectedTestsUnbarriered(changedSymbolNames: string list) : TestMethodInfo list =
        System.Threading.Interlocked.Increment(&recursiveWalks) |> ignore
        // Disposed in `finally`, not by `use`, for the reason `WithRegion` gives.
        let conn = openConnection dbPath
        let cmd = conn.CreateCommand()

        try
            // Aggregate-type invalidation: before the transitive walk, expand the set of
            // "changed" symbol ids in both directions along the containment relation, but
            // ONLY when the containing entity is a Type (never a Module). The two phases
            // must be ordered — the lift has to happen first for a lone-member change to
            // reach its siblings through the type it lifted to.
            //
            //   member → parent type:  a lone-member edit lifts to the type, so tests that
            //                          touched the type itself or sibling members are hit.
            //   parent type → members: a type-body edit expands to every member, so tests
            //                          that accessed any specific member through the type
            //                          are hit even though their direct edge is to that
            //                          sibling member, not to the type.
            //
            // Module members deliberately do not have parent_symbol_id set (see
            // AstAnalyzer.fs parentLinks logic), so the expansion can't fan out across
            // unrelated module siblings.
            let typeKindStr = symbolKindToString Type

            cmd.CommandText <-
                $"""
                WITH after_lift AS (
                    SELECT id FROM symbols WHERE full_name IN (%s{nameSet})
                    UNION
                    SELECT parent.id
                    FROM symbols child
                    JOIN symbols parent ON child.parent_symbol_id = parent.id
                    WHERE child.full_name IN (%s{nameSet})
                      AND parent.kind = @typeKind
                ),
                expanded AS (
                    SELECT id FROM after_lift
                    UNION
                    SELECT child.id
                    FROM symbols child
                    JOIN symbols parent ON child.parent_symbol_id = parent.id
                    WHERE parent.id IN (SELECT id FROM after_lift)
                      AND parent.kind = @typeKind
                ),
                transitive_deps AS (
                    -- Seed inclusion: the changed/expanded symbols are themselves
                    -- in the affected set, not only their dependents. A changed
                    -- test method has no incoming edges, so without this anchor it
                    -- selected zero tests — diverging from the in-memory reference
                    -- store, whose `transitiveClosure` includes its seeds.
                    -- (FsHotWatch ISSUE B: a fixed test stayed pinned red.)
                    SELECT id AS from_symbol_id FROM expanded
                    UNION
                    SELECT d.from_symbol_id FROM dependencies d
                    JOIN transitive_deps td ON d.to_symbol_id = td.from_symbol_id %s{unfollowed "d"}
                )
                SELECT DISTINCT s.full_name, tm.test_project, tm.test_class, tm.test_method
                FROM transitive_deps td
                JOIN test_methods tm ON tm.symbol_id = td.from_symbol_id
                JOIN symbols s ON s.id = tm.symbol_id
                """

            bindNameSet cmd changedSymbolNames
            bindUnfollowed cmd
            cmd.Parameters.AddWithValue("@typeKind", typeKindStr) |> ignore

            let reader = cmd.ExecuteReader()

            try
                readAll reader (readTestMethodAt 0)
            finally
                reader.Dispose()
        finally
            cmd.Dispose()
            conn.Dispose()

    /// Is any symbol carrying the composition-root marker? Kept separate so an
    /// un-annotated repo takes exactly the historical code path rather than loading
    /// the region the per-seed fail-safe needs.
    ///
    /// COST, measured rather than assumed: `symbol_attributes` is indexed on
    /// `symbol_id` only (see `schema`), so this is a full table SCAN — ~0.45 ms over
    /// 12k attribute rows, and proving ABSENCE is its worst case, which is the
    /// un-annotated repo this is supposed to be cheap for. It is still far cheaper
    /// than the region load it avoids. An index on `attribute_name` would cut it ~14x
    /// and needs no `SchemaVersion` bump (the ctor re-runs `schema` on every open).
    /// That is performance work, tracked separately, not a correctness concern.
    member private _.HasCompositionRoots() : bool =
        // Disposed in `finally`, not by `use`, for the reason `WithRegion` gives.
        let conn = openConnection dbPath

        try
            let cmd = conn.CreateCommand()

            try
                let markerNameSet = nameSetNamed "cr"

                cmd.CommandText <-
                    $"SELECT EXISTS(SELECT 1 FROM symbol_attributes WHERE attribute_name IN (%s{markerNameSet}))"

                bindNameSetNamed "cr" cmd Domain.CompositionRoot.Names

                cmd.ExecuteScalar() :?> int64 <> 0L
            finally
                cmd.Dispose()
        finally
            conn.Dispose()

    /// Find test methods transitively depending on the given changed symbol names.
    ///
    /// Three cases, one reason each. Nothing changed: no query. No composition-root
    /// marker anywhere: one walk, the historical behaviour. Otherwise the batch selects
    /// the union of what each changed symbol selects on its own, with the fail-safe
    /// `Domain.CompositionRoot.emptiedProjects` judged per symbol — so adding a symbol
    /// never removes a test. `SeedCoverage.affectedTests` answers every symbol from one
    /// loaded region; `InMemoryStore` states the same rule one symbol at a time.
    member this.QueryAffectedTests(changedSymbolNames: string list) : TestMethodInfo list =
        (this.QueryAffectedSelection changedSymbolNames).Tests

    /// `QueryAffectedTests`, with the test projects the composition-root fail-safe restored
    /// named beside the rows. An index with no marker can restore nothing.
    member this.QueryAffectedSelection(changedSymbolNames: string list) : AffectedSelection =
        if changedSymbolNames.IsEmpty then
            AffectedSelection.none
        elif not (this.HasCompositionRoots()) then
            this.QueryAffectedTestsUnbarriered changedSymbolNames
            |> AffectedSelection.ofTests
        else
            this.WithRegion(changedSymbolNames, fun region -> SeedCoverage.affectedTests region changedSymbolNames)

    /// Recursive graph walks this instance has run (`QueryAffectedTests` and
    /// `QueryCoveringProjectsBySeed` run one per call).
    member internal _.RecursiveWalks = System.Threading.Interlocked.Read(&recursiveWalks)

    /// For each seed, the test projects `QueryAffectedTests [seed]` would select tests
    /// from — every seed answered by ONE walk.
    ///
    /// A caller classifying many queued symbols by what covers each one would otherwise
    /// run `QueryAffectedTests` once per symbol, and every one of those walks re-reads the
    /// dependents the others already read. This loads the reverse closure of every seed
    /// with one recursive walk and derives each seed's projects from it in memory
    /// (`SeedCoverage`). The start set per seed, the barrier markers and the per-project
    /// fail-safe are the ones `QueryAffectedTests` uses. Every seed is a key of the result;
    /// a seed the index does not know maps to the empty set.
    member this.QueryCoveringProjectsBySeed(seeds: string list) : Map<string, Set<string>> =
        if seeds.IsEmpty then
            Map.empty
        else
            this.WithRegion(seeds, fun region -> SeedCoverage.coveringProjects region seeds)

    /// Load the region of the graph `seeds` reach — each seed's start set, the reverse
    /// closure of every start with ONE recursive walk, and the test methods and
    /// composition-root markers on it — and answer from it.
    member private _.WithRegion<'Answer>(seeds: string list, answer: SeedCoverage.Region -> 'Answer) : 'Answer =
        // Every connection, command and reader here is disposed in `finally`, not by
        // `use`: a `use` binding adds a null check on a value that is never null, a
        // branch no test can take.
        let conn = openConnection dbPath

        let rows (sql: string) (bind: SqliteCommand -> unit) (read: SqliteDataReader -> 'T) : 'T list =
            let cmd = conn.CreateCommand()

            try
                cmd.CommandText <- sql
                bind cmd
                let reader = cmd.ExecuteReader()

                try
                    readAll reader read
                finally
                    reader.Dispose()
            finally
                cmd.Dispose()

        try
            // Each seed's start set, labelled by seed: the seed itself, lifted to a
            // containing type, and that type's members — `QueryAffectedTestsUnbarriered`'s
            // `after_lift`/`expanded`, per seed. Not recursive.
            let starts =
                rows
                    $"""
                        WITH seeds(name) AS ({nameSet}),
                        lifted(seed, id) AS (
                            SELECT s.full_name, s.id
                            FROM symbols s
                            WHERE s.full_name IN (SELECT name FROM seeds)
                            UNION
                            SELECT child.full_name, parent.id
                            FROM symbols child
                            JOIN symbols parent ON child.parent_symbol_id = parent.id
                            WHERE child.full_name IN (SELECT name FROM seeds)
                              AND parent.kind = @typeKind
                        )
                        SELECT seed, id FROM lifted
                        UNION
                        SELECT l.seed, child.id
                        FROM lifted l
                        JOIN symbols parent ON parent.id = l.id
                        JOIN symbols child ON child.parent_symbol_id = parent.id
                        WHERE parent.kind = @typeKind
                        """
                    (fun cmd ->
                        bindNameSet cmd seeds
                        cmd.Parameters.AddWithValue("@typeKind", symbolKindToString Type) |> ignore)
                    (fun r -> r.GetString(0), r.GetInt64(1))

            let startIds = starts |> List.map snd |> List.distinct

            // THE walk: the reverse closure of every start at once.
            System.Threading.Interlocked.Increment(&recursiveWalks) |> ignore

            let closure =
                rows
                    $"""
                        WITH RECURSIVE closure(id) AS (
                            {nameSetNamed "s"}
                            UNION
                            SELECT d.from_symbol_id
                            FROM dependencies d
                            JOIN closure c ON d.to_symbol_id = c.id {unfollowed "d"}
                        )
                        SELECT id FROM closure
                        """
                    (fun cmd ->
                        bindNameSetNamed "s" cmd startIds
                        bindUnfollowed cmd)
                    (fun r -> r.GetInt64(0))

            let edges =
                rows
                    $"""
                        SELECT DISTINCT d.to_symbol_id, d.from_symbol_id
                        FROM dependencies d
                        WHERE d.to_symbol_id IN ({nameSetNamed "c"}) {unfollowed "d"}
                        """
                    (fun cmd ->
                        bindNameSetNamed "c" cmd closure
                        bindUnfollowed cmd)
                    (fun r -> r.GetInt64(0), r.GetInt64(1))

            let testMethods =
                rows $"""
                        SELECT DISTINCT tm.symbol_id, s.full_name, tm.test_project, tm.test_class, tm.test_method
                        FROM test_methods tm
                        JOIN symbols s ON s.id = tm.symbol_id
                        WHERE tm.symbol_id IN ({nameSetNamed "c"})
                        """ (fun cmd -> bindNameSetNamed "c" cmd closure) (fun r -> r.GetInt64(0), readTestMethodAt 1 r)

            let markers =
                rows
                    $"""
                        SELECT DISTINCT symbol_id
                        FROM symbol_attributes
                        WHERE attribute_name IN ({nameSetNamed "cr"})
                          AND symbol_id IN ({nameSetNamed "c"})
                        """
                    (fun cmd ->
                        bindNameSetNamed "c" cmd closure
                        bindNameSetNamed "cr" cmd Domain.CompositionRoot.Names)
                    (fun r -> r.GetInt64(0))

            let byFirst (pairs: ('K * 'V) list) (values: 'V list -> 'W) =
                pairs
                |> List.groupBy fst
                |> List.map (fun (key, group) -> KeyValuePair(key, group |> List.map snd |> values))
                |> Dictionary

            let region: SeedCoverage.Region =
                { Starts = byFirst starts id
                  Dependents = byFirst edges id
                  Tests = byFirst testMethods id
                  Barriers = HashSet<int64>(markers) }

            answer region
        finally
            conn.Dispose()

    /// Return every symbol occurrence declared in a given source file path, with that
    /// file's location and content hash.
    member _.GetSymbolsInFile(sourceFile: string) : SymbolInfo list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT s.full_name, s.kind, o.source_file, o.line_start, o.line_end, o.content_hash, s.is_extern
            FROM symbol_occurrences o
            JOIN symbols s ON s.id = o.symbol_id
            WHERE o.source_file = @sourceFile
            ORDER BY o.line_start
            """

        cmd.Parameters.AddWithValue("@sourceFile", sourceFile) |> ignore

        use reader = cmd.ExecuteReader()

        readAll reader (readSymbol warnedUnknownKinds)

    /// Return the set of all symbol full names.
    member _.GetAllSymbolNames() : Set<string> =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT full_name FROM symbols"

        use reader = cmd.ExecuteReader()
        readAll reader (fun r -> r.GetString(0)) |> Set.ofList

    /// Return every symbol occurrence, plus one `ExternSourceFile` entry per extern
    /// placeholder, ordered by file and line. A symbol declared in several files (a
    /// signature and its implementation) appears once per declaring file.
    member _.GetAllSymbols() : SymbolInfo list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT s.full_name, s.kind, o.source_file, o.line_start, o.line_end, o.content_hash, s.is_extern
            FROM symbol_occurrences o
            JOIN symbols s ON s.id = o.symbol_id
            UNION ALL
            SELECT full_name, kind, COALESCE(extern_file, @externFile), 0, 0, '', is_extern
            FROM symbols WHERE is_extern = 1
            ORDER BY 3, 4
            """

        cmd.Parameters.AddWithValue("@externFile", ExternSourceFile) |> ignore

        use reader = cmd.ExecuteReader()

        readAll reader (readSymbol warnedUnknownKinds)

    /// Return the set of symbol names that are test methods.
    member _.GetTestMethodSymbolNames() : Set<string> =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT s.full_name FROM test_methods tm
            JOIN symbols s ON s.id = tm.symbol_id
            """

        use reader = cmd.ExecuteReader()
        readAll reader (fun r -> r.GetString(0)) |> Set.ofList

    /// Get all symbols reachable from the given root symbol names (transitively), for dead-code
    /// analysis. A `static_init` edge is not followed: a value only its file's initializer
    /// evaluates is still one nothing uses.
    member _.GetReachableSymbols(rootSymbolNames: string list) : Set<string> =
        if rootSymbolNames.IsEmpty then
            Set.empty
        else
            use conn = openConnection dbPath

            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                $"""
                WITH RECURSIVE reachable AS (
                    SELECT id, full_name FROM symbols WHERE full_name IN (%s{nameSet})
                    UNION
                    SELECT s.id, s.full_name FROM symbols s
                    JOIN dependencies d ON d.to_symbol_id = s.id AND d.dep_kind <> 'static_init'
                    JOIN reachable r ON r.id = d.from_symbol_id
                )
                SELECT DISTINCT full_name FROM reachable
                """

            bindNameSet cmd rootSymbolNames

            use reader = cmd.ExecuteReader()
            readAll reader (fun r -> r.GetString(0)) |> Set.ofList

    /// Get the stored cache key for a project, or None if not yet indexed.
    member _.GetProjectKey(projectName: string) : string option =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT key FROM project_keys WHERE project_name = @projectName"
        cmd.Parameters.AddWithValue("@projectName", projectName) |> ignore

        use reader = cmd.ExecuteReader()

        if reader.Read() then Some(reader.GetString(0)) else None

    /// The index as a whole: incomplete while an attempt's marker is present or no attempt
    /// has completed, otherwise complete at the token of the attempt that completed it.
    /// One read, so the two facts cannot come from different moments.
    member _.GetIndexState() : TestPrune.Domain.IndexState =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """SELECT
                 EXISTS (SELECT 1 FROM index_metadata WHERE key = 'index_incomplete'),
                 (SELECT value FROM index_metadata WHERE key = 'index_completed' LIMIT 1)"""

        use reader = cmd.ExecuteReader()
        reader.Read() |> ignore

        if reader.GetInt64(0) = 1L || reader.IsDBNull(1) then
            TestPrune.Domain.IndexState.Incomplete
        else
            TestPrune.Domain.IndexState.Complete(reader.GetString(1))

    /// Persist a fail-closed marker when an index attempt cannot produce a complete graph.
    member internal _.MarkIndexIncomplete() : string =
        writing (fun () ->
            let token = Guid.NewGuid().ToString("N")
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()

            cmd.CommandText <- "INSERT OR REPLACE INTO index_metadata (key, value) VALUES ('index_incomplete', @value)"

            cmd.Parameters.AddWithValue("@value", token) |> ignore

            cmd.ExecuteNonQuery() |> ignore
            token)

    /// Complete an index attempt only while it still owns the durable marker. A newer
    /// concurrent attempt supersedes an older one, whose success must not make selection
    /// trust a graph that the newer attempt may still be mutating.
    member internal _.CompleteIndex(token: string) : bool =
        writing (fun () ->
            use conn = openConnection dbPath
            use transaction = conn.BeginTransaction()
            use cmd = conn.CreateCommand()
            cmd.Transaction <- transaction

            cmd.CommandText <- "DELETE FROM index_metadata WHERE key = 'index_incomplete' AND value = @token"

            cmd.Parameters.AddWithValue("@token", token) |> ignore
            let ownsAttempt = cmd.ExecuteNonQuery() = 1

            if ownsAttempt then
                cmd.Parameters.Clear()

                cmd.CommandText <-
                    "INSERT OR REPLACE INTO index_metadata (key, value) VALUES ('index_completed', @value)"

                cmd.Parameters.AddWithValue("@value", token) |> ignore

                cmd.ExecuteNonQuery() |> ignore

            transaction.Commit()
            ownsAttempt)

    /// Whether the last index attempt failed before producing a complete graph.
    member internal this.IsIndexIncomplete() : bool =
        this.GetIndexState() = TestPrune.Domain.IndexState.Incomplete

    /// Every indexed file's stored cache key, in one query: the per-file analysis identities a
    /// `test-baseline` manifest records (AUTOMATION-1587). One connection, not one per file.
    member _.GetFileKeys() : Map<string, string> =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT source_file, key FROM file_keys"
        use reader = cmd.ExecuteReader()

        [ while reader.Read() do
              yield reader.GetString(0), reader.GetString(1) ]
        |> Map.ofList

    /// Get the stored cache key for a source file, or None if not yet indexed.
    member _.GetFileKey(sourceFile: string) : string option =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT key FROM file_keys WHERE source_file = @sourceFile"
        cmd.Parameters.AddWithValue("@sourceFile", sourceFile) |> ignore

        use reader = cmd.ExecuteReader()

        if reader.Read() then Some(reader.GetString(0)) else None

    /// Get incoming edges for a batch of symbol names (who depends on each), for dead-code
    /// analysis, which does not count a `static_init` edge as a use (`GetReachableSymbols`).
    member _.GetIncomingEdgesBatch(symbolNames: string list) : Map<string, string list> =
        if symbolNames.IsEmpty then
            Map.empty
        else
            use conn = openConnection dbPath

            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                $"""
                SELECT DISTINCT s_to.full_name, s_from.full_name
                FROM dependencies d
                JOIN symbols s_to ON s_to.id = d.to_symbol_id
                JOIN symbols s_from ON s_from.id = d.from_symbol_id
                WHERE s_to.full_name IN (%s{nameSet})
                  AND d.dep_kind <> 'static_init'
                """

            bindNameSet cmd symbolNames

            use reader = cmd.ExecuteReader()

            readAll reader (fun r -> r.GetString(0), r.GetString(1))
            |> List.groupBy fst
            |> List.map (fun (k, vs) -> k, vs |> List.map snd)
            |> Map.ofList

    /// Get the dependency edges the given source file's analysis contributed
    /// (`AstAnalyzer.factOwner`).
    member _.GetDependenciesFromFile(sourceFile: string) : Dependency list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT f.full_name, t.full_name, d.dep_kind, d.source
            FROM dependencies d
            JOIN source_files sf ON sf.id = d.source_file_id
            JOIN symbols f ON f.id = d.from_symbol_id
            JOIN symbols t ON t.id = d.to_symbol_id
            WHERE sf.path = @sourceFile
            """

        cmd.Parameters.AddWithValue("@sourceFile", sourceFile) |> ignore

        use reader = cmd.ExecuteReader()

        readAll reader (fun r ->
            { FromSymbol = r.GetString(0)
              ToSymbol = r.GetString(1)
              Kind = stringToDepKind warnedUnknownKinds (r.GetString(2))
              Source = r.GetString(3) })

    /// Return parent containment links for every symbol in the given source file whose
    /// parent type is resolved. Used by the orchestrator's cached-file path to survive
    /// the parent_symbol_id clearance in RebuildProjects when a file wasn't re-analyzed.
    member _.GetParentLinksInFile(sourceFile: string) : SymbolParentLink list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT c.full_name, p.full_name
            FROM symbol_occurrences o
            JOIN symbols c ON c.id = o.symbol_id
            JOIN symbols p ON p.id = c.parent_symbol_id
            WHERE o.source_file = @sourceFile
            """

        cmd.Parameters.AddWithValue("@sourceFile", sourceFile) |> ignore

        use reader = cmd.ExecuteReader()

        readAll reader (fun r ->
            { Child = r.GetString(0)
              Parent = r.GetString(1) })

    /// Insert an audit event into the analysis_events table.
    member _.InsertEvent(runId: string, timestamp: string, eventType: string, eventData: string) =
        writing (fun () ->
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                "INSERT INTO analysis_events (run_id, timestamp, event_type, event_data) VALUES (@runId, @ts, @type, @data)"

            cmd.Parameters.AddWithValue("@runId", runId) |> ignore
            cmd.Parameters.AddWithValue("@ts", timestamp) |> ignore
            cmd.Parameters.AddWithValue("@type", eventType) |> ignore
            cmd.Parameters.AddWithValue("@data", eventData) |> ignore
            cmd.ExecuteNonQuery() |> ignore)

    /// Get all events for a given run ID, ordered by insertion order.
    member _.GetEvents(runId: string) : (string * string * string) list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            "SELECT timestamp, event_type, event_data FROM analysis_events WHERE run_id = @runId ORDER BY id"

        cmd.Parameters.AddWithValue("@runId", runId) |> ignore
        use reader = cmd.ExecuteReader()

        readAll reader (fun r -> r.GetString(0), r.GetString(1), r.GetString(2))

    /// Delete all events for a given run ID.
    member _.ClearEvents(runId: string) =
        writing (fun () ->
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()
            cmd.CommandText <- "DELETE FROM analysis_events WHERE run_id = @runId"
            cmd.Parameters.AddWithValue("@runId", runId) |> ignore
            cmd.ExecuteNonQuery() |> ignore)

    /// Get distinct edge sources in the transitive closure reachable from changed symbols.
    member _.QueryEdgeSourcesForTest(changedSymbolNames: string list) : string list =
        if changedSymbolNames.IsEmpty then
            []
        else
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                $"""
                WITH RECURSIVE transitive_path AS (
                    SELECT from_symbol_id, source
                    FROM dependencies
                    WHERE to_symbol_id IN (
                        SELECT id FROM symbols WHERE full_name IN (%s{nameSet})
                    )
                    UNION
                    SELECT d.from_symbol_id, d.source
                    FROM dependencies d
                    JOIN transitive_path tp ON d.to_symbol_id = tp.from_symbol_id
                )
                SELECT DISTINCT source FROM transitive_path
                """

            bindNameSet cmd changedSymbolNames

            use reader = cmd.ExecuteReader()
            readAll reader (fun r -> r.GetString(0))

    /// Get all symbol attributes, grouped by symbol full name.
    member _.GetAllAttributes() : Map<string, (string * string) list> =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT DISTINCT s.full_name, sa.attribute_name, sa.args_json
            FROM symbol_attributes sa
            JOIN symbols s ON s.id = sa.symbol_id
            """

        use reader = cmd.ExecuteReader()

        readAll reader (fun r -> r.GetString(0), (r.GetString(1), r.GetString(2)))
        |> List.groupBy fst
        |> List.map (fun (sym, pairs) -> sym, pairs |> List.map snd)
        |> Map.ofList

    /// Get attributes for a symbol by its full name.
    member _.GetAttributesForSymbol(symbolFullName: string) : (string * string) list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT DISTINCT sa.attribute_name, sa.args_json
            FROM symbol_attributes sa
            JOIN symbols s ON s.id = sa.symbol_id
            WHERE s.full_name = @symbolFullName
            """

        cmd.Parameters.AddWithValue("@symbolFullName", symbolFullName) |> ignore
        use reader = cmd.ExecuteReader()
        readAll reader (fun r -> r.GetString(0), r.GetString(1))

    /// Get the attributes the given source file's analysis contributed, as
    /// `RebuildProjects` recorded them (`AstAnalyzer.factOwner`).
    member _.GetAttributesInFile(sourceFile: string) : SymbolAttribute list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT s.full_name, sa.attribute_name, sa.args_json
            FROM symbol_attributes sa
            JOIN symbols s ON s.id = sa.symbol_id
            WHERE sa.source_file = @sourceFile
            """

        cmd.Parameters.AddWithValue("@sourceFile", sourceFile) |> ignore
        use reader = cmd.ExecuteReader()

        readAll reader (fun r ->
            { SymbolFullName = r.GetString(0)
              AttributeName = r.GetString(1)
              ArgsJson = r.GetString(2) })

    /// Get the test methods the given source file's analysis contributed.
    member _.GetTestMethodsInFile(sourceFile: string) : TestMethodInfo list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT s.full_name, tm.test_project, tm.test_class, tm.test_method
            FROM test_methods tm
            JOIN symbols s ON s.id = tm.symbol_id
            WHERE tm.source_file = @sourceFile
            """

        cmd.Parameters.AddWithValue("@sourceFile", sourceFile) |> ignore

        use reader = cmd.ExecuteReader()

        readAll reader (readTestMethodAt 0)

    /// Find the symbol a coverage `line` belongs to in `sourceFile`: the symbol whose
    /// declaration most-recently PRECEDES the line (largest `line_start <= line`).
    ///
    /// TestPrune stores symbols as declaration-point markers (`line_end = line_start`),
    /// not body spans, so a strict `line_start <= line <= line_end` containment test only
    /// matches lines that land exactly on a declaration. Instead we attribute each line to
    /// the nearest preceding declaration — symbols tile the file, and a line belongs to the
    /// binding it falls under. A later/inner declaration has a larger `line_start`, so this
    /// naturally picks the innermost (most specific) enclosing symbol. Returns
    /// `(occurrence_id, line_start)` — the occurrence in THIS file, since a symbol declared
    /// in a signature and an implementation has one occurrence in each — or None only when
    /// the line precedes the file's first symbol.
    member _.FindSymbolContainingLine(sourceFile: string, line: int) : (int64 * int) option =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT id, line_start FROM symbol_occurrences
            WHERE source_file = @f AND line_start <= @l
            ORDER BY line_start DESC
            LIMIT 1
            """

        cmd.Parameters.AddWithValue("@f", sourceFile) |> ignore
        cmd.Parameters.AddWithValue("@l", line) |> ignore

        use reader = cmd.ExecuteReader()

        if reader.Read() then
            Some(reader.GetInt64(0), reader.GetInt32(1))
        else
            None

    /// Record `hits` for an absolute `(file, line)` coverage point. Resolves the
    /// innermost containing symbol and stores the hit symbol-relative as
    /// `(occurrence_id, line - line_start)`, max-merging with any existing value so a
    /// partial run can never lower a previously-observed hit count. If no symbol
    /// spans the line it is a no-op (per-file fallback is a later phase).
    member this.RecordCoverage(sourceFile: string, line: int, hits: int) : unit =
        this.RecordCoverageBatch [ sourceFile, line, hits ] |> ignore

    /// Ingest many `(sourceFile, line, hits)` rows in ONE connection + transaction,
    /// reusing a single lookup command and a single upsert command across every row.
    /// This is the hot path for cobertura ingest (a report has hundreds of thousands
    /// of lines); calling `RecordCoverage` per row would instead open ~3 connections
    /// per line. Semantics are identical to `RecordCoverage`: each line attaches to its
    /// nearest preceding declaration and is max-merged symbol-relative; a line with no
    /// preceding symbol is skipped. Returns `(ingested, skipped)`.
    member _.RecordCoverageBatch(rows: (string * int * int) seq) : int * int =
        writing (fun () ->
            use conn = openConnection dbPath
            use txn = conn.BeginTransaction()

            use findCmd = conn.CreateCommand()
            findCmd.Transaction <- txn

            findCmd.CommandText <-
                """
                SELECT id, line_start FROM symbol_occurrences
                WHERE source_file = @f AND line_start <= @l
                ORDER BY line_start DESC
                LIMIT 1
                """

            let pFindFile = findCmd.Parameters.Add("@f", SqliteType.Text)
            let pFindLine = findCmd.Parameters.Add("@l", SqliteType.Integer)

            use insCmd = conn.CreateCommand()
            insCmd.Transaction <- txn

            insCmd.CommandText <-
                """
                INSERT INTO coverage_points (occurrence_id, line_offset, kind, hits)
                VALUES (@s, @o, 'line', @h)
                ON CONFLICT(occurrence_id, line_offset, kind)
                DO UPDATE SET hits = MAX(hits, excluded.hits)
                """

            let pInsSym = insCmd.Parameters.Add("@s", SqliteType.Integer)
            let pInsOff = insCmd.Parameters.Add("@o", SqliteType.Integer)
            let pInsHits = insCmd.Parameters.Add("@h", SqliteType.Integer)

            let mutable ingested = 0
            let mutable skipped = 0

            for (sourceFile, line, hits) in rows do
                pFindFile.Value <- sourceFile
                pFindLine.Value <- line

                let resolved =
                    use reader = findCmd.ExecuteReader()

                    if reader.Read() then
                        Some(reader.GetInt64(0), reader.GetInt32(1))
                    else
                        None

                match resolved with
                | Some(symbolId, lineStart) ->
                    pInsSym.Value <- symbolId
                    pInsOff.Value <- line - lineStart
                    pInsHits.Value <- hits
                    insCmd.ExecuteNonQuery() |> ignore
                    ingested <- ingested + 1
                | None -> skipped <- skipped + 1

            txn.Commit()
            (ingested, skipped))

    /// Durably revoke one test project's runtime evidence before a new complete
    /// receipt is parsed. Deleting both the positive map and its availability
    /// watermark in one transaction makes a crash or parse failure conservative:
    /// reopening the DB cannot resurrect stale evidence as current.
    member _.InvalidateRuntimeCoverage(testProject: string) : unit =
        writing (fun () ->
            use conn = openConnection dbPath
            use txn = conn.BeginTransaction()

            use coverageCmd = conn.CreateCommand()
            coverageCmd.Transaction <- txn
            coverageCmd.CommandText <- "DELETE FROM runtime_coverage WHERE test_project = @project"
            coverageCmd.Parameters.AddWithValue("@project", testProject) |> ignore
            coverageCmd.ExecuteNonQuery() |> ignore

            use baselineCmd = conn.CreateCommand()
            baselineCmd.Transaction <- txn
            baselineCmd.CommandText <- "DELETE FROM runtime_coverage_baselines WHERE test_project = @project"
            baselineCmd.Parameters.AddWithValue("@project", testProject) |> ignore
            baselineCmd.ExecuteNonQuery() |> ignore

            txn.Commit())

    /// Replace one test project's runtime file map with a complete, successful
    /// coverage baseline. Absence is meaningful only for a full run, so replacement
    /// and its baseline watermark commit in one transaction.
    member _.ReplaceRuntimeCoverage(testProject: string, runId: string, sourceFiles: string seq) : unit =
        writing (fun () ->
            use conn = openConnection dbPath
            use txn = conn.BeginTransaction()

            use deleteCmd = conn.CreateCommand()
            deleteCmd.Transaction <- txn
            deleteCmd.CommandText <- "DELETE FROM runtime_coverage WHERE test_project = @project"
            deleteCmd.Parameters.AddWithValue("@project", testProject) |> ignore
            deleteCmd.ExecuteNonQuery() |> ignore

            use insertCmd = conn.CreateCommand()
            insertCmd.Transaction <- txn

            insertCmd.CommandText <-
                "INSERT OR IGNORE INTO runtime_coverage (test_project, source_file) VALUES (@project, @file)"

            let projectParameter = insertCmd.Parameters.Add("@project", SqliteType.Text)
            let fileParameter = insertCmd.Parameters.Add("@file", SqliteType.Text)

            for sourceFile in sourceFiles |> Seq.distinct do
                projectParameter.Value <- testProject
                fileParameter.Value <- sourceFile
                insertCmd.ExecuteNonQuery() |> ignore

            use baselineCmd = conn.CreateCommand()
            baselineCmd.Transaction <- txn

            baselineCmd.CommandText <-
                """
                INSERT INTO runtime_coverage_baselines (test_project, run_id, observed_at)
                VALUES (@project, @run, @observedAt)
                ON CONFLICT(test_project) DO UPDATE SET
                    run_id = excluded.run_id,
                    observed_at = excluded.observed_at
                """

            baselineCmd.Parameters.AddWithValue("@project", testProject) |> ignore
            baselineCmd.Parameters.AddWithValue("@run", runId) |> ignore

            baselineCmd.Parameters.AddWithValue("@observedAt", DateTimeOffset.UtcNow.ToString("O"))
            |> ignore

            baselineCmd.ExecuteNonQuery() |> ignore
            txn.Commit())

    /// Add positive runtime observations from an impact-filtered run. A partial run
    /// cannot prove a file is no longer covered, so it never deletes rows or advances
    /// the complete-baseline watermark.
    member _.MergeRuntimeCoverage(testProject: string, sourceFiles: string seq) : unit =
        writing (fun () ->
            use conn = openConnection dbPath
            use txn = conn.BeginTransaction()
            use cmd = conn.CreateCommand()
            cmd.Transaction <- txn

            cmd.CommandText <-
                "INSERT OR IGNORE INTO runtime_coverage (test_project, source_file) VALUES (@project, @file)"

            let projectParameter = cmd.Parameters.Add("@project", SqliteType.Text)
            let fileParameter = cmd.Parameters.Add("@file", SqliteType.Text)

            for sourceFile in sourceFiles |> Seq.distinct do
                projectParameter.Value <- testProject
                fileParameter.Value <- sourceFile
                cmd.ExecuteNonQuery() |> ignore

            txn.Commit())

    /// Test projects with positive runtime observations for any changed file.
    member _.GetRuntimeCoverageProjects(sourceFiles: string list) : string list =
        if sourceFiles.IsEmpty then
            []
        else
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                $"SELECT DISTINCT test_project FROM runtime_coverage WHERE source_file IN (%s{nameSet}) ORDER BY test_project"

            bindNameSet cmd sourceFiles
            use reader = cmd.ExecuteReader()
            readAll reader (fun row -> row.GetString(0))

    /// Exact file/project runtime edges for the requested files. Runners use
    /// this shape to retain per-file verification debt and attribution rather
    /// than cross-producting every selected project onto every changed symbol.
    member _.GetRuntimeCoverageAttributions(sourceFiles: string list) : (string * string) list =
        if sourceFiles.IsEmpty then
            []
        else
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                $"SELECT source_file, test_project FROM runtime_coverage WHERE source_file IN (%s{nameSet}) ORDER BY source_file, test_project"

            bindNameSet cmd sourceFiles
            use reader = cmd.ExecuteReader()
            readAll reader (fun row -> row.GetString(0), row.GetString(1))

    /// Every indexed test method belonging to one of the named projects. Runtime
    /// Cobertura is project-granular, so the safe selection is the whole project.
    member _.GetTestMethodsInProjects(testProjects: string list) : TestMethodInfo list =
        if testProjects.IsEmpty then
            []
        else
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                $"""
                SELECT s.full_name, tm.test_project, tm.test_class, tm.test_method
                FROM test_methods tm
                JOIN symbols s ON s.id = tm.symbol_id
                WHERE tm.test_project IN (%s{nameSet})
                ORDER BY tm.test_project, tm.test_class, tm.test_method
                """

            bindNameSet cmd testProjects
            use reader = cmd.ExecuteReader()

            readAll reader (readTestMethodAt 0)

    /// Complete runtime-coverage baseline watermarks, ordered for deterministic
    /// diagnostics and tests.
    member _.GetRuntimeCoverageBaselines() : (string * string) list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <- "SELECT test_project, run_id FROM runtime_coverage_baselines ORDER BY test_project"

        use reader = cmd.ExecuteReader()
        readAll reader (fun row -> row.GetString(0), row.GetString(1))

    /// Every project's complete runtime-coverage baseline, read in one snapshot: what
    /// `AdoptRuntimeCoverage` gives another index. A project with positive rows from
    /// partial runs only has no complete baseline and is not named.
    member _.GetCompleteRuntimeCoverage() : Map<string, Domain.RuntimeCoverageBaseline> =
        use conn = openConnection dbPath
        use snapshot = conn.BeginTransaction(deferred = true)

        let filesByProject =
            use cmd = conn.CreateCommand()
            cmd.Transaction <- snapshot
            cmd.CommandText <- "SELECT test_project, source_file FROM runtime_coverage"
            use reader = cmd.ExecuteReader()

            readAll reader (fun row -> row.GetString(0), row.GetString(1))
            |> List.groupBy fst
            |> List.map (fun (project, edges) -> project, edges |> List.map snd |> Set.ofList)
            |> Map.ofList

        use cmd = conn.CreateCommand()
        cmd.Transaction <- snapshot
        cmd.CommandText <- "SELECT test_project, run_id, observed_at FROM runtime_coverage_baselines"
        use reader = cmd.ExecuteReader()

        readAll reader (fun row ->
            let project = row.GetString(0)

            project,
            ({ RunId = row.GetString(1)
               ObservedAt = DateTimeOffset.Parse(row.GetString(2), CultureInfo.InvariantCulture)
               // A complete run may honestly reach no source file: a baseline with no rows.
               SourceFiles = filesByProject |> Map.tryFind project |> Option.defaultValue Set.empty }
            : Domain.RuntimeCoverageBaseline))
        |> Map.ofList

    /// Take another index's complete runtime-coverage baselines, each with the time it was
    /// observed there, so it goes stale when it would have there. A project whose own
    /// baseline here is at least as new keeps it. Rows this index already holds for a
    /// project that adopts stay: an extra edge only widens selection. One transaction.
    member _.AdoptRuntimeCoverage(baselines: Map<string, Domain.RuntimeCoverageBaseline>) : unit =
        writing (fun () ->
            use conn = openConnection dbPath
            use txn = conn.BeginTransaction()

            let ownObservedAt =
                use cmd = conn.CreateCommand()
                cmd.Transaction <- txn
                cmd.CommandText <- "SELECT test_project, observed_at FROM runtime_coverage_baselines"
                use reader = cmd.ExecuteReader()

                readAll reader (fun row ->
                    row.GetString(0), DateTimeOffset.Parse(row.GetString(1), CultureInfo.InvariantCulture))
                |> Map.ofList

            use edgeCmd = conn.CreateCommand()
            edgeCmd.Transaction <- txn

            edgeCmd.CommandText <-
                "INSERT OR IGNORE INTO runtime_coverage (test_project, source_file) VALUES (@project, @file)"

            let edgeProject = edgeCmd.Parameters.Add("@project", SqliteType.Text)
            let edgeFile = edgeCmd.Parameters.Add("@file", SqliteType.Text)

            use baselineCmd = conn.CreateCommand()
            baselineCmd.Transaction <- txn

            baselineCmd.CommandText <-
                "INSERT OR REPLACE INTO runtime_coverage_baselines (test_project, run_id, observed_at) VALUES (@project, @run, @observedAt)"

            let baselineProject = baselineCmd.Parameters.Add("@project", SqliteType.Text)
            let run = baselineCmd.Parameters.Add("@run", SqliteType.Text)
            let observedAt = baselineCmd.Parameters.Add("@observedAt", SqliteType.Text)

            for KeyValue(project, baseline) in baselines do
                let ownIsAsNew =
                    ownObservedAt
                    |> Map.tryFind project
                    |> Option.exists (fun own -> own >= baseline.ObservedAt)

                if not ownIsAsNew then
                    for file in baseline.SourceFiles do
                        edgeProject.Value <- project
                        edgeFile.Value <- file
                        edgeCmd.ExecuteNonQuery() |> ignore

                    baselineProject.Value <- project
                    run.Value <- baseline.RunId
                    observedAt.Value <- baseline.ObservedAt.ToString("O", CultureInfo.InvariantCulture)
                    baselineCmd.ExecuteNonQuery() |> ignore

            txn.Commit())

    /// Expected projects whose last complete coverage baseline is absent or older
    /// than the caller's freshness boundary. Callers widen those projects rather
    /// than interpreting unavailable evidence as proof that no runtime edge exists.
    member this.GetUnavailableRuntimeCoverageProjects
        (expectedProjects: string list, staleBefore: DateTimeOffset)
        : string list =
        this.GetRuntimeCoverageAvailability(expectedProjects, staleBefore)
        |> List.choose (fun (project, availability) ->
            match availability with
            | Domain.Current -> None
            | Domain.Missing
            | Domain.Stale _ -> Some project)

    /// Availability of every expected project, retaining missing-vs-stale so the
    /// caller can explain why it widened selection.
    member _.GetRuntimeCoverageAvailability
        (expectedProjects: string list, staleBefore: DateTimeOffset)
        : (string * Domain.RuntimeCoverageAvailability) list =
        if expectedProjects.IsEmpty then
            []
        else
            use conn = openConnection dbPath
            use cmd = conn.CreateCommand()

            cmd.CommandText <-
                $"""
                SELECT test_project, observed_at
                FROM runtime_coverage_baselines
                WHERE test_project IN (%s{nameSet})
                """

            bindNameSet cmd expectedProjects
            use reader = cmd.ExecuteReader()

            let observedByProject =
                readAll reader (fun row -> row.GetString(0), DateTimeOffset.Parse(row.GetString(1)))
                |> Map.ofList

            expectedProjects
            |> List.distinct
            |> List.map (fun project ->
                match Map.tryFind project observedByProject with
                | None -> project, Domain.Missing
                | Some observedAt when observedAt < staleBefore -> project, Domain.Stale observedAt
                | Some _ -> project, Domain.Current)
            |> List.sortBy fst

    /// Get all stored line-coverage points for a source file as `(absoluteLine, hits)`.
    /// The absolute line is DERIVED from each symbol's CURRENT `line_start`, so a symbol
    /// that moved since ingest reports its coverage at the new location automatically.
    member _.GetFileCoverage(sourceFile: string) : (int * int) list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT o.line_start + cp.line_offset AS line, cp.hits
            FROM coverage_points cp
            JOIN symbol_occurrences o ON o.id = cp.occurrence_id
            WHERE o.source_file = @f AND cp.kind = 'line'
            ORDER BY line
            """

        cmd.Parameters.AddWithValue("@f", sourceFile) |> ignore

        use reader = cmd.ExecuteReader()
        readAll reader (fun r -> r.GetInt32(0), r.GetInt32(1))

    /// Return every distinct source file that has at least one stored coverage point.
    /// Used to enumerate the files to emit a current cobertura report for.
    member _.GetCoveredFiles() : string list =
        use conn = openConnection dbPath
        use cmd = conn.CreateCommand()

        cmd.CommandText <-
            """
            SELECT DISTINCT o.source_file
            FROM symbol_occurrences o
            JOIN coverage_points cp ON cp.occurrence_id = o.id
            ORDER BY o.source_file
            """

        use reader = cmd.ExecuteReader()
        readAll reader (fun r -> r.GetString(0))

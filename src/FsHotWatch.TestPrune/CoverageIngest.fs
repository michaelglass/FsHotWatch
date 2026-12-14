/// Ingesting a run's runtime coverage into the index, the per-project ratchet coverage table, and the shared Cobertura emitted from it.
module FsHotWatch.TestPrune.CoverageIngest

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open System.Xml
open System.Xml.Linq
open FSharp.Compiler.Diagnostics
open FsHotWatch.Events
open FsHotWatch
open FsHotWatch.FcsSuppression
open FsHotWatch.IdleExit
open FsHotWatch.Logging
open FsHotWatch.ProcessHelper
open FsHotWatch.PluginActivity
open FsHotWatch.PluginFramework
open FsHotWatch.StringHelpers
open TestPrune.AstAnalyzer
open TestPrune.Coverage
open TestPrune.Database
open TestPrune.Domain
open TestPrune.Extensions
open TestPrune.ImpactAnalysis
open TestPrune.SymbolDiff
open FsHotWatch.TestPrune.CoverageArtifacts

[<Literal>]
let private ProjectRatchetCoverageTable = "fshw_project_ratchet_coverage"

[<Literal>]
let private ProjectRatchetMetadataTable = "fshw_project_ratchet_metadata"

[<Literal>]
let private ProjectRatchetSchemaVersion = 1

/// How many of a report's covered lines mapped to a symbol occurrence (`Ingested`) and how
/// many had none to anchor to (`Skipped`). The mapped points themselves are max-merged in
/// SQLite as they are read, never held in the daemon (FSHW-48).
type private ProjectRatchetCoverageMapping = { Ingested: int; Skipped: int }

/// The connection-private (`temp`) table a report's mapped points are max-merged into
/// before they replace or merge into the project's ratchet rows.
[<Literal>]
let private IncomingRatchetPointsTable = "fshw_ratchet_incoming"

/// A ratchet table an older fshw created keyed on `symbol_id`, with no `occurrence_id`. A
/// TestPrune.Core schema bump rebuilds only core's own tables, so the table outlives the
/// upgrade, and `CREATE TABLE IF NOT EXISTS` would leave it as it is: every later run then
/// aborts on "no such column: occurrence_id" (AUTOMATION-1434). Its rows name ids the core
/// rebuild renumbered, so none of them can be kept: drop it, and let the next coverage run
/// earn the points again. The table's shape is the evidence; its metadata row says
/// schema 1 in both shapes.
let private dropOutdatedProjectRatchetCoverageTable (conn: Microsoft.Data.Sqlite.SqliteConnection) =
    use probe = conn.CreateCommand()

    probe.CommandText <-
        $"""SELECT EXISTS (SELECT 1 FROM pragma_table_info('%s{ProjectRatchetCoverageTable}'))
                   AND NOT EXISTS (SELECT 1 FROM pragma_table_info('%s{ProjectRatchetCoverageTable}')
                                   WHERE name = 'occurrence_id');"""

    if Convert.ToInt64(probe.ExecuteScalar(), CultureInfo.InvariantCulture) = 1L then
        Logging.warn
            "test-prune"
            $"%s{ProjectRatchetCoverageTable} has an older fshw's shape (no occurrence_id); dropping it, so the ratchet coverage is earned again by the next coverage run"

        use drop = conn.CreateCommand()
        drop.CommandText <- $"DROP TABLE %s{ProjectRatchetCoverageTable};"
        drop.ExecuteNonQuery() |> ignore

let private ensureProjectRatchetCoverageTable (conn: Microsoft.Data.Sqlite.SqliteConnection) =
    dropOutdatedProjectRatchetCoverageTable conn
    use cmd = conn.CreateCommand()

    cmd.CommandText <-
        $"""CREATE TABLE IF NOT EXISTS %s{ProjectRatchetCoverageTable} (
                project TEXT NOT NULL,
                occurrence_id INTEGER NOT NULL REFERENCES symbol_occurrences(id) ON DELETE CASCADE,
                line_offset INTEGER NOT NULL,
                hits INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (project, occurrence_id, line_offset)
            );
            CREATE INDEX IF NOT EXISTS idx_fshw_project_ratchet_coverage_occurrence
                ON %s{ProjectRatchetCoverageTable} (occurrence_id);
            CREATE TABLE IF NOT EXISTS %s{ProjectRatchetMetadataTable} (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                schema_version INTEGER NOT NULL,
                legacy_output_invalidated INTEGER NOT NULL CHECK (legacy_output_invalidated IN (0, 1))
            );
            INSERT OR IGNORE INTO %s{ProjectRatchetMetadataTable}
                (singleton, schema_version, legacy_output_invalidated)
            SELECT 1,
                   %d{ProjectRatchetSchemaVersion},
                   CASE WHEN EXISTS (SELECT 1 FROM coverage_points LIMIT 1) THEN 0 ELSE 1 END;
            UPDATE %s{ProjectRatchetMetadataTable}
            SET schema_version = %d{ProjectRatchetSchemaVersion},
                legacy_output_invalidated = 0
            WHERE schema_version <> %d{ProjectRatchetSchemaVersion};"""

    cmd.ExecuteNonQuery() |> ignore

/// The f311 ratchet had no project identity. If its Core high-water mark still
/// exists when this plugin table first appears, the shared file cannot be
/// subtracted honestly. Delete it once; a healthy attributed aggregate may be
/// written later in the same call. A Core schema recreation has no legacy
/// coverage points, so the marker starts settled and the cold no-clobber path
/// remains intact.
let private invalidateLegacyRatchetOutput (db: Database) (coverageOutput: string option) =
    match coverageOutput with
    | None -> false
    | Some output ->
        use conn = db.OpenConnection()
        ensureProjectRatchetCoverageTable conn
        use query = conn.CreateCommand()

        query.CommandText <-
            $"SELECT legacy_output_invalidated FROM %s{ProjectRatchetMetadataTable} WHERE singleton = 1;"

        let pending =
            Convert.ToInt32(query.ExecuteScalar(), CultureInfo.InvariantCulture) = 0

        if pending then
            // Commit the marker only AFTER deletion. A crash between these two
            // operations retries the idempotent delete instead of accepting a
            // stale projectless artifact as migrated.
            File.Delete output
            use update = conn.CreateCommand()

            update.CommandText <-
                $"UPDATE %s{ProjectRatchetMetadataTable} SET legacy_output_invalidated = 1 WHERE singleton = 1;"

            update.ExecuteNonQuery() |> ignore

        pending

/// Map each row to its symbol occurrence and max-merge it into the temp table
/// `IncomingRatchetPointsTable`, which the caller has created empty in `transaction`.
let private mapProjectRatchetCoverage
    (conn: Microsoft.Data.Sqlite.SqliteConnection)
    (transaction: Microsoft.Data.Sqlite.SqliteTransaction)
    (repoRoot: string)
    (rows: seq<string * int * int>)
    : ProjectRatchetCoverageMapping =
    use lookup = conn.CreateCommand()
    lookup.Transaction <- transaction

    let normalizeSourceFile (filename: string) =
        (if Path.IsPathRooted filename then
             Path.GetRelativePath(repoRoot, filename)
         else
             filename)
            .Replace('\\', '/')

    // Match TestPrune.Core's line-to-symbol anchor: the nearest declaration at
    // or before the covered line, in THIS file (a symbol declared in a signature and
    // an implementation has one occurrence in each). The stored offset then follows
    // that occurrence's moves.
    lookup.CommandText <-
        """SELECT id, @line - line_start
           FROM symbol_occurrences
           WHERE source_file = @file AND line_start <= @line
           ORDER BY line_start DESC
           LIMIT 1;"""

    let file = lookup.Parameters.Add("@file", Microsoft.Data.Sqlite.SqliteType.Text)
    let line = lookup.Parameters.Add("@line", Microsoft.Data.Sqlite.SqliteType.Integer)

    use merge = conn.CreateCommand()
    merge.Transaction <- transaction

    merge.CommandText <-
        $"""INSERT INTO temp.%s{IncomingRatchetPointsTable} (occurrence_id, line_offset, hits)
            VALUES (@occurrence, @offset, @hits)
            ON CONFLICT(occurrence_id, line_offset) DO UPDATE SET hits = MAX(hits, excluded.hits);"""

    let occurrence =
        merge.Parameters.Add("@occurrence", Microsoft.Data.Sqlite.SqliteType.Integer)

    let offset =
        merge.Parameters.Add("@offset", Microsoft.Data.Sqlite.SqliteType.Integer)

    let hitsParameter =
        merge.Parameters.Add("@hits", Microsoft.Data.Sqlite.SqliteType.Integer)

    rows
    |> Seq.fold
        (fun (tally: ProjectRatchetCoverageMapping) (filename, lineNumber, hits) ->
            file.Value <- normalizeSourceFile filename
            line.Value <- lineNumber

            let anchor =
                use reader = lookup.ExecuteReader()

                if reader.Read() then
                    Some(reader.GetInt64 0, reader.GetInt32 1)
                else
                    None

            match anchor with
            | Some(occurrenceId, lineOffset) ->
                occurrence.Value <- occurrenceId
                offset.Value <- lineOffset
                hitsParameter.Value <- hits
                merge.ExecuteNonQuery() |> ignore

                { tally with
                    Ingested = tally.Ingested + 1 }
            | None ->
                { tally with
                    Skipped = tally.Skipped + 1 })
        { Ingested = 0; Skipped = 0 }

let internal persistProjectRatchetCoverageWithMapped
    (afterMapped: unit -> unit)
    (db: Database)
    (repoRoot: string)
    (input: CoverageInput)
    (rows: seq<string * int * int>)
    =
    use conn = db.OpenConnection()
    ensureProjectRatchetCoverageTable conn
    // The occurrence ids `mapProjectRatchetCoverage` maps lines to are foreign keys into
    // `symbol_occurrences`. Look them up inside the same IMMEDIATE (write-locked)
    // transaction that persists them: on a separate read, a concurrent graph rebuild
    // could delete a mapped occurrence before the write, and the insert then fails with
    // SQLite error 19 (FOREIGN KEY constraint).
    use transaction = conn.BeginTransaction(deferred = false)
    // A pooled connection can come back holding an earlier ingest's table: start empty.
    use scratch = conn.CreateCommand()
    scratch.Transaction <- transaction

    scratch.CommandText <-
        $"""CREATE TEMP TABLE IF NOT EXISTS %s{IncomingRatchetPointsTable} (
                occurrence_id INTEGER NOT NULL,
                line_offset INTEGER NOT NULL,
                hits INTEGER NOT NULL,
                PRIMARY KEY (occurrence_id, line_offset)
            );
            DELETE FROM temp.%s{IncomingRatchetPointsTable};"""

    scratch.ExecuteNonQuery() |> ignore

    let mapped = mapProjectRatchetCoverage conn transaction repoRoot rows
    afterMapped ()

    let replaceFull =
        input.Scope = CoverageRunScope.Full
        && mapped.Ingested + mapped.Skipped > 0
        && not (symbolGraphLooksIncomplete mapped.Ingested mapped.Skipped)

    if replaceFull || input.Scope = CoverageRunScope.Partial then
        if replaceFull then
            use delete = conn.CreateCommand()
            delete.Transaction <- transaction
            delete.CommandText <- $"DELETE FROM %s{ProjectRatchetCoverageTable} WHERE project = @project;"
            delete.Parameters.AddWithValue("@project", input.Project) |> ignore
            delete.ExecuteNonQuery() |> ignore

        use upsert = conn.CreateCommand()
        upsert.Transaction <- transaction

        // `WHERE true`: SQLite's grammar needs it to read an upsert's ON CONFLICT after a
        // SELECT.
        upsert.CommandText <-
            $"""INSERT INTO %s{ProjectRatchetCoverageTable} (project, occurrence_id, line_offset, hits)
                SELECT @project, occurrence_id, line_offset, hits FROM temp.%s{IncomingRatchetPointsTable} WHERE true
                ON CONFLICT(project, occurrence_id, line_offset)
                DO UPDATE SET hits = MAX(hits, excluded.hits);"""

        upsert.Parameters.AddWithValue("@project", input.Project) |> ignore
        upsert.ExecuteNonQuery() |> ignore

    scratch.CommandText <- $"DROP TABLE temp.%s{IncomingRatchetPointsTable};"
    scratch.ExecuteNonQuery() |> ignore
    transaction.Commit()

let private persistProjectRatchetCoverage
    (db: Database)
    (repoRoot: string)
    (input: CoverageInput)
    (rows: seq<string * int * int>)
    =
    persistProjectRatchetCoverageWithMapped ignore db repoRoot input rows

let private removeProjectRatchetCoverage (db: Database) (project: string) =
    use conn = db.OpenConnection()
    ensureProjectRatchetCoverageTable conn
    use cmd = conn.CreateCommand()
    cmd.CommandText <- $"DELETE FROM %s{ProjectRatchetCoverageTable} WHERE project = @project;"
    cmd.Parameters.AddWithValue("@project", project) |> ignore
    cmd.ExecuteNonQuery()

let private pruneProjectRatchetCoverage (db: Database) (enabledProjects: Set<string>) =
    use conn = db.OpenConnection()
    ensureProjectRatchetCoverageTable conn

    let storedProjects =
        use query = conn.CreateCommand()
        query.CommandText <- $"SELECT DISTINCT project FROM %s{ProjectRatchetCoverageTable};"
        use reader = query.ExecuteReader()
        let projects = ResizeArray<string>()

        while reader.Read() do
            projects.Add(reader.GetString 0)

        projects |> Seq.toList

    storedProjects
    |> List.filter (fun project -> not (Set.contains project enabledProjects))
    |> List.sumBy (fun project ->
        use delete = conn.CreateCommand()
        delete.CommandText <- $"DELETE FROM %s{ProjectRatchetCoverageTable} WHERE project = @project;"
        delete.Parameters.AddWithValue("@project", project) |> ignore
        delete.ExecuteNonQuery())

/// Write the ratchet projects' aggregate Cobertura to `out`, streamed from the database a
/// file's lines at a time (FSHW-48: built as one document, a full suite's aggregate was
/// another copy of every line in the daemon). Written beside `out` and moved over it, so a
/// reader never sees half a report. False, writing nothing, when no project holds a point.
let private writeProjectRatchetCobertura (db: Database) (out: string) : bool =
    use conn = db.OpenConnection()
    ensureProjectRatchetCoverageTable conn
    // One read transaction: the totals on the root and the lines below it are one snapshot.
    use snapshot = conn.BeginTransaction(deferred = true)

    let points =
        $"""SELECT o.source_file AS source_file,
                   o.line_start + c.line_offset AS absolute_line,
                   MAX(c.hits) AS hits
            FROM %s{ProjectRatchetCoverageTable} c
            JOIN symbol_occurrences o ON o.id = c.occurrence_id
            GROUP BY o.source_file, o.line_start + c.line_offset"""

    use query = conn.CreateCommand()
    query.Transaction <- snapshot

    let total, covered =
        query.CommandText <- $"SELECT COUNT(*), COALESCE(SUM(hits > 0), 0) FROM (%s{points});"
        use reader = query.ExecuteReader()
        reader.Read() |> ignore
        reader.GetInt64 0, reader.GetInt64 1

    if total = 0L then
        false
    else
        let dir = Path.GetDirectoryName(out)

        if not (String.IsNullOrEmpty dir) then
            Directory.CreateDirectory(dir) |> ignore

        let partial = out + ".partial"

        let text (value: int64) =
            value.ToString(CultureInfo.InvariantCulture)

        let rate (coveredLines: int64) (lines: int64) =
            (float coveredLines / float lines).ToString("R", CultureInfo.InvariantCulture)

        do
            use writer =
                XmlWriter.Create(
                    partial,
                    XmlWriterSettings(OmitXmlDeclaration = true, Encoding = Text.UTF8Encoding false)
                )

            writer.WriteStartElement "coverage"
            writer.WriteAttributeString("line-rate", rate covered total)
            writer.WriteAttributeString("branch-rate", "0")
            writer.WriteAttributeString("lines-covered", text covered)
            writer.WriteAttributeString("lines-valid", text total)
            writer.WriteStartElement "packages"
            writer.WriteStartElement "package"
            writer.WriteAttributeString("name", "runtime")
            writer.WriteAttributeString("line-rate", rate covered total)
            writer.WriteAttributeString("branch-rate", "0")
            writer.WriteStartElement "classes"

            let writeClass (file: string) (lines: ResizeArray<struct (int * int)>) =
                let fileCovered =
                    lines |> Seq.filter (fun struct (_, hits) -> hits > 0) |> Seq.length |> int64

                writer.WriteStartElement "class"
                writer.WriteAttributeString("name", file)
                writer.WriteAttributeString("filename", file)
                writer.WriteAttributeString("line-rate", rate fileCovered (int64 lines.Count))
                writer.WriteAttributeString("branch-rate", "0")
                writer.WriteStartElement "lines"

                for struct (line, hits) in lines do
                    writer.WriteStartElement "line"
                    writer.WriteAttributeString("number", text (int64 line))
                    writer.WriteAttributeString("hits", text (int64 hits))
                    writer.WriteAttributeString("branch", "false")
                    writer.WriteEndElement()

                writer.WriteEndElement()
                writer.WriteEndElement()

            query.CommandText <- $"%s{points} ORDER BY source_file, absolute_line;"
            use reader = query.ExecuteReader()
            // One file's lines at a time: its line-rate is written before its lines.
            let lines = ResizeArray<struct (int * int)>()
            let mutable file = ""

            while reader.Read() do
                let rowFile = reader.GetString 0

                if rowFile <> file && lines.Count > 0 then
                    writeClass file lines
                    lines.Clear()

                file <- rowFile
                lines.Add(struct (reader.GetInt32 1, reader.GetInt32 2))

            // The totals counted at least one point, so the last file has lines.
            writeClass file lines

            writer.WriteEndDocument()

        File.Move(partial, out, true)
        true

/// Whether `project` holds any runtime-coverage row (a source file its tests reached).
let private holdsRuntimeCoverage (db: Database) (project: string) =
    use conn = db.OpenConnection()
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "SELECT EXISTS(SELECT 1 FROM runtime_coverage WHERE test_project = @project);"
    cmd.Parameters.AddWithValue("@project", project) |> ignore
    Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) <> 0L

/// A FULL receipt with no `<line>` at all (an empty `<packages />`) from a green run, for a
/// project that holds runtime coverage, measured nothing: the coverage is MISSING, not
/// "covers nothing" (AUTOMATION-1371). Ingesting it would replace the project's rows with
/// none, and selection would then treat the project as reaching no source file. So it is
/// not ingested: the prior runtime and ratchet rows are kept, and the run is flagged. The
/// baseline's watermark does not advance, so kept rows age into a stale baseline and widen
/// selection to the whole project rather than standing in for a measurement for ever.
///
/// Not this case: a project with no rows (one whose runs never reach a production file
/// writes an empty report every time, and that ingests as before); a partial receipt (it
/// only merges, so an empty one removes nothing); a MALFORMED receipt (its policy is to
/// revoke the prior evidence, and the ingest does that).
let internal coverageMissingFromFullReceipt
    (db: Database)
    (input: CoverageInput)
    (rows: seq<string * int * int>)
    : CoverageIngestFailure option =
    // Reads only as far as the first line.
    let holdsNoLines () =
        try
            Seq.isEmpty rows
        with :? System.Xml.XmlException ->
            false

    if
        input.Scope = CoverageRunScope.Full
        && holdsNoLines ()
        && holdsRuntimeCoverage db input.Project
    then
        Some
            { Project = input.Project
              Reason =
                $"coverage missing: successful full test run wrote a runtime coverage report with no lines at %s{input.RawPath}" }
    else
        None

let internal invalidateCoverageReceiptFailure (db: Database) (failure: CoverageIngestFailure) =
    db.InvalidateRuntimeCoverage failure.Project
    removeProjectRatchetCoverage db failure.Project |> ignore

/// What became of one project's receipt.
[<RequireQualifiedAccess>]
type private ProjectIngest =
    /// Ingested; with the ratchet's tally when the project is in the ratchet.
    | Ingested of ratchet: CoverageIngestSummary option
    /// A full receipt that measured nothing for a project holding runtime coverage: not
    /// ingested, its prior rows kept (`coverageMissingFromFullReceipt`).
    | MeasuredNothing of CoverageIngestFailure
    /// Not read, the machine being critically short of memory (FSHW-48).
    | Refused of CoverageIngestFailure

/// Whether a memory-pressure reading refuses a coverage ingest: the macOS kernel's
/// critical level (4), or, with no kernel level, the GC's high-load mark. Not the kernel's
/// warning level (2), which idle-exit counts as pressure: a busy build machine sits at
/// warning for long stretches, a streamed ingest takes a few MB, and refusing there would
/// turn every check on that machine red for coverage it could have ingested (FSHW-48).
let internal refusesIngest (reading: PressureReading) : bool =
    match reading with
    | PressureReading.KernelLevel level -> level >= 4
    | PressureReading.GcHighLoad crossed -> crossed

/// Ingest one project's receipt, unless the machine is critically short of memory.
let private ingestProject
    (readPressure: unit -> PressureReading)
    (db: Database)
    (repoRoot: string)
    (runId: string)
    (enabledRatchetProjects: Set<string>)
    (input: CoverageInput)
    : ProjectIngest =
    let reading = readPressure ()

    if refusesIngest reading then
        // The daemon must not grow on a machine critically short of memory: the receipt is
        // refused, and the project is owed a run that ingests, as for any receipt that did
        // not ingest (FSHW-48).
        let refused =
            { Project = input.Project
              Reason =
                $"runtime coverage ingest refused under memory pressure (%s{PressureReading.describe reading}), so the daemon does not grow further" }

        Logging.warn "test-prune" $"%s{input.Project}: %s{refused.Reason}"

        // A full receipt was to replace the project's evidence; keeping the old rows would
        // let a stale baseline stand in for this run.
        if input.Scope = CoverageRunScope.Full then
            invalidateCoverageReceiptFailure db refused

        ProjectIngest.Refused refused
    else
        PostRunStep.timed runId $"coverage ingest %s{input.Project}" (fun () ->
            // Read from the file by each step that needs it, never held (FSHW-48).
            let rows = readCoberturaFile input.RawPath

            match coverageMissingFromFullReceipt db input rows with
            | Some missing ->
                Logging.warn "test-prune" $"%s{input.Project}: %s{missing.Reason}; its prior runtime coverage is kept"
                ProjectIngest.MeasuredNothing missing
            | None ->
                // Runtime selection needs every configured project's provenance, including
                // projects excluded from the consumer ratchet.
                ingestRuntimeCoverageRows db (Some repoRoot) input.Project input.Scope runId rows
                |> ignore

                if input.IncludeInRatchet && Set.contains input.Project enabledRatchetProjects then
                    let result = ingestCoberturaRows db (Some repoRoot) rows
                    persistProjectRatchetCoverage db repoRoot input rows
                    ProjectIngest.Ingested(Some result)
                else
                    removeProjectRatchetCoverage db input.Project |> ignore
                    ProjectIngest.Ingested None)

let internal ingestAndEmitCoverageForProjects
    (readPressure: unit -> PressureReading)
    (db: Database)
    (repoRoot: string)
    (runId: string)
    (enabledRatchetProjects: Set<string>)
    (coverageOutput: string option)
    (inputs: CoverageInput list)
    : CoverageIngestOutcome =
    let existing = inputs |> List.filter (fun input -> File.Exists input.RawPath)

    let legacyOutputInvalidated, removedContributions =
        if coverageOutput.IsNone && inputs.IsEmpty && Set.isEmpty enabledRatchetProjects then
            false, 0
        else
            PostRunStep.timed runId "coverage ratchet prune" (fun () ->
                invalidateLegacyRatchetOutput db coverageOutput, pruneProjectRatchetCoverage db enabledRatchetProjects)

    let accepted, failures, coverageMissing =
        (([], [], []), existing)
        ||> List.fold (fun (accepted, failures, coverageMissing) input ->
            try
                match ingestProject readPressure db repoRoot runId enabledRatchetProjects input with
                | ProjectIngest.Ingested ratchetResult -> (input, ratchetResult) :: accepted, failures, coverageMissing
                | ProjectIngest.MeasuredNothing missing -> accepted, failures, missing :: coverageMissing
                | ProjectIngest.Refused refused -> accepted, refused :: failures, coverageMissing
            with ex ->
                // A malformed FULL receipt has the same replacement semantics as
                // a missing one: neither runtime selection nor the consumer ratchet
                // may retain this project's prior complete evidence.
                if input.Scope = CoverageRunScope.Full then
                    try
                        removeProjectRatchetCoverage db input.Project |> ignore
                    with cleanupEx ->
                        Logging.error
                            "test-prune"
                            $"failed to revoke prior ratchet coverage for %s{input.Project}: %s{cleanupEx.Message}"

                let failure =
                    { Project = input.Project
                      Reason = $"%s{ex.GetType().Name}: %s{ex.Message}" }

                Logging.error
                    "test-prune"
                    $"runtime coverage post-processing failed for %s{input.Project}: %s{failure.Reason}"

                accepted, failure :: failures, coverageMissing)

    let ratchetInputs =
        accepted
        |> List.choose (fun (input, result) -> result |> Option.map (fun r -> input, r))

    let results = ratchetInputs |> List.map snd

    PostRunStep.timed runId "coverage emit" (fun () ->
        try

            let totalIngested = results |> List.sumBy (fun r -> r.Ingested)
            let totalSkipped = results |> List.sumBy (fun r -> r.Skipped)

            // Cold-start guard: emitting while the graph is still indexing writes a partial
            // cobertura that DROPS every not-yet-indexed file's coverage, clobbering a prior good
            // emission and failing the ratchet. Skip — the DB persists and max-merges, so a later
            // warm run emits in full.
            match coverageOutput with
            | None -> ()
            | Some _ when
                not legacyOutputInvalidated
                && removedContributions = 0
                && not ratchetInputs.IsEmpty
                && symbolGraphLooksIncomplete totalIngested totalSkipped
                ->
                Logging.warn
                    "test-prune"
                    $"coverage: only %d{totalIngested} of %d{totalIngested + totalSkipped} lines mapped to a symbol — symbol graph still indexing; skipping emit to avoid a partial snapshot (will emit once warm)."
            | Some out ->
                let written = writeProjectRatchetCobertura db out

                // An old shared file has no project identity. Once the eligible set
                // shrinks, preserving that file would preserve the removed project's
                // contribution. Absence is the only honest empty aggregate.
                if
                    not written
                    && (legacyOutputInvalidated
                        || Set.isEmpty enabledRatchetProjects
                        || removedContributions > 0)
                then
                    File.Delete out
        with ex ->
            Logging.error "test-prune" $"coverage emission failed: %s{ex.Message}")

    { Failures = List.rev failures
      CoverageMissing = List.rev coverageMissing }

let internal ingestAndEmitCoverage
    (readPressure: unit -> PressureReading)
    (db: Database)
    (repoRoot: string)
    (runId: string)
    (coverageOutput: string option)
    (inputs: CoverageInput list)
    : CoverageIngestOutcome =
    let enabledProjects =
        inputs
        |> List.choose (fun input -> if input.IncludeInRatchet then Some input.Project else None)
        |> Set.ofList

    ingestAndEmitCoverageForProjects readPressure db repoRoot runId enabledProjects coverageOutput inputs

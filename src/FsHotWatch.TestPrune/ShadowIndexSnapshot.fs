/// The symbol index as it was at a launch, for a trace shadow computed beside the run
/// (`TraceShadow.atLaunch`). Analyses keep folding into the index while tests run, and a query of
/// `Database` opens its own connection, so later queries would answer from a newer index.
///
/// Pinning opens one read transaction, which copies nothing and blocks no writer. `Read` then
/// copies the pinned pages with SQLite's backup API and answers from the copy.
module internal FsHotWatch.TestPrune.ShadowIndexSnapshot

open System
open System.IO
open Microsoft.Data.Sqlite
open TestPrune.Database
open TestPrune.ImpactAnalysis
open TestPrune.Trace

/// The one copy, beside the index at `dbPath`. A fixed name: a daemon stopped while it holds a
/// copy leaves one file, which the next shadow replaces, never one per stop.
let copyPathOf (dbPath: string) : string = dbPath + ".trace-shadow"

let private deleteCopy (copyPath: string) =
    ImpactDbPool.clear copyPath

    for ext in [ ""; "-wal"; "-shm" ] do
        File.Delete(copyPath + ext)

let private execute (conn: SqliteConnection) (sql: string) =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    cmd.ExecuteScalar() |> ignore

/// Pin `db` as it is now. `seeds` and `changedFiles` are the launch's own (`ShadowFallbacks`).
let pin (db: Database) (seeds: string list) (changedFiles: string list) : IPinnedIndex =
    let dbPath =
        use conn = db.OpenConnection()
        conn.DataSource

    // Not pooled: disposing it ends the transaction with the connection.
    let source =
        new SqliteConnection(ImpactDbPool.connectionString dbPath + ";Pooling=False")

    source.Open()
    execute source "BEGIN"
    // The transaction's snapshot is taken by its first read.
    execute source "SELECT COUNT(*) FROM sqlite_master"

    let copyPath = copyPathOf dbPath

    { new IPinnedIndex with
        member _.Read() =
            deleteCopy copyPath

            do
                use target = new SqliteConnection(ImpactDbPool.connectionString copyPath)
                target.Open()
                source.BackupDatabase target

            // The pages are copied: hold the live index's log back no longer.
            execute source "ROLLBACK"

            let copy = Database(copyPath, db.WalkPolicy)
            let symbols = TestPrune.Ports.toSymbolStore copy

            { UniverseOf = fun project -> symbols.GetTestMethodsInProjects [ project ]
              Versions = TraceIngest.versionHashes symbols
              Fallbacks =
                // R6 walks a seed traces cannot verify with the static selection's own
                // query; R7 applies the static file rules to changed files no trace claims.
                { Seeds = seeds
                  ChangedFiles = changedFiles
                  StaticWalk = fun seeds -> (copy.QueryAffectedSelection seeds).Tests
                  FileFallback =
                    fun files ->
                        match selectTests symbols files Map.empty |> fst with
                        | RunAll _ -> None
                        | RunSubset tests -> Some tests
                  IsIndexed = fun file -> (symbols.GetFileKey file).IsSome
                  AttributesOf = fun symbol -> symbols.GetAttributesForSymbol symbol |> List.map fst } }

        member _.Dispose() =
            source.Dispose()
            deleteCopy copyPath }

/// Cobertura coverage ingest into the `coverage_points` table.
///
/// Microsoft's `dotnet test --coverage` (and MTP's `coverage | xml | cobertura`)
/// emit a Cobertura document whose `<line>` set equals the PDB's span-expanded
/// sequence points — deterministic and complete. We parse those line/hit pairs
/// and feed each into `Database.RecordCoverage`, which resolves the containing
/// symbol and stores the hit symbol-relative (so it survives source edits).
///
/// This lives in TestPrune.Core (NOT FsHotWatch) so the DB and its ingest stay in one
/// place, and deliberately does not depend on FsHotWatch.TestPrune's `CoverageMerge`,
/// which is plugin-local and line-keyed.
module TestPrune.Coverage

open System
open System.Globalization
open System.Collections.Generic
open System.IO
open System.Xml
open System.Xml.Linq
open TestPrune.Database

/// Outcome of one `ingestCobertura` pass. `Ingested` counts the coverage points that
/// resolved to a containing symbol and were stored; `Skipped` counts those that had no
/// preceding symbol to anchor to and were dropped.
///
/// Named (not anonymous) deliberately: an anonymous record has no stable, cross-build
/// name, so TestPrune's own AST impact analysis cannot see a caller's coupling to this
/// shape — the very blind spot `TestPrune.Analyzers` (TP001) exists to flag.
type CoverageIngestSummary = { Ingested: int; Skipped: int }

/// Per-file coverage tally. `Total` is every coverable point stored for the file
/// (covered or not); `Covered` is the subset with `hits > 0`.
///
/// Named for the same reason as `CoverageIngestSummary` — see TP001.
type FileCoverageSummary = { Covered: int; Total: int }

/// Whether a report describes every test in its project or only an impact-selected
/// subset. Only a full report may replace prior runtime evidence.
type CoverageRunScope =
    | Full
    | Partial

let private xn (s: string) = XName.Get s

/// The current element's attribute `name`, or "" when it has none (which no number parses).
let private attrOf (xml: XmlReader) (name: string) =
    xml.GetAttribute name |> Option.ofObj |> Option.defaultValue ""

let private tryParseInt (s: string) =
    match Int32.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture) with
    | true, v -> Some v
    | false, _ -> None

/// Read a Cobertura document from `reader` as EVERY `(filename, lineNumber, hits)` row
/// found under any `<class>`, with NO deduplication, one row at a time. A file's lines
/// legitimately appear across multiple `<class>` blocks (F# closures / inner method
/// groupings) and the same line number can recur with different hit counts: preserving
/// all of them lets the downstream max-merge in `RecordCoverage` pick the true maximum.
/// Malformed / non-numeric rows are skipped silently so one bad entry doesn't nuke the
/// whole ingest; a document that is not well-formed XML raises `XmlException` when the
/// read reaches the fault.
///
/// Streamed, never held (FSHW-48): a full suite's reports run to gigabytes, and reading
/// one whole into a string, a document and a list grew a daemon to 39 GB. The sequence
/// is lazy and holds a reader buffer and the enclosing classes' filenames; each
/// enumeration reads `reader` from where it stands, so enumerate it once. A row's
/// filename is its innermost enclosing `<class>`'s. An empty or blank report has no rows.
let readCobertura (reader: TextReader) : seq<string * int * int> =
    seq {
        // An empty or blank report (an aborted run writes one) has no rows, where an XML
        // reader would raise "Root element is missing".
        while reader.Peek() >= 0 && Char.IsWhiteSpace(char (reader.Peek())) do
            reader.Read() |> ignore

        if reader.Peek() >= 0 then
            // DTDs are ignored, never fetched: a report is data, and its `<!DOCTYPE>`
            // (the original Cobertura writes one) names a URL.
            let settings =
                XmlReaderSettings(DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CloseInput = false)

            use xml = XmlReader.Create(reader, settings)
            let classes = Stack<string>()

            while xml.Read() do
                match xml.NodeType with
                | XmlNodeType.Element when xml.LocalName = "class" && xml.NamespaceURI = "" ->
                    if not xml.IsEmptyElement then
                        classes.Push(attrOf xml "filename")
                | XmlNodeType.EndElement when xml.LocalName = "class" && xml.NamespaceURI = "" ->
                    classes.Pop() |> ignore
                | XmlNodeType.Element when xml.LocalName = "line" && xml.NamespaceURI = "" && classes.Count > 0 ->
                    match tryParseInt (attrOf xml "number"), tryParseInt (attrOf xml "hits") with
                    | Some n, Some h -> yield classes.Peek(), n, h
                    | _ -> ()
                | _ -> ()
    }

/// `readCobertura` over the report at `path`, opened afresh by each enumeration and
/// closed when it ends: the rows can be read more than once, each time from the file.
let readCoberturaFile (path: string) : seq<string * int * int> =
    seq {
        use reader = new StreamReader(path)
        yield! readCobertura reader
    }

/// `readCobertura` over a document already in memory, read afresh by each enumeration:
/// a malformed document raises when its rows are read, not when they are asked for.
let private readCoberturaText (xml: string) : seq<string * int * int> =
    seq {
        use reader = new StringReader(xml)
        yield! readCobertura reader
    }

/// Every row `readCobertura` reads from `xml`, as a list. For a document already in
/// memory; a report on disk is read with `readCoberturaFile`, which never holds it.
let parseCobertura (xml: string) : (string * int * int) list = readCoberturaText xml |> Seq.toList

/// Path normalization: `symbols.source_file` is stored REPO-RELATIVE
/// (AstAnalyzer.normalizeSymbolPaths runs `Path.GetRelativePath(repoRoot, _)`),
/// whereas Cobertura `filename` attributes are ABSOLUTE. To match a coverage row
/// to a stored symbol we convert the cobertura path back to the same repo-relative
/// form. When `repoRoot` is supplied we relativize against it; otherwise the
/// filename is assumed already repo-relative (or test paths chosen to match) and
/// is used verbatim. Either way separators are normalized to the DB's form.
let private normalizeFilename (repoRoot: string option) (filename: string) =
    // GetRelativePath emits the platform separator — the same convention
    // AstAnalyzer.normalizeSymbolPaths used when indexing, so the result matches.
    match repoRoot with
    | Some root when Path.IsPathRooted filename -> Path.GetRelativePath(root, filename)
    | _ -> filename

/// Ingest Cobertura rows into `db.coverage_points`. Normalizes each row's path and
/// streams the rows into `db.RecordCoverageBatch` (one connection + transaction), which
/// max-merges each line symbol-relative by `(symbol_id, line_offset)`. A line with no
/// preceding symbol is skipped (per-file fallback is a later phase). Returns how many
/// rows mapped to a symbol (`Ingested`) vs were skipped for lack of one (`Skipped`).
/// The rows are read once, as they are stored: pass `readCoberturaFile` to ingest a
/// report without holding it.
///
/// `repoRoot` (optional): when the cobertura `filename`s are absolute paths from a
/// real run, pass the repo root so they relativize to match `symbols.source_file`.
let ingestCoberturaRows
    (db: Database)
    (repoRoot: string option)
    (rows: seq<string * int * int>)
    : CoverageIngestSummary =
    let ingested, skipped =
        rows
        |> Seq.map (fun (file, line, hits) -> (normalizeFilename repoRoot file, line, hits))
        |> db.RecordCoverageBatch

    { Ingested = ingested
      Skipped = skipped }

/// `ingestCoberturaRows` over a document already in memory.
let ingestCobertura (db: Database) (repoRoot: string option) (xml: string) : CoverageIngestSummary =
    ingestCoberturaRows db repoRoot (readCoberturaText xml)

/// Preserve which test project executed each source file. Runtime attribution is
/// intentionally file/project-granular: merged Cobertura cannot identify a test
/// method, but it can safely widen selection to the covering project. The rows are read
/// once and only the distinct covered files are kept.
let ingestRuntimeCoverageRows
    (db: Database)
    (repoRoot: string option)
    (testProject: string)
    (scope: CoverageRunScope)
    (runId: string)
    (rows: seq<string * int * int>)
    : int =
    // Revoke a full run's prior evidence BEFORE reading the replacement. This is
    // intentionally a separate committed transaction: malformed XML, process
    // termination, or a later marker-write failure must leave the project
    // durably unavailable rather than preserving a stale usable baseline.
    match scope with
    | Full -> db.InvalidateRuntimeCoverage(testProject)
    | Partial -> ()

    let coveredFiles = HashSet<string>()

    for file, _, hits in rows do
        if hits > 0 then
            coveredFiles.Add(normalizeFilename repoRoot file) |> ignore

    // The caller owns run trust: Full means it has a successful, complete
    // project receipt. Such a run may honestly cover zero production files, in
    // which case replacing with [] and advancing the watermark is required.
    match scope with
    | Full -> db.ReplaceRuntimeCoverage(testProject, runId, coveredFiles)
    | Partial -> db.MergeRuntimeCoverage(testProject, coveredFiles)

    coveredFiles.Count

/// `ingestRuntimeCoverageRows` over a document already in memory.
let ingestRuntimeCoverage
    (db: Database)
    (repoRoot: string option)
    (testProject: string)
    (scope: CoverageRunScope)
    (runId: string)
    (xml: string)
    : int =
    ingestRuntimeCoverageRows db repoRoot testProject scope runId (readCoberturaText xml)

/// Emit a minimal, well-formed Cobertura document from the CURRENT coverage state
/// in `db`. One `<package>`/`<class>` per covered file; each `<line>`'s number is
/// `db.GetFileCoverage`'s DERIVED absolute line (`symbol.line_start + line_offset`),
/// so a symbol that moved since ingest is reported at its new position — the output
/// is never stale and needs no remap pass. The document round-trips cleanly through
/// `parseCobertura` (same `(file, line, hits)` set it was built from).
let emitCobertura (db: Database) : string =
    let classes =
        db.GetCoveredFiles()
        |> List.map (fun file ->
            let lines =
                db.GetFileCoverage file
                |> List.map (fun (line, hits) ->
                    XElement(
                        xn "line",
                        XAttribute(xn "number", line),
                        XAttribute(xn "hits", hits),
                        XAttribute(xn "branch", "false")
                    ))

            XElement(
                xn "package",
                XAttribute(xn "name", file),
                XElement(
                    xn "classes",
                    XElement(
                        xn "class",
                        XAttribute(xn "filename", file),
                        XAttribute(xn "name", file),
                        XElement(xn "lines", lines)
                    )
                )
            ))

    let doc = XDocument(XElement(xn "coverage", XElement(xn "packages", classes)))

    doc.ToString()

/// Per-file coverage tally read from the current DB state. `Total` is the number of
/// coverable points stored for the file (every ingested line, covered or not);
/// `Covered` is the subset with `hits > 0`.
let fileCoverageSummary (db: Database) (file: string) : FileCoverageSummary =
    let rows = db.GetFileCoverage file
    let total = List.length rows
    let covered = rows |> List.filter (fun (_, hits) -> hits > 0) |> List.length
    { Covered = covered; Total = total }

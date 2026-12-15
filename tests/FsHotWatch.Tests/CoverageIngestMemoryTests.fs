/// A nightly replay's coverage ingest grew an fshw daemon to 39 GB (FSHW-48): every
/// project's report was read whole, parsed into a document and listed, several times over,
/// and the shared report was built as one document too. These tests pin the ingest's live
/// heap for a large coverage set, and its refusal to ingest under memory pressure.
module FsHotWatch.Tests.CoverageIngestMemoryTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.IdleExit
open FsHotWatch.TestPrune.CoverageArtifacts
open FsHotWatch.TestPrune.CoverageIngest
open FsHotWatch.Tests.TestHelpers
open TestPrune.AstAnalyzer
open TestPrune.Coverage
open TestPrune.Database

/// One declaration at line 1 of each generated file, so every covered line maps.
let private seedFiles (db: Database) (files: int) =
    let symbols =
        [ for file in 0 .. files - 1 ->
              { FullName = $"F%d{file}.value"
                Kind = SymbolKind.Value
                Location = InSource($"src/F%d{file}.fs", 1, 1, "h") } ]

    db.RebuildProjects([ AnalysisResult.Create(symbols, [], []) ])

/// What the parent passes the test binary so the child runs this one test and nothing else.
[<Literal>]
let private HeapPinFilter = "*keeps the live heap under 32 MB*"

/// Measure the ingest of a 200,000-line report: the live heap's largest growth while it
/// runs, after checking it stored and emitted every line.
let private measureLargeIngest () : int64 =
    withTempDir "cov-ingest-memory" (fun dir ->
        let files = 1_000
        let linesPerFile = 200
        let db = Database.create (Path.Combine(dir, "test.db"))
        seedFiles db files
        let rawPath = Path.Combine(dir, BaselineName)
        let sharedOut = Path.Combine(dir, "coverage", CoberturaName)
        HeapPin.writeLargeReport rawPath dir files linesPerFile

        let outcome, growth =
            HeapPin.peakLiveHeapGrowth (fun () ->
                ingestAndEmitCoverage
                    noMemoryPressure
                    db
                    dir
                    "run-large"
                    (Some sharedOut)
                    [ coverageInput "Large.Tests" true rawPath ])

        test <@ outcome.Failures.IsEmpty && outcome.CoverageMissing.IsEmpty @>
        // Everything it read was stored and emitted: the bound is not met by dropping rows.
        test <@ (readCoberturaFile sharedOut |> Seq.length) = files * linesPerFile @>
        test <@ db.GetRuntimeCoverageProjects [ "src/F999.fs" ] = [ "Large.Tests" ] @>
        growth)

type ``Coverage ingest memory``() =

    // 200,000 covered lines: a report of about 12 MB on disk. Read whole, as before
    // FSHW-48, the ingest's live heap peaked at 170 MB (14 times the report, so a few GB of
    // reports made the 39 GB daemon). Streamed, it holds a reader buffer and one row at a
    // time, and writes the shared report as it reads it: 3.4 MB alone in the process.
    // `GC.GetTotalMemory` counts the whole process, and in the full suite the daemons and
    // timers other tests leave behind read as more than 48 MB of it, so the measurement
    // runs in a child process of this test binary that runs only this test. The bound is
    // nine times the streamed reading; the old ingest fails it by five times.
    [<Fact(Timeout = HeapPin.TestCapMs)>]
    member _.``ingesting and emitting a large coverage set keeps the live heap under 32 MB``() =
        HeapPin.growthInOwnProcess HeapPinFilter measureLargeIngest
        |> Option.iter (fun growth -> test <@ growth < 32L * 1024L * 1024L @>)

module ``Coverage ingest under memory pressure`` =

    let private report (repoRoot: string) (lines: (int * int) list) =
        let filename = Path.Combine(repoRoot, "src", "Foo.fs")

        let body =
            lines
            |> List.map (fun (n, h) -> $"<line number=\"%d{n}\" hits=\"%d{h}\" />")
            |> String.concat ""

        $"<coverage><packages><package name=\"p\"><classes><class name=\"Foo\" filename=\"%s{filename}\"><lines>%s{body}</lines></class></classes></package></packages></coverage>"

    let private seededDb (dir: string) =
        let db = Database.create (Path.Combine(dir, "test.db"))

        db.RebuildProjects(
            [ AnalysisResult.Create(
                  [ { FullName = "Foo.bar"
                      Kind = SymbolKind.Value
                      Location = InSource("src/Foo.fs", 10, 12, "h") } ],
                  [],
                  []
              ) ]
        )

        db

    // The daemon must not grow further on a machine already short of memory: it refuses
    // the ingest, says which reading it refused on, and the project is owed a run that
    // ingests, as for any receipt that did not ingest.
    [<Fact>]
    let ``a project read under memory pressure is refused, not ingested`` () =
        withTempDir "cov-ingest-pressure" (fun dir ->
            let db = seededDb dir
            let rawPath = Path.Combine(dir, BaselineName)
            File.WriteAllText(rawPath, report dir [ (10, 3) ])

            let outcome =
                ingestAndEmitCoverage
                    (fun () -> PressureReading.KernelLevel 4)
                    db
                    dir
                    "run-pressed"
                    None
                    [ coverageInput "Foo.Tests" true rawPath ]

            test <@ outcome.Failures |> List.map _.Project = [ "Foo.Tests" ] @>

            test
                <@
                    outcome.Failures.Head.Reason.Contains(
                        "kernel memory-pressure level 4 (critical)",
                        StringComparison.Ordinal
                    )
                @>

            test <@ db.GetRuntimeCoverageProjects [ "src/Foo.fs" ] |> List.isEmpty @>
            test <@ db.GetCoveredFiles() |> List.isEmpty @>)

    // A full receipt refused under pressure revokes the project's prior evidence, as a
    // receipt that did not ingest does: the run that would have replaced it happened, so
    // keeping the old rows would let a stale baseline stand in for it.
    [<Fact>]
    let ``a full receipt refused under pressure revokes the project's prior runtime coverage`` () =
        withTempDir "cov-ingest-pressure-revokes" (fun dir ->
            let db = seededDb dir
            let rawPath = Path.Combine(dir, BaselineName)
            File.WriteAllText(rawPath, report dir [ (10, 3) ])

            ingestAndEmitCoverage noMemoryPressure db dir "run-calm" None [ coverageInput "Foo.Tests" true rawPath ]
            |> ignore

            test <@ db.GetRuntimeCoverageProjects [ "src/Foo.fs" ] = [ "Foo.Tests" ] @>

            ingestAndEmitCoverage
                (fun () -> PressureReading.GcHighLoad true)
                db
                dir
                "run-pressed"
                None
                [ coverageInput "Foo.Tests" true rawPath ]
            |> ignore

            test <@ db.GetRuntimeCoverageProjects [ "src/Foo.fs" ] |> List.isEmpty @>)

    // A partial receipt never replaces evidence, so refusing one revokes nothing: the
    // project's prior runtime coverage stands, and the refusal is still a failure.
    [<Fact>]
    let ``a partial receipt refused under pressure keeps the project's prior runtime coverage`` () =
        withTempDir "cov-ingest-pressure-partial" (fun dir ->
            let db = seededDb dir
            let baseline = Path.Combine(dir, BaselineName)
            let partial = Path.Combine(dir, PartialName)
            File.WriteAllText(baseline, report dir [ (10, 3) ])
            File.WriteAllText(partial, report dir [ (11, 1) ])

            ingestAndEmitCoverage noMemoryPressure db dir "run-calm" None [ coverageInput "Foo.Tests" true baseline ]
            |> ignore

            let outcome =
                ingestAndEmitCoverage
                    (fun () -> PressureReading.KernelLevel 4)
                    db
                    dir
                    "run-pressed"
                    None
                    [ coverageInput "Foo.Tests" true partial ]

            test <@ outcome.Failures |> List.map _.Project = [ "Foo.Tests" ] @>
            test <@ db.GetRuntimeCoverageProjects [ "src/Foo.fs" ] = [ "Foo.Tests" ] @>)

    // The macOS kernel's warning level is where a busy build machine sits for long
    // stretches; a streamed ingest takes a few MB there, so it is not refused.
    [<Fact>]
    let ``a warning-level reading does not refuse the ingest`` () =
        withTempDir "cov-ingest-pressure-warning" (fun dir ->
            let db = seededDb dir
            let rawPath = Path.Combine(dir, BaselineName)
            File.WriteAllText(rawPath, report dir [ (10, 3) ])

            let outcome =
                ingestAndEmitCoverage
                    (fun () -> PressureReading.KernelLevel 2)
                    db
                    dir
                    "run-warning"
                    None
                    [ coverageInput "Foo.Tests" true rawPath ]

            test <@ outcome.Failures.IsEmpty @>
            test <@ db.GetRuntimeCoverageProjects [ "src/Foo.fs" ] = [ "Foo.Tests" ] @>)

    // Pressure is read before each project, so a project ingested before the machine
    // came under pressure keeps its coverage, and one after it is refused.
    [<Fact>]
    let ``pressure is read before each project`` () =
        withTempDir "cov-ingest-pressure-each" (fun dir ->
            let db = seededDb dir
            let first = Path.Combine(dir, "first.xml")
            let second = Path.Combine(dir, "second.xml")
            File.WriteAllText(first, report dir [ (10, 3) ])
            File.WriteAllText(second, report dir [ (11, 1) ])

            let readings =
                Collections.Generic.Queue [ PressureReading.KernelLevel 1; PressureReading.KernelLevel 4 ]

            let outcome =
                ingestAndEmitCoverage
                    (fun () -> readings.Dequeue())
                    db
                    dir
                    "run-mixed"
                    None
                    [ coverageInput "First.Tests" true first
                      coverageInput "Second.Tests" true second ]

            test <@ outcome.Failures |> List.map _.Project = [ "Second.Tests" ] @>
            test <@ db.GetRuntimeCoverageProjects [ "src/Foo.fs" ] = [ "First.Tests" ] @>)

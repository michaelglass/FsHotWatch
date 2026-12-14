/// A nightly replay's coverage ingest grew an fshw daemon to 39 GB (FSHW-48): every
/// project's report was read whole, parsed into a document and listed, several times over,
/// and the shared report was built as one document too. These tests pin the ingest's live
/// heap for a large coverage set, and its refusal to ingest under memory pressure.
module FsHotWatch.Tests.CoverageIngestMemoryTests

open System
open System.IO
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch.IdleExit
open FsHotWatch.TestPrune.CoverageArtifacts
open FsHotWatch.TestPrune.CoverageIngest
open FsHotWatch.Tests.TestHelpers
open TestPrune.AstAnalyzer
open TestPrune.Coverage
open TestPrune.Database

/// Write a Cobertura report of `files` source files under `repoRoot/src`, each with
/// `linesPerFile` lines, straight to disk: the test never holds the document either.
let private writeLargeReport (path: string) (repoRoot: string) (files: int) (linesPerFile: int) =
    use writer = new StreamWriter(path)
    writer.Write "<?xml version=\"1.0\"?><coverage><packages><package name=\"Large\"><classes>"

    for file in 0 .. files - 1 do
        let filename = Path.Combine(repoRoot, "src", $"F%d{file}.fs")
        writer.Write $"<class name=\"F%d{file}\" filename=\"%s{filename}\"><lines>"

        for line in 1..linesPerFile do
            writer.Write $"<line number=\"%d{line}\" hits=\"%d{line % 4}\" />"

        writer.Write "</lines></class>"

    writer.Write "</classes></package></packages></coverage>"

/// One declaration at line 1 of each generated file, so every covered line maps.
let private seedFiles (db: Database) (files: int) =
    let symbols =
        [ for file in 0 .. files - 1 ->
              { FullName = $"F%d{file}.value"
                Kind = SymbolKind.Value
                Location = InSource($"src/F%d{file}.fs", 1, 1, "h") } ]

    db.RebuildProjects([ AnalysisResult.Create(symbols, [], []) ])

/// The largest live managed heap seen while `work` runs, above the live heap before it:
/// a sampler forces a full collection every 50 ms and reads what survived it.
let private peakLiveHeapGrowth (work: unit -> 'T) : 'T * int64 =
    let baseline = GC.GetTotalMemory true
    let peak = ref baseline
    use stop = new ManualResetEventSlim false

    let sampler =
        Thread(
            (fun () ->
                while not (stop.Wait 50) do
                    peak.Value <- max peak.Value (GC.GetTotalMemory true)),
            IsBackground = true
        )

    sampler.Start()

    let result =
        try
            work ()
        finally
            stop.Set()
            sampler.Join()

    result, max peak.Value (GC.GetTotalMemory true) - baseline

/// Set in the child process that measures the ingest: the file it writes its reading to.
[<Literal>]
let private HeapPinOutEnv = "FSHW_HEAP_PIN_OUT"

/// What the parent passes the test binary so the child runs this one test and nothing else.
[<Literal>]
let private HeapPinFilter = "*keeps the live heap under 32 MB*"

/// A child's wait: the ingest took 9 s alone and 28 s in a loaded full run, plus the
/// child's own start. The test's cap sits above it.
[<Literal>]
let private HeapPinChildWaitMs = 240_000

[<Literal>]
let private HeapPinTestCapMs = 300_000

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
        writeLargeReport rawPath dir files linesPerFile

        let outcome, growth =
            peakLiveHeapGrowth (fun () ->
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

/// Run this test again in a child process of the test binary, alone, and return the
/// growth it measured. The child drops the parent's profiler, startup hook and trace
/// settings: it reports to nobody, and a profiler's own allocations would read as the
/// ingest's.
let private measureInChild () : int64 =
    let out = FsHotWatch.TestRoots.TestRoot.freshPath "heap-pin" + ".txt"
    let exe = FsHotWatch.TestRoots.TestBinary.path "FsHotWatch.Tests"
    let psi = Diagnostics.ProcessStartInfo(exe)
    psi.ArgumentList.Add "--filter-method"
    psi.ArgumentList.Add HeapPinFilter
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.Environment[HeapPinOutEnv] <- out
    psi.Environment["CORECLR_ENABLE_PROFILING"] <- "0"

    for name in List.ofSeq psi.Environment.Keys do
        if
            name.StartsWith("TESTPRUNE_TRACE_", StringComparison.Ordinal)
            || name = "DOTNET_STARTUP_HOOKS"
        then
            psi.Environment.Remove name |> ignore

    use child = Diagnostics.Process.Start psi
    let stdout = child.StandardOutput.ReadToEndAsync()
    let stderr = child.StandardError.ReadToEndAsync()

    if not (child.WaitForExit HeapPinChildWaitMs) then
        child.Kill true
        failwith $"the heap pin's child did not finish in %d{HeapPinChildWaitMs} ms"

    child.WaitForExit()

    if child.ExitCode <> 0 || not (File.Exists out) then
        failwith $"the heap pin's child exited %d{child.ExitCode}:\n%s{stdout.Result}\n%s{stderr.Result}"

    let growth = File.ReadAllText out |> Int64.Parse
    File.Delete out
    growth

type ``Coverage ingest memory``() =

    // 200,000 covered lines: a report of about 12 MB on disk. Read whole, as before
    // FSHW-48, the ingest's live heap peaked at 170 MB (14 times the report, so a few GB of
    // reports made the 39 GB daemon). Streamed, it holds a reader buffer and one row at a
    // time, and writes the shared report as it reads it: 3.4 MB alone in the process.
    // `GC.GetTotalMemory` counts the whole process, and in the full suite the daemons and
    // timers other tests leave behind read as more than 48 MB of it, so the measurement
    // runs in a child process of this test binary that runs only this test. The bound is
    // nine times the streamed reading; the old ingest fails it by five times.
    [<Fact(Timeout = HeapPinTestCapMs)>]
    member _.``ingesting and emitting a large coverage set keeps the live heap under 32 MB``() =
        match Environment.GetEnvironmentVariable HeapPinOutEnv with
        | null
        | "" ->
            let growth = measureInChild ()
            test <@ growth < 32L * 1024L * 1024L @>
        | out -> File.WriteAllText(out, string (measureLargeIngest ()))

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

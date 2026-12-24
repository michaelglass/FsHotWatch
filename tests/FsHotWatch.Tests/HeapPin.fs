/// A pin on the live heap one step of a run may take, measured in a process of its own:
/// `GC.GetTotalMemory` counts the whole process, and in the full suite the daemons and
/// timers other tests leave behind read as tens of MB of it.
module FsHotWatch.Tests.HeapPin

open System
open System.IO
open System.Text.Json
open System.Threading

/// Write a Cobertura report of `files` source files under `repoRoot/src`, each with
/// `linesPerFile` lines, straight to disk: the test never holds the document either.
let writeLargeReport (path: string) (repoRoot: string) (files: int) (linesPerFile: int) =
    use writer = new StreamWriter(path)
    writer.Write "<?xml version=\"1.0\"?><coverage><packages><package name=\"Large\"><classes>"

    for file in 0 .. files - 1 do
        let filename = Path.Combine(repoRoot, "src", $"F%d{file}.fs")
        writer.Write $"<class name=\"F%d{file}\" filename=\"%s{filename}\"><lines>"

        for line in 1..linesPerFile do
            writer.Write $"<line number=\"%d{line}\" hits=\"%d{line % 4}\" />"

        writer.Write "</lines></class>"

    writer.Write "</classes></package></packages></coverage>"

/// The largest `read ()` seen while `work` runs, read every `everyMs`, above the one before it.
let private peakGrowth (everyMs: int) (read: unit -> int64) (work: unit -> 'T) : 'T * int64 =
    let baseline = read ()
    let peak = ref baseline
    use stop = new ManualResetEventSlim false

    let sampler =
        Thread(
            (fun () ->
                while not (stop.Wait everyMs) do
                    peak.Value <- max peak.Value (read ())),
            IsBackground = true
        )

    sampler.Start()

    let result =
        try
            work ()
        finally
            stop.Set()
            sampler.Join()

    result, max peak.Value (read ()) - baseline

/// The largest live managed heap seen while `work` runs, above the live heap before it:
/// a sampler forces a full collection every 50 ms and reads the heap after it.
let peakLiveHeapGrowth (work: unit -> 'T) : 'T * int64 =
    peakGrowth 50 (fun () -> GC.GetTotalMemory true) work

/// The same, read every 500 ms, for `work` of many seconds that allocates on several threads: only what the sampler's own
/// collection left. `GC.GetTotalMemory` adds what was allocated since, garbage included.
let peakSurvivingHeapGrowth (work: unit -> 'T) : 'T * int64 =
    peakGrowth
        500
        (fun () ->
            GC.Collect(2, GCCollectionMode.Forced, true)
            let gc = GC.GetGCMemoryInfo GCKind.FullBlocking
            gc.HeapSizeBytes - gc.FragmentedBytes)
        work

/// Set in the child process that measures: the file it writes its reading to.
[<Literal>]
let private OutEnv = "FSHW_HEAP_PIN_OUT"

/// A child's wait: the coverage ingest took 9 s alone and 28 s in a loaded full run, plus
/// the child's own start. One pair of scans of `CheckMemoryTests` took 42 to 72 s alone and passed
/// 240 s in a full run, before its files were halved. A test's cap (`TestHelpers.HeapPinTestCapMs`) sits above it.
[<Literal>]
let private ChildWaitMs = 420_000

/// Run the one test `filter` selects again in a child process of the test binary, alone,
/// and return what it measured. The child drops the parent's profiler, startup hook
/// and trace settings: it reports to nobody, and a profiler's own allocations would read
/// as the measured step's.
let private measureInChild<'T> (filter: string) : 'T =
    let out = FsHotWatch.TestRoots.TestRoot.freshPath "heap-pin" + ".txt"
    let exe = FsHotWatch.TestRoots.TestBinary.path "FsHotWatch.Tests"
    let psi = Diagnostics.ProcessStartInfo(exe)
    psi.ArgumentList.Add "--filter-method"
    psi.ArgumentList.Add filter
    // Never inherited: a test beside this one may have pointed the process's working directory at
    // a temp directory, and the child's runner crashes if that is deleted before it finishes.
    psi.WorkingDirectory <- Path.GetDirectoryName exe
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.Environment[OutEnv] <- out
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

    if not (child.WaitForExit ChildWaitMs) then
        child.Kill true
        failwith $"the heap pin's child did not finish in %d{ChildWaitMs} ms"

    child.WaitForExit()

    if child.ExitCode <> 0 || not (File.Exists out) then
        failwith $"the heap pin's child exited %d{child.ExitCode}:\n%s{stdout.Result}\n%s{stderr.Result}"

    let reading = File.ReadAllText out |> JsonSerializer.Deserialize<'T>
    File.Delete out
    reading

/// What `measure` reads (a growth, or a record of several) in a process that runs only the
/// test `filter` selects, which must be the calling test. `None` in that child process
/// itself: it has written its reading for the parent, which judges it.
let growthInOwnProcess (filter: string) (measure: unit -> 'T) : 'T option =
    match Environment.GetEnvironmentVariable OutEnv with
    | null
    | "" -> Some(measureInChild filter)
    | out ->
        File.WriteAllText(out, JsonSerializer.Serialize(measure ()))
        None

module FsHotWatch.Tests.ProcessReapingTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open FsHotWatch.Daemon
open FsHotWatch.Tests.TestHelpers

// the daemon must REAP the children its plugins spawned; the
// wedge self-heal restarts on the same graceful path as `fshw stop`, so a leak
// there re-creates the mess the operator was clearing with `kill -9`.
//
// It leaked on an ordering bug: the process registry is an `AsyncLocal`, visible
// only to ExecutionContexts captured AFTER it is set, and the daemon installed it
// in its CONSTRUCTOR — after the PluginHost and the scan/change mailboxes already
// existed. `ProcessRegistry.track` then silently dropped the child and `KillAll`
// reaped nothing.
//
// So the child is spawned from a PREPROCESSOR: preprocessors run INSIDE the scan
// (`performScan` -> `RunPreprocessors`), on a worker whose context was once blind to the
// registry. Spawning from the test thread proves nothing — that thread is the one
// that installed it.

/// Spawns a long-lived child the way `ProcessHelper.runProcess` does
/// (`Process.Start` then `ProcessRegistry.track`), from whatever context the
/// daemon runs preprocessors in, and then HOLDS the preprocessor open until the
/// test releases it: the child must be observed while its work is still active.
///
/// `startDelay` holds the first call before it spawns, as a loaded box holds the scan
/// before it reaches its preprocessors.
[<WallClock("simulated work: the start delay stands in for a scan slowed by a loaded box; the test awaits the preprocessor's entry by event, never by the delay")>]
type private ChildSpawningPreprocessor
    (entered: ManualResetEventSlim, release: ManualResetEventSlim, returned: ManualResetEventSlim, startDelay: TimeSpan)
    =
    let spawned = ResizeArray<Process>()
    // Claimed and tested in one step: the daemon may run preprocessors from a scan and a
    // change batch at the same time, and only the first call may spawn.
    let mutable claimed = false

    member _.Spawned = lock spawned (fun () -> List.ofSeq spawned)

    interface FsHotWatch.Plugin.IFsHotWatchPreprocessor with
        member _.Name = "child-spawner"

        member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) (_repoRoot: string) =

            let changedFiles = repoFiles |> List.map FsHotWatch.RepoFiles.path

            let first =
                lock spawned (fun () ->
                    let first = not claimed
                    claimed <- true
                    first)

            if first then
                // FSHW-WAIT-001 ok: simulated work, a scan slowed by load; the test awaits `entered`.
                Thread.Sleep startDelay
                let psi = ProcessStartInfo("sleep", "120")
                psi.UseShellExecute <- false
                let p = Process.Start(psi)
                lock spawned (fun () -> spawned.Add p)
                FsHotWatch.ProcessRegistry.track p
                entered.Set()

                try
                    Assert.True(release.Wait(HangWait), "the fixture preprocessor must be released")
                finally
                    returned.Set()

            Ok
                { FsHotWatch.Plugin.PreprocessResult.Modified = changedFiles
                  Considered = changedFiles.Length
                  Failures = []
                  Evidence = "child-spawner" }

        member _.Dispose() = ()

/// A daemon over a one-file project, with `preprocessor` registered: a non-empty file
/// set makes the scan actually run preprocessors — from the scan worker's context.
let private withSpawningDaemon (preprocessor: ChildSpawningPreprocessor) (body: Daemon -> 'a) =
    withTempDir "reaping" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let checker = sharedChecker.Value
        let daemon = Daemon.createWith checker tmpDir oneShotDaemonOptions

        let sourceFile = Path.Combine(tmpDir, "src", "Lib.fs")
        File.WriteAllText(sourceFile, "module Lib\nlet x = 42\n")
        let absSource = Path.GetFullPath sourceFile

        let options, _ =
            scriptProjectOptions (
                checker,
                absSource,
                FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText absSource)
            )
            |> Async.RunSynchronously

        let options =
            { options with
                SourceFiles = Array.append options.SourceFiles [| absSource |] |> Array.distinct }

        daemon.RegisterProject(Path.Combine(tmpDir, "Test.fsproj"), options)
        daemon.RegisterPreprocessor(preprocessor)
        body daemon)

/// What a wait on the scan reports when the scan outlives `ScanProgressWaitMs`: the scan
/// is slow or hung, which says nothing about reaping.
let private scanStillRunning (stage: string) =
    TimeoutException
        $"the daemon's scan was still running after %d{ScanProgressWaitMs} ms and had not %s{stage}: a slow or hung scan, not a reaping failure"

/// Wait for the preprocessor to start its child while `scan` runs. A scan that ends first
/// never ran it: that fails at once, saying how the scan ended.
let private awaitPreprocessorEntry (entered: ManualResetEventSlim) (scan: Task<unit>) =
    WaitHandle.WaitAny([| entered.WaitHandle; (scan :> IAsyncResult).AsyncWaitHandle |], ScanProgressWaitMs)
    |> ignore

    if not entered.IsSet then
        match daemonStopped scan () with
        | Some how -> failwith $"the daemon's scan ended without its preprocessor starting a child: %s{how}"
        | None -> raise (scanStillRunning "reached its preprocessor")

/// Reap every child the fixture preprocessor started, through the handles it kept.
let private reapSpawned (preprocessor: ChildSpawningPreprocessor) =
    for child in preprocessor.Spawned do
        try
            if not child.HasExited then
                child.Kill(entireProcessTree = true)

            Assert.True(child.WaitForExit(HangWaitMs), "the fixture-owned child must be reaped")
        finally
            child.Dispose()

[<Fact(Timeout = ScanProgressTestCapMs)>]
let ``a child a finished scan left running is reaped before the scan retires`` () =
    // Released up front: the preprocessor returns at once, leaving its child running,
    // and the scan runs to the end.
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(true)
    use returned = new ManualResetEventSlim(false)

    let preprocessor =
        ChildSpawningPreprocessor(entered, release, returned, TimeSpan.Zero)

    try
        withSpawningDaemon preprocessor (fun daemon ->
            // Dispatch through the daemon's OWN scan machinery — not the test thread.
            let scan = Async.StartAsTask(daemon.ScanAll())

            if not (scan.Wait ScanProgressWaitMs) then
                raise (scanStillRunning "finished")

            // The scan runs in a child-process scope of its own. Its receipt settles only
            // after that scope has established that every child it tracked has exited.
            let child = Assert.Single(preprocessor.Spawned)
            Assert.True(child.HasExited, "the scan's own scope must reap its child before the scan retires")
            Assert.DoesNotContain(child, daemon.ProcessRegistry.Snapshot())
            Assert.Empty(daemon.ProcessRegistry.Leaks)
            (daemon :> IDisposable).Dispose())
    finally
        reapSpawned preprocessor

/// The child the scan's preprocessor spawns while the test holds it open is tracked, and
/// daemon shutdown reaps it. `startDelay` holds the preprocessor before it spawns.
let private activeWorkChildIsReaped (startDelay: TimeSpan) =
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    use returned = new ManualResetEventSlim(false)
    let preprocessor = ChildSpawningPreprocessor(entered, release, returned, startDelay)

    try
        withSpawningDaemon preprocessor (fun daemon ->
            // Dispatch through the daemon's OWN scan machinery — not the test thread.
            //
            // The scan's own receipt is not what this test is about. What must settle is the
            // preprocessor call the test is holding open; the receipt only says whether the
            // scan stopped before making that call.
            let scan = Async.StartAsTask(daemon.ScanAll())

            try
                awaitPreprocessorEntry entered scan
                let child = Assert.Single(preprocessor.Spawned)
                Assert.False(child.HasExited)

                // The assertion that fails on the old ordering: without a registry in the
                // spawning context the daemon could not reap the child even in principle.
                Assert.Contains(child, daemon.ProcessRegistry.Snapshot())

                // Shutdown (the same path `fshw stop` and the wedge self-heal take) reaps it
                // while the work that spawned it is still running.
                (daemon :> IDisposable).Dispose()
                Assert.True(child.WaitForExit(HangWaitMs), "daemon shutdown must reap the active work's child")
            finally
                release.Set()
                (daemon :> IDisposable).Dispose()

                if entered.IsSet then
                    Assert.True(returned.Wait(HangWait), "the held preprocessor must return once released"))
    finally
        reapSpawned preprocessor

[<Fact(Timeout = ScanProgressTestCapMs)>]
let ``a child spawned by active daemon work is tracked and reaped on shutdown`` () =
    activeWorkChildIsReaped TimeSpan.Zero

/// What a loaded worker tab does to the scan (FSHW-32): it reaches the preprocessor after
/// the 40 s the test once allowed. A slow scan is not a reaping failure, so the test waits.
[<Fact(Timeout = ScanProgressTestCapMs)>]
let ``a scan that reaches its preprocessor late still has its child reaped`` () =
    activeWorkChildIsReaped (TimeSpan.FromSeconds 45.0)

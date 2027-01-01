[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.FileWatchCollectionName)>]
module FsHotWatch.Tests.WatcherTests

open System
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch.ContentDedup
open FsHotWatch.Events
open FsHotWatch.Watcher
open FsHotWatch.Tests.TestHelpers

// === Unit tests for isRelevantFile ===

[<Fact(Timeout = 15000)>]
let ``isRelevantFile accepts .fs files`` () =
    test <@ isRelevantFile "/repo/src/Lib.fs" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile accepts .fsx files`` () =
    test <@ isRelevantFile "/repo/src/Script.fsx" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile accepts .fsproj files`` () =
    test <@ isRelevantFile "/repo/src/App.fsproj" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile accepts .sln files`` () =
    test <@ isRelevantFile "/repo/App.sln" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile accepts .slnx files`` () =
    test <@ isRelevantFile "/repo/App.slnx" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile accepts .props files`` () =
    test <@ isRelevantFile "/repo/Directory.Build.props" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile rejects files in obj directory`` () =
    test <@ not (isRelevantFile "/repo/src/obj/Debug/Generated.fs") @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile rejects files in bin directory`` () =
    test <@ not (isRelevantFile "/repo/src/bin/Debug/App.fs") @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile rejects .cs files`` () =
    test <@ not (isRelevantFile "/repo/src/Program.cs") @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile rejects .txt files`` () =
    test <@ not (isRelevantFile "/repo/src/notes.txt") @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile rejects unrelated extensions`` () =
    test <@ not (isRelevantFile "/repo/src/readme.md") @>
    test <@ not (isRelevantFile "/repo/src/data.json") @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile normalizes backslash paths for obj exclusion`` () =
    test <@ not (isRelevantFile @"C:\repo\src\obj\Debug\Generated.fs") @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile normalizes backslash paths for bin exclusion`` () =
    test <@ not (isRelevantFile @"C:\repo\src\bin\Release\App.fs") @>

// === Unit tests for classifyChange ===

[<Fact(Timeout = 15000)>]
let ``classifyChange maps .fs to SourceChanged`` () =
    test <@ classifyChange "/repo/src/Lib.fs" = SourceChanged [ "/repo/src/Lib.fs" ] @>

[<Fact(Timeout = 15000)>]
let ``classifyChange maps .fsx to SourceChanged`` () =
    test <@ classifyChange "/repo/src/Script.fsx" = SourceChanged [ "/repo/src/Script.fsx" ] @>

[<Fact(Timeout = 15000)>]
let ``classifyChange maps .fsproj to ProjectChanged`` () =
    test <@ classifyChange "/repo/src/App.fsproj" = ProjectChanged [ "/repo/src/App.fsproj" ] @>

[<Fact(Timeout = 15000)>]
let ``classifyChange maps .props to ProjectChanged`` () =
    test <@ classifyChange "/repo/Directory.Build.props" = ProjectChanged [ "/repo/Directory.Build.props" ] @>

[<Fact(Timeout = 15000)>]
let ``classifyChange maps .sln to SolutionChanged`` () =
    test <@ classifyChange "/repo/App.sln" = SolutionChanged @>

[<Fact(Timeout = 15000)>]
let ``classifyChange maps .slnx to SolutionChanged`` () =
    test <@ classifyChange "/repo/App.slnx" = SolutionChanged @>

// === project.assets.json — post-restore package-graph signal ===
// The daemon must detect a PackageReference `dotnet restore` materializes, not
// only one the user typed into the .fsproj. `obj/project.assets.json` is written
// atomically when the resolver finishes, so reacting to it avoids the race where
// the .fsproj has the new package but restore has not completed.

[<Fact(Timeout = 15000)>]
let ``isRelevantFile accepts obj/project.assets.json despite obj/ exclusion`` () =
    test <@ isRelevantFile "/repo/src/MyProj/obj/project.assets.json" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFile still rejects other files under obj/`` () =
    test <@ not (isRelevantFile "/repo/src/MyProj/obj/Debug/MyProj.AssemblyInfo.fs") @>
    test <@ not (isRelevantFile "/repo/src/MyProj/obj/MyProj.fsproj.nuget.g.props") @>
    test <@ not (isRelevantFile "/repo/src/MyProj/obj/project.nuget.cache") @>

[<Fact(Timeout = 15000)>]
let ``classifyChange maps obj/project.assets.json to ProjectChanged`` () =
    let path = "/repo/src/MyProj/obj/project.assets.json"
    test <@ classifyChange path = ProjectChanged [ path ] @>

[<Fact(Timeout = 15000)>]
let ``classifyChange routes assets.json identically to .fsproj (so processBatch dispatch is shared)`` () =
    // Both must reach processBatch through the same FileChangeKind variant; if they
    // diverge, downstream tier-check / invalidation logic has to branch.
    let fsprojChange = classifyChange "/repo/src/MyProj/MyProj.fsproj"
    let assetsChange = classifyChange "/repo/src/MyProj/obj/project.assets.json"

    let isProject =
        function
        | ProjectChanged _ -> true
        | _ -> false

    test <@ isProject fsprojChange && isProject assetsChange @>

// === Unit tests for hasContentChanged ===

[<Fact(Timeout = 15000)>]
let ``hasContentChanged returns true for file that does not exist`` () =
    let fakePath =
        FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-nonexistent" + ".fs"

    test <@ hasContentChanged fakePath = true @>

[<Fact(Timeout = 15000)>]
let ``hasContentChanged returns true on first check of existing file`` () =
    let tmpFile = FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-first" + ".fs"

    try
        File.WriteAllText(tmpFile, "let x = 1")
        test <@ hasContentChanged tmpFile = true @>
    finally
        File.Delete(tmpFile)

[<Fact(Timeout = 15000)>]
let ``hasContentChanged returns false when content is unchanged`` () =
    let tmpFile = FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-same" + ".fs"

    try
        File.WriteAllText(tmpFile, "let x = 1")
        hasContentChanged tmpFile |> ignore // first call stores hash
        test <@ hasContentChanged tmpFile = false @>
    finally
        File.Delete(tmpFile)

[<Fact(Timeout = 15000)>]
let ``hasContentChanged returns true when content changes`` () =
    let tmpFile = FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-changed" + ".fs"

    try
        File.WriteAllText(tmpFile, "let x = 1")
        hasContentChanged tmpFile |> ignore // first call stores hash
        File.WriteAllText(tmpFile, "let x = 2")
        test <@ hasContentChanged tmpFile = true @>
    finally
        File.Delete(tmpFile)

[<Fact(Timeout = 15000)>]
let ``hasContentChanged returns true and removes from cache when file is deleted`` () =
    let tmpFile = FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-deleted" + ".fs"

    File.WriteAllText(tmpFile, "let x = 1")
    hasContentChanged tmpFile |> ignore // stores hash
    File.Delete(tmpFile)
    test <@ hasContentChanged tmpFile = true @>

[<Fact(Timeout = 15000)>]
let ``hasContentChanged returns true on IOException`` () =
    // A directory, not a file: reading it as a file raises IOException on most
    // platforms.
    let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-ioerr"

    Directory.CreateDirectory(tmpDir) |> ignore

    try
        let result = hasContentChanged tmpDir
        test <@ result = true @>
    finally
        Directory.Delete(tmpDir, true)

// === FileWatcher.create non-macOS code path ===

// The polling backend exists specifically for the macOS failure path, but its
// contract is deterministic and does not depend on an OS event stream.  If it
// regresses to metadata stamps, the same-length rewrite below is missed.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``polling fallback baselines silently then detects create content change and delete`` () =
    withTempDir "watcher-poll-diff" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let existing = Path.Combine(srcDir, "Existing.fs")
        File.WriteAllText(existing, "let value = 1")

        let changes = ResizeArray<FileChangeKind>()
        use watcher = new PollingFileWatcher(tmpDir, changes.Add, [], false, None, None)

        test <@ changes.Count = 0 @>

        let created = Path.Combine(srcDir, "Created.fs")
        File.WriteAllText(created, "let created = 1")
        watcher.Poll()
        test <@ changes |> Seq.contains (SourceChanged [ created ]) @>

        changes.Clear()
        let originalTimestamp = File.GetLastWriteTimeUtc(existing)
        File.WriteAllText(existing, "let value = 2")
        File.SetLastWriteTimeUtc(existing, originalTimestamp)
        watcher.Poll()
        test <@ changes |> Seq.contains (SourceChanged [ existing ]) @>

        changes.Clear()
        watcher.Poll()
        test <@ changes.Count = 0 @>

        changes.Clear()
        File.Delete(existing)
        watcher.Poll()
        test <@ changes |> Seq.contains (SourceChanged [ existing ]) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``polling fallback covers top-level solutions and extra patterns across repo`` () =
    withTempDir "watcher-poll-scope" (fun tmpDir ->
        let nested = Path.Combine(tmpDir, "config", "nested")
        Directory.CreateDirectory(nested) |> ignore
        let changes = ResizeArray<FileChangeKind>()

        use watcher =
            new PollingFileWatcher(tmpDir, changes.Add, [ FilePattern.parse "*.ratchet.json" ], false, None, None)

        let solution = Path.Combine(tmpDir, "Repo.slnx")
        let extra = Path.Combine(nested, "coverage.ratchet.json")
        File.WriteAllText(solution, "<Solution />")
        File.WriteAllText(extra, "{}")
        watcher.Poll()

        test <@ changes |> Seq.contains SolutionChanged @>
        test <@ changes |> Seq.contains (SourceChanged [ extra ]) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``polling fallback includes assets but excludes generated and out-of-root source`` () =
    withTempDir "watcher-poll-builtins" (fun tmpDir ->
        let src = Path.Combine(tmpDir, "src")
        let obj = Path.Combine(src, "App", "obj")
        let bin = Path.Combine(src, "App", "bin")
        Directory.CreateDirectory(obj) |> ignore
        Directory.CreateDirectory(bin) |> ignore
        let changes = ResizeArray<FileChangeKind>()
        use watcher = new PollingFileWatcher(tmpDir, changes.Add, [], false, None, None)

        let source = Path.Combine(src, "App.fs")
        let assets = Path.Combine(obj, "project.assets.json")
        let generated = Path.Combine(obj, "Generated.fs")
        let buildOutput = Path.Combine(bin, "Output.fs")
        let outside = Path.Combine(tmpDir, "Outside.fs")
        File.WriteAllText(source, "let source = 1")
        File.WriteAllText(assets, "{}")
        File.WriteAllText(generated, "let generated = 1")
        File.WriteAllText(buildOutput, "let output = 1")
        File.WriteAllText(outside, "let outside = 1")
        watcher.Poll()

        test <@ changes |> Seq.contains (SourceChanged [ source ]) @>
        test <@ changes |> Seq.contains (ProjectChanged [ assets ]) @>
        test <@ not (changes |> Seq.contains (SourceChanged [ generated ])) @>
        test <@ not (changes |> Seq.contains (SourceChanged [ buildOutput ])) @>
        test <@ not (changes |> Seq.contains (SourceChanged [ outside ])) @>)

[<Fact(Timeout = 15000)>]
let ``polling fallback reports unreadable files and holes conservatively every poll`` () =
    let unreadable = "/repo/src/Unreadable.fs"

    let snapshot: PollingSnapshot =
        { Files = Map.ofList [ unreadable, FsHotWatch.ContentHash.UnhashableContent ]
          UnreadableFiles = Set.singleton unreadable
          Holes = Set.singleton "/repo/src/hidden" }

    let changes = ResizeArray<FileChangeKind>()

    use watcher =
        new PollingFileWatcher("/repo", changes.Add, [], false, Some(fun () -> snapshot), None)

    watcher.Poll()
    watcher.Poll()

    test <@ changes |> Seq.filter ((=) (SourceChanged [ unreadable ])) |> Seq.length = 2 @>
    test <@ changes |> Seq.filter ((=) SolutionChanged) |> Seq.length = 2 @>

[<Fact(Timeout = 15000)>]
let ``polling fallback isolates a failing change callback and continues the batch`` () =
    let first = "/repo/src/First.fs"
    let second = "/repo/src/Second.fs"
    let mutable snapshots = 0

    let snapshot () =
        snapshots <- snapshots + 1

        { Files =
            if snapshots = 1 then
                Map.empty
            else
                Map.ofList [ first, "first"; second, "second" ]
          UnreadableFiles = Set.empty
          Holes = Set.empty }

    let callbacks = ResizeArray<FileChangeKind>()

    let failingCallback change =
        callbacks.Add(change)
        raise (InvalidOperationException("consumer failed"))

    use watcher =
        new PollingFileWatcher("/repo", failingCallback, [], false, Some snapshot, None)

    // One consumer exception must not escape Poll or prevent the next changed
    // path in the same snapshot from being delivered.
    watcher.Poll()

    test <@ callbacks |> Seq.contains (SourceChanged [ first ]) @>
    test <@ callbacks |> Seq.contains (SourceChanged [ second ]) @>
    test <@ callbacks.Count = 2 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``polling fallback skips overlapping polls and emits nothing after disposal`` () =
    let entered = new ManualResetEventSlim(false)
    let release = new ManualResetEventSlim(false)
    let mutable snapshots = 0

    let snapshot () =
        snapshots <- snapshots + 1

        if snapshots = 2 then
            entered.Set()
            release.Wait()

        ({ Files = Map.empty
           UnreadableFiles = Set.empty
           Holes = Set.empty }
        : PollingSnapshot)

    let changes = ResizeArray<FileChangeKind>()

    let watcher =
        new PollingFileWatcher("/repo", changes.Add, [], false, Some snapshot, None)

    let first = Thread(ThreadStart(fun () -> watcher.Poll()))
    first.Start()
    test <@ entered.Wait(HangWait) @>
    watcher.Poll()
    test <@ snapshots = 2 @>
    release.Set()
    first.Join()
    (watcher :> IDisposable).Dispose()
    watcher.Poll()
    test <@ snapshots = 2 @>

[<Fact(Timeout = 15000)>]
let ``polling snapshot uses one source walk plus one assets walk per root and one per extra`` () =
    let calls = ResizeArray<Set<string> * string * string>()

    let walk excluded pattern root : FsHotWatch.SafeWalk.WalkResult =
        calls.Add(excluded, pattern, root)
        { Files = []; Skipped = [] }

    takePollingSnapshotWith
        walk
        (fun _ -> [], Set.empty)
        "/repo"
        [ "/repo/src"; "/repo/tests" ]
        [ FilePattern.parse "*.ratchet.json" ]
    |> ignore

    test <@ calls.Count = 5 @>
    test <@ calls |> Seq.contains (FsHotWatch.SafeWalk.SourceExcludedDirs, "*", "/repo/src") @>

    test
        <@
            calls
            |> Seq.contains (pollingAssetsExcludedDirs, "project.assets.json", "/repo/src")
        @>

    test
        <@
            calls
            |> Seq.contains (FsHotWatch.SafeWalk.SourceExcludedDirs, "*", "/repo/tests")
        @>

    test
        <@
            calls
            |> Seq.contains (pollingAssetsExcludedDirs, "project.assets.json", "/repo/tests")
        @>

    test
        <@
            calls
            |> Seq.contains (FsHotWatch.SafeWalk.SourceExcludedDirs, "*.ratchet.json", "/repo")
        @>

[<Fact(Timeout = 15000)>]
let ``automatic polling rearms after snapshot failure and stops rearming after disposal`` () =
    let mutable callback = ignore
    let arms = ResizeArray<int>()
    let mutable timerDisposed = false

    let timerFactory onTick =
        callback <- onTick

        { Arm = arms.Add
          Dispose = fun () -> timerDisposed <- true }

    let mutable snapshots = 0

    let snapshot () =
        snapshots <- snapshots + 1

        if snapshots = 2 then
            raise (IOException("transient snapshot failure"))

        ({ Files = Map.empty
           UnreadableFiles = Set.empty
           Holes = Set.empty }
        : PollingSnapshot)

    let watcher =
        new PollingFileWatcher("/repo", ignore, [], true, Some snapshot, Some timerFactory)

    test <@ arms |> Seq.toList = [ 1000 ] @>
    callback ()
    test <@ snapshots = 2 @>
    test <@ arms |> Seq.toList = [ 1000; 1000 ] @>
    callback ()
    test <@ snapshots = 3 @>
    test <@ arms |> Seq.toList = [ 1000; 1000; 1000 ] @>
    (watcher :> IDisposable).Dispose()
    callback ()
    test <@ timerDisposed @>
    test <@ snapshots = 3 @>
    test <@ arms |> Seq.toList = [ 1000; 1000; 1000 ] @>

[<Fact(Timeout = 15000)>]
let ``automatic polling default timer performs a poll`` () =
    let mutable snapshots = 0

    let snapshot () =
        Interlocked.Increment(&snapshots) |> ignore

        ({ Files = Map.empty
           UnreadableFiles = Set.empty
           Holes = Set.empty }
        : PollingSnapshot)

    use _watcher =
        new PollingFileWatcher("/repo", ignore, [], true, Some snapshot, None)

    // Construction takes the baseline synchronously; the real one-shot timer must
    // produce the second snapshot without an injected timer seam.
    let polled = waitUntilTrue (fun () -> Volatile.Read(&snapshots) >= 2) 5000
    test <@ polled @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``automatic polling disposal waits for active callback then prevents later callbacks`` () =
    let mutable callback = ignore
    let entered = new ManualResetEventSlim(false)
    let release = new ManualResetEventSlim(false)
    let mutable snapshots = 0

    let timerFactory onTick =
        callback <- onTick
        { Arm = ignore; Dispose = ignore }

    let snapshot () =
        snapshots <- snapshots + 1

        if snapshots = 2 then
            entered.Set()
            release.Wait()

        ({ Files = Map.empty
           UnreadableFiles = Set.empty
           Holes = Set.empty }
        : PollingSnapshot)

    let watcher =
        new PollingFileWatcher("/repo", ignore, [], true, Some snapshot, Some timerFactory)

    // Dedicated threads make this a lock-ordering test, not a ThreadPool
    // availability test. The full suite deliberately runs enough parallel work
    // that a queued Task may not start within an arbitrary two-second window.
    let active = Thread(ThreadStart callback)
    active.Start()
    test <@ entered.Wait(HangWait) @>

    let disposeStarted = new ManualResetEventSlim(false)
    let disposeCompleted = new ManualResetEventSlim(false)

    let disposing =
        Thread(
            ThreadStart(fun () ->
                disposeStarted.Set()
                (watcher :> IDisposable).Dispose()
                disposeCompleted.Set())
        )

    disposing.Start()
    test <@ disposeStarted.Wait(HangWait) @>
    test <@ not disposeCompleted.IsSet @>
    release.Set()
    active.Join()
    disposing.Join()
    test <@ disposeCompleted.IsSet @>
    callback ()
    test <@ snapshots = 2 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``macOS native start refused with no retry budget fails closed at once`` () =
    // `NativeStartRetry.none` is a budget of one attempt, so one refusal is a refusal past
    // the budget: no FileSystemWatcher is created, no polling watcher is chosen.
    withTempDir "watcher-native-failure" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let mutable pollingCreations = 0

        let failNative _directories _exclusions _onFile _onCoalesced _latency : IDisposable =
            raise (FsHotWatch.MacFsEvents.StartFailedException())

        let polling _repo _onChange _extras : IDisposable =
            pollingCreations <- pollingCreations + 1
            new PollingFileWatcher(tmpDir, ignore, [], false, None, None) :> IDisposable

        let refused =
            Assert.Throws<NativeStreamRefusedPastBudgetException>(fun () ->
                FileWatcher.createWithFactories
                    tmpDir
                    ignore
                    []
                    0.05
                    FileWatcher.NativeStartRetry.none
                    failNative
                    polling
                |> ignore)

        test <@ refused.Refusal.Attempts = 1 @>
        test <@ refused.Refusal.BackoffSpentMs = 0 @>
        test <@ pollingCreations = 0 @>)

// === a transiently refused native start is retried, not demoted ===

/// A retry budget whose waits are recorded instead of slept.
let private recordingRetry (backoffMs: int list) =
    let sleeps = ResizeArray<int>()

    ({ BackoffMs = backoffMs
       Sleep = sleeps.Add }
    : FileWatcher.NativeStartRetry),
    sleeps

let private inert (_name: string) =
    { new IDisposable with
        member _.Dispose() = () }

/// A native factory that raises `refusal` for the first `refusals` attempts, then succeeds.
let private nativeRefusing (refusals: int) (refusal: unit -> exn) =
    let mutable attempts = 0

    let factory _dirs _exclusions _onFile _onCoalesced _latency : IDisposable =
        attempts <- attempts + 1

        if attempts <= refusals then
            raise (refusal ())
        else
            inert "native"

    factory, (fun () -> attempts)

let private countingPolling () =
    let mutable created = 0

    let factory _repo _onChange _extras : IDisposable =
        created <- created + 1
        inert "polling"

    factory, (fun () -> created)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``macOS native start refused once then accepted keeps the native watcher`` () =
    withTempDir "watcher-native-transient" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let retry, sleeps = recordingRetry [ 100; 300; 900 ]

        let native, attempts =
            nativeRefusing 1 (fun () -> FsHotWatch.MacFsEvents.StartFailedException() :> exn)

        let polling, pollingCreated = countingPolling ()

        use watcher =
            FileWatcher.createWithFactories tmpDir ignore [] 0.05 retry native polling

        test <@ attempts () = 2 @>
        test <@ sleeps |> Seq.toList = [ 100 ] @>
        test <@ pollingCreated () = 0 @>
        test <@ watcher.Mode = WatcherMode.NativeEvents @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``macOS native create refusal spends the same retry budget as a start refusal`` () =
    withTempDir "watcher-native-create" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let retry, sleeps = recordingRetry [ 100; 300; 900 ]

        let native, attempts =
            nativeRefusing 2 (fun () -> FsHotWatch.MacFsEvents.CreateFailedException() :> exn)

        let polling, pollingCreated = countingPolling ()

        use watcher =
            FileWatcher.createWithFactories tmpDir ignore [] 0.05 retry native polling

        test <@ attempts () = 3 @>
        test <@ sleeps |> Seq.toList = [ 100; 300 ] @>
        test <@ pollingCreated () = 0 @>
        test <@ watcher.Mode = WatcherMode.NativeEvents @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``macOS native start refused past the retry budget fails closed and names the refusal`` () =
    // Case 2: a PERSISTENT refusal is not a reason to poll. The
    // budget is spent in full, then construction raises a typed failure with no watcher
    // of any kind left behind — not the 1-second polling watcher, not a FileSystemWatcher.
    withTempDir "watcher-native-persistent" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let retry, sleeps = recordingRetry [ 100; 300; 900 ]

        let native, attempts =
            nativeRefusing Int32.MaxValue (fun () -> FsHotWatch.MacFsEvents.StartFailedException() :> exn)

        let polling, pollingCreated = countingPolling ()

        let refused =
            Assert.Throws<NativeStreamRefusedPastBudgetException>(fun () ->
                FileWatcher.createWithFactories tmpDir ignore [] 0.05 retry native polling
                |> ignore)

        // One attempt per budget entry plus the first: the budget is bounded and fully spent.
        test <@ attempts () = 4 @>
        test <@ sleeps |> Seq.toList = [ 100; 300; 900 ] @>
        test <@ pollingCreated () = 0 @>

        test
            <@
                refused.Refusal = { Attempts = 4
                                    BackoffSpentMs = 1300
                                    LastRefusal = FsHotWatch.MacFsEvents.StartFailedException().Message }
            @>

        test <@ refused.Message.Contains("all 4 attempts") @>
        test <@ refused.Message.Contains("1300 ms") @>
        test <@ refused.Message.Contains("FSEventStreamStart") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``macOS native start accepted after a refusal past the budget starts the native watcher cleanly`` () =
    // The refusal left nothing behind, so the very next construction in the same
    // repository is an ordinary healthy start: native, no polling, no delay.
    withTempDir "watcher-native-restart" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let retry, sleeps = recordingRetry [ 100; 300; 900 ]

        let refusing, _ =
            nativeRefusing Int32.MaxValue (fun () -> FsHotWatch.MacFsEvents.StartFailedException() :> exn)

        let polling, pollingCreated = countingPolling ()

        Assert.Throws<NativeStreamRefusedPastBudgetException>(fun () ->
            FileWatcher.createWithFactories tmpDir ignore [] 0.05 retry refusing polling
            |> ignore)
        |> ignore

        sleeps.Clear()
        let accepting, attempts = nativeRefusing 0 (fun () -> failwith "unreachable")

        use watcher =
            FileWatcher.createWithFactories tmpDir ignore [] 0.05 retry accepting polling

        test <@ attempts () = 1 @>
        test <@ sleeps.Count = 0 @>
        test <@ pollingCreated () = 0 @>
        test <@ watcher.Mode = WatcherMode.NativeEvents @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``macOS non-refusal native fault falls back at once without spending the budget`` () =
    withTempDir "watcher-native-fault" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let retry, sleeps = recordingRetry [ 100; 300; 900 ]

        let native, attempts =
            nativeRefusing Int32.MaxValue (fun () -> InvalidOperationException("callback pin failed") :> exn)

        let polling, pollingCreated = countingPolling ()

        use watcher =
            FileWatcher.createWithFactories tmpDir ignore [] 0.05 retry native polling

        test <@ attempts () = 1 @>
        test <@ sleeps.Count = 0 @>
        test <@ pollingCreated () = 1 @>
        test <@ watcher.Mode = WatcherMode.ContentPolling "callback pin failed" @>)


[<Fact(Timeout = 15000)>]
let ``default native start retry budget outlasts the observed 50 to 71 s refusal windows`` () =
    // The two real refusal episodes cleared 50 s and 71 s after the first refusal; a
    // 1.3 s budget rescued neither. The default budget must outlast the longer one,
    // stay bounded (about 90 s, then fail closed), and start small so a brief refusal
    // costs a brief wait.
    let waits = FileWatcher.NativeStartRetry.defaults.BackoffMs
    test <@ List.sum waits >= 71_000 @>
    test <@ List.sum waits <= 90_000 @>
    test <@ List.head waits = 100 @>
    // Exponential, never shrinking: each wait at least the one before it.
    test <@ waits |> List.pairwise |> List.forall (fun (a, b) -> b >= a) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``macOS native refusal that clears after 60 s of fake time starts natively on a retry and logs every attempt`` () =
    withTempDir "watcher-native-60s" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let mutable nowMs = 0
        let mutable attempts = 0

        let native _dirs _exclusions _onFile _onCoalesced _latency : IDisposable =
            attempts <- attempts + 1

            if nowMs < 60_000 then
                raise (FsHotWatch.MacFsEvents.StartFailedException())
            else
                inert "native"

        let retry: FileWatcher.NativeStartRetry =
            { FileWatcher.NativeStartRetry.defaults with
                Sleep = fun ms -> nowMs <- nowMs + ms }

        let polling, pollingCreated = countingPolling ()
        let lines = ResizeArray<string>()

        use _sink =
            FsHotWatch.Logging.installSink
                { Write = lines.Add
                  Level = FsHotWatch.Logging.LogLevel.Info
                  File = None }

        use watcher =
            FileWatcher.createWithFactories tmpDir ignore [] 0.05 retry native polling

        test <@ watcher.Mode = WatcherMode.NativeEvents @>
        test <@ pollingCreated () = 0 @>
        test <@ nowMs >= 60_000 @>
        test <@ attempts > 1 @>
        // One line per refused attempt, then one naming the attempt that started.
        let refusedLines =
            lines |> Seq.filter (fun l -> l.Contains "native FSEvents setup refused")

        test <@ Seq.length refusedLines = attempts - 1 @>

        test
            <@
                lines
                |> Seq.exists (fun l -> l.Contains $"native FSEvents stream started on attempt %d{attempts}")
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``macOS healthy native start pays no retry delay`` () =
    withTempDir "watcher-native-healthy" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let retry, sleeps = recordingRetry [ 100; 300; 900 ]
        let native, attempts = nativeRefusing 0 (fun () -> failwith "unreachable")
        let polling, pollingCreated = countingPolling ()

        use watcher =
            FileWatcher.createWithFactories tmpDir ignore [] 0.05 retry native polling

        test <@ attempts () = 1 @>
        test <@ sleeps.Count = 0 @>
        test <@ pollingCreated () = 0 @>
        test <@ watcher.Mode = WatcherMode.NativeEvents @>)

[<Fact(Timeout = 150000)>]
let ``macOS native watcher recovered from one refused start delivers real file events`` () =
    if not (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) then
        Assert.Skip("macOS only")
    else
        withTempDir "watcher-native-recovered" (fun tmpDir ->
            let srcDir = Path.Combine(tmpDir, "src")
            Directory.CreateDirectory(srcDir) |> ignore
            let retry, sleeps = recordingRetry [ 100 ]
            let mutable attempts = 0

            // First attempt: the refusal seen on 2026-08-21. Second: the real stream.
            let native dirs exclusions onFile onCoalesced latency : IDisposable =
                attempts <- attempts + 1

                if attempts = 1 then
                    raise (FsHotWatch.MacFsEvents.StartFailedException())
                else
                    FsHotWatch.MacFsEvents.createExcluding dirs exclusions onFile onCoalesced latency :> IDisposable

            let changes = System.Collections.Concurrent.ConcurrentBag<FileChangeKind>()

            use watcher =
                FileWatcher.createWithNativeStream tmpDir changes.Add [] 0.05 retry native

            test <@ attempts = 2 @>
            test <@ sleeps |> Seq.toList = [ 100 ] @>
            test <@ watcher.Mode = WatcherMode.NativeEvents @>

            // Recovery is only real if the stream that finally started delivers.
            probeUntilEvent srcDir (fun () -> changes.Count >= 1) 60000
            test <@ changes.Count >= 1 @>)

// === a native notification is not evidence that the bytes changed ===
// FSEvents is advisory. It fires for a touch, for an open-for-write that wrote
// nothing, for a rewrite with identical bytes, and for every path named in a
// coalesced batch. Emitting on the notification alone floods the daemon with
// changes for untouched files, and each flood invalidates the project model the
// in-flight test round is producing evidence about.

/// Drives the macOS native path without a real FSEvents stream: runs `body` with
/// the per-file callback the watcher installed in its native factory, and the list
/// of changes the watcher has emitted so far.
let private withNativeNotifications (tmpDir: string) (body: (string -> unit) -> ResizeArray<FileChangeKind> -> unit) =
    Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
    let changes = ResizeArray<FileChangeKind>()
    let mutable captured: (string -> unit) option = None

    let native _dirs _exclusions onFile _onCoalesced _latency : IDisposable =
        captured <- Some onFile
        inert "native"

    use watcher =
        FileWatcher.createWithFactories
            tmpDir
            changes.Add
            []
            0.05
            FileWatcher.NativeStartRetry.none
            native
            (fun _repo _onChange _extras -> inert "polling")

    test <@ watcher.Mode = WatcherMode.NativeEvents @>

    match captured with
    | Some handle -> body handle changes
    | None -> failwith "the macOS watcher never installed a per-file native callback"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a repeated native notification for unchanged bytes emits nothing`` () =
    withTempDir "watcher-content-unchanged" (fun tmpDir ->
        let file = Path.Combine(tmpDir, "src", "Lib.fs")

        withNativeNotifications tmpDir (fun handle changes ->
            File.WriteAllText(file, "let x = 1")
            handle file
            test <@ changes |> Seq.toList = [ SourceChanged [ file ] ] @>

            changes.Clear()
            handle file
            handle file
            test <@ changes |> Seq.toList |> List.isEmpty @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a native notification after a real edit emits`` () =
    withTempDir "watcher-content-edited" (fun tmpDir ->
        let file = Path.Combine(tmpDir, "src", "Lib.fs")

        withNativeNotifications tmpDir (fun handle changes ->
            File.WriteAllText(file, "let x = 1")
            handle file
            changes.Clear()

            File.WriteAllText(file, "let x = 2")
            handle file
            test <@ changes |> Seq.toList = [ SourceChanged [ file ] ] @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a native notification for a newly created file emits`` () =
    // Absent-then-present is a real change and must not need a hash to compare against.
    withTempDir "watcher-content-created" (fun tmpDir ->
        let seen = Path.Combine(tmpDir, "src", "Lib.fs")
        let created = Path.Combine(tmpDir, "src", "New.fs")

        withNativeNotifications tmpDir (fun handle changes ->
            File.WriteAllText(seen, "let x = 1")
            handle seen
            changes.Clear()

            File.WriteAllText(created, "let y = 2")
            handle created
            test <@ changes |> Seq.toList = [ SourceChanged [ created ] ] @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a native notification for a deleted file emits`` () =
    // Present-then-absent is a real change, and there is nothing left to hash.
    withTempDir "watcher-content-deleted" (fun tmpDir ->
        let file = Path.Combine(tmpDir, "src", "Lib.fs")

        withNativeNotifications tmpDir (fun handle changes ->
            File.WriteAllText(file, "let x = 1")
            handle file
            changes.Clear()

            File.Delete(file)
            handle file
            test <@ changes |> Seq.toList = [ SourceChanged [ file ] ] @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``deleting or renaming a file no event had named emits`` () =
    withTempDir "watcher-content-cold-delete" (fun tmpDir ->
        let deleted = Path.Combine(tmpDir, "src", "Lib.fs")
        let renamed = Path.Combine(tmpDir, "src", "Old.fs")
        let target = Path.Combine(tmpDir, "src", "New.fs")

        withNativeNotifications tmpDir (fun handle changes ->
            File.WriteAllText(deleted, "let x = 1")
            File.WriteAllText(renamed, "let y = 1")

            File.Delete deleted
            handle deleted
            // FSEvents names both ends of a rename.
            File.Move(renamed, target)
            handle renamed
            handle target

            let once =
                [ SourceChanged [ deleted ]
                  SourceChanged [ renamed ]
                  SourceChanged [ target ] ]

            test <@ changes |> Seq.toList = once @>

            // Reported once: a later event naming a path still gone says nothing new.
            handle deleted
            handle renamed
            test <@ changes |> Seq.toList = once @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a native notification for a file the watcher does not track emits nothing`` () =
    // FSEvents reports every file under a watched root, not only F# sources. The
    // relevance filter must drop the rest before the ledger ever hashes them, or an
    // editor's swap file or a stray note becomes a source change.
    withTempDir "watcher-content-untracked" (fun tmpDir ->
        let note = Path.Combine(tmpDir, "src", "notes.txt")

        withNativeNotifications tmpDir (fun handle changes ->
            File.WriteAllText(note, "not F#")
            handle note
            test <@ changes |> Seq.toList |> List.isEmpty @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a native notification for a file that is still gone emits nothing`` () =
    // A removal is a change exactly once; a later batch naming the same removed
    // path describes nothing new.
    withTempDir "watcher-content-still-gone" (fun tmpDir ->
        let file = Path.Combine(tmpDir, "src", "Lib.fs")

        withNativeNotifications tmpDir (fun handle changes ->
            File.WriteAllText(file, "let x = 1")
            handle file
            File.Delete(file)
            handle file
            changes.Clear()

            handle file
            test <@ changes |> Seq.toList |> List.isEmpty @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a native notification for an unreadable file always emits`` () =
    // Fail closed, as `ContentHash` requires: a file nobody could read is never
    // evidence that nothing happened, so its sentinel must not match itself.
    withTempDir "watcher-content-unreadable" (fun tmpDir ->
        let file = Path.Combine(tmpDir, "src", "Lib.fs")

        withNativeNotifications tmpDir (fun handle changes ->
            File.WriteAllText(file, "let x = 1")
            handle file
            File.SetUnixFileMode(file, UnixFileMode.None)

            try
                changes.Clear()
                handle file
                handle file

                test <@ changes |> Seq.toList = [ SourceChanged [ file ]; SourceChanged [ file ] ] @>
            finally
                File.SetUnixFileMode(file, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)))


[<Collection(FileWatchCollectionName)>]
type RealFileWatcherTests() =

    [<Fact(Timeout = 150000)>]
    member _.``FileWatcher.create with isMacOS=false watches src and tests dirs``() =
        withTempDir "watcher-fsw" (fun tmpDir ->
            let srcDir = Path.Combine(tmpDir, "src")
            let testsDir = Path.Combine(tmpDir, "tests")
            Directory.CreateDirectory(srcDir) |> ignore
            Directory.CreateDirectory(testsDir) |> ignore

            let changes = System.Collections.Concurrent.ConcurrentBag<FileChangeKind>()
            let onChange change = changes.Add(change)

            use watcher = FileWatcher.create tmpDir onChange (Some false) [] 0.05

            // File watcher startup can stall under full-suite load. Keep probing
            // until an event arrives instead of treating 10 seconds as a readiness signal.
            probeUntilEvent srcDir (fun () -> changes.Count >= 1) 60000
            test <@ changes.Count >= 1 @>)

    [<Fact(Timeout = 150000)>]
    member _.``watcher detects file changes in src directory``() =
        let tmpDir = FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-test"
        let srcDir = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(srcDir) |> ignore
        let changes = System.Collections.Concurrent.ConcurrentBag<FileChangeKind>()
        let onChange change = changes.Add(change)

        use watcher = FileWatcher.create tmpDir onChange None [] 0.05

        // Probe until the watcher is delivering events (setup lag can be an unbounded window).
        probeUntilEvent srcDir (fun () -> changes.Count >= 1) 60000
        test <@ changes.Count >= 1 @>
        Directory.Delete(tmpDir, true)

    [<Fact(Timeout = 150000)>]
    member _.``FileWatcher fallback delivers every built-in kind from a real root watcher``() =
        withTempDir "watcher-fsw-filters" (fun tmpDir ->
            let srcDir = Path.Combine(tmpDir, "src")
            let objDir = Path.Combine(srcDir, "obj")
            Directory.CreateDirectory(objDir) |> ignore
            let received = System.Collections.Concurrent.ConcurrentBag<FileChangeKind>()

            use _watcher =
                FileWatcher.create tmpDir received.Add (Some false) [] 0.05 :> IDisposable

            let cases =
                [ Path.Combine(srcDir, "BuiltIn.fs"), SourceChanged
                  Path.Combine(srcDir, "BuiltIn.fsx"), SourceChanged
                  Path.Combine(srcDir, "BuiltIn.fsproj"), ProjectChanged
                  Path.Combine(srcDir, "BuiltIn.props"), ProjectChanged
                  Path.Combine(objDir, "project.assets.json"), ProjectChanged ]

            let missing () =
                cases
                |> List.filter (fun (path, kind) -> not (received |> Seq.contains (kind [ path ])))
                |> List.map fst

            // Routing is covered by the injected tests below; this one asks only whether
            // the kernel-backed watcher delivers each kind. Every round rewrites EVERY
            // case, so delivery latency is paid once, not once per case, and one
            // deadline sized for late-not-lost delivery bounds the whole test.
            probeLoop
                (fun n ->
                    for path, _ in cases do
                        File.WriteAllText(path, string n))
                (fun () -> List.isEmpty (missing ()))
                90000

            test <@ List.isEmpty (missing ()) @>)

/// The system watchers `createPortable` asked for, standing in for the OS. A
/// write is delivered to every live watcher whose directory covers the path
/// (directly, or below it when recursive) and whose spec accepts it: the scoping
/// FileSystemWatcher applies natively, then the production in-process filter.
/// Routing is our code; whether the kernel delivers a write, and how late, is
/// not, and RealFileWatcherTests covers that against live events.
type private FakeSystemWatchers() =
    let created =
        ResizeArray<FileWatcher.SystemWatcherSpec * FileWatcher.SystemWatcherEvents * bool ref>()

    member _.Factory: FileWatcher.SystemWatcherFactory =
        fun events spec ->
            let disposed = ref false
            created.Add((spec, events, disposed))

            { new IDisposable with
                member _.Dispose() = disposed.Value <- true }

    member _.Specs = created |> Seq.map (fun (spec, _, _) -> spec) |> Seq.toList

    member _.AllDisposed = created |> Seq.forall (fun (_, _, disposed) -> disposed.Value)

    member _.Write(path: string) =
        let covers (spec: FileWatcher.SystemWatcherSpec) =
            let parent = Path.GetDirectoryName(path: string)

            parent = spec.Directory
            || spec.IncludeSubdirectories
               && parent.StartsWith(spec.Directory + string Path.DirectorySeparatorChar)

        for spec, events, disposed in Seq.toList created do
            if not disposed.Value && covers spec && FileWatcher.specAccepts spec path then
                events.OnPath path

    /// Every live watcher loses events, one after another.
    member _.Overflow() =
        for _, events, disposed in Seq.toList created do
            if not disposed.Value then
                events.OnLost(InternalBufferOverflowException "too many changes at once")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``events a portable system watcher lost ask for a full refresh`` () =
    withTempDir "watcher-portable-lost" (fun tmpDir ->
        let declaring = Path.Combine(tmpDir, "tests", "T.fs")
        Directory.CreateDirectory(Path.GetDirectoryName declaring) |> ignore
        Directory.CreateDirectory(Path.Combine(tmpDir, "data")) |> ignore
        File.WriteAllText(declaring, "module T\n[<DependsOnFile(\"data/x.json\")>]\nlet t () = ()\n")
        let received = ResizeArray<FileChangeKind>()
        let system = FakeSystemWatchers()

        use _watcher =
            FileWatcher.createPortable tmpDir received.Add [ FilePattern.parse "*.ratchet.json" ] system.Factory
            :> IDisposable

        // The discovery root, the top level, the pattern and the declared file's directory.
        let watchers = system.Specs.Length
        test <@ watchers = 4 @>
        system.Overflow()
        test <@ received |> Seq.toList = List.replicate watchers SolutionChanged @>)

/// A system watcher whose events the test raises, as the kernel's would be.
type private RaisableSystemWatcher(directory: string) =
    inherit FileSystemWatcher(directory)
    member this.Lose(failure: exn) = this.OnError(ErrorEventArgs failure)

    member this.Rename(directory: string, oldName: string, newName: string) =
        this.OnRenamed(RenamedEventArgs(WatcherChangeTypes.Renamed, directory, newName, oldName))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a started system watcher passes on its errors and both ends of a rename`` () =
    withTempDir "watcher-system-events" (fun tmpDir ->
        let paths = ResizeArray<string>()
        let lost = ResizeArray<string>()
        let system = new RaisableSystemWatcher(tmpDir)

        use _started =
            FileWatcher.startSystemWatcher
                system
                { OnPath = paths.Add
                  OnLost = fun failure -> lost.Add failure.Message }
                { Directory = tmpDir
                  IncludeSubdirectories = false
                  Filters = [ "*.fs" ] }

        system.Lose(InternalBufferOverflowException "too many changes at once")
        test <@ List.ofSeq lost = [ "too many changes at once" ] @>

        system.Rename(tmpDir, "Old.fs", "New.fs")
        // An editor's save: only the end it names a source by is one.
        system.Rename(tmpDir, "Lib.fs.tmp", "Lib.fs")

        test <@ List.ofSeq paths = [ for name in [ "Old.fs"; "New.fs"; "Lib.fs" ] -> Path.Combine(tmpDir, name) ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``portable watcher routes every built-in recursive filter through one root watcher`` () =
    withTempDir "watcher-portable-filters" (fun tmpDir ->
        let srcDir = Path.Combine(tmpDir, "src")
        let objDir = Path.Combine(srcDir, "obj")
        Directory.CreateDirectory(objDir) |> ignore
        let received = ResizeArray<FileChangeKind>()
        let system = FakeSystemWatchers()

        let watcher = FileWatcher.createPortable tmpDir received.Add [] system.Factory

        // One recursive subscription covers the whole root, nested obj/ included.
        test
            <@
                system.Specs
                |> List.filter (fun spec -> spec.Directory = srcDir)
                |> List.map (fun spec -> spec.IncludeSubdirectories) = [ true ]
            @>

        let cases =
            [ Path.Combine(srcDir, "BuiltIn.fs"), SourceChanged
              Path.Combine(srcDir, "BuiltIn.fsx"), SourceChanged
              Path.Combine(srcDir, "BuiltIn.fsproj"), ProjectChanged
              Path.Combine(srcDir, "BuiltIn.props"), ProjectChanged
              Path.Combine(objDir, "project.assets.json"), ProjectChanged ]

        for path, kind in cases do
            received.Clear()
            system.Write path
            test <@ received |> Seq.toList = [ kind [ path ] ] @>

        // Not every file under the root: other obj/ output stays out.
        received.Clear()
        system.Write(Path.Combine(objDir, "BuiltIn.fs"))
        system.Write(Path.Combine(srcDir, "Notes.txt"))
        test <@ received.Count = 0 @>

        // The broad subscription is still one owned resource per watcher: disposing
        // the wrapper releases every one, so no built-in kind has a tail.
        (watcher :> IDisposable).Dispose()
        test <@ system.AllDisposed @>
        system.Write(Path.Combine(srcDir, "AfterDispose.fsproj"))
        test <@ received.Count = 0 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileWatcher.create with isMacOS=false when neither src nor tests exist`` () =
    withTempDir "watcher-nosrc" (fun tmpDir ->
        let mutable changes: FileChangeKind list = []
        let onChange change = changes <- change :: changes

        use watcher = FileWatcher.create tmpDir onChange (Some false) [] 0.05

        // The top-level one, for solutions and the root build files.
        let systemWatchers =
            watcher.Disposables |> List.filter (fun d -> d :? FileSystemWatcher)

        test <@ systemWatchers.Length = 1 @>)

// === Unit tests for syntheticPath ===

// A rerun emits a synthetic path so only the target plugin re-fires. Relative
// paths are resolved against the PROCESS working directory downstream, and that
// directory can be deleted out from under a long-lived daemon — after which a
// rerun fails on the vanished cwd rather than on anything to do with the plugin.
// Rooting removes the daemon's dependence on its own cwd for this path.

[<Fact(Timeout = 15000)>]
let ``syntheticPath is absolute, so a rerun never resolves against the process cwd`` () =
    let wildcard =
        FilePattern.syntheticPath "/repo" (FilePattern.parse "*.ratchet.json")

    let literal =
        FilePattern.syntheticPath "/repo" (FilePattern.parse "coverage-ratchet.json")

    test <@ Path.IsPathFullyQualified wildcard @>
    test <@ Path.IsPathFullyQualified literal @>

[<Fact(Timeout = 15000)>]
let ``syntheticPath still matches the pattern it was built from`` () =
    // Rooting must not cost the thing the path exists for: a literal compares by
    // file name and a wildcard by suffix, so both survive an absolute prefix.
    let wildcard = FilePattern.parse "*.ratchet.json"
    let literal = FilePattern.parse "coverage-ratchet.json"

    test <@ FilePattern.matches wildcard (FilePattern.syntheticPath "/repo" wildcard) @>
    test <@ FilePattern.matches literal (FilePattern.syntheticPath "/repo" literal) @>

// === Unit tests for matchesPattern ===

[<Fact(Timeout = 15000)>]
let ``matchesPattern wildcard suffix matches any path ending with suffix`` () =
    test <@ FilePattern.matches (FilePattern.parse "*.ratchet.json") "/repo/coverage.ratchet.json" @>
    test <@ FilePattern.matches (FilePattern.parse "*.ratchet.json") "/repo/nested/my.ratchet.json" @>

[<Fact(Timeout = 15000)>]
let ``matchesPattern wildcard does not match non-matching suffix`` () =
    test <@ not (FilePattern.matches (FilePattern.parse "*.ratchet.json") "/repo/foo.json") @>

[<Fact(Timeout = 15000)>]
let ``matchesPattern literal matches only exact filename`` () =
    test <@ FilePattern.matches (FilePattern.parse "coverage-ratchet.json") "/repo/coverage-ratchet.json" @>
    test <@ FilePattern.matches (FilePattern.parse "coverage-ratchet.json") "/repo/nested/coverage-ratchet.json" @>

[<Fact(Timeout = 15000)>]
let ``matchesPattern literal does not match files that merely end with the name`` () =
    test <@ not (FilePattern.matches (FilePattern.parse "coverage-ratchet.json") "/repo/my-coverage-ratchet.json") @>

// === Unit tests for isRelevantFileOrExtra ===

[<Fact(Timeout = 15000)>]
let ``isRelevantFileOrExtra accepts built-in extensions with no extras`` () =
    test <@ isRelevantFileOrExtra "/repo" [] "/repo/src/Lib.fs" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFileOrExtra accepts files matching wildcard pattern`` () =
    test <@ isRelevantFileOrExtra "/repo" [ FilePattern.parse "*.ratchet.json" ] "/repo/coverage.ratchet.json" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFileOrExtra accepts files matching literal filename pattern`` () =
    test <@ isRelevantFileOrExtra "/repo" [ FilePattern.parse "coverage-ratchet.json" ] "/repo/coverage-ratchet.json" @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFileOrExtra rejects files not matching extras or built-ins`` () =
    test <@ not (isRelevantFileOrExtra "/repo" [ FilePattern.parse "*.ratchet.json" ] "/repo/Program.cs") @>

[<Fact(Timeout = 15000)>]
let ``isRelevantFileOrExtra rejects extra-matching files in obj directory`` () =
    test
        <@
            not (
                isRelevantFileOrExtra
                    "/repo"
                    [ FilePattern.parse "*.ratchet.json" ]
                    "/repo/obj/Debug/config.ratchet.json"
            )
        @>

// === Integration tests: extra-pattern watcher fires for non-source patterns ===

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``portable watcher with wildcard pattern fires SourceChanged for matching file anywhere under the root`` () =
    withTempDir "watcher-extra-wild" (fun tmpDir ->
        let received = ResizeArray<FileChangeKind>()
        let system = FakeSystemWatchers()

        use _watcher =
            FileWatcher.createPortable tmpDir received.Add [ FilePattern.parse "*.ratchet.json" ] system.Factory
            :> IDisposable

        let topLevel = Path.Combine(tmpDir, "coverage.ratchet.json")
        let nested = Path.Combine(tmpDir, "nested", "my.ratchet.json")
        system.Write topLevel
        system.Write nested
        system.Write(Path.Combine(tmpDir, "foo.json"))

        test <@ received |> Seq.toList = [ SourceChanged [ topLevel ]; SourceChanged [ nested ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``portable watcher with literal filename pattern fires only for matching file`` () =
    withTempDir "watcher-extra-literal" (fun tmpDir ->
        let received = ResizeArray<FileChangeKind>()
        let system = FakeSystemWatchers()

        use _watcher =
            FileWatcher.createPortable tmpDir received.Add [ FilePattern.parse "coverage-ratchet.json" ] system.Factory
            :> IDisposable

        let configPath = Path.Combine(tmpDir, "coverage-ratchet.json")
        system.Write(Path.Combine(tmpDir, "my-coverage-ratchet.json"))
        system.Write configPath

        test <@ received |> Seq.toList = [ SourceChanged [ configPath ] ] @>)

// === Cross-instance dedup isolation (ContentDedup.Tracker) ===
// The hash store must be scoped per daemon instance, not process-globally. Two
// daemons in one process (parallel test daemons, or a restart over the same repo
// root) watch overlapping absolute paths, and the keys ARE absolute paths — so a
// hash written by daemon A would exactly collide with daemon B's.

[<Fact(Timeout = 15000)>]
let ``Tracker first observation reports changed even when another tracker already saw the file`` () =
    let tmpFile = FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-xinstance" + ".fs"

    try
        File.WriteAllText(tmpFile, "let x = 1")

        let trackerA = Tracker()
        let trackerB = Tracker()

        test <@ trackerA.HasContentChanged tmpFile = true @>
        // B's first ever observation of that path must still report changed. With a
        // shared global store this returns false and the genuine event is suppressed.
        test <@ trackerB.HasContentChanged tmpFile = true @>
    finally
        File.Delete(tmpFile)

[<Fact(Timeout = 15000)>]
let ``Tracker tracks its own state independently`` () =
    let tmpFile =
        FsHotWatch.TestRoots.TestRoot.freshPath "fshotwatch-instance-state" + ".fs"

    try
        File.WriteAllText(tmpFile, "let x = 1")
        let tracker = Tracker()
        test <@ tracker.HasContentChanged tmpFile = true @> // first: stores hash
        test <@ tracker.HasContentChanged tmpFile = false @> // unchanged
        File.WriteAllText(tmpFile, "let x = 2")
        test <@ tracker.HasContentChanged tmpFile = true @> // changed
    finally
        File.Delete(tmpFile)

// === FilePattern.parse must reject globs it cannot match consistently ===
//
// An embedded (non-leading) `*` diverges between the two matchers: the raw pattern
// goes to FileSystemWatcher.Filter, which GLOBS it (so the OS watcher fires for
// schema.users.sql), while FilePattern.matches treats it as a literal basename or
// suffix and never matches. The event fires and is silently dropped, so the user's
// file command never runs and never errors — parse must reject it at config load.

[<Fact(Timeout = 15000)>]
let ``parse rejects literal patterns with embedded wildcard`` () =
    Assert.Throws<ArgumentException>(fun () -> FilePattern.parse "schema.*.sql" |> ignore)
    |> ignore

[<Fact(Timeout = 15000)>]
let ``parse rejects wildcard patterns with additional embedded wildcard`` () =
    Assert.Throws<ArgumentException>(fun () -> FilePattern.parse "*.ratchet.*.json" |> ignore)
    |> ignore

[<Fact(Timeout = 15000)>]
let ``parse rejects empty pattern`` () =
    Assert.Throws<ArgumentException>(fun () -> FilePattern.parse "" |> ignore)
    |> ignore

[<Fact(Timeout = 15000)>]
let ``parse still accepts leading-wildcard and literal patterns`` () =
    test <@ FilePattern.parse "*.ratchet.json" = FilePattern.Wildcard ".ratchet.json" @>
    test <@ FilePattern.parse "coverage-ratchet.json" = FilePattern.Literal "coverage-ratchet.json" @>
    // A bare "*" (match everything) stays supported: both matchers agree on it.
    test <@ FilePattern.parse "*" = FilePattern.Wildcard "" @>

// === project.assets.json: restore metadata is not a package-graph change ===
// A restore run by another tool (Fable's project cracker is the observed one) rewrites
// `obj/project.assets.json` with a different `project.restore` block — Fable records
// `restoreLockProperties` naming its own lock file — while the resolved package graph
// (targets, libraries, packageFolders, frameworks) is byte-for-byte what the build's
// restore wrote. Reported as a change, it re-evaluated MSBuild and re-checked the
// project and every dependent right after a cold scan.

let private assetsJson (restoreExtra: string) (dependencyVersion: string) =
    $$"""{
  "version": 3,
  "targets": { "net10.0": { "FSharp.Core/{{dependencyVersion}}": { "type": "package" } } },
  "libraries": { "FSharp.Core/{{dependencyVersion}}": { "type": "package", "path": "fsharp.core/{{dependencyVersion}}" } },
  "packageFolders": { "/home/u/.nuget/packages/": {} },
  "project": {
    "version": "1.0.0",
    "restore": { "projectName": "App", "projectStyle": "PackageReference"{{restoreExtra}} },
    "frameworks": { "net10.0": { "dependencies": { "FSharp.Core": { "version": "[{{dependencyVersion}}, )" } } } }
  }
}"""

let private withAssetsFile (body: string -> unit) =
    let dir = Path.Combine(FsHotWatch.TestRoots.TestRoot.freshPath "fshw-assets", "obj")
    Directory.CreateDirectory dir |> ignore
    let path = Path.Combine(dir, "project.assets.json")

    try
        body path
    finally
        Directory.Delete(Path.GetDirectoryName dir, true)

[<Fact(Timeout = 15000)>]
let ``an assets rewrite that changes only restore metadata is not a content change`` () =
    withAssetsFile (fun path ->
        File.WriteAllText(path, assetsJson "" "10.1.401")
        let tracker = Tracker()
        tracker.Observe path

        File.WriteAllText(
            path,
            assetsJson
                """, "restoreLockProperties": { "restorePackagesWithLockFile": "false", "nuGetLockFilePath": "Fable.lock" }"""
                "10.1.401"
        )

        test <@ not (tracker.HasContentChanged path) @>)

[<Fact(Timeout = 15000)>]
let ``an assets rewrite that changes the resolved package graph is a content change`` () =
    withAssetsFile (fun path ->
        File.WriteAllText(path, assetsJson "" "10.1.401")
        let tracker = Tracker()
        tracker.Observe path
        File.WriteAllText(path, assetsJson "" "10.1.402")

        test <@ tracker.HasContentChanged path @>)

[<Fact(Timeout = 15000)>]
let ``an assets file that is not valid JSON is still compared by its bytes`` () =
    withAssetsFile (fun path ->
        File.WriteAllText(path, "{ not json")
        let tracker = Tracker()
        tracker.Observe path
        File.WriteAllText(path, "{ still not json")

        test <@ tracker.HasContentChanged path @>)

// === The macOS layout's seams, driven on any platform ===

/// Every native stream the macOS layout opens: its directories and kernel exclusions.
let private recordingNative () =
    let streams = ResizeArray<string list * string list>()

    let factory dirs exclusions _onFile _onCoalesced _latency : IDisposable =
        streams.Add((dirs, exclusions))
        inert "native"

    factory, streams

let private canonical (path: string) =
    match FsHotWatch.RepositoryIdentity.canonicalize path with
    | Ok p -> p.Value
    | Error e -> failwith $"%A{e}"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the macOS layout is one native stream over the worktree root with tooling dirs excluded in the kernel`` () =
    // Each FSEvents stream is its own fseventsd client, queued per file. The solution
    // and FileCommand-pattern watchers used to be .NET FileSystemWatchers: each one a
    // further recursive stream over the whole root that no exclusion reaches.
    withTempDir "watcher-native-layout" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
        let native, streams = recordingNative ()

        use watcher =
            FileWatcher.createWithFactories
                tmpDir
                ignore
                [ FilePattern.parse "*.ratchet.json"; FilePattern.parse "CHANGELOG.md" ]
                0.05
                FileWatcher.NativeStartRetry.none
                native
                (fun _repo _onChange _extras -> inert "polling")

        let root = canonical tmpDir
        test <@ watcher.Mode = WatcherMode.NativeEvents @>
        test <@ watcher.Disposables.Length = 1 @>

        test
            <@
                streams |> Seq.toList = [ [ root ],
                                          [ ".jj"
                                            ".git"
                                            ".fshw"
                                            "node_modules"
                                            ".devenv"
                                            ".direnv"
                                            ".idea"
                                            ".workspaces" ]
                                          |> List.map (fun d -> Path.Combine(root, d)) ]
            @>)

[<Fact(Timeout = 15000)>]
let ``kernel exclusions fit FSEvents and prune only what the polling walk prunes`` () =
    // Parity with the polling fallback: a path the native stream never sees is one
    // the polling walk never visits either, so the two watchers agree on scope.
    let names = kernelExclusions "/r" |> List.map Path.GetFileName
    test <@ names.Length <= FsHotWatch.MacFsEvents.MaxExclusionPaths @>
    test <@ names |> List.forall FsHotWatch.SafeWalk.ToolingExcludedDirs.Contains @>
    // A discovery root is never excluded.
    test <@ names |> List.forall (fun n -> n <> "src" && n <> "tests") @>
    test <@ kernelExclusions "/r" |> List.contains "/r/.workspaces" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a worktree with no discovery root still watches its solutions and patterns`` () =
    withTempDir "watcher-native-no-src" (fun tmpDir ->
        let native, streams = recordingNative ()

        use watcher =
            FileWatcher.createWithFactories
                tmpDir
                ignore
                []
                0.05
                FileWatcher.NativeStartRetry.none
                native
                (fun _repo _onChange _extras -> inert "polling")

        test <@ watcher.Mode = WatcherMode.NativeEvents @>
        test <@ streams |> Seq.map fst |> Seq.toList = [ [ canonical tmpDir ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the root stream passes discovery inputs, top-level solutions and patterns, and nothing else`` () =
    withTempDir "watcher-native-routing" (fun tmpDir ->
        let changes = ResizeArray<FileChangeKind>()
        let mutable captured: (string -> unit) option = None

        let native _dirs _exclusions onFile _onCoalesced _latency : IDisposable =
            captured <- Some onFile
            inert "native"

        use _watcher =
            FileWatcher.createWithFactories
                tmpDir
                changes.Add
                [ FilePattern.parse "*.ratchet.json" ]
                0.05
                FileWatcher.NativeStartRetry.none
                native
                (fun _repo _onChange _extras -> inert "polling")

        let onFile =
            captured |> Option.defaultWith (fun () -> failwith "no native callback")

        let write (relative: string) =
            let path = Path.Combine(tmpDir, relative)
            Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
            File.WriteAllText(path, relative)
            onFile path
            path

        let source = write "src/App/Program.fs"
        let project = write "tests/AppTests/AppTests.fsproj"
        let solution = write "App.sln"
        let ratchet = write "docs/coverage.ratchet.json"
        write "docs/Script.fs" |> ignore // an F# file outside the discovery roots
        write "sub/Nested.sln" |> ignore // a solution below the top level
        write "src/App/bin/Debug/App.fs" |> ignore // build output
        write "src/App/obj/x.ratchet.json" |> ignore // a pattern match in build output
        write "src/App/notes.txt" |> ignore

        test
            <@
                changes |> Seq.toList = [ SourceChanged [ source ]
                                          ProjectChanged [ project ]
                                          SolutionChanged
                                          SourceChanged [ ratchet ] ]
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coalesced native event rescans its subtree and emits only relevant files whose bytes changed`` () =
    withTempDir "watcher-native-coalesced" (fun tmpDir ->
        let src = Path.Combine(tmpDir, "src")
        Directory.CreateDirectory(src) |> ignore
        let changes = ResizeArray<FileChangeKind>()
        let mutable coalesced: (string -> unit) option = None

        let native _dirs _exclusions _onFile onCoalesced _latency : IDisposable =
            coalesced <- Some onCoalesced
            inert "native"

        use _watcher =
            FileWatcher.createWithFactories
                tmpDir
                changes.Add
                []
                0.05
                FileWatcher.NativeStartRetry.none
                native
                (fun _repo _onChange _extras -> inert "polling")

        let rescan =
            coalesced
            |> Option.defaultWith (fun () -> failwith "the macOS watcher never installed a coalesced callback")

        let lib = Path.Combine(src, "Lib.fs")
        File.WriteAllText(lib, "let x = 1")
        File.WriteAllText(Path.Combine(src, "notes.txt"), "not an F# input")
        rescan src
        test <@ changes |> Seq.toList = [ SourceChanged [ lib ] ] @>

        // Unchanged bytes, and a subtree that no longer exists, emit nothing.
        changes.Clear()
        rescan src
        rescan (Path.Combine(tmpDir, "removed"))
        test <@ changes |> Seq.toList |> List.isEmpty @>

        // A file deleted inside the coalesced window is a change, once.
        File.Delete lib
        rescan src
        rescan src
        test <@ changes |> Seq.toList = [ SourceChanged [ lib ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coalesced native event on the repository root rescans every discovery root and nothing outside them`` () =
    withTempDir "watcher-native-coalesced-root" (fun tmpDir ->
        let src = Path.Combine(tmpDir, "src")
        let tests = Path.Combine(tmpDir, "tests")
        let docs = Path.Combine(tmpDir, "docs")

        for dir in [ src; tests; docs ] do
            Directory.CreateDirectory(dir) |> ignore

        let changes = ResizeArray<FileChangeKind>()
        let mutable coalesced: (string -> unit) option = None

        let native _dirs _exclusions _onFile onCoalesced _latency : IDisposable =
            coalesced <- Some onCoalesced
            inert "native"

        use _watcher =
            FileWatcher.createWithFactories
                tmpDir
                changes.Add
                []
                0.05
                FileWatcher.NativeStartRetry.none
                native
                (fun _repo _onChange _extras -> inert "polling")

        let rescan =
            coalesced
            |> Option.defaultWith (fun () -> failwith "the macOS watcher never installed a coalesced callback")

        let lib = Path.Combine(src, "Lib.fs")
        let libTests = Path.Combine(tests, "LibTests.fs")
        File.WriteAllText(lib, "let x = 1")
        File.WriteAllText(libTests, "let y = 2")
        File.WriteAllText(Path.Combine(docs, "Outside.fs"), "let z = 3")

        // FSEvents can coalesce a whole worktree into one must-scan of its root; that
        // scan covers each discovery root in full, and only them.
        rescan tmpDir

        test <@ changes |> Seq.toList = [ SourceChanged [ lib ]; SourceChanged [ libTests ] ] @>)

/// Write `text` to `relative` under `root`, last written an hour ago.
let private writeAged (root: string) (relative: string) (text: string) =
    let path = Path.Combine(root, relative)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)
    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours -1.0)
    path

/// Start the macOS watcher over `tmpDir` on a fake native stream; `body` gets the
/// stream's per-file and must-scan callbacks and the changes emitted so far.
let private withNativeCallbacksFor
    (patterns: FilePattern list)
    (tmpDir: string)
    (body: (string -> unit) -> (string -> unit) -> ResizeArray<FileChangeKind> -> unit)
    =
    let changes = ResizeArray<FileChangeKind>()
    let mutable callbacks: ((string -> unit) * (string -> unit)) option = None

    let native _dirs _exclusions onFile onCoalesced _latency : IDisposable =
        callbacks <- Some(onFile, onCoalesced)
        inert "native"

    use _watcher =
        FileWatcher.createWithFactories
            tmpDir
            changes.Add
            patterns
            0.05
            FileWatcher.NativeStartRetry.none
            native
            (fun _repo _onChange _extras -> inert "polling")

    match callbacks with
    | Some(onFile, onCoalesced) -> body onFile onCoalesced changes
    | None -> failwith "the macOS watcher never installed its native callbacks"

let private withNativeCallbacks tmpDir body = withNativeCallbacksFor [] tmpDir body

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coalesced rescan right after start does not report files last written before the stream started`` () =
    // Production: a build right after a cold scan wrote thousands of obj/bin files,
    // FSEvents coalesced them into a must-scan of the root, and the empty ledger
    // reported all 2238 untouched sources under src/ and tests/ as created.
    withTempDir "watcher-coalesced-pre-stream" (fun tmpDir ->
        let a = writeAged tmpDir "src/P/A.fs" "let a = 1"

        withNativeCallbacks tmpDir (fun _ rescan changes ->
            rescan tmpDir
            test <@ changes |> Seq.toList |> List.isEmpty @>

            // Positive control: new bytes in A.fs and a new B.fs, both written after
            // the stream started, are reported, and only they.
            File.WriteAllText(a, "let a = 2")
            let b = Path.Combine(tmpDir, "src", "P", "B.fs")
            File.WriteAllText(b, "let b = 1")
            rescan tmpDir

            test <@ changes |> Seq.toList |> List.sort = List.sort [ SourceChanged [ a ]; SourceChanged [ b ] ] @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a per-file event for a file last written before the stream started still reports it`` () =
    // Only a coalesced rescan names files nobody wrote; a per-file event names one
    // the kernel saw written, so its first sighting stays a change.
    withTempDir "watcher-per-file-pre-stream" (fun tmpDir ->
        let a = writeAged tmpDir "src/P/A.fs" "let a = 1"

        withNativeCallbacks tmpDir (fun handle _ changes ->
            handle a
            test <@ changes |> Seq.toList = [ SourceChanged [ a ] ] @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coalesced rescan reports a pre-stream file once it has been edited`` () =
    // Recorded silently is still recorded: the next rescan compares against it.
    withTempDir "watcher-coalesced-pre-stream-edited" (fun tmpDir ->
        let a = writeAged tmpDir "src/P/A.fs" "let a = 1"

        withNativeCallbacks tmpDir (fun _ rescan changes ->
            rescan tmpDir
            File.WriteAllText(a, "let a = 2")
            File.SetLastWriteTimeUtc(a, DateTime.UtcNow.AddHours -1.0)
            rescan tmpDir
            test <@ changes |> Seq.toList = [ SourceChanged [ a ] ] @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coalesced rescan still reports an unreadable pre-stream file`` () =
    // Fail closed: a file nobody could read is never evidence that nothing happened.
    withTempDir "watcher-coalesced-pre-stream-unreadable" (fun tmpDir ->
        let a = writeAged tmpDir "src/P/A.fs" "let a = 1"
        File.SetUnixFileMode(a, UnixFileMode.None)

        try
            withNativeCallbacks tmpDir (fun _ rescan changes ->
                rescan tmpDir
                test <@ changes |> Seq.toList = [ SourceChanged [ a ] ] @>)
        finally
            File.SetUnixFileMode(a, UnixFileMode.UserRead ||| UnixFileMode.UserWrite))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coalesced rescan reports a deleted file nothing had seen since the watcher started`` () =
    // The daemon's first must-scan can be the one that stands for the deletion.
    withTempDir "watcher-coalesced-cold-delete" (fun tmpDir ->
        let gone = writeAged tmpDir "src/P/Gone.fs" "let a = 1"
        let goneDir = writeAged tmpDir "tests/Q/Q.fsproj" "<Project />"
        writeAged tmpDir "src/P/Kept.fs" "let b = 1" |> ignore

        withNativeCallbacks tmpDir (fun _ rescan changes ->
            File.Delete gone
            Directory.Delete(Path.GetDirectoryName goneDir, true)
            rescan tmpDir

            test
                <@
                    changes |> Seq.toList |> List.sort = List.sort
                        [ SourceChanged [ gone ]; ProjectChanged [ goneDir ] ]
                @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coalesced rescan reports only the deletions under the directory it names`` () =
    withTempDir "watcher-coalesced-delete-scope" (fun tmpDir ->
        let inside = writeAged tmpDir "src/P/A.fs" "let a = 1"
        let outside = writeAged tmpDir "src/PQ/B.fs" "let b = 1"

        withNativeCallbacks tmpDir (fun _ rescan changes ->
            File.Delete inside
            File.Delete outside
            rescan (Path.GetDirectoryName inside)
            test <@ changes |> Seq.toList = [ SourceChanged [ inside ] ] @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coalesced rescan of the root reports top-level solutions, root build files and FileCommand patterns`` () =
    withTempDir "watcher-coalesced-root-files" (fun tmpDir ->
        withNativeCallbacksFor [ FilePattern.parse "*.ratchet.json" ] tmpDir (fun _ rescan changes ->
            let write (relative: string) =
                let path = Path.Combine(tmpDir, relative)
                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                File.WriteAllText(path, relative)
                path

            let solution = write "App.sln"
            let props = write "Directory.Build.props"
            let ratchet = write "docs/coverage.ratchet.json"
            write "App.slnx" |> ignore
            write "sub/Nested.sln" |> ignore // a solution below the top level
            write "docs/Script.fs" |> ignore // an F# file outside the discovery roots
            write "src/App/obj/x.ratchet.json" |> ignore // build output
            write ".workspaces/other/y.ratchet.json" |> ignore // another checkout
            rescan tmpDir

            test
                <@
                    changes |> Seq.toList |> List.sort = List.sort
                        [ SolutionChanged
                          SolutionChanged
                          ProjectChanged [ props ]
                          SourceChanged [ ratchet ] ]
                @>

            // Below the root, a must-scan finds the pattern files of its own subtree only.
            changes.Clear()
            File.WriteAllText(ratchet, "edited")
            File.WriteAllText(solution, "edited")
            rescan (Path.Combine(tmpDir, "docs"))
            test <@ changes |> Seq.toList = [ SourceChanged [ ratchet ] ] @>

            // And their deletion, as any file's.
            changes.Clear()
            File.Delete ratchet
            File.Delete solution
            rescan tmpDir
            test <@ changes |> Seq.toList |> List.sort = List.sort [ SolutionChanged; SourceChanged [ ratchet ] ] @>))

[<Fact(Timeout = 15000)>]
let ``predatesStream needs a recorded start and a write before it, less the margin`` () =
    let started = DateTime(2026, 10, 5, 9, 36, 40, DateTimeKind.Utc)
    let hourBefore = started.AddHours -1.0

    let justOutsideMargin =
        started - coalescedFirstSightMargin - TimeSpan.FromMilliseconds 1.0

    let atMargin = started - coalescedFirstSightMargin
    let secondBefore = started.AddSeconds -1.0
    let secondAfter = started.AddSeconds 1.0
    test <@ not (predatesStream None hourBefore) @>
    test <@ predatesStream (Some started) justOutsideMargin @>
    // A write stamped inside the coarse-clock margin may have happened after the start.
    test <@ not (predatesStream (Some started) atMargin) @>
    test <@ not (predatesStream (Some started) secondBefore) @>
    test <@ not (predatesStream (Some started) secondAfter) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a native start fault falls back to the built-in content-polling watcher`` () =
    withTempDir "watcher-native-fault" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let native _dirs _exclusions _onFile _onCoalesced _latency : IDisposable =
            raise (InvalidOperationException "no event stream")

        use watcher =
            FileWatcher.createWithNativeStream tmpDir ignore [] 0.05 FileWatcher.NativeStartRetry.none native

        test <@ watcher.Mode = WatcherMode.ContentPolling "no event stream" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``forcing the macOS layout where FSEvents cannot load degrades to content polling`` () =
    if RuntimeInformation.IsOSPlatform(OSPlatform.OSX) then
        Assert.Skip("FSEvents loads on macOS; this is the host without it")
    else
        withTempDir "watcher-forced-macos" (fun tmpDir ->
            Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
            use watcher = FileWatcher.create tmpDir ignore (Some true) [] 0.05

            test
                <@
                    match watcher.Mode with
                    | WatcherMode.ContentPolling _ -> true
                    | _ -> false
                @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a repository root the poller cannot list asks for a full refresh`` () =
    if OperatingSystem.IsWindows() then
        Assert.Skip("Unix file modes")
    else
        withTempDir "watcher-root-unlistable" (fun tmpDir ->
            Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore
            let changes = ResizeArray<FileChangeKind>()

            use poller = new PollingFileWatcher(tmpDir, changes.Add, [], false, None, None)

            // Traversable but not listable: the source walk still works, the solution scan cannot.
            File.SetUnixFileMode(tmpDir, UnixFileMode.UserExecute)

            try
                poller.Poll()
            finally
                File.SetUnixFileMode(
                    tmpDir,
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )

            test <@ changes |> Seq.contains SolutionChanged @>)

// === the suite opens a real FSEvents stream only where a test asks for one ===

[<Fact(Timeout = 15000)>]
let ``test daemons choose their run mode through TestHelpers`` () =
    // The library's default options build a Watching daemon, whose watcher is a real FSEvents
    // stream on macOS. fseventsd keeps what it allocates for each stream, so a suite
    // that builds dozens of daemons it never feeds an event grows fseventsd on every
    // run. A test daemon names `oneShotDaemonOptions` or, when its watcher is the
    // subject, `watchingDaemonOptions`.
    let offenders =
        Directory.GetFiles(FsHotWatch.TestRoots.RepositoryTree.path "tests/FsHotWatch.Tests", "*.fs")
        |> Array.filter (fun file ->
            let name = Path.GetFileName file

            name <> "TestHelpers.fs"
            && File.ReadAllText(file).Contains("DaemonOptions" + ".defaults"))
        |> Array.map Path.GetFileName

    test <@ Array.isEmpty offenders @>

[<Fact(Timeout = 15000)>]
let ``tests move the process working directory only through TestHelpers`` () =
    // Every child process started while the process stands somewhere inherits it, and a
    // directory deleted while the process stands in it breaks every relative path, in
    // every test, until the process moves. `withProcessWorkingDirectory` always moves it
    // back; a test that moves it itself leaves it wherever it was when the test timed out.
    let testDirs =
        [ FsHotWatch.TestRoots.RepositoryTree.path "tests/FsHotWatch.Tests"
          FsHotWatch.TestRoots.RepositoryTree.path "tests/FsHotWatch.IntegrationTests" ]

    let moves (text: string) =
        text.Contains("SetCurrent" + "Directory")
        || text.Contains("Environment.Current" + "Directory <-")

    // TestHelpers moves it and moves it back. WorkingDirectoryDeletionTests moves and
    // deletes it only inside a child process it starts, never the test host's.
    let allowed = set [ "TestHelpers.fs"; "WorkingDirectoryDeletionTests.fs" ]

    let offenders =
        testDirs
        |> List.collect (fun dir -> Directory.GetFiles(dir, "*.fs") |> List.ofArray)
        |> List.filter (fun file -> not (allowed.Contains(Path.GetFileName file)) && moves (File.ReadAllText file))
        |> List.map Path.GetFileName

    test <@ List.isEmpty offenders @>

// === Inputs that produced no event ===

[<Fact(Timeout = 15000)>]
let ``an F# signature file is a relevant source change`` () =
    // The defect: `.fsi` was not a relevant extension, so editing a signature file
    // produced no event and nothing was re-checked.
    test <@ isRelevantFile "/repo/src/Lib.fsi" @>
    test <@ acceptsUnderRoot "/repo" [] "/repo/src/Lib.fsi" @>
    test <@ classifyChange "/repo/src/Lib.fsi" = SourceChanged [ "/repo/src/Lib.fsi" ] @>

[<Fact(Timeout = 15000)>]
let ``root-level build and toolchain files are project changes`` () =
    // The defect: a stream accepted only F# inputs under `src/` and `tests/` and
    // solutions at the top level, so a root Directory.Build.props, Directory.Build.targets
    // or global.json, each of which decides what every project compiles, produced no event.
    let accepts = acceptsUnderRoot "/repo" []

    for name in
        [ "Directory.Build.props"
          "Directory.Build.targets"
          "global.json"
          "Directory.Packages.props" ] do
        let path = "/repo/" + name
        test <@ accepts path @>
        test <@ classifyChange path = ProjectChanged [ path ] @>

    // A non-input at the root, and a toolchain name below the root, stay out.
    test <@ not (accepts "/repo/notes.json") @>
    test <@ not (accepts "/repo/docs/global.json") @>

[<Fact(Timeout = 15000)>]
let ``a stream over a checkout under a bin directory accepts the repository's own sources`` () =
    // The defect: the generated-output test read the absolute path, so a root under
    // `~/bin/` produced no event for any of its own source files.
    let root = "/home/dev/bin/repo"
    let accepts = acceptsUnderRoot root []
    test <@ accepts "/home/dev/bin/repo/src/Lib.fs" @>
    test <@ not (accepts "/home/dev/bin/repo/src/bin/Debug/Lib.fs") @>

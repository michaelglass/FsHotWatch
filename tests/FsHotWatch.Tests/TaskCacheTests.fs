module FsHotWatch.Tests.TaskCacheTests

open System
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.ErrorLedger
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.TaskCache
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.FileTaskCache

/// The spelling the plugin framework keys a per-file cache entry by: REPO-RELATIVE,
/// so an entry survives being read in another checkout. A test that
/// stores under the absolute path stores under a key the framework will never look up.
let private compositeFileKey (repoRoot: string) (file: string) =
    FsHotWatch.CachePathIdentity.keyOf (Some repoRoot) file


let private fixedTime = DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)

/// Helper to construct a CompositeKey with a file.
let private ck plugin file : CompositeKey = { Plugin = plugin; File = Some file }

/// Helper to construct a CompositeKey without a file.
let private ckPlugin plugin : CompositeKey = { Plugin = plugin; File = None }

let private hash (s: string) = ContentHash.create s

let private makeResult (cacheKey: string) =
    { CacheKey = hash cacheKey
      Errors = []
      Status = cachedFileDone
      EmittedEvents = [] }

[<Fact(Timeout = 15000)>]
let ``TryGet returns None for unknown key`` () =
    let cache = InMemoryTaskCache()
    let result = cache.TryGet(ck "build" "Foo.fs", hash "hash1")
    test <@ result = None @>

[<Fact(Timeout = 15000)>]
let ``Set then TryGet roundtrip`` () =
    let cache = InMemoryTaskCache()
    let expected = makeResult "hash1"
    cache.Set(ck "build" "Foo.fs", hash "hash1", expected)
    let result = cache.TryGet(ck "build" "Foo.fs", hash "hash1")
    test <@ result = Some expected @>

[<Fact(Timeout = 15000)>]
let ``TryGet returns None when cacheKey does not match`` () =
    let cache = InMemoryTaskCache()
    let entry = makeResult "hash1"
    cache.Set(ck "build" "Foo.fs", hash "hash1", entry)
    let result = cache.TryGet(ck "build" "Foo.fs", hash "hash2")
    test <@ result = None @>

[<Fact(Timeout = 15000)>]
let ``Clear removes all entries`` () =
    let cache = InMemoryTaskCache()
    cache.Set(ck "build" "Foo.fs", hash "h1", makeResult "h1")
    cache.Set(ck "lint" "Bar.fs", hash "h2", makeResult "h2")
    cache.Clear()
    test <@ cache.TryGet(ck "build" "Foo.fs", hash "h1") = None @>
    test <@ cache.TryGet(ck "lint" "Bar.fs", hash "h2") = None @>

[<Fact(Timeout = 15000)>]
let ``ClearPlugin removes only that plugin's entries`` () =
    let cache = InMemoryTaskCache()
    let lintResult = makeResult "h3"
    cache.Set(ck "build" "Foo.fs", hash "h1", makeResult "h1")
    cache.Set(ck "build" "Bar.fs", hash "h2", makeResult "h2")
    cache.Set(ck "lint" "Foo.fs", hash "h3", lintResult)
    cache.Set(ckPlugin "build", hash "h4", makeResult "h4")
    cache.ClearPlugin("build")
    test <@ cache.TryGet(ck "build" "Foo.fs", hash "h1") = None @>
    test <@ cache.TryGet(ck "build" "Bar.fs", hash "h2") = None @>
    test <@ cache.TryGet(ckPlugin "build", hash "h4") = None @>
    test <@ cache.TryGet(ck "lint" "Foo.fs", hash "h3") = Some lintResult @>

[<Fact(Timeout = 15000)>]
let ``ClearFile removes entries matching the file`` () =
    let cache = InMemoryTaskCache()
    let barResult = makeResult "h3"
    cache.Set(ck "build" "Foo.fs", hash "h1", makeResult "h1")
    cache.Set(ck "lint" "Foo.fs", hash "h2", makeResult "h2")
    cache.Set(ck "build" "Bar.fs", hash "h3", barResult)
    cache.ClearFile("Foo.fs")
    test <@ cache.TryGet(ck "build" "Foo.fs", hash "h1") = None @>
    test <@ cache.TryGet(ck "lint" "Foo.fs", hash "h2") = None @>
    test <@ cache.TryGet(ck "build" "Bar.fs", hash "h3") = Some barResult @>

[<Fact(Timeout = 15000)>]
let ``ClearPluginFile removes specific entry`` () =
    let cache = InMemoryTaskCache()
    let barResult = makeResult "h2"
    let lintResult = makeResult "h3"
    cache.Set(ck "build" "Foo.fs", hash "h1", makeResult "h1")
    cache.Set(ck "build" "Bar.fs", hash "h2", barResult)
    cache.Set(ck "lint" "Foo.fs", hash "h3", lintResult)
    cache.ClearPluginFile("build", "Foo.fs")
    test <@ cache.TryGet(ck "build" "Foo.fs", hash "h1") = None @>
    test <@ cache.TryGet(ck "build" "Bar.fs", hash "h2") = Some barResult @>
    test <@ cache.TryGet(ck "lint" "Foo.fs", hash "h3") = Some lintResult @>

[<Fact(Timeout = 15000)>]
let ``defaultCacheKey returns commit_id for FileChecked`` () =
    let getCommitId () = Some "abc123"
    let event: PluginEvent<unit> = FileChecked(Unchecked.defaultof<FileCheckResult>)
    let result = defaultCacheKey getCommitId event
    test <@ result = Some(hash "abc123") @>

[<Fact(Timeout = 15000)>]
let ``defaultCacheKey returns commit_id for FileChanged`` () =
    let getCommitId () = Some "abc123"
    let event: PluginEvent<unit> = FileChanged(SourceChanged [ "/tmp/Foo.fs" ])
    let result = defaultCacheKey getCommitId event
    test <@ result = Some(hash "abc123") @>

[<Fact(Timeout = 15000)>]
let ``defaultCacheKey returns commit_id for BuildCompleted`` () =
    let getCommitId () = Some "abc123"
    let event: PluginEvent<unit> = BuildCompleted BuildSucceeded
    let result = defaultCacheKey getCommitId event
    test <@ result = Some(hash "abc123") @>

[<Fact(Timeout = 15000)>]
let ``defaultCacheKey returns None when jj unavailable`` () =
    let getCommitId () = None
    let event: PluginEvent<unit> = FileChanged(SourceChanged [ "/tmp/Foo.fs" ])
    let result = defaultCacheKey getCommitId event
    test <@ result = None @>

[<Fact(Timeout = 15000)>]
let ``defaultCacheKey returns None for Custom events`` () =
    let getCommitId () = Some "abc123"
    let event: PluginEvent<string> = Custom "hello"
    let result = defaultCacheKey getCommitId event
    test <@ result = None @>

[<Fact(Timeout = 15000)>]
let ``ITaskCache interface methods dispatch to implementation`` () =
    let cache = InMemoryTaskCache() :> ITaskCache
    let entry = makeResult "h1"
    cache.Set (ck "build" "Foo.fs") (hash "h1") entry
    cache.Set (ck "build" "Bar.fs") (hash "h2") (makeResult "h2")
    cache.Set (ck "lint" "Foo.fs") (hash "h3") (makeResult "h3")

    test <@ cache.TryGet (ck "build" "Foo.fs") (hash "h1") = Some entry @>

    cache.ClearPluginFile "build" "Foo.fs"
    test <@ cache.TryGet (ck "build" "Foo.fs") (hash "h1") = None @>

    cache.ClearFile "Bar.fs"
    test <@ cache.TryGet (ck "build" "Bar.fs") (hash "h2") = None @>

    cache.ClearPlugin "lint"
    test <@ cache.TryGet (ck "lint" "Foo.fs") (hash "h3") = None @>

    cache.Set (ck "a" "F.fs") (hash "k") (makeResult "k")
    cache.Clear()
    test <@ cache.TryGet (ck "a" "F.fs") (hash "k") = None @>

[<Fact(Timeout = 15000)>]
let ``saltedCacheKey appends non-empty salt to commit`` () =
    let getCommitId () = Some "abc123"
    let event: PluginEvent<unit> = BuildCompleted BuildSucceeded
    let result = saltedCacheKey (fun _ -> "salty") getCommitId event
    test <@ result = Some(hash "abc123:salty") @>

[<Fact(Timeout = 15000)>]
let ``saltedCacheKey omits separator for empty salt`` () =
    let getCommitId () = Some "abc123"
    let event: PluginEvent<unit> = FileChecked(Unchecked.defaultof<FileCheckResult>)
    let result = saltedCacheKey (fun _ -> "") getCommitId event
    test <@ result = Some(hash "abc123") @>

[<Fact(Timeout = 15000)>]
let ``saltedCacheKey returns None for Custom events regardless of salt`` () =
    let getCommitId () = Some "abc123"
    let event: PluginEvent<string> = Custom "hello"
    let result = saltedCacheKey (fun _ -> "salty") getCommitId event
    test <@ result = None @>

[<Fact(Timeout = 15000)>]
let ``saltedCacheKey returns None when commit unavailable`` () =
    let getCommitId () = None
    let event: PluginEvent<unit> = FileChecked(Unchecked.defaultof<FileCheckResult>)
    let result = saltedCacheKey (fun _ -> "salty") getCommitId event
    test <@ result = None @>

[<Fact(Timeout = 15000)>]
let ``optionalSaltedCacheKey returns None when getCommitId is None`` () =
    let result: (PluginEvent<unit> -> ContentHash option) option =
        optionalSaltedCacheKey (fun _ -> "x") None

    test <@ Option.isNone result @>

// --- merkle cache key tests ---

[<Fact(Timeout = 15000)>]
let ``merkleCacheKey is stable for identical inputs`` () =
    let a = merkleCacheKey [ "tool", "FSharpLint-1.0"; "src", "let x = 1" ]
    let b = merkleCacheKey [ "tool", "FSharpLint-1.0"; "src", "let x = 1" ]
    test <@ a = b @>

[<Fact(Timeout = 15000)>]
let ``merkleCacheKey changes when any input value changes`` () =
    let baseline = merkleCacheKey [ "tool", "v1"; "src", "let x = 1" ]
    let editedSrc = merkleCacheKey [ "tool", "v1"; "src", "let x = 2" ]
    let editedTool = merkleCacheKey [ "tool", "v2"; "src", "let x = 1" ]
    test <@ baseline <> editedSrc @>
    test <@ baseline <> editedTool @>

[<Fact(Timeout = 15000)>]
let ``merkleCacheKey is order-independent on labels`` () =
    let a = merkleCacheKey [ "tool", "v1"; "src", "x" ]
    let b = merkleCacheKey [ "src", "x"; "tool", "v1" ]
    test <@ a = b @>

[<Fact(Timeout = 15000)>]
let ``merkleCacheKey distinguishes "ab","" from "a","b"`` () =
    // Guard against naive concatenation collision.
    let a = merkleCacheKey [ "x", "ab"; "y", "" ]
    let b = merkleCacheKey [ "x", "a"; "y", "b" ]
    test <@ a <> b @>

[<Fact(Timeout = 15000)>]
let ``LintPlugin cache key is stable across runs for same file content`` () =
    // The key depends on file CONTENT, not on a jj commit_id that would change on every
    // save — so editing Foo.fs and reverting it hits the cache.
    let handler = FsHotWatch.Lint.LintPlugin.create None None None None

    let mkResult (file: string) (source: string) : FileCheckResult =
        { File = AbsFilePath.create file
          Source = source
          CheckResults = fixtureParseOnly ()
          ProjectOptions = fixtureOptions ()
          Version = 0L
          ModelGeneration = None
          Frame = None
          Placed = Map.empty
          Upstream = None }

    match handler.CacheKey with
    | None -> failwith "expected LintPlugin to provide a CacheKey"
    | Some keyOf ->
        let keyFn = keyOf handler.Init
        let a = keyFn (FileChecked(mkResult "/src/Foo.fs" "let x = 1"))
        let b = keyFn (FileChecked(mkResult "/src/Foo.fs" "let x = 1"))
        let edited = keyFn (FileChecked(mkResult "/src/Foo.fs" "let x = 2"))
        test <@ a = b @>
        test <@ a <> edited @>

[<Fact(Timeout = 15000)>]
let ``LintPlugin cache key is None for non-FileChecked events`` () =
    let handler = FsHotWatch.Lint.LintPlugin.create None None None None

    match handler.CacheKey with
    | None -> failwith "expected LintPlugin to provide a CacheKey"
    | Some keyOf ->
        let keyFn = keyOf handler.Init
        let result = keyFn (FileChanged(SourceChanged [ "/src/Foo.fs" ]))
        test <@ result = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``LintPlugin cache key reflects config file content`` () =
    withTempDir "lint-config" (fun tmpDir ->
        let configPath = System.IO.Path.Combine(tmpDir, "fsharplint.json")
        System.IO.File.WriteAllText(configPath, "{\"rules\":\"v1\"}")
        let handler1 = FsHotWatch.Lint.LintPlugin.create None (Some configPath) None None

        let mkResult source : FileCheckResult =
            { File = AbsFilePath.create "/src/Foo.fs"
              Source = source
              CheckResults = fixtureParseOnly ()
              ProjectOptions = fixtureOptions ()
              Version = 0L
              ModelGeneration = None
              Frame = None
              Placed = Map.empty
              Upstream = None }

        match handler1.CacheKey with
        | None -> failwith "expected CacheKey"
        | Some keyOf ->
            let k1 = keyOf handler1.Init
            let key1 = k1 (FileChecked(mkResult "let x = 1"))
            System.IO.File.WriteAllText(configPath, "{\"rules\":\"v2\"}")
            let handler2 = FsHotWatch.Lint.LintPlugin.create None (Some configPath) None None

            match handler2.CacheKey with
            | None -> failwith "expected CacheKey"
            | Some keyOf ->
                let k2 = keyOf handler2.Init
                let key2 = k2 (FileChecked(mkResult "let x = 1"))
                test <@ key1 <> key2 @>)

[<Fact(Timeout = 15000)>]
let ``§1: LintPlugin cache key reflects FCS check signature for ParseOnly vs FullCheck`` () =
    // Identical source bytes can still produce different lint results, because Lint inspects
    // type info from the check results when they are available.
    let handler = FsHotWatch.Lint.LintPlugin.create None None None None

    let mkResult (file: string) (source: string) (state: FileCheckState) : FileCheckResult =
        { File = AbsFilePath.create file
          Source = source
          CheckResults = state
          ProjectOptions = fixtureOptions ()
          Version = 0L
          ModelGeneration = None
          Frame = None
          Placed = Map.empty
          Upstream = None }

    match handler.CacheKey with
    | None -> failwith "expected CacheKey"
    | Some keyOf ->
        let keyFn = keyOf handler.Init

        let parseOnly =
            keyFn (FileChecked(mkResult "/src/X.fs" "let x = 1" (fixtureParseOnly ())))

        let fullCheck =
            keyFn (FileChecked(mkResult "/src/X.fs" "let x = 1" (fixtureFullCheck ())))

        test <@ parseOnly.IsSome @>
        test <@ fullCheck.IsSome @>
        test <@ parseOnly <> fullCheck @>

[<Fact(Timeout = 15000)>]
let ``LintPlugin cache key uses missing-config marker when config path doesn't exist`` () =
    // The `Some path` branch where the file is not on disk: a stable key, no exception, and
    // distinct from the `None` case.
    let h1 =
        FsHotWatch.Lint.LintPlugin.create None (Some "/nonexistent/fsharplint.json") None None

    let h2 = FsHotWatch.Lint.LintPlugin.create None None None None

    let mkResult () : FileCheckResult =
        { File = AbsFilePath.create "/src/Foo.fs"
          Source = "let x = 1"
          CheckResults = fixtureParseOnly ()
          ProjectOptions = fixtureOptions ()
          Version = 0L
          ModelGeneration = None
          Frame = None
          Placed = Map.empty
          Upstream = None }

    let evt = FileChecked(mkResult ())

    let k1 = h1.CacheKey |> Option.bind (fun f -> f h1.Init evt)
    let k2 = h2.CacheKey |> Option.bind (fun f -> f h2.Init evt)
    test <@ k1.IsSome @>
    test <@ k1 <> k2 @>

[<Fact(Timeout = 15000)>]
let ``optionalSaltedCacheKey wraps getSalt when getCommitId is Some`` () =
    let getCommitId = Some(fun () -> Some "abc123")

    let keyFn =
        optionalSaltedCacheKey (fun _ -> "salty") getCommitId
        |> Option.defaultWith (fun () -> failwith "expected Some")

    let event: PluginEvent<unit> = BuildCompleted BuildSucceeded
    test <@ keyFn event = Some(hash "abc123:salty") @>

// --- Integration tests: cache intercept in registerHandler ---

/// A null checker is fine for tests that don't perform actual compilation.
let private nullChecker =
    Unchecked.defaultof<FSharp.Compiler.CodeAnalysis.FSharpChecker>

// The cache intercept reads neither Source nor the check's FCS objects, so these override the shared
// helper rather than build the record by hand.
let private dummyFileCheckResult file =
    { fakeFileCheckResult file with
        Source = "" }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``plugin skips Update on cache hit and replays errors`` () =
    let cache = InMemoryTaskCache()

    let cachedErrors =
        [ ("/src/A.fs",
           [ { Message = "cached warning"
               Severity = DiagnosticSeverity.Warning
               Line = 1
               Column = 0
               Code = None
               Detail = None } ]) ]

    let cachedResult: TaskCacheResult =
        { CacheKey = hash "commit-abc"
          Errors = cachedErrors
          Status = cachedFileDone
          EmittedEvents = [] }

    cache.Set(ck "test-plugin" (compositeFileKey "/tmp/test" "/src/A.fs"), hash "commit-abc", cachedResult)

    let mutable updateCallCount = 0

    let host = PluginHost(nullChecker, "/tmp/test", taskCache = (cache :> ITaskCache))
    host.WorkStore.PublishProjectModel fixtureModel

    let handler: PluginHandler<unit, obj> =
        { Name = PluginName.create "test-plugin"
          Init = ()
          Update =
            fun ctx state _event ->
                async {
                    updateCallCount <- updateCallCount + 1
                    ctx.ReportStatus(completedAt DateTime.UtcNow)
                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChecked ]
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(hash "commit-abc"))
          Teardown = None }

    host.RegisterHandler(handler)
    host.EmitFileChecked(dummyFileCheckResult "/src/A.fs")

    waitForQuiescent host 12000

    test <@ updateCallCount = 0 @>
    test <@ host.HasFailingReasons(warningsAreFailures = true) @>

    test
        <@
            host.GetErrors()
            |> Map.toList
            |> List.sumBy (fun (_, entries) -> entries.Length) = 1
        @>

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``plugin stores result on cache miss then hits on second event`` () =
    let cache = InMemoryTaskCache()
    let mutable updateCallCount = 0

    let host = PluginHost(nullChecker, "/tmp/test", taskCache = (cache :> ITaskCache))
    host.WorkStore.PublishProjectModel fixtureModel

    let handler: PluginHandler<unit, obj> =
        { Name = PluginName.create "counter-plugin"
          Init = ()
          Update =
            fun ctx state _event ->
                async {
                    updateCallCount <- updateCallCount + 1
                    ctx.ReportStatus(completedAt DateTime.UtcNow)
                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChecked ]
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(hash "commit-xyz"))
          Teardown = None }

    host.RegisterHandler(handler)

    host.EmitFileChecked(dummyFileCheckResult "/src/B.fs")
    waitForTerminalStatus host "counter-plugin" 5000
    test <@ updateCallCount = 1 @>

    // Same cache key. There is no status transition to wait on — the replay sets the same
    // terminal status — so this sleeps rather than polls.
    host.EmitFileChecked(dummyFileCheckResult "/src/B.fs")
    Thread.Sleep(200)
    test <@ updateCallCount = 1 @>

// The key names the file and its inputs, not the model, so a hit for a result
// stamped by a model the host no longer publishes would stand in for a fold the
// handler may refuse. Such a result always reaches `Update` and is never stored.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a FileChecked from a superseded model is neither replayed nor cached`` () =
    let cache = InMemoryTaskCache()
    let compKey = ck "stale-plugin" (compositeFileKey "/tmp/test" "/src/C.fs")

    cache.Set(
        compKey,
        hash "commit-stale",
        { CacheKey = hash "commit-stale"
          Errors = [ ("/src/C.fs", [ ErrorEntry.warningWithDetail "cached warning" "d" ]) ]
          Status = cachedFileDone
          EmittedEvents = [] }
    )

    let mutable updateCallCount = 0
    let host = PluginHost(nullChecker, "/tmp/test", taskCache = (cache :> ITaskCache))
    host.WorkStore.PublishProjectModel(fixtureModelOf 2L)

    let handler: PluginHandler<unit, obj> =
        { Name = PluginName.create "stale-plugin"
          Init = ()
          Update =
            fun ctx state _event ->
                async {
                    System.Threading.Interlocked.Increment(&updateCallCount) |> ignore
                    ctx.ReportStatus(completedAt DateTime.UtcNow)
                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChecked ]
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(hash "commit-stale"))
          Teardown = None }

    host.RegisterHandler(handler)
    // Stamped with generation 1; the host publishes generation 2.
    host.EmitFileChecked(dummyFileCheckResult "/src/C.fs")
    waitForTerminalStatus host "stale-plugin" 5000

    test <@ updateCallCount = 1 @>
    test <@ host.GetErrorsByPlugin "stale-plugin" |> Map.isEmpty @>
    // The run's own (empty) result did not overwrite the entry.
    test <@ (cache.TryGet(compKey, hash "commit-stale") |> Option.map _.Errors.IsEmpty) = Some false @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``plugin runs Update when cache key changes`` () =
    let cache = InMemoryTaskCache()
    let mutable updateCallCount = 0
    let mutable currentCommit = "commit-1"

    let host = PluginHost(nullChecker, "/tmp/test", taskCache = (cache :> ITaskCache))

    let handler: PluginHandler<unit, obj> =
        { Name = PluginName.create "key-change-plugin"
          Init = ()
          Update =
            fun ctx state _event ->
                async {
                    updateCallCount <- updateCallCount + 1
                    ctx.ReportStatus(completedAt DateTime.UtcNow)
                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChecked ]
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(hash currentCommit))
          Teardown = None }

    host.RegisterHandler(handler)

    host.EmitFileChecked(dummyFileCheckResult "/src/C.fs")
    waitForTerminalStatus host "key-change-plugin" 5000
    test <@ updateCallCount = 1 @>

    currentCommit <- "commit-2"
    host.EmitFileChecked(dummyFileCheckResult "/src/C.fs")
    waitUntil (fun () -> updateCallCount = 2) 12000
    test <@ updateCallCount = 2 @>

// --- FileTaskCache tests ---

// ---------------------------------------------------------------------------
// Finding 5 — the task cache grew without bound.
// ---------------------------------------------------------------------------
//
// Entries are named `{plugin--file}@{contentHash}.json` "so multiple versions coexist", but
// `tryGet` reconstructs the exact path from the key — so only the entry matching the CURRENT
// content is reachable and every prior one is dead weight nothing removed. Each edit added
// one forever: 3,126 files / 13 MB in a ~1.5-day-old workspace, while `Stats`/`clearFile`/
// `clearPlugin` full-scan the directory on every call.
//
// RED-BEFORE-GREEN: remove the `pruneSiblingsOf` call from `set` and the file count is 3.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache keeps only the newest entry per plugin+file`` () =
    withTempDir "ftc-prune" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir) :> ITaskCache
        let key = ck "lint" "/src/A.fs"

        let resultFor (h: string) =
            { CacheKey = hash h
              Errors = []
              Status = cachedFileDone
              EmittedEvents = [] }

        // Three successive edits to the same file — three content hashes.
        for h in [ "v1"; "v2"; "v3" ] do
            cache.Set key (hash h) (resultFor h)

        let files = System.IO.Directory.GetFiles(tmpDir, "*.json")
        test <@ files.Length = 1 @>

        test <@ (cache.TryGet key (hash "v3")).IsSome @>
        // Collecting the superseded entries costs nothing: they were already unreachable,
        // since no lookup keyed by old content can be issued once the content has moved on.
        test <@ (cache.TryGet key (hash "v1")).IsNone @>
        test <@ (cache.TryGet key (hash "v2")).IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache ClearFile finds the entry of a file whose path holds an at sign`` () =
    withTempDir "filecache-at-path" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir) :> ITaskCache
        let kept = makeResult "h2"
        cache.Set (ck "lint" "a/@b/x.fs") (hash "h1") (makeResult "h1")
        cache.Set (ck "lint" "a/@b/y.fs") (hash "h2") kept
        cache.ClearFile "a/@b/x.fs"
        test <@ cache.TryGet (ck "lint" "a/@b/x.fs") (hash "h1") = None @>
        test <@ cache.TryGet (ck "lint" "a/@b/y.fs") (hash "h2") = Some kept @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache pruning never touches a DIFFERENT plugin or file`` () =
    withTempDir "ftc-prune-scope" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir) :> ITaskCache

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents = [] }

        // Same file, different plugin; same plugin, different file; and a
        // plugin-only (file-less) key — none may be collected by a sibling prune.
        cache.Set (ck "lint" "/src/A.fs") (hash "k") { result with CacheKey = hash "k" }
        cache.Set (ck "analyzers" "/src/A.fs") (hash "k") { result with CacheKey = hash "k" }
        cache.Set (ck "lint" "/src/B.fs") (hash "k") { result with CacheKey = hash "k" }
        cache.Set (ckPlugin "build") (hash "k") { result with CacheKey = hash "k" }

        cache.Set (ck "lint" "/src/A.fs") (hash "k2") { result with CacheKey = hash "k2" }

        test <@ (cache.TryGet (ck "lint" "/src/A.fs") (hash "k2")).IsSome @>
        test <@ (cache.TryGet (ck "analyzers" "/src/A.fs") (hash "k")).IsSome @>
        test <@ (cache.TryGet (ck "lint" "/src/B.fs") (hash "k")).IsSome @>
        test <@ (cache.TryGet (ckPlugin "build") (hash "k")).IsSome @>
        test <@ System.IO.Directory.GetFiles(tmpDir, "*.json").Length = 4 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache prune failure never propagates (cache hygiene must not fail a task)`` () =
    // The prune runs immediately AFTER a successful write, so a failure here would throw
    // away a result the task had already earned. It cannot be staged through `Set` — a
    // directory that refuses a delete also refuses the preceding write — hence the direct
    // call.
    if not (OperatingSystem.IsWindows()) then
        withTempDir "ftc-prune-fail" (fun tmpDir ->
            let sibling = System.IO.Path.Combine(tmpDir, "lint---src-A.fs@deadbeefcafe.json")
            System.IO.File.WriteAllText(sibling, "{}")

            // Deleting a directory ENTRY needs write permission on the DIRECTORY.
            System.IO.File.SetUnixFileMode(
                tmpDir,
                System.IO.UnixFileMode.UserRead ||| System.IO.UnixFileMode.UserExecute
            )

            try
                pruneSupersededSiblings [ sibling ] "/some/other/keep.json"
            finally
                System.IO.File.SetUnixFileMode(
                    tmpDir,
                    System.IO.UnixFileMode.UserRead
                    ||| System.IO.UnixFileMode.UserWrite
                    ||| System.IO.UnixFileMode.UserExecute
                )

            // The sibling survived, so the delete really did fail — this proves the swallow
            // rather than merely that nothing was there to delete.
            test <@ System.IO.File.Exists sibling @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache prune keeps collecting after one delete fails`` () =
    // Each delete is independently guarded, so one undeletable sibling cannot shield the
    // rest — the old shape wrapped the whole loop in a single `try`, and the first throw
    // abandoned every sibling after it. The undeletable one is a DIRECTORY at an entry's
    // path, which `File.Delete` refuses without any permission games.
    withTempDir "ftc-prune-partial" (fun tmpDir ->
        let blocker = System.IO.Path.Combine(tmpDir, "lint---src-A.fs@aaaaaaaaaaaa.json")

        let collectable =
            System.IO.Path.Combine(tmpDir, "lint---src-A.fs@bbbbbbbbbbbb.json")

        System.IO.Directory.CreateDirectory(blocker) |> ignore
        System.IO.File.WriteAllText(collectable, "{}")

        pruneSupersededSiblings [ blocker; collectable ] "/some/other/keep.json"

        test <@ System.IO.Directory.Exists blocker @>
        test <@ not (System.IO.File.Exists collectable) @>)

// ---------------------------------------------------------------------------
// The prune must not SCAN. Its cost cannot be a function of the cache's size.
// ---------------------------------------------------------------------------
//
// `Directory.EnumerateFiles(dir, pattern)` is not a prefix-optimised syscall: it readdirs
// the WHOLE directory and pattern-matches in managed code. A cold scan writes ~3 entries per
// source file (Lint, Analyzers and FormatCheck each carry a per-`FileChecked` key) into a
// directory that grows at the same rate, so a prune that scans makes the cold scan
// QUADRATIC — measured at ~2.2ms per scan against 4,500 entries, i.e. ~10s of pure directory
// scanning on a 1500-file repo, on exactly the paths that were already timing out.
//
// RED-BEFORE-GREEN: restore the `EnumerateFiles(cacheDir, prefix + "*.json")` prune and this
// reads 200, not 0.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache write path never scans the directory (prune cost is independent of cache size)`` () =
    withTempDir "ftc-prune-cost" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        // The constructor's one-time sweeps are the only scans this cache is allowed.
        let afterConstruction = cache.DirectoryScanCount
        let itc = cache :> ITaskCache

        let resultFor (h: string) =
            { CacheKey = hash h
              Errors = []
              Status = cachedFileDone
              EmittedEvents = [] }

        // 50 files × 4 successive edits — a cold scan in miniature.
        for i in 1..50 do
            for h in [ "v1"; "v2"; "v3"; "v4" ] do
                itc.Set (ck "lint" $"/src/F%d{i}.fs") (hash h) (resultFor h)

        // NOT ONE directory scan across 200 writes.
        test <@ cache.DirectoryScanCount = afterConstruction @>

        // …and the prune still did its job: one surviving entry per key, the newest.
        test <@ System.IO.Directory.GetFiles(tmpDir, "*.json").Length = 50 @>
        test <@ (itc.TryGet (ck "lint" "/src/F7.fs") (hash "v4")).IsSome @>
        test <@ (itc.TryGet (ck "lint" "/src/F7.fs") (hash "v1")).IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache collects siblings left behind by a PREVIOUS process`` () =
    // The write path knows only the paths IT wrote, so "only the newest hash per key
    // survives" would end at the process boundary and a directory carried over from an
    // earlier daemon would keep its dead siblings forever. The constructor's one-time sweep
    // seeds the memo from disk, so the first write to a key collects what was left under it.
    withTempDir "ftc-prune-prior-process" (fun tmpDir ->
        // Entries a previous process left behind, for two different keys.
        let priorA1 = System.IO.Path.Combine(tmpDir, "lint---src-A.fs@aaaaaaaaaaaa.json")
        let priorA2 = System.IO.Path.Combine(tmpDir, "lint---src-A.fs@bbbbbbbbbbbb.json")
        let priorB = System.IO.Path.Combine(tmpDir, "lint---src-B.fs@cccccccccccc.json")

        for f in [ priorA1; priorA2; priorB ] do
            System.IO.File.WriteAllText(f, "{}")

        // A FRESH cache over that directory — a new process, as after a daemon restart.
        let cache = FileTaskCache(tmpDir) :> ITaskCache

        cache.Set
            (ck "lint" "/src/A.fs")
            (hash "v-new")
            { CacheKey = hash "v-new"
              Errors = []
              Status = cachedFileDone
              EmittedEvents = [] }

        // Both of A's inherited siblings are collected by A's first write…
        test <@ not (System.IO.File.Exists priorA1) @>
        test <@ not (System.IO.File.Exists priorA2) @>
        // …and B's is untouched: nobody wrote that key, and it is still ITS newest entry.
        test <@ System.IO.File.Exists priorB @>
        test <@ (cache.TryGet (ck "lint" "/src/A.fs") (hash "v-new")).IsSome @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache ignores a stray .json that is not one of its entries`` () =
    // The construction sweep works out which key each `*.json` belongs to from the `@{hash}`
    // suffix. A file WITHOUT that suffix belongs to no key: unreachable through `TryGet`, so
    // not ours to remember and — the part that matters — not ours to DELETE. Nothing here is
    // collected except as the superseded sibling of a key we wrote.
    withTempDir "ftc-stray" (fun tmpDir ->
        let stray = System.IO.Path.Combine(tmpDir, "notes.json")
        let leadingAt = System.IO.Path.Combine(tmpDir, "@nokey.json")
        System.IO.File.WriteAllText(stray, "{}")
        System.IO.File.WriteAllText(leadingAt, "{}")

        // Construction must survive them…
        let cache = FileTaskCache(tmpDir) :> ITaskCache

        // …and a write that prunes its own siblings must leave them alone.
        cache.Set
            (ck "lint" "/src/A.fs")
            (hash "v1")
            { CacheKey = hash "v1"
              Errors = []
              Status = cachedFileDone
              EmittedEvents = [] }

        cache.Set
            (ck "lint" "/src/A.fs")
            (hash "v2")
            { CacheKey = hash "v2"
              Errors = []
              Status = cachedFileDone
              EmittedEvents = [] }

        test <@ System.IO.File.Exists stray @>
        test <@ System.IO.File.Exists leadingAt @>
        test <@ (cache.TryGet (ck "lint" "/src/A.fs") (hash "v2")).IsSome @>
        // The key's own predecessor WAS collected: 2 strays + 1 live entry.
        test <@ System.IO.Directory.GetFiles(tmpDir, "*.json").Length = 3 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache persists and retrieves across instances`` () =
    withTempDir "ftc-persist" (fun tmpDir ->
        let cache1 = FileTaskCache(tmpDir)

        let result =
            { CacheKey = hash "abc"
              Errors = [ "/src/A.fs", [ errorEntry "warn" DiagnosticSeverity.Warning ] ]
              Status = cachedFileDone
              EmittedEvents = [] }

        (cache1 :> ITaskCache).Set (ck "lint" "/src/A.fs") (hash "abc") result

        let cache2 = FileTaskCache(tmpDir)
        let retrieved = (cache2 :> ITaskCache).TryGet (ck "lint" "/src/A.fs") (hash "abc")
        test <@ retrieved.IsSome @>
        test <@ retrieved.Value.Errors.Length = 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache clear removes all files`` () =
    withTempDir "ftc-clear" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)

        let result =
            { CacheKey = hash "abc"
              Errors = []
              Status = cachedFileDone
              EmittedEvents = [] }

        (cache :> ITaskCache).Set (ckPlugin "build") (hash "abc") result
        (cache :> ITaskCache).Clear()
        test <@ (cache :> ITaskCache).TryGet (ckPlugin "build") (hash "abc") |> Option.isNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips all CachedStatus variants`` () =
    withTempDir "ftc-status" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let statuses =
            [ CachedFileCompleted(TimeSpan.FromMilliseconds 250.0)
              CachedFileFailed("boom", TimeSpan.FromMilliseconds 125.0)
              CachedRunCompleted(RunVerdict.create "6 passed, 0 failed" (TimeSpan.FromSeconds 2.0))
              CachedRunCompleted(RunVerdict.verifiedNothing "0 test project(s) ran" (TimeSpan.FromSeconds 2.0))
              CachedRunFailed("kaput", RunVerdict.create "1 failed" (TimeSpan.FromSeconds 3.0)) ]

        for i, status in statuses |> List.indexed do
            let key = ck "plugin" $"%d{i}"

            let result =
                { CacheKey = hash "k"
                  Errors = []
                  Status = status
                  EmittedEvents = [] }

            c.Set key (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let c2 = cache2 :> ITaskCache

        for i, status in statuses |> List.indexed do
            test <@ (c2.TryGet (ck "plugin" $"%d{i}") (hash "k")).Value.Status = status @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a replayed verified-nothing verdict is still a verified-nothing verdict`` () =
    // The cache stores the VERDICT, and a replay rebuilds a `Completed` from it. If the
    // fact did not survive the round trip as a value, the replayed run would be recorded
    // `CompletedRun` and render `✓` — the zero-test `✓` defect, reopened by the cache.
    withTempDir "ftc-verified-nothing" (fun tmpDir ->
        let c = FileTaskCache(tmpDir) :> ITaskCache

        let put (id: string) (verdict: RunVerdict) =
            c.Set
                (ck "plugin" id)
                (hash "k")
                { CacheKey = hash "k"
                  Errors = []
                  Status = CachedRunCompleted verdict
                  EmittedEvents = [] }

        put "empty" (RunVerdict.verifiedNothing "no project was selected" (TimeSpan.FromSeconds 1.0))
        put "control" (RunVerdict.create "6 passed, 0 failed" (TimeSpan.FromSeconds 1.0))

        let c2 = FileTaskCache(tmpDir) :> ITaskCache

        let verdictOf id =
            match (c2.TryGet (ck "plugin" id) (hash "k")).Value.Status with
            | CachedRunCompleted v -> v
            | other -> failwithf "expected CachedRunCompleted, got %A" other

        let empty = verdictOf "empty"
        test <@ empty.NothingVerified = Some "no project was selected" @>
        test <@ RunOutcome.ofCompletedVerdict empty = VerifiedNothing "no project was selected" @>
        test <@ empty.Summary = "NOTHING VERIFIED: no project was selected" @>

        let control = verdictOf "control"
        test <@ control.NothingVerified = None @>
        test <@ RunOutcome.ofCompletedVerdict control = CompletedRun @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips cached events`` () =
    withTempDir "ftc-events" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedBuildCompleted BuildSucceeded
                  CachedBuildCompleted(BuildFailed [ "err1"; "err2" ])
                  CachedTestRunCompleted
                      { RunId = System.Guid.NewGuid()
                        TotalElapsed = System.TimeSpan.FromSeconds(3.5)
                        Outcome = Normal
                        Results =
                          Map.ofList
                              [ "proj1", TestsPassed("ok", false, TimeSpan.Zero)
                                "proj2", TestsFailed("fail", false, TimeSpan.Zero) ]
                        Verification = Ran RunScope.FullSuite } ] }

        c.Set (ck "build" "X.fs") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ck "build" "X.fs") (hash "k")
        test <@ r.IsSome @>
        test <@ r.Value.EmittedEvents.Length = 3 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips wasFiltered=true and a PARTIAL verification`` () =
    withTempDir "ftc-filtered" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let runId = System.Guid.NewGuid()

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = runId
                        TotalElapsed = System.TimeSpan.FromSeconds(1.0)
                        Outcome = Normal
                        Results =
                          Map.ofList
                              [ "p1", TestsPassed("ok", true, TimeSpan.Zero)
                                "p2", TestsFailed("bad", true, TimeSpan.Zero) ]
                        Verification = Ran RunScope.Partial } ] }

        c.Set (ck "test-prune" "X.fs") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ck "test-prune" "X.fs") (hash "k")
        test <@ r.IsSome @>

        let evt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunCompleted e -> Some e
                | _ -> None)

        test <@ evt.IsSome @>
        // A filtered project: the run RAN, but only partially.
        test <@ evt.Value.Verification = Ran RunScope.Partial @>
        let p1 = evt.Value.Results.["p1"]
        test <@ TestResult.wasFiltered p1 @>
        test <@ TestResult.verifiedGreen p1 @>)

/// Rewrite the `verification` token of every cached `testRunCompleted` in `dir`:
/// `None` removes the field, `Some token` replaces it.
let private rewriteVerification (dir: string) (token: string option) =
    for path in allFilesUnder "*.json" dir do
        let root = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText path)

        let rec visit (node: System.Text.Json.Nodes.JsonNode) =
            match node with
            | :? System.Text.Json.Nodes.JsonObject as obj ->
                if obj.ContainsKey "verification" then
                    match token with
                    | None -> obj.Remove "verification" |> ignore
                    | Some t -> obj["verification"] <- System.Text.Json.Nodes.JsonValue.Create t

                for KeyValue(_, child) in List.ofSeq obj do
                    if not (isNull child) then
                        visit child
            | :? System.Text.Json.Nodes.JsonArray as arr ->
                for child in List.ofSeq arr do
                    if not (isNull child) then
                        visit child
            | _ -> ()

        visit root
        System.IO.File.WriteAllText(path, root.ToJsonString())

/// A cached run whose verification this build cannot read is a MISS, never a default: no
/// verification is an honest reading of "unknown", so the run is redone.
[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("missing")>]
[<InlineData("garbled")>]
let ``FileTaskCache reads a missing or garbled verification token as a miss, never a default`` (damage: string) =
    withTempDir "ftc-verification-token" (fun tmpDir ->
        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = System.Guid.NewGuid()
                        TotalElapsed = System.TimeSpan.FromSeconds(1.0)
                        Outcome = Normal
                        Results = Map.ofList [ "p1", TestsPassed("ok", false, TimeSpan.Zero) ]
                        Verification = Ran RunScope.FullSuite } ] }

        (FileTaskCache(tmpDir) :> ITaskCache).Set (ck "test-prune" "X.fs") (hash "k") result

        // Control: the entry as written is a hit, so the miss below is the damage's doing.
        test
            <@
                (FileTaskCache(tmpDir) :> ITaskCache).TryGet (ck "test-prune" "X.fs") (hash "k")
                |> Option.isSome
            @>

        rewriteVerification tmpDir (if damage = "missing" then None else Some "ran-everything")

        match FileTaskCache(tmpDir).Lookup(ck "test-prune" "X.fs", hash "k") with
        | CacheMiss(CacheMissReason.UnreadableEntry reason) ->
            if damage = "garbled" then
                test <@ reason.Contains "uninterpretable verification token" @>
        | other -> Assert.Fail $"a %s{damage} verification token must be an unreadable entry, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips the TestsNoMatch case`` () =
    // The case must survive serialization AS ITSELF. Coming back as a plain
    // `TestsPassed`, a replayed entry would claim a project's tests passed when the filter
    // had matched none of them.
    withTempDir "ftc-nomatch" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = System.Guid.NewGuid()
                        TotalElapsed = System.TimeSpan.FromSeconds(1.0)
                        Outcome = Normal
                        Results =
                          Map.ofList
                              [ "p1", TestsNoMatch("Zero tests ran", TimeSpan.FromSeconds 2.0)
                                "p2", TestsPassed("ok", true, TimeSpan.Zero) ]
                        Verification = Ran RunScope.Partial } ] }

        c.Set (ck "test-prune" "X.fs") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ck "test-prune" "X.fs") (hash "k")
        test <@ r.IsSome @>

        let evt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunCompleted e -> Some e
                | _ -> None)

        test <@ evt.IsSome @>
        test <@ TestResult.isNoMatch evt.Value.Results.["p1"] @>
        test <@ not (TestResult.isNoMatch evt.Value.Results.["p2"]) @>
        // The wall-clock the runner really spent discovering is preserved.
        test <@ TestResult.elapsed evt.Value.Results.["p1"] = TimeSpan.FromSeconds 2.0 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache reads a LEGACY zero-match entry back as TestsNoMatch, not a pass`` () =
    // Entries already on disk encode a zero match as `"passed"` with a magic marker in the
    // output, so reading one back as a plain pass replays a run that executed no test as a
    // genuine green — the zero-match-as-pass bug resurrected from a warm cache.
    //
    // Writing `TestsPassed(marker + output)` through the CURRENT serializer reproduces the
    // legacy on-disk shape exactly: that value is what the old code constructed, and this
    // serializer still writes it as `"passed"`.
    withTempDir "ftc-legacy-nomatch" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let legacyZeroMatch =
            TestsPassed(TestResult.LegacyZeroMatchMarker + "Zero tests ran", true, TimeSpan.Zero)

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = System.Guid.NewGuid()
                        TotalElapsed = System.TimeSpan.FromSeconds(1.0)
                        Outcome = Normal
                        Results = Map.ofList [ "p1", legacyZeroMatch ]
                        Verification = Ran RunScope.Partial } ] }

        c.Set (ck "test-prune" "X.fs") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ck "test-prune" "X.fs") (hash "k")
        test <@ r.IsSome @>

        let evt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunCompleted e -> Some e
                | _ -> None)

        test <@ evt.IsSome @>
        let p1 = evt.Value.Results.["p1"]

        // Reconstructed as the case it always meant...
        test <@ TestResult.isNoMatch p1 @>
        // ...and the marker stripped, so surfaced output matches a fresh run's.
        test <@ TestResult.output p1 = "Zero tests ran" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips the TestsDeferred case (never-ran, non-green)`` () =
    // TestsDeferred must stay NON-passing on the way back, or a cached deferred result
    // replays as a silent false green.
    withTempDir "ftc-deferred" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = System.Guid.NewGuid()
                        TotalElapsed = System.TimeSpan.Zero
                        Outcome = Normal
                        Results = Map.ofList [ "p1", TestsDeferred "apphost not produced; tests did not run" ]
                        Verification = Ran RunScope.Partial } ] }

        c.Set (ck "test-prune" "X.fs") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ck "test-prune" "X.fs") (hash "k")
        test <@ r.IsSome @>

        let evt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunCompleted e -> Some e
                | _ -> None)

        test <@ evt.IsSome @>
        let p1 = evt.Value.Results.["p1"]
        test <@ TestResult.isDeferred p1 @>
        test <@ not (TestResult.verifiedGreen p1) @>
        test <@ (TestResult.output p1).Contains("apphost not produced") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips the TestsErrored case (aborted, non-green)`` () =
    // In practice an errored result is never written — it is non-passing, so the cacheKey
    // gate skips the write — but the serializer must still handle it exhaustively.
    withTempDir "ftc-errored" (fun tmpDir ->
        let aborts =
            [ HostAbort.RefusedArguments "wildcards may only be at the beginning"
              HostAbort.Ended("no parseable report", "the last line")
              HostAbort.Ended("no parseable report", "")
              HostAbort.NotUsable "no live process" ]

        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = System.Guid.NewGuid()
                        TotalElapsed = System.TimeSpan.Zero
                        Outcome = Normal
                        Results =
                          Map.ofList (
                              List.indexed aborts
                              |> List.map (fun (i, abort) -> $"p%d{i}", TestsErrored abort)
                          )
                        Verification = Ran RunScope.Partial } ] }

        c.Set (ck "test-prune" "X.fs") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ck "test-prune" "X.fs") (hash "k")
        test <@ r.IsSome @>

        let evt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunCompleted e -> Some e
                | _ -> None)

        test <@ evt.IsSome @>
        let readBack = evt.Value.Results |> Map.toList |> List.map snd
        test <@ readBack = List.map TestsErrored aborts @>
        test <@ readBack |> List.forall (TestResult.verifiedGreen >> not) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips error entries with detail`` () =
    withTempDir "ftc-detail" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let entry: ErrorEntry =
            { Message = "test msg"
              Severity = DiagnosticSeverity.Error
              Line = 42
              Column = 7
              Code = None
              Detail = Some "full detail" }

        let result =
            { CacheKey = hash "k"
              Errors = [ "/src/X.fs", [ entry ] ]
              Status = cachedFileDone
              EmittedEvents = [] }

        c.Set (ck "lint" "/src/X.fs") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ck "lint" "/src/X.fs") (hash "k")
        test <@ r.IsSome @>
        let e = r.Value.Errors.[0] |> snd |> List.head
        test <@ e.Message = "test msg" @>
        test <@ e.Severity = DiagnosticSeverity.Error @>
        test <@ e.Line = 42 @>
        test <@ e.Column = 7 @>
        test <@ e.Detail = Some "full detail" @>)

/// A replayed analyzer finding must still name its rule: `fshw findings` reports each
/// finding with its code, and a warm daemon answers mostly from replays.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips an error entry's rule code`` () =
    withTempDir "ftc-code" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)

        let entry: ErrorEntry =
            { Message = "Use List.isEmpty"
              Severity = DiagnosticSeverity.Error
              Line = 69
              Column = 4
              Code = Some "FL0065"
              Detail = None }

        let result =
            { CacheKey = hash "k"
              Errors = [ "/src/X.fs", [ entry ] ]
              Status = cachedFileDone
              EmittedEvents = [] }

        (cache :> ITaskCache).Set (ck "analyzers" "/src/X.fs") (hash "k") result

        let r =
            (FileTaskCache(tmpDir) :> ITaskCache).TryGet (ck "analyzers" "/src/X.fs") (hash "k")

        test <@ r.IsSome @>
        test <@ (r.Value.Errors.[0] |> snd |> List.head).Code = Some "FL0065" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache ClearPlugin removes only matching files`` () =
    withTempDir "ftc-clearplugin" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        c.Set (ck "build" "Foo.fs") (hash "h1") (makeResult "h1")
        c.Set (ck "lint" "Foo.fs") (hash "h2") (makeResult "h2")
        c.ClearPlugin "build"
        test <@ c.TryGet (ck "build" "Foo.fs") (hash "h1") |> Option.isNone @>
        test <@ c.TryGet (ck "lint" "Foo.fs") (hash "h2") |> Option.isSome @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache ClearFile removes entries matching the file`` () =
    withTempDir "ftc-clearfile" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        c.Set (ck "build" "Foo.fs") (hash "h1") (makeResult "h1")
        c.Set (ck "lint" "Foo.fs") (hash "h2") (makeResult "h2")
        c.Set (ck "build" "Bar.fs") (hash "h3") (makeResult "h3")
        c.ClearFile "Foo.fs"
        test <@ c.TryGet (ck "build" "Foo.fs") (hash "h1") |> Option.isNone @>
        test <@ c.TryGet (ck "lint" "Foo.fs") (hash "h2") |> Option.isNone @>
        test <@ c.TryGet (ck "build" "Bar.fs") (hash "h3") |> Option.isSome @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache ClearPluginFile removes specific entry`` () =
    withTempDir "ftc-clearpf" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        c.Set (ck "build" "Foo.fs") (hash "h1") (makeResult "h1")
        c.Set (ck "build" "Bar.fs") (hash "h2") (makeResult "h2")
        c.ClearPluginFile "build" "Foo.fs"
        test <@ c.TryGet (ck "build" "Foo.fs") (hash "h1") |> Option.isNone @>
        test <@ c.TryGet (ck "build" "Bar.fs") (hash "h2") |> Option.isSome @>)

// --- atomic write tests ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache.Set leaves no .tmp files behind`` () =
    withTempDir "ftc-atomic-clean" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        (cache :> ITaskCache).Set (ck "build" "Foo.fs") (hash "h1") (makeResult "h1")
        let tmps = System.IO.Directory.EnumerateFiles(tmpDir, "*.tmp") |> Seq.toList
        test <@ List.isEmpty tmps @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache constructor sweeps orphan .tmp files`` () =
    withTempDir "ftc-atomic-sweep" (fun tmpDir ->
        // A prior crash mid-write leaves an orphan .tmp behind.
        let orphan = System.IO.Path.Combine(tmpDir, "build--Foo.fs@deadbeef.json.tmp")
        System.IO.File.WriteAllText(orphan, "{ partial JSON")
        let _cache = FileTaskCache(tmpDir)
        test <@ not (System.IO.File.Exists orphan) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache.Stats reports entry count and total bytes`` () =
    withTempDir "ftc-stats" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        c.Set (ck "build" "Foo.fs") (hash "h1") (makeResult "h1")
        c.Set (ck "lint" "Bar.fs") (hash "h2") (makeResult "h2")

        let entryCount = cache.Stats.EntryCount
        let sizeBytes = cache.Stats.SizeBytes
        test <@ entryCount = 2 @>
        test <@ sizeBytes > 0L @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache.Stats on empty dir reports zero`` () =
    withTempDir "ftc-stats-empty" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let entryCount = cache.Stats.EntryCount
        let sizeBytes = cache.Stats.SizeBytes
        test <@ entryCount = 0 @>
        test <@ sizeBytes = 0L @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache.ParseFailureCount increments on malformed cache file`` () =
    withTempDir "ftc-parse-counter" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let key = ck "lint" "X.fs"
        let cacheKey = hash "k1"
        (cache :> ITaskCache).Set key cacheKey (makeResult "k1")
        let path = System.IO.Directory.EnumerateFiles(tmpDir, "*.json") |> Seq.head
        System.IO.File.WriteAllText(path, "{ not valid json")
        let before = cache.ParseFailureCount
        let result = (cache :> ITaskCache).TryGet key cacheKey
        test <@ result = None @>
        test <@ cache.ParseFailureCount = before + 1 @>)

// --- Coverage-floor tests for FileTaskCache JSON variants -----------
// These exercise the serialise/deserialise paths for the rarer EmittedEvents shapes
// (TestsTimedOut, CachedTestProgress, CachedCommandCompleted, Aborted outcome,
// CompositeKey-without-file), which FileTaskCache.fs's coverage ratchet needs.

// The next two tests separate fields that were once both "tolerate null, default to the
// safe-looking value". They are not the same kind of field: an unknown DURATION is genuinely
// unknown and reports as Zero, harming nothing, while an unknown SCOPE is a gating input
// whose old default made a filtered run look like a full one. Tolerate absent evidence,
// never invent it.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache rejects an explicit null wasFiltered rather than defaulting it to unfiltered`` () =
    // The old behaviour was not a lenient default but a REVERSAL: the entry is WRITTEN with
    // `wasFiltered = true` and read back `false`, and `TestResult.ranFullSuite` reads exactly
    // this flag — so the replayed run claimed to be the whole suite.
    withTempDir "ftc-null-wasfiltered" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        let key = ck "test-prune" "X.fs"
        let cacheKey = hash "k"

        let result =
            { CacheKey = cacheKey
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = System.Guid.NewGuid()
                        TotalElapsed = System.TimeSpan.Zero
                        Outcome = Normal
                        Results = Map.ofList [ "p1", TestsPassed("ok", true, TimeSpan.FromSeconds 2.0) ]
                        Verification = Ran RunScope.Partial } ] }

        c.Set key cacheKey result

        // POSITIVE CONTROL: untouched, the entry round-trips.
        test <@ (c.TryGet key cacheKey).IsSome @>

        let path = System.IO.Directory.EnumerateFiles(tmpDir, "*.json") |> Seq.head
        let raw = System.IO.File.ReadAllText(path)

        let patched =
            raw
                .Replace("\"wasFiltered\":true", "\"wasFiltered\":null")
                .Replace("\"wasFiltered\": true", "\"wasFiltered\": null")

        System.IO.File.WriteAllText(path, patched)

        let before = cache.ParseFailureCount
        test <@ c.TryGet key cacheKey = None @>
        test <@ cache.ParseFailureCount = before + 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache tolerates explicit null elapsedSeconds (old cache back-compat)`` () =
    // A duration is not a claim about what ran, so an entry that never recorded one still
    // has everything a replay needs.
    withTempDir "ftc-null-fields" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        let key = ck "test-prune" "X.fs"
        let cacheKey = hash "k"

        let result =
            { CacheKey = cacheKey
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = System.Guid.NewGuid()
                        TotalElapsed = System.TimeSpan.Zero
                        Outcome = Normal
                        Results = Map.ofList [ "p1", TestsPassed("ok", true, TimeSpan.FromSeconds 2.0) ]
                        Verification = Ran RunScope.Partial } ] }

        c.Set key cacheKey result

        // The "old/partial cache" shape: an explicit null elapsedSeconds. `wasFiltered` is
        // left intact — it is required, and the test above covers it.
        let path = System.IO.Directory.EnumerateFiles(tmpDir, "*.json") |> Seq.head
        let raw = System.IO.File.ReadAllText(path)

        let patched =
            raw
                .Replace("\"elapsedSeconds\":2", "\"elapsedSeconds\":null")
                .Replace("\"elapsedSeconds\": 2", "\"elapsedSeconds\": null")

        System.IO.File.WriteAllText(path, patched)

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet key cacheKey
        test <@ r.IsSome @>

        let evt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunCompleted e -> Some e
                | _ -> None)

        test <@ evt.IsSome @>
        let p1 = evt.Value.Results.["p1"]
        // Null duration → Zero. The scope the entry recorded is untouched.
        test <@ TestResult.elapsed p1 = TimeSpan.Zero @>
        test <@ TestResult.wasFiltered p1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips TestsTimedOut variant`` () =
    withTempDir "ftc-timed-out" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let runId = System.Guid.NewGuid()

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = runId
                        TotalElapsed = TimeSpan.FromSeconds(7.5)
                        Outcome = Aborted "user-cancel"
                        Results =
                          Map.ofList
                              [ "p1",
                                TestsTimedOut("output", TimeSpan.FromSeconds(30.0), false, TimeSpan.FromSeconds(30.0)) ]
                        Verification = Ran RunScope.Partial } ] }

        c.Set (ck "test-prune" "X.fs") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ck "test-prune" "X.fs") (hash "k")
        test <@ r.IsSome @>

        let evt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunCompleted e -> Some e
                | _ -> None)

        test <@ evt.IsSome @>

        match evt.Value.Outcome with
        | Aborted reason -> test <@ reason = "user-cancel" @>
        | _ -> failwith "expected Aborted outcome"

        match evt.Value.Results.["p1"] with
        | TestsTimedOut(_, after, _, elapsed) ->
            test <@ after = TimeSpan.FromSeconds(30.0) @>
            test <@ elapsed = TimeSpan.FromSeconds(30.0) @>
        | _ -> failwith "expected TestsTimedOut")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache roundtrips CachedTestProgress and CachedCommandCompleted`` () =
    withTempDir "ftc-progress-cmd" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache

        let runId = System.Guid.NewGuid()
        let startedAt = fixedTime

        let progress: TestProgress =
            { RunId = runId
              NewResults =
                Map.ofList
                    [ "proj-a", TestsPassed("ok", false, TimeSpan.FromSeconds 1.0)
                      "proj-b", TestsFailed("nope", true, TimeSpan.FromSeconds 0.5) ] }

        let started: TestRunStarted =
            { RunId = runId
              StartedAt = startedAt
              Origin = TestRunOrigin.Launched }

        let cmdOk: CommandCompletedResult =
            { Name = "echo"
              Outcome = CommandSucceeded "hi" }

        let cmdBad: CommandCompletedResult =
            { Name = "false"
              Outcome = CommandFailed "boom" }

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunStarted started
                  CachedTestProgress progress
                  CachedCommandCompleted cmdOk
                  CachedCommandCompleted cmdBad ] }

        // A CompositeKey *without* a file, to cover that branch of compositeKeyToString.
        c.Set (ckPlugin "filecmd") (hash "k") result

        let cache2 = FileTaskCache(tmpDir)
        let r = (cache2 :> ITaskCache).TryGet (ckPlugin "filecmd") (hash "k")
        test <@ r.IsSome @>
        test <@ r.Value.EmittedEvents.Length = 4 @>

        let progressEvt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestProgress p -> Some p
                | _ -> None)

        test <@ progressEvt.IsSome @>
        test <@ progressEvt.Value.RunId = runId @>
        test <@ progressEvt.Value.NewResults.Count = 2 @>

        let startedEvt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunStarted s -> Some s
                | _ -> None)

        test <@ startedEvt.IsSome @>
        test <@ startedEvt.Value.RunId = runId @>

        let cmds =
            r.Value.EmittedEvents
            |> List.choose (function
                | CachedCommandCompleted c -> Some c
                | _ -> None)

        test <@ cmds.Length = 2 @>

        let cmdOutcomes = cmds |> List.map (fun c -> c.Outcome)

        test
            <@
                cmdOutcomes
                |> List.exists (function
                    | CommandSucceeded "hi" -> true
                    | _ -> false)
            @>

        test
            <@
                cmdOutcomes
                |> List.exists (function
                    | CommandFailed "boom" -> true
                    | _ -> false)
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache TryGet on missing file returns None`` () =
    withTempDir "ftc-miss" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        let result = c.TryGet (ck "build" "Nonexistent.fs") (hash "k")
        test <@ result = None @>)

// ---------------------------------------------------------------------------
// A cache replay must NEVER claim the plugin is at rest while an exclusive run
// is in flight ("a verdict nobody earned").
// ---------------------------------------------------------------------------
//
// On a warm scan EVERY FileChecked is a cache hit, and each hit re-reported its cached
// `Completed` — stomping the `Running` the in-flight test run had just set. `allPluginsAtRest`
// then saw no plugin Running and `WaitForComplete` resolved WHILE the tests were still
// executing, so `check` exited 0 on a run that had not finished.
//
// The replay is proven to have actually HAPPENED, via the errors it replays, so this cannot
// pass by accident on a replay that never ran.
//
// RED-BEFORE-GREEN: drop the `anyRunSlotBusy ()` guard in PluginFramework's replay path and
// the status is Completed while the run is still in flight.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache replay does not stomp a Running status while an exclusive run is in flight`` () =
    let cache = InMemoryTaskCache()

    // B's cached entry: terminal, carrying an error so the replay is observable.
    // Keyed exactly as the framework looks it up — a repo-relative identity under the
    // host's root — or the "hit" below is a miss and the replay never runs.
    cache.Set(
        { Plugin = "test-plugin"
          File = Some(compositeFileKey "/tmp/test" "/src/B.fs") },
        hash "k-B",
        { CacheKey = hash "k-B"
          Errors =
            [ "/src/B.fs",
              [ { Message = "replayed"
                  Severity = DiagnosticSeverity.Warning
                  Line = 1
                  Column = 0
                  Code = None
                  Detail = None } ] ]
          Status = cachedFileDone
          EmittedEvents = [] }
    )

    // Held for the duration of the "test run", so the exclusive slot is busy on
    // our schedule rather than on a timer.
    use runGate = new SemaphoreSlim(0, 1)
    let host = PluginHost(nullChecker, "/tmp/test", taskCache = (cache :> ITaskCache))
    // The fixture results are stamped with the fixture model; a host publishing no model
    // treats them as stale and never serves them from the cache.
    host.WorkStore.PublishProjectModel fixtureModel

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "test-plugin"
          Init = ()
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChecked _ ->
                        // A long "test run", exactly as TestPrune does: the framework
                        // reports Running at the claim.
                        let claim =
                            ctx.RunExclusive
                                "tests"
                                (async {
                                    do! runGate.WaitAsync() |> Async.AwaitTask
                                    return ()
                                })

                        test <@ claim = Claimed @>
                    | Custom() ->
                        // The run finished and reports its own real verdict.
                        ctx.ReportStatus(completedAt DateTime.UtcNow)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChecked ]
          PrepareCommit = None
          // A is a cache MISS (drives the run); B is a HIT (drives the replay).
          CacheKey =
            Some(fun _ event ->
                match event with
                | FileChecked r when (AbsFilePath.value r.File).EndsWith("B.fs") -> Some(hash "k-B")
                | _ -> None)
          Teardown = None }

    host.RegisterHandler(handler)

    // 1. A: cache miss → Update runs → Running, with an exclusive run stuck on the gate.
    host.EmitFileChecked(dummyFileCheckResult "/src/A.fs")

    waitUntil
        (fun () ->
            match host.GetStatus("test-plugin") with
            | Some(Running _) -> true
            | _ -> false)
        12000

    // 2. B: cache HIT → the replay path runs. Waiting for the replayed ERROR proves the
    //    replay really happened rather than merely being slow.
    host.EmitFileChecked(dummyFileCheckResult "/src/B.fs")
    waitUntil (fun () -> host.HasFailingReasons(warningsAreFailures = true)) 12000

    // 3. The run is still in flight — nobody has earned a verdict — so the cached terminal
    //    status must not have been reported over it.
    test
        <@
            match host.GetStatus("test-plugin") with
            | Some(Running _) -> true
            | _ -> false
        @>

    // 4. Let the run finish; the REAL verdict lands.
    runGate.Release() |> ignore
    waitForTerminalStatus host "test-plugin" 12000

    // NOT the cached `fixedTime` — the verdict came from the run, not the replay.
    test <@ host.GetStatus("test-plugin") <> Some(completedAt fixedTime) @>

    test
        <@
            match host.GetStatus("test-plugin") with
            | Some(Completed _) -> true
            | _ -> false
        @>

// --- RunVerdict on the wire --------------------------------
// A Completed status now CARRIES its verdict. Two consequences pinned here:
// an on-disk entry from before the verdict existed has no evidence to replay,
// so it must be a cache MISS; and a replayed verdict must identify itself as
// served from cache rather than passing as a fresh run.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache rejects a pre-verdict completed entry as a cache miss`` () =
    withTempDir "ftc-preverdict" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        let key = ck "test-prune" "X.fs"
        let cacheKey = hash "k"
        c.Set key cacheKey (makeResult "k")

        // Strip the status's required evidence fields (summary is already absent on a
        // per-file entry): a terminal with no evidence must read as a MISS.
        let path = System.IO.Directory.EnumerateFiles(tmpDir, "*.json") |> Seq.head

        let root =
            System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(path)).AsObject()

        let status = root.["status"].AsObject()
        status.Remove("summary") |> ignore
        status.Remove("elapsedMs") |> ignore
        System.IO.File.WriteAllText(path, root.ToJsonString())

        let before = cache.ParseFailureCount
        let result = c.TryGet key cacheKey
        test <@ result = None @>
        test <@ cache.ParseFailureCount = before + 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache replay of a whole-run entry reports the original verdict marked as cached`` () =
    // A `File = None` entry is keyed on the run's FULL input, so its stored verdict is a
    // pure function of the key and replays VERBATIM plus the cached marker — never laundered
    // into a ledger-derived summary that would lose run evidence like pass counts.
    let cache = InMemoryTaskCache()

    cache.Set(
        ckPlugin "verdict-plugin",
        hash "k-V",
        { CacheKey = hash "k-V"
          Errors = []
          Status = CachedRunCompleted(RunVerdict.create "6 passed, 0 failed in 6 projects" (TimeSpan.FromSeconds 12.5))
          EmittedEvents = [] }
    )

    let host = PluginHost(nullChecker, "/tmp/test", taskCache = (cache :> ITaskCache))

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "verdict-plugin"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(hash "k-V"))
          Teardown = None }

    host.RegisterHandler(handler)
    host.EmitBuildCompleted(BuildSucceeded)

    waitUntil
        (fun () ->
            match host.GetStatus("verdict-plugin") with
            | Some(Completed _) -> true
            | _ -> false)
        12000

    match host.GetStatus("verdict-plugin") with
    | Some(Completed(_, v)) ->
        // The ORIGINAL run's summary and true duration, and a rendering that cannot pass the
        // replay off as a fresh run.
        test <@ v.Summary = "6 passed, 0 failed in 6 projects (cached)" @>
        test <@ v.Elapsed = TimeSpan.FromSeconds 12.5 @>
    | other -> failwith $"expected Completed with verdict, got %A{other}"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cache replay does not stack the cached marker on an already-marked verdict`` () =
    // A verdict whose summary already carries " (cached)" replays unchanged, never
    // "(cached) (cached)".
    let cache = InMemoryTaskCache()

    cache.Set(
        ckPlugin "marked-plugin",
        hash "k-M",
        { CacheKey = hash "k-M"
          Errors = []
          Status = CachedRunCompleted(RunVerdict.create "ok (cached)" (TimeSpan.FromSeconds 1.0))
          EmittedEvents = [] }
    )

    let host = PluginHost(nullChecker, "/tmp/test", taskCache = (cache :> ITaskCache))

    let handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "marked-plugin"
          Init = ()
          Update = fun _ctx state _event -> async { return state }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
          PrepareCommit = None
          CacheKey = Some(fun _ _ -> Some(hash "k-M"))
          Teardown = None }

    host.RegisterHandler(handler)
    host.EmitBuildCompleted(BuildSucceeded)

    waitUntil
        (fun () ->
            match host.GetStatus("marked-plugin") with
            | Some(Completed _) -> true
            | _ -> false)
        12000

    match host.GetStatus("marked-plugin") with
    | Some(Completed(_, v)) -> test <@ v.Summary = "ok (cached)" @>
    | other -> failwith $"expected Completed, got %A{other}"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache reads an old-format entry as a miss, counted as a parse failure`` () =
    // Format-1 entries (no "format" field) stored a status summary a
    // per-file key cannot back. They must deterministically read as a MISS — invalidating
    // the whole pre-fix cache — never half-parse into a result carrying the stale claim.
    withTempDir "ftc-old-format" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        let key = ck "analyzers" "/src/X.fs"
        let cacheKey = hash "k1"
        c.Set key cacheKey (makeResult "k1")

        // Rewrite the entry as format 1 wrote it: no "format" field, and the
        // old PluginStatus shape carrying the whole-session summary snapshot.
        let path = System.IO.Directory.EnumerateFiles(tmpDir, "*.json") |> Seq.head

        let root =
            System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(path)).AsObject()

        root.Remove("format") |> ignore
        let status = System.Text.Json.Nodes.JsonObject()
        status["type"] <- "completed"
        status["at"] <- fixedTime.ToString("o")
        status["summary"] <- "analyzed 1044 files, 5 findings (5 errors, 0 warnings)"
        status["elapsedMs"] <- 11.0
        root["status"] <- status
        System.IO.File.WriteAllText(path, root.ToJsonString())

        let before = cache.ParseFailureCount
        let result = c.TryGet key cacheKey
        test <@ result = None @>
        test <@ cache.ParseFailureCount = before + 1 @>)

// --- Absent scope fields are a DEFECT, not a default ------------------------
// Same class as the two rejections above (format-1 entries, pre-verdict terminals): an
// ABSENT field is not a field holding the convenient value. These two pin the scope fields —
// the ones deciding whether a replayed run counts as "the whole suite ran".

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache rejects a testRunCompleted entry with no verification, rather than replaying it as a full suite``
    ()
    =
    // The verification is a gating input: `gateVerdict` gates a floor shortfall on
    // `Ran FullSuite` and downgrades it on `Ran Partial`, and FileCommandPlugin turns it
    // into FSHW_RAN_FULL_SUITE for user hooks.
    //
    // It is a TOKEN and not a bool because with a bool, `true` over-gated,
    // `false` silently switched coverage gating OFF, and there was no third value meaning
    // "this entry cannot say". Absent, it reads as a MISS and the work is redone.
    withTempDir "ftc-no-verification" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        let key = ck "test-prune" "X.fs"
        let cacheKey = hash "k"

        let result =
            { CacheKey = cacheKey
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = Guid.NewGuid()
                        TotalElapsed = TimeSpan.FromSeconds 1.0
                        Outcome = Normal
                        Results = Map.ofList [ "p1", TestsPassed("ok", true, TimeSpan.Zero) ]
                        Verification = Ran RunScope.Partial } ] }

        c.Set key cacheKey result

        // POSITIVE CONTROL: untouched, this entry round-trips. Without it, a `None` below
        // would prove only that the rewrite broke something.
        test <@ (c.TryGet key cacheKey).IsSome @>

        // The only difference a writer that never recorded it would leave: a current-format
        // entry with that one field absent.
        let path = System.IO.Directory.EnumerateFiles(tmpDir, "*.json") |> Seq.head

        let root =
            System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(path)).AsObject()

        let evt = root.["emittedEvents"].AsArray().[0].AsObject()
        evt.Remove("verification") |> ignore
        System.IO.File.WriteAllText(path, root.ToJsonString())

        // This used to return Some, with the scope silently flipped to the gating value on
        // an entry that had recorded the opposite.
        let before = cache.ParseFailureCount
        test <@ c.TryGet key cacheKey = None @>
        test <@ cache.ParseFailureCount = before + 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache rejects a passed test result with no wasFiltered, rather than replaying it as unfiltered`` () =
    // The same lie through the other door: FileCommandPlugin does not read the event's
    // `RanFullSuite` on the progress path, it DERIVES the scope from the accumulated results
    // and exports that. So a replayed progress result whose `wasFiltered` is absent and
    // defaults to `false` launders a filtered run into a full suite, with `ranFullSuite`
    // never involved.
    withTempDir "ftc-no-wasfiltered" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        let key = ck "test-prune" "Y.fs"
        let cacheKey = hash "k"

        let result =
            { CacheKey = cacheKey
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestProgress
                      { RunId = Guid.NewGuid()
                        NewResults = Map.ofList [ "p1", TestsPassed("ok", true, TimeSpan.Zero) ] } ] }

        c.Set key cacheKey result

        // POSITIVE CONTROL, as above.
        test <@ (c.TryGet key cacheKey).IsSome @>

        let path = System.IO.Directory.EnumerateFiles(tmpDir, "*.json") |> Seq.head

        let root =
            System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(path)).AsObject()

        let res =
            root.["emittedEvents"].AsArray().[0].AsObject().["newResults"].AsArray().[0].AsObject()

        res.Remove("wasFiltered") |> ignore
        System.IO.File.WriteAllText(path, root.ToJsonString())

        let before = cache.ParseFailureCount
        test <@ c.TryGet key cacheKey = None @>
        test <@ cache.ParseFailureCount = before + 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache still reads result shapes that never carry wasFiltered`` () =
    // The guard above must key off the shapes whose WRITER emits the flag. `TestsNoMatch` /
    // `TestsDeferred` / `TestsErrored` hold no `wasFiltered` in the DU, so its absence there
    // is not a missing answer — requiring it everywhere would reject live entries.
    withTempDir "ftc-flagless-shapes" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir)
        let c = cache :> ITaskCache
        let key = ck "test-prune" "Z.fs"
        let cacheKey = hash "k"

        let result =
            { CacheKey = cacheKey
              Errors = []
              Status = cachedFileDone
              EmittedEvents =
                [ CachedTestRunCompleted
                      { RunId = Guid.NewGuid()
                        TotalElapsed = TimeSpan.FromSeconds 1.0
                        Outcome = Normal
                        Results =
                          Map.ofList
                              [ "p1", TestsNoMatch("no match", TimeSpan.FromSeconds 2.0)
                                "p2", TestsDeferred "apphost not produced"
                                "p3", TestsErrored(HostAbort.NotUsable "runner blew up") ]
                        // None of these executed a test. Under the old bool the fixture
                        // could carry any scope alongside results that contradicted it.
                        Verification = NothingExecuted } ] }

        c.Set key cacheKey result

        let r = c.TryGet key cacheKey
        test <@ r.IsSome @>

        let evt =
            r.Value.EmittedEvents
            |> List.tryPick (function
                | CachedTestRunCompleted e -> Some e
                | _ -> None)

        test <@ evt.IsSome @>
        test <@ TestResult.isNoMatch evt.Value.Results.["p1"] @>
        // A run in which nothing executed — which the bool could not express at all: it had
        // to be reported as either a full suite or a filtered run, neither of which happened.
        test <@ evt.Value.Verification = NothingExecuted @>)

// A workspace-local store (no repo root) holds the plugins whose findings are keyed by
// a plugin identity rather than a file: the build reports under `<build>`, a file
// command under `<name>`. Their entries must read back, or the plugin never replays and
// every warm check pays for the work again.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FileTaskCache without a repo root replays findings keyed by a plugin identity`` () =
    withTempDir "ftc-identity-keys" (fun tmpDir ->
        let cache = FileTaskCache(tmpDir) :> ITaskCache
        let key = ckPlugin "build"
        let cacheKey = hash "k"
        let absolute = IO.Path.Combine(tmpDir, "src", "A.fs")

        let result =
            { CacheKey = cacheKey
              Errors =
                [ "<build>", []
                  "<changelog-gate>", [ ErrorEntry.error "bad bullet" ]
                  absolute, [ ErrorEntry.error "type error" ] ]
              Status = cachedFileDone
              EmittedEvents = [] }

        cache.Set key cacheKey result

        match cache.Lookup key cacheKey with
        | CacheHit replayed -> test <@ replayed.Errors = result.Errors @>
        | CacheMiss reason -> failwith $"expected a hit, got a miss: %s{CacheMissReason.describe reason}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cached run start reads back as the same UTC instant`` () =
    // `DateTime.Parse` turns an "...Z" stamp into LOCAL time. DateTime comparison ignores
    // Kind, so a coverage check compared a UTC file time with a local clock reading and,
    // east of Greenwich, every report read as older than its run (AUTOMATION-1530).
    withTempDir "cached-start-utc" (fun tmpDir ->
        let startedAt = DateTime(2026, 11, 9, 14, 33, 55, DateTimeKind.Utc)

        let started: TestRunStarted =
            { RunId = Guid.NewGuid()
              StartedAt = startedAt
              Origin = TestRunOrigin.Launched }

        let result =
            { CacheKey = hash "k"
              Errors = []
              Status = cachedFileDone
              EmittedEvents = [ CachedTestRunStarted started ] }

        (FileTaskCache(tmpDir) :> ITaskCache).Set (ckPlugin "start") (hash "k") result

        let back =
            (FileTaskCache(tmpDir) :> ITaskCache).TryGet (ckPlugin "start") (hash "k")

        match back |> Option.map _.EmittedEvents with
        | Some [ CachedTestRunStarted read ] ->
            test <@ read.StartedAt.Kind = DateTimeKind.Utc @>
            test <@ read.StartedAt = startedAt @>
        | other -> failwith $"expected the cached start, got %A{other}")

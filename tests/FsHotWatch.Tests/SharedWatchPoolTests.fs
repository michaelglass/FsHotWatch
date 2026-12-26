/// The repository host's watch pool: every worktree session watches its own root on its
/// own native stream, with that root's tooling directories and nested checkouts excluded
/// in the kernel. The pool must deliver each event to exactly the session that owns it,
/// apply that session's own watch rules, and run the delivery under that session's
/// ExecutionContext — never the stream thread's, never a sibling's.
module FsHotWatch.Tests.SharedWatchPoolTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.Watcher
open FsHotWatch.SharedWatchPool
open FsHotWatch.RepositoryIdentity
open FsHotWatch.Tests.FakeClock
open FsHotWatch.Tests.FileEventControl
open FsHotWatch.Tests.TestHelpers

/// A native stream the test drives by hand.
type private FakeStream =
    { Dirs: string list
      Exclusions: string list
      OnFile: string -> unit
      OnCoalesced: string -> unit
      FlowSuppressedAtCreation: bool
      mutable Disposed: bool }

    interface IDisposable with
        member this.Dispose() = this.Disposed <- true

type private FakeNative() =
    let streams = ResizeArray<FakeStream>()

    member _.Streams = List.ofSeq streams

    member _.Factory: NativeFactory =
        fun dirs exclusions onFile onCoalesced _latency ->
            let s =
                { Dirs = dirs
                  Exclusions = exclusions
                  OnFile = onFile
                  OnCoalesced = onCoalesced
                  FlowSuppressedAtCreation = ExecutionContext.IsFlowSuppressed()
                  Disposed = false }

            streams.Add s
            s :> IDisposable

    member this.Live = this.Streams |> List.filter (fun s -> not s.Disposed)

    /// The live stream over `root`.
    member this.Over(root: string) =
        this.Live |> List.find (fun s -> s.Dirs = [ root ])

let private noFallback: FallbackFactory =
    fun _ _ _ _ -> failwith "the native stream was expected to start"

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)
    path

/// Records what one session was told, in order.
type private Recorder() =
    let seen = ConcurrentQueue<FileChangeKind>()
    member _.OnChange(change: FileChangeKind) = seen.Enqueue change
    member _.Seen = List.ofSeq seen

let private subscribe (pool: WatchPool) anchor root patterns (recorder: Recorder) =
    pool.Subscribe(anchor, root, patterns, 0.25, recorder.OnChange)

/// Two worktrees under one anchor: the primary at `<dir>/r` and `<dir>/r/.workspaces/b`.
let private withTwoSessions body =
    withTempDir "pool" (fun dir ->
        let anchor = Path.Combine(dir, "r")
        let b = Path.Combine(anchor, ".workspaces", "b")
        Directory.CreateDirectory(Path.Combine(b, ".jj")) |> ignore
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let recA = Recorder()
        let recB = Recorder()
        use _a = subscribe pool anchor anchor [] recA
        use _b = subscribe pool anchor b [] recB
        body native pool anchor b recA recB)

/// The prefixes a standalone daemon's stream over `root` drops in the kernel.
let private ownExclusions (root: string) =
    [ ".jj"
      ".git"
      ".fshw"
      "node_modules"
      ".devenv"
      ".direnv"
      ".idea"
      ".workspaces" ]
    |> List.map (fun d -> Path.Combine(root, d))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``each session watches its own root with its own tooling dirs and nested checkouts excluded`` () =
    withTwoSessions (fun native pool anchor b _ _ ->
        // A nested session's node_modules, .fshw and .jj are dropped by the kernel on
        // its own stream; no shared stream over the anchor carries them.
        let expected = [ [ anchor ], ownExclusions anchor; [ b ], ownExclusions b ]
        test <@ native.Streams |> List.map (fun s -> s.Dirs, s.Exclusions) = expected @>

        test <@ pool.Stats.NativeStreams = 2 @>
        test <@ pool.Stats.Subscribers = 2 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an event in B's source tree reaches B and only B`` () =
    withTwoSessions (fun native _ _ b recA recB ->
        let file = write (Path.Combine(b, "src", "Lib", "A.fs")) "module A"
        (native.Over b).OnFile file
        test <@ recB.Seen = [ SourceChanged [ file ] ] @>
        test <@ recA.Seen.IsEmpty @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an event in the primary's source tree reaches the primary only`` () =
    withTwoSessions (fun native _ anchor _ recA recB ->
        let file = write (Path.Combine(anchor, "tests", "T", "T.fs")) "module T"
        (native.Over anchor).OnFile file
        test <@ recA.Seen = [ SourceChanged [ file ] ] @>
        test <@ recB.Seen.IsEmpty @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an event inside an unattached nested worktree reaches no session and is counted as unowned`` () =
    withTwoSessions (fun native pool anchor _ recA recB ->
        let other = Path.Combine(anchor, ".workspaces", "x")
        Directory.CreateDirectory(Path.Combine(other, ".jj")) |> ignore
        let file = write (Path.Combine(other, "src", "A.fs")) "module A"
        (native.Over anchor).OnFile file
        test <@ recA.Seen.IsEmpty && recB.Seen.IsEmpty @>
        test <@ pool.Stats.EventsUnowned = 1L @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an event another attached session owns is left to that session's own stream`` () =
    withTempDir "pool-nested" (fun dir ->
        let anchor = Path.Combine(dir, "r")
        // Nested outside `.workspaces`, so the primary's stream does not exclude it.
        let b = Path.Combine(anchor, "checkouts", "b")
        Directory.CreateDirectory(Path.Combine(b, ".jj")) |> ignore
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let recA = Recorder()
        let recB = Recorder()
        use _a = subscribe pool anchor anchor [] recA
        use _b = subscribe pool anchor b [] recB
        let file = write (Path.Combine(b, "src", "B.fs")) "module B"
        (native.Over anchor).OnFile file
        test <@ recA.Seen.IsEmpty && recB.Seen.IsEmpty @>
        test <@ pool.Stats.EventsOwnedElsewhere = 1L && pool.Stats.EventsDelivered = 0L @>
        (native.Over b).OnFile file
        test <@ recB.Seen = [ SourceChanged [ file ] ] @>
        test <@ recA.Seen.IsEmpty @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a nested worktree created after the probe cached its directory is learned from its metadata event`` () =
    withTempDir "pool-learn" (fun anchor ->
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let recA = Recorder()
        // A FileCommand pattern is matched anywhere under the root, so before the pool
        // knows `.workspaces/y` is a worktree the primary legitimately owns its match.
        use _a = subscribe pool anchor anchor [ FilePattern.parse "*.ratchet.json" ] recA
        let other = Path.Combine(anchor, ".workspaces", "y")
        let early = write (Path.Combine(other, "early.ratchet.json")) "{}"
        native.Streams.Head.OnFile early
        // `jj workspace add` writes metadata; its event teaches the pool.
        let meta = write (Path.Combine(other, ".jj", "repo")) "../../.jj/repo"
        // The probe must not be what finds it: only the event may teach the pool.
        Directory.Delete(Path.Combine(other, ".jj"), true)
        native.Streams.Head.OnFile meta
        let late = write (Path.Combine(other, "late.ratchet.json")) "{}"
        native.Streams.Head.OnFile late
        test <@ recA.Seen = [ SourceChanged [ early ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``each session keeps the legacy watch rules`` () =
    withTempDir "pool-rules" (fun anchor ->
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let rec' = Recorder()
        use _s = subscribe pool anchor anchor [ FilePattern.parse "*.ratchet.json" ] rec'
        let fire path = native.Streams.Head.OnFile path

        let topLevelFs = write (Path.Combine(anchor, "Loose.fs")) "x"
        let sln = write (Path.Combine(anchor, "App.slnx")) "<Solution />"
        let nestedSln = write (Path.Combine(anchor, "docs", "Other.sln")) "x"
        let ratchet = write (Path.Combine(anchor, "docs", "cov.ratchet.json")) "{}"
        let generated = write (Path.Combine(anchor, "src", "P", "obj", "Gen.fs")) "x"

        let assets =
            write (Path.Combine(anchor, "src", "P", "obj", "project.assets.json")) "{}"

        let fsproj = write (Path.Combine(anchor, "src", "P", "P.fsproj")) "<Project />"
        let untracked = write (Path.Combine(anchor, "docs", "notes.md")) "x"

        for path in [ topLevelFs; sln; nestedSln; ratchet; generated; assets; fsproj; untracked ] do
            fire path

        test
            <@
                rec'.Seen = [ SolutionChanged
                              SourceChanged [ ratchet ]
                              ProjectChanged [ assets ]
                              ProjectChanged [ fsproj ] ]
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an event whose content did not change is not a change`` () =
    withTwoSessions (fun native _ _ b _ recB ->
        let file = write (Path.Combine(b, "src", "A.fs")) "module A"
        (native.Over b).OnFile file
        (native.Over b).OnFile file
        test <@ recB.Seen = [ SourceChanged [ file ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``delivery runs under the subscribing session's ExecutionContext, not the stream thread's`` () =
    withTempDir "pool-ctx" (fun dir ->
        let anchor = Path.Combine(dir, "r")
        let b = Path.Combine(anchor, ".workspaces", "b")
        Directory.CreateDirectory(Path.Combine(b, ".jj")) |> ignore
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let scope = AsyncLocal<string>()
        let observed = ConcurrentQueue<string * string>()

        let subscribeAs (name: string) (root: string) =
            // Each session subscribes from its own context, as a hosted Daemon does.
            let ready = new ManualResetEventSlim()
            let mutable sub: IDisposable = null

            let t =
                Thread(fun () ->
                    scope.Value <- name
                    sub <- pool.Subscribe(anchor, root, [], 0.25, (fun _ -> observed.Enqueue(name, scope.Value)))
                    ready.Set())

            t.Start()
            ready.Wait()
            sub

        use _a = subscribeAs "A" anchor
        use _b = subscribeAs "B" b

        test <@ native.Streams.Length = 2 @>
        test <@ native.Streams |> List.forall (fun s -> s.FlowSuppressedAtCreation) @>

        let fileA = write (Path.Combine(anchor, "src", "A.fs")) "a"
        let fileB = write (Path.Combine(b, "src", "B.fs")) "b"

        // Fire from a thread whose own context carries neither session.
        let fireFrom (path: string) =
            let stream = if path = fileA then native.Over anchor else native.Over b
            let t = Thread(fun () -> stream.OnFile path)

            using (ExecutionContext.SuppressFlow()) (fun _ -> t.Start())

            t.Join()

        fireFrom fileA
        fireFrom fileB
        test <@ List.ofSeq observed = [ "A", "A"; "B", "B" ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a session whose handler throws does not stop delivery to the others`` () =
    withTempDir "pool-throw" (fun dir ->
        let anchor = Path.Combine(dir, "r")
        let b = Path.Combine(anchor, ".workspaces", "b")
        Directory.CreateDirectory(Path.Combine(b, ".jj")) |> ignore
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let recB = Recorder()

        use _a =
            pool.Subscribe(anchor, anchor, [], 0.25, (fun _ -> failwith "session A is broken"))

        use _b = subscribe pool anchor b [] recB
        let fileA = write (Path.Combine(anchor, "src", "A.fs")) "a"
        let fileB = write (Path.Combine(b, "src", "B.fs")) "b"
        (native.Over anchor).OnFile fileA
        (native.Over b).OnFile fileB
        test <@ recB.Seen = [ SourceChanged [ fileB ] ] @>
        test <@ pool.Stats.DeliveryFailures = 1L @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a session's stream closes with its subscription`` () =
    withTempDir "pool-life" (fun dir ->
        let anchor = Path.Combine(dir, "r")
        let b = Path.Combine(anchor, ".workspaces", "b")
        Directory.CreateDirectory b |> ignore
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let a = subscribe pool anchor anchor [] (Recorder())
        let bSub = subscribe pool anchor b [] (Recorder())
        a.Dispose()
        test <@ native.Live |> List.map (fun s -> s.Dirs) = [ [ b ] ] @>
        test <@ pool.Stats.NativeStreams = 1 @>
        bSub.Dispose()
        test <@ native.Live.IsEmpty @>
        test <@ pool.Stats.NativeStreams = 0 @>
        // A later attach opens a fresh stream.
        use _again = subscribe pool anchor anchor [] (Recorder())
        test <@ native.Live.Length = 1 && native.Streams.Length = 3 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``disposing a subscription twice detaches it once`` () =
    withTwoSessions (fun native pool anchor _ _ _ ->
        let extra = subscribe pool anchor (Path.Combine(anchor, "sub")) [] (Recorder())
        extra.Dispose()
        extra.Dispose()
        test <@ pool.Stats.Subscribers = 2 @>
        test <@ native.Live.Length = 2 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a session outside the anchor gets its own stream from the same pool`` () =
    withTempDir "pool-far" (fun dir ->
        let anchor = Path.Combine(dir, "r")
        let far = Path.Combine(dir, "far")
        Directory.CreateDirectory anchor |> ignore
        Directory.CreateDirectory far |> ignore
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        use _a = subscribe pool anchor anchor [] (Recorder())
        use _f = subscribe pool far far [] (Recorder())
        test <@ native.Streams |> List.map (fun s -> s.Dirs) |> List.sort = List.sort [ [ anchor ]; [ far ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a must-scan rescans only the session whose stream reported it`` () =
    withTwoSessions (fun native _ anchor b recA recB ->
        let fileA = write (Path.Combine(anchor, "src", "A.fs")) "a"
        let fileB = write (Path.Combine(b, "tests", "B.fs")) "b"
        // B's own stream reports B's must-scans; the primary's does not speak for it.
        (native.Over anchor).OnCoalesced anchor
        test <@ recA.Seen = [ SourceChanged [ fileA ] ] @>
        test <@ recB.Seen.IsEmpty @>
        (native.Over b).OnCoalesced b
        test <@ recB.Seen = [ SourceChanged [ fileB ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a must-scan does not report a file last written before the session's stream started`` () =
    withTempDir "pool-pre-stream" (fun anchor ->
        let aged = write (Path.Combine(anchor, "src", "Old.fs")) "a"
        File.SetLastWriteTimeUtc(aged, DateTime.UtcNow.AddHours -1.0)
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let recA = Recorder()
        use _a = subscribe pool anchor anchor [] recA
        (native.Over anchor).OnCoalesced anchor
        test <@ recA.Seen.IsEmpty @>

        // Positive control: a file written after the stream started is reported.
        let fresh = write (Path.Combine(anchor, "src", "New.fs")) "b"
        (native.Over anchor).OnCoalesced anchor
        test <@ recA.Seen = [ SourceChanged [ fresh ] ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a must-scan inside one discovery root rescans only that directory`` () =
    withTwoSessions (fun native _ anchor _ recA recB ->
        let inside = write (Path.Combine(anchor, "src", "Lib", "In.fs")) "a"
        write (Path.Combine(anchor, "src", "Other", "Out.fs")) "b" |> ignore
        (native.Over anchor).OnCoalesced(Path.Combine(anchor, "src", "Lib"))
        test <@ recA.Seen = [ SourceChanged [ inside ] ] @>
        test <@ recB.Seen.IsEmpty @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a must-scan outside every discovery root rescans nothing`` () =
    withTwoSessions (fun native _ anchor _ recA _ ->
        write (Path.Combine(anchor, "docs", "D.fs")) "d" |> ignore
        (native.Over anchor).OnCoalesced(Path.Combine(anchor, "docs"))
        test <@ recA.Seen.IsEmpty @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a native stream that fails to start leaves that session on its own fallback watcher`` () =
    withTempDir "pool-fail" (fun anchor ->
        let fellBack = ref 0

        let fallback: FallbackFactory =
            fun _ _ _ _ ->
                fellBack.Value <- fellBack.Value + 1

                { Mode = WatcherMode.ContentPolling "test"
                  Disposables = [] }

        let pool =
            WatchPool((fun _ _ _ _ _ -> raise (InvalidOperationException "fseventsd said no")), fallback)

        let watcher = pool.WatcherFactoryFor (anchor, true) anchor ignore None [] 0.25
        test <@ fellBack.Value = 1 @>
        test <@ watcher.Mode = WatcherMode.ContentPolling "test" @>
        test <@ pool.Stats.NativeStreams = 0 && pool.Stats.Subscribers = 0 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the Daemon-shaped factory subscribes on macOS and disposing its watcher detaches`` () =
    withTwoSessions (fun native pool anchor _ _ _ ->
        let watcher =
            pool.WatcherFactoryFor (anchor, true) (Path.Combine(anchor, "third")) ignore None [] 0.25

        test <@ watcher.Mode = WatcherMode.NativeEvents @>
        test <@ pool.Stats.Subscribers = 3 && native.Streams.Length = 3 @>
        (watcher :> IDisposable).Dispose()
        test <@ pool.Stats.Subscribers = 2 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``off macOS the Daemon-shaped factory is the per-session fallback`` () =
    withTempDir "pool-linux" (fun anchor ->
        let fellBack = ref 0

        let fallback: FallbackFactory =
            fun _ _ _ _ ->
                fellBack.Value <- fellBack.Value + 1

                { Mode = WatcherMode.NativeEvents
                  Disposables = [] }

        let native = FakeNative()
        let pool = WatchPool(native.Factory, fallback)
        pool.WatcherFactoryFor (anchor, false) anchor ignore None [] 0.25 |> ignore
        test <@ fellBack.Value = 1 && native.Streams.IsEmpty @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``stats count what the stream received and where it went`` () =
    withTwoSessions (fun native pool anchor b _ _ ->
        let fileB = write (Path.Combine(b, "src", "B.fs")) "b"
        (native.Over b).OnFile fileB
        (native.Over anchor).OnFile(Path.Combine(anchor, ".workspaces", "b", ".jj", "x"))
        (native.Over anchor).OnFile "/nowhere/near/A.fs"
        let s = pool.Stats
        test <@ s.EventsReceived = 3L @>
        test <@ s.EventsDelivered = 1L @>
        test <@ s.EventsUnowned = 1L @>
        test <@ s.MetadataEvents = 1L @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a session subscribing with flow suppressed still receives its changes`` () =
    withTempDir "pool-noflow" (fun anchor ->
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let recA = Recorder()

        let sub =
            using (ExecutionContext.SuppressFlow()) (fun _ -> subscribe pool anchor anchor [] recA)

        use _sub = sub
        let file = write (Path.Combine(anchor, "src", "A.fs")) "a"
        native.Streams.Head.OnFile file
        test <@ recA.Seen = [ SourceChanged [ file ] ] @>
        test <@ native.Streams.Head.FlowSuppressedAtCreation @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``events that arrive after the stream closed reach no one`` () =
    withTempDir "pool-late" (fun anchor ->
        let native = FakeNative()
        let pool = WatchPool(native.Factory, noFallback)
        let recA = Recorder()
        let sub = subscribe pool anchor anchor [] recA
        let file = write (Path.Combine(anchor, "src", "A.fs")) "a"
        let stream = native.Streams.Head
        sub.Dispose()
        stream.OnFile file
        stream.OnCoalesced anchor
        test <@ recA.Seen.IsEmpty @>
        test <@ pool.Stats.EventsUnowned = 1L @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the default fallback is the per-worktree watcher`` () =
    withTempDir "pool-default" (fun root ->
        Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
        use watcher = defaultFallback root ignore [] 0.25
        test <@ not watcher.Disposables.IsEmpty @>)

// ---------------------------------------------------------------------------
// The watch anchor of a resolved worktree
// ---------------------------------------------------------------------------

let private resolved (root: string) =
    match resolveWorktree root with
    | Ok r -> r
    | Error e -> failwith (IdentityError.describe e)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a jj secondary workspace under its primary is anchored at the primary`` () =
    withTempDir "anchor-jj" (fun dir ->
        let primary = Path.Combine(dir, "repo")
        Directory.CreateDirectory(Path.Combine(primary, ".jj", "repo")) |> ignore
        let ws = Path.Combine(primary, ".workspaces", "b")
        Directory.CreateDirectory(Path.Combine(ws, ".jj")) |> ignore
        File.WriteAllText(Path.Combine(ws, ".jj", "repo"), "../../../.jj/repo")
        let p = resolved primary
        let w = resolved ws
        test <@ anchorOf w = p.Root.Value @>
        test <@ anchorOf p = p.Root.Value @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a jj workspace outside its primary is its own anchor`` () =
    withTempDir "anchor-far" (fun dir ->
        let primary = Path.Combine(dir, "repo")
        Directory.CreateDirectory(Path.Combine(primary, ".jj", "repo")) |> ignore
        let ws = Path.Combine(dir, "ws")
        Directory.CreateDirectory(Path.Combine(ws, ".jj")) |> ignore
        File.WriteAllText(Path.Combine(ws, ".jj", "repo"), "../../repo/.jj/repo")
        let w = resolved ws
        test <@ anchorOf w = w.Root.Value @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a git worktree under its main checkout is anchored at the main checkout`` () =
    withTempDir "anchor-git" (fun dir ->
        let main = Path.Combine(dir, "main")

        Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "wt"))
        |> ignore

        let wt = Path.Combine(main, "wt")
        Directory.CreateDirectory wt |> ignore
        let gitDir = Path.Combine(main, ".git", "worktrees", "wt")
        File.WriteAllText(Path.Combine(wt, ".git"), $"gitdir: %s{gitDir}")
        File.WriteAllText(Path.Combine(gitDir, "commondir"), "../..")
        let m = resolved main
        test <@ anchorOf (resolved wt) = m.Root.Value @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a standalone directory is its own anchor`` () =
    withTempDir "anchor-alone" (fun dir ->
        let r = resolved dir
        test <@ anchorOf r = r.Root.Value @>)

// ---------------------------------------------------------------------------
// The real stream (macOS only)
// ---------------------------------------------------------------------------

/// Wait until `file`'s event reaches a subscriber, and fail unless `owner` alone got it. An event
/// at `other` ends the wait too: the machine delivered it, so the control's silence cannot excuse
/// the pool (FSHW-176). `wait` is `FileEventControl.writeUntilEvent`, or its rule on a fake control.
let private assertReachesOwnerOnly (wait: (unit -> bool) -> bool) (file: string) (owner: Recorder) (other: Recorder) =
    let arrived = wait (fun () -> not owner.Seen.IsEmpty || not other.Seen.IsEmpty)
    test <@ other.Seen.IsEmpty @>
    test <@ arrived @>
    test <@ owner.Seen |> List.forall (fun c -> c = SourceChanged [ file ]) @>

/// How `assertReachesOwnerOnly` ends the test that calls it.
[<RequireQualifiedAccess>]
type private Outcome =
    | Passed
    | Skipped
    | Failed

/// `withEnv` changes this process's environment.
[<Collection(LogGlobalCollectionName)>]
type OwnerOnlyRuleTests() =
    /// The outcome when every write reaches `receivers`, and the control is served or not.
    let outcome (controlServed: bool) (receivers: Recorder -> Recorder -> Recorder list) =
        let owner = Recorder()
        let other = Recorder()
        let file = "/r/src/Real.fs"
        let clock = ManualClock()

        let time: Time =
            { AwakeNow = clock.AwakeNow
              Pause = clock.Advance }

        let control () =
            { new IControl with
                member _.Write() = ()
                member _.Served = controlServed
              interface IDisposable with
                  member _.Dispose() = () }

        let write _ =
            receivers owner other
            |> List.iter (fun receiver -> receiver.OnChange(SourceChanged [ file ]))

        let wait came =
            awaitWith time defaultPace (Some control) write came (TimeSpan.FromSeconds 60.0)
            |> concluded

        let mutable ended = Outcome.Passed

        // The skip is this test's subject, so it stays off the check's list of skipped tests.
        withEnv SkipListVariable None (fun () ->
            try
                assertReachesOwnerOnly wait file owner other
            with
            | :? Xunit.Sdk.SkipException -> ended <- Outcome.Skipped
            | _ -> ended <- Outcome.Failed)

        ended

    [<Fact(Timeout = SyncHangBackstopMs)>]
    member _.``only a silent owner beside a silent control skips, and an event at the wrong subscriber always fails``
        ()
        =
        let nobody (_: Recorder) (_: Recorder) : Recorder list = []
        let ownerOnly (owner: Recorder) (_: Recorder) = [ owner ]
        let wrongOnly (_: Recorder) (other: Recorder) = [ other ]
        let both (owner: Recorder) (other: Recorder) = [ owner; other ]

        test <@ outcome false nobody = Outcome.Skipped @>
        test <@ outcome true nobody = Outcome.Failed @>
        test <@ outcome false wrongOnly = Outcome.Failed @>
        test <@ outcome true wrongOnly = Outcome.Failed @>
        test <@ outcome false both = Outcome.Failed @>
        test <@ outcome false ownerOnly = Outcome.Passed @>

[<Fact(Timeout = 150000)>]
let ``on macOS a real pool delivers a write to its owner only`` () =
    if OperatingSystem.IsMacOS() then
        withTempDir "pool-real" (fun dir ->
            let canonical =
                match canonicalize dir with
                | Ok c -> c.Value
                | Error e -> failwith (IdentityError.describe e)

            let anchor = Path.Combine(canonical, "r")
            let b = Path.Combine(anchor, ".workspaces", "b")
            Directory.CreateDirectory(Path.Combine(anchor, "src")) |> ignore
            Directory.CreateDirectory(Path.Combine(b, ".jj")) |> ignore
            Directory.CreateDirectory(Path.Combine(b, "src")) |> ignore
            let pool = WatchPool()
            let recA = Recorder()
            let recB = Recorder()
            use _a = pool.Subscribe(anchor, anchor, [], 0.05, recA.OnChange)
            use _b = pool.Subscribe(anchor, b, [], 0.05, recB.OnChange)
            let file = Path.Combine(b, "src", "Real.fs")

            // FSEvents cold start is an unbounded window for a new directory: probe-write
            // until the stream is live, as the MacFsEvents tests do.
            let wait came =
                writeUntilEvent (fun n -> File.WriteAllText(file, $"module Real // %d{n}")) came 60000

            assertReachesOwnerOnly wait file recB recA
            test <@ pool.Stats.NativeStreams = 2 @>

            // The platform-selecting factory opens the session's own stream in the pool.
            let third = Path.Combine(anchor, "third")
            Directory.CreateDirectory third |> ignore
            use _c = pool.WatcherFactoryFor anchor third ignore None [] 0.05
            test <@ pool.Stats.NativeStreams = 3 && pool.Stats.Subscribers = 3 @>)

// ---------------------------------------------------------------------------
// The default pool, on every platform
// ---------------------------------------------------------------------------

[<Fact(Timeout = 60000)>]
let ``the default pool starts empty, and its platform factory gives a session a working watcher`` () =
    withTempDir "pool-default-ctor" (fun dir ->
        let canonical =
            match canonicalize dir with
            | Ok c -> c.Value
            | Error e -> failwith (IdentityError.describe e)

        Directory.CreateDirectory(Path.Combine(canonical, "src")) |> ignore
        let pool = WatchPool()
        test <@ pool.Stats.NativeStreams = 0 && pool.Stats.Subscribers = 0 @>

        // Off macOS this is the session's own watcher; on macOS its own stream in the pool.
        use watcher = pool.WatcherFactoryFor canonical canonical ignore None [] 0.05
        test <@ not watcher.Disposables.IsEmpty @>

        let expectedStreams = if OperatingSystem.IsMacOS() then 1 else 0
        test <@ pool.Stats.NativeStreams = expectedStreams @>)

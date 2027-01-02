module TestPrune.Trace.Tests.TraceIngestTests

open System
open System.IO
open System.Text.Json
open Xunit
open Swensen.Unquote
open TestPrune.AstAnalyzer
open TestPrune.Database
open TestPrune.Trace
open TestPrune.Trace.Model
open TestPrune.Trace.Recorder
open TestPrune.Trace.TraceIngest

let private sym name file line hash =
    { FullName = name
      Kind = Function
      Location = InSource(file, line, line, hash) }

let private row id kind typ mem doc line =
    { Id = id
      Kind = kind
      Assembly = "A"
      TypeName = typ
      Member = mem
      Document = doc
      FirstLine = line
      LastLine = line }

/// A miniature world: a repo dir with source files, an index holding their symbols, a
/// manifest whose rows point at them, and dumps written by a real RecorderState.
///
/// Probe ids: 0 = N.M.f, 1 = N.M.g (both src/M.fs), 2 = a generated member with no
/// document and no symbol (unmapped), 3 = a closure constructor (dropped), 4 = code in
/// src/Plain.fs, which exists but is not indexed (a file-level entry).
type World() =
    let root = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tmp").FullName
    let src = Path.Combine(root, "src", "M.fs")
    let plain = Path.Combine(root, "src", "Plain.fs")
    do Directory.CreateDirectory(Path.GetDirectoryName src) |> ignore
    do File.WriteAllText(src, "module N.M\nlet f () = 1\nlet g () = 2\n")
    do File.WriteAllText(plain, "module N.Plain\nlet p () = 0\n")
    let db = Database.create (Path.Combine(root, "index.db"))

    do
        db.RebuildProjects(
            [ { Symbols = [ sym "N.M.f" "src/M.fs" 2 "hf"; sym "N.M.g" "src/M.fs" 3 "hg" ]
                Dependencies = []
                TestMethods = []
                Attributes = []
                ParentLinks = []
                Diagnostics = AnalysisDiagnostics.Zero } ],
            fileKeys = [ "src/M.fs", "k" ]
        )

    member _.Root = root
    member _.Src = src
    member _.Plain = plain
    member _.Store = TestPrune.Ports.toSymbolStore db
    member val DumpDir = Path.Combine(root, "dumps")
    member val TraceDb = Path.Combine(root, "traces.db")

    member val Manifest =
        { Rows =
            [| row 0 UserMethod "N.M" "f" (Some src) 2
               row 1 UserMethod "N.M" "g" (Some src) 3
               row 2 GeneratedMethod "Q.Nowhere" "x" None 0
               row 3 GeneratedMethod "N.M+f@2" ".ctor" None 0
               row 4 UserMethod "N.Plain" "p" (Some plain) 2 |]
          Documents =
            Map.ofList
                [ src, Fingerprint.hashFile root "src/M.fs"
                  plain, Fingerprint.hashFile root "src/Plain.fs" ]
          IdCount = 5 } with get, set

    member this.Shadow: ShadowBin.Shadow =
        { Dir = root
          Apphost = ""
          ManifestDir = ""
          Manifest = this.Manifest
          WeaveKey = "k"
          WeaveTests = SitesOnly
          Reused = false
          OriginalDepsJsonSha256 = "d"
          Verify =
            { Prepared = 0
              Invalid = []
              SkippedGeneric = 0
              Other = 0 } }

    /// Record one process: `f` drives a RecorderState, then it is dumped as pid `pid`.
    /// The recorder's counters are process-wide (other tests in this process hit and
    /// overflow too), so the dump's counters are replaced: `test` = 1, `overflow` as given.
    member this.ProcessWith(idCount: int, pid: int, parent: string, overflow: int64, f: RecorderState -> unit) =
        let st = RecorderState(idCount, None, parent)
        st.RepoRoot <- root
        f st
        Directory.CreateDirectory this.DumpDir |> ignore
        let path = Path.Combine(this.DumpDir, $"trace-%d{pid}.ndjson")
        DumpWriter.write path st
        let lines = File.ReadAllLines path
        let header = Nodes.JsonNode.Parse(lines.[0])
        // The recorder stamps this test process's own pid; a child is matched by the one given.
        header.["pid"] <- Nodes.JsonValue.Create pid

        header.["counters"] <-
            Nodes.JsonNode.Parse(
                $"""{{"test":1,"class":0,"collection":0,"assembly":0,"override":0,"staticInit":0,"ambient":0,"overflow":%d{overflow}}}"""
            )

        lines.[0] <- header.ToJsonString()
        File.WriteAllLines(path, lines)

    member this.Process(pid: int, parent: string, f: RecorderState -> unit) =
        this.ProcessWith(this.Manifest.IdCount, pid, parent, 0L, f)

    member this.Request(outcomes: TestOutcome list) : IngestRequest =
        { RunId = "run1"
          TestProject = "P"
          RepoRoot = root
          InputRoot = root
          HostEnvironment = Map [ "FX_VARIABLE", "one" ]
          Kind = TraceStore.FullRun
          LaunchTreeHash = "t"
          CurrentTreeHash = "t"
          DumpDir = this.DumpDir
          Shadow = this.Shadow
          Outcomes = outcomes
          Symbols = this.Store
          FingerprintFiles = []
          FingerprintEnv = []
          RecordedAt = DateTimeOffset.UtcNow }

/// Put a test identity on a scope the way the xUnit source would.
let private asTest (st: RecorderState) (key: string) (cls: string) (meth: string) (display: string) =
    st.EnterScope key
    let s = st.CurrentScope()
    s.TestClass <- cls
    s.TestMethod <- meth
    s.TestDisplay <- display
    s.Parents <- [| "C:" + cls; "A:assembly" |]

let private passed name = { Name = name; Outcome = Passed }

let private read (store: TraceStore.Store) (s: IngestSummary) (cls: string) (meth: string) =
    store.TryRead(testKey "P" cls meth, s.EnvFingerprint.Value) |> Option.get

let private stats (store: TraceStore.Store) =
    JsonDocument.Parse((store.Runs "P" |> List.head).StatsJson).RootElement

[<Fact>]
let ``a passing test is stored complete with its symbols at their current hashes`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    test <@ (s.Executed, s.Traced, s.Complete, s.Status, s.Reason) = (1, 1, 1, TraceStore.Recorded, "") @>
    let t = read store s "N.Tests" "t"
    test <@ t.Complete && t.Symbols = set [ "N.M.f", "hf" ] @>
    let run = store.Runs "P" |> List.head
    test <@ run.Status = TraceStore.Recorded && run.EnvFingerprint = s.EnvFingerprint.Value @>
    let st = stats store

    let values =
        st.GetProperty("executed").GetInt32(),
        st.GetProperty("traced").GetInt32(),
        st.GetProperty("complete").GetInt32(),
        st.GetProperty("counters").GetProperty("Test").GetInt64()

    test <@ values = (1, 1, 1, 1L) @>

/// `ingestProjectWith` over a run of one passing test, whose join runs `joining` as it
/// reads the index: past the start, before anything is written.
let private ingestJoining (ct: System.Threading.CancellationToken) (store: TraceStore.Store) (joining: unit -> unit) =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
    )

    let request = w.Request [ passed "N.Tests.t" ]
    let symbols = request.Symbols

    TraceSession.ingestProjectWith
        ct
        store
        w.Root
        { TestProject = "P"
          Apphost = ""
          Env = []
          DumpDir = w.DumpDir
          InputRoot = w.Root
          HostEnvironment = Map.empty
          Shadow = w.Shadow }
        { RunId = "run1"
          Kind = request.Kind
          LaunchTreeHash = "t"
          CurrentTreeHash = "t"
          Outcomes = request.Outcomes
          Symbols =
            { symbols with
                GetAllSymbols =
                    fun () ->
                        joining ()
                        symbols.GetAllSymbols() }
          FingerprintFiles = []
          FingerprintEnv = [] }

[<Fact>]
let ``an ingestion cancelled while it joins raises, and stores nothing`` () =
    use store = TraceStore.Store.Open((World()).TraceDb)
    use cancelled = new System.Threading.CancellationTokenSource()

    raises<OperationCanceledException> <@ ingestJoining cancelled.Token store cancelled.Cancel @>
    test <@ store.Runs "P" |> List.isEmpty @>

[<Fact>]
let ``an ingestion that fails without being cancelled is an error, whatever it raised`` () =
    use store = TraceStore.Store.Open((World()).TraceDb)

    let failing (ex: exn) =
        ingestJoining System.Threading.CancellationToken.None store (fun () -> raise ex)

    test <@ failing (IOException "disk full") = Error "trace ingestion failed: disk full" @>
    test <@ failing (OperationCanceledException "not ours") = Error "trace ingestion failed: not ours" @>

[<Fact>]
let ``theory rows union, the worst outcome wins, and a class scope is inherited`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            st.EnterScope "C:N.Tests"
            st.Hit 1
            asTest st "T:row1" "N.Tests" "th" "N.Tests.th(x: 1)"
            st.Hit 0
            asTest st "T:row2" "N.Tests" "th" "N.Tests.th(x: 2)"
    )

    use store = TraceStore.Store.Open w.TraceDb

    let s =
        ingest
            store
            (w.Request
                [ passed "N.Tests.th(x: 1)"
                  { Name = "N.Tests.th(x: 2)"
                    Outcome = Failed } ])

    let t = read store s "N.Tests" "th"
    test <@ t.Symbols = set [ "N.M.f", "hf"; "N.M.g", "hg" ] @>
    test <@ t.Reasons = [ "not-passed:failed" ] @>
    test <@ s.ReasonCounts = Map.ofList [ "not-passed", 1 ] @>

[<Fact>]
let ``outcomes are matched by display name, else by class and method with nested classes dotted`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Outer+Tests" "a" "renamed a"
            asTest st "T:2" "N.Outer+Tests" "b" "renamed b"
            asTest st "T:3" "N.Outer+Tests" "c" "renamed c"
            asTest st "T:4" "N.Outer+Tests" "d" "renamed d"
    )

    use store = TraceStore.Store.Open w.TraceDb

    let s =
        ingest
            store
            (w.Request
                [ { Name = "N.Outer.Tests.a(1)"
                    Outcome = Skipped }
                  { Name = "N.Outer.Tests.a(2)"
                    Outcome = OtherOutcome }
                  { Name = "N.Outer.Tests.b"
                    Outcome = Passed }
                  { Name = "N.Outer.Tests.b(1)"
                    Outcome = Skipped }
                  passed "renamed c"
                  passed "N.Outer.Tests.c"
                  passed "N.Outer.Tests.cc"
                  passed "unrelated" ])

    test <@ (read store s "N.Outer+Tests" "a").Reasons = [ "not-passed:other" ] @>
    test <@ (read store s "N.Outer+Tests" "b").Reasons = [ "not-passed:skipped" ] @>
    // An exact display match wins over the class-and-method fallback.
    test <@ (read store s "N.Outer+Tests" "c").Complete @>
    test <@ (read store s "N.Outer+Tests" "d").Reasons = [ "no-outcome" ] @>
    // Skipped rows never ran; "N.Outer.Tests.c" and "cc" match no scope.
    test <@ s.Executed = 6 && s.Traced = 3 @>
    test <@ s.UntracedExecuted = [ "N.Outer.Tests.c"; "N.Outer.Tests.cc"; "unrelated" ] @>

[<Fact>]
let ``a test with no outcome, unmapped code, or an untraced child is incomplete and says why`` () =
    let w = World()
    // Id 5 has no manifest row.
    w.Manifest <- { w.Manifest with IdCount = 6 }

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "a" "N.Tests.a"
            st.Hit 2
            st.Hit 5
            asTest st "T:2" "N.Tests" "b" "N.Tests.b"
            st.CurrentScope().Children.Enqueue(struct (4242, "dotnet", true))
            // Shell-executed: it got no parent scope, so it can never have left a dump.
            st.CurrentScope().Children.Enqueue(struct (4243, "open", false))
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.b" ])

    test
        <@
            (read store s "N.Tests" "a").Reasons = [ "no-outcome"
                                                     "unmapped-code:Q.Nowhere::x (no-document)"
                                                     "unmapped-code:#5 (no-row)" ]
        @>

    test <@ (read store s "N.Tests" "b").Reasons = [ "child-process-untraced:dotnet"; "child-process-untraced:open" ] @>

    test <@ s.UnmappedIds = 2 && s.Complete = 0 @>

[<Fact>]
let ``a child that acts only on its arguments leaves the trace complete, unless the repository supplies it`` () =
    // AUTOMATION-1496: `sleep` and `chmod` run no code a change to the repository can reach,
    // so an untraced one is not a gap in the test's trace. A start that names a repository
    // file is not that binary, and a shell runs whatever it is given: both stay incomplete.
    let w = World()
    let inRepo = Path.Combine(w.Root, "tools", "sleep")

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "a" "N.Tests.a"
            st.CurrentScope().Children.Enqueue(struct (4301, "sleep", true))
            st.CurrentScope().Children.Enqueue(struct (4302, "/bin/chmod", true))
            asTest st "T:2" "N.Tests" "b" "N.Tests.b"
            st.CurrentScope().Children.Enqueue(struct (4303, inRepo, true))
            st.CurrentScope().Children.Enqueue(struct (4305, Path.Combine("tools", "sleep"), true))
            asTest st "T:3" "N.Tests" "c" "N.Tests.c"
            st.CurrentScope().Children.Enqueue(struct (4304, "/bin/sh", true))
    )

    use store = TraceStore.Store.Open w.TraceDb

    let s =
        ingest store (w.Request [ passed "N.Tests.a"; passed "N.Tests.b"; passed "N.Tests.c" ])

    test <@ (read store s "N.Tests" "a").Complete @>
    test <@ (read store s "N.Tests" "b").Reasons = [ "child-process-untraced:sleep" ] @>
    test <@ (read store s "N.Tests" "c").Reasons = [ "child-process-untraced:sh" ] @>

[<Fact>]
let ``a traced child's hits, static init and children merge into the parent test`` () =
    let w = World()

    w.Process(
        20,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.CurrentScope().Children.Enqueue(struct (100, "app", true))
    )

    // pid 100 sorts before 20, so the identity-less child scope is merged first.
    w.Process(
        100,
        "T:1",
        fun st ->
            st.Hit 1
            st.EnterStatic "N.M"
            st.Hit 0
            st.ExitStatic()
            st.NoteScope().Children.Enqueue(struct (101, "grandchild", true))
    )

    w.Process(101, "T:1", ignore)
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    let t = read store s "N.Tests" "t"
    test <@ List.isEmpty t.Reasons @>
    test <@ t.Complete && t.Symbols = set [ "N.M.f", "hf"; "N.M.g", "hg" ] @>
    test <@ s.Counters.Test = 3L @>

[<Fact>]
let ``a process that neither ran a test nor was started by one is dropped next to the one that ran them`` () =
    let w = World()

    // A test-host controller: the woven app's startup (a type initializer, ambient code) and
    // no test. Its pid sorts first.
    w.Process(
        10,
        null,
        fun st ->
            st.EnterStatic "N.M"
            st.Hit 0
            st.ExitStatic()
            st.Hit 1
    )

    w.Process(20, null, fun st -> asTest st "T:1" "N.Tests" "t" "N.Tests.t")
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    test <@ s.Status = TraceStore.Recorded && s.Traced = 1 @>
    // World stamps one test hit into every dump's counters: one dump counted, the test host's.
    test <@ s.Counters.Test = 1L @>

[<Fact>]
let ``a trace recorded under one test weave mode is never read back under the other`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
    )

    use store = TraceStore.Store.Open w.TraceDb
    let req = w.Request [ passed "N.Tests.t" ]

    let sites =
        ingest
            store
            { req with
                Shadow = { w.Shadow with WeaveTests = SitesOnly } }

    let full =
        ingest
            store
            { req with
                RunId = "run2"
                Shadow = { w.Shadow with WeaveTests = Full } }

    test <@ sites.EnvFingerprint.IsSome && full.EnvFingerprint.IsSome @>
    test <@ sites.EnvFingerprint <> full.EnvFingerprint @>
    // Each mode's trace stands under its own fingerprint; recording one never replaced the other.
    test
        <@
            (read store sites "N.Tests" "t").Complete
            && (read store full "N.Tests" "t").Complete
        @>

[<Fact>]
let ``a run that ran no test keeps its main-process dump`` () =
    let w = World()
    w.Process(20, null, fun st -> st.Hit 1)
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [])
    test <@ s.Status = TraceStore.Recorded && s.EnvFingerprint.IsSome @>

[<Fact>]
let ``a child dump for another scope does not complete a test`` () =
    let w = World()

    w.Process(
        20,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.CurrentScope().Children.Enqueue(struct (30, "app", true))
    )

    w.Process(30, "T:other", ignore)
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    test <@ (read store s "N.Tests" "t").Reasons = [ "child-process-untraced:app" ] @>

[<Fact>]
let ``a source file edited since the build marks its executors as drifted`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
    )

    File.AppendAllText(w.Src, "let h () = 3\n")
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    test <@ (read store s "N.Tests" "t").Reasons = [ "source-drift:src/M.fs" ] @>

[<Fact>]
let ``a source file deleted since the build is not indexed; unhashed and outside documents are not checked`` () =
    let w = World()

    let outside =
        Path.Combine(FsHotWatch.TestRoots.TestRoot.freshPath "elsewhere", "X.fs")

    w.Manifest <-
        { w.Manifest with
            Documents = w.Manifest.Documents |> Map.add w.Plain "" |> Map.add outside "abc" }

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
            asTest st "T:2" "N.Tests" "u" "N.Tests.u"
            st.Hit 4
    )

    File.Delete w.Src
    // Edited, but the PDB recorded no hash for it: it cannot be said to have drifted.
    File.AppendAllText(w.Plain, "let q () = 1\n")
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t"; passed "N.Tests.u" ])
    test <@ (read store s "N.Tests" "t").Reasons = [ "not-indexed:src/M.fs" ] @>
    let u = read store s "N.Tests" "u"
    // src/Plain.fs is not indexed: a file-level entry at its current hash.
    test <@ u.Complete @>
    test <@ u.Inputs = set [ "file-level", "src/Plain.fs", Fingerprint.hashFile w.Root "src/Plain.fs" ] @>

[<Fact>]
let ``a dropped probe records nothing and a symbol with no version is unmapped`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 3
            asTest st "T:2" "N.Tests" "u" "N.Tests.u"
            st.Hit 0
    )

    use store = TraceStore.Store.Open w.TraceDb

    let s =
        ingest
            store
            { w.Request [ passed "N.Tests.t"; passed "N.Tests.u" ] with
                Symbols =
                    { w.Store with
                        GetAllSymbols = fun () -> [] }
                // Documents the manifest lists no hash for are never checked for drift.
                Shadow =
                    { w.Shadow with
                        Manifest =
                            { w.Manifest with
                                Documents = Map.empty } } }

    let t = read store s "N.Tests" "t"
    test <@ t.Complete && t.Symbols.IsEmpty && t.Inputs.IsEmpty @>
    test <@ (read store s "N.Tests" "u").Reasons = [ "unmapped-code:N.M::f (no-version)" ] @>

[<Fact>]
let ``file inputs are stored repo-relative with their current state`` () =
    let w = World()
    let data = Path.Combine(w.Root, "data")
    Directory.CreateDirectory(Path.Combine(data, "sub")) |> ignore
    File.WriteAllText(Path.Combine(data, "a.json"), "{}")
    File.WriteAllText(Path.Combine(data, "sub", "b.json"), "{}")
    let traced = Path.Combine(w.Root, "bin", "Traced", "net10.0", "cfg.json")
    Directory.CreateDirectory(Path.GetDirectoryName traced) |> ignore
    let debug = Path.Combine(w.Root, "bin", "Debug", "net10.0", "cfg.json")
    Directory.CreateDirectory(Path.GetDirectoryName debug) |> ignore
    File.WriteAllText(debug, "debug")

    let note (st: RecorderState) kind path =
        st.CurrentScope().Inputs.TryAdd(struct (kind, path), 0uy) |> ignore

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            note st "read" (Path.Combine(data, "a.json"))
            note st "read" traced
            note st "exists" (Path.Combine(data, "a.json"))
            note st "exists" (Path.Combine(data, "sub"))
            note st "exists" (Path.Combine(data, "gone.json"))
            note st "exists-file" (Path.Combine(data, "a.json"))
            note st "exists-file" (Path.Combine(data, "sub"))
            note st "exists-dir" (Path.Combine(data, "a.json"))
            note st "exists-dir" (Path.Combine(data, "sub"))
            note st "env" "FX_VARIABLE"
            note st "env" "FX_UNSET"
            note st "list" data
            note st "list" (Path.Combine(data, "nowhere"))
            note st "list-deep" data
            note st "list-deep" (Path.Combine(data, "nowhere"))
            note st "meta" (Path.Combine(data, "a.json"))
            note st "read" (FsHotWatch.TestRoots.TestRoot.freshPath "outside" + ".json")
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])

    let sha (s: string) =
        Convert.ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes s)).ToLowerInvariant()

    // A plain listing sees data/ only; a recursive one sees sub/b.json too.
    let listing = sha "a.json\nsub"
    let deepListing = sha "a.json\nsub\nsub/b.json"

    test
        <@
            (read store s "N.Tests" "t").Inputs = set
                [ "read", "data/a.json", Fingerprint.hashFile w.Root "data/a.json"
                  "read", "bin/Debug/net10.0/cfg.json", Fingerprint.hashFile w.Root "bin/Debug/net10.0/cfg.json"
                  "exists", "data/a.json", "file"
                  "exists", "data/sub", "directory"
                  "exists", "data/gone.json", "absent"
                  "exists-file", "data/a.json", "present"
                  "exists-file", "data/sub", "absent"
                  "exists-dir", "data/a.json", "absent"
                  "exists-dir", "data/sub", "present"
                  "env", "FX_VARIABLE", Fingerprint.hashVariable (Map [ "FX_VARIABLE", "one" ]) "FX_VARIABLE"
                  "env", "FX_UNSET", "unset"
                  "list", "data", listing
                  "list", "data/nowhere", "absent"
                  "list-deep", "data", deepListing
                  "list-deep", "data/nowhere", "absent"
                  "meta", "data/a.json", metaHash (Path.Combine(data, "a.json")) ]
        @>

[<Fact>]
let ``a deep listing's hash follows every entry it covers, and never enters a loop or node_modules`` () =
    let root = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tp-deep").FullName
    let data = Path.Combine(root, "data")
    let deepest = Path.Combine(data, "a", "b", "c")
    Directory.CreateDirectory deepest |> ignore

    let hash () =
        currentInputHash root Map.empty ("list-deep", "data")

    /// The hash with `make` done, after checking that undoing it brings the old hash back.
    let whileMade (make: unit -> unit) (undo: unit -> unit) =
        let before = hash ()
        make ()
        let during = hash ()
        undo ()
        test <@ hash () = before @>
        during

    let original = hash ()

    // Added or removed at any depth, a file or a directory.
    for dir in [ data; Path.Combine(data, "a"); deepest ] do
        let file, sub = Path.Combine(dir, "new.json"), Path.Combine(dir, "new")

        let withFile =
            whileMade (fun () -> File.WriteAllText(file, "{}")) (fun () -> File.Delete file)

        let withDirectory =
            whileMade (fun () -> Directory.CreateDirectory sub |> ignore) (fun () -> Directory.Delete sub)

        test <@ withFile <> original && withDirectory <> original @>

    // Two links back to their own directory double the paths per level: a walk that follows
    // them does not end. Each link, and node_modules, is itself an entry.
    for name in [ "loopA"; "loopB" ] do
        Directory.CreateSymbolicLink(Path.Combine(deepest, name), deepest) |> ignore

    let modules = Path.Combine(data, "node_modules")
    let looped = hash ()
    Directory.CreateDirectory modules |> ignore
    let withModules = hash ()
    test <@ looped <> original && withModules <> looped @>

    File.WriteAllText(Path.Combine(modules, "package.json"), "{}")
    test <@ hash () = withModules @>

/// Makes `path` read-only: the Unix mode on Unix, the attribute on Windows.
let private makeReadOnly (path: string) =
    if OperatingSystem.IsWindows() then
        File.SetAttributes(path, File.GetAttributes path ||| FileAttributes.ReadOnly)
    else
        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

[<Fact>]
let ``a file's metadata hash follows its content and permissions, never its times`` () =
    let dir = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tmp").FullName
    let file = Path.Combine(dir, "a.txt")
    File.WriteAllText(file, "one")
    let original = metaHash file

    // A touch, as a fresh checkout gives every file, changes nothing.
    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays -3.0)
    File.SetLastAccessTimeUtc(file, DateTime.UtcNow.AddDays -2.0)
    test <@ metaHash file = original @>

    File.WriteAllText(file, "two")
    let edited = metaHash file
    test <@ edited <> original @>

    makeReadOnly file
    test <@ metaHash file <> edited @>

[<Fact>]
let ``each permission source sees a file made read-only`` () =
    let dir = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tmp").FullName
    let file = Path.Combine(dir, "a.txt")
    File.WriteAllText(file, "x")
    // The attributes source reads on every OS; the Unix mode only off Windows.
    let sources =
        if OperatingSystem.IsWindows() then
            [ true ]
        else
            [ true; false ]

    let before = sources |> List.map (fun w -> permissionsOf w file)
    makeReadOnly file
    let after = sources |> List.map (fun w -> permissionsOf w file)
    test <@ List.forall2 (<>) before after @>
    // `FileAttributes.ReadOnly` is 1; the hidden bit stays clear.
    test <@ permissionsOf true file = "1" @>

[<Fact>]
let ``a directory's metadata hash follows its entries and permissions; an absent path is absent`` () =
    let dir = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tmp").FullName
    let sub = Path.Combine(dir, "sub")
    Directory.CreateDirectory sub |> ignore
    let empty = metaHash sub

    Directory.SetLastWriteTimeUtc(sub, DateTime.UtcNow.AddDays -3.0)
    test <@ metaHash sub = empty @>

    File.WriteAllText(Path.Combine(sub, "b.txt"), "")
    let withEntry = metaHash sub
    test <@ withEntry <> empty @>

    makeReadOnly sub
    test <@ metaHash sub <> withEntry @>

    test <@ metaHash (Path.Combine(dir, "gone")) = "absent" @>

[<Fact>]
let ``an input of an unknown kind marks its test incomplete and keeps the others`` () =
    let w = World()
    let data = Path.Combine(w.Root, "data")
    Directory.CreateDirectory data |> ignore
    File.WriteAllText(Path.Combine(data, "a.json"), "{}")

    let note (st: RecorderState) kind path =
        st.CurrentScope().Inputs.TryAdd(struct (kind, path), 0uy) |> ignore

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            note st "future" (Path.Combine(data, "a.json"))
            note st "read" (Path.Combine(data, "a.json"))
            asTest st "T:2" "N.Tests" "u" "N.Tests.u"
            note st "read" (Path.Combine(data, "a.json"))
    )

    use store = TraceStore.Store.Open w.TraceDb

    let s = ingest store (w.Request [ passed "N.Tests.t"; passed "N.Tests.u" ])

    let t = read store s "N.Tests" "t"
    test <@ t.Reasons = [ "unknown-input-kind:future" ] @>
    test <@ t.Inputs = set [ "read", "data/a.json", Fingerprint.hashFile w.Root "data/a.json" ] @>
    test <@ List.isEmpty (read store s "N.Tests" "u").Reasons @>

[<Fact>]
let ``a test that read the whole environment is never completely traced`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.CurrentScope().Inputs.TryAdd(struct ("env-all", "*"), 0uy) |> ignore
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    let t = read store s "N.Tests" "t"
    test <@ t.Reasons = [ "whole-environment-read" ] && t.Inputs.IsEmpty @>

[<Fact>]
let ``a variable's value is in no file a recorded run leaves, also when the value is expanded`` () =
    let w = World()
    let secret = "s3cret-" + Guid.NewGuid().ToString "N"

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            EnvironmentShims.NoteVariableWith(st, "FX_SECRET")
            asTest st "T:2" "N.Tests" "u" "N.Tests.u"
            // `ExpandEnvironmentVariables(GetEnvironmentVariable "FX_SECRET")`, whose value holds
            // text that may be taken for a variable's name.
            EnvironmentShims.NoteExpansionWith(st, secret)
            EnvironmentShims.NoteExpansionWith(st, $"%%%s{secret}%%")
    )

    let hashed =
        using (TraceStore.Store.Open w.TraceDb) (fun store ->
            let s =
                ingest
                    store
                    { w.Request [ passed "N.Tests.t"; passed "N.Tests.u" ] with
                        HostEnvironment = Map [ "FX_SECRET", secret ] }

            test <@ (read store s "N.Tests" "u").Reasons = [ "whole-environment-read" ] @>
            (read store s "N.Tests" "t").Inputs |> Set.toList)

    test <@ hashed = [ "env", "FX_SECRET", Fingerprint.hashVariable (Map [ "FX_SECRET", secret ]) "FX_SECRET" ] @>

    // The dumps and the database with whatever SQLite keeps beside it, as raw bytes.
    let holding (text: string) =
        Array.append (Directory.GetFiles w.Root) (Directory.GetFiles w.DumpDir)
        |> Array.filter (fun file -> Text.Encoding.Latin1.GetString(File.ReadAllBytes file).Contains text)

    // The search finds what is there: the name is stored as it is.
    test <@ not (Array.isEmpty (holding "FX_SECRET")) @>
    test <@ Array.isEmpty (holding secret) @>

[<Fact>]
let ``repoRelative maps under-root paths and the traced bin to the debug bin`` () =
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "repo"

    let under (parts: string list) =
        Path.Combine(root :: parts |> Array.ofList)

    test <@ repoRelative root (under [ "src"; "M.fs" ]) = Some "src/M.fs" @>
    test <@ repoRelative (root + string Path.DirectorySeparatorChar) (under [ "a" ]) = Some "a" @>
    test <@ repoRelative root (under [ "bin"; "Traced"; "x.json" ]) = Some "bin/Debug/x.json" @>

    test
        <@ repoRelative root (under [ "p"; "bin"; "Traced"; "net10.0"; "x.json" ]) = Some "p/bin/Debug/net10.0/x.json" @>

    test <@ repoRelative root (root + "-sibling") = None @>
    test <@ repoRelative root root = None @>
    test <@ repoRelative root (Path.Combine(root, "..", "x")) = None @>

[<Fact>]
let ``fixture and pool scopes are inherited through parents and links, and run scopes are kept`` () =
    let w = World()

    w.Manifest <-
        { w.Manifest with
            Rows = Array.append w.Manifest.Rows [| row 5 StaticCtor "N.Untouched" ".cctor" None 0 |]
            IdCount = 6 }

    w.Process(
        10,
        null,
        fun st ->
            st.EnterScope "P:pool"
            st.Hit 1
            st.EnterScope "C:N.Tests"
            st.CurrentScope().Links.TryAdd("P:pool", 0uy) |> ignore
            st.CurrentScope().Links.TryAdd("P:never-recorded", 0uy) |> ignore
            st.CurrentScope().Links.TryAdd("A:ambient", 0uy) |> ignore
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.ExitScope()
            // Ambient hits and static init no test touched are stored as run scopes, never linked.
            st.Hit 0
            st.EnterStatic "N.Untouched"
            st.Hit 0
            st.ExitStatic()
            // A T scope with no test identity (a host's own `Scopes.Enter`) is not a test.
            st.EnterScope "T:orphan"
            st.Hit 0
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    let t = read store s "N.Tests" "t"
    test <@ t.Complete && t.Symbols = set [ "N.M.g", "hg" ] @>
    test <@ store.TestKeysOf("P", s.EnvFingerprint.Value) = set [ testKey "P" "N.Tests" "t" ] @>
    test <@ store.RunScopeKeys("run1", "P") = [ "A:ambient"; "C:N.Tests"; "P:pool"; "S:N.Untouched"; "T:1" ] @>

[<Fact>]
let ``a test inherits the code and inputs of the type initializers of the code it ran`` () =
    let w = World()

    // N.M's values initialize in a startup class whose initializer is in src/M.fs too.
    w.Manifest <-
        { w.Manifest with
            Rows = Array.append w.Manifest.Rows [| row 5 StaticCtor "<StartupCode$A>.$N.M" ".cctor" (Some w.Src) 1 |]
            IdCount = 6 }

    w.Process(
        10,
        null,
        fun st ->
            // The first test to touch N.M triggers its initializer, which runs f and reads Plain.fs.
            asTest st "T:1" "N.Tests" "first" "N.Tests.first"
            st.EnterStatic "<StartupCode$A>.$N.M"
            st.Hit 0
            Io.NoteWith(st, "read", w.Plain)
            st.ExitStatic()
            st.Hit 1
            asTest st "T:2" "N.Tests" "second" "N.Tests.second"
            st.Hit 1
            asTest st "T:3" "N.Tests" "elsewhere" "N.Tests.elsewhere"
            st.Hit 4
    )

    use store = TraceStore.Store.Open w.TraceDb

    let s =
        ingest store (w.Request [ passed "N.Tests.first"; passed "N.Tests.second"; passed "N.Tests.elsewhere" ])

    let plainRead = "read", "src/Plain.fs", Fingerprint.hashFile w.Root "src/Plain.fs"

    for name in [ "first"; "second" ] do
        let t = read store s "N.Tests" name

        test
            <@
                t.Complete
                && t.Symbols = set [ "N.M.f", "hf"; "N.M.g", "hg" ]
                && t.Inputs.Contains plainRead
            @>

    test <@ not ((read store s "N.Tests" "elsewhere").Inputs.Contains plainRead) @>

[<Fact>]
let ``no usable dump records a failed run and no tests; executed tests are listed as untraced`` () =
    let w = World()
    Directory.CreateDirectory w.DumpDir |> ignore
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    test <@ s.Traced = 0 && s.UntracedExecuted = [ "N.Tests.t" ] && s.EnvFingerprint = None @>
    test <@ (s.Status, s.Reason) = (TraceStore.FailedToRecord, "recorder-no-output") @>
    let run = store.Runs "P" |> List.head
    test <@ (run.Status, run.Reason) = (TraceStore.FailedToRecord, "recorder-no-output") @>

[<Fact>]
let ``no usable dump names the rejected dumps`` () =
    let w = World()
    Directory.CreateDirectory w.DumpDir |> ignore
    File.WriteAllText(Path.Combine(w.DumpDir, "trace-7.ndjson"), "{\"format\":\"testprune-trace/1\"}\n")
    // A child's dump alone is not a run's output.
    w.Process(8, "T:1", ignore)
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    test <@ s.Status = TraceStore.FailedToRecord @>
    test <@ s.Reason = "recorder-no-output; rejected: trace-7.ndjson: truncated" @>
    test <@ s.RejectedDumps |> List.map (fst >> Path.GetFileName) = [ "trace-7.ndjson" ] @>

[<Fact>]
let ``an empty weave set is a loud refusal, never an empty verified trace`` () =
    let w = World()

    w.Manifest <-
        { Rows = [||]
          Documents = Map.empty
          IdCount = 0 }

    w.Process(10, null, fun st -> asTest st "T:1" "N.Tests" "t" "N.Tests.t")
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])

    test
        <@
            s.Status = TraceStore.Refused
            && s.Traced = 0
            && s.UntracedExecuted = [ "N.Tests.t" ]
        @>

    test <@ s.Reason = nothingWovenReason w.Root @>

    test
        <@
            s.Reason.StartsWith "no-woven-assembly: "
            && s.Reason.Contains "ContinuousIntegrationBuild"
        @>

    let run = store.Runs "P" |> List.head
    test <@ (run.Status, run.Reason) = (TraceStore.Refused, s.Reason) @>

[<Fact>]
let ``a tree that moved during the run makes every trace incomplete`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
    )

    use store = TraceStore.Store.Open w.TraceDb

    let s =
        ingest
            store
            { w.Request [ passed "N.Tests.t" ] with
                CurrentTreeHash = "moved" }

    test <@ (read store s "N.Tests" "t").Reasons = [ "tree-moved" ] @>
    test <@ s.Status = TraceStore.TreeMovedDuringRun @>
    test <@ (store.Runs "P" |> List.head).Status = TraceStore.TreeMovedDuringRun @>

[<Fact>]
let ``an overflowing recorder and a rejected dump make every trace incomplete`` () =
    let w = World()

    w.ProcessWith(
        5,
        10,
        null,
        2L,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
    )

    File.WriteAllText(Path.Combine(w.DumpDir, "trace-11.ndjson"), "not json\n")
    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    let t = read store s "N.Tests" "t"
    test <@ t.Reasons.Length = 2 && t.Reasons.[0] = "recorder-overflow" @>
    test <@ t.Reasons.[1].StartsWith "dump-rejected:trace-11.ndjson: " @>
    test <@ s.Counters.Overflow = 2L @>

    let rejected =
        [ for e in stats(store).GetProperty("rejected").EnumerateArray() -> e.GetString() ]

    test <@ rejected.Length = 1 && rejected.[0].StartsWith "trace-11.ndjson: " @>

[<Fact>]
let ``a dump from another weave is rejected rather than joined against the wrong manifest`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
    )

    w.ProcessWith(9, 11, "T:1", 0L, (fun st -> st.Hit 8))
    // An id outside the manifest in a dump that claims the right id count.
    File.WriteAllLines(
        Path.Combine(w.DumpDir, "trace-12.ndjson"),
        [ """{"format":"testprune-trace/1","pid":12,"parentScope":"T:1","runtime":"r","os":"o","arch":"a","ids":5,"cpuMs":0,"counters":{"test":0,"class":0,"collection":0,"assembly":0,"override":0,"staticInit":0,"ambient":0,"overflow":0}}"""
          """{"key":"T:1","test":null,"parents":[],"links":[],"ids":[7],"inputs":[],"children":[]}"""
          """{"end":true}""" ]
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])

    let rejected = s.RejectedDumps |> List.map (fun (f, why) -> Path.GetFileName f, why)

    test
        <@
            rejected = [ "trace-11.ndjson", "id count 9, manifest 5"
                         "trace-12.ndjson", "probe id 7 outside the manifest's 5" ]
        @>

    let t = read store s "N.Tests" "t"
    test <@ t.Symbols = set [ "N.M.f", "hf" ] @>

    test
        <@
            t.Reasons = [ "dump-rejected:trace-11.ndjson: id count 9, manifest 5"
                          "dump-rejected:trace-12.ndjson: probe id 7 outside the manifest's 5" ]
        @>

[<Fact>]
let ``a full run drops traces of tests it ran untraced; a partial run keeps them`` () =
    let w = World()

    let record (pid: int) (tests: string list) =
        for f in Directory.GetFiles w.DumpDir do
            File.Delete f

        w.Process(
            pid,
            null,
            fun st ->
                for m in tests do
                    asTest st ("T:" + m) "N.Tests" m ("N.Tests." + m)
                    st.Hit 0
        )

    Directory.CreateDirectory w.DumpDir |> ignore
    use store = TraceStore.Store.Open w.TraceDb
    record 10 [ "a"; "b" ]
    let s1 = ingest store (w.Request [ passed "N.Tests.a"; passed "N.Tests.b" ])

    let keys () =
        store.TestKeysOf("P", s1.EnvFingerprint.Value)

    test <@ keys () = set [ testKey "P" "N.Tests" "a"; testKey "P" "N.Tests" "b" ] @>
    record 11 [ "a" ]

    ingest
        store
        { w.Request [ passed "N.Tests.a" ] with
            RunId = "run2"
            Kind = TraceStore.PartialRun }
    |> ignore

    test <@ keys () = set [ testKey "P" "N.Tests" "a"; testKey "P" "N.Tests" "b" ] @>

    ingest
        store
        { w.Request [ passed "N.Tests.a" ] with
            RunId = "run3" }
    |> ignore

    test <@ keys () = set [ testKey "P" "N.Tests" "a" ] @>

[<Fact>]
let ``version hashes use the content hash of a single occurrence and a digest of several`` () =
    let w = World()
    let store = w.Store

    let two =
        { store with
            GetAllSymbols =
                fun () ->
                    [ sym "N.S.x" "src/S.fsi" 1 "h1"
                      sym "N.S.x" "src/S.fs" 1 "h2"
                      sym "N.S.y" "src/S.fs" 2 "h3" ] }

    let v = versionHashes two
    test <@ v.["N.S.y"] = "h3" @>
    test <@ v.["N.S.x"].Length = 64 && v.["N.S.x"] <> "h1" && v.["N.S.x"] <> "h2" @>

    let swapped =
        { store with
            GetAllSymbols = fun () -> List.rev (two.GetAllSymbols()) }

    test <@ versionHashes swapped = v @>
    test <@ versionHashes store = Map.ofList [ "N.M.f", "hf"; "N.M.g", "hg" ] @>

// --- selection facts (AUTOMATION-975, plan Task 4) --------------------------------------

[<Fact>]
let ``ingestion records the symbols the weave probes`` () =
    let w = World()

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "t" "N.Tests.t"
            st.Hit 0
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.t" ])
    // Row 2 is unmapped, row 3 dropped, row 4 a file-level entry: only 0 and 1 are symbols.
    test <@ (store.SymbolFacts("P", s.EnvFingerprint.Value)).Probed = set [ "N.M.f"; "N.M.g" ] @>

[<Fact>]
let ``a symbol only a type initializer no test inherits ran is a static-init fact`` () =
    let w = World()

    w.Manifest <-
        { w.Manifest with
            Rows = Array.append w.Manifest.Rows [| row 5 StaticCtor "<StartupCode$A>.$N.M" ".cctor" (Some w.Src) 1 |]
            IdCount = 6 }

    w.Process(
        10,
        null,
        fun st ->
            // N.M's initializer runs f while the only test runs code of another file: nothing
            // links the initializer's scope, so no trace names f.
            asTest st "T:3" "N.Tests" "elsewhere" "N.Tests.elsewhere"
            st.EnterStatic "<StartupCode$A>.$N.M"
            st.Hit 0
            st.ExitStatic()
            st.Hit 4
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.elsewhere" ])
    test <@ (store.SymbolFacts("P", s.EnvFingerprint.Value)).StaticInit = set [ "N.M.f" ] @>

[<Fact>]
let ``a symbol a test's initializer ran is in that test's trace, not a static-init fact`` () =
    let w = World()

    w.Manifest <-
        { w.Manifest with
            Rows = Array.append w.Manifest.Rows [| row 5 StaticCtor "<StartupCode$A>.$N.M" ".cctor" (Some w.Src) 1 |]
            IdCount = 6 }

    w.Process(
        10,
        null,
        fun st ->
            asTest st "T:1" "N.Tests" "first" "N.Tests.first"
            st.EnterStatic "<StartupCode$A>.$N.M"
            st.Hit 0
            st.ExitStatic()
            st.Hit 1
    )

    use store = TraceStore.Store.Open w.TraceDb
    let s = ingest store (w.Request [ passed "N.Tests.first" ])
    test <@ (store.SymbolFacts("P", s.EnvFingerprint.Value)).StaticInit |> Set.isEmpty @>

[<Fact>]
let ``a trace that changes while nothing it ran or read changed flags the differing symbols`` () =
    let w = World()

    let once (runId: string) (ids: int list) =
        if Directory.Exists w.DumpDir then
            Directory.Delete(w.DumpDir, true)

        w.Process(
            10,
            null,
            fun st ->
                asTest st "T:1" "N.Tests" "t" "N.Tests.t"

                for id in ids do
                    st.Hit id
        )

        use store = TraceStore.Store.Open w.TraceDb

        ingest
            store
            { w.Request [ passed "N.Tests.t" ] with
                RunId = runId }

    let first = once "run1" [ 0 ]
    test <@ first.UnstableSymbols = 0 @>
    let second = once "run2" [ 0; 1 ]
    test <@ second.UnstableSymbols = 1 @>
    // Both runs say how long each step took, in the order they ran.
    let steps =
        [ JoinStep
          PreviousTracesStep
          RecordStep
          CollectGarbageStep
          SymbolFactsStep ]

    test <@ List.map fst first.Steps = steps && List.map fst second.Steps = steps @>

    test <@ steps |> List.map ingestStepName = [ "join"; "previous traces"; "record"; "collect garbage"; "facts" ] @>
    use store = TraceStore.Store.Open w.TraceDb
    test <@ (store.SymbolFacts("P", second.EnvFingerprint.Value)).Unstable = set [ "N.M.g" ] @>

/// The order-unstable symbols of one test as ingestion found them before FSHW-182, from the
/// union of all the test's scopes: the reference `unstableSymbols` must agree with.
let private detectUnstable
    (currentVersions: Map<string, string>)
    (old: TraceStore.StoredTrace)
    (newSymbols: Set<string * string>)
    (newInputs: Set<string * string * string>)
    (newComplete: bool)
    : Set<string> =
    let unchanged =
        old.Symbols |> Set.forall (fun (n, h) -> currentVersions.TryFind n = Some h)

    if not (old.Complete && newComplete && unchanged && old.Inputs = newInputs) then
        Set.empty
    else
        let o, n = Set.map fst old.Symbols, Set.map fst newSymbols
        Set.union (Set.difference o n) (Set.difference n o)

let private storedRun id : TraceStore.TraceRun =
    { RunId = id
      TestProject = "P"
      TreeHash = "t"
      EnvFingerprint = "E"
      RecordedAt = DateTimeOffset.UtcNow
      Kind = TraceStore.FullRun
      Status = TraceStore.Recorded
      Reason = ""
      StatsJson = "{}" }

let private scopeOf key symbols inputs : TraceStore.ScopeContent =
    { Key = key
      Symbols = symbols
      Inputs = inputs }

let private traceOf name reasons scopes : TraceStore.TestTrace =
    { TestKey = $"P|K|%s{name}"
      Status = Some Passed
      Reasons = reasons
      ScopeKeys = scopes }

/// The unstable symbols of a run of `traces` over `scopes`, on a store that holds an earlier
/// run, found by scope and by the reference, one test at a time.
let private bothWays current (oldScopes, oldTraces) (scopes: TraceStore.ScopeContent list, traces) =
    use store =
        TraceStore.Store.Open(Path.Combine((FsHotWatch.TestRoots.TestRoot.freshDirectory "tmp").FullName, "traces.db"))

    store.RecordRun(storedRun "r1", oldScopes, oldTraces)
    let contents = scopes |> List.map (fun s -> s.Key, s) |> Map.ofList

    let byScope =
        unstableSymbols
            current
            (store.ReadByScope(traces |> List.map (fun (t: TraceStore.TestTrace) -> t.TestKey), "E"))
            contents
            traces

    let byTest =
        traces
        |> List.map (fun t ->
            match store.TryRead(t.TestKey, "E") with
            | None -> Set.empty
            | Some old ->
                let content = t.ScopeKeys |> List.map (fun k -> contents.[k])

                detectUnstable
                    current
                    old
                    (content |> List.collect _.Symbols |> Set.ofList)
                    (content |> List.collect _.Inputs |> Set.ofList)
                    t.Reasons.IsEmpty)
        |> Set.unionMany

    byScope, byTest

[<Fact>]
let ``a symbol is unstable only when nothing explains the difference`` () =
    let current = Map.ofList [ "a", "1"; "b", "1"; "c", "1" ]

    /// One test: its old scope against its new one.
    let unstable current oldReasons oldSymbols newReasons newSymbols newInputs =
        let byScope, byTest =
            bothWays
                current
                ([ scopeOf "T:1" oldSymbols [] ], [ traceOf "a" oldReasons [ "T:1" ] ])
                ([ scopeOf "T:1" newSymbols newInputs ], [ traceOf "a" newReasons [ "T:1" ] ])

        test <@ byScope = byTest @>
        byScope

    let ab, ac, a = [ "a", "1"; "b", "1" ], [ "a", "1"; "c", "1" ], [ "a", "1" ]
    test <@ unstable current [] ab [] ac [] = set [ "b"; "c" ] @>
    // An incomplete side proves nothing.
    test <@ unstable current [] ab [ NoOutcome ] a [] = Set.empty @>
    test <@ unstable current [ NoOutcome ] ab [] a [] = Set.empty @>
    // A changed input explains the difference.
    test <@ unstable current [] ab [] a [ "read", "x", "h" ] = Set.empty @>
    // A changed version, or a symbol that is gone, explains the difference.
    test <@ unstable (current.Add("b", "2")) [] ab [] a [] = Set.empty @>
    test <@ unstable (current.Remove "b") [] ab [] a [] = Set.empty @>
    // The same trace is no difference.
    test <@ unstable current [] ab [] ab [] = Set.empty @>

[<Fact>]
let ``reading each scope once finds the symbols that reading every test's trace found`` () =
    let current = Map.ofList [ for i in 0..11 -> $"s%d{i}", "1" ]
    let mutable found = 0

    for seed in 1..60 do
        let random = Random seed

        let pick (n: int) (from: 'a list) =
            [ for _ in 1..n -> from.[random.Next from.Length] ]
        // A run whose content mostly stays as it was, so that some tests qualify.
        let symbols () =
            pick 3 [ for i in 0..11 -> $"s%d{i}" ]
            |> List.map (fun n -> n, (if random.Next 40 = 0 then "0" else "1"))

        let inputs () =
            pick 2 [ "read", "x", "h"; "exists", "x", "h"; "read", "y", "h" ]

        let keys = [ "T:1"; "T:2"; "T:3"; "C:K"; "S:A"; "S:B"; "S:C" ]
        let oldScopes = keys |> List.map (fun k -> scopeOf k (symbols ()) (inputs ()))

        let newScopes =
            oldScopes
            |> List.map (fun s ->
                match random.Next 6 with
                | 0 -> { s with Symbols = symbols () }
                | 1 -> { s with Inputs = inputs () }
                | _ -> s)

        let traces skip =
            [ for i in 1..6 do
                  if i <> skip then
                      let reasons = if random.Next 8 = 0 then [ NoOutcome ] else []
                      traceOf $"t%d{i}" reasons (List.distinct (pick 4 keys)) ]

        let oldTraces = traces 1

        // Most tests keep the scopes they had.
        let newTraces =
            traces 2
            |> List.map (fun t ->
                match oldTraces |> List.tryFind (fun o -> o.TestKey = t.TestKey) with
                | Some old when random.Next 3 > 0 -> { t with ScopeKeys = old.ScopeKeys }
                | _ -> t)

        let byScope, byTest = bothWays current (oldScopes, oldTraces) (newScopes, newTraces)
        test <@ (seed, byScope) = (seed, byTest) @>

        if not byTest.IsEmpty then
            found <- found + 1

    // The comparison is of found symbols, not of empty sets.
    test <@ found >= 10 @>

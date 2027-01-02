/// Trace selection in shadow: computed at a run's launch next to the static selection,
/// logged, and stored with the run's verified-failure misses at completion. It never
/// changes what runs.
module FsHotWatch.Tests.TraceShadowTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open TestPrune.AstAnalyzer
open TestPrune.Database
open TestPrune.Trace
open TestPrune.Trace.Model
open TestPrune.Trace.TraceStore
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.Tests.TestPrunePluginTestSupport

let private test' cls meth : TestMethodInfo =
    { SymbolFullName = $"%s{cls}.%s{meth}"
      TestProject = "P"
      TestClass = cls
      TestMethod = meth }

let private settings select : TraceSettings =
    { Record = RecordEveryRun
      DbPath = "traces.db"
      WeaveTests = WeaveTestSites
      FingerprintInputs = []
      FingerprintEnv = []
      VerifyTimeoutSec = 60
      Select = select
      ShadowDbPath = Some "shadow.db" }

/// A repository root holding a trace store with one recorded run of project P: test
/// `C.a` executed `N.f`, test `C.b` executed `N.g`.
let private withStore (f: string -> unit) =
    let root =
        (FsHotWatch.TestRoots.TestRoot.freshDirectory "fshw-trace-shadow").FullName

    try
        do
            use store = Store.Open(Path.Combine(root, "traces.db"))

            let scope key syms : ScopeContent =
                { Key = key
                  Symbols = syms
                  Inputs = [] }

            let passed key scopes : TestTrace =
                { TestKey = key
                  Status = Some Passed
                  Reasons = []
                  ScopeKeys = scopes }

            store.RecordRun(
                { RunId = "r1"
                  TestProject = "P"
                  TreeHash = "tree"
                  EnvFingerprint = "E"
                  RecordedAt = DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero)
                  Kind = FullRun
                  Status = Recorded
                  Reason = ""
                  StatsJson = "{}" },
                [ scope "T:a" [ "N.f", "h1" ]; scope "T:b" [ "N.g", "h2" ] ],
                [ passed "P|C|a" [ "T:a" ]; passed "P|C|b" [ "T:b" ] ]
            )

        f root
    finally
        Directory.Delete(root, true)

let private universe = [ test' "C" "a"; test' "C" "b"; test' "C" "c" ]

let private versions = Map [ "N.f", "h1"; "N.g", "changed" ]

let private indexWith fallbacks : ShadowIndex =
    { UniverseOf = fun p -> if p = "P" then universe else []
      Versions = versions
      Fallbacks = fallbacks }

let private pinned (read: unit -> ShadowIndex) () =
    { new IPinnedIndex with
        member _.Read() = read ()
        member _.Dispose() = () }

/// A launch over `root` whose tree holds and whose index is a stand-in.
let private launchOf root (lines: ResizeArray<string>) : ShadowLaunch =
    { Settings = settings SelectShadow
      RepoRoot = root
      Projects = [ "P"; "Q" ]
      StaticSelection = [ test' "C" "a" ]
      PinIndex = pinned (fun () -> indexWith ShadowFallbacks.none)
      TreeHolds = fun () -> true
      Predict = fun _ -> Ok "E"
      HostEnvironment = fun _ -> Map.empty
      Log = lines.Add }

/// The readings of `launch`, once computed; none when no shadow was started.
let private readingsOf (launch: ShadowLaunch) =
    match TraceShadow.atLaunch (ShadowWorker()) launch with
    | Some computing -> computing.Result
    | None -> []

let private launch root select (lines: ResizeArray<string>) =
    readingsOf
        { launchOf root lines with
            Settings = settings select }

[<Fact>]
let ``a variable a trace names is compared with what its own project is launched with`` () =
    withStore (fun root ->
        let launchedWith value = Map [ "FX_VARIABLE", value ]

        do
            use store = Store.Open(Path.Combine(root, "traces.db"))

            for project in [ "P"; "Q" ] do
                store.RecordRun(
                    { RunId = "r2"
                      TestProject = project
                      TreeHash = "tree"
                      EnvFingerprint = "E"
                      RecordedAt = DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)
                      Kind = FullRun
                      Status = Recorded
                      Reason = ""
                      StatsJson = "{}" },
                    [ { Key = "T:v"
                        Symbols = []
                        Inputs = [ "env", "FX_VARIABLE", Fingerprint.hashVariable (launchedWith "one") "FX_VARIABLE" ] } ],
                    [ { TestKey = $"%s{project}|C|a"
                        Status = Some Passed
                        Reasons = []
                        ScopeKeys = [ "T:v" ] } ]
                )

        let index =
            { indexWith ShadowFallbacks.none with
                UniverseOf =
                    fun project ->
                        [ { test' "C" "a" with
                              TestProject = project } ] }

        let readings =
            readingsOf
                { launchOf root (ResizeArray()) with
                    PinIndex = pinned (fun () -> index)
                    HostEnvironment = fun project -> launchedWith (if project = "P" then "one" else "two") }

        let selected =
            readings |> List.collect (fun r -> r.Selection.Selected |> Map.toList)

        test <@ selected = [ "Q|C|a", [ TraceSelect.InputChanged("env", "FX_VARIABLE") ] ] @>)

[<Fact>]
let ``at launch, shadow compares the trace selection with the static one and logs it per traced project`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launch root SelectShadow lines

        let r = readings |> List.exactlyOne
        test <@ r.Fingerprint = "E" @>

        test
            <@
                r.Selection.Selected = Map
                    [ "P|C|b", [ TraceSelect.SymbolChanged "N.g" ]
                      "P|C|c", [ TraceSelect.NoTrace ] ]
            @>

        test <@ r.Comparison.StaticOnly = set [ "P|C|a" ] @>
        // Q has no recorded run: nothing to select from, so no reading and no line.
        test
            <@
                lines.Count = 1
                && lines.[0].StartsWith "trace-shadow: P static 1/1c, trace 2/1c"
            @>)

[<Fact>]
let ``with select off nothing is read, logged or stored`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        test <@ List.isEmpty (launch root SelectOff lines) && lines.Count = 0 @>)

[<Fact>]
let ``an unreadable store is one log line and no reading, never an exception`` () =
    let root =
        (FsHotWatch.TestRoots.TestRoot.freshDirectory "fshw-trace-shadow-bad").FullName

    try
        File.WriteAllText(Path.Combine(root, "traces.db"), "not a database")
        let lines = ResizeArray<string>()
        test <@ List.isEmpty (launch root SelectShadow lines) @>
        test <@ lines.Count = 1 && lines.[0].StartsWith "trace-shadow: skipped" @>
    finally
        Directory.Delete(root, true)

[<Fact>]
let ``at completion the rows are stored under the run, and a failed test the trace left out is a miss`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launch root SelectShadow lines

        TraceShadow.atCompletion
            (settings SelectShadow)
            root
            readings
            "run-7"
            (fun _ -> false)
            (Some [ "P|C|a"; "P|C|b" ])
            lines.Add

        use store = Store.Open(Path.Combine(root, "shadow.db"))
        let rows = store.ShadowRows "P"
        test <@ rows |> List.map _.RunId = [ "run-7" ] @>
        test <@ rows.[0].TraceOnly = [ "P|C|b"; "P|C|c" ] @>
        test <@ store.ShadowMisses "P" = [ "run-7", "P|C|a" ] @>

        test
            <@
                lines
                |> Seq.exists (fun l -> l.Contains "verified-failure miss" && l.Contains "P|C|a")
            @>)

[<Fact>]
let ``a failure's key is its project, class and method`` () =
    test <@ TraceShadow.failureKey "P" "Ns.C+Inner" "a test" = "P|Ns.C+Inner|a test" @>

[<Fact>]
let ``with no reading, completion opens nothing and stores nothing`` () =
    let root =
        (FsHotWatch.TestRoots.TestRoot.freshDirectory "fshw-trace-shadow-none").FullName

    try
        let lines = ResizeArray<string>()
        TraceShadow.atCompletion (settings SelectShadow) root [] "run-1" (fun _ -> false) (Some [ "P|C|a" ]) lines.Add
        test <@ lines.Count = 0 && not (File.Exists(Path.Combine(root, "shadow.db"))) @>
    finally
        Directory.Delete(root, true)

[<Fact>]
let ``a run with no failed test stores its rows and no miss`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launch root SelectShadow lines
        TraceShadow.atCompletion (settings SelectShadow) root readings "run-2" (fun _ -> false) (Some []) lines.Add

        use store = Store.Open(Path.Combine(root, "shadow.db"))
        test <@ store.ShadowRows "P" |> List.map _.RunId = [ "run-2" ] @>
        test <@ List.isEmpty (store.ShadowMisses "P") && lines.Count = 1 @>)

[<Fact>]
let ``a store that cannot be written at completion is one log line, never an exception`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launch root SelectShadow lines
        File.WriteAllText(Path.Combine(root, "shadow.db"), "not a database")

        TraceShadow.atCompletion
            (settings SelectShadow)
            root
            readings
            "run-3"
            (fun _ -> false)
            (Some [ "P|C|a" ])
            lines.Add

        test <@ lines |> Seq.last |> (fun l -> l.StartsWith "trace-shadow: not stored") @>)

[<Fact>]
let ``a failed theory row of a nested class with a backticked name is keyed as the index keys its test`` () =
    // AUTOMATION-975 QA: a failure key that does not match its universe key is dropped by
    // `verifiedFailureMisses` without a word, so a real miss would never be recorded. The
    // runner reports a nested class with '+', a backticked method by its compiled name and
    // a theory row with its arguments in the name only; the index stores the class with
    // '+' and the method with backticks.
    let json =
        """{"results": {"summary": {"tests": 3, "passed": 1, "failed": 2, "skipped": 0, "pending": 0, "other": 0},
           "tests": [
             {"name": "Ns.Outer+Inner.a theory, with a comma(x: 1, y: \"a\")", "status": "failed", "message": "boom",
              "extra": {"type": "Ns.Outer+Inner", "method": "a theory, with a comma"}},
             {"name": "Ns.Outer+Inner.a theory, with a comma(x: 2, y: \"b\")", "status": "passed",
              "extra": {"type": "Ns.Outer+Inner", "method": "a theory, with a comma"}},
             {"name": "Ns.Plain.plain", "status": "failed", "message": "boom",
              "extra": {"type": "Ns.Plain", "method": "plain"}}]}}"""

    let failedKeys =
        TestReports.failedTestsOfReport json
        |> Option.defaultValue []
        |> List.map (fun (cls, meth) -> TraceShadow.failureKey "P" cls meth)

    let indexed =
        [ { SymbolFullName = "Ns.Outer.Inner.a theory"
            TestProject = "P"
            TestClass = "Ns.Outer+Inner"
            TestMethod = "``a theory, with a comma``" }
          { SymbolFullName = "Ns.Plain.plain"
            TestProject = "P"
            TestClass = "Ns.Plain"
            TestMethod = "plain" } ]

    // A selection that left both out records both as misses, under their index keys.
    let selection =
        TraceSelect.select
            "P"
            (indexed |> List.map TraceShadow.keyOf)
            { Tests = Map.empty
              Scopes = readOnlyDict [] }
            (fun _ -> None)
            (fun _ -> None)

    let nothingSelected = { selection with Selected = Map.empty }

    test
        <@
            TraceSelect.verifiedFailureMisses nothingSelected failedKeys = (indexed
                                                                            |> List.map TraceShadow.keyOf
                                                                            |> List.sort)
        @>

[<Fact>]
let ``a failed test the traced universe does not know is said out loud, not dropped`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launch root SelectShadow lines

        TraceShadow.atCompletion
            (settings SelectShadow)
            root
            readings
            "run-4"
            (fun _ -> false)
            (Some [ "P|Gone|x" ])
            lines.Add

        test
            <@
                lines
                |> Seq.exists (fun l -> l.Contains "1 failed test(s) in P that no traced key names: P|Gone|x")
            @>)

// --- the shadow window spans checkouts (AUTOMATION-975) --------------------------------
// Each checkout has its own trace database, and checkouts are short-lived, so no single
// trace database ever holds a window's worth of rows. The rows go to one shadow store
// instead: box-wide per repository by default, like the outcome and evidence stores.

[<Fact>]
let ``at completion the rows go to the shadow store, never the checkout's trace database`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launch root SelectShadow lines

        TraceShadow.atCompletion
            (settings SelectShadow)
            root
            readings
            "run-8"
            (fun _ -> false)
            (Some [ "P|C|a" ])
            lines.Add

        do
            use traces = Store.Open(Path.Combine(root, "traces.db"))
            test <@ List.isEmpty (traces.ShadowRows "P") && List.isEmpty (traces.ShadowMisses "P") @>

        use shadow = Store.Open(Path.Combine(root, "shadow.db"))
        test <@ shadow.ShadowRows "P" |> List.map _.RunId = [ "run-8" ] @>
        test <@ shadow.ShadowMisses "P" = [ "run-8", "P|C|a" ] @>)

[<Fact>]
let ``two checkouts' runs count in one shadow store`` () =
    let shared =
        (FsHotWatch.TestRoots.TestRoot.freshDirectory "fshw-trace-shadow-shared").FullName

    try
        let sharedDb = Path.Combine(shared, "box", "shadow.db")

        let settings' =
            { settings SelectShadow with
                ShadowDbPath = Some sharedDb }

        for runId in [ "run-a"; "run-b" ] do
            withStore (fun root ->
                let lines = ResizeArray<string>()
                let readings = launch root SelectShadow lines
                TraceShadow.atCompletion settings' root readings runId (fun _ -> false) (Some []) lines.Add)

        use store = Store.Open sharedDb
        test <@ store.ShadowRows "P" |> List.map _.RunId = [ "run-a"; "run-b" ] @>
    finally
        Directory.Delete(shared, true)

[<Fact>]
let ``with no shadowDb the shadow store is the repository's box-wide one, outside the checkout`` () =
    withStore (fun root ->
        let path =
            TraceShadow.shadowStorePath
                { settings SelectShadow with
                    ShadowDbPath = None }
                root

        test
            <@
                path = Path.Combine(
                    FsHotWatch.FsHwPaths.sharedCacheHome (),
                    "cache",
                    "trace-shadow",
                    FsHotWatch.RepoIdentity.namespaceOf root,
                    "shadow.db"
                )
            @>

        test <@ not (path.StartsWith(root, StringComparison.Ordinal)) @>)

[<Fact>]
let ``a relative shadowDb is resolved against the checkout`` () =
    test <@ TraceShadow.shadowStorePath (settings SelectShadow) "/repo" = Path.Combine("/repo", "shadow.db") @>

// --- the row's measurement columns (AUTOMATION-975, plan Task 6) ------------------------

/// Record a trace run of P under `runId` and fingerprint `fp` in the checkout's trace store.
let private recordRun (root: string) (runId: string) (fp: string) (status: RunStatus) =
    use store = Store.Open(Path.Combine(root, "traces.db"))

    store.RecordRunWithoutTraces
        { RunId = runId
          TestProject = "P"
          TreeHash = "tree"
          EnvFingerprint = fp
          RecordedAt = DateTimeOffset.UtcNow
          Kind = PartialRun
          Status = status
          Reason = ""
          StatsJson = "{}" }

/// Launch, run `during` (what the run itself records), then complete; the stored row.
let private completedRowWith root runId ranInFull failed (during: unit -> unit) =
    let lines = ResizeArray<string>()
    let readings = launch root SelectShadow lines
    during ()
    TraceShadow.atCompletion (settings SelectShadow) root readings runId ranInFull failed lines.Add
    use store = Store.Open(Path.Combine(root, "shadow.db"))
    store.ShadowRows "P" |> List.exactlyOne

let private completedRow root runId ranInFull failed =
    completedRowWith root runId ranInFull failed ignore

[<Fact>]
let ``a project that ran in full stores a full-run row with the trace selection's recall`` () =
    withStore (fun root ->
        // The trace selection holds C.b and C.c; of the two failed tests it selected C.b.
        let row = completedRow root "run-f" (fun p -> p = "P") (Some [ "P|C|a"; "P|C|b" ])
        test <@ row.Mode = FullSuiteRun && row.TraceRecall = "1/2" @>
        test <@ row.RecordPolicy = "every-run" @>
        // Two of three tests have a complete trace: under 0.99, so not eligible.
        test <@ row.Eligible = Some false @>
        test <@ (row.StaticClassTests, row.TraceClassTests) = (3, 3) @>)

[<Fact>]
let ``an impact row does not measure recall, and a full run without a complete report cannot`` () =
    withStore (fun root ->
        let impact = completedRow root "run-i" (fun _ -> false) (Some [ "P|C|a" ])
        test <@ impact.Mode = ImpactRun && impact.TraceRecall = "n/a: impact run" @>)

    withStore (fun root ->
        let full = completedRow root "run-n" (fun _ -> true) None
        test <@ full.Mode = FullSuiteRun && full.TraceRecall = "n/a: no complete report" @>)

[<Fact>]
let ``the fingerprint outcome compares the traces shadow read with what the run recorded`` () =
    withStore (fun root ->
        let row =
            completedRowWith root "run-h" (fun _ -> false) (Some []) (fun () -> recordRun root "run-h" "E" Recorded)

        test <@ row.FingerprintOutcome = PredictionHit @>)

    withStore (fun root ->
        let row =
            completedRowWith root "run-u" (fun _ -> false) (Some []) (fun () -> recordRun root "run-u" "F" Recorded)

        // Shadow read E's traces while the run recorded under F: it trusted another environment.
        test <@ row.FingerprintOutcome = UnsafeMiss && row.ActualFingerprint = Some "F" @>)

    withStore (fun root ->
        let row =
            completedRowWith root "run-r" (fun _ -> false) (Some []) (fun () -> recordRun root "run-r" "F" Refused)

        test <@ row.FingerprintOutcome = NotTraced @>)

    withStore (fun root ->
        test <@ (completedRow root "run-none" (fun _ -> false) (Some [])).FingerprintOutcome = NotTraced @>)

[<Fact>]
let ``a completion reads ran-in-full projects and failed keys from the run, and nothing from an incomplete report`` () =
    let failure cls meth : OutstandingFailure =
        { Project = "P"
          Class = cls
          Method = meth
          File = "t.fs"
          Entry = FsHotWatch.ErrorLedger.ErrorEntry.error "boom" }

    let selection =
        Map
            [ "Full", ProjectInFull
              "Reused", ProjectInFull
              "Filtered", ProjectClasses(set [ "C" ])
              "NotRun", ProjectInFull ]

    let ranInFull, failedKeys =
        CompletionStages.shadowFacts
            selection
            (set [ "Full"; "Reused"; "Filtered" ])
            (set [ "Reused" ])
            (Ok [ failure (Some "C") (Some "a"); failure None None ])

    test <@ [ "Full"; "Reused"; "Filtered"; "NotRun"; "Absent" ] |> List.filter ranInFull = [ "Full" ] @>
    // A project-level red names no test, so it has no key.
    test <@ failedKeys = Some [ "P|C|a" ] @>

    let _, none =
        CompletionStages.shadowFacts selection Set.empty Set.empty (Error "a project timed out")

    test <@ none = None @>

[<Fact>]
let ``a row records the run's recording policy, and a checkout with no trace database is untraced`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launch root SelectShadow lines
        File.Delete(Path.Combine(root, "traces.db"))

        let fullRuns =
            { settings SelectShadow with
                Record = RecordFullRuns }

        TraceShadow.atCompletion fullRuns root readings "run-p" (fun _ -> false) (Some []) lines.Add
        use store = Store.Open(Path.Combine(root, "shadow.db"))
        let row = store.ShadowRows "P" |> List.exactlyOne
        test <@ row.RecordPolicy = "full-runs" && row.FingerprintOutcome = NotTraced @>)

// --- R6 and R7 at launch (AUTOMATION-975) -------------------------------------------------

[<Fact>]
let ``at launch a seed no probe represents selects what the static walk reaches, and the row names it`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let walked = ResizeArray<string list>()

        let fallbacks =
            { ShadowFallbacks.none with
                Seeds = [ "N.unprobed" ]
                StaticWalk =
                    fun seeds ->
                        walked.Add seeds
                        [ test' "C" "a" ] }

        let reading =
            readingsOf
                { launchOf root lines with
                    PinIndex = pinned (fun () -> indexWith fallbacks) }
            |> List.exactlyOne

        test <@ List.ofSeq walked = [ [ "N.unprobed" ] ] @>

        test <@ reading.Selection.Selected.["P|C|a"] = [ TraceSelect.StaticFallback TraceSelect.NotProbed ] @>

        // The static selection's test is no longer a static-only extra.
        test <@ reading.Comparison.StaticOnly.IsEmpty @>
        test <@ lines.[0].Contains "R6 1" @>
        TraceShadow.atCompletion (settings SelectShadow) root [ reading ] "run-6" (fun _ -> false) (Some []) lines.Add
        use store = Store.Open(Path.Combine(root, "shadow.db"))
        test <@ (store.ShadowRows "P" |> List.exactlyOne).FallbackSeeds = Map [ "N.unprobed", "not-probed" ] @>)

[<Fact>]
let ``fallback inputs that add nothing walk to nothing, select no file and index no file`` () =
    let none = ShadowFallbacks.none
    test <@ none.Seeds.IsEmpty && none.ChangedFiles.IsEmpty @>
    test <@ none.StaticWalk [ "N.f" ] |> List.isEmpty @>
    test <@ none.FileFallback [ "a.json" ] = Some [] @>
    test <@ not (none.IsIndexed "src/A.fs") && none.AttributesOf "N.f" |> List.isEmpty @>

// --- the fingerprint is predicted before the run (AUTOMATION-975, plan Task 3) ----------

let private launchPredicting root (predict: string -> Result<string, string>) (lines: ResizeArray<string>) =
    readingsOf
        { launchOf root lines with
            Projects = [ "P" ]
            Predict = predict }

[<Fact>]
let ``at launch shadow reads the traces of the predicted fingerprint, never the newest run's`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        // The newest recorded run is E's; the run about to start is predicted to record Z.
        let reading = launchPredicting root (fun _ -> Ok "Z") lines |> List.exactlyOne
        test <@ reading.Fingerprint = "Z" @>

        test
            <@
                reading.Selection.Selected = Map
                    [ "P|C|a", [ TraceSelect.NoTrace ]
                      "P|C|b", [ TraceSelect.NoTrace ]
                      "P|C|c", [ TraceSelect.NoTrace ] ]
            @>)

[<Fact>]
let ``a fingerprint that cannot be predicted reads no trace, and says why`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()

        let reading =
            launchPredicting root (fun _ -> Error "no build output under x") lines
            |> List.exactlyOne

        test <@ reading.Fingerprint = "" && reading.Selection.Selected.Count = 3 @>

        test
            <@
                lines
                |> Seq.exists (fun l -> l.Contains "fingerprint not predicted" && l.Contains "no build output under x")
            @>)

[<Fact>]
let ``a prediction the run then contradicts is a safe miss when nothing was stored under it`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launchPredicting root (fun _ -> Ok "Z") lines
        recordRun root "run-z" "E" Recorded
        TraceShadow.atCompletion (settings SelectShadow) root readings "run-z" (fun _ -> false) (Some []) lines.Add
        use store = Store.Open(Path.Combine(root, "shadow.db"))
        let row = store.ShadowRows "P" |> List.exactlyOne
        test <@ row.FingerprintOutcome = SafeMiss && row.EnvFingerprint = "Z" @>)

[<Fact>]
let ``a project's fingerprint is predicted from its build output, with its own DOTNET_ROOT and roll-forward first`` () =
    let root = (FsHotWatch.TestRoots.TestRoot.freshDirectory "fshw-predict").FullName

    try
        let projectDir = Path.Combine(root, "app")
        let out = Path.Combine(projectDir, "bin", "Debug", "net10.0")
        Directory.CreateDirectory out |> ignore
        File.WriteAllText(Path.Combine(out, "App.dll"), "")
        File.WriteAllText(Path.Combine(out, "App.deps.json"), "{}")

        File.WriteAllText(
            Path.Combine(out, "App.runtimeconfig.json"),
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}"""
        )

        // A fake dotnet root holding 8.0.1 and 9.0.0.
        let dotnet = Path.Combine(root, "dotnet")

        for v in [ "8.0.1"; "9.0.0" ] do
            Directory.CreateDirectory(Path.Combine(dotnet, "shared", "Microsoft.NETCore.App", v))
            |> ignore

        let target: ArtifactFreshness.RunnerTarget =
            { ProjectFile = None
              ProjectDir = projectDir
              AssemblyName = "App"
              BinDir = Path.Combine(projectDir, "bin", "Debug")
              Unlisted = None }

        let expected runtime =
            TestPrune.Trace.Fingerprint.ofEnvironment
                root
                []
                []
                (runtime,
                 TestPrune.Trace.Recorder.RuntimeIdentity.os (),
                 TestPrune.Trace.Recorder.RuntimeIdentity.arch ())
                (TestPrune.Trace.FingerprintPrediction.depsJsonSha256 "{}")
                SitesOnly
            |> TestPrune.Trace.Fingerprint.compute

        let predict env host =
            TraceShadow.predictFingerprint (settings SelectShadow) WeaveTestSites root (Some target) env host

        test <@ predict [ "DOTNET_ROOT", dotnet ] (fun () -> None) = Ok(expected ".NET 8.0.1") @>
        // The prediction's inputs are kept under it in the checkout's trace store (AUTOMATION-1497).
        using (Store.Open(Path.Combine(root, "traces.db"))) (fun traces ->
            test <@ (traces.FingerprintInputs(expected ".NET 8.0.1": string)).IsSome @>)


        test
            <@
                predict [ "DOTNET_ROOT", dotnet; "DOTNET_ROLL_FORWARD", "LatestMajor" ] (fun () -> None) = Ok(
                    expected ".NET 9.0.0"
                )
            @>

        // No DOTNET_ROOT of its own: the host's.
        test <@ predict [] (fun () -> Some dotnet) = Ok(expected ".NET 8.0.1") @>
        test <@ predict [] (fun () -> None) = Error "no-dotnet-root" @>

        // A trace store that cannot be written loses the kept inputs, never the prediction.
        let unwritable =
            { settings SelectShadow with
                DbPath = "app" }

        test
            <@
                TraceShadow.predictFingerprint
                    unwritable
                    WeaveTestSites
                    root
                    (Some target)
                    [ "DOTNET_ROOT", dotnet ]
                    (fun () -> None) = Ok(expected ".NET 8.0.1")
            @>

        test
            <@
                TraceShadow.predictFingerprint (settings SelectShadow) WeaveTestSites root None [] (fun () ->
                    Some dotnet) = Error "no-derivable-project"
            @>

        test <@ predict [ "DOTNET_ROOT", root ] (fun () -> None) |> Result.isError @>
    finally
        Directory.Delete(root, true)

[<Fact>]
let ``a fingerprint prediction miss names the inputs that differed`` () =
    // AUTOMATION-1497: the predicted and the recorded fingerprint's inputs are both in the
    // checkout's trace store, so the miss names its component through Fingerprint.diff.
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launchPredicting root (fun _ -> Ok "Z") lines
        recordRun root "run-z" "E" Recorded

        using (Store.Open(Path.Combine(root, "traces.db"))) (fun traces ->
            traces.RecordFingerprintInputs("Z", """{"deps":"d","runtime":".NET 8.0.1"}""")
            traces.RecordFingerprintInputs("E", """{"deps":"d","runtime":".NET 9.0.0"}"""))

        TraceShadow.atCompletion (settings SelectShadow) root readings "run-z" (fun _ -> false) (Some []) lines.Add

        test
            <@
                lines
                |> Seq.exists (fun l -> l.Contains "fingerprint prediction missed" && l.EndsWith "differs in: runtime")
            @>)

[<Fact>]
let ``a miss whose inputs were not kept says so, and a hit says nothing`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launchPredicting root (fun _ -> Ok "Z") lines
        recordRun root "run-z" "E" Recorded
        TraceShadow.atCompletion (settings SelectShadow) root readings "run-z" (fun _ -> false) (Some []) lines.Add

        test
            <@
                lines
                |> Seq.exists (fun l -> l.Contains "fingerprint prediction missed" && l.EndsWith "inputs not kept")
            @>

        let hitLines = ResizeArray<string>()
        let hit = launch root SelectShadow hitLines
        TraceShadow.atCompletion (settings SelectShadow) root hit "run-p" (fun _ -> false) (Some []) hitLines.Add
        test <@ not (hitLines |> Seq.exists (fun l -> l.Contains "fingerprint prediction missed")) @>)

[<Fact>]
let ``a run whose fingerprint was never predicted is no prediction miss`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launchPredicting root (fun _ -> Error "no build output") lines
        recordRun root "run-u" "E" Recorded
        TraceShadow.atCompletion (settings SelectShadow) root readings "run-u" (fun _ -> false) (Some []) lines.Add
        test <@ not (lines |> Seq.exists (fun l -> l.Contains "fingerprint prediction missed")) @>)

// --- the shadow is computed beside the run, from the launch's inputs (FSHW-177) ----------

/// A recorded run of P under `fingerprint` in which `C.a` executed `N.f`, unchanged since.
let private recordTraceOfA (root: string) (runId: string) (fingerprint: string) =
    use store = Store.Open(Path.Combine(root, "traces.db"))

    store.RecordRun(
        { RunId = runId
          TestProject = "P"
          TreeHash = "tree"
          EnvFingerprint = fingerprint
          RecordedAt = DateTimeOffset.UtcNow
          Kind = FullRun
          Status = Recorded
          Reason = ""
          StatsJson = "{}" },
        [ { Key = "T:a"
            Symbols = [ "N.f", "h1" ]
            Inputs = [] } ],
        [ { TestKey = "P|C|a"
            Status = Some Passed
            Reasons = []
            ScopeKeys = [ "T:a" ] } ]
    )

[<Fact>]
let ``a trace recorded after the launch is not read by that launch's shadow`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        use recorded = new ManualResetEventSlim(false)

        let computing =
            TraceShadow.atLaunch
                (ShadowWorker())
                { launchOf root lines with
                    Predict =
                        fun _ ->
                            recorded.Wait()
                            Ok "Z" }

        // The run records fingerprint Z while its shadow is still being computed.
        recordTraceOfA root "run-z" "Z"
        recorded.Set()

        let reading = computing.Value.Result |> List.exactlyOne
        test <@ reading.Selection.Selected.["P|C|a"] = [ TraceSelect.NoTrace ] @>

        // Positive control: a launch after the run reads what it recorded.
        let after =
            readingsOf
                { launchOf root lines with
                    Predict = fun _ -> Ok "Z" }
            |> List.exactlyOne

        test <@ not (after.Selection.Selected.ContainsKey "P|C|a") @>)

[<Fact>]
let ``a tree that moved before the inputs were hashed yields one log line and no reading`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()

        let readings =
            readingsOf
                { launchOf root lines with
                    TreeHolds = fun () -> false }

        test <@ readings.IsEmpty @>
        test <@ lines.Count = 1 && lines.[0].Contains "the tree moved after the launch" @>)

[<Fact>]
let ``a claimed file is judged by its content at the launch, not by a later edit`` () =
    withStore (fun root ->
        let file = Path.Combine(root, "data.txt")
        File.WriteAllText(file, "recorded")

        // Two projects whose one test read the same file, so its hash serves both.
        do
            use store = Store.Open(Path.Combine(root, "traces.db"))

            for project in [ "P"; "Q" ] do
                store.RecordRun(
                    { RunId = "read"
                      TestProject = project
                      TreeHash = "tree"
                      EnvFingerprint = "F"
                      RecordedAt = DateTimeOffset.UtcNow
                      Kind = FullRun
                      Status = Recorded
                      Reason = ""
                      StatsJson = "{}" },
                    [ { Key = "T:a"
                        Symbols = [ "N.f", "h1" ]
                        Inputs = [ "read", "data.txt", Fingerprint.hashFile root "data.txt" ] } ],
                    [ { TestKey = $"%s{project}|C|a"
                        Status = Some Passed
                        Reasons = []
                        ScopeKeys = [ "T:a" ] } ]
                )

        File.WriteAllText(file, "as launched")

        let index =
            { indexWith ShadowFallbacks.none with
                UniverseOf =
                    fun project ->
                        [ { test' "C" "a" with
                              TestProject = project } ] }

        let readings =
            readingsOf
                { launchOf root (ResizeArray<string>()) with
                    Predict = fun _ -> Ok "F"
                    // The index is read after the hashing: this edit comes too late to count.
                    PinIndex =
                        pinned (fun () ->
                            File.WriteAllText(file, "recorded")
                            index) }

        let selected = readings |> List.map (fun r -> r.Selection.Selected)
        let changed = [ TraceSelect.InputChanged("read", "data.txt") ]
        test <@ selected = [ Map [ "P|C|a", changed ]; Map [ "Q|C|a", changed ] ] @>)

[<Fact>]
let ``a launch whose projects have no recorded run never reads the index`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()

        let readings =
            readingsOf
                { launchOf root lines with
                    Projects = [ "Q" ]
                    PinIndex = pinned (fun () -> failwith "read") }

        test <@ readings.IsEmpty && lines.Count = 0 @>)

[<Fact>]
let ``while one shadow is being computed a second launch starts none, and says so`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let worker = ShadowWorker()
        use release = new ManualResetEventSlim(false)

        let first =
            TraceShadow.atLaunch
                worker
                { launchOf root lines with
                    Predict =
                        fun _ ->
                            release.Wait()
                            Ok "E" }

        let second = TraceShadow.atLaunch worker (launchOf root lines)
        let said = List.ofSeq lines
        release.Set()

        test <@ second.IsNone @>
        test <@ said.Length = 1 && said.[0].Contains "an earlier run is still being computed" @>
        test <@ first.Value.Result.Length = 1 @>
        // The worker is free again once the first is done.
        test <@ (TraceShadow.atLaunch worker (launchOf root lines)).Value.Result.Length = 1 @>)

[<Fact>]
let ``an index that cannot be pinned is one log line and no shadow`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()

        let started =
            TraceShadow.atLaunch
                (ShadowWorker())
                { launchOf root lines with
                    PinIndex = fun () -> failwith "locked" }

        test <@ started.IsNone @>

        test
            <@
                lines.Count = 1
                && lines.[0].StartsWith "trace-shadow: skipped"
                && lines.[0].Contains "locked"
            @>)

[<Fact>]
let ``an index that cannot be read is one log line and no reading`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()

        let readings =
            readingsOf
                { launchOf root lines with
                    PinIndex = pinned (fun () -> failwith "disk full") }

        test <@ readings.IsEmpty @>
        test <@ lines.Count = 1 && lines.[0].Contains "disk full" @>)

[<Fact>]
let ``a run that completes before its shadow is stored when the shadow is done`` () =
    withStore (fun root ->
        let lines = ResizeArray<string>()
        let readings = launch root SelectShadow lines
        let computing = TaskCompletionSource<ShadowReading list>()

        let storing =
            TraceShadow.storeWhenComputed
                (settings SelectShadow)
                root
                computing.Task
                "run-late"
                (fun _ -> false)
                (Some [])
                lines.Add

        test <@ not (File.Exists(Path.Combine(root, "shadow.db"))) @>
        computing.SetResult readings
        storing.Wait()

        use store = Store.Open(Path.Combine(root, "shadow.db"))
        test <@ store.ShadowRows "P" |> List.map _.RunId = [ "run-late" ] @>)

[<Fact>]
let ``a pinned index answers as it was when it was pinned, and leaves no copy`` () =
    withStore (fun root ->
        let dbPath = Path.Combine(root, "index.db")
        let db = Database.create dbPath
        PendingQueueHelpers.seedCoveredSymbol db "Lib.before" "src/Before.fs" "P" "P.BeforeTests" "covers before"
        db.RebuildProjects([], fileKeys = [ "src/Before.fs", "key" ])
        // A copy an earlier daemon left behind is replaced, not read.
        File.WriteAllText(ShadowIndexSnapshot.copyPathOf dbPath, "left behind")

        do
            use pinned = ShadowIndexSnapshot.pin db [ "Lib.before" ] [ "src/Before.fs" ]
            PendingQueueHelpers.seedCoveredSymbol db "Lib.after" "src/After.fs" "P" "P.AfterTests" "covers after"
            let index = pinned.Read()

            test
                <@
                    index.Versions.ContainsKey "Lib.before"
                    && not (index.Versions.ContainsKey "Lib.after")
                @>

            test <@ index.UniverseOf "P" |> List.map _.TestClass = [ "P.BeforeTests" ] @>

            test
                <@
                    index.Fallbacks.Seeds = [ "Lib.before" ]
                    && index.Fallbacks.ChangedFiles = [ "src/Before.fs" ]
                @>

            test <@ index.Fallbacks.StaticWalk [ "Lib.before" ] |> List.map _.TestClass = [ "P.BeforeTests" ] @>
            test <@ index.Fallbacks.IsIndexed "src/Before.fs" @>
            test <@ not (index.Fallbacks.IsIndexed "src/Other.fs") @>
            test <@ index.Fallbacks.AttributesOf "Lib.before" |> List.isEmpty @>
            test <@ index.Fallbacks.FileFallback [ "src/App.fsproj" ] = None @>
            test <@ index.Fallbacks.FileFallback [ "src/notes.txt" ] = Some [] @>

        // Positive control: the live index did move.
        test <@ db.GetAllSymbolNames() |> Seq.contains "Lib.after" @>
        test <@ Directory.GetFiles(root, "index.db.trace-shadow*") |> Array.isEmpty @>)

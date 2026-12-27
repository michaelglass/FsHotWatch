/// Publishing a green to the evidence store is the one outcome that has to be earned:
/// every way a run can fall short of "this project ran in full, every test passed first
/// time, every graded artifact exists, and the tree held still" must publish nothing.
module FsHotWatch.Tests.TestEvidenceProducerTests

open System
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.TestPrune

let private key (closure: string) =
    Ok(TestEvidenceKey.ofLabels [ "closure", closure ]): Result<TestEvidenceKey.Key, string>

let private report (rows: string list) (failed: int) =
    let passed = rows.Length - failed
    let body = String.concat "," rows

    "{\"results\":{\"summary\":{\"tests\":"
    + string rows.Length
    + ",\"passed\":"
    + string passed
    + ",\"failed\":"
    + string failed
    + ",\"pending\":0,\"skipped\":0,\"other\":0},\"tests\":["
    + body
    + "]}}"

let private cleanReport =
    report [ """{"name":"a","status":"passed"}"""; """{"name":"b","status":"passed"}""" ] 0

let private green: TestEvidenceRun.ProducedRun =
    { Project = "T"
      Result = TestsPassed("", false, TimeSpan.FromSeconds 3.0)
      Report = Some cleanReport
      CoverageRequired = false
      Coverage = None }

let private refused (launch: Result<TestEvidenceKey.Key, string>) completion (run: TestEvidenceRun.ProducedRun) =
    match TestEvidenceRun.qualifies (Some launch) (Some completion) run with
    | Ok _ -> None
    | Error why -> Some why

[<Fact>]
let ``a full green run with a clean report and a still tree qualifies`` () =
    test <@ refused (key "c") (key "c") green = None @>

[<Fact>]
let ``a failed run publishes nothing`` () =
    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    Result = TestsFailed("", false, TimeSpan.Zero) } = Some "the run failed"
        @>

[<Fact>]
let ``an impact-filtered run publishes nothing`` () =
    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    Result = TestsPassed("", true, TimeSpan.Zero) } = Some "the run was filtered"
        @>

[<Fact>]
let ``a timed-out or aborted run publishes nothing`` () =
    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    Result = TestsTimedOut("", TimeSpan.FromSeconds 1.0, false, TimeSpan.Zero) } = Some
                "the run timed out"
        @>

    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    Result = TestsErrored(HostAbort.NotUsable "exit 7") } = Some "the run verified nothing"
        @>

    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    Result = TestsDeferred "apphost" } = Some "the run verified nothing"
        @>

[<Fact>]
let ``a test that passed only on retry publishes nothing`` () =
    let retried =
        report
            [ """{"name":"a","status":"passed","retries":1}"""
              """{"name":"b","status":"passed"}""" ]
            0

    let flaky =
        report
            [ """{"name":"a","status":"passed","flaky":true}"""
              """{"name":"b","status":"passed"}""" ]
            0

    test <@ refused (key "c") (key "c") { green with Report = Some retried } = Some "a test passed only on retry" @>
    test <@ refused (key "c") (key "c") { green with Report = Some flaky } = Some "a test passed only on retry" @>

[<Fact>]
let ``a tree edited mid-run publishes nothing`` () =
    test <@ refused (key "c") (key "d") green = Some "the tree moved during the run" @>

[<Fact>]
let ``a run that cannot be keyed publishes nothing`` () =
    test <@ refused (Error "options unknown") (key "c") green = Some "no key: options unknown" @>

    test <@ TestEvidenceRun.qualifies None (Some(key "c")) green |> Result.isError @>

[<Fact>]
let ``a coverage-graded project with no coverage report publishes nothing`` () =
    test
        <@ refused (key "c") (key "c") { green with CoverageRequired = true } = Some "its coverage report is missing" @>

    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    CoverageRequired = true
                    Coverage = Some "/r/cov.xml" } = None
        @>

[<Fact>]
let ``a missing, failing, empty or unreadable report publishes nothing`` () =
    test <@ refused (key "c") (key "c") { green with Report = None } = Some "no CTRF report" @>

    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    Report = Some(report [ """{"name":"a","status":"failed"}""" ] 1) } = Some
                "the CTRF report counts failures"
        @>

    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    Report = Some(report [] 0) } = Some "the CTRF report counts no tests"
        @>

    test
        <@
            refused (key "c") (key "c") { green with Report = Some "{" }
            |> Option.exists (fun why -> why.StartsWith "the CTRF report is not verdict evidence")
        @>

[<Fact>]
let ``the closure of a project follows references transitively and excludes itself`` () =
    let refs = Map.ofList [ "T", [ "A"; "B" ]; "A", [ "C" ]; "B", [ "C" ]; "C", [] ]

    test <@ TestEvidenceRun.closureOf (fun p -> Map.tryFind p refs |> Option.defaultValue []) "T" = [ "A"; "B"; "C" ] @>

let private storeEntry (k: TestEvidenceKey.Key) : TestEvidenceStore.Entry =
    { Key = k.Value
      Project = "tests/T/T.fsproj"
      KeyInputs = k.Labels
      Producer =
        { Worktree = "/work/a"
          RunId = "r1"
          TreeHash = "t"
          ProducerHash = "p"
          EarnedAt = DateTimeOffset(2026, 10, 16, 0, 0, 0, TimeSpan.Zero) }
      Summary =
        { Tests = 2
          Passed = 2
          Failed = 0
          Skipped = 0
          DurationMs = 0L }
      Report = "[1]"
      Coverage = None }

[<Fact>]
let ``a reuse holds only while its key holds, and a withdrawn one names what moved`` () =
    let atLaunch = TestEvidenceKey.ofLabels [ "closure", "c"; "shared", "s" ]
    let moved = TestEvidenceKey.ofLabels [ "closure", "c2"; "shared", "s" ]

    let reused =
        Map.ofList
            [ "Held", storeEntry atLaunch
              "Moved", storeEntry atLaunch
              "Unkeyable", storeEntry atLaunch
              "Missing", storeEntry atLaunch ]

    let held, withdrawn =
        TestEvidenceRun.recheck
            reused
            (Map.ofList [ "Held", Ok atLaunch; "Moved", Ok moved; "Unkeyable", Error "options unknown" ])

    test <@ held |> Map.keys |> List.ofSeq = [ "Held" ] @>

    test
        <@
            withdrawn = [ "Missing", [ "not keyed" ]
                          "Moved", [ "closure" ]
                          "Unkeyable", [ "options unknown" ] ]
        @>

let private wiring (store: TestEvidenceStore.Store) (toolchain: Lazy<string>) : TestEvidenceRun.Wiring =
    { Store = store
      Configs = Map.empty
      Toolchain = toolchain
      Loaded = TestEvidenceKey.LoadedEnvironment.empty
      ProducerHash = "p"
      ExcludePatterns = []
      Outcomes = None }

let private tempStore (dir: string) =
    TestEvidenceStore.Store(
        { Root = IO.Path.Combine(dir, "store")
          Ttl = TimeSpan.FromHours 1.0
          MaxBytes = 1_000_000L
          Now = fun () -> DateTimeOffset.UtcNow
          Log = ignore }
    )

[<Fact>]
let ``a plan over no candidates walks nothing and looks nothing up`` () =
    FsHotWatch.Tests.TestHelpers.withTempDir "evplan-empty" (fun dir ->
        let store = tempStore dir

        let plan =
            TestEvidenceRun.plan
                (wiring store (lazy "t"))
                dir
                (fun _ -> Some "o")
                []
                (fun _ -> true)
                EvidenceTaken.AnyGreen

        test <@ plan.Lookups = 0 && plan.BytesHashed = 0L && Map.isEmpty plan.LaunchKeys @>
        test <@ store.Lookups = 0 @>)

[<Fact>]
let ``a plan whose walk fails keys nobody and launches everybody`` () =
    FsHotWatch.Tests.TestHelpers.withTempDir "evplan-throws" (fun dir ->
        let store = tempStore dir

        let candidate: TestEvidenceRun.Candidate =
            { Project = "T"
              ProjectFile = IO.Path.Combine(dir, "tests/T/T.fsproj")
              Closure = []
              TestConfig = "{}" }

        let plan =
            TestEvidenceRun.plan
                (wiring store (lazy (failwith "no toolchain")))
                dir
                (fun _ -> Some "o")
                [ candidate ]
                (fun _ -> true)
                EvidenceTaken.AnyGreen

        test <@ Map.isEmpty plan.Reused @>
        test <@ plan.Lookups = 0 @>

        test
            <@
                plan.Misses
                |> Map.tryFind "T"
                |> Option.exists (fun why -> why.StartsWith "no key: could not key the tree")
            @>)

[<Fact>]
let ``retries are read from every shape a report can take, and doubt counts as a retry`` () =
    let rows (body: string) =
        "{\"results\":{\"tests\":[" + body + "]}}"

    test <@ not (TestEvidenceRun.anyRetried (rows """{"retries":0,"flaky":false}""")) @>
    test <@ not (TestEvidenceRun.anyRetried "{\"tests\":[{\"status\":\"passed\"}]}") @>
    test <@ TestEvidenceRun.anyRetried (rows """{"retries":"x"}""") @>
    test <@ TestEvidenceRun.anyRetried (rows """{"retries":{}}""") @>
    test <@ TestEvidenceRun.anyRetried (rows """{"flaky":"yes"}""") @>
    test <@ TestEvidenceRun.anyRetried (rows """{"flaky":[]}""") @>
    test <@ TestEvidenceRun.anyRetried (rows "7") @>
    test <@ TestEvidenceRun.anyRetried "{\"results\":{}}" @>
    test <@ TestEvidenceRun.anyRetried "[]" @>
    test <@ TestEvidenceRun.anyRetried "{" @>

[<Fact>]
let ``reading and deleting tolerate what cannot be read or deleted`` () =
    FsHotWatch.Tests.TestHelpers.withTempDir "evrun-files" (fun dir ->
        let file = IO.Path.Combine(dir, "a.txt")
        test <@ TestEvidenceRun.readIfPresent file = None @>
        TestEvidenceRun.deleteQuietly file
        IO.File.WriteAllText(file, "x")
        test <@ TestEvidenceRun.readIfPresent file = Some "x" @>

        if not (OperatingSystem.IsWindows()) then
            IO.File.SetUnixFileMode(file, IO.UnixFileMode.None)
            IO.File.SetUnixFileMode(dir, IO.UnixFileMode.UserRead ||| IO.UnixFileMode.UserExecute)

            try
                test <@ TestEvidenceRun.readIfPresent file = None @>
                TestEvidenceRun.deleteQuietly file
                test <@ IO.File.Exists file @>
            finally
                IO.File.SetUnixFileMode(
                    dir,
                    IO.UnixFileMode.UserRead
                    ||| IO.UnixFileMode.UserWrite
                    ||| IO.UnixFileMode.UserExecute
                )

                IO.File.SetUnixFileMode(file, IO.UnixFileMode.UserRead ||| IO.UnixFileMode.UserWrite))

[<Fact>]
let ``an entry names its project relatively and carries the run's own numbers`` () =
    FsHotWatch.Tests.TestHelpers.withTempDir "evrun-entry" (fun dir ->
        let candidate: TestEvidenceRun.Candidate =
            { Project = "T"
              ProjectFile = IO.Path.Combine(dir, "tests", "T", "T.fsproj")
              Closure = []
              TestConfig = "{}" }

        let k = TestEvidenceKey.ofLabels [ "closure", "c" ]
        let producer = (storeEntry k).Producer
        let coverage = IO.Path.Combine(dir, "T.xml")
        IO.File.WriteAllText(coverage, $"<source>%s{dir}/src</source>")

        let entryOf run =
            match TestEvidenceRun.entryOf dir candidate k producer run with
            | Ok entry -> entry
            | Error why -> failwith why

        let entry = entryOf { green with Coverage = Some coverage }
        test <@ entry.Project = "tests/T/T.fsproj" @>

        test
            <@
                entry.Summary.Tests = 2
                && entry.Summary.Passed = 2
                && entry.Summary.DurationMs = 3000L
            @>

        test <@ entry.Coverage |> Option.map _.Path = Some "T.xml" @>
        let rebound = IO.Path.Combine(dir, "rebound.xml")
        TestEvidenceStore.PackedReport.writeTo "/work/b" rebound entry.Coverage.Value.Content
        test <@ IO.File.ReadAllText rebound = "<source>/work/b/src</source>" @>

        let noRun =
            entryOf
                { green with
                    Result = TestsErrored(HostAbort.NotUsable "x")
                    Report = None }

        test <@ noRun.Summary.Tests = 0 && noRun.Summary.DurationMs = 0L && noRun.Report = "" @>)

[<Fact>]
let ``a run whose coverage report cannot be read makes no entry, naming the report`` () =
    FsHotWatch.Tests.TestHelpers.withTempDir "evrun-unreadable" (fun dir ->
        let candidate: TestEvidenceRun.Candidate =
            { Project = "T"
              ProjectFile = IO.Path.Combine(dir, "T.fsproj")
              Closure = []
              TestConfig = "{}" }

        let k = TestEvidenceKey.ofLabels [ "closure", "c" ]

        let whyNot path =
            match
                TestEvidenceRun.entryOf dir candidate k (storeEntry k).Producer { green with Coverage = Some path }
            with
            | Ok _ -> "an entry"
            | Error why -> why

        // Gone since the run wrote it, and a directory, which no process can read as a file.
        for path in [ IO.Path.Combine(dir, "gone.xml"); dir ] do
            let why = whyNot path
            test <@ why.StartsWith("its coverage report cannot be read: ", StringComparison.Ordinal) @>)

[<Fact>]
let ``a stored report that is not an object is filed as it was stored`` () =
    let k = TestEvidenceKey.ofLabels [ "closure", "c" ]
    test <@ TestEvidenceRun.reusedReport "/work/b" (storeEntry k) = "[1]" @>

[<Fact>]
let ``a key that could not be named at launch or completion publishes nothing`` () =
    test <@ refused (key "c") (Error "options unknown") green = Some "no key: options unknown" @>
    test <@ TestEvidenceRun.qualifies None None green = Error "no key" @>

[<Fact>]
let ``a run that matched nothing, or a key lost by completion, publishes nothing`` () =
    test
        <@
            refused
                (key "c")
                (key "c")
                { green with
                    Result = TestsNoMatch("", TimeSpan.Zero) } = Some "the run verified nothing"
        @>

    test <@ TestEvidenceRun.qualifies (Some(key "c")) None green = Error "no key" @>

[<Fact>]
let ``the canonical config writes every field in full, however long`` () =
    let config (last: string) : FsHotWatch.TestPrune.PluginTypes.TestConfig =
        { Project = "T"
          Command = "dotnet"
          Args = "run"
          Group = "default"
          Environment = [ for i in 1..250 -> $"V%d{i}", (if i = 250 then last else "x") ]
          FilterTemplate = Some "--filter-class {classes}"
          ClassJoin = " "
          TimeoutSec = Some 30
          ReportVerificationFormat = FsHotWatch.TestPrune.PluginTypes.Ctrf
          Starvation = None
          CheckSkip = None
          NameHungTests = false
          Weight = 1.0
          AlwaysClasses = [] }

    let a = FsHotWatch.TestPrune.PluginTypes.canonicalTestConfig (config "a")
    let b = FsHotWatch.TestPrune.PluginTypes.canonicalTestConfig (config "b")
    test <@ a <> b @>
    test <@ a.Contains "V250" @>

    let bare =
        FsHotWatch.TestPrune.PluginTypes.canonicalTestConfig
            { config "a" with
                FilterTemplate = None
                TimeoutSec = None }

    test <@ bare.Contains "\"filterTemplate\":null" && bare.Contains "\"timeoutSec\":null" @>

    // `nameHungTests` gives the host xUnit's long-running monitor, which holds a pool thread,
    // so a green earned under it is a different claim (AUTOMATION-1353). Off, it is not
    // written, so every key earned before the option existed is unchanged.
    let named =
        FsHotWatch.TestPrune.PluginTypes.canonicalTestConfig
            { config "a" with
                NameHungTests = true
                Weight = 1.0 }

    test <@ named <> a && named.Contains "\"nameHungTests\":true" @>
    test <@ not (a.Contains "nameHungTests") @>

    // `weight` decides when a host is admitted, never what it runs: it is no part of the key
    // (AUTOMATION-1299, ADR-053).
    test <@ FsHotWatch.TestPrune.PluginTypes.canonicalTestConfig { config "a" with Weight = 3.0 } = a @>

[<Fact>]
let ``every launched project that publishes nothing is named once with the reason it was withheld`` () =
    // AUTOMATION-1511: the reason a green was not published was logged at debug, so a
    // daemon log at the default level could not say why a project never got evidence.
    FsHotWatch.Tests.TestHelpers.withTempDir "evwithheld" (fun dir ->
        let store =
            TestEvidenceStore.Store(
                { Root = IO.Path.Combine(dir, "store")
                  Ttl = TimeSpan.FromHours 72.0
                  MaxBytes = 64L * 1024L * 1024L
                  Now = fun () -> DateTimeOffset.UtcNow
                  Log = ignore }
            )

        let candidate name : TestEvidenceRun.Candidate =
            { Project = name
              ProjectFile = IO.Path.Combine(dir, "tests", name, name + ".fsproj")
              Closure = []
              TestConfig = "{}" }

        let candidates =
            [ "Filtered"; "Green"; "Missing"; "Moved"; "Rerun" ] |> List.map candidate

        let plan: TestEvidenceRun.Plan =
            { Wiring =
                { Store = store
                  Configs = Map.empty
                  Toolchain = lazy "t"
                  Loaded = TestEvidenceKey.LoadedEnvironment.empty
                  ProducerHash = "p"
                  ExcludePatterns = []
                  Outcomes = None }
              OptionsHash = fun _ -> Some "o"
              Candidates = candidates
              LaunchKeys = candidates |> List.map (fun c -> c.Project, key "c") |> Map.ofList
              Reused = Map.empty
              Misses = Map.empty
              Lookups = 0
              BytesHashed = 0L }

        let reconciled: TestEvidenceRun.Reconciled =
            { Keys =
                candidates
                |> List.map (fun c -> c.Project, (if c.Project = "Moved" then key "d" else key "c"))
                |> Map.ofList
              Held = Map.empty
              Withdrawn = [] }

        let runOf (c: TestEvidenceRun.Candidate) : Result<TestEvidenceRun.Judged, string> =
            match c.Project with
            | "Missing" -> Error "it has no result in this run"
            | "Rerun" -> Ok(TestEvidenceRun.Judged.RerunUnderStarvation { green with Project = c.Project })
            | "Filtered" ->
                Ok(
                    TestEvidenceRun.Judged.Fresh
                        { green with
                            Project = c.Project
                            Result = TestsPassed("", true, TimeSpan.Zero) }
                )
            | _ -> Ok(TestEvidenceRun.Judged.Fresh { green with Project = c.Project })

        let producer: TestEvidenceStore.Producer =
            { Worktree = dir
              RunId = "r"
              TreeHash = "t"
              ProducerHash = "p"
              EarnedAt = DateTimeOffset.UtcNow }

        let published = TestEvidenceRun.publish plan dir reconciled Map.empty runOf producer

        test <@ published.Written = 1 @>

        test
            <@
                TestEvidenceRun.withheldLines published = [ "Filtered: no test evidence written — the run was filtered"
                                                            "Missing: no test evidence written — it has no result in this run"
                                                            "Moved: no test evidence written — the tree moved during the run"
                                                            "Rerun: no test evidence written — its green was earned on a re-run under starvation" ]
            @>)

[<Fact>]
let ``a project with no result has no run to judge, and a starvation re-run's result is judged as one`` () =
    let produce (result: TestResult) = { green with Result = result }
    let passed = TestsPassed("", false, TimeSpan.Zero)

    test <@ TestEvidenceRun.producedRunOf None false produce = Error "it has no result in this run" @>

    test
        <@
            TestEvidenceRun.producedRunOf (Some passed) true produce = Ok(
                TestEvidenceRun.Judged.RerunUnderStarvation(produce passed)
            )
        @>

    test
        <@ TestEvidenceRun.producedRunOf (Some passed) false produce = Ok(TestEvidenceRun.Judged.Fresh(produce passed)) @>

/// AUTOMATION-1444: on 2026-11-27 a full run of Intelligence.Tests.Unit failed 5 tests and filed
/// that fail at its K_P (17:46). The next check re-ran the project under starvation, and the
/// re-run passed 11662/0, so today graded the check green. But a starvation re-run filed nothing
/// in the outcome store, so the older fail stayed the newest record at the K_P and the lookup
/// read red. A re-run's result is a true outcome over the same bytes: it is filed there (the
/// evidence store, which cannot say "second attempt", still gets nothing).
[<Fact>]
let ``a starvation re-run's pass is filed at the K_P after an earlier full fail, and clears it`` () =
    FsHotWatch.Tests.TestHelpers.withTempDir "evrerunkp" (fun dir ->
        let store =
            TestEvidenceStore.Store(
                { Root = IO.Path.Combine(dir, "store")
                  Ttl = TimeSpan.FromHours 72.0
                  MaxBytes = 64L * 1024L * 1024L
                  Now = fun () -> DateTimeOffset.UtcNow
                  Log = ignore }
            )

        let outcomes =
            OutcomeStore.Store(
                { Root = IO.Path.Combine(dir, "outcomes")
                  Ttl = TimeSpan.FromDays 14.0
                  MaxBytes = 100_000_000L
                  Log = ignore }
            )

        let candidate: TestEvidenceRun.Candidate =
            { Project = "T"
              ProjectFile = IO.Path.Combine(dir, "tests", "T", "T.fsproj")
              Closure = []
              TestConfig = "{}" }

        let kp =
            match key "c" with
            | Ok k -> k
            | Error e -> failwith e

        let plan: TestEvidenceRun.Plan =
            { Wiring =
                { Store = store
                  Configs = Map.empty
                  Toolchain = lazy "t"
                  Loaded = TestEvidenceKey.LoadedEnvironment.empty
                  ProducerHash = "p"
                  ExcludePatterns = []
                  Outcomes = Some(FsHotWatch.OutcomeStore.Wired.disk outcomes ignore) }
              OptionsHash = fun _ -> Some "o"
              Candidates = [ candidate ]
              LaunchKeys = Map.ofList [ "T", Ok kp ]
              Reused = Map.empty
              Misses = Map.empty
              Lookups = 0
              BytesHashed = 0L }

        let reconciled: TestEvidenceRun.Reconciled =
            { Keys = Map.ofList [ "T", Ok kp ]
              Held = Map.empty
              Withdrawn = [] }

        let producerAt (run: string) (at: DateTimeOffset) : TestEvidenceStore.Producer =
            { Worktree = dir
              RunId = run
              TreeHash = "t"
              ProducerHash = "p"
              EarnedAt = at }

        let t0 = DateTimeOffset.UtcNow.AddMinutes -40.0

        let failed =
            { green with
                Result = TestsFailed("", false, TimeSpan.Zero) }

        // The earlier check: a full run fails at the K_P.
        TestEvidenceRun.publish
            plan
            dir
            reconciled
            Map.empty
            (fun _ -> Ok(TestEvidenceRun.Judged.Fresh failed))
            (producerAt "fb33" t0)
        |> ignore

        // Positive control: that fail stands, and refuses reuse of a green earned before it.
        let earlierGreen = t0.AddMinutes -5.0
        let refusedBefore = TestEvidenceRun.reuseRefusal (Some outcomes) kp earlierGreen
        test <@ refusedBefore.IsSome @>

        // The later check: the project's result came from a starvation re-run that passed.
        let published =
            TestEvidenceRun.publish
                plan
                dir
                reconciled
                Map.empty
                (fun _ -> Ok(TestEvidenceRun.Judged.RerunUnderStarvation green))
                (producerAt "ea26" (t0.AddMinutes 40.0))

        let full = TestEvidenceRun.testActionKey kp "full"
        let newest = outcomes.Lookup full |> Option.map _.Outcome
        test <@ newest = Some OutcomeStore.Outcome.Pass @>
        let refusedAfter = TestEvidenceRun.reuseRefusal (Some outcomes) kp earlierGreen
        test <@ refusedAfter = None @>

        // No evidence for a second attempt.
        test <@ published.Written = 0 @>

        test
            <@
                TestEvidenceRun.withheldLines published = [ "T: no test evidence written — its green was earned on a re-run under starvation" ]
            @>)

[<Fact>]
let ``a green the store cannot file is withheld, naming the store`` () =
    FsHotWatch.Tests.TestHelpers.withTempDir "evunfiled" (fun dir ->
        // The store's root is a file, so no entry can be written under it.
        let root = IO.Path.Combine(dir, "store")
        IO.File.WriteAllText(root, "")

        let store =
            TestEvidenceStore.Store(
                { Root = root
                  Ttl = TimeSpan.FromHours 72.0
                  MaxBytes = 64L * 1024L * 1024L
                  Now = fun () -> DateTimeOffset.UtcNow
                  Log = ignore }
            )

        let candidate: TestEvidenceRun.Candidate =
            { Project = "Green"
              ProjectFile = IO.Path.Combine(dir, "tests", "Green", "Green.fsproj")
              Closure = []
              TestConfig = "{}" }

        let plan: TestEvidenceRun.Plan =
            { Wiring =
                { Store = store
                  Configs = Map.empty
                  Toolchain = lazy "t"
                  Loaded = TestEvidenceKey.LoadedEnvironment.empty
                  ProducerHash = "p"
                  ExcludePatterns = []
                  Outcomes = None }
              OptionsHash = fun _ -> Some "o"
              Candidates = [ candidate ]
              LaunchKeys = Map.ofList [ "Green", key "c" ]
              Reused = Map.empty
              Misses = Map.empty
              Lookups = 0
              BytesHashed = 0L }

        let reconciled: TestEvidenceRun.Reconciled =
            { Keys = Map.ofList [ "Green", key "c" ]
              Held = Map.empty
              Withdrawn = [] }

        let producer: TestEvidenceStore.Producer =
            { Worktree = dir
              RunId = "r"
              TreeHash = "t"
              ProducerHash = "p"
              EarnedAt = DateTimeOffset.UtcNow }

        let published =
            TestEvidenceRun.publish
                plan
                dir
                reconciled
                Map.empty
                (fun _ -> Ok(TestEvidenceRun.Judged.Fresh green))
                producer

        test <@ published.Written = 0 @>
        test <@ published.Withheld = [ "Green", "the evidence store did not file it" ] @>)

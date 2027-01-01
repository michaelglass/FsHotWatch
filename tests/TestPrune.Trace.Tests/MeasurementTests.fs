/// The process-driving measurements, run against the FxTests fixture: each test prepares
/// its own scratch copy of the fixture's build output and launches the real apphosts.
module TestPrune.Trace.Tests.MeasurementTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open TestPrune.Trace
open TestPrune.Trace.Model
open TestPrune.Trace.Tests

let private request projectDir : TraceSession.PrepareRequest =
    { RepoRoot = Fixtures.repoRoot
      ProjectDir = projectDir
      AssemblyName = "FxTests"
      TestProject = "FxTests"
      WeaveTests = SitesOnly
      RunDir = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tp-measure").FullName
      VerifyTimeout = TimeSpan.FromMinutes 2.0
      HostEnvironment = Fingerprint.processEnvironment () }

let private withScratch (f: TraceSession.PrepareRequest -> unit) =
    let projectDir = ShadowBinTests.scratchProject ()

    try
        f (request projectDir)
    finally
        ShadowBinTests.deleteProject projectDir

let private ok (r: Result<'a, string>) = r |> Result.defaultWith failwith

let private timeout = TimeSpan.FromMinutes 5.0

let private noBuildOutput () =
    request ((FsHotWatch.TestRoots.TestRoot.freshDirectory "tp-measure-none").FullName)

[<Fact>]
let ``getrusage sees a child's CPU`` () =
    let struct (before, _) = Rusage.children ()

    Launch.run "/bin/sh" [ "-c"; "i=0; while [ $i -lt 200000 ]; do i=$((i+1)); done" ] [] "/" timeout
    |> ignore

    let struct (after, rss) = Rusage.children ()
    test <@ after > before && rss > 0L @>

[<Fact>]
let ``a getrusage that fails before a launch launches nothing, and after one is an error too`` () =
    let marker = FsHotWatch.TestRoots.TestRoot.freshPath "tp-measure"

    let launch read =
        Overhead.measure read false "/bin/sh" [ "-c"; $"touch '%s{marker}'" ] [] "/" timeout

    let failing () : struct (TimeSpan * int64) = invalidOp "getrusage failed (errno 38)"

    let expected: Result<Overhead.Sample, string> =
        Error "cannot measure CPU overhead: getrusage failed: getrusage failed (errno 38)"

    test <@ launch failing = expected && not (File.Exists marker) @>

    let reads = ref 0

    let secondFails () =
        reads.Value <- reads.Value + 1

        if reads.Value = 1 then
            struct (TimeSpan.Zero, 0L)
        else
            failing ()

    try
        test <@ launch secondFails = expected && File.Exists marker @>
    finally
        File.Delete marker

[<Fact>]
let ``a sample that exits nonzero keeps its output, and the overhead table prints it`` () =
    let noCpu () = struct (TimeSpan.Zero, 0L)

    let launch traced script =
        Overhead.measure noCpu traced "/bin/sh" [ "-c"; script ] [] "/" timeout |> ok

    let failing = launch true "echo 'failed N.C.t'; echo boom >&2; exit 2"
    let passing = launch false "echo fine"

    test <@ failing.ExitCode = 2 && failing.Output = "failed N.C.t\nboom\n" @>
    // A passing launch's output says nothing the report needs.
    test <@ passing.ExitCode = 0 && passing.Output = "" @>

    let text = Overhead.render (Overhead.summarize [ passing; failing ])

    test
        <@
            text.EndsWith(
                String.concat
                    "\n"
                    [ $"  sample untraced  0 ms  wall %.0f{passing.Wall.TotalMilliseconds} ms  live 0  exit 0"
                      $"  sample traced    0 ms  wall %.0f{failing.Wall.TotalMilliseconds} ms  live 0  exit 2"
                      "    output ends:"
                      "      failed N.C.t"
                      "      boom"
                      "" ]
            )
        @>

[<Fact>]
let ``the isolation audit finds no id attributed in parallel that the test does not run alone`` () =
    withScratch (fun req ->
        let report = Audit.run req [] 1.0 7 timeout |> ok
        test <@ report.Sampled = 23 @>
        test <@ report.ExtraTotal = 0 @>

        test
            <@
                report.Tests
                |> List.forall (fun t -> t.IsolatedFound && t.IsolationError.IsNone)
            @>
        // Rows whose names hold a filter wildcard, parentheses and quotes are each run alone.
        test
            <@
                report.Tests
                |> List.filter (fun t -> t.Display.Contains "b theory row names")
                |> List.map (fun t -> t.Display.Contains "*") = [ true; true ]
            @>

        test <@ report.Incomplete = Map [ "child-process-untraced:echo", 1 ] @>
        test <@ Audit.passes report @>)

[<Fact>]
let ``under a full weave, every initializer a test misses in parallel is one it inherits there`` () =
    // RootedA's and RootedB's initializers need SuiteRoot's. Alone, each runs it inside its
    // own; in parallel at most one does, and the other must inherit it.
    withScratch (fun req ->
        let report = Audit.run { req with WeaveTests = Full } [] 1.0 7 timeout |> ok
        test <@ report.Tests |> List.collect (fun t -> t.UncoveredInit) |> List.isEmpty @>
        test <@ Audit.passes report @>)

[<Fact>]
let ``a sampled test the isolated run cannot select is an audit error`` () =
    withScratch (fun req ->
        let launch = TraceSession.prepareProject req |> ok
        let dir name = Path.Combine(req.RunDir, name)

        let parallelIds =
            Map
                [ "No.Such.test",
                  ({ Own = set [ 1 ]
                     All = set [ 1 ]
                     Scopes = Set.empty }
                  : Audit.Observed) ]

        let alone args display =
            Audit.auditAlone
                launch
                req.RepoRoot
                launch.Shadow.Manifest
                Map.empty
                parallelIds
                (fun _ -> false)
                args
                timeout
                (dir display)
                display

        let unmatched = alone [] "No.Such.test"

        test <@ unmatched.IsolationError = Some "could not isolate No.Such.test: the filter selected nothing" @>
        test <@ List.isEmpty unmatched.Extra @>

        // A run that ends before it reports (an option the app rejects) is an error too,
        // even in a directory where an earlier run left its report.
        let crashed = alone [ "--no-such-option" ] "No.Such.test"

        test
            <@
                crashed.IsolationError
                |> Option.exists (fun e ->
                    e.StartsWith "could not isolate No.Such.test: no CTRF report from the run alone (exit ")
            @>)

[<Fact>]
let ``overhead reports medians and a ratio over interleaved runs`` () =
    withScratch (fun req ->
        let r = Overhead.run req [] 1 timeout |> ok

        test <@ r.Samples |> List.map (fun s -> s.Traced) = [ false; true ] @>
        test <@ r.Samples |> List.forall (fun s -> s.ExitCode = 0) @>
        test <@ r.BaseMedianCpu > TimeSpan.Zero && r.Ratio > 0.0 @>)

[<Fact>]
let ``a child still running is a live descendant, and one that exited is not`` () =
    // `cat` blocks on its stdin, which this test holds open: the child lives until the test
    // kills it, however long a busy machine takes to get there.
    let child () =
        Diagnostics.Process.Start(
            Diagnostics.ProcessStartInfo("/bin/cat", RedirectStandardInput = true, UseShellExecute = false)
        )

    let live () =
        Overhead.descendantsOf Environment.ProcessId (Overhead.processTable ())

    use p = child ()

    try
        test <@ (live ()).Contains p.Id @>
        test <@ Overhead.liveDescendants () >= 1 @>
    finally
        p.Kill()
        p.WaitForExit()

    test <@ not ((live ()).Contains p.Id) @>

/// A traced launch dumps into the run's dump directory. Were it not emptied first, every
/// later launch would start with the earlier launches' dumps there, and the dumps measured
/// after rep N would be N reps' worth.
[<Fact>]
let ``each traced rep dumps its own work into an emptied directory, and the work does not grow`` () =
    withScratch (fun req ->
        let r = Overhead.run req [] 3 timeout |> ok

        let dumps =
            r.Samples |> List.filter (fun s -> s.Traced) |> List.map (fun s -> s.DumpBytes)

        test <@ dumps.Length = 3 && List.min dumps > 0L @>

        test
            <@
                r.Samples
                |> List.filter (fun s -> s.Traced)
                |> List.forall (fun s -> s.DumpFiles >= 1)
            @>

        test
            <@
                r.Samples
                |> List.forall (fun s -> s.Wall > TimeSpan.Zero && s.LiveDescendants >= 0)
            @>
        // The header's pid, CPU time and counters vary by a few bytes; a leftover rep's dumps
        // would at least double the total.
        test <@ float (List.max dumps) <= 1.2 * float (List.min dumps) @>

        test
            <@
                r.Samples
                |> List.filter (fun s -> not s.Traced)
                |> List.forall (fun s -> s.DumpBytes = 0L && s.DumpFiles = 0)
            @>

        test <@ (Overhead.render r).Contains " KiB in " @>)

[<Fact>]
let ``the file census names the reading tests, those that break outside the repository and those that reach it from there``
    ()
    =
    // "d reads a module value" reads mise.toml in a type initializer it found by walking up
    // from the binary: outside the repository that walk fails, and so does the test. "c reads
    // a repo file" reads global.json, and "c loads a repo xml file" loads FsHotWatch.slnx, at
    // an absolute path (the recorder's repository root): from outside they still reach the
    // repository and pass. All three traces hold the read.
    // The test project's own module value reads LICENSE at startup; the test assembly is
    // woven without method probes, so nothing places that initializer and every test
    // inherits the read. Only the two "e" tests use it and fail outside; the census reports
    // the rest as reading the repository while passing outside it. RootedA's and RootedB's
    // module values need SuiteRoot's walk up to src/FxLib/FxLib.fsproj, which fails outside.
    withScratch (fun req ->
        let r = FileCensus.run req [] timeout |> ok
        let t (name: string) = "FxTests.AttributionTests." + name

        let users =
            set
                [ t "ClassD.d reads a module value"
                  t "ClassE.e first licence reader"
                  t "ClassE.e second licence reader"
                  "FxTests.RootedA.rooted a reads its own module value"
                  "FxTests.RootedB.rooted b reads its own module value" ]

        test <@ r.ReadsRepo.Count = 21 && Set.isSubset users r.ReadsRepo @>
        test <@ r.FailOutside = users @>

        let reachers =
            set [ t "ClassC.c reads a repo file"; t "ClassC.c loads a repo xml file" ]

        test <@ r.ReachOutside = reachers @>
        test <@ r.FailInRepo = Set.empty @>

        // The outside run's dumps outlive its temp directory, for a run directory kept to inspect.
        let keptDumps = Path.Combine(req.RunDir, "file-census", "outside", "traces")

        test <@ not (List.isEmpty (TestPrune.SafeWalk.enumerateFiles "*.ndjson" keptDumps)) @>

        test
            <@
                r.SymmetricDifference = Set.difference r.ReadsRepo (Set.union reachers users)
                && r.SymmetricDifference.Count = 14
            @>)

[<Fact>]
let ``under a full weave, the file census counts a test whose module value probes the repository through another module``
    ()
    =
    // The test assembly's initializers get manifest rows, so each is inherited only by the
    // tests that touch it. RootedA's and RootedB's tests break outside the repository only
    // because their files' initializers need SuiteRoot's probe: both must read it.
    withScratch (fun req ->
        let r = FileCensus.run { req with WeaveTests = Full } [] timeout |> ok

        let rooted =
            set
                [ "FxTests.RootedA.rooted a reads its own module value"
                  "FxTests.RootedB.rooted b reads its own module value" ]

        test <@ Set.isSubset rooted r.FailOutside @>
        test <@ Set.isSubset rooted r.ReadsRepo @>)

[<Fact>]
let ``the file census refuses a run that wrote no CTRF report`` () =
    withScratch (fun req ->
        match FileCensus.run req [ "--list-tests" ] timeout with
        | Error why ->
            test <@ why.StartsWith "no CTRF report from the run in the repository (exit 0); its output ends:\n" @>
            // --list-tests prints the tests it would run: the tail shows what the app did.
            test <@ why.Contains "e second licence reader" @>
        | Ok r -> failwith $"measured a run with no report: %A{r}")

[<Fact>]
let ``every measurement refuses a project it cannot prepare`` () =
    let errorOf (r: Result<'a, string>) =
        match r with
        | Error e -> e
        | Ok _ -> ""

    let audit = errorOf (Audit.run (noBuildOutput ()) [] 1.0 1 timeout)
    let overhead = errorOf (Overhead.run (noBuildOutput ()) [] 1 timeout)
    let census = errorOf (FileCensus.run (noBuildOutput ()) [] timeout)

    test
        <@
            [ audit; overhead; census ]
            |> List.forall (fun e -> e.StartsWith "no build output under ")
        @>

[<Fact>]
let ``overhead refuses fewer than one rep before preparing anything`` () =
    test <@ Overhead.run (noBuildOutput ()) [] 0 timeout = Error "reps must be at least 1, got 0" @>

[<Fact>]
let ``every test a mutated fixture method breaks is one its trace selects`` () =
    withScratch (fun req ->
        let report = Mutation.run req [] 1000 0 1 [] None timeout |> ok
        test <@ report.Targets > 0 && report.Samples.Length = report.Targets @>
        test <@ report.Measured > 0 @>
        test <@ report.Samples |> List.collect _.Missed |> List.isEmpty @>
        test <@ Mutation.passes report @>)

[<Fact>]
let ``a target filter that matches nothing samples nothing and measures nothing`` () =
    withScratch (fun req ->
        let report = Mutation.run req [] 5 0 1 [ "no such target" ] None timeout |> ok
        test <@ report.Targets = 0 && report.Samples.IsEmpty && report.Universe > 0 @>
        test <@ not (Mutation.passes report) @>)

[<Fact>]
let ``a change samples only the fixture methods it touched, and none of them is missed`` () =
    withScratch (fun req ->
        // A change over every line of Logic.fs: only FxLib.Logic's methods are candidates.
        let changed = Map [ "tests/TraceFixtures/src/FxLib/Logic.fs", [ 1, 100000 ] ]
        let report = Mutation.run req [] 1000 0 1 [] (Some changed) timeout |> ok
        test <@ report.Targets > 0 && report.Samples.Length = report.Targets @>
        test <@ report.Samples |> List.forall (fun s -> s.Target.StartsWith "FxLib.Logic") @>
        test <@ report.NotMutable |> List.forall (fun n -> n.StartsWith "FxLib.Logic") @>
        test <@ Mutation.passes report @>)

[<Fact>]
let ``every test a mutated fixture union breaks through reflection is one its trace selects`` () =
    // AUTOMATION-1495: the union-type mutant throws on reflection over FxLib.Shapes.Colour,
    // which stands for adding a case to it; the enumerating tests must be the ones selected.
    withScratch (fun req ->
        let report = Mutation.run req [] 0 10 1 [] None timeout |> ok

        let colour =
            report.Samples |> List.filter (fun s -> s.Target = "FxLib.Shapes+Colour")

        test <@ colour.Length = 1 @>
        let s = colour.Head
        test <@ s.Kind = TraceStore.UnionTypeMutant && s.Outcome = Mutation.Measured @>

        test
            <@
                Set.isSubset
                    (set
                        [ "FxTests.ReflectionTests.the helper names every colour"
                          "FxTests.ReflectionTests.a value's cases are named" ])
                    (set s.Failing)
            @>

        test <@ not (s.Failing |> List.contains "FxTests.ReflectionTests.a test that never reflects") @>
        test <@ report.Samples |> List.forall (fun s -> s.Kind = TraceStore.UnionTypeMutant) @>
        test <@ Mutation.passes report @>)

[<Fact>]
let ``judged by symbol, every test a mutated fixture method or union breaks is one trace selection selects`` () =
    // AUTOMATION-1497: the selection a mutant is judged against is TraceSelect's for "this
    // symbol changed" (R1-R4 and R6), over the baseline's ingested traces.
    withScratch (fun req ->
        let index: Mutation.Index =
            { Symbols = TestPrune.Ports.toSymbolStore FixtureIndex.withTests.Value
              Root = Fixtures.fixtureRoot }

        let report =
            Mutation.runWith req [] 1000 10 1 [] [] None timeout (Mutation.JudgeBySymbol index)
            |> ok

        test <@ report.Judging = Mutation.BySymbol @>
        test <@ report.Measured > 0 && report.Samples.Length = report.Targets @>
        test <@ report.Samples |> List.exists (fun s -> s.Kind = TraceStore.UnionTypeMutant) @>
        test <@ report.Samples |> List.collect _.Missed |> List.isEmpty @>
        test <@ (Mutation.render report).Contains "judged by symbol" @>)

[<Fact>]
let ``judged statically, a mutant's failing tests are those outside the classes static selection runs`` () =
    // AUTOMATION-1688: the static judgement reads each baseline test's class from the real
    // xUnit CTRF report and runs the selected classes whole. The fixture index holds no
    // cross-project edges, so its own walk selects nothing and every failing test is missed;
    // a walk reaching every fixture test misses none.
    withScratch (fun req ->
        let index: Mutation.Index =
            { Symbols = TestPrune.Ports.toSymbolStore FixtureIndex.withTests.Value
              Root = Fixtures.fixtureRoot }

        let judged (ix: Mutation.Index) =
            Mutation.runWith req [] 3 0 1 [] [] None timeout (Mutation.JudgeByStatic(ix, []))
            |> ok

        let none = judged index
        // A real xUnit report names every test's class, nested ones included: nothing is left unjudged.
        test <@ none.Judging = Mutation.ByStatic [] @>
        test <@ none.Measured > 0 @>
        test <@ none.Samples |> List.forall (fun s -> s.Missed = s.Failing && s.Selected = 0) @>
        test <@ (Mutation.render none).Contains "judged by static" @>

        // A walk that reaches every FxTests class, named as fshw names them (xUnit's names,
        // nested classes with `+`): every failing test is in one by its CTRF class, so none is
        // missed. (The fixture index is built without xUnit's references, so it holds no test
        // methods of its own to walk to.)
        let fixtureClasses =
            [ for c in [ "A"; "B"; "C"; "D"; "E"; "F" ] -> $"FxTests.AttributionTests+Class%s{c}" ]
            @ [ "FxTests.ReflectionTests"
                "FxTests.RootedA"
                "FxTests.RootedB"
                "FxTests.SuiteFiles"
                "FxTests.SuiteRoot" ]

        let everything =
            { index with
                Symbols =
                    { index.Symbols with
                        QueryAffectedTests =
                            fun _ ->
                                [ for c in fixtureClasses ->
                                      { SymbolFullName = c + ".t"
                                        TestProject = "FxTests"
                                        TestClass = c
                                        TestMethod = "t" } ] } }

        let all = judged everything
        test <@ all.Measured > 0 @>
        test <@ all.Samples |> List.collect _.Missed |> List.isEmpty @>)

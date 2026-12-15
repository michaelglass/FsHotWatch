module FsHotWatch.Tests.EventTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.Tests.TestHelpers

[<Fact(Timeout = 15000)>]
let ``FileChangeKind constructors work`` () =
    let source = SourceChanged [ "src/Lib.fs" ]
    let proj = ProjectChanged [ "src/Lib.fsproj" ]
    let sln = SolutionChanged

    test
        <@
            match source with
            | SourceChanged files -> files.Length = 1
            | _ -> false
        @>

    test
        <@
            match proj with
            | ProjectChanged _ -> true
            | _ -> false
        @>

    test
        <@
            match sln with
            | SolutionChanged -> true
            | _ -> false
        @>

[<Fact(Timeout = 15000)>]
let ``PluginStatus constructors work`` () =
    let idle = Idle
    let running = Running(since = System.DateTime.UtcNow)

    test
        <@
            match idle with
            | Idle -> true
            | _ -> false
        @>

    test
        <@
            match running with
            | Running _ -> true
            | _ -> false
        @>

// --- path/hash wrappers ---

/// A relative path resolves against the PROCESS working directory, which an in-process
/// evaluation in a parallel test moves (AUTOMATION-1411). So these run serialized, and
/// read it only while no evaluation runs.
[<Collection(LogGlobalCollectionName)>]
type RelativePathResolution() =
    [<Fact(Timeout = InProcessEvaluationTestCapMs)>]
    member _.``AbsFilePath round-trips and normalizes``() =
        let p = atSettledWorkingDirectory (fun () -> AbsFilePath.create "foo.fs")
        test <@ System.IO.Path.IsPathRooted(AbsFilePath.value p) @>

    [<Fact(Timeout = InProcessEvaluationTestCapMs)>]
    member _.``AbsProjectPath round-trips``() =
        let p = atSettledWorkingDirectory (fun () -> AbsProjectPath.create "x.fsproj")
        test <@ AbsProjectPath.value p |> System.IO.Path.IsPathRooted @>

    [<Fact(Timeout = InProcessEvaluationTestCapMs)>]
    member _.``absolute paths resolve a relative path against the process working directory``() =
        atSettledWorkingDirectory (fun () ->
            let cwd = Directory.GetCurrentDirectory() // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)
            test <@ AbsFilePath.value (AbsFilePath.create "Lib.fs") = Path.Combine(cwd, "Lib.fs") @>

            test <@ AbsProjectPath.value (AbsProjectPath.create "Lib.fsproj") = Path.Combine(cwd, "Lib.fsproj") @>)

[<Fact(Timeout = 15000)>]
let ``ContentHash round-trips`` () =
    let h = ContentHash.create "abc123"
    test <@ ContentHash.value h = "abc123" @>

// --- PluginStatus predicates ---

[<Fact(Timeout = 15000)>]
let ``isTerminal is true for Completed and Failed, false for Idle and Running`` () =
    let now = System.DateTime.UtcNow
    test <@ PluginStatus.isTerminal (completedAt now) @>
    test <@ PluginStatus.isTerminal (failedAt "err" now) @>
    test <@ not (PluginStatus.isTerminal Idle) @>
    test <@ not (PluginStatus.isTerminal (Running(since = now))) @>

[<Fact(Timeout = 15000)>]
let ``isQuiescent is true for Idle, Completed and Failed, false for Running`` () =
    let now = System.DateTime.UtcNow
    test <@ PluginStatus.isQuiescent Idle @>
    test <@ PluginStatus.isQuiescent (completedAt now) @>
    test <@ PluginStatus.isQuiescent (failedAt "err" now) @>
    test <@ not (PluginStatus.isQuiescent (Running(since = now))) @>

// --- TestResult helpers ---

[<Fact(Timeout = 15000)>]
let ``TestResult.output returns the output string for both cases`` () =
    test <@ TestResult.output (TestsPassed("ok", false, TimeSpan.Zero)) = "ok" @>
    test <@ TestResult.output (TestsFailed("bad", true, TimeSpan.Zero)) = "bad" @>

[<Fact(Timeout = 15000)>]
let ``TestResult.wasFiltered reflects the filter flag`` () =
    test <@ not (TestResult.wasFiltered (TestsPassed("ok", false, TimeSpan.Zero))) @>
    test <@ TestResult.wasFiltered (TestsPassed("ok", true, TimeSpan.Zero)) @>
    test <@ TestResult.wasFiltered (TestsFailed("bad", true, TimeSpan.Zero)) @>

// The exhaustive table for THE per-project derivation.
//
// The FLOOR at the end is the point: without it, a seventh `TestResult` case could be
// added, be classified by `verdict`'s catch-all-free match (which would fail to
// compile — good) and then be omitted from this table (which would NOT), leaving a
// green test that never looked at it. The floor turns "I found nothing" into a claim
// this test is entitled to make.
[<Fact(Timeout = 15000)>]
let ``TestResult.verdict classifies every TestResult case`` () =
    let cases =
        [ TestsPassed("ok", false, TimeSpan.Zero), Verified
          TestsFailed("bad", false, TimeSpan.Zero), Refuted
          TestsTimedOut("stuck", TimeSpan.FromSeconds 1.0, false, TimeSpan.Zero), Refuted
          // The three that verify NOTHING. A zero match sits here with the other two —
          // that is the whole change: it used to be a sub-case of "passed".
          TestsNoMatch("Zero tests ran", TimeSpan.Zero), NothingVerified
          TestsDeferred "apphost not produced", NothingVerified
          TestsErrored(HostAbort.NotUsable "no parseable report"), NothingVerified ]

    for (result, expected) in cases do
        test <@ TestResult.verdict result = expected @>

    let caseName (r: TestResult) =
        let (info, _) =
            Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(r, typeof<TestResult>)

        info.Name

    let declared =
        Microsoft.FSharp.Reflection.FSharpType.GetUnionCases(typeof<TestResult>)
        |> Array.map (fun c -> c.Name)
        |> Set.ofArray

    let covered = cases |> List.map (fst >> caseName) |> Set.ofList

    // FLOOR: every declared case appears above, and there are at least six of them —
    // so a scan that silently degraded to looking at nothing cannot pass.
    test <@ declared = covered @>
    test <@ Set.count declared >= 6 @>

[<Fact(Timeout = 15000)>]
let ``TestResult.verifiedGreen is TRUE only for a project that executed and passed`` () =
    test <@ TestResult.verifiedGreen (TestsPassed("ok", false, TimeSpan.Zero)) @>
    test <@ not (TestResult.verifiedGreen (TestsFailed("bad", false, TimeSpan.Zero))) @>
    // THE regression `verifiedGreen` exists for. Its predecessor `TestResult.isPassed`
    // answered TRUE here, which is what let a run that executed nothing be summed into
    // a green by any aggregator that forgot to re-derive the fact from a string prefix.
    test <@ not (TestResult.verifiedGreen (TestsNoMatch("Zero tests ran", TimeSpan.Zero))) @>
    test <@ not (TestResult.verifiedGreen (TestsDeferred "apphost not produced")) @>
    test <@ not (TestResult.verifiedGreen (TestsErrored(HostAbort.NotUsable "no parseable report"))) @>

// `verifiedGreen` is deliberately NOT the negation of "failed", and a fold that treats
// it as one over-reports rather than under-reports — the safe direction. Pinned so the
// next person to want a "not a failure" bool sees that the asymmetry is the design.
[<Fact(Timeout = 15000)>]
let ``a zero match is neither verified nor a failure`` () =
    let noMatch = TestsNoMatch("Zero tests ran", TimeSpan.Zero)
    test <@ not (TestResult.verifiedGreen noMatch) @>
    test <@ TestResult.verdict noMatch <> Refuted @>
    test <@ TestResult.isNoMatch noMatch @>

// TestsDeferred means the apphost was missing and the tests never ran. It must
// thread correctly through every TestResult helper.
[<Fact(Timeout = 15000)>]
let ``TestResult helpers handle the TestsDeferred case`` () =
    let deferred = TestsDeferred "apphost not produced; tests did not run"
    test <@ TestResult.output deferred = "apphost not produced; tests did not run" @>
    // A deferred project never ran — treat as filtered so it can't be classed
    // a full-suite run that lowers a coverage baseline.
    test <@ TestResult.wasFiltered deferred @>
    test <@ TestResult.elapsed deferred = TimeSpan.Zero @>
    // Must never count as passed: a never-ran project cannot produce a green verdict.
    test <@ not (TestResult.verifiedGreen deferred) @>
    test <@ not (TestResult.isTimedOut deferred) @>
    test <@ TestResult.isDeferred deferred @>
    test <@ not (TestResult.isDeferred (TestsPassed("ok", false, TimeSpan.Zero))) @>
    test <@ not (TestResult.isDeferred (TestsFailed("bad", false, TimeSpan.Zero))) @>

// --- RunVerification.ofResults: the ONE derivation, and the states it can reach
//
// Replaced `TestResult.ranFullSuite : _ -> bool`, a bool with no
// honest answer for a run that executed nothing. Each case below asserts the WHOLE
// value, not a predicate over it: "is it full suite?" alone passes equally on
// NoProjectsSelected and NothingExecuted — the confusion the type exists to end.

[<Fact(Timeout = 15000)>]
let ``ofResults: no projects selected — nothing was invoked`` () =
    // `Map.forall` over an empty map is vacuously true, so "nothing was filtered"
    // was never evidence that anything ran.
    test <@ RunVerification.ofResults Map.empty = NoProjectsSelected @>
    test <@ RunVerification.scope (RunVerification.ofResults Map.empty) = None @>

[<Fact(Timeout = 15000)>]
let ``ofResults: projects that all matched zero tests keep their count`` () =
    let results =
        Map.ofList [ "A", TestsNoMatch("", TimeSpan.Zero); "B", TestsNoMatch("", TimeSpan.Zero) ]

    test <@ RunVerification.ofResults results = AllZeroMatch 2 @>

[<Fact(Timeout = 15000)>]
let ``ofResults: projects reported but not one executed`` () =
    // Non-empty, not all-no-match, and still nothing ran. Answering `Ran` here made
    // `verifiedNothing` false for a run that verified nothing.
    let results =
        Map.ofList
            [ "A", TestsDeferred "apphost not produced"
              "B", TestsErrored(HostAbort.NotUsable "no parseable report") ]

    test <@ RunVerification.ofResults results = NothingExecuted @>
    test <@ RunVerification.verifiedNothing (RunVerification.ofResults results) @>

[<Fact(Timeout = 15000)>]
let ``ofResults: a deferred project alongside a real one is PARTIAL, never full`` () =
    // A project that never ran must not let the run claim the whole suite.
    let results =
        Map.ofList
            [ "A", TestsPassed("ok", false, TimeSpan.Zero)
              "B", TestsDeferred "apphost not produced" ]

    test <@ RunVerification.ofResults results = Ran Partial @>

[<Fact(Timeout = 15000)>]
let ``ofResults: every project executed unfiltered is the ONLY full suite`` () =
    // Positive control: the guard is not a blanket. A genuine unfiltered run must
    // still reach FullSuite, or gating is dead everywhere rather than honest.
    let results =
        Map.ofList
            [ "A", TestsPassed("ok", false, TimeSpan.Zero)
              "B", TestsFailed("fail", false, TimeSpan.Zero) ]

    test <@ RunVerification.ofResults results = Ran FullSuite @>
    test <@ RunVerification.ranFullSuite (RunVerification.ofResults results) @>

[<Fact(Timeout = 15000)>]
let ``ofResults: one filtered project makes the run partial`` () =
    let results =
        Map.ofList
            [ "A", TestsPassed("ok", false, TimeSpan.Zero)
              "B", TestsPassed("ok", true, TimeSpan.Zero) ]

    test <@ RunVerification.ofResults results = Ran Partial @>
    test <@ not (RunVerification.ranFullSuite (RunVerification.ofResults results)) @>

[<Fact(Timeout = 15000)>]
let ``wire tokens round-trip, and scope is unreachable without having run`` () =
    // The contract both ends of the IPC match on. Every case must survive the
    // round trip, or a daemon and a CLI disagree silently.
    for v in
        [ NoProjectsSelected
          AllZeroMatch 0
          NothingExecuted
          Ran Partial
          Ran FullSuite ] do
        test <@ RunVerification.tryParse (RunVerification.token v) = Some v @>

    // The legacy "ran" token asserted tests ran while saying nothing about breadth,
    // so it must not parse.
    test <@ RunVerification.tryParse "ran" = None @>

// --- RunVerdict: a content-free ✓ is unconstructible ---------
//
// The representation is private, so `RunVerdict.create` is the ONLY way to obtain a
// value — daemon, cache deserializer, CLI, test helper, example alike.

[<Fact(Timeout = 15000)>]
let ``RunVerdict.create rejects an empty summary`` () =
    raises<System.ArgumentException> <@ RunVerdict.create "" (TimeSpan.FromSeconds 1.0) @>

[<Fact(Timeout = 15000)>]
let ``RunVerdict.create rejects a whitespace-only summary`` () =
    raises<System.ArgumentException> <@ RunVerdict.create "   \t\n " TimeSpan.Zero @>

[<Fact(Timeout = 15000)>]
let ``RunVerdict.create keeps the summary and elapsed it was given`` () =
    let v = RunVerdict.create "6 passed, 0 failed" (TimeSpan.FromSeconds 12.5)
    test <@ v.Summary = "6 passed, 0 failed" @>
    test <@ v.Elapsed = TimeSpan.FromSeconds 12.5 @>

[<Fact(Timeout = 15000)>]
let ``a zero elapsed is honest (nothing measurable ran), an empty summary is not`` () =
    // A cache replay or a no-op cycle genuinely takes zero time.
    let v = RunVerdict.create "0 files checked" TimeSpan.Zero
    test <@ v.Elapsed = TimeSpan.Zero @>

[<Fact(Timeout = 15000)>]
let ``PluginStatus.completedNow and failedNow carry their verdict`` () =
    match PluginStatus.completedNow "did a thing" (TimeSpan.FromSeconds 2.0) with
    | Completed(_, v) ->
        test <@ v.Summary = "did a thing" @>
        test <@ v.Elapsed = TimeSpan.FromSeconds 2.0 @>
    | other -> failwithf "expected Completed, got %A" other

    // Failed carries BOTH: the error is the diagnosis, the verdict is the one-line
    // summary plus the measured duration. Without it RecordTerminal guesses a start
    // time and renders the "started: with no elapsed:" signature.
    match PluginStatus.failedNow "stack trace here" "2 failed: A, B" (TimeSpan.FromSeconds 3.0) with
    | Failed(err, _, v) ->
        test <@ err = "stack trace here" @>
        test <@ v.Summary = "2 failed: A, B" @>
        test <@ v.Elapsed = TimeSpan.FromSeconds 3.0 @>
    | other -> failwithf "expected Failed, got %A" other

// --- a run that verified nothing is a case on the run record ---

[<Fact(Timeout = 15000)>]
let ``RunVerdict.verifiedNothing carries the fact as a value and words it in one place`` () =
    let v =
        RunVerdict.verifiedNothing "0 test project(s) ran, no test executed" (TimeSpan.FromSeconds 2.0)

    test <@ v.NothingVerified = Some "0 test project(s) ran, no test executed" @>
    test <@ v.Summary = RunSummary.nothingVerified "0 test project(s) ran, no test executed" @>
    test <@ v.Summary.StartsWith "NOTHING VERIFIED: " @>
    test <@ v.Elapsed = TimeSpan.FromSeconds 2.0 @>

    // Control: the plain constructor is a run that verified what it says.
    let plain = RunVerdict.create "6 passed, 0 failed in 6 projects" TimeSpan.Zero
    test <@ plain.NothingVerified = None @>

[<Fact(Timeout = 15000)>]
let ``RunVerdict.verifiedNothing refuses an unexplained absence of evidence`` () =
    raises<ArgumentException> <@ RunVerdict.verifiedNothing "" TimeSpan.Zero @>
    raises<ArgumentException> <@ RunVerdict.verifiedNothing "   " TimeSpan.Zero @>

[<Fact(Timeout = 15000)>]
let ``RunOutcome.ofCompletedVerdict is the one mapping from verdict to run record`` () =
    let empty = RunVerdict.verifiedNothing "no project was selected" TimeSpan.Zero
    let plain = RunVerdict.create "ok" TimeSpan.Zero
    test <@ RunOutcome.ofCompletedVerdict empty = VerifiedNothing "no project was selected" @>
    test <@ RunOutcome.ofCompletedVerdict plain = CompletedRun @>

[<Fact(Timeout = 15000)>]
let ``PluginStatus.verifiedNothingNow is a Completed status, never a Failed one`` () =
    // `Completed`: nothing broke, and a `Failed` would turn `check`'s honest exit 3 into
    // an exit 1. The verdict on it is the verified-nothing one.
    match PluginStatus.verifiedNothingNow "no test executed" TimeSpan.Zero with
    | Completed(_, verdict) -> test <@ verdict.NothingVerified = Some "no test executed" @>
    | other -> failwithf "expected Completed, got %A" other

// ---------------------------------------------------------------------------
// A deleted process working directory.
//
// When the directory the process stands in is deleted, every relative path that needs it
// fails. The failure must say so — naming the directory that vanished — instead of a bare
// `FileNotFoundException` that looks like a missing source file. A rooted path never
// needed the working directory, so it must keep working.
//
// Driven through `WorkingDirectoryReader` over a stand-in `getcwd`: no test here deletes
// the process's own working directory, which every child process any concurrent test
// starts would inherit, and which a test that times out would leave deleted. The real
// deletion runs in a child process (IntegrationTests, WorkingDirectoryDeletionTests).
// ---------------------------------------------------------------------------

/// What `getcwd` raises for a directory deleted under the process.
let private cwdGone () =
    FileNotFoundException "Unable to find the specified file."

[<Fact(Timeout = 15000)>]
let ``a relative path after the working directory is deleted fails naming that directory`` () =
    let stood =
        Path.Combine(FsHotWatch.TestRoots.TestRoot.pathOnlyBase, "fshw-stood-here")

    let mutable vanished = false

    let reader =
        WorkingDirectoryReader(fun () -> if vanished then raise (cwdGone ()) else stood)

    // Control: while the directory exists, a relative path resolves inside it.
    test <@ reader.Resolve "before.fs" = Path.Combine(stood, "before.fs") @>

    vanished <- true

    let ex =
        Assert.Throws<WorkingDirectoryMissingException>(fun () -> reader.Resolve "after.fs" |> ignore)

    test <@ ex.Message.Contains $"'{stood}' no longer exists" @>
    test <@ ex.LastKnownDirectory = Some stood @>
    // Still an IOException, so existing `IOException` handlers keep catching it; the
    // operating system's own failure is kept as the inner exception.
    test <@ (box ex :? IOException) && (ex.InnerException :? FileNotFoundException) @>

[<Fact(Timeout = 15000)>]
let ``a working directory the process never read is still reported as gone, without inventing a name`` () =
    // Reachable when the first relative path a process resolves comes after the deletion.
    let reader = WorkingDirectoryReader(fun () -> raise (cwdGone ()))

    let ex =
        Assert.Throws<WorkingDirectoryMissingException>(fun () -> reader.Resolve "x.fs" |> ignore)

    test <@ ex.LastKnownDirectory = None @>

    test <@ ex.Message.StartsWith "The process working directory no longer exists (it was never read successfully)" @>

    test <@ ex.InnerException :? FileNotFoundException @>

[<Fact(Timeout = 15000)>]
let ``a rooted path resolves without asking for the working directory`` () =
    let mutable asked = 0

    let reader =
        WorkingDirectoryReader(fun () ->
            asked <- asked + 1
            raise (cwdGone ()))

    let root = Path.GetPathRoot(FsHotWatch.TestRoots.TestRoot.pathOnlyBase)
    let file = Path.Combine(root, "repo", "src", "Lib.fs")

    test <@ reader.Resolve file = file @>
    // Normalization still happens without the working directory.
    test <@ reader.Resolve(Path.Combine(root, "repo", "tests", "..", "src", "Lib.fs")) = file @>
    test <@ asked = 0 @>

[<Fact(Timeout = 15000)>]
let ``a check's text names a placed reference by the worktree path it was given as`` () =
    let stored = "/cache/imports/v1/0effcf4e/Vendored.dll"

    let result =
        { fakeFileCheckResult "/wt/b/P.fs" with
            Frame = Some(FsHotWatch.PathFrame.create "/wt/b" "/state/virtual")
            Placed = Map.ofList [ stored, "/wt/b/lib/Vendored.dll" ]
            Upstream = None }

    test
        <@
            FileCheckResult.textToReal result $"%s{stored} and /state/virtual/P.fs; also /other/Vendored.dll" = "/wt/b/lib/Vendored.dll and /wt/b/P.fs; also /other/Vendored.dll"
        @>

    test <@ FileCheckResult.textToReal (fakeFileCheckResult "/wt/b/P.fs") stored = stored @>

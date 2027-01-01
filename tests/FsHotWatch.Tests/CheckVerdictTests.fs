module FsHotWatch.Tests.CheckVerdictTests

open System
open Xunit
open Swensen.Unquote
open FsHotWatch.ErrorLedger
open FsHotWatch.Cli.RunOnceOutput
open FsHotWatch.Cli.IpcParsing
open FsHotWatch.Cli.CheckVerdict
open FsHotWatch.Tests.TestHelpers

/// The scope these coverage-convergence tests are indifferent to. Convergence is
/// about COMPLETENESS (did every file get checked), not about what the tests
/// covered — so these cases pin the InnerLoop mode, which ignores the scope
/// entirely. Scope itself is pinned by the Confirmation tests below.
let private anyScope = FullSuite(1, None)

/// A plugin whose status is `status` and which has NOTHING else to say — no run
/// record, no diagnostics. The shape of a plugin the framework's crash-net forced to
/// `Failed`: it threw before it could report anything.
let private statusOf (status: StatusView) : Map<string, ParsedPluginStatus> =
    Map.ofList
        [ "boom",
          { Status = status
            Subtasks = []
            ActivityTail = []
            LastRun = None
            Diagnostics = DiagnosticCounts.empty } ]

/// The verdict's inputs. `hasFailures` here means a failing DIAGNOSTIC only; the OTHER
/// term — a plugin that failed without writing a diagnostic — has its own tests below,
/// because it is the one that greened CI.
let private inputs (hasFailures: bool) (coverage: Coverage) (scope: TestScope) : CheckInputs =
    { PluginStatuses = Map.empty
      FailingDiagnostics = (if hasFailures then 1 else 0)
      UnattributableDiagnostics = 0
      WaitingOnBuild = BuildWait.NotWaiting
      RunnerAborted = RunnerAbort.NoAbort
      Coverage = coverage
      Scope = scope
      Baseline = BaselineFixtures.reading
      ProjectModel = ProjectModelFixtures.available }

// ----------------------------------------------------------------------------
// THE MISSING TERM. `hasFailures` was computed by each transport, and the run-once
// transport computed only half of it.
// ----------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``verdict: a plugin that FAILED with a spotless ledger is FailuresFound, in BOTH modes`` () =
    // A plugin reaches `Failed` without writing an `ErrorEntry` every time it throws —
    // PluginFramework's crash-nets force exactly that, and cannot invent a file and
    // line for someone else's stack trace. Complete coverage, full suite, empty ledger,
    // and the check DID NOT RUN.
    let crashed =
        { PluginStatuses = statusOf (StatusView.Failed("plugin exploded", DateTime.UtcNow))
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(4, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop crashed = CheckOutcome.FailuresFound @>
    test <@ verdict Confirmation crashed = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``verdict: a plugin in a status this build cannot READ is FailuresFound, never Clean`` () =
    // The cross-version case, now that `PluginOutcome` has gained `Wedged`: a newer
    // daemon reporting a state we have no name for. An unknown state is not a passing
    // state.
    let unreadable =
        { PluginStatuses = statusOf (StatusView.Unreadable "a status tag this build does not recognize")
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(4, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop unreadable = CheckOutcome.FailuresFound @>
    test <@ verdict Confirmation unreadable = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``verdict: a healthy plugin map does not manufacture a failure`` () =
    // The control. Without it, a `hasFailures` that simply returned `true` would pass
    // both tests above and prove nothing.
    let healthy =
        { PluginStatuses = statusOf (StatusView.Completed DateTime.UtcNow)
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(4, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop healthy = (CheckOutcome.Clean BaselineFixtures.baseline) @>
    test <@ verdict Confirmation healthy = (CheckOutcome.Clean BaselineFixtures.baseline) @>

// ----------------------------------------------------------------------------
// "waiting on build" is INCOMPLETE (exit 2), never a red (exit 1). A test
// project deferred because its build artifact wasn't produced did not run: nothing
// was verified (non-green), nothing failed (not a red). It must route to exit 2 so
// a deploy preflight retries rather than reading a test failure.
// ----------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``verdict: waiting on build with NO failures is WaitingOnBuild / exit 2, never a red`` () =
    // The plugin reports a NON-failing terminal for a pure defer, and the deferred
    // diagnostic is `Deferred` severity — so FailingDiagnostics is 0 and no plugin is
    // Failed. The distinct `WaitingOnBuild` term carries the non-green.
    let waiting =
        { PluginStatuses = statusOf (StatusView.Completed DateTime.UtcNow)
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.ArtifactNotProduced
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(4, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop waiting = CheckOutcome.WaitingOnBuild [] @>
    test <@ verdict Confirmation waiting = CheckOutcome.WaitingOnBuild [] @>
    test <@ exitCode (verdict InnerLoop waiting) = 2 @>
    test <@ exitCode (verdict Confirmation waiting) = 2 @>

[<Fact(Timeout = 15000)>]
let ``verdict: a REAL failure alongside waiting on build still short-circuits to FailuresFound / exit 1`` () =
    // A defer never LAUNDERS a red. Failures are checked first, so a genuine failing
    // diagnostic (or a crashed plugin) dominates a co-occurring defer.
    let failureAndWaiting =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 1
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.ArtifactNotProduced
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(4, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop failureAndWaiting = CheckOutcome.FailuresFound @>
    test <@ verdict Confirmation failureAndWaiting = CheckOutcome.FailuresFound @>
    test <@ exitCode (verdict InnerLoop failureAndWaiting) = 1 @>

[<Fact(Timeout = 15000)>]
let ``verdict: a clean full run is still Clean / exit 0 — no regression from the waiting-on-build term`` () =
    let clean = inputs false Complete (FullSuite(4, None))
    test <@ verdict Confirmation clean = (CheckOutcome.Clean BaselineFixtures.baseline) @>
    test <@ exitCode (verdict Confirmation clean) = 0 @>

// ----------------------------------------------------------------------------
// Pure verdict mapping. The exit code is a TOTAL function over an explicit
// CheckOutcome — no wildcard branch can swallow a new case. Coverage is a
// REQUIRED input. Failures short-circuit BEFORE convergence.
// ----------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``verdict: failures + Complete -> FailuresFound`` () =
    test <@ verdict InnerLoop (inputs true Complete anyScope) = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``verdict: failures + Incomplete -> FailuresFound (failures short-circuit)`` () =
    test <@ verdict InnerLoop (inputs true (Incomplete(uncheckedFiles 5)) anyScope) = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``verdict: failures + Unknown -> FailuresFound`` () =
    test <@ verdict InnerLoop (inputs true Unknown anyScope) = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``verdict: clean + Complete -> Clean`` () =
    test <@ verdict InnerLoop (inputs false Complete anyScope) = (CheckOutcome.Clean BaselineFixtures.baseline) @>

[<Fact(Timeout = 15000)>]
let ``verdict: clean + Incomplete -> Incomplete`` () =
    test
        <@
            verdict InnerLoop (inputs false (Incomplete(uncheckedFiles 3)) anyScope) = CheckOutcome.Incomplete(
                Unverified.Files(uncheckedFiles 3)
            )
        @>

[<Fact(Timeout = 15000)>]
let ``verdict: clean + Unknown -> Incomplete (Unknown never reads as Clean)`` () =
    // Unknown must enter convergence, never map to Clean; modelled as an Incomplete
    // outcome whose unchecked count is unknown (-1).
    match verdict InnerLoop (inputs false Unknown anyScope) with
    | CheckOutcome.Incomplete _ -> ()
    | other -> failwithf "expected Incomplete, got %A" other

[<Fact(Timeout = 15000)>]
let ``exitCode: Clean -> 0`` () =
    test <@ exitCode (CheckOutcome.Clean BaselineFixtures.baseline) = 0 @>

[<Fact(Timeout = 15000)>]
let ``exitCode: FailuresFound -> 1`` () =
    test <@ exitCode CheckOutcome.FailuresFound = 1 @>

[<Fact(Timeout = 15000)>]
let ``exitCode: Incomplete -> 2`` () =
    test <@ exitCode (CheckOutcome.Incomplete(Unverified.Files(uncheckedFiles 4))) = 2 @>

[<Fact(Timeout = 15000)>]
let ``Unknown coverage with no failures never yields exit 0`` () =
    let code = exitCode (verdict InnerLoop (inputs false Unknown anyScope))
    test <@ code <> 0 @>

// ----------------------------------------------------------------------------
// ONE SETTLED READ IS THE ANSWER.
//
// There was a convergence loop here, and a scripted-sequence harness to drive it: an
// incomplete-but-clean read re-scanned and re-read up to three times, comparing an
// unchecked magnitude to decide whether the number was shrinking. The tests below are
// what each of its arms becomes when the read is taken once, after settling — the same
// answer the loop would have reached, without the passes it spent reaching it.
//
// The "no re-scan" half of each old assertion is now STRUCTURAL rather than observed:
// `verdict` has no scan trigger to call, so no sequence of reads can exist for it to
// prefer. That is the point of the deletion — the loop's only power was to take a later
// read, and a later read is a different tree's answer.
// ----------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``an incomplete read is Incomplete, carrying its own count`` () =
    // Was: `converge: no progress (5,5,5) -> Incomplete` and `bounded to 3 attempts when
    // shrinking but never complete`. Both scripted a sequence whose answer was the FIRST
    // read's; the loop just took longer to say so.
    test
        <@
            verdict InnerLoop (inputs false (Incomplete(uncheckedFiles 5)) anyScope) = CheckOutcome.Incomplete(
                Unverified.Files(uncheckedFiles 5)
            )
        @>

    test <@ exitCode (verdict InnerLoop (inputs false (Incomplete(uncheckedFiles 5)) anyScope)) = 2 @>

[<Fact(Timeout = 15000)>]
let ``a complete clean read is Clean, with no second read to wait for`` () =
    // Was: `converge: already complete after first re-read -> Clean` and `progress then
    // complete (5 -> 2 -> 0) -> Clean`. A settled read that says complete IS the green;
    // one that says incomplete is not a green waiting to happen.
    test <@ verdict InnerLoop (inputs false Complete anyScope) = CheckOutcome.Clean BaselineFixtures.baseline @>

[<Fact(Timeout = 15000)>]
let ``failures in the settled read are FailuresFound, whatever the coverage says`` () =
    // Was: `converge: failures appear mid-convergence -> FailuresFound`. Failures
    // short-circuit ahead of coverage, so they never needed a second read either.
    test <@ verdict InnerLoop (inputs true (Incomplete(uncheckedFiles 5)) anyScope) = CheckOutcome.FailuresFound @>
    test <@ verdict InnerLoop (inputs true Complete anyScope) = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``Unknown coverage is Incomplete and never Clean, with no sentinel to rank it`` () =
    // Was: `converge: Unknown that stays Unknown -> Incomplete (never Clean)` and
    // `Unknown then complete -> Clean`. `Unknown` used to be mapped to `Int32.MaxValue`
    // purely so the loop could call `Unknown → Incomplete` progress. Nothing ranks
    // coverage any more: `verdict` reads `Unknown` as `Incomplete -1` directly, which is
    // "the daemon did not report a count", and that is exit 2 rather than a green.
    let outcome = verdict InnerLoop (inputs false Unknown anyScope)
    test <@ outcome = CheckOutcome.Incomplete Unverified.Unconfirmed @>
    test <@ exitCode outcome = 2 @>
    test <@ outcome <> CheckOutcome.Clean BaselineFixtures.baseline @>

// ----------------------------------------------------------------------------
// a merge verdict cannot be produced from an impact-filtered run.
//
// Impact filtering is a latency optimization; a merge decision is a correctness claim.
// An impact-filtered green means "your change didn't break anything I chose to look
// at", not "the suite is green". These tests pin the difference in the TYPE, because
// "remember to also run an unfiltered rerun before merging" is the discipline that
// already failed.
// ----------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``Confirmation: a full-suite run with no failures is the ONLY route to Clean`` () =
    test
        <@
            verdict Confirmation (inputs false Complete (FullSuite(4, None))) = (CheckOutcome.Clean
                BaselineFixtures.baseline)
        @>

[<Fact(Timeout = 15000)>]
let ``Confirmation: an impact-filtered run cannot yield Clean`` () =
    // The exact shape of the bug: nothing failed, coverage complete — and the run
    // looked at a selected subset. That is not a merge verdict.
    let outcome = verdict Confirmation (inputs false Complete (ImpactFiltered(1, 4)))

    test <@ outcome = CheckOutcome.UnearnedScope(ImpactFiltered(1, 4)) @>
    test <@ exitCode outcome <> 0 @>

[<Fact(Timeout = 15000)>]
let ``Confirmation: a run that executed no tests at all cannot yield Clean`` () =
    // The no-tests-ran green: the daemon skipped the run (cached/baseline-equivalent)
    // and nothing ran. 35 tests were red on `main` throughout. "No tests ran" is not
    // evidence of a green suite.
    let outcome =
        verdict Confirmation (inputs false Complete (NoTestsRun NoTestsReason.Unstated))

    test <@ outcome = CheckOutcome.UnearnedScope(NoTestsRun NoTestsReason.Unstated) @>
    test <@ exitCode outcome <> 0 @>

[<Fact(Timeout = 15000)>]
let ``Confirmation: an unknown scope cannot yield Clean`` () =
    // The cross-version backstop. An old daemon, an absent test-prune plugin, a
    // transport fault — every one of them lands here, and none of them is a
    // full-suite run. `confirm` goes green only on a scope it POSITIVELY established.
    let outcome = verdict Confirmation (inputs false Complete ScopeUnknown)

    test <@ outcome = CheckOutcome.UnearnedScope ScopeUnknown @>
    test <@ exitCode outcome <> 0 @>

[<Fact(Timeout = 15000)>]
let ``Confirmation: real failures still short-circuit ahead of scope`` () =
    test <@ verdict Confirmation (inputs true Complete (ImpactFiltered(1, 4))) = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``Confirmation: incomplete coverage still outranks scope`` () =
    test
        <@
            verdict Confirmation (inputs false (Incomplete(uncheckedFiles 7)) (FullSuite(4, None))) = CheckOutcome
                .Incomplete(Unverified.Files(uncheckedFiles 7))
        @>

[<Fact(Timeout = 15000)>]
let ``InnerLoop: an impact-filtered run IS Clean — that is what filtering is for`` () =
    // The fast loop keeps its optimization; `confirm` is where the merge claim is made.
    test
        <@
            verdict InnerLoop (inputs false Complete (ImpactFiltered(1, 4))) = (CheckOutcome.Clean
                BaselineFixtures.baseline)
        @>
    // A repo with no test-prune plugin has no tests to run, and punishing it would be
    // nonsense. `ScopeUnknown` is "we cannot say", not "we ran nothing".
    test <@ verdict InnerLoop (inputs false Complete ScopeUnknown) = (CheckOutcome.Clean BaselineFixtures.baseline) @>

[<Fact(Timeout = 15000)>]
let ``InnerLoop: NO TESTS RAN is never Clean — the inner loop may test LESS, not NOTHING`` () =
    // `(NoTestsRun NoTestsReason.Unstated)` does NOT mean "impact analysis selected nothing this
    // time". It means the daemon holds NO TEST EVIDENCE AT ALL — no run has completed
    // in this session, or the one that did executed zero tests ("0 passed, 0 failed in
    // 0 projects"). This assertion once read `= CheckOutcome.Clean`, which is the
    // vacuous green in its purest form.
    //
    // So it is refused in BOTH modes: impact filtering is a question of HOW MUCH we
    // tested, this is a question of WHETHER WE TESTED AT ALL. The inner loop may test
    // less; it may not test nothing and call it green.
    test
        <@
            verdict InnerLoop (inputs false Complete (NoTestsRun NoTestsReason.Unstated)) = CheckOutcome.UnearnedScope(
                NoTestsRun NoTestsReason.Unstated
            )
        @>

    test
        <@
            verdict Confirmation (inputs false Complete (NoTestsRun NoTestsReason.Unstated)) = CheckOutcome
                .UnearnedScope(NoTestsRun NoTestsReason.Unstated)
        @>

    // ...but a REAL failure still outranks it: a red is a red, and reporting "no
    // verdict" would bury it.
    test <@ verdict InnerLoop (inputs true Complete (NoTestsRun NoTestsReason.Unstated)) = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``exitCode: UnearnedScope is its own code, distinct from failure and incompleteness`` () =
    // A merge that has no verdict is not the same event as a merge that failed, and
    // an autonomous caller must be able to tell them apart.
    let unearned = exitCode (CheckOutcome.UnearnedScope(ImpactFiltered(1, 4)))

    test <@ unearned = 3 @>
    test <@ unearned <> exitCode (CheckOutcome.Clean BaselineFixtures.baseline) @>
    test <@ unearned <> exitCode CheckOutcome.FailuresFound @>

    test
        <@
            unearned
            <> exitCode (CheckOutcome.Incomplete(Unverified.Files(uncheckedFiles 1)))
        @>

[<Fact(Timeout = 15000)>]
let ``a Confirmation cannot scan its way out of an unearned scope`` () =
    // Re-scanning cannot widen the scope of a run that already happened. `confirm`'s job
    // is to report that it has no verdict — not to keep scanning for a better one. There
    // is no longer a loop to refuse: the scope of the settled run is the scope, and this
    // is the answer it earns.
    let filtered = inputs false Complete (ImpactFiltered(1, 4))
    test <@ verdict Confirmation filtered = CheckOutcome.UnearnedScope(ImpactFiltered(1, 4)) @>

// --- TestScope parsing: the daemon's answer, and every way it can fail to give one ---

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: a full-suite reply parses as FullSuite`` () =
    let json = """{"kind":"full","ranProjects":3,"totalProjects":3}"""
    test <@ (parseTestRunReport json).Scope = FullSuite(3, None) @>

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: a filtered reply parses as ImpactFiltered`` () =
    let json = """{"kind":"filtered","ranProjects":1,"totalProjects":3}"""
    test <@ (parseTestRunReport json).Scope = ImpactFiltered(1, 3) @>

[<Theory(Timeout = 15000)>]
[<InlineData(0, 3)>]
[<InlineData(-1, 3)>]
[<InlineData(4, 3)>]
let ``parseTestRunReport: a filtered reply with impossible project counts is unreadable`` ran total =
    let json =
        $"""{{"kind":"filtered","ranProjects":%d{ran},"totalProjects":%d{total}}}"""

    match (parseTestRunReport json).Scope with
    | ScopeUnreadable _ -> ()
    | actual -> failwithf "expected ScopeUnreadable, got %A" actual

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: a none reply parses as (NoTestsRun NoTestsReason.Unstated)`` () =
    let json = """{"kind":"none","ranProjects":0,"totalProjects":3}"""
    test <@ (parseTestRunReport json).Scope = (NoTestsRun NoTestsReason.Unstated) @>

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: seeds and their true count come through`` () =
    let json =
        """{"kind":"filtered","ranProjects":1,"totalProjects":3,"seeds":["Lib.A.one","Lib.B.two"],"seedCount":7}"""

    let r = parseTestRunReport json
    test <@ r.Seeds = [ "Lib.A.one"; "Lib.B.two" ] @>
    // 7, not 2: the wire list is truncated, and a report that shows 2 while
    // claiming that is all of them is the same lie as "no tests ran".
    test <@ r.SeedCount = 7 @>

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: the session's run ledger comes through, newest first`` () =
    // The daemon DECLARES every run it has completed, because the CLI
    // cannot enumerate them from disk without inferring membership from mtimes — which
    // is the one thing the run-directory layout exists to make unnecessary.
    let json =
        """{"kind":"full","ranProjects":3,"totalProjects":3,"runId":"7843b74bf301422bbaf3b482d1d97834","runIds":["7843b74bf301422bbaf3b482d1d97834","7713a463808e4b059c2a51eaf76d6a94"]}"""

    let r = parseTestRunReport json

    test <@ r.RunId = Some(System.Guid "7843b74b-f301-422b-baf3-b482d1d97834") @>

    test
        <@
            r.SessionRuns = [ System.Guid "7843b74b-f301-422b-baf3-b482d1d97834"
                              System.Guid "7713a463-808e-4b05-9c2a-51eaf76d6a94" ]
        @>

    // The parser never guesses which of those belong to a given check: only the driver
    // knows what had already run when it started.
    test <@ List.isEmpty r.CheckRuns @>

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: a reply with no run ledger still parses its scope`` () =
    // The run-ledger half of the same compatibility guarantee the seeds fields carry:
    // a daemon older than `runIds` sends none, and the check must degrade to naming the
    // one run it was told about — today's behaviour — never to a refusal.
    let json = """{"kind":"full","ranProjects":3,"totalProjects":3}"""
    let r = parseTestRunReport json

    test <@ r.Scope = FullSuite(3, None) @>
    test <@ List.isEmpty r.SessionRuns @>

/// THE compatibility guarantee for this field, and the reason it is safe to add to
/// a reply that earns merge verdicts: a daemon older than `seeds` sends none, and
/// that MUST degrade to silence — never to `ScopeUnreadable`, which both check and
/// confirm refuse. A diagnostic nicety may not be able to turn a working check into
/// a refusal.
[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: a reply with no seeds still parses its scope`` () =
    let json = """{"kind":"full","ranProjects":3,"totalProjects":3}"""
    let r = parseTestRunReport json

    test <@ r.Scope = FullSuite(3, None) @>
    test <@ List.isEmpty r.Seeds @>
    test <@ r.SeedCount = 0 @>

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: seedCount falls back to the seeds actually sent`` () =
    // An older/odd daemon may send seeds without the count. Reporting 0 while
    // holding two seeds would make the renderer compute a negative "and N more".
    let json =
        """{"kind":"filtered","ranProjects":1,"totalProjects":3,"seeds":["Lib.A.one","Lib.B.two"]}"""

    test <@ (parseTestRunReport json).SeedCount = 2 @>

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: non-string seed entries are dropped, not fatal`` () =
    let json =
        """{"kind":"filtered","ranProjects":1,"totalProjects":3,"seeds":["Lib.A.one",42,null,"Lib.B.two"]}"""

    let r = parseTestRunReport json
    test <@ r.Seeds = [ "Lib.A.one"; "Lib.B.two" ] @>
    test <@ r.Scope = ImpactFiltered(1, 3) @>

/// Did the parser fail to READ the reply (as opposed to reading an absent scope)?
/// The shared, exhaustive predicate — a local copy here would need a `| _ ->` wildcard.
let private isUnreadable = TestScope.isUnreadable

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: every unusable reply fails CLOSED, never to FullSuite`` () =
    // The safe direction, by construction: an error reply, a still-running run, an old
    // daemon that echoes nothing useful, and outright garbage all fail closed.
    test <@ not (TestScope.isFullSuite (parseTestRunReport """{"error":"unknown command 'test-scope'"}""").Scope) @>
    test <@ not (TestScope.isFullSuite (parseTestRunReport """{"kind":"running"}""").Scope) @>
    test <@ not (TestScope.isFullSuite (parseTestRunReport """{"kind":"full"}""").Scope) @>
    test <@ not (TestScope.isFullSuite (parseTestRunReport "not json at all").Scope) @>
    test <@ not (TestScope.isFullSuite (parseTestRunReport "").Scope) @>

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: "no scope reported" and "could not read the reply" are DIFFERENT values`` () =
    // Failing closed is not enough on its own: the inner loop TOLERATES an absent scope
    // (a repo with no test projects has nothing to run) and must NOT tolerate a failed
    // read, so the parser has to hand back two different facts rather than one.

    // "running" is an ANSWER — a run is in flight, so no scope is earned yet. It stays
    // the tolerated value; this is the positive control that it is still producible.
    test <@ (parseTestRunReport """{"kind":"running","runId":null}""").Scope = ScopeUnknown @>
    // So is "settling": the run finished, but its result is not folded yet.
    test <@ (parseTestRunReport """{"kind":"settling","runId":null}""").Scope = ScopeUnknown @>

    // Everything else is a FAILURE TO READ: garbage, an empty reply, a plugin error
    // object, a shape from another version.
    test <@ isUnreadable (parseTestRunReport "not json at all").Scope @>
    test <@ isUnreadable (parseTestRunReport "").Scope @>
    test <@ isUnreadable (parseTestRunReport """{"error":"the test-scope command threw"}""").Scope @>
    test <@ isUnreadable (parseTestRunReport """{"kind":"full"}""").Scope @>

[<Fact(Timeout = 15000)>]
let ``parseTestRunReport: a full reply that did not actually cover every project is not FullSuite`` () =
    // A daemon claiming "full" while reporting 2 of 4 projects is not trusted: the
    // counts are the evidence, the label is not — and a daemon contradicting itself is
    // a reply we cannot read, not a reply that says "nothing to report".
    test <@ isUnreadable (parseTestRunReport """{"kind":"full","ranProjects":2,"totalProjects":4}""").Scope @>
    test <@ isUnreadable (parseTestRunReport """{"kind":"full","ranProjects":0,"totalProjects":0}""").Scope @>

// ----------------------------------------------------------------------------
// A MISSING READING IS NOT A GOOD READING, at the verdict.
//
// `(NoTestsRun NoTestsReason.Unstated)` is refused in both modes, but that refusal is only REACHED when the
// scope read succeeded — and every way of FAILING to read the scope used to produce
// the same value as "this repo has no test projects", which the inner loop tolerates
// and must keep tolerating. So a fault on the read path (a throwing command, a dropped
// transport, a reply from another version) turned exit 3 into exit 0 on an unchanged
// daemon state. These pin the split in BOTH directions: the fault is refused, the
// legitimately-absent scope still tolerated.
// ----------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``InnerLoop: a scope read that FAULTED is never Clean — it cannot rule out (NoTestsRun NoTestsReason.Unstated)``
    ()
    =
    let faulted = ScopeUnreadable "the `test-scope` command threw: SQLITE_BUSY"

    test <@ verdict InnerLoop (inputs false Complete faulted) = CheckOutcome.UnearnedScope faulted @>
    test <@ verdict Confirmation (inputs false Complete faulted) = CheckOutcome.UnearnedScope faulted @>
    test <@ exitCode (verdict InnerLoop (inputs false Complete faulted)) = 3 @>

    // A REAL failure still outranks it — a red is a red, and "no verdict" would bury it.
    test <@ verdict InnerLoop (inputs true Complete faulted) = CheckOutcome.FailuresFound @>

    // ...as does incomplete coverage, which is the more specific complaint.
    test
        <@
            verdict InnerLoop (inputs false (Incomplete(uncheckedFiles 3)) faulted) = CheckOutcome.Incomplete(
                Unverified.Files(uncheckedFiles 3)
            )
        @>

[<Fact(Timeout = 15000)>]
let ``InnerLoop: an ABSENT scope is still Clean — the split may not punish a tests-less repo`` () =
    // The over-correction guard. `ScopeUnknown` now means only what it can prove: the
    // daemon has no `test-scope` command (no test projects configured), or a run is in
    // flight. Making THAT non-green would turn every ordinary `fshw check` on a repo
    // without tests into an exit 3 — a worse bug than the one above.
    test <@ verdict InnerLoop (inputs false Complete ScopeUnknown) = (CheckOutcome.Clean BaselineFixtures.baseline) @>
    // ...and `confirm` still refuses it, exactly as before.
    test <@ verdict Confirmation (inputs false Complete ScopeUnknown) = CheckOutcome.UnearnedScope ScopeUnknown @>

// --- coverage is read, never ranked ----------------------------------------
// `uncheckedMagnitude` mapped coverage onto an int so the convergence loop could ask
// whether one read was "better" than another, with `Unknown` as `Int32.MaxValue` to make
// `Unknown → Incomplete` count as progress. Nothing ranks coverage now; each case is read
// for what it says, and these are the three answers.

[<Fact(Timeout = 10000)>]
let ``each coverage case is read for what it says, not ranked against another read`` () =
    test <@ verdict InnerLoop (inputs false Complete anyScope) = CheckOutcome.Clean BaselineFixtures.baseline @>

    test
        <@
            verdict InnerLoop (inputs false (Incomplete(uncheckedFiles 7)) anyScope) = CheckOutcome.Incomplete(
                Unverified.Files(uncheckedFiles 7)
            )
        @>
    // Not "maximally unchecked" — simply not a count the daemon reported.
    test <@ verdict InnerLoop (inputs false Unknown anyScope) = CheckOutcome.Incomplete Unverified.Unconfirmed @>

// ----------------------------------------------------------------------------
// QA rework — a red must be EARNED, exactly as a green must.
//
// The same premise applied to the other sign. A ledger whose every failing entry is
// an FCS `internal error:` (the checker crashed) or a diagnostic against a file that is
// no longer on disk supports no claim that THIS tree is broken — and reporting exit 1
// sends the reader hunting a defect that is not there. It cost one agent ~40 minutes,
// and the incident that taught the opposite lesson (a cached build hiding a REAL error)
// was output-identical, so no guidance can separate them.
//
// So the tool stops picking a side: exit 3, NO VERDICT. The gate still refuses; nothing
// is claimed broken and nothing is claimed sound.
// ----------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``an all-unattributable ledger is NO VERDICT (exit 3), not a red`` () =
    let stale =
        { PluginStatuses = statusOf (StatusView.Completed DateTime.UtcNow)
          FailingDiagnostics = 51
          UnattributableDiagnostics = 51
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(6, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop stale = CheckOutcome.StaleDaemonState 51 @>
    test <@ verdict Confirmation stale = CheckOutcome.StaleDaemonState 51 @>
    test <@ exitCode (verdict InnerLoop stale) = 3 @>
    test <@ exitCode (verdict Confirmation stale) = 3 @>

[<Fact(Timeout = 15000)>]
let ``ONE attributable diagnostic among them keeps the red`` () =
    // THE POSITIVE CONTROL, and the one the whole change lives or dies on. Case 2 was a
    // REAL compile error arriving beside stale noise; a rule that demoted the pair would
    // ship a non-compiling tree. A single claim about this tree outranks any amount of
    // state that is not.
    let mixed =
        { PluginStatuses = statusOf (StatusView.Completed DateTime.UtcNow)
          FailingDiagnostics = 52
          UnattributableDiagnostics = 51
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(6, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop mixed = CheckOutcome.FailuresFound @>
    test <@ verdict Confirmation mixed = CheckOutcome.FailuresFound @>
    test <@ exitCode (verdict Confirmation mixed) = 1 @>

[<Fact(Timeout = 15000)>]
let ``a FAILING PLUGIN beside a stale ledger keeps the red`` () =
    // The other half of the failure disjunction. A plugin reaches `Failed` without
    // writing a diagnostic every time it throws, and that IS a claim about this run — so
    // no amount of unattributable ledger noise beside it may launder it into "cannot
    // tell".
    let crashedBesideStale =
        { PluginStatuses = statusOf (StatusView.Failed("plugin exploded", DateTime.UtcNow))
          FailingDiagnostics = 51
          UnattributableDiagnostics = 51
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(6, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop crashedBesideStale = CheckOutcome.FailuresFound @>
    test <@ verdict Confirmation crashedBesideStale = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``a CLEAN ledger is still Clean, never stale-daemon-state`` () =
    // The green direction. `UnattributableDiagnostics = 0` and `FailingDiagnostics = 0`
    // satisfies "no attributable failures" vacuously, and a rule written as a bare
    // comparison would route every passing run to exit 3. Nothing failed is not
    // everything that failed was noise.
    let clean =
        { PluginStatuses = statusOf (StatusView.Completed DateTime.UtcNow)
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(6, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop clean = (CheckOutcome.Clean BaselineFixtures.baseline) @>
    test <@ verdict Confirmation clean = (CheckOutcome.Clean BaselineFixtures.baseline) @>
    test <@ exitCode (verdict Confirmation clean) = 0 @>

[<Fact(Timeout = 15000)>]
let ``stale daemon state is the answer, not something to re-scan`` () =
    // `fshw scan` is the DOCUMENTED remedy for this class and has never cleared it once.
    // Convergence would have spent three more full passes to arrive at the same answer,
    // and (worse) each pass looked to the operator like the tool making progress.
    let stale =
        { PluginStatuses = statusOf (StatusView.Completed DateTime.UtcNow)
          FailingDiagnostics = 7
          UnattributableDiagnostics = 7
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(6, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict Confirmation stale = CheckOutcome.StaleDaemonState 7 @>

    // The old positive control proved the loop COULD scan, so that "it did not scan here"
    // meant something. There is no loop to prove that of; what is worth keeping is that
    // the neighbouring reading — same statuses, no unattributable diagnostics, incomplete
    // coverage — gets its own different answer, so `StaleDaemonState` is a fact about this
    // reading rather than the one answer this fixture can produce.
    let incomplete =
        { stale with
            FailingDiagnostics = 0
            UnattributableDiagnostics = 0
            Coverage = Incomplete(uncheckedFiles 5) }

    test <@ verdict Confirmation incomplete = CheckOutcome.Incomplete(Unverified.Files(uncheckedFiles 5)) @>

// ----------------------------------------------------------------------------
// "waiting on build" is TWO causes, and they need opposite remedies.
// ----------------------------------------------------------------------------

/// The classification, over messages the stale-artifact preflight really produces.
/// Hard-coded prose here would prove only that the test agrees with itself, so the
/// stale side is fed from `StaleArtifactPreflight.refusalMessages` — the same list the
/// producer's own round-trip test pins.
[<Fact(Timeout = 15000)>]
let ``a stale-output deferral classifies apart from a build-ordering one`` () =
    let apphost = "P2: waiting on build — apphost not produced; tests did not run"

    // Nothing deferred at all.
    test <@ BuildWait.classify [] = BuildWait.NotWaiting @>

    // Only the build-ordering race — the cause whose existing "re-run once the build
    // settles" advice is CORRECT and must not be replaced.
    test <@ BuildWait.classify [ apphost ] = BuildWait.ArtifactNotProduced @>

    for stale in FsHotWatch.TestPrune.StaleArtifactPreflight.refusalMessages "/repo" do
        test <@ BuildWait.classify [ stale ] = BuildWait.StaleOutput [ stale ] @>

        // MIXED: a run can hold both. The stale cause dominates, because it is the one
        // whose wrong remedy costs a full gate cycle to arrive back at the same refusal.
        test <@ BuildWait.classify [ apphost; stale ] = BuildWait.StaleOutput [ stale ] @>

/// The verdict CARRIES the deferrals rather than reducing them to a flag, so every
/// surface that explains this outcome can name the projects and the remedy. Exit code
/// and non-redness are unchanged — this is about what the run SAYS, not what it decides.
[<Fact(Timeout = 15000)>]
let ``the verdict carries the stale deferrals, still exit 2, still not a red`` () =
    let stale =
        FsHotWatch.TestPrune.StaleArtifactPreflight.refusalMessages "/repo"
        |> List.take 2

    let waiting =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.StaleOutput stale
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = anyScope
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop waiting = CheckOutcome.WaitingOnBuild stale @>
    test <@ verdict Confirmation waiting = CheckOutcome.WaitingOnBuild stale @>
    test <@ exitCode (CheckOutcome.WaitingOnBuild stale) = 2 @>

    // POSITIVE CONTROL for "carries": the build-ordering cause carries an EMPTY list, so
    // a `WaitingOnBuild` that always carried everything could not pass both.
    let ordering =
        { waiting with
            WaitingOnBuild = BuildWait.ArtifactNotProduced }

    test <@ verdict InnerLoop ordering = CheckOutcome.WaitingOnBuild [] @>

/// A REAL failure alongside a stale-output defer is still a red. The defer must not
/// launder one — that precedence existed before and this change may not move it.
[<Fact(Timeout = 15000)>]
let ``a real failure beside a stale-output defer is still FailuresFound`` () =
    let both =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 1
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.StaleOutput [ "stale build output — x" ]
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = anyScope
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop both = CheckOutcome.FailuresFound @>

// ---------------------------------------------------------------------------
// a dead test host is exit 2, and a red is still exit 1.
// ---------------------------------------------------------------------------

let private abortMessages =
    [ "FsHotWatch.Tests: aborted — test host was KILLED by SIGKILL (exit 137)" ]

[<Fact(Timeout = 15000)>]
let ``a killed test host is RunnerAborted — exit 2, never the exit 1 it used to return`` () =
    // The whole fix in one assertion. A `TestsErrored` project used to reach here as a
    // failing diagnostic, so the exit code said 1, `verdict.json` said `red`, and the
    // console listed the killed runner's half-written transcript under "N test(s) failed".
    // Nothing failed. Nothing passed either — which is why this may never be green.
    let aborted =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.HostDied abortMessages
          Coverage = Complete
          Scope = anyScope
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    // Both modes: an abort is not a scope question, so `confirm` may not treat it as one.
    test <@ verdict InnerLoop aborted = CheckOutcome.RunnerAborted abortMessages @>
    test <@ verdict Confirmation aborted = CheckOutcome.RunnerAborted abortMessages @>

    test <@ exitCode (CheckOutcome.RunnerAborted abortMessages) = 2 @>
    // And emphatically not the two codes it must never be confused with.
    test
        <@
            exitCode (CheckOutcome.RunnerAborted abortMessages)
            <> exitCode CheckOutcome.FailuresFound
        @>

    test
        <@
            exitCode (CheckOutcome.RunnerAborted abortMessages)
            <> exitCode (CheckOutcome.Clean BaselineFixtures.baseline)
        @>

[<Fact(Timeout = 15000)>]
let ``THE OTHER DIRECTION — a real failure beside an abort is still FailuresFound`` () =
    // The assertion that stops the abort from laundering a red. If a run holds a genuine
    // failing diagnostic AND a killed host, the failure wins: failures short-circuit
    // before the abort is ever consulted.
    let both =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 1
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.HostDied abortMessages
          Coverage = Complete
          Scope = anyScope
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop both = CheckOutcome.FailuresFound @>
    test <@ verdict Confirmation both = CheckOutcome.FailuresFound @>

    // A crashed PLUGIN with a spotless ledger is the other half of "found problems", and
    // it must win over an abort too.
    let crashedBeside =
        { both with
            FailingDiagnostics = 0
            PluginStatuses = statusOf (StatusView.Failed("plugin exploded", DateTime.UtcNow)) }

    test <@ verdict InnerLoop crashedBeside = CheckOutcome.FailuresFound @>

[<Fact(Timeout = 15000)>]
let ``NoAbort changes nothing — a clean run is still Clean`` () =
    // The negative control. Adding the term must not perturb any verdict that has no
    // abort in it, or the fix would be paid for by every ordinary run.
    let clean =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.NoAbort
          Coverage = Complete
          Scope = FullSuite(4, None)
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop clean = (CheckOutcome.Clean BaselineFixtures.baseline) @>
    test <@ verdict Confirmation clean = (CheckOutcome.Clean BaselineFixtures.baseline) @>

    test <@ RunnerAbort.classify [] = RunnerAbort.NoAbort @>
    test <@ RunnerAbort.classify abortMessages = RunnerAbort.HostDied abortMessages @>
    test <@ not (RunnerAbort.isAborted RunnerAbort.NoAbort) @>
    test <@ RunnerAbort.isAborted (RunnerAbort.HostDied abortMessages) @>
    test <@ RunnerAbort.aborts (RunnerAbort.HostDied abortMessages) = abortMessages @>
    test <@ List.isEmpty (RunnerAbort.aborts RunnerAbort.NoAbort) @>

[<Fact(Timeout = 15000)>]
let ``an abort DOMINATES a concurrent build defer`` () =
    // When a box is saturated enough to kill a test host it is also saturated enough to
    // lose a build race, so the two arrive together. The abort must be the one reported:
    // a defer's remedy is "wait for the build to settle", and that event never comes for
    // a machine that is simply out of CPU.
    let both =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.ArtifactNotProduced
          RunnerAborted = RunnerAbort.HostDied abortMessages
          Coverage = Complete
          Scope = anyScope
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop both = CheckOutcome.RunnerAborted abortMessages @>

[<Fact(Timeout = 15000)>]
let ``an abort is reported once — no automatic retry to mask a real crash`` () =
    // Deliberately terminal, and now structurally so: there is no retry to build. An
    // automatic one cannot tell a host killed by a busy box from one that aborts every
    // time because something is genuinely broken, so a loop that retried until it got a
    // verdict would convert a real crash into a slow green. Honest once, rather than
    // survivable wrongly.
    let aborted =
        { PluginStatuses = Map.empty
          FailingDiagnostics = 0
          UnattributableDiagnostics = 0
          WaitingOnBuild = BuildWait.NotWaiting
          RunnerAborted = RunnerAbort.HostDied abortMessages
          Coverage = Complete
          Scope = anyScope
          Baseline = BaselineFixtures.reading
          ProjectModel = ProjectModelFixtures.available }

    test <@ verdict InnerLoop aborted = CheckOutcome.RunnerAborted abortMessages @>

// ---------------------------------------------------------------------------
// "the run finished and its result was lost" has its own code.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``exitCode: ResultUnreceived -> 7, and never a code that claims something about the code`` () =
    test <@ exitCode (CheckOutcome.ResultUnreceived "the daemon ran out of memory") = 7 @>

    // The point of the case is that a caller can ACT on it differently. 2 says "nothing
    // was verified, spend the time"; 7 says "the time was already spent". A retry loop
    // reading 2 for both re-runs a twenty-minute suite to re-derive an answer that
    // already exists on disk — which is what happened seven times before this existed.
    test
        <@
            exitCode (CheckOutcome.ResultUnreceived "x")
            <> exitCode (CheckOutcome.Incomplete Unverified.Unconfirmed)
        @>

    test
        <@
            exitCode (CheckOutcome.ResultUnreceived "x")
            <> exitCode (CheckOutcome.RunnerAborted [ "y" ])
        @>

    test
        <@
            exitCode (CheckOutcome.ResultUnreceived "x")
            <> exitCode (CheckOutcome.UnearnedScope anyScope)
        @>

    test
        <@
            exitCode (CheckOutcome.ResultUnreceived "x")
            <> exitCode (CheckOutcome.Clean BaselineFixtures.baseline)
        @>

    test
        <@
            exitCode (CheckOutcome.ResultUnreceived "x")
            <> exitCode CheckOutcome.FailuresFound
        @>

// ---------------------------------------------------------------------------
// a `Clean` cannot be minted without a baseline
// ---------------------------------------------------------------------------

let private withBaseline (baseline: BaselineReading) (i: CheckInputs) : CheckInputs = { i with Baseline = baseline }

[<Fact>]
let ``a clean check carries the baseline the daemon reported, in both modes`` () =
    let clean = inputs false Complete (FullSuite(4, None))

    test <@ verdict InnerLoop clean = CheckOutcome.Clean(Baseline.FullSuiteRun BaselineFixtures.ref) @>
    test <@ verdict Confirmation clean = CheckOutcome.Clean(Baseline.FullSuiteRun BaselineFixtures.ref) @>

[<Fact>]
let ``an ABSENT baseline is NO VERDICT (exit 3) carrying the daemon's reason, never a green`` () =
    let absent =
        inputs false Complete (ImpactFiltered(1, 4))
        |> withBaseline (BaselineReading.Absent "tests.projects gained Acceptance since")

    let outcome = verdict InnerLoop absent
    test <@ outcome = CheckOutcome.NoBaseline "tests.projects gained Acceptance since" @>
    test <@ exitCode outcome = 3 @>

    // A FULL-SUITE reading with no baseline is the same refusal: the daemon reports the
    // baseline from its accounted full run, and a full run whose projects were not all
    // accounted for did not earn one.
    let fullButAbsent =
        inputs false Complete (FullSuite(4, None))
        |> withBaseline (BaselineReading.Absent "why")

    test <@ verdict Confirmation fullButAbsent = CheckOutcome.NoBaseline "why" @>

[<Fact>]
let ``a daemon that did not REPORT a baseline is refused, with this build's words`` () =
    let silent =
        inputs false Complete (ImpactFiltered(1, 4))
        |> withBaseline BaselineReading.NotReported

    match verdict InnerLoop silent with
    | CheckOutcome.NoBaseline reason -> test <@ reason.Contains "did not report a full-suite baseline" @>
    | other -> failwithf "an unreported baseline must be refused, got %A" other

[<Fact>]
let ``a repo with NO test suite is clean relative to nothing, and only when its scope is unknown`` () =
    let none =
        inputs false Complete ScopeUnknown |> withBaseline BaselineReading.NoTestSuite

    test <@ verdict InnerLoop none = CheckOutcome.Clean Baseline.NoTestSuite @>
    // `confirm` still refuses an unknown scope — the baseline does not buy it a full suite.
    test <@ verdict Confirmation none = CheckOutcome.UnearnedScope ScopeUnknown @>

[<Fact>]
let ``failures, aborts and deferrals outrank a missing baseline`` () =
    let absent = BaselineReading.Absent "none yet"

    test <@ verdict InnerLoop (inputs true Complete anyScope |> withBaseline absent) = CheckOutcome.FailuresFound @>

    let aborted =
        { inputs false Complete anyScope with
            RunnerAborted = RunnerAbort.HostDied [ "killed" ] }
        |> withBaseline absent

    test <@ verdict InnerLoop aborted = CheckOutcome.RunnerAborted [ "killed" ] @>

    // And an unearned scope is named before the baseline: "nothing ran" is the more
    // specific fact.
    let nothingRan =
        inputs false Complete (NoTestsRun NoTestsReason.Unstated) |> withBaseline absent

    test <@ verdict InnerLoop nothingRan = CheckOutcome.UnearnedScope(NoTestsRun NoTestsReason.Unstated) @>

[<Fact>]
let ``a missing baseline is the answer — nothing a re-scan could have earned`` () =
    // Only a full-suite RUN earns a baseline, and the daemon widens its next run to one
    // on its own. Re-scanning never could, which is why this was terminal in the loop and
    // is simply the verdict now.
    let absent =
        inputs false Complete (ImpactFiltered(1, 4))
        |> withBaseline (BaselineReading.Absent "none yet")

    test <@ verdict InnerLoop absent = CheckOutcome.NoBaseline "none yet" @>

[<Fact>]
let ``Baseline.describe names the run, when it earned and how many projects`` () =
    let described = Baseline.describe (Baseline.FullSuiteRun BaselineFixtures.ref)

    test
        <@
            described.Contains(BaselineFixtures.runId.ToString("N"))
            && described.Contains "1 project"
        @>

    test <@ (Baseline.describe Baseline.NoTestSuite).Contains "no test suite" @>

// ----------------------------------------------------------------------------
// A run that verified nothing is `RunOutcome.VerifiedNothing` on a
// `Completed` status. It must not count as a failed plugin: a zero-project check
// exits 3 (NO VERDICT), never 1 (failures found).
// ----------------------------------------------------------------------------

[<Fact(Timeout = 15000)>]
let ``a Completed plugin whose run VERIFIED NOTHING is not a failed plugin — the check exits 3, never 1`` () =
    let verifiedNothing: ParsedPluginStatus =
        { Status = StatusView.Completed DateTime.UtcNow
          Subtasks = []
          ActivityTail = []
          LastRun =
            Some
                { StartedAt = DateTime.UtcNow
                  Elapsed = TimeSpan.Zero
                  Outcome = FsHotWatch.Events.VerifiedNothing "0 test project(s) ran, no test executed"
                  Summary = Some "NOTHING VERIFIED: 0 test project(s) ran, no test executed"
                  ActivityTail = []
                  ActivityTrim = FsHotWatch.Events.Untrimmed }
          Diagnostics = DiagnosticCounts.empty }

    let statuses = Map.ofList [ "test-prune", verifiedNothing ]
    test <@ not (CheckInputs.anyPluginFailed statuses) @>

    let zeroProjectCheck =
        { inputs false Complete (NoTestsRun NoTestsReason.Unstated) with
            PluginStatuses = statuses }

    let outcome = verdict InnerLoop zeroProjectCheck
    test <@ outcome = CheckOutcome.UnearnedScope(NoTestsRun NoTestsReason.Unstated) @>
    test <@ exitCode outcome = 3 @>

    // Control: the same inputs with a FAILED plugin are exit 1 — the distinction this
    // verdict refuses to collapse.
    let failed =
        { verifiedNothing with
            Status = StatusView.Failed("boom", DateTime.UtcNow) }

    let failedPlugin =
        { zeroProjectCheck with
            PluginStatuses = Map.ofList [ "test-prune", failed ] }

    test <@ exitCode (verdict InnerLoop failedPlugin) = 1 @>

// The reproduction, as a deterministic unit
// test rather than a harness: `converge` is pure, so the losing sequence can be
// scripted exactly.
//
// WHAT THIS PINS IS TODAY'S BEHAVIOUR, NOT THE DESIRED ONE. It documents the
// defect's surface so the fix has something to flip, and so nobody has to rerun a
// real check to see the shape.

[<Fact(Timeout = 15000)>]
let ``the evidence store keeps an executed run through a later zero-test read`` () =
    // Where the evidence actually lives, and the reason the deleted convergence loop was
    // never the fix for losing it: the fold `observeTestRun` puts EVERY read through
    // `TestRunEvidence`, so an executed attempt is retained on the settled tree and a
    // later quiet read is graded from it. That is a property of the store, not of how
    // many times anything was read, and it survives the loop's deletion untouched.
    let tree =
        FsHotWatch.Cli.IpcOutput.VerifiedTree
            { FsHotWatch.TreeHash.Hash = "sha256:same"
              FileCount = 1
              SkippedCount = 0
              DeclaredCount = 0
              AbsentDeclarationCount = 0 }

    let executed =
        { BaselineFixtures.reportOf (ImpactFiltered(2, 5)) with
            RunId = Some(Guid.Parse "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa") }

    let _, retained =
        FsHotWatch.Cli.IpcOutput.TestRunEvidence.reconcile tree executed None

    let graded, _ =
        FsHotWatch.Cli.IpcOutput.TestRunEvidence.reconcile
            tree
            (BaselineFixtures.reportOf (NoTestsRun NoTestsReason.AlreadyVerified))
            retained

    test <@ graded.RunId = executed.RunId @>
    test <@ graded.Scope = ImpactFiltered(2, 5) @>
    test <@ verdict InnerLoop (inputs false Complete graded.Scope) = CheckOutcome.Clean BaselineFixtures.baseline @>

// ----------------------------------------------------------------------------
// a reading taken without an available PROJECT MODEL.
//
// The incident: a scan raced a re-discovery, analysed a graph with ZERO projects,
// selected nothing, and reported NO TESTS RAN. Zero projects makes coverage vacuously
// complete and the impact set vacuously empty, so every downstream input looked like a
// healthy "nothing to do". These tests pin that no such reading can reach `Clean` — and,
// just as load-bearing, that a HEALTHY model selecting nothing still gets its own,
// unchanged answer rather than the alarm.
// ----------------------------------------------------------------------------

/// Every way of NOT having an available model: the daemon did not say, discovery never
/// completed, a discovery is in flight, and each discovery stage that can produce nothing.
let private unavailableModels: ProjectModelReading list =
    let completed discovered loaded mapped registered =
        ProjectModelReading.Observed(
            FsHotWatch.ProjectModel.ofCompleted
                3L
                { Discovered = discovered
                  Loaded = loaded
                  OptionsMapped = mapped
                  Registered = registered }
        )

    [ ProjectModelReading.NotReported "the daemon did not report its project model"
      ProjectModelReading.Observed FsHotWatch.ProjectModel.Observation.Unobserved
      ProjectModelReading.Observed(FsHotWatch.ProjectModel.Observation.Rediscovering 4L)
      completed 0 0 0 0
      completed 2 0 0 0
      completed 2 2 0 0
      completed 2 2 2 0
      completed -1 2 2 2 ]

let private withModel (model: ProjectModelReading) (i: CheckInputs) : CheckInputs = { i with ProjectModel = model }

[<Fact(Timeout = 15000)>]
let ``the unavailable-model fixtures really are unavailable, and the healthy fixture really is available`` () =
    // Vacuity guard for everything below: a fixture that were secretly available would
    // make "never green" pass for the wrong reason.
    test
        <@
            unavailableModels
            |> List.forall (ProjectModelReading.available >> Option.isNone)
        @>

    test <@ ProjectModelReading.available ProjectModelFixtures.available |> Option.isSome @>

[<Fact(Timeout = 15000)>]
let ``an unavailable project model can NEVER yield a green — in any mode, scope, coverage, baseline or build wait`` () =
    let scopes =
        [ FullSuite(4, None)
          ImpactFiltered(1, 4)
          NoTestsRun NoTestsReason.AlreadyVerified
          NoTestsRun NoTestsReason.Unstated
          ScopeUnknown
          ScopeUnreadable "faulted" ]

    let coverages = [ Complete; Incomplete(uncheckedFiles 3); Unknown ]

    let baselines =
        [ BaselineFixtures.reading
          BaselineReading.NoTestSuite
          BaselineReading.Absent "cold"
          BaselineReading.NotReported ]

    let waits =
        [ BuildWait.NotWaiting
          BuildWait.ArtifactNotProduced
          BuildWait.StaleOutput [ "stale" ] ]

    let evidence =
        [ for coverage in coverages do
              for baseline in baselines do
                  for wait in waits -> coverage, baseline, wait ]

    let outcomes =
        [ for model in unavailableModels do
              for mode in [ InnerLoop; Confirmation ] do
                  for scope in scopes do
                      for coverage, baseline, wait in evidence do
                          let reading =
                              { inputs false coverage scope with
                                  Baseline = baseline
                                  WaitingOnBuild = wait }
                              |> withModel model

                          (model, mode, scope, coverage, baseline, wait), verdict mode reading ]

    // 8 models x 2 modes x 6 scopes x 3 coverages x 4 baselines x 3 waits.
    test <@ List.length outcomes = 3456 @>

    // One assertion over every case: an Unquote `test` per case costs a quotation
    // evaluation each, which put 6912 of them over the Timeout on a loaded machine.
    let wrong =
        outcomes
        |> List.filter (fun ((model, _, _, _, _, _), outcome) ->
            outcome <> CheckOutcome.ModelUnavailable model || exitCode outcome <> 2)

    test <@ List.isEmpty wrong @>

[<Fact(Timeout = 15000)>]
let ``a real failure still reddens over an unavailable model, and a dead host is still named`` () =
    // A crashed plugin or an attributable diagnostic is a claim about the tree whatever
    // the model is doing — the model check refines "nothing failed", it never launders a red.
    for model in unavailableModels do
        test
            <@
                verdict InnerLoop (inputs true Complete (FullSuite(4, None)) |> withModel model) = CheckOutcome.FailuresFound
            @>

        let aborted =
            { inputs false Complete (FullSuite(4, None)) with
                RunnerAborted = RunnerAbort.HostDied [ "killed" ] }
            |> withModel model

        test <@ verdict InnerLoop aborted = CheckOutcome.RunnerAborted [ "killed" ] @>

[<Fact(Timeout = 15000)>]
let ``an unavailable model is the answer — no re-scan could have made one available`` () =
    // A re-scan issued while the model is re-discovering waits for that discovery on the
    // daemon side anyway; one that reads a FAILED model reads the same failure again.
    // Either way the honest answer is the one already in hand: nothing was verified.
    let reading =
        inputs false Complete (FullSuite(4, None))
        |> withModel (ProjectModelReading.Observed(FsHotWatch.ProjectModel.Observation.Rediscovering 9L))

    test <@ verdict Confirmation reading = CheckOutcome.ModelUnavailable reading.ProjectModel @>

[<Fact(Timeout = 15000)>]
let ``POSITIVE CONTROL: an empty selection on a HEALTHY model still says nothing needed re-verifying, and does not alarm``
    ()
    =
    // The required control. Without it, "never report an empty model as green"
    // passes by refusing every empty selection — a worse outcome than the bug, because a
    // warm daemon over an unchanged tree selects nothing on EVERY run.
    let emptySelection =
        inputs false Complete (NoTestsRun NoTestsReason.AlreadyVerified)

    test <@ ProjectModelReading.available emptySelection.ProjectModel |> Option.isSome @>

    for mode in [ InnerLoop; Confirmation ] do
        let outcome = verdict mode emptySelection
        // The answer this reading has always had — the model check does not touch it.
        test <@ outcome = CheckOutcome.UnearnedScope(NoTestsRun NoTestsReason.AlreadyVerified) @>
        test <@ exitCode outcome = 3 @>

        let explanation =
            FsHotWatch.Cli.Verdict.CheckProse.explainOutcome
                (FsHotWatch.Cli.DaemonConfig.DaemonLog.under FsHotWatch.Cli.DaemonConfig.DefaultLogDir)
                outcome
            |> Option.defaultValue ""

        test <@ not (explanation.Contains "PROJECT MODEL") @>

        match
            FsHotWatch.Cli.Verdict.outcomeOfCheck
                (FsHotWatch.Cli.DaemonConfig.DaemonLog.under FsHotWatch.Cli.DaemonConfig.DefaultLogDir)
                outcome
        with
        | FsHotWatch.Cli.Verdict.Incomplete reason -> test <@ reason.Contains "nothing needed re-verifying" @>
        | other -> failwith $"a healthy empty selection must keep its own reading, got %A{other}"

    // And a healthy impact-filtered selection in the inner loop is still the green it was.
    test
        <@
            verdict InnerLoop (inputs false Complete (ImpactFiltered(1, 4))) = CheckOutcome.Clean
                BaselineFixtures.baseline
        @>

[<Fact(Timeout = 15000)>]
let ``a model-unavailable outcome is explained in its own words and recorded as its own verdict kind`` () =
    for model in unavailableModels do
        let outcome = CheckOutcome.ModelUnavailable model

        let explanation =
            FsHotWatch.Cli.Verdict.CheckProse.explainOutcome
                (FsHotWatch.Cli.DaemonConfig.DaemonLog.under FsHotWatch.Cli.DaemonConfig.DefaultLogDir)
                outcome
            |> Option.defaultValue ""

        test <@ explanation.StartsWith("NO VERDICT — PROJECT ", StringComparison.Ordinal) @>
        test <@ explanation.Contains "not an empty test selection" @>
        test <@ not (explanation.Contains "NO TESTS RAN") @>

        match
            FsHotWatch.Cli.Verdict.outcomeOfCheck
                (FsHotWatch.Cli.DaemonConfig.DaemonLog.under FsHotWatch.Cli.DaemonConfig.DefaultLogDir)
                outcome
        with
        | FsHotWatch.Cli.Verdict.ModelUnavailable reason as recorded ->
            test <@ reason = explanation @>
            test <@ FsHotWatch.Cli.Verdict.Outcome.tag recorded = "model-unavailable" @>
        | other -> failwith $"expected a model-unavailable verdict outcome, got %A{other}"

// --- `confirm --fresh` ---

[<Fact>]
let ``only a --fresh confirmation launches a run over evidence it did not launch`` () =
    test <@ not (confirmNeedsNewRun Confirmation Freshness.MayReuse false) @>
    test <@ confirmNeedsNewRun Confirmation Freshness.RequireNewRun false @>
    test <@ not (confirmNeedsNewRun Confirmation Freshness.RequireNewRun true) @>
    test <@ not (confirmNeedsNewRun InnerLoop Freshness.RequireNewRun false) @>

[<Fact>]
let ``a --fresh green graded from a run this confirm did not launch is NoNewRun, exit 3`` () =
    let clean = CheckOutcome.Clean BaselineFixtures.baseline

    match requireNewRun Freshness.RequireNewRun false "run 22" clean with
    | CheckOutcome.NoNewRun reason as refused ->
        test <@ reason.Contains "run 22" @>
        test <@ exitCode refused = 3 @>
    | other -> failwith $"expected NoNewRun, got %A{other}"

    // The run was new, or reuse was allowed: the green stands.
    test <@ requireNewRun Freshness.RequireNewRun true "run 33" clean = clean @>
    test <@ requireNewRun Freshness.MayReuse false "run 22" clean = clean @>
    // A red keeps its own reason: it is already no green.
    test
        <@ requireNewRun Freshness.RequireNewRun false "run 22" CheckOutcome.FailuresFound = CheckOutcome.FailuresFound @>

// --- `confirm --from-records` (FSHW-204) ---

[<Fact>]
let ``--from-records grades only a run this confirm launched to answer from records`` () =
    let records =
        FullSuite(3, Some FsHotWatch.TestPrune.FullSuiteCause.RecordsRequested)

    let whole = FullSuite(3, Some FsHotWatch.TestPrune.FullSuiteCause.Requested)

    test <@ answers Freshness.RecordedOrNewRun true records @>
    test <@ not (answers Freshness.RecordedOrNewRun false records) @>
    // Full scope, but it may rest on a green no verdict graded.
    test
        <@
            not (
                answers
                    Freshness.RecordedOrNewRun
                    true
                    (FullSuite(3, Some FsHotWatch.TestPrune.FullSuiteCause.NoFullSuiteBaseline))
            )
        @>
    // And the other way round: `--fresh` never grades a run that took projects from records.
    test <@ not (answers Freshness.RequireNewRun true records) @>
    test <@ answers Freshness.RequireNewRun true whole @>
    test <@ not (answers Freshness.RequireNewRun false whole) @>
    test <@ answers Freshness.MayReuse false whole @>
    test <@ confirmNeedsNewRun Confirmation Freshness.RecordedOrNewRun false @>
    test <@ not (confirmNeedsNewRun Confirmation Freshness.RecordedOrNewRun true) @>

    match requireNewRun Freshness.RecordedOrNewRun false "run 22" (CheckOutcome.Clean BaselineFixtures.baseline) with
    | CheckOutcome.NoNewRun reason -> test <@ reason.Contains "run 22" && reason.Contains "--from-records" @>
    | other -> failwith $"expected NoNewRun, got %A{other}"

[<Fact>]
let ``unchecked files are named up to the limit, and the rest are counted`` () =
    let names n = [ for i in 1..n -> $"src/F%02d{i}.fs" ]

    let describe count named =
        (FsHotWatch.UncheckedFiles.tryCreate count named).Value
        |> FsHotWatch.UncheckedFiles.describe

    test <@ describe 2 (names 2) = "2 file(s) could not be checked: src/F01.fs, src/F02.fs" @>
    test <@ describe 3 [] = "3 file(s) could not be checked" @>

    let twelve = describe 12 (names 12)
    test <@ twelve.EndsWith "src/F10.fs, and 2 more" @>
    test <@ FsHotWatch.UncheckedFiles.tryCreate 0 [ "src/F01.fs" ] = None @>

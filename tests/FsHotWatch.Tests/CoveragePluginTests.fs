module FsHotWatch.Tests.CoveragePluginTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.PluginHost
open FsHotWatch.Tests.TestHelpers
open CoverageRatchet.Thresholds

module CovPlugin = FsHotWatch.Coverage.CoveragePlugin
module Judgement = FsHotWatch.Coverage.Judgement

/// Minimal Cobertura XML with the given filename and line hits. All non-zero hits = covered.
let private coberturaXml (fileName: string) (lines: (int * int) list) =
    let lineEls =
        lines
        |> List.map (fun (num, hits) -> $"""<line number="{num}" hits="{hits}" />""")
        |> String.concat "\n            "

    $"""<?xml version="1.0" encoding="utf-8"?>
<coverage line-rate="0.5" branch-rate="1" version="1.9">
  <packages>
    <package name="pkg" line-rate="0.5" branch-rate="1">
      <classes>
        <class filename="{fileName}" name="{fileName}" line-rate="0.5" branch-rate="1">
          <lines>
            {lineEls}
          </lines>
        </class>
      </classes>
    </package>
  </packages>
</coverage>"""

/// Minimal thresholds JSON — empty overrides, uses defaults (100%).
let private defaultThresholdsJson = "{}"

/// Thresholds JSON with a per-file override for fileName with given line/branch thresholds.
let private thresholdsJsonWithOverride (fileName: string) (line: int) (branch: int) =
    $"""{{ "overrides": {{ "{fileName}": {{ "line": {line}, "branch": {branch} }} }} }}"""

/// A run that actually EXECUTED a test, unfiltered.
///
/// `Results` must be non-empty: the plugin declines to judge a run that executed
/// nothing, so `Map.empty` here would silently exercise the skip path instead of
/// the check. The degenerate shape has its own helper below.
let private emitRunCompleted (host: PluginHost) =
    host.EmitTestRunCompleted
        { RunId = Guid.NewGuid()
          TotalElapsed = TimeSpan.Zero
          Outcome = Normal
          Results = Map.ofList [ "p1", TestsPassed("ok", false, TimeSpan.Zero) ]
          Verification = Ran RunScope.FullSuite }

/// Nothing executed, yet the run claims full-suite scope.
///
/// `RanFullSuite = true` is deliberately the HARSHER input: TestPrune's own
/// degenerate lifecycles say `false`, but a replayed cache entry or an external
/// producer can still say `true`, and that is the case the guard has to survive.
let private emitRunThatExecutedNothing (host: PluginHost) =
    host.EmitTestRunCompleted
        { RunId = Guid.NewGuid()
          TotalElapsed = TimeSpan.Zero
          Outcome = Normal
          Results = Map.empty
          Verification = NoProjectsSelected }

[<Fact(Timeout = 15000)>]
let ``plugin has correct name`` () =
    let handler = FsHotWatch.Coverage.CoveragePlugin.create "/tmp/ratchet.json" "/tmp"

    test <@ handler.Name = FsHotWatch.PluginFramework.PluginName.create "coverage" @>

[<Fact(Timeout = 15000)>]
let ``plugin subscribes to TestRunCompleted`` () =
    let handler = FsHotWatch.Coverage.CoveragePlugin.create "/tmp/ratchet.json" "/tmp"

    test
        <@
            handler.Subscriptions
            |> Set.contains FsHotWatch.PluginFramework.SubscribeTestRunCompleted
        @>

// ---------------------------------------------------------------------------
// Verdict reliability: an impact-filtered run must NOT gate red. Un-run source
// files read 0.0% (absent), indistinguishable from a genuine zero, so only a
// full-suite run may fail the gate; a filtered run is raise-only.
// ---------------------------------------------------------------------------

let private mkFileResult (fileName: string) (linePct: float) (lineThreshold: float) : FileResult =
    { File =
        { FileName = fileName
          LinePct = linePct
          BranchPct = 100.0
          // CoverageRatchet.Core 0.1.0-alpha.6 carries the covered-line COUNT beside the
          // percentage (it ratchets on counts, which stay stable when the JIT-dependent
          // denominator drifts). A 100-line denominator keeps the two coherent: covered
          // IS the percentage. These tests gate on percentages, so the counts only have
          // to agree with LinePct, not be realistic.
          LinesCovered = int linePct
          LinesTotal = 100
          BranchesCovered = 0
          BranchesTotal = 0 }
      LineThreshold = lineThreshold
      BranchThreshold = 0.0 }

[<Fact(Timeout = 5000)>]
let ``gateVerdict: full-suite shortfall gates (Failed)`` () =
    let below = [ mkFileResult "OutOfDiff.fs" 0.0 100.0 ]

    match
        Judgement.gateVerdict
            RunScope.FullSuite
            (Some
                { Files = below
                  Counts = []
                  Unmeasured = [] })
    with
    | Judgement.Failed failures -> test <@ failures.Files.Length = 1 @>
    | other -> Assert.Fail $"Expected Failed, got {other}"

[<Fact(Timeout = 5000)>]
let ``gateVerdict: filtered shortfall does NOT gate (NotGatedFiltered)`` () =
    let below =
        [ mkFileResult "OutOfDiff1.fs" 0.0 100.0
          mkFileResult "OutOfDiff2.fs" 0.0 100.0 ]

    match
        Judgement.gateVerdict
            RunScope.Partial
            (Some
                { Files = below
                  Counts = []
                  Unmeasured = [] })
    with
    | Judgement.NotGatedFiltered count -> test <@ count = 2 @>
    | other -> Assert.Fail $"Expected NotGatedFiltered, got {other}"

[<Fact(Timeout = 5000)>]
let ``gateVerdict: no shortfall is Passed for a full suite, and a zero notice for a filtered run`` () =
    // A filtered run gates nothing, a pass included (AUTOMATION-1558): its view of the
    // cumulative report must not clear a full-suite red.
    test
        <@
            match Judgement.gateVerdict RunScope.Partial None with
            | Judgement.NotGatedFiltered 0 -> true
            | _ -> false
        @>

    test
        <@
            match Judgement.gateVerdict RunScope.FullSuite None with
            | Judgement.Passed -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``regression: impact-filtered run with stale baseline does not false-red on un-run file`` () =
    withTempDir "coverage" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")

        // An out-of-diff file reading 0.0% (no current coverage, no/stale baseline):
        // 0 of 2 lines hit. 100% default floor ⇒ a raw ratchet check would FAIL it.
        File.WriteAllText(xmlPath, coberturaXml "OutOfDiff.fs" [ (1, 0); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        // Impact-filtered run: a project that RAN, under a filter. A filter narrows
        // which tests run; it does not remove the project from the results, so an
        // empty `Results` here would exercise the skip path, not the downgrade.
        host.EmitTestRunCompleted
            { RunId = Guid.NewGuid()
              TotalElapsed = TimeSpan.Zero
              Outcome = Normal
              Results = Map.ofList [ "p1", TestsPassed("ok", true, TimeSpan.Zero) ]
              Verification = Ran RunScope.Partial }

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Completed _) -> true
                | _ -> false)
            10000

        let status = host.GetStatus("coverage")

        test
            <@
                match status.Value with
                | Completed _ -> true
                | _ -> false
            @>

        let errors = host.GetErrorsByPlugin("coverage")
        test <@ errors.IsEmpty @>)

[<Fact(Timeout = 10000)>]
let ``regression: repeated impact-filtered evaluations of an unchanged commit are stable`` () =
    // The flake was the GATE DECISION varying across identical evaluations of one
    // unchanged commit (✓ / 9 / 85 below-floor). The gate is now a pure function
    // of (ranFullSuite, CheckResult), so repeated evaluation gives one answer.
    let belowFloor =
        [ mkFileResult "OutOfDiff1.fs" 0.0 100.0
          mkFileResult "OutOfDiff2.fs" 0.0 100.0
          mkFileResult "OutOfDiff3.fs" 0.0 100.0 ]

    let verdicts =
        [ for _ in 1..10 ->
              match
                  Judgement.gateVerdict
                      RunScope.Partial
                      (Some
                          { Files = belowFloor
                            Counts = []
                            Unmeasured = [] })
              with
              | Judgement.NotGatedFiltered n -> Some n
              | Judgement.Failed _
              | Judgement.Unreadable _ -> None
              | Judgement.Passed -> Some 0 ]

    test <@ verdicts |> List.forall (fun v -> v = Some 3) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``plugin reports errors when file is below threshold`` () =
    withTempDir "coverage" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")

        // File with 50% line coverage — will fail at 100% default threshold
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false)
            10000

        let errors = host.GetErrorsByPlugin("coverage")
        test <@ not errors.IsEmpty @>

        let fileErrors = errors |> Map.tryFind "MyModule.fs"
        test <@ fileErrors.IsSome @>
        test <@ not fileErrors.Value.IsEmpty @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an impact-filtered run does not clear a full-suite coverage red`` () =
    // The defect: `NotGatedFiltered` cleared every error and recorded a pass. A full
    // suite that went red, followed by any filtered run whose own view was short, read
    // green, though the filtered run gated nothing and so refuted nothing.
    withTempDir "coverage-filtered-keeps-red" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        emitRunCompleted host
        waitUntil (fun () -> host.GetHistory("coverage").Length >= 1) 10000

        host.EmitTestRunCompleted
            { RunId = Guid.NewGuid()
              TotalElapsed = TimeSpan.Zero
              Outcome = Normal
              Results = Map.ofList [ "p1", TestsPassed("ok", true, TimeSpan.Zero) ]
              Verification = Ran RunScope.Partial }

        waitUntil (fun () -> host.GetHistory("coverage").Length >= 2) 10000

        test
            <@
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false
            @>

        test <@ host.GetErrorsByPlugin("coverage") |> Map.containsKey "MyModule.fs" @>

        let status = host.RunCommand("coverage-status", [||]) |> Async.RunSynchronously
        test <@ status.Value.Contains "FAILED" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a checkout under a directory named tests is still measured`` () =
    // The reader's directory rules skip a file under `tests/`. They must see only the
    // directories below the floor file, as the coverageratchet CLI does: judged against
    // the whole absolute path, every file in this checkout would be skipped and the
    // check would pass having read nothing.
    withTempDir "coverage-root" (fun dir ->
        let checkout = Path.Combine(dir, "tests", "checkout")
        let source = Path.Combine(checkout, "src", "MyModule.fs")
        Directory.CreateDirectory(Path.GetDirectoryName source) |> ignore
        let xmlPath = Path.Combine(checkout, "coverage.cobertura.xml")
        let configPath = Path.Combine(checkout, "coverage-ratchet.json")

        File.WriteAllText(xmlPath, coberturaXml source [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) checkout
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath checkout)

        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false)
            10000

        test <@ host.GetErrorsByPlugin("coverage") |> Map.containsKey "MyModule.fs" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a floor file whose reader options cannot be read fails the check`` () =
    // An empty `includedExtensions` list is refused by the reader. The check has then
    // judged nothing, so it must fail rather than pass.
    withTempDir "coverage-unreadable" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")

        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1) ])
        File.WriteAllText(configPath, """{ "includedExtensions": [] }""")

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false)
            10000

        test <@ host.GetErrorsByPlugin("coverage") |> Map.containsKey configPath @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a file below only its branch floor is reported for branches alone`` () =
    withTempDir "coverage-branch-only" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")

        // Every line hit, one of its two branches taken: lines pass, branches fail.
        File.WriteAllText(
            xmlPath,
            (coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
                .Replace(
                    """<line number="2" hits="1" />""",
                    """<line number="2" hits="1" branch="True" condition-coverage="50% (1/2)" />"""
                )
        )

        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false)
            10000

        let messages =
            host.GetErrorsByPlugin("coverage")
            |> Map.tryFind "MyModule.fs"
            |> Option.defaultValue []
            |> List.map (fun e -> e.Message)

        test <@ messages = [ "coverage: branch=50.0% < min 100.0%" ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a run that executed NOTHING reaches no coverage verdict — its full-suite claim is vacuous`` () =
    // The gate is `if ranFullSuite then Failed else NotGatedFiltered`, and
    // `RanFullSuite` is vacuously TRUE for an empty result map — so a run that
    // executed no test could decide whether a shortfall gates. Neither answer is
    // honest: `true` gates on coverage this run did not produce, `false` silently
    // downgrades a real shortfall to a non-gating notice. It must reach no verdict
    // at all, as `Aborted` already does.
    withTempDir "coverage" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")

        // A shortfall that WOULD gate: 50% line coverage against a 100% default.
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        let isFailed () =
            match host.GetStatus("coverage") with
            | Some(Failed _) -> true
            | _ -> false

        emitRunThatExecutedNothing host
        // Quiescence, not a fixed wait. `waitUntil isFailed 2000` would burn the full
        // 2s every run (its condition never becomes true) and prove only that 2s
        // elapsed. This returns the instant the event is drained, and so proves the
        // stronger thing: the plugin CONSUMED the run and still reached no verdict.
        waitForQuiescent host 5000
        test <@ not (isFailed ()) @>

        // POSITIVE CONTROL, and the reason the assertion above means anything: the
        // same fixture, host and threshold, driven by a run that actually executed,
        // must gate. Without it a broken fixture or a plugin that never checks
        // anything would pass the absence assertion just as happily.
        emitRunCompleted host
        waitUntil isFailed 10000
        test <@ isFailed () @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``plugin clears errors when all files pass`` () =
    withTempDir "coverage" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")

        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        // Override to require only 50% so the file passes
        File.WriteAllText(configPath, thresholdsJsonWithOverride "MyModule.fs" 50 0)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Completed _) -> true
                | _ -> false)
            10000

        let status = host.GetStatus("coverage")

        test
            <@
                match status.Value with
                | Completed _ -> true
                | _ -> false
            @>

        let errors = host.GetErrorsByPlugin("coverage")
        test <@ errors.IsEmpty @>)

// The no-XML path costs a FIXED ~5s: `pollForFiles searchDir 50 100` walks the tree
// 50 times at 100ms apart before giving up, and this test cannot seed a cobertura to
// skip it — that floor IS the path under test. Measured 5122ms idle; under `mise run
// ci`, which fans `test-direct` out alongside `compile` and `lint-project`, the same
// 5s of `Async.Sleep` dilated past 10s on a saturated thread pool. Hence a bound that
// is a multiple of the floor, not 2x it: 30s is 6x.
[<Fact(Timeout = 45000)>]
let ``a full-suite run with no coverage XML found goes red, naming the floor file`` () =
    // This test used to pin the opposite: a full suite that left no report reached
    // `Completed` with no errors, a pass over zero files. It is `Unreadable` now.
    withTempDir "coverage" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        // Subscribe before emitting, and assert the wait: a wait that merely EXPIRES
        // would be indistinguishable from one that succeeded.
        let completion = beginAwaitTerminal host "coverage"

        emitRunCompleted host

        let observed = completion.Wait(TimeSpan.FromSeconds 30.0)

        if not observed then
            let last = host.GetStatus("coverage")
            failwithf "coverage never reached a terminal status on the no-XML path. Last status: %A" last

        test
            <@
                match completion.Result with
                | Failed _ -> true
                | _ -> false
            @>

        test <@ host.GetErrorsByPlugin("coverage") |> Map.containsKey configPath @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``plugin ignores aborted test runs`` () =
    withTempDir "coverage" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        host.EmitTestRunCompleted
            { RunId = Guid.NewGuid()
              TotalElapsed = TimeSpan.Zero
              Outcome = Aborted "timeout"
              Results = Map.empty
              Verification = NoProjectsSelected }

        // Quiescence rather than a fixed sleep: proves the event WAS drained.
        waitForQuiescent host 5000

        let status = host.GetStatus("coverage")

        test
            <@
                match status with
                | Some(Failed _) -> false
                | _ -> true
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an aborted run is ignored even when it executed and covered the whole suite`` () =
    // The abort is what disqualifies it, NOT the absence of a verification: a run
    // cancelled after some projects reported carries real results and a real
    // `Ran FullSuite`, so it is the one aborted shape that would reach the gate if
    // the `Aborted` arm were ever narrowed to "and nothing ran". Its coverage is a
    // partial artefact of an interrupted run and must not gate a shortfall.
    withTempDir "coverage" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        // A shortfall that WOULD gate if this run were judged.
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        let results = Map.ofList [ "p1", TestsPassed("ok", false, TimeSpan.Zero) ]

        host.EmitTestRunCompleted
            { RunId = Guid.NewGuid()
              TotalElapsed = TimeSpan.Zero
              Outcome = Aborted "cancelled after the first project"
              Results = results
              Verification = RunVerification.ofResults results }

        waitForQuiescent host 5000

        test
            <@
                match host.GetStatus("coverage") with
                | Some(Failed _) -> false
                | _ -> true
            @>)

// ---------------------------------------------------------------------------
// The coverage check is VISIBLE while it runs.
//
// Claiming the exclusive slot with NO preceding `Running` rendered coverage's
// status as ✓ while it was still running. The framework now reports `Running` at
// the claim, and the run's terminal lands in coverage's activity history.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage records the completed run in its activity history`` () =
    withTempDir "coverage-gen" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        // Never run ⇒ no run record.
        test <@ host.GetHistory("coverage").IsEmpty @>

        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Completed _) -> true
                | _ -> false)
            15000

        test <@ host.GetHistory("coverage").Length = 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a coverage failure carries a verdict with an honest elapsed and a UTC timestamp`` () =
    withTempDir "coverage-utc" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        // 50% line coverage against the 100% default floor ⇒ gated failure.
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let before = DateTime.UtcNow
        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false)
            15000

        match host.GetStatus("coverage") with
        | Some(Failed(_, at, v)) ->
            test <@ v.Summary.Contains "1 file(s) below threshold: MyModule.fs" @>
            // The timestamp is UTC. A `DateTime.Now` here mixes into UTC arithmetic
            // and skews or NEGATES the elapsed a human reads when coverage gates
            // them; a local reading in a non-UTC zone lands outside this window.
            let after = DateTime.UtcNow
            test <@ at >= before && at <= after @>
        | other -> failwithf "expected Failed with a verdict, got %A" other)

// ---------------------------------------------------------------------------
// `coverage-ratchet` runs on the MAILBOX, under the same exclusive slot as the check.
//
// Rewriting the thresholds config from the IPC thread can race a check that is
// READING that very file — an IPC command doing work outside the daemon's
// accounting. The command only `Post`s; the handler claims the slot, so the
// rewrite and the check are serialised.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-ratchet rewrites the thresholds config through the mailbox`` () =
    withTempDir "coverage-ratchet" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        let reply = host.RunCommand("coverage-ratchet", [| "" |]) |> Async.RunSynchronously

        test <@ reply.IsSome @>
        test <@ reply.Value.Contains "thresholds updated" @>

        // WHAT coverageratchet chooses to tighten is its policy, not this plugin's;
        // all this asserts is that the rewrite happened.
        let written = File.ReadAllText(configPath)
        test <@ written <> defaultThresholdsJson @>

        // … and that it went through the MAILBOX, so the daemon can see it: Running
        // at the claim, then a terminal verdict in the run history.
        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Completed _) -> true
                | _ -> false)
            10000

        match host.GetStatus("coverage") with
        | Some(Completed(_, v)) -> test <@ v.Summary.Contains "thresholds updated" @>
        | other -> failwithf "expected Completed carrying the ratchet verdict, got %A" other

        test <@ host.GetHistory("coverage").Length = 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-ratchet with an explicit config path argument targets that file`` () =
    withTempDir "coverage-ratchet-arg" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let defaultConfig = Path.Combine(dir, "coverage-ratchet.json")
        let explicitConfig = Path.Combine(dir, "other-thresholds.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(defaultConfig, defaultThresholdsJson)
        File.WriteAllText(explicitConfig, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create defaultConfig dir)

        let reply =
            host.RunCommand("coverage-ratchet", [| explicitConfig |])
            |> Async.RunSynchronously

        test <@ reply.Value.Contains explicitConfig @>
        test <@ File.ReadAllText(explicitConfig) <> defaultThresholdsJson @>
        test <@ File.ReadAllText(defaultConfig) = defaultThresholdsJson @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-ratchet with no arguments targets the configured file`` () =
    withTempDir "coverage-ratchet-noargs" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        let reply = host.RunCommand("coverage-ratchet", [||]) |> Async.RunSynchronously

        test <@ reply.Value.Contains configPath @>
        test <@ File.ReadAllText(configPath) <> defaultThresholdsJson @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-ratchet reports honestly when there is no coverage XML to ratchet from`` () =
    withTempDir "coverage-ratchet-noxml" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        let reply = host.RunCommand("coverage-ratchet", [| "" |]) |> Async.RunSynchronously

        test <@ reply.Value.Contains "no coverage.cobertura.xml found" @>
        test <@ File.ReadAllText(configPath) = defaultThresholdsJson @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-ratchet refuses to rewrite a floor file whose reader options cannot be read`` () =
    withTempDir "coverage-ratchet-unreadable" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        let floors = """{ "includedExtensions": [] }"""
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, floors)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        let reply = host.RunCommand("coverage-ratchet", [| "" |]) |> Async.RunSynchronously

        test <@ reply.Value.StartsWith "coverage-ratchet failed:" @>
        test <@ File.ReadAllText(configPath) = floors @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-ratchet that throws replies with the failure instead of hanging the caller`` () =
    withTempDir "coverage-ratchet-throws" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, defaultThresholdsJson)
        // A directory where the floor file should be: reading it throws.
        let notAFile = Path.Combine(dir, "floors-dir")
        Directory.CreateDirectory notAFile |> ignore

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        let reply =
            host.RunCommand("coverage-ratchet", [| notAFile |]) |> Async.RunSynchronously

        test <@ reply.Value.StartsWith "coverage-ratchet failed:" @>
        test <@ Directory.Exists notAFile @>)

[<Fact(Timeout = 5000)>]
let ``an event the plugin does not subscribe to leaves its state alone`` () =
    let handler = CovPlugin.create "coverage-ratchet.json" "."

    let after =
        handler.Update Unchecked.defaultof<_> handler.Init (BuildCompleted BuildSucceeded)
        |> Async.RunSynchronously

    test <@ obj.ReferenceEquals(after, handler.Init) @>

/// The plugin over `dir`, whose every look for a report waits until the test opens `gate`: a
/// check with no report on disk is in flight exactly until then, whatever the machine's load.
let private createHeld (gate: System.Threading.Tasks.TaskCompletionSource) (configPath: string) (dir: string) =
    CovPlugin.createSetsPausing
        (fun _ -> Async.AwaitTask gate.Task)
        [ { ConfigPath = configPath
            Reports = FsHotWatch.Coverage.Judgement.CoverageReports.SearchUnder dir } ]

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-ratchet REFUSES to race a check that is reading the file it rewrites`` () =
    // With no XML on disk, the check holds the "coverage-check" slot until the gate
    // opens — a deterministic way to have a run in flight. The
    // ratchet's claim is then refused (SlotBusy) and it says so, rather than
    // rewriting the config under a live reader.
    withTempDir "coverage-ratchet-race" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        let gate = System.Threading.Tasks.TaskCompletionSource()
        host.RegisterHandler(createHeld gate configPath dir)

        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Running _) -> true
                | _ -> false)
            10000

        let reply = host.RunCommand("coverage-ratchet", [| "" |]) |> Async.RunSynchronously

        test <@ reply.Value.Contains "a coverage check is in flight" @>
        // The config was NOT rewritten under the live reader.
        test <@ File.ReadAllText(configPath) = defaultThresholdsJson @>

        // Let the check settle so the temp dir can be cleaned.
        gate.SetResult()
        waitUntil (fun () -> not (host.AnyPluginBusy())) 20000)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``triggers refused while a check is in flight are coalesced into one later check`` () =
    // The `SlotBusy` arm of the check trigger. A refused trigger is KEPT: the runs it
    // speaks for produced coverage nothing has judged, and no later event re-requests
    // it. So the holder's result fold runs it — once, however many triggers were
    // refused, because they all describe the same cobertura on disk.
    withTempDir "coverage-double-trigger" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        let gate = System.Threading.Tasks.TaskCompletionSource()
        host.RegisterHandler(createHeld gate configPath dir)

        emitRunCompleted host

        // With no coverage XML on disk the check holds the slot until the gate opens, so
        // the triggers below are refused without racing anything.
        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Running _) -> true
                | _ -> false)
            10000

        // Three more triggers while the first check holds the slot.
        emitRunCompleted host
        emitRunCompleted host
        emitRunCompleted host

        gate.SetResult()
        waitUntilOr "both checks to settle" (fun () -> not (host.AnyPluginBusy())) HangWaitMs

        // The first check, plus ONE for everything refused behind it — not three, and
        // not the zero the dropped trigger used to leave.
        test <@ host.GetHistory("coverage").Length = 2 @>)

// ---------------------------------------------------------------------------
// `coverage-status` — the human-facing answer to "what did coverage decide?".
//
// Each of its three states is a distinct claim, and "no check has run yet" is the
// one that must not be confusable with "OK" — the same absence-read-as-success
// shape this area exists to prevent, one surface over.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-status distinguishes never-run from OK from FAILED`` () =
    withTempDir "coverage" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        let status () =
            host.RunCommand("coverage-status", [||]) |> Async.RunSynchronously

        // Nothing has run: it must say so, not report OK.
        test <@ status () = Some "coverage: no check run yet" @>

        // A passing check. 100% line coverage against a 50% override.
        File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"), coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, thresholdsJsonWithOverride "MyModule.fs" 50 0)
        emitRunCompleted host
        waitUntil (fun () -> status () = Some "coverage: OK") 10000
        test <@ status () = Some "coverage: OK" @>

        // A shortfall against the default 100% floor flips it, and the message
        // points at where the detail lives.
        File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"), coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)
        emitRunCompleted host

        waitUntil (fun () -> status () = Some "coverage: FAILED (run `fshw errors` for details)") 10000
        test <@ status () = Some "coverage: FAILED (run `fshw errors` for details)" @>)

// ---------------------------------------------------------------------------
// COVERAGE's honest control: it never participates in the cache
// ---------------------------------------------------------------------------
//
// The other three plugins get a cold-vs-cached ledger comparison. Coverage
// cannot: it is deliberately non-cacheable (`CacheKey = None`), because its
// result is a function of the Cobertura XML the preceding test run just wrote —
// files no key it could compute covers. Handing it a synthetic cache entry would
// prove something about a fixture rather than about production.
//
// So the property to pin is the ABSENCE, and the absence has to be pinned where
// it bites: `handler.CacheKey = None` makes the dispatch loop compute no key at
// all, which is what makes replay AND store impossible. Asserting the field
// alone would leave "and therefore the framework never touches the cache" as an
// unchecked inference — so the cache itself is instrumented and asked.

/// A task cache that counts every framework lookup and store. Delegates
/// everything; the counters are the whole point.
type private CountingTaskCache(inner: FsHotWatch.TaskCache.ITaskCache) =
    let mutable gets = 0
    let mutable sets = 0

    member _.Gets = System.Threading.Volatile.Read(&gets)
    member _.Sets = System.Threading.Volatile.Read(&sets)

    interface FsHotWatch.TaskCache.ITaskCache with
        member _.TryGet compositeKey cacheKey =
            System.Threading.Interlocked.Increment(&gets) |> ignore
            inner.TryGet compositeKey cacheKey

        // Counted too, and this is the member the framework actually calls: counting
        // only `TryGet` would let the "never reads the cache" claim pass vacuously.
        member _.Lookup compositeKey cacheKey =
            System.Threading.Interlocked.Increment(&gets) |> ignore
            inner.Lookup compositeKey cacheKey

        member _.Set compositeKey cacheKey result =
            System.Threading.Interlocked.Increment(&sets) |> ignore
            inner.Set compositeKey cacheKey result

        member _.Clear() = inner.Clear()
        member _.ClearPlugin plugin = inner.ClearPlugin plugin
        member _.ClearFile file = inner.ClearFile file
        member _.ClearPluginFile plugin file = inner.ClearPluginFile plugin file

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the coverage plugin never reads or writes the task cache`` () =
    withTempDir "coverage-noncacheable" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(configPath, thresholdsJsonWithOverride "MyModule.fs" 50 0)
        File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"), coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])

        let counting = CountingTaskCache(FsHotWatch.TaskCache.InMemoryTaskCache())

        let host =
            PluginHost(Unchecked.defaultof<_>, dir, taskCache = (counting :> FsHotWatch.TaskCache.ITaskCache))

        let handler = CovPlugin.create configPath dir

        // The declaration, pinned so a future "let's cache coverage too" has to
        // come back through this test and its reasoning.
        test <@ handler.CacheKey.IsNone @>

        host.RegisterHandler(handler)

        // NO out-of-batch sentinel here, deliberately. The other three controls seed
        // one because their question is what a REPLAY does to the ledger. Coverage has
        // no replay — and it clears wholesale on every check anyway (`ClearAllErrors`
        // before re-reporting the shortfalls), so a surviving-sentinel assertion would
        // be false and a cleared-sentinel assertion would be about `ClearAllErrors`,
        // not about the cache. The cache key's ABSENCE is the whole property.

        let status () =
            host.RunCommand("coverage-status", [||]) |> Async.RunSynchronously

        // Two identical runs, the second dispatched only once the first has landed
        // — for any cacheable plugin that second one is a hit.
        //
        // POSITIVE CONTROL, and the reason the wait is on `coverage: OK` rather than
        // on a terminal status: the plugin starts Idle, so a terminal-status poll can
        // return before the first check even begins, and "the cache was never touched"
        // would then be a true statement about a plugin that never ran.
        emitRunCompleted host
        let ranCold = waitUntilTrue (fun () -> status () = Some "coverage: OK") 15000
        test <@ ranCold @>

        emitRunCompleted host
        let settled = waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 15000
        test <@ settled @>
        let afterSecond = status ()
        test <@ afterSecond = Some "coverage: OK" @>

        // Never replayed ...
        let summary = terminalSummaryOf host "coverage"
        test <@ not (summary.Contains "(cached)") @>
        // ... and never even consulted. `None` short-circuits before the lookup, so
        // both counters stay at zero rather than merely missing.
        test <@ counting.Gets = 0 @>
        test <@ counting.Sets = 0 @>)

// ---------------------------------------------------------------------------
// A refused claim on "coverage-check" must not DROP the trigger.
//
// The key is held from the claim until the run's RESULT FOLD commits, not until
// the worker finishes: `PluginWorkOwner.completeRun` turns the lane's holder from
// `Worker` into `Folding`, and `tryClaim` refuses any lane that exists. So a
// `TestRunCompleted` folded between a check finishing and its `CheckDone`
// committing is refused while `IsRunning "coverage-check"` reads false — and a
// refused trigger that is only logged is coverage for the newest test run that is
// never judged, with nothing left to re-request it.
//
// These drive that window directly — the refusal is the stub's answer, not a
// race to be slept on.
// ---------------------------------------------------------------------------

module PF = FsHotWatch.PluginFramework

/// A context whose `RunExclusive` answers `claim` and records what it was handed.
/// `IsRunning` is false throughout: that IS the fold window — no worker is live,
/// yet the key is held.
let private stubCoverageCtx
    (claim: string -> Async<CovPlugin.CoverageMsg> -> PF.RunClaim)
    : PF.PluginCtx<CovPlugin.CoverageMsg> =
    { ReportStatus = ignore
      ReportErrors = fun _ _ -> ()
      ClearErrors = ignore
      ClearAllErrors = ignore
      EmitBuildCompleted = ignore
      EmitTestRunStarted = ignore
      EmitTestProgress = ignore
      EmitTestRunCompleted = ignore
      EmitCommandCompleted = ignore
      Checker = Unchecked.defaultof<_>
      RepoRoot = "/tmp"
      Post = ignore
      EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
      StartSubtask = fun _ _ -> ()
      UpdateSubtask = fun _ _ -> ()
      EndSubtask = ignore
      ReportProgress = ignore
      AwaitAdmission = FsHotWatch.PluginFramework.Admission.unobserved
      Log = ignore
      CompleteWithTimeout = ignore
      WithholdFromCache = ignore
      RunExclusive = claim
      Processes = None
      RunExclusiveShared = fun _ _ _ _ _ -> failwith "coverage takes no shared lease"
      SlotHolder = fun _ -> PF.SlotHolder.Free
      DeclareBoundedWork = PF.BoundedWork.undeclared
      FcsSuppressedCodes = Set.empty
      ProjectGraph = PF.ProjectGraphAccessor.none }

/// A completed run that PROVED `scope` — the input the check trigger reads.
let private runCompleted (scope: RunScope) =
    let wasFiltered = (scope = RunScope.Partial)

    TestRunCompleted
        { RunId = Guid.NewGuid()
          TotalElapsed = TimeSpan.Zero
          Outcome = Normal
          Results = Map.ofList [ "p1", TestsPassed("ok", wasFiltered, TimeSpan.Zero) ]
          Verification = Ran scope }

[<Fact(Timeout = 15000)>]
let ``a trigger refused while a finished check's fold holds the key is retained`` () =
    let handler = CovPlugin.create "/tmp/ratchet.json" "/tmp"
    let refused = stubCoverageCtx (fun _ _ -> PF.SlotBusy)

    let owed =
        handler.Update refused handler.Init (runCompleted RunScope.Partial)
        |> Async.RunSynchronously

    test <@ owed.Owed |> Option.map fst = Some RunScope.Partial @>

    // Positive control on the same path: an accepted claim owes nothing, so the
    // retention above is the refusal's doing and not an unconditional write.
    let accepted =
        handler.Update (stubCoverageCtx (fun _ _ -> PF.Claimed)) handler.Init (runCompleted RunScope.Partial)
        |> Async.RunSynchronously

    test <@ accepted.Owed = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the trigger retained behind a finished check is run by that check's result fold`` () =
    withTempDir "coverage-owed-drained" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        // One file below the default 100% floor: the drained check has something to
        // judge, so its verdict names the scope it ran under.
        File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"), coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let handler = CovPlugin.create configPath dir

        // The newer test run arrives while the key is held: impact-FILTERED, unlike
        // the full-suite run whose fold holds it.
        let retained =
            handler.Update (stubCoverageCtx (fun _ _ -> PF.SlotBusy)) handler.Init (runCompleted RunScope.Partial)
            |> Async.RunSynchronously

        test <@ retained.Owed |> Option.map fst = Some RunScope.Partial @>

        let mutable scheduled: (string * Async<CovPlugin.CoverageMsg>) option = None

        let holderFold =
            stubCoverageCtx (fun key work ->
                scheduled <- Some(key, work)
                PF.Claimed)

        // The finished check's own result fold: it holds the key, so its claim is the
        // one that can start the retained trigger.
        let drained =
            handler.Update
                holderFold
                retained
                (Custom(CovPlugin.CheckDone(Judgement.Judged Judgement.Passed, TimeSpan.Zero)))
            |> Async.RunSynchronously

        test <@ drained.Owed = None @>
        // The holder's own verdict still lands — draining does not eat it.
        test <@ drained.LastCheckPassed = Some true @>

        match scheduled with
        | None -> Assert.Fail "the retained trigger must reach a coverage check"
        | Some(key, work) ->
            test <@ key = "coverage-check" @>

            // And it checks for the NEWER run: the shortfall is gated by the retained
            // `Partial` scope (a notice), not by the full-suite holder's (a red).
            match work |> Async.RunSynchronously with
            | CovPlugin.CheckDone(Judgement.Judged(Judgement.NotGatedFiltered count), _) -> test <@ count = 1 @>
            | other -> Assert.Fail $"expected the retained Partial trigger's verdict, got {other}")


[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a check whose work throws still folds, and its fold runs the trigger retained behind it`` () =
    // AUTOMATION-1078. A check that FAULTS (here: a report that is not XML) used to fold
    // nothing, so a trigger refused while it held the key waited for an unrelated later
    // test run. Its declared failure fold is a red verdict that drains `Owed` like any
    // other result.
    withTempDir "coverage-faulted-check-drains" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(configPath, defaultThresholdsJson)
        File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"), "<coverage><not-closed>")

        let handler = CovPlugin.create configPath dir
        let mutable launched: (string * Async<CovPlugin.CoverageMsg>) list = []

        let capturing =
            stubCoverageCtx (fun key work ->
                launched <- launched @ [ key, work ]
                PF.Claimed)

        // The full-suite run's check is launched...
        let checking =
            handler.Update capturing handler.Init (runCompleted RunScope.FullSuite)
            |> Async.RunSynchronously

        // ...and a newer run's trigger is refused while it holds the key.
        let retained =
            handler.Update (stubCoverageCtx (fun _ _ -> PF.SlotBusy)) checking (runCompleted RunScope.Partial)
            |> Async.RunSynchronously

        test <@ retained.Owed |> Option.map fst = Some RunScope.Partial @>

        let faultedWork = launched |> List.exactlyOne |> snd

        let failure =
            try
                faultedWork |> Async.RunSynchronously |> ignore
                None
            with ex ->
                Some ex

        // Positive control: the fixture really does fault the check's work.
        test <@ failure.IsSome @>

        match PF.PluginWork.failureFoldOf faultedWork with
        | None -> Assert.Fail "a coverage check must declare the fold its failure delivers"
        | Some failureFold ->
            let statuses = ResizeArray<PluginStatus>()

            let folding =
                { capturing with
                    ReportStatus = statuses.Add }

            let drained =
                handler.Update folding retained (Custom(failureFold failure.Value))
                |> Async.RunSynchronously

            // The fault is a red verdict, never a pass...
            test <@ drained.LastCheckPassed = Some false @>

            test
                <@
                    statuses
                    |> Seq.exists (fun s ->
                        match s with
                        | Failed _ -> true
                        | _ -> false)
                @>

            // ...and the retained trigger started from this fold, with no further event.
            test <@ drained.Owed = None @>
            test <@ launched.Length = 2 @>
            test <@ fst launched[1] = "coverage-check" @>)
// ---------------------------------------------------------------------------
// Named reports, count floors and freshness: what a run's coverage is judged as.
// A check over named reports judges exactly what `coverageratchet check` judges on the
// same files (percentage floors AND count floors), only for a full-suite run, and only
// on reports that run wrote.
// ---------------------------------------------------------------------------

/// Floors for `MyModule.fs`: percentage floors `line`/`branch`, and a count floor of
/// `coveredLines` when given.
let private floorsJson (line: int) (coveredLines: int option) =
    let counts =
        match coveredLines with
        | Some n ->
            $""", "countFloors": {{ "MyModule.fs": [ {{ "coveredLines": {n}, "coveredBranches": 0, "reason": "test" }} ] }}"""
        | None -> ""

    $"""{{ "overrides": {{ "MyModule.fs": {{ "line": {line}, "branch": 0 }} }}{counts} }}"""

/// What `coverageratchet check` decides on `xmlPath` under `configPath`: the files below a
/// percentage floor and the files below a count floor, by name.
let private cliVerdict (configPath: string) (xmlPath: string) =
    let options = loadReaderOptions configPath |> Result.defaultWith failwith

    let coverage =
        (CoverageRatchet.Cobertura.readReports options [ File.ReadAllText xmlPath ]).Lines
        |> CoverageRatchet.Cobertura.buildCoverage

    let config = loadConfig configPath

    let files =
        match check config coverage with
        | AllPassed -> []
        | SomeFailed results -> results |> List.map _.File.FileName

    let counts =
        match checkCounts config coverage with
        | CountsAllPassed -> []
        | CountsFailed results -> results |> List.map _.File.FileName

    files, counts

/// The plugin's decision on the same inputs, in the same shape.
let private pluginVerdict (judgement: Judgement.CoverageJudgement) =
    match judgement with
    | Judgement.Judged Judgement.Passed -> Some([], [])
    | Judgement.Judged(Judgement.Failed f) ->
        Some(f.Files |> List.map _.File.FileName, f.Counts |> List.map _.File.FileName)
    | other -> failwith $"expected Passed or Failed, got %A{other}"

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(0, -1)>] // every floor holds
[<InlineData(100, -1)>] // below the line percentage floor only
[<InlineData(0, 2)>] // below the covered-lines count floor only
[<InlineData(100, 2)>] // below both
let ``a full-suite run judges its named report exactly as coverageratchet check does`` (line: int, coveredLines: int) =
    withTempDir "coverage-parity" (fun dir ->
        let xmlPath = Path.Combine(dir, "report.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        let startedAt = DateTime.UtcNow.AddMinutes -1.0
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, floorsJson line (if coveredLines < 0 then None else Some coveredLines))

        let judged =
            Judgement.judge configPath (Judgement.CoverageReports.Named [ xmlPath ]) RunScope.FullSuite startedAt []

        test <@ pluginVerdict judged = Some(cliVerdict configPath xmlPath) @>)

/// A report in the shape the test platform's coverage collector writes: each line listed
/// under its method AND again under its class, branch lines carrying `condition-coverage`
/// and a `<conditions>` child. Lines are `(number, hits, (covered, total) branches)`.
let private collectorReportXml (fileName: string) (lines: (int * int * (int * int) option) list) =
    let lineEl (number, hits, branches) =
        match branches with
        | Some(covered, total) ->
            let percent = covered * 100 / total

            $"""<line number="{number}" hits="{hits}" branch="True" condition-coverage="{percent}%% ({covered}/{total})">
                  <conditions><condition number="0" type="jump" coverage="{percent}%%" /></conditions>
                </line>"""
        | None -> $"""<line number="{number}" hits="{hits}" branch="False" />"""

    let lineEls = lines |> List.map lineEl |> String.concat "\n"

    $"""<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<coverage line-rate="0.75" branch-rate="0.5" version="1.9">
  <packages>
    <package name="pkg" line-rate="0.75" branch-rate="0.5">
      <classes>
        <class name="Pkg.Module" filename="{fileName}" line-rate="0.75" branch-rate="0.5">
          <methods>
            <method name="detail" signature="()" line-rate="0.75" branch-rate="0.5">
              <lines>{lineEls}</lines>
            </method>
          </methods>
          <lines>{lineEls}</lines>
        </class>
      </classes>
    </package>
  </packages>
</coverage>"""

/// The lines the gate's own report gave `FloorFailures.countDetail` in `Judgement.fs`: two
/// half-covered branch lines and one line never run.
let private countDetailExcerpt =
    [ 69, 1, Some(1, 2); 70, 1, None; 71, 1, Some(1, 2); 72, 0, None ]

/// Floors for `MyModule.fs`: percentage floors, and count floors of covered lines and
/// covered branches.
let private countFloorsJson (line: int) (branch: int) (coveredLines: int) (coveredBranches: int) =
    $"""{{ "overrides": {{ "MyModule.fs": {{ "line": {line}, "branch": {branch} }} }},
          "countFloors": {{ "MyModule.fs": [ {{ "coveredLines": {coveredLines}, "coveredBranches": {coveredBranches}, "reason": "test" }} ] }} }}"""

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(0, 0, 3, 2)>] // every floor holds
[<InlineData(0, 0, 3, 3)>] // below the covered-branches count floor only
[<InlineData(0, 60, 4, 2)>] // below the branch percentage floor and the covered-lines count floor
[<InlineData(100, 100, 4, 3)>] // below everything
let ``a collector-shaped report is judged exactly as coverageratchet check does``
    (line: int, branch: int, coveredLines: int, coveredBranches: int)
    =
    withTempDir "coverage-parity-collector" (fun dir ->
        let xmlPath = Path.Combine(dir, "report.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, collectorReportXml (Path.Combine(dir, "src", "MyModule.fs")) countDetailExcerpt)
        File.WriteAllText(configPath, countFloorsJson line branch coveredLines coveredBranches)

        let judged =
            Judgement.judge
                configPath
                (Judgement.CoverageReports.Named [ xmlPath ])
                RunScope.FullSuite
                (DateTime.UtcNow.AddMinutes -1.0)
                []

        test <@ pluginVerdict judged = Some(cliVerdict configPath xmlPath) @>)

/// The failing floors of a collector-shaped `MyModule.fs` under `floors`, as the plugin
/// reports them per file.
let private detailsUnder (floors: string) =
    withTempDir "coverage-details" (fun dir ->
        let xmlPath = Path.Combine(dir, "report.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, collectorReportXml (Path.Combine(dir, "src", "MyModule.fs")) countDetailExcerpt)
        File.WriteAllText(configPath, floors)

        match
            Judgement.judge
                configPath
                (Judgement.CoverageReports.Named [ xmlPath ])
                RunScope.FullSuite
                (DateTime.UtcNow.AddMinutes -1.0)
                []
        with
        | Judgement.Judged(Judgement.Failed failures) -> Judgement.FloorFailures.details failures
        | other -> failwith $"expected Failed, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a covered-branches shortfall is named with its covered count`` () =
    test <@ detailsUnder (countFloorsJson 0 0 3 3) = [ "MyModule.fs", "covered branches 2 < 3" ] @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every floor a file misses is named in one detail, percentage floors first`` () =
    test
        <@
            detailsUnder (countFloorsJson 100 100 4 3) = [ "MyModule.fs",
                                                           "line=75.0% < min 100.0%, branch=50.0% < min 100.0%, covered lines 3 < 4, covered branches 2 < 3" ]
        @>

/// Floors for `MyModule.fs` (which the report below measures) and for `Gone.fs` (which
/// it does not): a percentage floor, a count floor, or both, on `Gone.fs`.
let private floorsWithAbsentFile (percentage: bool) (count: bool) =
    let overrides =
        [ "\"MyModule.fs\": { \"line\": 0, \"branch\": 0 }"
          if percentage then
              "\"Gone.fs\": { \"line\": 50, \"branch\": 0 }" ]
        |> String.concat ", "

    let counts =
        if count then
            """, "countFloors": { "Gone.fs": [ { "coveredLines": 1, "coveredBranches": 0, "reason": "test" } ] }"""
        else
            ""

    $"""{{ "overrides": {{ %s{overrides} }}%s{counts} }}"""

/// Judge a report that measures only `MyModule.fs` against `floors`, as a run of `scope`
/// that found it under its search directory (the shape whose scope is judged at all
/// for a filtered run: `Named` reports skip one).
let private judgeMyModuleOnly (scope: RunScope) (floors: string) =
    withTempDir "coverage-unmeasured" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, floors)

        Judgement.judge
            configPath
            (Judgement.CoverageReports.SearchUnder dir)
            scope
            (DateTime.UtcNow.AddMinutes -1.0)
            [ xmlPath ])

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(true, false, "percentage floor")>]
[<InlineData(false, true, "count floor")>]
[<InlineData(true, true, "percentage + count floor")>]
let ``a full-suite report with no row for a floored file fails, naming that file``
    (percentage: bool, count: bool, kind: string)
    =
    // A file absent from the report used to be graded by nobody: the report decided the
    // file set, so a report written by another process, covering fewer assemblies,
    // passed as if every floor held. `coverageratchet check` already exits 2 on this
    // ("UNMEASURED floors"); the daemon's check must not be the weaker gate.
    match judgeMyModuleOnly RunScope.FullSuite (floorsWithAbsentFile percentage count) with
    | Judgement.Judged(Judgement.Failed failures) ->
        test <@ Judgement.FloorFailures.details failures = [ "Gone.fs", $"no row in the coverage report (%s{kind})" ] @>
    | other -> failwith $"expected Failed, got %A{other}"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a full-suite report with a row for every floored file passes`` () =
    // Positive control for the test above: the same floors, with nothing absent.
    test <@ pluginVerdict (judgeMyModuleOnly RunScope.FullSuite (floorsWithAbsentFile false false)) = Some([], []) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an impact-filtered run missing a floored file is a notice, not a gate`` () =
    // A filtered run measures only what it ran, so an absent file is expected there; the
    // next full-suite run is the one that must speak to every floor.
    match judgeMyModuleOnly RunScope.Partial (floorsWithAbsentFile true true) with
    | Judgement.Judged(Judgement.NotGatedFiltered 1) -> ()
    | other -> failwith $"expected NotGatedFiltered 1, got %A{other}"

[<Fact(Timeout = 5000)>]
let ``the status line names the first files below threshold and counts the rest`` () =
    let details = [ for i in 1..7 -> $"F%d{i}.fs", "line=1.0% < min 2.0%" ]

    test
        <@
            Judgement.FloorFailures.summary details = "7 file(s) below threshold: F1.fs, F2.fs, F3.fs, F4.fs, F5.fs, +2 more"
        @>

    test <@ Judgement.FloorFailures.summary (List.truncate 1 details) = "1 file(s) below threshold: F1.fs" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an impact-filtered run below only a count floor is a notice naming that one file`` () =
    withTempDir "coverage-partial-counts" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, collectorReportXml (Path.Combine(dir, "src", "MyModule.fs")) countDetailExcerpt)
        File.WriteAllText(configPath, countFloorsJson 0 0 3 3)

        let judged =
            Judgement.judge
                configPath
                (Judgement.CoverageReports.SearchUnder dir)
                RunScope.Partial
                DateTime.UtcNow
                [ xmlPath ]

        match judged with
        | Judgement.Judged(Judgement.NotGatedFiltered count) -> test <@ count = 1 @>
        | other -> failwith $"expected NotGatedFiltered, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``named reports that exist are the ones read`` () =
    withTempDir "coverage-existing" (fun dir ->
        let present = Path.Combine(dir, "present.cobertura.xml")
        File.WriteAllText(present, "")
        let missing = Path.Combine(dir, "missing.cobertura.xml")

        test <@ Judgement.existingReports (Judgement.CoverageReports.Named [ present; missing ]) = [ present ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a searched report is judged with count floors too`` () =
    withTempDir "coverage-search-counts" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, floorsJson 0 (Some 2))

        let judged =
            Judgement.judge
                configPath
                (Judgement.CoverageReports.SearchUnder dir)
                RunScope.FullSuite
                DateTime.UtcNow
                [ xmlPath ]

        test <@ pluginVerdict judged = Some([], [ "MyModule.fs" ]) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a named report older than its full-suite run is unreadable, never a verdict`` () =
    withTempDir "coverage-stale" (fun dir ->
        let xmlPath = Path.Combine(dir, "report.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, floorsJson 0 None)
        // Written before the run started: an earlier run's output.
        File.SetLastWriteTimeUtc(xmlPath, DateTime.UtcNow.AddHours -1.0)

        match
            Judgement.judge
                configPath
                (Judgement.CoverageReports.Named [ xmlPath ])
                RunScope.FullSuite
                (DateTime.UtcNow.AddMinutes -1.0)
                []
        with
        | Judgement.Judged(Judgement.Unreadable reason) -> test <@ reason.Contains xmlPath @>
        | other -> failwith $"expected Unreadable, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a missing named report is unreadable in a full-suite run`` () =
    withTempDir "coverage-missing" (fun dir ->
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(configPath, floorsJson 0 None)
        let missing = Path.Combine(dir, "absent.cobertura.xml")

        match
            Judgement.judge
                configPath
                (Judgement.CoverageReports.Named [ missing ])
                RunScope.FullSuite
                DateTime.UtcNow
                []
        with
        | Judgement.Judged(Judgement.Unreadable reason) -> test <@ reason.Contains missing @>
        | other -> failwith $"expected Unreadable, got %A{other}")

[<Fact(Timeout = 5000)>]
let ``an impact-filtered run is not judged by named reports`` () =
    let reports = Judgement.CoverageReports.Named [ "/nowhere/report.cobertura.xml" ]

    match Judgement.judge "/nowhere/floors.json" reports RunScope.Partial DateTime.UtcNow [] with
    | Judgement.NotJudged reason -> test <@ reason.Contains "impact-filtered" @>
    | other -> failwith $"expected NotJudged, got %A{other}"

    test <@ (Judgement.notJudgedReason reports RunScope.FullSuite).IsNone @>
    test <@ (Judgement.notJudgedReason (Judgement.CoverageReports.SearchUnder "/nowhere") RunScope.Partial).IsNone @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a count-floor shortfall fails the plugin with the covered counts`` () =
    withTempDir "coverage-count-gate" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, floorsJson 0 (Some 2))

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(CovPlugin.create configPath dir)
        emitRunCompleted host

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false)
            10000

        let errors = host.GetErrorsByPlugin("coverage")

        test
            <@
                errors
                |> Map.exists (fun _ entries ->
                    entries |> List.exists (fun e -> e.Message.Contains "covered lines 1 < 2"))
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a full-suite run whose named report predates it fails the plugin`` () =
    withTempDir "coverage-stale-plugin" (fun dir ->
        let xmlPath = Path.Combine(dir, "report.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])
        File.WriteAllText(configPath, floorsJson 0 None)
        File.SetLastWriteTimeUtc(xmlPath, DateTime.UtcNow.AddHours -1.0)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(CovPlugin.createWith configPath (Judgement.CoverageReports.Named [ xmlPath ]))
        let runId = Guid.NewGuid()

        host.EmitTestRunStarted
            { RunId = runId
              StartedAt = DateTime.UtcNow.AddMinutes -1.0
              Origin = TestRunOrigin.Launched }

        host.EmitTestRunCompleted
            { RunId = runId
              TotalElapsed = TimeSpan.FromMinutes 1.0
              Outcome = Normal
              Results = Map.ofList [ "p1", TestsPassed("ok", false, TimeSpan.Zero) ]
              Verification = Ran RunScope.FullSuite }

        waitUntil
            (fun () ->
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false)
            10000

        test <@ host.GetErrorsByPlugin("coverage") |> Map.containsKey configPath @>)

[<Fact(Timeout = 15000)>]
let ``coverage-status and coverage-ratchet declare their reply schemas`` () =
    let host = FsHotWatch.PluginHost.PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create "/tmp/no-such-ratchet.json" "/tmp/no-such-dir")

    let schemaOf name (args: string array) =
        host.RunCommandReply(name, args) |> Async.RunSynchronously |> Option.map fst

    test
        <@
            schemaOf "coverage-status" [||] = Some(
                FsHotWatch.Plugin.ReplySchema.Typed FsHotWatch.Coverage.CoverageReplies.StatusSchema
            )
        @>

    test
        <@
            schemaOf "coverage-ratchet" [||] = Some(
                FsHotWatch.Plugin.ReplySchema.Typed FsHotWatch.Coverage.CoverageReplies.RatchetSchema
            )
        @>

[<Fact(Timeout = 5000)>]
let ``a full-suite run that left no searched report is unreadable, never a pass`` () =
    // The defect: `SearchUnder` with no XML found was `Judged Passed`. A full suite
    // that produced no coverage at all reported "coverage floors passed" having read
    // nothing.
    match
        Judgement.judge
            "/nowhere/floors.json"
            (Judgement.CoverageReports.SearchUnder "/nowhere")
            RunScope.FullSuite
            DateTime.UtcNow
            []
    with
    | Judgement.Judged(Judgement.Unreadable reason) -> test <@ reason.Contains "/nowhere" @>
    | other -> failwith $"expected Unreadable, got %A{other}"

[<Fact(Timeout = 5000)>]
let ``an impact-filtered run that left no searched report is not judged`` () =
    // A filtered run gates nothing, so it gets no red for missing coverage, and no pass
    // either.
    match
        Judgement.judge
            "/nowhere/floors.json"
            (Judgement.CoverageReports.SearchUnder "/nowhere")
            RunScope.Partial
            DateTime.UtcNow
            []
    with
    | Judgement.NotJudged reason -> test <@ reason.Contains "/nowhere" @>
    | other -> failwith $"expected NotJudged, got %A{other}"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a filtered run whose own view passes does not clear a full-suite red either`` () =
    // The searched report is the TestPrune DB's cumulative emission: a filtered run
    // max-merges onto rows earlier runs wrote, of earlier trees. Its "every floor held"
    // is graded partly on those rows, so it refutes a full-suite red no better than a
    // filtered shortfall does. Only a run that gates may clear one.
    withTempDir "coverage-filtered-pass-keeps-red" (fun dir ->
        let xmlPath = Path.Combine(dir, "coverage.cobertura.xml")
        let configPath = Path.Combine(dir, "coverage-ratchet.json")
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 0) ])
        File.WriteAllText(configPath, defaultThresholdsJson)

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(FsHotWatch.Coverage.CoveragePlugin.create configPath dir)

        emitRunCompleted host
        waitUntil (fun () -> host.GetHistory("coverage").Length >= 1) 10000

        // The cumulative report now reads fully covered.
        File.WriteAllText(xmlPath, coberturaXml "MyModule.fs" [ (1, 1); (2, 1) ])

        let emitPartial () =
            host.EmitTestRunCompleted
                { RunId = Guid.NewGuid()
                  TotalElapsed = TimeSpan.Zero
                  Outcome = Normal
                  Results = Map.ofList [ "p1", TestsPassed("ok", true, TimeSpan.Zero) ]
                  Verification = Ran RunScope.Partial }

        emitPartial ()
        waitUntil (fun () -> host.GetHistory("coverage").Length >= 2) 10000

        test
            <@
                match host.GetStatus("coverage") with
                | Some(Failed _) -> true
                | _ -> false
            @>

        // A full suite that passes is what clears it.
        emitRunCompleted host
        waitUntil (fun () -> host.GetHistory("coverage").Length >= 3) 10000
        test <@ host.GetErrorsByPlugin("coverage") |> Map.isEmpty @>)

// ---------------------------------------------------------------------------
// Run-scoped reports (AUTOMATION-1642). A full-suite run keeps each project's raw
// coverage in its OWN run directory, `.fshw/test-runs/<runId>/`, which no other run —
// and no other daemon — ever writes. A floor set that names projects is graded on
// exactly those files, so the gate's report cannot be rewritten between the run and
// the check: the incident that made `mise run ci` run the suite a second time (a live
// daemon from an earlier gate rewrote the shared report; the check graded 113 files
// instead of 134, and passed).
// ---------------------------------------------------------------------------

/// A Cobertura report measuring each of `files` with two lines, both covered.
let private fullyCoveredReport (files: string list) =
    let classes =
        files
        |> List.map (fun f ->
            $"""<class filename="{f}" name="{f}" line-rate="1" branch-rate="1"><lines><line number="1" hits="1" /><line number="2" hits="1" /></lines></class>""")
        |> String.concat ""

    $"""<?xml version="1.0" encoding="utf-8"?>
<coverage line-rate="1" branch-rate="1" version="1.9"><packages><package name="pkg" line-rate="1" branch-rate="1"><classes>{classes}</classes></package></packages></coverage>"""

/// Floors that require every one of `files` to be measured at 100% lines.
let private floorsFor (files: string list) =
    let overrides =
        files
        |> List.map (fun f -> $""" "{f}": {{ "line": 100, "branch": 0 }}""")
        |> String.concat ","

    $"""{{ "overrides": {{ {overrides} }} }}"""

let private writeRunReport (repoRoot: string) (runId: Guid) (project: string) (files: string list) =
    let dir = FsHotWatch.Ctrf.runDir repoRoot runId
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(FsHotWatch.Ctrf.coverageReportPath dir project, fullyCoveredReport files)

let private emitFullRun (host: PluginHost) (runId: Guid) =
    host.EmitTestRunStarted
        { RunId = runId
          StartedAt = DateTime.UtcNow.AddMinutes -1.0
          Origin = TestRunOrigin.Launched }

    host.EmitTestRunCompleted
        { RunId = runId
          TotalElapsed = TimeSpan.FromMinutes 1.0
          Outcome = Normal
          Results = Map.ofList [ "p1", TestsPassed("ok", false, TimeSpan.Zero) ]
          Verification = Ran RunScope.FullSuite }

let private terminalStatus (host: PluginHost) =
    waitUntil
        (fun () ->
            match host.GetStatus("coverage") with
            | Some(Completed _)
            | Some(Failed _) -> true
            | _ -> false)
        10000

    host.GetStatus("coverage")

[<Fact(Timeout = 5000)>]
let ``a run-scoped floor set reads each project's report from that run's own directory`` () =
    let root = Path.Combine(FsHotWatch.TestRoots.TestRoot.pathOnlyBase, "repo")
    let runId = Guid.NewGuid()
    let runDir = FsHotWatch.Ctrf.runDir root runId

    let resolved =
        Judgement.reportsForRun runId (Judgement.CoverageReports.OfRun(root, [ "A.Tests"; "B.Tests" ]))

    test
        <@
            resolved = Judgement.CoverageReports.Named
                [ Path.Combine(runDir, "A.Tests.coverage.cobertura.xml")
                  Path.Combine(runDir, "B.Tests.coverage.cobertura.xml") ]
        @>

    // The same file the test plugin keeps for the run: one name, not two spellings.
    test
        <@
            FsHotWatch.TestPrune.CoverageArtifacts.runCoveragePath runDir "A.Tests" = FsHotWatch.Ctrf.coverageReportPath
                runDir
                "A.Tests"
        @>

    // Searched and named reports do not depend on the run.
    let named = Judgement.CoverageReports.Named [ "/x/report.xml" ]
    test <@ Judgement.reportsForRun runId named = named @>

[<Fact(Timeout = 5000)>]
let ``an impact-filtered run is not judged by run-scoped reports`` () =
    let reports = Judgement.CoverageReports.OfRun("/nowhere", [ "A.Tests" ])
    test <@ (Judgement.notJudgedReason reports RunScope.Partial).IsSome @>
    test <@ (Judgement.notJudgedReason reports RunScope.FullSuite).IsNone @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``POSITIVE CONTROL: another daemon's later run cannot change the report a full-suite run is graded on`` () =
    withTempDir "coverage-run-scoped" (fun root ->
        let files = [ "A.fs"; "B.fs"; "C.fs" ]
        let configPath = Path.Combine(root, "floors.json")
        File.WriteAllText(configPath, floorsFor files)

        let gateRun = Guid.NewGuid()
        writeRunReport root gateRun "A.Tests" files

        // A second daemon alive in the same checkout runs AFTER the gate's run: an
        // impact-filtered run that measured one file, written into its own run directory
        // and over the shared per-project and run-wide reports the old gate read.
        let otherRun = Guid.NewGuid()
        writeRunReport root otherRun "A.Tests" [ "A.fs" ]
        let shared = Path.Combine(root, "coverage")
        Directory.CreateDirectory(Path.Combine(shared, "A.Tests")) |> ignore
        File.WriteAllText(Path.Combine(shared, "coverage.cobertura.xml"), fullyCoveredReport [ "A.fs" ])

        File.WriteAllText(
            Path.Combine(shared, "A.Tests", "coverage.baseline.cobertura.xml"),
            fullyCoveredReport [ "A.fs" ]
        )

        let host = PluginHost.create (Unchecked.defaultof<_>) root

        host.RegisterHandler(CovPlugin.createWith configPath (Judgement.CoverageReports.OfRun(root, [ "A.Tests" ])))

        emitFullRun host gateRun

        match terminalStatus host with
        | Some(Completed _) -> ()
        | other -> failwith $"expected the gate's own full report to pass, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a full-suite run whose own directory holds no report is unreadable, whatever another run wrote`` () =
    withTempDir "coverage-run-scoped-missing" (fun root ->
        let files = [ "A.fs" ]
        let configPath = Path.Combine(root, "floors.json")
        File.WriteAllText(configPath, floorsFor files)

        // Another run — the same daemon's earlier one, or another daemon's — has a report.
        writeRunReport root (Guid.NewGuid()) "A.Tests" files

        let host = PluginHost.create (Unchecked.defaultof<_>) root

        host.RegisterHandler(CovPlugin.createWith configPath (Judgement.CoverageReports.OfRun(root, [ "A.Tests" ])))

        emitFullRun host (Guid.NewGuid())

        match terminalStatus host with
        | Some(Failed _) -> test <@ host.GetErrorsByPlugin("coverage") |> Map.containsKey configPath @>
        | other -> failwith $"expected Failed, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a full-suite run that wrote only some of its reports is red, naming the one it did not write`` () =
    withTempDir "coverage-run-scoped-partly-missing" (fun root ->
        let files = [ "A.fs" ]
        let configPath = Path.Combine(root, "floors.json")
        File.WriteAllText(configPath, floorsFor files)

        let runId = Guid.NewGuid()
        writeRunReport root runId "A.Tests" files

        let host = PluginHost.create (Unchecked.defaultof<_>) root

        host.RegisterHandler(
            CovPlugin.createWith configPath (Judgement.CoverageReports.OfRun(root, [ "A.Tests"; "B.Tests" ]))
        )

        emitFullRun host runId

        match terminalStatus host with
        | Some(Failed(reason, _, _)) ->
            test <@ reason.Contains "not written by this run" @>
            test <@ reason.Contains "B.Tests.coverage.cobertura.xml" @>
            test <@ not (reason.Contains "A.Tests.coverage.cobertura.xml") @>
        | other -> failwith $"expected Failed, got %A{other}")

[<Fact(Timeout = 60000)>]
let ``a build that completes again on the tree of a green full run leaves that run's coverage verdict standing`` () =
    // What a suspect re-check does (FSHW-166): its scan completes the build again on an
    // unchanged tree, no test run is due, and test-prune answers from its cached green. The
    // replay is announced under a run id of its own, whose directory was never created, and
    // coverage went red looking for the reports there.
    withTempDir "coverage-replayed-run" (fun root ->
        let project = "A.Tests"
        let files = [ "A.fs" ]
        let configPath = Path.Combine(root, "floors.json")
        File.WriteAllText(configPath, floorsFor files)
        File.WriteAllText(Path.Combine(root, "measured.xml"), fullyCoveredReport files)

        // The "test project": it leaves its coverage report in the run's own directory, the
        // only one there is, as the real runner does.
        File.WriteAllText(
            Path.Combine(root, "run.sh"),
            $"for dir in .fshw/test-runs/*/; do cp measured.xml \"${{dir}}%s{project}.coverage.cobertura.xml\" || exit 1; done\n"
        )

        // A repository with no baseline widens its first run, which salts the cache key the
        // second completion looks up.
        TestPrunePluginTestSupport.seedBaseline root [ project ]

        let host =
            PluginHost(
                Unchecked.defaultof<_>,
                root,
                taskCache = (FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache)
            )

        let config =
            { TestPrunePluginTestSupport.testConfigNamed project with
                Command = "sh"
                Args = "run.sh" }

        host.RegisterHandler(CovPlugin.createWith configPath (Judgement.CoverageReports.OfRun(root, [ project ])))

        host.RegisterHandler(
            FsHotWatch.TestPrune.TestPrunePlugin.create
                (Path.Combine(root, "tp.db"))
                root
                (Some [ config ])
                None
                None
                None
                None
                []
        )

        let coverageChecks () = host.GetHistory("coverage").Length

        host.EmitBuildCompleted BuildSucceeded
        test <@ waitUntilTrue (fun () -> coverageChecks () = 1 && not (host.AnyPluginBusy())) 30000 @>

        match host.GetStatus "coverage" with
        | Some(Completed _) -> ()
        | other -> failwith $"expected the full run's coverage to pass, got %A{other}"

        host.EmitBuildCompleted BuildSucceeded
        test <@ waitForCachedReplay host "test-prune" 30000 @>
        test <@ waitUntilTrue (fun () -> coverageChecks () = 2 && not (host.AnyPluginBusy())) 30000 @>

        match host.GetStatus "coverage" with
        | Some(Completed _) -> test <@ host.GetErrorsByPlugin "coverage" |> Map.isEmpty @>
        | other -> failwith $"expected the full run's coverage verdict to stand, got %A{other}")

// ---------------------------------------------------------------------------
// Several floor sets (AUTOMATION-1642). This repository grades three floors files,
// one per test project's own module filter; the gate's own run must grade all three.
// ---------------------------------------------------------------------------

let private floorSet (configPath: string) (reports: Judgement.CoverageReports) : CovPlugin.FloorSet =
    { ConfigPath = configPath
      Reports = reports }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every floor set is graded, and a shortfall in any one fails the check naming its file`` () =
    withTempDir "coverage-floor-sets" (fun root ->
        let runId = Guid.NewGuid()
        let firstFloors = Path.Combine(root, "floors-first.json")
        let secondFloors = Path.Combine(root, "floors-second.json")
        File.WriteAllText(firstFloors, floorsFor [ "First.fs" ])
        File.WriteAllText(secondFloors, floorsFor [ "Second.fs"; "Unmeasured.fs" ])
        writeRunReport root runId "First.Tests" [ "First.fs" ]
        writeRunReport root runId "Second.Tests" [ "Second.fs" ]

        let host = PluginHost.create (Unchecked.defaultof<_>) root

        host.RegisterHandler(
            CovPlugin.createSets
                [ floorSet firstFloors (Judgement.CoverageReports.OfRun(root, [ "First.Tests" ]))
                  floorSet secondFloors (Judgement.CoverageReports.OfRun(root, [ "Second.Tests" ])) ]
        )

        emitFullRun host runId

        match terminalStatus host with
        | Some(Failed _) ->
            let errors = host.GetErrorsByPlugin("coverage")
            test <@ errors |> Map.containsKey "Unmeasured.fs" @>
            test <@ not (errors |> Map.containsKey "First.fs") @>
        | other -> failwith $"expected Failed, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every floor set holding passes the check`` () =
    withTempDir "coverage-floor-sets-pass" (fun root ->
        let runId = Guid.NewGuid()
        let firstFloors = Path.Combine(root, "floors-first.json")
        let secondFloors = Path.Combine(root, "floors-second.json")
        File.WriteAllText(firstFloors, floorsFor [ "First.fs" ])
        File.WriteAllText(secondFloors, floorsFor [ "Second.fs" ])
        writeRunReport root runId "First.Tests" [ "First.fs" ]
        writeRunReport root runId "Second.Tests" [ "Second.fs" ]

        let host = PluginHost.create (Unchecked.defaultof<_>) root

        host.RegisterHandler(
            CovPlugin.createSets
                [ floorSet firstFloors (Judgement.CoverageReports.OfRun(root, [ "First.Tests" ]))
                  floorSet secondFloors (Judgement.CoverageReports.OfRun(root, [ "Second.Tests" ])) ]
        )

        emitFullRun host runId

        match terminalStatus host with
        | Some(Completed _) -> ()
        | other -> failwith $"expected Completed, got %A{other}")

[<Fact(Timeout = 5000)>]
let ``combining floor sets: unreadable beats failed beats passed, and nothing judged stays not judged`` () =
    let failure file : Judgement.FloorFailures =
        { Files = []
          Counts = []
          Unmeasured =
            [ { File = file
                HasPercentageFloor = true
                HasCountFloor = false } ] }

    let passed = Judgement.Judged Judgement.Passed

    let failed f =
        Judgement.Judged(Judgement.Failed(failure f))

    match Judgement.combine [ "a.json", passed; "b.json", Judgement.Judged(Judgement.Unreadable "gone") ] with
    | Judgement.Judged(Judgement.Unreadable reason) -> test <@ reason.Contains "b.json" && reason.Contains "gone" @>
    | other -> failwith $"expected Unreadable, got %A{other}"

    match Judgement.combine [ "a.json", failed "X.fs"; "b.json", failed "Y.fs"; "c.json", passed ] with
    | Judgement.Judged(Judgement.Failed f) -> test <@ f.Unmeasured |> List.map _.File = [ "X.fs"; "Y.fs" ] @>
    | other -> failwith $"expected Failed, got %A{other}"

    match Judgement.combine [ "a.json", passed; "b.json", passed ] with
    | Judgement.Judged Judgement.Passed -> ()
    | other -> failwith $"expected Passed, got %A{other}"

    match
        Judgement.combine
            [ "a.json", Judgement.NotJudged "filtered"
              "b.json", Judgement.NotJudged "filtered" ]
    with
    | Judgement.NotJudged _ -> ()
    | other -> failwith $"expected NotJudged, got %A{other}"

    match
        Judgement.combine
            [ "a.json", Judgement.Judged(Judgement.NotGatedFiltered 2)
              "b.json", Judgement.Judged(Judgement.NotGatedFiltered 1) ]
    with
    | Judgement.Judged(Judgement.NotGatedFiltered n) -> test <@ n = 3 @>
    | other -> failwith $"expected NotGatedFiltered, got %A{other}"

[<Fact(Timeout = 5000)>]
let ``a plugin with no floor set is refused`` () =
    raises<ArgumentException> <@ CovPlugin.createSets [] @>

[<Fact(Timeout = 5000)>]
let ``an impact-filtered run that no floor set judges claims no check`` () =
    let handler =
        CovPlugin.createSets
            [ floorSet "/tmp/a.json" (Judgement.CoverageReports.OfRun("/tmp", [ "A.Tests" ]))
              floorSet "/tmp/b.json" (Judgement.CoverageReports.Named [ "/tmp/b.xml" ]) ]

    let mutable claimed = 0

    let state =
        handler.Update
            (stubCoverageCtx (fun _ _ ->
                claimed <- claimed + 1
                PF.Claimed))
            handler.Init
            (runCompleted RunScope.Partial)
        |> Async.RunSynchronously

    test <@ claimed = 0 @>
    test <@ state.Owed = None @>

[<Fact(Timeout = 5000)>]
let ``an impact-filtered run that any floor set judges claims one check`` () =
    let handler =
        CovPlugin.createSets
            [ floorSet "/tmp/a.json" (Judgement.CoverageReports.OfRun("/tmp", [ "A.Tests" ]))
              floorSet "/tmp/b.json" (Judgement.CoverageReports.SearchUnder "/tmp/nowhere") ]

    let mutable claimed = 0

    handler.Update
        (stubCoverageCtx (fun _ _ ->
            claimed <- claimed + 1
            PF.Claimed))
        handler.Init
        (runCompleted RunScope.Partial)
    |> Async.RunSynchronously
    |> ignore

    test <@ claimed = 1 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``coverage-ratchet on a run-scoped floor set names no run, so it rewrites nothing`` () =
    withTempDir "coverage-ratchet-run-scoped" (fun root ->
        let configPath = Path.Combine(root, "floors.json")
        File.WriteAllText(configPath, defaultThresholdsJson)
        writeRunReport root (Guid.NewGuid()) "A.Tests" [ "A.fs" ]

        let host = PluginHost.create (Unchecked.defaultof<_>) root

        host.RegisterHandler(
            CovPlugin.createSets
                [ floorSet (Path.Combine(root, "other.json")) (Judgement.CoverageReports.SearchUnder root)
                  floorSet configPath (Judgement.CoverageReports.OfRun(root, [ "A.Tests" ])) ]
        )

        let reply =
            host.RunCommand("coverage-ratchet", [| configPath |]) |> Async.RunSynchronously

        test
            <@
                reply.Value = FsHotWatch.Coverage.CoverageReplies.RatchetReply.serialize
                    FsHotWatch.Coverage.CoverageReplies.RatchetReply.NoNamedReportExists
            @>

        test <@ File.ReadAllText(configPath) = defaultThresholdsJson @>)

[<Fact(Timeout = 5000)>]
let ``run-scoped reports are read only for a named run`` () =
    let reports = Judgement.CoverageReports.OfRun("/nowhere", [ "A.Tests" ])
    test <@ List.isEmpty (Judgement.existingReports reports) @>

    match Judgement.judge "/nowhere/floors.json" reports RunScope.FullSuite DateTime.UtcNow [] with
    | Judgement.Judged(Judgement.Unreadable reason) -> test <@ reason.Contains "without the run" @>
    | other -> failwith $"expected Unreadable, got %A{other}"

[<Fact(Timeout = 5000)>]
let ``combining a set not judged with a judged one is the judged one's verdict`` () =
    match
        Judgement.combine
            [ "a.json", Judgement.NotJudged "filtered"
              "b.json", Judgement.Judged Judgement.Passed ]
    with
    | Judgement.Judged Judgement.Passed -> ()
    | other -> failwith $"expected Passed, got %A{other}"

    match Judgement.combine [ "a.json", Judgement.NotJudged "x"; "b.json", Judgement.NotJudged "y" ] with
    | Judgement.NotJudged reason -> test <@ reason = "a.json: x; b.json: y" @>
    | other -> failwith $"expected NotJudged, got %A{other}"

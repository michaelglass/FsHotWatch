module FsHotWatch.Tests.IpcParsingTests

open System
open System.Text.Json
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.Cli.RunOnceOutput
open FsHotWatch.Cli.IpcParsing
open FsHotWatch.Tests.TestHelpers

let private parseEl (json: string) =
    let doc = JsonDocument.Parse(json)
    doc.RootElement.Clone()

// --- parseTaggedStatus ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus parses idle`` () =
    let el = parseEl """{"tag":"idle"}"""
    test <@ parseTaggedStatus el = StatusView.Idle @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus parses running`` () =
    let el = parseEl """{"tag":"running","since":"2026-04-05T12:00:00.0000000Z"}"""

    match parseTaggedStatus el with
    | StatusView.Running(dt, awake) ->
        let isExpected = dt.Year = 2026 && dt.Month = 4 && awake.IsNone
        test <@ isExpected @>
    | other -> failwithf "expected Running, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus parses completed`` () =
    let el = parseEl """{"tag":"completed","at":"2026-04-05T12:00:00.0000000Z"}"""

    match parseTaggedStatus el with
    | StatusView.Completed _ -> ()
    | other -> failwithf "expected Completed, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus parses failed preserving multi-line error`` () =
    let err = "line one\nline two"

    let json =
        JsonSerializer.Serialize(
            {| tag = "failed"
               error = err
               at = "2026-04-05T12:00:00.0000000Z" |}
        )

    let el = parseEl json

    match parseTaggedStatus el with
    | StatusView.Failed(msg, _) -> test <@ msg = err @>
    | other -> failwithf "expected Failed, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus is UNREADABLE for an unknown tag — never idle`` () =
    let el = parseEl """{"tag":"garbage"}"""

    match parseTaggedStatus el with
    | StatusView.Unreadable _ -> ()
    | other -> failwithf "expected Unreadable, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus is UNREADABLE for a non-object`` () =
    let el = parseEl "\"idle\""

    match parseTaggedStatus el with
    | StatusView.Unreadable _ -> ()
    | other -> failwithf "expected Unreadable, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus is UNREADABLE for a running status whose since will not parse`` () =
    // `since` is the ONLY input to the wedge classifier. Rounding it
    // to `Idle` does not lose a timestamp, it defeats wedge detection outright and
    // silently: an 8h36m hang reads back as a quiescent plugin.
    let el = parseEl """{"tag":"running","since":"whenever"}"""

    match parseTaggedStatus el with
    | StatusView.Unreadable _ -> ()
    | other -> failwithf "expected Unreadable, got %A" other

// --- parseStatusField ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseStatusField accepts tagged object`` () =
    let el = parseEl """{"tag":"completed","at":"2026-04-05T12:00:00.0000000Z"}"""

    match parseStatusField el with
    | StatusView.Completed _ -> ()
    | other -> failwithf "expected Completed, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseStatusField is UNREADABLE on a malformed object — it does NOT fall back to Idle`` () =
    // This asserted `= StatusView.Idle` and passed for its whole life: a green test
    // enshrining the fail-open is how one survives. Do not put it back.
    let el = parseEl """{"tag":"unknown-future-tag"}"""

    match parseStatusField el with
    | StatusView.Unreadable _ -> ()
    | other -> failwithf "expected Unreadable, got %A" other

// --- parseTaggedOutcome ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedOutcome parses completed`` () =
    let el = parseEl """{"tag":"completed"}"""
    test <@ parseTaggedOutcome el = Some CompletedRun @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedOutcome parses failed with error`` () =
    let el = parseEl """{"tag":"failed","error":"boom"}"""
    test <@ parseTaggedOutcome el = Some(FailedRun "boom") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedOutcome parses verifiedNothing with its detail`` () =
    // The run that executed nothing is a CASE on the wire.
    let el = parseEl """{"tag":"verifiedNothing","detail":"no test executed"}"""
    test <@ parseTaggedOutcome el = Some(VerifiedNothing "no test executed") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedOutcome: a verifiedNothing with no detail is still a verified-nothing run`` () =
    // The case is the fact; the detail is its words. A payload that lost the words
    // must not turn into a pass or into a failure.
    let el = parseEl """{"tag":"verifiedNothing"}"""
    test <@ parseTaggedOutcome el = Some(VerifiedNothing "") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedOutcome returns None for non-object`` () =
    let el = parseEl "\"Completed\""
    test <@ parseTaggedOutcome el = None @>

// --- parseOutcomeField ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseOutcomeField tagged failed`` () =
    let outcomeEl = parseEl """{"tag":"failed","error":"oops"}"""
    test <@ parseOutcomeField outcomeEl = FailedRun "oops" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseOutcomeField tagged completed`` () =
    let outcomeEl = parseEl """{"tag":"completed"}"""
    test <@ parseOutcomeField outcomeEl = CompletedRun @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseOutcomeField tagged verifiedNothing`` () =
    let outcomeEl =
        parseEl """{"tag":"verifiedNothing","detail":"0 test project(s) ran"}"""

    test <@ parseOutcomeField outcomeEl = VerifiedNothing "0 test project(s) ran" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseOutcomeField: an outcome tag this build does not recognize is a FAILED run, not a pass`` () =
    // An unknown run outcome used to default to `CompletedRun` — a PASS. `Verdict.fs`
    // states the opposite policy: "An unknown state is not a passing state." A newer
    // daemon reporting an outcome this CLI cannot name is never a clean run.
    let outcomeEl = parseEl """{"tag":"transmuted"}"""

    match parseOutcomeField outcomeEl with
    | FailedRun _ -> ()
    | other -> failwithf "expected FailedRun, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseOutcomeField: an outcome that is not even an object is a FAILED run`` () =
    match parseOutcomeField (parseEl "\"completed\"") with
    | FailedRun _ -> ()
    | other -> failwithf "expected FailedRun, got %A" other

// --- parsePluginStatuses end-to-end with new wire format ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parsePluginStatuses FAILS CLOSED on malformed JSON — an unreadable map is not an empty one`` () =
    // Returning `Map.empty` vanished every plugin — nothing Failed, nothing Running,
    // and a verdict over the resulting clean ledger stayed green. `Map.empty` is a
    // claim ("no plugins have anything to say"); a parse failure is the absence of
    // one. As in `Verdict.read`, unreadable is a NAMED case, never rounded to fine.
    match parsePluginStatuses "{ not json" with
    | Result.Error _ -> ()
    | Result.Ok m -> failwithf "expected Error, got a %d-entry map" (Map.count m)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parsePluginStatuses propagates non-JSON exceptions (F8)`` () =
    // Null must surface as a real exception from JsonDocument.Parse, not degrade
    // into a readable-looking answer.
    let mutable thrown = false

    try
        parsePluginStatuses null |> ignore
    with
    | :? System.ArgumentNullException -> thrown <- true
    | :? System.NullReferenceException -> thrown <- true

    test <@ thrown @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parsePluginStatuses parses tagged status objects`` () =
    let json =
        """{"build":{"status":{"tag":"completed","at":"2026-04-05T12:00:00.0000000Z"},"subtasks":[],"activityTail":[],"lastRun":null},"lint":{"status":{"tag":"idle"},"subtasks":[],"activityTail":[],"lastRun":null}}"""

    let parsed = FsHotWatch.Tests.TestHelpers.parseStatuses json

    match parsed.["build"].Status with
    | StatusView.Completed _ -> ()
    | other -> failwithf "expected Completed, got %A" other

    test <@ parsed.["lint"].Status = StatusView.Idle @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parsePluginStatuses parses tagged lastRun outcome`` () =
    let json =
        """{"worker":{"status":{"tag":"failed","error":"e","at":"2026-04-05T12:00:00.0000000Z"},"subtasks":[],"activityTail":[],"lastRun":{"startedAt":"2026-04-05T12:00:00.0000000Z","elapsedMs":42,"outcome":{"tag":"failed","error":"multi\nline"},"summary":null,"activityTail":[]}}}"""

    let parsed = FsHotWatch.Tests.TestHelpers.parseStatuses json
    let run = parsed.["worker"].LastRun.Value

    match run.Outcome with
    | FailedRun err -> test <@ err = "multi\nline" @>
    | other -> failwithf "expected FailedRun, got %A" other

// --- parseDiagnosticsResponse ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseDiagnosticsResponse handles tagged status field`` () =
    let json =
        """{"count":0,"files":{},"statuses":{"build":{"status":{"tag":"idle"},"subtasks":[],"activityTail":[],"lastRun":null}}}"""

    let resp = parseDiagnosticsResponse json
    test <@ resp.Statuses.["build"].Status = StatusView.Idle @>

// --- Coverage parsing (unchecked field on the diagnostics response) ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseDiagnosticsResponse unchecked=0 -> Complete`` () =
    let json = """{"count":0,"files":{},"statuses":{},"unchecked":0}"""
    let resp = parseDiagnosticsResponse json
    test <@ resp.Coverage = Complete @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseDiagnosticsResponse unchecked=3 -> Incomplete 3`` () =
    let json = """{"count":0,"files":{},"statuses":{},"unchecked":3}"""
    let resp = parseDiagnosticsResponse json
    test <@ resp.Coverage = Incomplete(uncheckedFiles 3) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseDiagnosticsResponse missing unchecked field -> Unknown`` () =
    // Cross-version backstop: an old daemon that doesn't send `unchecked` must
    // never read as Complete.
    let json = """{"count":0,"files":{},"statuses":{}}"""
    let resp = parseDiagnosticsResponse json
    test <@ resp.Coverage = Unknown @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseDiagnosticsResponse garbage unchecked field -> Unknown`` () =
    let json = """{"count":0,"files":{},"statuses":{},"unchecked":"banana"}"""
    let resp = parseDiagnosticsResponse json
    test <@ resp.Coverage = Unknown @>

// --- parseTaggedStatus: the wire carries NO verdict ---------
//
// The verdict (summary + elapsed) travels exclusively in `lastRun`; the tagged
// status is state + timestamps only. The parse stays TOTAL over recognized tags,
// extra fields included, so a plugin can never drop out of the status map — which
// would hide that plugin from every reader of the map.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus parses completed carrying only its timestamp`` () =
    let el = parseEl """{"tag":"completed","at":"2026-04-05T12:00:00.0000000Z"}"""

    match parseTaggedStatus el with
    | StatusView.Completed at ->
        let year = at.Year
        test <@ year = 2026 @>
    | other -> failwithf "expected Completed, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedStatus ignores legacy verdict fields on a completed payload`` () =
    // A daemon still sending summary/elapsedMs parses identically: those fields are
    // simply not part of the status.
    let el =
        parseEl
            """{"tag":"completed","at":"2026-04-05T12:00:00.0000000Z","summary":"6 passed, 0 failed","elapsedMs":12500.0}"""

    match parseTaggedStatus el with
    | StatusView.Completed at ->
        let year = at.Year
        test <@ year = 2026 @>
    | other -> failwithf "expected Completed, got %A" other

// --- TestScope.describe / parseTaggedOutcome: totality pins -----------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``TestScope.describe names every scope`` () =
    test <@ (TestScope.describe (FullSuite(6, None))).Contains "full suite" @>
    test <@ (TestScope.describe (ImpactFiltered(2, 6))).Contains "impact-filtered" @>
    test <@ TestScope.describe (NoTestsRun NoTestsReason.Unstated) = "no tests ran (the daemon did not say why)" @>
    test <@ (TestScope.describe ScopeUnknown).Contains "unknown" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``none scope preserves why no tests ran`` () =
    let scopeOf suffix =
        parseTestRunReport $"""{{"runId":null,"kind":"none","ranProjects":0,"totalProjects":0{suffix},"projects":[]}}"""
        |> fun report -> report.Scope

    let alreadyVerified = scopeOf ",\"noTestsReason\":\"already-verified\""

    let changesUncovered =
        scopeOf
            ",\"noTestsReason\":\"changes-uncovered\",\"uncoveredSymbols\":[\"Jobs.definitions\"],\"uncoveredSymbolCount\":4"

    let unstated = scopeOf ""

    test <@ alreadyVerified = NoTestsRun NoTestsReason.AlreadyVerified @>

    test
        <@
            changesUncovered = NoTestsRun(
                NoTestsReason.ChangesUncovered([ "Jobs.definitions" ], 4, UnrunnableCoverage.none)
            )
        @>

    test <@ unstated = (NoTestsRun NoTestsReason.Unstated) @>

    let noRunYet = scopeOf ",\"noTestsReason\":\"no-run-yet\""
    let treeMoved = scopeOf ",\"noTestsReason\":\"tree-moved\""
    let treeUnreadable = scopeOf ",\"noTestsReason\":\"tree-unreadable\""
    let coversNothing = scopeOf ",\"noTestsReason\":\"covers-nothing\""

    let revoked =
        scopeOf ",\"noTestsReason\":\"evidence-revoked\",\"noTestsDetail\":\"the run aborted\""

    test <@ noRunYet = NoTestsRun NoTestsReason.NoRunYet @>
    test <@ treeMoved = NoTestsRun NoTestsReason.TreeMoved @>
    test <@ treeUnreadable = NoTestsRun NoTestsReason.TreeUnreadable @>
    test <@ coversNothing = NoTestsRun NoTestsReason.CoversNothing @>
    test <@ revoked = NoTestsRun(NoTestsReason.EvidenceRevoked "the run aborted") @>

    // A revocation with its detail missing is still named, never silent.
    match scopeOf ",\"noTestsReason\":\"evidence-revoked\"" with
    | NoTestsRun(NoTestsReason.EvidenceRevoked detail) -> test <@ detail.Contains "no detail" @>
    | other -> failwith $"expected evidence-revoked, got %A{other}"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every stated no-tests reason reads as a cause, never as silence`` () =
    let described =
        [ NoTestsReason.NoRunYet
          NoTestsReason.TreeMoved
          NoTestsReason.TreeUnreadable
          NoTestsReason.EvidenceRevoked "the run aborted"
          NoTestsReason.CoversNothing ]
        |> List.map NoTestsReason.describe

    test
        <@
            described
            |> List.forall (fun text -> text.StartsWith "no tests ran" && not (text.Contains "did not say"))
        @>

    test <@ described.[0].Contains "no test run has completed" @>
    test <@ described.[1].Contains "changed after the last run" @>
    test <@ described.[2].Contains "could not be read" @>
    test <@ described.[3].Contains "the run aborted" @>
    test <@ described.[4].Contains "cover no configured test project" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``zero reasons are total across known unknown and truncated evidence`` () =
    let already = NoTestsReason.describe NoTestsReason.AlreadyVerified

    let uncovered =
        NoTestsReason.describe (NoTestsReason.ChangesUncovered([ "A" ], 3, UnrunnableCoverage.none))

    let unknown = NoTestsReason.describe (NoTestsReason.UnknownReason "future-zero")

    test <@ already.Contains "test-equivalent" @>
    test <@ uncovered.Contains "A" && uncovered.Contains "and 2 more" @>
    test <@ unknown.Contains "future-zero" && unknown.Contains "does not understand" @>

    let widenedCount =
        NoTestsReason.ofToken (Some "changes-uncovered") None [ "A"; "B" ] 0 UnrunnableCoverage.none

    let future =
        NoTestsReason.ofToken (Some "future-zero") None [] 0 UnrunnableCoverage.none

    test <@ widenedCount = NoTestsReason.ChangesUncovered([ "A"; "B" ], 2, UnrunnableCoverage.none) @>
    test <@ future = NoTestsReason.UnknownReason "future-zero" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedOutcome parses timedOut with its reason`` () =
    let el = parseEl """{"tag":"timedOut","reason":"620s"}"""
    test <@ parseTaggedOutcome el = Some(TimedOut "620s") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseTaggedOutcome parses failed with its error`` () =
    let el = parseEl """{"tag":"failed","error":"3 failed"}"""
    test <@ parseTaggedOutcome el = Some(FailedRun "3 failed") @>

// ---------------------------------------------------------------------------
// `check-reach`, the projection's wire.
//
// The reply decides whether a `confirm` records a comparison or records that it could
// not make one. So every way of not understanding it has to land on a value that is not
// a reach, and the parser is where that is enforced — not at the reader, which by then
// has a shape it believes.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseCheckReach reads a recorded projection, run id and scope included`` () =
    let reading =
        parseCheckReach
            """{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e","kind":"filtered",
                "ranProjects":2,"totalProjects":6,"reach":"reached-a-failure",
                "failingSuites":["Lib.Tests"],"reason":null,
                "conditionalFailureRecall":{"measured":true,"reached":3,"total":4,"threshold":1.0,
                           "acceptable":false,"reason":null}}"""

    match reading with
    | ReachRecorded r ->
        test <@ r.RunId = Some(Guid.Parse "5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e") @>
        test <@ r.Scope = ImpactFiltered(2, 6) @>
        test <@ r.Reach = ReachedAFailure [ "Lib.Tests" ] @>
        test <@ r.Recall = FailureRecallMeasured(3, 4, 1.0, false) @>
    | other -> failwithf "a well-formed reply must parse, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``parseCheckReach reads every reach token, and a full-suite selection`` () =
    let replyWith (reach: string) =
        parseCheckReach
            $"""{{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e","kind":"full",
                 "ranProjects":6,"totalProjects":6,"reach":"%s{reach}","failingSuites":[],
                 "reason":"a project-level red"}}"""

    let reachOf (reading: CheckReachReading) =
        match reading with
        | ReachRecorded r -> r.Reach
        | other -> failwithf "expected a recorded projection, got %A" other

    test <@ reachOf (replyWith "reached-no-failure") = ReachedNoFailure [] @>
    test <@ reachOf (replyWith "no-failures-to-reach") = NoFailuresToReach @>
    test <@ reachOf (replyWith "unknown") = ReachUnknown "a project-level red" @>

    match replyWith "no-failures-to-reach" with
    | ReachRecorded r -> test <@ r.Scope = FullSuite(6, None) @>
    | other -> failwithf "expected a recorded projection, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``check-reach carries named misses and their causes`` () =
    let reading =
        parseCheckReach
            """{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e","kind":"filtered",
                "ranProjects":1,"totalProjects":2,"reach":"reached-no-failure","failingSuites":[],
                "missed":[{"project":"Jobs.Tests","class":"Jobs.ReflectionGuard","cause":"project-not-selected"},
                          {"project":"Api.Tests","class":"Api.ContractTests","cause":"class-not-in-filter"}]}"""

    match reading with
    | ReachRecorded report ->
        test
            <@
                report.Reach = ReachedNoFailure
                    [ { Project = "Jobs.Tests"
                        Class = "Jobs.ReflectionGuard"
                        Cause = ProjectNotSelected }
                      { Project = "Api.Tests"
                        Class = "Api.ContractTests"
                        Cause = ClassNotInFilter } ]
            @>
    | other -> failwithf "expected named missed failures, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``missed evidence preserves unknown causes and drops malformed rows`` () =
    let reading =
        parseCheckReach
            """{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e","kind":"filtered",
                "ranProjects":1,"totalProjects":2,"reach":"reached-no-failure","failingSuites":[],
                "missed":[{"project":"Future.Tests","class":"Future.Guard","cause":"generated-edge"},
                          {"project":"Broken.Tests","cause":"project-not-selected"}]}"""

    match reading with
    | ReachRecorded report ->
        test
            <@
                report.Reach = ReachedNoFailure
                    [ { Project = "Future.Tests"
                        Class = "Future.Guard"
                        Cause = UnknownMissCause "generated-edge" } ]
            @>
    | other -> failwithf "expected future missed evidence, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every unreadable check-reach reply refuses, and none of them reads as a reach`` () =
    // The one property. A reply this build cannot make sense of must never produce a
    // reach — the reach is what turns into `Agreed`.
    let refusals =
        [ "not JSON at all", "}{"
          "a reply that records nothing", """{"recorded":false,"reason":"no run has completed"}"""
          "a reply with no `recorded` flag", """{"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e"}""" ]

    for label, json in refusals do
        match parseCheckReach json with
        | ReachUnavailable _ -> ()
        | other -> failwithf "%s must be UNAVAILABLE, got %A" label other

    let undecidable =
        [ "a reach token from another version",
          """{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e","reach":"probably-fine"}"""
          "a reply that names no reach at all", """{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e"}"""
          // A classification with no evidence for it. The two travel together or not at
          // all: a reached failure that names no suite cannot be recorded as one.
          "a reached failure that names no suite",
          """{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e","reach":"reached-a-failure","failingSuites":[]}""" ]

    for label, json in undecidable do
        match parseCheckReach json with
        | ReachRecorded r ->
            match r.Reach with
            | ReachUnknown _ -> ()
            | other -> failwithf "%s must be UNKNOWN, got %A" label other
        | other -> failwithf "%s must still parse to a record, got %A" label other

    // CONTROL. Without it, a parser that had started refusing every reply would satisfy
    // all six cases above.
    match
        parseCheckReach
            """{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e","reach":"no-failures-to-reach"}"""
    with
    | ReachRecorded r -> test <@ r.Reach = NoFailuresToReach @>
    | other -> failwithf "a well-formed reply must still parse, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a reply that names no scope for the selection reads as UNREADABLE, never full-suite`` () =
    match
        parseCheckReach
            """{"recorded":true,"runId":"5f2b7c9d4e1a4f3b8c6d0e2a1b3c4d5e","reach":"no-failures-to-reach"}"""
    with
    | ReachRecorded r -> test <@ TestScope.isUnreadable r.Scope @>
    | other -> failwithf "expected a recorded projection, got %A" other

// --- wall-time attribution rework: the daemon's phase ledger on the diagnostics response ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonEvidence.parse reads the daemonPhases array, dropping entries it cannot place`` () =
    let json =
        """{"count":0,"files":{},"statuses":{},"unchecked":0,
            "daemonPhases":[
              {"scope":"daemon.scan","startedAt":"2026-09-05T20:35:27.851Z","elapsedMs":711000,"detail":"cold scan: checked 1704 of 1704 registered file(s), unchecked 0"},
              {"scope":"plugin.test-prune","startedAt":"2026-09-05T20:40:00.000Z","elapsedMs":975000,"detail":null},
              {"scope":"daemon.check","startedAt":"not a date","elapsedMs":5},
              {"startedAt":"2026-09-05T20:35:27.851Z","elapsedMs":5},
              "garbage"
            ]}"""

    match DaemonEvidence.parse json with
    | DaemonEvidence.Served(phases, _) ->
        test <@ phases |> List.map (fun p -> p.Scope) = [ "daemon.scan"; "plugin.test-prune" ] @>
        test <@ phases.Head.StartedAt = DateTime(2026, 9, 5, 20, 35, 27, 851, DateTimeKind.Utc) @>
        test <@ phases.Head.StartedAt.Kind = DateTimeKind.Utc @>
        test <@ phases.Head.Elapsed = TimeSpan.FromMilliseconds 711000.0 @>
        test <@ phases.Head.Detail = Some "cold scan: checked 1704 of 1704 registered file(s), unchecked 0" @>
        test <@ phases.[1].Detail = None @>
    | DaemonEvidence.NotServed -> failwith "a served daemonPhases array must parse as Served"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``DaemonEvidence.parse is NotServed for a daemon that sends no ledger`` () =
    test <@ DaemonEvidence.parse """{"count":0,"files":{},"statuses":{},"unchecked":0}""" = DaemonEvidence.NotServed @>
    test <@ DaemonEvidence.parse """{"daemonPhases":"nope"}""" = DaemonEvidence.NotServed @>
    test <@ DaemonEvidence.parse "not json" = DaemonEvidence.NotServed @>

// --- the baseline on the wire ------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a test-scope reply naming a baseline parses to Valid, with its run and project count`` () =
    let report =
        parseTestRunReport
            """{"kind":"filtered","ranProjects":1,"totalProjects":3,"baseline":{"runId":"b0000000110040008000000000000110","earnedAt":"2026-09-06T12:00:00.0000000Z","projects":["A","B","C"]},"baselineAbsent":null}"""

    match report.Baseline with
    | BaselineReading.Valid b ->
        test <@ b.RunId = Guid.Parse "b0000000-1100-4000-8000-000000000110" @>
        test <@ b.Projects = 3 @>
        test <@ b.EarnedAt = DateTime(2026, 9, 6, 12, 0, 0, DateTimeKind.Utc) @>
    | other -> failwithf "expected a valid baseline, got %A" other

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a reply stating why the baseline is absent parses to Absent with that reason`` () =
    let report =
        parseTestRunReport
            """{"kind":"filtered","ranProjects":1,"totalProjects":3,"baseline":null,"baselineAbsent":"no full-suite run yet"}"""

    test <@ report.Baseline = BaselineReading.Absent "no full-suite run yet" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a reply with no baseline field, or a malformed one, is NotReported — never Valid`` () =
    let silent =
        parseTestRunReport """{"kind":"full","ranProjects":3,"totalProjects":3}"""

    test <@ silent.Baseline = BaselineReading.NotReported @>

    let malformed =
        parseTestRunReport
            """{"kind":"full","ranProjects":3,"totalProjects":3,"baseline":{"runId":"not-a-guid","earnedAt":"2026-09-06T12:00:00Z","projects":[]}}"""

    test <@ malformed.Baseline = BaselineReading.NotReported @>

    // The paths that never asked a daemon carry no baseline either.
    test <@ (TestRunReport.ofScopeOnly ScopeUnknown).Baseline = BaselineReading.NotReported @>

    // And the one positive statement a test-less repo can make is its own value.
    test <@ TestRunReport.noTestSuite.Baseline = BaselineReading.NoTestSuite @>
    test <@ TestRunReport.noTestSuite.Scope = ScopeUnknown @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a zero-selection reply names the symbols covered only by unlisted projects`` () =
    let report =
        parseTestRunReport
            """{"kind":"none","ranProjects":0,"totalProjects":1,"noTestsReason":"changes-uncovered","uncoveredSymbols":["Lib.orphan"],"uncoveredSymbolCount":1,"unrunnableSymbolCount":1,"unrunnableProjects":["Unlisted"]}"""

    match report.Scope with
    | NoTestsRun(NoTestsReason.ChangesUncovered(symbols, total, unrunnable)) ->
        test <@ symbols = [ "Lib.orphan" ] && total = 1 @>

        test
            <@
                unrunnable = { SymbolCount = 1
                               Projects = [ "Unlisted" ] }
            @>

        let described =
            NoTestsReason.describe (NoTestsReason.ChangesUncovered(symbols, total, unrunnable))

        test <@ described.Contains "Unlisted" && described.Contains "written off" @>
    | other -> failwithf "expected changes-uncovered with the unrunnable project, got %A" other

    // Absent from an older daemon: silence, not a claim.
    let older =
        parseTestRunReport
            """{"kind":"none","ranProjects":0,"totalProjects":1,"noTestsReason":"changes-uncovered","uncoveredSymbols":["Lib.orphan"],"uncoveredSymbolCount":1}"""

    match older.Scope with
    | NoTestsRun(NoTestsReason.ChangesUncovered(_, _, unrunnable)) -> test <@ unrunnable = UnrunnableCoverage.none @>
    | other -> failwithf "expected changes-uncovered, got %A" other

// ---------------------------------------------------------------------------
// The project model in the GetDiagnostics reply, read fail-closed.
// ---------------------------------------------------------------------------

[<Fact>]
let ``a diagnostics reply with no projectModel is NotReported — an older daemon never reads as available`` () =
    let resp =
        parseDiagnosticsResponse """{"count":0,"files":{},"statuses":{},"unchecked":0}"""

    match resp.ProjectModel with
    | ProjectModelReading.NotReported reason -> test <@ reason.Contains "did not report" @>
    | other -> failwith $"expected NotReported, got %A{other}"

    test <@ ProjectModelReading.available resp.ProjectModel = None @>

[<Fact>]
let ``a diagnostics reply with a projectModel this build cannot read is NotReported, never an observation`` () =
    let resp =
        parseDiagnosticsResponse
            """{"count":0,"files":{},"statuses":{},"unchecked":0,"projectModel":{"schema":"fshw-project-model-v9","status":"available","generation":1}}"""

    match resp.ProjectModel with
    | ProjectModelReading.NotReported reason -> test <@ reason.Contains "not one this build can read" @>
    | other -> failwith $"expected NotReported, got %A{other}"

[<Fact>]
let ``a diagnostics reply carries the daemon's observation verbatim`` () =
    for observation in
        [ FsHotWatch.ProjectModel.Observation.Rediscovering 5L
          FsHotWatch.ProjectModel.Observation.Unobserved
          ProjectModelFixtures.observation ] do
        let payload =
            JsonSerializer.Serialize(FsHotWatch.ProjectModelWire.payload observation)

        let resp =
            parseDiagnosticsResponse $"""{{"count":0,"unchecked":0,"projectModel":%s{payload}}}"""

        test <@ resp.ProjectModel = ProjectModelReading.Observed observation @>

[<Fact>]
let ``every unavailable model reading is explained with a cause AND a remedy; an available one says nothing`` () =
    let loadingFailed =
        FsHotWatch.ProjectModel.ofCompleted
            2L
            { Discovered = 4
              Loaded = 0
              OptionsMapped = 0
              Registered = 0 }

    let explain = ProjectModelReading.describeUnavailable "the-daemon-log"

    test <@ explain ProjectModelFixtures.available = None @>

    let rediscovering =
        explain (ProjectModelReading.Observed(FsHotWatch.ProjectModel.Observation.Rediscovering 8L))
        |> Option.defaultValue ""

    test <@ rediscovering.Contains "generation 8 is still in progress" @>
    test <@ rediscovering.Contains "Wait for discovery to settle" @>

    let unobserved =
        explain (ProjectModelReading.Observed FsHotWatch.ProjectModel.Observation.Unobserved)
        |> Option.defaultValue ""

    test <@ unobserved.Contains "no completed discovery" @>
    test <@ unobserved.Contains "the-daemon-log" @>

    let failed =
        explain (ProjectModelReading.Observed loadingFailed) |> Option.defaultValue ""

    test <@ failed.Contains "loading-failed" @>
    test <@ failed.Contains "Re-running will not clear this" @>

    let unreported =
        explain (ProjectModelReading.NotReported "the daemon did not report its project model")
        |> Option.defaultValue ""

    test <@ unreported.StartsWith("PROJECT MODEL NOT REPORTED: the daemon did not report", StringComparison.Ordinal) @>
    test <@ unreported.Contains "`fshw stop`" @>

[<Fact>]
let ``model receipts accept explicit analysis identity and reject malformed run identity`` () =
    let json =
        """{"daemonPhases":[],"modelReceipts":[
             {"runId":null,"modelGeneration":7,"refusals":[]},
             {"runId":"b0000000110040008000000000000110","modelGeneration":7,"refusals":["1 obligation"]},
             {"runId":"not-a-guid","modelGeneration":7,"refusals":[]},
             {"runId":null,"refusals":[]},
             {"runId":42,"modelGeneration":7,"refusals":[]}]}"""

    match DaemonEvidence.parse json with
    | DaemonEvidence.Served(_, ReceiptLedger.Offered receipts) ->
        // The analysis receipt names no run; the run receipt keeps its refusals. The
        // malformed run id, the missing generation and the non-string id are dropped,
        // which leaves nothing to vouch for them.
        test <@ receipts |> List.map (fun r -> r.RunId.IsNone) = [ true; false ] @>
        test <@ receipts |> List.map (fun r -> r.Generation) = [ 7L; 7L ] @>
        test <@ receipts |> List.map (fun r -> r.Refusals) = [ []; [ "1 obligation" ] ] @>
    | other -> failwithf "a served modelReceipts array must parse as Offered, got %A" other

    // A daemon with no evidence-minting plugin does not send the property at all, and that
    // is NOT the same as sending an empty array: it owes no receipt.
    match DaemonEvidence.parse """{"daemonPhases":[]}""" with
    | DaemonEvidence.Served(_, ReceiptLedger.NotOffered) -> ()
    | other -> failwithf "an absent modelReceipts property must parse as NotOffered, got %A" other

    match DaemonEvidence.parse """{"daemonPhases":[],"modelReceipts":[]}""" with
    | DaemonEvidence.Served(_, ReceiptLedger.Offered []) -> ()
    | other -> failwithf "an empty modelReceipts array must parse as Offered [], got %A" other

// --- test-scope: why the suite ran in full ----------------------------------

let private fullReply (extra: string) =
    $"""{{"kind":"full","ranProjects":2,"totalProjects":2%s{extra}}}"""

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a full-suite cause reaches the verdict scope from the test-scope reply`` () =
    let report = parseTestRunReport (fullReply ""","cause":"no-full-suite-baseline" """)
    test <@ TestScope.isFullSuite report.Scope @>
    let scope = VerdictFixtures.scopeOnTheWire report
    test <@ scope.["kind"].GetValue<string>() = "full" @>
    test <@ scope.["cause"].GetValue<string>() = "no-full-suite-baseline" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a full suite whose reply states no cause says nothing about one, rather than inventing one`` () =
    // An older daemon sends no cause. Its full suite stays a full suite, and the verdict
    // records `null`: "this reading does not say".
    for reply in [ fullReply ""; fullReply ""","cause":null""" ] do
        let report = parseTestRunReport reply
        test <@ report.Scope = FullSuite(2, None) @>
        test <@ isNull (VerdictFixtures.scopeOnTheWire report).["cause"] @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``every full-suite cause survives the test-scope reply and the verdict file under its own token`` () =
    for cause in FsHotWatch.TestPrune.FullSuiteCause.all do
        let token = FsHotWatch.TestPrune.FullSuiteCause.token cause
        let report = parseTestRunReport (fullReply $""","cause":"%s{token}" """)
        test <@ report.Scope = FullSuite(2, Some cause) @>
        test <@ (VerdictFixtures.scopeOnTheWire report).["cause"].GetValue<string>() = token @>
        // The describe line says why, in words rather than the token.
        let described = TestScope.describe report.Scope
        test <@ described.Contains(FsHotWatch.TestPrune.FullSuiteCause.describe cause) @>

    let tokens =
        FsHotWatch.TestPrune.FullSuiteCause.all
        |> List.map FsHotWatch.TestPrune.FullSuiteCause.token

    test <@ List.distinct tokens = tokens @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(""","cause":"a-cause-from-another-version" """)>]
[<InlineData(""","cause":42""")>]
let ``a full-suite cause this build cannot read fails closed to an unreadable scope`` (extra: string) =
    let report = parseTestRunReport (fullReply extra)
    test <@ TestScope.isUnreadable report.Scope @>

// --- test-scope: changed files whose changes selected no tests ----------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the not-selected files reach the verdict scope from the test-scope reply`` () =
    let report =
        parseTestRunReport (fullReply ""","notSelected":[{"file":"src/Lib/Broken.fs","reason":"fcs-errors"}]""")

    test <@ TestScope.isFullSuite report.Scope @>
    let scope = VerdictFixtures.scopeOnTheWire report
    test <@ scope.["notSelected"].[0].["file"].GetValue<string>() = "src/Lib/Broken.fs" @>
    test <@ scope.["notSelected"].[0].["reason"].GetValue<string>() = "fcs-errors" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``"no file was withheld" and "this reply does not say" are different bytes in the verdict scope`` () =
    // An older daemon sends no `notSelected`; that is silence, never "none".
    for reply in [ fullReply ""; fullReply ""","notSelected":null""" ] do
        let report = parseTestRunReport reply
        test <@ report.NotSelected = None @>
        test <@ isNull (VerdictFixtures.scopeOnTheWire report).["notSelected"] @>

    let none =
        parseTestRunReport (fullReply ""","notSelected":[]""")
        |> VerdictFixtures.scopeOnTheWire

    test <@ none.["notSelected"].ToJsonString() = "[]" @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(""","notSelected":[{"file":"src/A.fs","reason":"a-reason-from-another-version"}]""")>]
[<InlineData(""","notSelected":[{"reason":"fcs-errors"}]""")>]
[<InlineData(""","notSelected":["src/A.fs"]""")>]
[<InlineData(""","notSelected":"src/A.fs" """)>]
let ``a not-selected entry this build cannot read fails closed to an unreadable scope`` (extra: string) =
    let report = parseTestRunReport (fullReply extra)
    test <@ TestScope.isUnreadable report.Scope @>


// --- test-scope: which cause selected each project ----------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the selection attribution reaches the verdict scope from the test-scope reply`` () =
    let report =
        parseTestRunReport (
            fullReply ""","selectedBy":[{"project":"ProjA","causes":["dependency-fanout","changed-symbols"]}]"""
        )

    test <@ TestScope.isFullSuite report.Scope @>

    test
        <@
            report.SelectedBy = Some
                [ FsHotWatch.TestPrune.ProjectAttribution.ofCauses
                      "ProjA"
                      [ FsHotWatch.TestPrune.SelectionCause.DependencyFanout
                        FsHotWatch.TestPrune.SelectionCause.ChangedSymbols ] ]
        @>

    let scope = VerdictFixtures.scopeOnTheWire report
    test <@ scope.["selectedBy"].[0].["project"].GetValue<string>() = "ProjA" @>
    test <@ scope.["selectedBy"].[0].["causes"].[1].GetValue<string>() = "changed-symbols" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``classes a check skipped reach the verdict scope, and the check output names them`` () =
    let report =
        parseTestRunReport
            """{"kind":"filtered","ranProjects":1,"totalProjects":2,"selectedBy":[{"project":"ProjA","causes":["runtime-coverage"],"skippedClasses":["ProjA.LandTests","ProjA.GateTests"]}]}"""

    test <@ not (TestScope.isFullSuite report.Scope) @>

    test
        <@
            report.SelectedBy = Some
                [ { FsHotWatch.TestPrune.ProjectAttribution.ofCauses
                        "ProjA"
                        [ FsHotWatch.TestPrune.SelectionCause.RuntimeCoverage ] with
                      SkippedClasses = [ "ProjA.LandTests"; "ProjA.GateTests" ] } ]
        @>

    let scope = VerdictFixtures.scopeOnTheWire report
    test <@ scope.["kind"].GetValue<string>() = "filtered" @>
    test <@ scope.["selectedBy"].[0].["skippedClasses"].[1].GetValue<string>() = "ProjA.GateTests" @>

    let lines =
        FsHotWatch.Cli.ProgressRenderer.AgentHints.forVerdict
            (fun _ -> false)
            None
            (VerdictFixtures.checkVerdict report)

    test
        <@
            lines
            |> List.exists (fun line ->
                line.Contains "ProjA"
                && line.Contains "ProjA.LandTests, ProjA.GateTests"
                && line.Contains "checkSkipClasses")
        @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(""""skippedClasses":"ProjA.LandTests" """)>]
[<InlineData(""""skippedClasses":[3]""")>]
let ``skipped classes this build cannot read fail closed to an unreadable scope`` (field: string) =
    let report =
        parseTestRunReport (
            fullReply $""","selectedBy":[{{"project":"ProjA","causes":["runtime-coverage"],%s{field}}}]"""
        )

    test <@ TestScope.isUnreadable report.Scope @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the classes each cause named and how the project ran reach the verdict scope`` () =
    let report =
        parseTestRunReport (
            fullReply
                ""","selectedBy":[{"project":"ProjA","causes":["runtime-coverage","changed-symbols"],"namedClasses":{"changed-symbols":["ProjA.LibTests"]},"ran":"in-full"}]"""
        )

    test
        <@
            report.SelectedBy = Some
                [ { FsHotWatch.TestPrune.ProjectAttribution.ofCauses
                        "ProjA"
                        [ FsHotWatch.TestPrune.SelectionCause.RuntimeCoverage
                          FsHotWatch.TestPrune.SelectionCause.ChangedSymbols ] with
                      NamedClasses =
                          Map.ofList [ FsHotWatch.TestPrune.SelectionCause.ChangedSymbols, [ "ProjA.LibTests" ] ]
                      Ran = Some FsHotWatch.TestPrune.ProjectRun.InFull } ]
        @>

    let scope = VerdictFixtures.scopeOnTheWire report
    test <@ scope.["selectedBy"].[0].["namedClasses"].["changed-symbols"].[0].GetValue<string>() = "ProjA.LibTests" @>
    test <@ scope.["selectedBy"].[0].["ran"].GetValue<string>() = "in-full" @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(""""namedClasses":{"a-cause-from-another-version":["ProjA.LibTests"]}""")>]
[<InlineData(""""namedClasses":{"changed-symbols":"ProjA.LibTests"}""")>]
[<InlineData(""""namedClasses":["ProjA.LibTests"]""")>]
[<InlineData(""""ran":"sideways" """)>]
[<InlineData(""""ran":true""")>]
let ``named classes or a run mode this build cannot read fail closed to an unreadable scope`` (field: string) =
    let report =
        parseTestRunReport (
            fullReply $""","selectedBy":[{{"project":"ProjA","causes":["changed-symbols"],%s{field}}}]"""
        )

    test <@ TestScope.isUnreadable report.Scope @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a reply with no selection attribution says nothing, which is not an empty one`` () =
    for reply in [ fullReply ""; fullReply ""","selectedBy":null""" ] do
        let report = parseTestRunReport reply
        test <@ report.SelectedBy = None @>
        test <@ isNull (VerdictFixtures.scopeOnTheWire report).["selectedBy"] @>

    let none =
        parseTestRunReport (fullReply ""","selectedBy":[]""")
        |> VerdictFixtures.scopeOnTheWire

    test <@ none.["selectedBy"].ToJsonString() = "[]" @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(""","selectedBy":[{"project":"ProjA","causes":["a-cause-from-another-version"]}]""")>]
[<InlineData(""","selectedBy":[{"causes":["changed-symbols"]}]""")>]
[<InlineData(""","selectedBy":[{"project":"ProjA","causes":"changed-symbols"}]""")>]
[<InlineData(""","selectedBy":[{"project":"ProjA","causes":[42]}]""")>]
[<InlineData(""","selectedBy":"ProjA" """)>]
let ``a selection attribution this build cannot read fails closed to an unreadable scope`` (extra: string) =
    let report = parseTestRunReport (fullReply extra)
    test <@ TestScope.isUnreadable report.Scope @>

// --- test-scope: the seeds that each alone select the most tests ---------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the top seeds by fanout reach the verdict scope from the test-scope reply`` () =
    let report =
        parseTestRunReport (
            fullReply
                ""","seedFanout":{"kind":"top","seeds":[{"seed":"Lib.hub","tests":900},{"seed":"Lib.leaf","tests":3}]}"""
        )

    test <@ TestScope.isFullSuite report.Scope @>

    test
        <@
            report.SeedFanout = Some(
                FsHotWatch.TestPrune.SeedFanoutReading.Top
                    [ { Seed = "Lib.hub"; Tests = 900 }; { Seed = "Lib.leaf"; Tests = 3 } ]
            )
        @>

    let scope = VerdictFixtures.scopeOnTheWire report
    test <@ scope.["seedFanout"].["kind"].GetValue<string>() = "top" @>
    test <@ scope.["seedFanout"].["seeds"].[0].["seed"].GetValue<string>() = "Lib.hub" @>
    test <@ scope.["seedFanout"].["seeds"].[0].["tests"].GetValue<int>() = 900 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a fanout reading that was not measured says why, and an absent one says nothing`` () =
    let read extra =
        (parseTestRunReport (fullReply extra)).SeedFanout

    test <@ read ""","seedFanout":{"kind":"narrow"}""" = Some FsHotWatch.TestPrune.SeedFanoutReading.Narrow @>

    test
        <@
            read ""","seedFanout":{"kind":"over-budget","seeds":250}""" = Some(
                FsHotWatch.TestPrune.SeedFanoutReading.OverBudget 250
            )
        @>

    test
        <@ read ""","seedFanout":{"kind":"no-selection"}""" = Some FsHotWatch.TestPrune.SeedFanoutReading.NoSelection @>

    test <@ read "" = None @>
    test <@ read ""","seedFanout":null""" = None @>
    test <@ isNull (VerdictFixtures.scopeOnTheWire (parseTestRunReport (fullReply ""))).["seedFanout"] @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(""","seedFanout":{"kind":"a-kind-from-another-version"}""")>]
[<InlineData(""","seedFanout":{"kind":"top","seeds":[{"seed":"Lib.hub"}]}""")>]
[<InlineData(""","seedFanout":{"kind":"over-budget"}""")>]
[<InlineData(""","seedFanout":{"kind":"over-budget","seeds":1.5}""")>]
[<InlineData(""","seedFanout":{"kind":"top","seeds":[3]}""")>]
[<InlineData(""","seedFanout":{"kind":"top","seeds":"Lib.hub"}""")>]
[<InlineData(""","seedFanout":"top" """)>]
let ``a fanout reading this build cannot read fails closed to an unreadable scope`` (extra: string) =
    let report = parseTestRunReport (fullReply extra)
    test <@ TestScope.isUnreadable report.Scope @>

// --- test-scope: what the graded selection was priced at -----------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a selection's price reaches the verdict scope from the test-scope reply`` () =
    let report =
        parseTestRunReport (
            fullReply
                ""","price":{"estimateMs":1189.5,"pricedClasses":258,"unpricedClasses":2,"unpricedProjects":["New.Tests"]}"""
        )

    test <@ TestScope.isFullSuite report.Scope @>

    test
        <@
            report.Price = Some
                { FsHotWatch.TestPrune.SelectionPrice.Reading.EstimateMs = 1189.5
                  FsHotWatch.TestPrune.SelectionPrice.Reading.PricedClasses = 258
                  FsHotWatch.TestPrune.SelectionPrice.Reading.UnpricedClasses = 2
                  FsHotWatch.TestPrune.SelectionPrice.Reading.UnpricedProjects = [ "New.Tests" ] }
        @>

    let scope = VerdictFixtures.scopeOnTheWire report
    test <@ scope.["price"].["estimateMs"].GetValue<float>() = 1189.5 @>
    test <@ scope.["price"].["unpricedProjects"].[0].GetValue<string>() = "New.Tests" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an absent or null price says nothing`` () =
    let read extra =
        (parseTestRunReport (fullReply extra)).Price

    test <@ read "" = None @>
    test <@ read ""","price":null""" = None @>
    test <@ isNull (VerdictFixtures.scopeOnTheWire (parseTestRunReport (fullReply ""))).["price"] @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(""","price":"cheap" """)>]
[<InlineData(""","price":{"pricedClasses":1,"unpricedClasses":0,"unpricedProjects":[]}""")>]
[<InlineData(""","price":{"estimateMs":"1","pricedClasses":1,"unpricedClasses":0,"unpricedProjects":[]}""")>]
[<InlineData(""","price":{"estimateMs":1.0,"pricedClasses":1.5,"unpricedClasses":0,"unpricedProjects":[]}""")>]
[<InlineData(""","price":{"estimateMs":1.0,"pricedClasses":1,"unpricedProjects":[]}""")>]
[<InlineData(""","price":{"estimateMs":1.0,"pricedClasses":1,"unpricedClasses":0}""")>]
[<InlineData(""","price":{"estimateMs":1.0,"pricedClasses":1,"unpricedClasses":0,"unpricedProjects":[3]}""")>]
let ``a price this build cannot read fails closed to an unreadable scope`` (extra: string) =
    let report = parseTestRunReport (fullReply extra)
    test <@ TestScope.isUnreadable report.Scope @>

// --- test-scope: the evidence for the graded run, from the same reply ----------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the test-scope reply's evidence for the graded run is read beside the run`` () =
    let runId = Guid.Parse("d0000000-2500-4000-8000-000000000250")

    let report =
        parseTestRunReport (
            fullReply
                $""","evidence":{{"runId":"%s{runId.ToString("N")}","modelGeneration":7,"refusals":["ProjA: tests failed or timed out"]}}"""
        )

    let expected: ModelReceipt =
        { RunId = Some runId
          Generation = 7L
          Refusals = [ "ProjA: tests failed or timed out" ] }

    test <@ report.GradedEvidence = GradedEvidenceReading.Reported(Some expected) @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("", "not-reported")>]
[<InlineData(""","evidence":null""", "none")>]
[<InlineData(""","evidence":{"modelGeneration":7}""", "none")>]
[<InlineData(""","evidence":{"runId":"not-a-guid","modelGeneration":7}""", "none")>]
[<InlineData(""","evidence":{"runId":"d0000000250040008000000000000250"}""", "none")>]
[<InlineData(""","evidence":"d0000000250040008000000000000250" """, "none")>]
let ``a graded evidence the reply does not send, or that cannot be placed, is not evidence``
    (extra: string)
    (kind: string)
    =
    // Absent is an older daemon, which the verdict grades by the ledger as before. Anything
    // sent that cannot be placed holds no evidence for the run, and refuses the green.
    let expected =
        match kind with
        | "not-reported" -> GradedEvidenceReading.NotReported
        | _ -> GradedEvidenceReading.Reported None

    test <@ (parseTestRunReport (fullReply extra)).GradedEvidence = expected @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a test-scope reply's outcome keys are read per project, and a reply without them says nothing`` () =
    // ADR-059 step 7b: the outcome-store key each project's full run over this tree has.
    let key = "ak1:" + String.replicate 64 "a"

    let report =
        parseTestRunReport (fullReply $""","outcomeKeys":{{"A.Tests":"%s{key}","B.Tests":"not a key"}}""")

    // A value that is not a key is dropped, never looked up.
    test <@ report.OutcomeKeys = Some(Map.ofList [ "A.Tests", (FsHotWatch.ActionKey.KeyValue.tryParse key).Value ]) @>
    test <@ (parseTestRunReport (fullReply "")).OutcomeKeys = None @>
    test <@ (parseTestRunReport (fullReply ""","outcomeKeys":"oops" """)).OutcomeKeys = None @>

/// Agent mode is machine-only: one compact JSON line on stdout (the agent envelope,
/// `AgentEnvelope.Contract`), nothing on stderr, and the human output kept on disk in
/// `.fshw/agent-output.log` where the envelope points.
///
/// Every "absent" assertion here has a positive control beside it: an envelope that
/// leaves out the human block also leaves it out when the command printed nothing.
///
/// Serialized with the other process-global mutators: `capture` and the end-to-end
/// cases swap `Console.Out` / `Console.Error`.
[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.LogGlobalCollectionName)>]
module FsHotWatch.Tests.AgentEnvelopeTests

open System
open System.IO
open System.Text.Json
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Cli
open FsHotWatch.Cli.DaemonConfig
open FsHotWatch.Cli.IpcParsing
open FsHotWatch.Cli.Program
open FsHotWatch.Tests.TestHelpers

/// The envelope parsed back, with the root element.
let parse (line: string) : JsonElement =
    use doc = JsonDocument.Parse line
    doc.RootElement.Clone()

let str (e: JsonElement) (name: string) : string = e.GetProperty(name).GetString()

/// Struct-receiver calls cannot appear inside a quotation over a captured local (FS3155),
/// so these take the element by value.
let prop (e: JsonElement) (name: string) : JsonElement = e.GetProperty name

let num (e: JsonElement) (name: string) : int = e.GetProperty(name).GetInt32()

let has (e: JsonElement) (name: string) : bool =
    let mutable found = Unchecked.defaultof<JsonElement>
    e.TryGetProperty(name, &found)

let strings (e: JsonElement) (name: string) : string list =
    e.GetProperty(name).EnumerateArray()
    |> Seq.map (fun x -> x.GetString())
    |> Seq.toList

let facts (outcome: string) (scope: TestScope option) (reasons: string list) : AgentEnvelope.Facts =
    { Outcome = outcome
      Scope = scope
      Reasons = reasons
      ReasonsOmitted = 0
      FromVerdictFile = true
      Reused = None }

/// What a human run of `verdict` writes on a stale tree: the block the ticket names.
let humanBlock =
    [ "✗ stale: the verdict describes a different tree (verdict sha256:a, current sha256:b)"
      "    verdict tree  sha256:a"
      "  Re-run `fshw check` (or `fshw confirm` for unfiltered full-suite evidence). Never reuse it." ]

// --- cleanLines ---

[<Fact(Timeout = 15000)>]
let ``cleanLines strips ANSI, keeps what a carriage return left on screen, and drops blank lines`` () =
    let raw =
        [ "\u001b[31m✗\u001b[0m red"
          "spinner 1\rspinner 2\rdone"
          ""
          "   "
          "kept  " ]

    test <@ AgentEnvelope.cleanLines raw = [ "✗ red"; "done"; "kept" ] @>

// --- render: the contract ---

[<Fact(Timeout = 15000)>]
let ``an envelope is ONE line of JSON naming its contract, command and exit code`` () =
    let line =
        AgentEnvelope.render
            "check"
            0
            (AgentEnvelope.Shape.VerdictBacked(Some(facts "green" (Some(FullSuite(3, None))) [])))
            (Some [])
            None

    test <@ not (line.Contains "\n") @>
    let e = parse line
    test <@ str e "fshw" = AgentEnvelope.Contract @>
    test <@ str e "command" = "check" @>
    test <@ num e "exit" = 0 @>
    test <@ str e "outcome" = "green" @>
    test <@ str (prop e "scope") "kind" = "full" @>
    test <@ num (prop e "scope") "ran" = 3 @>
    test <@ str e "verdict" = Verdict.RelativePath @>
    test <@ str e "output" = AgentEnvelope.TranscriptRelativePath @>
    test <@ List.isEmpty (strings e "reasons") @>

[<Fact(Timeout = 15000)>]
let ``a red envelope carries its reasons and NOT the human block`` () =
    let line =
        AgentEnvelope.render
            "check"
            1
            (AgentEnvelope.Shape.VerdictBacked(Some(facts "red" (Some(FullSuite(1, None))) [ "lint src/A.fs: boom" ])))
            (Some humanBlock)
            None

    let e = parse line
    test <@ str e "outcome" = "red" @>
    test <@ strings e "reasons" = [ "lint src/A.fs: boom" ] @>
    test <@ not (has e "reasonsFrom") @>
    // The human block is absent from the envelope...
    test <@ not (line.Contains "✗") @>
    test <@ not (line.Contains "Re-run") @>
    // ...and present in what the command printed (positive control).
    test <@ humanBlock |> List.exists (fun l -> l.Contains "✗") @>
    test <@ humanBlock |> List.exists (fun l -> l.Contains "Re-run") @>

[<Fact(Timeout = 15000)>]
let ``a filtered green says how little it covered`` () =
    let e =
        parse (
            AgentEnvelope.render
                "check"
                0
                (AgentEnvelope.Shape.VerdictBacked(Some(facts "green" (Some(ImpactFiltered(1, 6))) [])))
                (Some [])
                None
        )

    test <@ str (prop e "scope") "kind" = "filtered" @>
    test <@ num (prop e "scope") "ran" = 1 @>
    test <@ num (prop e "scope") "total" = 6 @>
    test <@ (str e "caveat").Contains "1 of 6" @>

[<Fact(Timeout = 15000)>]
let ``a full-suite green carries no caveat`` () =
    let e =
        parse (
            AgentEnvelope.render
                "confirm"
                0
                (AgentEnvelope.Shape.VerdictBacked(Some(facts "green" (Some(FullSuite(6, None))) [])))
                (Some [])
                None
        )

    test <@ not (has e "caveat") @>

[<Fact(Timeout = 15000)>]
let ``a failure with no verdict to explain it takes its reasons from the output tail`` () =
    let transcript = [ for i in 1..15 -> $"line %d{i}" ]

    let e =
        parse (AgentEnvelope.render "check" 2 (AgentEnvelope.Shape.VerdictBacked None) (Some transcript) None)

    test <@ str e "outcome" = "incomplete" @>
    test <@ strings e "reasons" = [ for i in 6..15 -> $"line %d{i}" ] @>
    test <@ str e "reasonsFrom" = "output" @>
    test <@ not (has e "verdict") @>

[<Fact(Timeout = 15000)>]
let ``a success with no verdict carries no output tail`` () =
    let e =
        parse (AgentEnvelope.render "check" 0 (AgentEnvelope.Shape.VerdictBacked None) (Some [ "chatter" ]) None)

    test <@ str e "outcome" = "ok" @>
    test <@ List.isEmpty (strings e "reasons") @>
    test <@ not (has e "reasonsFrom") @>

[<Fact(Timeout = 15000)>]
let ``exit codes without a verdict map to outcomes`` () =
    let outcomeOf code =
        str (parse (AgentEnvelope.render "check" code (AgentEnvelope.Shape.VerdictBacked None) None None)) "outcome"

    test <@ outcomeOf 1 = "red" @>
    test <@ outcomeOf 2 = "incomplete" @>
    test <@ outcomeOf 3 = "no-verdict" @>
    test <@ outcomeOf 4 = "stale" @>
    test <@ outcomeOf 5 = "no-verdict" @>
    test <@ outcomeOf 6 = "in-flight" @>
    test <@ outcomeOf 130 = "signalled" @>
    test <@ outcomeOf 42 = "fail" @>

[<Fact(Timeout = 15000)>]
let ``a long or multi-line reason is collapsed to one bounded line`` () =
    let long = String('x', 1000)

    let e =
        parse (
            AgentEnvelope.render
                "check"
                1
                (AgentEnvelope.Shape.VerdictBacked(Some(facts "red" None [ "first\nsecond"; long ])))
                None
                None
        )

    let reasons = strings e "reasons"
    test <@ reasons.[0] = "first second" @>
    test <@ reasons.[1].Length <= AgentEnvelope.MaxReasonChars @>

[<Fact(Timeout = 15000)>]
let ``omitted reasons are counted`` () =
    let e =
        parse (
            AgentEnvelope.render
                "check"
                1
                (AgentEnvelope.Shape.VerdictBacked(
                    Some
                        { facts "red" None [ "a" ] with
                            ReasonsOmitted = 4 }
                ))
                None
                None
        )

    test <@ num e "reasonsOmitted" = 4 @>

[<Fact(Timeout = 15000)>]
let ``an output-backed verb carries its own lines, bounded, and no reasons`` () =
    let transcript = [ for i in 1 .. AgentEnvelope.MaxLines + 5 -> $"build: ok %d{i}" ]

    let e =
        parse (AgentEnvelope.render "status" 0 AgentEnvelope.Shape.OutputBacked (Some transcript) None)

    test <@ str e "outcome" = "ok" @>
    test <@ strings e "lines" = List.truncate AgentEnvelope.MaxLines transcript @>
    test <@ num e "linesOmitted" = 5 @>
    test <@ not (has e "reasons") @>
    test <@ not (has e "scope") @>

[<Fact(Timeout = 15000)>]
let ``an output-backed failure is fail`` () =
    let e =
        parse (AgentEnvelope.render "scan" 1 AgentEnvelope.Shape.OutputBacked (Some [ "oops" ]) None)

    test <@ str e "outcome" = "fail" @>
    test <@ strings e "lines" = [ "oops" ] @>

[<Fact(Timeout = 15000)>]
let ``an envelope with no transcript names no output file`` () =
    let e =
        parse (AgentEnvelope.render "verdict" 5 (AgentEnvelope.Shape.VerdictBacked None) None None)

    test <@ not (has e "output") @>

// --- factsOf: where the facts come from ---

[<Fact(Timeout = 15000)>]
let ``the verdict verb reports a missing verdict as no-verdict with its reason`` () =
    let f =
        AgentEnvelope.factsOf (AgentEnvelope.Evidence.ByVerdictVerb(Verdict.Report.NoVerdict "no verdict on disk")) 5

    test <@ f |> Option.map _.Outcome = Some "no-verdict" @>
    test <@ f |> Option.map _.Reasons = Some [ "no verdict on disk" ] @>
    test <@ f |> Option.map _.FromVerdictFile = Some false @>

[<Fact(Timeout = 15000)>]
let ``after a run, a missing verdict yields no facts`` () =
    test <@ AgentEnvelope.factsOf (AgentEnvelope.Evidence.AfterRun(Verdict.Report.NoVerdict "none")) 2 = None @>

/// A lint red cause in `file`.
let lintCause (file: string) : Verdict.RedCause =
    { Source = "lint"
      File = file
      Severity = "error"
      Message = Verdict.RedCauseMessage.ofLedger "logs/daemon.log" "lint" file "boom"
      Kind = Verdict.AboutThisTree }

/// A `check` verdict read against `model`, with the given outcome, exit code, plugins and causes.
let verdictIn
    (model: ProjectModelReading)
    (outcome: Verdict.Outcome)
    (exitCode: int)
    (plugins: Verdict.PluginVerdict list)
    (causes: Verdict.RedCause list)
    : Verdict.Verdict =
    Verdict.create
        Verdict.Check
        (BaselineFixtures.reportOf (FullSuite(1, None)))
        ({ Hash = "sha256:abc"
           FileCount = 1
           SkippedCount = 0
           DeclaredCount = 0
           AbsentDeclarationCount = 0 }
        : TreeHash.Tree)
        (Some [])
        outcome
        exitCode
        plugins
        []
        Verdict.CheckComparison.notRecorded
        causes
        model
        (fun _ -> Map.empty)

/// A `check` verdict against an available project model.
let verdictOf = verdictIn ProjectModelFixtures.available

let failingPlugin (name: string) (summary: string option) : Verdict.PluginVerdict =
    { Name = name
      Outcome = Verdict.PluginOutcome.Fail
      ElapsedMs = Some 10L
      Summary = summary }

/// A red `check` verdict: lint failed, with one red cause.
let redVerdict () : Verdict.Verdict =
    verdictOf Verdict.Red 1 [ failingPlugin "lint" (Some "1 error") ] [ lintCause "src/A.fs" ]

[<Fact(Timeout = 15000)>]
let ``a red verdict's facts name the failing plugin and the cause`` () =
    let f =
        AgentEnvelope.factsOf (AgentEnvelope.Evidence.ByVerdictVerb(Verdict.Report.Applies(redVerdict ()))) 1

    test <@ f |> Option.map _.Outcome = Some "red" @>
    let reasons = f |> Option.map _.Reasons |> Option.defaultValue []
    test <@ reasons |> List.exists (fun r -> r.StartsWith "lint: fail") @>
    test <@ reasons |> List.exists (fun r -> r.Contains "src/A.fs" && r.Contains "boom") @>
    test <@ f |> Option.map _.Scope = Some(Some(FullSuite(1, None))) @>

[<Fact(Timeout = 15000)>]
let ``after a run, a verdict that disagrees with the exit code is not this run's answer`` () =
    let report = Verdict.Report.Applies(redVerdict ())
    test <@ AgentEnvelope.factsOf (AgentEnvelope.Evidence.AfterRun report) 2 = None @>
    // Positive control: the same verdict with the exit code it records is used.
    test <@ (AgentEnvelope.factsOf (AgentEnvelope.Evidence.AfterRun report) 1).IsSome @>

[<Fact(Timeout = 15000)>]
let ``the verdict verb reports a stale verdict as stale, with its reason`` () =
    let f =
        AgentEnvelope.factsOf
            (AgentEnvelope.Evidence.ByVerdictVerb(Verdict.Report.Stale(redVerdict (), "stale: different tree")))
            4

    test <@ f |> Option.map _.Outcome = Some "stale" @>
    test <@ f |> Option.map _.Reasons = Some [ "stale: different tree" ] @>

[<Fact(Timeout = 15000)>]
let ``the verdict verb reports an in-flight verdict as in-flight, with its reason`` () =
    let f =
        AgentEnvelope.factsOf
            (AgentEnvelope.Evidence.ByVerdictVerb(Verdict.Report.InFlight(redVerdict (), "a check is running")))
            6

    test <@ f |> Option.map _.Outcome = Some "in-flight" @>
    test <@ f |> Option.map _.Reasons = Some [ "a check is running" ] @>

[<Fact(Timeout = 15000)>]
let ``after a run, a stale verdict on disk is not this run's answer`` () =
    let stale = Verdict.Report.Stale(redVerdict (), "stale")
    test <@ AgentEnvelope.factsOf (AgentEnvelope.Evidence.AfterRun stale) 1 = None @>
    // Positive control: the same verdict, applying, is this run's answer.
    test <@ (AgentEnvelope.factsOf (AgentEnvelope.Evidence.AfterRun(Verdict.Report.Applies(redVerdict ()))) 1).IsSome @>

[<Fact(Timeout = 15000)>]
let ``an incomplete or model-unavailable verdict leads its reasons with why`` () =
    let incomplete =
        AgentEnvelope.ofVerdict (verdictOf (Verdict.Incomplete "coverage unconfirmed") 2 [] [])

    test <@ incomplete.Outcome = "incomplete" @>
    test <@ List.tryHead incomplete.Reasons = Some "coverage unconfirmed" @>

    let unavailable =
        AgentEnvelope.ofVerdict (
            verdictIn
                (ProjectModelReading.NotReported "the daemon did not report its project model")
                (Verdict.ModelUnavailable "no project model")
                2
                []
                []
        )

    test <@ unavailable.Outcome = "model-unavailable" @>
    test <@ List.tryHead unavailable.Reasons = Some "no project model" @>

[<Fact(Timeout = 15000)>]
let ``a failing plugin with no summary, or a blank one, is named alone`` () =
    let f =
        AgentEnvelope.ofVerdict (
            verdictOf
                Verdict.Red
                1
                [ failingPlugin "build" None
                  failingPlugin "format" (Some "   ")
                  failingPlugin "lint" (Some "2 errors") ]
                [ lintCause "src/A.fs" ]
        )

    test <@ f.Reasons |> List.contains "build: fail" @>
    test <@ f.Reasons |> List.contains "format: fail" @>
    // Positive control: a summary that says something is kept.
    test <@ f.Reasons |> List.contains "lint: fail — 2 errors" @>

[<Fact(Timeout = 15000)>]
let ``red causes the verdict truncated are counted as omitted`` () =
    let causes =
        [ for i in 1 .. Verdict.MaxRedCauses + 3 -> lintCause $"src/F%d{i}.fs" ]

    let f = AgentEnvelope.ofVerdict (verdictOf Verdict.Red 1 [] causes)
    test <@ f.ReasonsOmitted = 3 @>
    test <@ f.Reasons |> List.filter (fun r -> r.StartsWith "lint src/F") |> List.length = Verdict.MaxRedCauses @>
    // Positive control: a verdict listing every cause omits none.
    test <@ (AgentEnvelope.ofVerdict (redVerdict ())).ReasonsOmitted = 0 @>

[<Fact(Timeout = 15000)>]
let ``a scope with no counts reports only its kind`` () =
    let kindOf scope =
        let e =
            parse (
                AgentEnvelope.render
                    "check"
                    3
                    (AgentEnvelope.Shape.VerdictBacked(Some(facts "no-verdict" (Some scope) [ "why" ])))
                    None
                    None
            )

        str (prop e "scope") "kind", has (prop e "scope") "ran"

    test <@ kindOf (NoTestsRun NoTestsReason.NoRunYet) = ("none", false) @>
    test <@ kindOf ScopeUnknown = ("unknown", false) @>
    test <@ kindOf (ScopeUnreadable "torn") = ("unreadable", false) @>
    // Positive control: a counted scope carries its counts.
    test <@ kindOf (FullSuite(2, None)) = ("full", true) @>

// --- capture: the human output goes to the transcript, not the terminal ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``capture sends stdout and stderr to the transcript and restores the console`` () =
    withTempDir "agent-capture" (fun root ->
        let priorOut = Console.Out
        let priorErr = Console.Error

        let exitCode, lines =
            AgentEnvelope.capture root (fun () ->
                printfn "to stdout"
                eprintfn "\u001b[31mto stderr\u001b[0m"
                3)

        test <@ exitCode = 3 @>
        test <@ lines = [ "to stdout"; "to stderr" ] @>
        test <@ obj.ReferenceEquals(Console.Out, priorOut) @>
        test <@ obj.ReferenceEquals(Console.Error, priorErr) @>

        let onDisk =
            File.ReadAllText(Path.Combine(root, AgentEnvelope.TranscriptRelativePath))

        test <@ onDisk.Contains "to stderr" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``capture restores the console when the action throws`` () =
    withTempDir "agent-capture-throw" (fun root ->
        let priorErr = Console.Error

        raises<InvalidOperationException> <@ AgentEnvelope.capture root (fun () -> invalidOp "boom") @>

        test <@ obj.ReferenceEquals(Console.Error, priorErr) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a scan progress line goes to the stderr of the moment, so capture receives it`` () =
    withTempDir "agent-capture-heartbeat" (fun root ->
        let priorErr = Console.Error
        use earlier = new StringWriter()
        // Print once BEFORE the capture, so a function that bound whichever stderr it
        // first saw would be pinned to `earlier` and miss the transcript.
        Console.SetError earlier

        try
            ScanHeartbeat.emitLine "scanning 1/4"
        finally
            Console.SetError priorErr

        let _, lines =
            AgentEnvelope.capture root (fun () ->
                ScanHeartbeat.emitLine "scanning 3/4"
                0)

        test <@ lines |> List.exists (fun l -> l.Contains "scanning 3/4") @>
        // Positive control: the earlier line went to the earlier writer.
        test <@ earlier.ToString().Contains "scanning 1/4" @>)


// --- which verbs are gated ---

[<Fact(Timeout = 15000)>]
let ``agentGateFor routes each verb`` () =
    test <@ agentGateFor (Command.Check []) = AgentGate.VerdictAfterRun @>
    test <@ agentGateFor (Command.Confirm []) = AgentGate.VerdictAfterRun @>
    test <@ agentGateFor Command.Verdict = AgentGate.VerdictRead @>
    test <@ agentGateFor (Command.Status(None, [])) = AgentGate.OwnOutput @>
    test <@ agentGateFor Command.Scan = AgentGate.OwnOutput @>
    // The daemon's own process, and verbs whose output IS the product, are never gated.
    test <@ agentGateFor Command.Start = AgentGate.Ungated @>
    test <@ agentGateFor Command.Init = AgentGate.Ungated @>
    test <@ agentGateFor (Command.DeadCode []) = AgentGate.Ungated @>

[<Fact(Timeout = 15000)>]
let ``commandToken names verbs as the CLI spells them`` () =
    test <@ commandToken (Command.Check []) = "check" @>
    test <@ commandToken (Command.TestRerun []) = "test-rerun" @>
    test <@ commandToken (Command.DeadCode []) = "dead-code" @>

// --- end to end: `verdict` in agent mode vs without ---

let fakeConfig: DaemonConfiguration =
    { defaultTestConfig () with
        Build = None
        Format = Off
        Lint = false
        Cache = CacheBackendConfig.NoCache }

let fakeIpc () : IpcOps =
    { Shutdown = fun _ -> async { return "shutting down" }
      ReleaseIfSole = fun _ -> async { return "released" }
      Scan = fun _ _ -> async { return "scan started" }
      ScanStatus = fun _ -> async { return "idle" }
      GetStatus = fun _ -> async { return "{}" }
      GetPluginStatus = fun _ _ -> async { return "{}" }
      RunCommand = fun _ name _ -> async { return FsHotWatch.Ipc.unknownCommandReply name }
      RunCommandFor = fun _ _ name _ -> async { return FsHotWatch.Ipc.unknownCommandReply name }
      GetDiagnostics = fun _ _ -> async { return """{"count": 0, "files": {}}""" }
      WaitForScan = fun _ _ -> async { return "idle" }
      WaitForComplete = fun _ _ -> async { return "{}" }
      WaitForRest = fun _ _ -> async { return "rest" }
      TriggerBuild = fun _ -> async { return "{}" }
      FormatAll = fun _ -> async { return "formatted 0 files" }
      RerunPlugin = fun _ _ -> async { return "{}" }
      Invalidate = fun _ -> async { return "invalidated" }
      IsRunning = fun _ -> true
      LaunchDaemon = fun _ _ _ -> () }

/// Run `verdict` in `root` with `agent`, returning (stdout, stderr, exit code).
let runVerdict (root: string) (agent: bool) : string * string * int =
    let priorOut = Console.Out
    let priorErr = Console.Error
    use out = new StringWriter()
    use err = new StringWriter()
    Console.SetOut out
    Console.SetError err

    let exitCode =
        try
            executeCommand
                ""
                (fun _ -> Unchecked.defaultof<_>)
                (fakeIpc ())
                root
                "pipe-agent-envelope"
                Command.Verdict
                { defaultGlobalOptions with
                    AgentMode = Some agent }
                fakeConfig
                5.0
        finally
            Console.SetOut priorOut
            Console.SetError priorErr

    out.ToString(), err.ToString(), exitCode

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``verdict in agent mode prints only the envelope: one stdout line, empty stderr`` () =
    withTempDir "agent-verdict" (fun root ->
        let stdout, stderr, exitCode = runVerdict root true
        test <@ exitCode = 5 @>
        test <@ stderr = "" @>
        let lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        test <@ lines.Length = 1 @>
        let e = parse lines.[0]
        test <@ str e "fshw" = AgentEnvelope.Contract @>
        test <@ str e "command" = "verdict" @>
        test <@ str e "outcome" = "no-verdict" @>
        test <@ num e "exit" = 5 @>
        test <@ not (List.isEmpty (strings e "reasons")) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``verdict without agent mode still prints the human block (positive control)`` () =
    withTempDir "human-verdict" (fun root ->
        let stdout, stderr, exitCode = runVerdict root false
        test <@ exitCode = 5 @>
        test <@ stderr.Contains "✗" @>
        test <@ not (stdout.Contains AgentEnvelope.Contract) @>)

// --- confirm that REUSES a stored verdict says so (AUTOMATION-1355) ---

/// The run id of the seeded full-suite green: the run `confirm` reuses.
let private seededRunId = Guid.Parse "6a1f0c3e9b2d4f5a8e7c1b0d2f3a4e5b"

/// A full-suite green `confirm` verdict for THIS tree from THIS binary, earned by
/// `seededRunId`: exactly what `confirm`'s fast path answers from. Asserts the fast path
/// will be taken, so a test that reaches the slow path fails as a setup error.
let private seedReusableGreen (root: string) : Verdict.Verdict =
    Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
    File.WriteAllText(Path.Combine(root, "src", "Lib.fs"), "module Lib\nlet x = 1\n")
    let tree = TreeHash.compute root []

    let verdict =
        Verdict.create
            Verdict.Confirm
            { BaselineFixtures.reportOf (FullSuite(1, None)) with
                RunId = Some seededRunId }
            ({ Hash = tree.Hash
               FileCount = tree.FileCount
               SkippedCount = tree.SkippedCount
               DeclaredCount = tree.DeclaredCount
               AbsentDeclarationCount = tree.AbsentDeclarationCount }
            : TreeHash.Tree)
            (Some [])
            (Verdict.Green BaselineFixtures.baseline)
            0
            ([ { Name = "test-prune"
                 Outcome = Verdict.PluginOutcome.Ok
                 ElapsedMs = Some 1000L
                 Summary = Some "ok" } ]
            : Verdict.PluginVerdict list)
            []
            Verdict.CheckComparison.notRecorded
            []
            ProjectModelFixtures.available
            (fun _ -> Map.empty)

    Verdict.write root verdict

    match Verdict.priorConfirmation root [] with
    | Verdict.PriorConfirmation.StillApplies(stored, _) -> stored
    | Verdict.PriorConfirmation.MustEarn -> failwith "setup: expected confirm's fast path to be taken"

/// Run `confirm` in `root` with `agent`, returning (stdout, stderr, exit code). The fast
/// path answers before any daemon contact, so a daemon factory that throws is the
/// assertion that none was started.
let private runConfirm (root: string) (agent: bool) : string * string * int =
    let priorOut = Console.Out
    let priorErr = Console.Error
    use out = new StringWriter()
    use err = new StringWriter()
    Console.SetOut out
    Console.SetError err

    let exitCode =
        try
            executeCommand
                ""
                (fun _ -> failwith "the confirm fast path must not create a daemon")
                (fakeIpc ())
                root
                "pipe-agent-envelope"
                (Command.Confirm [])
                { defaultGlobalOptions with
                    AgentMode = Some agent }
                fakeConfig
                5.0
        finally
            Console.SetOut priorOut
            Console.SetError priorErr

    out.ToString(), err.ToString(), exitCode

/// THE DEFECT. A second `confirm` on an unchanged tree answers from the verdict the
/// first one earned (documented: README "Running the suite again", ADR-059 §13), and
/// leaves `.fshw/verdict.json` byte-identical. Its envelope was indistinguishable from
/// one whose run had just executed, so a deploy gate reading it could not tell that
/// THIS invocation ran nothing. The envelope must say so, naming the run that earned it.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an agent-mode confirm that reuses a stored verdict says so and names the run that earned it`` () =
    withTempDir "agent-confirm-reused" (fun root ->
        let stored = seedReusableGreen root
        let stdout, stderr, exitCode = runConfirm root true
        test <@ exitCode = 0 @>
        test <@ stderr = "" @>
        let e = parse (stdout.Trim())
        test <@ str e "command" = "confirm" @>
        test <@ str e "outcome" = "green" @>
        test <@ has e "reused" @>
        let reused = prop e "reused"
        test <@ str reused "runId" = seededRunId.ToString("N") @>
        test <@ (prop reused "producedAt").GetDateTime().ToUniversalTime() = stored.ProducedAt.ToUniversalTime() @>)

// --- the daemon before this command wedged (FSHW-128) ---

/// The recovery message a wedge self-stop leaves in `.fshw/last-wedge`, with the clause
/// `describeAwaiting` adds: longer than a reason may be, so a cut would lose that clause.
let private wedgeBreadcrumb =
    PluginWedge.wedgeRecoveryMessage "test-prune" (DateTime(2026, 12, 21, 13, 36, 37)) (TimeSpan.FromMinutes 65.0)
    + " — awaiting "
    + String('x', AgentEnvelope.MaxReasonChars)
    + " test host Lib.Tests"

/// FSHW-128: the breadcrumb went only to stderr, which agent mode sends to the transcript,
/// so no gate log an agent reads named what wedged.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an agent-mode check after a wedge self-stop carries the whole breadcrumb in its envelope, once`` () =
    withTempDir "agent-last-wedge" (fun root ->
        seedReusableGreen root |> ignore
        PluginWedge.writeBreadcrumb root wedgeBreadcrumb

        let stdout, stderr, exitCode = runConfirm root true
        test <@ exitCode = 0 @>
        test <@ stderr = "" @>
        let e = parse (stdout.Trim())
        test <@ str e "lastWedge" = wedgeBreadcrumb @>
        test <@ (str e "lastWedge").EndsWith "test host Lib.Tests" @>
        test <@ PluginWedge.consumeBreadcrumb root = None @>

        let again, _, _ = runConfirm root true
        test <@ not (has (parse (again.Trim())) "lastWedge") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``verdict reads a stored answer and leaves the breadcrumb for the next verb that runs`` () =
    withTempDir "agent-verdict-last-wedge" (fun root ->
        PluginWedge.writeBreadcrumb root wedgeBreadcrumb

        let stdout, _, _ = runVerdict root true
        test <@ not (has (parse (stdout.Trim())) "lastWedge") @>
        test <@ PluginWedge.consumeBreadcrumb root = Some wedgeBreadcrumb @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a human-mode check after a wedge self-stop still prints the breadcrumb`` () =
    withTempDir "human-last-wedge" (fun root ->
        seedReusableGreen root |> ignore
        PluginWedge.writeBreadcrumb root wedgeBreadcrumb

        let _, stderr, _ = runConfirm root false
        test <@ stderr.Contains("⚠ " + wedgeBreadcrumb) @>)

/// The human line says the same thing in words: nothing ran, and how to make it run.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a human-mode confirm that reuses a stored verdict says it ran nothing and names --fresh`` () =
    withTempDir "human-confirm-reused" (fun root ->
        seedReusableGreen root |> ignore
        let stdout, stderr, exitCode = runConfirm root false
        let shown = stdout + stderr
        test <@ exitCode = 0 @>
        test <@ shown.Contains "reused" @>
        test <@ shown.Contains(seededRunId.ToString("N")) @>
        test <@ shown.Contains "confirm --fresh" @>)

/// The negative control: a verdict published DURING the invocation is that invocation's
/// own, and is not reported as reused — nor is anything that is not an applying verdict.
[<Fact(Timeout = 15000)>]
let ``a verdict published after the invocation began is not reused`` () =
    let v = redVerdict ()
    let before = v.ProducedAt.AddSeconds -1.0
    let after = v.ProducedAt.AddSeconds 1.0
    test <@ AgentEnvelope.reusedBy before (Verdict.Report.Applies v) = None @>
    test <@ AgentEnvelope.reusedBy after (Verdict.Report.Stale(v, "stale")) = None @>
    test <@ AgentEnvelope.reusedBy after (Verdict.Report.NoVerdict "none") = None @>
    test <@ AgentEnvelope.reusedBy after (Verdict.Report.InFlight(v, "running")) = None @>
    // Positive control: the same verdict, asked about by an invocation that began later.
    test <@ (AgentEnvelope.reusedBy after (Verdict.Report.Applies v)) |> Option.map _.RunId = Some v.RunId @>

/// An envelope with no reuse carries no `reused` field at all, so its absence means
/// "this invocation produced the verdict".
[<Fact(Timeout = 15000)>]
let ``an envelope without reuse has no reused field`` () =
    let e =
        parse (
            AgentEnvelope.render
                "confirm"
                0
                (AgentEnvelope.Shape.VerdictBacked(Some(facts "green" (Some(FullSuite(1, None))) [])))
                None
                None
        )

    test <@ not (has e "reused") @>

/// A reused verdict that names no run says so with `null`, never an invented id.
[<Fact(Timeout = 15000)>]
let ``a reused verdict that names no run reports a null runId`` () =
    let producedAt = DateTime(2026, 10, 30, 8, 0, 0, DateTimeKind.Utc)

    let reused =
        { facts "green" (Some(FullSuite(1, None))) [] with
            Reused =
                Some
                    { RunId = None
                      ProducedAt = producedAt } }

    let e =
        parse (AgentEnvelope.render "confirm" 0 (AgentEnvelope.Shape.VerdictBacked(Some reused)) None None)

    let r = prop e "reused"
    let kind = (prop r "runId").ValueKind
    test <@ kind = JsonValueKind.Null @>
    let expected = producedAt.ToString("o")
    test <@ str r "producedAt" = expected @>

// --- the paths that never reach a verb's own gate (AUTOMATION-410) ---

/// Run `action` with the console swapped, returning (stdout, stderr, exit code).
let internal withConsole (action: unit -> int) : string * string * int =
    let priorOut = Console.Out
    let priorErr = Console.Error
    use out = new StringWriter()
    use err = new StringWriter()
    Console.SetOut out
    Console.SetError err

    let exitCode =
        try
            action ()
        finally
            Console.SetOut priorOut
            Console.SetError priorErr

    out.ToString(), err.ToString(), exitCode

let private onlyLine (stdout: string) : JsonElement =
    let lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
    test <@ lines.Length = 1 @>
    parse lines.[0]

let private replyingIpc (reply: string -> string) : IpcOps =
    { fakeIpc () with
        RunCommand = fun _ cmd _ -> async { return reply cmd } }

let private forward (root: string) (agent: bool) (ipc: IpcOps) (renderErr: unit -> int) =
    withConsole (fun () ->
        forwardPluginCommandIn
            root
            (Path.Combine(root, "daemon.log"))
            ipc
            "pipe-agent-passthrough"
            { defaultGlobalOptions with
                AgentMode = Some agent }
            "warnings"
            ""
            renderErr)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a plugin command in agent mode prints only the envelope, with the command's own output`` () =
    withTempDir "agent-passthrough" (fun root ->
        let ipc =
            replyingIpc (fun cmd -> FsHotWatch.Ipc.commandOutputReply cmd "three warnings")

        let stdout, stderr, exitCode = forward root true ipc (fun () -> 7)
        test <@ exitCode = 0 @>
        test <@ stderr = "" @>
        let e = onlyLine stdout
        test <@ str e "fshw" = AgentEnvelope.Contract @>
        test <@ str e "command" = "warnings" @>
        test <@ str e "outcome" = "ok" @>
        test <@ strings e "lines" |> List.exists _.Contains("three warnings") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a plugin command without agent mode prints no envelope (positive control)`` () =
    withTempDir "human-passthrough" (fun root ->
        let ipc =
            replyingIpc (fun cmd -> FsHotWatch.Ipc.commandOutputReply cmd "three warnings")

        let stdout, stderr, exitCode = forward root false ipc (fun () -> 7)
        test <@ exitCode = 0 @>
        test <@ stderr.Contains "three warnings" @>
        test <@ not (stdout.Contains AgentEnvelope.Contract) @>
        test <@ not (stderr.Contains AgentEnvelope.Contract) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a command the daemon does not know, in agent mode, reports the parse error in the envelope`` () =
    withTempDir "agent-passthrough-unknown" (fun root ->
        let ipc = replyingIpc FsHotWatch.Ipc.unknownCommandReply

        let stdout, stderr, exitCode =
            forward root true ipc (fun () ->
                eprintfn "unknown command: warnings"
                1)

        test <@ exitCode = 1 @>
        test <@ stderr = "" @>
        let e = onlyLine stdout
        test <@ str e "outcome" = "fail" @>
        test <@ strings e "lines" |> List.exists _.Contains("unknown command: warnings") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unreachable daemon, in agent mode, is reported in the envelope`` () =
    withTempDir "agent-passthrough-down" (fun root ->
        let ipc =
            { fakeIpc () with
                RunCommand = fun _ _ _ -> async { return failwith "connection refused" } }

        let stdout, stderr, exitCode = forward root true ipc (fun () -> 7)
        test <@ exitCode = 1 @>
        test <@ stderr = "" @>
        let e = onlyLine stdout
        test <@ str e "outcome" = "fail" @>
        test <@ not (List.isEmpty (strings e "lines")) @>)

let private refuseConfig (mode: ProgressRenderer.RenderMode) (root: string) (command: Command) =
    withConsole (fun () -> reportConfigLoadError mode root command [] "agent: unknown value 'yes'")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a config error on a verdict verb, in agent mode, is the envelope's reason and exit 2`` () =
    withTempDir "agent-config-error" (fun root ->
        let stdout, stderr, exitCode =
            refuseConfig ProgressRenderer.Agent root Command.Verdict

        test <@ exitCode = 2 @>
        test <@ stderr = "" @>
        let e = onlyLine stdout
        test <@ str e "command" = "verdict" @>
        test <@ num e "exit" = 2 @>

        test
            <@
                strings e "reasons"
                |> List.exists _.Contains("config error: agent: unknown value 'yes'")
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a config error on an output verb, in agent mode, carries the error in its lines`` () =
    withTempDir "agent-config-error-output" (fun root ->
        let stdout, stderr, exitCode = refuseConfig ProgressRenderer.Agent root Command.Scan

        test <@ exitCode = 2 @>
        test <@ stderr = "" @>
        let e = onlyLine stdout
        test <@ str e "outcome" = "fail" @>
        test <@ strings e "lines" |> List.exists _.Contains("config error") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a config error without agent mode stays on stderr (positive control)`` () =
    withTempDir "human-config-error" (fun root ->
        let stdout, stderr, exitCode =
            refuseConfig ProgressRenderer.Compact root Command.Verdict

        test <@ exitCode = 2 @>
        test <@ stdout = "" @>
        test <@ stderr.Contains "fshw: config error: agent: unknown value 'yes'" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a config error on an ungated verb stays on stderr even in agent mode`` () =
    withTempDir "ungated-config-error" (fun root ->
        let stdout, stderr, exitCode =
            refuseConfig ProgressRenderer.Agent root Command.Start

        test <@ exitCode = 2 @>
        test <@ stdout = "" @>
        test <@ stderr.Contains "fshw: config error" @>)

// --- what `.fshw.json` logs while it loads, before any transcript exists (AUTOMATION-410) ---

let private holding (mode: ProgressRenderer.RenderMode) (command: Command) =
    let held = ResizeArray<string>()

    let stdout, stderr, _ =
        withConsole (fun () ->
            use _hold = holdConfigLogInto mode command held
            FsHotWatch.Logging.info "config" "Loaded .fshw.json"
            0)

    stdout, stderr, List.ofSeq held

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a gated verb in agent mode holds the config-load log off stderr`` () =
    let _, stderr, held = holding ProgressRenderer.Agent Command.Scan
    test <@ stderr = "" @>
    test <@ held |> List.exists _.Contains("Loaded .fshw.json") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the config-load log stays on stderr without agent mode (positive control)`` () =
    let _, stderr, held = holding ProgressRenderer.Compact Command.Scan
    test <@ stderr.Contains "Loaded .fshw.json" @>
    test <@ List.isEmpty held @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the config-load log stays on stderr for an ungated verb in agent mode`` () =
    let _, stderr, held = holding ProgressRenderer.Agent Command.Start
    test <@ stderr.Contains "Loaded .fshw.json" @>
    test <@ List.isEmpty held @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a config error in agent mode keeps the held log lines in the transcript`` () =
    withTempDir "agent-config-held" (fun root ->
        let _, stderr, exitCode =
            withConsole (fun () ->
                reportConfigLoadError
                    ProgressRenderer.Agent
                    root
                    Command.Verdict
                    [ "[config] NOT RUN tests/Slow" ]
                    "agent: unknown value 'yes'")

        test <@ exitCode = 2 @>
        test <@ stderr = "" @>
        let transcript = File.ReadAllText(AgentEnvelope.transcriptPath root)
        test <@ transcript.Contains "[config] NOT RUN tests/Slow" @>
        test <@ transcript.Contains "config error" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a transcript verb in agent mode writes the held log lines into its transcript`` () =
    withTempDir "agent-held-transcript" (fun root ->
        let _, stderr, _ =
            withConsole (fun () ->
                executeCommand
                    ""
                    (fun _ -> Unchecked.defaultof<_>)
                    (fakeIpc ())
                    root
                    "pipe-agent-held"
                    Command.Scan
                    { defaultGlobalOptions with
                        AgentMode = Some true
                        HeldConfigLog = [ "[config] Loaded .fshw.json" ] }
                    fakeConfig
                    5.0)

        test <@ stderr = "" @>
        let transcript = File.ReadAllText(AgentEnvelope.transcriptPath root)
        test <@ transcript.Contains "[config] Loaded .fshw.json" @>)

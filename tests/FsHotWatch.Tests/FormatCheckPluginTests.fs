module FsHotWatch.Tests.FormatCheckPluginTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.Plugin
open FsHotWatch.PluginHost
open FsHotWatch.ProcessHelper
open FsHotWatch.Fantomas.FantomasTool
open FsHotWatch.Fantomas.FormatCheckPlugin
open FsHotWatch.Tests.TestHelpers

// ---------------------------------------------------------------------------
// Fixtures
// ---------------------------------------------------------------------------
//
// Two kinds of test live here. The PINNED-REPO tests run the real `dotnet tool run
// fantomas` from a temp repository whose manifest is a copy of this repository's — so
// the tool resolves to the exact version the repo's own `dotnet tool restore` put in
// the NuGet cache, and what the plugin says is what CI's `dotnet fantomas --check`
// says. The FAKE-RUNNER tests substitute a recorder for the process, to pin the
// contract at the seam (which pin, which arguments, how each outcome is rendered)
// without a NuGet cache in the loop.

/// This checkout's root — the manifest the pinned-repo fixtures copy.
let private thisRepoRoot = FsHotWatch.TestRoots.RepositoryTree.root ()

/// The version this repository pins, read the same way the plugin reads it.
let private thisRepoPin =
    match readPin thisRepoRoot with
    | Ok p -> p
    | Error e -> failwith $"this repository must pin fantomas for the format tests to run: %A{e}"

/// A temp repository, made by `inTempDir`, holding this repository's tool manifest.
let private withManifest inTempDir (prefix: string) (body: string -> 'a) : 'a =
    inTempDir prefix (fun (dir: string) ->
        Directory.CreateDirectory(Path.Combine(dir, ".config")) |> ignore

        File.Copy(
            Path.Combine(thisRepoRoot, ".config", "dotnet-tools.json"),
            Path.Combine(dir, ".config", "dotnet-tools.json")
        )

        body dir)

/// A temp repository that pins the SAME fantomas this repository pins. Like every scratch
/// directory it inherits this repository's global.json from above (AUTOMATION-1621), so the
/// tool resolves under the SDK that restored it.
let private withPinnedRepo (prefix: string) (body: string -> 'a) : 'a = withManifest withTempDir prefix body

/// A temp repository whose manifest pins a version that exists nowhere — for the
/// fake-runner tests, where the pin is an input to be echoed, not a tool to run.
let private withFakePin (prefix: string) (version: string) (body: string -> 'a) : 'a =
    withTempDir prefix (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, ".config")) |> ignore

        File.WriteAllText(
            Path.Combine(dir, ".config", "dotnet-tools.json"),
            $"""{{ "version": 1, "isRoot": true, "tools": {{ "fantomas": {{ "version": "%s{version}", "commands": ["fantomas"] }} }} }}"""
        )

        body dir)

/// The evidence line the plugin must print for a repository at `dir`.
let private evidenceFor (_dir: string) (version: string) =
    let manifest = Path.Combine(".config", "dotnet-tools.json")
    $"dotnet fantomas %s{version} (pinned in %s{manifest})"

/// `dotnet tool run fantomas --check <file>` run DIRECTLY — the oracle the plugin
/// must agree with. Exit 0 = clean, 99 = needs formatting.
let private directCheck (repoRoot: string) (file: string) : int =
    match
        runProcess
            "dotnet"
            $"tool run fantomas --check \"%s{file}\""
            repoRoot
            []
            (ProcessBounds.silent (TimeSpan.FromSeconds 60.0))
    with
    | Succeeded _ -> 0
    | Failed(code, _) -> code
    | TimedOut _ -> failwith "direct fantomas check timed out"

/// Runner that records every invocation and answers with `outcome`.
let private recorder (outcome: ProcessOutcome) =
    let calls = ResizeArray<FantomasPin * string * string * TimeSpan>()

    let runner: Runner =
        fun pin args workDir timeout ->
            calls.Add((pin, args, workDir, timeout))
            outcome

    runner, (fun () -> List.ofSeq calls)

let private waitCompleted (host: PluginHost) (timeoutMs: int) =
    waitUntil
        (fun () ->
            match host.GetStatus("format-check") with
            | Some(PluginStatus.Completed _) -> true
            | _ -> false)
        timeoutMs

let private waitTerminal (host: PluginHost) (timeoutMs: int) =
    waitUntil
        (fun () ->
            match host.GetStatus("format-check") with
            | Some(Completed _)
            | Some(PluginStatus.Failed _) -> true
            | _ -> false)
        timeoutMs

let private summaryOf (host: PluginHost) : string =
    match host.GetStatus("format-check") with
    | Some(Completed(_, verdict)) -> verdict.Summary
    | other -> failwith $"expected format-check Completed, got %A{other}"

let private unformattedCount (host: PluginHost) : string =
    (host.RunCommand("unformatted", [||]) |> Async.RunSynchronously).Value

/// The shape from the local-vs-CI formatter mismatch report: a fully-applied call split
/// one argument per line although it fits in 120 columns. Pinned Fantomas joins it back onto one
/// line; anything that leaves it alone is not the pinned Fantomas.
let private reflowFixture =
    String.concat
        "\n"
        [ "module Fixture"
          ""
          "let runOnceAndVerdictWith a b c d e f g h = a + b + c + d + e + f + g + h"
          ""
          "let run (runOnce: int) (render: int) (mode: int) (warn: int) (create: int) (root: int) (config: int) ="
          "    runOnceAndVerdictWith"
          "        runOnce"
          "        render"
          "        mode"
          "        warn"
          "        create"
          "        root"
          "        config"
          "        0"
          "" ]

// ---------------------------------------------------------------------------
// Basics
// ---------------------------------------------------------------------------

/// The real-tool tests' caps are derived from the product's bound on one fantomas run. A
/// bound raised in the product without them would put the caps back below it, where box
/// load cancels a test before the product can say the run timed out.
[<Fact(Timeout = 5000)>]
let ``the real-tool hang caps sit above the product's bound on a fantomas run`` () =
    test <@ FantomasRunBudgetMs = FormatTimeoutDefaultSec * 1000 @>
    test <@ FantomasRunWaitMs > FantomasRunBudgetMs @>
    test <@ RealFantomasTestCapMs >= 5 * FantomasRunBudgetMs + 60_000 @>

[<Fact(Timeout = 15000)>]
let ``plugin has correct name`` () =
    let handler = createFormatCheck "/tmp" None
    test <@ handler.Name = FsHotWatch.PluginFramework.PluginName.create "format-check" @>

[<Fact(Timeout = 15000)>]
let ``unformatted command returns zero count when no files processed`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    host.RegisterHandler(createFormatCheck "/tmp" None)
    test <@ (unformattedCount host).Contains("\"count\": 0") @>

[<Fact(Timeout = 15000)>]
let ``unformatted declares its reply schema`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    host.RegisterHandler(createFormatCheck "/tmp" None)

    let reply = host.RunCommandReply("unformatted", [||]) |> Async.RunSynchronously
    let declared = reply |> Option.map fst

    test <@ declared = Some(ReplySchema.Typed FsHotWatch.Fantomas.FormatReplies.UnformattedSchema) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format check handles non-source change events without crashing`` () =
    // No manifest under /tmp — and none is needed: an event with nothing to check
    // completes as `no files to check` without consulting a formatter.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    host.RegisterHandler(createFormatCheck "/tmp" None)

    host.EmitFileChanged(ProjectChanged [ "/tmp/Test.fsproj" ])
    host.EmitFileChanged(SolutionChanged)

    waitUntil
        (fun () ->
            (not (host.AnyPluginBusy()))
            && (match host.GetStatus("format-check") with
                | Some(PluginStatus.Completed _) -> true
                | _ -> false))
        17000

    test <@ summaryOf host = "no files to check" @>

[<Fact(Timeout = 15000)>]
let ``format-check folds an event other than FileChanged to the same state, silently`` () =
    // The host only dispatches what the handler subscribes to (FileChanged), so this arm
    // is reached by a direct fold: a bare context that records everything it is told.
    let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))
    let handler = createFormatCheckWith runner "/tmp" None
    let told = ResizeArray<string>()

    let ctx: FsHotWatch.PluginFramework.PluginCtx<unit> =
        { ReportStatus = fun s -> told.Add $"status %A{s}"
          ReportErrors = fun file _ -> told.Add $"errors %s{file}"
          ClearErrors = fun file -> told.Add $"clear %s{file}"
          ClearAllErrors = fun () -> told.Add "clear all"
          EmitBuildCompleted = fun _ -> told.Add "emit build"
          EmitTestRunStarted = fun _ -> told.Add "emit test started"
          EmitTestProgress = fun _ -> told.Add "emit test progress"
          EmitTestRunCompleted = fun _ -> told.Add "emit test completed"
          EmitCommandCompleted = fun _ -> told.Add "emit command"
          Checker = Unchecked.defaultof<_>
          RepoRoot = "/tmp"
          Post = fun _ -> told.Add "post"
          EnqueueExclusiveIntent = fun _ _ _ -> Threading.Tasks.Task.FromResult(())
          StartSubtask = fun key _ -> told.Add $"start %s{key}"
          UpdateSubtask = fun key _ -> told.Add $"update %s{key}"
          EndSubtask = fun key -> told.Add $"end %s{key}"
          ReportProgress = ignore
          AwaitAdmission = FsHotWatch.PluginFramework.Admission.unobserved
          Log = fun line -> told.Add $"log %s{line}"
          CompleteWithTimeout = fun _ -> told.Add "timeout"
          WithholdFromCache = ignore
          RunExclusive = fun _ _ -> FsHotWatch.PluginFramework.Claimed
          Processes = None
          RunExclusiveShared = fun _ _ _ _ _ -> FsHotWatch.PluginFramework.SharedClaimed
          SlotHolder = fun _ -> FsHotWatch.PluginFramework.SlotHolder.Free
          DeclareBoundedWork = FsHotWatch.PluginFramework.BoundedWork.undeclared
          FcsSuppressedCodes = Set.empty
          ProjectGraph = FsHotWatch.PluginFramework.ProjectGraphAccessor.none }

    let prior = { Unformatted = Set.ofList [ "/tmp/Prior.fs" ] }

    let after =
        Async.RunSynchronously(handler.Update ctx prior (BuildCompleted BuildSucceeded), timeout = 5000)

    test <@ after = prior @>
    test <@ List.isEmpty (List.ofSeq told) @>
    test <@ List.isEmpty (calls ()) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format check handles non-existent source file gracefully`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    host.RegisterHandler(createFormatCheck "/tmp" None)

    host.EmitFileChanged(SourceChanged [ "/tmp/nonexistent/Fake.fs" ])
    waitCompleted host 5000

    test <@ summaryOf host = "no files to check" @>
    test <@ (unformattedCount host).Contains("\"count\": 0") @>

// ---------------------------------------------------------------------------
// the plugin runs the PINNED Fantomas, says so, or refuses
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check hands the manifest's version to the runner and names it in the summary`` () =
    withFakePin "fmt-agree" "9.9.9-agreement" (fun dir ->
        let file = Path.Combine(dir, "A.fs")
        File.WriteAllText(file, "module A\n\nlet x = 1\n")
        let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheckWith runner dir (Some 9))
        host.EmitFileChanged(SourceChanged [ file ])
        waitCompleted host 10000

        // What was run: the pin the manifest names, `--check`, this file, from the
        // repo root, under the configured budget.
        test <@ calls () |> List.map (fun (p, _, _, _) -> p.Version) = [ "9.9.9-agreement" ] @>
        test <@ calls () |> List.map (fun (_, args, _, _) -> args) = [ $"--check \"%s{file}\"" ] @>
        test <@ calls () |> List.map (fun (_, _, wd, _) -> wd) = [ dir ] @>
        test <@ calls () |> List.map (fun (_, _, _, t) -> t) = [ TimeSpan.FromSeconds 9.0 ] @>

        // And the evidence says so.
        let evidence = evidenceFor dir "9.9.9-agreement"
        test <@ summaryOf host = $"format OK (1 checked) — %s{evidence}" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check refuses with a typed reason when the repository pins no fantomas`` () =
    withTempDir "fmt-nopin" (fun dir ->
        let file = Path.Combine(dir, "A.fs")
        File.WriteAllText(file, "module A\nlet   x=1\n")
        let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheckWith runner dir None)
        host.EmitFileChanged(SourceChanged [ file ])
        waitTerminal host 10000

        // Nothing ran, and the status says why — naming the file to fix.
        test <@ List.isEmpty (calls ()) @>

        match host.GetStatus("format-check") with
        | Some(PluginStatus.Failed(reason, _, verdict)) ->
            test <@ reason.Contains(Path.Combine(dir, ".config", "dotnet-tools.json")) @>
            test <@ reason.Contains "dotnet tool install fantomas" @>
            test <@ verdict.Summary.StartsWith "format check refused:" @>
        | other -> failwith $"expected a refusal, got %A{other}"

        // A refusal is not a verdict about the file: no ledger entry either way.
        test <@ host.GetErrors() |> Map.tryFind file = None @>
        test <@ (unformattedCount host).Contains("\"count\": 0") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check fails, naming dotnet tool restore, when the pinned version is not restored`` () =
    withFakePin "fmt-unrestored" "1.2.3-nowhere" (fun dir ->
        let file = Path.Combine(dir, "A.fs")
        File.WriteAllText(file, "module A\n\nlet x = 1\n")

        let runner, _ =
            recorder (
                Failed(
                    1,
                    ProcessOutput.Drained "Run \"dotnet tool restore\" to make the \"fantomas\" command available."
                )
            )

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheckWith runner dir None)
        host.EmitFileChanged(SourceChanged [ file ])
        waitTerminal host 10000

        match host.GetStatus("format-check") with
        | Some(PluginStatus.Failed(reason, _, _)) ->
            test <@ reason.Contains "1.2.3-nowhere" @>
            test <@ reason.Contains "dotnet tool restore" @>
        | other -> failwith $"expected a failure, got %A{other}")

/// The first change of `file` is checked with `ignoreFile` holding `before`, the second with it
/// holding `after`: how many times the tool ran, and the second check's summary.
let private checkedAcrossIgnoreEdit (ignoreFile: string) (file: string) (before: string) (after: string) =
    withFakePin "fmt-ignore-key" "7.0.5" (fun dir ->
        let source = Path.Combine(dir, file)
        Directory.CreateDirectory(Path.GetDirectoryName source) |> ignore
        File.WriteAllText(source, "module A\n")
        let ignorePath = Path.Combine(dir, ignoreFile)
        File.WriteAllText(ignorePath, before)
        let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))

        let host =
            PluginHost(
                Unchecked.defaultof<_>,
                dir,
                taskCache = (FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache)
            )

        host.RegisterHandler(createFormatCheckWith runner dir None)

        let check () =
            let verdict =
                beginAwaitStatusWith host "format-check" false (function
                    | PluginStatus.Completed _
                    | PluginStatus.Failed _ -> true
                    | _ -> false)

            host.EmitFileChanged(SourceChanged [ source ])
            test <@ verdict.Wait HangWaitMs @>

        check ()
        File.WriteAllText(ignorePath, after)
        // The filter is reloaded when the file's time moves, whatever the clock's granularity.
        File.SetLastWriteTimeUtc(ignorePath, DateTime.UtcNow.AddMinutes 1.0)
        check ()
        List.length (calls ()), summaryOf host)

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(".fantomasignore", "A.fs")>]
[<InlineData(".gitignore", "A.fs")>]
[<InlineData("src/.gitignore", "src/A.fs")>]
let ``a file an ignore file no longer names is checked, not replayed as nothing to check``
    (ignoreFile: string)
    (file: string)
    =
    let before, after = "A.fs\n", "B.fs\n"
    let runs, summary = checkedAcrossIgnoreEdit ignoreFile file before after
    test <@ runs = 1 @>
    test <@ not (summary.Contains "(cached)") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unchanged ignore file still replays the format check`` () =
    // The control: the same two changes with nothing edited between them run the tool once.
    let runs, summary =
        checkedAcrossIgnoreEdit ".fantomasignore" "A.fs" "B.fs\n" "B.fs\n"

    test <@ runs = 1 @>
    test <@ summary.Contains "(cached)" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check records TimedOut when the tool is killed at its budget`` () =
    withFakePin "fmt-to" "7.0.5" (fun dir ->
        let file = Path.Combine(dir, "Slow.fs")
        File.WriteAllText(file, "module Slow\n")

        let runner, _ =
            recorder (
                TimedOut(
                    TimeSpan.FromSeconds 1.0,
                    ProcessOutput.DrainTimedOut("", TimeSpan.FromSeconds 2.0),
                    KillOutcome.Killed
                )
            )

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheckWith runner dir (Some 1))
        host.EmitFileChanged(SourceChanged [ file ])
        waitForTerminalStatus host "format-check" 5000

        match host.GetActivitySnapshot("format-check").LastRun with
        | Some r ->
            match r.Outcome with
            | RunOutcome.TimedOut _ -> ()
            | other -> Assert.Fail($"Expected TimedOut, got {other}")
        | None -> Assert.Fail "Expected LastRun record")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FormatPreprocessor hands the manifest's version to the runner and reports it as evidence`` () =
    withFakePin "pre-agree" "9.9.9-agreement" (fun dir ->
        let file = Path.Combine(dir, "A.fs")
        File.WriteAllText(file, "module A\n\nlet x = 1\n")
        let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))

        let preprocessor =
            FormatPreprocessor(timeoutSec = 9, runner = runner) :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Ok result ->
            test <@ List.isEmpty result.Modified @>
            test <@ result.Considered = 1 @>
            test <@ result.Evidence = evidenceFor dir "9.9.9-agreement" @>
        | Error e -> failwith $"expected a run, got %s{e}"

        test
            <@
                calls () |> List.map (fun (p, args, wd, t) -> p.Version, args, wd, t) = [ "9.9.9-agreement",
                                                                                          $"\"%s{file}\"",
                                                                                          dir,
                                                                                          TimeSpan.FromSeconds 9.0 ]
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FormatPreprocessor refuses, naming dotnet tool restore, when the pinned version is not restored`` () =
    withFakePin "pre-unrestored" "1.2.3-nowhere" (fun dir ->
        let file = Path.Combine(dir, "A.fs")
        File.WriteAllText(file, "module A\n\nlet x = 1\n")

        let runner, _ =
            recorder (
                Failed(
                    1,
                    ProcessOutput.Drained "Run \"dotnet tool restore\" to make the \"fantomas\" command available."
                )
            )

        let preprocessor = FormatPreprocessor(runner = runner) :> IFsHotWatchPreprocessor
        test <@ preprocessor.Name = "format" @>

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Error reason ->
            test <@ reason.Contains "1.2.3-nowhere" @>
            test <@ reason.Contains "dotnet tool restore" @>
        | Ok r -> failwith $"expected a refusal, got %A{r}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FormatPreprocessor refuses when the repository pins no fantomas`` () =
    withTempDir "pre-nopin" (fun dir ->
        let file = Path.Combine(dir, "A.fs")
        let original = "module A\nlet   x=1\n"
        File.WriteAllText(file, original)
        let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))

        let preprocessor = FormatPreprocessor(runner = runner) :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Error reason ->
            test <@ reason.Contains "dotnet-tools.json" @>
            test <@ reason.Contains "fantomas" @>
        | Ok r -> failwith $"expected a refusal, got %A{r}"

        test <@ List.isEmpty (calls ()) @>
        test <@ File.ReadAllText file = original @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FormatPreprocessor leaves a file alone when the tool exceeds its timeout`` () =
    // A timed-out format must never write a half-formatted document — and must not
    // stop the batch: the daemon's change-batch worker runs inside this call.
    withFakePin "pre-to" "7.0.5" (fun dir ->
        let file = Path.Combine(dir, "Bad.fs")
        let original = "module Bad\nlet   x=1\nlet   y   =   2\n"
        File.WriteAllText(file, original)

        let runner, _ =
            recorder (
                TimedOut(
                    TimeSpan.FromSeconds 1.0,
                    ProcessOutput.DrainTimedOut("", TimeSpan.FromSeconds 2.0),
                    KillOutcome.Killed
                )
            )

        let preprocessor =
            FormatPreprocessor(timeoutSec = 1, runner = runner) :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Ok result ->
            test <@ List.isEmpty result.Modified @>
            test <@ result.Considered = 1 @>
        | Error e -> failwith $"a timeout is not a refusal: %s{e}"

        test <@ File.ReadAllText(file) = original @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FormatPreprocessor skips non-fs files without consulting the tool`` () =
    withFakePin "pre-nonfs" "7.0.5" (fun dir ->
        let file = Path.Combine(dir, "readme.txt")
        File.WriteAllText(file, "hello world")
        let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))

        let preprocessor = FormatPreprocessor(runner = runner) :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Ok result ->
            test <@ List.isEmpty result.Modified @>
            test <@ result.Considered = 0 @>
        | Error e -> failwith e

        test <@ List.isEmpty (calls ()) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FormatPreprocessor handles a non-existent file as nothing to consider`` () =
    withFakePin "pre-missing" "7.0.5" (fun dir ->
        let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))
        let preprocessor = FormatPreprocessor(runner = runner) :> IFsHotWatchPreprocessor

        match
            preprocessor.Process
                (FsHotWatch.RepoFiles.parseAll dir [ Path.Combine(dir, "nonexistent-file-xyz.fs") ])
                dir
        with
        | Ok result -> test <@ result.Considered = 0 @>
        | Error e -> failwith e

        test <@ List.isEmpty (calls ()) @>)

[<Fact(Timeout = 15000)>]
let ``FormatPreprocessor dispose is callable`` () =
    let preprocessor = FormatPreprocessor() :> IFsHotWatchPreprocessor
    preprocessor.Dispose()

// ---------------------------------------------------------------------------
// the regression fixture: the plugin AGREES with the pinned tool
// ---------------------------------------------------------------------------

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``format-check and the preprocessor agree with a direct pinned fantomas --check on a shape it reflows`` () =
    withPinnedRepo "fmt-oracle" (fun dir ->
        let file = Path.Combine(dir, "Fixture.fs")
        File.WriteAllText(file, reflowFixture)

        // The oracle: the pinned tool, run the way CI runs it, rejects the shape.
        test <@ directCheck dir file = NeedsFormattingExitCode @>

        // The plugin says the same, and says which tool it asked.
        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheck dir None)
        // A run reports its terminal status before the state it built is committed, and
        // `unformatted` reads committed state: each read below waits for the commit.
        let beforeFirst = committedBy host "format-check"
        host.EmitFileChanged(SourceChanged [ file ])
        waitCompleted host FantomasRunWaitMs
        test <@ waitForCommitted host "format-check" beforeFirst 1L FantomasRunWaitMs @>

        test <@ summaryOf host = $"1 of 1 files need formatting — %s{evidenceFor dir thisRepoPin.Version}" @>
        test <@ (unformattedCount host).Contains("\"count\": 1") @>

        // The preprocessor rewrites it with the same tool …
        let preprocessor = FormatPreprocessor() :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Ok result ->
            test <@ result.Modified = [ file ] @>
            test <@ result.Evidence = evidenceFor dir thisRepoPin.Version @>
        | Error e -> failwith e

        // … after which the oracle is clean, and so is the plugin. The reflow the
        // report describes (one argument per line → one line) is what happened.
        test <@ directCheck dir file = 0 @>

        test
            <@ File.ReadAllText(file).Contains "runOnceAndVerdictWith runOnce render mode warn create root config 0" @>

        let beforeSecond = committedBy host "format-check"
        let second = beginAwaitNextTerminal host "format-check"
        host.EmitFileChanged(SourceChanged [ file ])
        test <@ second.Wait(FantomasRunWaitMs) @>
        test <@ waitForCommitted host "format-check" beforeSecond 1L FantomasRunWaitMs @>
        test <@ summaryOf host = $"format OK (1 checked) — %s{evidenceFor dir thisRepoPin.Version}" @>
        test <@ (unformattedCount host).Contains("\"count\": 0") @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``the pinned tool the plugin runs reports the version the manifest pins`` () =
    // `dotnet tool run` resolves the version from the manifest by construction; this
    // pins that construction against the binary's own answer, so a future resolver
    // change (a global fallback, a roll-forward) would surface here.
    withPinnedRepo "fmt-version" (fun dir ->
        match
            runProcess "dotnet" "tool run fantomas --version" dir [] (ProcessBounds.silent (TimeSpan.FromSeconds 60.0))
        with
        | Succeeded output -> test <@ (ProcessOutput.text output).Contains $"v%s{thisRepoPin.Version}" @>
        | other -> failwith $"fantomas --version failed: %A{other}")

// ---------------------------------------------------------------------------
// Behaviour over the real pinned tool
// ---------------------------------------------------------------------------

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``FormatPreprocessor formats unformatted file`` () =
    withPinnedRepo "fmt" (fun dir ->
        let file = Path.Combine(dir, "Bad.fs")
        File.WriteAllText(file, "module Bad\nlet   x=1\nlet   y   =   2\n")

        let preprocessor = FormatPreprocessor() :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Ok result -> test <@ result.Modified = [ file ] @>
        | Error e -> failwith e

        test <@ File.ReadAllText(file) = "module Bad\n\nlet x = 1\nlet y = 2\n" @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``FormatPreprocessor skips already formatted file`` () =
    withPinnedRepo "fmt" (fun dir ->
        let file = Path.Combine(dir, "Good.fs")
        File.WriteAllText(file, "module Good\n\nlet x = 1\nlet y = 2\n")

        let preprocessor = FormatPreprocessor() :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Ok result ->
            test <@ List.isEmpty result.Modified @>
            test <@ result.Considered = 1 @>
        | Error e -> failwith e)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``FormatPreprocessor reports a file the tool cannot parse and leaves it alone`` () =
    withPinnedRepo "fmt-err" (fun dir ->
        let file = Path.Combine(dir, "Bad.fs")
        let original = "module \x00\x00\x00"
        File.WriteAllText(file, original)

        let preprocessor = FormatPreprocessor() :> IFsHotWatchPreprocessor

        match preprocessor.Process (FsHotWatch.RepoFiles.parseAll dir [ file ]) dir with
        | Ok result ->
            test <@ List.isEmpty result.Modified @>
            test <@ result.Failures |> List.map fst = [ file ] @>
        | Error e -> failwith $"a parse error is a per-file finding, not a refusal: %s{e}"

        test <@ File.ReadAllText(file) = original @>)

// A new file the pinned Fantomas cannot parse must fail the format stage of the very
// gate that adds it. It used to be logged and dropped: a whole-tree pass reported
// `format: rewrote 0 of 2500 file(s)` (green) over a file the tool had refused, and
// only a later single-file pass, whose output echoes a bare file name the reader could
// not attribute, happened to go red. These run the REAL pinned tool through the host's
// preprocessor pass, the path `check`'s forced scan takes.

/// `let f (land: int) = …`: FCS only warns (FS0062, ML compatibility), but the pinned
/// Fantomas rejects the file outright: "Could not parse file."
let private unparseable = "module Bad\n\nlet f (land: int) = land + 1\n"

let private wellFormatted = "module Good\n\nlet x = 1\nlet y = 2\n"

let private preprocessorHost (dir: string) =
    let host = PluginHost.create (Unchecked.defaultof<_>) dir
    host.RegisterPreprocessor(FormatPreprocessor())
    host

let private formatFailedWith (host: PluginHost) (fragment: string) =
    match host.GetStatus "format" with
    | Some(PluginStatus.Failed(reason, _, _)) -> reason.Contains fragment
    | _ -> false

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``a new file the pinned tool cannot parse fails the format pass that is handed it, among others`` () =
    withPinnedRepo "fmt-new-bad" (fun dir ->
        let good = Path.Combine(dir, "Good.fs")
        let bad = Path.Combine(dir, "Bad.fs")
        File.WriteAllText(good, wellFormatted)
        File.WriteAllText(bad, unparseable)
        let host = preprocessorHost dir

        let run = host.RunPreprocessors [ good; bad ]

        test <@ File.ReadAllText bad = unparseable @>
        test <@ formatFailedWith host "Bad.fs: Could not parse file" @>
        test <@ run.Failures |> List.map fst = [ bad ] @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``a new file the pinned tool cannot parse, handed over alone, is a finding about that file`` () =
    // Alone, the tool echoes only `Bad.fs`. The failure must still name the file.
    withPinnedRepo "fmt-new-bad-alone" (fun dir ->
        let bad = Path.Combine(dir, "sub", "Bad.fs")
        Directory.CreateDirectory(Path.GetDirectoryName bad) |> ignore
        File.WriteAllText(bad, unparseable)
        let host = preprocessorHost dir

        let run = host.RunPreprocessors [ bad ]

        test <@ List.isEmpty run.Refused @>
        test <@ run.Failures |> List.map fst = [ bad ] @>
        test <@ formatFailedWith host "sub/Bad.fs: Could not parse file" @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``an unparseable file keeps the format pass failed while it is unchanged, and clears once fixed`` () =
    // A later pass that is not handed the broken file (a change batch elsewhere) must
    // not report the stage green over it: the failure is re-earned from the file's
    // current bytes on every pass, never forgotten and never replayed.
    withPinnedRepo "fmt-bad-persists" (fun dir ->
        let good = Path.Combine(dir, "Good.fs")
        let bad = Path.Combine(dir, "Bad.fs")
        File.WriteAllText(good, wellFormatted)
        File.WriteAllText(bad, unparseable)
        let host = preprocessorHost dir

        host.RunPreprocessors [ good; bad ] |> ignore
        let failedFirst = formatFailedWith host "Bad.fs"
        host.RunPreprocessors [ good ] |> ignore
        let failedLater = formatFailedWith host "Bad.fs"

        File.WriteAllText(bad, "module Bad\n\nlet f (value: int) = value + 1\n")
        let fixedRun = host.RunPreprocessors [ bad ]

        test <@ failedFirst @>
        test <@ failedLater @>
        test <@ List.isEmpty fixedRun.Failures @>

        test
            <@
                match host.GetStatus "format" with
                | Some(PluginStatus.Completed _) -> true
                | _ -> false
            @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``positive control: a new well-formatted file passes the format pass`` () =
    withPinnedRepo "fmt-new-good" (fun dir ->
        let good = Path.Combine(dir, "Good.fs")
        File.WriteAllText(good, wellFormatted)
        let host = preprocessorHost dir

        let run = host.RunPreprocessors [ good ]

        test <@ List.isEmpty run.Failures @>
        test <@ List.isEmpty run.Refused @>

        test
            <@
                match host.GetStatus "format" with
                | Some(PluginStatus.Completed(_, verdict)) ->
                    verdict.Summary.StartsWith "format: rewrote 0 of 1 file(s)"
                | _ -> false
            @>)

/// A checkout with no `global.json` runs fantomas under whatever SDK `dotnet` resolves
/// there; restored in place, under that same SDK, the format pass works end to end
/// (AUTOMATION-1621). The plugin never restores, so it cannot split the restore and the
/// run across two SDKs: only a fixture that restores elsewhere can.
[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``a checkout with no global.json, restored in place, passes the format pass`` () =
    withManifest withTempDirOutsideRepositorySdk "fmt-no-globaljson" (fun dir ->
        test <@ not (File.Exists(Path.Combine(dir, "global.json"))) @>

        match runProcess "dotnet" "tool restore" dir [] (ProcessBounds.silent (TimeSpan.FromMinutes 5.0)) with
        | Succeeded _ -> ()
        | other -> failwith $"`dotnet tool restore` in the checkout failed: %A{other}"

        let good = Path.Combine(dir, "Good.fs")
        File.WriteAllText(good, wellFormatted)
        let host = preprocessorHost dir

        let run = host.RunPreprocessors [ good ]

        test <@ List.isEmpty run.Failures @>
        test <@ List.isEmpty run.Refused @>

        test
            <@
                match host.GetStatus "format" with
                | Some(PluginStatus.Completed(_, verdict)) ->
                    verdict.Summary.StartsWith "format: rewrote 0 of 1 file(s)"
                | _ -> false
            @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``format check reports a file the tool cannot parse as a ledger error`` () =
    withPinnedRepo "fmtchk-err" (fun dir ->
        let file = Path.Combine(dir, "Bad.fs")
        File.WriteAllText(file, "module \x00\x00\x00")

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheck dir None)
        host.EmitFileChanged(SourceChanged [ file ])
        waitTerminal host FantomasRunWaitMs

        test <@ (summaryOf host).StartsWith "1 of 1 files could not be formatted" @>

        let entries =
            host.GetErrors()
            |> Map.tryFind file
            |> Option.defaultValue []
            |> List.filter (fun (plugin, _) -> plugin = "format-check")

        test
            <@
                entries
                |> List.exists (fun (_, e) ->
                    e.Severity = FsHotWatch.ErrorLedger.Error
                    && e.Message.Contains "could not format")
            @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``format check detects formatting change even with same commit ID`` () =
    withPinnedRepo "fmtchk-cache" (fun dir ->
        let file = Path.Combine(dir, "Test.fs")

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheck dir None)

        // First: file is unformatted. Each read waits for the run's commit, not only
        // its terminal status (see the pinned-oracle test).
        let beforeFirst = committedBy host "format-check"
        File.WriteAllText(file, "module Test\nlet   x = 1\n")
        host.EmitFileChanged(SourceChanged [ file ])
        waitCompleted host FantomasRunWaitMs
        test <@ waitForCommitted host "format-check" beforeFirst 1L FantomasRunWaitMs @>
        test <@ (unformattedCount host).Contains("\"count\": 1") @>

        // Second: file is now formatted, but commit ID hasn't changed
        let beforeSecond = committedBy host "format-check"
        let second = beginAwaitNextTerminal host "format-check"
        File.WriteAllText(file, "module Test\n\nlet x = 1\n")
        host.EmitFileChanged(SourceChanged [ file ])
        test <@ second.Wait(FantomasRunWaitMs) @>
        test <@ waitForCommitted host "format-check" beforeSecond 1L FantomasRunWaitMs @>
        test <@ (unformattedCount host).Contains("\"count\": 0") @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``format check reports unformatted files to error ledger`` () =
    withPinnedRepo "fmtchk-ledger" (fun dir ->
        let file = Path.Combine(dir, "Bad.fs")
        File.WriteAllText(file, "module Bad\nlet   x=1\nlet   y   =   2\n")

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheck dir None)
        host.EmitFileChanged(SourceChanged [ file ])
        waitCompleted host FantomasRunWaitMs

        let formatErrors =
            host.GetErrors()
            |> Map.tryFind file
            |> Option.defaultValue []
            |> List.filter (fun (plugin, _) -> plugin = "format-check")

        test <@ not formatErrors.IsEmpty @>
        // The ledger entry names the formatter whose opinion it is.
        test
            <@
                formatErrors
                |> List.forall (fun (_, e) -> e.Message.Contains $"dotnet fantomas %s{thisRepoPin.Version}")
            @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``format check clears errors when file becomes formatted`` () =
    withPinnedRepo "fmtchk-clear" (fun dir ->
        let file = Path.Combine(dir, "Fix.fs")
        File.WriteAllText(file, "module Fix\nlet   x=1\n")

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheck dir None)

        let firstTerminal = beginAwaitTerminal host "format-check"
        host.EmitFileChanged(SourceChanged [ file ])
        test <@ firstTerminal.Wait(FantomasRunWaitMs) @>
        test <@ not (host.GetErrors()).IsEmpty @>

        // Subscribe before emitting: this small clean-file run can otherwise pass
        // through Running to Completed between two status polls.
        let secondTerminal = beginAwaitNextTerminal host "format-check"
        File.WriteAllText(file, "module Fix\n\nlet x = 1\n")
        host.EmitFileChanged(SourceChanged [ file ])
        test <@ secondTerminal.Wait(FantomasRunWaitMs) @>

        let fileErrors = host.GetErrors() |> Map.tryFind file

        test
            <@
                fileErrors.IsNone
                || fileErrors.Value
                   |> List.filter (fun (p, _) -> p = "format-check")
                   |> List.isEmpty
            @>)

// ---------------------------------------------------------------------------
// Cache key — content, pin and config
// ---------------------------------------------------------------------------

let private cacheKeyOf (dir: string) =
    let handler = createFormatCheck dir None

    handler.CacheKey
    |> Option.defaultWith (fun () -> failwith "expected CacheKey")
    |> fun key -> key handler.Init

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check cacheKey returns None when any input file is unreadable (F2)`` () =
    // F2 — the cacheKey lambda used to substitute "" for an unreadable file, which
    // collided with a real empty file and across distinct read-failure causes,
    // producing stale "format OK" hits on transient locks. None bypasses the cache.
    withFakePin "f2-missing" "7.0.5" (fun dir ->
        let nonExistentFile = Path.Combine(dir, "missing.fs")
        test <@ cacheKeyOf dir (FileChanged(SourceChanged [ nonExistentFile ])) = None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check cacheKey returns None when one of multiple files is unreadable (F2 short-circuit)`` () =
    withFakePin "f2-mixed" "7.0.5" (fun dir ->
        let goodFile = Path.Combine(dir, "Good.fs")
        File.WriteAllText(goodFile, "module Good\n")
        let missingFile = Path.Combine(dir, "missing.fs")
        // "AAA-missing" sorts BEFORE "ZZZ-good", so Option.bind sees None first and
        // skips the still-readable successor.
        let sortedFirstMissing = Path.Combine(dir, "AAA-still-missing.fs")
        let sortedSecondGood = Path.Combine(dir, "ZZZ-good.fs")
        File.WriteAllText(sortedSecondGood, "module ZZZ\n")

        test <@ cacheKeyOf dir (FileChanged(SourceChanged [ goodFile; missingFile ])) = None @>
        test <@ cacheKeyOf dir (FileChanged(SourceChanged [ sortedFirstMissing; sortedSecondGood ])) = None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check cacheKey returns Some for readable files under a pinned repository`` () =
    withFakePin "f2-ok" "7.0.5" (fun dir ->
        let file = Path.Combine(dir, "F2Ok.fs")
        File.WriteAllText(file, "module F2Ok\n")
        test <@ (cacheKeyOf dir (FileChanged(SourceChanged [ file ]))).IsSome @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check cacheKey is None when the repository pins no fantomas`` () =
    // A refusal is re-earned on every event; it must never be replayed as a verdict.
    withTempDir "key-nopin" (fun dir ->
        let file = Path.Combine(dir, "A.fs")
        File.WriteAllText(file, "module A\n")
        test <@ cacheKeyOf dir (FileChanged(SourceChanged [ file ])) = None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format-check cacheKey changes with the pinned version and with the editorconfig`` () =
    // Same bytes, different formatter or different settings = a different answer, so
    // a replayed `format OK` across either edit would be the local-vs-CI formatter
    // mismatch in cached form.
    withFakePin "key-inputs" "7.0.5" (fun dir ->
        let file = Path.Combine(dir, "A.fs")
        File.WriteAllText(file, "module A\n")
        let event = FileChanged(SourceChanged [ file ])
        let baseline = cacheKeyOf dir event

        File.WriteAllText(
            Path.Combine(dir, ".config", "dotnet-tools.json"),
            """{ "version": 1, "tools": { "fantomas": { "version": "7.0.6", "commands": ["fantomas"] } } }"""
        )

        let bumped = cacheKeyOf dir event
        test <@ bumped.IsSome && bumped <> baseline @>

        File.WriteAllText(Path.Combine(dir, ".editorconfig"), "[*.fs]\nmax_line_length = 80\n")
        let reconfigured = cacheKeyOf dir event
        test <@ reconfigured.IsSome && reconfigured <> bumped @>)

// ---------------------------------------------------------------------------
// a cached format-check verdict may only assert what its key covers.
// ---------------------------------------------------------------------------
//
// Format-check subscribes to `FileChanged`, which the framework keys as a
// WHOLE-RUN entry (`File = None`), so its stored verdict replays VERBATIM — the
// derive-from-ledger path only ever reached per-file entries.
// A verbatim replay is only honest if the summary is a function of the key, and
// the key is a content merkle of THIS event's files. So the invariant pinned
// here is the one the build cache's artifact-freshness fix stated: a cache hit must be
// indistinguishable from having run.
//
// Both tests below compare a REPLAYED summary against the summary a cold-cache
// run over the same inputs produces. The pair is deliberate: the first proves a
// stale claim cannot survive the replay, the second proves the same comparison
// still SEES a genuine finding — an equality that a summary frozen to one
// constant would also satisfy is not a detector.

/// Run one format-check session over `batches`, one `SourceChanged` per batch,
/// waiting for each to land before the next is emitted (the summary observed
/// otherwise belongs to whichever batch finished last). Returns the host so the
/// caller can read the terminal summary and the ledger it must agree with.
let private runFormatCheckBatches
    (tmpDir: string)
    (taskCache: FsHotWatch.TaskCache.ITaskCache option)
    (batches: string list list)
    : PluginHost =
    let host =
        match taskCache with
        | Some cache -> PluginHost(Unchecked.defaultof<_>, tmpDir, taskCache = cache)
        | None -> PluginHost(Unchecked.defaultof<_>, tmpDir)

    host.RegisterHandler(createFormatCheck tmpDir None)

    for batch in batches do
        host.EmitFileChanged(SourceChanged batch)

        // `AnyPluginBusy` is raised synchronously by the emit, so this cannot
        // pass on the PREVIOUS batch's still-standing `Completed`.
        waitUntil
            (fun () ->
                (not (host.AnyPluginBusy()))
                && (match host.GetStatus("format-check") with
                    | Some(PluginStatus.Completed _) -> true
                    | _ -> false))
            FantomasRunWaitMs

    host

/// How many files the plugin's LIVE ledger — the set the verdict gates on —
/// currently holds a format-check finding for.
let private formatCheckLedgerCount (host: PluginHost) : int =
    host.GetErrors()
    |> Map.toList
    |> List.sumBy (fun (_, entries) ->
        entries
        |> List.filter (fun (plugin, _) -> plugin = "format-check")
        |> List.length)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``a replayed format-check verdict cannot claim files its cache key never covered`` () =
    withPinnedRepo "fmtchk-stale" (fun tmpDir ->
        let bad = Path.Combine(tmpDir, "Bad.fs")
        File.WriteAllText(bad, "module Bad\nlet   x=1\nlet   y   =   2\n")
        let good = Path.Combine(tmpDir, "Good.fs")
        File.WriteAllText(good, "module Good\n\nlet x = 1\n")

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        // Session 1 mints the entry for `Good` while ANOTHER file is unformatted.
        // `Good`'s key covers `Good`'s bytes and nothing else, so anything the
        // stored summary says about `Bad` is outside its scope.
        runFormatCheckBatches tmpDir (Some cache) [ [ bad ]; [ good ] ] |> ignore

        // What a run over `Good` alone actually finds, with no cache in play.
        let fresh = runFormatCheckBatches tmpDir None [ [ good ] ]
        let freshSummary = summaryOf fresh
        test <@ formatCheckLedgerCount fresh = 0 @>

        // Same inputs, but served from session 1's entry.
        let replayed = runFormatCheckBatches tmpDir (Some cache) [ [ good ] ]
        let replayedSummary = summaryOf replayed

        // The replay landed a green ledger; a summary claiming otherwise would be
        // a `summary:` line contradicting the verdict it sits beside.
        test <@ formatCheckLedgerCount replayed = 0 @>
        test <@ replayedSummary = freshSummary + " (cached)" @>)

[<Fact(Timeout = RealFantomasTestCapMs)>]
let ``a replayed format-check verdict still reports a finding that is genuinely current`` () =
    // The positive control for the test above. Same plugin, same replay path, same
    // comparison — but the cached entry's claim is TRUE at replay time, so it must
    // survive intact and still name the finding.
    withPinnedRepo "fmtchk-current" (fun tmpDir ->
        let bad = Path.Combine(tmpDir, "Bad.fs")
        File.WriteAllText(bad, "module Bad\nlet   x=1\nlet   y   =   2\n")

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        runFormatCheckBatches tmpDir (Some cache) [ [ bad ] ] |> ignore

        let fresh = runFormatCheckBatches tmpDir None [ [ bad ] ]
        let freshSummary = summaryOf fresh
        test <@ formatCheckLedgerCount fresh = 1 @>

        let replayed = runFormatCheckBatches tmpDir (Some cache) [ [ bad ] ]
        let replayedSummary = summaryOf replayed

        // Replayed from cache, and still red: the entry's error replay put the
        // finding back in the ledger.
        test <@ formatCheckLedgerCount replayed = 1 @>
        test <@ replayedSummary = freshSummary + " (cached)" @>

        // And the summary names it, rather than passing the comparison by being a
        // constant that never mentions a finding at all.
        test <@ replayedSummary.Contains "need formatting" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a batch whose format check timed out stays red after the next batch completes`` () =
    // The defect (the batch form of AUTOMATION-1556): a timed-out batch reported Failed
    // and wrote no ledger entry, so the next FileChanged batch's Completed replaced the
    // status and nothing remembered the files that were never checked.
    withFakePin "fmt-to-next" "7.0.5" (fun dir ->
        let slow = Path.Combine(dir, "Slow.fs")
        let fast = Path.Combine(dir, "Fast.fs")
        File.WriteAllText(slow, "module Slow\n")
        File.WriteAllText(fast, "module Fast\n")

        let runner: Runner =
            fun _ args _ _ ->
                if args.Contains "Slow.fs" then
                    TimedOut(
                        TimeSpan.FromSeconds 1.0,
                        ProcessOutput.DrainTimedOut("", TimeSpan.FromSeconds 2.0),
                        KillOutcome.Killed
                    )
                else
                    Succeeded(ProcessOutput.Drained "")

        let host = PluginHost.create (Unchecked.defaultof<_>) dir
        host.RegisterHandler(createFormatCheckWith runner dir (Some 1))
        host.EmitFileChanged(SourceChanged [ slow ])
        waitForTerminalStatus host "format-check" 5000
        host.EmitFileChanged(SourceChanged [ fast ])
        waitCompleted host 10000

        match host.GetErrorsByPlugin "format-check" |> Map.tryFind slow with
        | Some entries ->
            test <@ entries |> List.exists (fun e -> e.Severity = FsHotWatch.ErrorLedger.Error) @>
            test <@ entries |> List.exists (fun e -> e.Message.Contains "timed out") @>
        | None -> Assert.Fail "the timed-out batch's file must keep a failing ledger entry")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``format check never checks a source outside the repository root`` () =
    // A package `_content` source the project compiles in lives in the shared NuGet cache,
    // outside the repository: it is not the repository's to format, so not to check either.
    withFakePin "fmt-check-outside" "7.0.5" (fun dir ->
        withTempDir "fmt-check-pkg" (fun outside ->
            let package = Path.Combine(outside, "_content", "DefaultResultWriters.fs")
            Directory.CreateDirectory(Path.GetDirectoryName package) |> ignore
            File.WriteAllText(package, "module Pkg\nlet  x=1\n")
            let runner, calls = recorder (Succeeded(ProcessOutput.Drained ""))
            let host = PluginHost.create (Unchecked.defaultof<_>) dir
            host.RegisterHandler(createFormatCheckWith runner dir None)

            host.EmitFileChanged(SourceChanged [ package ])

            waitUntil
                (fun () ->
                    (not (host.AnyPluginBusy()))
                    && (match host.GetStatus("format-check") with
                        | Some(PluginStatus.Completed _) -> true
                        | _ -> false))
                17000

            test <@ List.isEmpty (calls ()) @>
            test <@ summaryOf host = "no files to check" @>))

module FsHotWatch.Tests.BuildPluginTests

open System
open System.Text.Json
open Xunit
open Swensen.Unquote
open FsHotWatch.ErrorLedger
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.Build
open FsHotWatch.Build.BuildPlugin
open FsHotWatch.ProjectGraph
open FsHotWatch.Tests.TestHelpers

/// A handler's cache-key function, applied to its initial state.
let private keyOf (handler: PluginHandler<'State, 'Msg>) = handler.CacheKey.Value handler.Init

// --- decideBuildOutcome: pure parse/decide logic ---

[<Fact(Timeout = 15000)>]
let ``decideBuildOutcome success with clean output yields BuildPassed and no entries`` () =
    let output = "Build succeeded.\n    0 Warning(s)\n    0 Error(s)"
    let (outcome, entries) = decideBuildOutcome true None output
    test <@ outcome = BuildPassed(output, None) @>
    test <@ entries.IsEmpty @>

[<Fact(Timeout = 15000)>]
let ``decideBuildOutcome success with warnings yields BuildPassed and parsed warnings`` () =
    let output =
        "/src/Bar.fs(3,1): warning FS0040: This construct causes code to be less generic"

    let (outcome, entries) = decideBuildOutcome true None output
    test <@ outcome = BuildPassed(output, None) @>
    test <@ entries.Length = 1 @>
    test <@ entries.[0].Severity = DiagnosticSeverity.Warning @>
    test <@ entries.[0].Line = 3 @>

// --- how many projects a passed build actually re-emitted ---

let private threeProjectOutput =
    [ "  Lib -> /repo/src/Lib/bin/Debug/net10.0/Lib.dll"
      "  App -> /repo/src/App/bin/Debug/net10.0/App.dll"
      "  Tests -> /repo/tests/Tests/bin/Debug/net10.0/Tests.dll" ]
    |> String.concat "\n"

let private buildStarted = DateTime(2026, 9, 24, 1, 0, 0, DateTimeKind.Utc)

[<Fact(Timeout = 15000)>]
let ``countRebuilt counts only the outputs written after the build started`` () =
    let writtenAt path =
        match path with
        | "/repo/tests/Tests/bin/Debug/net10.0/Tests.dll" -> Some(buildStarted.AddSeconds 12.0)
        | "/repo/src/Lib/bin/Debug/net10.0/Lib.dll" -> Some(buildStarted.AddMinutes -20.0)
        | _ -> None

    test <@ countRebuilt writtenAt buildStarted threeProjectOutput = 1 @>

[<Fact(Timeout = 15000)>]
let ``describeBuildPassed says how many of the named projects were rebuilt`` () =
    test <@ describeBuildPassed threeProjectOutput (Some 1) = "rebuilt 1 of 3 projects" @>
    test <@ describeBuildPassed threeProjectOutput (Some 0) = "3 projects up to date" @>
    test <@ describeBuildPassed threeProjectOutput None = "3 projects built or up to date" @>
    test <@ describeBuildPassed "Build succeeded." (Some 0) = "build succeeded" @>

[<Fact(Timeout = 15000)>]
let ``withRebuiltCount measures a passed build and leaves failures alone`` () =
    let writtenAt (_: string) = Some(buildStarted.AddSeconds 1.0)

    test
        <@
            withRebuiltCount writtenAt buildStarted (BuildPassed(threeProjectOutput, None)) = BuildPassed(
                threeProjectOutput,
                Some 3
            )
        @>

    test <@ withRebuiltCount writtenAt buildStarted (BuildOutputFailed [ "x" ]) = BuildOutputFailed [ "x" ] @>

[<Fact(Timeout = 15000)>]
let ``successful build is refused when an MSB3026 migration copy remains unresolved`` () =
    let source = "/repo/src/Database/bin/Debug/net10.0/Acme.Database.Migrations.dll"

    let destination =
        "/repo/tests/Integration/bin/Debug/net10.0/Acme.Database.Migrations.dll"

    let output =
        "/sdk/Microsoft.Common.CurrentVersion.targets(5034,5): warning MSB3026: Could not copy \"../../src/Database/bin/Debug/net10.0/Acme.Database.Migrations.dll\" to \"bin/Debug/net10.0/Acme.Database.Migrations.dll\". Beginning retry 1 in 1000ms. The process cannot access the file. [/repo/tests/Integration/Integration.fsproj]"

    let rawOutcome, entries = decideBuildOutcome true None output

    let outcome, verifiedEntries =
        verifyCopyRetryWarningsWith
            (fun path ->
                if path = source then
                    "source-hash"
                else
                    FsHotWatch.ContentHash.UnhashableContent)
            "/repo"
            rawOutcome
            entries

    match outcome with
    | BuildStopped(_, [ diagnostic ]) ->
        test <@ diagnostic.Contains source @>
        test <@ diagnostic.Contains destination @>
        test <@ diagnostic.Contains "still unresolved" @>
    | actual -> failwithf "expected unresolved copy failure, got %A" actual

    test
        <@
            verifiedEntries
            |> List.exists (fun entry -> entry.Severity = DiagnosticSeverity.Error)
        @>

[<Fact(Timeout = 15000)>]
let ``MSB3026 retry that eventually copied matching dependency bytes remains successful`` () =
    let source = "/repo/src/Lib/bin/Debug/net10.0/Dependency.dll"
    let destination = "/repo/tests/Tests/bin/Debug/net10.0/Dependency.dll"

    let output =
        $"/sdk/Microsoft.Common.CurrentVersion.targets(5034,5): warning MSB3026: Could not copy \"%s{source}\" to \"%s{destination}\". Beginning retry 2 in 1000ms. The process cannot access the file."

    let rawOutcome, entries = decideBuildOutcome true None output

    let outcome, verifiedEntries =
        verifyCopyRetryWarningsWith (fun _ -> "matching-hash") "/repo" rawOutcome entries

    test <@ outcome = BuildPassed(output, None) @>
    test <@ verifiedEntries = entries @>

[<Fact(Timeout = 15000)>]
let ``MSB3026 destination with stale bytes is refused even when the file exists`` () =
    let output =
        "/sdk/targets(1,1): warning MSB3026: Could not copy \"/repo/source.dll\" to \"/repo/destination.dll\". Beginning retry 1 in 1000ms."

    let rawOutcome, entries = decideBuildOutcome true None output

    let outcome, _ =
        verifyCopyRetryWarningsWith
            (fun path ->
                if path.EndsWith("source.dll") then
                    "new-bytes"
                else
                    "old-bytes")
            "/repo"
            rawOutcome
            entries

    test
        <@
            match outcome with
            | BuildStopped _ -> true
            | _ -> false
        @>

[<Fact(Timeout = 15000)>]
let ``copy verifier ignores unrelated warnings and existing failed outcomes`` () =
    let warningOutput = "/repo/Lib.fs(1,1): warning FS0040: ordinary compiler warning"
    let passed, warningEntries = decideBuildOutcome true None warningOutput
    let mutable hashes = 0

    let hash (_: string) =
        hashes <- hashes + 1
        "unused"

    test <@ verifyCopyRetryWarningsWith hash "/repo" passed warningEntries = (passed, warningEntries) @>

    let failed = BuildOutputFailed [ "already failed" ]
    test <@ verifyCopyRetryWarningsWith hash "/repo" failed warningEntries = (failed, warningEntries) @>
    test <@ hashes = 0 @>

[<Fact(Timeout = 15000)>]
let ``duplicate MSB3026 retries verify and diagnose one copy pair`` () =
    let line =
        "/sdk/targets(1,1): warning MSB3026: Could not copy \"/repo/source.dll\" to \"/repo/destination.dll\". Beginning retry 1 in 1000ms."

    let output = line + "\n" + line.Replace("retry 1", "retry 2")
    let rawOutcome, entries = decideBuildOutcome true None output
    let mutable hashes = 0

    let outcome, _ =
        verifyCopyRetryWarningsWith
            (fun _ ->
                hashes <- hashes + 1
                FsHotWatch.ContentHash.UnhashableContent)
            "/repo"
            rawOutcome
            entries

    test <@ parseCopyRetryWarnings output |> List.length = 1 @>
    test <@ hashes = 2 @>

    match outcome with
    | BuildStopped(_, [ diagnostic ]) ->
        let pair = "/repo/source.dll -> /repo/destination.dll"

        test
            <@
                diagnostic.IndexOf(pair, StringComparison.Ordinal) = diagnostic.LastIndexOf(
                    pair,
                    StringComparison.Ordinal
                )
            @>
    | actual -> failwithf "expected one unresolved-copy diagnostic, got %A" actual

[<Fact(Timeout = 15000)>]
let ``unreadable source and unreadable destination both refuse copy evidence`` () =
    let output =
        "/sdk/targets(1,1): warning MSB3026: Could not copy \"/repo/source.dll\" to \"/repo/destination.dll\". Beginning retry 1 in 1000ms."

    let rawOutcome, entries = decideBuildOutcome true None output

    let refuses unreadablePath =
        verifyCopyRetryWarningsWith
            (fun path ->
                if path = unreadablePath then
                    FsHotWatch.ContentHash.UnhashableContent
                else
                    "readable")
            "/repo"
            rawOutcome
            entries
        |> fst
        |> function
            | BuildStopped _ -> true
            | _ -> false

    test <@ refuses "/repo/source.dll" @>
    test <@ refuses "/repo/destination.dll" @>

[<Fact(Timeout = 15000)>]
let ``copy verifier passes BuildArtifactsStale through without hashing`` () =
    let stale =
        BuildArtifactsStale(
            [ { FsHotWatch.StaleArtifacts.StaleArtifact.Project = "Lib"
                Reason = FsHotWatch.StaleArtifacts.DllMissing "/repo/Lib.dll" } ],
            "nominal output"
        )

    let mutable hashes = 0

    let result =
        verifyCopyRetryWarningsWith
            (fun _ ->
                hashes <- hashes + 1
                "unused")
            "/repo"
            stale
            []

    test <@ result = (stale, []) @>
    test <@ hashes = 0 @>

[<Fact(Timeout = 15000)>]
let ``decideBuildOutcome failure with parsed errors yields BuildOutputFailed and parsed entries`` () =
    let output =
        "/src/Foo.fs(12,5): error FS0001: This expression was expected to have type int"

    let (outcome, entries) = decideBuildOutcome false (Some 1) output
    test <@ outcome = BuildOutputFailed [ $"%s{output}\nexit code 1"; output ] @>
    test <@ entries.Length = 1 @>
    test <@ entries.[0].Severity = DiagnosticSeverity.Error @>

[<Fact(Timeout = 15000)>]
let ``decideBuildOutcome failure with empty output yields single synthetic error naming the exit code`` () =
    let (outcome, entries) = decideBuildOutcome false (Some 1) ""
    test <@ outcome = BuildOutputFailed [ "exit code 1"; "" ] @>
    test <@ entries.Length = 1 @>
    test <@ entries.[0].Severity = DiagnosticSeverity.Error @>
    test <@ entries.[0].Message = "exit code 1" @>

[<Fact(Timeout = 15000)>]
let ``decideBuildOutcome failure with unparseable output reports its last lines and exit code`` () =
    let output = "Segmentation fault\nrandom stderr blob\nnot an MSBuild line"
    let (outcome, entries) = decideBuildOutcome false (Some 139) output
    let description = $"%s{output}\nexit code 139"
    test <@ outcome = BuildOutputFailed [ description; output ] @>
    test <@ entries.Length = 1 @>
    test <@ entries.[0].Message = description @>
    test <@ entries.[0].Severity = DiagnosticSeverity.Error @>

[<Fact(Timeout = 15000)>]
let ``decideBuildOutcome failure without an exit code falls back to raw-text error`` () =
    let output = "timed out after 60s\nrandom stderr blob"
    let (outcome, entries) = decideBuildOutcome false None output
    test <@ outcome = BuildOutputFailed [ output ] @>
    test <@ entries.Length = 1 @>
    test <@ entries.[0].Message = output @>

[<Fact(Timeout = 15000)>]
let ``decideBuildOutcome failure with mixed stderr and MSBuild lines prefers parsed entries`` () =
    let output =
        "Startup trace noise\n/src/Foo.fs(12,5): error FS0001: Bad type\nrandom stderr\n/src/Bar.fs(3,1): warning FS0040: Less generic"

    let (outcome, entries) = decideBuildOutcome false (Some 1) output

    test <@ outcome = BuildOutputFailed [ "/src/Foo.fs(12,5): error FS0001: Bad type\nexit code 1"; output ] @>

    test <@ entries.Length = 2 @>
    test <@ entries |> List.exists (fun e -> e.Severity = DiagnosticSeverity.Error) @>
    test <@ entries |> List.exists (fun e -> e.Severity = DiagnosticSeverity.Warning) @>

[<Fact(Timeout = 15000)>]
let ``decideBuildOutcome failure with only warnings parsed still records an error`` () =
    let output =
        "/src/Bar.fs(3,1): warning FS0040: Less generic\n/src/Lib.fsproj : error NU1101: Unable to find package Missing"

    let (_, entries) = decideBuildOutcome false (Some 1) output
    let errors = entries |> List.filter (fun e -> e.Severity = DiagnosticSeverity.Error)
    test <@ errors.Length = 1 @>
    test <@ errors.[0].Message.StartsWith "/src/Lib.fsproj : error NU1101" @>

[<Fact(Timeout = 15000)>]
let ``describeBuildFailure keeps only the last lines of output without an error line`` () =
    let output =
        [ 1 .. (FailureDescriptionLines + 5) ] |> List.map string |> String.concat "\n"

    let lines = (describeBuildFailure 2 output).Split('\n')
    test <@ lines.Length = FailureDescriptionLines + 1 @>
    test <@ lines.[0] = "6" @>
    test <@ Array.last lines = "exit code 2" @>

[<Fact(Timeout = 15000)>]
let ``create accepts graph and test project names`` () =
    let graph = FsHotWatch.ProjectGraph.ProjectGraph()
    let handler = BuildPlugin.create "echo" "build" [] graph [] None [] None
    test <@ handler.Name = PluginName.create "build" @>

// ``concurrent FileChanged events do not start two builds`` lives in
// FsHotWatch.IntegrationTests: it spawns a real `sleep 1` and asserts on cross-thread timing
// windows, which flakes under the parallel runner from scheduler starvation.

[<Fact(Timeout = 15000)>]
let ``plugin has correct name`` () =
    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    test <@ handler.Name = PluginName.create "build" @>

[<Fact(Timeout = 15000)>]
let ``build-status command returns not run initially`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(handler)

    let result = host.RunCommand("build-status", [||]) |> Async.RunSynchronously
    test <@ result.IsSome @>
    test <@ result.Value.Contains("not run") @>

[<Fact(Timeout = 15000)>]
let ``build-status and force-rebuild declare their reply schemas`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(handler)

    let schemaOf name =
        host.RunCommandReply(name, [||]) |> Async.RunSynchronously |> Option.map fst

    test <@ schemaOf "build-status" = Some(FsHotWatch.Plugin.ReplySchema.Typed BuildReplies.BuildStatusSchema) @>
    test <@ schemaOf "force-rebuild" = Some(FsHotWatch.Plugin.ReplySchema.Typed BuildReplies.ForceRebuildSchema) @>

[<Fact(Timeout = 15000)>]
let ``formatSilentFailureDiagnostic includes exit code and output length`` () =
    let output =
        "Build FAILED.\n    0 Warning(s)\n    0 Error(s)\n\nTime Elapsed 00:00:02.96"

    let detail = formatSilentFailureDiagnostic 1 output
    test <@ detail.Contains "exit=1" @>
    test <@ detail.Contains $"output={output.Length} bytes" @>
    test <@ detail.Contains "MSBuild aborted" @>

[<Fact(Timeout = 15000)>]
let ``formatSilentFailureDiagnostic includes elapsed time when present in output`` () =
    let output =
        "Build FAILED.\n    0 Warning(s)\n    0 Error(s)\n\nTime Elapsed 00:01:23.45"

    let detail = formatSilentFailureDiagnostic 134 output
    test <@ detail.Contains "elapsed=00:01:23.45" @>

[<Fact(Timeout = 15000)>]
let ``formatSilentFailureDiagnostic omits elapsed when not present`` () =
    let output = "Build FAILED.\n    0 Warning(s)\n    0 Error(s)"
    let detail = formatSilentFailureDiagnostic 1 output
    test <@ not (detail.Contains "elapsed=") @>

let private writeUnresolvedCopyWarningScript (tmpDir: string) =
    let script = System.IO.Path.Combine(tmpDir, "copy-warning.sh")
    let source = System.IO.Path.Combine(tmpDir, "missing", "Migration.dll")
    let destination = System.IO.Path.Combine(tmpDir, "bin", "Migration.dll")

    let warning =
        $"/sdk/targets(1,1): warning MSB3026: Could not copy \"%s{source}\" to \"%s{destination}\". Beginning retry 1 in 1000ms."

    System.IO.File.WriteAllText(script, "#!/bin/sh\nprintf '%s\\n' '" + warning + "'\n")
    script

let private assertUnresolvedCopyFailure (getBuild: unit -> BuildResult option) =
    waitUntil (fun () -> (getBuild ()).IsSome) 12000

    match getBuild () with
    | Some(BuildFailed [ diagnostic ]) -> test <@ diagnostic.Contains "still unresolved" @>
    | actual -> failwithf "expected unresolved-copy BuildFailed, got %A" actual

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ordinary build handler verifies MSB3026 copies before emitting BuildSucceeded`` () =
    withTempDir "build-copy-warning-ordinary" (fun tmpDir ->
        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        let getBuild, recorder = buildRecorder ()
        let script = writeUnresolvedCopyWarningScript tmpDir
        let handler = BuildPlugin.create "sh" script [] (ProjectGraph()) [] None [] None

        host.RegisterHandler(recorder)
        host.RegisterHandler(handler)
        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Lib.fs") ])
        waitForTerminalStatus host "build" 12000
        assertUnresolvedCopyFailure getBuild)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``template build handler verifies MSB3026 copies before emitting BuildSucceeded`` () =
    withTempDir "build-copy-warning-template" (fun tmpDir ->
        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        let getBuild, recorder = buildRecorder ()
        let script = writeUnresolvedCopyWarningScript tmpDir
        let graph = ProjectGraph()
        let project = System.IO.Path.Combine(tmpDir, "src", "Lib", "Lib.fsproj")
        let source = System.IO.Path.Combine(tmpDir, "src", "Lib", "Lib.fs")
        graph.RegisterProject(AbsProjectPath.create project, [ AbsFilePath.create source ], [])

        let handler =
            BuildPlugin.create "should-not-run" "" [] graph [] (Some $"sh %s{script} {{project}}") [] None

        host.RegisterHandler(recorder)
        host.RegisterHandler(handler)
        host.EmitFileChanged(SourceChanged [ source ])
        waitForTerminalStatus host "build" 12000
        assertUnresolvedCopyFailure getBuild)

/// A stand-in for a dotnet build that writes the binlog `MSBUILD_LOGGING_ARGS` asks for,
/// the way MSBuild does on shutdown, and records the directory it wrote it in.
let private writeBinlogWritingScript (tmpDir: string) =
    let script = System.IO.Path.Combine(tmpDir, "binlog-build.sh")
    let recorded = System.IO.Path.Combine(tmpDir, "side-log-dir")

    System.IO.File.WriteAllText(
        script,
        "#!/bin/sh\n"
        + "spec=\"${MSBUILD_LOGGING_ARGS#-bl:}\"\n"
        + "binlog=$(printf '%s' \"${spec%%;*}\" | sed 's/{}/1/')\n"
        + "printf 'binlog' > \"$binlog\"\n"
        + $"dirname \"$binlog\" > '%s{recorded}'\n"
    )

    script, recorded

let private assertNoBinlogLeft (tmpDir: string) (recorded: string) =
    let state = FsHotWatch.FsHwPaths.root tmpDir

    let left = allFilesUnder "*.binlog" state

    test <@ List.isEmpty left @>
    test <@ System.IO.File.Exists recorded @>
    let sideLog = (System.IO.File.ReadAllText recorded).Trim()
    test <@ not (sideLog.StartsWith state) @>
    test <@ not (System.IO.Directory.Exists sideLog) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build leaves no binlog under the state directory and removes its side log`` () =
    // Builds inherit SIGINT from this process, and a side log is attached only to a build
    // SIGINT can reach; the CLI restores it at entry, and so does this host.
    FsHotWatch.ProcessHelper.restoreInterruptDefault () |> ignore

    withTempDir "build-side-log-ordinary" (fun tmpDir ->
        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        let script, recorded = writeBinlogWritingScript tmpDir

        let handler =
            BuildPlugin.create "sh" $"%s{script} dotnet" [] (ProjectGraph()) [] None [] None

        host.RegisterHandler(handler)
        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Lib.fs") ])
        waitForTerminalStatus host "build" 12000
        assertNoBinlogLeft tmpDir recorded)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a template build leaves no binlog under the state directory and removes its side log`` () =
    FsHotWatch.ProcessHelper.restoreInterruptDefault () |> ignore

    withTempDir "build-side-log-template" (fun tmpDir ->
        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        let script, recorded = writeBinlogWritingScript tmpDir
        let graph = ProjectGraph()
        let project = System.IO.Path.Combine(tmpDir, "src", "Lib", "Lib.fsproj")
        let source = System.IO.Path.Combine(tmpDir, "src", "Lib", "Lib.fs")
        graph.RegisterProject(AbsProjectPath.create project, [ AbsFilePath.create source ], [])

        let handler =
            BuildPlugin.create "should-not-run" "" [] graph [] (Some $"sh %s{script} dotnet {{project}}") [] None

        host.RegisterHandler(handler)
        host.EmitFileChanged(SourceChanged [ source ])
        waitForTerminalStatus host "build" 12000
        assertNoBinlogLeft tmpDir recorded)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a failed build reports its error line and exit code, not its first output line`` () =
    withTempDir "build-failure-headline" (fun tmpDir ->
        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        let script = System.IO.Path.Combine(tmpDir, "failing-build.sh")

        let errorLine =
            "MSBUILD : error FS0039: The value or constructor 'missing' is not defined."

        System.IO.File.WriteAllText(
            script,
            "#!/bin/sh\n"
            + "echo 'Determining projects to restore...'\n"
            + "echo '  All projects are up-to-date for restore.'\n"
            + $"echo \"%s{errorLine}\"\n"
            + "echo 'Build FAILED.'\n"
            + "exit 1\n"
        )

        let handler = BuildPlugin.create "sh" script [] (ProjectGraph()) [] None [] None
        host.RegisterHandler(handler)
        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Lib.fs") ])
        waitForTerminalStatus host "build" 12000

        let headline (text: string) = text.Split('\n').[0]

        match host.GetStatus("build") with
        | Some(Failed(error, _, _)) ->
            test <@ (headline error).Contains "error FS0039" @>
            test <@ error.Contains "exit code 1" @>
        | other -> failwithf "expected a failed build status, got %A" other

        let entries = host.GetErrorsByPlugin("build") |> Map.toList |> List.collect snd

        test <@ not entries.IsEmpty @>
        test <@ entries |> List.forall (fun e -> not (e.Message.StartsWith "Determining")) @>
        test <@ entries |> List.exists (fun e -> (headline e.Message).Contains "error FS0039") @>
        test <@ entries |> List.exists (fun e -> e.Message.Contains "exit code 1") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build plugin emits BuildCompleted on successful build`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

    let status = host.GetStatus("build")
    test <@ status.IsSome @>

    test
        <@
            match status.Value with
            | Completed _ -> true
            | _ -> false
        @>

/// Register `handler` with an observing fixture command, returning a reader for the state
/// the host's owner has committed.
let private registerBuildObserver (host: PluginHost) (handler: PluginHandler<BuildState, BuildMsg>) =
    let mutable observed = None

    let observe =
        PluginCommand.Observe(fun _ state _ ->
            async {
                observed <- Some state
                return "observed"
            })

    host.RegisterHandler
        { handler with
            Commands = ("fixture-build-state", observe) :: handler.Commands }

    fun () ->
        host.RunCommand("fixture-build-state", [||]) |> Async.RunSynchronously |> ignore
        observed.Value

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``file changes observed during a test host defer the build until that run completes`` () =
    withTempDir "build-during-test-host" (fun tmpDir ->
        let marker = System.IO.Path.Combine(tmpDir, "build-ran")

        withReleaseGate tmpDir "test-host" (fun release ->
            let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

            // The host stays live until the test releases it, so the deferral is observed while
            // the run is provably in flight, however slowly this thread is scheduled.
            let tests =
                FsHotWatch.TestPrune.TestPrunePlugin.create
                    ":memory:"
                    tmpDir
                    (Some
                        [ { FsHotWatch.TestPrune.PluginTypes.TestConfig.Project = "GatedTests"
                            Command = "sh"
                            // 1500 polls at 20ms is ~30s: twice this test's 15s xUnit budget.
                            // See `gatedWait` for why the cap is set relative to that budget.
                            Args = "-c \"" + gatedWait tmpDir release 1500 + "\""
                            Group = "default"
                            Environment = []
                            FilterTemplate = None
                            ClassJoin = " "
                            TimeoutSec = None
                            ReportVerificationFormat = FsHotWatch.TestPrune.PluginTypes.AutoDetect
                            Starvation = None
                            CheckSkip = None
                            NameHungTests = false
                            Weight = 1.0
                            AlwaysClasses = [] } ])
                    None
                    None
                    None
                    None
                    []

            let build = BuildPlugin.create "touch" marker [] (ProjectGraph()) [] None [] None

            host.RegisterHandler(tests)
            let committed = registerBuildObserver host build

            let runTask = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask

            // Build's own committed state names the live run: the barrier the deferral reads.
            Assert.True(
                waitUntilTrue (fun () -> not (committed ()).ActiveTestRuns.IsEmpty) 10000,
                "build never observed the live test run"
            )

            let change = SourceChanged [ System.IO.Path.Combine(tmpDir, "Source.fs") ]
            host.EmitFileChanged change

            Assert.True(
                waitUntilTrue (fun () -> (committed ()).PendingFiles = [ change ]) 10000,
                "build never committed the change it received during the run"
            )

            test <@ not (System.IO.File.Exists marker) @>
            test <@ not runTask.IsCompleted @>

            System.IO.File.WriteAllText(release, "")
            runTask.GetAwaiter().GetResult() |> ignore

            // The deferred change is owned work until its build is folded, so host rest is the
            // barrier for it.
            Assert.True(waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 10000, "the host must come to rest")
            test <@ System.IO.File.Exists marker @>
            test <@ (committed ()).PendingFiles.IsEmpty @>))

/// An edit that lands while a build is in flight must not leave that build's output
/// standing. The build read the OLD bytes, but it writes its output AFTER the edit, so the
/// output's mtime postdates the edited source and a timestamp up-to-date check — MSBuild's
/// — skips the project on the buffered rebuild: the assembly on disk was compiled from code
/// that is no longer there, and nothing downstream can tell.
///
/// The build here is a shell stand-in for exactly that check: it skips when its output is
/// newer than its source, otherwise it snapshots the source, waits on a gate (the first
/// time only), and writes the snapshot.
[<WallClock("timestamp granularity: the sleep makes a later write's mtime or clock reading differ from an earlier one, which the test needs; the assertion is on content or ordering, never on a duration")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an edit during an in-flight build is rebuilt, not trusted to a newer stale output`` () =
    withTempDir "edit-during-build" (fun tmpDir ->
        let source = System.IO.Path.Combine(tmpDir, "Lib.fs")
        let output = System.IO.Path.Combine(tmpDir, "Lib.dll")
        let started = System.IO.Path.Combine(tmpDir, "build-started")
        let firstDone = System.IO.Path.Combine(tmpDir, "first-build-done")
        let script = System.IO.Path.Combine(tmpDir, "build.sh")
        System.IO.File.WriteAllText(source, "let v = 1\n")

        withReleaseGate tmpDir "build" (fun release ->
            System.IO.File.WriteAllText(
                script,
                $"if [ -f '{output}' ] && [ '{output}' -nt '{source}' ]; then exit 0; fi\n"
                + $"snapshot=$(cat '{source}')\n"
                + $"touch '{started}'\n"
                + $"if [ ! -f '{firstDone}' ]; then {gatedWait tmpDir release 750}; touch '{firstDone}'; fi\n"
                + $"printf '%%s\\n' \"$snapshot\" > '{output}'\n"
            )

            let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
            let build = BuildPlugin.create "sh" script [] (ProjectGraph()) [] None [] None
            let committed = registerBuildObserver host build

            host.EmitFileChanged(SourceChanged [ source ])
            Assert.True(waitUntilTrue (fun () -> System.IO.File.Exists started) 10000, "the first build must start")

            // The edit, while the first build holds the bytes it read before it.
            System.IO.File.WriteAllText(source, "let v = 2\n")
            let edit = SourceChanged [ source ]
            host.EmitFileChanged edit

            Assert.True(
                waitUntilTrue (fun () -> (committed ()).PendingFiles = [ edit ]) 10000,
                "the edit must be buffered behind the in-flight build"
            )

            // Clear any whole-second mtime granularity, so the stale output is unambiguously
            // NEWER than the edited source when the first build writes it.
            System.Threading.Thread.Sleep 1100
            System.IO.File.WriteAllText(release, "")

            Assert.True(waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 15000, "the host must come to rest")
            test <@ System.IO.File.ReadAllText output = "let v = 2\n" @>))

/// A change buffered behind an in-flight build whose sources were all written BEFORE that
/// build started is one the build already compiled. `fshw check` re-announces every
/// registered source through its scan while the watcher's build is still running, so on
/// every warm edit the buffered copy of the same edit queued a second, no-op `dotnet build`
/// behind the real one — about 4 s of a warm check spent rebuilding nothing
/// (AUTOMATION-1512). Once the build passes, such a change is answered; one written after
/// the build started is still built (`an edit during an in-flight build is rebuilt, ...`).
[<WallClock("simulated work: the gate holds the first build open so the second announcement is buffered behind it; the assertion is on a run count, never on a duration")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a change buffered behind a build that already compiled it does not build again`` () =
    withTempDir "covered-buffer" (fun tmpDir ->
        let source = System.IO.Path.Combine(tmpDir, "Lib.fs")
        let runs = System.IO.Path.Combine(tmpDir, "runs")
        let script = System.IO.Path.Combine(tmpDir, "build.sh")
        System.IO.File.WriteAllText(source, "let v = 1\n")
        // Written well before the build starts, with a sub-second part (see `coveredByBuild`).
        System.IO.File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddSeconds(-5.0).AddMilliseconds 123.0)

        withReleaseGate tmpDir "build" (fun release ->
            System.IO.File.WriteAllText(
                script,
                $"echo run >> '{runs}'\n"
                + $"if [ $(wc -l < '{runs}') -eq 1 ]; then {gatedWait tmpDir release 750}; fi\n"
            )

            let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
            let build = BuildPlugin.create "sh" script [] (ProjectGraph()) [] None [] None
            let committed = registerBuildObserver host build

            let runCount () =
                if System.IO.File.Exists runs then
                    System.IO.File.ReadAllLines runs |> Array.length
                else
                    0

            let change = SourceChanged [ source ]
            host.EmitFileChanged change
            Assert.True(waitUntilTrue (fun () -> runCount () = 1) 10000, "the first build must start")

            // The same, unchanged source announced again while the build runs.
            host.EmitFileChanged change

            Assert.True(
                waitUntilTrue (fun () -> (committed ()).PendingFiles = [ change ]) 10000,
                "the announcement must be buffered behind the in-flight build"
            )

            System.IO.File.WriteAllText(release, "")
            Assert.True(waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 15000, "the host must come to rest")
            test <@ runCount () = 1 @>
            test <@ (committed ()).PendingFiles.IsEmpty @>))

[<Fact>]
let ``coveredByBuild keeps every change it cannot prove the build already read`` () =
    withTempDir "covered-by-build" (fun tmpDir ->
        let started = DateTime.UtcNow

        let file name (mtime: DateTime) =
            let path = System.IO.Path.Combine(tmpDir, name)
            System.IO.File.WriteAllText(path, "")
            System.IO.File.SetLastWriteTimeUtc(path, mtime)
            path

        let before = file "Before.fs" (started.AddSeconds(-3.0).AddMilliseconds 250.0)
        let after = file "After.fs" (started.AddMilliseconds 250.0)
        // A whole-second mtime may be a coarse filesystem's truncation of a later write.
        let wholeSecond =
            file
                "Whole.fs"
                (DateTime(
                    started.Year,
                    started.Month,
                    started.Day,
                    started.Hour,
                    started.Minute,
                    started.Second,
                    DateTimeKind.Utc
                )
                    .AddSeconds
                    -3.0)

        let gone = System.IO.Path.Combine(tmpDir, "Gone.fs")
        let project = file "Lib.fsproj" (started.AddSeconds(-3.0).AddMilliseconds 250.0)

        test <@ coveredByBuild started (SourceChanged [ before ]) @>
        test <@ not (coveredByBuild started (SourceChanged [ before; after ])) @>
        test <@ not (coveredByBuild started (SourceChanged [ wholeSecond ])) @>
        test <@ not (coveredByBuild started (SourceChanged [ gone ])) @>
        test <@ not (coveredByBuild started (ProjectChanged [ project ])) @>
        test <@ not (coveredByBuild started SolutionChanged) @>)

[<Fact>]
let ``only the repository's inputs written since the previous build started are re-stamped`` () =
    withTempDir "restamp-since" (fun tmpDir ->
        withTempDir "restamp-since-pkg" (fun nuget ->
            let since = DateTime.UtcNow.AddMinutes -10.0
            let before = System.IO.Path.Combine(tmpDir, "Before.fs")
            let after = System.IO.Path.Combine(tmpDir, "After.fsproj")
            let gone = System.IO.Path.Combine(tmpDir, "Gone.fs")
            System.IO.File.WriteAllText(before, "")
            System.IO.File.WriteAllText(after, "")
            let beforeStamp = since.AddMinutes -1.0
            System.IO.File.SetLastWriteTimeUtc(before, beforeStamp)
            let afterStamp = since.AddMinutes 1.0
            System.IO.File.SetLastWriteTimeUtc(after, afterStamp)
            // A package installed while the previous build ran: compiled in, not the repository's.
            let package = System.IO.Path.Combine(nuget, "Package.fs")
            System.IO.File.WriteAllText(package, "")
            System.IO.File.SetLastWriteTimeUtc(package, afterStamp)
            let packageStamp = System.IO.File.GetLastWriteTimeUtc package

            let owed =
                [ SourceChanged [ before; gone; package ]
                  ProjectChanged [ after ]
                  SolutionChanged ]

            test <@ restampEditedSince since (ownInputs tmpDir owed) = [ after ] @>
            test <@ System.IO.File.GetLastWriteTimeUtc package = packageStamp @>
            test <@ System.IO.File.GetLastWriteTimeUtc after > afterStamp @>
            test <@ System.IO.File.GetLastWriteTimeUtc before = beforeStamp @>))

/// A force-run cancelled after its `TestRunStarted` must still close the run: Build keeps
/// every started run in `ActiveTestRuns` until its `TestRunCompleted`, and defers every
/// later build while any is there. A cancelled run that emitted no completion would leave
/// its RunId behind and defer every build for the rest of the session.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a force-run cancelled after it started still releases the build deferral`` () =
    withTempDir "build-after-cancelled-run" (fun tmpDir ->
        let marker = System.IO.Path.Combine(tmpDir, "build-ran")

        withReleaseGate tmpDir "test-host" (fun release ->
            let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

            let tests =
                FsHotWatch.TestPrune.TestPrunePlugin.create
                    ":memory:"
                    tmpDir
                    (Some
                        [ { FsHotWatch.TestPrune.PluginTypes.TestConfig.Project = "GatedTests"
                            Command = "sh"
                            Args = "-c \"" + gatedWait tmpDir release 1500 + "\""
                            Group = "default"
                            Environment = []
                            FilterTemplate = None
                            ClassJoin = " "
                            TimeoutSec = None
                            ReportVerificationFormat = FsHotWatch.TestPrune.PluginTypes.AutoDetect
                            Starvation = None
                            CheckSkip = None
                            NameHungTests = false
                            Weight = 1.0
                            AlwaysClasses = [] } ])
                    None
                    None
                    None
                    None
                    []

            let build = BuildPlugin.create "touch" marker [] (ProjectGraph()) [] None [] None

            host.RegisterHandler(tests)
            let committed = registerBuildObserver host build

            // The only client that asked for this run; cancelling it cancels the run.
            use client = new System.Threading.CancellationTokenSource()

            let runTask =
                Async.StartAsTask(host.RunCommand("run-tests", [| "{}" |]), cancellationToken = client.Token)

            runTask.ContinueWith(fun (t: System.Threading.Tasks.Task<string option>) -> t.Exception |> ignore)
            |> ignore

            Assert.True(
                waitUntilTrue (fun () -> not (committed ()).ActiveTestRuns.IsEmpty) 10000,
                "build never observed the live test run"
            )

            client.Cancel()

            Assert.True(
                waitUntilTrue (fun () -> (committed ()).ActiveTestRuns.IsEmpty) 10000,
                "the cancelled run never closed: Build still counts it as live"
            )

            Assert.True(waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 10000, "the host must come to rest")
            test <@ not (System.IO.File.Exists marker) @>

            // With no live run, a change builds at once instead of being deferred.
            host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Source.fs") ])

            Assert.True(
                waitUntilTrue (fun () -> System.IO.File.Exists marker) 10000,
                "the change was deferred behind a run that no longer exists"
            )))

[<WallClock("simulated work: the sleep gives fake work a duration, or widens a race window, so events overlap; every outcome is awaited by an event or a named budget, not by the sleep")>]
let private overlappingBuildAndTest (buildDelay: string) (testDelay: string) =
    withTempDir "build-test-overlap" (fun tmpDir ->
        let countFile = System.IO.Path.Combine(tmpDir, "build-count")
        let script = System.IO.Path.Combine(tmpDir, "build.sh")
        System.IO.File.WriteAllText(script, $"printf 'x\\n' >> '{countFile}'\nsleep {buildDelay}\n")

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

        let build = BuildPlugin.create "sh" script [] (ProjectGraph()) [] None [] None
        host.RegisterHandler(build)

        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "First.fs") ])

        waitUntil
            (fun () ->
                match host.GetStatus("build") with
                | Some(Running _) -> true
                | _ -> false)
            5000

        let runId = Guid.NewGuid()
        let startedAt = DateTime.UtcNow

        host.EmitTestRunStarted(
            { RunId = runId
              StartedAt = startedAt
              Origin = TestRunOrigin.Launched }
        )

        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Deferred.fs") ])
        System.Threading.Thread.Sleep(int (float testDelay * 1000.0))

        host.EmitTestRunCompleted(
            { RunId = runId
              TotalElapsed = DateTime.UtcNow - startedAt
              Outcome = Normal
              Results = Map.empty
              Verification = NoProjectsSelected }
        )

        waitUntil
            (fun () ->
                System.IO.File.Exists countFile
                && System.IO.File.ReadAllLines(countFile).Length = 2)
            8000

        test <@ System.IO.File.ReadAllLines(countFile).Length = 2 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``deferred change survives when the overlapping build completes before the test`` () =
    overlappingBuildAndTest "0.2" "1"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``deferred change survives when the overlapping test completes before the build`` () =
    overlappingBuildAndTest "1" "0.2"

let private manualTestWaitsForBuild () =
    withTempDir "test-waits-for-build" (fun tmpDir ->
        let buildStarted = System.IO.Path.Combine(tmpDir, "build-started")
        let buildCompleted = System.IO.Path.Combine(tmpDir, "build-completed")
        let order = System.IO.Path.Combine(tmpDir, "order")
        let testStarted = System.IO.Path.Combine(tmpDir, "test-started")
        let buildScript = System.IO.Path.Combine(tmpDir, "build.sh")
        let testScript = System.IO.Path.Combine(tmpDir, "test.sh")

        withReleaseGate tmpDir "build" (fun release ->
            // The build holds the artifacts until the test releases it, so the manual host is
            // observed waiting while the build is provably in flight, however slowly this
            // thread is scheduled. Both scripts append to `order` as they reach their work.
            // 2000 polls at 20ms is ~40s: twice this test's 20s xUnit budget. See `gatedWait`
            // for why the cap is set relative to that budget and why it exits non-zero.
            System.IO.File.WriteAllText(
                buildScript,
                $"touch '{buildStarted}'\n"
                + gatedWait tmpDir release 2000
                + $"\nprintf 'build\\n' >> '{order}'\ntouch '{buildCompleted}'\n"
            )

            System.IO.File.WriteAllText(
                testScript,
                $"printf 'test\\n' >> '{order}'\ntest -f '{buildCompleted}' || exit 42\ntouch '{testStarted}'\n"
            )

            let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

            let tests =
                FsHotWatch.TestPrune.TestPrunePlugin.create
                    ":memory:"
                    tmpDir
                    (Some
                        [ { FsHotWatch.TestPrune.PluginTypes.TestConfig.Project = "ManualTests"
                            Command = "sh"
                            Args = testScript
                            Group = "default"
                            Environment = []
                            FilterTemplate = None
                            ClassJoin = " "
                            TimeoutSec = None
                            ReportVerificationFormat = FsHotWatch.TestPrune.PluginTypes.AutoDetect
                            Starvation = None
                            CheckSkip = None
                            NameHungTests = false
                            Weight = 1.0
                            AlwaysClasses = [] } ])
                    None
                    None
                    None
                    None
                    []

            // Whether TestPrune's committed owner state holds the "tests" key: the manual run
            // has claimed it, whether it is still queued for the artifacts or running.
            let testsHeld =
                PluginCommand.Observe(fun ctx _ _ -> async { return string (ctx.IsRunning "tests") })

            let build = BuildPlugin.create "sh" buildScript [] (ProjectGraph()) [] None [] None

            host.RegisterHandler
                { tests with
                    Commands = ("fixture-tests-held", testsHeld) :: tests.Commands }

            host.RegisterHandler(build)

            host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Source.fs") ])
            Assert.True(waitUntilTrue (fun () -> System.IO.File.Exists buildStarted) 10000, "the build must start")

            let runTask = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask

            Assert.True(
                waitUntilTrue
                    (fun () ->
                        host.RunCommand("fixture-tests-held", [||]) |> Async.RunSynchronously = Some(string true))
                    10000,
                "the manual run never claimed the tests key"
            )

            test <@ not (System.IO.File.Exists order) @>
            test <@ not runTask.IsCompleted @>

            System.IO.File.WriteAllText(release, "")
            runTask.GetAwaiter().GetResult() |> ignore
            Assert.True(waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 10000, "the host must come to rest")

            test <@ System.IO.File.ReadAllLines order = [| "build"; "test" |] @>
            test <@ System.IO.File.Exists testStarted @>))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``manual test host waits for the active build to release its artifacts`` () = manualTestWaitsForBuild ()

/// A gated fixture whose body fails before releasing: the shape every failing assertion in
/// the two tests above takes, and the shape a mutation-killed run takes.
///
/// This leaked for real. While the wait was unbounded and nothing released it on the failure
/// path, two such loops outlived their run by ~2h -- polling fifty times a second against a
/// directory `withTempDir` had already deleted -- until they were killed by hand. An
/// unbounded wait in a test harness is a defect on the runs that pass, too: the harness only
/// has to fail once to strand a spinner, and the spinner then starves every later run on the
/// box into false reds that have nothing to do with the code under test.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a gated wait does not outlive a fixture body that fails before releasing`` () =
    let mutable gate: System.Diagnostics.Process = null

    try
        let thrown =
            Record.Exception(fun () ->
                withTempDir "gated-wait-leak" (fun tmpDir ->
                    withReleaseGate tmpDir "leak-probe" (fun release ->
                        let started = System.IO.Path.Combine(tmpDir, "gate-started")

                        // 3000 polls is ~60s, deliberately past this test's own 30s budget, so
                        // the cap cannot be what ends this wait -- a cap that could expire inside
                        // the window asserted below would let the fixture look fixed while it was
                        // still leaking. What ends it is `gatedWait`'s `-d` guard firing when
                        // `withTempDir` removes the tree.
                        let psi = System.Diagnostics.ProcessStartInfo("sh")
                        psi.ArgumentList.Add("-c")
                        psi.ArgumentList.Add($"touch '{started}'; " + gatedWait tmpDir release 3000)
                        gate <- System.Diagnostics.Process.Start psi

                        Assert.True(
                            waitUntilTrue (fun () -> System.IO.File.Exists started) 10000,
                            "the gated wait never started"
                        )

                        // Fail the way a broken assertion does: before anything writes `release`.
                        Assert.Fail "the fixture body failed before releasing the gate")))

        test <@ not (isNull thrown) @>

        Assert.True(
            waitUntilTrue (fun () -> gate.HasExited) 10000,
            "a gated wait outlived the fixture body that failed before releasing it"
        )
    finally
        if not (isNull gate) then
            gate.Dispose()

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``failed build rejects queued and later manual hosts until a success drains automatic debt`` () =
    withTempDir "test-rejects-failed-build" (fun tmpDir ->
        let buildStarted = System.IO.Path.Combine(tmpDir, "build-started")
        let allowBuild = System.IO.Path.Combine(tmpDir, "allow-build")
        let buildRuns = System.IO.Path.Combine(tmpDir, "build-runs")
        let testStarted = System.IO.Path.Combine(tmpDir, "test-started")
        let buildScript = System.IO.Path.Combine(tmpDir, "build.sh")
        let testScript = System.IO.Path.Combine(tmpDir, "test.sh")

        System.IO.File.WriteAllText(
            buildScript,
            $"printf '%%s\\n' x >> '{buildRuns}'\ntouch '{buildStarted}'\nsleep 0.5\ntest -f '{allowBuild}' || exit 1\n"
        )

        System.IO.File.WriteAllText(testScript, $"touch '{testStarted}'\n")

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

        let tests =
            FsHotWatch.TestPrune.TestPrunePlugin.create
                ":memory:"
                tmpDir
                (Some
                    [ { FsHotWatch.TestPrune.PluginTypes.TestConfig.Project = "ManualTests"
                        Command = "sh"
                        Args = testScript
                        Group = "default"
                        Environment = []
                        FilterTemplate = None
                        ClassJoin = " "
                        TimeoutSec = None
                        ReportVerificationFormat = FsHotWatch.TestPrune.PluginTypes.AutoDetect
                        Starvation = None
                        CheckSkip = None
                        NameHungTests = false
                        Weight = 1.0
                        AlwaysClasses = [] } ])
                None
                None
                None
                None
                []

        host.RegisterHandler(tests)
        host.RegisterHandler(BuildPlugin.create "sh" buildScript [] (ProjectGraph()) [] None [] None)
        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "First.fs") ])
        waitUntil (fun () -> System.IO.File.Exists buildStarted) 5000

        let reply = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
        test <@ reply.Value.Contains("preceding build left invalid artifacts") @>
        test <@ not (System.IO.File.Exists testStarted) @>

        System.IO.File.WriteAllText(allowBuild, "ok")
        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Second.fs") ])
        waitUntil (fun () -> System.IO.File.Exists testStarted) 8000

        // A failed build with nobody already waiting must leave the idle artifact
        // resource invalid too. A later manual command is rejected without launching
        // a host; the next successful build repairs the state and drains its debt.
        System.IO.File.Delete allowBuild
        System.IO.File.Delete testStarted
        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Third.fs") ])

        waitUntil
            (fun () ->
                System.IO.File.Exists buildRuns
                && System.IO.File.ReadAllLines(buildRuns).Length = 3)
            8000

        waitUntil
            (fun () ->
                match host.GetStatus("build") with
                | Some(Failed _) -> true
                | _ -> false)
            8000

        let laterReply = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
        test <@ laterReply.Value.Contains("preceding build left invalid artifacts") @>
        test <@ not (System.IO.File.Exists testStarted) @>

        System.IO.File.WriteAllText(allowBuild, "ok")
        host.EmitFileChanged(SourceChanged [ System.IO.Path.Combine(tmpDir, "Fourth.fs") ])
        waitUntil (fun () -> System.IO.File.Exists testStarted) 8000)

/// FSHW-95. The build refused its stale output and nothing fshw watches changed afterwards:
/// the compile that settles it runs outside fshw and writes only `bin/`.
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``run-tests names a stale artifact and runs once a compile outside fshw has rebuilt it`` () =
    withTempDir "run-tests-stale-artifact" (fun tmpDir ->
        let projDir = System.IO.Path.Combine(tmpDir, "Lib")
        let outDir = System.IO.Path.Combine(projDir, "bin", "Debug", "net10.0")
        System.IO.Directory.CreateDirectory(outDir) |> ignore
        let projPath = System.IO.Path.Combine(projDir, "Lib.fsproj")
        let source = System.IO.Path.Combine(projDir, "Lib.fs")
        let dll = System.IO.Path.Combine(outDir, "Lib.dll")
        writeMinimalFsproj projPath "net10.0" [ "Lib.fs" ]
        System.IO.File.WriteAllText(source, "module Lib")
        System.IO.File.WriteAllText(dll, "before")
        let editedAt = DateTime.UtcNow.AddMinutes -1.0
        System.IO.File.SetLastWriteTimeUtc(source, editedAt)
        System.IO.File.SetLastWriteTimeUtc(dll, editedAt.AddMinutes -10.0)

        let graph = ProjectGraph()
        graph.RegisterProject(AbsProjectPath.create projPath, [ AbsFilePath.create source ], [])
        graph.RegisterProjectOutput(AbsProjectPath.create projPath, dll)

        let testStarted = System.IO.Path.Combine(tmpDir, "test-started")
        let testScript = System.IO.Path.Combine(tmpDir, "test.sh")
        System.IO.File.WriteAllText(testScript, $"touch '{testStarted}'\n")

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir

        host.RegisterHandler(
            FsHotWatch.TestPrune.TestPrunePlugin.create
                ":memory:"
                tmpDir
                (Some
                    [ { FsHotWatch.TestPrune.PluginTypes.TestConfig.Project = "ManualTests"
                        Command = "sh"
                        Args = testScript
                        Group = "default"
                        Environment = []
                        FilterTemplate = None
                        ClassJoin = " "
                        TimeoutSec = None
                        ReportVerificationFormat = FsHotWatch.TestPrune.PluginTypes.AutoDetect
                        Starvation = None
                        CheckSkip = None
                        NameHungTests = false
                        Weight = 1.0
                        AlwaysClasses = [] } ])
                None
                None
                None
                None
                []
        )

        // `true`: a build that reports success and rebuilds nothing.
        host.RegisterHandler(BuildPlugin.create "true" "" [] graph [] None [] None)
        host.EmitFileChanged(SourceChanged [ source ])
        waitForTerminalStatus host "build" 20000

        match host.GetStatus("build") with
        | Some(Failed(error, _, _)) ->
            test <@ error.Contains dll @>
            test <@ error.Contains source @>
        | other -> Assert.Fail $"the build must fail over its stale output, got %A{other}"

        let refused = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
        test <@ refused.Value.Contains dll @>
        test <@ refused.Value.Contains source @>
        test <@ not (System.IO.File.Exists testStarted) @>

        System.IO.File.WriteAllText(dll, "after")

        let ran = host.RunCommand("run-tests", [| "{}" |]) |> Async.RunSynchronously
        test <@ not (ran.Value.Contains "invalid artifacts") @>
        test <@ System.IO.File.Exists testStarted @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``queued template build preserves changes for a second project root`` () =
    withTempDir "queued-template-roots" (fun tmpDir ->
        let firstDir = System.IO.Path.Combine(tmpDir, "First")
        let secondDir = System.IO.Path.Combine(tmpDir, "Second")
        System.IO.Directory.CreateDirectory(firstDir) |> ignore
        System.IO.Directory.CreateDirectory(secondDir) |> ignore

        let firstProject = System.IO.Path.Combine(firstDir, "First.fsproj")
        let secondProject = System.IO.Path.Combine(secondDir, "Second.fsproj")
        let firstSource = System.IO.Path.Combine(firstDir, "First.fs")
        let secondSource = System.IO.Path.Combine(secondDir, "Second.fs")
        let buildLog = System.IO.Path.Combine(tmpDir, "build-roots")
        let buildScript = System.IO.Path.Combine(tmpDir, "record-build.sh")

        System.IO.File.WriteAllText(buildScript, $"printf '%%s\\n' \"$1\" >> '{buildLog}'\n")

        let graph = ProjectGraph()
        graph.RegisterProject(AbsProjectPath.create firstProject, [ AbsFilePath.create firstSource ], [])
        graph.RegisterProject(AbsProjectPath.create secondProject, [ AbsFilePath.create secondSource ], [])

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        let mutable testStarted = false

        let lifecycleRecorder: PluginHandler<unit, unit> =
            { Name = PluginName.create "queued-template-lifecycle-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | TestRunStarted _ -> testStarted <- true
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.singleton SubscribeTestRunStarted
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let tests =
            FsHotWatch.TestPrune.TestPrunePlugin.create
                ":memory:"
                tmpDir
                (Some
                    [ { FsHotWatch.TestPrune.PluginTypes.TestConfig.Project = "SlowTests"
                        Command = "sleep"
                        Args = "1"
                        Group = "default"
                        Environment = []
                        FilterTemplate = None
                        ClassJoin = " "
                        TimeoutSec = None
                        ReportVerificationFormat = FsHotWatch.TestPrune.PluginTypes.AutoDetect
                        Starvation = None
                        CheckSkip = None
                        NameHungTests = false
                        Weight = 1.0
                        AlwaysClasses = [] } ])
                None
                None
                None
                None
                []

        let template = $"sh {buildScript} {{project}}"

        let build =
            BuildPlugin.create "false" "fallback-must-not-run" [] graph [] (Some template) [] None

        host.RegisterHandler(lifecycleRecorder)
        host.RegisterHandler(tests)
        host.RegisterHandler(build)

        let testTask = host.RunCommand("run-tests", [| "{}" |]) |> Async.StartAsTask
        Assert.True(waitUntilTrue (fun () -> testStarted) 5000, "the test host must start")

        host.EmitFileChanged(SourceChanged [ firstSource ])
        host.EmitFileChanged(SourceChanged [ secondSource ])
        testTask.GetAwaiter().GetResult() |> ignore

        // Every build owed by those changes is owned work until its result is folded, so
        // host rest is the barrier: no build can still be pending once it holds.
        Assert.True(waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 15000, "the host must come to rest")

        let builtRoots = System.IO.File.ReadAllLines(buildLog) |> Set.ofArray
        test <@ builtRoots = Set.ofList [ firstProject; secondProject ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build-status command returns passed true after successful build`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" HangWaitMs

    waitForQuiescent host HangWaitMs

    let result = host.RunCommand("build-status", [||]) |> Async.RunSynchronously
    test <@ result.IsSome @>
    let doc = JsonDocument.Parse(result.Value)
    Assert.Equal("passed", doc.RootElement.GetProperty("status").GetString())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build-status command returns failed after failed build`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler = BuildPlugin.create "false" "" [] (ProjectGraph()) [] None [] None
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" HangWaitMs

    waitForQuiescent host HangWaitMs

    let result = host.RunCommand("build-status", [||]) |> Async.RunSynchronously
    test <@ result.IsSome @>
    let doc = JsonDocument.Parse(result.Value)
    Assert.Equal("failed", doc.RootElement.GetProperty("status").GetString())

// ``build plugin honors timeoutSec and records TimedOut outcome`` moved to
// FsHotWatch.IntegrationTests/PluginTimeoutTests.fs (coverage-deterministic; rationale there).

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build plugin reports Failed status on failed build`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler = BuildPlugin.create "false" "" [] (ProjectGraph()) [] None [] None
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" 5000

    let status = host.GetStatus("build")
    test <@ status.IsSome @>

    test
        <@
            match status.Value with
            | Failed _ -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build plugin emits BuildFailed on failed build`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let handler = BuildPlugin.create "false" "" [] (ProjectGraph()) [] None [] None
    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> (getBuild ()).IsSome) 12000

    test
        <@
            match getBuild () with
            | Some(BuildFailed _) -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build plugin reports errors on failed build`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler = BuildPlugin.create "false" "" [] (ProjectGraph()) [] None [] None
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" 5000

    test <@ host.HasFailingReasons(warningsAreFailures = true) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build plugin handles exception from runProcess`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        BuildPlugin.create "this-command-does-not-exist-xyz" "" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(handler)
    let terminal = beginAwaitTerminal host "build"

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    test <@ terminal.Wait HangWaitMs @>
    let status = terminal.Result

    test
        <@
            match status with
            | Failed _ -> true
            | _ -> false
        @>

    test <@ host.HasFailingReasons(warningsAreFailures = true) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build plugin ignores SolutionChanged events`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SolutionChanged)

    // The event was handled and started no build — witnessed by its commit, not by a
    // wait expiring.
    waitForHandled host 1L 10000

    test <@ getBuild () = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build plugin triggers on ProjectChanged`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(ProjectChanged [ "src/Lib.fsproj" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``test-file-only change runs a real build (re-emits the DLL) — does not trust BatchChecked as freshness`` () =
    // Stale-binary false green: FCS's in-memory BatchChecked proves the .fs type-checks but
    // does NOT emit the runnable DLL for an xUnit v3 standalone-exe project. The old "skip
    // build, wait for BatchChecked, emit BuildSucceeded" path skipped MSBuild, so
    // `dotnet run --no-build` executed the STALE DLL.
    //
    // Pinned via a build command that FAILS (`false`): a built test-file change runs it and
    // reports BuildFailed, whereas a skipped build never invokes it and reports
    // BuildSucceeded off the BatchChecked signal alone.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/tests/MyTests/MyTests.fsproj",
        [ AbsFilePath.create "/tmp/tests/MyTests/Tests.fs" ],
        []
    )

    let handler = BuildPlugin.create "false" "" [] graph [ "MyTests" ] None [] None
    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/tests/MyTests/Tests.fs" ])

    // `false` terminates in ms; the wait is bounded well under the Fact timeout so that
    // under the bug — where the plugin parks in the skip-wait forever — the assertion below
    // still fires.
    waitForTerminalStatus host "build" 8000
    waitUntil (fun () -> (getBuild ()).IsSome) 4000

    test
        <@
            match getBuild () with
            | Some(BuildFailed _) -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``test-file-only change builds and succeeds without waiting on BatchChecked`` () =
    // No BatchChecked is emitted, yet BuildSucceeded still fires: the build is no longer
    // parked waiting on the FCS cohort signal, so the on-disk test DLL is re-emitted before
    // test-prune runs it `--no-build` (see ADR-012).
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/tests/MyTests/MyTests.fsproj",
        [ AbsFilePath.create "/tmp/tests/MyTests/Tests.fs" ],
        []
    )

    let handler =
        BuildPlugin.create "echo" "rebuilt" [] graph [ "MyTests" ] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/tests/MyTests/Tests.fs" ])

    waitForTerminalStatus host "build" 8000
    waitUntil (fun () -> (getBuild ()).IsSome) 4000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build uses template for affected project`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/src/MyLib/MyLib.fsproj",
        [ AbsFilePath.create "/tmp/src/MyLib/Lib.fs" ],
        []
    )

    let handler =
        BuildPlugin.create "false" "should-not-run" [] graph [] (Some "echo {project}") [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/src/MyLib/Lib.fs" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build falls back to original command when no template`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/src/MyLib/MyLib.fsproj",
        [ AbsFilePath.create "/tmp/src/MyLib/Lib.fs" ],
        []
    )

    let handler = BuildPlugin.create "echo" "fallback-build" [] graph [] None [] None
    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/src/MyLib/Lib.fs" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build falls back when file not in graph`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    let handler =
        BuildPlugin.create "echo" "fallback-for-unknown" [] graph [] (Some "false {project}") [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/src/Unknown/File.fs" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ProjectChanged always uses fallback command`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    let handler =
        BuildPlugin.create "echo" "fallback ok" [] graph [] (Some "false {project}") [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(ProjectChanged [ "src/Lib.fsproj" ])

    waitForTerminalStatus host "build" 5000

    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

// --- dependsOn tests ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build with dependsOn buffers FileChanged until dependency satisfied`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [ "setup" ] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    // The FileChanged was handled and buffered — witnessed by its commit, not by a wait
    // expiring.
    waitForHandled host 1L 10000
    test <@ getBuild () = None @>

    host.EmitCommandCompleted(
        { Name = "setup"
          Outcome = CommandSucceeded "ok" }
    )

    waitForTerminalStatus host "build" 5000
    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build with dependsOn proceeds immediately when deps already satisfied`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [ "setup" ] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitCommandCompleted(
        { Name = "setup"
          Outcome = CommandSucceeded "ok" }
    )

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" 5000
    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build with dependsOn reports Failed when dependency fails`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [ "setup" ] None

    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    host.EmitCommandCompleted(
        { Name = "setup"
          Outcome = CommandFailed "error" }
    )

    waitForTerminalStatus host "build" 5000

    let status = host.GetStatus("build")
    test <@ status.IsSome @>

    test
        <@
            match status.Value with
            | Failed(msg, _, _) -> msg.Contains("dependency failed: setup")
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build with empty dependsOn works normally`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    waitForTerminalStatus host "build" 5000
    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build with multiple dependsOn waits for all`` () =
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [ "setup"; "codegen" ] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    host.EmitCommandCompleted(
        { Name = "setup"
          Outcome = CommandSucceeded "ok" }
    )

    // Both events were handled and the build is still buffered on `codegen`.
    waitForHandled host 2L 10000
    test <@ getBuild () = None @>

    host.EmitCommandCompleted(
        { Name = "codegen"
          Outcome = CommandSucceeded "ok" }
    )

    waitForTerminalStatus host "build" 5000
    waitUntil (fun () -> (getBuild ()).IsSome) 12000
    test <@ getBuild () = Some BuildSucceeded @>

// --- BuildPlugin cache key behaviour ---

[<Fact(Timeout = 15000)>]
let ``BuildPlugin cache key is provided regardless of getCommitId`` () =
    let h1 = BuildPlugin.create "echo" "ok" [] (ProjectGraph()) [] None [] None
    let h2 = BuildPlugin.create "echo" "ok" [] (ProjectGraph()) [] None [] None
    test <@ h1.CacheKey.IsSome @>
    test <@ h2.CacheKey.IsSome @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``regression: BuildPlugin writes a cache entry on terminal Custom BuildDone`` () =
    // `applyBuildOutcome` used to emit from inside the fire-and-forget async, so the
    // framework's per-event cache-write window for FileChanged saw only "Running" and the
    // Custom BuildDone window had nothing left to capture. The captured operations now live
    // in the Custom BuildDone handler, which runs synchronously.
    let cache = FsHotWatch.TaskCache.InMemoryTaskCache()
    let cacheIface = cache :> FsHotWatch.TaskCache.ITaskCache
    let host = PluginHost(Unchecked.defaultof<_>, "/tmp", taskCache = cacheIface)

    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])
    waitForTerminalStatus host "build" 5000

    let key: FsHotWatch.TaskCache.CompositeKey = { Plugin = "build"; File = None }

    let cacheKeyFn = handler.CacheKey.Value handler.Init
    // The lookup happens at FileChanged time in production, and the entry is stored under
    // the same merkle key from either site — they share the input set.
    let computedKey = cacheKeyFn (FileChanged(SourceChanged [ "src/Lib.fs" ]))
    test <@ computedKey.IsSome @>

    // `cache.Set` runs AFTER the handler's Update returns, whereas `waitForTerminalStatus`
    // observes the status reported *inside* it, so the entry can lag the status by a
    // scheduling quantum under load. Poll rather than read once.
    waitUntil (fun () -> (cacheIface.TryGet key computedKey.Value).IsSome) 5000
    let result = cacheIface.TryGet key computedKey.Value
    test <@ result.IsSome @>
    // The captured BuildCompleted is what cache replay re-fires to TestPrune and Coverage.
    test <@ not result.Value.EmittedEvents.IsEmpty @>

/// A key for a `BuildDone` a test posts itself, standing for the one a launch would have read.
let private launchedUnder = Some(ContentHash.create "launched")

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``a build is stored under the inputs it was launched with, not the tree it left behind`` (template: bool) =
    withTempDir "build-launch-key" (fun tmpDir ->
        let source = System.IO.Path.Combine(tmpDir, "Lib.fs")
        let project = System.IO.Path.Combine(tmpDir, "Lib.fsproj")
        System.IO.File.WriteAllText(source, "let x = 1\n")
        System.IO.File.WriteAllText(project, "<Project />")

        // Reads the source, as the compiler would, then an edit lands before the build ends.
        let script = System.IO.Path.Combine(tmpDir, "build.sh")
        System.IO.File.WriteAllText(script, $"cat '%s{source}'\necho 'let x = 2' > '%s{source}'\n")

        let graph = ProjectGraph()
        graph.RegisterProject(AbsProjectPath.create project, [ AbsFilePath.create source ], [])
        let command, args = if template then "unused", "" else "sh", script

        let keyOfTree () =
            computeBuildCacheKey command args [] (BuildInputsHasher(graph).Compute())

        let launched = keyOfTree ()

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        let host = PluginHost(Unchecked.defaultof<_>, tmpDir, taskCache = cache)

        host.RegisterHandler(
            BuildPlugin.create command args [] graph [] (if template then Some $"sh %s{script}" else None) [] None
        )

        host.EmitFileChanged(SourceChanged [ source ])
        waitForTerminalStatus host "build" HangWaitMs
        waitForQuiescent host HangWaitMs

        let build: FsHotWatch.TaskCache.CompositeKey = { Plugin = "build"; File = None }
        let left = keyOfTree ()
        test <@ left <> launched @>
        test <@ (cache.TryGet build launched).IsSome @>
        test <@ cache.TryGet build left = None @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a compile item the build generates is not in the build key`` () =
    // Written by the build itself, it would move the key between the launch and the next lookup.
    withTempDir "build-generated-item" (fun tmpDir ->
        let project = System.IO.Path.Combine(tmpDir, "Lib.fsproj")

        let generated =
            System.IO.Path.Combine(tmpDir, "obj", "Debug", "Lib.AssemblyInfo.fs")

        let source = System.IO.Path.Combine(tmpDir, "Lib.fs")
        System.IO.File.WriteAllText(project, "<Project />")
        System.IO.File.WriteAllText(source, "let x = 1\n")
        let graph = ProjectGraph()

        graph.RegisterProject(
            AbsProjectPath.create project,
            [ AbsFilePath.create generated; AbsFilePath.create source ],
            []
        )

        let hasher = BuildInputsHasher(graph)
        let before = hasher.Compute()

        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName generated)
        |> ignore

        System.IO.File.WriteAllText(generated, "module AssemblyInfo\n")
        test <@ hasher.Compute() = before @>
        System.IO.File.WriteAllText(source, "let x = 2\n")
        test <@ hasher.Compute() <> before @>)

// Drive a real build through the host so the plugin's cold-start guard flips before the
// cache key is inspected.
let private warmedHandler (command: string) (args: string) (dependsOn: string list) =
    let host = PluginHost(Unchecked.defaultof<_>, "/tmp")

    let handler =
        BuildPlugin.create command args [] (ProjectGraph()) [] None dependsOn None

    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])
    waitForTerminalStatus host "build" 5000
    handler

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildPlugin cache key matches between FileChanged and Custom BuildDone`` () =
    // The result is stored from the synchronous Custom BuildDone handler and looked up from
    // a later FileChanged, so both must compute identical keys for the cache to hit.
    let handler = warmedHandler "echo" "ok" []

    let cacheKeyFn = handler.CacheKey.Value handler.Init
    let fileEvt = FileChanged(SourceChanged [ "/tmp/Foo.fs" ])

    let buildDoneEvt =
        Custom(BuildDone(BuildPassed("x", None), [], System.TimeSpan.Zero, cacheKeyFn fileEvt))

    let fileKey = cacheKeyFn fileEvt
    let doneKey = cacheKeyFn buildDoneEvt
    test <@ fileKey.IsSome @>
    test <@ fileKey = doneKey @>

[<Fact(Timeout = 15000)>]
let ``BuildPlugin test lifecycle events cannot read or replay the build cache`` () =
    // These events are subscribed so Update can defer source changes while a test host
    // owns the output DLLs. They are not build triggers. Giving either event the build
    // merkle key lets the framework replay CachedBuildCompleted, which starts another
    // test run and feeds the same lifecycle event back into this plugin forever.
    let handler = BuildPlugin.create "echo" "ok" [] (ProjectGraph()) [] None [] None

    let cacheKey = handler.CacheKey.Value handler.Init
    let runId = Guid.NewGuid()

    let started: TestRunStarted =
        { RunId = runId
          StartedAt = DateTime.UtcNow
          Origin = TestRunOrigin.Launched }

    let completed: TestRunCompleted =
        { RunId = runId
          TotalElapsed = TimeSpan.Zero
          Outcome = Normal
          Results = Map.empty
          Verification = NoProjectsSelected }

    test <@ cacheKey (TestRunStarted started) = None @>
    test <@ cacheKey (TestRunCompleted completed) = None @>

[<Fact(Timeout = 15000)>]
let ``BuildPlugin cache reads are limited to genuine build-trigger events`` () =
    let handler =
        BuildPlugin.create "echo" "ok" [] (ProjectGraph()) [] None [ "codegen" ] None

    let cacheKey = handler.CacheKey.Value handler.Init

    let command name outcome =
        CommandCompleted { Name = name; Outcome = outcome }

    let fileChangedKey = cacheKey (FileChanged(SourceChanged [ "Source.fs" ]))
    let dependencyKey = cacheKey (command "codegen" (CommandSucceeded "ok"))
    let failedDependencyKey = cacheKey (command "codegen" (CommandFailed "failed"))
    let unrelatedKey = cacheKey (command "unrelated" (CommandSucceeded "ok"))

    test <@ fileChangedKey.IsSome @>
    test <@ dependencyKey.IsSome @>
    test <@ failedDependencyKey = None @>
    test <@ unrelatedKey = None @>

    let stored =
        cacheKey (Custom(BuildDone(BuildPassed("ok", None), [], TimeSpan.Zero, fileChangedKey)))

    test <@ stored.IsSome @>

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``cached build lifecycle still defers one source change until the test run completes`` () =
    withTempDir "build-cache-test-lifecycle" (fun tmpDir ->
        let source = System.IO.Path.Combine(tmpDir, "Source.fs")
        let buildCount = System.IO.Path.Combine(tmpDir, "build-count")
        let script = System.IO.Path.Combine(tmpDir, "build.sh")
        System.IO.File.WriteAllText(source, "module Source")
        System.IO.File.WriteAllText(script, $"printf 'x\\n' >> '{buildCount}'\n")

        let cache = FsHotWatch.TaskCache.InMemoryTaskCache()

        let host =
            PluginHost(Unchecked.defaultof<_>, tmpDir, taskCache = (cache :> FsHotWatch.TaskCache.ITaskCache))

        let mutable completedBuilds = 0

        let recorder: PluginHandler<unit, unit> =
            { Name = PluginName.create "cached-build-lifecycle-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BuildCompleted _ -> System.Threading.Interlocked.Increment(&completedBuilds) |> ignore
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.singleton SubscribeBuildCompleted
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let build = BuildPlugin.create "sh" script [] (ProjectGraph()) [] None [] None
        host.RegisterHandler(recorder)
        host.RegisterHandler(build)

        // Warm a real successful build and its CachedBuildCompleted entry.
        host.EmitFileChanged(SourceChanged [ source ])
        waitUntil (fun () -> System.IO.File.Exists buildCount) 5000
        waitUntil (fun () -> completedBuilds = 1) 5000

        let runId = Guid.NewGuid()

        host.EmitTestRunStarted(
            { RunId = runId
              StartedAt = DateTime.UtcNow
              Origin = TestRunOrigin.Launched }
        )

        // The lifecycle start must reach Update, and the cached FileChanged must
        // likewise reach Update so it is owed rather than replayed or executed.
        host.EmitFileChanged(SourceChanged [ source ])
        System.Threading.Thread.Sleep 250
        test <@ System.IO.File.ReadAllLines(buildCount).Length = 1 @>
        test <@ completedBuilds = 1 @>

        host.EmitTestRunCompleted(
            { RunId = runId
              TotalElapsed = TimeSpan.Zero
              Outcome = Normal
              Results = Map.empty
              Verification = NoProjectsSelected }
        )

        // Completion drains the single owed change as one real build, and the host
        // returns to a stable terminal state instead of replaying another lifecycle.
        waitUntil (fun () -> System.IO.File.ReadAllLines(buildCount).Length = 2) 5000
        waitUntil (fun () -> completedBuilds = 2) 5000
        waitForTerminalStatus host "build" 5000)

[<Fact(Timeout = 15000)>]
let ``BuildPlugin does not subscribe to BatchChecked`` () =
    // Every source change (test files included) drives a real build, so there is no
    // test-only-skip phase waiting on the FCS cohort signal. TestPrune still owns its
    // BatchChecked subscription (the AffectedTests seal); the build plugin must not, or a
    // test-only edit could be sealed without re-emitting the DLL.
    let handler = BuildPlugin.create "echo" "ok" [] (ProjectGraph()) [] None [] None
    test <@ not (handler.Subscriptions.Contains(SubscribeBatchChecked)) @>

[<Fact(Timeout = 15000)>]
let ``BuildPlugin cache key reflects build command`` () =
    // Tests the pure merkle directly, bypassing the cold-start guard.
    let inputs = "stub-inputs-hash"
    let k1 = BuildPlugin.computeBuildCacheKey "dotnet" "build" [] inputs
    let k2 = BuildPlugin.computeBuildCacheKey "dotnet" "test" [] inputs
    test <@ k1 <> k2 @>

[<Fact(Timeout = 15000)>]
let ``BuildPlugin cache key reflects dependsOn ordering and content`` () =
    let inputs = "stub-inputs-hash"
    let k1 = BuildPlugin.computeBuildCacheKey "dotnet" "build" [ "a"; "b" ] inputs
    let k2 = BuildPlugin.computeBuildCacheKey "dotnet" "build" [ "b"; "a" ] inputs
    let k3 = BuildPlugin.computeBuildCacheKey "dotnet" "build" [ "a"; "c" ] inputs
    test <@ k1 = k2 @> // sorted internally
    test <@ k1 <> k3 @>

// --- BuildInputsHasher (extracted via internal visibility for testability) ---

let private stubGraph (sources: string list) (projects: string list) =
    { new IProjectGraphReader with
        member _.GetProjectForFile _ = None
        member _.GetProjectsForFile _ = []
        member _.GetSourceFiles _ = []
        member _.GetDependents _ = []
        member _.GetAffectedProjects _ = []

        member _.GetAllProjects() =
            projects |> List.map AbsProjectPath.create

        member _.GetAllFiles() = sources |> List.map AbsFilePath.create
        member _.GetTargetFramework _ = None
        member _.GetCanonicalDllPath _ = None
        member _.GetNewestSource _ = None }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher produces stable hash for unchanged files`` () =
    withTempDir "binhasher-stable" (fun tmpDir ->
        let f1 = System.IO.Path.Combine(tmpDir, "A.fs")
        let f2 = System.IO.Path.Combine(tmpDir, "B.fs")
        System.IO.File.WriteAllText(f1, "let a = 1")
        System.IO.File.WriteAllText(f2, "let b = 2")

        let graph = stubGraph [ f1; f2 ] []
        let h = BuildInputsHasher(graph)
        test <@ h.Compute() = h.Compute() @>)

[<WallClock("timestamp granularity: the sleep makes a later write's mtime or clock reading differ from an earlier one, which the test needs; the assertion is on content or ordering, never on a duration")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher hash differs when a source file's content changes`` () =
    withTempDir "binhasher-content" (fun tmpDir ->
        let f1 = System.IO.Path.Combine(tmpDir, "A.fs")
        System.IO.File.WriteAllText(f1, "let a = 1")

        let graph = stubGraph [ f1 ] []
        let h = BuildInputsHasher(graph)
        let before = h.Compute()
        // Advance the mtime so this is not also a same-mtime case.
        System.Threading.Thread.Sleep(50)
        System.IO.File.WriteAllText(f1, "let a = 2")
        test <@ before <> h.Compute() @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher hash differs when files are added or removed`` () =
    withTempDir "binhasher-fileset" (fun tmpDir ->
        let f1 = System.IO.Path.Combine(tmpDir, "A.fs")
        let f2 = System.IO.Path.Combine(tmpDir, "B.fs")
        System.IO.File.WriteAllText(f1, "let a = 1")
        System.IO.File.WriteAllText(f2, "let b = 2")

        let oneFile = BuildInputsHasher(stubGraph [ f1 ] []).Compute()
        let twoFiles = BuildInputsHasher(stubGraph [ f1; f2 ] []).Compute()
        test <@ oneFile <> twoFiles @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher returns 'missing' sentinel for non-existent file`` () =
    withTempDir "binhasher-missing" (fun tmpDir ->
        let exists = System.IO.Path.Combine(tmpDir, "A.fs")
        let missing = System.IO.Path.Combine(tmpDir, "MissingNeverWritten.fs")
        System.IO.File.WriteAllText(exists, "let a = 1")

        // No exception, and the merkle distinguishes a file-set with a missing entry from
        // one without it — the old read-error swallow collapsed keys to (path, 0L).
        let withMissing = BuildInputsHasher(stubGraph [ exists; missing ] []).Compute()
        let onlyExists = BuildInputsHasher(stubGraph [ exists ] []).Compute()
        test <@ not (System.String.IsNullOrEmpty(withMissing)) @>
        test <@ withMissing <> onlyExists @>)

// ---------------------------------------------------------------------------
// CASE 2 — a cached build may not hide a compile item it never saw.
//
// The incident: a new test file plus its `<Compile Include=…>` was reported as
// `build ok — built 21 projects (cached)` while `[fcs]` reported the new module as
// undefined. The FCS error was REAL. The build had never compiled the change, and
// `test-rerun` "passing" was running against stale DLLs.
//
// AC1 asks for a test per case and case 2 had none: the landed fix declared it already
// closed by the build plugin's project-file merkle. Half of that is true, and the two
// tests below say WHICH half.
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``case 2: a compile item added to a PROJECT FILE moves the build merkle`` () =
    // The half that was already closed. A project file is an input to the merkle, so its
    // content moving moves the key by construction — but "by construction" is a claim
    // about code that can be edited, and this is the case that was reported.
    withTempDir "case2-fsproj" (fun root ->
        let proj = System.IO.Path.Combine(root, "Thing.fsproj")

        System.IO.File.WriteAllText(proj, "<Project><ItemGroup><Compile Include=\"A.fs\" /></ItemGroup></Project>")

        let source = System.IO.Path.Combine(root, "A.fs")
        System.IO.File.WriteAllText(source, "let a = 1")

        let hasher = BuildInputsHasher(stubGraph [ source ] [ proj ])
        let before = hasher.Compute()

        // THE POSITIVE CONTROL, and it comes first on purpose: prove the merkle is STABLE
        // on an untouched tree before proving it MOVES, or "it changed" is just noise.
        test <@ hasher.Compute() = before @>

        System.IO.File.WriteAllText(
            proj,
            "<Project><ItemGroup><Compile Include=\"A.fs\" /><Compile Include=\"New.fs\" /></ItemGroup></Project>"
        )

        test <@ hasher.Compute() <> before @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``case 2: a compile item added to Directory.Build.props moves the build merkle`` () =
    // The half that was NOT closed, and it is the same defect through a wider door.
    //
    // MSBuild's implicit imports are inputs to every project beneath them, and they are
    // neither compile items (so not in `GetAllFiles`) nor projects (so not in
    // `GetAllProjects`) — so before this change they were in NEITHER list the merkle
    // hashed. A `<Compile Include=…>` added there adds a file to the WHOLE REPO while the
    // key stays byte-identical: `built N projects (cached)`, nothing compiled, and the
    // FCS error beside it is real. That is case 2 exactly.
    //
    // RED before the fix: `after = before`, the two merkles byte-identical.
    withTempDir "case2-props" (fun root ->
        let projDir = System.IO.Path.Combine(root, "src")
        System.IO.Directory.CreateDirectory projDir |> ignore
        let proj = System.IO.Path.Combine(projDir, "Thing.fsproj")
        System.IO.File.WriteAllText(proj, "<Project />")

        let source = System.IO.Path.Combine(projDir, "A.fs")
        System.IO.File.WriteAllText(source, "let a = 1")

        let props = System.IO.Path.Combine(root, "Directory.Build.props")
        System.IO.File.WriteAllText(props, "<Project />")

        let hasher = BuildInputsHasher(stubGraph [ source ] [ proj ])
        let before = hasher.Compute()
        test <@ hasher.Compute() = before @>

        System.IO.File.WriteAllText(
            props,
            "<Project><ItemGroup><Compile Include=\"Generated.fs\" /></ItemGroup></Project>"
        )

        test <@ hasher.Compute() <> before @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``case 2: Directory.Build.targets and Directory.Packages.props move it too`` () =
    // The other two implicit imports, each on its own so a list that grew only one entry
    // cannot pass. `Directory.Build.targets` is the one that matters most here: it is
    // imported AFTER the project body, so it is where a generated-source item most often
    // lives.
    withTempDir "case2-imports" (fun root ->
        let projDir = System.IO.Path.Combine(root, "src")
        System.IO.Directory.CreateDirectory projDir |> ignore
        let proj = System.IO.Path.Combine(projDir, "Thing.fsproj")
        System.IO.File.WriteAllText(proj, "<Project />")

        let hasher = BuildInputsHasher(stubGraph [] [ proj ])

        for name in [ "Directory.Build.targets"; "Directory.Packages.props" ] do
            let before = hasher.Compute()
            let path = System.IO.Path.Combine(root, name)
            System.IO.File.WriteAllText(path, "<Project />")
            let added = hasher.Compute()
            test <@ added <> before @>

            System.IO.File.WriteAllText(path, "<Project><ItemGroup><Compile Include=\"G.fs\" /></ItemGroup></Project>")
            test <@ hasher.Compute() <> added @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``case 2: an unrelated file beside the implicit imports does NOT move it`` () =
    // THE FLOOR. The three tests above would all pass against a hasher that simply
    // re-read the whole directory tree — and such a hasher would invalidate every build
    // on every keystroke in any file anywhere, which is the failure that gets a cache key
    // reverted. The merkle must move for the STRUCTURE and stay still for everything else.
    withTempDir "case2-floor" (fun root ->
        let projDir = System.IO.Path.Combine(root, "src")
        System.IO.Directory.CreateDirectory projDir |> ignore
        let proj = System.IO.Path.Combine(projDir, "Thing.fsproj")
        System.IO.File.WriteAllText(proj, "<Project />")

        let hasher = BuildInputsHasher(stubGraph [] [ proj ])
        let before = hasher.Compute()

        System.IO.File.WriteAllText(System.IO.Path.Combine(root, "README.md"), "# not an MSBuild import")
        System.IO.File.WriteAllText(System.IO.Path.Combine(root, "Directory.Build.props.bak"), "<Project />")
        test <@ hasher.Compute() = before @>

        // The control for THAT absence: the same hasher, the same tree, one real implicit
        // import — and it moves. An "it did not move" assertion over a hasher that can
        // never move is worth nothing, which is the whole bug class this control guards against.
        System.IO.File.WriteAllText(System.IO.Path.Combine(root, "Directory.Build.props"), "<Project />")
        test <@ hasher.Compute() <> before @>)

/// A project at `src/App/App.fsproj` holding `project`, with `files` beside it in the
/// repository: whether an edit to `edited` moves the build key.
let private editMovesTheKey (project: string) (files: (string * string) list) (edited: string) =
    withTempDir "build-declared-input" (fun root ->
        let write (path: string) (text: string) =
            let full = System.IO.Path.Combine(root, path)

            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName full)
            |> ignore

            System.IO.File.WriteAllText(full, text)

        write "src/App/App.fsproj" project
        files |> List.iter (fun (path, text) -> write path text)
        let proj = System.IO.Path.Combine(root, "src", "App", "App.fsproj")
        let hasher = BuildInputsHasher(stubGraph [] [ proj ])
        let before = hasher.Compute()
        test <@ hasher.Compute() = before @>
        // Appended, so an edited props file stays the XML it was.
        write edited (System.IO.File.ReadAllText(System.IO.Path.Combine(root, edited)) + "\n")
        hasher.Compute() <> before)

let private itemGroup (items: string) =
    $"<Project><ItemGroup>%s{items}</ItemGroup></Project>"

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("EmbeddedResource", "data/a.sql", "src/App/data/a.sql")>]
[<InlineData("Content", "a.txt;b.txt", "src/App/b.txt")>]
[<InlineData("None", "..\\shared\\c.json", "src/shared/c.json")>]
[<InlineData("EmbeddedResource", "data/*.sql", "src/App/data/a.sql")>]
[<InlineData("Content", "wwwroot/**", "src/App/wwwroot/css/site.css")>]
[<InlineData("None", "$(MSBuildProjectDirectory)/d.txt", "src/App/d.txt")>]
[<InlineData("None", "$(Unknown)/e.txt", "src/App/e.txt")>]
let ``the build key moves when a file an item names changes`` (item: string) (include': string) (file: string) =
    test <@ editMovesTheKey (itemGroup $"<%s{item} Include=\"%s{include'}\" />") [ file, "one" ] file @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("data/other.txt")>]
[<InlineData("data/deep/a.sql")>]
[<InlineData("bin/data/a.sql")>]
let ``the build key ignores a file no item names, and build output`` (file: string) =
    let project =
        itemGroup "<EmbeddedResource Include=\"data/*.sql\" /><None Include=\"bin/data/a.sql\" />"

    let path = "src/App/" + file
    test <@ not (editMovesTheKey project [ path, "one" ] path) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the build key moves with the items an SDK includes by default`` () =
    let library = "<Project Sdk=\"Microsoft.NET.Sdk\" />"
    let web = "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />"
    let resx, settings = "src/App/Text.resx", "src/App/appsettings.json"
    test <@ editMovesTheKey library [ resx, "<root />" ] resx @>
    test <@ editMovesTheKey web [ settings, "{}" ] settings @>
    // The control: a library's SDK includes no JSON.
    test <@ not (editMovesTheKey library [ settings, "{}" ] settings) @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("../../build/common.props")>]
[<InlineData("..\\..\\build\\common.props")>]
[<InlineData("$(MSBuildThisFileDirectory)../../build/common.props")>]
[<InlineData("../../build/*.props")>]
[<InlineData("$(RepoRoot)build/common.props")>]
[<InlineData("$(BuildDir)/common.props")>]
[<InlineData("$([MSBuild]::GetDirectoryNameOfFileAbove($(MSBuildThisFileDirectory), 'build/common.props'))/build/common.props")>]
let ``the build key moves when a file the project imports changes`` (import: string) =
    let common = "build/common.props"

    let files =
        [ common, "<Project />"
          "Directory.Build.props",
          "<Project><PropertyGroup><BuildDir>$(MSBuildThisFileDirectory)build</BuildDir></PropertyGroup></Project>" ]

    test <@ editMovesTheKey $"<Project><Import Project=\"%s{import}\" /></Project>" files common @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the build key moves with an import's own imports and with the items they declare`` () =
    let files =
        [ "build/a.props", "<Project><Import Project=\"b.props\" /></Project>"
          // An item's path is relative to the project, whichever file declares it.
          "build/b.props", itemGroup "<None Include=\"notes.txt\" />"
          "src/App/notes.txt", "one" ]

    let project = "<Project><Import Project=\"../../build/a.props\" /></Project>"
    test <@ editMovesTheKey project files "build/b.props" @>
    test <@ editMovesTheKey project files "src/App/notes.txt" @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))")>]
[<InlineData("../Directory.Build.props")>]
let ``the build key moves with an outer Directory.Build.props the nearest one imports`` (import: string) =
    let files =
        [ "src/Directory.Build.props", $"<Project><Import Project=\"%s{import}\" /></Project>"
          "Directory.Build.props", "<Project />" ]

    test <@ editMovesTheKey "<Project />" files "Directory.Build.props" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the build key ignores an outer Directory.Build.props nothing imports`` () =
    let files =
        [ "src/Directory.Build.props", "<Project />"
          "Directory.Build.props", "<Project />" ]

    test <@ not (editMovesTheKey "<Project />" files "Directory.Build.props") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the build key follows every value a conditional property may have, and the last of a plain one`` () =
    let project (group: string) =
        $"<Project><PropertyGroup>%s{group}</PropertyGroup><Import Project=\"$(Dir)/x.props\" /></Project>"

    let files =
        [ "src/App/one/x.props", "<Project />"; "src/App/two/x.props", "<Project />" ]

    let conditional =
        project "<Dir>one</Dir><Dir Condition=\"'$(Other)' == ''\">two</Dir>"

    test <@ editMovesTheKey conditional files "src/App/one/x.props" @>
    test <@ editMovesTheKey conditional files "src/App/two/x.props" @>

    let replaced = project "<Dir>one</Dir><Dir>two</Dir>"
    test <@ not (editMovesTheKey replaced files "src/App/one/x.props") @>
    test <@ editMovesTheKey replaced files "src/App/two/x.props" @>

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("<Project><Sdk Name=\"Microsoft.NET.Sdk.Web\" /></Project>")>]
[<InlineData("<Project><Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk.Web/10.0.0\" /></Project>")>]
let ``an SDK named by an element adds its default items to the build key`` (project: string) =
    test <@ editMovesTheKey project [ "src/App/appsettings.json", "{}" ] "src/App/appsettings.json" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an item that names another item reads the files where that one is declared`` () =
    let project =
        itemGroup "<Script Include=\"run.sql\" /><EmbeddedResource Include=\"@(Script)\" />"

    test <@ editMovesTheKey project [ "src/App/run.sql", "one" ] "src/App/run.sql" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``imports that name each other, and a project that is not XML, still give a key`` () =
    let files =
        [ "build/a.props", "<Project><Import Project=\"b.props\" /></Project>"
          "build/b.props", "<Project><Import Project=\"a.props\" /></Project>" ]

    test <@ editMovesTheKey "<Project><Import Project=\"../../build/a.props\" /></Project>" files "build/b.props" @>
    test <@ editMovesTheKey "<Project" [] "src/App/App.fsproj" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher distinct missing paths produce distinct merkles`` () =
    // The "missing" sentinel must still be combined with the path, or two different missing
    // files collapse to one merkle entry — the silent under-build the old swallow caused.
    withTempDir "binhasher-missing-distinct" (fun tmpDir ->
        let m1 = System.IO.Path.Combine(tmpDir, "M1.fs")
        let m2 = System.IO.Path.Combine(tmpDir, "M2.fs")
        let h1 = BuildInputsHasher(stubGraph [ m1 ] []).Compute()
        let h2 = BuildInputsHasher(stubGraph [ m2 ] []).Compute()
        test <@ h1 <> h2 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher propagates IOException from unreadable file`` () =
    // chmod 000 makes ReadAllText throw UnauthorizedAccessException, which must propagate
    // rather than be swallowed as a "read-error" cache entry that poisons the merkle.
    withTempDir "binhasher-unreadable" (fun tmpDir ->
        let f = System.IO.Path.Combine(tmpDir, "Locked.fs")
        System.IO.File.WriteAllText(f, "let a = 1")

        let canSimulate =
            try
                System.IO.File.SetUnixFileMode(f, System.IO.UnixFileMode.None)

                try
                    System.IO.File.ReadAllText f |> ignore
                    false // running as root or filesystem ignores perms
                with _ ->
                    true
            with _ ->
                false

        if canSimulate then
            try
                let h = BuildInputsHasher(stubGraph [ f ] [])

                let raised =
                    try
                        h.Compute() |> ignore
                        false
                    with
                    | :? System.UnauthorizedAccessException
                    | :? System.IO.IOException -> true

                test <@ raised @>
            finally
                // restore perms so the temp-dir cleanup can delete the file
                try
                    System.IO.File.SetUnixFileMode(
                        f,
                        System.IO.UnixFileMode.UserRead ||| System.IO.UnixFileMode.UserWrite
                    )
                with _ ->
                    ())

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher merkle is stable across repeat computes when content is unchanged`` () =
    // The trap: this once asserted that mutating content while PRESERVING mtime returns the
    // same merkle, which enshrined the FS1178 phantom below. The invariant is idempotence —
    // hashing the same on-disk CONTENT repeatedly yields the same merkle — never that mtime
    // is a proxy for content.
    withTempDir "binhasher-stable" (fun tmpDir ->
        let f = System.IO.Path.Combine(tmpDir, "A.fs")
        System.IO.File.WriteAllText(f, "let a = 1")
        let mtime = System.IO.File.GetLastWriteTimeUtc(f)

        let h = BuildInputsHasher(stubGraph [ f ] [])
        let first = h.Compute()

        let second = h.Compute()
        System.IO.File.SetLastWriteTimeUtc(f, mtime)
        let third = h.Compute()

        test <@ first = second @>
        test <@ second = third @>)

// --- REGRESSION: stale FCS phantom from an mtime-preserved content rewrite ---
//
// `BuildInputsHasher.hashFile` used to cache `(path, mtimeTicks) -> contentHash`. When
// content changes but mtime does NOT (`rsync -a`, `cp -p`, `tar` extraction, a git checkout
// restoring an old mtime), the cache returns the STALE hash, the build merkle is unchanged,
// and the task cache replays a stale `BuildDone` forever. In the incident this pins, the
// affected files were also gitignored — outside the watch set — so no FileChanged ever
// fired to invalidate them either, and the daemon reported `FS1178` for a type that did not
// exist anywhere on disk until a full `fshw stop` + cold rebuild.
//
// So the merkle reflects on-disk CONTENT. mtime is never trusted to prove content equality:
// size + mtime, or a re-hash on size/mtime ambiguity, are all still fooled by a same-size
// mtime-preserved rewrite.

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher hash differs when content changes but mtime is preserved (rsync -a)`` () =
    withTempDir "binhasher-mtime-preserved" (fun tmpDir ->
        let f = System.IO.Path.Combine(tmpDir, "Vendored.fs")
        System.IO.File.WriteAllText(f, "type Provider = { X: int }")
        let originalMtime = System.IO.File.GetLastWriteTimeUtc(f)

        let h = BuildInputsHasher(stubGraph [ f ] [])
        let before = h.Compute()

        // `rsync -a` over the vendored file: a genuinely different definition, with the
        // mtime restored to the source's preserved value.
        System.IO.File.WriteAllText(f, "type SomethingElse = { Y: string }")
        System.IO.File.SetLastWriteTimeUtc(f, originalMtime)

        let after = h.Compute()

        test <@ before <> after @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher mtime cache returns stable hash across repeat calls`` () =
    withTempDir "binhasher-cache" (fun tmpDir ->
        let f = System.IO.Path.Combine(tmpDir, "A.fs")
        System.IO.File.WriteAllText(f, "let a = 1")

        let h = BuildInputsHasher(stubGraph [ f ] [])
        let h1 = h.Compute()
        let h2 = h.Compute()
        let h3 = h.Compute()
        test <@ h1 = h2 @>
        test <@ h2 = h3 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildInputsHasher includes project files in the merkle`` () =
    withTempDir "binhasher-projfiles" (fun tmpDir ->
        let proj = System.IO.Path.Combine(tmpDir, "P.fsproj")
        System.IO.File.WriteAllText(proj, "<Project></Project>")

        let withProj = BuildInputsHasher(stubGraph [] [ proj ]).Compute()
        let empty = BuildInputsHasher(stubGraph [] []).Compute()
        test <@ withProj <> empty @>)

// --- Post-build artifact verification (the BuildSucceeded contract) ---

/// Build a single-project fixture and run the plugin against it, registering the project
/// THE WAY THE DAEMON DOES — `RegisterProject` + `RegisterProjectOutput`, from what
/// MSBuild reported — never `RegisterFromFsproj`'s XML parse (every test
/// of this gate used the parse path, which is why a gate that examined nothing in every
/// live daemon stayed green here for two releases).
///
/// The compile items are what MSBuild really hands over: the authored `Lib.fs` AND the
/// generated `obj/Debug/net10.0/MyLib.AssemblyInfo.fs` that every SDK project compiles.
/// The caller controls all three mtimes as offsets from "now" — the generated one
/// separately, because a design-time evaluation (project discovery) rewrites it without
/// building anything, and treating that as an edit is what made the gate unpromotable.
let private runVerifyHarness
    (label: string)
    (srcOffset: TimeSpan)
    (generatedOffset: TimeSpan)
    (dllOffset: TimeSpan)
    (createDll: bool)
    : (unit -> BuildResult option) =
    let mutable captured = ignore
    let mutable result: (unit -> BuildResult option) = fun () -> None

    withTempDir label (fun tmpDir ->
        let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
        let (getBuild, recorder) = buildRecorder ()
        let projDir = System.IO.Path.Combine(tmpDir, "MyLib")
        let projPath = System.IO.Path.Combine(projDir, "MyLib.fsproj")
        let srcPath = System.IO.Path.Combine(projDir, "Lib.fs")
        let dllDir = System.IO.Path.Combine(projDir, "bin", "Debug", "net10.0")
        let dllPath = System.IO.Path.Combine(dllDir, "MyLib.dll")
        let objDir = System.IO.Path.Combine(projDir, "obj", "Debug", "net10.0")
        let generatedPath = System.IO.Path.Combine(objDir, "MyLib.AssemblyInfo.fs")
        System.IO.Directory.CreateDirectory(dllDir) |> ignore
        System.IO.Directory.CreateDirectory(objDir) |> ignore

        writeMinimalFsproj projPath "net10.0" [ "Lib.fs" ]
        System.IO.File.WriteAllText(srcPath, "let x = 1")
        System.IO.File.WriteAllText(generatedPath, "// generated by MSBuild")

        if createDll then
            System.IO.File.WriteAllText(dllPath, "fake-dll")

        let now = DateTime.UtcNow
        System.IO.File.SetLastWriteTimeUtc(srcPath, now + srcOffset)
        System.IO.File.SetLastWriteTimeUtc(generatedPath, now + generatedOffset)

        if createDll then
            System.IO.File.SetLastWriteTimeUtc(dllPath, now + dllOffset)

        let graph = ProjectGraph()

        graph.RegisterProject(
            AbsProjectPath.create projPath,
            [ AbsFilePath.create srcPath; AbsFilePath.create generatedPath ],
            []
        )

        graph.RegisterProjectOutput(AbsProjectPath.create projPath, dllPath)

        // `true` succeeds with empty output — the "MSBuild silently skipped" condition that
        // mtime verification has to disambiguate.
        // Production used to pass `false` here while the report-only window observed the
        // detector. Case 1 promotes that exact path: a build that did no work may not
        // mint success over an authored source newer than its output.
        let handler = BuildPlugin.createWith false "true" "" [] graph [] None [] None
        host.RegisterHandler(recorder)
        host.RegisterHandler(handler)
        host.EmitFileChanged(SourceChanged [ srcPath ])

        waitForTerminalStatus host "build" 5000
        waitUntil (fun () -> (getBuild ()).IsSome) 12000
        result <- getBuild)

    result

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildPlugin demotes BuildPassed to BuildFailed when canonical DLL is older than sources`` () =
    // RED direction, on the daemon's own registration path. An authored edit at "now"
    // against a DLL from ten minutes ago is the stale artifact the gate exists for —
    // the shape observed live on 2026-08-20, where two test runs then passed against
    // pre-edit bytes.
    let getBuild =
        runVerifyHarness
            "build-verify-stale-demotion"
            TimeSpan.Zero
            (TimeSpan.FromMinutes(-10.0))
            (TimeSpan.FromMinutes(-10.0))
            true

    test
        <@
            match getBuild () with
            | Some(BuildFailed _) -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``BuildPlugin emits BuildSucceeded when canonical DLL is newer than sources`` () =
    // GREEN direction. Without this the red one above is also satisfied by a gate that
    // condemns every build — which would not be a stale-artifact detector, it would be
    // caching turned off.
    let getBuild =
        runVerifyHarness
            "build-verify-fresh"
            (TimeSpan.FromMinutes(-5.0))
            (TimeSpan.FromMinutes(-5.0))
            TimeSpan.Zero
            true

    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a discovery-regenerated obj compile item does not redden a fresh build`` () =
    // THE reason the report-only freshness gate could not be promoted, as a test.
    //
    // `obj/<cfg>/<tfm>/<Project>.AssemblyInfo.fs` is a compile item of every SDK
    // project, and every design-time MSBuild evaluation rewrites it. Project DISCOVERY
    // is a design-time evaluation, so each discovery pass stamped it AFTER the DLL the
    // last build had just produced. Nothing was edited; nothing was out of date; every
    // project in the graph read as stale.
    //
    // Measured across ~40 workspaces of the consuming repo over the report-only window:
    // 2090 stale findings, 91% of them within 90s of an `MSBuild evaluation` line in
    // the same daemon log.
    let getBuild =
        runVerifyHarness
            "build-verify-generated"
            (TimeSpan.FromMinutes(-5.0))
            (TimeSpan.FromMinutes 1.0)
            TimeSpan.Zero
            true

    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an authored edit still reddens even when the generated item is older`` () =
    // The mutation the other way, so the exclusion above cannot have been implemented
    // by ignoring the source list. Same fixture, same generated item — only the
    // AUTHORED file moves, and the gate must still fire.
    let getBuild =
        runVerifyHarness
            "build-verify-authored-edit"
            TimeSpan.Zero
            (TimeSpan.FromMinutes(-30.0))
            (TimeSpan.FromMinutes(-10.0))
            true

    test
        <@
            match getBuild () with
            | Some(BuildFailed _) -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``production build cannot mint success when its canonical DLL is missing`` () =
    let getBuild =
        runVerifyHarness
            "build-verify-missing"
            (TimeSpan.FromMinutes(-5.0))
            (TimeSpan.FromMinutes(-5.0))
            TimeSpan.Zero
            false

    test
        <@
            match getBuild () with
            | Some(BuildFailed _) -> true
            | _ -> false
        @>

// --- Template build failure paths (startTemplateBuild's TimedOut/Failed/exception arms) ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``template build with failing command emits BuildFailed and reports Failed status`` () =
    // Drives the Failed-result arm of `startTemplateBuild`.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/src/MyLib/MyLib.fsproj",
        [ AbsFilePath.create "/tmp/src/MyLib/Lib.fs" ],
        []
    )

    let handler =
        BuildPlugin.create "should-not-run" "" [] graph [] (Some "false {project}") [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "/tmp/src/MyLib/Lib.fs" ])

    waitForTerminalStatus host "build" 20000
    waitUntil (fun () -> (getBuild ()).IsSome) 20000

    test
        <@
            match getBuild () with
            | Some(BuildFailed _) -> true
            | _ -> false
        @>

    let status = host.GetStatus("build")

    test
        <@
            match status with
            | Some(FsHotWatch.Events.Failed _) -> true
            | _ -> false
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``template build honors timeoutSec and surfaces TimedOut`` () =
    // Drives the TimedOut arm of `startTemplateBuild`: `sleep 10` against a 1s timeout.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/src/MyLib/MyLib.fsproj",
        [ AbsFilePath.create "/tmp/src/MyLib/Lib.fs" ],
        []
    )

    let handler =
        BuildPlugin.create "should-not-run" "" [] graph [] (Some "sleep 10") [] (Some 1)

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "/tmp/src/MyLib/Lib.fs" ])

    waitForTerminalStatus host "build" 8000
    waitUntil (fun () -> (getBuild ()).IsSome) 8000

    test
        <@
            match getBuild () with
            | Some(BuildFailed _) -> true
            | _ -> false
        @>

// --- test-file changes drive a real build (no skip-and-wait phase) ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``ProjectChanged after a test-file change runs a real build`` () =
    // A test-file change used to park the plugin in WaitingForBatchPhase, needing a
    // ProjectChanged to interrupt the wait. Both builds must now reach BuildSucceeded on
    // their own, with neither silently dropped.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/tests/MyTests/MyTests.fsproj",
        [ AbsFilePath.create "/tmp/tests/MyTests/Tests.fs" ],
        []
    )

    let handler =
        BuildPlugin.create "echo" "rebuilt" [] graph [ "MyTests" ] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/tests/MyTests/Tests.fs" ])
    waitForTerminalStatus host "build" 20000
    waitUntil (fun () -> (getBuild ()).IsSome) 8000
    test <@ getBuild () = Some BuildSucceeded @>

    host.EmitFileChanged(ProjectChanged [ "/tmp/tests/MyTests/MyTests.fsproj" ])
    waitForTerminalStatus host "build" 20000
    waitUntil (fun () -> (getBuild ()).IsSome) 8000
    test <@ getBuild () = Some BuildSucceeded @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a mixed test-and-source change runs a real build`` () =
    // A mixed change was never the skip path, and still isn't.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let (getBuild, recorder) = buildRecorder ()

    let graph = ProjectGraph()

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/tests/MyTests/MyTests.fsproj",
        [ AbsFilePath.create "/tmp/tests/MyTests/A.fs" ],
        []
    )

    graph.RegisterProject(
        AbsProjectPath.create "/tmp/src/MyLib/MyLib.fsproj",
        [ AbsFilePath.create "/tmp/src/MyLib/Lib.fs" ],
        []
    )

    let handler =
        BuildPlugin.create "echo" "non-test rebuild" [] graph [ "MyTests" ] None [] None

    host.RegisterHandler(recorder)
    host.RegisterHandler(handler)

    host.EmitFileChanged(SourceChanged [ "/tmp/tests/MyTests/A.fs"; "/tmp/src/MyLib/Lib.fs" ])
    waitForTerminalStatus host "build" 20000
    waitUntil (fun () -> (getBuild ()).IsSome) 8000
    test <@ getBuild () = Some BuildSucceeded @>

// --- build-status command in failed-state lifecycles ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build-status returns failed JSON after BuildOutputFailed lifecycle`` () =
    // Drives the build-status path that reads `Lifecycle.value` and matches
    // BuildOutputFailed.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"
    let handler = BuildPlugin.create "false" "" [] (ProjectGraph()) [] None [] None
    host.RegisterHandler(handler)
    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])
    waitForTerminalStatus host "build" 20000

    waitForQuiescent host 30000

    let result = host.RunCommand("build-status", [||]) |> Async.RunSynchronously
    test <@ result.IsSome @>
    let doc = JsonDocument.Parse(result.Value)
    Assert.Equal("failed", doc.RootElement.GetProperty("status").GetString())
    // The "output" field exists even when stdout was empty (`false` produces no bytes) —
    // the JSON shape is what proves the BuildOutputFailed serializer arm.
    let mutable outputProp = Unchecked.defaultof<JsonElement>
    let hasOutput = doc.RootElement.TryGetProperty("output", &outputProp)
    test <@ hasOutput @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build-status returns failed JSON after BuildArtifactsStale demotion`` () =
    // The runVerifyHarness shape (which produces BuildArtifactsStale) plus build-status,
    // to drive that arm of the JSON serializer.
    let host = PluginHost.create (Unchecked.defaultof<_>) "/tmp"

    withTempDir "build-status-stale" (fun tmpDir ->
        let projDir = System.IO.Path.Combine(tmpDir, "MyLib")
        let projPath = System.IO.Path.Combine(projDir, "MyLib.fsproj")
        let srcPath = System.IO.Path.Combine(projDir, "Lib.fs")
        let dllDir = System.IO.Path.Combine(projDir, "bin", "Debug", "net10.0")
        let dllPath = System.IO.Path.Combine(dllDir, "MyLib.dll")
        System.IO.Directory.CreateDirectory(dllDir) |> ignore

        writeMinimalFsproj projPath "net10.0" [ "Lib.fs" ]
        System.IO.File.WriteAllText(srcPath, "let x = 1")
        System.IO.File.WriteAllText(dllPath, "fake-dll")
        let now = DateTime.UtcNow
        System.IO.File.SetLastWriteTimeUtc(srcPath, now)
        // DLL older than source → demotion to BuildArtifactsStale.
        System.IO.File.SetLastWriteTimeUtc(dllPath, now - TimeSpan.FromMinutes(10.0))

        let graph = ProjectGraph()
        graph.RegisterProject(AbsProjectPath.create projPath, [ AbsFilePath.create srcPath ], [])
        graph.RegisterProjectOutput(AbsProjectPath.create projPath, dllPath)

        let handler = BuildPlugin.create "true" "" [] graph [] None [] None
        host.RegisterHandler(handler)
        host.EmitFileChanged(SourceChanged [ srcPath ])

        waitForTerminalStatus host "build" 20000

        waitForQuiescent host 30000

        let result = host.RunCommand("build-status", [||]) |> Async.RunSynchronously
        test <@ result.IsSome @>
        let doc = JsonDocument.Parse(result.Value)
        Assert.Equal("failed", doc.RootElement.GetProperty("status").GetString())
        let output = doc.RootElement.GetProperty("output").GetString()
        test <@ output.Contains dllPath && output.Contains srcPath @>)

// ---------------------------------------------------------------------------
// `force-rebuild`: a cache hit must not assert freshness it never
// verified.
//
// The build cache key is a content merkle over SOURCE files only, so a hit claims "the
// outputs are up to date" on evidence that never looked at the outputs. That is false
// whenever `bin/` changes under a tree whose sources did not — a working-copy flip being
// the usual way. The build then replays "built N projects (cached)" without running,
// TestPrune's freshness gate correctly finds the output stale and defers every affected
// project as "waiting on build", and NOTHING EVER REBUILDS. `dotnet fshw scan` was the only
// escape from that deadlock, and only because it forced a real build.
//
// `confirm` issues `force-rebuild` for the same reason it already forces a from-disk scan:
// the merge verb does not get to trust a cache when its job is to be what everything else
// trusts.
// ---------------------------------------------------------------------------

/// A handler warmed through one real build, plus its cache-key function.
let private warmedWithKeyFn () =
    let handler = warmedHandler "echo" "ok" []
    handler, handler.CacheKey.Value handler.Init

/// The state the owner commits for a `force-rebuild` intent folded into `Init`.
let private forceRebuildState (handler: PluginHandler<BuildState, BuildMsg>) =
    handler.Update Unchecked.defaultof<_> handler.Init (Custom ForceRebuildRequested)
    |> Async.RunSynchronously

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``force-rebuild makes the next FileChanged lookup miss the build cache`` () =
    // The key used to be unconditional, so a warm cache replayed a BuildPassed whose
    // artifacts were long gone and the deadlock above became unexitable.
    let handler, cacheKeyFn = warmedWithKeyFn ()
    let fileEvt = FileChanged(SourceChanged [ "/tmp/Foo.fs" ])

    // Baseline: the ordinary warm path still gets its cache. Bound outside the quotation —
    // Unquote cannot splice an inner generic call.
    let before = cacheKeyFn fileEvt
    test <@ before.IsSome @>

    let forced = forceRebuildState handler

    // `None` is the framework's "skip the cache, run Update" bypass — i.e. a REAL build.
    let after = handler.CacheKey.Value forced fileEvt
    test <@ after.IsNone @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``force-rebuild still lets the fresh build's result be cached`` () =
    // The asymmetry is deliberate: suppressing the STORE too would make every forced build
    // permanently uncacheable, turning a correctness fix into a standing perf regression.
    let handler, _ = warmedWithKeyFn ()
    let cacheKeyFn = handler.CacheKey.Value(forceRebuildState handler)

    let launched =
        handler.CacheKey.Value handler.Init (FileChanged(SourceChanged [ "/tmp/Foo.fs" ]))

    let buildDoneEvt =
        Custom(BuildDone(BuildPassed("x", None), [], TimeSpan.Zero, launched))

    let lookupKey = cacheKeyFn (FileChanged(SourceChanged [ "/tmp/Foo.fs" ]))
    let storeKey = cacheKeyFn buildDoneEvt
    test <@ lookupKey.IsNone @>
    test <@ storeKey.IsSome @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``force-rebuild is spent by a completed build, not by the lookup alone`` () =
    // Clearing on the LOOKUP would let a dispatch that never reached a build consume the
    // request and leave the artifacts stale — the same deadlock, one run later.
    let host = PluginHost(Unchecked.defaultof<_>, "/tmp")
    let handler = BuildPlugin.create "echo" "ok" [] (ProjectGraph()) [] None [] None
    let committed = registerBuildObserver host handler
    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])
    waitForTerminalStatus host "build" 5000

    let cacheKeyFn event =
        handler.CacheKey.Value (committed ()) event

    let fileEvt = FileChanged(SourceChanged [ "/tmp/Foo.fs" ])

    // The reply arrives once the intent's state is committed, so the next read sees it.
    host.RunCommand("force-rebuild", [||]) |> Async.RunSynchronously |> ignore
    let whileForced = cacheKeyFn fileEvt
    test <@ whileForced.IsNone @>

    host.EmitFileChanged(SourceChanged [ "src/Lib.fs" ])

    // Poll rather than `waitForTerminalStatus`: the status is ALREADY terminal from the
    // warm-up build, so a wait-for-terminal is satisfied instantly and reads the flag before
    // the second build's BuildDone lands.
    //
    // `waitUntilTrue`, not `waitUntil`: the unit-returning version gives up SILENTLY on
    // timeout, so a loaded machine that missed the budget failed the assertion below — which
    // reads as "force-rebuild was never spent by the build", a real bug's signature
    // manufactured by slowness. Asserting the wait separates that from "we stopped looking".
    let built = waitUntilTrue (fun () -> (cacheKeyFn fileEvt).IsSome) 11000

    test <@ built @>

    let afterBuild = cacheKeyFn fileEvt
    test <@ afterBuild.IsSome @>

[<Fact(Timeout = 40000)>]
let ``a forced build populates the cache the next unforced build replays`` () =
    // `confirm` bypasses the cache READ so its build is real, but must still WRITE: a
    // `check` on the unchanged tree afterwards replays that build instead of running one.
    // The forced FileChanged has no key (no read), and the build's entry is minted from
    // its own `BuildDone` window, which keeps its key.
    withTempDir "build-force-writes" (fun tmpDir ->
        let source = System.IO.Path.Combine(tmpDir, "Source.fs")
        let buildCount = System.IO.Path.Combine(tmpDir, "build-count")
        let script = System.IO.Path.Combine(tmpDir, "build.sh")
        System.IO.File.WriteAllText(source, "module Source")
        System.IO.File.WriteAllText(script, $"printf 'x\\n' >> '{buildCount}'\n")

        let cache = FsHotWatch.TaskCache.InMemoryTaskCache()

        let host =
            PluginHost(Unchecked.defaultof<_>, tmpDir, taskCache = (cache :> FsHotWatch.TaskCache.ITaskCache))

        let mutable completedBuilds = 0

        let recorder: PluginHandler<unit, unit> =
            { Name = PluginName.create "forced-build-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BuildCompleted _ -> System.Threading.Interlocked.Increment(&completedBuilds) |> ignore
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.singleton SubscribeBuildCompleted
              PrepareCommit = None
              CacheKey = None
              Teardown = None }

        let build = BuildPlugin.create "sh" script [] (ProjectGraph()) [] None [] None
        host.RegisterHandler(recorder)
        host.RegisterHandler(build)

        let builds () =
            if System.IO.File.Exists buildCount then
                System.IO.File.ReadAllLines(buildCount).Length
            else
                0

        let change (step: string) =
            let before = completedBuilds
            host.EmitFileChanged(SourceChanged [ source ])

            let settled =
                waitUntilTrue (fun () -> completedBuilds > before && not (host.AnyPluginBusy())) 10000

            Assert.True(
                settled,
                $"%s{step}: no BuildCompleted (builds run: %d{builds ()}, completed: %d{completedBuilds})"
            )

        change "warm-up"
        test <@ builds () = 1 @>

        // The confirm's build: forced, so real.
        host.RunCommand("force-rebuild", [||]) |> Async.RunSynchronously |> ignore
        change "forced"
        test <@ builds () = 2 @>

        // The check after it, over the same tree: served from what the forced build wrote.
        change "after"
        test <@ builds () = 2 @>
        test <@ completedBuilds = 3 @>)

[<Fact(Timeout = 15000)>]
let ``the build plugin's force-rebuild command matches the name the CLI sends`` () =
    // Plugins sit below the CLI, so the name is a bare literal here and a [<Literal>] there.
    // A rename on either side degrades silently to "unknown command", restoring the deadlock.
    let handler = BuildPlugin.create "echo" "ok" [] (ProjectGraph()) [] None [] None

    let names = handler.Commands |> List.map fst
    let expected = FsHotWatch.Cli.IpcParsing.ForceRebuildCommand
    test <@ names |> List.contains expected @>

[<Fact>]
let ``only a passing build result vouches for the shared artifacts`` () =
    let summary (_: BuildOutcome) (_: ErrorEntry list) = "summary"

    let passed =
        classifyBuildMsg summary (BuildDone(BuildPassed("ok", None), [], TimeSpan.Zero, launchedUnder))

    let failed =
        classifyBuildMsg summary (BuildDone(BuildOutputFailed [ "x" ], [], TimeSpan.Zero, launchedUnder))

    test <@ passed = Ready @>
    test <@ failed = Invalid(Unusable.Failed "summary") @>

    let stale: FsHotWatch.StaleArtifacts.StaleArtifact list =
        [ { Project = "Lib"
            Reason = FsHotWatch.StaleArtifacts.DllMissing "/repo/Lib.dll" } ]

    let refused =
        classifyBuildMsg summary (BuildDone(BuildArtifactsStale(stale, "ok"), [], TimeSpan.Zero, launchedUnder))

    test <@ refused = Invalid(Unusable.StaleOutputs stale) @>

    match classifyBuildMsg summary ForceRebuildRequested with
    | Invalid _ -> ()
    | Ready -> Assert.Fail "a command message cannot vouch for artifacts"

// ---------------------------------------------------------------------------
// Cache decisions read the state the owner supplies. A closure copy of that state is a
// second truth: it leaks a later request into every older snapshot, and it answers for a
// state the owner never committed.
// ---------------------------------------------------------------------------

/// A command context whose intents are recorded and acknowledged only when the test
/// completes `receipt`, as the owner does once the intent's fold is committed.
let private intentRecordingCtx () =
    let posted = ResizeArray<BuildMsg>()

    let receipt =
        System.Threading.Tasks.TaskCompletionSource<unit>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    let ctx: CommandCtx<BuildMsg> =
        { RepoRoot = "/tmp"
          Log = ignore
          Post = posted.Add
          EnqueueExclusiveIntent =
            fun _ _ message ->
                posted.Add message
                receipt.Task
          IsRunning = fun _ -> false
          ProjectGraph = ProjectGraphAccessor.none }

    ctx, posted, receipt

/// A plugin context that records nothing. `claim` answers the shared-lease claims.
let private stubBuildCtx (claim: string * string -> SharedRunClaim) (isRunning: string -> bool) : PluginCtx<BuildMsg> =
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
      RunExclusive = fun _ _ -> failwith "build must use the shared artifact lease"
      Processes = None
      RunExclusiveShared = fun key resource _ _ _ -> claim (key, resource)
      SlotHolder =
        fun key ->
            if isRunning key then
                SlotHolder.LiveRun
            else
                SlotHolder.Free
      DeclareBoundedWork = FsHotWatch.PluginFramework.BoundedWork.undeclared
      FcsSuppressedCodes = Set.empty
      ProjectGraph = ProjectGraphAccessor.none }

let private forceRebuildCommand (handler: PluginHandler<BuildState, BuildMsg>) =
    handler.Commands |> List.find (fun (name, _) -> name = "force-rebuild") |> snd

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``build cache decisions honor the supplied active-test snapshot`` () =
    let handler, key = warmedWithKeyFn ()
    let event = FileChanged(SourceChanged [ "/tmp/Foo.fs" ])
    Assert.True((key event).IsSome, "positive control: an idle warmed build can replay")

    let active =
        { handler.Init with
            ActiveTestRuns = Set.singleton (Guid.NewGuid()) }

    Assert.True(
        (handler.CacheKey.Value active event).IsNone,
        "a state naming a live test host must not replay a build over its outputs"
    )

    Assert.True((key event).IsSome, "reading the active state must not change the idle snapshot")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``force rebuild belongs to the returned owner state rather than older snapshots`` () =
    let handler, key = warmedWithKeyFn ()
    let event = FileChanged(SourceChanged [ "/tmp/Foo.fs" ])
    let original = key event
    Assert.True(original.IsSome, "positive control: a warmed build can replay")
    let ctx, posted, receipt = intentRecordingCtx ()

    let reply =
        PluginCommand.invoke (forceRebuildCommand handler) ctx handler.Init [||]
        |> Async.StartImmediateAsTask

    Assert.Equal<ContentHash option>(original, key event)
    Assert.Equal(1, posted.Count)

    let forced =
        handler.Update Unchecked.defaultof<_> handler.Init (Custom posted.[0])
        |> Async.RunSynchronously

    receipt.SetResult(())
    reply.Wait(TimeSpan.FromSeconds 5.0) |> ignore
    Assert.True((handler.CacheKey.Value forced event).IsNone, "the forced state bypasses the cache")
    Assert.Equal<ContentHash option>(original, key event)

    // The request is spent by a build LAUNCHED under it, so launch one before it completes.
    let launched =
        handler.Update (stubBuildCtx (fun _ -> SharedClaimed) (fun _ -> false)) forced event
        |> Async.RunSynchronously

    let rebuilt =
        handler.Update
            (stubBuildCtx (fun _ -> SharedClaimed) (fun _ -> true))
            launched
            (Custom(BuildDone(BuildPassed("ok", None), [], TimeSpan.Zero, launchedUnder)))
        |> Async.RunSynchronously

    Assert.True((handler.CacheKey.Value rebuilt event).IsSome, "a completed build spends the request")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``force-rebuild replies only after the owner applies its intent`` () =
    task {
        let handler, _ = warmedWithKeyFn ()
        let ctx, posted, receipt = intentRecordingCtx ()

        let reply =
            PluginCommand.invoke (forceRebuildCommand handler) ctx handler.Init [||]
            |> Async.StartImmediateAsTask

        Assert.Equal(1, posted.Count)
        Assert.False(reply.IsCompleted, "force-rebuild acknowledged before its owner committed the intent")
        receipt.SetResult(())
        let! response = reply.WaitAsync(TimeSpan.FromSeconds 5.0)
        use json = JsonDocument.Parse response
        Assert.Equal("ok", json.RootElement.GetProperty("status").GetString())
        Assert.True(json.RootElement.GetProperty("forced").GetBoolean())
    }

// ---------------------------------------------------------------------------
// A force-rebuild request may only be spent by a build LAUNCHED after it.
//
// The race: a build launched by a file change (op 1) is still running when `confirm`'s
// `force-rebuild` folds (op 2). Both write the one flag in owner state. The in-flight
// build's `BuildDone` folds next and — if the flag is a bare bool — spends a request that
// build never saw: it read its inputs, and wrote `bin/`, before `confirm` asked. The next
// lookup then replays the cache, which is the exact thing the request existed to refuse.
// The window is the whole build, so it is wide, not theoretical.
//
// Driven through `Update` in the racing order, never with sleeps. The stub claim never
// runs the build, so each launch and each completion happens exactly where the test says.
// ---------------------------------------------------------------------------

let private foldAll
    (handler: PluginHandler<BuildState, BuildMsg>)
    (steps: (PluginCtx<BuildMsg> * PluginEvent<BuildMsg>) list)
    =
    steps
    |> List.fold (fun state (ctx, event) -> handler.Update ctx state event |> Async.RunSynchronously) handler.Init

/// The build slot is free, so a file change launches a build whose claim the framework accepts.
let private launching = stubBuildCtx (fun _ -> SharedClaimed) (fun _ -> false)

/// The slot is held (as the framework holds it while a result folds), so nothing launches.
let private holding = stubBuildCtx (fun _ -> SharedClaimed) (fun _ -> true)

let private sourceEdit = FileChanged(SourceChanged [ "/tmp/Foo.fs" ])
let private forceRequest = Custom ForceRebuildRequested

let private buildPassed =
    Custom(BuildDone(BuildPassed("ok", None), [], TimeSpan.Zero, launchedUnder))

let private freshHandler () =
    let handler = BuildPlugin.create "echo" "ok" [] (ProjectGraph()) [] None [] None

    Assert.True(
        (handler.CacheKey.Value handler.Init sourceEdit).IsSome,
        "positive control: an unforced lookup replays the cache"
    )

    handler

[<Fact(Timeout = 15000)>]
let ``force-rebuild is not spent by a build already in flight when it was requested`` () =
    let handler = freshHandler ()

    let afterInFlightBuild =
        foldAll
            handler
            [ launching, sourceEdit // op 1: a build launches for an ordinary edit
              launching, forceRequest // op 2: `confirm` asks while that build runs
              holding, buildPassed ] // the OLDER build completes

    Assert.True(
        (handler.CacheKey.Value afterInFlightBuild sourceEdit).IsNone,
        "a build launched before the request spent it; the next lookup would replay the cache"
    )

    let afterForcedBuild =
        foldAll
            handler
            [ launching, sourceEdit
              launching, forceRequest
              holding, buildPassed
              launching, sourceEdit // a build launched AFTER the request
              holding, buildPassed ]

    Assert.True(
        (handler.CacheKey.Value afterForcedBuild sourceEdit).IsSome,
        "a build launched after the request must spend it"
    )

[<Fact(Timeout = 15000)>]
let ``a second force-rebuild during a forced build outlives that build`` () =
    // Two requests, one build between them: the build covers the first request only.
    let handler = freshHandler ()

    let state =
        foldAll
            handler
            [ launching, forceRequest
              launching, sourceEdit // launches under request 1
              launching, forceRequest // request 2 arrives mid-build
              holding, buildPassed ]

    Assert.True(
        (handler.CacheKey.Value state sourceEdit).IsNone,
        "the build predates the second request, so it cannot spend it"
    )

[<Fact(Timeout = 15000)>]
let ``a refused build claim does not cover a force-rebuild`` () =
    // `LocalSlotBusy` means nothing launched: the change stays owed and no build ran for
    // the request, so the build whose result is folding cannot inherit the credit.
    let handler = freshHandler ()
    let refused = stubBuildCtx (fun _ -> LocalSlotBusy) (fun _ -> false)

    let state =
        foldAll
            handler
            [ launching, sourceEdit
              launching, forceRequest
              refused, sourceEdit
              holding, buildPassed ]

    Assert.True(
        (handler.CacheKey.Value state sourceEdit).IsNone,
        "a claim that launched nothing was credited with the forced build"
    )

[<Fact>]
let ``a force-rebuild stamp is spent only by a completion launched at or after it`` () =
    let requested = ForceRebuildStamp.none |> ForceRebuildStamp.request
    Assert.True(requested.Pending, "a fresh request is owed")

    // Launched before the request: its completion cannot answer it.
    let olderBuild =
        ForceRebuildStamp.none
        |> ForceRebuildStamp.launched
        |> ForceRebuildStamp.request
        |> ForceRebuildStamp.completed

    Assert.True(olderBuild.Pending, $"an earlier-launched build spent the request: %A{olderBuild}")

    // Launched after the request: its completion answers it.
    let forcedBuild =
        requested |> ForceRebuildStamp.launched |> ForceRebuildStamp.completed

    Assert.False(forcedBuild.Pending, $"the forced build did not spend the request: %A{forcedBuild}")

    // A request that never reached a build is not spent by anything but a build.
    Assert.True((requested |> ForceRebuildStamp.request).Pending, "a request was spent without a build")

/// Two independent template roots whose builds append the built root to a log.
let private twoRootTemplate (tmpDir: string) =
    let project name =
        let dir = System.IO.Path.Combine(tmpDir, name)
        System.IO.Directory.CreateDirectory dir |> ignore
        System.IO.Path.Combine(dir, $"%s{name}.fsproj"), System.IO.Path.Combine(dir, $"%s{name}.fs")

    let firstProject, firstSource = project "First"
    let secondProject, secondSource = project "Second"
    let buildLog = System.IO.Path.Combine(tmpDir, "build-roots")
    let buildScript = System.IO.Path.Combine(tmpDir, "record-build.sh")
    System.IO.File.WriteAllText(buildScript, $"printf '%%s\\n' \"$1\" >> '{buildLog}'\n")
    let graph = ProjectGraph()
    graph.RegisterProject(AbsProjectPath.create firstProject, [ AbsFilePath.create firstSource ], [])
    graph.RegisterProject(AbsProjectPath.create secondProject, [ AbsFilePath.create secondSource ], [])

    let handler =
        BuildPlugin.create "false" "fallback-must-not-run" [] graph [] (Some $"sh {buildScript} {{project}}") [] None

    handler, secondProject, secondSource, buildLog

/// A test host completing while "build" is held by a finished build's result fold: the
/// run is no longer live, so the holder is not `SlotHolder.LiveRun`, yet the claim is refused.
let private completedTestRun (runId: Guid) =
    TestRunCompleted
        { RunId = runId
          TotalElapsed = TimeSpan.Zero
          Outcome = Normal
          Results = Map.empty
          Verification = RunVerification.ofResults Map.empty }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``input owed while a finished build still holds its slot is retained`` () =
    withTempDir "build-owed-retained" (fun tmpDir ->
        let handler, _, secondSource, _ = twoRootTemplate tmpDir
        let refused = stubBuildCtx (fun _ -> LocalSlotBusy) (fun _ -> false)
        let second = SourceChanged [ secondSource ]
        let runId = Guid.NewGuid()

        let deferred =
            { handler.Init with
                PendingFiles = [ second ]
                ActiveTestRuns = Set.singleton runId }

        let afterTests =
            handler.Update refused deferred (completedTestRun runId)
            |> Async.RunSynchronously

        Assert.Equal<FileChangeKind list>([ second ], afterTests.PendingFiles)

        let afterChange =
            handler.Update refused handler.Init (FileChanged second)
            |> Async.RunSynchronously

        Assert.Equal<FileChangeKind list>([ second ], afterChange.PendingFiles))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``input retained behind a finished build is built by that build's result fold`` () =
    withTempDir "build-owed-drained" (fun tmpDir ->
        let handler, secondProject, secondSource, buildLog = twoRootTemplate tmpDir
        let runId = Guid.NewGuid()

        let deferred =
            { handler.Init with
                PendingFiles = [ SourceChanged [ secondSource ] ]
                ActiveTestRuns = Set.singleton runId }

        let retained =
            handler.Update (stubBuildCtx (fun _ -> LocalSlotBusy) (fun _ -> false)) deferred (completedTestRun runId)
            |> Async.RunSynchronously

        let mutable scheduled: (SharedResourceState -> Async<BuildMsg>) option = None

        let holderFold =
            { stubBuildCtx (fun _ -> SharedClaimed) (fun _ -> false) with
                Processes = None
                RunExclusiveShared =
                    fun key _ work _ _ ->
                        Assert.Equal("build", key)
                        scheduled <- Some work
                        SharedClaimed }

        // The finished build's own result fold holds the slot, so its claim succeeds.
        let drained =
            handler.Update
                holderFold
                retained
                (Custom(BuildDone(BuildPassed("first", None), [], TimeSpan.Zero, launchedUnder)))
            |> Async.RunSynchronously

        Assert.Empty drained.PendingFiles
        Assert.True(scheduled.IsSome, "the retained input must reach a build")
        scheduled.Value Ready |> Async.RunSynchronously |> ignore
        let builtRoots = System.IO.File.ReadAllLines buildLog |> Set.ofArray
        Assert.Equal<Set<string>>(Set.singleton secondProject, builtRoots))

[<Fact(Timeout = 15000)>]
let ``a change that arrives while a build runs is kept for that build's result to launch`` () =
    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [] None

    let mutable running = true
    let claims = ResizeArray<string * string>()

    let ctx =
        stubBuildCtx
            (fun (key, resource) ->
                claims.Add(key, resource)
                running <- true
                SharedClaimed)
            (fun key -> key = "build" && running)

    let update state event =
        handler.Update ctx state event |> Async.RunSynchronously

    let change = SourceChanged [ "/tmp/edited-mid-build.fs" ]
    let buffered = update handler.Init (FileChanged change)
    Assert.Equal<FileChangeKind list>([ change ], buffered.PendingFiles)
    Assert.Empty claims

    running <- false

    let drained =
        update buffered (Custom(BuildDone(BuildPassed("first", None), [], TimeSpan.Zero, launchedUnder)))

    Assert.Empty drained.PendingFiles
    Assert.Equal<(string * string) list>([ "build", "build-artifacts" ], Seq.toList claims)

[<Fact(Timeout = 15000)>]
let ``dependency success preserves queued input while the build slot is held`` () =
    let handler =
        BuildPlugin.create "echo" "build succeeded" [] (ProjectGraph()) [] None [ "setup" ] None

    let mutable running = true
    let claims = ResizeArray<string * string>()
    let completed = ResizeArray<BuildResult>()

    let ctx =
        { stubBuildCtx
              (fun (key, resource) ->
                  claims.Add(key, resource)
                  running <- true
                  SharedClaimed)
              (fun key -> key = "build" && running) with
            EmitBuildCompleted = completed.Add }

    let update state event =
        handler.Update ctx state event |> Async.RunSynchronously

    let change = SourceChanged [ "/tmp/queued.fs" ]
    let buffered = update handler.Init (FileChanged change)
    Assert.Equal<FileChangeKind list>([ change ], buffered.PendingFiles)
    Assert.Empty claims

    let dependency =
        CommandCompleted
            { Name = "setup"
              Outcome = CommandSucceeded "ok" }

    let satisfied = update buffered dependency
    Assert.Equal<FileChangeKind list>([ change ], satisfied.PendingFiles)
    Assert.Equal<Set<string>>(Set.singleton "setup", satisfied.SatisfiedDeps)
    Assert.Empty claims

    // The slot is released before its result folds; only that fold drains the input.
    running <- false

    let drained =
        update satisfied (Custom(BuildDone(BuildPassed("original", None), [], TimeSpan.Zero, launchedUnder)))

    Assert.Empty drained.PendingFiles
    Assert.Equal<(string * string) list>([ "build", "build-artifacts" ], Seq.toList claims)
    Assert.Equal<BuildResult list>([ BuildSucceeded ], Seq.toList completed)

// ---------------------------------------------------------------------------
// re-verify the ARTIFACTS at cache-REPLAY time, not only on the
// real-build path.
//
// 224 gave `confirm` an escape hatch. `check` kept the deadlock, and it is reachable
// without anyone killing a build: the cache key is a content merkle over SOURCES, so a
// file rewritten to byte-identical content (a formatter's no-op pass), a `bin/` from
// another workspace, or a checkout with no `bin/` at all leaves the key unmoved. The
// stored `BuildPassed` replays as "built N projects (cached)", TestPrune's freshness
// gate compares MTIMES, correctly finds the output older than its source, and defers.
// Neither side is wrong and neither side moves — and because nothing in the loop is a
// function of the previous attempt, re-running `check` reproduces it verbatim.
//
// The arbiter is the artifacts: a cache hit may not assert freshness it has never
// confirmed. Every absence assertion below ("the cache is NOT served") is paired with a
// positive control on the SAME detector ("with fresh artifacts it IS served"), because a
// gate that suppressed the key unconditionally would satisfy the absence half while
// turning every check into a full rebuild.
// ---------------------------------------------------------------------------

/// A one-project graph on disk: `MyLib.fsproj` + `Lib.fs` + the generated
/// `obj/Debug/net10.0/MyLib.AssemblyInfo.fs` every SDK project compiles + a fake DLL.
/// The DLL starts NEWER than both (i.e. fresh), so each test states its own staleness
/// rather than inheriting it.
///
/// Registered THE WAY THE DAEMON DOES — `RegisterProject` + `RegisterProjectOutput`,
/// from what MSBuild reported. While these fixtures used
/// `RegisterFromFsproj`'s XML parse, they proved the gate worked on a path no live
/// daemon takes, and it shipped twice having examined nothing at all.
let private withOneProjectGraph (label: string) (body: ProjectGraph * string * string -> 'a) : 'a =
    withTempDir label (fun tmpDir ->
        let projDir = System.IO.Path.Combine(tmpDir, "MyLib")
        let projPath = System.IO.Path.Combine(projDir, "MyLib.fsproj")
        let srcPath = System.IO.Path.Combine(projDir, "Lib.fs")
        let dllDir = System.IO.Path.Combine(projDir, "bin", "Debug", "net10.0")
        let dllPath = System.IO.Path.Combine(dllDir, "MyLib.dll")
        let objDir = System.IO.Path.Combine(projDir, "obj", "Debug", "net10.0")
        let generatedPath = System.IO.Path.Combine(objDir, "MyLib.AssemblyInfo.fs")
        System.IO.Directory.CreateDirectory(dllDir) |> ignore
        System.IO.Directory.CreateDirectory(objDir) |> ignore

        writeMinimalFsproj projPath "net10.0" [ "Lib.fs" ]
        System.IO.File.WriteAllText(srcPath, "let x = 1")
        System.IO.File.WriteAllText(generatedPath, "// generated by MSBuild")
        System.IO.File.WriteAllText(dllPath, "fake-dll")

        let now = DateTime.UtcNow
        System.IO.File.SetLastWriteTimeUtc(srcPath, now - TimeSpan.FromMinutes 10.0)
        System.IO.File.SetLastWriteTimeUtc(generatedPath, now - TimeSpan.FromMinutes 10.0)
        System.IO.File.SetLastWriteTimeUtc(dllPath, now)

        let graph = ProjectGraph()

        graph.RegisterProject(
            AbsProjectPath.create projPath,
            [ AbsFilePath.create srcPath; AbsFilePath.create generatedPath ],
            []
        )

        graph.RegisterProjectOutput(AbsProjectPath.create projPath, dllPath)
        body (graph, srcPath, dllPath))

/// The terminal verdict summary the UI would render; "" while non-terminal.
let private terminalSummary (host: PluginHost) =
    match host.GetStatus("build") with
    | Some(Completed(_, v)) -> v.Summary
    | Some(Failed(_, _, v)) -> v.Summary
    | _ -> ""

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a source touched after the build bypasses the cache, though the merkle cannot see it`` () =
    // THE WEDGE, at the key. Before this gate the lookup returned the same key it always
    // had and the stale outputs replayed as a pass.
    withOneProjectGraph "replay-stale" (fun (graph, srcPath, dllPath) ->
        let handler = BuildPlugin.create "true" "" [] graph [] None [] None
        let cacheKeyFn = handler.CacheKey.Value handler.Init
        let fileEvt = FileChanged(SourceChanged [ srcPath ])

        let storeEvt =
            Custom(BuildDone(BuildPassed("x", None), [], TimeSpan.Zero, launchedUnder))

        // POSITIVE CONTROL (inline): with the outputs fresh, this very detector serves
        // the cache. Without it the assertion below would also pass against a gate that
        // had simply gone blind and suppressed every key.
        let served = cacheKeyFn fileEvt
        test <@ served.IsSome @>

        // Touch the source WITHOUT changing a byte — a formatter's no-op rewrite.
        let merkleBefore = cacheKeyFn storeEvt
        let dllTime = System.IO.File.GetLastWriteTimeUtc dllPath
        System.IO.File.SetLastWriteTimeUtc(srcPath, dllTime.AddMinutes 1.0)
        let merkleAfter = cacheKeyFn storeEvt

        // The content merkle CANNOT see it — the deadlock's other half, pinned so a
        // future key change cannot make this test vacuous by moving the key instead.
        test <@ merkleBefore = merkleAfter @>

        let wedged = cacheKeyFn fileEvt
        test <@ wedged.IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a checkout with no build output at all bypasses the cache`` () =
    // The first `check` in a brand-new `jj workspace add`: sources byte-identical to the
    // workspace whose entry it therefore hits, and no `bin/` whatsoever. "built 21
    // projects (cached)" was being asserted about outputs that had never existed here.
    withOneProjectGraph "replay-missing" (fun (graph, srcPath, dllPath) ->
        let handler = BuildPlugin.create "true" "" [] graph [] None [] None
        let cacheKeyFn = handler.CacheKey.Value handler.Init
        let fileEvt = FileChanged(SourceChanged [ srcPath ])

        // POSITIVE CONTROL: served while the DLL is there. Bound outside the quotation —
        // Unquote cannot splice an inner generic call.
        let withDll = cacheKeyFn fileEvt
        test <@ withDll.IsSome @>

        System.IO.File.Delete dllPath
        let withoutDll = cacheKeyFn fileEvt
        test <@ withoutDll.IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``stale artifacts suppress the cache LOOKUP only, never the STORE`` () =
    // Same asymmetry `force-rebuild` relies on: suppressing the store too would make
    // every recovered build permanently uncacheable — a correctness fix that pays for
    // itself forever in the inner loop.
    withOneProjectGraph "replay-store" (fun (graph, srcPath, dllPath) ->
        let handler = BuildPlugin.create "true" "" [] graph [] None [] None
        let cacheKeyFn = handler.CacheKey.Value handler.Init

        let dllTime = System.IO.File.GetLastWriteTimeUtc dllPath
        System.IO.File.SetLastWriteTimeUtc(srcPath, dllTime.AddMinutes 1.0)

        let lookupKey = cacheKeyFn (FileChanged(SourceChanged [ srcPath ]))

        let storeKey =
            cacheKeyFn (Custom(BuildDone(BuildPassed("x", None), [], TimeSpan.Zero, launchedUnder)))

        test <@ lookupKey.IsNone @>
        test <@ storeKey.IsSome @>)

/// A terminal status's verdict summary; `None` while non-terminal.
let private terminalSummaryOf (status: PluginStatus) =
    match status with
    | Completed(_, v) -> Some v.Summary
    | Failed(_, _, v) -> Some v.Summary
    | _ -> None

/// The NEXT terminal "build" status whose summary satisfies `pred`. Subscribed before
/// the caller emits, so the status cannot be published before anyone is listening.
let private beginAwaitBuildVerdict (host: PluginHost) (pred: string -> bool) =
    beginAwaitStatusWith host "build" false (fun s -> terminalSummaryOf s |> Option.exists pred)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a warm cache does not replay a pass over stale outputs — the build recovers itself`` () =
    // END TO END, through the framework's real replay path with a real task cache: warm
    // the cache with a passing build, then make the outputs stale WITHOUT moving the
    // merkle. Before the fix this replayed `built … (cached)` forever and only
    // `dotnet fshw stop` appeared to break it. `touch` stands in for a build that
    // actually re-emits its artifact, and also drops a marker, so "a build ran" is
    // observed as the command's own effect rather than inferred from the clock.
    //
    // AUTOMATION-1404: this test used to WAIT for `dll mtime > source mtime`. That
    // ordering compares two clocks: the source mtime came from the test (or from the
    // plugin's re-stamp, `DateTime.UtcNow`, nanosecond-fine), and the DLL's from the
    // kernel's coarse file clock, which on Linux lags real time by up to a tick. In a
    // Linux container a `touch` right after a fine-grained re-stamp landed EARLIER than
    // it in 275 of 500 shell trials; the wait then sat out its 15 s (a ci-linux red at
    // load 40). `touch -r <stamp>` now writes the DLL with a reading taken BEFORE the
    // build — the worst a lagging clock can do — on every platform, and the old wait
    // fails against it every time. The outcome is awaited as the verdict event instead.
    withOneProjectGraph "replay-e2e" (fun (graph, srcPath, dllPath) ->
        let dir = System.IO.Path.GetDirectoryName dllPath
        let ranMarker = System.IO.Path.Combine(dir, "build-ran")
        let clockStamp = System.IO.Path.Combine(dir, "clock-stamp")
        System.IO.File.WriteAllText(clockStamp, "")

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        let host = PluginHost(Unchecked.defaultof<_>, "/tmp", taskCache = cache)

        let handler =
            BuildPlugin.create "touch" $"-r %s{clockStamp} %s{dllPath} %s{ranMarker}" [] graph [] None [] None

        host.RegisterHandler(handler)

        let warmVerdict = beginAwaitBuildVerdict host (fun _ -> true)
        host.EmitFileChanged(SourceChanged [ srcPath ])
        test <@ warmVerdict.Wait HangWaitMs @>
        let warm = terminalSummaryOf warmVerdict.Result
        test <@ warm |> Option.exists (fun s -> not (s.Contains "(cached)")) @>
        test <@ System.IO.File.Exists ranMarker @>
        System.IO.File.Delete ranMarker

        // POSITIVE CONTROL: nothing changed, so the very next dispatch MUST be served
        // from the cache. This is what proves the "(cached)" detector below can fire —
        // and that the gate has not quietly turned every check into a rebuild. The
        // command did not run, so the marker is still gone.
        let replayVerdict = beginAwaitBuildVerdict host (fun s -> s.Contains "(cached)")
        host.EmitFileChanged(SourceChanged [ srcPath ])
        test <@ replayVerdict.Wait HangWaitMs @>
        test <@ not (System.IO.File.Exists ranMarker) @>

        // Now the wedge: an output older than its sources — a `bin/` from another
        // workspace, or a build that never re-linked — with the sources' bytes, and so
        // the merkle and the stored entry, unmoved. Aging the DLL rather than touching
        // the source keeps the plugin's re-stamp (`restampEditedSince`, which has its own
        // tests) out of the comparison: the source predates the warm build.
        let srcTime = System.IO.File.GetLastWriteTimeUtc srcPath
        System.IO.File.SetLastWriteTimeUtc(dllPath, srcTime.AddMinutes -1.0)

        let recoveredVerdict =
            beginAwaitBuildVerdict host (fun s -> not (s.Contains "(cached)"))

        host.EmitFileChanged(SourceChanged [ srcPath ])
        test <@ recoveredVerdict.Wait HangWaitMs @>

        // A REAL build ran — the command's own marker says so — and its verdict is a
        // fresh pass over the output it re-emitted, not a replayed one.
        test <@ System.IO.File.Exists ranMarker @>

        test
            <@
                match recoveredVerdict.Result with
                | Completed _ -> true
                | _ -> false
            @>)

// ---------------------------------------------------------------------------
// Case 1 production enforcement. `createWith false` is the exact legacy
// wiring the daemon used during the observation window. The parameter is
// retained for source compatibility but cannot disable the invariant now. Each absence
// assertion is paired with a positive control on the same detector.
// ---------------------------------------------------------------------------

/// The legacy production call shape, retained as a regression boundary.
let private legacyProductionPlugin graph =
    BuildPlugin.createWith false "true" "" [] graph [] None [] None

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``legacy production wiring refuses a missing build output`` () =
    // THE PRODUCTION WEDGE. First `check` in a brand-new `jj workspace add`: sources
    // byte-identical to the workspace whose entry it hits, no `bin/` at all.
    withOneProjectGraph "replay-reportonly-missing" (fun (graph, srcPath, dllPath) ->
        let cacheKeyFn = keyOf (legacyProductionPlugin graph)
        let fileEvt = FileChanged(SourceChanged [ srcPath ])

        // POSITIVE CONTROL: served while the DLL is there, in this same mode. Without
        // it the assertion below would also pass against a gate that suppressed
        // everything and turned the build cache off.
        let withDll = cacheKeyFn fileEvt
        test <@ withDll.IsSome @>

        System.IO.File.Delete dllPath
        let withoutDll = cacheKeyFn fileEvt
        test <@ withoutDll.IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``production wiring refuses an mtime-stale cache replay`` () =
    // Case 1 promotes the corrected detector. The old
    // report-only window served the stored success here, leaving TestPrune waiting on
    // a build that the cache promised had already happened.
    withOneProjectGraph "replay-reportonly-mtime" (fun (graph, srcPath, dllPath) ->
        let fileEvt = FileChanged(SourceChanged [ srcPath ])
        let dllTime = System.IO.File.GetLastWriteTimeUtc dllPath
        System.IO.File.SetLastWriteTimeUtc(srcPath, dllTime.AddMinutes 1.0)

        let production = keyOf (legacyProductionPlugin graph) fileEvt
        test <@ production.IsNone @>)

[<WallClock("timestamp granularity: the sleep makes a later write's mtime or clock reading differ from an earlier one, which the test needs; the assertion is on content or ordering, never on a duration")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build that leaves an output missing cannot make cached success replayable`` () =
    // A command that omits a graph project is a configuration failure, not evidence
    // that an absent output is fresh. The old one-build exemption served the stored
    // success on the second lookup even though the DLL remained absent.
    withOneProjectGraph "replay-unproduced" (fun (graph, srcPath, dllPath) ->
        let ranMarker =
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName dllPath, "build-ran")

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        let host = PluginHost(Unchecked.defaultof<_>, "/tmp", taskCache = cache)

        let handler =
            BuildPlugin.createWith false "touch" ranMarker [] graph [] None [] None

        host.RegisterHandler(handler)

        System.IO.File.Delete dllPath

        // The subprocess exits zero but leaves the attributed output missing.
        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000
        let firstRun = System.IO.File.GetLastWriteTimeUtc ranMarker

        System.Threading.Thread.Sleep 20
        host.EmitFileChanged(SourceChanged [ srcPath ])

        let rebuilt =
            waitUntilTrue (fun () -> System.IO.File.GetLastWriteTimeUtc ranMarker > firstRun) 15000

        test <@ rebuilt @>
        test <@ not ((terminalSummary host).Contains "(cached)") @>
        test <@ not (System.IO.File.Exists dllPath) @>)

// ---------------------------------------------------------------------------
// QA rework — the gate has to cover every event that READS the
// cache, and it has to say so when it examined nothing.
//
// Two holes the landed work left, both of the same shape: a guard that is present,
// correct, and simply not consulted.
//
//   * It matched `FileChanged` alone. A plugin configured with `dependsOn` BUFFERS
//     file changes until its dependencies report, and the build is started by the
//     `CommandCompleted` that satisfies the last one — an event that fell through to
//     an ungated key. For exactly those repos, both `force-rebuild`
//     and the artifact re-verification were bypassed on the only lookup that mattered.
//
//   * `verifyArtifactsFresh` returns the projects it found stale, and "nothing is
//     stale" is the same value as "nothing could be examined". The path is derived
//     from each project's OWN `<TargetFramework>`, so a repo that centralises that in
//     a `Directory.Build.props` verifies not one artifact — silently, on both the
//     post-build path and at replay.
// ---------------------------------------------------------------------------

/// The event a `dependsOn` plugin actually starts its build from.
let private depSatisfied (name: string) =
    CommandCompleted
        { Name = name
          Outcome = CommandSucceeded "ok" }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a dependency-gated lookup re-verifies the artifacts too, not just a FileChanged`` () =
    withOneProjectGraph "replay-dep-stale" (fun (graph, srcPath, dllPath) ->
        // `dependsOn` is what moves the build-starting event from `FileChanged` to
        // `CommandCompleted` — the configuration under which the gate was blind.
        let handler = BuildPlugin.create "true" "" [] graph [] None [ "fmt" ] None
        let cacheKeyFn = handler.CacheKey.Value handler.Init
        let depEvt = depSatisfied "fmt"

        // POSITIVE CONTROL: with the outputs fresh this very event IS served from the
        // cache, so the absence assertion below cannot be satisfied by a gate that had
        // simply gone blind and suppressed every key.
        let served = cacheKeyFn depEvt
        test <@ served.IsSome @>

        // The wedge, at the event that starts the build: source touched to a newer
        // mtime with its bytes unchanged, so the merkle is unmoved.
        let dllTime = System.IO.File.GetLastWriteTimeUtc dllPath
        System.IO.File.SetLastWriteTimeUtc(srcPath, dllTime.AddMinutes 1.0)

        let wedged = cacheKeyFn depEvt
        test <@ wedged.IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``force-rebuild reaches a dependency-gated lookup`` () =
    // The force-rebuild escape hatch had the same hole: `confirm` sets the flag, and in a
    // `dependsOn` repo the lookup that decides whether a build runs never read it.
    withOneProjectGraph "replay-dep-force" (fun (graph, _, _) ->
        let handler = BuildPlugin.create "true" "" [] graph [] None [ "fmt" ] None
        let cacheKeyFn = handler.CacheKey.Value handler.Init
        let depEvt = depSatisfied "fmt"

        let before = cacheKeyFn depEvt
        test <@ before.IsSome @>

        let after = handler.CacheKey.Value (forceRebuildState handler) depEvt
        test <@ after.IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a dependency-gated build still stores its result`` () =
    // The asymmetry has to survive the wider gate: only READS are suppressed. If the
    // `Custom BuildDone` store were caught by it, a `dependsOn` repo would rebuild from
    // scratch forever — a correctness fix paying for itself every single run.
    withOneProjectGraph "replay-dep-store" (fun (graph, srcPath, dllPath) ->
        let handler = BuildPlugin.create "true" "" [] graph [] None [ "fmt" ] None
        let cacheKeyFn = handler.CacheKey.Value handler.Init

        let dllTime = System.IO.File.GetLastWriteTimeUtc dllPath
        System.IO.File.SetLastWriteTimeUtc(srcPath, dllTime.AddMinutes 1.0)

        let lookupKey = cacheKeyFn (depSatisfied "fmt")

        let storeKey =
            cacheKeyFn (Custom(BuildDone(BuildPassed("x", None), [], TimeSpan.Zero, launchedUnder)))

        test <@ lookupKey.IsNone @>
        test <@ storeKey.IsSome @>)

// --- THE FLOOR: what the freshness pass could not examine ---

/// A project file with NO `<TargetFramework>` — the shape every project in a repo that
/// centralises the property in a `Directory.Build.props` has on disk.
let private writeTfmlessFsproj (projPath: string) (compiles: string list) =
    let items =
        compiles
        |> List.map (fun c -> $"    <Compile Include=\"%s{c}\" />")
        |> String.concat "\n"

    System.IO.File.WriteAllText(projPath, "<Project>\n  <ItemGroup>\n" + items + "\n  </ItemGroup>\n</Project>")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a fully examined graph has no coverage gap to report`` () =
    // POSITIVE CONTROL for every assertion below: this is the tree the gate is supposed
    // to be silent about, and a floor that reported on it would be noise, not a floor.
    withOneProjectGraph "coverage-clean" (fun (graph, _, _) -> test <@ (artifactCoverageGap graph).IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a missing DLL is a finding, not a coverage gap`` () =
    // The distinction the floor turns on: a derivable path whose DLL is absent WAS
    // examined — `DllMissing` is the finding. Reporting it as unexamined would drown the
    // one case that means the guard is off.
    withOneProjectGraph "coverage-missing-dll" (fun (graph, _, dllPath) ->
        System.IO.File.Delete dllPath
        test <@ (artifactCoverageGap graph).IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a project with no TargetFramework of its own is named as unverified`` () =
    // Nothing about this project is checked, on either path, and the stale list it
    // contributes to is empty — which is indistinguishable from a clean tree.
    withTempDir "coverage-no-tfm" (fun tmpDir ->
        let projDir = System.IO.Path.Combine(tmpDir, "Central")
        System.IO.Directory.CreateDirectory(projDir) |> ignore
        let projPath = System.IO.Path.Combine(projDir, "Central.fsproj")
        let srcPath = System.IO.Path.Combine(projDir, "Lib.fs")
        writeTfmlessFsproj projPath [ "Lib.fs" ]
        System.IO.File.WriteAllText(srcPath, "let x = 1")

        let graph = ProjectGraph()
        graph.RegisterFromFsproj(projPath) |> ignore

        let gap = artifactCoverageGap graph
        test <@ gap.IsSome @>
        let text = gap.Value
        test <@ text.Contains "Central" @>
        test <@ text.Contains "examined 0 of 1" @>
        test <@ text.Contains "TargetFramework" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an output with no source to compare against is named as half-checked`` () =
    // Its existence was verified; its currency never was. Silently counting it as fresh
    // is how a mtime guard becomes a file-exists guard without anyone deciding to.
    withOneProjectGraph "coverage-no-source" (fun (graph, srcPath, _) ->
        // POSITIVE CONTROL first: with the source present this graph is clean.
        test <@ (artifactCoverageGap graph).IsNone @>

        System.IO.File.Delete srcPath

        let gap = artifactCoverageGap graph
        test <@ gap.IsSome @>
        let text = gap.Value
        test <@ text.Contains "MyLib" @>
        test <@ text.Contains "only its existence was checked" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a tree the gate cannot examine is reported, not refused`` () =
    // The floor REPORTS. Bypassing the cache on every lookup whose artifacts could not be
    // examined would wedge every repo that centralises its TargetFramework into a
    // rebuild-every-time loop — trading one wedge class for the regression this gate
    // must not introduce. Pinned as a decision so a later "make it stricter" pass has
    // to argue with a test rather than discover the cost in production.
    withTempDir "coverage-serves" (fun tmpDir ->
        let projDir = System.IO.Path.Combine(tmpDir, "Central")
        System.IO.Directory.CreateDirectory(projDir) |> ignore
        let projPath = System.IO.Path.Combine(projDir, "Central.fsproj")
        let srcPath = System.IO.Path.Combine(projDir, "Lib.fs")
        writeTfmlessFsproj projPath [ "Lib.fs" ]
        System.IO.File.WriteAllText(srcPath, "let x = 1")

        let graph = ProjectGraph()
        graph.RegisterFromFsproj(projPath) |> ignore

        // This tree really is unexaminable — otherwise the assertion below would be
        // agreeing with an ordinary healthy graph and proving nothing.
        test <@ (artifactCoverageGap graph).IsSome @>

        let handler = BuildPlugin.create "true" "" [] graph [] None [] None

        let served =
            (handler.CacheKey.Value handler.Init) (FileChanged(SourceChanged [ srcPath ]))

        test <@ served.IsSome @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a graph the daemon's own registration path produced is reported as unexamined`` () =
    // The registrar, not the repo. `GetCanonicalDllPath` needs a TargetFramework, and the
    // ONLY thing that puts one in the graph is `RegisterFromFsproj`'s XML parse — which no
    // production code calls. The daemon registers every project through `RegisterProject`
    // (Daemon.fs, from Ionide's MSBuild evaluation), which records source files and
    // references and no framework, so a live daemon's graph answers `None` for every
    // project and this whole freshness apparatus examines nothing at all.
    //
    // The floor cannot fix that — locating a real build output is a change to what the
    // graph is TOLD, not to what it is asked — but it is the difference between a guard
    // that is off and a guard that is off SILENTLY.
    withTempDir "coverage-registerproject" (fun tmpDir ->
        let projPath = System.IO.Path.Combine(tmpDir, "Daemonish.fsproj")
        let srcPath = System.IO.Path.Combine(tmpDir, "Lib.fs")
        System.IO.File.WriteAllText(srcPath, "let x = 1")

        let graph = ProjectGraph()

        graph.RegisterProject(AbsProjectPath.create projPath, [ AbsFilePath.create srcPath ], [])

        let gap = artifactCoverageGap graph
        test <@ gap.IsSome @>
        test <@ gap.Value.Contains "examined 0 of 1" @>
        test <@ gap.Value.Contains "Daemonish" @>)

[<Fact(Timeout = 15000)>]
let ``an empty project graph is reported, not read as a clean tree`` () =
    // The quietest degradation of the lot: with no projects the stale list is empty AND
    // the merkle hashes an empty input, so every such repo shares one constant cache key
    // while looking perfectly healthy. Found by making exactly this mistake in the path
    // filter of an earlier measurement — the count was the only thing that showed.
    let gap = artifactCoverageGap (ProjectGraph())
    test <@ gap.IsSome @>
    test <@ gap.Value.Contains "no projects at all" @>

// ---------------------------------------------------------------------------
// BUILD's own cold-vs-cached ledger parity
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cached build replay leaves an out-of-batch finding standing`` () =
    // The seam regression in PluginFrameworkTests proves the framework replays only
    // what the run captured. It cannot prove what THIS plugin captures, and that is
    // the half a plugin-local clear/report divergence would escape through.
    //
    // BuildPlugin reports and clears exactly one pseudo-file, `<build>`, and never
    // calls ClearAllErrors — so nothing it does is licensed to touch a finding about
    // any other file. Under the deleted blanket `ClearPlugin` the replay wiped the
    // whole `build` slice anyway, and this test is red.
    withOneProjectGraph "build-parity" (fun (graph, srcPath, _dllPath) ->
        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        let host = PluginHost(Unchecked.defaultof<_>, "/tmp", taskCache = cache)
        host.RegisterHandler(BuildPlugin.create "true" "" [] graph [] None [] None)

        // A finding carried from an earlier batch, about a file this build never
        // mentions — the one the blanket destroyed.
        seedOutOfBatch host "build"

        // COLD. A real build runs and mints the cache entry.
        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000
        let coldSummary = terminalSummary host
        test <@ not (coldSummary.Contains "(cached)") @>
        let cold = ledgerSlice host "build"

        // The real run keeps it — the baseline the replay has to reproduce.
        test <@ ledgerHasOutOfBatch host "build" @>

        // WARM. Nothing moved, so this dispatch MUST be served from the cache;
        // asserting the marker is what stops the test passing on a second real build.
        host.EmitFileChanged(SourceChanged [ srcPath ])
        let replayed = waitForCachedReplay host "build" 20000
        test <@ replayed @>

        let cached = ledgerSlice host "build"

        // The sentinel survived the replay ...
        test <@ ledgerHasOutOfBatch host "build" @>
        // ... and so did everything else. Equality, not "both non-empty": the batch's
        // own `<build>` entry replayed correctly throughout the bug's life.
        test <@ cached = cold @>)

// ---------------------------------------------------------------------------
// QA rework — the COPY, which is what the wedge is actually made of.
//
// Everything above asks about a project's OWN assembly: is it there, is it older than
// its sources. The refusals that blocked real merges named something else — a
// dependency assembly that had not been copied into a test project's output directory.
// That predicate lived only in `FsHotWatch.TestPrune`, which this plugin cannot see
// (siblings over core), which is exactly why the rule had to move rather than be
// restated. The rule now lives in core's `OutputCopyFreshness`, so the plugin
// that owns the build cache can ask it.
//
// What it asks is MSBuild's own incremental-copy predicate — same size AND same mtime
// — and not the byte comparison, deliberately. MEASURED on a real two-project build:
// a copy left behind by a refreshed producer is re-emitted by a plain `dotnet build`
// and comes back with size and mtime equal again, while a copy that differs in BYTES
// at equal size and mtime is skipped by that same build and left exactly as it was.
// Gating a cache on the second class would buy a rebuild that provably cannot fix it,
// on every lookup, for ever.
//
// Every absence assertion below is paired with a positive control on the same detector
// over the same tree.
// ---------------------------------------------------------------------------

/// Producer `Lib` ← consumer `App`, each with its own output dir, registered THE WAY
/// THE DAEMON DOES. `settled` chooses what a build left behind: the copy carrying the
/// origin's bytes/size/mtime (what a real `dotnet build` produces, measured), or the
/// copy left behind while the producer's output was refreshed — the merge-flip shape.
///
/// Both projects' DLLs are newer than their sources, so no test here inherits a
/// staleness the mtime gate would have caught anyway.
let private withProducerConsumerGraph
    (label: string)
    (settled: bool)
    (body: ProjectGraph * string * string -> 'a)
    : 'a =
    withTempDir label (fun tmpDir ->
        let now = DateTime.UtcNow

        let mk name =
            let dir = System.IO.Path.Combine(tmpDir, name)
            let outDir = System.IO.Path.Combine(dir, "bin", "Debug", "net10.0")
            System.IO.Directory.CreateDirectory(outDir) |> ignore
            let proj = System.IO.Path.Combine(dir, name + ".fsproj")
            let src = System.IO.Path.Combine(dir, "Lib.fs")
            let dll = System.IO.Path.Combine(outDir, name + ".dll")
            writeMinimalFsproj proj "net10.0" [ "Lib.fs" ]
            System.IO.File.WriteAllText(src, "let x = 1")
            System.IO.File.WriteAllText(dll, name + "-bytes-v2")
            System.IO.File.SetLastWriteTimeUtc(src, now - TimeSpan.FromMinutes 10.0)
            System.IO.File.SetLastWriteTimeUtc(dll, now)
            proj, src, dll

        let libProj, libSrc, libDll = mk "Lib"
        let appProj, appSrc, appDll = mk "App"

        let copy = System.IO.Path.Combine(System.IO.Path.GetDirectoryName appDll, "Lib.dll")

        if settled then
            System.IO.File.WriteAllText(copy, System.IO.File.ReadAllText libDll)
            System.IO.File.SetLastWriteTimeUtc(copy, System.IO.File.GetLastWriteTimeUtc libDll)
        else
            // Same length, so nothing below can be passing on a size difference alone.
            System.IO.File.WriteAllText(copy, "Lib-bytes-v1")
            System.IO.File.SetLastWriteTimeUtc(copy, now - TimeSpan.FromMinutes 5.0)

        let graph = ProjectGraph()
        graph.RegisterProject(AbsProjectPath.create libProj, [ AbsFilePath.create libSrc ], [])

        graph.RegisterProject(
            AbsProjectPath.create appProj,
            [ AbsFilePath.create appSrc ],
            [ AbsProjectPath.create libProj ]
        )

        graph.RegisterProjectOutput(AbsProjectPath.create libProj, libDll)
        graph.RegisterProjectOutput(AbsProjectPath.create appProj, appDll)
        body (graph, libSrc, copy))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a dependency copy the build still owes bypasses the cache`` () =
    // THE MERGE-FLIP WEDGE, at the key. The producer's output was refreshed and the
    // consumer's copy of it was not — and because the merkle is over SOURCES, the
    // stored entry replayed `built N projects (cached)` without running, so nothing
    // ever made the copy. Both sides correct, neither moving.
    withProducerConsumerGraph "replay-copy-pending" false (fun (graph, srcPath, _copy) ->
        let cacheKeyFn = keyOf (BuildPlugin.create "true" "" [] graph [] None [] None)

        let wedged = cacheKeyFn (FileChanged(SourceChanged [ srcPath ]))
        test <@ wedged.IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a settled dependency copy still serves the cache`` () =
    // THE NEGATIVE CONTROL for the test above, on the same fixture with the same
    // detector: a gate that suppressed every key would satisfy the absence half while
    // turning every check in every repo into a full rebuild.
    withProducerConsumerGraph "replay-copy-settled" true (fun (graph, srcPath, _copy) ->
        let cacheKeyFn = keyOf (BuildPlugin.create "true" "" [] graph [] None [] None)

        let served = cacheKeyFn (FileChanged(SourceChanged [ srcPath ]))
        test <@ served.IsSome @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``legacy production wiring refuses a dependency copy the build still owes`` () =
    withProducerConsumerGraph "replay-copy-reportonly" false (fun (graph, srcPath, _copy) ->
        let cacheKeyFn = keyOf (legacyProductionPlugin graph)
        let wedged = cacheKeyFn (FileChanged(SourceChanged [ srcPath ]))
        test <@ wedged.IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``legacy production wiring serves a settled dependency copy`` () =
    // The negative control for the production wiring specifically. Without it,
    // the compatibility path could have become rebuild-every-time and every test above would
    // still pass.
    withProducerConsumerGraph "replay-copy-reportonly-ok" true (fun (graph, srcPath, _copy) ->
        let cacheKeyFn = keyOf (legacyProductionPlugin graph)
        let served = cacheKeyFn (FileChanged(SourceChanged [ srcPath ]))
        test <@ served.IsSome @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a pending dependency copy suppresses the cache LOOKUP only, never the STORE`` () =
    // Same asymmetry `force-rebuild` and the missing-output arm rely on: suppressing
    // the store too would make every recovered build permanently uncacheable.
    withProducerConsumerGraph "replay-copy-store" false (fun (graph, srcPath, _copy) ->
        let cacheKeyFn = keyOf (BuildPlugin.create "true" "" [] graph [] None [] None)

        let lookupKey = cacheKeyFn (FileChanged(SourceChanged [ srcPath ]))

        let storeKey =
            cacheKeyFn (Custom(BuildDone(BuildPassed("x", None), [], TimeSpan.Zero, launchedUnder)))

        test <@ lookupKey.IsNone @>
        test <@ storeKey.IsSome @>)

[<WallClock("timestamp granularity: the sleep makes a later write's mtime or clock reading differ from an earlier one, which the test needs; the assertion is on content or ordering, never on a duration")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build that leaves a dependency copy divergent cannot make cached success replayable`` () =
    // A byte-divergent copy is attributable stale code. A successful subprocess that
    // leaves it divergent does not license replaying the prior success on the next
    // lookup; the build must run again until the copy is actually repaired.
    withProducerConsumerGraph "replay-copy-floor" false (fun (graph, srcPath, copy) ->
        let ranMarker =
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName copy, "build-ran")

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        let host = PluginHost(Unchecked.defaultof<_>, "/tmp", taskCache = cache)
        host.RegisterHandler(BuildPlugin.createWith false "touch" ranMarker [] graph [] None [] None)

        // Warm the cache with a real build that passes and settles nothing.
        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000
        let firstRun = System.IO.File.GetLastWriteTimeUtc ranMarker

        System.Threading.Thread.Sleep 20
        host.EmitFileChanged(SourceChanged [ srcPath ])

        let rebuilt =
            waitUntilTrue (fun () -> System.IO.File.GetLastWriteTimeUtc ranMarker > firstRun) 15000

        test <@ rebuilt @>
        test <@ not ((terminalSummary host).Contains "(cached)") @>
        test <@ System.IO.File.ReadAllText copy = "Lib-bytes-v1" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build that settles the copy restores an ordinary cached replay`` () =
    // The floor's other direction, and what makes the wedge RECOVER rather than merely
    // be reported: when the forced build does re-emit the copy (measured — a plain
    // `dotnet build` of the consumer re-copies a left-behind dependency and leaves size
    // and mtime equal again), the very next dispatch is an ordinary cache hit.
    //
    // `cp` stands in for that copy step, so the recovery is observable without a real
    // MSBuild in a unit test.
    withProducerConsumerGraph "replay-copy-recovers" false (fun (graph, srcPath, copy) ->
        let origin =
            graph.GetAllProjects()
            |> List.pick (fun p ->
                if System.IO.Path.GetFileName(AbsProjectPath.value p) = "Lib.fsproj" then
                    graph.GetCanonicalDllPath p
                else
                    None)

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        let host = PluginHost(Unchecked.defaultof<_>, "/tmp", taskCache = cache)
        // `-p` preserves the timestamp, which is what MSBuild's own copy does and what
        // makes the pair settled afterwards.
        host.RegisterHandler(BuildPlugin.createWith false "cp" $"-p %s{origin} %s{copy}" [] graph [] None [] None)

        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000

        let settled =
            waitUntilTrue (fun () -> System.IO.File.ReadAllText copy = System.IO.File.ReadAllText origin) 15000

        test <@ settled @>

        host.EmitFileChanged(SourceChanged [ srcPath ])

        let replayed =
            waitUntilTrue (fun () -> (terminalSummary host).Contains "(cached)") 15000

        test <@ replayed @>)

// --- A build that FAILED is an answer about the model it failed under ---

/// A ctx whose project graph publishes `generation` as the available model, so the fold
/// can stamp what it earned. Everything else is the shared stub.
let private modelObservingCtx (generation: int64) : PluginCtx<BuildMsg> =
    { stubBuildCtx (fun _ -> SharedClaimed) (fun _ -> false) with
        ProjectGraph =
            { ProjectGraphAccessor.none with
                ObserveModel = fun () -> FsHotWatch.Tests.TestHelpers.fixtureModelOf generation } }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a failed build mints evidence for the model it failed under; a passing one mints none`` () =
    let handler = warmedHandler "echo" "ok" []

    let fold outcome =
        handler.Update
            (modelObservingCtx 4L)
            handler.Init
            (Custom(BuildDone(outcome, [], TimeSpan.Zero, launchedUnder)))
        |> Async.RunSynchronously

    let failedState = fold (BuildOutputFailed [ "error FS0039: not defined" ])

    match (failedState :> ICompletedBuildFailureState).CompletedBuildFailure with
    | Some failure ->
        test <@ failure.Generation = 4L @>
        test <@ not (List.isEmpty failure.FailureReasons) @>
    | None -> failwith "a failed build must earn the answer it already printed"

    // The control: a green build earns a receipt from the runs it enables, not from
    // itself. Minting one here would end an evidence wait on a build that verified
    // nothing — the very vacuous clean this slice removes.
    let passedState = fold (BuildPassed("ok", None))
    test <@ (passedState :> ICompletedBuildFailureState).CompletedBuildFailure.IsNone @>

    // A build that failed under no model answers nothing about the graded one.
    let unobserved =
        handler.Update
            (stubBuildCtx (fun _ -> SharedClaimed) (fun _ -> false))
            handler.Init
            (Custom(BuildDone(BuildOutputFailed [ "error FS0039: not defined" ], [], TimeSpan.Zero, launchedUnder)))
        |> Async.RunSynchronously

    test <@ (unobserved :> ICompletedBuildFailureState).CompletedBuildFailure.IsNone @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a passing build folded over a failed one retires the failure proof`` () =
    let handler = warmedHandler "echo" "ok" []

    let foldFrom state outcome =
        handler.Update (modelObservingCtx 4L) state (Custom(BuildDone(outcome, [], TimeSpan.Zero, launchedUnder)))
        |> Async.RunSynchronously

    let failedState =
        foldFrom handler.Init (BuildOutputFailed [ "error FS0039: not defined" ])

    // Positive control: the predecessor really holds a proof, so the retirement below
    // is a transition, not the initial state read twice.
    test <@ (failedState :> ICompletedBuildFailureState).CompletedBuildFailure.IsSome @>

    // A real successor that passes is the newer answer about the same model. Keeping the
    // old proof would let an evidence wait end on a failure the tree no longer has.
    let recovered = foldFrom failedState (BuildPassed("ok", None))
    test <@ (recovered :> ICompletedBuildFailureState).CompletedBuildFailure.IsNone @>

    // And a later failure mints a fresh proof rather than being masked by the recovery.
    let failedAgain =
        foldFrom recovered (BuildOutputFailed [ "error FS0001: type mismatch" ])

    test <@ (failedAgain :> ICompletedBuildFailureState).CompletedBuildFailure.IsSome @>

// ---------------------------------------------------------------------------
// AUTOMATION-1498 — the PUBLISHED reference assembly (`obj/<cfg>/<tfm>/ref/`), which is
// what every dependent compiles against (`-r:.../obj/<cfg>/<tfm>/ref/X.dll`).
//
// The compiler writes `refint/X.dll`; MSBuild's `CopyRefAssembly` copies it to `ref/X.dll`
// only when the two MVIDs differ. The F# compiler derives a reference assembly's MVID
// from a 32-bit signature hash that folds each file in with `(acc <<< 1) + h + 631`, so a
// file followed by 32 or more others no longer reaches the MVID: change a public
// signature there and `refint` changes while the MVID does not, the copy is skipped, and
// every dependent compiles against the OLD API (measured: FS0003 on a 34-file library).
// These tests stand in for that build with a script that rewrites `refint` and leaves
// `ref` alone, which is exactly what the skipped copy does.
// ---------------------------------------------------------------------------

/// One project `MyLib` with its output newer than its sources, and an
/// `obj/Debug/net10.0/refint` + `ref` pair. `stale` leaves the published `ref` holding
/// other bytes than `refint` (same length, so no size difference does the work); otherwise
/// it holds the same bytes at an OLDER timestamp — what an implementation-only change
/// leaves, since the compiler rewrites `refint` and `CopyRefAssembly` skips the copy.
let private withRefAssemblyGraph
    (label: string)
    (stale: bool)
    (body: ProjectGraph * string * string * string * string -> 'a)
    : 'a =
    withTempDir label (fun tmpDir ->
        let projDir = System.IO.Path.Combine(tmpDir, "MyLib")
        let projPath = System.IO.Path.Combine(projDir, "MyLib.fsproj")
        let srcPath = System.IO.Path.Combine(projDir, "Lib.fs")
        let dllDir = System.IO.Path.Combine(projDir, "bin", "Debug", "net10.0")
        let dllPath = System.IO.Path.Combine(dllDir, "MyLib.dll")
        let objDir = System.IO.Path.Combine(projDir, "obj", "Debug", "net10.0")
        let intermediate = System.IO.Path.Combine(objDir, "refint", "MyLib.dll")
        let published = System.IO.Path.Combine(objDir, "ref", "MyLib.dll")
        System.IO.Directory.CreateDirectory(dllDir) |> ignore

        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName intermediate)
        |> ignore

        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName published)
        |> ignore

        writeMinimalFsproj projPath "net10.0" [ "Lib.fs" ]
        System.IO.File.WriteAllText(srcPath, "let x = 1")
        System.IO.File.WriteAllText(dllPath, "fake-dll")
        System.IO.File.WriteAllText(intermediate, "MyLib-ref-v2")
        System.IO.File.WriteAllText(published, (if stale then "MyLib-ref-v1" else "MyLib-ref-v2"))

        let now = DateTime.UtcNow
        System.IO.File.SetLastWriteTimeUtc(srcPath, now - TimeSpan.FromMinutes 10.0)
        System.IO.File.SetLastWriteTimeUtc(published, now - TimeSpan.FromMinutes 5.0)
        System.IO.File.SetLastWriteTimeUtc(intermediate, now - TimeSpan.FromMinutes 1.0)
        System.IO.File.SetLastWriteTimeUtc(dllPath, now)

        let graph = ProjectGraph()
        graph.RegisterProject(AbsProjectPath.create projPath, [ AbsFilePath.create srcPath ], [])
        graph.RegisterProjectOutput(AbsProjectPath.create projPath, dllPath)
        body (graph, srcPath, intermediate, published, tmpDir))

/// A build stand-in: appends a line to `build-count` per run, then runs `step`.
let private countingBuildScript (tmpDir: string) (step: string) =
    let script = System.IO.Path.Combine(tmpDir, "build.sh")
    let count = System.IO.Path.Combine(tmpDir, "build-count")
    System.IO.File.WriteAllText(script, $"#!/bin/sh\necho ran >> '%s{count}'\n%s{step}\n")

    script,
    (fun () ->
        if System.IO.File.Exists count then
            System.IO.File.ReadAllLines(count).Length
        else
            0)

let private buildFailed (host: PluginHost) =
    match host.GetStatus("build") with
    | Some(Failed _) -> true
    | _ -> false

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a published reference assembly the build left behind bypasses the cache`` () =
    withRefAssemblyGraph "ref-stale-replay" true (fun (graph, srcPath, _, _, _) ->
        let cacheKeyFn = keyOf (BuildPlugin.create "true" "" [] graph [] None [] None)
        test <@ (cacheKeyFn (FileChanged(SourceChanged [ srcPath ]))).IsNone @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a published reference assembly holding the intermediate's bytes serves the cache at any timestamp`` () =
    // The control: after every implementation-only change `refint` is newer than `ref`
    // with the same bytes. Treating that as stale would turn every lookup into a build.
    withRefAssemblyGraph "ref-fresh-replay" false (fun (graph, srcPath, _, _, _) ->
        let cacheKeyFn = keyOf (BuildPlugin.create "true" "" [] graph [] None [] None)
        test <@ (cacheKeyFn (FileChanged(SourceChanged [ srcPath ]))).IsSome @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build that leaves the reference assembly behind is repaired and rebuilt before it can pass`` () =
    withRefAssemblyGraph "ref-stale-rebuild" false (fun (graph, srcPath, intermediate, published, tmpDir) ->
        let marker = System.IO.Path.Combine(tmpDir, "compiled")
        // The first build changes the signature: `refint` gets new bytes, `ref` is skipped.
        let script, runs =
            countingBuildScript
                tmpDir
                $"if [ ! -e '%s{marker}' ]; then printf 'MyLib-ref-v3' > '%s{intermediate}'; touch '%s{marker}'; fi"

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        host.RegisterHandler(BuildPlugin.create "sh" script [] graph [] None [] None)
        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000

        test <@ System.IO.File.ReadAllText published = "MyLib-ref-v3" @>
        // The build that compiled dependents against the old API is not the answer: a
        // second build runs against the repaired reference assembly.
        test <@ runs () = 2 @>
        test <@ not (buildFailed host) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a reference assembly the build keeps leaving behind fails the build`` () =
    withRefAssemblyGraph "ref-stale-persists" false (fun (graph, srcPath, intermediate, _, tmpDir) ->
        let count = System.IO.Path.Combine(tmpDir, "build-count")
        // Every build writes `refint` bytes no earlier build wrote.
        let script, runs =
            countingBuildScript tmpDir $"printf 'MyLib-ref-%%03d' $(wc -l < '%s{count}') > '%s{intermediate}'"

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        host.RegisterHandler(BuildPlugin.create "sh" script [] graph [] None [] None)
        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000

        test <@ buildFailed host @>
        test <@ (terminalSummary host).Contains "stale" @>
        // Bounded: one repair and one rebuild, never a loop.
        test <@ runs () = 2 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a stale reference assembly from an earlier build is repaired before the build runs`` () =
    withRefAssemblyGraph "ref-stale-prebuild" true (fun (graph, srcPath, _, published, tmpDir) ->
        let script, runs = countingBuildScript tmpDir ":"
        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        host.RegisterHandler(BuildPlugin.create "sh" script [] graph [] None [] None)
        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000

        test <@ System.IO.File.ReadAllText published = "MyLib-ref-v2" @>
        test <@ runs () = 1 @>
        test <@ not (buildFailed host) @>)

// ---------------------------------------------------------------------------
// AUTOMATION-1518 — a repair that recompiles a dependent can leave THAT project's
// reference assembly behind, so one repair-and-rebuild is not enough; and a red that
// describes the outputs may not outlive them in the task cache.
// ---------------------------------------------------------------------------

/// A chain Lib <- Mid <- App, each with an output newer than its sources and a settled
/// `refint`/`ref` pair. The body gets the graph, a source file and each project's
/// (intermediate, published) pair in dependency order.
let private withRefAssemblyChain (label: string) (body: ProjectGraph * string * (string * string) list * string -> 'a) =
    withTempDir label (fun tmpDir ->
        let graph = ProjectGraph()
        let now = DateTime.UtcNow

        let register (name: string) (deps: AbsProjectPath list) =
            let dir = System.IO.Path.Combine(tmpDir, name)
            let projPath = System.IO.Path.Combine(dir, name + ".fsproj")
            let srcPath = System.IO.Path.Combine(dir, "Lib.fs")
            let dllPath = System.IO.Path.Combine(dir, "bin", "Debug", "net10.0", name + ".dll")
            let objDir = System.IO.Path.Combine(dir, "obj", "Debug", "net10.0")
            let intermediate = System.IO.Path.Combine(objDir, "refint", name + ".dll")
            let published = System.IO.Path.Combine(objDir, "ref", name + ".dll")

            for path in [ dllPath; intermediate; published ] do
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName path)
                |> ignore

            writeMinimalFsproj projPath "net10.0" [ "Lib.fs" ]
            System.IO.File.WriteAllText(srcPath, $"module %s{name}")
            System.IO.File.WriteAllText(dllPath, "fake-dll")
            System.IO.File.WriteAllText(intermediate, "ref-v1")
            System.IO.File.WriteAllText(published, "ref-v1")
            System.IO.File.SetLastWriteTimeUtc(srcPath, now - TimeSpan.FromMinutes 10.0)
            System.IO.File.SetLastWriteTimeUtc(intermediate, now - TimeSpan.FromMinutes 5.0)
            System.IO.File.SetLastWriteTimeUtc(published, now - TimeSpan.FromMinutes 5.0)
            System.IO.File.SetLastWriteTimeUtc(dllPath, now)

            let project = AbsProjectPath.create projPath
            graph.RegisterProject(project, [ AbsFilePath.create srcPath ], deps)
            graph.RegisterProjectOutput(project, dllPath)
            project, srcPath, (intermediate, published)

        let lib, libSrc, libPair = register "Lib" []
        let mid, _, midPair = register "Mid" [ lib ]
        let _, _, appPair = register "App" [ mid ]
        body (graph, libSrc, [ libPair; midPair; appPair ], tmpDir))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a repair whose rebuild leaves the next project behind converges up the dependency chain`` () =
    withRefAssemblyChain "ref-chain-converges" (fun (graph, srcPath, pairs, tmpDir) ->
        let count = System.IO.Path.Combine(tmpDir, "build-count")

        // Each build rewrites the next project's `refint` only: what a repaired reference
        // assembly does to the dependent it makes out of date.
        let writes =
            pairs
            |> List.mapi (fun i (intermediate, _) ->
                $"[ \"$(wc -l < '%s{count}')\" -eq %d{i + 1} ] && printf 'ref-v2' > '%s{intermediate}'")
            |> String.concat "\n"

        let script, runs = countingBuildScript tmpDir $"%s{writes}\n:"
        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        host.RegisterHandler(BuildPlugin.create "sh" script [] graph [] None [] None)
        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000

        test <@ not (buildFailed host) @>
        // One build per tier of the chain, plus the one that finds nothing left to repair.
        test <@ runs () = 4 @>

        for intermediate, published in pairs do
            test <@ System.IO.File.ReadAllBytes intermediate = System.IO.File.ReadAllBytes published @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a reference assembly that never settles fails naming why the repair stopped`` () =
    withRefAssemblyGraph "ref-never-settles" false (fun (graph, srcPath, intermediate, _, tmpDir) ->
        let count = System.IO.Path.Combine(tmpDir, "build-count")

        let script, _ =
            countingBuildScript tmpDir $"printf 'MyLib-ref-%%03d' $(wc -l < '%s{count}') > '%s{intermediate}'"

        let host = PluginHost.create (Unchecked.defaultof<_>) tmpDir
        host.RegisterHandler(BuildPlugin.create "sh" script [] graph [] None [] None)
        host.EmitFileChanged(SourceChanged [ srcPath ])
        waitForTerminalStatus host "build" 20000

        let messages =
            host.GetErrorsByPlugin("build")
            |> Map.toList
            |> List.collect snd
            |> List.map (fun e -> e.Message)

        test
            <@
                messages
                |> List.exists (fun m -> m.Contains "repaired" && m.Contains "1 time(s)")
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a stale-artifact red is not replayed from the task cache once its cause is gone`` () =
    withRefAssemblyGraph "ref-stale-red-no-replay" false (fun (graph, srcPath, intermediate, _, tmpDir) ->
        let count = System.IO.Path.Combine(tmpDir, "build-count")
        let objDir = System.IO.Path.Combine(tmpDir, "MyLib", "obj")
        let settled = System.IO.Path.Combine(tmpDir, "settled")

        // Every build leaves the reference assembly behind until the tree is settled.
        let script, runs =
            countingBuildScript
                tmpDir
                $"[ -e '%s{settled}' ] || printf 'MyLib-ref-%%03d' $(wc -l < '%s{count}') > '%s{intermediate}'"

        let cache =
            FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache

        let host = PluginHost(Unchecked.defaultof<_>, tmpDir, taskCache = cache)
        host.RegisterHandler(BuildPlugin.create "sh" script [] graph [] None [] None)

        let red = beginAwaitBuildVerdict host (fun s -> s.Contains "stale")
        host.EmitFileChanged(SourceChanged [ srcPath ])
        test <@ red.Wait HangWaitMs @>
        let runsWhileRed = runs ()

        // The cause is gone: `obj/` deleted, as the diagnostic recommends, and the sources
        // untouched, so the merkle the red was stored under has not moved.
        System.IO.File.WriteAllText(settled, "")
        System.IO.Directory.Delete(objDir, true)

        let next = beginAwaitBuildVerdict host (fun _ -> true)
        host.EmitFileChanged(SourceChanged [ srcPath ])
        test <@ next.Wait HangWaitMs @>

        test
            <@
                terminalSummaryOf next.Result
                |> Option.exists (fun s -> not (s.Contains "(cached)"))
            @>

        test <@ runs () > runsWhileRed @>
        test <@ not (buildFailed host) @>)

/// A daemon over `repo` whose task cache is `store` on disk builds `file` once, with
/// `script`. The status it ends in, and the number of entries `store` then holds.
let private buildInNewDaemon (store: string) (repo: string) (script: string) (file: string) =
    let cache = FsHotWatch.FileTaskCache.FileTaskCache(store, repoRoot = repo)

    let host =
        PluginHost(Unchecked.defaultof<_>, repo, taskCache = (cache :> FsHotWatch.TaskCache.ITaskCache))

    host.RegisterHandler(BuildPlugin.create "sh" script [] (ProjectGraph()) [] None [] None)
    let verdict = beginAwaitBuildVerdict host (fun _ -> true)
    host.EmitFileChanged(SourceChanged [ file ])
    test <@ verdict.Wait HangWaitMs @>
    // The entry is written after the status is reported.
    waitForQuiescent host HangWaitMs
    verdict.Result, cache.Stats.EntryCount

let private isRed (status: PluginStatus) =
    match status with
    | PluginStatus.Failed _ -> true
    | _ -> false

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("exit 124")>]
// What MSBuild printed when heavy-run stopped a build at its limit (2026-12-26).
[<InlineData("echo 'MSBUILD : error MSB4166: Child node \"11\" exited prematurely. Shutting down.'; exit 124")>]
[<InlineData("echo 'Lib.fs(1,1): warning FS0040: only a warning'; exit 1")>]
let ``a red build without an error line about its inputs is not stored, and a second daemon builds again``
    (ending: string)
    =
    withTempDir "build-no-error-line" (fun dir ->
        let script, runs = countingBuildScript dir ending
        let store = System.IO.Path.Combine(dir, "store")

        let build () =
            buildInNewDaemon store dir script (System.IO.Path.Combine(dir, "Lib.fs"))

        let first, stored = build ()
        test <@ isRed first @>
        test <@ stored = 0 @>

        let second, _ = build ()
        test <@ isRed second @>
        test <@ runs () = 2 @>)

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("Lib.fs(1,1): error FS0001: Bad type")>]
[<InlineData("Lib.fsproj : error NU1101: Unable to find package Nope")>]
let ``a build that failed with an error line is stored, and a second daemon replays it`` (line: string) =
    withTempDir "build-error-line" (fun dir ->
        let script, runs = countingBuildScript dir $"echo '%s{line}'; exit 1"
        let store = System.IO.Path.Combine(dir, "store")

        let build () =
            buildInNewDaemon store dir script (System.IO.Path.Combine(dir, "Lib.fs"))

        let first, stored = build ()
        test <@ isRed first @>
        test <@ stored = 1 @>

        let second, _ = build ()
        test <@ isRed second @>
        test <@ runs () = 1 @>)

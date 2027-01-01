module FsHotWatch.Tests.ColdCheckFixture

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Text.Json
open Xunit
open FsHotWatch.Cli
open FsHotWatch.Ipc
open FsHotWatch.Tests.TestHelpers

// real cold, filtered and confirm command scenarios share only process
// ownership and fixture construction. No seeded fshw state supplies evidence:
// every verdict a scenario reads was earned by a real command over real tests.
// This does not decide the separate explicit-baseline CLI policy.

type private Child =
    {
        Process: Process
        Stdout: System.Threading.Tasks.Task<string>
        /// Each line of stderr as it arrives, where a daemon logs; `Stderr` is all of it, once the
        /// stream has closed.
        StderrLines: ConcurrentQueue<string>
        Stderr: System.Threading.Tasks.Task<string>
    }

let private readLines (stream: StreamReader) (lines: ConcurrentQueue<string>) =
    task {
        let mutable line = ""

        while not (isNull line) do
            let! next = stream.ReadLineAsync()
            line <- next

            if not (isNull line) then
                lines.Enqueue line

        return String.concat "\n" lines
    }

let private start (environment: (string * string) list) root executable (arguments: string list) =
    let info = ProcessStartInfo(executable: string)
    info.WorkingDirectory <- root
    info.UseShellExecute <- false
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    // Child-local settings: nested fixture builds must not leave reusable SDK
    // servers behind after the directly owned command/daemon has exited.
    info.Environment["MSBUILDDISABLENODEREUSE"] <- "1"
    info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] <- "0"

    for name, value in environment do
        info.Environment[name] <- value

    arguments |> List.iter info.ArgumentList.Add
    let childProcess = Process.Start info
    let stderrLines = ConcurrentQueue<string>()

    { Process = childProcess
      Stdout = childProcess.StandardOutput.ReadToEndAsync()
      StderrLines = stderrLines
      Stderr = readLines childProcess.StandardError stderrLines }

let private disposeChild child =
    try
        if not child.Process.HasExited then
            // This handle comes directly from Process.Start above, never a shared
            // pidfile or a process-name search. Reap only this owned process tree.
            child.Process.Kill(entireProcessTree = true)

        Assert.True(child.Process.WaitForExit(HangWaitMs), "owned CLI child did not exit after cleanup")
    finally
        child.Process.Dispose()

// One 840-second work budget leaves 60 seconds inside each 900-second xUnit
// timeout for bounded process reaping and temporary-directory cleanup.
[<Literal>]
let private WorkBudgetMs = 840000L

let budget () = Stopwatch.StartNew()

let remaining (clock: Stopwatch) cap =
    let left = WorkBudgetMs - clock.ElapsedMilliseconds
    Assert.True(left > 0L, "cold-check scenario exhausted its overall work budget")
    int (min (int64 cap) left)

let private output clock child =
    Assert.True(child.Stdout.Wait(remaining clock 10000), "owned child's stdout did not close")
    Assert.True(child.Stderr.Wait(remaining clock 10000), "owned child's stderr did not close")
    child.Stdout.Result + "\n" + child.Stderr.Result

/// `run`, with `environment` added to what the child inherits.
let runWith environment clock root executable arguments =
    let child = start environment root executable arguments

    try
        Assert.True(child.Process.WaitForExit(remaining clock Int32.MaxValue), $"timed out: {executable} {arguments}")
        child.Process.ExitCode, output clock child
    finally
        disposeChild child

let run clock root executable arguments =
    runWith [] clock root executable arguments

let cliAssembly () =
    let assembly =
        FsHotWatch.TestRoots.BuildOutput.path "src/FsHotWatch.Cli" "FsHotWatch.Cli.dll"

    Assert.True(File.Exists assembly, $"build the real CLI before running this integration test: {assembly}")
    assembly

let project =
    $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Value.fs" />
    <Compile Include="Tests.fs" />
  </ItemGroup>
  <ItemGroup>
    %s{RepositoryPins.fsharpCore}
    %s{RepositoryPins.reference "xunit.v3"}
    %s{RepositoryPins.reference "xunit.v3.mtp-v2"}
    %s{RepositoryPins.reference "Microsoft.Testing.Extensions.CodeCoverage"}
  </ItemGroup>
</Project>
"""

let config =
    """{
  "build": { "command": "dotnet", "args": "build tests/ColdProbe/ColdProbe.fsproj --disable-build-servers" },
  "format": false,
  "lint": false,
  "tests": {
    "beforeRun": "dotnet build tests/ColdProbe/ColdProbe.fsproj --disable-build-servers",
    "projects": [{
      "project": "ColdProbe",
      "command": "dotnet",
      "args": "run --project tests/ColdProbe/ColdProbe.fsproj --no-build --",
      "filterTemplate": "--filter-class {classes}",
      "classJoin": " "
    }]
  }
}
"""

let git clock root args =
    let code, text = run clock root "git" args
    Assert.True((code = 0), text)

let commit clock root message =
    git clock root [ "add"; "." ]

    git
        clock
        root
        [ "-c"
          "user.name=Cold Check Fixture"
          "-c"
          "user.email=fixture@example.invalid"
          "-c"
          "commit.gpgsign=false"
          "commit"
          "--quiet"
          "-m"
          message ]

let initialize clock root =
    File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\nobj/\n.fshw/\nlogs/\nfixture-receipts/\n")
    git clock root [ "init"; "--quiet" ]
    commit clock root "baseline"

let writeValue directory name expression =
    File.WriteAllText(Path.Combine(directory, "Value.fs"), $"module {name}.Value\nlet answer () = {expression}\n")

let markerPath root name =
    Path.Combine(root, "fixture-receipts", name + ".txt")

let testSource name =
    $"""module {name}.Tests
open System.IO
open Xunit
[<Fact>]
let ``observes the selected source value`` () =
    Assert.Equal(2, {name}.Value.answer ())
    // Observation output must stay outside the src/tests tree being gated.
    let receipts = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "fixture-receipts"))
    Directory.CreateDirectory receipts |> ignore
    File.WriteAllText(Path.Combine(receipts, "{name}.txt"), "observed 2")
"""

/// How an owned daemon ended.
[<RequireQualifiedAccess>]
type private DaemonEnd =
    /// It exited: on its own, or because it was asked to.
    | Exited
    /// It was still running when the fixture stopped waiting, so its log may end early.
    | Killed of why: string

/// Ask the owned daemon to stop and wait for it as long as the test's clock allows. A daemon
/// disposes its plugins and logs its check-record tally after it accepts the request, and on
/// a machine with no idle CPU that outlasts any fixed wait short enough to look reasonable
/// (FSHW-167). It is reaped however this ends.
let private stopDaemon (clock: Stopwatch) pipe (daemon: Child) =
    let asking = Stopwatch.StartNew()
    // Not `remaining`, which fails the test: an exhausted budget is an answer here.
    let left cap =
        int (min (int64 cap) (max 0L (WorkBudgetMs - clock.ElapsedMilliseconds)))

    // A request that failed settles nothing: the pipe may have been too busy to accept it, or
    // the daemon may have taken it and closed the pipe before its answer arrived. So wait a
    // moment for the exit, then ask again.
    let rec askUntilExited () =
        let request =
            try
                Async.RunSynchronously(IpcClient.shutdown pipe, left Int32.MaxValue) |> ignore

                Ok()
            with failure ->
                Error failure.Message

        let wait =
            match request with
            | Ok() -> Int32.MaxValue
            | Error _ -> 1000

        if daemon.Process.WaitForExit(left wait) then
            DaemonEnd.Exited
        else
            match request with
            | Error _ when left 1 > 0 -> askUntilExited ()
            | Ok() -> killed "it accepted the request to stop"
            | Error why -> killed $"the last request to stop failed (%s{why})"

    and killed request =
        DaemonEnd.Killed
            $"%s{request} and it was still running %.0f{asking.Elapsed.TotalSeconds} s after it was first asked, when the test's work budget ran out"

    try
        if daemon.Process.HasExited then
            DaemonEnd.Exited
        elif left 1 = 0 then
            DaemonEnd.Killed "the test's work budget had already run out"
        else
            askUntilExited ()
    finally
        disposeChild daemon

/// The daemon's own output, once it has been reaped.
let private daemonLog (daemon: Child) =
    try
        if daemon.Stdout.Wait(5000) && daemon.Stderr.Wait(5000) then
            daemon.Stdout.Result + "\n" + daemon.Stderr.Result
        else
            "(the daemon's output streams did not close)"
    with readFailure ->
        $"(the daemon's output could not be read: %s{readFailure.Message})"

/// The daemon log's last `NO FILE EVENTS` line, unless a later line says that the stream's events
/// came late or were dropped. `StreamCanary` writes the three lines.
let private unresolvedStall (log: string) : string option =
    // slop: allow the daemon's output is text and holds no structured form of these lines. What is
    // found is only quoted, and DeclaredFileCommandTests feeds this the lines StreamCanary builds.
    log.Split '\n'
    |> Array.fold
        (fun stall line ->
            if line.Contains "NO FILE EVENTS for " then
                Some(line.Trim())
            elif
                line.Contains "FILE EVENTS WERE LATE, not lost, for "
                || line.Contains "FILE EVENTS WERE DROPPED for "
            then
                None
            else
                stall)
        None

/// What a test whose body threw `failure` ends with, once its daemon has stopped. A skip stays a
/// skip and a failure a failure, whatever the log holds: a skip only quotes an unresolved stall
/// from it, and a failure carries all of it.
let withDaemonLog (log: string) (failure: exn) : exn =
    match failure with
    | :? Xunit.Sdk.SkipException as skipped ->
        match unresolvedStall log with
        | None -> skipped
        | Some stall ->
            // The message starts with xUnit's skip marker, which `ForSkip` adds again.
            let reason = skipped.Message.Substring Xunit.v3.DynamicSkipToken.Value.Length
            Xunit.Sdk.SkipException.ForSkip $"%s{reason}. The daemon's log: %s{stall}"
    | _ -> Exception($"%s{failure.Message}\n\n--- owned daemon output ---\n%s{log}", failure)

/// Own a foreground daemon in `root` for `body`, then stop it. `requireCold`: no earlier daemon
/// has run here. `body` also gets a question to ask while the daemon runs: has it logged this
/// message? The body's result, and the daemon's own output once it has stopped.
let private withOwnedDaemon requireCold clock root (body: string -> (string -> bool) -> 'T) =
    if requireCold then
        Assert.False(Directory.Exists(Path.Combine(root, ".fshw")))

    let cli = cliAssembly ()
    // The child CLI hashes its physical working directory. Path.GetFullPath
    // leaves macOS /var symlinks intact, so resolve it through an owned child.
    let directoryCode, physicalDirectory = run clock root "/bin/pwd" [ "-P" ]
    Assert.True((directoryCode = 0), physicalDirectory)
    let pipe = Program.computePipeName (physicalDirectory.Trim())
    // Program.Start synchronously runs RunWithIpc. Own that foreground daemon,
    // never the detached launcher used by ensureDaemon.
    let daemon = start [] root "dotnet" [ cli; "start" ]

    let outcome =
        try
            let listening =
                waitUntilTrue (fun () -> daemon.Process.HasExited || IpcClient.isRunning pipe) (remaining clock 120000)

            Assert.True(listening, "owned cold daemon did not open its IPC endpoint")

            if daemon.Process.HasExited then
                Assert.Fail(output clock daemon)

            Assert.Equal(string daemon.Process.Id, File.ReadAllText(Path.Combine(root, ".fshw", "daemon.pid")))

            let logged (message: string) =
                // slop: allow the daemon's log is text. Callers pass a message built by the product's
                // own function for it, and a line is that message after its tag and time.
                daemon.StderrLines
                |> Seq.exists (fun line -> line.EndsWith(message, StringComparison.Ordinal))

            Ok(body cli logged)
        with failure ->
            Error failure

    match outcome, stopDaemon clock pipe daemon with
    | Ok result, DaemonEnd.Exited ->
        // Reaped: its streams have closed.
        result, output clock daemon
    | Ok _, DaemonEnd.Killed why ->
        failwith $"the owned daemon was KILLED: %s{why}\n\n--- owned daemon output ---\n%s{daemonLog daemon}"
    // The verdict says WHAT refused; only the daemon's own log says what its plugins
    // did to get there, and the scenario's temporary directory is deleted with it.
    | Error failure, DaemonEnd.Exited -> raise (withDaemonLog (daemonLog daemon) failure)
    // The kill comes first in the message: xUnit skips on any message that starts with its skip
    // marker, and a killed daemon must fail the test even when its body ended in a skip.
    | Error failure, DaemonEnd.Killed why ->
        let killed =
            $"The owned daemon was KILLED: %s{why}\n\nBefore that, the test ended with: %s{failure.Message}"

        raise (withDaemonLog (daemonLog daemon) (Exception(killed, failure)))

/// `withOwnedDaemon` for a body that reads nothing of the daemon's log while it runs.
let withDaemonOutput requireCold clock root (body: string -> 'T) =
    withOwnedDaemon requireCold clock root (fun cli _ -> body cli)

/// Own a foreground daemon in a tree no daemon has run in, for `body`.
let withDaemon clock root body =
    withDaemonOutput true clock root body |> fst

/// `withDaemon`, for a body that also asks whether the running daemon has logged a message.
let withDaemonLogging clock root body =
    withOwnedDaemon true clock root body |> fst

/// Run one verb against the owned daemon and read the verdict it left behind.
let private verb clock root cli (name: string) (flags: string list) =
    let code, text = run clock root "dotnet" ([ cli; name; "--agent" ] @ flags)
    let path = Path.Combine(root, ".fshw", "verdict.json")
    Assert.True(File.Exists path, $"{name} did not produce a verdict:\n{text}")
    use document = JsonDocument.Parse(File.ReadAllText path)
    let verdict = document.RootElement.Clone()
    Assert.Equal(name, verdict.GetProperty("command").GetString())
    // A compile failure cannot satisfy a negative test-evidence control.
    Assert.Contains(
        verdict.GetProperty("plugins").EnumerateArray(),
        fun (plugin: JsonElement) ->
            plugin.GetProperty("name").GetString() = "build"
            && plugin.GetProperty("outcome").GetString() = "ok"
    )

    code, text, verdict

let check clock root cli = verb clock root cli "check" []

let confirm clock root cli flags = verb clock root cli "confirm" flags

let assertScope kind ran total (verdict: JsonElement) =
    let scope = verdict.GetProperty("scope")
    Assert.Equal<string>(kind, scope.GetProperty("kind").GetString())
    Assert.Equal<int>(ran, scope.GetProperty("ranProjects").GetInt32())
    Assert.Equal<int>(total, scope.GetProperty("totalProjects").GetInt32())

let assertGreen ((code, text, verdict): int * string * JsonElement) =
    Assert.True((code = 0), text + "\n" + verdict.GetRawText())
    Assert.Equal("green", verdict.GetProperty("outcome").GetProperty("kind").GetString())

let assertSuite name passed failed (verdict: JsonElement) =
    Assert.Contains(
        verdict.GetProperty("suites").EnumerateArray(),
        fun (suite: JsonElement) ->
            suite.GetProperty("project").GetString() = name
            && suite.GetProperty("passed").GetInt32() = passed
            && suite.GetProperty("failed").GetInt32() = failed
            && suite.GetProperty("total").GetInt32() = passed + failed
    )

let snapshotRunIds root =
    let directory = Path.Combine(root, ".fshw", "test-runs")
    Assert.True(Directory.Exists directory, "successful fixture checks must have produced run directories")

    Directory.EnumerateDirectories directory
    |> Seq.map Path.GetFileName
    |> Set.ofSeq

let private assertFreshReport (root: string) (runId: string) (name: string) (suite: JsonElement) =
    // The actual upstream verdict stores repo-relative CTRF paths under its
    // declared run ID. Bind the file we read to that exact new run and project.
    Guid.ParseExact(runId, "N") |> ignore
    let relative = suite.GetProperty("ctrf").GetString()
    Assert.False(Path.IsPathRooted relative)
    let actual = Path.GetFullPath(Path.Combine(root, relative))

    let expected =
        Path.GetFullPath(Path.Combine(root, ".fshw", "test-runs", runId, name + ".ctrf.json"))

    Assert.Equal(expected, actual)
    Assert.Equal(1, suite.GetProperty("total").GetInt32())
    Assert.Equal(1, suite.GetProperty("passed").GetInt32())
    Assert.Equal(0, suite.GetProperty("failed").GetInt32())
    Assert.Equal(0, suite.GetProperty("skipped").GetInt32())

    use document = JsonDocument.Parse(File.ReadAllText actual)
    let results = document.RootElement.GetProperty("results")
    let summary = results.GetProperty("summary")
    Assert.Equal(1, summary.GetProperty("tests").GetInt32())
    Assert.Equal(1, summary.GetProperty("passed").GetInt32())

    for field in [ "failed"; "skipped"; "pending"; "other" ] do
        Assert.Equal(0, summary.GetProperty(field).GetInt32())

    let test = Assert.Single(results.GetProperty("tests").EnumerateArray())
    Assert.Equal("passed", test.GetProperty("status").GetString())
    Assert.Equal(name + ".Tests", test.GetProperty("extra").GetProperty("type").GetString())
    Assert.Equal("observes the selected source value", test.GetProperty("extra").GetProperty("method").GetString())

let assertFreshFullPair root (priorRunIds: Set<string>) (verdict: JsonElement) =
    assertScope "full" 2 2 verdict

    let newRuns =
        verdict.GetProperty("runs").EnumerateArray()
        |> Seq.filter (fun run -> not (priorRunIds.Contains(run.GetProperty("runId").GetString())))
        |> Seq.toList

    Assert.NotEmpty newRuns

    for name in [ "ColdA"; "ColdB" ] do
        let receipts =
            newRuns
            |> List.collect (fun run ->
                run.GetProperty("suites").EnumerateArray()
                |> Seq.filter (fun suite -> suite.GetProperty("project").GetString() = name)
                |> Seq.map (fun suite -> run.GetProperty("runId").GetString(), suite)
                |> Seq.toList)

        Assert.True(not receipts.IsEmpty, $"full recovery did not freshly execute {name}")

        for runId, suite in receipts do
            assertFreshReport root runId name suite

            Assert.Contains(
                verdict.GetProperty("suites").EnumerateArray(),
                fun flat ->
                    flat.GetProperty("project").GetString() = name
                    && flat.GetProperty("ctrf").GetString() = suite.GetProperty("ctrf").GetString()
                    && flat.GetProperty("passed").GetInt32() = 1
                    && flat.GetProperty("total").GetInt32() = 1
                    && flat.GetProperty("failed").GetInt32() = 0
                    && flat.GetProperty("skipped").GetInt32() = 0
            )

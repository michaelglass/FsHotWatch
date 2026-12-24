module FsHotWatch.Tests.TestHelpers

open System
open System.Diagnostics
open System.IO
open System.Threading
open FSharp.Compiler.CodeAnalysis
open FsHotWatch.Events

/// Shared FSharpChecker for tests that only need basic compilation.
/// Lazy so it's only created if actually used.
let sharedChecker =
    lazy FSharpChecker.Create(projectCacheSize = 200, keepAssemblyContents = true, keepAllBackgroundResolutions = true)

/// A script's project options as a .NET Core project sees them. Every scripted fixture in
/// the suites builds its options here, because `GetProjectOptionsFromScript` defaults to
/// `assumeDotNetFramework = true`: a fixture that left the argument out referenced the
/// .NET Framework, and its scratch file got a real FCS error whenever the test ran alone
/// (AUTOMATION-1653). `ScriptOptionsGuardTests` keeps every other direct call out of
/// `tests/` (AUTOMATION-1654).
let scriptProjectOptions (checker: FSharpChecker, script: string, source: FSharp.Compiler.Text.ISourceText) =
    checker.GetProjectOptionsFromScript(script, source, assumeDotNetFramework = false)

/// Every `PackageVersion` in this repository's Directory.Packages.props: package to version.
let centralPins () : Map<string, string> =
    let props =
        System.Xml.Linq.XDocument.Load(
            Path.Combine(FsHotWatch.TestRoots.RepositoryTree.root (), "Directory.Packages.props")
        )

    props.Descendants(System.Xml.Linq.XName.Get "PackageVersion")
    |> Seq.map (fun element ->
        element.Attribute(System.Xml.Linq.XName.Get "Include").Value,
        element.Attribute(System.Xml.Linq.XName.Get "Version").Value)
    |> Map.ofSeq

/// The pinned g-research analyzers in the NuGet cache. A test that loads them asserts the
/// directory is there: an analyzer path that does not exist loads nothing and says so nowhere.
let gResearchAnalyzerDir () : string =
    let version = centralPins().["G-Research.FSharp.Analyzers"].ToLowerInvariant()
    FsHotWatch.TestRoots.NuGetCache.path $"g-research.fsharp.analyzers/%s{version}/analyzers/dotnet/fs"

/// `message` as the analyzer SDK reports it from the analyzer named `analyzer`.
let reportedBy (analyzer: string) (message: FSharp.Analyzers.SDK.Message) : FSharp.Analyzers.SDK.AnalyzerMessage =
    { Message = message
      Name = analyzer
      AssemblyPath = "/fixture/Fixture.Analyzers.dll"
      ShortDescription = None
      HelpUri = None }

let private fixtureFile =
    Path.Combine(FsHotWatch.TestRoots.TestRoot.pathOnlyBase, "fshw-fixture", "Fixture.fsx")

let private fixtureSource =
    FSharp.Compiler.Text.SourceText.ofString "module Fixture\nlet value = 1\n"

/// The project options of a one-line script, made once and shared: what a fixture result
/// was checked under when the plugin under test only needs options to exist.
let private fixtureScriptOptions =
    lazy
        (scriptProjectOptions (sharedChecker.Value, fixtureFile, fixtureSource)
         |> Async.RunSynchronously
         |> fst)

/// A real parse and type check of that script, made once and shared: the FCS objects a
/// fixture result carries when the plugin under test only needs a live check to exist.
let private fixtureChecked =
    lazy
        (let checker = sharedChecker.Value
         let file = fixtureFile
         let source = fixtureSource
         let options = fixtureScriptOptions.Value

         match
             checker.ParseAndCheckFileInProject(file, 0, source, options)
             |> Async.RunSynchronously
         with
         | parse, FSharpCheckFileAnswer.Succeeded check -> parse, check
         | _, FSharpCheckFileAnswer.Aborted -> failwith "the fixture script's check was aborted")

/// A real parse of a one-line file, made once and shared; cheaper than `fixtureChecked`, so a
/// fixture that is only parsed never pays for a type check.
let private fixtureParsed =
    lazy
        (sharedChecker.Value.ParseFile(
            "Fixture.fs",
            FSharp.Compiler.Text.SourceText.ofString "module Fixture\nlet value = 1\n",
            { FSharpParsingOptions.Default with
                SourceFiles = [| "Fixture.fs" |] }
         )
         |> Async.RunSynchronously)

/// The shared fixture's parse results.
let fixtureParse () : FSharpParseFileResults = fixtureParsed.Value

/// The shared fixture's type-check results.
let fixtureCheck () : FSharpCheckFileResults = snd fixtureChecked.Value

/// The project options the shared fixture was checked under.
let fixtureOptions () : FSharpProjectOptions = fixtureScriptOptions.Value

/// A completed check of the shared fixture.
let fixtureFullCheck () : FileCheckState = FullCheck fixtureChecked.Value

/// An aborted check of the shared fixture: its parse alone.
let fixtureParseOnly () : FileCheckState = ParseOnly(fixtureParse ())

/// A real check of the fixture script edited to carry one warning (an incomplete match), made
/// once and shared: a completed check whose FCS signature differs from `fixtureFullCheck`'s,
/// under the same options.
let private fixtureWarnedChecked =
    lazy
        (let source =
            FSharp.Compiler.Text.SourceText.ofString "module Fixture\nlet value x = match x with | 1 -> 0\n"

         match
             sharedChecker.Value.ParseAndCheckFileInProject(fixtureFile, 1, source, fixtureScriptOptions.Value)
             |> Async.RunSynchronously
         with
         | parse, FSharpCheckFileAnswer.Succeeded check -> parse, check
         | _, FSharpCheckFileAnswer.Aborted -> failwith "the warned fixture script's check was aborted")

/// A completed check of the fixture with one warning: another FCS signature than `fixtureFullCheck`.
let fixtureWarnedFullCheck () : FileCheckState = FullCheck fixtureWarnedChecked.Value

/// Every file matching `pattern` under `root`, recursively, as full paths — through
/// `SafeWalk`, never `SearchOption.AllDirectories`, which follows directory symlinks
/// (FSHW-WALK-001). A directory named in `excluded` is not walked; neither is a
/// symlinked one. A missing root is empty. A directory the walk could NOT see fails
/// the test rather than reading as empty: an assertion that a tree holds no such file
/// must not pass because the tree could not be read.
let filesUnder (excluded: Set<string>) (pattern: string) (root: string) : string list =
    let result = FsHotWatch.SafeWalk.walk excluded pattern root

    if not (List.isEmpty result.Skipped) then
        let holes =
            result.Skipped
            |> List.map FsHotWatch.SafeWalk.describeSkip
            |> String.concat "; "

        failwith $"walk of %s{root} could not see: %s{holes}"

    result.Files |> List.map _.FullName

/// `filesUnder` for a tree the test built itself, where nothing is excluded.
let allFilesUnder (pattern: string) (root: string) : string list = filesUnder Set.empty pattern root

/// Whether a path belongs to the TestPrune projects, which share `src/` with the engine since
/// AUTOMATION-1367 (`src/TestPrune`, `src/TestPrune.*`). They are a separate product with their own
/// coverage floors (coverage-ratchet-TestPrune*.json) and architecture, so the engine's source
/// guards (its seams, its floors-completeness check) do not walk them.
let isTestPruneSource (path: string) =
    let normalized = path.Replace('\\', '/')
    normalized.StartsWith("src/TestPrune") || normalized.Contains "/src/TestPrune"

/// The project-model generation fixture results are captured against.
let fixtureModelGeneration = 1L

/// The available model of a given generation, for a fixture that needs to tell two
/// generations apart.
let fixtureModelOf (generation: int64) =
    FsHotWatch.ProjectModel.ofCompleted
        generation
        { Discovered = 1
          Loaded = 1
          OptionsMapped = 1
          Registered = 1 }

/// The available model a fixture host publishes, as a daemon does after discovery.
let fixtureModel =
    FsHotWatch.ProjectModel.ofCompleted
        fixtureModelGeneration
        { Discovered = 1
          Loaded = 1
          OptionsMapped = 1
          Registered = 1 }

/// Options for a test daemon that never waits on a live file event. `OneShot`
/// constructs no watcher, so the daemon opens no FSEvents stream: each stream is an
/// fseventsd client, and a suite that builds dozens of watching daemons it never
/// feeds a file event leaves fseventsd queueing for all of them.
let oneShotDaemonOptions =
    { FsHotWatch.Daemon.Daemon.DaemonOptions.defaults with
        RunMode = FsHotWatch.Daemon.Daemon.RunMode.OneShot }

/// Options for a test daemon that builds its watcher: one that waits on live file
/// events, or one whose injected watcher factory is the subject. An explicit opt-in,
/// so a new test does not open a real FSEvents stream by default.
let watchingDaemonOptions = FsHotWatch.Daemon.Daemon.DaemonOptions.defaults

/// Mark a fixture result as captured against the fixture model, as the daemon stamps
/// a result it publishes.
let stampFixture (result: FileCheckResult) : FileCheckResult =
    { result with
        ModelGeneration = Some fixtureModelGeneration }

/// A plugin host that publishes the fixture model, so a plugin observing the host's
/// model sees the one fixture results are stamped with.
let createModelHost (checker: FSharpChecker) (repoRoot: string) =
    let host = FsHotWatch.PluginHost.PluginHost.create checker repoRoot
    host.WorkStore.PublishProjectModel fixtureModel
    host

/// FAULT INJECTION, never a default: `result` with no project options, so anything that
/// describes the check from its options (the used-signature walk, the analyzers' context)
/// throws. Production always checks under the options it registered; a test of the path a
/// throwing description takes uses this to reach it.
let withUndescribableOptions (result: FileCheckResult) : FileCheckResult =
    { result with
        ProjectOptions = Unchecked.defaultof<_> }

/// Build a FileCheckResult with safe-uninitialized FCS parts. Lets plugin tests
/// fire FileChecked events without spinning up real FCS.
let fakeFileCheckResult (file: string) : FileCheckResult =
    { File = AbsFilePath.create file
      Source = "module Fake"
      CheckResults = fixtureParseOnly ()
      ProjectOptions = fixtureOptions ()
      Version = 0L
      ModelGeneration = Some fixtureModelGeneration
      Frame = None
      Placed = Map.empty
      Upstream = None }

/// `fakeFileCheckResult` carrying `source` and `state`: what a signature of a check reads.
let checkResultOf (source: string) (state: FileCheckState) : FileCheckResult =
    { fakeFileCheckResult "/tmp/fshw-fixture/Fixture.fs" with
        Source = source
        CheckResults = state }

/// Build a `BatchChecked` payload covering `files`, with deterministic timestamps and
/// Generation = 1.
let fakeBatchChecked (files: string list) : BatchChecked =
    let now = DateTime.UtcNow

    { Trigger = BootScan
      Files = files |> List.map AbsFilePath.create
      Generation = 1L
      ModelGeneration = Some fixtureModelGeneration
      Retained = None
      StartedAt = now
      CompletedAt = now }

/// Spawn a redirected `sleep N` child for tests that need a long-lived but
/// inert process (registry kill paths, daemon teardown checks).
let startSleep (seconds: int) : Process =
    let psi = ProcessStartInfo("sleep", string seconds)
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    Process.Start(psi)

/// Run `body` with a freshly-spawned `sleep` child, force-killing it in `finally` so an
/// assertion failure inside `body` cannot leak the child (registry KillAll swallows errors,
/// so `use proc = startSleep ...` is not enough on its own).
let withTrackedSleep (seconds: int) (body: Process -> 'a) : 'a =
    let proc = startSleep seconds

    try
        body proc
    finally
        try
            if not proc.HasExited then
                proc.Kill(entireProcessTree = true)
        with _ ->
            ()

        proc.Dispose()

/// A wait's deadline: `budget` after it was taken, on the monotonic clock.
///
/// Never the wall clock (AUTOMATION-1461). The wall clock counts the time the box slept,
/// and the gate's laptop is put to sleep mid-run ("Dark Wake Thermal Emergency"), so a
/// wall-clock deadline that spans a sleep has run out at the first poll after it: a
/// 30 s wait failed in 729 ms of the test's own (monotonic) time. A budget is time the
/// box spent running the work, which a frozen process does not.
/// `MonotonicDeadlineTests` refuses a wall-clock deadline anywhere in `tests/`.
[<Sealed>]
type Deadline private (now: unit -> TimeSpan, budget: TimeSpan) =
    let start = now ()

    /// A deadline `budget` from now on `now`, a clock that only moves forward.
    static member On(now: unit -> TimeSpan, budget: TimeSpan) = Deadline(now, budget)

    /// A deadline `budget` from now on a fresh `Stopwatch`.
    static member After(budget: TimeSpan) =
        let clock = Stopwatch.StartNew()
        Deadline((fun () -> clock.Elapsed), budget)

    /// A deadline `ms` milliseconds from now on a fresh `Stopwatch`.
    static member AfterMs(ms: int) =
        Deadline.After(TimeSpan.FromMilliseconds(float ms))

    /// Whether any of the budget is left.
    member _.Remains = now () - start < budget

    /// The budget not yet spent, never negative: the timeout for a wait that shares this
    /// deadline with the waits before it.
    member _.Left = max TimeSpan.Zero (budget - (now () - start))

/// `waitUntilTrue` with the deadline it measures against made by `deadlineFor`.
[<WallClock("polling primitive: the interval between polls of a condition the caller then asserts on; never the claim, and the caller's budget reports a condition that never holds")>]
let waitUntilTrueOn (deadlineFor: TimeSpan -> Deadline) (condition: unit -> bool) (timeoutMs: int) : bool =
    let deadline = deadlineFor (TimeSpan.FromMilliseconds(float timeoutMs))
    let mutable ok = condition ()

    while not ok && deadline.Remains do
        Thread.Sleep(50)
        ok <- condition ()

    ok

/// Poll until condition is true or timeout (50ms poll interval). Returns whether it
/// actually became true.
///
/// For a caller that HANDLES an expiry itself — asserts on the bool with its own message,
/// or expects the condition to stay false. Every other caller wants `waitUntil`, which
/// fails the test on expiry.
let waitUntilTrue (condition: unit -> bool) (timeoutMs: int) : bool =
    waitUntilTrueOn Deadline.After condition timeoutMs

/// What a timer's tick saw when it cancelled the daemon's `CancellationTokenSource`
/// across its owner's teardown: `None` when the cancel went through, the exception
/// when it found the source already disposed.
///
/// `start hold shutdown` starts the timer under test with `hold ()` called inside
/// every tick before it decides to shut down, and `shutdown` as its shutdown action.
/// Every tick is held until a tick is in flight; then the owner tears down in the
/// daemon's order — dispose the timer, then the source — and only after that, or
/// after half a second if disposing the timer waits for the tick, are the ticks let go.
let cancelAcrossTeardown (start: (unit -> unit) -> (unit -> unit) -> IDisposable) : exn option =
    // Not disposed: a tick the timer queued before it stopped may still reach them.
    let entered = new ManualResetEventSlim()
    let release = new ManualResetEventSlim()
    let cts = new CancellationTokenSource()

    let outcome =
        Tasks.TaskCompletionSource<exn option>(Tasks.TaskCreationOptions.RunContinuationsAsynchronously)

    let hold () =
        entered.Set()
        release.Wait(TimeSpan.FromSeconds 10.0) |> ignore

    let shutdown () =
        try
            cts.Cancel()
            outcome.TrySetResult None |> ignore
        with ex ->
            outcome.TrySetResult(Some ex) |> ignore

    let timer = start hold shutdown

    if not (entered.Wait(TimeSpan.FromSeconds 10.0)) then
        failwith "no tick reached the hold"

    let teardown =
        Tasks.Task.Run(fun () ->
            timer.Dispose()
            cts.Dispose())

    teardown.Wait(TimeSpan.FromMilliseconds 500.0) |> ignore
    release.Set()

    if not (teardown.Wait(TimeSpan.FromSeconds 10.0)) then
        failwith "the owner's teardown never finished"

    if not (outcome.Task.Wait(TimeSpan.FromSeconds 10.0)) then
        failwith "no tick shut down"

    outcome.Task.Result

/// Run `body` while every thread pool thread is held, then let them go. Process-wide:
/// a test class using it belongs to the serialized `LogGlobalCollectionName` collection.
[<WallClock("simulated work: the sleep gives fake work a duration, or widens a race window, so events overlap; every outcome is awaited by an event or a named budget, not by the sleep")>]
let withEveryPoolThreadBusy (body: unit -> 'T) : 'T =
    use gate = new ManualResetEventSlim(false)

    // More than the pool has threads now, however many an earlier starved test left it,
    // and more than its minimum, up to which it adds a thread for each without delay.
    let minimum, _ = ThreadPool.GetMinThreads()

    let held =
        [ for _ in 1 .. max ThreadPool.ThreadCount minimum + Environment.ProcessorCount * 4 ->
              Tasks.Task.Run(fun () -> gate.Wait()) ]

    // Long enough for the held work to take every thread the pool has.
    Thread.Sleep 200

    try
        body ()
    finally
        gate.Set()
        Tasks.Task.WaitAll(held |> Array.ofList, TimeSpan.FromSeconds 10.0) |> ignore

/// A wait, inside a test capped at `SyncHangBackstopMs`, for in-process work or one
/// trivial child (`echo`, `false`, `sh -c true`) to reach the state it awaits. Neither
/// has a product bound to sit above. Alone they finish in under a second; a loaded full
/// run stalled them past 5 s and 10 s waits. This only ends work that never finishes.
[<Literal>]
let HangWaitMs = 30_000

/// `HangWaitMs` for the `Wait(TimeSpan)` overloads. FSHW-WALL-001 flags an asserted wait
/// whose budget is a literal; this is the named form a hang-only wait takes instead.
let HangWait = TimeSpan.FromMilliseconds(float HangWaitMs)

/// `waitUntilOr` with the floor under its budget named: it waits at least `floorMs`,
/// whatever `timeoutMs` says.
let waitUntilOrAtLeast (floorMs: int) (what: string) (condition: unit -> bool) (timeoutMs: int) =
    let budgetMs = max floorMs timeoutMs

    if not (waitUntilTrue condition budgetMs) then
        raise (TimeoutException $"%s{what} did not happen within %d{budgetMs} ms")

/// Poll until `condition` holds, and throw a `TimeoutException` naming `what` if it has
/// not within `timeoutMs`. An expiry must reach the caller: a test that waits and then
/// asserts something NEGATIVE is satisfied identically by "the work ran" and "the wait
/// gave up before it ran", so a wait that returns either way makes that test vacuous.
///
/// The budget is a hang cap and never the claim, so it is never less than `HangWaitMs`:
/// 105 call sites passed 5-20 s, and a box at load 140-190 ran them out on work that was
/// only slow (AUTOMATION-1364). A green run returns the moment the condition holds.
let waitUntilOr (what: string) (condition: unit -> bool) (timeoutMs: int) =
    waitUntilOrAtLeast HangWaitMs what condition timeoutMs

/// Poll until `condition` holds (50ms poll interval); throws `TimeoutException` on expiry.
let waitUntil (condition: unit -> bool) (timeoutMs: int) =
    waitUntilOr "the awaited condition" condition timeoutMs

/// The hang guard on a daemon started in this process coming up to serve IPC. Startup
/// loads the config, subscribes its watchers and binds the pipe, and none of that has a
/// product bound, so this only ends a startup that never finishes.
[<Literal>]
let DaemonStartupWaitMs = 60_000

/// Why the daemon running as `run` can no longer serve, or `None` while it still runs.
let daemonStopped (run: Tasks.Task<'T>) () : string option =
    if run.IsFaulted then
        Some $"its run faulted: %s{run.Exception.GetBaseException().Message}"
    elif run.IsCanceled then
        Some "its run was cancelled"
    elif run.IsCompleted then
        Some $"its run returned %A{run.Result}"
    else
        None

/// Wait until a daemon started in this process answers a status request on `pipe`.
/// A daemon that stops first (`stopped` names why) fails the wait at once with that
/// reason, so a real startup failure is reported as itself. Only a daemon still
/// starting meets the hang guard, and its failure says it was still starting.
let awaitServing (pipe: string) (stopped: unit -> string option) : unit =
    let answers () =
        try
            Async.RunSynchronously(FsHotWatch.Ipc.IpcClient.getStatus pipe, 1000) |> ignore
            true
        with _ ->
            false

    let mutable reason = None

    // A stopped daemon cannot serve, so ask that first: the stopped case then ends
    // without a status request, which on a loaded box can take its whole second.
    let ready =
        waitUntilTrue
            (fun () ->
                reason <- stopped ()
                reason.IsSome || answers ())
            DaemonStartupWaitMs

    match reason with
    | Some why -> failwith $"the daemon stopped before it served IPC on %s{pipe}: %s{why}"
    | None when not ready ->
        raise (
            TimeoutException
                $"the daemon was still starting after %d{DaemonStartupWaitMs} ms: nothing answered a status request on %s{pipe}"
        )
    | None -> ()

/// Run `write` every 2s until `hasEvent` returns true or timeout expires.
/// Repeated writes mean a write that races watcher setup cannot lose the event,
/// so the test never depends on one fixed delay being long enough. The timeout
/// bounds only the failure case — the loop returns the moment the event lands.
///
/// A caller's budget is not a statement about how fast the filesystem is. The
/// large ones absorb stalls seen only under full-suite load; the same tests
/// finish in about a second on their own.
[<WallClock("polling primitive: the interval between polls of a condition the caller then asserts on; never the claim, and the caller's budget reports a condition that never holds")>]
let probeLoop (write: int -> unit) (hasEvent: unit -> bool) (timeoutMs: int) =
    let overall = Deadline.AfterMs timeoutMs
    let mutable probe = 0

    while not (hasEvent ()) && overall.Remains do
        write probe
        probe <- probe + 1
        let batch = Deadline.AfterMs 2000

        while not (hasEvent ()) && overall.Remains && batch.Remains do
            Thread.Sleep(50)

/// Repeatedly write probe files to a directory every 2s until hasEvent returns true.
let probeUntilEvent (dir: string) (hasEvent: unit -> bool) (timeoutMs: int) =
    probeLoop (fun n -> File.WriteAllText(Path.Combine(dir, $"_fshw-probe-{n}.fs"), $"// probe {n}")) hasEvent timeoutMs

/// Poll until the plugin reaches a terminal status (Completed or Failed).
let waitForTerminalStatus (host: FsHotWatch.PluginHost.PluginHost) (pluginName: string) (timeoutMs: int) =
    waitUntilOr
        $"a terminal status for '%s{pluginName}'"
        (fun () ->
            match host.GetStatus(pluginName) with
            | Some(FsHotWatch.Events.Completed _)
            | Some(FsHotWatch.Events.Failed _) -> true
            | _ -> false)
        timeoutMs

/// Subscribe to `OnStatusChanged` BEFORE querying current status, returning a
/// `Task<PluginStatus>` that completes the first time `pred` matches a status for
/// `pluginName`. Callers subscribe, then trigger the work, then await — this observes a
/// terminal state deterministically (no polling, no xUnit `Fact(Timeout)` race).
let beginAwaitStatusWith
    (host: FsHotWatch.PluginHost.PluginHost)
    (pluginName: string)
    (matchCurrent: bool)
    (pred: FsHotWatch.Events.PluginStatus -> bool)
    : System.Threading.Tasks.Task<FsHotWatch.Events.PluginStatus> =
    let tcs =
        System.Threading.Tasks.TaskCompletionSource<FsHotWatch.Events.PluginStatus>()

    let handler =
        Handler<string * FsHotWatch.Events.PluginStatus>(fun _ (n, s) ->
            if n = pluginName && pred s then
                tcs.TrySetResult(s) |> ignore)

    host.OnStatusChanged.AddHandler(handler)
    // Subscribe-then-check ordering is required — check-then-subscribe races. Callers that
    // need the *next* transition (e.g. after an emit that cycles Running→Completed) pass
    // matchCurrent=false.
    if matchCurrent then
        match host.GetStatus(pluginName) with
        | Some s when pred s -> tcs.TrySetResult(s) |> ignore
        | _ -> ()
    // Unsubscribe once completed so handlers don't accumulate across tests.
    tcs.Task.ContinueWith(
        System.Action<System.Threading.Tasks.Task<FsHotWatch.Events.PluginStatus>>(fun _ ->
            host.OnStatusChanged.RemoveHandler(handler))
    )
    |> ignore

    tcs.Task

let beginAwaitStatus host pluginName pred =
    beginAwaitStatusWith host pluginName true pred

/// Convenience: await a terminal status (Completed or Failed).
let private isTerminalStatus =
    function
    | FsHotWatch.Events.Completed _
    | FsHotWatch.Events.Failed _ -> true
    | _ -> false

let beginAwaitTerminal (host: FsHotWatch.PluginHost.PluginHost) (pluginName: string) =
    beginAwaitStatus host pluginName isTerminalStatus

/// Await the *next* terminal transition, ignoring current status. Use after
/// emitting an event that'll cycle the plugin through Running→Completed when
/// it's already at Completed from an earlier event.
let beginAwaitNextTerminal (host: FsHotWatch.PluginHost.PluginHost) (pluginName: string) =
    beginAwaitStatusWith host pluginName false isTerminalStatus

/// Poll until the plugin status is no longer Running, with a timeout.
let waitForSettled (host: FsHotWatch.PluginHost.PluginHost) (pluginName: string) (timeoutMs: int) =
    waitUntilOr
        $"'%s{pluginName}' leaving Running"
        (fun () ->
            match host.GetStatus(pluginName) with
            | Some(FsHotWatch.Events.Running _) -> false
            | _ -> true)
        timeoutMs

/// Poll until every registered plugin has drained its mailbox, with a timeout. This is the
/// correct synchronization after emitting events like `BatchChecked`/`FileChecked` that
/// persist as a side-effect WITHOUT a status transition: `beginAwaitNextTerminal` hangs the
/// full timeout on those, whereas quiescence returns the instant the handler finishes.
let waitForQuiescent (host: FsHotWatch.PluginHost.PluginHost) (timeoutMs: int) =
    waitUntilOr "every plugin draining its mailbox" (fun () -> not (host.AnyPluginBusy())) timeoutMs

/// The positive witness for a NEGATIVE assertion: the host has committed at least
/// `atLeast` events and every plugin has drained, so "nothing happened" afterwards means
/// the handlers ran and did nothing — not that they have yet to run. A plugin owns work
/// from admission until its result commits, exclusive runs included, so anything an
/// event launched has finished by the time this returns.
let waitForHandled (host: FsHotWatch.PluginHost.PluginHost) (atLeast: int64) (timeoutMs: int) =
    waitUntilOr
        $"%d{atLeast} committed event(s) with every plugin drained"
        (fun () -> host.CompletedDispatches() >= atLeast && not (host.AnyPluginBusy()))
        timeoutMs

/// Events `plugin` has committed so far, from the host's owner publication.
let committedBy (host: FsHotWatch.PluginHost.PluginHost) (plugin: string) =
    host.WorkSnapshot.CompletedEventsOf plugin

/// Wait until `plugin` has committed `count` events beyond `before` (a prior
/// `committedBy` reading). The witness for events emitted while other owned work, such as
/// a gated run, keeps the host busy. Returns whether it happened in time.
let waitForCommitted
    (host: FsHotWatch.PluginHost.PluginHost)
    (plugin: string)
    (before: int64)
    (count: int64)
    (timeoutMs: int)
    =
    waitUntilTrue (fun () -> committedBy host plugin >= before + count) timeoutMs

/// Create a plugin that records BuildCompleted events.
/// Returns (getBuildResult, handler) where getBuildResult() returns the captured result.
let buildRecorder () =
    let mutable receivedBuild: FsHotWatch.Events.BuildResult option = None

    let handler: FsHotWatch.PluginFramework.PluginHandler<unit, obj> =
        { Name = FsHotWatch.PluginFramework.PluginName.create "build-recorder"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | FsHotWatch.Events.BuildCompleted result -> receivedBuild <- Some result
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ FsHotWatch.PluginFramework.SubscribeBuildCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    ((fun () -> receivedBuild), handler)

/// Create a plugin that records CommandCompleted events.
/// Returns (getCommandResult, handler) where getCommandResult() returns the captured result.
let commandRecorder () =
    let mutable receivedCommand: FsHotWatch.Events.CommandCompletedResult option = None

    let handler: FsHotWatch.PluginFramework.PluginHandler<unit, obj> =
        { Name = FsHotWatch.PluginFramework.PluginName.create "command-recorder"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | FsHotWatch.Events.CommandCompleted result -> receivedCommand <- Some result
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ FsHotWatch.PluginFramework.SubscribeCommandCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    ((fun () -> receivedCommand), handler)

/// Create a plugin that counts CommandCompleted events for a given plugin name.
/// Returns (getCount, handler) — getCount() is the current total.
let commandCounter (pluginName: string) =
    let count = ref 0

    let handler: FsHotWatch.PluginFramework.PluginHandler<unit, obj> =
        { Name = FsHotWatch.PluginFramework.PluginName.create $"counter-for-{pluginName}"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | FsHotWatch.Events.CommandCompleted result when result.Name = pluginName ->
                        System.Threading.Interlocked.Increment(count) |> ignore
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ FsHotWatch.PluginFramework.SubscribeCommandCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    ((fun () -> count.Value), handler)

/// Returns (getEvents, handler) — getEvents snapshots all received TestProgress events
/// (delta per group) in FIFO order.
let testProgressRecorder () =
    let received =
        System.Collections.Concurrent.ConcurrentQueue<FsHotWatch.Events.TestProgress>()

    let handler: FsHotWatch.PluginFramework.PluginHandler<unit, obj> =
        { Name = FsHotWatch.PluginFramework.PluginName.create "test-progress-recorder"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | FsHotWatch.Events.TestProgress progress -> received.Enqueue(progress)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ FsHotWatch.PluginFramework.SubscribeTestProgress ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    ((fun () -> received |> Seq.toList), handler)

/// Returns (getEvents, handler) — getEvents snapshots all received TestRunCompleted events
/// (the end-of-run summary) in FIFO order.
let testRunCompletedRecorder () =
    let received =
        System.Collections.Concurrent.ConcurrentQueue<FsHotWatch.Events.TestRunCompleted>()

    let handler: FsHotWatch.PluginFramework.PluginHandler<unit, obj> =
        { Name = FsHotWatch.PluginFramework.PluginName.create "test-run-completed-recorder"
          Init = ()
          Update =
            fun _ctx state event ->
                async {
                    match event with
                    | FsHotWatch.Events.TestRunCompleted completed -> received.Enqueue(completed)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ FsHotWatch.PluginFramework.SubscribeTestRunCompleted ]
          PrepareCommit = None
          CacheKey = None
          Teardown = None }

    ((fun () -> received |> Seq.toList), handler)

/// A fully-populated `DaemonConfiguration` with deterministic, env-independent values, and
/// the single source of truth for the record's shape: tests build on it via record-update
/// (`{ defaultTestConfig () with Tests = ... }`), so a new config field is a one-line edit
/// here rather than ~20 across the suite.
///
/// Values mirror `DaemonConfig.defaultConfigFor` except where determinism matters:
/// `Cache = NoCache` is explicit so config-shape tests stay stable regardless of
/// environment.
let defaultTestConfig () : FsHotWatch.Cli.DaemonConfig.DaemonConfiguration =
    { Build =
        Some
            [ {| Command = "dotnet"
                 Args = "build"
                 BuildTemplate = None
                 DependsOn = []
                 TimeoutSec = None |} ]
      Format = FsHotWatch.Cli.DaemonConfig.Auto
      Lint = true
      Cache = FsHotWatch.Cli.DaemonConfig.NoCache
      CheckRecords = false
      OptionsRecords = false
      AnalyzerRecords = FsHotWatch.Analyzers.AnalyzeRecords.RecordMode.Default
      OptionsPortable = FsHotWatch.OptionsPortable.Mode.Off
      AfterVcsOperation = FsHotWatch.VcsQuiet.AfterVcsOperation.CheckUnasked
      Analyzers = None
      Tests = None
      FileCommands = []
      Preprocessors = []
      Coverage = []
      Exclude = []
      IncludeOutsideRepo = false
      LogDir = FsHotWatch.Cli.DaemonConfig.DefaultLogDir
      TimeoutSec = None
      IdleExitMin = FsHotWatch.IdleExit.IdleExitConfig.Absent
      PressureIdleFloorMin = FsHotWatch.IdleExit.PressureFloorConfig.Absent
      FsEventsLatencyMs = 250
      CheckerCacheSizeFactor = FsHotWatch.Daemon.Daemon.DefaultCheckerCacheSizeFactor
      MaxConcurrentChecks = FsHotWatch.WorkScheduler.CheckConcurrency.processorCount
      BeforeRun = None
      AfterRun = None
      RunHookTimeoutSec = None
      RunHookCommands = FsHotWatch.Cli.DaemonConfig.DefaultRunHookCommands
      AgentMode = false }

let errorEntry msg (sev: FsHotWatch.ErrorLedger.DiagnosticSeverity) : FsHotWatch.ErrorLedger.ErrorEntry =
    { Message = msg
      Severity = sev
      Line = 0
      Column = 0
      Code = None
      Detail = None }

/// Construct an FSharpProjectOptions with sensible defaults for tests that only care about
/// ProjectFileName / SourceFiles / OtherOptions.
let makeProjectOptions (projectFile: string) (sourceFiles: string list) (otherOptions: string list) =
    { ProjectFileName = projectFile
      ProjectId = None
      SourceFiles = Array.ofList sourceFiles
      OtherOptions = Array.ofList otherOptions
      ReferencedProjects = [||]
      IsIncompleteTypeCheckEnvironment = false
      UseScriptResolutionRules = false
      LoadTime = DateTime.UtcNow
      UnresolvedReferences = None
      OriginalLoadReferences = []
      Stamp = None }

/// Set an environment variable for the duration of `body`, restoring the
/// prior value (or unset state) afterward. `Some ""` sets to empty;
/// `None` unsets.
let withEnv (name: string) (value: string option) (body: unit -> unit) =
    let prior = Environment.GetEnvironmentVariable(name)

    try
        Environment.SetEnvironmentVariable(name, Option.toObj value)
        body ()
    finally
        Environment.SetEnvironmentVariable(name, prior)

/// Recursively delete a throwaway temp dir, tolerating the daemon-teardown race.
///
/// Daemon shutdown is cooperative: after a bounded `task.Wait`, in-flight checks can still
/// have `FileErrorReporter` recreate `.fshw/errors/` and write JSON. That background writer
/// races `withTempDir`'s `Directory.Delete(recursive=true)`, which then throws IOException
/// "Directory not empty" from a `finally` — surfacing as an unattributed test-host failure
/// with no per-test name. Cleanup is therefore best-effort: retry, then swallow.
///
/// This does NOT mask real failures — a failing assertion throws from `body` before
/// `finally`, so it propagates unchanged.
[<WallClock("polling primitive: the interval between polls of a condition the caller then asserts on; never the claim, and the caller's budget reports a condition that never holds")>]
let private deleteTempDirResilient (tmpDir: string) =
    // Until the tree is gone, or `HangWaitMs` passes. A writer that is still draining (a
    // daemon's discovery writing project options after the evaluation a teardown waited
    // for) stops on its own; ten 25 ms tries measured the box, not the writer, and a loaded
    // gate outlasted them (2026-11-02).
    let deadline = Deadline.AfterMs HangWaitMs
    let mutable deleted = false

    while not deleted do
        try
            if Directory.Exists(tmpDir) then
                Directory.Delete(tmpDir, true)

            deleted <- true
        with
        | :? IOException
        | :? UnauthorizedAccessException ->
            // A not-yet-drained daemon is still writing into the tree. Past the budget,
            // give up: leaking a scratch temp dir beats failing the test.
            if not deadline.Remains then
                deleted <- true
            else
                System.Threading.Thread.Sleep(25)

/// The directory the process stands in, or None once it no longer exists: reading a
/// deleted one throws, which is how every relative path and `Process.Start` then fails.
let processWorkingDirectory () : string option =
    try
        let cwd = Directory.GetCurrentDirectory() // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)
        if Directory.Exists cwd then Some cwd else None
    with :? FileNotFoundException ->
        None

/// Move the process somewhere that outlives every test, the test assembly's own
/// directory, and say where: for a test host left standing in a directory that is gone,
/// or about to go.
let moveProcessToRefuge () : string =
    let refuge = FsHotWatch.TestRoots.TestBinary.directory ()
    Directory.SetCurrentDirectory refuge // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)
    refuge

/// `path` with every symlink resolved, the way `getcwd` already answers the process
/// working directory (`/private/var/…` on macOS for a `/var/…` temp directory); `path`
/// itself when it cannot be resolved.
let private realPath (path: string) : string =
    match FsHotWatch.RepositoryIdentity.canonicalize path with
    | Ok canonical -> canonical.Value
    | Error _ -> Path.GetFullPath path

let private isWithin (dir: string) (path: string) : bool =
    let dir = Path.TrimEndingDirectorySeparator dir

    path = dir
    || path.StartsWith(dir + string Path.DirectorySeparatorChar, StringComparison.Ordinal)

/// Delete a test's scratch tree, the way `withTempDir` does when its body returns. Its
/// daemon may still be re-evaluating a project change in it, and deleting a directory an
/// evaluation stands in leaves the whole test host in a directory that no longer exists,
/// so the deletion waits out an evaluation in this tree (`whileNoEvaluationRunsUnder`). An
/// evaluation elsewhere is not waited for: it has no bound, and it cannot strand the
/// process here (AUTOMATION-1499).
///
/// A test that leaves the process standing inside the tree it is deleting fails itself
/// instead (AUTOMATION-1295): the process is moved out first (`moveProcessToRefuge`), the
/// tree is deleted, and the deletion raises naming the directory, so every other test
/// still finds a working directory that exists.
let deleteTempDir (tmpDir: string) =
    FsHotWatch.Daemon.whileNoEvaluationRunsUnder [ tmpDir; realPath tmpDir ] (fun () ->
        let stoodIn =
            processWorkingDirectory ()
            |> Option.filter (fun cwd -> isWithin tmpDir cwd || isWithin (realPath tmpDir) cwd)

        let moved = stoodIn |> Option.map (fun cwd -> cwd, moveProcessToRefuge ())

        deleteTempDirResilient tmpDir

        moved
        |> Option.iter (fun (cwd, refuge) ->
            invalidOp
                $"the process stood in %s{cwd}, inside the scratch tree %s{tmpDir}, when the tree was deleted. It was moved to %s{refuge} first; whatever stood it there must move it back (withProcessWorkingDirectory)."))

/// Delete `dir` and everything under it while something may still be writing there (a
/// running daemon's `.fshw/`), retrying for up to `timeoutMs`. True once it is gone.
let deleteWhileWritten (dir: string) (timeoutMs: int) : bool =
    waitUntilTrue
        (fun () ->
            try
                Directory.Delete(dir, true)
                true
            with
            | :? DirectoryNotFoundException -> true
            | :? IOException -> false)
        timeoutMs

/// Run `body`, standing the process in `dir` first when one is given, and put the process
/// working directory back afterwards, whatever `body` did to it. The ONE place a test
/// moves the process working directory (`WatcherTests` fails on any other): every child
/// process started meanwhile, by any test, inherits it, and a directory deleted while the
/// process stands in it breaks every relative path until the process moves. Callers
/// belong to the LogGlobal collection, which runs alone.
///
/// Both moves wait out any in-process evaluation in flight. An evaluation puts back the
/// directory it found when it started, so one that started in `dir` and outlived `body`
/// (a repository host's session, still evaluating when its test ends) would otherwise
/// put the process back in `dir` after this moved it out, and `dir` is usually deleted
/// next (AUTOMATION-1295).
let withProcessWorkingDirectory (dir: string option) (body: unit -> 'a) : 'a =
    let original =
        FsHotWatch.Daemon.whileNoEvaluationRuns (fun () ->
            let found = Directory.GetCurrentDirectory() // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)
            dir |> Option.iter Directory.SetCurrentDirectory // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)
            found)

    try
        body ()
    finally
        FsHotWatch.Daemon.whileNoEvaluationRuns (fun () -> Directory.SetCurrentDirectory original) // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)

/// Run `body`, which reads the process working directory or resolves a relative path
/// against it, while no in-process evaluation runs (AUTOMATION-1411). An evaluation
/// stands the process in its project until it finishes, and one can outlive the test
/// that started it, so a reader in the serialized collection can still meet one.
let atSettledWorkingDirectory (body: unit -> 'a) : 'a =
    FsHotWatch.Daemon.whileNoEvaluationRuns body

/// What an in-process MSBuild evaluation does to the process working directory: note
/// where the process stands, stand it in `projectDir`, run `meanwhile`, then put back
/// the directory it noted, which a concurrent evaluation may have moved it to. Run
/// inside `withProcessWorkingDirectory`, which restores the real one.
let evaluateInProjectDirectory (projectDir: string) (meanwhile: unit -> unit) : unit =
    let found = Directory.GetCurrentDirectory() // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)
    Directory.SetCurrentDirectory projectDir // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)
    meanwhile ()
    Directory.SetCurrentDirectory found // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)

/// What `fshw host` does to the process it runs in (`runHostVerb`): stand it in `dir`,
/// its control directory, and never move it back. Run inside
/// `withProcessWorkingDirectory`, which does.
let standLikeTheHostVerb (dir: string) : unit = Directory.SetCurrentDirectory dir // FSHW-ROOT-001 ok: the process working directory IS the subject here (LogGlobal, serialized)

/// Whether the directory the process stands in still exists.
let processWorkingDirectoryExists () : bool = (processWorkingDirectory ()).IsSome

/// A scratch directory this test alone owns: a `TestRoot` (AUTOMATION-1775) under this
/// process's root, which holds this repository's global.json, so a `dotnet` run in it
/// resolves the SDK this repository builds with (AUTOMATION-1621). Deleted afterwards by
/// `deleteTempDir`, which waits out an evaluation still running in it.
let withTempDir (prefix: string) (body: string -> 'a) =
    use root =
        FsHotWatch.TestRoots.TestRoot.CreateIn FsHotWatch.TestRoots.RepositorySdk deleteTempDir $"fshw-{prefix}"

    body root.Path

/// `withTempDir`, but where NO global.json above it selects an SDK: `dotnet` there
/// resolves the machine's newest. Every other scratch directory inherits this
/// repository's global.json (AUTOMATION-1621). Only a test about the no-global.json case
/// may use it.
let withTempDirOutsideRepositorySdk (prefix: string) (body: string -> 'a) =
    use root =
        FsHotWatch.TestRoots.TestRoot.CreateIn FsHotWatch.TestRoots.MachineSdk deleteTempDir $"fshw-{prefix}"

    body root.Path

/// The daemon's own checker, shared: its options decide which symbol data a check keeps.
let daemonChecker = lazy (FsHotWatch.Daemon.Daemon.createChecker ())

/// SDK references for a project-shaped check, resolved once from a throwaway script.
let sdkProjectOptions =
    lazy
        (withTempDir "sdk-options" (fun dir ->
            let script = Path.Combine(dir, "Base.fsx")
            File.WriteAllText(script, "let placeholder = 0\n")

            let options, _ =
                scriptProjectOptions (
                    daemonChecker.Value,
                    script,
                    FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText script)
                )
                |> Async.RunSynchronously

            options, options.OtherOptions |> Array.filter (fun o -> not (o.EndsWith ".fsx"))))

/// Where `Up.fs` sits relative to `Down.fs` in `checkDownstream`.
type UpstreamLayout =
    /// Both in one project, `Up.fs` first in compile order.
    | EarlierFile
    /// `Up.fs` in a referenced F# project.
    | ReferencedProject

/// Check `root/Down.fs` (`downSource`) against `root/Up.fs` (`upSource`) through the
/// daemon's checker, as the analyzers plugin receives it.
let checkDownstream (root: string) (layout: UpstreamLayout) (upSource: string) (downSource: string) =
    let up = Path.Combine(root, "Up.fs")
    let down = Path.Combine(root, "Down.fs")
    File.WriteAllText(up, upSource)
    File.WriteAllText(down, downSource)
    let baseOptions, sdk = sdkProjectOptions.Value

    let project name (files: string list) (refs: (string * FSharpProjectOptions) list) =
        { baseOptions with
            ProjectFileName = Path.Combine(root, $"%s{name}.fsproj")
            SourceFiles = [| for f in files -> Path.Combine(root, f) |]
            OtherOptions = Array.append sdk [| for out, _ in refs -> $"-r:%s{out}" |]
            ReferencedProjects = [| for out, o in refs -> FSharpReferencedProject.FSharpReference(out, o) |]
            UseScriptResolutionRules = false
            ProjectId = None
            Stamp = None }

    let options =
        match layout with
        | EarlierFile -> project "App" [ "Up.fs"; "Down.fs" ] []
        | ReferencedProject ->
            let lib = project "Lib" [ "Up.fs" ] []
            project "App" [ "Down.fs" ] [ Path.Combine(root, "Lib", "bin", "Lib.dll"), lib ]

    let parse, answer =
        daemonChecker.Value.ParseAndCheckFileInProject(
            down,
            0,
            FSharp.Compiler.Text.SourceText.ofString downSource,
            options
        )
        |> Async.RunSynchronously

    let check =
        match answer with
        | FSharpCheckFileAnswer.Succeeded r -> r
        | FSharpCheckFileAnswer.Aborted -> failwith "check aborted"

    { File = AbsFilePath.create down
      Source = downSource
      CheckResults = FullCheck(parse, check)
      ProjectOptions = options
      Version = 0L
      ModelGeneration = None
      Frame = None
      Placed = Map.empty
      Upstream = None },
    check

/// Check `root/<name>` (`source`) as the only file of a project, through the daemon's
/// checker: the file's own declarations, as a later file or a dependent project sees them.
let checkAlone (root: string) (name: string) (source: string) =
    let file = Path.Combine(root, name)
    File.WriteAllText(file, source)
    let baseOptions, sdk = sdkProjectOptions.Value

    let options =
        { baseOptions with
            ProjectFileName = Path.Combine(root, "Alone.fsproj")
            SourceFiles = [| file |]
            OtherOptions = sdk
            UseScriptResolutionRules = false
            ProjectId = None
            Stamp = None }

    let _, answer =
        daemonChecker.Value.ParseAndCheckFileInProject(
            file,
            0,
            FSharp.Compiler.Text.SourceText.ofString source,
            options
        )
        |> Async.RunSynchronously

    match answer with
    | FSharpCheckFileAnswer.Succeeded r -> r
    | FSharpCheckFileAnswer.Aborted -> failwith "check aborted"

/// Write a minimal `.fsproj` with a `<TargetFramework>` and the given `<Compile Include="…">`
/// items, for tests that need `RegisterFromFsproj` to record both TFM and source files
/// (e.g. anything exercising canonical-DLL path lookup).
let writeMinimalFsproj (projPath: string) (tfm: string) (compiles: string list) =
    let compileItems =
        compiles
        |> List.map (fun c -> $"    <Compile Include=\"{c}\" />")
        |> String.concat "\n"

    let xml =
        "<Project>\n"
        + $"  <PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup>\n"
        + "  <ItemGroup>\n"
        + compileItems
        + "\n  </ItemGroup>\n"
        + "</Project>"

    File.WriteAllText(projPath, xml)

// ----------------------------------------------------------------------------
// SQLite connection pools: clear ONE database's, never the process's.
//
// `Microsoft.Data.Sqlite` pools connections per connection string, and a pooled
// connection outlives the `Database` that opened it — it keeps the file handle, so a
// later open can be handed a snapshot, or the inode of a deleted file, that the test did
// not expect. A test that needs its next open to be a genuinely NEW connection therefore
// drops the pool first.
//
// `SqliteConnection.ClearAllPools()` drops the pool of EVERY database in the process,
// including the ones the ~40 other test classes running in parallel are opening right
// then. It disposes the native handle under a class mid-open, and that class fails with
// `ObjectDisposedException 'SQLitePCL.sqlite3'` inside its own `openConnection` — a red
// naming a test that did nothing wrong, on a tree whose change touched none of it.
// Clearing BY CONNECTION STRING reaches only the database under test, whose path is the
// caller's own temp dir, so no other class can be standing in it.
// ----------------------------------------------------------------------------

/// The connection string `TestPrune.Core` opens `dbPath` with (`ImpactDbPool`'s key).
let sqliteConnectionString (dbPath: string) =
    FsHotWatch.TestPrune.ImpactDbPool.connectionString dbPath

/// Drop the pooled SQLite connections for `dbPath`, and only for `dbPath`, so the next
/// open of that database is a new connection.
let clearSqlitePool (dbPath: string) =
    FsHotWatch.TestPrune.ImpactDbPool.clear dbPath

/// The same clear, for a caller holding the database rather than its path: the key comes
/// from the library's own connection, so it cannot drift from the one it pools under.
let clearSqlitePoolForDb (db: TestPrune.Database.Database) =
    use conn = db.OpenConnection()
    Microsoft.Data.Sqlite.SqliteConnection.ClearPool(conn)

// ----------------------------------------------------------------------------
// Seeded test-prune environment scaffolding: `withSeededTestEnv` factors the ~25-line
// prelude several TestPrunePlugin regression guards share, so they don't accumulate
// near-duplicate boilerplate.
// ----------------------------------------------------------------------------

/// State handed to a `withSeededTestEnv` body. `FilePath` is absolute (temp dir + RelPath);
/// `RelPath` is the `Lib.fs` / `Lib.fsx` form the plugin sees.
type SeededTestEnv =
    { TmpDir: string
      Db: TestPrune.Database.Database
      Pipeline: FsHotWatch.CheckPipeline.CheckPipeline
      Host: FsHotWatch.PluginHost.PluginHost
      Checker: FSharpChecker
      ProjOptions: FSharpProjectOptions
      RelPath: string
      FilePath: string
      SeededSymbols: TestPrune.AstAnalyzer.SymbolInfo list }

/// Seed a one-file F# project into a temp dir, persist its symbols to a fresh SQLite DB,
/// mark the freshness sidecar clean, and hand the body a fully wired pipeline + plugin
/// host. Cleanup happens in `withTempDir`'s `finally`.
let withSeededTestEnv (prefix: string) (relPath: string) (source: string) (body: SeededTestEnv -> unit) : unit =
    withTempDir prefix (fun tmpDir ->
        let dbPath = Path.Combine(tmpDir, "tp.db")
        let filePath = Path.Combine(tmpDir, relPath)

        // Fresh checker per call (NOT sharedChecker): these envs drive script-closure
        // resolution + analyzeSource + CheckPipeline while ~5 other test classes hit the
        // shared instance concurrently, so its caches (keyed by options/paths) could bleed
        // state across tests. Costs ~3s per env for un-amortized framework resolution.
        let checker =
            FSharpChecker.Create(
                projectCacheSize = 200,
                keepAssemblyContents = true,
                keepAllBackgroundResolutions = true
            )

        File.WriteAllText(filePath, source)
        let sourceText = FSharp.Compiler.Text.SourceText.ofString source

        let projOptions =
            scriptProjectOptions (checker, filePath, sourceText)
            |> Async.RunSynchronously
            |> fst

        let seedResult =
            TestPrune.AstAnalyzer.analyzeSource checker filePath source projOptions "TestProject"
            |> Async.RunSynchronously

        let seededSymbols =
            match seedResult with
            | Error msg ->
                Xunit.Assert.Fail($"Initial analysis failed: {msg}")
                []
            | Ok result ->
                let normalized =
                    { result with
                        Symbols = TestPrune.AstAnalyzer.normalizeSymbolPaths tmpDir result.Symbols }

                let db = TestPrune.Database.Database.create dbPath
                db.RebuildProjects([ normalized ])
                normalized.Symbols

        // Sidecar must be clean for detectChanges to actually run (Path D gate).
        FsHotWatch.TestPrune.FileFreshness.save
            tmpDir
            (FsHotWatch.TestPrune.FileFreshness.markClean DateTime.UtcNow relPath Map.empty)

        let pipeline = FsHotWatch.CheckPipeline.CheckPipeline(checker)
        pipeline.RegisterProject(projOptions.ProjectFileName, projOptions)

        let host = createModelHost checker tmpDir

        let handler =
            FsHotWatch.TestPrune.TestPrunePlugin.create dbPath tmpDir None None None None None []

        host.RegisterHandler(handler)

        let env =
            { TmpDir = tmpDir
              Db = TestPrune.Database.Database.create dbPath
              Pipeline = pipeline
              Host = host
              Checker = checker
              ProjOptions = projOptions
              RelPath = relPath
              FilePath = filePath
              SeededSymbols = seededSymbols }

        body env)

// ----------------------------------------------------------------------------
// Log-global capture + serialization.
//
// `Logging.logLevel`/`verbose` are module-level mutables and `Console.Error` is
// process-wide. Under xUnit parallel execution these race across test classes: A's
// `setLogLevel`/`Console.SetError` lands between B's set and assert, so B reads the wrong
// level or captures the wrong writer. Every module touching them therefore carries
// `[<Collection(LogGlobalCollectionName)>]`, which serializes ONLY those modules; the ~40
// others keep running in parallel. Each site still does its own save / restore-in-`finally`
// dance, now safe because no other mutator runs concurrently.
// ----------------------------------------------------------------------------

/// Name of the serialized collection grouping every test class touching PROCESS-GLOBAL
/// state: the logging globals, `Console.Error`, the process ENVIRONMENT (`withEnv`), and the
/// process WORKING DIRECTORY (every relative path in every parallel test resolves against it).
///
/// The environment is the easiest of the three to miss: a class that mutates it and spawns
/// a child which snapshots it races every other class doing the same, and the symptom is
/// silent — an empty string where a value was expected, no exception, no timeout.
[<Literal>]
let LogGlobalCollectionName = "LogGlobal"

/// Serializes every test class touching the logging globals or `Console.Error`.
[<Xunit.CollectionDefinition(LogGlobalCollectionName, DisableParallelization = true)>]
type LogGlobalCollection() = class end

// ----------------------------------------------------------------------------
// Real-filesystem-watch serialization.
//
// Tests waiting on a live `FileSystemWatcher` OS event are timing-dependent: under heavy
// parallel CPU load the OS can take seconds to deliver, blowing the test's `signal.Wait`
// budget. Serializing them (as `MacFsEvents` already does) stops them competing with the
// rest of the suite for file-watch delivery while the machine is saturated.
// ----------------------------------------------------------------------------

/// Name of the serialized collection grouping tests that wait on a live
/// `FileSystemWatcher` OS event.
[<Literal>]
let FileWatchCollectionName = "FileWatch"

[<Xunit.CollectionDefinition(FileWatchCollectionName, DisableParallelization = true)>]
type FileWatchCollection() = class end

// ----------------------------------------------------------------------------
// Hang caps over real tool work.
//
// An xUnit `Timeout`, and a status wait in front of it, only report a hang. Over a run of
// the real pinned fantomas they must sit ABOVE the product's own bound on that run: below
// it, box load cancels the test before the product can decide, and the cap becomes an
// assertion about how fast `dotnet tool run` starts. Above it, a slow tool is the
// product's `TimedOut` outcome, which the test reports by name.
//
// docs/wall-clock-bounds.md lists every bound and the rule each one follows.
// ----------------------------------------------------------------------------

/// The product's bound on one real fantomas run (`FormatTimeoutDefaultSec`), in ms.
/// `FormatCheckPluginTests` pins it to the product constant.
[<Literal>]
let FantomasRunBudgetMs = 60_000

/// A wait for one real fantomas run to reach a terminal status: the run's own bound,
/// then time for the plugin to publish what the bound decided.
[<Literal>]
let FantomasRunWaitMs = 75_000

/// The xUnit cap for a test that runs the real fantomas: five runs at the product's
/// bound (the most any one test makes) plus a minute for everything around them.
[<Literal>]
let RealFantomasTestCapMs = 360_000

/// The xUnit cap for a synchronous test: one that waits on nothing real (in-process work
/// over temp files or a fixture), so its cap can only report a hang. A short one there
/// measures the box: a full run on a loaded box stalls such tests for 15 s and more.
[<Literal>]
let SyncHangBackstopMs = 60_000

/// The xUnit cap for an FsCheck property: thousands of generated cases of CPU-bound
/// in-process work, so its run time scales with the box's load and with the coverage
/// instrumentation CI runs it under, and its cap can only report a hang. Measured
/// 2026-10-23, each class run alone under `--coverage` at 1-min load 22-38: one test of
/// `EvidencePropertyTests` (20 000 chained mints) took 2.3-13.1 s, one of
/// `WorkLedgerPropertyTests` (600 sequences of up to 120 transitions) 1.1-3.1 s. A full
/// `mise run ci` on a loaded box stretched both past an earlier 30 s cap. This cap is nine
/// times the slowest solo reading.
[<Literal>]
let PropertyTestCapMs = 120_000

/// The xUnit cap for a test whose daemon discovers a real `.fsproj`. Discovery is an
/// in-process MSBuild evaluation with no product bound, and a process runs one
/// evaluation at a time (`Daemon.evaluateInProcess`), so in a full run each queues
/// behind every other test's. One project's evaluation takes about a second alone and
/// took 59.5 s in a loaded full run; this cap is five times that.
[<Literal>]
let InProcessEvaluationTestCapMs = 300_000

/// A wait whose event follows a real FCS type-check or lint pass. FCS has no product
/// bound to sit above, so this is the margin for a check slowed by a saturated box.
[<Literal>]
let RealCheckWaitMs = 30_000

/// The xUnit cap for a test that runs real FCS checks: above the waits it makes.
[<Literal>]
let RealCheckTestCapMs = 120_000

/// A wait for a test daemon's scan to reach a stage (its preprocessors, its end). Before
/// that the scan is in-process work with no product bound, and a worker tab at load 30+
/// held it past 40 s (FSHW-32). A wait on it also ends the moment the scan stops, so only
/// a scan still running meets this bound.
[<Literal>]
let ScanProgressWaitMs = 150_000

/// The xUnit cap for a test that makes one `ScanProgressWaitMs` wait and up to four
/// `HangWaitMs` waits around it (the child's exit, the held work's return, the reap, the
/// temp directory's teardown).
[<Literal>]
let ScanProgressTestCapMs = 300_000

/// A wait for a plugin run to settle, over in-process work and trivial children, which has
/// no product bound to sit above. A factory land gate at load 40-55 on 12 cores held a
/// TestPrune run over one `sh` child past a 60 s cap (FSHW-42).
[<Literal>]
let PluginRunWaitMs = 150_000

/// `PluginRunWaitMs` for the `Wait(TimeSpan)` overloads.
let PluginRunWait = TimeSpan.FromMilliseconds(float PluginRunWaitMs)

/// The xUnit cap for a test that settles one plugin run: one `PluginRunWaitMs` wait and up
/// to four `HangWaitMs` waits around it (quiescence, the host's teardown, the temp
/// directory's teardown, one more of the test's own). A test that settles n runs takes
/// n times this cap.
[<Literal>]
let PluginRunTestCapMs = 300_000

/// The xUnit cap for a test whose repository host starts sessions. Building a session is
/// in-process work with no product bound, and ending one waits up to the product's
/// `SessionRegistry.DetachBound` (60 s) per session, so a 60 s cap sat AT a product bound;
/// a factory land gate at load 40-55 on 12 cores cancelled one such test there (FSHW-42).
/// This cap is above two sessions' `DetachBound`, the temp directory's `HangWaitMs`
/// teardown, and two minutes of session building (`RepositoryHostTests` pins it).
[<Literal>]
let HostedSessionTestCapMs = 300_000

/// The xUnit cap for a test that measures its peak live heap in a child process of its own
/// (`HeapPin`): above the 420 s the test waits for that child, and its scratch directory's
/// `HangWaitMs` teardown.
[<Literal>]
let HeapPinTestCapMs = 480_000

/// The xUnit cap for a heap pin that may measure in three child processes, one after another.
[<Literal>]
let RepeatedHeapPinTestCapMs = 1_440_000

// ----------------------------------------------------------------------------
// Gated shell fixtures: a child that waits for the test, and stops waiting on its own.
//
// Shared between test projects because the defect is: an unbounded `while [ ! -f
// release ]` strands its child whenever the test fails before writing the release, and a
// stranded spinner polls fifty times a second on a core that every later run needs.
// ----------------------------------------------------------------------------

/// The wait a gated-host fixture spins on: poll until the test writes `release`, but never
/// past the guards. `polls` is the iteration cap, at 20ms apiece.
///
/// `-d tmpDir` is the guard that carries the failure path, and it is doing more work than it
/// looks. It reaps the child the moment `withTempDir` removes the tree, and -- unlike the
/// release file -- a deleted directory STAYS deleted. Writing the release from a `finally`
/// cannot be relied on to do this job, because it races that same cleanup: the file appears
/// microseconds before the tree it sits in is deleted, so a child polling every 20ms nearly
/// always wakes to find it gone again and spins on. That is measured, not theorised -- with
/// the release as the only mechanism the probe below still leaked a spinner; with `-d` alone
/// it exits in under half a second.
///
/// The cap covers the runs where the tree OUTLIVES them, where `-d` never fires: a hard
/// `[<Fact(Timeout = ...)>]` expiry abandons the test without unwinding any `finally`, and
/// `deleteTempDirResilient` deliberately gives up after ten attempts rather than fail a test,
/// leaving the directory behind. Callers set `polls` to
/// roughly twice their own xUnit budget, so a slow-but-correct run can never reach the cap --
/// xUnit fails the test first, which is what assertions like `not runTask.IsCompleted` rest
/// on -- while an orphan reaps itself inside a minute instead of polling until someone kills
/// it by hand. A capped-out wait exits non-zero rather than falling through, so the backstop
/// can never forge the completed work its caller is waiting for.
///
/// The guard belongs in the shell, not in the fixture, because every other bound available
/// here dies with the process that spawned the child. A runner config's `TimeoutSec` and the
/// 5-minute launch deadline are both enforced by a watchdog running INSIDE the test process,
/// and `[<Fact(Timeout = ...)>]` is xUnit's own: once the run exits or the test is abandoned,
/// none of them ever issues the kill. Worse for a wait like this one, which is silent --
/// `TimeoutSec = None` leaves the launch deadline as the only in-process escape, and it only
/// fires because a child that has produced no output reads as stalled. So this is not a
/// second belt over an existing one. It is the first bound that outlives its spawner, and the
/// only reason a stranded child stops on its own rather than polling until someone finds it.
let gatedWait (tmpDir: string) (release: string) (polls: int) =
    $"n=0; while [ -d '{tmpDir}' ] && [ ! -f '{release}' ] && [ $n -lt {polls} ]; "
    + "do sleep 0.02; n=$((n+1)); done; "
    + $"[ -f '{release}' ] || exit 91"

/// Run `body` against the release file that ends a `gatedWait`, writing that file from a
/// `finally` so a body that throws still lets the child go.
///
/// This release is the fast path, NOT the reaper. Whenever the gate's directory is torn down
/// -- the usual case, under `withTempDir` -- `gatedWait`'s `-d` guard is what actually ends
/// the wait, because this write races that cleanup and generally loses (see `gatedWait`).
/// It earns its place in the case where the directory SURVIVES the failure and `-d` never
/// fires: `deleteTempDirResilient` gives up after ten attempts rather than fail a test, and a
/// gate rooted anywhere that is not deleted has no `-d` to fall back on. There, this is the
/// only thing that stops the child short of the cap.
let withReleaseGate (tmpDir: string) (name: string) (body: string -> 'a) : 'a =
    let release = System.IO.Path.Combine(tmpDir, $"release-{name}")

    try
        body release
    finally
        // A release into a directory already gone is moot -- `gatedWait`'s `-d` guard has
        // ended the wait -- and throwing here would mask the failure that got us here.
        try
            System.IO.File.WriteAllText(release, "")
        with _ ->
            ()

/// A minimal RunVerdict for tests that only exercise the status TRANSITION — the content is
/// irrelevant to them, but the type will not let a terminal status exist without one.
let testVerdict: FsHotWatch.Events.RunVerdict =
    FsHotWatch.Events.RunVerdict.create "test verdict" System.TimeSpan.Zero

/// Completed status at `at`, carrying the canonical test verdict.
let completedAt (at: System.DateTime) : FsHotWatch.Events.PluginStatus =
    FsHotWatch.Events.Completed(at, testVerdict)

/// Failed status at `at`, carrying the canonical test verdict.
let failedAt (error: string) (at: System.DateTime) : FsHotWatch.Events.PluginStatus =
    FsHotWatch.Events.Failed(error, at, testVerdict)

/// Cached per-file terminal for cache-entry fixtures. Per-file entries carry no summary or
/// timestamp by construction, only the measured duration — the replay
/// derives the summary from the live ledger.
let cachedFileDone: FsHotWatch.TaskCache.CachedStatus =
    FsHotWatch.TaskCache.CachedFileCompleted System.TimeSpan.Zero

/// Cached whole-run terminal carrying the canonical test verdict (run entries are keyed on
/// their full input, so the verdict replays verbatim).
let cachedRunDone: FsHotWatch.TaskCache.CachedStatus =
    FsHotWatch.TaskCache.CachedRunCompleted testVerdict

/// `IpcParsing.parsePluginStatuses` for tests asserting on the CONTENTS of a payload they
/// already know parses. Fails the test on an unreadable payload rather than degrading to an
/// empty map, so a test can't quietly start asserting over nothing.
let parseStatuses (json: string) : Map<string, FsHotWatch.Cli.RunOnceOutput.ParsedPluginStatus> =
    match FsHotWatch.Cli.IpcParsing.parsePluginStatuses json with
    | Ok statuses -> statuses
    | Error reason -> failwithf "the plugin-status payload could not be read: %s\n%s" reason json

// ---------------------------------------------------------------------------
// cold-vs-cached ledger parity, against REAL plugin handlers
// ---------------------------------------------------------------------------
//
// A cache HIT must leave the ledger exactly where a cache MISS leaves it. The
// replay used to call `ClearPlugin` — the plugin's ENTIRE ledger — for every
// whole-run event and then replay only the errors captured in that one batch, so
// a hit silently destroyed findings a miss keeps. The verdict gates on the
// ledger, which made it a FALSE GREEN.
//
// `PluginFrameworkTests` pins that at the shared seam with a synthetic handler.
// These helpers let each PRODUCTION plugin pin it for its OWN handler, whose
// clear/report shape the seam test does not know: `build` and `file-command`
// only ever touch their own pseudo-file, while `test-prune` genuinely clears
// everything and re-reports the outstanding set. The three must therefore assert
// DIFFERENT outcomes, and a single seam test cannot say which one each plugin
// owes.
//
// The instrument is an OUT-OF-BATCH SENTINEL: a finding about a file the run
// never mentions, seeded straight into the real ledger. It is precisely what the
// blanket clear destroyed, and it is what makes a cold-vs-cached comparison
// non-vacuous — a plugin's own findings were replayed correctly even while the
// bug was live, so "both ledgers are non-empty" would have passed throughout.

/// A path no plugin under test ever reports about, so nothing short of a blanket
/// clear can remove a finding keyed to it.
let outOfBatchFile = "/tmp/fshw-out-of-batch/Earlier.fs"

let outOfBatchEntry: FsHotWatch.ErrorLedger.ErrorEntry =
    FsHotWatch.ErrorLedger.ErrorEntry.error "out-of-batch sentinel"

/// Seed the sentinel into `plugin`'s slice of the host's REAL ledger — the same
/// ledger `fshw status` lists and the verdict gates on, not a stand-in.
let seedOutOfBatch (host: FsHotWatch.PluginHost.PluginHost) (plugin: string) =
    host.ReportErrors(plugin, outOfBatchFile, [ outOfBatchEntry ])

/// `plugin`'s whole ledger slice, sorted so equality is about content rather
/// than insertion order.
let ledgerSlice (host: FsHotWatch.PluginHost.PluginHost) (plugin: string) =
    host.GetErrorsByPlugin plugin |> Map.toList |> List.sortBy fst

/// Whether the out-of-batch sentinel is still in `plugin`'s ledger slice.
let ledgerHasOutOfBatch (host: FsHotWatch.PluginHost.PluginHost) (plugin: string) =
    host.GetErrorsByPlugin plugin |> Map.containsKey outOfBatchFile

/// The terminal verdict summary the UI would render for `plugin`; "" while
/// non-terminal.
let terminalSummaryOf (host: FsHotWatch.PluginHost.PluginHost) (plugin: string) =
    match host.GetStatus plugin with
    | Some(Completed(_, v)) -> v.Summary
    | Some(Failed(_, _, v)) -> v.Summary
    | _ -> ""

/// Poll until `plugin`'s terminal verdict carries the framework's `(cached)`
/// marker, returning whether it did.
///
/// THE POSITIVE CONTROL for every parity assertion below. Without it a parity
/// test passes vacuously the moment the second dispatch quietly MISSES: the two
/// ledgers agree because both were produced by a real run, and the replay path —
/// the only thing under test — was never entered. `(cached)` is stamped by
/// `tryReplayCache` itself, so it cannot appear on anything but a served replay.
///
/// It also orders the read: the replay writes the ledger BEFORE it reports the
/// status, so a visible `(cached)` means the replayed ledger has already landed.
let waitForCachedReplay (host: FsHotWatch.PluginHost.PluginHost) (plugin: string) (timeoutMs: int) =
    waitUntilTrue (fun () -> (terminalSummaryOf host plugin).Contains "(cached)") timeoutMs

/// The full-suite baseline every green in these tests is relative to.
/// One fixture, so a test that grades a green names the SAME baseline the daemon reply
/// it mocks reports — a green and its baseline are one value, not two settings.
/// The project-model readings a verdict can be graded against. `available`
/// is what every healthy fixture reports — one value, so a test whose subject is not the
/// model cannot accidentally grade against an unavailable one and pass for the wrong reason.
module ProjectModelFixtures =
    let counts: FsHotWatch.ProjectModel.Counts =
        { Discovered = 3
          Loaded = 3
          OptionsMapped = 3
          Registered = 3 }

    let observation = FsHotWatch.ProjectModel.ofCompleted 7L counts

    let available = FsHotWatch.Cli.IpcParsing.ProjectModelReading.Observed observation

    /// The wire reply fragment the daemon serves for `available` — prefixed with a comma,
    /// ready to splice into a hand-written `GetDiagnostics` JSON object.
    let replyFragment =
        ""","projectModel":{"schema":"fshw-project-model-v1","status":"available","generation":7,"counts":{"discovered":3,"loaded":3,"optionsMapped":3,"registered":3},"reasonCode":null}"""

module BaselineFixtures =
    let runId = System.Guid.Parse("b0000000-1100-4000-8000-000000000110")

    let earnedAt = System.DateTime(2026, 9, 6, 12, 0, 0, System.DateTimeKind.Utc)

    let ref: FsHotWatch.Cli.IpcParsing.BaselineRef =
        { RunId = runId
          EarnedAt = earnedAt
          Projects = 1 }

    let reading = FsHotWatch.Cli.IpcParsing.BaselineReading.Valid ref
    let baseline = FsHotWatch.Cli.CheckVerdict.Baseline.FullSuiteRun ref

    /// The JSON fragment a mocked `test-scope` reply carries for this baseline —
    /// appended inside the reply object, so `"kind":"full",...` stays as written.
    let replyFragment =
        $""","baseline":{{"runId":"{runId.ToString("N")}","earnedAt":"{earnedAt.ToString("o")}","projects":["P"]}}"""

    /// `TestRunReport.ofScopeOnly`, carrying this baseline — for tests whose subject is
    /// the scope, the comparison or the rendering, not the baseline.
    let reportOf (scope: FsHotWatch.Cli.IpcParsing.TestScope) : FsHotWatch.Cli.IpcParsing.TestRunReport =
        { FsHotWatch.Cli.IpcParsing.TestRunReport.ofScopeOnly scope with
            Baseline = reading }

    let isGreen (o: FsHotWatch.Cli.Verdict.Outcome) =
        match o with
        | FsHotWatch.Cli.Verdict.Green _ -> true
        | FsHotWatch.Cli.Verdict.Red
        | FsHotWatch.Cli.Verdict.Incomplete _
        | FsHotWatch.Cli.Verdict.ModelUnavailable _ -> false

module VerdictFixtures =
    /// A check's verdict graded from `report` — for tests about what a test-scope reading
    /// puts in the verdict, not about the outcome. The outcome is `Incomplete`, the one
    /// outcome no other field constrains.
    let checkVerdict (report: FsHotWatch.Cli.IpcParsing.TestRunReport) : FsHotWatch.Cli.Verdict.Verdict =
        let tree: FsHotWatch.TreeHash.Tree =
            { Hash = "sha256:fixture"
              FileCount = 1
              SkippedCount = 0
              DeclaredCount = 0
              AbsentDeclarationCount = 0 }

        FsHotWatch.Cli.Verdict.create
            FsHotWatch.Cli.Verdict.Check
            report
            tree
            (Some [])
            (FsHotWatch.Cli.Verdict.Incomplete "fixture")
            2
            []
            []
            FsHotWatch.Cli.Verdict.CheckComparison.notRecorded
            []
            ProjectModelFixtures.available
            (fun _ -> Map.empty)

    /// The `scope` object `.fshw/verdict.json` records for a check graded from `report`.
    let scopeOnTheWire (report: FsHotWatch.Cli.IpcParsing.TestRunReport) : System.Text.Json.Nodes.JsonNode =
        (System.Text.Json.Nodes.JsonNode.Parse(FsHotWatch.Cli.Verdict.serialize (checkVerdict report))).["scope"]

/// The bound on one real `git` or `jj` command (`RealTools.run`): it ends a command that
/// hangs. Each fact that makes real commands is capped above the bounds of all of them.
/// Here, not in `RealTools.fs`, so the wait-floor scan reads it by name in every suite.
[<Literal>]
let RealCommandMs = 20_000

/// A memory-pressure reading that is not pressure (the macOS kernel's level 1, normal):
/// for tests about what a coverage ingest stores, which must not depend on the test box's
/// own memory (FSHW-48).
let noMemoryPressure () =
    FsHotWatch.IdleExit.PressureReading.KernelLevel 1

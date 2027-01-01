module FsHotWatch.Tests.DaemonConfigTests

open System.IO
open System.Text.Json
open Xunit
open Swensen.Unquote
open FsHotWatch.Cli.DaemonConfig
open FsHotWatch.Daemon
open FsHotWatch.ErrorLedger
open FsHotWatch.InMemoryCheckCache
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.WatchedDir

// --- Helper: defaults with known cache backend ---

let private defaults: DaemonConfiguration = defaultTestConfig ()

/// A window the test knows is positive.
let private window (n: int) : FsHotWatch.IdleExit.PositiveMinutes =
    FsHotWatch.IdleExit.PositiveMinutes.tryCreate n |> Option.get

// --- parseConfig: empty JSON ---

[<Fact(Timeout = 15000)>]
let ``parseConfig with empty JSON returns defaults`` () =
    let config = parseConfig "{}" defaults

    test
        <@
            config.Build = Some
                [ {| Command = "dotnet"
                     Args = "build"
                     BuildTemplate = None
                     DependsOn = []
                     TimeoutSec = None |} ]
        @>

    test <@ config.Format = Auto @>
    test <@ config.Lint = true @>
    test <@ config.Cache = NoCache @>
    test <@ config.Analyzers = None @>
    test <@ config.Tests = None @>
    test <@ config.FileCommands |> List.isEmpty @>
    test <@ config.Exclude |> List.isEmpty @>
    test <@ config.LogDir = DefaultLogDir @>

// AUTOMATION-1543: a daemon log inside the watched tree comes back to the daemon as
// file events — every flush is one fseventsd queues for every client watching the
// checkout until that client drains. A laptop land daemon's `logs/daemon.log` reached
// 207 MB inside its own stream's root.
[<Fact(Timeout = 15000)>]
let ``the default daemon log lies under a directory every native stream excludes in the kernel`` () =
    let root = "/repo"
    let log = DaemonLog.file root DefaultLogDir

    test
        <@
            FsHotWatch.Watcher.kernelExclusions root
            |> List.exists (fun excluded -> FsHotWatch.WatchRouter.isWithin excluded log)
        @>

[<Fact(Timeout = 15000)>]
let ``the default daemon log lies under a directory the polling walk never visits`` () =
    let firstSegment = DefaultLogDir.Replace('\\', '/').Split('/').[0]
    test <@ FsHotWatch.SafeWalk.ToolingExcludedDirs |> Set.contains firstSegment @>

[<Fact(Timeout = 15000)>]
let ``an explicit logDir still overrides the default`` () =
    let config = parseConfig """{ "logDir": "logs" }""" defaults
    test <@ config.LogDir = "logs" @>

// --- Global timeoutSec default (item 1) ---

[<Fact(Timeout = 15000)>]
let ``loadConfig on a repo with no .fshw.json applies the baked-in default timeout (not infinite)`` () =
    // The primary wedge cure: with no config at all the bound must be finite, not
    // Infinite. This is the production path (defaultConfigFor), distinct from
    // parseConfig's "inherit the caller's defaults" fallback.
    let tmp = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-noconfig"

    Directory.CreateDirectory(tmp) |> ignore

    try
        let config = loadConfig tmp
        test <@ config.TimeoutSec = Some DefaultGlobalTimeoutSec @>
        test <@ DefaultGlobalTimeoutSec = 1200 @>
    finally
        Directory.Delete(tmp, true)

[<Fact(Timeout = 15000)>]
let ``parseConfig timeoutSec 0 disables the global default (opt-out to unbounded)`` () =
    let config = parseConfig """{"timeoutSec": 0}""" defaults
    test <@ config.TimeoutSec = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig timeoutSec false disables the global default`` () =
    let config = parseConfig """{"timeoutSec": false}""" defaults
    test <@ config.TimeoutSec = None @>

[<Fact(Timeout = 15000)>]
let ``positive global timeoutSec flows to build/tests/fileCommands entries that omit their own`` () =
    let json =
        """{ "timeoutSec": 45,
             "build": { "command": "dotnet", "args": "build" },
             "tests": { "projects": [ { "project": "P" } ] },
             "fileCommands": [ { "name": "fc", "pattern": "*.sql", "command": "echo" } ] }"""

    let config = parseConfig json defaults
    // Per-entry overrides stay None and inherit at registration time, via
    // `b.TimeoutSec |> Option.orElse config.TimeoutSec` in registerPlugins.
    test <@ config.TimeoutSec = Some 45 @>

    match config.Build with
    | Some [ b ] -> test <@ (b.TimeoutSec |> Option.orElse config.TimeoutSec) = Some 45 @>
    | other -> failwithf "expected one build entry, got %A" other

    match config.Tests with
    | Some t ->
        match t.Projects with
        | [ p ] -> test <@ (p.TimeoutSec |> Option.orElse config.TimeoutSec) = Some 45 @>
        | other -> failwithf "expected one test project, got %A" other
    | None -> failwith "expected tests config"

    match config.FileCommands with
    | [ fc ] -> test <@ (fc.TimeoutSec |> Option.orElse config.TimeoutSec) = Some 45 @>
    | other -> failwithf "expected one fileCommand, got %A" other

// --- parseConfig: logDir ---

[<Fact(Timeout = 15000)>]
let ``parseConfig logDir custom value overrides default`` () =
    let config = parseConfig """{"logDir": "var/log"}""" defaults
    test <@ config.LogDir = "var/log" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig logDir absolute path is preserved`` () =
    let config = parseConfig """{"logDir": "/var/log/fshw"}""" defaults
    test <@ config.LogDir = "/var/log/fshw" @>

// --- parseConfig: fsEventsLatencyMs ---

[<Fact(Timeout = 15000)>]
let ``parseConfig fsEventsLatencyMs custom value overrides default`` () =
    let config = parseConfig """{"fsEventsLatencyMs": 100}""" defaults
    test <@ config.FsEventsLatencyMs = 100 @>

[<Fact(Timeout = 15000)>]
let ``parseConfig fsEventsLatencyMs absent yields default 250`` () =
    let config = parseConfig "{}" defaults
    test <@ config.FsEventsLatencyMs = 250 @>

[<Fact(Timeout = 15000)>]
let ``parseConfig fsEventsLatencyMs zero is valid (no coalescing)`` () =
    let config = parseConfig """{"fsEventsLatencyMs": 0}""" defaults
    test <@ config.FsEventsLatencyMs = 0 @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"fsEventsLatencyMs": -10}""", "-10")>]
[<InlineData("""{"fsEventsLatencyMs": "nope"}""", "nope")>]
[<InlineData("""{"fsEventsLatencyMs": 2.5}""", "2.5")>]
let ``parseConfig fsEventsLatencyMs that is not a non-negative integer is a ConfigErrorException naming it``
    (json: string, bad: string)
    =
    // Was a warning and a silent fall-back to 250 — a mistyped latency then measured
    // the default while the config claimed otherwise.
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "fsEventsLatencyMs" @>
    test <@ ex.message.Contains bad @>

// --- parseConfig: checker.cacheSizeFactor ---

[<Fact(Timeout = 15000)>]
let ``parseConfig checker cacheSizeFactor absent yields the FCS default 100`` () =
    let config = parseConfig "{}" defaults
    test <@ config.CheckerCacheSizeFactor = 100 @>
    test <@ config.CheckerCacheSizeFactor = Daemon.DefaultCheckerCacheSizeFactor @>

[<Fact(Timeout = 15000)>]
let ``parseConfig checker without cacheSizeFactor yields the default`` () =
    let config = parseConfig """{"checker": {}}""" defaults
    test <@ config.CheckerCacheSizeFactor = 100 @>

[<Fact(Timeout = 15000)>]
let ``parseConfig checker cacheSizeFactor positive value is used`` () =
    let config = parseConfig """{"checker": {"cacheSizeFactor": 10}}""" defaults
    test <@ config.CheckerCacheSizeFactor = 10 @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"checker": {"cacheSizeFactor": 0}}""")>]
[<InlineData("""{"checker": {"cacheSizeFactor": -5}}""")>]
[<InlineData("""{"checker": {"cacheSizeFactor": 2.5}}""")>]
[<InlineData("""{"checker": {"cacheSizeFactor": "10"}}""")>]
[<InlineData("""{"checker": {"cacheSizeFactor": 99999999999}}""")>]
[<InlineData("""{"checker": 10}""")>]
let ``parseConfig checker cacheSizeFactor that is not a positive integer is a ConfigErrorException`` (json: string) =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "checker" @>

// --- parseConfig: checker.maxConcurrentChecks (AUTOMATION-1779) ---

let private checkBound (config: DaemonConfiguration) : int =
    FsHotWatch.WorkScheduler.CheckConcurrency.value config.MaxConcurrentChecks

[<Fact(Timeout = 15000)>]
let ``parseConfig checker maxConcurrentChecks absent is one check per processor, as before the key`` () =
    test <@ checkBound (parseConfig "{}" defaults) = System.Environment.ProcessorCount @>

    test
        <@
            checkBound (parseConfig """{"checker": {"cacheSizeFactor": 10}}""" defaults) = System.Environment.ProcessorCount
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig checker maxConcurrentChecks positive value is used`` () =
    let config = parseConfig """{"checker": {"maxConcurrentChecks": 3}}""" defaults
    test <@ checkBound config = 3 @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"checker": {"maxConcurrentChecks": 0}}""")>]
[<InlineData("""{"checker": {"maxConcurrentChecks": -2}}""")>]
[<InlineData("""{"checker": {"maxConcurrentChecks": 2.5}}""")>]
[<InlineData("""{"checker": {"maxConcurrentChecks": "4"}}""")>]
[<InlineData("""{"checker": {"maxConcurrentChecks": null}}""")>]
[<InlineData("""{"checker": {"maxConcurrentChecks": 99999999999}}""")>]
let ``parseConfig checker maxConcurrentChecks that is not a positive integer is a ConfigErrorException``
    (json: string)
    =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "checker.maxConcurrentChecks" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a repository host admits checks at its launch worktree's configured bound`` () =
    withTempDir "cfg-host-checks" (fun dir ->
        File.WriteAllText(Path.Combine(dir, ".fshw.json"), """{"checker": {"maxConcurrentChecks": 2}}""")
        test <@ FsHotWatch.WorkScheduler.CheckConcurrency.value (hostCheckConcurrency dir) = 2 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a repository host whose launch config is refused admits one check per processor`` () =
    withTempDir "cfg-host-checks-bad" (fun dir ->
        File.WriteAllText(Path.Combine(dir, ".fshw.json"), """{"checker": {"maxConcurrentChecks": 0}}""")

        test
            <@
                FsHotWatch.WorkScheduler.CheckConcurrency.value (hostCheckConcurrency dir) = System.Environment.ProcessorCount
            @>)

// --- parseConfig: run-level hooks ---

[<Fact(Timeout = 15000)>]
let ``parseConfig run-level beforeRun/afterRun/runHookTimeoutSec round-trip to Some`` () =
    let config =
        parseConfig """{"beforeRun": "acquire-lock", "afterRun": "release-lock", "runHookTimeoutSec": 30}""" defaults

    test <@ config.BeforeRun = Some "acquire-lock" @>
    test <@ config.AfterRun = Some "release-lock" @>
    test <@ config.RunHookTimeoutSec = Some 30 @>

[<Fact(Timeout = 15000)>]
let ``parseConfig run-level hooks absent yield None`` () =
    let config = parseConfig "{}" defaults
    test <@ config.BeforeRun = None @>
    test <@ config.AfterRun = None @>
    test <@ config.RunHookTimeoutSec = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig run-level hook set to false yields None (opt-out without deleting)`` () =
    let config = parseConfig """{"beforeRun": false, "afterRun": false}""" defaults
    test <@ config.BeforeRun = None @>
    test <@ config.AfterRun = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig runHookTimeoutSec false or zero yields None (falls through the chain)`` () =
    let viaFalse = parseConfig """{"runHookTimeoutSec": false}""" defaults
    test <@ viaFalse.RunHookTimeoutSec = None @>
    let viaZero = parseConfig """{"runHookTimeoutSec": 0}""" defaults
    test <@ viaZero.RunHookTimeoutSec = None @>

// --- parseConfig: runHookCommands (which verbs the run-level hooks bracket) ---

[<Fact(Timeout = 15000)>]
let ``parseConfig runHookCommands absent brackets BOTH verbs`` () =
    // The compatibility property: this key is a pure addition, so an fshw upgrade must
    // never silently stop bracketing a run that used to be bracketed.
    let config = parseConfig "{}" defaults
    test <@ config.RunHookCommands = DefaultRunHookCommands @>
    test <@ config.RunHookCommands = Set.ofList [ RunHookCommand.Check; RunHookCommand.Confirm ] @>

[<Fact(Timeout = 15000)>]
let ``parseConfig runHookCommands confirm-only selects confirm and NOT check`` () =
    let config = parseConfig """{"runHookCommands": ["confirm"]}""" defaults
    test <@ config.RunHookCommands = Set.singleton RunHookCommand.Confirm @>
    test <@ not (Set.contains RunHookCommand.Check config.RunHookCommands) @>

[<Fact(Timeout = 15000)>]
let ``parseConfig runHookCommands accepts both verbs explicitly, in any case or spacing`` () =
    let config = parseConfig """{"runHookCommands": ["CONFIRM", " Check "]}""" defaults
    test <@ config.RunHookCommands = DefaultRunHookCommands @>

[<Fact(Timeout = 15000)>]
let ``parseConfig runHookCommands empty array is legal and brackets nothing`` () =
    // An explicit `[]` is HONOURED, matching the opt-out idiom of the sibling run-hook
    // keys. It is the only input that can disable bracketing.
    let config = parseConfig """{"runHookCommands": []}""" defaults
    test <@ Set.isEmpty config.RunHookCommands @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"runHookCommands": ["chekc", "confrim"]}""", "chekc")>]
[<InlineData("""{"runHookCommands": ["confirm", "chekc"]}""", "chekc")>]
let ``parseConfig runHookCommands with an unknown verb is a ConfigErrorException naming it and the accepted verbs``
    (json: string, bad: string)
    =
    // A typo must never change which verbs are bracketed. Dropping it used to
    // silently un-bracket the verb the typo was meant to name (`["confirm", "chekc"]`
    // bracketed confirm only), and a warning scrolls past inside a long gate.
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "runHookCommands" @>
    test <@ ex.message.Contains bad @>
    test <@ ex.message.Contains "check" && ex.message.Contains "confirm" @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"runHookCommands": "confirm"}""")>]
[<InlineData("""{"runHookCommands": 3}""")>]
[<InlineData("""{"runHookCommands": {"confirm": true}}""")>]
[<InlineData("""{"runHookCommands": ["confirm", 3]}""")>]
let ``parseConfig runHookCommands of the wrong shape is a ConfigErrorException`` (json: string) =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "runHookCommands" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig runHookCommands false or null is the default, bracketing BOTH`` () =
    // `false` reads as "I am not using this key", like the sibling run-hook keys.
    for json in [ """{"runHookCommands": false}"""; """{"runHookCommands": null}""" ] do
        let config = parseConfig json defaults
        test <@ config.RunHookCommands = DefaultRunHookCommands @>

[<Fact(Timeout = 15000)>]
let ``parseConfig keeps the run-level beforeRun separate from tests.beforeRun`` () =
    // Top-level `beforeRun` is run-level; `tests.beforeRun` is per test run. Different
    // scopes, and they must not fold into each other.
    let config =
        parseConfig
            """{"beforeRun": "run-level", "tests": {"beforeRun": "test-level", "projects": [{"project": "P"}]}}"""
            defaults

    test <@ config.BeforeRun = Some "run-level" @>
    // a string in the config is now a ONE-STEP chain.
    test <@ config.Tests |> Option.map (fun t -> t.BeforeRun) = Some(Some [ "test-level" ]) @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests beforeRun array preserves nonblank steps in order`` () =
    let config =
        parseConfig """{"tests": {"beforeRun": ["first", "  ", "second"], "projects": [{"project": "P"}]}}""" defaults

    test <@ config.Tests |> Option.bind _.BeforeRun = Some [ "first"; "second" ] @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests beforeRun empty array disables the hook`` () =
    let config =
        parseConfig """{"tests": {"beforeRun": [], "projects": [{"project": "P"}]}}""" defaults

    test <@ config.Tests |> Option.bind _.BeforeRun = None @>

// --- parseConfig: includeOutsideRepo ---

[<Fact(Timeout = 15000)>]
let ``parseConfig includeOutsideRepo true overrides the default`` () =
    let config = parseConfig """{"includeOutsideRepo": true}""" defaults
    test <@ config.IncludeOutsideRepo = true @>

[<Fact(Timeout = 15000)>]
let ``parseConfig includeOutsideRepo false is honored`` () =
    let config = parseConfig """{"includeOutsideRepo": false}""" defaults
    test <@ config.IncludeOutsideRepo = false @>

[<Fact(Timeout = 15000)>]
let ``parseConfig includeOutsideRepo absent defaults to false`` () =
    let config = parseConfig "{}" defaults
    test <@ config.IncludeOutsideRepo = false @>

// --- parseConfig: idleExitMin ---

[<Fact(Timeout = 15000)>]
let ``parseConfig idleExitMin absent yields Absent (AUTO)`` () =
    let config = parseConfig "{}" defaults
    test <@ config.IdleExitMin = FsHotWatch.IdleExit.IdleExitConfig.Absent @>

[<Fact(Timeout = 15000)>]
let ``parseConfig idleExitMin positive yields Minutes`` () =
    let config = parseConfig """{"idleExitMin": 45}""" defaults
    test <@ config.IdleExitMin = FsHotWatch.IdleExit.IdleExitConfig.Minutes(window 45) @>

[<Fact(Timeout = 15000)>]
let ``parseConfig idleExitMin zero yields Disabled`` () =
    let config = parseConfig """{"idleExitMin": 0}""" defaults
    test <@ config.IdleExitMin = FsHotWatch.IdleExit.IdleExitConfig.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig idleExitMin false yields Disabled`` () =
    let config = parseConfig """{"idleExitMin": false}""" defaults
    test <@ config.IdleExitMin = FsHotWatch.IdleExit.IdleExitConfig.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig idleExitMin negative yields Disabled`` () =
    let config = parseConfig """{"idleExitMin": -5}""" defaults
    test <@ config.IdleExitMin = FsHotWatch.IdleExit.IdleExitConfig.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig idleExitMin true yields Disabled`` () =
    let config = parseConfig """{"idleExitMin": true}""" defaults
    test <@ config.IdleExitMin = FsHotWatch.IdleExit.IdleExitConfig.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig idleExitMin non-numeric string yields Absent`` () =
    let config = parseConfig """{"idleExitMin": "nope"}""" defaults
    test <@ config.IdleExitMin = FsHotWatch.IdleExit.IdleExitConfig.Absent @>

// --- parseConfig: pressureIdleFloorMin ---

[<Fact(Timeout = 15000)>]
let ``parseConfig pressureIdleFloorMin absent yields Absent (default 2)`` () =
    let config = parseConfig "{}" defaults
    test <@ config.PressureIdleFloorMin = FsHotWatch.IdleExit.PressureFloorConfig.Absent @>

[<Fact(Timeout = 15000)>]
let ``parseConfig pressureIdleFloorMin positive yields Minutes`` () =
    let config = parseConfig """{"pressureIdleFloorMin": 5}""" defaults
    test <@ config.PressureIdleFloorMin = FsHotWatch.IdleExit.PressureFloorConfig.Minutes(window 5) @>

[<Fact(Timeout = 15000)>]
let ``parseConfig pressureIdleFloorMin zero yields Disabled`` () =
    let config = parseConfig """{"pressureIdleFloorMin": 0}""" defaults
    test <@ config.PressureIdleFloorMin = FsHotWatch.IdleExit.PressureFloorConfig.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig pressureIdleFloorMin false yields Disabled`` () =
    let config = parseConfig """{"pressureIdleFloorMin": false}""" defaults
    test <@ config.PressureIdleFloorMin = FsHotWatch.IdleExit.PressureFloorConfig.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig pressureIdleFloorMin negative yields Disabled`` () =
    let config = parseConfig """{"pressureIdleFloorMin": -10}""" defaults
    test <@ config.PressureIdleFloorMin = FsHotWatch.IdleExit.PressureFloorConfig.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig pressureIdleFloorMin true yields Disabled`` () =
    let config = parseConfig """{"pressureIdleFloorMin": true}""" defaults
    test <@ config.PressureIdleFloorMin = FsHotWatch.IdleExit.PressureFloorConfig.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig pressureIdleFloorMin non-numeric string yields Absent`` () =
    let config = parseConfig """{"pressureIdleFloorMin": "nope"}""" defaults
    test <@ config.PressureIdleFloorMin = FsHotWatch.IdleExit.PressureFloorConfig.Absent @>

// --- parseConfig: exclude ---

[<Fact(Timeout = 15000)>]
let ``parseConfig exclude with patterns`` () =
    let config = parseConfig """{"exclude": ["vendor/", "generated/"]}""" defaults
    test <@ config.Exclude = [ "vendor/"; "generated/" ] @>

[<Fact(Timeout = 15000)>]
let ``parseConfig exclude empty array`` () =
    let config = parseConfig """{"exclude": []}""" defaults
    test <@ config.Exclude |> List.isEmpty @>

[<Fact(Timeout = 15000)>]
let ``parseConfig no exclude returns empty list`` () =
    let config = parseConfig """{}""" defaults
    test <@ config.Exclude |> List.isEmpty @>

// --- parseConfig: build ---

[<Fact(Timeout = 15000)>]
let ``parseConfig build false disables build`` () =
    let config = parseConfig """{"build": false}""" defaults
    test <@ config.Build = Some [] @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build true uses default build`` () =
    let config = parseConfig """{"build": true}""" defaults

    test
        <@
            config.Build = Some
                [ {| Command = "dotnet"
                     Args = "build"
                     BuildTemplate = None
                     DependsOn = []
                     TimeoutSec = None |} ]
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build object with custom command and args`` () =
    let config =
        parseConfig """{"build": {"command": "make", "args": "all"}}""" defaults

    test
        <@
            config.Build = Some
                [ {| Command = "make"
                     Args = "all"
                     BuildTemplate = None
                     DependsOn = []
                     TimeoutSec = None |} ]
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build object with only command uses default args`` () =
    let config = parseConfig """{"build": {"command": "make"}}""" defaults

    test
        <@
            config.Build = Some
                [ {| Command = "make"
                     Args = "build"
                     BuildTemplate = None
                     DependsOn = []
                     TimeoutSec = None |} ]
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build object with only args uses default command`` () =
    let config = parseConfig """{"build": {"args": "release"}}""" defaults

    test
        <@
            config.Build = Some
                [ {| Command = "dotnet"
                     Args = "release"
                     BuildTemplate = None
                     DependsOn = []
                     TimeoutSec = None |} ]
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build empty object uses defaults`` () =
    let config = parseConfig """{"build": {}}""" defaults

    test
        <@
            config.Build = Some
                [ {| Command = "dotnet"
                     Args = "build"
                     BuildTemplate = None
                     DependsOn = []
                     TimeoutSec = None |} ]
        @>

// --- parseConfig: format ---

[<Fact(Timeout = 15000)>]
let ``parseConfig format true returns Auto`` () =
    let config = parseConfig """{"format": true}""" defaults
    test <@ config.Format = Auto @>

[<Fact(Timeout = 15000)>]
let ``parseConfig format false returns Off`` () =
    let config = parseConfig """{"format": false}""" defaults
    test <@ config.Format = Off @>

[<Fact(Timeout = 15000)>]
let ``parseConfig format check string returns Check`` () =
    let config = parseConfig """{"format": "check"}""" defaults
    test <@ config.Format = Check @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"format": "chek"}""", "chek")>]
[<InlineData("""{"format": 1}""", "1")>]
let ``parseConfig format unknown value is a ConfigErrorException naming it and the accepted values``
    (json: string, bad: string)
    =
    // Was a warning and a silent fall-back to Auto — so `"chek"` quietly REWROTE files.
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "format" @>
    test <@ ex.message.Contains bad @>

    test
        <@
            ex.message.Contains "check"
            && ex.message.Contains "auto"
            && ex.message.Contains "off"
        @>

// --- parseConfig: lint ---

[<Fact(Timeout = 15000)>]
let ``parseConfig lint true enables lint`` () =
    let config = parseConfig """{"lint": true}""" defaults
    test <@ config.Lint = true @>

[<Fact(Timeout = 15000)>]
let ``parseConfig lint false disables lint`` () =
    let config = parseConfig """{"lint": false}""" defaults
    test <@ config.Lint = false @>

[<Fact(Timeout = 15000)>]
let ``parseConfig checkRecords is off unless set true, and refuses anything else`` () =
    test <@ (parseConfig "{}" defaults).CheckRecords = false @>
    test <@ (parseConfig """{"checkRecords": true}""" defaults).CheckRecords = true @>
    test <@ (parseConfig """{"checkRecords": false}""" defaults).CheckRecords = false @>
    test <@ (parseConfig """{"checkRecords": null}""" defaults).CheckRecords = false @>
    raises<ConfigErrorException> <@ parseConfig """{"checkRecords": "yes"}""" defaults @>

[<Fact(Timeout = 15000)>]
let ``FSHW_CHECK_RECORDS overrides the configured checkRecords either way, and nothing else does`` () =
    let env (value: string) : string -> string =
        fun name -> if name = "FSHW_CHECK_RECORDS" then value else null

    test <@ resolveCheckRecords false (env "1") @>
    test <@ resolveCheckRecords false (env "true") @>
    test <@ not (resolveCheckRecords true (env "0")) @>
    test <@ not (resolveCheckRecords true (env "false")) @>
    test <@ resolveCheckRecords true (env null) @>
    test <@ not (resolveCheckRecords false (env "maybe")) @>

[<Fact(Timeout = 15000)>]
let ``parseConfig optionsRecords is off unless set true, refuses anything else, and is not checkRecords`` () =
    test <@ (parseConfig "{}" defaults).OptionsRecords = false @>
    test <@ (parseConfig """{"optionsRecords": true}""" defaults).OptionsRecords = true @>
    test <@ (parseConfig """{"optionsRecords": false}""" defaults).OptionsRecords = false @>
    test <@ (parseConfig """{"optionsRecords": null}""" defaults).OptionsRecords = false @>
    test <@ (parseConfig """{"checkRecords": true}""" defaults).OptionsRecords = false @>
    test <@ (parseConfig """{"optionsRecords": true}""" defaults).CheckRecords = false @>
    raises<ConfigErrorException> <@ parseConfig """{"optionsRecords": 1}""" defaults @>

[<Fact(Timeout = 15000)>]
let ``parseConfig optionsRecordsPortable is off unless shadow, and refuses on until the shadow period has run`` () =
    test <@ (parseConfig "{}" defaults).OptionsPortable = FsHotWatch.OptionsPortable.Mode.Off @>

    test
        <@
            (parseConfig """{"optionsRecordsPortable": "shadow"}""" defaults).OptionsPortable = FsHotWatch.OptionsPortable.Mode.Shadow
        @>

    test
        <@
            (parseConfig """{"optionsRecordsPortable": "off"}""" defaults).OptionsPortable = FsHotWatch.OptionsPortable.Mode.Off
        @>

    test
        <@
            (parseConfig """{"optionsRecordsPortable": null}""" defaults).OptionsPortable = FsHotWatch.OptionsPortable.Mode.Off
        @>

    raises<ConfigErrorException> <@ parseConfig """{"optionsRecordsPortable": "on"}""" defaults @>
    raises<ConfigErrorException> <@ parseConfig """{"optionsRecordsPortable": true}""" defaults @>

[<Fact(Timeout = 15000)>]
let ``parseConfig afterVcsOperation checks unasked unless a repository waits for a client, and refuses anything else``
    ()
    =
    let parsed (json: string) =
        (parseConfig json defaults).AfterVcsOperation

    test <@ parsed "{}" = FsHotWatch.VcsQuiet.AfterVcsOperation.CheckUnasked @>
    test <@ defaults.AfterVcsOperation = FsHotWatch.VcsQuiet.AfterVcsOperation.CheckUnasked @>
    test <@ parsed """{"afterVcsOperation": "checkUnasked"}""" = FsHotWatch.VcsQuiet.AfterVcsOperation.CheckUnasked @>
    test <@ parsed """{"afterVcsOperation": "waitForClient"}""" = FsHotWatch.VcsQuiet.AfterVcsOperation.WaitForClient @>

    // Not a bool, and no other spelling: a typo must fail the load, not pick a behaviour.
    for bad in [ """true"""; """false"""; """null"""; "\"wait\""; "\"WaitForClient\"" ] do
        let error =
            Assert.Throws<ConfigErrorException>(fun () ->
                parseConfig $"""{{"afterVcsOperation": %s{bad}}}""" defaults |> ignore)

        test
            <@
                error.message.Contains "afterVcsOperation"
                && error.message.Contains "\"waitForClient\""
            @>

[<Fact(Timeout = 15000)>]
let ``FSHW_OPTIONS_PORTABLE overrides the configured optionsRecordsPortable, and anything else keeps it`` () =
    let env (value: string) : string -> string =
        fun name -> if name = "FSHW_OPTIONS_PORTABLE" then value else null

    test
        <@
            resolveOptionsPortable FsHotWatch.OptionsPortable.Mode.Off (env "shadow") = FsHotWatch.OptionsPortable.Mode.Shadow
        @>

    test
        <@
            resolveOptionsPortable FsHotWatch.OptionsPortable.Mode.Shadow (env "off") = FsHotWatch.OptionsPortable.Mode.Off
        @>

    test
        <@
            resolveOptionsPortable FsHotWatch.OptionsPortable.Mode.Shadow (env null) = FsHotWatch.OptionsPortable.Mode.Shadow
        @>

    test
        <@ resolveOptionsPortable FsHotWatch.OptionsPortable.Mode.Off (env "on") = FsHotWatch.OptionsPortable.Mode.Off @>

[<Fact(Timeout = 15000)>]
let ``FSHW_OPTIONS_RECORDS overrides the configured optionsRecords either way, and FSHW_CHECK_RECORDS does not`` () =
    let env (variable: string) (value: string) : string -> string =
        fun name -> if name = variable then value else null

    test <@ resolveOptionsRecords false (env "FSHW_OPTIONS_RECORDS" "1") @>
    test <@ resolveOptionsRecords false (env "FSHW_OPTIONS_RECORDS" "true") @>
    test <@ not (resolveOptionsRecords true (env "FSHW_OPTIONS_RECORDS" "0")) @>
    test <@ not (resolveOptionsRecords true (env "FSHW_OPTIONS_RECORDS" "false")) @>
    test <@ not (resolveOptionsRecords false (env "FSHW_CHECK_RECORDS" "1")) @>
    test <@ resolveOptionsRecords true (env "FSHW_OPTIONS_RECORDS" "maybe") @>

/// AUTOMATION-1585: `analyzerRecords` is off, shadow or on, and on when absent.
[<Fact(Timeout = 15000)>]
let ``parseConfig analyzerRecords is on unless set, and refuses anything but off, shadow or on`` () =
    let modeOf json =
        (parseConfig json defaults).AnalyzerRecords

    test <@ modeOf "{}" = FsHotWatch.Analyzers.AnalyzeRecords.On @>
    test <@ modeOf """{"analyzerRecords": null}""" = FsHotWatch.Analyzers.AnalyzeRecords.On @>
    test <@ modeOf """{"analyzerRecords": "off"}""" = FsHotWatch.Analyzers.AnalyzeRecords.Off @>
    test <@ modeOf """{"analyzerRecords": "shadow"}""" = FsHotWatch.Analyzers.AnalyzeRecords.Shadow @>
    test <@ modeOf """{"analyzerRecords": "on"}""" = FsHotWatch.Analyzers.AnalyzeRecords.On @>
    raises<ConfigErrorException> <@ parseConfig """{"analyzerRecords": true}""" defaults @>
    raises<ConfigErrorException> <@ parseConfig """{"analyzerRecords": "yes"}""" defaults @>

[<Fact(Timeout = 15000)>]
let ``FSHW_ANALYZER_RECORDS overrides the configured analyzerRecords with a mode, and nothing else does`` () =
    let env (variable: string) (value: string) : string -> string =
        fun name -> if name = variable then value else null

    let on = FsHotWatch.Analyzers.AnalyzeRecords.On
    let off = FsHotWatch.Analyzers.AnalyzeRecords.Off
    let shadow = FsHotWatch.Analyzers.AnalyzeRecords.Shadow
    test <@ resolveAnalyzerRecords shadow (env "FSHW_ANALYZER_RECORDS" "on") = on @>
    test <@ resolveAnalyzerRecords on (env "FSHW_ANALYZER_RECORDS" "off") = off @>
    test <@ resolveAnalyzerRecords off (env "FSHW_ANALYZER_RECORDS" "shadow") = shadow @>
    test <@ resolveAnalyzerRecords on (env "FSHW_ANALYZER_RECORDS" "maybe") = on @>
    test <@ resolveAnalyzerRecords off (env "FSHW_CHECK_RECORDS" "1") = off @>

[<Fact(Timeout = 15000)>]
let ``format records are on unless FSHW_FORMAT_RECORDS turns them off`` () =
    let env (variable: string) (value: string) : string -> string =
        fun name -> if name = variable then value else null

    test <@ resolveFormatRecords true (fun _ -> null) @>
    test <@ not (resolveFormatRecords true (env "FSHW_FORMAT_RECORDS" "0")) @>
    test <@ not (resolveFormatRecords true (env "FSHW_FORMAT_RECORDS" "false")) @>
    test <@ resolveFormatRecords true (env "FSHW_CHECK_RECORDS" "0") @>

// --- parseConfig: cache ---

[<Fact(Timeout = 15000)>]
let ``parseConfig cache none string returns NoCache`` () =
    let config = parseConfig """{"cache": "none"}""" defaults
    test <@ config.Cache = NoCache @>

[<Fact(Timeout = 15000)>]
let ``parseConfig cache false string returns NoCache`` () =
    let config = parseConfig """{"cache": "false"}""" defaults
    test <@ config.Cache = NoCache @>

[<Fact(Timeout = 15000)>]
let ``parseConfig cache false bool returns NoCache`` () =
    let config = parseConfig """{"cache": false}""" defaults
    test <@ config.Cache = NoCache @>

[<Fact(Timeout = 15000)>]
let ``parseConfig cache true bool enables the in-memory cache`` () =
    // `true` used to mean "the defaults' cache", which is OFF: an explicit yes read as no.
    let config = parseConfig """{"cache": true}""" defaults
    test <@ config.Cache = InMemory defaultInMemoryCache @>

[<Fact(Timeout = 15000)>]
let ``parseConfig cache memory holds the whole working set`` () =
    // "memory" used to mean 500 entries, which a sequential scan of a larger tree
    // turns into ~0 hits. The shorthand now means the setting that works.
    let config = parseConfig """{"cache": "memory"}""" defaults
    test <@ config.Cache = InMemory defaultInMemoryCache @>
    test <@ defaultInMemoryCache.MaxEntries = CacheSize.All @>
    test <@ defaultInMemoryCache.Scope = CacheScope.AllCheckouts @>

[<Fact(Timeout = 15000)>]
let ``parseConfig cache object reads maxEntries as a number`` () =
    let config = parseConfig """{"cache": {"maxEntries": 800}}""" defaults

    test
        <@
            config.Cache = InMemory
                { defaultInMemoryCache with
                    MaxEntries = CacheSize.Entries 800 }
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig cache object reads maxEntries all`` () =
    let config = parseConfig """{"cache": {"maxEntries": "all"}}""" defaults
    test <@ config.Cache = InMemory defaultInMemoryCache @>

[<Theory>]
[<InlineData("""{"cache": {"maxEntries": 0}}""")>]
[<InlineData("""{"cache": {"maxEntries": -5}}""")>]
[<InlineData("""{"cache": {"maxEntries": "lots"}}""")>]
[<InlineData("""{"cache": {"scope": "some-workspaces"}}""")>]
[<InlineData("""{"cache": {"include": "src/"}}""")>]
let ``parseConfig cache object refuses a value it cannot honour`` (json: string) =
    // A cache setting read wrong is a cache silently off or silently unbounded.
    Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)
    |> ignore

[<Fact(Timeout = 15000)>]
let ``parseConfig cache object reads scope and include exclude globs`` () =
    let config =
        parseConfig
            """{"cache": {"scope": "default-workspace", "include": ["src/App/"], "exclude": ["src/App/Legacy/"]}}"""
            defaults

    test
        <@
            config.Cache = InMemory
                { defaultInMemoryCache with
                    Scope = CacheScope.DefaultWorkspaceOnly
                    Include = [ "src/App/" ]
                    Exclude = [ "src/App/Legacy/" ] }
        @>

// --- cache scope: which checkouts cache ---

[<Fact(Timeout = 15000)>]
let ``scope all caches in a secondary workspace and says what it detected`` () =
    let on, message =
        resolveCacheScope CacheScope.AllCheckouts (Ok FsHotWatch.RepositoryIdentity.CheckoutKind.JjSecondaryWorkspace)

    test <@ on @>
    test <@ message.Contains "secondary jj workspace" @>

[<Fact(Timeout = 15000)>]
let ``scope default-workspace turns the cache OFF in a secondary checkout, and says why`` () =
    // A silent "off because you look like a task workspace" is an invisible
    // substitution; the log names the scope and the evidence.
    for kind in
        [ FsHotWatch.RepositoryIdentity.CheckoutKind.JjSecondaryWorkspace
          FsHotWatch.RepositoryIdentity.CheckoutKind.GitWorktree ] do
        let on, scope = resolveCacheScope CacheScope.DefaultWorkspaceOnly (Ok kind)
        test <@ not on @>

        test
            <@
                scope.Contains "default-workspace"
                && scope.Contains(FsHotWatch.RepositoryIdentity.CheckoutKind.describe kind)
            @>

[<Fact(Timeout = 15000)>]
let ``scope default-workspace keeps the cache ON in the default checkout`` () =
    for kind in
        [ FsHotWatch.RepositoryIdentity.CheckoutKind.JjDefaultWorkspace
          FsHotWatch.RepositoryIdentity.CheckoutKind.GitMainCheckout
          FsHotWatch.RepositoryIdentity.CheckoutKind.PlainDirectory ] do
        let on, message = resolveCacheScope CacheScope.DefaultWorkspaceOnly (Ok kind)
        test <@ on @>
        test <@ message.Contains "default-workspace" @>

[<Fact(Timeout = 15000)>]
let ``scope default-workspace turns the cache OFF in a checkout whose layout cannot be read`` () =
    // Not provably the default workspace, so not the one "default-workspace" caches
    // in — and the log carries the reason the layout could not be read.
    let error =
        FsHotWatch.RepositoryIdentity.IdentityError.DanglingPointer("/r/.jj/repo", "../gone")

    let on, message =
        resolveCacheScope CacheScope.DefaultWorkspaceOnly (Result.Error error)

    test <@ not on @>
    test <@ message.Contains "default-workspace" && message.Contains "/r/.jj/repo" @>

    let onAll, _ = resolveCacheScope CacheScope.AllCheckouts (Result.Error error)
    test <@ onAll @>

// --- cache include / exclude: which projects cache ---

[<Fact(Timeout = 15000)>]
let ``cacheAdmits with no globs admits every project`` () =
    let admits = cacheAdmits "/repo" [] []
    test <@ admits "/repo/src/Libs/Lib/Lib.fsproj" @>

[<Fact(Timeout = 15000)>]
let ``cacheAdmits include narrows to matching projects`` () =
    let admits = cacheAdmits "/repo" [ "src/App/" ] []
    test <@ admits "/repo/src/App/App.fsproj" @>
    test <@ not (admits "/repo/src/Libs/Lib/Lib.fsproj") @>

[<Fact(Timeout = 15000)>]
let ``cacheAdmits exclude drops matching projects and wins over include`` () =
    let admits = cacheAdmits "/repo" [ "src/" ] [ "src/Libs/"; "**/Legacy.fsproj" ]
    test <@ admits "/repo/src/App/App.fsproj" @>
    test <@ not (admits "/repo/src/Libs/Lib/Lib.fsproj") @>
    test <@ not (admits "/repo/src/App/Legacy/Legacy.fsproj") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``createCacheComponents builds no cache in a secondary workspace under default-workspace scope`` () =
    withTempDir "cfg-cc-scope" (fun tmpDir ->
        let store =
            Directory.CreateDirectory(Path.Combine(tmpDir, "default", ".jj", "repo"))

        Directory.CreateDirectory(Path.Combine(tmpDir, ".jj")) |> ignore
        File.WriteAllText(Path.Combine(tmpDir, ".jj", "repo"), store.FullName)

        let setup =
            createCacheComponents
                tmpDir
                (InMemory
                    { defaultInMemoryCache with
                        Scope = CacheScope.DefaultWorkspaceOnly })

        match setup with
        | CheckCacheSetup.OffInThisCheckout scope -> test <@ scope.Contains "secondary jj workspace" @>
        | other -> failwith $"expected the cache off in this checkout, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a secondary workspace under default-workspace scope logs one check-cache line, the scope's`` () =
    // The scope decision already says the cache is off and why; a second, generic
    // "OFF ... enables it" line contradicted it with advice that does not apply.
    withTempDir "cfg-cc-scope-line" (fun tmpDir ->
        let store =
            Directory.CreateDirectory(Path.Combine(tmpDir, "default", ".jj", "repo"))

        Directory.CreateDirectory(Path.Combine(tmpDir, ".jj")) |> ignore
        File.WriteAllText(Path.Combine(tmpDir, ".jj", "repo"), store.FullName)

        let lines =
            startupCacheLines
                tmpDir
                (InMemory
                    { defaultInMemoryCache with
                        Scope = CacheScope.DefaultWorkspaceOnly })

        test <@ lines.Length = 1 @>

        test
            <@
                lines.Head.Contains "OFF in this checkout"
                && lines.Head.Contains "default-workspace"
                && lines.Head.Contains "secondary jj workspace"
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``with no cache configured the daemon logs one check-cache line, the generic OFF`` () =
    withTempDir "cfg-cc-off-line" (fun tmpDir ->
        let lines = startupCacheLines tmpDir NoCache

        test <@ lines.Length = 1 @>
        test <@ lines.Head.Contains "OFF — every scan re-asks FCS" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a cache that runs is named by one check-cache line saying its size and its scope`` () =
    withTempDir "cfg-cc-on-line" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, ".jj", "repo")) |> ignore

        let lines =
            startupCacheLines
                tmpDir
                (InMemory
                    { defaultInMemoryCache with
                        Scope = CacheScope.DefaultWorkspaceOnly })

        test <@ lines.Length = 1 @>
        test <@ lines.Head.Contains "in-memory" && lines.Head.Contains "default-workspace" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``createCacheComponents builds a cache in the default workspace under default-workspace scope`` () =
    withTempDir "cfg-cc-scope-default" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, ".jj", "repo")) |> ignore

        match
            createCacheComponents
                tmpDir
                (InMemory
                    { defaultInMemoryCache with
                        Scope = CacheScope.DefaultWorkspaceOnly })
        with
        | CheckCacheSetup.On(_, _, Some scope, _) -> test <@ scope.Contains "jj default workspace" @>
        | other -> failwith $"expected a running cache, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``createCacheComponents passes maxEntries and the project filter to the cache`` () =
    withTempDir "cfg-cc-settings" (fun tmpDir ->
        match
            createCacheComponents
                tmpDir
                (InMemory
                    { defaultInMemoryCache with
                        MaxEntries = CacheSize.Entries 42
                        Exclude = [ "src/Libs/" ] })
        with
        | CheckCacheSetup.On((:? FsHotWatch.InMemoryCheckCache.InMemoryCheckCache as cache), _, _, _) ->
            test <@ cache.Capacity = 42 @>
            let scoped = cache :> FsHotWatch.CheckCache.IScopedCheckCache
            test <@ not (scoped.Admits(Path.Combine(tmpDir, "src", "Libs", "L", "L.fsproj"))) @>
            test <@ scoped.Admits(Path.Combine(tmpDir, "src", "App", "App.fsproj")) @>
        | other -> failwith $"expected an InMemoryCheckCache, got %A{other}")

// --- cache.referencesKey: AUTOMATION-1816's references key, in shadow only ---

[<Fact(Timeout = 15000)>]
let ``the references key is off unless cache.referencesKey says shadow`` () =
    test <@ defaultInMemoryCache.ReferencesKey = ReferencesKey.Off @>

    let parsed json =
        match (parseConfig json defaults).Cache with
        | InMemory settings -> Some settings.ReferencesKey
        | NoCache -> None

    test <@ parsed """{"cache": "memory"}""" = Some ReferencesKey.Off @>
    test <@ parsed """{"cache": {"maxEntries": "all"}}""" = Some ReferencesKey.Off @>
    test <@ parsed """{"cache": {"referencesKey": "off"}}""" = Some ReferencesKey.Off @>
    test <@ parsed """{"cache": {"referencesKey": "shadow"}}""" = Some(ReferencesKey.Shadow NightlyShadow.Off) @>

[<Theory>]
[<InlineData("""{"cache": {"referencesKey": "on"}}""")>]
[<InlineData("""{"cache": {"referencesKey": "serve"}}""")>]
[<InlineData("""{"cache": {"referencesKey": true}}""")>]
let ``cache.referencesKey refuses anything but off and shadow`` (json: string) =
    // Serving from the references key is not built: a value that reads as "serve" must
    // not start a daemon that silently only shadows, or one that silently does nothing.
    Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)
    |> ignore

// --- cache.nightlyShadow: AUTOMATION-1816 step 2b, inside the references key's shadow only ---

[<Fact(Timeout = 15000)>]
let ``the nightly shadow is off unless cache.nightlyShadow names the land host, beside referencesKey shadow`` () =
    let parsed json =
        match (parseConfig json defaults).Cache with
        | InMemory settings -> Some settings.ReferencesKey
        | NoCache -> None

    test <@ parsed """{"cache": {"referencesKey": "shadow"}}""" = Some(ReferencesKey.Shadow NightlyShadow.Off) @>

    test
        <@
            parsed """{"cache": {"referencesKey": "shadow", "nightlyShadow": {"landHost": "land-box"}}}""" = Some(
                ReferencesKey.Shadow(NightlyShadow.OnLandHost "land-box")
            )
        @>

[<Theory>]
// Without the references key in shadow there is nothing to compare: refused, never ignored.
[<InlineData("""{"cache": {"nightlyShadow": {"landHost": "land-box"}}}""")>]
[<InlineData("""{"cache": {"referencesKey": "off", "nightlyShadow": {"landHost": "land-box"}}}""")>]
[<InlineData("""{"cache": {"referencesKey": "shadow", "nightlyShadow": {}}}""")>]
[<InlineData("""{"cache": {"referencesKey": "shadow", "nightlyShadow": {"landHost": ""}}}""")>]
[<InlineData("""{"cache": {"referencesKey": "shadow", "nightlyShadow": {"landHost": 5}}}""")>]
[<InlineData("""{"cache": {"referencesKey": "shadow", "nightlyShadow": true}}""")>]
let ``cache.nightlyShadow refuses anything but a land host beside referencesKey shadow`` (json: string) =
    Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)
    |> ignore

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``createCacheComponents carries the references key to the running cache, and its startup line says shadow`` () =
    withTempDir "cfg-cc-references" (fun tmpDir ->
        let setup =
            createCacheComponents
                tmpDir
                (InMemory
                    { defaultInMemoryCache with
                        ReferencesKey = ReferencesKey.Shadow(NightlyShadow.OnLandHost "land-box") })

        match setup with
        | CheckCacheSetup.On(_, _, _, referencesKey) ->
            test <@ referencesKey = ReferencesKey.Shadow(NightlyShadow.OnLandHost "land-box") @>
        | other -> failwith $"expected a running cache, got %A{other}"

        test <@ (describeCheckCache setup).Contains "references key: shadow" @>
        test <@ (describeCheckCache setup).Contains "nightly shadow on land host land-box" @>

        let off = createCacheComponents tmpDir (InMemory defaultInMemoryCache)
        test <@ not ((describeCheckCache off).Contains "references key") @>)

// --- FSHW_CHECK_CACHE: one daemon's check-result cache, outside the shared config ---

/// A secondary jj workspace at `tmpDir`: `.jj/repo` is a file naming the store.
let private makeSecondaryWorkspace (tmpDir: string) =
    let store =
        Directory.CreateDirectory(Path.Combine(tmpDir, "default", ".jj", "repo"))

    Directory.CreateDirectory(Path.Combine(tmpDir, ".jj")) |> ignore
    File.WriteAllText(Path.Combine(tmpDir, ".jj", "repo"), store.FullName)

let private defaultWorkspaceScope =
    InMemory
        { defaultInMemoryCache with
            Scope = CacheScope.DefaultWorkspaceOnly }

[<Fact(Timeout = 15000)>]
let ``FSHW_CHECK_CACHE parses on and off, case- and whitespace-insensitively`` () =
    for raw in [ "on"; "ON"; " On "; "true"; "1" ] do
        test <@ parseCheckCacheOverride raw = CheckCacheOverride.ForcedOn @>

    for raw in [ "off"; "OFF"; " off "; "false"; "0" ] do
        test <@ parseCheckCacheOverride raw = CheckCacheOverride.ForcedOff @>

    for raw in [ null; ""; "   " ] do
        test <@ parseCheckCacheOverride raw = CheckCacheOverride.Unset @>

    test <@ parseCheckCacheOverride " sometimes " = CheckCacheOverride.Invalid "sometimes" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FSHW_CHECK_CACHE=on runs the cache in a secondary workspace the scope leaves out, and the line names it`` () =
    // The land workspace is a secondary jj workspace of a repository whose shared
    // .fshw.json says "default-workspace"; scope "all" would cost every daemon the cache.
    withTempDir "cfg-cc-env-on" (fun tmpDir ->
        makeSecondaryWorkspace tmpDir

        let setup =
            createCacheComponentsWith CheckCacheOverride.ForcedOn tmpDir defaultWorkspaceScope

        match setup with
        | CheckCacheSetup.On((:? FsHotWatch.InMemoryCheckCache.InMemoryCheckCache), _, Some _, _) ->
            let line = describeCheckCache setup

            test
                <@
                    line.Contains "in-memory"
                    && line.Contains "FSHW_CHECK_CACHE=on"
                    && line.Contains "default-workspace"
                    && line.Contains "secondary jj workspace"
                @>
        | other -> failwith $"expected a running in-memory cache, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FSHW_CHECK_CACHE=on keeps the configured size and project filter`` () =
    withTempDir "cfg-cc-env-on-settings" (fun tmpDir ->
        makeSecondaryWorkspace tmpDir

        match
            createCacheComponentsWith
                CheckCacheOverride.ForcedOn
                tmpDir
                (InMemory
                    { defaultInMemoryCache with
                        Scope = CacheScope.DefaultWorkspaceOnly
                        MaxEntries = CacheSize.Entries 42
                        Exclude = [ "src/Libs/" ] })
        with
        | CheckCacheSetup.On((:? FsHotWatch.InMemoryCheckCache.InMemoryCheckCache as cache), _, _, _) ->
            test <@ cache.Capacity = 42 @>
            let scoped = cache :> FsHotWatch.CheckCache.IScopedCheckCache
            test <@ not (scoped.Admits(Path.Combine(tmpDir, "src", "Libs", "L", "L.fsproj"))) @>
        | other -> failwith $"expected an InMemoryCheckCache, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FSHW_CHECK_CACHE=on with no cache configured runs the default in-memory cache, and says so`` () =
    withTempDir "cfg-cc-env-on-nocache" (fun tmpDir ->
        let setup = createCacheComponentsWith CheckCacheOverride.ForcedOn tmpDir NoCache

        match setup with
        | CheckCacheSetup.On((:? FsHotWatch.InMemoryCheckCache.InMemoryCheckCache), _, Some _, _) ->
            let line = describeCheckCache setup
            test <@ line.Contains "FSHW_CHECK_CACHE=on" && line.Contains "no cache" @>
        | other -> failwith $"expected a running in-memory cache, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``FSHW_CHECK_CACHE=off turns off a cache the scope would run, and the line names it`` () =
    // Scope "all" in a plain directory: the file alone would cache here.
    withTempDir "cfg-cc-env-off" (fun tmpDir ->
        for config in [ InMemory defaultInMemoryCache; NoCache ] do
            let setup = createCacheComponentsWith CheckCacheOverride.ForcedOff tmpDir config

            match setup with
            | CheckCacheSetup.OffInThisCheckout _ ->
                let line = describeCheckCache setup
                test <@ line.Contains "OFF" && line.Contains "FSHW_CHECK_CACHE=off" @>
            | other -> failwith $"expected the cache off, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an unset or unreadable FSHW_CHECK_CACHE leaves the scope's answer exactly as it was`` () =
    withTempDir "cfg-cc-env-unset" (fun tmpDir ->
        makeSecondaryWorkspace tmpDir

        for ov in [ CheckCacheOverride.Unset; CheckCacheOverride.Invalid "maybe" ] do
            let expected =
                describeCheckCache (createCacheComponents tmpDir defaultWorkspaceScope)

            let actual =
                describeCheckCache (createCacheComponentsWith ov tmpDir defaultWorkspaceScope)

            test <@ actual = expected @>
            test <@ not (actual.Contains "FSHW_CHECK_CACHE") @>)

[<Fact(Timeout = 15000)>]
let ``only an unreadable FSHW_CHECK_CACHE is warned about, naming the variable and the value`` () =
    match checkCacheOverrideWarning (CheckCacheOverride.Invalid "maybe") with
    | Some warning -> test <@ warning.Contains "FSHW_CHECK_CACHE=maybe" && warning.Contains "on or off" @>
    | None -> failwith "an unreadable value must be warned about, not silently ignored"

    for ov in
        [ CheckCacheOverride.Unset
          CheckCacheOverride.ForcedOn
          CheckCacheOverride.ForcedOff ] do
        test <@ checkCacheOverrideWarning ov = None @>

// `"cache": "file"` / `"jj"` selected an on-disk FCS check cache that could never
// produce a hit. A warning was not enough — it scrolls past in a 10-minute gate, and the
// dead key sat in a real repo's .fshw.json for weeks. Dead config now FAILS the load.
[<Theory(Timeout = 15000)>]
[<InlineData("file")>]
[<InlineData("jj")>]
let ``parseConfig raises ConfigErrorException on the removed file cache backend`` (value: string) =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig $$"""{"cache": "{{value}}"}""" defaults |> ignore)

    // Without the offending value and both fixes in the message, a hard failure is just
    // a worse warning.
    Assert.Contains("has been REMOVED", ex.Message)
    Assert.Contains(value, ex.Message)
    Assert.Contains("\"cache\": \"memory\"", ex.Message)

[<Theory(Timeout = 15000)>]
[<InlineData("""{"cache": "redis"}""", "redis")>]
[<InlineData("""{"cache": 5}""", "5")>]
let ``parseConfig cache unknown value is a ConfigErrorException naming it and the accepted values``
    (json: string, bad: string)
    =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "cache" @>
    test <@ ex.message.Contains bad @>
    test <@ ex.message.Contains "memory" && ex.message.Contains "none" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig cache missing uses defaults`` () =
    let config = parseConfig """{}""" defaults
    test <@ config.Cache = defaults.Cache @>

// --- parseConfig: analyzers ---

[<Fact(Timeout = 15000)>]
let ``parseConfig analyzers with paths`` () =
    let config = parseConfig """{"analyzers": {"paths": ["path1", "path2"]}}""" defaults

    test
        <@
            config.Analyzers = Some
                {| Paths = [ "path1"; "path2" ]
                   FailOnSeverity = DiagnosticSeverity.Hint
                   BootstrapHints = Map.empty
                   Scopes = Map.empty |}
        @>

[<Fact(Timeout = 15000)>]
let ``analyzers config defaults failOnSeverity to Hint`` () =
    let config = parseConfig """{"analyzers":{"paths":["p1"]}}""" defaults

    test
        <@
            config.Analyzers = Some
                {| Paths = [ "p1" ]
                   FailOnSeverity = DiagnosticSeverity.Hint
                   BootstrapHints = Map.empty
                   Scopes = Map.empty |}
        @>

[<Fact(Timeout = 15000)>]
let ``analyzers config parses explicit failOnSeverity`` () =
    let config =
        parseConfig """{"analyzers":{"paths":["p1"],"failOnSeverity":"warning"}}""" defaults

    test
        <@
            config.Analyzers = Some
                {| Paths = [ "p1" ]
                   FailOnSeverity = DiagnosticSeverity.Warning
                   BootstrapHints = Map.empty
                   Scopes = Map.empty |}
        @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"analyzers":{"paths":["p1"],"failOnSeverity":"bogus"}}""", "bogus")>]
[<InlineData("""{"analyzers":{"paths":["p1"],"failOnSeverity":"Warning"}}""", "Warning")>]
[<InlineData("""{"analyzers":{"paths":["p1"],"failOnSeverity":2}}""", "2")>]
let ``parseConfig analyzers unknown failOnSeverity is a ConfigErrorException naming it and the accepted values``
    (json: string, bad: string)
    =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "analyzers.failOnSeverity" @>
    test <@ ex.message.Contains bad @>

    test <@ [ "error"; "warning"; "info"; "hint" ] |> List.forall ex.message.Contains @>

[<Fact(Timeout = 15000)>]
let ``parseConfig format string variants land deterministically`` () =
    test <@ (parseConfig """{"format":"auto"}""" defaults).Format = Auto @>
    test <@ (parseConfig """{"format":"check"}""" defaults).Format = Check @>
    test <@ (parseConfig """{"format":"off"}""" defaults).Format = Off @>
    test <@ (parseConfig """{"format":"false"}""" defaults).Format = Off @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build entry parses buildTemplate`` () =
    let config =
        parseConfig """{"build": {"command": "dotnet", "args": "build", "buildTemplate": "$cmd $args"}}""" defaults

    match config.Build with
    | Some [ entry ] -> test <@ entry.BuildTemplate = Some "$cmd $args" @>
    | _ -> failwith "expected single build entry with buildTemplate"

[<Fact(Timeout = 15000)>]
let ``parseConfig analyzers with empty paths returns None`` () =
    let config = parseConfig """{"analyzers": {"paths": []}}""" defaults

    test <@ config.Analyzers = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig analyzers without paths returns None`` () =
    let config = parseConfig """{"analyzers": {}}""" defaults
    test <@ config.Analyzers = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig no analyzers returns None`` () =
    let config = parseConfig """{}""" defaults
    test <@ config.Analyzers = None @>

// --- parseConfig: tests ---

[<Fact(Timeout = 15000)>]
let ``parseConfig tests with all fields`` () =
    let json =
        """{
        "tests": {
            "beforeRun": "dotnet build",
            "projects": [{
                "project": "MyTests.fsproj",
                "command": "dotnet",
                "args": "test --project MyTests.fsproj",
                "group": "unit",
                "environment": {"CI": "true", "VERBOSE": "1"},
                "filterTemplate": "--filter {0}",
                "classJoin": "|"
            }]
        }
    }"""

    let config = parseConfig json defaults

    test <@ config.Tests.IsSome @>
    let tests = config.Tests.Value
    test <@ tests.BeforeRun = Some [ "dotnet build" ] @>
    test <@ tests.Projects.Length = 1 @>
    let p = tests.Projects.[0]
    test <@ p.Project = "MyTests.fsproj" @>
    test <@ p.Command = "dotnet" @>
    test <@ p.Args = "test --project MyTests.fsproj" @>
    test <@ p.Group = "unit" @>
    test <@ p.Environment = [ ("CI", "true"); ("VERBOSE", "1") ] @>
    test <@ p.FilterTemplate = Some "--filter {0}" @>
    test <@ p.ClassJoin = "|" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests with minimal project uses defaults`` () =
    let json =
        """{
        "tests": {
            "projects": [{
                "project": "Tests.fsproj"
            }]
        }
    }"""

    let config = parseConfig json defaults
    let tests = config.Tests.Value
    test <@ tests.BeforeRun = None @>
    let p = tests.Projects.[0]
    test <@ p.Project = "Tests.fsproj" @>
    test <@ p.Command = "dotnet" @>
    test <@ p.Args = "test --project Tests.fsproj" @>
    test <@ p.Group = "default" @>
    test <@ p.Environment |> List.isEmpty @>
    test <@ p.FilterTemplate = None @>
    test <@ p.ClassJoin = " " @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests with empty projects returns None`` () =
    let json = """{"tests": {"projects": []}}"""
    let config = parseConfig json defaults
    test <@ config.Tests = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests without projects key returns None`` () =
    let json = """{"tests": {}}"""
    let config = parseConfig json defaults
    test <@ config.Tests = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests with multiple projects`` () =
    let json =
        """{
        "tests": {
            "projects": [
                {"project": "UnitTests.fsproj"},
                {"project": "IntTests.fsproj", "group": "integration"}
            ]
        }
    }"""

    let config = parseConfig json defaults
    let tests = config.Tests.Value
    test <@ tests.Projects.Length = 2 @>
    test <@ tests.Projects.[0].Project = "UnitTests.fsproj" @>
    test <@ tests.Projects.[1].Project = "IntTests.fsproj" @>
    test <@ tests.Projects.[1].Group = "integration" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests project with no project key defaults to unknown`` () =
    let json = """{"tests": {"projects": [{}]}}"""
    let config = parseConfig json defaults
    let p = config.Tests.Value.Projects.[0]
    test <@ p.Project = "unknown" @>

// --- parseConfig: coverage plugin ---

/// A `tests` block with one project that collects coverage and one that does not.
let private coverageTests =
    """ "tests": {"projects": [
          {"project": "Measured.Tests", "command": "dotnet", "args": "test"},
          {"project": "Unmeasured.Tests", "command": "dotnet", "args": "test", "coverage": false}]} """

[<Fact(Timeout = 15000)>]
let ``parseConfig coverage may list several floor sets, each grading its own projects' run reports`` () =
    let json =
        """{"coverage": [
              {"configPath": "floors-a.json", "projects": ["Measured.Tests"]},
              {"configPath": "floors-b.json", "searchDir": "artifacts"}], __T__}"""
            .Replace("__T__", coverageTests)

    let config = parseConfig json defaults

    test <@ config.Coverage |> List.map _.ConfigPath = [ "floors-a.json"; "floors-b.json" ] @>
    test <@ config.Coverage.Head.Projects = Some [ "Measured.Tests" ] @>
    test <@ config.Coverage.[1].Projects = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig coverage projects must name projects that collect coverage`` () =
    // A floor set graded on a report no run writes would be red forever — or, worse, a
    // set somebody "fixed" by dropping it. Refused at load, naming the project.
    for project in [ "Unmeasured.Tests"; "Nowhere.Tests" ] do
        let json =
            """{"coverage": {"configPath": "f.json", "projects": ["__P__"]}, __T__}"""
                .Replace("__P__", project)
                .Replace("__T__", coverageTests)

        let ex =
            Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

        test <@ ex.message.Contains "coverage.projects" && ex.message.Contains project @>

[<Theory(Timeout = 15000)>]
[<InlineData("\"searchDir\": \"coverage\"")>]
[<InlineData("\"reports\": [\"coverage/x.cobertura.xml\"]")>]
let ``parseConfig coverage projects is one report source, never alongside another`` (other: string) =
    let json =
        """{"coverage": {"projects": ["Measured.Tests"], __O__}, __T__}"""
            .Replace("__O__", other)
            .Replace("__T__", coverageTests)

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "projects" @>

[<Theory(Timeout = 15000)>]
[<InlineData("[]")>]
[<InlineData("\"Measured.Tests\"")>]
[<InlineData("[1]")>]
let ``parseConfig coverage projects of any other shape is a ConfigErrorException`` (projects: string) =
    let json =
        """{"coverage": {"projects": __P__}, __T__}""".Replace("__P__", projects).Replace("__T__", coverageTests)

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "coverage.projects" @>


[<Fact(Timeout = 15000)>]
let ``parseConfig coverage section parses configPath and searchDir`` () =
    let json =
        """{"coverage": {"configPath": "coverage-ratchet-Proj.json", "searchDir": "artifacts"}}"""

    let config = parseConfig json defaults
    test <@ config.Coverage.Length = 1 @>
    test <@ config.Coverage.Head.ConfigPath = "coverage-ratchet-Proj.json" @>
    test <@ config.Coverage.Head.SearchDir = "artifacts" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig coverage section defaults configPath and searchDir when absent`` () =
    let json = """{"coverage": {}}"""
    let config = parseConfig json defaults
    test <@ config.Coverage.Length = 1 @>
    test <@ config.Coverage.Head.ConfigPath = "coverage-ratchet.json" @>
    test <@ config.Coverage.Head.SearchDir = "." @>

[<Fact(Timeout = 15000)>]
let ``parseConfig coverage reports names the exact report files`` () =
    let json =
        """{"coverage": {"configPath": "floors.json", "reports": ["coverage/T/coverage.baseline.cobertura.xml"]}}"""

    let config = parseConfig json defaults
    test <@ config.Coverage.Head.Reports = Some [ "coverage/T/coverage.baseline.cobertura.xml" ] @>
    test <@ config.Coverage.Head.ConfigPath = "floors.json" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig coverage without reports searches, as before`` () =
    let config = parseConfig """{"coverage": {"searchDir": "artifacts"}}""" defaults
    test <@ config.Coverage.Head.Reports = None @>

[<Theory(Timeout = 15000)>]
[<InlineData("[]")>]
[<InlineData("\"coverage/x.xml\"")>]
[<InlineData("[1]")>]
[<InlineData("null")>]
let ``parseConfig coverage reports of any other shape is a ConfigErrorException`` (reports: string) =
    let json = """{"coverage": {"reports": __R__}}""".Replace("__R__", reports)

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "coverage.reports" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig coverage refuses both searchDir and reports`` () =
    let json =
        """{"coverage": {"searchDir": "coverage", "reports": ["coverage/x.cobertura.xml"]}}"""

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "searchDir" && ex.message.Contains "reports" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig no coverage section yields no floor set`` () =
    let config = parseConfig "{}" defaults
    test <@ List.isEmpty config.Coverage @>

// --- parseConfig: tests.coverageDir ---
// Coverage XMLs land under <repoRoot>/<tests.coverageDir>/<project>/ (default
// "coverage"); ratcheting is driven by a fileCommands afterTests hook or the coverage
// plugin.

[<Fact(Timeout = 15000)>]
let ``parseConfig tests without coverageDir defaults to coverage`` () =
    let json = """{"tests": {"projects": [{"project": "T"}]}}"""
    let config = parseConfig json defaults
    test <@ config.Tests.Value.CoverageDir = "coverage" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests with explicit coverageDir`` () =
    let json =
        """{"tests": {"coverageDir": "artifacts/cov", "projects": [{"project": "T"}]}}"""

    let config = parseConfig json defaults
    test <@ config.Tests.Value.CoverageDir = "artifacts/cov" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests reportVerificationFormat parses auto/ctrf/off`` () =
    let parseFmt (v: string) =
        let json =
            """{"tests": {"projects": [{"project": "T", "reportVerificationFormat": "__V__"}]}}""".Replace("__V__", v)

        (parseConfig json defaults).Tests.Value.Projects.[0].ReportVerificationFormat

    let absent =
        (parseConfig """{"tests": {"projects": [{"project": "T"}]}}""" defaults)
            .Tests.Value.Projects.[0].ReportVerificationFormat

    test <@ absent = FsHotWatch.TestPrune.PluginTypes.AutoDetect @>
    test <@ parseFmt "auto" = FsHotWatch.TestPrune.PluginTypes.AutoDetect @>
    test <@ parseFmt "ctrf" = FsHotWatch.TestPrune.PluginTypes.Ctrf @>
    test <@ parseFmt "off" = FsHotWatch.TestPrune.PluginTypes.Disabled @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests alwaysClasses reads the class names, and none when absent`` () =
    let parse json =
        (parseConfig json defaults).Tests.Value.Projects.[0].AlwaysClasses

    test <@ List.isEmpty (parse """{"tests": {"projects": [{"project": "T"}]}}""") @>

    let declared =
        parse
            """{"tests": {"projects": [{"project": "T", "alwaysClasses": ["A.Scan", "A.Census+Nested group", "A.Scan"]}]}}"""

    test <@ declared = [ "A.Scan"; "A.Census+Nested group" ] @>

// AUTOMATION-1353: xUnit's long-running monitor holds a pool thread for the whole run, so
// asking for it is the project's choice, and off unless it says so.
[<Fact(Timeout = 15000)>]
let ``parseConfig tests nameHungTests is off when absent, read when a boolean, and refuses anything else`` () =
    let parse json =
        (parseConfig json defaults).Tests.Value.Projects.[0].NameHungTests

    test <@ not (parse """{"tests": {"projects": [{"project": "T"}]}}""") @>
    test <@ parse """{"tests": {"projects": [{"project": "T", "nameHungTests": true}]}}""" @>
    test <@ not (parse """{"tests": {"projects": [{"project": "T", "nameHungTests": false}]}}""") @>

    // Read as "off", a typo would silently drop the name the key exists to get.
    let ex =
        Assert.Throws<ConfigErrorException>(fun () ->
            parseConfig """{"tests": {"projects": [{"project": "T", "nameHungTests": "yes"}]}}""" defaults
            |> ignore)

    test <@ ex.message.Contains "tests.projects[T].nameHungTests" @>

// AUTOMATION-1645, AUTOMATION-1686: one value names who decides what runs and what is recorded.
[<Fact(Timeout = 15000)>]
let ``parseConfig tests runtimeSelection reads each spelling and each old alias, runtime when absent, and refuses anything else``
    ()
    =
    let parse json =
        (parseConfig json defaults).Tests.Value.Projects.[0].RuntimeSelection

    let parseValue (value: string) =
        parse $"""{{"tests": {{"projects": [{{"project": "T", "runtimeSelection": "%s{value}"}}]}}}}"""

    test
        <@
            parse """{"tests": {"projects": [{"project": "T"}]}}""" = FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.RuntimeDecides
        @>

    test <@ parseValue "runtime" = FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.RuntimeDecides @>

    test
        <@
            parseValue "runtime/record-static" = FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.RuntimeDecidesStaticRecorded
        @>

    test
        <@
            parseValue "static/log-runtime" = FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.StaticDecidesRuntimeLogged
        @>
    // The old spellings, kept as aliases for one release.
    test <@ parseValue "decide" = FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.RuntimeDecides @>
    test <@ parseValue "shadow" = FsHotWatch.TestPrune.CoverageArtifacts.SelectionMode.StaticDecidesRuntimeLogged @>

    // Read as "runtime", a typo would silently drop the record it asked for.
    let refused json =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    let typo =
        refused """{"tests": {"projects": [{"project": "T", "runtimeSelection": "runtime/record-statc"}]}}"""

    test <@ typo.message.Contains "tests.projects[T].runtimeSelection" @>
    // The refusal names the accepted spellings, not the aliases.
    test <@ typo.message.Contains "\"runtime/record-static\"" @>
    test <@ typo.message.Contains "\"static/log-runtime\"" @>
    test <@ not (typo.message.Contains "\"shadow\"") @>

    let notAString =
        refused """{"tests": {"projects": [{"project": "T", "runtimeSelection": true}]}}"""

    test <@ notAString.message.Contains "tests.projects[T].runtimeSelection" @>

[<Theory(Timeout = 15000)>]
[<InlineData("shadow")>]
[<InlineData("static/log-runtime")>]
[<InlineData("runtime/record-static")>]
let ``parseConfig refuses a runtimeSelection that reads runtime coverage on a project that collects none for impact``
    (value: string)
    =
    // Nothing is collected, so nothing could be computed, logged or recorded: the
    // declaration would be inert, and an inert declaration is refused rather than ignored.
    let ex =
        Assert.Throws<ConfigErrorException>(fun () ->
            parseConfig
                $"""{{"tests": {{"projects": [{{"project": "T", "coverage": false, "runtimeSelection": "%s{value}"}}]}}}}"""
                defaults
            |> ignore)

    test <@ ex.message.Contains "tests.projects[T].runtimeSelection" @>
    test <@ ex.message.Contains $"\"%s{value}\"" @>
    test <@ ex.message.Contains "collectForImpact" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests starvation reads the declaration, none when absent, and refuses a typo`` () =
    let parse json =
        (parseConfig json defaults).Tests.Value.Projects.[0].Starvation

    test <@ parse """{"tests": {"projects": [{"project": "T"}]}}""" = None @>

    let declared =
        parse
            """{"tests": {"projects": [{"project": "T", "starvation": {"onTimeout": "rerun-alone", "classes": ["A.Slow"]}}]}}"""

    test
        <@
            declared = Some(
                FsHotWatch.TestPrune.Starvation.Declared.ProjectWhenStarved(
                    FsHotWatch.TestPrune.Starvation.Policy.rerunAlone [ "A.Slow" ]
                )
            )
        @>

    // Read as "no declaration", a typo would silently report every starved timeout red.
    let ex =
        Assert.Throws<ConfigErrorException>(fun () ->
            parseConfig
                """{"tests": {"projects": [{"project": "T", "starvation": {"onTimeout": "retry"}}]}}"""
                defaults
            |> ignore)

    test <@ ex.message.Contains "tests.projects[T].starvation" @>

[<Theory(Timeout = 15000)>]
[<InlineData("\"A.Scan\"", "A.Scan")>]
[<InlineData("[\"A.Scan\", 3]", "3")>]
[<InlineData("[\"  \"]", "  ")>]
let ``parseConfig tests alwaysClasses that is not a list of class names is a ConfigErrorException naming it``
    (value: string, bad: string)
    =
    // Read as "no classes", a typo would silently stop running the tests the key exists for.
    let json =
        """{"tests": {"projects": [{"project": "T", "alwaysClasses": __V__}]}}""".Replace("__V__", value)

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "tests.projects[T].alwaysClasses" @>
    test <@ ex.message.Contains bad @>

[<Theory(Timeout = 15000)>]
[<InlineData("\"bogus\"", "bogus")>]
[<InlineData("\"crtf\"", "crtf")>]
[<InlineData("false", "false")>]
let ``parseConfig tests reportVerificationFormat unknown value is a ConfigErrorException naming it and the accepted values``
    (value: string, bad: string)
    =
    // Was a warning and a silent fall-back to AutoDetect — the same typo class that
    // `tests.traces.record` and `tests.extensions` types already reject.
    let json =
        """{"tests": {"projects": [{"project": "T", "reportVerificationFormat": __V__}]}}""".Replace("__V__", value)

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "reportVerificationFormat" @>
    test <@ ex.message.Contains bad @>

    test
        <@
            ex.message.Contains "ctrf"
            && ex.message.Contains "auto"
            && ex.message.Contains "off"
        @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{ "reads": "everywhere" }""", "reads")>]
[<InlineData("""{ "extra": "data/x.json" }""", "extra")>]
[<InlineData("""{ "envFiles": ["../secrets.env"] }""", "inside the repository")>]
[<InlineData("""{ "env": ["A=B"] }""", "env")>]
let ``parseConfig tests evidence block that cannot be honoured is a ConfigErrorException naming the project``
    (evidence: string, named: string)
    =
    // Read by TestPrune at runtime (`TestEvidenceKey.configsOf`), refused HERE at load:
    // a narrowing nobody can honour must not degrade to the default silently.
    let json =
        """{"tests": {"projects": [{"project": "T", "evidence": __E__}]}}""".Replace("__E__", evidence)

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.message.Contains "tests.projects[T].evidence" @>
    test <@ ex.message.Contains named @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests accepts a well-formed evidence block`` () =
    let json =
        """{"tests": {"projects": [{"project": "T", "evidence": { "reads": "closure", "extra": ["data/**"], "envFiles": [".env.test"], "env": ["DATABASE_URL"] }}]}}"""

    test <@ (parseConfig json defaults).Tests.Value.Projects.[0].Project = "T" @>

// --- parseConfig: fileCommands ---

[<Fact(Timeout = 15000)>]
let ``parseConfig fileCommands with entries`` () =
    let json =
        """{
        "fileCommands": [
            {"pattern": "*.fsx", "command": "dotnet", "args": "fsi"},
            {"pattern": "*.sql", "command": "psql", "args": "-f"}
        ]
    }"""

    let config = parseConfig json defaults
    test <@ config.FileCommands.Length = 2 @>
    test <@ config.FileCommands.[0].Pattern = Some "*.fsx" @>
    test <@ config.FileCommands.[0].AfterTests = None @>
    test <@ config.FileCommands.[0].Command = "dotnet" @>
    test <@ config.FileCommands.[0].Args = "fsi" @>
    test <@ config.FileCommands.[1].Pattern = Some "*.sql" @>
    test <@ config.FileCommands.[1].Command = "psql" @>
    test <@ config.FileCommands.[1].Args = "-f" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig fileCommands entry without pattern or afterTests is rejected`` () =
    let json = """{"fileCommands": [{}]}"""

    let ex = Assert.ThrowsAny<exn>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.Message.Contains("pattern") && ex.Message.Contains("afterTests") @>

[<Fact(Timeout = 15000)>]
let ``parseConfig fileCommands afterTests true parses to AnyTest`` () =
    let json =
        """{"fileCommands": [{"name": "cov", "afterTests": true, "command": "echo", "args": "ran"}]}"""

    let config = parseConfig json defaults
    test <@ config.FileCommands.Length = 1 @>
    test <@ config.FileCommands.[0].PluginName = "cov" @>
    test <@ config.FileCommands.[0].Pattern = None @>

    test <@ config.FileCommands.[0].AfterTests = Some FsHotWatch.FileCommand.FileCommandPlugin.AnyTest @>

[<Fact(Timeout = 15000)>]
let ``parseConfig fileCommands afterTests list parses to TestProjects`` () =
    let json =
        """{"fileCommands": [{"name": "cov", "afterTests": ["A", "B"], "command": "echo", "args": "ran"}]}"""

    let config = parseConfig json defaults
    test <@ config.FileCommands.Length = 1 @>

    test
        <@
            config.FileCommands.[0].AfterTests = Some(
                FsHotWatch.FileCommand.FileCommandPlugin.TestProjects(Set.ofList [ "A"; "B" ])
            )
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig fileCommands afterTests without name is rejected`` () =
    let json =
        """{"fileCommands": [{"afterTests": true, "command": "echo", "args": "ran"}]}"""

    let ex = Assert.ThrowsAny<exn>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.Message.Contains("name") @>

[<Fact(Timeout = 15000)>]
let ``parseConfig fileCommands empty array`` () =
    let config = parseConfig """{"fileCommands": []}""" defaults
    test <@ config.FileCommands |> List.isEmpty @>

[<Fact(Timeout = 15000)>]
let ``parseConfig no fileCommands returns empty list`` () =
    let config = parseConfig """{}""" defaults
    test <@ config.FileCommands |> List.isEmpty @>

// --- parseConfig: invalid JSON ---

[<Fact(Timeout = 15000)>]
let ``parseConfig with invalid JSON throws`` () =
    Assert.ThrowsAny<JsonException>(fun () -> parseConfig "not json" defaults |> ignore)
    |> ignore

[<Fact(Timeout = 15000)>]
let ``parseConfig with malformed JSON throws`` () =
    Assert.ThrowsAny<JsonException>(fun () -> parseConfig """{"build":}""" defaults |> ignore)
    |> ignore

// --- parseConfig: combined configuration ---

[<Fact(Timeout = 15000)>]
let ``parseConfig with full configuration`` () =
    let json =
        """{
        "build": {"command": "make", "args": "all"},
        "format": false,
        "lint": false,
        "cache": "memory",
        "analyzers": {"paths": ["/analyzers"]},
        "tests": {
            "beforeRun": "make build",
            "projects": [{"project": "Tests.fsproj"}]
        },
        "fileCommands": [{"pattern": "*.sql", "command": "psql", "args": "-f"}]
    }"""

    let config = parseConfig json defaults

    test
        <@
            config.Build = Some
                [ {| Command = "make"
                     Args = "all"
                     BuildTemplate = None
                     DependsOn = []
                     TimeoutSec = None |} ]
        @>

    test <@ config.Format = Off @>
    test <@ config.Lint = false @>
    test <@ config.Cache = InMemory defaultInMemoryCache @>

    test
        <@
            config.Analyzers = Some
                {| Paths = [ "/analyzers" ]
                   FailOnSeverity = DiagnosticSeverity.Hint
                   BootstrapHints = Map.empty
                   Scopes = Map.empty |}
        @>

    test <@ config.Tests.IsSome @>
    test <@ config.FileCommands.Length = 1 @>

// --- createCacheComponents ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``createCacheComponents NoCache runs no cache`` () =
    withTempDir "cfg-cc" (fun tmpDir ->
        match createCacheComponents tmpDir NoCache with
        | CheckCacheSetup.Off -> ()
        | other -> failwith $"expected no cache, got %A{other}")

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``createCacheComponents InMemory runs a cache with a key provider`` () =
    withTempDir "cfg-cc-mem" (fun tmpDir ->
        match createCacheComponents tmpDir (InMemory defaultInMemoryCache) with
        | CheckCacheSetup.On(_, keyProvider, _, _) -> test <@ keyProvider.IsSome @>
        | other -> failwith $"expected a running cache, got %A{other}")

// --- defaultConfigFor ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig with no config file returns expected defaults`` () =
    withTempDir "cfg-def" (fun tmpDir ->
        let config = loadConfig tmpDir

        test
            <@
                config.Build = Some
                    [ {| Command = "dotnet"
                         Args = "build"
                         BuildTemplate = None
                         DependsOn = []
                         TimeoutSec = None |} ]
            @>

        test <@ config.Format = Auto @>
        test <@ config.Lint = true @>
        test <@ config.Cache = NoCache @>
        test <@ config.Analyzers = None @>
        test <@ config.Tests = None @>
        test <@ config.FileCommands |> List.isEmpty @>)

// --- parseConfig: per-project coverage exclusion ---

[<Fact(Timeout = 15000)>]
let ``parseConfig test project with coverage false`` () =
    let json =
        """{
        "tests": {
            "projects": [{
                "project": "IntTests",
                "coverage": false
            }]
        }
    }"""

    let config = parseConfig json defaults
    let p = config.Tests.Value.Projects.[0]
    test <@ p.Coverage = false @>
    test <@ p.CollectCoverage = false @>

[<Fact(Timeout = 15000)>]
let ``coverage can collect for impact without joining the ratchet`` () =
    let json =
        """{
        "tests": {
            "projects": [{
                "project": "RuntimeOnlyTests",
                "coverage": {
                    "enabled": false,
                    "collectForImpact": true
                }
            }]
        }
    }"""

    let config = parseConfig json defaults
    let p = config.Tests.Value.Projects.[0]
    test <@ p.CollectCoverage = true @>
    test <@ p.Coverage = false @>

[<Fact(Timeout = 15000)>]
let ``parseConfig test project without coverage defaults to true`` () =
    let json =
        """{
        "tests": {
            "projects": [{
                "project": "UnitTests"
            }]
        }
    }"""

    let config = parseConfig json defaults
    let p = config.Tests.Value.Projects.[0]
    test <@ p.Coverage = true @>
    test <@ p.CollectCoverage = true @>
    test <@ p.CoverageArgsTemplate = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig test project with coverage as object captures argsTemplate`` () =
    // An AltCover-style template, i.e. one that doesn't match the MTP default.
    let json =
        """{
        "tests": {
            "projects": [{
                "project": "UnitTests",
                "coverage": {
                    "enabled": true,
                    "argsTemplate": "--altcover --out \"{output}\""
                }
            }]
        }
    }"""

    let config = parseConfig json defaults
    let p = config.Tests.Value.Projects.[0]
    test <@ p.Coverage = true @>
    test <@ p.CoverageArgsTemplate = Some "--altcover --out \"{output}\"" @>

// --- coverageArgsTemplateFor: {repoRoot} expansion ---

[<Fact(Timeout = 15000)>]
let ``coverageArgsTemplateFor expands {repoRoot} to the absolute repo root and keeps {output}`` () =
    // MTP 2.5's coverage child host cannot resolve a RELATIVE --coverage-settings
    // ("Provided settings file doesn't exist or is invalid"), aborting the host with
    // exit 5 and no report. {repoRoot} lets a template name the file absolutely
    // without hard-coding a machine-specific path.
    let root =
        Path.Combine(FsHotWatch.TestRoots.TestRoot.pathOnlyBase, "fshw-repo-root-placeholder")

    let template =
        "--coverage --coverage-settings \"{repoRoot}/.coverage-settings.xml\" --coverage-output \"{output}\""

    let expanded = coverageArgsTemplateFor root (Some template)
    let abs = Path.TrimEndingDirectorySeparator(Path.GetFullPath root)

    test
        <@
            expanded = $"--coverage --coverage-settings \"%s{abs}/.coverage-settings.xml\" --coverage-output \"{{output}}\""
        @>

[<Fact(Timeout = 15000)>]
let ``coverageArgsTemplateFor makes a relative repo root absolute and drops a trailing separator`` () =
    let relative = "some-relative-root" + string Path.DirectorySeparatorChar

    let expanded =
        coverageArgsTemplateFor relative (Some "{repoRoot}|{repoRoot}|{output}")

    let abs = Path.TrimEndingDirectorySeparator(Path.GetFullPath relative)
    test <@ Path.IsPathRooted abs @>
    test <@ not (abs.EndsWith(string Path.DirectorySeparatorChar)) @>
    test <@ expanded = $"%s{abs}|%s{abs}|{{output}}" @>

[<Fact(Timeout = 15000)>]
let ``coverageArgsTemplateFor leaves a template without {repoRoot} unchanged and defaults to the MTP template`` () =
    let root = FsHotWatch.TestRoots.TestRoot.pathOnlyBase
    let custom = "--altcover --out \"{output}\""

    test <@ coverageArgsTemplateFor root (Some custom) = custom @>

    test <@ coverageArgsTemplateFor root None = FsHotWatch.TestPrune.CoverageArtifacts.DefaultCoverageArgsTemplate @>

[<Fact(Timeout = 15000)>]
let ``parseConfig test project with coverage object enabled=false disables coverage`` () =
    let json =
        """{
        "tests": {
            "projects": [{
                "project": "IntTests",
                "coverage": { "enabled": false }
            }]
        }
    }"""

    let config = parseConfig json defaults
    let p = config.Tests.Value.Projects.[0]
    test <@ p.Coverage = false @>
    test <@ p.CoverageArgsTemplate = None @>

// --- parseConfig: build as array ---

[<Fact(Timeout = 15000)>]
let ``parseConfig build array of commands`` () =
    let json =
        """{
        "build": [
            {"command": "dotnet", "args": "build src/App"},
            {"command": "dotnet", "args": "build src/Analyzers -c Release"}
        ]
    }"""

    let config = parseConfig json defaults

    test <@ config.Build.IsSome @>
    let builds = config.Build.Value
    test <@ builds.Length = 2 @>
    test <@ builds.[0].Command = "dotnet" @>
    test <@ builds.[0].Args = "build src/App" @>
    test <@ builds.[1].Command = "dotnet" @>
    test <@ builds.[1].Args = "build src/Analyzers -c Release" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build single object still works`` () =
    let json = """{"build": {"command": "make", "args": "all"}}"""
    let config = parseConfig json defaults

    test <@ config.Build.IsSome @>
    let builds = config.Build.Value
    test <@ builds.Length = 1 @>
    test <@ builds.[0].Command = "make" @>
    test <@ builds.[0].Args = "all" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build false disables build as empty list`` () =
    let config = parseConfig """{"build": false}""" defaults
    test <@ config.Build.IsSome @>
    test <@ config.Build.Value |> List.isEmpty @>

// --- parseConfig: test extensions ---

[<Fact(Timeout = 15000)>]
let ``parseConfig tests with extensions`` () =
    let json =
        """{
        "tests": {
            "extensions": [
                {"type": "falco", "project": "IntTests", "testDir": "tests/IntTests"}
            ],
            "projects": [{"project": "IntTests"}]
        }
    }"""

    let config = parseConfig json defaults
    test <@ config.Tests.IsSome @>
    let tests = config.Tests.Value
    test <@ tests.Extensions.Length = 1 @>

    test
        <@
            tests.Extensions.[0] = FalcoExtension
                { Project = "IntTests"
                  TestDir = "tests/IntTests" }
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig gives sql and sqlhydra distinct typed configurations`` () =
    let json =
        """{
        "tests": {
            "extensions": [
                {"type": "sql"},
                {"type": "sql-hydra", "generatedModulePrefix": "Intelligence.Database.Generated"}
            ],
            "projects": [{"project": "DatabaseTests"}]
        }
    }"""

    let config = parseConfig json defaults

    test
        <@
            config.Tests.Value.Extensions = [ SqlExtension
                                              SqlHydraExtension
                                                  { GeneratedModulePrefix = "Intelligence.Database.Generated" } ]
        @>

[<Theory(Timeout = 15000)>]
[<InlineData("{\"type\":\"sqlhydra\"}")>]
[<InlineData("{\"type\":\"sqlhydra\",\"generatedModulePrefix\":\"  \"}")>]
[<InlineData("{\"type\":\"not-an-extension\"}")>]
[<InlineData("{\"type\":\"named_dispatch\"}")>]
[<InlineData("{\"type\":\"namedDispatch\"}")>]
let ``parseConfig refuses incomplete and unknown test extensions`` (extensionJson: string) =
    let json =
        $"""{{
        "tests": {{
            "extensions": [{extensionJson}],
            "projects": [{{"project": "Tests"}}]
        }}
    }}"""

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.Message.Contains("tests.extensions") @>

[<Fact(Timeout = 15000)>]
let ``parseConfig reads named-dispatch as a settings-free extension`` () =
    let config =
        parseConfig
            """{"tests":{"extensions":[{"type":"named-dispatch"},{"type":"sql"}],"projects":[{"project":"Tests"}]}}"""
            defaults

    test <@ config.Tests.Value.Extensions = [ NamedDispatchExtension; SqlExtension ] @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``test extension factory constructs named-dispatch`` () =
    withTempDir "cfg-named-dispatch-factory" (fun tmpDir ->
        let db = TestPrune.Database.Database.create (Path.Combine(tmpDir, "test-impact.db"))
        let extensions = buildTestExtensions db [ NamedDispatchExtension ]

        test <@ extensions |> List.map _.Name = [ "Named Dispatch" ] @>
        test <@ extensions.Head :? TestPrune.NamedDispatch.NamedDispatchExtension @>)

[<Fact(Timeout = 15000)>]
let ``parseConfig accepts sqlhydra as compatibility alias`` () =
    let config =
        parseConfig
            """{"tests":{"extensions":[{"type":"sqlhydra","generatedModulePrefix":"Intelligence.Database.Generated"}],"projects":[{"project":"DatabaseTests"}]}}"""
            defaults

    test
        <@
            config.Tests.Value.Extensions = [ SqlHydraExtension
                                                  { GeneratedModulePrefix = "Intelligence.Database.Generated" } ]
        @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``test extension factory constructs sql and sqlhydra in declared order`` () =
    withTempDir "cfg-sql-extension-factories" (fun tmpDir ->
        let db = TestPrune.Database.Database.create (Path.Combine(tmpDir, "test-impact.db"))

        let extensions =
            buildTestExtensions
                db
                [ SqlExtension
                  SqlHydraExtension { GeneratedModulePrefix = "Intelligence.Database.Generated" } ]

        test <@ extensions |> List.map _.Name = [ "SQL Coupling (Auto)"; "SqlHydra" ] @>)

[<Fact(Timeout = 15000)>]
let ``parseConfig tests without extensions defaults to empty`` () =
    let json =
        """{
        "tests": {
            "projects": [{"project": "Tests"}]
        }
    }"""

    let config = parseConfig json defaults
    test <@ config.Tests.Value.Extensions |> List.isEmpty @>

// --- parseConfig: tests.selection (the impact walk's policy) ---

[<Fact(Timeout = 15000)>]
let ``parseConfig without tests.selection follows every edge`` () =
    let config = parseConfig """{"tests":{"projects":[{"project":"Tests"}]}}""" defaults
    test <@ config.Tests.Value.Selection = TestPrune.Domain.WalkPolicy.FollowAll @>

[<Fact(Timeout = 15000)>]
let ``parseConfig reads tests.selection.testScopedSources as the walk policy`` () =
    let config =
        parseConfig
            """{"tests":{"selection":{"testScopedSources":["sql","sql-hydra"]},"projects":[{"project":"Tests"}]}}"""
            defaults

    test <@ config.Tests.Value.Selection = TestPrune.Sql.SqlCoupling.reachabilityGated @>

[<Fact(Timeout = 15000)>]
let ``parseConfig reads an empty testScopedSources as following every edge`` () =
    let config =
        parseConfig """{"tests":{"selection":{"testScopedSources":[]},"projects":[{"project":"Tests"}]}}""" defaults

    test <@ config.Tests.Value.Selection = TestPrune.Domain.WalkPolicy.FollowAll @>

[<Fact(Timeout = 15000)>]
let ``parseConfig reads a tests.selection without testScopedSources as following every edge`` () =
    let config =
        parseConfig """{"tests":{"selection":{},"projects":[{"project":"Tests"}]}}""" defaults

    test <@ config.Tests.Value.Selection = TestPrune.Domain.WalkPolicy.FollowAll @>

[<Theory(Timeout = 15000)>]
[<InlineData("{\"testScopedSources\":[\"sqll\"]}", "unknown value 'sqll'")>]
[<InlineData("{\"testScopedSources\":[\"sql\",\"core\"]}", "unknown value 'core'")>]
[<InlineData("{\"testScopedSources\":[\"SQL\"]}", "unknown value 'SQL'")>]
[<InlineData("{\"testScopedSources\":\"sql\"}", "must be an array")>]
[<InlineData("{\"testScopedSources\":[1]}", "must be an array of strings")>]
[<InlineData("{\"testScoped\":[\"sql\"]}", "unknown key 'testScoped'")>]
[<InlineData("[\"sql\"]", "tests.selection must be an object")>]
let ``parseConfig refuses a malformed tests.selection`` (selectionJson: string) (expected: string) =
    let json =
        $"""{{"tests":{{"selection":{selectionJson},"projects":[{{"project":"Tests"}}]}}}}"""

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.Message.Contains "tests.selection" @>
    test <@ ex.Message.Contains expected @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig defaults to NoCache regardless of .jj presence`` () =
    withTempDir "cfg-def-jj" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, ".jj")) |> ignore
        let config = loadConfig tmpDir
        test <@ config.Cache = NoCache @>)

// --- parseConfig: build dependsOn ---

[<Fact(Timeout = 15000)>]
let ``parseConfig build with dependsOn`` () =
    let json =
        """{"build": {"command": "dotnet", "args": "build", "dependsOn": ["npm-deps"]}}"""

    let config = parseConfig json defaults

    test <@ config.Build.IsSome @>
    let builds = config.Build.Value
    test <@ builds.Length = 1 @>
    test <@ builds.[0].DependsOn = [ "npm-deps" ] @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build without dependsOn defaults to empty`` () =
    let json = """{"build": {"command": "dotnet", "args": "build"}}"""
    let config = parseConfig json defaults
    let builds = config.Build.Value
    test <@ builds.[0].DependsOn |> List.isEmpty @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build with multiple dependsOn`` () =
    let json = """{"build": {"dependsOn": ["setup", "codegen"]}}"""

    let config = parseConfig json defaults
    let builds = config.Build.Value
    test <@ builds.[0].DependsOn = [ "setup"; "codegen" ] @>

// --- stripConfig tests ---

[<Fact(Timeout = 15000)>]
let ``stripConfig preserves format mode`` () =
    let config = { defaults with Format = Check }
    let stripped = stripConfig config
    test <@ stripped.Format = Check @>

[<Fact(Timeout = 15000)>]
let ``stripConfig disables lint`` () =
    let stripped = stripConfig defaults
    test <@ stripped.Lint = false @>

[<Fact(Timeout = 15000)>]
let ``stripConfig sets build to empty list`` () =
    let stripped = stripConfig defaults
    test <@ stripped.Build = Some [] @>

[<Fact(Timeout = 15000)>]
let ``stripConfig caller can restore build config`` () =
    let stripped =
        { stripConfig defaults with
            Build = defaults.Build }

    test <@ stripped.Build = defaults.Build @>
    test <@ stripped.Build.Value.Length = 1 @>

[<Fact(Timeout = 15000)>]
let ``stripConfig preserves the run-level hooks (run-once must honor them)`` () =
    // `--run-once` is the transport CI uses, so the run-level gate-lock the hooks bracket
    // must survive the strip untouched.
    let withHooks =
        { defaults with
            BeforeRun = Some "acquire-lock"
            AfterRun = Some "release-lock"
            RunHookTimeoutSec = Some 45 }

    let stripped = stripConfig withHooks
    test <@ stripped.BeforeRun = Some "acquire-lock" @>
    test <@ stripped.AfterRun = Some "release-lock" @>
    test <@ stripped.RunHookTimeoutSec = Some 45 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registerPlugins with build config registers build plugin`` () =
    withTempDir "cfg-build-reg" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        let config =
            { stripConfig defaults with
                Build = defaults.Build }

        registerPlugins daemon tmpDir config
        let statuses = daemon.Host.GetAllStatuses()
        test <@ statuses.ContainsKey("build") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registerPlugins with stripped config does not register build plugin`` () =
    withTempDir "cfg-build-noreg" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        let config = stripConfig defaults
        registerPlugins daemon tmpDir config
        let statuses = daemon.Host.GetAllStatuses()
        test <@ not (statuses.ContainsKey("build")) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registerPlugins stores FileCommand pattern on host`` () =
    withTempDir "cfg-fc-register" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        let config =
            { stripConfig defaults with
                FileCommands =
                    [ {| PluginName = "coverage-ratchet"
                         Pattern = Some "*.ratchet.json"
                         AfterTests = None
                         Command = "echo"
                         Args = "hi"
                         TimeoutSec = None |} ] }

        registerPlugins daemon tmpDir config

        test
            <@
                daemon.Host.GetFileCommandPattern("coverage-ratchet") = Some(
                    FsHotWatch.Watcher.FilePattern.parse "*.ratchet.json"
                )
            @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registerPlugins raises ConfigErrorException when configured analyzers load zero`` () =
    // A non-existent dir is the actual CI bug (bin built in the wrong config). The
    // alternative to raising is registering a do-nothing plugin that lets the gate pass.
    withTempDir "cfg-analyzers-zero" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        let config =
            { stripConfig defaults with
                Analyzers =
                    Some
                        {| Paths = [ "no-such-analyzer-bin-dir" ]
                           FailOnSeverity = DiagnosticSeverity.Hint
                           BootstrapHints = Map.empty
                           Scopes = Map.empty |} }

        let ex =
            Assert.Throws<ConfigErrorException>(fun () -> registerPlugins daemon tmpDir config)

        Assert.Contains("loaded 0 analyzers", ex.Message)
        Assert.Contains("no-such-analyzer-bin-dir", ex.Message)
        test <@ not (daemon.Host.GetAllStatuses().ContainsKey("analyzers")) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registerPlugins with unconfigured analyzers does not raise or register`` () =
    // No analyzers requested ⇒ the guard never fires (no misconfiguration).
    withTempDir "cfg-analyzers-none" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        let config = stripConfig defaults
        test <@ config.Analyzers = None @>

        registerPlugins daemon tmpDir config
        test <@ not (daemon.Host.GetAllStatuses().ContainsKey("analyzers")) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registerPlugins with afterTests-only plugin does not register pattern`` () =
    withTempDir "cfg-fc-aftertests-only" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        let config =
            { stripConfig defaults with
                FileCommands =
                    [ {| PluginName = "post-test-hook"
                         Pattern = None
                         AfterTests = Some FsHotWatch.FileCommand.FileCommandPlugin.AnyTest
                         Command = "echo"
                         Args = "done"
                         TimeoutSec = None |} ] }

        registerPlugins daemon tmpDir config
        test <@ daemon.Host.GetFileCommandPattern("post-test-hook") = None @>)

// --- loadConfig: strict parse errors ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig throws ConfigErrorException on malformed JSON`` () =
    withTempDir "cfg-malformed" (fun tmpDir ->
        File.WriteAllText(Path.Combine(tmpDir, ".fshw.json"), "{not valid json")
        let ex = Assert.Throws<ConfigErrorException>(fun () -> loadConfig tmpDir |> ignore)
        Assert.Contains(".fshw.json", ex.Message))

[<Fact(Timeout = 15000)>]
let ``parseConfig raises ConfigErrorException when fileCommands entry lacks pattern and afterTests`` () =
    let json = """{ "fileCommands": [ { "command": "echo", "args": "hi" } ] }"""

    Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)
    |> ignore

[<Fact(Timeout = 15000)>]
let ``parseConfig raises ConfigErrorException when afterTests entry lacks name`` () =
    let json =
        """{ "fileCommands": [ { "afterTests": true, "command": "echo", "args": "hi" } ] }"""

    Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)
    |> ignore

[<Fact(Timeout = 15000)>]
let ``parseConfig raises ConfigErrorException on fileCommands pattern with embedded wildcard`` () =
    // An embedded `*` diverges between FileSystemWatcher.Filter (glob) and
    // FilePattern.matches (literal). Failing at config-load beats the unhandled
    // ArgumentException it used to throw at registration time.
    let json =
        """{ "fileCommands": [ { "pattern": "schema.*.sql", "command": "echo", "args": "hi" } ] }"""

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    Assert.Contains("schema.*.sql", ex.Message)

// --- countPlugins ---

[<Fact(Timeout = 15000)>]
let ``countPlugins counts build lint analyzers tests and fileCommands`` () =
    let cfg =
        { defaults with
            Lint = true
            Analyzers =
                Some
                    {| Paths = [ "some/path" ]
                       FailOnSeverity = DiagnosticSeverity.Hint
                       BootstrapHints = Map.empty
                       Scopes = Map.empty |}
            Tests =
                Some
                    {| BeforeRun = None
                       Extensions = []
                       Selection = TestPrune.Domain.WalkPolicy.FollowAll
                       Projects = []
                       Excluded = []
                       Solution = None
                       CoverageDir = "coverage"
                       DependsOn = []
                       Traces = None
                       RunOn = TestRunTrigger.OnChange
                       MaxParallelProjects = None
                       RestartFrom = FsHotWatch.TestPrune.RestartBaselines.OwnCheckoutOnly |}
            FileCommands =
                [ {| PluginName = "a"
                     Pattern = Some "*.md"
                     AfterTests = None
                     Command = "echo"
                     Args = ""
                     TimeoutSec = None |}
                  {| PluginName = "b"
                     Pattern = Some "*.fsx"
                     AfterTests = None
                     Command = "echo"
                     Args = ""
                     TimeoutSec = None |} ] }

    // build(1) + lint(1) + analyzers(1) + tests(1) + 2 fileCommands = 6
    test <@ countPlugins cfg = 6 @>

[<Fact(Timeout = 15000)>]
let ``countPlugins returns 0 for stripped config`` () =
    let cfg = stripConfig { defaults with Lint = false }
    test <@ countPlugins cfg = 0 @>

// --- watchConfigFile ---

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``watchRepoConfigFile returns no-op disposable when no config file exists`` () =
    withTempDir "cfg-watch-none" (fun tmpDir ->
        let mutable called = false
        use w = watchRepoConfigFile tmpDir (fun _ -> called <- true)
        System.Threading.Thread.Sleep(50)
        test <@ not called @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``watchRepoConfigFile watches an existing config file`` () =
    withTempDir "cfg-watch-existing" (fun tmpDir ->
        let path = Path.Combine(tmpDir, ".fshw.json")
        File.WriteAllText(path, "{}")
        use signal = new System.Threading.ManualResetEventSlim(false)
        use _watcher = watchRepoConfigFile tmpDir (fun _ -> signal.Set())
        File.WriteAllText(path, """{"lint": false}""")
        test <@ signal.Wait(HangWaitMs) @>)

// --- the config poller ---

/// A 20 ms look interval, so each test waits on the poller for milliseconds.
let private pollEvery = System.TimeSpan.FromMilliseconds 20.0

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the config poller reports a rewrite of .fshw.json`` () =
    withTempDir "cfg-poll-write" (fun tmpDir ->
        let path = Path.Combine(tmpDir, ".fshw.json")
        File.WriteAllText(path, "{}")
        use signal = new System.Threading.ManualResetEventSlim(false)
        let observed = ref ""

        use _poller =
            watchConfigFileEvery pollEvery path (fun reason ->
                observed.Value <- reason
                signal.Set())

        File.WriteAllText(path, """{"lint": false}""")
        test <@ signal.Wait(HangWaitMs) @>
        test <@ observed.Value.Contains("config changed") @>)

[<WallClock("real host: a real timer, process, signal, clock or filesystem event is the subject, so it runs on real time; it asserts outcomes, not durations")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the config poller reports a rewrite, not the empty file the writer truncated first`` () =
    // An in-place save truncates the file, then writes the new content. The
    // truncated file sits on disk for several looks here, as it can for a slow
    // writer, and is not a config the user saved.
    withTempDir "cfg-poll-truncate" (fun tmpDir ->
        let path = Path.Combine(tmpDir, ".fshw.json")
        File.WriteAllText(path, "{}")
        use signal = new System.Threading.ManualResetEventSlim(false)
        let reasons = System.Collections.Concurrent.ConcurrentQueue<string>()

        use _poller =
            watchConfigFileEvery pollEvery path (fun reason ->
                reasons.Enqueue reason
                signal.Set())

        do
            use stream = new FileStream(path, FileMode.Create, FileAccess.Write)
            stream.Flush(true)
            // FSHW-WAIT-001 ok: holds the truncated file for several looks; no report is due
            System.Threading.Thread.Sleep(int (pollEvery.TotalMilliseconds * 5.0))
            let content = System.Text.Encoding.UTF8.GetBytes("""{"lint": false}""")
            stream.Write(content, 0, content.Length)

        test <@ signal.Wait(HangWaitMs) @>
        let first = Seq.head reasons
        test <@ first.Contains("config changed") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the config poller reports a config saved by rename into place`` () =
    withTempDir "cfg-poll-rename" (fun tmpDir ->
        let path = Path.Combine(tmpDir, ".fshw.json")
        File.WriteAllText(path, "{}")
        use signal = new System.Threading.ManualResetEventSlim(false)
        let observed = ref ""

        use _poller =
            watchConfigFileEvery pollEvery path (fun reason ->
                observed.Value <- reason
                signal.Set())

        let staged = Path.Combine(tmpDir, ".fshw.json.tmp")
        File.WriteAllText(staged, "{not valid json")
        File.Move(staged, path, true)
        test <@ signal.Wait(HangWaitMs) @>
        test <@ observed.Value.Contains("invalid") @>)

[<WallClock("negative window: asserts that something does NOT happen while it waits; load only delays events, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the config poller stays silent for an untouched or deleted .fshw.json`` () =
    // A deletion is not a config change: only a write, creation or rename into
    // place is.
    withTempDir "cfg-poll-quiet" (fun tmpDir ->
        let path = Path.Combine(tmpDir, ".fshw.json")
        File.WriteAllText(path, "{}")
        let mutable calls = 0
        use _poller = watchConfigFileEvery pollEvery path (fun _ -> calls <- calls + 1)
        System.Threading.Thread.Sleep 200
        File.Delete path
        System.Threading.Thread.Sleep 200
        test <@ calls = 0 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a look that read the config before its deletion cannot report it after a later look saw it gone`` () =
    // The poller's looks are Timer callbacks, and a look that outlasts the interval runs
    // beside the next one. Here the earlier look has read the file as it was before the
    // deletion and is held there; the later look reads it gone. Committed in that order,
    // the earlier look's stale stamp differs from the newer "gone" one and reads as a
    // config change, which is how a deletion under load reported one.
    let saved =
        Some(System.DateTime(2026, 10, 16, 0, 0, 0, System.DateTimeKind.Utc), 2L)

    let lastStamp = ref saved
    let stampGate = obj ()
    use earlierRead = new System.Threading.ManualResetEventSlim(false)
    use releaseEarlier = new System.Threading.ManualResetEventSlim(false)

    let readBeforeDeletion () =
        earlierRead.Set()
        Assert.True(releaseEarlier.Wait(HangWait), "the fixture must release the earlier look")
        saved

    let look readStamp =
        System.Threading.Tasks.Task.Factory.StartNew(
            (fun () -> configLook readStamp stampGate lastStamp),
            System.Threading.Tasks.TaskCreationOptions.LongRunning
        )

    let earlier = look readBeforeDeletion
    Assert.True(earlierRead.Wait(HangWait), "the earlier look never read the stamp")
    let later = look (fun () -> None)

    // The later look's chance to commit first. A look that waits for the earlier one
    // finishes after it instead.
    later.Wait(System.TimeSpan.FromMilliseconds 500.0) |> ignore
    releaseEarlier.Set()

    test <@ earlier.Wait(HangWait) && later.Wait(HangWait) @>

    test <@ not earlier.Result && not later.Result @>
    test <@ lastStamp.Value = None @>

// --- debounceShouldFire / configChangeReason / onConfigFsEvent ---
// Injected clocks so BOTH arms of every watcher branch are covered deterministically.
// The poller reaches the suppressed-debounce arm only when it looks more often than
// the window.

[<Fact(Timeout = 15000)>]
let ``debounceShouldFire fires on first event and suppresses within the window`` () =
    let gate = obj ()
    let lastFire = ref System.DateTime.MinValue
    let window = System.TimeSpan.FromMilliseconds(200.0)
    let t0 = System.DateTime(2026, 6, 12, 12, 0, 0, System.DateTimeKind.Utc)

    let first = debounceShouldFire gate lastFire window t0
    // 100ms later: inside the window — suppressed.
    let withinWindow =
        debounceShouldFire gate lastFire window (t0.AddMilliseconds(100.0))
    // 300ms after the accepted fire: outside the window — fires again.
    let afterWindow =
        debounceShouldFire gate lastFire window (t0.AddMilliseconds(300.0))

    test <@ first && not withinWindow && afterWindow @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``configChangeReason distinguishes valid from invalid config`` () =
    withTempDir "cfg-reason" (fun tmpDir ->
        let configPath = Path.Combine(tmpDir, ".fshw.json")

        File.WriteAllText(configPath, """{"lint": false}""")
        test <@ (configChangeReason configPath defaults).Contains("config changed") @>

        File.WriteAllText(configPath, "{not valid json")
        test <@ (configChangeReason configPath defaults).Contains("config invalid") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``onConfigFsEvent dispatches once per debounce window`` () =
    withTempDir "cfg-fsevent" (fun tmpDir ->
        let configPath = Path.Combine(tmpDir, ".fshw.json")
        File.WriteAllText(configPath, "{}")

        let gate = obj ()
        let lastFire = ref System.DateTime.MinValue
        let window = System.TimeSpan.FromMilliseconds(200.0)
        let t0 = System.DateTime(2026, 6, 12, 12, 0, 0, System.DateTimeKind.Utc)
        let calls = ResizeArray<string>()

        let fire now =
            onConfigFsEvent gate lastFire window configPath defaults ignore (fun r -> calls.Add(r)) now

        fire t0 // fires
        fire (t0.AddMilliseconds(50.0)) // double-fire within window: suppressed
        fire (t0.AddMilliseconds(500.0)) // next save: fires

        test <@ calls.Count = 2 @>
        test <@ calls |> Seq.forall (fun r -> r.Contains("config changed")) @>)

[<Fact(Timeout = 15000)>]
let ``invokeOnChangeWith routes onChange exception to logError sink (F3)`` () =
    // The watcher used to do `try onChange reason with _ -> ()`, so an exception from the
    // daemon-stop callback vanished: editing .fshw.json had no effect and no log line.
    // The dispatch is extracted so the sink can be injected, avoiding a stderr-capture
    // race under parallel run.
    let captured = ResizeArray<string>()

    let sink (msg: string) =
        lock captured (fun () -> captured.Add(msg))

    invokeOnChangeWith sink (fun _reason -> failwith "boom from onChange") "edit-1"

    test <@ captured.Count = 1 @>
    test <@ captured.[0].Contains("onChange callback failed") @>
    test <@ captured.[0].Contains("boom from onChange") @>

[<Fact(Timeout = 15000)>]
let ``invokeOnChangeWith does not invoke logError on success (F3)`` () =
    let captured = ResizeArray<string>()

    let sink (msg: string) =
        lock captured (fun () -> captured.Add(msg))

    let mutable called = ""

    invokeOnChangeWith sink (fun reason -> called <- reason) "edit-ok"

    test <@ called = "edit-ok" @>
    test <@ captured.Count = 0 @>

// --- parseConfig: timeoutSec ---

[<Fact(Timeout = 15000)>]
let ``parseConfig top-level timeoutSec lands on config`` () =
    let config = parseConfig """{"timeoutSec": 42}""" defaults
    test <@ config.TimeoutSec = Some 42 @>

[<Fact(Timeout = 15000)>]
let ``parseConfig top-level timeoutSec absent is None`` () =
    let config = parseConfig "{}" defaults
    test <@ config.TimeoutSec = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig build entry timeoutSec lands on build entry`` () =
    let config =
        parseConfig """{"build": {"command": "dotnet", "args": "build", "timeoutSec": 300}}""" defaults

    match config.Build with
    | Some [ b ] -> test <@ b.TimeoutSec = Some 300 @>
    | other -> failwithf "expected one build entry, got %A" other

[<Fact(Timeout = 15000)>]
let ``parseConfig test project timeoutSec lands on project`` () =
    let json =
        """{"tests": {"projects": [{"project": "Tests.fsproj", "timeoutSec": 600}]}}"""

    let config = parseConfig json defaults

    match config.Tests with
    | Some t ->
        match t.Projects with
        | [ p ] -> test <@ p.TimeoutSec = Some 600 @>
        | _ -> failwith "expected one project"
    | None -> failwith "expected tests"

[<Fact(Timeout = 15000)>]
let ``parseConfig fileCommand timeoutSec lands on entry`` () =
    let json =
        """{"fileCommands": [{"pattern": "*.md", "command": "echo", "args": "hi", "timeoutSec": 60}]}"""

    let config = parseConfig json defaults

    match config.FileCommands with
    | [ fc ] -> test <@ fc.TimeoutSec = Some 60 @>
    | _ -> failwith "expected one file command"

// ---------------------------------------------------------------------------
// FcsSuppressedCodes — the daemon-level default must stay EMPTY. It used to default to
// `[1182]` to silence one downstream project's noisy generated code, which put a
// project-level policy in the daemon. Projects that need it declare `<NoWarn>` or
// `#nowarn` themselves.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 5000)>]
let ``FcsSuppressedCodes default resolves to empty Set when not configured`` () =
    let resolved =
        Daemon.resolveFcsSuppressedCodes oneShotDaemonOptions.FcsSuppressedCodes

    test <@ resolved = Set.empty @>

[<Fact(Timeout = 5000)>]
let ``FcsSuppressedCodes None resolves to empty Set`` () =
    let resolved = Daemon.resolveFcsSuppressedCodes None
    test <@ resolved = Set.empty @>

[<Fact(Timeout = 5000)>]
let ``FcsSuppressedCodes Some resolves to that Set`` () =
    let resolved = Daemon.resolveFcsSuppressedCodes (Some [ 42; 99 ])
    test <@ resolved = Set.ofList [ 42; 99 ] @>

// ---------------------------------------------------------------------------
// shellInvocation — hooks used to run through `splitCommand` → `runProcess`, which
// tokenizes without invoking a shell, so `&&`, `|` and `$VAR` were silently ignored.
// Dispatch is now `/bin/sh -c` (unix) or `cmd /C` (windows).
// ---------------------------------------------------------------------------

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``shellInvocation wraps with /bin/sh -c`` () =
    let (cmd, args) =
        FsHotWatch.Cli.DaemonConfig.shellInvocation "echo hi && echo there"

    test <@ cmd = "/bin/sh" @>
    test <@ args.StartsWith("-c ") @>
    test <@ args.Contains("echo hi && echo there") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``shellInvocation escapes double quotes in the passed command`` () =
    // Inside the -c string, embedded double quotes must be backslash-escaped
    // so the outer `"..."` quoting the whole command stays balanced.
    let (_, args) = FsHotWatch.Cli.DaemonConfig.shellInvocation "echo \"hello world\""

    test <@ args.Contains("\\\"hello world\\\"") @>

// ---------------------------------------------------------------------------
// makeShellHookWithResult — `beforeRun` runs INSIDE the `RunExclusive "tests"` slot, so a
// hook that hangs holds that slot forever: TestPrune stays `Running`, every later `check`
// burns its full deadline, and only a daemon restart recovers. It used to run through
// `runProcess` with `InfiniteTimeSpan`. Two distinct ways to hang, one test each.
// ---------------------------------------------------------------------------

[<Fact(Timeout = 20000)>]
let ``a beforeRun hook that hangs TIMES OUT instead of wedging the tests slot`` () =
    // To see this go red, pass `None` for the timeout (the old InfiniteTimeSpan
    // behaviour): it then blocks for 60s, past the xUnit budget. The outcome is the proof,
    // not a clock: a hook left to finish `sleep 60` succeeds, and says nothing of a timeout.
    let hook =
        FsHotWatch.Cli.DaemonConfig.makeShellHookWithResult "beforeRun" None (Some 1) "." (fun () -> false) "sleep 60"

    let (success, output) = hook ()

    test <@ not success @>
    test <@ output.Contains("timed out") @>

[<Fact(Timeout = 20000)>]
let ``a beforeRun hook whose grandchild holds the stdout pipe still returns`` () =
    // The shape a timeout alone would not have caught quickly: the hook exits
    // immediately and successfully, but a grandchild it spawned (an MSBuild node, a
    // Playwright driver — here a backgrounded `sleep`) inherited the stdout pipe and
    // holds it open. The old success-path `Task.WaitAll` waited on an EOF that never
    // came, so a hook that had already SUCCEEDED never returned.
    //
    // The grandchild outlives the hook's own 60 s timeout, so a hook that waits for its EOF
    // can only end by timing out, which is `not success`. The outcome is the proof, not a
    // clock; the xUnit cap reports the wait before that timeout would.
    let hook =
        FsHotWatch.Cli.DaemonConfig.makeShellHookWithResult
            "beforeRun"
            None
            (Some 60)
            "."
            (fun () -> false)
            "( sleep 90 & ) ; echo ready"

    let (success, output) = hook ()

    test <@ success @>
    test <@ output.Contains("ready") @>

// --- resolveExistingPathsWithRetry ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resolveExistingPathsWithRetry returns all paths when all exist on first attempt`` () =
    let mutable sleepCount = 0
    let dirExists _ = true
    let sleep _ = sleepCount <- sleepCount + 1

    let result = resolveExistingPathsWithRetry dirExists sleep [ "/a"; "/b"; "/c" ]

    test <@ result = [ "/a"; "/b"; "/c" ] @>
    test <@ sleepCount = 0 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resolveExistingPathsWithRetry retries when paths transiently missing`` () =
    // Simulate a workspace race: 1st batch reports false, 2nd reports true.
    let mutable callsBeforeSucceed = 3 // 3 paths × 1 batch = 3 calls before flipping
    let mutable sleepCount = 0

    let dirExists _ =
        if callsBeforeSucceed > 0 then
            callsBeforeSucceed <- callsBeforeSucceed - 1
            false
        else
            true

    let sleep _ = sleepCount <- sleepCount + 1

    let result = resolveExistingPathsWithRetry dirExists sleep [ "/a"; "/b"; "/c" ]

    test <@ result.Length = 3 @>
    test <@ sleepCount >= 1 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resolveExistingPathsWithRetry gives up after 3 attempts when paths still missing`` () =
    let mutable sleepCount = 0
    let dirExists _ = false
    let sleep _ = sleepCount <- sleepCount + 1

    let result = resolveExistingPathsWithRetry dirExists sleep [ "/a"; "/b" ]

    test <@ List.isEmpty result @>
    test <@ sleepCount = 3 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resolveExistingPathsWithRetry returns subset when some paths permanently missing`` () =
    let mutable sleepCount = 0
    let dirExists path = path = "/exists"
    let sleep _ = sleepCount <- sleepCount + 1

    let result =
        resolveExistingPathsWithRetry dirExists sleep [ "/exists"; "/missing"; "/also-missing" ]

    test <@ result = [ "/exists" ] @>
    test <@ sleepCount = 3 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``resolveExistingPathsWithRetry handles empty input without sleeping`` () =
    let mutable sleepCount = 0
    let dirExists _ = false
    let sleep _ = sleepCount <- sleepCount + 1

    let result = resolveExistingPathsWithRetry dirExists sleep []
    test <@ List.isEmpty result @>
    test <@ sleepCount = 0 @>

// --- analyzerPathFailures: per-path fail-loud guard for silent-skip paths ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``analyzerPathFailures fires per-path: one path loads, one loads zero`` () =
    // The shape the old aggregate (total == 0) guard MISSED: some paths load, one
    // silently loads 0.
    let result =
        analyzerPathFailures
            [ "/repo/good/bin", 3 // loads fine
              "/repo/empty/bin", 0 // exists but no analyzer DLLs
              "/repo/missing/bin", 0 ] // path doesn't exist

    test <@ result.IsSome @>
    test <@ result.Value.Contains("/repo/empty/bin") @>
    test <@ result.Value.Contains("/repo/missing/bin") @>
    test <@ not (result.Value.Contains("/repo/good/bin")) @>
    test <@ result.Value.Contains(".fshw.json analyzers.paths") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``analyzerPathFailures fires when every configured path loads zero`` () =
    let single = analyzerPathFailures [ "/repo/a/bin", 0 ]
    test <@ single.IsSome @>
    test <@ single.Value.Contains("/repo/a/bin") @>

    let multiple =
        analyzerPathFailures [ "/repo/a/bin", 0; "/repo/b/bin", 0; "/repo/c/bin", 0 ]

    test <@ multiple.IsSome @>
    test <@ multiple.Value.Contains("/repo/a/bin") @>
    test <@ multiple.Value.Contains("/repo/b/bin") @>
    test <@ multiple.Value.Contains("/repo/c/bin") @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``analyzerPathFailures silent when every configured path loads at least one`` () =
    test <@ (analyzerPathFailures [ "/repo/a/bin", 1 ]).IsNone @>
    test <@ (analyzerPathFailures [ "/repo/a/bin", 2; "/repo/b/bin", 1 ]).IsNone @>
    test <@ (analyzerPathFailures [ "/repo/a/bin", 5; "/repo/b/bin", 7 ]).IsNone @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``analyzerPathFailures silent when analyzers unconfigured`` () =
    test <@ (analyzerPathFailures []).IsNone @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``analyzerLoadFailure counts a configured path the plugin never loaded as zero`` () =
    let load =
        FsHotWatch.Analyzers.AnalyzersPlugin.AnalyzerSetLoad.Loaded [ "/repo/a/bin", 2 ]

    let failure =
        analyzerLoadFailure (fun _ -> None) [ "/repo/a/bin"; "/repo/dropped/bin" ] load

    test <@ failure.IsSome @>
    test <@ failure.Value.Contains "/repo/dropped/bin" @>
    test <@ not (failure.Value.Contains "/repo/a/bin") @>
    test <@ (analyzerLoadFailure (fun _ -> None) [ "/repo/a/bin" ] load).IsNone @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``analyzerLoadFailure lets a set refused for its FCS band start, to be red on every run`` () =
    // Every path loads 0 when the set is refused; that is the refusal, not a missing build.
    let mismatch: FsHotWatch.Analyzers.AnalyzerLoad.FcsMismatch =
        { Assembly = "/repo/a/bin/A.Analyzer.dll"
          Built = System.Version(43, 12, 400, 0)
          Host = System.Version(43, 13, 101, 0) }

    let load =
        FsHotWatch.Analyzers.AnalyzersPlugin.AnalyzerSetLoad.RefusedFcsMismatch(mismatch, [])

    test <@ (analyzerLoadFailure (fun _ -> None) [ "/repo/a/bin" ] load).IsNone @>

// --- loadConfig: the test scope must cover the solution ---
//
// THE END-TO-END REGRESSION TEST, at the boundary that matters: a dummy test
// project staged into the solution and left out of `.fshw.json` must make the
// config load FAIL. `loadConfig` is what every fshw verb calls, in the CLI
// process, on every invocation — so a run cannot reach a suite, let alone a
// verdict, over a scope that does not cover the solution.

/// Stage a repo whose solution holds one gated suite and one that is not gated.
let private stageSolutionRepo (root: string) (configJson: string) =
    let testProject =
        """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner></PropertyGroup>
</Project>"""

    File.WriteAllText(
        Path.Combine(root, "Repo.slnx"),
        "<Solution>\n\
         \  <Project Path=\"tests/App.Tests/App.Tests.fsproj\" />\n\
         \  <Project Path=\"tests/App.Dummy.Tests/App.Dummy.Tests.fsproj\" />\n\
         </Solution>\n"
    )

    for name in [ "App.Tests"; "App.Dummy.Tests" ] do
        let dir = Path.Combine(root, "tests", name)
        Directory.CreateDirectory dir |> ignore
        File.WriteAllText(Path.Combine(dir, $"%s{name}.fsproj"), testProject)

    File.WriteAllText(Path.Combine(root, ".fshw.json"), configJson)

let private gatingOnlyAppTests =
    """{ "tests": { "projects": [ { "project": "App.Tests",
                                   "args": "run --project tests/App.Tests --no-build --" } ] } }"""

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig REFUSES a config whose test scope omits a solution test project`` () =
    withTempDir "cfg-scope-undeclared" (fun tmpDir ->
        stageSolutionRepo tmpDir gatingOnlyAppTests

        let ex = Assert.Throws<ConfigErrorException>(fun () -> loadConfig tmpDir |> ignore)

        // Names the project, the solution, and both ways out — a refusal nobody
        // can act on is its own kind of silence.
        Assert.Contains("tests/App.Dummy.Tests", ex.Message)
        Assert.Contains("Repo.slnx", ex.Message)
        Assert.Contains("tests.excluded", ex.Message))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig ACCEPTS the same repo once the omission is declared with a reason`` () =
    // The other direction of the mutation. Without this, "fail closed" could be
    // satisfied by a check that never passes, and the escape hatch the design
    // blesses would not exist.
    withTempDir "cfg-scope-declared" (fun tmpDir ->
        let json =
            """{ "tests": { "projects": [ { "project": "App.Tests",
                                            "args": "run --project tests/App.Tests --no-build --" } ],
                            "excluded": [ { "project": "tests/App.Dummy.Tests",
                                            "reason": "slow end-to-end suite; run by `mise run test-integration`" } ] } }"""

        stageSolutionRepo tmpDir json

        let config = loadConfig tmpDir

        test <@ config.Tests.Value.Excluded |> List.map (fun e -> e.Project) = [ "tests/App.Dummy.Tests" ] @>
        test <@ config.Tests.Value.Excluded.Head.Reason.Contains "test-integration" @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig REFUSES an exclusion with no reason — a declaration must declare something`` () =
    withTempDir "cfg-scope-noreason" (fun tmpDir ->
        let json =
            """{ "tests": { "projects": [ { "project": "App.Tests",
                                            "args": "run --project tests/App.Tests --no-build --" } ],
                            "excluded": [ { "project": "tests/App.Dummy.Tests", "reason": "  " } ] } }"""

        stageSolutionRepo tmpDir json

        let ex = Assert.Throws<ConfigErrorException>(fun () -> loadConfig tmpDir |> ignore)
        Assert.Contains("reason", ex.Message))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig leaves a repo that configures no tests alone`` () =
    // A repo that gates no suites makes no full-suite claim to be incomplete —
    // its scope is `NoTestsRun`/`ScopeUnknown` and `confirm` already refuses to
    // build a merge verdict from either. Failing a lint-only repo over test
    // projects it never asked fshw to run would be noise, not safety.
    withTempDir "cfg-scope-notests" (fun tmpDir ->
        stageSolutionRepo tmpDir """{ "format": true }"""

        let config = loadConfig tmpDir
        test <@ config.Tests = None @>)

// --- loadConfig: a verdictInputs declaration is never half-understood ---

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig REFUSES a verdictInputs declaration it cannot honour as written`` () =
    // The defect this closes is a declaration with no consumer: a consuming repo
    // listed the files that decide its checks, the tool read none of them, and
    // nothing said so. Replacing that with a declaration honoured only when
    // well-formed — and skipped in silence otherwise — would be the same bug in a
    // new place, so a declaration this build cannot act on stops the daemon.
    withTempDir "cfg-verdict-inputs-bad" (fun tmpDir ->
        File.WriteAllText(
            Path.Combine(tmpDir, ".fshw.json"),
            """{"verdictInputs": {"hashed": [{"path": "coverage-counts.json"}]}}"""
        )

        let ex = Assert.Throws<ConfigErrorException>(fun () -> loadConfig tmpDir |> ignore)
        Assert.Contains("verdictInputs", ex.Message)
        Assert.Contains("why", ex.Message))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig ACCEPTS a well-formed verdictInputs declaration — the control for the refusal above`` () =
    // Without this, the test above would also pass against a build that rejected
    // every config containing the key at all.
    withTempDir "cfg-verdict-inputs-ok" (fun tmpDir ->
        File.WriteAllText(Path.Combine(tmpDir, "coverage-counts.json"), "{}")

        File.WriteAllText(
            Path.Combine(tmpDir, ".fshw.json"),
            """{"verdictInputs": {"hashed": [
                 {"path": "coverage-counts.json", "why": "lower a floor and the prior green must stop applying"}]}}"""
        )

        loadConfig tmpDir |> ignore)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``loadConfig tolerates a declared input that is not on disk yet — but the tree hash still records it`` () =
    // An analyzer assembly a repo declares does not exist until the first build, and
    // refusing to start would wedge the very command that creates it. So this is a
    // warning, not a refusal — and the guarantee is carried structurally instead: the
    // declaration is hashed as ABSENT, so no verdict can apply as though the file had
    // been read.
    withTempDir "cfg-verdict-inputs-absent" (fun tmpDir ->
        File.WriteAllText(
            Path.Combine(tmpDir, ".fshw.json"),
            """{"verdictInputs": {"hashed": [
                 {"path": "analyzers/bin/Rules.dll", "why": "the assembly the analyze plugin loads"}]}}"""
        )

        loadConfig tmpDir |> ignore

        let tree = FsHotWatch.TreeHash.compute tmpDir []
        test <@ tree.AbsentDeclarationCount = 1 @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registered test owner honors the actual declared project identity`` () =
    // The exclusion names a DIRECTORY; the symbol index keys tests by the project FILE's
    // name. Registration must hand the plugin the discovered file name, or the declared
    // project keeps owing debt it was declared out of.
    withTempDir "cfg-test-scope" (fun tmpDir ->
        let relative = "tests/Alias/RealRulesTests.fsproj"
        let project = Path.Combine(tmpDir, relative)
        Directory.CreateDirectory(Path.GetDirectoryName project) |> ignore
        File.WriteAllText(project, "<Project />")
        File.WriteAllText(Path.Combine(tmpDir, "Repo.slnx"), $"<Solution><Project Path=\"{relative}\" /></Solution>")

        let config =
            parseConfig
                """{"tests":{"projects":[{"project":"P1","command":"sh","args":"-c \"exit 0\"","coverage":false,"timeoutSec":5}],"excluded":[{"project":"tests/Alias","reason":"separate harness gate"}]}}"""
                (stripConfig defaults)

        let config = { config with Format = Off }
        let dbPath = Path.Combine(FsHotWatch.FsHwPaths.root tmpDir, "test-impact.db")
        Directory.CreateDirectory(Path.GetDirectoryName dbPath) |> ignore
        let db = TestPrune.Database.Database.create dbPath

        FsHotWatch.Tests.TestPrunePluginTestSupport.PendingQueueHelpers.seedCoveredSymbol
            db
            "Lib.owned"
            "Lib.fs"
            "RealRulesTests"
            "RulesTests"
            "checksRules"

        FsHotWatch.TestPrune.PendingVerification.save tmpDir (Set.singleton "Lib.owned")

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        daemon.Graph.RegisterProject(FsHotWatch.Events.AbsProjectPath.create project, [], [])
        registerPlugins daemon tmpDir config

        try
            let terminal = beginAwaitNextTerminal daemon.Host "test-prune"
            daemon.Host.EmitBuildCompleted(FsHotWatch.Events.BuildSucceeded)
            Assert.True(terminal.Wait(HangWait))
            waitForQuiescent daemon.Host 15000
            Assert.Empty(FsHotWatch.Tests.TestPrunePluginTestSupport.PendingQueueHelpers.loadQueue tmpDir)

            match daemon.Host.GetStatus "test-prune" with
            | Some(FsHotWatch.Events.PluginStatus.Failed(message, _, _)) ->
                Assert.Fail($"a declared, reasoned exclusion must not leave the plugin red: %s{message}")
            | _ -> ()
        finally
            daemon.Host.Teardown())

// --- parseConfig: preprocessors (mutating pre-build commands) ---

[<Fact(Timeout = 15000)>]
let ``parseConfig preprocessors absent is an empty list`` () =
    let config = parseConfig "{}" defaults
    test <@ List.isEmpty config.Preprocessors @>

[<Fact(Timeout = 15000)>]
let ``parseConfig preprocessors reads every field`` () =
    let json =
        """{"preprocessors": [
              {"name": "dbtypes-sync", "command": "dotnet", "args": "fsi build.fsx dbtypes-sync",
               "cwd": "tools", "triggers": ["*.sql", "schema.json"],
               "writes": ["src/Db/DbTypes.fs"], "timeoutSec": 120}
            ]}"""

    let config = parseConfig json defaults

    match config.Preprocessors with
    | [ p ] ->
        test <@ p.Name = "dbtypes-sync" @>
        test <@ p.Command = "dotnet" @>
        test <@ p.Args = "fsi build.fsx dbtypes-sync" @>
        test <@ p.WorkDir = Some "tools" @>

        test
            <@
                p.Trigger = FsHotWatch.CommandPreprocessor.Trigger.Matching
                    [ FsHotWatch.Watcher.FilePattern.Wildcard ".sql"
                      FsHotWatch.Watcher.FilePattern.Literal "schema.json" ]
            @>

        test <@ p.Writes = [ "src/Db/DbTypes.fs" ] @>
        test <@ p.TimeoutSec = Some 120 @>
    | other -> failwith $"expected one preprocessor, got %A{other}"

[<Fact(Timeout = 15000)>]
let ``parseConfig preprocessors defaults: no triggers is Always, no cwd, no writes, no timeout`` () =
    let json =
        """{"preprocessors": [{"name": "gen", "command": "make", "args": "gen"}]}"""

    let config = parseConfig json defaults

    match config.Preprocessors with
    | [ p ] ->
        test <@ p.Trigger = FsHotWatch.CommandPreprocessor.Trigger.Always @>
        test <@ p.WorkDir = None @>
        test <@ List.isEmpty p.Writes @>
        test <@ p.TimeoutSec = None @>
        test <@ p.Args = "gen" @>
    | other -> failwith $"expected one preprocessor, got %A{other}"

[<Fact(Timeout = 15000)>]
let ``parseConfig preprocessors keeps config order`` () =
    let json =
        """{"preprocessors": [{"name": "a", "command": "a"}, {"name": "b", "command": "b"}, {"name": "c", "command": "c"}]}"""

    let config = parseConfig json defaults
    test <@ (config.Preprocessors |> List.map (fun p -> p.Name)) = [ "a"; "b"; "c" ] @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"preprocessors": [{"command": "make"}]}""", "name")>]
[<InlineData("""{"preprocessors": [{"name": "gen"}]}""", "command")>]
[<InlineData("""{"preprocessors": [{"name": "gen", "command": "make"}, {"name": "gen", "command": "make"}]}""", "gen")>]
[<InlineData("""{"preprocessors": [{"name": "gen", "command": "make", "triggers": ["a*b"]}]}""", "triggers")>]
[<InlineData("""{"preprocessors": {"name": "gen", "command": "make"}}""", "array")>]
let ``parseConfig preprocessors refuses a malformed entry`` (json: string, expected: string) =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.Message.Contains expected @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registerPlugins registers configured preprocessors, in order, and the formatter last`` () =
    withTempDir "cfg-preprocessors-reg" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        let entry name : PreprocessorConfig =
            { Name = name
              Command = "true"
              Args = ""
              WorkDir = None
              Trigger = FsHotWatch.CommandPreprocessor.Trigger.Always
              Writes = []
              TimeoutSec = None }

        let config =
            { stripConfig defaults with
                Format = Auto
                Preprocessors = [ entry "gen-a"; entry "gen-b" ] }

        registerPlugins daemon tmpDir config
        test <@ daemon.Host.PreprocessorNames() = [ "gen-a"; "gen-b"; "format" ] @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``registerPlugins with no preprocessors registers only the formatter`` () =
    withTempDir "cfg-preprocessors-none" (fun tmpDir ->
        Directory.CreateDirectory(Path.Combine(tmpDir, "src")) |> ignore

        let daemon = Daemon.createWith (Unchecked.defaultof<_>) tmpDir oneShotDaemonOptions

        registerPlugins
            daemon
            tmpDir
            { stripConfig defaults with
                Format = Auto }

        test <@ daemon.Host.PreprocessorNames() = [ "format" ] @>)

[<Fact(Timeout = 15000)>]
let ``preprocessors are registered in registerPlugins and nowhere else`` () =
    // Every entry point — daemon start, hosted session, `check --run-once`, `confirm` —
    // registers through `registerPlugins`. A second registration site would be a mode
    // that runs a different preprocessor set, so any other call is refused here.
    let root = FsHotWatch.Tests.RepoTasks.repoRoot ()
    let cliDir = Path.Combine(root, "src", "FsHotWatch.Cli")

    let sites =
        Directory.EnumerateFiles(cliDir, "*.fs", SearchOption.TopDirectoryOnly)
        |> Seq.collect (fun path ->
            File.ReadAllLines path
            |> Seq.mapi (fun i line -> Path.GetFileName path, i + 1, line)
            |> Seq.filter (fun (_, _, line) -> line.Contains "RegisterPreprocessor("))
        |> Seq.map (fun (file, _, _) -> file)
        |> Seq.distinct
        |> List.ofSeq

    test <@ sites = [ "DaemonConfig.fs" ] @>

// --- parseConfig: tests.traces ---
// Opt-in per-test trace recording. Absent means off; parsed and carried only.

let private tracesOf (traces: string) =
    let json =
        """{"tests": {"traces": __T__, "projects": [{"project": "T"}]}}""".Replace("__T__", traces)

    (parseConfig json defaults).Tests.Value.Traces

[<Fact(Timeout = 15000)>]
let ``parseConfig without tests.traces records nothing`` () =
    let config = parseConfig """{"tests": {"projects": [{"project": "T"}]}}""" defaults
    test <@ config.Tests.Value.Traces = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests.traces full-runs with defaults`` () =
    let t = (tracesOf """{"record": "full-runs"}""").Value

    test
        <@
            t.Record = FsHotWatch.TestPrune.RecordFullRuns
            && t.DbPath = ".fshw/test-traces.db"
            && t.WeaveTests = FsHotWatch.TestPrune.WeaveTestSites
        @>

    test
        <@
            List.isEmpty t.FingerprintInputs
            && List.isEmpty t.FingerprintEnv
            && t.VerifyTimeoutSec = 300
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests.traces reads every field`` () =
    let t =
        (tracesOf
            """{"record": "every-run", "db": "x/t.db", "weaveTests": "full",
                "fingerprintInputs": ["global.json"], "fingerprintEnv": ["APP_ENV"], "verifyTimeoutSec": 60}""")
            .Value

    test
        <@
            (t.Record, t.DbPath, t.WeaveTests) = (FsHotWatch.TestPrune.RecordEveryRun,
                                                  "x/t.db",
                                                  FsHotWatch.TestPrune.WeaveTestFull)
        @>

    test <@ (t.FingerprintInputs, t.FingerprintEnv, t.VerifyTimeoutSec) = ([ "global.json" ], [ "APP_ENV" ], 60) @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests.traces record off records nothing`` () =
    test <@ tracesOf """{"record": "off"}""" = None @>
    test <@ tracesOf """{"record": "OFF", "select": "off"}""" = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests.traces without a record value records nothing`` () = test <@ tracesOf "{}" = None @>


[<Fact(Timeout = 15000)>]
let ``parseConfig tests.traces select defaults to off and reads shadow`` () =
    test <@ (tracesOf """{"record": "every-run"}""").Value.Select = FsHotWatch.TestPrune.SelectOff @>

    test
        <@ (tracesOf """{"record": "every-run", "select": "Shadow"}""").Value.Select = FsHotWatch.TestPrune.SelectShadow @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests.traces shadowDb names the shadow store, and its absence means the box-wide one`` () =
    test <@ (tracesOf """{"record": "every-run", "select": "shadow"}""").Value.ShadowDbPath = None @>

    test
        <@
            (tracesOf """{"record": "every-run", "select": "shadow", "shadowDb": "/shared/shadow.db"}""")
                .Value.ShadowDbPath = Some "/shared/shadow.db"
        @>

[<Theory(Timeout = 15000)>]
[<InlineData("""{"record": "every-run", "select": "live"}""", "'live'")>]
[<InlineData("""{"record": "every-run", "select": "sometimes"}""", "'sometimes'")>]
[<InlineData("""{"select": "shadow"}""", "record")>]
[<InlineData("""{"record": "off", "select": "shadow"}""", "record")>]
let ``parseConfig refuses a select value it cannot honour`` (traces: string, named: string) =
    let ex = Assert.Throws<ConfigErrorException>(fun () -> tracesOf traces |> ignore)

    test <@ ex.message.Contains "tests.traces.select" && ex.message.Contains named @>


[<Fact(Timeout = 15000)>]
let ``TraceSettings.parseSelect reads off and shadow in any case and nothing else`` () =
    test <@ FsHotWatch.TestPrune.TraceSettings.parseSelect "OFF" = Some FsHotWatch.TestPrune.SelectOff @>
    test <@ (tracesOf """{"record": "every-run", "select": "off"}""").Value.Select = FsHotWatch.TestPrune.SelectOff @>
    test <@ FsHotWatch.TestPrune.TraceSettings.parseSelect "shadow" = Some FsHotWatch.TestPrune.SelectShadow @>
    test <@ FsHotWatch.TestPrune.TraceSettings.parseSelect "live" = None @>

[<Fact(Timeout = 15000)>]
let ``TraceSettings.parseRecording reads record and select together`` () =
    let parse = FsHotWatch.TestPrune.TraceSettings.parseRecording
    test <@ parse None None = Ok None @>
    test <@ parse (Some "off") (Some "off") = Ok None @>

    test
        <@ parse (Some "Full-Runs") None = Ok(Some(FsHotWatch.TestPrune.RecordFullRuns, FsHotWatch.TestPrune.SelectOff)) @>

    test
        <@
            parse (Some "every-run") (Some "shadow") = Ok(
                Some(FsHotWatch.TestPrune.RecordEveryRun, FsHotWatch.TestPrune.SelectShadow)
            )
        @>

    for bad in [ "sometimes"; "full-run"; "" ] do
        test <@ Result.isError (parse (Some bad) None) @>

    // Shadow without recording is not a settings value: refused, never constructed.
    test <@ Result.isError (parse None (Some "shadow")) @>
    test <@ Result.isError (parse (Some "off") (Some "shadow")) @>

[<Theory(Timeout = 15000)>]
[<InlineData("sometimes")>]
[<InlineData("full-run")>]
[<InlineData("")>]
let ``parseConfig an unknown record value is a ConfigErrorException naming it and the accepted values``
    (value: string)
    =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> tracesOf $"""{{"record": "%s{value}"}}""" |> ignore)

    test <@ ex.message.Contains $"'%s{value}'" @>

    test
        <@
            ex.message.Contains "off"
            && ex.message.Contains "full-runs"
            && ex.message.Contains "every-run"
        @>

[<Fact(Timeout = 15000)>]
let ``parseConfig a project opts out with traces false; the default is in`` () =
    let json =
        """{"tests": {"projects": [
            {"project": "A", "command": "dotnet", "args": "run --project tests/A --no-build"},
            {"project": "B", "command": "dotnet", "args": "run --project tests/B --no-build", "traces": false},
            {"project": "C", "command": "dotnet", "args": "run --project tests/C --no-build", "traces": true}]}}"""

    let ps = (parseConfig json defaults).Tests.Value.Projects
    test <@ ps |> List.map (fun p -> p.Project, p.Traces) = [ "A", true; "B", false; "C", true ] @>

/// The one project's (Traces, TraceWeave) under a per-project `traces` value.
let private projectTracesOf (traces: string) =
    let json =
        """{"tests": {"projects": [{"project": "T", "traces": __T__}]}}""".Replace("__T__", traces)

    let p = (parseConfig json defaults).Tests.Value.Projects |> List.exactlyOne
    p.Traces, p.TraceWeave

[<Fact(Timeout = 15000)>]
let ``parseConfig a project's traces boolean overrides no weave`` () =
    test <@ projectTracesOf "true" = (true, None) @>
    test <@ projectTracesOf "false" = (false, None) @>

[<Fact(Timeout = 15000)>]
let ``parseConfig a project's traces object opts in and overrides weaveTests`` () =
    test <@ projectTracesOf """{"weaveTests": "sites"}""" = (true, Some FsHotWatch.TestPrune.WeaveTestSites) @>
    test <@ projectTracesOf """{"weaveTests": "full"}""" = (true, Some FsHotWatch.TestPrune.WeaveTestFull) @>
    test <@ projectTracesOf """{"weaveTests": "Full"}""" = (true, Some FsHotWatch.TestPrune.WeaveTestFull) @>
    test <@ projectTracesOf "{}" = (true, None) @>

[<Theory(Timeout = 15000)>]
[<InlineData("\"everything\"", "'everything'")>]
[<InlineData("5", "'5'")>]
[<InlineData("null", "'null'")>]
[<InlineData("[]", "'[]'")>]
let ``parseConfig a project's traces of any other shape is a ConfigErrorException`` (value: string, named: string) =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> projectTracesOf value |> ignore)

    test <@ ex.message.Contains "tests.projects[T].traces" && ex.message.Contains named @>

[<Theory(Timeout = 15000)>]
[<InlineData("\"most\"", "'most'")>]
[<InlineData("\"\"", "''")>]
[<InlineData("true", "'true'")>]
let ``parseConfig an unknown weaveTests in a project's traces is a ConfigErrorException``
    (value: string, named: string)
    =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> projectTracesOf $"""{{"weaveTests": %s{value}}}""" |> ignore)

    test
        <@
            ex.message.Contains "tests.projects[T].traces.weaveTests"
            && ex.message.Contains named
        @>

    test <@ ex.message.Contains "\"sites\"" && ex.message.Contains "\"full\"" @>

[<Fact(Timeout = 15000)>]
let ``parseConfig an unknown key in a project's traces object is a ConfigErrorException`` () =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> projectTracesOf """{"weave": "full"}""" |> ignore)

    test <@ ex.message.Contains "tests.projects[T].traces" && ex.message.Contains "'weave'" @>
    test <@ ex.message.Contains "weaveTests" @>

[<Theory(Timeout = 15000)>]
[<InlineData("\"most\"", "'most'")>]
[<InlineData("true", "'true'")>]
let ``parseConfig an unknown tests.traces.weaveTests is a ConfigErrorException`` (value: string, named: string) =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> tracesOf $"""{{"weaveTests": %s{value}}}""" |> ignore)

    test <@ ex.message.Contains "tests.traces.weaveTests" && ex.message.Contains named @>

// --- parseConfig: tests.runOn ---
// When a daemon's test runs launch: on every change (the default), or only on request.

let private runOnOf (runOn: string) =
    let json =
        """{"tests": {"runOn": __R__, "projects": [{"project": "T"}]}}""".Replace("__R__", runOn)

    (parseConfig json defaults).Tests.Value.RunOn

[<Fact(Timeout = 15000)>]
let ``parseConfig without tests.runOn launches runs on change`` () =
    let config = parseConfig """{"tests": {"projects": [{"project": "T"}]}}""" defaults
    test <@ config.Tests.Value.RunOn = TestRunTrigger.OnChange @>

[<Fact(Timeout = 15000)>]
let ``parseConfig tests.runOn reads change and request`` () =
    test <@ runOnOf "\"change\"" = TestRunTrigger.OnChange @>
    test <@ runOnOf "\"request\"" = TestRunTrigger.OnRequest @>

[<Fact(Timeout = 15000)>]
let ``parseConfig refuses an unknown tests.runOn rather than launching runs unasked`` () =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> runOnOf "\"requested\"" |> ignore)

    test <@ ex.message.Contains "tests.runOn" @>

    Assert.Throws<ConfigErrorException>(fun () -> runOnOf "false" |> ignore)
    |> ignore

// --- parseConfig: tests.maxParallelProjects ---
// How many test groups may run at once. Absent: all of them, as before the option.

let private maxParallelOf (value: string) =
    let json =
        """{"tests": {"maxParallelProjects": __V__, "projects": [{"project": "T"}]}}""".Replace("__V__", value)

    (parseConfig json defaults).Tests.Value.MaxParallelProjects

[<Fact(Timeout = 15000)>]
let ``parseConfig without tests.maxParallelProjects leaves every group unbounded`` () =
    let config = parseConfig """{"tests": {"projects": [{"project": "T"}]}}""" defaults
    test <@ config.Tests.Value.MaxParallelProjects = None @>

[<Fact(Timeout = 15000)>]
let ``parseConfig reads tests.maxParallelProjects as a whole number of groups`` () =
    test <@ maxParallelOf "3" = Some 3 @>
    test <@ maxParallelOf "1" = Some 1 @>

[<Theory(Timeout = 15000)>]
[<InlineData("0")>]
[<InlineData("-2")>]
[<InlineData("1.5")>]
[<InlineData("\"3\"")>]
[<InlineData("null")>]
[<InlineData("true")>]
let ``parseConfig refuses a tests.maxParallelProjects that is not a positive whole number`` (value: string) =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> maxParallelOf value |> ignore)

    test <@ ex.message.Contains "tests.maxParallelProjects" && ex.message.Contains value @>

// --- parseConfig: tests.restartFromBoxBaseline ---
// AUTOMATION-1793 step 2: whether a checkout with no full pass of its own restarts from the
// box's retained green baseline. Off unless set.

let private restartFromOf (value: string) =
    let json =
        """{"tests": {"restartFromBoxBaseline": __V__, "projects": [{"project": "T"}]}}""".Replace("__V__", value)

    (parseConfig json defaults).Tests.Value.RestartFrom

[<Fact(Timeout = 15000)>]
let ``parseConfig without tests.restartFromBoxBaseline restarts only from this checkout's own full pass`` () =
    let config = parseConfig """{"tests": {"projects": [{"project": "T"}]}}""" defaults
    test <@ config.Tests.Value.RestartFrom = FsHotWatch.TestPrune.RestartBaselines.OwnCheckoutOnly @>

[<Fact(Timeout = 15000)>]
let ``parseConfig reads tests.restartFromBoxBaseline as a boolean`` () =
    test <@ restartFromOf "true" = FsHotWatch.TestPrune.RestartBaselines.RetainedBoxBaselines @>
    test <@ restartFromOf "false" = FsHotWatch.TestPrune.RestartBaselines.OwnCheckoutOnly @>

[<Theory(Timeout = 15000)>]
[<InlineData("\"true\"")>]
[<InlineData("1")>]
[<InlineData("null")>]
let ``parseConfig refuses a tests.restartFromBoxBaseline that is not a boolean`` (value: string) =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> restartFromOf value |> ignore)

    test <@ ex.message.Contains "tests.restartFromBoxBaseline" @>

[<Fact(Timeout = 15000)>]
let ``a daemon session starts in the mode tests.runOn names`` () =
    let modeOf (json: string) =
        daemonTestModeWith OwedRuns.AsConfigured None (parseConfig json defaults)

    test <@ modeOf """{"tests": {"projects": [{"project": "T"}]}}""" = FsHotWatch.TestPrune.TestMode.initial @>

    test
        <@
            modeOf """{"tests": {"runOn": "request", "projects": [{"project": "T"}]}}""" = FsHotWatch.TestPrune.TestMode.startingWith
                false
        @>

    test <@ modeOf "{}" = FsHotWatch.TestPrune.TestMode.initial @>

// --- FSHW_TESTS_RUN_ON: a per-daemon override of tests.runOn ---
// Set by whatever starts the daemon (a worker pool, say), so one checkout's daemons can
// hold their runs without changing the shared `.fshw.json` every checkout reads.

let private onChange = """{"tests": {"projects": [{"project": "T"}]}}"""

let private onRequest =
    """{"tests": {"runOn": "request", "projects": [{"project": "T"}]}}"""

[<Fact(Timeout = 15000)>]
let ``FSHW_TESTS_RUN_ON wins over tests.runOn in both directions`` () =
    let modeOf (env: string option) (json: string) =
        daemonTestModeWith OwedRuns.AsConfigured env (parseConfig json defaults)

    let held = FsHotWatch.TestPrune.TestMode.startingWith false
    let eager = FsHotWatch.TestPrune.TestMode.initial
    test <@ modeOf (Some "request") onChange = held @>
    test <@ modeOf (Some "change") onRequest = eager @>
    // Unset or empty: the config decides.
    test <@ modeOf None onRequest = held @>
    test <@ modeOf (Some "") onChange = eager @>
    test <@ modeOf (Some " request ") onChange = held @>

[<Fact(Timeout = 15000)>]
let ``--hold-owed-runs holds a daemon that would launch them, and leaves a held one as it is`` () =
    let modeOf (env: string option) (json: string) =
        daemonTestModeWith OwedRuns.Held env (parseConfig json defaults)

    test <@ modeOf None onChange = FsHotWatch.TestPrune.TestMode.heldUntilAsked @>
    test <@ modeOf (Some "change") onRequest = FsHotWatch.TestPrune.TestMode.heldUntilAsked @>
    test <@ modeOf None onRequest = FsHotWatch.TestPrune.TestMode.startingWith false @>

[<Fact(Timeout = 15000)>]
let ``an unknown FSHW_TESTS_RUN_ON is refused rather than read as the default`` () =
    let ex =
        Assert.Throws<ConfigErrorException>(fun () ->
            daemonTestModeWith OwedRuns.AsConfigured (Some "requested") (parseConfig onChange defaults)
            |> ignore)

    test <@ ex.message.Contains(TestsRunOnEnvVar: string) @>
    test <@ ex.message.Contains "requested" @>

[<Fact(Timeout = 15000)>]
let ``the override is read from FSHW_TESTS_RUN_ON`` () =
    test <@ TestsRunOnEnvVar = "FSHW_TESTS_RUN_ON" @>

// AUTOMATION-1299, ADR-053: a project declares how heavily its test host is charged.
[<Fact(Timeout = 15000)>]
let ``parseConfig tests weight is 1 when absent, read when a positive number, and refuses anything else`` () =
    let parse json =
        (parseConfig json defaults).Tests.Value.Projects.[0].Weight

    test <@ parse """{"tests": {"projects": [{"project": "T"}]}}""" = 1.0 @>
    test <@ parse """{"tests": {"projects": [{"project": "T", "weight": 3}]}}""" = 3.0 @>
    test <@ parse """{"tests": {"projects": [{"project": "T", "weight": 0.5}]}}""" = 0.5 @>

    for bad in [ "0"; "-2"; "\"heavy\""; "true"; "null" ] do
        let ex =
            Assert.Throws<ConfigErrorException>(fun () ->
                parseConfig ("""{"tests": {"projects": [{"project": "T", "weight": """ + bad + """}]}}""") defaults
                |> ignore)

        test <@ ex.message.Contains "tests.projects[T].weight" @>

// --- configuration a typo used to switch off silently ---

[<Fact(Timeout = 5000)>]
let ``an unknown top-level key is a ConfigErrorException naming it`` () =
    // The defect: an unknown top-level key was ignored. `"test"` for `"tests"` configured
    // no tests at all, and the check went green having run none.
    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig """{"test": {"projects": []}}""" defaults |> ignore)

    test <@ ex.Message.Contains "test" @>
    // Comment keys and a schema reference are not configuration.
    parseConfig """{"_comment_build": "why", "$schema": "x.json"}""" defaults
    |> ignore

[<Fact(Timeout = 5000)>]
let ``a fileCommands entry with no command is a ConfigErrorException`` () =
    // The defect: a missing `command` defaulted to `echo`, which always succeeds, so
    // the gate the entry was written to run reported green without running.
    Assert.Throws<ConfigErrorException>(fun () ->
        parseConfig """{"fileCommands": [{"pattern": "*.sql", "args": "validate"}]}""" defaults
        |> ignore)
    |> ignore

[<Theory(Timeout = 5000)>]
[<InlineData("""{"beforeRun": ["lock", "prep"]}""")>]
[<InlineData("""{"beforeRun": 1}""")>]
[<InlineData("""{"afterRun": {"command": "unlock"}}""")>]
[<InlineData("""{"tests": {"projects": [], "beforeRun": 42}}""")>]
[<InlineData("""{"tests": {"projects": [], "beforeRun": ["ok", 3]}}""")>]
let ``a beforeRun or afterRun that is not a command is a ConfigErrorException`` (json: string) =
    // The defect: a hook of any shape but a string (or a string array, for
    // `tests.beforeRun`) was read as no hook, so the step it named never ran.
    Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)
    |> ignore

[<Fact(Timeout = 5000)>]
let ``a hook set to false is no hook`` () =
    let config = parseConfig """{"beforeRun": false, "afterRun": false}""" defaults
    test <@ config.BeforeRun = None && config.AfterRun = None @>

[<Fact(Timeout = 5000)>]
let ``two tests.projects entries with the same project name are a ConfigErrorException naming it`` () =
    // The defect (AUTOMATION-1564 D): results, CTRF paths and every selection map are
    // keyed by project name, so of two entries named P the first result won. A passing
    // entry hid a failing one.
    let json =
        """{"tests": {"projects": [{"project": "P", "command": "true"}, {"project": "P", "command": "false"}]}}"""

    let ex =
        Assert.Throws<ConfigErrorException>(fun () -> parseConfig json defaults |> ignore)

    test <@ ex.Message.Contains "\"P\"" || ex.Message.Contains "'P'" @>

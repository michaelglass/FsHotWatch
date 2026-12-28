module FsHotWatch.Tests.IdleExitTests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.IdleExit

let private threshold = TimeSpan.FromMinutes(30.0)

/// A window the test knows is positive.
let private minutes (n: int) : PositiveMinutes =
    match PositiveMinutes.tryCreate n with
    | Some window -> window
    | None -> failwith $"%d{n} is not a positive window"

// --- idleInhibitors (what forbids an idle exit, named) ---

[<Fact>]
let ``idleInhibitors names an in-flight verdict wait`` () =
    // Regression: an in-flight WaitForComplete (connected check
    // client) must inhibit idle-exit even when every plugin mailbox is quiet.
    test <@ idleInhibitors false 1 [] = [ IdleInhibitor.VerdictWait 1 ] @>
    test <@ idleInhibitors false 3 [] = [ IdleInhibitor.VerdictWait 3 ] @>

[<Fact>]
let ``idleInhibitors names an in-flight plugin mailbox`` () =
    test <@ idleInhibitors true 0 [] = [ IdleInhibitor.PluginBusy ] @>

[<Fact>]
let ``idleInhibitors names an in-flight cold scan`` () =
    // the leg that did not exist. A cold `fshw check` spends its
    // first minutes in performScan with no plugin mailbox in flight and no
    // verdict wait yet bracketed — the daemon read as idle and killed itself.
    test
        <@
            idleInhibitors false 0 [ ScanActivity.ScanKind.Cold ] = [ IdleInhibitor.ScanInFlight
                                                                          ScanActivity.ScanKind.Cold ]
        @>

[<Fact>]
let ``idleInhibitors names a forced scan distinctly from a cold one`` () =
    // The kind is reported, not decided upon: both inhibit, but a log line that
    // says "forced" is a `fshw scan` and one that says "cold" is a startup stall.
    test
        <@
            idleInhibitors false 0 [ ScanActivity.ScanKind.Forced ] = [ IdleInhibitor.ScanInFlight
                                                                            ScanActivity.ScanKind.Forced ]
        @>

[<Fact>]
let ``idleInhibitors is empty only when nothing is in flight`` () =
    test <@ List.isEmpty (idleInhibitors false 0 []) @>

[<Fact>]
let ``idleInhibitors reports every concurrent reason, not just the first`` () =
    // An operator reading a deferral wants all of it: suppressing the rest once
    // one leg is true is how the scan leg could have gone missing unnoticed.
    let inhibitors = idleInhibitors true 2 [ ScanActivity.ScanKind.Cold ]

    test <@ List.length inhibitors = 3 @>
    test <@ List.contains IdleInhibitor.PluginBusy inhibitors @>
    test <@ List.contains (IdleInhibitor.VerdictWait 2) inhibitors @>
    test <@ List.contains (IdleInhibitor.ScanInFlight ScanActivity.ScanKind.Cold) inhibitors @>

[<Fact>]
let ``describeAll renders every inhibitor into one line`` () =
    let rendered =
        IdleInhibitor.describeAll (idleInhibitors true 1 [ ScanActivity.ScanKind.Cold ])

    test <@ rendered.Contains "plugin" @>
    test <@ rendered.Contains "verdict wait" @>
    test <@ rendered.Contains "cold scan is in flight" @>

// --- decide (pure decision) ---

[<Fact>]
let ``below threshold does not fire`` () =
    test
        <@
            decide threshold (TimeSpan.FromMinutes 29.0) [] false = TickOutcome.WithinWindow(
                TimeSpan.FromMinutes 29.0,
                threshold
            )
        @>

[<Fact>]
let ``at threshold boundary fires`` () =
    test <@ decide threshold threshold [] false = TickOutcome.Fired @>

[<Fact>]
let ``past threshold fires`` () =
    test <@ decide threshold (TimeSpan.FromMinutes 31.0) [] false = TickOutcome.Fired @>

[<Fact>]
let ``work in flight defers even past threshold, naming the reason`` () =
    let inhibitors = [ IdleInhibitor.ScanInFlight ScanActivity.ScanKind.Cold ]

    test <@ decide threshold (TimeSpan.FromMinutes 31.0) inhibitors false = TickOutcome.Inhibited inhibitors @>

[<Fact>]
let ``already fired never fires again`` () =
    test <@ decide threshold (TimeSpan.FromMinutes 31.0) [] true = TickOutcome.AlreadyFired @>

[<Fact>]
let ``inside the window reports the window, not the work in flight`` () =
    // Ordering matters for the log: `Inhibited` is reserved for "would have
    // exited right now but for this work", which is the event the idle-exit audit trail
    // exists to record.
    let inhibitors = [ IdleInhibitor.PluginBusy ]

    test
        <@
            decide threshold (TimeSpan.FromMinutes 1.0) inhibitors false = TickOutcome.WithinWindow(
                TimeSpan.FromMinutes 1.0,
                threshold
            )
        @>

// --- FireLatch atomicity ---

[<Fact>]
let ``fresh latch has not fired`` () =
    let latch = FireLatch.create ()
    test <@ FireLatch.hasFired latch = false @>

[<Fact>]
let ``tryFire succeeds once then fails`` () =
    let latch = FireLatch.create ()
    test <@ FireLatch.tryFire latch = true @>
    test <@ FireLatch.tryFire latch = false @>
    test <@ FireLatch.hasFired latch = true @>

[<Fact>]
let ``latch fires exactly once under heavy concurrency`` () =
    let latch = FireLatch.create ()
    let wins = ref 0

    Parallel.For(
        0,
        10_000,
        fun _ ->
            if FireLatch.tryFire latch then
                Interlocked.Increment(wins) |> ignore
    )
    |> ignore

    test <@ wins.Value = 1 @>

// --- isNonDefaultWorkspace ---

[<Fact>]
let ``workspaces segment matches`` () =
    test <@ isNonDefaultWorkspace "/Users/me/dev/FsHotWatch/.workspaces/idle-exit" = true @>

[<Fact>]
let ``nested deeper under workspaces matches`` () =
    test <@ isNonDefaultWorkspace "/Users/me/dev/repo/.workspaces/feature/sub/dir" = true @>

[<Fact>]
let ``default repo root does not match`` () =
    test <@ isNonDefaultWorkspace "/Users/me/dev/FsHotWatch" = false @>

[<Fact>]
let ``workspaces as filename substring does not match`` () =
    test <@ isNonDefaultWorkspace "/Users/me/dev/foo.workspaces.bak" = false @>

[<Fact>]
let ``workspaces with no trailing child still matches`` () =
    test <@ isNonDefaultWorkspace "/Users/me/dev/repo/.workspaces" = true @>

[<Fact>]
let ``windows separators normalized and match`` () =
    test <@ isNonDefaultWorkspace "C:\\dev\\repo\\.workspaces\\feature" = true @>

[<Fact>]
let ``empty path does not match`` () =
    test <@ isNonDefaultWorkspace "" = false @>

// --- resolveThreshold ---

[<Fact>]
let ``absent + workspaces path resolves to AUTO, chosen by the restart selection`` () =
    test <@ resolveThreshold IdleExitConfig.Absent "/dev/repo/.workspaces/x" = Some IdleWindow.AutoByRestartSelection @>

[<Fact>]
let ``absent + normal path resolves to None`` () =
    test <@ resolveThreshold IdleExitConfig.Absent "/dev/repo" = None @>

[<Fact>]
let ``disabled resolves to None in workspace`` () =
    test <@ resolveThreshold IdleExitConfig.Disabled "/dev/repo/.workspaces/x" = None @>

[<Fact>]
let ``disabled resolves to None in default repo`` () =
    test <@ resolveThreshold IdleExitConfig.Disabled "/dev/repo" = None @>

[<Fact>]
let ``positive N resolves to Some N in default repo`` () =
    test <@ resolveThreshold (IdleExitConfig.Minutes(minutes 5)) "/dev/repo" = Some(IdleWindow.Fixed(minutes 5)) @>

[<Fact>]
let ``positive N resolves to Some N in workspace`` () =
    test
        <@
            resolveThreshold (IdleExitConfig.Minutes(minutes 5)) "/dev/repo/.workspaces/x" = Some(
                IdleWindow.Fixed(minutes 5)
            )
        @>

[<Fact>]
let ``a window is only ever positive: zero and negative minutes cannot be built`` () =
    test <@ PositiveMinutes.tryCreate 0 = None @>
    test <@ PositiveMinutes.tryCreate -3 = None @>
    test <@ PositiveMinutes.tryCreate 1 |> Option.map PositiveMinutes.value = Some 1 @>

// --- FSHW_IDLE_EXIT_MIN: a per-daemon override outside .fshw.json ---
//
// `.fshw.json` is shared and tracked, and editing it stops every daemon of the
// repository ("config changed, stopping"). One workspace's idle window therefore has
// to be settable from the environment the daemon starts in, with the file's value as
// the fallback and the AUTO exemption untouched when the variable is absent.

let private envOf (value: string) : string -> string =
    fun name -> if name = OverrideEnvVar then value else null

let private noEnv: string -> string = fun _ -> null

[<Fact>]
let ``the override variable is FSHW_IDLE_EXIT_MIN`` () =
    test <@ OverrideEnvVar = "FSHW_IDLE_EXIT_MIN" @>

[<Fact>]
let ``an unset or blank override is Unset`` () =
    test <@ parseOverride null = OverrideValue.Unset @>
    test <@ parseOverride "" = OverrideValue.Unset @>
    test <@ parseOverride "   " = OverrideValue.Unset @>

[<Fact>]
let ``a positive override is a window in minutes`` () =
    test <@ parseOverride "45" = OverrideValue.Set(IdleExitConfig.Minutes(minutes 45)) @>
    test <@ parseOverride " 7 " = OverrideValue.Set(IdleExitConfig.Minutes(minutes 7)) @>

[<Fact>]
let ``zero, a negative number, false and true disable, as in .fshw.json`` () =
    for raw in [ "0"; "-3"; "false"; "FALSE"; "true" ] do
        test <@ parseOverride raw = OverrideValue.Set IdleExitConfig.Disabled @>

[<Fact>]
let ``anything else is Invalid and names the value`` () =
    test <@ parseOverride "soon" = OverrideValue.Invalid "soon" @>
    test <@ parseOverride "4.5" = OverrideValue.Invalid "4.5" @>

[<Fact>]
let ``without the override the default workspace keeps its AUTO exemption`` () =
    let resolved = resolveIdleExit noEnv IdleExitConfig.Absent "/dev/repo"
    test <@ resolved.ThresholdMin = None @>
    test <@ resolved.Source = ThresholdSource.Auto @>
    test <@ resolved.Warning = None @>

[<Fact>]
let ``without the override a workspace keeps AUTO 30`` () =
    let resolved = resolveIdleExit noEnv IdleExitConfig.Absent "/dev/repo/.workspaces/x"
    test <@ resolved.ThresholdMin = Some IdleWindow.AutoByRestartSelection @>
    test <@ resolved.Source = ThresholdSource.Auto @>

[<Fact>]
let ``without the override an explicit file value is sourced from the file`` () =
    let resolved =
        resolveIdleExit noEnv (IdleExitConfig.Minutes(minutes 15)) "/dev/repo/.workspaces/x"

    test <@ resolved.ThresholdMin = Some(IdleWindow.Fixed(minutes 15)) @>
    test <@ resolved.Source = ThresholdSource.ConfigFile @>

[<Fact>]
let ``the override disables idle-exit in a workspace AUTO would arm`` () =
    let resolved =
        resolveIdleExit (envOf "0") IdleExitConfig.Absent "/dev/repo/.workspaces/land"

    test <@ resolved.ThresholdMin = None @>
    test <@ resolved.Source = ThresholdSource.Environment @>
    test <@ resolved.Warning = None @>

[<Fact>]
let ``the override beats an explicit file value`` () =
    let resolved =
        resolveIdleExit (envOf "240") (IdleExitConfig.Minutes(minutes 15)) "/dev/repo/.workspaces/land"

    test <@ resolved.ThresholdMin = Some(IdleWindow.Fixed(minutes 240)) @>
    test <@ resolved.Source = ThresholdSource.Environment @>

[<Fact>]
let ``the override can arm the default workspace too`` () =
    let resolved = resolveIdleExit (envOf "60") IdleExitConfig.Absent "/dev/repo"
    test <@ resolved.ThresholdMin = Some(IdleWindow.Fixed(minutes 60)) @>
    test <@ resolved.Source = ThresholdSource.Environment @>

[<Fact>]
let ``an invalid override falls back to the file and says so`` () =
    let resolved =
        resolveIdleExit (envOf "soon") IdleExitConfig.Absent "/dev/repo/.workspaces/x"

    test <@ resolved.ThresholdMin = Some IdleWindow.AutoByRestartSelection @>
    test <@ resolved.Source = ThresholdSource.Auto @>
    test <@ resolved.Warning.IsSome @>
    test <@ resolved.Warning.Value.Contains "FSHW_IDLE_EXIT_MIN" @>
    test <@ resolved.Warning.Value.Contains "soon" @>

[<Fact>]
let ``only an override that is a number of minutes gives a window`` () =
    test <@ overrideWindow (envOf "480") = Some(minutes 480) @>

    for raw in [ null; " "; "0"; "-3"; "false"; "true"; "soon" ] do
        test <@ overrideWindow (envOf raw) = None @>

[<Fact>]
let ``each source describes itself by the name a user sets`` () =
    test <@ (ThresholdSource.describe ThresholdSource.Environment).Contains "FSHW_IDLE_EXIT_MIN" @>
    test <@ (ThresholdSource.describe ThresholdSource.ConfigFile).Contains ".fshw.json idleExitMin" @>
    test <@ (ThresholdSource.describe ThresholdSource.Auto).Contains "AUTO" @>

[<Fact>]
let ``only an override that disables idle-exit has a disabled line`` () =
    test <@ disabledLine ThresholdSource.Auto = None @>
    test <@ disabledLine ThresholdSource.ConfigFile = None @>
    let line = disabledLine ThresholdSource.Environment
    test <@ line.IsSome @>
    test <@ line.Value.StartsWith "[idle-exit] disabled" @>
    test <@ line.Value.Contains "FSHW_IDLE_EXIT_MIN" @>

// --- resolvePressureFloor ---

[<Fact>]
let ``pressure floor absent resolves to default 2`` () =
    test <@ resolvePressureFloor PressureFloorConfig.Absent = Some(minutes 2) @>

[<Fact>]
let ``pressure floor disabled resolves to None`` () =
    test <@ resolvePressureFloor PressureFloorConfig.Disabled = None @>

[<Fact>]
let ``pressure floor positive N resolves to Some N`` () =
    test <@ resolvePressureFloor (PressureFloorConfig.Minutes(minutes 5)) = Some(minutes 5) @>

// --- effectiveThreshold (pressure shortens an already-eligible window) ---
// Eligibility (default/main workspace exempt → no window at all) is owned and
// tested by resolveThreshold above; effectiveThreshold only sees eligible ints.

[<Fact>]
let ``eligible without pressure uses the base window`` () =
    test <@ effectiveThreshold (minutes 30) false (Some(minutes 2)) = minutes 30 @>

[<Fact>]
let ``eligible under pressure shortens to min(base, floor)`` () =
    test <@ effectiveThreshold (minutes 30) true (Some(minutes 2)) = minutes 2 @>

[<Fact>]
let ``floor never lengthens a window already smaller`` () =
    test <@ effectiveThreshold (minutes 1) true (Some(minutes 2)) = minutes 1 @>

[<Fact>]
let ``floor disabled ignores pressure and uses the base window`` () =
    test <@ effectiveThreshold (minutes 30) true None = minutes 30 @>

// --- runTick wiring (injected effects) ---

let private makeDeps (idleMinutes: float) (busy: bool) =
    let shutdownCalls = ref 0
    let logs = ResizeArray<string>()
    let now = DateTime(2026, 6, 7, 12, 0, 0, DateTimeKind.Utc)

    let deps: IdleExitDeps =
        { Window = IdleWindow.Fixed(minutes 30)
          RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "not under test"
          Source = ThresholdSource.Auto
          PressureFloorMin = Some(minutes 2)
          Pressure = fun () -> PressureReading.GcHighLoad false
          Now = fun () -> now
          Inhibitors = fun () -> if busy then [ IdleInhibitor.PluginBusy ] else []
          LastActivityAt = fun () -> now.AddMinutes(-idleMinutes)
          Shutdown = fun _ -> Interlocked.Increment(shutdownCalls) |> ignore
          Log = fun msg -> lock logs (fun () -> logs.Add msg) }

    deps, shutdownCalls, logs

[<Fact>]
let ``runTick fires shutdown and logs when idle past threshold`` () =
    let deps, shutdownCalls, logs = makeDeps 31.0 false
    let latch = FireLatch.create ()

    let outcome = runTick deps latch

    test <@ outcome = TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 1 @>
    test <@ logs |> Seq.exists (fun m -> m.Contains "[idle-exit] idle for") @>
    test <@ FireLatch.hasFired latch @>

[<Fact>]
let ``runTick does not fire below threshold`` () =
    let deps, shutdownCalls, _ = makeDeps 10.0 false
    let latch = FireLatch.create ()

    let outcome = runTick deps latch

    test <@ outcome = TickOutcome.WithinWindow(TimeSpan.FromMinutes 10.0, TimeSpan.FromMinutes 30.0) @>
    test <@ shutdownCalls.Value = 0 @>

[<Fact>]
let ``runTick defers when busy then fires when free`` () =
    let shutdownCalls = ref 0
    let busy = ref true
    let now = DateTime(2026, 6, 7, 12, 0, 0, DateTimeKind.Utc)

    let deps: IdleExitDeps =
        { Window = IdleWindow.Fixed(minutes 30)
          RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "not under test"
          Source = ThresholdSource.Auto
          PressureFloorMin = Some(minutes 2)
          Pressure = fun () -> PressureReading.GcHighLoad false
          Now = fun () -> now
          Inhibitors = fun () -> if busy.Value then [ IdleInhibitor.PluginBusy ] else []
          LastActivityAt = fun () -> now.AddMinutes(-31.0)
          Shutdown = fun _ -> Interlocked.Increment(shutdownCalls) |> ignore
          Log = ignore }

    let latch = FireLatch.create ()

    test <@ runTick deps latch = TickOutcome.Inhibited [ IdleInhibitor.PluginBusy ] @>
    test <@ shutdownCalls.Value = 0 @>

    busy.Value <- false
    test <@ runTick deps latch = TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 1 @>

// --- runTick: pressure shortens the effective window ---

let private makePressureDeps (idleMinutes: float) (pressure: bool ref) (floor: int option) =
    let shutdownCalls = ref 0
    let logs = ResizeArray<string>()
    let now = DateTime(2026, 6, 7, 12, 0, 0, DateTimeKind.Utc)

    let deps: IdleExitDeps =
        { Window = IdleWindow.Fixed(minutes 30)
          RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "not under test"
          Source = ThresholdSource.Auto
          PressureFloorMin = floor |> Option.map minutes
          Pressure = fun () -> PressureReading.KernelLevel(if pressure.Value then 2 else 1)
          Now = fun () -> now
          Inhibitors = fun () -> []
          LastActivityAt = fun () -> now.AddMinutes(-idleMinutes)
          Shutdown = fun _ -> Interlocked.Increment(shutdownCalls) |> ignore
          Log = fun msg -> lock logs (fun () -> logs.Add msg) }

    deps, shutdownCalls, logs

[<Fact>]
let ``runTick under pressure fires at the 2min floor, not before`` () =
    // Base 30min, floor 2min, idle 1min, under pressure → 1 < 2 → no fire.
    let deps, shutdownCalls, _ = makePressureDeps 1.0 (ref true) (Some 2)
    test <@ runTick deps (FireLatch.create ()) <> TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 0 @>

[<Fact>]
let ``runTick under pressure fires at the floor boundary`` () =
    // idle 2min == floor → fires (well below the 30min base).
    let deps, shutdownCalls, logs = makePressureDeps 2.0 (ref true) (Some 2)
    test <@ runTick deps (FireLatch.create ()) = TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 1 @>
    test <@ logs |> Seq.exists (fun m -> m.Contains "memory pressure shortened") @>

[<Fact>]
let ``the shutdown is handed the window the exit fired on`` () =
    // FSHW-87: the daemon leaves this as its reason, so the next cold start can tell an
    // exit memory pressure brought forward from one at the full window.
    let firedOn (idleMinutes: float) (pressure: bool) (floor: int option) =
        let deps, _, _ = makePressureDeps idleMinutes (ref pressure) floor
        let handed = ref None

        let deps =
            { deps with
                Shutdown = fun window -> handed.Value <- Some window }

        test <@ runTick deps (FireLatch.create ()) = TickOutcome.Fired @>
        handed.Value

    let shortened =
        DaemonStop.PressureShortening.tryCreate 30 2
        |> Option.map DaemonStop.IdleExitWindow.PressureShortened

    test <@ firedOn 2.0 true (Some 2) = shortened @>
    // Pressure with no floor, or no pressure, waits the whole window.
    test <@ firedOn 31.0 true None = Some DaemonStop.IdleExitWindow.Full @>
    test <@ firedOn 31.0 false (Some 2) = Some DaemonStop.IdleExitWindow.Full @>
    // A floor no shorter than the window shortens nothing.
    test <@ firedOn 31.0 true (Some 45) = Some DaemonStop.IdleExitWindow.Full @>

[<Fact>]
let ``a pressure shortening must shorten a positive window`` () =
    test
        <@
            (DaemonStop.PressureShortening.tryCreate 30 2
             |> Option.map DaemonStop.PressureShortening.forward) = Some(TimeSpan.FromMinutes 28.0)
        @>

    test <@ DaemonStop.PressureShortening.tryCreate 2 2 = None @>
    test <@ DaemonStop.PressureShortening.tryCreate 30 0 = None @>

[<Fact>]
let ``the idle-exit line names the memory-pressure reading it acted on`` () =
    // AUTOMATION-1391. The exit line said "memory pressure shortened the window" and
    // never which reading it acted on: the kernel's level, or the GC's mark where the
    // kernel gives none.
    let fire reading =
        let deps, _, logs = makePressureDeps 2.0 (ref true) (Some 2)

        let deps =
            { deps with
                Pressure = fun () -> reading }

        test <@ runTick deps (FireLatch.create ()) = TickOutcome.Fired @>
        logs |> Seq.find (fun m -> m.Contains "shutting down")

    test <@ (fire (PressureReading.KernelLevel 4)).Contains "kernel memory-pressure level 4 (critical)" @>
    test <@ (fire (PressureReading.KernelLevel 2)).Contains "kernel memory-pressure level 2 (warning)" @>
    test <@ (fire (PressureReading.GcHighLoad true)).Contains "GC high-memory-load mark crossed" @>

[<Fact>]
let ``pressure is read from the kernel level where there is one, else the GC mark`` () =
    test <@ PressureReading.isPressure (PressureReading.KernelLevel 1) = false @>
    test <@ PressureReading.isPressure (PressureReading.KernelLevel 2) @>
    test <@ PressureReading.isPressure (PressureReading.KernelLevel 4) @>
    test <@ PressureReading.isPressure (PressureReading.GcHighLoad true) @>
    test <@ PressureReading.isPressure (PressureReading.GcHighLoad false) = false @>

    let unread () : bool =
        failwith "the GC mark is not read when the kernel answers"

    test <@ pressureReadingFrom (Some 4) unread = PressureReading.KernelLevel 4 @>
    test <@ pressureReadingFrom None (fun () -> true) = PressureReading.GcHighLoad true @>
    // The live read answers one of the two, whichever this host gives.
    test <@ PressureReading.describe (readPressure ()) <> "" @>

[<Fact>]
let ``every kernel level is named, including one the kernel does not document`` () =
    test <@ PressureReading.describe (PressureReading.KernelLevel 1) = "kernel memory-pressure level 1 (normal)" @>

    test
        <@ PressureReading.describe (PressureReading.KernelLevel 3) = "kernel memory-pressure level 3 (unrecognised)" @>

    test <@ (PressureReading.describe (PressureReading.GcHighLoad false)).Contains "not crossed" @>

[<Fact>]
let ``runTick re-evaluates pressure each tick - subsiding restores the full window`` () =
    // idle 2min, floor 2min: with pressure OFF the 30min base applies and nothing
    // fires; when pressure rises the window drops to the floor and the SAME idle
    // fires. Pressure is a live read, not latched.
    let pressure = ref false
    let deps, shutdownCalls, _ = makePressureDeps 2.0 pressure (Some 2)
    let latch = FireLatch.create ()

    test <@ runTick deps latch <> TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 0 @>

    pressure.Value <- true
    test <@ runTick deps latch = TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 1 @>

[<Fact>]
let ``runTick with floor disabled ignores pressure`` () =
    // Floor None, idle 2min, under pressure → still uses the 30min base → defer.
    let deps, shutdownCalls, _ = makePressureDeps 2.0 (ref true) None
    test <@ runTick deps (FireLatch.create ()) <> TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 0 @>

// Within the window, inhibited past it, and eligible past it: a latch that has
// already fired wins in every case, and the eligible case loses its atomic claim
// deterministically instead of only under a thread race.
[<Theory>]
[<InlineData(10.0, false)>]
[<InlineData(31.0, true)>]
[<InlineData(31.0, false)>]
let ``runTick preserves an already fired latch for every eligibility state`` (idleMin: float, busy: bool) =
    let deps, shutdownCalls, _ = makeDeps idleMin busy
    let latch = FireLatch.create ()
    test <@ FireLatch.tryFire latch @>
    test <@ runTick deps latch = TickOutcome.AlreadyFired @>
    test <@ shutdownCalls.Value = 0 @>

[<Fact>]
let ``runTick fires shutdown at most once across concurrent ticks`` () =
    let deps, shutdownCalls, _ = makeDeps 31.0 false
    let latch = FireLatch.create ()

    // Pins the atomic latch: a non-atomic one fired 7x in 41ms under this hammer.
    Parallel.For(0, 5_000, fun _ -> runTick deps latch |> ignore) |> ignore

    test <@ shutdownCalls.Value = 1 @>

[<Fact>]
let ``runTick swallows a throwing shutdown without escaping`` () =
    let logs = ResizeArray<string>()
    let now = DateTime(2026, 6, 7, 12, 0, 0, DateTimeKind.Utc)

    let deps: IdleExitDeps =
        { Window = IdleWindow.Fixed(minutes 30)
          RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "not under test"
          Source = ThresholdSource.Auto
          PressureFloorMin = Some(minutes 2)
          Pressure = fun () -> PressureReading.GcHighLoad false
          Now = fun () -> now
          Inhibitors = fun () -> []
          LastActivityAt = fun () -> now.AddMinutes(-31.0)
          Shutdown = fun _ -> failwith "boom"
          Log = fun msg -> logs.Add msg }

    let latch = FireLatch.create ()

    let outcome = runTick deps latch

    test <@ outcome = TickOutcome.TickFailed "boom" @>
    test <@ logs |> Seq.exists (fun m -> m.Contains "tick failed") @>

// --- createTimer ---

[<Fact>]
let ``createTimer logs the enable line and is disposable`` () =
    let logs = ResizeArray<string>()
    let now = DateTime(2026, 6, 7, 12, 0, 0, DateTimeKind.Utc)

    let deps: IdleExitDeps =
        { Window = IdleWindow.Fixed(minutes 30)
          RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "not under test"
          Source = ThresholdSource.Auto
          PressureFloorMin = Some(minutes 2)
          Pressure = fun () -> PressureReading.GcHighLoad false
          // Activity is "now" so the timer never fires within the test window.
          Now = fun () -> now
          Inhibitors = fun () -> []
          LastActivityAt = fun () -> now
          Shutdown = ignore
          Log = fun msg -> lock logs (fun () -> logs.Add msg) }

    use timer = createTimer deps

    test <@ logs |> Seq.exists (fun m -> m.Contains "[idle-exit] enabled") @>
    ignore timer

[<Fact>]
let ``the enable line names where its window came from`` () =
    let logs = ResizeArray<string>()
    let now = DateTime(2026, 6, 7, 12, 0, 0, DateTimeKind.Utc)

    let deps: IdleExitDeps =
        { Window = IdleWindow.Fixed(minutes 240)
          RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "not under test"
          Source = ThresholdSource.Environment
          PressureFloorMin = None
          Pressure = fun () -> PressureReading.GcHighLoad false
          Now = fun () -> now
          Inhibitors = fun () -> []
          LastActivityAt = fun () -> now
          Shutdown = ignore
          Log = fun msg -> lock logs (fun () -> logs.Add msg) }

    use timer = createTimer deps

    let enable = logs |> Seq.find (fun m -> m.StartsWith "[idle-exit] enabled")
    test <@ enable.Contains "240min" @>
    test <@ enable.Contains "FSHW_IDLE_EXIT_MIN" @>
    ignore timer

// --- a scan in flight is not idleness ---
//
// The confirmed failure: a cold `fshw check` was more than two minutes into FCS
// analysis when the memory-pressure floor (2min) elapsed. Nothing else was in
// flight — no plugin mailbox, no bracketed verdict wait — so the scheduler read
// the daemon as idle and shut it down mid-scan, and the caller exited 2 with no
// verdict. These tests drive the SAME scheduler over a real `ScanLeases`.

let private makeScanDeps (leases: ScanActivity.ScanLeases) (idleMinutes: float) =
    let shutdownCalls = ref 0
    let logs = ResizeArray<string>()
    let now = DateTime(2026, 6, 7, 12, 0, 0, DateTimeKind.Utc)

    let deps: IdleExitDeps =
        { Window = IdleWindow.Fixed(minutes 30)
          RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "not under test"
          Source = ThresholdSource.Auto
          PressureFloorMin = Some(minutes 2)
          // Pressure ON: this is the shortened-window case that actually fired.
          Pressure = fun () -> PressureReading.KernelLevel 2
          Now = fun () -> now
          Inhibitors = fun () -> idleInhibitors false 0 (ScanActivity.ScanLeases.inFlight leases)
          LastActivityAt = fun () -> now.AddMinutes(-idleMinutes)
          Shutdown = fun _ -> Interlocked.Increment(shutdownCalls) |> ignore
          Log = fun msg -> lock logs (fun () -> logs.Add msg) }

    deps, shutdownCalls, logs

[<Fact>]
let ``idle timer firing during a cold scan does not exit, and says why`` () =
    let leases = ScanActivity.ScanLeases.create ()
    // 11 minutes idle by the last-activity clock, far past the 2min pressure floor.
    let deps, shutdownCalls, logs = makeScanDeps leases 11.0
    let latch = FireLatch.create ()

    use _lease = ScanActivity.ScanLeases.acquire leases ScanActivity.ScanKind.Cold

    let outcome = runTick deps latch

    test <@ outcome = TickOutcome.Inhibited [ IdleInhibitor.ScanInFlight ScanActivity.ScanKind.Cold ] @>
    test <@ shutdownCalls.Value = 0 @>
    test <@ FireLatch.hasFired latch = false @>
    // The audit trail the incident could not produce: the window elapsed and the
    // daemon stayed up, naming the work that held it.
    test <@ logs |> Seq.exists (fun m -> m.Contains "window elapsed but work is in flight") @>
    test <@ logs |> Seq.exists (fun m -> m.Contains "cold scan is in flight") @>

[<Fact>]
let ``the daemon becomes idle-exit eligible once the scan releases its lease`` () =
    // The other half of the invariant: inhibiting must not become pinning. A
    // genuinely quiescent daemon still sheds itself under the pressure floor.
    let leases = ScanActivity.ScanLeases.create ()
    let deps, shutdownCalls, _ = makeScanDeps leases 11.0
    let latch = FireLatch.create ()
    let lease = ScanActivity.ScanLeases.acquire leases ScanActivity.ScanKind.Cold

    test <@ runTick deps latch <> TickOutcome.Fired @>

    lease.Dispose()

    test <@ runTick deps latch = TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 1 @>

[<Fact>]
let ``a forced scan inhibits idle-exit exactly as a cold one does`` () =
    let leases = ScanActivity.ScanLeases.create ()
    let deps, shutdownCalls, _ = makeScanDeps leases 11.0

    use _lease = ScanActivity.ScanLeases.acquire leases ScanActivity.ScanKind.Forced

    test
        <@
            runTick deps (FireLatch.create ()) = TickOutcome.Inhibited
                [ IdleInhibitor.ScanInFlight ScanActivity.ScanKind.Forced ]
        @>

    test <@ shutdownCalls.Value = 0 @>

[<Fact(Timeout = 30000)>]
let ``a tick in flight when the timer is disposed shuts down before the daemon's source is disposed`` () =
    let now = DateTime(2026, 6, 7, 12, 0, 0, DateTimeKind.Utc)

    let seen =
        TestHelpers.cancelAcrossTeardown (fun hold shutdown ->
            createTimerWith
                (TimeSpan.FromMilliseconds 100.0)
                { Window = IdleWindow.Fixed(minutes 1)
                  RestartSelection = fun () -> Restart.Selection.WouldRunFullSuite "not under test"
                  Source = ThresholdSource.Auto
                  PressureFloorMin = None
                  Pressure = fun () -> PressureReading.GcHighLoad false
                  Now = fun () -> now
                  Inhibitors =
                    fun () ->
                        hold ()
                        []
                  LastActivityAt = fun () -> now - TimeSpan.FromHours 1.0
                  Shutdown = fun _ -> shutdown ()
                  Log = ignore })

    test <@ seen = None @>

// --- the pressure signal: the kernel's level on macOS, the GC's mark elsewhere ---
//
// AUTOMATION-1309. On macOS `GC.GetGCMemoryInfo()` reports MemoryLoadBytes = 0 while
// the box thrashes (kernel pressure level 2, 84 MB free), so a GC-only signal never
// reported pressure there and the 2-min idle exit never fired. The kernel's
// `kern.memorystatus_vm_pressure_level` (1 normal, 2 warning, 4 critical) is the
// macOS reading; the GC's high-load mark stays the signal where there is no kernel
// level (Linux, Windows).

[<Fact>]
let ``kernel pressure level 2 is pressure even when the GC reports none`` () =
    test <@ pressureFrom (Some 2) (fun () -> false) @>

[<Fact>]
let ``kernel pressure level 4 (critical) is pressure`` () =
    test <@ pressureFrom (Some 4) (fun () -> false) @>

[<Fact>]
let ``kernel pressure level 1 is no pressure`` () =
    // POSITIVE CONTROL for the two above: a normal kernel level must read as no
    // pressure, so they cannot pass by any `Some` reading as pressure.
    test <@ not (pressureFrom (Some 1) (fun () -> false)) @>

[<Fact>]
let ``a kernel level is authoritative over the GC's mark`` () =
    // Where the kernel answers, its answer decides; the GC's mark is not consulted.
    let mutable gcAsked = false

    let gc () =
        gcAsked <- true
        true

    test <@ not (pressureFrom (Some 1) gc) @>
    test <@ not gcAsked @>

[<Fact>]
let ``without a kernel level the GC's high-load mark decides`` () =
    test <@ pressureFrom None (fun () -> true) @>
    test <@ not (pressureFrom None (fun () -> false)) @>

[<Fact>]
let ``the kernel pressure level is read on macOS and only there`` () =
    match readKernelPressureLevel (), OperatingSystem.IsMacOS() with
    | Some level, true -> test <@ level = 1 || level = 2 || level = 4 @>
    | None, false -> ()
    | reading, isMac -> failwith $"kernel level %A{reading} on isMacOS=%b{isMac}"

[<Fact>]
let ``off macOS the kernel probe is never run`` () =
    let mutable probed = false

    let probe () =
        probed <- true
        Some 4

    test <@ kernelPressureLevelOn false probe = None @>
    test <@ not probed @>
    test <@ kernelPressureLevelOn true probe = Some 4 @>

[<Fact>]
let ``a sysctl answer is a level only when the call succeeded with four bytes`` () =
    let four, eight = 4un, 8un
    test <@ decodeInt32Sysctl 0 four 2 = Some 2 @>
    test <@ decodeInt32Sysctl -1 four 2 = None @>
    test <@ decodeInt32Sysctl 0 eight 2 = None @>

[<Fact>]
let ``one sysctl reader serves every integer sysctl: the memory level headroom reports is a percentage`` () =
    if OperatingSystem.IsMacOS() then
        match readSysctlInt32 "kern.memorystatus_level" with
        | Some level -> test <@ level >= 0 && level <= 100 @>
        | None -> failwith "kern.memorystatus_level did not answer on macOS"

        test <@ readSysctlInt32 "fshw.no.such.sysctl" = None @>

[<Fact>]
let ``the GC's high-load mark is pressure at or above it, never against a zero mark`` () =
    test <@ gcPressureFrom 100L 100L @>
    test <@ gcPressureFrom 100L 150L @>
    test <@ not (gcPressureFrom 100L 99L) @>
    // Some hosts report a zero threshold; that is no reading, not constant pressure.
    test <@ not (gcPressureFrom 0L 0L) @>

[<Fact>]
let ``the live GC reading is the pure decision over the GC's own numbers`` () =
    // On macOS the daemon no longer consults this reading, so nothing else exercises
    // it there; it is still the signal on Linux and Windows. GC numbers change only
    // when a collection completes, so bracket the read and compare only when no
    // collection landed in between.
    let before = GC.GetGCMemoryInfo()
    let live = readGcPressure ()
    let after = GC.GetGCMemoryInfo()

    if before.Index <> after.Index then
        Assert.Skip "a GC completed during the read; the comparison would be meaningless"

    let expected =
        gcPressureFrom before.HighMemoryLoadThresholdBytes before.MemoryLoadBytes

    test <@ live = expected @>

// --- AUTO chosen by the restart selection (AUTOMATION-1623, ADR-069) ---
//
// A /.workspaces/ checkout with no `idleExitMin` exits after 5 minutes when a restarted
// daemon's first check would select its tests correctly, and keeps the 30-minute window when
// it would run the full suite instead. Measured on intelligence: a fresh daemon in a workspace
// with a usable checkout baseline answered a 14,730-test edit in 372 s against a resident
// daemon's 368-369 s, while one without ran all 20,856 tests (461-651 s).

let private autoDeps (idleMinutes: float) (selection: Restart.Selection ref) (pressure: bool) =
    let shutdownCalls = ref 0
    let logs = ResizeArray<string>()
    let now = DateTime(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc)

    let deps: IdleExitDeps =
        { Window = IdleWindow.AutoByRestartSelection
          RestartSelection = fun () -> selection.Value
          Source = ThresholdSource.Auto
          PressureFloorMin = Some(minutes 2)
          Pressure = fun () -> PressureReading.KernelLevel(if pressure then 2 else 1)
          Now = fun () -> now
          Inhibitors = fun () -> []
          LastActivityAt = fun () -> now.AddMinutes(-idleMinutes)
          Shutdown = fun _ -> Interlocked.Increment(shutdownCalls) |> ignore
          Log = fun msg -> lock logs (fun () -> logs.Add msg) }

    deps, shutdownCalls, logs

[<Fact>]
let ``AUTO's window is 5 minutes when a restart selects correctly and 30 when it would run the full suite`` () =
    test <@ autoWindowFor (Restart.Selection.SelectsCorrectly "sha256:t") = minutes 5 @>
    test <@ autoWindowFor (Restart.Selection.WouldRunFullSuite "no checkout baseline") = minutes 30 @>
    // A restart that rebuilds from the box's retained tree selects too (AUTOMATION-1793 step 2b).
    test <@ autoWindowFor (Restart.Selection.RebuildsFromBox("sha256:t", 2, 0)) = minutes 5 @>

[<Fact>]
let ``AUTO exits after 5 idle minutes when a restart would select its tests correctly`` () =
    let deps, shutdownCalls, logs =
        autoDeps 6.0 (ref (Restart.Selection.SelectsCorrectly "sha256:t")) false

    test <@ runTick deps (FireLatch.create ()) = TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 1 @>

    test
        <@
            logs
            |> Seq.exists (fun l -> l.Contains "idle for 5min" && l.Contains "sha256:t")
        @>

[<Fact>]
let ``AUTO exits after 5 idle minutes when a restart would rebuild from the box, and says from which tree`` () =
    let deps, shutdownCalls, logs =
        autoDeps 6.0 (ref (Restart.Selection.RebuildsFromBox("sha256:box", 4, 1))) false

    test <@ runTick deps (FireLatch.create ()) = TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 1 @>

    test
        <@
            logs
            |> Seq.exists (fun l ->
                l.Contains "a restart is PREDICTED to rebuild its index from the box's retained tree sha256:box"
                && l.Contains
                    "predicted only: the restart itself still checks that its project model compiles each recorded file there"
                && l.Contains "4 path(s) differing, 1 non-source")
        @>

[<Fact>]
let ``AUTO keeps the 30-minute window when a restart would run the full suite`` () =
    let selection =
        ref (Restart.Selection.WouldRunFullSuite "no test-baseline record for that tree")

    let early, earlyCalls, _ = autoDeps 6.0 selection false

    test
        <@
            runTick early (FireLatch.create ()) = TickOutcome.WithinWindow(
                TimeSpan.FromMinutes 6.0,
                TimeSpan.FromMinutes 30.0
            )
        @>

    test <@ earlyCalls.Value = 0 @>

    let late, lateCalls, logs = autoDeps 31.0 selection false
    test <@ runTick late (FireLatch.create ()) = TickOutcome.Fired @>
    test <@ lateCalls.Value = 1 @>
    test <@ logs |> Seq.exists (fun l -> l.Contains "no test-baseline record for that tree") @>

[<Fact>]
let ``AUTO reads the selection on every tick, so a stale SelectsCorrectly does not survive a re-seal`` () =
    // The index re-sealed at another tree after the publication said "selects correctly": the
    // plugin republishes WouldRunFullSuite, and the very next tick must use 30, not 5.
    let selection = ref (Restart.Selection.SelectsCorrectly "sha256:t")
    let deps, shutdownCalls, _ = autoDeps 6.0 selection false

    selection.Value <-
        Restart.Selection.WouldRunFullSuite "the index is sealed at sha256:u, not at the baseline's tree sha256:t"

    test
        <@
            runTick deps (FireLatch.create ()) = TickOutcome.WithinWindow(
                TimeSpan.FromMinutes 6.0,
                TimeSpan.FromMinutes 30.0
            )
        @>

    test <@ shutdownCalls.Value = 0 @>

[<Fact>]
let ``memory pressure still shortens AUTO's restart-selected window to the floor`` () =
    let deps, shutdownCalls, _ =
        autoDeps 3.0 (ref (Restart.Selection.SelectsCorrectly "sha256:t")) true

    test <@ runTick deps (FireLatch.create ()) = TickOutcome.Fired @>
    test <@ shutdownCalls.Value = 1 @>

[<Fact>]
let ``a fixed window ignores the restart selection`` () =
    let deps, _, _ =
        autoDeps 6.0 (ref (Restart.Selection.SelectsCorrectly "sha256:t")) false

    let fixedDeps =
        { deps with
            Window = IdleWindow.Fixed(minutes 30) }

    test
        <@
            runTick fixedDeps (FireLatch.create ()) = TickOutcome.WithinWindow(
                TimeSpan.FromMinutes 6.0,
                TimeSpan.FromMinutes 30.0
            )
        @>

[<Fact>]
let ``the default checkout stays exempt from AUTO whatever a restart would select`` () =
    // resolveIdleExit never consults the selection: the default checkout gets no window at all.
    test <@ (resolveIdleExit noEnv IdleExitConfig.Absent "/dev/repo").ThresholdMin = None @>

[<Fact>]
let ``FSHW_IDLE_EXIT_MIN wins over the restart-selected AUTO window`` () =
    test
        <@
            (resolveIdleExit (envOf "60") IdleExitConfig.Absent "/dev/repo/.workspaces/x").ThresholdMin = Some(
                IdleWindow.Fixed(minutes 60)
            )
        @>

    test <@ (resolveIdleExit (envOf "0") IdleExitConfig.Absent "/dev/repo/.workspaces/x").ThresholdMin = None @>

[<Fact>]
let ``the enable line names both AUTO windows and what chooses between them`` () =
    let deps, _, logs =
        autoDeps 0.0 (ref (Restart.Selection.SelectsCorrectly "sha256:t")) false

    use _timer = createTimerWith (TimeSpan.FromHours 1.0) deps
    let line = logs |> Seq.find (fun l -> l.Contains "[idle-exit] enabled")
    test <@ line.Contains "30min" && line.Contains "5min" @>

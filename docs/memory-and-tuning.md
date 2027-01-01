# Memory & tuning

The FsHotWatch daemon keeps `FSharpChecker` and its FCS caches warm — that's
what makes re-checks fast, but it also means an idle daemon holds a large warm
working set (mostly FCS-rooted native memory), on the order of ~2.8–3.1 GB. The
defaults below keep that under control; you usually don't need to touch them.

## Advanced config keys

All optional, set in `.fshw.json`:

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `idleExitMin` | `int \| false` | *auto* | Minutes of idleness after which the daemon shuts down to reclaim memory. See [Idle exit](#idle-exit). Overridden per daemon by `FSHW_IDLE_EXIT_MIN`. |
| `pressureIdleFloorMin` | `int \| false` | `2` | Under memory pressure, shorten an already-eligible idle-exit window to this many minutes. See [Pressure-shortened idle exit](#pressure-shortened-idle-exit). |
| `fsEventsLatencyMs` | `int` | `250` | macOS only: the FSEvents coalescing window in milliseconds. Higher = more event coalescing and lower `fseventsd` load per change, at the cost of slightly higher change-to-rebuild latency. `0` disables coalescing; ignored off macOS. |
| `checker.cacheSizeFactor` | `int` | `100` | Scales the FCS TransparentCompiler caches (FCS's own default is 100; FsAutoComplete uses 10). The factor sets how many ENTRIES are kept, not bytes: a smaller factor holds less memory and re-typechecks more. It does not bound the per-file type-checks of the files being checked: the daemon keeps every current one, because a project whose upstream files' type-checks were released while downstream ones were kept reports its own types as incompatible with themselves. Must be a positive integer. The daemon logs the effective value at startup as `[config] checker: cacheSizeFactor=N`. |
| `checker.maxConcurrentChecks` | `int` | *processor count* | How many files the daemon type-checks at once. Lower it to leave processors for work running beside the daemon, such as a test suite, without shrinking every other processor-sized pool the way `DOTNET_PROCESSOR_COUNT` does. Must be a positive integer; anything else refuses the config. A repository host's sessions share one bound, taken from the worktree the host was launched from. The daemon logs the bound in effect at startup as `[config] checker: maxConcurrentChecks=N`. See [Bounded checks](#bounded-checks). |
| `timeoutSec` | `int` | — | Global default per-task timeout in seconds, used when a task has no per-entry override. See [Per-task timeouts](#per-task-timeouts). |

## Garbage collection

Keeping FCS warm produces a large amount of collectable managed churn on top of
the live working set. To stop that churn from accumulating, the CLI ships with
`System.GC.ConserveMemory=9` baked into its `runtimeconfig.json`. In benchmarks
this cut the daemon's steady footprint by ~25–40% with no measurable impact on
scan speed or diagnostics.

To override it for a single daemon process, set `DOTNET_GCConserveMemory`
(`0` = no conservation, `9` = most aggressive); the environment variable takes
precedence over the baked-in default.

The CLI also runs **Server GC with DATAS** (`System.GC.Server=true`,
`System.GC.DynamicAdaptationMode=1`). DATAS sizes the number of GC heaps and the
allocation budget to the live data, starting from one heap, so an idle daemon stays
small and a cold scan does not spend most of its time paused. On a ~2,200-file
solution it cut the scan's GC pause from ~65% to ~25% and the scan time by half or
more ([ADR-038](adr-038-checks-are-bounded-snapshots-shared-gc-adapts.md)). Override it
per process with `DOTNET_gcServer=0` or `DOTNET_GCDynamicAdaptationMode=0`.

## Bounded checks

The daemon type-checks at most as many files at once as the machine has processors
(`checker.maxConcurrentChecks` sets another bound), and the project snapshots a check
needs are built once per project and shared by every check of it. A scan logs both, e.g.
`Check concurrency peak 12 of 12; project snapshots built so far: 24`. A snapshot count
near the number of files, rather than the number of projects, means sharing broke.

## Bounded live results: `FSHW_LIVE_RESULTS`

A check's result (its parse and check results) stays in memory until every plugin that
reads checked files (lint, analyzers, test-prune) has processed it. The daemon lets its
plugins hold at most twice as many results as the machine has processors (ADR-054). A
check whose result would go past that waits for the plugins to catch up before it
publishes, and the scan starts no further check meanwhile. So when the plugins are
slower than the checks, a scan goes at their pace instead of queueing a result per file.

`FSHW_LIVE_RESULTS` in a daemon's environment sets the bound for that daemon: a positive
integer. Anything else is ignored with a `[live-results]` warning. For a repository host's
sessions it is the host's environment. `fshw status --repository -a` reports each
session's `liveResults`: the bound, the results held now and at most, and how long a
check waited for a place.

## Check memory: `FSHW_CHECK_MEMORY_GB`

The checker keeps the type-check of every file it has checked, so a cold scan's memory grows with
the repository. When a check is about to start and the managed heap (`heap` in the watchdog heartbeat) is above the bound (three
eighths of the memory the GC may use, at most 12 GB), the daemon holds back new checks, lets the
running ones finish, releases what the checker keeps, collects, and goes on. The files after the pause compute again what they need of the files before them, so a
scan that pauses takes longer. The log says so twice, as `CHECK MEMORY`: the heap that caused the
pause, then the heap after it and the size the next pause waits for.

That next limit is the bound, or a quarter above what the release left when that is higher. When the
heap is over the limit again before half as many checks have run as came between the last two releases,
the files being checked need that much: the limit goes up by a quarter, once, and the log says so. The
next time the heap passes it, the checker's state is released however few checks have run.

**Growth outside the GC is not covered.** It is in the process footprint and not in the heap, a release
would free none of it, and it causes no pause. The [memory cap](#memory-cap) is what stops a daemon that
grows there.

`FSHW_CHECK_MEMORY_GB` in a daemon's environment sets the bound for that daemon, in GB (`8`, `1.5`).
Anything that is not a positive number is ignored with a `[check-memory]` warning. The sessions of a
repository host have no such bound: they share one checker, and one session's release would drop what
the others' running checks use.

## Heap valve

The watchdog heartbeat in `.fshw/logs/daemon.log` reports the GC pause, process footprint,
heap, GC committed memory, collections and thread count every 30 s. If the heap grows past a quarter of the memory the GC may use
and no gen2 collection has run for two minutes, the watchdog forces one compacting
collection and logs `HEAP VALVE FIRED`, and `fshw status` warns `HEAP VALVE: fired N
time(s)`. It fires at most once per two minutes. It is a backstop: if you see it, the
daemon's allocation has regressed; please report it with the heartbeat lines around it.

The exception is a firing that reclaims under a tenth of the heap. That measures the
live set itself above the threshold (a large solution's warm checker can hold more than a
quarter of a small host's memory), and forcing the same collection again would reclaim
nothing. The log line says so, and the valve then holds until the heap passes 1.25× what
that firing left. A later firing that reclaims real garbage restores the plain threshold.

## Footprint valve

`heap` in the heartbeat is the heap as the last collection left it. The process can be much
larger: Server GC keeps the regions a collection empties, and gives one back only after about
20 more collections, at about 170 MB/s. `footprint` (what the operating system charges the
process) and `gc committed` show that memory. The two GC figures date from the last collection, so
`footprint` above `gc committed` is memory outside the GC, or memory allocated since.

When the footprint passes half the memory the GC may use (16 GB on a 32 GB machine) while the
heap is under half the footprint, the watchdog logs `FOOTPRINT VALVE FIRED`, runs one
compacting collection and then enough short ones for the runtime to release the empty regions.
Two minutes later it logs the result: `memory freed`; that the daemon allocated the memory
again, in which case it fires again; or that the memory is outside the GC, where only
`fshw stop` frees it, in which case it holds until the footprint grows by a quarter
([decision](decisions/2026-12-22-FSHW-132.md)).

The `FIRED` line gives the figures twice: as they stood before the valve collected, and read
together right after its first collection. In the second set, footprint less `gc committed` is the
memory outside the GC.

## Memory cap

A footprint above all the memory the GC may use (32 GB on a 32 GB machine, a container's limit when
that is lower) fires the footprint valve whatever the heap's share. If the footprint is still above
that cap when the valve reads its result, the daemon logs `MEMORY CAP` with its footprint, heap,
`gc committed` and the cap, and stops, busy or not. A `check` waiting on it ends with exit 2 and an
`incomplete` verdict naming the cause, and the next `fshw` command starts a fresh daemon
([decision](decisions/2026-12-23-FSHW-147.md)).

## Idle exit

A daemon can shut itself down after a configurable idle period to reclaim its
warm working set. This is transparent to anyone using the CLI: the next `fshw`
command auto-starts a fresh daemon, and the file-backed check cache survives
restarts, so the next `fshw check` pays only one auto-start plus a
mostly-cache-hit scan. The daemon only exits when it has been idle — no file
events, no running plugin work — for the full window; if work is in flight at
the threshold, it defers to a later check.

This matters most when you run **more than one daemon at a time** — one per
checkout when you keep several working copies of the same repo (git worktrees,
[jj](https://jj-vcs.github.io/) workspaces, or just separate clones). Idle
checkouts can otherwise waste several gigabytes between bursts of work.

Configure it with `idleExitMin`:

- **Key absent → AUTO mode.** Enabled **if and only if** the repo root path contains a `/.workspaces/` segment (the convention for secondary checkouts in this ecosystem). A primary/default checkout's daemon never auto-quits. The window follows what a restart would cost ([ADR-069](adr-069-auto-idle-exit-follows-what-a-restart-would-select.md)): **5 minutes** while a restarted daemon's first check would select its tests correctly (the test plugin finds this checkout's full pass to diff from), **30 minutes** while it would run the full suite instead. The test plugin publishes which in `.fshw/restart-selection`, and idle exit re-reads it on every check.
- **`0` or `false` → disabled everywhere** (explicit opt-out, overrides AUTO).
- **Positive integer `N` → enabled with an `N`-minute threshold regardless of path** (explicit opt-in, even for a primary checkout).

```jsonc
// AUTO (the default): omit the key. Auto-on only for /.workspaces/ checkouts:
// 5min while a restart would select its tests correctly, else 30min.
{}
```

```jsonc
// Explicit opt-in: quit after 15 minutes idle, in ANY checkout.
{ "idleExitMin": 15 }
```

```jsonc
// Explicit opt-out: never auto-quit, even in a /.workspaces/ checkout.
{ "idleExitMin": false }
```

### One workspace's window: `FSHW_IDLE_EXIT_MIN`

`.fshw.json` is shared by every checkout, and editing it stops every running daemon
("config changed, stopping"). To change the window of **one** daemon, start it with
`FSHW_IDLE_EXIT_MIN` in its environment. It takes the `idleExitMin` values (a positive
integer is minutes; `0`, a negative integer, `false` or `true` disables) and beats the
file's value, AUTO included. Unset or blank, the file decides; any other value is
ignored with a warning in the daemon log. The variable is read once, when the daemon
starts, so setting it restarts nothing — and a daemon that is already running keeps the
window it started with (`fshw stop` first). For a session of a repository host it is
read from the host's environment.

```sh
# Keep this workspace's daemon up between bursts of work, whatever .fshw.json says.
FSHW_IDLE_EXIT_MIN=0 fshw check
```

A window set this way (a positive number of minutes) also keeps the daemon that `test-rerun`,
`rerun` or `format` had to start: the verb leaves it running, so the next `check` starts warm,
and the window ends it, or the pressure floor sooner on a machine short of memory. Without the
variable, or with one that disables idle-exit, those verbs stop the daemon they started before
they return, whatever `idleExitMin` says. `confirm` (without `--keep-daemon`) and
`invalidate` always stop theirs, and a worktree attached to a repository host is always detached.

The daemon log's `[idle-exit] enabled:` line names where its window came from
(`AUTO`, `.fshw.json idleExitMin` or `FSHW_IDLE_EXIT_MIN`); an override that disables
idle-exit logs `[idle-exit] disabled by FSHW_IDLE_EXIT_MIN`.

## One workspace's check-result cache: `FSHW_CHECK_CACHE`

The check-result cache costs about 250 KB per file beyond what the checker keeps, so
`.fshw.json`'s `"cache": { "scope": "default-workspace" }` keeps it to the jj default
workspace (or git main checkout) and out of short-lived task workspaces. A secondary
workspace that does long-lived, repeated work, a merge-queue checkout for example, then
runs with none. `"scope": "all"` would give the cache to every checkout, and editing the
shared file stops every daemon of the repository.

To decide for **one** daemon, start it with `FSHW_CHECK_CACHE` in its environment:

| Value | Effect |
|-------|--------|
| `on`, `true`, `1` | Run the configured cache (its `maxEntries`, `include`, `exclude`) in this checkout, whatever `scope` says. With no cache in `.fshw.json`, run the default in-memory cache. |
| `off`, `false`, `0` | Run no check-result cache. |
| unset or blank | `.fshw.json` decides. |
| anything else | Ignored with a warning in the daemon log; `.fshw.json` decides. |

Values are case-insensitive. `--no-cache` on the command line beats the variable. It is
read once, when the daemon starts, so setting it restarts nothing. A daemon that is
already running keeps the cache it started with, so run `fshw stop` first. For a session
of a repository host it is read from the host's environment.

```sh
# Give this (secondary) workspace's daemon the cache the shared config reserves for the default one.
FSHW_CHECK_CACHE=on fshw check
```

The daemon's startup `check-result cache:` line names the variable when it decided, e.g.
`check-result cache: in-memory, sized to the working set (every file it caches) —
FSHW_CHECK_CACHE=on in this daemon's environment overrides cache.scope
"default-workspace"; this checkout is a secondary jj workspace …`. Each record in
`.fshw/scan-metrics.jsonl` carries `checkCache: "on" | "off"`, so `cacheHits: 0,
cacheMisses: 0` can be read as "no cache" or "nothing looked up".

### The references key in shadow: `cache.referencesKey`

`"cache": { …, "referencesKey": "shadow" }` runs a second check-result key beside the
first, in shadow only (AUTOMATION-1816). The references key names a file by its bytes,
options and toolchain and only the files its last stored check resolved symbols in, so an
edit to an early file that a later file never references would not re-check it. In
shadow it never serves: every file is checked cold as before. For each miss it would have
served, the scan's `scan-metrics.jsonl` record says, under `referencesShadow`, whether the
verdict it would have served (recorded with the stored entry in
`.fshw/cache/alternative-keys/`) agrees with the cold check's, and names the file and
checks of every disagreement. Its memory is the cold verdicts it holds from each check to
the next settle, 736 bytes a file, reported as `heldBytesPeak`. `"off"` is the default;
any other value fails the load.

## Pressure-shortened idle exit

[Idle exit](#idle-exit) reclaims memory from daemons that have gone *quiet*, but
on its default schedule (30 min for secondary checkouts). When the machine is
under genuine memory pressure, waiting the full window is too slow — you want
idle daemons gone *now*. Memory pressure therefore feeds into idle exit as an
input: while the machine is tight, an already-eligible daemon's idle window is
shortened to `min(idleExitMin, pressureIdleFloorMin)`, so a 30-min daemon quits
after just 2 min of idleness.

Pressure is the operating system's own signal, with no percentage knob. On macOS it
is the kernel's memory-pressure level (`kern.memorystatus_vm_pressure_level`):
warning (2) or critical (4) is pressure, normal (1) is not. Elsewhere it is the
runtime GC's high-load mark: "true" when `GC.GetGCMemoryInfo().MemoryLoadBytes`
reaches `HighMemoryLoadThresholdBytes`. The GC's reading is not used on macOS
because it is blind there: it reports a memory load of 0 while the machine
thrashes. It's re-evaluated on every 30s tick, not latched: if
pressure subsides before the daemon goes idle long enough, the full window is
restored.

Crucially, **pressure only ever *shortens* an already-applicable window — it
never *creates* one**. A primary checkout (whose `idleExitMin` resolves to
"off") stays exempt under pressure, exactly as it does normally. Only daemons
that would already quit on idle (a `/.workspaces/` checkout, or an explicit
`idleExitMin N`) quit *faster* under pressure.

Why shorten-and-quit rather than trim caches in place? An in-place trim of the
FCS caches keeps ~400 MB plus the whole process resident, yet the *next* edit
still pays a full cold FCS rebuild — because the file-backed check cache
survives a trim and a restart equally. So quitting strictly dominates: it
reclaims everything and the return cost is the same cold rebuild either way.
(See [`docs/adr-005-pressure-feeds-idle-exit.md`](adr-005-pressure-feeds-idle-exit.md).)

Configure it with `pressureIdleFloorMin`:

- **Key absent → floor at `2` minutes** (default-on).
- **`0` or `false` → pressure-shortening disabled** — a daemon under pressure waits its full idle-exit window, same as no pressure.
- **Positive integer `N` → floor at `N` minutes** under pressure.

```jsonc
// Default: omit the key. Under pressure, eligible daemons quit after 2min idle.
{}
```

```jsonc
// More aggressive: quit after 1min idle under pressure.
{ "pressureIdleFloorMin": 1 }
```

```jsonc
// Disabled: pressure never shortens the window; use idleExitMin as-is.
{ "pressureIdleFloorMin": false }
```

## Per-task timeouts

Operations are bounded by **default** so a hung op (a deadlocked `dotnet build`,
a test runner stuck on a socket) can never wedge the daemon forever. With no
`timeoutSec` configured anywhere, every op inherits a global default of
**1200 seconds (20 minutes)**. The number is derived from a measurement: the
slowest cold `dotnet build` on record for the largest repository fshw is run
against took 999 seconds, and the previous 600-second default killed builds that
were still making progress. 1200 is that worst case plus a fifth, so the default
only ever fires on a genuine hang. If your cold build is slower, raise it. On expiry the daemon kills the child process tree
(and cancels in-process work so it releases any lock it held), records the run
with outcome `timed out` (a distinct `⏱` glyph in the UI, `timed-out` token in
agent mode), and stays running — the next change retriggers normally. A timed-out
run is not cached: the next `check` of the same tree runs it again.

Tune it via the global `timeoutSec` key, or per entry:

- **Global** `timeoutSec` (top-level): the default for every op. A positive
  integer sets the bound; `0` or `false` **disables** the global default (opt
  out to unbounded ops — not recommended); absent uses the 1200s default.
- **Per-entry** `timeoutSec` on the `build` entry, any `tests.projects[]`,
  `fileCommands[]` or `preprocessors[]` entry overrides the global value for that
  op.

When a build overruns its budget, its failure report names the budget and which
of the two keys set it, the MSBuild targets that were still running (see
[Overrunning builds](#overrunning-builds)), the process tree it killed, and
anything that survived the kill.

A test host that overruns is stopped from the bottom up before anything is
killed. fshw sends SIGTERM to the deepest processes of its tree only, the test
host itself, and leaves its parents to exit on their own. A parent whose children
are gone and that is still running 5 seconds later is signalled in turn. The whole
tree gets 15 seconds; whatever is left after that is killed. Coverage needs this
order. In `dotnet run` → controller → test host, the controller restores the
assemblies it instrumented (`X.dll.orig` back over `X.dll`) once the host has
exited, but not if it is signalled itself. So an immediate kill, or SIGTERM to
the whole tree, would leave them instrumented for the next run. The project's run directory gets `<Project>.timed-out.json` beside its
output log. A timed-out host writes no CTRF report, so the marker says why there
is none: the budget, when the host was spawned, whether it stopped on the signal,
and what the kill did. The output log ends with the same sentence.
Its `<Project>.profile.jsonl` survives the kill too: fshw writes it, not the host, so
it holds the load and the host tree's CPU time sampled every 5 s up to the kill, the
wall time, and per-class lines read from the result line the host printed as each test
finished (fshw asks xUnit hosts on Microsoft.Testing.Platform for `--output Detailed`),
or why there are none.

```jsonc
{
  "timeoutSec": 300,           // global default: 5 min for every op
  "build": { "command": "dotnet", "args": "build", "timeoutSec": 600 },
  "tests": { "projects": [ { "project": "Slow", "timeoutSec": 1200 } ] }
}
```

## Overrunning builds

For a build command that invokes `dotnet` — directly, or as a word of a shell
wrapper's arguments (`sh -c "dotnet build 2> log"`) — fshw sets two variables in
the child's environment:

- `MSBUILDDISABLENODEREUSE=1`, unless the configuration already sets it. A
  wrapper that never names `dotnet` is left alone; if it runs `dotnet` from a
  script, set the variable in that script.
- `MSBUILD_LOGGING_ARGS=-bl:<temp>/fshw-build-binlog-<id>/{}.binlog;ProjectImports=None`,
  fshw's own binary log, unless `MSBUILD_LOGGING_ARGS` is already set (MSBuild
  honours one value, and yours wins). It is written whatever console verbosity
  the command asks for, so a `-v q` build is still readable afterwards. Each
  build gets a fresh directory under the system temp directory, deleted when the
  build is done; nothing is written under `.fshw/`.

When the budget expires, fshw sends SIGINT to the build's process tree — the
signal MSBuild answers by cancelling and writing its logs — waits up to 15
seconds, then kills whatever is left. It replays the binary log with
`dotnet msbuild <binlog>` and reports each target that was running at the
interrupt, with its project and how long it had been running. MSBuild writes the
binary log only when it shuts down in order, so a build that ignores the
interrupt, or an MSBuild too old to read `MSBUILD_LOGGING_ARGS`, reports the
targets as unknown and says why.

The interrupt reaches the build only if SIGINT is not ignored: an ignored
disposition survives fork and exec, and a shell starts its background jobs with
SIGINT ignored — the detached daemon is one. fshw therefore restores SIGINT's
default when it starts. A process embedding fshw that has SIGINT ignored gets no
side log at all, and the overrun report says why, instead of waiting out a grace
no build can answer.

## When the daemon stops itself

A daemon stops itself, and names the plugin, when a Running plugin has made no progress for the
wedge bound: `FSHW_PLUGIN_WEDGE_SEC`, else `FSHW_VERDICT_DEADLINE_SEC` (60 minutes) plus five
minutes. Progress is a finished subtask, a test result, or a minute in which a test host's
process tree used at least 5% of a core. A run that keeps progressing is never stopped for its
age. A `check` waits under the same rule, for its scan as for its verdict: it gives up once no
plugin has made progress and the scan has checked no file for `FSHW_VERDICT_DEADLINE_SEC`. Its
verdict then names the wait that gave up and the limit.

The daemon cancels a scan that has checked no file for `FSHW_VERDICT_DEADLINE_SEC`, counted from its
start or from the last file it checked. A plugin's progress does not extend that.

None of these is a cap on a progressing run. A test host that spins forever uses CPU, so what ends it
is its project's `timeoutSec` (above).

## Wedge diagnostics

If an op does overrun, the daemon is **diagnosable** instead of a black box:

- A watchdog logs a structured `operation exceeded Ns: <op> running Ms` record
  (and a periodic `heartbeat:` line naming the in-flight op + elapsed) to
  `.fshw/logs/daemon.log`.
- `fshw status` / `fshw scan-status` report the wedge directly —
  `WEDGED: <op> running Ns, exceeded threshold — <recovery>` — even while the
  stuck op holds its own request, because the daemon keeps several IPC
  acceptors live. You get the stuck op's name and the recovery action inline
  rather than a blind `could not connect to daemon: operation timed out`.

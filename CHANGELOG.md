# Changelog

All notable changes to FsHotWatch packages are documented here.

## Unreleased

> ### ⚠️ Read this first if you run `fshw` in CI or from a script
>
> **`fshw stop` is not a remedy, and never was.** Months of advice — ours included —
> told people to restart the daemon when a check looked wedged or a cached result
> looked stale. It cannot work: the task cache is `FileTaskCache`, it lives on disk
> under `.fshw/`, and it survives `stop`, a reboot, and a fresh daemon. A restart
> throws away the warm compiler and reinstates the exact same cached answer.
>
> The escape is **`fshw confirm`** — it runs the full suite unfiltered and refuses to
> replay a cached verdict. Every `waiting on build` message now says so in place of the
> old "re-run once the build settles", which was the one instruction that could not
> work. If a stale *build output* is the cause, `dotnet build` is the fix, and a
> timestamp-inverted copy needs `dotnet build --no-incremental`.
>
> **Exit codes: six runs that used to be green can now be red.**
>
> 1. **`fshw gate` is gone — the verb is `fshw confirm`.** Removed, not aliased.
>    (`gate` was introduced unreleased and never appeared in a published package, so
>    there is **no published consumer to migrate**. It still bites anyone tracking
>    `main` or running a local pack.)
> 2. **`fshw check --run-once` can now exit `2` where it previously exited `0`.**
>    Not a re-labelling — `--run-once` never computed a `CheckOutcome` at all before,
>    so it could not report an incomplete scan. It can now, and it does. A CI job that
>    treats "not 0" as failure will start seeing red on trees it used to pass.
> 3. **`fshw test-rerun` can now exit `3` where it previously exited `0`.** A run that
>    executed no tests — the filter matched nothing, or no project was selected at all —
>    printed `✓ Tests passed`. Same shape as the item above: the runs that change colour
>    are exactly the ones that never verified anything.
> 4. **`fshw check` can now exit `3` where it previously exited `0`** — but only when it
>    could not READ what the tests covered (the `test-scope` command threw, the IPC call
>    faulted, the reply was unparseable). A repo with no test projects configured is
>    unaffected and still exits `0`. See below.
> 5. **`fshw test-rerun` can now exit `1` where it previously exited `0`** for a test
>    project KILLED at its timeout. The CLI's failure check matched only the `failed`
>    per-project status, so a `timed-out` project printed `✓ Tests passed` and exited
>    `0` — while the daemon's own terminal status for the very same run was a failure
>    plus a timeout. Only the CLI was wrong.
> 6. **`fshw test-rerun` can now exit `3` where it previously exited `0`** when talking
>    to an OLDER daemon that sends no `coverage` field and the run was a MIXED no-op —
>    e.g. one project matched nothing and another deferred. Not all-zero-match, so the
>    existing guard missed it, and nothing executed.
>
> **One machine-readable surface changed shape without changing an exit code:** a run
> that selected zero test projects now records `warn` rather than `ok` in
> `.fshw/verdict.json`'s `plugins[]`, and agent mode tokens it `warn` so `next:` points
> at `status` instead of `done`. If you branch on `plugins[].state == "ok"`, that run
> stops matching. The exit code was already `3`; only the per-plugin state was lying.
>
> **A whole test run can now be refused before any suite launches.** If a configured
> test project's build output does not match its sources, nothing spawns and every
> project comes back deferred — where previously the fresh projects ran first and the
> refusal surfaced minutes in, as a partial red. The remedy is named in the message.
>
> That refusal now gets its **own** words, and this is the sentence to read: **`waiting
> on build` was two causes wearing one label.** A build artifact that has not been
> produced yet settles on the next build, so "re-run once the build settles" is right for
> it. A build output that is STALE — the artifact exists and its bytes do not match its
> sources — does not settle, and re-running, `fshw confirm` and restarting the daemon all
> spend a full cycle to arrive back at the identical refusal. The stale case now names
> every affected project, quotes the file, and says `dotnet build` (or `dotnet build
> --no-incremental` for a timestamp-inverted copy). **If you match on the `reason` string
> in `.fshw/verdict.json`, that string changes shape for this cause** — the exit code is
> unchanged at 2.
>
> The F# API breaks — `RunVerdict`, `RunClaim`, `CommandCtx`, `ProcessOutput`,
> `KillOutcome`, `CheckInputs`, `CheckOutcome`, `LoadedQueue` — are listed per package
> in [`src/*/CHANGELOG.md`](src/), each marked **BREAKING**. They share one shape: a
> state that used to be a lie is now **unrepresentable**, so the migration is the
> compiler telling you where you were guessing.

### core, test-prune: fshw honours `[<DependsOnFile>]` and `[<DependsOnGlob>]`

- Only the `test-prune` CLI matched these attributes against a change. The fshw daemon read them
  for a log line and selected nothing by them, so an edit to a declared file outside `src/` and
  `tests/` left the old green standing and its test never ran (AUTOMATION-1597).
- A declared file is now an input of the verdict wherever in the repository it lives, `bin/` and
  `obj/` included when `DependsOnFile` names it: it is in the tree hash, and the daemon watches it.
- An edit to declared files alone runs only the classes that declare them, where it used to run
  every project in full. Beside a source edit it adds those classes to the source edit's own. A
  changed file that nothing declares still runs every project in full. `test-scope` and the
  verdict name the new cause `declared-file-edit`.
- The tree-hash recipe is `fshw-tree-sha256-v6`, so a verdict recorded by an earlier version does
  not apply and the next `check` earns a new one.

### cli: a run-level hook's output streams to the console as the hook writes it

- `beforeRun` and `afterRun` output now reaches the run's stderr (in `-a` mode, its transcript)
  while the hook runs. Before this the CLI captured it and printed it only when the hook failed,
  after it exited. A hook that waits, such as a heavy-gate acquire, could not be told from a dead
  one: both were silent until they ended (AUTOMATION-668).
- A failed `beforeRun` no longer prints the hook's output a second time after its "aborting the
  run" line; that line now says the output is above.

### build: FsHotWatch runs on our own FSharp.Compiler.Service build

- FCS is pinned at `[43.14.200-mg.4]`, our build of dotnet/fsharp main with open fixes merged on
  top, and FSharp.Core at `[11.0.102]`. The analyzer packages are pinned to the builds compiled
  against it: `FSharp.Analyzers.SDK` `0.43.1-fcs.43.14.200.mg.4`, `G-Research.FSharp.Analyzers`
  `0.28.0-fcs.43.14.200.mg.4` and `FSharpLintAnalyzerShim`
  `0.7.0-alpha.1.fcs.43.14.200.mg.4`. An analyzer compiled against FCS 43.12 no longer loads.
- **These packages are not on nuget.org.** A project that references a FsHotWatch or TestPrune
  library needs `https://michaelglass.github.io/nuget-feed/index.json` as a source too; see
  `docs/upstream-fcs.md`.
- The libraries reference FSharp.Core 11, so `dotnet fsi` of the .NET 10 SDK, which runs on
  FSharp.Core 10, cannot load them with `#r`.
- A warm checker no longer reports a code the file's own `#nowarn` silences
  (dotnet/fsharp#20978), and no longer reports a type as incompatible with itself after it
  releases an upstream file's entry (dotnet/fsharp#20643).
- The compiler disposes the MD5 it creates for each hash. Undisposed, they grew a daemon that checks
  thousands of files by tens of GB outside the GC (FSHW-160, FSHW-178).

### test-prune: a restarted daemon diffs from a full pass instead of running the full suite again

Before this, a restarted daemon ran the full suite in nearly every workspace. Two changes fix
that (AUTOMATION-1682, ADR-071). alpha.148 shipped without either.

- A full-suite run that replays a project another workspace passed at the same inputs now files
  the `test-baseline` record. A restart can now diff from the tree the index is sealed at,
  provided this checkout's own full suite passed that tree. The ledger keeps the last 20 such trees.
- A full pass whose index seal lags its receipt tree now re-seals there, provided the lag is only
  in paths that are no input of the index. In every intelligence workspace, the run's seal was
  taken while `beforeRun` was still writing the Fable bundle. The full pass then kept no ledger
  tree and filed no record (`reason=not-sealed`), so every restart ran the full suite. A path
  counts as an index input when the index recorded an analysis of it, when a build compiles it,
  when the watcher re-checks it, or when it is a project, import, reference or package file of
  another language. A moved index input, or a flush that wrote rows since the seal, leaves the
  seal where it was.

### core: a noisy run no longer livelocks the daemon on the activity cap

The 2 MB activity cap freed bytes only by evicting finished runs' history. When the bytes
over the cap sat in live recordings and no history was left, it looped forever, and every
thread that logged activity spun with it (observed: a run that logged ~11.5k failed-test
lines held a daemon at 300% CPU). Live recordings and history are now counted apart. Each
live recording's log has its own share (256 KB) and drops its oldest lines past it, and
history may only use what the live recordings leave of the cap. A run whose lines were
dropped says so in its summary — `activity cap dropped N earlier log lines` — and its run
record carries the count (`activityDropped` in `lastRun` over IPC) (AUTOMATION-1703).

### core: a package added to a referenced project restores the projects that reference it

The deps gate's mtime probe read only a project's own `.fsproj` and the dep files above
it. A workspace with no deps baseline that merged a `PackageReference` added to a
referenced project only (an app project its test projects reference) therefore read the
test projects as fresh. It recorded their stale assets as the baseline, and every later
check failed with `The namespace '…' is not defined` until somebody restored by hand. The
probe now reads the dep files of the whole `ProjectReference` closure, so those projects
read stale and restore. A compile-item-only edit to a referenced project is still
suppressed by the baseline, as one to the project itself is (AUTOMATION-697).

### core: a kill escalation reaches the whole process group

A tree whose kill does not return is now reaped by process group as well as by pid.
fshw starts each child as the leader of its own group (through `/usr/bin/perl`, which
keeps the child's pid; absent, or when `fshw` holds a terminal, the child stays in
fshw's group and the old pid sweep is used). One `kill(-pgid)` reaches members the
process table no longer links to the root, including when the root has already gone,
and a recycled leader's group is never signalled. When the table cannot be read at
all, the root is still signalled if its start time proves it ours. The registry's
shutdown budget now covers the escalation's own worst case, so a shutdown no longer
books a tree that is still being reaped as LEAKED. A DEAD plugin now writes its line
to the log before the wait raises it.

### core: a hung process tree is reaped even when `ps` will not answer

Escalating a kill that did not return read the process table by starting `ps`. A kill hangs
on an overloaded box, which is exactly when `ps` misses its budget: the escalation then
signalled nothing and booked the whole tree as leaked. It now reads the table inside the
daemon (`proc_listallpids`/`proc_pidinfo` on macOS, `/proc` on Linux), and starts `ps` only
on a platform with neither.

### test-prune: a complete CTRF report, not stdout, says which tests failed

Prose in a test project's output that merely looked like a result line (`failed after 3
retries (10s)`) was filed as a failing test no run could select. When a run wrote a CTRF
report whose rows reconcile to its summary, that report now names the reds; stdout names
them only when there is no such report.

### core: the watchdog heartbeat reports the thread pool's queue

The heartbeat line now ends `; threads N; pool queue M`, so a log can tell a pool that is
starved (threads climbing, queue growing) from a daemon with a backlog of real work.

### build: TestPrune's code is linted by FSharpLint again

- Importing TestPrune (AUTOMATION-1367) scoped the FSharpLint shim off TestPrune's paths in
  `.fshw.json`, and nothing else ran FSharpLint over them, so its projects went unlinted.
  The shim now runs on every file and TestPrune lints under the repository's
  `fsharplint.json`. `LintCoverageTests` fails when any project in `FsHotWatch.slnx` falls
  outside the shim's scope or has no `fsharplint.json` above it (AUTOMATION-1409).
- The findings that surfaced are fixed, except names that are public API (renaming them
  would break consumers) and the recorder's `<Type>_<Method>` shims, whose underscores the
  weaver matches by name; those carry a scoped `fsharplint:disable` with the reason.

### core: a new daemon no longer restores projects whose deps were only touched

- The deps gate's fresh baseline is now kept in `.fshw/deps-baseline.json`, so a new
  daemon process recognises a content-identical rewrite of a restore input (a merge
  rewriting `Directory.Build.props` byte for byte) and skips the restore. Each baseline
  vouches only for the `project.assets.json` it was recorded with, compared by content.
- The dep signature now covers the project's transitive `ProjectReference` closure, so a
  referenced project's package-graph change re-restores the projects that reference it.
- Each stale reading logs which inputs were written after the assets, and whether the
  baseline suppressed the restore. See ADR-060.

### core, coverage: a faulted exclusive run can fold, so work retained behind it still runs

- `PluginWork.onFailure (fun ex -> msg)` declares what a `RunExclusive` run folds as when
  its work throws. The message folds like a result and holds the key until it commits, so
  a plugin's retained work (a trigger refused with `SlotBusy`) drains on failure as well
  as success. `RunExclusiveShared` already did this through its failure mapper.
- coverage: a check that throws (a report that is not Cobertura, for example) now reports
  an unreadable, red verdict and runs the trigger retained behind it. It used to fold
  nothing, so that trigger waited for an unrelated later test run.

### cli: the stale-daemon kill no longer SIGKILLs a recycled pid

- Before replacing a daemon that does not answer, the CLI killed whatever process held
  the pid in `.fshw/daemon.pid`. If the daemon had died and the OS had handed that pid to
  another program, that program was killed. It now signals only a process that started
  no later than the pidfile was written (the daemon writes its pid after it starts). A
  later start, or a start time it cannot read, leaves the process alone and says so; the
  stale pidfile is still removed.

### build: FSharp.Compiler.Service and FSharp.Core are pinned exactly

- FCS is pinned at `[43.12.402]` and FSharp.Core at `[10.1.402]` in every project, instead
  of floating within `43.*` / `10.1.*`. A fresh restore had started resolving FCS
  43.12.403 with no source change, and analyzers built on FSharp.Analyzers.SDK pin FCS
  43.12.402 exactly, so a CLI that drifted would fail to load them. `ToolchainPinTests`
  asserts every pin is exact and that the CLI bundles exactly those versions. Move both
  pins together, deliberately, when the hosted analyzer ecosystem moves.

### test-prune: TestPrune.Core 13.4.1 — a property's getter, setter or initializer edit now selects its tests

- build(deps): TestPrune.Core 13.4.0 -> 13.4.1 and TestPrune.Trace 0.7.3 -> 0.7.4 (built
  against Core 13.4.1). TestPrune.Sql 0.3.1, TestPrune.SqlHydra 0.2.2 and TestPrune.Falco
  4.0.2 are unchanged. Core 13.4.1 hashes the whole text of a property declared with
  accessors (`member _.P with get () = …`) or as an auto-property (`member val P = … with
  get, set`). Before, the hash covered only the line naming the property, so an edit to a
  getter or setter body, or to an initializer, on a later line changed no hash and the
  impact-filtered `check` selected none of that property's tests.
- **The first scan after upgrading re-indexes the whole repository.** The index schema moves
  21 -> 22, so an existing `test-impact.db` is recreated on first open; the daemon logs
  `TestPrune DB was recreated (schema change)` and clears the FCS check cache so every file
  is re-analyzed. Expect that first `check` to take as long as a cold start. With
  `tests.traces` on, recorded traces are not read under the new schema until the next full
  run re-records them.

### cli: `FSHW_CHECK_CACHE` turns one daemon's check-result cache on or off without touching `.fshw.json`

- `cache.scope` is the only switch for the check-result cache, and `.fshw.json` is shared
  and tracked. With `"default-workspace"`, a secondary workspace that does long-lived,
  repeated work (a merge-queue checkout, say) runs with no cache. `"all"` would give the
  cache, about 250 KB per file, to every short-lived task workspace. Editing the file
  also stops every daemon of the repository. `FSHW_CHECK_CACHE` in the environment a
  daemon starts in now overrides it for that daemon. `on` (or `true`, `1`) runs the
  configured cache, with its `maxEntries`, `include` and `exclude`, in this checkout
  whatever its scope says. With no cache configured, `on` runs the default in-memory
  cache. `off` (or `false`, `0`) runs none. Blank or unset leaves `.fshw.json` in charge.
  Any other value is ignored with a warning. `--no-cache` still wins. The variable is read
  once at start, so setting it restarts nothing. The startup `check-result cache:` line
  names it as the source, e.g. `check-result cache: in-memory, sized to the working set
  (every file it caches) — FSHW_CHECK_CACHE=on in this daemon's environment overrides
  cache.scope "default-workspace"; this checkout is a secondary jj workspace …`. For a
  session of a repository host the variable is read from the host's environment.

### core: `scan-metrics.jsonl` says whether the daemon ran a check-result cache

- `cacheHits: 0, cacheMisses: 0` read the same for a daemon that runs no cache and for a
  cache nothing was looked up in. Each record now carries `checkCache: "on" | "off"`. A
  record written before the field existed reads as not recorded.

### core: the heap valve no longer refires on a live set it cannot shrink

- The valve forces a compacting gen2 when the heap is over a quarter of the memory the GC
  may use and no gen2 has run for two minutes. When the daemon's LIVE set is itself over
  that line, the collection reclaims nothing, and the valve fired again every quiet
  interval. One long-lived daemon of a ~2,200-file solution on a 32 GB host logged 842
  firings in 44 hours; 825 of them freed under 0.5 GB, and each was a blocking
  compaction of the whole ~8–10 GB heap (median pause 3.6 s) that also paged an idle,
  swapped-out heap back in. A firing that reclaims under a tenth of the heap now records
  what it left, and the valve holds until the heap grows past 1.25× that; its log line
  says so and names the figure. A firing that reclaims real garbage keeps the plain
  threshold. Tests pin both cases, the log line, and a watchdog whose collection frees
  nothing firing once across several quiet intervals.

### cli: `FSHW_IDLE_EXIT_MIN` sets one daemon's idle-exit window without touching `.fshw.json`

- `idleExitMin` could only be set in `.fshw.json`, which is shared and tracked, and an
  edit to it stops every daemon of the repository ("config changed, stopping"). So one
  workspace could not keep its daemon up (or let it quit sooner) without changing every
  other checkout's window and cold-restarting them all. `FSHW_IDLE_EXIT_MIN` in the
  environment a daemon starts in now overrides `idleExitMin` for that daemon. It takes the
  same values: a positive integer is a window in minutes; `0`, a negative integer,
  `false` and `true` disable idle-exit. Blank or unset leaves `.fshw.json` (and the AUTO
  default-workspace exemption) in charge; any other value is ignored with a warning. The
  variable is read once at start, so setting it restarts nothing. The
  `[idle-exit] enabled:` line now names where its window came from, and a daemon whose
  override disabled idle-exit logs `[idle-exit] disabled by FSHW_IDLE_EXIT_MIN`. For a
  session of a repository host the variable is read from the host's environment. Tests
  pin each value, the precedence, the unchanged AUTO exemption and the enable line.

### cli: agent mode prints one line and nothing on stderr

- `--agent` was supposed to mean output for a machine. `verdict --agent` printed a large
  JSON document, symbol lists included, and then the human block on stderr as well. That
  was more output than the human mode, not less. In agent mode the gated verbs now print
  ONE compact JSON line, the agent envelope (`fshw-agent-v1`): `command`, `exit`,
  `outcome`, `scope`, `reasons`, and the paths of the verdict file and the transcript. The
  human output goes to `.fshw/agent-output.log` instead of the terminal. A filtered green
  carries a `caveat` naming how many test projects ran. A failing exit that no verdict of
  this run explains takes its reasons from the transcript's last lines, so a red is never
  reported bare. When a verdict's red cause is itself only a pointer at the daemon log,
  the envelope carries that pointer. `start`, `init`, `dead-code` and `completions` are
  unaffected. Tests assert that the human block is absent in agent mode and present
  without it.

### cli: agent mode can be set in `.fshw.json`

- `"agent": true` in `.fshw.json` renders every command for an agent, as `--agent` does,
  with no flag and no env var. An env var applies only where it was exported, so callers
  started from another shell, directory or parent process got the human output; the key
  travels with the repository. `--no-agent` (env `FS_HOT_WATCH_NO_AGENT`) opts back out.
  Precedence is flag > env var > config > off, and an explicit `--compact` also beats the
  config. A value other than `true` / `false` / `null` fails the config load. Tests pin
  each precedence step, and a run with the key set, no flag and both env vars absent.

### rules, tests, test-prune: no recursive directory walk may follow a symlink (FSHW-WALK-001)

- A new house rule, **FSHW-WALK-001**, fails the check on `SearchOption.AllDirectories`,
  on `RecurseSubdirectories = true` / `<- true`, and on a hand-rolled `let rec` that
  recurses over `GetDirectories` / `EnumerateDirectories` (or the `FileSystemEntries`
  pair). Those walks follow directory symlinks, and `.devenv/profile -> /nix/store` sits
  one hop off the repository root. The ncurses `include/{ncurses,ncursesw} -> .`
  self-loops there double the path count per level, so such a walk never finishes. The
  production code already walked through `SafeWalk`; nothing stopped a raw walk coming
  back. The rule sees inside class members, so an xUnit `type FooTests() = member …`
  fixture is covered too. An exception needs `// FSHW-WALK-001 ok: <reason>` on the line
  or the comment block above it, and a bare marker with no reason does not count.
- The 27 raw walks in the test suites, the one in the benchmark harness and the two in
  `scripts/` are gone. The tests use a new `TestHelpers.filesUnder` / `allFilesUnder`
  built on `SafeWalk.walk`, which **fails the test** when it could not read a directory,
  so a "no files left" assertion cannot pass over an unreadable tree. One of them walked
  the repository root for `*.fs`; from the default checkout that included every jj
  workspace under `.workspaces/`. It now prunes the tooling and build-output directories.
  The two `dotnet fsi` scripts cannot reference `SafeWalk`; they skip reparse points with
  `EnumerationOptions(AttributesToSkip = ReparsePoint)` and carry the rule's opt-out with
  that reason. The other opt-out is `SafeWalk`'s own walker.
- test-prune: the dependency-fanout input walk is depth-capped at `SafeWalk.MaxDepth` (see
  `src/FsHotWatch.TestPrune/CHANGELOG.md`).

### cli: a daemon launch that fails says why

- The short-lived helper that detaches a daemon from the CLI's process group could fail
  with only "helper exited 134". Its stderr went to the caller's stderr, which a test host
  or agent harness does not keep, so a runtime abort's own message was lost. The helper's
  stderr is now captured. A failed launch carries it in the error, and an exit status of
  128 + n names signal n: "exited 134 (killed by signal 6, SIGABRT)". A launch that
  succeeds still prints anything the helper wrote to stderr. A test aborts a real helper
  and checks that the error names the signal and quotes its stderr.

### format: a file the formatter cannot parse fails the format pass

- **fix!: the format preprocessor fails, naming each file, when the pinned Fantomas
  cannot process one.** A whole-tree pass handed Fantomas a new file it could not parse
  (`Could not parse file.`), logged the error, and reported
  `format: rewrote 0 of 2500 file(s)`, green. Only a later pass that handed over that
  file alone went red, and then only by accident: alone, Fantomas echoes the bare file
  name, which the output reader could not attribute, so the line read as the tool
  failing. Now:
  - `PreprocessResult` carries `Failures` (file, reason) and `PreprocessorsRun` carries
    them too. A pass with any is a **Failed** status naming each file repository-relative
    with the tool's reason; its rewrites still stand. **BREAKING** for code that builds a
    `PreprocessResult`: add `Failures = []`.
  - The preprocessor hands every file it could not process back to the tool on every
    later pass, whatever that pass's batch holds, until the tool processes it or the file
    is gone. A change batch elsewhere can no longer turn the status green over it.
  - A timed-out pass fails every file it was handed. It used to report them as left
    alone with a green status, which in `format: true` mode no other plugin rechecked.
  - The single-file echo (`Failed to format file: Bad.fs : …`) is attributed to the one
    requested file of that name; an ambiguous name stays unattributed.
  - `fshw format` names each such file instead of counting it as formatted.

### lint: a fsharplint.json key FSharpLint binds to no rule fails the lint

- **fix!: the in-process lint fails, naming each key, when `fsharplint.json` has a key
  FSharpLint's loader drops.** FSharpLint deserializes the file into its
  `Configuration` record and silently ignores every property no field names. The legacy
  wrapped group, `"typography": { "enabled": true, "config": { ... } }`, is that case:
  the group record has no `enabled` or `config` field, so every rule under it is
  dropped and the lint reports each file clean. A rule setting beside `enabled` instead
  of inside `config` (`"maxCharacters": 120`), a misnamed setting, an `enabled` under
  `hints`, and a top-level key FSharpLint has no field for (`binding`,
  `numberOfItems`) are dropped the same way. The step now reports `Failed` and lists
  the dotted path of every such key. It lints nothing until the config is fixed.
- The check reads no rule itself. It walks the file's JSON against the record types
  FSharpLint deserializes into, with the same camel-case naming, so it can only list
  what the loader ignores. FSharpLint's own grouped shape, with the rules directly under
  `typography`/`conventions`/`formatting`, binds and still lints. Keys starting with
  `_` are annotations and are allowed anywhere.
- **Migrate before upgrading** if your `.fshw.json` has `"lint": true` (the default)
  and your fsharplint.json uses the wrapped shape: move each rule to the root, as
  `"<rule>": { "enabled": true, "config": { ... } }` with FSharpLint's field names. Its
  embedded default fsharplint.json lists every one. The analyzer route
  (`FSharpLintAnalyzerShim` on `analyzers.paths`) uses the same loader and still drops
  those keys without a word, so a wrapped config enforces nothing there either.
- A lint failure FSharpLint itself returns is now reported by its description, not its
  F# structural print.
- Tests: a rule configured only at the root, or only inside a group, is reported through
  a real type check. The in-process lint and the analyzer shim, given one config and one
  check, report identical findings for both shapes.

### lint: the in-process lint plugin lints again, and a lint that never ran fails

- **fix!: a lint run that threw, or examined nothing, now fails the step.** FSharpLint
  catches every exception its linter meets, reports it only through
  `ReportLinterProgress` as `ProjectProgress.Failed`, and then returns `Success []`. The
  plugin never read that channel. So when FSharpLint.Core 0.27.0, compiled against FCS
  43.9, threw `MissingMethodException` on every file under the FCS the daemon runs, the
  step read `Completed: linted N files, 0 issues`. Every consumer on the default
  `"lint": true` got a lint that could never find anything. Now a reported failure, a
  run that never reached the end of the file, and a runner that throws each set the step
  to `Failed`, naming the file and the exception type and message.
- **fix: FsHotWatch.Lint takes FSharpLint.Core from `FSharpLintAnalyzerShim`
  0.5.0-alpha.1.** That package bundles an FSharpLint.Core built against FCS 43.12.202+,
  the same build the `analyzers.paths` route loads. The published packages do not match
  the FCS in use. 0.27.0 throws on `NamePatPairs.get_pats()`. The 0.27.1 nightlies,
  built on 43.12.201, throw on `FSharpType.get_BasicQualifiedName()`, whose return type
  changed in 43.12.202. That second failure only shows with full type-check results.
- The lint cache key now carries FSharpLint.Core's module version id, not its assembly
  version. The bundled build is stamped 1.0.0.0, so a version-based key would let a new
  build replay an old build's results.
- Tests: the real linter, through the plugin, has to report a planted FL0065 (`x = []`)
  and a project-config rule. Previously the integration tests accepted `Failed` as
  "graceful" and a completed step as success, so they could not see any of this.

### coverage: a full-suite check fails when a floored file has no row in the report

- The daemon's coverage check took its file set from the report, so a file with a floor
  that the report did not mention was graded by nobody and the check passed.
  `coverageratchet check` already refuses this ("UNMEASURED floors", exit 2); the plugin
  now does too. A full-suite run whose report has no row for a file in `overrides` or
  `countFloors` fails, and the error names each such file and which kind of floor went
  unmeasured. An impact-filtered run still only notes it. **If your floor file still lists
  a file you deleted, the first full-suite check after upgrading fails on it: delete the
  entry.**
- Repository: `mise run test-direct` writes its report to `coverage-direct/` instead of
  `coverage/`, where the daemon re-emits its own shared `coverage.cobertura.xml` after
  every test run. A daemon left running from an earlier gate overwrote the report between
  `test-direct` and `coverage-check`, and the check graded 113 of 134 files and passed.

### core: overlapping project evaluations no longer strand the process in a deleted directory

- MSBuild evaluating in process stands the process in each project it evaluates, then
  puts back the directory it found. Two evaluations at once in one process (a repository
  host serving several sessions, or a test host running several daemons) put back each
  other's directories. The one that finished last left the process standing in the
  other's project. Once that directory was deleted, every relative path and every
  `Process.Start` in the process failed: 47 unrelated tests in one suite run. Evaluations
  now run one at a time, and each puts back the directory it started in. A test forces
  the overlap and fails without the fix.

### test-prune: a project already running unfiltered is no longer run in full a second time

- A trigger raised while a run was in flight queued a second run of the same project,
  even when the in-flight run was already executing that project unfiltered over the same
  tree. Two triggers did this: a scan re-deriving an existing runtime-coverage obligation
  (a newer generation over unchanged bytes), and a dependency fanout from a build of that
  tree. On a large test project, one edit paid for the full project twice.
- Now, when a run passes a project it launched unfiltered, and the input tree has not
  moved since launch, the run discharges that project's runtime-coverage obligations and
  pending fanout. The queued re-run then finds nothing owed and does not launch. A
  filtered or reused project, a red, an aborted run, or an edit after launch discharges
  nothing, so those triggers still re-run.

### test-prune: prose that starts with "failed" is no longer filed as a failing test

- test-prune read any console line starting with `failed ` as a failing test. A test
  project whose preflight printed "failed twice. Pin the version
  obj/project.assets.json resolves today, then run" beside an unrelated red got a ledger
  entry for a test named "twice. Pin the version obj/project.assets". No run could select
  that test, so every later `check` reported one red still outstanding. Now a line counts
  only when it has the runner's result shape, `failed [(qualifier)] <name> (<duration>)`.
  A bare `failed A.B.g` with no duration is no longer read as a test. If a red run
  prints no result line and its CTRF report names no failed test, the red is
  project-level and the next full run of that project clears it.
- A red that names a class the project does not have now clears itself. When a run
  selects the class and the project passes with a complete CTRF report that has no row
  for the class, in any outcome, the red is retired and logged. Workspaces already
  holding such an entry are cleaned up on that project's next green run. Skipped rows
  still count as rows, and an incomplete report retires nothing.

### tests: the watchdog suspension test no longer fails on a busy box

- "Watchdog logs a host suspension once" moved its fake wall and awake clocks with two
  separate writes while the watchdog ticked every 20 ms. A tick between them saw the wall
  clock jump with no awake time and logged a suspension that never happened, so a loaded
  `confirm` failed it. Both clocks now move in one write. Forcing a pause between the old
  two writes reproduced the failure every time.

### core, test-prune: `#nowarn` no longer hides a genuine compiler error

- `#nowarn "1"` above a real FS0001 type mismatch made fshw report the file clean, while
  `dotnet build` failed on it. `#nowarn` silences warnings, including ones `--warnaserror`
  promotes, never an error in its own right. fshw now silences an Error under `#nowarn` only
  when the file's compiler flags promote that code. Under a global `--warnaserror+` it still
  cannot tell a promoted warning from a genuine error with the same code; that one case is
  pinned by a test.

### core, test-prune: a `#nowarn` file no longer turns a check red after an edit

- After an edit, `check` could exit 2 with "the evidence receipt ... refuses a green",
  naming warnings in files whose source silences them with `#nowarn` (seen as FS0057
  and FS3536 under `<TreatWarningsAsErrors>`). The same tree checked green before the
  edit. FCS reports a `#nowarn`-suppressed code at Error severity when a change batch
  re-checks a file downstream of an edit, but not on a cold scan. The ledger and the
  test-impact gate dropped it; the analysis evidence the receipt is graded from did not.
  All three now go through one filter (`FcsSuppression.blockingErrors`). A test checks
  a `#nowarn` file in a dependent project and asserts the receipt holds no refusal for
  it after the batch. It was red before the fix.

### tests: a test run no longer writes into the real `~/.cache/fshw`

- Every daemon a test started wrote its shared task store into the developer's real
  `~/.cache/fshw/cache/tasks`, one namespace per throwaway repo. On one box that grew past
  130,000 directories and pinned the directory's link count at the 65,535 limit, which
  can stop a real repository's namespace from being created. Both test assemblies now
  point `FSHW_CACHE_HOME` and `FSHW_STATE_HOME` at a per-run temp directory from their
  xUnit pipeline startup, before any test runs, and delete it when the run stops.
  Spawned CLIs and daemons inherit the override. A guard test in each assembly fails if
  a test resolves the real cache or state home. It was red before the fix.
- Already-leaked namespaces are not removed by this change. They are the throwaway
  `fshw-*`, `cli-inttest-*`, `r-*` and `repo-*` directories under
  `~/.cache/fshw/cache/tasks` and are safe to delete by those patterns.

### cli, test-prune: opt-in test-scoped SQL edges (`tests.selection`)

- **feat: `tests.selection.testScopedSources` names dependency-edge sources the impact
  walk does not follow.** **The default is unchanged:** with the key absent, selection
  follows every edge exactly as before. `{"testScopedSources": ["sql", "sql-hydra"]}`
  is TestPrune's `SqlCoupling.reachabilityGated`: a changed SQL writer selects a test
  through a reader of its table only when the test also reaches the writer itself. Use
  it only when each test runs against its own database state. Unknown source names and
  malformed values are configuration errors. The policy reaches the index the plugin
  selects from and computes covering-project debt with.
- build(deps): TestPrune.Core 13.4.0, TestPrune.Sql 0.3.1, TestPrune.SqlHydra 0.2.2,
  TestPrune.Falco 4.0.2 (a route edge starts at the symbol that names the route, not at
  every symbol of its declaration) and TestPrune.Trace 0.7.3. The index schema is
  unchanged, so no re-index.

### core: an executor that fails to start no longer poisons the shared build-artifacts lease

- **fix: a shared run that never started hands the resource back in the state it was
  handed.** Before, a failure to start the executor released `Invalid` into the shared
  lease without passing through the plugin's classifier, so every later test run on an
  unchanged tree was refused as "artifacts unavailable", blaming the build, until a build
  ran. A run that did start and found the build output unusable still invalidates it.

### core, test-prune: a blocked test-impact DB write is named as that write, not as a wedge

A test-impact DB write runs as one synchronous call inside test-prune's impact-selection
fold, before the plugin reports Running. A write blocked on a lock another process held,
or slowed by contention, used to look to every reader like an event whose handler never
returned: the `[wait]` line was at debug, a wait that ran out named only the plugin, and
the wedge said "stuck inflight count", which sent the operator after a lost hand-off.

- **fix: the write declares itself.** It runs as bounded work labelled
  `test-impact DB write: <n> file(s) to <db path>`, nested inside `impact selection`,
  and logs `Wrote <n> file(s) to <db path> in <elapsed>` when it returns.
- **fix: a write SQLite refused for a lock names the database.** `SQLITE_BUSY`/`SQLITE_LOCKED`
  ("database is locked", raised once Microsoft.Data.Sqlite's busy wait expires) is re-raised
  as `test-impact DB write blocked for <elapsed>: <db path> is locked by another connection,
  so <n> file(s) were not written`, and that is the failed status test-prune reports.
- **fix: a wait inside declared work says so.** While declared bounded work is in flight the
  `[wait]` line is logged at Info, and it and the wait's timeout name the work and how far
  into its bound it is (`test-prune — on: bounded work: test-impact DB write: 485 file(s)
  to …/test-impact.db 3m 2s of 20m 0s`).
- **fix: declared work past its bound is named as the work that overran.** The wedge still
  starts `WaitForComplete: plugin(s) WEDGED`, so a caller matching that prefix keeps failing
  closed, and then says `declared bounded work OVERRAN its deadline without returning:
  <plugin>: <label> <elapsed> of <bound>` instead of the lost-hand-off text. That text is
  unchanged for a fold that declared nothing. Every wedge is now also written to
  `logs/daemon.log`, which the message tells the reader to inspect.

Decision: no new or longer threshold. The selection, and with it the write, already runs
under a stated 20-minute bound (`ImpactSelectionDeadline`), so the 5-minute generic wedge
no longer fires on a slow write. What was missing was a status that says which work is
running and how far into its bound it is. A longer bound would only have delayed the same
misleading message. The work now reports its own progress, and the existing deadline still
names a real hang.

### tests: a wait that expires fails the test instead of passing it

- The `waitUntil` test helper discarded whether its condition held, so a wait that gave
  up and a wait that succeeded were the same event to the test that called it. It now
  throws `TimeoutException` naming what it waited for, and so do the helpers built on
  it (`waitForTerminalStatus`, `waitForSettled`, `waitForQuiescent`). `waitUntilTrue`
  still returns the answer for a caller that handles an expiry itself.
- Fourteen waits in the unit suite expired in a green run, plus one in the integration
  suite. Twelve were negative windows: waits expected to time out before the test
  asserted that nothing happened. They now wait for a commit
  (`waitForHandled`: the event committed and every plugin drained), or assert the
  expiry outright. Two TestPrune waits polled for a `changed-files` entry that never
  appears, spending 10 s each. One cache-replay test never replayed anything: its
  fixture results named a project model its host did not publish, so the regression it
  guards could return unnoticed. It now replays, and goes red when the guard is
  removed.

### lint, analyzers: a result replayed from the cache counts like a fresh one

- **fix: a file whose lint or analyzer result is served from the task cache is counted in
  the plugin's own state.** A cache hit skips the plugin's `Update`, so a session that read
  another checkout's entry put the findings in the ledger and left the file out of
  `WarningsByFile` / `DiagnosticsByFile`: `warnings` answered `{"files": 1}` where a fresh
  lint of the same tree answers `{"files": 2}`, and the analyzers' next summary left out
  the replayed findings and crashes. A replay now leaves the state a fresh run leaves.
  `IFileReplayState` is public and hands over the findings the cached run left for the
  file, so a third-party plugin can do the same (see `src/FsHotWatch/CHANGELOG.md`).

### core: two `check` clients on a cold daemon run one full scan

- **fix: a scan request that arrives while a scan is already checking the tree is
  answered by that scan when the tree is still exactly what it checked.** The project
  files and model, every registered source's text and every in-repository reference's
  bytes are re-read from disk and compared; any difference runs a real scan, as does a
  request that arrives after the scan finished. The daemon log says which way it went
  (`Scan request queued during the last scan answered by it: …` or `…: <what changed> —
  scanning`).

### cli: a signalled daemon reaps the processes it spawned and logs its shutdown

A daemon started in the foreground (`fshw start`) and ended by SIGTERM, SIGHUP or SIGINT
used to leave the test hosts it had spawned running: a host outside the daemon's process
group was missed by a signal sent to the group, and nothing in the daemon took it down.
The daemon now kills every process tree its process registry owns, logs
`shutdown: signal=<NAME> reaped=<pids>`, then unwinds as an IPC stop does (pipe, pidfile,
lock) and exits with 128 + the signal. An unwind that takes longer than 30 seconds is cut
short with the same exit code.

### core: a DLL restored with its old last-write time is hashed again

- **fix: the check cache no longer serves a result recorded against a referenced DLL
  that was since replaced by different bytes of the same length with the old last-write
  time put back** (`rsync -a`, `tar -x`, `cp -p`, `touch -r`). A running daemon
  remembered each file's hash by last-write time and length, both of which such a
  restore keeps, so it could replay a stale check: a possible false green. The hash is
  now remembered by the file's id on its volume and its status-change time, which every
  write, time change and rename moves; a file changed less than two seconds before it
  was read is not remembered at all, since a filesystem's change time is only as fine as
  its granularity.

### cli: a run signalled in its `beforeRun` hook is recorded as signalled, not as a hook failure

- **fix: `.fshw/verdict.json` for a run signalled while its `beforeRun` hook runs records
  `"exitCode"` 128 + N (129 SIGHUP, 130 SIGINT, 143 SIGTERM), the code the process exits
  with, in place of 2, and the hook's `outcome` is `signalled`, not `fail`.** The CLI no
  longer prints "beforeRun hook failed" for it either. `fshw verdict` on such a record
  exits 128 + N. Applies to `check`, `confirm` and the `confirm` fast path.

### test-prune: a file deleted with its compile entry leaves the freshness sidecar

- **fix: `.fshw/test-prune/file-freshness.json` forgets a file deleted together with its
  `<Compile>` entry, under a live daemon.** The re-evaluation unregisters such a file, so
  it is never checked again, and the sidecar kept its key until the daemon restarted.
  test-prune now drops every key whose file is gone when the project model moves, and
  logs `<path> no longer exists; dropping its freshness record` at Info.

### cli: a closed terminal ends a run the way Ctrl-C does

- **fix: SIGHUP ends `check`/`confirm` like SIGINT and SIGTERM.** The hook in flight is
  reaped, `.fshw/verdict.json` says the run was signalled, and the exit code is 129
  (128 + SIGHUP). SIGHUP's default action used to end the process without either, so a
  closed terminal left the hook's processes running and no verdict behind.
- **fix: a run signalled while its `beforeRun` hook runs exits 128 + N, not 2.** Reaping
  the hook made the run see it fail, and the run could exit 2 with a hook-failure verdict
  before the signal handler exited. The handler now records its code before it reaps, and
  the run exits with that code once the handler's teardown is done. Applies to SIGINT,
  SIGTERM and SIGHUP.
- **fix: a run signalled just after its hook started leaves no hook process behind.** A
  process scope shutting down while a child was between its spawn and its admission
  returned before the launching thread had reaped that child, so a signalled run could
  exit with the hook and its children still running. Shutdown now waits for such a
  launch to be refused and reaped.

### lint, analyzers, test-prune: a result from a replaced project model is refused out loud

- **feat: logging. The line saying a plugin ignored a `FileChecked` or `BatchChecked`
  captured against a replaced project model is logged at Info, up from Debug.** A finding
  or an analysis that disappears after a rediscovery is now explained in `daemon.log`
  without turning on Debug.

### core: a cold scan's progress is in the daemon log

- **feat: logging. A scan-status answer that reports a scan in progress is logged at
  Info** (`[rpc] scan status answered in 3ms: scanning: 5/10 files (50%)`). A cold scan's
  progress used to reach only the polling client's terminal. An idle or finished scan
  is not logged, since a waiting client polls repeatedly.

### core, cli: rotating test runs keeps the runs the verdict points at

- **fix: `Ctrf.tidyRunsDir` no longer deletes a run `.fshw/verdict.json` names** — its
  `runId`, each `runs[].runId`, or its outcome's `baseline.runId` — however old. Rotation
  kept only the newest ten run directories, so after enough runs the verdict pointed its
  reader at reports that were gone.
- `FsHwPaths.verdictFile` names the verdict's path in core, and the CLI's `Verdict.path`
  returns it, so the writer and the tidy read one path.
- **fix: the verdict summary no longer prints a report path whose run directory is gone.**
  A run the verdict names with reports but whose directory is absent is printed as
  `UNREAD — run directory ABSENT (pruned, or never written)`, with its directory and
  projects, in place of its report paths. The empty-suites summary already said this.

### release: the publication barrier waits forty minutes for nuget.org to index

- **fix: `scripts/wait-for-nuget.fsx` defaults to 160 × 15s = 40 minutes, up from 80 × 15s
  = 20 minutes.** Two of seven releases gave up while nuget.org was still indexing a
  package that then resolved, and each had to be resumed by hand.
  `FSHW_NUGET_PROBE_ATTEMPTS` and `FSHW_NUGET_PROBE_DELAY_MS` still override it.

### tests: no test asserts how long something took

- [`docs/wall-clock-bounds.md`](docs/wall-clock-bounds.md) lists every upper wall-clock
  bound in the suites, its kind, and why it cannot fail on a loaded machine. Sixteen
  duration assertions became assertions on what happened (an outcome, a count, a log
  line, or a handshake). That includes both relative bounds from the benchmark change
  above: one of them still failed a gate under load. The rest carry a written reason.
- xUnit caps and status waits over the real pinned fantomas now sit above the product's
  60 s bound per run, and those over real FCS checks above the waits they make. A slow
  tool is the product's `TimedOut`, named in the failure, not a cancelled test.
- Five tests whose claim includes a product bound that load can reach first (the 3 s
  `ps` read during an overrun teardown, a 20 s `dotnet build` budget, sub-second
  timeouts that race a child's first write) are listed there as not yet fixable without
  a product seam.

### core: a must-scan right after start no longer reports the whole tree as changed

- **fix: a coalesced FSEvents rescan does not report files written before the stream
  started.** A build seconds after a cold scan writes thousands of `obj/`/`bin/` files;
  FSEvents can coalesce them into a must-scan of the root, and the watcher's empty
  content ledger reported every source under the discovery roots as created ("Checking
  2240 files after change — 2238 changed") though none had been written. A rescan's
  first sighting of a file last written more than 2 s before the stream started is now
  recorded without reporting it. FSEvents only coalesces events from after the start,
  and any write since then moves the file's time past it. Per-file events, edited
  files and new files are reported as before. A file copied in with an old time
  (`cp -p`, `tar -x`) that the watcher never saw is missed by a rescan until its next
  write. Applies to the standalone watcher and the repository host's watch pool.
- **Logging.** The `MustScanSubDirs` line is now `info`, with the event's flags named
  (`UserDropped`, `KernelDropped`, `RootChanged`, ...), so a rescan names its trigger.

### test-prune, cli: the graded run and its evidence are one run, read from one reply

- **fix: a cold `check` no longer ends red with "nothing vouches for this green" over a
  full suite that passed.** A quiet completion that folded while the cold scan's last
  symbols were owed kept the full suite's receipt but published an evidence of its own;
  the narrower run that verified those symbols then published its own evidence beside
  the same receipt. A completion that keeps the receipt now keeps the evidence that
  receipt's run earned.
- **fix: the run a verdict grades is looked up in the evidence the same `test-scope`
  reply sends for it** (`evidence: {runId, modelGeneration, refusals}`), not in the
  diagnostics reply's ledger, which is read separately. A daemon that does not send the
  field is graded by the ledger as before.
- **Logging.** Each verdict read logs one `[receipt]` line naming the graded run, its
  reply's evidence and the diagnostics ledger.

### test-prune, cli: a changed file that selected no tests is named in the verdict

- **feat: `scope.notSelected` in `.fshw/verdict.json`, and `notSelected` in the
  `test-scope` reply.** A changed file FCS reported errors for has its changes left
  out of the impact selection until a clean check of it, because its symbols may be
  partial. That used to reach only `daemon.log`, as a `NOT SELECTED` warning. The scope
  now lists each such file as `{"file": "<repo-relative path>", "reason": "fcs-errors"}`
  on every scope kind.
- **Additive.** The schema stays `fshw-verdict-v2`. `notSelected` is `[]` when no file
  was withheld and `null` where the reading does not say (a verdict written before the
  field). An entry this build cannot read — an unknown `reason`, no `file` — makes the
  scope read back as `unreadable`.

### test-prune, cli: a full-suite scope says why the run took every project

- **feat: `scope.cause` in `.fshw/verdict.json`, and `cause` in the `test-scope`
  reply.** A run that covered every project used to record only
  `{"kind":"full",...}`; why it widened was one `daemon.log` line. A `full` scope now
  names its cause, one of `requested` (`confirm` turned impact filtering off),
  `force-run`, `unreadable-ledger`, `no-full-suite-baseline`, `coarse-fallback` (an
  unanalysable or unindexed file, or a failed extension), `evidence-gap`, or
  `selection-reached-every-project`. Where several apply, the first in that order is
  named.
- **Additive.** The schema stays `fshw-verdict-v2`. `cause` is `null` where the
  reading does not say (a verdict written before the field, a `check-reach`
  projection), and such a scope reads back as a full suite exactly as before. A
  `cause` this build does not know reads back as an `unreadable` scope, never as a
  full one.

### cli: `confirm --fresh` runs the full suite again on an unchanged tree

- **feat: `fshw confirm --fresh`.** A `confirm` on a tree that has not moved answers
  from evidence already earned — `.fshw/verdict.json`'s full-suite green, or the warm
  daemon's full-suite receipt — and `fshw invalidate` or `--no-cache` did not change
  that. The only way to get a genuinely new run was to stop the daemon and move the
  verdict file aside, which also threw away the warm compiler. `--fresh` skips the
  stored verdict, forces a new full-suite run under the current project model, and
  grades that run, with the usual verdict, CTRF reports and a new run id.
- **A `--fresh` green is refused unless its run is new.** If the forced run is refused
  or never reports back, the earlier run's evidence cannot stand in for it: the
  verdict is `incomplete` and the exit code is **3**. Plain `confirm` is unchanged.

### core: a spawn helper can start hook steps so the daemon does not fork

- **Opt-in: `FSHW_SPAWN_HELPER=1` in the daemon's environment. Without it nothing
  changes.** With it, the daemon launches `fshw __spawn-helper` before it builds
  anything, logs the helper's pid, and starts hook steps through it. A helper that
  cannot start, or is lost later, is reported with a warning, and spawns start directly
  again; no second helper is forked from the grown daemon. The helper runs with
  `DOTNET_INTERNAL_ThreadSuspendInjection=0` unless you set that variable yourself. Each
  `Process.Start` forks the calling process, and forking a multi-gigabyte daemon takes
  longer than forking a small process (measured: median 15.5 ms at a 0.3 GB working
  set, 26 ms at 1.8 GB; p90 18 ms vs 48 ms). On macOS 27 a fork that overlaps a
  garbage-collection thread suspension has coincided with daemon crashes. `SpawnHelper`
  is a small long-lived process that starts, kills and releases children for the daemon
  over a pair of pipes and streams their output and exit back. When a helper is
  installed, hook steps (`runProcessObserved`: `tests.beforeRun` steps and run-level
  hooks, the most frequent spawns in a scan) start through it. Every other spawn stays
  direct.
- A helper child keeps every guarantee a local child has. The caller's process scope
  admits it, refuses it when closed, and kills it on shutdown. Timeouts and the
  launch deadline kill its tree, and its output streams to the sink while it runs.
  A helper that stops answering leaves its children recorded as leaks, never as
  reaped. When the daemon's end of the pipe closes, the helper kills every child it
  still holds.
- Each helper child's output is delivered from a queue of its own, so a sink that
  blocks holds up only that child. A child's streams count as stopped only after all of
  its earlier output has been delivered.
- Every spawn logs `spawn via=helper|direct cmd=<basename> pid=<n>` at info, and
  `.fshw/scan-metrics.jsonl` records gain `directSpawns` and `helperSpawns`: the
  children forked by the daemon itself and started by a helper, cumulative since the
  daemon started. The difference between two records is the forks in between.
- `ProcessRegistry` owns children through `IOwnedChild`, so it can hold a child that
  has no local `Process`. `Registry.Snapshot` still lists local `Process` handles.
  `LivePids` lists every owned child.

### test-prune: CTRF auto-detection finds every xUnit v3 MTP package id

A test project that referenced `xunit.v3.mtp-v2` (or `xunit.v3.mtp-v1`, or a
`xunit.v3.core.mtp-v*` package) instead of the bare `xunit.v3` id got no CTRF report
configured: it lost per-test outcomes, and per-test trace recording refused it with
`no-ctrf-report`. Auto-detection now looks for `xunit.v3.core.mtp-v*` in the restored
`obj/project.assets.json` — the package that registers xUnit's CTRF switches with
Microsoft.Testing.Platform, and a dependency of every xUnit v3 package id that ships
that runner — and reads the xUnit major from its version as before.

The solution-scope check's "is this a test project?" test had the same blind spot: it
recognised `xunit.v3.mtp-v2` but not `xunit.v3.mtp-v1`, `xunit.v3.core.mtp-v*`, or a
bare `xunit.v3` reference. It now matches all of them, using the same package-id
pattern as CTRF auto-detection.

### core: a type incompatible with itself — the cause, and the fix

The guard added for diagnostics like `expected 'Domain.Types.UserId' but here
has type 'Domain.Types.UserId'` said what caused them was unknown. It is now
known and reproduced: FCS keeps each file's type-check under a key made of file content,
not of the type-check of the files above it that it was computed from, and releases entries
least-recently-used first. A check reaches a project's files in dependency order, so in a
repository with more files than the checker keeps strongly (`20 × checker.cacheSizeFactor`,
2,000 at the default) the first files of the largest project are released first, a
collection frees them, and the next check computes them again while still holding
downstream files that name the previous computation's types. No cancellation, invalidation
or restore is needed — only a working set larger than the cache, and a collection.

The daemon's checker now keeps every current per-file type-check, whatever the factor.
Memory stays bounded: FCS holds one version per file and project strongly and demotes the
rest, so this is one type-check per file checked. `checker.cacheSizeFactor` keeps bounding
every other cache. The guard, its one re-check and the `fcs-internal` ledger entry stay,
for any path this does not cover; a survivor is still worth a report.

### core, test-prune: a finished test run no longer waits behind a storm of checks

- **A tests run's result folds once the fold in flight commits.** A plugin's mailbox
  was strictly first in, first out, so a finished run's result waited behind every event
  queued before it. Under a storm of `FileChecked`/`BatchChecked` events, each fold slow,
  a green full-suite result could wait more than an hour, with the plugin still
  `Running` and the tests key held. `PluginWork.resultFirst` lets a plugin declare that
  a run's result may fold ahead of the dispatched events queued before it, and TestPrune
  declares its tests runs. The plugin's own messages and the dispatched events each
  keep their order. docs/writing-plugins.md, "Result ordering", gives the contract.

### cli, test-prune: TestPrune 13, and the `named-dispatch` extension

- **BREAKING (pin):** TestPrune.Core 13.0.0, TestPrune.Falco 4.0.0, TestPrune.Sql 0.3.0
  and TestPrune.SqlHydra 0.2.0. An extension's `AnalyzeEdges` now returns its complete
  edge set for the tree (no `changedFiles` argument), and the plugin stores each answer
  with `refreshExtensionEdges`, replacing that extension's previous edges instead of
  appending them through `RebuildProjects` where no re-index ever removed them. The
  extensions re-run whenever a flush indexes something, and on the first flush of a
  process.
- **An extension that throws is reported, not swallowed.** Its previous edges are kept
  (an extension that cannot answer has not said its edges are gone), it is logged, and an
  error is recorded in the ledger under `<extension:NAME>` so a check is not green over
  edges that describe an older tree. Until it answers, runs take the same coarse fallback
  as an unanalysable file (every test project, in full). It is retried on every flush and
  the entry clears once it answers.
- **`{ "type": "named-dispatch" }`** in `tests.extensions` registers TestPrune's
  `NamedDispatchExtension`, which links a test to a handler it reaches only by a string
  name: `[<DispatchedAs(channel, name)>]` on the handler,
  `[<DispatchTemplate(channel, "/path/{name}")>]` on the dispatch shape, both matched by
  attribute name. It takes no other fields.
- **Existing test-impact databases are recreated on first open** (TestPrune schema 14 →
  15): extension edges are now owned by their extension, and the old `_extern`-owned ones
  do not survive the upgrade. The first check after upgrading re-indexes from scratch.

### core, cli, test-prune: a wait inside a hook names the step it is on

- **A `tests.beforeRun` step is a subtask while it runs.** A run's hook chain logged a
  start and a completion per step, so a wait or wedge that fell inside the chain said only
  that `test-prune` was running. Each step is now held as a subtask of the run from the
  moment its child starts until it exits — green, red, or reaped by an interrupted run —
  and the `[wait]` and `[wedge]` lines name it:
  ``test-prune (4m 12s) [primary 4m 12s, beforeRun step 9/17 `dotnet run … -- csrf-gate` (pid 12345, bound 10m 0s) 4m 10s]``.
- **Every hook step's start is logged with its pid and bound**, in the same words:
  ``Started beforeRun step 9/17 `…` (pid 12345, bound 10m 0s)``. The run-level
  `beforeRun`/`afterRun` hooks run in the CLI, outside any plugin, so this line is what a
  hang inside one is traced from.

### tests, bench: a benchmark is a number, never a verdict

- **`fshw-bench hash-cost`** (`mise run bench-hash-cost`) reports `merkleCacheKey`'s
  per-call cost on a representative source file. The measurement used to be a unit test
  asserting an absolute µs/call ceiling; a throughput bound measured on a shared box is a
  function of machine load, and fails under a landing gate's parallel builds while passing
  every time it runs by itself. The suite now refuses that shape outright
  (`BenchmarkPlacementTests`): no gated test project may carry a `Category=Benchmark`
  trait or a `BENCH`-named test. Filtering such a trait out of `check`/`confirm` was
  considered and rejected — TestPrune's debt ledger credits a configured project's run
  with every test its index sees there, so a test present but filtered out is a test the
  gate vouches for and never runs.
- Two remaining wall-clock assertions became RELATIVE bounds, so box load cancels out:
  the streaming-output test compares the first chunk's arrival with the same run's end,
  and the wedged-restore barrier test compares a killed run against a control run of the
  same script taken moments before.

### test-prune: a red run names its test even when the runner coloured the line

- **`reddenedBy` names the failing test of a coloured MTP run.** A CI `confirm` in which
  one test failed an assertion and the run completed was reported as `run failed but no
  per-test 'failed' line was parsed`, framed as a killed or wedged run, because the runner
  had printed `ESC[31mfailed ESC[m <name>` and the matcher read the escape, not the word.
  The console line is now read with its colour removed; when it still names nothing, the
  CTRF report the run wrote beside its output log names the tests; and the "output
  begins…" head is quoted only for a run that never reached its summary.

### core: a finished run's queued result is visible, and the wedge monitor names the mailbox

- **A result waiting to fold is a subtask, not a bare `Running`.** An exclusive run's
  result is folded into the plugin's state through the plugin's mailbox, behind every
  event admitted ahead of it. Until now the plugin reported the same `Running since
  <run start>` for the whole wait, so a client blocked on it read `test-prune (56m)`
  with nothing executing, and the wedge monitor could only measure the run against
  the verdict-deadline bound. The framework now starts a `<key> result queued` subtask
  the moment the result is handed to the mailbox and ends it when the plugin picks the
  result up, so a wait line reads `test-prune (17m) [tests result queued 16m]`.
- **The wedge monitor names a queued result on its own, shorter bound.** A running
  host keeps the wedge bound (verdict deadline plus grace), because a long suite is
  not a wedge. A result that is already computed has nothing left to wait for but the
  plugin's own folds, so past `DefaultResultQueuedBound` (5 min) the monitor logs, and
  escalates every 5 min, that the mailbox, not the run, is what is not progressing.
  Naming only: recovery stays at the wedge bound, because a restart discards the
  result that is waiting. `PluginWedge.TickInputs`, `MonitorDeps` and `decideTick`
  gain the queued-result inputs and bound.
- **Every line about a duration names what the duration is spent on.** The `[wait]`
  line, each `[wedge]` escalation and the recovery message end with ` — on: …`: the
  plugin's live subtasks (a test host by project, a result waiting to fold), the
  bounded work it declared over itself with how far into its bound it is (`bounded
  work: impact selection 12m 0s of 20m 0s`), and the events admitted to it and not
  yet folded. `PluginWorkOwner.HostSnapshot` gains `OperationsInFlight` (name, start,
  declared deadline) and `PendingEventsOf`; `RowStatus` gains `Pending`;
  `SupervisedWork.declare` publishes its deadline.
- **A slow fold is logged when it commits.** A plugin fold of 30 s or more logs
  `<event> fold took <elapsed>; <n> event(s) queued behind it, among them <key> result
  queued`, so a mailbox whose folds are minutes long is visible in the daemon log
  without a debug flag.

### core, cli: a configured command can rewrite files before the build sees them

- **`preprocessors` in `.fshw.json`** — commands that rewrite files in place *before*
  the build and the checks see them, in the slot the built-in formatter already used.
  A generator that regenerates a source file from a migrations directory can now be a
  configured step: it runs ahead of every plugin, in every mode, its own write is
  attributed to it (by content) rather than re-triggering it, the rewritten file joins
  the batch, and a non-zero exit is a red run under the entry's name. Configured
  entries run in order and the built-in formatter runs last, over what they wrote.
  Core `FsHotWatch` gains `CommandPreprocessor`; preprocessors are now ordered.

- **cli: a filtered `test-rerun` no longer buys a full-suite run without saying so.**
  With no daemon running and no valid full-suite baseline (a fresh clone or workspace),
  `fshw test-rerun --filter-class X` started a daemon whose warm-up test pass the
  test-prune plugin widens to EVERY configured project — the run the no-baseline rule
  requires. The rerun's own filter was still honoured, but the user who asked for one
  class also got the whole suite, and the only sign was a `Scope: FULL SUITE` line in the
  daemon log. Parallel agents each doing a targeted rerun in their own workspace each
  bought a full suite. A narrowed rerun (`--filter-class`, `--filter-trait`, `--project`)
  now decides before it starts anything: with no daemon and no valid baseline it
  **starts no daemon** and builds and runs only the requested slice in a one-shot
  in-process host that launches no other test run. It names the reason, says the run is
  PARTIAL (it earns no baseline and writes no verdict), and offers `fshw confirm` (earn
  the baseline) or the same command with the new **`--allow-full-suite`** (`-F`) to start
  the daemon anyway. (An earlier unreleased form of this change refused with exit 2
  instead.) Against an already-running daemon it proceeds, and says the daemon's own impact
  runs are full-suite until a baseline exists and that the rerun earns no verdict. A
  plain `test-rerun` (no narrowing) and a workspace with a valid baseline are unchanged.

- **core: `fshw rerun <plugin>` no longer depends on the daemon's own working directory.**
  The synthetic path a rerun emits was a bare relative name, resolved downstream against
  the PROCESS working directory. A daemon outlives the shell that started it, so that
  directory can be deleted while the daemon is still serving — and a rerun then failed on
  the vanished cwd rather than on anything to do with the plugin being re-fired. The path
  is now rooted at the repository root, and `FilePattern.syntheticPath` takes that root as
  an argument so a caller cannot produce the bare form by omission. Matching is unchanged:
  a literal still compares by file name and a wildcard by suffix, so both survive the
  absolute prefix.

- **cli: `confirm`'s "verdict still applies" fast path runs the run-level hooks.** It
  skipped them on the rationale that it starts no daemon and runs no test — true, and
  only half of what the hooks do. The other half is `beforeRun`, which is where a
  consumer checks what the verdict's tree hash deliberately excludes; certifying a
  stored green without it certified exactly the files nothing had checked. The hooks
  now fire there, under the same `runHookCommands` verb policy, and a refusing
  `beforeRun` fails the fast path closed with exit 2. The fast path is otherwise
  unchanged — no daemon, no test, no in-flight claim — except that the tree is now
  re-hashed after the hooks, so a write that lands while a hook runs is refused (exit 2)
  rather than certified by the hash taken before it.

- **a red cause with nothing to say now points at the log directory the repo actually
  configured.** When a failing diagnostic reaches the verdict carrying no message of its
  own, `reddenedBy[].message` says so and names where the cause was logged — and it named
  `.fshw/logs/daemon.log`, a path fshw writes no daemon log into under any configuration.
  The log lives in `logDir` (default `logs`), which repos may set. The pointer is now
  derived from that key through the same parser the daemon loads with (`DaemonLog.forRepo`
  / `.under`), so a repo with `"logDir": "var/log/fshw"` is sent to
  `var/log/fshw/daemon.log`. The sentence was covered by tests all along; the PATH inside
  it was not, which is how a wrong directory survived — the new tests ask for the
  configured directory by name. `DaemonConfig.DefaultLogDir` and `DaemonLog.FileName` are
  now the single definition the daemon's own log path is built from.

- **a run that verified nothing is a run-outcome CASE, not a summary
  string.** An earlier fix stopped a zero-project test run from rendering `✓`, but did it
  with a `NOTHING VERIFIED: ` prefix on the summary that three surfaces parsed back. The
  fact now travels as a value: `RunVerdict.verifiedNothing detail elapsed` builds the
  verdict, the host records the run as `RunOutcome.VerifiedNothing detail`, the status
  payload carries it as `{"tag":"verifiedNothing","detail":…}`, and the compact, verbose,
  agent and `verdict.json` surfaces key their `⚠`/`warn` off the case. The status stays
  `Completed`, so exit codes are unchanged — a zero-project check still exits **3**
  (NO VERDICT), never 1. `RunSummary.saysNothingVerified` is gone (nothing parses the
  words any more); `RunSummary.nothingVerified` survives as the display formatter the
  verdict constructor uses. The task-cache entry format is bumped (4 → 5) because a
  cached verdict now records the fact and a pre-bump entry carrying the old marker would
  otherwise replay as a verified run: one cold re-run per repository.

- **a green proves what it skipped was green too.** An impact-filtered
  green used to mean "the subset I chose to run passed" and was read as "the suite is
  green" — 17 tests sat red on `main` for weeks, never selected.
  Three changes, in the ticket's order:
  - **Red-test quarantine is durable.** A test red in the last run that executed it was
    already re-selected on every run until it passed — but only within a
    daemon session. The "a restart runs the full suite anyway" argument was false
    whenever the durable pending queue was non-empty at restart (the ordinary state after
    a red run): the first run was impact-filtered and the red was gone. The reds now live
    in `.fshw/test-prune/outstanding-failures.json` beside the queue, loaded at startup
    and quarantined into the first run exactly as in-session reds are.
  - **A green is relative to a full-suite baseline, and cannot be built without one.**
    `verdict.json`'s `outcome.green` carries `baseline` — the last run that executed every
    configured project (`.fshw/test-prune/full-suite-baseline.json`), or `no-test-suite`
    for a repository with none. A daemon reporting no baseline (cold repository, or
    `tests.projects` grown since) makes `fshw check` exit **3** (`incomplete`, naming the
    reason) rather than green, and the daemon widens its next run to the full suite to
    earn one. A green verdict file written by an earlier version has no baseline and is
    now unreadable — `confirm` earns the evidence instead of trusting the file. A red
    full suite records the baseline too: it proves what every other test did, and its
    reds are quarantined.
  - **Owed-but-unrunnable coverage is reported, not written off.** A changed symbol whose
    only covering tests live in a test project `tests.projects` does not list is still
    dropped from the queue (nothing here can discharge it), but the
    write-off names the project: a warning in the log, `unrunnableProjects` on the
    `test-scope` reply, and the `changes-uncovered` reason in the verdict and terminal.
    This was the reviewer's candidate cause (c); the large private downstream
    repository where the 17 sat lists every test project, so it was not the cause there — the 17 reached
    the changed code over HTTP, an edge no AST analysis has, which is why quarantine (not
    a better selector) is the mechanism that makes sustained rot impossible.

- rework of verdict wall-time attribution: **a verdict's timing now covers the wall time the check spent
  waiting on the DAEMON, and `timing evidence complete` is derived from the spans, never
  asserted.** QA failed the first landing on the load-bearing criterion: on nine real
  gates the spans attributed 6–48% of the observed wall time, and six of the seven
  low-attribution verdicts carried an EMPTY `timingIncompleteReasons`. A 32-minute
  `check` on the downstream repository printed `195680ms attributed / 1943457ms
  observed (10.1%)` and then `timing evidence complete`. Reconstructed from that run's
  `daemon.log`, the 1,748 s hole was: the cold scan `WaitForScan` blocked on (MSBuild
  discovery 8 s + FCS check tiers, 711 s), a re-discovery a project-file change provoked
  mid-run (47 s), three test-prune runs the check waited on that a later re-run
  superseded (988 s — only the fourth survived as `lastRun`), the 6m41s test-prune was
  `Running` before its own stopwatch started, and daemon startup (11 s). None of it had a
  span.
  - The daemon keeps a phase ledger (`DaemonPhases`): `daemon.startup`,
    `daemon.discover`, `daemon.scan`, `daemon.check` (an incremental change batch) and
    every plugin's `Running` → terminal interval as `plugin.<name>` — superseded runs
    included. It travels as `daemonPhases[]` on the diagnostics response; the CLI clips
    each phase to the invocation window and places it in `timingSpans[]`. A run already
    in flight when the check arrived is attributed for the part the check waited on.
  - `timingIncompleteReasons` is COMPUTED: the refused evidence, then — whenever the
    unioned spans explain less than 95% of `observedElapsedMs` — one reason naming the
    coverage and the largest unattributed intervals (`timing spans cover 10.1% of the
    1943457ms observed — below the 95% completeness floor; largest unattributed
    interval(s): 796283ms→1649380ms (853097ms), …`). The printed percentage and the
    reason come from the same union, so they cannot disagree, and augmentation
    (`run.afterRun`, a larger observed window) re-derives it. A producer has no field
    to set: the F# `Attribution` record's `TimingIncompleteReasons` is gone
    (**BREAKING**, see `src/FsHotWatch.Cli/CHANGELOG.md`).
  - The agent summary lists the daemon's phases (`phases   daemon.scan at +27851ms —
    711000ms: cold scan: checked 1704 of 1704 registered file(s), unchecked 0`) ahead of
    the percentage line.

- rework of the FSEvents stream-refusal retry: **a persistent FSEvents refusal now fails `fshw start`
  closed instead of silently demoting the daemon to polling.** The first landing retried
  a transiently refused `FSEventStreamStart`/`FSEventStreamCreate` (100/300/900 ms) and
  typed `FileWatcher.Mode`, but a refusal past that budget fell into the pre-existing
  catch-all whose answer is the 1-second content-snapshot poller. Now: transient →
  retried; persistent → `NativeStreamRefusedPastBudgetException` out of watcher
  construction, exit 2 with one actionable line (`fshw: daemon not started — macOS
  refused the native FSEvents stream on all 4 attempts (1300 ms of backoff spent; last:
  …)`), no live watcher, no pidfile, no held lock, and the next `start` is clean. The
  polling fallback is reserved for non-refusal setup faults; the refusal is a DU arm
  matched outside any exception handler, so the fallback cannot catch it.

- **the stale-artifact preflight no longer prescribes a command a
  repository may refuse.** `StaleArtifactPreflight.remedyFor` said `dotnet build` in all
  three arms and escalated to `dotnet build --no-incremental` for a byte-differing copy.
  A large private downstream repository puts a shim first on `PATH` that rejects `dotnet build` outright
  (its ADR 0200, because raw builds bypass the analyzer and format plugins in its gate),
  so the message an operator reads while wedged named the one action they cannot take.
  It is also the weaker command: the cached build result is precisely what let the work
  be skipped. The three arms now name `dotnet fshw rerun build` (which clears that
  result), and the copy arm leads with deleting the named copy — with the destination
  gone the consumer's copy target runs, so no build flag is needed at all. The run-level
  deferral in `TestPrunePlugin` stops restating a generic build command and points at the
  per-project deferrals, which carry the remedy for their own causes.
  **Not yet unified:** `BuildPlugin`, `Verdict`, `CheckVerdict` and the CLI README still
  prescribe `dotnet build --no-incremental` for the same condition, each pinned by a
  test. Making them agree is a change of its own, and probably wants the build command to
  become configurable rather than seven hand-edited strings.

### core: a type reported incompatible with ITSELF is our fault, and never reddens your run

A full `confirm` over a large repository produced 335 `reddenedBy` entries. 334 read like
this:

```
error This expression was expected to have type
  'Intelligence.Domain.BriefEntryEditV3.Edit' but here has type 'Intelligence.Domain.BriefEntryEditV3.Edit'
```

Both sides are the same string. `dotnet build` over the same tree at the same moment
reported 0 errors in 84 seconds. All 334 were phantom, and every one of them told a reader
their code was broken.

An identical render can only ever be our fault, and the compiler is what proves it. Those
two slots are filled by `NicePrint.minimalStringsOfTwoTypes`, whose whole job is to print
two types so a reader can tell them apart, escalating until they differ. Measured against
the FCS version we pin: two same-named types in different modules print as `'A.T'` and
`'B.T'`; two in different assemblies print as
`'Dup.T (LibA, Version=1.0.0.0, …)'` and `'Dup.T (LibB, …)'`. So when both sides still
render the same, the compiler has run out of ways to distinguish them — name, namespace,
assembly, version, culture, public key token — and there is no edit the reader could make
in response. Whatever produced it is inside our checking, not inside your code.

**What causes it, we do not know.** The obvious explanation — our checker holding two
entities for one type — is a guess, and the one concrete version of it that was investigated
has been measured and retracted. That does not weaken the guard, whose argument is about what
the compiler SAID rather than why: a diagnostic that names no difference cannot be acted on,
whatever produced it. It does mean this is the only thing standing between those diagnostics
and a red gate, rather than a safety net beside a fix.

The daemon already half-knew this. `hasFcsErrors` has long held the prior symbol snapshot
when it sees this shape, so we distrusted the check enough not to write its symbols and
trusted it enough to blame the reader. Now:

- **It has no reportable representation.** Classification returns a
  `SelfIncompatible` case carrying its own type, never an `ErrorEntry`, and nothing converts
  between them. It is not filtered out at the edge; it never has the shape the edge takes.
- **The checker's state is dropped and the file re-checked once**, bounded to one retry per
  project per cooldown, because 334 project re-typechecks would cost more than the bug. With
  the cause unknown this is a guess at what might clear it, so it is never assumed to have
  worked.
- **A survivor is reported under a new `fcs-internal` ledger key at `info`, and logged at
  `warn`** naming the project and file. Visible and countable, never red: it is not a finding
  about your code under any policy, `warningsAreFailures` included. The entry says the cause
  is unknown and asks for a report — that count is the only evidence an investigation will
  have.
- **The cache-poisoning gate is deliberately not taught this.** It still trips. Its job is to
  refuse to trust a poisoned check, and this diagnostic is the signal that one was poisoned.

Everything about the parse fails closed: three message families taken verbatim from the
compiler's own `FSStrings.resources`, tuple-shaped variants excluded, and a mismatch whose
trailing constraint slot is filled — the place the compiler puts the difference when the two
names alone do not carry it — is reported normally. A genuine cross-assembly conflict keeps
reddening, pinned by a negative-control test built from the real rendered form.

See `docs/adr-063-a-type-incompatible-with-itself-is-our-fault-not-yours.md`.

### core, cli: a daemon squeezed out by memory pressure says so, instead of reporting a transport fault

A daemon the machine cannot afford does not report an out-of-memory error. It stops
answering, or dies mid-scan, and what the operator reads is `Could not connect to daemon`
or `Check aborted: the daemon shut down` — messages that name the TRANSPORT. Both read as
an fshw bug, and both send the reader to `logs/daemon.log` to look for a fault that is not
there. The honest reading and the broken one are indistinguishable at the point of reading,
which is the whole difficulty: the remedy for a transport fault is to re-run, and re-running
is precisely what cannot work here.

Both messages now carry a second sentence when the GC reports the machine at or above its
own high-memory-load mark. It names the cause, says fshw's footprint is dominated by native
FCS allocations and scales with the size of the tree, points at `footprint <daemon pid>` as
the measurement — `ps` refuses the field on macOS and `top`'s MEM column is a different
number — and says plainly that a re-run will not help if the tree does not fit.

The sentence is empty when there is no pressure, so a genuine transport fault is never given
a memory story it does not deserve. `IdleExit.disconnectPressureNote` takes the pressure
signal as an argument rather than reading the GC itself, so the wording is pinned by tests
without arranging a real allocation load.

**This is a diagnosis, not a fix.** It does not reduce what a scan costs. A tree that has
outgrown the machine still will not check on it; the message stops that outcome from
looking like a defect in the daemon.

### core, cli: a scan whose project model is replaced re-scans it instead of ending the check

A rediscovery that lands while a scan is running used to kill the scan, and with it the
whole `check`. The check usually caused the event itself: on a COLD workspace its own
`beforeRun` restore and build rewrite project state before the first scan finishes, the
watcher reports it, the model generation advances, and the scan — which must not publish
results about a model that has been replaced — refused and aborted. What the operator saw
was `Could not connect to daemon: The captured project model generation 3 was invalidated
before scan publication`, exit 2, no verdict, on a daemon that had connected and answered
perfectly well.

A scan now captures the model that replaced its own and scans again, up to five attempts,
inside the same activity lease. Each attempt publishes only under the epoch it captured, so
the guarantee the refusal exists for is unchanged: results about a superseded model still
never escape. A model replaced on every one of the five attempts fails by name — it says the
model kept changing during the scan, that nothing was published, and where to read which
replacements happened — and that reason reaches the operator instead of a connection error
that blames the pipe.

Underneath it, a false positive is gone. A cold daemon's content tracker had no prior for any
project file, so the FIRST `ProjectChanged` the watcher delivered for every `.fsproj`
re-discovered the whole workspace whatever the file actually said. Discovery now records each
project file's content before the loader reads it, so an echo carrying the same bytes the
model was built from is answered "unchanged". A project file whose content really changed
still re-discovers.

See `docs/adr-035-a-superseded-scan-re-captures-it-does-not-abandon-the-check.md`, which
records why deduplication alone was not enough (a real edit during a twelve-minute cold scan
is legitimate and must not abort a check), and why the observation is taken BEFORE the load
rather than after — the ordering is what makes a lost race cost a redundant rediscovery
rather than a missed one.

### cli: one settled read decides a check

`fshw check` used to re-scan an incomplete-but-clean reading up to three times and keep
whichever read looked best, comparing an "unchecked count" between attempts. The loop had no
second opinion about what a reading means — every attempt was graded by the same code — so
its only power was to take a LATER reading, and a later reading describes a later tree.

A reading is now taken once, after the daemon has settled, and it decides. An incomplete
reading is the answer (exit 2, "could not complete — retry") rather than a cue to look again.
A check whose coverage is incomplete exits 2 on the first read where it would sometimes have
turned green; that green was about a tree the check never verified.

See `docs/adr-034-one-settled-read-decides-a-check.md`, which also records what was NOT
deleted and why: the scan's per-file retry stays, because `None` from a file check has causes
(a throwing check, a file with no project options) that nothing else reports.

### core, build: the verdict wait asks what was earned, and the wedge detector learns what a deadline means

`fshw check` blocks on the daemon's `WaitForComplete` until the tree has settled. That wait
used to rest on three belts — a plugin had reported a terminal status, no plugin had been
busy for 200ms, and a counter said a client was connected. None of them is evidence, and
one of them was a defect.

- **The wait asks for evidence.** It rests when the host owns no work and something has
  earned an answer about the current project model: a test receipt, an analysis receipt, or
  a completed build failure. Reporting success no longer ends a wait.
- **A red build is an answer.** A failed build runs no tests and analyses nothing, so it
  earned neither receipt and a `check` over a broken tree waited out its whole deadline for
  a run that was never going to happen. It now earns a proof of what failed.
- **A waiting client is a watcher, not a counter.** The lease that inhibits idle-exit is
  published with the work being waited on, so the daemon cannot read "nobody is waiting"
  and "work is owned" from two sources that disagree.
- **A cold scan is no longer reported as WEDGED.** Work running under a finite deadline
  counts as progress while it is inside that deadline; past it, the wedge is named exactly
  as before, and a plugin handler that never returns — which has no deadline at all — is
  still named immediately.

See `docs/adr-030-scans-and-change-batches-run-under-a-bounded-supervisor.md`.

### core, testprune, cli: a green is minted from earned evidence

A green used to be read from the last status a plugin reported. Now a completion mints
evidence that joins the run, the model it was selected under, what it covered in full, and
everything it leaves owed — and the verdict asks for it.

- **Evidence, not a report.** Only the owner's result fold can mint it, and it is published
  with the work it retires. A proof that records a red is still a proof of what ran: the
  reasons it refuses a green travel with it.
- **Analysis-only daemons earn their own.** A repository with no test projects gets a receipt
  that accounts for every checkable file of its model. A file with no completed analysis is a
  refusal, not an absence. Compiler warnings are not refusals.
- **The verdict asks.** `check` refuses a green (exit 2, reason recorded in the verdict file)
  when the daemon holds no receipt for the run it graded at the current model generation, or
  when that receipt refuses.
- **Nothing to run stays green.** A check that finds everything already verified keeps the
  evidence that verified it, rather than minting a proof that nothing ran.
- **A daemon that mints no evidence is graded as before.** An embedder that registers no
  evidence-minting plugin offers no receipts, and the rule says nothing about it. A daemon
  that should have minted one and has none is refused: the two are different answers, and
  the wire keeps them apart.

See `docs/adr-033-a-green-is-minted-from-earned-evidence.md`.

Fixed in the same release, from the first CI run over a cold tree: a receipt refused a green
whose run had covered the files in question (a cold scan queues obligations while the full
suite is already running, and they were counted as pending), and the summary's `WHAT FAILED`
block printed `UNEXPLAINED` beside the refusal it had just reported. A run that executed
every runnable project in full over the tree it launched against now discharges what it
covered — a project that never ran, one that failed, or a filtered run still refuses — and
every downgrade the publisher decides is recorded as a red cause the block can name.

### core, testprune: check results carry the project model they were captured against

A scan or change batch could publish results against a project model that a rediscovery
had already replaced, and TestPrune folded those results into the newer model.

- **A scan waits for discovery.** A scan admitted while another rediscovery is running
  waits for it instead of completing at once over an empty model.
- **A replaced model refuses stale publication.** A scan whose model is replaced before it
  publishes fails ("invalidated before scan publication") and keeps its `scan` fault until
  the next scan. A change batch reruns against the current model and keeps the source it
  admitted. After 5 superseded attempts it fails ("the project model kept changing during
  the batch"), and its changes run with the next batch.
- **Results name their model.** `FileCheckResult` and `BatchChecked` carry
  `ModelGeneration`, and plugins read the host's model through
  `ProjectGraphAccessor.ObserveModel`.
- **TestPrune ignores results from any other model.** It ignores results and seals from
  another model, and results that name no model. It retires pending analysis a rediscovery replaced, and those symbols stay owed
  with every configured project forced to run. A test run that completes after a
  rediscovery discharges nothing and earns no receipt or baseline.
- **Fixed:** a full-suite recovery from unknown debt dropped runtime coverage obligations
  raised while it ran.

See `docs/adr-032-check-results-carry-their-project-model-generation.md`.

### testprune, build: decisions read committed owner state, and command replies follow publication

TestPrune and Build used to decide from closure-local copies of their state. A
completion whose fold failed could still make a red plugin cacheable or discharge debt
on disk, and an older snapshot could show a newer run or baseline.

- **Cache keys read the state they are given.** A completion that never returned state
  cannot change what is cacheable, and a `force-rebuild` affects only the state that
  applied it.
- **Verification debt is published before it is written.** The pending queue, revisions,
  baseline and runtime coverage obligations are plugin state. TestPrune writes their
  sidecars in `PrepareCommit`, behind an `owner-publication-pending` marker that is removed
  after publication. A restart that finds the marker treats the debt as unknown and runs
  the full suite once.
- **A symbol edited during a run stays owed.** A completion retires a symbol only at the
  revision its launch captured.
- **Owed runs are owned.** A build or cohort seal that lands while tests run queues one
  coalesced run behind them, and it launches only if something is still owed.
  `run-tests` queues the same way. Queued work now runs in the order it was queued.
- **Replies follow publication.** `run-tests`, `set-scope` and `force-rebuild` reply once
  their state is published, so a command sent next sees it. `run-tests` reports a refused
  request instead of waiting out its bound.
- **A change is never dropped behind a finished build.** A change or test completion whose
  build claim met a finished build still folding its result was skipped, and never built.
  It is now kept, and that build's result builds it.
- **Behaviour change:** a test run that finds its artifacts or test host unavailable no
  longer queues a rerun. Its dependency fanout stays owed and runs with the next launch;
  a scan's build no longer replays a cached green while dependency fanout is owed.

See `docs/adr-031-testprune-and-build-decide-from-committed-owner-state.md`.

### core: scans and change batches run under a bounded supervisor, and `scan-status` never waits for a scan

The daemon's scan and its watcher change batches used to run inside two mailboxes. A
status read waited for the whole scan, a hung project rediscovery looked idle and stopped
every later change, and a daemon disposed during a scan never answered `ScanAll`.

- **Status reads are immediate.** `GetScanState`, `GetScanGeneration` and `scan-status`
  read the scan's published state, so they answer while discovery is still running, and
  `scanning: n/m files` now actually appears during a scan.
- **Scans and change batches are owned host work** from the moment they are requested or
  the watcher reports a change, through debounce, rediscovery and checking.
  `PluginHost.AnyPluginBusy` and `BusyPluginNames` (`scan`, `changes`) report them, so
  idle exit, the heartbeat and `WaitForComplete` no longer read them as rest.
- **They have a deadline.** Each scan and change batch is bounded by
  `FSHW_VERDICT_DEADLINE_SEC` (default 60 minutes). Past it, the failure is recorded in
  `PluginHost.FailedOperations` and the work is cancelled; it stays owned until it
  actually returns.
- **Their child processes are theirs.** Each scan and change batch runs in its own
  child-process scope, so a child a preprocessor leaves running is reaped before that
  scan or batch retires, not at daemon shutdown.
- **Failures reach waiters.** A failed or cancelled scan fails the `ScanAll` that requested
  it, and `WaitForScan` callers bound to it receive the failure, even when they register
  after it, instead of waiting for a generation that will never come. A later scan
  recovers. Cancelling a `ScanAll` caller cancels that scan.
- **Shutdown settles what it refuses.** `Dispose` closes change input and both supervisors
  before reaping processes. `ScanAll` on a disposed daemon raises
  `ObjectDisposedException`.
- **Behaviour change:** after a failed or cancelled scan the scan state is `idle`, where it
  used to keep the previous scan's state.
- Idle exit claims its shutdown latch once per eligible tick, so the losing claim no
  longer depends on thread timing.

See `docs/adr-030-scans-and-change-batches-run-under-a-bounded-supervisor.md`.

### core: plugin work is owned from admission to commit, and the host answers "at rest" from one publication

The plugin framework and host now run on the work owner added below. Nothing about a
plugin's `Update` changes; what changes is when work counts as finished.

- **An event is outstanding until its state is committed.** Publication, `Finalize`, the
  cache write and the event's receipt happen in that order. A throwing `Update` now fails
  its event instead of acknowledging it, and a cache entry is written only for a state that
  was published. `RegisteredPlugin.DispatchTracked` returns an event's receipt.
- **Commands no longer wait behind running work.** `PluginCommand.Observe` reads the last
  committed state immediately. A command is therefore no longer a way to wait for earlier
  events to finish; wait on a receipt or on host rest instead.
  `CommandCtx.EnqueueExclusiveIntent` queues a request behind an exclusive key and completes
  when that request's state is committed.
- **An exclusive run owns its key until its result is committed,** including shared-resource
  classification and release. A shared run whose classifier or release fails records the
  failure and folds no success. Children a run starts are torn down before it retires. The
  run executes in the context its plugin was registered in.
- **Failures stay visible.** `RegisteredPlugin.Fault` and `PluginHost.FailedWork` report a
  failed update, commit or run until later work disproves it, not only a crashed executor.
  `PluginHost.FaultedPlugins` still lists only stopped executors.
- **Preprocessor passes and dispatch fan-out are owned host work,** so the host is not at rest
  while a formatter runs or between two recipients of one event. A refused preprocessor is
  recorded in `PluginHost.FailedOperations`.
- **Removed:** `PluginHost.WorkCycleGenerations`. `WaitForComplete` settles on one snapshot of
  owned work plus the quiescence window; a plugin that reports `Running` without owning work
  no longer keeps it waiting.
- **Breaking:** `PluginHostServices.ClaimOrQueueSharedRun` and `SharedRunScheduler.ClaimOrQueue`
  take starters that return `SharedRunStart`; `PluginCtx` and `CommandCtx` gain
  `EnqueueExclusiveIntent`.

See `docs/adr-029-plugins-and-host-publish-through-the-work-owner.md`.

### core: plugin handlers state what they read and what they commit — BREAKING (plugin API)

Every `PluginHandler` must change. A plugin written against the previous release does
not compile.

- **`CacheKey` receives the committed state.** It is now
  `('State -> PluginEvent<'Msg> -> ContentHash option) option`. The state is the one the
  event's `Update` will receive, so a key no longer has to mirror plugin state in a
  closure. Migrate a stateless key with `Some(fun _state event -> key event)`.
- **`Commands` are `PluginCommand` values.** `PluginCommand.Observe` reads state and
  cannot post work. `PluginCommand.Request` posts work and never sees state. Wrap a
  reading command as `PluginCommand.Observe(fun ctx state args -> ...)` and a posting one
  as `PluginCommand.Request(fun ctx args -> ...)`. A request whose choice depends on state
  now posts a message and lets `Update` decide. `PluginCommand.invoke` runs either case
  against an explicit state in a plugin's own tests.
- **New `PrepareCommit` field.** Set it to `None` unless the plugin has durable work that
  must succeed before its new state counts. See `docs/writing-plugins.md`.

`test-prune`: `run-tests --only-failed` now picks its projects inside the plugin, from the
state it folds the request into, instead of from state the command read before posting.

### core: a vocabulary for owned plugin work (not wired yet)

`PluginWorkOwner` adds the types the plugin framework and host will move onto. It changes
no behaviour yet: nothing calls it.

- **One publication.** A `Store` is the only writer. It publishes one immutable
  `HostSnapshot` holding every plugin's row and every named host operation. Rest, busy
  names, completion counts and faults are read from that snapshot, without a mailbox
  round-trip.
- **Owned work.** An `Owner` admits events, claims exclusive keys and queues commands
  under capabilities only the store can mint. A foreign or already-retired capability is
  refused and publishes nothing. A key has at most one live worker, and its result fold
  may launch the next run before it commits.
- **Receipts after publication.** A receipt settles only after the state it acknowledges
  is published. A queued command is owned before the receipt of the predecessor that
  freed its key completes.
- **Failures keep their provenance.** Only work admitted after a failure can clear it, so
  a late result from an older run cannot erase a newer failure. An executor failure fails
  every pending receipt but keeps live workers owned until they actually finish.

See `docs/adr-028-plugin-work-has-one-owner-and-one-host-publication.md`.

### core: a child process belongs to the operation that spawned it

Four ways a child could outlive the thing that was supposed to reap it are closed:

- **Shutdown closes admission.** `ProcessRegistry.KillAll` now takes its snapshot and
  refuses new children in one step. A child that registers afterwards is reaped rather
  than kept by a registry nobody asks again, and `runProcess` through a shut-down scope
  raises `OperationCanceledException` before the target runs.
- **A deadline reaches the child.** `runWithCancellableTimeout` and
  `runWithCancellableTimeoutTracked` run their work in a process scope of its own. On
  expiry, that scope kills the children this work started and refuses any it starts
  later. A callback that ignores its cancellation token can no longer keep a child
  running, and siblings in the caller's scope are untouched.
- **A disposed handle is not evidence that its child exited.** Teardown now needs a
  handle that positively reports exit. Anything else is recorded in the leak ledger, and
  work whose scope could not establish termination fails instead of completing.
- **Output pumps no longer depend on the caller's scheduler.** A caller running on a
  scheduler it blocks used to get `DrainTimedOut` with no output from a healthy child.

Teardown is bounded: children are killed side by side under one budget. Not covered:
a descendant that outlives its already-exited parent with its streams redirected away.
See `docs/adr-027-child-processes-are-owned-by-the-operation-that-spawned-them.md`.

### test-prune/cli: verification debt no longer vanishes without a run — BREAKING for repos with undeclared indexed test projects

- **A symbol covered by a test project the daemon does not run stays owed.** It used to be
  dropped from the queue with a warning (the "owed-but-unrunnable" write-off above), so a
  green from the configured suite discharged tests that never ran. Now it keeps the check
  red, and the status names the project: `N symbol(s) still owed to tests in X, which this
  daemon does not run`. Only a `tests.excluded` entry with a reason removes an unconfigured
  project from the claim; a configured project is always required. A symbol dropped because
  of such a declaration is still reported as `changes-uncovered`, naming the project.
- **Exclusions resolve to the project identity the symbol index uses**, the project file's
  name, against the solution and the currently discovered projects. An alias matching two
  solution projects, a declared project discovery has not seen, or a second discovered
  project with the same file name is refused rather than guessed. A refusal leaves the debt
  owed.
- **Solutions below the repo root reconcile correctly.** Project paths are read relative to
  the solution file, so a nested solution's test projects are found and governed.
- **The per-project coverage ratchet no longer fails with SQLite error 19.** It looked up
  symbol ids and wrote them in separate transactions, so a concurrent graph rebuild could
  delete a symbol in between. Both steps now share one write transaction.
- **An edit made after a BootScan cohort seals is not retired by the full run already in
  flight**, even if the edit restores the sealed bytes. Late cohort symbols retire only at
  the revision they were captured at, over matching input trees.
- **This repository** lists `tests/Fixtures/Xunit4RunnerFixture` in `FsHotWatch.slnx` and
  declares it in `tests.excluded`, because discovery indexes its tests.

See `docs/adr-026-test-debt-waits-on-every-covering-project-a-declaration-can-remove.md`.

### core/test-prune: the last three walks stop reading an unreadable directory as an absent one — BREAKING (API)

`SafeWalk` already reported the directories it could not see, but three paths still
turned "I could not look" into "there is nothing there", or threw:

- **`projectStructureHash` did not move over an unreadable directory.** It was built on
  the best-effort walk, so a directory it could not list contributed nothing and the
  scan-skip guard replayed a project graph built from a tree it never fully saw. A hole
  is now an entry under its own path plus `/`, hashed to `ContentHash.UnhashableContent`
  — the rule `TreeHash.compute` already follows. A fully readable tree hashes exactly as
  before.
- **`ArtifactFreshness.tfmOutputDirs` threw on a mode-000 `bin/Debug`.** It was a bare
  `Directory.GetDirectories`. It now returns `Result<string[], SafeWalk.SkippedDir>`
  through the new `SafeWalk.subdirectories`. The freshness gate answers
  `InputsUndeterminable` for an unlistable `bin/Debug`, the test project's or a
  dependency's, rather than faulting or reading it as "nothing built".
  `tryApphostPresent` answers `None` ("the filesystem cannot answer", which falls back
  to the output sniff), not `Some false`, which would defer the run as "waiting on build".
- **An unreachable walk root read as a missing one.** `DirectoryInfo.Exists` is `false`
  both for a path that is not there and for one whose parent cannot be traversed. When a
  root does not exist, the walk now looks it up and yields a `Skipped` with
  `Unreadable` for a permission refusal. A root that is genuinely missing, or is a
  file, is still empty with nothing skipped.

API: `tfmOutputDirs` changes type as above. `Cache.OwnAssemblyOutputs` now returns
`Result<(string * DateTime) list, string>` (each built assembly with its mtime), and
`Cache.OwnAssembly` is removed. Its one caller now takes the newest from that list, so
one listing has one place to fail. `SafeWalk.subdirectories` is new.

### core: a deleted working directory is named once, not reported as 130 missing files

`AbsFilePath.create` and `AbsProjectPath.create` resolved relative input against the
process working directory through `Path.GetFullPath`. When that directory was deleted
under a running process (a bulk `bin`/`obj` reclaim removed the test host's own output
directory), every call site threw a bare `FileNotFoundException: Unable to find the
specified file.` from `Interop.Sys.GetCwd` — which reads as a missing source file, and
cascaded into 131 unrelated test failures that took hours to attribute.

Relative input now raises `WorkingDirectoryMissingException`, whose message names the
directory the process was last seen in: "The process working directory '<dir>' no
longer exists". It derives from `DirectoryNotFoundException`, so existing `IOException`
handlers still catch it, and keeps the operating system's error as its inner exception.
A fully qualified path never consults the working directory and keeps resolving while
it is gone. No retry: a directory that is gone stays gone.

### test-prune: a superseded restore is named before the suite runs, not after a route dies

A reused workspace could build green and then die with `FileNotFoundException: Could not
load file or assembly` on specific routes only, with the missing assembly sitting in the
output folder. Three occurrences in one day, hours each, and every time the identical tree
passed in a fresh workspace — because the symptom is indistinguishable from an application
bug.

The cause is an asymmetry between two artefacts derived from one restore. `dotnet restore`
writes `obj/project.assets.json`; only a BUILD writes `bin/<tfm>/<Asm>.deps.json` from it.
The deps-freshness gate repairs a stale restore by shelling `dotnet restore`, so it fixes
the compile — the `FS0074` error-storm disappears and reads as transient — and leaves the
runtime manifest listing the reference closure of a restore that no longer exists. The
host resolves assemblies through that manifest, never through the directory.

- The stale-artifact preflight gained a fourth case, `DepsManifestOlderThanRestore`,
  asked of the project about to run: is its `.deps.json` older than the
  `obj/project.assets.json` it is generated from? It **refuses** and names both files —
  the manifest is generated by an MSBuild target and nothing on disk holds the bytes that
  target would produce, so there is nothing honest to repair it with.
- The remedy names the two wrong answers as well as the right one. `dotnet restore` will
  not fix it (that is the whole defect), and adding a direct `ProjectReference` to
  whatever failed to load puts an entry in the manifest, makes the symptom vanish, and
  leaves the superseded restore exactly where it was.
- **Absence is never staleness, and equal is never stale.** Either half of the pair
  missing means there is nothing to compare — an old-style project, a cleaned `obj/`, a
  library that generates no manifest. A build writes the restore first and the manifest
  after it, so equal timestamps are the normal healthy shape.
- **A matching dep-content baseline can no longer certify a MISSING restore.**
  `evaluateProject` suppresses a phantom `Stale` when the dep-relevant signature matches
  the last known-good one. Nothing in that signature comes from `obj/`, so an ordinary
  `rm -rf obj/` left the signature unchanged and the project was certified fresh with no
  restore output on disk at all — then type-checked against an empty reference set. The
  suppression now requires the assets to actually be present.
- ADR-017 records the rule the two freshness subsystems were disagreeing over. `mtime` is
  correct exactly when the two files share no bytes and the question is temporal (a source
  and the assembly compiled from it; a restore and the manifest generated from it); content
  is correct when one file IS the other's bytes (a build-output copy). Neither default was
  wrong — they answer different questions.

Also recorded there: a mirror-image report — a content-identical touch of a
build-properties file wedging the gate — was measured and its causal story falsified.
The false `Stale` verdict is real, but `dotnet restore` then exits **0**
(`All projects are up-to-date for restore`) and the gate proceeds via `RecoveredOk`. What
remains is a spurious restore chain, not a wedge.

- **a check's verdict accounts for every test run it produced, not
  only the last.** A check runs the tests in several batches, each writing its own
  `.fshw/test-runs/<runId>/`, and `verdict.json` named one of them — so a reader
  following the documented procedure could land on 566 tests out of the 10,979 that
  had actually run and conclude the gate never executed their work. Three readers did
  in one session; in every case that could be checked afterwards the tests had run and
  passed. `verdict.json` now carries `runs[]` (every batch, graded run first) and
  `suites[]` covers all of them; the daemon's `test-scope` declares its session run
  ledger as `runIds`; the check attributes runs by difference against a baseline read
  before its scan. `runId` is unchanged and still names the run the verdict was GRADED
  from. See
  [ADR-018](docs/adr-018-a-checks-evidence-is-every-run-it-produced.md).

### test-prune: an observation is not a debt — a phantom obligation stops costing a whole suite

A cycle that changed a file nothing has ever traced at runtime wrote a runtime-coverage
obligation naming **no project**. Neither question asked of that ledger could be answered
by it: the "is anything owed?" check reads `Map.isEmpty` and saw a non-empty map, so for
the rest of the daemon session the zero-affected green skip and the stale-rerun guard were
both refused; the "which projects does the debt select?" read got nothing, and an empty
selection means *every configured project, in full*. A debt nothing could select and
nothing could discharge, paid for with a whole suite — and the only trace it left was a
log line naming a cause that was not the real one.

- **Only a file that obligates at least one project enters the runtime-coverage ledger.**
  `selectByRuntimeCoverage` still reports every changed file (callers depend on that); the
  merge no longer turns a file with an empty project set into an entry. A cycle that finds
  nothing to add also cannot *discharge* a standing obligation — that remains the job of
  the run that covered it.
- **A full-suite widening now names, attributes and counts its cause.** The single fixed
  sentence `No affected classes (cold start / pending queue) — running all tests` named two
  causes out of five, was printed over runs that were neither, and claimed "all tests" for
  runs that were a couple of force-run projects. It is replaced by every applicable cause —
  no session baseline yet, N queued symbols, runtime-coverage debt over N files naming N
  projects, an unreadable ledger, N outstanding failures — plus what will actually run.
- **A widening nobody can attribute is now loud.** If zero classes are affected and
  *nothing* is owed, the skip should have discharged the cycle for free. That combination
  now logs a warning naming the cost, instead of quietly running a suite. This is the alarm
  for the same hole being re-opened by a different arm: the failure mode is silence, not an
  error, which is how the phantom obligation above survived twelve full-suite reruns
  without leaving one attributable line.
- `tests/FsHotWatch.Tests/TestPrunePluginTests.fs` pins the ledger invariant across *every*
  transition that can produce one — merge, retire, prune, and a save/load round trip — so a
  new arm that admits an obligation naming no project fails there rather than in a gate run
  days later.

- **a verdict read while a run is in flight can no longer return the
  previous run's green.** The verdict file is stamped only at completion, so mid-run it
  holds the PREVIOUS run's result — and over an unchanged tree that result parses, its
  `treeHash` and producer match, and it reads green. Under continuous verification that
  is most reads, not an edge case.
  - A run now CLAIMS the repo for its duration: one file per invocation under
    `.fshw/in-flight/`, written by the run bracket before anything starts and released
    inside the one finalizer every exit passes through, AFTER the verdict is on disk.
    Both transports (daemon-backed and `--run-once`) go through that bracket.
  - `fshw verdict` reads those claims — still no socket, no daemon, no run triggered —
    and reports **exit 6** with `"inFlight": true` when a claim is held by a run OTHER
    than the one that published the verdict. The join is the invocation id the verdict
    already records (`attribution.invocationId`), so it is exact and needs no clock.
  - 6, not 4, because the consequence differs: 4 means "the code moved, re-run"; 6 means
    "the answer is being computed, wait". Every existing staleness answer is untouched —
    the in-flight question is asked ONLY where the verdict would otherwise APPLY, so a
    moved tree is still 4 even during a run, and a missing verdict is still 5.
  - `inFlight` is additive beside `applies` in the unchanged `fshw-verdict-report-v1`
    envelope, and is emitted on every case: a consumer reading only `applies` gets
    `false` mid-run without being taught anything.
  - A crashed run does not wedge a workspace: a claim whose process is provably gone is
    abandoned and reaped by the next command. Every unknown — a foreign host whose pids
    cannot be probed, a claim file this build cannot parse — leans "in flight". What is
    unknown is WHO is running, never WHETHER anyone is.
  - `confirm`'s fast path (`priorConfirmation`) still reuses a full-suite green earned
    over this tree by this binary while a run is in flight, deliberately: its question is
    whether the evidence was EARNED, and a later run cannot un-earn it. The wire still
    refuses. See ADR-019.

- **a broadly red suite no longer kills the check that ran it.** The
  daemon's diagnostics reply was `failing tests × captured project output` characters,
  because the test-prune plugin attached the whole run's output to every parsed
  per-test failure. On a measured incident — 2,416 failing tests, a 48 MB capture — that
  reply was ~45 GB, which no serializer can build; seven merge gates that had already
  BUILT, RUN and COMMITTED their evidence died on that last call and published nothing,
  leaving an earlier run's verdict standing as if it were current.
  - A per-test failure carries its failing line and no detail. The project-wide capture
    was one string repeated per test, is rendered by nothing, and is on disk in full at
    `.fshw/test-runs/<runId>/<project>.output.log`.
  - `ErrorLedger.Transport` bounds every mirror of the ledger — the IPC reply and the
    on-disk `.fshw/errors` files — with one per-field cap and one response-wide `detail`
    budget. Entries are trimmed, never dropped: the count and the severities are what
    the exit code and `reddenedBy` are computed from. An entry whose detail did not fit
    says so rather than reading as having none.
  - An out-of-memory fault now names the process that HAD it. A daemon-side OOM (or the
    JSON transcoder's overflow on an over-large string) was previously reported as "the
    fshw CLI ran out of memory", which sent two hours of investigation at a healthy
    client; it is `IpcFault.DaemonOutOfMemory` with its own headline and hint, and
    neither restarts the daemon.
  - **New exit code 7** for `check`/`confirm`: the daemon SETTLED and the CLI then
    failed before it could receive the result. Distinct from 2 because the remedy is
    opposite — 2 says "nothing was verified, spend the time", 7 says "the time was
    already spent, the run's output is under `.fshw/test-runs/`". It publishes a verdict
    like every other terminal, so a finished run never leaves the previous one's
    standing. See [ADR-020](docs/adr-020-a-reply-is-a-sum-not-a-product.md).

- **a cold or forced scan is no longer mistaken for idleness — the
  daemon cannot shut itself down while it is analysing.** Idle-exit's notion of
  "busy" was a bare bool over two signals — plugin mailboxes in flight, and
  connected verdict waits — and a cold `fshw check` raises NEITHER for its first
  minutes: the FCS check tiers are not plugin mailbox work, and the client's
  verdict wait is only bracketed after discovery admission. Under the 2-minute
  memory-pressure floor a working daemon therefore terminated itself mid-scan,
  and the caller exited 2 with no verdict.
  - `ScanActivity` gives the scan agent a LEASE, held for the whole span of
    `performScan` — re-discovery, preprocessors, build settlement, the FCS tiers,
    verdict signalling — and released by `try/finally` on completion, exception,
    and cancellation alike, so a failed scan cannot pin the daemon alive.
  - The idle decision is typed: `IdleExit.IdleInhibitor` names each reason
    (`PluginBusy`, `VerdictWait n`, `ScanInFlight Cold|Forced`) and `runTick`
    returns a `TickOutcome` instead of a bool. A tick whose window has elapsed but
    which finds work in flight now LOGS what held the daemon up, which is the
    audit line the incident could not produce.
  - The heartbeat gains the same leg, so the "a run is in progress" file keeps
    beating through cold analysis instead of going silent during the longest
    phase of real work.
  - The pressure floor still sheds a genuinely quiescent daemon: a test drives
    the scheduler past the shortened window with a lease held (no exit) and again
    after it is released (exit).

- **the cold-scan retry bound has a named outcome, and every scan
  records what it cost.** The retry budget was already bounded at three extra
  rounds, but exhausting it returned a bare count that the caller folded into a
  total — indistinguishable in the code from "nothing to retry", which is how
  thousands of repeated FCS checks in one gate run stayed invisible.
  - `ScanCheckOutcome` is `AllChecked extraRounds` or
    `BudgetExhausted(files, extraRounds, budget)`; reaching the bound now logs the
    budget, the rounds spent, and the files given up on. Tests pin the exact
    ceiling (attempts = 1 + budget, for every budget).
  - `ScanMetrics` appends one JSON-Lines record per completed scan to
    `<repo>/.fshw/scan-metrics.jsonl`: generation, kind, duration, files
    registered/checked/unchecked, retry rounds, RSS, managed heap, gen-2
    collections. A later run reads the same file and compares;
    `ScanMetrics.fitRetention` fits RSS against generation and reports the slope
    as a fraction of the first generation's RSS, against the 10%-per-generation
    bound — `WithinBound` / `ExceedsBound` / `NotEnoughData`, never a threshold
    relabelled as proof of a leak. `FSHW_SCAN_METRICS_GC=1` forces a collection
    before each sample so the figure is post-GC retention rather than a live heap.
  - Measured, five generations over this repository (160 files, real FCS, forced
    GC before each sample, macOS 2026-09-04): post-GC RSS 1.731, 1.804, 1.776,
    1.864, 1.894 GB — a fitted +38.6 MB per generation, **2.2% of the first
    generation's RSS per generation, within the 10% bound**. The managed heap is
    flat over the same run (1.566 → 1.588 GB, +0.30% per generation), so what
    grows is native FCS state, not managed allocation. This is a measurement, not
    a leak finding.

- **the per-file caches are content-addressed, and a store is shared
  between the workspaces of one repository — so a freshly created workspace starts
  warm.** Nothing about WHICH checkout a file was read from reaches a cache key any
  more:
  - Every per-file cache key names its file REPO-RELATIVELY (`CachePathIdentity`),
    across the plugin framework's composite key (which becomes the on-disk entry's
    file name), the format-check merkle (path AND `.editorconfig` labels), the lint
    merkle and the analyzers merkle (including the analyzer directory hash). Two
    checkouts of one repository now mint the SAME key for byte-identical content.
    Each plugin's salt is bumped (`format-check-pinned-tool-v3`, `lint-merkle-v2`,
    `analyzers-merkle-v4`), so entries written under the old absolute-path keys are
    orphaned rather than misread.
  - `CheckCache.getProjectOptionsHashRelativeTo` names in-repo paths relatively in the
    compiler-options hash — the recorded prerequisite for a single shared daemon,
    which would otherwise hold one disjoint compiler snapshot per workspace of
    identical code. Out-of-repo references (the NuGet cache, the SDK) stay absolute:
    they are machine-local, and on one machine they are identical for every workspace.
    `CheckPipeline` takes an optional `repoRoot`; without one the hash is exactly what
    it was.
  - A second, BOX-WIDE store lives outside every checkout, under `$FSHW_CACHE_HOME`
    (else `$XDG_CACHE_HOME/fshw`, else `~/.cache/fshw`), namespaced per REPOSITORY by
    `RepoIdentity` — which reads jj's `.jj/repo` workspace pointer or git's `gitdir:`
    worktree pointer as a directory-layout question, with a per-checkout fallback when
    neither is recognised, so an unknown layout means "no sharing", never "sharing with
    the wrong repository".
  - `CacheResidency` decides, per plugin, which store an entry lives in. It is an
    ALLOWLIST and it fails closed. **Shared:** `format-check`, `lint`, `analyzers` —
    each a pure function of the inputs its key names, each producing diagnostics only.
    **Deliberately NOT shared:** `build` (a cached verdict asserts artifacts a fresh
    checkout has not produced — and its `replayBlockers` gate already refuses such a
    replay), `test-prune` (a cached green asserts a test process that did not run
    here), `coverage` (declares no key) and `file-command` (an arbitrary shell
    command's effects are unmodelled). An unclassified plugin is workspace-local.
  - Entries are PORTABLE, not merely their keys: every file path an entry names is
    stored `repo:`-relative and rebound into whichever checkout reads it back, so a
    replayed finding lands on the right file. A path that cannot be honestly resolved
    here reads as a MISS. Entry format bumped to 4.
- `ITaskCache.Lookup` returns a typed `CacheMissReason` beside the
  result, so a cold start says WHY: `NoEntryForKey`, `InputsChanged [labels]` (the
  merkle inputs that actually differ, named), `InputsNotComparable`, or
  `UnreadableEntry`. Each entry persists the per-label digests of the key that minted
  it, so the diff works against an entry another workspace wrote. `TryGet` is retained
  and is defined in terms of `Lookup`, so the two cannot disagree about hit or miss.
- `FsHwPaths.atomicWriteAllText` gives each write a unique temp name. With a store
  shared between two daemons, two processes can be mid-write to one entry path, and a
  single fixed `.tmp` name let them truncate each other's partial file.

- **Database and socket outages no longer masquerade as TestPrune recall
  misses.** The alarm and metric now share one typed run receipt: non-executing
  outcomes, incomplete reports, and any failed row carrying an Npgsql/socket
  fully qualified exception in a structured trace/stack/exception field produce
  an explicit non-answer. String, object, and array field shapes are supported;
  names and assertion messages cannot trigger it. Complete assertion-only
  failures still report genuine misses of any size.

- **xUnit 4 test projects now produce authoritative CTRF evidence.** TestPrune
  reads the restored runner version and uses that family's report switches;
  xUnit 3 remains supported, while missing, malformed, conflicting, or unknown
  runner metadata fails closed instead of guessing a fatal command line.

- **Case 2:** `fshw invalidate` clears every cached plugin task
  result for the current workspace through the live daemon. The RPC is bounded by
  the common deadline and acknowledges completion, while the F# compiler service
  remains warm. Repository-side clean commands can now remove `bin/`/`obj/` and
  invalidate fshw without the ineffective stop/restart cycle.

- Exclude CoverageRatchet's own portable-PDB sources from FsHotWatch coverage and
  remove stale floors for three deleted FsHotWatch source files. Release gates now
  fail only on live first-party coverage floors.

- **Release reliability:** pin FsSemanticTagger 0.14.0-alpha.7 and
  CoverageRatchet 0.15.0-alpha.14 so completed CI runs with skipped or neutral
  matrix jobs no longer stall or falsely fail guarded releases.

- **** coverage-derived source-file → test-project evidence is
  unioned with TestPrune's AST selection. Project identity survives collection,
  integration suites may opt into impact collection without the consumer
  ratchet, and missing/stale complete evidence widens instead of narrowing.

`check-reach` and the persisted verdict's `checkComparison.conditionalFailureRecall` now
include measured failure recall for full-suite `confirm` evidence:
`reached / total` observed failing tests, with a correctness threshold of 100%. Zero
failures is recorded as not measurable rather than vacuous 100%, and the field is
explicitly limited to observed failures—not general relevance recall.
The measurement is accepted only when the `check-reach` receipt names the exact run
graded by the verdict; missing or mismatched run identity is recorded as not measurable.

- fix: package releases now follow project-reference dependency levels and wait
  for each exact version to become restorable from NuGet before tagging a
  dependent lane. The CLI remains last, so it cannot publish references to core
  or plugin versions that NuGet has not made available yet.

### release: the publication barrier waits long enough for nuget.org to index

`scripts/wait-for-nuget.fsx` gave up after 20 × 15s = 5 minutes. nuget.org routinely
takes ~15 minutes to make a freshly pushed version restorable, so the barrier failed
closed on ordinary green releases and each one had to be resumed by hand. The default
is now 80 × 15s = 20 minutes; `FSHW_NUGET_PROBE_ATTEMPTS` and
`FSHW_NUGET_PROBE_DELAY_MS` still override it. The give-up message reports the
attempts and the MEASURED elapsed wall-clock time, not the configured budget, and
says which reading is likely: a green Release run means index lag (re-run
`mise run release` to resume from this stage); anything else means the package was
never published. Fail-closed is unchanged.

### release: the publication barrier verifies a dotnet TOOL by installing and running it

`FsHotWatch.Cli 0.14.0-alpha.30` was published, indexed, and publicly downloadable. The
barrier that is supposed to prove that failed all twenty attempts and reported it as
unpublished. `scripts/wait-for-nuget.fsx` probed every package by writing a throwaway
project with a `PackageReference` to it — a shape a `PackAsTool` package is structurally
incapable of satisfying, so NuGet answered `NU1212` ("DotnetToolReference project style
can only contain references of the DotnetTool type"), the loop read that as "not there
yet", and a successful release was called a failure. A gate that goes red on success is
a gate people learn to ignore.

- A project with `<PackAsTool>true</PackAsTool>` is now probed with **`dotnet tool
  install`** at the exact version, into a disposable `--tool-path`, against a sealed
  single-source `NuGet.Config` with a private `NUGET_PACKAGES` and HTTP cache. A local
  overlay or an already-warm global package folder cannot make the probe pass. Libraries
  keep the exact-version `PackageReference` restore.
- **Installing is not the check.** `dotnet tool install` exiting 0 proves bytes arrived.
  The barrier now also requires that the command the project DECLARES in
  `<ToolCommandName>` is the command the package ships — a shim of that name, executable,
  a `DotnetToolSettings.xml` under `tools/<tfm>/any/` declaring it, its entry assembly
  present — and that running it succeeds. A tool project with no `<ToolCommandName>` is
  refused before any network call.
- Each of those failures is its **own** refusal naming the artifact that was missing,
  not "the tool install failed": the shim that was not created, the settings file that
  was absent or misplaced, the command that was packaged under a different name, the
  entry assembly that was not there, the invocation that exited non-zero or hung.
- **A defect is refused once.** `NU1212`, and the SDK's own "the settings file in the
  tool's NuGet package is invalid", both mean the package was FOUND and is wrong. They
  now fail immediately and say so, instead of being retried nineteen more times and
  reported as a publication delay. A version that is genuinely not on the feed keeps the
  bounded retries, the process timeout, and the scratch-directory cleanup unchanged.
- The installed shim is an apphost: it resolves the runtime through `DOTNET_ROOT` and
  registered install locations, never through `PATH`. The probe now points it at the same
  runtime the probe itself is using, so a `dotnet` that lives outside the default location
  (mise, asdf, a CI toolcache) no longer produces a perfectly good package that "cannot
  be run".
- `tests/FsHotWatch.IntegrationTests/NuGetToolBarrierOracleTests.fs` packs a real tool
  with `dotnet pack` and probes it from a local feed — accepted — then rebuilds that same
  `.nupkg` with its packaged command renamed, and again with its entry assembly removed,
  and pins that both are refused as defects. Neither break is reachable through a
  `dotnet pack` switch, and nuget.org will not host a broken tool to probe, so the packed
  output is the only honest oracle available.

### repo tasks: every daemon-backed `mise` task materializes every configured analyzer

`mise run format` in a clean workspace died before formatting anything. The task graph
built the CLI and the house rules (`analyzers/FsHotWatch.Rules`) but not
`tools/fsharplint-shim`, and the daemon — correctly — refuses to start when a path in
`.fshw.json` `analyzers.paths` loads zero analyzers. The same command passed on any
workspace where an earlier `dotnet build` had happened to populate the shim's `bin/`, so
whether `format` worked was a function of workspace history, not of the tree.

- `build-rules` is replaced by **`build-analyzers`**: one `dotnet build` per configured
  analyzer path, in config order, as a `run` array so mise stops at the first failure and
  names the project that could not be materialized. `build` (and through it `format`,
  `status`, `check`) and `run` depend on it. `ci` already built the whole solution.
- `tests/FsHotWatch.Tests/AnalyzerMaterializationTests.fs` pins the graph to the config:
  each daemon-backed task's dependency closure builds every `analyzers.paths` project,
  exactly once, via `depends` (so it completes before the daemon command starts), and the
  list of daemon-backed tasks is derived from the file rather than remembered.
  `RepoTasks.fs` is the shared reader for `mise.toml` / `.fshw.json`, which
  `ReleaseOrchestrationTests` now uses too.
- `tools/fsharplint-shim` promotes **NU1603 to an error**. Falsifying the fix with a
  non-existent pin showed NuGet substituting a *higher* published version with a warning
  and a green build — a different analyzer at the same path, the exact drift the
  `verdictInputs` hash of that project exists to catch. A missing pin (`NU1102`) already
  failed; now a substituted one does too.
- Linux count floor for `OperationWatchdog.fs`: covered branches 21 → 20. The first CI
  run of this change measured 20/26 on a tree with no `src/` edit, against 21/26 on the
  two main runs either side of it. The floor had been pinned to one run's exact value;
  the file's own override notes say its timer-callback branches wobble under load, so
  the floor is now the minimum observed across CI runs.

Analyzer loading is unchanged: a configured path that still yields nothing is the same
`ConfigError` naming the path, and nothing is dropped or defaulted.

### format: the plugin runs the Fantomas the repository pins, and says so

Both format components linked their own `Fantomas.Core` and formatted in-process with
that library's defaults, while hosted CI ran the repository's pinned `dotnet fantomas` —
its version, its `.editorconfig`. Two formatters can only agree by coincidence, and on
2026-08-21 they did not: the local `fshw format` reported `formatted 0 files`, the next
CI run rejected four files, and nothing in the local output said which formatter had
been asked — or whether one had. `formatted 0 files` was the same text for "every
registered file is clean" and "no formatter was consulted".

The package no longer carries a formatter. Both the preprocessor and the check plugin
read the `fantomas` pin from `.config/dotnet-tools.json` and run `dotnet tool run
fantomas` from the repository root — the resolution CI's `dotnet fantomas` uses — so the
version, the configuration discovery and the ignore files are the same by construction.
Every status line says what ran:

```
format OK (12 checked) — dotnet fantomas 7.0.5 (pinned in .config/dotnet-tools.json)
formatted 0 of 312 files — dotnet fantomas 7.0.5 (pinned in .config/dotnet-tools.json)
```

A repository that pins no `fantomas` is **refused, not greened**: the check plugin's
status is `format check refused: <manifest path> pins no fantomas — dotnet tool install
fantomas …`, its cache key is `None` so the refusal is re-earned on every event, and
`fshw format` replies `format refused — …`. The daemon logs the resolved pin at
registration, or the error. The check cache key now covers the pinned version and every
`.editorconfig` above the file beside the source bytes, so a pin bump or a config edit is
a miss rather than a replayed `format OK`.

The regression is pinned by tests that run the real pinned tool from a temp repository
carrying a copy of this repository's manifest: a `--check` run through `ProcessHelper`
is the oracle, and the plugin's verdict, the preprocessor's rewrite and the evidence line
must all agree with it on the exact shape from the report (a fully-applied call split one
argument per line, which pinned Fantomas joins). A second set substitutes a recording
runner for the process and proves the plugin hands over the manifest's version and
`--check "<file>"`, refuses with the typed reason when the pin is absent, and renders an
unrestored pin with `dotnet tool restore`.

**Exit codes and wire shapes.**

- `IFsHotWatchPreprocessor.Process` now returns `Result<PreprocessResult, string>` —
  `Modified`, `Considered` and `Evidence`, or the reason the pass could not run. The old
  `string list` could not tell "nothing needed rewriting" from "nothing ran".
  `PluginHost.RunPreprocessors` returns `PreprocessorsRun` (`Modified`, `Lines`,
  `Evidence`, `Refused`); a refusing or throwing preprocessor is a `Failed` status.
- **`fshw format` can now print `format refused — …`** where it printed
  `formatted 0 files`; its success reply is `formatted N of M files — <evidence>`.
- **`fshw rerun <plugin>` now reaches every `FileChanged` subscriber**, not only
  FileCommand plugins with a pattern: `fshw rerun format-check` (in `"format": "check"`
  mode) clears the plugin's cache and re-fires it over the daemon's registered source
  set. `PluginHost.RerunFileCommandPlugin` is renamed `RerunPlugin(name, sourceFiles)`;
  `rerun format` in `"format": true` mode is refused with a message naming the
  preprocessor and pointing at `fshw format`, which is the primitive that re-runs it.
- `FormatCheckPlugin.createFormatCheck` takes the repository root as its first
  parameter (the cache key needs the pin before any context exists).

### test-prune: a changed message retains its pre-rebuild literal selection edge

An incremental scan used to discover a changed producer symbol, replace that file's
graph, and only then ask which tests depended on the change. For ordinary symbol edges
that order is correct because incoming test edges survive the replacement. A shared
literal's production edge points the other way (`literal -> producer`), so replacing a
message removed the only path from the changed producer to a test still asserting the
old prose. The selector logged one changed symbol, selected zero tests, and dropped the
symbol as uncovered.

The plugin now captures TestPrune.Core's pre-rebuild literal-node seeds before the
destructive graph update and carries those nodes through the existing durable
pending-verification queue. It does not retain stale edges: the rebuilt graph describes
current source, while the old node remains owed only until its covering tests pass.

Prior red tests are also quarantined into the next ordinary impact run. A named failing
class is unioned with the graph-selected classes; a timeout, dead host, or otherwise
unknown class scope promotes the whole project to an unfiltered run. The zero-affected
shortcut cannot skip this debt, and a daemon restart still establishes its existing
full-suite baseline before impact filtering resumes. Failure, launch, and CTRF receipts
now retain the fully qualified class identity; a filtered red retires only when its exact
failing method appears as passed in that run's complete CTRF receipt, never from a
sibling method's aggregate class green.

### core/cli: the tree hash now covers what DECIDES the check — BREAKING (verdict applicability)

**A verdict is content-addressed to the tree it verified, and that tree was never the
whole tree.** Up to `fshw-tree-sha256-v2` the hashed set was a walk of `src/`+`tests/`
plus `.fshw.json` — a list inherited from the *watcher*, whose job is a different one.
Everything that decides an answer from outside those roots was omitted. Lower a coverage
floor, edit an analyzer rule, flip `TreatWarningsAsErrors` off, and the green earned
under the **stronger** check still reported `Applies`. The failure was silent and in the
worst possible direction: weaken a check, and the verdict that was earned before you
weakened it certifies the tree afterwards.

`fshw-tree-sha256-v3` derives the set from one rule, written down in `VerdictInputs`:

> **A file belongs in the tree hash iff changing it can change what a check concludes.**

- **Tool-known, no configuration needed.** The root-level toolchain and dependency files
  — `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`,
  `global.json`, `nuget.config`, `paket.lock`, `paket.dependencies` — are hashed. So a
  repo that declares nothing still stops reusing a green across a `TreatWarningsAsErrors`
  flip.
- **Declared, for everything fshw cannot know.** A new `.fshw.json` key,
  `verdictInputs.hashed`, names your coverage floors, your analyzer rules, your
  baselines — each with a `why` a reviewer can check. `verdictInputs.notInputs` states
  the opposite decision with a `reason`, so "not hashed" is reviewable rather than an
  omission nobody noticed. See
  [Configuration](README.md#what-decides-the-verdict-is-what-is-hashed).
- **A declaration is never silently skipped.** One that cannot be honoured as written —
  no `path`, no stated reason, a duplicate, a path in both lists, a path outside the repo
  — is a hard config error and the daemon refuses to start. One that matches no file is
  hashed as *absent* under its own entry, so a typo cannot quietly restore the old
  behaviour; the hash moves when the file appears, and `verdict.json` reports
  `treeAbsentDeclarationCount`.
- **`treeHashAlgorithm` is now read, not merely recorded.** A verdict from a different
  hashing scheme is `applies: false` / exit **4**, reported as a different *scheme*
  rather than a different tree — a `v2` hash and a `v3` hash address different file sets,
  so comparing them as strings answers a question nobody asked.

**What this means for you:** every verdict written by an earlier build is now
inapplicable — that is the point, since each of them was earned over a narrower tree.
The first `check`/`confirm` after upgrading runs for real. `verdict.json` gains
`treeDeclaredCount` and `treeAbsentDeclarationCount`, so a repo can see in the artifact
whether its declaration is being honoured rather than merely written down.

### core: a kill that never ANSWERS is its own outcome, and a tree we lost is booked — BREAKING (API)

**Breaking (API):** `KillOutcome` gains a fourth case, `KillTimedOut of budget: TimeSpan`. A
consumer matching it exhaustively will not compile until the case is handled.

An earlier entry below, under "A process tree we failed to kill is no longer reported as killed",
documents `KillOutcome` as `Killed | AlreadyExited | KillFailed of exn`. That was true when it was
written and is no longer the whole type — this entry is the correction, and the reason to read it
before matching on the type.

The new case is not a flavour of `KillFailed`, and collapsing them would lose the distinction that
matters during an incident: `KillFailed` is the operating system telling us **no**, with a reason
it can name. `KillTimedOut` is the operating system telling us **nothing** — the kill call never
returned inside the teardown budget, so there is no success, no refusal, and no answer at all.
Both leave the tree unaccounted for and both fail closed; only one of them has a reason to give.

The budget exists so a teardown cannot hang a run forever. An unbounded wait there is a phase that
cannot finish, and a phase that cannot finish cannot report — so the run would never reach a
verdict at all, which is a worse failure than reporting an unaccounted tree.

**New public surface on `ProcessRegistry`,** so a tree we could not account for is named rather
than silently dropped: the `LeakedTree` record (`Pid`, `Description`, and why termination could not
be established), the `reportLeak` function, and the registry's own `ReportLeak` / `Leaks` members.
The leak list is append-only by design — a tree we could not account for is never un-leaked,
because nothing later observed would prove it died rather than that its pid was reused.

### cli: "full suite" now has to mean every suite in the solution — BREAKING for repos with an undeclared test project

`confirm` reports its scope as `{"kind":"full","ranProjects":N,"totalProjects":N}`, and a
deploy preflight authorises on exactly that field. Both numbers counted `.fshw.json`'s
`tests.projects`, so "full" meant *every suite the config named* — never *every suite in
the solution*. A test project sitting in the solution and in no gated list was not
reported as UNRUN. It was simply absent, and absent is indistinguishable from passing.

This repo was the example. `FsHotWatch.IntegrationTests` — 64 end-to-end tests — is in
`FsHotWatch.slnx`, is a runnable test project, and was in no list `confirm` read. Every
local green this repo has ever produced was `FsHotWatch.Tests` alone, and nothing in the
verdict said so.

**Every config load now reconciles `tests.projects` with the solution at the repo root
and raises a `config error` (exit `2`) when they disagree.** That is a load, not a daemon
boot: the reconciliation is re-done in the CLI process on every `check` / `confirm` /
`start`, so adding a test project to the solution without touching `.fshw.json` fails the
very next command, even against a warm daemon that never reloaded anything. The refusals:

- a solution test project that is neither gated nor excluded;
- an exclusion with no `reason`, or naming a project the solution does not contain;
- a project listed in **both** `tests.projects` and `tests.excluded`;
- a gated project the solution does not contain;
- more than one solution file at the repo root with no `tests.solution` to pick one;
- a scan that recognised nothing at all — the floor, because an empty problem list from a
  blind scan is byte-identical to the one from a fully governed repo.

**`tests.excluded` is the escape hatch, and it is first-class**: an array of
`{"project": …, "reason": …}` where the reason is required and non-blank. A declared,
reasoned exclusion is not the bug — the silence is. Every exclusion is logged on the
green path and recorded in `.fshw/verdict.json` under **`scope.excluded`**, so a consumer
reading `"kind": "full"` can see the gap instead of inferring completeness from a count.
`scope.excluded` is `null` — not `[]` — on a verdict written before the field existed:
"this verdict does not say" and "nothing was excluded" are different facts and are
different bytes.

`tests.solution` names the authority when the repo root holds more than one solution file.
A repo with **no** solution file is not reconciled at all: the full-suite claim is complete
*relative to the solution*, and with no solution there is no such claim to make. A repo
that configures no test projects is untouched — it makes no full-suite claim, and `confirm`
already refuses to build a merge verdict without one.

`FsHotWatch.IntegrationTests` is now a declared exclusion carrying its reason (it stands up
real daemons and asserts on wall-clock behaviour, so running it from inside the daemon that
IS the gate makes its timing assertions a function of machine load). It is not ungated: CI's
solution-wide `dotnet test` and `mise run test-integration` both run it.

*F# API, BREAKING:* `Verdict.create` takes the declared exclusions
(`SolutionScope.Exclusion list option`) between the tree and the outcome, and the `tests`
config record gains `Excluded` and `Solution`. See
[`src/FsHotWatch.Cli/CHANGELOG.md`](src/FsHotWatch.Cli/CHANGELOG.md).

### core/build: MSBuild's own generated `obj/` sources stop reading as edits

The artifact-freshness gate asks one question — *did a source change after the build
wrote the DLL?* — and `ProjectGraph.GetMaxSourceMtime` was answering it over MSBuild's
whole compile-item list. That list is not a list of edits. Every SDK project compiles
`obj/<cfg>/<tfm>/<Project>.AssemblyInfo.fs`, every design-time evaluation regenerates
it, and **project discovery is a design-time evaluation** — so each discovery pass
stamped every project's newest "source" strictly after the DLL the last build had just
produced, and a tree nobody had touched read as universally stale.

The gate shipped report-only for exactly this reason, and the window paid for itself.
Read back over ~40 workspaces of a consuming repo (2026-08-18..23) the logs held **2090
stale findings, 91% of them within 90 s of an `MSBuild evaluation` pass in the same
daemon log**. Promoting it to reddening on that reading would have failed essentially
every build in every workspace, on the first discovery after each one.

`GetMaxSourceMtime` now excludes build output. TestPrune's independent
`ArtifactFreshness` never had the bug — it walks under `SafeWalk.SourceExcludedDirs`,
whose own doc comment names this precise trap — so this **is** the
BuildPlugin/TestPrune disagreement the promotion criteria asked about, and the two now
answer from one shared fact (`SafeWalk.BuildOutputDirs`) rather than having been
separately taught it.

`SafeWalk.isBuildOutput` asks that question **relative to the project directory**, never
over the absolute path. Matching segments of the absolute path would classify every file
of a repo checked out under a directory named `bin` or `obj` as build output — nothing
would ever be newer than the DLL, and the gate would answer FRESH forever. Same silence,
arrived at by being more thorough. (`.workspaces/` is the live instance: jj workspaces
are full checkouts nested under an excluded name.)

**The gate is still report-only.** The corrected reading has not run against a real
repository either, and promoting a build-reddening predicate in the change that fixes it
is the mistake the flag exists to prevent. One observation window on the corrected
detector comes first.

Also here, and the reason this was invisible for two releases: every test of this gate
built its fixture through `RegisterFromFsproj`, a path no live daemon takes. The
fixtures now register the way `Daemon.fs` does — `RegisterProject` +
`RegisterProjectOutput`, from what MSBuild reported — and carry the generated `obj/`
compile item a real project has, so the tests fail for the reason production would.

### cli/test-prune: a killed test host is an ABORT, and stops reading as a mass regression

Under CPU load the gate returned large numbers of failures at 0ms. A 0ms failure is a
test that **never ran** — the host was killed and everything it had not reached was
written out in exactly the shape of a test that ran and failed. The gate then reported
`N failed`, exit `1`, `red` in `.fshw/verdict.json`, and a console list of test names.
Every surface asserted a definite negative about code that had not been tested at all,
and each occurrence cost hours of investigation into code that was fine.

The discriminator is the exit code, and only the part of it no runner chooses: .NET on
Unix reports a child terminated by signal N as `128 + N`, so `137` (SIGKILL, the OOM
killer or a reaper) and `134` (SIGABRT, the runtime aborting on an unhandled exception)
mean *the host did not finish*. Microsoft.Testing.Platform's own exit codes are single
digits, so a genuine mass failure can never be mistaken for one — that direction is
asserted as explicitly as the first.

What changed, given that fact:

- A signalled host is classified as an abort **regardless of any CTRF report it flushed
  on the way down**. Reading that partial report as the verdict is what minted the
  phantom regression.
- The abort has its own console report. It never prints the "N test(s) failed" headline,
  it says NOTHING WAS VERIFIED first, and it labels the transcript as a transcript.
- **`fshw check` / `confirm` exit `2`, not `1`**, and `.fshw/verdict.json` records
  `outcome: "incomplete"` with a reason naming the signal and the projects. If you branch
  on `red` to mean "a test broke", a killed host stops matching. A real failure beside an
  abort is still `red` / exit `1`.
- **No retry was added.** An automatic retry cannot tell a host killed by a busy box from
  one that aborts every time because something is genuinely broken, so a loop that
  retried until it got a verdict would turn a real crash into a slow green. The abort is
  reported honestly, once; the reader is the one who can see whether the machine was busy.

### docs: the replacement for `isPassed` is now something you can copy

`TestResult.isPassed` was deleted this cycle and `TestResult.verdict` /
`ProjectVerdict` put in its place. That distinction — `NothingVerified` is neither a
pass nor a failure — was documented on the type and in the changelog, and nowhere a
reader could run. `docs/writing-plugins.md` now has a **Reading a test run's results**
section: the three cases in a table, why there is deliberately no "did not fail" bool
(`not verifiedGreen` is true for a zero-match project too, which is right for a gate and
wrong for a report), and why the run-level question is `Verification` rather than a
`Map.forall` over the per-project bool — that fold is vacuously true for an empty map.

The code in it is sourced from `examples/PluginExample/PluginExample.fs`, which is
compiled by the solution with `TreatWarningsAsErrors`. So the example now exercises
`TestResult.verdict`, all three `ProjectVerdict` cases and `TestResult.verifiedGreen`:
re-shaping any of them breaks the example build before it can rot the docs.

### refactor: three places where two tickets had solved the same problem twice

No behaviour change, no message text change — these are the seams left by four tickets
landing in the same files over one day:

- **build** — `verifyArtifactsFresh` and `artifactCoverageGap` walked the project graph
  separately, each with its own copy of the same three-way freshness rule; the code
  admitted it in a comment. One walk now answers both.
- **cli** — the daemon and `--run-once` paths each carried the same six-arm match over
  `CheckOutcome`, so both had to add their arms twice.
  One `CheckProse.explainOutcome` now serves both.
- **cli** — the "which causes are not about this tree?" filter existed three times, one
  per surface, which is three chances for the count deciding exit 1 vs exit 3 to disagree
  with the causes printed beside it.

### core/test-prune: "ran zero tests" stops being a string on a passing result

Zero-test-ness was not a state in the type system. A filtered run whose filter matched
nothing was stored as a PASS carrying a magic output prefix, and the fact was recoverable
only by re-deriving it with a string comparison. `TestResult.isPassed` answered TRUE for
it — deliberately, because per PROJECT a filter that names no class in the Integration
project is not that project's failure. But that made "we verified nothing" a sub-case of
"we passed" at every fold that reached for the predicate, and each aggregator had to
remember, on its own, to ask a second question. Three did. Two did not, and one of those
could mint a **cacheable** green that replayed on a later build.

Naming the two remaining holes fixed those two. It did not fix the shape, and the shape
produced another: the per-symbol green-commit discharged a changed symbol's test debt
whenever every project covering it "passed" — including a project whose impact-derived
class filter had matched zero tests. The symbol left the pending-verification queue
having been verified by a run that executed nothing. The repo's own analyzer rule could
not see it: the predicate sits behind a `match` inside a lookup lambda, and the rule's
allow-list had that exact shape written down as sanctioned.

`TestResult.isPassed` is now **deleted** (see [`src/FsHotWatch/CHANGELOG.md`](src/FsHotWatch/CHANGELOG.md),
**BREAKING**). In its place `TestResult.verdict` returns a three-case `ProjectVerdict` —
`Verified`, `Refuted`, `NothingVerified` — so a fold cannot sweep "nothing ran" into
either side without writing it down, and the one bool that ships (`verifiedGreen`) is
TRUE for `Verified` alone. Every fold in the tree became a compile error and was decided
in place, with the reason at the call site.

The analyzer rule survives, retargeted and with its own premise struck: it used to open
by asserting that no signature could distinguish the two questions while one predicate
answered both. That was false, and believing it is why the fix was a detector for three
releases.

Also in this area, both found by attacking the fix rather than reading it:

- A test project **killed at its timeout** exited `0` from `fshw test-rerun` (see the
  exit-code callout above).
- The older-daemon fallback greened a **mixed no-op** run — one project matched nothing,
  another never ran — because it only recognised the all-zero-match shape.

`test-rerun` also now prints **total / succeeded / failed for every project it ran**, on
every outcome including the green. Those counts existed only in `daemon.log`, so the one
line that separates a real pass from a vacuous one required going to look for it. A
project that produced no readable report says so rather than printing zeros.

And a `test-rerun` refusal now **names the filter it used and every project it searched**,
rather than a project count and a pointer at `fshw status test-prune`. The three causes of
a zero match — a typo, a renamed class, and a filter aimed at projects that do not contain
it — are indistinguishable without those two facts, and telling them apart from the
message is the whole point of the message.

### build: a cache hit may not assert freshness it has never confirmed

`check` could wedge and stay wedged. The build cache key is a content merkle over
SOURCES, so it is structurally blind to what happened to the OUTPUTS: a file rewritten
to byte-identical content with a new mtime (a formatter's no-op pass), a `bin/` written
by another workspace, or a fresh `jj workspace add` with no `bin/` at all all leave the
key unmoved. The stored `BuildPassed` replayed as `built N projects (cached)` without
running, TestPrune's freshness gate compared mtimes, correctly found the output older
than its source, and deferred every affected project as `waiting on build`. Both sides
were right, neither moved, and because nothing in the loop depended on the previous
attempt, re-running `check` reproduced it verbatim — for as long as you were willing to
keep re-running it.

`BuildPlugin` now runs the same artifact verification the real-build path runs
(`verifyAndDemote`) before it will serve a cached result. Stale or missing outputs
suppress the LOOKUP only — the store still happens, so a recovered build is cached
again immediately and the inner loop keeps its cache. Cache-hit and real-build are now
indistinguishable to downstream plugins, which is what the wedge report asked for and
what the earlier fix had given only `confirm`.

Cost is a stat per project, ordered BEFORE the merkle, so the bypass path skips the
SHA-256 of every source file — the wedge path is now cheaper than the warm path, not
dearer. No repo is newly condemned to rebuild-every-time: one whose artifacts fail this
predicate after a build was already being demoted to `BuildArtifactsStale`.

Also: `waiting on build` no longer says only "re-run once the build settles" — the one
instruction that could not work. It now names `fshw confirm` as the escape and says
that restarting the daemon is not one (the task cache is on disk and survives `stop`).

**Two follow-ups, and one of them is a warning rather than a fix.**

The gate matched `FileChanged` alone, and so did `force-rebuild` before it. A build
plugin configured with `dependsOn` buffers file changes until its dependencies report
and starts its build from the `CommandCompleted` that satisfies the last one — so for
exactly those repos the lookup that decides whether a build runs was ungated, and
neither `confirm`'s forced rebuild nor the artifact re-verification reached it. Every
event that READS the cache is now gated; only the store arm is exempt.

And the freshness check now says when it examined nothing. `verifyArtifactsFresh`
returns the projects it found stale, so "nothing is stale" and "nothing could be
looked at" are the same value; a graph that stops yielding build outputs switches the
guard off while every run stays green. It now names each project it could not examine
and why, once per plugin instance, on the `build` log channel. **Read that line if it
appears: today a live daemon prints it about every project it has.** A TargetFramework
reaches the graph only via `ProjectGraph.RegisterFromFsproj`, which nothing outside the
test suite calls — the daemon registers projects through `RegisterProject`, which
records no framework — so `GetCanonicalDllPath` answers `None` in production and this
plugin's artifact freshness, replay gate and post-build demotion alike, has never
examined a real artifact. Teaching the graph MSBuild's actual target path is the fix,
and it deserves its own change: it switches on a build-reddening path that has never
run outside tests.

Measured, because the acceptance asked: the gate costs 0.40 ms on this repo's own
graph (12 projects / 135 files, minimum of 50 interleaved lookups) against a merkle
that hashes the same tree in 9.7–11.4 ms — about 4% on a warm lookup, and smaller than
the merkle's own run-to-run spread. A warm no-op check still serves its cache.

### test-prune: stale build output is caught before the suite runs, and repaired

A stale test-output dependency used to surface roughly three minutes into a run.
The freshness gate itself was right — it refuses to run `--no-build` against bytes
that do not match the sources — but its only call site sat inside the per-config
body of the PARALLEL run loop. A project in group A had already run its suite and
written its report before group B's staleness was even looked at, so the result was
a partial-execution red that reads like progress. It was hit three times in one
day, and the third trigger was a plain `jj` merge of `main` into a workspace: no
edit at all, just a working copy rewritten under a live daemon.

The comparison is pure file I/O and takes milliseconds, so it now runs as a
PREFLIGHT over every configured project before anything launches. If anything is
stale, nothing spawns.

It also repairs what is provably repairable. When a dependency assembly or fixture
in a test project's output dir holds bytes that no current build output holds —
MSBuild's incremental copy comparing equal timestamps and skipping the copy — the
preflight writes the origin's bytes across, re-reads them, and lets the run
proceed. Exactly that one case is repaired: a stale COMPILE and an unreadable
project file are refused instead, because there is no file on disk holding the
bytes they need and inventing them is how silent degradation starts.

Every repair is logged by name AND recorded to `.fshw/test-prune/stale-heals.json`,
which drives a circuit breaker: ten repairs of one file inside two days stop being
a repair and become a finding, so the run refuses and names the file and the count
rather than absorbing the inversion forever. The breaker gates the REPAIR, not the
run, so a tripped breaker on a clean tree changes nothing — and its message names
its own reset (delete the ledger; the window also ages out on its own).

Refusals now state a remedy. Every one names `dotnet build`, and the copy case adds
that a timestamp-inverted copy needs `dotnet build --no-incremental`. None of them
says "stop the daemon": the task cache is file-backed and survives a restart, so
that folk remedy never cleared anything by itself.

### cli: a shortened agent summary now says what it dropped

The agent status line is a fixed-width surface and still truncates to 80
characters, but a bare `...` is indistinguishable from prose — a reader seeing
`4 waiting on build (tests did not run): Intelligence.Build.Dev.Tests, Intelli...`
has no way to tell a shortened list from a complete one. Truncation now states the
omitted count instead, and the untruncated detail is in the ledger entry and log
where the remedy also lives.

### cli/test-prune: a run that tested nothing no longer renders as a ✓

`fshw check` on a run that selected ZERO test projects printed
`✓ test-prune — 0 passed, 0 failed in 0 projects` and then, correctly, refused to
certify it (exit 3 — NO VERDICT, "the tests that ran were no tests ran"). The
verdict was sound; the plugin line was not. A reader scanning glyphs saw success,
and only the exit code disagreed.

Such a run now records `NOTHING VERIFIED: 0 test project(s) ran, no test executed`
as its verdict summary, and every surface refuses it a green: compact and verbose
render `⚠` instead of `✓`, agent mode tokens it `warn` (so `next:` points at
`status`, never `done`), and `plugins[]` in `.fshw/verdict.json` records `warn`
instead of `ok`.

The plugin STATUS stays `Completed` on purpose — nothing failed, and reporting a
failure would turn the honest exit 3 (no verdict) into an exit 1 (failures found).
The refusal is asked of `RunVerification`, so it keys on "did anything execute?"
rather than on any one selection bug.

**Where this rule does NOT yet hold, stated rather than implied.** `nothingVerified`
is a marker a plugin *sets*; it is not something the framework can infer. A plugin
that verifies nothing and does not say so still renders a `✓` — and two paths in this
very release are exactly that: format-check's `no files to check` (below) is prose
where this is structure, and test-prune's pure-`waiting on build` terminal reports
`Completed` with a clean ledger. Both are one call to the constructor above, but both
flip a glyph green→warn, so they are being landed with their own regression tests
rather than slipped into a release-prep pass. Making the marker impossible to forget
means moving the fact into `RunVerdict.create`, which is a wire *and* cache-format
change and is deliberately not bundled here.

### format-check: a cached verdict can no longer claim files its key never covered

This is the `File = None` (whole-run entry) half of the cache scope rule. Format-check subscribes to
`FileChanged`, which the framework keys as a **whole-run** entry, so its stored verdict
replays **verbatim** — the derive-from-ledger path only ever reached
per-file entries. Verbatim replay is honest only when the summary is a function of the
key, and the key is a content merkle of *that event's files*. The summary counted
`state.Unformatted`, the whole-session accumulated set.

So an entry minted for one clean file, in a session where a *different* file was
unformatted, stored `1 files need formatting` — and replayed it, unchanged, into a later
session whose ledger was empty and whose verdict was green. Reproduced against the real
plugin: replayed `"1 files need formatting (cached)"` where a cold run over the same
bytes says `"format OK"`.

The summary now states what the run it is keyed on actually checked — `3 of 12 files need
formatting`, `format OK (12 checked)` — so a cache hit says exactly what running it says,
the invariant already stated for the build cache. The scope rule (*a
cache entry may only assert facts derivable from its key's scope*) is enforced rather than
weakened, and no framework, plugin-API or cache-format change was needed. The two
mechanisms the ticket proposed — a general per-plugin "summary is ledger-derived"
capability, and a narrow framework-side special-case — were measured and rejected in
`docs/adr-014-a-plugin-summary-is-scoped-to-its-cache-key.md`.

The whole-session view is unchanged where it stays live: every unformatted file is still an
error-ledger entry, and the `unformatted` command still answers with the accumulated set.
A run that compared nothing now says `no files to check` rather than `format OK`.

### test-prune: the freshness sidecar's verdict over an emptied index is a decision, not a by-product

`.fshw/test-prune/file-freshness.json` carries no schema version and sits beside a
`test-impact.db` that deletes and recreates itself on a `SchemaVersion` bump — the same
shape that let `pending-verification.json` discharge real test debt as a zero-test green.
Measured against a real recreate rather than a simulated one: the
sidecar survives, still saying `Clean` about rows the index no longer holds.

**No behaviour changed**, because that case was already resolving the right way —
diffing against an empty row set makes every symbol read as added, which *widens* the
run. What was missing was anything saying so. The widening fell out of `detectChanges`'
handling of an empty list, and a refactor that gated `Clean` on stored rows existing (the
way `Unknown` already is) would have flipped it to under-testing with no test failing.

The sidecar's verdict plus one structural fact — does the index still hold rows for this
file — now resolves through `FileFreshness.trustStoredRows` to a named `StoredRowTrust`,
and `EverySymbolIsNew` is the arm a recreate lands on. `Database.WasRecreated` is
deliberately not an input: it is also true for a first-ever creation, so it cannot tell a
schema bump from a fresh clone, and it says nothing about an individual file.

### tests: a watched-dir fixture, and FSHW-WAIT-001 to keep the flaky shape out

Two tests flaked on the same shape: `Thread.Sleep(100)` to "give the watcher a
moment", ONE write, then `Assert.True(signal.Wait(5000))`. On macOS a brand-new
temp directory carries 4-20s of FSEvents cold-start latency, so the write that
mattered could land before the watcher was live and never be reported at all.
The immediate fix was to write repeatedly via `probeLoop`; this makes writing the
bad version impossible instead.

`tests/FsHotWatch.Tests/WatchedDir.fs` splits the lifetime in two, so a path
exists only where an unguarded write is honest:

- `UnwatchedDir` — before anything watches it. `Root` / `PathTo` / `Seed`.
- `WatchedDir` — while it IS watched. **No path is exposed.** The only mutation
  is `WriteUntil(relative, contents, observed)`, which writes repeatedly and
  returns whether the event was actually seen.

"Write once and hope" and "wait, then assert something else" are both
unwriteable now, rather than merely discouraged.

`FSHW-WAIT-001` (a fourth house analyzer, beside CLAIM/CLOCK/VERDICT) flags, in
test sources only, a `Thread.Sleep` followed by a fixed-budget event wait inside
an assertion. A deliberate sleep — asserting a NEGATIVE within a window — opts
out with a greppable `// FSHW-WAIT-001 ok: <reason>`; two exist today.

Both narrowings were measured rather than assumed: without the
"inside an assertion" clause the rule fired 13 times repo-wide, nearly all
sanctioned (teardown waits, and bounded-response assertions whose budget IS the
claim). A proposed extension to also flag the unit-returning `waitUntil` was
measured too — 3 fires, every one a deliberate teardown drain after the real
assertions, zero true positives — and declined, with the measurement and a
reopen condition recorded on the rule rather than shipping something that cries
wolf.

### A scope `check` could not read stops reporting a pass

`check` and `confirm` both refuse `NoTestsRun` — "the daemon holds no test evidence at
all" may never be a green. But that refusal was only ever *reached* when the read that
produces it succeeded. Every way of failing to read the scope — a `test-scope` command
that threw, a faulted IPC call, a reply that was not JSON, a daemon contradicting its own
project counts — collapsed into the same value as "this repo has no test projects
configured", and the inner loop deliberately tolerates *that*. So a fault on the read
path turned an exit `3` into an exit `0` on an unchanged daemon state.

The two are now different values. "There is no scope to report" (no `test-scope` command;
a run still in flight) stays tolerated by `check`. "I asked and could not find out" is its
own case, carries the reason, and is refused in both modes — a read that faulted cannot
rule out the `NoTestsRun` it may be concealing. This is `PendingVerification`'s rule
one layer up: **a ledger you could not read is not an empty ledger.**

### A run that executed nothing stops reporting a pass

Three changes with one shape: **the absence of a complaint was being read as evidence.**

`test-rerun` printed `✓ Tests passed` and exited `0` for runs that ran no tests at all.
The cause was a boolean that could not tell "no project was selected" from "every project
matched nothing" — it answered `false` to both, so an empty run became indistinguishable
from a real one and fell through to the success branch. It is now a three-state
(`NoProjectsSelected | AllZeroMatch | Ran`) carried on the wire, and both no-op outcomes
exit `3`, matching `confirm`'s existing contract: refuse to green without evidence.

The remediation differs by cause, because the available evidence differs. A run that
selected no project has discovered no test names, so it says that rather than offering a
"did you mean…" it cannot support. A filter that matched nothing ran against real
discovered tests, so it reports how many projects were searched and points at
`fshw status test-prune`.

Separately, a **red** verdict now names the failing plugin. The agent hint block listed
suites and never plugins, so a run red on `analyzers` or `format` displayed a wall of
passing test counts — seen twice in one day, misattributed both times. A non-zero exit
with no failing plugin *and* no failing suite now says `UNEXPLAINED` instead of rendering
as a tidy block.

And a finding promoted past the failure threshold now reads `[promoted from warning]`
rather than `[warning]`, which on a record stamped `severity: error` looked like a
contradiction and got a build-blocking finding triaged as non-urgent.

### A green re-run retires the red it just disproved

`fshw test-rerun --filter-class '*BrowserIntegrationTests'` re-ran those tests, they
**all passed**, and the verdict stayed **RED** — forever. The run went down as
`ProjectInFull` with the filter as an opaque passthrough string, so the launch
*request* could not describe what the run had reached, and a run that claims no reach
retires nothing. An environmentally-caused failure (`ERR_NETWORK_IO_SUSPENDED` after a
machine suspend) therefore became **permanently sticky**, with no command short of a
full-suite run able to clear it. It blocked a production deploy three times.

The launch request was the wrong witness. A run's **own CTRF report** knows exactly
which classes it executed, so that is what the coverage is now derived from: the
classes the report shows **ran and passed** in this run. The re-run-and-passed reds
retire; every other red stands.

It fails **closed** at each step, because the alternative to a stuck red must never be
a false green:

- only classes with a PASS **and no failure** in this run's report are claimed —
  a class that ran and failed stays red on its own evidence;
- a project **absent from the launch selection** (impact-skipped) is claimed by
  nothing, whatever reports exist on disk;
- a **project-level** red (timeout, errored, deferred, unparseable failure) still
  requires a full-project run, exactly as before;
- a report that is **missing, unparseable, or shorter than its own summary total**
  (the runner omits per-test entries for raw-throw failures) claims **nothing** — the
  pre-fix behaviour, reached by default.

`confirm` is untouched: a filtered run is still a filtered scope, and a merge verdict
built on one is still **exit 3**.

### `fshw --version` names the source ref it was built from

`fshw --version` now prints a second line naming the SOURCE this binary was
built from, in words — the human-readable complement to the binary-identity
handshake and the verdict's producer hash:

- a RefStamp local pack: `source ref: <change-id>.g<commit-id>[.dirty] (local ref-stamped pack…)`
- a release/CI build: `source ref: <sha> (commit metadata, release/CI build)`
- anything else: `source ref: unknown …` — stated, never guessed.

"Is my gate running my fix?" is now one command, not a `strings`-probe of a
cached DLL. The ref arrives via the version RefStamp embeds at pack time
(`X.Y.Z-ref.<change-id>.g<commit-id>[.dirty]`) or the `+<sha>` metadata
CommandTree's build stamp records for plain dev builds.

### The verdict is a FILE — `.fshw/verdict.json` and `fshw verdict`

The headline of this release. Every `check` and `confirm` now publishes its result to
`.fshw/verdict.json`, written atomically (temp + rename, so a partial read is
impossible) — **including** the runs that fail, time out, or lose the daemon mid-run,
which are precisely the moments the human-readable output is least sufficient and the
temptation to scrape it is highest.

**This is the surface agents and CI should read.** Not the progress display: that is
written for a human and it will change. An orchestrator spent two days grepping
`total:` and `elapsed:` out of it, and then wrote a 40-line unverified bash harness
that made merge decisions.

The file is content-addressed to **the tree it verified** (`treeHash`) *and* **the
binary that verified it** (`producer.hash`). Both, because a stale daemon writes a
verdict for an unchanged tree, the `treeHash` matches, and the verdict reads as
current — the provenance chain had a hole in the middle. `fshw verdict` does the
comparison for you, **contacts no daemon and triggers no run**: reading cannot perturb
the thing being read.

```bash
fshw verdict          # stdout: a JSON envelope that always states `applies`
# 0 green · 1 red · 2 incomplete · 3 unearned scope · 4 STALE · 5 no verdict
```

The exit code and the file's `outcome` are two renderings of **one** `CheckOutcome`.
There is deliberately no "agent mode" that changes what a check *means*: presentation
may adapt to the caller; semantics may not. Schema, exit codes and the tree-hash recipe
are in the [CLI README](src/FsHotWatch.Cli/); the reasoning is
[ADR-013](docs/adr-013-the-verdict-is-a-file-content-addressed-to-its-tree.md).

### `confirm` on a warm cache: a refusal despite evidence

Run `fshw confirm` twice on a **byte-identical tree** and the second exited **3 — "NO
TESTS RAN — nothing was verified"**, while the very same run's status line reported *"1
passed, 0 failed in 1 projects, full suite (cached)"*. Both described the same run. So did
`fshw check`. **Both headline verbs, on every repeat run.**

This release is about greens nobody earned. This was its **inverse**: not a green without
evidence, but a **refusal despite evidence** — because the replay dropped the receipt.

And it was worse than a dropped receipt. The second `confirm` **did** force the full suite
and **did** run it — 102 seconds, 1965 tests passed, a complete CTRF report written to
disk — and then the task cache **replayed a cached terminal over the `TestsFinished` that
carried the result**. The one handler that folds a finished run into plugin state was
skipped, so `LastCoverage` stayed empty, so `test-scope` answered *"no tests ran"*, so the
verdict refused. **`confirm` refused a verdict on evidence it had just spent 102 seconds
producing.**

One rule, in three places:

- **core** — a `Custom` message is a cache **writer**, never a cache **reader**. Its payload
  is not in the key, so a hit is a *collision*, not a proof; and it delivers work already
  done, so a replay can only *destroy* evidence.
- **test-prune** — a **process may not assert a test result it has no record of running**.
  The `BuildCompleted` key does not pin the tree (on a cold scan it is dispatched *before*
  the FCS pass, so `changed-symbols` is empty whatever the tree holds), so it may not carry
  a test claim across a process boundary. Fail closed: run.
- **cli** — `confirm` **honours a verdict it already earned**. `.fshw/verdict.json` is
  content-addressed to the tree *and* to the producing binary, and it is the **only** thing
  entitled to carry a green across a process boundary. `1m 45s → 1.4s`.

Deliberately **not** done: making the cached replay mint a CTRF receipt for the new run id.
That would manufacture merge-grade evidence from a key that cannot see the tree — the
vacuous green, rebuilt inside the fix for it.

### `fshw gate` is now `fshw confirm` — run the full suite and confirm `check` told the truth

**Migration: `fshw gate` → `fshw confirm`.** The old verb is **removed**, not aliased —
one name for one thing. (`gate` never appeared in a published package; this only affects
anyone tracking `main` or a local pack.)

`gate` named what the verb *blocks*, so it got built as a bouncer — pass/fail — and the
most valuable thing it produces was discarded as a side-effect. Its real job is to **run
the full suite and confirm that `check` told the truth.**

Running an unfiltered suite next to an impact-filtered `check` is a **comparison**, and
every disagreement between the two is a **bug in one of them**:

- *failed under `confirm`, never selected by `check`* → the selector **MISSED** a test.
  An impact-analysis bug, not a test bug.
- *passed under `confirm`, but `check` says red* → a stale red, a flake, or a
  **test-isolation defect**: a test that only passes *with company*, because another test
  sets up the state it depends on. There, `check` is the honest one and the full suite is
  the liar.

Nobody built that comparison because the name did not suggest there was one to make.
Reporting it is the next change; this one makes it obvious it is owed.

**"Full suite"** means every test project **`.fshw.json` knows about** — today,
`FsHotWatch.Tests` alone. `FsHotWatch.IntegrationTests` is in the solution but not in
`.fshw.json`, so `confirm` does not run it. It does **not** claim to run
every test in the solution.

### `confirm` is reachable without a daemon — and CI now runs it

The verb existed **only** on the daemon IPC path. `--run-once` bypasses the daemon
entirely, and `--run-once` is what CI uses — so our own CI could not invoke the very check
it is supposed to be judged by, and ran `check --run-once` instead.

That was fine only by accident. In CI the impact DB starts **cold**, and a cold DB
selects everything, so the full suite ran anyway. Warm that cache and the same green
would silently start coming from a subset.

`fshw confirm --run-once` closes it, and CI (`lint-cmd`) plus `mise run ci` now use it.
`confirm` also **runs the suite it demands** rather than merely asking for it: setting
full-suite scope makes the next run unfiltered, but does not make a run *happen*, so a
`confirm` on a tree whose suite had not run would refuse forever with no way to satisfy it.

**Known limitation — a warm task cache still defeats that.** Forcing a run makes a run
happen; it does not make it *execute tests*. On an unchanged tree whose result is still
in `.fshw/cache/`, `test-prune` replays the cached result, the replay writes no reports
for the new run, and `confirm` therefore exits **3** ("no tests ran") rather than 0. It
refuses instead of inventing a green — the safe direction — but a second `confirm` on an
unchanged tree cannot go green until the cache is cleared (`mise run cache-clear`). CI
starts cold and does not hit it. So the headline above is true of a cold cache only.

**Breaking (API):** `Command.Gate` → `Command.Confirm` (`Confirm of RunFlag list`);
`CheckVerdict.CheckMode.MergeGate` → `Confirmation`; `CheckVerdict.gateNeedsFullRun` →
`confirmNeedsFullRun`; `Verdict.Command.Gate` → `Verdict.Confirm`;
`IpcOutput.pollAndRender` gains a `forceFullRun` seam. **Breaking (wire):**
`.fshw/verdict.json`'s `command` field reads `"confirm"` where it read `"gate"`.
**Breaking (behaviour):** `--run-once` now writes `.fshw/verdict.json` and computes a real
`CheckOutcome`, so `check --run-once` can exit 2 (incomplete) where it previously exited 0.

### A process tree we failed to kill is no longer reported as killed

**Breaking (API):** `ProcessOutcome.TimedOut` now carries a third field —
`TimedOut of TimeSpan * ProcessOutput * KillOutcome`, where `KillOutcome` is
`Killed` | `AlreadyExited` | `KillFailed of exn`.

When a spawned child overran its timeout, `runProcess` killed its process tree
through a helper whose entire error handling was `with _ -> ()`. Every failure —
a Win32 permission refusal, anything at all — was swallowed, and the caller was
handed a `TimedOut` whose own documentation promised the tree had been killed. "I
could not kill it" was spelled exactly like "I killed it": a failure to *do the
work*, made indistinguishable from the work succeeding. The same disease as a
drain that could not measure returning `""` (below), and the runaway tree it hides
is still holding a lock, a port, a pipe, or a core.

The kill's outcome is now a value, and it is on the `TimedOut` case where a caller
cannot read the timeout without it. Only the already-exited race — the child
exiting in the gap between the timeout firing and the kill landing — is treated as
benign, which is exactly what `isExpectedKillException` had specified since the
2026-05-02 audit while the call site that was meant to consult it swallowed
everything instead. A genuine `KillFailed` is now logged at ERROR with the command,
the pid and the reason, and is named in every human-facing rendering: `outputOf`
spells it out in full, and one-line plugin statuses and verdicts carry a short
`(KILL FAILED — process tree STILL RUNNING)` marker so a status line can no longer
imply the runaway is over.

### A weakened test assertion, restored

`runProcess reports TimedOut on kill` had been loosened to assert only the
`TimedOut` tag, on the recorded grounds that "capturing pre-kill stdout races
subprocess startup under load". It did not race subprocess startup — it raced the
**thread pool**, which is the bug fixed below, and the loosened assertion had been
passing for months precisely because it had stopped testing the thing that was
broken. It now asserts again that a child's pre-kill stdout actually reaches the
`tail`. Verified by breaking the drain and watching the restored assertion go red
where the weakened one stayed green, and by 30 consecutive runs on a box saturated
to a load of 56 across 12 cores.

### A process whose output we failed to read no longer reports an empty output

**Breaking (API):** `ProcessOutcome`'s three cases now carry a `ProcessOutput`
rather than a `string` — `Succeeded of ProcessOutput`, `Failed of int *
ProcessOutput`, `TimedOut of TimeSpan * ProcessOutput * KillOutcome` (that third
field is from *A process tree we failed to kill*, above). Use `outputOf` /
`renderOutput` (rendered for humans, and it names an incomplete read) or
`ProcessOutput.text` (raw bytes, for text-searching) to get a `string` back.

Once a spawned child exits, its redirected stdout/stderr are drained for a
bounded 2 s window — bounded because a *grandchild* that inherited the pipe (an
MSBuild node, a Playwright driver) can hold it open long after the child is gone,
and an unbounded wait on that pipe is the 16 h wedge. When that window expired,
`runProcess` handed back whatever it had captured as a plain `string`. An empty
capture was therefore indistinguishable from a child that printed nothing.

They are not the same fact, and the difference bit. The stream pumps were
`ReadAsync` continuations scheduled on the **thread pool**, so on a saturated box
— a full-suite `check`, exactly when a spawn's output matters most — the reader
was never scheduled at all, the window expired having read zero bytes, and the
child's output came back `""`. The 2 s clock was measuring the *thread pool*, not
the process. Reproduced 5/5 under a saturated pool: a child that printed `hello`
reported an empty stdout.

Two fixes, because one alone would only have made the silence rarer:

- The pumps now own **dedicated threads** and read synchronously, so a saturated
  pool can no longer starve them (the same `LongRunning` remedy
  `runWithCancellableTimeout` already used). The drain window now measures the
  pipe, which is the thing it names.
- "I did not finish draining" is now a **distinguishable value**, not an empty
  string: `ProcessOutput.Drained text` (both streams reached EOF — the child's
  complete output, the only capture you may assert against) versus
  `ProcessOutput.DrainTimedOut (captured, window)` (we stopped listening while a
  stream was still open — `""` here means "we read nothing", never "the child
  printed nothing"). A caller that renders text says so; a caller that decides
  anything must handle the timed-out case explicitly. Human-facing renderings
  (`fshw errors`, plugin status, a build's silent-failure diagnostic) now NAME an
  incomplete read instead of presenting it as the child's output.

This also fixes an intermittent `ProcessHelperTests` failure on loaded boxes,
where a starved drain was asserted against as though an empty stdout had been
measured — including, in the env-strip tests, *passing* for the wrong reason.

### A compile-item-only project-file edit can no longer wedge the deps-freshness gate red

The deps-freshness gate uses an mtime fast-path to notice when a project's
restored packages (`obj/project.assets.json`) have fallen behind its declared
dependencies. But mtime is not a content oracle: adding or reordering a
`<Compile>` item bumps the `.fsproj`'s modification time without touching the
package graph at all. The gate read that as Stale, attempted a one-shot restore,
and — on a memory-pressured box where the restore timed out — the debounce
tracker kept the project pinned Stale (deps RED) on every subsequent cycle until
the daemon was restarted. The gate now backs the mtime probe with a CONTENT
signature over only the dependency-declaring inputs: the fsproj's
`PackageReference` / `ProjectReference` / `Import` / `Sdk` / target-framework
subset (source items like `<Compile>` are deliberately excluded), plus the full
bytes of every governing `Directory.Packages.props` / `Directory.Build.props` /
`paket.lock` / `paket.dependencies`. A compile-item-only edit leaves that
signature unchanged, so the phantom Stale is recognised and suppressed; a real
package-graph change still moves the signature and re-arms recovery. See
`docs/adr-008-mtime-is-not-a-content-oracle.md`.

### A check with nothing testable to run can no longer hang forever

When the only things a `fshw check` had queued to verify were code symbols with
**no covering test** (e.g. an infra-only or docs-only change that left behind a
few untestable helper symbols), a freshly (re)started daemon would drop those
symbols as uncovered — correctly finding an empty set of affected tests — and
then, having no test baseline yet for this session, fall back to running the
ENTIRE suite anyway. On a memory-pressured box that full run could stall before
any test process even appeared, and the check streamed "Waiting for plugins:
test-prune" for hours without ever finishing (observed 5 h+). The launch
watchdog couldn't help: nothing was *expected* to run, so "no test process" was
the correct state, not a stall. An all-untestable cycle is now recognised for
what it is — genuinely nothing to verify — and the check reports a clean pass
(zero tests ran) immediately. A genuine cold check that has never established a
baseline still runs the full suite as before.

### A daemon-startup race can no longer poison a check verdict

`fshw check` issued right after a daemon (re)start — e.g. an explicit
`stop`/`start` to reload analyzers — could fire its first RPC while the daemon
was still cold-scanning (analyzer reflection load starving the pipe acceptor) or
briefly between pipe endpoints during the restart. The `ConnectAsync` timeout
("The operation has timed out") or a dropped connection surfaced as **exit 1** —
which a programmatic consumer reads as "the daemon ran and found failures". An
autonomous loop watching the exit code would then treat a transient startup race
as real diagnostics. `check` now gates on the daemon actually *answering* an RPC,
not merely the pipe being listenable: transient connect faults during startup are
RETRIED (with a visible progress line) against a startup deadline that is
distinct from the per-RPC connect timeout. A genuine connect failure — the daemon
is absent, crashed during startup (detected via its pidfile, so it fails fast
rather than spinning out the deadline), or never becomes responsive — now exits
**2** ("un-completable") with a pointer to `logs/daemon.log`, never exit 1.

### `test-rerun` can outlast a long `beforeRun` chain

`fshw test-rerun` waited a fixed 120 s for an in-flight background test run to
release the test slot before giving up with `busy`. A repo whose
`tests.beforeRun` chain takes 90 s+ (so the prior run easily runs past 120 s)
could never get its class-level rerun output in the terminal. The wait is now
configurable via `--wait-sec <seconds>` and defaults to **600 s**, so a long
setup chain no longer defeats an explicit rerun.

### A stale test binary can no longer pass the gate

`test-prune` runs each test project with `dotnet run --no-build`, executing the
**on-disk** assembly. The cold-start apphost check only deferred when that
assembly was *missing* — a present-but-**stale** binary (one that exists but
predates the newest source) was still run, executing code that no longer matches
the sources and reporting a pass/fail that isn't real. The old check also fired
only on a FAILED launch, so a stale binary that exited 0 sailed straight through
as a confident false green. The gate now defers a test project whose compiled
assembly predates the newest source as "waiting on build" — without launching it
— exactly the honest signal a missing apphost already produced, so a stale
artifact can never yield a passing verdict. Mirrors
`BuildPlugin.verifyArtifactsFresh` (ADR-008).

### The task cache no longer re-reads its whole directory on every write

Cache entries are named `{plugin--file}@{contentHash}.json`, and the write that
supersedes one collects its predecessors. It found them by asking the filesystem —
`Directory.EnumerateFiles(cacheDir, prefix + "*.json")` — which is **not** a
prefix-optimised syscall: it `readdir`s the whole directory and pattern-matches in
managed code.

A cold scan writes about **three entries per source file** (Lint, Analyzers and
FormatCheck each carry a per-`FileChecked` cache key) into a directory that grows to
about three entries per source file. Every write scanned the lot, so the cold scan was
**quadratic** in the size of the repo. Measured at ~2.2 ms per scan against a
4,500-entry directory: roughly **ten seconds of pure directory scanning** added to a
cold scan of a 1,500-file repo — on precisely the paths that were already timing out
(cold scan, `--run-once`, `confirm`).

The writer already knows the path it just wrote, so the cache now remembers the path
each key was last written to and deletes exactly that one. **No scan on the write
path, at all** — a test asserts the count is zero across 200 writes. A one-time sweep
at construction seeds that memo from whatever a previous process left on disk, so
inherited siblings are still collected by the first write to the key that owns them.
The guarantee is unchanged: only the newest content-hash entry for a plugin+file
survives. Each delete is now independently guarded, too — one undeletable sibling no
longer shields every sibling behind it.

### A test run no longer pins the symbol table for its entire duration

The test-run `Async` closed over the whole `TestPruneState` record, and it lives as
long as the suite does — minutes. Whatever it closes over, it **pins** for that whole
time: including `SymbolSnapshot` (the repo-wide symbol table) and `PendingAnalysis`,
neither of which a run touches. Meanwhile the agent loop keeps folding incoming
`FileChecked` events into new state generations, and the pinned generation holds down
every node the newer ones replace. The peak lands exactly when the suite is running
and FCS is at its own peak — and FsHotWatch is ~85% native FCS memory. Recent work had
been widening the pinned record, not narrowing it.

The run now takes a `TestRunInputs` record carrying **only the four fields it reads**
(`AffectedTests`, `ChangedSymbols`, `ChangedSymbolsAllUncovered`, `UnanalyzableFiles`).
The rest of each generation dies on schedule. The type is the enforcement, not a
convention: a run cannot reach a field it was not given.

### The freshness gate's memo now memoises

`ArtifactFreshness.Cache` is documented "each project is walked at most **once** per
run" and "thread-safe: test groups run in parallel". Both were true — but they were not
the same claim, and only the second one was implemented.
`ConcurrentDictionary.GetOrAdd(key, valueFactory)` is thread-safe (exactly one result
is published) without being once-only: it may invoke the factory **concurrently on
several threads** for the same key and throw the losers' work away. Test groups do run
in parallel, and their `ProjectReference` closures overlap heavily — so the duplicated
directory walks and `XDocument.Load` parses the memo exists to eliminate were still
each happening N times. The memo's stated guarantee was not the one it had.

It is now a `Lazy` under `ExecutionAndPublication`: exactly one execution per key, with
every other caller blocking on it and taking its result. A test pins that from 16
threads released together.

Also in the same path: the map of "every file the build put in this output dir",
built from a full walk of the output tree and read only by key, was an immutable F#
`Map` — O(n log n) to build, with a heap node per file, for an ordering nothing asks
for. It is a `Dictionary` now.

### docs: the full-pipeline example is now COMPILED, and it had rotted

`examples/FullPipelineExample` was a README with an F# code block and nothing else —
no project, nothing that compiled it. It had drifted from the API it claims to
demonstrate, in three places at once: `Daemon.create` takes a `DaemonOptions` it did
not pass, and `LintPlugin.create` / `AnalyzersPlugin.create` both take a leading
`repoRoot` it did not pass. A reader following it would not have got a working daemon.

It is now a real project (`examples/FullPipelineExample/FullPipelineExample.fsproj`,
a member of `FsHotWatch.slnx`, built with `TreatWarningsAsErrors`), and the README's
code block is **sourced from it** via a SyncDocs `src=` region — the same mechanism
`docs/writing-plugins.md` already used for `PluginExample`. The snippet a reader
copies is now, by construction, a snippet the compiler accepted.

`mise run ci` now runs `sync-docs-check`, which it previously did not. The drift guard
existed and worked; nothing ran it — so a guard that could not do its work was
reporting nothing, which is the same failure this release is otherwise about.
`examples/ExampleAnalyzer` and `examples/PluginExample` also gain
`TreatWarningsAsErrors`, so a new DU case breaks the examples loudly instead of
quietly leaving them teaching a stale API.

### deps: `StreamJsonRpc` 2.25.29 retires both MessagePack pins

Two pins existed to hold StreamJsonRpc's transitive serializers above advisories: a
direct `MessagePack` reference in `src/FsHotWatch/FsHotWatch.fsproj`
(GHSA-hv8m-jj95-wg3x, LZ4 decompression AccessViolation, patched 2.5.301) and a
repo-wide `Nerdbank.MessagePack` pin in `Directory.Build.props`
(GHSA-2cwq-pwfr-wcw3, attacker-controlled `stackalloc` in `DateTime` decoding,
patched 1.1.62). Both were compensating for floors StreamJsonRpc 2.24.92 declared
*below* the fixes — `MessagePack [2.5.198, )`.

`StreamJsonRpc` 2.25.29 declares `MessagePack [2.5.302, )` and
`Nerdbank.MessagePack [1.2.4, )`. The floors now come from the dependency itself, so
**both pins are removed**: restore resolves 2.5.302 and 1.2.4 transitively, with no
advisories solution-wide. Dropping the direct reference *without* the StreamJsonRpc
bump was measured, not assumed — it resolves the range floor `MessagePack 2.5.198`
and fails restore under `NU1903`/`NU1902` with seven advisories.

This supersedes the `MessagePack 3.1.8` bump earlier in this cycle. FsHotWatch never
executes MessagePack at all — `Ipc.fs` builds `JsonRpc` over a bare
`HeaderDelimitedMessageHandler`, StreamJsonRpc's default **JSON** formatter — so that
change's claim to have verified 3.x at runtime through the IPC tests was wrong; those
tests exercise the JSON path. And since a direct `PackageReference` becomes a public
dependency of the published package, it pushed MessagePack's breaking 3.x rewrite onto
every consumer, including any that *do* select the MessagePack formatter that
StreamJsonRpc 2.x was not built against. Tracking the line StreamJsonRpc targets is
both safer downstream and two fewer pins to carry.

### deps: a sweep of the rest, and two more pins retired

Surveyed every direct dependency with `dotnet list package --outdated`, once on
stable and once `--include-prerelease`. Almost everything is already current; what
came back as "behind" was mostly next-major pre-release lines this repo has no
business tracking — `FSharp.Core` 11.0.101-preview, `Microsoft.Data.Sqlite` /
`Microsoft.SourceLink.GitHub` / `System.Security.Cryptography.Xml` 11.0.0-preview
(all .NET 11 previews against a `net10.0` target), `xunit.v3` 4.0.0-pre,
`Fantomas.Core` 8.0.0-alpha — plus `dotnet-fsharplint` 0.27.1--date20260810, a
nightly rather than a release. `FSharp.Core` and `FSharp.Compiler.Service` float
(`10.1.*`, `43.*`) and are already at the newest in-range build. All seven pinned
`dotnet-tools.json` tools are at their latest published versions, so the manifest is
unchanged.

Two real changes fell out:

- **`FSharpLintAnalyzerShim` 0.3.0-alpha.6 → 0.3.0-alpha.7** in
  `tools/fsharplint-shim`. The `.fshw.json` analyzer path is version-independent
  (`bin/Debug/net10.0/`), so nothing else moves with it.
- **Both `SQLitePCLRaw.lib.e_sqlite3` pins removed** — from `FsHotWatch.Cli` and
  `FsHotWatch.TestPrune`. Same story as MessagePack, one layer over: the pin existed
  to clear GHSA-2m69-gcr7-jv3q (High) out of the transitive 2.1.11, and
  `TestPrune.Core` 6.1.2 now declares `SQLitePCLRaw.lib.e_sqlite3 3.50.3` itself. A
  forced `--no-cache` restore confirms 3.50.3 resolves with both pins gone. The
  first restore after removing them *appeared* to confirm it too, from a stale
  assets file — the answer only counts because the forced one agrees.

`SQLitePCLRaw.lib.e_sqlite3` 3.53.3 exists and is newer than the 3.50.3 we land on.
Taking it here would mean re-adding exactly the pin just removed, so it belongs in
`TestPrune.Core` — the package that owns the constraint — and is left for that repo.

## Released — the `alpha.9` line onward (2026-04-22 → 2026-06-24)

_These narratives are all shipped. This root file is a human-readable summary that fell
behind around `core-v0.8.0-alpha.8` — the entries below were released across the alpha.9+
series but only some got closed out of `Unreleased`. For the precise per-version, per-package
history (the source of truth that drives the release tags) see each `src/<package>/CHANGELOG.md`.
Latest released: `core-v0.8.0-alpha.33` · `cli-v0.8.0-alpha.39` · `testprune-v0.7.0-alpha.29` ·
`analyzers-v0.7.0-alpha.20` · `build-v0.7.0-alpha.15` · `coverage-v0.7.0-alpha.14`._

### A test-file-only edit can no longer go green against a stale test binary

The build plugin used to **skip** MSBuild when a change touched only test files,
waiting instead for FCS's in-memory `BatchChecked` type-check signal and then
emitting `BuildSucceeded`. But FCS type-checking does not emit the runnable
assembly for an xUnit v3 standalone-exe test project — only MSBuild does — and
`test-prune` runs each test project with `dotnet run --no-build`, executing the
**on-disk** DLL. So a freshly-edited test compiled fine in FCS, the build was
skipped, and the test runner ran the **stale** binary → a confident false green
(`test-rerun` / the `check` test phase both took this path). Now every source
change, test files included, runs the real build: MSBuild re-emits the test DLL
and the `verifyArtifactsFresh` post-build guard runs before `BuildSucceeded`, so
`--no-build` can only ever execute an up-to-date assembly. `WaitingForBatchPhase`
is removed. See `docs/adr-012-test-file-changes-build-no-batchchecked-skip.md`.

### The test gate trusts the test report, not the exit code

`fshw check` could go falsely RED when a test host exited non-zero during a dirty
shutdown (e.g. the Microsoft.Testing.Platform exit-7 flake) after writing a clean
report — surfacing "Tests failed in <project>" with zero named tests while a re-run
came back green. The pass/fail verdict is now derived from the CTRF report's summary
counts and is authoritative over the process exit code (only a tie-break when no
report exists): a non-zero exit with a clean, complete report is GREEN. A run that
aborts before writing any parseable report (non-zero exit, no results) gets a new
`TestsErrored` verdict — not a failure, not a pass, never cached, surfaced as an
honest "errored — re-run". CTRF report injection is scoped per project via the new
`.fshw.json` `reportVerificationFormat` (`auto` | `ctrf` | `off`), so a non-xUnit
runner that would choke on `--report-ctrf` keeps the exit code authoritative. Also
fixed: per-test flakiness tracking, which silently recorded nothing because the
parser read a top-level `tests` array instead of the real nested `results.tests`.

### The test gate can no longer go green without running the tests

`fshw check` could report "No errors" while executing zero tests: TestPrune's
impact baseline advanced on symbol ANALYSIS, not on tests passing, so a run
that aborted (e.g. a failing test `beforeRun` hook) or failed still absorbed
the symbols it never verified — a later check then found "0 affected tests"
and exited 0. TestPrune now keeps a durable needs-testing queue
(`.fshw/test-prune/pending-verification.json`); a symbol leaves it only when a
covering test run completes green. Aborted runs report Failed instead of
green, the "nothing to test" fast path requires the persisted queue to be
empty, a cached green can only replay for a queue-empty state, and a daemon
restart re-flags anything still unverified. The sidecar is written once per
analysis batch, so the per-file hot path gains no I/O.

### Deterministic unit-suite coverage under machine load

The coverage ratchet no longer flakes when the machine is busy: the two
real-subprocess plugin timeout tests moved to the coverage-excluded integration
suite, the post-kill drain tail was extracted into an internal
`ProcessHelper.drainedOrEmpty` helper with direct deterministic tests, and the
absent-key `EndSubtask` arm gained a direct test. Per-file line coverage is now
identical run-to-run (quiet or loaded) and ratchet floors are settled to the
stable actuals.

### Daemon: idle-exit — quit after a configurable idle period

An idle daemon still holds a large warm working set (mostly FCS-rooted native
memory, ~2.8-3.1 GB). With one daemon per jj workspace, idle workspace daemons
waste gigabytes between bursts of work. The daemon can now shut itself down
after a configurable idle period to reclaim that memory. This is transparent:
the next `fshw` command auto-starts a fresh daemon and the file-backed check
cache survives restarts, so the next `check` pays one auto-start plus a
mostly-cache-hit scan. Shutdown is the daemon's normal graceful path (the same
`cts.Cancel()` the IPC `stop` request uses — clean pid/lock release and plugin
disposal), guarded by an atomic fire-once latch so it can never fire twice.

#### Added
- **`idleExitMin` config key** in `.fshw.json` (`number | false`):
  - **absent → AUTO mode**: enabled with a 30-minute threshold **iff** the repo
    root path contains a `/.workspaces/` segment (non-default jj workspaces);
    disabled otherwise — the default/main workspace daemon never auto-quits.
  - **`0` or `false`**: disabled everywhere (explicit opt-out, overrides AUTO).
  - **positive integer `N`**: enabled with an `N`-minute threshold regardless of
    path (explicit opt-in, even for the default workspace).

  The daemon only exits when idle (no file events, no running plugin work) for
  the full window; work in flight at the threshold defers the exit to a later
  check.

### Daemon: ship `System.GC.ConserveMemory=9` default

The daemon keeps `FSharpChecker` and its FCS caches warm, which generates a
large amount of collectable managed churn above the live working set. Left to
the default GC policy, that churn accumulates into multiple gigabytes of
retained heap. The CLI now bakes `System.GC.ConserveMemory=9` into its
`runtimeconfig.json`, which in benchmarks cut the daemon's steady footprint by
~25-40% (settled ~3.0GB vs 3.9-4.4GB; peak 5.0 vs 5.9-7.8GB against a
32-project solution) with no measurable cost to scan speed or diagnostic
parity.

#### Changed
- **`FsHotWatch.Cli` runtime config.** Added the `System.GC.ConserveMemory=9`
  `RuntimeHostConfigurationOption` so the daemon runs with conservative GC by
  default. Override per-process with the `DOTNET_GCConserveMemory` environment
  variable (`0`-`9`), which takes precedence over the baked-in default.

#### Removed
- **Dead `projectCacheSize` argument.** Dropped the `projectCacheSize = 200`
  argument from the daemon's `FSharpChecker.Create` call. It is ignored by the
  `TransparentCompiler` path (`useTransparentCompiler = true`), which never
  reads it, so the value had no effect.

### Daemon: fix silent truncation of cold scans (cancelled-check race)

During a cold scan the BuildPlugin's `dotnet build` touches `obj/**/ref/*.dll`;
the watcher fires, `processBatch` re-checks the affected files, and
`CancelPreviousCheck` cancels the scan-side in-flight check of the *same* file. A
cancelled check surfaces as `None`, and the scan emit loop silently dropped it
(`| None -> ()`). The dropped files were never reported to NOR cleared from the
ErrorLedger, so a scan could report **green** while diagnostics for hundreds of
never-checked files were missing — observed as `Checked 103 files … skipped 46`
on a 742-file registration with exit 0 and a known diagnostic absent from
`check` output.

#### Fixed
- **Scan now retries cancelled/aborted/failed checks** within a bounded budget
  (3 retry rounds per tier). The retry re-invokes the same per-file check, which
  re-reads current disk content via `CancelPreviousCheck` — so a newer user edit
  that legitimately superseded an in-flight check is observed on retry (not
  duplicated), preserving the cancellation ordering guarantee. The common
  single-race case converges to all files checked.
- **Incomplete scans no longer present as clean.** If files remain unchecked
  after the retry budget, the scan-complete state carries the unchecked count;
  daemon status renders `incomplete: N files checked, M unchecked …` (a non-ok
  condition) instead of `complete: …`, and the scan log line gains an
  `, unchecked M` suffix. The existing `Checked N files (T tiers), skipped M`
  prefix is preserved for external tooling that greps it.

#### Changed
- `ScanState.ScanComplete` now carries `unchecked: int`
  (`ScanComplete of total * unchecked * elapsed`).

### Daemon: auto-recovering deps-freshness gate before FCS analysis

When a project's restored dependency state (`obj/project.assets.json`) goes
stale relative to its declared deps — a `PackageReference` added without a
`dotnet restore`, or a restore that half-completed — FCS otherwise emits a
phantom error-storm (`namespace`/`type not found` across the whole project)
that looks like broken code but is really a stale restore. The daemon now
catches that state before type-checking, and recovers from it automatically
where it can.

#### Added
- **Deps-freshness gate (`FsHotWatch.DepsFreshness`).** Before FCS analysis the
  daemon compares each project's restored-assets mtime against its declared
  dependency files (`.fsproj`, `Directory.Packages.props` /
  `Directory.Build.props`, `paket.lock` / `paket.dependencies`,
  `.config/dotnet-tools.json`). On a staleness signal it first attempts a
  **one-shot restore to recover automatically**; only if recovery fails does it
  **fail fast with a single actionable diagnostic**, instead of letting the
  type-checker produce a misleading "namespace not found" storm. Detection and
  orchestration are pure (injected restore runner + freshness probe), unit-tested
  without shelling out or touching FCS. See
  `docs/plans/2026-06-02-deps-freshness-gate.md`.

### Dependencies: refresh external packages

Routine maintenance bump of external (non-FsHotWatch) NuGet dependencies to
current releases. All gated checks (daemon `check`, 1230 unit tests with
coverage) stay green; no public API change.

#### Changed
- `FSharp.Compiler.Service` 43.12.203 → 43.12.204 (core daemon + Analyzers
  plugin + ExampleAnalyzer).
- `StreamJsonRpc` 2.24.84 → 2.24.92 (IPC).
- `Microsoft.SourceLink.GitHub` 10.0.203 → 10.0.300 (all packable projects).
- `Microsoft.Testing.Extensions.CodeCoverage` 18.6.2 → 18.7.0 (test).
- `CommandTree` 0.6.1 → 0.6.2 (CLI) — picks up the revision-stamping target fix,
  so building `fshw` outside a VCS repo (e.g. a `.git`-less jj sub-workspace) no
  longer emits `MSB3073` warnings.
- Pinned transitives advanced to current patched releases:
  `System.Security.Cryptography.Xml` 10.0.7 → 10.0.8 and
  `Nerdbank.MessagePack` 1.1.62 → 1.2.4 (both still cover their respective
  CVE pins in `Directory.Build.props`).

`FSharp.Core` stays on the pinned `10.1.*` float (already current). No
YamlDotNet dependency exists in this repo.

### Daemon: auto-refresh FCS on `.fsproj` and `obj/project.assets.json` changes

Reported by a large private downstream repository during the `bedrock-spike` landing
(docs/fr-auto-refresh-fsproj-changes.md, 2026-05-25). Adding an
`AWSSDK.Bedrock` `PackageReference` and running `dotnet restore` left
the daemon reporting `FS0039: namespace 'Bedrock' is not defined`
until the user ran `dotnet fshw stop && dotnet fshw start` — discarding
the entire FCS cache for ~20 unrelated projects unnecessarily.

Closing the loop took three contracts: detect the change, re-evaluate
only what's affected, and keep everything else hot.

#### Fixed
- **The daemon now re-runs FCS on the affected project's source files
  after a project-tier change.** Previously `processBatch` invalidated
  the FCS cache and re-discovered options on a `.fsproj` change, but
  the per-file re-check only ran when the same batch also contained
  source-file edits. A pure project change had no source files, so the
  error ledger retained the previous cohort's stale diagnostics until
  the user saved a `.fs` file or restarted the daemon. The boot-scan
  re-check on restart is what made the "stop && start" workaround
  appear to "fix" the bug.
- **A project change no longer cold-starts every other project.** The
  re-check above, as first written, re-checked *all* registered files
  and cleared the whole check cache — on a 20-project solution that
  reintroduced the ~30s cold start the FR set out to eliminate. The
  daemon now scopes invalidation to the changed project **and its
  transitive dependents** (`Daemon.resolveAffectedProjects`): it calls
  `FSharpChecker.InvalidateConfiguration` for just that set, re-discovers
  without clearing unrelated projects' cached results, and re-checks only
  that set. Dependents are explicitly cache-invalidated so a dependent
  that breaks when the changed project's public surface changes still
  recomputes (correctness over warmth). Repo-wide changes (`.props`,
  solution edits, a brand-new project) and the case where watcher and
  project-graph paths diverge (a repo under a symlink) fall back to the
  full invalidate-and-recheck path.

#### Added
- `Watcher.isProjectAssetsJson` / extended `Watcher.classifyChange` —
  `obj/project.assets.json` (the post-`dotnet restore` materialization
  of the package graph) is now treated as a project-tier change. The
  `FileSystemWatcher` / FSEvents enumeration picks it up despite living
  under `obj/` (every other `obj/` entry stays excluded). This gives
  the daemon a second, canonical "package graph is coherent on disk"
  signal that doesn't race with a `.fsproj` edit's "package graph is
  intended to change."

#### Changed
- `Pinned transitive Nerdbank.MessagePack 1.1.62` (GHSA-2cwq-pwfr-wcw3).
  `StreamJsonRpc 2.24.84` pulls in vulnerable `1.0.2` by default,
  failing fresh `dotnet restore` under `NU1903`. Same Directory.Build.props
  pattern as the existing `System.Security.Cryptography.Xml` pin.

### TestPrune: test-skip now works correctly after daemon restart

TestPrune prunes the test suite in two phases: **Phase A** runs during the initial cold scan (FCS checks every file from scratch and records symbol fingerprints), and **Phase B** runs on subsequent daemon restarts when FCS is warm (the daemon reloads the persisted fingerprints and skips tests whose symbol fingerprints haven't changed). Before this fix, Phase B would always re-run tests even with no source edits, because the fingerprint comparison included extern symbols (cross-file type references) on the current side but not the stored side, producing phantom diffs on every restart.

#### Fixed
- fix: daemon restart with no source edits no longer spuriously re-runs tests — `detectChanges` now filters extern symbols from both sides internally (requires TestPrune.Core ≥ 4.0.1), eliminating the phantom symbol diffs that caused already-passing tests to re-run on every warm restart.

#### Changed
- refactor: remove redundant `currentForFile` pre-filter from `TestPrunePlugin` (`detectChanges` now handles extern filtering internally in TestPrune.Core).

### Drop hardcoded FS1182 default suppression

#### Changed
- **BREAKING (behavior):** `Daemon.DaemonOptions.FcsSuppressedCodes = None` now resolves to an empty `Set<int>` instead of `Set.ofList [ 1182 ]`. The daemon no longer ships a built-in suppression for FS1182 ("unused binding"), which embedded a project-level policy (originally a workaround for SqlHydra-generated code) at the wrong layer. Projects that need FS1182 silenced should declare it explicitly via `<NoWarn>FS1182</NoWarn>` in the fsproj (e.g. `Directory.Build.props`) or `#nowarn "1182"` in source — both paths report at the correct scope.

#### Added
- `Daemon.resolveFcsSuppressedCodes : int list option -> Set<int>` — public helper exposing the option→Set resolution so it's directly testable.

### BuildPlugin owns artifact-freshness; remove ProjectDirtyTracker

#### Added
- `FsHotWatch.Build.BuildOutcome.BuildArtifactsStale of stale: StaleArtifact list * output: string` — new variant emitted when MSBuild's incremental cache reports success but per-project canonical DLLs are missing or older than their newest source file. Post-build verification runs in the async worker after `decideBuildOutcome` returns `BuildPassed`. Downstream plugins (TestPrune, etc.) can therefore trust `BuildSucceeded` as a guarantee of artifact freshness.
- `FsHotWatch.Build.StaleArtifact` / `StaleReason` types carry the structured diagnostic so cache replay reproduces the same per-project messages deterministically.
- Core `IProjectGraphReader` gained `GetTargetFramework`, `GetCanonicalDllPath`, and `GetMaxSourceMtime` accessors so `BuildPlugin.verifyArtifactsFresh` (and other consumers) can probe canonical paths without re-opening .fsproj files.

#### Removed
- **BREAKING:** `FsHotWatch.ProjectDirtyTracker` module — the dirty-bit handoff between BuildPlugin and TestPrunePlugin is gone. With staleness enforced inline by post-build verification, the heuristic dirty tracker has no consumers (`markDirty` / `clearFreshProjects` / `isStaleProject` removed).
- **BREAKING:** `BuildPlugin.create` no longer takes `dirtyTracker` (drops the 9th positional argument). `TestPrunePlugin.create` no longer takes `dirtyTracker` or `stalenessCheck` (drops the 8th and 9th arguments).
- TestPrune skip-on-stale code path, stale-binary warning re-emit, and the manual-run-tests deadlock workaround. With the freshness contract upstream, TestPrune dispatches every project on `BuildSucceeded`.
- `adaptiveTimeout` helper and `lastSuccessfulElapsed` map (only meaningful for stale-manual recovery, which no longer exists).
- `FsHotWatch.Cli.DaemonConfig.canonicalDllPath` — moved to `IProjectGraphReader.GetCanonicalDllPath` in the core lib.

### Naming normalized to `fshw`

#### Changed
- **BREAKING:** CLI command renamed from `fs-hot-watch` to `fshw` (`ToolCommandName` + IPC pipe-name prefix).
- **BREAKING:** Config file renamed from `.fs-hot-watch.json` to `.fshw.json`. Existing repos must rename.
- **BREAKING:** State directory consolidated from `.fs-hot-watch/` to `.fshw/` — pid, lock, and config-hash now live alongside the existing `cache/`, `errors/`, `logs/`, `test-runs/`, and `test-impact.db`. One directory for everything fshw writes. Existing daemons must be stopped and the legacy `.fs-hot-watch/` directory deleted.

### Drop jj reliance from plugin cache keys; content-hash FCS cache keys

#### Added
- `FsHotWatch.CheckCache.DiagnosticSignature` record (`StartLine/StartColumn/ErrorNumber/Severity/Message`) and `hashDiagnosticSignatures` — extracted from `fcsCheckSignature` so the hashing/sorting logic is unit-testable without a live `FSharpCheckFileResults`.

#### Changed
- `TimestampCacheKeyProvider.GetFileHash` now hashes file **content** (SHA-256) instead of metadata (path + size + mtime). Closes a correctness gap where two files with the same size + mtime but different bytes would collide. Class name preserved for backward compatibility; behavior matches the original "ls-tree merkle hash" design intent.
- `FileCommandPlugin` cache key migrated from `optionalSaltedCacheKey getCommitId` to a pure `merkleCacheKey` over `(command, args, arg-file SHA-256s)`. Editing a config file referenced in `args` (e.g. `coverage-ratchet.json`) now invalidates cached output even when the working-copy commit_id is unchanged.
- `FsHotWatch.Fantomas` `FormatCheckPlugin` cache key migrated from `optionalCacheKey getCommitId` to a content-merkle of `(file path, file source)` per `FileChanged` event.

#### Removed
- **BREAKING:** `getCommitId` parameter dropped from all six plugin `create` signatures (`BuildPlugin`, `TestPrunePlugin`, `AnalyzersPlugin`, `LintPlugin`, `FormatCheckPlugin.createFormatCheck`, `FileCommandPlugin`). New positional orders are documented in each package README.
- **BREAKING:** `FsHotWatch.JjHelper` module (`JjScanGuard`, `JjScanDecision`, `getWorkingCopyCommitId`, `getChangedFiles`) — the scan-skip-when-commit-unchanged optimization saved <5ms on a no-op trigger and was the only runtime jj reliance.
- **BREAKING:** `FsHotWatch.CheckCache.JjCacheKeyProvider` — was a stub that delegated to `TimestampCacheKeyProvider`; only role was as a marker for `Daemon.fs` runtime type-test.
- **BREAKING:** `Daemon.DaemonOptions.EnableJjScanGuard` field.
- **BREAKING:** `DaemonConfig.JjFileBackend` variant. The string `"jj"` is still accepted as a legacy alias and falls back to `FileBackend`.
- **BREAKING:** `force` parameter removed from the Scan API: `Daemon.ScanAll(?force)` → `ScanAll()`, `DaemonRpcConfig.RequestScan: bool -> unit` → `unit -> unit`, `IpcClient.scan pipeName force` → `IpcClient.scan pipeName`. The CLI `scan --force` flag is gone (had been a no-op since the scan-guard was deleted).

### TestPrune: per-test flakiness + per-project elapsed

#### Added
- `FsHotWatch.TestPrune.Flakiness` module: parses CTRF (Common Test Report Format) JSON from Microsoft Testing Platform runners (xUnit v3, MSTest v3+), persists per-test rolling history to `.fshw/test-history.json` (capped at 20 runs per test), and computes a `transitions / (n - 1)` flakiness score with skipped runs filtered out.
- `flaky-tests` IPC command — returns the top-K flakiest tests with name, score, and run count. CTRF generation is opt-in via a `dotnet`-vs-non-dotnet command discriminator so non-MTP runners (echo/sleep stubs in unit tests) are unaffected.
- **BREAKING:** Core `TestResult` DU widened with `elapsed: TimeSpan` on all three constructors (`TestsPassed`, `TestsFailed`, `TestsTimedOut`). Round-tripped via a new `elapsedSeconds` field in `FileTaskCache`; older cached entries deserialize as `TimeSpan.Zero`. New `TestResult.elapsed` accessor; `elapsedMs` field on per-project `test-results` JSON output.
- TestPrune run summary now names the slowest project when 2+ projects ran (e.g. `"3 passed, 0 failed in 3 projects (selected: no, slowest: ProjA 1.2s)"`) so a bottlenecked project surfaces from the plugin status line without querying JSON.

### CLI: warn when FileCommand plugin inputs go stale

#### Added
- Run-once output now scans each `FileCommand` plugin's args for files modified after the plugin's last successful run and emits `cached output may be stale → run fshw rerun <plugin>`. Defense-in-depth alongside the FileCommand cache-key salt fix. New helpers: `FsHotWatch.Cli.RunOnceOutput.PluginRunInfo`, `detectStalePluginInputs`, `formatStalenessWarning`; `FsHotWatch.FileCommand.collectArgFiles`, `argsStalerThan`.
- Cold-start cache bypass for `BuildPlugin`, `TestPrunePlugin`, and `FileCommandPlugin` — `CacheKey` returns `None` until each plugin's first work completes in the daemon session, so a stale on-disk entry from a prior session can't pre-empt the cold-start replay.

### Analyzers: failOnSeverity threshold

#### Added
- `failOnSeverity` parameter on `AnalyzersPlugin.create` — promotes analyzer diagnostics at or above the given severity to error. Default `Hint` (everything is fail-worthy). Configurable via `analyzers.failOnSeverity` in `.fshw.json`; unknown strings are warned and ignored.
- `FsHotWatch.ErrorLedger.DiagnosticSeverity.order` — total order on `Error/Warning/Info/Hint` for severity-threshold comparisons. `fromString` now returns `DiagnosticSeverity option` instead of throwing on unknown strings.

### MSBuild orphan workers fixed at the ProcessHelper layer

#### Added
- `FsHotWatch.ProcessHelper.isDotnetCommand` and `mergeDotnetEnv` (public).
- `runProcessWithTimeout` now injects `MSBUILDDISABLENODEREUSE=1` automatically whenever the command is `dotnet` (or `dotnet.exe`) and the caller hasn't set the key. Eliminates orphan `MSBuild.dll /nodemode:1` workers across daemon-spawned builds without requiring per-plugin opt-in. See `docs/msbuild-node-reuse-bug.md` for the reproduction (verified: 5 builds → 22 orphan workers without env, single-generation with).
- `FsHotWatch.PluginFramework.PluginCtxHelpers.reportOrClearFile` — collapses the per-file "if entries.IsEmpty then ClearErrors else ReportErrors" idiom shared by Lint, Analyzers, and FormatCheck.

### TestPrune: rerun history + IPC error formatting + silent-build diagnostic

#### Added
- TestPrune's `RerunQueued` branch now records the just-finished run's terminal Completed/Failed status before kicking off the rerun. Without this, the previous run's outcome was silently dropped from history.
- `FsHotWatch.Build.BuildPlugin.formatSilentFailureDiagnostic` — surfaces exit code, output size, and "Time Elapsed" tail when `dotnet build` exits non-zero with no parseable diagnostics (typically MSBuild bailing during evaluation/restore).
- CLI: `unwrapIpcException` peels `AggregateException` wrappers so `dotnet fs-hot-watch` surfaces the underlying OOM / Timeout instead of "One or more errors occurred".

### Per-task timeouts (cross-package)

#### Added
- `timeoutSec` configuration at three levels:
  - Top-level (`"timeoutSec": 120`) — default for plugins/projects that don't set their own.
  - Per-build-entry (`build.timeoutSec`) and per-file-command entry (`fileCommands[].timeoutSec`).
  - Per-test-project (`tests.projects[].timeoutSec`).
- `FsHotWatch.Events.RunOutcome.TimedOut of reason: string` — new variant recorded when a plugin's configured timeout fires.
- `FsHotWatch.ProcessHelper.ProcessOutcome` DU (`Succeeded` / `Failed of exitCode * output` / `TimedOut of after * tail`) replaces the historical `bool * string` return on `runProcessWithTimeout` / `runProcess`. Callers pattern-match instead of parsing a magic prefix from the output.
- `FsHotWatch.ProcessHelper.WorkOutcome<'a>` DU (`WorkCompleted` / `WorkTimedOut of after`) replaces `Result<'a, string>` on `runWithTimeout`.
- `FsHotWatch.Events.TestResult.TestsTimedOut of output * after * wasFiltered` — distinguishes timeout-killed test runs from regular failures. `TestResult.isTimedOut` helper added.
- `PluginCtx.CompleteWithTimeout reason` — lets a plugin flip its terminal outcome to `TimedOut` without introducing a new `PluginStatus` case. Backed by `PluginHostServices.SetNextTerminalOutcome` + `PluginActivity.SetNextTerminalOutcome`.
- Renderer: distinct `⏱` glyph in compact/verbose modes; `timed-out` token with `summary="timed out: …"` in agent mode.

#### Removed
- **BREAKING:** `FsHotWatch.ProcessHelper.TimedOutPrefix` literal. Pattern-match `ProcessOutcome` / `TestResult.TestsTimedOut` instead.

#### Behavior
- On timeout the daemon kills the process tree, records `TimedOut`, and keeps running. The next change retriggers normally.
- Plugins wired: `TestPrune` (per-project), `Build` (per build entry), `FileCommand` (per entry). Lint / Analyzers / Fantomas are in-process and use `Timeout.InfiniteTimeSpan` by default; timeout wrapping for those runs on a future change.

### Daemon shutdown reaps in-flight child processes

#### Added
- `FsHotWatch.ProcessRegistry` — per-daemon `AsyncLocal`-scoped registry of live `Process` handles. `Daemon.Dispose` calls `processRegistry.KillAll()` so `dotnet fs-hot-watch stop` no longer leaves orphan dotnet test runners (and their playwright drivers) competing with the next start.
- `Daemon.ProcessRegistry` (internal) — used by tests to track child processes against a daemon's registry without going through `runProcessWithTimeout`.

#### Fixed
- `runProcessWithTimeout` now registers the spawned process and unregisters in a `finally` block so daemon shutdown can tear it down even mid-call.

### Build plugin: skip-for-test-files-only no longer races FCS

#### Fixed
- `FsHotWatch.Build.BuildPlugin` test-only-skip path used to emit `BuildSucceeded` instantly, beating FCS to the file. Test-prune then dispatched off stale `AffectedTests` and skipped runs that should have happened.
- New `BuildPhase.WaitingForFcsPhase` variant: when `SourceChanged` carries only test files, the plugin transitions into a wait phase carrying the awaiting set (path-normalized via `Path.GetFullPath`) and emits `BuildSucceeded` only once every file has produced a `FileChecked`. Subscribes to `SubscribeFileChecked`.
- **BREAKING:** `BuildPhase` is a public DU; consumers that pattern-match on it must add a `WaitingForFcsPhase` case.

### FsHotWatch.Coverage (new package)

#### Added
- New `FsHotWatch.Coverage` NuGet package — checks per-file line and branch coverage
  thresholds after every `TestRunCompleted` event. Reads Cobertura XML produced by the
  test runner and compares against per-file thresholds in a `coverage-ratchet.json` config.
  Violations surface via `fshw errors`; thresholds are updated via `fshw coverage-ratchet`.
- `CoveragePlugin.create (configPath: string) (searchDir: string)` — factory function.
- IPC commands: `coverage-ratchet [configPath]` (update thresholds), `coverage-status`.
- `.fshw.json` `"coverage"` section: `{ "configPath": "...", "searchDir": "..." }`. Both
  fields are optional (defaults: `"coverage-ratchet.json"` and `"."`).
- Always merges partial runs into a coverage baseline (`mergeIntoBaselines`) before
  checking; replaces baseline wholesale (`refreshBaselines`) only after a passing
  full-suite run, so partial/impact-filtered runs accumulate coverage rather than resetting it.

### FsHotWatch (core)

#### Changed
- **BREAKING:** Test-lifecycle events split into three: `TestRunStarted` (once per run, with `RunId` + `StartedAt`), `TestProgress` (per-group delta with `RunId` + `NewResults`), and `TestRunCompleted` (once per run, with `TotalElapsed` + `Outcome` + final cumulative `Results`). All three share one `RunId` per run. Replaces the single `TestCompleted` event. `PluginEvent`, `SubscribedEvent`, `PluginDispatchEvent`, `PluginCtx<_>`, and `PluginHostServices` all updated.
- `TestResults` retained as a plain internal value type (for TestPrune internals + afterRun hooks); no longer dispatched as an event.

#### Added
- `TestRunOutcome` DU (`Normal` / `Aborted of reason`). Per-project pass/fail derived from `TestResult` values in `Results`.

### FsHotWatch.FileCommand

#### Added
- `afterTests` trigger: fires after a test run completes, optionally filtered by test project names.

#### Changed
- **BREAKING:** `FileCommandPlugin.create` takes a `CommandTrigger` record instead of positional `fileFilter` + `runOnStart` args.
- `afterTests` list-form fires iff **every** listed project is present. Combined with TestPrune's per-group progress emission, the command fires exactly once per run — on the first `TestProgress` whose cumulative accumulator covers every listed project, or on `TestRunCompleted` (cache replay) — and is unblocked by slow non-listed groups (e.g. integration tests).
- **BREAKING:** Subscribes to `SubscribeTestProgress` + `SubscribeTestRunCompleted` (not the removed `SubscribeTestCompleted`). Dedup is keyed on `RunId` via `FileCommandState.LastFiredRunId`.

#### Fixed
- Idempotency across back-to-back runs with identical project sets. The previous `Set.isSubset`-based batch-boundary heuristic silently skipped every run after the first when project sets were stable (the dominant case).

#### Removed
- `runOnStart` config/API field.

### FsHotWatch.TestPrune

#### Changed
- **Behavior:** `run-tests` IPC command (invoked by `fshw test`) now routes through the
  event machinery, emitting `TestRunStarted` → `TestProgress` × N → `TestRunCompleted`.
  Plugins subscribed to `SubscribeTestRunCompleted` (including `CoveragePlugin`) now
  observe manually-triggered runs the same way as daemon-triggered ones. No API change.
- **BREAKING:** `executeTests` emits the three-event lifecycle (`TestRunStarted` → `TestProgress` × N → `TestRunCompleted`) instead of the single `TestCompleted`. The abort path emits `TestRunStarted` + `TestRunCompleted(Aborted reason)` so subscribers see a coherent end to every run.
- The per-group accumulator is now a mutable `Map<string, TestResult>` under the emission lock (per-project `Map.add`) instead of rebuilding a `Map` from a `ResizeArray` on every emission.

### FsHotWatch.Cli

#### Added
- `--agent` / `-a` global flag for AI-agent-friendly parseable output: banner, `name: state [summary="..."]` per non-idle plugin, state-aware `next:` hint. States: `ok | fail | warn | running`. No ANSI.

#### Removed
- **BREAKING:** `coverage` config block.

#### Changed
- **BREAKING:** `--compact` / `-q` promoted to a global flag. `fs-hot-watch check -q` → `fs-hot-watch -q check`. Now accepted on every subcommand (including `status` and `errors`), matching the placement of `--verbose` and `--agent`.
- `fileCommands` entries accept `name` and `afterTests`; validation requires at least one of `pattern` / `afterTests` and an explicit `name` when `afterTests` is set. The config record now carries `PluginName: string` (derived at parse time) instead of `Name: string option`, eliminating a `failwith "unreachable"` fallback in the registration loop.
- Coverage output directory moves from the removed `coverage.directory` to `tests.coverageDir` (default `"coverage"`). Files are emitted at `<repoRoot>/<tests.coverageDir>/<project>/coverage.cobertura.xml`.

### FsHotWatch.Fantomas

#### Added
- Format preprocessor and format-check plugin respect `.gitignore` and `.fantomasignore`

---

## 2026-04-22 (`core-v0.8.0-alpha.8` · `testprune-v0.7.0-alpha.8` · `analyzers-v0.7.0-alpha.7` · `coverage-v0.7.0-alpha.7`)

### FsHotWatch 0.8.0-alpha.8

#### Added
- `PathFilter` module — shared path filtering with gitignore-style glob matching (via `Ignore` 0.2.1 package)
- `excludePatterns` parameter on `Daemon.create` / `Daemon.createWith` for excluding project trees from discovery
- `CheckPipeline.RegisterProject` filters out generated files in obj/ and bin/
- `IgnoreFilterCache` — caches .gitignore/.fantomasignore rules, auto-reloads on file changes
- `TaskCache.saltedCacheKey` / `optionalSaltedCacheKey` — cache-key builders that fold a per-event salt into the commit-based key, for plugins whose cache validity depends on state beyond the commit

#### Changed
- `performScan` takes `BatchContext` instead of 12 individual parameters
- Path filtering consolidated through `PathFilter` module (Watcher, CheckPipeline, Daemon)
- **BREAKING (IPC)**: `WaitForComplete` RPC now accepts a `timeoutMs: int` argument; `<= 0` means no client-imposed timeout. `DaemonRpcConfig.WaitForAllTerminal` signature changed from `unit -> Task<unit>` to `TimeSpan -> Task<unit>`.

#### Fixed
- `PluginFramework.registerHandler` now auto-reports `Failed(ex.Message, now)` when a handler's `Update` throws. Previously an uncaught throw after `ReportStatus(Running)` left the plugin stuck displaying `Running` indefinitely. Structural: no plugin author can forget it; impossible for a throw to leave the observed status non-terminal.

### FsHotWatch.Cli 0.8.0-alpha.8

#### Added
- `exclude` config field in `.fs-hot-watch.json` — gitignore-style glob patterns to exclude project trees
- `errors --wait [--timeout <seconds>]` — block until every tracked plugin reaches a terminal state before printing diagnostics

#### Fixed
- `start` is a singleton per repo, enforced by an OS exclusive lock on `.fs-hot-watch/daemon.lock` held for the daemon's lifetime; concurrent invocations cannot both proceed. Second invocation exits 0 with "Daemon already running at pipe <name> (pid <n>)".
- `stop` drains until the pipe is observed quiet for two consecutive probes (30 s overall timeout), cleanly taking down any number of historically-accumulated duplicate daemons and no longer misreporting "No daemon running" during pipe tear-down.

### FsHotWatch.TestPrune 0.7.0-alpha.8

#### Changed
- **BREAKING**: Bump `TestPrune.Core` 2.0.0 → 3.0.2. Adopts the revised `ITestPruneExtension` interface: extensions now implement `AnalyzeEdges` (returning `Dependency list` to inject into the graph) rather than `FindAffectedTests`. 3.0.2 also closes the pre-versioning stale-DB hole — `openCheckedConnection` recreates any DB where `user_version = 0` with existing user tables — so the schema-drift hang is prevented at both the Core and plugin layers.
- `AnalysisResult` construction now passes `Attributes` through from the analyzer (new field in `TestPrune.Core` schema v3).

#### Fixed
- **Stuck-state bug**: `flushAndQueryAffected` call sites in `BuildCompleted` and `TestsFinished (RerunQueued)` were unguarded; a DB hiccup pinned the plugin in `Running` forever. Both now report `Failed` and transition back to `TestsIdle` on exception.
- **Schema-drift self-heal**: SQLite "no such column" errors on a stale cache DB now trigger automatic deletion of the DB file with a warning, so the caller no longer has to know which file to remove.
- `affected-tests` command now updates on every `FileChecked` event rather than waiting for the next `BuildCompleted`.

### FsHotWatch.Analyzers 0.7.0-alpha.7

#### Changed
- Extracted `isKnownNonAnalyzerPrefix` and `buildAnalyzerProjectOptions` from `createCliContext` (internal) to enable deterministic unit tests for branches that live-SDK integration tests used to hit nondeterministically.

### FsHotWatch.Coverage 0.7.0-alpha.7

#### Fixed
- Cache key now carries a tristate salt derived from the thresholds file (absent / unreadable / content SHA-256), so editing `coverage-ratchet.json` under the same commit invalidates the cached plugin status, and a transient IO error on the thresholds file no longer presents as "file absent" to the cache.

### Tests / CI (this cycle)

- Split end-to-end FCS / analyzer / lint / format / build tests into a new `tests/FsHotWatch.IntegrationTests` project, excluded from the coverage aggregate to stabilize the ratchet.

---

## 0.5.0-alpha.1 (2026-04-12)

### FsHotWatch

#### Added
- Enable TransparentCompiler for hash-based deterministic FCS caching (`useTransparentCompiler = true`)
- Parse `#nowarn` directives to suppress FCS TransparentCompiler warnings (workaround for dotnet/fsharp#9796)
- Plugin teardown support in `PluginHandler`

#### Changed (Breaking)
- Type safety overhaul: `AbsFilePath`/`AbsProjectPath` single-case DUs replace raw strings; `PluginName` DU with uniqueness check; `ContentHash` wrapper; `CommandOutcome` DU replaces `Succeeded: bool` + `Output: string`; `FileCheckState` DU replaces `CheckResults option`; `AffectedTestsState` DU; `RerunIntent` DU; `Set<SubscribedEvent>` replaces `PluginSubscriptions` bool record; `TaskCacheKey` struct; `TestExtensionKind` DU; `CacheClearFilter` DU
- Plugin registration uses `PluginHostServices` record instead of multi-param function
- `Daemon` changed from F# record to class with `internal` constructor
- `IProjectGraphReader` interface decouples `BuildPlugin` from mutable `ProjectGraph`

#### Fixed
- Propagate cancellation token into `CheckFileCore` — `CancelPreviousCheck` now actually stops in-flight FCS checks
- Handle shared source files (linked items): `fileToProjects` now stores all projects per file; `GetProjectsForFile` returns all; Daemon checks shared files in each project context via `CheckFileWithOptions`
- `Daemon` implements `IDisposable` and stops all internal `MailboxProcessor` agents on dispose
- `RunWithIpc` races initial scan against cancellation to prevent test-process hangs
- Standalone files not in any project now checked via uncovered-files fallback

### FsHotWatch.Cli

#### Added
- Filter Info/Hint diagnostics from CLI output — only Error and Warning shown

#### Changed
- `DiagnosticEntry.Severity` typed as `DiagnosticSeverity` DU instead of string
- `startFreshDaemon` startup poll deadline configurable via `startupTimeoutSeconds` parameter (default: 30s)
- Process launch in `startFreshDaemon` injectable via `IpcOps.LaunchDaemon`
- Bump `CommandTree` 0.3.5 → 0.4.0, `TestPrune.Falco` 1.0.1 → 1.0.2

#### Fixed
- `renderIpcResult` crash on JSON containing array values (e.g. test results)
- Deduplicate `DisplayStatus`/`formatStatusLine`/error formatting — reuse `PluginStatus` from core and shared formatting from `RunOnceOutput`

### FsHotWatch.Analyzers

#### Changed
- Run parse-only analyzers (passing `null` for check results) instead of skipping files without full type-check results

### FsHotWatch.Lint

#### Changed
- Lint runner injectable via `lintRunner` parameter for testability

### FsHotWatch.TestPrune

#### Changed
- Bump `TestPrune.Core` 1.0.1 → 2.0.0 — cross-project extern symbol support

#### Fixed
- Comment-only source changes no longer add the file to `ChangedFiles` — only genuine AST changes propagate to extension-based tests

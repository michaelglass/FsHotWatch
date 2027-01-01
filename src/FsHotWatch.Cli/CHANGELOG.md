# Changelog — FsHotWatch.Cli

## Unreleased

- fix: the summary of an incomplete check gives the verdict's reason. With no failing plugin, suite or diagnostic it
  printed `UNEXPLAINED exit 2` beside a verdict that said why (AUTOMATION-1575).
- feat: a check that could not check some files names them, the first 10 and how many more, in the terminal and in the
  `outcome.reason` of `verdict.json` (AUTOMATION-1575).
- BREAKING (API): `Coverage.Incomplete` and `Unverified.Files` carry `UncheckedFiles` instead of a count, and
  `Unverified.ofCount` is gone (AUTOMATION-1575).
- feat: the verdict names each test that timed out and was run again by itself: a suite's `timeoutRerun` holds its name,
  both durations and the load during the first attempt (`starvation.onTimeout: "rerun-tests"`, FSHW-231).
- BREAKING (API): `SuiteVerdict.StarvedRerun` is `SuiteVerdict.Rerun`, a `Verdict.Rerun option`. The verdict file's
  `starvedRerun` is unchanged. `TestProjectConfig.Starvation` is a `Starvation.Declared option`.
- fix: `fshw status` and a check's progress lines say when a test run waits for a build that is itself waiting in
  heavy-run's queue, and the daemon no longer stops itself over that wait (FSHW-238).
- fix: a command waits for a repository host it launched while that host is still starting, up to the limit a worktree's
  own daemon gets (115.5 s), and stops at once when the host exits. It gave up after 30 s, which a busy machine can
  spend on the host's `dotnet --version` alone (FSHW-236).
- fix: when a command gives up on a slow repository host, the daemon it starts instead no longer attaches to that host
  once it is up. It did, and exited, so the command waited for a daemon that never came and `check` ended with "the
  check ended without publishing a verdict for this invocation" (FSHW-236).

## 0.14.0-alpha.179 - 2027-01-01

- fix: a `test-rerun` whose build does not compile lists the errors, with file, line and message, and asks the daemon for
  no tests, so no `beforeRun` hook runs over the old output and blames it. It also waits for a build that an edit
  started in a daemon already running, and has the daemon read the disk again before it repeats an error from an
  earlier build. An in-process rerun lists the same errors, where it gave the last five lines of
  the build's output. Past 20 errors the list is cut and names the file that holds them all (FSHW-225).

## 0.14.0-alpha.178 - 2026-12-29

- feat: a daemon that `test-rerun` starts runs only the tests asked for. The runs it owes, the full suite where there is
  no valid baseline, wait until `check` or `confirm` asks for them, so they neither widen the rerun nor hold it back.
  With an idle window set by `FSHW_IDLE_EXIT_MIN`, a narrowed rerun without a baseline now starts that daemon and leaves
  it running, where it used to run in-process and leave the next command to start cold. `--allow-full-suite` starts the
  daemon as before (FSHW-221).
- feat: the global flag `--hold-owed-runs` starts a daemon the same way from any command, `fshw scan` for example
  (FSHW-221).
- fix: `test-rerun` waits for the first build of a daemon that has just started. It used to launch over output that
  build had yet to write, and answered that nothing was verified (FSHW-221).
- fix: when a check's wait on the daemon gives up, the reason in the verdict and in the `-a` envelope names that wait and
  its limit. A scan wait's reason was "the check ended without publishing a verdict for this invocation", and a verdict
  wait's was that coverage could not be confirmed (FSHW-222).
- feat: `fshw status`, and the progress lines of `check` and `confirm`, say that a build waits for admission and since when:
  `waiting for admission since 14:02:07 (1h 5m): queued, its work has not started` (FSHW-218).
- feat: `fshw analyze` runs only the configured analyzers on the tree on disk, with the analyzer set and
  warnings-as-errors of `check`. It starts no build, no test and no daemon. It exits 0 when clean, 1 with each finding
  (file, line, code), and another code when it could not finish (FSHW-217).
- fix: a refused `rerun` stops the daemon it started, also when `FSHW_IDLE_EXIT_MIN` gives that daemon an idle window
  (FSHW-217).

## 0.14.0-alpha.177 - 2026-12-28

- feat: with an idle window set by `FSHW_IDLE_EXIT_MIN`, `test-rerun`, `rerun` and `format` leave the daemon they started
  running, so the next `check` starts warm. The window ends that daemon, or the pressure floor sooner when memory is
  short. Without the variable, or with `0` or `false`, they stop it as before (FSHW-214).
- feat: `confirm --from-records` takes each test project whose green full run is on record at its current inputs from
  that record, runs every other project whole, and names the run behind each project it took (FSHW-204). A record counts
  only when every verdict that graded its run was green, given by the same fshw build under the same `.fshw.json`, with
  the project's key unchanged when the verdict was given. The scope's `cause` reads `records-requested`. `check` and
  `confirm` now put on record what they said of the run they graded.
- fix: `confirm --fresh` does not grade a run that took projects from records (FSHW-204).

## 0.14.0-alpha.176 - 2026-12-27

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.175 - 2026-12-26

- fix: `fshw stop` says that output may be incomplete only when it stopped a running plugin (FSHW-172).

## 0.14.0-alpha.174 - 2026-12-25

- fix: a `check --run-once` or `confirm --run-once` whose wait for the plugins times out exits 2, and its message and
  verdict name the plugin and the suites still running. It used to crash with exit 134. A timeout while waiting for the
  full run that `confirm` forces is reported the same way, where it used to be logged and passed over (FSHW-141).

## 0.14.0-alpha.173 - 2026-12-24

- fix: a `check` whose daemon stops during its wait gives what stopped it, in its message and as the verdict's reason: a
  daemon that stopped itself for its memory says so. The verdict used to say only `coverage could not be confirmed`
  (FSHW-147).
- fix: a `check` whose daemon stops during its wait recognises the stop from the daemon's reply, which now carries the
  stop's cause. That reply used to arrive as a bare `A task was canceled.` (FSHW-129).
- fix: the lookup verdict's record of a project re-run alone under starvation names the tests the re-run failed, so a
  later run that passes them clears it. A fail that names no test says so in its record, and a complete green run of the
  project on the same tree clears it (FSHW-156).

## 0.14.0-alpha.172 - 2026-12-22

- fix: `fshw status` and the verdict call a Running plugin wedged when it has made no progress for the wedge bound, not
  when its run is older than the bound (FSHW-130).
- feat!: `StatusView.Running` carries a `RunningClock` (age, and time since the last progress) instead of an age alone
  (FSHW-130).
- fix: a `check` whose daemon wedged and stopped itself under it gives that wedge as its reason, naming the plugin, in
  place of "a requested stop" (FSHW-128).
- feat: in agent mode, the command after a wedge self-stop carries the last-wedge breadcrumb in its envelope as
  `lastWedge`, whole, so a gate log names the plugin that wedged and what it waited on; it went only to stderr, which
  agent mode sends to the transcript. `fshw verdict` leaves the breadcrumb for the next verb that runs (FSHW-128).
- fix: `fshw stop` no longer answers `No daemon running` from its records alone. With nothing registered it now probes
  `.fshw/daemon.lock`: free, it says `No daemon is registered here` and names what it checked (exit 0); held by a
  process, it warns that the lock holder was NOT stopped and names `lsof .fshw/daemon.lock` (exit 1), where it used to
  report absence while an unregistered daemon held gigabytes (AUTOMATION-657).

## 0.14.0-alpha.171 - 2026-12-19

- fix: `fshw format` exits 1, saying why, when no file was offered to the formatter because project discovery failed or
  never completed; on a cold daemon it waits for discovery first (FSHW-83).
- fix: `test-rerun` prints, under each project that produced no result, why: the host's refusal of its filter, the last
  lines of its output when it wrote no report, or what a deferred project waits on (FSHW-79).


## 0.14.0-alpha.170 - 2026-12-15

- A signalled run waits for the verdict lock without overflowing its stack (FSHW-68)


## 0.14.0-alpha.169 - 2026-12-15

- A check re-selects failures a full run filed at its current K_P (AUTOMATION-2211)
- A watermark adopted from the box earns the shadow baselines it vouches for (AUTOMATION-2212)
- A cold-start run record names why the daemon started (FSHW-1)
- Stream the coverage ingest, and refuse it only when memory is critical (FSHW-48)
- Cover the SDK version parser's near-miss lines and restore RepositoryHostMode.fs's Linux branch floor to 100 (FSHW-38)


## 0.14.0-alpha.168 - 2026-12-13

- FSHW-8: a library with reflected definitions has one output identity in every checkout
- The SDK probe reads the version line, not a dotnet wrapper's banner (FSHW-23)
- Merge main into FSHW-15; keep the parsed run Caller over FSHW-5's raw environment reader (FSHW-15)
- Hand the run bracket its caller, so a gate's environment does not reach test records (FSHW-15)
- Merge main; the run bracket reads its environment through a reader tests replace (FSHW-5)
- FSHW-6: key a file outside the checkout by its absolute path in analysis records
- Launch the rerun queued behind the run check asked for in a request-only session (FSHW-5)


## 0.14.0-alpha.167 - 2026-12-01

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.166 - 2026-11-30

- feat: `fshw runs [--since WHEN] [--json]` (AUTOMATION-2043, ADR-083): the run records in `.fshw/runs.jsonl` as a table
  with a summary, or as JSON lines. `check` and `confirm` write their record when they end, from the verdict they
  published; a run killed before its finalizer is recorded as `killed` by the next invocation. `FSHW_RUN_TRIGGER`
  names a run's trigger (`land`, `gate`); `FSHW_QUEUE_WAIT_MS` reports the caller's own wait.

## 0.14.0-alpha.165 - 2026-11-29

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.164 - 2026-11-25

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.163 - 2026-11-25

- feat: `tests.restartFromBoxBaseline` (boolean, default `false`): a checkout with no full pass of its own restarts
  from the box's retained green baseline (AUTOMATION-1793 step 2). Anything but a boolean is a config error.

## 0.14.0-alpha.162 - 2026-11-23

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.161 - 2026-11-22

- feat: `fshw analytics` rolls up the nightly spot-check mismatches of every recorded night, whatever `--since`:
  nights, files sampled and mismatches in total, then each mismatch's night, plugin and file; `--json` carries them
  as `referencesShadowSpotChecks` (AUTOMATION-1816 step 2b).

- feat: when test-prune refuses S' because its index did not hold the run's analysis, the nightly shadow report files
  the test-prune comparison as invalid with the reason, logs it as a warning, and `fshw analytics` shows
  `test-prune INVALID`; the other plugins are still compared and the confirm's exit code is untouched (AUTOMATION-1816
  step 2b).

- feat: the nightly shadow report samples up to 50 `sameKey` files per plugin with a random seed, has each plugin
  recompute them with its cache bypassed, and records the seed, the sampled files and each one's outcome; `fshw
  analytics` shows the spot-check counts and seed (AUTOMATION-1816 step 2b). Nothing a gate runs, selects or serves
  changes.

- feat: `fshw analytics` shows the nightly's references-shadow summaries in its window (servable, analyzers and lint
  equal/mismatch/unverifiable, test-prune attributable/selector miss/flaky/differing/unverifiable and the impact-DB copy,
  or a host mismatch), and `--json` carries them as `referencesShadow`; with none in the window it lists the gap instead
  (AUTOMATION-1816 step 2b).

## 0.14.0-alpha.160 - 2026-11-21

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.159 - 2026-11-21

- fix: a file command whose arguments name an `.fsx` script declares the script's transitive `#load` closure as
  inputs (`PluginInputs.InputSpec.LoadClosure`, AUTOMATION-1840), so the shadow lookup no longer answers it from a
  pass recorded before a loaded file changed, and a start re-runs it. Its key changes once on upgrade, so such a
  command runs once at the first start.

- feat: AUTOMATION-1816 step 2b. With `cache.nightlyShadow` on, a `confirm --fresh` that kept no prior verdict and graded
  a run files the output-level shadow report after writing `.fshw/verdict.json`: it reads C, the quarantined classes and
  the watermark run (the full-suite run the previous verdict was relative to) before the run, then asks the daemon for
  the servable files and each plugin for its comparison, reads the tests' outcomes from the two runs' CTRF reports,
  and writes `.fshw/references-shadow/<runId>.json` plus a line in `.fshw/references-shadow.jsonl`. On another host
  than `landHost` the report says `hostMismatch` before any lookup. A filtered `check`, a reused confirm and the switch
  off write nothing and ask nothing; the exit code is always the confirm's.

## 0.14.0-alpha.158 - 2026-11-21

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.157 - 2026-11-21

- feature: `.fshw.json` key `cache.referencesKey`: `"off"` (the default) or `"shadow"`, which runs AUTOMATION-1816's references key in shadow (verified against every cold check, recorded in `scan-metrics.jsonl` as `referencesShadow`, never served). Any other value fails the load: serving from it is not built. With the key on, the startup `check-result cache:` line says `references key: shadow`.

## 0.14.0-alpha.156 - 2026-11-20

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.155 - 2026-11-19

- feature: `.fshw.json` key `checker.maxConcurrentChecks` bounds how many files the daemon type-checks at once
  (AUTOMATION-1779). A positive whole number; `0`, a negative, a fraction, a string or `null` refuses the config with
  `checker.maxConcurrentChecks must be a positive whole number`. Absent, the bound is one check per processor, as
  before. It was fixed at the processor count with no key, so the only lever, `DOTNET_PROCESSOR_COUNT`, also shrank
  MSBuild nodes, test threads and every other processor-sized pool. The daemon logs the bound in effect at startup as
  `[config] checker: maxConcurrentChecks=N`. A repository host's sessions share one bound: its launch worktree's.

## 0.14.0-alpha.154 - 2026-11-18

- fix: `fshw audit --store <a cache home's outcome store>` audits test evidence (AUTOMATION-1767). It read VACUOUS
  "the clean store holds no key of this kind" for every such store, because `--store` dropped the audited evidence
  store. A store at `<home>/cache/outcomes/<namespace>/v1` now brings `<home>/cache/evidence/<namespace>/v1` (so does
  `--clean`); `--evidence <dir>` names the audited evidence store for any other `--store`. Without one, test-evidence
  is `NOT AUDITED: <which side, and what to pass>` on its line, and in the JSON a top-level `notAuditedKinds`
  (`[{kind, reason}]`), in neither `kinds` nor `vacuousKinds`. Exit 3, as vacuous: a kind not audited answers nothing.

## 0.14.0-alpha.153 - 2026-11-17

- feat: `fshw status` says when the daemon is waiting for a client after a VCS operation (AUTOMATION-1705), with a
  line such as "vcs: tree changed by a VCS operation (X -> Y); waiting for a client", naming the operations, read
  from the daemon's `vcs` reply (`IpcParsing.vcsOf`). A daemon that sends none prints nothing. `status --repository`
  prints the same line under each hosted session that waits. `.fshw.json` accepts `"afterVcsOperation"`:
  `"checkUnasked"` (the default) or `"waitForClient"`, which turns the wait on; any other value refuses the config.

- feat!: `fshw analytics` reads several outcome stores (AUTOMATION-1744): `--store` repeats, and the stores are
  analysed as a union, each named by its directory (`OutcomeAnalytics.StoreSource`). With no `--store` it reads this
  repository's box-wide store, as before. A flaky test pairs a red and a green across stores and machines (grouped by
  test, tree and tool, with no key and no machine); each side names its run, machine and the store(s) it was read from,
  and the finding gives its red-of-runs rate per store and per machine, so a red only one machine sees stays visible.
  A run several stores hold (the same run id, project and machine, as in a daily log copied between stores) counts
  once; so does a record several stores hold. The input-set flaky section, reds later green and reuse group by key,
  so they stay per store. Breaking for `--json` consumers: the schema is now `fshw-analytics-v2`; the per-store sections
  and counts move under `stores`, each finding carries `grouping` (`key` or `test-tree-tool`), and a flaky test's
  `redRun`/`greenRun` strings become `red`/`green` objects (`runId`, `machine`, `from`), with `byStore` and
  `byMachine`; `sources` items are `{store, via}`. `OutcomeAnalytics.analyze` takes the stores' reads
  (`readStores`) in place of one store's scan, rows and log.

- feat: `fshw analytics` reads flaky tests from the daily test-row log too (AUTOMATION-1744), so a flake whose red
  record the store has since evicted is still found. A run read from both the index beside its record and the log
  counts once (by run id and project); each flaky test names its sources, `index` (the strict same-key join), `log`, or
  both. It reports every log file it could not read, with a count, beside the unreadable lines. `--json` adds
  `sources` per flaky test and `testRowIndexRuns`, `testRowLogRuns`, `unreadableTestRowLogFiles` and
  `unreadableTestRowLogLines`. `.fshw.json` accepts `testRowsLog` (`ttlDays`, `maxMegabytes`) and refuses a bad one.

- feat: `fshw analytics` reports flaky TESTS (AUTOMATION-1744): one test on one tree by one tool recorded both passed
  and red (failed, timed out, cancelled or other), with how many runs recorded each outcome and the newest red and
  green run ids, from the per-test rows the store files beside each test record. Skipped is neither. `--json` carries
  them under `flakyTests`, with `testRowRuns` and `unreadableTestRows`; a window with no rows is named as a gap.

- fix: an analyzer set refused for its FSharp.Compiler.Service band no longer trips the zero-analyzer startup guard:
  the daemon starts and every run is red with the refusal, which names each assembly, its FCS and the host's
  (AUTOMATION-1706). `DaemonConfig.analyzerLoadFailure` decides it from the handler's `AnalyzerSetLoad`.

## 0.14.0-alpha.152 - 2026-11-16

- feat(trace): mutate --judge static measures fshw's static selection recall (AUTOMATION-1688)
- fix: AUTOMATION-1733 a file's static initializer is a dependency between its values
- fix(trace): a run never waits on output a leftover process holds; it stops what the run left running
- fix(trace): static judging leaves out classless tests and refuses an include that matches nothing
- Check that the order property's generators vary and regather every field of the inputs records
- Test a real build and publish beside a real options evaluation: filed on the first evaluation, replayed on restart
- Name the variables the test-evidence key reads by prefix alone, so the misses they cause can be counted
- Classify prefixed environment variables in the options key: unclassified ones stay keyed and are reported
- A build beside an options evaluation no longer stops it being filed: build output is a replay precondition, not a key
- Stop keying host knobs in the options and test-evidence keys: a named list, each with its reason
- fshw audit refuses an unknown --kind instead of answering vacuous
- Make EmitFileChanged internal, and test at the daemon level that the start's re-run reaches no other plugin
- Pin DebouncedWork's settled-receipt arm, the branch one CI run reached by luck and the next did not


## 0.14.0-alpha.151 - 2026-11-16

- A daemon start stops racing its own build: a plugin re-run reaches that plugin alone
- Write every set an options evaluation gathers in one canonical order
- Build each gitignore matcher only when a query of its kind needs it
- Cover FileIdentity's platform-neutral code on Linux, and floor each platform per edge
- Walk the repository root once for every declared pattern, not once per plugin
- Name the phase timer an interface: Timing.IPhaseTimer
- Resolve each required plugin's keying as a union, so a declared plugin cannot lack its key
- Key declared-input plugins in Core's lookup too, from one definition of what each plugin reads
- Read a tree's file hashes through a stat-validated cache, with a full re-read kept for lands
- Compile each .gitignore rule once, and skip a rule a path cannot match
- Time the parts of the tree walk behind FSHW_LOOKUP_PHASES, for experiment E5
- Time a lookup's phases behind FSHW_LOOKUP_PHASES, for experiment E5
- Keep FsHotWatch.Core off FSharp.Core's printf engine, and fail the build if it returns
- Put the lookup verdict of a tree in Core, and read the shadow through it
- Move the daemon's identity and the test-failure clearance into FsHotWatch.Core, unchanged
- Define the required plugins once, in Core, from the raw configuration
- Move the outcome store and the repository identity into FsHotWatch.Core
- Move the tree walk and hash into FsHotWatch.Core, unchanged
- Move unreadable files aside when a deterministic action files a computed record
- Move format records and suspect-recheck receipts onto IOutcomeStore
- Move test evidence and test baselines onto IOutcomeStore, with Wired collection
- Move TestPrune analysis records onto IOutcomeStore
- Move analyzer records onto IOutcomeStore
- Move options records onto IOutcomeStore
- Move check records onto IOutcomeStore, with the last-keys index as a capability
- Move the lookup path's callers onto IOutcomeStore, with GC as a capability
- Let the lookup path read and file through IOutcomeStore
- Record that StoredRecord.Outputs is owed a type per kind
- Move L1, the outcome store's records, into FsHotWatch.Core
- Move R(c, T) into FsHotWatch.Core, unchanged
- Move ActionKey and LookupVerdict into FsHotWatch.Core, unchanged
- Ship FsHotWatch.Core inside the FsHotWatch package, not Analyzers


## 0.14.0-alpha.150 - 2026-11-14

- fix(core): a directory removed mid-walk is absent, not a hole (AUTOMATION-1721)
- docs(changelog): a directory vanishing mid-walk now leaves the tree hash computable (AUTOMATION-1721)
- CHANGELOG: name the case-insensitive pattern matching as a fix of its own
- Fix the 1577 land-check: analyzer findings, coverage of the new lines, and a floor for PluginInputs
- Hold every whole-tree plugin to running on a first scan, over the registered plugin set
- Test the start re-run on a real daemon, and route both starts through one step
- Report lookup agreement in the nightly audit, and alarm on 0% or a lookup green on a red
- Run a declared-input plugin at daemon start when nothing is on record for its inputs
- Answer an idle plugin from its last outcome while its own declared inputs are unchanged


## 0.14.0-alpha.149 - 2026-11-14

- fix: a test project an earlier checkout ran, and the current tree no longer has, no longer reds a green run with
  "symbol(s) still owed to tests in P" (AUTOMATION-1717). Leftover build output or fshw state never makes a project
  owe: it must be configured, in the discovered inventory, or have its test sources in the tree. See
  FsHotWatch.TestPrune.
  Once this ships, the remote-ci block that drops a slot's `test-history.json` and `deps-baseline.json` when the
  tree's project set changes can be removed: neither feeds what is owed, and the index rows that did are now judged
  against the current tree. Shadow outcome records (`.fshw/shadow/`) naming an absent project need no cleanup either:
  they are diagnostic only, never change the exit code or `verdict.json`, are keyed by the tree they describe, and
  their lookup requires only configured projects.
  A run's summary names any project judged absent, e.g. `(1 symbol(s) not owed: project Sim is no longer in this
  tree)`, so a wrong judgement shows on a green run too.

- feat: `fshw audit --shadow-log <log>` (repeatable) adds LOOKUP AGREEMENT to the report (AUTOMATION-1577, ADR-074), as
  `fshw-bench audit --shadow-log` does for the nightly; the nightly workflow passes its workspace's shadow log.

- **Behaviour change:** after a daemon (re)start, a file command with a `pattern` runs once even though no file it
  matches changed, when nothing is on record for its inputs as they are now. A LATENT failure in such a command (a
  broken `build.fsx` type-check under intelligence's `*.fsx` command, say) therefore turns the FIRST check after a
  restart red, where that check stayed green before because the command never ran. Off with the shadow
  (`FSHW_OUTCOME_SHADOW=0`). AUTOMATION-1577, ADR-074.
- feat: a daemon start runs each declared-input plugin that has no record for its inputs as they are now (AUTOMATION-1577,
  ADR-074; ADR-059 §2, a miss means run), so a fresh checkout's idle file commands get on record once instead of
  staying missing until a match changes. `ShadowVerdict.unrecordedDeclared` names them; `rerunUnrecordedDeclaredIn`
  re-runs each on a daemon's host through `PluginHost.RerunPlugin` and returns them, and `startDeclaredInputs` is it
  switched by `FSHW_OUTCOME_SHADOW`, which both starts call; `runUnrecordedDeclared` returns the names it re-ran.

- fix: the shadow lookup answers an idle file command from its last outcome while the files its pattern matches are
  unchanged, instead of reporting it missing on every tree it did not run on (AUTOMATION-1577, ADR-074; every
  intelligence check since 1568 read missing on `plugin:file-cmd-*.fsx`). `DaemonConfig.requiredPlugins` and
  `nonTestPlugins` give each required plugin with its `LookupEligibility` (`requiredPluginNames` and
  `nonTestPluginNames` are their names); `configuredRequiredPlugins` reads them from `.fshw.json`.
  `ShadowVerdict.Configured.RequiredPlugins` is `PluginInputs.RequiredPlugin list` (breaking for a caller that built
  it from names). `pluginKeyFor` keys each plugin by its eligibility and `recordsKeyed` files under it (`recordsOf`
  keeps the whole-tree key). A missing plugin that declares no inputs is named, with why, in `noDeclaredInputs` and
  in the shadow line's `lookup.noDeclaredInputs`; `lineAs` and `line` take that list.

- fix: a restarted daemon diffs from this checkout's own full pass instead of running the full suite again (AUTOMATION-1682,
  ADR-071; not in alpha.148). A replayed full pass files the `test-baseline` record; a restart diffs from the tree the
  index is sealed at when this checkout's full suite passed it (the ledger keeps 20); and a full pass whose index seal
  lags its receipt tree only in paths that are no input of the index (a bundle `beforeRun` generated) re-seals there,
  so `.fshw/restart-selection` can read `selects-correctly` in a checkout with a `beforeRun`. See FsHotWatch.TestPrune.

- feat: a run whose activity log outgrew its share says so after its summary — `activity cap dropped N earlier log
  lines` — read from `lastRun.activityDropped` (AUTOMATION-1703).

- feat: `ShadowVerdict.observeWith` and `observeReadWith` take any `OutcomeRecords.IOutcomeStore` (AUTOMATION-1695).
  Collection is a capability the caller wires in: `observeWith` takes a `Collect` (`collectDue store` for the disk
  store's `GcIfDue`, `collectNothing` for a store with none). Breaking for a caller that passed the disk store: add
  `(collectDue store)` before the configuration. `kpStoreFor` returns `IOutcomeStore option`. Behaviour unchanged.

- refactor: `ShadowVerdict.requirements`, `Configured` and the key functions are thin wrappers over
  `FsHotWatch.Requirements` in FsHotWatch.Core (AUTOMATION-1695). Signatures unchanged; `Configured` is an abbreviation.

## 0.14.0-alpha.148 - 2026-11-14

- feat: `tests.projects[].runtimeSelection` names who decides and what is recorded: `"runtime"` (the default),
  `"runtime/record-static"` (runtime decides, unchanged, and each completed impact run files a record of what static
  selection alone would have run, with outcomes) or `"static/log-runtime"` (AUTOMATION-1686, ADR-070). `"decide"` and
  `"shadow"` still parse, as aliases of `"runtime"` and `"static/log-runtime"`, for one release; any other value is
  refused naming the three spellings. `"runtime/record-static"`, like `"static/log-runtime"`, is refused on a project
  that collects no coverage for impact.

- feat: `fshw audit` marks a kind that compared nothing `VACUOUS` on its own line, and its `--json` report gives each
  kind `vacuous` (with `vacuousReason`) and a top-level `vacuousKinds` (AUTOMATION-1684). A vacuous kind's line and
  JSON entry used to look like a clean kind's; only the trailing `audit: VACUOUS` line and exit 3 said otherwise. Exit
  codes are unchanged.

## 0.14.0-alpha.147 - 2026-11-14

- feat: `"analyzerRecords"` defaults to `"on"`, no longer `"shadow"` (AUTOMATION-1585, ADR-059 §39). An `analyze`
  record now answers its key in place of a live analysis, a replayed check included, so a daemon starting at a tree
  any checkout already analysed demands no live check. The shadow agreed completely: the nightly replay audits agreed
  on analyze 778/778 and 784/784, and on intelligence tree 0d6bd981 (fresh workspaces, main-built fshw) `on` ran 0
  live analyzer checks against `shadow`'s 2,786, with an idle live heap of 0.36 GB after GC against 7.72 GB (footprint
  1.9–3.3 GB against 9.7 GB), a green gate and 0 shadow/on disagreements. **Fallback:** `"analyzerRecords": "shadow"`
  in `.fshw.json`, or `FSHW_ANALYZER_RECORDS=shadow`, restores the previous default; `"off"` / `off` turns records
  off entirely. Both values stay supported.

- feat: `fshw stop`, a restart and a one-shot verb's release tell the daemon who is stopping it: the command line, pid
  and cwd, which the daemon logs as its stop cause ahead of "Daemon stopped." (AUTOMATION-1675). A signal and a
  `.fshw.json` change are logged as causes too. `installDaemonSignalHandlers` and `onDaemonSignal` hand the stop the
  `DaemonStop.DaemonSignal` received instead of a name and an exit code.

- fix: the daemon log's default location is `.fshw/logs/daemon.log`, no longer `logs/daemon.log` (AUTOMATION-1543).
  `logs/` sat inside the checkout every native stream watches, so each log flush came back to the daemon as a
  file event that fseventsd queued for every client of the tree until that client drained (one land daemon's log
  reached 207 MB inside its own watched root). `.fshw/` is excluded in the kernel at stream creation and never
  visited by the polling walk. `"logDir": "logs"` in `.fshw.json` keeps the old place. A start that finds a
  `logs/daemon.log` left by an earlier fshw says once that it is no longer written; nothing deletes it.
  `.fshw/verdict.json` and `.fshw/test-runs/` do not move.

- feat: `fshw audit --kind all` audits every record kind, including the test-evidence store when the clean store is
  named by `--clean-home` (AUTOMATION-1633). A path-only difference between two checkouts is no longer a mismatch.

- feat: `fshw audit`, the clean-recompute audit of ADR-059 §35 (AUTOMATION-1633): `nix build --check` for the
  outcome store. It compares the records this repository's box-wide store holds with the records a from-scratch
  recompute filed (a check run with an empty `FSHW_CACHE_HOME`, named by `--clean-home <dir>` or `--clean <store>`)
  under the SAME keys. Equal keys with different outcomes are a key that missed an input. A seeded sample per kind
  (`--sample`, default 200, `0` for every shared key; `--seed`), `--kind` (default `check`), `--key` to audit named
  records, `--prefer-input <label>` to sample a key shape first, `--json` / `--out` for an `fshw-audit-v1` report.
  Exit 0 agree, 1 mismatch, 3 nothing compared, 2 usage. Reads both stores; quarantines nothing; never contacts the
  daemon.

- feat: `.fshw.json` `optionsRecordsPortable: "off" | "shadow"` (AUTOMATION-1602 (b)), default `"off"`, and
  `FSHW_OPTIONS_PORTABLE` to override it. `"shadow"` logs what an options record filed in another checkout
  of the same tree would have replayed, and whether it agrees with the evaluation, without serving it; see
  the FsHotWatch core changelog. `"on"` is refused until the shadow has earned it.

- feat: `"analyzerRecords"` in `.fshw.json` (`"off"`, `"shadow"`, `"on"`; `FSHW_ANALYZER_RECORDS` overrides it) files
  each analysis box-wide as an `analyze` record, so daemons at different trees stop evicting each other's analyses
  (AUTOMATION-1585, ADR-059 §37). `shadow`: records are filed and each live analysis of a filed key is compared
  with its record (a disagreement is logged at warning, naming the field), but a record never answers; `on` (the
  default since ADR-059 §39, see above) lets records answer, so a start at a tree any checkout already analysed
  analyses nothing. One-time effect of
  upgrading: the first start of each workspace re-analyses, once, the files its task cache answered before their
  records were filed. With `includeOutsideRepo` there is no repository root to name paths under, and records are off.

- perf: a shadowed verdict evicts from the outcome store through `GcIfDue` (AUTOMATION-1665), so it reads the whole store
  at most once per 6 h instead of on every recorded verdict.

- fix: `check --run-once` and `confirm --run-once` refuse to run beside a live daemon on the same workspace
  (AUTOMATION-1657). A daemon left by an earlier `fshw check` builds and tests the same tree over the same
  `.fshw/` state while the gate's in-process host does, so the gate's verdict depended on it: `mise run ci`
  went red 3/3 in a workspace holding one and green on the same tree without. When `.fshw/daemon.pid` names a
  live process, the gate now exits **2** before any hook, claim or run, naming the pid and `fshw stop`. A pid
  file whose process is gone does not refuse.

- fix: `scope.testsByCause` no longer books each project under its first-listed cause only (AUTOMATION-1611). A
  project several causes selected is counted under each of them, so symbol hits in a project runtime coverage ran in
  full now appear under `changed-symbols` instead of vanishing into `runtime-coverage`. Each entry gains `only` and
  `byProject` (`{project, tests, only, selected, classes, alsoSelectedBy, ran}`): what the cause selected in each
  project, the other causes that overlap it, the tests no other cause selected, and the project's run mode. The counts
  therefore overlap and no longer sum to the tests the run executed. The counts are made when the verdict is built
  (`Verdict.create` takes the class-count reader, `Verdict.classTestsOf`) and read back as written. A verdict
  written before this change has its counts recomputed on read with every cause counted whole. Same keys and types
  for the existing fields, no consumer in this repository reads them, so the verdict schema stays
  `fshw-verdict-v2`. `scope.selectedBy` entries carry the new `namedClasses` and `ran` (see the
  FsHotWatch.TestPrune changelog).

- fix: the analyzers task cache no longer replays an entry across a compiler-service, FSharp.Core or analyzer SDK change,
  and its host code is covered by a named, golden-tested schema constant (AUTOMATION-1629; see the FsHotWatch.Analyzers
  changelog). **One-time effect of upgrading:** every analyzers cache entry is re-keyed once, so the first check runs the
  analyzers on every file; check, options and analysis records are unaffected.

## 0.14.0-alpha.146 - 2026-11-13

- feat: `.fshw.json` `coverage` may be an array of floor sets, and a set may name `projects`
  instead of `searchDir` / `reports`: each project's report as the full-suite run being judged
  kept it in its own run directory (AUTOMATION-1642). A project that is not a coverage-collecting
  `tests.projects` entry is a config error. This repository's `mise run ci` now grades its three
  floors files inside `confirm` and no longer runs the suite a second time for coverage.

- feat: `.fshw.json` `tests.projects[].runtimeSelection: "decide" | "shadow"` (AUTOMATION-1645), default `"decide"`.
  `"shadow"` keeps collecting runtime coverage and logs what it would add to each impact launch without running it;
  see the FsHotWatch.TestPrune changelog. Any other value, or `"shadow"` on a project that collects no coverage for
  impact, is refused at load.

## 0.14.0-alpha.145 - 2026-11-12

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.144 - 2026-11-12

- perf: upgrading fshw no longer cold-scans every workspace when the release changed nothing a check computes
  (AUTOMATION-1616). The check-record, options-record and test-prune analysis-record keys named fshw's own assembly
  builds, which move every release; each now names an explicit schema constant instead, bumped by hand when a change
  makes older records wrong, and still names FCS, FSharp.Core, Ionide, MSBuild and TestPrune.Core's release. **This
  release (0.14.0-alpha.144) changes those keys once more, since the term is removed, so its first scan is cold; the
  saving starts at alpha.145.** See the FsHotWatch core and FsHotWatch.TestPrune changelogs. One-time effects of upgrading
  to alpha.144: one more cold first scan in every workspace; stored test evidence stops applying once, since every
  test-evidence K_P changes, so each test project runs once more. From the next release on, a release that does not
  change the compiler service, FSharp.Core or a record schema constant replays the records the previous one filed.

## 0.14.0-alpha.143 - 2026-11-12

- fix: the ADR-059 shadow requires `plugin:<name>` for every non-test plugin `.fshw.json` configures, not for the ones the
  verdict happened to report (AUTOMATION-1568). A configured plugin that never ran is left out of `plugins[]`, so the lookup
  agreed green without it. It is now missing (`stricter`). The test plugin is required beside its configured projects, so a
  test-prune failure no project carries stays red. An unreadable `.fshw.json` logs a line with direction `not-compared` and
  the reason; it carries `agree: false`, so it breaks a consecutive-agreement run as ADR-059 §8 counts one.

## 0.14.0-alpha.142 - 2026-11-11

- BREAKING: `.fshw.json` is refused, with a config error naming the key, when it carries a top-level key nothing reads
  (AUTOMATION-1564). An ignored key let a typo switch a gate off: `"test"` for `"tests"` configured no tests, and `check`
  went green having run none. Comments stay allowed: a key starting with `_` (e.g. `"_comment_build"`) and `"$schema"`
  are not configuration and are never refused.
- BREAKING: a `fileCommands` entry must name a non-blank `command` (AUTOMATION-1564). A missing one used to default to
  `echo`, which always succeeds.
- BREAKING: a top-level `beforeRun`/`afterRun` must be a command string or `false`, and `tests.beforeRun` a command
  string, an array of command strings, or `false` (AUTOMATION-1564). Any other shape used to read as no hook, so the step
  never ran.
- BREAKING: two `tests.projects` entries with the same `project` are refused (AUTOMATION-1564). Results and reports are
  keyed by the name, so the first entry's result hid the second's.

## 0.14.0-alpha.141 - 2026-11-11

- fix: the ADR-059 shadow files a baseline for every project that passed the run today's watermark records (AUTOMATION-1536). A
  watermark run with one red project published red, so it named no run, and its passing projects read as missing to the lookup later.

- fix: agent mode is machine-only on the last two paths that were not (AUTOMATION-410). A root-level plugin command, including
  one no plugin serves or a daemon that cannot be reached, and a `.fshw.json` that cannot be loaded now answer with the
  `fshw-agent-v1` envelope on stdout and nothing on stderr. A config error keeps exit 2, and its message is in the envelope. What `.fshw.json` logs while it loads no longer reaches
  stderr in agent mode: it goes to the transcript, except on `verdict`, which keeps none.

- fix: a coverage write queued behind an indexer flush no longer fails with `database is locked` (AUTOMATION-784). The daemon's
  test-impact DB waits up to 5 minutes on a held lock; TestPrune.Core's 30s default was shorter than a measured 58s cold flush.

- fix: a restart served from check records no longer reads as a full re-typecheck (AUTOMATION-1520). The scan's log line and
  its `check-result cache` progress now say how many files were replayed from check records, and `scan-metrics.jsonl`
  carries `cacheReplays`; a replay is no longer counted as a cache miss.

- fix: a client wait (`WaitForScan`, `WaitForComplete`, `WaitForRest`) is judged by whether the work it waits on is
  moving, not by its own age (AUTOMATION-1520). A healthy cold scan is never called WEDGED and never told to `fshw stop`;
  a wait on work silent for 10 minutes still is. A wait cut off by the verdict deadline while its work moves says the
  daemon is not wedged.

- fix: `confirm`, `test-rerun` and the other one-shot verbs stop the daemon they started only if the daemon says nobody
  else is using it (AUTOMATION-1197). The release used to read the run claims, which only `check` and `confirm` hold, so a
  `test-rerun` that reused the daemon had it stopped under it. The verb now asks with `ReleaseIfSole`, and when the
  daemon stays up the CLI says who for.

## 0.14.0-alpha.140 - 2026-11-09

- feat: `scope.selectedBy` and `scope.testsByCause` name `composition-root-restored`, ranked immediately above
  `changed-symbols`, and `fshw explain` says when a file's selection includes projects the fail-safe restored
  (`restoredProjects` in `--json`) (AUTOMATION-1515).

- feat: the verdict file names the re-check run for its tree under `suspectRecheck` (`{tree, rechecked: [{file, why}],
  survivors}`, `why` is `fcs-internal` or `diagnostic-only`; `null` when none ran), read from the outcome store so it
  outlives the daemon that ran it (AUTOMATION-1124).

## 0.14.0-alpha.139 - 2026-11-08

- **feat: the verdict file's `scope` records `price`**, what the graded selection was priced at before it ran (`estimateMs`, `pricedClasses`, `unpricedClasses`, `unpricedProjects`), read from the `test-scope` reply. Absent or `null` where the run was not priced; a shape this build cannot read makes the scope unreadable.

## 0.14.0-alpha.138 - 2026-11-04

- Finish: AUTOMATION-975 shadow judges theory-row failures and pins that it never changes a launch
- Finish: AUTOMATION-1489 the wedge monitor reads the host's awake stamps, the age fshw status reads
- Finish: AUTOMATION-1490 a run's shared static-init scopes are stored once, as a scope set
- Merge: AUTOMATION-1434 into the AUTOMATION-1473 landing
- Merge: main into the AUTOMATION-1473 landing
- Finish: AUTOMATION-1473 a declared timeout message counts as a timeout under starvation
- Finish: AUTOMATION-1489 fshw status and the verdict judge a wedge on the daemon's awake age
- Finish: AUTOMATION-1434 an older-shape ratchet table is rebuilt, and a schema abort names its cause
- Finish: AUTOMATION-1484 a traced project's traces are stored as soon as its result is final
- Finish: AUTOMATION-1484 the trace store compiles each statement once per write
- Finish: AUTOMATION-1488 product deadlines run on the awake clock
- Finish: AUTOMATION-1456 one process-alive probe, and each caller's reading of an unknown
- Finish: AUTOMATION-1455 a symbol's location is a union both stores round-trip
- Finish: AUTOMATION-1453 a cached file keeps its attributes through a project rebuild
- Finish: AUTOMATION-1454 NamedDispatch judges a parse by its error diagnostics
- Finish: AUTOMATION-1469 a replayed clean analysis clears a file's could-not-be-analysed state
- Finish: AUTOMATION-1486 a hosted session marks its root before its attach is answered


## 0.14.0-alpha.137 - 2026-11-04

- chore: rebuild to bundle updated dependencies


## 0.14.0-alpha.136 - 2026-11-03

- fix: the shadow files each passing project's baseline from the full-suite run that earned the
  watermark when that run was not the graded run, as on a cold checkout's first check
  (AUTOMATION-1476, ADR-059 §26). New: `Observation.BaselineRunId`. Only baselines are filed; the
  run's suites stay impact records, so `confirm` is unaffected.

- fix: a `fshw verdict` read finds the K_P test records the check it reads back found
  (AUTOMATION-1443, ADR-059 §26). Each publication files the K_P key the daemon named per project,
  under the tree and binary (`outcomeKeyKey`, `outcomeKeyRecords`). A read recovers the keys
  (`recordedOutcomeKeys`, `withRecordedOutcomeKeys`) and judges them as the check does. A read on
  another tree or binary finds none, and a `confirm` read never reads a cleared fail as a pass.

- fix: a check's shadow lookup no longer stays red on a tree whose earlier check failed a test that
  a later check on the same tree ran again and passed (AUTOMATION-1472, ADR-059 §25). The shadow
  files a failed suite with the failures it names. A later publication's passing suite files the
  clearance of that fail. It reads its passed names from its report (new `Suite.Report`) only
  when such a fail is on file. New: `ShadowVerdict.namedFailures`. A timed-out suite, or one with
  `other` rows, names no failures, so neither path clears it.

- fix: the shadow lookup of a `check` reads a K_P full-suite fail as a pass when a later run at the
  same K_P passed every failure it named (AUTOMATION-1444). That was 18 of the 19 disagreements in
  a replay of 100 intelligence commits: the full suite failed one test, the check's re-run passed
  it, today graded green, and the lookup stayed red. `confirm` still requires the full suite
  itself to pass. A failure nobody named, one the re-run did not pass, or a newer fail stays red.

## 0.14.0-alpha.135 - 2026-11-02

- fix: the CLI passthrough of the last three commands that printed an empty status display now
  says what they answered (AUTOMATION-1466 follow-up).
  - `analyzer-findings` is judged against the disk and rendered as `fshw findings` renders it, with
    the same exit codes (0 clean, 1 failing findings, 2 incomplete, 4 stale, 6 refused). New:
    `Findings.ofReply`.
  - `test-scope` says what the last run covered and names the run. A scope the daemon did not
    report is no verdict (3).
  - `check-reach` says what `check` would have run, which failing tests it would have reached or
    missed, and its failure recall. A reach that was not recorded or not decided is no verdict
    (3).
  - With these, every plugin command has its own renderer, and no typed reply is read as a
    status map.

- fix: the informational replies say what they answer instead of printing an empty status display
  (AUTOMATION-1466).
  - `warnings` gives the lint warning count and the number of files. It exits 1 when there are
    warnings, unless warnings are excused, as in `fshw check`.
  - `diagnostics` gives the analyzers loaded and the findings per file. It exits 0, because it
    counts every severity and `fshw check` is what decides.
  - `force-rebuild` says the next build runs for real, not from the cache.
  - `set-scope` names the scope it set.
  - `flaky-tests` lists each test with its flakiness and run count.

- fix: status replies with no settled answer exit by what they say instead of printing an empty
  status display with exit 0 (AUTOMATION-1466).
  - `build-status` before any build: no verdict (3).
  - A file command's `<name>-status`: "Passed" exits 0, "Failed" exits 1, and not yet run is no
    verdict (3).
  - `test-results` while a run is in progress or being committed: in flight (6).
  - `test-results` before any run has completed: no verdict (3).

- fix: `fshw affected-tests` and `fshw changed-files` list what they answer: each test as
  `project: Class.method` or each file, or that there are none. Both exit 0 (AUTOMATION-1466).
  Both reply with a JSON array, which the CLI used to refuse as a malformed reply (exit 3).

- fix: `fshw unformatted` says which files are unformatted. It exits 1 when any are, and prints
  "no unformatted files" with exit 0 when none are (AUTOMATION-1466). It used to throw on every
  reply, because the reply was read as a diagnostics response, and the passthrough reported the
  throw as a daemon error.

- fix: the coverage replies exit by what they say (AUTOMATION-1465). They all used to exit 0, so a
  ratchet that failed and a coverage check that failed both read as a green.
  - `coverage-ratchet` exits 1 when it failed or found no coverage report to ratchet from, and 6
    (in flight) when it did not get the coverage slot within its wait. It exits 0 only when it
    updated the thresholds.
  - `coverage-status` exits 1 for `FAILED` and 3 (no verdict) when no check has run.
  - A failure line is printed as a failure.

- refactor: the CLI renders the test-prune replies by their declared schemas, with the same
  output and exit codes as before. A run report, a busy run and a refusal go to their own
  renderers, now separate functions (`renderRunReport`, `renderBusy`, `renderRefusal`). A
  payload a schema does not describe is no verdict. `test-scope` and `check-reach` are gated
  by their schemas and still rendered by their shape. Known and kept: `affected-tests` and
  `changed-files` answer with JSON arrays, which the CLI refuses as "not a JSON object"
  (no verdict).

- refactor: the CLI renders the analyzers plugin's `diagnostics` and `analyzer-findings`
  replies by their declared schemas, with the same output and exit code as before. A payload
  either schema does not describe is no verdict.

- refactor: the CLI renders the coverage plugin's `coverage-status` and `coverage-ratchet`
  replies by their declared schemas and prints the line as before. A payload either schema does
  not describe is no verdict. Known and kept: a ratchet that failed or timed out still exits 0.

- refactor: the CLI renders a file command's `<name>-status` reply by its declared schema, with
  the same output and exit code as before. A payload the schema does not describe is no verdict.

- refactor: the CLI renders the format-check `unformatted` reply by its declared schema, as
  before. A payload the schema does not describe is no verdict. Known and kept: rendering an
  `unformatted` reply throws, typed or not, because it is read as a diagnostics response whose
  `files` is an object; a test pins it.

- refactor: the CLI renders the lint `warnings` reply by its declared schema, with the same
  output and exit code as before. A payload the schema does not describe is no verdict.

- refactor: the CLI renders `build-status` and `force-rebuild` replies by their declared schemas,
  with the same output and exit codes as before. A payload either schema does not describe is
  no verdict.

- refactor!: a plugin command's reply is rendered by the schema its plugin declares.
  `renderCommandReply` sends an output declared `Typed` to that schema's renderer
  (`IpcOutput.PluginReplies`). A schema this build does not know, or a payload its schema does
  not describe, is no verdict and names the schema. An output declared `Raw`, and a command that
  declares nothing, is read by its shape as before.

- refactor!: a command reply is parsed once, where it arrives, and matched on what it is.
  `IpcOutput.renderIpcResult` parses the daemon's reply; the new `renderCommandReply` renders a
  parsed one. `ScopeCommands.overIpc`, `findings`, the forced rebuild and plugin commands all
  parse through `Ipc.CommandReply`. A reply without the tag comes from a daemon of another fshw
  build. It is no verdict (exit 3), and the message names the mismatch and `fshw stop`. It is never
  read as output, a pass or a refusal; `findings` refuses it, and a scope command throws naming
  it. A plugin command's own output is still plugin-defined and is rendered as before.

- refactor!: scan progress is parsed, not scraped. `IpcOutput.scanProgressLine` takes a
  `ScanProgress.Reading`, and `ScanHeartbeat.waitReporting` reads one. A `ScanStatus` answer this
  build cannot parse (an untagged line from a daemon of another fshw build) is `Unrecognised`, and
  shows as a line saying so and naming `fshw stop`. It is never read as a scan's progress.

- refactor!: `CheckVerdict.CheckOutcome.Incomplete` carries an `Unverified`
  (`Files of count`, at least one, or `Unconfirmed`) instead of an `int` in which `-1` and `0`
  meant "no count known". New: `CheckVerdict.Unverified.ofCount`. The prose, verdict file and
  exit codes are unchanged.

- refactor!: one run-once scan runner. `RunOnceOutput.runOnceWithProgress`, a second runner with
  no scan progress, is gone, and `runOnceAndReport` takes the runner as its first argument.
  `fshw format --run-once`, its only user, now passes `ScanHeartbeat.runOnceWithProgress` as
  every other run-once path does, so a long scan there also prints its progress to stderr.
  `formatStalenessWarning` returns `string option` (`None` when nothing is stale) instead of an
  empty-string sentinel.

- refactor!: the thread-suspend setting is read from the environment once, into
  `ThreadSuspendInjection.Setting` (the runtime variable that applies and its value, and a
  non-blank opt-out). `launchOverride` and `startupLine` take a `Setting`, not an environment
  lookup; `inheritByChildren` returns the `Setting` this process started with, and `ownSetting`
  replaces `ownGetEnv`. Decisions and log lines are unchanged.

- refactor!: a `test-scope` reply's outcome keys are parsed where they are read.
  `TestRunReport.OutcomeKeys` and `Observation.OutcomeKeys` hold `ActionKey.KeyValue`s, and
  `IpcParsing.tryReadOutcomeKeys` drops a value that is not a key by failing to parse it, as it
  dropped one before. The shadow requires a K_P key as the value it is, instead of wrapping it in
  an `ActionKey` with no inputs.

- refactor!: the shadow lookup verdict's observation admits only states a publication can be in
  (ADR-059 §7). `Observation.FullSuite` and `Observation.ImpactFiltered`, two bools that could
  both be true, are one `Observation.Scope: GradedScope` (`FullSuite`, `ImpactFiltered`,
  `Unscoped`). `Observation.Command` is a `Verdict.Command`, not a string. `Observation.Concluded`
  is gone: it is `ShadowVerdict.concluded`, derived from `Today`, so a publication can no longer
  be green today and unconcluded. `ShadowVerdict.direction` returns a `Direction` union; new
  `Direction.token`/`tryParse` and `Class.token`/`tryParse`. `fshw analytics` parses a shadow
  line's direction and lookup class into those unions (`ShadowLine.Direction`, `ShadowLine.Lookup`,
  `ShadowDay.Directions`), and a line naming any other token is counted unreadable. The log and
  analytics JSON are unchanged.
- fix: a shadow publication over an impact-filtered run filed each unselected project's zero-test
  pass twice, so its log line's `recorded` count named those records two times. The store held
  one copy either way (a record's name is its content's digest), and no lookup changes.

- refactor!: `ConfirmTraces.unrecordedWarning` no longer takes the record policy: with
  `record: "off"` parsed as no `tests.traces` settings, every policy it could be given records.

- fix: on macOS, every process the CLI starts inherits `DOTNET_INTERNAL_ThreadSuspendInjection=0`,
  as a daemon's children already did (AUTOMATION-1425). A CLI that hosts the work itself
  (`--run-once`, an in-process `test-rerun`) started its test hosts, builds and helpers with
  injection at the runtime default. An explicit value and `FSHW_THREAD_SUSPEND_INJECTION=1` still
  win. The CLI's own runtime keeps the mode it started with: the knob is read only from the
  environment (a `runtimeconfig.json` entry does not reach it), so set it in the shell that runs
  `fshw` to cover that process too. Startup lines describe that mode, not the children's.

## 0.14.0-alpha.134 - 2026-11-01

- perf: `format: true` (the format preprocessor) files its per-file outcomes in the outcome
  store, so a daemon restart over an unchanged tree no longer runs Fantomas over every file
  (AUTOMATION-1436, ADR-059 §20). Measured on a copy of intelligence's 2,529 formattable
  files: 9.6–14.8 s before, 0.33 s after. On by default; `FSHW_FORMAT_RECORDS=0` turns it off.
  New: `DaemonConfig.resolveFormatRecords`.

## 0.14.0-alpha.133 - 2026-10-31

- fix!: the shadow lookup verdict (ADR-059 §7) no longer disagrees with a correct green in the
  three ways intelligence's land workspaces showed (AUTOMATION-1428). Each was bookkeeping in
  the shadow; none was a false green in today's verdict.
  - A failed suite that a later run of the same check ran again and passed is not filed. Both
    runs' suites were filed at the publication's one instant, and a tie goes to `fail`, so the
    lookup stayed red on a failure the outstanding-failure ledger had already cleared. A failure
    is superseded only when the report names every failed test and each one passed in a run
    that the check attributed later. New: `ShadowVerdict.supersededFailures`,
    `ShadowVerdict.runOrder`, `Observation.RunOrder`, `Suite.FailedTests`, `Suite.PassedTests`.
  - **`ShadowVerdict.baselineKey` takes only the project** (it took the producer too). Today's
    full-suite watermark does not depend on the fshw binary, so the first check after every
    fshw upgrade was missing every project. Baselines filed under the old key are not read.
  - A publication that did not conclude still files the baselines of the full-suite run it was
    graded from. It files nothing about its tree.

- feat: `fshw headroom` reports available and physical memory, the memory-pressure reading, and
  each `.fshw/daemon.pid` in the worktree and under `.workspaces/*` as live, stale (pid gone or
  recycled) or unreadable (AUTOMATION-1072). Report only: it stops nothing, deletes nothing and
  contacts no daemon, and it runs before the stale-pidfile cleanup other verbs do, so a stale
  pidfile it reports is still there afterwards.

- fix: a client under a different TMPDIR than the daemon can restart it (AUTOMATION-1423). The
  client read `.fshw/daemon.endpoint` once, at startup. When a config or binary change made it
  restart a daemon started under another TMPDIR (for example under `env -i`, which puts the
  socket in `/tmp`), it launched the replacement under its own TMPDIR and then waited for the old
  socket. It waited out the whole startup timeout and reported `Failed to start daemon` while the
  new daemon was serving. Every IPC call to the worktree's own daemon now reads the record when
  it is made (`resolvingIpcOps` / `worktreeIpcOps`).

- feat: `tests.traces.select` (`"off"` or `"shadow"`), refused when unknown or when `record` is off
  (AUTOMATION-975).

- feat: `check --run-once`, `confirm --run-once` and a daemonless `test-rerun` report their
  scan's progress line every 15 s while it runs, as a daemon-backed `check` does (AUTOMATION-1395).
  Before, a run-once scan printed nothing until it was over, so a slow scan and a stuck one
  looked the same. New: `ScanHeartbeat.runOnceReporting` and `ScanHeartbeat.runOnceWithProgress`.

- fix: a daemon reply that is valid JSON but not an object (an array, a string, `null`, a
  number) is reported as a malformed daemon reply and exits 3 (no verdict), instead of
  throwing `InvalidOperationException` from a field read (AUTOMATION-1079). The reply's fields,
  and each `projects` entry's, are read through `FsHotWatch.Json`, so a non-object entry or a
  non-integer count reads as absent.

- fix!: a `test-rerun` whose wait ran out exits 6 (in flight), not 1, and says nothing ran to
  completion (AUTOMATION-1400). When `--wait-sec` (default 600 s) expired with the run still
  queued or running, the command printed the daemon's one-line reason and exited 1, the same code
  as a failing test, with no per-project totals. It now leads with `NOTHING RAN TO COMPLETION …
  (not a pass)`, names the wait that ran out, and exits 6, the code `fshw verdict` already uses
  for "the answer is still being computed", so a caller can tell "wait longer" from "a test
  failed". Callers that treated any non-zero exit as not-green are unaffected; one that read 1
  as "busy or red" must learn 6.

- fix: a check killed with SIGKILL no longer leaves an older green as the answer
  (AUTOMATION-1420). A hard kill (an OOM kill, `timeout -s KILL`, power loss) runs no cleanup, so
  the `incomplete` record of AUTOMATION-1416 is never written. Its run claim stays in
  `.fshw/in-flight/` with a dead pid; when that claim started after the verdict was published,
  `fshw verdict` now reports the verdict as superseded (exit 4, `superseded: the last check (pid N
  on HOST, started T) died without a verdict …`), and `confirm` and a check with nothing to run no
  longer reuse it. The reader reports and never rewrites `.fshw/verdict.json`. A claim older than
  the verdict, or from the check that published it, changes nothing, and a live claim reads as
  in flight as before.

## 0.14.0-alpha.132 - 2026-10-30

- fix: a check that ends without a verdict of its own no longer leaves an older green as the
  answer (AUTOMATION-1416). Its terminal record (`the check was interrupted: …`, a signal, an
  exception, or `the check ended without publishing a verdict for this invocation`) used to be
  written only when no other invocation owned `.fshw/verdict.json`, so on an unchanged tree the
  previous green still matched the tree hash, and `fshw verdict`, `confirm`'s reuse and any
  tree-hash consumer read a check that never finished as green. Now a verdict published BEFORE
  the check began is superseded by the check's `incomplete`. A verdict published after it began
  (a newer or concurrent check's) is still never overwritten, and a check that answered by keeping
  the full-suite green already earned over this tree still leaves it byte for byte.

- fix: `fshw stop` names the work it interrupted (AUTOMATION-670): `Interrupted work in flight:
  build. Output it was writing may be incomplete; …`. A `check` whose daemon was shut down under
  it records `the check was interrupted: the daemon … was shut down … while build was running — a
  requested stop …, not a crash or an out-of-memory kill` instead of `the check ended without
  publishing a verdict for this invocation`.

- fix: a client waits out a starting daemon's FSEvents start-retry budget (AUTOMATION-1414).
  The daemon listens only once its watcher has started, and since AUTOMATION-1109 it retries a
  refused FSEvents stream for up to 85.5 s, but a client waited 30 s: it exited 2 while the daemon
  was still retrying, and the next client killed that daemon as stale and launched another, whose
  budget started over. The launch wait, and the wait for a daemon found starting, are now that
  budget plus 30 s (`DaemonStartupWaitSeconds`). Each still ends at once when the pipe listens or
  the daemon records a refusal, and the wait for a daemon found starting when its process is gone.

- fix: a client whose TMPDIR differs from the daemon's reaches the daemon (AUTOMATION-1106). On
  Unix .NET puts a named pipe's socket under the resolving process's `$TMPDIR`, so a client in an
  agent sandbox (`/tmp`) and a daemon started from a login shell (`/var/folders/…`) computed the
  same pipe name, looked in different places, and the client timed out with `Could not connect`
  against a live daemon. The daemon now records the absolute socket path it listens on in
  `.fshw/daemon.endpoint`, beside `daemon.pid` and removed with it; a client connects to that
  path while `daemon.pid` names a live process, and otherwise resolves the pipe name as before.

- fix: verdict timing attribution reads one clock (AUTOMATION-1092). Spans the daemon stamps
  with the wall clock were placed against an observed window measured by a Stopwatch, which
  stops while macOS sleeps, so daemon work done after a resume fell past the window and was
  dropped with no reason recorded. `observedElapsedMs`, hook offsets and daemon spans are now
  all wall time from the invocation's origin, read through `HostClock.Clock`; a suspension of
  at least 5 s during the invocation adds a `timingIncompleteReasons` entry
  (`host was suspended ~Ns during this invocation: …`). API: `Verdict.Invocation` holds
  `Clock: HostClock.Clock` and `Origin: HostClock.Reading` (`OriginUtc` is now a member), and
  `Invocation.startOn clock id` starts one on an injected clock.

- feat: `analyzers.scope` in `.fshw.json` — `{ "<configured path>": { "include": [globs] } }` or
  `{ "exclude": [globs] }` — runs one analyzer path only on the files its scope admits (gitignore-style,
  repository-relative globs). A path with no scope runs on every file, as before, and an unscoped config
  keeps its cache keys. A scope for an unconfigured path, or one that is not exactly one non-empty
  `include`/`exclude` list, is a config error (AUTOMATION-1367: one repository, two products' analyzer
  sets).
- build: package versions come from Directory.Packages.props (Central Package Management, now
  repo-wide; AUTOMATION-1367). A packed FSharp.Core (and, where referenced, FSharp.Compiler.Service)
  dependency is a floor at the same exact pin (>= 10.1.402, >= 43.12.402) rather than an `[x]` range,
  as TestPrune's packages already declare it.
- build: TestPrune.Core, TestPrune.Falco, TestPrune.Sql and TestPrune.SqlHydra are ProjectReferences to
  their source in this repository (AUTOMATION-1367), not PackageReferences to released versions. The
  bundled TestPrune.Sql and TestPrune.SqlHydra move to their current sources, 0.3.2 and 0.2.3 (were
  0.3.1 and 0.2.2); TestPrune.Core (13.5.2) and TestPrune.Falco (4.0.4) are unchanged.
- feat: a `confirm` that answers from an earlier verdict says so (AUTOMATION-1355). On an
  unchanged tree `confirm` reports the full-suite green `.fshw/verdict.json` already holds and
  runs nothing — documented since 0.14.0-alpha.4 and kept (ADR-059 §13) — but its output read
  like a run that had just executed. The human output now prints a `reused` line naming the
  verdict's own run id, when it was earned, and `confirm --fresh`. The agent envelope gains an
  additive `reused: {runId, producedAt}`, set whenever the verdict a `check` or `confirm`
  answered from was published before the invocation began. `.fshw/verdict.json` stays
  byte-identical. New: `AgentEnvelope.Reuse`, `AgentEnvelope.reusedBy`, `Facts.Reused`,
  `Verdict.describeReuse`. A gate that must report only a green earned in its own invocation
  runs `confirm --fresh`.
- feat: `fshw analytics` (AUTOMATION-1368): flaky, slow and trust analytics over the outcome
  store and the shadow ledgers. A pure read, with no daemon, no run and nothing quarantined.
  - **Flaky.** An action key (the same inputs) recorded both pass and fail, per subject, with
    counts, distinct checkouts and when it was last seen.
  - **Slow.** Nearest-rank p50/p90/max of the recorded `durationMs`, per subject.
  - **Trust.** Reds later green on identical inputs; runs a lookup would have answered (a
    record filed under a key that already held a pass); shadowed `fshw verdict` reads the
    store satisfied; and the store and the shadow ledger by UTC day, with each disagreement
    direction.
  - What the store does not record is listed under "Not recorded", never shown as a zero.
    Outcomes are per test project, not per test, and the runner's K_P records carry no
    duration yet.
  - Options: `--since <days>`, `--top <n>`, `--store <dir>`, `--shadow-log <file>`
    (repeatable; by default this checkout's ledger and every worktree's the store names),
    `--json` (`fshw-analytics-v1`). New module: `OutcomeAnalytics`.
- build(deps): remove CommandTree (was 0.13.0)
- build(deps): remove Microsoft.Data.Sqlite (was 10.0.11)

## 0.14.0-alpha.131 - 2026-10-30

- build: TestPrune.Core 13.5.2 and TestPrune.Falco 4.0.4 (were 13.5.1 and 4.0.2), in lockstep with
  FsHotWatch.TestPrune. A schema rebuild of test-impact.db now keeps the tables TestPrune.Core did
  not create, such as Falco's route tables (AUTOMATION-1362 step 8). Both declare FSharp.Core >= 10.1.402.
- feat: `"optionsRecords": true` in `.fshw.json`, or `FSHW_OPTIONS_RECORDS=1` (`0` turns it off
  whatever the config says), files each evaluation of the projects' options and replays it on
  a daemon restart whose every input is byte-identical, instead of evaluating with MSBuild
  (ADR-059 §18, AUTOMATION-1372). OFF by default, and independent of `checkRecords`.

- feat: `"checkRecords": true` in `.fshw.json`, or `FSHW_CHECK_RECORDS=1` (`0` turns it off
  whatever the config says), files every completed check as a `check` record and answers
  later checks from the records, across daemon restarts (ADR-059 §17, AUTOMATION-1361). OFF
  by default.

- feat: the shadow verdict accepts the test runner's K_P records (ADR-059 step 7b,
  AUTOMATION-1362). A settled `test-scope` reply names each project's full-run outcome key
  over the tree as it is now (`outcomeKeys`); `TestRunReport.OutcomeKeys` reads it, dropping
  any value that is not a key. A record under that key in the box-wide outcome store now
  satisfies the project's test requirement, and a fail there is red.
  `ShadowVerdict.observeWith` and `observeReadWith` take the K_P store; new: `kpStoreFor`.

- feat: `fshw verdict` reads are shadowed too (ADR-059 §7, AUTOMATION-1362). Each read
  looks the CURRENT tree up in the shadow outcome store and appends a line labelled
  `verdict` to `.fshw/shadow/lookup-verdict.jsonl`, beside what the read reported
  (`applies:<outcome>`, `stale`, `in-flight`). A read files no record and evicts nothing;
  stdout, the exit code and `verdict.json` are untouched. New: `Verdict.reportWithTree`,
  `ShadowVerdict.ofRead`, `observeRead`, `observeReadWith`.

## 0.14.0-alpha.130 - 2026-10-29

- feat: shadow mode for the lookup verdict (ADR-059, AUTOMATION-1362). Every `check` and
  `confirm` publication also files its results as outcome records under
  `.fshw/shadow/outcomes`, looks the tree up from the configured requirements, and appends one
  comparison line to `.fshw/shadow/lookup-verdict.jsonl` (`direction`: agree, stricter, looser
  or red-vs-missing). It never changes the exit code or `verdict.json`; `FSHW_OUTCOME_SHADOW=0`
  turns it off. New: `ShadowVerdict`.

- **fix: a non-interactive `check`/`confirm` reports what its settle waits on
  (AUTOMATION-1370).** The settle (`WaitForComplete`) printed nothing off a terminal, so a
  land gate that spent its 150-minute timeout on starved test runs logged only the scan
  wait's `Scanning...` label, which on a warm daemon returns at once. The settle now prints
  `Waiting for the daemon to settle (build, checks, tests)...` when it begins, then every
  30 s a line naming each running plugin, its elapsed time and its subtasks
  (`settling 1h 15m: still running: test-prune (1h 15m) [primary 1h 15m]`), or says that
  no plugin is running and the daemon still owns work or owes evidence. New:
  `SettleHeartbeat`, `IpcOutput.pollUntilSettledWith` (clock, pause and sink injected).

## 0.14.0-alpha.129 - 2026-10-28

- build: TestPrune.Core 13.5.1 (was 13.5.0), in lockstep with FsHotWatch.TestPrune, which also
  moves to TestPrune.Trace 0.7.6. Both declare FSharp.Core >= 10.1.402 (AUTOMATION-1358).
- feat: `FSHW_LIVE_RESULTS` in a daemon's environment bounds how many check results its
  plugins hold at once (ADR-054, AUTOMATION-683). The default is twice the processor
  count; a value that is not a positive integer is ignored with a warning. `fshw status
  --repository -a` reports each session's `liveResults`.
- build: TestPrune.Core 13.5.0 (was 13.4.1). Its connections now carry an explicit, named
  SQLite busy timeout (30 s), and a write that waits it out raises `DatabaseBusyException`
  naming the database and the bound. FsHotWatch.TestPrune and FsHotWatch.Cli pin it together.
- feat: `tests.projects[].weight` declares how heavily a project's test host is charged
  for its process slot in a repository host (ADR-053, AUTOMATION-1299). A number greater
  than 0, and 1 when absent; anything else is a config error. Under contention, a project
  declared `3` is admitted about a third as often as one of weight `1`.

- feat: the repository host's process slots are held by builds as well as test hosts
  (ADR-052, AUTOMATION-682). `fshw status --repository` now prints them as "processes
  (test hosts, builds): R of N slot(s) held, Q queued".

## 0.14.0-alpha.128 - 2026-10-28

- **fix: a test host gets xUnit's long-running monitor only when its project asks.**
  0.14.0-alpha.127 gave every xUnit host it asked for CTRF `--long-running` and a
  diagnostics `--config-file`. xUnit's monitor holds one thread-pool thread for the whole
  run, which failed tests that cap the pool. New per-project key
  `tests.projects[].nameHungTests` (default `false`) turns them back on, so a host killed
  at its timeout names the test it was running. Anything but a boolean is a config error.
  Per-class lines for a killed host need no opt-in. (AUTOMATION-1353.)

- feat: a repository host admits its sessions' test hosts through one process scheduler,
  with the processor count as its bound (ADR-050, AUTOMATION-682). `fshw status
  --repository` prints "test hosts: R of N slot(s) held, Q queued" (`processes` in `-a`,
  plus each session's `processAdmission`).

## 0.14.0-alpha.127 - 2026-10-28

- feat: `fshw status --repository` prints the host's check slots ("checks: R of N
  slot(s) held, Q queued") and each session's admission ("admission G granted / A
  abandoned, R running, Q queued, waited W ms (longest L ms), held H ms"); `-a` carries
  them as `scheduler` and per-session `admission`. A host that sends none prints as
  before. (AUTOMATION-682.)

- **feat: `fshw insights` names each project's child processes by command**, with how many
  were seen and their CPU time (a lower bound: the process table is read every 30 s), and
  each verdict `timedOut` entry carries them as `children`. (AUTOMATION-1300, slice 5.)

- **feat: a timeout red names the test it was running.** Each verdict `timedOut` entry
  carries `runningAtKill` (`{class, test, runningMs}`), from xUnit's long-running reports,
  and `fshw verdict` and `fshw insights` say "running at the kill: <class> (<test>, <s>)".
  (AUTOMATION-1300.)

- feat: `fshw explain` also prices the selection it names, from the newest recorded
  runs (`Priced from the newest recorded runs: ~Ns …`; `price` in `--json`), naming the
  classes and projects no run recorded.

- feat: `fshw status` prints the session's snapshot ("snapshot: epoch N (manifest …), M
  stale publication(s) refused"), and `fshw status --repository` adds it to each session's
  line (ADR-046). A repository host gives each session incarnation its own
  `CanonicalProjects` lease, released when it ends. New `IpcParsing.snapshotOf`,
  `IpcOutput.snapshotLine`.

- **feat: a timeout red's verdict points at its insights.** The verdict file's new
  `timedOut` lists every project its runs record as timed out, with the long pole and its
  share of the wall, the headroom (negative when over), whether the run was contended,
  and `see`: the `fshw insights --run <id>` command for the whole run. `fshw verdict`
  prints one line for each. The entry is the record `fshw insights --json` prints for the
  same run directory. `fshw insights` gains `--json` and `--run <id>`. New:
  `Verdict.TimedOut`, `Verdict.withTimedOut`, `Verdict.timedOutInsights`.
  (AUTOMATION-1300, slice 4.)

- **feat: `fshw insights` — where the newest test run spent its wall clock.** Read from
  `.fshw/test-runs/` alone (no daemon, no run): per project its outcome and wall against
  its `timeoutSec`, the slowest classes, the long pole (a class spanning half the wall or
  more), the serial tail (the end where one class runs at a time), the classes that
  regressed (1.5x and a second over the median of the last `--last-greens` greens), and
  the classes whose span grows most when the box is contended. `--runs-dir` reads another
  checkout's runs; `--top` bounds each list. Over ten retained runs of a real suite it
  names the long pole, one class spanning 113 s of a 115 s wall, with no hand analysis.
  (AUTOMATION-1300, slice 3.)

- **feat: `fshw explain <file> [--json]`** answers why editing a file selects the tests
  it selects: the classes a symbol-free edit to it runs, by project, the declared
  `alwaysClasses`, and the file's symbols ranked by the tests each alone selects. It reads
  the impact index directly, like `dead-code`, and computes with the same
  `SymbolFreeEdit` derivation `check` narrows with. Measured on this repository: explaining
  `src/FsHotWatch.TestPrune/CheckSkip.fs` named 62 classes, the same 62 a `check` after a
  comment edit to that file ran. New: `Explain`.

- **feat: the verdict file's `scope` records `seedFanout`**, the seeds of a wide
  selection that each alone select the most tests (at most five, widest first), or why
  they were not ranked: `narrow`, `over-budget` (with the seed count) or `no-selection`.
  Read from the `test-scope` reply's new `seedFanout`; a kind this build does not know
  makes the scope unreadable. New: `IpcParsing.tryReadSeedFanout`.

- **feat: the verdict file's `scope` records `testsByCause`**, how many of the graded
  run's tests each selection cause selected. `selectedBy` attributed
  projects; this counts their tests, each project once under its widest cause, so the
  counts sum to the tests the run executed. A suite reused from another run's evidence
  counts 0. Derived on write from `selectedBy` and the graded run's reports, so it is
  `null` wherever either is missing. New: `Verdict.SelectionTests.byCause`.

## 0.14.0-alpha.126 - 2026-10-27

- feat: `fshw status` prints the daemon's publication counts ("publications: N accepted,
  M refused as stale"), and `fshw status --repository` adds them to each session's line
  (ADR-044). A daemon or host that sends none prints as before. New
  `IpcParsing.publicationsOf`, `IpcOutput.publicationsLine`.

- **fix: `fshw test-rerun` no longer exits 0 when no test-prune plugin is registered.**
  With no `tests` in `.fshw.json` the daemon answers `run-tests` with the
  unknown-command sentinel; `renderIpcResult` took it for plain-text output, printed
  `fshw-unknown-command:run-tests` and exited 0 — a green for a run that never happened.
  `renderIpcResult` now answers ANY unknown-command reply with a message naming the
  command and the missing plugin/config, and exit 3 (no verdict). The in-process
  (no-daemon) `test-rerun` path answers the same case the same way (it exited 1).
  New: `IpcOutput.unknownCommandMessage`, `IpcOutput.NoVerdictExitCode`.

- **feat: a repository host that does not start, or stops answering during attach,
  no longer stops the command.** It exited 2 before; now the command runs on the
  worktree's own daemon, prints why, and appends a `fellBack` event (reason, the host's
  pid when its pid file names one) to `host-events.jsonl`. A host of a different fshw
  build, a reply that cannot be read, and a session the host cannot start still stop the
  command (exit 2), as does a host that stopped answering while it still holds this
  worktree's session, whose lock the own daemon would need; that message names the pid.
  New: `RepositoryHostMode.Attach.Unavailable`, `RepositoryHostMode.Unavailable`,
  `RepositoryHostMode.recordFallback`.

- fix: `fshw scan` with no daemon up starts this worktree's own daemon first, as every
  other command that needs one does. It sent its call to a pipe nothing listened on, so
  a worktree the repository host left to its own daemon (the fallback above) printed
  "using this worktree's own daemon" and then "Could not connect to daemon: The
  operation has timed out." A running daemon is still only restarted when its binary is
  stale.

- feat: `FSHW_CHECK_CACHE` in a daemon's environment overrides `.fshw.json`'s
  `cache.scope` for that daemon: `on`/`true`/`1` runs the configured cache in this
  checkout whatever its scope (the default in-memory cache when none is configured),
  `off`/`false`/`0` runs none. Unset or blank defers to the file; any other value is
  ignored with a warning. `--no-cache` wins. Read once at start, so it never triggers the
  config-changed restart. The startup `check-result cache:` line names the variable. New:
  `DaemonConfig.CheckCacheEnvVar`, `CheckCacheOverride`, `parseCheckCacheOverride`,
  `checkCacheOverrideWarning`, `createCacheComponentsWith`.

- feat: `status --repository` says which projects each worktree checks at its own paths,
  and why, in its JSON (`ownPaths`: `{root: [{project, reason, ...}]}`, reason
  `reads-its-location`, `references-own-paths` or `not-canonical`) and in its human
  lines.

- feat: `tests.projects[].checkSkipClasses` (with `excludeFilterTemplate` and optional
  `checkSkipOn`) names test classes a `check` leaves out of a project it runs whole only
  because of the daemon session's first run or runtime-coverage debt (by default; add
  `dependency-fanout` to `checkSkipOn` to skip on a fanout too). The project runs through the
  exclude template, e.g. xUnit v3's `--filter-not-class {classes}`. A class the change
  selects still runs, and `confirm` runs every class. The run is filtered, so its scope is
  never `full`. `check` prints a `SKIPPED  checkSkipClasses:` line, and the verdict scope's
  `selectedBy` entry carries `skippedClasses`. A declaration that cannot be honoured (no
  template, a template without `{classes}`, an unknown widening) is a config error.
- Breaking: `TestProjectConfig` has a new field, `CheckSkip`.

## 0.14.0-alpha.125 - 2026-10-25

- **fix: the tool bundles exactly FSharp.Compiler.Service 43.12.402 and FSharp.Core
  10.1.402.** Both used to float, so a release could pick up a newer FCS than the
  analyzers it hosts were compiled against (FSharp.Analyzers.SDK pins FCS 43.12.402
  exactly) and fail to load them.
- build(deps): TestPrune.Core 13.4.0 -> 13.4.1, TestPrune.Trace 0.7.3 -> 0.7.4. An edit to a
  property's getter, setter or initializer body now changes its hash and selects its
  tests. Index schema 21 -> 22: an existing test-impact database is recreated on first
  open, so the first scan after upgrading re-indexes the whole repository.
- feat: `fshw status --repository` reports on the host itself: when it started, its
  footprint (working set, managed heap, GC-committed bytes), its lifecycle counts
  (attached, rejoined, reloaded, refused by kind, ended and faulted, undelivered), when
  each session attached, and whether the previous host exited without recording a stop.
  Every event also goes to `host-events.jsonl` in the repository's control directory.
  New: `RepositoryHostMode.hostHealthLines`.

## 0.14.0-alpha.124 - 2026-10-25

- feat: a `tests.projects[].coverage.argsTemplate` may use `{repoRoot}`, which the daemon
  replaces with the absolute repository root (no trailing separator) before the run;
  `{output}` is unchanged. Microsoft.Testing.Platform 2.5 coverage hosts cannot resolve a
  relative `--coverage-settings` path ("Provided settings file doesn't exist or is
  invalid", exit 5, no report), so name it `"{repoRoot}/.coverage-settings.xml"`.
  Templates without the placeholder are passed through as before. New:
  `DaemonConfig.RepoRootPlaceholder`, `DaemonConfig.coverageArgsTemplateFor`.

- **feat: `fshw findings`, the warm daemon's analyzer findings as an answer about the tree
  on disk.** `fshw findings [--json] [--wait] [--timeout-sec N]` never starts a daemon
  (exit 5) and never triggers a scan, build or analyzer run. It waits only until the
  daemon owns no work (`--wait`). It then judges the analyzers plugin's stamped reply
  against the disk. Any file whose source, analyzer set or analyzer config moved since its
  analysis makes the answer STALE (exit 4), and `--wait` retries it until the timeout. An
  expected file with no complete analysis makes it incomplete (exit 2). A tree that moves
  while the answer is read is stale too. Only a current answer carries findings, each
  with its analyzer code: exit 0 clean, 1 failing findings, 6 refused. `--json` prints
  the versioned `fshw-findings-v1` document: tree hash, model generation, analyzer-set
  identity, `failOnSeverity`, expected and analyzed file sets, findings. This closes the
  stale green where `status analyzers` said `ok` for 296 s after an edit that added a
  finding. See ADR-041.

- fix: `fshw check`'s scan progress says `check-result cache off` when the daemon runs
  no check-result cache (e.g. a secondary workspace under `cache.scope:
  "default-workspace"`), instead of `cache 0 hit / 0 miss`.

## 0.14.0-alpha.123 - 2026-10-24

- feat: `FSHW_IDLE_EXIT_MIN` in a daemon's environment overrides `.fshw.json`'s
  `idleExitMin` for that daemon (same values; unset or blank defers to the file, an
  unreadable value is ignored with a warning). Read once at start, so it never triggers
  the config-changed restart. For a hosted session it is the host's environment.

- **feat!: agent mode is machine-only.** In agent mode, `check`, `confirm`, `verdict`,
  `status`, `scan`, `format`, `rerun`, `test-rerun`, `stop`, `invalidate`, `config` and
  `coverage` print one compact JSON line on stdout and nothing on stderr. The line is the
  agent envelope, `fshw-agent-v1` (`AgentEnvelope`): command, exit, outcome, scope and
  reasons. The human output goes to `.fshw/agent-output.log`, which the envelope names.
  `verdict --agent` used to print the full verdict JSON, symbol lists included, and then
  the human block on stderr as well. A filtered green carries a `caveat`. A failing exit
  that no verdict of this run explains takes its reasons from the transcript's tail.
  Breaking: agent-mode output changed shape, and the scripts that parsed the old
  `name: state` lines or `next:` hint must read the envelope (`status` keeps those lines
  in `lines`). `ScanHeartbeat.emitLine` is now a function, so it writes to the stderr of
  the moment it prints.

- **feat!: agent mode can be set in `.fshw.json`.** `"agent": true` renders every command
  for an agent, as `--agent` does, with no flag and no env var, so it reaches callers
  that never exported `FS_HOT_WATCH_AGENT`. A new `--no-agent` flag (env
  `FS_HOT_WATCH_NO_AGENT`) opts back out. Precedence: flag > env var > config > off; an
  explicit `--compact` also beats the config. A value other than `true` / `false` /
  `null` is a config error. Breaking: `GlobalOptions.AgentMode` is now `bool option`
  (`None` = no explicit choice), and `DaemonConfiguration` has a new field, `AgentMode`.

- **fix!: `confirm` asks `check-reach` for the run its verdict grades**, so the projected
  check-vs-confirm sample and conditional failure recall are measured against that run's
  retained impact selection instead of being refused because a later run completed.
  Breaking: `ScopeCommands.readCheckReach` and `pollAndRender`'s `getCheckReach` take the
  graded run id (`Guid option`).

- **feat!: `tests.projects[].starvation` and the verdict's `starvedRerun`.** The config key
  declares that a timeout under measured CPU starvation is re-run alone once (see
  FsHotWatch.TestPrune); a typo is a config error. A suite re-run that way carries
  `starvedRerun` (`passedAlone`, `summary`, `firstAttempt`, `load`) in the verdict file, and a
  green that still applies names the suites that passed only alone. Breaking: `SuiteVerdict`
  and `TestProjectConfig` have new fields, `StarvedRerun` and `Starvation`.

## 0.14.0-alpha.122 - 2026-10-19

- **feat!: the verdict file's `scope` records `selectedBy`**, which cause selected each
  test project (`[{"project": "ProjA", "causes": ["dependency-fanout", "changed-symbols"]}]`,
  widest first), read from the daemon's `test-scope` reply. `null` where the daemon did
  not say; a cause this build does not know makes the scope unreadable, as an unknown
  `notSelected` reason does. Breaking: `TestRunReport` has a new field, `SelectedBy`.

## 0.14.0-alpha.121 - 2026-10-18

- fix(cli): a failed detached daemon launch names its signal and quotes the helper's stderr
- fix: an unreadable directory a dir/ exclude names is not a tree-hash hole
- fix(lint): honour fsharplint.json ignoreFiles and follow config edits

## 0.14.0-alpha.120 - 2026-10-18

- fix: test evidence is reused across checkouts of one commit when an `exclude`d file under
  a project directory differs between them. The daemon now passes `.fshw.json`'s
  `exclude` to the evidence key, so the key leaves out what the verdict tree hash leaves
  out. A checkout's first check after another checkout earned green for the same tree ran
  the whole suite again.

- fix: `fshw check` fails its format stage, naming the file, when the pinned Fantomas
  cannot parse a file the scan hands it, and `fshw format` names such a file instead of
  counting it as formatted. A whole-tree scan used to report `format: rewrote 0 of N`.

- **style!: the config-error exception is `ConfigErrorException` (was `ConfigError`)**, the .NET suffix FSharpLint's `exceptionNames` enforces. Code that catches it by name must use the new name.

## 0.14.0-alpha.119 - 2026-10-18

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.118 - 2026-10-18

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.117 - 2026-10-18

- fix: `check` asks for the run its daemon owes (`set-scope owed`) on behalf of its own
  invocation (`RunCommandFor`), so the run is held for as long as the check waits for it.
  It was held only by the request's connection, which closes with the reply, and the run
  could be cancelled as client-less before it had run, ending the check with exit 3 and no
  verdict. `IpcOps` gains `RunCommandFor`.

## 0.14.0-alpha.116 - 2026-10-18

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.115 - 2026-10-18

- feat: `tests.projects[].alwaysClasses` lists test classes every impact-filtered `check`
  runs, whatever changed. It is meant for tests that read the source tree as data, such as a
  guard that scans every source file, which impact selection can never reach. A project already
  running in full is unaffected, and an edit no test covers runs these classes instead of zero.
  A value that is not an array of non-blank class names is a config error naming the field.
- Breaking: `TestProjectConfig` has a new field, `AlwaysClasses`.

## 0.14.0-alpha.114 - 2026-10-18

- feat: `tests.maxParallelProjects` caps how many test groups run at once (absent: all of them, as
  before). Queued groups start longest expected wall first, from the retained CTRF reports of runs that ran tests. With one
  group per project it caps concurrent test hosts without hand-balanced groups. A value that is not a
  whole number of at least 1 is a config error naming the field.

## 0.14.0-alpha.113 - 2026-10-17

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.112 - 2026-10-17

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.111 - 2026-10-17

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.110 - 2026-10-17

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.109 - 2026-10-17

- fix: in-process hosts (`check --run-once`, `confirm --run-once`, and a `test-rerun` that
  builds its own host) write the same `daemon.log` a daemon would, at the configured `logDir`,
  as well as stderr. A launched daemon is told which file its stderr is redirected into, so its
  wait failures name it. `DaemonConfig.DaemonLog.file` is the one resolution of that path.
- fix: the IPC hints, startup and readiness failures, launch failure, verdict-deadline abort,
  `confirm --fresh` no-new-run and project-model-unavailable verdict prose name the repo's
  configured daemon log instead of a hard-coded `logs/daemon.log`. `DaemonLog.forRepo` now
  resolves through `DaemonLog.file` (an absolute path); the prose builders take the log as a
  parameter. A source test fails on any spelled-out daemon log path outside `DaemonConfig`.

## 0.14.0-alpha.108 - 2026-10-17

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.107 - 2026-10-17

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.106 - 2026-10-17

- feat: `tests.runOn: "request"` makes a daemon launch no test run until a command asks
  for one. Its builds still record what they leave owed; the run is held until `check`
  (which now sends `set-scope {"scope":"owed"}` before its scan), `confirm` or
  `test-rerun` asks, and the daemon holds again once that run has executed. Without it,
  a daemon with no full-suite baseline (or no whole-project run under its project model)
  widened the first run an edit provoked to every configured project, unasked. The
  default, `"change"`, is unchanged; `--run-once` sessions always launch. An older
  daemon answers `check`'s request with an unknown-scope error and is otherwise
  unaffected. `FSHW_TESTS_RUN_ON` (`"change"` or `"request"`), read when the daemon
  starts, overrides `tests.runOn` for that daemon alone, so the process that starts a
  pooled checkout's daemons can make them hold without changing the shared config. An
  unknown value, in either place, refuses the config load.

## 0.14.0-alpha.105 - 2026-10-16

- fix: `test-rerun` accepts `-p`/`--project`, `--filter-class` and `--filter-trait` more than
  once, and `dead-code` accepts `--entry` more than once. Their help said "repeatable", but
  the parser rejected a second one with "Flag '-p' provided more than once". A test now
  fails when a flag whose help says "repeatable" is not parsed as one.

- **feat!: `.fshw/verdict.json` names where a reused suite's green was earned.
  `Verdict.SuiteVerdict` has a new field, `ReusedFrom`**, so code that constructs it
  must supply it. A suite the run filed from the test-evidence store instead of running
  carries `reusedFrom: { worktree, runId, earnedAt, key }`; a suite the run executed
  carries no such field, so a verdict that reused nothing is unchanged. `fshw verdict`
  says how many suites were reused and from which runs.
- feat: `tests.projects[].evidence` (`reads`, `extra`, `envFiles`) declares how far a
  test project's runtime reads reach for the test-evidence key. A block that cannot be
  honoured as written refuses the config load.

## 0.14.0-alpha.104 - 2026-10-16

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.103 - 2026-10-16

- feat: `check` and `confirm` print the daemon's scan progress every 15 s while they wait
  for their scan, e.g. `scanning: 120/800 files (15%), 6m 12s elapsed, cache 0 hit /
  120 miss`. Before, a cold scan showed only `Scanning...` for minutes. A failed progress
  read is skipped and never affects the wait. New: `ScanHeartbeat.waitReporting`.

- **fix!: `check` and `confirm` scan on behalf of their own run claim, so the test runs
  their scan sets off stop when they do. `IpcOps.Scan` takes the invocation
  (`string -> string option -> Async<string>`), and `FsHotWatch.Cli.RunClaim` is now
  `FsHotWatch.RunClaim` in core.** `fshw scan` still scans for the daemon, which
  finishes its runs whoever is left.
- fix: deleting `.fshw.json` no longer stops the daemon as a config change. Two config
  looks that overlapped on a busy box could keep their stamps out of order, so a look
  that read the file before the deletion read as a change after one that saw it gone.
- fix: a command that finds a daemon starting (it holds the singleton lock and has written
  its pidfile, but does not listen yet) waits for it, within the startup timeout, instead
  of killing it as stale and launching a second. Only a daemon whose pipe never comes up
  is replaced.

## 0.14.0-alpha.102 - 2026-10-16

- fix: `confirm` and `test-rerun` no longer stop the daemon they started when another run
  is in flight on the repository. A `check` that reused that daemon while they ran holds a
  run claim under `.fshw/in-flight/`; while one is held, the daemon is left running and
  the command says which run is using it.

## 0.14.0-alpha.101 - 2026-10-15

- feat: the repository host reads every in-repository dll from the repository's import
  store, so worktrees holding the same bytes share one import of it. `FSHW_IMPORT_STORE=0`
  in the host's environment reads each where it is, the control for measuring the
  store. Each session's log says `importStore=on` or `off`.

## 0.14.0-alpha.100 - 2026-10-15

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.99 - 2026-10-14

- feat: `tests.selection.testScopedSources` (`["sql", "sql-hydra"]`) sets the walk policy
  the test-prune plugin opens its index with. Absent, the default is unchanged: the walk
  follows every edge. Names other than `sql` and `sql-hydra`, a non-array value, a
  non-string entry and unknown keys under `selection` fail configuration.
  `DaemonConfiguration.Tests` gains `Selection: TestPrune.Domain.WalkPolicy`.
- build(deps): TestPrune.Core 13.3.3 -> 13.4.0, TestPrune.Sql 0.3.0 -> 0.3.1,
  TestPrune.SqlHydra 0.2.0 -> 0.2.2, TestPrune.Falco 4.0.0 -> 4.0.2. Index schema
  unchanged (21).

## 0.14.0-alpha.98 - 2026-10-14

- fix: a repository host that hangs up mid-frame no longer crashes the CLI with an
  unhandled "Broken pipe" (exit 134). During attach it is retried once and then refused
  with "the repository host stopped answering during attach (… hung up …); see
  <host.log>" (exit 2); `status --repository` and `stop --repository` print what
  happened and exit 2.

## 0.14.0-alpha.97 - 2026-10-13

- fix: `fshw invalidate` with no daemon running clears the persisted task-result stores
  (workspace-local and shared) itself, under the daemon's singleton lock, and starts no
  daemon. Before, it cold-started a daemon only to clear them, and failed with exit 1 when
  the daemon refused to start, e.g. right after a clean deleted the analyzer outputs
  `analyzers.paths` names. `CacheResidency.openPersistedStores` is the one place both
  store directories are named.
- fix: a root-level plugin command (`fshw <plugin-cmd>`, e.g. `fshw coverage-ratchet`) in a
  worktree the repository host serves is sent to that worktree's session over the
  repository endpoint, carrying its SessionId and an InvocationId. Before, it exited 2
  with "plugin commands do not reach a repository host session yet". Without a live
  host session it goes to the worktree's own daemon, as before; it never attaches or
  starts one.
- fix: a `test-scope` reply of `kind: "settling"` (a run finished but its result is not
  folded yet) reads as an in-flight run, `ScopeUnknown`, like `running`. Before, the CLI
  would have refused it as an unreadable reply.

## 0.14.0-alpha.96 - 2026-10-13

- feat: `fshw status` prints the daemon's `scanning: N/M files (P%)` line while a scan is
  running, read from the daemon's `ScanStatus`. An idle or finished scan adds nothing.
  `IpcOutput.scanProgressLine` picks that line out of a `ScanStatus` answer.
- fix: `fshw host` bounds the FCS checks of all its sessions together at the host's
  processor count, and serves sessions waiting for a check slot in turn. Before, every
  session had its own bound of that size, and one session's long queue (a cold scan or a
  full confirm) kept another session's check waiting behind all of it.

## 0.14.0-alpha.95 - 2026-10-08

- fix: `fshw host` ended by SIGTERM, SIGHUP or SIGINT kills the process trees EVERY
  session spawned (test hosts and their children), through each session's process
  registry and concurrently, logs one `shutdown: signal=<NAME> reaped=<pids>` line naming
  them all, removes its pidfile and releases its lock, and exits with 128 + the signal.
  Before, it handled only Ctrl-C, and SIGTERM or SIGHUP orphaned every session's test
  hosts. `onDaemonSignal` and `installDaemonSignalHandlers` take a
  `unit -> ProcessRegistry.Registry list` in place of one registry.
- build(deps): bump TestPrune.Core from 13.3.2 to 13.3.3 (index schema 21). `fshw dead-code`
  expects schema 21 and refuses a schema-20 index until the daemon has re-scanned it.

## 0.14.0-alpha.94 - 2026-10-08

- feat: a narrowed `test-rerun` (`--filter-class`, `--filter-trait`, `--project`) in a
  workspace with no daemon and no valid full-suite baseline runs instead of refusing with
  exit 2. It starts no daemon: it builds and runs only what was asked in a one-shot
  in-process host whose test-prune launches no owed run, so nothing widens to the full
  suite. The run is partial: it cannot earn or satisfy the full-suite baseline, it writes no
  verdict, and its output says so. `--allow-full-suite` still starts the daemon.
- **feat!: `RerunBaseline.Decision.Refuse` is replaced by `RunRequestedOnly`.** New:
  `DaemonConfig.registerPluginsIn` registers the plugins with the test-prune session
  starting in a given `TestMode`.
- fix: `test-rerun` stops a daemon it started before it returns, as `confirm` does. Left
  running, that daemon kept watching the tree and rebuilt and re-ran tests on every later
  edit. This covers the routes that still start one: a valid full-suite baseline, an
  unfiltered rerun, and `--allow-full-suite`, which first waits for the daemon's full-suite
  warm-up so the run it paid for is not discarded. A daemon that was already running is left
  running. `releasesDaemon` now releases for `TestRerun` as well as `Confirm`.
- fix: a daemon ended by SIGTERM, SIGHUP or SIGINT kills the process trees it spawned
  (test hosts and their children) through its process registry, logs
  `shutdown: signal=<NAME> reaped=<pids>`, and exits with 128 + the signal. Before, a
  test host outside the daemon's process group outlived it.

## 0.14.0-alpha.93 - 2026-10-06

- fix: the timeouts of the processes the daemon spawns (test hosts, the build, Fantomas,
  file commands, hooks) count the host's awake time, not the wall clock, so a host that
  sleeps through a check no longer has those processes killed on wake. The daemon log
  says `host was suspended ~Ns` after a suspension of 5 s or more.

- fix: a run signalled while its `beforeRun` hook runs is recorded as signalled.
  `.fshw/verdict.json` records the run's exit code (128 + N) in place of 2, the hook's
  `outcome` is `signalled` in place of `fail`, and the CLI no longer prints "beforeRun hook
  failed".
- **BREAKING:** `Verdict.tryPublishTerminal` takes the exit code to record as its last
  argument; pass `Verdict.incompleteExitCode` for the previous behaviour. New:
  `Verdict.writeTerminal`, which writes a pre-daemon record with a given exit code.

## 0.14.0-alpha.92 - 2026-10-06

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.91 - 2026-10-06

- fix: the verdict summary no longer prints a report path whose run directory is gone.
  A run with reports whose directory is absent is printed as `UNREAD — run directory
  ABSENT (pruned, or never written)`, naming the directory and its projects, in place of
  its report paths, as the empty-suites summary already did.

## 0.14.0-alpha.90 - 2026-10-06

- fix: a `check`/`confirm` run signalled just after its `beforeRun` hook started no longer
  leaves the hook running. The hook was not yet admitted to the run's process scope, so
  the signal's reap missed it and the run exited before the hook was killed.

## 0.14.0-alpha.89 - 2026-10-06

- refactor: `Verdict.path` returns `FsHwPaths.verdictFile`.

- fix: SIGHUP ends a `check`/`confirm` run like SIGINT and SIGTERM: the hook in flight is
  reaped, the verdict says the run was signalled, and the exit code is 129. A closed
  terminal used to leave the hook running and no verdict behind.

- fix: a `check`/`confirm` run signalled (SIGINT, SIGTERM, SIGHUP) while its `beforeRun`
  hook runs exits 128 + N and keeps the signalled verdict. Reaping the hook made the run
  see it fail, and on Linux the run could exit 2 and write a hook-failure verdict before
  the handler exited. The handler now records its code before it reaps, and the run exits
  with that code once the handler's teardown is done.

## 0.14.0-alpha.88 - 2026-10-05

- fix!: a daemon in a checkout that `cache.scope: "default-workspace"` leaves out logs one
  `check-result cache:` line, the scope's, instead of following it with the generic "OFF … enables
  it" line. **BREAKING** (F# API): `DaemonConfig.createCacheComponents` returns a
  `CheckCacheSetup` and logs nothing; `resolveCacheScope` returns the scope and checkout the line
  names, not the whole line. `DaemonConfig.startupCacheLines` returns the check-cache lines a daemon
  logs at startup for a config.

## 0.14.0-alpha.87 - 2026-10-05

- fix!: `check` and `confirm` grade the run `test-scope` names by the evidence that same reply
  sends for it, instead of by the diagnostics reply's receipt ledger. The two replies are
  read one after the other, and a completion that landed between them paired the graded run
  with another run's evidence. A daemon that does not send the field is graded by the ledger
  as before. **BREAKING** (F# API): `TestRunReport` has a required `GradedEvidence` field
  (`GradedEvidenceReading`).

- feat: logging. Every verdict read logs one `[receipt]` line: the run `test-scope` graded,
  the evidence that reply held for it, and the receipt ledger the diagnostics reply held.

- feat!: `.fshw/verdict.json` lists the changed files whose changes selected no tests, as
  `scope.notSelected` (`TestRunReport.NotSelected`, `Verdict.NotSelected`). `null` where the
  reading does not say; an entry this build cannot read makes the scope unreadable.
  **BREAKING** (F# API): `TestRunReport` has a required `NotSelected` field.

- feat!: `.fshw/verdict.json` records why a `full` scope covered every project, as
  `scope.cause`, and the `full suite` line in `check`/`confirm` output says why. `null` where
  the reading does not say; a cause this build does not know reads back as an unreadable
  scope. **BREAKING** (F# API): `TestScope.FullSuite` carries `cause: FullSuiteCause option`,
  and `TestScope.tryOfCounts` takes the scope's `cause` field.

## 0.14.0-alpha.86 - 2026-10-05

- fix: finding the repository root reads a `.git` file through `RepositoryIdentity`, the same
  reader that then resolves the root's identity. The CLI had its own reader, which resolved a
  `gitdir:` pointer lexically and so disagreed with the identity on a pointer ending in a
  space or running `..` through a symlinked directory.
- build(deps): bump TestPrune.Core from 13.3.1 to 13.3.2

## 0.14.0-alpha.85 - 2026-10-01

- fix: a receipt refusal says it is the graded run's own ("as of that run") and what re-grades
  it: fix and rerun what failed with `fshw check`, or `fshw confirm` for the whole suite.

## 0.14.0-alpha.84 - 2026-10-01

- fix: "not in the key" no longer lists top-level directories the repository's `.gitignore`
  names (`TestResults/`, `coverage/`, `logs/`, `paket-files/`, …): they hold tool output, not
  source anyone edits. Read through the same gitignore matcher fshw uses elsewhere
  (`PathFilter.loadIgnoreFile`). A gitignored directory holding declared inputs is still
  named, with its declared-file count.

- fix: an attach that finds the repository host gone between its liveness probe and its reply
  (the host's idle grace ran out in between) relaunches the host if it is not answering and
  asks once more, instead of failing with "the repository host sent no reply". A second
  failure is refused, naming the host log, rather than raised.

## 0.14.0-alpha.83 - 2026-10-01

- feat: a reused verdict says what its freshness key covered. `confirm`'s "still applies" and
  `fshw verdict`'s green name the files in the key (everything under the source roots, the
  toolchain files, the declared inputs, and any declared path that matches nothing) and the
  top-level directories outside it, e.g. "not in the key: docs/, infra/ — a change there does
  not make this verdict stale". The description is read off the same walk that computes the
  tree hash; what is hashed is unchanged, so the hash algorithm stays v3. `fshw verdict`'s JSON
  envelope gains an additive `key` object (`fileCount`, `roots`, `toolKnownCount`,
  `declaredCount`, `absent`, `declaredOnly`, `outside`).

- fix: a daemon `confirm` had to start is stopped before `confirm` returns, and `confirm` waits
  until its pipe is gone. Left running, it kept watching the tree and rebuilt the workspace,
  rewriting `bin/`, when files changed after the verdict. A daemon that was already running
  is left alone, and `check` never stops one. In repository-host mode, the session `confirm`
  attached is detached; the host stays up.

- feat: `confirm --keep-daemon` leaves running a daemon `confirm` started.

## 0.14.0-alpha.82 - 2026-09-30

- feat: `coverage.reports` in `.fshw.json` names the exact report files the coverage check
  reads, instead of searching `searchDir` for `coverage.cobertura.xml`. A value that is not a
  non-empty array of paths, or `reports` given together with `searchDir`, is a `ConfigError`.
  Existing configs without `reports` behave as before.

- deps: CommandTree 0.13.0. It adds four `SpecError` cases; the CLI matches on none of them
  and compiles unchanged.

- deps: build tooling fssemantictagger 0.14.0-alpha.21, fsprojlint 0.10.0-alpha.20,
  syncdocs 0.13.0-alpha.8 and RefStamp 0.1.0-alpha.4.

## 0.14.0-alpha.81 - 2026-09-30

- deps: TestPrune.Trace 0.6.0. Traces recorded by an earlier version are not read back
  (the environment fingerprint now includes the test assembly's weave mode), so the next
  traced run records them again.

- feat: `confirm` warns when `tests.traces` asks for traces and the run its verdict
  graded recorded none: "tests.traces is configured, but run <id>, the run this verdict
  graded, traced no project — <project>: <reason>; …", or "stored no trace and no reason
  for any project" when nothing at all was stored. The exit code is unchanged: tracing
  never decides a verdict.

- feat: `tests.projects[].traces` accepts an object, `{ "weaveTests": "sites" | "full" }`,
  which opts the project into `tests.traces` recording and weaves its test assembly in that
  mode instead of `tests.traces.weaveTests`. `true` and `false` mean what they did.

- **fix!: a per-project `traces` value that is not `true`, `false` or that object is now a
  `ConfigError`.** Every other value (a string, a number, `null`, an object with a misspelt
  or unknown key) used to be read as "traced, with the global weave", so a typo silently
  recorded with a weave the config never asked for.

- **fix!: an unknown `tests.traces.weaveTests` is now a `ConfigError`,** like an unknown
  `record`. It used to be read as `"sites"`, so a misspelt `"full"` recorded call sites
  only, unnoticed.

## 0.14.0-alpha.80 - 2026-09-30

- deps: TestPrune.Core 13.3.1 and TestPrune.Trace 0.5.0. An edit to the body of a generic
  record or union now changes the type's hash, so its dependents are no longer skipped after
  such an edit, and traces map a generic union's cases instead of reporting them as unmapped.
  The index schema moves from 19 to 20: the first open after upgrading recreates the index,
  and the first check runs the full suite.

- deps: CommandTree 0.12.0. Its breaking change (`GroupData.Default` becomes the default
  child's name as a `string option`; `DefaultCommand` is removed) touches no API the CLI
  uses; the CLI compiles against it unchanged.

- fix: the `--project`, `--wait-sec`, `--entry` and `--log-level` flags no longer carry
  `[<CmdArg>]`, which CommandTree ignores on a flag but which made each flag union read
  as a second command root, so release tooling could not recover the CLI grammar to
  diff. Parsing and `--help` output are unchanged.

## 0.14.0-alpha.79 - 2026-09-29

- deps: CommandTree 0.11.3, which indents a multi-line command description's continuation
  lines under the description column in the `--help` listing and leaves `<verb> --help`
  flush-left. `confirm`'s description no longer carries its own continuation indent, so
  `fshw confirm --help` is no longer ragged.

- change: `check` (both the daemon and `--run-once` paths) re-checks suspect answers once
  for the tree before grading, so a phantom that the re-check clears no longer ends the
  check with no verdict. A no-verdict for stale daemon state now says that re-check
  already happened and names `fshw stop` only for what survived it.

- fix: fshw restores SIGINT's default disposition when it starts. A shell starts its
  background jobs with SIGINT ignored, including the daemon the detached launch
  backgrounds, and every build and test run the daemon started inherited that, so
  no interrupt could reach them.
- change: the default per-operation timeout (`DefaultGlobalTimeoutSec`, used when
  neither a per-entry nor the top-level `timeoutSec` is set) is 1200 s, up from 600 s.
  The slowest cold build on record for the largest repository fshw watches took 999 s,
  so the old default killed builds that were still making progress; 1200 s is that
  worst case plus a fifth. The README now documents the top-level `timeoutSec` and the
  `build` entry's `timeoutSec`.

## 0.14.0-alpha.78 - 2026-09-29

- deps: TestPrune.Core 13.3.0 and TestPrune.Trace 0.4.1. The index now records F#
  `inline` members, so a test that reaches code only through an inline function is
  selected when that code changes. The index schema moves from 18 to 19: the first
  open after upgrading recreates the index, and the first check runs the full suite.

- perf: the daemon runs Server GC with DATAS (`System.GC.Server`,
  `System.GC.DynamicAdaptationMode=1`), keeping `ConserveMemory=9`. On a ~2,200-file
  solution a cold scan spent ~25% of its time in GC instead of ~65%, finished in half
  the time or less, and peaked at 10–13 GB instead of 16–20 GB together with the
  bounded checks in core (ADR-038). Override with `DOTNET_gcServer=0` or
  `DOTNET_GCDynamicAdaptationMode=0`.
- feat: `fshw status` warns when the daemon's heap valve has fired: a backstop
  compacting collection that means the daemon's allocation has regressed.

- fix: the daemon watches `.fshw.json` by looking at its write time and size every
  half second, instead of with a `FileSystemWatcher`. On macOS a `FileSystemWatcher`
  is an FSEvents stream over its whole directory, recursive in the kernel whatever its
  filter. For `.fshw.json` that directory is the repository root, so fseventsd queued
  every file event in the repository for a watcher that wanted one file. A write,
  creation or rename into place still stops the daemon with "config changed" or
  "config invalid". A deletion still does not.

- fix: `fshw host`, and a per-worktree daemon started by `fshw start`, no longer
  outlive a deleted worktree: each shuts down once the directory it was started in is
  removed. A repository host also no longer stays up indefinitely after an attach
  whose answer was lost on a loaded machine (reported by the CLI as "the repository
  host sent no reply").
- change: the CLI reads the scope label of the `test-scope` and `check-reach`
  replies from `kind`, the key the verdict file uses. It reads a reply from an older
  daemon, which sends `scope`, as an unreadable scope.

## 0.14.0-alpha.77 - 2026-09-28

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.76 - 2026-09-28

- fix: a daemon no longer stops, killing the checks and test runs in flight, when
  `.fshw.json` is reported changed but holds the configuration it loaded. macOS can
  deliver a file notification for a write made just before the daemon read the file,
  and an editor can save identical bytes. The daemon now compares the file's content
  with what it loaded and logs "holds the configuration this daemon loaded; still
  running" instead of stopping.

## 0.14.0-alpha.75 - 2026-09-28

- fix: bundles TestPrune.Trace 0.4.0. With `tests.traces` on, a woven run's coverage now
  matches an untraced run's exactly, with no branch points lost. Its weave cache is keyed
  by the weaver, recorder and pass assemblies, so the upgraded weaver re-weaves once. A
  test now inherits the file reads and probe hits of the type initializers it depends on
  (module values that read repository files), so those inputs are no longer missing from
  its trace; the file census also counts a copy that reaches the repository by absolute
  path as reading it.

- feat: `fshw confirm --fresh` launches a new full-suite run on an unchanged tree. It
  skips the `.fshw/verdict.json` fast path, forces the suite even when the warm
  daemon's settled reading is already a full-suite receipt, and refuses a green (exit 3,
  `incomplete`) unless the run it graded is one it launched. Plain `confirm` is
  unchanged. `confirm` now takes `ConfirmFlag list` (`RunOnce`, `Fresh`) instead of
  `RunFlag list`; `CheckVerdict` gains `Freshness`, `confirmNeedsNewRun`,
  `requireNewRun` and the `CheckOutcome.NoNewRun` case, and
  `IpcOutput.pollAndRenderForInvocation` takes a `Freshness` after the check mode.
  **BREAKING** for F# callers of those two.

## 0.14.0-alpha.74 - 2026-09-27

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.73 - 2026-09-27

- fix: bundles TestPrune.Trace 0.3.0. With `tests.traces` on, a traced run's coverage
  keeps the branch points of union matches, field comparisons and type tests (it lost
  them to the site probes), and a trace measurement launch that exits nonzero prints its
  output.

## 0.14.0-alpha.72 - 2026-09-27

- fix: bundles TestPrune.Core 13.2.3, whose impact selection no longer drops tests when a
  batch mixes a changed symbol behind a composition root with one that has a direct test
  in the same test project; a batch now selects everything each of its symbols selects
  alone.
- fix: `confirm` on a long-lived daemon no longer livelocks when the project model is
  re-evaluated during its run for a project no test project compiles from
  (FsHotWatch.TestPrune).
- fix: `confirm` no longer ends red with "nothing vouches for this green" after its full
  suite passed and a later impact-selected run followed on the same tree, and it re-runs
  the suite when the project model changed since the last run instead of grading that run
  (FsHotWatch.TestPrune).
- feat: the "no evidence receipt" refusal names every receipt the daemon did hold (`the
  daemon holds: run … at generation …`), so it tells evidence for a different run from
  evidence under a model that has since moved.

## 0.14.0-alpha.71 - 2026-09-27

- **BREAKING (pin):** TestPrune.Core 13.2.2 (index schema 18: existing test-impact
  databases are recreated on first open; F# exception types are now indexed) and
  TestPrune.Trace 0.2.0. A consumer that pins TestPrune.Core itself must move to 13.2.2
  with this release.
- fix: a `check` with no test evidence for the current tree says why instead of "no tests
  ran (the daemon did not say why)". `NoTestsReason` has new cases, `NoRunYet`,
  `TreeMoved`, `TreeUnreadable`, `EvidenceRevoked` and `CoversNothing`, read from the
  daemon's `noTestsReason`/`noTestsDetail` and round-tripped through `.fshw/verdict.json`
  (`reason`, `detail`). `Unstated` remains for daemons older than this CLI. Breaking:
  `NoTestsReason.ofToken` takes the detail as a new second argument.
- fix: after a green run, an edit that changes no symbols (such as a comment) no longer
  ends `check` with exit 3. The daemon runs the suite once on the edited tree (see
  FsHotWatch.TestPrune).
- fix: the solution-scope check now counts a project as a test project when it
  references any xUnit v3 package that brings the Microsoft.Testing.Platform runner —
  `xunit.v3`, `xunit.v3.mtp-v1`/`-v2`, `xunit.v3.core.mtp-v1`/`-v2` — not only
  `xunit.v3.mtp-v2`. The package-id pattern is the one CTRF auto-detection is built
  from, so the two agree on which ids carry the runner.

## 0.14.0-alpha.70 - 2026-09-26

- feat: `FSHW_SPAWN_HELPER=1` makes a starting daemon launch a spawn helper
  (`fshw __spawn-helper`, a hidden mode) before it builds anything, and start hook steps
  through it, so the grown daemon does not fork for them. Off by default. A helper
  that cannot start or is lost falls back to direct spawns with a warning and is not
  replaced.

## 0.14.0-alpha.69 - 2026-09-26

- feat: `tests.traces` is acted on. With `"record": "full-runs"` (or `"every-run"`), the
  runs that policy covers record a trace for each test of every project not marked
  `"traces": false`, into `.fshw/test-traces.db` (or `tests.traces.db`). Refused projects
  run untraced and name their reason in `fshw status test-prune`. With no `tests.traces`
  key, nothing changes.
- **pin:** TestPrune.Core 13.2.1 (index schema 17, unchanged, so existing test-impact
  databases are kept). A consumer that pins TestPrune.Core itself must move to 13.2.1
  with this release.

## 0.14.0-alpha.68 - 2026-09-26

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.67 - 2026-09-26

- **BREAKING (pin):** TestPrune.Core 13.1.1 (index schema 17). A type declared in the
  global namespace (e.g. a .NET startup hook) is now indexed as `<global>.Name`; the
  bundled indexer used to reject it and fail the whole impact-analysis flush. Existing
  test-impact databases are recreated on first open. A consumer that pins
  TestPrune.Core itself must move to 13.1.1 with this release.

## 0.14.0-alpha.66 - 2026-09-26

- **BREAKING (config):** an unknown value for an enumerated `.fshw.json` setting is now a
  config error naming the value and the accepted ones, where it used to log a warning
  and fall back to the default. A config that loaded with such a warning now fails to
  load; fix the value it names. Affected: `format`, `cache`, `analyzers.failOnSeverity`,
  `tests.projects[].reportVerificationFormat`, `runHookCommands` (an unknown verb was
  dropped, so `["confirm", "chek"]` silently bracketed confirm only; a non-array or a
  non-string entry is an error too), and `fsEventsLatencyMs` (negative or not a whole
  number). A non-string value where a string was expected (e.g.
  `"reportVerificationFormat": false`) is an error rather than a silent default. `null`
  still means "use the default"; `"runHookCommands": []` still brackets nothing, with a
  warning.

- fix: a run interrupted while its `beforeRun` hook was launching no longer escapes with
  an `OperationCanceledException`. The run's process scope refuses a hook launched after
  it shut down, including one spawned just before the shutdown and admitted just after;
  that refusal is now the hook's failed outcome, so the run exits 2 like a run whose
  hook the interruption killed.

## 0.14.0-alpha.65 - 2026-09-26

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.64 - 2026-09-25

- **BREAKING (pin):** TestPrune.Core 13.0.0, TestPrune.Falco 4.0.0, TestPrune.Sql 0.3.0,
  TestPrune.SqlHydra 0.2.0. Existing test-impact databases are recreated on first open
  (schema 15).

- feat: `{ "type": "named-dispatch" }` in `tests.extensions` registers
  `TestPrune.NamedDispatch.NamedDispatchExtension()`, linking tests to handlers they
  reach by a string name (`[<DispatchedAs>]` / `[<DispatchTemplate>]`, matched by
  attribute name). It takes no other fields.

- fix: a failing `fcs-internal` entry is a `checker-fault` red cause. Those are the
  errors of a check that also reported a type incompatible with itself; a run whose
  only failures are checker faults has no verdict (exit 3), never a green, and a
  genuine error anywhere else still reddens it.
- fix: an analyzer crash or finding on a file whose latest check reported a type
  incompatible with itself is a `checker-fault` red cause too: the analyzers ran on the
  same check results. An analyzer crash on a file whose check was clean still reddens.

- fix: on macOS, a daemon or repository host the CLI launches runs with
  `DOTNET_INTERNAL_ThreadSuspendInjection=0`. Some macOS releases intermittently deliver
  CoreCLR's GC thread-suspend activation signal with a NULL handler, killing the daemon
  with SIGSEGV at pc=0; with injection off the GC reaches safe points through polls and
  return-address hijacks instead. A value already in the environment (`DOTNET_` or
  `COMPlus_` prefix) is left alone, and `FSHW_THREAD_SUSPEND_INJECTION=1` keeps the
  runtime default. Daemon and host logs name the active mode and the OS version at
  startup (`thread-suspend: …; os: macOS 27.0 (26A428)`).

## 0.14.0-alpha.63 - 2026-09-25

- feat: each `tests.beforeRun` step is a subtask of the test run while it runs, so the
  daemon's `[wait]` and `[wedge]` lines name it by index, command, pid and bound. Every
  hook step, run-level ones included, logs its start with its pid and bound.

- feat: a `preprocessors` array in `.fshw.json`: commands that rewrite files in place
  before the build and the checks see them (`name`, `command`, `args`, `cwd`,
  `triggers`, `writes`, `timeoutSec`). Entries run in config order, before the built-in
  formatter, in every mode (daemon, `check --run-once`, `confirm`); their `triggers`
  patterns are watched; a failing entry reddens the run under its name. A malformed
  entry is a config error.
- build(deps): bump TestPrune.Core from 11.0.0 to 12.0.0
- build(deps): bump TestPrune.Falco from 3.1.4 to 3.1.6
- build(deps): bump TestPrune.Sql from 0.1.0 to 0.2.0
- build(deps): bump TestPrune.SqlHydra from 0.1.0 to 0.1.1

## 0.14.0-alpha.62 - 2026-09-24

- fix: the run-level `beforeRun`/`afterRun` hooks run inside a process scope owned by the
  run. A run that ends, or is interrupted (Ctrl-C, SIGTERM) in the middle of a hook, kills
  the hook's process tree instead of leaving it orphaned; `afterRun` runs in a scope of
  its own and what it leaves running is reaped once it returns. This covers the
  bracketing path and `confirm`'s fast path.

- A scan no longer reports types in a project as incompatible with themselves (`The
  type 'X' is not compatible with the type 'X'`) after it re-checks one such
  diagnostic. Re-checking removed the project from the checker's caches under the
  project's other running checks, and each of those could then see two copies of one
  type. Code that `dotnet build` compiles no longer fails `check` this way.
  The same holds across a project or solution change that makes the daemon
  rediscover every project.

- `FSHW_VIRTUAL_ROOT=0` in a repository host's environment checks every worktree at its
  own paths instead of under the virtual root; each session logs
  `[config] virtualRoot=on|off`.

- The repository host checks every worktree under one virtual root: identical projects
  in several worktrees are checked once. `fshw host` exits 2 if that root exists.

- A project's own files are checked with the code generated into its obj/ directory,
  as `dotnet build` compiles them, so a file that uses generated code is no longer
  reported as referring to something undefined. A project that others depend on is
  also no longer type-checked twice, once for its own files and once for its
  dependents. The first check after upgrading re-checks each project once, because
  the check-result cache's keys change.

- The repository host shares one checker between sessions with the same checker
  configuration (`checker.cacheSizeFactor`).

- **Repository host (opt-in).** `"repositoryHost": true` in `.fshw.json`, or
  `FSHW_REPOSITORY_HOST=1`, serves the worktree from one host process shared by every
  opted-in worktree of the repository, launched on demand (`fshw host <root>`).
  - A worktree the host cannot serve keeps its own daemon, and the CLI says why:
    another SDK, a different MSBuild-relevant environment, or its own daemon still
    running.
  - A different fshw build is refused, never restarted.
  - `fshw status --repository` lists the host's sessions, `fshw stop` detaches this
    worktree, and `fshw stop --repository` stops the host.
  - A shell that has not opted in, in a worktree the host serves, exits 2 naming the
    host.
  - One host process means one blast radius: a crash ends every attached session, and
    each reattaches on its next command.
- **"No tests ran" has one meaning in every scope reader.** The `test-scope` and
  `check-reach` replies and `verdict.json` now decode `full`/`filtered`/`none` through
  one rule: `none` is the only spelling of "no tests ran", and a label whose counts
  contradict it is unreadable. A `filtered` scope with nothing run used to read as an
  impact-filtered scope in `check-reach` and `verdict.json`, which `check` accepts as
  green.
- **An absent run directory is no longer reported as an empty one.** When a verdict's
  runs left no reports, the agent hints check each run directory: an empty one is a run
  that tested nothing, and an absent one (pruned, or never written) is named as absent.
- fix: `cache.scope: "default-workspace"` reads the checkout kind from the same
  layout reader as the repository identity. A checkout whose layout cannot be read
  (a dangling or malformed jj/git pointer) is not provably the default workspace, so
  the cache stays off there, and the startup line names the unreadable file.
- build(deps): bump CommandTree from 0.11.0 to 0.11.2

## 0.14.0-alpha.61 - 2026-09-23

- **The checker's TransparentCompiler cache size is configurable** with
  `"checker": { "cacheSizeFactor": N }` in `.fshw.json`. The default stays at FCS's 100, so
  behaviour is unchanged. A value that is not a positive integer is a config error. The
  effective factor is logged at startup.

- Adopts TestPrune.Core 10.0.0 (`SchemaVersion` 14), in lockstep with
  FsHotWatch.TestPrune. `fshw dead-code` accepts a v14 index and refuses an older one,
  as it does for every schema bump. A symbol declared in a signature is reported once,
  at its implementation.
- **A narrowed `test-rerun` refuses rather than silently starting a full-suite daemon.**
  With no daemon running and no valid full-suite baseline, `--filter-class` /
  `--filter-trait` / `--project` exits 2 and says why, instead of starting a daemon whose
  warm-up runs every test project. `--allow-full-suite` (`-F`) starts it anyway; against a
  running daemon the rerun proceeds with a notice that no verdict can be earned.

- **The check-result cache is tunable.** Still OFF by default — it holds live FCS
  results, about 250 KB per file beyond what the checker keeps — and a repository opts
  in with:
  ```json
  "cache": { "maxEntries": "all", "scope": "default-workspace",
             "include": ["src/App/"], "exclude": ["src/App/Legacy/"] }
  ```
  - `maxEntries`: a positive number (a memory budget) or `"all"` (every file the cache
    admits). A number below the files cached is warned about at startup: a scan gets
    ~0 hits from it, not a partial win.
  - `scope`: `"all"` or `"default-workspace"` — cache only in the jj default workspace
    or git main checkout, so short-lived task workspaces don't each hold one. Detected
    from `.jj/repo` / `.git` being a directory or a file; the startup log says what it
    found and whether the cache is therefore on.
  - `include` / `exclude`: gitignore-style globs over repo-relative project paths;
    `exclude` wins. An excluded project is never fingerprinted, looked up or stored.
  - `"cache": "memory"` now means `maxEntries: "all"` (was 500 entries, which a scan
    of a larger tree turns into ~0 hits), and `"cache": true` now enables the cache
    (it used to select the default, which is off). Invalid values are a config error.

- **`confirm` and `confirm --run-once` now word their scope refusals identically.**
  The two transports each carried a copy of the test-scope, check-reach, set-scope and
  forced-run commands, and the copies had drifted (e.g. "could not put the daemon in
  full-suite scope" vs "could not disable impact filtering"). One body each now, shared
  by both; the refusals name the missing command rather than the transport.
- build(deps): bump TestPrune.Core from 9.0.0 to 11.0.0

## 0.14.0-alpha.60 - 2026-09-22

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.59 - 2026-09-22

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.58 - 2026-09-22

- **`fshw stop` no longer reports success for a daemon that is still running.** It
  counted delivered IPC shutdown requests and printed `✓ Daemon stopped` for any count
  above zero. The pipe going quiet proves the LISTENER is gone, not the process: a
  daemon can acknowledge the request, tear down its endpoint, and carry on checking
  files with its pidfile intact — observed on two machines, one of them checking three
  more files a second after the success line, where a plain `SIGTERM` killed it
  instantly. An operator told it stopped re-runs, and now two daemons share one
  workspace. The verb the wedge message prescribes was a no-op that reported success in
  exactly the situation it steers you into.

  `stop` now waits, bounded (10s), for the process `.fshw/daemon.pid` names to leave the
  process table before claiming anything:

  - gone → `✓ Daemon stopped`, exit 0;
  - still there → **no success line**, exit 1, and the message names the pid,
    `kill -0 <pid>` to check and `kill <pid>` to finish it;
  - nothing running → `ℹ No daemon running`, exit 0, unchanged and still quiet;
  - shutdown delivered but no usable `.fshw/daemon.pid` to watch → exit 2, claiming
    neither outcome.

  **BREAKING — `fshw stop` no longer always exits 0.** It now exits 1 when the daemon
  is still running and 2 when it cannot tell, matching the codes this CLI already uses
  everywhere else: 1 is "established the bad outcome", 2 is the "completeness
  unachievable" a `check` gets when it reaches no verdict. The exit code is half of
  what a success claim is made of — a wrapper reads the code and never the prose — so
  leaving it at 0 would have half-fixed the lie.

  The caller this changes is a script running `fshw stop` as unconditional cleanup
  under `set -e`, which will now abort where it used to sail past. That caller is
  precisely the one who most needs to know a daemon survived, but it should learn it
  here rather than from a broken pipeline. To keep the old always-succeed behaviour,
  make the failure explicit at the call site: `fshw stop || true`. To keep going only
  when the daemon is genuinely gone but not when the answer is unknown, branch on the
  code — `fshw stop; case $? in 0) ;; 2) echo 'daemon state unknown' ;; *) exit 1 ;; esac`.

  Liveness is a `kill(pid, 0)` probe. Nothing else can find this process: the daemon's
  argv is a bare `FsHotWatch.Cli.dll start` carrying neither the tool name nor the
  workspace path, so no name- or path-based match reaches it, and `ps`/`%cpu` readings
  are not dependable on every host.

  What is signalled is unchanged — the shutdown request over IPC. Nothing signals a pid,
  so a pid reused by an unrelated process can never be signalled by mistake; at worst it
  makes a dead daemon read as still running, which under-claims, and that is the safe
  direction for a verb whose job is not to over-claim. Exit is proven two ways — the
  pidfile no longer naming the pid (a clean exit deletes its own, which holds even under
  reuse) or the probe reporting no such process.

- **`stop` removes the pidfile of a daemon it watched die DURING the stop.** A daemon
  that is alive when the command starts and is then killed hard — a `SIGTERM` or
  `kill -9` never reaches its own cleanup — would otherwise leave `.fshw/daemon.pid`
  behind, naming a process that is gone. `stop` now deletes it, and only it: a pidfile
  naming a live process, or naming some other pid, is left alone.

  This is a narrow window on purpose, and it is worth being precise about what it is
  NOT. A pidfile that is already stale when a command *starts* has been swept since
  0.14.0-alpha.4 by the hygiene pass that runs before any verb dispatches, so a
  leftover from an earlier session is already gone before `stop` looks — this entry
  does not change or replace that. The window it closes is only the one the hygiene
  pass cannot see: a process that was alive when hygiene ran and died without cleanup
  before `stop` finished watching it.

- **`fshw completions` now honours `XDG_CONFIG_HOME`, and says where it actually wrote.**
  It delegated to `CommandTree.FishCompletions.writeToFile`, which hardcodes
  `~/.config/fish/completions`. fish reads `$XDG_CONFIG_HOME/fish` when that variable is
  set, so on a machine which sets it, fshw wrote a completions file into a directory fish
  never reads — and reported success. The destination is now resolved by
  `Program.fishCompletionsDir` (XDG first, home directory second) and written here via
  `FishCompletions.generateContent`, the pure half of CommandTree's API, so no library
  change or version bump is needed. The success line prints the RESOLVED path rather than
  the assumed `~/.config/...`, since printing the assumption is precisely how a write that
  went somewhere fish never reads still looked like it worked.

  It also no longer writes a relative path when it cannot find a home. Measured on .NET 10
  / macOS: `Environment.GetFolderPath SpecialFolder.UserProfile` returns `""` — not the
  home directory, and not an exception — when `HOME` is unset, after which `Path.Combine`
  yields `.config/fish/completions` and the write lands in the current working directory.
  That case now fails with exit 1 and names both variables, instead of scattering a
  `.config/` tree into whatever directory the user happened to be in.

  This started as test hygiene: `ProgramTests`' "Completions returns 0" exercised the real
  writer, so **every run of the unit suite overwrote the developer's live fish
  completions**. The test now points `XDG_CONFIG_HOME` at a temp dir and asserts the real
  path is byte-identical before and after. `HOME` would not have worked as the seam —
  `SpecialFolder.UserProfile` does not follow it (see above), so overriding `HOME` would
  have converted an absolute clobber into a relative write into the working directory.

- **Every IPC failure now tells you what to do about it.** `ipcErrorHint` returned
  `string option`, and `IpcFault.Other` returned `None` — so any IPC failure that was
  not a timeout printed a bare exception and no guidance at all. It is now `string`:
  the case set is a closed union, so the compiler, not a convention, is what guarantees
  a fault cannot be classified without an answer to "and what should the reader DO?".

  Three faults that were reaching `Other` are now classified, each with the remedy that
  actually applies:

  - `IpcFault.DaemonMethodMissing` — `StreamJsonRpc.RemoteMethodNotFoundException`, i.e.
    a daemon started from a DIFFERENT fshw build, which no longer agrees with this CLI
    on the RPC surface. Hint: `fshw stop`, then re-run.
  - `IpcFault.ConnectionLost` — `StreamJsonRpc.ConnectionLostException`: the daemon
    EXITED mid-call (crash, OOM kill, a `fshw stop` from another shell). Hint: the tail
    of `logs/daemon.log`, and re-run — the next command starts a fresh daemon.
  - `IpcFault.DaemonThrew` — a `RemoteInvocationException` outside the reconstructed
    corrupted-pipe/out-of-memory family: the daemon answered and its own call failed, so
    no pipe-level remedy applies.

  Neither of the first two is a `RemoteInvocationException` — all three are siblings
  under `RemoteRpcException` — which is why the `:? RemoteInvocationException` pattern
  that reconstructs daemon-side faults never matched them and they fell through to the
  client-side fallthrough as `Other`.

  `ipcErrorHeadline` follows: a daemon that ANSWERED is no longer headlined
  `Could not connect to daemon`, the same rule the scan-supersession branch already
  applied. The timeout hint now also names the case it was silently covering — on Unix,
  `NamedPipeClientStream.ConnectAsync` retries a missing socket, a dead daemon's stale
  socket, and a socket path this process cannot open, and surfaces all three as the same
  `TimeoutException`, so "busy or hung" alone sent readers to look at a daemon that was
  not there. No fault's restart behaviour changed: self-heal still fires only for a
  proven corrupted frame.

  **BREAKING (internal):** `ipcErrorHint` returns `string`, not `string option`; an
  unrecognized `RemoteInvocationException` classifies as `IpcFault.DaemonThrew` rather
  than `IpcFault.Other`.

## 0.14.0-alpha.57 - 2026-09-20

- **`confirm`'s "verdict still applies" fast path now runs the run-level hooks.** It
  used to skip them entirely, on the rationale that it starts no daemon and runs no
  test. That covers only half of what the hooks are for: a `beforeRun` is where a
  consumer checks what the verdict's tree hash deliberately does NOT cover — an index,
  a doc set, any file excluded from the verdict's inputs so that editing it cannot
  invalidate a green. Edit only excluded files after a green and `confirm` certified
  the tree without running the check that was meant to cover them. `beforeRun` and
  `afterRun` now fire on that path, under the same `runHookCommands` verb policy, and a
  refusing `beforeRun` fails it closed with exit 2. **A `confirm` that hit the fast path
  is now as slow as its hooks** (and can now exit 2 where it exited 0). The fast path
  itself is unchanged: still no daemon, no scope, no test, no in-flight claim, and the
  stored verdict is left byte-identical unless `beforeRun` refuses.

  The hooks take time, so the tree is re-hashed after them and the verdict re-checked
  against it — otherwise a write landing while a hook ran would be certified by the hash
  taken before it. If it moved, `confirm` refuses (exit 2, `the working tree changed
  while the run-level hooks ran`) instead of falling through to the suite, and writes
  nothing: the stored verdict still describes the tree that earned it and `fshw verdict`
  already reports it stale against this one. This is the same rule the slow path applies
  by hashing at the settle boundary and again at publication. The second hash is the warm
  case by construction — measured 17ms over this repo (246 files) and 156ms over 1,884
  files / 11MB.

## 0.14.0-alpha.56 - 2026-09-18

- core, cli: a superseded scan re-captures its model instead of ending the check

## 0.14.0-alpha.55 - 2026-09-18

- (breaking) One settled read decides a check. The convergence loop is gone:
  `CheckVerdict.converge`, `IpcOutput.MaxConvergeAttempts`, `CheckVerdict.uncheckedMagnitude`
  (and its `Unknown → Int32.MaxValue` sentinel), `pollAndRender`'s `triggerScan` parameter,
  and `explainOutcome`'s re-scan-count parameter are all deleted. An incomplete-but-clean
  reading used to be re-scanned up to three times, keeping whichever read looked best; it is
  now the answer, exit 2 ("could not complete — retry"). A reading taken after settling is a
  reading of a settled host (it owns no work and holds evidence for the current model), so a
  later read is a different tree's answer rather than a better one about this tree.

  A `check` whose coverage is incomplete therefore exits 2 on the first read where it
  sometimes turned green after re-scanning. Three fewer full scans in the worst case, and no
  "Re-scanning (incomplete)" phase.

- The no-verdict advice no longer promises a convergence loop: it says to re-run `fshw check`
  once the tests it needs have run.

- A green requires the graded run's evidence receipt for the current project model. `check`
  reads `modelReceipts` from the daemon (or from the in-process host under `--run-once`) and
  downgrades an otherwise-clean reading to incomplete (exit 2) when no receipt exists for
  that run at the current model generation, or when the receipt refuses. An analysis-only
  daemon is graded on its own receipt, which names no run. A receipt whose run id cannot be
  parsed is dropped rather than trusted. A daemon that offers no receipts at all — one with
  no evidence-minting plugin — is graded as before; an empty receipt list is not the same
  answer, and refuses the green.

- Fixed: a check downgraded because the working tree moved while the verdict was being
  produced recorded its reason in `verdict.json` but printed nothing, so an operator saw
  exit 2 with no explanation. It now says the same sentence at the terminal.

- Fixed: a downgrade decided by the publisher — a refusing or missing evidence receipt, or
  a working tree that moved while the verdict was produced — is recorded as a red cause, so
  the summary's `WHAT FAILED` block names it. It previously reached neither the plugins, the
  suites nor `redCauses`, and the block printed `UNEXPLAINED exit 2 with no failing plugin,
  no failing suite and no failing diagnostic` a screen below the reason it had just given.

## 0.14.0-alpha.54 - 2026-09-17

- Adopts TestPrune.Core 9.0.0, in lockstep with FsHotWatch.TestPrune.

## 0.14.0-alpha.53 - 2026-09-17

- A test run where one project passed and another selected project errored, deferred or
  reported a status this build does not recognise no longer prints "Tests passed" and
  exits 0. It names the projects and exits 3 (nothing verified for them). A sibling that
  matched nothing under the filter still does not block the pass.
- `Verdict.suiteVerdicts` copies counts only from coherent reports
  (`Ctrf.verdictReportsForRun`), so `.fshw/verdict.json` cannot carry passes a report's
  rows never accounted for.

- `tests.excluded` now also governs TestPrune verification debt. Registration passes
  `SolutionScope.createExclusionResolver` to the plugin. It resolves each declaration to the
  discovered project file name, and refuses ambiguous aliases, blank reasons, undiscovered
  projects and file-name collisions. `SolutionScope.solutionProjects` keeps `../` and rooted
  paths, and `reconcile` reads them relative to the solution file, so a solution below the
  repo root reconciles against the right projects. `resolveExcludedProjectNames` is the
  pure resolution.

- fix: a `check`/`confirm` that ran no tests no longer prints "NO VERDICT — the tests that
  ran were no tests ran — …, not the full suite." The terminal now says
  `NO VERDICT — NO TESTS RAN — nothing was verified. This is not a pass; it is an absence
  of evidence. (<reason>)`, the same sentence `.fshw/verdict.json` already recorded for
  this outcome (`CheckProse.noTestsRan`, shared by both). Exit code and verdict file are
  unchanged.
- The daemon now outlives the process group of the command that launched it. The old
  `/bin/sh -c "nohup … &"` launch left the daemon in the caller's process group (a
  non-interactive shell has no job control), so anything that signalled that group — a
  closing terminal, a test runner or agent harness tearing down its tree — killed the
  daemon too. The launch now runs through a short-lived copy of the CLI (the new
  `DetachedLaunch` module) that calls `setsid` and then `execv`s the launch shell, so the
  daemon starts in a session and process group of its own, with stdin at `/dev/null`. The
  helper is bounded and reaped, and a failed `setsid`, `execv` or launch shell is now an
  error naming the command instead of a silent non-start. The executable and log paths are
  now shell-quoted, so a path containing a quote no longer breaks the launch.
- Fixed: the first `check` against a daemon started directly with `fshw start` (a test
  fixture, a service manager) replaced that daemon, because only the launcher wrote
  `.fshw/config.hash` and a directly started daemon therefore looked like a config change.
  The daemon now publishes the identity of the `.fshw.json` text it actually parsed before
  its pipe listens, and the launcher no longer writes it at all, so it can neither overwrite
  nor invent that identity. `DaemonConfig.loadConfigWithSource` returns the parsed text
  alongside the configuration; `Program.configContentHash` hashes it.
- Breaking (library API): `Program.executeCommand` takes the loaded configuration identity
  as its new first argument, and `Program.startFreshDaemonWith` no longer takes a config
  hash.

- breaking: a `check`/`confirm` whose reading was taken without an
  available project model is no longer graded as if the model were healthy. A scan that
  raced a re-discovery analysed a graph with zero projects, which makes coverage vacuously
  complete and the impact set vacuously empty; nothing distinguished that from a healthy
  model with nothing to re-verify. The daemon's observation now travels with every
  reading (`IpcParsing.ProjectModelReading`: the daemon's `Observed` observation, or
  `NotReported` when the reply carries none this build can read), is a required
  `CheckVerdict.CheckInputs.ProjectModel`, and anything but `Available` yields the new
  `CheckOutcome.ModelUnavailable` — exit 2, terminal (never converged), and never a
  green in any mode, scope, coverage or baseline. A real failure or a dead test host
  still takes precedence. A healthy model that selected nothing keeps its existing
  answer.
- `.fshw/verdict.json` is now `fshw-verdict-v2`. Every verdict records `projectModel` (the
  daemon's `fshw-project-model-v1` payload, or `{"status":"not-reported","reason":…}`
  without a `schema`), and `outcome.kind` gains `model-unavailable` (`Verdict.Outcome.ModelUnavailable`)
  with its own operator text naming the cause and remedy (`CheckProse.modelUnavailable`).
  `Verdict.create` takes the reading and refuses a green beside an unavailable model, and a
  `model-unavailable` outcome beside an available one; `Verdict.read` applies the same rule
  and reads a v1 file, or a v2 file without a readable `projectModel`, as unreadable.

## 0.14.0-alpha.52 - 2026-09-16

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.51 - 2026-09-16

- Adopts CommandTree 0.11.0 (from 0.8.1). A mistyped `fshw` command whose name is close
  to a real one is now refused with one `Did you mean '...'?` line. A bad typed
  positional value is reported naming the argument and the accepted values. A flag case
  that would bind more than one value is now a construction-time error instead of a
  crash on first use; `fshw` declares none, so its commands and flags are unchanged.

## 0.14.0-alpha.50 - 2026-09-16

- a daemon whose `analyzers.paths` load no analyzers — most often a
  freshly created workspace where the analyzer outputs have not been built — no longer
  dies with an unhandled `ConfigError` and a stack trace. `fshw start` catches the
  refusal, prints it and exits 2 (the fail-loud guard is unchanged: nothing is checked
  without the declared analyzers). The message lists every path that contributed none,
  each classified from the filesystem by `AnalyzerPathDiagnosis.AnalyzerPathProblem`:
  `Missing`, `BuiltInOtherConfiguration` (its `Debug`/`Release` twin exists), `Empty`
  (no `.dll`), or `NoAnalyzersInDlls` — replacing the single "missing/empty or built in
  the wrong configuration" guess.
- The refusal reaches the CLI that launched the detached daemon: the daemon records it in
  `.fshw/startup-failure` and `check`/`confirm` print it after "Failed to start daemon"
  instead of only pointing at `logs/daemon.log`, and stop waiting as soon as it is
  recorded rather than sitting out the startup timeout. Every launch clears a record left
  by an earlier one.
- New optional `analyzers.bootstrapHints` in `.fshw.json`: configured path → the
  repository's own build command, echoed verbatim under that path when it loads nothing.
  Absent means no hint; a key that is not an `analyzers.paths` entry, or a non-string
  value, is a config error.

## 0.14.0-alpha.49 - 2026-09-16

- `test-rerun --filter-class` / `--filter-trait` quote their values with
  the shared `ProcessHelper.quoteArg` (the `ProcessStartInfo.Arguments` rule) instead of a
  private copy, so `test-rerun` and `check` hand the runner the same token for the same
  class name. A value with only a single quote or a backslash is no longer needlessly
  wrapped in quotes; whitespace and double quotes still are.

- a `reddenedBy` entry can no longer carry an empty `message`.
  `RedCause.Message` is now a `RedCauseMessage` — a private-constructor type whose only
  builders are `ofLedger` (the ledger's own text) and `unknownPointing` (a sentence that
  says no cause was captured, names the reporting source and file, and points at
  `.fshw/logs/daemon.log`). A blank ledger message, and a blank `message` in a verdict
  file read back from disk, both render as the pointer sentence, so "unexplained" is
  distinguishable from "explained elsewhere" on the surface agents are told to read.

## 0.14.0-alpha.48 - 2026-09-16

- a check no longer loses the executed evidence an earlier read of the
  same check retained when a later same-tree read is quiet. `TestRunEvidence.reconcile`
  (shared by `check` and `--run-once`) classifies every reading as `Executed`,
  `QuietSameTree`, `InFlight` or `Disqualifying` before folding it: a same-tree
  `no tests ran (the daemon did not say why)` read and a mid-run `running` read now keep
  the retained run instead of wiping it (exit 3 over a tree the check had just tested),
  while changes-uncovered, unreadable-scope and moved-tree reads still clear it and a
  check with no executed evidence still exits 3. Retained evidence is a
  `QualifyingEvidence` value constructible only from a report with a run id and an
  executed scope.

- a fresh workspace of a repository that builds its own analyzers now
  hits the shared per-file analyzer cache instead of re-analyzing every file: the
  analyzer set is identified by what it was compiled from, not by DLL bytes that
  differ per checkout. When that identity cannot be established (an analyzer source
  edited since its build, a missing PDB) the daemon logs one
  `Analyzer cache is off — …` warning naming the cause and runs the analyzers uncached.

## 0.14.0-alpha.47 - 2026-09-16

- Adopt TestPrune.Falco 3.1.4 and TestPrune.Core 8.2.0. Route attribution now
  recognizes test declarations behind accessibility modifiers, escaped
  identifiers and file modules — a test class spelled `type private FooTests()`
  was losing its routes, so a handler change did not select it and the gate
  reported green having never run it. Measured in one consumer's corpus:
  98 private/internal test types, 9 escaped-identifier types and 934 of 1000
  test files declared as file modules. Core 8.2.0 also indexes signature
  declarations for consumer impact selection.

## 0.14.0-alpha.46 - 2026-09-15

- console scope refusals describe missing test evidence without
  prescribing a merge policy or calling a refused `check` a `confirm`.

## 0.14.0-alpha.45 - 2026-09-07

- `IpcParsing.parseTaggedOutcome` reads the daemon's `verifiedNothing`
  outcome tag as `RunOutcome.VerifiedNothing detail` (a tag with no readable `detail` is
  still the case, with empty words — never a pass, never a failure).
  `ParsedPluginStatus.verifiedNothing` is now structural — a match on the run record's
  outcome — rather than a prefix match on the summary; the compact, verbose and agent
  renderers and `Verdict.pluginOutcomeOf` (which drives `plugins[]` in `verdict.json`)
  all key off it unchanged. `pluginOutcomeOf` also applies the rule to an `Idle` plugin
  whose last run verified nothing (the cache-replay shape): `warn`, never `ok`.
  `CheckInputs.anyPluginFailed` is untouched, so a zero-project check still exits 3.

## 0.14.0-alpha.44 - 2026-09-06
- **`Verdict.Outcome.Green` carries a `Baseline`** — `FullSuiteRun` (the
  run every skipped test was last executed in) or `NoTestSuite` — and cannot be
  constructed without one. `CheckVerdict.CheckOutcome.Clean` carries the same, minted
  only from a `BaselineReading.Valid` / `NoTestSuite` on `CheckInputs`; an `Absent` or
  `NotReported` reading is the new `CheckOutcome.NoBaseline` — exit **3**, `incomplete`
  in the file, terminal for convergence, and explained in its own words
  (`CheckProse.noBaseline`). `verdict.json` writes `outcome.baseline` and a green without
  one reads as `Unreadable`; `create` refuses a `NoTestSuite` green beside any scope but
  `ScopeUnknown`.
- `IpcParsing.TestRunReport.Baseline` (`BaselineReading`) is parsed from
  the daemon's `baseline` / `baselineAbsent`, failing closed to `NotReported`;
  `TestRunReport.noTestSuite` is the one path that states `NoTestSuite` (both transports'
  "no `test-scope` command" branch). `NoTestsReason.ChangesUncovered` carries
  `UnrunnableCoverage` (the symbols covered only by unlisted projects, and which), shown
  by the terminal renderer, the verdict file and `describe`.
- the projected check reading is green relative to the
  daemon's baseline, and `Incomparable` when there is none.

## 0.14.0-alpha.43 - 2026-09-06

- rework of the timing attribution: **timing completeness is derived from the spans, and the
  spans cover the daemon's own phases.** The first landing attributed only each plugin's
  `lastRun` and the hook steps, and its `timingIncompleteReasons` was a list producers
  filled only with evidence they had refused — so a verdict whose spans explained 10% of
  its wall time went out reading `timing evidence complete`.
  - `timingSpans[]` now carries the daemon's `daemonPhases[]` — `daemon.startup`,
    `daemon.discover`, `daemon.scan`, `daemon.check` and every `plugin.<name>` `Running`
    interval, superseded runs included — each CLIPPED to the invocation window
    (`TimingSpan.clipped` / `ofDaemonPhase`). A daemon that serves no ledger falls back
    to `lastRun`, clipped the same way; a run wholly outside the window is history, not
    a refusal.
  - `timingIncompleteReasons` = `Attribution.incompleteReasons`: the refused evidence,
    then — when the unioned spans cover less than `Attribution.CompleteThresholdPercent`
    (95) of `observedElapsedMs` — one deterministic reason naming the coverage and the
    largest gaps (`TimingSpan.gaps`). `timing evidence complete` prints only when that
    list is empty. `Verdict.tryAugment` and the terminal downgrade re-derive it after
    mutating the file; `read` strips the stored copy and re-derives, so a round trip
    never states a gap twice.
  - **BREAKING:** `Attribution.TimingIncompleteReasons` is renamed `RefusedEvidence`
    and no longer means "incomplete" — a producer cannot assert completeness. Read
    `Verdict.TimingIncompleteReasons` (derived) or `Attribution.incompleteReasons`.
    `TimingSpan.ofPluginRun` returns `TimingSpan option` (clipped) instead of a
    `Result`. `IpcOutput.publishVerdictForInvocation` takes an
    `IpcParsing.DaemonEvidence` (`Served phases` / `NotServed`) after `statuses`.
  - The agent summary gains a `phases` block listing the `daemon.*` spans in timeline
    order with their offsets, durations and details.

- rework of the FSEvents refusal fix: **`fshw start` fails closed when macOS refuses the native
  FSEvents stream past the retry budget.** Exit 2 (the fail-closed code every other
  startup refusal uses), one diagnosis line on stderr naming the refusal, the attempts
  and backoff spent, and what to do, and every partial resource released: the partial
  daemon is disposed, no watcher of any kind exists, the singleton `daemon.lock` is
  released and `daemon.pid` is deleted, so the next `fshw start` claims the lock and
  starts cleanly. The pidfile is now reaped on every way out of `start` (a clean stop,
  the refusal, an unexpected exception), not only after a clean stop.

- **The verdict accounts for every test run the check produced, not
  only the last one.** A check runs the tests in batches — the impact-selected run,
  the rerun a mid-run change queues behind it, `confirm`'s forced full suite, the
  drain of a queued `run-tests` — and each writes its own
  `.fshw/test-runs/<runId>/`. `verdict.json` named ONE of them, and a reader who did
  the documented thing (open the directory the verdict names, look for their tests)
  landed in one recorded case on 566 tests out of the 10,979 that had run and
  concluded the gate never executed their work. Three such conclusions in one
  session; two nearly caused already-green work to be redone.
  - `runs[]` is new: every batch the check ran, graded run FIRST, each with the
    reports it wrote. A batch that executed nothing still gets an entry — its run
    directory exists, and saying so is how a reader tells it apart from a batch the
    verdict forgot.
  - `suites[]` is now the flattening of `runs[]`, so it covers ALL of them. It is a
    derived view of the same list rather than a second field, so the flat and
    per-batch answers cannot disagree. One project can appear twice, from two
    batches, with different counts; the surfaces that print a total say "across N
    batches" when there was more than one.
  - `runId` is unchanged and still means the run this verdict was GRADED from — one
    batch of several, and never again the answer to "what did this check execute".
  - The check attributes runs by DIFFERENCE against a baseline it reads from the
    daemon before its scan (one extra read-only round trip), so a batch nobody
    watched go by is still counted and an earlier check's runs are never adopted.
  - The steering block names the batch count before it lists the report paths.
  - A verdict written before `runs[]` rehydrates as ONE batch named by its `runId`;
    a daemon too old to declare its run ledger degrades to today's behaviour, never
    to a refusal. See
    [ADR-018](../../docs/adr-018-a-checks-evidence-is-every-run-it-produced.md).

- `fshw verdict` gains **exit 6 — a run is in flight over this tree**.
  The verdict file is stamped only at completion, so mid-run it holds the previous run's
  result; over an unchanged tree that reads green. A run now writes a claim under
  `.fshw/in-flight/<invocationId>.json` for its duration (both transports, released in
  the run bracket's finalizer after the verdict is written), and `verdict` refuses a
  verdict published by a run OTHER than one currently holding a claim. The envelope gains
  an additive `inFlight` boolean beside `applies`, on every case; the schema string is
  unchanged. Exits 0/1/2/3/4/5 are reached exactly as before — the in-flight question is
  asked only where the verdict would otherwise apply. A claim whose process is provably
  gone is reaped; every unknown leans in-flight. `confirm`'s prior-verdict fast path is
  deliberately unchanged. See ADR-019.

- `check`/`confirm` gained **exit 7** — the daemon settled (it built,
  ran the suite and committed its evidence) and this CLI then failed before it could
  receive that result. Its own `CheckOutcome.ResultUnreceived`, its own verdict-file
  reason pointing at `.fshw/test-runs/`, and a publish on that path so a finished run
  stops leaving the previous run's verdict standing as current. Exit 2 is unchanged for
  a fault BEFORE the settle: nothing had completed there.
- an out-of-memory fault reported by the DAEMON is no longer printed as
  "the fshw CLI ran out of memory". `IpcFault.DaemonOutOfMemory` is chosen from the
  fault's origin rather than guessed from its stack trace, carries a headline and hint
  naming the daemon and `.fshw/test-runs/`, and — like a client OOM — never restarts the
  daemon.
  - **BREAKING (internal):** `classifyIpcFaultAt` takes a `FaultOrigin` first.

## 0.14.0-alpha.42 - 2026-09-04

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.41 - 2026-09-04

- `check --run-once`, `confirm --run-once` and `format --run-once`
  build a `RunMode.OneShot` host and so construct no file watcher — previously they
  inherited the persistent daemon's FSEvents startup and a refused
  `FSEventStreamStart` failed the one-shot run before it scanned anything. Scan,
  plugin registration, scope, settlement, completeness, verdict file, run hooks and
  exit codes are unchanged; every persistent command (including `start`, plain
  `check`/`confirm`/`format`) still watches the repository. `--run-once` never wrote
  a pidfile, took the daemon lock or listened on the IPC pipe; that remains true.

## 0.14.0-alpha.40 - 2026-09-04

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.39 - 2026-09-03

- verdicts attribute configured hook steps separately from
  plugins. `hooks[]` records each `tests.beforeRun` array element and the
  top-level `run.beforeRun`/`run.afterRun` bracket with its scope, ordered
  position, exact command, outcome and elapsed milliseconds — only the steps that
  ran, so a fail-fast chain never implies work that did not happen. Every
  `check`/`confirm` is now an invocation: the verdict carries its `invocationId`
  and `observedElapsedMs` (the CLI's own wall time), and `timingSpans[]` places
  plugin runs and hook steps on one timeline measured from the origin the
  invocation captured before any hook ran. Overlapping intervals are unioned, never
  summed; spans that predate the invocation, overflow, or outrun the observed wall
  time are refused and named in `timingIncompleteReasons[]`, which is reported
  separately from the attribution percentage. The CLI attaches its evidence by a
  compare-and-swap on the invocation id under a writer lock, so a concurrent
  invocation's verdict is never touched. Signal finalization is installed for every
  invocation, hooks or no hooks: an exception, a signal, a refused `beforeRun`, a
  zero-project `--run-once`, or an action that returns without publishing leaves an
  invocation-owned `incomplete` behind — downgrading a verdict this invocation had
  already published without discarding its plugin, hook, interval or wall-time
  evidence, replacing a malformed or unowned prior, and never overwriting a newer
  invocation's verdict. The agent summary lists the hook steps and reports
  `attributed / observed` wall time beside the evidence-completeness line.
  - **BREAKING:** `IpcOutput.pollAndRender`, `publishVerdict`,
    `publishTerminalIncomplete` and `RunOnceCheck.runOnceAndVerdict[With]` remain as
    unbracketed seams that start their own invocation; production paths use the
    `…ForInvocation` forms, which take a `Verdict.Invocation`.
  - `Verdict.write` now takes the verdict writer lock; `Verdict.tryAugment` and
    `Verdict.tryPublishTerminal` are the two invocation-owned write primitives.

## 0.14.0-alpha.38 - 2026-09-01

- fix: bundle the TestPrune runner-family resolver so CLI users
  receive valid CTRF switches with both xUnit 3 and xUnit 4. Unknown or
  conflicting restored runner metadata receives no guessed report switches.

## 0.14.0-alpha.37 - 2026-09-01

- fix: discover the checkout root from a linked Git worktree's
  `.git` pointer file, while rejecting malformed or dangling Git metadata.

- an otherwise-clean convergence that ran no tests now remains an
  exit-3 refusal for that invocation without discarding an applicable full-suite
  green already earned by the same fshw binary over the unchanged tree. `confirm`
  can therefore continue to reuse that exact prior evidence; a changed tree,
  different producer, non-full scope, red, or incomplete verdict is still replaced
  and must be re-earned.

## 0.14.0-alpha.36 - 2026-09-01

- fix: recognize daemon-side corrupted-frame faults wrapped by
  StreamJsonRpc so the CLI restarts the daemon and retries once.
- fix: retain an executed test run when a same-tree convergence scan reports it
  already verified, instead of discarding the earned scope and verdict.

## 0.14.0-alpha.35 - 2026-08-31

- feat: add the bounded `fshw invalidate` command. It clears all
  task-result cache entries for the current workspace and preserves the warm daemon.

## 0.14.0-alpha.34 - 2026-08-31

- Finish: refuse unexplained red verdicts
- Finish: keep subset test receipts out of the whole-tree cache

## 0.14.0-alpha.33 - 2026-08-30

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.32 - 2026-08-30

- feat: `tests.projects[].coverage` now accepts independent
  `enabled` and `collectForImpact` booleans. This lets integration projects feed
  project-attributed runtime impact selection without joining the consumer
  coverage ratchet. Missing or seven-day-stale complete baselines widen to the
  whole configured project and name the reason.

## 0.14.0-alpha.31 - 2026-08-29

- Fix: satisfy analyzer in the prior-red quarantine regression test
- Finish: preserve literal selections and quarantine prior reds

## 0.14.0-alpha.30 - 2026-08-29

- chore(deps): bundle TestPrune.Core 8.1.5 and reuse the daemon's completed FCS
  payload for impact analysis instead of running a second compiler pass. One
  shared per-file traversal budget bounds all live FCS symbol walks; typed-AST
  literal extraction avoids reflection-driven allocation, and pathological
  cyclic, deep, or high-fanout graphs fail closed.

- fix: defer rebuilds for the complete lifetime of active test hosts, including
  cache-replayed runs whose start boundary is synthesized, so a build cannot
  rewrite instrumented binaries before their matching test completion event.

- `tests.extensions` now supports explicit SQL attribution:
  `{"type":"sql"}` creates TestPrune's automatic `ReadsFrom`/`WritesTo`
  extension, while `{"type":"sql-hydra","generatedModulePrefix":"…"}`
  creates its generated-query extension. Configuration is typed per kind,
  preserves declared factory order, and fails closed for unknown kinds or
  missing fields. Both integrations use the public TestPrune.Sql and
  TestPrune.SqlHydra 0.1.0 packages.

## 0.14.0-alpha.29 - 2026-08-28

- fix: bundle TestPrune.Falco 3.1.3 so `>]` inside an attribute string no longer
  truncates the attribute while selecting tests, with its required
  Microsoft.Data.Sqlite 10.0.11 floor.

- IPC recovery now distinguishes a proven corrupt/oversized
  StreamJsonRpc frame from a genuine CLI `OutOfMemoryException`. Only the former
  restarts and retries the daemon; a client OOM preserves the healthy daemon and
  reports the client memory failure in the headline (never as a daemon-connection
  failure). A lifecycle regression test proves the same workspace-owned daemon
  remains reachable by the next command without a shutdown or replacement. An
  `OverflowException` likewise authorizes a restart only when its stack proves it
  arose in StreamJsonRpc's header-delimited frame reader; a bare overflow does not.

- daemon-backed `check`/`confirm` and `--run-once` now fail fast
  when MSBuild loads zero of the discovered projects. Both paths overwrite any
  prior green with an exit-2 `incomplete` verdict carrying the exact loader
  diagnosis; run-once awaits discovery again at every scan, settle, and
  convergence boundary, while `confirm` does not force tests after discovery has
  already made a run impossible. The app-local `Microsoft.NET.StringTools`
  floor is enforced by local CI, package/release tasks, remote CI, and the
  tag-triggered CLI NuGet release workflow itself. Its guard shares the exact
  restore and Release build consumed by the no-build pack, so a manually pushed
  CLI tag cannot bypass the built-manifest guard or publish a differently resolved
  artifact.

## 0.14.0-alpha.28 - 2026-08-26

- **A verdict from a different tree-hashing SCHEME no longer validates.**
  `verdict.json` has always recorded `treeHashAlgorithm` and `applicability` never read it;
  the producer check masked that, which is exactly why it was easy to leave wrong. A
  mismatch is now `Applicability.StaleAlgorithm` — `applies: false`, exit 4, reported as a
  different scheme rather than a different tree, and checked BEFORE the two hashes are
  compared as strings.
- `verdict.json` gains `treeDeclaredCount` and `treeAbsentDeclarationCount`: how many files
  the repo's `verdictInputs.hashed` declarations contributed, and how many declarations
  matched nothing. Recorded because an ignored declaration and an honoured one look
  identical from outside — which is how `verdictInputs` sat inert in a consuming repo while
  reading as protection. Absent in older verdicts, which read as 0.
- `loadConfig` REFUSES a `verdictInputs` declaration it cannot honour as written (no `path`,
  no stated reason, a duplicate, a path declared as both an input and a not-an-input, a path
  outside the repo). A declared path that is not on disk yet is a warning rather than a
  refusal — an analyzer assembly does not exist until the first build — and the guarantee is
  carried structurally instead, by the absent-declaration entry in the tree hash.

## 0.14.0-alpha.27 - 2026-08-25

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.26 - 2026-08-24

- **`confirm` now records a real check-vs-confirm sample on the runs that produce one —
  which is all of them.** The comparison shipped in 0.14.0-alpha.16 and
  then measured nothing: `confirm` sends `set-scope full` BEFORE the scan that provokes
  the test run, so the run is unfiltered by construction, the capture condition
  ("did confirm escalate?") is false every time, and every verdict recorded
  `divergence: "no-impact-scoped-run"` — a true statement that produced, across
  seventeen confirms in ten days, zero comparisons.

  The suite still runs exactly ONCE. The impact selection is now RETAINED at the moment
  `confirm` widens past it, and the run's own result is projected back through it to
  derive what `check` would have concluded. `checkComparison.impactScopedRun` gains a
  `basis` field — `"executed"` when `confirm` escalated and the impact-scoped run really
  ran, `"projected-from-full-run"` when it did not have to. A verdict written before the
  field reads as `"executed"`, which is what those samples were.

  A projection answers about REACH only: whether `check`'s selection would have executed
  a test the run saw fail. It can never claim a `check-only-failures` — that would assert
  an order- or isolation-sensitivity one execution cannot observe — and every way of not
  being able to decide (no projection on offer, a projection belonging to another run, a
  project-level red under a class filter, a residue of reds fshw cannot attribute to this
  tree) lands on `incomparable`, never on `agreed`.

## 0.14.0-alpha.25 - 2026-08-23

- fix: the replay gate was correct and switched OFF in every live daemon
- docs: remove three stray diff3 base markers from the changelogs

## 0.14.0-alpha.24 - 2026-08-23

- **A test project in the solution but not in `.fshw.json` is now a `config error`, not a
  silence.** `confirm`'s `scope: {"kind":"full"}` counted only
  `tests.projects`, so "full" meant "the suites I was told about"; a suite in the solution
  and in no gated list was not reported as UNRUN, it was simply absent. Every config load
  now reconciles `tests.projects` with the solution at the repo root and refuses (exit `2`)
  on an undeclared test project, an exclusion with no reason or naming nothing in the
  solution, a project both gated and excluded, a gated project the solution lacks, an
  ambiguous set of root solution files, or a scan that recognised nothing at all.
  - **BREAKING for a repo with an undeclared test project**: it stops loading until the
    project is gated or declared.
  - **New config: `tests.excluded`** — `[{"project": …, "reason": …}]`, reason required and
    non-blank. The only sanctioned way for a solution test project to be out of scope.
  - **New config: `tests.solution`** — names the authority when the repo root holds more
    than one `*.slnx`/`*.sln`.
  - **New verdict field: `scope.excluded`** — the declared gaps, project and reason, on
    every scope kind. `null` (not `[]`) on verdicts written before the field existed: "does
    not say" is not "nothing was excluded".
  - A repo with no solution file, or with no test projects configured, is left alone.
  - **BREAKING (F# API)**: `Verdict.create` takes `SolutionScope.Exclusion list option`
    between the tree and the outcome; `DaemonConfiguration.Tests` gains `Excluded` and
    `Solution`. New module `FsHotWatch.Cli.SolutionScope`.

- fix: **a tree that changes while a check is finishing is now actually caught** — both
  `check`/`confirm` and their `--run-once` twin exit `2` and record `incomplete`.
  The mid-check tree-move detector compared two hashes it took
  ITSELF, at publish time; everything between the daemon settling and the verdict being
  written — reading diagnostics, reading the test scope, rendering the summary — runs
  against a live working tree, so both of its snapshots landed on the far side of the
  move and saw one consistent tree that had "never budged". The transports now capture
  the tree at their settle boundary and hand it to the publisher, which is the only
  place the comparison has a left-hand side. A run that edits a tracked file while a
  check is settling can therefore go from green to `incomplete`/2 — which is the point:
  the verdict is a claim about a particular tree, and that tree is no longer the one
  that was verified.

- **BREAKING** — `CheckVerdict.CheckOutcome` gains `RunnerAborted of aborts: string list`
  and `CheckVerdict.CheckInputs` gains a required `RunnerAborted: RunnerAbort` term.
  Both transports supply it; a transport that forgets fails to compile
  rather than quietly reporting the old exit 1.
- **`fshw check` / `confirm` now exit `2` where they previously exited `1`** when a test
  HOST DIED mid-run — killed by a signal under load, or gone before it could write a
  report. Nothing failed there and nothing passed, so it is the same class of answer as
  `WaitingOnBuild`: "could not complete", not "failures found". `.fshw/verdict.json`
  records `outcome: "incomplete"` with a reason naming the signal and every affected
  project, where it used to record `red`. **If you branch on `red` to mean "a test
  broke", a killed host stops matching — which is the fix.** A genuine failure beside an
  abort still short-circuits to `FailuresFound`/exit 1, in both modes.
- `converge` treats `RunnerAborted` as TERMINAL — no automatic retry. A re-scan cannot
  un-kill a host, and a retry loop cannot tell a host killed by a busy box from one that
  aborts every time because something is genuinely broken, so retrying until a verdict
  appeared would convert a real crash into a slow green.

## 0.14.0-alpha.23 - 2026-08-21

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.22 - 2026-08-21

- fix(ci): format changes with pinned Fantomas
- preserve BootScan debt across full-run completion

## 0.14.0-alpha.21 - 2026-08-19

- Verdicts now carry `treeHashAlgorithm: "fshw-tree-sha256-v2"`: the
  tree hash includes one entry per directory the walk could not see, so a verdict earned
  over a tree with a permission hole in it no longer applies to that tree readable — the
  two used to hash identically. A tree with no holes hashes exactly as it did under v1;
  the version bump is there because the INPUT SET changed, and a consumer reimplementing
  the documented recipe must know which one it is reimplementing.

## 0.14.0-alpha.20 - 2026-08-19

- fix: **`beforeRun failed:` now says which step failed, with its exit code and its output.**
  It used to render as exactly that — colon, then nothing. The message interpolated the
  process output, so a step that wrote to neither stream produced no reason at all: no step
  name, no exit code, no output. Observed on a healthy box across four consecutive `confirm`
  runs, each exiting 2 with no verdict; since `confirm` is the merge verb, the work could not
  be landed, and the only way to find the culprit was to run all nine chained commands by
  hand. It also nearly misattributed the blame to the change under test, which happened to
  touch a file the chain mentions.
  - The reason is now a **record** (`HookFailure`), not an interpolated string: the label, the
    step's 1-based position, the exact command and the `ProcessOutcome` are all required to
    construct one. The empty message is therefore unconstructible rather than merely
    discouraged, and an absent output prints `(no output on stdout or stderr)` instead of
    trailing off.
  - **`tests.beforeRun` accepts an ARRAY of steps** as well as a string. This is what makes
    per-step attribution possible at all: a single `a && b && c` string is one opaque process
    to the runner, so when it dies there is nothing to name. The chain stops at the first
    failure rather than running on.
  - The **run-level** `beforeRun`/`afterRun` hook had the identical bug and gets the identical
    renderer.
  - **Not breaking.** A string still parses — as a one-step chain — so existing `.fshw.json`
    files are unaffected. Adopting the array form is what buys the per-step message.

## 0.14.0-alpha.19 - 2026-08-18

- refactor: **the two transports now select the check's explanation with one function
  instead of two copies of the same six-arm match.** `Verdict.CheckProse.explainOutcome`
  is the dispatch; `IpcOutput` (daemon) and `RunOnceCheck` (`--run-once`) each call it.
  The *words* were already shared — `CheckProse` exists for that — but the arm-by-arm
  selection between them was not, so the stale-output deferral and the `fshw stop` remedy each
  had to add their arms twice, and each copy carried a comment promising the other that they said
  the same thing. Whether a daemon served the check may not change what the answer
  means, and now it cannot: the only difference the function admits is the re-scan count,
  which the converging daemon path has and `--run-once` does not. No message text
  changed.
- refactor: `Verdict.RedCause.unattributable` — ONE definition of "the causes that are
  not claims about the tree on disk", replacing three hand-written copies of the same
  filter (`IpcOutput`, `RunOnceCheck`, `ProgressRenderer`). Three copies is three chances
  for the count that decides between exit 1 and exit 3 to disagree with the lines printed
  beside it.
- refactor: the per-project test lines are built with `Seq.zip` rather than `Seq.mapi`
  plus list indexing — same output, without the quadratic index walk.

## 0.14.0-alpha.18 - 2026-08-18

- fix!: **a stale build output no longer borrows the build-ordering defer's words — or
  its remedy** (stale-artifact preflight, QA rework). Both landed on one `waiting on build`
  message, and for a stale output every clause of it was wrong: the artifact WAS
  produced, the build already ran (the field report has `✓ build` in the same run as the
  refusal), and the two escapes it named — "re-run once the build settles" and `fshw
  confirm` — each spend a full gate cycle to arrive back at the identical refusal.
  `CheckOutcome.WaitingOnBuild` now carries the stale-output deferrals, so the terminal
  AND `.fshw/verdict.json`'s `reason` name every affected project, quote the file that
  is stale, and say `dotnet build` — plus `--no-incremental` for a timestamp-inverted
  copy — while ruling out the three remedies that cannot clear it. Same shape as
  the `fshw stop` message, for the same reason. Exit code is unchanged
  (still 2); **the `reason` string in the verdict file changes shape for this cause**,
  so a consumer matching its exact prose stops matching.
- fix: **agent mode no longer truncates a plugin summary at 80 characters**
  (stale-artifact preflight, QA rework). The reported symptom was a status line reading `4 waiting
  on build (tests did not run): Intelligence.Build.Dev.Tests, Intelli…` — a list of
  affected projects severed mid-name. The budget belongs to the caller that REDRAWS:
  compact/verbose are erased by counting the lines printed, so a wrapping line smears
  the block, but that redraw is guarded by `UI.isInteractive` and agent mode is what a
  non-interactive caller gets. Newlines still collapse, so the line-per-plugin contract
  holds. Compact and verbose keep the 80-character budget, marker and all.

- **BREAKING (verdict schema): `reddenedBy[]` entries carry a `kind`, and a red the tool
  cannot attribute to your tree is now exit 3, not exit 1**. A red is a
  claim — "something in THIS tree is wrong" — and two kinds of failing diagnostic cannot
  support one: an FCS `internal error:` (the checker crashed, so it found nothing) and a
  diagnostic against an absolute path that is no longer on disk (the ledger is describing
  a tree you have already changed). Each cause is now classified `about-this-tree`,
  `checker-fault` or `vanished-file`, and when **every** failing diagnostic is one of the
  latter two and no plugin failed, the outcome is `incomplete` with exit **3** — NO
  VERDICT — instead of a red. The gate still refuses; it stops telling you your code is
  broken when it has no evidence that it is. One cause that IS about the tree keeps the
  whole run a red, so a real compile error arriving beside stale noise is never demoted.
  **If you branch on `exitCode == 1` to mean "failures", that state stops matching** —
  it was never a failure, it was the daemon describing a tree that no longer existed.
- fix: **the gate names `fshw stop` when `fshw stop` is the answer**.
  For the class above, `fshw scan` was the documented remedy and has never cleared it
  once; only a daemon restart does. That was folklore, and unwritable folklore at that,
  because the opposite incident (a cached build hiding a REAL compile error) produced
  output no human could tell apart — one lesson ships a non-compiling tree, the other
  chases phantoms for an hour. The `REDDENED` lines now mark each unattributable cause
  `[NOT-THIS-TREE: …]` and print the remedy, naming the one that does NOT work.
- fix: **a compile item added through `Directory.Build.props`/`.targets` or
  `Directory.Packages.props` no longer replays a cached build or a cached test result**.
  MSBuild's implicit imports can add a `<Compile Include=…>` to
  every project in a repo, and they were in neither list the build merkle hashed — not
  compile items, not projects — so the key stayed byte-identical while the tree gained a
  file. The build replayed `built N projects (cached)`, nothing compiled it, and the FCS
  error beside it was real. The build merkle now folds in each project's nearest-ancestor
  implicit imports (MSBuild's own `GetPathOfFileAbove` rule), and test-prune's structure
  hash reads the same shared list rather than a second copy that knew about one of the
  three. Existing build and test-prune cache entries orphan on upgrade, which is correct:
  they asserted a verdict over inputs they never hashed.
- fix: **a `test-rerun` refusal now NAMES the filter and every project it searched**.
  It named a project count and pointed at `fshw status
  test-prune`. The three causes of a zero match — a typo, a renamed class, and a filter
  fanned out across projects that do not contain it — are indistinguishable without
  those two facts, and the ambiguity has already sent one investigation after a class
  that was never misspelled. The daemon now puts the active filter on the wire
  (`filter`, `null` when there was none); a daemon too old to send it makes the CLI say
  so rather than print "(none)", which would be a claim about the run rather than about
  the daemon. The project list is capped at ten and states how many it left out.
- feat: **`test-rerun` now prints total / succeeded / failed for EVERY project it ran**,
  on every outcome including the green. Those counts existed only in
  `daemon.log`, so the one line that separates a real pass from a vacuous one required
  going to look. A project that produced no readable report prints "no test report —
  counts unknown (not zero)" rather than zeros: `total: 0, failed: 0` reads as a suite
  that ran cleanly, which is the same vacuous green one level down.
- fix: **a test project KILLED at its timeout is no longer a pass.** The failure check
  matched only the `failed` per-project status, so a `timed-out` project printed
  `✓ Tests passed` and exited `0` — while the daemon's own terminal status for the same
  run was a failure plus a timeout. Now exit `1`, worded so the cause is not mistaken
  for an assertion failure.
- fix: **the older-daemon fallback no longer greens a MIXED no-op run.** With no
  `coverage` field it recognised "no project selected" and "every project matched
  nothing", and sent everything else to a pass — so a run where one project matched
  nothing and another deferred printed its own "1 matched nothing, 1 did not run"
  summary directly above `✓ Tests passed`. It now derives `nothing-executed` from the
  per-project statuses it already had in hand, and an UNRECOGNISED status is not counted
  as having executed (fail closed on a daemon newer than the CLI).

## 0.14.0-alpha.17 - 2026-08-17

- fix: **a run that tested nothing no longer renders as a `✓`**.
  `fshw check` on a run that selected ZERO test projects printed
  `✓ test-prune — 0 passed, 0 failed in 0 projects` and then, correctly, refused to
  certify it (exit 3 — NO VERDICT). The verdict was sound; the plugin line was not, and
  a reader scanning glyphs saw success while only the exit code disagreed. Every surface
  now refuses it a green: compact and verbose render `⚠`, agent mode tokens `warn` (so
  `next:` points at `status`, never `done`), and `plugins[]` in `.fshw/verdict.json`
  records `warn` instead of `ok`. **If you branch on `plugins[].state == "ok"`, that run
  stops matching** — the exit code was already `3`; only the per-plugin state was lying.

- fix: **`waiting on build` names an escape that can actually work**.
  The message said only "re-run once the build settles", which is the one instruction
  that cannot clear it — the build was replaying a cached result its outputs no longer
  supported, so re-running reproduced it verbatim. It now names `fshw confirm`, which
  forces a real build, and states that **restarting the daemon is NOT an escape**: the
  task cache is `FileTaskCache` on disk under `.fshw/` and survives `fshw stop` and a
  reboot. That folk remedy has been advised for months and never cleared anything by
  itself.

- fix: **a shortened agent summary says what it dropped**. The agent
  status line truncates to 80 characters, and a bare `…` is indistinguishable from
  prose — a reader seeing `4 waiting on build (tests did not run): Intelligence.Build…`
  had no way to tell a shortened list from a complete one. Truncation now states the
  omitted count; the untruncated detail is in the ledger entry and log, where the remedy
  also lives.

- refactor: the `CheckOutcome` explanations live once, in `Verdict.CheckProse`, rather
  than as hand-synced copies across the daemon path, the `--run-once` path and the
  verdict file. Whether a daemon served the check is not something the explanation may
  vary on; the `waiting on build` text in particular is what a WEDGED caller reads, so
  it is the one message that must never be the stale copy. No output changed.

- refactor: one decider for a terminal status glyph (`ProgressRenderer.glyphForParsed`),
  called by compact and verbose alike. Every fail-closed rule now holds on both surfaces
  or on neither, instead of being written twice and agreeing by hand.

## 0.14.0-alpha.16 - 2026-08-13

- merge: the no-tests-ran report names the prior verdict and the change that triggered it, into main
- test-prune report: name the CHANGE that triggered the prior run
- test-prune report: name the prior verdict when a run selects no tests
- confirm records the check-scoped run it already computed

## 0.14.0-alpha.15 - 2026-08-13

- a confirm verdict cannot record a filtered scope

- fix: unblock the release — coverage floor with real headroom, versions rolled back
- chore: log which process claims the daemon singleton, and who is refused
- Comment audit: cut AI thinking-out-loud from comments

- chore: **two temporary log lines so a duplicate-daemon report can be diagnosed
  from `daemon.log` rather than from `ps` archaeology** (the
  source carries the condition for removing them).

  Duplicate `FsHotWatch.Cli` processes were seen alive for one repo root, and the
  investigation stalled on a question nothing could answer after the fact: were
  they daemons, or one daemon plus a long-running client? `fshw confirm` is the
  same binary in the same working directory and can run 20+ minutes, and the
  processes were gone before their argv was captured. (A live `confirm` has since
  been observed fitting exactly that shape, so the duplicate-daemon premise is
  itself unconfirmed.)

  The daemon that wins the singleton lock now records its pid and full argv, and
  the one that is REFUSED records the same into `daemon.log`. That refusal
  previously went only to the losing process's stderr — the caller's console — so
  `daemon.log` held 46 "Starting daemon" lines and zero refusals, which reads as
  "the singleton never fires" when it may simply never have been recorded.

  Verified with two real processes rather than assumed: a second `start` is
  refused, and both lines land.

- test: widen the wedge drain test's margins (100 x 20ms against a 500ms stall
  threshold, was 25 x 40ms against 200ms). Two ratios have to hold at once: the gap
  BETWEEN completions must stay well under the threshold, or a healthy drain trips
  the detector; and the whole drain must run well over it, or the detector could
  not have fired even if broken. The old shape left only 5 finished events per
  threshold window; it now leaves 25.

  Deliberately NOT raising the file-watcher budgets. That was tried and reverted:
  a watcher test raised to 45s then failed at 45.6s, having taken ~22 probe writes
  across those seconds without receiving a single event. A watcher that delivers
  nothing over 45s is not slow, it is not working — so a larger budget buys a
  slower red and hides the breakage. Tracked.

## 0.14.0-alpha.13 - 2026-08-12

- chore(deps): **the `SQLitePCLRaw.lib.e_sqlite3` pin is removed — `TestPrune.Core`
  carries that floor itself now.** The pin existed because `Microsoft.Data.Sqlite` and
  `TestPrune.Core`'s `SqliteSymbolStore` pulled `lib.e_sqlite3` 2.1.11 transitively,
  which carries GHSA-2m69-gcr7-jv3q (High, `NU1903`). `TestPrune.Core` 6.1.2 declares
  `SQLitePCLRaw.lib.e_sqlite3 3.50.3` as its own dependency, so a forced no-cache
  restore resolves 3.50.3 with the pin gone. Removing it also stops this package
  advertising a native SQLite build it never calls directly. Restore-time `NU1903`
  stays the actual guard if a vulnerable version ever resolves again — that check is
  automatic, where the pin was a hand-copy of a constraint whose owner had moved on.

## 0.14.0-alpha.12 - 2026-08-11

- feat: **`test-rerun --project <name>` aims the rerun at specific test projects.**
  Repeatable; omitting it keeps the existing behaviour of running
  every configured project. Without it a `--filter-class` is fanned out across ALL of
  them, so a class that really exists still reports "matched nothing" in every project
  that does not contain it — and if the project that does contain it was not among those
  invoked, the run is indistinguishable from a typo. That is how an investigation into a
  genuinely failing `JudgeIntegrationTests` case was told the tests passed: the filter
  ran against a project the class does not live in.
  The daemon has read a `projects` array on `run-tests` all along and filtered its
  configs by it — a comment in the plugin even refers to `--projects` as though the flag
  existed. Only the CLI flag and the payload field were missing; this connects a wire
  that was already built from both ends.
- feat: **`test-rerun` prints what the run actually did**, on every outcome including the
  green: `N project(s): X passed, Y failed, Z matched nothing`. These counts previously
  existed only in `daemon.log`, so telling a real pass from a vacuous one meant going and
  reading a log — and the missing line IS the tell, since "1 project: 1 matched nothing"
  and "1 project: 12 passed" are the same `✓` without it. Projects that were deferred,
  timed out or errored are counted as "did not run" so the parts always sum to the total.
- feat: **the zero-match diagnostic offers the right cause first.** It previously said a
  filter matching nothing "is almost always a typo or a renamed class", which sent the
  investigation above after a class that was never misspelled. When exactly one project
  ran it now leads with the possibility that the class lives in a different project, and
  in both cases it shows the `--project` invocation that aims the rerun.

- fix!: **`check` no longer exits `0` when it could not read what the tests covered.**
  `TestScope.NoTestsRun` — "the daemon holds no test evidence at all" — is refused in
  both `check` and `confirm`, and has been. But that refusal was
  only ever *reached* when the scope read succeeded. Every way of failing to read it (the
  `test-scope` command threw, the IPC call faulted, the reply was not JSON, the daemon
  contradicted its own project counts) produced the same `ScopeUnknown` as "this repo has
  no test projects configured" — which the inner loop deliberately tolerates. So a fault
  on the read path silently converted an exit `3` into an exit `0` on an *unchanged*
  daemon state: nothing verified, everything reported fine.
  `TestScope` now separates the two facts. `ScopeUnknown` means only what it can prove —
  no `test-scope` command exists (no test projects configured), or a run is still in
  flight — and `check` keeps tolerating it. The new `ScopeUnreadable of reason` means "I
  asked and could not find out", and is refused in **both** modes (exit `3`), because a
  read that faulted cannot rule out the `NoTestsRun` it may be hiding. Same principle as
  `PendingVerification.LoadedQueue`: a ledger you could not read is not
  an empty ledger, and a missing reading may not be treated as a good one.
  **BREAKING (F# API):** `FsHotWatch.Cli.IpcParsing.TestScope` gains a case, so matches
  over it must handle `ScopeUnreadable`. **Behaviour:** a `check` whose scope read faults
  now exits `3` where it exited `0`. A repo with no test projects is unaffected — it
  still exits `0`. `.fshw/verdict.json` gains `scope.kind: "unreadable"` carrying a
  `reason`.

- fix!: **`test-rerun` exits `3` instead of `0` when a run executed nothing.** It printed
  `✓ Tests passed` and exited `0` both when the filter matched no test and when no
  project was selected at all — so a run that verified nothing was indistinguishable
  from one that verified everything, and sailed through any `&&` chain and any CI gate.
  Observed live: a filtered re-run reported a pass having run no tests, and was very
  nearly recorded as verification of two real defects. Both no-op outcomes now exit `3`,
  matching `confirm`'s existing contract — refuse to green without evidence. **A CI job
  that treats non-zero as failure will start seeing red on runs it used to pass; that is
  the point, those runs proved nothing.**

- feat: **a no-op run says why it verified nothing, and what to do about it.** The two
  causes now get different remediation instead of the same generic advice: a run that
  selected no project says so and does not offer test-name suggestions (nothing ran to
  discover any, so a suggestion would be a guess), while a filter that matched nothing
  reports how many projects discovered their tests and points at
  `fshw status test-prune` for the real names. Driven by the new `coverage` token from
  FsHotWatch.TestPrune, with a fallback to the old counts when talking to an older
  daemon — an absent field is never read as "ran".

- fix: **a red verdict names the failing plugin.** The agent hint block printed the
  verdict path, the suite CTRF files and scope advice, and never mentioned plugins — so
  a run that was red because of `analyzers` or `format` showed a wall of passing test
  counts and nothing else, which reads as "the red is not mine". Seen twice in one day
  on the same tree: a `confirm` returned exit 1 with six test projects at `failed=0` and
  three analyzer findings, and was misattributed to an unrelated known test failure
  before anyone opened `plugins[]`. Now emits a `FAILING` line per failing plugin
  carrying its summary, plus an `UNEXPLAINED` line for a non-zero exit with **no**
  failing plugin and no failing suite — which previously rendered as a tidy block that
  looked like a pass.

- feat: **`runHookCommands`** — a top-level `.fshw.json` key selecting WHICH verbs the
  run-level `beforeRun`/`afterRun` hooks bracket. An array of `"check"` / `"confirm"`;
  absent means **both**, exactly the previous behaviour, so the key is a pure addition
  and no existing config changes meaning on upgrade. `["confirm"]` leaves `check`
  completely unwrapped — no latch, no signal handlers, no shell-out, the same straight
  `action ()` taken when no hook is configured — so a box-wide gate can guard the merge
  verdict without taxing the inner loop. Applies identically on the daemon path and
  `--run-once`, because the decision wraps the ACTION and is purely "which verb was
  invoked"; there is no cheapness heuristic through which CI could silently lose the
  gate. `confirm`'s `StillApplies` fast path stays unwrapped regardless. Failure modes
  lean safe: an unrecognised or wrongly-typed value falls back to bracketing BOTH
  rather than silently un-gating; only an explicitly empty array disables bracketing,
  and that is warned about at load.

## 0.14.0-alpha.11 - 2026-08-06

- confirm: force a REAL build — a cache hit must not assert freshness it never verified

## 0.14.0-alpha.10 - 2026-08-05

- fix!: **dead config now FAILS the load instead of warning.** `"cache": "file"` / `"jj"`
  in `.fshw.json` selected an on-disk FCS check cache that could never produce a hit. It was
  already rejected, but only with a `Logging.warn` that mapped the value to `NoCache` and
  carried on. That was not enough — a warning scrolls past inside a 10-minute gate, so the
  dead key survived in a real consumer's `.fshw.json` for weeks with every run dutifully
  announcing it and nobody acting. It is now a hard `ConfigError` naming the offending value
  and both fixes (delete the key, or `"cache": "memory"` for a real in-process cache).
  - **Breaking:** a repo still carrying `"cache": "file"` or `"cache": "jj"` fails to start
    until the key is removed or changed. The fix is one line and the error states it.
  - Scope is deliberately narrow: only *known-dead* settings are fatal. Unrecognised values
    (`"cache": "redis"`) still warn and fall back, and unknown top-level keys are still
    ignored — real `.fshw.json` files use `_comment_*` keys as inline documentation, so
    blanket unknown-key strictness would reject working configs.

## 0.14.0-alpha.9 - 2026-08-03

- chore(deps): bump bundled TestPrune.Falco 3.0.1 -> 3.0.2
- chore(deps): bump ecosystem tools to latest (fssemantictagger 0.13.0-alpha.20 incl. isCommitPushed fix, coverageratchet 0.15.0-alpha.11, syncdocs 0.13.0-alpha.4, fsprojlint 0.10.0-alpha.14, RefStamp 0.1.0-alpha.2)
- chore(deps): update dev-tools + external dependencies
- chore: trim stale/historical comments to minimal current-state context
- deps: bump CoverageRatchet.Core 0.1.0-alpha.3 -> 0.1.0-alpha.4
- deps: bump CommandTree 0.7.0 -> 0.8.0

## 0.14.0-alpha.8 - 2026-07-22

- feat: **generic run-level `beforeRun` / `afterRun` hook pair**. Two new
  optional top-level `.fshw.json` keys let a consumer bracket a whole `fshw check`/`confirm`
  run with external shell-outs — `beforeRun` before any plugin work, `afterRun` as a true
  `finally` that fires on success, failure, AND abort (build failure, watchdog kill,
  cancellation). fshw stays agnostic about what they do; the first consumer is a box-wide
  gate-lock that serializes concurrent checks with zero manual commands.
  - The bracket is CLI-side (one `check`/`confirm` process = one run), so every daemon-side
    abort — which surfaces to the CLI as an exit code — is caught by the finally; SIGINT/SIGTERM
    get an explicit handler (a plain finally won't run on signal) sharing a fire-once latch with
    the finally. `beforeRun` is fail-closed (non-zero ⇒ exit 2, no plugin work); `afterRun` is
    best-effort and never alters the run's verdict (a lock-release hiccup can't flip green↔red);
    both are timeout-bounded. `confirm`'s prior-confirmation fast-path (no heavy work) is left
    unbracketed. The existing per-test-run `tests.beforeRun` is unchanged and independent.

## 0.14.0-alpha.7 - 2026-07-22

- feat: `fshw --version` prints a second line naming the source ref the binary
  was built from — a RefStamp `-ref.<change-id>.g<commit-id>[.dirty]`
  pack stamp, the `+<sha>` commit metadata of a release/CI build, or an honest
  `unknown`. New pure module `FsHotWatch.Cli.SourceRef` (`parse`/`describe`/`line`).

## 0.14.0-alpha.6 - 2026-07-20

- chore(deps): bundle TestPrune.Core 6.1.1 — `runProcessWith` bounds its post-exit
  stdout/stderr drain (30s wedge-detector), so a grandchild that inherited the pipe
  and outlives the direct child can no longer wedge the daemon's test-run drain
  silently. Exit-code verdict unchanged.

## 0.14.0-alpha.5 - 2026-07-18

- chore(deps): bundle TestPrune.Falco 3.0.1 — route→test selection is now
  per-declaration, not per-file: only test classes/test-bearing modules whose own
  span matches the route are selected (conservative fallback for out-of-span
  matches; non-test helper modules never returned; attributes recognized only
  inside `[<...>]` blocks). Fixes the over-selection where one changed handler
  pulled every class and module of every matching test file.
- chore(deps): bundle TestPrune.Core 6.1.0 — `runProcessWith` bounds the test-run
  wait (default 30 min, `TESTPRUNE_TEST_RUN_TIMEOUT_MS` override); a wedged runner
  is killed (entire tree) with exit 124 instead of hanging forever.

## 0.14.0-alpha.4 - 2026-07-15

- feat: **`confirm` HONOURS a verdict it has already earned.** `confirm`
  is the pre-merge verb, so it gets run more than once — and on a tree that has not moved,
  the honest answer to *"is the suite green?"* was settled the first time. Asking again is
  not a fresh question; it is the same question about the same bytes. Before starting a
  daemon, setting a scope or running a test, `confirm` now reads `.fshw/verdict.json` and,
  if the recorded verdict is a **full-suite green** whose **`treeHash` and `producer` both
  match**, reports it and exits 0 — naming when it was earned:

  ```
  ✓ confirm — the verdict from 21:25 still applies
              (treeHash + producer match; full suite, 1 project, 1975 passed)
  ```

  Anything else — a moved tree, a *different fshw binary*, an impact-filtered green, a red,
  an unreadable file, no file — is not an answer, and `confirm` goes and earns one. This is
  the **only** thing in fshw allowed to carry a green across a process boundary, and the
  asymmetry is the point: a cached *plugin result* explicitly may not (its key does not pin
  the tree), so the fast path runs through the artifact **built to be trusted** rather than
  one that happens to be lying around. It is what content-addressing is *for*. On this repo:
  **1m 45s → 1.4s.**

- fix!: **`confirm` no longer refuses on evidence it has just produced.**
  On a warm cache, running `confirm` twice on a byte-identical tree exited **3 — "NO TESTS
  RAN — nothing was verified"** — while the plugin's own status line said *"1 passed, 0
  failed, full suite (cached)"*. Both described the same run. So did `check`.

  Not a green without evidence, but the inverse: **a refusal despite evidence**. The second
  `confirm` *did* force the full suite and *did* run it — 102 seconds, 1965 passed, a
  complete CTRF report written to disk — and then the task cache replayed a cached terminal
  over the `TestsFinished` carrying the result, so the plugin never learned the run had
  happened. Fixed in core (a `Custom` message is a cache writer, never a reader) and in
  TestPrune (a process may not assert a test result it has no record of running).

  This is also what makes the claim below — *"`confirm` RUNS the suite it
  demands"* — **true**. It was false on a warm cache: `confirm` ran the suite it demanded,
  and the cache threw the receipt away.

- fix!: **a CRASHED PLUGIN NO LONGER GREENS CI.** `--run-once` — which is what CI runs —
  computed its `hasFailures` as the failing-diagnostic count and nothing else, while the
  daemon path computed `anyPluginFailed || failingDiagnostics`. A plugin can reach
  `Failed` **without writing a single diagnostic**: PluginFramework's two crash-nets force
  exactly that when a work async or an event handler throws (they cannot invent a file and
  line for someone else's stack trace). So `fshw check` exited 1 on a crashed plugin and
  `fshw confirm --run-once` exited **0, `outcome: green`**, with `plugins:
  [{"outcome":"fail"}]` sitting in the same verdict file.
  - Fixed **structurally**, not by copying the missing term across. `CheckVerdict.verdict`
    now consumes a `CheckInputs` record — plugin statuses, failing-diagnostic count,
    coverage, scope — and computes the disjunction ONCE. Both transports hand over the
    same record; neither decides anything. A transport that forgets a term no longer
    produces a green, it fails to compile.
  - **Breaking (API):** `CheckVerdict.verdict` and `CheckVerdict.converge` take
    `CheckInputs` instead of positional `hasFailures`/`coverage`/`testScope`.

- fix!: **`Verdict` is now a private record with a smart constructor,
  `Verdict.create`, that REJECTS a `Green` carrying a failing plugin.** `outcome` and
  `plugins` were assembled side by side from independent sources, so nothing forbade
  `{"outcome":"green","plugins":[{"outcome":"fail"}]}` — and the bug above is exactly how
  you produced one. The same move already made for `RunVerdict`: if a state is a
  lie, do not document that it must not be constructed — make it unconstructible.
  `Verdict.read` enforces the same invariant on the way IN, so a hand-edited or
  future-schema file cannot have a green lifted out of it either (it reads `Unreadable`).
  - **Breaking (API):** the `Verdict` record can no longer be built or copy-updated by
    hand; use `Verdict.create`. Fields are exposed as members and read exactly as before.

- fix!: **the IPC status parser fails CLOSED.** It rounded unknowns DOWN to "fine" in four
  places, while `Verdict.read` one file away stated the opposite policy and enforced it:
  *"an unknown state is not a passing state"*. This is a live cross-version hazard —
  `PluginOutcome` gained `Wedged` in this same batch, so "old CLI, new daemon" is a shape
  that exists.
  - an unparseable `status` object → `StatusView.Idle` → quiescent → the plugin was
    **omitted from the verdict entirely**. Now `StatusView.Unreadable`, which is a
    `PluginOutcome.Fail`, and the plugin stays in `plugins[]`.
  - a `"running"` status whose `since` would not parse → `Idle`. This **silently defeated
    all of the wedge detection**, which fires only on `StatusView.Running
    since`. Now `Unreadable`.
  - an unrecognized `lastRun.outcome` tag → `CompletedRun`, i.e. **an unknown run outcome
    defaulted to a PASS**. Now `FailedRun`.
  - `parsePluginStatuses` returned `Map.empty` on a `JsonException` → every plugin
    vanished and a clean ledger still went green. It now returns
    `Result<_, string>`; an unreadable map is not an empty one.
  - **Breaking (API):** `StatusView` has a new `Unreadable of reason` case;
    `parseTaggedStatus` returns `StatusView` (not `StatusView option`);
    `parsePluginStatuses` returns `Result<Map<_,_>, string>`.

- feat!: **`fshw gate` is now `fshw confirm`.**

  **Migration: `fshw gate` → `fshw confirm`.** The old verb is **removed**, not aliased.
  (`gate` was added and never appeared in a *published* package, so this
  only affects anyone tracking `main` or a local pack. The entries below describe the verb
  by the name it actually ships under.)

  `gate` named what the verb *blocks*. So it got built as a bouncer — pass/fail — and the
  most valuable thing it produces was thrown away as a side-effect. The verb's real job is
  to **run the full suite and confirm that `check` told the truth**.

  That reframing matters because running an unfiltered suite next to an impact-filtered
  `check` is a **comparison**, and every disagreement between the two is a **bug in one of
  them**:

  - *failed under `confirm`, never selected by `check`* → the selector **MISSED** a test.
    An impact-analysis bug, not a test bug.
  - *passed under `confirm`, but `check` says red* → a stale red, a flake, or a
    **test-isolation defect**: a test that only passes *with company*, because another
    test sets up the state it depends on. There, `check` is the honest one and the full
    suite is the liar.

  Nobody built that comparison because the name did not suggest there was one to make.
  Reporting it is the next change; this one makes it obvious it is owed.
  - **BREAKING:** `Command.Gate` → `Command.Confirm`; `CheckVerdict.CheckMode.MergeGate` →
    `Confirmation`; `CheckVerdict.gateNeedsFullRun` → `confirmNeedsFullRun`;
    `Verdict.Command.Gate` → `Verdict.Confirm`.
  - **BREAKING (wire):** `.fshw/verdict.json`'s `command` field now reads `"confirm"`
    where it read `"gate"`. A verdict written by an older fshw parses as `check` — but a
    verdict from an older binary is already refused by the `producer.hash` rule, so no
    consumer can act on the downgrade.

- feat!: **`fshw confirm --run-once` — the merge verdict, without a daemon.**
  The verb existed only on the daemon IPC path, and `--run-once` bypasses the daemon
  entirely — which is what CI uses. So **CI could not invoke the very check it is supposed
  to be judged by**, and ran `check --run-once` instead. That looked fine only by accident: a
  CI checkout starts with a COLD impact DB, and a cold DB selects everything. Cache the
  `.fshw` state between runs, restore the DB, or optimise CI at all, and the same green
  would silently start coming from a **subset**, with nothing in the output to say so.
  `confirm --run-once` makes the full-suite scope a checked precondition of the exit code
  instead of a lucky side effect. This repo's own CI (`lint-cmd`) and `mise run ci` now
  run it.
  - **BREAKING:** `Confirm` carries `RunFlag list` (`Confirm of RunFlag list`), so it can
    take `--run-once` like `check` and `format`.

- feat!: **`confirm` RUNS the suite it demands.** `set-scope full` makes
  the next test run unfiltered; it does not make a run **happen**. A verb asked "may I
  merge this?" on a tree whose suite has not run — a fresh CI checkout, or a warm daemon
  whose impact DB says nothing changed — refused for want of evidence while offering no
  way to produce any. That refusal was *correct* and *useless*: **a demand nobody can
  satisfy is one people route around with a shell script**, which is exactly how a
  40-line unverified bash harness ended up making merge decisions on this repo. `confirm`
  now forces a full run (`run-tests`, unfiltered) when the settled scope is not already
  full-suite, then re-reads what that run actually covered and judges *that*. It is a
  **backstop, not the mechanism** — a cold daemon's scan already provokes the unfiltered
  run, so the common case still pays for exactly one suite (`CheckVerdict.confirmNeedsFullRun`).
  - **BREAKING:** `IpcOutput.pollAndRender` takes a new `forceFullRun: unit -> unit` seam
    before `triggerScan`.
  - **KNOWN LIMITATION — the forced run is defeated by a warm task cache.** The force
    makes a run *happen*; it does not make that run *execute tests*. On an unchanged
    tree whose previous result is still in `.fshw/cache/`, `test-prune` REPLAYS the
    cached result (`… (selected: no) (cached)`) instead of running. A replay writes no
    CTRF reports for the new `runId`, so the verdict's scope reads `NoTestsRun` and
    `confirm` exits **3**. It fails in the SAFE direction — it refuses rather than
    inventing a green — but the practical consequence is that a second `confirm` on an
    unchanged tree cannot go green until the cache is cleared (`mise run cache-clear`,
    i.e. `rm -rf .fshw/cache`). Reproduced deterministically: cold cache → exit 0
    (tests ran, full suite); immediately re-run on the byte-identical tree → exit 3,
    every plugin `(cached)`. **CI does not hit this**, because a CI checkout starts
    cold — which is precisely the accident this entry warns about elsewhere, in the
    other direction. So `confirm` does not yet run the suite it demands in every case,
    and this entry's headline is true only of a cold cache.

- fix: **`--run-once` now publishes `.fshw/verdict.json`.** It never did
  — so `fshw verdict` after a CI run reported "no verdict on disk": the machine-readable
  answer was missing from the one place a machine was reading. The run-once path also
  never computed a `CheckOutcome` at all; it counted failing diagnostics and returned
  0/1, silently skipping the completeness check (exit 2) and the scope check (exit 3)
  that the daemon path had enforced. It now shares the daemon path's
  verdict, convergence, verdict file, and exit codes — `RunOnceCheck` differs from the
  daemon only in its transport (`PluginHost.RunCommand` in-process instead of a socket).
  **`check --run-once` can therefore now exit 2** where it previously exited 0, if the
  scan left files unchecked.

- fix: **`fshw verdict` no longer claims "a DIFFERENT tree" when the tree is identical.**
  `Report.Stale` carries a *reason* — it says which provenance link broke, a different tree
  **or** a different fshw binary — but the renderer printed that whole sentence under a
  `current tree` label (a paragraph where a hash belongs) and asserted a tree mismatch
  regardless. A stale *binary* over an unchanged tree now says so.

- **Note on "full suite":** `confirm` asserts that every test project **`.fshw.json` knows
  about** ran unfiltered — today, `FsHotWatch.Tests` alone. `FsHotWatch.IntegrationTests`
  is in the solution but not in `.fshw.json`, so `confirm` does not run it.
  `confirm` does **not** claim to run every test in the solution.

- feat!: **fshw self-heals a stale or wedged daemon instead of handing you a ritual.**
  Before running work, the CLI compares the running daemon's recorded
  binary identity against its own. A different binary — or a daemon that recorded **no**
  identity, i.e. any build predating the handshake — is stopped, replaced, and the
  command continues. It says which it found (`The running daemon was started from a
  different fshw binary (0.9.0) — restarting it with this one...`) and then just works.
  - **A HEALTHY daemon is never restarted.** Restart happens only on a genuine identity
    mismatch, a genuine wedge, or a `.fshw.json` change — the warm FCS cache is the
    entire point of the daemon.
  - **BREAKING:** `decideDaemonAction` is replaced by `decideRunningDaemonAction`, which
    takes an `IdentityVerdict` and returns a `RunningDaemonAction`. The not-running case
    is no longer representable: there is no decision to encode.
  - `computeConfigHashWith` no longer takes an exe path. It hashes `.fshw.json` and
    nothing else. It used to smuggle the binary in as `Environment.ProcessPath`'s mtime,
    which for a `dotnet`-hosted invocation tracked the **dotnet muxer**, not the fshw
    dll — and could not have caught a same-mtime repack anyway. Binary drift is the
    identity handshake's job now; the two signals are honest and separate.

- feat: **a corrupted IPC reply restarts the daemon and retries — automatically.**
  The `OutOfMemoryException` whose own code comment conceded it *"is
  misleading because the machine isn't actually out of memory"* used to tell the human to
  run `fshw stop` then `fshw start`. If that is the correct recovery, the tool performs
  it. The retry happens exactly once, and only for the corrupted-pipe family (`OOM` /
  `Overflow`) — a timeout does not restart a daemon that is merely busy.

- feat: **an incomplete plugin is NEVER rendered `✓`**. A plugin running
  past the wedge bound renders `⚠ analyzers  WEDGED: started 11:38:39, no completion in
  12m` — in compact, verbose, and agent mode (a new `wedged` token, which steers `next:`
  to `status`). A `Completed` status carrying no run record can no longer render as a bare
  `✓` either: it warns, in words. And the `elapsed:` line is now **always** printed —
  its *absence* was the home-made wedge detector the operator had to invent, and a tool
  must never require its user to detect a fault by noticing what isn't printed.

- feat: `fshw status` **names a stale-binary daemon** rather than presenting its output as
  current, and prints what the daemon did if it restarted itself over a wedge:
  `⚠ daemon was wedged on 'analyzers' ... — restarted it`.

- fix: **a `daemon.pid` whose process is dead is cleaned up on the next command.**
  Unknowns lean ALIVE (a missing, unparseable, or unreadable pidfile is never deleted),
  so a live daemon's pidfile is never eaten out from under `fshw stop`.

- fix!: **a missing number is not zero.** The verdict READER defaulted a
  missing `elapsedMs` to `0L` and every missing suite count to `0` — which is the
  unfinished-run signature (`started:` with no `elapsed:`) rebuilt inside the very file
  that exists to prevent it, and worse: `total: 0, failed: 0` conjured from a truncated
  file reads as *"this suite ran cleanly"*. A vacuous green out of thin air.
  - `PluginVerdict.ElapsedMs` is now `int64 option` — `0` is a MEASUREMENT
    ("instantaneous"); absence is the absence of one, and the two must be distinguishable.
    The WRITER had the same bug (no `LastRun` → `0L`); it now writes `null`.
  - A suite entry whose counts cannot be read makes the whole verdict **`Unreadable`**,
    exactly as a missing `treeHash` does. Fail closed, or do not bother having a verdict.
  - These cases cannot arise from our own writer — which is precisely why they needed
    pinning. They arise from the files a verdict exists to SURVIVE.

- feat!: **the verdict is content-addressed to its PRODUCER as well as its subject.**
  `treeHash` says WHAT the claim is about; `producer` says WHO made it —
  a SHA-256 of the fshw binary. Without it a stale daemon writes a verdict for an
  UNCHANGED tree, the `treeHash` matches, and the verdict reads as current: the
  provenance chain had a hole in the middle. `fshw verdict` now exits 4 (STALE) for a
  verdict produced by a binary it is not running, however well the tree matches. A
  verdict that cannot say who made it has not established provenance and does not apply.
  (The daemon-handshake half of this argument is; both should share one
  `ContentHash` policy — they now can.)

- fix!: **"no tests ran" can no longer be green — in EITHER mode.**
  `NoTestsRun` does not mean "impact analysis selected nothing this time"; it means the
  daemon holds NO TEST EVIDENCE AT ALL ("0 passed, 0 failed in 0 projects"). A `check`
  that went green on that was the vacuous green in its purest form — observed in the wild
  twice on the day this was written. It is not a scope question ("did we test enough?")
  but an evidence question ("did we test AT ALL?"), so unlike `ImpactFiltered` it is now
  refused in the inner loop too. The inner loop may test LESS; it may not test NOTHING
  and call it green.

- feat!: **the verdict DECLARES which reports are its own.** It carries
  the `runId`, and the suites are the files in that run's directory
  (`.fshw/test-runs/<runId>/`) — membership stated, never inferred from mtimes. Per-suite
  `total/passed/failed/skipped` are carried **INLINE**, so a number never depends on a
  second file still being readable. And the steering hint never prints a path for a file
  that was not written: when nothing ran it says so, in words.

- feat!: **the verdict is a FILE, content-addressed to the tree it verified.** (ADR-013) Every `check` and `confirm` now publishes `.fshw/verdict.json` — written
  atomically (temp + rename, so a partial read is impossible), carrying the outcome,
  the scope, per-plugin results, pointers to THIS run's CTRF reports, and a `treeHash`.
  Published on every terminal path, including a failing `confirm`, a wedged plugin and a
  daemon that dies mid-run — those are exactly the moments the human-readable output is
  least sufficient and the temptation to scrape it is highest.
  - **The consumer's rule is total:** read the file; if `treeHash` ≠ hash(current tree),
    **the verdict does not apply.** Never reuse it. A green from a different tree is
    still a green — so stale is now DETECTABLE, not merely avoidable.
  - The exit code and the file's `outcome` are two renderings of ONE `CheckOutcome`.
    One truth, two surfaces — never a human surface and an agent surface that can
    disagree. There is deliberately **no "agent mode" that changes what a check means**:
    presentation may adapt to the caller; semantics may not.
  - **BREAKING:** `IpcOutput.pollAndRender` takes `repoRoot` and the config's exclude
    patterns (it now publishes the verdict).

- feat: **`fshw verdict`** — read the last verdict and report whether it still applies to
  the tree on disk. Contacts no daemon, triggers no run: **reading cannot perturb.** (The
  `test-rerun` calls an orchestrator made *because the verdict looked untrustworthy* were
  themselves what corrupted the daemon's busy accounting — the act of measuring created
  the defect being measured) stdout is a JSON envelope that always states
  `applies`, so a stale green can never be mistaken for a current one. Exits 0/1/2/3 as
  the verdict itself, plus **4** (STALE) and **5** (no usable verdict).

- feat: **the output points at the machine-readable results.** In non-TTY
  output — that is when a machine is reading — `check`, `confirm` and `status` print the
  verdict path and the ACTUAL CTRF paths for THIS run, and an impact-scoped `check` says
  so and names `fshw confirm`. Real paths, not a generic pointer: a hint that makes you go
  and find the file is a hint you will ignore. The CTRF reports already existed; nothing
  ever told the reader where to look, and an orchestrator spent two days grepping
  `total:` and `elapsed:` out of a progress display built for a human.

- fix!: **`fshw confirm` could never go green.** `readTestScope` and
  `requestFullSuiteScope` called `RunCommand` with the PLUGIN name (`test-prune`) in the
  command slot and the real command name stuffed into the args. The host looked up a
  command called `test-prune`, found none, and returned the unknown-command sentinel —
  which `parseTestScope` correctly, and silently, read as `ScopeUnknown`, which `confirm`
  correctly, and silently, treats as "not full-suite". So it exited 3 ("unearned
  scope") on every repo, forever, **including one whose entire suite had just run
  unfiltered**. (`set-scope`'s payload was not valid JSON either, so even a routed call
  would have set IMPACT.) It failed in the safe direction, which is why nothing caught
  it: a check that always refuses is never wrong — it is merely useless, and the
  workaround for a useless check is a bash harness making merge decisions. An
  unknown-command reply is now WARNED about rather than folded silently into
  `ScopeUnknown`; safe-and-mute is how a broken check stays broken for its whole life.

- fix!: **`test-rerun` can no longer exit 0 without running.** A `busy`
  reply — the force-run produced no result within its budget — now exits NON-ZERO. It
  stays distinct from "Tests failed" (nothing is known to be broken), but `test-rerun` is
  the "prove it ran" verb and an exit 0 with no run is a vacuous green.

- fix: the CLI has its own verdict-free `StatusView`, and the wire no longer duplicates
  the verdict on the status payload. The summary + elapsed travel only in
  `lastRun` — the one channel every renderer already read — so the CLI never has to
  fabricate a `RunVerdict` from untrusted input, and the two copies cannot disagree.
  The status parse stays TOTAL: a plugin can never drop out of the status map.

- feat!: **new `fshw confirm` verb — runs the FULL test suite and refuses a green verdict
  from anything less.** `fshw check` remains the inner dev loop and keeps impact
  filtering, which is what filtering is genuinely good for.
  `fshw confirm` runs the same checks (build, format, lint, analyzers, coverage) but puts
  the daemon in full-suite scope BEFORE it triggers its scan — so the test run the
  scan provokes is already unfiltered, and `confirm` never pays for two runs.

  The enforcement is in the TYPE, not in a docs note: `CheckVerdict.verdict` now takes
  a `CheckMode` (`InnerLoop` | `Confirmation`) and a `TestScope` (what the run actually
  covered), and `Confirmation` has **no branch that reaches `Clean` without a
  `FullSuite`** scope. An impact-filtered run, a run that executed no tests, and a
  scope the daemon could not report (old daemon, no test-prune plugin, transport
  fault) all land on the new `CheckOutcome.UnearnedScope` — **exit 3**, distinct from
  failure (1) and incompleteness (2), because "there is no verdict" is a different
  event from "a problem was found", and an autonomous caller must be able to tell
  them apart. Failing closed on an unknown scope is the safe direction by
  construction: `confirm` goes green only on a scope it positively established.

  Why enforce it structurally at all: "remember to also run an unfiltered `test-rerun`
  before merging" is exactly the discipline that has already failed. A check that
  depends on someone remembering confirms nothing.

- fix!: **the `beforeRun` hook ran with an INFINITE timeout** — the single most
  dangerous spawn in the daemon. It executes INSIDE the `RunExclusive "tests"`
  slot, and a real one is a multi-command shell chain including a network
  `dotnet restore`. A hook that hung — or, worse, one that EXITED while a
  grandchild (an MSBuild node, a Playwright driver) still held the inherited
  stdout pipe, which the old unbounded success-path drain waited on forever —
  held the tests slot for good: the plugin stayed `Running`, every later `check`
  burned its full 60-min deadline, and only a daemon restart recovered. Hooks are
  now bounded by the same `timeoutSec` default (600s) every other spawn uses, and
  a hung hook TIMES OUT into a legible failure.
- fix: the format preprocessor is now registered with the configured `timeoutSec`
  (see FsHotWatch.Fantomas) — an unbounded Fantomas run inside the change agent
  could silently stop the daemon from ever processing another file change.
- **BREAKING:** `"cache": "file"` / `"jj"` in `.fshw.json` is rejected with a loud
  warning and runs with no check cache (which is what it already did — the on-disk
  FCS check cache could never produce a hit; see FsHotWatch core).
  `CacheBackendConfig.FileBackend` and `detectDefaultCacheBackend` are gone.

- fix!: `check` surfaces a wedged plugin instead of hanging forever. When the
  daemon's new hard verdict deadline fires, the CLI recognises it
  (`IpcOutput.isVerdictWaitTimeout`) and fails with a diagnostic exit 2 naming
  the stuck plugin, its elapsed time, and the recovery path (inspect
  `logs/daemon.log`, `fshw stop`, or raise `FSHW_VERDICT_DEADLINE_SEC`).
  Previously an unbounded wait meant `check` never returned at all.
- fix: `fshw init` no longer hangs on a devenv/nix repo. `discoverProjects`
  walked from the REPO ROOT with `SearchOption.AllDirectories`, which follows
  `.devenv/profile` into the `/nix/store` symlink cycle. It now uses `SafeWalk`.
  The injectable enumerator seam drops its vestigial `SearchOption` parameter
  (recursion is now always safe AND always recursive) — a source-breaking change
  for anyone calling `discoverProjects` with an injected enumerator.
- chore: bundles the core + TestPrune fixes above (symlink-safe walks,
  bounded verdict wait).

## 0.14.0-alpha.3 - 2026-07-11

- chore(deps): bundle TestPrune.Falco 2.0.4 + TestPrune.Core 5.0.0 —
  function-scoped route edges. Each route's tests now link to that route's
  handler function, so a one-function change to a multi-route Falco handler no
  longer over-selects every route's browser tests.

## 0.14.0-alpha.2 - 2026-07-08

- chore: rebuild to bundle updated dependencies

## 0.14.0-alpha.1 - 2026-07-06

- chore: rebuild to bundle updated dependencies

## 0.13.0-alpha.1 - 2026-07-05

- chore: rebuild to bundle updated dependencies

## 0.12.0-alpha.1 - 2026-07-03

- fix: `fshw check` no longer misreports a daemon-startup race as failures. A
  check issued right after a daemon (re)start used to fire its first RPC while
  the daemon was still cold-scanning (analyzer load starving the pipe acceptor)
  or briefly between pipe endpoints during a stop→start; the `ConnectAsync`
  timeout / connection-loss surfaced as **exit 1** ("failures found"), poisoning
  an autonomous loop's verdict. A readiness gate now probes the daemon with a
  lightweight RPC and RETRIES transient connect faults (with a visible progress
  line) against a startup deadline distinct from the per-RPC connect timeout. A
  genuine connect failure — daemon absent, crashed during startup (detected via
  the pidfile, so it fails fast instead of spinning), or never responsive — now
  exits **2** (un-completable) with a pointer to `logs/daemon.log`, **never**
  exit 1. (`isTransientConnectFault` / `waitForDaemonReadyWith` /
  `withCheckIpc`)
- feat: `fshw test-rerun --wait-sec <seconds>` sets how long to wait for an
  in-flight background test run to release the slot before reporting `busy`
  (default **600**, up from a fixed 120 s). A long `tests.beforeRun` chain (90 s+)
  held by a prior run no longer defeats an explicit rerun before it can execute.

## 0.11.0-alpha.1 - 2026-07-03

- fix: a failing `beforeRun`/hook now includes the command's captured
  stdout/stderr in the raised error (previously only the command string). A
  preflight failure propagates through TestPrune's `Aborted` lifecycle into the
  plugin's `Failed` status, so this is what makes `fshw check` / `fshw errors`
  show **why** the preflight failed, not just that it did.

## 0.10.0-alpha.1 - 2026-07-03

- chore: rebuild to bundle updated dependencies

## 0.9.0-alpha.1 - 2026-07-03

- fix: a daemon shutdown/transport teardown during `check`'s settle wait now exits **2** with a clear "daemon shut down mid-wait" diagnostic instead of crashing with an opaque connection-loss error (`IpcOutput.isDaemonShutdownDuringWait`).

## 0.8.0-alpha.41 - 2026-07-02

- feat: the report-producing plugins (**analyzers** and **lint**) now skip compile items that resolve **outside the repo root** by default — NuGet-injected `_content` source (e.g. xunit.v3's `DefaultRunnerReporters.fs`) or files above/beside the repo. Such third-party source is compiled in but not yours to lint (was a latent analyzer-crash surface —). Opt back in with `"includeOutsideRepo": true` in `.fshw.json`. (`obj/`+`bin/` are always skipped independently.)

## 0.8.0-alpha.40 - 2026-06-30

- fix(testprune): the bundled test gate now defers on artifact **freshness** as
  well as presence — a present-but-**stale** test binary is deferred as "waiting
  on build" instead of being run with `--no-build`, so it can't report a passing
  verdict against code that no longer matches the sources (see FsHotWatch.TestPrune
  / ADR-008).
- refactor(build): the bundled build plugin's single-case `BuildPhase` union is
  flattened into `BuildState` — no behavioural change (see FsHotWatch.Build).

## 0.8.0-alpha.39 - 2026-06-24

- fix(build): a test-file-only edit no longer goes green against a **stale test binary** — the build plugin now runs a real build (re-emitting the DLL) instead of trusting the FCS `BatchChecked` type-check signal, so `--no-build` test runs can't execute an out-of-date assembly (see FsHotWatch.Build / ADR-012).
- chore(deps): bump `Microsoft.Data.Sqlite` 10.0.9; pin `SQLitePCLRaw.lib.e_sqlite3` 3.50.3 (clears NU1903 / GHSA-2m69-gcr7-jv3q, High).

## 0.8.0-alpha.38 - 2026-06-19

- feat: `.fshw.json` test projects accept a `reportVerificationFormat` field
  (`auto` | `ctrf` | `off`) controlling how the test verdict's structured report
  is obtained (default `auto`). See the README config reference.

## 0.8.0-alpha.37 - 2026-06-17

- chore: rebuild to bundle updated dependencies

## 0.8.0-alpha.36 - 2026-06-17

- chore: rebuild to bundle updated dependencies

## 0.8.0-alpha.35 - 2026-06-17

- fix: configured-but-not-running analyzers now turn the gate RED instead of
  passing silently, PER PATH. Every `.fshw.json` `analyzers.paths` entry must
  contribute ≥1 analyzer; if ANY configured path loads zero — the path is
  missing (e.g. a bin dir built in the wrong configuration, the actual CI bug)
  or present-but-empty — `fshw check --run-once` exits non-zero with `config
  error: Analyzer path(s) loaded 0 analyzers (missing/empty or built in the
  wrong configuration): <path> — check .fshw.json analyzers.paths vs the build
  config`, naming the offending path(s). This catches the partial silent-skip
  the earlier aggregate (total==0) guard missed: a multi-path config where some
  paths load and one quietly loads nothing now goes RED. Linters/analyzers are
  treated like test failures: configured-but-not-running is never a silent pass.

## 0.8.0-alpha.34 - 2026-06-16

- feat: `fshw` re-runs a project's dependent tests when its dependency
  fingerprint changes — a NuGet/`PackageReference` bump, or a referenced project
  rebuilt against a changed dependency — even when no F# symbol moved. Bundles
  the updated FsHotWatch.TestPrune + TestPrune.Core 4.3.0 (`ProjectFanout`).
- fix: a failing test's NAME is now surfaced in `fshw`'s console output, not
  just the saved `.fshw/test-runs` log — so a CI red is diagnosable from the
  console alone instead of collapsing to `failed: 1`. Bundles the
  FsHotWatch.TestPrune observability fix.

## 0.8.0-alpha.33 - 2026-06-16

- fix: a directly-edited test now re-selects itself. Bundles TestPrune.Core
  4.2.3, so `fshw` re-runs a test you just edited instead of skipping it as
  unaffected and leaving a prior failure pinned red (FsHotWatch ISSUE B).

## 0.8.0-alpha.32 - 2026-06-15

- fix: `dotnet fshw check` no longer reports a false green before the test-prune verdict
  lands. The CLI gate now blocks on the daemon's `WaitForComplete` (which waits for every
  triggered plugin run to reach a real terminal verdict) instead of an Idle-tolerant
  scan-settle — closing a race where `check` could exit 0 "No errors" while the
  affected-tests run was still about to launch.

## 0.8.0-alpha.31 - 2026-06-15

- feat: configurable FSEvents watch latency via the new `.fshw.json` `fsEventsLatencyMs`
  key (default 250ms, replacing a hardcoded 50ms). Higher values let the kernel coalesce
  more file-change events per callback, cutting fseventsd dispatch load on busy trees, at
  the cost of slightly higher change-to-rebuild latency.

## 0.8.0-alpha.30 - 2026-06-12

- chore: refresh bundled dependencies — CommandTree 0.6.3, TestPrune.Core 4.2.2,
  TestPrune.Falco 2.0.2 — and rebundle the updated FsHotWatch core plugins.

## 0.8.0-alpha.29 - 2026-06-11

- fix: `test-rerun --filter-class` / `--filter-trait` force-executes the matched
  tests instead of returning an instant non-result. Two changes: (1) when a
  background test run holds the test slot, `run-tests` now WAITS (bounded) for it
  to finish and then runs — rather than bailing instantly with "tests already
  running" (no run, no log); if a run is still in progress after the wait it
  reports a DISTINCT `busy` status (exit 0, retry), never a generic verdict.
  (2) a filtered run that matched NO test anywhere is rendered distinctly as
  `⏭ No tests matched the filter` (exit 0), instead of a misleading `✓ Tests
  passed` that looks like a real green run — so you can tell the filter selected
  nothing. The cache was never consulted on this path, so a stale verdict could
  not have been replayed; the instant non-result was the in-flight-slot guard.

## 0.8.0-alpha.28 - 2026-06-11

- chore: rebuild to bundle updated dependencies

## 0.8.0-alpha.27 - 2026-06-10

- chore: rebuild to bundle updated dependencies

## 0.8.0-alpha.26 - 2026-06-10

- chore: rebuild to bundle updated dependencies

## 0.8.0-alpha.25 - 2026-06-09

- chore: rebuild to bundle updated dependencies

Note: CLI versions release together with the core package under the `core-v` tag (no separate `cli-v` tag prefix).

## 0.8.0-alpha.24 - 2026-06-08

- **breaking:** retired the `build`, `test`, `lint`, `analyze`, `format-check`, and `errors`
  subcommands, collapsing the CLI to two verbs that matter: **`check`** (the gate — runs every
  plugin, waits for genuine completion, and exits non-zero on failures or unconfirmed
  completeness) and **`status`** (the observer — reports the daemon's current state without
  triggering a run). Replacements: `fshw build`/`test`/`lint`/`analyze`/`format-check`/`errors`
  → `fshw check`; inspect one plugin with `fshw status <plugin>`; re-fire one with
  `fshw rerun <plugin>`. `check`'s converge-then-verdict completeness/exit-code semantics are
  unchanged — this is purely a surface collapse.

## 0.8.0-alpha.23 - 2026-06-07

- fix: `fshw dead-code`'s schema-compatibility probe now sources its expected version
  from TestPrune.Core's public `Database.SchemaVersion` (4.2.1) instead of a hardcoded
  copy — the probe moves in lockstep with the bundled Core, so a future schema bump
  can no longer silently invert the wipe-protection.

## 0.8.0-alpha.22 - 2026-06-07

- fix: a CLI invoked as 'dotnet <local-dll>' now spawns that same DLL as the daemon instead of silently launching the pinned 'dotnet tool run fshw' — local daemon builds dogfood correctly

## 0.8.0-alpha.21 - 2026-06-06

- feat: `fshw dead-code` — runs TestPrune's unreachable-symbol analysis against the daemon's .fshw/test-impact.db (same semantics as the standalone test-prune CLI: --entry/--include-tests/--verbose), no DB copying needed.

## 0.8.0-alpha.20 - 2026-06-05

- chore: bundle FsHotWatch.TestPrune 0.7.0-alpha.19 (clears the FCS check-cache after a
  schema-bump DB recreate, so the symbol graph re-indexes fully instead of staying
  partial). No CLI behavior change; republished so the bundled tool ships the fix.

## 0.8.0-alpha.19 - 2026-06-04

- chore: republish to bundle FsHotWatch.TestPrune 0.7.0-alpha.18 (cold-start coverage
  clobber fix) so `dotnet fshw` carries it. No CLI-facing changes.

## 0.8.0-alpha.18 - 2026-06-04

- chore: republish to bundle the DB-backed coverage plugins (FsHotWatch.TestPrune
  0.7.0-alpha.17, FsHotWatch.Coverage 0.7.0-alpha.11) so `dotnet fshw` carries
  TestPrune-native single-source coverage. No CLI-facing changes.

## 0.8.0-alpha.17 - 2026-06-03

- chore: bump CommandTree 0.6.1 → 0.6.2 — picks up the revision-stamping target fix, so building `fshw` outside a VCS repo (e.g. a `.git`-less jj sub-workspace) no longer emits `MSB3073` warnings.

## 0.8.0-alpha.16 - 2026-06-02

- feat: strict CLI parsing (CommandTree 0.6.1) — invalid input (unknown flags/commands) now fails hard with a clear error, the nearest subcommand's help, and a non-zero exit, uniformly and even outside a jj/git repo (previously masked by the repo-root check). Unknown top-level commands are still forwarded to the daemon for plugin resolution and only fail hard when genuinely unrecognized.

## 0.8.0-alpha.15 - 2026-05-28

- chore: bump CommandTree 0.5.0 → 0.5.1.

## 0.8.0-alpha.14 - 2026-05-26

### Added

- `fshw test-rerun [--filter-class <pattern>] [--filter-trait <name=value>]` command. Routes through the existing `run-tests` IPC with the filter passed to the xUnit v3 standalone runner. Lets callers slice a test run for investigation (single class, single trait) without bypassing the daemon — preserving the analyzer/lint/format/coverage hooks. Daemon-only.

  Filter flags deliberately do NOT live on `fshw test`. The forward-progress `test` verb runs everything downstream of a change via test-prune's impact analysis; letting it filter would silently weaken that guarantee. Slicing belongs on the explicit investigation verb.

## 0.8.0-alpha.13 - 2026-05-04

- chore: release together with core 0.8.0-alpha.13

## 0.8.0-alpha.12 - 2026-04-29

### Added

- Run-once output now warns when a `FileCommand` plugin's input files have been modified after the plugin's last successful run. Defense-in-depth against stale cached output. New helpers in `FsHotWatch.Cli.RunOnceOutput`: `PluginRunInfo`, `detectStalePluginInputs`, `formatStalenessWarning`.

### Removed

- **`FsHotWatch.Cli.DaemonConfig.canonicalDllPath`** and **`stalenessCheck`/`dirtyTracker` registrations.** With BuildPlugin owning post-build verification, DaemonConfig no longer constructs the dirty-bit handoff or the mtime-probe closure. The canonical DLL path now lives on `IProjectGraphReader.GetCanonicalDllPath` in the core lib so it can be unit-tested against the graph directly.

### Fixed

- TestPrune staleness check no longer false-positives when an orphaned TFM directory is left in `bin/` after a `<TargetFramework>` bump. The check now parses the .fsproj and probes the canonical `bin/Debug/<TFM>/<projectName>.dll` instead of recursively globbing every `bin/**/<projectName>.dll` and taking the max mtime (which surfaces stale `bin/Debug/net9.0/` entries even when the current `bin/Debug/net10.0/` DLL is fresh).

### Changed

- **BREAKING — naming normalized to `fshw`:**
  - **CLI command** is now `fshw` (was `fs-hot-watch`). The `ToolCommandName` in the package and the pipe-name prefix both use `fshw`.
  - **Config file** is now `.fshw.json` (was `.fs-hot-watch.json`). Existing repos must rename.
  - **State directory** is now `.fshw/` (was `.fs-hot-watch/`). The pid, lock, and config-hash files live alongside the existing `cache/`, `errors/`, `logs/`, `test-runs/`, and `test-impact.db` — one directory for everything fshw writes. Existing daemons must be stopped and the legacy `.fs-hot-watch/` directory deleted.
- `mise check`'s coverage step now auto-corrects thresholds: tries `coverageratchet ratchet`, falls back to `loosen` when coverage drifted below threshold. Other tool exit codes (crash/OOM/killed) propagate so the threshold file is not silently rewritten on tool malfunction.

### Removed

- **BREAKING:** `scan --force` flag removed. The flag had been a no-op since the jj scan-guard was deleted; the IPC `Scan` method, `ScanFlag` DU, and CLI `--force` argument are gone.

## 0.8.0-alpha.11 - 2026-04-26

### Added

- `unwrapIpcException` — peels `AggregateException` wrappers so the CLI surfaces the underlying OOM / Timeout / pipe-corruption exception instead of "One or more errors occurred."

## 0.8.0-alpha.10 - 2026-04-25

### Added
- `fs-hot-watch config check` — validates `.fs-hot-watch.json` without starting the daemon. Exits `0` on valid config, `2` on parse/validation error. Intended for editor integration and CI.

### Changed
- **BREAKING (behavioral):** `.fs-hot-watch.json` parse and validation errors now abort startup with exit code `2` and a message naming the offending field. Previously, any parse failure was logged and the daemon silently ran with defaults. `fileCommands` validation failures (missing `pattern`/`afterTests`, `afterTests` without `name`) surface through the same exit-code-2 path.
- While the daemon is running, any write to `.fs-hot-watch.json` now stops it cleanly and logs the reason (`config changed, stopping (restart to apply)` for valid edits, `config invalid, stopping: <error>` for parse failures). Restart the daemon to pick up the new config. No hot-reload.

## 0.8.0-alpha.9 - 2026-04-23

### Added
- `--agent` / `-a` global flag: parseable, token-minimal output for AI coding agents. Emits a one-line banner, `name: state [summary="..."]` per non-idle plugin, and a state-aware `next:` hint (e.g. `next: fs-hot-watch --agent build` when the build fails). States: `ok | fail | warn | running`. No ANSI, idle plugins omitted. Diagnostic output (`errors --agent`) uses the format `<plugin>:<file>:<line>:<col>: <severity> <message>`.

### Removed
- **BREAKING:** `coverage` config block no longer accepted. Coverage enforcement now flows through `fileCommands` with `afterTests`, invoking an external CLI (e.g. `coverageratchet`).
- `FsHotWatch.Coverage` project dependency (retired).
- `runOnStart` field on `fileCommands` entries (see FsHotWatch.FileCommand CHANGELOG).

### Changed
- **BREAKING:** `--compact` / `-q` is now a global flag, not a per-command flag. Invocation changes from `fs-hot-watch check -q` to `fs-hot-watch -q check`. Matches the placement of other global flags (`--verbose`, `--agent`). Accepted on every subcommand, including `status` and `errors`, which previously didn't support it.
- `fileCommands` entries accept `name` (string) and `afterTests` (`true` or string list) fields. An entry must set at least one of `pattern` / `afterTests`; entries with `afterTests` must have an explicit `name`.
- Coverage output directory is now configured via `tests.coverageDir` (default `"coverage"`). Previously lived on the removed top-level `coverage.directory`. Per-project opt-out via `tests.projects[].coverage = false` unchanged.

- chore: bump upstream tool versions

## 0.8.0-alpha.8 (2026-04-22)

### Added

- `errors --wait [--timeout <seconds>]` — block until every tracked plugin reaches a terminal state before printing diagnostics. Timeout is enforced server-side by the daemon's `waitForAllTerminal` loop, so timeout messages include the list of plugins still running. Exit codes: `0` clean, `1` failures, `2` timeout or invalid flag combination (e.g. `--timeout` without `--wait`). Default timeout 600s.

### Fixed

- `start` is now a singleton per repo, enforced by an OS-level exclusive file lock on `.fs-hot-watch/daemon.lock` held for the daemon's lifetime. Two concurrent `start` invocations cannot both acquire the lock, so duplication is impossible rather than just unlikely. The second invocation exits `0` with `Daemon already running at pipe <name> (pid <n>)`. Previously, repeated `start` invocations could race past the probe-based guard and accumulate concurrent daemons serving stale results.
- `stop` drains running daemons until `IsRunning` returns `false` on two consecutive probes (bounded by a 30 s overall timeout), reporting the count stopped (or `No daemon running` if none). The fixed 10-attempt cap used previously could leave orphans when more duplicates had accumulated, and the fixed single-probe termination could misreport "No daemon running" while the OS was still tearing down the last pipe endpoint.

## 0.8.0-alpha.3 (2026-04-18)

### Added

- `exclude` config field in `.fs-hot-watch.json` — array of gitignore-style glob patterns to exclude entire project trees from discovery (e.g. `["vendor/"]`)
- Pass `config.Exclude` to `Daemon.create` for project-level exclusion

---

## 0.5.0-alpha.1 (2026-04-12)

### Added

- Filter Info/Hint diagnostics from CLI output — only Error and Warning shown in both daemon and run-once modes

### Changed

- `DiagnosticEntry.Severity` typed as `DiagnosticSeverity` DU instead of string in `IpcOutput`
- `startFreshDaemon` startup poll deadline now configurable via `startupTimeoutSeconds` parameter (default: 30s)
- Process launch in `startFreshDaemon` injectable via `IpcOps.LaunchDaemon` for testing
- Bump `CommandTree` 0.3.5 → 0.4.0, `TestPrune.Falco` 1.0.1 → 1.0.2
- Deduplicate `DisplayStatus` type — reuse `PluginStatus` from core `Events` module
- Deduplicate `formatStatusLine`/error formatting — reuse `RunOnceOutput.formatStepResult` and `RunOnceOutput.formatErrors`
- File/process operations injectable via `FileOps`/`ProcessOps` records for testability

### Fixed

- `renderIpcResult` crash (`InvalidOperationException`) on JSON containing array values (e.g. test results with `projects` array)
- Guard `statusMap` fallback against non-string JSON values

---

## 0.3.0-alpha.1 (2026-04-08)

### Bug fixes

- **Breaking:** `run-once` positional subcommand replaced by `--run-once` flag (e.g. `check --run-once`, `build --run-once`) — uses CommandTree flag list support
- Fix `build --run-once` not running the build plugin — `stripConfig` was discarding the build config; it is now restored
- Fix `format-check` (run-once and daemon mode) always reporting "No errors" — was querying plugin errors under name `"format"` instead of `"format-check"`
- Fix `check` (daemon mode) hanging forever when a `file-cmd-*` plugin stayed Idle — Idle is now treated as terminal in `pollAndRender`
- Fix daemon auto-start when running as a `dotnet` local tool — `computeLaunchCommand` now detects the dotnet binary and constructs `dotnet tool run fs-hot-watch`

### Improvements

- Extract `isRunOnce` helper and `withDaemon` guard in `executeCommand` to remove repetition
- Fix `format` (daemon mode) to pass result through `renderIpcResult` consistently with other commands
- Avoid redundant `IsRunning` probe at end of `startFreshDaemon` polling loop

### Infrastructure / CI

- CLI moved under core's shared tag in `semantic-tagger.json` — no longer versioned separately
- Bump internal tooling: `coverageratchet` 0.10.0-alpha.1, `syncdocs` 0.10.0-alpha.1, `fssemantictagger` 0.10.0-alpha.1, `fsprojlint` 0.7.0-alpha.1
- Bump `CommandTree` 0.3.3 → 0.3.5 (flag list support)

---

## 0.2.0-alpha.1 (2026-04-07)

First release of CLI under the shared release cycle (previously first released as 0.1.0-alpha.1 in the 0.2.0-alpha.1 monorepo release).

- Add MIT license; add SourceLink; enable `TreatWarningsAsErrors`; replace bespoke scripts with shared NuGet tools and reusable CI workflows
- Add `--version` flag
- Bump `CommandTree` 0.3.2 → 0.3.3
- Bump `TestPrune.Falco` 0.1.0-beta.1 → 1.0.1

---

## 0.1.0-alpha.3 (2026-04-02)

CLI completely rewritten.

- **Breaking:** CLI completely rewritten to use `CommandTree` library — hand-written `parseCommand` removed
- **Breaking:** CLI output changed from JSON on stdout to colored text on stderr — update any scripts parsing CLI output
- **Breaking:** `AnalyzeCheck` command renamed to `Analyze`
- **Breaking:** `ScanStatus` removed as standalone command — integrated into `Scan`
- **Breaking:** `PluginCommand` removed from Command DU — unknown commands handled via error path
- Add `--no-warn-fail` global flag — warnings don't cause non-zero exit codes
- Add `IpcOutput` module for parsing and colored rendering of IPC responses
- Add `pollAndRender` for live progress display in daemon mode
- Add fish shell completions via `fs-hot-watch completions`

---

## 0.1.0-alpha.2 (2026-03-28)

- **Breaking:** `DaemonConfiguration.Build` changes from single build config to `list option` — supports multiple build steps
- **Breaking:** `DaemonConfiguration.Format` changes from `bool` to `FormatMode` DU (`Off | Auto | Check`)
- Add `--run-once` flag on subcommands: `start`, `build`, `test`, `format`, `lint`, `analyze`
- Add `fs-hot-watch init` — generates `.fs-hot-watch.json` from discovered projects
- Add format `"check"` mode — read-only format checking without modifying files
- Add test extensions config (e.g., Falco route mapping)
- Add `coverage.afterCheck` config option

### Migration from 0.1.0-alpha.1

Config file changes:
```jsonc
// "build" can now be an array of build steps:
"build": [{ "command": "dotnet", "args": "build", "dependsOn": [] }]

// "format" accepts string mode instead of bool:
"format": "auto"   // or "check" or "off" (booleans still work)
```

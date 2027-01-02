# Changelog — FsHotWatch.Coverage

## Unreleased

## 0.7.0-alpha.43 - 2027-01-02

- feat: a run's reports include what the re-run of its timed-out tests measured (FSHW-231).

## 0.7.0-alpha.42 - 2026-12-26

- fix: a full test run answered from the task cache is graded on the reports of the run it repeats. Coverage looked for
  them under the replay's own run id, which has no directory, so `check` stayed red with "coverage report(s) not written
  by this run" on an unchanged green tree, for example after a suspect re-check (FSHW-166).

## 0.7.0-alpha.41 - 2026-12-24

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.40 - 2026-11-22

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.39 - 2026-11-21

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.38 - 2026-11-18

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.37 - 2026-11-17

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.36 - 2026-11-16

- feat: AUTOMATION-1636 action { Need.* } builder and oracles, analyzer-action pilot in shadow
- feat: AUTOMATION-1635 FsHotWatch.Core: digest newtypes, typed ActionKey/Outcome, closed Verdict/Purity
- fix: an ActionKey cannot say one file is both present and absent (AUTOMATION-1635)
- refactor: drop NeedTrace.isEmpty, a public emptiness test nothing calls (AUTOMATION-1635)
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
- Let the lookup path read and file through IOutcomeStore
- Record that StoredRecord.Outputs is owed a type per kind
- Move L1, the outcome store's records, into FsHotWatch.Core
- Move R(c, T) into FsHotWatch.Core, unchanged
- Move ActionKey and LookupVerdict into FsHotWatch.Core, unchanged
- Ship FsHotWatch.Core inside the FsHotWatch package, not Analyzers


## 0.7.0-alpha.35 - 2026-11-13

- AUTOMATION-1642: a floor set can grade each test project's report from the run being
  judged (`CoverageReports.OfRun`, resolved by `reportsForRun` to
  `.fshw/test-runs/<runId>/<project>.coverage.cobertura.xml`), which no later run and no
  other daemon writes. `createSets` grades several floor sets in one check (`FloorSet`),
  combined by `Judgement.combine`: any unreadable set makes the check unreadable, every
  set's shortfalls are reported, and it passes only when every judged set does.

## 0.7.0-alpha.34 - 2026-11-11

- AUTOMATION-1558: Coverage: a run with no report is not a pass, and a filtered run keeps a red


## 0.7.0-alpha.33 - 2026-11-02

- feat: `coverage-status` and `coverage-ratchet` declare their reply schemas
  (`coverage/coverage-status-v1`, `coverage/coverage-ratchet-v1`). The new `CoverageReplies`
  module holds each reply as a type (`CoverageStatus` is `NotChecked`, `Passed` or `Failed`;
  `RatchetReply` is `NoReportFound`, `NoNamedReportExists`, `Updated`, `Failed` or `TimedOut`),
  with the writer that produces the same text line as before and a reader for it.

## 0.7.0-alpha.32 - 2026-10-30

- build: package versions come from Directory.Packages.props (Central Package Management, now
  repo-wide; AUTOMATION-1367). A packed FSharp.Core (and, where referenced, FSharp.Compiler.Service)
  dependency is a floor at the same exact pin (>= 10.1.402, >= 43.12.402) rather than an `[x]` range,
  as TestPrune's packages already declare it.
- build(deps): remove CoverageRatchet.Core (was 0.1.0-alpha.13)

## 0.7.0-alpha.31 - 2026-10-25

- chore: FSharp.Core is pinned exactly at `[10.1.402]` instead of floating within `10.1.*`.

## 0.7.0-alpha.30 - 2026-10-17

- **fix!: a full-suite check fails when a file with a configured floor has no row in the
  report** (`Thresholds.unmeasuredFloors`), as `coverageratchet check` does. The check took
  its file set from the report, so a report covering fewer assemblies passed as if every
  floor held. `FloorFailures` gains `Unmeasured: UnmeasuredFloor list`;
  `FloorFailures.details` names each such file with "no row in the coverage report
  (percentage floor | count floor | percentage + count floor)". An impact-filtered run
  counts them in its `NotGatedFiltered` notice and does not gate.

## 0.7.0-alpha.29 - 2026-09-30

- feat: a failed coverage check names the files below their floors. The status summary reads
  "N file(s) below threshold: A.fs, B.fs" (the first five, then "+k more"), and the status
  error lists each file with every floor it missed.

- feat: `CoveragePlugin.createWith configPath reports` takes a `CoverageReports`: `SearchUnder dir`
  (what `create` does) or `Named paths`, the exact report files a check reads. Named reports
  are a full-suite run's own runner output: an impact-filtered run is not judged by them
  (`NotJudged`, one log line), and in a full-suite run a named report that is missing or older
  than the run's start (`TestRunStarted`) is `Unreadable`, never a verdict on an earlier run's
  output. The plugin now also subscribes to `TestRunStarted`.

- **fix!: every check also judges the thresholds file's count floors (`countFloors`, via
  `Thresholds.checkCounts`), as `coverageratchet check` does.** The plugin judged percentage
  floors only, so a count-floor shortfall the CLI fails passed in the daemon. A floor file
  whose count floors a run misses now fails the check.

- **feat!: `CoverageVerdict.Failed` carries `FloorFailures` (`Files`: percentage shortfalls,
  `Counts`: count shortfalls) instead of a `FileResult list`; `gateVerdict` takes the
  `FloorFailures option` of `floorCheck`; `CheckDone` carries a `CoverageJudgement` (`Judged
  verdict | NotJudged reason`); `CoverageState.Owed` carries the run's start beside its scope,
  and `CoverageState` gains `Started`. `CoverageReports`, `FloorFailures`, `CoverageVerdict`
  and `CoverageJudgement` move from `FsHotWatch.Coverage.CoveragePlugin` to the new
  `FsHotWatch.Coverage.Judgement` module, beside `FloorFailures.details`, the per-file
  failure text; `create`, `createWith`, `CoverageMsg` and `CoverageState` stay in
  `CoveragePlugin`.**

## 0.7.0-alpha.28 - 2026-09-30

- deps: CoverageRatchet.Core 0.1.0-alpha.13. The plugin now reads coverage reports with the
  reader options its floor file asks for (`loadReaderOptions` + `readReports`), as the
  `coverageratchet` CLI does. The directory rules see only the directories below the floor
  file, so a checkout under a directory named `tests`, `test` or `obj` is measured instead
  of reading nothing, and a floor file's `includedExtensions` list is honoured. The daemon's
  coverage verdict and the CLI's now agree on the same reports.
- fix: a floor file whose reader options cannot be read (e.g. an empty `includedExtensions`
  list) fails the coverage check, whatever the run's scope, instead of judging nothing.
  `coverage-ratchet` reports the same error and leaves the file untouched.

## 0.7.0-alpha.27 - 2026-09-30

- deps: CoverageRatchet.Core 0.1.0-alpha.12 (from 0.1.0-alpha.6). Its report readers now read
  `.fs`/`.cs`/`.vb` sources by default and choose which test directories they read
  differently, so a repository's measured coverage — and the floors it is judged against —
  can move on the first run after upgrading.

## 0.7.0-alpha.26 - 2026-09-25

- TestPrune: a BuildSucceeded during a held tests lane queues its re-run without selecting


## 0.7.0-alpha.25 - 2026-09-23

- **fix: a coverage check trigger refused by a busy slot is no longer dropped.**
  The "coverage-check" key is held until a finished check's RESULT FOLD commits,
  so a `TestRunCompleted` folded in that window was refused and discarded — the
  newest test run's coverage was never judged and nothing re-requested it. A
  refused trigger is now kept and run by the fold that holds the key.

## 0.7.0-alpha.24 - 2026-09-17

- Plugin handlers state what they read and what they commit (breaking plugin API)


## 0.7.0-alpha.23 - 2026-09-15

- Finish: update SourceLink to fix CVE-2026-62900 restore failure


## 0.7.0-alpha.22 - 2026-09-01

- chore: rebuild against the updated FsHotWatch core dependency.

## 0.7.0-alpha.21 - 2026-09-01

- chore(deps): rebuild for the synchronized FsHotWatch.Cli dependency release.
## 0.7.0-alpha.20 - 2026-08-19

- chore(deps): bump our dev tools, and adopt CoverageRatchet.Core covered-line counts


## 0.7.0-alpha.19 - 2026-08-13

- fix: unblock the release — coverage floor with real headroom, versions rolled back
- Comment audit: cut AI thinking-out-loud from comments

- Comment audit: cut AI thinking-out-loud from comments


## 0.7.0-alpha.17 - 2026-08-11

- **fix: a run that executed no test no longer reaches a coverage verdict.**
  The plugin now declines the check outright — the same thing it already did for
  an aborted run — instead of gating on a claim that run could not support.

  Previously the decision ran on `TestRunCompleted.RanFullSuite`, which was
  vacuously `true` for an empty result map. So a run that executed nothing (the
  "0 affected classes" impact-skip, or one whose every project deferred or
  errored) chose between gating a shortfall and downgrading it, and **both
  answers were wrong**: `true` gated on coverage that run never produced, `false`
  quietly turned a real shortfall into a non-gating notice. Nothing was mis-gated
  in the safe direction by accident — the exposure was real, it was simply
  fail-closed at the one consumer that had an `Outcome` guard in front of it.

- **BREAKING (internal API): `gateVerdict` takes a `RunScope`, not a `bool`.**
  New signature `gateVerdict : RunScope -> CheckResult -> CoverageVerdict`.
  `FullSuite` gates a shortfall; `Partial` downgrades it to a non-gating notice.
  A run that verified nothing has no `RunScope` to pass, so the case can no
  longer be smuggled in as `false` — which is what the guard clause above used to
  intercept by hand. Follows core's `TestRunCompleted.Verification` change.

  `coverage-status`' three states (`no check run yet` / `OK` / `FAILED`) are now
  covered by tests; "no check has run yet" must never be confusable with "OK".

## 0.7.0-alpha.16 - 2026-08-03

- chore(deps): bump ecosystem tools to latest (fssemantictagger 0.13.0-alpha.20 incl. isCommitPushed fix, coverageratchet 0.15.0-alpha.11, syncdocs 0.13.0-alpha.4, fsprojlint 0.10.0-alpha.14, RefStamp 0.1.0-alpha.2)
- chore(deps): update dev-tools + external dependencies
- chore: trim stale/historical comments to minimal current-state context
- deps: bump CoverageRatchet.Core 0.1.0-alpha.3 -> 0.1.0-alpha.4


## 0.7.0-alpha.15 - 2026-07-15

- fix!: **`coverage-ratchet` no longer races the check that reads the file it rewrites.**
  The command rewrote the thresholds config on the IPC thread while a
  `RunExclusive "coverage-check"` run might be parsing it. It now posts to the mailbox and
  claims the SAME exclusive slot as the check, so the two are serialised; if a check is in
  flight the ratchet says so instead of writing underneath it.

- fix: the coverage check reports `Running` while it runs (the framework now owns that).
  Previously it claimed its slot with no `Running`, so it rendered `✓` while still
  running AND never advanced the host's work-cycle generation — which meant
  `WaitForComplete` could never take its fast terminal path while coverage was registered.

- fix: `DateTime.Now` → `DateTime.UtcNow` on the below-threshold failure. The package's own
  changelog already asserted "timestamps now use UTC"; this one site had not been, and a
  local reading mixed into UTC arithmetic skews (or negates) the elapsed a human reads
  when coverage gates them. The new `FSHW-CLOCK-001` analyzer now bans the class repo-wide.

- fix!: adapt to core `RunVerdict`: `Completed` statuses carry a
  verdict ("coverage floors passed" / the not-gated notice) plus the measured
  check duration, threaded through `CheckDone`. Timestamps now use UTC.

## 0.7.0-alpha.14 - 2026-06-17

- docs: correct the README "how it works" (the plugin finds/parses/gates; TestPrune performs the coverage merge) and add an early-alpha status note.

## 0.7.0-alpha.13 - 2026-06-12

- chore: bump `CoverageRatchet.Core` to 0.1.0-alpha.3.

## 0.7.0-alpha.12 - 2026-06-08

- docs: README now refers to the collapsed CLI verbs — coverage violations are surfaced by `fshw check` (the gate) and inspected with `fshw status`, replacing the retired `fshw errors` verb.

## 0.7.0-alpha.11 - 2026-06-04

- refactor: the coverage check no longer maintains its own per-file max-merged
  baselines — `mergeIntoBaselines`/`refreshBaselines` are retired. The TestPrune DB is
  now the single source of truth (it max-merges symbol-relative and ages out stale
  lines on edit), so the plugin simply checks the one cobertura emitted from the DB.
  The gating policy (full-suite gates; impact-filtered runs notify without gating) is
  unchanged.

## 0.7.0-alpha.10 - 2026-06-02

- fix: impact-filtered (partial) test runs no longer produce a false coverage red — coverage is no longer reported as failing from a stale/partial baseline when only a subset of tests ran.

## 0.7.0-alpha.9 - 2026-05-28

- chore: bump CoverageRatchet.Core 0.1.0-alpha.1 → 0.1.0-alpha.2.

## 0.7.0-alpha.8 - 2026-05-04

- feat: initial release — `CoveragePlugin.create` checks per-file line and branch coverage thresholds from `coverage.cobertura.xml` files after each `TestRunCompleted` event. Reads thresholds from a `coverage-ratchet.json` config. Exposes `coverage-ratchet` and `coverage-status` IPC commands.

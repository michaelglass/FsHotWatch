# Changelog — FsHotWatch.FileCommand

## Unreleased

## 0.7.0-alpha.39 - 2027-01-02

- fix: a command that failed because its local .NET tool is not restored runs again on the next change, instead of
  replaying that failure after `dotnet tool restore` (FSHW-246).

## 0.7.0-alpha.38 - 2026-12-26

- fix: a file command that timed out, was killed by a signal, or could not be started runs again on the next check
  instead of replaying that failure (FSHW-190).

## 0.7.0-alpha.37 - 2026-12-24

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.36 - 2026-11-22

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.35 - 2026-11-21

- fix: a script command's closure also follows `#r` to a local path (the assembly's bytes are keyed; missing is
  `missing:<path>`) and `#I` (each directory is a key term, and a relative name not found beside its declaring file
  resolves in the `#I` directories declared before it, in order). `#r "nuget: ..."` adds no file (AUTOMATION-1840).

- fix: a script command re-runs, and re-keys, when a file its script `#load`s changes (AUTOMATION-1840). A file
  command whose arguments name an `.fsx` script (`fsi --typecheck-only build.fsx`) reads every file the script
  `#load`s, transitively, but its key covered only the command, its argument files and its pattern's matches, and a
  change to a loaded `.fs` (which `*.fsx` does not match) did not fire it: an edit that broke the script replayed
  the last green, also under `confirm --fresh`. The closure is computed from the scripts at each event
  (`PluginInputs.loadClosure`: each `#load` relative to its own file, several files per directive,
  `__SOURCE_DIRECTORY__`, cycles), never listed; a loaded file that is missing is the key term `missing:<path>`. A
  change naming a loaded file now runs the command as a pattern match does. `#r` references and `#I` search paths
  are not followed.

## 0.7.0-alpha.34 - 2026-11-18

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.33 - 2026-11-17

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.32 - 2026-11-16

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


## 0.7.0-alpha.31 - 2026-11-12

- fix: a command that exits nonzero now reports its command line and exit code in the error entry, ahead of
  whatever it printed (AUTOMATION-888). The raw output used to be the whole entry, so a command that failed
  without printing anything reddened the run with an empty message, and a reader had a red with no cause.
  A silent failure now reads: "`changelog-gate CHANGELOG.md` exited with code 3 and printed nothing".

## 0.7.0-alpha.30 - 2026-11-11

- AUTOMATION-1557: a FileChanged run is keyed on every input it can read, not only the command and args


## 0.7.0-alpha.29 - 2026-11-08

- fix: a command the OS refuses to start because its file is open for writing (`ETXTBSY`, "Text
  file busy") is started again after a short pause, up to five times (under a second in all),
  instead of failing the run. A script regenerated just before it runs hits this when the daemon
  forks another child meanwhile: that child holds the write handle until it execs. Any other
  refusal fails at once, as before.

## 0.7.0-alpha.28 - 2026-11-02

- feat: a file command's `<name>-status` declares its reply schema (`file-command/status-v1`).
  The new `FileCommandReplies` module holds the reply as a type (`CommandStatus` is `Passed`,
  `Failed` or `NotRun`), with the writer that produces the same JSON as before and a reader for it.

## 0.7.0-alpha.27 - 2026-10-30

- build: package versions come from Directory.Packages.props (Central Package Management, now
  repo-wide; AUTOMATION-1367). A packed FSharp.Core (and, where referenced, FSharp.Compiler.Service)
  dependency is a floor at the same exact pin (>= 10.1.402, >= 43.12.402) rather than an `[x]` range,
  as TestPrune's packages already declare it.

## 0.7.0-alpha.26 - 2026-10-25

- chore: FSharp.Core is pinned exactly at `[10.1.402]` instead of floating within `10.1.*`.

## 0.7.0-alpha.25 - 2026-09-29

- Share JSON accessors, deadline parsing and run helpers; one scope-label key


## 0.7.0-alpha.24 - 2026-09-18

- One settled read decides a check: the convergence loop is deleted


## 0.7.0-alpha.23 - 2026-09-17

- Plugin handlers state what they read and what they commit (breaking plugin API)


## 0.7.0-alpha.22 - 2026-09-15

- Finish: update SourceLink to fix CVE-2026-62900 restore failure


## 0.7.0-alpha.21 - 2026-09-01

- chore: rebuild against the updated FsHotWatch core dependency.

## 0.7.0-alpha.20 - 2026-09-01

- chore(deps): rebuild for the synchronized FsHotWatch.Cli dependency release.
## 0.7.0-alpha.19 - 2026-08-28

- Do not cache `afterTests` command outcomes across test runs. Each run may publish
  newer external evidence such as a filtered-run coverage marker; replaying a prior
  full run's failure prevented the command from observing that evidence. File-pattern
  command results remain content-cached.

## 0.7.0-alpha.18 - 2026-08-13

- fix: unblock the release — coverage floor with real headroom, versions rolled back
- Comment audit: cut AI thinking-out-loud from comments

- Comment audit: cut AI thinking-out-loud from comments


## 0.7.0-alpha.16 - 2026-08-11

### Fixed

- **BREAKING (hook contract): `FSHW_RAN_FULL_SUITE` is now three-valued —
  `"true"` / `"false"` / `"unknown"`.** It could report `"true"` to an
  `afterTests` command on a run in which the whole suite had NOT run.

  An `afterTests` command fires as soon as its trigger is satisfied, which for
  `afterTests: true` is the FIRST completed group of a multi-`group` run. The
  value was derived from the run accumulator at that moment — a strict prefix of
  the run — so a later, impact-filtered group produced a partial run that the
  hook had already been told was full. RunId dedupe meant the truthful
  `TestRunCompleted` (`RanFullSuite = false`) never corrected it. Hooks are
  arbitrary user code and the documented use is gating baseline refreshes and
  ratchet tightening, so this could tighten a threshold against partial coverage.

  A prefix can prove PARTIAL (a filtered project stays filtered) but can never
  prove FULL, and a run that executed nothing proves neither — `"unknown"` is
  now reported in both cases rather than picking a lie. Empty-result runs (the
  "0 affected classes" impact-skip and the aborted-preflight lifecycle) fire no
  `afterTests` command at all, and a test now pins that.

  **Migration:** gate on `[ "$FSHW_RAN_FULL_SUITE" = "true" ]` — that idiom is
  unaffected and gets strictly safer. Hooks that branch on `= "false"`, or treat
  the variable as a boolean complement, must add an `"unknown"` arm and treat it
  as "not a full suite".

### Added

- `FullSuiteClaim` (+ `FullSuiteClaim.token` / `FullSuiteClaim.derive`) — the
  type behind `FSHW_RAN_FULL_SUITE`, and the single place its wire values are
  written.

## 0.7.0-alpha.15 - 2026-08-03

- chore(deps): update dev-tools + external dependencies
- chore: trim stale/historical comments to minimal current-state context


## 0.7.0-alpha.14 - 2026-07-15

- fix!: adapt to verdict-carrying terminals. The timed-out, failed and
  crashed arms now carry a `RunVerdict` (summary + measured elapsed) instead of setting a
  summary through the deleted side-channel, so a failed command records an honest duration
  rather than a fabricated zero-length run. The two clock reads per verdict are bound once.

- fix!: adapt to core `RunVerdict`: the `Completed` status carries
  "<name>: succeeded" plus the measured command duration (previously a separate
  summary side-channel).

- fix: fileCommand spawns go through the single, always-bounded
  `ProcessHelper.runProcess` (`ProcessBounds.silent cmdTimeout`), so a command
  whose grandchild holds the inherited stdout pipe after it exits no longer
  wedges the run on an unbounded stream drain.

## 0.7.0-alpha.13 - 2026-06-17

- docs: README accuracy & early-alpha status-note pass.

## 0.7.0-alpha.12 - 2026-06-16

- fix: a matched file-command no longer runs twice on its first trigger. The
  plugin's cache key returned `None` until the command had run once in-session,
  but the framework treats a `None` key as uncacheable — so the first run was
  never stored and an identical second trigger re-ran the side-effecting command.
  The key is now always content-addressed (matching BuildPlugin), so the command
  runs exactly once per distinct change.

## 0.7.0-alpha.11 - 2026-06-09

- chore: refresh transitive dependencies (CommandTree 0.5.1, CoverageRatchet.Core 0.1.0-alpha.2, TestPrune.Core 4.0.2, FSharpLintAnalyzerShim 0.3.0-alpha.3 via the lint shim).

## 0.7.0-alpha.9 - 2026-04-29

### Added

- **`FileCommandPlugin.create` now takes `repoRoot: string`** as a new positional parameter (between `args` and `getCommitId`). Used to resolve relative arg-file paths for the cache-key salt.
- **`hashFileWith`**, **`computeArgsSaltWith`**, **`collectArgFiles`**, **`argsStalerThan`** — `internal` seams (visible to `FsHotWatch.Tests` / `FsHotWatch.IntegrationTests` via `InternalsVisibleTo`) so the cache-key salt and arg-file inspection are deterministically testable.

### Fixed

- **Cache invalidates on config-file edits.** The cache key now salts with the command, the args string, and a SHA-256 content hash of every whitespace-separated arg token that resolves to an existing file (relative to `repoRoot` or absolute). Editing e.g. a `coverage-ratchet.json` referenced in `args` now invalidates cached output even when the jj commit_id is unchanged. Previously the key was just `commit_id`, so config-only edits were silently cached.
- **Cold-start cache bypass.** Mirrors the BuildPlugin/TestPrunePlugin cold-start guard — `CacheKey` returns `None` until the first command fires in the daemon session, so a stale prior-session entry can't pre-empt the first replay-emitted event.

### Changed

- **BREAKING:** the `create` signature gained `repoRoot` and dropped `getCommitId`. New positional order: `name → trigger → command → args → repoRoot → timeoutSec`. The cache key is now pure-content (merkle of command + args + arg-file SHA-256s), independent of jj working-copy state.

## 0.7.0-alpha.8 - 2026-04-25

### Added

- Set `FSHW_RAN_FULL_SUITE=true|false` on every `afterTests` command. `"true"`
  iff every project in the test run executed without an impact filter; use it
  to gate baseline refreshes or threshold tightening.

### Changed

- Emit distinct success/failure/crashed summary strings
  (`<name>: succeeded` / `<name>: failed` / `<name>: crashed`) instead of
  the ambiguous `ran <name>` for every outcome.

## 0.7.0-alpha.7 - 2026-04-23

### Added
- `afterTests` trigger — fileCommand entries can now run after a test run completes, optionally filtered by a list of test project names.
- Required `name` field for entries whose primary trigger is `afterTests`.

### Changed
- **BREAKING:** `FileCommandPlugin.create` now takes a `CommandTrigger` record (`FilePattern` + `AfterTests`) instead of `fileFilter` + `runOnStart`. Callers registering directly against the plugin API must migrate.
- `afterTests` list-form semantics: the plugin fires iff **every** listed project is present (previously "any"). Combined with TestPrune's progressive per-group emission, this means the command fires exactly once per run — on the first `TestProgress` whose cumulative accumulator covers every listed project, OR on `TestRunCompleted` (whichever arrives first, relevant for cache replay) — so a hanging non-listed project (e.g. integration tests) never blocks it.
- **BREAKING:** Subscriptions updated for the new event lifecycle — plugins with `AfterTests.IsSome` now subscribe to `SubscribeTestProgress` and `SubscribeTestRunCompleted` (not the removed `SubscribeTestCompleted`). Dedup is now keyed on `RunId` via a `LastFiredRunId` sentinel; the previous `LastAfterTestsKey` superset heuristic is gone — it had a correctness bug whereby identical-project-set runs after the first silently skipped.

### Fixed
- Idempotency across back-to-back runs with identical project sets. Previously the "is this a fresh batch?" check compared incoming project sets against the last-fired key via `Set.isSubset`; when two consecutive runs produced the same final set (the dominant case for stable configs), the second was treated as a continuation of the first and never fired. Now keyed on `RunId` — distinct runs always re-fire.

### Removed
- `runOnStart` config/API field. Use an explicit trigger (e.g. `afterTests: true`) or schedule initialization another way.

- chore: bump upstream tool versions

## 0.5.0-alpha.1 (2026-04-12)

*No changes since 0.3.0-alpha.1.*

---

## 0.3.0-alpha.1 (2026-04-08)

Infrastructure release. No public API changes.

- Bump internal tooling: `coverageratchet` 0.10.0-alpha.1, `syncdocs` 0.10.0-alpha.1, `fssemantictagger` 0.10.0-alpha.1, `fsprojlint` 0.7.0-alpha.1

---

## 0.2.0-alpha.1 (2026-04-07)

Packaging and infrastructure release. No API changes.

- Add MIT license; add SourceLink; enable `TreatWarningsAsErrors`; replace bespoke scripts with shared NuGet tools and reusable CI workflows

---

## 0.1.0-alpha.2 (2026-03-28)

- **Breaking:** `FileCommandPlugin.create` gains required `runOnStart: bool` parameter (pass `false` for previous behavior)
- FileCommandPlugin now emits `CommandCompleted` events after each run

### Migration from 0.1.0-alpha.1

```fsharp
// FileCommandPlugin.create: add runOnStart parameter
FileCommandPlugin.create(pattern, command, args, runOnStart = false)
```

---

## 0.1.0-alpha.1 (2026-03-21)

Initial alpha release.

- Run arbitrary shell commands when specific file patterns change

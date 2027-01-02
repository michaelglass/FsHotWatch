# Changelog — FsHotWatch.Fantomas

## Unreleased

## 0.7.0-alpha.46 - 2027-01-02

- fix: the format-check key covers the `.gitignore` files above each file and the root's `.fantomasignore`, so a file one
  of them stops ignoring is checked instead of replayed as "no files to check" (FSHW-246).
- fix: Fantomas exit 99 (a file needs formatting) whose output names none of the files it was given is a failure of the
  tool. It was read as "format OK" (FSHW-246).

## 0.7.0-alpha.45 - 2026-12-26

- fix: a format check whose Fantomas timed out, was killed, is not restored, or failed itself runs again on the next
  check instead of replaying that failure (FSHW-190).

## 0.7.0-alpha.44 - 2026-12-24

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.43 - 2026-12-19

- fshw format waits for a cold daemon's discovery, and is refused when it had no files to offer (FSHW-83)


## 0.7.0-alpha.42 - 2026-11-22

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.41 - 2026-11-21

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.40 - 2026-11-18

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.39 - 2026-11-17

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.38 - 2026-11-16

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
- Let the lookup path read and file through IOutcomeStore
- Record that StoredRecord.Outputs is owed a type per kind
- Move L1, the outcome store's records, into FsHotWatch.Core
- Move R(c, T) into FsHotWatch.Core, unchanged
- Move ActionKey and LookupVerdict into FsHotWatch.Core, unchanged
- Ship FsHotWatch.Core inside the FsHotWatch package, not Analyzers


## 0.7.0-alpha.37 - 2026-11-14

- fix: the format preprocessor and the format check consider only the repository's own sources (AUTOMATION-1680
  follow-up). A project compiles in files from outside the repository: a package's `_content` source in the shared
  NuGet cache (xunit.v3.core.mtp-v2's `_content/DefaultResultWriters.fs`), or a file behind a symbolic link that points
  out of the tree. The preprocessor rewrote such files in place, in the cache every checkout on the machine shares
  (measured 2026-11-14: `DefaultResultWriters.fs` reformatted in three package versions on each of two machines), and
  since AUTOMATION-1680 a scan that rewrites a file fails the check, so a land-check went red on the package's own
  source. The preprocessor now receives `RepoFiles.RepoFile`s only, and the check parses its batch the same way.

## 0.7.0-alpha.36 - 2026-11-11

- AUTOMATION-1556: a timed-out run leaves a failing ledger entry on every file it covered


## 0.7.0-alpha.35 - 2026-11-02

- feat: `unformatted` declares its reply schema (`format-check/unformatted-v1`). The new
  `FormatReplies` module holds the reply as a type (`Unformatted`: the count and the joined file
  paths), with its writer and a reader for it.

- fix: `unformatted` escapes a file path holding a quote, a backslash or a control character,
  which it used to write unescaped and so not as JSON. Every other path is written byte for byte
  as before.

## 0.7.0-alpha.34 - 2026-11-01

- feat: the format preprocessor files what it proved in the outcome store (ADR-059 §20,
  AUTOMATION-1436). `FormatPreprocessor` takes an optional `store`; with one, each file the
  pinned Fantomas left unchanged is a `format` record keyed by the Fantomas pin, the
  `.editorconfig` chain above the file, its repository-relative path and its bytes, so a
  restart over an unchanged tree hands the tool nothing. A record is filed only when the key
  before the run equals the key after it and the tool neither rewrote nor failed the file.
  New: `FormatCheckPlugin.FormatKind`. Without a store, the memo is per process as before.

## 0.7.0-alpha.33 - 2026-10-30

- build: package versions come from Directory.Packages.props (Central Package Management, now
  repo-wide; AUTOMATION-1367). A packed FSharp.Core (and, where referenced, FSharp.Compiler.Service)
  dependency is a floor at the same exact pin (>= 10.1.402, >= 43.12.402) rather than an `[x]` range,
  as TestPrune's packages already declare it.

## 0.7.0-alpha.32 - 2026-10-25

- chore: FSharp.Core is pinned exactly at `[10.1.402]` instead of floating within `10.1.*`.

## 0.7.0-alpha.31 - 2026-10-25

- Finish: AUTOMATION-1313 fshw findings: tree-bound analyzer findings with codes


## 0.7.0-alpha.30 - 2026-10-18

- fix!: the format preprocessor reports each file the pinned Fantomas could not process
  (a parse error, or a timed-out run) as a failure of the pass, instead of logging it and
  reporting `rewrote 0 of N` green. Such a file is handed back to the tool on every later
  pass until it is processed. A single-file run's bare file-name echo is attributed.

## 0.7.0-alpha.29 - 2026-09-29

- test(integration): stub fantomas in the all-plugins test
- Share JSON accessors, deadline parsing and run helpers; one scope-label key


## 0.7.0-alpha.28 - 2026-09-26

- perf: the format preprocessor no longer hands the pinned Fantomas bytes it has already
  left unchanged under the same version and `.editorconfig` files. `check` forces a scan
  of the whole tree, so every warm check re-ran the formatter over every registered file.
  Only an unchanged file is remembered: one the tool rewrote, could not format, or did
  not finish goes back to it next time. The memory lasts as long as the daemon.

## 0.7.0-alpha.27 - 2026-09-20

- Drop private-tracker references from comments and docs


## 0.7.0-alpha.26 - 2026-09-17

- docs: reword comments and docs left ungrammatical by removing private references
- Plugin handlers state what they read and what they commit (breaking plugin API)


## 0.7.0-alpha.25 - 2026-09-16

- **BREAKING:** `FantomasTool.editorConfigInputs` moved to core as
  `FsHotWatch.CacheInputs.editorConfigInputs` (same behaviour, same labels), shared with the
  analyzers cache key. The format-check key is unchanged.

## 0.7.0-alpha.24 - 2026-09-15

- a batch is split across `dotnet tool run fantomas` invocations by the
  CHARACTER budget of the command line, not by a fixed count of 200 files. The count was
  the wrong unit — the platform limit is on characters — and on a large tree it was the
  format stage's dominant cost: every chunk re-pays the tool's start-up and JIT warm-up,
  and the per-file cost roughly halves once one process sees the whole batch. Measured on
  a 1884-file F# tree (31.7 MB of source), five interleaved trials on one box: ONE
  invocation 7.7/8.3/8.3 s wall and 47-51 s CPU, against 16.0-18.4 s wall and 74-91 s CPU
  for the same tree as ten 200-file chunks. The budget is 30000 characters on Windows
  (under `CreateProcess`'s 32767 limit) and 128 KB elsewhere (every Unix ARG_MAX in
  practice is at least 256 KB), so that tree is now one invocation instead of ten.

## 0.7.0-alpha.23 - 2026-09-04

- the format-check cache key names its files — and its `.editorconfig`
  inputs — REPO-RELATIVELY, so two checkouts of one repository mint the same key for
  byte-identical content and a fresh workspace replays a `format OK` instead of
  re-scanning the tree. The pin, the `.editorconfig` contents and the source bytes are
  unchanged inputs, so a bumped formatter or an edited config is still a miss. Salt
  bumped to `format-check-pinned-tool-v3`, orphaning the old absolute-path entries.

## 0.7.0-alpha.22 - 2026-09-04

- fix!: **the plugin runs the Fantomas the repository pins, and says so**.
  Both `FormatPreprocessor` and `createFormatCheck` linked their own `Fantomas.Core` and
  formatted in-process with that library's defaults, while hosted CI ran the repository's
  pinned `dotnet fantomas` — its version, its `.editorconfig`. On 2026-08-21 the local
  `fshw format` reported `formatted 0 files` and the next CI run rejected four files;
  nothing in the local output said which formatter had been asked, or whether one had.
  - The package no longer references `Fantomas.Core`. Both components read the
    `fantomas` pin from `.config/dotnet-tools.json` and run `dotnet tool run fantomas`
    (`--check` for the plugin, in place for the preprocessor) from the repository root —
    the same resolution CI's `dotnet fantomas` uses, so the version, the configuration
    discovery and the ignore files are the same by construction.
  - Every status line carries the evidence:
    `format OK (12 checked) — dotnet fantomas 7.0.5 (pinned in .config/dotnet-tools.json)`,
    `1 of 3 files need formatting — …`, `1 of 3 files could not be formatted — …` (a parse
    error is an error-ledger entry naming the formatter, not a crashed plugin).
  - **A repository that pins no `fantomas` is refused, not greened.** `FantomasTool.PinError`
    (`ManifestMissing` | `ManifestUnreadable` | `PinMissing`) names the file and the remedy;
    the check plugin's status is `format check refused: …`, the preprocessor returns
    `Error`, and the cache key is `None` so the refusal is re-earned on every event. An
    unrestored pin (`Run "dotnet tool restore"`) is `ToolFailure.NotRestored`, rendered with
    the version and the command.
  - The check cache key now covers the pinned version and every `.editorconfig` between
    the repository root and the file, beside the source bytes: a pin bump or a config edit
    is a miss, never a replayed `format OK`. Plugin-version salt `format-check-pinned-tool-v2`.
  - **BREAKING:** `createFormatCheck` takes the repository root:
    `createFormatCheck (repoRoot: string) (timeoutSec: int option)` — the cache key needs
    the pin before any plugin context exists. `FormatPreprocessor(?timeoutSec, ?runner)`
    replaces the `slowHook` test seam with a `FantomasTool.Runner`, the function that
    stands in for the process.
  - New public module `FsHotWatch.Fantomas.FantomasTool`: `readPin`, `parseManifest`,
    `describe`, `check`, `format`, `parseOutput`, `editorConfigInputs`, `dotnetToolRunner`.

## 0.7.0-alpha.21 - 2026-09-01

- chore: rebuild against the updated FsHotWatch core dependency.

## 0.7.0-alpha.20 - 2026-09-01

- chore(deps): rebuild for the synchronized FsHotWatch.Cli dependency release.
## 0.7.0-alpha.19 - 2026-08-17

- fix!: **a cached format-check verdict can no longer claim files its cache key never
  covered** (the `File = None` half of the summary-scoped-to-its-cache-key fix). Format-check
  subscribes to `FileChanged`, which the framework keys as a whole-run entry, so its
  stored verdict replays verbatim. The summary counted `state.Unformatted` — the
  whole-session accumulated set — while the key is a content merkle of *that event's*
  files. An entry minted for one clean file while another file was unformatted therefore
  stored "1 files need formatting", and replayed it, unchanged, into a later session whose
  ledger was empty and green: a `summary:` line contradicting the verdict beside it.
  - The summary now states what the run it is keyed on actually checked —
    `3 of 12 files need formatting`, `format OK (12 checked)` — making it a function of
    the same bytes the merkle covers, so a cache hit says exactly what a cold run over
    those bytes says. ADR-014's scope rule (*a cache entry may only assert facts
    derivable from its key's scope*) is enforced rather than weakened; no framework,
    plugin-API or cache-format change was needed. Road not taken in
    `docs/adr-014-a-plugin-summary-is-scoped-to-its-cache-key.md`.
  - The whole-session view is unchanged where it stays live: every unformatted file is
    still an error-ledger entry (`fshw status` lists them, the verdict gates on them) and
    the `unformatted` command still answers with the accumulated set.
  - A run that compared nothing now reports `no files to check` instead of `format OK` —
    a green earned by checking nothing is the vacuous green the test gate already refuses
    for a run that matched no tests.

## 0.7.0-alpha.18 - 2026-08-13

- fix: unblock the release — coverage floor with real headroom, versions rolled back
- Comment audit: cut AI thinking-out-loud from comments

- Comment audit: cut AI thinking-out-loud from comments


## 0.7.0-alpha.16 - 2026-08-03

- chore(deps): update dev-tools + external dependencies
- chore: trim stale/historical comments to minimal current-state context


## 0.7.0-alpha.15 - 2026-07-15

- fix: `FormatPreprocessor` gains the same `slowHook` test seam its twin
  (`createFormatCheckWithSlowHook`) already had. Its timeout test could previously only
  RACE the timer against Fantomas (`timeoutSec = 0`) — on a warm, idle box the format won,
  the file was rewritten, and the "leaves the file alone on timeout" test failed while
  asserting nothing about the timeout path. The seam makes the `WorkTimedOut` branch
  deterministic.

- fix!: adapt to verdict-carrying terminals: `Failed` statuses carry a
  `RunVerdict` (summary + measured elapsed), and the deleted `CompleteWithSummary`
  side-channel is replaced by the verdict the terminal itself carries.

- fix!: adapt to core `RunVerdict`: format-check completions carry
  the format summary plus the measured check duration.

- fix!: **`FormatPreprocessor` ran Fantomas with NO timeout** while its twin
  `createFormatCheck` wrapped the IDENTICAL call in `runWithCancellableTimeout` —
  one bounded, one not, and the unbounded one on the worse path. A preprocessor
  runs inside the daemon's `processBatch`, so a Fantomas hang there wedges the
  **change agent**: the daemon silently stops processing file changes, forever.
  It also runs inside `performScan`, which `WaitForScan` (`check`'s first step)
  blocks on. It is now bounded by the same `timeoutSec` the read-only twin
  already honoured, driven under the timeout's cancellation token; a timed-out
  file is left unformatted and logged, never half-written.
  - `FormatPreprocessor` takes an optional `timeoutSec` (default 60s, matching
    `FormatTimeoutDefaultSec`). `FormatPreprocessor()` still compiles.

## 0.7.0-alpha.14 - 2026-06-24

- chore(deps): dependency refresh (version-coupled release; no functional change).

## 0.7.0-alpha.13 - 2026-06-17

- docs: README accuracy & early-alpha status-note pass.

## 0.7.0-alpha.12 - 2026-06-09

- chore: refresh transitive dependencies (CommandTree 0.5.1, CoverageRatchet.Core 0.1.0-alpha.2, TestPrune.Core 4.0.2, FSharpLintAnalyzerShim 0.3.0-alpha.3 via the lint shim).

## 0.7.0-alpha.10 - 2026-04-29

### Changed

- **BREAKING:** `createFormatCheck` no longer takes `getCommitId`. New signature: `createFormatCheck (timeoutSec: int option)`. The cache key migrated from jj commit_id to a content-merkle of `(file path, file source)` for each file in the FileChanged event — Fantomas formatting is content-deterministic, so two daemons agree on cache values regardless of working-copy state.

## 0.7.0-alpha.9 - 2026-04-26

### Changed

- Per-file error reporting now goes through `PluginCtxHelpers.reportOrClearFile` (core). No behavior change.

## 0.7.0-alpha.8 - 2026-04-25

### Added

- Per-event timeout on `createFormatCheck`. A new `timeoutSec: int option`
  parameter bounds the wall-clock time for a single `FileChanged` batch's
  format check. When `CodeFormatter.FormatDocumentAsync` exceeds the
  timeout the run is recorded as `TimedOut` and the plugin continues with
  the next event. Timeouts are advisory — the orphan Fantomas task is not
  cancelled, only its result is discarded.

### Changed

- FormatCheckPlugin emits a `"primary"` subtask (`checking format of N files`)
  and a distinct terminal summary (`format OK` / `N files need formatting`).

## 0.7.0-alpha.7 - 2026-04-23

- chore: bump upstream tool versions

## 0.7.0-alpha.3 (2026-04-18)

### Added

- `FormatPreprocessor` and `createFormatCheck` respect `.gitignore` and `.fantomasignore` — files matching either are skipped during format and format-check
- Ignore rules cached per repo root via `IgnoreFilterCache`, auto-reloaded when ignore files change on disk

---

## 0.5.0-alpha.1 (2026-04-12)

*No changes since 0.3.0-alpha.1.*

---

## 0.3.0-alpha.1 (2026-04-08)

### Bug fixes

- Fix `format-check` plugin not reporting errors to the ErrorLedger — unformatted files now appear in `fs-hot-watch errors` output and are cleared when the file is fixed

### Infrastructure / CI

- Bump internal tooling: `coverageratchet` 0.10.0-alpha.1, `syncdocs` 0.10.0-alpha.1, `fssemantictagger` 0.10.0-alpha.1, `fsprojlint` 0.7.0-alpha.1

---

## 0.2.0-alpha.1 (2026-04-07)

Packaging and infrastructure release. No API changes.

- Add MIT license; add SourceLink; replace bespoke scripts with shared NuGet tools and reusable CI workflows

---

## 0.1.0-alpha.1 (2026-03-21)

Initial alpha release.

- Format preprocessor (rewrites files before events dispatch)
- Format check plugin (read-only validation)

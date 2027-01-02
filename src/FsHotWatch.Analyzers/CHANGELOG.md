# Changelog — FsHotWatch.Analyzers

## Unreleased

## 0.7.0-alpha.68 - 2027-01-02

- fix: an analyzer path that loses every analyzer while the daemon runs (its DLLs deleted, or rebuilt to nothing) fails
  each run, naming the path, until they are back. Files were reported as analyzed and clean meanwhile (FSHW-246).

## 0.7.0-alpha.67 - 2026-12-26

- fix: with the repository host on, analyzers are given a file's own path, not its path under the virtual root, so they
  find the worktree's `.editorconfig` and `fsharplint.json` again. Before, every rule ran with its defaults: one check
  reported 9256 false errors, and a rule that only a config file switches on reported nothing. The
  stores may hold such findings under keys an ordinary daemon also reads, so both analysis keys are re-versioned: each
  file is analyzed once more after the upgrade (FSHW-191).

## 0.7.0-alpha.66 - 2026-12-25

- build: restore, build and test on our own FCS 43.14.200-mg.4, which disposes the MD5 it creates for each hash
  (FSHW-140, FSHW-178)

## 0.7.0-alpha.65 - 2026-12-24

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.64 - 2026-12-19

- build: restore, build and test on our own FCS 43.14.200-mg.2 (FSHW-61)


## 0.7.0-alpha.63 - 2026-11-23

- fix: a replayed analysis reports the analyzers' own summary (AUTOMATION-1836): `analyzed E files, replayed R from
  cache, N findings (…), C analyzer crashes — analyzer set …`, the line a live run writes, instead of the framework's
  ledger count.

## 0.7.0-alpha.62 - 2026-11-22

- feat!: `AnalyzeRecords.ReuseKeys.Kept` carries a `Recheck`; `references-shadow-analyzers-spot-check` analyses each
  sampled `sameKey` file again on a live check, records and task cache bypassed, against the findings this run served;
  nothing it analyses is reported, filed or served (AUTOMATION-1816 step 2b).

- feat: `references-shadow-analyzers` answers `sameKey` for a file this run keyed by the reused key (its analysis may be
  the record itself), and looks nothing up for it (AUTOMATION-1816 step 2b).

- feat!: AUTOMATION-1816 step 2b. `AnalyzeRecords.Wiring` has a `ReuseKeys` field (`NotKept` or `Kept`; breaking for
  anyone constructing the record). With `Kept`, which the daemon sets when `cache.nightlyShadow` is on, the plugin keeps
  each file's latest analysis key parts, and its new `references-shadow-analyzers` command answers, per servable file,
  what reuse would have handed it (the `analyze` record under the key rebuilt with the stored check's signatures)
  against what this run found: `equal`, `mismatch` (both lists) or `unverifiable`. Keeping the parts changes nothing the
  plugin reads, files or serves.

## 0.7.0-alpha.61 - 2026-11-21

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.60 - 2026-11-18

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.59 - 2026-11-17

- fix!: an analyzer set with an assembly compiled against another FSharp.Compiler.Service band than the host runs
  is refused at load, before any of it loads, instead of crashing on every file it analyses (AUTOMATION-1706). The
  band is major.minor: FCS stamps its full release in its AssemblyVersion (package 43.12.402 is 43.12.402.0), and the
  SDK 0.39.2 references 43.12.400 while running under 43.12.402, so an exact rule would refuse a working setup. Each
  analyzer DLL and the FSharp.Analyzers.SDK are read from metadata (`AnalyzerLoad.fcsReferenceOf`), nothing executed.
  A refused set reports ONE error under the ledger key `<analyzer-set>` (`FcsRefusalLedgerKey`) naming each
  assembly, its FCS and the host's, and every run fails with it until a rebuild lifts it; it has no cache key. A
  per-path reload is held to the same band. Breaking: `AnalyzersState.LoadedByPath` is replaced by
  `Load: AnalyzerSetLoad` (`Loaded of byPath | RefusedFcsMismatch`); `LoadedCount` is now a member derived from it.

## 0.7.0-alpha.58 - 2026-11-16

- build: `FsHotWatch.Core.dll` is no longer in this package's `lib/`: it ships in the FsHotWatch package, which this
  one depends on (AUTOMATION-1695). Consumers see no change.

## 0.7.0-alpha.57 - 2026-11-14

- feat: `AnalyzeRecords.RecordMode.Default` is `On`, no longer `Shadow` (AUTOMATION-1585, ADR-059 §39): a filed
  `analyze` record answers its key in place of a live analysis, a replayed check included. `Shadow` and `Off` are
  unchanged and still selectable; see the FsHotWatch.Cli changelog for the evidence and the config fallback.

- refactor: `AnalyzeNeeds.Comparison` has no `FirstSeen` case (AUTOMATION-1635). A comparison needs two analyses,
  so `compare` could never return it, yet `render` and `describe` had to answer it. `Shadow.Observe` now returns
  `Observed` (`FirstSeen | Compared of Comparison`). The log lines are unchanged.

- refactor: `AnalyzeNeeds.render` takes a `Disagreement` and returns the line, not a `Comparison` and a `string option`
  that was `None` exactly for `Agree` (AUTOMATION-1635). `Comparison` is now `Agree | Disagree of Disagreement`
  (`NeedKeyMoved | TodayKeyMoved`); `Shadow.Observe` logs only a `Disagree`. The log lines are unchanged.

- refactor: the analyzer set's once-per-batch read and the shadow's once-per-batch oracles match
  `DispatchBatchScope` instead of comparing a batch id with 0 (AUTOMATION-1635). Behaviour unchanged.

- fix: `ActionKey.create` refuses a key that names one file both by `Content` and by `Absent`
  (`KeyError.PresentAndAbsent`, in the bundled `FsHotWatch.Core`; AUTOMATION-1635). The two are different subjects in
  the canonical text, so the duplicate check let a key claim a file is there and is not. No producer builds one (a
  Need trace holds one answer per file); the canonical text of every accepted key is unchanged.

- refactor: `NeedTrace.isEmpty` is gone from the bundled `FsHotWatch.Core` (AUTOMATION-1635). Nothing called it, and an
  emptiness test invites a guard; `NeedTrace.needs` answers the same question where one is wanted.

- feat: the analyzer action as a Need trace, in shadow (AUTOMATION-1636, the S1/S2 pilot of ADR-059 §35). New:
  `AnalyzeNeeds`. On every analysis the plugin computes today's task key and also the trace of the action written
  with `action { Need.* }`. The action needs its file, the upstream outputs (check signatures, project options,
  analyzer set and config, threshold, host build) and the oracles (SDK, `DOTNET_ROOT`, `NUGET_PACKAGES`, tool manifest,
  platform). Each trace is compared with the same file's previous analysis in this process. When one key moved while
  the other held, the plugin logs at warning under `analyzers`:
  `need-shadow disagree file=<path> today=held|moved need=moved|held inputs=<what differs>`. An action that produced
  no trace logs `need-shadow error file=<path> reason=…`. The Need key decides nothing, and no existing key or record
  schema changes. The SDK and tool-manifest oracles are asked once per dispatch batch. The package
  carries `FsHotWatch.Core.dll` in `lib/` (Core is not a package of its own, AUTOMATION-1668); it gains no new
  package dependency.

- fix: an analyzers task-cache key names the host it was computed under (AUTOMATION-1629). An entry is stored after the
  host has filtered and promoted the findings, and the analyzers read the typed tree the compiler service built, yet the
  key named neither the checker build nor the analyzer SDK, and the host's own code only through an unnamed
  `plugin-version` literal. The key now names `AnalyzersPlugin.AnalyzerTaskSchema` (a hand-bumped constant standing where
  fshw's assembly would, per AUTOMATION-1616), the checker build (FCS and FSharp.Core exactly) and the analyzer SDK by
  release; fshw's own build is still not a term. A golden key test says to bump the constant. **One-time re-key:** the
  schema moves to `analyzers-merkle-v8`, so the first check after upgrading re-runs the analyzers on every file once.

- feat: each analysis is filed box-wide as an `analyze` record, many keys per file (AUTOMATION-1585, ADR-059 §37).
  The analyzers' shared task cache keeps one entry per file, so daemons at two trees evicted each other's analyses and
  every start at the other tree re-analysed (and demanded a live check of) each file the trees differ in. New:
  `AnalyzeRecords` (the key: the task key's terms plus the checker build, the project options, the analyzer SDK release,
  the toolchain and the hand-bumped `AnalyzeRecordSchema`; the record; the shadow comparison) and
  `AnalyzersPlugin.createRecorded`. Modes: `off`; `shadow` files and compares, never answering from a record; `on`
  answers from a record in place of a live analysis, a replayed check included. A record is filed only after a miss,
  and the task cache answers a file only once its record is filed (AUTOMATION-1609's rule).

## 0.7.0-alpha.56 - 2026-11-11

- AUTOMATION-1556: a timed-out run leaves a failing ledger entry on every file it covered


## 0.7.0-alpha.55 - 2026-11-02

- feat: `diagnostics` and `analyzer-findings` declare their reply schemas
  (`analyzers/diagnostics-v1`, and `AnalyzerFindings.ReplySchema`, the schema the findings reply
  already carried inside it). The new `AnalyzerReplies` module holds the `diagnostics` reply as a
  type (`Diagnostics`: its analyzer, file and finding counts), with the writer that produces the
  same JSON as before and a reader for it.

## 0.7.0-alpha.54 - 2026-11-01

- perf: the analyzer set is read and hashed once per dispatch batch, not once per file
  (AUTOMATION-1437). Reading every analyzer DLL was about 1.6 of 2.2 ms of each cache replay on
  this repository; a restart replaying 645 files now drains the analyzers in about 0.6 s, from
  1.3 s. A miss in a batch is keyed afresh before the analyzers run, as before.

## 0.7.0-alpha.53 - 2026-10-30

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
- build(deps): remove FSharp.Analyzers.SDK (was 0.39.2)

## 0.7.0-alpha.52 - 2026-10-30

- feat: the analyzers state is `ISkipsOutOfRepoFiles`. A replayed check of a NuGet `_content`
  source is answered without a live check (ADR-059 §17 step 3); the plugin never analyzes one.

## 0.7.0-alpha.51 - 2026-10-25

- **fix: FSharp.Compiler.Service is pinned exactly at `[43.12.402]`** (FSharp.Core at
  `[10.1.402]`) instead of floating within `43.*`, matching the FCS that
  FSharp.Analyzers.SDK-built analyzers are compiled against.

## 0.7.0-alpha.50 - 2026-10-25

- **feat: analyses are stamped, and served through `analyzer-findings`.** Each file's
  analysis records the inputs it was computed from (`AnalyzerFindings.AnalyzedFile`):
  source hash, analyzer-set identity, config-chain digest, and whether the check was typed.
  A cache replay is stamped with what its key named, and a timed-out analysis leaves no
  stamp. The `analyzer-findings` `Observe` command serves the stamps, the entries, the
  current model's expected files and the analyzer set on disk.
  `AnalyzerFindings.judge` turns a reply and a `DiskView` into `Current`, `Stale`,
  `Incomplete` or `Refused`. Findings now carry their analyzer `Code`.

## 0.7.0-alpha.49 - 2026-10-24

- fix: a config edit reaches an analyzer that caches its config in a static. When a
  `.editorconfig` or `fsharplint.json` the analyzers read changes on a warm daemon, the
  analyzer paths that read it (`fsharplint.json`: the FSharpLint shim; `.editorconfig`:
  every other analyzer) are reloaded into fresh load contexts before the next analysis;
  the others keep their Clients. Detection is over the repository's config set, so
  nested `.editorconfig` files do not cause reloads by themselves.
- fix: analyzers load into COLLECTIBLE load contexts, one Client per configured path.
  The SDK's `Client.LoadAnalyzers` never unloads what it loaded, so every reload
  (including the existing DLL-change reload) leaked the previous copy of the analyzer
  assemblies; a retired path is now unloaded, as is every path at handler teardown.

## 0.7.0-alpha.48 - 2026-10-16

- fix!: a #nowarn file no longer turns the evidence receipt red after an edit


## 0.7.0-alpha.47 - 2026-10-15

- fix: an analyzer message that names a referenced assembly read from a repository
  host's import store names it by the worktree path it was given as
  (`FileCheckResult.textToReal`), not by its store path.

## 0.7.0-alpha.46 - 2026-10-13

- fix: an analysis replayed from the task cache fills `DiagnosticsByFile` and
  `CrashesByFile` like a fresh analysis, so `diagnostics` and the next summary count a
  file served from the cache, crashes included.
- fix: when the whole analyzer pass raises on a file, the state records the crash entry
  the ledger holds for it, replacing that file's earlier entries; `diagnostics` and the
  summary count it.

## 0.7.0-alpha.45 - 2026-10-13

- fix: a cached analyzer result is no longer replayed after a type it depends on changes
  shape in an earlier file or a referenced project. The key's only cross-file input was the
  file's own compiler diagnostics, which stay the same when, say, a record becomes a union
  and the file still compiles; a typed analyzer then answers differently, and the cache
  served the old answer. The key now names the public shape of every symbol the file's
  check resolved outside the file (`used-signatures`). An upstream edit that changes only
  bodies, comments or line positions still hits. A file whose used signatures cannot be read
  has no key: its analyzers run and nothing is cached. Salt bumped to `analyzers-merkle-v7`,
  so every existing entry is re-run once.

## 0.7.0-alpha.44 - 2026-10-06

- feat: logging. Ignoring a `FileChecked` captured against a replaced project model is
  logged at Info, up from Debug.

## 0.7.0-alpha.43 - 2026-10-05

- fix: an analyzer that cannot walk the typed tree is a crash, not a silent pass. On a
  `MissingMethodException` or `TypeLoadException` (an analyzer package compiled against a
  different FSharp.Compiler.Service) the host withheld `CliContext.TypedTree` for the rest of
  the session and re-ran the file. The analyzer then returned no findings, and the verdict went
  green with its typed rules off. The typed tree is now offered on every file; such an analyzer
  raises on each one, and each raise is the `analyzer <name> crashed: …` Error finding, named once
  in the summary with its file count. Rebuild the analyzer package against this FCS to clear it.

## 0.7.0-alpha.42 - 2026-09-29

- Share JSON accessors, deadline parsing and run helpers; one scope-label key


## 0.7.0-alpha.41 - 2026-09-28

- coverage: AnalyzerIdentity.fs's Linux gap was the checkout's depth; cover it in any checkout


## 0.7.0-alpha.40 - 2026-09-26

- Changed: hosts `FSharp.Analyzers.SDK` 0.39 (was 0.37.2). The SDK's loader only
  loads an analyzer built against the host's SDK major.minor and skips the rest
  without an error, so analyzer packages must be built against SDK 0.39 to load:
  g-research `G-Research.FSharp.Analyzers` 0.25.0+, `FSharpLintAnalyzerShim`
  0.4.0-alpha.2+. A configured path that ends up loading zero analyzers is still
  refused at startup (`Analyzer path(s) loaded 0 analyzers`). With g-research
  0.25.0 all eleven of its typed-tree rules run on the typed tree this host
  offers, where 0.23.0 raised `MissingMethodException` on every file.
- build(deps): bump FSharp.Analyzers.SDK from 0.37.2 to 0.39.2

## 0.7.0-alpha.39 - 2026-09-25

- fix: an analyzer crash or finding on a suspect file is a checker fault, not a red


## 0.7.0-alpha.38 - 2026-09-25

- Changed: an analyzer that raises is a FAILURE, no longer a clean file. The SDK
  hands a raising analyzer's exception back as that analyzer's result, and the
  host folded it to "no findings" — so the gate went green with the rule silently
  off (g-research 0.23.0 raising `MissingMethodException` on every file under an
  FCS mismatch looked exactly like a clean tree). Each crash is now an Error
  finding at line 1 of the file, `analyzer <name> crashed: <exception type>:
  <message>` with the full exception as its detail; no failure threshold demotes
  it, so it reddens the verdict and names the analyzer in `reddenedBy`. The
  summary gains a crash tally that names each crashed analyzer once, with the
  number of files it crashed on and its first cause:
  `…, M findings (…), K analyzer crashes (<name> on N files: <cause>) — analyzer set <id>`,
  or `0 analyzer crashes` when none did. Crash findings are among the `M`
  findings. The daemon log records each crashed analyzer once, not once per file.

## 0.7.0-alpha.37 - 2026-09-24

- host: check identical worktrees once, under one virtual root
- host: scope logs, child environments and process-wide effects to a session


## 0.7.0-alpha.36 - 2026-09-23

- Changed: the analyzer summary states its evidence. It read
  `analyzed N files, M findings (…)`, and a run whose last file came from cache read
  `M findings (…) (cached)` — the same whether the stage examined the tree or
  replayed all of it, and naming no analyzer set. The summary now reads
  `analyzed N files, replayed R from cache, M findings (…) — analyzer set <id>`,
  where `<id>` is the head of the `analyzer-inputs` cache-key slot (or
  `unidentified (cache off)` when the set has no identity). That slot is the
  analyzer set's identity: a rebuilt analyzer with a new rule moves it and misses
  every entry cached under the old set — the existing DLL-swap tests cover this.

- Fixed: a phantom analyzer finding for a file the project model dropped. A
  rediscovery that removes a file clears that file's findings in every plugin
  ledger, and it clears them before the replacement model is published — so a
  `FileChecked` captured under the OLD model and still queued in the
  analyzers mailbox was folded afterwards and re-reported a finding about a file that is
  no longer part of the build. Nothing checks a dropped path again, so the
  finding stood until the daemon was restarted. The fold now applies
  TestPrune's rule: a result is analyzed only when it carries the generation of
  the model the host currently publishes as available. A file the new model
  still has is re-checked against it and republishes, so refusing costs it
  nothing.

## 0.7.0-alpha.35 - 2026-09-22

- analyzers: supply `CliContext.TypedTree` instead of always passing `None`.
  Every analyzer the host ran received `typedTree = None`, so any rule that
  reads the typed tree returned no findings — an analyzer that needs type
  information and gets `None` reports nothing rather than failing, so such a
  rule was silently disarmed while its own unit tests (which supply a typed
  tree) kept passing. The typed tree now comes from the check results'
  `ImplementationFile`. A checker built without `keepAssemblyContents` raises
  on that access, so it is guarded: such a host still analyzes, with
  typed-tree rules quiet and every other rule running. `createCliContext` and
  its cached reflection moved to module level so the reflection constructor —
  the FCS-version-mismatch workaround, and the part that could plausibly have
  rejected a real typed tree — is covered by a test that drives a genuine
  `FSharpImplementationFileContents` through it.

  The typed tree is WITHDRAWN for the rest of the session if an analyzer proves it
  cannot walk one. An analyzer package compiled against a different
  FSharp.Compiler.Service returns early while `TypedTree` is `None` and never
  touches the differing types; handed a real typed tree it raises
  `MissingMethodException`. MEASURED with g-research 0.23.0 against FCS 43.12.x:
  11 of 13 analyzers raise `Method not found:
  FSharp.Compiler.Symbols.FSharpType.get_BasicQualifiedName()`. The host now
  detects that, warns once naming the cause and the remedy, and re-runs without the
  typed tree — so a mismatched set keeps exactly the behaviour it had instead of
  reporting an assembly mismatch as findings about the file, while a set that CAN
  use a typed tree gets one.

## 0.7.0-alpha.34 - 2026-09-17

- Plugin handlers state what they read and what they commit (breaking plugin API)


## 0.7.0-alpha.33 - 2026-09-16

- the per-file cache key names two inputs that decide the verdict and
  were missing, so changing either can no longer replay an old result.
  `fail-on-severity`: entries are stored after promotion, so a Hint was a pass under one
  threshold and a failure under another behind the same key. `analyzer-config`: every
  `.editorconfig` (MGA `mga_*` keys) and `fsharplint.json` (the FSharpLint shim) between
  the repository root and the file. Salt bumped to `analyzers-merkle-v6`.

## 0.7.0-alpha.32 - 2026-09-16

- the per-file analyzer cache is keyed on the compiler's receipt,
  not on analyzer DLL bytes, so a fresh workspace HITS the shared store. fsc writes the
  portable PDB's absolute path into the PE, so a house-rules DLL built from identical
  source in two checkouts differed byte-for-byte and every fresh workspace missed.
  New internal module `AnalyzerIdentity`: a DLL whose PDB records documents under the
  repository root is `FirstParty`, keyed by (repo-relative document path, the PDB's
  own SHA-256 of that document), the assembly references and the producer `.fsproj`;
  anything else (the NuGet shim and its bundled dependencies) keeps the byte digest.
  Cache-key slot `analyzer-assemblies` (bytes) is replaced by `analyzer-inputs`
  (semantic identity); salt bumped to `analyzers-merkle-v5`, orphaning byte-keyed
  entries. Reload-if-stale still watches the raw-byte digest: a rebuild with an
  unchanged receipt is reloaded into the process and keeps its cache entries.
  Every in-repo document is re-hashed from disk; a refusal (source drifted since
  the build, missing or stale PDB, no producer project, output older than its
  project) turns the cache OFF for that event — the analyzers still run, nothing is
  read or written — with one warning per distinct refusal set, not one per file.

## 0.7.0-alpha.31 - 2026-09-15

- Finish: update SourceLink to fix CVE-2026-62900 restore failure


## 0.7.0-alpha.30 - 2026-09-04

- the analyzers cache key names its file — and the analyzer
  directories — REPO-RELATIVELY, so an analyzer verdict is shared between the
  workspaces of one repository. The analyzer assembly CONTENT hashes, the source and
  the FCS check signature are unchanged inputs. Salt bumped to `analyzers-merkle-v4`,
  orphaning the old absolute-path entries.

## 0.7.0-alpha.29 - 2026-09-01

- chore: rebuild against the updated FsHotWatch core dependency.

## 0.7.0-alpha.28 - 2026-09-01

- chore(deps): rebuild for the synchronized FsHotWatch.Cli dependency release.
## 0.7.0-alpha.27 - 2026-08-29

- Fix: keep analyzer timeout visible behind execution fence
- Fix: fence timed-out synchronous analyzers


## 0.7.0-alpha.26 - 2026-08-13

- fix: unblock the release — coverage floor with real headroom, versions rolled back
- Comment audit: cut AI thinking-out-loud from comments

- Comment audit: cut AI thinking-out-loud from comments


## 0.7.0-alpha.24 - 2026-08-11

- fix: **a promoted finding says `[promoted from warning]`, not `[warning]`.**
  `promoteIfFailing` turns a sub-error finding into an `Error` when it meets the failure
  threshold and prefixes the message with its ORIGINAL severity, so the provenance
  survives — that part is right and is unchanged. The wording was not: a record carrying
  `severity: error` whose message began `[warning]` reads as a contradiction rather than
  as a history. It cost real time — a build-blocking analyzer finding was triaged as
  non-urgent because the text said "warning" while the exit code said otherwise. Both
  facts were true; only the rendering made them look inconsistent.

## 0.7.0-alpha.23 - 2026-08-03

- chore(deps): update dev-tools + external dependencies
- chore: trim stale/historical comments to minimal current-state context


## 0.7.0-alpha.22 - 2026-07-15

- fix!: adapt to verdict-carrying terminals: `Failed` statuses carry a
  `RunVerdict` (summary + measured elapsed), and the deleted `CompleteWithSummary`
  side-channel is replaced by the verdict the terminal itself carries.

- fix!: adapt to core `RunVerdict`: completions carry the analyzer
  summary plus the measured per-file analysis duration.

## 0.7.0-alpha.21 - 2026-07-02

- fix: skip compile items that resolve outside the repo root (NuGet-injected `_content`, e.g. xunit.v3's `DefaultRunnerReporters.fs`). Running F# analyzers (FSharpLint via the shim) over such third-party sources crashed the analyzer host. `create` / `createWithSlowHook` now take a leading `repoRoot: string option`.

## 0.7.0-alpha.20 - 2026-06-24

- chore(deps): bump `FSharp.Analyzers.SDK` 0.36.0 → 0.37.2 (FCS 43.12.201).

## 0.7.0-alpha.19 - 2026-06-17

- fix: a long-lived (warm) daemon now **reloads** the analyzer assembly set when it
  changes on disk, instead of running the set it loaded once at startup. Adding a NEW
  custom analyzer (a new `.fs` + `<Compile>` entry, rebuilt) previously left the warm
  daemon running a stale assembly that lacked the new analyzer — it silently never ran
  and the gate reported green (observed twice in a downstream repo: a new analyzer
  reported 0 violations while it actually had 24). The plugin now tracks the content
  identity of the loaded analyzer assemblies and, at the start of each `FileChecked`,
  loads the current set into a fresh `Client` and swaps it in if the on-disk identity
  differs. Complements the alpha.18 cache-key fix (stale cached *results*) and the
  alpha.17 fail-loud guard (a *0*-analyzer load): this closes the remaining hole — a
  *partial* stale load that's merely missing a newly-added analyzer.

## 0.7.0-alpha.18 - 2026-06-17

- fix: the per-file analyzer cache key now folds in the **content identity** of the
  loaded analyzer assemblies (`analyzer-assemblies` merkle slot), not just the
  configured path strings. Previously a rebuilt analyzer DLL (rule changed / analyzer
  added) on an unchanged path replayed cached per-file verdicts — a long-lived daemon
  could report a real violation as CLEAN while a fresh daemon flagged it (stale-green
  false negative). The `plugin-version` slot is bumped to `analyzers-merkle-v3` so old
  path-only cache entries never match after upgrade. See `docs/adr-011`.

## 0.7.0-alpha.17 - 2026-06-17

- feat: the plugin now exposes per-path analyzer load counts (`LoadedByPath`) on its
  state, so the host can fail the gate when any configured analyzer path loads zero
  analyzers (per-path fail-loud guard) rather than silently passing.

## 0.7.0-alpha.16 - 2026-06-12

- chore: float `FSharp.Compiler.Service` via a `43.*` wildcard and rebuild to bundle the
  refreshed transitive dependencies.

## 0.7.0-alpha.15 - 2026-06-09

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.14 - 2026-06-02

- fix: the analyzer summary no longer reports a phantom finding/error count — the `N findings (N errors, …)` line now reflects real diagnostics, so a genuinely clean run can't display a non-zero error count that corresponds to no actual finding (a false-green in the display).

## 0.7.0-alpha.13 - 2026-05-28

- chore: refresh transitive dependencies (CommandTree 0.5.1, CoverageRatchet.Core 0.1.0-alpha.2, TestPrune.Core 4.0.2, FSharpLintAnalyzerShim 0.3.0-alpha.3 via the lint shim).

## 0.7.0-alpha.12 - 2026-05-04

- chore: dependency updates

## 0.7.0-alpha.11 - 2026-04-29

### Added

- **`failOnSeverity` parameter** on `AnalyzersPlugin.create` — promotes analyzer diagnostics at or above the given severity to error. Default: `Hint` (everything is fail-worthy). Configurable via `analyzers.failOnSeverity` in `.fshw.json` (parsed via `FsHotWatch.ErrorLedger.DiagnosticSeverity.fromString`); unknown strings are warned and ignored.
- **`§2a` content-merkle cache key.** AnalyzersPlugin's cache key is now a `merkleCacheKey` of `(plugin-version, analyzer-paths, file, source, fcs-signature)` — fully content-derived, independent of jj commit_id. Cross-file changes invalidate downstream caches via the `fcs-signature` slot (see core's `CheckCache.fcsCheckSignature`).
- **Synchronous analysis on terminal status.** Analysis now awaits inline so the framework's per-event capture window records `Errors` and `EmittedEvents` for §2a cache replay. Previously a fire-and-forget `Async.Start` race produced empty cache entries.

### Changed

- **BREAKING:** `create` no longer takes `getCommitId`. The parameter was unused under §2a's content-merkle keys; removed. New positional order: `analyzerPaths → timeoutSec → failOnSeverity`.
- `promoteIfFailing` simplified with an early-return; unknown `failOnSeverity` strings now log a warning instead of silently defaulting.

## 0.7.0-alpha.10 - 2026-04-26

### Changed

- Per-file error reporting now goes through `PluginCtxHelpers.reportOrClearFile` (core). No behavior change.

## 0.7.0-alpha.9 - 2026-04-25

### Added

- Per-event timeout. `create` accepts a new `timeoutSec: int option`;
  when analyzer work for a `FileChecked` event exceeds the timeout the run
  is recorded as `TimedOut` and the plugin continues with the next event.
  Timeouts are advisory — the orphan `client.RunAnalyzersSafely` call is
  not cancelled, only the result is discarded.

### Changed

- Emit a `"primary"` subtask with a descriptive label per `FileChecked` event,
  and a richer terminal summary of the form
  `analyzed N files, F findings (E errors, W warnings)`.

## 0.7.0-alpha.8 - 2026-04-23

- chore: bump upstream tool versions

## 0.7.0-alpha.7 (2026-04-22)

### Changed

- Extracted two pure helpers from `createCliContext` to enable deterministic
  unit tests for branches that the live-SDK integration tests used to hit
  nondeterministically:
  - `isKnownNonAnalyzerPrefix` — filter for the analyzer DLL exclusion
    list, lifted out of the `ExcludeFilter` closure.
  - `buildAnalyzerProjectOptions` — SDK-reflection that builds the
    `AnalyzerProjectOptions` instance, testable with `None` / throwing-ctor
    fixtures instead of requiring a real loaded SDK.
- `InternalsVisibleTo FsHotWatch.Tests` added so the unit tests can reach
  these helpers without bloating the package's public API.

---

## 0.5.0-alpha.1 (2026-04-12)

### Changed

- Run parse-only analyzers instead of skipping files without full type-check results — passes `null` for `checkResults` in `CliContext`, enabling syntax-only analyzers to run on all files

---

## 0.3.0-alpha.1 (2026-04-08)

Infrastructure release. No public API changes.

- Fix per-platform coverage threshold for `AnalyzersPlugin.fs` — macOS reports 83% branch coverage vs Linux 66% due to reflection-based `CliContext` branches
- Bump internal tooling: `coverageratchet` 0.10.0-alpha.1, `syncdocs` 0.10.0-alpha.1, `fssemantictagger` 0.10.0-alpha.1, `fsprojlint` 0.7.0-alpha.1

---

## 0.2.0-alpha.1 (2026-04-07)

Packaging and infrastructure release. No API changes.

- Add MIT license; add SourceLink; replace bespoke scripts with shared NuGet tools and reusable CI workflows

---

## 0.1.0-alpha.1 (2026-03-21)

Initial alpha release.

- F# analyzer host using reflection-based `CliContext` (FCS version mismatch workaround)

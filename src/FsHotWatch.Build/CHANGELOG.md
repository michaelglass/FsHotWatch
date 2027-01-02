# Changelog — FsHotWatch.Build

## Unreleased

## 0.7.0-alpha.68 - 2027-01-02

- fix: a finished build is stored under the key of the inputs it was launched with. It was stored under the key of the
  tree as it stood when the result arrived, so an edit saved while the build ran could replay "built (cached)" over
  outputs that never held it (FSHW-246).
- fix: the build key moves when a file a project's items name changes (`EmbeddedResource`, `Content`, `None`, an SDK's
  default `**/*.resx`), and when a file it imports changes: an explicit `<Import>`, or an outer `Directory.Build.props`
  the nearest one imports (FSHW-246).
- **BREAKING**: `BuildMsg.BuildDone` carries a fourth field, `launchedUnder`, the key its result may be stored under.

## 0.7.0-alpha.67 - 2027-01-01

- fix: a compile error's ledger entry holds in `detail` the line the build printed, which names the source file. The
  entry is filed under `<build>`, so nothing named it before (FSHW-225).

## 0.7.0-alpha.66 - 2026-12-29

- fix: a build tells the daemon while it waits in heavy-run's queue, so the daemon does not stop itself over it. A build
  command that holds heavy-run's output back until it ends cannot (FSHW-218).

## 0.7.0-alpha.65 - 2026-12-27

- fix: a build that fails without one error line about its inputs (stopped by heavy-run with exit 124, for one) is no
  longer stored and replayed, nor is one whose copy stayed unresolved after all retries (MSB3026). MSB4166, a build node
  that died, does not count as such a line. A failure with a compiler or MSBuild error is still replayed (FSHW-187).

## 0.7.0-alpha.64 - 2026-12-26

- fix: a build that ran out of its budget, was killed, or could not be run is no longer stored and replayed: the next
  check of the same tree builds again. A compile error is still replayed (FSHW-190).
- fix: a build whose budget ended while it waited in heavy-run's queue says "never ran: queued for N s" instead of
  "overran its budget" (FSHW-190).
- feat!: `BuildOutcome` has a new case, `BuildStopped`, for a build that reached no answer (FSHW-190).

## 0.7.0-alpha.63 - 2026-12-24

- fix: a build re-stamps only the repository's own inputs edited while the build before it ran, never a package source
  in the shared NuGet cache (FSHW-131).

## 0.7.0-alpha.62 - 2026-12-19

- fix: a build refused over stale artifacts names each one in its status, its error and its log: the artifact's path,
  when it was built, and the newer input. The summary line names the projects (FSHW-95).
- feat!: `StaleArtifact` and `StaleReason` moved to the core package's `StaleArtifacts` module, and
  `DllOlderThanSources` became `DllOlderThanSource`, which carries both files (FSHW-95).

## 0.7.0-alpha.61 - 2026-11-30

- feat: after a build that did not overrun, its restore and per-project compile times are read from its binary log
  and appended to `.fshw/build-timings.jsonl` (AUTOMATION-2043, ADR-083), where a run record finds them.

## 0.7.0-alpha.60 - 2026-11-22

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.59 - 2026-11-21

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.58 - 2026-11-18

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.57 - 2026-11-17

- chore: rebuild to bundle updated dependencies


## 0.7.0-alpha.56 - 2026-11-16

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


## 0.7.0-alpha.55 - 2026-11-09

- fix: a stale published reference assembly no longer gives up after one rebuild (AUTOMATION-1518). A
  repair recompiles the project's dependents, which can leave their own reference assemblies behind, so
  a version bump over an incremental tree went 10, 7, 1 stale and failed `1 stale artifacts`. The build
  now repeats until the copies settle, bounded by the graph's project count, and says so when they do
  not.
- fix: a stale-artifact red is no longer stored in the task cache (AUTOMATION-1518). It describes the
  outputs, which the input merkle cannot see, so after `bin/` and `obj/` were deleted it replayed as
  `1 stale artifacts (cached)` until the cache was removed.

## 0.7.0-alpha.54 - 2026-11-08

- fix: a warm `fshw check` no longer runs a second, no-op `dotnet build` after every edit
  (AUTOMATION-1512). The check's scan re-announces every registered source while the watcher's
  build of the same edit is still running; the plugin buffered that announcement and built again
  once the first build finished, which cost about 4 s per warm check here and left the build span
  reading "39 projects up to date" for a build that had recompiled a project. A change buffered
  behind a build that passed is now dropped when every file it names was written before that build
  started. A write during the build, a project or solution change, a missing file, a whole-second
  mtime and a pending `force-rebuild` still build.
- fix: a stale published reference assembly (`obj/<cfg>/<tfm>/ref/`) is repaired and the build runs
  again (AUTOMATION-1498). The F# compiler can leave the reference-assembly MVID unchanged across a
  real API change, so MSBuild skips the copy and dependents compile against the old API: FS0003 on
  correct code, or a dependent never recompiled. The plugin now copies `refint` over a stale `ref`
  before a build, rebuilds once when the build itself left one stale, refuses a build that still
  leaves one, and never replays a cached result over one. ADR-065.

## 0.7.0-alpha.53 - 2026-11-02

- feat: `build-status` and `force-rebuild` declare their reply schemas (`build/build-status-v1`,
  `build/force-rebuild-v1`). The new `BuildReplies` module holds each reply as a type
  (`BuildStatus` is `Passed`, `Failed` or `NotRun`; `ForceRebuild` is `Forced`), with the
  writer that produces the same JSON as before and a reader for it.

## 0.7.0-alpha.52 - 2026-10-31

- fix: a build that overran its `timeoutSec` reports the AWAKE time its budget counts, not the
  wall time (AUTOMATION-1391). A build stopped across a host suspension read "overran its 1200s
  budget after 1680.9s" for a run that was 1201s awake. When the host slept while it ran, the
  report now names the awake time, the wall time and the gap.

## 0.7.0-alpha.51 - 2026-10-30

- docs: `buildTemplate`'s placeholder is `{project}`, substituted once per root project, not
  `{projects}`. The READMEs named `{projects}`, which a template build passes through to the
  command verbatim. They now also say which roots a template builds (affected non-test projects
  that no other affected non-test project depends on) and that a test-file-only change still
  builds (ADR-012). `BuildPlugin.TemplatePlaceholder` names the token, and a test pins both
  READMEs to it (AUTOMATION-1418).

- build: package versions come from Directory.Packages.props (Central Package Management, now
  repo-wide; AUTOMATION-1367). A packed FSharp.Core (and, where referenced, FSharp.Compiler.Service)
  dependency is a floor at the same exact pin (>= 10.1.402, >= 43.12.402) rather than an `[x]` range,
  as TestPrune's packages already declare it.

## 0.7.0-alpha.50 - 2026-10-28

- feat: in a repository host, a build holds one of the host's process slots while it
  runs (ADR-052, AUTOMATION-682). Builds and test hosts now take turns at the same
  bound, so two sessions' builds no longer run on top of the test hosts the bound has
  already admitted. A template build holds one slot for all its roots. The slot is given
  back however the build ends. A per-worktree daemon builds exactly as before.

## 0.7.0-alpha.49 - 2026-10-25

- chore: FSharp.Core is pinned exactly at `[10.1.402]` instead of floating within `10.1.*`.

## 0.7.0-alpha.48 - 2026-10-25

- Finish: AUTOMATION-1313 fshw findings: tree-bound analyzer findings with codes


## 0.7.0-alpha.47 - 2026-10-18

- style(lint): enable canBeReplacedWithComposition


## 0.7.0-alpha.46 - 2026-10-16

- fix: an edit made while a build is running is recompiled by the next build. That build may
  have read the file before the edit and still written its output after it, so the output
  looked newer than the source and MSBuild skipped the project on every later build, leaving
  an assembly compiled from code no longer on disk. Before launching a build, the plugin now
  re-stamps every owed input written since the previous build started, so MSBuild recompiles
  it. The re-stamp changes no content, so it raises no file event.

## 0.7.0-alpha.45 - 2026-10-05

- fix: an overrunning build's report names the process tree it killed on a loaded box. The
  teardown's `ps` read now has the 10 s teardown budget instead of 3 s, which a busy box
  could miss, leaving the report with "tree termination UNKNOWN".

## 0.7.0-alpha.44 - 2026-09-29

- An overrunning build names the MSBuild targets that were running, whatever console
  verbosity the configured command uses. For a command line that invokes `dotnet`,
  fshw attaches its own binary log through `MSBUILD_LOGGING_ARGS`
  (one file per MSBuild invocation, in a fresh directory under the system temp
  directory that is deleted when the build is done; never under `.fshw/`) unless that
  variable is already set, or this process has SIGINT ignored, which every build
  would inherit. On overrun it interrupts the build (SIGINT, 15 s grace) so MSBuild
  cancels and writes the log, then replays it with `dotnet msbuild <binlog>`. The
  report lists each in-flight target with its project and how long it had run, and
  the summary leads with the innermost one. When no log could be read, it says why.
  The overrun report is now always the first error entry, ahead of the cancellation
  errors MSBuild prints.
- The node-reuse line of the overrun report says when fshw set no
  `MSBUILDDISABLENODEREUSE` because the command never names `dotnet`.

## 0.7.0-alpha.43 - 2026-09-29

- A failed build now reports what failed instead of its first output line. The status
  line and the error ledger lead with the build's MSBuild `error XX####:` lines (positioned
  or not, e.g. `MSBUILD : error FS0039: …` or `Lib.fsproj : error NU1101: …`), or with its
  last 20 output lines when it printed none, followed by `exit code N`. Previously a build
  that failed without a positioned diagnostic was reported as
  `Build failed: Determining projects to restore...`. `decideBuildOutcome` takes the exit
  code (`int option`); a failure with one carries this description ahead of the raw output
  in `BuildFailed`. New: `describeBuildFailure`.

## 0.7.0-alpha.42 - 2026-09-25

- TestPrune: a BuildSucceeded during a held tests lane queues its re-run without selecting


## 0.7.0-alpha.41 - 2026-09-25

- coverage: BuildPlugin, RunOnceCheck, RunOnceOutput and AnalyzersPlugin meet their macOS floors


## 0.7.0-alpha.40 - 2026-09-24

- (breaking) A passed build no longer reports "built N projects" for every project
  MSBuild visited. It says `rebuilt R of N projects`, or `N projects up to date` when it
  re-emitted nothing. R counts the outputs named in the build's `Project -> path.dll` lines
  that were written after the build started. On a one-file edit to a test file in a
  19-project solution, it used to say "built 19 projects" when one project was rebuilt.
  `BuildOutcome.BuildPassed` now carries `rebuilt: int option`; `None` means not measured.

## 0.7.0-alpha.39 - 2026-09-23

- A build that overruns its `timeoutSec` budget now reports what it was doing instead of
  "timed out after Ns". The status line names the command (or the `buildTemplate` root),
  the budget, and whether the tree is gone, LEAKED (naming the survivors) or UNKNOWN. The
  error entry adds where the budget is set in `.fshw.json`, the finished and queued template
  roots with their times, the last project MSBuild reported finishing, the last output line,
  the `MSBUILDDISABLENODEREUSE` value fshw set for the child, every pid and command the kill
  was aimed at, what the kill call did, and which of those processes were still alive after it.

- (breaking) Fix: a `force-rebuild` request is no longer spent by a build that was already
  in flight when it arrived. That build read its inputs and wrote `bin/` before the request,
  yet its completion cleared the flag, so the next lookup replayed the cache the request
  existed to refuse. `BuildState.ForceRebuild` is now a `ForceRebuildStamp`: requests count
  up, a launched build records the count it launched under, and its completion spends no
  newer request. A refused claim launches nothing and answers nothing.

## 0.7.0-alpha.38 - 2026-09-20

- Drop private-tracker references from comments and docs


## 0.7.0-alpha.37 - 2026-09-18

- A build that FAILED mints `CompletedBuildFailure` for the model it failed under, so a
  daemon whose build is red can answer a verdict wait instead of blocking on a run that
  will never happen. A build that passed mints none: the runs it enables earn that. A
  failure under no observed model earns nothing — it says nothing about the graded model.

- (breaking) `force-rebuild` is owner state. `BuildState` gains `ForceRebuild`, set by the
  new `ForceRebuildRequested` message and spent by a build that actually ran; the command
  replies once that state is committed. The cache key reads `ForceRebuild` and
  `ActiveTestRuns` from the state it is given instead of closure copies.
- Fix: a change whose build claim meets a finished build that has not yet folded its result
  is kept and built by that result, instead of being dropped ("Skipping: build already in
  progress").

## 0.7.0-alpha.36 - 2026-09-17

- docs: reword comments and docs left ungrammatical by removing private references
- Plugin handlers state what they read and what they commit (breaking plugin API)

## 0.7.0-alpha.35 - 2026-09-15

- Finish: update SourceLink to fix CVE-2026-62900 restore failure

## 0.7.0-alpha.34 - 2026-09-06

- Fix: stop the CLI prescribing a merge policy it does not own

## 0.7.0-alpha.33 - 2026-09-01

- Fix: fairly serialize builds and test hosts

## 0.7.0-alpha.32 - 2026-09-01

- chore(deps): rebuild for the synchronized FsHotWatch.Cli dependency release.
## 0.7.0-alpha.31 - 2026-08-31

- Case 1: artifact freshness is now enforced in production. A stored
  build success is never replayed over a missing DLL, an authored source newer than
  its DLL, or a dependency copy that the producer has moved past. A nominally
  successful build that leaves any of those attributable findings now becomes
  `BuildArtifactsStale` instead of minting a success for the same cache key. The old
  report-only observation flag remains accepted by `createWith` for source
  compatibility but no longer disables the invariant; the daemon uses `create`.
- A pending dependency copy is content-checked after the real build. Byte-identical
  output with metadata drift remains green; different or unreadable bytes fail closed.
  Repair controls remain pinned: a build that actually emits the DLL or settles the
  copy returns to ordinary cached replay on the next dispatch.

## 0.7.0-alpha.30 - 2026-08-30

- a nominally successful build now resolves each `MSB3026`
  retry warning against the source and destination bytes after MSBuild exits. A
  destination that is missing, unreadable, or still different fails the build
  with both paths; a later retry that produced matching bytes remains a success.
  Other build warnings retain their existing policy.

## 0.7.0-alpha.29 - 2026-08-29

- fix: defer file-change builds while a TestPrune run is active. Coverage hosts
  instrument output assemblies in place; treating those transient writes as an
  artifact-copy replay miss could launch MSBuild into the live test process and
  crash it. The build plugin now tracks test-run lifecycle IDs, preserves every
  observed change, and launches the owed build after the last matching
  `TestRunCompleted` event. Test lifecycle notifications themselves never read
  the build cache, and cache lookup is bypassed while a run is active; otherwise
  replaying `BuildCompleted` starts another TestPrune run and forms an infinite
  lifecycle/cache feedback loop.

## 0.7.0-alpha.28 - 2026-08-26

- **a cache replay is now refused over a dependency copy the build still
  owes** — the class the wedge is actually made of, and the one this plugin could not see.
  Everything the gate asked before was about a project's OWN assembly (is it there, is it
  older than its sources). The refusals that blocked real merges named something else: a
  dependency assembly that had not been copied into a test project's output directory,
  after a working-copy flip refreshed `src/**` and the build then REPLAYED
  `built N projects (cached)` so nothing ever made the copy. The predicate moved into core
  (`OutputCopyFreshness`), so `FsHotWatch.Build` no longer has to depend on
  `FsHotWatch.TestPrune` to ask it.

  It gates on MSBuild's own incremental-copy predicate (same size AND same mtime), not on
  the bytes, and that is a deliberate scope boundary rather than an oversight. MEASURED: a
  copy left behind by a refreshed producer is re-emitted by a plain `dotnet build`; a copy
  that differs in BYTES at equal size and mtime is skipped by that same build and left
  exactly as it was. Gating a cache on the second class would buy a rebuild that provably
  cannot fix it, on every lookup, for ever — the rebuild-every-time regression this
  gate must not introduce, reached from the opposite direction.

  Like the missing-output arm, refusing a replay reddens nothing (it returns `None` from
  the cache key, the same bypass `force-rebuild` uses), so this blocks in BOTH modes —
  `artifactGateReddens = false` does not switch it off, which is how the previous two
  gates in this file came to be inert in every live daemon.
- `unrepairedCopies` is the floor that makes the new refusal terminate — a
  copy a build RAN and did not settle stops justifying a bypass, so it is worth at most ONE
  extra build. The cold path is also where the byte comparison earns its cost: a copy the
  build left pending is reported either as harmless (the bytes match; only size-or-mtime
  bookkeeping disagrees) or as the class no re-run can fix, with the two remedies that were
  measured to work — `dotnet build --no-incremental`, or delete the named copy and build
  again.
- the plugin now logs how many dependency copies it examined, once per
  instance. Two gates in this file examined NOTHING in every live daemon for two releases
  while every test stayed green; a count is the one reading that tells that apart from a
  healthy tree from the outside. Measured on this repo: `artifact copy check: 33 dependency
  copies across 10 consumer project(s) of 11 in the graph`.

## 0.7.0-alpha.27 - 2026-08-23

- **a cache replay is now actually refused over a MISSING build output
  — in the daemon, where it never was.** The replay gate shipped correct and inert: the
  daemon constructs this plugin with `artifactGateReddens = false`,
  the arbiter returned `[]` unconditionally in that mode, and every lookup fell through
  to the merkle. One consuming repo's log holds **820** `artifact-gate (report-only)`
  findings, all discarded, including runs where the canonical DLL was simply absent —
  so `built N projects (cached)` kept being asserted about outputs that did not exist.
  Refusing a replay cannot turn anything red (it returns `None` from the cache key —
  the same bypass `force-rebuild` uses, costing one real build whose own result decides
  the colour), so the flag that holds back the *mtime* reading has no jurisdiction over
  a file that is not there. `DllOlderThanSources` stays behind `artifactGateReddens`;
  `DllMissing` now blocks a replay in both modes. Highest-frequency instance closed:
  the first `check` in a brand-new `jj workspace add`, whose sources hash identically
  to the workspace whose entry it hits and whose `bin/` has never existed.
- a build that reports success and produces no output for a project
  stops that project justifying a bypass, so the new refusal is worth at most **one**
  extra build per unproduced output rather than a rebuild-every-time regression. Said
  out loud the first time each one appears — a project in the graph that the build
  command's solution does not contain is a finding nothing else was reporting.

## 0.7.0-alpha.26 - 2026-08-23

- no behaviour change here, but the artifact gate this plugin owns can
  now be believed about a quiescent tree — core's `GetMaxSourceMtime` no longer reads
  MSBuild's regenerated `obj/` compile items as source edits. `artifactGateReddens` is
  still `false` in the daemon; promotion waits on one observation window against the
  corrected reading. See [ADR-015](../../docs/adr-015-a-compile-item-is-not-an-edit.md).

## 0.7.0-alpha.25 - 2026-08-19

- give the artifact gate a real path, and keep it report-only

## 0.7.0-alpha.24 - 2026-08-18

- refactor: **artifact freshness is decided by ONE walk over the project graph**, not
  two. `verifyArtifactsFresh` (which drives the post-build demotion and the cache-replay
  gate) and `artifactCoverageGap` (the floor that says how much of the tree the gate could
  actually examine) each carried their own copy of the same three-way rule — including the
  non-obvious part, that a derivable path whose DLL is *missing* was examined, because
  that IS the finding. The code said so out loud ("Mirrors `verifyArtifactsFresh`'s own
  walk exactly"). Two copies of a rule that must agree is exactly how this gate degrades
  quietly: the stale list goes empty because nothing could be looked at, while the floor
  meant to catch that has drifted about what "looked at" means. Both are now
  `List.choose`d out of a single classification. `artifactCoverageGap` keeps its
  signature and its behaviour; no message text changed.

## 0.7.0-alpha.23 - 2026-08-18

- fix: **the cache-replay gate covers every event that reads the cache** (QA rework). The gate added in `0.7.0-alpha.22` — and `force-rebuild` before it
  — matched `FileChanged` alone. A build plugin configured with
  `dependsOn` BUFFERS file changes until its dependencies report and starts its build from
  the `CommandCompleted` that satisfies the last one, so in exactly those repos the only
  lookup that decides whether a build runs fell through to an ungated key: neither
  `confirm`'s forced rebuild nor the artifact re-verification applied. Only the `Custom`
  store arm is now exempt, so a recovered build is still cached immediately.

- add: **`BuildPlugin.artifactCoverageGap`, a floor under the freshness check.**
  `verifyArtifactsFresh` returns the projects it found stale, and "nothing is stale" is the
  same value as "nothing could be examined" — so a graph that stops yielding build outputs
  turns the whole guard off while every run stays green. The gap is now reported (once per
  plugin instance, on the `build` log channel at warn level) naming each project and why:
  no build output could be located, or no source was on disk to compare one against. It
  REPORTS rather than refuses — bypassing the cache for a tree it cannot examine would
  wedge that repo into rebuilding every time.

  **This is not hypothetical, and reading it matters more than the two fixes above.** A
  TargetFramework reaches the project graph only through `ProjectGraph.RegisterFromFsproj`,
  which has zero callers outside tests; the daemon registers every project through
  `RegisterProject` (from Ionide's MSBuild evaluation), which records sources and
  references and no framework. So `GetCanonicalDllPath` answers `None` for every project in
  a live daemon, and this plugin's artifact freshness — the replay gate AND the post-build
  `BuildPassed` → `BuildArtifactsStale` demotion — has never examined a single artifact
  outside the test suite. Making the graph carry MSBuild's real target path is the fix;
  it turns on a demotion path that has never run against a real repo, so it wants its own
  change and its own canary rather than a quiet ride here.

- fix: **the build inputs merkle hashes MSBuild's implicit imports** (case 2). `Directory.Build.props`, `Directory.Build.targets` and
  `Directory.Packages.props` are inputs to every project beneath them and appeared in
  neither list the merkle hashed — they are not compile items and not projects. A
  `<Compile Include=…>` added there gave the repo a new file while the key stayed
  byte-identical, so the task cache replayed `built N projects (cached)`, nothing
  compiled the file, and the `[fcs]` error beside it was real. Resolved per project by
  MSBuild's own nearest-ancestor rule, so a file MSBuild would not import cannot
  invalidate a build it could not have affected. **Existing build cache entries orphan on
  upgrade** — they vouched for inputs they never hashed.

## 0.7.0-alpha.22 - 2026-08-17

- fix: re-verify artifacts at cache-REPLAY time, so a cache hit can never assert
  freshness it has not confirmed

## 0.7.0-alpha.21 - 2026-08-13

- fix: unblock the release — coverage floor with real headroom, versions rolled back
- Comment audit: cut AI thinking-out-loud from comments

- Comment audit: cut AI thinking-out-loud from comments

## 0.7.0-alpha.19 - 2026-08-06

- confirm: force a REAL build — a cache hit must not assert freshness it never verified

## 0.7.0-alpha.18 - 2026-08-03

- chore(deps): update dev-tools + external dependencies
- chore: trim stale/historical comments to minimal current-state context

## 0.7.0-alpha.17 - 2026-07-15

- fix!: adapt to the core `RunClaim` / verdict-carrying terminals: the
  build's `RunExclusive` claim is handled explicitly, and `Running` is reported by the
  framework at the claim.
- refactor!: `BuildDone` drops its `summary` field. It was dead on two of its three arms
  (both crash paths built a `$"build crashed: …"` summary nothing ever consumed) and
  shadowed on the third. The handler now derives the summary from the outcome via the same
  pure `buildSummary` helper the worker logs with, so the log line and the status verdict
  cannot disagree.

- fix!: adapt to core `RunVerdict`: the build's `Completed` status
  carries its verdict — "built N projects" + the measured build duration — via an
  extended `BuildDone` message; build crashes carry an explicit crash summary.

- fix: build spawns go through the single, always-bounded
  `ProcessHelper.runProcess` (`ProcessBounds.silent buildTimeout`). A build is a
  SILENT child — `dotnet build -v q` prints nothing until it finishes, and a
  `sh -c "dotnet build 2> log; cat log"` wrapper buffers everything to the end —
  so output cannot prove liveness and no launch deadline is applied (one would
  false-kill a healthy slow build). What it DOES gain is the polled-exit and the
  bounded post-exit drain: a build whose grandchild MSBuild node holds the
  inherited stdout pipe after the child exits no longer wedges the daemon.

## 0.7.0-alpha.16 - 2026-06-30

- refactor: collapse the now-degenerate single-case `BuildPhase` union into the
  `BuildState` record. After `WaitingForBatchPhase` was removed in alpha.15, the
  union had a single `IdlePhase` case; its payload now lives directly on
  `BuildState` as `PendingFiles` and `LastBuild`. Internal state shape only — no
  behavioural change — but `BuildPhase` is removed from the public surface.

## 0.7.0-alpha.15 - 2026-06-24

- fix: a test-file-only change now runs a real build instead of skipping MSBuild and waiting for FCS's `BatchChecked` signal. The skip emitted `BuildSucceeded` on the in-memory type-check alone, so the on-disk test DLL was never re-emitted — and `test-prune`'s `dotnet run --no-build` then executed the **stale** binary, reporting a false green for a freshly-edited test. Every source change (test files included) now drives MSBuild so the DLL is re-emitted and `verifyArtifactsFresh` runs before `BuildSucceeded`. `WaitingForBatchPhase` is removed (`BuildPhase` collapses to a single `IdlePhase`); the plugin no longer subscribes to `BatchChecked`. See ADR-012 (amends ADR-002).

## 0.7.0-alpha.14 - 2026-06-17

- fix: surface per-project stale-artifact detail in the live build log.
- docs: README early-alpha status-note pass.

## 0.7.0-alpha.13 - 2026-06-08

- fix: content-hash build inputs so mtime-preserving edits invalidate the cache. `BuildInputsHasher.hashFile` previously memoized the content hash under `(path, mtime)`; an `rsync -a` / `cp -p` / branch-switch / in-place rewrite that preserves mtime returned the stale hash, so the build merkle never moved and a stale `BuildDone` (an FS1178 phantom) replayed forever. Every input is now content-hashed on each Compute — mtime is never trusted as a content oracle.

## 0.7.0-alpha.12 - 2026-05-28

- chore: refresh transitive dependencies (CommandTree 0.5.1, CoverageRatchet.Core 0.1.0-alpha.2, TestPrune.Core 4.0.2, FSharpLintAnalyzerShim 0.3.0-alpha.3 via the lint shim).

## 0.7.0-alpha.11 - 2026-05-04

- feat: `BuildOutcome.BuildArtifactsStale` — new variant emitted when MSBuild reports success but canonical DLLs are missing or older than their newest source; downstream plugins can trust `BuildSucceeded` as a guarantee of artifact freshness
- feat: `StaleArtifact` / `StaleReason` types carry structured diagnostics for stale-artifact reporting
- refactor: `ProjectDirtyTracker` removed; staleness now enforced inline by BuildPlugin post-build verification

## 0.7.0-alpha.10 - 2026-04-29

### Added

- **Post-build artifact verification.** A successful `BuildPassed` outcome now means every project's compiled DLL is fresh relative to its sources. The async worker walks `graph.GetAllProjects()` after `decideBuildOutcome` returns `BuildPassed` and demotes to `BuildArtifactsStale` whenever the canonical DLL is missing or older than the newest source — catching MSBuild's incremental cache silently failing to update artifacts. Downstream plugins (TestPrune, etc.) can therefore trust `BuildSucceeded` as a guarantee of artifact freshness and drop their own staleness logic.
- **`StaleArtifact` / `StaleReason` types** carry the structured diagnostic so cache replay reproduces the same per-project messages deterministically.
- **`formatStaleArtifact` / `staleDiagnostic`** format the typed stale list into the human-readable error-ledger entry.

### Changed

- **BREAKING:** `BuildOutcome` gained a third case, `BuildArtifactsStale of stale: StaleArtifact list * output: string`. Pattern-match exhaustiveness will fail for callers that previously handled only `BuildPassed | BuildOutputFailed`.
- **BREAKING:** `create` no longer takes `dirtyTracker`. With staleness enforced inline by post-build verification, the dirty-bit handoff between BuildPlugin and TestPrunePlugin is no longer needed. Drops the 9th positional argument (was: `... dependsOn → timeoutSec → dirtyTracker`; now `... dependsOn → timeoutSec`).
- **BREAKING:** `create` no longer takes `getCommitId`. The parameter was unused under §2a's content-merkle keys; removed. New positional order drops the 8th argument (was: `... dependsOn → getCommitId → timeoutSec → dirtyTracker`; now `... dependsOn → timeoutSec`).

### Removed

- `markDirty` / `clearFreshProjects` plumbing for the dirty tracker. Replaced by post-build mtime verification.

### Fixed

- **Cold-start cache bypass.** BuildPlugin's cache key returns `None` until the first build completes in the daemon session, so a stale on-disk entry from a prior session can't pre-empt the cold-start build.
- **Skip cache for `FileChecked` events.** BuildPlugin no longer reads/writes the task cache for `FileChecked` events — only for `FileChanged`. `FileChecked` doesn't drive the build path and the cache lookup was producing spurious hit/miss noise.

## 0.7.0-alpha.9 - 2026-04-26

### Added

- **`formatSilentFailureDiagnostic`** — surfaces exit code, output size, and any `Time Elapsed` tail when `dotnet build` exits non-zero with no parseable diagnostics (typically MSBuild bailing during evaluation/restore).

### Changed

- The MSBUILDDISABLENODEREUSE env injection moved to `ProcessHelper.runProcessWithTimeout` (core), so the build plugin no longer maintains its own copy. Behavior is identical from the caller's perspective.

## 0.7.0-alpha.8 - 2026-04-25

### Fixed

- **Skip-for-test-files-only path no longer races FCS.** When `SourceChanged`
  carries only test files, the build plugin used to emit `BuildSucceeded`
  immediately. Downstream test-prune dispatched off stale `AffectedTests`
  before FCS finished checking the changed file, so partial test runs were
  silently skipped. Plugin now subscribes to `FileChecked`, transitions into
  a new `WaitingForFcsPhase` carrying the awaiting set (path-normalized via
  `Path.GetFullPath`), and emits `BuildSucceeded` only when every changed
  file has produced a `FileChecked`.

### Changed

- **BREAKING:** `BuildPhase` DU gains a `WaitingForFcsPhase` variant.
  Consumers that pattern-match `BuildPhase` must add a case for it.
- Subscriptions: build plugin now subscribes to `SubscribeFileChecked` in
  addition to `SubscribeFileChanged`.
- Timeout-handling: build failures induced by exceeding the configured
  `timeoutSec` are reported via the `ProcessOutcome.TimedOut` case
  (replacing the prior `output.StartsWith TimedOutPrefix` heuristic).
- Emit a `build failed: N errors` summary on the failure path (previously the
  failure case relied on the now-removed last-log-line summary fallback).

## 0.7.0-alpha.7 - 2026-04-23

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

## 0.1.0-alpha.3 (2026-04-02)

- Build plugin now reports parsed MSBuild diagnostics via new `BuildDiagnostics.parseMSBuildDiagnostics` — structured `ErrorEntry` items with severity, file, line, column instead of raw text

---

## 0.1.0-alpha.2 (2026-03-28)

- **Breaking:** `BuildPlugin.create` gains required `dependsOn: string list` parameter (pass `[]` for no dependencies)
- **Breaking:** `BuildState` gains `SatisfiedDeps` and `PendingFiles` fields
- Build dependency ordering — build waits for named `CommandCompleted` events before starting

### Migration from 0.1.0-alpha.1

```fsharp
// BuildPlugin.create: add dependsOn parameter
BuildPlugin.create(buildTemplate, dependsOn = [])
```

Config file changes:
```jsonc
// "build" can now be an array of build steps:
"build": [{ "command": "dotnet", "args": "build", "dependsOn": [] }]
```

---

## 0.1.0-alpha.1 (2026-03-21)

Initial alpha release.

- Build plugin wrapping `dotnet build` with concurrent-build guard

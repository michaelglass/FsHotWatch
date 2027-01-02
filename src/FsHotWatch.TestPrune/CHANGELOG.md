# Changelog — FsHotWatch.TestPrune

## Unreleased

- fix: an edit to any overload, an `open`, a module-level `do`, a pattern `let` or a module attribute selects the tests
  that reach it (TestPrune.Core, AUTOMATION-1572). The index is rebuilt once. **KEY CHANGE:** `AnalysisSchema` is
  `fshw-testprune-analysis-semantics-v4`, so each file is analysed again once.
- feat: trace selection in shadow compares each environment variable a test read with what the test's project is launched
  with now: the environment its runs inherit, under the project's own `environment` (AUTOMATION-1573).

## 0.13.0-alpha.141 - 2027-01-02

- feat: `tests.projects[].starvation` takes `"onTimeout": "rerun-tests"` (ADR-085, FSHW-231). When every failure of a
  project ended at a time limit, exactly those tests run once more, by themselves, after the rest of the run, and the
  project is green only when they pass there. A failed assertion is never run again. `<Project>.timeout-rerun.json` in the
  run directory names each test with both durations and the load during the first attempt.
- BREAKING (API): `TestConfig.Starvation` is a `Starvation.Declared option`, and `Starvation.Policy.parse` is
  `Starvation.Declared.parse`.

## 0.13.0-alpha.140 - 2027-01-01

- fix: the additive-model shadow compares the whole project model, not the projects checked so far (FSHW-229). At a cold
  start it named every project not yet checked as removed, so it never judged a change that adds a source file. It now
  judges once the index is sealed at the tree: as the run completes, or at the next seal when the scan outlasts the run,
  after an `additive shadow deferred: …` line. It no longer delays the launch, and still changes no selection.
- feat: `additive-model: not-judged reason=no-retained-baseline` now says how many retained baselines could not be read,
  and why the newest could not. `no-project-model` is a new reason (FSHW-229).
- feat!: `AdditiveModelChange.ObservedShape` and `ObservedShapes` are gone; `AdditiveShadow.shapesIn` reads the shapes
  from the project graph (FSHW-229).

## 0.13.0-alpha.139 - 2026-12-29

- feat: when the box baseline refuses a project because its declared reads moved, the `box-baseline: adopted tree …` line
  names each one that changed, was added or went away: `(declared [CHANGELOG.md changed, docs/a.md added])` (FSHW-213). It
  said `(declared)` alone, so nobody could tell which file made the project run whole. A `test-baseline` record now keeps
  a digest per declared read of each project. One filed before keeps the old text, and no refusal depends on the digests.
- feat: `TestMode.heldUntilAsked`, the mode of a daemon that launches no owed run until `check` or `confirm` asks for one
  and every owed run after that (FSHW-221).

## 0.13.0-alpha.138 - 2026-12-28

- feat: a red test run prints the assertion message of each failed test its CTRF report holds, so a log that is all that
  is left of a run, such as CI's, says why it was red (FSHW-197). It used to print the names alone when the console named
  the tests. At most 20 tests are quoted, 4000 characters each, and the rest are counted.

## 0.13.0-alpha.137 - 2026-12-27

- fix: a fresh checkout that restarts from the box's baselines (`tests.restartFromBoxBaseline`) takes the one that vouches
  for the most projects, and of those the nearest (FSHW-205). It chose among the newest 3, counting those another analyser
  build had filed, so one check ran 24,272 tests whole although a baseline that differed from its tree in no tracked file
  was in the store. It now chooses among the newest 10 it can read, and their analyses are kept as long. Files git ignores
  no longer count in `differing=`. A baseline whose analyses are gone is passed over for the next. A new line,
  `box-baseline: chose tree …`, names each one passed over and why.
- feat: `set-scope` takes `records`: the next run covers every configured project, and takes a project from the
  test-evidence store only when a verdict graded the run that earned its green, and graded it green (FSHW-204).
- perf: the trace shadow (`tests.traces.select: "shadow"`) reads and judges each stored scope once instead of once per
  test, which took 5 to 6 minutes of CPU per run of a large suite (FSHW-181).
- fix: a full green run files its `test-baseline` record though a configured test project has no key, such as one outside
  the discovery roots (FSHW-184). One such project refused the whole record, so a repository that has one never filed any.
  The record now leaves the project out, and the log line names it and says why (`left-out=1 … — left out, so not vouched
  for: …`). A checkout that restarts from the record runs that project whole. A keyed project that did not pass still
  refuses the record.

## 0.13.0-alpha.136 - 2026-12-26

- fix: on a cold daemon with `tests.runOn: "request"`, tests owed to files the scan checked after the requested run
  had started now run before `check` answers. When that run finished before the scan did, they were held, and the check was
  refused with "N verification obligation(s) remain pending", exit 2, though every test had passed (FSHW-195).
- fix: a passed run is no longer refused for symbols queued while it ran once the scan shows that no test covers them
  (FSHW-195).
- feat!: `ColdScan.NotStarted` and `ColdScan.InProgress` carry a `RequestedRun` (FSHW-195).
- fix: `test-rerun` answers with its totals and exit code when its tests have finished, though the symbol index is still
  folding or traces are still being stored (FSHW-155). Its run waited for them longer than `test-rerun` itself did,
  which then said "NOTHING RAN TO COMPLETION", exit 6. The run now stops waiting for traces 30 s before `--wait-sec` ends
  (halfway through a wait shorter than a minute), and logs the traces it gave up as not recorded.
- fix: the stale refusal over an assembly that a stopped daemon may have left incomplete says so, in place of a compile
  time (FSHW-172).
- fix: no test run waits for the outcome store's garbage collection, nor does the run queued behind it (FSHW-180). It
  held one check for 2 minutes after its tests. It now runs beside the runs, one at a time per store, and its lines may
  follow the run's own completion. A new line gives the number of keys evicted; another says that a run asked for a
  collection while one was still running. A daemon that stops first leaves the collection to a later run.
- fix: the nightly shadow of the references key no longer counts a file compiled into several projects as a differing
  test-prune analysis when the impact index holds the analysis of another of its projects (FSHW-162). The daemon's log
  now names the files that do differ.
- perf: storing the traces of a run whose tests already have traces no longer reads the same scopes again for every
  test, which held a full check's verdict for 7 to 8 minutes (FSHW-182). The log now says where the time of each
  project's trace storage went: `traces: <project> ingestion steps: join …s, previous traces …s, record …s, collect
  garbage …s, facts …s`.
- fix: a project file edited beside a source edit no longer runs every test project (FSHW-174). It adds, in full, only
  the test projects that depend on its project, and its own project when that is a test project. In one landing check,
  24,384 tests ran where 71 were selected. A changed file that no project is known to read still runs every project, and
  the log names those files as the reason.
- fix: a file edited beside source edits that no test covers now runs the tests it owes (FSHW-174). The "nothing to
  verify" skip looked only at the changed symbols, so such a check ended green with no test run, just after the log
  had said that every project would run.

## 0.13.0-alpha.135 - 2026-12-25

- fix: `confirm` no longer ends red with "symbol(s) waiting on build (tests did not run)" after its second full run
  passed every test (FSHW-148). When the first run lost its test host, the full run that `confirm` then forced
  recorded none of the symbols still owed, so its pass cleared none of them. A `run-tests` run now captures what is owed
  when it launches, and clears it if it was the full suite, passed, and no input changed while it ran.
- fix: a run that leaves symbols owed names them and says why, instead of saying that the tests did not run (FSHW-148).
- fix: no test run waits for its trace shadow (`tests.traces.select: "shadow"`), which selects nothing (FSHW-177). It
  was computed before the tests started, 6 of the 23 minutes of one check. It is now computed beside the run, from
  the trace store and the symbol index as they were at the launch, one at a time, and stored once both are done. A
  daemon that stops first loses that row.
- fix: a checkout that restarts from a box baseline (`tests.restartFromBoxBaseline`) also takes the runtime coverage the
  baseline's tree was filed with, for every project the baseline vouches for. Before, its rebuilt index held none, so
  runtime coverage reported "no complete baseline" and ran each of those projects in full. The coverage keeps the time
  it was measured, so it still goes stale after 7 days. Only a baseline filed by this version or later holds it
  (AUTOMATION-2329).

## 0.13.0-alpha.134 - 2026-12-24

- feat: a failed test that only the run's CTRF report names is filed with the duration and the failure message its row
  holds, the message on one line and cut to its first 1000 characters. A row without either says so (FSHW-153).

## 0.13.0-alpha.133 - 2026-12-22

- fix: a test project's run reports progress for each test result its host prints and for each minute in which the
  host's process tree used at least 5% of a core, so the daemon does not stop itself during a long run that is still
  working (FSHW-130).

## 0.13.0-alpha.132 - 2026-12-19

- fix: `check` no longer hangs until its hour-long bound, every plugin terminal, after a restarted daemon finds that an
  edit made while it was stopped changed only symbols no test covers (FSHW-109). The "nothing to verify" skip runs
  no test and keeps the evidence the daemon already earned; a restarted daemon has earned none (what an earlier one
  recorded is never published as its own), so the skip completed holding no evidence for the current project model,
  which is all the verdict wait resolves on. A zero-affected skip is now taken only when this daemon holds evidence
  of its own to keep for the model, and runs otherwise; and a skip's completion with nothing to keep publishes
  evidence of its own that refuses for having executed nothing, so `check` is always answered.
- fix: `test-rerun` no longer refuses over stale artifacts that a compile outside fshw has rebuilt since. Each launch
  asks the disk again, and a refusal names every artifact that is still stale (FSHW-95).
- fix: a test host that refuses its command line (an invalid `--filter-*`, such as a wildcard in the middle) is reported
  in its own words, with no advice to re-run on a machine with headroom, and a host that ends without a usable report
  sends the last lines of its output in the `run-tests` reply (FSHW-79).
- fix: publishing test evidence no longer grows the daemon with the size of the coverage reports (FSHW-54). Every
  launched project's report was read whole and held as text at once, rewritten with a regex and gzipped from memory;
  each is now streamed from its file into the compressed form the store keeps, one qualifying project at a time, and
  reusing evidence writes the report the same way. On a 200,000-line report the live heap's peak fell from 21 MB to
  3.2 MB. A green whose coverage report exists but cannot be read is withheld, naming why.
  `TestEvidenceRun.ProducedRun.Coverage` is the report's path, and `entryOf` returns a `Result`.


## 0.13.0-alpha.131 - 2026-12-15

- fix: the post-run coverage ingest no longer grows the daemon with the size of the coverage reports (FSHW-48). Each
  project's report was read whole, parsed into an XML document and listed, up to four times, and the shared
  `coverage.cobertura.xml` was built as one more document: a nightly replay of a full consumer suite grew a daemon to
  39 GB. The ingest now streams each report from its file and max-merges the ratchet points in a SQLite temp table,
  and the shared report is written as it is read from the database. On a 12 MB report the live heap's peak fell from
  170 MB to 3.4 MB. When the machine is critically short of memory (the macOS kernel's critical level, not warning; else
  the GC's high-load mark), a project's coverage is not ingested: the refusal is logged, a full receipt's prior evidence
  is revoked, and the project is owed a run that ingests, as for any receipt that did not ingest.

## 0.13.0-alpha.130 - 2026-12-13

- fix: a fresh checkout of a tree another checkout already analysed no longer demands a live check of every test
  project (FSHW-6). An analysis record of a file outside the checkout (xUnit's `DefaultRunnerReporters.fs`, compiled
  from the NuGet cache into every xUnit v3 test project) was keyed by its path relative to the checkout root, so a
  checkout at another depth (a pool workspace beside the main one) never found it. Test-prune then demanded a live check
  of that last file, which type-checks the whole project in FCS. The key now names a file outside the root by its
  absolute path, as the record already names its paths; a file under the root keeps its repository-relative key, so
  no record filed under the root is re-keyed.

## 0.13.0-alpha.129 - 2026-12-01

- Box baseline: a file added since T is covered by the working tree


## 0.13.0-alpha.128 - 2026-11-30

- feat: a profile `sample` line carries `rssBytes`, the resident size of the host's live process tree
  (AUTOMATION-2043); `Profile.peakRssBytes` reads the largest. A line written before the field reads as no reading.

## 0.13.0-alpha.127 - 2026-11-29

- AUTOMATION-1444: a starvation re-run's result is filed at the run's K_P


## 0.13.0-alpha.126 - 2026-11-25

- feat: AUTOMATION-1900 shadow blind-spot fields. Every `additive-model:` judgement line now ends with what the
  symbol-use comparison cannot see in the files it relied on (the pre-existing files outside the diff of the changed
  projects and their dependents): `dropped-edges=N dropped-max=M file=F` (uses the analyser could not attach to an
  enclosing symbol, such as a top-level `do`, summed from T's analyses; `dropped-edges=0 dropped-max=0` when none) and
  `multi-overload=yes entity=E|no` (a relied-on file uses a member that an analysis at T defines more than once, which
  the index would merge under one name). Log fields only: they refuse nothing and select nothing. The shadow now reads
  T's analysis of every compiled file, so a file whose pinned record no longer reads counts as having no analysis at T.

- feat: AUTOMATION-1900 step 3, SHADOW only. Where a launch refuses "no whole-project run under the current project
  model" (the evidence gap), it now also logs what `AdditiveModelChange.judge` would decide, as one line:
  `additive-model: would-narrow projects=… checked=… added=… tree=T`, `additive-model: not-narrowable reason=<token> …
  tree=T`, or `additive-model: not-judged reason=no-store|no-tree|no-retained-baseline|no-compile-model-at-t|error`.
  T is the retained box tree a box restart would diff from, read whether or not `tests.restartFromBoxBaseline` is on;
  the before side is T's compile model, now filed with every `test-baseline` record (`compileModel`: each project's
  compile items, defines, and digests of its references and other options), and the now side is each project's shape
  as the plugin's check results carried it. A file whose index entry is T's own analysis compares as unchanged without
  reading it; any other is compared against the analysis record T pinned. Selection is unchanged: the refusal and the
  whole-project runs stand exactly as before, and a test proves it with a shadow that says "would narrow".

- feat: AUTOMATION-1900 steps 1-2. `AdditiveModelChange.judge` decides, purely, whether a project-model change may
  narrow "no whole-project run under the current project model": only when it ADDS compile items and nothing else (no
  project added or removed, no item removed or reordered, no define, reference or other option change) and every
  pre-existing file of each changed project and its dependents resolves the same symbols (`SymbolUses`) as at the
  baseline tree, or is in the diff. Otherwise it names the first reason. Real-compiler fixtures show an inserted file
  rebinding an unchanged later file changes that file's symbol uses for each mechanism: a module shadowing a name
  through an already-opened namespace, a new `[<AutoOpen>]` module, a C#-style extension method, an F# type
  extension, and an extension overload winning overload resolution. An extension of an SRTP-constrained member does
  not rebind the call (extensions do not satisfy member constraints), and a non-colliding insert leaves every
  pre-existing file's uses identical. Nothing acts on the verdict yet.

## 0.13.0-alpha.125 - 2026-11-25

- feat: AUTOMATION-1793 step 2b conditions. A box baseline vouches for a project only while every entry its K_P's
  content labels (`closure`, `shared`, `otherProjects`) are computed from now is a path T's manifest names, or a
  known input the manifest never holds (`.config/dotnet-tools.json`) whose digest is the one T's record kept
  (`knownInputs`, now filed with every `test-baseline`); otherwise the project is refused ("its K_P covers inputs
  outside the baseline manifest: ...") and runs whole. A box-derived ledger entry is marked `"origin": "box"`; with the
  flag off it is read as absent, so the checkout owes a full pass as before, and an own baseline earned after it does
  not keep its tree. Idle-exit's line for `RebuildsFromBox` says the rebuild is PREDICTED.

- feat: AUTOMATION-1793 step 2b, behind the same `tests.restartFromBoxBaseline`. A rebuilt box baseline counts as an own
  full pass at its tree would: it becomes the full-suite baseline (a ledger with none, or one naming no more projects,
  no longer owes a cold full suite), and each project its pass vouches for counts as whole-project evidence. Every
  K_P refusal is re-checked per project through `TestEvidenceRun.reuseRefusal`: the full-scope record at the K_P the
  baseline names must be the newest there and a pass, no newer fail may stand there or at the current K_P, and only
  the tree-content labels (`closure`, `shared`, `otherProjects`) may have moved since; any other refused project runs
  whole while the rest narrow. The restart selection idle-exit reads reports `RebuildsFromBox` with the tree and its
  distance.

- feat: AUTOMATION-1793 step 2, behind `tests.restartFromBoxBaseline` (off by default). A launch with no session
  baseline whose checkout has no full pass of its own restarts from the box's retained green baseline: of the newest
  `RetainedTrees` baselines, the tree whose manifest differs least from the working files (fewest non-source
  differences, then fewest differences, then the newest). Its analyses are resolved from the records its manifest
  pins, written into the index through the cold scan's own write path with the manifest's `file_keys`, and the index
  is sealed there; the launch then diffs that tree to the working tree. Any miss, a failure while rebuilding, or a
  file already checked this session is no baseline, and the index is left not sealed at that tree.

## 0.13.0-alpha.124 - 2026-11-23

- fix: a replayed symbol analysis names test-prune's evidence (AUTOMATION-1836). Its status line, which becomes
  test-prune's entry in the verdict, reads `symbol analysis: E files examined, R replayed from cache; tests: run
  <runId>, P passed, F failed, N verified nothing in K projects`, or `tests: no run completed in this daemon`,
  instead of the framework's `0 findings (0 errors, 0 warnings); …`.

## 0.13.0-alpha.123 - 2026-11-22

- feat: AUTOMATION-1816 step 2b. S' is computed only over an index that holds this run's analysis: `selections`
  takes an `IndexAtRun` witness, built only when the index is sealed (`IndexSeal`: a cohort sealed it and no flush has
  written rows since), at the tree on disk now, with no analysis pending a flush. Otherwise
  `references-shadow-test-prune` refuses with the reason, instead of diffing the reused analyses against rows no run
  vouches for.

- fix: AUTOMATION-1816 step 2b. A servable file gone from disk since the scan named it is unverifiable in
  `references-shadow-test-prune`; it threw, and the nightly lost the report for the whole run.

- feat: AUTOMATION-1816 step 2b. S' re-derives C under the stale analyses, not only their edges: a symbol on which a
  stale analysis and this run's disagree (content or presence) counts as changed under reuse exactly when it did not in
  this run; symbols both agree on keep their status. Read on the copy, before the substitution.

- feat: AUTOMATION-1816 step 2b. A `references-shadow-test-prune` command: given C (the symbols changed since the
  watermark) and the servable files, it reads each file's reused `testprune-analysis` record (the identity of its bytes
  and the stored check's signatures) and answers S (C selected over this run's index) and S' (the same over a copy with
  the differing reused analyses re-indexed), with how many analyses differed or could not be read. The copy is a SQLite
  backup under the system temporary directory, named for the run, deleted in a `finally`, its size and copy time in
  the reply; none is made when no analysis differs. The index the gate selects from is never written.

## 0.13.0-alpha.122 - 2026-11-21

- chore: rebuild to bundle updated dependencies


## 0.13.0-alpha.121 - 2026-11-21

- fix: AUTOMATION-1835. A zero-affected green stands on a passing `tests.beforeRun` over the tree it answers for
  (ADR-080). The nothing-to-verify skip (every changed symbol uncovered) returned green without running `beforeRun`
  over a tree no passing hook had seen. It now runs `beforeRun` first under its own run id, and skips only when the
  hook passed and moved nothing a build compiles. A failing hook aborts the run, and a moved compile input runs the
  launch. The baseline-equivalent skip and repositories with no `beforeRun` are unchanged. A run whose tree could not
  be read after `beforeRun` no longer earns a receipt. BREAKING: new public type `BeforeRunWitness`; its cases are
  private, and only a completed `beforeRun` (or none configured) builds one. `TestEvidenceReceipt` gains
  `BeforeRun: BeforeRunWitness`, `TestRunLaunch` gains `BeforeRun: BeforeRunWitness option`, and `TestRunInputs`
  gains `EvidenceWitness: BeforeRunWitness option`.

## 0.13.0-alpha.120 - 2026-11-18

- fix: testprune-analysis records name every path under the analysed root relative to it, attribute arguments included
  (AUTOMATION-1697). xUnit's `[<Fact>]` and `[<Theory>]` take `[CallerFilePath]`, so their arguments held the absolute
  path of the checkout that filed the record, and a record filed in one workspace did not match the same tree analysed in
  another (1,483 of intelligence's analysis units differed only there). Each string argument and each symbol's file is now
  parsed once into a repository-relative path when it is under the root, or kept as it is, and rebased onto the reading
  root when the record is read. **KEY CHANGE:** `AnalysisSchema` is `fshw-testprune-analysis-semantics-v3` and the record
  format `fshw-testprune-analysis-v2`, so every consumer re-analyses once (ADR-059: one batched re-key).

## 0.13.0-alpha.119 - 2026-11-17

- feat: a project run files its per-test rows beside its outcome record, at the moment it files the record
  (AUTOMATION-1744). The rows come from the run's CTRF report through `Flakiness.parseCtrfRows`, the one CTRF row
  reader: a failed row whose `extra.exception` is `Xunit.Sdk.TestTimeoutException` is timed out, one naming
  `OperationCanceledException` or `TaskCanceledException` is cancelled, and neither is a failure. `parseCtrfTests` and
  the flakiness history fold both into failed, as before. BREAKING: `TestEvidenceRun.fileOutcome` takes the run's
  `RunPlace` (run id, tree hash, machine), what the record does not say.

## 0.13.0-alpha.118 - 2026-11-16

- feat: the daemon log names each variable the test-evidence key reads only because of a prefix
  (`test evidence: keyed, unclassified: NAME`), so the misses they cause can be counted (AUTOMATION-1737). The key
  itself is unchanged: it stays on prefixes, less the host knobs and process-owned variables.

- fix: analysis records carry TestPrune.Core's `StaticInit` edges (token `static-init`), so a change to a type a
  module-level value constructs selects the readers of that file's other values (AUTOMATION-1733). `AnalysisSchema` is
  `fshw-testprune-analysis-semantics-v2`: a record filed before would lack the edges.
  Pinning this release forces a cold re-index of the consumer (index schema 26 -> 27 and a new analysis key):
  measured on intelligence, up to about 550 s and a 13.4 GB peak on the first run.

## 0.13.0-alpha.117 - 2026-11-16

- refactor: test evidence, test baselines and the reuse refusal read and file through `OutcomeRecords.IOutcomeStore`
  (AUTOMATION-1695). `TestEvidenceRun.Wiring.Outcomes` is an `OutcomeStore.Wired option`: the store and its
  collection, which the plugin wires as the disk store's GcIfDue with the same "not due" log line. Behaviour unchanged.

## 0.13.0-alpha.116 - 2026-11-14

- fix: a covering test project the current tree no longer has owes nothing (AUTOMATION-1717, ADR-075). A checkout that ran a
  branch with test project P kept P's tests in the index after checking out a tree without P, and every run went red
  on "N symbol(s) still owed to tests in P, which this daemon does not run" though every test passed.
  `PluginSteps.absentFromTreeIn` calls P absent only when it is not configured, an available model's discovered
  inventory does not name it, and none of the source files the index holds its test methods from exists; with no
  available model, or an index that cannot say, nothing is absent. `coveringOfIn` drops absent projects from every
  obligation and the plugin logs each one once (`the index holds tests of P, which this tree does not have …`).
  `ImpactQueries` gains `TestSourceFiles`; the `CoveringOf` env fields and `selectAffectedWith` take the project graph.
- feat: the run's summary names the covering projects judged absent from the tree since the last run reported, e.g.
  `1 passed, 0 failed in 1 projects (selected: no) (1 symbol(s) not owed: project Sim is no longer in this tree)`, so a
  project wrongly judged absent shows on a green run in `fshw status`, `check` and `verdict.json` (AUTOMATION-1717).
  Every terminal status of the run carries it. `RunOutcomeFacts` gains `AbsentCoverers`,
  `RunOutcomeReport.absentCoverersNote` renders it, `RunFinishedEnv` gains `DrainAbsentCoverers`, and `coveringOfIn`
  reports each symbol with its absent coverers (`noteAbsent`).

- fix: a full-suite run that replays a project's pass at its current K_P files the `test-baseline` record, and a
  restart diffs from the tree the index is sealed at when this checkout's own full suite passed it (AUTOMATION-1682,
  ADR-071; not in alpha.115). `TestBaseline.fullPasses` counts `FullPass.EarnedHere` and `FullPass.Replayed`, and the
  record gains a `replayed` object and the log line `replayed=N`. `FullSuiteBaseline.Baseline` gains `EarlierTrees`
  (with `Tree`, at most 20, newest first, carried by `FullSuiteBaseline.succeed`; `earlierTrees` on disk, absent reads
  as none), and `PluginSteps.restartBaselineIn` diffs from the sealed tree when it is one of `passedTrees`.
- fix: a full pass whose index seal lags its receipt tree only in paths that are no input of the index records that
  tree and re-seals the index there (AUTOMATION-1682, ADR-071 amendment). In every intelligence workspace the run's
  `BatchChecked` sealed the index while `beforeRun` was writing the Fable bundle; the receipt rebound to the tree after
  it, so the full pass kept no ledger tree (`reason=not-sealed`), filed no `test-baseline` record, and every restart
  ran the full suite. A baseline-earning completion now re-seals at the receipt tree when no moved manifest entry is a
  `ReceiptInputTree.indexInput` (a source the index recorded in `file_keys`, `feedsCompile`, `Watcher.isRelevantFile`,
  or a `.cs`/`.vb`/`.csproj`/`.vbproj`/`.proj`/`.projitems`/`.shproj`/`.user`/`.rsp`/`.dll`/`.exe`/`.winmd`/`.nupkg`)
  and the seal on disk still names the sealed tree (no flush has written rows since). It logs `index re-sealed at the
  receipt tree …` or `index stays sealed at …` with the moved inputs. `ReceiptInputTree.sealCarriesTo` takes that
  predicate; `TestPruneState.SealedTree` is now the `ReceiptTree` (identity and entries); `RunFinishedEnv` gains
  `IndexInputs`, `LoadSeal` and `SaveSeal`.

## 0.13.0-alpha.115 - 2026-11-14

- feat!: `runtimeSelection: "runtime/record-static"` — runtime coverage decides what runs, and every completed impact
  run files what static selection alone would have run, with outcomes (AUTOMATION-1686, ADR-070). The type is now
  `CoverageArtifacts.SelectionMode = RuntimeDecides | RuntimeDecidesStaticRecorded | StaticDecidesRuntimeLogged`
  (was `RuntimeSelectionMode = Decide | Shadow`). The new mode's run, obligations and verdict are exactly
  `RuntimeDecides`'; `StaticRecord`/`StaticRecordStore` capture the static set at launch (`StaticRecord.staticOf`,
  from `LaunchWidenings.StaticForceRunProjects` and `LaunchSelection.RuntimeOnlyProjects`) and, only from a
  `CompletedRun`, append one JSON line to `<shared cache>/cache/selection-record/<repository namespace>/records.jsonl`
  with the static and ran selections, every run test's outcome, `KnownFlaky`, and a `StaticJudgement`
  (`StaticRanEverything | OutcomesUnknown | Green | CaughtByStatic | MissedByStatic`), plus one
  `selection-record: {tree, staticTests, ranTests, judgement}` info line. A record that cannot be built or written is
  one warning and no record; the run is unchanged. BREAKING (API): `RuntimeSelectionMode` is renamed
  `SelectionMode`, `Decide` is `RuntimeDecides` and `Shadow` is `StaticDecidesRuntimeLogged`.

- feat: the plugin publishes what a restarted daemon's first check would select, for idle exit's AUTO window
  (AUTOMATION-1623, ADR-069). `PluginSteps.restartBaselineIn` is `checkoutBaselineIn` without its "the tree moved"
  condition (the ledger's tree T, the index still sealed at T, T's `test-baseline` record), and `restartSelectionIn`
  maps it to `Restart.Selection`. It is published at start, after every completion and after every write or clear of
  the index seal, so a stale `SelectsCorrectly` does not survive a re-seal at another tree. `checkoutBaselineIn`'s
  answers are unchanged. `RunFinishedEnv`, `BatchCheckedEnv` and `FlushEnv` gain `PublishRestartSelection`.

## 0.13.0-alpha.114 - 2026-11-14

- fix: a configured test project the project model does not name is named, not silently dropped (AUTOMATION-1617).
  `PluginSteps.evidenceCandidates` warns that it cannot be vouched for by test evidence, runs in full on every run, and
  is never carried as covered; `TestEvidenceRun.currentOutcomeKeys` logs each project whose K_P key failed, with the
  error, where it used to leave it out without a word.

- perf: a test run asks the outcome store for a GC only when none completed in the last 6 h (AUTOMATION-1665), and logs
  `outcome store gc: not due, the last completed at <time>` when it skips. On a laptop store the GC was 110 s of a
  125 s post-run tail, paid by every run.

- feat: every step a run takes after its last test host exits logs its start and its end (AUTOMATION-1660). A measured
  edit check spent 48.5 s between the last host exit and `Tests complete`, 35.6 s of it with no log line at all. Each
  step now logs `post-run <runId> <step>: start` and `post-run <runId> <step>: end after <n>ms` (or `failed after
  <n>ms (<exception>)`, re-raised unchanged) through `PostRunStep.timed`/`timedAsync`: `starvation re-run`, `evidence
  reconcile`, `coverage ingest` (with `coverage receipt invalidation`, `coverage ratchet prune`, `coverage ingest
  <project>` per project and `coverage emit` inside it), `evidence publish` (with `outcome store gc` inside it),
  `flakiness record`, `trace ingestion`, `test-runs tidy` and `afterRun hook`; then the completion's fold: `fold:
  assemble results`, `prune unanalyzable`, `report outstanding`, `decide receipt`, `record completion`, `settle debt`,
  `earned evidence`, `file baseline` and `report outcome`. Nothing else changes.

- feat: each `selectedBy` attribution carries `namedClasses`, the classes every class-naming cause
  (`changed-symbols`, `composition-root-restored`, `outstanding-failure`, `symbol-free-edit`, `always-classes`) named
  in the project, and `ran` (`in-full` | `filtered`), the project's run mode (AUTOMATION-1611). A cause absent from
  `namedClasses` selected the project whole. Both are written only when present, so older readings read as before.
  The `test-scope` reply and the verdict file carry them; the verdict counts each cause's tests from them.

## 0.13.0-alpha.113 - 2026-11-13

- feat: `tests.projects[].runtimeSelection: "decide" | "shadow"` (AUTOMATION-1645). `"decide"`, the default, is
  today's behaviour. In `"shadow"`, runtime coverage is still collected for impact and what it selects is still computed,
  but it is split out (`splitRuntimeSelection`) into `VerificationDebt.ShadowRuntime` instead of the obligation ledger:
  it never forces a project in full, is never owed, and so leaves no obligation for a completion to retire; a run that
  took only the static selection is never `Ran FullSuite` and never earns the full-suite baseline. Every impact launch
  logs one machine-readable `runtime-selection shadow: {json}` line (`RuntimeShadowLine.render`): the launch tree, the
  static selection per project with counts, and the projects and files runtime coverage would add, with `beyondStatic`
  naming those static selection did not run whole. A completion spends the would-add unless the project came back red.
  A ledger entry loaded for a project now in shadow is pruned at startup. Runtime coverage that did not ingest
  (`CoverageNotIngested`) still runs its project in full, in either mode.

## 0.13.0-alpha.112 - 2026-11-12

- fix: a `test-baseline` refusal names why a project has no K_P (AUTOMATION-1587 step 2b). A configured project the
  project model does not name (one outside the discovery roots, AUTOMATION-1617) is refused as `not in the project
  model`, a project whose key failed with the key's own error, and a daemon with no evidence store or no identities
  says so; before, all read `no K_P key at the current tree`. `TestEvidenceRun.currentOutcomeKeyResults` returns each
  candidate's key or why it has none.

- fix: a restarted daemon diffs from its own checkout's last full pass instead of running the full suite
  (AUTOMATION-1587 steps 4-5). The first `BuildSucceeded` after a restart arrives before the cold scan's check results,
  so it launched every project in full and the edit ran again in a queued re-run. Now, when the tree MOVED from the
  tree T this checkout's full-suite ledger records as its last full pass, the impact index is still sealed at T (a new
  seal file beside the index, written at each `BatchChecked` and cleared by any flush that writes rows outside one), and
  the box-wide `test-baseline` record for exactly T is a pass from this analyser build with a manifest hashing to T, the
  launch waits for the fold and then selects from the diff T to T' as a warm session would. T's manifest is the
  evidence the tree moved from, so a non-symbol path in T to T' still runs every project in full (AUTOMATION-1559,
  ADR-039); an unknown symbol or incomplete index, local reds and the shared reuse refusal still apply. An unchanged
  tree does NOT wait: the skip on records answers it at once. Every other case is a miss and today's launch. The
  5-minute bound stays; on expiry the launch is the full suite and a later diff queues a re-run. The ledger keeps the
  tree its baseline was earned on (`full-suite-baseline.json` `tree`, only when the index was sealed there). Every build
  launch and held release logs `diff-wait: held=yes|no waited-ms=<n> reason=none|session-baseline|checkout-baseline
  tree=… record=… run=… timed-out=yes|no`, and a miss logs `diff-wait: no checkout baseline: <why>`.

## 0.13.0-alpha.111 - 2026-11-12

- perf: a new fshw build no longer re-keys every test-prune analysis record (AUTOMATION-1616).
  `AnalysisRecords.analyzerIdentity` named TestPrune.Core's and this plugin's assemblies by module version id, and both
  ids moved with every fshw release (TestPrune.Core is rebuilt with the release commit in its informational version),
  so each release re-analysed every file. TestPrune.Core is now named by its release (`name@version`, its assembly
  version being its package version), and the plugin's part by the hand-bumped `AnalysisRecords.AnalysisSchema`
  constant, which carries the duty the plugin assembly's id stood for: a change in which analysis the plugin asks for
  or how it files one. New: `analyzerIdentityOf`, `keyWith`. A golden test pins a fixed analysis's key. fshw
  0.14.0-alpha.144's first analysis is cold once more; the saving starts at alpha.145.

- feat: a completion that earns the full-suite baseline files a shadow `test-baseline` record in the box-wide outcome
  store, keyed by the receipt identity of the tree it passed (AUTOMATION-1587 step 2). Nothing reads it yet: it is
  written so that how often one can be earned, and how large it is, can be measured before anything rests on it. It is
  filed only when the run earned the baseline (never a red or stop-on-fail run, AUTOMATION-1581), every runnable
  project's newest full-scope record at its current K_P is a pass from THIS run (a reused project does not count), and
  the impact index is sealed at the receipt tree. It names the run, each project's K_P full-run key, the analyser build,
  and per file of the tree its content hash and the analysis identity the index holds (`file_keys`). One index record
  per repository names the newest 20 baselines, rewritten in place, and GC keeps every baseline it names.
  Every completion logs one line, countable by grep: `test-baseline: written run=… tree=… projects=… files=…
  identities=… bytes=… index=…/20 index-bytes=… ms=…`, or `test-baseline: not written run=… reason=<tokens> ms=… — …`
  with the tokens `not-earned`, `not-sealed` (naming `sealed=` and `receipt=`), `lacks-full-pass` (naming each project
  and why), `no-receipt-tree`, `no-store` and `not-filed`. The tree a `BatchChecked` sealed (`SealedTree`) is now read
  on every seal, including before the session's first run; each decision that reads it still requires a session
  baseline of its own.

- fix: a restarted daemon over a tree whose every project passed in full skips on the box-wide records (AUTOMATION-1587, ADR-067).
  When the only refusal is that no run has completed in this session, and every runnable project has a full-pass record at its K_P
  over the tree as `beforeRun` settles it, the cycle launches nothing. The log and `verdict.json` name each record by run and key.
  Before, it logged a refused skip and ran a full-suite launch. A record that does not survive `beforeRun` or the completion
  re-check runs its project. So does a missing record, a local outstanding failure, or any reuse `TestEvidenceRun.reuseRefusal`
  refuses: a newer full or impact fail at the project's K_P, or a record there that cannot be read.

- fix: a test-evidence reuse is refused when the outcome store holds a newer fail at the project's K_P (AUTOMATION-1615,
  ADR-059 §34). Ordinary reuse read only the evidence store, which holds greens, so when another checkout (or a
  cleared local ledger) had since failed the project on the same bytes, a fresh checkout reused the older green. Each
  hit now asks `TestEvidenceRun.reuseRefusal`: a newest full fail with no §25 clearance, an impact fail filed after the
  full green, or a record at either key that cannot be read, each launches the project and logs why. Fail-then-pass
  still reuses; a fail under a different K_P does not bear. After the upgrade, a test project whose inputs have a
  recorded failure newer than its last pass is run rather than reused; expect an occasional extra project run after a
  flaky failure.

- fix: a workspace whose TestPrune task cache answers a file now still files that file's analysis box-wide, so a fresh
  workspace at the same tree replays it instead of demanding a live check (AUTOMATION-1609). A task-cache hit skipped the
  analysis and with it the filing, so a cache-warm workspace filed nothing: one experiment's fresh workspace demanded
  2,780 live checks for test-prune. A cache entry records that the analysis ran, not what it produced, so it cannot file
  the record. The task cache now answers a file only once the store holds that file's analysis under its exact key.
  Until then the file is analysed again from the check already in hand and filed. Filing now looks the key up first and
  files only when it is absent, so a key the store holds is never filed twice (part 1 of AUTOMATION-1596). After the
  upgrade, the first warm start re-analyses, once, every file whose analysis record is not yet in the store.

## 0.13.0-alpha.110 - 2026-11-12

- fix: flakiness history and the declared-class reader keep the rows of a CTRF report whose string literals carry raw
  control characters, such as an ANSI-coloured xUnit v3 failure message (AUTOMATION-1073); they read it through
  `FsHotWatch.Ctrf.parseReport`. The shared-infrastructure probe reads the same repaired text: it used to parse the raw
  report, so with the failed-rows readers repaired a shared outage (an `NpgsqlException` or `SocketException` trace)
  beside one coloured message was filed as per-test reds instead of being refused as shared infrastructure.

- fix: a red unfiltered project is never counted as covered (AUTOMATION-1581). A red full-suite run earned the full-suite
  baseline when every red project had a recorded red, so a run that ended early (xUnit v3 `--stop-on-fail on` exits 2, an
  ordinary failure, and reports only the tests before the stop) vouched for tests it never ran, and a later impact-filtered
  `check` could go green while one of them was red. Only a full-suite run that passes every configured project unfiltered
  earns the baseline now; a red one leaves the earlier baseline standing, and with none, the next runs stay the full suite
  until one passes. `confirm` was not affected. Exposure: on xUnit v3 4.0.0 the only confirmed route is `--stop-on-fail on`
  (measured: exit 2, one row). A throwing class fixture or constructor is not a route (it still reports every test, failed),
  nor is a crashed, timed-out or killed host (`Environment.Exit` writes no report; a fail-fast or crash dies by signal; a
  timeout files only a project-level red, which only a green whole-project run clears). intelligence configures no
  stop-on-fail, so it had no confirmed exposure. Outside xUnit v3, a runner fshw asks for no report (exit code only) that
  ends early also qualified.
  A timeout used to earn the baseline too, harmlessly; it no longer does. The "baseline earned but not written" log line
  is gone: a run that earns a baseline now always discharges unknown debt. `DebtSettlementFacts` no longer carries `OutstandingFailures`.

- fix: a red whole-project run no longer clears earlier reds for tests it never reached (AUTOMATION-1569). A red unfiltered run
  counted as covering its whole project, so a stop-on-fail run (xUnit v3 `--stop-on-fail on` exits 2, an ordinary failure, and its
  report lists only the tests before the stop) retired every earlier red in the project. Such a run now clears an earlier red only
  for a test with a passed row in its complete report; every other earlier red, including one that names no test, stays
  outstanding. A green unfiltered run still covers the whole project, and the scope `confirm` reads is unchanged.
  `OutstandingFailure.carriedOver` and `carry` take the new `redInFull` set (`RunCoverage.redInFull`).

- fix: a `run-tests` reply no longer reports a project whose result a mid-run model change revoked (AUTOMATION-1569). The reply
  was built from the run's raw results before the fold took back the projects whose compile inputs changed, so the CLI read
  `passed` for a result the daemon had discarded. The reply is now built after the fold and leaves revoked projects out (every
  project, when no per-project identity can show what changed); no new wire status is added.

- fix: a run's timeout status also names the projects that failed without timing out (AUTOMATION-1569). With any timeout the
  status read `N timed out: <projects>` and left an ordinary failure in the same run unnamed; it now adds `; N failed: <projects>`.
  The run was already red.

- fix: a starvation re-run is refused when the report's summary counts a failure that has no row (AUTOMATION-1569). A test that
  threw a raw exception is counted in the summary with no row, so one timeout row beside it read as "every failure was a timeout"
  and the project was re-run alone, against "an assertion failure is never re-run". The reason names how many failures had no row.

- fix: a filtered run that reports a failure is red even when its output also says "Zero tests ran" (AUTOMATION-1569). The text
  fallback for a zero-match run fired on any non-zero exit whose output held the phrase, before the CTRF report was read, so a
  failing test that prints it (Unquote prints the quoted assertion) became a no-match and the failure was never named. A red
  report now outranks both the zero-tests exit code and the text, and the text no longer counts when the run's summary reports
  a failure.

## 0.13.0-alpha.109 - 2026-11-11

- AUTOMATION-1559: A non-symbol edit beside a symbol selection runs every project in full
- AUTOMATION-1560: A check with FCS errors stamps the file dirty, so its rows are not a baseline

## 0.13.0-alpha.108 - 2026-11-11

- fix: a dependency fanout whose projects already hold evidence at these inputs launches no run (AUTOMATION-1534). It force-ran them,
  reused every receipt and still paid for `beforeRun` and the run's bookkeeping, about 2 minutes after `confirm --fresh` on a large
  repository. A project with no reusable evidence still runs in full.

- fix: traces from a run that finishes during a cold daemon's boot scan are no longer joined against a half-built symbol index
  (AUTOMATION-1532). Ingestion waited for the analysis events already admitted, but the scan was still checking files and the index
  is written when its cohort flushes, so every union case and type in the rest of the tree read as not indexed and no test had a
  complete trace. Ingestion now waits for the boot scan's flush, within the existing bound.

- fix: a project that declares `starvation` and does not qualify for the re-run now says why (AUTOMATION-1524). The reason, with
  the load reading and threshold, goes to the run's output and to `<Project>.starvation-not-rerun.json` in the run directory.
  It only reached the daemon log before, which a reader of a red land could not retrieve. A project with no declaration is unchanged.

- fix!: a class that read quiet across a gap in the profile's samples no longer says `contended: false` (AUTOMATION-1529).
  A host that slept while a test ran left 72-1105 s between 5 s samples, and the run's profile called it uncontended. A gap over
  three sampling intervals now makes a quiet reading unknown and appears as `samplerGapSec` on the class line. A contended
  reading stays contended. The gap cannot tell a suspended host from a starved timer. `Profile.Contention` gains `SamplerGapSeconds`.

## 0.13.0-alpha.107 - 2026-11-09

- feat: a test selection attributes a project the composition-root fail-safe restored to its own cause,
  `composition-root-restored` (AUTOMATION-1515). Such a project read as `changed-symbols`, which over-reported what a
  barrier saves. It ranks immediately above `changed-symbols`: `testsByCause` counts a project once under its widest
  cause, so the rank makes that count mean "in the run because a barrier was cancelled", and a project a barrier only
  narrowed still counts as `changed-symbols`.

## 0.13.0-alpha.106 - 2026-11-08

- fix: a timed-out test run that named some tests says it timed out on each of those entries in `verdict.json`
  (AUTOMATION-1115). They read as ordinary `failed <test>` lines, so a reader saw test failures from a project whose
  host was killed.

- **feat: `test-scope` sends `price`**, what the graded selection was priced at before it ran, carried from the launch on the receipt the run earns. A run that executes nothing is not priced.

- feat: a test run logs one line for each launched project it filed no test evidence for, naming why (`<project>:
  no test evidence written — the run was filtered`), and the evidence tally counts them (`withheld N`)
  (AUTOMATION-1511). The reason was logged at debug only, so a project that never got evidence (an impact-filtered
  run, a key that moved, a starvation re-run) could not be told from a defect. BREAKING (API):
  `TestEvidenceRun.publish` takes `runOf` returning `Result` and returns `Published`; `tally` takes `Published`.

- fix: test evidence is keyed once `beforeRun` has run, over the tree the tests run against (AUTOMATION-1510).
  A `beforeRun` that generates a file the tests read (a bundle) moved every key it covered while the run was in
  flight, so a fresh checkout's first run published nothing and the next fresh checkout looked up a key no run
  ever filed. A `beforeRun` that moves a compile input leaves binaries older than the tree, so that run neither
  reuses nor publishes evidence, and the log says so.

- feat: a fresh checkout's first test run reuses byte-identical test evidence (AUTOMATION-1508). A run owed a
  full-suite baseline now looks every project up in the box-wide evidence store and launches only the ones that
  miss. A full-suite run whose every project either ran or held its reuse at completion earns the baseline,
  because every test ran at exactly these inputs, here or in another checkout. Before, such a run made no lookups
  and ran the whole suite once more, and a run that reused anything never earned a baseline. `confirm`, an
  explicit full-suite scope and an unreadable verification ledger still consult no evidence, and a reuse whose key
  moved during the run is still withdrawn, so that run earns no baseline.

- feat: a fingerprint prediction miss names the inputs that differed (`fingerprint prediction missed ... differs in:
  runtime`): the prediction keeps its inputs in the checkout's trace store beside the run's (AUTOMATION-1497).

- feat: trace shadow's R7 also selects the file census's gap tests (`file-census --db`) when an unclaimed
  non-source file changes (AUTOMATION-1497).

- feat: trace shadow reads only the traces of the fingerprint the run about to start will record, predicted
  from the project's build output (`TraceShadow.predictFingerprint`), instead of the newest recorded run's. A
  project whose fingerprint cannot be predicted reads no trace and the log says why; every row's
  fingerprint outcome now measures the prediction (AUTOMATION-975). BREAKING (API): `TraceShadow.atLaunch`
  takes the prediction.

- feat: trace shadow applies R6 and R7 (AUTOMATION-975): a launched seed traces cannot verify adds what the
  static selection's own walk from it reaches, and a changed file no trace input claims adds what the static
  file rules select. This changes the trace side of every shadow row, so the shadow window restarts at this
  release. BREAKING (API): `TraceShadow.atLaunch` takes `ShadowFallbacks`.

- feat: a trace shadow row says what it measured: `full` when the project ran every test in the run
  (unfiltered and not reused), else `impact`; the trace selection's recall over a full run's failures;
  eligibility; and whether the run recorded under the fingerprint shadow read (AUTOMATION-975).

- feat: trace shadow stores its rows and verified-failure misses in one shadow store per repository,
  box-wide by default (`<shared cache>/cache/trace-shadow/<repository>/shadow.db`) and shared by every
  checkout, instead of in each checkout's trace database (AUTOMATION-975). Checkouts are short-lived and
  each held a few rows, so no store could ever reach the shadow window's counts. `tests.traces.shadowDb`
  names another file. Traces stay per checkout.
- BREAKING (API): `TraceSettings` has a `ShadowDbPath` field.

## 0.13.0-alpha.105 - 2026-11-04

- fix: trace shadow records a failed theory row as a verified-failure miss under its test, and logs every
  failed test whose key names no traced test instead of dropping it (AUTOMATION-975). A test now pins that
  an impact launch selects the same tests with `tests.traces.select: "shadow"` as without it.

- perf: a traced project's traces are stored as soon as its result is final, one project at a time,
  while the rest of the run goes on (`TraceIngestion`), instead of every project after the last one
  finished. The run waits at its end only for what is left, so a confirm's tail no longer grows by
  the sum of every traced project's ingestion (AUTOMATION-1484). A project held for a starvation
  re-run is stored after its re-run, as before.

- feat: `tests.projects[].starvation.timeoutMessages`, regular expressions a failed CTRF row's
  `message` matches when it is a timeout its runner reports as a failure (Playwright's
  `Timeout 45000ms exceeded`). Such a row counts as a timeout for the starvation re-run, beside
  xUnit's own; every other condition of ADR-040 stands (AUTOMATION-1473, ADR-064). A pattern that
  does not compile is a config error.
- BREAKING (API): `Starvation.Policy` has a `TimeoutMessages` field.

- fix: a test-impact DB an older fshw wrote, whose `fshw_project_ratchet_coverage` is still keyed on
  `symbol_id`, is repaired instead of aborting every run on "no such column: occurrence_id"
  (AUTOMATION-1434). A TestPrune.Core schema bump rebuilds only core's tables, and
  `CREATE TABLE IF NOT EXISTS` kept the old shape; the table is now dropped when it lacks
  `occurrence_id` (its rows named ids the rebuild renumbered) and the next coverage run refills it.
- fix: a run that aborts on a SQLite schema mismatch (a missing column or table) says so, and says
  it is not load: every re-run aborts the same way on a quiet box too (AUTOMATION-1434).

## 0.13.0-alpha.104 - 2026-11-04

- Finish: AUTOMATION-1482 a fresh workspace answers TestPrune's replayed checks from filed analyses

## 0.13.0-alpha.103 - 2026-11-03

- fix: the test runner's K_P outcome records (ADR-059 step 7a) no longer leave a check's lookup
  red after the check re-ran a full suite's failures green (AUTOMATION-1444). A failed run whose
  report names every failure files those names with its record. A passing run that passed each
  name of the newest full fail at the same K_P files that fail's clearance. New:
  `TestEvidenceRun.fileOutcome`.

- refactor: the plugin's remaining steps leave `createWithEvidenceAndQueries`, which keeps only its
  wiring: `PluginSteps` (its steps over state) and `PluginStartup` (its restored sidecars, starting
  debt and state, and its freshness cell).

## 0.13.0-alpha.102 - 2026-11-02

- feat: the test-prune commands declare their reply schemas: `run-tests` and `test-results`
  (`test-prune/run-v1`), `set-scope`, `test-scope`, `check-reach`, `affected-tests`,
  `changed-files` and `flaky-tests` (`test-prune/<command>-v1`). The new `TestPruneReplies`
  module holds the replies as types (`RunReply`, `ScopeReply`, `AffectedTest`, `FlakyTest`, the
  changed files), with the writers that produce the same JSON as before and readers for them.
  `test-scope` and `check-reach` are read by the CLI's existing readers.

- refactor!: `TestPrunePlugin` is being split along its seams into focused modules. Moved
  definitions keep their names; a caller that qualified them as `TestPrunePlugin.X` now names
  the new module: `CoverageArtifacts`, `CoverageIngest`, `PluginTypes`, `RuntimeCoverageSelection`,
  `InputTrees`, `EvidenceReceipts`, `PluginState`, `RunLaunch`, `ExternalInputs`, `RunResults`,
  `ReceiptTransitions`, `SelectionAssembly`, `OutstandingFailures`, `TestFilters`, `FailureReports`,
  `RunnerArgs`, `TestReports`, `PluginQueries`, `PluginCommands` (the IPC commands, over a
  `CommandEnv`), `IndexMaintenance`, `RunSupport`, `RunExecution` (`executeTests` and its run-level stages), `ProjectLaunch` (one project's launch, over a
  `ProjectLaunchEnv`), `RunGroups` (the run's group stages), `AffectedSelection` (impact selection, over a
  `SelectionEnv`), `ImpactLaunch` (an impact run's grouped `RunEnv` and its launch stages), `ImpactRun` (the
  run itself), and the plugin's event
  handlers over explicit envs: `FileCheckedHandler`, `CheckHandlers` (`BatchChecked` and
  `BuildCompleted`), `RunFinished` (a run's completion), `CompletionStages` (its stages) and
  `RunOutcomeReport` (its terminal status), `PluginFold` (the fold and cache key) and `PluginRuns` (the
  plugin's run steps). Top-level
  `private` definitions the plugin still uses became `internal`; `Flakiness.historyPath` replaces
  the plugin's private history path.

- refactor!: `TestPruneState` holds its test-evidence receipt as one `HeldReceipt` (`NoneYet`,
  `Standing of receipt * manifest`, `Revoked of reason`) in place of `EvidenceReceipt`,
  `EvidenceManifest` and `ReceiptRevoked`, so a revocation reason can no longer stand beside a
  receipt and a manifest can no longer outlive its receipt. `EvidenceReceipt` and `ReceiptRevoked`
  remain as read-only members; `ReceiptTransition.hold` applies a completion. `LastRunId`, which
  nothing read, is removed.

- refactor!: a `TraceSettings` always records, so a shadow selection always has traces to select
  from. `TraceRecordPolicy.RecordOff` is gone: `tests.traces.record: "off"` (or no `record`) now
  parses to no settings at all, which was already its whole effect. `TraceSettings.parseRecord` is
  replaced by `TraceSettings.parseRecording`, which reads `record` and `select` together and is the
  one place that refuses an unknown value or `select: "shadow"` without recording. The
  configuration accepted and refused is unchanged.

- fix: a test host that dies of SIGABRT is reported as having aborted itself, not as KILLED
  (AUTOMATION-1425). On .NET that is the runtime ending the process, most often when its exception
  dispatch fails (`SfiNextWorker` → `TerminateProcess` → `abort`), and it writes nothing first, so
  the host looked killed by nobody. On macOS, a host that crashed (SIGABRT, SIGSEGV, SIGILL,
  SIGFPE) is reported with where the OS kept its crash report, the one record of where it died.

## 0.13.0-alpha.101 - 2026-11-01

- perf: a restart's first extension refresh runs beside the fold (AUTOMATION-1441). A new process
  owes every extension a refresh on its first flush, the `BuildCompleted` its scan dispatches before
  the checks; on a 2,674-file repository it took 6 s, and every check result queued behind the build
  waited for it. When the refresh is owed only for that reason, it now runs on its own task. A
  `FileChecked` folds while it runs; every other event, a selection that queries the index, a flush
  and a test run launched meanwhile take its answer first, so what is selected is unchanged.

## 0.13.0-alpha.100 - 2026-10-31

- feat: trace-based selection in shadow (`tests.traces.select: "shadow"`, AUTOMATION-975). At each
  launch the plugin computes what the recorded traces would select beside the static selection,
  logs one `trace-shadow:` line per traced project, and at completion stores the comparison and
  its verified-failure misses in the trace database. It never changes what runs; off by default.

- fix: a file whose FCS errors include a syntax error is no longer logged as "persisting symbols"
  (AUTOMATION-1391). The warning was written before the analysis ran, and the syntax error then
  refused the analysis, so the log claimed symbols were kept for a file that had none. It is now
  written only when the analysis produced symbols; a refused file is reported as unanalysable, as before.

- fix: a test host's profile no longer loses its child processes when the first `ps` read
  fails under load (AUTOMATION-1421). A failed process-table read was followed by no other
  read until the refresh cadence came round (every 6th sample, 30 s), so a host that ended
  first was recorded as one `?` process: its root, unnamed. A failed read is now no reading:
  the table is read again on the next sample, and `ProcessTree.Children` names only processes
  a reading named, so it is empty, never the root alone, until a reading succeeds. Each
  `sample` line also carries `processes`, the size of that reading (`null` before one), so a
  reader can tell a reading from its absence. Breaking: `Profile.Sample` has a `Processes`
  field; a sample line written before it reads as `Processes = None`.

- fix: a file's indexed analysis is no longer replayed after something it resolved upstream
  changed shape (AUTOMATION-1151). The identity that decides whether a `FileChecked` cache hit
  may stand in for re-analysing a file named only its source and diagnostics, so an earlier
  file or a referenced project could change what the file resolves to while it still compiled
  cleanly, for example an auto-opened module that shadows a name the file uses. The index
  then kept the old dependency edge and test selection followed it. The identity
  (`IndexedAnalysis.identityOf`) now also covers `CacheInputs.usedSignaturesHash`, so an
  upstream signature or resolution change re-analyses the file and a body-only edit upstream
  does not. A file whose upstream shape cannot be described is never replayed. Breaking:
  `IndexedAnalysis.identity` takes the used-signatures hash. Each existing index entry is
  re-analysed once, because the identities it recorded no longer match.

## 0.13.0-alpha.99 - 2026-10-30

- fix: a project-model change no longer drops the analysis already recorded for the new
  model (AUTOMATION-1415). A `FileChecked` replayed from the task cache records its outcome
  for the current model without passing through `Update`, so it did not retire the previous
  model's pending analysis. The next live result did, and cleared every recorded outcome,
  the replayed ones included. Nothing re-analysed those files, so the seal refused them
  with "no completed analysis for the current model" after a scan that reported every file
  checked, and `check` ended NEVER FINISHED. The retirement now keeps the outcomes recorded
  for the current model, and its log line counts them.

- build: package versions come from Directory.Packages.props (Central Package Management, now
  repo-wide; AUTOMATION-1367). A packed FSharp.Core (and, where referenced, FSharp.Compiler.Service)
  dependency is a floor at the same exact pin (>= 10.1.402, >= 43.12.402) rather than an `[x]` range,
  as TestPrune's packages already declare it.

- build: TestPrune.Core and TestPrune.Trace are ProjectReferences to their source in this repository
  (AUTOMATION-1367: TestPrune moved here with its history), not PackageReferences to released
  versions. Packed, they are still package dependencies at the referenced projects' versions
  (TestPrune.Core 13.5.2, TestPrune.Trace 0.7.7, unchanged).

## 0.13.0-alpha.98 - 2026-10-30

- build: TestPrune.Core 13.5.2 and TestPrune.Trace 0.7.7 (were 13.5.1 and 0.7.6). A schema rebuild
  of test-impact.db now keeps the tables TestPrune.Core did not create (AUTOMATION-1362 step 8).
  Both declare FSharp.Core >= 10.1.402. FsHotWatch.TestPrune and FsHotWatch.Cli pin Core together.
- fix: TestPrune caches a file's `FileChecked` analysis when it first runs, not only once the
  index already holds it (ADR-059 §17 step 3). The key no longer asks the index; reading the
  entry still does, through the state's `IFileCacheReadGuard` (`IndexedAnalysis.Guard`). Before,
  a file analysed once was never cached, so a daemon restarted with check records on demanded
  a live check of every such file. **BREAKING (internal):** `cacheKeyFor` loses its
  `mayReplay` argument; `TestPruneState` gains `IndexGuard`.

- fix: a daemon whose own `test-impact.db` was written by a NEWER TestPrune.Core starts
  instead of dying at plugin registration with `SchemaNewerThanConsumerException`
  (AUTOMATION-1401). A failed land that bumped the pin left the land worktree's index
  forward-migrated, and every later, older-pinned land then failed to start its daemon. The
  index is a cache: the newer file (and its SQLite sidecars) is moved aside to
  `test-impact.db.schema-v<N>`, kept intact for a consumer at that schema, and the daemon
  opens a fresh index, logging both steps. TestPrune.Core's refusal is unchanged.

- fix: a green full run whose coverage report holds no lines (an empty `<packages />`) no
  longer wipes the runtime coverage of a project that has some (AUTOMATION-1371). It was
  ingested as a full replacement, so later selection treated the project as reaching no
  source file. Such a report is now coverage missing: it is not ingested, the project's prior
  runtime and ratchet rows are kept, and the run's log flags it ("coverage missing"); the
  tests' result stands. The baseline's watermark does not advance, so kept rows age into a
  stale baseline that widens selection to the whole project. A project with no runtime rows
  (its runs never reach a production file) still ingests its empty report; an empty partial
  report still merges nothing; a malformed one still revokes the prior evidence. New:
  `CoverageIngestOutcome.CoverageMissing`.

- feat: a settled `test-scope` reply carries `outcomeKeys`: each configured project's
  full-run outcome key over the tree as it is NOW (ADR-059 step 7b), computed from the
  current model when no run is in flight. New: `TestEvidenceRun.currentOutcomeKeys`.

- feat: the test runner records every project it launched in the box-wide outcome store
  (ADR-059 §16, AUTOMATION-1362). The record is a pass or a fail, keyed by the K_P the
  project had at launch (`TestEvidenceRun.testActionKey`), and filed only when that key still
  holds at completion. A run whose inputs moved under it files nothing. **BREAKING
  (internal):** `TestEvidenceRun.Wiring` gains `Outcomes`. New: `testActionKey`,
  `outcomeRecordOf`.

- fix: the test-prune task cache key pins the tree (ADR-059 §4, AUTOMATION-1362). It folds the
  input tree's content identity (`ReceiptInputTree.read`) beside the changed symbols, so two
  clean-building trees no longer compute one key. On a cold scan the changed-symbols term is
  empty whatever the tree holds, and a comment edit used to compute the key of the green it
  followed. A tree that cannot be read is uncacheable. **BREAKING (internal):** `cacheKeyFor`
  takes an `inputTree` thunk after `fullSuiteScopeHash`. Existing cache entries no longer hit.

## 0.13.0-alpha.97 - 2026-10-29

- fix: a red run is not retried by its own debt over the same tree (AUTOMATION-1373). Every
  cohort that folded while a run was in flight queued a re-run for the symbols that run was
  launched to verify. When the run came back red (starved projects time out), those symbols
  stayed owed and the re-run launched the same selection over the same bytes, so under load a
  gate never converged: at about 80 minutes a run, the 140-minute verdict deadline expired
  first. A queued re-run, and a cohort's drain, now launch nothing when the last run concluded
  red over the current tree and model, every owed symbol was in that run at its current
  revision, no dependency fanout is pending and no full suite is requested. The red stands and
  the debt stays owed, so this can never make a green. An edit, a newly owed symbol or a fanout
  launches as before; a run that executed nothing is still retried.
- fix: a starved project's re-run alone is preflighted like any launch (AUTOMATION-1352).
  A first attempt torn down with its whole tree kills the coverage controller before it
  restores the assemblies it instrumented in the test output, and a coverage run over those
  copies passes and writes an empty report (`<packages />`). The re-run now repairs every
  copy that differs from its origin first, so its report measures the build. A tree the
  preflight cannot certify is not re-run: the project is deferred, never a pass.

## 0.13.0-alpha.96 - 2026-10-28

- build: TestPrune.Core 13.5.1 and TestPrune.Trace 0.7.6 (was 13.5.0 and 0.7.4). Both declare
  FSharp.Core >= 10.1.402, matching this repository's exact pin (AUTOMATION-1358); Trace 0.7.5
  declared >= 10.1.403 and was skipped. FsHotWatch.TestPrune and FsHotWatch.Cli pin Core together.
- build: TestPrune.Core 13.5.0 (was 13.4.1). Its connections now carry an explicit, named
  SQLite busy timeout (30 s), and a write that waits it out raises `DatabaseBusyException`
  naming the database and the bound. FsHotWatch.TestPrune and FsHotWatch.Cli pin it together.
- feat: a test project declares a weight (ADR-053, AUTOMATION-1299). New
  `TestConfig.Weight`. Each group holds its process slot charged at the largest weight
  among its projects. New `GroupSchedule.runAdmittedAs`, which admits each job under its
  own `JobSpec`. A weight is no part of the test-evidence key.
- fix: a test-impact DB write refused for a lock names the SQLite busy timeout that expired:
  "test-impact DB write blocked for 31s: SQLite busy timeout (30s) expired — <db> is locked by
  another connection". The bound is read from a connection the database opened, not restated.

## 0.13.0-alpha.95 - 2026-10-28

- **fix: asking xUnit for long-running reports is a project's choice, off by default.**
  0.13.0-alpha.94 added `--long-running` and a diagnostics `--config-file` to every xUnit
  host it asked for CTRF. xUnit's long-running monitor holds one thread-pool thread for
  the whole run, so a diagnostic changed what the host ran with, and every test that caps
  the pool failed. They are now injected only for a project whose config sets
  `NameHungTests`. A killed host still gets per-class lines from `--output Detailed`
  without it; only the name of the test running at the kill needs it. A project whose
  `args` set `--long-running` or `--config-file` still keeps its own. `canonicalTestConfig`
  writes `nameHungTests` only when it is on, so existing evidence keys are unchanged.
  **Breaking (API):** `TestConfig` gains `NameHungTests: bool`. (AUTOMATION-1353.)

- feat: test groups launch through the session's process lane when it has one (ADR-050,
  AUTOMATION-682). New `GroupSchedule.runAdmitted`: each group holds one slot of the
  host's process scheduler while it runs, and gives it back on success, failure and
  cancellation. A group still waiting when the run is cancelled never starts.
  `tests.maxParallelProjects` still caps the session's own groups. A per-worktree daemon
  launches as before.

## 0.13.0-alpha.94 - 2026-10-28

- **fix: a long-running report printed in colour is read.** In CI (`CI`, `GITHUB_ACTIONS`,
  `TF_BUILD` set) a host colours its output even when redirected, and
  `Profile.parseLongRunning`, unlike `parseCompletion`, read the raw line, so on CI no
  test was named as running at the kill. Both now read the line with colour removed.
  (AUTOMATION-1300.)

- **fix: a project's own testconfig.json is found by the assembly it builds, not its file
  name.** The long-running config replaces a project's `testconfig.json` (`--config-file`
  does not merge), so it must merge the right one. It is now `<Assembly>.testconfig.json`
  beside `<Assembly>.dll` in the output, for the assembly the project declares
  (`declaredAssemblyName`: its one literal `<AssemblyName>`, else its file name). Nothing
  is injected when that name is computed, set by a `Directory.Build.props`/`.targets`, or
  declared twice, or when the output holds a config of another assembly. Before, a project
  whose AssemblyName differs from its file name had its config silently replaced. New:
  `projectTestConfigOf`. (AUTOMATION-1300.)

- **fix: a session that runs while what is owed is unknown leaves no unfinished-publication
  marker behind.** `PrepareCommit` writes no sidecar while the debt is unknown, but it still
  wrote `.fshw/test-prune/owner-publication-pending`, and only a recovered state removed it.
  A daemon-only session over a red full suite therefore left the marker on exit, and every
  later daemon read "a publication did not finish" and widened to the full suite, whatever
  the original cause (an unreadable ledger, for instance). No marker is written now while
  the debt is unknown. A marker an earlier, genuinely unfinished publication left still
  stays until a full suite passes every project, and the startup warning and the unknown-debt
  cause now say so ("…did not finish, and no full suite has passed since") instead of
  blaming the previous daemon. "Full-suite baseline recorded" is logged only when the
  baseline is written; a baseline earned under unknown debt logs "…earned by run … but not
  written" with the causes. (AUTOMATION-1347.)

- **feat: a profile lists the host's child processes by command.** The tree-CPU reader
  (`Profile.processTree`, `ProcessTree`) also records each member's command as the process
  table names it (`commandName`: the program, or the assembly of `dotnet <x>.dll`), and
  `finish` writes one `children` line per command: processes seen and their CPU time.
  It reads the table it already reads (every 30 s), so a child that lived and died
  between two reads is not seen and the counts are a lower bound; attributing children
  to individual tests would need the host's own help and is not attempted.
  `Insights.ProjectInsight.Children` (`children` in `--json` and the verdict's
  `timedOut`), and the text report names the top five. New: `Profile.ChildCommand`,
  `Profile.Line.Children`, `Profile.trackChildren`. (AUTOMATION-1300, slice 5.)

- **feat: a killed host's profile names the test it was running.** fshw now also asks
  the xUnit hosts it asks for CTRF for `--long-running <s>` (a third of `timeoutSec`, at
  most 10 s) and a `--config-file` that is the project's own `testconfig.json` from its
  build output with `xUnit.diagnosticMessages` on, so xUnit prints
  `[Long Running Test] '<name>', Elapsed: …` for a test still running past it. Nothing is
  injected when the project sets either switch, or its config cannot be located or
  read (`--config-file` replaces a config, never adds to it). With no report, the profile
  gains a `running` line for each test reported long-running that never finished, and
  `Insights.ProjectInsight.RunningAtKill` (`runningAtKill` in `--json` and in the
  verdict's `timedOut`) names it, its class and how long it had run. New:
  `Profile.parseLongRunning`, `Profile.Line.Running`. (AUTOMATION-1300.)

- **feat: a selection is priced before it runs.** `SelectionPrice` prices each class at
  the median of its summed test durations over its project's newest recorded runs (the
  class rows `Insights.loadRun` reads from each run directory's profile or report, which
  carry project and class; the per-test history keys by name alone), and a selection at
  the sum of its classes, naming every class or project no run recorded. The daemon logs
  `Priced: ~Ns of test time over K recorded class(es)` beside `Selected by:` for every
  executing run. Backtested on this repository's own runs, each priced from the runs
  before it: 17 of 19 within 25% of what the run spent; the two misses were a run on a
  contended box (-28.7%) and one whose 104 classes no earlier run had recorded (-60.9%,
  and said so). New: `SelectionPrice` (`Book`, `price`, `describe`, `backtest`).

- **feat: `Insights.ProjectInsight`, one project of one run summarized** (`summarize`,
  `insightJson`, `tryReadInsight`, `reportJson`, `timeoutLine`): the long pole and its share
  of the wall, the slowest classes, the headroom, and the run's mean load per core with a
  `contended` flag (`ProjectRun.LoadPerCoreMean`, from the profile's samples).
  `Options.Run` aims a report at one run, judged against it and older runs only. The text
  report states the run's load. (AUTOMATION-1300, slice 4.)

- **feat: `Insights` reads the retained runs back** (`loadRun`, `loadRuns`, `serialTail`,
  `regressions`, `growth`, `report`): a project's `.profile.jsonl` when it has one, else
  its CTRF report and `.timed-out.json`. Behind `fshw insights`. (AUTOMATION-1300, slice 3.)

- feat: `SymbolFreeEdit.explainFile` explains the selection a symbol-free edit to one
  file makes (`FileSelection`: seeds, classes by project, covering test methods, seed
  fanout), sharing its derivation with `SymbolFreeEdit.select` so the two cannot drift.

- **feat: `test-scope` sends `seedFanout`**, the seeds of a wide selection that each
  alone select the most tests, beside `selectedBy`. It reuses the per-seed walks the
  wide-selection breakdown already pays for (more than `WideSelectionTests` selected,
  at most `MaxSeedsToAttribute` seeds), so it adds no graph walk; a reading that did not
  rank says why (`Narrow`, `OverBudget`, `NoSelection`). New: `SeedFanout`,
  `SeedFanoutReading` (`ofSelection`, `wire`), `TestRunLaunch.SeedFanout`,
  `TestEvidenceReceipt.SeedFanout`, `TestPruneState.LastSeedFanout`.

- **feat: a host killed at its timeout still gets per-class lines in its profile.**
  fshw now asks the xUnit hosts it already asks for CTRF for `--output Detailed` too
  (unless the project's `args` choose an `--output`), so the host prints `passed <name>
  (4ms)` as each test finishes. The output stream fshw already tees into the run log is
  also fed to the profile, which keeps every column-0 result line (indented test output
  is not one) as a test that ended when its line arrived. With no report, `finish` writes
  class lines from those results, each tagged `"source": "console"`; report-derived lines
  say `"source": "report"`, and the report still wins when there is one. A class is
  the longest dotted prefix of the name with no space or `(`, since a killed host never
  wrote `extra.type`. **Breaking (API):** `Profile.Line.Class` carries a `ClassSource`. A class line written
  by 0.13.0-alpha.93, which has no `source`, still reads, as a report's.
  Measured cost: host side, 12 interleaved pairs over 903 fast tests showed a median
  paired difference of +60 ms on ~7.6 s (0.8%), inside run-to-run noise of ±10%; ~120 B
  of console per test. fshw side, 0.59 µs per output line, 1.1 ms for a 903-test log.
  (AUTOMATION-1300, slice 2.)

## 0.13.0-alpha.93 - 2026-10-27

- **feat: every test project leaves a profile of its run, even when it is killed.**
  `.fshw/test-runs/<runId>/<Project>.profile.jsonl`, streamed by fshw beside the run log:
  the cores, `timeoutSec` and load at launch; the host's pid; every 5 s the 1-minute load
  and the CPU time of the host's process tree (`dotnet run` → controller → host, exited
  members keeping their last reading); the wall time, CPU time and outcome at the end; and
  one line per class of the CTRF report — tests, summed duration, span, and the load per
  core over that class's own window with a `contended` flag (mean ≥ 1 runnable thread per
  core; unknown, never quiet, without samples). A host killed at its timeout writes no
  report, so its profile says why there are no class lines instead; a daemon that dies
  mid-run leaves every line up to its last sample. Measured cost: 12 ms per sample
  averaged (the process table is read every 6th sample, 67 ms each), 0.24% of a 5 s
  interval, in the daemon rather than the host. A starved project's first-attempt profile
  is set aside with its report and log. Read with `Profile.read`; not a verdict input.
  (AUTOMATION-1300, slice 1 of: per-class timings for killed hosts, an `insights`
  report, verdict links for timeout reds, child processes per test.)

- **fix!: runtime coverage that did not ingest is that project's debt, not the suite's.**
  One project's ingest failure (`SQLite Error 5: 'database is locked'`) made what is owed
  unknown for the whole suite: every run was FULL SUITE until one passed every project,
  and the marker it left made the next daemon start the same way (six hours of full-suite
  lands on one machine). What is unknown is that project's runtime coverage, so it now
  runs in full until a run of it passes and ingests; every other project selects as usual,
  before and after a restart. The failure is recorded in
  `.fshw/test-prune/runtime-coverage-not-ingested.json` (project → reason) before the
  owner hears of it, and removed when no project owes; an unreadable record is unknown
  debt, named. A cached green is refused while a project owes. **Breaking (API):**
  `VerificationDebt` has a new `CoverageNotIngested: Map<string, string>` field;
  `armRuntimeCoverageUnknownDebt` is `armCoverageNotIngested`; `zeroAffectedWidening` takes
  the owed projects and `ZeroAffectedWidening` has a `CoverageNotIngested` case.

- **fix!: a full suite widened for unknown verification debt says why.** Every cause of
  unknown debt (an unreadable pending-verification or outstanding-failures ledger, an
  unfinished runtime-obligation write, an unfinished debt publication, runtime coverage
  that did not ingest) was logged as "Scope: FULL SUITE (unreadable pending-verification
  ledger)". On one land daemon that line ran for six hours, across a restart, while the
  pending-verification ledger read fine: a project's runtime coverage had failed to ingest
  (`SQLite Error 5: 'database is locked'`). The Scope line, the drain line, the
  zero-affected widening and the recovery line now name each cause with its record's path
  and reason. **Breaking (API):** `VerificationDebt.RecoveryOutstanding: bool` is replaced
  by `UnknownDebt: string list` (a `RecoveryOutstanding` member remains, read-only);
  `RuntimeCoverageFailed` carries the failure's reason; `ZeroAffectedWidening.UnreadableLedger`
  is `UnknownDebt of causes`.

- **fix!: one project's launch stall costs only that project's evidence.** A project whose
  test host showed no sign of life within the launch deadline ("launch produced no live
  process within 300s — box overloaded") raised out of the whole run, which completed
  `Aborted` with no results: every other project lost what it had verified (or was
  cancelled mid-run), and the next run ran all of them in full again. The stall is now
  that project's own `TestsErrored` result — nothing verified, never a pass — and the run
  completes with every other project's result, so only the stalled project still owes a
  whole-project run. **Behaviour:** a run whose only selected project stalls now ends
  verified-nothing (exit 2, as for a killed host), not `Failed`; the stall reason is in the
  error ledger and the daemon log.

- **fix!: a restarted daemon keeps the whole-project test evidence the last one earned.**
  Whole-project evidence lived only in the daemon's memory, so every new daemon ran every
  test project in full on its first run ("Evidence gap: 7 project(s) have no whole-project
  run under the current project model"), however little had changed. It is now recorded in
  `.fshw/test-prune/whole-project-evidence.json`, beside `full-suite-baseline.json`, as each
  project's compile-input identity (`ProjectModel.ProjectInputs`: its compiler options and
  those of everything it references, paths spelled relatively). A new daemon restores it,
  and a project stands as run whole while its compile inputs are the ones recorded; one
  whose inputs moved runs in full. Changes to sources are still owed through the
  pending-verification queue, as for the full-suite baseline. The record vouches for
  coverage only, never for a green, and an unreadable record is treated as none (and
  logged with its path). **Breaking (API):** `TestPruneState` has a new
  `RestoredEvidence: EarnedEvidence option` field.

- feat: `TestConfig.CheckSkip` (`CheckSkip`: classes, the `SkipWidening`s that may skip them,
  an exclude template). When a `check` launch takes a project whole and every reason it does
  is a listed widening, the project runs under the exclude filter without the listed classes
  it did not select by name. `confirm`, an evidence gap, a project-level red, a coarse
  fallback, an unreadable ledger and a missing full-suite baseline always run them. The launch
  records `ProjectExcept` and its coverage is the classes its report shows ran, so the run
  never counts as whole-project, full-suite or publishable evidence. The would-have-run
  projection applies the same decision.
- feat: `ProjectAttribution.SkippedClasses` names what a run left out; the scope's
  `selectedBy` entry writes it as `skippedClasses` only when non-empty.
- Breaking: `TestConfig` has a new field, `CheckSkip`; `ProjectSelection` has a new case,
  `ProjectExcept`; `ProjectAttribution` has a new field, `SkippedClasses`.

## 0.13.0-alpha.92 - 2026-10-25

- chore: FSharp.Core is pinned exactly at `[10.1.402]` instead of floating within `10.1.*`.
- deps: TestPrune.Core 13.4.1 and TestPrune.Trace 0.7.4. Index schema 21 -> 22: an existing
  index is recreated on first open (logged as `TestPrune DB was recreated (schema change)`),
  so the first scan re-indexes every file. A property's accessor or initializer edit now
  selects its tests.

## 0.13.0-alpha.91 - 2026-10-25

- Finish: AUTOMATION-1313 fshw findings: tree-bound analyzer findings with codes
- Finish: AUTOMATION-1288 coverage argsTemplate expands {repoRoot}

## 0.13.0-alpha.90 - 2026-10-24

- fix: a killed host's abort reason counts the rows its partial CTRF report lists. It
  printed `summary.tests` as the row count, so a crashed host's report listing thousands
  of rows read "0 row(s)". It now gives the row and failed-row counts, then the summary's
  own counts, named as the summary's.

- fix: a timed-out project with no parsed `failed` line is no longer called "run failed"
  in the daemon log. The explanation that follows the `TIMED OUT (infrastructure)` line
  now says "run timed out after Ns and its host was killed but no per-test 'failed' line
  was parsed". An exited red still reads "run failed".

- **fix!: `check-reach` answers for the run it is asked about.** The plugin kept only the
  newest completion's check-vs-confirm projection, and `confirm` grades the run its
  receipt names. A later completion that leaves the receipt standing — the zero-selection
  "already verified" skip a confirm's own scan provokes — replaced the graded run's
  projection with one for a run nothing grades, so conditional failure recall never
  measured on a real confirm ("check-reach recall names run X, but the graded run is Y").
  `TestPruneState.CheckReach` becomes `CheckReaches`, every completion's projection keyed
  by run, newest first and bounded at `SessionRunLedger`; `check-reach` takes an optional
  run id and answers for that run (the newest without one, as before).

- **feat!: a declared timeout under measured CPU starvation is re-run alone, once.** A test
  project may declare `starvation` (`{ "onTimeout": "rerun-alone" }`, optional `classes`,
  `loadPerCore`, `share`). The plugin samples the 1-minute load average while it runs; a
  result whose every failure is a timeout (the project's `timeoutSec`, or a CTRF report whose
  every failed row is an xUnit per-test timeout in a declared class), on a box starved for at
  least `share` of the samples, is re-run once after every other project of the run, and the
  re-run is the result reported. An assertion failure is never re-run. The first attempt's
  artifacts move to `starved-attempt/` in the run directory and `<Project>.starved.json`
  records both attempts and their load (`Starvation` module). A green earned that way is not
  published as test evidence. Breaking: `TestConfig` has a new field, `Starvation`.

## 0.13.0-alpha.89 - 2026-10-19

- **feat!: every launch says which cause selected each test project.** A run's
  selection is the union of the symbol-precise classes and every widening (dependency
  fanout, the coarse fallback, evidence gaps, runtime coverage, outstanding reds,
  always-classes, the full-suite scope), and the widenings were unioned before anything was
  reported, so a wide selection could not be told from an honest one. `TestRunLaunch` and
  `TestEvidenceReceipt` gain `SelectedBy: ProjectAttribution list` — each selected
  project with its `SelectionCause`s, widest first — and the daemon log gains a
  `Selected by: ProjA <- dependency-fanout, changed-symbols; …` line for every run that
  executes. The `test-scope` reply carries it as `selectedBy` beside a `full` or
  `filtered` scope. Breaking: code that builds either record must set the new field.

- fix: the dependency-fanout walk of a project directory stops at `SafeWalk.MaxDepth` levels
  and lists each level through `SafeWalk.subdirectories`. It already skipped symlinked
  directories, but had no depth cap, so a cycle that evades that guard (a bind mount) could
  walk forever. A subtree it stops short of contributes the "could not hash" sentinel under
  its own path, as an unreadable directory does, so it can never read as unchanged.

## 0.13.0-alpha.88 - 2026-10-18

- **fix!: `createWithTracesIn` takes the daemon's `exclude` patterns as its first
  argument**, and the test-evidence wiring keys with them instead of with none. The verdict
  tree hash honours `exclude` and the evidence key did not, so two checkouts of one commit
  whose tree hashes agreed still got different keys whenever an excluded file under a
  project directory differed between them, and nothing was reused. `createWithTraces`,
  `createWithScope` and `create` pass none, as before.

- **style!: `TestPrunePlugin.DefaultCoverageArgsTemplate`, `TraceSettings.DefaultDbPath` and `TraceSettings.DefaultVerifyTimeoutSec` are PascalCase (were camelCase)**: `[<Literal>]` values are PascalCase (FSharpLint `literalNames`).

## 0.13.0-alpha.87 - 2026-10-18

- fix: a queued impact rerun is judged stale only when nothing is owed, no dependency
  fanout remains, and the evidence covers the current tree. A run that executed nothing (one
  every client abandoned, or one whose artifacts or test host were unavailable) discharges
  nothing, but the debt alone cannot show that when the tree moved only by an edit the
  symbol diff sees as changing no symbol. The rerun a build queued behind such a run was
  dropped as "stale — the completed run cleared all verification debt", nothing else
  launched, and the check ended with no verdict for the edited tree. The rerun now launches
  and verifies it.

## 0.13.0-alpha.86 - 2026-10-18

- fix: an edit the symbol diff sees as changing no symbol (a comment) to a compiled F# source
  file no runnable test covers no longer runs every test project in full. What executes the
  file is known, and it is nothing, so it adds no class: with `alwaysClasses` declared the
  run is exactly those classes and earns a receipt for the edited tree, and an uncovered file
  edited beside covered ones no longer widens their narrowed run. With no `alwaysClasses`
  declared the edit still runs every project in full, since nothing short of a run can earn
  evidence for the edited tree. A file the impact index holds no symbol for still refuses the
  narrowing. See docs/adr-039.

## 0.13.0-alpha.85 - 2026-10-18

- feat: `TestConfig.AlwaysClasses` names test classes every impact-filtered launch includes,
  for tests that read the source tree as data and so have no symbol edge to what they police.
  They are added to every filtered selection and to the would-have-run projection; an empty
  selection (every project in full) and a project already running in full are left alone. An
  edit whose every changed symbol has no covering test runs those classes instead of taking the
  nothing-to-verify skip. The test-evidence key does not include them: they change what a
  filtered run selects, not what a full green means.
- Breaking: `TestConfig` has a new field, `AlwaysClasses`.

## 0.13.0-alpha.84 - 2026-10-18

- feat(test-prune): optional tests.maxParallelProjects caps concurrent test groups
- Merge: optional tests.maxParallelProjects caps concurrent test groups, longest first

## 0.13.0-alpha.83 - 2026-10-17

- perf: after a green, an edit the symbol diff sees as changing no symbol (a comment, a moved
  line) to compiled F# source files no longer runs every test project in full. The run is
  narrowed to the classes covering every symbol the edited files hold, plus the tests they
  declare, and earns a receipt for the edited tree. Any other moved path, a file the index
  holds no symbol or covering test for, or a tree the symbol diff has not folded yet keeps the
  whole-project run. See docs/adr-039.
- Breaking: `TestPruneState` has a new field, `EvidenceManifest`; `TestRunInputs` has new
  fields, `EvidenceManifest` and `SealedTree`.

- feat!: `tests.maxParallelProjects` support. `createWithTracesIn` takes `maxParallelProjects: int option`
  after `initialMode`: `Some n` runs at most `n` test groups at once, longest expected wall first
  (`GroupSchedule.expectedWalls`: each project's longest wall in the retained CTRF reports of runs that ran tests; a group
  with any project lacking history goes first, in configured order), and a group still queued when
  the run is cancelled never starts. `None` launches every group at once, as before.

## 0.13.0-alpha.82 - 2026-10-17

- feat!: `TestEvidenceRun.Wiring` gains `Loaded`, the environment and env-file hashes the daemon
  started with, captured once when it wires evidence and passed to every key. The daemon logs
  each captured variable by name and set/unset only.

## 0.13.0-alpha.81 - 2026-10-17

- fix: every daemon-log pointer names the configured log, with a guard against new literals

## 0.13.0-alpha.80 - 2026-10-17

- fix(test-prune): an unfiltered in-flight run absorbs triggers it already satisfies

## 0.13.0-alpha.79 - 2026-10-17

- fix: a console line counts as a failing test only in the runner's result shape,
  `failed [(qualifier)] <name> (<duration>)` (`isFailedTestLine`). Prose that starts
  with "failed" no longer files a red under a test that does not exist. A class-scoped
  red whose class a run selected, in a project that then passed with a complete CTRF
  report that has no row for that class, is retired (`OutstandingFailure.partitionAbsent`,
  `classesRunOfReport`).

## 0.13.0-alpha.78 - 2026-10-17

- feat: a session that launches only requested runs (`RequestedOnly`) can be asked for
  the run it owes. `set-scope {"scope":"owed"}` arms it (`TestMode.armOwedRun`) and
  launches the run its builds held, applying every widening a build's run would; with
  nothing held yet, the next build's run launches. Once a requested run has executed,
  the session returns to the mode it started in (`TestMode.afterRunIn`; `afterRun` is
  `afterRunIn TestMode.initial`), so a daemon started `RequestedOnly` holds again.

## 0.13.0-alpha.77 - 2026-10-16

- **feat!: a test project whose inputs are byte-identical to a green another checkout
  earned is not launched again. `TestRunLaunch` has a new field, `Reused`**, so code
  that constructs it must supply it (`Map.empty` for a run that reused nothing). After
  impact selection, each project about to launch is keyed (`TestEvidenceKey`) before
  the run builds anything; a project with no outstanding failure whose key matches an
  entry in the box-wide evidence store is not launched, its stored CTRF report and
  coverage are filed in this run's directory, and it reports `reused: earned by run …
  in …`. At completion every key is computed again: a reuse whose key moved is
  withdrawn as a deferral and runs next, and a project that really ran publishes its
  green only when it ran unfiltered, passed every test on the first attempt, wrote every
  report the gate grades, and its key held still for the whole run. `confirm` and
  `run-tests` force runs never reuse, a run that reused anything never earns a
  full-suite baseline, and a run that is owed one (or owes a full suite to an
  unreadable ledger) consults no evidence, so a fresh checkout runs its suite once before
  it reuses anything. `FSHW_TEST_EVIDENCE=0` turns the whole mechanism off. A
  run logs `test evidence: reused N, moved N, missed N, written N`.

## 0.13.0-alpha.76 - 2026-10-16

- fix!: a #nowarn file no longer turns the evidence receipt red after an edit

## 0.13.0-alpha.75 - 2026-10-16

- **fix!: an impact-selected test run is cancelled, and its test hosts reaped, once
  every client whose check set it off has gone. `TestPruneMsg` has a new case,
  `TestRunWithdrawn`**, so code that matches it exhaustively must handle it. A run the
  daemon owes (a watcher edit, a scan no client claimed) is never cancelled. A cancelled
  run ends `Aborted`, reports nothing, leaves no run in flight, and leaves what it would
  have discharged owed for the next run. A cancelled `run-tests` force-run no longer
  leaves its run recorded as in flight either.
- **fix: a source edit in a referenced project no longer force-runs every dependent
  test project in full.** The dependency-fanout fingerprint hashed each referenced
  project's built DLL, and the rebuilt bytes move with any edit, so every edit under
  `src/` ran the whole of each dependent test project (on FsHotWatch itself, all
  5,420 unit tests, about 290 s) however precise the symbol-diff selection was. The
  fingerprint now hashes only what the symbol diff cannot see: the restored package
  graph (`obj/project.assets.json`), every non-compiled file in the project's
  directory (its `.fsproj`, embedded resources, content, C# sources, props and
  targets) and the `Directory.Build.*` / `Directory.Packages.props` files above it. A
  project with no restore output falls back to its DLL's bytes, a directory that
  cannot be read counts as unhashable rather than absent, and with no project model
  every source counts as an input. An edit that changes no symbol at all (a comment)
  still runs each runnable project in full once, to earn evidence for the edited tree.

## 0.13.0-alpha.74 - 2026-10-16

- **fix!: a test run whose test-host kill timed out no longer wedges the daemon.
  `TestHostUnavailable` has a fourth field, `opened: TestRunStarted option`**, so code
  that constructs or matches it must supply it. Such a run's result was dropped, which
  left three things behind: the build-artifacts lease `Invalid` (every later launch
  was refused with "the preceding build left invalid artifacts"), the run it had started
  never completed (so the build plugin deferred every build while it waited for it), and
  a `run-tests` client waiting until its `waitSec` ran out. The run now ends
  `Aborted`, its client is told why, the lease stays valid, and what it would have
  discharged stays owed for the next run.

## 0.13.0-alpha.73 - 2026-10-15

- **fix!: a scan that leaves a checkable file of the project model without a completed
  analysis refuses the green in a repository that configures test projects, naming the
  file. `TestPruneState` has a new field, `CohortSeal: AnalysisEvidence option`**, so
  code that constructs the record must set it. The cohort seal, which accounts for
  every checkable file of the model, was minted only for analysis-only daemons, so with
  tests configured a file the scan failed to check (a check that threw, a file with no
  project options) left nothing refusing: the test receipt graded a run selected without
  that file's symbols. The seal is now minted whether or not tests are configured, and
  the test evidence the verdict grades (the published receipt and `test-scope`'s graded
  evidence) carries its refusals. An analysis-only daemon's receipt is unchanged; a
  daemon that runs tests still publishes no analysis-only receipt beside its test one.
- fix: a test host that overruns its `timeoutSec` is stopped from the bottom up
  before its tree is killed. SIGTERM goes to the deepest processes only, and the tree
  gets 15s to exit. The coverage controller above the host then restores the
  assemblies it instrumented once the host is gone. Before, the whole tree was killed
  at once, so the `X.dll.orig` backups were left behind and the next run loaded the
  instrumented copies. Signalling the whole tree, even with SIGTERM, loses the
  restore too: it ends the controller before the host does.
- feat: a timed-out project leaves `<Project>.timed-out.json` in its run directory
  and ends its output log with one line naming the timeout, when the host was spawned
  and how its teardown went. Before, the only trace a timed-out host left was a log
  without a report.

## 0.13.0-alpha.72 - 2026-10-14

- **feat!: `createWithTracesIn` takes a `TestPrune.Domain.WalkPolicy` after `dbPath`**,
  and the plugin opens its index with `Database.create(dbPath, policy)`, so impact
  selection and covering-project debt follow it. Pass `WalkPolicy.FollowAll` for today's
  behaviour; `create`, `createWithScope` and `createWithTraces` do, so their default is
  unchanged.
- deps: TestPrune.Core 13.4.0 and TestPrune.Trace 0.7.3. Index schema unchanged (21).

## 0.13.0-alpha.71 - 2026-10-14

- fix: the test-impact DB write declares itself as bounded work
  (`test-impact DB write: <n> file(s) to <db path>`) inside the impact selection, logs its
  elapsed time when it returns, and a write refused for a lock (`SQLITE_BUSY`/`SQLITE_LOCKED`)
  is re-raised naming the database, the file count and how long it waited.
- fix: a test whose backticked name contains `.` (`` member _.``parses v1.5 input`` ``,
  reported as `Ns.Tests.parses v1.5 input`) is joined to its own test class. The runner's
  name was split at its last `.`, which filed the red under the class
  `Ns.Tests.parses v1`. That class is not in the index, so check-reach counted the
  failure as a selection miss, the quarantine re-ran it under a class filter that
  matched nothing, a class-filtered green never retired it, and its source file was not
  found. Names now split against the classes the run's CTRF report declares (each row's
  `suite` path) and the index stores, and the last `.` is used only for a name no known
  class prefixes. `splitTestName` is that one split, used by the console parser, the
  CTRF readers and recall.
- fix: a cold daemon runs the suite once when the boot scan finishes checking after
  the full-suite run has finished. The build launches that run before the scan has checked
  the tree, so the scan's symbols usually arrive after the run's result is folded. There
  is then no run in flight to attach them to, and the plugin launched a second run over
  the same tree. That happened on both `check` and `confirm`. Now, when the last completed run
  passed every runnable project in full over the tree and project model that the boot
  scan sealed, and every file the scan checked is part of that tree, that run covers the
  scan's debt and no new run launches. An in-session edit, a file outside the hashed
  tree, a missing baseline, an unreadable ledger, or a pending dependency force-run still
  launches its own run.

## 0.13.0-alpha.70 - 2026-10-13

- fix: `test-results` and `test-scope` no longer report the previous run as settled while
  a finished run's result is being folded. Between the run's worker exiting and its fold
  committing, `test-results` answered with the previous run's results and `test-scope`
  graded the previous run's scope, while its comment said an in-flight run reports
  `running`. Both now answer `settling` in that window (`{"status":"settling"}`,
  `{"kind":"settling", ...}` with `runId: null`), and `confirm` reads it as "no verdict
  yet".
- fix: the stale-artifact preflight repairs every differing build-output copy in a test
  project's bin in one round. Before, it repaired only the first copy it found in each
  round and refused after 8 rounds, so a bin holding more than 8 stale copies failed the
  run with "STILL stale after 8 automatic repair round(s)". `MaxRepairRounds` now
  bounds rounds of re-detection. A copy that is stale again after this run repaired it
  refuses at once and names the file. New `ArtifactFreshness.differingCopies` lists
  every such copy.

## 0.13.0-alpha.69 - 2026-10-08

- deps: TestPrune.Core 13.3.3 (index schema 21) and TestPrune.Trace 0.7.1, built against
  it. Each dependency edge stores its owner file as an integer id into `source_files`,
  which shrinks `test-impact.db`. The first run after upgrading recreates the index and
  re-indexes the whole repository, and recorded traces are not read until the next full
  run re-records them.

## 0.13.0-alpha.68 - 2026-10-08

- **feat!: `TestMode` gains a third case, `RequestedOnly`** (`TestMode.startingWith false`):
  a match over `TestMode` must handle it. It is a session that launches only
  the runs a command requests. A build or an edit leaves its debt owed and launches
  nothing, and the plugin reports that no owed run was launched. `set-scope` cannot select
  it. `TestMode.launchesOwedRuns` asks the question; `createWithTracesIn` takes the
  starting mode.

## 0.13.0-alpha.67 - 2026-10-06

- fix: a file deleted together with its `<Compile>` entry loses its key in
  `file-freshness.json` when the project model moves, instead of keeping it until the
  daemon restarts. The drop is logged at Info.

## 0.13.0-alpha.66 - 2026-10-06

- feat: logging. Ignoring a `FileChecked` or `BatchChecked` captured against a replaced
  project model is logged at Info, up from Debug.

## 0.13.0-alpha.65 - 2026-10-05

- fix: a cold `check` could end red with "no evidence receipt for the graded run … — nothing
  vouches for this green" right after its full suite passed. A quiet completion (nothing
  to select) that folded while an obligation was owed — symbols the cold scan delivered
  while it was in flight — kept the full suite's receipt but published an evidence of its
  own, so the receipt and the evidence named different runs. The narrower run that then
  verified those symbols found no evidence for the receipt's run to keep and published its
  own, and `test-scope` graded the full suite while the evidence named the narrower run. A
  completion that keeps the receipt now keeps the evidence that receipt's run earned, and,
  under a model, a receipt is kept only while that evidence is held. A whole-suite receipt
  bound to the tree has run every test that tree has, so its evidence stands for an
  obligation owed on it; a narrower receipt's evidence refuses for what is owed.

- feat: the `test-scope` reply sends `evidence: {runId, modelGeneration, refusals}` for the
  run it grades, read from the same state as `runId` (`null` when none is held under the
  current model), so the run and its evidence are one snapshot.

- feat: logging. A completion that leaves the receipt and the model evidence naming
  different runs logs a warning naming both.

- feat: the `test-scope` reply lists the changed files whose changes selected no tests, as
  `notSelected: [{file, reason}]` on every branch (`NotSelectedReason`, `NotSelectedFile`). A
  file enters when FCS reports errors for it (`FileFreshness.FileUnverified`) and leaves when a
  later check of it is diffed.

- feat!: the `test-scope` reply names why a `full` scope covered every project, as `cause`
  (`FullSuiteCause`, wire tokens in `FullSuiteCause.token`). The launch decides it
  (`fullSuiteCauseOf`) and the evidence receipt carries it. **BREAKING** (F# API):
  `TestRunLaunch` and `TestEvidenceReceipt` have a required `FullSuiteCause` field.

## 0.13.0-alpha.64 - 2026-10-05

- deps: TestPrune.Core 13.3.2 and TestPrune.Trace 0.7.0. Traced runs record metadata reads
  (file and directory times, attributes, Unix mode, `FileInfo.Length`) as a `meta` input
  hashed over content and permissions, and a trace dump holding an input kind this version
  does not know marks only that test's scope incomplete instead of rejecting the dump.

- fix: a test host killed at its timeout is no longer reported as having "ran to completion".
  A host that printed a full runner summary ("Passed!", total, failed 0) before its timeout
  killed it took the completed-run branch, so the message said the run ran to completion and
  that the CTRF report named the failing tests. Both failure messages now take how the run
  ended: a timed-out run says "run timed out after Ns and its host was killed", quotes what it
  printed before the kill, and never takes the completed-run branch. A completed run says the
  CTRF report names the tests only when the report has failed rows. The daemon log line for a
  timed-out project reads `TIMED OUT (infrastructure) after Ns`, not `FAILED`.

## 0.13.0-alpha.63 - 2026-10-01

- fix: a later narrower run replaces a whole-suite receipt that REFUSED a green. A full suite
  with a failed or timed-out project kept grading that frozen refusal over every later
  impact-filtered `check`, even one that reran the failed project in full and passed it, so the
  verdict stayed incomplete over a green tree until something ran the whole suite again. A
  narrower run still keeps a CLEAN whole-suite receipt, as before; after a refusing one it earns
  its own, graded from the failure ledger and the pending queue as they stand.

- deps: TestPrune.Trace 0.6.1. Traced runs record reads through the remaining listing and open
  overloads (`EnumerationOptions` listings, `DirectoryInfo` directory listings,
  `File.OpenHandle`, the remaining `FileStream`/`StreamReader` constructors, `FileInfo.Open`,
  `File.ReadLinesAsync`), and a traced app can note a read the weaver cannot see with
  `Scopes.NoteInput`.

## 0.13.0-alpha.62 - 2026-09-30

- fix: a test run no longer launches while the host is discovering its project model. A launch
  read the model's generation as none during a discovery, so a run completing under the new
  model was revoked whole ("the project model was replaced between launch and completion"). On
  a cold daemon that was the first full-suite run `confirm` asked for, which also left later
  runs to re-run every project untraced. Every launch now waits (up to 5 minutes, logged) while
  a discovery is in flight, then reads the model. A host that has observed no discovery does
  not wait.

- feat: each run keeps its own copy of the raw coverage each project wrote, as
  `.fshw/test-runs/<runId>/<Project>.coverage.cobertura.xml`, beside its CTRF report and output
  log. The per-project baseline and partial files are still overwritten by every later run.

## 0.13.0-alpha.61 - 2026-09-30

- deps: TestPrune.Trace 0.6.0. The environment fingerprint of a stored trace now includes
  how the test assembly was woven, so a project switched between `sites` and `full` never
  reads the other mode's traces back; every fingerprint changes, and traces recorded by an
  earlier version are recorded again on the next traced run. A recursive directory listing
  is recorded over its whole tree, and a test inherits the static init of a module whose
  value it reads. Trace's API changes (`Audit.observe`, `Audit.compareTest`,
  `Audit.auditAlone`, `TestAudit.UncoveredInit`, `InputKind.DeepDirectoryListing`,
  `ShadowBin.Shadow.WeaveTests`, `Fingerprint.gather`) touch no API this plugin uses.

- feat: a test project can set its own trace weave mode. `TraceProject.TraceWeave` carries
  it, and `TraceRun.decide` weaves the project's test assembly with it instead of
  `TraceSettings.WeaveTests` (`TraceRun.effectiveWeave`). Woven output stays cached per
  mode: the weave cache key includes each assembly's mode, so switching a project between
  `sites` and `full` never reuses the other mode's woven copy.

- **feat!: `createWithTraces` takes `weaveOverrides: Map<string, TraceWeaveTests>` after
  `untracedProjects`, and `TraceProject` has a `TraceWeave: TraceWeaveTests option`
  field.** Pass `Map.empty` and `None` for the previous behaviour.

- fix: a run that ran every configured project in full but that `tests.traces.record:
  "full-runs"` does not record (one launched under impact selection, such as a cold
  daemon earning its baseline) is no longer skipped in silence. Each project that takes
  part stores and logs a refusal, "not-recorded: tests.traces.record is "full-runs",
  which records only a run `confirm` launched; …", and the run logs one warning. An
  impact-selected subset is still skipped without a word: that is what `full-runs` means.
  Considered and not done: recording every run that happens to run the full suite. It
  would quietly add tracing overhead to `check` runs that widen to the full suite.

- **feat!: `TraceRuntime` has a `RunsEveryProjectInFull: bool` field.**

- fix: `confirm`'s full-suite scope is no longer spent by a run that executed nothing.
  When every project of the confirm's run was deferred (stale build output), had its
  results revoked by a project-model move, or the launch found no artifacts or test host,
  the scope reverted to impact selection anyway. The relaunch after the rebuild then ran
  as a `check`: the suite still ran in full, but as check-mode runs, so
  `tests.traces.record: "full-runs"` recorded nothing and said nothing. The scope now ends
  only with a run that executed at least one project to a verdict, and the log says
  "Scope stays FULL SUITE" when it holds.

- **feat!: `TestMode.afterRun` takes `executedAny: bool` after `launchedUnder`.**

## 0.13.0-alpha.60 - 2026-09-30

- deps: TestPrune.Core 13.3.1 and TestPrune.Trace 0.5.0. An edit to the body of a generic
  record or union now changes the type's hash, so its dependents are no longer skipped after
  such an edit, and traces map a generic union's cases instead of reporting them as unmapped.
  The index schema moves from 19 to 20: the first open after upgrading recreates the index,
  and the first check runs the full suite.

- fix: a traced test launch killed at the project timeout is no longer relaunched
  untraced. The relaunch got a fresh timeout, so a project that overran its timeout
  ran for up to twice it. The timeout is now the project's outcome, and its traces
  are stored as refused ("the traced launch timed out; the project was not re-run
  untraced"). A traced launch that crashes or exits without a test report is still
  relaunched untraced with the full timeout.

- **BREAKING (API): `TraceRun.untracedRetry` takes the launch's `ProcessOutcome` instead of a
  `succeeded: bool`, and returns a `TracedFailure option` (`RelaunchUntraced reason` or
  `KeepTimeout reason`) instead of a `string option`.**

## 0.13.0-alpha.59 - 2026-09-29

- deps: TestPrune.Core 13.3.0 and TestPrune.Trace 0.4.1. The index now records F#
  `inline` members, so a test that reaches code only through an inline function is
  selected when that code changes. The index schema moves from 18 to 19: the first
  open after upgrading recreates the index, and the first check runs the full suite.

- fix: a test file's analysis now always reaches the impact index, so a change to what
  it tests can no longer read as "covered by nothing" and skip that test. A `FileChecked`
  task-cache entry was written while the file's analysis was only pending, before the
  flush that indexes it. When a project-model change retired that analysis (or a
  restart dropped it), every identical later check replayed the entry, skipped the
  analysis, and the file stayed out of the index until its bytes changed. A real edit
  to a symbol only that file tests then selected no test and took the zero-test
  "nothing covers this change" green, most visibly when a build held its launch for the
  diff. The index is now the one record of what has been analysed: each flush writes a
  file's analysis identity (source and compiler signature) in the same transaction as
  its symbols. The `FileChecked` cache is derived from it and may replay only an analysis
  the index holds, with nothing newer pending for the file; anything else is analysed
  again. The first check after a file is indexed therefore analyses it once more, and
  later checks replay as before. Until a retired file is analysed again, runs fall back
  to every test project, no change is dropped as uncovered, and the zero-test green is
  refused. Both are logged.
- change: the `test-scope` and `check-reach` replies carry the scope label under
  `kind`, the key the verdict file's `scope` object uses, instead of `scope`. A CLI
  from before this change reads a newer daemon's reply as an unreadable scope and
  refuses a verdict rather than guessing.

## 0.13.0-alpha.58 - 2026-09-28

- fix: a run whose `beforeRun` generates output now reliably binds its receipt to the tree
  the tests run against, and a revocation always names the paths that moved, however many
  other trees the process reads during the run. The per-file entries of the last 16 trees
  read were kept in one process-wide store. Any other reader could evict a run's launch
  entries while the run was in flight: another repository in the same daemon, another
  workspace, or tests running in parallel. The run then kept its launch binding ("its
  per-file entries are no longer held") and was revoked as moved. The launch now carries
  its own entries, so nothing it needs can be evicted. `TestRunLaunch.InputTreeHash` is
  replaced by `InputTree: ReceiptTree option`, which holds the identity and its entries.
  `InputTreeHash` remains as a read-only member.

## 0.13.0-alpha.57 - 2026-09-28

- fix: a `check` right after an edit runs the tests the edit affects, instead of every
  project in full. A scan waits for the build before it type-checks, so `BuildSucceeded`
  arrived before the edited files' check results. With nothing owed, zero classes were
  affected, the tree had moved since the last evidence, and the run widened to the whole
  suite. A build whose run only the symbol diff would select, over a tree that no
  check-result fold has described yet, now holds its launch for the next `BatchChecked`
  and selects from the folded diff. When that diff selects nothing, the run widens to
  every project exactly as before, so no test is skipped that would have run. The hold
  never blocks the mailbox and is bounded (5 min, then it launches without the diff);
  both ends are logged. A launch that runs something regardless (no session baseline
  yet, owed symbols, dependency fanout, projects with no evidence under a new model,
  outstanding failures, analysis gaps, a full-suite scope, no project model) launches at
  once.

## 0.13.0-alpha.56 - 2026-09-28

- fix: a traced run no longer joins its traces against a symbol index that is still
  folding. On a cold daemon, a run could finish while analysis events admitted during it
  were still queued in the plugin's mailbox. Ids those events would have indexed were then
  reported `case-not-indexed` / `type-not-indexed` / `not-indexed`, and the traces were
  marked incomplete only because of timing. Ingestion now waits until the plugin has folded
  every event admitted before ingestion began. The wait is bounded at 5 minutes and
  cancelled with the run. Every traced ingest logs how long the fold took (`traces: the
  symbol index folded the events admitted before ingestion in <n>ms`). A traced project whose
  index is still folding at the bound is stored as not recorded, with the reason
  `index-unsettled`, rather than joined against a partial index. A run whose projects were
  all refused does not wait.

- obs: a receipt revoked because the test run itself wrote into the repository now says
  so, instead of "the input tree MOVED … edited while the run was in flight". A move is
  credited to the test run only when every moved path was changed or added, the watcher
  reported none of them while the run was in flight, and each was written after the test
  host started (after `beforeRun`). When the watcher observes every one of those paths
  (the model's checkable files, or F# sources and project files without a model), its
  silence rules out an edit, and the revocation reads "the test run wrote into the
  repository: <paths>": the tests are not hermetic, and re-running writes again. When
  any is a path the watcher does not observe (a stylesheet, a bundle), an edit made while
  the tests ran looks the same, and it reads "written while the tests ran, and no watched
  edit explains it (likely the test run; the watcher does not observe these paths):
  <paths>". An edit the watcher reports during the run, or a move that includes a
  removal, stays a plain MOVED.
- build(deps): bump TestPrune.Trace from 0.3.0 to 0.4.0

## 0.13.0-alpha.55 - 2026-09-27

- fix: a `tests.beforeRun` that generates files under a discovery root (a JS bundle, a
  stylesheet) no longer revokes the run it precedes with "the input tree MOVED". The
  receipt now binds to the tree as it is after `beforeRun`, the tree the tests actually
  run against, provided nothing a build compiles moved in between: no project, solution,
  props, restore or toolchain file, no declared verdict input, and no source file the
  project model compiles. If one did, the launch binding is kept and the run is revoked
  as before, because the test binaries predate the edit. The log says which way it went
  and lists the paths.
- obs: a receipt revoked because "the input tree MOVED" now names the paths that moved:
  `moved paths: changed (n): …; added (n): …; removed (n): …`, at most 10 per kind with
  the full count. The walk hashes files the watcher never reports, such as gitignored
  build output under a discovery root, so without the paths a revocation with no change
  event behind it could only be explained by reading ctimes.

## 0.13.0-alpha.54 - 2026-09-27

- fix: after a green full suite, a later run that selected nothing because nothing
  changed no longer shows "NOTHING VERIFIED: 0 test project(s) ran". While the full
  suite's receipt stands, the status names that run. A skip that ran nothing also no
  longer joins the session's run ledger, so a check no longer reports "the tests ran 2
  times" for a batch with no run directory.
- fix: a run that completes while the project model is being re-discovered waits
  (bounded, 5 minutes) for the re-discovery to settle before it is folded. It is then
  carried or revoked per project instead of revoked whole.
- build(deps): bump TestPrune.Trace from 0.2.1 to 0.3.0

## 0.13.0-alpha.53 - 2026-09-27

- fix: a project model re-evaluation no longer throws away a test run whose projects it
  did not touch. A long-lived daemon whose model was re-evaluated more often than a
  whole-project run takes (for example a build tool rebuilt in the same workspace) revoked
  every run and could never earn a receipt, so `confirm` never went green. Now a run that
  completes under a replaced model keeps the result of every test project whose compile
  inputs (options, source list and reference closure) are unchanged. Only the changed
  projects' results are revoked. Evidence, receipts and the whole-project evidence gap
  carry across such a re-evaluation per project in the same way. Breaking:
  `TestRunLaunch` and `TestEvidenceReceipt` have a new field `ProjectInputs`.
- fix: "seed '…' alone selects N of M tests" no longer reports a share above 100%. When a
  seed alone selects more tests than its whole queue, the line says the composition-root
  fail-safe is not monotone in its seeds, instead of calling the seed a hub.
- feat: logging. A run whose model moved while it ran logs whether it was carried, which
  projects were revoked, or that nothing could be shown unchanged.
- fix: a `confirm` could end red with "no evidence receipt for the graded run … — nothing
  vouches for this green" right after its full suite passed. A later impact-selected run
  over the same tree and model (`selected: yes`) kept the full suite's receipt, which
  `test-scope` graded, but replaced the model evidence with its own, so no evidence named
  the graded run. The narrower run now keeps both. Breaking: `ReceiptTransition` has a
  new case `Narrower`, and `TestEvidenceReceipt` a new field `ModelGeneration`.
- fix: a receipt earned under a replaced project model no longer grades. `test-scope`
  serves it only while the model it was earned under is still current, and a narrower run
  under a new model no longer keeps it. A `confirm` on a daemon whose model moved after
  its last run therefore reads a scope that is not a full suite and runs one under the
  current model, instead of grading the old run and ending red.
- feat: logging. Every launch logs the project model generation it was selected under and
  its mode (check or confirm). Every completion logs the generation it launched and completed under, what
  happened to the receipt and which run it now grades, and which run and generation the
  model evidence names. The end of a `confirm`'s full-suite scope is logged, and so is a
  receipt `test-scope` withholds because the model moved.
- build(deps): bump TestPrune.Core from 13.2.2 to 13.2.3
- build(deps): bump TestPrune.Trace from 0.2.0 to 0.2.1

## 0.13.0-alpha.52 - 2026-09-27

- fix: CTRF auto-detection (`reportVerificationFormat: auto`, the default) now finds a
  test project that references any xUnit v3 package carrying the Microsoft.Testing.Platform
  runner — `xunit.v3.mtp-v1`, `xunit.v3.mtp-v2`, `xunit.v3.core.mtp-v1`/`-v2` — not only
  `xunit.v3`. Detection keys on `xunit.v3.core.mtp-v*`, the package whose MTP bridge
  registers the CTRF switches, in the restored `obj/project.assets.json`; its version
  still picks the xUnit 3 or xUnit 4 switch names. Such a project previously got no CTRF
  report, so it lost per-test outcomes and trace recording refused it (`no-ctrf-report`).
- fix: after a green run, an edit that changes no symbols (a comment, whitespace, a
  non-source file under `src/` or `tests/`) is re-verified instead of ending `check` with
  "no tests ran (the daemon did not say why)". Two things went wrong. First, the
  `BuildCompleted` cache key names the changed symbols and project files, not the bytes,
  so the build replayed the earlier green without running the handler. `test-scope` then
  found its receipt bound to the old tree and sent no reason. Second, even when the
  handler ran, the zero-affected skip ("already verified") earned nothing on the new tree.
  Now a `BuildCompleted` never replays while no receipt is bound to the current input
  tree, and the zero-affected skip is refused there (logged as "no test evidence is bound
  to the tree as it is now"), so every runnable project runs in full once and earns a
  receipt for the edited tree. A later build over the same tree skips as before.
- fix: `test-scope` names why no tests ran whenever the completion behind it selected
  tests: `no-run-yet`, `tree-moved`, `tree-unreadable`, `evidence-revoked` (with
  `noTestsDetail`, the revocation reason) or `covers-nothing`. Before, all of these went
  out with no `noTestsReason`.
- Breaking: `TestPruneState` has a new field, `ReceiptRevoked`; `TestRunInputs` has a new
  field, `EvidenceTree`; new public type `UnverifiedTree`.
- fix: a traced run's JIT-verification child is now launched through fshw's process
  helper, so it joins the run's process scope. A daemon or run shutting down mid-verify
  kills it with the run's other children (it used to run on until the verify timeout), and
  it is visible to leak reporting.
- fix: cancelling a traced run stops trace preparation: the weave stops between assemblies
  and the verification child is killed, instead of the cancelled run waiting minutes for
  them to finish. A cancelled preparation is not stored as a refusal.
- Bundle TestPrune.Trace 0.2.0 (cancellable `TraceSession.prepareProjectWith` with an
  injectable process launcher).
- **BREAKING (pin):** TestPrune.Core 13.2.2 (index schema 18: existing test-impact
  databases are recreated on first open; F# exception types are now indexed). A consumer
  that pins TestPrune.Core itself must move to 13.2.2 with this release.

## 0.13.0-alpha.51 - 2026-09-26

- feat: opt-in per-test trace recording (`tests.traces` in `.fshw.json`; off unless
  configured). A run whose mode the policy records (`full-runs`: `confirm`/nightly;
  `every-run`: every run) launches each traced project's woven copy from
  `bin/Traced/<tfm>/` instead of its `dotnet run` line, then stores each test's trace
  (the symbols and repository files it executed) in a separate trace database
  (`.fshw/test-traces.db` by default). A project that opts out (`"traces": false`), or
  that tracing refuses, launches exactly as configured. A refusal is stored in the trace
  database and logged with its reason, one `traces:` line per project in the plugin's
  activity log: no CTRF report, an unrecognized `dotnet run` option, a non-`dotnet run`
  command, no build output, an empty weave (for example PDB paths mapped to `/_/`), a
  C#-only test app, or failed JIT verification. A traced launch that fails without
  writing its CTRF report re-runs untraced, so tracing cannot turn a run red. A traced
  run that reported is never re-run, so a real failure or a flake is not re-rolled. A
  trace that cannot back its claims (the input tree moved or was unreadable during the
  run, a test with no outcome) is stored incomplete with its reasons. Test selection and
  verdicts are unchanged.
- feat: `TestPrunePlugin.createWithTraces` registers the plugin with `tests.traces`
  settings and the opted-out projects; `createWithScope` is unchanged and records nothing.
- Bundle TestPrune.Core 13.2.1 (index schema 17, unchanged) and TestPrune.Trace 0.1.0.

- fix: after a project model change, or in a daemon that has not yet run every project
  whole, `check` earns a green in one run instead of refusing until a `confirm`. The
  evidence a run earns vouches for a filtered or skipped project only through a
  whole-project run under the current model, and a model change (a merge that touches a
  project file, a restart) leaves none. The launch still filtered those projects, so its
  evidence refused ("filtered execution without a whole-project baseline", "no result or
  baseline"), and the next `check`, owing nothing, selected nothing and kept the refusing
  evidence. The launch now runs in full every runnable project that the current model's
  evidence does not cover whole (logged as `Evidence gap: …`, and named when the
  zero-affected skip is refused). Under an unchanged model with evidence in hand, the
  selection is unchanged. Breaking: `TestRunInputs` has a new field, `Earned`.
- fix: a build that lands while the project graph is being rediscovered no longer erases
  the dependency fingerprints the next build compares against. It fingerprinted no
  project and replaced the stored fingerprints with that empty set, so the next build saw
  every project as new and fanned out none of them. A dependency changed across a
  rediscovery now fans out as it does anywhere else.

## 0.13.0-alpha.50 - 2026-09-26

- fix: an analysis-only daemon (no test projects) now earns a clean receipt after a
  scoped project-file change and after a restart over an unchanged tree. It carries the
  seal's retained files' analysis into the new model. A `FileChecked` replayed from the
  task cache now counts as that file's analysis for the current model, with the outcome
  the cached run reached, without re-running it. Before, a replay left the file's
  analysis at an older model (or absent after a restart), so the receipt refused every
  replayed file ("no completed analysis for the current model") and `check` could not
  be green.

## 0.13.0-alpha.49 - 2026-09-26

- Bundle TestPrune.Core 13.1.1

## 0.13.0-alpha.48 - 2026-09-26

- chore: an extension refresh logs each extension's stored edge count at info, with how
  long the refresh took.

## 0.13.0-alpha.47 - 2026-09-25

- fix: a finished tests run's result no longer waits behind the file checks queued
  before it. Its runs are declared `PluginWork.resultFirst`, so the result folds once
  the fold in flight commits. Before this, the result held the "tests" key and its
  green through every queued `FileChecked`/`BatchChecked` fold, and a restart in the
  meantime discarded it.

- fix: a `BuildSucceeded` arriving while a finished run's result fold holds the "tests"
  key queues its re-run without selecting. It read the key as free, ran the whole
  flush and impact query, and only then found the claim refused. The activity line
  names the holder: `queued re-run (tests key held by an uncommitted fold)`.

- **BREAKING:** TestPrune.Core 13.0.0. `ITestPruneExtension.AnalyzeEdges` takes no
  `changedFiles` and returns the extension's complete edge set; the plugin stores it with
  `Extensions.refreshExtensionEdges` (owner-scoped replacement) instead of
  `RebuildProjects`. Extensions re-run when a flush indexes something, on a process's
  first flush, and after a failure.

- fix: an extension that throws is logged and reported as an error under
  `<extension:NAME>` (`extensionLedgerKey`) until it answers again; its previous edges
  are kept, and runs take the unanalysable-file coarse fallback (every test project in
  full) meanwhile (`TestPruneState.FailedExtensions`). It used to be logged and treated
  as having no edges.

- TestPrune schema 14 → 15: an existing `test-impact.db` is recreated on first open.

## 0.13.0-alpha.46 - 2026-09-25

- **BREAKING:** `create`'s `beforeRun` hook receives a `HookStep.Tracker` after the run
  id (`Guid -> HookStep.Tracker -> unit`). A hook hands each step it runs to the tracker
  once the step's child has started and disposes the handle when it exits; the plugin
  holds the step as a subtask of the run, on the event-driven and the command-driven
  path alike, so a wait or wedge inside the setup names the step. A hook that runs no
  steps of its own ignores it (`fun runId _ -> …`).

- fix: a red run names its failing tests when the runner coloured its console. MTP
  prints `ESC[31mfailed ESC[m <name> ESC[90m(10s 112ms)ESC[m` on a terminal-aware host;
  `parseFailedTests` and the daemon-log failure report matched the bytes, saw no
  `failed ` and reported a completed run with one assertion failure as "no per-test
  'failed' line was parsed", quoting the daemon banner as if the run had been killed.
  Both now read the line with its colour removed (`ConsoleText.stripAnsi`), so the
  coloured, `(canceled)` and multi-unit-duration shapes all name the test. A
  `failed (canceled) <name>` red was also filed under the class `(canceled) <Class>`,
  which no passing row could ever retire; it is now filed under the class.
- fix: when the console names no failing test, `failuresOf` names them from the CTRF
  report the run wrote beside its output log (`failedRowsOfReport`), so `reddenedBy`
  carries the test, not the project. The "run's output begins…" head is quoted only
  for a run that never printed its summary — killed, wedged or refused; a run that
  completed quotes the runner's summary instead. The daemon-log report's summary lines
  are matched by their leading word, so a log line that merely contains `failed:` no
  longer joins them.
- build(deps): bump TestPrune.Core from 11.0.0 to 12.0.0

## 0.13.0-alpha.45 - 2026-09-24

- feat: `ImpactDbPool` clears the pooled SQLite connections of one test-impact
  database, keyed exactly as TestPrune.Core opens it, and of no other.

## 0.13.0-alpha.44 - 2026-09-23

- fix!: `confirm` runs TestPrune in pass-through mode, and a cold `confirm` runs the suite
  once. `set-scope full` now sets `TestPruneState.Mode = PassThrough` (replacing the
  `FullSuiteRequested` bool; `ScopeRequested` carries a `TestMode`). Every launch already
  ran every project in full, so the flush no longer selects or classifies, the launch
  asks no covering query, and no run queues another: debt that arrives while the full
  run is in flight attaches to it (`DebtDuringFullRun`, was `BootScanDebtDuringFullRun`).
  A green full run over the input tree it launched against discharges that debt; a tree
  that moved under it leaves the debt owed and the verdict unearned, with no second run.
  Before, a cold `confirm` ran the suite three times: cohorts sealing mid-run queued
  impact re-runs behind it. The mode is branched on only in `TestMode.fs`; the work it
  removes is the typed set `PassThroughSkip`, and everything else runs in both modes.
- fix: full-suite scope lasts for the confirm's run. The run launched under
  pass-through ends it when it folds (or fails to launch), and `set-scope impact` ends it
  too, so a later `check` in the same daemon is back under impact selection and runs
  nothing when nothing is owed. Before, `set-scope full` held for the daemon session and
  every later build re-ran the whole suite. A full-suite request never replays a cached
  `BuildCompleted`: its evidence comes from a real run.
- fix: under `check`, a BootScan cohort that seals while a full-suite run is in flight
  (a cold `check` earning its baseline) attaches to that run instead of queueing another.
  The plugin now records what a claimed launch will execute (`InFlight`). An
  in-session cohort still queues its own run.
- A completion that ran every configured project in full over its launch tree, and passed
  all of them, discharges its debt without asking which projects cover each symbol,
  unless the index names a test project that is neither configured nor declared
  excluded. `ImpactQueries.IndexedTestProjects` is that one scan. Such a run also clears
  the files and runtime-coverage obligations that attached to it, which the next flush
  used to turn back into obligations and a run.

- fix: classifying verification debt costs one grouped query per pass, not one graph walk
  per queued symbol. The impact-selection flush, the test launch and the run's completion
  each ask which test projects cover every symbol they handle; each asked
  `QueryAffectedTests` once per symbol, so a queue of thousands of symbols held the plugin
  in one flush for minutes, finishing no event, with a finished run's result waiting
  behind it. They now ask TestPrune.Core 11's `QueryCoveringProjectsBySeed` once per pass,
  which answers every symbol with one walk. The answers are unchanged.

- Adopts TestPrune.Core 10.0.0 (`SchemaVersion` 14). A signature-file (`.fsi`)
  declaration is now an occurrence of the symbol its implementation defines, so editing
  only a signature selects the tests that use that symbol. The first open of an older
  index recreates it and clears the FCS check cache, as for every schema bump.
- Fixed: analysis results are flushed to the index one per file, not merged per project.
  TestPrune.Core credits each edge, test method and attribute to the file whose result
  carried it. A merged result that held a signature and its implementation credited the
  signature's facts to the implementation, and a later flush of the implementation alone
  deleted them.
- Fixed for TestPrune.Core 10: the per-project coverage ratchet anchors covered lines to
  a symbol's occurrence in the covered file (`symbol_occurrences`), not to the `symbols`
  row. `symbols` no longer carries a file or line, so the old queries failed with
  "no such column".

- fix: a forced `run-tests` that is cancelled — its daemon shutting down, or every
  client that asked for it gone — now closes the run it opened. Its `finally` emits
  the `Aborted` `TestRunCompleted` for the `TestRunStarted` it emitted. Before, the
  RunId stayed in Build's live-run set forever and every later build was deferred.
  `Aborted` with no results is evidence of nothing: Coverage skips it, a FileCommand
  `afterTests` trigger matches no results, and TestPrune folds nothing from it.
- feat: the forced `run-tests` run is declared `PluginWork.cooperativeSafe`, so when
  every client that asked for it has gone the framework cancels it and reaps its test
  hosts instead of running the suite to completion for nobody. A cancelled run earns
  no evidence and removes none: whatever an earlier completed run earned stands.

- Fixed: a source file created while the daemon was warm could run zero tests. Its first
  check has no freshness record and no index rows, the pair `trustStoredRows` answered
  with "contribute no changed symbols" on the premise that only a cold scan produces it
  and the cold-scan full suite covers it. With a valid full-suite watermark and a
  session baseline no such run is owed, so the new file's tests took the zero-affected
  skip — logged as "the cold-scan full-suite run covers it" while nothing did. That pair
  now widens (every symbol in the file reads as new), and the narrow `NoDiff` /
  `NothingHidden` answers are gone.
- Fixed: a test host that could not start refused every later launch on an unchanged
  tree. A refused launch releases the shared build-artifact lease and the next claimant
  is handed whatever the last release left; a host start failure released `Invalid`,
  exactly as an unusable-artifacts refusal does. One transient host fault therefore
  stayed red — reported as "the preceding build left invalid artifacts", naming the
  wrong culprit — until a build actually ran and released the lease as valid again. A
  host that would not start now releases the lease unchanged. A launch that really did
  find the artifacts unusable still carries that invalidity forward.
- build(deps): bump TestPrune.Core from 9.0.0 to 11.0.0

## 0.13.0-alpha.43 - 2026-09-22

- Let a plugin fold declare one long bounded unit of work

## 0.13.0-alpha.42 - 2026-09-20

- Drop private-tracker references from comments and docs

## 0.13.0-alpha.41 - 2026-09-18

- Fixed: a receipt refused a green over a COLD tree its run had actually covered. The
  obligations a cold scan queues while the full suite is already executing are absent from
  the launch snapshot, so they survived the launch-scoped retirement and were counted as
  pending at minting time — `3 verification obligation(s) remain pending` beside a run in
  which every project passed. A run that executed every runnable project in full, over the
  input tree it launched against, and passed, now discharges them. A run that did not (a
  covering project that never ran, one that failed, or a filtered run) refuses exactly as
  before, and unanalysable files, outstanding reds and an outstanding recovery refuse
  regardless of what the run covered.

- (breaking) A completion mints evidence instead of only reporting a status.
  `TestPruneState` gains `Earned` (the run's evidence for the current model, carrying its
  refusals), `AnalysisFiles` and `AnalysisReceipt` (what an analysis-only daemon earned at a
  cohort seal). A completion selected under a replaced model earns nothing; one that selected
  nothing because everything was already verified retains the evidence that verified it.
  Remaining obligations — queued symbols, runtime coverage, unanalysable files, outstanding
  reds, unknown debt — are refusals the evidence carries.

- (breaking) Analysis and runs are bound to the project model. A `FileChecked` or
  `BatchChecked` is ignored unless it is stamped with the host's current available model;
  a host that publishes no model gets no analysis. Pending analysis accepted under
  a replaced model is retired before any flush (`TestPruneState.AnalysisModelGeneration`),
  and every configured project is forced to run. `TestRunLaunch.ModelGeneration` records
  the model a run was launched under. A completion observed under another model
  discharges no debt, recovers nothing, earns no baseline and revokes its receipt.
  Fixed: recovering unknown debt no longer drops runtime coverage obligations raised
  during the recovering run.

- (breaking) Decisions read committed owner state. `TestPruneState` gains `Debt`
  (`VerificationDebt`: pending queue, symbol revisions, unknown-debt recovery, baseline,
  runtime obligations), `FullSuiteRequested`, `CompletedRuns`, `CheckReach` and `Replies`,
  and loses `PendingRerun` and `QueuedCommandRuns`. `CacheKey`, `test-scope` and
  `check-reach` read only the state they are given. Durable debt is written by
  `PrepareCommit` behind a publication marker; a restart that finds the marker runs the
  full suite once. `TestRunLaunch` gains `SymbolRevisions` and `ChangedFiles`: a completion
  retires only symbols still at their launched revision and clears only the files it
  launched against. Owed runs and `run-tests` are intents on the "tests" key
  (`ImpactRunRequested`, coalesced). `set-scope` replies after its `ScopeRequested` fold
  is committed. `run-tests` replies after its `CommandTestsFinished` completion is
  published. `ArtifactsUnavailable` and `TestHostUnavailable` carry the fanout their
  launch consumed, keep it owed, and no longer queue a rerun; a scan's build no longer
  replays a cached green while dependency fanout is owed. `RuntimeCoverageFailed`
  makes debt unknown in state.

## 0.13.0-alpha.40 - 2026-09-17

- Adopts TestPrune.Core 9.0.0. Its only breaking change (`AuditSink.Flush()` now returns a
  `FlushOutcome` instead of waiting forever) touches no API this plugin calls.

## 0.13.0-alpha.39 - 2026-09-17

- `run-tests --only-failed` resolves which projects failed inside the plugin, against the
  state it folds the request into, rather than from state the IPC command read before
  posting. Commands migrate to `PluginCommand.Observe` / `PluginCommand.Request`, and the
  cache key takes the committed state.

- (breaking) A project's verdict is decided only by a coherent report
  (`Ctrf.tryVerdictReport`). `ReportEvidence.ReportRequested` now carries
  `Result<Ctrf.VerdictReport, string>`. When a report was requested from the runner and
  none is usable (absent, unreadable, or incoherent), the project is `TestsErrored` on any
  exit; a clean exit used to make it `TestsPassed`. A coherent report counting zero tests
  after a clean exit is also `TestsErrored`; after a non-zero exit it stays `TestsFailed`.
  The per-project counts `run-tests` replies with come from the same strict reader.
  `Flakiness.TestReport`, `Flakiness.TestReport.allClear` and `Flakiness.tryParseReport`,
  the former verdict reader, are removed.

- A symbol whose covering tests live in a project this daemon does not run now stays in
  the verification queue, and the terminal status names that project. Previously such a
  symbol was dropped. New `createWithScope` takes a resolver of declared exclusions
  (indexed project name -> reason); only an unconfigured project declared with a non-blank
  reason stops holding debt. `create` declares none. Symbols dropped under a declaration
  are still reported as `changes-uncovered`.
- The per-project ratchet looks up symbol ids and writes their coverage in one IMMEDIATE
  transaction, so a concurrent graph rebuild can no longer fail the write with SQLite
  error 19.
- A BootScan cohort attached to an in-flight full run retires a symbol only while the
  symbol is at the revision captured at the seal and the run's launch and completion input
  trees match. `TestPruneState.BootScanDebtDuringFullRun` is now `Map<string, int64>`.

## 0.13.0-alpha.38 - 2026-09-16

- a file that no longer exists is GONE, not a file that failed
  analysis. `FileFreshness.EntryPresence` (`Present | Gone`, via `resolvePresence`) is
  resolved wherever the plugin reads or writes a per-file record: `FileFreshness.load`
  drops an entry whose file is not on disk (silently — there is nothing to fix), the new
  `FileFreshness.stamp` FORGETS a `Gone` file instead of re-stamping it (which is how a
  hand-deleted `file-freshness.json` key for a merge-deleted file came straight back),
  and an analysis failure for a `Gone` file no longer raises the
  "symbol analysis failed" warning or enters the full-suite fallback set — it is dropped
  from both. A file that exists and genuinely fails analysis still warns, unchanged.

## 0.13.0-alpha.37 - 2026-09-16

- the impact filter `fshw check` builds now quotes each affected class
  name before substituting it into `filterTemplate`, so a class whose name contains
  spaces (a backticked sentence-style test module, e.g.
  `…JobIdempotenceAuditTests+Every background job declares its idempotence`) reaches
  the runner as ONE `--filter-class` argument instead of word-splitting into several
  that match nothing — the gate then reported "Zero tests ran" for a change whose only
  impacted class had such a name. Quoting lives in one place, `ProcessHelper.quoteArg`
  (the `ProcessStartInfo.Arguments` rule the spawn word-splits with), shared with the
  CLI's `test-rerun --filter-class` so both paths emit the same token; the plugin's
  quote-aware `--project` discovery now reads the arg string through the matching
  `ProcessHelper.splitArgs`. An unspaced class name is unchanged byte-for-byte.

- a test run that fails without a parseable per-test `failed` line now
  puts the cause the tool already knows INTO its ledger entry — and so into the verdict's
  `reddenedBy` — instead of pointing at a log. The entry's message carries the HEAD of the
  run's captured output (the first 20 non-blank lines, bounded to 4 KB) followed by the
  path of the full `.output.log`: content first, pointer second. The head, because that is
  where a killed, wedged or refused run (the shard-pool guard's "already in use by PID …")
  states its cause; before, the message was the fixed "Tests failed in X" with the output
  in a `Detail` no surface records, and a reader concluded a wedged daemon. The message is
  a `FailureCause` value (private constructor; `ofOutput` / `unknownPointing`), so a run
  with no output yields "no cause captured … see <path>", never an empty message. The
  daemon-log report (`formatFailureReport`) now summarises from both ends — the head it
  had always claimed to be the place to look, then the tail — instead of the tail alone.

## 0.13.0-alpha.36 - 2026-09-16

- a zero-test completion on an unchanged tree no longer replaces an
  earned test-evidence receipt with an unbound one. The `TestsFinished` handler folds a
  typed `ReceiptTransition` (`Earned` / `Noop` / `Revoked`) into the receipt store
  instead of writing a candidate receipt through a guard: only a run that executed a
  project on a bound tree constructs a receipt, an `already-verified` completion on the
  tree the receipt was earned on keeps it (whatever the outstanding-failure ledger
  says — the ledger keeps the plugin red on its own), and an aborted, unbound or
  tree-moved completion revokes it. `test-scope` keeps serving the earned run id and
  scope through such a completion, and reads the zero reason and seeds a quiet
  completion used to carry from the state it wrote (`LastZeroSelection`, `LastSeeds`).

## 0.13.0-alpha.35 - 2026-09-16

- Adopt TestPrune.Core 8.2.0: signature-file declarations are indexed as their
  own occurrences and the in-memory store keeps a real declaration's owner over
  a reference placeholder.

## 0.13.0-alpha.34 - 2026-09-15

- retain an executed filtered receipt across a same-input
  `already-verified` drain. Receipt reuse requires readable, matching input bytes
  at launch, completion, and scope read; changed inputs and aborted runs cannot
  borrow earlier passing evidence. Current test failures remain authoritative.

## 0.13.0-alpha.33 - 2026-09-07

- the zero-project and host-aborted terminals report
  `RunVerdict.verifiedNothing` (via `PluginStatus.verifiedNothingNow`) instead of a
  marked summary string, so the run record carries `RunOutcome.VerifiedNothing`. Status
  and exit codes unchanged: `Completed`, exit 3 for a run that executed nothing.

## 0.13.0-alpha.32 - 2026-09-06
- prior reds are DURABLE — `.fshw/test-prune/outstanding-failures.json`,
  loaded at construction and quarantined into the first run of a session as in-session
  reds are (an unreadable file takes the unreadable-ledger road: widen to the full suite).
  The session-scoped design was unsound whenever the durable queue was non-empty at
  restart, which made the restarted daemon's first run impact-filtered and dropped every
  red the filter did not reach — the never-selected-red shape (17 tests red on `main` for
  weeks), reproduced by a restart.
- a FULL-SUITE BASELINE (`.fshw/test-prune/full-suite-baseline.json`) —
  the last run that executed every configured project and left each one accounted for
  (passed, or red and recorded). `nothingOwed` now includes its validity: with none, or
  with a project configured since it was earned, every run is widened to the full suite
  (the same shape as an unreadable ledger) until one re-earns it, and the zero-affected
  skip is refused with a named `NoFullSuiteBaseline` cause. `test-scope` reports
  `baseline` (`runId`, `earnedAt`, `projects`) on every branch, or `baselineAbsent` with
  the reason. The cache key is salted by the widening, so a filtered run's cached verdict
  cannot replay for a run that would be widened.
- `flushAndQueryAffected` tells "no covering test" apart from "covered
  only by a project `tests.projects` does not list". The second is still dropped from the
  queue, but is WARNED with the project names and carried on
  `UncoveredChanges` / `ZeroSelection` to the `test-scope` reply as
  `unrunnableSymbolCount` / `unrunnableProjects`.

## 0.13.0-alpha.31 - 2026-09-06

- fix: a file whose last FCS check reported errors is stamped
  `fcsClean = false`, and on the pass that RECOVERED — FCS clean again, extraction
  complete — `FileFreshness.trustStoredRows` answered `NoDiff`, so the file
  contributed no changed symbols and none of its tests were selected. Silently, and
  under a green check: a four-test guard was invisible to three consecutive
  impact-filtered runs. The `Dirty` stamp describes the stored ROWS, which may be
  partial and so are never a diff baseline; it says nothing about the file. The answer
  is now the one a `Clean` stamp over an empty index already gives — there is no usable
  before, so every symbol currently in the file is new. The widening is per FILE, not
  per project, and is bounded to one pass per recovery.
  - `NoDiff` is now reachable from exactly one pair, `Unknown, NoRows` — the ordinary
    cold scan, whose full-suite baseline runs anyway. A test enumerates the whole 3×3
    decision table and fails if any other pair drifts into it.
  - The call site diffed against the stored rows for BOTH diffable arms, which made
    `EverySymbolIsNew` behave exactly like `DiffAgainstStored`: the
    widening existed in the type and its unit tests but never in the running daemon,
    and whenever the rows were the ones that run had just written it was the
    self-comparison the widening was introduced to replace. `FileFreshness.planLook`
    now carries the baseline (`AgainstStoredRows` / `AgainstNothing`) and
    `FileFreshness.baselineRows` applies it.
  - The two ways of contributing nothing are named separately — `NothingHidden` (the
    cold scan; nothing is being declined) and `FileUnverified` (the file's changes were
    DROPPED). The latter logs at warn and states the consequence; the call site
    previously computed a `bool` for this and then `ignore`d it, so both went out at
    info and looked identical.

- `test-scope` declares `runIds` — every run this daemon session has
  completed, newest first (bounded at 64) — beside the unchanged `runId`, which still
  names the run the evidence receipt points at. One check provokes several runs, and
  the CLI cannot enumerate them without inferring membership from mtimes; now it does
  not have to. The ledger is written at the top of the completion handler, before the
  branches it returns through, so no drain path can drop a batch. See
  [ADR-018](../../docs/adr-018-a-checks-evidence-is-every-run-it-produced.md).

- fix: a changed file that obligates no project no longer enters the
  runtime-coverage obligation ledger. An entry naming no project made `nothingOwed`
  report outstanding debt for the rest of the session while selecting nothing, so every
  cycle with zero affected classes ran every configured project in full.
- fix: a run that widens past the zero-affected skip names every debt
  that refused it (no session baseline, queued symbols, runtime-coverage debt, an
  unreadable ledger, outstanding failures) and says whether it is running the whole
  suite or a few force-run projects. Zero affected classes with nothing owed is now a
  warning naming the cost, not a silent full suite.

- `failuresOf` no longer attaches the whole captured project output to
  every parsed per-test failure — it was one string repeated per test, so a project with
  753 failures and a 48 MB capture contributed 36 GB to any mirror of the ledger. Each
  per-test entry carries its failing line; the untruncated output remains on disk at
  `.fshw/test-runs/<runId>/<project>.output.log`. The project-level entry for a run
  where NO test could be named still carries it — there, it is the entry's own subject.

## 0.13.0-alpha.30 - 2026-09-03

- every executed `tests.beforeRun` step is timed and filed under
  its test run (`.fshw/test-runs/<runId>/hook-timings.json`), including the
  failing step of a fail-fast chain, so the CLI carries it into
  `.fshw/verdict.json` as separately attributed hook work.
  - **BREAKING:** `TestPrunePlugin.create`'s `beforeRun` hook receives the run id
    (`Guid -> unit`, was `unit -> unit`).

## 0.13.0-alpha.29 - 2026-09-01

- fix: derive the selection alarm and recall metric from the
  same typed run receipt. Non-executing outcomes, missing/unreadable/incomplete
  CTRF, and any failed row whose structured trace/stack/exception field carries
  a fully qualified Npgsql or socket exception now make the whole comparison
  unmeasurable. Those fields may use string, object, or array shapes; test names
  and assertion messages are not inspected. Complete assertion-only receipts
  still report genuine mass misses.
- fix: resolve the installed xUnit runner major from
  `obj/project.assets.json` before requesting CTRF. xUnit 3 keeps its
  `--report-ctrf*` switches; xUnit 4 receives the renamed
  `--report-xunit-ctrf*` switches. Auto-detection declines unknown or unreadable
  runner versions instead of guessing a fatal command line.

## 0.13.0-alpha.28 - 2026-09-01

- fix: keep one atomic run receipt for scope, run ID, seeds,
  and zero-selection evidence. Queued convergence runs can no longer replace a
  completed full-suite receipt with narrower evidence from the same check.
- Fix: capture the test-child launch deadline when a TestPrune handler is created
  and expose a handler-scoped test seam. A short deadline used by one regression can
  no longer leak through process-global environment state and kill unrelated silent
  test children running concurrently in CI.

## 0.13.0-alpha.27 - 2026-08-31

- stale dependency-copy refusals now identify the usual producer—a
  build that rebuilt an origin without its consumer—and recommend a plain consumer
  build first. `--no-incremental` or deleting the copy is retained only as the
  second-stage remedy when a successful consumer build still leaves different bytes;
  no timestamp cause is invented from a verdict that carries no timestamps.

## 0.13.0-alpha.26 - 2026-08-31

- fix: only a green run whose terminal receipt establishes the
  full configured suite may populate the whole-tree outcome cache. Project- and
  impact-scoped runs remain valid evidence for their own scope but can no longer
  be replayed as proof that an ordinary whole-tree check ran.

## 0.13.0-alpha.25 - 2026-08-30

- feat: preserve the producing test project and consumer-ratchet
  intent on raw coverage inputs. Coverage configuration can now collect for
  TestPrune impact analysis without opting a project into the consumer ratchet
  via `{ "enabled": false, "collectForImpact": true }`. Until TestPrune.Core
  exposes project-filtered coverage points, only ratchet-eligible raw reports
  enter the legacy consumer snapshot while every report retains project identity
  in the runtime impact map. A missing or older-than-seven-days complete baseline
  widens to every test in that configured project and logs a typed reason; partial
  runs may add positive evidence but never erase the last complete baseline.

## 0.13.0-alpha.24 - 2026-08-29

- Fix: satisfy analyzer in quarantine regression
- Finish: preserve literal selections and quarantine prior reds

## 0.13.0-alpha.23 - 2026-08-29

- fix: consume the existing parse and full-check results carried by each
  `FileChecked` event through TestPrune.Core 8.1.5 instead of re-entering FCS for
  a duplicate check. Parse-only events now fail closed as explicitly
  unanalysable, preserving the full-suite fallback. One shared per-file
  traversal budget bounds all live FCS symbol walks; typed-AST literal
  extraction avoids reflection-driven allocation, and cyclic, pathologically
  deep, or high-fanout graphs fail closed.

- `check-reach` now reports an exact `conditionalFailureRecall` numerator and denominator
  for failures observed by the full `confirm` run and reached by the retained selection
  that `check` would have used. The correctness threshold is 100%: one observed failure
  outside the selection is a stale-green route. A green full run has a zero denominator
  and is explicitly `measured: false`, never reported as 100%; undecidable failures and
  runs without retained selection are likewise not measurements. This is conditional
  failure recall, not a claim about behaviorally relevant passing tests.
  The denominator comes from current-run CTRF failed rows only when they reconcile
  exactly to each report summary's failed count; incomplete console/report evidence is
  `measured: false`. Both projected and escalated-confirm comparisons persist it.

- prior red tests are quarantined into the next ordinary impact run;
  class-scoped reds are added to the generated filter and unknown-scope reds promote
  their project to a full run. Retiring a filtered red now requires the exact failing
  method to appear as passed in that run's complete CTRF receipt. Fully qualified class
  identity is preserved across failure output, launch selection, and CTRF evidence — the
  previous last-two-segments parser made d223 run the contradicting tests successfully
  while retaining their reds as "not covered".

- decoded-literal selection seeds captured before TestPrune's destructive
  graph rebuild are carried through the durable pending-verification lifecycle, so a
  changed production message reselects an unchanged test that asserts the old prose.

## 0.13.0-alpha.22 - 2026-08-26

- `ArtifactFreshness`'s copy rule now goes through core's
  `OutputCopyFreshness.verdict` instead of restating it. Behaviour is unchanged — the same
  content comparison, the same fail-closed arms for an unreadable copy or origin — but
  there is now ONE implementation, and `FsHotWatch.Build` can ask the same question without
  depending on this assembly. `consumerTfmFirst` and `claimantsOf` hand back the primary
  candidate separately from the rest, so the non-emptiness their callers had already
  established survives into the rule rather than becoming an unreachable arm inside it.

## 0.13.0-alpha.21 - 2026-08-24

- **The impact selection `confirm` widens past is retained, and a new `check-reach`
  command reports whether it would have reached a failure.** The
  selection was computed at the launch chokepoint and discarded in the same breath, so
  the one reading fshw could not get any other way — what `check` would have run over
  the same tree, same daemon, same instant — existed only in a log line. It is now
  recorded on the run's launch (`TestRunLaunch.WouldHaveRun`) with every widening except
  `set-scope full` intact, and classified against the run's own failures.

  `check-reach` answers `reached-a-failure` / `reached-no-failure` /
  `no-failures-to-reach` / `unknown`, with the run id it belongs to. A project-level red
  (a timeout, an errored host, unparseable output) under a class-filtered selection is
  `unknown`, never a guess: guessing "not reached" invents a missed failure and guessing
  "reached" invents an agreement.

## 0.13.0-alpha.20 - 2026-08-23

- **A test host that was KILLED is now reported as an ABORT, not as N failed tests**.
  Under CPU load the gate returned large numbers of 0ms "failures" —
  a 0ms failure is a test that never ran, written out in the same shape as one that ran
  and failed. Three changes make that non-result stop reading as a definite negative:
  - `classifyTestOutcome` gains a precedence-0 arm: a host terminated by a signal is
    `TestsErrored`, **regardless of any CTRF report it flushed on the way down**. A
    partial report's rows for tests the host never reached were what minted the phantom
    mass regression. A runner that reached its own exit is unaffected — a genuine red
    still exits with a code the runner chose (MTP's are single digits) and stays
    `TestsFailed`.
  - The abort gets its own console report (`formatAbortReport`). The failure report
    counts the runner's `failed ...` lines and heads them "N test(s) failed", which is
    true of a run that finished and expensively false of one killed mid-suite. The
    transcript is still printed — it is the only evidence of how far the run got — but
    it is never counted and never called failures.
  - The run-level status counts aborts OUT of `failed`. A killed host now completes with
    a `NOTHING VERIFIED: N test host(s) ABORTED …` summary instead of `N failed: X`, and
    its ledger entry is `HostAborted` severity, which routes the verdict to exit 2. A
    real failure beside an abort still short-circuits to a red, and names the abort
    separately so a reader cannot add it to the failure count.

## 0.13.0-alpha.19 - 2026-08-21

- fix: an impact retry that passes and clears all pending verification
  debt now remains the gate's final evidence. A redundant rerun queued while that test
  was still active no longer replaces its passing project result with
  `NoProjectsSelected`; genuine mid-run changes and dependency fanout still schedule a
  follow-up run.

## 0.13.0-alpha.18 - 2026-08-21

- A cold `confirm` full-suite run now discharges symbols discovered by its own BootScan
  cohort without scheduling the same suite a second time. The debt is
  attached only to that in-flight full run and commits only from genuinely green,
  full-suite evidence; failed runs keep it durable, while real in-session edits still
  queue one follow-up run.

## 0.13.0-alpha.17 - 2026-08-19

- The `--no-build` freshness gate fails CLOSED on a directory it could not read.
  `ArtifactFreshness.Cache.FilesUnder` returns
  `Result<_, string>` and both walks — the project's sources and the test project's
  output dir — map a non-empty `SafeWalk` skip list to `InputsUndeterminable`.
  - Why: an unreadable source directory yielded no sources, so no source was newer than
    the assembly, so the gate said **fresh** about bits it had never looked at. The
    module's `InputsUndeterminable` apparatus covered the fsproj-parse channel and not
    the walk channel.
  - Ignorance also no longer gets the multi-TFM benefit of the doubt: "another TFM is
    fresh, so there is a fresh way to run" is only sound when this one was judged.

## 0.13.0-alpha.16 - 2026-08-19

- fix: rows this run wrote are not a baseline — give the index a clock
- Case 3: instrument CopyDiffersFromOrigin, do not build the capability

## 0.13.0-alpha.15 - 2026-08-18

- refactor: `StaleArtifactPreflight.coverageReport` builds its project list with
  `String.concat`, matching the idiom used everywhere else in the tree (and by its twin in
  the build plugin). Rendered output is unchanged.

## 0.13.0-alpha.14 - 2026-08-18

- fix: **a stale-build-output refusal is now telling the CLI which of the two "waiting
  on build" causes it is** (QA rework). Every refusal the stale-artifact
  preflight raises begins with `stale build output — `, built in one place
  (`StaleArtifactPreflight.Reason`) and recognised by that module's own
  `isStaleOutputDeferral`. It matters because the two causes need opposite remedies: a
  build-ordering defer settles on the next build, and a stale output does not — so the
  advice that fits one wastes a full gate cycle on the other. The per-project DETAIL
  stops asserting "this is a build-ordering issue, not a test failure" over a tree where
  that is false.
- fix: **the preflight reports what it COVERED, so it cannot silently degrade to
  checking nothing**. Each runnable config is resolved to a build-output target and the
  ones that cannot be resolved were dropped in silence — an unexamined project raises no
  refusal, and an outcome with no refusals is the same value as a certified-fresh tree.
  A derivation that regressed would therefore switch the whole gate off while every run
  stayed green. `coverageReport` names the gap ("examined 0 of 6 …"). It reports rather
  than refuses on purpose: a runner command with no `--project` is a legitimate
  configuration, and refusing it would trade one wedge class for another.

- fix: **the project-structure hash sees every MSBuild implicit import, not just
  `Directory.Build.props`** (case 1, follow-up). `Directory.Build.targets`
  and `Directory.Packages.props` are imported on identical terms and can carry the same
  repo-wide `<Compile Include=…>`, so two of the three doors were still open: a tree that
  had just gained a compile item through either computed the key of the tree without it
  and replayed a green that never ran the new tests. The list now comes from
  `FsHotWatch.StructureFiles`, shared with the build plugin, rather than a private copy.

- fix: **a project that matched ZERO tests no longer discharges a symbol's test debt**.
  The per-symbol green-commit folded `TestResult.isPassed` over the
  projects covering a changed symbol, and that predicate was TRUE for a zero-match
  result — so a symbol whose covering project ran under an impact-derived class filter
  matching no test left `pending-verification.json` having been verified by a run that
  executed nothing. The run-level verdict was correctly non-green throughout, which is
  why it went unnoticed: only the queue was wrong. The commit now demands
  `TestResult.verifiedGreen` (`Verified` only).
- change: every fold over `TestResult` in the plugin — the cacheable-green gate, the
  non-green report, the per-symbol commit, the unreadable-ledger discharge — is now
  written out per `ProjectVerdict` case at its call site, with the reason. There is
  deliberately no boolean that spans them.
- feat: the `run-tests` reply carries the active `filter` so the CLI can quote it back
  in a "no tests matched" refusal, and a per-project `counts` object
  (`total`/`succeeded`/`failed`/`skipped`/`other`) read from the CTRF reports THIS RUN
  wrote — located by run id, never by an mtime scan of a shared pile. A project that
  produced no readable report gets `null`, never zeros.

## 0.13.0-alpha.13 - 2026-08-17

- fix!: **stale build output is detected BEFORE any suite runs, and the provable case is
  repaired**. The freshness gate was right — it refuses to run
  `--no-build` against bytes that do not match the sources — but its only call site sat
  inside the per-config body of the PARALLEL run loop, so a project in group A had
  already run its suite and written its report before group B's staleness was even
  looked at. The result was a partial-execution red that reads like progress, surfacing
  roughly three minutes in. Hit three times in one day; the third trigger was a plain
  `jj` merge into a workspace — no edit at all, just a working copy rewritten under a
  live daemon.
  - The comparison is pure file I/O and takes milliseconds, so it now runs as a
    **preflight over every configured project before anything launches**. If anything is
    stale, **nothing spawns** and every project comes back deferred. This is the
    behaviour change to know about: a run that previously produced a partial red now
    refuses up front, and names its remedy.
  - Exactly one stale case is REPAIRED: a dependency assembly or fixture in a test
    project's output dir holding bytes no current build output holds (MSBuild's
    incremental copy comparing equal timestamps and skipping the copy). The preflight
    writes the origin's bytes across, re-reads them, and lets the run proceed. A stale
    COMPILE and an unreadable project file are refused instead — there is no file on
    disk holding the bytes they need, and inventing them is how silent degradation
    starts.
  - Every repair is logged by name AND recorded to `.fshw/test-prune/stale-heals.json`,
    which drives a circuit breaker: ten repairs of one file inside two days stop being a
    repair and become a finding, so the run refuses and names the file and the count.
    The breaker gates the REPAIR, not the run, so a tripped breaker on a clean tree
    changes nothing — and its message names its own reset.
  - Refusals state a remedy. Every one names `dotnet build`, and the copy case adds that
    a timestamp-inverted copy needs `dotnet build --no-incremental`. **None of them says
    "stop the daemon"**: the task cache is file-backed and survives a restart, so that
    folk remedy never cleared anything by itself.

- refactor: **the freshness sidecar's verdict over an emptied index is now a decision,
  not a by-product.** `.fshw/test-prune/file-freshness.json` carries no
  schema version and sits beside a `test-impact.db` that deletes and recreates itself on
  a `SchemaVersion` bump — the same shape that let `pending-verification.json` discharge
  real test debt as a zero-test green. Measured against a real recreate
  rather than a simulated one: the sidecar survives saying `Clean` about rows the index
  no longer holds. **No behaviour changed, because that case was already resolving the
  right way** — diffing against an empty row set makes every symbol read as added, which
  widens the run. What was missing was anything saying so: the widening fell out of
  `detectChanges`' handling of an empty list, and a refactor that gated `Clean` on stored
  rows existing (the way `Unknown` already is) would have flipped it to *under*-testing
  with no test failing. The three-way `Freshness` verdict plus one structural fact — does
  the index still hold rows for this file — now resolves through
  `FileFreshness.trustStoredRows` to a named `StoredRowTrust`, and `EverySymbolIsNew` is
  the arm a recreate lands on. Follows the landed shape of the `pending-verification.json`
  fix rather than its first draft: ask the index what it HOLDS, never how it came to be that way.
  `Database.WasRecreated` is deliberately not an input — it is also true for a first-ever
  creation, so it cannot tell a schema bump from a fresh clone, and it says nothing about
  an individual file. A mutation test pins the polarity: flipping the `Clean`-over-nothing
  arm to the narrow answer fails three tests, while the genuinely-current sidecar keeps
  buying the cheap diff.

## 0.13.0-alpha.12 - 2026-08-13

- test-prune report: name the CHANGE that triggered the prior run

## 0.13.0-alpha.11 - 2026-08-13

- fix: unblock the release — coverage floor with real headroom, versions rolled back
- Comment audit: cut AI thinking-out-loud from comments

- Comment audit: cut AI thinking-out-loud from comments

## 0.13.0-alpha.9 - 2026-08-12

- chore(deps): **the `SQLitePCLRaw.lib.e_sqlite3` pin is removed — `TestPrune.Core`
  carries that floor itself now.** The pin existed because `TestPrune.Core`'s
  `SqliteSymbolStore` pulled `lib.e_sqlite3` 2.1.11 transitively, which carries
  GHSA-2m69-gcr7-jv3q (High, `NU1903`). `TestPrune.Core` 6.1.2 declares
  `SQLitePCLRaw.lib.e_sqlite3 3.50.3` as its own dependency, so a forced no-cache
  restore resolves 3.50.3 with the pin gone. Restore-time `NU1903` stays the actual
  guard if a vulnerable version ever resolves again.

## 0.13.0-alpha.8 - 2026-08-11

- fix: **a `ProjectReference` whose `Include` is an MSBuild property no longer defers
  every test run.** The artifact-freshness gate resolved an `Include` by joining it onto
  the project directory with no property expansion, so a computed reference —
  `<ProjectReference Include="$(SomeProject)" />` — became a search for a file literally
  named `$(SomeProject)`. That never exists, so the gate answered "cannot determine what
  this test run's inputs are" and deferred the run as *waiting on build*, permanently, on
  a tree that was perfectly fresh. Found against TestPrune, whose test project computes an
  optional sibling reference exactly this way: `dotnet fshw check` exited **2** with scope
  `none` and no test ever ran.

  The gate now expands properties declared in the project's own `PropertyGroup`s, plus
  `MSBuildThisFileDirectory` and `MSBuildProjectDirectory`. Deliberately *not* an MSBuild
  evaluation — anything it cannot expand stays unexpanded, the path still does not exist,
  and the existing fail-closed arm still refuses. The worst case is exactly the old
  behaviour, never a false "fresh".

  Also: **a reference the project guards with a `Condition` is treated as optional** when
  it resolves to a missing file, rather than as an undeterminable input. That is how an
  optional sibling checkout is expressed, and without it a machine that has not cloned the
  sibling defers every run over a reference the build correctly ignores. The trade, stated
  plainly: a *required* reference wrongly carrying an always-true `Condition` is now
  skipped rather than refused — narrower than it sounds, since the build runs before this
  gate and fails loudly on a genuinely missing reference, which is the deferral this gate
  says it wants. An **unconditional** missing reference is still an error.
- feat!: **the public `ZeroMatchMarker` literal is removed.** It was the magic output
  prefix a zero-match result used to be tagged with, before "the filter matched no test"
  became a `TestResult` case. Nothing constructed a value carrying it any more, and its
  one remaining reader — reconstructing pre-existing cache entries — names
  `TestResult.LegacyZeroMatchMarker` in core instead. Anyone referencing
  `TestPrunePlugin.ZeroMatchMarker` should switch to `TestResult.isNoMatch` to ask the
  question, or to the core literal if they genuinely need the legacy string.
- fix: **the run summary no longer counts a project that ran no tests as one that
  passed.** `passed` was derived by exclusion (`total - failed - deferred`), and
  `TestResult.isPassed` is deliberately true for a zero-match project, so a mixed run
  reported "2 passed, 0 failed in 2 projects" while the CLI — which counts them
  separately — said "2 project(s): 1 passed, 1 matched nothing". Two surfaces describing
  one run differently, and the daemon's was the one claiming a pass nothing earned.
  Zero-match now has its own term in the summary.
- feat: **every test project's output is saved, streamed, for every run**.
  `.fshw/test-runs/<runId>/<Project>.output.log`, written as the
  runner speaks, on success as well as failure and with no project special-cased —
  which suite will need explaining is not knowable in advance, and a passing-but-slow
  one is worth reading too. The failure that most needs it is the suite SIGKILLed at
  its `timeoutSec`: it reaches no end-of-run writer at all, so anything that buffered
  and flushed at the end would leave nothing exactly where everything is wanted.
- fix: **the failure report no longer points at a log nobody wrote.** It said the
  failure was visible "*without the saved log*" — and there was no saved log; the
  plugin's only `File.WriteAllText` emitted Cobertura coverage. It now names the run
  log's real path, or, when the log could not be opened, says so and why. The 40-line
  console tail stays: this ADDS an artifact, it does not remove the summary. It is
  also structurally the wrong end of the output for a killed run — an integration
  suite hit its 900s cap on four consecutive `check`/`confirm` runs and all forty
  lines of tail were the same repeated startup logging from seven app instances,
  while the cause ("test shard pool … is already in use by PID 18024") had been
  printed in the first seconds, at the head. Five wrong hypotheses were chased before
  someone ran the suite by hand.
- fix: **a schema recreate could discharge real test debt as a green that ran nothing.**
  `ChangedSymbolsAllUncovered` buys a "nothing to verify" green that
  executes zero tests, and it was inferred from `QueryAffectedTests` returning empty.
  That result only proves "no test covers this symbol" for a symbol the index KNOWS; for
  a name it has never heard of, the identical empty result means "I cannot answer". A
  `SchemaVersion` bump makes the difference matter: TestPrune deletes and recreates
  `test-impact.db` on schema drift, while the `pending-verification.json` sidecar beside
  it carries no version and **survives**. Every name in the surviving queue then resolved
  to nothing, was dropped as "no runnable covering test", and the cycle completed green
  having run no tests at all — the outstanding debt retired by a schema bump rather than
  by a test. Reproduced end-to-end: a symbol indexed *with* a covering test, queued
  unverified, then orphaned by a recreate, logged
  `Every changed symbol has no covering test — nothing to verify, skipping tests (green, 0 ran)`.
  The shortcut now additionally requires that the index was not rebuilt this session
  (`Database.WasRecreated`, the same signal that already invalidates the FCS check cache);
  the symbols are still dropped from the queue, so a permanently-absent symbol cannot
  wedge it, but the run now actually happens and it is the run that discharges the debt.
  Scoped tightly — on a genuine cold start the queue is empty, so the flag was already
  false and nothing changes.
- feat: **poisoned pending-verification seeds are now named in the log.**
  A symbol leaves the needs-testing queue only when every runnable
  project covering it passes, so a single persistently-red project pins it indefinitely,
  and while pinned it re-seeds its whole selection on every run. Combined with a
  mis-qualified symbol ('s `name`/`kind`, which alone selected ~2,837
  tests) that produced a permanent, invisible, near-full suite in which each individual
  run looked like an ordinary expensive edit — width alone could not distinguish them,
  only width that persists. Any seed queued across three consecutive runs while alone
  accounting for ≥25% of the selection is now reported by name, with its age and share.
  A warning rather than a quarantine on purpose: dropping a queued symbol on a heuristic
  would be under-testing, and the failure was that nobody could see the pattern — not
  that nothing could be done once seen.

  Counted per test RUN, at the point a run is launched against the queue. Counting per
  *flush* — the first shape — ticked 2-3 times per edit-save cycle, because the flush
  runs on `BatchChecked`, again on `BuildSucceeded` and again on the rerun path; editing
  one function twice on a green repo was enough to trip the threshold. A guard designed
  to fire late specifically so it would not cry wolf during an ordinary red-to-green
  cycle would have done exactly that, and paid a graph query per seed for the privilege.
  The per-seed check is also budgeted (`MaxSeedsToAttribute`, the same cap the
  neighbouring attribution breakdown uses) and skipped entirely on an empty selection:
  each check is a recursive reverse-walk, and the aged-seed list grows precisely when the
  queue is wedged — the very state the guard exists to report — so an unbudgeted loop
  would cost most when the daemon could least afford it. As next door, the cap is never
  silent: a skipped check says so, and why.

- fix: **`run-tests` says which project you asked for and which exist when nothing
  matches.** The reply was a bare `no matching test projects`, which is
  unactionable for the one case that actually produces it — a mistyped or renamed
  `--project` — while the configured project names were right there to list.
- fix: **a run in which every project matched zero tests is no longer a green.**
  Two aggregators were blind to it in the same way. `recordRunOutcome`
  — the sole producer of this plugin's terminal status — decides on `TestResult.isPassed`
  counts, and `executeTests` records a zero-match project as `TestsPassed` carrying the
  `ZeroMatchMarker` prefix. `isPassed` is therefore true, `failed = 0 && deferred = 0`
  holds, and the green branch fired: the status read **"2 passed, 0 failed in 2 projects"**
  for two projects that executed no test at all. The cache key's `allPassed` fold had the
  identical blind spot with a longer half-life — such a run was **cacheable and replayable
  as a green**, so a later `BuildCompleted` on the same tree could hit a cached pass minted
  by running nothing. Both now check for an all-zero-match run explicitly.
  `isPassed` cannot exclude this the way it excludes `TestsDeferred`/`TestsErrored`,
  because zero-match is not a case — it is a string prefix on a pass — so every fold over
  results has to remember to re-derive it. Two did; these two did not.
  **Per-project semantics are unchanged:** a zero match in ONE project is still a pass for
  that project, because an impact selection naming no class in some project must not fail
  it. Only the run-level verdict changes, and only when nothing matched anywhere — a
  mis-aimed filter or operator error, never a verified pass. A run with an empty result set
  (the deliberate "nothing to verify" skip) keeps its existing path in both places.

- feat: **a run states what it VERIFIED**, instead of leaving the consumer to infer it.
  `allZeroMatch` returned `false` for an empty result set — defensible in isolation
  ("no project ran" is not the claim "every project matched nothing") and wrong in
  effect: both no-op shapes became indistinguishable from a real run downstream, so a
  run that executed nothing reached the CLI looking like one that had, and was reported
  as `Tests passed`, exit 0. Replaced with `RunVerification` —
  `NoProjectsSelected | AllZeroMatch of projectCount | Ran`. Three cases rather than one
  case with a flag, because they carry different **evidence**: `AllZeroMatch` knows a
  filter ran against discovered tests and can say so, while `NoProjectsSelected` has no
  discovered names at all, so a "did you mean…" there would be guessing dressed as
  diagnosis. The `run-tests` payload keeps `noTestsMatched` for older CLIs and adds
  `coverage` (`"no-projects-selected" | "all-zero-match" | "ran"`) plus
  `verifiedNothing`. A consumer that does not know the new fields falls back to the
  counts — an **absent** field must never be read as `"ran"`.

- fix: **impact-selection breadth is measurable again.** "Affected classes for …",
  "Changed symbols: …" and `QueryAffectedTests(…)` rendered their collections with
  `%A`, which truncates at 100 elements — so a 1,500-class selection was
  indistinguishable from a 101-class one, and "Changed symbols" carried no count at
  all. All three now lead with the exact count via `StringHelpers.describeMany`.
  Empty stays distinguishable (`0 []`), which matters: a project present with no
  affected classes means "run it in full".

- fix: **an unfiltered project no longer logs its class list as `[]`.** A project
  selected with no class filter — one that is about to run its tests **in full** —
  rendered as `[]`, which reads as the exact opposite of what it means ("nothing was
  selected"). It now says `ALL (unfiltered — force-run)`.

- feat: **the impact query explains its own breadth.** `QueryAffectedTests` now logs
  the seed count and the **full, sorted seed list** — never sampled, because when a
  handful of junk seeds drags in thousands of tests the offending seed *is* the
  diagnosis and a sample that happens to omit it is worse than useless. When a
  selection exceeds 500 tests it adds a **per-seed breakdown** naming how many tests
  each seed pulls in on its own. Attribution re-queries each seed alone, so past a
  200-seed budget the breakdown is skipped — and **says** it was skipped, so its
  absence is never misread as "no single seed dominated".

- feat: **dependency fanout says why it did nothing.** A run with no fanout now
  reports fingerprints computed, projects in the graph, and priors available to
  compare against. Zero fingerprints or zero graph projects means the fanout is
  *inert*; previously that was indistinguishable from a healthy run where nothing had
  genuinely changed — an under-selection risk that looked exactly like a clean one.

- feat: **a run-level selectivity summary** is logged in one line before tests
  execute, answering "did impact analysis actually narrow anything this run?" without
  reassembling the per-project lines above it — which can be scrolled past,
  interleaved, or truncated by whatever is reading the log. It separates the two ways
  a run can be wide: many classes named, versus projects running unfiltered.

## 0.13.0-alpha.7 - 2026-08-05

- fix!: **a filtered re-run that PASSES retires the red it re-ran**.
  `test-rerun --filter-class X` re-ran X, X passed, and X's red survived — forever,
  because the run's launch selection records every project as `ProjectInFull` and an
  opaque filter string's reach cannot be read out of it. Coverage for such a run is now
  derived from the run's **own CTRF report** — the classes it shows ran and PASSED —
  rather than from the launch request.

  **BREAKING**: `RunCoverage.ofRun` takes a third argument, the per-project passed-class
  evidence (`Map<string, Set<string>>`). Pass `Map.empty` for the previous behaviour;
  `passedClassesOfRun repoRoot runId` reads it from the run's report directory.

  Fails closed everywhere: only classes with a pass and no failure are claimed; a
  project absent from the selection is claimed by nothing; project-level reds still need
  a full-project run; and a report that is missing, unparseable or shorter than its own
  summary total (raw-throw tests are omitted from the per-test array) claims nothing.

## 0.13.0-alpha.6 - 2026-08-03

- chore(deps): update dev-tools + external dependencies
- chore: trim stale/historical comments to minimal current-state context

## 0.13.0-alpha.5 - 2026-07-20

- chore(deps): TestPrune.Core 6.1.1 — bounded post-exit output drain in
  `runProcessWith` (grandchild-held pipe can't wedge the drain).

## 0.13.0-alpha.4 - 2026-07-18

- chore(deps): TestPrune.Core 6.1.0 — bounded test-run wait (`WaitForExit` with a
  30-minute default hang detector, `TESTPRUNE_TEST_RUN_TIMEOUT_MS` override, exit
  124 + process-tree kill on expiry).

## 0.13.0-alpha.3 - 2026-07-15

- fix!: **a copy and its origin are compared by CONTENT, so a target-framework mismatch
  cannot be expressed.** The freshness gate's copy check asked
  `copyMtime < originMtime` — and **resolved the origin to the wrong target framework**.
  A multi-targeted dependency (`netstandard2.0; net8.0; net9.0; net10.0` — a vendored
  SqlHydra fork) consumed by a test project on **net10.0**: MSBuild copies the net10.0
  output, but the gate resolved the origin to whichever per-TFM output was **newest**,
  which was **net8.0**, built nine minutes later. So it compared a net10.0 copy against a
  net8.0 origin and condemned a **byte-perfect copy**. The message indicted itself — the
  origin it printed ended `/net8.0/`, the destination `/net10.0/`. **4 of 6 test projects
  refused to run**; verdict red.
  - **No `dotnet build` could answer it.** A correct rebuild re-copies net10.0, so the copy
    keeps the net10.0 stamp and the gate compares it against net8.0 again. That is the
    unanswerable accusation the closure-scoped freshness gate was written to kill, back
    through a different door: not the wrong project — the wrong **framework**.
  - Different TFMs of one project **build at different times**, so an mtime comparison
    *across* TFMs is not a bad heuristic, it is a **category error**. Correcting the
    resolution would leave the error expressible, so the mtimes are **gone from the copy
    verdict entirely**: `CopyOlderThanOrigin(origin, copy, originMtime, copyMtime)` is now
    **`CopyDiffersFromOrigin(origin, copy)`**. A verdict that holds no mtimes cannot compare
    two of them across a TFM boundary.
  - The rule is now one rule with two applications: **a copy is current iff its bytes are
    the bytes of one of the outputs the build could have copied it from** — for a content
    item, the file at that relative path; for a dependency assembly, any of that project's
    per-TFM outputs. The question never mentions a target framework, so it cannot get one
    wrong — and the gate never has to guess which TFM MSBuild picked (a question needing
    nearest-compatible-framework rules that a graph-free on-disk parse cannot answer).
  - **Strictly stronger, not weaker.** Content also catches what mtimes never could: a stale
    copy whose mtime *equals* its origin's — a `jj`/`git` working-copy restamp, a coarse
    filesystem timestamp, a rebuild inside one timestamp tick. Verified against the real
    consumer: the original fake green (a changed fixture the build did not re-copy) is
    still caught **even with the mtime left untouched**, which the old rule called *fresh*.
  - Uses core's one hasher, `ContentHash`, and inherits its fail-closed sentinel: a file the
    gate **cannot read** is `InputsUndeterminable`, never "fresh" — in BOTH directions, an
    unreadable copy and an unreadable origin. `AssemblyOlderThanSource` (a `.fs` source vs
    the `.dll` compiled from it) **keeps its mtime** — those two share no bytes, so the clock
    is the only signal there, and that half of the module was right.
  - **Shadowing, closed in the same change.** A relative path can be claimed by several
    projects in one closure (`xunit.runner.json` sits in five of them in that consumer);
    MSBuild copies them all to one destination and the last writer wins. Comparing the
    survivor against a single claimant condemns the SHADOWED project for a build doing
    exactly what it means to do — and under a content rule that misfire would have been
    **permanent**, where the old mtime rule only tripped when the shadowed file happened to
    be newer. So a copy is now checked against **every claimant in the closure** and is
    current if it matches any. Fixing the TFM bug without this would have opened a new door
    for the same wolf.
  - This settles the standing disagreement between two sibling modules: `TreeHash` already
    held that *"the hash is over CONTENT, never mtimes"* — mtime is precisely what MSBuild's
    up-to-date check trusts. `ArtifactFreshness` now agrees.

- fix!: **a PROCESS may not assert a test result it has no record of running.**
  On a warm task cache the first `BuildCompleted` of a new process was a
  cache **hit**, which skips the handler — so no test run happened, no `TestsFinished`
  landed, and `LastCoverage` stayed empty. The plugin then told everyone who reads its
  *state* (`test-scope`, and through it `.fshw/verdict.json`) that **NO TESTS RAN**, while
  its *status line* simultaneously reported *"1 passed (cached)"*. One tree, two surfaces,
  opposite answers — and **both `fshw check` and `fshw confirm` exited 3 on a green tree,
  on the second run, every time**.
  - The key cannot rescue this, because **the key does not pin the tree**. On a cold scan
    `BuildCompleted` is dispatched *before* the FCS pass, so `changed-symbols` is empty
    whatever the tree contains; two different trees that both build clean with an empty
    queue compute the *same* key. What makes a replay sound in a warm daemon is not the key
    but the symbol-diff pipeline that runs *after* it — and a new process has no such run
    to supersede the replay with.
  - So test-prune no longer participates in the task cache on `BuildCompleted` (no replay,
    **and** no write) until a run in *this* process has covered something — the same
    fail-closed shape as the existing pending-queue and outstanding-failure guards. This
    also **restores `hasCachedResults`** ("a cold start with no session baseline must run
    the full suite to establish one"), an invariant the cache was quietly defeating by
    skipping the handler it lives in.
  - **Analysis-only mode is exempt** (no runnable test projects ⇒ no test claim ⇒ nothing
    to fail closed about), and the **warm in-session inner loop is untouched**: once this
    session's first run lands, every later `BuildCompleted` replays as before.
  - Deliberately **not** done: minting a CTRF receipt for the replayed run id. That would
    manufacture merge-grade evidence from a key that cannot see the tree — the vacuous
    green, rebuilt inside the fix for it. The fast path a repeat `confirm` wants runs
    through `.fshw/verdict.json`, which *is* content-addressed to the tree.

- fix: **`DependencyFanout` no longer silently DROPS a dependency it cannot resolve.**
  The fingerprint was built with `List.choose graph.GetCanonicalDllPath`, so a
  referenced project whose DLL path would not resolve was dropped. A dropped project
  contributes nothing to the fingerprint, so the fingerprint never moves when that
  project changes — so a dependency bump inside it **never fans out and its tests are
  never selected**. That is under-selection: the exact failure `DependencyFanout` exists
  to prevent, reborn inside it. `ContentHash` names it as unsafe answer #1: *"SKIP the
  file — the hash matches, and the claim silently covers a file nobody looked at."*
  An unresolvable DLL now hashes to `ContentHash.UnhashableContent`, which can never
  collide with a real digest.
- fix: `DependencyFanout` now hashes through the shared `ContentHash` hasher. It had its
  own two sentinels (`"missing"`, `"unreadable"`), which made `DaemonIdentity`'s
  *"one value for I-could-not-read-it, repo-wide"* claim false as written. It also
  base64-encoded each referenced DLL and hashed the resulting TEXT (~3.7× the DLL size
  held transiently, per referenced DLL, on every `BuildCompleted`); `ContentHash.ofFile`
  streams. Note the fingerprint VALUES change, so the first build after upgrading sees
  every test project's fingerprint move and fans out once — over-selection, which is the
  safe direction, and it settles on the next build.

- feat!: **`fshw gate` is now `fshw confirm`.** **Migration: `fshw gate`
  → `fshw confirm`.** The old verb is removed, not aliased. `gate` named what the verb
  *blocks*, so it got built as a bouncer; its real job is to run the FULL suite and
  confirm that `check` told the truth — and any disagreement between the two is a bug in
  one of them (a test `confirm` fails but `check` never selected means the **selector**
  missed it; a test `confirm` passes but `check` calls red means a stale red, a flake, or
  a test that only passes with company).

  Inside this plugin the scope concept is now named for **what it is** rather than for the
  verb that requests it — TestPrune has no business knowing which CLI verb asked:
  `gateScopeHash` → `fullSuiteScopeHash`, and the §2a cache-key entry `gate-scope` →
  `full-suite-scope`.
  - **Cache note:** the renamed key entry changes the §2a cache key for full-suite runs, so
    the first `confirm` after upgrading re-runs instead of replaying a cached entry. A
    one-time miss; impact-filtered (`check`) keys are unchanged.

- fix!: **an unreadable needs-testing ledger is not an empty one.**
  `PendingVerification.load` answered every failure with `with _ -> empty`, so a corrupt,
  truncated or unreadable sidecar silently absorbed the ENTIRE outstanding test debt: the
  value it returned was indistinguishable from the one a genuinely-clean queue returns,
  the drain gate read it as "nothing owed", ZERO tests ran, and the plugin went green. The
  module was breaking the invariant its own header states — *"the queue may only err
  toward OVER-testing, never under-testing"* — since an unreadable ledger causing no tests
  to run is precisely under-testing.

  `load` now returns `LoadedQueue = Loaded of Queue | Unreadable of reason`, so the two
  facts are different VALUES and the compiler makes every caller decide which it holds
  (the same move as `ProcessOutput.DrainTimedOut`). An `Unreadable` ledger WIDENS the run
  — every configured test project, in full, because a selection made without the record of
  what is owed cannot be trusted — refuses task-cache participation entirely (or a cached
  green would replay straight over the unknown debt), and says so loudly in the log rather
  than recovering in silence. The debt is discharged only by a run that executed every
  runnable project unfiltered and passed; the corrupt file is deliberately left on disk
  until then, so a crash mid-recovery leaves the next session the same honest "unknown"
  instead of a clean, empty, wrong ledger.

  A **missing** file remains `Loaded empty`: "the file does not exist" (first run, fresh
  clone, nothing ever queued) and "the file exists and I could not read it" are different
  facts, and only the second is an unknown — so fresh clones keep their fast no-op instead
  of wedging into a permanent full suite. A non-string or `null` entry now makes the whole
  ledger unreadable too: the old `Seq.choose` dropped such entries, absorbing that symbol's
  debt one element at a time.

- fix!: **a run may clear only what it COVERED.** A full run failed
  project X; a queued impact-filtered re-run then executed a *narrower* selection,
  passed, and — via `ClearAllErrors` + last-cycle-wins — superseded X's red. X never
  re-ran and never passed, yet `check` went green. Same disease:
  "no failures reported by THIS run" read as "no failures". `confirm` was protected
  (a filtered green is `UnearnedScope`); the inner loop was not, so a developer or agent
  saw red → made an unrelated edit → saw green and concluded they had fixed it.

  A run now carries the SELECTION it was launched against (`TestRunLaunch.Selection`),
  a completed run's `RunCoverage` is derived from that selection intersected with what
  actually executed, and the ledger is rewritten from the OUTSTANDING set — this run's
  failures plus every earlier red it did not cover. "Clear everything" is not something
  a filtered run can express. A red therefore survives every run that did not execute
  it, and dies the moment one that did executes it green (`dotnet fshw test-rerun` runs
  every project unfiltered and clears anything that is genuinely fixed — no stuck-red).
  Precise beyond project granularity: a class-filtered green clears only the classes it
  ran, and a timed-out / errored / deferred project needs a WHOLE-project pass. While a
  red is outstanding the plugin does not participate in the task cache at all — no
  replay of a cached green over a failing test, no write of a carried red to disk.
  `run-tests --only-failed` now re-runs the outstanding set, not merely the last run's
  results (after a filtered run the failing project isn't in them at all).

  `RunCoverage` is PUBLIC (`ofRun`, `covers`, `coveredProjects`, `coversWholeSuite`) and
  the last run's coverage is carried in state (`LastCoverage`) beside `LastResults`:
  results say what a run FOUND, coverage says what it COVERED, and a verdict writer must
  read the second. One notion of scope in the system — the same one the ledger clears
  by — rather than a parallel one that can drift from it.

- fix: an unanalysable-file warning no longer disappears at the first
  test run after the analysis failure. The `TestsFinished` ledger rewrite cleared this
  plugin's whole slice, so the file went on forcing full-suite runs while nothing told
  anyone — and the warning that is supposed to deny `check` its green verdict quietly
  stopped doing so. The warning is now re-reported from state on every rewrite and
  leaves the ledger only when the file analyses cleanly.

- fix!: **the freshness gate judged a test project against the whole repo — so it
  condemned projects no build could absolve, and missed the fixtures it should have
  caught.** `apphostStale` compared the test project's DLL against
  the newest source mtime found ANYWHERE IN THE REPO. Two failures fell out of that
  one comparison:

  - **It cried wolf.** An edit to any project condemned every project outside that
    edit's dependency closure — and the accusation could not be answered: an
    incremental `dotnet build` is correctly a no-op for an unaffected project, so its
    DLL never caught up with the repo-wide watermark. The only escape was
    `dotnet build -t:Rebuild` — a relink forced purely to move a timestamp. (Observed:
    a change touching only `Intelligence.Build.Dev` wedged `Intelligence.Tests.Integration`.)
  - **It let a red main through.** It looked at `.fs`/`.cs` only, so a changed test
    FIXTURE copied in from a shared project was invisible: the run read the OLD copy
    still sitting in `bin/` and PASSED (a large private downstream repository,
    `dsa-scope-4.json` — a fake green that merged and left main red for hours).

  Freshness is now decided over the test project's **own transitive `ProjectReference`
  closure**, in terms of the only two things a build does to an output tree: it
  COMPILES each project's sources into that project's own assembly
  (`AssemblyOlderThanSource`), and it COPIES files — dependency assemblies and
  content/fixture items, transitively — into the test project's output dir
  (`CopyOlderThanOrigin`). Both are exactly what a plain `dotnet build` fixes, and
  nothing else is asserted: a file outside the closure cannot make the gate fire, and
  a file the build never copies has no destination to be compared against, so the
  content check cannot become a new wolf-cry. Every verdict now names the offending
  file pair instead of "older than newest source". The real hole stays closed — a
  source in the project's own closure newer than the assembly built from it still
  blocks the `--no-build` run.

  `newestSourceMtime`/`apphostStale` are replaced by the `ArtifactFreshness` module.

- feat!: **CTRF reports are RETAINED, and the dead `.log` format is deleted.**
  Every report used to be `File.Delete`d the instant its per-test records had been folded
  into the flakiness history — so the reports an operator found in `.fshw/test-runs/` were
  the ones whose deletion had FAILED: orphans, months old, indistinguishable from a
  current run's evidence. `.fshw/verdict.json` now POINTS at these reports, and a pointer
  into a directory of accidental survivors is worse than no pointer at all. The newest 5
  per project are kept (`Ctrf.tidyRunsDir`, swept after each run).
  - The `.fshw/test-runs/<Project>-<ts>.log` raw-output dump is GONE. It was written only
    when something broke, so the newest one dated from the last red run — and anyone
    listing the directory read that date as "when tests last ran". It said 2026-06-30, and
    produced the confident, false conclusion that no test had run in weeks. A stale
    artifact that looks authoritative is worse than none. Nothing is lost: the failing
    tests, with messages and traces, are in the retained CTRF report, and the failure
    report is still logged in full.

- refactor!: `Flakiness.TestReport` is now an abbreviation of `FsHotWatch.Ctrf.Summary`,
  and `tryParseReport` delegates to `Ctrf.trySummary`. One CTRF summary reader for the
  whole solution — the pass/fail verdict, the flakiness history and the verdict file's
  `suites` cannot disagree about what a report says.

- fix!: **a force-run refused the slot is QUEUED, never declined.**
  Routing `run-tests` through the mailbox left one hole: if a run was already in flight
  the handler replied `busy` and ran nothing — and the CLI mapped that to exit 0. A
  force-run is owed work, so it now joins `QueuedCommandRuns` and is drained (FIFO) when
  the in-flight run finishes. The command's wait on the reply is BOUNDED by the existing
  `--wait-sec` budget (bound every seam), and a run that outlives it
  reports `busy` — which the CLI now exits non-zero on.

- fix: the `FileChecked` handler's duplicated unanalysable-file treatment (an
  `analyzeSource` error and a handler fault are the same condition) is one
  `markUnanalysable` helper; the three hand-written `if not (ctx.IsRunning "tests")`
  status guards are gone — the framework enforces that universally now.

- fix!: **a force-run the daemon cannot see is a gate that cannot gate.**
  The `run-tests` IPC command executed the suite directly on the
  IPC thread — outside the `RunExclusive "tests"` slot, with no `Running` status
  and no busy accounting. For the whole run the daemon's model read "at rest":
  a concurrent `FileChecked` stamped a terminal status over the live run (the
  observed `✓ test-prune  started: … (no elapsed:)`), and a concurrent
  `fshw check` resolved its verdict wait and exited 0 while the test process was
  literally alive. The command now posts `RunTestsRequested` to the plugin
  mailbox; the handler claims the slot and reports `Running` like every other
  launch site, and the reply carries the results JSON back to the command.
- fix: `FileChecked` idle checks moved to the point of use — the `isIdle`
  snapshot taken at handler entry could go stale across the analysis await while
  a run claimed the slot, stamping `Completed`/`Failed` over the live run.
- fix: any fault inside the `FileChecked` handler (not just an `analyzeSource`
  error) now routes through the unanalysable-file machinery: ledger diagnostic +
  forced full-suite runs until the file analyses cleanly — F10's "never silent"
  guarantee in durable form, without manufacturing a terminal status mid-run.
- fix!: the green verdict is carried BY the `Completed` status (summary +
  measured run duration) per the core `RunVerdict` change; per-file analysis
  stamps state what they analysed.

- fix!: **a file whose symbol analysis failed was silently dropped from the impact
  graph — so a change to it selected NO tests and the gate went green having run
  nothing relevant.** The `FileChecked` error branch logged and `return state`d: the
  file contributed no symbols, the impact graph never saw it, the symbol diff found
  nothing changed in it, and selection was empty. The one trace it left — a `Failed`
  plugin status — was overwritten by the very next file's `Completed`, so in practice
  nothing in the system would ever have told anyone. Now an unanalysable file is
  REMEMBERED (`TestPruneState.UnanalyzableFiles`), and while any file is in that set
  the run falls back to the **coarse selection**: every configured test project, in
  full. Safe over-selection beats silent under-selection — exactly the rule
  `EdgeEmission` follows when a seed names a symbol it can no longer resolve. A
  WARNING naming the file and the reason lands in the error ledger, so `fshw check`
  prints it and (under the default warn-fail policy) refuses a green verdict; and
  because the force-run set is non-empty, the run can no longer terminate through the
  zero-affected skip gate as "0 affected — green, 0 ran". A file leaves the set the
  moment it analyses cleanly, so a healthy tree pays nothing. Paired with the
  TestPrune.Core 6.0.1 root fix, which stops files being refused for a merely
  *informational* parse diagnostic in the first place.

- feat!: **`fshw confirm` runs the full suite, and a merge verdict can no longer be
  produced from an impact-filtered run.** Impact filtering is a latency optimization
  for the inner dev loop; a merge decision is a correctness claim, and we had been using
  the first as the second. An impact-filtered green means "your change didn't break
  anything I chose to look at" — not "the suite is green". Two new plugin commands
  make the distinction real rather than remembered: `set-scope` puts the daemon in
  full-suite scope (every project force-run, unfiltered — reusing the force-run
  machinery the dependency-fanout already relies on), and `test-scope` reports what
  the last completed run **actually covered**, which is the evidence the CLI's
  merge-gate verdict is computed from. The requested scope is also folded into the
  §2a cache key, so a gate cannot HIT the entry an earlier filtered run wrote and
  replay its green without a test process ever starting. `classifyRunScope` refuses
  to launder the degenerate case: `TestRunCompleted.RanFullSuite` is vacuously true
  for an empty results map (nothing was filtered because nothing ran), which is
  precisely the shape in which 35 tests sat red on `main`, never selected, gate green
  throughout.

- fix: the **flakiness history file only ever grew, and racing writes lost
  records.** `keepN` bounded each test's record list but nothing bounded the set
  of test NAMES, so a renamed/deleted test kept its entry forever (5.5 MB
  observed). Worse, `appendRecords` — a full parse plus a full rewrite of the
  whole file — was called once per test CONFIG from inside `executeTests`, so six
  projects meant six sequential parse+rewrite cycles per run; and because those
  configs run under `Async.Parallel`, that read-modify-write raced itself and
  could silently drop a project's records. Records are now collected across all
  projects and written ONCE per run (the shape coverage collection already used),
  and a test whose newest run is older than `Flakiness.DefaultHistoryRetention`
  (30 days) is expired.
- perf: the `dependsOn` cache-key hash is no longer computed EAGERLY on every
  event. It sat above the `match`, so `FileChecked` — which never splices it, and
  which is ONE EVENT PER FILE, not per batch — paid for a full-repo `SafeWalk`
  plus a SHA256 of every matched file, and threw the result away. With one glob
  configured, a cold scan of N files did N full-repo walks. The cache-key builder
  (`cacheKeyFor`) now takes its state as thunks, so an arm cannot pay for an input
  it does not name.
- perf: test-runner spawns now go through the single `ProcessHelper.runProcess`
  with `ProcessBounds.streaming` (behaviour unchanged — a test runner's first byte
  still proves liveness, and the launch deadline still bounds a spawn that goes
  nowhere).

- fix!: **the apphost-freshness gate no longer hangs the daemon forever.** Its
  repo-wide newest-source scan (`newestSourceMtime`) walked with a hand-rolled
  recursion that FOLLOWED SYMLINKED DIRECTORIES. On a devenv/nix repo it
  descended `.devenv/profile` into `/nix/store` and hit two self-loop symlinks
  in one directory (`ncurses-6.6-dev/include/{ncurses,ncursesw} -> .`), which
  branches into ~2^32 paths — non-terminating in practice. The plugin went
  in-flight and NEVER completed (observed 8h36m), spawning zero test processes,
  so the launch-liveness watchdog (which guards a spawned child) never engaged:
  the wedge was UPSTREAM of process launch. The scan now runs through
  `SafeWalk` (no symlinked-dir descent, depth-capped) and `.devenv`/`.direnv`
  are excluded by name.
- fix: the `dependsOn` glob resolver had the same defect — a repo-root-rooted
  `SearchOption.AllDirectories` over EVERY file — and is now on `SafeWalk` too.
- perf: the freshness scan runs at most ONCE per test run, shared lazily across
  configs. It previously re-walked the entire repo once PER test project (6x on
  a 6-project run), and evaluated even when no built DLL existed to compare
  against. `apphostStale` now short-circuits on "no DLLs" before forcing the
  scan.
- feat: the freshness scan logs its duration (`freshness scan of <root>: newest
  source mtime in Nms`), so a pathological walk is visible in the daemon log
  instead of being an unattributed silence.

## 0.13.0-alpha.2 - 2026-07-11

- chore(deps): TestPrune.Core 5.0.0 — function-scoped route attribution
  (`RouteHandlerEntry.HandlerFunction`, `route_handlers.handler_function`).

## 0.13.0-alpha.1 - 2026-07-06

- fix: a cycle whose changed/queued symbols **all have no covering test** now
  resolves as a clean "nothing to verify" green (0 ran) IMMEDIATELY, instead of
  falling through to the cold-start full-suite run. The zero-affected skip
  previously required a session baseline (`hasCachedResults`); on a cold daemon
  with no baseline, an all-uncovered cycle (every symbol dropped as
  no-covering-test → empty affected set) instead ran the full suite — and on a
  loaded box that run could wedge in `executeTests`, streaming "Waiting for
  plugins: test-prune" for hours with `WaitForComplete` never resolving (observed
  5 h+). The launch-liveness watchdog (0.12.0-alpha.1) can't catch this: no
  testhost is *expected* (nothing to run), so "no child" is the correct steady
  state, not a stall. `flushAndQueryAffected` now records
  `ChangedSymbolsAllUncovered` when it drops every symbol as uncovered, and the
  run-trigger treats that as a definitive green — sound WITHOUT a baseline
  because no test covers any changed symbol, so a run would verify nothing about
  them. A genuine cold start with NO pending symbols leaves the flag false, so
  the full-suite baseline still runs. Same terminal green as "tests exist and all
  passed", differing only in that zero ran. (QA finding: the
  empty-affected-set completion path)

## 0.12.0-alpha.1 - 2026-07-05

- fix: a test child that **never becomes a live process** no longer wedges the
  plugin at `Running` forever. `executeTests` launched each config through
  `runProcessWithTimeout` with an INFINITE timeout (configs rarely set
  `TimeoutSec`), so after `executeTests starting…` / `beforeRun complete` the
  actual child launch could go nowhere — an overloaded box where the child never
  appears, or a machine sleep that kills it mid-launch — and the wait blocked
  indefinitely. No fault was raised, so neither the faulted-run
  Failed path nor the beforeRun fix applied, and `check`'s
  `WaitForComplete` streamed "Waiting for plugins" for hours (observed 33 min –
  16 h). Launches now go through `runProcessWithLaunchWatchdog` with a bounded
  launch-liveness deadline (5 min default, `FSHW_LAUNCH_DEADLINE_SEC` override).
  A slow-but-progressing suite that streams output is untouched — the deadline
  governs launch, not total duration. A **stall** (no life within the deadline)
  kills the tree and raises `LaunchStalledException`, which `executeTests`
  enriches with the config name and elapsed and the impact / `run-tests` catches
  turn into the SAME `Aborted` lifecycle a `beforeRun` throw does (seam) → `PluginStatus.Failed`, so `check` reads non-green with a legible
  "re-run when quiet" diagnostic. A child that EXITS — including a sleep-killed
  one — is no longer a wedge either: the poll observes its exit and it is
  classified normally (a nonzero exit with no output → `TestsErrored`, honest and
  re-runnable), never forced to abort (which would misclassify every genuine
  no-output test failure). (QA finding: the launch gap)

## 0.11.0-alpha.1 - 2026-07-03

- feat: the manual `run-tests` command's slot-wait budget (how long it waits for
  a prior in-flight run to release the `tests` `RunExclusive` slot before
  reporting `busy`) is now configurable via the CLI's `--wait-sec` (payload
  `waitSec`, seconds) and defaults to **600 s**, up from a hardcoded 120 s. A
  background run with a long `tests.beforeRun` chain (90 s+) no longer makes an
  explicit `test-rerun` give up before the slot frees. Absent/malformed
  `waitSec` falls back to the default. (`parseRunTestsWaitMs` /
  `DefaultRunTestsWaitMs`)

## 0.10.0-alpha.1 - 2026-07-03

- fix: a failing `beforeRun` preflight in the manual `run-tests` command now
  surfaces as a **non-green** verdict. The command ran `executeTests` inside a
  try/with that, on a `beforeRun` throw, returned a command-level JSON error and
  posted **nothing** back — leaving the plugin at its prior (possibly green)
  status, so a concurrent `fshw check` read the daemon aggregate
  (`anyPluginFailed`) as clean and exited **0** even though the preflight-guarded
  suite NEVER RAN. It now posts the SAME `Aborted` lifecycle the impact path
  (`runTestsWithImpact`) builds, driving the plugin to `Failed` with the hook's
  output surfaced, so `check` reads non-green. The two Aborted-lifecycle
  constructions are unified in one helper so they can't drift.

## 0.9.0-alpha.1 - 2026-07-03

- fix: a **seeded** `test-impact.db` (copied into a fresh workspace per ADR-010)
  no longer silently under-selects. The fshw-owned freshness sidecar
  (`file-freshness.json`) doesn't travel with the copied DB, so every seeded
  file had no sidecar record and the `detectChanges` call site treated
  "no record" the same as "poisoned" — it BYPASSED the diff and a real edit
  against a seeded row set detected zero changed symbols → zero affected tests →
  a vacuous green gate. `FileFreshness` now classifies stored rows three ways
  (`Clean` / `Dirty` / `Unknown`): an ABSENT record (`Unknown`) over a non-empty
  stored row set is a seeded DB and IS diffed — restoring ADR-010's "a seeded DB
  over-indexes but never serves a stale verdict" guarantee — while an explicit
  `fcsClean=false` record (`Dirty`, possibly-partial cold-scan rows) stays
  bypassed to avoid the phantom "all symbols changed" delta. A genuinely empty
  DB (real cold scan) still falls through to no-diff so it doesn't select the
  whole suite.

## 0.8.0-alpha.1 - 2026-07-03

- fix: a transient DB error while resolving covering projects (`QueryAffectedTests` per-symbol lookups) now yields the honest re-runnable `Aborted` lifecycle instead of escaping as a raw framework fault that stranded the run before any test process launched.

## 0.7.0-alpha.30 - 2026-06-30

- fix: the test gate now defers on artifact **freshness**, not just presence. A
  test project whose compiled assembly EXISTS but predates the newest source is
  no longer run with `dotnet run --no-build` — which would execute stale bits and
  report a pass/fail that doesn't match the sources (the false-green this
  prevents). It is deferred as "waiting on build", exactly the signal a missing
  apphost already produced, so a stale binary can never yield a passing verdict.
  The previous apphost check fired only on a FAILED launch, so a stale artifact
  that exited 0 sailed through as a pass. Runs pre-launch on the canonical
  `<assemblyName>.dll` mtime; mirrors `BuildPlugin.verifyArtifactsFresh` (ADR-008).

## 0.7.0-alpha.29 - 2026-06-24

- chore(deps): pin `SQLitePCLRaw.lib.e_sqlite3` 3.50.3 (clears NU1903 / GHSA-2m69-gcr7-jv3q, High).

## 0.7.0-alpha.28 - 2026-06-19

- fix: the test gate no longer reports a false failure when a test host exits
  non-zero during a dirty shutdown (e.g. the Microsoft.Testing.Platform exit-7
  flake) after writing a clean report. The pass/fail verdict is now derived from
  the CTRF report's summary counts and is authoritative over the process exit
  code (which is only a tie-break when no report exists): a non-zero exit with a
  clean, complete report is GREEN. Previously such a run was reported as "Tests
  failed in <project>" with zero named tests while a re-run came back green.
- feat: a new `TestsErrored` verdict for a run that aborted before producing any
  parseable report (non-zero exit, no results). Distinct from a test failure
  (nothing was shown to fail) and from a pass (nothing was verified) — surfaced
  as an honest "errored — re-run" diagnostic, never green, and never cached.
  `--only-failed` re-runs it.
- feat: a per-project `reportVerificationFormat` setting (`.fshw.json`: `auto` |
  `ctrf` | `off`) scoping CTRF report injection. `auto` (default) injects
  `--report-ctrf` only for a runner detected as xUnit.v3 (an unsupported
  `--report-*` flag is fatal), else falls back to the dotnet heuristic; `off`
  keeps the exit code authoritative for custom runners.
- fix: per-test flakiness tracking now records runs — the CTRF parser read a
  top-level `tests` array, but real Microsoft.Testing.Platform / xUnit.v3 reports
  nest it under `results.tests`, so it had been silently recording nothing.

## 0.7.0-alpha.27 - 2026-06-17

- docs: fix a stale `fshw test` reference (now `fshw check`), document missing config/`create` fields, and add an early-alpha status note in the README.

## 0.7.0-alpha.26 - 2026-06-16

- feat: daemon re-runs dependent tests on a dependency-fingerprint change (new
  `PluginCtx` project-graph accessor), closing the zero-affected skip for
  dependency-only changes. On each `BuildCompleted`, every test project is
  fingerprinted from the content hashes of its referenced projects' compiled
  DLLs plus its own direct `PackageReference` versions (`DependencyFanout`); a
  project whose fingerprint moved since the last build is force-run in full,
  unioned with the symbol-precise selection. A NuGet/PackageReference bump that
  changes binary behaviour without touching an F# symbol (e.g. CommandTree
  0.6.3 → 0.7.0) now re-runs the dependent tests instead of being skipped.
  Bundles TestPrune.Core's `ProjectFanout`.
- fix: a failing test in a daemon run now has its NAME surfaced in the console
  output, not just the on-disk `.fshw/test-runs` log (which CI discards). The
  failure-summary matcher checked for a `failed ` prefix without trimming, so any
  capture path that indented the line (varies by MTP version) was missed —
  producing the contradictory `0 test(s) failed:` alongside `failed: 1` with no
  test name. Now matched on the trimmed prefix (covering `failed (canceled) …`
  timeout-cancellations, the documented under-load flake class), with a backstop
  that dumps the output tail when a run fails but no per-test line parses — so a
  failure is never swallowed into "0 test(s) failed".

## 0.7.0-alpha.25 - 2026-06-16

- fix: a directly-edited test now re-selects itself. Bundles TestPrune.Core
  4.2.3, whose `QueryAffectedTests` now includes the changed symbols themselves
  in the affected set — so editing a test's own body re-runs that test instead
  of leaving a prior failure pinned in the needs-verification queue (FsHotWatch
  ISSUE B). Previously a test method, having no incoming edges, selected zero
  tests when it was itself the change.

## 0.7.0-alpha.24 - 2026-06-12

- fix!: the test gate can no longer go green without the tests having actually
  run ("false green"). A durable needs-testing queue
  (`.fshw/test-prune/pending-verification.json`) records every changed symbol
  until a test run that COVERED it completes green. Concretely: runs that abort
  (e.g. a failing `beforeRun` hook) or fail no longer absorb the symbols they
  never verified; an Aborted run reports Failed instead of green; "no affected
  tests — skip" is gated on the persisted queue being empty; zero projects ran
  with a non-empty queue reports "tests did not run" instead of green; a cached
  green `TestRunCompleted` can only replay for a state whose queue is empty;
  and a daemon restart re-flags anything still unverified. Breaking for
  plugin-message consumers: `TestPruneMsg.TestsFinished` now carries the
  launch-time queue snapshot (`TestRunLaunch`).
- chore: the pending-verification sidecar persists once per analysis batch (at
  the flush chokepoint, before the snapshot advance) rather than on every
  FileChecked — same crash-safety direction (over-testing), far fewer disk
  writes.
- chore: bump TestPrune.Core to 4.2.2 and TestPrune.Falco to 2.0.2.

## 0.7.0-alpha.23 - 2026-06-11

- fix: the `run-tests` command (`fshw test-rerun --filter-*`) now reports a
  filtered run that matched ZERO tests DISTINCTLY instead of as a silent pass. A
  zero-match-under-filter project result is tagged with a stable marker; the
  command surfaces a run-level `noTestsMatched` flag and a per-project
  `no-tests-matched` status when every project matched nothing. It also no longer
  bails instantly when a background run holds the test slot — it waits (bounded)
  for that run to finish so the explicit force-rerun always executes, and reports
  a distinct `busy` status only if a run is still in progress after the wait.

- feat: `tests.dependsOn` (repo-root-relative globs) salts the test cache key
  with a content hash of the matched EXTERNAL inputs — DB migrations, generated
  files, schemas — that the symbol-diff merkle can't see. Editing such a file
  (e.g. a migration that changes the test DATABASE schema but no test SOURCE)
  now changes the BuildCompleted cache key → cache miss → genuine test re-run,
  instead of replaying a stale verdict. Empty / absent `dependsOn` keeps the key
  byte-identical to before (existing on-disk caches keep hitting); missing files
  and zero-match globs contribute no salt. `TestPrunePlugin.create` gains a
  trailing `dependsOn: string list` parameter (pass `[]` for no external deps).

## 0.7.0-alpha.22 - 2026-06-09

- fix: a filtered test run (`run-tests` / `test-rerun --filter-class` / `--filter-trait`)
  no longer reports projects that contain no matching test as FAILED. The raw
  passthrough filter is fanned out to every test project; a project with no test
  matching the filter runs zero tests and the runner exits non-zero (Microsoft
  Testing Platform exit code 8, "Zero tests ran"), which was interpreted as a test
  failure — producing bogus aggregates like "5 failed: Analyzers, Build, Database,
  Unit" when only one project actually had the targeted class. Such a zero-match
  filtered run is now classified as passed/skipped (like a template-filtered project
  with no affected classes), contributing no coverage. Detection is structural (the
  canonical exit code) with a text fallback for runners that exit non-zero without
  emitting code 8. Gated on `wasFiltered`, so an UNFILTERED project that runs zero
  tests (empty suite, misconfigured runner) still surfaces as a failure.

## 0.7.0-alpha.21 - 2026-06-08

- fix: a FAILED test verdict is no longer served from the task cache as a current
  result ("green tree read as red"). The cache key for a completed test run is
  derived from changed symbols + commit, which does NOT pin the test OUTCOME — so a
  failing run and a later passing run on the same tree shared a key. Caching the
  failure let the framework replay a stale red on a now-green tree, surviving daemon
  restarts via the on-disk cache. The plugin now returns a `None` cache key for any
  non-passing `TestsFinished`, making failures uncacheable (always re-run on the next
  matching event); fully-passing runs still cache for the green fast-path. The
  BuildCompleted merkle salt is bumped `v1`→`v2` so entries written by the prior
  failure-caching code are orphaned without a manual cache wipe.

## 0.7.0-alpha.20 - 2026-06-07

- chore: bump TestPrune.Core 4.2.0 -> 4.2.1 (picks up the now-public `Database.SchemaVersion`). No behavior change.

## 0.7.0-alpha.19 - 2026-06-05

- fix: when a schema bump recreates the TestPrune DB, the plugin now clears the FCS
  check-cache so every file re-indexes on the next scan. Previously the recreated DB
  started empty while the on-disk check-cache survived, so cache-hit files were skipped
  and never re-emitted their symbols — leaving the symbol graph (and therefore coverage)
  permanently partial until a manual cache wipe. Keyed on the new `Database.WasRecreated`
  signal from TestPrune.Core 4.2.0.

## 0.7.0-alpha.18 - 2026-06-04

- fix: cold-start coverage no longer clobbers a prior good emission. On the first run
  after a schema bump recreates the TestPrune DB, the daemon is still indexing, so a
  covered file may not have symbols yet and its coverage lines can't be attributed.
  `ingestAndEmitCoverage` now detects an incomplete symbol graph (most lines unmapped)
  and SKIPS the emit rather than overwriting prior coverage with a partial snapshot; the
  DB persists and max-merges, so a later warm run emits in full.

## 0.7.0-alpha.17 - 2026-06-04

- feat: coverage is now stored end-to-end in the TestPrune DB — edit-aware and
  symbol-relative — instead of a blind per-line max-merge. After each test run the
  plugin ingests each project's raw cobertura into the DB (via TestPrune.Core's new
  coverage API) and emits the full DB once to a single shared cobertura, which the
  coverage plugin checks. This eliminates the stale-line accumulation that inflated
  per-file coverage baselines over successive edits. Requires TestPrune.Core 4.1.0.
- refactor: removed the line-keyed `CoverageMerge` parse/merge/emit logic (kept only
  the artifact filename constants); the TestPrune DB is now the single source of truth.

## 0.7.0-alpha.16 - 2026-06-02

- fix: cold-start apphost-missing is no longer a spurious test FAILED — detected structurally (File.Exists on the apphost) and surfaced as "waiting on build" with a one-shot retry.
- fix: `fshw errors` / the aggregate verdict now reflects only the most recent completed test cycle — superseded stale failures are cleared each cycle.
- fix: a partial/aborted test run can no longer lower a coverage baseline.
- chore: bump TestPrune.Core 4.0.2 → 4.0.3 (AST impact analyzer no longer aborts on un-nameable F# symbols such as anonymous-record projections).

## 0.7.0-alpha.15 - 2026-05-28

- chore: bump TestPrune.Core 4.0.1 → 4.0.2 (picks up the backtick-named-test-method shortName fix).

## 0.7.0-alpha.14 - 2026-05-04

- feat: `run-tests` IPC command (invoked by `fshw test`) now routes through the event machinery, emitting `TestRunStarted` → `TestRunCompleted`. Plugins subscribed to `TestRunCompleted` (e.g. `CoveragePlugin`) now observe manually-triggered runs identically to daemon-triggered ones. No API change.

## 0.7.0-alpha.13 - 2026-05-04

- fix: daemon restart with no source edits no longer spuriously re-runs tests — `detectChanges` now filters extern symbols from both sides internally (TestPrune.Core ≥ 4.0.1), eliminating phantom symbol diffs that caused every warm restart to invalidate the full test suite
- refactor: remove redundant `currentForFile` pre-filter from `TestPrunePlugin`; `detectChanges` handles extern filtering internally

## 0.7.0-alpha.12 - 2026-04-29

### Changed

- **BREAKING: TestPrune no longer second-guesses build success.** `BuildSucceeded` is now treated as a contract: artifacts are guaranteed fresh by BuildPlugin's post-build verification. TestPrune dispatches every project on `BuildSucceeded` and drops all skip-on-stale logic. With the dirty-bit handoff gone, `create` no longer takes `dirtyTracker` or `stalenessCheck` — drop the 8th and 9th positional arguments.
- **BREAKING:** `create` no longer takes `getCommitId`. The parameter was unused under §2a's content-merkle keys; removed.

### Removed

- `isStaleProject` / `staleBinaryEntry` and the skip-on-stale code path.
- Stale-binary warning re-emit block in the `TestsFinished` handler.
- `adaptiveTimeout` helper and the `lastSuccessfulElapsed` map (only meaningful for stale-manual recovery, which no longer exists).
- Manual-run-tests deadlock workaround (no skip → no deadlock).

### Added

- **Per-project elapsed time** is now captured on every test run and round-tripped through `FileTaskCache`. Surfaced via the new `TestResult.elapsed` accessor and the `elapsedMs` field on `test-results` JSON output (per-project entry). When 2+ projects run, the run summary now also names the slowest (`"3 passed, 0 failed in 3 projects (selected: no, slowest: ProjA 1.2s)"`) so a bottlenecked project is visible from the plugin status line without querying JSON.
- **Per-test flakiness tracking.** New `FsHotWatch.TestPrune.Flakiness` module captures individual test pass/fail/duration records from CTRF reports emitted by Microsoft Testing Platform runners (xUnit v3, etc.). Per-run history is persisted to `.fshw/test-history.json` (capped at 20 runs per test). The new `flaky-tests` IPC command returns the top-K tests by flakiness score, computed as `transitions / (n - 1)` over the recent history with skipped runs filtered out. CTRF generation is opt-in via the `dotnet`-vs-non-dotnet command discriminator — non-MTP test runners (echo/sleep stubs in unit tests) are unaffected.

### Fixed

- **Cold-start cache bypass.** TestPrunePlugin's `BuildCompleted` cache key now returns `None` until the first `TestsFinished` in the daemon session, so a stale on-disk cache entry from a prior session can't pre-empt the cold-start full-suite run. Mutable plugin-level refs use `Volatile.Read`/`Volatile.Write` for thread safety.

## 0.7.0-alpha.11 - 2026-04-26

### Fixed

- **`RerunQueued` no longer drops the previous run's outcome from history.** The branch that kicks off a queued rerun now records the just-finished run's terminal Completed/Failed status before starting the rerun, so both runs appear in plugin history.

## 0.7.0-alpha.10 - 2026-04-25

### Changed

- **Timeout outcomes are now structural.** Per-project timeouts produce
  `TestResult.TestsTimedOut(output, after, wasFiltered)` instead of a regular
  `TestsFailed` whose output happens to start with `"timed out after Ns"`.
  Plugin's run-completion logic (terminal status, `onlyFailed` re-run filter,
  failed-projects list) now matches the variant directly. The `formatTestResultsJson`
  command surfaces a `"timed-out"` status.
- `runProcessWithTimeout` is consumed via the new `ProcessOutcome` DU; the
  string-prefix heuristic is gone.
- Emit a `"primary"` subtask label that differentiates filtered vs full suite
  runs (`running N selected test projects` vs `running full suite (N projects)`).
  Terminal summary is now `P passed, F failed in N projects (selected: yes|no)`,
  leveraging the existing `TestResult.WasFiltered` flag.

### Added
- `RanFullSuite: bool` field on the `TestRunCompleted` event — `true` iff
  every project in the run executed without an impact filter. Derived from
  per-project `TestResult.WasFiltered`; downstream consumers (e.g.
  FileCommand's `afterTests`) use it to gate baseline-affecting actions.
- **Partial-run coverage merging.** TestPrune now emits coverlet's native JSON
  format (not Cobertura) per test project. Full runs write
  `coverage.baseline.json`; impact-filtered runs write
  `coverage.partial.json` and then merge it with the baseline (per-line max) to
  produce `coverage.cobertura.xml` for downstream gating (e.g. `coverageratchet`).
  Partial runs without a baseline skip cobertura emission entirely (bootstrap);
  run a full test once to establish the baseline.
- `TestResult.WasFiltered`: per-project boolean on `TestsPassed`/`TestsFailed`
  indicating whether impact analysis reduced the run for that project.
  Downstream consumers can distinguish full vs partial results without
  inspecting the command args.
- `fs-hot-watch coverage refresh-baseline` CLI command: deletes
  `coverage.baseline.json` and `coverage.partial.json` for every configured
  test project so the next full run rebuilds coverage from scratch.

### Caveat
- Coverlet's merge keys by file path + line number, not by content hash. File
  edits between baseline and partial may misattribute hits at the line level;
  coverage % stays correct. Revisit with per-test attribution if that noise
  becomes an issue.

### Breaking
- `TestPrunePlugin.create`'s `coverageArgs: (string -> string) option` is
  replaced by `coveragePaths: (string -> CoveragePaths option) option` — the
  caller supplies per-project baseline/partial/cobertura file paths and
  TestPrune composes the coverlet args + merge step internally.
- `TestResult.TestsPassed` and `TestResult.TestsFailed` each gain a
  `wasFiltered: bool` second field. Consumers pattern-matching on
  `TestsPassed output` must update to `TestsPassed(output, _)`.

## 0.7.0-alpha.9 - 2026-04-23

### Changed
- **BREAKING:** The `TestCompleted` event is replaced by a three-event lifecycle (see FsHotWatch CHANGELOG): `TestRunStarted` → `TestProgress` × N → `TestRunCompleted`. TestPrune emits `TestRunStarted` once at the top of `executeTests`, a `TestProgress` per group as it completes (with `NewResults` as a delta keyed by `RunId`), and `TestRunCompleted` once at the end (with the full cumulative `Results` and a `TestRunOutcome`). Cache replay goes through the same path — cached runs replay all three events with a fresh `RunId` so downstream dedup still works.
- Motivation: before this change, a single slow or hanging group (e.g. integration tests) forever-blocked every `TestCompleted`-triggered downstream (coverage ratcheting, `fileCommands afterTests`, etc.) even though the groups the downstream actually depended on had completed long ago. The new lifecycle lets subscribers fire as soon as their required projects have completed without waiting for the rest of the run.
- Abort path now emits `TestRunStarted` + `TestRunCompleted(Aborted reason)` instead of just a dummy `TestCompleted`, so subscribers see a coherent end to the run.

- chore: bump upstream tool versions

## 0.7.0-alpha.8 (2026-04-22)

### Changed

- **BREAKING**: Bump `TestPrune.Core` 2.0.0 → 3.0.2. Adopts the revised
  `ITestPruneExtension` interface: extensions now implement `AnalyzeEdges`
  (returning `Dependency list` to inject into the graph) rather than
  `FindAffectedTests`. Extension-contributed edges are written to the DB
  via `RebuildProjects` before `QueryAffectedTests` so impact traversal
  unifies AST-based and extension-based dependencies in a single pass.
  3.0.2 also closes the pre-versioning stale-DB hole (`openCheckedConnection`
  now recreates any DB where `user_version` reads 0 *and* user tables
  already exist), so combined with the plugin-side stuck-state fix below
  the schema-drift hang is prevented at both layers.
- `AnalysisResult` construction now passes `Attributes` through from the
  analyzer (new field in `TestPrune.Core` schema v3).

### Fixed

- **Stuck-state bug**: the synchronous `flushAndQueryAffected` call sites in
  `BuildCompleted` and `TestsFinished (RerunQueued)` ran outside the async
  try/with and had no net, so a DB hiccup would leave the plugin permanently
  pinned in `Running` with no work dispatched. Both branches now wrap the
  flush in a try/with that reports `PluginStatus.Failed`, transitions back
  to `TestsIdle`, and leaves the plugin responsive to the next event.
- **Schema-drift self-heal**: when a flush fails with SQLite "no such column"
  / "no column named" (stale cache DB from a previous `TestPrune.Core` schema
  version), the plugin deletes the offending DB file and logs a warning. The
  next run rebuilds from scratch — the cache is derivative and safe to
  regenerate. The caller no longer has to know which file to `rm`.
- `affected-tests` command now updates on every `FileChecked` event
  rather than waiting for the next `BuildCompleted`. Each file check
  re-queries `QueryAffectedTests` against the currently-persisted DB
  state so consumers can observe impact changes incrementally. Fix
  depends on `TestPrune.Core 3.0.0`'s UPSERT row-id preservation and
  post-commit WAL checkpoint.

## 0.5.0-alpha.1 (2026-04-12)

### Changed

- Bump `TestPrune.Core` 1.0.1 → 2.0.0 — adds cross-project extern symbol support via `projectName` parameter in `analyzeSource`
- `buildFilterArgs` changed from private to internal for testability
- Add `InternalsVisibleTo` for FsHotWatch.Tests

### Fixed

- Comment-only source changes no longer add the file to `ChangedFiles` — only genuine AST changes (non-empty `changedNames`) propagate to extension-based tests (e.g. Falco route matching)

---

## 0.3.0-alpha.1 (2026-04-08)

Infrastructure release. No public API changes.

- Bump internal tooling: `coverageratchet` 0.10.0-alpha.1, `syncdocs` 0.10.0-alpha.1, `fssemantictagger` 0.10.0-alpha.1, `fsprojlint` 0.7.0-alpha.1

---

## 0.2.0-alpha.1 (2026-04-07)

Packaging and infrastructure release. No API changes.

- Add MIT license; add SourceLink; replace bespoke scripts with shared NuGet tools and reusable CI workflows
- Bump `TestPrune.Core` 0.1.0-beta.1 → 1.0.1

### Migration from 0.1.0-alpha.3

- Update `TestPrune.Core` dependency to 1.0.1 (check for API changes in that library)

---

## 0.1.0-alpha.2 (2026-03-28)

- Fix: move `ReportStatus` to `TestsFinished` handler to eliminate race condition

---

## 0.1.0-alpha.1 (2026-03-21)

Initial alpha release.

- Test impact analysis via symbol dependency graph
- Test execution with configurable test project configs

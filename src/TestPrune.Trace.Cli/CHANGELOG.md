# Changelog — TestPrune.Trace.Cli

## Unreleased

- feat: `test-prune-traces index` builds the symbol index `.test-prune.db` that `mutate --index`
  and `recall --index` read, with no fshw daemon
- fix: an index run re-analyses a project's files when a project it references changed, instead
  of serving their old edges from the per-file cache

## 0.13.0 - 2026-12-27

- perf!: trace selection reads and judges each stored scope once, not once per test (FSHW-181)
- perf: judge stored scopes without a loop's unreachable dispose branch, and merge main (FSHW-181)


## 0.12.0 - 2026-12-26

- fix(test-prune): the safe-walk rule runs on TestPrune's code, and its walks end on a symlink loop (FSHW-165)
- fix: test-rerun answers before its wait ends, though its traces still wait to be stored (FSHW-155)
- test: two waits are tested on their own time, not the machine's (FSHW-189)
- perf: trace ingestion reads each stored scope once, not once per test (FSHW-182)
- merge main into: perf: trace ingestion reads each stored scope once, not once per test (FSHW-182)
- merge main (4a1257ca) into: test-rerun answers before its wait ends (FSHW-155)
- merge main into: test-rerun answers before its wait ends (FSHW-155)


## 0.11.4 - 2026-12-25

- fix: no test run waits for its trace shadow (FSHW-177)
- fix: a box baseline carries its tree's runtime coverage, so a fresh checkout no longer widens every project (AUTOMATION-2329)
- build: restore, build and test on our own FCS 43.14.200-mg.4, which disposes its MD5s (FSHW-178)
- build: restore, build and test on our own FCS 43.14.200-mg.3, with the lint shim 0.7.0-alpha.1 (FSHW-140)
- merge main (2b3fc4465256) into: build: restore, build and test on our own FCS 43.14.200-mg.3 (FSHW-140)


## 0.11.3 - 2026-12-24

- chore: rebuild to bundle updated dependencies


## 0.11.2 - 2026-12-19

- chore: rebuild to bundle updated dependencies


## 0.11.1 - 2026-12-15

- chore: rebuild to bundle updated dependencies


## 0.11.0 - 2026-11-18

- fix(trace): terminate waits for what it KILLed and names survivors
- fix(testprune): analysis records name paths relative to the root, attribute arguments included (AUTOMATION-1697)


## 0.10.0 - 2026-11-16

- fix: `mutate --judge` rejects an unknown judgement when the flag is read, and `--include` that
  matches no method is an error rather than a silently unmeasured control (AUTOMATION-1733).

- feat: `mutate --judge probe|symbol|static`, `--always-class` and `--include` (AUTOMATION-1688): judge each mutant
  against fshw's static selection, and always mutate a seeded control.

## 0.9.4 - 2026-11-12

- chore: rebuild to bundle updated dependencies


## 0.9.3 - 2026-11-12

- fix: AUTOMATION-1073 CTRF readers tolerate raw control characters in string literals
- fix(testprune-core): AUTOMATION-1569 B: index inherited tests under the concrete class


## 0.9.2 - 2026-11-11

- chore: rebuild to bundle updated dependencies


## 0.9.1 - 2026-11-09

- chore: rebuild to bundle updated dependencies


## 0.9.0 - 2026-11-08

- feat: `mutate --index <test-impact db>` judges mutants by symbol through trace selection; the report says
  `judged by symbol` (AUTOMATION-1497).

- feat: `file-census --db <trace store> [--project <name>]` stores the census's gaps for R7 (AUTOMATION-1497).

- feat: `mutate --union-samples N` (default 5) adds union-type mutation samples (AUTOMATION-1495).

- feat: `mutate --diff <unified diff>` samples only the methods a real change touched, and `--db <store>`
  (with `--project`, default the assembly) stores every sample for `shadow-report` (AUTOMATION-975).

- feat: `shadow-report` verb (AUTOMATION-975): evaluates the promotion bar over one or more shadow stores
  (`--db`, repeatable; a run stored twice counts once), from `--since` on. Exits 0 when every bar passes, 1
  when one fails, 2 on a usage error or a store it cannot read.

## 0.8.1 - 2026-11-04

- Finish: AUTOMATION-975 shadow judges theory-row failures and pins that it never changes a launch
- Finish: AUTOMATION-1490 a run's shared static-init scopes are stored once, as a scope set
- Finish: AUTOMATION-1484 the trace store compiles each statement once per write
- Finish: AUTOMATION-1455 a symbol's location is a union both stores round-trip
- Finish: AUTOMATION-1453 a cached file keeps its attributes through a project rebuild
- Finish: AUTOMATION-1454 NamedDispatch judges a parse by its error diagnostics


## 0.8.0 - 2026-11-02

- fix: `mutate --json` prints its report. It threw `NotSupportedException` instead: System.Text.Json
  cannot write the F# union a sample's outcome is, so it is now written by name (`measured`,
  `no-failure`, `run-failed`, with the reason beside a failed run).

- fix!: the measurement verbs refuse a count, fraction or timeout that is not positive, at
  parse time, with exit 2: `--samples`, `--reps` (positive whole numbers), `--sample` and
  `--timeout-min` (positive finite numbers). Before, `mutate --samples 0` ran a baseline and
  reported NOTHING MEASURED, `audit --sample 0` audited one test, and a negative timeout reached
  the launcher.

- feat: `mutate` verb (AUTOMATION-975): runs `Mutation` on a test project and exits 1 when trace
  selection misses a test a mutant breaks.
- build: the package's source and project links point at github.com/michaelglass/FsHotWatch, where
  TestPrune now lives with its history (AUTOMATION-1367). No code change.

## 0.7.7 - 2026-10-29

- chore: rebuild to bundle updated dependencies


## 0.7.6 - 2026-10-28

- Finish: AUTOMATION-1358 pin FSharp.Core exactly so packed floors stop floating


## 0.7.5 - 2026-10-28

- chore: rebuild to bundle updated dependencies


## 0.7.4 - 2026-10-25

- chore: rebuild to bundle updated dependencies


## 0.7.3 - 2026-10-13

- fix: `recall` checks traced tests whose method name is backticked in source; it counted
  them as unindexed tests before.

## 0.7.2 - 2026-10-13

- feat: `test-prune-traces recall --index <db> --test-scoped <sources>` checks impact
  selection against the trace store, under `WalkPolicy.FollowAll` and under a policy that
  does not follow the named edge sources. Exit 0 when the narrower policy adds no miss, 1
  when it does, 2 on a usage error, an unreadable database, an index of another schema
  (probed read-only, never recreated) or nothing to check.

## 0.7.1 - 2026-10-08

- chore: rebuild to bundle updated dependencies


## 0.7.0 - 2026-10-04

- feat(trace): record metadata reads as a `meta` input
- fix(trace): an unknown input kind marks its scope incomplete, not the dump rejected
- docs(trace): declare the new Model union cases as a breaking change


## 0.6.1 - 2026-10-01

- trace: Scopes.NoteInput, an escape hatch for reads the weaver cannot see
- trace: record the remaining listing and open overloads
- deps: build tooling


## 0.6.0 - 2026-09-30

- feat: `audit`, `overhead` and `file-census` take `--keep <dir>`: the verb runs in `<dir>`
  and leaves its dumps and CTRF reports there for inspection instead of deleting its scratch
  run directory.

## 0.5.0 - 2026-09-29

- feat: `audit`, `overhead` and `file-census` take `--weave-tests sites|full`: how the test
  assembly is woven, as `TraceSession.PrepareRequest.WeaveTests`. The default, `sites`, is
  the weave these verbs always used.

## 0.4.1 - 2026-09-28

- changelog: the TestPrune.Inline attribute index is a feature, not a breaking change
- coverage: pin the SDK band and remove the branches SDK 10.0.4xx left uncovered
- Index inline members as the TestPrune.Inline attribute


## 0.4.0 - 2026-09-27

- fix: `file-census` counts a test that reads the repository from outside it (an absolute
  path such as `__SOURCE_DIRECTORY__`) as depending on the repository, and a test whose type
  initializer read a repository file as reading it. Its table adds `reach-outside`.

## 0.3.1 - 2026-09-27

- Trace: key the weave cache on the weaver's build, not its version
- Trace: keep branch points under a match's later hidden sequence points

## 0.3.0 - 2026-09-27

- Merge main@origin into the branch-point weaver fix
- Keep branch points in coverage of woven assemblies
- Merge main@origin into the trace output fix and phase-1 parity results
- Keep a failing launch's output in the trace measurement verbs


## 0.2.1 - 2026-09-27

- chore: rebuild to bundle updated dependencies


## 0.2.0 - 2026-09-26

- fix: `census` reports each project's newest run whatever its status: a refused run prints
  `REFUSED` with its reason and does not fail the census, a failed one prints `FAILED` with its
  reason and exits 1. With no run at all it says "no trace run" (was "no recorded run").
- fix: `overhead` exits 2 with "cannot measure CPU overhead: getrusage is macOS/Linux only" on
  Windows, before preparing or launching anything, instead of crashing on the missing `getrusage`;
  any other failure reading `getrusage` is that exit-2 error too.

## 0.1.0 - 2026-09-26

- docs: ships the TestPrune.Trace README, which documents every verb, as its package README.
- feat: `test-prune-traces` tool scaffold. It prints its usage and exits 2; the
  measurement verbs arrive with the trace store.
- feat: `test-prune-traces census [--db <path>] [--run <runId>] [--json]`: prints each project's
  census (or one JSON report per project) and exits 0 when every project meets the phase-1 bars,
  1 when one misses a bar or no recorded run exists, and 2 on a usage error, a missing database or
  one written by a newer trace schema. Without `--db` it reads `.fshw/test-traces.db`, else
  `.test-prune-traces.db`.
- feat: `test-prune-traces audit|overhead|file-census --project-dir <dir> --assembly <name>
  [--repo <root>] [--timeout-min 30] [--json] [-- <app args>]`, with `audit [--sample 0.01]
  [--seed 1]` and `overhead [--reps 3]`. Each prints its report (or JSON with `--json`) and exits 0
  when the project meets its bar, 1 when it does not, and 2 on a usage error or a project that
  cannot be prepared or measured.

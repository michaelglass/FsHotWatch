<!-- sync:intro:start -->
# FsHotWatch

Trying to speed up the F# development feedback loop.

FsHotWatch is a background daemon that watches your source files and aims to
keep the F# compiler warm, so saving a file re-checks just what changed and
hands the results to your tools (linters, analyzers, test runners) — instead of
each tool restarting the compiler from scratch every time.
<!-- sync:intro:end -->

> **Status: early alpha, and a lot of it is AI-written.** It runs the author's
> own daily F# work, but behavior and APIs shift between versions, rough edges
> are expected, and your mileage may vary. The goal is a faster F# loop — it's
> still finding its shape, so issues and PRs are very welcome.

## The problem

F# tools are slow because each one starts its own compiler from zero. A
15-project solution can take ~2 minutes to analyze. Every save restarts your
linter, your analyzer, and your test runner — all re-parsing and type-checking
the same hundreds of files again.

## How it works

FsHotWatch runs one compiler in the background and shares it with all your tools:

1. **You save a file** — FsHotWatch notices.
2. **It re-checks just that file** using the already-warm compiler — ideally milliseconds rather than minutes.
3. **Plugins get the results instantly** — your linter, analyzer, and test runner see the new check results without re-parsing.
4. **You query the results** — `fshw check` runs every plugin and reports what each one found.

Saves are debounced: if 10 files change at once (a formatter sweeping the repo,
say), FsHotWatch waits for things to settle and processes them in one batch.

A repository can say a rebase or checkout is not a save, with
`"afterVcsOperation": "waitForClient"` in `.fshw.json` (the default, `"checkUnasked"`,
checks it like a save). Then, when a batch arrives after a VCS operation moved the
checkout (this jj workspace's working-copy operation, or git `HEAD` and the branch it
names), a running daemon checks and tests nothing it rewrote on its own: it holds that
batch until the next `fshw check`, which checks it before it answers. `fshw status`
(and `fshw status --repository`) meanwhile says `vcs: tree changed by a VCS operation
(…); waiting for a client`, naming the operation. A save after the operation still
checks at once: a jj snapshot of your own edits is not an operation, and
neither is a jj command that writes no file (`jj describe`, `jj commit`). The cost: a
check that would have found the run already made pays for it instead.

## Quick start

```bash
# Install the CLI
dotnet tool install -g FsHotWatch.Cli

# The inner loop. Auto-starts the daemon the first time —
# no separate "start" step needed. Verbose by default.
fshw check

# Prefer one line per plugin?
fshw check --compact   # or -q

# Need the full suite, unfiltered? Confirm `check` told the truth.
fshw confirm
```

`fshw init` writes a starter `.fshw.json`; see [Configuration](#configuration).

## `check`, `confirm`, `verdict`

Three verbs, and the difference between them is the difference between a fast
answer and a trustworthy one.

**`fshw check` is the inner loop, and its green is a narrower claim.** It runs
every plugin (build, lint, analyze, test, format-check), but the *tests* are
**impact-filtered** — it runs the tests a heuristic selector *thinks* your change
can affect. A green means *"nothing you changed broke anything the selector chose
to look at"*, not *"the suite is green"*. That is a latency optimization, and it is
the right trade for the loop you run on every save.

**`fshw confirm` is the unfiltered verb.** It runs the same checks with the tests
**unfiltered**, and it *refuses to go green* unless they actually ran that way —
"nothing failed" is not a verdict if the run never produced the evidence
(exit `3`). Running it beside `check` is a **comparison**, and every disagreement
is a bug in one of them:

| What you see | What it means |
|---|---|
| Failed under `confirm`, never selected by `check` | **The selector MISSED a test.** An impact-analysis bug, not a test bug. |
| Passed under `confirm`, but `check` says red | **A stale ledger, a flake, or a test-isolation defect** — a test that only passes *with company*. Here `check` is the honest one. |

**`fshw verdict` reads the answer back**, from a file, without contacting the
daemon — see [Machine-readable state](#machine-readable-state-for-agents-and-ci).

**Which verb gates a merge is your project's policy, not fshw's.** These two verbs
produce different strengths of evidence and each says honestly which one it produced;
neither decides your workflow, and neither will tell you to switch verbs mid-gate.
Write the rule down where your team and your agents read it — a `CLAUDE.md`, a
`CONTRIBUTING.md`, a CI job — and fshw will not contradict it.

### What these verbs do *not* claim

This matters more than the feature list, so it is stated up front:

- **"The full suite" means every test project your `.fshw.json` knows about** — not
  every test project in your solution. A project that is in the solution but absent
  from `.fshw.json` is not run by `confirm`, and `confirm` does not claim otherwise.
- **Impact *selection* is still known-unsound.** `confirm` makes the merge verdict
  **unforgeable** — a green must be backed by an unfiltered run. It does **not** make
  the selector sound: `check` can still miss tests it should have picked. Those are
  two different claims and only the first one is fixed.
- **A warm cache makes `confirm` exit 3, not 0.** Re-run it on an *unchanged* tree and
  the test plugin replays its cached result rather than running; a replay is not
  evidence, so `confirm` refuses (exit 3) instead of greening. Clear the cache
  (`mise run cache-clear`) or change a file. It fails safe, but it is a rough edge.
- **The cache is in two places, and `rm -rf .fshw/cache` only empties one of them.**
  Verdicts that are a pure function of content — `format-check`, `lint`, `analyzers` —
  live in a box-wide store OUTSIDE the checkout, so a freshly created workspace starts
  warm instead of re-scanning a tree it already has an answer for. Everything that
  asserts something about *this* checkout (`build`, `test-prune`) stays under `.fshw/`.
  `mise run cache-clear` empties both. The shared store is at `$FSHW_CACHE_HOME`,
  else `$XDG_CACHE_HOME/fshw`, else `~/.cache/fshw`, namespaced per repository — the
  daemon logs the exact directory and its entry count on every start.

## Commands

| Command | What it does |
|---------|--------------|
| `fshw check` | **The inner loop.** Run every plugin and report findings; tests are impact-filtered. Auto-starts the daemon. Exits 0 (clean), 1 (failures), 2 (completeness unconfirmed). `--run-once` runs without a daemon; `-q`/`--compact` for one line per plugin. |
| `fshw confirm` | **The unfiltered verb.** Same checks, but the tests run unfiltered — and a green is refused unless they did. Exits 0/1/2 as `check`, plus **3** (unearned scope). `--run-once` for CI. On an unchanged tree it answers from the full-suite evidence already earned and runs nothing, saying `reused` with the run that earned it (agent envelope: `reused: {runId, producedAt}`); `--fresh` launches a new full-suite run instead. A daemon `confirm` had to start is stopped before it returns (`--keep-daemon` keeps it); one that was already running is left alone. |
| `fshw verdict` | Read `.fshw/verdict.json` and report whether it still applies to the tree on disk. Contacts no daemon, triggers no run. |
| `fshw insights` | Where the newest test run spent its wall clock: slowest classes, long pole, serial tail, budget headroom, regressions vs recent greens, load sensitivity. Reads `.fshw/test-runs/` only (`--runs-dir` for another checkout's). |
| `fshw runs` | One record per build, check and test run from `.fshw/runs.jsonl`: trigger, wall and queue time, time per phase, tests run and reused, each project's CPU and peak memory, and why a red was red. `--since 24h` or `--since 2026-11-29` narrows it; `--json` prints the records. See [`.fshw/runs.jsonl`](#fshwrunsjsonl--one-record-per-run). Never contacts the daemon. |
| `fshw analytics` | Flaky, slow and trust analytics over one or more outcome stores (`--store` repeats; read as a union) and the shadow ledgers: input sets recorded both green and red, tests recorded both passed and red on one tree and tool (from the per-test rows filed beside each test record and the daily test-row log, which outlives them; each finding names its store and source, its red and green name their machine, with rates per store and per machine), duration percentiles, reds later green on identical inputs, runs a lookup would have answered, shadow agreement by day. Never contacts the daemon; `--json` for one object. |
| `fshw audit` | The clean-recompute audit (ADR-059 §35): every record this repository's store shares a key with a from-scratch recompute (`--clean-home`) must say the same; a difference is a key that missed an input. Seeded sample per kind; exit 0 agree, 1 mismatch, 3 nothing compared. |
| `fshw explain <file>` | Why editing `<file>` selects the tests it selects: the classes a symbol-free edit to it runs, by project, the declared `alwaysClasses`, its symbols that pull in the most tests, and what that selection cost in the newest recorded runs (`--json` for a document). Reads the impact index and `.fshw/test-runs` only. |
| `fshw status [plugin]` | Show the daemon's current status (optionally for one plugin). Triggers nothing. |
| `fshw findings` | The warm daemon's analyzer findings, each with its code, as a versioned JSON answer (`--json`) about the tree on disk, or a refusal: stale (4), incomplete (2), no daemon (5). Starts nothing; `--wait` waits for the daemon to catch up. See the [CLI README](src/FsHotWatch.Cli/README.md#fshw-findings--the-warm-daemons-analyzer-findings-tied-to-the-tree). |
| `fshw findings` | The warm daemon's analyzer findings, each with its code, as a versioned JSON answer (`--json`) about the tree on disk — or a refusal: stale (4), incomplete (2), no daemon (5). Starts nothing; `--wait` waits for the daemon to catch up. See the [CLI README](src/FsHotWatch.Cli/README.md#fshw-findings--the-warm-daemons-analyzer-findings-tied-to-the-tree). |
| `fshw analyze` | Run only the configured analyzers on the tree on disk, with the analyzer set and warnings-as-errors of `check`: no build, no test, no daemon. Exits 0 (clean), 1 (each finding, with file, line and code), or another code when it could not finish. Refused beside a running daemon, whose findings `fshw findings` reads. |
| `fshw start` | Run the daemon in the foreground (Ctrl+C to stop). Optional — `check`/`status` start it for you. |
| `fshw stop` | Stop the running daemon. **Not a cache reset** — the task cache is on disk and survives it; see below. |
| `fshw format` | Format the code (Fantomas). |
| `fshw test-rerun` | Rerun tests for an xUnit v3 `--filter-class` / `--filter-trait` slice. A `*` may stand only at the start and the end of a filter; any other is refused, with exit 3, before anything is built or started. Add `--project <name>` (repeatable) to aim it at particular test projects — without it the filter is fanned out across every configured project, so a class living in one of them reports zero matches in all the others. |
| `fshw rerun <plugin>` | Force one plugin to re-run, clearing its cached state. |
| `fshw invalidate` | Clear every cached task result for this workspace without stopping its warm daemon. Intended for repository-side clean commands that remove `bin/` or `obj/`. |
| `fshw headroom` | Report memory headroom and every fshw daemon recorded here and under `.workspaces/`: live, stale (its pid is gone or was recycled) or unreadable. Report only: stops nothing, deletes nothing, contacts no daemon, always exits 0. |
| `fshw init` | Generate a starter `.fshw.json`. |
| `fshw config check` | Validate `.fshw.json` without starting the daemon. |

Add `-v` for debug logging or `-a` for agent-friendly, parseable output. Run
`fshw --help` for the full list, and see the
[CLI README](src/FsHotWatch.Cli/) for every verb and flag.

> **If a check looks stuck or a result looks stale, do not run `fshw stop`.** The task
> cache is on disk under `.fshw/` and survives a stop, a crash and a reboot, so a
> restart throws away the warm compiler and then serves you the same cached answer. The
> cache-reset primitive is **`fshw invalidate`**, which clears this workspace's task
> results and preserves the compiler process. The verb that cannot be served from cache is **`fshw confirm`**, which forces a real build and refuses to replay a cached
> verdict. If the cause is stale build *output*, `dotnet build` is the fix — and a copy
> MSBuild skipped on equal timestamps needs `dotnet build --no-incremental`.

## Machine-readable state (for agents and CI)

**Don't parse the CLI's output.** It is a progress display written for a human and
it will change. Every `check` and `confirm` publishes its result as a file:

```bash
fshw verdict          # stdout: a JSON envelope; exit code: the answer
# 0 green · 1 red · 2 incomplete · 3 unearned scope · 4 STALE · 5 no verdict · 6 IN FLIGHT
#   (`check` adds 7 — the run finished and its result never reached the CLI)
```

`.fshw/verdict.json` is written atomically at the end of every run — **including**
the ones that fail, time out, or lose the daemon mid-run, which are exactly the
moments the human output is least sufficient. It is content-addressed to **the tree
it verified** *and* **the binary that verified it**, so a green from a different tree
(or from an older, buggier `fshw`) can never be mistaken for a current one. Reading
it opens no socket and starts nothing, so *asking cannot perturb the answer*.

It is also content-addressed to **the run that is happening**. The file is stamped
only at completion, so mid-run it still holds the PREVIOUS run's result — over an
unchanged tree that parses, matches, and reads green. A read taken while a run is in
flight over the tree it describes reports **exit 6** and `"inFlight": true`, never that
green. 6 rather than 4 because the fix differs: 4 means "the code moved, re-run", 6
means "the answer is being computed, wait".

This — not the progress display — is the surface agents and CI should read. Full
schema, exit codes, and the tree-hash recipe: [CLI
README](src/FsHotWatch.Cli/README.md#machine-readable-state-for-agents-and-ci),
[ADR-013](docs/adr-013-the-verdict-is-a-file-content-addressed-to-its-tree.md),
[ADR-019](docs/adr-019-a-verdict-is-current-only-when-no-other-run-is-in-flight.md) and
[ADR-021](docs/adr-021-a-green-is-relative-to-a-full-suite-baseline.md) (a green names
the full-suite run the tests it skipped were last executed in).

### Agent mode — one line out, nothing on stderr

With `--agent`, `FS_HOT_WATCH_AGENT=1` or `"agent": true` in `.fshw.json`, `check`,
`confirm`, `verdict`, `status`, `scan`, `format`, `rerun`, `test-rerun`, `stop`,
`invalidate`, `config` and `coverage` print **one compact JSON line** on stdout and
**nothing on stderr**. What they would have shown a person is written to
`.fshw/agent-output.log`, and the line names that file. `start`, `init`, `dead-code`, `explain`
and `completions` are not affected.

```json
{"fshw":"fshw-agent-v1","command":"check","exit":1,"outcome":"red",
 "scope":{"kind":"filtered","ran":1,"total":6},
 "reasons":["lint: fail — 1 error","lint src/A.fs: unused open"],
 "verdict":".fshw/verdict.json","output":".fshw/agent-output.log"}
```

(Shown wrapped; the real envelope is one line.) `outcome` is the verdict's (`green`
`red` `incomplete` `model-unavailable` `stale` `in-flight` `no-verdict`). It falls back
to the exit code's meaning when no verdict of this run is on disk. A green from an
impact-filtered run carries a `caveat` saying how many test projects ran. `reasons` lists
the failing plugins and red causes, at most `MaxRedCauses`. The count of the rest is in
`reasonsOmitted`. A failing exit that no verdict explains takes its reasons from the last
lines of the transcript, marked `"reasonsFrom":"output"`. Verbs that answer with no
verdict carry their own cleaned output in `lines`, at most 40. When the daemon before the
command stopped itself over a wedged plugin, `lastWedge` holds its recovery message: the
plugin, how long it made no progress and what it waited on. The full contract is in
`src/FsHotWatch.Cli/AgentEnvelope.fs`. `--no-agent` gives the human output back.

### `.fshw/runs.jsonl` — one record per run

Every build, check and test run appends one JSON line (schema `fshw-run-v1`) to
`<repoRoot>/.fshw/runs.jsonl`. `fshw runs` prints them as a table with a summary;
`fshw runs --since 24h` (or `--since 2026-11-29`) narrows it, and `--json` prints the lines
themselves.

| Field | What it says |
|---|---|
| `kind` | `finished`, or `killed` for a run whose process died without answering |
| `runId`, `workspace`, `host`, `command` | the invocation id, the checkout, the machine it ran on, the verb (`check`, `confirm`, `scan`, or the plugin of an edit run) |
| `trigger` | `edit`, `check`, `gate`, `land`, `cold-start` or `forced-scan`; a caller names its own with `FSHW_RUN_TRIGGER` (any of these but `cold-start`) |
| `startCause` | on a `cold-start` record only: why the daemon started, as `kind`: `first-start` (no daemon ever ran here), `idle-exit` (idle for its full window), `memory-pressure-idle-exit` (memory pressure shortened the window it exited on; beside it `fullWindowMin`, `windowMin` and `forwardMs`, how far the exit came forward), `crash-or-kill` (the daemon before left no reason), `config-change`, `binary-change`, `stop-requested` (with `requestedBy`: `Shutdown` for `fshw stop`, `ReleaseIfSole` for a one-shot verb such as `test-rerun` stopping the daemon it started, `in-process`; absent in a record from an older fshw), `signal` (with its `signal`), `wedged`, `root-vanished`, `cancelled`, `no-daemon` (a one-shot run), or `unrecorded` (a daemon from before the cause was recorded). The daemon reads it from `.fshw/daemon-lifecycle.json`, which each daemon marks `running` as it starts and `left` with its reason as it stops |
| `startedAt`, `endedAt`, `wallMs` | the run's wall clock |
| `queue.beforeRunMs`, `queue.callerMs` | time waiting to start: the run-level `beforeRun` hook (where a consumer takes its gate slot), and what the caller reports it waited before starting fshw (`FSHW_QUEUE_WAIT_MS`, e.g. a heavy-run admission; `null` when it did not say) |
| `phases[]` | time per phase scope (`plugin.build`, `plugin.test-prune`, `plugin.analyzers`, `plugin.lint`, `daemon.scan`, `run.beforeRun`, ...), each the union of its intervals |
| `projects[]` | each launched test project: wall time, CPU time and peak resident size of its process tree, and its result, from its `.profile.jsonl` |
| `tests` | the scope (`full`, `impact-filtered` with projects ran of total, `no-tests`), tests executed, suites executed, suites reused from filed evidence (the test cache's hits) |
| `filesChanged` | the changed files that started the test selection |
| `outcome` | `green`, `red` with the failing `phase` and its `class` (`compile-error`, `test-failure`, `timeout`, `oom` for a host killed with exit 137, `hook-failure`, `checker-fault`, `unclassified`), `incomplete`, `model-unavailable`, `signalled` with the exit code, or `errored` |

Who writes what:

- **`check` and `confirm`** write their record when they end, from the verdict they
  published, before releasing their in-flight claim. A signal or an exception ends the run
  through the same finalizer, so its record says so.
- **A killed run** (SIGKILL, an OOM kill, power loss) never reaches its finalizer. Its claim
  in `.fshw/in-flight/` survives it, and the next `check` or `confirm` appends a `killed`
  record for it, once.
- **The daemon** records each full scan (`cold-start` for its first, `forced-scan` after),
  and each `build` or `test-prune` run that an edit started while no check held a claim. A
  run a check waited on is in that check's record and is not recorded twice.
  Analysing a checked file, or answering it from cache, is not a run and leaves no record.
- **`confirm` answering from an earlier full-suite green** runs nothing and writes no
  record.

The file is measurement: nothing reads it to decide a run, a failed append is logged and
never fails the run, and a half-written last line (a writer killed mid-append) is skipped
by readers. Each record costs one append of about 1 KB.

### `.fshw/heartbeat` — is this daemon still *working*?

`.fshw/daemon.pid` answers "is a daemon resident?", which is the wrong question: a
daemon can be alive and wedged. `.fshw/heartbeat` answers the right one.

| | |
|---|---|
| **Path** | `<repoRoot>/.fshw/heartbeat` |
| **Format** | Unix epoch **seconds**, decimal ASCII, **no trailing newline** (same shape as `daemon.pid`) |
| **Cadence** | rewritten every **15 s** while a run is in progress |
| **Only while running** | an **idle daemon never beats** |
| **Never deleted** | between runs the file holds the *previous* run's timestamp |
| **Absence / unparseable** | **UNKNOWN — never "stale"** |

The beat is driven by whether work is *in flight*, not by log output, so a test
phase that runs for ten minutes in silence keeps beating throughout. Writes are
atomic, so a concurrent reader sees either the previous beat or this one — never a
torn or empty file.

Two rules for consumers:

- **Treat 15 s as the _floor_ of a staleness threshold, never the threshold
  itself.** A beat can be late on a saturated box or a slow disk.
- **A missing or unreadable heartbeat means UNKNOWN — fall back to your own
  timeout.** Do not read it as "dead". Erring toward "still alive" costs a slow
  reclaim; erring toward "dead" lets two heavy runs run concurrently, which is
  worse. The file is never deleted precisely because a stale timestamp is a
  stronger, more actionable signal than absence.

Like `daemon.pid`, this is a fact fshw publishes about itself with no opinion about
who reads it or why.

## Packages

FsHotWatch is split into small packages so you install only what you need:

| Package | What it does |
|---------|-------------|
| [`FsHotWatch`](src/FsHotWatch/) | Core library — the daemon, file watcher, plugin system, IPC |
| [`FsHotWatch.Cli`](src/FsHotWatch.Cli/) | CLI tool — `fshw check`, `start`, `stop`, `status`, … |
| [`FsHotWatch.TestPrune`](src/FsHotWatch.TestPrune/) | Plugin: figures out which tests to run when code changes |
| [`FsHotWatch.Analyzers`](src/FsHotWatch.Analyzers/) | Plugin: runs F# analyzers (like [G-Research](https://github.com/G-Research/fsharp-analyzers) or your own) |
| [`FsHotWatch.Lint`](src/FsHotWatch.Lint/) | Plugin: runs FSharpLint using the warm compiler's results |
| [`FsHotWatch.Fantomas`](src/FsHotWatch.Fantomas/) | Plugin: checks if your files are formatted with Fantomas |
| [`FsHotWatch.Build`](src/FsHotWatch.Build/) | Plugin: runs `dotnet build` and emits BuildCompleted events |
| [`FsHotWatch.FileCommand`](src/FsHotWatch.FileCommand/) | Plugin: runs custom commands when specific files change |
| [`FsHotWatch.Coverage`](src/FsHotWatch.Coverage/) | Plugin: checks per-file line/branch coverage thresholds after each test run |

The test-impact engine the `FsHotWatch.TestPrune` plugin runs on, [TestPrune](docs/testprune/README.md)
(`TestPrune.Core`, `TestPrune.Falco`, `TestPrune.Sql`, `TestPrune.SqlHydra`, `TestPrune.Trace`, the
`test-prune` CLI), lives in this repository too, with its history: it moved here from
michaelglass/TestPrune on 2026-10-30. See [docs/testprune/DEVELOPMENT.md](docs/testprune/DEVELOPMENT.md).

## Configuration

Run `fshw init` to scaffold a `.fshw.json` in your repo root, or write one by
hand. Every field is optional — sensible defaults apply when omitted.

```json
{
  "build": {
    "command": "dotnet",
    "args": "build"
  },
  "format": true,
  "lint": true,
  "cache": "memory",
  "tests": {
    "beforeRun": "dotnet build",
    "dependsOn": ["src/MyApp/Database/Migrations/**"],
    "projects": [
      {
        "project": "MyProject.Tests",
        "command": "dotnet",
        "args": "run --project tests/MyProject.Tests --no-build --",
        "filterTemplate": "--filter-class {classes}",
        "classJoin": " ",
        "group": "unit",
        "coverage": {
          "enabled": false,
          "collectForImpact": true
        }
      }
    ],
    "excluded": [
      {
        "project": "tests/MyProject.IntegrationTests",
        "reason": "end-to-end; run by `make integration` and by CI's solution-wide dotnet test"
      }
    ]
  },
  "analyzers": {
    "paths": ["analyzers/"]
  },
  "fileCommands": [
    {
      "pattern": "*.fsx",
      "command": "dotnet",
      "args": "fsi --typecheck-only"
    }
  ],
  "preprocessors": [
    {
      "name": "dbtypes-sync",
      "command": "dotnet",
      "args": "fsi build.fsx dbtypes-sync",
      "triggers": ["*.sql"],
      "writes": ["src/App/Database/DbTypes.fs"]
    }
  ],
  "coverage": {
    "configPath": "coverage-ratchet.json",
    "searchDir": "coverage"
  }
}
```

### Reference

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `build` | `object \| bool` | `{"command": "dotnet", "args": "build"}` | Build command. `false` disables. |
| `timeoutSec` | `number \| false` | `1200` | Default bound (seconds) on every build, test project, file command and preprocessor run; a per-entry `timeoutSec` overrides it. `0` or `false` disables it. See [Memory & tuning](docs/memory-and-tuning.md#per-task-timeouts). |
| `format` | `bool` | `true` | Enable Fantomas format-on-save preprocessor. A file it has to rewrite during the scan `check` forces fails the check ([Preprocessors](#preprocessors)). |
| `lint` | `bool` | `true` | Enable FSharpLint plugin. Uses `fsharplint.json` if found. |
| `cache` | `string \| bool \| object` | none | Check-result cache: `"none"`/`false`, `"memory"`/`true`, or `{ "maxEntries", "scope", "include", "exclude", "referencesKey" }` (`scope`: `"all"` or `"default-workspace"`; `referencesKey`: `"off"`, the default, or `"shadow"`, which verifies the references key against every cold check and records it in `scan-metrics.jsonl`, never serving from it). The removed `"file"`/`"jj"` backends fail the load. Overridden per daemon by `FSHW_CHECK_CACHE`; see [Memory & tuning](docs/memory-and-tuning.md#one-workspaces-check-result-cache-fshw_check_cache). |
| `tests` | `object` | — | Test runner config. See below. |
| `coverage` | `object` | — | Coverage threshold checking. |
| `analyzers` | `object` | — | F# Analyzers SDK integration: `paths` (analyzer bin directories), `failOnSeverity`, `bootstrapHints`, and `scope` — `{ "<path>": { "include": [globs] } }` or `{ "exclude": [globs] }` — which files one path's analyzers run on (gitignore-style globs, repository-relative; a path with no scope runs on every file). Use `scope` when one repository hosts code written to different analyzer sets. |
| `fileCommands` | `array` | `[]` | Custom commands triggered by file patterns. |
| `preprocessors` | `array` | `[]` | Commands that rewrite files in place **before** the build and the checks see them. See [Preprocessors](#preprocessors). |
| `exclude` | `string[]` | `[]` | Gitignore-style globs (repo-root-relative) for paths to skip entirely — watching, building, checking. (`obj/` + `bin/` are always skipped, independent of this.) |
| `beforeRun` | `string \| false` | — | Shell command run **once** at the very start of a `check`/`confirm` run, before the daemon is contacted. Fail-closed preflight. See [Run-level hooks](#run-level-hooks). |
| `afterRun` | `string \| false` | — | Shell command run **once** at the end of the run, as a `finally`. Best-effort — never changes the verdict. See [Run-level hooks](#run-level-hooks). |
| `runHookTimeoutSec` | `number \| false` | — | Timeout bounding **each** run-level hook. See [Run-level hooks](#run-level-hooks). |
| `runHookCommands` | `string[]` | `["check","confirm"]` | Which verbs the run-level hooks bracket. See [Run-level hooks](#run-level-hooks). |
| `verdictInputs` | `object` | — | The files that decide what a check concludes but that no walk of `src/`+`tests/` would find — your coverage floors, your analyzer rules, your baselines. Folded into the verdict's tree hash, so editing one stops a prior green from applying. See [What decides the verdict is what is hashed](#what-decides-the-verdict-is-what-is-hashed). |
| `repositoryHost` | `bool` | `false` | Serve this worktree from the repository host: one process for every opted-in worktree of the repository. Opt-in and experimental. See [Repository host](#repository-host-opt-in). |
| `agent` | `bool` | `false` | Render every command's output for an agent, as `--agent` does, with no flag or env var. Travels with the repo, so it applies whoever started `fshw` and from wherever. A value other than `true` / `false` / `null` fails the load. Precedence: `--agent` / `--no-agent` > `FS_HOT_WATCH_AGENT` / `FS_HOT_WATCH_NO_AGENT` > this key > off; an explicit `--compact` also gets the human render. |
| `includeOutsideRepo` | `bool` | `false` | Report on compile items that resolve **outside** the repo root — e.g. NuGet-injected `_content` source (xunit's `DefaultRunnerReporters.fs`), or files above/beside the repo. Default `false`: the report-producing plugins (analyzers, lint) skip such third-party source — it's compiled into your project, but not yours to lint, and a latent analyzer-crash surface. Set `true` to lint them anyway. |

For memory/idle-exit, FSEvents latency, and per-task timeout keys, see
[Memory & tuning](docs/memory-and-tuning.md).

**`build` fields:**

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `command` | `string` | `"dotnet"` | Build command. |
| `args` | `string` | `"build"` | Arguments to the build command. |
| `buildTemplate` | `string` | — | Template for incremental builds, run once per root project: of the non-test projects affected by the change, each one that no other affected non-test project depends on. `{project}` is replaced with that root's path. Test projects are never built by the template; when the change reaches no non-test project, the `command`/`args` build runs instead. |
| `timeoutSec` | `number` | global `timeoutSec` | Bound on one build. Resolution: this → the top-level `timeoutSec` → the built-in 1200s default. An overrunning build reports the targets still running, what it killed and what survived. See [Memory & tuning](docs/memory-and-tuning.md#per-task-timeouts). |

**`tests` fields:**

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `beforeRun` | `string` | — | Command to run before each test run (e.g. `"dotnet build"`). |
| `dependsOn` | `string[]` | `[]` | Repo-root-relative globs (`*`, `?`, `**`) naming **external** test inputs the symbol-diff can't see — DB migrations, generated files, schemas. Their content hash salts the test cache key, so editing a matched file forces a real test re-run even when no test source changed. |
| `coverageDir` | `string` | `"coverage"` | Directory (repo-root-relative) for per-project Cobertura artifacts. |
| `extensions` | `array` | `[]` | Explicit TestPrune attribution extensions. `sql` discovers `ReadsFrom`/`WritesTo` attributes; `sql-hydra` maps generated SqlHydra table types and query operations; `named-dispatch` links tests to handlers they reach by a string name. |
| `selection` | `object` | — | Which dependency edges impact selection follows. Absent means every edge, which is the default and unchanged behaviour. `testScopedSources`: edge sources the walk does not follow; the accepted names are `"sql"` and `"sql-hydra"`. See [Test-scoped edge sources](#test-scoped-edge-sources). |
| `projects` | `array` | `[]` | List of test project configurations. |
| `excluded` | `array` | `[]` | Solution test projects the gate deliberately does **not** run, each with the reason it does not. The only sanctioned way for a test project in the solution to be outside the scope — see [The scope must cover the solution](#the-scope-must-cover-the-solution). |
| `maxParallelProjects` | `number` | — | At most this many test groups run at once. Absent means every group at once, the default and unchanged behaviour. A group's projects always run one after another, so this is also the most test hosts in flight. Queued groups start longest expected wall first: a group's expectation is the sum of its projects' longest walls in the retained CTRF reports (`.fshw/test-runs/`) of runs that ran tests, and a group with any project lacking that history goes first, in configured order. A group still queued when the run is cancelled never starts. With one group per project, this caps concurrent projects without hand-balancing groups. Anything but a whole number of at least 1 is a config error naming the field. |
| `restartFromBoxBaseline` | `boolean` | `false` | Experimental (AUTOMATION-1793). When a launch has no session baseline and this checkout has no full pass of its own to diff from (a land checks out a new merge every time), restart from the box's retained green baseline instead: of the newest 10 trees any checkout passed in full whose baseline this analyser build can read, the one whose pass vouches for the most projects now, and of those the one whose manifest differs least from the working files (fewest non-source differences, then fewest differences, then the newest; files git ignores are not counted). A tree whose analyses do not all resolve is passed over for the next, and the daemon log's `box-baseline: chose tree` line names each one passed over and why. Every analysable file's analysis at that tree is read from the box-wide analysis records its `test-baseline` pins and written into this checkout's impact index exactly as a live analysis would be; the index is sealed at that tree, and the launch diffs it to the working tree as a daemon that had passed it would. That tree's full pass then counts as this checkout's full-suite baseline, and as whole-project evidence for each project whose full pass there is still the newest at its K_P, with no newer fail at that K_P or at its current one, and whose K_P moved since only in the tree's file contents (a project whose toolchain, options, packages, test configuration, declared reads, environment or scope moved runs whole). A project whose K_P is computed from any file the tree's manifest does not name (other than a known input, such as `.config/dotnet-tools.json`, unchanged since that tree) runs whole. So does a project that had no K_P at that tree, such as one outside the discovery roots. A ledger entry adopted this way is marked as the box's, and with the option off it is ignored. Idle-exit is told: a restart that would rebuild from a retained tree reports it as predicted, with the tree and how far it is. No tree whose files all resolve, any failure while rebuilding, or a file already checked this session is no baseline: the launch is today's. `false` is exactly the behaviour before the option. Anything but a boolean is a config error. |
| `runOn` | `string` | `"change"` | When a daemon launches the test runs its builds leave owed. `"change"`: every build launches its run. `"request"`: none does until a command asks — `check` (its owed run, selected as usual), `confirm` (the full suite) or `test-rerun` (what it names) — and once that run has executed, the daemon holds again. A build still records what it leaves owed, so nothing is skipped, only deferred; a held run reads as nothing verified, never as green. For daemons in pooled or shared workspaces, where an unasked run — a cold daemon widening its first run to every project to earn a baseline, say — competes with the work that was asked for. `--run-once` sessions always launch. Any other value is a config error. The environment variable `FSHW_TESTS_RUN_ON` (`"change"` or `"request"`), read when the daemon starts, overrides this for that one daemon, so whatever starts a pooled checkout's daemons can make them hold while the shared `.fshw.json` keeps every other checkout's default. A daemon a CLI command starts or restarts inherits that command's environment. |
| `solution` | `string` | — | The solution the test scope is reconciled against. Only needed when the repo root holds more than one `*.slnx`/`*.sln`, or when the authority is not at the root. |
| `traces` | `object` | — | Opt-in per-test trace recording. Absent means off. `record`: `"off"`, `"full-runs"` (`confirm`/nightly) or `"every-run"`; `db` (default `".fshw/test-traces.db"`); `weaveTests`: `"sites"` (default) or `"full"`, how each test project's own assembly is woven (a project's `traces` object can override it; any other value is a config error); `fingerprintInputs` / `fingerprintEnv`: repo-relative files and environment variable names that key a trace's environment; `verifyTimeoutSec` (default `300`). `select`: `"off"` (default) or `"shadow"`: beside every run, from the traces, index and tree as they were at its launch, compute which tests the recorded traces would select (a test runs when it has no trace, its trace names a symbol or file input that changed, or its trace is incomplete; a changed symbol traces cannot verify (not probed, `inline`, a literal, run only by an unlinked type initializer, order-unstable) adds what the static walk from it reaches, and a changed file no trace input claims adds what the static file rules select; only the traces of the environment fingerprint predicted for the run, from its build output and runtime, are read), log one `trace-shadow:` line per traced project beside the static selection, and once both it and the run are done store the comparison and every failed test the trace selection left out (a verified-failure miss) in the shadow store; the static selection still runs, and no run waits for its shadow (one is computed at a time: a run launched meanwhile has none, and the log says so). `shadowDb`: where the shadow store is (absolute, or relative to the repository root); by default it is box-wide, `<shared cache>/cache/trace-shadow/<repository>/shadow.db`, shared by every checkout of the repository, so a measurement window spans checkouts (traces themselves stay in each checkout's `db`). `shadow` with `record` off, and any other value, is a config error. A run the policy records launches each project's woven copy from `bin/Traced/<tfm>/` (the configured command must be `dotnet run …`) and stores every test's trace after the run. A `test-rerun` waits for that only until shortly before its `--wait-sec` ends (30 s, or half of a shorter wait); traces not being written by then are logged as not recorded. A project tracing refuses runs untraced, and the refusal is stored and named in `fshw status test-prune`. A run that ran every project in full but that `full-runs` does not record (one `check` launched) stores and logs that as a refusal too, and `confirm` warns when the run its verdict graded recorded no traces. Tracing never changes a verdict or a selection. |

**Test attribution extensions:**

```json
"extensions": [
  { "type": "sql" },
  {
    "type": "sql-hydra",
    "generatedModulePrefix": "MyApp.Database.Generated"
  },
  { "type": "named-dispatch" }
]
```

`sql` constructs TestPrune's `AutoSqlExtension()` and needs no other fields.
`sql-hydra` constructs `SqlHydraExtension(prefix)`; its
`generatedModulePrefix` is the required, non-blank, fully qualified prefix
before the generated schema and table type. `sqlhydra` remains accepted as a
compatibility alias. `named-dispatch` constructs TestPrune's
`NamedDispatchExtension()` and needs no other fields: it couples a test to a
handler the test reaches only through a string name (a job runner, a message
topic, a command table). Declare the handler with
`[<DispatchedAs("job", "Purge")>]` and the dispatch shape with
`[<DispatchTemplate("job", "/admin/jobs/{action}/{name}")>]`, both matched by
attribute name; a test file containing a template match whose `{name}` is
registered on that channel is linked to the handler. Unknown kinds and
incomplete extension objects are configuration errors rather than silently
disabling attribution.

Every configured extension recomputes its complete edge set whenever the
index changes and replaces the edges it stored before. An extension that
throws keeps its previous edges and is reported as an error under
`<extension:NAME>` until it answers again, so a green is not issued over edges
that describe an older tree; meanwhile every test project runs in full.

**Test-scoped edge sources:**

```json
"selection": { "testScopedSources": ["sql", "sql-hydra"] }
```

By default the impact walk follows every edge in the index, so a changed SQL
writer selects every test that calls a reader of the same table. When each test
runs against its own database state (truncated and re-seeded per test or per
fixture), a test can observe a writer's rows only by running the writer itself.
`testScopedSources` names the edge sources whose coupling a test can observe that
way: the walk does not follow them, so a changed writer selects a test through a
reader only when the test also reaches the writer through calls, routes,
dispatch or a seeding fixture (TestPrune's `SqlCoupling.reachabilityGated`).
Covering-project debt is computed the same way.

Keep the default when tests share database state, for example rows another test
or a pre-built seed snapshot wrote: there the gated walk would skip tests that
can fail. `"sql"` is the `sql` extension's edges and `"sql-hydra"` the
`sql-hydra` extension's. Any other name, a non-array value, a non-string entry
or an unknown key under `selection` is a configuration error. An empty array is
the default. The index is the same under either policy, so changing this
setting needs no re-index.

**`tests.projects[].coverage` schema:**

| Shape/field | Type | Default | Description |
|-------------|------|---------|-------------|
| `coverage` | `bool \| object` | `true` | A boolean controls both collection and consumer-ratchet participation. Use the object form to separate them. |
| `coverage.enabled` | `bool` | `true` | Include this project's raw report in the shared consumer coverage snapshot. |
| `coverage.collectForImpact` | `bool` | value of `enabled` | Retain source-file → test-project runtime evidence for impact selection. `{ "enabled": false, "collectForImpact": true }` is the integration-test adoption shape. |
| `coverage.argsTemplate` | `string` | MTP Cobertura template | Runner arguments containing the required `{output}` placeholder. `{repoRoot}` is replaced with the absolute repository root (no trailing separator), so a file the runner reads can be named absolutely without a machine-specific path: `--coverage-settings "{repoRoot}/.coverage-settings.xml"`. Microsoft.Testing.Platform 2.5 coverage hosts cannot resolve a relative `--coverage-settings` path. |
| `runtimeSelection` | `"runtime" \| "runtime/record-static" \| "static/log-runtime"` | `"runtime"` | Per test project, beside `coverage`: who decides what runs for the files its runtime coverage reached, and what is recorded (ADR-070). `"runtime"`: a changed file this project's runtime coverage reached runs the whole project, owed until a run of it passes. `"runtime/record-static"`: exactly `"runtime"` for what runs, what is owed and the verdict, and every completed impact run files one record (one JSON line in `<shared cache>/cache/selection-record/<repository namespace>/records.jsonl`, plus a `selection-record: {...}` info line) of the set static selection alone would have run, the set that ran, every run test's outcome and a judgement (`static-ran-everything`, `outcomes-unknown`, `green`, `caught-by-static`, `missed-by-static`). `"static/log-runtime"`: coverage is still collected for impact and that selection is still computed, but it is only logged, never run or owed; every impact launch logs one `runtime-selection shadow: {json}` line (the static selection, the projects and files runtime coverage would add, `beyondStatic`, counts, and the launch tree) so a later full run over the same tree can be joined to it. A static/log-runtime run is never mistaken for a full suite. `"decide"` and `"shadow"` are the old spellings of `"runtime"` and `"static/log-runtime"`, accepted for one release. The two non-default values are refused on a project that collects no coverage for impact. |

Only a full project run replaces its runtime file map. A filtered run adds
positive evidence. Missing complete evidence, or a complete baseline older than
seven days, widens to the entire configured project with an explicit diagnostic.

**`tests.excluded[]` fields:**

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `project` | `string` | — | The project, by repo-relative directory (`tests/App.Tests`), by `.fsproj` path, or by bare name (`App.Tests`). |
| `reason` | `string` | — | Why it is not run. **Required and non-blank** — an exclusion without a written reason is refused. |

An exclusion also bounds TestPrune's verification debt. A changed symbol waits for a green
run of every test project that covers it, except an unconfigured project declared here with
a reason. A covering project that is neither configured nor declared keeps the symbol owed,
and `check` stays red naming that project. The declaration must resolve to exactly one
discovered project file; an ambiguous alias or a file-name collision is refused.

### What decides the verdict is what is hashed

A verdict is content-addressed to the tree it verified: read `verdict.json`, and if
its `treeHash` is not the hash of the tree on disk, **the verdict does not apply**.
That guarantee is only as wide as the set of files being hashed.

The rule the set is derived from, stated so the next addition is derived rather than
remembered:

> **A file belongs in the tree hash iff changing it can change what a check
> concludes.**

fshw applies that rule itself for the files it can know about — everything under
`src/` and `tests/`, its own `.fshw.json`, and the root-level toolchain and
dependency files (`Directory.Build.props`, `Directory.Build.targets`,
`Directory.Packages.props`, `global.json`, `nuget.config`, `paket.lock`,
`paket.dependencies`). Flip `TreatWarningsAsErrors` off and every prior green stops
applying, with no configuration needed.

It also hashes every file a test declares with `[<DependsOnFile>]` or `[<DependsOnGlob>]`
([Declarative dependencies](docs/testprune/README.md#declarative-dependencies)), wherever in
the repository it lives. A declaration that matches no file is hashed as absent, so the hash
moves when the file appears.

It cannot know the rest. fshw has no way to tell that `coverage-counts.json` holds
your floors, or that `probe-collapse-baseline.json` is the census a finding is
measured against. **You name those**, each with a `why` a reviewer can check:

```json
{
  "verdictInputs": {
    "hashed": [
      { "path": "coverage-counts.json",
        "why": "lower a floor and a verdict earned under the higher one must stop applying" },
      { "path": "analyzers/**/*.fs",
        "why": "these ARE the house rules the analyze plugin enforces" },
      { "path": "analyzers/Rules/bin/Debug/net10.0/Rules.dll",
        "why": "the assembly the analyze plugin actually loads" }
    ],
    "notInputs": [
      { "path": "CHANGELOG.md",
        "reason": "prose about work that was already gated; re-gating on it buys nothing" }
    ]
  }
}
```

| Field | Type | Description |
|-------|------|-------------|
| `hashed[].path` | `string` | Repo-relative file, directory (taken whole), or gitignore-style glob. **Required.** |
| `hashed[].why` | `string` | How changing it can change an answer. **Required and non-blank.** |
| `notInputs[].path` | `string` | Repo-relative path deliberately left out of the hash. **Required.** |
| `notInputs[].reason` | `string` | Why changing it cannot change an answer. **Required and non-blank.** |

**A declaration is never silently skipped** — that silence was the defect this
feature exists to end:

- A declaration fshw cannot honour as written — no `path`, no stated reason, the
  same path declared twice, a path declared as both an input and a not-an-input, a
  path outside the repo — is a **hard config error**. The daemon refuses to start.
- A declaration that matches **no file** is hashed as *absent* under its own entry,
  never as nothing. A typo cannot quietly restore the old behaviour, the hash moves
  when the file appears, and `fshw` warns at load. `verdict.json` records
  `treeAbsentDeclarationCount` so you can see it in the artifact.
- `verdict.json` records `treeDeclaredCount`: how many files your declarations
  actually contributed. A repo that declares twenty-nine inputs and reads back `0`
  has been told.

A declared path is **not** filtered by `exclude`, nor by the implicit `bin/`+`obj/`
skip. Those decide where the walk goes *looking*; a declaration is an explicit
statement that this file decides an answer, and the specific statement wins over the
general one. It is what makes the analyzer assembly a check actually loads
declarable at all.

`notInputs` never **removes** anything from the hash. It records a decision so that
"not hashed" is reviewable rather than an omission nobody noticed. A config key that
could delete files from the tree hash would be a supported, one-line way to weaken
the gate — with a `reason` field to make it look considered.

### The scope must cover the solution

`confirm` reports its scope as `{"kind":"full","ranProjects":N,"totalProjects":N}`.
Both numbers count `tests.projects`, so on its own "full" would mean *every suite the
config named* — never *every suite in the solution*. A test project sitting in the
solution and in no gated list would not be reported as UNRUN; it would simply be
absent, and absent is indistinguishable from passing.

So every config load reconciles `tests.projects` with the solution at the repo root,
and **refuses to load** (exit `2`, `config error:`) when they disagree:

- a solution test project that is neither gated nor excluded;
- an exclusion with no `reason`, or naming a project the solution does not contain;
- a project listed in **both** `tests.projects` and `tests.excluded`;
- a gated project the solution does not contain;
- more than one solution file at the repo root with no `tests.solution` to pick one.

A test project is one that declares a **test runner** — `UseMicrosoftTestingPlatformRunner`,
`IsTestProject`, `TestingPlatformDotnetTestSupport`, or a reference to
`Microsoft.NET.Test.Sdk` / `Microsoft.Testing.Platform` / `xunit.v3.mtp-v2` /
`xunit.runner.visualstudio` / `NUnit3TestAdapter` / `MSTest.TestAdapter`. A library that
merely references a test framework is not one. A project you gate is one whether or not
that list recognises it.

A declared, reasoned exclusion is fine — the silence is the bug. Every exclusion is
logged on the green path and recorded in `.fshw/verdict.json` under `scope.excluded`,
so a consumer reading `"kind": "full"` can see the gap rather than infer completeness
from a count.

An exclusion is not a mode switch: fshw has no project that runs under `confirm` but not
`check`, and anything in `tests.projects` runs in both. A suite that should gate a merge
but stay out of the inner loop — slow, wall-clock-sensitive end-to-end tests — is
excluded with a reason that says where it does run, and your full verification runs it
after `confirm`. This repository does that with its own integration suite: `mise run ci`
is `confirm --run-once` followed by that suite, and CI runs the same command in its own
job.

A repo with **no** solution file has no declared universe to be complete against, and
nothing is reconciled: the full-suite claim is complete *relative to the solution*, and
with no solution there is no such claim. A repo that configures no test projects is left
alone entirely — it makes no full-suite claim, and `confirm` already refuses to build a
merge verdict without one.

**`tests.projects[]` fields:**

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `project` | `string` | `"unknown"` | Project name (used for filtering and display). |
| `command` | `string` | `"dotnet"` | Test runner command. |
| `args` | `string` | `"test --project <project>"` | Arguments to the test runner. |
| `group` | `string` | `"default"` | Group name. Projects sharing a group run one after another, in list order; groups run in parallel, at most `tests.maxParallelProjects` at a time when that is set. |
| `environment` | `object` | `{}` | Extra environment variables as `"KEY": "VALUE"` pairs. |
| `filterTemplate` | `string` | — | Template for class-based filtering. `{classes}` is replaced with affected test class names. |
| `classJoin` | `string` | `" "` | Separator for joining class names in the filter. |
| `alwaysClasses` | `string[]` | `[]` | Test classes every impact-filtered run of this project includes, whatever changed: tests that read the source tree as data (a guard that scans every source file, a census of test attributes), which no symbol edge leads to. Added to every filtered selection; a project already running in full is not narrowed. An edit whose every changed symbol has no covering test, or an edit no symbol diff sees (a comment) to compiled files no test covers, runs only these classes. Anything but an array of non-blank strings is a config error. |
| `checkSkipClasses` | `string[]` | — | Test classes a `check` leaves out of this project when it runs the project whole only for a widening `checkSkipOn` lists — for expensive classes (real repositories, real processes) the change cannot reach. The project then runs through `excludeFilterTemplate`. A class the change selects (a covered symbol, a quarantined red, an always-class) still runs, and `confirm` always runs every class. The run is filtered: never a whole-project run, never a full-suite scope or baseline, never published as evidence. `check` prints `SKIPPED  checkSkipClasses: …`, and the verdict scope's `selectedBy` entry carries `skippedClasses`. Requires `excludeFilterTemplate`; anything but a non-empty array of non-blank strings is a config error. |
| `checkSkipOn` | `string[]` | `["no-session-baseline", "runtime-coverage-debt"]` | The widenings that may leave `checkSkipClasses` out: `no-session-baseline` (the daemon session's first run), `runtime-coverage-debt` (runtime coverage attributes a changed file to the project), `dependency-fanout` (a referenced project's dependency fingerprint changed; off by default, because a binary change reaches every seam). A project run whole for any other reason as well (a dependency fanout not listed, an evidence gap, a project-level red, a hole in the impact graph, an unreadable ledger, a missing full-suite baseline) runs every class. Unknown tokens and an empty list are config errors. |
| `excludeFilterTemplate` | `string` | — | Template for leaving `checkSkipClasses` out. `{classes}` is replaced with the skipped class names, quoted and joined with `classJoin`. xUnit v3: `"--filter-not-class {classes}"` (`"-- --filter-not-class {classes}"` behind `dotnet run`). Must contain `{classes}`. |
| `starvation` | `object` | — | What a timeout means for this project. `{ "onTimeout": "rerun-alone" }` declares that a timeout under measured CPU starvation is re-run; optional `classes` (`string[]`, default all — a nested `Outer+Inner` type counts as `Outer`), `loadPerCore` (default `2.0`), `share` (default `0.5`) and `timeoutMessages` (`string[]` of regular expressions, default none: a failed CTRF row whose `message` matches one is a timeout too, for a runner that reports its own timeout as a failure, such as Playwright's `"Timeout \\d+ms exceeded"`; ADR-064). While the project runs, fshw samples the 1-minute load average every 5 s. When its result is a timeout — the project's `timeoutSec`, or a CTRF report whose EVERY failed row is a per-test timeout (`Xunit.Sdk.TestTimeoutException`, or a declared `timeoutMessages` match) in a declared class — and at least `share` of the samples were at or above `loadPerCore` × the core count, the project is re-run ONCE, alone, after every other project of the run has finished, and the re-run's result is the one reported. An assertion failure is never re-run. The first attempt's report, log and timeout marker move to `starved-attempt/` in the run directory, `<Project>.starved.json` records both attempts and their load, and the verdict's suite carries `starvedRerun` ("starved, then passed alone", or "still red"). A green earned this way is not published as [test evidence](#test-evidence-across-checkouts). No load average (Windows) means nothing qualifies. Absent: every timeout is reported as it is. Anything else is a config error. `{ "onTimeout": "rerun-tests" }` declares the other behaviour (ADR-085), which takes only `timeoutMessages`: when EVERY failed row of the project's CTRF report is such a timeout, whatever the load, exactly those tests run once more, by themselves (xUnit's `--filter-method`), after every other project of the run has finished. The project is green only when each of them passes there. Its report, scope and coverage stay the first attempt's, with those tests' rows replaced and the re-run's coverage added; `timeout-rerun/` in the run directory holds what the re-run wrote. `<Project>.timeout-rerun.json`, and the verdict's suite as `timeoutRerun`, name each test with both durations (`firstMs`, `secondMs`) and the load during the first attempt; `fshw flaky-tests` counts both attempts. A project killed at its own `timeoutSec` names no test and stays red. |
| `nameHungTests` | `bool` | `false` | Ask xUnit to report tests running long, so a host killed at its timeout names the test it was running (`running` lines in its `.profile.jsonl`, `runningAtKill` in `fshw insights` and the verdict). With CTRF report switches in effect, fshw adds `--long-running` (a third of `timeoutSec`, at most 10 s) and a `--config-file` holding the project's own `testconfig.json` with `xUnit.diagnosticMessages` on. Off by default because it changes what the host runs with: xUnit's long-running monitor holds one thread-pool thread for the whole run, which fails a test that caps the pool. A killed host still gets its per-class lines without it. Anything but a boolean is a config error. |
| `weight` | `number` | `1` | How heavily this project's test host is charged for its process slot in a repository host, relative to an undeclared project. A slot held for a group charges its session the group's largest weight times the time it was held, and sessions are served by that charge, so under contention a project declared `3` is admitted about a third as often as one of weight `1`. It changes when a host is admitted, never how many slots it takes or what it runs, and is no part of the test-evidence key. A per-worktree daemon ignores it. Use it for a project that needs several cores (`needsCores: N` is weight `N`). Class-level exclusivity stays with xUnit collections inside the host. Anything but a number greater than 0 is a config error (ADR-053). |
| `reportVerificationFormat` | `string` | `"auto"` | How the pass/fail verdict's structured test report is obtained. The report (not the process exit code) decides green/red. `auto` reads `obj/project.assets.json` and injects the matching CTRF switches for a resolved xUnit 3 or 4 runner; missing, malformed, conflicting, and unknown versions receive no report switches. `ctrf` forces report switches, using the detected family when possible and the xUnit 3 names for an unknown custom runner. With the report switches comes `--output Detailed` (one result line per test, from which a host killed at its timeout still gets per-class lines in its `.profile.jsonl`), unless the project's `args` already choose an `--output`. For a project with `nameHungTests`, they also bring `--long-running` (a third of `timeoutSec`, at most 10 s) and a `--config-file` holding the project's own `testconfig.json` with `xUnit.diagnosticMessages` on, so a killed host's profile names the test it was running; neither is injected when `args` set `--long-running` or `--config-file`, when the project's config cannot be read, or when fshw cannot be sure which assembly (and so which `<Assembly>.testconfig.json`) is the project's: an `<AssemblyName>` that is computed, set in a `Directory.Build.props`, or another assembly's config in the output. `off` never injects them and the exit code stays authoritative. |
| `traces` | `bool` or `object` | `true` | `false` keeps this project out of `tests.traces` recording: it always launches as configured. `{ "weaveTests": "sites" \| "full" }` keeps it in and weaves its test assembly in that mode instead of `tests.traces.weaveTests`. Any other value, or any other key in the object, is a config error. |
| `evidence` | `object` | `{ "reads": "verdict-tree" }` | How far this project's tests read at run time, for [test evidence across checkouts](#test-evidence-across-checkouts). `reads`: `"verdict-tree"` (the default: any file of the verified tree may affect the outcome, so every one is in the key) or `"closure"` (opt-in: the tests read nothing under the directory of a project outside their `ProjectReference` closure). `extra`: further repo-relative paths or globs the tests read. `envFiles`: files the tests load their environment from (`.env.test`); only their content hash is ever stored. `env`: names of environment variables the outcome depends on (`["DATABASE_URL"]`); only a digest of each value enters the key, and no value is stored or logged. |

**`analyzers` fields:**

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `paths` | `string[]` | — | Directories containing analyzer DLLs. Relative paths resolved from repo root. |

**`fileCommands[]` fields:**

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `pattern` | `string` | `"*.fsx"` | File extension pattern to match (e.g. `"*.fsx"`, `"*.sql"`). |
| `command` | `string` | `"echo"` | Command to run when a matching file changes. |
| `args` | `string` | `""` | Arguments to the command. |

**`preprocessors[]` fields:**

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `name` | `string` | required | The status line's name, and the name a red verdict reports the failure under. Unique. |
| `command` | `string` | required | The program to run. |
| `args` | `string` | `""` | Its arguments. |
| `cwd` | `string` | repo root | Working directory, repo-relative or absolute. |
| `triggers` | `string[]` | — | Patterns (`"*.sql"`, or a literal file name) a changed file must match for the command to run. Absent: runs before **every** run. Trigger patterns are watched, so an edit to a file the built-in filters ignore still reaches a batch. |
| `writes` | `string[]` | `[]` | Repo-relative files the command may rewrite. Its writes are attributed by content, so its own echo never re-triggers it. |
| `timeoutSec` | `number` | global `timeoutSec` | Bound on one run. |

**`coverage` fields** (`coverage` is one floor set, or an array of them — one per thresholds file, e.g. one per test project when each measures its own modules; a check grades every set and fails when any falls short):

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `configPath` | `string` | `"coverage-ratchet.json"` | Path to the coverage-ratchet thresholds file (relative to repo root or absolute). |
| `searchDir` | `string` | `"."` | Directory tree to search for `coverage.cobertura.xml` files after each test run. |
| `reports` | `string[]` | — | The exact report files a check reads instead of searching (repo-relative or absolute), typically a project's raw full-suite runner output, `coverage/<project>/coverage.baseline.cobertura.xml`. Only a full-suite run writes them, so only a full-suite run is judged; an impact-filtered run is not, and a named report missing or older than its run's start fails the check. Give `searchDir` or `reports`, not both. |
| `projects` | `string[]` | — | Grade each named test project's report as the full-suite run being judged kept it in its own run directory, `.fshw/test-runs/<runId>/<project>.coverage.cobertura.xml`. Nothing but that run writes there — no later run, no second daemon in the checkout — so the report cannot change between the run and its check. Each must be a `tests.projects` entry that collects coverage (a config error otherwise). An impact-filtered run is not judged; a full-suite run whose directory lacks a report fails the check. Give it alone, without `searchDir` or `reports`. |

Every check judges both the percentage floors and the count floors (`countFloors`) of the thresholds file, as `coverageratchet check` does.

### Preprocessors

A preprocessor rewrites files in place **before** anything reads them: it runs inside
the change batch and inside the scan, ahead of the build, the checks and every plugin,
so the tree they see is the one it produced. The built-in formatter is one; the
`preprocessors` array adds your own — a generator that regenerates a source file from
an input the compiler never reads, for instance.

```json
"preprocessors": [
  {
    "name": "dbtypes-sync",
    "command": "dotnet",
    "args": "fsi build.fsx dbtypes-sync",
    "triggers": ["*.sql"],
    "writes": ["src/App/Database/DbTypes.fs"]
  }
]
```

- **Order.** Entries run in the order written, and the built-in formatter runs last,
  over the batch plus everything the earlier entries rewrote — so what a generator
  writes is formatted by the pinned formatter in the same pass. Each entry sees what
  the ones before it produced.
- **Its own write is not a change.** Each `writes` path is hashed before and after the
  run; the ones whose bytes changed are the command's own, their watcher echo is
  suppressed, and they join the batch the build and the checks receive. A run that
  changes nothing suppresses nothing, so a later real edit to a generated file is never
  swallowed. A file the command rewrites without declaring is an ordinary change: it
  re-triggers a batch, and a command that is a no-op when its inputs are unchanged
  converges on the next one.
- **Failure is a red run.** A non-zero exit, a timeout, or a command that cannot start
  is a failed status under the entry's `name`, and `check` / `confirm` are red. A run
  is never silently skipped: an entry whose `triggers` match nothing in the batch
  reports `not triggered`.
- **A scan judges; a save rewrites.** Inside a change batch (a save) and `fshw format`, a
  rewrite is what was asked for. Inside the scan that `check` and `confirm` force before they
  grade, it is not: the check is about the tree as it was handed over, so a file a
  preprocessor (the formatter included) has to rewrite there FAILS that preprocessor, naming
  the file. The rewrite stays on disk, and the failure stands through later change batches
  until a scan rewrites nothing. A check over an unformatted commit is red once, and green
  once the rewrite is part of the change.
- **Every mode.** The daemon, `check --run-once`, and `confirm` register the same
  entries through the same code; one-shot runs have no watcher and scan the whole
  tree, so an `always` entry runs once before that scan.
- The child runs under the run's process scope and is reaped with it.

### Run-level hooks

`beforeRun` / `afterRun` bracket a **whole `check` or `confirm` run** — once, at the
top level, outside the daemon. They are distinct from `tests.beforeRun`, which the
daemon runs per test run inside the tests slot.

```json
{
  "beforeRun": "my-gate acquire",
  "afterRun": "my-gate release",
  "runHookTimeoutSec": 900,
  "runHookCommands": ["confirm"]
}
```

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `beforeRun` | `string \| false` | — | Run once at the very start, **before the daemon is contacted**. **Fail-closed:** a non-zero exit aborts the run with exit 2 and no plugin work happens. |
| `afterRun` | `string \| false` | — | Run once at the end, as a `finally` — on success, on a red verdict, **and** on abort (including SIGINT/SIGTERM). **Best-effort:** a non-zero exit is logged loudly but never changes the verdict, so a release hiccup can't flip green↔red. |
| `runHookTimeoutSec` | `number \| false` | — | Timeout (seconds) bounding **each** hook. Resolution: this → global `timeoutSec` → built-in default. A run-level hook is **always** bounded, even when the global timeout is disabled — a hook that hangs forever is worse than whatever it guards. |
| `runHookCommands` | `string[]` | `["check","confirm"]` | Which verbs the hooks bracket. Entries: `"check"`, `"confirm"`. |

**`runHookCommands`** exists so you can bracket the expensive verb only. A gate that
serialises heavy runs across workspaces usually wants to guard the *merge* verdict —
`confirm`, unfiltered, expensive — while leaving the inner loop (`check`,
impact-scoped, run on every save) free. Bracketing both makes every save-triggered
check queue behind someone else's full suite:

```json
{ "runHookCommands": ["confirm"] }
```

A verb **not** in the set runs completely unwrapped — no latch, no signal handlers,
no shell-out — the same straight path taken when no hook is configured. The daemon
and `--run-once` behave identically, so CI cannot silently lose the gate.
`confirm`'s "verdict still applies" fast path **runs the hooks** — they are how you
check what the verdict's tree hash deliberately leaves out — but takes nothing else
from the bracket: no daemon, no test, no in-flight claim, and `.fshw/verdict.json`
left byte-identical. A `beforeRun` that exits non-zero still fails it closed with
exit 2. The tree is re-hashed **after** the hooks, so a write that lands while a hook
runs is never certified by the hash taken before it: the fast path refuses with exit 2
(`the working tree changed while the run-level hooks ran`) and leaves the stored
verdict alone, stale against the new tree.

Failure modes lean **safe**, because silently un-gating is the dangerous direction:

- **Absent (or `false` / `null`) → both verbs**, exactly the behaviour from before the
  key existed. Adding the key to fshw changed no existing config's meaning.
- **Unrecognised or wrongly-typed → a config error** naming the bad entry and the
  accepted verbs. A typo (`["confirm", "chek"]`) can neither un-gate a run nor be
  quietly dropped.
- **Explicitly `[]` → bracket nothing.** Legal — the config said so plainly — but
  warned about at load.

### Repository host (opt-in)

By default every worktree runs its own daemon. With `"repositoryHost": true` in a
worktree's `.fshw.json`, or `FSHW_REPOSITORY_HOST=1` in a shell (`0` turns it off),
that worktree is instead served by one **repository host** process shared by every
opted-in worktree of the same repository. The first command launches it; it logs to
`~/.local/state/fshw/repositories/<id>/host.log` (under `$FSHW_STATE_HOME` or
`$XDG_STATE_HOME/fshw` when set) and exits after five minutes with
no worktree attached. Each worktree is still its own session: its own compiler,
plugins, `.fshw/` state, verdict and `.fshw/logs/daemon.log`. A change, reload, cancel or
failure in one session never touches another.

Worth knowing before you opt in:

- **One process for many worktrees.** A crash or an out-of-memory in the host ends
  every attached session at once, where separate daemons would each have lost only
  their own. The next command in each worktree starts a new host and reattaches: a
  dead host's `.fshw/host-session.json` names a process that is gone, and the OS
  released its locks with it.
- **One worktree, one owner.** A worktree whose own daemon is running stays with that
  daemon until `fshw stop`. A worktree the host serves refuses a per-worktree
  `fshw start`, and a shell that has not opted in is told which host serves it.
- **One SDK and one MSBuild environment per host.** A worktree whose `global.json`
  selects another .NET SDK, or whose shell differs in an MSBuild-relevant variable
  (`DOTNET_*`, `MSBuild*`, `NUGET_*`, `Configuration`, `Platform`, `CI`, …), keeps its
  own daemon and is told why. Children a session starts (builds, tests) run with its
  own shell's environment and `PATH`.
- **A different fshw build is refused, never restarted.** Other worktrees may be
  using the host; stop it deliberately with `fshw stop --repository`.
- **A host that does not start, or stops answering, is not waited on.** When the host a
  command launched exits before it serves, or is still starting after about two minutes
  (the wait a worktree's own daemon gets), or when a host stops answering the attach even
  when asked twice, the command runs on the worktree's own daemon and says why. The fallback is recorded in `host-events.jsonl`. The one
  exception: a host that stopped answering but still holds this worktree's session also
  holds the lock that daemon would take. That command stops and names the host's pid.
- **A project that reads its own location is not shared.** Identical projects of two
  worktrees are checked once, under one virtual root. A project is instead checked at
  its own paths, and bootstrapped again by every session, when it uses
  `__SOURCE_DIRECTORY__`, `__SOURCE_FILE__`, a `#line` directive or a type provider in
  code; when it references such a project; or when its content differs from what
  another worktree already checks. Each session's `.fshw/logs/daemon.log` says which, and why,
  once; `fshw status --repository` lists them per worktree (`ownPaths` in `-a`).

`fshw status --repository` lists every session the host serves; `fshw stop` detaches
this worktree; `fshw stop --repository` stops the host.

`fshw status --repository` also reports on the host itself: when it started, its
footprint (working set, managed heap and GC-committed bytes, read when you ask), and its
lifecycle counts: sessions attached, rejoined and reloaded, refusals by kind, sessions
ended (and how many by a fault), and attaches whose answer was lost. `-a` prints the
host's JSON (`startedAt`, `footprint`, `lifecycle`, and each session's `attachedAt`).

Each session line also counts its daemon's guarded publications (`publications` in `-a`):
how many results it published against the project model its work captured, and how many
it refused because a newer model had begun or settled first. A refusal is old work that
finished after new work and was kept out; the work is retried or refused by name
(ADR-032). `fshw status` prints the same counts for a per-worktree daemon. See ADR-044.

Each session line also names its snapshot (`snapshot` in `-a`): the epoch its own saves
have advanced it to, the id of that epoch's manifest (repository-relative path to
content id), and how many results were refused because they checked bytes a later save
replaced. A scan that read a file before a save changed it publishes nothing about that
file; the save's check stands. `fshw status` prints the same for a per-worktree daemon.
See ADR-045 and ADR-046.

Every session's checks take turns at one bound, the host's processor count. `status
--repository` prints that bound as `checks: R of N slot(s) held, Q queued` (`scheduler`
in `-a`), and each session line its own admission (`admission` in `-a`): how many checks
it was granted a slot for, how many gave up waiting, how many hold or wait for one now,
how long the granted ones waited in total and at most, and the slot-time they held. A
session whose waits grow while another holds the slots is the one being kept waiting.

Each check is admitted as a job of a class: a scan's checks are bulk, a save's are
interactive. A freed slot goes to the next session in turn that has interactive work
waiting, or bulk work that has waited 5 s, and otherwise to the next session in turn. A
scan cannot keep another session's save waiting, and a run of saves delays a scan by about
five seconds at most. `-a` splits each session's `admission` into `interactive` and `bulk`.
See ADR-049.
Among sessions competing for a slot, the one that has held the least slot-time goes first,
within 100 ms of turn order, so a session with long checks does not take ten times the
slot-time of one with short checks. A session that was idle comes back level with the
others. See ADR-051.

The host also bounds its sessions' test hosts and builds: one process scheduler, with the
processor count as its bound, shared by every session. Each test group holds one slot while
it runs, and so does each build, so two worktrees' gates cannot each launch a full set of
hosts on top of their builds. `tests.maxParallelProjects` still caps a session's own
groups. `status --repository` prints `processes (test hosts, builds): R of N slot(s) held,
Q queued` (`processes` in `-a`, and each session's `processAdmission`). A per-worktree
daemon launches and builds as before. See ADR-050 and ADR-052. A test project can declare a
`weight` (below): its groups are charged that many times their slot-time, so under
contention it is admitted proportionally less (`chargedMs` in `-a`; ADR-053).

Each session's plugins hold at most twice the processor count of check results at once
(`FSHW_LIVE_RESULTS` overrides it). A check whose result would go past that waits for the
plugins to catch up, so a scan goes at their pace instead of queueing a result per file.
`-a` reports each session's `liveResults`: the bound, the results held now and at most,
and the waits. See ADR-054 and [Memory & tuning](docs/memory-and-tuning.md).

Every lifecycle event is also appended to `host-events.jsonl` beside `host.log`: one JSON
line each, naming the time, the host's pid, the event (`hostStarted`, `attached`,
`refused`, `sessionEnded`, `undelivered`, `hostStopped` with `idle` or `requested`) and
its session and worktree. A host that crashes, or is killed for memory, writes no stop.
The next host notices that the last host it can read never recorded one, adds a
`previousHostUnclean` line naming that host's pid, and `status --repository` says so. A
log past 1 MiB moves to `host-events.jsonl.1` when a host starts. A log that cannot be
written does not stop the host; the counts in `status` still work.

A command that falls back to its worktree's own daemon (see above) appends a `fellBack`
line to the same log: the time, its own pid (`clientPid`), the pid the host's pid file
names (`hostPid`, when there is one), the `reason` (`host-did-not-start` or
`host-stopped-answering`), the message it printed (`detail`) and the worktree (`root`).
A rollout counts these to see how often the host failed its worktrees. A `fellBack` line
is a client's and never marks a host: it does not make the next host report the one
before it as unclean.

### Test evidence across checkouts

A test project that ran in full and green in one checkout is not run again in another
checkout of the same repository whose inputs to it are byte-identical. The common case
is a landing: a workspace merges `main`, gates, and lands, and the default checkout's
tree is the tree that was gated. Its test projects come back `reused:` instead of
running again.

Each green is stored once, box-wide, under `$FSHW_CACHE_HOME/cache/evidence/<repository>/v1/`
(see [the cache home](#cache-directory)), keyed by everything that can change the
outcome:

- the toolchain: the SDK `global.json` selects, the checker and fshw builds, the OS,
  architecture and runtime, and the MSBuild-relevant environment;
- the project's `tests` entry;
- each project in its `ProjectReference` closure: its compiler options, the packages its
  restore resolved (`obj/project.assets.json`), and every file under its directory;
- every verified file under no project directory (`.fshw.json`, `global.json`,
  `Directory.Build.props`, `.config/dotnet-tools.json`, the declared verdict inputs);
- every verified file under the other projects' directories, unless the project
  declares `"evidence": { "reads": "closure" }`;
- the declared `extra` reads and the content hashes of the declared `envFiles`, both as they
  are on disk and as they were when the daemon started: the shell that started the daemon
  loaded them, and the daemon keeps those values until it restarts, so a daemon started
  before an edit to `.env.test` does not match one started after it;
- a digest of the value of each variable named in `evidence.env`, as the daemon started
  with it (unset and empty differ). Only the digest is keyed; no value is stored or logged;
- any file a closure project's `.fsproj` names by a literal path outside the closure's
  directories (a linked source).

A project gets **no key** — it simply runs — when any of those inputs cannot be read (an
unreadable file, a directory the walk cannot enter), when a project file cannot be parsed,
or, under `"reads": "closure"`, when a closure project names an item by a glob or an
MSBuild property the key cannot resolve (declare what it reads in `extra` instead).

The rules only ever widen what runs:

- Evidence is consulted after impact selection, only for projects about to launch, and
  never for one with an outstanding failure.
- A checkout that has not earned a full-suite baseline (a brand-new workspace, or one
  whose `tests.projects` grew) runs a full suite first, and looks each project up like any
  other run: only the projects that miss are launched. That run earns the baseline when
  every project either ran or held its reuse at completion, because every test then ran
  at exactly these inputs, here or in the checkout that earned the evidence. A fresh
  workspace of an already-tested tree therefore launches nothing.
- Each key is computed before the run builds anything and again when it completes. A
  reused project whose key moved in between is withdrawn: it reports a deferral, the run
  cannot go green on it, and the next run launches it.
- A green is published only when the whole project ran unfiltered, every test passed on
  its first attempt, its CTRF report (and, when coverage is graded, its coverage report)
  exists, and the key held still for the whole run. Failures are never stored.
- `confirm` publishes but never looks anything up, and neither does a run owed a full suite
  by a verification ledger that cannot be read.
- `FSHW_TEST_EVIDENCE=0` turns reuse and publishing off entirely.

A reused project's stored CTRF report is filed in the reusing run's directory, so
`.fshw/verdict.json` grades the same rows, and its suite entry carries `reusedFrom`:
the checkout, run and time the green was earned. Entries expire after 72 hours, and the
store keeps at most 512 MB, evicting the oldest first.

### Cache directory

FsHotWatch keeps its check-result cache and the TestPrune database in `.fshw/`
at the repository root. Add it to your `.gitignore`:

```
.fshw/
```

**What it does and doesn't cache.** The on-disk cache stores FCS *check
results*, keyed by file content — so a fresh daemon can replay unchanged files
instead of re-checking them. It does **not** persist the compiler's in-memory
warmth: `FSharpChecker` and its FCS caches are rebuilt from cold on every daemon
start, so the first scan after a (re)start still pays that warm-up before the
cached results start landing.

## Writing plugins

Plugins are declarative update functions over a shared warm compiler: you define
how your state reacts to events (file checked, build completed, tests finished),
and the framework manages the agent, status, caching, and IPC. See
[Writing a plugin](docs/writing-plugins.md).

## Building from source

A fresh clone restores and builds with one command, given the .NET SDK `global.json` names:

```bash
dotnet build
```

The checked-in `nuget.config` supplies every package source, including the feed that serves
[our own FSharp.Compiler.Service build](docs/upstream-fcs.md).

## Memory & tuning

The daemon keeps the F# compiler warm, which costs memory. FsHotWatch ships with
conservative defaults (aggressive GC, optional idle-exit) so this stays in check
— see [Memory & tuning](docs/memory-and-tuning.md) if you want to adjust them.

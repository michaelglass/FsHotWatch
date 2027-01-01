# FsHotWatch.TestPrune

Plugin for test impact analysis. When you change a source file,
TestPrune figures out which tests are affected and runs only those --
instead of your entire test suite.

> **Status: early alpha, and a lot of it is AI-written.** APIs and behavior
> shift between versions and rough edges are expected — your mileage may vary.
> Issues and PRs are very welcome.

## Why

Running all tests after every save is slow. If you change a single
function, you probably only need to run 3 tests out of 500. TestPrune
uses the warm FSharpChecker's symbol analysis to track which tests
depend on which symbols, so it can tell you exactly what to re-run.

## How it works

1. You save a file
2. TestPrune receives `FileChecked` with the warm compiler's results
3. It analyzes which symbols changed
4. It looks up which test classes reference those symbols
5. If `testConfigs` are provided, it runs only the affected tests
6. It emits `TestCompleted` for downstream plugins (like Coverage)

### The needs-testing queue (why "nothing to test" is trustworthy)

Every changed symbol enters a durable queue
(`.fshw/test-prune/pending-verification.json`) and leaves it **only when a
test run that covered it completes green**. A run that fails, aborts (e.g. a
failing `beforeRun` hook), or never executes commits nothing — those symbols
stay queued and keep selecting tests until a covering run passes, across
daemon restarts. The "no affected tests — skip" fast path and cached green
replays are both gated on this queue being empty, so a green verdict always
means "test-equivalent to the last green run", never "tests didn't happen to
run". The queue can only err toward over-testing.

### Stale build output is caught before anything runs

Before a single suite launches, every configured project's build output is compared
against its sources. If any of it is stale, **nothing spawns** — the whole run is
refused and every project comes back deferred, naming its remedy. Running the projects
that happen to be fresh would buy minutes of partial execution for signal the verdict
cannot use.

Exactly one stale case is **repaired** rather than refused: a dependency or fixture in a
test project's output directory holding bytes no current build output holds, which is
MSBuild's incremental copy comparing equal timestamps and skipping the copy. The origin
bytes are written across, re-read, and the run proceeds. A stale *compile* is refused
instead — no file on disk holds the bytes it would need, and inventing them is how
silent degradation starts.

Repairs are recorded to `.fshw/test-prune/stale-heals.json`, which drives a circuit
breaker: **ten repairs of one file inside two days** stop being a repair and become a
finding, so the run refuses and names the file and the count rather than absorbing the
inversion forever. The breaker gates the *repair*, not the run, so a tripped breaker on
a clean tree changes nothing. Delete the ledger to reset it; the window also ages out on
its own.

### When the symbol index is emptied under a live sidecar

`.fshw/test-prune/file-freshness.json` records whether a file ended its last check
FCS-clean. It carries no schema version and sits beside a `test-impact.db` that deletes
and recreates itself on a `SchemaVersion` bump — so the sidecar can outlive the rows it
describes and still say `Clean` about them.

`FileFreshness.trustStoredRows` decides what may be done with that, from the sidecar's
verdict plus one structural fact: **does the index still hold rows for this file.** It
answers a named `StoredRowTrust` rather than a bare boolean, and a `Clean` stamp over an
emptied index resolves to `EverySymbolIsNew` — every symbol reads as added, which
**widens** the run. That is the safe direction and it was already the behaviour; naming
it is what stops a future refactor from "tidying" it into under-selection with no test
failing.

Whether the database was recreated is deliberately **not** an input: that is also true
of a first-ever creation, so it cannot tell a schema bump from a fresh clone, and it
says nothing about an individual file. Ask the index what it *holds*, never how it came
to be that way.

### "I cannot tell what changed" is not "nothing changed"

Rows written while FCS reported errors may be partial, so they are never a diff
baseline. That much was always right. What was wrong was the conclusion drawn from it:
a `Dirty` stamp used to resolve to `NoDiff`, so on the pass that **recovered** from a
transient FCS error the file contributed no changed symbols and none of its tests were
selected — silently, under a green check.

The `Dirty` stamp is a statement about the stored *rows*, not about the file. The
current extraction is FCS-clean by the time the call site consults it, so the honest
reading is the one `Clean, NoRows` already gives: there is no usable *before*, and every
symbol currently in the file is new. The widening is **per file**, not per project, and
it is bounded — the baseline is marked established once the extraction is consumed, so a
recovery costs one widening rather than one on every save.

`NoDiff` no longer exists. Its last pair, `Unknown, NoRows`, was justified as the
ordinary cold scan, whose full-suite baseline runs anyway — but a file **created** while
the daemon is warm reaches the same pair (no sidecar record, no rows) with a valid
watermark and a session baseline, so its tests took the zero-affected skip: a green that
ran none of them. That pair now widens like `Clean, NoRows`. A test enumerates the whole
3×3 table and fails if any pair stops being diffable for a clean extraction.

The only way left to contribute nothing is `FileFreshness.planLook` → `FileUnverified`
(FCS reported errors on this very check), and it is reported at warn, because a run that
skipped a file and a run that had nothing to skip used to produce the same info-level
log line and the same green.

## Configuration

In `.fshw.json`:

```json
{
  "tests": {
    "beforeRun": "dotnet build",
    "projects": [
      {
        "project": "MyApp.Tests",
        "command": "dotnet",
        "args": "run --project tests/MyApp.Tests --no-build --",
        "filterTemplate": "--filter-class {classes}",
        "classJoin": " ",
        "group": "unit"
      }
    ]
  }
}
```

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `beforeRun` | `string` or `string[]` | -- | One command, or ordered fail-fast commands, run before each test run. Each array element is one atomic shell command and is timed separately in the verdict's `hooks[]`. |
| `projects[].project` | `string` | `"unknown"` | Project name (for filtering and display). |
| `projects[].command` | `string` | `"dotnet"` | Test runner command. |
| `projects[].args` | `string` | `"test --project <name>"` | Arguments to the test runner. |
| `projects[].group` | `string` | `"default"` | Group name (for organizing/filtering test projects). |
| `projects[].environment` | `object` | `{}` | Extra environment variables as `"KEY": "VALUE"` pairs. |
| `projects[].filterTemplate` | `string` | -- | Template for class-based filtering. `{classes}` is replaced with affected test class names. |
| `projects[].classJoin` | `string` | `" "` | Separator for joining class names in the filter. |
| `projects[].alwaysClasses` | `string[]` | `[]` | Test classes every impact-filtered run of this project includes, whatever changed: tests that read the source tree as data (a guard that scans every source file, a census of test attributes), which no symbol edge leads to. Added to every filtered selection; a project already running in full is not narrowed. An edit whose every changed symbol has no covering test, or an edit no symbol diff sees (a comment) to compiled files no test covers, runs only these classes. Anything but an array of non-blank strings is a config error. |
| `projects[].checkSkipClasses` | `string[]` | — | Test classes a `check` leaves out of this project when it runs the project whole only for a widening `checkSkipOn` lists — for expensive classes (real repositories, real processes) the change cannot reach. The project then runs through `excludeFilterTemplate`. A class the change selects (a covered symbol, a quarantined red, an always-class) still runs, and `confirm` always runs every class. The run is filtered: never a whole-project run, never a full-suite scope or baseline, never published as evidence. `check` prints `SKIPPED  checkSkipClasses: …`, and the verdict scope's `selectedBy` entry carries `skippedClasses`. Requires `excludeFilterTemplate`; anything but a non-empty array of non-blank strings is a config error. |
| `projects[].checkSkipOn` | `string[]` | `["no-session-baseline", "runtime-coverage-debt"]` | The widenings that may leave `checkSkipClasses` out: `no-session-baseline` (the daemon session's first run), `runtime-coverage-debt` (runtime coverage attributes a changed file to the project), `dependency-fanout` (a referenced project's dependency fingerprint changed; off by default, because a binary change reaches every seam). A project run whole for any other reason as well (a dependency fanout not listed, an evidence gap, a project-level red, a hole in the impact graph, an unreadable ledger, a missing full-suite baseline) runs every class. Unknown tokens and an empty list are config errors. |
| `projects[].excludeFilterTemplate` | `string` | — | Template for leaving `checkSkipClasses` out. `{classes}` is replaced with the skipped class names, quoted and joined with `classJoin`. xUnit v3: `"--filter-not-class {classes}"` (`"-- --filter-not-class {classes}"` behind `dotnet run`). Must contain `{classes}`. |
| `projects[].starvation` | `object` | — | What a timeout means for this project. `{ "onTimeout": "rerun-alone" }` declares that a timeout under measured CPU starvation is re-run; optional `classes` (`string[]`, default all — a nested `Outer+Inner` type counts as `Outer`), `loadPerCore` (default `2.0`), `share` (default `0.5`) and `timeoutMessages` (`string[]` of regular expressions, default none: a failed CTRF row whose `message` matches one is a timeout too, for a runner that reports its own timeout as a failure, such as Playwright's `"Timeout \\d+ms exceeded"`; ADR-064). While the project runs, fshw samples the 1-minute load average every 5 s. When its result is a timeout — the project's `timeoutSec`, or a CTRF report whose EVERY failed row is a per-test timeout (`Xunit.Sdk.TestTimeoutException`, or a declared `timeoutMessages` match) in a declared class — and at least `share` of the samples were at or above `loadPerCore` × the core count, the project is re-run ONCE, alone, after every other project of the run has finished, and the re-run's result is the one reported. An assertion failure is never re-run. The first attempt's report, log and timeout marker move to `starved-attempt/` in the run directory, `<Project>.starved.json` records both attempts and their load, and the verdict's suite carries `starvedRerun` ("starved, then passed alone", or "still red"). A green earned this way is not published as test evidence. No load average (Windows) means nothing qualifies. Absent: every timeout is reported as it is. Anything else is a config error. `{ "onTimeout": "rerun-tests" }` declares the other behaviour (ADR-085), which takes only `timeoutMessages`: when EVERY failed row of the project's CTRF report is such a timeout, whatever the load, exactly those tests run once more, by themselves (xUnit's `--filter-method`), after every other project of the run has finished. The project is green only when each of them passes there. Its report, scope and coverage stay the first attempt's, with those tests' rows replaced and the re-run's coverage added; `timeout-rerun/` in the run directory holds what the re-run wrote. `<Project>.timeout-rerun.json`, and the verdict's suite as `timeoutRerun`, name each test with both durations (`firstMs`, `secondMs`) and the load during the first attempt; `fshw flaky-tests` counts both attempts. A project killed at its own `timeoutSec` names no test and stays red. |

| `projects[].coverage` | `bool` or `object` | `true` | Collect and gate coverage for this project. `false` disables both. An object accepts `enabled` (consumer-ratchet participation), `collectForImpact` (TestPrune collection), and `argsTemplate` (runner arguments with the required `{output}` placeholder; `{repoRoot}` expands to the absolute repository root); `{ "enabled": false, "collectForImpact": true }` collects runtime evidence without opting the project into the consumer ratchet. |
| `projects[].runtimeSelection` | `"runtime"`, `"runtime/record-static"` or `"static/log-runtime"` | `"runtime"` | Who decides what runs for the files runtime coverage reached, and what is recorded (ADR-070). `"runtime"`: runtime coverage decides. `"runtime/record-static"`: runtime coverage decides exactly as under `"runtime"`, and every completed impact run files one `StaticRecord` (what static selection alone would have run, what ran, every run test's outcome, and its `StaticJudgement`) to the box-wide `selection-record` store, with a `selection-record: {...}` info line. `"static/log-runtime"` keeps collecting coverage and computes what it would add, but only logs that (one `runtime-selection shadow: {json}` line per impact launch, naming the static selection, the would-add projects and files, `beyondStatic` and the launch tree); it is never selected or owed, so such a run never earns a full-suite baseline. `"decide"` and `"shadow"` are accepted as the old spellings for one release. The two non-default values are refused when the project collects no coverage for impact. |

Runtime evidence is fail-safe: a configured collection project with no complete
baseline, or one older than seven days, is selected in full with an explicit
missing/stale diagnostic. Filtered runs only add evidence and cannot erase the
last complete project baseline.
| `projects[].timeoutSec` | `int` | -- | Per-project test timeout in seconds. Falls back to the top-level `tests.timeoutSec`. |
| `coverageDir` | `string` | `"coverage"` | Directory (under the repo root) where per-project coverage artifacts are written. |

## CLI

```bash
# Run every check — TestPrune runs the affected tests as part of it
fshw check

# Rerun a specific slice for investigation (bypasses impact analysis)
fshw test-rerun --filter-class "*MyApp.Tests*"

# Query which tests are affected by recent changes (plugin command)
fshw affected-tests

# Reset coverage baseline — next full run rebuilds coverage.baseline.json
fshw coverage refresh-baseline
```

## Coverage

When `projects[].coverage` is `true` (the default), TestPrune asks coverlet to
emit its native JSON format per test project under
`<repoRoot>/<tests.coverageDir>/<project>/`:

- **`coverage.baseline.json`** — written by every *full* run. Authoritative
  snapshot of the whole suite's coverage.
- **`coverage.partial.json`** — written by *impact-filtered* runs. Only the
  subset of lines the filtered tests touched.
- **`coverage.cobertura.xml`** — always derived; downstream gating
  (`coverageratchet`, editor badges, etc.) reads this file.

After each test run, TestPrune either converts the baseline directly (full
run) or merges the partial into the baseline per-line (max of hit counts)
before rewriting the cobertura file. Partial runs **never lower** the reported
coverage.

**Bootstrap.** If no `coverage.baseline.json` exists and the run was filtered,
TestPrune skips cobertura emission entirely. Run `fshw check` (or any
full-suite invocation) once to produce a baseline; subsequent filtered runs
will merge against it.

**Caveat.** Coverlet's merge keys by file path + line number, not by content
hash. Edits between a baseline and a partial can misattribute hits at the line
level. The aggregate coverage ratio stays correct.

## Programmatic usage

From the [FullPipelineExample](../../examples/FullPipelineExample/):

```fsharp
daemon.RegisterHandler(
    TestPrunePlugin.create
        ".fshw/test-impact.db"   // database path
        repoRoot                  // repo root
        (Some [                   // test configs
            { Project = "MyApp.Tests"
              Command = "dotnet"
              Args = "run --project tests/MyApp.Tests --no-build --"
              Group = "unit"
              Environment = []
              FilterTemplate = Some "--filter-class {classes}"
              ClassJoin = " "
              TimeoutSec = None }
        ])
        None                      // buildExtensions: Database -> ITestPruneExtension list
        None                      // beforeRun: run id -> HookStep.Tracker -> unit; hand
                                  //   each running step to the tracker so a wait names it
        None                      // afterRun callback
        None                      // coveragePaths: project -> CoveragePaths option
        []                        // dependsOn: repo-root-relative globs naming external
                                  //   test inputs (migrations, generated files) — their
                                  //   content hash salts the test cache key
)
```

## Install

```bash
dotnet add package FsHotWatch.TestPrune
```

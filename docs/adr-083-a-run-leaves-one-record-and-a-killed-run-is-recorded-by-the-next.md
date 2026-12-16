# ADR-083: A run leaves one record, and a killed run is recorded by the next

Date: 2026-11-30. Status: accepted.

## Context

The verdict answers whether a tree is sound, and the next run overwrites it. The daemon
log says what happened, in prose. Neither answers what a delivery loop asks of a week of
runs: where the wall time went (queued, or working, and in which phase), how much of the
suite each run selected and how much it reused, what each run cost in CPU and memory,
and why the red runs were red. Those questions came from a downstream repository whose
throughput work (warm builds, test impact, two land hosts) needs a before and after.

## Decision

Every build, check and test run appends one JSON line, schema `fshw-run-v1`, to
`.fshw/runs.jsonl`. `fshw runs [--since WHEN] [--json]` reads it. The record is
measurement: nothing reads it to decide a run, and a failed append is logged, never a
failure.

1. **`check` and `confirm` write their record from the verdict they published.** The
   verdict already holds the run's timing spans, hooks, runs, suites and outcome. The
   record restates them per run and adds what the verdict does not keep: the trigger,
   the queue wait, each project's CPU and peak memory, the builds' per-project compile
   times, and the failure as a class. It is written in the bracket's one finalizer,
   before the in-flight claim is released. A signal or an exception ends the run through
   that finalizer too, so the record says `signalled` or `errored`.
2. **A killed run is recorded by the next invocation.** SIGKILL, an OOM kill or power
   loss never reaches the finalizer, so no record can be written by the run itself. Its
   claim in `.fshw/in-flight/` survives (ADR-019), and the next `check` or `confirm`
   appends a `killed` record for each died claim not yet recorded, before it claims.
   `killed` is its own record shape, not a finished run with empty fields: a killed run
   measured no phase and ran no test, and its record cannot say it did.
3. **The daemon records its own runs:** each full scan (`cold-start`, then
   `forced-scan`), and each `build` or `test-prune` run an edit started while no check
   held a claim. A run a check waited on is in that check's record and is not recorded
   twice. The analyzers and lint plugins report a terminal status per file, so they are
   not edit runs; their time is in a check's phases.
   A run is the interval from a plugin's `Running` to its terminal status. `test-prune`
   also reports a terminal per file it analyses or replays from cache, with no `Running`
   before it; that is not a run, and leaves no record (FSHW-67, 2026-12-16).
4. **The trigger and the queue wait a caller knows come from the caller.**
   `FSHW_RUN_TRIGGER` names the run (`land`, `gate`); `FSHW_QUEUE_WAIT_MS` reports a wait
   before fshw started (a heavy-run admission). fshw measures its own queue, the
   run-level `beforeRun` hook, where a consumer takes its gate slot.
5. **A project's peak memory is sampled with its CPU.** The profile's process-tree reader
   already reads each member by pid for CPU time; it now also sums the live members'
   resident size at each sample (`rssBytes`). Memory an exited member held is not still
   held, unlike CPU time.
6. **Compile time per project comes from the build's binary log, read in process.** The
   build plugin already attaches a binary log to every dotnet build. After a build that
   did not overrun, it reads the log with MSBuild's own replay source and appends the
   restore time and each project's `CoreCompile` time to `.fshw/build-timings.jsonl`. A
   run record carries the builds that ended inside it.

## Measured, and rejected

- **Replaying the binary log to text** (what the overrun path does) cost 1.9 s and
  114 MB for a 54 s build, 3.5% of it. Rejected for every build.
- **MSBuild's `PerformanceSummary`** from a quiet replay cost 0.23 s, but its project
  times are inclusive of the projects each one waits on (the test project read 53.9 s of
  a 54 s build), and its per-project target lists leave out `CoreCompile`. It cannot say
  what one project's compile cost. Rejected.
- **The in-process read** cost about 100 ms for the same build (0.2%), with exact
  per-project `CoreCompile` times. Chosen.
- **A `stop timeout` class.** `fshw stop` is not a build, check or test run. A consumer
  that times out stopping a daemon records that in its own log.
- **A record for `confirm` answering from an earlier full-suite green.** It runs nothing
  and publishes nothing; the run that earned the green has its record.

## Consequences

- One append of about 1 KB per run, and one read of the verdict and the run's profiles at
  its end. The killed-run sweep reads the record file only when a died claim exists.
- `runs.jsonl` and `build-timings.jsonl` are append-only and are not rotated. A reader of
  recent builds reads only the last 256 KB of `build-timings.jsonl`.

# ADR-085: Timed-out tests are re-run by themselves, once

Status: Accepted (2026-12-30, FSHW-231). Extends [ADR-040](adr-040-a-timeout-under-starvation-is-re-run-alone-once.md)
and [ADR-064](adr-064-a-declared-timeout-message-counts-as-a-timeout-under-starvation.md); neither is withdrawn.

## Context

On 2026-12-30 three full checks of this repository went red on a laptop whose CPU was 90 to 100%
busy, on tests that had run into a time limit. The set differed each time, and none was in a file
the change touched. ADR-040's re-run did not help, for three reasons:

- this repository had not declared it;
- it needs a 1-minute load average of twice the cores for half the run, and a busy laptop can be
  too slow for a 60 s limit without reaching that;
- it re-runs the project's whole selection. Here that is 9,400 tests and 13 to 20 minutes, on the
  same machine.

## Decision

- `tests.projects[].starvation.onTimeout` has a second value, `"rerun-tests"`. A project declares
  one behaviour or the other. `rerun-tests` takes `timeoutMessages` only: it has no load
  threshold and no class list.
- It applies when every failed row of the project's CTRF report is a timeout: xUnit's own, or a
  declared message. One failed assertion, a failure with no row, or a report that cannot be read
  keeps the red, and nothing runs again.
- Exactly the timed-out tests run once more, after every other project of the run has finished,
  selected with xUnit's `--filter-method`. The cases of a theory are one method, so all of them run.
- The project is green only when that run is green and passed each of the tests.
- The first attempt stays the project's run: its scope, its coverage and its report, in which the
  re-run tests' rows are replaced. So a `confirm` still counts as the full suite. The re-run's own
  coverage is graded beside the first attempt's, since a test cut at its limit may not have reached
  every line it covers.
- The load is recorded and decides nothing. The verdict names each re-run test with both durations
  and the load during the first attempt, and the flakiness history holds both attempts.
- As under ADR-040, a green earned this way is not published as test evidence.

## Consequences

- A test that hangs now and then is hidden from the exit code when it passes alone. It is not hidden
  from the verdict or from `fshw flaky-tests`. A defect that hangs every time fails twice and stays red.
- ADR-040 rejected re-running only the timed-out tests, because it would need a second filter shape
  and a partial coverage path. This is that filter shape. The coverage path is one more report for
  the gate to read.
- A project killed at its own `timeoutSec` writes no report, so `rerun-tests` cannot help it.

## Rejected

- **Lower ADR-040's load threshold.** The project would still re-run whole, and the threshold would
  still be a guess about a machine.
- **Make it the default for every consumer.** ADR-040's reason stands: a retry nobody asked for hides
  hangs. A project declares it.

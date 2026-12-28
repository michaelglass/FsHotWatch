# AGENTS.md — using fshw

`fshw` is a daemon that keeps F# checks (build, lint, analyzers, format, tests)
warm so they return in milliseconds. If this repo has it installed, use it
instead of shelling out to `dotnet build` / `dotnet test` / `dotnet fantomas` /
`dotnet fsharplint` — those will lag the daemon and waste tokens.

Don't restart the daemon to "refresh" — it re-checks on save. After an edit,
wait ~500ms before querying.

## Global flags

- `-a` / `--agent` — ONE compact JSON line on stdout (`{"fshw":"fshw-agent-v1","command","exit","outcome","scope","reasons",...}`), nothing on stderr; the human output goes to `.fshw/agent-output.log`, which the line names. Use this.
  A repo whose `.fshw.json` sets `"agent": true` gets it with no flag; `--no-agent` opts back out.
- `-q` / `--compact` — terse human output
- `--verbose` — full output

Placement-independent (`fshw -a check` ≡ `fshw check -a`).

The verbs that matter:

- **`check`** — the fast inner loop. Triggers a full run and blocks until done;
  exit 0 = green. The tests are **impact-filtered**: a green says nothing you
  changed broke anything the selector chose to look at, not that the whole suite
  is green.
- **`confirm`** — run the FULL suite and confirm `check` told the truth. Same
  checks, but the tests run unfiltered, and a green is refused (exit 3) unless they
  actually did. This is what CI runs. On an unchanged tree it answers from the
  evidence already earned and RUNS NOTHING: the output says `reused` and names the run
  that earned the green (in `-a` mode, the envelope's `reused: {runId, producedAt}`).
  `confirm --fresh` launches a new full-suite run instead — use it when the gate must
  report a green earned in this invocation (a deploy gate), or for timing or tracing a run.
  `confirm --from-records` runs only the projects without a green full run on record at their
  inputs, and names the run behind each of the others.

**Which verb gates a merge is YOUR project's policy, not fshw's.** The two verbs
report different strengths of evidence and say honestly which one they produced;
neither of them decides your workflow. If your repo has a `CLAUDE.md`, that is
where the rule lives, and fshw will not contradict it.
- **`status`** — the observer. Reports current state without triggering anything.
- **`verdict`** — read the last verdict from `.fshw/verdict.json`. No socket, no
  run: reading cannot perturb.

- **`analyze`** — only the analyzers, on the tree on disk, as strict as `check`: no test, no
  daemon. Exit 0 = clean, 1 = findings (file, line, code), anything else = it could not finish.
  It refuses beside a running daemon; read that daemon's findings with `fshw findings --wait`.
  In this repository: `mise run analyze`, before a hand-in.

The old per-plugin verbs (`build`, `test`, `lint`, `format-check`, `errors`) were folded
into `check`.

**When `check` and `confirm` disagree, that is a BUG — never noise:**

- *failed under `confirm`, never selected by `check`* → the selector **MISSED** a
  test. An impact-analysis bug, not a test bug.
- *passed under `confirm`, but `check` says red* → a stale red, a flake, or a
  **test-isolation defect** (a test that only passes with company, because another
  test sets up state it depends on). There, `check` is the honest one.

"Full suite" means every test project `.fshw.json` knows about — not necessarily
every test project in the solution. A project in `tests.excluded` is not run by either
verb; its `reason` says what runs it instead (a slow end-to-end suite typically runs
after `confirm`, in the full verification, and never in `check`).

## Workflows

**Did my edit break anything? / Confirm clean before claiming done.**
`fshw -a check`. It runs every plugin and blocks until done. Exit 0 = green; 1 = failures; 2 = completeness unconfirmed;
3 = no verdict — nothing failed, but the daemon holds no full-suite baseline for the tests
this run skipped (a cold repository, or `tests.projects` grew). It widens its next run to
earn one: run `check` again, or `confirm`.

**A plugin looks unhappy — inspect without re-running.**
`fshw -a status` lists `name: state` per plugin (`ok` / `fail` / `warn` / `running`). Drill in with `fshw status <plugin>` (`build`, `test-prune`, `analyzers`, `lint`, `format`).

**Test failed — was it flaky?**
`fshw flaky-tests` returns the top tests by `transitions / (n-1)` over the last 20 runs. Score > 0 → suspect; rerun before debugging.

**Is fshw getting more trustworthy? Which projects flake or run slow?**
`fshw analytics` (`--json`, `--since <days>`) reads the outcome store and shadow ledgers with no daemon: input sets recorded both green and red, tests recorded both passed and red on one tree and tool (from the per-test rows filed beside each test record and the daily test-row log, which outlives them and is kept 90 days by default, `testRowsLog` in `.fshw.json`; each finding names its source; timed out and cancelled are kept apart from failed), duration percentiles, reds later green on identical inputs, runs a lookup would have answered, and shadow agreement by day. It lists what the store does not record instead of showing a zero.

**Cached output looks stale (e.g. coverage didn't re-run after a config edit).**
`fshw rerun <plugin>` clears the cache key and re-fires. fshw also auto-warns `cached output may be stale → run fshw rerun <plugin>` when arg-file mtimes outpace the last run — heed it.

**A repository clean removed `bin/` / `obj/`.**
`fshw invalidate` clears every cached task result for this workspace without stopping
the daemon. Use it from repo-side clean commands; the next check rebuilds while FCS
stays warm.

**`check` says NO VERDICT: stale daemon state (a type incompatible with itself).**
The daemon already re-checked those files once for this tree before grading, and asked a
fresh checker about them too, keeping the test evidence it holds, and they survived. Run
`fshw stop`, then `check` again; a new daemon starts without that evidence, so its first
check runs the suite.

**Renamed / moved / added files and they aren't being checked.**
`fshw scan` re-discovers the tree. Edits to `.fshw.json` trigger this automatically.

**Plugin stuck in `Running`.**
Long test/build. `fshw status <plugin>` shows progress. Wait — don't kill the daemon.

**`Daemon not running` message.**
Fine. Any command auto-starts it. `—` (em-dash) state = idle, not broken.

## Don't

- Run `dotnet build` / `test` / `fantomas` / `fsharplint` directly — results will lag fshw's cache.
- Kill or restart the daemon to "force a refresh" — `fshw check` does that without losing warm state.
- Edit files in `.fshw/` — it's daemon state (cache, pid, lock, test history, logs).

## Release train (for maintainers of this repo)

FsHotWatch releases in a **batched train, at most once a day**. Merging a change to
`main` is not a reason to release. Each release costs every consumer a pin bump and a
full gate. When releases come per merge, consumers' pin bumps go stale while still
waiting to land.

- **Who cuts it:** one releaser, either the maintainer or the agent the maintainer has
  assigned to this repository. Any other agent that merges here does **not** run
  `mise run release`. It merges, watches that commit's GitHub CI until it finishes,
  and leaves the release to the train.
- **When:** at most once per day, after that day's merges, from the current head of
  `main`. If nothing that consumers would notice merged since the last release, skip
  the day.
- **Only from a green `main`:**
  - GitHub CI must be green on the exact commit being released. A run that is still
    in progress does not count, and neither does a green run on an earlier commit.
    The tagger also requires a green CI run, but check the commit yourself; do not
    rely on the tagger alone.
  - When `main` is red, the train waits for the fix. Do not release around a red.
- **No consumer gate before tagging** (maintainer, 2026-11-16): a release waits on this
  repository's own CI only (`mise run ci` green on `main`, and green GitHub CI on the commit).
  It does not run or wait for a consumer's gate against the candidate build, so
  `~/.fssemantictagger.json` names no consumer. A consumer gates a release where it adopts it:
  at its pin bump, and regularly by running `main` built from source against a consumer
  commit known green under its current pin. A bad alpha is handled by rolling forward: the consumer skips
  the pin, the fix lands, and the next train releases it. `scripts/remote-canary.sh` still
  runs a consumer's gate on a build server for such a run; it is no longer a release step.
- **Out-of-train releases:** only when a published release is broken for a consumer,
  and only by the maintainer or on their explicit instruction. It still needs green
  CI, and it counts as that day's train.
- **Consumers** pin train releases only, with one pin bump per release they adopt. A
  newer pin bump replaces any older one still waiting to land; it does not queue
  behind it.

`mise run release` cuts the release, and `mise run release-dry-run` shows what it
would tag. This policy does not change either command; it only decides when to run
them.

## Merging to this repository's `main`

The sections above are about USING fshw. This one is the rule for changing FsHotWatch
itself (`CLAUDE.md` is gitignored here, so the rule lives in this file).

**Superseded for landings on 2026-11-12** by "Landing on the fast gate" below. The full
`mise run ci` and `mise run ci-linux` described here now run in the post-land spot check and
before a release, not before every push.

Before every push to `main` — a merge, a re-land, a revert — run BOTH:

1. `mise run ci` — the full-suite `confirm` plus the integration suite, on this machine.
2. `mise run ci-linux` — GitHub Actions' CI jobs (`build`, `integration`, `lint-project`)
   in a local Linux container, with the workflow's SDK band, coverage floors, `CI` /
   `GITHUB_ACTIONS` environment and a non-root user. Needs a Docker daemon (Docker
   Desktop, OrbStack or colima). Exit 0 = every job green; it prints each step's exit and
   duration and leaves logs, coverage and `.fshw/test-runs` in `.ci-linux/`.

Do not push `main` unless both exit 0. `mise run ci` alone is not enough: every
FsHotWatch CI red inspected 2026-10-05..28 (14 runs) passed on macOS and failed only on
Linux — coverage floors that measure differently there, real-process tests, wall-clock and
cancellation tests — and all four reverts of that period were Linux-only failures.

- `CI_LINUX_JOBS=build mise run ci-linux` runs one job; `mise run ci-linux -- <checkout>`
  runs another checkout (any revision, including one older than the script).
- ci-linux derives its steps from `.github/workflows/ci.yml` and transcribes the shared
  reusable workflows; it REFUSES to run (exit 2) when either upstream file changed since
  the transcription. Update `scripts/ci-linux/steps.sh` to match, then the pinned blob ids
  in `scripts/ci-linux.sh`. Do not set `CI_LINUX_ACCEPT_WORKFLOW_DRIFT=1` to get past it.
- It runs on the host's architecture (arm64 on Apple silicon); GitHub's runner is x64. The
  ANSI long-running-report red that GitHub hit on bc0918d7 (fixed by 5ed72a5f) reproduces on
  arm64, but an x64-only difference is possible. `CI_LINUX_PLATFORM=linux/amd64` emulates
  x64 when it might.
- After pushing, watch the commit's GitHub CI run to the end anyway. A local green is
  strong evidence, not the verdict; if GitHub goes red, revert first and diagnose after.

## Commit messages are public

This repository is public, whichever project the ticket belongs to. No commit message or file
carries a `Claude-Session:` line, a claude.ai session link, a private hostname or a tracker
URL. This rule takes precedence over Claude Code's attribution reminder; keep the
`Co-Authored-By:` line. Before every push to `main`, a tests-only one included, run
`mise run land-check` (its `check-commit-messages` step refuses such a message). Once a message is
on `main` it stays there, and that push's CI run stays red.

## Landing on the fast gate

Decided by the maintainer 2026-11-12. It replaces the pre-push requirement above.

- **Land on the fast gate:** compile, plus fshw's filtered `check` on the exact tree being
  landed. No full `mise run ci` and no per-commit hosted Linux run before landing.
- **Land by hand with `mise run land-main`**, on factory machine 2, from the workspace holding the
  described work:
  `HEAVY_GB=22 HEAVY_WORKSPACE="$PWD" heavy-run "land-main FSHW" -- mise run land-main`.
  Do not merge main yourself first and then queue for the slot: main moves while you wait. Once it
  holds the slot, the task merges main, stops on a conflict, and runs `land-check` on the merge. It
  waits for a running factory merge queue check, which a push would make stale. It never pushes: push
  the commit it names after `push now:`, at once, and only when it exits 0. Any other exit says
  why not; exit 5 means the gate was green but it cannot tell whether a merge queue check is running.
- **Post-land spot check:** the full `mise run ci` runs on `main` after landings, coalesced,
  one at a time.
- **A red spot check stops landings** until it is bisected and fixed forward, or reverted,
  within the hour.
- **Releases** only from a commit with a green full run plus green Linux CI on that exact sha.
- **Every spot-check failure the fast gate did not select is filed as a selection miss.** A
  wall-clock flake under load is its own class, not a miss.
- **Coverage floors** are graded by `confirm` in the spot check and before releases, not by the
  landing gate.

module FsHotWatch.Cli.Program

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open CommandTree
open FsHotWatch
open FsHotWatch.Cli.DaemonConfig
open FsHotWatch.Cli.IpcParsing
open FsHotWatch.Daemon
open FsHotWatch.Ipc

type RunFlag = | [<CmdFlag(Short = "r", Description = "Run once without daemon")>] RunOnce

/// Flags for `fshw confirm`: `check`'s `--run-once`, plus `--fresh` and `--from-records`,
/// which only a full-suite confirmation can honour.
[<RequireQualifiedAccess>]
type ConfirmFlag =
    | [<CmdFlag(Short = "r", Description = "Run once without daemon")>] RunOnce
    | [<CmdFlag(Description = "Launch a new full-suite run even when the tree is unchanged: never answer from .fshw/verdict.json or the daemon's retained full-suite receipt, and refuse a green (exit 3) unless the run graded is one this confirm launched")>] Fresh
    | [<CmdFlag(Name = "from-records",
                Description =
                    "Take each test project whose full green is on record at its current inputs, from a run that this fshw build and this .fshw.json graded green, and run every other project whole. The verdict names the run behind each project taken. Never answers from .fshw/verdict.json, and cannot be combined with --fresh")>] FromRecords
    | [<CmdFlag(Description = "Leave running a daemon this confirm had to start. By default confirm stops it before returning, so it cannot rebuild the workspace when files change after the verdict; a daemon that was already running is never stopped")>] KeepDaemon

/// Flags for `fshw test-rerun`. Forward-progress `fshw test` deliberately
/// has no filter knobs — the test-prune plugin runs everything downstream of
/// a change by design. `test-rerun` is the explicit investigation verb that
/// slices what just ran (or what you ask for) via xUnit v3's --filter-* args.
type RerunFlag =
    | [<CmdFlag(Description =
                    "Pass --filter-class <pattern> to the underlying test runner (xUnit v3; repeatable). A * may stand only at the start and the end of the pattern",
                Repeatable = true)>] FilterClass of string
    | [<CmdFlag(Description =
                    "Pass --filter-trait <name=value> to the underlying test runner (xUnit v3; repeatable). A * may stand only at the start and the end of the name and of the value",
                Repeatable = true)>] FilterTrait of string
    | [<CmdFlag(Description =
                    "Limit the rerun to this test project (repeatable; matches the project name in your test config). Without it the filter is fanned out across EVERY configured test project, so a class living in one of them makes all the others report zero matches.",
                Repeatable = true)>] Project of string
    | [<CmdFlag(Description = "Seconds to wait for an in-flight background test run to release the slot before reporting busy (default 600). Raise it above a long tests.beforeRun chain so an explicit rerun isn't defeated.")>] WaitSec of
        int
    | [<CmdFlag(Description =
                    "Start the daemon for a filtered rerun even though this workspace has no valid full-suite baseline. Without one, the daemon's warm-up test pass runs EVERY configured test project; the rerun waits for that pass, then stops the daemon it started, unless FSHW_IDLE_EXIT_MIN sets an idle window: the daemon is then left running for it. Without this flag a filtered rerun starts no daemon and runs only its slice in-process, as a partial run.",
                Name = "allow-full-suite",
                Short = "F")>] AllowFullSuite

/// Default slot-wait budget (seconds) sent to the daemon's `run-tests` command
/// when `--wait-sec` is not given. Generous so a long `tests.beforeRun` chain
/// (90 s+) can't make an explicit `test-rerun` give up before the prior in-flight
/// run releases the slot.
[<Literal>]
let DefaultTestRerunWaitSec = 600

/// Render `RerunFlag list` to the raw arg string the xUnit v3 standalone
/// runner expects, quoting values that contain whitespace / double quotes by the
/// `ProcessStartInfo.Arguments` rule the spawn word-splits with.
/// Empty flag list renders to "".
module RerunFilter =
    // The ONE per-argument quoting rule (`ProcessHelper.quoteArg`) — shared with
    // TestPrune's `buildFilterArgs`, so `test-rerun` and `check` hand the runner the
    // same token for the same class name.
    let private quoteIfNeeded (s: string) = ProcessHelper.quoteArg s

    let private quoteTrait (s: string) =
        match s.IndexOf('=') with
        | -1 -> quoteIfNeeded s
        | i ->
            let name = s.Substring(0, i)
            let value = s.Substring(i + 1)
            $"%s{name}=%s{quoteIfNeeded value}"

    let render (flags: RerunFlag list) : string =
        flags
        |> List.choose (function
            | FilterClass p -> Some $"--filter-class %s{quoteIfNeeded p}"
            | FilterTrait t -> Some $"--filter-trait %s{quoteTrait t}"
            // Neither `--wait-sec` nor `--project` is an xUnit filter: the first is a
            // client-side slot-wait knob, the second selects WHICH projects the daemon
            // invokes. Both travel in the run-tests payload, never in the runner arg
            // string — passing `--project` to the runner would make it choke on an
            // unknown option.
            | Project _
            | WaitSec _
            | AllowFullSuite -> None)
        |> String.concat " "

    /// Why xUnit refuses `expression`, in its own words. It takes one `*` off each end and
    /// then allows no other.
    let private expressionRefusal (expression: string) : string option =
        let refused why =
            Some $"Filter expression '%s{expression}' is not valid: %s{why}"

        if expression = "**" then
            refused "wildcards must include text in the middle"
        elif expression.Length > 2 && expression.IndexOf('*', 1, expression.Length - 2) >= 0 then
            refused "wildcards may only be at the beginning and/or end of a filter expression"
        else
            None

    /// As `expressionRefusal`, for a trait's `name=value`: each side is an expression of its own.
    let private traitRefusal (pair: string) : string option =
        match pair.Split '=' with
        | [| name; value |] when name <> "" && value <> "" ->
            expressionRefusal name |> Option.orElseWith (fun () -> expressionRefusal value)
        | _ -> Some "Invalid trait format (must be \"name=value\")"

    /// Why every test host would refuse each of `flags`' filters: its option, then xUnit's own
    /// message. The hosts say so only once they are built and launched (FSHW-251).
    let refusals (flags: RerunFlag list) : string list =
        let naming (flag: string) =
            Option.map (fun message -> $"Option '%s{flag}' has invalid arguments: %s{message}")

        flags
        |> List.choose (function
            | FilterClass pattern -> expressionRefusal pattern |> naming "--filter-class"
            | FilterTrait pair -> traitRefusal pair |> naming "--filter-trait"
            // A project is matched by its name, with no wildcard.
            | Project _
            | WaitSec _
            | AllowFullSuite -> None)

    /// The test projects named with `--project`, in the order given. Empty means "every
    /// configured project", which is the historical behaviour and stays the default.
    let projects (flags: RerunFlag list) : string list =
        flags
        |> List.choose (function
            | Project p -> Some p
            | _ -> None)
        |> List.distinct

    /// The slot-wait budget (seconds) from the flags, or `DefaultTestRerunWaitSec`.
    let waitSec (flags: RerunFlag list) : int =
        flags
        |> List.tryPick (function
            | WaitSec n -> Some n
            | _ -> None)
        |> Option.defaultValue DefaultTestRerunWaitSec

/// How a NARROWED `test-rerun` runs in a workspace with no valid full-suite baseline.
///
/// A daemon's startup scan ends in an impact run, and with no valid baseline the
/// test-prune plugin widens that run to EVERY configured test project — correctly, for
/// the verdict it serves. The rerun's own filter is still honoured, but a user who asked
/// for one class would also be buying the full suite. So a daemon this rerun starts holds
/// that run until `check` or `confirm` asks (`daemonExtraArgsFor`). One is started only when
/// an idle window leaves it to the next command. A daemon that would be stopped as soon as it
/// had answered is not started at all: the rerun builds and runs only what was asked
/// in-process, under `TestMode.startingWith false`, which launches no owed run. Either run is
/// filtered, so it cannot earn the baseline, and no verdict is written. Every path says so
/// out loud.
module RerunBaseline =
    open FsHotWatch.TestPrune

    [<RequireQualifiedAccess>]
    type Decision =
        | Proceed
        /// Run, after printing these lines.
        | ProceedWithNotice of lines: string list
        /// Start no daemon: print these lines, then run the request in-process in a host
        /// that launches only requested runs.
        | RunRequestedOnly of lines: string list

    /// The configuration of the in-process host a `RunRequestedOnly` rerun builds: the
    /// build, the preprocessors that produce the tree it compiles, and the tests. The
    /// report plugins (format check, lint, analyzers, coverage, file commands) judge a
    /// whole tree, and a partial run has none of that to say.
    let requestedOnlyConfig (config: DaemonConfiguration) : DaemonConfiguration =
        { config with
            Format = FormatMode.Off
            Lint = false
            Analyzers = None
            Coverage = []
            FileCommands = [] }

    /// Why the workspace's full-suite baseline cannot vouch for `runnable` — `None` when
    /// it can, or when no test project is configured (then no baseline is owed). The same
    /// reading the test-prune plugin makes from the same sidecar.
    let invalidReason
        (restartFrom: FsHotWatch.TestPrune.RestartBaselines)
        (repoRoot: string)
        (runnable: Set<string>)
        : string option =
        if Set.isEmpty runnable then
            None
        else
            match FullSuiteBaseline.loadFor restartFrom repoRoot with
            | FullSuiteBaseline.LoadedBaseline.Loaded None -> Some FullSuiteBaseline.absentReason
            | FullSuiteBaseline.LoadedBaseline.Loaded(Some baseline) -> FullSuiteBaseline.staleness runnable baseline
            | FullSuiteBaseline.LoadedBaseline.Unreadable reason ->
                Some
                    $"the full-suite baseline (%s{FullSuiteBaseline.sidecarPath repoRoot}) exists but could not be read: %s{reason}"

    /// The narrowing flags as `(flag, value)` pairs, in the order given.
    let private narrowing (flags: RerunFlag list) : (string * string) list =
        flags
        |> List.choose (function
            | FilterClass p -> Some("--filter-class", p)
            | FilterTrait t -> Some("--filter-trait", t)
            | Project p -> Some("--project", p)
            | WaitSec _
            | AllowFullSuite -> None)

    /// POSIX single-quoting for a value the user will paste back into a shell — a
    /// `--filter-class *Foo*` glob left bare is expanded (or rejected) by zsh.
    let private shellQuote (s: string) : string =
        if
            s
            |> Seq.exists (fun c -> not (Char.IsLetterOrDigit c || "-_.=+/,:@".Contains c))
        then
            "'" + s.Replace("'", "'\\''") + "'"
        else
            s

    let private render (quote: string -> string) (pairs: (string * string) list) : string =
        pairs
        |> List.map (fun (flag, value) -> $"%s{flag} %s{quote value}")
        |> String.concat " "

    /// `window` is the idle window the environment gives a daemon this rerun starts, which
    /// then outlives the rerun (`releasesDaemon`).
    let decide
        (flags: RerunFlag list)
        (daemonRunning: bool)
        (window: FsHotWatch.IdleExit.PositiveMinutes option)
        (invalid: string option)
        : Decision =
        let pairs = narrowing flags

        match invalid with
        | None -> Decision.Proceed
        // A plain `test-rerun` already asks for every project: nothing is widened.
        | Some _ when List.isEmpty pairs -> Decision.Proceed
        | Some reason ->
            let asked = render id pairs

            let header =
                $"fshw test-rerun: no valid full-suite baseline in this workspace — %s{reason}."

            let noVerdict =
                "  A filtered rerun earns no verdict: there is no baseline for the tests it skips to be \
                 equivalent to. `fshw confirm` runs the full suite and earns one."

            if daemonRunning then
                Decision.ProceedWithNotice
                    [ header
                      $"  This rerun runs only what you asked for (%s{asked}). A daemon that `fshw test-rerun` started \
                        holds the FULL SUITE it owes until `fshw check` or `fshw confirm` asks for it. Any other widens \
                        its own impact runs to the FULL SUITE until a baseline is earned, and this rerun may queue \
                        behind one."
                      noVerdict ]
            elif List.contains AllowFullSuite flags then
                let afterwards =
                    match window with
                    | None -> "is stopped once that pass finishes"
                    | Some minutes ->
                        $"is left running for its idle window (%s{FsHotWatch.IdleExit.OverrideEnvVar}=%d{FsHotWatch.IdleExit.PositiveMinutes.value minutes})"

                Decision.ProceedWithNotice
                    [ header
                      $"  --allow-full-suite: starting the daemon anyway. Its warm-up test pass runs the FULL SUITE \
                        (every configured test project); your rerun (%s{asked}) runs alongside it, and the daemon \
                        %s{afterwards}."
                      noVerdict ]
            else
                match window with
                | Some minutes ->
                    Decision.ProceedWithNotice
                        [ header
                          $"  Starting a daemon that runs only what you asked for (%s{asked}). The FULL SUITE it owes \
                            waits until `fshw check` or `fshw confirm` asks for it, and the daemon is left running for \
                            its idle window (%s{FsHotWatch.IdleExit.OverrideEnvVar}=%d{FsHotWatch.IdleExit.PositiveMinutes.value minutes})."
                          noVerdict ]
                | None ->
                    Decision.RunRequestedOnly
                        [ header
                          $"  No daemon is running here, and with no idle window (%s{FsHotWatch.IdleExit.OverrideEnvVar}) one \
                            would be stopped as soon as it had answered. So none is started: this rerun builds and runs \
                            only what you asked for (%s{asked}) in-process."
                          "  It is a PARTIAL run: it cannot earn or satisfy the full-suite baseline, and it writes no \
                           verdict. To earn the baseline (runs the full suite):  fshw confirm"
                          $"  To start the daemon instead (its warm-up runs the full suite):  fshw test-rerun %s{render shellQuote pairs} --allow-full-suite" ]

type ConfigCommand = | [<Cmd("Validate .fshw.json without starting the daemon")>] Check

type CoverageCommand =
    | [<Cmd("Delete coverage baseline + partial JSON so the next full run rebuilds from scratch",
            Name = "refresh-baseline")>] RefreshBaseline

/// Flags for `fshw dead-code`. Mirrors the standalone `test-prune dead-code`
/// CLI: `--entry` is repeatable and REPLACES the defaults when given;
/// `--include-tests` widens the report to test-file symbols. The standalone
/// CLI's `--verbose` (show why each symbol is unreachable) is driven by this
/// CLI's existing GLOBAL `-v/--verbose` flag — CommandTree rejects a command
/// flag that collides with a global, and the global already means "more detail".
type DeadCodeFlag =
    | [<CmdFlag(Description =
                    "Entry-point name pattern (repeatable; replaces the defaults: *.main, *.Program.*, *.Routes.*, *.Scheduler.*)",
                Repeatable = true)>] Entry of string
    | [<CmdFlag(Description = "Include symbols from test files in the report", Name = "include-tests")>] IncludeTests

/// Flags for `fshw findings`. See `Findings`.
[<RequireQualifiedAccess>]
type FindingsFlag =
    | [<CmdFlag(Description = "Print the versioned fshw-findings-v1 JSON document instead of the human answer")>] Json
    | [<CmdFlag(Description = "Wait for the daemon to finish checking the tree on disk, and retry a stale answer, until --timeout-sec. Without it, a daemon that is still working or holds a stale answer is refused (exit 4) at once")>] Wait
    | [<CmdFlag(Description = "Seconds --wait may take before refusing (default 300)", Name = "timeout-sec")>] TimeoutSec of
        int

/// Flags for `fshw explain`. See `Explain`.
[<RequireQualifiedAccess>]
type ExplainFlag =
    | [<CmdFlag(Description = "Print the selection as a JSON document instead of the human answer")>] Json

/// `findings --wait`'s default bound.
[<Literal>]
let DefaultFindingsTimeoutSec = 300

/// Flags for `fshw insights`. See `Insights`.
[<RequireQualifiedAccess>]
type InsightsFlag =
    | [<CmdFlag(Description =
                    "Read run directories from here instead of this checkout's .fshw/test-runs (another checkout's, say)",
                Name = "runs-dir")>] RunsDir of string
    | [<CmdFlag(Description = "Slowest classes listed per project (default 10)")>] Top of int
    | [<CmdFlag(Description = "Recent greens a regression is judged against (default 5)",
                Name = "last-greens",
                Short = "g")>] LastGreens of int
    | [<CmdFlag(Description = "Print the report as one JSON object: the run, its projects' insights, the load-sensitive classes")>] Json
    | [<CmdFlag(Description = "Report on this run (its id under .fshw/test-runs) instead of the newest", Short = "i")>] Run of
        string

/// Flags for `fshw runs`. See `RunsReport`.
[<RequireQualifiedAccess>]
type RunsFlag =
    | [<CmdFlag(Description = "Only runs started since then: a span back from now (90m, 6h, 7d) or a date (2026-11-29, 2026-11-29T06:00Z)")>] Since of
        string
    | [<CmdFlag(Description = "Print the records as JSON lines, one run per line, as .fshw/runs.jsonl holds them")>] Json

/// Flags for `fshw analytics`. See `OutcomeAnalytics`.
[<RequireQualifiedAccess>]
type AnalyticsFlag =
    | [<CmdFlag(Description = "Print the report as one fshw-analytics-v2 JSON object")>] Json
    | [<CmdFlag(Description = "Only records and shadow lines from the last N days (default: everything the store keeps)")>] Since of
        int
    | [<CmdFlag(Description = "Flaky and slow subjects listed (default 10)")>] Top of int
    | [<CmdFlag(Description =
                    "Read the outcome store in this directory (repeatable: the stores are read as a union, each finding naming its store). Default: this repository's box-wide one",
                Repeatable = true)>] Store of string
    | [<CmdFlag(Description =
                    "Read this shadow ledger (repeatable). Default: this checkout's, and that of every worktree the stores name",
                Name = "shadow-log",
                Repeatable = true)>] ShadowLog of string

/// Flags for `fshw audit`. See `RecordAudit`.
[<RequireQualifiedAccess>]
type AuditFlag =
    | [<CmdFlag(Description = "The CLEAN store: the outcome-store directory a from-scratch recompute filed (a check run with an empty FSHW_CACHE_HOME)")>] Clean of
        string
    | [<CmdFlag(Description =
                    "The cache home a from-scratch recompute ran under (its FSHW_CACHE_HOME); the clean store is this repository's store inside it",
                Name = "clean-home")>] CleanHome of string
    | [<CmdFlag(Description = "Audit this outcome store instead of this repository's box-wide one; a cache home's store (<home>/cache/outcomes/<ns>/v1) brings its evidence store")>] Store of
        string
    | [<CmdFlag(Description = "Audit this test-evidence store (for a --store that is not a cache home's outcome store; without one, test-evidence is NOT AUDITED, exit 3)")>] Evidence of
        string
    | [<CmdFlag(Description =
                    "A record kind to sample: check, options, options-inputs, options-portable, options-portable-inputs, format, testprune-analysis, analyze, test, test-evidence, or all (repeatable or comma-separated; default: check; an unknown kind is a usage error)",
                Repeatable = true)>] Kind of string
    | [<CmdFlag(Description = "Keys audited per kind (default 200; 0 audits every key both stores hold)")>] Sample of
        int
    | [<CmdFlag(Description = "Sampling seed: the same seed over the same stores audits the same records (default fshw-audit)")>] Seed of
        string
    | [<CmdFlag(Description = "Audit exactly this record key, whatever its kind (repeatable)", Repeatable = true)>] Key of
        string
    | [<CmdFlag(Description = "Sample keys that have an input of this label first", Name = "prefer-input")>] PreferInput of
        string
    | [<CmdFlag(Description = "Print the report as one fshw-audit-v1 JSON object")>] Json
    | [<CmdFlag(Description = "Also write the fshw-audit-v1 JSON report to this file")>] Out of string
    | [<CmdFlag(Description =
                    "Also report LOOKUP AGREEMENT from this shadow log (a checkout's .fshw/shadow/lookup-verdict.jsonl; repeatable): daemon-green publications the lookup answered green, and lookup greens on daemon reds",
                Name = "shadow-log",
                Repeatable = true)>] ShadowLog of string

/// `--repository`: act on the repository host and every worktree it serves.
type RepositoryFlag =
    | [<CmdFlag(Description = "Act on the repository host and every worktree it serves, not only this worktree")>] Repository

type Command =
    | [<CmdExample("", "--no-cache"); Cmd("Start the daemon")>] Start
    | [<CmdExample("", "--repository"); Cmd("Stop the daemon (in host mode: detach this worktree)")>] Stop of
        RepositoryFlag list
    | [<CmdExample("", "--run-once");
        Cmd("Run all checks. The fast inner loop — the tests are IMPACT-FILTERED, so a green says nothing you changed broke anything the selector chose to look at, NOT that the whole suite is green. `confirm` runs the same checks unfiltered when you need that stronger claim")>] Check of
        RunFlag list
    /// Run the full suite and CONFIRM THAT `check` TOLD THE TRUTH. Same checks as
    /// `check`, but the tests run UNFILTERED — and the verdict is refused unless they
    /// actually did, because a merge is a correctness claim and cannot rest on a
    /// heuristic selection.
    ///
    /// Every disagreement between the two is a BUG in one of them:
    ///
    ///   * failed here, never selected by `check` → the SELECTOR missed a test. A
    ///     TestPrune bug, not a test bug.
    ///   * passed here, but `check` says failed → a stale ledger entry, a flake, or a
    ///     test-isolation defect that only passes because another test set up the state
    ///     it depends on. There, `check` is the honest one.
    ///
    /// `--run-once` runs it WITHOUT a daemon, which is how CI must invoke it: a merge
    /// verdict reachable only over a socket is one CI cannot ask for.
    ///
    /// `--fresh` launches a new full-suite run on a tree that has not moved, where a
    /// plain `confirm` answers from the evidence an earlier run earned. See
    /// `CheckVerdict.Freshness`.
    ///
    /// `--from-records` takes each project with a graded full green at its current key from
    /// that record, and runs every other project whole (FSHW-204).
    | [<CmdExample("", "--run-once", "--fresh", "--from-records");
        Cmd("Run the FULL suite and confirm `check` told the truth.\n"
            + "Any disagreement is a BUG:\n"
            + "  failed here, not selected by check  → the selector MISSED a test\n"
            + "  passed here, but check says failed  → a stale red, a flake, or a\n"
            + "                                        test that only passes with company\n"
            + "Refuses a green verdict from anything less than the full suite (exit 3).\n"
            + "An unchanged tree is answered from the evidence already earned: nothing runs,\n"
            + "and the output says `reused` with the run that earned it. --fresh runs it again. --from-records\n"
            + "takes each project with a green full run on record at its inputs and runs the rest.")>] Confirm of
        ConfirmFlag list
    /// Read `.fshw/verdict.json` and report whether it still applies to the tree on
    /// disk. Touches NO socket, starts no daemon, triggers no run, so reading cannot
    /// perturb what it measures (see the `Verdict` module).
    ///
    /// A CONVENIENCE over the file, not a second source of truth: it prints the same
    /// verdict the check wrote, plus the one judgement a consumer must not get wrong —
    /// does this verdict describe the tree I have?
    | [<Cmd("Report the last check's verdict and whether it still applies to the current tree (reads .fshw/verdict.json; never contacts the daemon)")>] Verdict
    | [<CmdExample("--filter-class *CryptoTests*", "--filter-trait Category=Browser");
        Cmd("Rerun tests with an xUnit v3 --filter-class / --filter-trait slice", Name = "test-rerun")>] TestRerun of
        RerunFlag list
    | [<CmdExample("", "--run-once"); Cmd("Format code")>] Format of RunFlag list
    | [<CmdArg("plugin name (optional)", FieldIndex = 0);
        CmdExample("", "build", "test-prune", "--repository");
        Cmd("Show current status")>] Status of plugin: string option * flags: RepositoryFlag list
    | [<Cmd("Scan for file changes")>] Scan
    | [<CmdExample("", "--json --wait");
        Cmd("The warm daemon's analyzer findings, with codes, as an answer about the tree on disk or not at all. Never starts a daemon (exit 5), never triggers a run; refuses a stale answer (exit 4) or an incomplete one (exit 2). Exit 0 clean, 1 failing findings, 6 refused")>] Findings of
        FindingsFlag list
    | [<Cmd("Run only the configured analyzers on the tree on disk, as strictly as check does: no build, no test, no daemon. Exit 0 clean, 1 with each finding (file, line, code), anything else when it could not finish. Refused beside a running daemon (exit 2)")>] Analyze
    | [<Cmd("Invalidate cached task results without stopping the daemon")>] Invalidate
    | [<CmdArg("plugin name");
        CmdExample("build", "test-prune");
        Cmd("Force a plugin to re-run, clearing its cached state")>] Rerun of pluginName: string
    | [<Cmd("Generate initial config")>] Init
    | [<Cmd("Configuration commands")>] Config of ConfigCommand
    | [<Cmd("Coverage commands")>] Coverage of CoverageCommand
    | [<CmdExample("", "--include-tests", "--entry *.Cli.* --entry *.Worker.*");
        Cmd("Report unreachable symbols from entry points (TestPrune dead-code analysis over the daemon DB)",
            Name = "dead-code")>] DeadCode of DeadCodeFlag list
    | [<CmdArg("changed file (repo-relative or absolute)", FieldIndex = 0);
        CmdExample("src/Lib/Thing.fs", "src/Lib/Thing.fs --json");
        Cmd("Explain why editing a file selects the tests it selects: the classes a symbol-free edit to it runs, by project, its symbols that pull in the most tests, and the alwaysClasses every filtered run carries (reads the impact index; never contacts the daemon)")>] Explain of
        file: string *
        flags: ExplainFlag list
    | [<CmdExample("", "--runs-dir ../other/.fshw/test-runs", "--top 5");
        Cmd("Where the newest test run spent its wall clock: slowest classes, serial tail, budget headroom, regressions vs recent greens, load sensitivity (reads .fshw/test-runs; never contacts the daemon)")>] Insights of
        InsightsFlag list
    | [<CmdExample("", "--since 24h", "--since 2026-11-29 --json");
        Cmd("One record per check and confirm run: trigger, wall and queue time, time per phase, tests run and reused, each project's CPU and peak memory, and why a red was red (reads .fshw/runs.jsonl; never contacts the daemon)")>] Runs of
        RunsFlag list
    | [<CmdExample("", "--json", "--since 7");
        Cmd("Flaky, slow and trust analytics over the outcome store and the shadow ledger: input sets recorded both green and red, duration percentiles, reds later green on identical inputs, runs a lookup would have answered, shadow agreement by day (reads the store; never contacts the daemon)")>] Analytics of
        AnalyticsFlag list
    | [<CmdExample("--clean-home /tmp/clean",
                   "--clean-home /tmp/clean --sample 0 --json",
                   "--clean /tmp/clean/store --key ak1:...");
        Cmd("Clean-recompute audit (ADR-059 §35): compare the records this repository's outcome store holds with the records a from-scratch recompute filed under the SAME keys; a difference is a key that missed an input. Seeded sample per kind, exit 0 agree, 1 mismatch, 3 nothing compared or a kind not audited, 2 usage (reads both stores; never contacts the daemon)")>] Audit of
        AuditFlag list
    | [<Cmd("Report memory headroom and the fshw daemons recorded under this repository and its .workspaces. Report only: stops nothing, deletes nothing, never contacts a daemon")>] Headroom
    | [<Cmd("Install fish completions")>] Completions
    | [<CmdArg("worktree root");
        Cmd("Run the repository host for the repository containing <root> (launched on demand when `repositoryHost` is enabled)")>] Host of
        root: string

type GlobalFlag =
    | [<CmdFlag(Short = "v", Description = "Enable debug-level logging")>] Verbose
    | [<CmdFlag(Description = "Set log level: error|warning|info|debug")>] LogLevel of string
    | [<CmdFlag(Description = "Disable on-disk task result cache")>] NoCache
    | [<CmdFlag(Description = "A daemon this command starts launches no test run it owes until check or confirm asks for one (test-rerun always starts its daemon so)")>] HoldOwedRuns
    | [<CmdFlag(Description = "Treat warnings as non-fatal (errors still fail)")>] NoWarnFail
    | [<CmdFlag(Short = "q", Description = "Compact one-line-per-plugin output")>] Compact
    | [<CmdFlag(Short = "a", Description = "Agent-friendly parseable output with next-step hint")>] Agent
    | [<CmdFlag(Description = "Human output even where .fshw.json sets \"agent\": true")>] NoAgent

let globalSpec =
    CommandReflection.fromUnionWithGlobalsAndEnv<Command, GlobalFlag>
        "FsHotWatch — F# file watcher daemon"
        "FS_HOT_WATCH"

let commandTree = globalSpec.Tree

let cliName = "fshw"

/// How a verb behaves in agent mode (see `AgentEnvelope`).
[<RequireQualifiedAccess>]
type AgentGate =
    /// `check` / `confirm`: run with the human output sent to the transcript, then
    /// report the verdict on disk, when it is this run's answer.
    | VerdictAfterRun
    /// `verdict`: read the report and print the envelope. Nothing is rendered.
    | VerdictRead
    /// The verb's own output, cleaned, is its answer.
    | OwnOutput
    /// Never gated: `start` (the daemon's own process, whose stderr is its log), and the
    /// verbs whose output is the product a person or a file asked for.
    | Ungated

/// The agent gate of `command`. Total, so a new verb is classified by an explicit edit.
let internal agentGateFor (command: Command) : AgentGate =
    match command with
    | Command.Check _
    | Command.Confirm _ -> AgentGate.VerdictAfterRun
    | Command.Verdict -> AgentGate.VerdictRead
    | Command.Stop _
    | Command.TestRerun _
    | Command.Format _
    | Command.Status _
    | Command.Scan
    | Command.Analyze
    | Command.Invalidate
    | Command.Rerun _
    | Command.Config _
    | Command.Coverage _
    | Command.Insights _
    | Command.Runs _
    | Command.Headroom
    | Command.Audit _
    | Command.Analytics _ -> AgentGate.OwnOutput
    | Command.Start
    | Command.Init
    // `findings` prints the answer a caller asked for, JSON with `--json`.
    | Command.Findings _
    | Command.DeadCode _
    | Command.Explain _
    | Command.Completions
    | Command.Host _ -> AgentGate.Ungated

/// The verb as the CLI spells it, for the agent envelope's `command`.
let internal commandToken (command: Command) : string =
    match command with
    | Command.Start -> "start"
    | Command.Stop _ -> "stop"
    | Command.Check _ -> "check"
    | Command.Confirm _ -> "confirm"
    | Command.Verdict -> "verdict"
    | Command.TestRerun _ -> "test-rerun"
    | Command.Format _ -> "format"
    | Command.Status _ -> "status"
    | Command.Scan -> "scan"
    | Command.Findings _ -> "findings"
    | Command.Analyze -> "analyze"
    | Command.Invalidate -> "invalidate"
    | Command.Rerun _ -> "rerun"
    | Command.Init -> "init"
    | Command.Config _ -> "config"
    | Command.Coverage _ -> "coverage"
    | Command.DeadCode _ -> "dead-code"
    | Command.Insights _ -> "insights"
    | Command.Runs _ -> "runs"
    | Command.Analytics _ -> "analytics"
    | Command.Audit _ -> "audit"
    | Command.Explain _ -> "explain"
    | Command.Headroom -> "headroom"
    | Command.Completions -> "completions"
    | Command.Host _ -> "host"

/// Where `fshw insights` reads runs from, and how it reports: `--runs-dir` (default this
/// checkout's `.fshw/test-runs`), `--top`, `--last-greens`, and each configured project's
/// `timeoutSec` as its budget.
let internal insightsSetup
    (repoRoot: string)
    (config: DaemonConfiguration)
    (flags: InsightsFlag list)
    : string * FsHotWatch.TestPrune.Insights.Options =
    let runsDir =
        flags
        |> List.tryPick (function
            | InsightsFlag.RunsDir d -> Some(Path.GetFullPath d)
            | _ -> None)
        |> Option.defaultWith (fun () -> FsHotWatch.Ctrf.reportsDir repoRoot)

    let defaults = FsHotWatch.TestPrune.Insights.Options.defaults

    runsDir,
    { Top =
        flags
        |> List.tryPick (function
            | InsightsFlag.Top n -> Some n
            | _ -> None)
        |> Option.defaultValue defaults.Top
      LastGreens =
        flags
        |> List.tryPick (function
            | InsightsFlag.LastGreens n -> Some n
            | _ -> None)
        |> Option.defaultValue defaults.LastGreens
      Budgets =
        config.Tests
        |> Option.map (fun t ->
            t.Projects
            |> List.choose (fun p -> p.TimeoutSec |> Option.map (fun s -> p.Project, s))
            |> Map.ofList)
        |> Option.defaultValue Map.empty
      Run =
        flags
        |> List.tryPick (function
            | InsightsFlag.Run id -> Some id
            | _ -> None) }

/// What `fshw analytics` reads and how it reports.
type internal AnalyticsSetup =
    {
        /// The outcome stores: every `--store`, in order, each once; else this repository's box-wide one.
        Stores: FsHotWatch.Core.NonEmpty<OutcomeAnalytics.StoreSource>
        /// `--shadow-log`s; `None` discovers them from the store (`shadowLogsFor`).
        ShadowLogs: string list option
        /// `--since N`: `now` minus N days.
        Since: DateTimeOffset option
        Top: int
        Json: bool
    }

let internal analyticsSetup (now: DateTimeOffset) (repoRoot: string) (flags: AnalyticsFlag list) : AnalyticsSetup =
    let logs =
        flags
        |> List.choose (function
            | AnalyticsFlag.ShadowLog p -> Some(Path.GetFullPath p)
            | _ -> None)

    { Stores =
        flags
        |> List.choose (function
            | AnalyticsFlag.Store d -> Some(OutcomeAnalytics.StoreSource.ofPath d)
            | _ -> None)
        |> List.distinct
        |> FsHotWatch.Core.NonEmpty.ofList
        |> Option.defaultWith (fun () ->
            { Head = OutcomeAnalytics.StoreSource.ofPath (FsHotWatch.OutcomeStore.directoryFor repoRoot)
              Tail = [] })
      ShadowLogs = if logs.IsEmpty then None else Some logs
      Since =
        flags
        |> List.tryPick (function
            | AnalyticsFlag.Since days -> Some(now.AddDays(-(float days)))
            | _ -> None)
      Top =
        flags
        |> List.tryPick (function
            | AnalyticsFlag.Top n -> Some n
            | _ -> None)
        |> Option.defaultValue 10
      Json = List.contains AnalyticsFlag.Json flags }

/// `fshw audit`'s flags as an audit request.
let internal auditRequest (flags: AuditFlag list) : FsHotWatch.RecordAudit.Request =
    let pick f = flags |> List.tryPick f
    let all f = flags |> List.choose f

    { Clean =
        pick (function
            | AuditFlag.Clean d -> Some d
            | _ -> None)
      CleanHome =
        pick (function
            | AuditFlag.CleanHome d -> Some d
            | _ -> None)
      Store =
        pick (function
            | AuditFlag.Store d -> Some d
            | _ -> None)
      Evidence =
        pick (function
            | AuditFlag.Evidence d -> Some d
            | _ -> None)
      Kinds =
        all (function
            | AuditFlag.Kind k -> Some k
            | _ -> None)
      Sample =
        pick (function
            | AuditFlag.Sample n -> Some n
            | _ -> None)
      Seed =
        pick (function
            | AuditFlag.Seed s -> Some s
            | _ -> None)
      Keys =
        all (function
            | AuditFlag.Key k -> Some k
            | _ -> None)
      PreferInput =
        pick (function
            | AuditFlag.PreferInput l -> Some l
            | _ -> None)
      ShadowLogs =
        all (function
            | AuditFlag.ShadowLog l -> Some l
            | _ -> None) }

/// `fshw audit`'s flags, resolved against `repoRoot`; Error names what is wrong with them.
let internal auditSetup (repoRoot: string) (flags: AuditFlag list) =
    FsHotWatch.RecordAudit.resolve repoRoot (auditRequest flags)

/// `fshw audit`: the exit code of the audit `flags` describe (2 for flags that describe none).
let internal runAudit (repoRoot: string) (flags: AuditFlag list) : int =
    FsHotWatch.RecordAudit.runRequest
        repoRoot
        (auditRequest flags)
        (List.contains AuditFlag.Json flags)
        (flags
         |> List.tryPick (function
             | AuditFlag.Out p -> Some p
             | _ -> None))
        (printfn "%s")
        (eprintfn "fshw %s")

let private isRunOnce = List.contains RunOnce

let private confirmsRunOnce = List.contains ConfirmFlag.RunOnce

/// Which run a `confirm` with these flags may grade, or why they name none.
let internal freshnessOf (flags: ConfirmFlag list) : Result<CheckVerdict.Freshness, string> =
    match List.contains ConfirmFlag.Fresh flags, List.contains ConfirmFlag.FromRecords flags with
    | true, true ->
        Error "--fresh runs every project and --from-records takes projects from their records: give one of them"
    | true, false -> Ok CheckVerdict.Freshness.RequireNewRun
    | false, true -> Ok CheckVerdict.Freshness.RecordedOrNewRun
    | false, false -> Ok CheckVerdict.Freshness.MayReuse

/// `confirm`'s last word on traces: warn when the verdict this invocation wrote (since
/// `since`) was graded by a run that recorded no traces although `tests.traces` asks for
/// them (`ConfirmTraces`). The exit code is the verdict's alone.
let private warnUnrecordedTraces (repoRoot: string) (config: DaemonConfiguration) (since: DateTime) =
    let verdictPath = Path.Combine(repoRoot, Verdict.RelativePath)

    match config.Tests with
    | Some tests when File.Exists verdictPath && File.GetLastWriteTimeUtc verdictPath >= since ->
        match Verdict.read repoRoot with
        | Verdict.Reading.Found verdict when verdict.Command = Verdict.Command.Confirm ->
            // A project taken from another run's record launched no test here to trace.
            let reused =
                verdict.Suites
                |> List.filter (fun suite -> Option.isSome suite.ReusedFrom)
                |> List.map _.Project
                |> Set.ofList

            let participating =
                tests.Projects
                |> List.filter (fun p -> p.Traces && not (reused.Contains p.Project))
                |> List.map _.Project

            ConfirmTraces.check repoRoot tests.Traces participating verdict.RunId
            |> Option.iter UI.warn
        | _ -> ()
    | _ -> ()

/// How a command came by the daemon it talks to.
[<RequireQualifiedAccess>]
type EnsureOutcome =
    /// One was already serving this worktree, and it was kept.
    | Reused
    /// This command started it (or replaced one it could not reuse).
    | Started
    /// None serves.
    | Failed

module EnsureOutcome =
    /// Whether a daemon serves after the attempt.
    let serves (outcome: EnsureOutcome) = outcome <> EnsureOutcome.Failed

    /// The outcome of starting one: `Started` when it came up.
    let ofStart (up: bool) =
        if up then EnsureOutcome.Started else EnsureOutcome.Failed

/// Whether `command` ends the daemon it came by as `outcome`. The one-shot verbs
/// (`confirm`, `test-rerun`, `format`, `rerun <plugin>`, `invalidate`) do, and only a
/// daemon they started: left running, that daemon keeps watching the tree and rebuilds and
/// re-tests the workspace whenever files change after the command returned
/// (AUTOMATION-1198). A daemon that was already running is someone's warm daemon, `check`
/// is the warm inner loop, and `start`/`scan` exist to bring one up.
///
/// `window` is the idle window the environment gave the daemon (`DaemonLink.EnvironmentWindow`).
/// With one, `test-rerun`, `format` and `rerun` leave the daemon to it: whoever set it asked
/// for a warm daemon between commands, and it or the pressure floor ends the daemon (FSHW-214).
/// A `rerun` the daemon refused passes `None`: it leaves no daemon it started (FSHW-217).
let internal releasesDaemon
    (window: FsHotWatch.IdleExit.PositiveMinutes option)
    (command: Command)
    (outcome: EnsureOutcome)
    : bool =
    match command, outcome with
    | Confirm flags, EnsureOutcome.Started -> not (List.contains ConfirmFlag.KeepDaemon flags)
    | TestRerun _, EnsureOutcome.Started
    | Format _, EnsureOutcome.Started
    | Rerun _, EnsureOutcome.Started -> window.IsNone
    | Invalidate, EnsureOutcome.Started -> true
    | _ -> false

/// What came of asking to stop a daemon this verb started.
[<RequireQualifiedAccess>]
type ReleaseOutcome =
    /// Stopped, or detached.
    | Released
    /// Left running for another client, named here.
    | Kept of who: string

/// End the daemon a one-shot verb started, unless another run is in flight on this repo.
/// A `check` that reused the daemon while this command ran holds a run claim
/// (`RunClaim`) until it finishes, and releasing would stop its daemon under it; the daemon
/// is then that run's to keep. This command's own claim is released before this is
/// reached, so every claim held here is another run's.
let internal releaseUnlessShared (repoRoot: string) (release: unit -> ReleaseOutcome) : unit =
    match RunClaim.live repoRoot with
    | [] ->
        match release () with
        | ReleaseOutcome.Released -> ()
        | ReleaseOutcome.Kept who -> eprintfn $"  Leaving the daemon running: another client is using it (%s{who})."
    | others ->
        let users = others |> List.map RunClaim.describe |> String.concat "; "
        eprintfn $"  Leaving the daemon running: another run is using it (%s{users})."

/// The run mode a command's in-process host is constructed with. `--run-once`
/// scans, settles and exits, so its host is `OneShot` and constructs no file
/// watcher; every persistent command keeps `Watching`.
let internal runModeFor (command: Command) : Daemon.RunMode =
    match command with
    | Check flags
    | Format flags when isRunOnce flags -> Daemon.RunMode.OneShot
    | Confirm flags when confirmsRunOnce flags -> Daemon.RunMode.OneShot
    // The only host `test-rerun` builds in-process is a one-shot one (`RunRequestedOnly`);
    // otherwise it talks to a daemon started by its own `start`.
    | TestRerun _ -> Daemon.RunMode.OneShot
    | Analyze -> Daemon.RunMode.OneShot
    | _ -> Daemon.RunMode.Watching

/// The log sink this process installs before any work, so its lines and every
/// diagnostic that names "the log" agree on one file: `DaemonLog.file`.
///
/// - An in-process host (`OneShot`) tees its lines to stderr and to the file a daemon
///   here would write. A `test-rerun` that asks a running daemon instead adds its few
///   client lines to that daemon's file.
/// - A daemon whose launcher redirected its stderr names that file (`launchedLog`,
///   read from `DaemonLog.LaunchedEnvVar`) and keeps writing stderr, which IS the file.
/// - Anything else installs none: its lines are on its own stderr.
let internal processLogSink
    (command: Command)
    (root: string)
    (config: DaemonConfiguration)
    (launchedLog: string option)
    : Logging.LogSink option =
    match runModeFor command, command, launchedLog with
    | Daemon.RunMode.OneShot, _, _ -> Some(Logging.teeSink (DaemonLog.file root config.LogDir) Logging.logLevel)
    | Daemon.RunMode.Watching, Start, Some path -> Some(Logging.stderrInto path Logging.logLevel)
    | Daemon.RunMode.Watching, _, _ -> None

/// Pick a render mode from the global `--agent` / `--compact` flags. `--agent`
/// wins when both are set.
let private pickMode (agentMode: bool) (compactMode: bool) : ProgressRenderer.RenderMode =
    if agentMode then ProgressRenderer.Agent
    elif compactMode then ProgressRenderer.Compact
    else ProgressRenderer.Verbose

let private renderLines mode warningsAreFailures statuses =
    ProgressRenderer.renderAll mode warningsAreFailures System.DateTime.UtcNow statuses

let private renderBlock mode warningsAreFailures statuses =
    renderLines mode warningsAreFailures statuses |> String.concat "\n"

/// Compute the launch command for re-starting the daemon. Returns (exe, argPrefix),
/// where argPrefix is prepended to "start" — the spawn becomes `exe argPrefix start`.
///
/// `processPath` is `Environment.ProcessPath` and `entryAssemblyDll` is
/// `Assembly.GetEntryAssembly().Location` (passed in so this stays pure/testable).
///
/// The `dotnet <dll>` case spawns THAT SAME dll rather than reconstructing
/// `tool run fshw`, which would silently launch the PINNED tool instead of the running
/// build. The published tool also resolves a real dll path, so it takes the same branch
/// — equivalent, with no tool-resolution indirection.
let computeLaunchCommand (processPath: string) (entryAssemblyDll: string option) : string * string =
    let lowerPath = processPath.ToLowerInvariant()
    let isDotnet = lowerPath.EndsWith("dotnet") || lowerPath.EndsWith("dotnet.exe")

    if not isDotnet then
        // Native single-file exe — launch it directly.
        (processPath, "")
    else
        match entryAssemblyDll with
        | Some dll when
            not (String.IsNullOrWhiteSpace dll)
            && dll.ToLowerInvariant().EndsWith(".dll")
            && File.Exists dll
            ->
            // Quoted: the path may contain spaces, and the caller appends `start`.
            (processPath, $"\"%s{dll}\" ")
        | _ ->
            // No usable entry-assembly path (single-file / shim) — fall back to the
            // tool-run form so the published tool still launches.
            (processPath, $"tool run %s{cliName} ")

/// Walk up from startDir to the nearest checkout root: a jj directory or either Git
/// repository shape (a `.git` directory, or a linked worktree's `.git` pointer file).
/// `RepositoryIdentity.isCheckoutRoot` decides, so the root found here and the identity
/// later resolved from it read every `.git` file the same way.
let findRepoRoot (startDir: string) =
    let rec walk (dir: string) =
        if RepositoryIdentity.isCheckoutRoot dir then
            Some dir
        else
            let parent = Directory.GetParent(dir)
            if isNull parent then None else walk parent.FullName

    walk startDir

/// Compute a deterministic pipe name from repo root path.
let computePipeName (repoRoot: string) =
    let hash = SHA256.HashData(Encoding.UTF8.GetBytes(repoRoot))
    let short = Convert.ToHexStringLower(hash).Substring(0, 12)
    $"fshw-{short}"

/// Injectable file system operations for testability.
type FileOps =
    {
        FileExists: string -> bool
        ReadAllText: string -> string
        WriteAllText: string -> string -> unit
        DeleteFile: string -> unit
        CreateDirectory: string -> unit
        /// When `path` was last written (UTC). The stale-daemon kill reads it off
        /// `.fshw/daemon.pid`: the daemon writes that file after it starts, so it bounds
        /// the start time of the process that wrote it.
        LastWriteTimeUtc: string -> DateTime
    }

/// Default file system operations.
let defaultFileOps: FileOps =
    { FileExists = File.Exists
      ReadAllText = File.ReadAllText
      WriteAllText = fun path content -> File.WriteAllText(path, content)
      DeleteFile = File.Delete
      CreateDirectory = fun path -> Directory.CreateDirectory(path) |> ignore
      LastWriteTimeUtc = File.GetLastWriteTimeUtc }

/// Injectable process operations for testability.
type ProcessOps =
    {
        GetProcessById: int -> System.Diagnostics.Process
        KillProcess: System.Diagnostics.Process -> unit
        WaitForExit: System.Diagnostics.Process -> int -> bool
        /// When the OS started `proc` (UTC). Raises when it cannot be read.
        StartTimeUtc: System.Diagnostics.Process -> DateTime
    }

/// Default process operations.
let defaultProcessOps: ProcessOps =
    { GetProcessById = System.Diagnostics.Process.GetProcessById
      KillProcess = fun proc -> proc.Kill()
      WaitForExit = fun proc timeout -> proc.WaitForExit(timeout)
      StartTimeUtc = fun proc -> proc.StartTime.ToUniversalTime() }

/// The production daemon launch: background `exe toolPrefix extraArgs start` with its
/// output appended to `logFile`, in a new session and process group of its own, so the
/// daemon outlives both this CLI and anything that signals this CLI's group.
/// Raises when the launch itself fails; see `DetachedLaunch`.
let launchDaemonProcess (exe: string) (toolPrefix: string) (repoRoot: string) (extraArgs: string) (logFile: string) =
    DetachedLaunch.launch repoRoot (DetachedLaunch.daemonShellCommand exe toolPrefix extraArgs logFile)

/// Injectable IPC operations for testability.
type IpcOps =
    {
        Shutdown: string -> Async<string>
        /// Stop the daemon only if the caller is its sole user: the daemon decides, and
        /// answers `ReleaseReply`.
        ReleaseIfSole: string -> Async<string>
        /// Request a scan on `pipe`, held through the run claim of the invocation named,
        /// if any (`ScanFor`); with none the scan is the daemon's (`Scan`).
        Scan: string -> string option -> Async<string>
        ScanStatus: string -> Async<string>
        GetStatus: string -> Async<string>
        GetPluginStatus: string -> string -> Async<string>
        RunCommand: string -> string -> string -> Async<string>
        /// `RunCommand` on `pipe` on behalf of the invocation named: what the command asks
        /// for is held through that invocation's run claim, not only its connection
        /// (`RunCommandFor`). Arguments: pipe, invocation id, command name, args JSON.
        RunCommandFor: string -> string -> string -> string -> Async<string>
        GetDiagnostics: string -> string -> Async<string>
        WaitForScan: string -> int64 -> Async<string>
        WaitForComplete: string -> int -> Async<string>
        /// `WaitForRest` on `pipe`: `"rest"` once the daemon owns no work, `"busy: …"` at
        /// the bound (`<= 0`: answer at once). The reader's wait; starts nothing.
        WaitForRest: string -> int -> Async<string>
        TriggerBuild: string -> Async<string>
        FormatAll: string -> Async<string>
        RerunPlugin: string -> string -> Async<string>
        Invalidate: string -> Async<string>
        IsRunning: string -> bool
        LaunchDaemon: string -> string -> string -> unit
    }

/// Default IPC operations using the real IpcClient.
let defaultIpcOps: IpcOps =
    { Shutdown = fun pipe -> IpcClient.shutdownAs pipe (FsHotWatch.DaemonStop.StopClient.current ())
      ReleaseIfSole = fun pipe -> IpcClient.releaseIfSoleAs pipe (FsHotWatch.DaemonStop.StopClient.current ())
      Scan =
        fun pipeName invocation ->
            match invocation with
            | Some id -> IpcClient.scanFor pipeName id
            | None -> IpcClient.scan pipeName
      ScanStatus = IpcClient.scanStatus
      GetStatus = IpcClient.getStatus
      GetPluginStatus = IpcClient.getPluginStatus
      RunCommand = IpcClient.runCommand
      RunCommandFor = IpcClient.runCommandFor
      GetDiagnostics = IpcClient.getDiagnostics
      WaitForScan = IpcClient.waitForScan
      WaitForComplete = IpcClient.waitForComplete
      WaitForRest = IpcClient.waitForRest
      TriggerBuild = IpcClient.triggerBuild
      FormatAll = IpcClient.formatAll
      RerunPlugin = IpcClient.rerunPlugin
      Invalidate = IpcClient.invalidate
      IsRunning = IpcClient.isRunning
      LaunchDaemon =
        fun repoRoot extraArgs logFile ->
            let entryDll =
                System.Reflection.Assembly.GetEntryAssembly()
                |> Option.ofObj
                |> Option.map (fun a -> a.Location)

            let (exe, toolPrefix) = computeLaunchCommand Environment.ProcessPath entryDll
            launchDaemonProcess exe toolPrefix repoRoot extraArgs logFile }

/// `ipc` with every pipe name passed through `resolve` at the moment of the call, not
/// once up front. A client that restarts a daemon started under another TMPDIR probes for
/// the replacement it launched, which records a different socket than the one it replaced:
/// a name resolved once still points at the old daemon's socket, and the client waits out
/// its startup timeout against a daemon that is already serving.
let internal resolvingIpcOps (resolve: string -> string) (ipc: IpcOps) : IpcOps =
    { Shutdown = fun pipe -> ipc.Shutdown(resolve pipe)
      ReleaseIfSole = fun pipe -> ipc.ReleaseIfSole(resolve pipe)
      Scan = fun pipe invocation -> ipc.Scan (resolve pipe) invocation
      ScanStatus = fun pipe -> ipc.ScanStatus(resolve pipe)
      GetStatus = fun pipe -> ipc.GetStatus(resolve pipe)
      GetPluginStatus = fun pipe plugin -> ipc.GetPluginStatus (resolve pipe) plugin
      RunCommand = fun pipe name args -> ipc.RunCommand (resolve pipe) name args
      RunCommandFor = fun pipe id name args -> ipc.RunCommandFor (resolve pipe) id name args
      GetDiagnostics = fun pipe filter -> ipc.GetDiagnostics (resolve pipe) filter
      WaitForScan = fun pipe after -> ipc.WaitForScan (resolve pipe) after
      WaitForComplete = fun pipe timeoutMs -> ipc.WaitForComplete (resolve pipe) timeoutMs
      WaitForRest = fun pipe bound -> ipc.WaitForRest (resolve pipe) bound
      TriggerBuild = fun pipe -> ipc.TriggerBuild(resolve pipe)
      FormatAll = fun pipe -> ipc.FormatAll(resolve pipe)
      RerunPlugin = fun pipe plugin -> ipc.RerunPlugin (resolve pipe) plugin
      Invalidate = fun pipe -> ipc.Invalidate(resolve pipe)
      IsRunning = fun pipe -> ipc.IsRunning(resolve pipe)
      LaunchDaemon = ipc.LaunchDaemon }

/// The IPC to `repoRoot`'s own daemon: each call reaches the socket the live daemon
/// recorded in `.fshw/daemon.endpoint`, whatever this process's TMPDIR says.
let internal worktreeIpcOps (repoRoot: string) : IpcOps =
    resolvingIpcOps (DaemonEndpoint.resolve FsHotWatch.RepositoryHost.processAlive repoRoot) defaultIpcOps

/// Where `fshw completions` writes its fish completion script.
///
/// Resolved HERE rather than left to `CommandTree.FishCompletions.writeToFile`, which
/// hardcodes `~/.config/fish/completions`. Two measurements (.NET 10, macOS) say that is
/// the wrong destination often enough to own the decision locally:
///
///   * **fish reads `$XDG_CONFIG_HOME/fish` when that variable is set**, falling back to
///     `~/.config/fish` only when it is not. Writing to the fallback unconditionally means
///     that on a machine which sets `XDG_CONFIG_HOME`, fshw wrote a completions file into a
///     directory fish never reads — the command reported success and the completions
///     silently did not work.
///   * **`Environment.GetFolderPath SpecialFolder.UserProfile` returns `""`** — not the
///     home directory, and not an exception — when `HOME` is unset. `Path.Combine` then
///     produces the RELATIVE path `.config/fish/completions`, so the write lands in
///     whatever the current working directory happens to be. A tool that scatters a
///     `.config/` tree into the user's repo on a misconfigured shell is worse than one
///     that refuses, so this returns `Error` instead of a path it cannot justify.
///
/// Injectable by construction: `XDG_CONFIG_HOME` is the documented way to move a fish
/// config tree, so a caller that needs the write to land elsewhere — a test, a sandbox,
/// a packaging script — sets the same variable a fish user would.
let fishCompletionsDir () : Result<string, string> =
    match Environment.GetEnvironmentVariable "XDG_CONFIG_HOME" with
    | xdg when not (String.IsNullOrWhiteSpace xdg) -> Ok(Path.Combine(xdg, "fish", "completions"))
    | _ ->
        match Environment.GetFolderPath Environment.SpecialFolder.UserProfile with
        | home when String.IsNullOrWhiteSpace home ->
            Error
                "could not resolve a home directory (HOME is unset, and SpecialFolder.UserProfile \
                 resolved to an empty path). Set HOME, or set XDG_CONFIG_HOME to the fish config \
                 directory you want the completions written under."
        | home -> Ok(Path.Combine(home, ".config", "fish", "completions"))

/// Write the fish completion script for `cliName` and return where it landed.
/// Uses `FishCompletions.generateContent` — the pure half of CommandTree's API — so the
/// destination stays this module's decision rather than the library's.
let writeFishCompletions (tree: CommandTree<'Cmd>) (cliName: string) : Result<string, string> =
    fishCompletionsDir ()
    |> Result.map (fun dir ->
        Directory.CreateDirectory dir |> ignore
        let path = Path.Combine(dir, $"%s{cliName}.fish")
        File.WriteAllText(path, FishCompletions.generateContent tree cliName)
        path)

/// Unwrap nested AggregateException down to the most informative inner exception
/// so we don't print "One or more errors occurred. (...)" wrapping the real message.
let rec unwrapIpcException (ex: exn) : exn =
    match ex with
    | :? AggregateException as agg when agg.InnerExceptions.Count = 1 -> unwrapIpcException agg.InnerExceptions.[0]
    | :? AggregateException as agg when agg.InnerException <> null -> unwrapIpcException agg.InnerException
    | _ -> ex

/// The recovery-relevant cause of a failed IPC call. In particular, an OOM is not
/// itself evidence of bad framing: the CLI process can genuinely exhaust its heap.
[<RequireQualifiedAccess>]
type IpcFault =
    | CorruptedFrame of exn
    | ClientOutOfMemory of OutOfMemoryException
    /// The DAEMON exhausted memory serving this call — most often
    /// building a reply too large to represent, not running short of heap.
    ///
    /// Its own case because the old code had none, and a remote OOM therefore landed in
    /// `ClientOutOfMemory` and printed "the fshw CLI ran out of memory". That sentence
    /// is a diagnosis, and it sent seven consecutive investigations at the client:
    /// `DOTNET_GCConserveMemory` was set on the CLI, the box's free memory was measured
    /// and re-measured, and none of it could ever have mattered, because the process
    /// that failed was the other one.
    | DaemonOutOfMemory of exn
    | TimedOut of TimeoutException
    /// The daemon dropped the connection while the call was in flight —
    /// `StreamJsonRpc.ConnectionLostException`, raised when the pipe ends mid-request.
    /// This is the shape a daemon that EXITED takes once the CLI is already talking to
    /// it (a crash, an OOM killer, a `fshw stop` from another shell); a daemon that was
    /// already gone before the call presents as `TimedOut` instead, because
    /// `NamedPipeClientStream.ConnectAsync` retries every connect error it gets.
    | ConnectionLost of exn
    /// The daemon answered and does not have the method this CLI called —
    /// `StreamJsonRpc.RemoteMethodNotFoundException`, raised both for a method the
    /// remote target lacks entirely and for one whose signature no longer matches.
    /// That is a VERSION MISMATCH: a daemon started from a different fshw build.
    /// It is NOT a `RemoteInvocationException` — the two are siblings under
    /// `RemoteRpcException` — which is why it used to fall through to `Other`.
    | DaemonMethodMissing of exn
    /// The daemon's own RPC method raised, and the fault is not one of the
    /// corrupted-pipe/out-of-memory family reconstructed above: an ordinary daemon-side
    /// error (a plugin bug, a refused scan). The pipe is healthy and the daemon is
    /// alive, so nothing here is fixed by restarting it.
    | DaemonThrew of exn
    /// No evidence in the fault named a cause. Still carries a hint — see
    /// `ipcErrorHint`, which is TOTAL: an unclassified fault is the one case where the
    /// reader has the least to go on and needs the generic recovery steps most.
    | Other of exn

/// Which process an IPC fault was RAISED in. Not derivable from the exception once it
/// has crossed the wire: a daemon-side fault is reconstructed on this side from an
/// error payload, so it arrives as an ordinary local exception object and only the
/// CALLER knows where it came from.
[<RequireQualifiedAccess>]
type FaultOrigin =
    /// Thrown in this CLI process.
    | Client
    /// Reported by the daemon and rebuilt here from its error payload.
    | Daemon

/// StreamJsonRpc's header-delimited reader is the evidence that distinguishes an
/// absurd Content-Length allocation from an unrelated allocation failure in this
/// process. Kept as a pure seam because Exception.StackTrace cannot be constructed
/// portably in a unit test.
///
/// `origin` is the second piece of evidence, and it is the one a stack trace cannot
/// supply: a frame-reader trace proves a corrupted frame wherever it ran, but an OOM
/// with any OTHER trace is only attributable to a process by knowing which process
/// reported it.
let internal classifyIpcFaultAt (origin: FaultOrigin) (stackTrace: string option) (inner: exn) : IpcFault =
    let aroseInFrameReader =
        stackTrace
        |> Option.exists (fun trace -> trace.Contains("HeaderDelimitedMessageHandler", StringComparison.Ordinal))

    match inner with
    | :? OutOfMemoryException as oom ->
        match aroseInFrameReader, origin with
        | true, _ -> IpcFault.CorruptedFrame inner
        | false, FaultOrigin.Daemon -> IpcFault.DaemonOutOfMemory inner
        | false, FaultOrigin.Client -> IpcFault.ClientOutOfMemory oom
    | :? OverflowException when origin = FaultOrigin.Daemon && not aroseInFrameReader ->
        // Outside the frame reader, on the daemon, an overflow is System.Text.Json's
        // UTF-8 transcoder refusing a single string token it cannot encode — the same
        // "this reply is too large to exist" fact as the OOM above, and never a hint
        // about this client's heap.
        IpcFault.DaemonOutOfMemory inner
    | :? OverflowException ->
        // Overflow was observed in HeaderDelimitedMessageHandler's frame-length
        // arithmetic, but OverflowException is otherwise a generic client fault. The
        // exception type alone cannot authorize destroying a healthy daemon.
        if aroseInFrameReader then
            IpcFault.CorruptedFrame inner
        else
            IpcFault.Other inner
    | :? TimeoutException as timeout -> IpcFault.TimedOut timeout
    | _ -> IpcFault.Other inner

/// A fault thrown by the DAEMON's own RPC method arrives on the client as
/// `RemoteInvocationException`, never as the daemon's own exception type —
/// `JsonRpc.ExceptionStrategy` defaults to `ExceptionProcessing.CommonErrorData`,
/// which serializes the remote exception's type name, message AND stack trace into
/// `DeserializedErrorData` rather than preserving its .NET type or reconstructing a
/// real cross-process stack trace. Without this, a corrupted-frame fault that
/// happened server-side could never reach `classifyIpcFaultAt`'s
/// `HeaderDelimitedMessageHandler` check — `RemoteInvocationException` is never
/// `OutOfMemoryException`/`OverflowException`/`TimeoutException`, so it would fall
/// to `IpcFault.Other` and self-heal would never fire on a fault the tool already
/// knows how to recover from. Returns the reconstructed exception paired with the
/// REMOTE stack trace (not the local one, which is empty on a never-thrown
/// reconstruction) so `classifyIpcFaultAt` classifies it using the evidence from
/// where the fault actually happened.
let private remoteFaultDetails (remote: StreamJsonRpc.RemoteInvocationException) : (exn * string option) option =
    let timedOut = typeof<TimeoutException>.FullName
    let waitGaveUp = typeof<FsHotWatch.Ipc.WaitGaveUpException>.FullName

    let rec fromCommonErrorData (data: StreamJsonRpc.Protocol.CommonErrorData) =
        match data.TypeName with
        | name when name = timedOut || name = waitGaveUp ->
            Some(TimeoutException(data.Message) :> exn, data.StackTrace |> Option.ofObj)
        | "System.OutOfMemoryException" ->
            Some(OutOfMemoryException(data.Message) :> exn, data.StackTrace |> Option.ofObj)
        | "System.OverflowException" -> Some(OverflowException(data.Message) :> exn, data.StackTrace |> Option.ofObj)
        | "System.AggregateException" -> data.Inner |> Option.ofObj |> Option.bind fromCommonErrorData
        | _ -> None

    match remote.DeserializedErrorData with
    | :? StreamJsonRpc.Protocol.CommonErrorData as data -> fromCommonErrorData data
    | _ -> None

/// Classify an unwrapped IPC exception.
///
/// `RemoteMethodNotFoundException` and `ConnectionLostException` are matched FIRST and
/// separately: neither derives from `RemoteInvocationException` (all three are siblings
/// under `RemoteRpcException`), so neither ever reached the reconstruction below — both
/// landed in `IpcFault.Other`, which printed the raw exception and no hint at all. They
/// are also the two faults with the most specific remedies: an fshw build mismatch, and
/// a daemon that died mid-call.
let classifyIpcFault (inner: exn) : IpcFault =
    match inner with
    | :? StreamJsonRpc.RemoteMethodNotFoundException -> IpcFault.DaemonMethodMissing inner
    | :? StreamJsonRpc.ConnectionLostException -> IpcFault.ConnectionLost inner
    | :? StreamJsonRpc.RemoteInvocationException as remote ->
        match remoteFaultDetails remote with
        | Some(reconstructed, remoteStackTrace) -> classifyIpcFaultAt FaultOrigin.Daemon remoteStackTrace reconstructed
        // The daemon ANSWERED and its method threw. Not `Other`: "the daemon reported an
        // error" is itself the diagnosis, and it rules out every pipe-level remedy.
        | None -> IpcFault.DaemonThrew inner
    | _ -> classifyIpcFaultAt FaultOrigin.Client (inner.StackTrace |> Option.ofObj) inner

/// Map an unwrapped IPC exception to a user-actionable hint. Pure so it can be
/// unit-tested without round-tripping through a real pipe.
///
/// TOTAL — `string`, not `string option`. The old signature let a fault be classified
/// and then silently lose its hint, and `IpcFault.Other` did exactly that: every IPC
/// failure that was not a timeout printed a bare exception and nothing else. Since the
/// case set is a closed union, the compiler is the thing that guarantees a new fault
/// cannot be added without an answer to "and what should the reader DO?" — a guarantee
/// no `Some`/`None` lookup can make. The unclassifiable case gets the generic recovery
/// steps rather than silence: the reader who has the least to go on needs them most.
///
/// A corrupted-frame fault only reaches its hint AFTER `runIpcWithSelfHeal`
/// already tried the automatic restart-and-retry. A client OOM deliberately
/// takes the no-restart path and says so.
/// `daemonLog` is the daemon log to send the reader to (`DaemonConfig.DaemonLog`).
let ipcErrorHint (daemonLog: string) (inner: exn) : string =
    match classifyIpcFault inner with
    | IpcFault.CorruptedFrame _ ->
        $"The IPC pipe returned a corrupted or oversized frame. fshw already restarted \
         the daemon and retried; since it recurred, check %s{daemonLog} for a \
         second daemon, a crash loop, or runaway memory growth."
    | IpcFault.ClientOutOfMemory _ ->
        $"The fshw CLI ran out of memory while handling the IPC call. The daemon was not \
         restarted because this failure carries no evidence of a corrupted frame; \
         inspect the client process memory limit and reduce concurrent work."
    | IpcFault.DaemonOutOfMemory _ ->
        $"The DAEMON ran out of memory building this reply — the failure is on that side, so \
         the client's memory limit and the box's free memory are not the lever. The usual \
         cause is a reply whose size is a PRODUCT rather than a sum: a broadly red suite \
         whose per-failure diagnostics each carry the whole run's output. Check the ledger \
         size in %s{daemonLog}, and see `.fshw/test-runs/` — the run's own evidence is \
         written by the daemon and survives this."
    | IpcFault.TimedOut _ ->
        // Every connect failure arrives here too, not just a slow reply: on Unix
        // `NamedPipeClientStream.ConnectAsync` retries a missing socket, a stale socket
        // left by a dead daemon, and a socket path this process may not open, and
        // surfaces all three as the SAME `TimeoutException` once the bound expires
        // (measured against .NET 10 on macOS). So the hint has to name that whole set —
        // "busy or hung" alone sends the reader to look at a daemon that is not there.
        $"Daemon did not respond in time — it may be busy or hung, or there may be no daemon \
         listening at all (a dead daemon's stale socket, or one this user cannot open, fails \
         the same way). Check %s{daemonLog} and `fshw status`; `fshw stop` clears a stale \
         socket, and the next fshw command starts a fresh daemon."
    | IpcFault.ConnectionLost _ ->
        $"The daemon dropped the connection mid-call, which means it EXITED while serving this \
         request — a crash, an out-of-memory kill, or a `fshw stop` from another shell. The \
         last lines of %s{daemonLog} are from just before it died. Re-run the command: the \
         next one starts a fresh daemon."
    | IpcFault.DaemonMethodMissing _ ->
        $"The running daemon does not have the method this CLI called — it was started from a \
         DIFFERENT fshw build, so the two no longer agree on the RPC surface. Run `fshw stop` \
         and re-run the command; the next one starts a daemon from this binary."
    | IpcFault.DaemonThrew _ ->
        $"The daemon answered and its own call failed, so the pipe is healthy and restarting the \
         daemon will not change the outcome. The daemon-side stack trace is in \
         %s{daemonLog}."
    | IpcFault.Other _ ->
        $"fshw has no recovery story for this fault — it is not a timeout, a lost connection, a \
         corrupted frame, an out-of-memory, or an error the daemon reported. Check \
         %s{daemonLog} for what the daemon was doing; if it is wedged, `fshw stop` and \
         re-run (the next command starts a fresh one)."

/// The first line of an IPC failure must name the process whose failure is known.
/// A bare OOM is evidence about this CLI, not about daemon connectivity; retaining
/// the generic daemon-connection headline there sends operators toward the healthy
/// process and contradicts the no-restart recovery policy below.
let ipcErrorHeadline (inner: exn) : string =
    // A daemon that ANSWERED and named its own terminal has already written the
    // headline; wrapping it in a connection failure contradicts it. The scan
    // supersession terminal travels as a message across the RPC boundary (the
    // concrete type does not survive), which is why it is recognized by prefix
    // here rather than classified as a fault.
    match classifyIpcFault inner with
    | _ when FsHotWatch.Daemon.isModelKeptChangingDuringScanMessage inner.Message -> inner.Message
    | IpcFault.ClientOutOfMemory _ -> $"The fshw CLI ran out of memory while handling daemon IPC: %s{inner.Message}"
    | IpcFault.DaemonOutOfMemory _ -> $"The fshw DAEMON ran out of memory serving this IPC call: %s{inner.Message}"
    // The same rule as the scan-supersession branch above, generalized: a daemon that
    // answered has DISPROVED "could not connect", and saying it anyway sends the reader
    // to the pipe for a fault that was never in the pipe.
    | IpcFault.DaemonMethodMissing _ ->
        $"The daemon did not recognize this call — it is running a different fshw build: %s{inner.Message}"
    | IpcFault.DaemonThrew _ -> $"The daemon reported an error: %s{inner.Message}"
    | IpcFault.ConnectionLost _
    | IpcFault.CorruptedFrame _
    | IpcFault.TimedOut _
    | IpcFault.Other _ ->
        // A daemon that has been squeezed out by machine memory pressure presents
        // here, not as an OOM: it stops answering, or the connect times out, and
        // the message names the transport rather than the cause. fshw's footprint
        // is ~85% native FCS and scales with tree size, so on a machine whose RAM
        // the tree has outgrown this is the SHAPE the failure takes — measured
        // 2026-09-20 at a 37 GB phys_footprint on a 32 GB box, where the same
        // session also saw daemons die mid-scan and a supervisor reaped by an
        // agent harness's low-memory killer. Saying so costs one GC read and
        // turns four different-looking failures into one named cause.
        let pressure =
            FsHotWatch.IdleExit.disconnectPressureNote (FsHotWatch.IdleExit.readMemoryPressure ())

        $"Could not connect to daemon: %s{inner.Message}%s{pressure}"

/// Render a failed IPC call to stderr: a process-accurate headline plus the
/// unwrapped error's recovery hint (if any). Shared by every IPC entry point so
/// the message and hint stay identical across the CLI.
let reportDaemonError (daemonLog: string) (ex: exn) : unit =
    let inner = unwrapIpcException ex
    eprintfn "%s" (ipcErrorHeadline inner)
    eprintfn "  hint: %s" (ipcErrorHint daemonLog inner)

/// Run one IPC action with corrupted-pipe self-healing.
/// A corrupted-pipe fault means the daemon (or a rogue sibling sharing the
/// pipe) is emitting garbage frames, and the known cure is `fshw stop` +
/// `fshw start`, which the tool performs automatically: force-restart the daemon
/// (announcing what it is doing), retry the action ONCE, and only then fail through
/// `onFailure`.
/// Every other fault goes straight to `onFailure`, unchanged. Internal so the
/// heal-and-retry contract is unit-testable without a real pipe.
let internal runIpcWithSelfHeal (forceRestart: unit -> bool) (onFailure: exn -> int) (action: unit -> int) : int =
    try
        action ()
    with ex ->
        let inner = unwrapIpcException ex

        match classifyIpcFault inner with
        | IpcFault.CorruptedFrame frameFault ->
            // `frameFault`, not the outer `inner`, names the fault's real type — for a
            // fault reconstructed from a RemoteInvocationException, `inner` would only
            // ever say "RemoteInvocationException", hiding which corrupted-pipe shape
            // (OOM vs Overflow) actually happened.
            eprintfn
                "⚠ the daemon returned a corrupted IPC reply (%s) — restarting the daemon and retrying..."
                (frameFault.GetType().Name)

            if forceRestart () then
                try
                    action ()
                with retryEx ->
                    onFailure retryEx
            else
                onFailure ex
        | IpcFault.ClientOutOfMemory _
        // No restart, for the same reason as a client OOM and one more: restarting a
        // daemon that has just FINISHED a twenty-minute run is how the run's warm state
        // gets thrown away along with its result.
        | IpcFault.DaemonOutOfMemory _
        | IpcFault.TimedOut _
        // A daemon that is already gone (`ConnectionLost`) has nothing to restart here —
        // the next command's `ensureDaemon` starts one. A build mismatch
        // (`DaemonMethodMissing`) and a daemon-side throw (`DaemonThrew`) both come from
        // a daemon that ANSWERED, and neither is a corrupted frame; retrying the same
        // call against a restarted daemon would only repeat it.
        | IpcFault.ConnectionLost _
        | IpcFault.DaemonMethodMissing _
        | IpcFault.DaemonThrew _
        | IpcFault.Other _ -> onFailure ex

/// Wrap an IPC call with connection error handling and corrupted-pipe
/// self-healing (`forceRestart` is the executeCommand-scoped restart).
let private withIpc (daemonLog: string) (forceRestart: unit -> bool) (action: unit -> int) : int =
    runIpcWithSelfHeal
        forceRestart
        (fun ex ->
            reportDaemonError daemonLog ex
            1)
        action

/// Like `withIpc` but with NO self-heal — for `stop`, where restarting a
/// daemon in order to stop it would be absurd.
let private withIpcNoHeal (daemonLog: string) (action: unit -> int) : int =
    try
        action ()
    with ex ->
        reportDaemonError daemonLog ex
        1

/// Whether the daemon is answering RPCs, as decided by the readiness gate before
/// a check is issued. `Ready` proceeds; the two failure cases are both
/// UN-COMPLETABLE (exit 2), distinguished only for the message shown.
[<RequireQualifiedAccess>]
type DaemonReadiness =
    /// The daemon answered a probe — proceed with the check.
    | Ready
    /// The daemon process is provably gone (crashed during startup).
    | Crashed
    /// The daemon never became responsive within the readiness deadline.
    | TimedOut

/// Like `withIpc`, but for the `check` path. An IPC/connect fault here means the
/// daemon never produced a verdict, so the check is UN-COMPLETABLE — exit 2
/// ("completeness unachievable"), NEVER exit 1 (which a programmatic consumer
/// reads as "the daemon ran and found failures"). Reports the connection error
/// plus a pointer to the daemon log so the failure is actionable, never a bare
/// non-zero that an autonomous loop misreads as diagnostics. Corrupted-pipe
/// faults get the same self-heal-and-retry as `withIpc` before failing.
let private withCheckIpc (daemonLog: string) (forceRestart: unit -> bool) (action: unit -> int) : int =
    runIpcWithSelfHeal
        forceRestart
        (fun ex ->
            reportDaemonError daemonLog ex
            eprintfn "  The check could not complete — see %s." daemonLog
            2)
        action

/// The scope commands over this transport — the daemon's IPC socket. The bodies, and
/// every sentence they print, live ONCE in `ScopeCommands`, shared with `--run-once`;
/// see there for what each way of not getting an answer means.
let private scopeSend (ipc: IpcOps) (pipeName: string) : ScopeCommands.Send =
    ScopeCommands.overIpc (fun name args -> ipc.RunCommand pipeName name args |> Async.RunSynchronously)

/// `ScopeCommands.readTestRun` over the daemon.
let internal readTestRun (ipc: IpcOps) (pipeName: string) : TestRunReport =
    ScopeCommands.readTestRun (scopeSend ipc pipeName)

/// `ScopeCommands.readCheckReach` over the daemon.
let internal readCheckReach
    (ipc: IpcOps)
    (pipeName: string)
    (gradedRun: System.Guid option)
    : IpcParsing.CheckReachReading =
    ScopeCommands.readCheckReach (scopeSend ipc pipeName) gradedRun

/// `ScopeCommands.requestConfirmScope` over the daemon.
let internal requestConfirmScope (freshness: CheckVerdict.Freshness) (ipc: IpcOps) (pipeName: string) : unit =
    ScopeCommands.requestConfirmScope freshness (scopeSend ipc pipeName)

/// `ScopeCommands.requestOwedRun` over the daemon, on behalf of `invocationId`. The
/// request replies once the owed run is queued, and the connection closes with the
/// reply, so the run must be held by the invocation that goes on waiting for it, or it is
/// cancelled as client-less before it has run.
let internal requestOwedRun (ipc: IpcOps) (pipeName: string) (invocationId: string) : unit =
    ScopeCommands.requestOwedRun (
        ScopeCommands.overIpc (fun name args ->
            ipc.RunCommandFor pipeName invocationId name args |> Async.RunSynchronously)
    )

/// Tell the build plugin the next build must be REAL, not a cache replay (see
/// `IpcParsing.ForceRebuildCommand`). Best-effort and non-fatal by design, exactly like
/// `forceConfirmRun`: a daemon without the command (no build plugin configured) must
/// not turn a verdict into an error. The verdict still refuses anything less than a
/// full, complete run on its own evidence, so a missed force degrades to the previous
/// behaviour rather than to a false green.
let internal forceRealBuild (ipc: IpcOps) (pipeName: string) : unit =
    try
        let reply =
            ipc.RunCommand pipeName ForceRebuildCommand "{}" |> Async.RunSynchronously

        match FsHotWatch.Ipc.CommandReply.parse reply with
        | FsHotWatch.Ipc.ReplyReading.Tagged(FsHotWatch.Ipc.CommandReply.UnknownCommand _) ->
            FsHotWatch.Logging.warn
                "cli-confirm"
                $"the daemon has no `%s{ForceRebuildCommand}` command — a cached build cannot be forced"
        | FsHotWatch.Ipc.ReplyReading.Unrecognised _ ->
            FsHotWatch.Logging.warn
                "cli-confirm"
                $"the forced rebuild request was not understood: %s{FsHotWatch.Ipc.CommandReply.untaggedMessage}"
        | FsHotWatch.Ipc.ReplyReading.Tagged reply ->
            FsHotWatch.Logging.debug "cli-confirm" $"force-rebuild reply: %A{reply}"
    with ex ->
        FsHotWatch.Logging.warn "cli-confirm" $"the forced rebuild request failed: %s{ex.Message}"

/// `ScopeCommands.requestConfirmRun` over the daemon — how `fshw confirm` FORCES the run it
/// demands. The caller's `settle` is the authoritative bound.
let internal forceConfirmRun (freshness: CheckVerdict.Freshness) (ipc: IpcOps) (pipeName: string) : unit =
    ScopeCommands.requestConfirmRun freshness (scopeSend ipc pipeName)

/// Force a fresh from-disk scan, then ride the daemon's next scan completion.
///
/// This is what makes `check`/`confirm` trust DISK rather than the watcher: on a warm
/// daemon `WaitForScan` ALONE returns the last completed scan's generation immediately
/// (`WaitForScanGeneration(-1L)` is already-satisfied once any scan has ever run), so an
/// idle edit the file-watcher missed would never be re-read and the verdict would replay
/// a stale content-addressed result. `Scan` calls `RequestScan` → `performScan`, which
/// re-reads every registered file from disk; the `-1L` wait then hands off to the
/// caller's authoritative `settle`.
///
/// The pre-verdict scan, and the ONE definition of "make the tree fresh": the watcher is
/// an optimization, never the source of truth, and `fshw scan` is not a required manual
/// pre-step. It runs once, before the reading the verdict is decided from — nothing
/// re-scans afterwards to look for a better answer.
///
/// `invocation` is the run whose claim holds the scan: the test runs it sets off are
/// cancelled once that run has gone and nothing else wants them.
let internal forceScanAndWait (ipc: IpcOps) (pipeName: string) (invocation: string option) : string =
    let reply = ipc.Scan pipeName invocation |> Async.RunSynchronously

    // `Scan` answers `scan started:<generation before the request>`. Waiting past THAT
    // generation is waiting for the forced scan; `-1L` is satisfied by any completed scan,
    // so on a warm daemon it returned before the forced scan ran. `-1L` stays the
    // fallback for a reply that names no generation.
    let afterGeneration =
        match reply.Split(':') with
        | [| _; generation |] ->
            match Int64.TryParse generation with
            | true, parsed -> parsed
            | _ -> -1L
        | _ -> -1L

    // No client timeout by design: the daemon's RPC seam deadline bounds this wait, counted
    // from the scan's last progress.
    ipc.WaitForScan pipeName afterGeneration |> Async.RunSynchronously

/// How the build that a requested test run needs has ended.
[<RequireQualifiedAccess>]
type internal BuildEnd =
    /// The sources do not compile: the errors that say so. There is nothing to test.
    | DoesNotCompile of FsHotWatch.ErrorLedger.ErrorEntry list
    /// Anything else, for the daemon to judge: a build that passed, none to wait for, or one
    /// that failed without a compile error. Stale outputs are such a failure, and the daemon
    /// looks at the disk again before it refuses a run over them.
    | DaemonDecides

/// How far the build a requested test run needs has got.
[<RequireQualifiedAccess>]
type internal RerunBuild =
    /// Neither the first scan nor a build is under way.
    | NotBegun
    /// The first scan is discovering or checking, or the build is running.
    | UnderWay
    | Ended of BuildEnd

/// How the failed build on `pipeName` ended: a compile error is one that names a line.
let private readBuildFailure (ipc: IpcOps) (pipeName: string) : BuildEnd =
    let entries =
        (ipc.GetDiagnostics pipeName "build"
         |> Async.RunSynchronously
         |> IpcParsing.parseDiagnosticsResponse)
            .Files
        |> Map.toList
        |> List.collect snd
        |> List.map IpcParsing.DiagnosticEntry.toErrorEntry

    if
        entries
        |> List.exists (fun e -> e.Severity = FsHotWatch.ErrorLedger.DiagnosticSeverity.Error && e.Line > 0)
    then
        BuildEnd.DoesNotCompile entries
    else
        BuildEnd.DaemonDecides

/// Read `RerunBuild` from the daemon on `pipeName`. A daemon serves before its first scan has
/// discovered a project, and a run requested then launches over output the build has yet to
/// write.
///
/// The build is judged on its own status, not on the scan's end: the scan goes on to check
/// every file, which no test run needs, and a build that an edit started runs after the scan
/// has ended. An answer this build cannot read is not waited on.
let internal readRerunBuild (ipc: IpcOps) (pipeName: string) : RerunBuild =
    let decides = RerunBuild.Ended BuildEnd.DaemonDecides

    let beforeBuild () =
        match
            ipc.ScanStatus pipeName
            |> Async.RunSynchronously
            |> FsHotWatch.ScanProgress.parse
        with
        | FsHotWatch.ScanProgress.Reading.Unrecognised _ -> decides
        | FsHotWatch.ScanProgress.Reading.Reported(_, progress) ->
            match progress with
            | FsHotWatch.ScanProgress.Progress.Complete _ -> decides
            | FsHotWatch.ScanProgress.Progress.Idle -> RerunBuild.NotBegun
            | FsHotWatch.ScanProgress.Progress.Discovering _
            | FsHotWatch.ScanProgress.Progress.Checking _ -> RerunBuild.UnderWay

    match
        ipc.GetPluginStatus pipeName "build"
        |> Async.RunSynchronously
        |> IpcParsing.parsePluginStatuses
        |> Result.map (Map.tryFind "build" >> Option.map _.Status)
    with
    | Ok(Some RunOnceOutput.StatusView.Idle) -> beforeBuild ()
    | Ok(Some(RunOnceOutput.StatusView.Running _)) -> RerunBuild.UnderWay
    | Ok(Some(RunOnceOutput.StatusView.Failed _)) -> RerunBuild.Ended(readBuildFailure ipc pipeName)
    | Ok(Some(RunOnceOutput.StatusView.Completed _ | RunOnceOutput.StatusView.Unreadable _))
    | Ok None
    | Result.Error _ -> decides

/// How long a daemon that serves may take to begin its first scan. It begins at once, so a
/// daemon still idle after this has a scan that failed, and no build is coming.
let internal FirstScanBeginsWithin = TimeSpan.FromSeconds 60.0

/// Wait until the build that a requested test run needs has ended (`readRerunBuild`), and
/// answer how. What is under way is waited for without a bound of this command's own, as an
/// in-process rerun waits for its build: `--wait-sec` bounds the test run, not the build
/// before it.
///
/// A compile error found on arrival may already be fixed on disk, and the watcher may be late
/// to say so. A forced scan gives the build every source on disk and ends after that build, so
/// the error is the answer only if it is still there then.
let internal awaitBuildOn (now: unit -> DateTime) (sleep: int -> unit) (ipc: IpcOps) (pipeName: string) : BuildEnd =
    let arrived = now ()

    // `current`: the build was seen running, or a scan has read the disk since we arrived.
    let rec wait (current: bool) =
        match readRerunBuild ipc pipeName with
        | RerunBuild.UnderWay ->
            sleep 100
            wait true
        | RerunBuild.NotBegun when now () < arrived + FirstScanBeginsWithin ->
            sleep 100
            wait current
        | RerunBuild.NotBegun -> BuildEnd.DaemonDecides
        | RerunBuild.Ended(BuildEnd.DoesNotCompile _) when not current ->
            forceScanAndWait ipc pipeName None |> ignore
            wait true
        | RerunBuild.Ended ended -> ended

    wait false

let private ensureAndQueryErrors
    (mode: ProgressRenderer.RenderMode)
    (checkMode: CheckVerdict.CheckMode)
    (freshness: CheckVerdict.Freshness)
    (invocation: Verdict.Invocation)
    (repoRoot: string)
    (excludePatterns: string list)
    (noWarnFail: bool)
    (ensureDaemon: unit -> bool)
    (waitReady: unit -> DaemonReadiness)
    (forceRestart: unit -> bool)
    (ipc: IpcOps)
    (pipeName: string)
    (pluginFilter: string)
    : int =
    // A daemon that can't even be launched, that crashed during startup, or that
    // never became responsive is UN-COMPLETABLE — exit 2, never exit 1. Only once
    // the readiness gate confirms the daemon is answering RPCs do we issue the
    // check; a connect fault after that (mid-check crash) is likewise exit 2 via
    // `withCheckIpc`. This closes the startup-race hole where an RPC issued while
    // the daemon was still cold-scanning timed out and poisoned the verdict as
    // exit 1 ("failures found") for an autonomous loop.
    let daemonLog = DaemonConfig.DaemonLog.forRepo repoRoot

    if not (ensureDaemon ()) then
        eprintfn "%s" (DaemonStartupFailure.describeLaunchFailure daemonLog (DaemonStartupFailure.tryRead repoRoot))
        2
    else
        match waitReady () with
        | DaemonReadiness.Crashed ->
            eprintfn
                "The daemon stopped responding during startup (it appears to have exited). \
                 Nothing was checked — see %s, then re-run `fshw check`."
                daemonLog

            2
        | DaemonReadiness.TimedOut ->
            eprintfn
                "The daemon did not become ready in time — it may be wedged mid-startup. \
                 Nothing was checked — see %s."
                daemonLog

            2
        | DaemonReadiness.Ready ->
            // `confirm` declares its scope BEFORE anything runs: the scan below provokes
            // the test run, and that run must already be unfiltered — asking afterwards
            // would only learn that it wasn't.
            if checkMode = CheckVerdict.Confirmation then
                requestConfirmScope freshness ipc pipeName
                // Ordered BEFORE the forced scan below: the scan is what triggers the
                // build, so the flag has to be set by the time the build plugin computes
                // its cache key. A forced scan alone does not help — it re-reads the same
                // bytes, so the source merkle is unchanged and the cache hits again.
                forceRealBuild ipc pipeName
            else
                // `check` asks for the run the daemon owes, before the scan that may
                // provoke it: a daemon under `tests.runOn: "request"` launches none unasked.
                requestOwedRun ipc pipeName invocation.Id

            withCheckIpc daemonLog forceRestart (fun () ->
                IpcOutput.pollAndRenderForInvocation
                    invocation
                    mode
                    checkMode
                    freshness
                    repoRoot
                    excludePatterns
                    (renderLines mode (not noWarnFail))
                    noWarnFail
                    // Force a fresh from-disk scan up front — do NOT merely WAIT for one;
                    // see `forceScanAndWait`. Its progress is reported while it runs.
                    (fun () ->
                        ScanHeartbeat.waitReporting
                            ScanHeartbeat.interval
                            (fun () ->
                                ipc.ScanStatus pipeName
                                |> Async.RunSynchronously
                                |> FsHotWatch.ScanProgress.parse)
                            ScanHeartbeat.emitLine
                            (fun () -> forceScanAndWait ipc pipeName (Some invocation.Id)))
                    // Authoritative settle: block until the daemon reports its sound
                    // verdict (`waitForVerdict`). `-1` = no client-imposed timeout; the
                    // daemon bounds the wait with its hard verdict deadline
                    // (`resolveVerdictDeadline`, FSHW_VERDICT_DEADLINE_SEC, default 60
                    // min) so this can never block forever — a breach surfaces via
                    // `isVerdictWaitTimeout` as a diagnostic exit 2 naming the wedged
                    // plugin.
                    (fun () -> ipc.WaitForComplete pipeName -1 |> Async.RunSynchronously)
                    (fun () -> ipc.GetStatus pipeName |> Async.RunSynchronously)
                    (fun () -> ipc.GetDiagnostics pipeName pluginFilter |> Async.RunSynchronously)
                    // What the last completed run actually covered. Read fresh at every
                    // verdict point, from the daemon, never inferred from what we asked
                    // for. The inner loop reads it too — and ignores it — so there is one
                    // verdict path, not two that can drift.
                    (fun () -> readTestRun ipc pipeName)
                    // What `check` would have reached in the run this
                    // confirm did not have to escalate. Read at publish time, not here.
                    (readCheckReach ipc pipeName)
                    // `confirm`'s teeth — see `CheckVerdict.confirmNeedsFullRun`.
                    (fun () -> forceConfirmRun freshness ipc pipeName))

/// The identity of one `.fshw.json` text (`""` for no file): what `.fshw/config.hash`
/// records. A daemon publishes it for the text it PARSED; a CLI compares it with the
/// hash of the file as it is now.
let configContentHash (configContent: string) : string =
    let hash =
        Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(configContent))

    Convert.ToHexStringLower(hash).Substring(0, 16)

/// Compute a hash of the `.fshw.json` config content for restart-on-config-change
/// detection (injectable). The CLI BINARY is deliberately NOT part of this hash:
/// binary staleness is the DaemonIdentity handshake's job (assembly version +
/// content hash, recorded by the daemon, compared by the CLI), not an mtime here.
let computeConfigHashWith (fileOps: FileOps) (repoRoot: string) =
    let configPath = Path.Combine(repoRoot, ".fshw.json")

    let configContent =
        if fileOps.FileExists configPath then
            fileOps.ReadAllText configPath
        else
            ""

    configContentHash configContent

/// Compute a hash of the config file for staleness detection.
let private computeConfigHash (repoRoot: string) =
    computeConfigHashWith defaultFileOps repoRoot

/// What `ensureDaemon` should do with a daemon KNOWN to be listening. The
/// not-running case is deliberately NOT representable here — `ensureDaemon`
/// always starts fresh in that case, so there is no decision to encode.
type RunningDaemonAction =
    | Reuse
    /// The running daemon's recorded binary identity is not this CLI's — a different
    /// binary, or no record at all (a build that predates the handshake). Restart it
    /// with THIS binary: a new CLI must never silently talk to an old daemon.
    | RestartStaleBinary of DaemonIdentity.StaleReason
    /// `.fshw.json` changed since the daemon started — restart to load it.
    | RestartConfigChanged

/// Decide what to do with a listening daemon. Identity is checked FIRST: a
/// stale binary must restart even when the config hash happens to match,
/// because every answer that daemon gives comes from the wrong code.
let decideRunningDaemonAction
    (identity: DaemonIdentity.IdentityVerdict)
    (storedHash: string)
    (currentHash: string)
    : RunningDaemonAction =
    match identity with
    | DaemonIdentity.IdentityVerdict.Stale reason -> RestartStaleBinary reason
    | DaemonIdentity.IdentityVerdict.Match ->
        if storedHash = currentHash then
            Reuse
        else
            RestartConfigChanged

/// The one-line reason printed when `ensureDaemon` restarts a running daemon —
/// the tool says WHAT it found and WHAT it is doing, never a bare restart.
let restartReasonLine (action: RunningDaemonAction) : string option =
    match action with
    | Reuse -> None
    | RestartStaleBinary DaemonIdentity.StaleReason.NotRecorded ->
        Some
            "  The running daemon has no recorded binary identity (an fshw build that \
             predates the identity handshake) — restarting it with this binary..."
    | RestartStaleBinary(DaemonIdentity.StaleReason.DifferentBinary recorded) ->
        Some
            $"  The running daemon was started from a different fshw binary \
               (%s{recorded.Version}) — restarting it with this one..."
    | RestartConfigChanged -> Some "  Daemon config changed — restarting..."

/// The recycled-pid rule `headroom` reports with, so `stop` and the report agree on
/// which process a pidfile names (see `Headroom.startedBeforePidfile`).
let internal startedBeforePidfile = FsHotWatch.Cli.Headroom.startedBeforePidfile

/// Kill a stale daemon process by PID file (injectable).
///
/// The pid is only a number the OS reuses: before signalling, the process holding it
/// must have started before the pidfile was written. Anything else — a later start, or
/// a start time that cannot be read — is left alone. SIGKILL to the wrong process cannot
/// be undone.
let killStaleDaemonWith (fileOps: FileOps) (processOps: ProcessOps) (repoRoot: string) =
    let pidPath = Path.Combine(repoRoot, ".fshw", "daemon.pid")

    if fileOps.FileExists pidPath then
        try
            let pid = (fileOps.ReadAllText pidPath).Trim() |> int

            try
                let proc = processOps.GetProcessById pid
                let written = fileOps.LastWriteTimeUtc pidPath
                let started = processOps.StartTimeUtc proc

                if startedBeforePidfile written started then
                    eprintfn "  Killing stale daemon (PID %d)..." pid
                    processOps.KillProcess proc
                    processOps.WaitForExit proc 5000 |> ignore
                else
                    eprintfn
                        "  Not killing PID %d: it started at %s, after daemon.pid was written at %s, so the pid was recycled and is not the daemon."
                        pid
                        (started.ToString "O")
                        (written.ToString "O")
            with ex ->
                eprintfn "  Could not kill PID %d: %s" pid ex.Message

            fileOps.DeleteFile pidPath
        with ex ->
            eprintfn "  Could not clean up stale daemon: %s" ex.Message

/// Kill a stale daemon process by PID file.
let private killStaleDaemon (repoRoot: string) =
    killStaleDaemonWith defaultFileOps defaultProcessOps repoRoot

/// How long a client waits for a daemon it launched, or found starting, to listen.
///
/// A daemon listens only once its file watcher has started, and on macOS it retries a
/// refused FSEvents stream for up to `NativeStartRetry.defaults` (85.5 s) before it
/// fails closed (AUTOMATION-1109). A client that stopped waiting sooner exited 2 while
/// that daemon was still retrying, and the next client killed it as stale and launched
/// another, which started its budget over (AUTOMATION-1414). So the wait is that budget
/// plus the 30 s an ordinary start was always given. Each wait ends at once on its event
/// (the pipe listens or the daemon records a refusal; for a daemon found starting, also
/// its process being gone), so only a daemon that is really still starting spends it.
let internal DaemonStartupWaitSeconds =
    30.0
    + float (List.sum FsHotWatch.Watcher.FileWatcher.NativeStartRetry.defaults.BackoffMs)
      / 1000.0

/// `startFreshDaemonWith`, with the clock its wait reads and the pause between its
/// probes injected.
let internal startFreshDaemonOn
    (now: unit -> DateTime)
    (sleep: int -> unit)
    (fileOps: FileOps)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (extraArgs: string)
    (logDirName: string)
    (startupTimeoutSeconds: float)
    : bool =
    let logFile = DaemonConfig.DaemonLog.file repoRoot logDirName
    fileOps.CreateDirectory(Path.GetDirectoryName logFile)
    // A refusal recorded by an EARLIER launch must never be read back as this one's.
    let startupFailure = DaemonStartupFailure.path repoRoot

    if fileOps.FileExists startupFailure then
        fileOps.DeleteFile startupFailure

    eprintfn "Starting daemon... (log: %s)" logFile

    // The default moved out of the watched tree (AUTOMATION-1543). A log an earlier fshw
    // left at the old default stops growing; say so rather than leave it to be tailed.
    if logDirName = DaemonConfig.DefaultLogDir then
        let legacy = DaemonConfig.DaemonLog.file repoRoot DaemonConfig.LegacyDefaultLogDir

        if fileOps.FileExists legacy then
            eprintfn
                "  %s is no longer written: the daemon log moved to %s (set \"logDir\": \"logs\" in .fshw.json to keep the old place). Delete the old file when you no longer need it."
                legacy
                logFile
    // No `config.hash` is written here: only the daemon knows which configuration it
    // actually parsed, and it publishes that before its pipe listens. A hash written by
    // the launcher would attest to a file the daemon may never have loaded.
    let launched =
        try
            ipc.LaunchDaemon repoRoot extraArgs logFile
            true
        with ex ->
            // Nothing was started, so there is no pipe worth waiting for.
            eprintfn "  Could not launch the daemon: %s" ex.Message
            false

    let deadline =
        if launched then
            now().AddSeconds(startupTimeoutSeconds)
        else
            DateTime.MinValue

    let mutable isUp = ipc.IsRunning pipeName
    // A daemon that recorded a refusal has exited: stop waiting for a pipe that will
    // never come up, so the reason is printed now rather than after the timeout.
    let mutable refused = fileOps.FileExists startupFailure

    while not isUp && not refused && now () < deadline do
        sleep 100
        isUp <- ipc.IsRunning pipeName
        refused <- fileOps.FileExists startupFailure

    isUp

/// Start a fresh daemon process (injectable for testing).
let startFreshDaemonWith
    (fileOps: FileOps)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (extraArgs: string)
    (logDirName: string)
    (startupTimeoutSeconds: float)
    : bool =
    startFreshDaemonOn
        FsHotWatch.HostClock.awakeUtc
        Thread.Sleep
        fileOps
        ipc
        repoRoot
        pipeName
        extraArgs
        logDirName
        startupTimeoutSeconds

let private startFreshDaemon
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (extraArgs: string)
    (logDirName: string)
    (startupTimeoutSeconds: float)
    : bool =
    startFreshDaemonWith defaultFileOps ipc repoRoot pipeName extraArgs logDirName startupTimeoutSeconds

/// Take the daemon's OS-enforced singleton lock (`.fshw/daemon.lock`), or None when
/// another process holds it. A daemon holds it for its whole lifetime, so two `start`
/// invocations cannot both run one, and nothing else can act as if no daemon exists
/// while one is starting.
let internal tryAcquireSingletonLock (repoRoot: string) : FileStream option =
    let stateDir = FsHwPaths.root repoRoot
    Directory.CreateDirectory(stateDir) |> ignore

    try
        Some(
            new FileStream(
                Path.Combine(stateDir, "daemon.lock"),
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.None
            )
        )
    with :? IOException ->
        None

/// `fshw invalidate` when no daemon serves `repoRoot`. With no daemon there is no live
/// cache instance, so the persisted stores are the whole cache: clear them here rather
/// than cold-start a daemon to clear them. A cold start is expensive, and it can be
/// refused: a repository whose clean just deleted the analyzer outputs
/// `analyzers.paths` names cannot start a daemon until it rebuilds them.
///
/// Holds the singleton lock while clearing, so a daemon cannot start and load the stores
/// mid-clear. False when the lock is taken or a repository host serves this worktree;
/// the caller then invalidates through the daemon.
let internal tryInvalidateWithoutDaemon (repoRoot: string) : bool =
    let hosted =
        (FsHotWatch.RepositoryHost.HostSessionRecord.tryReadLive FsHotWatch.RepositoryHost.processAlive repoRoot).IsSome

    if hosted then
        false
    else
        match tryAcquireSingletonLock repoRoot with
        | None -> false
        | Some lockStream ->
            use _lock = lockStream
            ((CacheResidency.openPersistedStores repoRoot).Routed :> TaskCache.ITaskCache).Clear()
            true

/// Stop a listening daemon `ensureDaemon` is restarting: say why, leave that reason for
/// the next daemon's cold start (FSHW-1) before the plain Shutdown that the daemon would
/// otherwise record as a stop on request, then kill it if it is still there.
let internal stopForRestart
    (fileOps: FileOps)
    (processOps: ProcessOps)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (restart: RunningDaemonAction)
    (reason: FsHotWatch.DaemonLifecycle.ExitReason)
    : unit =
    restartReasonLine restart |> Option.iter (eprintfn "%s")

    match FsHotWatch.DaemonLifecycle.leave repoRoot reason with
    | Ok() -> ()
    | Error message -> FsHotWatch.Logging.debug "daemon" $"could not leave the restart reason: %s{message}"

    try
        ipc.Shutdown pipeName |> Async.RunSynchronously |> ignore
        Thread.Sleep(1000)
    with ex ->
        eprintfn "  Shutdown request failed: %s" ex.Message

    killStaleDaemonWith fileOps processOps repoRoot

/// `ensureDaemonWith`, with the clock its waits read and the pause between their probes
/// injected.
let internal ensureDaemonOn
    (now: unit -> DateTime)
    (sleep: int -> unit)
    (fileOps: FileOps)
    (processOps: ProcessOps)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (extraArgs: string)
    (logDirName: string)
    (startupTimeoutSeconds: float)
    : EnsureOutcome =
    let stateDir = Path.Combine(repoRoot, ".fshw")
    let hashPath = Path.Combine(stateDir, "config.hash")
    let currentHash = computeConfigHash repoRoot

    // A daemon takes the singleton lock and writes its pidfile before it loads its
    // plugins, and listens only after. One that holds the lock but does not answer yet is
    // starting, not stale: killing it as stale would end a live daemon and launch a second.
    // Wait for its pipe instead, within the startup timeout, while the process its pidfile
    // names is alive. Only one that never comes up is replaced.
    let awaitStartingDaemon () =
        let starting =
            match tryAcquireSingletonLock repoRoot with
            | Some lockStream ->
                lockStream.Dispose()
                false
            | None -> true

        let pidPath = Path.Combine(stateDir, "daemon.pid")

        // Alive unless provably gone: the lock is taken a moment before the pidfile is
        // written, so a missing or unreadable one is a daemon still starting.
        let alive () =
            let recorded =
                if fileOps.FileExists pidPath then
                    fileOps.ReadAllText pidPath
                else
                    ""

            match Int32.TryParse(recorded.Trim()) with
            | false, _ -> true
            | true, pid ->
                try
                    not (processOps.GetProcessById pid).HasExited
                with :? ArgumentException ->
                    false

        let deadline = now().AddSeconds startupTimeoutSeconds
        let mutable isUp = false

        if starting && alive () then
            eprintfn "Waiting for the daemon that is starting..."

            while not isUp && now () < deadline && alive () do
                sleep 100
                isUp <- ipc.IsRunning pipeName

        isUp

    if not (ipc.IsRunning pipeName || awaitStartingDaemon ()) then
        killStaleDaemonWith fileOps processOps repoRoot

        startFreshDaemonOn now sleep fileOps ipc repoRoot pipeName extraArgs logDirName startupTimeoutSeconds
        |> EnsureOutcome.ofStart
    else
        let storedHash =
            if File.Exists hashPath then
                File.ReadAllText(hashPath).Trim()
            else
                ""

        // The identity handshake: compare the running daemon's recorded binary identity
        // (assembly version + content hash, written by the daemon at startup) against
        // this CLI's own. The comparison is UNILATERAL — an old daemon that never
        // recorded an identity needs no cooperation to be found stale; it reads as
        // `NotRecorded`, which restarts it. So a new CLI can never silently "verify"
        // anything through an old daemon.
        let restartWith (restart: RunningDaemonAction) (reason: FsHotWatch.DaemonLifecycle.ExitReason) =
            stopForRestart fileOps processOps ipc repoRoot pipeName restart reason

            startFreshDaemonOn now sleep fileOps ipc repoRoot pipeName extraArgs logDirName startupTimeoutSeconds
            |> EnsureOutcome.ofStart

        match decideRunningDaemonAction (DaemonIdentity.verdictFor repoRoot) storedHash currentHash with
        | Reuse -> EnsureOutcome.Reused
        | RestartStaleBinary _ as restart -> restartWith restart FsHotWatch.DaemonLifecycle.ExitReason.BinaryChanged
        | RestartConfigChanged -> restartWith RestartConfigChanged FsHotWatch.DaemonLifecycle.ExitReason.ConfigChanged

/// Make sure a daemon serves `repoRoot` (injectable file and process operations).
let internal ensureDaemonWith
    (fileOps: FileOps)
    (processOps: ProcessOps)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (extraArgs: string)
    (logDirName: string)
    (startupTimeoutSeconds: float)
    : EnsureOutcome =
    ensureDaemonOn
        FsHotWatch.HostClock.awakeUtc
        Thread.Sleep
        fileOps
        processOps
        ipc
        repoRoot
        pipeName
        extraArgs
        logDirName
        startupTimeoutSeconds

let private ensureDaemon ipc repoRoot pipeName extraArgs logDirName startupTimeoutSeconds =
    ensureDaemonWith defaultFileOps defaultProcessOps ipc repoRoot pipeName extraArgs logDirName startupTimeoutSeconds

// ----------------------------------------------------------------------------
// Daemon readiness gate.
//
// `ensureDaemon` returns as soon as the named pipe is *listening* (`IsRunning` — a
// 500 ms probe connect). But a daemon that just (re)started is often still mid
// cold-scan (analyzer reflection load pegging cores), so the FIRST real RPC issued by
// a check — `ConnectAsync(5000)` inside `IpcClient.invoke` — can time out because the
// acceptor is starved, or hit a pipe endpoint briefly torn down during a stop→start.
// Such a transient fault must not surface as exit 1 ("failures found"), which would
// poison an autonomous loop's verdict. The gate below RETRIES transient connect faults
// against a startup deadline (distinct from the per-RPC connect timeout) until the
// daemon answers, fails FAST (exit 2) if the daemon process is provably gone, and
// gives up (exit 2) if it never becomes responsive.
// ----------------------------------------------------------------------------

/// True when `ex` is a connect-phase transient — the daemon is reachable-in-principle
/// but not yet answering because it is mid-startup (cold scan / analyzer load) or
/// briefly tore down a pipe endpoint during a restart. These are RETRIED by the
/// readiness gate rather than surfaced as a hard failure.
///
/// `ConnectionLostException` is matched by type-name substring so there is no
/// compile-time dependency on the transport assembly. Walks `InnerException` so an
/// `AggregateException` from `Async.RunSynchronously` is seen through.
let rec isTransientConnectFault (ex: exn) : bool =
    match ex with
    | null -> false
    | :? TimeoutException -> true
    | :? System.IO.IOException -> true
    | :? System.ObjectDisposedException -> true
    | _ ->
        ex.GetType().FullName.Contains("ConnectionLost", StringComparison.Ordinal)
        || (not (isNull ex.InnerException) && isTransientConnectFault ex.InnerException)

/// The next action for one readiness-probe iteration.
[<RequireQualifiedAccess>]
type ReadinessStep =
    | ProceedReady
    | KeepWaiting
    | FailCrashed
    | FailTimedOut

/// Pure decision for one readiness-probe iteration. Ordering matters: a
/// NON-transient probe error means the daemon was reached (it answered, just not
/// with a clean status) so we PROCEED and let the real check surface it; only a
/// transient connect fault consults liveness (fail fast if the process is gone)
/// and the deadline (give up as un-completable) before waiting again.
let decideReadinessStep (probe: Result<unit, exn>) (daemonAlive: bool) (deadlineReached: bool) : ReadinessStep =
    match probe with
    | Ok() -> ReadinessStep.ProceedReady
    | Error ex ->
        if not (isTransientConnectFault ex) then
            ReadinessStep.ProceedReady
        elif not daemonAlive then
            ReadinessStep.FailCrashed
        elif deadlineReached then
            ReadinessStep.FailTimedOut
        else
            ReadinessStep.KeepWaiting

/// Whether a daemon whose pid probed `liveness` is still running. Only `Gone` proves it
/// is not: every unknown leans ALIVE, because mis-declaring a live daemon dead is how a
/// pidfile gets deleted out from under a running process, and how `stop` reports a daemon
/// gone while it still scans.
///
/// The probe is `kill(pid, 0)` (`ProcessHelper.isProcessAlive`), the only one that holds
/// for this daemon: its argv is a bare `FsHotWatch.Cli.dll start` carrying neither the tool
/// name nor the workspace path, so no name- or path-based match can find it, and the `ps`
/// and `%cpu` readings available here are not dependable either.
let internal daemonAlive (liveness: FsHotWatch.ProcessHelper.Liveness) : bool =
    match liveness with
    | FsHotWatch.ProcessHelper.Liveness.Gone -> false
    | FsHotWatch.ProcessHelper.Liveness.Alive
    | FsHotWatch.ProcessHelper.Liveness.Unknown _ -> true

/// The production liveness probe: the one probe, read through `daemonAlive`.
let internal daemonPidAlive (pid: int) : bool =
    daemonAlive (FsHotWatch.ProcessHelper.isProcessAlive pid)

/// True unless the daemon's recorded PID is PROVABLY gone. Reads `.fshw/daemon.pid`;
/// a missing or unparseable pidfile is treated as ALIVE (unknown ⇒ keep waiting,
/// never mis-declare a crash), while a pid whose process no longer exists is a
/// proven crash (fail fast). Injectable file ops for testing.
let daemonProcessAliveWith (fileOps: FileOps) (repoRoot: string) : bool =
    let pidPath = Path.Combine(repoRoot, ".fshw", "daemon.pid")

    if not (fileOps.FileExists pidPath) then
        true
    else
        match Int32.TryParse((fileOps.ReadAllText pidPath).Trim()) with
        | false, _ -> true
        | true, pid -> daemonPidAlive pid

/// Stale pidfile hygiene: delete `.fshw/daemon.pid` when the process it names is
/// PROVABLY dead — cleaned up on the next command, not left for an external reaper.
/// Uses the SAME liveness read as the readiness gate (`daemonProcessAliveWith`), whose
/// unknowns all lean ALIVE, so a missing, unparseable, or undecidable pidfile is never
/// deleted (it might belong to a live daemon). Returns true iff a stale pidfile was
/// removed, and says so on stderr: hygiene the user can see, not infer.
let cleanStalePidfileWith (fileOps: FileOps) (repoRoot: string) : bool =
    let pidPath = Path.Combine(repoRoot, ".fshw", "daemon.pid")

    if fileOps.FileExists pidPath && not (daemonProcessAliveWith fileOps repoRoot) then
        try
            fileOps.DeleteFile pidPath
            eprintfn "  Cleaned up a stale daemon.pid (its process is gone)."
            true
        with ex ->
            FsHotWatch.Logging.debug
                "cli-hygiene"
                $"could not delete stale daemon.pid: %s{ex.GetType().Name}: %s{ex.Message}"

            false
    else
        false

let private cleanStalePidfile (repoRoot: string) : unit =
    cleanStalePidfileWith defaultFileOps repoRoot |> ignore

// --- `stop`: proving the daemon PROCESS is gone -------------------------------
//
// The client and the daemon are separate processes. `stop` puts a shutdown
// REQUEST on the pipe; the daemon acknowledges it and then unwinds its own work
// in its own time. So a quiet pipe proves the LISTENER is gone and nothing more
// — the process can still be scanning files after the last endpoint closed. The
// code below never conflates the two: only a process proven to have left the
// process table earns the success line.

/// The pid `.fshw/daemon.pid` names, or `None` when there is no pidfile or it does
/// not hold a positive number. `None` means "nothing to watch", never "nothing is
/// running" — the callers keep those apart.
let internal readDaemonPidWith (fileOps: FileOps) (repoRoot: string) : int option =
    let pidPath = FsHotWatch.PidFile.daemonPath repoRoot

    if not (fileOps.FileExists pidPath) then
        None
    else
        try
            FsHotWatch.PidFile.parse (fileOps.ReadAllText pidPath)
        with _ ->
            None

/// Whether some process holds the worktree's daemon lock (`.fshw/daemon.lock`). A
/// daemon holds it for its whole lifetime and the OS releases it when the process
/// goes, so unlike the pidfile and the pipe it cannot outlive or miss its daemon. The
/// probe takes the lock and lets go of it at once when it is free.
let internal daemonLockHeld (repoRoot: string) : bool =
    match FsHotWatch.RepositoryHost.tryLockWorktree repoRoot with
    | Some lock ->
        lock.Dispose()
        false
    | None -> true

/// The process-liveness, lock, clock and sleep boundaries `stop` needs, injected so
/// its outcome can be decided in a test with no daemon to kill and no real waiting.
type StopOps =
    {
        IsProcessAlive: int -> bool
        /// Whether a process holds the daemon lock of the worktree at this root.
        IsDaemonLockHeld: string -> bool
        Now: unit -> DateTime
        SleepMs: int -> unit
    }

let defaultStopOps: StopOps =
    { IsProcessAlive = daemonPidAlive
      IsDaemonLockHeld = daemonLockHeld
      Now = FsHotWatch.HostClock.awakeUtc
      SleepMs = fun (ms: int) -> Thread.Sleep ms }

/// How long `stop` keeps asking a live pipe to shut down before giving up.
[<Literal>]
let internal StopPipeQuietSeconds = 30.0

/// How long `stop` then waits for the daemon PROCESS to leave the process table
/// before saying, in as many words, that it is still there.
[<Literal>]
let internal StopProcessExitSeconds = 10.0

/// What a `stop` established about the daemon PROCESS — never about the pipe alone.
[<RequireQualifiedAccess>]
type StopOutcome =
    /// Nothing answered the pipe, no recorded process is alive, and the daemon lock is
    /// free. A no-op. What it establishes is that no daemon is REGISTERED (its pipe and
    /// pidfile are empty) and that no process holds the lock a daemon keeps for life.
    | NoneRegistered
    /// Nothing answered the pipe and no recorded process is alive, yet a process holds
    /// the daemon lock: a daemon the registry never learned of (one started in the
    /// foreground, AUTOMATION-657), or a `start` or `invalidate` holding it right now.
    /// The records and the process table disagree, and this stop stopped nothing.
    | UnregisteredLockHolder
    /// Shutdown was delivered and the recorded process is gone. The only success.
    | Stopped of daemons: int
    /// The recorded process was still alive at the deadline — whether or not the
    /// pipe ever answered. Carries the pid so the operator can check it directly.
    | StillAlive of pid: int * daemons: int
    /// Shutdown was delivered and the pipe went quiet, but there was no usable
    /// `.fshw/daemon.pid` to watch, so the exit is unproven in either direction.
    | Unverified of daemons: int

/// Ask every daemon on `pipeName` to shut down, then wait — bounded — for the
/// process `.fshw/daemon.pid` names to actually leave the process table.
///
/// What is signalled is unchanged: the shutdown REQUEST over IPC, iterated until
/// the pipe has been quiet for two consecutive probes (several daemons may share
/// one pipe, and the OS may still be tearing down the last endpoint). Nothing here
/// signals a pid. That matters for pid reuse: this code never delivers anything to
/// the number in the pidfile, so it cannot hit an unrelated process that inherited
/// it. Reuse can still make a dead daemon LOOK alive, which under-claims — and
/// under-claiming is the safe direction for a verb whose whole job is not to
/// over-claim.
let internal stopDaemonWith
    (ipc: IpcOps)
    (fileOps: FileOps)
    (stopOps: StopOps)
    (repoRoot: string)
    (pipeName: string)
    : StopOutcome =
    let pidPath = Path.Combine(repoRoot, ".fshw", "daemon.pid")

    // Read the pid BEFORE asking anything to shut down: a daemon that exits
    // cleanly deletes its own pidfile on the way out, so afterwards there is
    // nothing left to watch and every stop would read as unverifiable.
    let recordedPid = readDaemonPidWith fileOps repoRoot

    // What a stop that found nothing registered reports: the pipe and the pidfile are
    // records, and either can miss a live daemon, so the OS-held lock decides.
    let unregisteredOutcome () =
        if stopOps.IsDaemonLockHeld repoRoot then
            StopOutcome.UnregisteredLockHolder
        else
            StopOutcome.NoneRegistered

    let pipeDeadline = stopOps.Now().AddSeconds StopPipeQuietSeconds
    let mutable delivered = 0
    let mutable consecutiveQuiet = 0

    while consecutiveQuiet < 2 && stopOps.Now() < pipeDeadline do
        if ipc.IsRunning pipeName then
            consecutiveQuiet <- 0

            // One failed shutdown is tolerated — the OS may be tearing down the
            // pipe mid-call. Logged at debug so it stays diagnosable.
            try
                ipc.Shutdown pipeName |> Async.RunSynchronously |> ignore
                delivered <- delivered + 1
            with ex ->
                FsHotWatch.Logging.debug "cli-stop" $"Shutdown attempt failed: %s{ex.GetType().Name}: %s{ex.Message}"
        else
            consecutiveQuiet <- consecutiveQuiet + 1

        stopOps.SleepMs 100

    match recordedPid with
    | None ->
        // No pid to watch. If nothing answered the pipe either, nothing is
        // registered, and the lock says whether something runs unregistered; if
        // something did answer, the exit is simply unproven — say so.
        if delivered = 0 then
            unregisteredOutcome ()
        else
            StopOutcome.Unverified delivered
    | Some pid ->
        // Two independent proofs that the daemon we were watching is gone, because
        // either alone can be wrong:
        //   * the pidfile no longer names `pid` — the daemon deletes its own on a
        //     clean exit, and this still holds if the pid has since been REUSED;
        //   * `kill(pid, 0)` reports no such process — this holds when the daemon
        //     was killed hard and never reached its own cleanup.
        let gone () =
            readDaemonPidWith fileOps repoRoot <> Some pid
            || not (stopOps.IsProcessAlive pid)

        let exitDeadline = stopOps.Now().AddSeconds StopProcessExitSeconds

        while not (gone ()) && stopOps.Now() < exitDeadline do
            stopOps.SleepMs 100

        if not (gone ()) then
            // The pidfile stays: it names a process that is alive, and stranding a
            // live daemon beyond the reach of the next `stop` is the worse failure.
            StopOutcome.StillAlive(pid, delivered)
        else
            // Hygiene, in the one case that is safe: the pidfile still names the pid
            // we just watched leave the process table, which is what a `kill -9` or a
            // SIGTERM leaves behind. A pidfile naming anything else belongs to some
            // other daemon and is not ours to delete.
            if
                readDaemonPidWith fileOps repoRoot = Some pid
                && not (stopOps.IsProcessAlive pid)
            then
                try
                    fileOps.DeleteFile pidPath
                with ex ->
                    FsHotWatch.Logging.debug
                        "cli-stop"
                        $"could not delete daemon.pid: %s{ex.GetType().Name}: %s{ex.Message}"

            if delivered = 0 then
                unregisteredOutcome ()
            else
                StopOutcome.Stopped delivered

/// What a stop that began at `since` interrupted, in one line, when the daemon recorded
/// work in flight as it shut down (`Interruption`). `None` when it owned nothing.
let internal stopInterruptionNotice (since: DateTime) (repoRoot: string) : string option =
    FsHotWatch.Interruption.tryRead repoRoot
    |> FsHotWatch.Interruption.since since
    |> Option.map (fun record ->
        let work = String.concat ", " record.InFlight

        $"Interrupted work in flight: %s{work}. %s{FsHotWatch.Interruption.aftermath record} \
          (.fshw/interrupted.json).")

/// The reason a check records when it ended without publishing a verdict. A daemon shut
/// down under the check since it began says so, so that the cause is not guessed at.
let internal endedWithoutVerdictReason (since: DateTime) (repoRoot: string) : string =
    match FsHotWatch.Interruption.tryRead repoRoot |> FsHotWatch.Interruption.since since with
    | Some record -> $"the check was interrupted: %s{FsHotWatch.Interruption.describe record}"
    | None -> "the check ended without publishing a verdict for this invocation"

/// What `stop` prints, and the exit code that goes with it. The exit code is part of
/// the report, not decoration: a wrapper reads the code and never the prose, so a
/// message that claims nothing beside an exit 0 that claims everything is the same
/// lie in a quieter voice. Three codes, and they are the ones this CLI already uses
/// everywhere else (see `withCheckIpc`):
///
///   0 — established: the daemon is gone, or none is registered and its lock is free.
///   1 — established the opposite: it is still running, or an unregistered process
///       holds its lock. `stop` did not stop it.
///   2 — NOT established either way. The same "completeness unachievable" this tool
///       gives a check that could not reach a verdict, for the same reason: the run
///       did not produce the evidence its success would be made of.
let internal reportStopOutcome (outcome: StopOutcome) : int =
    match outcome with
    | StopOutcome.NoneRegistered ->
        // Worded as what was checked, never as "no daemon running": that is a claim
        // about the process table, made from records (AUTOMATION-657).
        UI.info
            "No daemon is registered here: nothing answered its pipe, .fshw/daemon.pid names no live \
             process, and .fshw/daemon.lock is free."

        0
    | StopOutcome.UnregisteredLockHolder ->
        UI.warn
            "No daemon is registered here (nothing answered its pipe, .fshw/daemon.pid names no live \
             process), but a process HOLDS .fshw/daemon.lock: a daemon running unregistered, or a \
             start or invalidate in progress. It was NOT stopped."

        UI.dimInfo "Find it:  lsof .fshw/daemon.lock    (names the holding pid)"
        UI.dimInfo "End it:   kill <pid>                (plain SIGTERM)"
        1
    | StopOutcome.Stopped 1 ->
        UI.success "Daemon stopped"
        0
    | StopOutcome.Stopped n ->
        UI.success $"%d{n} daemons stopped"
        0
    | StopOutcome.Unverified n ->
        // Exit 2, not 0. The benign reading — a daemon already on its way out, which
        // deleted its own pidfile before this `stop` looked — is real but
        // indistinguishable from a pidfile somebody removed out from under a daemon
        // that is still very much alive. Nothing here can tell those apart, and
        // "probably fine" is the claim this whole verb exists to stop making.
        UI.warn
            $"Shutdown delivered to %d{n} daemon(s) and the pipe is quiet, but .fshw/daemon.pid names no \
              process — whether one exited cannot be shown from here."

        UI.dimInfo "Nothing above says a daemon stopped, and nothing says one is running."
        UI.dimInfo "`fshw status` shows whether one is still answering."
        2
    | StopOutcome.StillAlive(pid, delivered) ->
        let sent =
            if delivered = 0 then
                "The pipe did not answer"
            else
                $"Shutdown was delivered to %d{delivered} daemon(s)"

        UI.warn
            $"%s{sent}, but the daemon process (pid %d{pid}) is STILL RUNNING \
              %.0f{StopProcessExitSeconds}s later. It was NOT stopped."

        UI.dimInfo $"Check it:  kill -0 %d{pid}    (exits 0 while the process is there)"
        UI.dimInfo $"End it:    kill %d{pid}       (plain SIGTERM)"
        UI.dimInfo ".fshw/daemon.pid is left in place — it names a process that is alive."
        1

/// The words `fshw status` prints when the running daemon's binary is not this CLI's:
/// status output computed by the wrong binary must never be presented silently as
/// current. Status itself does not restart (it is a read-only observer and a fresh
/// daemon would have nothing to report); the work-triggering verbs do, automatically.
let staleIdentityStatusWarning (reason: DaemonIdentity.StaleReason) : string =
    let what =
        match reason with
        | DaemonIdentity.StaleReason.NotRecorded ->
            "has no recorded binary identity (an fshw build that predates the identity handshake)"
        | DaemonIdentity.StaleReason.DifferentBinary recorded ->
            $"was started from a different fshw binary (%s{recorded.Version})"

    $"⚠ the running daemon %s{what} — this status reflects THAT build; \
      the next check/confirm/format/scan command restarts it automatically"

/// Effectful readiness gate. Probes the daemon with a lightweight RPC until it
/// answers (`Ready`), the daemon process is proven gone (`Crashed`), or the
/// readiness deadline elapses (`TimedOut`). Transient connect faults during a
/// cold-scan startup are retried after a one-time visible progress line. All
/// effects (probe / liveness / clock / sleep / progress) are injected so the loop
/// is deterministically testable.
let waitForDaemonReadyWith
    (probe: unit -> Result<unit, exn>)
    (isDaemonAlive: unit -> bool)
    (now: unit -> DateTime)
    (sleep: int -> unit)
    (onWaiting: unit -> unit)
    (pollMs: int)
    (deadlineSeconds: float)
    : DaemonReadiness =
    let deadline = now().AddSeconds(deadlineSeconds)
    let mutable announced = false

    let rec loop () =
        match probe () with
        | Ok() -> DaemonReadiness.Ready
        | Error ex ->
            match decideReadinessStep (Error ex) (isDaemonAlive ()) (now () >= deadline) with
            | ReadinessStep.ProceedReady -> DaemonReadiness.Ready
            | ReadinessStep.FailCrashed -> DaemonReadiness.Crashed
            | ReadinessStep.FailTimedOut -> DaemonReadiness.TimedOut
            | ReadinessStep.KeepWaiting ->
                if not announced then
                    onWaiting ()
                    announced <- true

                sleep pollMs
                loop ()

    loop ()

/// Readiness deadline for the check path. Deliberately generous (and DISTINCT
/// from the 5 s per-RPC connect timeout) so a cold-scan startup — analyzer
/// reflection load pegging cores — has room to become RPC-responsive before the
/// check is declared un-completable.
[<Literal>]
let DaemonReadinessTimeoutSeconds = 60.0

/// Production readiness gate: probe the daemon with a cheap `GetStatus` RPC,
/// retrying transient connect faults until it answers or the deadline elapses.
let private waitForDaemonReady
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (deadlineSeconds: float)
    : DaemonReadiness =
    let probe () =
        try
            ipc.GetStatus pipeName |> Async.RunSynchronously |> ignore
            Ok()
        with ex ->
            Error(unwrapIpcException ex)

    waitForDaemonReadyWith
        probe
        (fun () -> daemonProcessAliveWith defaultFileOps repoRoot)
        FsHotWatch.HostClock.awakeUtc
        Thread.Sleep
        (fun () -> eprintfn "  Waiting for the daemon to finish starting...")
        200
        deadlineSeconds

/// Options assembled from parsed global flags.
type GlobalOptions =
    {
        NoCache: bool
        /// What a daemon this process runs (`start`) does with the test runs it owes.
        OwedRuns: DaemonConfig.OwedRuns
        NoWarnFail: bool
        /// The agent-mode choice made on the command line (`--agent` / `--no-agent`) or
        /// by their env vars (`FS_HOT_WATCH_AGENT` / `FS_HOT_WATCH_NO_AGENT`). `None`
        /// when neither said anything: `.fshw.json`'s `agent` key then decides. See
        /// `resolveAgentMode`.
        AgentMode: bool option
        CompactMode: bool
        /// Global `-v/--verbose` was set. Drives debug logging AND `dead-code`'s
        /// "why is this unreachable" reasons (the standalone test-prune CLI spells
        /// the latter as its own `--verbose`; here the global flag carries it).
        Verbose: bool
        DaemonExtraArgs: string
        /// Log lines `.fshw.json` wrote while it loaded, held for the agent transcript
        /// (`holdConfigLogInto`). Empty when they went to stderr as usual.
        HeldConfigLog: string list
    }

let defaultGlobalOptions =
    { NoCache = false
      OwedRuns = DaemonConfig.OwedRuns.AsConfigured
      NoWarnFail = false
      AgentMode = None
      CompactMode = false
      Verbose = false
      DaemonExtraArgs = ""
      HeldConfigLog = [] }

/// The flag that starts a daemon with its owed test runs held (`GlobalFlag.HoldOwedRuns`).
let private holdOwedRunsFlag = "--hold-owed-runs"

/// The flags `command` starts a daemon with. `test-rerun` holds the runs that daemon owes:
/// with no full-suite baseline they are the whole suite, and the rerun would queue behind
/// it (FSHW-221). `--allow-full-suite` asks for that run.
let internal daemonExtraArgsFor (command: Command) (opts: GlobalOptions) : string =
    match command, opts.OwedRuns with
    | TestRerun flags, DaemonConfig.OwedRuns.AsConfigured when not (List.contains AllowFullSuite flags) ->
        $"%s{opts.DaemonExtraArgs}%s{holdOwedRunsFlag} "
    | _ -> opts.DaemonExtraArgs

/// Whether a command renders for an agent. Precedence: an explicit choice (`--agent` /
/// `--no-agent`, or their env vars — `GlobalOptions.AgentMode`) > the configuration's
/// `agent` key > off. An explicit `--compact` asks for a human render, so it also beats
/// the configured agent mode; an explicit `--agent` still beats `--compact`.
let internal resolveAgentMode (explicitAgent: bool option) (compactMode: bool) (configured: bool) : bool =
    match explicitAgent with
    | Some explicitChoice -> explicitChoice
    | None -> configured && not compactMode

/// The render mode for `opts` on a repository whose configuration sets the `agent` key
/// to `configuredAgent`.
let internal renderModeFor (opts: GlobalOptions) (configuredAgent: bool) : ProgressRenderer.RenderMode =
    pickMode (resolveAgentMode opts.AgentMode opts.CompactMode configuredAgent) opts.CompactMode

/// Delete a file, swallowing any exception: in a bulk cleanup loop one bad item
/// shouldn't halt the rest. The exception class is logged at debug so failures are
/// still diagnosable on `--verbose`.
let tryDeleteForCleanup (path: string) : string option =
    try
        File.Delete(path)
        Some path
    with ex ->
        FsHotWatch.Logging.debug "cli-cleanup" $"Skipping %s{path}: %s{ex.GetType().Name}: %s{ex.Message}"
        None

/// Delete coverage baseline + partial JSON for every configured test project
/// (skipping those with coverage opted out). Returns the list of paths that
/// were actually removed — empty when nothing was present. Pure wrt. the
/// filesystem inputs; safe to call when the coverage directory doesn't exist.
let refreshCoverageBaseline (repoRoot: string) (config: DaemonConfiguration) : string list =
    match config.Tests with
    | None -> []
    | Some t ->
        t.Projects
        |> List.filter (fun p -> p.Coverage)
        |> List.collect (fun p ->
            let dir = Path.Combine(repoRoot, t.CoverageDir, p.Project)

            [ FsHotWatch.TestPrune.CoverageArtifacts.BaselineName
              FsHotWatch.TestPrune.CoverageArtifacts.PartialName ]
            |> List.map (fun name -> Path.Combine(dir, name))
            |> List.filter File.Exists
            |> List.choose tryDeleteForCleanup)

// ----------------------------------------------------------------------------
// Run-level hooks.
//
// A `beforeRun`/`afterRun` pair that brackets a WHOLE `check`/`confirm` run —
// distinct from `tests.beforeRun`, which the daemon runs per test run inside its
// tests slot. The first consumer uses them to acquire and release a box-wide
// gate-lock so two concurrent runs serialize.
//
//   * `beforeRun` is a FAIL-CLOSED preflight: it runs BEFORE the daemon is
//     contacted (it IS the lock acquire), and a non-zero exit aborts with exit 2
//     (un-completable, NOT the "failures found" exit 1) and runs no plugin work.
//   * `afterRun` is a `finally`: it fires on success, on a red verdict, and on a
//     throw. A plain `finally` does NOT run when the process is signalled, so
//     SIGINT/SIGTERM handlers fire it too — sharing ONE idempotency latch, so it
//     runs EXACTLY once. Its own exit code is best-effort: a failing afterRun is
//     logged loudly but never flips the run's verdict.
//
// SIGKILL is OUT OF SCOPE — it cannot be trapped, so a lock leaked by `kill -9` is
// the consumer's TTL problem to reclaim.
// ----------------------------------------------------------------------------

/// The timeout (seconds) bounding each run-level hook: `runHookTimeoutSec` →
/// global `timeoutSec` → `DefaultGlobalTimeoutSec`. A run-level hook is ALWAYS
/// bounded — even when the global timeout is explicitly disabled — because a lock
/// hook that hangs forever is worse than the lock it guards.
let internal resolveRunHookTimeoutSec (config: DaemonConfiguration) : int =
    config.RunHookTimeoutSec
    |> Option.orElse config.TimeoutSec
    |> Option.defaultValue DefaultGlobalTimeoutSec

/// Wrap a run-hook callback in an idempotency latch: the returned closure runs
/// `run` at most ONCE, no matter how many times (or from how many threads) it is
/// invoked. The `finally` and every signal handler call the SAME latched closure,
/// so afterRun fires exactly once. Pure wrt the injected `run`, so the
/// exactly-once contract is unit-testable without a real shell-out or signal.
let internal makeRunOnce (run: unit -> unit) : unit -> unit =
    let latch = ref 0

    fun () ->
        if Interlocked.Exchange(latch, 1) = 0 then
            run ()

/// The signal a run received, shared between the signal handler and the run's own
/// thread. The handler records its exit code BEFORE it tears the run down, and the
/// teardown is what ends a hook the run's thread is waiting on, so that thread sees
/// the record by the time it sees the hook end: a run interrupted in a hook exits
/// with the signal's code, never with the hook-failure code it would otherwise race
/// the handler to `exit` with.
/// Whether a signal is the run's first, whose handler tears the run down, or one that
/// arrived after it (FSHW-68).
[<RequireQualifiedAccess>]
type internal SignalArrival =
    | First
    | AfterFirst

[<Sealed>]
type internal RunSignal() =
    let mutable code = 0
    let finalized = new ManualResetEventSlim(false)

    /// Record `signalCode`; the first signal wins, a later one changes nothing.
    member _.Record(signalCode: int) : SignalArrival =
        match Interlocked.CompareExchange(&code, signalCode, 0) with
        | 0 -> SignalArrival.First
        | _ -> SignalArrival.AfterFirst

    /// The recorded exit code, if the run has been signalled.
    member _.Code: int option =
        match Volatile.Read(&code) with
        | 0 -> None
        | recorded -> Some recorded

    /// The handler's teardown has finished, whatever it managed to do.
    member _.MarkFinalized() : unit = finalized.Set()

    /// The code the run exits with: `runCode`, unless the run was signalled. Then it is
    /// the signal's code, returned only once the handler's teardown has finished, so the
    /// run's thread cannot end the process under a teardown still in flight.
    member this.Settle(runCode: int) : int =
        match this.Code with
        | None -> runCode
        | Some signalCode ->
            finalized.Wait()
            signalCode

/// What a run-level signal handler does: record `code` on `signal`, run `afterRun`,
/// then `exitWith code`. Only the FIRST signal runs `afterRun`: a later one (a group
/// signal and the one a parent forwards, or SIGTERM then SIGHUP) waits for that teardown
/// to finish and exits with the first signal's code, the one its verdict records. Run
/// again concurrently, the teardown published the verdict twice and the second
/// publisher waited on the first one's lock (FSHW-68); exiting at once would end the
/// process under the first one's write.
/// Extracted from the registration lambdas so the contract is unit-testable WITHOUT
/// delivering a real OS signal, which in a test host could trip the runner's own
/// signal handling. `128 + signum` is the shell convention for "killed by signal N".
let internal onRunSignal (signal: RunSignal) (afterRun: unit -> unit) (exitWith: int -> unit) (code: int) : unit =
    match signal.Record code with
    | SignalArrival.First ->
        try
            afterRun ()
        finally
            signal.MarkFinalized()

        exitWith code
    | SignalArrival.AfterFirst -> exitWith (signal.Settle code)

/// Install SIGINT (via `Console.CancelKeyPress`), SIGTERM and SIGHUP (via POSIX
/// `PosixSignalRegistration`) handlers that run `onRunSignal signal afterRun exitWith` — a
/// plain `finally` does NOT run when the process is signalled, so without this afterRun
/// would be skipped on exactly the abort path a gate-lock release cannot afford to miss.
/// Each handler cancels the default terminate (`e.Cancel`/`ctx.Cancel <- true`) so the
/// process stays alive long enough to run afterRun. Returns a disposable that
/// unregisters all three.
///
/// `exitWith` is INJECTED so a test can signal itself and observe afterRun fire without
/// the handler terminating the test process; production passes `exit`.
let internal installRunSignalHandlers
    (signal: RunSignal)
    (afterRun: unit -> unit)
    (exitWith: int -> unit)
    : IDisposable =
    let onCancelKey =
        ConsoleCancelEventHandler(fun _ (e: ConsoleCancelEventArgs) ->
            e.Cancel <- true
            onRunSignal signal afterRun exitWith 130) // 128 + SIGINT(2)

    Console.CancelKeyPress.AddHandler onCancelKey

    let sigterm =
        PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            fun (ctx: PosixSignalContext) ->
                ctx.Cancel <- true
                onRunSignal signal afterRun exitWith 143 // 128 + SIGTERM(15)
        )

    // A closing terminal sends SIGHUP, whose default action ends the process with no
    // `afterRun`: the hook in flight outlives the run and no verdict is written.
    let sighup =
        PosixSignalRegistration.Create(
            PosixSignal.SIGHUP,
            fun (ctx: PosixSignalContext) ->
                ctx.Cancel <- true
                onRunSignal signal afterRun exitWith 129 // 128 + SIGHUP(1)
        )

    { new IDisposable with
        member _.Dispose() =
            Console.CancelKeyPress.RemoveHandler onCancelKey
            sigterm.Dispose()
            sighup.Dispose() }

// ----------------------------------------------------------------------------
// Daemon signals.
//
// A foreground daemon is ended by a signal from whatever supervises it: `timeout`
// and service managers send SIGTERM, a closing terminal SIGHUP, Ctrl-C SIGINT. The
// trees the daemon spawned (test hosts, their browsers) may run outside its process
// group, so a signal sent to the group does not reach them. The daemon takes them
// down itself, through its process registry, before it unwinds, and logs one line
// naming the signal and what it reaped.
// ----------------------------------------------------------------------------

/// How long a signalled daemon may take to unwind once its children are reaped,
/// before it exits without finishing.
let internal DaemonSignalExitBound = TimeSpan.FromSeconds 30.0

/// The log line a signalled daemon writes once it has reaped its children: the
/// signal, the pids whose termination was established, and any it could not
/// establish (the registry names those itself, in a LEAKED line each).
let internal daemonShutdownLine (signalName: string) (owned: int list) (leaked: int list) : string =
    let render pids =
        match pids with
        | [] -> "none"
        | _ -> pids |> List.map string |> String.concat ","

    let reaped = owned |> List.filter (fun pid -> not (List.contains pid leaked))
    let line = $"shutdown: signal=%s{signalName} reaped=%s{render reaped}"

    if List.isEmpty leaked then
        line
    else
        $"%s{line} unconfirmed=%s{render leaked}"

/// What a daemon does on a signal: record it, reap every child its registries own, log
/// the shutdown line, and ask the daemon to stop. The reap comes first and does not wait
/// for the daemon's own unwind, so the children are gone even when that unwind is slow.
/// `stop` is what an IPC shutdown request does (cancel the run), handed the signal as
/// the cause the daemon logs as it stops (`DaemonStop`).
///
/// `registries` is read when the signal arrives: a per-worktree daemon has one, a
/// repository host one per live session. They are reaped concurrently, so the bounded
/// wait is paid once, not once per session, and the one line names every pid.
let internal onDaemonSignal
    (signal: RunSignal)
    (registries: unit -> ProcessRegistry.Registry list)
    (stop: DaemonStop.StopCause -> unit)
    (received: DaemonStop.DaemonSignal)
    : unit =
    signal.Record(DaemonStop.DaemonSignal.exitCode received) |> ignore

    try
        let registries = registries ()
        let owned = registries |> List.collect _.LivePids()

        let leakedPids () =
            registries |> List.collect (fun r -> r.Leaks |> List.map _.Pid)

        let leakedBefore = leakedPids () |> Set.ofList

        registries
        |> List.map (fun r -> Threading.Tasks.Task.Run(fun () -> r.KillAll()))
        |> Array.ofList
        |> Threading.Tasks.Task.WaitAll

        let leaked =
            leakedPids ()
            |> List.filter (fun pid -> not (leakedBefore.Contains pid) && List.contains pid owned)

        FsHotWatch.Logging.warn "daemon" (daemonShutdownLine (DaemonStop.DaemonSignal.name received) owned leaked)
    finally
        signal.MarkFinalized()
        stop (DaemonStop.Signal received)

/// Install SIGINT, SIGTERM and SIGHUP handlers for a daemon: each runs `onDaemonSignal`
/// and cancels the default terminate, so the daemon unwinds (pidfile, lock, pipe) as an
/// IPC shutdown would. `exitWith` ends the process if that unwind has not finished
/// within `DaemonSignalExitBound`; a signal must still end the daemon.
let internal installDaemonSignalHandlers
    (signal: RunSignal)
    (registries: unit -> ProcessRegistry.Registry list)
    (stop: DaemonStop.StopCause -> unit)
    (exitWith: int -> unit)
    : IDisposable =
    let register (received: DaemonStop.DaemonSignal) =
        PosixSignalRegistration.Create(
            DaemonStop.DaemonSignal.posix received,
            fun (ctx: PosixSignalContext) ->
                ctx.Cancel <- true

                if signal.Code.IsNone then
                    onDaemonSignal signal registries stop received

                    Threading.Tasks.Task
                        .Delay(DaemonSignalExitBound)
                        .ContinueWith(fun (_: Threading.Tasks.Task) ->
                            FsHotWatch.Logging.error
                                "daemon"
                                $"shutdown: still unwinding %s{string DaemonSignalExitBound} after %s{DaemonStop.DaemonSignal.name received}; exiting without finishing"

                            exitWith (DaemonStop.DaemonSignal.exitCode received))
                    |> ignore
        )

    let registrations =
        [ register DaemonStop.SigInt
          register DaemonStop.SigTerm
          register DaemonStop.SigHup ]

    { new IDisposable with
        member _.Dispose() =
            for registration in registrations do
                registration.Dispose() }

/// The timed-hook plumbing BOTH run brackets share: run ONE hook, measure it against
/// the invocation's clock, and accumulate the `HookVerdict` + `TimingSpan` pair a
/// verdict records as its evidence. Locked, because the ordinary path and a signal
/// finalizer can both reach it.
type internal RunHookRunner =
    {
        /// `scope` (`run.beforeRun` / `run.afterRun`) -> label -> command ->
        /// (succeeded, captured output).
        RunTimed: string -> string -> string -> bool * string
        /// Everything measured so far, in the order it ran.
        Collected: unit -> Verdict.HookVerdict list * Verdict.TimingSpan list
        /// Wait, up to the timeout, until no hook is running; true when none is. A
        /// signal's teardown kills the hook the run's thread is waiting on, and that
        /// thread records it: the teardown waits for the record before it publishes.
        AwaitIdle: TimeSpan -> bool
    }

/// Where a run-level hook's output goes while the hook runs: the run's own stderr, read
/// at each write, so a run whose console `AgentEnvelope.capture` redirected writes to
/// its transcript. That writer is synchronized, and so is the default console's.
let internal relayToConsole (chunk: string) : unit = Console.Error.Write chunk

/// How long a signal's teardown waits for the hooks in flight to be recorded.
let internal runHookSettleTimeout = TimeSpan.FromSeconds 5.0

let internal makeRunHookRunner
    (repoRoot: string)
    (config: DaemonConfiguration)
    (invocation: Verdict.Invocation)
    (signal: RunSignal)
    (relay: string -> unit)
    : RunHookRunner =
    let timeoutSec = Some(resolveRunHookTimeoutSec config)
    let hookEvidence = ResizeArray<Verdict.HookVerdict * Verdict.TimingSpan>()
    let inFlight = ref 0

    { RunTimed =
        fun scope label cmd ->
            lock hookEvidence (fun () -> inFlight.Value <- inFlight.Value + 1)

            try
                // The signal is recorded before its teardown kills anything, so a hook
                // that fails once a signal arrived after its start was ended by it. A hook
                // the teardown itself runs (afterRun) starts signalled, and its failure is
                // its own.
                let signalledAtStart = signal.Code.IsSome

                let stopped () =
                    not signalledAtStart && signal.Code.IsSome

                let startOffsetMs = Verdict.Invocation.elapsedMs invocation
                let stopwatch = Diagnostics.Stopwatch.StartNew()
                // A run-level hook takes no cancellation token: the only cancellation that
                // reaches it is the run's process scope refusing the launch, because the run
                // was interrupted before the hook started, or while it was starting (after
                // the spawn, before its admission). That refusal is how the hook ended, not
                // an escape from the run, so it is the hook's failed outcome like any hook
                // the interruption killed after admitting it.
                let success, output =
                    try
                        makeShellHookWithResult label (Some relay) timeoutSec repoRoot stopped cmd ()
                    with :? OperationCanceledException as refused ->
                        FsHotWatch.Logging.error label $"%s{label} did not run: %s{refused.Message}"
                        false, refused.Message

                stopwatch.Stop()

                lock hookEvidence (fun () ->
                    hookEvidence.Add(
                        { Scope = scope
                          StepIndex = 1
                          StepCount = 1
                          Command = cmd
                          ElapsedMs = stopwatch.ElapsedMilliseconds
                          Outcome =
                            if success then "ok"
                            elif stopped () then "signalled"
                            else "fail" },
                        { Scope = scope
                          StartOffsetMs = startOffsetMs
                          // On the invocation's timeline, the same clock as its offset; the
                          // hook record above keeps the step's own running time.
                          ElapsedMs = max 0L (Verdict.Invocation.elapsedMs invocation - startOffsetMs)
                          Detail = Some cmd }
                    ))

                success, output
            finally
                lock hookEvidence (fun () ->
                    inFlight.Value <- inFlight.Value - 1
                    Monitor.PulseAll hookEvidence)
      Collected = fun () -> lock hookEvidence (fun () -> hookEvidence |> Seq.toList |> List.unzip)
      AwaitIdle =
        fun timeout ->
            lock hookEvidence (fun () ->
                while inFlight.Value > 0 && Monitor.Wait(hookEvidence, timeout) do
                    ()

                inFlight.Value = 0) }

/// afterRun as a latched, best-effort teardown. `makeShellHookWithResult`
/// already logs a failure (and its output) at error; the extra line here says
/// the ONE thing that matters at this layer — the verdict is unchanged.
let internal makeAfterRunHook (config: DaemonConfiguration) (runner: RunHookRunner) : unit -> unit =
    makeRunOnce (fun () ->
        match config.AfterRun with
        | None -> ()
        | Some cmd ->
            let (success, _) = runner.RunTimed "run.afterRun" "afterRun" cmd

            if not success then
                FsHotWatch.Logging.error
                    "afterRun"
                    "afterRun hook exited non-zero (see the failure above) — the run's exit code is \
                     UNCHANGED; a run-level teardown failure never alters the verdict.")

/// The `beforeRun` preflight both brackets run, timed. Its output reached the console
/// as the hook wrote it (the runner's relay), so a refused preflight has already shown
/// WHY above this line, and the failure report the hook runner logs repeats it.
/// `true` means "proceed".
let internal runBeforeRunHook (config: DaemonConfiguration) (runner: RunHookRunner) (signal: RunSignal) : bool =
    match config.BeforeRun with
    | None -> true
    | Some cmd ->
        let (success, _) = runner.RunTimed "run.beforeRun" "beforeRun" cmd

        match success, signal.Code with
        | true, _ -> ()
        | false, Some code ->
            eprintfn "fshw: the run was signalled while beforeRun ran — the hook was stopped, not failed (exit %d)" code
        | false, None ->
            eprintfn
                "fshw: beforeRun hook failed — aborting the run before any check ran (the daemon was not contacted); its output is above"

        success

/// Which verdict verb a run-hook verb brackets.
let private verdictCommandOf (verb: RunHookCommand) : Verdict.Command =
    match verb with
    | RunHookCommand.Check -> Verdict.Check
    | RunHookCommand.Confirm -> Verdict.Confirm

/// The processes a run-level bracket starts in the CLI's own process: its hooks. The
/// daemon reaps what its plugins start; nothing reaps what the CLI starts unless the
/// run does, so a run owns a process scope for its whole length.
[<Sealed>]
type internal RunProcessScope() =
    let processes = ProcessRegistry.Registry()
    let installed = ProcessRegistry.install processes
    let reap = makeRunOnce (fun () -> processes.KillAll())

    /// Kill whatever the run still has running, such as a hook it was interrupted in.
    /// Once; the run starts nothing after it.
    member _.Reap() : unit = reap ()

    /// Run `teardown` (afterRun) in a scope of its own, and reap what it leaves
    /// running. Its own scope, because the run's is shut by then, and because on a
    /// signal this runs on the handler's thread, which the run's scope does not reach.
    member _.Teardown(teardown: unit -> unit) : unit =
        let scope = ProcessRegistry.Registry()

        try
            using (ProcessRegistry.install scope) (fun _ -> teardown ())
        finally
            scope.KillAll()

    interface IDisposable with
        member _.Dispose() =
            reap ()
            installed.Dispose()

/// Why a signalled run's record is incomplete.
let internal signalledReason = "the run was signalled before the check could finish"

/// Bracket a `check`/`confirm` run with the run-level `beforeRun`/`afterRun` hooks.
/// See the section header above for the full contract.
///
/// EVERY run is an invocation now, hooks or no hooks: it gets an id
/// the verdict is stamped with, a clock the observed wall time is read from, and a
/// signal finalizer — because the wrapper is the only party that knows the run was
/// interrupted, and a prior green must not survive a Ctrl-C as the answer. What the
/// hooks add on top is their own timed, named evidence: each `run.beforeRun` /
/// `run.afterRun` step is measured here and attached to the verdict the action
/// published, by invocation id, so an overlapping check cannot receive them.
///
/// Works for BOTH transports because it wraps the ACTION, whatever it is: the
/// daemon path (`queryPluginIn`) and `--run-once` (`RunOnceCheck.runOnceAndVerdict`)
/// are the same `action invocation` from here.
///
/// `installSignals` is INJECTED so a test can drive the signal finalizer without
/// delivering a real OS signal to the test host; production passes
/// `installRunSignalHandlers`. `caller` is passed in for the same reason (FSHW-15): a test
/// host inherits the environment of whatever started it, a gate's included, and production
/// reads it from the environment once, in `withRunHooksCommand`.
let internal withRunHooksCommandUsingSignals
    (caller: RunRecordOf.Caller)
    (installSignals: RunSignal -> (unit -> unit) -> (int -> unit) -> IDisposable)
    (command: Verdict.Command)
    (repoRoot: string)
    (config: DaemonConfiguration)
    (action: Verdict.Invocation -> int)
    : int =
    let invocation = Verdict.Invocation.start ()

    // Claim the repo BEFORE anything runs, and hold it until the
    // verdict for this invocation is on disk. This bracket is the right — and the only
    // — place for it: both transports reach it (`queryPluginIn` and
    // `RunOnceCheck.runOnceAndVerdict` are the same `action invocation` from here), and
    // it already owns the one finalizer that every way out passes through, so the claim
    // cannot outlive the run it describes.
    //
    // Best-effort, like publishing the verdict: `acquire` returns `None` when `.fshw/`
    // cannot be written, and the run proceeds. A marker is an additional surface, never
    // a new way to fail.
    //
    // A run killed before its finalizer left only its claim; record it as killed before
    // this run claims (AUTOMATION-2043), so its record precedes this one's.
    RunRecordOf.recordKilled repoRoot DateTime.UtcNow

    let claim = RunClaim.acquire repoRoot (Verdict.Command.token command) invocation.Id

    // This invocation's line in `.fshw/runs.jsonl`. Latched: the finalizer and the
    // beforeRun refusal both reach it, and a run has one record.
    let recorded = ref 0

    let recordRun (ending: RunRecordOf.Ending) =
        if Threading.Interlocked.Exchange(&recorded.contents, 1) = 0 then
            RunRecordOf.record repoRoot caller command invocation ending

    // Latched, because the ordinary finalizer, a late signal and the scope exit below
    // all reach it and a released claim must not warn about being released twice.
    let releaseClaim = makeRunOnce (fun () -> RunClaim.release repoRoot claim)

    // The backstop for the paths `finalize` does not run through — the beforeRun
    // refusal, and any escape this function grows later. `Environment.Exit` does not
    // unwind, so the signal path releases explicitly inside `finalize` rather than
    // relying on this.
    use _claimHeld =
        { new IDisposable with
            member _.Dispose() = releaseClaim () }

    // The run's own processes: its hooks, which run here in the CLI rather than in the
    // daemon. A run that ends, or is interrupted in one of them, reaps them.
    use processes = new RunProcessScope()

    // Installed for EVERY invocation, not only those with an afterRun: a signalled run
    // has no verdict of its own unless this writes one, and a prior green left on disk
    // would read as the answer.
    let signal = RunSignal()

    let runner = makeRunHookRunner repoRoot config invocation signal relayToConsole
    let evidence = runner.Collected
    let afterRun = makeAfterRunHook config runner


    // Attach the wrapper's evidence — hook steps, their spans, the observed wall time
    // — to the verdict THIS invocation produced. Latched: the ordinary finalizer and a
    // late signal must not append the same hooks twice. Refused (and said so) when a
    // newer invocation already owns the file.
    let attach =
        makeRunOnce (fun () ->
            // A signal's teardown has just killed the hook the run's thread waits on;
            // that hook belongs in this record, so wait for the thread to file it.
            runner.AwaitIdle runHookSettleTimeout |> ignore
            let hooks, spans = evidence ()

            if
                not (
                    Verdict.tryAugment
                        repoRoot
                        invocation.Id
                        hooks
                        spans
                        (Verdict.Invocation.timingReasons invocation)
                        (Some(Verdict.Invocation.elapsedMs invocation))
                )
            then
                FsHotWatch.Logging.warn
                    "hooks"
                    "The run verdict changed before hook timing could be attached; left the newer verdict untouched.")

    // The one finalizer for every way out. `terminal` names how the run ended when it
    // did not end by publishing normally: `downgrade` says whether a verdict this
    // invocation ALREADY published must be downgraded to incomplete (an exception or
    // signal after the publish) or left as it is (the action returned normally and
    // simply never published — the fallback is written where nothing owns the file or
    // an EARLIER invocation does, never over a verdict published after this run began;
    // see `Verdict.tryPublishTerminal`). Publishing the terminal record is best-effort like every other verdict
    // write: a `.fshw/` that cannot be written must not turn into a second failure.
    let finalize (reason: string) (downgrade: bool) : unit =
        // Whatever the run still has running goes first: interrupted in a hook, that
        // hook's tree must not outlive the run, and it must not race the teardown.
        processes.Reap()
        processes.Teardown afterRun

        try
            // A signalled run's record carries the signal's code, as the process does.
            let exitCode = signal.Code |> Option.defaultValue Verdict.incompleteExitCode

            Verdict.tryPublishTerminal repoRoot config.Exclude command invocation reason downgrade exitCode
            |> ignore

            attach ()
        with
        | :? IOException as ex ->
            FsHotWatch.Logging.warn "verdict" $"could not publish the terminal verdict: %s{ex.Message}"
        | :? UnauthorizedAccessException as ex ->
            FsHotWatch.Logging.warn "verdict" $"could not publish the terminal verdict: %s{ex.Message}"

        // The run's record, from the verdict now on disk, before the claim goes: a run
        // killed between the two leaves its claim, and is recorded as killed instead.
        recordRun (
            match signal.Code with
            | Some code -> RunRecordOf.Ending.Signalled code
            | None when downgrade -> RunRecordOf.Ending.Threw reason
            | None -> RunRecordOf.Ending.Returned
        )

        // LAST, and outside the try: the claim is released only once
        // this invocation's verdict is on disk, so there is no instant in which the file
        // is both unclaimed and describing an earlier run. A publish that threw still
        // releases — a run that has ended is not in flight, whatever it managed to
        // write.
        releaseClaim ()

    use _signals = installSignals signal (fun () -> finalize signalledReason true) exit

    // beforeRun FIRST — before `action`, hence before the daemon is contacted —
    // and FAIL-CLOSED.
    let proceed = runBeforeRunHook config runner signal

    if not proceed && signal.Code.IsSome then
        // The hook failed because the signal's teardown killed it. The handler published
        // the signalled verdict; a hook-failure record here would overwrite it with the
        // wrong cause.
        signal.Settle 2
    elif not proceed then
        // Fail-closed: exit 2, NOT 1. afterRun does NOT fire here — beforeRun is
        // the acquire, and a failed acquire has nothing for afterRun to release
        // (afterRun brackets the ACTION, which never began). Nothing else will
        // publish, so the refusal — and the timed hook that made it — is the record.
        let hooks, spans = evidence ()

        Verdict.writeHookFailure
            repoRoot
            config.Exclude
            command
            invocation
            hooks
            spans
            "the top-level beforeRun hook failed before the daemon was contacted"

        recordRun RunRecordOf.Ending.Returned
        signal.Settle 2
    else
        let mutable captured: Runtime.ExceptionServices.ExceptionDispatchInfo option = None

        let exitCode =
            try
                action invocation
            with ex ->
                captured <- Some(Runtime.ExceptionServices.ExceptionDispatchInfo.Capture ex)
                2

        match captured with
        | Some error ->
            finalize
                $"the check terminated with an exception before it could finish: %s{error.SourceException.Message}"
                true

            error.Throw()
            exitCode
        | None ->
            finalize (endedWithoutVerdictReason invocation.OriginUtc repoRoot) false
            signal.Settle exitCode

let internal withRunHooksCommand
    (command: Verdict.Command)
    (repoRoot: string)
    (config: DaemonConfiguration)
    (action: Verdict.Invocation -> int)
    : int =
    withRunHooksCommandUsingSignals
        (RunRecordOf.Caller.ofEnvironment Environment.GetEnvironmentVariable)
        installRunSignalHandlers
        command
        repoRoot
        config
        action

/// The bracket as a `check`, for an action that does not need its invocation.
let withRunHooks (repoRoot: string) (config: DaemonConfiguration) (action: unit -> int) : int =
    withRunHooksCommand Verdict.Check repoRoot config (fun _ -> action ())

/// Does the config select `verb` for run-level hook bracketing?
///
/// Pure, so the verb policy is unit-testable without spawning a shell, touching a
/// daemon, or running a hook. An absent `runHookCommands` resolves to BOTH verbs
/// upstream in `DaemonConfig`, so a `false` here always reflects a deliberate
/// config entry rather than a defaulting accident.
let internal runHooksApplyTo (config: DaemonConfiguration) (verb: RunHookCommand) : bool =
    Set.contains verb config.RunHookCommands

/// Bracket `action` with the run-level hooks IFF `runHookCommands` selects `verb`.
///
/// A verb the config does not select is a straight `action ()` — no latch, no signal
/// handlers, no shell-out — so a consumer gating only `confirm` pays nothing on the
/// `check` inner loop it runs constantly. Sits OUTSIDE `withRunHooks` so the bracket
/// mechanics and the verb policy stay separately testable.
///
/// The rule is purely "which verb was invoked": `--run-once` and the daemon path get
/// the identical decision, and there is no cheapness heuristic through which CI could
/// silently lose the gate.
let internal withRunHooksForInvocation
    (verb: RunHookCommand)
    (repoRoot: string)
    (config: DaemonConfiguration)
    (action: Verdict.Invocation -> int)
    : int =
    let command = verdictCommandOf verb

    // A verb the config does not select still runs as an invocation
    // (id, clock, signal finalizer) — it just has no hooks to time.
    let selectedConfig =
        if runHooksApplyTo config verb then
            config
        else
            { config with
                BeforeRun = None
                AfterRun = None }

    withRunHooksCommand command repoRoot selectedConfig action

let withRunHooksFor
    (verb: RunHookCommand)
    (repoRoot: string)
    (config: DaemonConfiguration)
    (action: unit -> int)
    : int =
    withRunHooksForInvocation verb repoRoot config (fun _ -> action ())

/// The run-level hooks WITHOUT the in-flight claim, the terminal verdict, or any
/// ownership of `.fshw/verdict.json`.
///
/// Run-level hooks do TWO separable jobs. They BRACKET heavy work, so a consumer's
/// gate-lock has something to guard and a claim can say a run is in flight. And they
/// CHECK what the verdict's tree hash does NOT cover — an index, a doc set, any file a
/// consumer deliberately excludes from the verdict's inputs so that editing it does not
/// invalidate a green. `confirm`'s fast path needs the second job and must not take the
/// first: it starts no daemon, sets no scope and runs no test, but it DOES certify a
/// tree.
///
/// Fusing the two would be wrong, not merely wasteful. `withRunHooksCommand` CLAIMS the
/// repo before the action: an on-disk assertion that a check is in flight over this tree
/// RIGHT NOW, which `fshw verdict` answers with exit 6 — "the answer is being computed;
/// waiting is what closes this, not another run". A re-check that reads two files and
/// computes nothing must not make that assertion to every concurrent reader. The same
/// bracket would also run its terminal-verdict and hook-attach steps against a verdict
/// owned by an EARLIER invocation, which they can only decline — and say so, on every
/// fast path.
///
/// What is KEPT is the whole of the hook contract: beforeRun fail-closed (exit 2, its
/// refusal published as the invocation's record so the green it declined to certify
/// cannot be read back out of `.fshw/verdict.json` as the answer), afterRun as a
/// `finally`, and the signal finalizer — a Ctrl-C between the two must still release
/// whatever beforeRun acquired.
///
/// `installSignals` is INJECTED for the same reason as in `withRunHooksCommandUsingSignals`.
let internal withRunHooksUnclaimedUsingSignals
    (installSignals: RunSignal -> (unit -> unit) -> (int -> unit) -> IDisposable)
    (command: Verdict.Command)
    (repoRoot: string)
    (config: DaemonConfiguration)
    (action: unit -> int)
    : int =
    // An invocation id and a clock, for the same reason every run has them: the hooks
    // this runs are timed against it, and a refusal has to be attributable. It claims
    // nothing and publishes nothing UNLESS beforeRun refuses, which is the one outcome
    // that must leave a record.
    let invocation = Verdict.Invocation.start ()
    use processes = new RunProcessScope()
    let signal = RunSignal()
    let runner = makeRunHookRunner repoRoot config invocation signal relayToConsole
    let afterRun = makeAfterRunHook config runner
    let beforeRunPassed = ref false

    let finish () =
        processes.Reap()
        processes.Teardown afterRun

    // A signal before beforeRun passed ends the run where the refusal below would have,
    // so it leaves the same kind of record, with the signal's code, written here
    // because the process exits as soon as the handler returns.
    let onSignal () =
        finish ()

        if not (Volatile.Read &beforeRunPassed.contents) then
            runner.AwaitIdle runHookSettleTimeout |> ignore
            let hooks, spans = runner.Collected()

            Verdict.writeTerminal
                repoRoot
                config.Exclude
                command
                invocation
                hooks
                spans
                signalledReason
                (signal.Code |> Option.defaultValue Verdict.incompleteExitCode)

    use _signals = installSignals signal onSignal exit

    let proceed = runBeforeRunHook config runner signal
    Volatile.Write(&beforeRunPassed.contents, proceed)

    if not proceed && signal.Code.IsSome then
        // The signal's handler wrote the record; the hook did not refuse anything.
        signal.Settle 2
    elif not proceed then
        // Fail-closed, exit 2 and NOT 1, exactly as the bracketing path fails: afterRun
        // does not fire (beforeRun is the acquire, and a failed acquire has nothing to
        // release), and the refusal REPLACES the verdict it declined to certify. Leaving
        // the green readable would hand the next reader the answer this run refused to
        // give.
        let hooks, spans = runner.Collected()

        Verdict.writeHookFailure
            repoRoot
            config.Exclude
            command
            invocation
            hooks
            spans
            "the top-level beforeRun hook failed before the daemon was contacted"

        signal.Settle 2
    else
        let exitCode =
            try
                action ()
            finally
                finish ()

        signal.Settle exitCode

/// `withRunHooksUnclaimedUsingSignals` under the SAME verb policy the bracketing path
/// obeys: a verb the config does not select is a straight `action ()`.
let internal withRunHooksUnclaimedFor
    (verb: RunHookCommand)
    (repoRoot: string)
    (config: DaemonConfiguration)
    (action: unit -> int)
    : int =
    if runHooksApplyTo config verb then
        withRunHooksUnclaimedUsingSignals installRunSignalHandlers (verdictCommandOf verb) repoRoot config action
    else
        action ()

/// Execute a parsed command with injectable dependencies.
/// How a command reaches this worktree's daemon when the repository host serves it.
[<NoComparison; NoEquality>]
type HostLink =
    {
        Endpoint: string
        /// The session this worktree is attached as, now.
        Session: unit -> FsHotWatch.RepositoryIdentity.SessionId
        /// Attach again (the session may have been replaced); true when it serves.
        Reattach: unit -> bool
    }

/// The daemon operations, sent to this worktree's session of the repository host. Each
/// RPC carries the session and this CLI's invocation; the pipe name is not used.
let sessionIpcOps (link: HostLink) : IpcOps =
    let invocation = FsHotWatch.RepositoryIpc.InvocationId.mint ()

    let call (methodName: string) (args: obj array) =
        async {
            let preamble = FsHotWatch.RepositoryIpc.Preamble.Session(link.Session(), invocation)

            match! FsHotWatch.RepositoryIpc.invoke link.Endpoint preamble methodName args with
            | Ok reply -> return reply
            | Error e -> return raise (FsHotWatch.RepositoryIpc.exchangeException e)
        }

    { Shutdown = fun _ -> call "Shutdown" [||]
      ReleaseIfSole = fun _ -> call "ReleaseIfSole" [||]
      Scan =
        fun _ invocation ->
            match invocation with
            | Some id -> call "ScanFor" [| id |]
            | None -> call "Scan" [||]
      ScanStatus = fun _ -> call "ScanStatus" [||]
      GetStatus = fun _ -> call "GetStatus" [||]
      GetPluginStatus = fun _ plugin -> call "GetPluginStatus" [| plugin |]
      RunCommand = fun _ name argsJson -> call "RunCommand" [| name; argsJson |]
      RunCommandFor = fun _ id name argsJson -> call "RunCommandFor" [| name; argsJson; id |]
      GetDiagnostics = fun _ filter -> call "GetDiagnostics" [| filter |]
      WaitForScan = fun _ after -> call "WaitForScan" [| after |]
      WaitForComplete = fun _ timeoutMs -> call "WaitForComplete" [| timeoutMs |]
      WaitForRest = fun _ timeoutMs -> call "WaitForRest" [| timeoutMs |]
      TriggerBuild = fun _ -> call "TriggerBuild" [||]
      FormatAll = fun _ -> call "FormatAll" [||]
      RerunPlugin = fun _ name -> call "RerunPlugin" [| name |]
      Invalidate = fun _ -> call "Invalidate" [||]
      IsRunning = fun _ -> FsHotWatch.RepositoryIpc.isRunning link.Endpoint
      LaunchDaemon = fun _ _ _ -> () }

/// The repository host's control state for the repository `repoRoot` belongs to.
let private repositoryControl (repoRoot: string) =
    FsHotWatch.RepositoryIdentity.resolveWorktree repoRoot
    |> Result.map (fun w -> FsHotWatch.RepositoryIdentity.repositoryControlPaths (FsHwPaths.stateHome ()) w.Repository)

/// One repository-level RPC. A host that leaves mid-exchange is an `ExchangeError`
/// the caller reports, never an exception that ends the CLI.
let private repositoryCall (endpoint: string) (methodName: string) =
    FsHotWatch.RepositoryIpc.invoke
        endpoint
        (FsHotWatch.RepositoryIpc.Preamble.Repository(FsHotWatch.RepositoryIpc.InvocationId.mint ()))
        methodName
        [||]
    |> Async.RunSynchronously

/// Report a repository-level RPC the host never answered; the exit code says so.
let private repositoryCallFailed (control: FsHotWatch.RepositoryIdentity.RepositoryControlPaths) error : int =
    eprintfn $"fshw: %s{FsHotWatch.RepositoryIpc.ExchangeError.describe error}; see %s{control.HostLog}"
    2

/// Render the host's `ListSessions` answer for a human.
let internal renderRepositoryStatus (json: string) : string list =
    let node = System.Text.Json.Nodes.JsonNode.Parse json
    let text (n: System.Text.Json.Nodes.JsonNode) (name: string) = n[name].GetValue<string>()
    let sessions = node["sessions"].AsArray() |> List.ofSeq
    let pid = node["hostPid"].GetValue<int>()
    let endpoint = text node "endpoint"

    // A host older than its lifecycle record sends neither time.
    let since (n: System.Text.Json.Nodes.JsonNode) (name: string) (label: string) =
        match n[name] with
        | null -> ""
        | at -> $", %s{label} %s{at.GetValue<string>()}"

    let upSince = since node "startedAt" "up since"

    [ yield $"Repository host pid %d{pid} on %s{endpoint}: %d{sessions.Length} session(s)%s{upSince}"
      yield! RepositoryHostMode.hostHealthLines node
      // A host older than its admission counts (AUTOMATION-682) sends none.
      match node["scheduler"] with
      | null -> ()
      | c ->
          let capacity = c["capacity"].GetValue<int>()
          let running = c["running"].GetValue<int>()
          let queued = c["queued"].GetValue<int>()
          yield $"  checks: %d{running} of %d{capacity} slot(s) held, %d{queued} queued"
      // A host older than its process scheduler (AUTOMATION-682) sends none.
      match node["processes"] with
      | null -> ()
      | p ->
          let capacity = p["capacity"].GetValue<int>()
          let running = p["running"].GetValue<int>()
          let queued = p["queued"].GetValue<int>()
          yield $"  processes (test hosts, builds): %d{running} of %d{capacity} slot(s) held, %d{queued} queued"
      for s in sessions do
          let state =
              if s["serving"].GetValue<bool>() then
                  "serving"
              else
                  "starting"

          let generation = s["scanGeneration"].GetValue<int64>()
          let root = text s "root"
          let attached = since s "attachedAt" "attached"

          // A host older than its publication counter (ADR-044) sends none.
          let publications =
              match s["publications"] with
              | null -> ""
              | p ->
                  let accepted = p["accepted"].GetValue<int64>()
                  let refused = p["refused"].GetValue<int64>()
                  $", publications %d{accepted} accepted / %d{refused} refused as stale"

          // A host older than its snapshot epoch (ADR-046) sends none.
          let snapshot =
              match s["snapshot"] with
              | null -> ""
              | p ->
                  let manifest = p["manifest"].GetValue<string>()
                  let manifest = manifest.Substring(0, min 12 manifest.Length)
                  let epoch = p["epoch"].GetValue<int64>()
                  let refused = p["refused"].GetValue<int64>()
                  $", snapshot epoch %d{epoch} (manifest %s{manifest}, %d{refused} stale refused)"

          // A host older than its admission counts (AUTOMATION-682) sends none.
          let admission =
              match s["admission"] with
              | null -> ""
              | a ->
                  let count (name: string) = a[name].GetValue<int64>()
                  let granted = count "granted"
                  let abandoned = count "abandoned"
                  let running = count "running"
                  let queued = count "queued"
                  let waited = count "waitedMs"
                  let longest = count "longestWaitMs"
                  let held = count "heldMs"

                  $", admission %d{granted} granted / %d{abandoned} abandoned, %d{running} running, %d{queued} queued, waited %d{waited} ms (longest %d{longest} ms), held %d{held} ms"

          yield
              $"  %s{root}  %s{state}, scan generation %d{generation}%s{attached}%s{publications}%s{snapshot}%s{admission}"

          // A session waiting for a client after a VCS operation is not a hung one
          // (AUTOMATION-1705). A host older than that gate sends no `vcs`.
          match
              IpcParsing.vcsOf (s.ToJsonString())
              |> Option.bind FsHotWatch.VcsQuiet.Notice.line
          with
          | Some line -> yield $"    %s{line}"
          | None -> ()
      match node["watch"] with
      | null -> ()
      | watch ->
          let rendered = watch.ToJsonString()
          yield $"  watch: %s{rendered}"
      yield! RepositoryHostMode.ownPathsLines node ]

/// `status --repository`: every session the repository's host serves.
let internal repositoryStatus (agent: bool) (repoRoot: string) : int =
    match repositoryControl repoRoot with
    | Error e ->
        eprintfn $"fshw: %s{FsHotWatch.RepositoryIdentity.IdentityError.describe e}"
        2
    | Ok control when not (FsHotWatch.RepositoryIpc.isRunning control.Endpoint) ->
        eprintfn "No repository host is running for this repository."
        0
    | Ok control ->
        match repositoryCall control.Endpoint "ListSessions" with
        | Error e -> repositoryCallFailed control e
        | Ok json ->
            if agent then
                printfn "%s" json
            else
                for line in renderRepositoryStatus json do
                    eprintfn "%s" line

            0

/// `stop --repository`: stop the repository's host, ending every session.
let internal stopRepositoryHost (repoRoot: string) : int =
    match repositoryControl repoRoot with
    | Error e ->
        eprintfn $"fshw: %s{FsHotWatch.RepositoryIdentity.IdentityError.describe e}"
        2
    | Ok control when not (FsHotWatch.RepositoryIpc.isRunning control.Endpoint) ->
        eprintfn "No repository host is running for this repository."
        0
    | Ok control ->
        match repositoryCall control.Endpoint "StopHost" with
        | Error e -> repositoryCallFailed control e
        | Ok _ ->
            // 60 s of awake time: a sleep of the box is not the host refusing to stop.
            let stillServing =
                FsHotWatch.HostClock.pollWhile
                    FsHotWatch.HostClock.awakeUtc
                    (fun () -> Thread.Sleep 100)
                    (TimeSpan.FromSeconds 60.0)
                    (fun () -> FsHotWatch.RepositoryIpc.isRunning control.Endpoint)

            if stillServing then
                eprintfn $"The repository host is still serving 60s after it was asked to stop; see %s{control.HostLog}"
                1
            else
                eprintfn "Stopped the repository host."
                0

/// Build the daemon for the worktree at `root` from its configuration: a per-worktree
/// daemon (`Standalone`) or a session of the repository host (`Hosted`).
let internal daemonWith
    (opts: GlobalOptions)
    (config: DaemonConfiguration)
    (runMode: Daemon.RunMode)
    (hosting: FsHotWatch.DaemonHosting.Hosting)
    (root: string)
    : Daemon =
    let cacheConfig = if opts.NoCache then DaemonConfig.NoCache else config.Cache

    // `FSHW_CHECK_CACHE` in this process's environment overrides `cache.scope` for this
    // daemon alone; `--no-cache` on the command line beats it. Read once, here: it is not
    // a file, so it never triggers the config-changed restart. For a hosted session it is
    // the host's environment, not the attaching client's.
    let cacheOverride =
        if opts.NoCache then
            DaemonConfig.CheckCacheOverride.Unset
        else
            DaemonConfig.parseCheckCacheOverride (Environment.GetEnvironmentVariable DaemonConfig.CheckCacheEnvVar)

    DaemonConfig.checkCacheOverrideWarning cacheOverride
    |> Option.iter (FsHotWatch.Logging.warn "cache")

    let checkCache =
        DaemonConfig.createCacheComponentsWith cacheOverride root cacheConfig

    // Files the built-in filters ignore but a plugin or preprocessor is triggered by:
    // `fileCommands[].pattern`, and every `preprocessors[].triggers` pattern, so an
    // edit to a generator's input reaches a batch at all.
    let extraWatchPatterns =
        (config.FileCommands
         |> List.choose (fun fc -> fc.Pattern)
         |> List.map FsHotWatch.Watcher.FilePattern.parse)
        @ (config.Preprocessors
           |> List.collect (fun p ->
               match p.Trigger with
               | FsHotWatch.CommandPreprocessor.Trigger.Always -> []
               | FsHotWatch.CommandPreprocessor.Trigger.Matching patterns -> patterns))
        |> List.distinct

    // Resolve the idle-exit threshold from `FSHW_IDLE_EXIT_MIN` in this process's
    // environment over the `idleExitMin` config + this daemon's repo path (AUTO-on for
    // `/.workspaces/` checkouts). `None` leaves the timer off. A hosted session that
    // goes idle detaches; the host outlives it. The variable is read from THIS process:
    // for a hosted session that is the host's environment, not the attaching client's.
    let idleExit =
        FsHotWatch.IdleExit.resolveIdleExit Environment.GetEnvironmentVariable config.IdleExitMin root

    idleExit.Warning |> Option.iter (FsHotWatch.Logging.warn "idle-exit")

    // Resolve the pressure floor from `pressureIdleFloorMin` (default-on at 2 min).
    // Under memory pressure this shortens an already-eligible idle window to
    // `min(idleExitMin, floor)`; `None` disables pressure-shortening. It never makes a
    // non-eligible daemon (e.g. the default workspace) eligible.
    let pressureIdleFloorMin =
        FsHotWatch.IdleExit.resolvePressureFloor config.PressureIdleFloorMin

    // `FSHW_LIVE_RESULTS` in this process's environment bounds how many check results
    // this daemon's plugins hold at once (ADR-054). For a hosted session it is the host's
    // environment.
    let liveResultBound, liveResultWarning =
        FsHotWatch.LiveResults.resolveBound Environment.GetEnvironmentVariable

    liveResultWarning |> Option.iter (FsHotWatch.Logging.warn "live-results")

    // FSHW-158: the managed heap above which the checks pause and the checker's state is released.
    let checkMemoryBound, checkMemoryWarning =
        FsHotWatch.CheckMemory.resolveBound
            Environment.GetEnvironmentVariable
            (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)

    checkMemoryWarning |> Option.iter (FsHotWatch.Logging.warn "check-memory")

    Daemon.create
        root
        { Daemon.DaemonOptions.defaults with
            RunMode = runMode
            CheckCache = checkCache
            ExcludePatterns = config.Exclude
            CheckRecords = resolveCheckRecords config.CheckRecords Environment.GetEnvironmentVariable
            OptionsRecords = resolveOptionsRecords config.OptionsRecords Environment.GetEnvironmentVariable
            OptionsPortable = resolveOptionsPortable config.OptionsPortable Environment.GetEnvironmentVariable
            AfterVcsOperation = config.AfterVcsOperation
            ExtraWatchPatterns = extraWatchPatterns
            FsEventsLatencySeconds = float config.FsEventsLatencyMs / 1000.0
            IdleExitMin = idleExit.ThresholdMin
            IdleExitSource = idleExit.Source
            PressureIdleFloorMin = pressureIdleFloorMin
            CheckerCacheSizeFactor = config.CheckerCacheSizeFactor
            MaxConcurrentChecks = config.MaxConcurrentChecks
            Hosting = hosting
            LiveResultBound = liveResultBound
            CheckMemoryBound = Some checkMemoryBound }

/// `fshw host <root>`: serve the repository `root` belongs to until stopped or idle.
/// Launched on demand by an opted-in CLI, from the host's control directory, with the
/// launching shell's environment.
let internal runHostVerb (opts: GlobalOptions) (root: string) : int =
    match FsHotWatch.RepositoryIdentity.resolveWorktree root with
    | Error e ->
        eprintfn $"fshw host: %s{FsHotWatch.RepositoryIdentity.IdentityError.describe e}"
        2
    | Ok launchRoot ->
        // The host's stderr is its log; see `ThreadSuspendInjection`.
        eprintfn
            "%s"
            (ThreadSuspendInjection.startupLine
                (ThreadSuspendInjection.osDescription ())
                (ThreadSuspendInjection.ownSetting ()))

        let pool = FsHotWatch.SharedWatchPool.WatchPool()

        // Sessions of one checker configuration check through one checker.
        let partitions =
            FsHotWatch.CheckerPartitions.Partitions Daemon.createCheckerWithCacheSizes

        // Every session's checks take turns at one bound, not that many per session: the
        // launch worktree's `checker.maxConcurrentChecks`, one per processor by default.
        let checks =
            FsHotWatch.WorkScheduler.Scheduler(
                FsHotWatch.WorkScheduler.CheckConcurrency.value (
                    DaemonConfig.hostCheckConcurrency launchRoot.Root.Value
                )
            )

        // Every session's test hosts and builds take turns at one bound too (AUTOMATION-682,
        // ADR-052): the same processor count, so two sessions' gates cannot each launch a
        // full set of hosts on top of their builds.
        let processes = FsHotWatch.WorkScheduler.Scheduler Environment.ProcessorCount

        // Every worktree is checked under one virtual root, so identical projects share
        // FCS's work. Which content of each project is shared, and by which sessions.
        let canonical = FsHotWatch.CanonicalProjects.Registry()

        // Each session claims through its own incarnation's lease (ADR-046), opened with
        // the session's resources and released when it ends, so a check its predecessor
        // finishes late claims nothing. Attaches are serialized, and a session's resources
        // are made just before its daemon, so the factory reads the lease made for it.
        let leases =
            System.Collections.Concurrent.ConcurrentDictionary<string, FsHotWatch.CanonicalProjects.Lease>()

        // Which projects each session checks at its own paths, and why: the log says so
        // once, `status --repository` says so while the session lasts.
        let ownPaths = FsHotWatch.SessionFrames.Reports()

        let control =
            FsHotWatch.RepositoryIdentity.repositoryControlPaths (FsHwPaths.stateHome ()) launchRoot.Repository

        // `FSHW_VIRTUAL_ROOT=0` in the host's environment checks every worktree at its own
        // paths: one checker still, but no project shared between worktrees. It is the
        // control a measurement of the virtual root runs against.
        let virtualRootOn =
            Environment.GetEnvironmentVariable RepositoryHostMode.VirtualRootEnvVar <> "0"

        // Every in-repository dll is read from one path per content, whichever worktree
        // holds it, so equal bytes are one assembly to FCS. `FSHW_IMPORT_STORE=0` reads
        // each where it is: the control a measurement of the store runs against.
        let imports =
            if Environment.GetEnvironmentVariable RepositoryHostMode.ImportStoreEnvVar <> "0" then
                let store =
                    FsHotWatch.ImportStore.Store(
                        FsHotWatch.RepositoryIdentity.repositoryImportStoreDir
                            (FsHwPaths.sharedCacheHome ())
                            launchRoot.Repository,
                        FsHotWatch.CheckCache.FileContentHasher().Hash
                    )

                Some store.PlaceReference
            else
                None

        let sinkFor (worktree: FsHotWatch.RepositoryIdentity.ResolvedWorktree) =
            let logDir =
                try
                    (DaemonConfig.loadConfig worktree.Root.Value).LogDir
                with ConfigErrorException _ ->
                    DaemonConfig.DefaultLogDir

            FsHotWatch.Logging.fileSink
                (DaemonConfig.DaemonLog.file worktree.Root.Value logDir)
                FsHotWatch.Logging.logLevel

        let watchConfig (worktree: FsHotWatch.RepositoryIdentity.ResolvedWorktree) (onChange: unit -> unit) =
            DaemonConfig.watchRepoConfigFile worktree.Root.Value (fun reason ->
                FsHotWatch.Logging.info "config" reason
                onChange ())

        let describe () =
            let stats = pool.Stats
            let watch = System.Text.Json.Nodes.JsonObject()
            watch["nativeStreams"] <- System.Text.Json.Nodes.JsonValue.Create stats.NativeStreams
            watch["subscribers"] <- System.Text.Json.Nodes.JsonValue.Create stats.Subscribers
            watch["eventsReceived"] <- System.Text.Json.Nodes.JsonValue.Create stats.EventsReceived
            watch["eventsDelivered"] <- System.Text.Json.Nodes.JsonValue.Create stats.EventsDelivered
            watch["eventsUnowned"] <- System.Text.Json.Nodes.JsonValue.Create stats.EventsUnowned
            let node = System.Text.Json.Nodes.JsonObject()
            node["watch"] <- watch
            node["ownPaths"] <- ownPaths.ToJson()
            node["scheduler"] <- FsHotWatch.WorkScheduler.SchedulerStatus.payload (checks.Status())
            node["processes"] <- FsHotWatch.WorkScheduler.SchedulerStatus.payload (processes.Status())
            node

        let factory (spec: FsHotWatch.SessionRegistry.SessionSpec) =
            let worktreeRoot = spec.Worktree.Root.Value
            let config = DaemonConfig.loadConfig worktreeRoot

            match RunOnceOutput.failIfNoProjects worktreeRoot config.Exclude with
            | Some _ -> invalidOp $"no F# projects were discovered under %s{worktreeRoot}"
            | None -> ()

            // Every session's log says whether it checks under the virtual root, so a
            // measurement can prove which way it ran.
            let virtualRootState = if virtualRootOn then "on" else "off"
            FsHotWatch.Logging.info "config" $"virtualRoot=%s{virtualRootState}"
            let importStoreState = if imports.IsSome then "on" else "off"
            FsHotWatch.Logging.info "config" $"importStore=%s{importStoreState}"

            let frames =
                if virtualRootOn then
                    let lease =
                        match leases.TryGetValue worktreeRoot with
                        | true, lease -> lease
                        | false, _ -> canonical.Open worktreeRoot

                    FsHotWatch.SessionFrames.choiceFor
                        canonical
                        lease
                        (ownPaths.For worktreeRoot)
                        worktreeRoot
                        control.VirtualRoot
                        (FsHotWatch.Logging.info "host")
                else
                    FsHotWatch.PathFrame.realPaths

            let hosting =
                FsHotWatch.DaemonHosting.hostedWithImports
                    (pool.WatcherFactoryFor(FsHotWatch.SharedWatchPool.anchorOf spec.Worktree))
                    partitions.For
                    frames
                    (defaultArg imports (fun _ -> None))
                    checks
                |> FsHotWatch.DaemonHosting.withProcesses processes

            let daemon = daemonWith opts config Daemon.RunMode.Watching hosting worktreeRoot

            registerPlugins daemon worktreeRoot config
            // A declared-input plugin with nothing on record for its inputs runs once (AUTOMATION-1577).
            ShadowVerdict.startDeclaredInputs worktreeRoot daemon
            daemon

        // A session's TestPrune database connections are pooled per path, and the pool
        // outlives the session. A worktree recreated at the same path would otherwise be
        // handed a connection to its predecessor's file. Only this worktree's pool is
        // cleared: a process-wide clear would land between a sibling's open and its read.
        let sessionResources (worktree: FsHotWatch.RepositoryIdentity.ResolvedWorktree) =
            [ { new IDisposable with
                  member _.Dispose() =
                      FsHotWatch.TestPrune.ImpactDbPool.clear (DaemonConfig.testImpactDbPath worktree.Root.Value) }
              // An ended session checks nothing: another may take its projects' content over.
              let lease = canonical.Open worktree.Root.Value
              leases[worktree.Root.Value] <- lease

              { new IDisposable with
                  member _.Dispose() = canonical.Release lease }
              // Started here, before the session's daemon is made, and ended with it.
              let report = ownPaths.Start worktree.Root.Value

              { new IDisposable with
                  member _.Dispose() =
                      ownPaths.End(worktree.Root.Value, report) } ]

        let settings =
            RepositoryHostMode.hostSettings launchRoot sinkFor watchConfig sessionResources describe

        // The host's working directory is its own control directory, never a worktree:
        // a hidden dependence on the cwd then fails the same way for every session.
        Directory.CreateDirectory settings.Control.Directory |> ignore
        Directory.SetCurrentDirectory settings.Control.Directory
        use cts = new CancellationTokenSource()

        // The live sessions, while the host has them. A signal reaps every session's
        // spawned trees (a test host may sit outside the host's process group, where the
        // signal does not reach it), then stops the host, which ends the sessions and
        // releases its pidfile and lock.
        let sessions: FsHotWatch.SessionRegistry.SessionRegistry option ref = ref None

        let observe registry =
            Volatile.Write(&sessions.contents, Some registry)

            { new IDisposable with
                member _.Dispose() =
                    Volatile.Write(&sessions.contents, None) }

        let registries () =
            match Volatile.Read(&sessions.contents) with
            | Some registry -> registry.Sessions |> List.map _.Daemon.ProcessRegistry
            | None -> []

        let signalled = RunSignal()

        use _signals =
            installDaemonSignalHandlers signalled registries (fun _ -> cts.Cancel()) exit

        let run =
            FsHotWatch.RepositoryHost.runObserved
                observe
                settings
                factory
                FsHotWatch.RepositoryHost.DefaultIdleGrace
                cts

        match run with
        | FsHotWatch.RepositoryHost.HostRun.AlreadyRunning pid ->
            let who = pid |> Option.map (sprintf " (pid %d)") |> Option.defaultValue ""

            eprintfn $"repository host already running%s{who}"
            0
        // A signalled host exits 128 + the signal, as it did when the signal ended it
        // by default.
        | FsHotWatch.RepositoryHost.HostRun.Stopped -> signalled.Settle 0
        | FsHotWatch.RepositoryHost.HostRun.VirtualRootExists path ->
            eprintfn
                $"fshw host: %s{path} exists. Every worktree is checked under that path, and it must never exist: FCS would read project outputs from it. Remove it and start again."

            2

/// How a command reaches this worktree's daemon: its own per-worktree daemon, or its
/// session of the repository host. Built once per invocation (`ownDaemonLink`,
/// `hostSessionLink`); the command bodies ask it and never ask which it is.
[<NoComparison; NoEquality>]
type DaemonLink =
    {
        /// Bring the daemon up, or attach, saying whether this command started it.
        Ensure: unit -> EnsureOutcome
        /// Replace a daemon whose pipe answers garbage. A host is never restarted from a
        /// CLI, because siblings share it; the session is attached again instead.
        ForceRestart: unit -> EnsureOutcome
        /// End what this command started: stop the per-worktree daemon and wait until its
        /// pipe is gone, or detach the host session. The host itself stays up.
        Release: unit -> ReleaseOutcome
        /// The idle window `FSHW_IDLE_EXIT_MIN` gives a daemon this command starts. None for a
        /// host session: the host reads the variable from its own environment, so this
        /// command's says nothing about when the session would end.
        EnvironmentWindow: unit -> FsHotWatch.IdleExit.PositiveMinutes option
        /// Say so when the serving daemon was built from different code. A host
        /// session's binary was already checked by the attach handshake.
        WarnIfStale: unit -> unit
        /// Restart a daemon built from different code before real work runs on it.
        RestartIfStale: unit -> unit
        /// `fshw start`, given how a per-worktree daemon starts in this process.
        Start: (unit -> int) -> int
        /// `fshw stop`, given how a per-worktree daemon is stopped.
        Stop: (unit -> int) -> int
    }

/// The worktree's own per-worktree daemon.
let internal ownDaemonLink
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (daemonExtraArgs: string)
    (config: DaemonConfiguration)
    (startupTimeoutSeconds: float)
    : DaemonLink =
    let ensure () =
        ensureDaemon ipc repoRoot pipeName daemonExtraArgs config.LogDir startupTimeoutSeconds

    let staleness () =
        if ipc.IsRunning pipeName then
            match DaemonIdentity.verdictFor repoRoot with
            | DaemonIdentity.IdentityVerdict.Stale reason -> Some reason
            | DaemonIdentity.IdentityVerdict.Match -> None
        else
            None

    // Stop EVERYTHING answering on the pipe (a corrupted reply usually means two daemons
    // share it, so one Shutdown is not enough) until it is gone, then reap the pidfile.
    let stopAnswering () =
        let sw = System.Diagnostics.Stopwatch.StartNew()

        while ipc.IsRunning pipeName && sw.Elapsed < TimeSpan.FromSeconds(10.0) do
            try
                ipc.Shutdown pipeName |> Async.RunSynchronously |> ignore
            with ex ->
                FsHotWatch.Logging.debug "cli-heal" $"shutdown attempt failed: %s{ex.GetType().Name}: %s{ex.Message}"

            Thread.Sleep(200)

        killStaleDaemon repoRoot

    // Ask the daemon, which alone can see every client; `stopAnswering` only once it agreed.
    let release () =
        let reply =
            try
                Ok(ipc.ReleaseIfSole pipeName |> Async.RunSynchronously)
            with ex ->
                Error ex.Message

        match reply with
        | Ok answer ->
            match ReleaseReply.keptFor answer with
            | Some who -> ReleaseOutcome.Kept who
            | None ->
                stopAnswering ()
                ReleaseOutcome.Released
        | Error _ when not (ipc.IsRunning pipeName) -> ReleaseOutcome.Released
        | Error message -> ReleaseOutcome.Kept $"the daemon could not be asked (%s{message})"

    { Ensure = ensure
      // Unlike `Ensure` this never reuses: the pipe's occupant emits garbage.
      ForceRestart =
        fun () ->
            stopAnswering ()

            startFreshDaemon ipc repoRoot pipeName daemonExtraArgs config.LogDir startupTimeoutSeconds
            |> EnsureOutcome.ofStart
      Release = release
      EnvironmentWindow = fun () -> FsHotWatch.IdleExit.overrideWindow Environment.GetEnvironmentVariable
      WarnIfStale = fun () -> staleness () |> Option.iter (staleIdentityStatusWarning >> eprintfn "%s")
      RestartIfStale = fun () -> staleness () |> Option.iter (fun _ -> ensure () |> ignore)
      Start = fun startHere -> startHere ()
      Stop = fun stopHere -> stopHere () }

/// The worktree's session of the repository host. `attachedHere` is whether this command
/// attached the session (the worktree had none before it), which `Ensure` reports as
/// `Started`.
let internal hostSessionLink (host: HostLink) (attachedHere: bool) : DaemonLink =
    let ipc = sessionIpcOps host

    let attach () =
        match host.Reattach(), attachedHere with
        | false, _ -> EnsureOutcome.Failed
        | true, true -> EnsureOutcome.Started
        | true, false -> EnsureOutcome.Reused

    { Ensure = attach
      ForceRestart = attach
      Release =
        fun () ->
            ipc.Shutdown "" |> Async.RunSynchronously |> ignore
            ReleaseOutcome.Released
      EnvironmentWindow = fun () -> None
      WarnIfStale = ignore
      RestartIfStale = ignore
      Start =
        fun _ ->
            let session = FsHotWatch.RepositoryIdentity.SessionId.render (host.Session())
            eprintfn $"Attached to the repository host as session %s{session}"
            0
      Stop =
        fun _ ->
            // Detach: this session's Shutdown ends it alone.
            ipc.Shutdown "" |> Async.RunSynchronously |> ignore
            eprintfn "Detached this worktree from the repository host."
            0 }

/// Whether a `.fshw.json` notification stops the daemon: only when the file no longer
/// holds the configuration it loaded (`configContentHash`). A notification is not a
/// change. macOS can deliver one for a write made just before the daemon loaded the
/// file, and an editor can rewrite the same bytes; stopping then kills every check in
/// flight, test runs included, for a configuration that did not change.
let internal configEventStops (currentIdentity: string) (loadedIdentity: string) : bool =
    currentIdentity <> loadedIdentity

/// `executeCommandWatchingConfig` as a person sees it: every verb's own rendering.
let private executeCommandRendered
    (watchConfig: string -> (string -> unit) -> IDisposable)
    (link: DaemonLink)
    (loadedConfigIdentity: string)
    (createDaemon: string -> Daemon)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (command: Command)
    (opts: GlobalOptions)
    (config: DaemonConfiguration)
    (startupTimeoutSeconds: float)
    (lastWedge: string option)
    : int =
    let mode = renderModeFor opts config.AgentMode
    let noWarnFail = opts.NoWarnFail

    // State-dir hygiene BEFORE any daemon decision:
    //   1. A `daemon.pid` whose process is provably dead is deleted NOW — the
    //      leftover of a crash or a kill, cleaned on the next command instead
    //      of accumulating for an external reaper.
    //   2. If the daemon restarted ITSELF over a wedge, say what it did — the
    //      last-wedge breadcrumb (`lastWedge`, consumed by the caller so agent mode's
    //      envelope carries it too) is the recovery notice the daemon could not
    //      print to a terminal it never had.
    // Not for `headroom`, which reports stale pidfiles and must not remove them first.
    match command with
    | Headroom -> ()
    | _ -> cleanStalePidfile repoRoot

    match lastWedge with
    | Some message -> eprintfn "⚠ %s" message
    | None -> ()

    // Fail-fast on misconfiguration BEFORE starting (or polling for) a daemon. The
    // daemon's `start` path checks the same thing and exits 2, so without this check
    // the freshly-launched daemon would exit 2, the CLI's `IsRunning` poll would never
    // observe a live daemon, and the user would see "Failed to start daemon" + exit 1
    // instead of the structured "no projects discovered" + exit 2. Status/Stop/Scan/
    // Init/etc. tolerate or don't care about a zero-projects workspace and skip it.
    let needsProjects =
        match command with
        // `--run-once` makes the same check INSIDE the run bracket
        // (`RunOnceCheck`), where the refusal is published as an invocation-owned
        // `incomplete` and the run-level hooks still fire around it; pre-checking here
        // would exit before either could happen.
        | Check flags when isRunOnce flags -> false
        | Confirm flags when confirmsRunOnce flags -> false
        | Start
        | Check _
        | Confirm _
        | TestRerun _
        | Format _
        | Analyze
        | Rerun _ -> true
        // `verdict` is a pure read of `.fshw/verdict.json`. It starts nothing and
        // asks the daemon nothing, so a workspace with zero projects is not an
        // error for it — it simply has no verdict yet (exit 5).
        | Verdict
        | Stop _
        | Scan
        | Invalidate
        | Status _
        | Findings _
        | Init
        | Config _
        | Coverage _
        | DeadCode _
        | Insights _
        | Runs _
        | Analytics _
        | Audit _
        | Explain _
        | Headroom
        | Completions
        | Host _ -> false

    // Only pre-check when we're about to launch (or have launched) a fresh
    // daemon. A reused already-running daemon is already past discovery,
    // and tests/integration paths that bypass real launch (with stub IPCs)
    // don't need the pre-check.
    let zeroProjectsExit () =
        if needsProjects && not (ipc.IsRunning pipeName) then
            RunOnceOutput.failIfNoProjects repoRoot config.Exclude
        else
            None

    // A `--run-once` gate refuses to run BESIDE a live daemon on this workspace
    // (`RunOnceBesideDaemon`, AUTOMATION-1657). Decided before the run-level hooks, the
    // in-flight claim, or the host, so a refusal starts nothing. The hygiene pass above
    // has already removed a pid file whose process is provably gone.
    let besideDaemonExit =
        match command with
        | Check flags when isRunOnce flags -> RunOnceBesideDaemon.refuseBesideLiveDaemon daemonPidAlive "check" repoRoot
        | Confirm flags when confirmsRunOnce flags ->
            RunOnceBesideDaemon.refuseBesideLiveDaemon daemonPidAlive "confirm" repoRoot
        | Analyze -> RunOnceBesideDaemon.refuseAnalyzeBesideLiveDaemon daemonPidAlive repoRoot
        | _ -> None

    match besideDaemonExit |> Option.orElseWith zeroProjectsExit with
    | Some exitCode -> exitCode
    | None ->

        // How this invocation came by its daemon; `Started` wins over a later reuse.
        let cameBy = ref EnsureOutcome.Reused

        let record (outcome: EnsureOutcome) =
            if outcome = EnsureOutcome.Started then
                cameBy.Value <- EnsureOutcome.Started

            EnsureOutcome.serves outcome

        let ensureDaemonFn () = record (link.Ensure())

        // Gate the check on the daemon actually answering RPCs, not just the pipe
        // being listenable. The readiness deadline is at least
        // `DaemonReadinessTimeoutSeconds`, never shorter than the launch timeout.
        let waitReadyFn () =
            waitForDaemonReady ipc repoRoot pipeName (max startupTimeoutSeconds DaemonReadinessTimeoutSeconds)

        // Forced restart for corrupted-pipe self-healing (see `DaemonLink.ForceRestart`).
        let forceRestartDaemon () : bool = record (link.ForceRestart())

        // Shadow the module-level wrapper with the heal-capable one so every
        // IPC call site in this scope self-heals a corrupted pipe.
        let daemonLog = DaemonConfig.DaemonLog.file repoRoot config.LogDir
        let withIpc = withIpc daemonLog forceRestartDaemon

        let queryPluginIn
            (invocation: Verdict.Invocation)
            (checkMode: CheckVerdict.CheckMode)
            (freshness: CheckVerdict.Freshness)
            (mode: ProgressRenderer.RenderMode)
            (filter: string)
            : int =
            ensureAndQueryErrors
                mode
                checkMode
                freshness
                invocation
                repoRoot
                config.Exclude
                noWarnFail
                ensureDaemonFn
                waitReadyFn
                forceRestartDaemon
                ipc
                pipeName
                filter

        /// `check`/`confirm` with NO daemon (`--run-once`). Same verdict, same verdict
        /// file, same exit codes — only the transport differs (`PluginHost.RunCommand`
        /// in-process instead of a socket).
        ///
        /// A misconfiguration surfaced during plugin registration (e.g. the fail-loud
        /// analyzers guard) raises `ConfigErrorException`. Report it cleanly with a RED exit code
        /// — same contract as the config-load handler — rather than crashing with an
        /// unhandled-exception stack trace.
        let runOnceIn
            (invocation: Verdict.Invocation)
            (checkMode: CheckVerdict.CheckMode)
            (freshness: CheckVerdict.Freshness)
            : int =
            try
                RunOnceCheck.runOnceAndVerdictForInvocation
                    invocation
                    (renderBlock mode (not noWarnFail))
                    checkMode
                    freshness
                    noWarnFail
                    createDaemon
                    repoRoot
                    config
            with ConfigErrorException msg ->
                eprintfn $"fshw: config error: %s{msg}"
                2

        let withDaemon (action: unit -> int) : int =
            if not (ensureDaemonFn ()) then
                match DaemonStartupFailure.tryRead repoRoot with
                | Some message -> eprintfn $"Failed to start daemon. The daemon refused to start:\n%s{message}"
                | None -> eprintfn "Failed to start daemon"

                1
            else
                action ()

        let withDaemonAndIpc (action: unit -> int) : int = withDaemon (fun () -> withIpc action)

        /// `withDaemon` for a verb that answers one request and returns: a daemon it had
        /// to start is stopped once the reply is in (`releasesDaemon`). `window` is read then:
        /// the idle window that daemon is left to.
        let withDaemonReleasedIn
            (window: unit -> FsHotWatch.IdleExit.PositiveMinutes option)
            (withD: (unit -> int) -> int)
            (action: unit -> int)
            : int =
            try
                withD action
            finally
                if releasesDaemon (window ()) command cameBy.Value then
                    releaseUnlessShared repoRoot link.Release

        /// `withDaemonReleasedIn` the window the environment gives.
        let withDaemonReleased = withDaemonReleasedIn link.EnvironmentWindow

        match command with
        | Start ->
            link.Start(fun () ->
                // Fail-fast on misconfiguration BEFORE acquiring the lockfile, writing the
                // pidfile, or creating the daemon — the same contract as the run-once paths.
                match RunOnceOutput.failIfNoProjects repoRoot config.Exclude with
                | Some exitCode -> exitCode
                | None ->

                    let stateDir = FsHwPaths.root repoRoot
                    let pidFile = Path.Combine(stateDir, "daemon.pid")

                    // OS-enforced singleton, held for the daemon's lifetime. Two concurrent
                    // `start` invocations cannot both acquire it; the second exits cleanly.
                    // Not a probe-based guard — that has a TOCTOU window between the
                    // IsRunning check and the pipe claim.
                    let acquired = tryAcquireSingletonLock repoRoot

                    // Which process is which, when two exist for one repo root?
                    // `ps` could not answer that after the fact:
                    // `confirm` is the same binary in the same cwd as a daemon and runs
                    // for 20+ minutes, so "two FsHotWatch.Cli processes" may be one
                    // daemon plus a client. argv settles it.
                    //
                    // Not a separate log write: a launched daemon's stderr IS
                    // daemon.log (`LaunchDaemon` runs `nohup … >> logFile 2>&1`), so
                    // both lines below already land there for the nohup-launched
                    // population this is about.
                    let argvLine =
                        let argv = Environment.GetCommandLineArgs() |> String.concat " "
                        $"pid=%d{Environment.ProcessId} argv=%s{argv}"

                    match acquired with
                    | None when
                        (FsHotWatch.RepositoryHost.HostSessionRecord.tryReadLive
                            FsHotWatch.RepositoryHost.processAlive
                            repoRoot)
                            .IsSome
                        ->
                        let record =
                            (FsHotWatch.RepositoryHost.HostSessionRecord.tryReadLive
                                FsHotWatch.RepositoryHost.processAlive
                                repoRoot)
                                .Value

                        eprintfn
                            $"fshw: daemon not started — this worktree is served by the repository host (pid %d{record.HostPid}) as session %s{FsHotWatch.RepositoryIdentity.SessionId.render record.Session}; `fshw stop` detaches it"

                        2
                    | None ->
                        let pidInfo =
                            if File.Exists pidFile then
                                $" (pid %s{File.ReadAllText(pidFile).Trim()})"
                            else
                                ""

                        eprintfn $"Daemon already running at pipe %s{pipeName}%s{pidInfo} — refused %s{argvLine}"
                        0
                    | Some lockStream ->
                        use _lock = lockStream

                        eprintfn
                            $"Starting FsHotWatch daemon for %s{repoRoot} — claimed the singleton lock, %s{argvLine}"

                        eprintfn $"Pipe: %s{pipeName}"

                        eprintfn
                            "%s"
                            (ThreadSuspendInjection.startupLine
                                (ThreadSuspendInjection.osDescription ())
                                (ThreadSuspendInjection.ownSetting ()))

                        // Before the daemon exists, so the helper forks from a small process;
                        // disposed after the daemon stops. Off unless FSHW_SPAWN_HELPER=1.
                        use _spawnHelper = SpawnHelperMode.installForDaemon ()

                        // Write our own PID so killStaleDaemon can find the actual daemon process,
                        // not the nohup wrapper that launched us.
                        File.WriteAllText(pidFile, string Environment.ProcessId)

                        // Where this daemon listens, as an absolute socket path: a client
                        // whose TMPDIR differs would otherwise resolve a different socket.
                        DaemonEndpoint.record repoRoot pipeName

                        // Record THIS binary's identity BEFORE the IPC pipe starts
                        // listening, so a CLI that observes a live pipe always finds the
                        // record. Any daemon that never wrote one reads as `NotRecorded`
                        // — and is restarted.
                        DaemonIdentity.recordCurrent repoRoot

                        // Likewise the identity of the configuration THIS process parsed:
                        // whoever launched it, and whatever the file says by now, a CLI
                        // must compare against what is actually running.
                        File.WriteAllText(Path.Combine(stateDir, "config.hash"), loadedConfigIdentity)

                        // The pidfile is released on EVERY way out of this block — a clean
                        // stop, a refused watcher start, an unexpected exception — and the
                        // singleton lock goes with `_lock` above. The next `fshw start`
                        // therefore never finds a pidfile naming a process that never ran.
                        try
                            try
                                let daemon = createDaemon repoRoot

                                DaemonConfig.registerPluginsIn
                                    (DaemonConfig.daemonTestMode opts.OwedRuns config)
                                    daemon
                                    repoRoot
                                    config

                                // A declared-input plugin with nothing on record for its inputs runs once
                                // (AUTOMATION-1577).
                                ShadowVerdict.startDeclaredInputs repoRoot daemon
                                // Registered: any refusal a previous launch recorded no longer
                                // describes this daemon.
                                DaemonStartupFailure.clear repoRoot
                                let cts = new CancellationTokenSource()
                                let signalled = RunSignal()

                                use _signals =
                                    installDaemonSignalHandlers
                                        signalled
                                        (fun () -> [ daemon.ProcessRegistry ])
                                        (fun cause -> daemon.Stop(cause, cts))
                                        exit

                                // Stop the daemon cleanly if `.fshw.json` is edited. The
                                // user then runs the daemon again to pick up the new config (or
                                // sees the error if the edit was invalid). No hot-reload.
                                use _configWatcher =
                                    watchConfig repoRoot (fun reason ->
                                        if configEventStops (computeConfigHash repoRoot) loadedConfigIdentity then
                                            FsHotWatch.Logging.info "config" reason
                                            daemon.Stop(FsHotWatch.DaemonStop.ConfigChanged, cts)
                                        else
                                            FsHotWatch.Logging.info
                                                "config"
                                                ".fshw.json was reported changed but holds the configuration this daemon loaded; still running")

                                try
                                    Async.RunSynchronously(daemon.RunWithIpc(pipeName, cts))
                                with :? OperationCanceledException ->
                                    ()

                                eprintfn "Daemon stopped."
                                // A signalled daemon exits 128 + the signal, as it did when
                                // the signal ended it by default.
                                signalled.Settle 0
                            with
                            | :? FsHotWatch.Watcher.NativeStreamRefusedPastBudgetException as ex ->
                                // The persistent-refusal case: macOS refused the native FSEvents
                                // stream on every attempt of the retry budget. Persistent, so
                                // fail closed — `Daemon.create` already disposed the partial
                                // daemon, no watcher exists, and the finally + `_lock` release
                                // the pidfile and the singleton lock. Exit 2, the fail-closed
                                // code every other startup refusal uses, never 1.
                                eprintfn
                                    $"fshw: daemon not started — %s{ex.Message}. Nothing is left running (no watcher, no pidfile, no lock). Run `fshw start` again once fseventsd is healthy; if it keeps refusing, the repository is on a volume FSEvents cannot watch — move it to a local volume."

                                2
                            | ConfigErrorException message ->
                                // An expected, user-correctable refusal (e.g.
                                // analyzers.paths that have not been built) — never an unhandled
                                // exception with a stack trace. Exit 2, the fail-closed startup
                                // code: nothing ran, so nothing may read as green. Recorded so the
                                // CLI that launched this detached daemon can print the reason
                                // itself instead of pointing at daemon.log.
                                eprintfn $"fshw: daemon not started — config error:\n%s{message}"
                                DaemonStartupFailure.record repoRoot message
                                2
                        finally
                            DaemonEndpoint.clear repoRoot

                            if File.Exists pidFile then
                                File.Delete pidFile)
        | Host root -> runHostVerb opts root
        | Stop flags when List.contains Repository flags -> stopRepositoryHost repoRoot
        | Stop _ ->
            // No corrupted-pipe self-heal here: restarting a daemon in order
            // to stop it would defeat the command.
            link.Stop(fun () ->
                withIpcNoHeal daemonLog (fun () ->
                    let stopping = DateTime.UtcNow

                    let code =
                        stopDaemonWith ipc defaultFileOps defaultStopOps repoRoot pipeName
                        |> reportStopOutcome

                    stopInterruptionNotice stopping repoRoot |> Option.iter UI.warn
                    code))
        | Scan ->
            let scan () =
                withIpc (fun () ->
                    let result = ipc.Scan pipeName None |> Async.RunSynchronously
                    UI.success $"Scan: %s{result}"
                    0)

            if ipc.IsRunning pipeName then
                // A scan runs REAL WORK on the daemon — never on a stale-binary
                // one (its results would come from the wrong binary). Same decision as
                // ensureDaemon, which also announces why it restarts.
                link.RestartIfStale()
                scan ()
            else
                // Nothing is up to scan: bring the daemon up first, as every other
                // command that needs one does. Without this, a worktree left to its own
                // daemon by a repository host that stopped answering was told so, and
                // the scan then timed out connecting to a daemon nobody started
                // (AUTOMATION-1333).
                withDaemon scan
        | Invalidate ->
            if not (ipc.IsRunning pipeName) && tryInvalidateWithoutDaemon repoRoot then
                UI.success "Cache invalidated; no daemon was running, none started"
                0
            else
                // With a daemon, invalidation is daemon-owned: clearing it through IPC
                // updates the live cache instance as well as its persisted files, while
                // keeping the expensive compiler service warm for the next check.
                withDaemonReleased withDaemonAndIpc (fun () ->
                    let result = ipc.Invalidate pipeName |> Async.RunSynchronously
                    // A daemon this command had to start is stopped on the way out.
                    if cameBy.Value = EnsureOutcome.Started then
                        UI.success $"Cache %s{result}"
                    else
                        UI.success $"Cache %s{result}; daemon preserved"

                    0)
        | Findings flags ->
            // A reader: no `link.Ensure`, no self-heal restart, no scan. A daemon that is
            // not there, or that faults, is a non-answer the caller falls back from.
            let timeoutSec =
                flags
                |> List.tryPick (fun flag ->
                    match flag with
                    | FindingsFlag.TimeoutSec seconds -> Some seconds
                    | _ -> None)
                |> Option.defaultValue DefaultFindingsTimeoutSec

            let seams: FsHotWatch.Cli.Findings.Seams =
                { IsRunning = fun () -> ipc.IsRunning pipeName
                  WaitForRest = fun bound -> ipc.WaitForRest pipeName bound |> Async.RunSynchronously
                  ReadReply =
                    fun () ->
                        ipc.RunCommand pipeName FsHotWatch.Analyzers.AnalyzerFindings.CommandName ""
                        |> Async.RunSynchronously
                  TreeHash = fun () -> TreeHash.compute repoRoot config.Exclude
                  Disk = fun reply -> FsHotWatch.Analyzers.AnalyzerFindings.diskView reply.ScopeRoot
                  Now = FsHotWatch.HostClock.awakeUtc
                  Sleep = fun span -> Thread.Sleep span }

            let answer =
                try
                    FsHotWatch.Cli.Findings.answer
                        seams
                        { Wait = List.contains FindingsFlag.Wait flags
                          Timeout = TimeSpan.FromSeconds(float timeoutSec)
                          WarningsAreFailures = not noWarnFail }
                with ex ->
                    FsHotWatch.Cli.Findings.refused (ipcErrorHeadline (unwrapIpcException ex))

            if List.contains FindingsFlag.Json flags then
                printfn "%s" (FsHotWatch.Cli.Findings.toJson repoRoot answer)
            else
                for line in FsHotWatch.Cli.Findings.render "findings" repoRoot answer do
                    printfn "%s" line

            FsHotWatch.Cli.Findings.Outcome.exitCode answer.Outcome
        | Analyze -> FsHotWatch.Cli.AnalyzeOnce.run createDaemon (not noWarnFail) repoRoot config
        | Status(_, flags) when List.contains Repository flags ->
            repositoryStatus (mode = ProgressRenderer.Agent) repoRoot
        | Status(pluginName, _) ->
            // Say it in words: a status computed by a daemon built from different code
            // than this CLI is never presented silently as current.
            link.WarnIfStale()

            withIpc (fun () ->
                let filter = pluginName |> Option.defaultValue ""
                let json = ipc.GetDiagnostics pipeName filter |> Async.RunSynchronously
                let resp = IpcParsing.parseDiagnosticsResponse json

                // GetDiagnostics filters files by plugin but returns all plugin statuses.
                // Narrow Statuses client-side when a specific plugin was requested.
                let scoped =
                    match pluginName with
                    | None -> resp
                    | Some name ->
                        { resp with
                            Statuses = resp.Statuses |> Map.filter (fun k _ -> k = name) }

                match pluginName with
                | Some name when Map.isEmpty scoped.Statuses ->
                    eprintfn "not found: %s" name
                    1
                | _ ->
                    let output =
                        IpcOutput.formatDiagnosticsResponse mode (renderLines mode (not noWarnFail)) scoped

                    // Plugin states do not say whether a scan is running or how far it
                    // got. `ScanStatus` answers from the published scan state and never
                    // waits for the scan it reports on.
                    ipc.ScanStatus pipeName
                    |> Async.RunSynchronously
                    |> FsHotWatch.ScanProgress.parse
                    |> IpcOutput.scanProgressLine
                    |> Option.iter (eprintfn "%s")

                    eprintfn "%s" output

                    IpcParsing.heapValveOf json |> Option.iter (eprintfn "⚠ %s")

                    IpcParsing.publicationsOf json
                    |> Option.iter (IpcOutput.publicationsLine >> eprintfn "%s")

                    IpcParsing.snapshotOf json
                    |> Option.iter (IpcOutput.snapshotLine >> eprintfn "%s")

                    // A daemon waiting for a client after a VCS operation is not a hung one.
                    IpcParsing.vcsOf json
                    |> Option.bind FsHotWatch.VcsQuiet.Notice.line
                    |> Option.iter (eprintfn "%s")

                    // Same nudge as `check`/`confirm`: when a machine is reading, name the
                    // files rather than leaving it to scrape a display built for a human.
                    if not UI.isInteractive then
                        eprintfn ""

                        for line in ProgressRenderer.AgentHints.forStatus repoRoot do
                            eprintfn "%s" line

                    IpcOutput.exitCodeFromResponse noWarnFail scoped)
        | TestRerun flags ->
            // Filter knobs live here, not on `fshw test`, so the
            // forward-progress contract (everything downstream runs) stays intact.
            // `waitSec` (the slot-wait budget) always travels so a long
            // `beforeRun` chain can't defeat an explicit rerun.
            let waitSec = RerunFilter.waitSec flags

            // `projects` selects WHICH test projects the daemon invokes. Without it a
            // `--filter-class` is fanned out across every configured project, so a filter
            // naming a real class can run only the wrong project and report no match.
            let projects = RerunFilter.projects flags

            let runnable =
                config.Tests
                |> Option.map (fun t -> t.Projects |> List.map (fun p -> p.Project) |> Set.ofList)
                |> Option.defaultValue Set.empty

            let restartFrom =
                config.Tests
                |> Option.map _.RestartFrom
                |> Option.defaultValue FsHotWatch.TestPrune.RestartBaselines.OwnCheckoutOnly

            let baselineDecision =
                RerunBaseline.decide
                    flags
                    (ipc.IsRunning pipeName)
                    (link.EnvironmentWindow())
                    (RerunBaseline.invalidReason restartFrom repoRoot runnable)

            let runArgsJson =
                match RerunFilter.render flags, projects with
                | "", [] -> JsonSerializer.Serialize {| waitSec = waitSec |}
                | "", ps -> JsonSerializer.Serialize {| waitSec = waitSec; projects = ps |}
                | filter, [] -> JsonSerializer.Serialize {| filter = filter; waitSec = waitSec |}
                | filter, ps ->
                    JsonSerializer.Serialize
                        {| filter = filter
                           waitSec = waitSec
                           projects = ps |}

            // A daemon this rerun started is stopped before it returns, unless it has an idle
            // window to end it (`releasesDaemon`). `--allow-full-suite`
            // started it for its full-suite warm-up, so that run is waited for first:
            // stopping mid-run would discard the run the flag paid for.
            let releaseStarted () =
                if releasesDaemon (link.EnvironmentWindow()) command cameBy.Value then
                    try
                        if List.contains AllowFullSuite flags then
                            eprintfn "  Waiting for the daemon's full-suite warm-up before stopping it..."
                            ipc.WaitForComplete pipeName -1 |> Async.RunSynchronously |> ignore
                    finally
                        releaseUnlessShared repoRoot link.Release

            let sayBuildFailed (causes: string list) =
                eprintfn "fshw test-rerun: the build failed, so no tests were run:"
                causes |> List.iter (eprintfn "%s")

            let rerun () =
                try
                    withDaemon (fun () ->
                        let request () =
                            match awaitBuildOn FsHotWatch.HostClock.awakeUtc Thread.Sleep ipc pipeName with
                            | BuildEnd.DoesNotCompile errors -> Result.Error errors
                            | BuildEnd.DaemonDecides ->
                                ipc.RunCommand pipeName "run-tests" runArgsJson |> Async.RunSynchronously |> Ok

                        let result =
                            if UI.isInteractive then
                                UI.withSpinner "Rerunning tests" request
                            else
                                eprintfn "  Rerunning tests..."
                                request ()

                        match result with
                        | Result.Error errors ->
                            sayBuildFailed (RunOnceOutput.buildErrorLines errors)
                            1
                        | Ok reply ->
                            let exitCode =
                                IpcOutput.renderIpcResult mode (renderLines mode (not noWarnFail)) noWarnFail reply

                            // An edit saved just before the request: its build ran inside the
                            // daemon, whose refusal gives only a count of the errors.
                            if exitCode <> 0 then
                                match readRerunBuild ipc pipeName with
                                | RerunBuild.Ended(BuildEnd.DoesNotCompile errors) ->
                                    eprintfn "The daemon's latest build failed:"
                                    RunOnceOutput.buildErrorLines errors |> List.iter (eprintfn "%s")
                                | RerunBuild.Ended BuildEnd.DaemonDecides
                                | RerunBuild.NotBegun
                                | RerunBuild.UnderWay -> ()

                            exitCode)
                finally
                    releaseStarted ()

            // No daemon: an in-process host whose test-prune launches only the run this
            // command requests. The scan builds the tree; the request then runs against it.
            let rerunRequestedOnly () =
                match RunOnceOutput.failIfNoProjects repoRoot config.Exclude with
                | Some exitCode -> exitCode
                | None ->
                    let daemon = createDaemon repoRoot

                    DaemonConfig.registerPluginsIn
                        (FsHotWatch.TestPrune.TestMode.startingWith false)
                        daemon
                        repoRoot
                        (RerunBaseline.requestedOnlyConfig config)

                    let statuses = ScanHeartbeat.runOnceWithProgress daemon

                    // Tests run against what the build left in place, so a failed build
                    // runs none.
                    match Map.tryFind "build" statuses with
                    | Some(FsHotWatch.Events.PluginStatus.Failed(error, _, _)) ->
                        let entries =
                            daemon.Host.GetErrorsByPlugin "build" |> Map.toList |> List.collect snd

                        // A build that never ran, over a failed dependency, reports no entry.
                        match RunOnceOutput.buildErrorLines entries with
                        | [] -> sayBuildFailed [ error ]
                        | causes -> sayBuildFailed causes

                        1
                    | _ ->
                        let result =
                            daemon.Host.RunCommandReply(IpcParsing.RunTestsCommand, [| runArgsJson |])
                            |> Async.RunSynchronously

                        match result with
                        | Some(schema, json) ->
                            IpcOutput.renderCommandReply
                                mode
                                (renderLines mode (not noWarnFail))
                                noWarnFail
                                (FsHotWatch.Ipc.CommandReply.Output(IpcParsing.RunTestsCommand, schema, json))
                        | None ->
                            // Same answer as the daemon's unknown-command reply: nothing
                            // ran, so no verdict (AUTOMATION-1337).
                            eprintfn "fshw test-rerun: %s" (IpcOutput.unknownCommandMessage IpcParsing.RunTestsCommand)

                            IpcOutput.NoVerdictExitCode

            match baselineDecision with
            | RerunBaseline.Decision.Proceed -> rerun ()
            | RerunBaseline.Decision.ProceedWithNotice lines ->
                for line in lines do
                    eprintfn "%s" line

                rerun ()
            | RerunBaseline.Decision.RunRequestedOnly lines ->
                for line in lines do
                    eprintfn "%s" line

                rerunRequestedOnly ()
        | Format flags when isRunOnce flags ->
            let formatConfig =
                { stripConfig config with
                    Format = FormatMode.Auto }



            RunOnceOutput.runOnceAndReport
                ScanHeartbeat.runOnceWithProgress
                (renderBlock mode (not noWarnFail))
                noWarnFail
                createDaemon
                repoRoot
                formatConfig
                (Some "format")
        | Format _ ->
            withDaemonReleased withDaemon (fun () ->
                let result =
                    if UI.isInteractive then
                        UI.withSpinner "Formatting" (fun () -> ipc.FormatAll pipeName |> Async.RunSynchronously)
                    else
                        eprintfn "  Formatting..."
                        ipc.FormatAll pipeName |> Async.RunSynchronously

                IpcOutput.renderIpcResult mode (renderLines mode (not noWarnFail)) noWarnFail result)
        | Rerun pluginName ->
            // A refused re-run leaves nothing warm worth its idle window: the daemon it had to
            // start would only go on to run its warm-up tests (FSHW-217).
            let refused = ref false

            let window () =
                if refused.Value then None else link.EnvironmentWindow()

            withDaemonReleasedIn window withDaemonAndIpc (fun () ->
                let result =
                    if UI.isInteractive then
                        UI.withSpinner $"Running %s{pluginName}" (fun () ->
                            ipc.RerunPlugin pipeName pluginName |> Async.RunSynchronously)
                    else
                        eprintfn "  Running %s..." pluginName
                        ipc.RerunPlugin pipeName pluginName |> Async.RunSynchronously

                match FsHotWatch.Ipc.CommandReply.parse result with
                | FsHotWatch.Ipc.ReplyReading.Tagged(FsHotWatch.Ipc.CommandReply.Refused _) -> refused.Value <- true
                | FsHotWatch.Ipc.ReplyReading.Tagged _
                | FsHotWatch.Ipc.ReplyReading.Unrecognised _ -> ()

                IpcOutput.renderIpcResult mode (renderLines mode (not noWarnFail)) noWarnFail result)
        | Init ->
            let configPath = Path.Combine(repoRoot, ".fshw.json")
            let projects = InitConfig.discoverProjects repoRoot None
            let config = InitConfig.generateConfig projects
            let json = InitConfig.serializeConfig config

            try
                use fs = new FileStream(configPath, FileMode.CreateNew, FileAccess.Write)
                use sw = new StreamWriter(fs)
                sw.Write(json + "\n")
                printfn "%s" json
                eprintfn "Wrote %s" configPath
                0
            with :? IOException ->
                eprintfn "%s already exists" configPath
                1
        // Both `check` arms bracket the run with the run-level hooks, but only if
        // `runHookCommands` selects `check` — a consumer gating only the merge verdict
        // leaves the inner loop completely unwrapped.
        | Check flags when isRunOnce flags ->
            withRunHooksForInvocation RunHookCommand.Check repoRoot config (fun invocation ->
                runOnceIn invocation CheckVerdict.InnerLoop CheckVerdict.Freshness.MayReuse)
        | Check _ ->
            withRunHooksForInvocation RunHookCommand.Check repoRoot config (fun invocation ->
                queryPluginIn invocation CheckVerdict.InnerLoop CheckVerdict.Freshness.MayReuse mode "")
        | Confirm flags ->
            // The evidence may ALREADY have been earned. `confirm` is run repeatedly
            // before a merge, and on a tree that has not moved, asking again is the SAME
            // question about the SAME bytes. So look at `.fshw/verdict.json` first: both
            // the tree hash and the producing binary must match byte for byte, and the
            // recorded verdict must be a full-suite green. Anything else — a moved tree, a
            // different fshw, a filtered green, a red — is not an answer, and `confirm`
            // goes and earns one. See `Verdict.priorConfirmation` for why this is the only
            // green in fshw allowed to cross a process boundary.
            //
            // `--fresh` skips the look: it asks for a new run, not for the answer, so the
            // file cannot discharge it. `--from-records` skips it too: the file may name a
            // green that rests on a run no verdict graded green.
            match freshnessOf flags with
            | Error why ->
                eprintfn $"fshw confirm: %s{why}"
                2
            | Ok freshness ->
                let prior =
                    match freshness with
                    | CheckVerdict.Freshness.RequireNewRun
                    | CheckVerdict.Freshness.RecordedOrNewRun -> Verdict.PriorConfirmation.MustEarn
                    | CheckVerdict.Freshness.MayReuse -> Verdict.priorConfirmation repoRoot config.Exclude

                match prior with
                | Verdict.PriorConfirmation.StillApplies _ ->
                    // HOOKS YES, CLAIM NO — the two halves of the run-level bracket are
                    // separated here, because this fast path needs exactly one of them.
                    //
                    // NOT the bracketing half: it starts no daemon, sets no scope and runs no
                    // test, so it takes no in-flight claim, publishes no verdict of its own
                    // and leaves `.fshw/verdict.json` byte-identical. A claim held around a
                    // read-only re-check would tell every concurrent reader — `fshw verdict`
                    // answers exit 6 on one — that a run is verifying this tree right now,
                    // when nothing is.
                    //
                    // YES the checking half: `beforeRun` is where a consumer checks what the
                    // tree hash deliberately does NOT cover — an index, a doc set, any file
                    // excluded from the verdict's inputs so that editing it does not
                    // invalidate a green. Certifying a stored verdict without running it would
                    // certify a claim nobody checked, and precisely for the files that were
                    // excluded from the hash BECAUSE a hook covers them. Hence
                    // `withRunHooksUnclaimedFor` and not `withRunHooksForInvocation`; only the
                    // `MustEarn` arm below, which actually runs the suite, takes the full
                    // bracket.
                    withRunHooksUnclaimedFor RunHookCommand.Confirm repoRoot config (fun () ->
                        // ASK AGAIN, now that the hooks have run. The answer above describes the
                        // tree as it was hashed BEFORE `beforeRun`, and a preflight worth running
                        // takes seconds — a write landing inside that window would otherwise be
                        // certified by a hash taken before it. The slow path closes a window of
                        // exactly this shape by hashing twice around the work it did
                        // (`IpcOutput.SettledTree` and `atWrite`), and refusing the pair when
                        // they differ; this is the same rule at the fast path's scale.
                        //
                        // The second hash is what makes this affordable: it re-reads files the
                        // first hash read seconds ago, so it is always the warm case. Measured
                        // 17ms over this repo (246 files) and 156ms over 1,884 files / 11MB —
                        // low single-digit percent of any hook worth running.
                        match Verdict.priorConfirmation repoRoot config.Exclude with
                        | Verdict.PriorConfirmation.StillApplies(confirmed, covered) ->
                            UI.success $"confirm — %s{Verdict.describeStillApplies confirmed covered}"
                            eprintfn $"    %s{Verdict.describeReuse confirmed}"
                            eprintfn ""

                            eprintfn
                                "  AGENTS: READ the above — just don't SCREEN-SCRAPE it. The same facts, machine-readable:"

                            eprintfn
                                $"    verdict  %s{Verdict.RelativePath}   (this verdict, re-checked against the tree on disk)"

                            0
                        | Verdict.PriorConfirmation.MustEarn ->
                            // Exit 2 — "could not complete, retry" — and NOT a fall-through to the
                            // suite: the heavy path is wrapped in its own hook bracket, so falling
                            // through would run `beforeRun` a second time with no `afterRun`
                            // between, which for the gate-lock this feature exists to serve is a
                            // deadlock against itself.
                            //
                            // Nothing is written. The stored verdict now addresses a tree that is
                            // no longer on disk, so `fshw verdict` already reports it stale (exit
                            // 4) and it cannot be read as this tree's answer; overwriting it would
                            // destroy evidence that is still valid for the tree that earned it.
                            UI.fail
                                "the working tree changed while the run-level hooks ran — nothing is claimed about it"

                            eprintfn
                                "  The verdict on disk was earned over the PREVIOUS tree. Re-run `fshw confirm` for this one."

                            2)
                | Verdict.PriorConfirmation.MustEarn ->
                    // Same pipeline as `check`, but full-suite scope is set FIRST (so the test
                    // run the scan provokes is unfiltered), the suite is FORCED if the scan
                    // did not produce one, and the verdict is computed in `Confirmation` mode,
                    // which has no path to a green that skips a full-suite run.
                    //
                    // `--run-once` needs no daemon, which is the only reason CI can invoke
                    // `confirm` at all. This arm does the heavy work, so it is the one the
                    // gate-lock must guard.
                    //
                    // `--run-once` creates its host for this invocation, so every run it can grade
                    // is one this invocation launched; `freshness` still says whether that run may
                    // take projects from records.
                    let startedAt = DateTime.UtcNow

                    let exitCode =
                        try
                            withRunHooksForInvocation RunHookCommand.Confirm repoRoot config (fun invocation ->
                                if confirmsRunOnce flags then
                                    runOnceIn invocation CheckVerdict.Confirmation freshness
                                else
                                    // AUTOMATION-1816 step 2b: with `cache.nightlyShadow` on, a fresh
                                    // confirm also files the output-level shadow report after its
                                    // verdict. It never changes the exit code.
                                    ReferencesShadowTrigger.aroundConfirm
                                        repoRoot
                                        (DaemonConfig.nightlyShadowOf config.Cache)
                                        Environment.MachineName
                                        freshness
                                        (scopeSend ipc pipeName)
                                        (fun () -> invocation.KeptPriorVerdict)
                                        (fun () ->
                                            queryPluginIn invocation CheckVerdict.Confirmation freshness mode ""))
                        finally
                            if releasesDaemon (link.EnvironmentWindow()) command cameBy.Value then
                                releaseUnlessShared repoRoot link.Release

                    warnUnrecordedTraces repoRoot config startedAt
                    exitCode
        | Verdict ->
            // Pure read: no daemon, no IPC, no run, so it costs nothing to call in a loop.
            let report, covered, currentTree = Verdict.reportWithTree repoRoot config.Exclude

            // STDOUT IS THE MACHINE SURFACE, and nothing else may touch it: an agent
            // piping this must get an envelope that parses, every time. (`UI.success`
            // prints to stdout — using it here would have wedged a trailing prose line,
            // ANSI and all, into the JSON. Exactly the class of thing that makes an
            // agent give up and go back to grepping.) Every human line below goes to
            // stderr, where the rest of the CLI's prose already lives.
            printfn "%s" (Verdict.serializeReportWith report covered)

            // ADR-059 shadow mode: what the outcome store answers for the CURRENT tree, logged
            // beside what this read reports. No record, no stdout, no change to the exit code.
            ShadowVerdict.observeRead repoRoot report currentTree

            let say (line: string) = eprintfn "%s" line

            match report with
            | Verdict.Report.Applies v ->
                let verb = Verdict.Command.token v.Command

                match v.Outcome with
                | Verdict.Green baseline ->
                    say $"%s{Color.green}✓%s{Color.reset} %s{verb}: green — for THIS tree (%s{v.TreeHash})"
                    // Say what the green is relative to, so "green" is
                    // read as a claim about the whole suite and can be audited as one.
                    say $"  %s{CheckVerdict.Baseline.describe baseline}"

                    for line in covered |> Option.map TreeHash.describeCoverage |> Option.defaultValue [] do
                        say $"  %s{line}"
                | Verdict.Red ->
                    say $"%s{Color.red}✗%s{Color.reset} %s{verb}: RED — for this tree"

                    // Each timeout red, with its long pole, overrun and load (AUTOMATION-1300).
                    for i in v.TimedOut do
                        say $"  %s{FsHotWatch.TestPrune.Insights.timeoutLine i}"
                | Verdict.Incomplete reason -> say $"%s{Color.red}✗%s{Color.reset} %s{verb}: NO VERDICT — %s{reason}"
                // The reason already opens with "NO VERDICT — PROJECT MODEL …".
                | Verdict.ModelUnavailable reason -> say $"%s{Color.red}✗%s{Color.reset} %s{verb}: %s{reason}"
            | Verdict.Report.Stale(v, reason) ->
                // A green from a different tree — or a different BINARY — is still a green,
                // which is exactly why it may never be REPORTED as one.
                //
                // `Report.Stale`'s second field already names the fault precisely (which
                // provenance link broke) and begins "stale: ...", so it is printed as-is,
                // like the `NoVerdict` arm below.
                say $"%s{Color.red}✗%s{Color.reset} %s{reason}"
                say $"    verdict tree  %s{v.TreeHash}"
                say "  Re-run `fshw check` (or `fshw confirm` for unfiltered full-suite evidence). Never reuse it."
            | Verdict.Report.InFlight(v, reason) ->
                // Deliberately NOT the stale wording: the fix here is to
                // WAIT, not to run again. Telling a reader to re-run a tree that is
                // already being verified is how a box ends up with two checks racing for
                // the same answer.
                say $"%s{Color.yellow}…%s{Color.reset} %s{reason}"
                say $"    verdict tree  %s{v.TreeHash}   (the tree on disk — the SUBJECT matches; the RUN does not)"
                say $"    claims        %s{RunClaim.RelativeDir}"
                say "  Wait for the run to publish, then read again. Do NOT start a second check."
            | Verdict.Report.NoVerdict reason -> say $"%s{Color.red}✗%s{Color.reset} %s{reason}"

            Verdict.reportExitCode report
        | Config ConfigCommand.Check ->
            // Config has already been parsed by main; reaching here means it's valid.
            printfn "config: OK (%d plugins configured)" (countPlugins config)
            0
        | Coverage CoverageCommand.RefreshBaseline ->
            let deleted = refreshCoverageBaseline repoRoot config

            if deleted.IsEmpty then
                printfn "No coverage baseline/partial JSON files found to remove."
            else
                printfn "Removed:"

                for p in deleted do
                    printfn "  %s" p

            0
        | Insights flags ->
            // A pure read of the run directories: no daemon, no IPC, no run.
            let runsDir, options = insightsSetup repoRoot config flags

            let runs = FsHotWatch.TestPrune.Insights.loadRuns runsDir

            if List.contains InsightsFlag.Json flags then
                printfn "%s" (FsHotWatch.TestPrune.Insights.reportJson options runs)
            else
                for line in FsHotWatch.TestPrune.Insights.report options runs do
                    printfn "%s" line

            0
        | Runs flags ->
            // A pure read of `.fshw/runs.jsonl`: no daemon, no IPC, no run (AUTOMATION-2043).
            let since =
                flags
                |> List.tryPick (function
                    | RunsFlag.Since text -> Some text
                    | RunsFlag.Json -> None)
                |> Option.map (RunsReport.parseSince DateTime.UtcNow)

            match since with
            | Some(Error why) ->
                eprintfn "%s" why
                2
            | _ ->
                let all = FsHotWatch.RunRecords.read (FsHotWatch.RunRecords.recordPath repoRoot)

                let records =
                    match since with
                    | Some(Ok cutoff) -> FsHotWatch.RunRecords.since cutoff all
                    | _ -> all

                let lines =
                    if List.contains RunsFlag.Json flags then
                        RunsReport.jsonLines records
                    else
                        RunsReport.report records

                for line in lines do
                    printfn "%s" line

                0
        | Analytics flags ->
            // A pure read of the outcome stores and the shadow ledgers: no daemon, no IPC,
            // no run, and nothing quarantined.
            let setup = analyticsSetup DateTimeOffset.UtcNow repoRoot flags
            let stores = OutcomeAnalytics.readStores setup.Stores

            let logs =
                setup.ShadowLogs
                |> Option.defaultWith (fun () ->
                    FsHotWatch.Core.NonEmpty.toList stores
                    |> List.collect _.Scan.Records
                    |> OutcomeAnalytics.shadowLogsFor repoRoot)

            let report =
                OutcomeAnalytics.analyze
                    setup.Since
                    stores
                    (OutcomeAnalytics.readShadowLogs logs)
                    (FsHotWatch.ReferencesShadowJson.readSummaries repoRoot)

            if setup.Json then
                printfn "%s" (OutcomeAnalytics.toJson report)
            else
                for line in OutcomeAnalytics.render setup.Top report do
                    printfn "%s" line

            0
        | DeadCode flags ->
            // Reads the daemon's symbol DB directly (no IPC, no running daemon).
            // `--entry` repeats and REPLACES the defaults; `--include-tests`
            // widens the report; the global `-v/--verbose` adds unreachability
            // reasons (matching the standalone test-prune CLI's `--verbose`).
            let entryPatterns =
                flags
                |> List.choose (function
                    | Entry p -> Some p
                    | _ -> None)

            let includeTests = flags |> List.contains IncludeTests

            let opts: FsHotWatch.Cli.DeadCode.DeadCodeOptions =
                { EntryPatterns = FsHotWatch.Cli.DeadCode.resolveEntryPatterns entryPatterns
                  IncludeTests = includeTests
                  Verbose = opts.Verbose }

            FsHotWatch.Cli.DeadCode.runDefault repoRoot opts
        | Audit flags ->
            // A pure read of two outcome stores: no daemon, no IPC, nothing quarantined.
            runAudit repoRoot flags
        | Explain(file, flags) ->
            // Reads the impact index directly, like `dead-code`.
            FsHotWatch.Cli.Explain.runDefault
                repoRoot
                { File = file
                  Json = flags |> List.contains ExplainFlag.Json }
        | Headroom -> FsHotWatch.Cli.Headroom.run repoRoot
        | Completions ->
            match writeFishCompletions commandTree cliName with
            | Ok path ->
                eprintfn "%s" $"%s{Color.green}✓%s{Color.reset} Fish completions installed"
                // The resolved path, not the assumed one: the two differ whenever
                // XDG_CONFIG_HOME is set, and printing the assumption is how a write
                // that went somewhere fish never reads still looked like success.
                eprintfn "  Wrote %s" path
                0
            | Error reason ->
                eprintfn "Could not install fish completions: %s" reason
                1

/// `executeCommandWith` with the `.fshw.json` watcher a direct `Start` stops on
/// supplied — so a lifecycle test can fire the config edit itself instead of racing live
/// FSEvents delivery, which has no latency bound on a loaded machine.
///
/// In agent mode a gated verb (`agentGateFor`) prints ONE line, the agent envelope, on
/// stdout and nothing on stderr; its human output goes to the transcript the envelope
/// names. See `AgentEnvelope`.
let internal executeCommandWatchingConfig
    (watchConfig: string -> (string -> unit) -> IDisposable)
    (link: DaemonLink)
    (loadedConfigIdentity: string)
    (createDaemon: string -> Daemon)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (command: Command)
    (opts: GlobalOptions)
    (config: DaemonConfiguration)
    (startupTimeoutSeconds: float)
    : int =
    // The last-wedge breadcrumb, read and removed once, by a verb that runs: `verdict`
    // reads a stored answer and leaves it for the next one.
    let rendered (lastWedge: string option) =
        executeCommandRendered
            watchConfig
            link
            loadedConfigIdentity
            createDaemon
            ipc
            repoRoot
            pipeName
            command
            opts
            config
            startupTimeoutSeconds
            lastWedge

    let token = commandToken command

    // `verdict` keeps no transcript, so it does not write these: it reads a stored answer.
    let renderedWithHeldLog (lastWedge: string option) () =
        opts.HeldConfigLog |> List.iter (eprintfn "%s")
        rendered lastWedge

    match renderModeFor opts config.AgentMode, agentGateFor command with
    | ProgressRenderer.Agent, AgentGate.VerdictRead ->
        let report, _ = Verdict.reportWithCoverage repoRoot config.Exclude
        let exitCode = Verdict.reportExitCode report

        let facts =
            AgentEnvelope.factsOf (AgentEnvelope.Evidence.ByVerdictVerb report) exitCode

        printfn "%s" (AgentEnvelope.render token exitCode (AgentEnvelope.Shape.VerdictBacked facts) None None)
        exitCode
    | ProgressRenderer.Agent, AgentGate.VerdictAfterRun ->
        // Taken BEFORE the command runs: a verdict published earlier than this was not
        // produced by this invocation (`AgentEnvelope.reusedBy`).
        let invokedAt = DateTime.UtcNow
        let lastWedge = PluginWedge.consumeBreadcrumb repoRoot

        let exitCode, transcript =
            AgentEnvelope.capture repoRoot (renderedWithHeldLog lastWedge)

        // The verdict on disk answers for this run only when it applies to this tree and
        // records this exit code (`AgentEnvelope.factsOf`); otherwise the exit code and
        // the transcript's tail speak.
        let facts =
            try
                let report, _ = Verdict.reportWithCoverage repoRoot config.Exclude

                AgentEnvelope.factsOf (AgentEnvelope.Evidence.AfterRun report) exitCode
                |> Option.map (fun f ->
                    { f with
                        Reused = AgentEnvelope.reusedBy invokedAt report })
            with ex ->
                FsHotWatch.Logging.debug "agent" $"verdict unreadable after the run: %s{ex.Message}"
                None

        printfn
            "%s"
            (AgentEnvelope.render token exitCode (AgentEnvelope.Shape.VerdictBacked facts) (Some transcript) lastWedge)

        exitCode
    | ProgressRenderer.Agent, AgentGate.OwnOutput ->
        let lastWedge = PluginWedge.consumeBreadcrumb repoRoot

        let exitCode, transcript =
            AgentEnvelope.capture repoRoot (renderedWithHeldLog lastWedge)

        printfn "%s" (AgentEnvelope.render token exitCode AgentEnvelope.Shape.OutputBacked (Some transcript) lastWedge)
        exitCode
    | _ -> rendered (PluginWedge.consumeBreadcrumb repoRoot)

let executeCommandWith
    (link: DaemonLink)
    (loadedConfigIdentity: string)
    (createDaemon: string -> Daemon)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (command: Command)
    (opts: GlobalOptions)
    (config: DaemonConfiguration)
    (startupTimeoutSeconds: float)
    : int =
    executeCommandWatchingConfig
        watchRepoConfigFile
        link
        loadedConfigIdentity
        createDaemon
        ipc
        repoRoot
        pipeName
        command
        opts
        config
        startupTimeoutSeconds

/// `executeCommand` with the `.fshw.json` watcher supplied (see `executeCommandWatchingConfig`).
let internal executeOwnCommandWatchingConfig
    (watchConfig: string -> (string -> unit) -> IDisposable)
    (loadedConfigIdentity: string)
    (createDaemon: string -> Daemon)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (command: Command)
    (opts: GlobalOptions)
    (config: DaemonConfiguration)
    (startupTimeoutSeconds: float)
    : int =
    executeCommandWatchingConfig
        watchConfig
        (ownDaemonLink ipc repoRoot pipeName (daemonExtraArgsFor command opts) config startupTimeoutSeconds)
        loadedConfigIdentity
        createDaemon
        ipc
        repoRoot
        pipeName
        command
        opts
        config
        startupTimeoutSeconds

/// `executeCommandWith` for a worktree served by its own daemon.
let executeCommand
    (loadedConfigIdentity: string)
    (createDaemon: string -> Daemon)
    (ipc: IpcOps)
    (repoRoot: string)
    (pipeName: string)
    (command: Command)
    (opts: GlobalOptions)
    (config: DaemonConfiguration)
    (startupTimeoutSeconds: float)
    : int =
    executeOwnCommandWatchingConfig
        watchRepoConfigFile
        loadedConfigIdentity
        createDaemon
        ipc
        repoRoot
        pipeName
        command
        opts
        config
        startupTimeoutSeconds

/// Outcome of forwarding a root-level unknown command to the daemon.
///   `Handled exitCode` — the daemon recognized and ran the command (a real plugin
///     command); `exitCode` is its rendered result.
///   `NotRecognized` — the daemon replied with the unknown-command sentinel, so the
///     CLI must fail hard with the canonical parse error + nearest help.
///   `DaemonUnavailable` — the IPC call itself failed (already reported to stderr).
type PluginCommandOutcome =
    | Handled of int
    | NotRecognized
    | DaemonUnavailable

/// Forward an unknown root-level command to the daemon as a dynamic plugin command.
/// Distinguishes a genuinely-unknown command (daemon returned the unknown-command
/// sentinel) from a real plugin result so the caller can fail hard on the former.
let executePluginCommand
    (daemonLog: string)
    (ipc: IpcOps)
    (pipeName: string)
    (opts: GlobalOptions)
    (cmd: string)
    (argsStr: string)
    : PluginCommandOutcome =
    // The passthrough loads no configuration: its caller folds the `agent` key into
    // `opts.AgentMode` before forwarding.
    let mode = renderModeFor opts false

    try
        let result = ipc.RunCommand pipeName cmd argsStr |> Async.RunSynchronously

        match FsHotWatch.Ipc.CommandReply.parse result with
        | FsHotWatch.Ipc.ReplyReading.Tagged(FsHotWatch.Ipc.CommandReply.UnknownCommand _) -> NotRecognized
        | _ -> Handled(IpcOutput.renderIpcResult mode (renderLines mode true) false result)
    with ex ->
        reportDaemonError daemonLog ex
        DaemonUnavailable

/// Resolve a ROOT-level unknown command to an exit code: forward it to the daemon as a
/// dynamic plugin command, and FAIL HARD with the canonical parse error + help if the
/// daemon doesn't recognize it — the strict-CLI contract, where garbage input never
/// silently succeeds. Pure wrt. its injected `ipc`, so it's unit-testable without the
/// `[<EntryPoint>]` and repo-root plumbing.
let forwardRootUnknownCommand
    (daemonLog: string)
    (ipc: IpcOps)
    (pipeName: string)
    (opts: GlobalOptions)
    (cmd: string)
    (argsStr: string)
    (renderErr: unit -> int)
    : int =
    match executePluginCommand daemonLog ipc pipeName opts cmd argsStr with
    | Handled exitCode -> exitCode
    | NotRecognized -> renderErr ()
    | DaemonUnavailable -> 1

/// `forwardRootUnknownCommand`, machine-only in agent mode: everything it would print,
/// the plugin's output, a parse error for a command no plugin serves and an unreachable
/// daemon's hint alike, goes to the transcript behind one envelope (AUTOMATION-410).
let internal forwardPluginCommandIn
    (repoRoot: string)
    (daemonLog: string)
    (ipc: IpcOps)
    (pipeName: string)
    (opts: GlobalOptions)
    (cmd: string)
    (argsStr: string)
    (renderErr: unit -> int)
    : int =
    let forward () =
        forwardRootUnknownCommand daemonLog ipc pipeName opts cmd argsStr renderErr

    match renderModeFor opts false with
    | ProgressRenderer.Agent ->
        let exitCode, transcript = AgentEnvelope.capture repoRoot forward
        printfn "%s" (AgentEnvelope.render cmd exitCode AgentEnvelope.Shape.OutputBacked (Some transcript) None)
        exitCode
    | ProgressRenderer.Compact
    | ProgressRenderer.Verbose -> forward ()

/// Keep what `.fshw.json` logs while it loads out of an agent's stderr. Those lines come
/// before any transcript exists, so they are held in `held` until the disposable ends
/// and the transcript's owner writes them. A verb with no envelope logs as usual.
let internal holdConfigLogInto
    (mode: ProgressRenderer.RenderMode)
    (command: Command)
    (held: ResizeArray<string>)
    : IDisposable =
    match mode, agentGateFor command with
    | ProgressRenderer.Agent, (AgentGate.VerdictAfterRun | AgentGate.VerdictRead | AgentGate.OwnOutput) ->
        FsHotWatch.Logging.installSink
            { Write = held.Add
              Level = FsHotWatch.Logging.LogLevel.Info
              File = None }
    | _ ->
        { new IDisposable with
            member _.Dispose() = () }

/// Run `report`, which says why `command` stops before it runs, and return its exit code.
/// In agent mode a gated verb says so in its envelope (AUTOMATION-410); nothing ran, so a
/// verdict verb has no verdict to report and the error is its reason.
let private reportBeforeRunning
    (mode: ProgressRenderer.RenderMode)
    (repoRoot: string)
    (command: Command)
    (report: unit -> int)
    : int =
    let shape =
        match agentGateFor command with
        | AgentGate.VerdictAfterRun
        | AgentGate.VerdictRead -> Some(AgentEnvelope.Shape.VerdictBacked None)
        | AgentGate.OwnOutput -> Some AgentEnvelope.Shape.OutputBacked
        | AgentGate.Ungated -> None

    match mode, shape with
    | ProgressRenderer.Agent, Some shape ->
        let exitCode, transcript = AgentEnvelope.capture repoRoot report
        printfn "%s" (AgentEnvelope.render (commandToken command) exitCode shape (Some transcript) None)
        exitCode
    | _ -> report ()

/// Report a `.fshw.json` that could not be loaded, returning the fail-closed exit code.
let internal reportConfigLoadError
    (mode: ProgressRenderer.RenderMode)
    (repoRoot: string)
    (command: Command)
    (held: string list)
    (message: string)
    : int =
    reportBeforeRunning mode repoRoot command (fun () ->
        held |> List.iter (eprintfn "%s")
        eprintfn $"fshw: config error: %s{message}"
        2)

/// Report a `test-rerun` whose filters xUnit would refuse in every test host (FSHW-251),
/// returning the exit code the hosts' own refusal ends in: nothing ran, so no verdict.
let internal reportRefusedFilters
    (mode: ProgressRenderer.RenderMode)
    (repoRoot: string)
    (command: Command)
    (refusals: string list)
    : int =
    reportBeforeRunning mode repoRoot command (fun () ->
        for refusal in refusals do
            eprintfn $"fshw test-rerun: %s{refusal}"

        eprintfn "  Every test host would refuse this command line, so nothing was built or started and no test ran."
        IpcOutput.NoVerdictExitCode)

/// The explicit agent-mode choice on the plugin passthrough, which never reaches
/// CommandTree's flag parsing: a flag, then `FS_HOT_WATCH_AGENT`, then
/// `FS_HOT_WATCH_NO_AGENT`, each read as CommandTree reads a boolean env var.
let internal passthroughAgentChoice (args: string list) (getEnv: string -> string) : bool option =
    let isOn (name: string) =
        match getEnv name |> Option.ofObj |> Option.map _.ToLowerInvariant() with
        | Some "1"
        | Some "true" -> true
        | _ -> false

    args
    |> List.tryPick (fun a ->
        match a with
        | "--agent"
        | "-a" -> Some true
        | "--no-agent" -> Some false
        | _ -> None)
    |> Option.orElseWith (fun () ->
        if isOn "FS_HOT_WATCH_AGENT" then Some true
        elif isOn "FS_HOT_WATCH_NO_AGENT" then Some false
        else None)

/// Whether this repository's `.fshw.json` sets `"agent": true`, for a path that has no
/// loaded configuration to ask. An unreadable file reads as unset.
let private configuredAgentAt (repoRoot: string) : bool =
    let configText =
        try
            File.ReadAllText(Path.Combine(repoRoot, ".fshw.json"))
        with _ ->
            ""

    DaemonConfig.agentConfigured configText

/// The IPC a root-level plugin command is sent through: the session of the repository
/// host that serves this worktree when its record is live, else the worktree's own
/// daemon. Like `status`, it reaches whichever daemon serves the worktree now and never
/// attaches or starts one, so it needs no opt-in: a served worktree has no other daemon.
let internal passthroughIpc (repoRoot: string) (live: FsHotWatch.RepositoryHost.HostSessionRecord option) : IpcOps =
    match live with
    | Some record ->
        sessionIpcOps
            { Endpoint = record.Endpoint
              Session = fun () -> record.Session
              Reattach = fun () -> false }
    | None -> worktreeIpcOps repoRoot

/// Apply parsed global flags: configure logging and return the resolved options.
let applyGlobalFlags (globals: GlobalFlag list) : GlobalOptions =
    let folder (opts: GlobalOptions, parts) flag =
        match flag with
        | Verbose ->
            FsHotWatch.Logging.setLogLevel FsHotWatch.Logging.LogLevel.Debug
            { opts with Verbose = true }, "--verbose" :: parts
        | LogLevel level ->
            match level with
            | "error" -> FsHotWatch.Logging.setLogLevel FsHotWatch.Logging.LogLevel.Error
            | "warning" -> FsHotWatch.Logging.setLogLevel FsHotWatch.Logging.LogLevel.Warning
            | "info" -> FsHotWatch.Logging.setLogLevel FsHotWatch.Logging.LogLevel.Info
            | "debug" -> FsHotWatch.Logging.setLogLevel FsHotWatch.Logging.LogLevel.Debug
            | other ->
                eprintfn "Unknown log level: %s (using info)" other
                FsHotWatch.Logging.setLogLevel FsHotWatch.Logging.LogLevel.Info

            opts, $"--log-level %s{level}" :: parts
        | NoCache -> { opts with NoCache = true }, "--no-cache" :: parts
        | HoldOwedRuns ->
            { opts with
                OwedRuns = DaemonConfig.OwedRuns.Held },
            holdOwedRunsFlag :: parts
        | NoWarnFail -> { opts with NoWarnFail = true }, parts
        // --agent / --no-agent and --compact are client-side render selectors; don't
        // forward them to the daemon. The FIRST agent choice wins: CommandTree lists
        // command-line flags before the env-derived ones, so a flag beats an env var.
        | Agent ->
            { opts with
                AgentMode = Some(defaultArg opts.AgentMode true) },
            parts
        | NoAgent ->
            { opts with
                AgentMode = Some(defaultArg opts.AgentMode false) },
            parts
        | Compact -> { opts with CompactMode = true }, parts

    let opts, parts = globals |> List.fold folder (defaultGlobalOptions, [])

    let extraArgs =
        match parts with
        | [] -> ""
        | _ -> (parts |> List.rev |> String.concat " ") + " "

    { opts with
        DaemonExtraArgs = extraArgs }

/// Render a genuine (non-Help/Version) parse error to stderr using CommandTree's
/// uniform renderer — a one-line message plus the nearest subcommand/group help — and
/// return the exit code. `CommandTree.isError` is the source of truth for the code.
/// Help/Version are handled by the caller and never reach here.
let reportParseError (err: ParseError) : int =
    eprintfn "%s" (CommandTree.renderParseError commandTree err cliName)
    if CommandTree.isError err then 1 else 0

/// Classification of a parse result with respect to what `main` must do next.
/// Separates the repo-INDEPENDENT decisions (help, version, and every genuine flag/arg
/// error — plus a NESTED unknown command, which is a typo against a known group with no
/// daemon passthrough) from the two paths that need the repo root. Pure and total, so
/// the strict-CLI ordering is unit-testable without the `[<EntryPoint>]` plumbing.
type ParseDispatch =
    /// Repo-independent: print the canonical help/error to the right stream and exit
    /// with this code. Covers Help (0), Version (0), and all genuine input errors
    /// except a root-level unknown command.
    | RepoIndependent of int
    /// A successfully-parsed command — needs the repo root + daemon to execute.
    | RunCommand of globals: GlobalFlag list * command: Command
    /// A ROOT-level unknown command (empty groupPath): the dynamic plugin-passthrough.
    /// Carries the token, the raw remaining argv to forward verbatim, and the error to
    /// re-render if the daemon doesn't recognize it.
    | RootUnknownCommand of input: string * rest: string array * err: ParseError

/// Classify a parse result. Help/Version print to stdout (exit 0); genuine
/// repo-independent errors render via `reportParseError` (non-zero); Ok and a
/// root-level unknown command defer to the repo-root branch in `main`.
let classifyParse (parsed: Result<GlobalFlag list * Command, ParseError>) : ParseDispatch =
    match parsed with
    | Ok(globals, command) -> RunCommand(globals, command)
    | Error(HelpRequested path) ->
        printfn "%s" (CommandTree.helpForPath commandTree path cliName)
        RepoIndependent 0
    | Error VersionRequested ->
        printfn "%s" (CommandTree.renderVersion cliName)
        // Name the source ref this binary was built from — the human-readable complement
        // to the binary-identity handshake. See `SourceRef`.
        printfn "%s" (SourceRef.line (CommandTree.entryAssemblyVersion ()))
        RepoIndependent 0
    // ROOT-level unknown command (empty groupPath) is the only error that defers to the
    // daemon; everything else fails hard here, BEFORE any repo-root lookup, so running
    // outside a jj/git checkout does not mask flag/arg errors.
    | Error(UnknownCommand(input, rest, []) as err) -> RootUnknownCommand(input, rest, err)
    | Error err -> RepoIndependent(reportParseError err)

/// Launch the repository host detached, from its control directory. Returns how to ask
/// whether it is still starting.
let private launchHost
    (repoRoot: string)
    (control: FsHotWatch.RepositoryIdentity.RepositoryControlPaths)
    : unit -> bool =
    let entryDll =
        System.Reflection.Assembly.GetEntryAssembly()
        |> Option.ofObj
        |> Option.map (fun a -> a.Location)

    let exe, toolPrefix = computeLaunchCommand Environment.ProcessPath entryDll
    Directory.CreateDirectory control.Directory |> ignore
    eprintfn $"Starting the repository host... (log: %s{control.HostLog})"

    DetachedLaunch.launch
        control.Directory
        (RepositoryHostMode.hostShellCommand
            exe
            toolPrefix
            repoRoot
            control.HostLog
            (RepositoryHostMode.launchedPidFile control))

    fun () -> RepositoryHostMode.hostStarting control

/// Whether a command brings this worktree's daemon up (in host mode: attaches a
/// session). `status` and `stop` only ever observe the one that is already there.
///
/// `launchedLog` is set in a `start` another command launched
/// (`DaemonLog.LaunchedEnvVar`), and that process IS the daemon. The command that launched
/// it has chosen the worktree's own daemon and waits for that one's pipe, so it must not
/// choose again: when it did, it found the host whose slow start the command had given up
/// on, attached to it and exited, and the command waited out its limit for a daemon that
/// never came (FSHW-236).
let internal needsDaemon (launchedLog: string option) (command: Command) : bool =
    match command with
    | Start -> launchedLog.IsNone
    | Check flags
    | Format flags when isRunOnce flags -> false
    | Confirm flags when confirmsRunOnce flags -> false
    | Status _
    // A reader of the daemon that is there: it never brings one up.
    | Findings _
    // Analyzes in its own process, whether or not a daemon runs.
    | Analyze
    | Stop _
    | Verdict
    | Init
    | Config _
    | Coverage _
    | DeadCode _
    | Explain _
    | Headroom
    | Completions
    | Host _ -> false
    | _ -> true

/// How long an attach waits for a repository host it launched, while that host is still
/// starting: what a worktree's own daemon is given (`DaemonStartupWaitSeconds`). A host
/// reads its SDK's version before it serves, which alone may take 30 s (`sdkVersion`), so
/// the 30 s the whole start was once given ran out on a busy machine (FSHW-236).
let private hostStartupWait = TimeSpan.FromSeconds DaemonStartupWaitSeconds

/// How this invocation reaches its daemon: `None` for the worktree's own daemon, a
/// `HostLink` for a repository-host session, or an exit code when it must stop here.
/// How this invocation reaches its daemon, and the IPC it sends through: the
/// worktree's own daemon, or its repository-host session. This is where the CLI decides
/// between the two; everything after asks the `DaemonLink`. An `Error` is the exit code
/// when the invocation must stop here.
let private chooseLink
    (repoRoot: string)
    (pipeName: string)
    (opts: GlobalOptions)
    (config: DaemonConfiguration)
    (configText: string)
    (launchedLog: string option)
    (command: Command)
    : Result<DaemonLink * IpcOps, int> =
    let ownDaemon =
        let ipc = worktreeIpcOps repoRoot
        Ok(ownDaemonLink ipc repoRoot pipeName (daemonExtraArgsFor command opts) config DaemonStartupWaitSeconds, ipc)

    let live =
        FsHotWatch.RepositoryHost.HostSessionRecord.tryReadLive FsHotWatch.RepositoryHost.processAlive repoRoot

    let linkTo endpoint session =
        let current = ref session

        let host =
            { Endpoint = endpoint
              Session = fun () -> current.Value
              Reattach =
                fun () ->
                    match
                        RepositoryHostMode.attach
                            (FsHwPaths.stateHome ())
                            (launchHost repoRoot)
                            hostStartupWait
                            repoRoot
                            configText
                    with
                    | RepositoryHostMode.Attach.Serving(_, id) ->
                        current.Value <- id
                        true
                    | RepositoryHostMode.Attach.Unavailable u ->
                        eprintfn $"fshw: %s{u.Message}"
                        false
                    | RepositoryHostMode.Attach.OwnDaemon reason
                    | RepositoryHostMode.Attach.Refused reason ->
                        eprintfn $"fshw: %s{reason}"
                        false }

        Ok(hostSessionLink host live.IsNone, sessionIpcOps host)

    let enabled =
        RepositoryHostMode.enabled configText Environment.GetEnvironmentVariable

    match command, live with
    // Observing and detaching need no attach: the worktree's record names its session.
    | Findings _, Some record -> linkTo record.Endpoint record.Session
    | Status(_, flags), Some record
    | Stop flags, Some record when not (List.contains Repository flags) -> linkTo record.Endpoint record.Session
    | _ when not (needsDaemon launchedLog command) -> ownDaemon
    | _ when enabled ->
        match
            RepositoryHostMode.attach (FsHwPaths.stateHome ()) (launchHost repoRoot) hostStartupWait repoRoot configText
        with
        | RepositoryHostMode.Attach.Serving(endpoint, session) -> linkTo endpoint session
        | RepositoryHostMode.Attach.OwnDaemon reason ->
            eprintfn $"fshw: using this worktree's own daemon: %s{reason}"
            ownDaemon
        // The host is not there, or stopped answering: this worktree is served all the
        // same, and the fallback is counted where a rollout reads the host's health.
        | RepositoryHostMode.Attach.Unavailable u ->
            if not (RepositoryHostMode.recordFallback DateTime.UtcNow u) then
                eprintfn
                    $"fshw: this fallback could not be recorded in %s{FsHotWatch.HostLifecycle.eventLogPath u.Control}"

            eprintfn $"fshw: using this worktree's own daemon: %s{u.Message}"
            ownDaemon
        | RepositoryHostMode.Attach.Refused reason ->
            eprintfn $"fshw: %s{reason}"
            Error 2
    | _, Some record ->
        eprintfn
            $"fshw: this worktree is served by the repository host (pid %d{record.HostPid}), but this shell has not \
              opted in; set %s{RepositoryHostMode.EnvVar}=1 (or \"repositoryHost\": true in .fshw.json) to use it, \
              or run `fshw stop` to detach it"

        Error 2
    | _ -> ownDaemon

let internal runCli (args: string array) : int =
    let argList = args |> Array.toList

    // Bare `--help` / `-h` / `help` (no subcommand) prints global help with global flags.
    // Subcommand help (e.g. `errors --help`) is handled by Parse via HelpRequested below
    // so per-command flags like --wait and --timeout actually appear in the output.
    let isHelpToken (a: string) = a = "--help" || a = "-h" || a = "help"

    let onlyHelpRequested =
        match argList with
        | [] -> true
        | args when args |> List.forall isHelpToken -> true
        | _ -> false

    if onlyHelpRequested then
        printfn "%s" (CommandTree.helpWithGlobals commandTree globalSpec.GlobalFlags cliName)
        0
    else

        // Parse before locating the repo root so `<cmd> --help`, `--version`, and —
        // critically — flag/arg errors all work (and are NOT masked) outside a
        // jj/git checkout. `classifyParse` does the repo-independent dispatch.
        let parsed = globalSpec.Parse args

        match classifyParse parsed with
        | RepoIndependent exitCode -> exitCode
        // The host is launched from its own control directory, outside any checkout:
        // it is told its repository, never finds it from the cwd.
        | RunCommand(globals, Host root) -> runHostVerb (applyGlobalFlags globals) root
        | dispatch ->
            // Both remaining cases need the repo root. A root-level unknown command
            // can't reach a daemon outside a repo, so fail hard with the canonical
            // error+help rather than the misleading "not in a repository" message.
            let repoRoot =
                match findRepoRoot (Directory.GetCurrentDirectory()) with
                | Some root -> root
                | None ->
                    match dispatch with
                    | RootUnknownCommand(_, _, err) ->
                        exit (reportParseError err)
                        ""
                    | _ ->
                        eprintfn "Error: not in a jj or git repository"
                        exit 1
                        ""

            // `headroom` reports before anything else here can act: the stale-pidfile
            // hygiene every other verb runs first would delete what it exists to report,
            // and it needs no configuration.
            match dispatch with
            | RunCommand(_, Headroom) -> exit (FsHotWatch.Cli.Headroom.run repoRoot)
            | _ -> ()

            // The computed name. A daemon started under a different TMPDIR listens somewhere
            // this name does not resolve to here; the IPC (`worktreeIpcOps`) reaches the
            // socket it recorded instead, re-read on every call.
            let pipeName = computePipeName repoRoot

            match dispatch with
            | RunCommand(globals, command) ->
                let opts = applyGlobalFlags globals

                let loadMode = renderModeFor opts (configuredAgentAt repoRoot)

                // Before the configuration, the link and the daemon: a filter no host will
                // take must cost nothing.
                match command with
                | TestRerun flags ->
                    match RerunFilter.refusals flags with
                    | [] -> ()
                    | refusals -> exit (reportRefusedFilters loadMode repoRoot command refusals)
                | _ -> ()

                let heldConfigLog = ResizeArray<string>()

                let config, configSource =
                    try
                        use _hold = holdConfigLogInto loadMode command heldConfigLog
                        loadConfigWithSource repoRoot
                    with ConfigErrorException msg ->
                        exit (reportConfigLoadError loadMode repoRoot command (List.ofSeq heldConfigLog) msg)

                let opts =
                    { opts with
                        HeldConfigLog = List.ofSeq heldConfigLog }

                // Read once and cleared: the builds and tests this process starts must not
                // take this daemon's log for their own.
                let launchedLog =
                    Environment.GetEnvironmentVariable DaemonConfig.DaemonLog.LaunchedEnvVar
                    |> Option.ofObj
                    |> Option.filter (String.IsNullOrEmpty >> not)

                Environment.SetEnvironmentVariable(DaemonConfig.DaemonLog.LaunchedEnvVar, null)

                // Installed here, before any host exists, so everything this process
                // starts carries it.
                use _log =
                    match processLogSink command repoRoot config launchedLog with
                    | Some sink ->
                        let installed = FsHotWatch.Logging.installSink sink

                        if runModeFor command = Daemon.RunMode.OneShot then
                            let argv = Environment.GetCommandLineArgs() |> String.concat " "

                            FsHotWatch.Logging.info
                                "host"
                                $"in-process host pid=%d{Environment.ProcessId} argv=%s{argv}"

                        installed
                    | None ->
                        { new IDisposable with
                            member _.Dispose() = () }

                let createDaemon (root: string) =
                    daemonWith opts config (runModeFor command) (FsHotWatch.DaemonHosting.standalone ()) root

                let loadedIdentity = configContentHash configSource

                match chooseLink repoRoot pipeName opts config configSource launchedLog command with
                | Error exitCode -> exitCode
                | Ok(link, ipc) ->
                    executeCommandWith
                        link
                        loadedIdentity
                        createDaemon
                        ipc
                        repoRoot
                        pipeName
                        command
                        opts
                        config
                        DaemonStartupWaitSeconds
            // ROOT-level unknown command: the dynamic plugin-passthrough. Forward `rest`
            // verbatim; if the daemon doesn't recognize it, fail hard with the canonical
            // error + help, so garbage CLI input fails uniformly.
            | RootUnknownCommand(input, rest, err) ->
                let argsStr = rest |> String.concat " "

                let compact = argList |> List.exists (fun a -> a = "--compact" || a = "-q")

                let explicitAgent =
                    passthroughAgentChoice argList Environment.GetEnvironmentVariable

                // No configuration is loaded on this path, so the `agent` key is read
                // from the file's text directly.
                let opts =
                    { defaultGlobalOptions with
                        AgentMode = Some(resolveAgentMode explicitAgent compact (configuredAgentAt repoRoot))
                        CompactMode = compact }

                let ipc =
                    passthroughIpc
                        repoRoot
                        (FsHotWatch.RepositoryHost.HostSessionRecord.tryReadLive
                            FsHotWatch.RepositoryHost.processAlive
                            repoRoot)

                forwardPluginCommandIn
                    repoRoot
                    (DaemonConfig.DaemonLog.forRepo repoRoot)
                    ipc
                    pipeName
                    opts
                    input
                    argsStr
                    (fun () -> reportParseError err)
            // RepoIndependent is fully handled above before the repo-root lookup.
            | RepoIndependent exitCode -> exitCode

[<EntryPoint>]
let main args =
    // Before anything sets up the runtime's signal handling: a process started as a
    // shell's background job — the detached daemon is one — has SIGINT ignored, and so
    // would every build it runs, out of reach of the overrun interrupt. Restored here,
    // the runtime then installs its SIGINT handler as for a terminal launch. A
    // disposition that cannot be read is left as it is; a build's report says so.
    FsHotWatch.ProcessHelper.restoreInterruptDefault () |> ignore

    // The detached-launch helper is a copy of this CLI; it must never reach parsing.
    match DetachedLaunch.tryRun args with
    | Some exitCode -> exitCode
    | None ->
        // So is the spawn helper: its stdout is a protocol stream.
        match SpawnHelperMode.tryRun args with
        | Some exitCode -> exitCode
        | None ->
            // Before this process starts anything: what it starts inherits the
            // thread-suspend setting a daemon would have given it (`ThreadSuspendInjection`).
            ThreadSuspendInjection.install ()
            runCli args

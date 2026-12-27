#!/usr/bin/env bash
# Run `mise run ci`'s two halves and say, per half, what ran and what was reused.
#
#   bash scripts/ci-halves.sh '<confirm command>' '<integration command>' '<stop command>'
#
# The first two commands are CI's own, verbatim: the `confirm` job's last step and the
# `integration` job's test step in .github/workflows/ci.yml. mise.toml passes them in, and
# CiParityTests pins them to that file, so this script only orders and reports; it never
# restates either. The third is `fshw stop`, which CI never needs (its checkout holds no
# daemon).
#
# A daemon left running on this workspace is stopped BEFORE the confirm half (FSHW-25).
# `confirm --run-once` refuses to run beside one (RunOnceBesideDaemon, AUTOMATION-1657), and
# every agent that ran `fshw check` while working leaves one: a factory check of FSHW-22's
# attempt 2174 went red on that refusal alone, over a tree that was green. The daemon is the
# one `.fshw/daemon.pid` names, run only when `kill -0` finds that process; a pid file whose
# process is gone stops nothing. The stop goes through `fshw stop` (the daemon's own
# shutdown RPC), never `kill`, so a pid reused by an unrelated process is never signalled.
# When the daemon outlives the stop, confirm still refuses, and the summary names the
# refusal and the pid rather than "produced no verdict".
#
# The integration half ALWAYS runs, after the confirm half (never beside it: those tests
# assert on wall-clock behaviour) and whatever the confirm half did. Chained with `&&`, a red
# confirm skipped it and hid whether the integration suite would also have failed.
#
# The summary exists because the log alone misled (AUTOMATION-1689). A confirm on an unchanged
# tree answers from the verdict an EARLIER run earned and runs no tests, and every confirm logs
# the config notice "NOT RUN — tests/FsHotWatch.IntegrationTests" (the declared exclusion this
# script exists to cover). A spot check printed both and exited 0, the integration suite had in
# fact run, and nothing said so. The last lines now state each half:
#
#   ci: confirm      ran N tests in run X[; K suite(s) reused from earlier runs: P (run Y), ...]
#   ci: confirm      no test run completed; incomplete: <the verdict's reason> — FAILED (exit 2)
#   ci: confirm      REUSED run X (<producedAt>) — this ci ran no confirm tests
#   ci: confirm      confirm --run-once refused: a daemon (pid P) is running on this workspace — FAILED (exit 2)
#   ci: confirm      produced no verdict of this run — FAILED (exit N)
#   ci: integration  ran N tests, F failed
#   ci: integration  NOT RUN — no test summary in its output (exit N)
#   ci: integration  INFRASTRUCTURE FAILURE — killed by SIGHUP before it reported a result
#
#   ci: file events  0 tests skipped for a machine that delivers none
#   ci: file events  N test(s) SKIPPED: this machine delivered no file event (<test>; <test>)
#
# with " — FAILED (exit N)" appended to a half that failed, and before them, only when a live
# daemon was registered, one of
#
#   ci: daemon       stopped the fshw daemon (pid P) left running on this workspace
#   ci: daemon       could not stop the fshw daemon (pid P) left running on this workspace: <why>
#
# and, only when a SIGHUP reached the gate, one of
#
#   ci: SIGHUP       sent by pid P: <its command>
#   ci: SIGHUP       sent by pid P, which had already exited
#   ci: SIGHUP       sent by the kernel, as when …; the process exiting was pid P: <its command>
#   ci: SIGHUP       relayed by pid M: <mise's command> — signalled alone, by a process the gate cannot see
#   ci: SIGHUP       sender not recorded: no process group the gate watches was signalled
#
# With FACTORY_TEST_REPORTS set (FSHW-207), the integration command is given xUnit's switches for one
# more report: <Project>.ctrf.json in the directory that variable names, as fshw names the reports
# of the confirm half. A factory check reads its tests' times there. fshw's own reports are not
# copied: the factory takes them from .fshw/test-runs. Unset, as in CI, the command runs as given.
#
# "Reused" is the rule `fshw` itself applies (AgentEnvelope.reusedBy): the verdict on disk was
# produced before this confirm started. The confirm fast path leaves verdict.json byte-identical,
# so a verdict stamped earlier is the earlier run's; one stamped at or after the start is this
# run's. The counts come from verdict.json, not from screen-scraping confirm's output.
#
# The file events line (FSHW-186): a test that waits for a real macOS file event is skipped, not
# failed, when an independent stream got none either. The two halves inherit the path of a list,
# to which each such test adds its name (tests/FsHotWatch.Tests/FileEventControl.fs), and the line is
# printed at 0 too, so that a machine that never delivers events shows in every check it runs. It
# counts the tests this ci ran, not those of a suite or run it reused.
#
# The SIGHUP line (FSHW-41): mise runs this script in a process group of its own and passes a
# SIGHUP it receives on to that whole group, and this script passes it on to the running half, so
# the signal ends both. Two gates died so, after a finished confirm, and the log named no failing
# step. The script therefore outlives a SIGHUP long enough to print its summary. One that comes
# before the confirm half has ended starts no integration half, which nobody waits for: the
# script names the sender and ends by SIGHUP. Later, a half that completes anyway keeps its own result, and so does one whose
# summary counts failed tests; a half the signal ended is an infrastructure failure, and the
# script then ends by SIGHUP itself, so mise still prints "killed by SIGHUP", the words the
# factory reads to tell a killed check from a red one.
#
# The sender (FSHW-80): the kernel tells a signalled process who signalled it, and nobody else,
# so scripts/record-sighup.pl waits in two process groups. In this script's own group it sees who
# signalled the task, which is mise when mise relayed the signal. In mise's group it receives
# whatever is sent to that group, so it sees the sender mise was signalled by. A SIGHUP sent to
# mise's pid alone reaches only mise, which does not say who sent it: the line then names the
# relay and says so.
#
# Each half runs in a session of its own (FSHW-144), because the kernel itself hung gates up. When
# a process group's last member with a parent in another group of the same session goes, and a
# member is stopped, the kernel sends SIGHUP to the whole group. A gate runs in launchd's session,
# where macOS counts the exit of every orphan launchd adopted as such a loss, and .NET's
# Kill(entireProcessTree) stops each process before it kills it. In a session of its own a half
# starts with no such member to lose, and nothing it stops is in the gate's group. A signal sent
# to the gate's group no longer reaches a half, so this script passes on HUP, INT and TERM.
#
# The SIGHUP line goes to stdout, with the rest of the summary, and to stderr (FSHW-98): the
# factory's merge queue joins a gate's stdout and then its stderr and quotes the last 15 lines, so
# on stdout alone the line never reached the log sent back with a hung-up gate.
#
# Exit: 0 only when the confirm half exited 0 with a verdict AND the integration half exited 0
# having reported tests. Otherwise the confirm half's non-zero exit, else the integration
# half's, else 1; by SIGHUP (129) when the confirm half is fine and the signal ended the
# integration half, or came before the confirm half ended. CiHalvesTests drives every case with faked commands.
set -u

if [ $# -ne 3 ]; then
  echo "usage: $0 '<confirm command>' '<integration command>' '<stop command>'" >&2
  exit 2
fi

confirm_cmd=$1
integration_cmd=$2
stop_cmd=$3
verdict=.fshw/verdict.json
pidfile=.fshw/daemon.pid

# The half's own shell expands the directory, so a path with a space or a quote stays one argument.
if [ -n "${FACTORY_TEST_REPORTS:-}" ]; then
  # shellcheck disable=SC2016
  integration_cmd+=' --report-xunit-ctrf --report-xunit-ctrf-filename FsHotWatch.IntegrationTests.ctrf.json --results-directory "$FACTORY_TEST_REPORTS"'
fi

scratch=$(mktemp -d "${TMPDIR:-/tmp}/ci-halves.XXXXXX")
recorders=
trap 'kill $recorders 2>/dev/null; rm -rf "$scratch"' EXIT

# Where a test skipped for want of file events adds its name, one line each.
export FSHW_TESTS_WITHOUT_FILE_EVENTS=$scratch/without-file-events
: >"$FSHW_TESTS_WITHOUT_FILE_EVENTS"

# A trapped signal is back at its default in the halves' own processes.
half=
launching=0
hung_up=0
stopped_by=

# Pass signal $1 on to the running half: to its process group, or to its pid when it has not made
# the group yet. The file is for a half still starting: a shell just forked can lose the signal, so
# the half looks there before it becomes its command.
pass_on() {
  echo "$1" >"$scratch/signalled"
  [ -n "$half" ] || return 0
  kill -"$1" -- "-$half" 2>/dev/null || kill -"$1" "$half" 2>/dev/null
}

end_by() {
  trap - "$1"
  kill -"$1" $$
}

on_hup() {
  hung_up=1
  pass_on HUP
}

# INT or TERM ends this script by the same signal, once a running half has gone.
on_stop() {
  stopped_by=$1
  if [ -n "$half" ] || [ "$launching" -eq 1 ]; then pass_on "$1"; else end_by "$1"; fi
}

trap on_hup HUP

# How long the gate waits for a recorder to say `ready`, and for its helpers to end once told to.
helper_seconds=5

# The recorders' stop pipe. A recorder inherits it as its stdin and never opens it, and this script
# holds it open for reading too, so a stop written before a recorder looks is still there for it.
mkfifo "$scratch/stop"
exec 9<>"$scratch/stop"

# How often the gate looks whether a running half has ended.
look_seconds=0.1

# The exit status of child $1. Bash is asked for it only once the child has gone (FSHW-163). A trapped
# signal jumps out of bash's `wait`, and one that comes as `wait` collects the child loses its status:
# the next `wait` then takes the child for running and waits for the recorders and `tee`, which wait
# for this script. Outside `wait` nothing jumps, so bash keeps the status of a child that ends during
# the loop.
wait_for() {
  while kill -0 "$1" 2>/dev/null; do sleep "$look_seconds"; done
  wait "$1"
}

# Wait for helper processes that are about to end, and kill those still there after the bound, so
# that none can keep the gate from ending.
settle() {
  local deadline=$((SECONDS + helper_seconds))
  while kill -0 "$@" 2>/dev/null && [ "$SECONDS" -le "$deadline" ]; do sleep 0.02; done
  kill -KILL "$@" 2>/dev/null
  wait "$@" 2>/dev/null
}

# Run command $1 in a session of its own; its exit status is the function's. A shell without job
# control starts a background job with INT and QUIT ignored, so perl restores them.
run_half() {
  local rc
  launching=1
  /usr/bin/perl -MPOSIX=setsid -e '
    $SIG{INT} = $SIG{QUIT} = "DEFAULT";
    setsid() != -1 or die "ci-halves: setsid: $!\n";
    if (open(my $signalled, "<", $ARGV[1])) { chomp(my $name = <$signalled>); kill $name, $$; }
    exec "bash", "-c", $ARGV[0] or die "ci-halves: bash: $!\n"' "$1" "$scratch/signalled" </dev/null 9>&- &
  half=$!
  launching=0
  # A signal that came before the line above had no half to go to.
  if [ -n "$stopped_by" ]; then pass_on "$stopped_by"; elif [ "$hung_up" -eq 1 ]; then pass_on HUP; fi
  wait_for "$half"
  rc=$?
  half=
  if [ -n "$stopped_by" ]; then end_by "$stopped_by"; fi
  return "$rc"
}

# Start a recorder in process group $1, writing to $2, and wait until it is listening. The read
# ends at once when the recorder could not start, and the gate runs without it. Each recorder has
# a ready pipe of its own (FSHW-93): on a shared one, the read for the second recorder could end
# when the first closed its end.
#
# Both ends are open before the recorder starts, and it inherits its own (FSHW-143): opening one
# end of a pipe waits for the other, and a SIGHUP that interrupted this script's open left the
# recorder waiting in its own for ever. A recorder that does not answer is killed: SIGKILL, because
# only a signal it cannot handle is certain to end it and never reaches a record as the sender.
record_sighup() {
  mkfifo "$2.ready"
  exec 8<>"$2.ready" 7<"$2.ready"
  perl "$(dirname "$0")/record-sighup.pl" "$1" "$2" <&9 >&8 2>/dev/null 7<&- 8>&- 9>&- &
  exec 8>&-
  if read -r -t "$helper_seconds" _ <&7; then
    recorders="$recorders $!"
  else
    kill -KILL $! 2>/dev/null
    wait $! 2>/dev/null
  fi
  exec 7<&-
}

ps_field() { ps -o "$1=" -p "$2" 2>/dev/null | tr -d '[:space:]'; }

# mise is the parent of the process that leads this script's group.
own_group=$(ps_field pgid $$)
relay_pid=$(ps_field ppid "${own_group:-$$}")
relay_group=$(ps_field pgid "${relay_pid:-$$}")
if [ -n "$own_group" ]; then record_sighup "$own_group" "$scratch/own"; fi
if [ -n "$relay_group" ] && [ "$relay_group" != "$own_group" ]; then
  record_sighup "$relay_group" "$scratch/relay"
fi

# Only now, so that no recorder's shell inherits these traps. Until here an INT or TERM ends the
# script at once, which leaves no half running.
trap 'on_stop INT' INT
trap 'on_stop TERM' TERM

# End the recorders and wait for what they record, a lookup in progress included. Through a pipe,
# never a signal (FSHW-143): macOS keeps one sender per process, so a SIGTERM sent while a recorder
# still has the SIGHUP to handle makes this script the SIGHUP's sender. One line stops them all,
# since none reads it.
stop_recorders() {
  [ -n "$recorders" ] || return 0
  echo stop >&9
  settle $recorders
  recorders=
}

# Say who sent the SIGHUP, on stdout and on stderr.
report_sighup() {
  local pid sender line
  stop_recorders
  if [ -s "$scratch/relay" ]; then
    { read -r pid; read -r sender; } <"$scratch/relay"
    line="ci: SIGHUP       sent by $sender"
  elif [ -s "$scratch/own" ]; then
    { read -r pid; read -r sender; } <"$scratch/own"
    if [ "$pid" = "$relay_pid" ]; then
      line="ci: SIGHUP       relayed by $sender — signalled alone, by a process the gate cannot see"
    else
      line="ci: SIGHUP       sent by $sender"
    fi
  else
    line="ci: SIGHUP       sender not recorded: no process group the gate watches was signalled"
  fi
  echo "$line"
  echo "$line" >&2
}

# Before the integration half: a hung-up gate names the sender and stops here.
stop_if_hung_up() {
  if [ "$hung_up" -eq 1 ]; then
    echo
    report_sighup
    end_by HUP
  fi
}

# The pid of the daemon registered on this workspace when that process is running; empty
# otherwise. The pid file holds one positive integer (PidFile.parse); anything else names none.
live_daemon() {
  local pid
  [ -f "$pidfile" ] || return 0
  pid=$(tr -d '[:space:]' <"$pidfile" 2>/dev/null) || return 0
  case $pid in '' | *[!0-9]* | 0*) return 0 ;; esac
  if kill -0 "$pid" 2>/dev/null; then printf '%s' "$pid"; fi
}

daemon_line=
daemon_pid=$(live_daemon)
if [ -n "$daemon_pid" ]; then
  bash -c "$stop_cmd"
  stop_rc=$?
  if [ "$stop_rc" -ne 0 ]; then
    daemon_line="could not stop the fshw daemon (pid $daemon_pid) left running on this workspace: its stop exited $stop_rc"
  elif [ -n "$(live_daemon)" ]; then
    daemon_line="could not stop the fshw daemon (pid $daemon_pid) left running on this workspace: it is still running after its stop"
  else
    daemon_line="stopped the fshw daemon (pid $daemon_pid) left running on this workspace"
  fi
fi

stop_if_hung_up
started=$(date -u +%s)
run_half "$confirm_cmd"
confirm_rc=$?
stop_if_hung_up

output=$scratch/integration
# `tee` ignores the signals this script passes on, so the half's last lines reach the log.
# Both ends are open before `tee` starts: opening one end waits for the other, and a signal that
# interrupted this script's open would leave `tee` waiting in its own for ever.
mkfifo "$scratch/integration.pipe"
exec 6<>"$scratch/integration.pipe" 5<"$scratch/integration.pipe"
# A bare `exec` closes the ends: on `exec tee` itself bash 3.2 would leave `tee` a saved copy of the
# writing end, and it would never see the pipe close.
(
  trap '' HUP INT TERM
  exec <&5 5<&- 6>&- 9>&-
  exec tee "$output"
) &
tee_pid=$!
exec 5<&-
run_half "$integration_cmd" >&6 2>&1 6>&-
integration_rc=$?
exec 6>&-
settle "$tee_pid"

failed_suffix() {
  if [ "$1" -ne 0 ]; then printf ' — FAILED (exit %s)' "$1"; fi
}

# Whose verdict is on disk: `this-run`, `earlier` or `none`.
verdict_owner=none
if [ -f "$verdict" ]; then
  # Fractional seconds dropped: jq's fromdateiso8601 parses whole seconds only.
  if produced=$(jq -er '.producedAt | sub("\\.[0-9]+"; "") | fromdateiso8601' "$verdict" 2>/dev/null); then
    if [ "$produced" -lt "$started" ]; then verdict_owner=earlier; else verdict_owner=this-run; fi
  fi
fi

confirm_ok=1
if [ "$verdict_owner" = this-run ]; then
  confirm_line=$(jq -r '
    ([.suites[]? | select(.reusedFrom == null) | .total] | add // 0) as $ran
    | [.suites[]? | select(.reusedFrom != null) | "\(.project) (run \(.reusedFrom.runId))"] as $reused
    | (if .runId == null then "no test run completed" else "ran \($ran) tests in run \(.runId)" end)
      + (if ($reused | length) > 0
         then "; \($reused | length) suite(s) reused from earlier runs: \($reused | join(", "))"
         else "" end)
      + (if .outcome.kind == "incomplete"
         then "; incomplete: \(.outcome.reason | gsub("\\s+"; " "))"
         else "" end)' "$verdict")$(failed_suffix "$confirm_rc")
  [ "$confirm_rc" -eq 0 ] || confirm_ok=0
elif [ "$verdict_owner" = earlier ] && [ "$confirm_rc" -eq 0 ]; then
  confirm_line=$(jq -r '"REUSED run \(.runId) (\(.producedAt)) — this ci ran no confirm tests"' "$verdict")
elif [ "$confirm_rc" -eq 2 ] && refusing_pid=$(live_daemon) && [ -n "$refusing_pid" ]; then
  # Exit 2 with a daemon live on the workspace: `confirm --run-once` refused before it ran
  # anything (RunOnceBesideDaemon). Say so; "no verdict" alone named no cause (FSHW-25).
  confirm_line="confirm --run-once refused: a daemon (pid $refusing_pid) is running on this workspace$(failed_suffix "$confirm_rc")"
  confirm_ok=0
else
  # A failing pre-step (check-msbuild-deps, package floors) exits before confirm writes
  # anything, so an earlier verdict still on disk says nothing about this run.
  confirm_line="produced no verdict of this run$(failed_suffix "$confirm_rc")"
  confirm_ok=0
fi

# Microsoft.Testing.Platform's closing block: "  total: N" and "  failed: F". Colour codes
# are stripped first; the last block wins if the runner printed more than one.
esc=$(printf '\033')
plain=$(sed "s/${esc}\[[0-9;]*m//g" "$output")
total=$(printf '%s\n' "$plain" | sed -n 's/^[[:space:]]*total:[[:space:]]*\([0-9][0-9]*\).*/\1/p' | tail -n 1)
failed=$(printf '%s\n' "$plain" | sed -n 's/^[[:space:]]*failed:[[:space:]]*\([0-9][0-9]*\).*/\1/p' | tail -n 1)

integration_ok=1
integration_hung_up=0
# 129 = 128 + SIGHUP(1): the half was signalled without this script being.
if [ "$integration_rc" -eq 129 ]; then hung_up=1; fi
if [ "$hung_up" -eq 1 ] && [ "$integration_rc" -ne 0 ] && [ "${failed:-0}" -eq 0 ]; then
  integration_line="INFRASTRUCTURE FAILURE — killed by SIGHUP before it reported a result"
  integration_ok=0
  integration_hung_up=1
elif [ -n "$total" ]; then
  integration_line="ran $total tests, ${failed:-0} failed$(failed_suffix "$integration_rc")"
  [ "$integration_rc" -eq 0 ] || integration_ok=0
else
  integration_line="NOT RUN — no test summary in its output (exit $integration_rc)"
  integration_ok=0
fi

without_events=$(awk 'END { print NR }' "$FSHW_TESTS_WITHOUT_FILE_EVENTS")
if [ "$without_events" -eq 0 ]; then
  events_line="0 tests skipped for a machine that delivers none"
else
  events_line="$without_events test(s) SKIPPED: this machine delivered no file event ($(awk 'NR > 1 { printf "; " } { printf "%s", $0 }' "$FSHW_TESTS_WITHOUT_FILE_EVENTS"))"
fi

echo
if [ -n "$daemon_line" ]; then echo "ci: daemon       $daemon_line"; fi
echo "ci: confirm      $confirm_line"
echo "ci: integration  $integration_line"
echo "ci: file events  $events_line"
if [ "$hung_up" -eq 1 ]; then report_sighup; fi

if [ "$confirm_ok" -eq 1 ] && [ "$integration_ok" -eq 1 ]; then exit 0; fi
if [ "$confirm_rc" -ne 0 ]; then exit "$confirm_rc"; fi
if [ "$confirm_ok" -eq 1 ] && [ "$integration_hung_up" -eq 1 ]; then
  end_by HUP
fi
if [ "$integration_rc" -ne 0 ]; then exit "$integration_rc"; fi
exit 1

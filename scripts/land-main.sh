#!/usr/bin/env bash
# Land FsHotWatch by hand: `mise run land-main`, run inside heavy-run's slot (FSHW-185).
#
#   scripts/land-main.sh '<gate command>'
#
# It fetches main and merges it into the work only once it holds the slot, so the hours a land
# may spend queued no longer age its base. Then it gates the merge, and fetches again: a main that
# moved meanwhile is merged and gated in the same turn of the slot, at most ROUNDS times. It never
# pushes. Its last lines name the commit and whether it may be pushed.
#
# A push to main makes a running factory merge queue check stale, and that check lands on main
# anyway, which makes this one stale. So the script waits for a running one, before its merge and
# again before its answer. The FsHotWatch merge queue runs on factory machine 2, in heavy-run
# under a label starting QUEUE_LABEL, and `heavy-run --status --json` knows only its own machine:
# the answer counts only where a scheduler's config says `"machine": 2`. Anywhere else, or when the
# status does not read, the script says that it cannot tell, and does not say "push".
#
# A merge queue check still QUEUED is named, not waited for: it may be waiting for this very slot.
#
# Exit 0: the named commit may be pushed.   Exit 1: the gate was red, or changed the tree.
# Exit 2: it could not start or read jj.    Exit 3: main conflicts with the work.
# Exit 4: do not push, main or the merge queue would not hold still.
# Exit 5: the gate was green, but whether a merge queue is running is unknown.
set -uo pipefail

ROUNDS=3
QUEUE_LABEL="factory-merge-queue FSHW "
QUEUE_MACHINE=2
POLL_SECONDS=${LAND_MAIN_POLL_SECONDS:-20}
# The scheduler pushes a green batch within a minute of its check leaving the slot.
SETTLE_SECONDS=${LAND_MAIN_SETTLE_SECONDS:-120}
QUEUE_WAIT_SECONDS=${LAND_MAIN_QUEUE_WAIT_SECONDS:-3600}

say() { echo "land-main: $*"; }
stop() {
    local code=$1
    shift
    say "$*" >&2
    exit "$code"
}

# The commit ids (or, with a template, the lines) of a revset; a jj that fails ends the script.
revs() {
    jj log --no-graph --color never -r "$1" -T "${2:-commit_id ++ \"\\n\"}"
}

on_queue_machine() {
    local config
    for config in "$HOME"/.local/state/factory/sched-*/scheduler.json; do
        [ -f "$config" ] || continue
        jq -e --argjson m "$QUEUE_MACHINE" '.machine == $m' "$config" > /dev/null 2>&1 && return 0
    done
    return 1
}

# Sets queue to running, idle or unknown, and queue_said to the jobs, or to why it is unknown.
read_queue() {
    local status
    queue=unknown
    if ! on_queue_machine; then
        queue_said="this is not factory machine $QUEUE_MACHINE, where the merge queue runs"
        return
    fi
    if ! status=$(heavy-run --status --json 2> /dev/null); then
        queue_said="heavy-run --status --json failed"
        return
    fi
    if ! queue_said=$(jq -er --arg label "$QUEUE_LABEL" '
        (if .slot == "Free" then []
         elif .slot.Held.process_table == "Read" then .slot.Held.holders
         elif .slot.Owner then [.slot.Owner]
         else error("unknown slot") end)
        | map(select(.label | startswith($label)) | "\(.label) (pid \(.pid))")
        | "jobs: " + join(", ")' <<< "$status" 2> /dev/null); then
        queue_said="the reply of heavy-run --status --json does not read"
        return
    fi
    queue_said=${queue_said#jobs: }
    if [ -n "$queue_said" ]; then queue=running; else queue=idle; fi
    queued_said=$(jq -r --arg label "$QUEUE_LABEL" '
        [.queued[] | select(.label | startswith($label)) | "\(.label) (pid \(.pid))"] | join(", ")' \
        <<< "$status" 2> /dev/null) || {
        queue=unknown
        queue_said="the queued jobs of heavy-run --status --json do not read"
    }
}

# Returns once no merge queue check runs here, or none can be read; ends the script at the limit.
await_queue() {
    local until=$((SECONDS + QUEUE_WAIT_SECONDS)) waited
    while :; do
        waited=no
        read_queue
        while [ "$queue" = running ]; do
            [ "$waited" = yes ] || say "waiting for a running merge queue check: $queue_said"
            waited=yes
            [ "$SECONDS" -lt "$until" ] ||
                stop 4 "DO NOT PUSH: a merge queue check still runs after $QUEUE_WAIT_SECONDS s: $queue_said. A push now would make it stale."
            sleep "$POLL_SECONDS"
            read_queue
        done
        [ "$waited" = yes ] || return 0
        say "the merge queue check left the slot; giving its land $SETTLE_SECONDS s to reach main"
        sleep "$SETTLE_SECONDS"
    done
}

fetch_main() {
    jj git fetch --remote origin --branch main || stop 2 "could not fetch main from origin"
    main=$(revs 'main@origin') && [ -n "$main" ] || stop 2 "could not read main@origin"
}

# The commit a land would push: @, or its parent when @ is the empty commit jj keeps on top.
read_head() {
    local on_top
    on_top=$(revs '@ & empty() & description(exact:"") ~ merges()') || stop 2 "could not read @"
    if [ -n "$on_top" ]; then head=$(revs '@-'); else head=$(revs '@'); fi
    [ -n "$head" ] || stop 2 "could not read the commit to land"
}

stop_on_conflict() {
    local conflicted
    conflicted=$(revs "$1 & conflicts()") || stop 2 "could not read whether $1 has conflicts"
    [ -z "$conflicted" ] && return 0
    jj resolve --list -r "$1" >&2
    stop 3 "STOPPED: $1 has the conflicts above. Resolve them there, then run this again."
}

merge_main() {
    local missing undescribed title
    read_head
    missing=$(revs "$main..$head") || stop 2 "could not read the commits to land"
    [ -n "$missing" ] || stop 2 "nothing to land: $head is already on main"
    undescribed=$(revs "$main..$head & description(exact:\"\")") || stop 2 "could not read the commits to land"
    [ -z "$undescribed" ] || stop 2 "describe these commits first (jj describe): $undescribed"
    stop_on_conflict "$head"
    if [ -n "$(revs "$main & ::$head")" ]; then
        say "the work already holds main ${main:0:12}"
        return
    fi
    title=$(revs "$head" 'description.first_line()') || stop 2 "could not read $head"
    jj new "$head" "$main" -m "merge main (${main:0:12}) into: $title" || stop 2 "could not merge main"
    read_head
    stop_on_conflict "$head"
    say "merged main ${main:0:12}"
}

# One function, read whole before it runs and never returning: the merge may replace this file.
land() {
    [ $# -eq 1 ] || stop 2 "usage: scripts/land-main.sh '<gate command>'"
    if command -v heavy-run > /dev/null && [ -z "${HEAVY_RUN_HELD:-}" ]; then
        stop 2 "run it inside the slot, so that main is merged once the slot is given:
  HEAVY_GB=22 HEAVY_WORKSPACE=\"\$PWD\" heavy-run \"land-main FSHW\" -- mise run land-main"
    fi

    local round gated before code
    for round in $(seq 1 "$ROUNDS"); do
        await_queue
        fetch_main
        merge_main
        gated=$main
        say "gating $head (round $round of $ROUNDS): $1"
        before=$(revs '@') || stop 2 "could not read @"
        bash -c "$1"
        code=$?
        [ "$code" -eq 0 ] || stop 1 "DO NOT PUSH: the gate was red (exit $code)"
        [ "$(revs '@')" = "$before" ] ||
            stop 1 "DO NOT PUSH: files changed while the gate ran, so it did not judge them. See jj diff, then run this again."

        await_queue
        fetch_main
        if [ "$main" != "$gated" ]; then
            say "main moved to ${main:0:12} while the gate ran"
            continue
        fi
        if [ "$queue" = unknown ]; then
            say "gated: $head on main ${main:0:12}"
            stop 5 "CANNOT TELL whether a merge queue check is running: $queue_said. Check on factory machine $QUEUE_MACHINE (heavy-run --status) before you push."
        fi
        [ -z "$queued_said" ] || say "note: a queued merge queue check may have to run again after this push: $queued_said"
        say "no merge queue check is running at $(date -u +%H:%M:%SZ)"
        say "push now: $head"
        exit 0
    done
    stop 4 "DO NOT PUSH: main moved during each of $ROUNDS gates. Run this again."
}

land "$@"

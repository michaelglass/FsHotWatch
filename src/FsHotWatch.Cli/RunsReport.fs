/// `fshw runs [--since WHEN] [--json]`: the run records in `.fshw/runs.jsonl`
/// (AUTOMATION-2043, ADR-083), as a table with a summary, or as the JSON lines themselves.
/// A pure read: no daemon, no IPC, no run.
module FsHotWatch.Cli.RunsReport

open System
open System.Globalization
open FsHotWatch.RunRecords

/// `--since`: a span back from now (`90m`, `6h`, `7d`) or an instant (`2026-11-29`,
/// `2026-11-29T06:00Z`; without an offset it is UTC).
let parseSince (now: DateTime) (text: string) : Result<DateTime, string> =
    let text = text.Trim()

    let span (unit: char) (amount: float) =
        match unit with
        | 'm' -> Some(TimeSpan.FromMinutes amount)
        | 'h' -> Some(TimeSpan.FromHours amount)
        | 'd' -> Some(TimeSpan.FromDays amount)
        | _ -> None

    let relative =
        if text.Length >= 2 then
            match Double.TryParse(text.[.. text.Length - 2], NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, amount when amount >= 0.0 -> span (Char.ToLowerInvariant text.[text.Length - 1]) amount
            | _ -> None
        else
            None

    match relative with
    | Some back -> Ok(now.ToUniversalTime() - back)
    | None ->
        match
            DateTime.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
            )
        with
        | true, at -> Ok at
        | false, _ ->
            Error $"--since %s{text}: not a span back from now (90m, 6h, 7d) or a date (2026-11-29, 2026-11-29T06:00Z)"

let private seconds (ms: int64) = $"%.1f{float ms / 1000.0}s"

/// The outcome as one word, with the phase and class of a red.
let describeOutcome (outcome: Outcome) : string =
    match outcome with
    | Outcome.Green -> "green"
    | Outcome.Red(phase, failure) -> $"red %s{phase}:%s{FailureClass.token failure}"
    | Outcome.Incomplete _ -> "incomplete"
    | Outcome.ModelUnavailable _ -> "model-unavailable"
    | Outcome.Signalled code -> $"signalled %d{code}"
    | Outcome.Errored _ -> "errored"

let private describeTests (tests: TestCounts) : string =
    let scope =
        match tests.Scope with
        | TestScope.Full projects -> $"full %d{projects}"
        | TestScope.ImpactFiltered(ran, total) -> $"impact %d{ran}/%d{total}"
        | TestScope.NoTests _ -> "no tests"
        | TestScope.Unknown _ -> "scope unknown"

    $"%s{scope}, %d{tests.Executed} run, %d{tests.SuitesReused} reused"

let private wallMs (r: FinishedRun) =
    int64 (r.EndedAt - r.StartedAt).TotalMilliseconds

let private queueMs (q: QueueWait) =
    q.BeforeRunMs + (q.CallerMs |> Option.defaultValue 0L)

let private stamp (at: DateTime) =
    at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)

/// One line per record, oldest first.
let line (record: RunRecord) : string =
    match record with
    | RunRecord.Finished r ->
        let topPhase =
            match r.Phases with
            | p :: _ -> $"; most time in %s{p.Scope} %s{seconds p.Ms}"
            | [] -> ""

        $"%s{stamp r.StartedAt}Z  %-11s{Trigger.token r.Trigger} %-8s{r.Command} on %s{r.Host} \
          wall %8s{seconds (wallMs r)}  queue %7s{seconds (queueMs r.Queue)}  %s{describeOutcome r.Outcome}  \
          (%s{describeTests r.Tests}%s{topPhase})"
    | RunRecord.Killed r ->
        $"%s{stamp r.StartedAt}Z  %-11s{String.Empty} %-8s{r.Command} \
          KILLED: pid %d{r.Pid} on %s{r.Host} died without answering (found %s{stamp r.FoundAt}Z)"

/// The table and a summary: runs by outcome, wall time and queue time in all.
let report (records: RunRecord list) : string list =
    match records with
    | [] -> [ $"no runs recorded in %s{RelativePath}" ]
    | _ ->
        let finished =
            records
            |> List.choose (function
                | RunRecord.Finished r -> Some r
                | RunRecord.Killed _ -> None)

        let killed = records.Length - finished.Length

        let byOutcome =
            finished
            |> List.countBy (fun r -> describeOutcome r.Outcome)
            |> List.sortBy (fun (outcome, count) -> -count, outcome)
            |> List.map (fun (outcome, count) -> $"%d{count} %s{outcome}")
            |> fun parts ->
                if killed > 0 then
                    parts @ [ $"%d{killed} killed" ]
                else
                    parts
            |> String.concat ", "

        let wall = finished |> List.sumBy wallMs
        let queue = finished |> List.sumBy (fun r -> queueMs r.Queue)

        (records |> List.map line)
        @ [ ""
            $"%d{records.Length} run(s): %s{byOutcome}"
            $"wall %s{seconds wall} in all, of which queued %s{seconds queue}" ]

/// The records as JSON lines, one record per line, as the file holds them.
let jsonLines (records: RunRecord list) : string list = records |> List.map toJsonLine

/// Tells a file-event stream that is late from one that is dead (FSHW-170).
///
/// A daemon that receives no event cannot tell from the silence whether nothing was edited,
/// macOS is behind, or its stream is dead. So the daemon writes a small file of its own, the
/// canary, where its stream reports it, and times the event:
///
/// - It arrives in time: the stream delivers. An edit that still goes unnoticed was lost after it.
/// - It is overdue: a second stream, the witness, is opened and given a file of its own. A witness
///   that is silent too means `fseventsd` is behind for every stream on the machine. One that is
///   served means that the daemon's stream is behind or dead, which only its next events tell: on
///   2026-12-24 a witness was served in 1.8 s while the older stream's events came after 43.8 s.
/// - It arrives after all: the events were late, not lost.
/// - A must-scan comes in its place: macOS dropped the events, and the watcher rescans for them. Seen
///   on 2026-12-24: every stream on a machine silent for 203 s, then one `KernelDropped` must-scan.
///
/// An event id cannot answer this: `FSEventStreamGetLatestEventId` moves only with the stream's own
/// events, so it trails `FSEventsGetCurrentEventId` on a healthy, idle stream as well.
module FsHotWatch.StreamCanary

open System
open System.Diagnostics
open System.Threading
open FsHotWatch.Logging

/// How long each step waits.
type Bounds =
    {
        /// From one canary's arrival to the next one's write.
        Period: TimeSpan
        /// How long a canary may take before it is reported.
        Overdue: TimeSpan
        /// How long the witness may take before it counts as silent.
        Witness: TimeSpan
    }

/// A healthy machine delivers in about 10 ms on top of the stream's latency; a stalled one took
/// from 14 seconds to minutes.
let defaultBounds =
    { Period = TimeSpan.FromMinutes 1.0
      Overdue = TimeSpan.FromSeconds 10.0
      Witness = TimeSpan.FromSeconds 10.0 }

/// What a fresh stream did while the canary was overdue.
[<RequireQualifiedAccess>]
type WitnessAnswer =
    /// It reported its own file after this long.
    | Served of after: TimeSpan
    /// It reported nothing in this long.
    | Silent of waited: TimeSpan
    /// It could not be opened, or its file could not be written.
    | Failed of reason: string

/// How the stream answered for a canary.
[<RequireQualifiedAccess>]
type Arrival =
    /// The canary's own event.
    | Event
    /// A must-scan: macOS dropped events, the canary's possibly among them.
    | MustScan

let private seconds (span: TimeSpan) = $"%.1f{span.TotalSeconds}s"

let private answeredBy =
    function
    | Arrival.Event -> "by its own event"
    | Arrival.MustScan -> "by a must-scan (macOS dropped events)"

/// The line for the first canary, when it is in time.
let internal liveLine (watched: string) (after: TimeSpan) (arrival: Arrival) =
    $"file events reach this process: the first canary for %s{watched} was answered %s{answeredBy arrival} %s{seconds after} after it was written"

/// The line for an overdue canary, with what the witness did.
let internal overdueLine (watched: string) (waited: TimeSpan) (answer: WitnessAnswer) =
    let cause =
        match answer with
        | WitnessAnswer.Silent witness ->
            $"a new stream received nothing in %s{seconds witness} either, so fseventsd is behind for every stream on this machine (check its CPU and memory; it recovers when restarted)"
        | WitnessAnswer.Served after ->
            $"a new stream was served in %s{seconds after}, so fseventsd is not silent for every stream: this one is behind, and a line will say when its events come, or it is dead, and none will (`fshw stop` opens a new one)"
        | WitnessAnswer.Failed reason ->
            $"whether fseventsd serves others is not known: a new stream failed (%s{reason})"

    $"NO FILE EVENTS for %s{watched}: a canary written %s{seconds waited} ago has not arrived. Edits are not being seen. Cause: %s{cause}"

/// The line for a canary answered after it was reported overdue.
let internal lateLine (watched: string) (after: TimeSpan) (arrival: Arrival) =
    match arrival with
    | Arrival.Event ->
        $"FILE EVENTS WERE LATE, not lost, for %s{watched}: the overdue canary arrived %s{seconds after} after it was written"
    | Arrival.MustScan ->
        $"FILE EVENTS WERE DROPPED for %s{watched}: %s{seconds after} after the overdue canary was written, macOS asked for a rescan in place of the events it dropped"

/// The line for a canary still overdue when the stream is closed.
let internal neverLine (watched: string) (waited: TimeSpan) =
    $"file events for %s{watched} never arrived: the stream was closed %s{seconds waited} after the overdue canary was written"

[<RequireQualifiedAccess>]
type private Waited =
    | Came of Arrival
    | TimedOut
    | Closed

/// Writes canaries for one stream and reports how they fare, on a thread of its own.
/// `write n` puts canary `n` where the stream reports it; whoever reads the stream calls
/// `Arrived n` and `MustScanned`. `witness` runs only while a canary is overdue, and returns
/// `None` when its token is cancelled first.
type Canary
    (
        watched: string,
        bounds: Bounds,
        write: int -> unit,
        witness: CancellationToken -> WitnessAnswer option,
        log: LogLevel -> string -> unit
    ) =
    let gate = obj ()
    let closing = new CancellationTokenSource()
    // The canary awaited, and its answer once there is one.
    let mutable awaited = 0
    let mutable answer: Arrival option = None

    let settle (matches: int -> bool) (arrival: Arrival) =
        lock gate (fun () ->
            if matches awaited && answer.IsNone then
                answer <- Some arrival
                Monitor.PulseAll gate)

    /// Wait for the awaited canary, at most until `deadline` on `clock`.
    let wait (clock: Stopwatch) (deadline: TimeSpan option) =
        lock gate (fun () ->
            let rec go () =
                match answer, deadline with
                | _ when closing.IsCancellationRequested -> Waited.Closed
                | Some arrival, _ -> Waited.Came arrival
                | None, None ->
                    Monitor.Wait gate |> ignore
                    go ()
                | None, Some limit when clock.Elapsed < limit ->
                    Monitor.Wait(gate, limit - clock.Elapsed + TimeSpan.FromMilliseconds 1.0)
                    |> ignore

                    go ()
                | None, Some _ -> Waited.TimedOut

            go ())

    let overdue (clock: Stopwatch) =
        witness closing.Token
        |> Option.iter (fun answer -> log LogLevel.Warning (overdueLine watched clock.Elapsed answer))

        match wait clock None with
        | Waited.Came arrival -> log LogLevel.Warning (lateLine watched clock.Elapsed arrival)
        | Waited.Closed
        | Waited.TimedOut -> log LogLevel.Warning (neverLine watched clock.Elapsed)

    let send (number: int) =
        lock gate (fun () ->
            awaited <- number
            answer <- None)

        let clock = Stopwatch.StartNew()
        write number

        match wait clock (Some bounds.Overdue) with
        | Waited.Came arrival ->
            let level = if number = 1 then LogLevel.Info else LogLevel.Debug
            log level (liveLine watched clock.Elapsed arrival)
        | Waited.TimedOut -> overdue clock
        | Waited.Closed -> ()

    let run () =
        let mutable number = 1

        while not closing.IsCancellationRequested do
            // Its files are in the temporary directory, which can fill up or be cleaned.
            try
                send number
            with ex ->
                log LogLevel.Warning $"the canary for %s{watched} could not be written: %s{ex.Message}"

            number <- number + 1
            closing.Token.WaitHandle.WaitOne bounds.Period |> ignore

    let thread =
        Thread(run, IsBackground = true, Name = "com.fshotwatch.fsevents.canary")

    /// Write the first canary. Called once the stream is started.
    member _.Start() = thread.Start()

    /// The stream reported canary `number`.
    member _.Arrived(number: int) =
        settle (fun awaited -> awaited = number) Arrival.Event

    /// The stream reported dropped events, so it is alive and the canary's own event may be
    /// among those dropped.
    member _.MustScanned() = settle (fun _ -> true) Arrival.MustScan

    interface IDisposable with
        member _.Dispose() =
            closing.Cancel()
            lock gate (fun () -> Monitor.PulseAll gate)

            if thread.IsAlive && not (thread.Join 5000) then
                log LogLevel.Warning $"the canary for %s{watched} did not stop within 5s of dispose"

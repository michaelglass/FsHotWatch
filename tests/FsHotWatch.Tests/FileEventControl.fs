/// Tells a watcher that lost an event from a machine that delivers none (FSHW-186).
///
/// A test that waits for a real file event cannot see why it did not come. On 2026-12-24
/// `fseventsd` on one machine delivered nothing to any program for minutes (FSHW-170), and
/// each such stall turned a check red over a change that had nothing to do with it. So a wait
/// that goes on too long opens a control: a file-event stream of its own, over a directory
/// of its own, with no fshw code in it.
///
/// - The control is served and the test's event still does not come: the watcher under test
///   lost it. The wait ends as `TimedOut`, and the test fails.
/// - The control is silent too: the machine delivers nothing, which says nothing about the
///   watcher. The wait ends as `MachineSilent`, and the test is skipped with the figures.
///
/// The control's directory lies beside the watched one, under this process's own root, and not
/// inside it: a control file in the watched tree would be an event for the watcher under test.
module FsHotWatch.Tests.FileEventControl

open System
open System.Diagnostics
open System.IO
open System.Threading
open Xunit
open FsHotWatch.TestRoots
open FsHotWatch.Tests

/// A stream that shares nothing with the watcher under test.
type IControl =
    inherit IDisposable
    /// Write one more file for the stream to report.
    abstract Write: unit -> unit
    /// Whether the machine has told the stream anything at all, a dropped event included.
    abstract Served: bool

/// How long each step of a wait takes.
type Pace =
    {
        /// From one write to the next.
        Write: TimeSpan
        /// How long the wait goes on alone before the control is opened. A healthy machine
        /// delivers within a second or two, so a passing test opens no second stream.
        Alone: TimeSpan
        /// How long the control must have been silent before the machine is blamed.
        Silence: TimeSpan
        /// How long the watcher under test still has once the control was served: a stall
        /// that ends reaches both streams, though not in the same instant.
        Grace: TimeSpan
    }

/// `Silence` is what FSHW-170 gave three new streams in a measured stall: none was served.
let defaultPace =
    { Write = TimeSpan.FromSeconds 2.0
      Alone = TimeSpan.FromSeconds 10.0
      Silence = TimeSpan.FromSeconds 20.0
      Grace = TimeSpan.FromSeconds 5.0 }

/// The figures of a wait in which the machine delivered nothing.
type Silence =
    { Waited: TimeSpan
      ControlWaited: TimeSpan
      ControlWrites: int }

/// How a wait for a real file event ended.
[<RequireQualifiedAccess>]
type Ending =
    | Came
    /// The event did not come, and nothing excuses that.
    | TimedOut
    /// The event did not come, and the control got nothing either.
    | MachineSilent of Silence

/// The control, once open.
type private Opened =
    { Control: IControl
      Age: Stopwatch
      mutable Writes: int
      mutable ServedAt: TimeSpan option }

/// Run `write` every `pace.Write` until `came ()` holds or `budget` is spent, and then until the
/// control has answered. `openControl` is `None` where the platform has no control: every
/// expiry is then `TimedOut`.
[<WallClock("polling primitive: the interval between polls of a condition the caller then asserts on; never the claim, and the caller's budget reports a condition that never holds")>]
let awaitWith
    (pace: Pace)
    (openControl: (unit -> IControl) option)
    (write: int -> unit)
    (came: unit -> bool)
    (budget: TimeSpan)
    : Ending =
    let clock = Stopwatch.StartNew()
    let mutable opened: Opened option = None
    let mutable writes = 0
    let mutable nextWrite = TimeSpan.Zero
    let mutable ending = None

    let writeAll () =
        // Past the budget only the control is still asked.
        if clock.Elapsed < budget then
            write writes
            writes <- writes + 1

        opened
        |> Option.iter (fun control ->
            control.Control.Write()
            control.Writes <- control.Writes + 1)

        nextWrite <- clock.Elapsed + pace.Write

    /// What an event still missing after `budget` means, or `None` while the control may yet answer.
    let verdict () =
        match opened with
        | None -> if openControl.IsNone then Some Ending.TimedOut else None
        | Some { ServedAt = Some servedAt } ->
            if clock.Elapsed - servedAt >= pace.Grace then
                Some Ending.TimedOut
            else
                None
        | Some control when control.Age.Elapsed >= pace.Silence ->
            Some(
                Ending.MachineSilent
                    { Waited = clock.Elapsed
                      ControlWaited = control.Age.Elapsed
                      ControlWrites = control.Writes }
            )
        | Some _ -> None

    try
        while ending.IsNone do
            match opened, openControl with
            | None, Some start when clock.Elapsed >= min pace.Alone budget ->
                opened <-
                    Some
                        { Control = start ()
                          Age = Stopwatch.StartNew()
                          Writes = 0
                          ServedAt = None }

                nextWrite <- clock.Elapsed
            | _ -> ()

            if clock.Elapsed >= nextWrite then
                writeAll ()

            match opened with
            | Some control when control.ServedAt.IsNone && control.Control.Served ->
                control.ServedAt <- Some clock.Elapsed
            | _ -> ()

            if came () then
                ending <- Some Ending.Came
            elif clock.Elapsed >= budget then
                ending <- verdict ()

            if ending.IsNone then
                Thread.Sleep 50

        ending.Value
    finally
        opened |> Option.iter (fun control -> control.Control.Dispose())

/// .NET's own `FileSystemWatcher`, which on macOS is an FSEvents stream per watcher.
type private SystemControl() =
    let root = TestRoot.create "file-event-control"
    let served = new ManualResetEventSlim(false)
    let watcher = new FileSystemWatcher(root.Path)
    let mutable written = 0

    do
        watcher.Created.Add(fun _ -> served.Set())
        watcher.Changed.Add(fun _ -> served.Set())
        // Raised when macOS reports events it dropped: it spoke to this stream, so it is not silent.
        watcher.Error.Add(fun _ -> served.Set())
        watcher.EnableRaisingEvents <- true

    interface IControl with
        member _.Write() =
            File.WriteAllText(root.Under $"%d{written}", "")
            written <- written + 1

        member _.Served = served.IsSet

    interface IDisposable with
        member _.Dispose() =
            watcher.Dispose()
            (root :> IDisposable).Dispose()

/// The control of this platform. Only macOS has the service that stalls; elsewhere a missing
/// event is always the watcher's.
let private systemControl: (unit -> IControl) option =
    if OperatingSystem.IsMacOS() then
        Some(fun () -> new SystemControl() :> IControl)
    else
        None

/// Why a test was skipped.
let skipReason (silence: Silence) : string =
    $"NO FILE EVENTS from this machine: the test waited %.1f{silence.Waited.TotalSeconds} s for a real file event, and an independent control (a FileSystemWatcher stream of its own, no fshw code) got none for its %d{silence.ControlWrites} writes in %.1f{silence.ControlWaited.TotalSeconds} s either"

/// Names the file scripts/ci-halves.sh counts skips from: one line per skipped test.
[<Literal>]
let SkipListVariable = "FSHW_TESTS_WITHOUT_FILE_EVENTS"

let private skipListGate = obj ()

/// Add the running test to the check's list, when a check keeps one.
let private listSkip () =
    match Environment.GetEnvironmentVariable SkipListVariable with
    | null
    | "" -> ()
    | list ->
        // slop: allow the null is xUnit's: its context has no test outside one.
        let test =
            match TestContext.Current.Test with
            | null -> "a fixture"
            | test -> test.TestDisplayName

        lock skipListGate (fun () -> File.AppendAllText(list, test + "\n"))

/// Whether the event came. Skips the running test when the machine delivered none to the control
/// either.
let concluded (ending: Ending) : bool =
    match ending with
    | Ending.Came -> true
    | Ending.TimedOut -> false
    | Ending.MachineSilent silence ->
        listSkip ()
        Assert.Skip(skipReason silence)
        false

/// Run `write` every 2 s until `came ()` holds. False when `budgetMs` ran out though the machine
/// delivers events; a machine that delivers none skips the test.
let writeUntilEvent (write: int -> unit) (came: unit -> bool) (budgetMs: int) : bool =
    awaitWith defaultPace systemControl write came (TimeSpan.FromMilliseconds(float budgetMs))
    |> concluded

/// `writeUntilEvent` for an edit that is already made, or that something else makes.
let waitForFileEvent (came: unit -> bool) (budgetMs: int) : bool = writeUntilEvent ignore came budgetMs

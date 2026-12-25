/// A missing file event is the watcher's fault unless an independent stream got none either (FSHW-186).
module FsHotWatch.Tests.FileEventControlTests

open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.Watcher
open FsHotWatch.Tests.FakeClock
open FsHotWatch.Tests.FileEventControl
open FsHotWatch.Tests.TestHelpers

/// Time that only a pause moves, by exactly its length. A wait then looks for its event as often as
/// its pace allows, however late this machine would wake it (FSHW-189).
let private pausedTime () : Time =
    let clock = ManualClock()

    { AwakeNow = clock.AwakeNow
      Pause = clock.Advance }

/// The steps of `defaultPace`, in milliseconds instead of seconds.
let private quick =
    { Write = TimeSpan.FromMilliseconds 10.0
      Alone = TimeSpan.FromMilliseconds 50.0
      Silence = TimeSpan.FromMilliseconds 200.0
      Grace = TimeSpan.FromMilliseconds 200.0 }

let private budget = TimeSpan.FromMilliseconds 300.0

/// A control the test answers for.
type private FakeControl(served: unit -> bool) =
    member val Writes = 0 with get, set
    member val Disposed = false with get, set

    interface IControl with
        member this.Write() = this.Writes <- this.Writes + 1
        member _.Served = served ()

    interface IDisposable with
        member this.Dispose() = this.Disposed <- true

let private opening (control: FakeControl) = Some(fun () -> control :> IControl)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an event that comes at once opens no control`` () =
    let neverOpened = Some(fun () -> failwith "no control is needed")
    let mutable written = 0

    let ending =
        awaitWith (pausedTime ()) quick neverOpened (fun _ -> written <- written + 1) (fun () -> written > 0) budget

    test <@ ending = Ending.Came @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``no event and a silent control is the machine's silence, with the figures`` () =
    let control = new FakeControl(fun () -> false)

    match awaitWith (pausedTime ()) quick (opening control) ignore (fun () -> false) budget with
    | Ending.MachineSilent silence ->
        test <@ silence.ControlWrites = control.Writes && control.Writes > 0 @>
        test <@ silence.Waited >= budget && silence.ControlWaited >= quick.Silence @>
        test <@ control.Disposed @>
        test <@ (skipReason silence).Contains $"none for its %d{silence.ControlWrites} writes" @>
    | other -> failwith $"%A{other}"

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``no event though the control was served is the watcher's loss`` () =
    use control = new FakeControl(fun () -> true)
    test <@ awaitWith (pausedTime ()) quick (opening control) ignore (fun () -> false) budget = Ending.TimedOut @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a budget shorter than the control needs still asks it`` () =
    use control = new FakeControl(fun () -> true)

    test
        <@ awaitWith (pausedTime ()) quick (opening control) ignore (fun () -> false) TimeSpan.Zero = Ending.TimedOut @>

    test <@ control.Writes > 0 @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an event that comes just after the control was served still counts`` () =
    let mutable served = false
    let mutable asks = 0

    // The stall ends past the budget, first for the control.
    use control =
        new FakeControl(fun () ->
            served <- true
            true)

    let came () =
        if served then
            asks <- asks + 1

        asks > 2

    test <@ awaitWith (pausedTime ()) quick (opening control) ignore came TimeSpan.Zero = Ending.Came @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a platform without a control never excuses a missing event`` () =
    test <@ awaitWith (pausedTime ()) quick None ignore (fun () -> false) budget = Ending.TimedOut @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``only the machine's silence skips a test`` () =
    test <@ concluded Ending.Came @>
    test <@ not (concluded Ending.TimedOut) @>

/// `withEnv` changes this process's environment.
[<Collection(LogGlobalCollectionName)>]
type SkipListTests() =
    [<Fact(Timeout = SyncHangBackstopMs)>]
    member _.``a skipped test is added to the check's list by name``() =
        withTempDir "skip-list" (fun dir ->
            let list = Path.Combine(dir, "list")

            withEnv SkipListVariable (Some list) (fun () ->
                let silence =
                    { Waited = TimeSpan.FromSeconds 60.0
                      ControlWaited = TimeSpan.FromSeconds 50.0
                      ControlWrites = 25 }

                // Caught by hand: `Assert.Throws` passes a skip on, and this test would be skipped.
                let reason =
                    try
                        $"not skipped, but %b{concluded (Ending.MachineSilent silence)}"
                    with :? Xunit.Sdk.SkipException as skipped ->
                        skipped.Message

                test <@ reason.Contains(skipReason silence) @>)

            let listed = File.ReadAllLines list

            test
                <@
                    listed.Length = 1
                    && listed[0].Contains "a skipped test is added to the check's list by name"
                @>)

/// Over real streams: a machine that delivers events, and a watcher that loses them.
[<Collection("MacFsEvents")>]
type DroppingWatcherTests() =
    [<Fact(Timeout = 150000)>]
    member _.``a watcher that drops its events fails its test, it does not skip it``() =
        if not (RuntimeInformation.IsOSPlatform OSPlatform.OSX) then
            Assert.Skip "macOS only"
        else
            withTempDir "dropping-watcher" (fun dir ->
                Directory.CreateDirectory(Path.Combine(dir, "src")) |> ignore
                let changes = ConcurrentQueue<FileChangeKind>()

                // The real stream, with every event it delivers lost on the way to the watcher.
                let dropping dirs exclusions _onFile _onCoalesced latency : IDisposable =
                    FsHotWatch.MacFsEvents.createExcluding dirs exclusions ignore ignore latency

                use _watcher =
                    FileWatcher.createWithNativeStream
                        dir
                        changes.Enqueue
                        []
                        0.05
                        FileWatcher.NativeStartRetry.none
                        dropping

                // On a machine that delivers none, this wait skips the test, as it should.
                let came =
                    writeUntilEvent
                        (fun n -> File.WriteAllText(Path.Combine(dir, "src", "A.fs"), $"module A // %d{n}"))
                        (fun () -> not changes.IsEmpty)
                        1000

                test <@ not came @>)

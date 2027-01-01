/// The canary that tells a late file-event stream from a dead one (FSHW-170).
module FsHotWatch.Tests.StreamCanaryTests

open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch.Logging
open FsHotWatch.MacFsEvents
open FsHotWatch.StreamCanary
open FsHotWatch.Tests.TestHelpers

let private never = TimeSpan.FromHours 1.0

/// `Overdue` at once, and no second canary.
let private overdueAtOnce =
    { Period = never
      Overdue = TimeSpan.Zero
      Witness = TimeSpan.Zero }

/// The canary writes and the lines logged by one `Canary`.
type private Recorded() =
    let lines = ConcurrentQueue<LogLevel * string>()
    let written = ConcurrentQueue<int>()
    member _.Log (level: LogLevel) (line: string) = lines.Enqueue((level, line))
    member _.Write(number: int) = written.Enqueue number
    member _.Written = List.ofSeq written

    member _.Warnings =
        [ for level, line in lines do
              if level = LogLevel.Warning then
                  line ]

    member _.Infos =
        [ for level, line in lines do
              if level = LogLevel.Info then
                  line ]

let private canaryWith (recorded: Recorded) bounds witness =
    new Canary("/r", bounds, recorded.Write, witness, recorded.Log)

let private silent _ =
    Some(WitnessAnswer.Silent(TimeSpan.FromSeconds 10.0))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a canary that arrives in time is one info line, and no witness is asked`` () =
    let recorded = Recorded()
    let bounds = { overdueAtOnce with Overdue = never }
    use canary = canaryWith recorded bounds (fun _ -> failwith "no witness is needed")
    canary.Start()
    waitUntilOr "the first canary" (fun () -> recorded.Written = [ 1 ]) HangWaitMs
    canary.Arrived 1
    waitUntilOr "the info line" (fun () -> recorded.Infos.Length = 1) HangWaitMs
    test <@ recorded.Infos.Head.Contains "file events reach this process" @>
    test <@ recorded.Warnings.IsEmpty @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an overdue canary that arrives after all is reported late, not lost`` () =
    let recorded = Recorded()
    use canary = canaryWith recorded overdueAtOnce silent
    canary.Start()
    waitUntilOr "the overdue line" (fun () -> recorded.Warnings.Length = 1) HangWaitMs
    canary.Arrived 1
    waitUntilOr "the late line" (fun () -> recorded.Warnings.Length = 2) HangWaitMs
    test <@ recorded.Warnings[1].Contains "LATE, not lost" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``an overdue canary the stream never reports is said to have never arrived`` () =
    let recorded = Recorded()
    let canary = canaryWith recorded overdueAtOnce silent
    canary.Start()
    waitUntilOr "the overdue line" (fun () -> recorded.Warnings.Length = 1) HangWaitMs
    (canary :> IDisposable).Dispose()
    test <@ recorded.Warnings.Length = 2 && recorded.Warnings[1].Contains "never arrived" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the overdue line blames fseventsd only when a new stream is silent too`` () =
    let line = overdueLine "/r" (TimeSpan.FromSeconds 20.0)
    let silent = line (WitnessAnswer.Silent(TimeSpan.FromSeconds 10.0))
    let served = line (WitnessAnswer.Served(TimeSpan.FromSeconds 0.1))
    let failed = line (WitnessAnswer.Failed "refused")
    test <@ silent.Contains "fseventsd is behind for every stream" @>
    test <@ served.Contains "this one is behind" && served.Contains "or it is dead" @>
    test <@ failed.Contains "not known" && failed.Contains "refused" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``another canary's event does not answer for the one awaited, a must-scan does`` () =
    let recorded = Recorded()
    use canary = canaryWith recorded overdueAtOnce silent
    canary.Start()
    waitUntilOr "the overdue line" (fun () -> recorded.Warnings.Length = 1) HangWaitMs
    canary.Arrived 7
    canary.MustScanned()
    waitUntilOr "the dropped line" (fun () -> recorded.Warnings.Length = 2) HangWaitMs
    test <@ recorded.Warnings[1].Contains "EVENTS WERE DROPPED" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a canary that cannot be written is reported, and the next one is still sent`` () =
    let recorded = Recorded()

    let bounds =
        { overdueAtOnce with
            Period = TimeSpan.Zero
            Overdue = never }

    let write number =
        if number = 1 then
            raise (IOException "disk full")

        recorded.Write number

    use canary = new Canary("/r", bounds, write, silent, recorded.Log)
    canary.Start()
    waitUntilOr "the second canary" (fun () -> recorded.Written = [ 2 ]) HangWaitMs
    test <@ recorded.Warnings.Length = 1 && recorded.Warnings.Head.Contains "disk full" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``closing while the witness is asked ends the wait`` () =
    let recorded = Recorded()
    use asked = new ManualResetEventSlim(false)

    let witness (closing: CancellationToken) =
        asked.Set()
        closing.WaitHandle.WaitOne() |> ignore
        None

    let canary = canaryWith recorded overdueAtOnce witness
    canary.Start()
    test <@ asked.Wait HangWaitMs @>
    (canary :> IDisposable).Dispose()
    test <@ recorded.Warnings.Length = 1 && recorded.Warnings.Head.Contains "never arrived" @>

/// Over a real stream. fseventsd may be stalled on the machine running this: the first test is then
/// skipped (`FileEventControl`), and the second accepts a silent stream as an answer.
[<Collection("MacFsEvents")>]
type RealStreamTests() =
    [<Fact(Timeout = 150000)>]
    member _.``a stream's canary comes back through the stream and never reaches its handler``() =
        if not (RuntimeInformation.IsOSPlatform OSPlatform.OSX) then
            Assert.Skip("macOS only")
        else
            withTempDir "fsevents-canary" (fun dir ->
                let recorded = Recorded()
                let handled = ConcurrentQueue<string>()

                let check =
                    { Bounds =
                        { Period = TimeSpan.FromMilliseconds 200.0
                          Overdue = TimeSpan.FromSeconds 5.0
                          Witness = TimeSpan.Zero }
                      Witness = silent
                      Log = recorded.Log }

                use _stream =
                    new FsEventStream([ dir ], handled.Enqueue, None, 0.05, [], Some check)

                // In time, late or dropped: the overdue line alone is no answer.
                let arrived () =
                    not recorded.Infos.IsEmpty || recorded.Warnings.Length > 1

                // The machine's file-event service is the clock here, so running out is a
                // timeout and not a failed assertion (docs/wall-clock-bounds.md).
                if not (FileEventControl.waitForFileEvent arrived 120000) then
                    raise (
                        TimeoutException $"the canary's answer did not happen within 120000 ms: %A{recorded.Warnings}"
                    )

                test <@ handled |> Seq.forall (fun path -> not (path.Contains "fshw-canary")) @>)

    [<Fact(Timeout = SyncHangBackstopMs)>]
    member _.``the witness opens a stream of its own and answers within its bound``() =
        if not (RuntimeInformation.IsOSPlatform OSPlatform.OSX) then
            Assert.Skip("macOS only")
        else
            match askWitness (TimeSpan.FromSeconds 5.0) CancellationToken.None with
            | Some(WitnessAnswer.Served _)
            | Some(WitnessAnswer.Silent _) -> ()
            | other -> failwith $"%A{other}"

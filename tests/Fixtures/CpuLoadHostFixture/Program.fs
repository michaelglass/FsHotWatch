/// A HOST for CpuLoadTests: runs `CpuLoad.withLoad`, writes the loops' pids to a receipt, and
/// waits inside the body to be stopped by a signal, the way an integration test host is
/// stopped mid-scenario (FSHW-123).
module FsHotWatch.CpuLoadHostFixture

open System
open System.IO
open System.Threading

[<FsHotWatch.Tests.WallClock("real host: a real process waits to be stopped by a signal, so it runs on real time; the test asserts which processes outlive it, never a duration")>]
[<EntryPoint>]
let main args =
    match args with
    | [| receipt |] ->
        FsHotWatch.Tests.CpuLoad.withLoad (fun pids ->
            // Written whole, then renamed, so the test never reads a partial list.
            let partial = receipt + ".partial"
            File.WriteAllLines(partial, pids |> List.map string)
            File.Move(partial, receipt)
            // A natural bound on this process's life if the test never signals it.
            Thread.Sleep(TimeSpan.FromSeconds 60.0))

        0
    | _ ->
        eprintfn "usage: <pid-receipt>"
        2

/// CPU contention for the life of a body: busy-loop processes at the lowest priority.
/// Shared by ConsumerScaleFixtureTests and the CpuLoadHostFixture, which runs it in a host
/// that a test then stops with a signal (FSHW-123).
module FsHotWatch.Tests.CpuLoad

open System
open System.Diagnostics

/// Each loop spins only while its owner, the process that started it, is alive. The `finally`
/// below stops the loops when the body returns or throws; when the owner dies by a signal
/// instead, no `finally` runs, and the loop's own check of its owner ends it (FSHW-123: six
/// loops orphaned under pid 1 held about 6 cores for 10 minutes). `kill` is a shell builtin,
/// so every turn stays busy without forking. The loop is `sh -c`'s `$0` `busy-loop`, its
/// owner's pid `$1`.
let private busyLoop (owner: int) =
    let info =
        ProcessStartInfo(
            "nice",
            [ "-n"
              "19"
              "sh"
              "-c"
              "while kill -0 \"$1\" 2>/dev/null; do :; done"
              "busy-loop"
              string owner ]
        )

    info.UseShellExecute <- false
    Process.Start info

/// Runs `body` under `max 2 (cores / 2)` busy loops, handing it their pids.
let withLoad (body: int list -> 'a) : 'a =
    let workers = max 2 (Environment.ProcessorCount / 2)
    let injected = [ for _ in 1..workers -> busyLoop Environment.ProcessId ]

    try
        body (injected |> List.map _.Id)
    finally
        for p in injected do
            try
                if not p.HasExited then
                    p.Kill(entireProcessTree = true)

                p.WaitForExit 10000 |> ignore
            finally
                p.Dispose()

module FsHotWatch.Tests.ProcessFootprintTests

open System
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Tests.TestHelpers

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``decodeRusage reads phys_footprint, and nothing from a failed call`` () =
    let buffer = Array.zeroCreate<byte> 96
    BitConverter.GetBytes(33L * 1073741824L).CopyTo(buffer, 72)

    test <@ ProcessFootprint.decodeRusage 0 buffer = Some(33L * 1073741824L) @>
    test <@ ProcessFootprint.decodeRusage -1 buffer = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``decodeProcStatus counts swapped memory, and leaves out file-backed pages`` () =
    let status =
        "Name:\tdotnet\nVmRSS:\t  900 kB\nRssAnon:\t  500 kB\nRssFile:\t  400 kB\nVmSwap:\t  300 kB\n"

    test <@ ProcessFootprint.decodeProcStatus status = Some(800L * 1024L) @>
    test <@ ProcessFootprint.decodeProcStatus "VmRSS:\t  900 kB\nVmSwap:\t  300 kB\n" = None @>
    test <@ ProcessFootprint.decodeProcStatus "RssAnon:\t  x kB\nVmSwap:\t  300 kB\n" = None @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``this process's footprint covers memory it holds outside the GC heap`` () =
    let size = 256 * 1024 * 1024
    let before = ProcessFootprint.read ()
    let native = Runtime.InteropServices.Marshal.AllocHGlobal size

    try
        // Touched, so the pages are the process's and not just reserved. Random bytes would
        // cost more and change nothing: the footprint counts compressed pages whole.
        for offset in 0..4096 .. size - 1 do
            Runtime.InteropServices.Marshal.WriteByte(native, offset, 1uy)

        let after = ProcessFootprint.read ()

        match before, after with
        | Some b, Some a -> test <@ a - b > int64 size / 2L @>
        | _ -> Assert.Fail "this platform reports no footprint"
    finally
        Runtime.InteropServices.Marshal.FreeHGlobal native

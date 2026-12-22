/// The memory the operating system charges to this process, which the GC's own figures do
/// not say: `phys_footprint` on macOS (what `footprint <pid>` and jetsam read: dirty,
/// compressed and swapped pages), anonymous plus swapped memory on Linux. A resident-set
/// figure would not do: it falls as the machine swaps, which is when the reading matters.
module FsHotWatch.ProcessFootprint

open System
open System.IO

module private Native =
    // `proc_pid_rusage(pid, RUSAGE_INFO_V0, buffer)` from libproc, part of libSystem.
    [<Runtime.InteropServices.DllImport("libc", SetLastError = false)>]
    extern int proc_pid_rusage(int pid, int flavor, byte[] buffer)

/// `struct rusage_info_v0`: a 16-byte uuid, then ten 64-bit counters.
[<Literal>]
let private RusageV0Bytes = 96

/// `ri_phys_footprint`, the eighth counter.
[<Literal>]
let private PhysFootprintOffset = 72

/// Pure: the footprint in a filled `rusage_info_v0`, when the call that filled it succeeded.
let internal decodeRusage (status: int) (buffer: byte[]) : int64 option =
    if status = 0 then
        Some(BitConverter.ToInt64(buffer, PhysFootprintOffset))
    else
        None

/// Pure: `RssAnon` + `VmSwap` from the text of `/proc/self/status`, in bytes. `None` when
/// either line is missing (a kernel before 4.5).
let internal decodeProcStatus (status: string) : int64 option =
    // slop: allow the kernel offers these figures only as this text; parsed once, here.
    let kilobytes (field: string) =
        status.Split '\n'
        |> Array.tryPick (fun line ->
            match line.Split([| ':'; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries) with
            | [| name; value; "kB" |] when name = field ->
                match Int64.TryParse value with
                | true, kb -> Some(kb * 1024L)
                | _ -> None
            | _ -> None)

    match kilobytes "RssAnon", kilobytes "VmSwap" with
    | Some anonymous, Some swapped -> Some(anonymous + swapped)
    | _ -> None

let private readMac () : int64 option =
    let buffer = Array.zeroCreate<byte> RusageV0Bytes
    decodeRusage (Native.proc_pid_rusage (Environment.ProcessId, 0, buffer)) buffer

/// This process's footprint now, in bytes; `None` off macOS and Linux, or when the operating
/// system does not say.
let read () : int64 option =
    if OperatingSystem.IsMacOS() then
        readMac ()
    elif OperatingSystem.IsLinux() then
        decodeProcStatus (File.ReadAllText "/proc/self/status")
    else
        None

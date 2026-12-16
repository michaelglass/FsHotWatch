/// One line appended whole to a file that several processes append to at once.
///
/// .NET's own append is not enough on Unix: `FileMode.Append` (and `File.AppendAllText`)
/// finds the end of the file once and then writes at that offset. Two writers that find
/// the same end write over each other, which leaves the tail of the longer line or a line
/// made of two. A file opened with `O_APPEND` is written at its end as it is at the moment
/// of the write, and the kernel keeps other appends out until that write is done, so one
/// `write` of the whole line is the append.
module internal FsHotWatch.AppendLine

open System
open System.IO
open System.Runtime.InteropServices
open System.Text
open Microsoft.Win32.SafeHandles

/// `open(2)` without its `mode`, which is read only when the call creates the file. That
/// argument is variadic, and a variadic argument declared here as an ordinary one is
/// passed in the wrong place on arm64 macOS, so the file is created before this call.
[<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
extern int private openExisting([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int flags)

[<DllImport("libc", EntryPoint = "write", SetLastError = true)>]
extern nativeint private writeOnce(SafeFileHandle fd, byte[] buffer, unativeint count)

/// `O_WRONLY ||| O_APPEND ||| O_CLOEXEC`, whose values differ between macOS and Linux.
let openFlags (isMacOS: bool) : int =
    if isMacOS then
        0x1 ||| 0x8 ||| 0x1000000
    else
        0x1 ||| 0x400 ||| 0x80000

let private openForAppend (path: string) : SafeFileHandle =
    if not (File.Exists path) then
        File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite).Dispose()

    let fd = openExisting (path, openFlags (OperatingSystem.IsMacOS()))

    if fd < 0 then
        raise (IOException $"cannot open %s{path} to append: %s{Marshal.GetLastPInvokeErrorMessage()}")

    new SafeFileHandle(nativeint fd, true)

/// Hand `bytes` to `write` once. Fewer bytes written than given is an error, never a second
/// write: another writer's line may already follow the part that was written.
let writeWhole (write: byte array -> nativeint) (bytes: byte array) : unit =
    let written = write bytes

    if written <> nativeint bytes.Length then
        raise (
            IOException
                $"appended %d{int64 written} of %d{bytes.Length} bytes: %s{Marshal.GetLastPInvokeErrorMessage()}"
        )

/// Append `line` and a newline to `path`, creating its directory. `isWindows` has no
/// `O_APPEND`: there .NET's append opens the file closed to other writers, so a concurrent
/// append is refused, and returned as the `Error`, rather than written over another.
// MGA-ERROR-REPORT-001:ok — the failure is the returned `Error`: what is appended here is
// measurement, which never fails the run it describes.
let tryAppendOn (isWindows: bool) (path: string) (line: string) : Result<unit, string> =
    try
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath path))
        |> ignore

        let text = line + "\n"

        if isWindows then
            File.AppendAllText(path, text)
        else
            using (openForAppend path) (fun file ->
                Encoding.UTF8.GetBytes text
                |> writeWhole (fun bytes -> writeOnce (file, bytes, unativeint bytes.Length)))

        Ok()
    with ex ->
        Error ex.Message

/// Append `line` and a newline to `path` on this platform, creating its directory. Returns
/// the failure rather than throwing.
let tryAppend (path: string) (line: string) : Result<unit, string> =
    tryAppendOn (OperatingSystem.IsWindows()) path line

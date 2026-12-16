/// FSHW-72: one line, appended whole, to a file other processes append to.
module FsHotWatch.Tests.AppendLineTests

open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch

let private freshFile () =
    Path.Combine(FsHotWatch.TestRoots.TestRoot.freshPath "fshw-append-line", "nested", "lines.jsonl")

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``lines are appended in order, in UTF-8, creating the file and its directory`` (asOnWindows: bool) =
    let path = freshFile ()
    test <@ AppendLine.tryAppendOn asOnWindows path "erste Zeile: größer" = Ok() @>
    test <@ AppendLine.tryAppendOn asOnWindows path "second" = Ok() @>
    test <@ File.ReadAllText path = "erste Zeile: größer\nsecond\n" @>

[<Fact>]
let ``a file that may not be written is an error, and is unchanged`` () =
    let path = freshFile ()
    test <@ AppendLine.tryAppend path "kept" = Ok() @>
    File.SetAttributes(path, FileAttributes.ReadOnly)

    try
        test <@ Result.isError (AppendLine.tryAppend path "refused") @>
        test <@ File.ReadAllText path = "kept\n" @>
    finally
        File.SetAttributes(path, FileAttributes.Normal)

[<Fact>]
let ``a short write is an error and is not written again`` () =
    let mutable writes = 0

    let halfOf (bytes: byte array) =
        writes <- writes + 1
        nativeint (bytes.Length / 2)

    let error =
        Assert.Throws<IOException>(fun () -> AppendLine.writeWhole halfOf (Array.zeroCreate 10))

    test <@ error.Message.StartsWith "appended 5 of 10 bytes" @>
    let calls = writes
    test <@ calls = 1 @>

[<Fact>]
let ``the open flags are each platform's own`` () =
    // <fcntl.h>: O_WRONLY, O_APPEND and O_CLOEXEC.
    test <@ AppendLine.openFlags true = 0x01000009 @>
    test <@ AppendLine.openFlags false = 0x00080401 @>

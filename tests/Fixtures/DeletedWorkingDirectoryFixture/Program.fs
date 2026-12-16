/// The child process of `WorkingDirectoryDeletionTests`: stands in the directory it is given,
/// deletes it, and prints what `AbsFilePath` makes of a relative and a rooted path before and
/// after, one `TAG|value` line each.
module FsHotWatch.DeletedWorkingDirectoryFixture

open System.IO
open FsHotWatch.Events

let private say (line: string) =
    stdout.WriteLine line
    stdout.Flush()

[<EntryPoint>]
let main argv =
    let dir = argv[0]
    Directory.CreateDirectory dir |> ignore
    Directory.SetCurrentDirectory dir // FSHW-ROOT-001 ok: this process's own working directory IS the subject here
    let stood = Directory.GetCurrentDirectory() // FSHW-ROOT-001 ok: this process's own working directory IS the subject here
    say ("BEFORE|" + AbsFilePath.value (AbsFilePath.create "before.fs"))
    Directory.Delete dir

    try
        AbsFilePath.create "after.fs" |> ignore
        say "RESOLVED"
    with :? WorkingDirectoryMissingException as ex ->
        say $"""MISSING|%s{defaultArg ex.LastKnownDirectory ""}|%b{ex.InnerException :? FileNotFoundException}"""

    let rooted = Path.Combine(Path.GetPathRoot stood, "repo", "src", "Lib.fs")
    say ("ROOTED|" + AbsFilePath.value (AbsFilePath.create rooted))
    say ("STOOD|" + stood)
    0

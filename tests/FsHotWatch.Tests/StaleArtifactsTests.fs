/// FSHW-95: a stale output is named by path and time with the input that outran it, and a
/// finding stops counting once a compile has settled it.
module FsHotWatch.Tests.StaleArtifactsTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.PluginFramework
open FsHotWatch.StaleArtifacts
open FsHotWatch.Tests.TestHelpers

let private writeAt (path: string) (contents: string) (at: DateTime) : StampedFile =
    File.WriteAllText(path, contents)
    File.SetLastWriteTimeUtc(path, at)
    StampedFile.read path

let private builtAt = DateTime(2026, 12, 16, 9, 30, 5, 120, DateTimeKind.Utc)

let private editedAt = builtAt.AddMilliseconds 400.0

let private lib reason = { Project = "Lib"; Reason = reason }

[<Fact>]
let ``an artifact older than its source is named with both paths and both times`` () =
    let text =
        describe (
            lib (
                DllOlderThanSource(
                    { Path = "/repo/bin/Lib.dll"
                      WrittenAt = builtAt },
                    { Path = "/repo/Lib.fs"
                      WrittenAt = editedAt }
                )
            )
        )

    test
        <@
            text = "Lib: /repo/bin/Lib.dll (2026-12-16T09:30:05.120Z) is older than its source /repo/Lib.fs (2026-12-16T09:30:05.520Z)"
        @>

[<Fact>]
let ``an artifact a stopped daemon may have left incomplete is named as that, not by the time it was given`` () =
    let text =
        StampedFile.describe
            { Path = "/repo/bin/Lib.dll"
              WrittenAt = FsHotWatch.Interruption.IncompleteStamp }

    test <@ text = "/repo/bin/Lib.dll (possibly left incomplete when a daemon was stopped)" @>

[<Fact>]
let ``an output older than its source counts until it is written again`` () =
    withTempDir "stale-older" (fun dir ->
        let source = writeAt (Path.Combine(dir, "Lib.fs")) "module Lib" editedAt
        let dll = writeAt (Path.Combine(dir, "Lib.dll")) "old" builtAt
        let finding = lib (DllOlderThanSource(dll, source))

        test <@ isStillStale finding @>

        writeAt dll.Path "new" (editedAt.AddSeconds 1.0) |> ignore
        test <@ not (isStillStale finding) @>

        File.Delete dll.Path
        test <@ isStillStale finding @>)

[<Fact>]
let ``a missing output counts until it exists`` () =
    withTempDir "stale-missing" (fun dir ->
        let dll = Path.Combine(dir, "Lib.dll")
        let finding = lib (DllMissing dll)

        test <@ isStillStale finding @>

        File.WriteAllText(dll, "built")
        test <@ not (isStillStale finding) @>)

[<Fact>]
let ``a pending copy counts until it holds the bytes of one of its origins`` () =
    withTempDir "stale-copy" (fun dir ->
        let origin = writeAt (Path.Combine(dir, "net10.dll")) "net10" editedAt
        let other = writeAt (Path.Combine(dir, "netstandard.dll")) "netstandard" editedAt
        let copy = writeAt (Path.Combine(dir, "copy.dll")) "before" builtAt
        let finding = lib (CopyPendingFromOrigin(origin, [ other.Path ], copy))

        test <@ isStillStale finding @>

        File.WriteAllText(copy.Path, "netstandard")
        test <@ not (isStillStale finding) @>

        // Two unreadable files are not two equal ones.
        File.Delete copy.Path
        File.Delete origin.Path
        test <@ isStillStale finding @>)

[<Fact>]
let ``a stale reference assembly counts until it holds what the compiler wrote`` () =
    withTempDir "stale-ref" (fun dir ->
        let intermediate = writeAt (Path.Combine(dir, "refint.dll")) "new api" editedAt
        let published = writeAt (Path.Combine(dir, "ref.dll")) "old api" builtAt
        let finding = lib (RefAssemblyStale(intermediate, published))

        test <@ isStillStale finding @>

        File.Copy(intermediate.Path, published.Path, true)
        test <@ not (isStillStale finding) @>)

[<Fact>]
let ``rechecking a refused resource drops what was rebuilt, and frees it when nothing is left`` () =
    withTempDir "stale-recheck" (fun dir ->
        let first = lib (DllMissing(Path.Combine(dir, "First.dll")))
        let secondDll = Path.Combine(dir, "Second.dll")
        let second = lib (DllMissing secondDll)
        let refused = Invalid(Unusable.StaleOutputs [ first; second ])

        test <@ SharedResourceState.recheck refused = refused @>

        File.WriteAllText(secondDll, "built")
        test <@ SharedResourceState.recheck refused = Invalid(Unusable.StaleOutputs [ first ]) @>

        File.WriteAllText(Path.Combine(dir, "First.dll"), "built")
        test <@ SharedResourceState.recheck refused = Ready @>

        // A build that failed left nothing on disk to ask.
        let failed = Invalid(Unusable.Failed "build failed: 1 errors")
        test <@ SharedResourceState.recheck failed = failed @>)

/// AUTOMATION-2043: each build's restore and per-project compile, read from its binary
/// log into `.fshw/build-timings.jsonl`, where a run record finds the builds inside it.
module FsHotWatch.Tests.BuildTimingsTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.BuildTimings

let private t0 = DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc)

let private build (ended: DateTime) (restore: int64 option) (compile: (string * int64) list) =
    { EndedAt = ended
      RestoreMs = restore
      Compile = compile |> List.map (fun (p, ms) -> { Project = p; Ms = ms }) }

let private freshFile () =
    let dir = FsHotWatch.TestRoots.TestRoot.freshPath "fshw-build-timings"
    Directory.CreateDirectory dir |> ignore
    Path.Combine(dir, ".fshw", "build-timings.jsonl")

[<Fact>]
let ``one build of several MSBuild invocations sums restores and each project's compiles`` () =
    let combined =
        combine
            t0
            [ build t0 (Some 300L) [ "Core", 1000L; "Web", 200L ]
              build t0 None [ "Web", 50L ]
              build t0 (Some 100L) [] ]

    test <@ combined = build t0 (Some 400L) [ "Core", 1000L; "Web", 250L ] @>
    test <@ (combine t0 [ build t0 None [] ]).RestoreMs = None @>

[<Fact>]
let ``a run finds the builds that ended inside it, and a damaged line costs only itself`` () =
    let path = freshFile ()
    let early = build (t0.AddMinutes -5.0) None [ "Old", 1L ]
    let inside = build (t0.AddMinutes 1.0) (Some 20L) [ "Core", 900L ]
    test <@ tryAppend path early = Ok() @>
    test <@ tryAppend path inside = Ok() @>
    File.AppendAllText(path, "{\"endedAt\":\"2026-11-30T09:0\n")
    test <@ within path t0 (t0.AddMinutes 2.0) = [ inside ] @>
    test <@ List.isEmpty (within (path + ".missing") t0 (t0.AddMinutes 2.0)) @>

[<Fact>]
let ``only the tail of a long file is read, and the line cut by the seek is skipped`` () =
    let path = freshFile ()
    let filler = build (t0.AddDays -1.0) None [ String('x', 2000), 1L ]

    for _ in 1 .. (int (TailBytes / 2000L) + 20) do
        tryAppend path filler |> ignore

    let last = build t0 None [ "Core", 5L ]
    tryAppend path last |> ignore
    test <@ FileInfo(path).Length > TailBytes @>
    test <@ within path (t0.AddDays -2.0) (t0.AddMinutes 1.0) |> List.last = last @>

[<Fact>]
let ``a file that is not a binary log is an error, not a throw`` () =
    let path = freshFile ()
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    let binlog = Path.ChangeExtension(path, ".binlog")
    File.WriteAllText(binlog, "not a binlog")
    test <@ Result.isError (ofBinlog t0 binlog) @>

[<Fact>]
let ``the build plugin reads every binlog of a build as one build, leaving out the unreadable`` () =
    let read (binlog: string) =
        match binlog with
        | "a.binlog" -> Ok(build t0 (Some 10L) [ "Core", 100L ])
        | "b.binlog" -> Ok(build t0 None [ "Core", 5L; "Web", 7L ])
        | _ -> Error "truncated"

    let attached = FsHotWatch.Build.BuildPlugin.SideLog.Attached "dir"

    test
        <@
            FsHotWatch.Build.BuildPlugin.buildTimingOf
                (fun _ -> [ "a.binlog"; "b.binlog"; "c.binlog" ])
                read
                t0
                attached = Some(build t0 (Some 10L) [ "Core", 105L; "Web", 7L ])
        @>

    test <@ FsHotWatch.Build.BuildPlugin.buildTimingOf (fun _ -> []) read t0 attached = None @>
    test <@ FsHotWatch.Build.BuildPlugin.buildTimingOf (fun _ -> [ "c.binlog" ]) read t0 attached = None @>

    test
        <@
            FsHotWatch.Build.BuildPlugin.buildTimingOf
                (fun _ -> [ "a.binlog" ])
                read
                t0
                (FsHotWatch.Build.BuildPlugin.SideLog.NotAttached "no dotnet") = None
        @>

[<Fact>]
let ``a build's timing sums Restore and each project's CoreCompile, and nothing else`` () =
    let run target project ms =
        { Target = target
          ProjectFile = $"/repo/%s{project}/%s{project}.fsproj"
          Ms = ms }

    let timing =
        timingOf
            t0
            [ run "Restore" "App" 120.4
              run "CoreCompile" "Lib" 900.0
              run "CoreCompile" "App" 300.0
              run "CoreCompile" "Lib" 100.0
              run "Build" "App" 5000.0 ]

    test <@ timing = build t0 (Some 120L) [ "Lib", 1000L; "App", 300L ] @>
    test <@ (timingOf t0 [ run "CoreCompile" "Lib" 1.0 ]).RestoreMs = None @>

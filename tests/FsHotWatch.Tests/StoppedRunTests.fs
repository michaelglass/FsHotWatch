/// A run that was stopped is no verdict on its inputs, so nothing stores it: the next run
/// of the same tree does the work again (FSHW-190). Each test drives a plugin twice over
/// unchanged inputs, through a host with a real task cache: the first run is stopped, or
/// answers, and the second shows whether the first was stored.
module FsHotWatch.Tests.StoppedRunTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.PluginHost
open FsHotWatch.ProcessHelper
open FsHotWatch.ProjectGraph
open FsHotWatch.Build
open FsHotWatch.Tests.TestHelpers

let private cachedHost (root: string) =
    PluginHost(
        Unchecked.defaultof<_>,
        root,
        taskCache = (FsHotWatch.TaskCache.InMemoryTaskCache() :> FsHotWatch.TaskCache.ITaskCache)
    )

/// The terminal status `plugin` reaches for one change of `file`.
let private runOnce (host: PluginHost) (plugin: string) (file: string) : PluginStatus =
    let verdict =
        beginAwaitStatusWith host plugin false (function
            | Completed _
            | PluginStatus.Failed _ -> true
            | _ -> false)

    host.EmitFileChanged(SourceChanged [ file ])
    test <@ verdict.Wait HangWaitMs @>
    verdict.Result

let private isGreen (status: PluginStatus) =
    match status with
    | Completed _ -> true
    | _ -> false

let private summaryOf (status: PluginStatus) =
    match status with
    | Completed(_, v)
    | PluginStatus.Failed(_, _, v) -> v.Summary
    | other -> failwith $"not terminal: %A{other}"

/// A script that does `first` on its first run and succeeds on every later one.
let private firstRunScript (dir: string) (first: string) : string =
    let script = Path.Combine(dir, "run.sh")
    let ran = Path.Combine(dir, "ran-once")
    File.WriteAllText(script, $"[ -e '%s{ran}' ] && exit 0\ntouch '%s{ran}'\n%s{first}\n")
    script

/// A build of `script`, whose budget starts at the script's first output: a machine that
/// starts the script late cannot stop it before it has said what the test is about.
let private buildOf (template: string option) (command: string) (args: string) (graph: ProjectGraph) =
    BuildPlugin.createArmedWith id true command args [] graph [] template [] (Some 1)

let private inScript (body: string) (check: PluginHost * string -> unit) =
    withTempDir "stopped-build" (fun dir ->
        let host = cachedHost dir
        host.RegisterHandler(buildOf None "sh" (firstRunScript dir body) (ProjectGraph()))
        check (host, Path.Combine(dir, "Lib.fs")))

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build killed at its budget is built again, not replayed`` () =
    inScript "echo compiling; exec sleep 60" (fun (host, file) ->
        let stopped = runOnce host "build" file
        test <@ not (isGreen stopped) @>
        let next = runOnce host "build" file
        test <@ isGreen next @>
        test <@ not ((summaryOf next).Contains "(cached)") @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build something else killed is built again, not replayed`` () =
    inScript "echo compiling; kill -TERM $$" (fun (host, file) ->
        test <@ not (isGreen (runOnce host "build" file)) @>
        test <@ isGreen (runOnce host "build" file) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build that was cancelled is built again, not replayed`` () =
    inScript "echo 'Attempting to cancel the build...'; exit 1" (fun (host, file) ->
        test <@ not (isGreen (runOnce host "build" file)) @>
        test <@ isGreen (runOnce host "build" file) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build whose tool is not restored is built again, not replayed`` () =
    inScript "echo 'Run \"dotnet tool restore\" to make the \"gen\" command available.'; exit 1" (fun (host, file) ->
        test <@ not (isGreen (runOnce host "build" file)) @>
        test <@ isGreen (runOnce host "build" file) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a build that could not start is built again, not replayed`` () =
    withTempDir "unstarted-build" (fun dir ->
        let command = Path.Combine(dir, "build.sh")
        let host = cachedHost dir
        host.RegisterHandler(buildOf None command "" (ProjectGraph()))
        let file = Path.Combine(dir, "Lib.fs")
        test <@ not (isGreen (runOnce host "build" file)) @>
        File.WriteAllText(command, "#!/bin/sh\nexit 0\n")
        File.SetUnixFileMode(command, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        test <@ isGreen (runOnce host "build" file) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a compile error is still replayed`` () =
    // The control: the second run of the script would pass, so a red here is the stored one.
    inScript "echo 'Lib.fs(1,1): error FS0001: Bad type'; exit 1" (fun (host, file) ->
        test <@ not (isGreen (runOnce host "build" file)) @>
        let next = runOnce host "build" file
        test <@ not (isGreen next) @>
        test <@ (summaryOf next).Contains "(cached)" @>)

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("echo compiling; exec sleep 60")>]
[<InlineData("echo compiling; kill -TERM $$")>]
let ``a template build with a root that was stopped is built again, not replayed`` (body: string) =
    withTempDir "stopped-template" (fun dir ->
        let source = Path.Combine(dir, "src", "Lib.fs")
        let graph = ProjectGraph()

        graph.RegisterProject(
            AbsProjectPath.create (Path.Combine(dir, "src", "Lib.fsproj")),
            [ AbsFilePath.create source ],
            []
        )

        let script = firstRunScript dir body
        let host = cachedHost dir
        host.RegisterHandler(buildOf (Some $"sh %s{script}") "should-not-run" "" graph)
        test <@ not (isGreen (runOnce host "build" source)) @>
        test <@ isGreen (runOnce host "build" source) @>)

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("exec sleep 60")>]
[<InlineData("kill -TERM $$")>]
[<InlineData("echo 'Run \"dotnet tool restore\" to make the \"gen\" command available.'; exit 1")>]
let ``a file command that was stopped runs again, not replayed`` (body: string) =
    withTempDir "stopped-command" (fun dir ->
        // Outside the command's directory: a file it writes there would change its key.
        withTempDir "stopped-command-script" (fun scripts ->
            let script = firstRunScript scripts body
            let host = cachedHost dir

            host.RegisterHandler(
                FsHotWatch.FileCommand.FileCommandPlugin.createWith
                    (fun command args workDir env bounds ->
                        // The script's own marker, not the clock, says it has started.
                        runProcess
                            command
                            args
                            workDir
                            env
                            (bounds
                             |> ProcessBounds.armedWhen (fun _ -> File.Exists(Path.Combine(scripts, "ran-once")))))
                    Threading.Thread.Sleep
                    (PluginName.create "stopped-cmd")
                    { FilePattern = Some(fun f -> f.EndsWith ".fsx")
                      AfterTests = None }
                    "sh"
                    script
                    dir
                    (Some 1)
            )

            let file = Path.Combine(dir, "a.fsx")
            File.WriteAllText(file, "1")
            test <@ not (isGreen (runOnce host "stopped-cmd" file)) @>
            test <@ isGreen (runOnce host "stopped-cmd" file) @>))

[<Theory(Timeout = SyncHangBackstopMs)>]
[<InlineData("budget")>]
[<InlineData("signal")>]
[<InlineData("not restored")>]
let ``a format check whose tool gave no answer runs again, not replayed`` (stop: string) =
    let first =
        match stop with
        | "budget" -> TimedOut(TimeSpan.FromSeconds 1.0, ProcessOutput.Drained "", KillOutcome.Killed)
        | "signal" -> ProcessOutcome.Failed(143, ProcessOutput.Drained "")
        | _ -> ProcessOutcome.Failed(1, ProcessOutput.Drained "Run \"dotnet tool restore\" to make it available.")

    withTempDir "stopped-format" (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, ".config")) |> ignore

        File.WriteAllText(
            Path.Combine(dir, ".config", "dotnet-tools.json"),
            """{ "version": 1, "isRoot": true, "tools": { "fantomas": { "version": "9.9.9", "commands": ["fantomas"] } } }"""
        )

        let file = Path.Combine(dir, "A.fs")
        File.WriteAllText(file, "module A\n\nlet x = 1\n")
        let mutable outcomes = [ first ]
        let host = cachedHost dir

        host.RegisterHandler(
            FsHotWatch.Fantomas.FormatCheckPlugin.createFormatCheckWith
                (fun _ _ _ _ ->
                    match outcomes with
                    | next :: rest ->
                        outcomes <- rest
                        next
                    | [] -> Succeeded(ProcessOutput.Drained ""))
                dir
                None
        )

        test <@ not (isGreen (runOnce host "format-check" file)) @>
        test <@ isGreen (runOnce host "format-check" file) @>)

/// FSHW-208: what a cold daemon asks the compiler. A Thellma worker's cold scan started 12,813
/// checks for 3,973 files: beside a build that was still writing the outputs they read, and
/// again for every saved file's dependents although nothing they read had changed since.
module FsHotWatch.Tests.ColdStartChecksTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FSharp.Compiler.CodeAnalysis
open FsHotWatch
open FsHotWatch.Daemon
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.Tests.TestHelpers
open Ionide.ProjInfo

/// A workspace whose evaluation loads exactly these projects, at once.
type private FixedLoader(projects: Types.ProjectOptions list) =
    let notifications = Event<Types.WorkspaceProjectState>()

    interface IWorkspaceLoader with
        member _.LoadProjects(_projectPaths) = projects :> seq<_>
        member _.LoadProjects(_projectPaths, _customProperties, _binaryLog) = projects :> seq<_>
        member _.LoadSln(_solutionPath) = projects :> seq<_>
        member _.LoadSln(_solutionPath, _customProperties, _binaryLog) = projects :> seq<_>

        [<CLIEvent>]
        member _.Notifications = notifications.Publish

let private loadedProject (project: string) sources (references: string list) output : Types.ProjectOptions =
    { ProjectId = None
      ProjectFileName = project
      TargetFramework = "net10.0"
      SourceFiles = sources
      OtherOptions = []
      ReferencedProjects =
        [ for reference in references ->
              { RelativePath = reference
                ProjectFileName = reference
                TargetFramework = "net10.0" } ]
      PackageReferences = []
      LoadTime = DateTime.UtcNow
      TargetPath = output
      TargetRefPath = None
      ProjectOutputType = Types.ProjectOutputType.Library
      ProjectSdkInfo =
        { IsTestProject = false
          Configuration = "Debug"
          IsPackable = false
          TargetFramework = "net10.0"
          TargetFrameworkIdentifier = ".NETCoreApp"
          TargetFrameworkVersion = "v10.0"
          MSBuildAllProjects = []
          MSBuildToolsVersion = "Current"
          ProjectAssetsFile = ""
          RestoreSuccess = true
          Configurations = [ "Debug" ]
          TargetFrameworks = [ "net10.0" ]
          RunArguments = None
          RunCommand = None
          IsPublishable = None }
      Items = []
      Properties = []
      CustomProperties = []
      AllProperties = Map.empty
      AllItems = Map.empty
      Analyzers = [] }

/// `Lib` (One.fs, Two.fs, Extra.fs), `App` (Use.fs), which references it, and `Other` (Other.fs), which
/// references nothing, on a watching daemon with check records on.
type private Cold =
    {
        Daemon: Daemon
        One: string
        Two: string
        Extra: string
        /// Lib's output, which App's checks read. Nothing has written it when the test starts.
        LibDll: string
        App: FSharpProjectOptions
        /// The file each question for the compiler was about, in order.
        Asked: ConcurrentQueue<string>
        /// Holds the compiler's answer about a file until the task completes.
        Hold: ConcurrentDictionary<string, Task>
        /// How many more times the compiler aborts its check of a file.
        Aborts: ConcurrentDictionary<string, int>
        /// Deliver a saved file's event as the watcher would.
        Save: string -> string -> unit
    }

let private withCold (name: string) (body: Cold -> unit) =
    withTempDir name (fun root ->
        let source project file (text: string) =
            let path = Path.Combine(root, "src", project, file)
            Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
            File.WriteAllText(path, text)
            path

        let projectOf name =
            let path = source name $"%s{name}.fsproj" "<Project Sdk=\"Microsoft.NET.Sdk\" />"
            let assets = DepsFreshness.assetsPath path
            Directory.CreateDirectory(Path.GetDirectoryName assets) |> ignore
            File.WriteAllText(assets, "{}")
            path

        // Unique, so no other run's record answers for them in the box-wide store.
        let one =
            source "Lib" "One.fs" $"module One\n// %O{Guid.NewGuid()}\nlet one () : int = 1\n"

        let two = source "Lib" "Two.fs" "module Two\nlet two () : int = One.one () + 1\n"
        let extra = source "Lib" "Extra.fs" "module Extra\nlet extra () : int = 5\n"
        let useFile = source "App" "Use.fs" "module Use\nlet three () = Two.two ()\n"

        let other =
            source "Other" "Other.fs" $"module Other\n// %O{Guid.NewGuid()}\nlet other = 4\n"

        let checker = Daemon.createChecker ()

        let scriptOptions, _ =
            scriptProjectOptions (checker, one, FSharp.Compiler.Text.SourceText.ofString (File.ReadAllText one))
            |> Async.RunSynchronously

        let libDll = Path.Combine(root, "src", "Lib", "bin", "Lib.dll")

        let options name sources (references: (string * FSharpProjectOptions) list) =
            { scriptOptions with
                ProjectFileName = projectOf name
                SourceFiles = Array.ofList sources
                OtherOptions =
                    Array.append
                        (scriptOptions.OtherOptions |> Array.filter (fun o -> not (o.EndsWith ".fs")))
                        [| for output, _ in references -> $"-r:%s{output}" |]
                ReferencedProjects =
                    [| for output, referenced in references ->
                           FSharpReferencedProject.FSharpReference(output, referenced) |]
                UseScriptResolutionRules = false }

        let lib = options "Lib" [ one; two; extra ] []
        let app = options "App" [ useFile ] [ libDll, lib ]
        let otherOptions = options "Other" [ other ] []

        let loader =
            FixedLoader(
                [ loadedProject lib.ProjectFileName [ one; two; extra ] [] libDll
                  loadedProject
                      app.ProjectFileName
                      [ useFile ]
                      [ lib.ProjectFileName ]
                      (Path.Combine(root, "src", "App", "bin", "App.dll"))
                  loadedProject
                      otherOptions.ProjectFileName
                      [ other ]
                      []
                      (Path.Combine(root, "src", "Other", "bin", "Other.dll")) ]
            )

        let callback = ref ignore

        let watcher: Daemon.WatcherFactory =
            fun _ onChange _ _ _ ->
                callback.Value <- onChange

                { Mode = Watcher.WatcherMode.NativeEvents
                  Disposables = [] }

        use daemon =
            Daemon.createWithWorkspaceLoaderAndWatcher
                checker
                root
                { watchingDaemonOptions with
                    CheckRecords = true }
                loader
                (fun _ -> [ lib; app; otherOptions ])
                watcher

        let asked = ConcurrentQueue<string>()
        let hold = ConcurrentDictionary<string, Task>()
        let aborts = ConcurrentDictionary<string, int>()

        daemon.Pipeline.AskThrough(fun checker path snapshot ->
            async {
                asked.Enqueue(Path.GetFileName path)

                match hold.TryGetValue(Path.GetFileName path) with
                | true, released -> do! Async.AwaitTask released
                | false, _ -> ()

                let! parsed, answer = ProjectSnapshots.parseAndCheck checker path snapshot

                match aborts.TryGetValue(Path.GetFileName path) with
                | true, left when left > 0 ->
                    aborts[Path.GetFileName path] <- left - 1
                    return parsed, FSharpCheckFileAnswer.Aborted
                | _ -> return parsed, answer
            })

        try
            body
                { Daemon = daemon
                  One = one
                  Two = two
                  Extra = extra
                  LibDll = libDll
                  App = app
                  Asked = asked
                  Hold = hold
                  Aborts = aborts
                  Save =
                    fun file text ->
                        File.WriteAllText(file, text)
                        callback.Value(SourceChanged [ file ]) }
        finally
            waitUntil (fun () -> not daemon.Host.WorkSnapshot.IsBusy) 30000)

/// How often each file was asked about, by name.
let private counts (asked: string seq) =
    asked |> Seq.countBy id |> Seq.sort |> List.ofSeq

/// Stands in for the build plugin: each run waits for `release`, then writes Lib.dll. It works
/// inside its own event and never reports `Running`, as a build plugin that is still examining
/// its outputs has not yet: the worker's build took longer than the scan's 200 ms look.
let private build (release: Task) (started: TaskCompletionSource) (libDll: string) : PluginHandler<unit, unit> =
    { Name = PluginName.create "build"
      Init = ()
      Update =
        fun _ state event ->
            async {
                match event with
                | FileChanged(SourceChanged _) ->
                    started.TrySetResult() |> ignore
                    do! Async.AwaitTask release
                    Directory.CreateDirectory(Path.GetDirectoryName libDll) |> ignore
                    File.WriteAllText(libDll, "built")
                    // Older than the sources, so the compiler reads those and not these bytes.
                    File.SetLastWriteTimeUtc(libDll, DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                | _ -> ()

                return state
            }
      Commands = []
      Subscriptions = Set.ofList [ SubscribeFileChanged ]
      CacheKey = None
      PrepareCommit = None
      Teardown = None }

let private signal () =
    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

[<WallClock("negative window: asserts that no check starts while it waits; load only delays checks, so it can hide a defect on a slow box but cannot fail a correct one (docs/wall-clock-bounds.md rule 3)")>]
[<Fact(Timeout = 180000)>]
let ``a cold scan beside a running build checks nothing until it ends, then each file once, and files every record``
    ()
    =
    withCold "cold-start-build" (fun cold ->
        let release, started = signal (), signal ()
        cold.Daemon.RegisterHandler(build release.Task started cold.LibDll)
        let scan = Async.StartAsTask(cold.Daemon.ScanAll())

        try
            test <@ started.Task.Wait(TimeSpan.FromSeconds 60.0) @>
            Task.Delay(2500).Wait()
            test <@ cold.Asked.IsEmpty @>
        finally
            release.TrySetResult() |> ignore

        scan.Wait()
        waitUntil (fun () -> not cold.Daemon.Host.WorkSnapshot.IsBusy) 60000

        test <@ counts cold.Asked = [ "Extra.fs", 1; "One.fs", 1; "Other.fs", 1; "Two.fs", 1; "Use.fs", 1 ] @>
        test <@ cold.Daemon.Pipeline.PendingRecordCount = 0 @>
        // The record is under the key a later daemon computes: the one with the build's output.
        test <@ cold.Daemon.Pipeline.ReplayProject cold.App |> List.forall _.Outputs.IsSome @>)

[<Fact(Timeout = 180000)>]
let ``files saved while a cold scan runs restart only the checks that read them, each once after the last save`` () =
    withCold "cold-start-save" (fun cold ->
        // The compiler holds its answer about One.fs, so One.fs has no record and nothing after
        // it can be filed: the worker's daemon was held up this way for all of its life.
        let releaseOne, releaseTwo = signal (), signal ()
        cold.Hold["One.fs"] <- releaseOne.Task
        let seals = ConcurrentQueue<BatchChecked>()

        cold.Daemon.RegisterHandler
            { Name = PluginName.create "seal-recorder"
              Init = ()
              Update =
                fun _ state event ->
                    async {
                        match event with
                        | BatchChecked batch -> seals.Enqueue batch
                        | _ -> ()

                        return state
                    }
              Commands = []
              Subscriptions = Set.ofList [ SubscribeBatchChecked ]
              CacheKey = None
              PrepareCommit = None
              Teardown = None }

        let scan = Async.StartAsTask(cold.Daemon.ScanAll())

        try
            // Every check the scan can start before One.fs is answered: App waits for Lib.
            waitUntil (fun () -> cold.Asked.Count = 4 && cold.Daemon.Pipeline.PendingRecordCount = 3) 60000
            cold.Hold["Two.fs"] <- releaseTwo.Task
            cold.Save cold.Two "module Two\nlet two () : string = string (One.one ())\n"
            waitUntil (fun () -> cold.Asked.Count = 5) 60000
            // The first save's batch is under way when the second comes, so its checks of the
            // files after Two.fs read both saves, and the second batch has nothing left to ask.
            cold.Save cold.Extra "module Extra\nlet extra () : int = 6\n"
            let beforeLastSave = cold.Asked.Count
            releaseTwo.SetResult()
            waitUntil (fun () -> seals.Count = 2) 60000
            test <@ cold.Asked |> Seq.skip beforeLastSave |> counts = [ "Extra.fs", 1; "Use.fs", 1 ] @>
        finally
            releaseTwo.TrySetResult() |> ignore
            releaseOne.TrySetResult() |> ignore

        scan.Wait()
        waitUntil (fun () -> not cold.Daemon.Host.WorkSnapshot.IsBusy) 60000
        // The scan reached App only now. Its question about Use.fs was answered already.
        test <@ counts cold.Asked = [ "Extra.fs", 2; "One.fs", 1; "Other.fs", 1; "Two.fs", 2; "Use.fs", 1 ] @>
        test <@ cold.Daemon.Pipeline.PendingRecordCount = 0 @>)

/// A build plugin whose every run waits for `Release run`, by its number from 1, then writes
/// Lib.dll with that number. `Runs` counts the runs that began.
type private HeldBuilds(libDll: string) =
    let releases = ConcurrentDictionary<int, TaskCompletionSource>()
    let runs = ref 0

    let releaseOf run =
        releases.GetOrAdd(run, fun _ -> signal ())

    member _.Runs = Threading.Volatile.Read &runs.contents

    member _.Release(run: int) =
        (releaseOf run).TrySetResult() |> ignore

    /// Release every run up to one no test reaches, so a failed test still ends.
    member this.ReleaseAll() =
        for run in 1..20 do
            this.Release run

    member _.Handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "build"
          Init = ()
          Update =
            fun _ state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged _) ->
                        let run = Threading.Interlocked.Increment &runs.contents
                        do! Async.AwaitTask (releaseOf run).Task
                        Directory.CreateDirectory(Path.GetDirectoryName libDll) |> ignore
                        File.WriteAllText(libDll, $"built %d{run}")
                        // Older than the sources, so the compiler reads those and not these bytes.
                        File.SetLastWriteTimeUtc(libDll, DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          CacheKey = None
          PrepareCommit = None
          Teardown = None }

/// What a plugin of the session is told, in order.
type private Told() =
    let edits = ConcurrentQueue<string list>()
    let seals = ConcurrentQueue<BatchChecked>()
    let published = ConcurrentQueue<string * string>()

    /// The files of each `SourceChanged` event, by name.
    member _.Edits = List.ofSeq edits
    member _.Seals = List.ofSeq seals
    /// Each `FileChecked`: the file's name and the source it answers for.
    member _.Published = List.ofSeq published

    member _.Handler: PluginHandler<unit, unit> =
        { Name = PluginName.create "told"
          Init = ()
          Update =
            fun _ state event ->
                async {
                    match event with
                    | FileChanged(SourceChanged files) -> edits.Enqueue(files |> List.map Path.GetFileName)
                    | FileChecked result ->
                        published.Enqueue(Path.GetFileName(AbsFilePath.value result.File), result.Source)
                    | BatchChecked batch -> seals.Enqueue batch
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged; SubscribeFileChecked; SubscribeBatchChecked ]
          CacheKey = None
          PrepareCommit = None
          Teardown = None }

let private editSeals (told: Told) =
    told.Seals |> List.filter (fun seal -> seal.Trigger <> BootScan)

/// Save Two.fs, and wait until the session was told of it and the edit's batch has ended.
let private saveTwo (cold: Cold) (told: Told) (text: string) =
    let before = told.Edits.Length
    cold.Save cold.Two text
    waitUntil (fun () -> told.Edits.Length > before) 60000
    waitUntil (fun () -> not (List.contains "changes" (cold.Daemon.Host.BusyPluginNames()))) 60000
    test <@ List.contains "Two.fs" (List.last told.Edits) @>

[<Fact(Timeout = 180000)>]
let ``files saved twice beside a cold scan and a running build are announced at once and each checked once, after the build``
    ()
    =
    withCold "cold-start-saves-build" (fun cold ->
        let builds, told = HeldBuilds cold.LibDll, Told()
        cold.Daemon.RegisterHandler builds.Handler
        cold.Daemon.RegisterHandler told.Handler
        let scan = Async.StartAsTask(cold.Daemon.ScanAll())
        let last = "module Two\nlet two () : string = string (One.one ())\n"

        try
            waitUntil (fun () -> builds.Runs = 1) 60000
            saveTwo cold told "module Two\nlet two () : int = One.one () + 2\n"
            saveTwo cold told last
            // Both batches have ended, the build has not, and nobody asked the compiler.
            test <@ builds.Runs = 1 @>
            test <@ cold.Asked.IsEmpty @>
        finally
            builds.ReleaseAll()

        scan.Wait()
        waitUntil (fun () -> not cold.Daemon.Host.WorkSnapshot.IsBusy) 60000
        test <@ counts cold.Asked = [ "Extra.fs", 1; "One.fs", 1; "Other.fs", 1; "Two.fs", 1; "Use.fs", 1 ] @>
        test <@ told.Published |> List.filter (fst >> (=) "Two.fs") = [ "Two.fs", last ] @>
        test <@ cold.Daemon.Pipeline.PendingRecordCount = 0 @>

        // The edits keep a seal of their own, before the scan's.
        test
            <@ told.Seals |> List.map (fun seal -> seal.Trigger = BootScan, seal.Files.Length) = [ false, 3; true, 5 ] @>)

[<Fact(Timeout = 180000)>]
let ``a file saved after the scan checked it is checked again once, after the build the save set off`` () =
    withCold "cold-start-save-later" (fun cold ->
        let builds, told = HeldBuilds cold.LibDll, Told()
        cold.Daemon.RegisterHandler builds.Handler
        cold.Daemon.RegisterHandler told.Handler
        let releaseOne = signal ()
        // One.fs is held, so App waits for Lib and the scan is still under way at the save.
        cold.Hold["One.fs"] <- releaseOne.Task
        builds.Release 1
        let scan = Async.StartAsTask(cold.Daemon.ScanAll())
        let last = "module Two\nlet two () : string = string (One.one ())\n"

        try
            waitUntil (fun () -> told.Published.Length = 3) 60000
            saveTwo cold told last
            waitUntil (fun () -> builds.Runs = 2) 60000
            releaseOne.SetResult()
            waitUntil (fun () -> told.Published.Length = 4) 60000
            // The scan went on to App, whose check waits for the save's build as the batch's would.
            test <@ counts cold.Asked = [ "Extra.fs", 1; "One.fs", 1; "Other.fs", 1; "Two.fs", 1 ] @>
        finally
            releaseOne.TrySetResult() |> ignore
            builds.ReleaseAll()

        scan.Wait()
        waitUntil (fun () -> not cold.Daemon.Host.WorkSnapshot.IsBusy) 60000
        let asked = counts cold.Asked
        // Use.fs is checked with the scan's other files, and its answer then holds.
        test <@ asked = [ "Extra.fs", 2; "One.fs", 1; "Other.fs", 1; "Two.fs", 2; "Use.fs", 1 ] @>
        test <@ told.Published |> List.filter (fst >> (=) "Two.fs") |> List.last = ("Two.fs", last) @>

        // The scan's own figures count each file once.
        let sample =
            ScanMetrics.readSeries (ScanMetrics.recordPath cold.Daemon.RepoRoot)
            |> List.last

        test <@ (sample.FilesChecked, sample.FilesUnchecked) = (5, 0) @>)

[<Fact(Timeout = 180000)>]
let ``a file left to a scan that fails is checked by a change batch`` () =
    withCold "cold-start-scan-fails" (fun cold ->
        let builds, told = HeldBuilds cold.LibDll, Told()
        cold.Daemon.RegisterHandler builds.Handler
        cold.Daemon.RegisterHandler told.Handler
        cold.Daemon.HoldScanPublications(fun _ -> failwith "the scan fails here")
        let scan = Async.StartAsTask(cold.Daemon.ScanAll())
        let last = "module Two\nlet two () : int = One.one () + 2\n"

        try
            waitUntil (fun () -> builds.Runs = 1) 60000
            saveTwo cold told last
            test <@ cold.Asked.IsEmpty @>
        finally
            builds.ReleaseAll()

        raises<exn> <@ scan.Wait() @>
        waitUntil (fun () -> not (List.isEmpty (editSeals told))) 60000
        test <@ told.Published |> List.filter (fst >> (=) "Two.fs") = [ "Two.fs", last ] @>)

/// What a scan of `cold` counted unchecked, in its own record and live, as the verdict counts.
let private uncheckedAfterScan (cold: Cold) =
    cold.Daemon.ScanAll() |> Async.RunSynchronously
    waitUntil (fun () -> not cold.Daemon.Host.WorkSnapshot.IsBusy) 60000

    let sample =
        ScanMetrics.readSeries (ScanMetrics.recordPath cold.Daemon.RepoRoot)
        |> List.last

    sample.FilesUnchecked,
    cold.Daemon.LiveCoverage()
    |> snd
    |> List.map (AbsFilePath.value >> Path.GetFileName)

[<Fact(Timeout = 180000)>]
let ``a check the compiler aborts every time is unchecked to the scan and to the verdict`` () =
    // AUTOMATION-1575: the scan said `unchecked 0` beside a verdict of one unchecked file.
    withCold "cold-start-aborted" (fun cold ->
        cold.Aborts["Other.fs"] <- Int32.MaxValue
        test <@ uncheckedAfterScan cold = (1, [ "Other.fs" ]) @>)

[<Fact(Timeout = 180000)>]
let ``a check the compiler aborts once is made again`` () =
    withCold "cold-start-aborted-once" (fun cold ->
        cold.Aborts["Other.fs"] <- 1
        test <@ uncheckedAfterScan cold = (0, []) @>
        test <@ cold.Asked |> Seq.filter ((=) "Other.fs") |> Seq.length = 2 @>)

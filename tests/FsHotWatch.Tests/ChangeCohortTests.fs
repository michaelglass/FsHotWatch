/// AUTOMATION-1562: a watcher event the daemon took in must lead to a check. Two ways it did
/// not: a real edit that shared its event with a preprocessor's own write was dropped as that
/// write's echo, and a change batch that failed was forgotten, though its bytes were already
/// recorded as seen.
module FsHotWatch.Tests.ChangeCohortTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open Xunit
open Swensen.Unquote
open Ionide.ProjInfo
open FsHotWatch.Daemon
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.Tests.TestHelpers

/// Loads no project; runs `onLoad` on each evaluation.
type private ScriptedLoader(onLoad: unit -> unit) =
    let notifications = Event<Types.WorkspaceProjectState>()
    let loads = ref 0

    member _.Loads = Volatile.Read(&loads.contents)

    member private _.Load() : seq<Types.ProjectOptions> =
        Interlocked.Increment(&loads.contents) |> ignore
        onLoad ()
        Seq.empty

    interface IWorkspaceLoader with
        member this.LoadProjects(_projectPaths) = this.Load()
        member this.LoadProjects(_projectPaths, _customProperties, _binaryLog) = this.Load()
        member this.LoadSln(_solutionPath) = this.Load()
        member this.LoadSln(_solutionPath, _customProperties, _binaryLog) = this.Load()

        [<CLIEvent>]
        member _.Notifications = notifications.Publish

/// A watching daemon whose file events the test delivers by hand.
[<NoComparison; NoEquality>]
type private Driven =
    {
        Daemon: Daemon
        Deliver: FileChangeKind -> unit
        /// Every change the plugins were told of, in order.
        Dispatched: ConcurrentQueue<FileChangeKind>
    }

    /// Wait until every change delivered so far has been dealt with.
    member this.Settle() =
        waitUntilOr
            "the daemon must settle every delivered change"
            (fun () -> not this.Daemon.Host.WorkSnapshot.IsBusy)
            30000

    /// How the last change batch failed, if it did.
    member this.BatchFailure: string option =
        this.Daemon.Host.WorkSnapshot.OperationFaults
        |> List.tryPick (fun (name, failure) -> if name = "changes" then Some failure.Message else None)

let private withDriven
    (root: string)
    (options: Daemon.DaemonOptions)
    (loader: IWorkspaceLoader)
    (body: Driven -> unit)
    =
    let callback = ref None

    let watcher: Daemon.WatcherFactory =
        fun _ onChange _ _ _ ->
            callback.Value <- Some onChange

            { Mode = FsHotWatch.Watcher.WatcherMode.NativeEvents
              Disposables = [] }

    use daemon =
        Daemon.createWithWorkspaceLoaderAndWatcher sharedChecker.Value root options loader (fun _ -> []) watcher

    let dispatched = ConcurrentQueue<FileChangeKind>()

    daemon.RegisterHandler
        { Name = PluginName.create "dispatch-recorder"
          Init = ()
          Update =
            fun _ state event ->
                async {
                    match event with
                    | FileChanged change -> dispatched.Enqueue change
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.ofList [ SubscribeFileChanged ]
          CacheKey = None
          PrepareCommit = None
          Teardown = None }

    body
        { Daemon = daemon
          Deliver = Option.get callback.Value
          Dispatched = dispatched }

let private write (root: string) (relative: string) (text: string) =
    let path = Path.Combine(root, relative)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)
    path

// === A preprocessor's echo ===

let private saved = "module Lib\nlet x=1\n"
let private formatted = "module Lib\nlet x = 1\n"

/// A daemon whose formatter rewrote `saved` to `formatted` in the batch of the first save. No
/// event for that rewrite has arrived yet.
let private withFormattedSave (body: Driven -> string -> unit) =
    withTempDir "cohort-echo" (fun root ->
        let source = write root "src/Lib.fs" saved

        withDriven root watchingDaemonOptions (ScriptedLoader ignore) (fun driven ->
            driven.Daemon.RegisterPreprocessor(
                { new FsHotWatch.Plugin.IFsHotWatchPreprocessor with
                    member _.Name = "formatter"

                    member _.Process (repoFiles: FsHotWatch.RepoFiles.RepoFile list) _ =
                        let rewrites = File.Exists source && File.ReadAllText source = saved

                        if rewrites then
                            File.WriteAllText(source, formatted)

                        Ok
                            { Modified = (if rewrites then [ source ] else [])
                              Considered = repoFiles.Length
                              Failures = []
                              Evidence = "formatter" }

                    member _.Dispose() = () }
            )

            driven.Deliver(SourceChanged [ source ])
            driven.Settle()
            test <@ List.ofSeq driven.Dispatched = [ SourceChanged [ source ] ] @>
            test <@ File.ReadAllText source = formatted @>
            driven.Dispatched.Clear()
            body driven source))

[<Fact(Timeout = 60000)>]
let ``the echo of a preprocessor's own rewrite is not checked again`` () =
    withFormattedSave (fun driven source ->
        // The kernel may name one write more than once.
        for _ in 1..2 do
            driven.Deliver(SourceChanged [ source ])
            driven.Settle()

        test <@ driven.Dispatched.IsEmpty @>)

[<Fact(Timeout = 60000)>]
let ``an edit that shares its event with a preprocessor's echo is checked`` () =
    withFormattedSave (fun driven source ->
        // Written before the echo arrived, so one event stands for both writes.
        File.WriteAllText(source, "module Lib\nlet x = 2\n")
        driven.Deliver(SourceChanged [ source ])
        driven.Settle()
        test <@ List.ofSeq driven.Dispatched = [ SourceChanged [ source ] ] @>)

[<Fact(Timeout = 60000)>]
let ``putting back the bytes a preprocessor rewrote is an edit`` () =
    // The bytes of the save, before the formatter: seen once, but no longer what was checked.
    withFormattedSave (fun driven source ->
        driven.Deliver(SourceChanged [ source ])
        driven.Settle()
        driven.Dispatched.Clear()
        File.WriteAllText(source, saved)
        driven.Deliver(SourceChanged [ source ])
        driven.Settle()
        test <@ List.ofSeq driven.Dispatched = [ SourceChanged [ source ] ] @>)

[<Fact(Timeout = 60000)>]
let ``deleting a file a preprocessor rewrote is a change`` () =
    withFormattedSave (fun driven source ->
        File.Delete source
        driven.Deliver(SourceChanged [ source ])
        driven.Settle()
        test <@ List.ofSeq driven.Dispatched = [ SourceChanged [ source ] ] @>)

// === A failed batch ===

/// A daemon over `projects` unrestored projects on a machine where a restore cannot start. A
/// restore is tried once per project, and the first that cannot start fails the batch that
/// asked: the first `projects` batches fail after they admitted their changes, and no later one.
let private withFailingRestores (projects: int) (body: Driven -> ScriptedLoader -> string -> unit) =
    withTempDir "cohort-failed" (fun root ->
        for n in 1..projects do
            write root $"src/P%d{n}/P%d{n}.fsproj" "<Project />" |> ignore

        let loader = ScriptedLoader ignore

        let options =
            { watchingDaemonOptions with
                Restore = fun _ _ -> failwith "no restore can start here" }

        withDriven root options loader (fun driven -> body driven loader root))

let private failedToRestore (driven: Driven) =
    driven.BatchFailure |> Option.exists _.Contains("no restore can start here")

[<Fact(Timeout = 90000)>]
let ``a change batch that fails is evaluated again when the same bytes are reported`` () =
    withFailingRestores 1 (fun driven loader root ->
        let props = write root "src/P1/Shared.props" "<Project />"
        driven.Deliver(ProjectChanged [ props ])
        driven.Settle()
        test <@ failedToRestore driven @>
        test <@ loader.Loads = 0 && driven.Dispatched.IsEmpty @>

        driven.Deliver(ProjectChanged [ props ])
        driven.Settle()
        test <@ loader.Loads = 1 @>
        test <@ List.ofSeq driven.Dispatched = [ ProjectChanged [ props ] ] @>
        test <@ driven.BatchFailure = None @>

        // Evaluated, it is owed no longer.
        driven.Dispatched.Clear()
        driven.Deliver(ProjectChanged [ props ])
        driven.Settle()
        test <@ loader.Loads = 1 && driven.Dispatched.IsEmpty @>)

[<Fact(Timeout = 90000)>]
let ``changes of several failed batches all run with the next change`` () =
    withFailingRestores 2 (fun driven _ root ->
        let props = write root "src/P1/Shared.props" "<Project />"
        let targets = write root "src/P1/Shared.targets" "<Project />"
        let source = write root "src/P1/Lib.fs" "module Lib\n"

        for input in [ props; targets ] do
            driven.Deliver(ProjectChanged [ input ])
            driven.Settle()
            test <@ failedToRestore driven @>

        driven.Deliver(SourceChanged [ source ])
        driven.Settle()

        let told =
            driven.Dispatched
            |> Seq.collect (function
                | ProjectChanged files
                | SourceChanged files -> files
                | SolutionChanged -> [])
            |> Set.ofSeq

        test <@ told = Set.ofList [ props; targets; source ] @>
        test <@ driven.BatchFailure = None @>)

// A `.fsproj` is also recorded as loaded by the batch's own re-discovery, before its deadline.
[<Theory(Timeout = 90000)>]
[<InlineData("src/Lib/Shared.props")>]
[<InlineData("src/Lib/Lib.fsproj")>]
let ``a change batch that outlives its deadline is evaluated again`` (relative: string) =
    withTempDir "cohort-deadline" (fun root ->
        let input = write root relative "<Project />"
        // The deadlines armed so far, latest first; the test fires them by hand.
        let deadlines = ConcurrentStack<unit -> unit>()

        let options =
            { watchingDaemonOptions with
                Restore =
                    fun _ _ -> FsHotWatch.ProcessHelper.Succeeded(FsHotWatch.ProcessHelper.ProcessOutput.Drained "")
                ScheduleDeadline =
                    fun _ expire ->
                        deadlines.Push expire

                        { new IDisposable with
                            member _.Dispose() = () } }

        use entered = new ManualResetEventSlim(false)
        use release = new ManualResetEventSlim(false)

        let loader =
            ScriptedLoader(fun () ->
                entered.Set()
                release.Wait(TimeSpan.FromSeconds 60.0) |> ignore)

        withDriven root options loader (fun driven ->
            driven.Deliver(ProjectChanged [ input ])
            Assert.True(entered.Wait(TimeSpan.FromSeconds 30.0), "the batch must reach its evaluation")

            match deadlines.TryPop() with
            | true, expire -> expire ()
            | _ -> failwith "the running batch must have armed a deadline"

            waitUntilOr "the deadline must fail the batch" (fun () -> driven.BatchFailure.IsSome) 30000
            // Only now does the evaluation return, as one that ignores cancellation does.
            release.Set()
            driven.Settle()
            let expiredLoads = loader.Loads

            driven.Deliver(ProjectChanged [ input ])
            driven.Settle()
            test <@ loader.Loads > expiredLoads @>
            test <@ driven.BatchFailure = None @>))

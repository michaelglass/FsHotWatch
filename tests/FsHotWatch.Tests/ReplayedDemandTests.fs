/// ADR-059 §17: a plugin's `Update` never sees a replayed check. With no cached answer
/// for one, the framework demands a real check of the file and runs `Update` on that; with
/// none to be had, the plugin fails loudly rather than skipping the file.
module FsHotWatch.Tests.ReplayedDemandTests

open System.Collections.Concurrent
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.Tests.PluginFrameworkFixtures

let private outputs: CheckOutputs =
    { Diagnostics = []
      FcsSignature = "fcs"
      UsedSignatures = Some "used"
      ApiSignature = None }

let private replayedResult file =
    { TestHelpers.fakeFileCheckResult file with
        CheckResults = Replayed outputs }

/// A plugin recording the check state of every `FileChecked` its `Update` receives.
let private recordingHandler (seen: ConcurrentQueue<string>) : PluginHandler<unit, unit> =
    { Name = PluginName.create "recorder"
      Init = ()
      Update =
        fun _ state event ->
            async {
                match event with
                | FileChecked result ->
                    seen.Enqueue(
                        match result.CheckResults with
                        | FullCheck _ -> "full"
                        | ParseOnly _ -> "parse-only"
                        | Replayed _ -> "replayed"
                    )
                | _ -> ()

                return state
            }
      Commands = []
      Subscriptions = Set.singleton SubscribeFileChecked
      CacheKey = None
      PrepareCommit = None
      Teardown = None }

[<Fact(Timeout = 30000)>]
let ``a replayed check with no cached answer is demanded live, and Update sees only the live check`` () =
    let seen = ConcurrentQueue<string>()
    let demanded = ConcurrentQueue<string>()
    let file = "/tmp/repo/A.fs"
    // Checked here, not inside the demand: the shared fixture's first FCS check ran inside
    // dispatchAndAwait's 5 s wait, which a loaded box outlasted (FSHW-16).
    let live = TestHelpers.fixtureFullCheck ()

    let services =
        { defaultServices with
            DemandCheck =
                fun replayed ->
                    async {
                        demanded.Enqueue(AbsFilePath.value replayed.File)
                        return Some { replayed with CheckResults = live }
                    } }

    let registration = registerHandler services (recordingHandler seen)
    dispatchAndAwait registration (DispatchFileChecked(replayedResult file))
    test <@ List.ofSeq demanded = [ file ] @>
    test <@ List.ofSeq seen = [ "full" ] @>

[<Fact(Timeout = 30000)>]
let ``a demanded check that does not complete fails the plugin, never skips the file`` () =
    let seen = ConcurrentQueue<string>()
    let statuses = ConcurrentQueue<PluginStatus>()

    let services =
        { defaultServices with
            ReportStatus = fun _ status -> statuses.Enqueue status
            DemandCheck = fun _ -> async { return None } }

    let registration = registerHandler services (recordingHandler seen)

    // The fault reaches whoever waits on the event, and the plugin reports it.
    raises<ReplayedResultException>
        <@ dispatchAndAwait registration (DispatchFileChecked(replayedResult "/tmp/repo/A.fs")) @>

    test <@ seen.IsEmpty @>

    let failures =
        statuses
        |> Seq.choose (function
            | Failed(message, _, _) -> Some message
            | _ -> None)
        |> List.ofSeq

    test
        <@
            failures
            |> List.exists (fun m -> m.Contains "its demanded check did not complete")
        @>

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``a host with no checker installed refuses a demand, loudly; the installed one answers it`` () =
    let host =
        FsHotWatch.PluginHost.PluginHost.create TestHelpers.sharedChecker.Value "/tmp/repo"

    let seen = ConcurrentQueue<string>()
    host.RegisterHandler(recordingHandler seen)

    // No checker installed: the plugin fails rather than skipping the file.
    host.EmitFileChecked(replayedResult "/tmp/repo/A.fs")

    TestHelpers.waitUntil
        (fun () ->
            match host.GetStatus "recorder" with
            | Some(Failed _) -> true
            | _ -> false)
        10000

    test <@ seen.IsEmpty @>

    host.SetCheckDemand(fun replayed ->
        async {
            return
                Some
                    { replayed with
                        CheckResults = TestHelpers.fixtureFullCheck () }
        })

    host.EmitFileChecked(replayedResult "/tmp/repo/B.fs")
    TestHelpers.waitUntil (fun () -> not seen.IsEmpty) 10000
    test <@ List.ofSeq seen = [ "full" ] @>

[<Fact>]
let ``replayed diagnostics are rebuilt at every severity`` () =
    let diagnostic severity : StoredDiagnostic =
        { FileName = "/r/A.fs"
          StartLine = 2
          StartColumn = 3
          EndLine = 2
          EndColumn = 9
          ErrorNumber = 25
          Severity = (StoredDiagnostic.severityOfToken severity).Value
          Subcategory = "typecheck"
          Message = "m" }

    let rebuilt =
        FileCheckResult.diagnosticsOfOutputs
            { outputs with
                Diagnostics = [ for s in [ "Error"; "Warning"; "Info"; "Hidden" ] -> diagnostic s ] }

    test <@ rebuilt |> Array.map (fun d -> $"%A{d.Severity}") = [| "Error"; "Warning"; "Info"; "Hidden" |] @>

    test
        <@
            rebuilt
            |> Array.forall (fun d ->
                d.FileName = "/r/A.fs"
                && d.StartLine = 2
                && d.StartColumn = 3
                && d.EndLine = 2
                && d.EndColumn = 9
                && d.ErrorNumber = 25
                && d.Subcategory = "typecheck"
                && d.Message = "m")
        @>

[<Fact>]
let ``an aborted check has no diagnostics and no typed tree; a replay's outputs are its own`` () =
    let aborted = TestHelpers.fakeFileCheckResult "/tmp/repo/A.fs"
    test <@ FileCheckResult.diagnostics aborted |> Option.isNone @>
    test <@ FileCheckResult.requireTypedTree "a test" aborted |> Option.isNone @>
    test <@ FsHotWatch.CheckRecords.CheckOutputs.ofResult None (replayedResult "/tmp/repo/A.fs") = Some outputs @>

    test
        <@
            (FileCheckResult.diagnostics (replayedResult "/tmp/repo/A.fs")).Value
            |> Array.isEmpty
        @>

[<Fact>]
let ``a refused replay names the consumer that asked and the file`` () =
    let ex =
        Assert.Throws<ReplayedResultException>(fun () ->
            FileCheckResult.requireTypedTree "a test" (replayedResult "/tmp/repo/A.fs")
            |> ignore)

    test <@ ex.Consumer = "a test" @>
    test <@ ex.File = "/tmp/repo/A.fs" @>

/// A state that lets its plugin's `FileChecked` entries be read only while `Allow` holds.
type private GuardedState =
    { Allow: bool ref }

    interface IFileCacheReadGuard with
        member this.MayReadFileCache _ = this.Allow.Value

[<Fact(Timeout = 30000)>]
let ``a state that refuses to read a file's entry still writes it, and a refused replay is demanded live`` () =
    let allow = ref false
    let runs = ConcurrentQueue<string>()
    let demanded = ConcurrentQueue<string>()
    let file = "/tmp/repo/A.fs"

    let handler: PluginHandler<GuardedState, unit> =
        { Name = PluginName.create "guarded"
          Init = { Allow = allow }
          Update =
            fun ctx state event ->
                async {
                    match event with
                    | FileChecked result ->
                        runs.Enqueue(
                            match result.CheckResults with
                            | Replayed _ -> "replayed"
                            | _ -> "live"
                        )

                        // A terminal status is what makes the work cacheable at all.
                        ctx.ReportStatus(PluginStatus.completedNow "analysed" System.TimeSpan.Zero)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChecked
          CacheKey =
            Some(fun _ event ->
                match event with
                | FileChecked result ->
                    Some(FsHotWatch.TaskCache.merkleCacheKey [ "file", AbsFilePath.value result.File ])
                | _ -> None)
          PrepareCommit = None
          Teardown = None }

    let services =
        { defaultServices with
            TaskCache = Some(FsHotWatch.TaskCache.InMemoryTaskCache())
            DemandCheck =
                fun replayed ->
                    async {
                        demanded.Enqueue(AbsFilePath.value replayed.File)

                        return
                            Some
                                { replayed with
                                    CheckResults = TestHelpers.fixtureFullCheck () }
                    } }

    let registration = registerHandler services handler
    // No model published: an unstamped check is cacheable.
    let live =
        { TestHelpers.fakeFileCheckResult file with
            CheckResults = TestHelpers.fixtureFullCheck ()
            ModelGeneration = None }

    let replay =
        { replayedResult file with
            ModelGeneration = None }

    // Refused: the plugin runs, twice, and its entry is written all the same.
    dispatchAndAwait registration (DispatchFileChecked live)
    dispatchAndAwait registration (DispatchFileChecked live)
    test <@ List.ofSeq runs = [ "live"; "live" ] @>

    // Allowed: the entry written while refused answers the check.
    allow.Value <- true
    dispatchAndAwait registration (DispatchFileChecked live)
    dispatchAndAwait registration (DispatchFileChecked replay)
    test <@ runs.Count = 2 @>
    test <@ demanded.IsEmpty @>

    // Refused again: a replayed check cannot be answered from the entry, so it is demanded.
    allow.Value <- false
    dispatchAndAwait registration (DispatchFileChecked replay)
    test <@ List.ofSeq demanded = [ file ] @>
    test <@ List.ofSeq runs = [ "live"; "live"; "live" ] @>

/// A state whose plugin never inspects a compile item outside the repository.
type private InRepoOnlyState =
    { Marker: unit }

    interface ISkipsOutOfRepoFiles

[<Fact(Timeout = 30000)>]
let ``a replayed check of a file the plugin never inspects is answered without a demand`` () =
    let runs = ConcurrentQueue<string>()
    let demanded = ConcurrentQueue<string>()

    let handler: PluginHandler<InRepoOnlyState, unit> =
        { Name = PluginName.create "in-repo-only"
          Init = { Marker = () }
          Update =
            fun _ state event ->
                async {
                    match event with
                    | FileChecked result -> runs.Enqueue(AbsFilePath.value result.File)
                    | _ -> ()

                    return state
                }
          Commands = []
          Subscriptions = Set.singleton SubscribeFileChecked
          CacheKey = None
          PrepareCommit = None
          Teardown = None }

    // Checked before the timed dispatch, as in the first test of this file (FSHW-16).
    let live = TestHelpers.fixtureFullCheck ()

    let services =
        { defaultServices with
            DemandCheck =
                fun replayed ->
                    async {
                        demanded.Enqueue(AbsFilePath.value replayed.File)
                        return Some { replayed with CheckResults = live }
                    } }

    let registration = registerHandler services handler
    // A package's `_content` source, outside the repository root `/tmp/repo`.
    dispatchAndAwait registration (DispatchFileChecked(replayedResult "/nuget/xunit/_content/Reporters.fs"))
    test <@ demanded.IsEmpty @>
    test <@ runs.IsEmpty @>

    // The repository's own file is still demanded and run.
    dispatchAndAwait registration (DispatchFileChecked(replayedResult "/tmp/repo/A.fs"))
    test <@ List.ofSeq demanded = [ "/tmp/repo/A.fs" ] @>
    test <@ List.ofSeq runs = [ "/tmp/repo/A.fs" ] @>

// AUTOMATION-1441. A file's suppression (its `#nowarn` lines and its compiler flags) only
// decides which ERROR diagnostics block. Recording a replay's outcome built it for every
// file, about 0.1 ms each and a third of test-prune's per-file replay, though most files
// have no error to judge. It is read only when there is one.
[<Fact>]
let ``a file's suppression is read only when its check has an error to judge`` () =
    let diagnostic severity code : StoredDiagnostic =
        { FileName = "/r/A.fs"
          StartLine = 2
          StartColumn = 3
          EndLine = 2
          EndColumn = 9
          ErrorNumber = code
          Severity = (StoredDiagnostic.severityOfToken severity).Value
          Subcategory = "typecheck"
          Message = $"m%d{code}" }

    let replayedWith diagnostics =
        { replayedResult "/r/A.fs" with
            CheckResults =
                Replayed
                    { outputs with
                        Diagnostics = diagnostics }
            ModelGeneration = Some 1L }

    let reads = ref 0

    let suppression silenced () =
        reads.Value <- reads.Value + 1
        FsHotWatch.FcsSuppression.Suppression.forFile (Set.ofList silenced) [] ""

    let refused silenced diagnostics =
        let result = replayedWith diagnostics

        let outcome =
            AnalysisFileEvidence.fromResultWith (suppression silenced) result (Ok())

        let proof =
            AnalysisEvidence.fromCompleted (Some 1L) (Set.singleton result.File) (Map.ofList [ result.File, outcome ])
            |> Option.get

        not (List.isEmpty proof.FailureReasons)

    test <@ not (refused [] [ diagnostic "Warning" 25; diagnostic "Info" 26 ]) @>
    test <@ reads.Value = 0 @>
    test <@ refused [] [ diagnostic "Error" 1 ] @>
    test <@ reads.Value = 1 @>
    test <@ not (refused [ 1 ] [ diagnostic "Error" 1 ]) @>
    test <@ reads.Value = 2 @>

[<Fact>]
let ``a stored severity's token is its FCS spelling, and only FCS's severities parse`` () =
    for severity in
        [ FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error
          FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Warning
          FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Info
          FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Hidden ] do
        test <@ StoredDiagnostic.severityToken severity = $"%A{severity}" @>
        test <@ StoredDiagnostic.severityOfToken (StoredDiagnostic.severityToken severity) = Some severity @>

    test <@ StoredDiagnostic.severityOfToken "Loud" = None @>

[<Fact>]
let ``a live check's parse is handed out, and a replay's refused`` () =
    let parse = TestHelpers.fixtureParse ()
    let live = TestHelpers.fakeFileCheckResult "/tmp/repo/A.fs"
    test <@ obj.ReferenceEquals(FileCheckResult.requireParseResults "a test" live, parse) @>

    raises<ReplayedResultException> <@ FileCheckResult.requireParseResults "a test" (replayedResult "/tmp/repo/A.fs") @>

[<Fact(Timeout = FsHotWatch.Tests.TestHelpers.SyncHangBackstopMs)>]
let ``the host counts each plugin's demands, so a restart can say who paid for its FCS checks`` () =
    // AUTOMATION-1482: which plugins demand live checks after a fully replayed check.
    let host =
        FsHotWatch.PluginHost.PluginHost.create TestHelpers.sharedChecker.Value "/tmp/repo"

    let seen = ConcurrentQueue<string>()
    host.RegisterHandler(recordingHandler seen)
    let other = ConcurrentQueue<string>()

    host.RegisterHandler
        { recordingHandler other with
            Name = PluginName.create "other" }

    host.SetCheckDemand(fun replayed ->
        async {
            return
                Some
                    { replayed with
                        CheckResults = TestHelpers.fixtureFullCheck () }
        })

    test <@ host.DemandTally = "" @>
    host.EmitFileChecked(replayedResult "/tmp/repo/A.fs")
    host.EmitFileChecked(replayedResult "/tmp/repo/B.fs")
    TestHelpers.waitUntil (fun () -> seen.Count = 2 && other.Count = 2) 10000
    test <@ host.DemandTally = "other 2, recorder 2" @>

/// A state that answers replayed checks it holds a record for (AUTOMATION-1482).
type private Answering(answers: string -> bool) =
    interface IReplayedCheckReader with
        member _.CanAnswer result = answers (AbsFilePath.value result.File)

let private answeringHandler
    (answers: string -> bool)
    (seen: ConcurrentQueue<string>)
    : PluginHandler<Answering, unit> =
    { Name = PluginName.create "answering"
      Init = Answering answers
      Update =
        fun _ state event ->
            async {
                match event with
                | FileChecked result ->
                    seen.Enqueue(
                        match result.CheckResults with
                        | FullCheck _ -> "full"
                        | ParseOnly _ -> "parse-only"
                        | Replayed _ -> "replayed"
                    )
                | _ -> ()

                return state
            }
      Commands = []
      Subscriptions = Set.singleton SubscribeFileChecked
      CacheKey = None
      PrepareCommit = None
      Teardown = None }

[<Fact(Timeout = 30000)>]
let ``a state that can answer a replayed check gets it in Update, and the rest are demanded`` () =
    let seen = ConcurrentQueue<string>()
    let demanded = ConcurrentQueue<string>()
    // Checked before the timed dispatch, as in the first test of this file (FSHW-16).
    let live = TestHelpers.fixtureFullCheck ()

    let services =
        { defaultServices with
            DemandCheck =
                fun replayed ->
                    async {
                        demanded.Enqueue(AbsFilePath.value replayed.File)
                        return Some { replayed with CheckResults = live }
                    } }

    let registration =
        registerHandler services (answeringHandler (fun file -> file.EndsWith "A.fs") seen)

    dispatchAndAwait registration (DispatchFileChecked(replayedResult "/tmp/repo/A.fs"))
    dispatchAndAwait registration (DispatchFileChecked(replayedResult "/tmp/repo/B.fs"))
    // A: answered from what the state holds, no demand. B: nothing held, demanded live.
    test <@ List.ofSeq demanded = [ "/tmp/repo/B.fs" ] @>
    test <@ List.ofSeq seen = [ "replayed"; "full" ] @>

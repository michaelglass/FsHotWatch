module FsHotWatch.Tests.AnalysisEvidenceTests

open System.IO
open Xunit
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.PluginFramework
open FsHotWatch.CheckPipeline
open FsHotWatch.TestPrune.PluginRuns
open FsHotWatch.TestPrune.PluginFold
open FsHotWatch.TestPrune.PluginSteps
open FsHotWatch.TestPrune.PluginStartup
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.TestPrune.SelectionAssembly
open FsHotWatch.TestPrune.ReceiptTransitions
open FsHotWatch.TestPrune.RunLaunch
open FsHotWatch.TestPrune.PluginState
open FsHotWatch.TestPrune.PluginTypes
open FsHotWatch.TestPrune.CoverageArtifacts
open FsHotWatch.Tests.TestHelpers

let private available generation =
    ProjectModel.ofCompleted
        generation
        { Discovered = 1
          Loaded = 1
          OptionsMapped = 1
          Registered = 1 }

[<Fact>]
let ``model replacement atomically retires previous checkable membership`` () =
    let store = PluginWorkOwner.Store()
    let oldFiles = Set.singleton (AbsFilePath.create "/tmp/Old.fs")
    let newFiles = Set.singleton (AbsFilePath.create "/tmp/New.fs")
    store.PublishProjectModelWithFiles(available 1L, oldFiles)
    let before = store.Snapshot
    Assert.Equal(available 1L, before.ProjectModel)
    store.PublishProjectModel(ProjectModel.Observation.Rediscovering 2L)
    Assert.Equal(ProjectModel.Observation.Rediscovering 2L, store.Snapshot.ProjectModel)
    Assert.True store.Snapshot.ProjectModelFiles.IsNone
    store.PublishProjectModelWithFiles(available 2L, newFiles)
    Assert.Equal(Some(2L, newFiles), store.Snapshot.ProjectModelFiles)
    // A pinned publication keeps the membership it was published with.
    Assert.Equal(Some(1L, oldFiles), before.ProjectModelFiles)

/// Check `source` with the warm checker, stamped as captured against generation 1.
let private withCheckedText (source: string) action =
    withTempDir "analysis-evidence" (fun root ->
        let sourceFile = Path.Combine(root, "Lib.fs")
        File.WriteAllText(sourceFile, source)
        let checker = sharedChecker.Value
        let pipeline = CheckPipeline(checker)

        let options =
            scriptProjectOptions (checker, sourceFile, FSharp.Compiler.Text.SourceText.ofString source)
            |> Async.RunSynchronously
            |> fst

        pipeline.RegisterProject(sourceFile, options)

        let result =
            pipeline.CheckFile(AbsFilePath.create sourceFile)
            |> Async.RunSynchronously
            |> Option.defaultWith (fun () -> failwith "FCS returned no check result")

        match result.CheckResults with
        | FullCheck _ -> ()
        | Replayed _ -> failwith "a replayed check is not expected here (ADR-059 §17)"
        | ParseOnly _ -> failwith "the fixture requires an actual completed type check"

        action
            root
            { result with
                ModelGeneration = Some 1L })

let private withCheckedSource action =
    withCheckedText "module Lib\nlet answer = 42\n" action

/// A TestPrune context whose host currently publishes `generation` as its model.
let private analysisContext root generation : PluginCtx<TestPruneMsg> =
    { ReportStatus = ignore
      ReportErrors = fun _ _ -> ()
      ClearErrors = ignore
      ClearAllErrors = ignore
      EmitBuildCompleted = ignore
      EmitTestRunStarted = ignore
      EmitTestProgress = ignore
      EmitTestRunCompleted = ignore
      EmitCommandCompleted = ignore
      Checker = sharedChecker.Value
      RepoRoot = root
      Post = ignore
      EnqueueExclusiveIntent = fun _ _ _ -> System.Threading.Tasks.Task.FromResult(())
      StartSubtask = fun _ _ -> ()
      UpdateSubtask = fun _ _ -> ()
      EndSubtask = ignore
      ReportProgress = ignore
      AwaitAdmission = FsHotWatch.PluginFramework.Admission.unobserved
      Log = ignore
      CompleteWithTimeout = ignore
      WithholdFromCache = ignore
      RunExclusive = fun _ _ -> Claimed
      Processes = None
      RunExclusiveShared = fun _ _ _ _ _ -> SharedClaimed
      SlotHolder = fun _ -> SlotHolder.Free
      DeclareBoundedWork = FsHotWatch.PluginFramework.BoundedWork.undeclared
      FcsSuppressedCodes = Set.empty
      ProjectGraph =
        { ProjectGraphAccessor.none with
            ObserveModel = fun () -> available generation } }

let private analysisHandler root name =
    create (Path.Combine(root, name + ".db")) root None None None None None []

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a file whose syntax error refuses its analysis is not logged as persisting symbols`` () =
    // AUTOMATION-1391. The FCS-error warning said "persisting symbols" before the
    // analysis ran; a syntax error then refused the analysis, so the log claimed symbols
    // were kept for a file that had none.
    withCheckedText "module Lib\nlet answer = (\n" (fun root result ->
        let lines = System.Collections.Concurrent.ConcurrentQueue<string>()

        let sink: FsHotWatch.Logging.LogSink =
            { Write = lines.Enqueue
              Level = FsHotWatch.Logging.LogLevel.Debug
              File = None }

        let state =
            use _ = FsHotWatch.Logging.installSink sink
            let handler = analysisHandler root "refused"

            handler.Update (analysisContext root 1L) handler.Init (FileChecked result)
            |> fun work -> Async.RunSynchronously(work, timeout = RealCheckWaitMs)

        // Positive control: the analysis was refused, and the log says so.
        Assert.True(state.UnanalyzableFiles.ContainsKey "Lib.fs")
        Assert.Contains(lines, fun line -> line.Contains "INVISIBLE to the impact graph")
        Assert.DoesNotContain(lines, fun line -> line.Contains "persisting symbols"))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``queued old-model FileChecked cannot enter a newer analysis owner`` () =
    withCheckedSource (fun root result ->
        let update generation name =
            let handler = analysisHandler root name

            handler.Update (analysisContext root generation) handler.Init (FileChecked result)
            |> fun work -> Async.RunSynchronously(work, timeout = RealCheckWaitMs)

        // Positive control: the analysis folds the actual FCS result under its own model.
        let current = update 1L "current"
        Assert.False(current.PendingAnalysis.IsEmpty)

        // A dispatch admitted under generation 1 may still be queued when generation 2
        // is published. Folded then, it must not enter the newer model's analysis.
        let stale = update 2L "stale"
        Assert.True(stale.PendingAnalysis.IsEmpty)
        Assert.True(stale.ChangedSymbols.IsEmpty)
        Assert.True(stale.TestClassFiles.IsEmpty))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``new-model BuildCompleted cannot persist accepted old-model pending analysis`` () =
    let persistedNames afterGeneration =
        withCheckedSource (fun root result ->
            let handler = analysisHandler root "pending"

            let accepted =
                handler.Update (analysisContext root 1L) handler.Init (FileChecked result)
                |> fun work -> Async.RunSynchronously(work, timeout = RealCheckWaitMs)

            Assert.False(accepted.PendingAnalysis.IsEmpty)
            let db = TestPrune.Database.Database.create (Path.Combine(root, "pending.db"))
            Assert.Empty(db.GetAllSymbolNames())

            handler.Update (analysisContext root afterGeneration) accepted (BuildCompleted BuildSucceeded)
            |> fun work -> Async.RunSynchronously(work, timeout = RealCheckWaitMs)
            |> ignore

            db.GetAllSymbolNames())

    // Positive control: a same-model BuildCompleted flushes the actual FCS symbols.
    Assert.NotEmpty(persistedNames 1L)
    // A rediscovery can publish its build before its first FCS result. The previous
    // model's pending analysis must be retired before that build can flush it.
    Assert.Empty(persistedNames 2L)

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``an unstamped FileChecked or BatchChecked cannot enter the analysis owner`` () =
    withCheckedSource (fun root result ->
        let handler = analysisHandler root "unstamped"
        let ctx = analysisContext root 1L

        let fold state event =
            handler.Update ctx state event
            |> fun work -> Async.RunSynchronously(work, timeout = RealCheckWaitMs)

        let unstamped = { result with ModelGeneration = None }
        let refused = fold handler.Init (FileChecked unstamped)
        // A result nobody captured against a model cannot say which model it describes.
        Assert.True(refused.PendingAnalysis.IsEmpty)
        Assert.True(refused.ChangedSymbols.IsEmpty)

        // Positive control: the stamped result folds, then an unstamped seal cannot flush it.
        let accepted = fold handler.Init (FileChecked result)
        Assert.False(accepted.PendingAnalysis.IsEmpty)

        let sealedWithoutModel =
            fold
                accepted
                (BatchChecked
                    { fakeBatchChecked [ AbsFilePath.value result.File ] with
                        ModelGeneration = None })

        Assert.False(sealedWithoutModel.PendingAnalysis.IsEmpty)
        let db = TestPrune.Database.Database.create (Path.Combine(root, "unstamped.db"))
        Assert.Empty(db.GetAllSymbolNames()))

/// What a host publishing generation 1 persists after a FileChecked and its seal, each
/// stamped as given. The stamps are explicit: no fixture helper may supply them.
let private persistedThroughHost (fileStamp: int64 option) (sealStamp: int64 option) =
    withCheckedSource (fun root result ->
        let host = FsHotWatch.PluginHost.PluginHost.create sharedChecker.Value root
        host.WorkStore.PublishProjectModel(available 1L)
        host.RegisterHandler(analysisHandler root "host")

        host.EmitFileChecked
            { result with
                ModelGeneration = fileStamp }

        host.EmitBatchChecked
            { fakeBatchChecked [ AbsFilePath.value result.File ] with
                ModelGeneration = sealStamp }

        waitForQuiescent host RealCheckWaitMs
        let db = TestPrune.Database.Database.create (Path.Combine(root, "host.db"))
        db.GetAllSymbolNames())

[<Theory(Timeout = RealCheckTestCapMs)>]
[<InlineData("file", "none")>]
[<InlineData("file", "other")>]
[<InlineData("seal", "none")>]
[<InlineData("seal", "other")>]
let ``a host with a published model refuses a result or seal that names no model or another one``
    (refusedEvent: string, stamp: string)
    =
    let refused =
        match stamp with
        | "none" -> None
        | _ -> Some 2L

    // Positive control: both stamped with the published generation persist real symbols.
    Assert.NotEmpty(persistedThroughHost (Some 1L) (Some 1L))

    let persisted =
        match refusedEvent with
        | "file" -> persistedThroughHost refused (Some 1L)
        | _ -> persistedThroughHost (Some 1L) refused

    Assert.Empty persisted

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``analysis proof refuses missing stale and failed file outcomes`` () =
    withCheckedSource (fun _ result ->
        let files = Set.singleton result.File
        let good = AnalysisFileEvidence.fromResult Set.empty result (Ok())
        let outcomes = Map.ofList [ result.File, good ]

        let proof entries =
            AnalysisEvidence.fromCompleted (Some 1L) files entries |> Option.get

        // Positive control: the actual completed analysis of every checkable file.
        Assert.Empty((proof outcomes).FailureReasons)
        // A file with no outcome at all is a refusal, never an empty success.
        Assert.NotEmpty((proof Map.empty).FailureReasons)

        let foreign =
            AnalysisFileEvidence.fromResult
                Set.empty
                { result with
                    File =
                        AbsFilePath.create (
                            Path.Combine(Path.GetDirectoryName(AbsFilePath.value result.File), "Other.fs")
                        ) }
                (Ok())

        Assert.NotEmpty((proof (Map.ofList [ result.File, foreign ])).FailureReasons)

        let stale =
            AnalysisFileEvidence.fromResult
                Set.empty
                { result with
                    ModelGeneration = Some 0L }
                (Ok())

        Assert.NotEmpty((proof (Map.ofList [ result.File, stale ])).FailureReasons)

        let failed =
            AnalysisFileEvidence.fromResult Set.empty result (Error "symbol persistence failed")

        Assert.NotEmpty((proof (Map.ofList [ result.File, failed ])).FailureReasons)

        let parseOnly =
            AnalysisFileEvidence.fromResult
                Set.empty
                { result with
                    CheckResults = fixtureParseOnly () }
                (Ok())

        Assert.NotEmpty((proof (Map.ofList [ result.File, parseOnly ])).FailureReasons)
        // No model, or an invalid generation: no analysis claim.
        Assert.True((AnalysisEvidence.fromCompleted None files outcomes).IsNone)
        Assert.True((AnalysisEvidence.fromCompleted (Some -1L) files outcomes).IsNone))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a seal carries only the retained outcomes of the model it names as unchanged`` () =
    withCheckedSource (fun root result ->
        let sibling name generation =
            let file = AbsFilePath.create (Path.Combine(root, name))

            file,
            AnalysisFileEvidence.fromResult
                Set.empty
                { result with
                    File = file
                    ModelGeneration = Some generation }
                (Ok())

        let carried, carriedOutcome = sibling "Carried.fs" 1L
        let older, olderOutcome = sibling "Older.fs" 0L
        let notRetained, notRetainedOutcome = sibling "NotRetained.fs" 1L
        let files = Set.ofList [ carried; older; notRetained ]

        let outcomes =
            Map.ofList
                [ carried, carriedOutcome
                  older, olderOutcome
                  notRetained, notRetainedOutcome ]

        let refused (outcomes: Map<AbsFilePath, AnalysisFileEvidence>) =
            (AnalysisEvidence.fromCompleted (Some 2L) files outcomes |> Option.get).FailureReasons
            |> List.map (fun reason -> reason.Split(':').[0] |> AbsFilePath.create)
            |> Set.ofList

        // Positive control: under model 2 nothing produced under 0 or 1 counts.
        Assert.Equal<Set<AbsFilePath>>(files, refused outcomes)

        let retained =
            { FromModelGeneration = 1L
              Files = Set.ofList [ carried; older ] }

        // Only the retained file whose outcome is from the named model is carried. One from
        // an older model, and one the seal did not vouch for, stay refused.
        Assert.Equal<Set<AbsFilePath>>(
            Set.ofList [ older; notRetained ],
            refused (AnalysisFileEvidence.carryInto 2L retained outcomes)
        ))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a replayed FileChecked records the cached run's outcome only for the current model`` () =
    withCheckedSource (fun root result ->
        let handler = analysisHandler root "replay"
        let files = Set.singleton result.File

        let replay currentModel analysis =
            let state =
                (handler.Init :> IFileReplayState<TestPruneState>).Replayed Set.empty currentModel result analysis

            (AnalysisEvidence.fromCompleted (Some 1L) files state.AnalysisFiles |> Option.get).FailureReasons

        // Positive control: a replayed clean analysis under the current model vouches.
        Assert.Empty(replay (Some 1L) (Ok []))
        // A replayed FAILED analysis is still a failed analysis.
        Assert.NotEmpty(replay (Some 1L) (Error "symbol analysis failed"))
        // A result stamped with another model, or replayed under none, describes nothing now.
        Assert.NotEmpty(replay (Some 2L) (Ok []))
        Assert.NotEmpty(replay None (Ok [])))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a replayed clean analysis clears the file's could-not-be-analysed state`` () =
    // AUTOMATION-1469. Conflict markers made a file unanalysable; the restored clean file's
    // checks were then served from the task cache (the index already held that analysis),
    // which skips `Update`. The replay recorded only the file's evidence, so the stale
    // "could not be analysed" entry stayed, every test run re-reported it to the ledger, and
    // three lands went red until a project-model reset.
    withCheckedText "module Lib\nlet answer = (\n" (fun root broken ->
        let handler = analysisHandler root "replay-clears"

        let unanalysable =
            handler.Update (analysisContext root 1L) handler.Init (FileChecked broken)
            |> fun work -> Async.RunSynchronously(work, timeout = RealCheckWaitMs)

        // Positive control: the live analysis of the broken file left it unanalysable.
        Assert.True(unanalysable.UnanalyzableFiles.ContainsKey "Lib.fs")

        let stillUnanalysable currentModel analysis =
            ((unanalysable :> IFileReplayState<TestPruneState>).Replayed Set.empty currentModel broken analysis)
                .UnanalyzableFiles.ContainsKey
                "Lib.fs"

        // A replayed clean analysis of the file under the current model is the file analysing
        // cleanly: it leaves the set, so the next ledger rewrite stops reporting it.
        Assert.False(stillUnanalysable (Some 1L) (Ok []))
        // A replayed FAILED analysis is still a failure, and keeps it.
        Assert.True(stillUnanalysable (Some 1L) (Error "symbol analysis failed"))
        // A completed analysis that left findings for the file is not a clean one.
        let finding =
            FsHotWatch.ErrorLedger.ErrorEntry.warningWithDetail "Lib.fs: symbol analysis failed" "detail"

        Assert.True(stillUnanalysable (Some 1L) (Ok [ finding ]))
        // A result from another model, or replayed under none, describes nothing now.
        Assert.True(stillUnanalysable (Some 2L) (Ok []))
        Assert.True(stillUnanalysable None (Ok [])))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``retiring an old model's pending analysis keeps the outcomes already replayed for the new one`` () =
    // A replay skips `Update`, so it records its outcome for the current model without
    // retiring the analysis the previous model left pending. The next live fold retires
    // that analysis, and must not take the replayed current-model outcomes with it: no
    // later check re-analyses them, and the seal refused them as never analysed.
    withCheckedSource (fun root result ->
        let handler = analysisHandler root "retire-replayed"
        let replayedFile = AbsFilePath.create (Path.Combine(root, "Replayed.fs"))
        let members = Set.ofList [ result.File; replayedFile ]

        let ctxAt generation =
            let ctx = analysisContext root generation

            { ctx with
                ProjectGraph =
                    { ctx.ProjectGraph with
                        ObserveCheckableFiles = fun () -> Some(generation, members) } }

        let fold generation state event =
            handler.Update (ctxAt generation) state event
            |> fun work -> Async.RunSynchronously(work, timeout = RealCheckWaitMs)

        let atModel generation (checkResult: FileCheckResult) =
            { checkResult with
                ModelGeneration = Some generation }

        // Model 1 leaves an analysis pending.
        let pending = fold 1L handler.Init (FileChecked result)
        Assert.False(pending.PendingAnalysis.IsEmpty)

        // Model 2 is published, and a cache hit replays another file's analysis for it.
        let replayed =
            (pending :> IFileReplayState<TestPruneState>).Replayed
                Set.empty
                (Some 2L)
                { atModel 2L result with
                    File = replayedFile }
                (Ok [])

        // The next live result under model 2 retires model 1's pending analysis, and the
        // cohort seals.
        let live = fold 2L replayed (FileChecked(atModel 2L result))

        let sealedState =
            fold
                2L
                live
                (BatchChecked
                    { fakeBatchChecked [ AbsFilePath.value result.File ] with
                        ModelGeneration = Some 2L })

        // Positive control: the live file was analysed under model 2 and is not refused.
        let seal = Option.get sealedState.CohortSeal
        Assert.Equal(2L, seal.Generation)

        Assert.DoesNotContain(
            seal.FailureReasons,
            fun reason -> reason.StartsWith(AbsFilePath.value result.File + ":")
        )

        // The replayed file's model-2 outcome survived the retirement.
        Assert.Empty seal.FailureReasons

        // What a retirement keeps is only the current model's outcomes; under no model,
        // none.
        let outcomes =
            Map.ofList
                [ result.File, AnalysisFileEvidence.fromResult Set.empty (atModel 1L result) (Ok())
                  replayedFile,
                  AnalysisFileEvidence.fromResult
                      Set.empty
                      { atModel 2L result with
                          File = replayedFile }
                      (Ok()) ]

        Assert.Equal<Set<AbsFilePath>>(
            Set.singleton replayedFile,
            AnalysisFileEvidence.forModel (Some 2L) outcomes |> Map.keys |> Set.ofSeq
        )

        Assert.True((AnalysisFileEvidence.forModel None outcomes).IsEmpty))

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``completed analysis distinguishes compiler warnings from missing or failed checking`` () =
    withCheckedText "module Lib\nlet choose value = match value with | true -> 1\n" (fun _ result ->
        // Positive control: this source really does produce an incomplete-match WARNING.
        match result.CheckResults with
        | FullCheck(_, checkedResult) ->
            Assert.Contains(
                checkedResult.Diagnostics,
                fun diagnostic -> diagnostic.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Warning
            )
        | Replayed _ -> failwith "a replayed check is not expected here (ADR-059 §17)"
        | ParseOnly _ -> Assert.Fail "the fixture requires an actual completed type check"

        let outcome = AnalysisFileEvidence.fromResult Set.empty result (Ok())

        let proof =
            AnalysisEvidence.fromCompleted (Some 1L) (Set.singleton result.File) (Map.ofList [ result.File, outcome ])
            |> Option.get

        // A warning is not a refusal: the file was analysed.
        Assert.Empty proof.FailureReasons)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``available empty model earns no-suite analysis only after its actual batch seal`` () =
    withTempDir "analysis-empty-model" (fun root ->
        let host = FsHotWatch.PluginHost.PluginHost.create sharedChecker.Value root
        host.WorkStore.PublishProjectModelWithFiles(available 1L, Set.empty)
        host.RegisterHandler(analysisHandler root "empty-model")

        // Nothing is earned by the model being available.
        Assert.Empty host.WorkSnapshot.AnalysisEvidence

        host.EmitBatchChecked
            { fakeBatchChecked [] with
                ModelGeneration = Some 1L }

        waitForQuiescent host 10000
        let proof = Assert.Single host.WorkSnapshot.AnalysisEvidence
        Assert.Equal(1L, proof.Generation)
        Assert.Empty proof.CheckedFiles
        Assert.Empty proof.FailureReasons
        // An analysis-only daemon makes no test claim.
        Assert.Empty host.WorkSnapshot.Evidence)

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a daemon that runs tests seals every checkable file without publishing an analysis receipt`` () =
    withCheckedSource (fun root result ->
        let config: TestConfig =
            { Project = "Tests"
              Command = "sh"
              Args = "-c \"exit 0\""
              Group = "default"
              Environment = []
              FilterTemplate = None
              ClassJoin = " "
              TimeoutSec = None
              ReportVerificationFormat = AutoDetect
              Starvation = None
              CheckSkip = None
              NameHungTests = false
              Weight = 1.0
              AlwaysClasses = [] }

        let handler =
            create (Path.Combine(root, "tests.db")) root (Some [ config ]) None None None None []

        let missing =
            AbsFilePath.create (Path.Combine(Path.GetDirectoryName(AbsFilePath.value result.File), "Missing.fs"))

        let sealOver (members: Set<AbsFilePath>) =
            let ctx = analysisContext root 1L

            let ctx =
                { ctx with
                    ProjectGraph =
                        { ctx.ProjectGraph with
                            ObserveCheckableFiles = fun () -> Some(1L, members) } }

            let fold state event =
                handler.Update ctx state event
                |> fun work -> Async.RunSynchronously(work, timeout = RealCheckWaitMs)

            let checkedState = fold handler.Init (FileChecked result)

            fold
                checkedState
                (BatchChecked
                    { fakeBatchChecked [ AbsFilePath.value result.File ] with
                        ModelGeneration = Some 1L })

        // Positive control: the actual completed analysis of every member seals clean.
        let complete = sealOver (Set.singleton result.File)
        let seal = Option.get complete.CohortSeal
        Assert.Empty seal.FailureReasons
        // Its answer is graded through the test evidence, not published beside it.
        Assert.True(complete.AnalysisReceipt.IsNone)

        // A member the scan never checked is a refusal that names it.
        let truncated = sealOver (Set.ofList [ result.File; missing ])
        let reason = Assert.Single (Option.get truncated.CohortSeal).FailureReasons
        Assert.StartsWith(AbsFilePath.value missing, reason)
        Assert.True(truncated.AnalysisReceipt.IsNone))

[<Fact>]
let ``test evidence refuses through a seal about its own model or a later one only`` () =
    let completion: TestRunCompleted =
        { RunId = System.Guid.NewGuid()
          TotalElapsed = System.TimeSpan.Zero
          Outcome = Normal
          Results = Map.ofList [ "Tests.fsproj", TestsPassed("one passed", false, System.TimeSpan.Zero) ]
          Verification =
            RunVerification.ofResults (
                Map.ofList [ "Tests.fsproj", TestsPassed("one passed", false, System.TimeSpan.Zero) ]
            ) }

    let earned =
        EarnedEvidence.fromCompletion
            completion.RunId
            (Some 2L)
            (Some 2L)
            None
            Map.empty
            (Set.singleton "Tests.fsproj")
            []
            None
            completion
        |> Option.get

    let missing = AbsFilePath.create "/repo/src/Missing.fs"

    let sealAt generation =
        AnalysisEvidence.fromCompleted (Some generation) (Set.singleton missing) Map.empty

    let refusals seal =
        (AnalysisEvidence.refuseThrough seal earned).FailureReasons

    // Positive control: the run itself refuses nothing, and a seal with nothing to refuse
    // adds nothing.
    Assert.Empty(refusals None)
    Assert.Empty(refusals (AnalysisEvidence.fromCompleted (Some 2L) Set.empty Map.empty))
    // A seal about the run's own model, or the later one it is graded under, refuses it.
    Assert.Contains(refusals (sealAt 2L), fun reason -> reason.StartsWith(AbsFilePath.value missing))
    Assert.NotEmpty(refusals (sealAt 3L))
    // A seal about an older model says nothing about the tree the run selected from.
    Assert.Empty(refusals (sealAt 1L))

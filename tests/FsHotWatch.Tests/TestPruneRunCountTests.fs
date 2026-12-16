/// FSHW-67: TestPrune runs when a watched source file's content changed, and only then. The
/// same content checked again is answered from the task cache: no analysis, no test run, and no
/// record of a run in `.fshw/runs.jsonl`, where each replayed file used to count as one.
module FsHotWatch.Tests.TestPruneRunCountTests

open System
open System.IO
open FSharp.Compiler.Text
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.CheckPipeline
open FsHotWatch.Events
open FsHotWatch.RunRecords
open FsHotWatch.TestPrune.TestPrunePlugin
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.TestPrunePluginTestSupport

let private attribute =
    "namespace Xunit\ntype FactAttribute() =\n    inherit System.Attribute()\n"

let private value (answer: int) =
    $"module P.Value\nlet answer () = %d{answer}\n"

let private tests =
    "module P.Tests\nopen Xunit\n[<Fact>]\nlet ``observes the value`` () = P.Value.answer () = 2\n"

/// Each recorded TestPrune edit run, in the order it was appended.
let private recordedRuns (root: string) =
    read (recordPath root)
    |> List.filter (function
        | RunRecord.Finished r -> r.Trigger = Trigger.Edit && r.Command = "test-prune"
        | RunRecord.Killed _ -> false)

[<Fact(Timeout = 240000)>]
let ``unchanged content runs no TestPrune, and changed content runs it once`` () =
    withTempDir "tp-run-count" (fun root ->
        let dir = Path.Combine(root, "tests", "P")
        Directory.CreateDirectory dir |> ignore
        let attributeFile = Path.Combine(dir, "Attr.fs")
        let valueFile = Path.Combine(dir, "Value.fs")
        let testsFile = Path.Combine(dir, "Tests.fs")
        let files = [ attributeFile; valueFile; testsFile ]
        File.WriteAllText(attributeFile, attribute)
        File.WriteAllText(valueFile, value 2)
        File.WriteAllText(testsFile, tests)

        let checker = sharedChecker.Value
        let pipeline = CheckPipeline(checker)

        let options, _ =
            scriptProjectOptions (checker, attributeFile, SourceText.ofString attribute)
            |> Async.RunSynchronously

        pipeline.RegisterProject(
            "P",
            { options with
                ProjectFileName = Path.Combine(dir, "P.fsproj")
                SourceFiles = List.toArray files }
        )

        let launches = Path.Combine(root, "launches")

        let launched () =
            if File.Exists launches then
                (File.ReadAllLines launches).Length
            else
                0

        let config =
            { testConfigNamed "P" with
                Command = "sh"
                Args = $"-c \"echo run >> {launches}\""
                FilterTemplate = None }

        let host =
            PluginHost.PluginHost(checker, root, taskCache = (TaskCache.InMemoryTaskCache() :> TaskCache.ITaskCache))

        host.WorkStore.PublishProjectModel fixtureModel
        host.RegisterHandler(create (Path.Combine(root, "tp.db")) root (Some [ config ]) None None None None [])

        let summary () =
            match host.GetStatus PluginActivity.TestPrunePluginName with
            | Some(Completed(_, verdict)) -> verdict.Summary
            | other -> failwith $"expected a completed status, got %A{other}"

        /// Check every file as it is on disk now, then close the cohort, which
        /// launches what the changes owe.
        let checkAll () =
            for file in files do
                pipeline.CheckFile(AbsFilePath.create file)
                |> Async.RunSynchronously
                |> Option.defaultWith (fun () -> failwith $"no check result for {file}")
                |> stampFixture
                |> host.EmitFileChecked

            waitForQuiescent host 20000
            let afterFiles = summary ()
            host.EmitBatchChecked(fakeBatchChecked files)
            waitForQuiescent host 20000
            afterFiles

        try
            checkAll () |> ignore
            test <@ launched () = 1 @>

            // The same content, checked again: every file is replayed, and no test runs.
            for _ in 1..3 do
                let replayed = checkAll ()
                test <@ replayed.Contains "0 files examined, 3 replayed from cache" @>

            test <@ launched () = 1 @>

            File.WriteAllText(valueFile, value 3)
            checkAll () |> ignore
            test <@ launched () = 2 @>

            // Records are appended off the event's thread, so wait for both runs' records.
            waitUntilOr "a record of each run" (fun () -> (recordedRuns root).Length >= 2) 20000
            test <@ (recordedRuns root).Length = 2 @>
        finally
            host.Teardown())

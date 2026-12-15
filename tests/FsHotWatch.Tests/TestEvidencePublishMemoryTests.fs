/// Evidence publish read each project's run-coverage report whole, rewrote its paths with a
/// regex and gzipped it from memory (FSHW-54): the part of the 39 GB replay daemon that
/// FSHW-48's streamed ingest left. This pins the publish's live heap for a large report.
module FsHotWatch.Tests.TestEvidencePublishMemoryTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.TestPrune
open FsHotWatch.Tests.TestHelpers

/// What the parent passes the test binary so the child runs this one test and nothing else.
[<Literal>]
let private HeapPinFilter = "*holds its live heap under 8 MB*"

let private report =
    """{"results":{"summary":{"tests":1,"passed":1,"failed":0,"pending":0,"skipped":0,"other":0},"tests":[{"name":"a","status":"passed"}]}}"""

/// Measure the publish of a green with a 200,000-line coverage report: the live heap's
/// largest growth while it runs, after checking the store holds every line of it.
let private measureLargePublish () : int64 =
    withTempDir "evidence-publish-memory" (fun dir ->
        let files = 1_000
        let linesPerFile = 200
        let coverage = Path.Combine(dir, "T.coverage.cobertura.xml")
        HeapPin.writeLargeReport coverage dir files linesPerFile

        let store =
            TestEvidenceStore.Store(
                { Root = Path.Combine(dir, "store")
                  Ttl = TimeSpan.FromHours 72.0
                  MaxBytes = 64L * 1024L * 1024L
                  Now = fun () -> DateTimeOffset.UtcNow
                  Log = ignore }
            )

        let key = TestEvidenceKey.ofLabels [ "closure", "c" ]

        let plan: TestEvidenceRun.Plan =
            { Wiring =
                { Store = store
                  Configs = Map.empty
                  Toolchain = lazy "t"
                  Loaded = TestEvidenceKey.LoadedEnvironment.empty
                  ProducerHash = "p"
                  ExcludePatterns = []
                  Outcomes = None }
              OptionsHash = fun _ -> Some "o"
              Candidates =
                [ { Project = "T"
                    ProjectFile = Path.Combine(dir, "tests", "T", "T.fsproj")
                    Closure = []
                    TestConfig = "{}" } ]
              LaunchKeys = Map.ofList [ "T", Ok key ]
              Reused = Map.empty
              Misses = Map.empty
              Lookups = 0
              BytesHashed = 0L }

        let published, growth =
            HeapPin.peakLiveHeapGrowth (fun () ->
                TestEvidenceRun.publish
                    plan
                    dir
                    { Keys = plan.LaunchKeys
                      Held = Map.empty
                      Withdrawn = [] }
                    Map.empty
                    (fun candidate ->
                        Ok(
                            TestEvidenceRun.Judged.Fresh
                                { Project = candidate.Project
                                  Result = TestsPassed("", false, TimeSpan.Zero)
                                  Report = Some report
                                  CoverageRequired = true
                                  Coverage = Some coverage }
                        ))
                    { Worktree = dir
                      RunId = "run-large"
                      TreeHash = "t"
                      ProducerHash = "p"
                      EarnedAt = DateTimeOffset.UtcNow })

        test <@ published = { Written = 1; Withheld = [] } @>
        growth)

[<Fact(Timeout = HeapPin.TestCapMs)>]
let ``publishing a large coverage report holds its live heap under 8 MB`` () =
    HeapPin.growthInOwnProcess HeapPinFilter measureLargePublish
    |> Option.iter (fun growth -> test <@ growth < 8L * 1024L * 1024L @>)

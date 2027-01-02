/// `test-rerun` refuses a filter that xUnit would refuse before it starts anything (FSHW-251).
/// The rule is xUnit's, so each case is also put to a real test host: this assembly's own.
[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.LogGlobalCollectionName)>]
module FsHotWatch.Tests.RerunFilterRefusalTests

open System.IO
open System.Text.Json
open Xunit
open Swensen.Unquote
open FsHotWatch.ProcessHelper
open FsHotWatch.Cli
open FsHotWatch.Cli.Program
open FsHotWatch.TestPrune
open FsHotWatch.TestPrune.FailureReports
open FsHotWatch.Tests.TestHelpers

/// What the real host says to these flags: its errors when it refuses its command line.
let private hostRefusal (flags: RerunFlag list) : string option =
    withTempDir "filter-rule" (fun tmpDir ->
        let testHost =
            Path.ChangeExtension(System.Reflection.Assembly.GetExecutingAssembly().Location, null)

        // `--list-tests`: a filter the host accepts lists its tests and runs none.
        match
            runProcess
                testHost
                $"%s{RerunFilter.render flags} --list-tests"
                tmpDir
                []
                (ProcessBounds.silent (System.TimeSpan.FromSeconds 50.0))
        with
        | ProcessOutcome.Failed(InvalidCommandLineExitCode, output) -> refusedArgumentsOf (ProcessOutput.text output)
        | ProcessOutcome.Failed(TestFilters.ZeroTestsExitCode, _)
        | ProcessOutcome.Succeeded _ -> None
        | other -> failwith $"the test host neither accepted nor refused the filter: %A{other}")

[<Theory(Timeout = 60000)>]
[<InlineData("*LiveBuild*Tests")>]
[<InlineData("A*B")>]
[<InlineData("**NoSuchClass")>]
[<InlineData("NoSuchClass**")>]
[<InlineData("**")>]
[<InlineData("***")>]
let ``a class filter the test host refuses is refused in the host's words`` (pattern: string) =
    let said = hostRefusal [ FilterClass pattern ]

    match RerunFilter.refusals [ FilterClass pattern ] with
    | [ refusal ] -> test <@ said |> Option.exists _.Contains(refusal) @>
    | other -> Assert.Fail $"expected one refusal, got %A{other}"

[<Theory(Timeout = 60000)>]
[<InlineData("NoSuch*")>]
[<InlineData("*NoSuch")>]
[<InlineData("*NoSuch*")>]
[<InlineData("No.Such.Class+Inner")>]
[<InlineData("*")>]
let ``a class filter the test host accepts is not refused`` (pattern: string) =
    test <@ hostRefusal [ FilterClass pattern ] = None @>
    test <@ List.isEmpty (RerunFilter.refusals [ FilterClass pattern ]) @>

[<Theory(Timeout = 60000)>]
[<InlineData("Cat*ory=Browser")>]
[<InlineData("Category=Bro*er")>]
[<InlineData("Category=**")>]
[<InlineData("Category")>]
[<InlineData("Category=")>]
[<InlineData("=Browser")>]
[<InlineData("Category=a=b")>]
let ``a trait filter the test host refuses is refused in the host's words`` (pair: string) =
    let said = hostRefusal [ FilterTrait pair ]

    match RerunFilter.refusals [ FilterTrait pair ] with
    | [ refusal ] -> test <@ said |> Option.exists _.Contains(refusal) @>
    | other -> Assert.Fail $"expected one refusal, got %A{other}"

[<Theory(Timeout = 60000)>]
[<InlineData("NoSuch=Value")>]
[<InlineData("*NoSuch*=*Value*")>]
let ``a trait filter the test host accepts is not refused`` (pair: string) =
    test <@ hostRefusal [ FilterTrait pair ] = None @>
    test <@ List.isEmpty (RerunFilter.refusals [ FilterTrait pair ]) @>

[<Fact(Timeout = 15000)>]
let ``every refused filter is named, and the flags that are no filter are left alone`` () =
    let refusals =
        RerunFilter.refusals
            [ Project "A*B"
              FilterClass "A*B"
              FilterClass "Good*"
              WaitSec 3
              AllowFullSuite
              FilterTrait "Cat=C*D" ]

    test <@ refusals.Length = 2 @>
    test <@ refusals.[0].Contains "--filter-class" && refusals.[0].Contains "'A*B'" @>
    test <@ refusals.[1].Contains "--filter-trait" && refusals.[1].Contains "'C*D'" @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a refused filter in agent mode is one envelope line with exit 3`` () =
    withTempDir "agent-filter-refusal" (fun root ->
        let stdout, stderr, exitCode =
            AgentEnvelopeTests.withConsole (fun () ->
                reportRefusedFilters
                    ProgressRenderer.Agent
                    root
                    (TestRerun [ FilterClass "A*B" ])
                    (RerunFilter.refusals [ FilterClass "A*B" ]))

        test <@ exitCode = 3 @>
        test <@ stderr = "" @>
        use envelope = JsonDocument.Parse(stdout.Trim())
        test <@ envelope.RootElement.GetProperty("command").GetString() = "test-rerun" @>
        test <@ envelope.RootElement.GetProperty("exit").GetInt32() = 3 @>
        test <@ stdout.Contains "wildcards may only be at the beginning and/or end" @>)

/// What silences a diagnostic a file's check reports: the compiler's own reading of the
/// file's `#nowarn` and `#warnon`, and the host's configured codes, and nothing else. fshw
/// does not read the directives itself, so a diagnostic FCS reports is held against the file.
/// Every case checks a real source with the warm checker and asserts through the analysis
/// evidence a receipt is graded from, so what is pinned is what reaches a verdict.
module FsHotWatch.Tests.FcsSuppressionTests

open System.IO
open Xunit
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.CheckPipeline
open FsHotWatch.Tests.TestHelpers
open TestPrune.AstAnalyzer

/// `source` checked as a script with `flags` appended to its compiler options, stamped
/// as captured against model generation 1.
let private checkedWith (flags: string list) (source: string) =
    withTempDir "fcs-suppression" (fun root ->
        let file = Path.Combine(root, "Lib.fsx")
        File.WriteAllText(file, source)
        let checker = sharedChecker.Value
        let pipeline = CheckPipeline(checker)
        let options = getScriptOptions checker file source |> Async.RunSynchronously

        pipeline.RegisterProject(
            file,
            { options with
                OtherOptions = Array.append options.OtherOptions (Array.ofList flags) }
        )

        let result =
            pipeline.CheckFile(AbsFilePath.create file)
            |> Async.RunSynchronously
            |> Option.defaultWith (fun () -> failwith "FCS returned no check result")

        { result with
            ModelGeneration = Some 1L })

let private errorCodes (result: FileCheckResult) =
    match result.CheckResults with
    | FullCheck(_, checkedResult) ->
        checkedResult.Diagnostics
        |> Array.filter (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
        |> Array.map (fun d -> d.ErrorNumber)
        |> Set.ofArray
    | Replayed _ -> failwith "a replayed check is not expected here (ADR-059 §17)"
    | ParseOnly _ -> failwith "the fixture requires an actual completed type check"

/// What the receipt refuses the file for when the host silences `configured`.
let private refusalsUnder (configured: Set<int>) (result: FileCheckResult) =
    (AnalysisEvidence.fromCompleted
        (Some 1L)
        (Set.singleton result.File)
        (Map.ofList [ result.File, AnalysisFileEvidence.fromResult configured result (Ok()) ])
     |> Option.get)
        .FailureReasons

let private refusals = refusalsUnder Set.empty

/// A genuine FS0001 type mismatch.
let private mismatch = "let x : int = \"not-an-int\"\n"

/// An incomplete match: FS0025, a warning until `--warnaserror` promotes it.
let private incompleteMatch = "let choose value = match value with | true -> 1\n"

[<Theory(Timeout = RealCheckTestCapMs)>]
[<InlineData("--warnaserror+")>]
[<InlineData("--warnaserror:25")>]
let ``a promoted warning the file silences with #nowarn does not block`` (promotion: string) =
    // The shape of dotnet/fsharp#9796, still open upstream. FCS must silence the code itself:
    // nothing in fshw does.
    let result =
        checkedWith [ promotion ] ("#nowarn \"25\"\nmodule Lib\n" + incompleteMatch)

    Assert.Empty(errorCodes result)
    Assert.Empty(refusals result)

    // Positive control: without the directive the same code is an error.
    let unsilenced = checkedWith [ promotion ] ("module Lib\n" + incompleteMatch)
    Assert.Contains(25, errorCodes unsilenced)
    Assert.NotEmpty(refusals unsilenced)

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``under a global promotion, #nowarn naming a genuine error's own code does not suppress it`` () =
    // The real compiler fails this file: #nowarn silences warnings, and FS0001 is an error.
    let result =
        checkedWith [ "--warnaserror+" ] ("#nowarn \"1\"\nmodule Lib\n" + mismatch)

    Assert.Contains(1, errorCodes result)
    Assert.NotEmpty(refusals result)

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a code the file turns back on with #warnon blocks`` () =
    let result =
        checkedWith [ "--warnaserror+" ] ("module Lib\n#nowarn \"25\"\nlet a = 1\n#warnon \"25\"\n" + incompleteMatch)

    Assert.Contains(25, errorCodes result)
    Assert.NotEmpty(refusals result)

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a #nowarn quoted inside a string silences nothing`` () =
    let quoted = "let text = \"\"\"\n#nowarn \"25\"\n\"\"\"\n"

    let result =
        checkedWith [ "--warnaserror+" ] ("module Lib\n" + quoted + incompleteMatch)

    Assert.Contains(25, errorCodes result)
    Assert.NotEmpty(refusals result)

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a configured code is silenced at error severity, and only that code`` () =
    let result = checkedWith [] ("module Lib\n" + mismatch)
    Assert.Contains(1, errorCodes result)
    Assert.Empty(refusalsUnder (Set.singleton 1) result)
    Assert.NotEmpty(refusalsUnder (Set.singleton 25) result)

[<Fact(Timeout = RealCheckTestCapMs)>]
let ``a warning nothing promotes passes through the filter as no refusal`` () =
    let result =
        checkedWith [] "module Lib\nlet choose value = match value with | true -> 1\n"

    // Positive control: FCS reports the incomplete match, at Warning severity.
    match result.CheckResults with
    | FullCheck(_, checkedResult) ->
        Assert.Contains(
            checkedResult.Diagnostics,
            fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Warning
        )
    | Replayed _ -> failwith "a replayed check is not expected here (ADR-059 §17)"
    | ParseOnly _ -> Assert.Fail "the fixture requires an actual completed type check"

    Assert.Empty(errorCodes result)
    Assert.Empty(refusals result)

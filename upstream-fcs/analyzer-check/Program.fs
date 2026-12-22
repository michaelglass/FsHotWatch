/// Loads the rebuilt analyzer packages on the FCS they were compiled against and runs them over
/// one sample file (FSHW-60). An analyzer built against another FCS loads without complaint and
/// throws MissingMethodException on the first file that uses a changed syntax node, so this
/// compares the recorded FCS reference and runs real syntax through every analyzer.
module AnalyzerCheck

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open FSharp.Analyzers.SDK
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text

/// An analyzer package: where it was restored, the DLLs in it that bind to FCS, and a finding
/// the sample must draw from it.
type AnalyzerPackage =
    { Folder: string
      FcsBound: string list
      Finding: string }

let private folderOf (package: string) =
    Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
    |> Seq.find (fun attribute -> attribute.Key = package)
    |> _.Value

let private packages =
    [ { Folder = folderOf "G-Research.FSharp.Analyzers"
        FcsBound = [ "G-Research.FSharp.Analyzers.dll" ]
        Finding = "GRA-STRING-002" }
      { Folder = folderOf "FSharpLintAnalyzerShim"
        FcsBound = [ "FSharpLintAnalyzerShim.dll"; "FSharpLint.Core.dll" ]
        // FSharpLint's RecordFieldNames: it reads the record syntax FCS 43.13 changed.
        Finding = "FL0039" }
      { Folder = folderOf "MichaelGlass.FSharp.Analyzers"
        FcsBound = [ "MichaelGlass.FSharp.Analyzers.dll" ]
        Finding = "MGA-WILDCARD-001" } ]

/// Record syntax (FCS 43.13 changed its nodes), an interpolated hole with a specifier (so did
/// its), and one finding for each package.
let private sample =
    """module Sample

type Point = { x: int; Y: int }

let origin = { x = 0; Y = 0 }
let moved = { origin with Y = 1 }
let describe (point: Point) = $"at %d{point.x}"
let isSample (text: string) = text.StartsWith "sample"

type Shape =
    | Circle
    | Square

let isCircle shape =
    match shape with
    | Circle -> true
    | _ -> false
"""

/// The FCS version `dll`'s metadata says it was compiled against.
let private fcsReference (dll: string) : Version =
    use stream = File.OpenRead dll
    use pe = new PEReader(stream)
    let reader = pe.GetMetadataReader()

    reader.AssemblyReferences
    |> Seq.map reader.GetAssemblyReference
    |> Seq.find (fun reference -> reader.GetString reference.Name = "FSharp.Compiler.Service")
    |> _.Version

let private sampleContext () : CliContext =
    let file = Path.Combine(AppContext.BaseDirectory, "Sample.fs")
    File.WriteAllText(file, sample)
    let source = SourceText.ofString sample

    // Written by AnalyzerCheck.fsproj's WriteSampleReferences.
    let references =
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "references.txt"))
        |> Array.map (fun path -> $"-r:%s{path}")

    let checker =
        FSharpChecker.Create(keepAssemblyContents = true, useTransparentCompiler = true)

    let options =
        { checker.GetProjectOptionsFromCommandLineArgs(
              Path.ChangeExtension(file, ".fsproj"),
              [| "--noframework"
                 "--targetprofile:netcore"
                 "--target:library"
                 yield! references |]
          ) with
            SourceFiles = [| file |] }

    let project = checker.ParseAndCheckProject options |> Async.RunSynchronously

    if project.HasCriticalErrors || project.Diagnostics.Length > 0 then
        failwith $"the sample does not check cleanly: %A{project.Diagnostics}"

    match
        checker.ParseAndCheckFileInProject(file, 0, source, options)
        |> Async.RunSynchronously
    with
    | parsed, FSharpCheckFileAnswer.Succeeded checkedFile ->
        Utils.createContext project file source (parsed, checkedFile) (BackgroundCompilerOptions options)
    | _, FSharpCheckFileAnswer.Aborted -> failwith "checking the sample was aborted"

/// What is wrong with `package` on this host's FCS; empty when nothing is.
let private problems (hostFcs: Version) (context: CliContext) (package: AnalyzerPackage) : string list =
    let otherFcs =
        package.FcsBound
        |> List.choose (fun name ->
            let compiledAgainst = fcsReference (Path.Combine(package.Folder, name))
            printfn $"%s{name} was compiled against FCS %O{compiledAgainst}"

            if compiledAgainst = hostFcs then
                None
            else
                Some $"%s{name} was compiled against FCS %O{compiledAgainst}, the host runs %O{hostFcs}")

    let client = Client<CliAnalyzerAttribute, CliContext>()
    let loaded = client.LoadAnalyzers package.Folder
    printfn $"loaded %d{loaded.Analyzers} analyzer(s) from %s{package.Folder}"
    let results = client.RunAnalyzers context |> Async.RunSynchronously

    let thrown =
        results
        |> List.choose (fun result ->
            match result.Output with
            | Ok _ -> None
            | Error error -> Some $"%s{result.AnalyzerName} threw %O{error}")

    let codes =
        results
        |> List.collect (fun result ->
            match result.Output with
            | Ok messages -> messages |> List.map _.Message.Code
            | Error _ -> [])

    printfn $"findings: %A{codes}"

    let missing =
        if List.contains package.Finding codes then
            []
        else
            [ $"expected the finding %s{package.Finding} from %s{package.Folder}" ]

    // FL0000 is how the shim reports a host on another FCS line and a lint that failed inside.
    let failedLint =
        if List.contains "FL0000" codes then
            [ "the FSharpLint shim reported FL0000: it refused this FCS or failed inside" ]
        else
            []

    otherFcs @ thrown @ missing @ failedLint

[<EntryPoint>]
let main _ =
    let hostFcs = typeof<range>.Assembly.GetName().Version
    let sdkFcs = fcsReference typeof<CliContext>.Assembly.Location
    printfn $"host FCS %O{hostFcs}; FSharp.Analyzers.SDK was compiled against FCS %O{sdkFcs}"
    let context = sampleContext ()

    let found =
        [ if sdkFcs <> hostFcs then
              $"FSharp.Analyzers.SDK was compiled against FCS %O{sdkFcs}"
          yield! packages |> List.collect (problems hostFcs context) ]

    for problem in found do
        eprintfn $"error: %s{problem}"

    if List.isEmpty found then 0 else 1

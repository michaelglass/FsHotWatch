module FsHotWatch.Tests.CoverageLeftoversTests

open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open Xunit
open Swensen.Unquote
open FsHotWatch.Tests.TestHelpers

let private coverage = [| "--coverage"; "--coverage-output-format"; "cobertura" |]

/// The build's assembly, as bytes.
let private built (bin: string) =
    FakeFSharpAssembly.build (FakeFSharpAssembly.spec "Common" bin)

/// The collector's: the same kind of assembly with the collector's tracker type in it.
let private instrumented (bin: string) =
    FakeFSharpAssembly.build
        { FakeFSharpAssembly.spec "Common" bin with
            Later = CoverageLeftovers.TrackerType + "_d7f16e38" }

/// A scratch bin folder holding `Common.dll`, and `Common.dll.orig` when `orig` is given.
let private inBin (dll: string -> byte[]) (orig: (string -> byte[]) option) (body: string -> unit) =
    withTempDir "coverage-leftovers" (fun bin ->
        File.WriteAllBytes(Path.Combine(bin, "Common.dll"), dll bin)

        orig
        |> Option.iter (fun bytes -> File.WriteAllBytes(Path.Combine(bin, "Common.dll.orig"), bytes bin))

        body bin)

[<Fact>]
let ``a coverage run over an assembly a killed run left instrumented is refused, naming the leftover and the repair``
    ()
    =
    inBin instrumented (Some built) (fun bin ->
        let reason = CoverageLeftovers.refusal bin coverage |> Option.defaultValue ""
        test <@ reason.Contains(Path.Combine(bin, "Common.dll.orig")) @>
        test <@ reason.Contains "dotnet build tests/FsHotWatch.Tests/FsHotWatch.Tests.fsproj" @>)

[<Fact>]
let ``a coverage run over an assembly the killed run only half wrote is refused`` () =
    inBin (fun bin -> (instrumented bin)[..99]) (Some built) (fun bin ->
        test <@ (CoverageLeftovers.refusal bin coverage).IsSome @>)

[<Fact>]
let ``a coverage run with no leftover goes through`` () =
    inBin built None (fun bin -> test <@ CoverageLeftovers.refusal bin coverage = None @>)

// The repair the refusal names leaves `Common.dll.orig` behind, and the collector measures such a
// folder as usual.
[<Fact>]
let ``a coverage run after a rebuild goes through, though the leftover is still there`` () =
    inBin built (Some(fun bin -> Array.append (built bin) [| 0uy |])) (fun bin ->
        test <@ CoverageLeftovers.refusal bin coverage = None @>)

[<Fact>]
let ``a run that measures nothing goes through whatever a killed run left`` () =
    inBin instrumented (Some built) (fun bin ->
        test <@ CoverageLeftovers.refusal bin [| "--filter-class"; "Foo" |] = None @>)

// The collector instruments the folder, then starts the test host from it with this argument added.
[<Fact>]
let ``the test host of a coverage run goes through beside its own run's instrumented assemblies`` () =
    inBin instrumented (Some built) (fun bin ->
        let args = Array.append coverage [| "--internal-testhostcontroller-pid"; "1" |]
        test <@ CoverageLeftovers.refusal bin args = None @>)

// The guard knows an instrumented assembly only by this name, which is the collector's to change.
[<Fact>]
let ``the collector this project runs still has the tracker type the guard looks for`` () =
    let collector =
        // FSHW-ROOT-001 ok: reads the collector this run was started with, which no build rewrites under it.
        Path.Combine(System.AppContext.BaseDirectory, "Microsoft.CodeCoverage.Instrumentation.Core.dll")

    use image = new PEReader(File.OpenRead collector)
    let metadata = image.GetMetadataReader()

    let types =
        [ for handle in metadata.TypeDefinitions -> metadata.GetString(metadata.GetTypeDefinition(handle).Name) ]

    test <@ types |> List.contains CoverageLeftovers.TrackerType @>

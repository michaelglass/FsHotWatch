/// FSHW-245: refuses a coverage run over assemblies that a killed coverage run left instrumented.
///
/// On macOS the collector instruments assemblies in place: `X.dll` becomes the instrumented one
/// and `X.dll.orig` the build's. It puts them back when its run ends, so a killed run leaves them
/// instrumented. A later coverage run with `--no-build` then passes, exits 0 and measures nothing.
module FsHotWatch.Tests.CoverageLeftovers

open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open Microsoft.Testing.Platform.Builder

/// The type the collector adds to each assembly it instruments, under this name and a suffix.
[<Literal>]
let TrackerType = "StaticManagedTrackerTemplate"

/// Whether `assembly` is as a build writes it: whole, and without the collector's tracker.
let private isBuildOutput (assembly: string) =
    try
        use image = new PEReader(File.OpenRead assembly)
        let metadata = image.GetMetadataReader()

        metadata.TypeDefinitions
        |> Seq.forall (fun handle ->
            let name = metadata.GetString(metadata.GetTypeDefinition(handle).Name)
            not (name.StartsWith(TrackerType, StringComparison.Ordinal)))
    with
    // The killed run had moved the original away, or had only half written its own.
    | :? FileNotFoundException
    | :? BadImageFormatException -> false

/// The `X.dll.orig` files in `bin` whose `X.dll` is not the build's. An `.orig` beside an assembly
/// the build has since replaced is harmless: the collector overwrites it and measures as usual.
let private leftovers (bin: string) =
    Directory.GetFiles(bin, "*.dll.orig")
    |> Array.filter (fun orig -> not (isBuildOutput (Path.ChangeExtension(orig, null))))
    |> Array.sort

/// Whether a run with `args` is about to instrument the folder. Its test host, which the platform
/// starts with the second argument added once the folder is instrumented, is not.
let private instruments (args: string[]) =
    Array.contains "--coverage" args
    && not (Array.contains "--internal-testhostcontroller-pid" args)

/// Why a run with `args` from the folder `bin` may not start; `None` when it may.
let refusal (bin: string) (args: string[]) : string option =
    if not (instruments args) then
        None
    else
        match leftovers bin with
        | [||] -> None
        | files ->
            let named = files |> Array.map (fun file -> $"  %s{file}") |> String.concat "\n"

            Some
                $"Coverage run refused: it would pass and measure nothing. A coverage run that was killed left the \
                  assemblies beside these files instrumented:\n\
                  %s{named}\n\
                  Repair them with: dotnet build tests/FsHotWatch.Tests/FsHotWatch.Tests.fsproj\n\
                  (If another coverage run is using this folder now, wait for it to end instead.)"

/// Called by the generated `SelfRegisteredExtensions` (the project's `TestingPlatformBuilderHook`
/// item) before the collector instruments anything and before the first test.
type BuilderHook =
    static member AddExtensions(_builder: ITestApplicationBuilder, args: string[]) =
        // FSHW-ROOT-001 ok: the guard is about this run's own output folder, which it only reads.
        match refusal AppContext.BaseDirectory args with
        | None -> ()
        | Some reason ->
            eprintfn $"%s{reason}"
            // The test platform's exit code for a test session that could not be set up.
            exit 10

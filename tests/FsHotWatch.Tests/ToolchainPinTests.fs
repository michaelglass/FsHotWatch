/// FSharp.Compiler.Service and FSharp.Core are pinned EXACTLY, and the CLI bundles
/// exactly the pinned versions.
///
/// They used to float (`43.*`, `10.1.*`), so a restore picked up whatever had been
/// published most recently. That is not harmless for a host that loads other people's
/// analyzers: every consumer analyzer (FSharp.Analyzers.SDK pins its FCS exactly) is
/// compiled against one FCS, and a CLI that silently moved to a newer one fails to load
/// them. The float once turned 43.12.402 into 43.12.403 between two releases with no source
/// change at all. Move these pins deliberately, together, and only when the analyzer
/// ecosystem the CLI hosts has moved too.
module FsHotWatch.Tests.ToolchainPinTests

open System
open System.IO
open System.Text.Json
open System.Xml.Linq
open Xunit
open Swensen.Unquote
open FsHotWatch.Tests.RepoTasks

let private fcsVersion = "43.14.200-mg.4"
let private fsharpCoreVersion = "11.0.102"

/// How a package we built against `fcsVersion` names it: upstream's version, then the FCS
/// build (docs/upstream-fcs.md), so `0.43.1-fcs.43.14.200.mg.4`.
let private fcsBuildSuffix = $"fcs.%s{fcsVersion.Replace('-', '.')}"

let private pinnedPackages =
    Map [ "FSharp.Compiler.Service", fcsVersion; "FSharp.Core", fsharpCoreVersion ]

/// Every `PackageReference` to a pinned package, as (project, package, Version attribute,
/// VersionOverride attribute). A reference with neither takes its version from
/// Directory.Packages.props (Central Package Management).
let private pinnedReferences (root: string) (dir: string) =
    FsHotWatch.Tests.TestHelpers.filesUnder FsHotWatch.SafeWalk.SourceExcludedDirs "*.fsproj" (Path.Combine(root, dir))
    |> List.toArray
    |> Array.collect (fun path ->
        XDocument.Load(path).Descendants(XName.Get "PackageReference")
        |> Seq.choose (fun reference ->
            let attr (name: string) =
                reference.Attribute(XName.Get name) |> Option.ofObj |> Option.map _.Value

            match attr "Include" |> Option.orElse (attr "Update") with
            | Some package when pinnedPackages.ContainsKey package ->
                Some(
                    Path.GetRelativePath(root, path).Replace('\\', '/'),
                    package,
                    attr "Version" |> Option.defaultValue "",
                    attr "VersionOverride"
                )
            | _ -> None)
        |> Seq.toArray)

/// TestPrune's boundary assemblies, whose FSharp.Core floor is deliberately LOW (a
/// `VersionOverride`): the trace recorder is injected into other projects' test hosts, and the
/// marker attributes are referenced from any F# project, so neither may raise its host's
/// FSharp.Core. They ship no FCS and host no analyzer, which is what this pin protects.
let private lowFloorBoundaries =
    set
        [ "src/TestPrune.Trace.Recorder/TestPrune.Trace.Recorder.fsproj"
          "src/TestPrune.Attributes/TestPrune.Attributes.fsproj" ]

[<Fact>]
let ``every shipped project pins FCS and FSharp.Core exactly`` () =
    let root = repoRoot ()
    let references = pinnedReferences root "src"
    let central = FsHotWatch.Tests.TestHelpers.centralPins ()
    // FsHotWatch itself and the analyzer host plugin both name FCS directly.
    let fcsProjects =
        references
        |> Array.filter (fun (_, package, _, _) -> package = "FSharp.Compiler.Service")
        |> Array.length

    test <@ fcsProjects >= 2 @>

    // An inline version is an exact range; a central one is the exact version itself
    // (scripts/check-package-floors.fsx refuses a range there).
    let wrong =
        references
        |> Array.filter (fun (project, package, version, versionOverride) ->
            match version, versionOverride with
            | "", Some _ -> not (package = "FSharp.Core" && lowFloorBoundaries.Contains project)
            | "", None -> Map.tryFind package central <> Some pinnedPackages[package]
            | inline', _ -> inline' <> $"[%s{pinnedPackages[package]}]")

    test <@ Array.isEmpty wrong @>

[<Fact>]
let ``no project in the repository floats FCS or FSharp.Core`` () =
    let root = repoRoot ()

    let floating =
        [| "src"; "tests"; "bench"; "examples"; "analyzers" |]
        |> Array.filter (fun dir -> Directory.Exists(Path.Combine(root, dir)))
        |> Array.collect (pinnedReferences root)
        |> Array.filter (fun (_, _, version, versionOverride) ->
            version.Contains "*" || (versionOverride |> Option.exists _.Contains("*")))

    test <@ Array.isEmpty floating @>

/// An analyzer runs only on the FCS it was compiled against, so the analyzer packages move
/// with the FCS pin, the lint shim's own pin (outside Central Package Management) included.
[<Fact>]
let ``every analyzer package is pinned to the build compiled against the pinned FCS`` () =
    let central = FsHotWatch.Tests.TestHelpers.centralPins ()

    let shim =
        XDocument.Load(Path.Combine(repoRoot (), "tools", "fsharplint-shim", "fsharplint-shim.csproj"))

    let shimPins =
        shim.Descendants(XName.Get "PackageReference")
        |> Seq.filter (fun reference -> reference.Attribute(XName.Get "Include").Value = "FSharpLintAnalyzerShim")
        |> Seq.map (fun reference -> "tools/fsharplint-shim", reference.Attribute(XName.Get "Version").Value)
        |> Seq.toList

    let pins =
        [ "FSharp.Analyzers.SDK"
          "G-Research.FSharp.Analyzers"
          "FSharpLintAnalyzerShim" ]
        |> List.map (fun package -> package, central[package])
        |> List.append shimPins

    let built, other =
        pins
        |> List.partition (fun (_, version) -> version.EndsWith(fcsBuildSuffix, StringComparison.Ordinal))

    test <@ (List.length built, other) = (4, []) @>

/// The feed is for the packages we build, and the repository's own config is the only one a
/// restore here reads: no machine-local source can stand in for either.
[<Fact>]
let ``nuget.config adds our feed for the packages we publish and nothing else`` () =
    let config = XDocument.Load(Path.Combine(repoRoot (), "nuget.config"))
    let named (name: string) (element: XElement) = element.Attribute(XName.Get name).Value

    let sources =
        config.Descendants(XName.Get "packageSources").Elements()
        |> Seq.map (fun element ->
            match element.Name.LocalName with
            | "add" -> named "key" element, named "value" element
            | other -> other, "")
        |> Seq.toList

    test
        <@
            sources = [ "clear", ""
                        "nuget.org", "https://api.nuget.org/v3/index.json"
                        "michaelglass", "https://michaelglass.github.io/nuget-feed/index.json" ]
        @>

    let fromOurFeed =
        config.Descendants(XName.Get "packageSource")
        |> Seq.filter (fun source -> named "key" source = "michaelglass")
        |> Seq.collect (fun source -> source.Elements(XName.Get "package"))
        |> Seq.map (named "pattern")
        |> Set.ofSeq

    test
        <@
            fromOurFeed = set
                [ "FSharp.Compiler.Service"
                  "FSharp.Analyzers.SDK"
                  "G-Research.FSharp.Analyzers"
                  "FSharpLintAnalyzerShim" ]
        @>

[<Fact>]
let ``the CLI bundles exactly the pinned FCS and FSharp.Core`` () =
    // The CLI is a project reference of this test project, so its deps.json is copied
    // beside the test binary: the same resolution `dotnet pack` puts in the tool package.
    let depsJson = FsHotWatch.TestRoots.TestBinary.path "FsHotWatch.Cli.deps.json"
    test <@ File.Exists depsJson @>

    use deps = JsonDocument.Parse(File.ReadAllText depsJson)

    let bundled =
        deps.RootElement.GetProperty("libraries").EnumerateObject()
        |> Seq.map _.Name
        |> Seq.choose (fun name ->
            match name.Split('/') with
            | [| package; version |] when pinnedPackages.ContainsKey package -> Some(package, version)
            | _ -> None)
        |> Seq.sort
        |> Seq.toList

    let expected = pinnedPackages |> Map.toList |> List.sort
    test <@ bundled = expected @>

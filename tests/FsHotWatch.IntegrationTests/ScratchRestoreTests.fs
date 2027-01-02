/// A scratch project restores from the packages on disk (FSHW-241): a slow or absent nuget.org
/// cannot turn a check red, and a package that is not on disk is named.
module FsHotWatch.Tests.ScratchRestoreTests

open System.IO
open Xunit
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

/// Restore a one-file library with `references`, every web request refused (nothing listens on
/// port 1) and no earlier answer cached: the exit code and the output.
let private restoreOffline (references: string) =
    let clock = budget ()

    withTempDir "fshw-scratch-restore" (fun root ->
        File.WriteAllText(Path.Combine(root, "A.fs"), "module A\n")

        File.WriteAllText(
            Path.Combine(root, "Scratch.fsproj"),
            $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><Compile Include="A.fs" /></ItemGroup>
  <ItemGroup>%s{references}</ItemGroup>
</Project>
"""
        )

        let refused = "http://127.0.0.1:1"

        runWith
            [ "HTTPS_PROXY", refused
              "HTTP_PROXY", refused
              "NO_PROXY", ""
              "NUGET_HTTP_CACHE_PATH", Path.Combine(root, "http-cache") ]
            clock
            root
            "dotnet"
            [ "restore"; "Scratch.fsproj"; "--disable-build-servers" ])

[<Fact(Timeout = 900000)>]
let ``a scratch project on the repository's pins restores with the network refused`` () =
    let code, text =
        [ "xunit.v3"; "xunit.v3.mtp-v2"; "Microsoft.Testing.Extensions.CodeCoverage" ]
        |> List.map RepositoryPins.reference
        |> List.append [ RepositoryPins.fsharpCore ]
        |> String.concat ""
        |> restoreOffline

    Assert.True((code = 0), text)
    // Nor did it try: a refused vulnerability lookup is NU1900, a refused source NU1301.
    Assert.DoesNotContain("warning", text)

[<Fact(Timeout = 900000)>]
let ``a package that is not on disk fails the restore by name`` () =
    let missingVersion, versionText =
        restoreOffline """<PackageReference Update="FSharp.Core" Version="[10.1.99999]" />"""

    Assert.True((missingVersion <> 0), versionText)
    Assert.Contains("NU1102: Unable to find package FSharp.Core with version (= 10.1.99999)", versionText)

    let missingPackage, packageText =
        restoreOffline """<PackageReference Include="FsHotWatch.NoSuchPackage" Version="[1.0.0]" />"""

    Assert.True((missingPackage <> 0), packageText)
    Assert.Contains("NU1101: Unable to find package FsHotWatch.NoSuchPackage", packageText)

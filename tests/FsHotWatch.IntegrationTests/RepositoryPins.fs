/// The package versions a scratch project names: this repository's own pins.
///
/// A scratch restore reads only the packages on disk (`TestRoots.processRoot`), and a version
/// the repository's restore resolves is there, whatever else is. A version of its own would be
/// on disk only until the machine's package cache is next pruned (FSHW-241).
module FsHotWatch.Tests.RepositoryPins

open System.Xml.Linq

/// `package` at exactly the version `Directory.Packages.props` pins it to. In brackets,
/// because NuGet answers a plain version that is missing with the next higher one (NU1603,
/// a warning), and a bracketed one with an error that names the package (NU1102).
let exact (package: string) : string =
    let doc =
        XDocument.Load(FsHotWatch.TestRoots.RepositoryTree.path "Directory.Packages.props")

    doc.Descendants(XName.Get "PackageVersion")
    |> Seq.filter (fun e -> e.Attribute(XName.Get "Include").Value = package)
    |> Seq.exactlyOne
    |> fun e -> e.Attribute(XName.Get "Version").Value
    |> sprintf "[%s]"

/// A reference to `package` at the repository's pin.
let reference (package: string) : string =
    $"""<PackageReference Include="%s{package}" Version="%s{exact package}" />"""

/// The SDK's implicit FSharp.Core reference, moved to the repository's pin.
let fsharpCore: string =
    $"""<PackageReference Update="FSharp.Core" Version="%s{exact "FSharp.Core"}" />"""

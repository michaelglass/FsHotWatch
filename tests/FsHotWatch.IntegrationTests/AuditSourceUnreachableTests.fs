/// A package source that cannot be reached for the vulnerability audit (NU1900) leaves the build
/// passing; a vulnerability found (NU1901 to NU1904) still fails it (FSHW-249).
///
/// The fixture is a solution holding this repository's own Directory.Build.props and
/// Directory.Solution.props, restored from a local address, so neither test needs the network:
/// its one package is already in the package folder, because this project was built with it.
module FsHotWatch.Tests.AuditSourceUnreachableTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open Xunit
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

let private write (root: string) (relative: string) (text: string) =
    let path = Path.Combine(root, relative)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private fsharpCoreVersion () =
    let props =
        Xml.Linq.XDocument.Load(Path.Combine(FsHotWatch.TestRoots.RepositoryTree.root (), "Directory.Packages.props"))

    props.Descendants(Xml.Linq.XName.Get "PackageVersion")
    |> Seq.filter (fun element -> element.Attribute(Xml.Linq.XName.Get "Include").Value = "FSharp.Core")
    |> Seq.map (fun element -> element.Attribute(Xml.Linq.XName.Get "Version").Value)
    |> Seq.exactlyOne

let private project (properties: string) =
    $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    %s{properties}
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Lib.fs" />
    <PackageReference Update="FSharp.Core" Version="%s{fsharpCoreVersion ()}" />
  </ItemGroup>
</Project>
"""

/// Strict promotes warnings through NuGet, by its own property; Plain only through the switch on
/// the command line. SampleSolution has both kinds.
let private solution (root: string) (source: string) =
    let repository = FsHotWatch.TestRoots.RepositoryTree.root ()

    for props in [ "Directory.Build.props"; "Directory.Solution.props" ] do
        File.Copy(Path.Combine(repository, props), Path.Combine(root, props))

    write
        root
        "nuget.config"
        $"""<configuration>
  <packageSources>
    <clear />
    <add key="local" value="%s{source}" protocolVersion="3" allowInsecureConnections="true" />
  </packageSources>
</configuration>
"""

    write root "Strict/Strict.fsproj" (project "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>")
    write root "Strict/Lib.fs" "module Strict\nlet value = 1\n"
    write root "Plain/Plain.fsproj" (project "")
    write root "Plain/Lib.fs" "module Plain\nlet value = 1\n"

    write
        root
        "All.slnx"
        """<Solution>
  <Project Path="Strict/Strict.fsproj" />
  <Project Path="Plain/Plain.fsproj" />
</Solution>
"""

let private freePort () =
    use probe = new TcpListener(IPAddress.Loopback, 0)
    probe.Start()
    (probe.LocalEndpoint :?> IPEndPoint).Port

/// A package source whose only content is one advisory, of the given severity, on FSharp.Core.
/// NuGet caches what a source answers by its address, so each address is used once.
let private withAdvisory (severity: int) (body: string -> unit) =
    let used = Guid.NewGuid()
    let address = $"http://127.0.0.1:%d{freePort ()}/{used}/"

    let answers =
        Map.ofList
            [ "index.json",
              $"""{{"version":"3.0.0","resources":[
                {{"@id":"%s{address}packages/","@type":"PackageBaseAddress/3.0.0"}},
                {{"@id":"%s{address}vulnerabilities.json","@type":"VulnerabilityInfo/6.7.0"}}]}}"""
              "vulnerabilities.json",
              $"""[{{"@name":"all","@id":"%s{address}all.json","@updated":"2027-01-01T00:00:00Z"}}]"""
              "all.json",
              $"""{{"fsharp.core":[{{"severity":%d{severity},"url":"https://advisory.invalid/1","versions":"[0.0.0, )"}}]}}""" ]

    use listener = new HttpListener()
    listener.Prefixes.Add address
    listener.Start()

    let serve =
        task {
            while listener.IsListening do
                let! context = listener.GetContextAsync()

                match answers.TryFind(Path.GetFileName context.Request.Url.LocalPath) with
                | Some answer -> context.Response.OutputStream.Write(Encoding.UTF8.GetBytes answer)
                | None -> context.Response.StatusCode <- 404

                context.Response.Close()
        }

    try
        body $"%s{address}index.json"
    finally
        // Close, not Stop: after a Stop, the Dispose of `use` binds the port again to let go of it, and
        // fails when another test has taken it meanwhile. After a Close, that Dispose does nothing.
        listener.Close()
        // Closing the listener faults the request it was waiting for; that is how `serve` ends.
        serve.ContinueWith(fun (ended: Threading.Tasks.Task<unit>) -> ended.Exception |> ignore).Wait()

[<Fact(Timeout = 900000)>]
let ``a build passes, with NU1900 as a warning, when no package source can be reached`` () =
    withTempDir "audit-unreachable" (fun root ->
        // Nothing listens on the discard port.
        solution root "http://127.0.0.1:9/index.json"

        let code, text =
            run (budget ()) root "dotnet" [ "build"; "All.slnx"; "--warnaserror"; "--disable-build-servers" ]

        Assert.True((code = 0), text)
        Assert.Contains("Strict.fsproj : warning NU1900", text)
        Assert.Contains("Plain.fsproj : warning NU1900", text))

[<Theory(Timeout = 900000)>]
[<InlineData(0, "NU1901")>]
[<InlineData(1, "NU1902")>]
[<InlineData(2, "NU1903")>]
[<InlineData(3, "NU1904")>]
let ``a vulnerability found still fails the build`` (severity: int) (code: string) =
    withTempDir "audit-vulnerable" (fun root ->
        withAdvisory severity (fun source ->
            solution root source

            let exitCode, text =
                run (budget ()) root "dotnet" [ "build"; "All.slnx"; "--warnaserror"; "--disable-build-servers" ]

            Assert.True((exitCode <> 0), text)
            Assert.Contains($"Strict.fsproj : error %s{code}", text)
            Assert.Contains($"Plain.fsproj : error %s{code}", text)))

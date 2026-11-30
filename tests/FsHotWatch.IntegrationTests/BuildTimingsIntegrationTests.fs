/// AUTOMATION-2043: a real build through the build plugin leaves its restore and
/// per-project compile times in `.fshw/build-timings.jsonl`, read in process from the
/// binary log the plugin attaches. MSBuild is located for this process the way the daemon
/// locates it (`Daemon.msbuildToolsPath`): the in-process read needs MSBuild loadable.
module FsHotWatch.Tests.BuildTimingsIntegrationTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.PluginHost
open FsHotWatch.Build
open FsHotWatch.ProjectGraph
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

let private project (references: string list) =
    let refs =
        references
        |> List.map (fun r -> $"    <ProjectReference Include=\"../%s{r}/%s{r}.fsproj\" />")
        |> String.concat "\n"

    $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Code.fs" />
  </ItemGroup>
  <ItemGroup>
%s{refs}
  </ItemGroup>
</Project>
"""

let private write (root: string) (relative: string) (text: string) =
    let path = Path.Combine(root, relative)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

[<Fact(Timeout = 900000)>]
let ``a build through the build plugin records each project's compile time`` () =
    let clock = budget ()

    withTempDir "build-timings" (fun root ->
        write root "Lib/Lib.fsproj" (project [])
        write root "Lib/Code.fs" "module Lib\nlet f (a: int) = a + 1\n"
        write root "App/App.fsproj" (project [ "Lib" ])
        write root "App/Code.fs" "module App\nlet g () = Lib.f 1\n"

        FsHotWatch.Daemon.Daemon.msbuildToolsPath root |> ignore

        let graph = ProjectGraph()
        let lib = AbsProjectPath.create (Path.Combine(root, "Lib", "Lib.fsproj"))
        let app = AbsProjectPath.create (Path.Combine(root, "App", "App.fsproj"))
        graph.RegisterProject(lib, [ AbsFilePath.create (Path.Combine(root, "Lib", "Code.fs")) ], [])
        graph.RegisterProject(app, [ AbsFilePath.create (Path.Combine(root, "App", "Code.fs")) ], [ lib ])

        let host = PluginHost.create (Unchecked.defaultof<_>) root

        host.RegisterHandler(
            BuildPlugin.create "dotnet" "build App/App.fsproj --disable-build-servers" [] graph [] None [] None
        )

        host.EmitFileChanged(SourceChanged [ Path.Combine(root, "Lib", "Code.fs") ])
        waitForTerminalStatus host "build" (remaining clock 600000)

        let builds =
            FsHotWatch.BuildTimings.within
                (FsHotWatch.BuildTimings.recordPath root)
                (DateTime.UtcNow.AddHours -1.0)
                (DateTime.UtcNow.AddMinutes 1.0)

        let compiled = builds |> List.collect _.Compile |> List.map _.Project |> List.sort

        test <@ builds.Length = 1 @>
        test <@ compiled = [ "App"; "Lib" ] @>
        test <@ builds |> List.collect _.Compile |> List.forall (fun p -> p.Ms > 0L) @>)

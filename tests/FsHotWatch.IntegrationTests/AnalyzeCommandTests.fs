module FsHotWatch.Tests.AnalyzeCommandTests

open System.IO
open Xunit
open FsHotWatch.Tests.TestHelpers
open FsHotWatch.Tests.ColdCheckFixture

// FSHW-217: `fshw analyze` through the real CLI, over a repository that configures a build,
// a test project and one real analyzer. The test body and the build both leave a mark when
// they run, so "only the analyzers ran" is observed, not inferred.

/// `ExampleAnalyzer` reports the wildcard beside a union case.
let private withWildcard =
    "module ColdProbe.Value\n\nlet answer () =\n    match Some 2 with\n    | Some n -> n\n    | _ -> 0\n"

let private withoutWildcard = withWildcard.Replace("| _ ->", "| None ->")

let private analyzersConfig (analyzerPath: string) =
    let path = System.Text.Json.JsonSerializer.Serialize analyzerPath

    config.Replace("\"lint\": false,", $"\"lint\": false,\n  \"analyzers\": {{ \"paths\": [%s{path}] }},")

[<Fact(Timeout = 900000)>]
let ``analyze names the one finding, runs no test and leaves no daemon, and is clean once it is fixed`` () =
    let clock = budget ()

    withTempDir "fshw-analyze" (fun root ->
        let directory = Path.Combine(root, "tests", "ColdProbe")
        let value = Path.Combine(directory, "Value.fs")
        Directory.CreateDirectory directory |> ignore
        File.WriteAllText(Path.Combine(directory, "ColdProbe.fsproj"), project)

        File.WriteAllText(Path.Combine(root, ".fshw.json"), analyzersConfig IntegrationTests.exampleAnalyzerPath.Value)

        File.WriteAllText(value, withWildcard)
        File.WriteAllText(Path.Combine(directory, "Tests.fs"), testSource "ColdProbe")
        initialize clock root

        let restored, restoreText =
            run clock root "dotnet" [ "restore"; "tests/ColdProbe/ColdProbe.fsproj" ]

        Assert.True((restored = 0), restoreText)

        let analyze () =
            run clock root "dotnet" [ cliAssembly (); "analyze" ]

        let assertOnlyAnalyzersRan (text: string) =
            Assert.False(File.Exists(markerPath root "ColdProbe"), $"analyze ran a test:\n{text}")
            Assert.False(Directory.Exists(Path.Combine(root, ".fshw", "test-runs")), $"analyze ran tests:\n{text}")
            // Evaluating the project creates an empty `bin/`; only a build puts the assembly there.
            let assembly = Path.Combine(directory, "bin", "Debug", "net10.0", "ColdProbe.dll")
            Assert.False(File.Exists assembly, $"analyze built the tree:\n{text}")
            Assert.False(File.Exists(FsHotWatch.PidFile.daemonPath root), $"analyze left a daemon:\n{text}")

        let red, redText = analyze ()
        Assert.True((red = 1), redText)
        // Warnings as errors, as the check has them: the analyzer reports a warning.
        Assert.Contains("tests/ColdProbe/Value.fs(6,", redText)
        Assert.Contains("analyze: 1 failing", redText)
        Assert.Equal(withWildcard, File.ReadAllText value)
        assertOnlyAnalyzersRan redText

        File.WriteAllText(value, withoutWildcard)
        let green, greenText = analyze ()
        Assert.True((green = 0), greenText)
        assertOnlyAnalyzersRan greenText

        // A tree that does not type-check is neither.
        File.WriteAllText(value, withoutWildcard.Replace("Some 2", "missing"))
        let broken, brokenText = analyze ()
        Assert.True((broken = 2), brokenText)
        Assert.Contains("could not finish", brokenText))

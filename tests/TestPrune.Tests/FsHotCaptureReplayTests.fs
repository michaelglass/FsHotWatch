module TestPrune.Tests.FsHotCaptureReplayTests

open System
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Text
open Swensen.Unquote
open TestPrune.AstAnalyzer
open Xunit

let private archivePath =
    FsHotWatch.TestRoots.RepositoryTree.path "tests/TestPrune.Tests/Fixtures/FcsTraversal/FsHotFaithfulCapture.zip"

let private sha256 path =
    use stream = File.OpenRead path
    SHA256.HashData(stream) |> Convert.ToHexString |> _.ToLowerInvariant()

let private verifyCaptureIntegrity captureRoot =
    let checksumPath = Path.Combine(captureRoot, "SHA256SUMS")
    let checksumLines = File.ReadAllLines checksumPath
    test <@ checksumLines.Length = 97 @>

    for line in checksumLines do
        let separator = line.IndexOf("  ./", StringComparison.Ordinal)
        test <@ separator = 64 @>
        let expected = line.Substring(0, separator)

        let relative =
            line.Substring(separator + 4).Replace('/', Path.DirectorySeparatorChar)

        let path = Path.Combine(captureRoot, relative)
        test <@ File.Exists path @>
        test <@ sha256 path = expected @>

    let count (pattern: string) =
        // FSHW-WALK-001 ok: this test unpacked the capture into a directory of its own, and
        // unpacking a zip makes no symlink. `SafeWalk` would miss the reference assemblies,
        // which lie under `obj/`.
        Directory.EnumerateFiles(captureRoot, pattern, SearchOption.AllDirectories)
        |> Seq.length

    let sourceCount = count "*.fs"
    let referenceCount = count "*.dll"

    test <@ sourceCount = 82 @>
    test <@ referenceCount = 9 @>

    for optionsPath in Directory.EnumerateFiles(Path.Combine(captureRoot, "options"), "*.opts.txt") do
        let text = File.ReadAllText optionsPath
        test <@ not (text.Contains("/Users/", StringComparison.Ordinal)) @>

        let withoutAllowedPlaceholders =
            text.Replace("${CAPTURE_ROOT}", "").Replace("${NUGET_PACKAGES}", "").Replace("${DOTNET_ROOT}", "")

        test <@ not (withoutAllowedPlaceholders.Contains("${", StringComparison.Ordinal)) @>

let private parseCount (prefix: string) (line: string) =
    if
        not (
            line.StartsWith(prefix, StringComparison.Ordinal)
            && line.EndsWith("):", StringComparison.Ordinal)
        )
    then
        failwith $"Invalid captured-options section: %s{line}"

    Int32.Parse(line.Substring(prefix.Length, line.Length - prefix.Length - 2))

let private parseOptions captureRoot nugetPackages dotnetRoot path =
    let lines = File.ReadAllLines path
    let mutable index = 0

    let next () =
        let value = lines[index]
        index <- index + 1
        value

    let projectLine = next ()
    test <@ projectLine.StartsWith("# Project: ", StringComparison.Ordinal) @>

    let replaceRoots (value: string) =
        value
            .Replace("${CAPTURE_ROOT}", captureRoot, StringComparison.Ordinal)
            .Replace("${NUGET_PACKAGES}", nugetPackages, StringComparison.Ordinal)
            .Replace("${DOTNET_ROOT}", dotnetRoot, StringComparison.Ordinal)

    let activeNetCoreRefRoot =
        let packRoot = Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref")

        Directory.EnumerateDirectories packRoot
        |> Seq.choose (fun directory ->
            match Version.TryParse(Path.GetFileName directory) with
            | true, version when Directory.Exists(Path.Combine(directory, "ref", "net10.0")) ->
                Some(version, Path.Combine(directory, "ref", "net10.0"))
            | _ -> None)
        |> Seq.sortByDescending fst
        |> Seq.tryHead
        |> Option.map snd
        |> Option.defaultWith (fun () -> failwith $"No net10.0 reference pack found below %s{packRoot}")

    let resolveOption (value: string) =
        let capturedRefPrefix =
            "-r:${DOTNET_ROOT}/packs/Microsoft.NETCore.App.Ref/10.0.9/ref/net10.0/"

        if value.StartsWith(capturedRefPrefix, StringComparison.Ordinal) then
            "-r:"
            + Path.Combine(activeNetCoreRefRoot, value.Substring(capturedRefPrefix.Length))
        else
            replaceRoots value

    let readSection prefix =
        let count = next () |> parseCount prefix

        Array.init count (fun _ ->
            let line = next ()
            test <@ line.StartsWith("  ", StringComparison.Ordinal) @>
            line.Substring(2))

    let sourceFiles = readSection "# SourceFiles ("
    let otherOptions = readSection "# OtherOptions ("
    let referencedProjects = readSection "# ReferencedProjects ("
    test <@ index = lines.Length @>

    let resolveSource (value: string) =
        if value.StartsWith("${NUGET_PACKAGES}/", StringComparison.Ordinal) then
            let relative = value.Substring("${NUGET_PACKAGES}/".Length)
            let bundled = Path.Combine(captureRoot, "external", "nuget", relative)
            if File.Exists bundled then bundled else replaceRoots value
        else
            replaceRoots value

    { ProjectFileName = projectLine.Substring("# Project: ".Length) |> replaceRoots
      ProjectId = None
      SourceFiles = sourceFiles |> Array.map resolveSource
      OtherOptions = otherOptions |> Array.map resolveOption
      ReferencedProjects = [||]
      IsIncompleteTypeCheckEnvironment = false
      UseScriptResolutionRules = false
      LoadTime = DateTime.UtcNow
      UnresolvedReferences = None
      OriginalLoadReferences = []
      Stamp = None },
    referencedProjects |> Array.map replaceRoots

let private replay
    (checker: FSharpChecker)
    (captureRoot: string)
    (nugetPackages: string)
    (dotnetRoot: string)
    (optionsName: string)
    (targetRelative: string)
    (expectedUses: int)
    (expectedDefinitions: int)
    =
    let options, referencedProjects =
        parseOptions captureRoot nugetPackages dotnetRoot (Path.Combine(captureRoot, "options", optionsName))

    test <@ options.SourceFiles |> Array.forall File.Exists @>
    // ReferencedProjects is provenance from project cracking. FCS consumes the
    // corresponding compiled `-r:` entries in OtherOptions for this file replay.
    test <@ referencedProjects.Length >= 1 @>

    let missingReferences =
        options.OtherOptions
        |> Array.choose (fun option ->
            if
                option.StartsWith("-r:", StringComparison.Ordinal)
                && not (File.Exists(option.Substring(3)))
            then
                Some(option.Substring(3))
            else
                None)

    if missingReferences.Length > 0 then
        let joined = String.concat "; " missingReferences
        failwith $"Captured options have missing references: %s{joined}"

    let target = Path.Combine(captureRoot, targetRelative)
    let source = File.ReadAllText target

    let parseResults, answer =
        checker.ParseAndCheckFileInProject(target, 0, SourceText.ofString source, options)
        |> Async.RunSynchronously

    let checkResults =
        match answer with
        | FSharpCheckFileAnswer.Succeeded results -> results
        | FSharpCheckFileAnswer.Aborted -> failwith $"Captured FCS replay aborted for %s{targetRelative}"

    let uses = checkResults.GetAllUsesOfAllSymbolsInFile() |> Seq.toArray
    test <@ uses.Length = expectedUses @>
    test <@ uses |> Array.sumBy (fun use' -> if use'.IsFromDefinition then 1 else 0) = expectedDefinitions @>
    source, parseResults, checkResults, uses

[<Collection("FCS-AstAnalyzer")>]
type ``faithful FsHot FCS capture``() =

    [<Fact>]
    member _.``archive is deterministic and semantic replay matches captured measurements``() =
        test <@ File.Exists archivePath @>
        test <@ sha256 archivePath = "c9846328cc5ba32622502d8bae05629beae320c0d0ba66d706bff4f2f7c048cc" @>

        use archive = ZipFile.OpenRead archivePath
        test <@ archive.Entries |> Seq.forall (fun entry -> entry.LastWriteTime.Year = 1980) @>

        let temp = FsHotWatch.TestRoots.TestRoot.freshPath "testprune-fshot-capture"

        Directory.CreateDirectory temp |> ignore

        try
            ZipFile.ExtractToDirectory(archivePath, temp, false)
            let captureRoot = Path.Combine(temp, "capture")
            test <@ File.Exists(Path.Combine(captureRoot, "MANIFEST.txt")) @>
            test <@ File.Exists(Path.Combine(captureRoot, "LICENSE.FsHotWatch")) @>
            test <@ File.Exists(Path.Combine(captureRoot, "LICENSE.xunit")) @>
            verifyCaptureIntegrity captureRoot

            let runSemanticReplay () =
                let rec findDotnetRoot (directory: DirectoryInfo) =
                    if Directory.Exists(Path.Combine(directory.FullName, "packs")) then
                        directory.FullName
                    elif isNull directory.Parent then
                        failwith "Could not locate the active .NET installation root"
                    else
                        findDotnetRoot directory.Parent

                let nugetPackages = FsHotWatch.TestRoots.NuGetCache.root ()

                let dotnetRoot =
                    Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()
                    |> DirectoryInfo
                    |> findDotnetRoot

                let checker = FSharpChecker.Create(keepAssemblyContents = true)

                let pluginSource, pluginParse, pluginCheck, _ =
                    replay
                        checker
                        captureRoot
                        nugetPackages
                        dotnetRoot
                        "FsHotWatch.TestPrune.opts.txt"
                        "src/FsHotWatch.TestPrune/TestPrunePlugin.fs"
                        7780
                        1134

                let testsSource, testsParse, testsCheck, testUses =
                    replay
                        checker
                        captureRoot
                        nugetPackages
                        dotnetRoot
                        "FsHotWatch.Tests.opts.txt"
                        "tests/FsHotWatch.Tests/TestPrunePluginTests.fs"
                        18593
                        2433

                let analyze maxVisits file source parse check =
                    let result, visits =
                        AnalysisTestHelpers.analyzeSourceFromResultsWithPolicy
                            maxVisits
                            true
                            file
                            source
                            parse
                            check
                            "FsHotCapture"

                    result, visits

                let pluginFile =
                    Path.Combine(captureRoot, "src/FsHotWatch.TestPrune/TestPrunePlugin.fs")

                let testsFile =
                    Path.Combine(captureRoot, "tests/FsHotWatch.Tests/TestPrunePluginTests.fs")

                let pluginResult, pluginVisits =
                    analyze 32768 pluginFile pluginSource pluginParse pluginCheck

                let allocatedBeforeTests = GC.GetAllocatedBytesForCurrentThread()

                let testsResult, testsVisits =
                    analyze 32768 testsFile testsSource testsParse testsCheck

                let testsAllocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBeforeTests

                test <@ pluginVisits = 7707 @>
                test <@ testsVisits = 27109 @>
                test <@ testsAllocated < 512L * 1024L * 1024L @>
                test <@ pluginResult |> Result.isOk @>
                test <@ testsResult |> Result.isOk @>

                // AUTOMATION-1733 added `StaticInit` edges and AUTOMATION-1572 the edges of
                // module scopes; every other edge is unchanged.
                let touchesScope (d: Dependency) =
                    [ d.FromSymbol; d.ToSymbol ]
                    |> List.exists _.StartsWith(SyntheticScopePrefix, StringComparison.Ordinal)

                let edgeCounts (result: Result<AnalysisResult, string>) =
                    result
                    |> Result.map (fun r ->
                        let others = r.Dependencies |> List.filter (touchesScope >> not)

                        others |> List.filter (fun d -> d.Kind <> StaticInit) |> List.length,
                        others |> List.filter (fun d -> d.Kind = StaticInit) |> List.length)

                test <@ edgeCounts pluginResult = Ok(1549, 2) @>
                test <@ edgeCounts testsResult = Ok(9629, 8) @>

                let lowPlugin, _ = analyze 4096 pluginFile pluginSource pluginParse pluginCheck
                let lowTests, _ = analyze 4096 testsFile testsSource testsParse testsCheck
                test <@ lowPlugin |> Result.isError @>
                test <@ lowTests |> Result.isError @>

                let boundaryTests, _ = analyze 27108 testsFile testsSource testsParse testsCheck
                test <@ boundaryTests |> Result.isError @>

                let uncachedTests, uncachedTestsVisits =
                    AnalysisTestHelpers.analyzeSourceFromResultsWithPolicy
                        32768
                        false
                        testsFile
                        testsSource
                        testsParse
                        testsCheck
                        "FsHotCapture"

                test <@ uncachedTests |> Result.isOk @>
                test <@ uncachedTestsVisits = 27493 @>

                let uncachedDependencies = uncachedTests |> Result.map _.Dependencies
                let cachedDependencies = testsResult |> Result.map _.Dependencies
                test <@ uncachedDependencies = cachedDependencies @>

                let memoThreshold = 27300

                let memoThresholdResult, memoThresholdVisits =
                    analyze memoThreshold testsFile testsSource testsParse testsCheck

                let uncachedThresholdResult, _ =
                    AnalysisTestHelpers.analyzeSourceFromResultsWithPolicy
                        memoThreshold
                        false
                        testsFile
                        testsSource
                        testsParse
                        testsCheck
                        "FsHotCapture"

                test <@ memoThresholdVisits = testsVisits @>
                test <@ memoThresholdResult |> Result.isOk @>
                test <@ uncachedThresholdResult |> Result.isError @>

                let checkFileSymbols =
                    testUses
                    |> Array.filter (fun use' -> use'.Symbol.DisplayName = "CheckFile")
                    |> Array.map _.Symbol

                test <@ checkFileSymbols.Length = 32 @>

                test
                    <@
                        checkFileSymbols
                        |> Array.map Runtime.CompilerServices.RuntimeHelpers.GetHashCode
                        |> Array.distinct
                        |> Array.length = 32
                    @>

                test <@ TestHelpers.testGenericEdgeSemanticKeyDistinctCount checkFileSymbols = 1 @>

                let dependencies =
                    match testsResult with
                    | Ok result -> result
                    | Error message -> failwith message

                test
                    <@
                        dependencies.Dependencies
                        |> List.exists (fun edge ->
                            edge.FromSymbol.EndsWith("withSingleProjectHarness", StringComparison.Ordinal)
                            && edge.ToSymbol.EndsWith("TestConfig", StringComparison.Ordinal))
                    @>

            runSemanticReplay ()
        finally
            Directory.Delete(temp, true)

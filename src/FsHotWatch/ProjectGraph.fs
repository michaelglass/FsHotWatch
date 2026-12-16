module FsHotWatch.ProjectGraph

open System.Collections.Concurrent
open System.IO
open System.Xml.Linq
open FsHotWatch.Events

/// Read-only view of the project graph for consumers that don't need mutation.
type IProjectGraphReader =
    abstract GetProjectForFile: filePath: AbsFilePath -> AbsProjectPath option
    abstract GetProjectsForFile: filePath: AbsFilePath -> AbsProjectPath list
    abstract GetSourceFiles: projectPath: AbsProjectPath -> AbsFilePath list
    abstract GetDependents: projectPath: AbsProjectPath -> AbsProjectPath list
    abstract GetAffectedProjects: changedFiles: AbsFilePath list -> AbsProjectPath list
    abstract GetAllProjects: unit -> AbsProjectPath list
    abstract GetAllFiles: unit -> AbsFilePath list
    /// First <TargetFramework> (or first entry of <TargetFrameworks>) parsed at
    /// fsproj registration time. None if the .fsproj declared neither.
    abstract GetTargetFramework: projectPath: AbsProjectPath -> string option
    /// The project's primary build output: MSBuild's own `TargetPath` when discovery
    /// recorded one, else `<projDir>/bin/Debug/<TFM>/<projectName>.dll` inferred from a
    /// parsed `<TargetFramework>`. None when neither is available.
    abstract GetCanonicalDllPath: projectPath: AbsProjectPath -> string option
    /// Latest `LastWriteTimeUtc` across the project's on-disk AUTHORED sources —
    /// compile items under the project's own `bin/`/`obj/` are build OUTPUT and are
    /// excluded, so this can be compared against one. None when the project has no
    /// authored sources, or every one of their paths is missing.
    abstract GetNewestSource: projectPath: AbsProjectPath -> StaleArtifacts.StampedFile option

/// Extract the first <TargetFramework> or first entry of <TargetFrameworks>
/// from a loaded .fsproj XDocument. Public for unit testing.
let extractTargetFramework (doc: System.Xml.Linq.XDocument) : string option =
    let tryDescendant name =
        doc.Descendants() |> Seq.tryFind (fun e -> e.Name.LocalName = name)

    match tryDescendant "TargetFramework" with
    | Some e when not (System.String.IsNullOrWhiteSpace e.Value) -> Some(e.Value.Trim())
    | _ ->
        match tryDescendant "TargetFrameworks" with
        | Some e ->
            e.Value.Split(';')
            |> Array.map (fun s -> s.Trim())
            |> Array.tryFind (System.String.IsNullOrEmpty >> not)
        | None -> None

/// Tracks project structure: which files belong to which project,
/// which projects reference which, and dependency ordering.
type ProjectGraph() as this =
    let fileToProjects = ConcurrentDictionary<AbsFilePath, AbsProjectPath list>()
    let projectFiles = ConcurrentDictionary<AbsProjectPath, AbsFilePath list>()
    let projectReferences = ConcurrentDictionary<AbsProjectPath, AbsProjectPath list>()
    let projectDependents = ConcurrentDictionary<AbsProjectPath, AbsProjectPath list>()
    let targetFrameworks = ConcurrentDictionary<AbsProjectPath, string>()

    // MSBuild's own `TargetPath` — the real primary output. The
    // canonical path below INFERS one from the project file name and TFM, and
    // both halves of that inference are wrong in production: the TFM only ever
    // reaches this graph through `RegisterFromFsproj`, which has zero callers in
    // `src/`, and the file name is not the assembly name for any project with a
    // custom `<AssemblyName>` (this repo has one: FsHotWatch.Rules builds
    // FsHotWatch.ConventionAnalyzers.dll). A recorded path needs neither guess.
    let outputPaths = ConcurrentDictionary<AbsProjectPath, string>()

    let appendIfAbsent (dict: ConcurrentDictionary<'K, 'V list>) (key: 'K) (value: 'V) =
        dict.AddOrUpdate(
            key,
            [ value ],
            fun _ existing ->
                if List.contains value existing then
                    existing
                else
                    value :: existing
        )
        |> ignore

    /// Clear all state so the next round of RegisterProject/RegisterFromFsproj calls
    /// rebuild from scratch. Call before re-discovery to remove deleted projects,
    /// removed files, and stale dependent relationships.
    member _.PrepareForRediscovery() =
        fileToProjects.Clear()
        projectFiles.Clear()
        projectReferences.Clear()
        projectDependents.Clear()
        targetFrameworks.Clear()
        outputPaths.Clear()

    /// Register a project with its source files and references.
    member _.RegisterProject
        (projectPath: AbsProjectPath, sourceFiles: AbsFilePath list, references: AbsProjectPath list)
        =
        projectFiles[projectPath] <- sourceFiles

        for file in sourceFiles do
            appendIfAbsent fileToProjects file projectPath

        projectReferences[projectPath] <- references

        for ref in references do
            appendIfAbsent projectDependents ref projectPath

    /// Parse a .fsproj file and register it. Returns (sourceFiles, projectReferences).
    member this.RegisterFromFsproj(fsprojPath: string) =
        let absPath = AbsProjectPath.create fsprojPath
        let absPathStr = AbsProjectPath.value absPath
        let doc = XDocument.Load(absPathStr)
        let projDir = Path.GetDirectoryName(absPathStr)

        let sourceFiles =
            doc.Descendants(XName.Get "Compile")
            |> Seq.choose (fun el ->
                let inc = el.Attribute(XName.Get "Include")

                if inc <> null then
                    Some(AbsFilePath.create (Path.Combine(projDir, inc.Value)))
                else
                    None)
            |> Seq.toList

        let references =
            doc.Descendants(XName.Get "ProjectReference")
            |> Seq.choose (fun el ->
                let inc = el.Attribute(XName.Get "Include")

                if inc <> null then
                    Some(AbsProjectPath.create (Path.Combine(projDir, inc.Value)))
                else
                    None)
            |> Seq.toList

        match extractTargetFramework doc with
        | Some tfm -> targetFrameworks[absPath] <- tfm
        | None -> ()

        this.RegisterProject(absPath, sourceFiles, references)
        (sourceFiles, references)

    /// record MSBuild's real `TargetPath` for a project.
    ///
    /// Called from the live discovery path, which is what makes artifact
    /// examination reachable in a daemon at all: before this, `GetCanonicalDllPath`
    /// returned `None` for every project in production, so `verifyArtifactsFresh`
    /// returned `[]` unconditionally and two shipped gates had never looked at an
    /// artifact.
    member _.RegisterProjectOutput(projectPath: AbsProjectPath, targetPath: string) =
        if not (System.String.IsNullOrWhiteSpace targetPath) then
            outputPaths[projectPath] <- targetPath

    /// The recorded MSBuild output path, if discovery supplied one.
    member _.GetRecordedOutputPath(projectPath: AbsProjectPath) : string option =
        match outputPaths.TryGetValue(projectPath) with
        | true, path -> Some path
        | false, _ -> None

    /// Get the parsed <TargetFramework> for a project, or None if not registered.
    member _.GetTargetFramework(projectPath: AbsProjectPath) : string option =
        match targetFrameworks.TryGetValue(projectPath) with
        | true, tfm -> Some tfm
        | false, _ -> None

    /// Get the project that owns a file, or None.
    /// For shared files, returns the first registered project.
    member _.GetProjectForFile(filePath: AbsFilePath) : AbsProjectPath option =
        match fileToProjects.TryGetValue(filePath) with
        | true, (first :: _) -> Some first
        | _ -> None

    /// Get all projects that contain the given file.
    member _.GetProjectsForFile(filePath: AbsFilePath) : AbsProjectPath list =
        match fileToProjects.TryGetValue(filePath) with
        | true, projects -> projects
        | false, _ -> []

    /// Get all source files for a project.
    member _.GetSourceFiles(projectPath: AbsProjectPath) : AbsFilePath list =
        match projectFiles.TryGetValue(projectPath) with
        | true, files -> files
        | false, _ -> []

    /// Get direct project references for a project.
    member _.GetReferences(projectPath: AbsProjectPath) : AbsProjectPath list =
        match projectReferences.TryGetValue(projectPath) with
        | true, refs -> refs
        | false, _ -> []

    /// Get projects that directly depend on the given project.
    member _.GetDependents(projectPath: AbsProjectPath) : AbsProjectPath list =
        match projectDependents.TryGetValue(projectPath) with
        | true, deps -> deps
        | false, _ -> []

    /// Get all projects transitively affected by a change in the given project.
    /// Returns in topological order (changed project first, then dependents).
    member this.GetTransitiveDependents(projectPath: AbsProjectPath) : AbsProjectPath list =
        let mutable visited = Set.empty
        let mutable result = []

        let rec walk proj =
            if not (visited |> Set.contains proj) then
                visited <- visited |> Set.add proj
                result <- proj :: result

                for dep in this.GetDependents(proj) do
                    walk dep

        walk projectPath
        result |> List.rev

    /// Get all projects affected by changes to the given files.
    /// Single DFS from all changed projects (efficient when multiple projects change).
    member this.GetAffectedProjects(changedFiles: AbsFilePath list) : AbsProjectPath list =
        let roots =
            changedFiles
            |> List.collect (fun f -> this.GetProjectsForFile(f))
            |> List.distinct

        let mutable visited = Set.empty
        let mutable result = []

        let rec walk proj =
            if not (Set.contains proj visited) then
                visited <- Set.add proj visited
                result <- proj :: result

                for dep in this.GetDependents(proj) do
                    walk dep

        for root in roots do
            walk root

        result |> List.rev

    /// Get all registered projects.
    member _.GetAllProjects() : AbsProjectPath list = projectFiles.Keys |> Seq.toList

    /// Get all registered file paths across all projects.
    member _.GetAllFiles() : AbsFilePath list = fileToProjects.Keys |> Seq.toList

    /// Build the canonical compiled-DLL path for a project:
    /// `<projDir>/bin/Debug/<TFM>/<projectName>.dll`. Configuration is hardcoded
    /// "Debug" — matches BuildPlugin, which doesn't thread Configuration through
    /// either. Returns None when the TFM couldn't be parsed at registration time.
    member this.GetCanonicalDllPath(projectPath: AbsProjectPath) : string option =
        // prefer what MSBuild SAID over what we can infer. The
        // inference below is kept as the fallback for the fsproj-parse
        // registration path (tests, and any consumer not going through
        // discovery), but it cannot answer for a custom `<AssemblyName>` and it
        // needs a TFM that the live path never supplies.
        match this.GetRecordedOutputPath(projectPath) with
        | Some recorded -> Some recorded
        | None ->

            match this.GetTargetFramework(projectPath) with
            | None -> None
            | Some tfm ->
                let projPath = AbsProjectPath.value projectPath
                let projDir = Path.GetDirectoryName(projPath)
                let projName = Path.GetFileNameWithoutExtension(projPath)
                Some(Path.Combine(projDir, "bin", "Debug", tfm, projName + ".dll"))

    /// The most recently written of the project's on-disk AUTHORED sources, with its time.
    /// None when the project has no such sources or every one of their paths is
    /// missing.
    ///
    /// Sources under the project's own `bin/`/`obj/` are EXCLUDED,
    /// and that exclusion is the whole reason an answer from here can be compared
    /// against a build output at all.
    ///
    /// The only caller is `BuildPlugin.examineArtifact`, asking "did a source change
    /// after the DLL was written?" — i.e. did an EDIT outrun the build. But the
    /// compile-item list MSBuild hands the daemon includes generated files:
    /// `obj/<cfg>/<tfm>/<Project>.AssemblyInfo.fs` is a compile item of every SDK
    /// project, and every design-time evaluation rewrites it. Project DISCOVERY is a
    /// design-time evaluation. So each discovery pass restamped every project's
    /// newest "source" to a moment strictly after the last build's outputs, and the
    /// gate read a tree nobody had touched as universally stale.
    ///
    /// That is not a hypothesis. Over the report-only observation window
    /// (~40 workspaces of the consuming repo, 2026-08-18..23), 2090 stale findings
    /// were logged and 91% of them fell within 90s of an `MSBuild evaluation`
    /// pass in the same daemon log. Promoting the gate to reddening with this in
    /// place would have failed essentially every build in every workspace, on the
    /// first discovery after each one — which is exactly the failure mode the
    /// report-only rollout was chosen to avoid.
    ///
    /// TestPrune's independent `ArtifactFreshness` never had the bug: it walks the
    /// disk under `SafeWalk.SourceExcludedDirs`, whose own doc comment names this
    /// precise trap. The two now agree because they are stated in terms of the same
    /// fact (`SafeWalk.BuildOutputDirs`), not because they were separately taught it.
    member this.GetNewestSource(projectPath: AbsProjectPath) : StaleArtifacts.StampedFile option =
        let projectDir = Path.GetDirectoryName(AbsProjectPath.value projectPath)

        this.GetSourceFiles(projectPath)
        |> List.choose (fun f ->
            let path = AbsFilePath.value f

            if SafeWalk.isBuildOutput projectDir path then
                None
            elif File.Exists path then
                Some(StaleArtifacts.StampedFile.read path)
            else
                None)
        |> function
            | [] -> None
            | files -> Some(files |> List.maxBy _.WrittenAt)

    /// Group projects into parallel tiers where each tier's projects
    /// have all dependencies satisfied by earlier tiers.
    ///
    /// Each tier is in ordinal path order, never the map's: its string hash is seeded per
    /// process. A file compiled into two projects of one tier is checked by the first of
    /// them a scan reaches (`Daemon.freshForTier`), and its check record is that project's
    /// (AUTOMATION-1432). In hash order a restart checked it under the other project and
    /// missed its record, and the records of every file compiled after it there.
    member this.GetParallelTiers() : AbsProjectPath list list =
        let projects =
            this.GetAllProjects()
            |> List.sortWith (fun a b -> System.String.CompareOrdinal(AbsProjectPath.value a, AbsProjectPath.value b))

        let allProjects = projects |> Set.ofList

        let rec buildTiers remaining (sortedSet: Set<AbsProjectPath>) acc =
            if remaining |> List.isEmpty then
                acc |> List.rev
            else
                let ready, blocked =
                    remaining
                    |> List.partition (fun proj ->
                        this.GetReferences(proj)
                        |> List.filter allProjects.Contains
                        |> List.forall sortedSet.Contains)

                if ready.IsEmpty then
                    List.rev (remaining :: acc)
                else
                    let newSet = ready |> List.fold (fun s p -> Set.add p s) sortedSet
                    buildTiers blocked newSet (ready :: acc)

        buildTiers projects Set.empty []

    /// Topological sort of all registered projects (dependencies before dependents).
    member this.GetTopologicalOrder() : AbsProjectPath list =
        this.GetParallelTiers() |> List.collect id

    interface IProjectGraphReader with
        member _.GetProjectForFile(filePath) = this.GetProjectForFile(filePath)
        member _.GetProjectsForFile(filePath) = this.GetProjectsForFile(filePath)
        member _.GetSourceFiles(projectPath) = this.GetSourceFiles(projectPath)
        member _.GetDependents(projectPath) = this.GetDependents(projectPath)
        member _.GetAffectedProjects(changedFiles) = this.GetAffectedProjects(changedFiles)
        member _.GetAllProjects() = this.GetAllProjects()
        member _.GetAllFiles() = this.GetAllFiles()
        member _.GetTargetFramework(projectPath) = this.GetTargetFramework(projectPath)
        member _.GetCanonicalDllPath(projectPath) = this.GetCanonicalDllPath(projectPath)
        member _.GetNewestSource(projectPath) = this.GetNewestSource(projectPath)

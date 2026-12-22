/// An edit to a file tests declare with `[<DependsOnFile>]` or `[<DependsOnGlob>]`, and the
/// classes that answer for it (AUTOMATION-1597).
///
/// The declaration is the edge the symbol diff cannot see: it says which tests read the file.
/// So a moved path that is declared costs its declaring classes, where an undeclared one
/// costs every project in full (`SymbolFreeEdit`).
module FsHotWatch.TestPrune.DeclaredFiles

open System
open TestPrune.AstAnalyzer
open TestPrune.Domain
open TestPrune.ImpactAnalysis
open FsHotWatch
open FsHotWatch.TestPrune.InputTrees
open FsHotWatch.TestPrune.PluginTypes

/// The declared paths that moved, and what runs for them.
type Answered =
    {
        /// The moved paths these classes answer for, so nothing else runs for them.
        /// Repo-relative, sorted; an entry for a declared file that is gone names the file.
        /// A declared path that is also a build input is not among them: its declaring classes
        /// run, and what the build or the symbol diff owes for it is still owed.
        Paths: string list
        /// The symbols that declare them, sorted: the seeds of the edit.
        Seeds: string list
        /// The classes covering those symbols, by project. Never empty.
        Classes: Map<string, string list>
        /// The projects among them the composition-root fail-safe restored.
        Restored: Set<string>
    }

/// What a launch owes the declared files that moved.
[<RequireQualifiedAccess>]
type DeclaredFileEdit =
    /// No declared file moved, or none can be told from an undeclared one: every moved path
    /// is answered as if nothing were declared.
    | NotAnswered
    | Answered of Answered

/// The impact index, as far as this reads it.
type Index =
    {
        Dependencies: FileDependencies
        /// The runnable tests a set of seed symbols selects.
        Affected: string list -> AffectedSelection
        /// Whether a repo-relative path is an input of a build or of the index itself: what it
        /// changes reaches past the tests that declare it.
        IsBuildInput: string -> bool
    }

module DeclaredFileEdit =
    /// The path a manifest entry is about: the declared path, for the entry standing for a
    /// declaration that matches no file.
    let private subject (entry: string) =
        if entry.StartsWith(DeclaredTestInputs.SentinelPrefix, StringComparison.Ordinal) then
            entry.Substring DeclaredTestInputs.SentinelPrefix.Length
        else
            entry

    /// The declared files that moved between `evidence` and `current`, and the classes to run for
    /// them. The caller must hold an index that describes the sources of `current`: one that does
    /// not may lack a declaration just written.
    let between (index: Index) (evidence: ReceiptTree) (current: ReceiptTree) : DeclaredFileEdit =
        match index.Dependencies.Unreadable with
        // One that cannot be read may name any path, so no subset is provably enough.
        | _ :: _ -> DeclaredFileEdit.NotAnswered
        | [] ->
            let delta = ReceiptInputTree.delta evidence.Entries current.Entries

            let answered =
                delta.Changed @ delta.Added @ delta.Removed
                |> List.map subject
                |> List.distinct
                |> List.choose (fun path ->
                    match index.Dependencies.DeclaredBy path with
                    | [] -> None
                    | seeds ->
                        let selection = index.Affected seeds

                        // A declaration no runnable test covers names nobody to ask, so its path
                        // is an undeclared one.
                        if List.isEmpty selection.Tests then
                            None
                        else
                            Some(path, seeds, selection))

            match answered with
            | [] -> DeclaredFileEdit.NotAnswered
            | answered ->
                DeclaredFileEdit.Answered
                    { Paths =
                        answered
                        |> List.map (fun (path, _, _) -> path)
                        |> List.filter (index.IsBuildInput >> not)
                        |> List.sort
                      Seeds =
                        answered
                        |> List.collect (fun (_, seeds, _) -> seeds)
                        |> List.distinct
                        |> List.sort
                      Classes =
                        answered
                        |> List.collect (fun (_, _, selection) -> selection.Tests)
                        |> List.groupBy _.TestProject
                        |> List.map (fun (project, tests) ->
                            project, tests |> List.map _.TestClass |> List.distinct |> List.sort)
                        |> Map.ofList
                      Restored =
                        answered
                        |> List.map (fun (_, _, selection) -> selection.RestoredProjects)
                        |> Set.unionMany }

    /// `tree` without the entries the edit answers for: what is left to answer of the move.
    /// Its identity stays the whole tree's, since that names the tree the run is bound to.
    let withoutAnswered (edit: DeclaredFileEdit) (tree: ReceiptTree) : ReceiptTree =
        match edit with
        | DeclaredFileEdit.NotAnswered -> tree
        | DeclaredFileEdit.Answered answered ->
            let paths = Set.ofList answered.Paths

            { tree with
                Entries =
                    tree.Entries
                    |> List.filter (fun (entry, _) -> not (paths.Contains(subject entry))) }

    /// The classes to run for it, by project; none when it is not answered.
    let classesOf (edit: DeclaredFileEdit) : Map<string, string list> =
        match edit with
        | DeclaredFileEdit.NotAnswered -> Map.empty
        | DeclaredFileEdit.Answered answered -> answered.Classes

    /// `selected` with the edit's classes added. A project already selected whole (`[]`) stays whole.
    let addTo (selected: Map<string, string list>) (edit: DeclaredFileEdit) : Map<string, string list> =
        (selected, classesOf edit)
        ||> Map.fold (fun selected project classes ->
            match Map.tryFind project selected with
            | Some [] -> selected
            | Some already -> Map.add project (List.distinct (already @ classes)) selected
            | None -> Map.add project classes selected)

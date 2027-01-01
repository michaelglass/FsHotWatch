namespace FsHotWatch

open System.IO
open FsHotWatch.Events

/// The registered files that hold no full check, at least one: how many, and the first of
/// them by name. Every surface that says a check is incomplete says it from this.
type UncheckedFiles =
    private
        { count: int
          named: string list }

    /// How many files are unchecked. Never below 1.
    member this.Count = this.count

    /// The first of them, repository-relative. Fewer than `Count` past
    /// `UncheckedFiles.MaxNamed`, and none from a daemon that sent only the count.
    member this.Named = this.named

module UncheckedFiles =
    /// How many files are named before the rest are only counted.
    [<Literal>]
    let MaxNamed = 10

    /// `count` unchecked files, of which `named` are known by name. `None` when there is none.
    let tryCreate (count: int) (named: string list) : UncheckedFiles option =
        if count > 0 then
            Some
                { count = count
                  named = named |> List.truncate (min count MaxNamed) }
        else
            None

    /// `files`, named relative to `repoRoot`. `None` when there is none.
    let ofFiles (repoRoot: string) (files: AbsFilePath list) : UncheckedFiles option =
        files
        |> List.map (fun file -> Path.GetRelativePath(repoRoot, AbsFilePath.value file).Replace('\\', '/'))
        |> List.sort
        |> tryCreate files.Length

    /// The sentence the terminal and `verdict.json` give as the reason.
    let describe (files: UncheckedFiles) : string =
        let count = $"%d{files.Count} file(s) could not be checked"

        match files.Named, files.Count - files.Named.Length with
        | [], _ -> count
        | named, 0 ->
            let names = String.concat ", " named
            $"%s{count}: %s{names}"
        | named, more ->
            let names = String.concat ", " named
            $"%s{count}: %s{names}, and %d{more} more"

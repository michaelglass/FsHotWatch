module TestPrune.Tests.SafeWalkTests

open System.IO
open Xunit
open Swensen.Unquote
open TestPrune

/// The 2026-07-13 wedge, reproduced in miniature: a directory containing TWO
/// self-loop symlinks (`a -> .`, `b -> .`) — the exact shape found in the Nix
/// store (ncurses-6.6-dev/include/{ncurses,ncursesw} -> `.`). Each level doubles
/// the reachable path count, so a walker that follows directory symlinks never
/// terminates. `Directory.GetFiles(root, "*", SearchOption.AllDirectories)` on
/// this tree hangs; SafeWalk must return promptly.
let private withSelfLoopTree (f: string -> unit) =
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "safewalk"
    Directory.CreateDirectory(root) |> ignore

    try
        let nested = Path.Combine(root, "nested")
        Directory.CreateDirectory(nested) |> ignore
        File.WriteAllText(Path.Combine(root, "top.fs"), "// top")
        File.WriteAllText(Path.Combine(nested, "deep.fs"), "// deep")

        // The killers: two symlinks in one directory, each pointing at that
        // same directory. Branching factor 2 per level.
        Directory.CreateSymbolicLink(Path.Combine(nested, "loopA"), nested) |> ignore
        Directory.CreateSymbolicLink(Path.Combine(nested, "loopB"), nested) |> ignore

        f root
    finally
        try
            Directory.Delete(root, true)
        with _ ->
            ()

[<Fact>]
let ``enumerateFiles terminates on a directory with self-loop symlinks`` () =
    withSelfLoopTree (fun root ->
        // The whole point: this returns AT ALL. Pre-fix, the AllDirectories walk
        // this replaced enumerated ~2^depth paths and never came back.
        let files = SafeWalk.enumerateFiles "*.fs" root

        let names = files |> List.map Path.GetFileName |> List.sort
        test <@ names = [ "deep.fs"; "top.fs" ] @>)

[<Fact>]
let ``enumerateFiles never yields a file reached through a symlinked directory`` () =
    withSelfLoopTree (fun root ->
        let files = SafeWalk.enumerateFiles "*.fs" root

        // deep.fs is reachable as nested/deep.fs, and ALSO as
        // nested/loopA/deep.fs, nested/loopA/loopB/deep.fs, ... — every one of
        // those is a symlink traversal. Exactly one real path must survive.
        let deepPaths = files |> List.filter (fun p -> Path.GetFileName p = "deep.fs")
        test <@ List.length deepPaths = 1 @>
        test <@ not (deepPaths.Head.Contains "loopA") @>
        test <@ not (deepPaths.Head.Contains "loopB") @>)

[<Fact>]
let ``enumerateFiles prunes bin and obj rather than filtering them afterwards`` () =
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "safewalk"
    Directory.CreateDirectory(root) |> ignore

    try
        let bin = Path.Combine(root, "bin")
        let obj = Path.Combine(root, "obj")
        Directory.CreateDirectory(bin) |> ignore
        Directory.CreateDirectory(obj) |> ignore
        File.WriteAllText(Path.Combine(root, "real.fs"), "// real")
        File.WriteAllText(Path.Combine(bin, "generated.fs"), "// generated")
        File.WriteAllText(Path.Combine(obj, "generated.fs"), "// generated")

        let files = SafeWalk.enumerateFiles "*.fs" root

        test <@ files |> List.map Path.GetFileName = [ "real.fs" ] @>
    finally
        try
            Directory.Delete(root, true)
        with _ ->
            ()

/// FSHW-165: the walk behind a recorded deep listing. What it does not enter still counts as
/// an entry, so such a directory appearing or going is seen.
[<Fact>]
let ``enumerateEntries ends on a symlink loop and enters no node_modules, listing both`` () =
    withSelfLoopTree (fun root ->
        let package = Path.Combine(root, "node_modules", "left-pad")
        Directory.CreateDirectory package |> ignore
        File.WriteAllText(Path.Combine(package, "index.js"), "// package")

        let entries =
            SafeWalk.enumerateEntries root
            |> List.map (fun p -> Path.GetRelativePath(root, p).Replace('\\', '/'))
            |> List.sort

        test
            <@
                entries = [ "nested"
                            "nested/deep.fs"
                            "nested/loopA"
                            "nested/loopB"
                            "node_modules"
                            "top.fs" ]
            @>)

[<Fact>]
let ``enumerateEntries returns empty for a missing root`` () =
    let missing = FsHotWatch.TestRoots.TestRoot.freshPath "safewalk-absent"

    test <@ SafeWalk.enumerateEntries missing |> List.isEmpty @>

[<Fact>]
let ``enumerateFiles returns empty for a missing root`` () =
    let missing = FsHotWatch.TestRoots.TestRoot.freshPath "safewalk-absent"

    test <@ SafeWalk.enumerateFiles "*.fs" missing |> List.isEmpty @>

[<Fact>]
let ``enumerateFiles stops at MaxDepth instead of recursing without bound`` () =
    // The belt-and-braces guard: even if a cycle somehow evaded the symlink
    // check (a bind mount, say), recursion must stop. Build a real tree one
    // level PAST the cap and assert the too-deep file is not returned while the
    // shallow one is.
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "safewalk-deep"

    Directory.CreateDirectory(root) |> ignore

    try
        File.WriteAllText(Path.Combine(root, "shallow.fs"), "// shallow")

        let deepest =
            [ 1 .. SafeWalk.MaxDepth + 1 ]
            |> List.fold
                (fun (dir: string) i ->
                    let next = Path.Combine(dir, $"d%d{i}")
                    Directory.CreateDirectory(next) |> ignore
                    next)
                root

        File.WriteAllText(Path.Combine(deepest, "toodeep.fs"), "// too deep")

        let names = SafeWalk.enumerateFiles "*.fs" root |> List.map Path.GetFileName

        test <@ List.contains "shallow.fs" names @>
        test <@ not (List.contains "toodeep.fs" names) @>
    finally
        try
            Directory.Delete(root, true)
        with _ ->
            ()

[<Fact>]
let ``enumerateFiles tolerates an unreadable subdirectory instead of faulting`` () =
    // Enumeration is best-effort: a permission hole must not fault the caller
    // (TestPrune walks repos it does not own every file of).
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "safewalk-perm"

    Directory.CreateDirectory(root) |> ignore

    try
        File.WriteAllText(Path.Combine(root, "readable.fs"), "// readable")
        let locked = Path.Combine(root, "locked")
        Directory.CreateDirectory(locked) |> ignore
        File.WriteAllText(Path.Combine(locked, "hidden.fs"), "// hidden")

        // Strip all permissions so GetFiles/GetDirectories throws inside the walk.
        File.SetUnixFileMode(locked, UnixFileMode.None)

        let names = SafeWalk.enumerateFiles "*.fs" root |> List.map Path.GetFileName

        // It returned rather than throwing, and still found what it could see.
        test <@ List.contains "readable.fs" names @>
    finally
        try
            File.SetUnixFileMode(
                Path.Combine(root, "locked"),
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )
        with _ ->
            ()

        try
            Directory.Delete(root, true)
        with _ ->
            ()

/// Another working copy checked out inside this one (`jj workspace add .workspaces/x`,
/// `git worktree add`, a clone) is a different tree; a submodule is part of this one.
[<Fact>]
let ``enumerateFiles skips nested working copies but walks submodules`` () =
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "safewalk"

    let write (relative: string) (text: string) =
        let path = Path.Combine(root, relative)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, text)

    try
        write "src/real.fs" "// real"
        write ".workspaces/other/src/copy.fs" "// another jj workspace"
        Directory.CreateDirectory(Path.Combine(root, ".workspaces/other/.jj")) |> ignore
        write "worktrees/feature/src/worktree.fs" "// a git worktree"
        write "worktrees/feature/.git" "gitdir: /repo/.git/worktrees/feature\n"
        write "clones/lib/src/clone.fs" "// an independent clone"
        Directory.CreateDirectory(Path.Combine(root, "clones/lib/.git")) |> ignore
        write "vendor/sub/src/submodule.fs" "// a submodule"
        write "vendor/sub/.git" "gitdir: ../../.git/modules/sub\n"

        let names =
            SafeWalk.enumerateFiles "*.fs" root |> List.map Path.GetFileName |> List.sort

        test <@ names = [ "real.fs"; "submodule.fs" ] @>
    finally
        try
            Directory.Delete(root, true)
        with _ ->
            ()

/// A `.git` pointer that cannot be read proves nothing, so its directory stays in the walk:
/// dropping sources on a guess is the direction that loses tests.
[<Fact>]
let ``enumerateFiles walks a directory whose git pointer cannot be read`` () =
    let root = FsHotWatch.TestRoots.TestRoot.freshPath "safewalk"
    let pointer = Path.Combine(root, "vendor/sub/.git")

    try
        Directory.CreateDirectory(Path.Combine(root, "vendor/sub")) |> ignore
        File.WriteAllText(Path.Combine(root, "vendor/sub/kept.fs"), "// kept")
        File.WriteAllText(pointer, "gitdir: /repo/.git/worktrees/sub\n")
        File.SetUnixFileMode(pointer, UnixFileMode.None)

        let names = SafeWalk.enumerateFiles "*.fs" root |> List.map Path.GetFileName

        test <@ names = [ "kept.fs" ] @>
    finally
        try
            File.SetUnixFileMode(pointer, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            Directory.Delete(root, true)
        with _ ->
            ()

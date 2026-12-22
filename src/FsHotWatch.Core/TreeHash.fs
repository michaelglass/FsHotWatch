/// The content address of the tree fshw verifies.
///
/// A verdict is a claim about a PARTICULAR tree, so it carries the hash of the tree it
/// verified and the consumer's rule is total: if `treeHash ≠ hash(current tree)`, the
/// verdict does not apply — never reuse it.
///
/// WHAT IS HASHED is decided by ONE rule, and `VerdictInputs` states it: a file
/// belongs in the tree hash iff changing it can change what a check concludes.
/// Applied, that is three sources, unioned:
///
///   * everything under the discovery roots (`src/`, `tests/`) that is not build
///     output, tooling state, or excluded by config — including CONTENT/FIXTURE
///     files, deliberately: a changed fixture MSBuild declines to re-copy can
///     otherwise let a suite run green against the OLD fixture;
///   * `VerdictInputs.toolKnownInputs` — `.fshw.json`, and the root-level toolchain
///     and dependency files that decide what the compiler does at all;
///   * `VerdictInputs` DECLARED by the repo in `.fshw.json` — the coverage floors,
///     the analyzer rules, the baselines a finding is measured against. fshw cannot
///     derive these; the repo names them, each with a reviewable `why`.
///
/// The files tests declare they depend on (`DeclaredTestInputs`) are a fourth: outside the
/// roots, the attribute in the source is the only thing that names them.
///
/// A declared input that resolves to NO file is an ENTRY of its own, not a silent
/// zero — see `VerdictInputs.AbsentDeclaration`. A declaration nobody honours is
/// the fail-open this rule was introduced to close, and a declaration honoured only when
/// the file happens to be there is the same bug wearing a fix.
///
/// The hash is over CONTENT, never mtimes: a checkout, a `touch`, or a filesystem with
/// coarse timestamps all move the mtime without changing what the compiler sees, and
/// MSBuild's up-to-date check trusts exactly that mtime.
module FsHotWatch.TreeHash

open System
open System.Globalization
open System.IO
open System.Text

/// Identifies the hashing scheme, so a consumer can tell a hash it understands
/// from one it doesn't rather than comparing two incomparable strings. A change
/// to the recipe below — including a change to WHAT IS HASHED — MUST bump this.
///
/// v2: a directory the walk could not see is now an entry of its
/// own. Under v1 it contributed nothing, so a tree with a permission hole in it
/// hashed identically to the same tree fully readable, and a verdict earned over
/// the part we could see applied to the part we could not.
///
/// v3: the set is now derived from `VerdictInputs`' rule instead
/// of inherited from the watcher. Tool-known root files (`Directory.Build.props`,
/// `global.json`, …) and the repo's DECLARED inputs (coverage floors, analyzer
/// rules) are in it; a declaration that matches nothing is a sentinel entry. Under
/// v2 all of those contributed nothing, so weakening a check — lowering a floor,
/// editing a rule, flipping `TreatWarningsAsErrors` off — left the green earned
/// under the STRONGER check still reporting `Applies`.
///
/// v4: the files behind a symlinked directory under a discovery root are hashed,
/// under the link's path (AUTOMATION-1563). Under v3 the walk skipped every such
/// directory and recorded nothing, so compile items behind `src/Shared -> …` could
/// change under a verdict that still applied. And a checkout under a directory named
/// `bin` or `obj` hashes its sources (the generated-output test reads the path
/// relative to the repository).
///
/// v5: the configured test projects (`tests.projects`) and their `ProjectReference`
/// closures are hashed wherever they live, and one that cannot be located is an entry
/// (AUTOMATION-1617). Under v4 a configured project under `bench/` was in no hash, so an
/// edit to it left a green earned before the edit applying.
///
/// v6: the files tests declare with `[<DependsOnFile>]` and `[<DependsOnGlob>]` are hashed
/// wherever they live, and a declaration that matches nothing is an entry
/// (AUTOMATION-1597). Under v5 one outside the roots was in no hash, so an edit to it left a
/// green earned before the edit applying, its declaring test never run.
[<Literal>]
let Algorithm = "fshw-tree-sha256-v6"

/// The key prefix of a configured test project that could not be located: a key no
/// real path produces.
[<Literal>]
let UnlocatedPrefix = "!configured-test-project:"

/// The value an unlocated configured test project hashes to.
[<Literal>]
let UnlocatedTestProject = "unlocated"

/// The content address of a tree, with the number of files that went into it and
/// the number of directories the walk could not see (a bare hash is unfalsifiable;
/// the counts make an empty/misrooted walk — and a TRUNCATED one — visible).
type Tree =
    {
        Hash: string
        FileCount: int
        SkippedCount: int
        /// How many of `FileCount` came from `verdictInputs.hashed` rather than from
        /// the discovery walk. Zero in a repo that declares nothing — which is a fact
        /// worth being able to READ, since it is also what a silently-ignored
        /// declaration would look like.
        DeclaredCount: int
        /// How many declarations resolved to no file at all and contributed a
        /// sentinel. Non-zero means a declared input is missing or misspelled: the
        /// hash is still sound (it moves when the file appears), but the repo is not
        /// gating on what it thinks it is.
        AbsentDeclarationCount: int
    }

/// What a walk of the verified tree found: its files as (repo-relative path,
/// absolute path) pairs, and the repo-relative path of every directory it could
/// NOT see. Both sorted by relative path (ordinal) — the sort is what makes the
/// hash reproducible across machines and filesystems.
type Walked =
    {
        Files: (string * string) list
        Skipped: string list
        /// Repo-relative paths that `.fshw.json` DECLARED as verdict inputs and that
        /// matched nothing on disk. Carried, never dropped: dropping them is what
        /// would let a typo'd declaration contribute zero while reading as protection.
        AbsentDeclarations: string list
        /// The `DependsOnFile`/`DependsOnGlob` targets that matched nothing on disk, as
        /// declared (`DeclaredTestInputs`). Carried for the same reason.
        AbsentTestInputs: string list
        /// How many of `Files` came from declarations rather than from the walk.
        DeclaredCount: int
        /// The discovery roots the walk covered, repo-relative (`src`, `tests`).
        Roots: string list
        /// How many of `Files` are tool-known root inputs (`.fshw.json`, toolchain files).
        ToolKnownCount: int
        /// Configured test projects (`tests.projects`) whose location could not be established, each
        /// with why (AUTOMATION-1617). Carried, never dropped: each is an entry of the hash.
        Unlocated: (string * string) list
    }

/// Everything that makes up "the tree fshw verifies", INCLUDING the holes in it.
///
/// A hole is a directory `SafeWalk` could not enumerate, or one past its depth cap.
/// It is carried here rather than dropped because dropping it is what made a
/// partially-seen tree hash like a fully-seen one; `compute` folds it into the hash.
/// Excluded paths are filtered out of the holes too: a directory the config says we
/// do not verify is not a hole in what we do.
///
/// The WALK half uses the SAME primitives the daemon uses to decide what it watches
/// (`Discovery.existingDiscoveryRoots`, `SafeWalk`, `PathFilter.isExcludedPath`), so
/// the hashed set cannot drift away from the checked set. The other two halves come
/// from `VerdictInputs`, which owns the rule for what else belongs.
///
/// The roots are the discovery roots PLUS where the configured test projects and their
/// `ProjectReference` closures live (`ConfiguredTestRoots`, AUTOMATION-1617): what a check
/// builds and runs is an input wherever it sits. A configured project that cannot be
/// located is `Unlocated`, an entry of the hash, never a silent zero.
///
/// `exclude` filters the WALK only. A declared input outranks it: `exclude` says
/// "do not go looking here", a declaration says "changing this changes the answer",
/// and the specific statement wins over the general one.
///
/// `timer` times each part of the walk (experiment E5); `files` is it untimed.
let filesWith (timer: Timing.IPhaseTimer) (repoRoot: string) (excludePatterns: string list) : Walked =
    let isExcluded = PathFilter.isExcludedPath repoRoot excludePatterns
    let isExcludedDir = PathFilter.isExcludedDirectory repoRoot excludePatterns

    let relativeTo (abs: string) =
        Path.GetRelativePath(repoRoot, abs).Replace('\\', '/')

    let sorted paths =
        paths |> List.sortWith (fun a b -> String.CompareOrdinal(fst a, fst b))

    // EVERY root, not only those `Directory.Exists` admits: a root that cannot be looked
    // up (a link into a directory that cannot be traversed) reads as absent there, and is
    // a hole here. `SafeWalk.walk` tells the two apart; a missing root walks to nothing.
    let walked =
        timer.Time(
            "walk.roots",
            fun () ->
                Discovery.discoveryRoots repoRoot
                |> List.map (fun root -> SafeWalk.walk SafeWalk.SourceExcludedDirs "*" root)
        )

    // SYMLINKED DIRECTORIES under a discovery root (AUTOMATION-1563). The walk never
    // descends one (a portal out of the tree, possibly into a cycle), and the hash used
    // to record nothing for it. Now every one is accounted for:
    //
    //   * a link whose target lies INSIDE the repository is walked once, as a root of its
    //     own, its files named under the link's path. A link inside a linked directory is
    //     not followed (the walk's own guarantee).
    //   * a link whose target lies OUTSIDE the repository (or contains it) is NEVER
    //     followed. It is a recorded hole: the walk says what it did not see instead of
    //     going there. `.devenv/` links into a 160K-file nix store; a walk that follows
    //     links out of the tree is how tooling has hung here before. (`verdictInputs`
    //     cannot declare a path outside the repository, so no declaration can ask for one.)
    //   * a dangling link is absent, as a dangling discovery root is.
    //
    // The target is resolved LEXICALLY against the link's own directory and compared with
    // the repository root as given, so a checkout under a linked path (`/var` ->
    // `/private/var`) is judged in the same spelling as its links.
    let linkedWalks =
        // Each symlinked directory with its target as written. No depth cap is needed: links
        // are not descended, so the recursion follows only the real tree, which is finite.
        let rec linksUnder (dir: string) : (string * string) list =
            match SafeWalk.subdirectories dir with
            // A directory that cannot be listed is a hole the main walk already records.
            | Error _ -> []
            | Ok subdirectories ->
                subdirectories
                |> Array.toList
                |> List.collect (fun sub ->
                    match DirectoryInfo(sub).LinkTarget with
                    | _ when SafeWalk.SourceExcludedDirs.Contains(Path.GetFileName sub) -> []
                    | null -> linksUnder sub
                    | written -> [ sub, written ])

        let root = Path.TrimEndingDirectorySeparator(Path.GetFullPath repoRoot)

        let strictlyInsideRepo (target: string) =
            target.StartsWith(root + string Path.DirectorySeparatorChar, StringComparison.Ordinal)

        let hole (link: string) (reason: string) : SafeWalk.WalkResult =
            { Files = []
              Skipped =
                [ { Path = link
                    Reason = SafeWalk.Unreadable reason } ] }

        timer.Time("walk.links", fun () -> Discovery.existingDiscoveryRoots repoRoot |> List.collect linksUnder)
        |> List.map (fun (link, written) ->
            let target =
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Path.GetDirectoryName link, written)))

            if strictlyInsideRepo target then
                SafeWalk.walk SafeWalk.SourceExcludedDirs "*" link
            else
                hole
                    link
                    $"a symlink to {target}, outside the repository, is not followed — its contents were never seen")

    // CONFIGURED TEST PROJECTS outside the roots, and their closures (AUTOMATION-1617).
    let located =
        timer.Time(
            "walk.test-roots",
            fun () ->
                walked
                |> List.collect (fun w -> w.Files |> List.map (fun f -> f.FullName))
                |> List.filter (fun f -> f.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase))
                |> ConfiguredTestRoots.locate repoRoot
        )

    let configuredWalks =
        timer.Time(
            "walk.test-root-walks",
            fun () -> located.Directories |> List.map (SafeWalk.walk SafeWalk.SourceExcludedDirs "*")
        )

    let walked = walked @ linkedWalks @ configuredWalks

    let filePaths =
        timer.Time(
            "walk.exclude",
            fun () ->
                walked
                |> List.collect (fun w -> w.Files |> List.map (fun f -> f.FullName))
                |> List.filter (isExcluded >> not)
        )

    let resolved =
        timer.Time("walk.declared", fun () -> VerdictInputs.resolveWith timer repoRoot (VerdictInputs.read repoRoot))

    // Deduplicated by ABSOLUTE path before relativising: a repo may well declare a
    // file the walk already found (a source file that is also a rule input), and
    // hashing it twice would make the entry list disagree with the file count.
    let toolKnown =
        timer.Time("walk.tool-known", fun () -> VerdictInputs.toolKnownInputs repoRoot)

    let walkAndToolKnown = filePaths @ toolKnown |> List.distinct

    let alreadyHashed = Set.ofList walkAndToolKnown
    let declaredOnly = resolved.Files |> List.filter (alreadyHashed.Contains >> not)

    // What the tests among those files declare they read. Like a `verdictInputs` declaration,
    // it outranks `exclude` and the walk's skip of build output.
    let testInputs =
        timer.Time(
            "walk.test-inputs",
            fun () ->
                (DeclaredTestInputs.ofFiles filePaths).Declarations
                |> DeclaredTestInputs.resolve repoRoot
        )

    { Files =
        walkAndToolKnown @ declaredOnly @ testInputs.Files
        |> List.distinct
        |> List.map (fun abs -> relativeTo abs, abs)
        |> sorted
      AbsentDeclarations = resolved.Absent
      AbsentTestInputs = testInputs.Absent
      DeclaredCount = List.length declaredOnly
      Roots =
        Discovery.existingDiscoveryRoots repoRoot @ located.Directories
        |> List.map relativeTo
      ToolKnownCount =
        toolKnown
        |> List.filter (fun f -> not (List.contains f filePaths))
        |> List.length
      Skipped =
        walked
        |> List.collect (fun w -> w.Skipped |> List.map (fun s -> s.Path))
        |> List.filter (isExcludedDir >> not)
        |> List.map relativeTo
        // A declared input that could not be read is a hole too, whatever `exclude` says:
        // a declaration outranks it (see above).
        |> List.append (resolved.Unreadable @ testInputs.Unreadable)
        |> List.distinct
        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
      Unlocated = located.Unlocated }

/// `filesWith`, untimed: the walk the tree hash is over.
let files (repoRoot: string) (excludePatterns: string list) : Walked =
    filesWith Timing.PhaseTimer.untimed repoRoot excludePatterns

/// The entries of a tree that stand for a declaration matching no file: a `verdictInputs`
/// path and a test's `DependsOnFile`/`DependsOnGlob` target. Every identity made from a walk
/// (the tree hash, a receipt, a test-evidence key) takes them from here.
let absentEntries (walked: Walked) : (string * string) list =
    (walked.AbsentDeclarations
     |> List.map (fun rel -> VerdictInputs.SentinelPrefix + rel, VerdictInputs.AbsentDeclaration))
    @ (walked.AbsentTestInputs
       |> List.map (fun rel -> DeclaredTestInputs.SentinelPrefix + rel, VerdictInputs.AbsentDeclaration))

/// The content address of `entries` — the pure half, so the recipe is testable
/// without a filesystem.
///
/// RECIPE (this is a documented contract; consumers may reimplement it):
///   for each (relPath, contentHash), ordered by relPath (ordinal):
///       relPath + NUL + contentHash + LF
///   treeHash = "sha256:" + lowerhex(sha256(utf8(that concatenation)))
///
/// The separator is NUL, not a space: a path may contain spaces, and a separator
/// that can occur inside a field lets two different trees produce one byte stream.
let hashEntries (entries: (string * string) list) : string =
    let sb = StringBuilder()

    for (rel, contentHash) in entries do
        sb.Append(rel).Append('\000').Append(contentHash).Append('\n') |> ignore

    "sha256:" + ContentHash.ofText (sb.ToString())

/// How a tree hash reads each file's content hash. Both give the same hash for the same bytes;
/// they differ in what they trust.
[<RequireQualifiedAccess>]
type Hashing =
    /// Read every file. What the nightly audit and the verdict before a land or a release use.
    | FullRehash
    /// Read only the files whose identity moved since the cache file at `cacheFile` saw them
    /// (`ContentHashCache`): equal to a full read under git's assumption that a file whose
    /// size, mtime, ctime, inode and device are unchanged has its bytes unchanged.
    | StatValidated of cacheFile: string

/// The content address of the repo's current tree.
///
/// A directory the walk could not see is an ENTRY, hashed to
/// `ContentHash.UnhashableContent` under its own path with a trailing `/` (a
/// relative path a FILE can never have, so a hole and a file never collide).
/// That is the same fail-closed answer `ContentHash` gives for an unreadable
/// FILE, applied one level up: a tree we could not fully see must not hash like
/// the tree we could, or a verdict earned over the visible part silently covers
/// the invisible part.
///
/// Counts the cache's trusted and read answers into `timer` (`hash.trusted`, `hash.read`).
let ofWalkedTimed (timer: Timing.IPhaseTimer) (hashing: Hashing) (walked: Walked) : Tree =
    // `ContentHash` owns the sentinel policy for an unreadable file.
    let hashedFiles =
        match hashing with
        | Hashing.FullRehash -> walked.Files |> List.map (fun (rel, abs) -> rel, ContentHash.ofFile abs)
        | Hashing.StatValidated cacheFile ->
            let loaded = ContentHashCache.load cacheFile
            let cache = ContentHashCache.Cache(loaded, ContentHashCache.Sources.real)

            let answered =
                walked.Files
                |> List.map (fun (rel, abs) ->
                    let hash, answer = cache.Hash(rel, abs)
                    (rel, hash), answer)

            let trusted =
                answered
                |> List.filter (fun (_, answer) -> answer = ContentHashCache.Answer.Trusted)
                |> List.length

            timer.Count("hash.trusted", trusted)
            timer.Count("hash.read", answered.Length - trusted)
            timer.Time("hash.cache-save", fun () -> ContentHashCache.save cacheFile loaded cache.Entries)
            answered |> List.map fst

    let hashedHoles =
        walked.Skipped |> List.map (fun rel -> rel + "/", ContentHash.UnhashableContent)

    // A declaration that matched nothing is an ENTRY, under a key a
    // real path cannot produce. The alternative — dropping it — is the same
    // fail-open as dropping an unreadable file one level up: the declaration reads
    // as protection while contributing zero, and the hash does not move when the
    // file it names finally appears.
    let hashedAbsent = absentEntries walked

    // A configured test project that could not be located is an ENTRY too, by name only:
    // the reason names absolute paths, and the hash must not differ between checkouts.
    let hashedUnlocated =
        walked.Unlocated
        |> List.map (fun (project, _) -> UnlocatedPrefix + project, UnlocatedTestProject)

    let entries =
        hashedFiles @ hashedHoles @ hashedAbsent @ hashedUnlocated
        |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))

    { Hash = hashEntries entries
      FileCount = List.length hashedFiles
      SkippedCount = List.length hashedHoles
      DeclaredCount = walked.DeclaredCount
      AbsentDeclarationCount = List.length walked.AbsentDeclarations }

/// The tree hash of what `files` walked, each file's content read as `hashing` says.
let ofWalkedWith (hashing: Hashing) (walked: Walked) : Tree =
    ofWalkedTimed Timing.PhaseTimer.untimed hashing walked

/// The tree hash of what `files` walked, every file read.
let ofWalked (walked: Walked) : Tree = ofWalkedWith Hashing.FullRehash walked

/// The content address of the repo's current tree: `files`, then `ofWalked`.
let compute (repoRoot: string) (excludePatterns: string list) : Tree =
    ofWalked (files repoRoot excludePatterns)

/// What a tree hash covered, read off the walk that produced it, so the description
/// cannot claim more (or less) than the hash does. Reporting it changes nothing about
/// WHAT is hashed, so `Algorithm` stays where it is.
type Coverage =
    {
        /// Files in the key: the walk, the tool-known inputs and the declared inputs.
        FileCount: int
        /// The discovery roots walked, repo-relative.
        Roots: string list
        /// Tool-known root inputs outside the roots (`.fshw.json`, toolchain files).
        ToolKnownCount: int
        /// Declared inputs outside the roots and the tool-known files.
        DeclaredCount: int
        /// Declared paths that matched nothing (each hashed as a sentinel).
        Absent: string list
        /// Top-level directories outside the roots that hold only declared inputs,
        /// with how many.
        DeclaredOnly: (string * int) list
        /// Top-level directories no file in the key lives under, other than those the
        /// repo's .gitignore names (tool output, not source).
        Outside: string list
        /// Configured test projects that could not be located, with why (`Walked.Unlocated`).
        Unlocated: (string * string) list
    }

/// Read `Coverage` off a walk. Only the top-level directory listing is new I/O; every
/// count and path comes from `walked`, the list the hash is computed over.
let coverage (repoRoot: string) (walked: Walked) : Coverage =
    let topLevel (rel: string) =
        match rel.IndexOf '/' with
        | -1 -> None
        | i -> Some(rel.Substring(0, i))

    let perDirectory =
        walked.Files |> List.choose (fst >> topLevel) |> List.countBy id |> Map.ofList

    // Tool output (test results, coverage, logs) is not source anyone edits, so the
    // directories the repo's .gitignore names are not reported as outside the key. The
    // trailing slash lets a directory-only pattern (`TestResults/`) match.
    let ignoredByGit =
        PathFilter.loadIgnoreFile repoRoot (Path.Combine(repoRoot, ".gitignore"))

    let gitignored (dir: string) =
        ignoredByGit (Path.Combine(repoRoot, dir) + "/")

    // A root that cannot be listed names no neighbours: this is a description of the
    // key, and the hash itself already carries any hole the walk met.
    let others =
        SafeWalk.subdirectories repoRoot
        |> Result.defaultValue [||]
        |> Array.map Path.GetFileName
        |> Array.filter (fun name ->
            not (name.StartsWith(".", StringComparison.Ordinal))
            // A configured root below the top level (`bench/X`) is reported as a root, not
            // its top-level directory as outside the key.
            && not (
                walked.Roots
                |> List.exists (fun r -> r = name || r.StartsWith(name + "/", StringComparison.Ordinal))
            )
            && not (SafeWalk.SourceExcludedDirs.Contains name))
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.toList

    { FileCount = List.length walked.Files
      Roots = walked.Roots
      ToolKnownCount = walked.ToolKnownCount
      DeclaredCount = walked.DeclaredCount
      Absent = walked.AbsentDeclarations
      DeclaredOnly =
        others
        |> List.choose (fun d -> perDirectory |> Map.tryFind d |> Option.map (fun n -> d, n))
      Outside =
        others
        |> List.filter (fun d -> not (Map.containsKey d perDirectory || gitignored d))
      Unlocated = walked.Unlocated }

/// The human lines for a `Coverage`: what the key holds, then what lies outside it.
let describeCoverage (c: Coverage) : string list =
    let roots =
        match c.Roots with
        | [] -> "no source roots"
        | roots -> roots |> List.map (fun r -> r + "/") |> String.concat " and "

    let declared =
        match c.DeclaredCount, c.Absent with
        | 0, [] -> ""
        | n, [] -> $", {n.ToString(CultureInfo.InvariantCulture)} declared input(s)"
        | n, absent ->
            let listed = String.concat ", " absent

            (", "
             + (n.ToString(CultureInfo.InvariantCulture))
             + " declared input(s) ("
             + ((List.length absent).ToString(CultureInfo.InvariantCulture))
             + " declared path(s) match nothing: "
             + listed
             + ")")

    let outside =
        (c.DeclaredOnly
         |> List.map (fun (d, n) -> $"{d}/ ({n.ToString(CultureInfo.InvariantCulture)} declared file(s) only)"))
        @ (c.Outside |> List.map (fun d -> d + "/"))

    [ ("key: "
       + (c.FileCount.ToString(CultureInfo.InvariantCulture))
       + " file(s) — everything under "
       + roots
       + ", "
       + (c.ToolKnownCount.ToString(CultureInfo.InvariantCulture))
       + " toolchain file(s)"
       + declared)
      if not (List.isEmpty outside) then
          let listed = String.concat ", " outside
          $"not in the key: {listed} — a change there does not make this verdict stale"
      yield!
          c.Unlocated
          |> List.map (fun (project, why) ->
              ("configured test project "
               + project
               + " could not be located ("
               + why
               + ") — it is an entry of the key by name, but its sources are not")) ]

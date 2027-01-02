module FsHotWatch.CheckCache

open System
open System.IO
open System.Security.Cryptography
open FsHotWatch.Logging
open System.Text
open FSharp.Compiler.CodeAnalysis
open FsHotWatch.Events

/// Compute a SHA256 hex digest of a string
let sha256Hex (content: string) : string =
    let bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content))
    BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant()

/// Hash a CacheKey to produce a stable, unique identifier
let hashCacheKey (key: CacheKey) : string =
    sha256Hex $"%s{ContentHash.value key.FileHash}||%s{ContentHash.value key.ProjectOptionsHash}"

/// A check-cache entry: the result, and what it was typed against beyond its key.
///
/// The key names sources and options, and cannot name a referenced project's output:
/// whether FCS types against that output or the project's sources depends on the
/// output's frame, decided only when the snapshot is built (FCS `ComputeAssemblyData`,
/// `TransparentCompiler.fs:1884-1925` @ dotnet/dotnet `e34a38d2`). So the entry records the
/// bytes of every real-path project output its check referenced, and is served only
/// while each still holds them.
[<NoComparison>]
type CachedCheck =
    {
        Result: FileCheckResult
        /// Each real-path project output the check referenced, repository-relative, with
        /// its content hash when the check ran. Empty when it referenced none.
        ProjectOutputs: (string * string) list
    }

/// Backend interface for storing/retrieving cached results
type ICheckCacheBackend =
    /// Retrieve a cached entry if it exists
    abstract member TryGet: key: CacheKey -> CachedCheck option

    /// Store a check-cache entry
    abstract member Set: key: CacheKey -> entry: CachedCheck -> unit

    /// Invalidate a specific cache entry
    abstract member Invalidate: key: CacheKey -> unit

    /// Clear all cache entries
    abstract member Clear: unit -> unit

/// A backend that caches only some projects, and whose useful size depends on the
/// working set. `CheckPipeline` asks `Admits` before computing a key (an excluded
/// project costs no fingerprint and no lookup) and reports the registered working set
/// — (project, source-file count) for every project — as projects register. A bound
/// below the ADMITTED working set gets ~0% hits on a repeated scan.
type IScopedCheckCache =
    abstract member Admits: projectPath: string -> bool
    abstract member ObserveWorkingSet: filesPerProject: (string * int) list -> unit

    /// A warning when the bound cannot hold the admitted working set (the thrash
    /// case), or None. Read once registration has settled — see
    /// `CheckPipeline.BeginGeneration` — so the count it names is the final one.
    abstract member FitWarning: string option

/// Pluggable strategy for computing file hashes (cache keys).
/// Returns None when the file cannot be read — callers must treat this as a
/// cache miss (no key produced, no cache write) so a transient lock that
/// resolves on retry produces a real read instead of a poisoned cache entry.
type ICacheKeyProvider =
    /// Compute a content hash for a file. Returns None on read failure
    /// (cache miss + retry).
    abstract member GetFileHash: filePath: string -> string option

/// Content-addressed cache key provider. SHA-256 of the file bytes — two files
/// with identical content hash the same regardless of mtime, size-only metadata,
/// or VCS state (matching what the plugin task cache does at the merkle level).
/// Despite the "Timestamp" in the name (kept for backward compatibility), the
/// implementation reads and hashes file CONTENT.
type TimestampCacheKeyProvider() =
    interface ICacheKeyProvider with
        member _.GetFileHash(filePath: string) : string option =
            let normalizedPath = Path.GetFullPath(filePath)

            try
                let bytes = File.ReadAllBytes(normalizedPath)
                let hash = System.Security.Cryptography.SHA256.HashData(bytes)
                Some(System.Convert.ToHexString(hash).ToLowerInvariant())
            with ex ->
                // None forces a cache miss (no key, no write), so a transient lock
                // (editor save, antivirus scan) produces a real hash on the next call
                // rather than an "unreadable" entry that pins stale data forever.
                Logging.debug "cache" $"Could not read %s{normalizedPath}: %s{ex.Message}"
                None

/// The placeholder an in-repo path collapses to inside a compiler-option string.
/// Not a path that can exist: `$` and `{}` are excluded from `CachePathIdentity`'s
/// portable grammar, so it cannot be confused with a real relative path.
[<Literal>]
let RepoRootPlaceholder = "${repo}"

/// Rewrite one compiler option so that everything inside `repoRoot` is named
/// relatively. Options are opaque strings (`-r:/abs/path.dll`, `--define:X`,
/// `--out:/abs/obj/x.dll`), so this is a prefix substitution rather than a path
/// parse — which is exactly right: it touches only the machine-local prefix and
/// leaves every flag, separator and out-of-repo reference untouched.
///
/// The root is replaced only at a PATH BOUNDARY: followed by a directory separator or
/// by the end of the option (AUTOMATION-1640). Matched bare, the root `/w/e2a` turned
/// the sibling `/w/e2a-old/x.dll` into `${repo}-old/x.dll`, which `/v/e2a-old/x.dll`
/// under `/v/e2a` also produces: two different files, one key.
let internal relativizeOption (repoRoot: string option) (option: string) =
    match repoRoot with
    | None -> option
    | Some root ->
        let full =
            try
                Path.GetFullPath root
            with _ ->
                root

        let bare = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        let atBoundary (after: int) =
            after = option.Length
            || option[after] = Path.DirectorySeparatorChar
            || option[after] = Path.AltDirectorySeparatorChar

        // The filesystem root trims to nothing: no checkout to name, nothing to match.
        if bare.Length = 0 then
            option
        else
            let out = StringBuilder(option.Length)
            let mutable copied = 0
            let mutable at = option.IndexOf(bare, StringComparison.Ordinal)

            while at >= 0 do
                let after = at + bare.Length

                let next =
                    if atBoundary after then
                        out.Append(option, copied, at - copied).Append(RepoRootPlaceholder) |> ignore
                        copied <- after
                        after
                    else
                        at + 1

                at <- option.IndexOf(bare, next, StringComparison.Ordinal)

            if copied = 0 then
                option
            else
                out.Append(option, copied, option.Length - copied).ToString()

/// Computes ProjectOptionsHash from FSharpProjectOptions.
///
/// With a `repoRoot`, every path inside the repository is named RELATIVELY, so two
/// checkouts of the same repository at the same revision produce the SAME hash for
/// byte-identical compiler options. That is a prerequisite for a single shared daemon:
/// with absolute paths in here, one daemon serving N workspaces would hold N disjoint
/// compiler snapshots of identical code.
///
/// Paths OUTSIDE the repository (the NuGet cache, the SDK) stay absolute. They are
/// machine-local, and on one machine they are the same for every workspace — so they
/// separate two machines' entries, which is correct, and never two workspaces'.
let getProjectOptionsHashRelativeTo (repoRoot: string option) (options: FSharpProjectOptions) : string =
    let relativize = relativizeOption repoRoot

    // One spelling of "relativize these and join them", used by both string arrays.
    // Two copies of it would be two places for the encoding to drift apart, and a
    // drift there is a hash that silently stops matching across checkouts.
    let relativizeJoined (values: string array) =
        values |> Array.map relativize |> String.concat "|"

    let parts =
        [ relativize (string options.ProjectFileName)
          relativizeJoined options.SourceFiles
          string (Array.length options.ReferencedProjects)
          relativizeJoined options.OtherOptions ]

    sha256Hex (String.concat "||" parts)

/// Computes ProjectOptionsHash from FSharpProjectOptions, with no repository root to
/// relativize against — every path is hashed as written.
let getProjectOptionsHash (options: FSharpProjectOptions) : string =
    getProjectOptionsHashRelativeTo None options

/// `getProjectOptionsHashRelativeTo` without the source list: what every check of the
/// project reads of its options alike (AUTOMATION-1613). The files before a file are named
/// in its upstream chain and its own position by `compilePositions`, so a check key names
/// these instead of the whole list, and adding a Compile item no longer re-keys every file
/// of the project.
let getProjectFlagsHashRelativeTo (repoRoot: string option) (options: FSharpProjectOptions) : string =
    let relativize = relativizeOption repoRoot

    [ "flags"
      relativize (string options.ProjectFileName)
      string (Array.length options.ReferencedProjects)
      options.OtherOptions |> Array.map relativize |> String.concat "|" ]
    |> String.concat "||"
    |> sha256Hex

/// An extension FCS compiles as a source or signature file.
let private isCompiledSource (path: string) =
    match (Path.GetExtension path).ToLowerInvariant() with
    | ".fs"
    | ".fsi"
    | ".ml"
    | ".mli" -> true
    | _ -> false

/// What a check of each source file reads of its project's source list beyond the files
/// before it (AUTOMATION-1613): whether it is the LAST compiland, which the parser treats
/// differently (an application's last file may omit its module declaration, FS0222).
///
/// - `last` / `followed`: listed once, and every file after it is F# source that exists.
/// - `list:<options hash>`: anything else — listed twice, or followed by a missing file or
///   one that is not F# source. These are cases this term does not reason about, so it
///   names the whole list, as every key did before.
///
/// Files that are not sources of the project are absent; `keyedOptionsOf` names the
/// whole list for them. One backward pass per project.
let compilePositions
    (repoRoot: string option)
    (hashFile: string -> string)
    (options: FSharpProjectOptions)
    : System.Collections.Generic.IReadOnlyDictionary<string, string> =
    let files = options.SourceFiles
    let whole = lazy ("list:" + getProjectOptionsHashRelativeTo repoRoot options)

    let counts = files |> Array.countBy id |> dict

    let usual (path: string) =
        isCompiledSource path
        && counts[path] = 1
        && (match hashFile path with
            | "missing"
            | "unreadable" -> false
            | _ -> true)

    let table = System.Collections.Generic.Dictionary<string, string>()
    // Whether every file after the one at hand is usual.
    let mutable tailUsual = true

    for index in Array.length files - 1 .. -1 .. 0 do
        let file = files[index]

        let position =
            if counts[file] <> 1 || not tailUsual then whole.Value
            elif index = files.Length - 1 then "last"
            else "followed"

        // A file listed twice is keyed at its first position, as it is checked.
        table[file] <- position
        tailUsual <- tailUsual && usual file

    table :> System.Collections.Generic.IReadOnlyDictionary<string, string>

/// The options half a check KEY names for each source file of a project (AUTOMATION-1613):
/// the project's options without the source list (`getProjectFlagsHashRelativeTo`) and the
/// file's `compilePositions` term. Returns the table, and the value for a file the project
/// does not list (the whole list). The flags are hashed once per project, not per file.
let keyedOptionsTable
    (repoRoot: string option)
    (hashFile: string -> string)
    (options: FSharpProjectOptions)
    : System.Collections.Generic.IReadOnlyDictionary<string, string> * string =
    let flags = getProjectFlagsHashRelativeTo repoRoot options
    let keyed (position: string) = $"%s{flags}|position=%s{position}"
    let table = System.Collections.Generic.Dictionary<string, string>()

    for KeyValue(file, position) in compilePositions repoRoot hashFile options do
        table[file] <- keyed position

    table :> System.Collections.Generic.IReadOnlyDictionary<string, string>,
    keyed ("list:" + getProjectOptionsHashRelativeTo repoRoot options)

/// `filePath`'s entry in a `keyedOptionsTable`.
let keyedOptionsIn
    (table: System.Collections.Generic.IReadOnlyDictionary<string, string>, unlisted: string)
    (filePath: string)
    : string =
    match table.TryGetValue filePath with
    | true, keyed -> keyed
    | false, _ -> unlisted

/// `filePath`'s entry in a fresh `keyedOptionsTable`: one pass over the project.
let keyedOptionsOf
    (repoRoot: string option)
    (hashFile: string -> string)
    (options: FSharpProjectOptions)
    (filePath: string)
    : string =
    keyedOptionsIn (keyedOptionsTable repoRoot hashFile options) filePath

/// One assembly's build as a key names it: `name@version/mvid`. The module version id
/// changes with every build of the assembly, so it names its code more exactly than a
/// version does.
let assemblyIdentity (assembly: System.Reflection.Assembly) : string =
    let name = assembly.GetName()
    $"%s{name.Name}@%O{name.Version}/%O{assembly.ManifestModule.ModuleVersionId}"

/// What fshw itself contributes to a check record's key: how it computes a check (the
/// settings it creates its checker with, `Daemon.createCheckerWithCacheSizes`) and how it
/// files one (the key's terms, the record's format).
///
/// BUMP IT BY HAND for any change that makes a record an older fshw filed wrong for this
/// one: a checker setting that changes what a check reports, a new or re-spelled key term,
/// a change to what a term names (AUTOMATION-1606's re-naming of an unknown earlier file
/// was one). A bump costs every workspace one cold scan; a missed bump replays a check this
/// build would not have reported, so when in doubt, bump.
///
/// It replaces fshw's own assembly identity in the key (AUTOMATION-1616). That identity
/// moved with every build, so every release re-keyed every record, though most releases
/// change nothing a check computes. `CheckCacheTests`' golden key fails on any change to how
/// the key is computed and says to bump this.
[<Literal>]
let CheckRecordSchema = "fshw-check-semantics-v9"

/// A checker build: the components a check's answer depends on beyond the code it checks.
type CheckerBuild =
    {
        /// The compiler service (`assemblyIdentity`). Keyed.
        Fcs: string
        /// The FSharp.Core fshw runs on, which FCS links. Keyed.
        FSharpCore: string
        /// fshw's own build. NOT keyed: `RecordSchema` carries its duty. Provenance only.
        Fshw: string
        /// `CheckRecordSchema`. Keyed.
        RecordSchema: string
    }

module CheckerBuild =
    /// This process's checker build.
    let current: CheckerBuild =
        { Fcs = assemblyIdentity typeof<FSharpChecker>.Assembly
          FSharpCore = assemblyIdentity typeof<option<int>>.Assembly
          Fshw = assemblyIdentity typeof<CacheKey>.Assembly
          RecordSchema = CheckRecordSchema }

    /// The identity a check result's key names: FCS, FSharp.Core and the record schema.
    /// fshw's own build is left out, so a release that changes neither FCS nor what a check
    /// computes replays every record the previous one filed.
    let keyIdentity (build: CheckerBuild) : string =
        [ build.Fcs; build.FSharpCore; $"fshw-check-schema=%s{build.RecordSchema}" ]
        |> String.concat ";"

    /// Every component, fshw's build included: which binary produced a result, for
    /// provenance. Never a key.
    let provenance (build: CheckerBuild) : string =
        [ keyIdentity build; $"fshw=%s{build.Fshw}" ] |> String.concat ";"

/// The checker build a result was computed by (`CheckerBuild.keyIdentity` of this
/// process's): the exact compiler service and FSharp.Core builds, and the record schema.
/// A result is the checker's answer, not only the code's, so the cache key names it.
///
/// Within one process this is constant, so it separates nothing there. It is what keeps
/// a cache shared by daemons on different builds — a repository host's, or one that
/// outlives the process — from serving one build's answers to another. The SDK,
/// FSharp.Core reference and package versions a project compiles against are already
/// named by the version-qualified `-r:` paths in its options hash.
let toolchainIdentity: string = CheckerBuild.keyIdentity CheckerBuild.current

/// `CheckerBuild.provenance` of this process: names fshw's build too. For records of who
/// produced a result, never for a key.
let producerIdentity: string = CheckerBuild.provenance CheckerBuild.current

/// Content hash of a file, re-read only when its `FileStamp` moves.
///
/// `upstreamFingerprint` hashes every file a check result depends on, for every
/// lookup; re-reading them each time would turn one scan into O(files²) reads. The
/// stamp check is one `stat`-like call per file. A missing or unreadable file hashes to
/// a fixed marker, which is what FCS sees too (it reports the file as missing).
///
/// A hash is remembered only for a file whose last change is more than
/// `FileContentHasher.RacyWindow` older than the look that read it: a filesystem
/// records a change time to its own granularity, so a second write that soon after
/// the first can leave the stamp as it was. Such a file is re-read until it ages past
/// the window. Where no stamp can be read, every call re-reads the file. `now` is the
/// clock the window is measured on; `stamp` reads a file's stamp (`FileStamp.read`).
type FileContentHasher internal (now: unit -> DateTime, stamp: string -> FileStamp.Stamp voption) =
    let memo =
        System.Collections.Concurrent.ConcurrentDictionary<string, struct (FileStamp.Stamp * string)>()

    let read (path: string) =
        System.Convert.ToHexString(SHA256.HashData(File.ReadAllBytes path)).ToLowerInvariant()

    /// How long after its last change a file's stamp is trusted to move on the next
    /// change: the coarsest change-time granularity in use (one second on HFS+ and
    /// ext3), doubled.
    static member RacyWindow = TimeSpan.FromSeconds 2.0

    new(now: unit -> DateTime) = FileContentHasher(now, FileStamp.read)

    new() = FileContentHasher(fun () -> DateTime.UtcNow)

    member _.Hash(path: string) : string =
        try
            let lookedAt = now ()

            match stamp path with
            | ValueSome stamp ->
                match memo.TryGetValue path with
                | true, struct (memoStamp, hash) when memoStamp = stamp -> hash
                | _ ->
                    let hash = read path

                    if lookedAt - stamp.ChangedAt > FileContentHasher.RacyWindow then
                        memo[path] <- struct (stamp, hash)

                    hash
            | ValueNone when not (File.Exists path) -> "missing"
            | ValueNone -> read path
        with ex ->
            Logging.debug "cache" $"Could not hash %s{path}: %s{ex.Message}"
            "unreadable"

/// A file's stamp as cache-key text, read without its bytes: its length and last-write
/// time, `"missing"` when there is no file. A build that rewrites an assembly moves its
/// last-write time; it is the signal MSBuild's own up-to-date checks trust for these
/// files. A copy that restores an older time onto bytes of the same length (`cp -p`,
/// `rsync -a`) is not seen. The status-change time would see it, but it moves only as
/// fast as the kernel's clock tick, so two writes close together could share one.
let fileStampText (path: string) : string =
    try
        let info = FileInfo path

        if info.Exists then
            $"%d{info.Length}:%d{info.LastWriteTimeUtc.Ticks}"
        else
            "missing"
    with ex ->
        Logging.debug "cache" $"Could not stamp %s{path}: %s{ex.Message}"
        "unreadable"

let internal isUnderRoot (repoRoot: string option) (path: string) =
    match repoRoot with
    | None -> true
    | Some root ->
        let full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)
        path.StartsWith(full + string Path.DirectorySeparatorChar, StringComparison.Ordinal)

/// The fingerprint of everything a file's check result depends on besides its own
/// bytes and its project's options, for EVERY file of one project at once:
///
/// - the files BEFORE it in its project's compile order (F# sees only those);
/// - every source file of every project it references, TRANSITIVELY — C referencing
///   B referencing A is type-checked against A's sources too — and that project's
///   compiler options, which decide what those sources declare (AUTOMATION-1566);
/// - the bytes of each `-r:` assembly inside the repository that is not the output of
///   a referenced F# project (a C# project's output, a vendored dll);
/// - the STAMP (`stampFile`, one stat, no read) of each `-r:` assembly outside it.
///   NuGet's and the SDK's live at version-qualified paths, so their path already names
///   their bytes, and hashing hundreds of them would spend the CPU the cache exists to
///   save. A sibling repository's `bin/X.dll` is rebuilt in place under one path, so
///   the path alone would serve results typed against its previous build;
/// - the stamp of each non-F# project reference (IL or PE), which is what FCS itself
///   re-reads such a reference on.
///
/// Referenced F# projects contribute their SOURCE content here, but that alone does not
/// decide a result: the checker (TransparentCompiler) types against a reference's
/// on-disk output DLL whenever that DLL is at least as new as the reference's sources,
/// and against its in-memory sources only otherwise (FCS 43.12.401,
/// `TransparentCompiler.fs:1884-1925` `ComputeAssemblyData`, dotnet/dotnet `e34a38d2`).
/// The DLL's bytes are therefore guarded per entry — `CachedCheck.ProjectOutputs`,
/// re-hashed on every hit — rather than here, because which of the two FCS reads is
/// decided only when the snapshot is built (ADR-037).
///
/// The closure is hashed once, then a running hash walks the compile order, so a
/// whole project costs one pass. Returns each source file's fingerprint and the
/// fingerprint of the complete project (for a file not in `SourceFiles`).
///
/// Without this a cached result survives a change to a file it was type-checked
/// against, and the cache serves diagnostics FCS would no longer produce.
/// The `-r:` assemblies of `opts` that are not a referenced F# project's output, and its
/// non-F# project references, as upstream-fingerprint parts: see `upstreamFingerprintsWith`.
let internal addAssemblyParts
    (parts: System.Collections.Generic.List<string>)
    (hashFile: string -> string)
    (stampFile: string -> string)
    (repoRoot: string option)
    (opts: FSharpProjectOptions)
    =
    let relativize = relativizeOption repoRoot

    let projectOutputs =
        opts.ReferencedProjects |> Array.map (fun r -> r.OutputFile) |> Set.ofArray

    for opt in opts.OtherOptions do
        if opt.StartsWith("-r:", StringComparison.Ordinal) then
            let path = opt.Substring 3

            if projectOutputs.Contains path then
                ()
            elif isUnderRoot repoRoot path then
                parts.Add $"ref:%s{relativize path}=%s{hashFile path}"
            else
                parts.Add $"outside-ref:%s{path}@%s{stampFile path}"

/// A non-F# project reference (IL or PE) as an upstream-fingerprint part: its output and
/// the stamp FCS re-reads it on.
let internal otherReferencePart (repoRoot: string option) (output: string) (stamp: DateTime) =
    $"other-ref:%s{relativizeOption repoRoot output}@%d{stamp.Ticks}"

/// The fingerprint tables, with or without the assembly and non-F# project references.
let private fingerprintTables
    (assemblies: bool)
    (hashFile: string -> string)
    (stampFile: string -> string)
    (repoRoot: string option)
    (options: FSharpProjectOptions)
    : System.Collections.Generic.IReadOnlyDictionary<string, string> * string =
    let relativize = relativizeOption repoRoot
    let parts = System.Collections.Generic.List<string>()
    let visited = System.Collections.Generic.HashSet<string>()

    let hashAssemblyRefs (opts: FSharpProjectOptions) =
        if assemblies then
            addAssemblyParts parts hashFile stampFile repoRoot opts

    let rec addProject (opts: FSharpProjectOptions) =
        if visited.Add opts.ProjectFileName then
            parts.Add $"project:%s{relativize opts.ProjectFileName}"

            // Its defines and language version decide what its sources declare. Its `-r:`
            // options are assemblies, which `hashAssemblyRefs` names.
            for option in opts.OtherOptions do
                if not (option.StartsWith("-r:", StringComparison.Ordinal)) then
                    parts.Add $"option:%s{relativize option}"

            for source in opts.SourceFiles do
                parts.Add $"%s{relativize source}=%s{hashFile source}"

            hashAssemblyRefs opts
            addReferences opts

    and addReferences (opts: FSharpProjectOptions) =
        for reference in opts.ReferencedProjects do
            match reference with
            | FSharpReferencedProject.FSharpReference(_, referenced) -> addProject referenced
            | FSharpReferencedProject.PEReference(getStamp, _) ->
                if assemblies then
                    parts.Add(otherReferencePart repoRoot reference.OutputFile (getStamp ()))
            | FSharpReferencedProject.ILModuleReference(output, getStamp, _) ->
                if assemblies then
                    parts.Add(otherReferencePart repoRoot output (getStamp ()))

    visited.Add options.ProjectFileName |> ignore
    hashAssemblyRefs options
    addReferences options

    let table = System.Collections.Generic.Dictionary<string, string>()
    let mutable running = sha256Hex (String.concat "\n" parts)

    for source in options.SourceFiles do
        // First occurrence wins: a file listed twice is checked at its first position.
        if not (table.ContainsKey source) then
            table[source] <- running

        running <- sha256Hex $"%s{running}\n%s{relativize source}=%s{hashFile source}"

    table :> System.Collections.Generic.IReadOnlyDictionary<string, string>, running

/// Each file's upstream: every assembly its project references (by content or
/// stamp), the sources of every F# project it references, and
/// the files before it in compile order.
let upstreamFingerprintsWith
    (hashFile: string -> string)
    (stampFile: string -> string)
    (repoRoot: string option)
    (options: FSharpProjectOptions)
    : System.Collections.Generic.IReadOnlyDictionary<string, string> * string =
    fingerprintTables true hashFile stampFile repoRoot options

/// `upstreamFingerprintsWith` over the repository's SOURCES alone: the files before each
/// file, and the sources and options of the F# projects it references, without any assembly
/// or non-F# project reference. It names what a session's snapshot holds (ADR-047), so a build that
/// rewrites an output does not move it.
let sourceUpstreamFingerprints
    (hashFile: string -> string)
    (repoRoot: string option)
    (options: FSharpProjectOptions)
    : System.Collections.Generic.IReadOnlyDictionary<string, string> * string =
    fingerprintTables false hashFile fileStampText repoRoot options

/// `upstreamFingerprintsWith`, stamping outside assemblies with `fileStampText`.
let upstreamFingerprints
    (hashFile: string -> string)
    (repoRoot: string option)
    (options: FSharpProjectOptions)
    : System.Collections.Generic.IReadOnlyDictionary<string, string> * string =
    upstreamFingerprintsWith hashFile fileStampText repoRoot options

/// A file's fingerprint from its project's table: its own entry, or the whole
/// project's fingerprint for a file not in `SourceFiles`.
let private fingerprintIn
    (table: System.Collections.Generic.IReadOnlyDictionary<string, string>, whole: string)
    (filePath: string)
    : string =
    match table.TryGetValue filePath with
    | true, fingerprint -> fingerprint
    | false, _ -> whole

/// `upstreamFingerprintsWith` for one file.
let upstreamFingerprintWith
    (hashFile: string -> string)
    (stampFile: string -> string)
    (repoRoot: string option)
    (filePath: string)
    (options: FSharpProjectOptions)
    : string =
    fingerprintIn (upstreamFingerprintsWith hashFile stampFile repoRoot options) filePath

/// `upstreamFingerprints` for one file.
let upstreamFingerprint
    (hashFile: string -> string)
    (repoRoot: string option)
    (filePath: string)
    (options: FSharpProjectOptions)
    : string =
    upstreamFingerprintWith hashFile fileStampText repoRoot filePath options

/// A file's recorded API signature (`ApiSignature.ofResult`) when it holds for these
/// inputs: `signatureOf project file contentHash apiUpstream contentUpstream`, where the
/// upstreams are the file's own `apiUpstreamFingerprintsWith` and `upstreamFingerprintsWith`
/// entries. A record holds when its bytes are these and EITHER upstream is the one it was
/// recorded against: equal content upstream means nothing before the file changed at all,
/// and equal API upstream means nothing it can see did. None when no record holds, or the
/// file has no signature of its own.
type internal SignatureLookup = string -> string -> string -> string -> string -> string option

/// `upstreamFingerprintsWith` with each earlier file named by its API SIGNATURE instead of
/// its content, wherever `signatureOf` has one for it: what decides a file's check result
/// is what the files before it declare, not their comments or bodies. A file with no
/// recorded signature is named by its content, as before, so a missing record can only
/// cost a check, never skip one.
///
/// A referenced F# project contributes its whole chain (the value after its last file,
/// which covers its own references in turn) and its options, in place of every source of
/// its transitive closure. The assembly references and the non-F# project references are
/// the same parts `upstreamFingerprintsWith` names. Each project's chain starts from its
/// own options (without the source list, which the chain itself names), so an edit to its
/// defines moves every signature recorded under it.
///
/// Sound by induction over the compile order: a file's entry equals another's only when,
/// for each file before it, either the bytes are equal or a check of those bytes against
/// an equal entry declared an equal signature.
/// `apiUpstreamFingerprintsWith`'s tables, and how its walk named each source file of the
/// project and of every F# project it references, transitively: `api:<signature>` or
/// `content:<hash>` (`ApiChain.Parts`, keyed by the path as the options list it). A file
/// two projects of the closure both compile is named as the first walked names it.
[<NoComparison; NoEquality>]
type internal ApiChain =
    { Table: System.Collections.Generic.IReadOnlyDictionary<string, string>
      Whole: string
      Parts: System.Collections.Generic.IReadOnlyDictionary<string, string> }

let internal apiChainWith
    (hashFile: string -> string)
    (stampFile: string -> string)
    (contentTableOf: FSharpProjectOptions -> System.Collections.Generic.IReadOnlyDictionary<string, string> * string)
    (signatureOf: SignatureLookup)
    (repoRoot: string option)
    (options: FSharpProjectOptions)
    : ApiChain =
    let relativize = relativizeOption repoRoot
    let wholes = System.Collections.Generic.Dictionary<string, string>()
    let named = System.Collections.Generic.Dictionary<string, string>()

    let rec chain (opts: FSharpProjectOptions) =
        let parts = System.Collections.Generic.List<string>()
        // Without the source list (AUTOMATION-1613): the chain below names every file.
        parts.Add $"options:%s{getProjectFlagsHashRelativeTo repoRoot opts}"
        addAssemblyParts parts hashFile stampFile repoRoot opts

        for reference in opts.ReferencedProjects do
            match reference with
            | FSharpReferencedProject.FSharpReference(_, referenced) ->
                parts.Add $"project:%s{relativize referenced.ProjectFileName}=%s{wholeOf referenced}"
            | FSharpReferencedProject.PEReference(getStamp, _) ->
                parts.Add(otherReferencePart repoRoot reference.OutputFile (getStamp ()))
            | FSharpReferencedProject.ILModuleReference(output, getStamp, _) ->
                parts.Add(otherReferencePart repoRoot output (getStamp ()))

        let table = System.Collections.Generic.Dictionary<string, string>()
        let mutable running = sha256Hex (String.concat "\n" parts)
        let contentTable = lazy (contentTableOf opts)

        for source in opts.SourceFiles do
            if not (table.ContainsKey source) then
                table[source] <- running

            let content = hashFile source
            let contentUpstream = fingerprintIn contentTable.Value source

            let part =
                match signatureOf opts.ProjectFileName source content running contentUpstream with
                | Some signature -> "api:" + signature
                | None -> "content:" + content

            named.TryAdd(source, part) |> ignore
            running <- sha256Hex $"%s{running}\n%s{relativize source}=%s{part}"

        table, running

    and wholeOf (opts: FSharpProjectOptions) =
        match wholes.TryGetValue opts.ProjectFileName with
        | true, whole -> whole
        | false, _ ->
            // Marked before the walk, so a reference cycle names the project instead of
            // recursing without end.
            wholes[opts.ProjectFileName] <- $"cycle:%s{relativize opts.ProjectFileName}"
            let _, whole = chain opts
            wholes[opts.ProjectFileName] <- whole
            whole

    let table, whole = chain options

    { Table = table
      Whole = whole
      Parts = named }

let internal apiUpstreamFingerprintsWith
    (hashFile: string -> string)
    (stampFile: string -> string)
    (contentTableOf: FSharpProjectOptions -> System.Collections.Generic.IReadOnlyDictionary<string, string> * string)
    (signatureOf: SignatureLookup)
    (repoRoot: string option)
    (options: FSharpProjectOptions)
    : System.Collections.Generic.IReadOnlyDictionary<string, string> * string =
    let chain =
        apiChainWith hashFile stampFile contentTableOf signatureOf repoRoot options

    chain.Table, chain.Whole

/// AUTOMATION-1816's REFERENCES upstream of `filePath` (measurement only, never a key): the
/// project's options without the source list, its assembly and non-F# project references
/// (as `apiUpstreamFingerprintsWith` names them), and only the `references` (the files a
/// check of it resolved symbols in, `CacheInputs.usedDeclarationFiles`) that the API chain
/// names, each as it names them (`ApiChain.Parts`), in path order. The file itself, files
/// outside the chain (NuGet, the SDK) and repeats are left out. A referenced F# project
/// contributes only the referenced files of it, not its whole chain.
let internal referencesFingerprintWith
    (hashFile: string -> string)
    (stampFile: string -> string)
    (repoRoot: string option)
    (options: FSharpProjectOptions)
    (parts: System.Collections.Generic.IReadOnlyDictionary<string, string>)
    (filePath: string)
    (references: string list)
    : string =
    let relativize = relativizeOption repoRoot
    let lines = System.Collections.Generic.List<string>()
    lines.Add $"options:%s{getProjectFlagsHashRelativeTo repoRoot options}"
    addAssemblyParts lines hashFile stampFile repoRoot options

    for reference in options.ReferencedProjects do
        match reference with
        | FSharpReferencedProject.FSharpReference _ -> ()
        | FSharpReferencedProject.PEReference(getStamp, _) ->
            lines.Add(otherReferencePart repoRoot reference.OutputFile (getStamp ()))
        | FSharpReferencedProject.ILModuleReference(output, getStamp, _) ->
            lines.Add(otherReferencePart repoRoot output (getStamp ()))

    for file, part in
        references
        |> List.filter (fun file -> file <> filePath)
        |> List.distinct
        |> List.choose (fun file ->
            match parts.TryGetValue file with
            | true, part -> Some(relativize file, part)
            | false, _ -> None)
        |> List.sortBy fst do
        lines.Add $"%s{file}=%s{part}"

    sha256Hex (String.concat "\n" lines)

/// What a changed file declared before the change, as the files typed against it saw it:
/// what a change batch compares the file's new signature with to decide whether the
/// files after it, and the projects downstream, must be checked again.
[<RequireQualifiedAccess>]
type internal PriorDeclaration =
    /// A check of the file's EARLIER bytes declared this signature.
    | Declared of signature: string
    /// Nothing says what the files after it were typed against. The file was never
    /// recorded, or declares no signature of its own, or its record is already for the
    /// bytes on disk now: another check (a scan, a plugin's demand) reached them first and
    /// re-checked nothing after them against what they declare (AUTOMATION-1591).
    | Unknown

module internal PriorDeclaration =
    /// Read `UpstreamFingerprints.LastSignature`'s answer for a file whose bytes on disk
    /// now hash to `current`. Only a record of other bytes is evidence of what came before.
    let ofRecord (current: string) (record: (string * string option) option) : PriorDeclaration =
        match record with
        | Some(content, Some signature) when content <> current -> PriorDeclaration.Declared signature
        | Some _
        | None -> PriorDeclaration.Unknown

/// `upstreamFingerprints`, computed once per project per GENERATION and reused.
///
/// Per lookup, the fingerprint stats every file in the project's closure: for a scan
/// that is O(files × closure). A generation is one scan or one change batch
/// (`CheckPipeline.BeginGeneration`), so a project's table is built once per scan
/// instead of once per file. Inside a generation the table is a SNAPSHOT: an edit
/// landing mid-scan is seen by the next generation, which the watcher's change batch
/// (and every `check`'s forced rescan) starts. Nothing computed against a moved
/// snapshot is stored — `CheckPipeline` re-derives the key with `Fresh` before it
/// writes.
///
/// Until the first `BeginGeneration` every lookup is fresh: a caller that never
/// declares generations gets correct keys, just not the memo.
type UpstreamFingerprints(repoRoot: string option) =
    let hasher = FileContentHasher()

    let memo =
        System.Collections.Concurrent.ConcurrentDictionary<
            string,
            Lazy<System.Collections.Generic.IReadOnlyDictionary<string, string> * string>
         >()

    let mutable generationsDeclared = false

    let apiMemo =
        System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<ApiChain>>()

    let sourceMemo =
        System.Collections.Concurrent.ConcurrentDictionary<
            string,
            Lazy<System.Collections.Generic.IReadOnlyDictionary<string, string> * string>
         >()

    /// The last API signature recorded for each (project, file), with the inputs it was
    /// declared under: (content hash, `apiUpstreamFingerprintsWith` entry,
    /// `upstreamFingerprintsWith` entry, signature).
    let signatures =
        System.Collections.Concurrent.ConcurrentDictionary<
            struct (string * string),
            struct (string * string * string * string option)
         >()

    let signatureOf: SignatureLookup =
        fun project file content apiUpstream contentUpstream ->
            match signatures.TryGetValue(struct (project, file)) with
            | true, struct (recordedContent, recordedApi, recordedUpstream, signature) when
                recordedContent = content
                && (recordedApi = apiUpstream || recordedUpstream = contentUpstream)
                ->
                signature
            | _ -> None

    /// A project's content table, from this generation's memo once generations are declared.
    let contentTableOf (options: FSharpProjectOptions) =
        let build () =
            upstreamFingerprints hasher.Hash repoRoot options

        if System.Threading.Volatile.Read(&generationsDeclared) then
            memo
                .GetOrAdd(
                    $"%s{options.ProjectFileName}|%s{getProjectOptionsHashRelativeTo repoRoot options}",
                    fun _ -> lazy (build ())
                )
                .Value
        else
            build ()

    let keyedMemo =
        System.Collections.Concurrent.ConcurrentDictionary<
            string,
            Lazy<System.Collections.Generic.IReadOnlyDictionary<string, string> * string>
         >()

    /// The content hash of one file, from the same memo the tables are built from.
    member _.HashFile(path: string) : string = hasher.Hash path

    /// `filePath`'s entry in this generation's `keyedOptionsTable` for its project.
    /// `optionsHash` distinguishes two option sets for one project file.
    member _.KeyedOptions(filePath: string, options: FSharpProjectOptions, optionsHash: string) : string =
        let build () =
            keyedOptionsTable repoRoot hasher.Hash options

        let table =
            if System.Threading.Volatile.Read(&generationsDeclared) then
                keyedMemo.GetOrAdd($"%s{options.ProjectFileName}|%s{optionsHash}", fun _ -> lazy (build ())).Value
            else
                build ()

        keyedOptionsIn table filePath

    /// Drop every memoized table; the next lookup per project rebuilds it.
    member _.BeginGeneration() =
        memo.Clear()
        apiMemo.Clear()
        sourceMemo.Clear()
        keyedMemo.Clear()
        System.Threading.Volatile.Write(&generationsDeclared, true)

    /// Record what a check of `filePath` declared: `signature` (`ApiSignature.ofResult`)
    /// for the bytes hashing to `contentHash`, checked against `upstream` (its `ForApi`
    /// entry). Supersedes the file's previous record in that project.
    member internal _.RecordSignature
        (
            filePath: string,
            options: FSharpProjectOptions,
            contentHash: string,
            apiUpstream: string,
            contentUpstream: string,
            signature: string option
        ) =
        signatures[struct (options.ProjectFileName, filePath)] <-
            struct (contentHash, apiUpstream, contentUpstream, signature)

    /// Whether `filePath`'s record in `options`' project is for exactly these inputs.
    member internal _.HasSignatureFor
        (
            filePath: string,
            options: FSharpProjectOptions,
            contentHash: string,
            apiUpstream: string,
            contentUpstream: string
        ) =
        match signatures.TryGetValue(struct (options.ProjectFileName, filePath)) with
        | true, struct (recordedContent, recordedApi, recordedUpstream, _) ->
            recordedContent = contentHash
            && recordedApi = apiUpstream
            && recordedUpstream = contentUpstream
        | false, _ -> false

    /// The signature last recorded for `filePath` in `projectFile`, and the content hash
    /// it was recorded for; None when the file was never recorded there.
    member internal _.LastSignature(filePath: string, projectFile: string) : (string * string option) option =
        match signatures.TryGetValue(struct (projectFile, filePath)) with
        | true, struct (content, _, _, signature) -> Some(content, signature)
        | false, _ -> None

    /// `For`, by API signature: `filePath`'s `apiUpstreamFingerprintsWith` entry, from
    /// this generation's table for its project. Built at the project's first lookup in the
    /// generation, from the signatures recorded by then.
    member internal this.ForApi(filePath: string, options: FSharpProjectOptions, optionsHash: string) : string =
        let chain = this.ApiChain(options, optionsHash)
        fingerprintIn (chain.Table, chain.Whole) filePath

    /// This generation's API chain of `options`' project (see `ForApi`).
    member private _.ApiChain(options: FSharpProjectOptions, optionsHash: string) : ApiChain =
        let build () =
            apiChainWith hasher.Hash fileStampText contentTableOf signatureOf repoRoot options

        if System.Threading.Volatile.Read(&generationsDeclared) then
            apiMemo.GetOrAdd($"%s{options.ProjectFileName}|%s{optionsHash}", fun _ -> lazy (build ())).Value
        else
            build ()

    /// `referencesFingerprintWith` of `filePath` over `references` (absolute), from this
    /// generation's API chain for its project: AUTOMATION-1816's references upstream.
    /// Measurement only, never a key.
    member internal this.ReferencesFor
        (filePath: string, options: FSharpProjectOptions, optionsHash: string, references: string list)
        : string =
        referencesFingerprintWith
            hasher.Hash
            fileStampText
            repoRoot
            options
            (this.ApiChain(options, optionsHash)).Parts
            filePath
            references

    /// Fingerprint for `filePath`, from this generation's table for its project.
    /// `optionsHash` distinguishes two option sets for one project file.
    member this.For(filePath: string, options: FSharpProjectOptions, optionsHash: string) : string =
        if System.Threading.Volatile.Read(&generationsDeclared) then
            let table =
                memo.GetOrAdd(
                    $"%s{options.ProjectFileName}|%s{optionsHash}",
                    fun _ -> lazy (upstreamFingerprints hasher.Hash repoRoot options)
                )

            fingerprintIn table.Value filePath
        else
            this.Fresh(filePath, options)

    /// `filePath`'s entry in `sourceUpstreamFingerprints`, from this generation's table for
    /// its project: what it was checked against, in the terms of a session's snapshot.
    member _.ForSnapshot(filePath: string, options: FSharpProjectOptions, optionsHash: string) : string =
        let build () =
            sourceUpstreamFingerprints hasher.Hash repoRoot options

        let table =
            if System.Threading.Volatile.Read(&generationsDeclared) then
                sourceMemo.GetOrAdd($"%s{options.ProjectFileName}|%s{optionsHash}", fun _ -> lazy (build ())).Value
            else
                build ()

        fingerprintIn table filePath

    /// Fingerprint for `filePath` from disk now, bypassing the generation memo.
    member _.Fresh(filePath: string, options: FSharpProjectOptions) : string =
        upstreamFingerprint hasher.Hash repoRoot filePath options

/// Compact tuple representation of an FCS diagnostic — what the hash actually
/// depends on. Extracted from fcsCheckSignature so the hashing/sorting logic
/// can be unit-tested without constructing a real FSharpCheckFileResults
/// (which has no public constructor and requires a live FCS instance).
type DiagnosticSignature =
    { StartLine: int
      StartColumn: int
      ErrorNumber: int
      Severity: string
      Message: string }

/// Hash a sequence of diagnostic signatures. Sorting by (line, column, error)
/// makes the hash stable across FCS internal ordering changes; encoding is
/// length-implicit-via-newline-separator (FCS diagnostic fields don't contain
/// newlines in normal usage).
let hashDiagnosticSignatures (signatures: DiagnosticSignature seq) : string =
    let parts =
        signatures
        |> Seq.sortBy (fun d -> d.StartLine, d.StartColumn, d.ErrorNumber)
        |> Seq.map (fun d -> $"%d{d.StartLine}:%d{d.StartColumn}:%d{d.ErrorNumber}:%s{d.Severity}:%s{d.Message}")
        |> String.concat "\n"

    sha256Hex parts

/// Hash a thunk that produces diagnostic signatures. If the thunk throws,
/// fold the exception's type and message into a synthesized hash payload so
/// distinct failure modes produce distinct cache keys (instead of all
/// collapsing to a single magic literal). The exception is logged at error so a
/// real bug isn't silently absorbed.
///
/// Extracted as a thunk-taking helper so the failure path is unit-testable
/// without constructing a real (or breakable) FSharpCheckFileResults.
let hashDiagnosticsOrFailure (extract: unit -> DiagnosticSignature seq) : string =
    try
        extract () |> hashDiagnosticSignatures
    with ex ->
        Logging.error "cache" $"diagnostic-hash failed (%s{ex.GetType().FullName}): %s{ex.ToString()}"

        // Hashing the synthesized payload (rather than returning a literal prefix)
        // keeps the failure output the same shape as the success path — a hex digest —
        // so callers need no separate branch.
        sha256Hex $"diagnostic-hash-failed:%s{ex.GetType().FullName}:%s{ex.Message}"

/// Signature of FCS check results, suitable as an oracle answer for plugin cache
/// keys. Two runs of the same file with an identical FCS view hash the same. When a
/// cross-file change shifts FCS's view of this file (a new error from an upstream
/// symbol change), the signature differs even though the file's source bytes are
/// identical — invalidating downstream plugin caches that include the signature.
///
/// Returns "parse-only" for ParseOnly results (FCS aborted before type
/// checking, so no useful signature is available).
///
/// Hashes every diagnostic FCS reported; a replay answers with what the check filed.
let fcsCheckSignature (result: FileCheckResult) : string =
    match result.CheckResults with
    | ParseOnly _ -> "parse-only"
    // What the filed check answered (ADR-059 §17): computed from the live diagnostics then.
    | Replayed outputs -> outputs.FcsSignature
    | FullCheck(_, results) ->
        hashDiagnosticsOrFailure (fun () ->
            results.Diagnostics
            |> Array.map (fun d ->
                { StartLine = d.StartLine
                  StartColumn = d.StartColumn
                  ErrorNumber = d.ErrorNumber
                  Severity = $"%A{d.Severity}"
                  Message = d.Message })
            :> DiagnosticSignature seq)

/// The check-result cache key: the file's own bytes, and — in the options half — the
/// checker build (`toolchainIdentity`), its project's options hash and its upstream
/// fingerprint (`upstreamFingerprints`). The one definition `CheckPipeline` looks
/// results up by. Returns None when the file cannot be read — callers must treat this
/// as a miss.
let makeCacheKeyWith
    (provider: ICacheKeyProvider)
    (toolchain: string)
    (optionsHash: string)
    (upstream: string)
    (filePath: string)
    : CacheKey option =
    provider.GetFileHash(filePath)
    |> Option.map (fun fileHash ->
        { FileHash = ContentHash.create fileHash
          ProjectOptionsHash = ContentHash.create (sha256Hex $"%s{toolchain}|%s{optionsHash}|%s{upstream}") })

/// `makeCacheKeyWith` under this process's toolchain, with no repository root: every
/// path hashed as written.
let makeCacheKey (provider: ICacheKeyProvider) (filePath: string) (options: FSharpProjectOptions) : CacheKey option =
    let hashFile = FileContentHasher().Hash
    let upstream = upstreamFingerprint hashFile None filePath options
    makeCacheKeyWith provider toolchainIdentity (keyedOptionsOf None hashFile options filePath) upstream filePath

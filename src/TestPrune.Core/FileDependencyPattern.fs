/// The path dialect of `[<DependsOnFile>]` and `[<DependsOnGlob>]`, in one source file.
///
/// Compiled into TestPrune.Core, whose selection matches a changed path against it, and into
/// FsHotWatch.Core, whose tree hash and watcher find the files it names (AUTOMATION-1597).
/// Neither assembly references the other. Two copies would let a file be hashed under one
/// reading of a pattern and selected under another.
module internal TestPrune.FileDependencyPattern

open System
open System.Text
open System.Text.RegularExpressions

/// Translate a TestPrune glob into a regex. Supported tokens:
///   `**` — any number of path segments (including zero)
///   `*`  — any sequence of chars except `/`
///   `?`  — any single char except `/`
/// All other chars are literal. Match is anchored at both ends; paths are repo-relative
/// forward-slash strings. This is deliberately a tiny dialect — negations, character
/// classes, and brace expansion are out of scope.
let globToRegex (pattern: string) : Regex =
    let sb = StringBuilder()
    sb.Append('^') |> ignore
    let mutable i = 0

    while i < pattern.Length do
        let c = pattern[i]

        if c = '*' && i + 1 < pattern.Length && pattern[i + 1] = '*' then
            sb.Append(".*") |> ignore
            i <- i + 2
            // eat a trailing '/' so "**/foo" matches "foo" as well as "a/foo"
            if i < pattern.Length && pattern[i] = '/' then
                i <- i + 1
        elif c = '*' then
            sb.Append("[^/]*") |> ignore
            i <- i + 1
        elif c = '?' then
            sb.Append("[^/]") |> ignore
            i <- i + 1
        else
            sb.Append(Regex.Escape(string c)) |> ignore
            i <- i + 1

    sb.Append('$') |> ignore
    Regex(sb.ToString(), RegexOptions.CultureInvariant ||| RegexOptions.Compiled)

/// Normalize a path to the shape used in attribute arguments: forward slashes, no leading
/// `./`. Callers already produce repo-relative paths, so this is just a safety filter.
let normalizePath (path: string) : string =
    let p = path.Replace('\\', '/')

    if p.StartsWith("./", StringComparison.Ordinal) then
        p.Substring(2)
    else
        p

/// The files tests DECLARE they depend on: the targets of `[<DependsOnFile(path)>]` and
/// `[<DependsOnGlob(pattern)>]` (AUTOMATION-1597).
///
/// A file a test says it reads can change what that test concludes, so by `VerdictInputs`'
/// rule it belongs in the tree hash wherever it lives. Under `src/` and `tests/` the walk
/// already holds it; anywhere else (`data/x.json`, a file under `bin/`) nothing did, and an
/// edit to it left a green earned before the edit applying.
///
/// READ FROM THE SOURCES, not from the impact index. The tree hash is computed where there is
/// no index (a CLI reading a verdict, a fresh checkout looking up another's evidence), and it
/// must be a function of the tree alone: two checkouts holding the same bytes agree on it. An
/// index that had not caught up with the sources would hash a tree without the declaration
/// they hold.
///
/// The attributes are matched by name, as TestPrune matches them. An argument is read when it
/// is a string literal, a `[<Literal>]` value declared in the sources, or a `+` of those. Any
/// other argument is reported (`Declared.Unreadable`), never guessed.
module FsHotWatch.DeclaredTestInputs

open System
open System.Collections.Concurrent
open System.IO
open System.Text
open System.Text.RegularExpressions
open TestPrune

/// What one attribute declares: repo-relative, forward slashes, no leading `./`.
[<RequireQualifiedAccess>]
type Declaration =
    /// `DependsOnFile`: exactly this path.
    | File of path: string
    /// `DependsOnGlob`: every path the pattern matches.
    | Glob of pattern: string

module Declaration =
    /// The path or pattern as declared.
    let text =
        function
        | Declaration.File path -> path
        | Declaration.Glob pattern -> pattern

/// The declarations a set of sources makes.
type Declared =
    {
        /// Distinct, sorted.
        Declarations: Declaration list
        /// Each declaration whose target could not be read from the sources: the source file,
        /// absolute, and why.
        Unreadable: (string * string) list
    }

// ---------------------------------------------------------------------------
// Reading one source file
// ---------------------------------------------------------------------------

/// The tokens the reader tells apart. This assembly holds no F# compiler, and a tree hash is
/// computed by processes that must not load one, so the sources are lexed here, as
/// `PluginInputs` reads a script's directives. A lexer rather than a text search: a comment or
/// a string that mentions an attribute declares nothing.
[<RequireQualifiedAccess>]
type private Token =
    | Name of string
    | Text of string
    /// An interpolated string: its value is not known from the source.
    | Opaque
    | AttributesOpen
    | AttributesClose
    | Symbol of char

let private isNameStart (c: char) = Char.IsLetter c || c = '_'

let private isNamePart (c: char) =
    Char.IsLetterOrDigit c || c = '_' || c = '\''

/// The tokens of an F# source, comments and whitespace dropped.
let private tokenize (text: string) : Token list =
    let startsAt (i: int) (s: string) =
        String.CompareOrdinal(text, i, s, 0, s.Length) = 0

    let endOr (i: int) = if i < 0 then text.Length else i

    /// The index after a block comment opened at `i`; comments nest.
    let rec afterComment (i: int) (depth: int) =
        if i >= text.Length || depth = 0 then i
        elif startsAt i "(*" then afterComment (i + 2) (depth + 1)
        elif startsAt i "*)" then afterComment (i + 2) (depth - 1)
        else afterComment (i + 1) depth

    /// A regular string's value and the index after it, from the character after its quote.
    let rec regular (i: int) (value: StringBuilder) =
        if i >= text.Length then
            value.ToString(), i
        elif text[i] = '"' then
            value.ToString(), i + 1
        elif text[i] = '\\' && i + 1 < text.Length then
            let escaped =
                match text[i + 1] with
                | 'n' -> "\n"
                | 't' -> "\t"
                | 'r' -> "\r"
                | '"' -> "\""
                | '\\' -> "\\"
                | other -> $"\\%c{other}"

            regular (i + 2) (value.Append escaped)
        else
            regular (i + 1) (value.Append text[i])

    let rec verbatim (i: int) (value: StringBuilder) =
        if i >= text.Length then
            value.ToString(), i
        elif startsAt i "\"\"" then
            verbatim (i + 2) (value.Append '"')
        elif text[i] = '"' then
            value.ToString(), i + 1
        else
            verbatim (i + 1) (value.Append text[i])

    let triple (i: int) =
        let close = endOr (text.IndexOf("\"\"\"", i, StringComparison.Ordinal))
        text.Substring(i, close - i), min text.Length (close + 3)

    /// The string that starts at `i`, when one does: its token and the index after it.
    let tryString (i: int) =
        let sigils =
            let mutable n = i

            while n < text.Length && (text[n] = '$' || text[n] = '@') do
                n <- n + 1

            text.Substring(i, n - i)

        let quote = i + sigils.Length

        if quote >= text.Length || text[quote] <> '"' then
            None
        else
            let value, next =
                if startsAt quote "\"\"\"" then
                    triple (quote + 3)
                elif sigils.Contains '@' then
                    verbatim (quote + 1) (StringBuilder())
                else
                    regular (quote + 1) (StringBuilder())

            Some(
                (if sigils.Contains '$' then
                     Token.Opaque
                 else
                     Token.Text value),
                next
            )

    /// The index after a character literal at `i`, or after the quote of a type variable.
    let afterQuote (i: int) =
        if startsAt (i + 1) "\\" then
            match text.IndexOf('\'', min text.Length (i + 3)) with
            | -1 -> i + 1
            | close -> close + 1
        elif i + 2 < text.Length && text[i + 2] = '\'' then
            i + 3
        else
            i + 1

    let rec from (i: int) (found: Token list) =
        if i >= text.Length then
            List.rev found
        elif Char.IsWhiteSpace text[i] then
            from (i + 1) found
        elif startsAt i "//" then
            from (endOr (text.IndexOf('\n', i))) found
        elif startsAt i "(*" && not (startsAt i "(*)") then
            from (afterComment (i + 2) 1) found
        elif startsAt i "[<" then
            from (i + 2) (Token.AttributesOpen :: found)
        elif startsAt i ">]" then
            from (i + 2) (Token.AttributesClose :: found)
        elif text[i] = '\'' then
            from (afterQuote i) found
        elif startsAt i "``" then
            let close = endOr (text.IndexOf("``", i + 2, StringComparison.Ordinal))
            from (min text.Length (close + 2)) (Token.Name(text.Substring(i + 2, close - i - 2)) :: found)
        elif isNameStart text[i] then
            let mutable close = i + 1

            while close < text.Length && isNamePart text[close] do
                close <- close + 1

            from close (Token.Name(text.Substring(i, close - i)) :: found)
        else
            match tryString i with
            | Some(token, next) -> from next (token :: found)
            | None -> from (i + 1) (Token.Symbol text[i] :: found)

    from 0 []

/// One operand of a string argument.
[<RequireQualifiedAccess>]
type private Operand =
    | Text of string
    /// A value named elsewhere, by the last segment of its path.
    | Named of string

/// A string expression: the operands of a `+`, in order.
type private Expression = Operand list

/// What one file contributes.
[<NoComparison; NoEquality>]
type private FileScan =
    {
        /// Each declaration, and its argument (`None` when its shape is not one the reader knows).
        Uses: ((string -> Declaration) * Expression option) list
        /// The `[<Literal>]` values the file declares, by name.
        Literals: (string * Expression) list
    }

let private emptyScan = { Uses = []; Literals = [] }

/// The string expression at the head of `tokens`, and what follows it.
let rec private expression (tokens: Token list) : (Expression * Token list) option =
    let rec named tokens =
        match tokens with
        | Token.Name _ :: Token.Symbol '.' :: (Token.Name _ :: _ as rest) -> named rest
        | Token.Name name :: rest -> Some(Operand.Named name, rest)
        | _ -> None

    let operand =
        match tokens with
        | Token.Text value :: rest -> Some(Operand.Text value, rest)
        | _ -> named tokens

    match operand with
    | Some(first, Token.Symbol '+' :: rest) -> expression rest |> Option.map (fun (more, rest) -> first :: more, rest)
    | Some(only, rest) -> Some([ only ], rest)
    | None -> None

/// An attribute's one string argument, `tokens` starting after the attribute's name:
/// `("x")`, `(path = "x")` or `"x"`.
let private argument (tokens: Token list) : Expression option =
    let inner =
        match tokens with
        | Token.Symbol '(' :: Token.Name _ :: Token.Symbol '=' :: rest
        | Token.Symbol '(' :: rest -> rest
        | rest -> rest

    match expression inner with
    | Some(found, (Token.Symbol(')' | ';') | Token.AttributesClose) :: _) -> Some found
    | Some _
    | None -> None

let private declarationOf (attribute: string) : (string -> Declaration) option =
    match attribute with
    | "DependsOnFile"
    | "DependsOnFileAttribute" -> Some Declaration.File
    | "DependsOnGlob"
    | "DependsOnGlobAttribute" -> Some Declaration.Glob
    | _ -> None

/// The value a `[<Literal>]` attribute annotates, `tokens` starting after its attribute list.
let rec private literal (tokens: Token list) : (string * Expression) option =
    match tokens with
    | Token.Name("let" | "private" | "internal" | "public") :: rest -> literal rest
    | Token.Name name :: Token.Symbol ':' :: Token.Name _ :: Token.Symbol '=' :: rest
    | Token.Name name :: Token.Symbol '=' :: rest -> expression rest |> Option.map (fun (value, _) -> name, value)
    | _ -> None

let private scanText (text: string) : FileScan =
    let rec outside (tokens: Token list) (found: FileScan) =
        match tokens with
        | [] -> found
        | Token.AttributesOpen :: rest -> inside false rest found
        | _ :: rest -> outside rest found

    and inside (isLiteral: bool) (tokens: Token list) (found: FileScan) =
        match tokens with
        | [] -> found
        | Token.AttributesClose :: rest when isLiteral ->
            outside
                rest
                { found with
                    Literals = Option.toList (literal rest) @ found.Literals }
        | Token.AttributesClose :: rest -> outside rest found
        | Token.Name("Literal" | "LiteralAttribute") :: rest -> inside true rest found
        | Token.Name name :: rest ->
            match declarationOf name with
            | Some declare ->
                inside
                    isLiteral
                    rest
                    { found with
                        Uses = (declare, argument rest) :: found.Uses }
            | None -> inside isLiteral rest found
        | _ :: rest -> inside isLiteral rest found

    // Most sources hold neither name, and need no tokens.
    if
        text.Contains("DependsOn", StringComparison.Ordinal)
        || text.Contains("Literal", StringComparison.Ordinal)
    then
        outside (tokenize text) emptyScan
    else
        emptyScan

/// Each source's scan, under the identity its file had when it was read. The tree is hashed
/// several times per check and most sources have not moved between two of those.
/// `ContentHashCache` trusts the same identity for a content hash.
let private scans = ConcurrentDictionary<string, FileIdentity.Identity * FileScan>()

let private scanFile (path: string) : FileScan =
    let read () =
        // A source that cannot be read is an unhashable entry of the tree already, so no
        // verdict applies to it whatever it declares.
        VerdictInputs.tryRead emptyScan (fun () -> scanText (File.ReadAllText path))

    match FileIdentity.read path with
    | ValueNone -> read ()
    | ValueSome identity ->
        match scans.TryGetValue path with
        | true, (known, scan) when known = identity -> scan
        | _ ->
            let scan = read ()
            scans[path] <- (identity, scan)
            scan

// ---------------------------------------------------------------------------
// The declarations of a tree
// ---------------------------------------------------------------------------

/// Whether a path is an F# source whose attributes count.
let isSource (path: string) =
    path.EndsWith(".fs", StringComparison.OrdinalIgnoreCase)
    || path.EndsWith(".fsx", StringComparison.OrdinalIgnoreCase)

/// How deep a `[<Literal>]` may be defined through others. F# refuses a cycle, so this only
/// bounds sources that do not compile.
[<Literal>]
let private MaxLiteralDepth = 16

let private escapesRepo (path: string) =
    Path.IsPathRooted path || path.Split('/') |> Array.contains ".."

/// The declarations the sources among `files` (absolute paths) make. A name declared as a
/// `[<Literal>]` in several modules stands for each of its values: hashing one file too many
/// costs a re-run, one too few a false green.
let ofFiles (files: string seq) : Declared =
    let scanned =
        files
        |> Seq.filter isSource
        |> Seq.map (fun file -> file, scanFile file)
        |> List.ofSeq

    let literals =
        lazy
            (scanned
             |> List.collect (fun (_, scan) -> scan.Literals)
             |> List.groupBy fst
             |> List.map (fun (name, values) -> name, values |> List.map snd)
             |> Map.ofList)

    /// Every value an expression can have; none when a part of it is not known.
    let rec valuesOf (depth: int) (value: Expression) : string list =
        let operand =
            function
            | Operand.Text text -> [ text ]
            | Operand.Named name when depth < MaxLiteralDepth ->
                literals.Value
                |> Map.tryFind name
                |> Option.defaultValue []
                |> List.collect (valuesOf (depth + 1))
            | Operand.Named _ -> []

        value
        |> List.map operand
        |> List.fold (fun prefixes parts -> List.allPairs prefixes parts |> List.map (fun (a, b) -> a + b)) [ "" ]
        |> List.distinct

    let read =
        [ for file, scan in scanned do
              for declare, argument in scan.Uses do
                  match argument |> Option.map (valuesOf 0) |> Option.defaultValue [] with
                  | [] ->
                      Error(
                          file,
                          "its argument is not a string literal, a [<Literal>] value of these sources, or a + of those"
                      )
                  | paths ->
                      for path in paths do
                          let path = FileDependencyPattern.normalizePath path

                          if escapesRepo path then
                              Error(file, $"'%s{path}' is not inside the repository")
                          else
                              Ok(declare path) ]

    { Declarations =
        read
        |> List.choose (function
            | Ok declaration -> Some declaration
            | Error _ -> None)
        |> List.distinct
        |> List.sort
      Unreadable =
        read
        |> List.choose (function
            | Error why -> Some why
            | Ok _ -> None)
        |> List.distinct }

// ---------------------------------------------------------------------------
// The files they name
// ---------------------------------------------------------------------------

/// The directory a glob's walk starts from: its leading segments with no wildcard, repo-relative.
let internal globRoot (pattern: string) : string =
    let segments = pattern.Split '/'

    segments
    |> Array.take (segments.Length - 1)
    |> Array.takeWhile (fun segment -> segment.IndexOfAny [| '*'; '?' |] < 0)
    |> String.concat "/"

/// Whether a repo-relative path is one of a declaration's files. Build output and tooling
/// directories follow `VerdictInputs`' rule: a declaration may be POINTED AT them, and a
/// wildcard does not SWEEP INTO them. `[<DependsOnFile("tests/P/bin/gen.json")>]` names a
/// file; `[<DependsOnGlob("tests/**/*.json")>]` does not mean every copy a build made of one.
let internal matcher (declaration: Declaration) : string -> bool =
    match declaration with
    | Declaration.File path -> fun rel -> String.Equals(path, rel, StringComparison.Ordinal)
    | Declaration.Glob pattern ->
        let regex: Regex = FileDependencyPattern.globToRegex pattern
        let root = globRoot pattern

        fun rel ->
            if not (regex.IsMatch rel) then
                false
            else
                let below = if root = "" then rel else rel.Substring(root.Length + 1)
                let segments = below.Split '/'

                segments
                |> Array.take (segments.Length - 1)
                |> Array.exists SafeWalk.SourceExcludedDirs.Contains
                |> not

/// Prefix of the tree-hash entry of a declaration that matched no file: a key no real path
/// produces. Its own prefix, not `VerdictInputs.SentinelPrefix`: that one marks an input every
/// check may read, this one an input of the tests that declare it.
[<Literal>]
let SentinelPrefix = "!test-input:"

/// What declarations resolve to on disk.
type Resolution =
    {
        /// Absolute paths of the files they name. Sorted, distinct.
        Files: string list
        /// The declared paths and patterns that match nothing. Sorted, distinct.
        Absent: string list
        /// Repo-relative paths a declaration reaches that could not be read. Sorted, distinct.
        Unreadable: string list
    }

/// Resolve declarations against the tree at `repoRoot`. A glob leaves out what the repository
/// ignores, as a `verdictInputs` glob does; a named file is taken as named.
let resolve (repoRoot: string) (declarations: Declaration list) : Resolution =
    let root = Path.GetFullPath repoRoot
    let ignores = lazy (PathFilter.GitIgnores root)

    let relativeTo (abs: string) =
        Path.GetRelativePath(root, abs).Replace('\\', '/')

    let resolved =
        declarations
        |> List.map (fun declaration ->
            let files, holes =
                match declaration with
                | Declaration.File path ->
                    let abs = Path.GetFullPath(Path.Combine(root, path))

                    if File.Exists abs then
                        [ abs ], []
                    else
                        // Not a file, or one that could not be looked up.
                        [], SafeWalk.unreachable abs |> Option.map _.Path |> Option.toList
                | Declaration.Glob pattern ->
                    let isMatch = matcher declaration

                    let files, holes =
                        VerdictInputs.trackedUnder
                            ignores.Value
                            (Path.GetFullPath(Path.Combine(root, globRoot pattern)))

                    files |> List.filter (relativeTo >> isMatch), holes

            Declaration.text declaration, files, holes)

    { Files =
        resolved
        |> List.collect (fun (_, files, _) -> files)
        |> List.distinct
        |> List.sort
      Absent =
        resolved
        |> List.filter (fun (_, files, holes) -> List.isEmpty files && List.isEmpty holes)
        |> List.map (fun (text, _, _) -> text)
        |> List.distinct
        |> List.sort
      Unreadable =
        resolved
        |> List.collect (fun (_, _, holes) -> List.map relativeTo holes)
        |> List.distinct
        |> List.sort }

// ---------------------------------------------------------------------------
// Watching them
// ---------------------------------------------------------------------------

/// The declarations the sources under `repoRoot`'s discovery roots make now.
let ofRepo (repoRoot: string) : Declared =
    Discovery.existingDiscoveryRoots repoRoot
    |> Seq.collect (SafeWalk.bestEffortFilePaths SafeWalk.SourceExcludedDirs "*.fs*")
    |> ofFiles

/// Whether a path under `repoRoot` is one the sources declare, asked by a watcher of each
/// path its other rules do not know. The declarations are read when first asked for, and again
/// only after `SourcesMoved`, so an edit that declares a new path is watched from then on.
type Watched(repoRoot: string) =
    let gate = obj ()

    let read () =
        (ofRepo repoRoot).Declarations |> List.map matcher

    let mutable matchers = lazy (read ())

    /// An F# source was written, added or removed.
    member _.SourcesMoved() =
        lock gate (fun () -> matchers <- lazy (read ()))

    /// Whether `path` (absolute) is a declared path, whether or not a file is there.
    member _.Accepts(path: string) : bool =
        let rel = Path.GetRelativePath(repoRoot, path).Replace('\\', '/')

        not (escapesRepo rel)
        && lock gate (fun () -> matchers.Value) |> List.exists (fun isMatch -> isMatch rel)

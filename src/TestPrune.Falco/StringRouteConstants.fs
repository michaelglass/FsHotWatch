namespace TestPrune.Falco

open System
open System.Text.RegularExpressions
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

/// Resolves plain STRING-route navigation through a NAMED URL CONSTANT — a test that calls
/// `navigateTo Routes.settingsUrl` where `let settingsUrl = "/settings"` lives in ANOTHER file —
/// to the same URL literal the matcher already keys on. The test's own span holds no "/settings"
/// substring, so a purely textual matcher drops it (under-selection) — the string-route analogue
/// of the `Route.link` symbolic-navigation hole `UnionRouteLinks` closes.
///
/// This is ADDITIVE, has NOTHING to do with Falco.UnionRoutes, and helps plain string-route repos.
/// The `constant → url` map is built from the untyped syntax tree (a top-level `let`/`let rec`
/// binding whose right-hand side is a string LITERAL starting with `/`) — no fragile regex over
/// the binding itself. A constant contributes ONLY when its literal value matches an AFFECTED
/// route URL, so `let apiBase = "/api"` fires only when `/api` is itself the changed route: no
/// blanket over-selection.
///
/// Scope: only DIRECT string literals are resolved. A URL built dynamically — interpolated
/// (`$"/users/{id}"`), concatenated (`apiBase + "/x"`), or computed — stays unmatched and falls
/// back to plain literal-URL matching.
module StringRouteConstants =

    let private checker = lazy (FSharpChecker.Create())

    let private lastIdent (lid: LongIdent) : string option =
        lid |> List.tryLast |> Option.map (fun i -> i.idText)

    /// The bound identifier of a value binding pattern (`let x` / `let x: string`).
    let rec private identOfPat (pat: SynPat) : string option =
        match pat with
        | SynPat.Named(ident = SynIdent(id, _)) -> Some id.idText
        | SynPat.Typed(pat = inner) -> identOfPat inner
        | SynPat.Attrib(pat = inner) -> identOfPat inner
        | _ -> None

    /// The string value if the expression is (possibly typed/parenthesised) a string literal.
    let rec private stringLiteral (expr: SynExpr) : string option =
        match expr with
        | SynExpr.Const(SynConst.String(text = s), _) -> Some s
        | SynExpr.Typed(expr = inner) -> stringLiteral inner
        | SynExpr.Paren(expr = inner) -> stringLiteral inner
        | _ -> None

    /// Parse one source file → `(qualified-name, url)` for every top-level `let` bound to a URL
    /// string literal (value starts with `/`). Qualified name = enclosing module's last segment +
    /// "." + identifier (e.g. "Routes.settingsUrl"), matching how a test references it.
    let private parseConstants (fileName: string) (text: string) : (string * string) list =
        let opts =
            { FSharpParsingOptions.Default with
                SourceFiles = [| fileName |] }

        let parseResults =
            checker.Value.ParseFile(fileName, SourceText.ofString text, opts)
            |> Async.RunSynchronously

        let results = ResizeArray<string * string>()

        let handleBindings (moduleName: string) (bindings: SynBinding list) =
            for SynBinding(headPat = pat; expr = rhs) in bindings do
                match identOfPat pat, stringLiteral rhs with
                | Some ident, Some url when url.StartsWith "/" ->
                    let qualified = if moduleName = "" then ident else moduleName + "." + ident

                    results.Add(qualified, url)
                | _ -> ()

        let rec walkDecls (moduleName: string) (decls: SynModuleDecl list) =
            for decl in decls do
                match decl with
                | SynModuleDecl.Let(bindings = bindings) -> handleBindings moduleName bindings
                | SynModuleDecl.NestedModule(moduleInfo = moduleInfo; decls = nested) ->
                    walkDecls (lastIdent moduleInfo.LongIdent |> Option.defaultValue moduleName) nested
                | _ -> ()

        match parseResults.ParseTree with
        | ParsedInput.ImplFile(ParsedImplFileInput(contents = modules)) ->
            for SynModuleOrNamespace(longId = lid; decls = decls) in modules do
                walkDecls (lastIdent lid |> Option.defaultValue "") decls
        | _ -> ()

        List.ofSeq results

    /// Source files ready for constant-map building, each parsed at most once however many
    /// maps are built from them: a caller building one map per route over the same files pays
    /// for each file's parse once.
    type ConstantSources =
        private
            { Files: Lazy<(string * string) list> list }

    /// Whether the quote at `quote` can open a literal whose value starts with `/`: the slash
    /// follows it, or a line continuation does, which drops the break and the next line's indent.
    let private canOpenUrl (text: string) (quote: int) : bool =
        let rest = text.AsSpan(quote + 1)
        rest.StartsWith "/" || rest.StartsWith "\\\n" || rest.StartsWith "\\\r\n"

    /// Whether the literal opened by the quote at `quote` can be a binding's value: what stands
    /// before it, past blanks and parentheses, is the binding's `=`, or `begin`, a comment or a
    /// compiler directive between the two.
    let private canBeBound (text: string) (quote: int) : bool =
        // `@"/…"` and `"""/…"""` open with more than the one quote.
        let opening = text.AsSpan(0, quote).TrimEnd('"').TrimEnd('@')
        let before = opening.TrimEnd(" \t\r\n(")
        let lineStart = before.LastIndexOf '\n' + 1
        let line = before.Slice lineStart
        let endsItsLine = opening.Slice(before.Length).Contains '\n'

        before.EndsWith "="
        || before.EndsWith "begin"
        || before.EndsWith "*)"
        || (endsItsLine
            && (line.Contains("//", StringComparison.Ordinal) || line.TrimStart().StartsWith "#"))

    /// Whether `text` can declare a URL constant at all: false only when parsing it could find
    /// none, so an unparsed file never loses a constant. Most files holding a `"/` only pass it
    /// to a call, and parsing them all was most of a restarted daemon's first extension
    /// refresh (AUTOMATION-1964).
    let private mayDeclareConstant (text: string) : bool =
        let rec from (start: int) =
            match text.IndexOf('"', start) with
            | -1 -> false
            | quote -> (canOpenUrl text quote && canBeBound text quote) || from (quote + 1)

        from 0

    /// The URL constants one file declares; `[]` for a file that does not parse.
    let private constantsOf (path: string) (text: string) : (string * string) list =
        try
            parseConstants path text
        with _ ->
            []

    /// Wrap in-memory `(fileName, source)` pairs for `buildConstantMapFrom`.
    let constantSources (files: (string * string) list) : ConstantSources =
        { Files =
            files
            |> List.map (fun (path, text) ->
                lazy
                    (if mayDeclareConstant text then
                         constantsOf path text
                     else
                         [])) }

    /// Parsed constants kept between calls, keyed by a file's path AND full text, so a
    /// result read from it is exactly what parsing that text would give: an edited file
    /// misses and is parsed afresh. Each `Sources` call keeps only the files it was given,
    /// so the cache holds one tree, not the history of every tree it has seen.
    type ParseCache() =
        let gate = obj ()
        let mutable parses = 0
        let mutable parsed = Map.empty<string * string, Lazy<(string * string) list>>

        /// How many files this cache has handed to the F# parser: a restart's first refresh
        /// pays for every one of them (AUTOMATION-1964).
        member _.Parses: int = System.Threading.Volatile.Read(&parses)

        /// `constantSources`, reusing the parse of every file whose path and text are
        /// unchanged since the previous call.
        member _.Sources(files: (string * string) list) : ConstantSources =
            lock gate (fun () ->
                let entries =
                    files
                    |> List.map (fun (path, text) ->
                        let key = path, text

                        match Map.tryFind key parsed with
                        | Some constants -> key, constants
                        | None ->
                            key,
                            lazy
                                (if mayDeclareConstant text then
                                     System.Threading.Interlocked.Increment(&parses) |> ignore
                                     constantsOf path text
                                 else
                                     []))

                parsed <- Map.ofList entries

                { Files = entries |> List.map snd })

    /// Build the `"Module.const" → { url literals }` map from the sources that declare a URL
    /// constant one of `urlRegexes` matches. Such a source contributes ALL its constants, so
    /// `constantReferenceRegexes` can tell a bare name two of them share.
    let internal constantMapMatching (sources: ConstantSources) (urlRegexes: Regex list) : Map<string, Set<string>> =
        let names (_, url: string) =
            urlRegexes |> List.exists (fun regex -> regex.IsMatch url)

        sources.Files
        |> List.map _.Value
        |> List.filter (List.exists names)
        |> List.concat
        |> List.fold
            (fun acc (qualified, url) ->
                let urls =
                    match Map.tryFind qualified acc with
                    | Some existing -> Set.add url existing
                    | None -> Set.singleton url

                Map.add qualified urls acc)
            Map.empty

    /// `constantMapMatching` for route patterns: the sources that declare a constant one of
    /// `affectedUrls` accepts.
    let buildConstantMapFrom (sources: ConstantSources) (affectedUrls: Set<string>) : Map<string, Set<string>> =
        affectedUrls
        |> Set.toList
        |> List.map RouteUrl.toRegex
        |> constantMapMatching sources

    /// Build the `"Module.const" → { url literals }` map from in-memory `(fileName, source)`
    /// pairs. See `buildConstantMapFrom`.
    let buildConstantMap (files: (string * string) list) (affectedUrls: Set<string>) : Map<string, Set<string>> =
        buildConstantMapFrom (constantSources files) affectedUrls

    /// Boundary-anchored regexes matching a reference to any URL constant whose literal value
    /// matches an affected route URL, for the text of the file they are applied to. The affected
    /// URLs are supplied as the SAME regexes the literal matcher builds (`RouteUrl.toRegex`), so
    /// param / constraint / query / `#` / trailing semantics are IDENTICAL to literal matching — a
    /// constant `/users/123` is affected exactly when the literal would be.
    ///
    /// Each in-scope constant emits a regex on its QUALIFIED reference (`Routes.settingsUrl`). Its
    /// bare identifier (`settingsUrl`) is emitted:
    /// - for a constant that spells a route's pattern (`isPattern`), when no other such constant and
    ///   no constant of another route shares the name, so bare-name collisions never over-select;
    /// - for a filled-in one (`/users/1`), only in a file that opens or declares its module. Test
    ///   code is full of those under names every other test uses too (`url`, `path`).
    let internal constantReferencesIn
        (isPattern: string -> bool)
        (constantMap: Map<string, Set<string>>)
        (affectedUrlRegexes: Regex list)
        : string -> Regex list =
        let moduleAndName (qualified: string) =
            match qualified.LastIndexOf('.') with
            | i when i >= 0 -> qualified.Substring(0, i), qualified.Substring(i + 1)
            | _ -> "", qualified

        let isAffected (urls: Set<string>) =
            urls
            |> Set.exists (fun url -> affectedUrlRegexes |> List.exists (fun r -> r.IsMatch url))

        let filledIn, others =
            constantMap
            |> Map.toList
            |> List.partition (fun (_, urls) -> isAffected urls && not (Set.exists isPattern urls))

        let bareCounts = others |> List.countBy (fst >> moduleAndName >> snd) |> Map.ofList

        let qualifiedRegex (qualified: string) =
            Regex(@"(?<![\w])" + Regex.Escape qualified + @"(?![\w])", RegexOptions.Compiled)

        let bareRegex (bare: string) =
            Regex(@"(?<![\w.])" + Regex.Escape bare + @"(?![\w])", RegexOptions.Compiled)

        let everywhere =
            [ for qualified, urls in others do
                  if isAffected urls then
                      let _, bare = moduleAndName qualified
                      qualifiedRegex qualified

                      if Map.tryFind bare bareCounts = Some 1 then
                          bareRegex bare
              for qualified, _ in filledIn do
                  qualifiedRegex qualified ]

        let whereInScope =
            [ for qualified, _ in filledIn do
                  let moduleName, bare = moduleAndName qualified

                  Regex(
                      $@"^[ \t]*(?:open|module)\b[^\r\n]*(?<![\w])%s{Regex.Escape moduleName}(?![\w])",
                      RegexOptions.Multiline
                  ),
                  bareRegex bare ]

        fun fileText ->
            everywhere
            @ (whereInScope
               |> List.filter (fun (scope, _) -> scope.IsMatch fileText)
               |> List.map snd)

    /// `constantReferencesIn` for constants that all spell a route's pattern: the same regexes
    /// for every file.
    let constantReferenceRegexes (constantMap: Map<string, Set<string>>) (affectedUrlRegexes: Regex list) : Regex list =
        constantReferencesIn (fun _ -> true) constantMap affectedUrlRegexes ""

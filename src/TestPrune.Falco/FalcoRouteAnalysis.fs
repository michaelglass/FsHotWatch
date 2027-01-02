namespace TestPrune.Falco

open System.IO
open System.Text.RegularExpressions
open TestPrune
open TestPrune.AstAnalyzer
open TestPrune.EdgeEmission
open TestPrune.Ports
open TestPrune.Extensions

/// A test class selected by route matching, as returned by
/// `FalcoRouteExtension.FindAffectedTestClasses`.
type AffectedTest =
    { TestProject: string
      TestClass: string }

/// What starts a top-level declaration: a class, or a module, which may be only a
/// `module X` header line with no `=` body (the file's own top-level module).
type private DeclarationKind =
    | ClassDeclaration
    | ModuleDeclaration of hasBody: bool

/// A top-level declaration (test class or test module) in a test file, carrying
/// the text of its own span for per-declaration URL match attribution.
type private DeclarationSpan =
    {
        Name: string
        IsClass: bool
        Text: string
        /// Offset of `Text` in its file.
        Start: int
    }

/// Where a route is named inside a declaration: the 1-based line, and whether that line
/// opens an attribute (`[<InlineData("/users/1")>]`), which belongs to the definition
/// below it rather than the one above.
type private RouteMention = { Line: int; InAttribute: bool }

/// The text an edge participant stands for.
type private ParticipantScope =
    /// The text before a file's first declaration. It belongs to no declaration, so
    /// `declarations` names every one of the file's, for an index that holds no symbol of
    /// the file and can only resolve them by name.
    | FileHeader of declarations: string list
    /// One top-level declaration's span.
    | OwnDeclaration of name: string

/// Text that carries a route edge, and where in it the route is named.
type private EdgeParticipant =
    {
        Scope: ParticipantScope
        /// Repository-relative path of the declaring file, `/`-separated.
        File: string
        /// The 1-based lines the text spans, both inclusive.
        FirstLine: int
        LastLine: int
        /// Empty when the route reaches the text as a whole (a test class selected by
        /// fallback): every symbol of it carries the edge.
        Mentions: RouteMention list
    }

/// The two DIFFERENT answers a route match has to give, kept apart because
/// conflating them is a bug in one direction or the other.
///
///   1. "Which classes should I RUN as test classes?" — a fixture holds no test
///      method, so naming it runs nothing; it belongs in `TestClasses` only if
///      `isTestBearing` says it can hold a runnable test.
///   2. "Whose symbols carry this route across the HTTP boundary?" — a fixture
///      that hits the URL is exactly such a carrier. Its members are what the
///      tests in other files depend on, and core's `QueryAffectedTests` is a
///      TRANSITIVE reverse-walk that only ever reports rows joined to
///      `test_methods`. So a fixture symbol on this path can never make a
///      non-test run: it can only widen the set of real tests reached.
///
/// Answering (2) with (1)'s set drops truly-affected tests: in one measured
/// consumer `IntegrationTestFixture` authenticates via `/login/verify`, and the
/// reverse-walk through its members reaches 37 test classes / 324 test methods
/// (of 50 / 520) — every test that logs in. Answering (1) with (2)'s set
/// over-selects, returning fixtures as "test classes".
type private RouteMatch =
    {
        /// Declarations to run as test classes. Test-bearing spans only.
        TestClasses: string list
        /// Declarations whose symbols participate in the route's dependency edge.
        /// A superset of `TestClasses`: every span whose OWN text matches the
        /// route, test-bearing or not.
        EdgeParticipants: EdgeParticipant list
    }

/// Route-based integration test filtering.
/// Scans integration test source files for URL patterns that map to changed handler files.
type FalcoRouteExtension(integrationTestProject: string, integrationTestDir: string, routeStore: RouteStore) =

    // Every source file under the repo. Read afresh on every call: a daemon host keeps one
    // extension instance for its whole life, so text kept from an earlier call would describe
    // an older tree. Shared by the two additive resolvers below (Falco.UnionRoutes case→URL
    // links and plain string-route URL constants), so one call walks and reads the repo once.
    //
    // What IS kept is each file's parsed URL constants, keyed by its path and full text:
    // reusing one is indistinguishable from re-parsing the same text, and it spares a
    // whole-tree refresh from re-parsing the files that did not change.
    let constantParseCache = StringRouteConstants.ParseCache()

    let readRepoFiles (repoRoot: string) : (string * string) list =
        if Directory.Exists repoRoot then
            SafeWalk.enumerateFiles "*.fs" repoRoot
            |> Seq.choose (fun path ->
                try
                    Some(path, File.ReadAllText path)
                with _ ->
                    None)
            |> List.ofSeq
        else
            []

    // Case → URL links for Falco.UnionRoutes symbolic navigation, derived from the route DU's
    // `[<Route(Path=...)>]` attributes (empty for plain string-route repos).
    let linkMapOf (repoFiles: (string * string) list) : Map<string, Set<string>> =
        repoFiles
        |> List.filter (fun (_, text) -> text.Contains "[<Route(")
        |> UnionRouteLinks.buildLinkMap

    /// One `{param}` placeholder in a route pattern. Bound once because both readers of a
    /// route pattern strip placeholders — `carriesOnlySeparators` to see what literal text
    /// is left, `urlPatternToRegex` to swap in a match-any segment.
    let routeParamPattern = Regex(@"\{[^}]+\}")

    /// True when a route pattern carries no literal path text of its own: everything left
    /// after removing `{param}` placeholders is separators. The root route `/` and a
    /// param-only route like `/{lang}` qualify; `/users` does not.
    let carriesOnlySeparators (urlPattern: string) : bool =
        routeParamPattern.Replace(urlPattern, "") |> String.forall (fun c -> c = '/')

    let urlPatternToRegex (urlPattern: string) : Regex =
        // Replace {param} placeholders with a sentinel before escaping,
        // so we don't depend on Regex.Escape's treatment of braces
        // (which changed in .NET 9+).
        let placeholder = "__PARAM__"
        let withPlaceholders = routeParamPattern.Replace(urlPattern, placeholder)
        let escaped = Regex.Escape(withPlaceholders)
        // A path segment never spans a line break: without that bound a fragment such as
        // `"""/users/` could close its match on the next line of a multiline string.
        let pattern = escaped.Replace(placeholder, "[^/\r\n]+")

        // The opening boundary normally admits a `/` so a doubled separator still reads as a
        // path start. For a pattern with no literal text of its own that `/` pairs with the
        // pattern's OWN leading `/` to match `//` — the F# COMMENT token — and `^` lets a
        // file-opening `// license header` do the same. Such a route then matches every
        // commented line in the repo and selects the entire suite.
        //
        // Measured on a real consumer, route `/` matched 4,886 comment openers
        // (`// `, `/// `, and their bare-line forms) against 43 real URL literals, and so
        // matched 65 of its 65 integration test files. Requiring a QUOTE for these patterns
        // drops only the comment matches: every quoted literal (`"/"`, `"/?lang=en"`, `'/'`)
        // still matches, because a quote opens it.
        //
        // Scoped to text-free patterns rather than applied to every route: across that
        // consumer's other 175 route patterns the `/` alternative changed no file's outcome,
        // but losing a match is the dangerous direction, so a route with text of its own
        // keeps the broader boundary.
        let openingBoundary =
            if carriesOnlySeparators urlPattern then
                "[\"']"
            else
                "^|[\"'/]"

        // `/?` before the closing boundary tolerates a trailing slash — `/users/` matches route
        // `/users` — WITHOUT enabling parent-prefix matching: `/users/123` still does not match
        // `/users`, because after the optional slash the boundary must be end/quote/?/#/space, and
        // `1` is none of those.
        Regex($"(?:%s{openingBoundary})%s{pattern}/?(?:[\"'?#\\s]|$)", RegexOptions.Compiled)

    let classPattern =
        Regex(
            @"^type[ \t]+(?:(?:private|internal|public)[ \t]+)?(?<name>``[^`]+``|[\w']+)\s*(?:<[^>\r\n]*>\s*)?\(",
            RegexOptions.Multiline
        )

    let modulePattern =
        Regex(
            @"^module[ \t]+(?:(?:private|internal|public)[ \t]+)?(?:[\w']+\.)*(?<name>``[^`]+``|[\w']+)[ \t]*(?:(?<body>=)|\r?$)",
            RegexOptions.Multiline
        )

    let declarationName (matched: Match) = matched.Groups.["name"].Value.Trim('`')

    // Attribute blocks, scanned with STRING AWARENESS.
    //
    // This was `Regex(@"\[<(.*?)>\]")`, whose own comment conceded that a `>]`
    // inside a string argument closes the block early and accepted it as rare.
    // It is rare — but the direction is the dangerous one. Truncating
    // `[<Trait("k","v>]"); Fact>]` at the `>]` INSIDE the string leaves
    // `Trait("k","v`, so `Fact` never appears, `hasTestAttribute` returns false,
    // and the test becomes invisible to impact selection. The gate then goes
    // green having never run a test that was genuinely affected.
    //
    // Over-selection costs time; this costs a verdict. It is exactly the failure
    // the soundness work exists to prevent, so "rare" is not a reason to accept
    // it — a single instance buys a green that never ran.
    //
    // Blast radius measured before changing anything (as the ticket asked): ZERO
    // live instances in any test corpus, and TWO in a consumer's source, e.g. a
    // `Cmd` help string containing `--wait[=<minutes>]`. So this is a latent trap
    // rather than an active loss — and the pattern is demonstrably one a person
    // writes naturally, which is what makes leaving it unfixed a bet rather than
    // a judgement.
    //
    /// True when `token` occurs in `text` at index `i`.
    let startsAt (text: string) (i: int) (token: string) =
        i + token.Length <= text.Length
        && System.String.CompareOrdinal(text, i, token, 0, token.Length) = 0

    /// The index just past the string literal opening at `start` in `text`, or `None`
    /// when no string literal opens there. Handles all three F# string forms, whose
    /// escaping rules differ:
    ///   "…\"…"      regular, backslash escapes
    ///   @"…""…"      verbatim, doubled quote escapes, backslash is literal
    ///   """…"""      triple-quoted, no escapes at all
    /// An unterminated literal runs to the end of the text.
    let stringLiteralEnd (text: string) (start: int) : int option =
        let at = startsAt text

        let closeQuote verbatim bodyStart =
            let mutable i = bodyStart
            let mutable closed = false

            while i < text.Length && not closed do
                if verbatim && at i "\"\"" then
                    i <- i + 2
                elif not verbatim && text[i] = '\\' then
                    i <- i + 2
                else
                    closed <- text[i] = '"'
                    i <- i + 1

            min i text.Length

        if at start "\"\"\"" then
            match text.IndexOf("\"\"\"", start + 3, System.StringComparison.Ordinal) with
            | -1 -> Some text.Length
            | close -> Some(close + 3)
        elif at start "@\"" then
            Some(closeQuote true (start + 2))
        elif at start "\"" then
            Some(closeQuote false (start + 1))
        else
            None

    /// The index just past the character literal opening at `i`, or `None`. A `'"'` must not
    /// open a string: a stray string would swallow the attribute after it.
    let charLiteralEnd (text: string) (i: int) : int option =
        if text[i] <> '\'' then
            None
        elif startsAt text (i + 1) "\\" && startsAt text (i + 3) "'" then
            Some(i + 4)
        elif startsAt text (i + 2) "'" then
            Some(i + 3)
        else
            None

    /// A plain `"…"` string that spans a line. F# allows one, but a stray quote that
    /// reaches this far is more often a mistracked scan than a multi-line literal, and
    /// skipping it could hide a real `[<Fact>]`: over-selection is the safe direction.
    let isPlainMultilineString (text: string) (i: int) (literalEnd: int) =
        text[i] = '"'
        && not (startsAt text i "\"\"\"")
        && text.IndexOf('\n', i, literalEnd - i) >= 0

    let attributeBlocks (text: string) : string list =
        let blocks = ResizeArray<string>()
        let mutable i = 0

        while i < text.Length - 1 do
            match stringLiteralEnd text i, charLiteralEnd text i with
            | Some literalEnd, _ when not (isPlainMultilineString text i literalEnd) ->
                // An attribute-like run inside a string is text, not an attribute (AUTOMATION-179).
                i <- literalEnd
            | _, Some literalEnd -> i <- literalEnd
            | _ when text.[i] = '[' && text.[i + 1] = '<' ->
                let contentStart = i + 2
                let mutable j = contentStart
                let mutable closed = false

                while not closed && j < text.Length do
                    match stringLiteralEnd text j with
                    | Some literalEnd -> j <- literalEnd
                    | None when j + 1 < text.Length && text.[j] = '>' && text.[j + 1] = ']' ->
                        blocks.Add(text.Substring(contentStart, j - contentStart))
                        closed <- true
                        j <- j + 2
                    | None -> j <- j + 1
                // An unterminated block consumes the rest of the text; resume
                // after the opener so a stray `[<` cannot swallow the file.
                i <- if closed then j else contentStart
            | _ -> i <- i + 1

        List.ofSeq blocks

    // Textual spellings of the test attributes core's AST analysis recognises
    // (xUnit / NUnit / MSTest — see `knownTestAttributes` in AstAnalyzer),
    // matched against the CONTENTS of one `[<...>]` block. The name may open
    // the block (`[<Fact>]`) or follow a `;` inside a combined list
    // (`[<Trait(...); Fact>]`), with an optional dotted qualifier and
    // `Attribute` suffix, and is terminated by an argument list, the next
    // `;`, or the end of the block.
    //
    // The `\w*` before `Fact`/`Theory` also admits the xUnit convention of
    // SUBCLASSING `FactAttribute` (`[<SkippableFact>]`, `[<WindowsTheory>]`):
    // those declare real tests, and a span with no recognised marker is DROPPED,
    // so failing to recognise one loses tests. The alternatives are capitalised,
    // so `[<Artifact>]` does not match.
    let testAttributeNamePattern =
        Regex(
            @"(?:^|;)\s*(?:[\w.]+\.)?(?:\w*(?:Fact|Theory)|TestCaseSource|TestCase|TestMethod|DataTestMethod|Test)(?:Attribute)?\s*(?:[(;]|$)",
            RegexOptions.Compiled
        )

    // A span holds a test marker only when one of its ATTRIBUTE BLOCKS names a
    // test attribute. A module whose span carries no such block holds no
    // tests, so selecting it could never run anything — and an attribute-like
    // name in ordinary code (`let cases = [ users; TestCase(1) ]`) is not an
    // attribute and must not make a helper module count as test-bearing.
    let hasTestAttribute (text: string) : bool =
        attributeBlocks text |> List.exists testAttributeNamePattern.IsMatch

    // An `inherit BaseType(...)` clause opening a class body. Only the keyword
    // at the start of an indented line counts, so the word inside a comment or
    // a string does not.
    let inheritPattern = Regex(@"^[ \t]+inherit[ \t]+\S", RegexOptions.Multiline)

    /// A declaration is selectable only when its OWN span shows evidence that it
    /// can contribute a runnable test: a test attribute, or — classes only — an
    /// `inherit` clause, because xUnit also runs the test methods a BASE class
    /// declares (`type PostgresContractTests() = inherit ContractTests(pg)` has
    /// no marker of its own yet runs the base's facts).
    ///
    /// A class with neither is positively identifiable as a non-test
    /// declaration: a fixture (`type IntegrationTestFixture()`), a collection
    /// marker (`[<CollectionDefinition(..)>] type FooCollection() = class end`),
    /// or a plain helper (`type TestServer(..)`, `type BrowserErrorTracker()`).
    /// Naming one as an affected "test class" filters to zero tests. Merely
    /// implementing `IClassFixture`/`ICollectionFixture` is not evidence either:
    /// that wires a fixture in, it does not declare a test.
    ///
    /// This governs RUN SELECTION only. A fixture excluded here still
    /// participates in the route's dependency edges — see `RouteMatch`, and do
    /// not reuse this predicate on that path.
    let isTestBearing (span: DeclarationSpan) : bool =
        hasTestAttribute span.Text
        || (span.IsClass && inheritPattern.IsMatch(span.Text))

    // Selection is per-declaration, not per-file: a URL match is attributed to the
    // top-level declaration whose textual span contains it. A declaration starts at a
    // `classPattern`/`modulePattern` match (both anchor at column 0) and runs to the
    // next such match or EOF. Match each span's OWN text, never global match positions
    // — a `{param}` wildcard is greedy, so a whole-file scan can swallow the text
    // between two URL occurrences and hide the second declaration's match.
    //
    // When the file matches anywhere OUTSIDE the selectable spans (header, helper module
    // or fixture, top-level lets) we cannot tell which tests reach the route through that
    // shared text — a helper constant may feed test classes that never mention the URL —
    // so every selectable declaration in the file is selected: over-selection wastes time,
    // under-selection silently skips affected tests. A file whose ONLY declarations are
    // non-selectable therefore contributes no TEST CLASS, though it can still contribute
    // EDGE PARTICIPANTS — see `RouteMatch`.
    /// Where the attribute lines directly above the declaration at `start` begin, or `start`
    /// when there are none. An attribute above a declaration belongs to it, not to the
    /// declaration before it: a route named there must select the type it decorates
    /// (AUTOMATION-179).
    let leadingAttributeStart (content: string) (start: int) : int =
        let rec walk (lineStart: int) =
            if lineStart = 0 then
                lineStart
            else
                let previousEnd = lineStart - 1

                let previousStart =
                    match content.LastIndexOf('\n', max 0 (previousEnd - 1)) with
                    | -1 -> 0
                    | newline -> newline + 1

                let line = content.Substring(previousStart, previousEnd - previousStart).Trim()

                if line.StartsWith("[<") || line.EndsWith(")>]") then
                    walk previousStart
                else
                    lineStart

        walk start

    let matchDeclarationsInFiles
        (repoRoot: string)
        (testFiles: (string * string) list)
        (regexes: Regex list)
        : RouteMatch =
        let perFile =
            testFiles
            |> List.map (fun (path, content) ->
                if regexes |> List.exists (fun regex -> regex.IsMatch(content)) |> not then
                    [], []
                else
                    let declarations =
                        let candidates =
                            [ for matched in classPattern.Matches(content) ->
                                  matched.Index, declarationName matched, ClassDeclaration
                              for matched in modulePattern.Matches(content) ->
                                  matched.Index,
                                  declarationName matched,
                                  ModuleDeclaration(hasBody = matched.Groups.["body"].Success) ]
                            |> List.sortBy (fun (start, _, _) -> start)

                        match candidates with
                        | (start, _, ModuleDeclaration(hasBody = false)) :: (nextStart, _, _) :: _ when
                            content.Substring(start, nextStart - start) |> hasTestAttribute |> not
                            ->
                            List.tail candidates
                        | _ -> candidates
                        |> List.map (fun (start, name, kind) ->
                            leadingAttributeStart content start, name, (kind = ClassDeclaration))

                    let spans =
                        declarations
                        |> List.mapi (fun i (start, name, isClass) ->
                            let finish =
                                match declarations |> List.tryItem (i + 1) with
                                | Some(nextStart, _, _) -> nextStart
                                | None -> content.Length

                            { Name = name
                              IsClass = isClass
                              Text = content.Substring(start, finish - start)
                              Start = start })

                    let matchesText (text: string) =
                        regexes |> List.exists (fun regex -> regex.IsMatch(text))

                    let selectable, nonSelectable = spans |> List.partition isTestBearing

                    let directlyMatched = selectable |> List.filter (fun span -> matchesText span.Text)

                    // The text outside every selectable span: the header before the
                    // first declaration plus each non-selectable span. Each piece is
                    // matched on its own, like the spans above.
                    let headerText =
                        match declarations with
                        | (firstStart, _, _) :: _ -> content.Substring(0, firstStart)
                        | [] -> content

                    let matchesOutsideSelectable =
                        headerText :: (nonSelectable |> List.map (fun span -> span.Text))
                        |> List.exists matchesText

                    let testClasses =
                        if matchesOutsideSelectable then
                            selectable
                        else
                            directlyMatched

                    let file = Path.GetRelativePath(repoRoot, path).Replace('\\', '/')
                    let lines = content.Split('\n')

                    let lineStarts =
                        [| yield 0
                           for i in 0 .. content.Length - 1 do
                               if content[i] = '\n' then
                                   yield i + 1 |]

                    // 1-based line of `offset`: the number of line starts at or before it.
                    let lineOf (offset: int) =
                        match System.Array.BinarySearch(lineStarts, offset) with
                        | found when found >= 0 -> found + 1
                        | insertion -> ~~~insertion

                    // Where the route is named in `text`, which starts at `start` in the file.
                    let mentionsIn (start: int) (text: string) =
                        regexes
                        |> List.collect (fun regex ->
                            [ for matched in regex.Matches(text) ->
                                  let line = lineOf (start + matched.Index)

                                  { Line = line
                                    InAttribute = lines[line - 1].TrimStart().StartsWith("[<") } ])
                        |> List.distinct

                    let participant scope (start: int) (text: string) mentions =
                        { Scope = scope
                          File = file
                          FirstLine = lineOf start
                          LastLine = lineOf (start + max 0 (text.Length - 1))
                          Mentions = mentions }

                    // Every span holding the route URL carries the route across the HTTP
                    // boundary, whether or not it can run a test: a fixture that calls the
                    // endpoint is precisely the symbol the tests in other files depend on.
                    // So does the file HEADER, which belongs to no declaration. Each is
                    // attributed by where it names the route (see `AnalyzeEdges`), exactly
                    // like a declaration: a header binding is a symbol like any other, and the
                    // tests that reach the route through it depend on it.
                    //
                    // This path has no narrower "selectable" subset, so the run path's
                    // fallback does not widen the carriers. A class the run path picked up
                    // only through that fallback names no route itself; it carries the edge
                    // whole, over its own symbols.
                    let headerCarrier =
                        if matchesText headerText then
                            [ participant (FileHeader(spans |> List.map _.Name)) 0 headerText (mentionsIn 0 headerText) ]
                        else
                            []

                    let spanCarriers =
                        spans
                        |> List.filter (fun span -> matchesText span.Text)
                        |> List.map (fun span ->
                            participant
                                (OwnDeclaration span.Name)
                                span.Start
                                span.Text
                                (mentionsIn span.Start span.Text))

                    let fallbackClasses =
                        testClasses
                        |> List.filter (fun span -> not (matchesText span.Text))
                        |> List.map (fun span -> participant (OwnDeclaration span.Name) span.Start span.Text [])

                    testClasses |> List.map (fun span -> span.Name), headerCarrier @ spanCarriers @ fallbackClasses)

        { TestClasses = perFile |> List.collect fst |> List.distinct
          EdgeParticipants = perFile |> List.collect snd |> List.distinct }

    /// `text` with every comment blanked to spaces. Line breaks stay, so offsets and line
    /// structure are unchanged. String and character literals are kept whole, including
    /// triple-quoted ones: a test may send a request body that names a route.
    let withoutComments (text: string) : string =
        let chars = text.ToCharArray()

        let at = startsAt text

        // Index just past the `*)` closing a block comment whose body starts at `start`.
        // F# block comments nest.
        let closeBlockComment start =
            let mutable i = start
            let mutable depth = 1

            while i < text.Length && depth > 0 do
                if at i "(*" then
                    depth <- depth + 1
                    i <- i + 2
                elif at i "*)" then
                    depth <- depth - 1
                    i <- i + 2
                else
                    i <- i + 1

            min i text.Length

        let blank start finish =
            for j in start .. finish - 1 do
                if chars[j] <> '\n' && chars[j] <> '\r' then
                    chars[j] <- ' '

        let mutable i = 0

        while i < text.Length do
            match stringLiteralEnd text i with
            | Some literalEnd -> i <- literalEnd
            | None ->
                match charLiteralEnd text i with
                | Some literalEnd -> i <- literalEnd
                | None ->
                    // `(*)` is the multiplication operator, not a comment.
                    if at i "(*)" then
                        i <- i + 3
                    elif at i "(*" then
                        let finish = closeBlockComment (i + 2)
                        blank i finish
                        i <- finish
                    elif at i "//" then
                        let finish =
                            match text.IndexOf('\n', i) with
                            | -1 -> text.Length
                            | newline -> newline

                        blank i finish
                        i <- finish
                    else
                        i <- i + 1

        System.String chars

    /// Every integration test source file, with its comments blanked (see `withoutComments`):
    /// a route named only in a comment is documentation, not a request the test makes.
    let readTestFiles (repoRoot: string) : (string * string) list =
        let testDir = Path.Combine(repoRoot, integrationTestDir)

        if not (Directory.Exists(testDir)) then
            []
        else
            // SafeWalk, never AllDirectories: the latter follows directory
            // symlinks, and tests/*/bin holds Playwright's Nix-store browser
            // symlinks — walking those reaches /nix/store's self-loop symlinks
            // and never terminates (the 2026-07-13 wedge: fshw check hung 8h36m
            // here, silently, without ever launching a test). SafeWalk also
            // prunes bin/ and obj/ during traversal rather than filtering them
            // out afterwards, so their subtrees are never entered at all.
            SafeWalk.enumerateFiles "*.fs" testDir
            |> Seq.map (fun path -> path, File.ReadAllText path |> withoutComments)
            |> List.ofSeq

    /// Find affected test classes using route-based matching.
    ///
    /// This is the RUN-SELECTION question, so it reads `RouteMatch.TestClasses` and
    /// nothing else: every name returned here becomes a test filter, and a fixture would
    /// filter to zero tests. `AnalyzeEdges` deliberately reads the OTHER field — read
    /// `RouteMatch` before merging the two call sites back together.
    member _.FindAffectedTestClasses(changedFiles: string list, repoRoot: string) : AffectedTest list =
        let handlerSourceFiles = routeStore.GetAllHandlerSourceFiles()

        let affectedUrlPatterns =
            changedFiles
            |> List.collect (fun file ->
                if handlerSourceFiles |> Set.contains file then
                    routeStore.GetUrlPatternsForSourceFile(file)
                else
                    [])
            |> List.distinct

        if affectedUrlPatterns.IsEmpty then
            []
        else
            let urlRegexes = affectedUrlPatterns |> List.map urlPatternToRegex
            let affectedUrls = Set.ofList affectedUrlPatterns

            // A test may navigate the affected route SYMBOLICALLY (`Route.link (Route.Admin(_,
            // AdminPages.Settings))`) with no URL literal in its span. These regexes match a
            // qualified reference to any route case whose composed URL is affected, and join the
            // URL regexes so the symbolic-nav test's class is attributed exactly like a literal
            // match. Empty for string-route repos — no behaviour change there.
            let repoFiles = readRepoFiles repoRoot

            let leafRegexes =
                UnionRouteLinks.leafReferenceRegexes (linkMapOf repoFiles) affectedUrls

            // A test may also navigate via a NAMED URL CONSTANT (`navigateTo Routes.settingsUrl`)
            // whose literal lives in another file. These regexes match a reference to any constant
            // whose literal value is an affected route URL, attributed exactly like a literal match.
            let constantRegexes =
                let constantMap =
                    StringRouteConstants.buildConstantMapFrom (constantParseCache.Sources repoFiles) affectedUrls

                StringRouteConstants.constantReferenceRegexes constantMap urlRegexes

            let testFiles = readTestFiles repoRoot

            (matchDeclarationsInFiles repoRoot testFiles (urlRegexes @ leafRegexes @ constantRegexes)).TestClasses
            |> List.map (fun cls ->
                { TestProject = integrationTestProject
                  TestClass = cls })

    interface ITestPruneExtension with
        member _.Name = "Falco Routes"

        /// Edges for EVERY route in the route table, derived from the tree as it stands: the
        /// host replaces this extension's stored edges with the answer, so a route missing
        /// here loses its edges. Nothing about which files changed enters into it.
        member _.AnalyzeEdges (symbolStore: SymbolStore) (repoRoot: string) =
            // One edge computation per distinct (URL, handler) pair: routes differing only
            // by HTTP method share their tests and their handler, hence their edges. Sorted
            // so the answer's order does not depend on the route table's row order.
            let routes =
                routeStore.GetAll()
                |> List.map (fun entry -> entry.UrlPattern, entry.HandlerSourceFile, entry.HandlerFunction)
                |> List.distinct
                |> List.sort

            if routes.IsEmpty then
                []
            else
                let testFiles = readTestFiles repoRoot
                let repoFiles = readRepoFiles repoRoot
                let linkMap = linkMapOf repoFiles
                let constantSources = constantParseCache.Sources repoFiles
                let allSymbols = symbolStore.GetAllSymbols() |> List.filter (isModuleScope >> not)

                // A declaration's name as a whole dotted segment of a symbol's full name. A
                // generic class's segment carries its arity (`UsersTests`1`). Memoised: a
                // declaration carrying several routes is resolved once per call.
                let segmentPatterns = System.Collections.Generic.Dictionary<string, Regex>()

                let namesDeclaration (declaration: string) (symbol: SymbolInfo) =
                    let segment =
                        match segmentPatterns.TryGetValue declaration with
                        | true, pattern -> pattern
                        | false, _ ->
                            let pattern = Regex($@"\.%s{Regex.Escape declaration}(?:`\d+)?(?:\.|$)")
                            segmentPatterns[declaration] <- pattern
                            pattern

                    segment.IsMatch symbol.FullName

                let fileSymbols = System.Collections.Generic.Dictionary<string, SymbolInfo list>()

                let symbolsInFile (file: string) =
                    match fileSymbols.TryGetValue file with
                    | true, symbols -> symbols
                    | false, _ ->
                        let symbols =
                            symbolStore.GetSymbolsInFile file |> List.filter (isModuleScope >> not)

                        fileSymbols[file] <- symbols
                        symbols

                // The symbols `participant`'s text can hold. Text is only ever inside a
                // definition in its own file, so they are that file's symbols: the whole file
                // for its header, and for a declaration the ones defined within its span.
                // Never resolved by name across the index: a test class named like its file
                // module (`module X` … `type X(…)`) would take every symbol of the module, and
                // a module abbreviation (`module Q = App.Q`) the production module it names.
                // Only an index holding no symbol of the file falls back to names.
                let ownSymbols (participant: EdgeParticipant) =
                    let inFile = symbolsInFile participant.File

                    match participant.Scope with
                    | FileHeader declarations when inFile.IsEmpty ->
                        declarations
                        |> List.collect (fun declaration -> allSymbols |> List.filter (namesDeclaration declaration))
                    | OwnDeclaration declaration when inFile.IsEmpty ->
                        allSymbols |> List.filter (namesDeclaration declaration)
                    | FileHeader _ -> inFile
                    | OwnDeclaration declaration ->
                        let inSpan =
                            inFile
                            |> List.filter (fun symbol ->
                                participant.FirstLine <= symbol.LineStart
                                && symbol.LineStart <= participant.LastLine)

                        let named = inFile |> List.filter (namesDeclaration declaration)

                        // Both, when the span and the name agree; otherwise whichever the
                        // index can answer, and the whole file when it can answer neither.
                        match named |> List.filter (fun symbol -> List.contains symbol inSpan) with
                        | [] when not inSpan.IsEmpty -> inSpan
                        | [] when not named.IsEmpty -> named
                        | [] -> inFile
                        | both -> both

                // The index names a class's `let` bindings only where they are used: extern
                // symbols under the class's name, with no definition site in any file. They
                // belong to the type that declares them, so they carry what it carries.
                let externs =
                    allSymbols |> List.filter (fun symbol -> symbol.SourceFile = ExternSourceFile)

                let externMembers = System.Collections.Generic.Dictionary<string, SymbolInfo list>()

                let withExternMembers (symbols: SymbolInfo list) =
                    let under (holder: SymbolInfo) =
                        match holder.Kind with
                        | Type
                        | Module ->
                            match externMembers.TryGetValue holder.FullName with
                            | true, members -> members
                            | false, _ ->
                                let prefix = holder.FullName + "."

                                let members =
                                    externs |> List.filter (fun symbol -> symbol.FullName.StartsWith prefix)

                                externMembers[holder.FullName] <- members
                                members
                        | _ -> []

                    symbols @ List.collect under symbols |> List.distinct

                // The symbols of `participant` that hold its mentions of the route. Symbols
                // carry only the line of their definition, so a mention belongs to the
                // nearest definition at or above it, and an attribute line also to the
                // definition below it. A type or module found that way holds bindings the
                // index does not name (a class's `let`s), so all of its members carry the
                // edge. Wherever the index cannot place a mention, all of the participant's
                // own symbols carry it.
                let participantSymbols (participant: EdgeParticipant) =
                    let declaration = ownSymbols participant

                    let located =
                        declaration |> List.filter (fun symbol -> symbol.SourceFile = participant.File)

                    let nearest (candidates: SymbolInfo list) (pick: SymbolInfo list -> int) =
                        match candidates with
                        | [] -> []
                        | _ ->
                            let line = pick candidates
                            candidates |> List.filter (fun symbol -> symbol.LineStart = line)

                    let membersOf (holder: SymbolInfo) =
                        match holder.Kind with
                        | Type
                        | Module ->
                            declaration
                            |> List.filter (fun symbol ->
                                symbol = holder || symbol.FullName.StartsWith(holder.FullName + "."))
                            |> withExternMembers
                        | _ -> [ holder ]

                    let holders (mention: RouteMention) =
                        let above =
                            nearest
                                (located |> List.filter (fun symbol -> symbol.LineStart <= mention.Line))
                                (List.map _.LineStart >> List.max)

                        let below =
                            if mention.InAttribute then
                                nearest
                                    (located |> List.filter (fun symbol -> symbol.LineStart > mention.Line))
                                    (List.map _.LineStart >> List.min)
                            else
                                []

                        match above @ below with
                        | [] -> withExternMembers declaration
                        | found -> found |> List.collect membersOf

                    if participant.Mentions.IsEmpty || located.IsEmpty then
                        withExternMembers declaration
                    else
                        participant.Mentions |> List.collect holders |> List.distinct

                // Edges for one route. Tests are matched by THIS route's URL only (per-route
                // regex), so an unrelated route in the same handler file contributes no
                // edges — and each route's tests are scoped to the handler function serving
                // it, via core's shared edge-emission helper. A seed that cannot name the
                // function, or names one that no longer resolves, falls back to the whole
                // handler file's symbols; dropping the route's tests would under-select.
                //
                // This is the EDGE question, so it reads `RouteMatch.EdgeParticipants`, NOT
                // `TestClasses` — see `RouteMatch`.
                let edgesForRoute (urlPattern: string, handlerFile: string, handlerFunction: string option) =
                    let regex = urlPatternToRegex urlPattern
                    let affectedUrls = Set.singleton urlPattern

                    // Symbolic navigation to THIS route (see the run-selection path): a fixture or
                    // test that reaches the route via `Route.link (…)` or a named URL constant
                    // carries the route's edge too.
                    let leafRegexes = UnionRouteLinks.leafReferenceRegexes linkMap affectedUrls

                    let constantRegexes =
                        let constantMap =
                            StringRouteConstants.buildConstantMapFrom constantSources affectedUrls

                        StringRouteConstants.constantReferenceRegexes constantMap [ regex ]

                    let participants =
                        (matchDeclarationsInFiles repoRoot testFiles (regex :: (leafRegexes @ constantRegexes)))
                            .EdgeParticipants

                    let routeTestMethods =
                        participants |> List.collect participantSymbols |> List.distinct

                    let target =
                        match handlerFunction with
                        | Some name -> NamedSymbol name
                        | None -> UnnamedSymbol

                    edgesTo "falco" SharedState (symbolsInFile handlerFile) target routeTestMethods

                routes |> List.collect edgesForRoute |> List.distinct

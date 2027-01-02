/// The URLs a route pattern accepts, as a regex over the text that names them.
module internal TestPrune.Falco.RouteUrl

open System.Text.RegularExpressions

/// One `{param}` placeholder in a route pattern.
let private parameter = Regex(@"\{[^}]+\}")

/// A `/` between segments, and not one inside a placeholder's constraint.
let private segmentSeparator = Regex(@"/(?![^{}]*\})")

/// One `/`-separated part of a route pattern, as the regex its text compiles to.
type private Segment =
    | Required of string
    /// An optional parameter (`{id?}`) or one with a default (`{id=1}`): at the end of a
    /// route, a URL may leave it out.
    | Omittable of string

/// True when a route pattern carries no literal path text of its own: everything left
/// after removing `{param}` placeholders is separators. The root route `/` and a
/// param-only route like `/{lang}` qualify; `/users` does not.
let private carriesOnlySeparators (urlPattern: string) : bool =
    parameter.Replace(urlPattern, "") |> String.forall (fun c -> c = '/')

// A path segment never spans a line break: without that bound a fragment such as
// `"""/users/` could close its match on the next line of a multiline string.
let private oneSegment = "[^/\r\n]+"

/// What a catch-all takes: any number of segments, up to the end of the URL's path.
let private anySegments = "[^\"'?#\\s]*"

let private segmentOf (text: string) : Segment =
    let isOneParameter = parameter.Match(text).Length = text.Length && text <> ""

    if isOneParameter && text.StartsWith "{*" then
        Omittable anySegments
    elif isOneParameter && (text.EndsWith "?}" || text.Contains '=') then
        Omittable oneSegment
    else
        parameter.Split text
        |> Array.map Regex.Escape
        |> String.concat oneSegment
        |> Required

/// The regex of the segments after the first, each with the `/` before it. A segment may be
/// left out only when everything after it may be too.
let rec private following (segments: Segment list) : string =
    match segments with
    | [] -> ""
    | Required text :: rest -> $"/%s{text}%s{following rest}"
    | Omittable text :: rest ->
        let tail = $"/%s{text}%s{following rest}"

        if rest |> List.forall _.IsOmittable then
            $"(?:%s{tail})?"
        else
            tail

/// A regex matching where a text names a URL that `urlPattern` accepts. Like the router it
/// ignores case, and the URL may be absolute, whatever its host.
let toRegex (urlPattern: string) : Regex =
    // A split always has a first part.
    let segments =
        segmentSeparator.Split urlPattern |> Array.map segmentOf |> List.ofArray

    let rest = List.tail segments

    let path =
        match List.head segments, rest with
        // `/{lang?}`: the whole path may be left out, but never its opening slash, or an empty
        // string would name the route.
        | Required "", Omittable first :: others when others |> List.forall _.IsOmittable ->
            $"/(?:%s{first}%s{following others})?"
        // A pattern written without its opening slash starts with a segment of its own.
        | (Required first | Omittable first), _ -> first + following rest

    let host = "://[^/\"'?#\\s]+"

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
            $"[\"'](?:[a-z][a-z0-9+.-]*%s{host})?"
        else
            $"^|[\"'/]|%s{host}"

    // `/?` before the closing boundary tolerates a trailing slash — `/users/` matches route
    // `/users` — WITHOUT enabling parent-prefix matching: `/users/123` still does not match
    // `/users`, because after the optional slash the boundary must be end/quote/?/#/space, and
    // `1` is none of those.
    Regex(
        $"(?:%s{openingBoundary})%s{path}/?(?:[\"'?#\\s]|$)",
        RegexOptions.Compiled
        ||| RegexOptions.IgnoreCase
        ||| RegexOptions.CultureInvariant
    )

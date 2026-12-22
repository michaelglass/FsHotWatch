namespace TestPrune

open System

/// Declares an explicit dependency from the annotated symbol to the given type.
///
/// Use this to tell TestPrune about edges it can't infer from the static graph:
/// reflection, DI registration by type, runtime plug-in loading, or any other
/// cross-cutting reference. The annotated symbol will be treated as depending on
/// the given type for impact analysis — editing the type (or anything the type
/// aggregates via Layer 1) invalidates tests downstream of the annotated symbol.
///
/// Implementation note: TestPrune captures this edge through the same mechanism
/// that handles `typeof&lt;T&gt;` in any attribute argument — FCS emits a symbol use
/// for T at the typeof site, and the main dependency pass turns it into an edge
/// from the annotated symbol to T. So this attribute is a plain marker with no
/// runtime behavior and no special-case handling in the analyzer.
///
/// Example:
///   [&lt;TestPrune.DependsOn(typeof&lt;MyReflectionTarget&gt;)&gt;]
///   let registerHandlers () = ...
[<AttributeUsage(AttributeTargets.Method
                 ||| AttributeTargets.Property
                 ||| AttributeTargets.Class
                 ||| AttributeTargets.Struct
                 ||| AttributeTargets.Interface,
                 AllowMultiple = true,
                 Inherited = false)>]
type DependsOnAttribute(target: Type) =
    inherit Attribute()
    member _.Target = target

/// Declares that the annotated symbol depends on the contents of a specific file.
/// When the given repo-relative path appears in a change set, the annotated symbol is
/// treated as changed for impact analysis, pulling its downstream tests.
///
/// Use for snapshot/golden files, config files, SQL migrations, test data, schema
/// definitions, or any other non-F# input that drives the symbol's observable behavior.
///
/// The path is repo-relative (same normalization TestPrune applies to source files) and
/// matched exactly. For patterns, use `DependsOnGlobAttribute`.
///
/// Who honours it:
///   - the `test-prune` CLI matches it against every path of the diff;
///   - the fshw daemon watches the file, wherever in the repository it lives, puts it in the
///     hash a verdict is bound to, and runs the declaring tests when it changes. An edit to
///     declared files alone runs only those tests.
///
/// For the daemon, give the path as a string literal, a `[&lt;Literal&gt;]` value, or a `+` of
/// those. It reads the declaration from the source text, and warns when it starts about one it
/// cannot read.
///
/// Matched by attribute NAME, so referencing this package is a convenience rather than a
/// requirement — see `CompositionRootAttribute` for the full explanation and the
/// declare-it-yourself form.
///
/// Example:
///   [&lt;TestPrune.DependsOnFile("tests/snapshots/api.snap.json")&gt;]
///   let ``api snapshot`` () = ...
[<AttributeUsage(AttributeTargets.Method
                 ||| AttributeTargets.Property
                 ||| AttributeTargets.Class
                 ||| AttributeTargets.Struct
                 ||| AttributeTargets.Interface,
                 AllowMultiple = true,
                 Inherited = false)>]
type DependsOnFileAttribute(path: string) =
    inherit Attribute()
    member _.Path = path

/// Declares that the annotated symbol depends on any file matching the given glob pattern.
/// When any file in the change set matches, the annotated symbol is treated as changed.
///
/// Pattern dialect (deliberately small):
///   - `*` matches any sequence of characters except `/` (stays within one segment)
///   - `**` matches any number of path segments (including zero)
///   - `?` matches any single character except `/`
/// All other characters are literal. No negation, character classes, or brace
/// expansion. Paths are repo-relative forward-slash strings and case-sensitive.
///
/// The `test-prune` CLI and the fshw daemon honour it as they do `DependsOnFileAttribute`.
/// In the daemon a wildcard does not reach into `bin/`, `obj/`, tooling directories or
/// gitignored files, which builds rewrite: declare such a file by its path instead.
///
/// Matched by attribute NAME, so referencing this package is a convenience rather than a
/// requirement — see `CompositionRootAttribute` for the full explanation and the
/// declare-it-yourself form.
///
/// Example:
///   [&lt;TestPrune.DependsOnGlob("tests/fixtures/**/*.yaml")&gt;]
///   type FixtureDrivenTests() = ...
[<AttributeUsage(AttributeTargets.Method
                 ||| AttributeTargets.Property
                 ||| AttributeTargets.Class
                 ||| AttributeTargets.Struct
                 ||| AttributeTargets.Interface,
                 AllowMultiple = true,
                 Inherited = false)>]
type DependsOnGlobAttribute(pattern: string) =
    inherit Attribute()
    member _.Pattern = pattern

/// Declares the annotated symbol an APPLICATION COMPOSITION ROOT: a symbol that
/// names the whole application rather than using any part of it.
///
/// The archetype is a routing table — `let handler route = match route with
/// | Home -> Handlers.home | Admin -> Handlers.admin | ...` — which references
/// every handler in the codebase for the sole purpose of wiring them up. DI
/// container registration and a top-level `composeApp` are the same shape.
///
/// Why TestPrune needs to be told. Such a symbol is a genuine dependency edge, so
/// the reverse-walk is right to traverse it, and that is exactly the problem: an
/// integration-test fixture that boots the app depends on the composition root,
/// so EVERY handler transitively reaches EVERY fixture-using test. One edited
/// handler selects the whole suite. The edge is true; the relevance it implies is
/// not. Nothing in the graph distinguishes "wires X up" from "calls X", so the
/// application author has to say which symbol is the wiring.
///
/// SEMANTICS — read both halves, they are not symmetric:
///
///   * Relevance does not propagate THROUGH the annotated symbol. When the walk
///     REACHES it from something it aggregates, the symbol is still reported
///     affected, but the walk stops there: tests reached only by continuing past
///     it are not selected on that basis.
///   * Relevance does propagate FROM a change TO it. When the annotated symbol is
///     itself in the change set, the walk proceeds normally and reaches
///     everything downstream. "The app is wired up differently now" is precisely
///     what host-booting tests verify, and they must run.
///
/// SAFETY. This narrows selection, so it is the direction that can silently skip
/// a failing test. It is opt-in and applies to nothing else: an un-annotated
/// codebase selects exactly what it selected before. Annotate ONLY a symbol whose
/// references are pure composition — if callers depend on what it COMPUTES rather
/// than on which parts it wires together, annotating it will drop real tests.
/// Before annotating, make sure the coupling it carries is covered another way
/// (TestPrune.Falco's route→test edges are the worked example: they attribute
/// each route to its own tests directly, so the composition edge is redundant).
///
/// A fail-safe bounds the damage: a marker may NARROW a test project's selection,
/// never empty it, so a change that would otherwise select nothing at all in a
/// project gets that project's full unbarriered selection back. Two limits are
/// worth knowing. Its granularity is YOUR test-project layout — a suite with one
/// test project effectively gets "never select nothing" rather than a per-project
/// bound. And it does not fire when a project keeps SOME tests, so a route with one
/// test that names its URL and another that only clicks through the UI still drops
/// the second. Do not mark a composition root in a repo whose browser tests
/// navigate by UI interaction.
///
/// TestPrune matches this attribute BY NAME, exactly as it does `DependsOnFile`.
/// Referencing this package is the convenient way to get it, not the only one — a
/// codebase that would rather not take the dependency in production code can
/// declare its own three-line equivalent and TestPrune will honour it:
///
///   type CompositionRootAttribute() =
///       inherit System.Attribute()
///
/// Example:
///   [&lt;TestPrune.CompositionRoot&gt;]
///   let endpointsFor (route: Route) : HttpHandler = ...
[<AttributeUsage(AttributeTargets.Method
                 ||| AttributeTargets.Property
                 ||| AttributeTargets.Class
                 ||| AttributeTargets.Struct
                 ||| AttributeTargets.Interface,
                 AllowMultiple = false,
                 Inherited = false)>]
type CompositionRootAttribute() =
    inherit Attribute()

/// Registers the annotated handler under a string NAME on a dispatch CHANNEL, for
/// `TestPrune.NamedDispatch`. A test that reaches the handler only by dispatching that
/// name — `POST /admin/jobs/run/Purge`, a queue topic, a command verb — gets an edge to
/// it, matched through the channel's `DispatchTemplate`.
///
/// Put it on the function that does the work, never on the registry that dispatches to
/// it: a registry marked `CompositionRoot` stops the walk, so an edge into it selects
/// nothing that changed behind it.
///
/// Matched by attribute NAME, like `CompositionRoot`; a consumer may declare its own
/// two-line equivalent instead of referencing this package.
///
/// Example:
///   [&lt;TestPrune.DispatchedAs("job", "Purge")&gt;]
///   let runPurge (config: Config) = ...
[<AttributeUsage(AttributeTargets.Method ||| AttributeTargets.Property, AllowMultiple = true, Inherited = false)>]
type DispatchedAsAttribute(channel: string, name: string) =
    inherit Attribute()
    member _.Channel = channel
    member _.Name = name

/// Declares the textual shape a dispatch on CHANNEL takes at a call site, for
/// `TestPrune.NamedDispatch`. `{name}` marks where the registered name appears and is
/// required; any other `{placeholder}` matches one path-like segment. Conventionally
/// placed on the registry.
///
/// Matched by attribute NAME; a consumer may declare its own equivalent.
///
/// Example:
///   [&lt;TestPrune.DispatchTemplate("job", "/admin/jobs/{action}/{name}")&gt;]
///   let run (job: JobName) = ...
[<AttributeUsage(AttributeTargets.Method
                 ||| AttributeTargets.Property
                 ||| AttributeTargets.Class
                 ||| AttributeTargets.Struct
                 ||| AttributeTargets.Interface,
                 AllowMultiple = true,
                 Inherited = false)>]
type DispatchTemplateAttribute(channel: string, template: string) =
    inherit Attribute()
    member _.Channel = channel
    member _.Template = template

# Changelog — TestPrune.Falco

## Unreleased

- fix: the scope symbols TestPrune.Core now gives each module are left out when a route mention is placed by line
  (AUTOMATION-1572).
- fix: a route named on any line of a multi-line attribute list gives its edge to the member or type the list decorates.
  Only a line starting with `[<` counted, so the edge went to the previous member alone (AUTOMATION-1590).
- fix: a test gets its route's edge when it names the URL as an absolute URL, in another case, under a catch-all
  (`/files/{**path}`) or without a trailing optional segment (`/users` for `/users/{id?}` or `/users/{id=1}`)
  (AUTOMATION-1590). Selections can get wider: an absolute URL matches whatever its host.
- fix: a URL constant counts whenever its value matches the route. Its file was skipped unless it held the route pattern
  word for word, so `"/users/1"` was never found for `/users/{id}` (AUTOMATION-1590). The bare name of such a filled-in
  constant counts only in a file that opens or declares its module.
- fix: a source file that exists but cannot be read fails the refresh, which keeps the stored edges. It read as a file
  without constants, and the edges it gives were deleted (AUTOMATION-1590).

## 4.1.0 - 2026-12-28

- perf: a restart's first refresh parses only the files that can declare a URL constant (AUTOMATION-1964, FSHW-206). It
  parsed every file with a `"/` anywhere in it: on a 3,955-file repository 909 files, of which 75 declare one. A file is
  now parsed only when a literal that can start with `/` follows a binding's `=`.
  `StringRouteConstants.ParseCache.Parses` counts the files parsed.
- fix: a URL constant whose literal opens with a line continuation (`"\` and the URL on the next line) is resolved. Its
  file has no `"/`, so it was never parsed, and a test reaching the route through that constant got no edge (FSHW-206).

## 4.0.8 - 2026-12-25

- build: restore, build and test on our own FCS 43.14.200-mg.4, which disposes the MD5 it creates for each hash
  (FSHW-140, FSHW-178)

## 4.0.7 - 2026-12-19

- build: restore, build and test on our own FCS 43.14.200-mg.2 (FSHW-61)


## 4.0.6 - 2026-11-11

- fix: a route named in an attribute above a top-level declaration belongs to that declaration, not the one before it
  (AUTOMATION-179). Declaration spans now begin at the attribute lines directly above `^type` / `^module`, so the type it
  decorates is the one selected and carries the edge.
- fix: attribute-like text inside a string literal or after a character literal no longer makes a helper test-bearing
  (AUTOMATION-179), and a quote character cannot open a string that hides a real test attribute.

## 4.0.5 - 2026-11-02

- refactor: `AnalyzeEdges` memoises each file's symbols once (a handler file and a test file
  shared one store read only when they were looked up through the same cache), a
  declaration candidate carries its kind (`ClassDeclaration | ModuleDeclaration of hasBody`)
  instead of two bools of which one meant nothing for classes, and the file header is
  attributed from its text and offset rather than through a nameless placeholder span. No
  edge or selection change.
- chore: FSharpLint findings fixed now that this package is linted again (AUTOMATION-1409). No
  behaviour or API change.
- fix: a route edge starts only at symbols defined in the file that names the route.
  A declaration used to be resolved by NAME across the whole index, so a test class named
  like its file module (`module X` … `type X(…)`) took every helper and union case of the
  module, and a module abbreviation (`module Q = App.Q`) took the production module it
  names, in another project. It now resolves to the file's own symbols within the
  declaration's span. A route named in the file header is placed at the binding that names
  it, like any other mention, rather than making every declaration of the file a carrier
  whole. Only an index holding no symbol of the file still resolves by name.
- build: the package's source and project links point at github.com/michaelglass/FsHotWatch, where
  TestPrune now lives with its history (AUTOMATION-1367). No code change.

## 4.0.4 - 2026-10-29

- Finish: AUTOMATION-1362 step 8: a schema rebuild keeps the tables core did not create


## 4.0.3 - 2026-10-28

- Finish: AUTOMATION-1358 pin FSharp.Core exactly so packed floors stop floating


## 4.0.2 - 2026-10-13

- fix: a route edge starts at the symbol whose definition names the route, not at
  every symbol of the declaration the URL sits in. A test file that is one top-level
  `module` is one declaration, so every helper, union case and fixture in it carried
  every route the file named, and the impact walk selected every test that touched
  any of them. A URL on an attribute line also reaches the definition below it; a
  URL inside a type or module but above its first member reaches all of its members;
  a URL the index cannot place still reaches the whole declaration.

## 4.0.1 - 2026-10-08

- fix: a generic test class (`type UsersTests<'T>() =`) is recognised as a
  declaration, so a route it requests selects it and links its tests to the route's
  handler instead of falling back to the file's other declarations.

- fix: a route named only in a comment (`// GET "/users/1"`, `(* ... *)`) no longer
  selects the test class it sits in or links it to the route's handler. String
  literals still count, including triple-quoted request bodies, but a `{param}`
  segment no longer matches across a line break, so a route split over two lines of
  a multiline string attributes nothing.

## 4.0.0 - 2026-09-25

- fix!: `AnalyzeEdges` returns edges for every route in the route table on every call,
  not only for handler files in the run's change set, so the stored route edges are the
  same whatever the index's build history. A route removed from the table, or repointed
  at another handler function, loses its old edges on the next refresh. The extension no
  longer keeps repo text between calls: a daemon host holds one instance for its whole
  life, and a URL constant or route DU case added after the first call went unseen.
  BREAKING CHANGE: implements TestPrune.Core's `AnalyzeEdges: SymbolStore -> repoRoot`
  (no `changedFiles`); store the result with `Extensions.refreshExtensionEdges`.

- perf: URL constants are parsed once per file content and reused while the file is
  unchanged, and only files containing `"/` are parsed at all. On a 297-route,
  46,645-symbol consumer a whole-tree refresh went from 100-227 s to about 3 s warm
  (8 s cold), with identical edges.

## 3.1.6 - 2026-09-24

- docs: `RouteStore` can be built over `TestPrune.Ports.pluginStoreAt dbPath` when the
  process only seeds or reads routes and never opens the core index, so route seeding no
  longer depends on the seeding process and the indexing process agreeing on core's
  schema version. No code change: `RouteStore` already took any `PluginStore`.

## 3.1.5 - 2026-09-23

- docs: reword private downstream-repo references and a scrubbed coverage reason


## 3.1.4 - 2026-09-15

- Recognize accessible and escaped test declarations and file modules when
  attributing route changes to tests and dependency edges.

## 3.1.3 - 2026-08-19

- a >] inside an attribute string must not truncate the block


## 3.1.2 - 2026-08-18

- **a route with no path text of its own no longer matches the F#
  comment token.** `urlPatternToRegex` admitted a leading `/` so a doubled separator
  still read as a path start. For the root route `/` — whose whole pattern is that one
  separator — the two combined to match `//`, which is how F# opens a comment, and `^`
  let a file-opening `// license header` do the same. The route therefore matched every
  commented line in the repo.

  Measured on the consumer this was built for: route `/` matched 4,886 comment openers
  (`// `, `/// `, and their bare-line forms) against 43 real URL literals, so a
  one-line landing-page edit selected **60 of 61** integration test classes — every
  other handler file selected between 0 and 20. It is now 13, and the exhaustive
  per-file diff over all 32 handler files adds nothing anywhere and changes no other
  file's selection at all.

  Nothing that evidences the route is lost: every quoted literal (`"/"`, `"/?lang=en"`,
  `'/'`) still matches, because a quote opens it. The guard is scoped to patterns with
  no literal text of their own (`/`, and param-only routes like `/{lang}`) rather than
  applied to every route — across the consumer's other 175 route patterns the `/`
  alternative changed no file's outcome, but losing a match is the dangerous direction,
  so a route with text of its own keeps the broader boundary.

## 3.1.1 - 2026-08-17

- docs: **route→test attribution is what makes `[<TestPrune.CompositionRoot>]` safe,
  and this release states the limit.** TestPrune.Core can now be told to stop
  propagating relevance through an application's composition root, which is only sound
  while some *other* attribution still reaches the tests covering a changed handler.
  This extension is that other attribution — it links each route to the tests that name
  its URL, independently of the composition edge.

  The gap to know about: a test that reaches a route by **clicking** rather than by
  naming the URL (`page.ClickAsync "#stop-impersonating"`) is not attributed here, so
  the composition-root barrier would drop it. Measured on the consumer this was built
  for, 29 of 32 handler files were fully attributed and the three misses were exactly
  those click-driven browser tests. **Do not mark a composition root in a repo whose
  browser tests navigate by UI interaction** until this extension attributes
  click-driven navigation. Core's per-project fail-safe bounds the damage but does not
  close it.

  No API or behaviour change in this package — the source diff since 3.1.0 is comment
  rewrites only. Released to move the `TestPrune.Core` dependency floor onto the
  version that has composition-root support.

## 3.1.0 - 2026-08-05

- resolve Falco route non-literal navigation, dependency-free


## 3.0.2 - 2026-07-26

- fix: **A class must show evidence that it holds tests to be selected.**
  3.0.1 made module selection depend on a test attribute but
  left every `type X(...)` unconditionally selectable, so fixtures and helpers
  were still returned as affected "test classes" — in a large private downstream repository,
  `IntegrationTestFixture`, `TestServer` and `BrowserErrorTracker`. Selecting one
  runs nothing on the filter path, and on the edge path fabricates test→handler
  edges out of fixture members that `QueryAffectedTests`' transitive reverse-walk
  then amplifies into every test touching the fixture. Classes and modules now
  share one rule: a span is selectable when it carries a test attribute, or —
  classes only — an `inherit` clause, because xUnit also runs test methods a base
  class declares. Two safe-direction guards come with it: a `FactAttribute`
  subclass (`[<SkippableFact>]`, `[<WindowsTheory>]`) now counts as a marker, and
  an `inherit`ing class with no marker of its own stays selectable. Merely
  implementing `IClassFixture`/`ICollectionFixture`, or being a
  `[<CollectionDefinition>]` marker, is not evidence. The conservative fallback is
  unchanged: a URL matched outside every selectable span still selects all of the
  file's test declarations, so a test reaching the route only through a fixture
  constant is never dropped. A file whose only declarations are fixtures now
  contributes nothing — there is no test in it to run.

## 3.0.1 - 2026-07-18

- fix: **Route→test selection is per-declaration, not per-file.** A
  matched test file no longer selects every class and module it contains: only test
  classes and test-bearing modules whose own span matches the route URL are selected,
  with a conservative fallback — any match outside every selectable span (file header,
  a shared URL-constant/helper module) selects all of the file's test declarations, so
  a test that exercises the route only indirectly is never dropped. Non-test helper
  modules (fixtures, URL holders) are never returned as affected. Test attributes are
  recognized only inside `[<...>]` blocks — combined lists like
  `[<Trait("a","b"); Fact>]` included — so attribute-like names in ordinary code
  (`[ users; TestCase(1) ]`) can no longer make a helper module selectable and
  suppress the fallback. Known residual (documented in the code): a literal `>]`
  inside an attribute string argument closes the block early and can hide a
  module-style test's only marker.

## 3.0.0 - 2026-07-15

- fix: **`findTestFiles` no longer hangs forever.** It scanned the integration-test
  directory with `SearchOption.AllDirectories`, which follows directory symlinks —
  and `tests/*/bin` holds Playwright's Nix-provisioned browser symlinks, so the walk
  escaped into /nix/store and reached its self-loop symlinks (`ncurses -> .`), which
  double the path count per level. Effectively non-terminating. Because this runs
  inside `FindAffectedTestClasses`, it hung impact analysis itself: `fshw check`
  logged `QueryAffectedTests: 1964 affected tests` and then went silent for hours
  without ever launching a test. Now walks via `TestPrune.SafeWalk`, which never
  traverses a symlinked directory and prunes `bin`/`obj` during traversal rather than
  filtering them out afterwards.
- feat!: TestPrune.Falco owns the route table. `RouteHandlerEntry` and a new
  `RouteStore` type (its own `route_handlers` table, created on demand inside
  TestPrune's cache database through core's `Ports.PluginStore` seam) live here now,
  not in TestPrune.Core — the core engine no longer carries any HTTP/route/URL
  concept. BREAKING CHANGE: seed with `RouteStore(toPluginStore db).Rebuild entries`
  instead of `db.RebuildRouteHandlers entries`, and pass that `RouteStore` to
  `FalcoRouteExtension` instead of `Ports.toRouteStore db`. `AffectedTest` (returned
  by `FindAffectedTestClasses`) also moved here from `TestPrune.Extensions`.
- fix: an unresolvable `HandlerFunction` no longer drops a route's edges. A seed
  naming a handler that has since been renamed or moved used to scope to zero symbols
  and emit nothing, so that route's tests silently stopped being selected —
  under-selection. It now falls back to the file-level match, like `None` does. This
  is core's shared `EdgeEmission.edgesTo`, which `AnalyzeEdges` now builds every edge
  with; the function-scoped behaviour (and its regression tests) is unchanged.
- feat: `RouteStore.Rebuild` is atomic — a rejected entry rolls the whole re-seed back
  rather than leaving the route table half-written.
- chore(deps): refresh to TestPrune.Core 6.0.0 (SchemaVersion 8). Core's `route_handlers`
  table and route API are gone; Falco now owns that table through `Ports.PluginStore`.

## 2.0.4 - 2026-07-11

- fix: function-scoped route edges. `AnalyzeEdges` now links each route's tests
  to that route's *handler function* (via `RouteHandlerEntry.HandlerFunction`)
  instead of the whole changed file's symbols × all-its-routes' tests
  cross-product, so a one-function change to a multi-route handler no longer
  over-selects every route's browser tests. Falls back to the prior file-level
  behaviour when `HandlerFunction` is `None`; no under-selection, since ordinary
  call deps are still caught by TestPrune.Core's transitive symbol graph.
- chore(deps): refresh to TestPrune.Core 5.0.0.

## 2.0.3 - 2026-06-25

- feat: `FalcoRouteExtension` — route-based integration-test selection. Maps a changed Falco handler file to the integration tests that exercise its routes by scanning test sources for URL patterns (including `{param}` placeholders), pulling those tests into TestPrune's impact set.
- chore(deps): refresh to TestPrune.Core 4.3.0.

## 2.0.2 - 2026-06-12
- refactor: adapt to revised ITestPruneExtension edge-injection interface

## [1.0.2] - 2026-04-11
- chore: update NuGet dependencies to latest versions
- chore: bump local tool versions (coverageratchet, fssemantictagger, syncdocs, fsprojlint) to latest alpha

## 1.0.1
- fix: replace bespoke CI with shared NuGet tools and reusable workflows
- fix: workflow cleanup from code review
- chore: add NuGet Trusted Publishing comment, set check-docs: false for AnalyzerShim
- chore: remove leftover scripts/ directory replaced by shared tools
- feat: use auto-discovering example-projects in CI workflow
- note: version bumped to 1.0.1 to avoid accidental publication of reserved 1.0.0

## 0.1.0-beta.1
- feat: add indexing benchmarks and enable TransparentCompiler

## 0.1.0-alpha.9
- (no Falco-specific changes; version bumped in lock-step with Core)

## 0.1.0-alpha.8
- test: add FalcoRouteExtension unit tests for multi-class and multi-handler scenarios
- refactor: FalcoRouteExtension uses RouteStore port type; extensions take RouteStore instead of Database

## 0.1.0-alpha.7
- (no Falco-specific changes; version bumped in lock-step with Core)

## 0.1.0-alpha.6
- refactor: eliminate mutable accumulators in FalcoRouteAnalysis; hoist regex patterns to module level
- refactor: FalcoRouteAnalysis address code smells — narrow broad catches, fix connection leak
- feat: add SymbolStore/SymbolSink port types used by extension interface

## 0.1.0-alpha.5
- (no Falco-specific changes; version bumped in lock-step with Core)

## 0.1.0-alpha.4
- (no Falco-specific changes; version bumped in lock-step with Core)

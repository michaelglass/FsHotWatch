# Changelog — TestPrune.Trace.Recorder

## Unreleased

- feat: shims for `Environment`'s variable readers, `Path.Exists`, `File.Copy` and `FileInfo.CopyTo`; `Scopes.NoteInput`
  takes `exists-file` and `exists-dir` (AUTOMATION-1573).
- fix: a path that differs from the repository root in case only is inside it on a disk that ignores case.

## 0.13.0 - 2026-12-27

- perf!: trace selection reads and judges each stored scope once, not once per test (FSHW-181)
- perf: judge stored scopes without a loop's unreachable dispose branch, and merge main (FSHW-181)


## 0.12.0 - 2026-12-26

- fix(test-prune): the safe-walk rule runs on TestPrune's code, and its walks end on a symlink loop (FSHW-165)
- fix: test-rerun answers before its wait ends, though its traces still wait to be stored (FSHW-155)
- test: two waits are tested on their own time, not the machine's (FSHW-189)
- perf: trace ingestion reads each stored scope once, not once per test (FSHW-182)
- merge main into: perf: trace ingestion reads each stored scope once, not once per test (FSHW-182)
- merge main (4a1257ca) into: test-rerun answers before its wait ends (FSHW-155)
- merge main into: test-rerun answers before its wait ends (FSHW-155)


## 0.11.4 - 2026-12-25

- fix: no test run waits for its trace shadow (FSHW-177)
- fix: a box baseline carries its tree's runtime coverage, so a fresh checkout no longer widens every project (AUTOMATION-2329)
- build: restore, build and test on our own FCS 43.14.200-mg.4, which disposes its MD5s (FSHW-178)
- build: restore, build and test on our own FCS 43.14.200-mg.3, with the lint shim 0.7.0-alpha.1 (FSHW-140)
- merge main (2b3fc4465256) into: build: restore, build and test on our own FCS 43.14.200-mg.3 (FSHW-140)


## 0.11.3 - 2026-12-24

- chore: rebuild to bundle updated dependencies


## 0.11.2 - 2026-12-19

- chore: rebuild to bundle updated dependencies


## 0.11.1 - 2026-12-15

- chore: rebuild to bundle updated dependencies


## 0.11.0 - 2026-11-18

- fix(trace): terminate waits for what it KILLed and names survivors
- fix(testprune): analysis records name paths relative to the root, attribute arguments included (AUTOMATION-1697)


## 0.10.0 - 2026-11-16

- feat(trace): mutate --judge static measures fshw's static selection recall (AUTOMATION-1688)
- fix: AUTOMATION-1733 a file's static initializer is a dependency between its values
- fix(trace): a run never waits on output a leftover process holds; it stops what the run left running
- fix(trace): static judging leaves out classless tests and refuses an include that matches nothing


## 0.9.4 - 2026-11-12

- chore: rebuild to bundle updated dependencies


## 0.9.3 - 2026-11-12

- fix: AUTOMATION-1073 CTRF readers tolerate raw control characters in string literals
- fix(testprune-core): AUTOMATION-1569 B: index inherited tests under the concrete class


## 0.9.2 - 2026-11-11

- chore: rebuild to bundle updated dependencies


## 0.9.1 - 2026-11-09

- chore: rebuild to bundle updated dependencies


## 0.9.0 - 2026-11-08

- feat: `Reflect` shims note union reflection (`type` inputs) and assembly type sweeps (`types` inputs), and
  `TESTPRUNE_TRACE_MUTATE_TYPES` makes reflection over a listed type throw `MutantHitException` (AUTOMATION-1495).

- feat: a started child is noted with its executable as the start named it (`/bin/sh`, not `sh`), so ingestion
  can tell a system binary from a repository file of the same name (AUTOMATION-1496).

- feat: `RuntimeIdentity` (`runtime`, `os`, `arch`): the environment strings a dump records, shared with a
  host's fingerprint prediction (AUTOMATION-975). The dump bytes are unchanged.

## 0.8.1 - 2026-11-04

- Finish: AUTOMATION-975 shadow judges theory-row failures and pins that it never changes a launch
- Finish: AUTOMATION-1490 a run's shared static-init scopes are stored once, as a scope set
- Finish: AUTOMATION-1484 the trace store compiles each statement once per write
- Finish: AUTOMATION-1455 a symbol's location is a union both stores round-trip
- Finish: AUTOMATION-1453 a cached file keeps its attributes through a project rebuild
- Finish: AUTOMATION-1454 NamedDispatch judges a parse by its error diagnostics


## 0.8.0 - 2026-11-02

- feat: mutation mode (AUTOMATION-975). `TESTPRUNE_TRACE_MUTATE` lists probe ids that throw
  `MutantHitException` once hit (the hit is recorded first). Unset, probes behave as before.
- chore: this package is linted by FSharpLint again (AUTOMATION-1409); its names the rules flag stay, with a scoped suppression saying why. No
  behaviour or API change.
- build: the package's source and project links point at github.com/michaelglass/FsHotWatch, where
  TestPrune now lives with its history (AUTOMATION-1367). No code change.

## 0.7.7 - 2026-10-29

- chore: rebuild to bundle updated dependencies


## 0.7.6 - 2026-10-28

- Finish: AUTOMATION-1358 pin FSharp.Core exactly so packed floors stop floating


## 0.7.5 - 2026-10-28

- chore: rebuild to bundle updated dependencies


## 0.7.4 - 2026-10-25

- chore: rebuild to bundle updated dependencies


## 0.7.3 - 2026-10-13

- fix(trace): recall matches a backticked test method to its trace


## 0.7.2 - 2026-10-13

- feat(trace): recall verb checks selection against recorded traces
- feat(sql): reachability-gated SQL coupling as a walk policy


## 0.7.1 - 2026-10-08

- chore: rebuild to bundle updated dependencies


## 0.7.0 - 2026-10-04

- feat: metadata shims (`Io.File_GetLastWriteTime` and the other time getters,
  `File_GetAttributes`, `File_GetUnixFileMode`, the `FileSystemInfo` getters,
  `FileInfo_get_Length` and `FileInfo_get_IsReadOnly`) note a `meta` input, and
  `Scopes.NoteInput` accepts the `meta` kind.

## 0.6.1 - 2026-10-01

- feat: `Scopes.NoteInput(kind, path)` notes a file input on the current scope, as a woven
  read would: the escape hatch for reads inside assemblies that are not woven (a library
  handed a path, a framework file provider). `kind` is `read`, `exists`, `list` or
  `list-deep`; anything else, or a path outside the repository root, notes nothing.
  `Scopes` now lives in its own file; its members are unchanged.

- feat: the remaining listing and open overloads are recorded as inputs: listings that take
  `EnumerationOptions` (`list-deep` when it recurses), `DirectoryInfo`'s directory and
  file-system-info listings, `File.OpenHandle` (which covers `RandomAccess`), the
  `FileStream` and `StreamReader` constructors taking a buffer size, a `bool`, `FileOptions`
  or `FileStreamOptions`, `FileInfo.Open`, and `File.ReadLinesAsync`.

## 0.6.0 - 2026-09-30

- fix: a listing with `SearchOption.AllDirectories` is noted as `list-deep`, not `list`.
- fix: more file reads are recorded as inputs. `XDocument.Load`, `XElement.Load`,
  `XmlReader.Create` and `XmlDocument.Load` by path; the `Encoding` overloads of
  `File.ReadAllLines`, `File.ReadLines`, `File.ReadAllTextAsync`, `File.ReadAllLinesAsync`
  and `new StreamReader`; `Directory.GetFileSystemEntries` and
  `Directory.EnumerateFileSystemEntries`; and `DirectoryInfo.GetFiles` and
  `DirectoryInfo.EnumerateFiles`. A test that read a file only through one of them had no
  input for it, and so did not depend on that file.

## 0.5.0 - 2026-09-29

- fix: the exit dump can no longer crash the traced process. Under `--coverage`, MTP runs a
  test-host controller next to the test host, and MS CodeCoverage instruments the app's
  assemblies in place on disk and restores them afterwards; the controller's recorder module
  could be unreadable by exit, so its ProcessExit handler failed to compile and the process
  died (exit 139) after every test had passed. The handler is compiled when it is registered
  and catches any failure, which it reports on stderr in one line
  (`testprune-trace: dump write failed: <type>: <message>`); a dump it left unfinished stays
  a `.tmp`, which no reader takes for a dump.

## 0.4.1 - 2026-09-28

- changelog: the TestPrune.Inline attribute index is a feature, not a breaking change
- coverage: pin the SDK band and remove the branches SDK 10.0.4xx left uncovered
- Index inline members as the TestPrune.Inline attribute


## 0.4.0 - 2026-09-27

- fix: each type initializer records into its own `S:<type>` scope, named from the static
  constructor on the stack (one stack walk per initialized type), instead of one
  `S:static-init` scope for the process. An initializer that runs inside another is linked
  from it. `RecorderState.EnterStatic` takes the type name; `S:static-init` remains for an
  initializer with no static constructor on the stack.

## 0.3.1 - 2026-09-27

- Trace: key the weave cache on the weaver's build, not its version
- Trace: keep branch points under a match's later hidden sequence points

## 0.3.0 - 2026-09-27

- Merge main@origin into the branch-point weaver fix
- Keep branch points in coverage of woven assemblies
- Merge main@origin into the trace output fix and phase-1 parity results
- Keep a failing launch's output in the trace measurement verbs


## 0.2.1 - 2026-09-27

- chore: rebuild to bundle updated dependencies


## 0.2.0 - 2026-09-26

- fix: a started child whose `TESTPRUNE_TRACE_OUT` differs from this process's is a trace
  of its own: `ProcessShims` no longer gives it this process's scope as its parent scope,
  and removes an inherited one.

## 0.1.0 - 2026-09-26

- docs: ships the TestPrune.Trace README as its package README.
- feat: package scaffold. `Probes` and `Scopes` carry their final signatures with no-op
  bodies, and `Contract` names every probe the weaver emits. Targets net8.0 and pins
  FSharp.Core 8.0.403 so it never raises a host test process's FSharp.Core floor.
- feat: recorder core. Probe hits are attributed, per async flow, to static init, an
  explicit `Scopes.Enter` scope, the current xUnit v3 test (or its class, collection or
  assembly, bound by reflection), or ambient/the parent scope in a child process. One
  bitset per scope; the hit path allocates nothing once a thread and context are known.
  With `TESTPRUNE_TRACE_OUT` set, the process writes one `testprune-trace/1` NDJSON dump
  at exit, via a `.tmp` file and a rename, ending in an `{"end":true}` marker.
- feat: input capture. `Io` shims the BCL's file readers, existence probes and directory
  listings, and `ProcessShims` shims `Process.Start`; a woven call site calls them with the
  original's stack shape. A path under `TESTPRUNE_TRACE_REPO_ROOT` is noted on the scope
  doing the I/O (static init, then the current scope, then ambient). A started child gets
  the starting scope in `TESTPRUNE_TRACE_PARENT_SCOPE` and is noted with its pid, and with
  whether the environment could be passed (not for shell-executed children).
- feat: JIT-verification mode. Loaded through `DOTNET_STARTUP_HOOKS` with
  `TESTPRUNE_TRACE_VERIFY` set, the recorder's `StartupHook` JIT-prepares every listed woven
  method in the app's own runtime, writes a report naming each method the JIT rejects, and
  exits before `Main`. Without the variable the hook does nothing.

# Our FSharp.Compiler.Service and the analyzers built on it

FsHotWatch needs compiler fixes that no FSharp.Compiler.Service on nuget.org carries yet. We
build FCS ourselves from a pinned dotnet/fsharp main commit with our open upstream pull requests
merged on top, and publish it to a public NuGet feed of our own (FSHW-59). An analyzer runs only on
the FCS it was compiled against, so every build also rebuilds the analyzer packages the daemon
hosts and publishes them with it (FSHW-60, FSHW-135). This repository restores from that feed
([How this repository uses it](#how-this-repository-uses-it)).

| | |
|---|---|
| Feed | `https://michaelglass.github.io/nuget-feed/index.json` (no token needed) |
| FCS package | `FSharp.Compiler.Service` `43.14.200-mg.4` |
| Analyzer packages | `FSharp.Analyzers.SDK` `0.43.1-fcs.43.14.200.mg.4`<br>`G-Research.FSharp.Analyzers` `0.28.0-fcs.43.14.200.mg.4`<br>`FSharpLintAnalyzerShim` `0.7.0-alpha.1.fcs.43.14.200.mg.4`<br>`MichaelGlass.FSharp.Analyzers` `0.2.0-alpha.2.fcs.43.14.200.mg.4` |
| FSharp.Core | nuget.org's `11.0.102`, served unchanged on the feed too |
| Pin | [`upstream-fcs/pin.json`](../upstream-fcs/pin.json) |
| Scripts | [`scripts/upstream-fcs.sh`](../scripts/upstream-fcs.sh), then [`scripts/upstream-analyzers.sh`](../scripts/upstream-analyzers.sh) |
| Workflow | [`.github/workflows/upstream-fcs.yml`](../.github/workflows/upstream-fcs.yml) |

The `-mg.N` suffix makes it a prerelease of 43.14.200, so a real NuGet 43.14.200 sorts above it.

## How this repository uses it

The checked-in [`nuget.config`](../nuget.config) names nuget.org and the feed, clears every source
the machine adds, and maps the feed to the four of its packages this repository uses and nothing else
(`MichaelGlass.FSharp.Analyzers` is there for consumers). So a fresh
clone needs the .NET SDK `global.json` names and one command, from the repository's root:

```bash
dotnet build
```

`Directory.Packages.props` pins the four packages and FSharp.Core exactly. `ToolchainPinTests`
compares those pins with what the build resolved, requires every analyzer package to be the build
made against the pinned FCS, and holds `nuget.config` to the four ids.

## What the build carries

Upstream: dotnet/fsharp main at
[`4008612571d9`](https://github.com/dotnet/fsharp/commit/4008612571d946897345d943d9e9de131c463d2f)
(2026-12-14), which contains [dotnet/fsharp#20978](https://github.com/dotnet/fsharp/pull/20978)
(merged as `c82fbeb7f`): warn directives survive when the transparent compiler reuses a parse.

Merged on top, in this order, at these heads:

| PR | Head | What it fixes |
|---|---|---|
| [#20643](https://github.com/dotnet/fsharp/pull/20643) | `7ef91f9ae5bd` | The transparent compiler rechecks dependent files when an evicted upstream file result is recomputed |
| [#20644](https://github.com/dotnet/fsharp/pull/20644) | `058941371adf` | AsyncMemoize does not let a cancelled run complete the run that replaced it |
| [#20977](https://github.com/dotnet/fsharp/pull/20977) | `02588d030c78` | Each project is checked with its own options when imports are cached |

All three merge onto the pin without conflicts. Not carried:
[#21092](https://github.com/dotnet/fsharp/pull/21092), a release-notes helper that changes no
compiler code.

Then this patch of our own, which is no pull request:

| Patch | What it fixes |
|---|---|
| [`dispose-md5.patch`](../upstream-fcs/dispose-md5.patch) | `Md5Hasher.computeHash` disposes the MD5 it creates (`let` becomes `use`). Undisposed, each one holds 224 bytes outside the GC until the finalizer reaches it, and a daemon checking thousands of files grew by tens of GB ([FSHW-160](decisions/2026-12-24-FSHW-160.md)) |

Drop it when the pin or a carried pull request contains
[#20275](https://github.com/dotnet/fsharp/pull/20275), which rewrites the same function.

## The analyzer packages

Each is built from the commit the pin names, against the FCS of the same build. The version is
upstream's own, then the FCS build it was compiled against.

| Package | Source commit | Patch |
|---|---|---|
| `FSharp.Analyzers.SDK` `0.43.1` | [ionide/FSharp.Analyzers.SDK `a5ada6cf8638`](https://github.com/ionide/FSharp.Analyzers.SDK/commit/a5ada6cf863878c3bb1c9ecf523a11000af62d64) (tag v0.43.1) | [`FSharp.Analyzers.SDK.patch`](../upstream-fcs/FSharp.Analyzers.SDK.patch): FCS 43.14 syntax and snapshot types |
| `G-Research.FSharp.Analyzers` `0.28.0` | [G-Research/fsharp-analyzers `1e4ce3d27e93`](https://github.com/G-Research/fsharp-analyzers/commit/1e4ce3d27e932e9b6d046c9875982dedf7034563) (two commits after v0.28.0) | none |
| `FSharpLintAnalyzerShim` `0.7.0-alpha.1` | [michaelglass/FsharpLintAnalyzerShim `65812ce4cb84`](https://github.com/michaelglass/FsharpLintAnalyzerShim/commit/65812ce4cb840cce1d7404bb52668cd7e19e6a66) (tag v0.7.0-alpha.1) | [`FSharpLintAnalyzerShim.patch`](../upstream-fcs/FSharpLintAnalyzerShim.patch): dependency versions and the FCS line it accepts |
| `FSharpLint.Core`, bundled in the shim | [michaelglass/FSharpLint `50e34b163d16`](https://github.com/michaelglass/FSharpLint/commit/50e34b163d16dbe928d469936f81d8ca4c38e1dc) (branch `fcs-43.13`) | [`FSharpLint.patch`](../upstream-fcs/FSharpLint.patch): FCS 43.14 syntax |
| `MichaelGlass.FSharp.Analyzers` `0.2.0-alpha.2` | [michaelglass/fsharp-analyzers `f2397931ccb7`](https://github.com/michaelglass/fsharp-analyzers/commit/f2397931ccb72a7f23834fb4c869c3703554b8b5) (branch `fcs-43.13`, after v0.2.0-alpha.2) | [`MichaelGlass.FSharp.Analyzers.patch`](../upstream-fcs/MichaelGlass.FSharp.Analyzers.patch): dependency versions, and the SDK version its packaging test expects |

## How it is built

`scripts/upstream-fcs.sh <work dir> <out dir>` clones dotnet/fsharp afresh, checks out the pin,
merges each PR head, applies the pin's patches, and runs upstream's own `build.sh` (its Proto
bootstrap compiler, then the FCS project alone) with `/p:VersionSuffix=mg.<build>`, where `<build>` is `build` in the pin.

It first builds FCS against nuget.org's FSharp.Core (`fsharpCoreFromNuGet` in the pin, 11.0.102),
applying [`upstream-fcs/fcs-on-nuget-fsharp-core.patch`](../upstream-fcs/fcs-on-nuget-fsharp-core.patch)
so the package's nuspec names that FSharp.Core instead of the one upstream would build. If that
build fails, it builds FSharp.Core `11.0.200-mg.<build>` as well and ships both.

**Result for `mg.1`: FCS builds against FSharp.Core 11.0.102, so only FCS is built.** The feed
serves Microsoft's FSharp.Core 11.0.102 package unchanged beside it, so the feed alone resolves
FCS's dependencies.

`scripts/upstream-analyzers.sh <work dir> <out dir>` takes that `<out dir>`, clones each analyzer
source afresh and builds it against the FCS package found there. It also runs the test suite of
`MichaelGlass.FSharp.Analyzers` on that FCS, for which it packs `FSharp.Analyzers.SDK.Testing`
([patched](../upstream-fcs/FSharp.Analyzers.SDK.Testing.patch) for 43.14's snapshot types)
without shipping it. Before it adds the packages to
`<out dir>`, [`scripts/upstream-analyzers-check.sh`](../scripts/upstream-analyzers-check.sh) loads
them in a host on that FCS and runs them over a sample file. The check fails when an analyzer was
compiled against another FCS, throws, or does not report the finding the sample holds for it.

The workflow runs both scripts whenever the pin, a script or the workflow changes, adds the
packages to the feed with [Sleet](https://github.com/emgarten/Sleet), pushes the feed with a
deploy key that can write only michaelglass/nuget-feed (the Actions secret
`NUGET_FEED_DEPLOY_KEY`), then restores FCS in a fresh container from the
feed alone and runs the analyzer check again on the packages the feed serves.

### Moving the pin

Change `upstream.commit` or a PR's `head` in the pin, bump `build`, and push. A pin move is its
own ticket and happens only on purpose: when one of our PRs changes or merges, or we need another
upstream fix. Main is not tracked automatically.

`build` covers every package, so any change to an analyzer's commit or patch bumps it too: the feed
never replaces a version it already holds. Adding a package the feed does not hold yet needs no bump. When FCS moves to a new minor version, expect the
patches to need work, and change the FCS line in `FSharpLintAnalyzerShim.patch`; the analyzer
check fails until it matches.

## Build time

[Run 49433551974, attempt 2](https://github.com/michaelglass/FsHotWatch/actions/runs/49433551974/attempts/2) (2026-12-15, `ubuntu-latest`) published
`43.14.200-mg.1`. The script took **4 min 36 s** from clone to packages, and the whole build job
5 min 10 s, against a target of under 60 minutes.
[Run 49784810374](https://github.com/michaelglass/FsHotWatch/actions/runs/49784810374) (2026-12-16) published
`43.14.200-mg.2` and the three analyzer packages: 4 min 13 s for FCS, 31 s for the analyzers and
their check, 5 min 9 s for the job.
[Run 51667714036](https://github.com/michaelglass/FsHotWatch/actions/runs/51667714036) (2026-12-24) published
`43.14.200-mg.3` and all four analyzer packages: 5 min 17 s for FCS, 7 min 13 s for the job.
[Run 51678849587](https://github.com/michaelglass/FsHotWatch/actions/runs/51678849587) (2026-12-24) published
`43.14.200-mg.4` and the same four: 5 min 42 s for FCS, 7 min 37 s for the job. Each run writes its own FCS time to
`build-result.json` in the `upstream-fcs` artifact and to the run's summary.

## The analyzers run from the feed

The `verify` job of [run 49784810374](https://github.com/michaelglass/FsHotWatch/actions/runs/49784810374)
restored the published packages from the feed (and their other dependencies from nuget.org) and
ran them:

```text
host FCS 43.14.200.0; FSharp.Analyzers.SDK was compiled against FCS 43.14.200.0
G-Research.FSharp.Analyzers.dll was compiled against FCS 43.14.200.0
loaded 13 analyzer(s) from …/g-research.fsharp.analyzers/0.28.0-fcs.43.14.200.mg.2/analyzers/dotnet/fs
findings: ["GRA-STRING-002"]
FSharpLintAnalyzerShim.dll was compiled against FCS 43.14.200.0
FSharpLint.Core.dll was compiled against FCS 43.14.200.0
loaded 1 analyzer(s) from …/fsharplintanalyzershim/0.6.0-alpha.1.fcs.43.14.200.mg.2/lib/net10.0
findings: ["FL0039"]
```

`MichaelGlass.FSharp.Analyzers` joined the same feed build on 2026-12-22.
[Run 51076261100](https://github.com/michaelglass/FsHotWatch/actions/runs/51076261100) passed its
suite on our FCS (87 passed, 0 failed), published it, and ran it from the feed beside the other two:

```text
MichaelGlass.FSharp.Analyzers.dll was compiled against FCS 43.14.200.0
loaded 5 analyzer(s) from …/michaelglass.fsharp.analyzers/0.2.0-alpha.2.fcs.43.14.200.mg.2/analyzers/dotnet/fs
findings: ["MGA-WILDCARD-001"]
```

### In a released fshw

On 2026-12-22 `fshotwatch.cli` `0.14.0-alpha.172` from nuget.org checked a one-file project (macOS,
arm64) whose `analyzers.paths` name the three packages restored from the feed. It refused no set,
no analyzer crashed, and each package reported the finding the file holds for it:

```text
[analyzers] Loaded 19 analyzers from 3 paths
findings: 3 failing (1 files, 19 analyzers) — 3 finding(s)
src/Sample/Sample.fs(3,15): error FL0039: …
src/Sample/Sample.fs(8,30): error GRA-STRING-002: …
src/Sample/Sample.fs(17,6): error MGA-WILDCARD-001: …
```

On 2026-12-24 `fshotwatch.cli` `0.14.0-alpha.173` did the same with the `mg.3` packages, the lint shim
`0.7.0-alpha.1` among them: 19 analyzers loaded from 3 paths, none refused, no crash, and the same
finding from each package.

A consumer's `packageSourceMapping` must map `FSharp.Compiler.Service` and `FSharp.Analyzers.SDK`
to the feed as well as the analyzer packages: `G-Research.FSharp.Analyzers` depends on our builds
of both, and without the mapping the restore fails with NU1102.

## The lint suites on this FCS

Run on 2026-12-16 (macOS, arm64) at the commits the pin names. "Unpatched" is the source on the FCS
it names itself; "ours" has the patches applied and FCS `43.14.200-mg.2`.

| Suite | Unpatched | Ours |
|---|---|---|
| `FSharpLint.Core.Tests` | 1016 passed, 2 failed, 1 skipped | 1018 passed, 1 skipped |
| `FSharpLintAnalyzerShim.Tests` | 47 passed | 47 passed |

The two unpatched failures are tests of elapsed time (`Performance of building syntax array`,
`Performance of matching fuzzy matching hints`) on a loaded machine. No FSharpLint.Core test
fails on our FCS. The shim's suite does not compile as it stands against FSharp.Analyzers.SDK
0.43, which changed what `Client.RunAnalyzers` returns, so one test was ported in a scratch copy
for this run: it now reads each result's `Output`, and each finding's `Message`. The port belongs
in the shim's repository when it moves to that SDK.

## A clean restore from the feed alone

The `verify` job of [run 49433551974 (attempt 2)](https://github.com/michaelglass/FsHotWatch/actions/runs/49433551974/attempts/2) restored FCS in a fresh
`mcr.microsoft.com/dotnet/sdk:10.0` container: an empty package cache, no credentials, and the
feed as the only source. `nuget.config`:

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="michaelglass" value="https://michaelglass.github.io/nuget-feed/index.json" />
  </packageSources>
</configuration>
```

`restore.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageReference Include="FSharp.Compiler.Service" Version="43.14.200-mg.1" /></ItemGroup>
</Project>
```

Commands and output:

```text
+ dotnet nuget list source --configfile nuget.config
Registered Sources:
  1.  michaelglass [Enabled]
      https://michaelglass.github.io/nuget-feed/index.json
+ dotnet restore restore.csproj --configfile nuget.config --packages /restore/packages
  Determining projects to restore...
  Restored /restore/restore.csproj (in 1.36 sec).
+ ls /restore/packages
fsharp.compiler.service
fsharp.core
```

The feed alone is enough for a `net10.0` project because the SDK prunes FCS's `System.*`
dependencies, which the framework already provides. The feed does not serve those packages, so a
project on a framework that does not provide them (`netstandard2.0`, for example) also needs
nuget.org as a source.

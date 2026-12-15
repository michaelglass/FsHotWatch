# Our FSharp.Compiler.Service, built from upstream

FsHotWatch needs compiler fixes that no FSharp.Compiler.Service on nuget.org carries yet. We
build FCS ourselves from a pinned dotnet/fsharp main commit with our open upstream pull requests
merged on top, and publish it to a public NuGet feed of our own (FSHW-59).

| | |
|---|---|
| Feed | `https://michaelglass.github.io/nuget-feed/index.json` (no token needed) |
| Package | `FSharp.Compiler.Service` `43.14.200-mg.1` |
| FSharp.Core | nuget.org's `11.0.102`, served unchanged on the feed too |
| Pin | [`upstream-fcs/pin.json`](../upstream-fcs/pin.json) |
| Script | [`scripts/upstream-fcs.sh`](../scripts/upstream-fcs.sh) |
| Workflow | [`.github/workflows/upstream-fcs.yml`](../.github/workflows/upstream-fcs.yml) |

The `-mg.N` suffix makes it a prerelease of 43.14.200, so a real NuGet 43.14.200 sorts above it.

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

## How it is built

`scripts/upstream-fcs.sh <work dir> <out dir>` clones dotnet/fsharp afresh, checks out the pin,
merges each PR head, and runs upstream's own `build.sh` (its Proto bootstrap compiler, then the
FCS project alone) with `/p:VersionSuffix=mg.<build>`, where `<build>` is `build` in the pin.

It first builds FCS against nuget.org's FSharp.Core (`fsharpCoreFromNuGet` in the pin, 11.0.102),
applying [`upstream-fcs/fcs-on-nuget-fsharp-core.patch`](../upstream-fcs/fcs-on-nuget-fsharp-core.patch)
so the package's nuspec names that FSharp.Core instead of the one upstream would build. If that
build fails, it builds FSharp.Core `11.0.200-mg.<build>` as well and ships both.

**Result for `mg.1`: FCS builds against FSharp.Core 11.0.102, so only FCS is built.** The feed
serves Microsoft's FSharp.Core 11.0.102 package unchanged beside it, so the feed alone resolves
FCS's dependencies.

The workflow runs the script whenever the pin, the script or the workflow changes, adds the
packages to the feed with [Sleet](https://github.com/emgarten/Sleet), pushes the feed with a
deploy key that can write only michaelglass/nuget-feed (the Actions secret
`NUGET_FEED_DEPLOY_KEY`), then restores FCS in a fresh container from the feed alone.

### Moving the pin

Change `upstream.commit` or a PR's `head` in the pin, bump `build`, and push. A pin move is its
own ticket and happens only on purpose: when one of our PRs changes or merges, or we need another
upstream fix. Main is not tracked automatically.

## Build time

RUN_PLACEHOLDER

## A clean restore from the feed alone

RESTORE_PLACEHOLDER

#!/usr/bin/env bash
# upstream-fcs: build our FSharp.Compiler.Service (and, when it must, FSharp.Core) from the
# dotnet/fsharp commit named in upstream-fcs/pin.json with each of our pull requests merged on
# top and the pin's patches applied, versioned <upstream version>-mg.<build> (FSHW-59).
# docs/upstream-fcs.md says why and what the build carries.
#
#   scripts/upstream-fcs.sh <work dir> <out dir>
#
# <work dir> is removed and cloned afresh: the build always starts from a clean clone at the
# pin. <out dir> receives the packages the feed serves and build-result.json, which records
# whether FCS built against nuget.org's FSharp.Core (`fsharpCoreFromNuGet` in the pin), so only
# FCS is built here and nuget.org's FSharp.Core is served unchanged beside it, or why not, so
# our own FSharp.Core build ships beside it.
#
# Needs git, jq, curl, unzip, xmllint and the prerequisites of dotnet/fsharp's own
# eng/build.sh (which installs the .NET SDK it wants into the clone when the machine lacks it).
set -euo pipefail

if [ $# -ne 2 ]; then
    echo "usage: $0 <work dir> <out dir>" >&2
    exit 2
fi

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
pin="$repo_root/upstream-fcs/pin.json"
patch="$repo_root/upstream-fcs/fcs-on-nuget-fsharp-core.patch"
mkdir -p "$1" "$2"
work="$(cd "$1" && pwd)"
out="$(cd "$2" && pwd)"

upstream_repo="$(jq -er '.upstream.repository' "$pin")"
upstream_commit="$(jq -er '.upstream.commit' "$pin")"
build_number="$(jq -er '.build' "$pin")"
nuget_core="$(jq -er '.fsharpCoreFromNuGet' "$pin")"
suffix="mg.$build_number"

started=$(date +%s)

# --- a clean clone at the pin, our pull requests merged on top -------------------------------
rm -rf "$work"
git clone --quiet --filter=blob:none --no-checkout "$upstream_repo" "$work"
cd "$work"
git checkout --quiet --detach "$upstream_commit"
git config user.name "upstream-fcs"
git config user.email "upstream-fcs@users.noreply.github.com"

while read -r number head; do
    git fetch --quiet origin "$head"
    if ! git merge --quiet --no-ff --no-edit -m "Merge dotnet/fsharp#$number ($head)" "$head"; then
        echo "dotnet/fsharp#$number ($head) does not merge cleanly onto the pin; merge main into it and move the pin's head" >&2
        exit 1
    fi
done < <(jq -er '.pullRequests[] | "\(.number) \(.head)"' "$pin")
# Committed, so that the `git checkout -- .` before the two-package build below keeps them.
while read -r file; do
    git apply --index "$repo_root/upstream-fcs/$file"
    git commit --quiet -m "Apply $file"
done < <(jq -er '.patches[].file' "$pin")
merged_tree="$(git rev-parse HEAD)"

common_args=(--configuration Release --ci --binaryLog --pack "/p:VersionSuffix=$suffix")

# --- one package: FCS against nuget.org's FSharp.Core ----------------------------------------
# The patch makes FCS's nuspec depend on the FSharp.Core package it compiled against when
# FSHARPCORE_USE_PACKAGE is set (upstream always names its own FSharp.Core build there).
single_log="$out/single-package.log"
git apply "$patch"
single_exit=0
./build.sh "${common_args[@]}" \
    "/p:Projects=$work/src/Compiler/FSharp.Compiler.Service.fsproj" \
    /p:FSHARPCORE_USE_PACKAGE=true \
    "/p:FSharpCoreShippedPackageVersionValue=$nuget_core" >"$single_log" 2>&1 || single_exit=$?
if [ "$single_exit" -eq 0 ]; then
    mode=single
else
    mode=both
    echo "FCS did not build against FSharp.Core $nuget_core (exit $single_exit); building both packages" >&2
    tail -n 40 "$single_log" >&2
    git checkout --quiet -- .
    git clean -fdxq -e .dotnet -e artifacts/Bootstrap
    rm -rf artifacts/bin artifacts/obj artifacts/packages
fi

if [ "$mode" = both ]; then
    for project in src/FSharp.Core/FSharp.Core.fsproj src/Compiler/FSharp.Compiler.Service.fsproj; do
        ./build.sh "${common_args[@]}" "/p:Projects=$work/$project"
    done
fi

# --- collect what ships ---------------------------------------------------------------------
# The version stem is upstream's own (eng/Versions.props); only the suffix is ours. Each
# version is read from the nuspec Arcade packed, not recomputed here.
nuspec_value() { # <nupkg> <id> <xpath>: a value from the package's own nuspec
    unzip -p "$1" "$2.nuspec" | xmllint --xpath "$3" -
}
collect() { # <id>: copy the one package packed for this id with our suffix; print its version
    local found
    found="$(find artifacts/packages/Release/Shipping -name "$1.[0-9]*-$suffix.nupkg")"
    if [ ! -f "$found" ]; then # none, or several paths on separate lines
        echo "expected one $1 package ending -$suffix, found: ${found:-none}" >&2
        exit 1
    fi
    cp "$found" "$out/"
    nuspec_value "$found" "$1" 'string(//*[local-name()="metadata"]/*[local-name()="version"])'
}
shipped=()
fcs_version="$(collect FSharp.Compiler.Service)"
shipped+=("FSharp.Compiler.Service $fcs_version")
if [ "$mode" = both ]; then
    core_dependency="$(collect FSharp.Core)"
    shipped+=("FSharp.Core $core_dependency")
    # Upstream pins the FSharp.Core built beside FCS exactly; NuGet writes that as [v, v].
    expected_range="[$core_dependency, $core_dependency]"
else
    core_dependency="$nuget_core"
    expected_range="$nuget_core"
    # FCS's FSharp.Core comes from nuget.org. The feed serves Microsoft's package unchanged
    # beside it, so a restore from the feed alone, with no other source, resolves FCS.
    core_pkg="$out/FSharp.Core.$nuget_core.nupkg"
    curl -fsSL -o "$core_pkg" \
        "https://api.nuget.org/v3-flatcontainer/fsharp.core/$nuget_core/fsharp.core.$nuget_core.nupkg"
    mirrored="$(nuspec_value "$core_pkg" FSharp.Core 'string(//*[local-name()="metadata"]/*[local-name()="version"])')"
    if [ "$mirrored" != "$nuget_core" ]; then
        echo "nuget.org served FSharp.Core $mirrored for $nuget_core" >&2
        exit 1
    fi
fi

# The FSharp.Core FCS's nuspec names must be the one that ships beside it or the one from nuget.org.
named="$(nuspec_value "$out/FSharp.Compiler.Service.$fcs_version.nupkg" FSharp.Compiler.Service \
    'string(//*[local-name()="dependency"][@id="FSharp.Core"]/@version)')"
if [ "$named" != "$expected_range" ]; then
    echo "FSharp.Compiler.Service $fcs_version depends on FSharp.Core $named, expected $expected_range" >&2
    exit 1
fi

ended=$(date +%s)
jq -n \
    --arg commit "$upstream_commit" --arg tree "$merged_tree" --arg mode "$mode" \
    --arg core "$core_dependency" --arg nugetCore "$nuget_core" \
    --argjson seconds $((ended - started)) \
    --argjson shipped "$(printf '%s\n' "${shipped[@]}" | jq -R . | jq -s .)" \
    '{upstreamCommit: $commit, mergedCommit: $tree, seconds: $seconds, shipped: $shipped,
      fsharpCore: (if $mode == "single"
        then {fromNuGet: $core, servedUnchangedOnTheFeed: true}
        else {builtHere: $core, nuGetAttemptFailed: $nugetCore, log: "single-package.log"} end)}' \
    >"$out/build-result.json"
cat "$out/build-result.json"

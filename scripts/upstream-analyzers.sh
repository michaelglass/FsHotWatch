#!/usr/bin/env bash
# upstream-analyzers: build FSharp.Analyzers.SDK, G-Research.FSharp.Analyzers,
# FSharpLintAnalyzerShim and MichaelGlass.FSharp.Analyzers against the FCS
# scripts/upstream-fcs.sh just built, from the source commits named under `analyzers` in
# upstream-fcs/pin.json (FSHW-60, FSHW-135). An analyzer runs only on
# the FCS it was compiled against, so these ship with every FCS build. docs/upstream-fcs.md says
# what they carry.
#
#   scripts/upstream-analyzers.sh <work dir> <out dir>
#
# <out dir> is upstream-fcs.sh's: it holds the FCS and FSharp.Core packages and
# build-result.json. The analyzer packages are added to it, and to `shipped` in
# build-result.json, only after scripts/upstream-analyzers-check.sh has run them on that FCS.
# <work dir> is removed first: every source is cloned afresh and restored into an empty cache.
#
# Needs git, jq, unzip, xmllint and the .NET 10 SDK.
set -euo pipefail

if [ $# -ne 2 ]; then
    echo "usage: $0 <work dir> <out dir>" >&2
    exit 2
fi

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
pin="$repo_root/upstream-fcs/pin.json"
rm -rf "$1"
mkdir -p "$1"
work="$(cd "$1" && pwd)"
out="$(cd "$2" && pwd)"
packed="$work/packed"
mkdir "$packed"

nuspec_value() { # <nupkg> <id> <xpath>: a value from the package's own nuspec
    unzip -p "$1" "$2.nuspec" | xmllint --xpath "$3" -
}
version_of='string(//*[local-name()="metadata"]/*[local-name()="version"])'

fcs_package="$(find "$out" -maxdepth 1 -name 'FSharp.Compiler.Service.*.nupkg')"
core_package="$(find "$out" -maxdepth 1 -name 'FSharp.Core.*.nupkg')"
fcs_version="$(nuspec_value "$fcs_package" FSharp.Compiler.Service "$version_of")"
core_version="$(nuspec_value "$core_package" FSharp.Core "$version_of")"

# An empty package cache: the build must never resolve an FCS of the same version that some
# earlier local build left in the machine's own cache.
export NUGET_PACKAGES="$work/nuget-packages"

pinned() { # <analyzer id> <field>
    jq -er --arg id "$1" ".analyzers[\$id].$2" "$pin"
}
# The upstream version, then the FCS build: 0.43.1-fcs.43.14.200.mg.2. An upstream version that
# is already a prerelease gets further identifiers, so it still sorts above its upstream namesake.
version_for() { # <analyzer id>
    local base separator
    base="$(pinned "$1" version)"
    case "$base" in
    *-*) separator=. ;;
    *) separator=- ;;
    esac
    echo "$base${separator}fcs.${fcs_version//-/.}"
}
sdk_version="$(version_for FSharp.Analyzers.SDK)"
gresearch_version="$(version_for G-Research.FSharp.Analyzers)"
shim_version="$(version_for FSharpLintAnalyzerShim)"
michaelglass_version="$(version_for MichaelGlass.FSharp.Analyzers)"

clone() { # <repository> <commit> <dir>
    git clone --quiet --no-checkout "$1" "$3"
    git -C "$3" checkout --quiet --detach "$2"
}
# A source that does not build against this FCS as it stands has a patch beside the pin.
clone_analyzer() { # <analyzer id>: its pinned source, patched, in <work dir>/<analyzer id>
    local patch="$repo_root/upstream-fcs/$1.patch"
    clone "$(pinned "$1" repository)" "$(pinned "$1" commit)" "$work/$1"
    if [ -f "$patch" ]; then git -C "$work/$1" apply "$patch"; fi
}

# NuGetAudit is off because a new advisory would otherwise turn a rebuild of an unchanged pin
# red (these builds treat warnings as errors). The sources' own repositories audit them.
common_args=(
    -c Release
    "-p:PackageOutputPath=$packed"
    -p:ContinuousIntegrationBuild=true
    -p:NuGetAudit=false
    "-p:RestoreAdditionalProjectSources=$out%3B$packed"
    "-p:DirectoryPackagesPropsPath=$repo_root/upstream-fcs/analyzer-packages.props"
    "-p:FcsVersion=$fcs_version"
    "-p:FSharpCoreVersion=$core_version"
    "-p:AnalyzersSdkVersion=$sdk_version"
)

# The SDK and the G-Research analyzers take their version from the newest entry of a changelog
# (Ionide.KeepAChangelog.Tasks), so each is handed one that names this rebuild.
pack_with_changelog() { # <analyzer id> <version> <project in its clone>
    local source="$work/$1" commit date
    commit="$(pinned "$1" commit)"
    date="$(git -C "$source" show -s --format=%cs HEAD)"
    cat >"$work/$1.changelog.md" <<EOF
# Changelog

## [$2] - $date

### Changed

- $1 $(pinned "$1" version) built from $commit against FSharp.Compiler.Service $fcs_version
EOF
    # From the clone, so its own global.json picks the SDK. Two steps, because `dotnet pack`
    # alone does not compile a project that sets GeneratePackageOnBuild, as the SDK's does.
    (
        cd "$source"
        dotnet build "$3" "${common_args[@]}" "-p:ChangelogFile=$work/$1.changelog.md"
        dotnet pack "$3" --no-build "${common_args[@]}" "-p:ChangelogFile=$work/$1.changelog.md"
    )
}

clone_analyzer FSharp.Analyzers.SDK
pack_with_changelog FSharp.Analyzers.SDK "$sdk_version" \
    src/FSharp.Analyzers.SDK/FSharp.Analyzers.SDK.fsproj
# Packed but not shipped: the MichaelGlass.FSharp.Analyzers suite below needs it on this FCS.
# Its patch is applied only now, after the shipped SDK is packed without it.
git -C "$work/FSharp.Analyzers.SDK" apply "$repo_root/upstream-fcs/FSharp.Analyzers.SDK.Testing.patch"
pack_with_changelog FSharp.Analyzers.SDK "$sdk_version" \
    src/FSharp.Analyzers.SDK.Testing/FSharp.Analyzers.SDK.Testing.fsproj
clone_analyzer G-Research.FSharp.Analyzers
pack_with_changelog G-Research.FSharp.Analyzers "$gresearch_version" \
    src/FSharp.Analyzers/FSharp.Analyzers.fsproj

# The shim bundles FSharpLint.Core, which it builds from source where Paket would put it. The
# clone goes there directly, at the commit the pin names.
shim="$work/FSharpLintAnalyzerShim"
clone_analyzer FSharpLintAnalyzerShim
clone "$(pinned FSharpLintAnalyzerShim fsharpLint.repository)" \
    "$(pinned FSharpLintAnalyzerShim fsharpLint.commit)" \
    "$shim/paket-files/github.com/michaelglass/FSharpLint"
git -C "$shim/paket-files/github.com/michaelglass/FSharpLint" apply "$repo_root/upstream-fcs/FSharpLint.patch"
# ReleaseBuild stops RefStamp from appending a local source ref to the version.
(cd "$shim" && dotnet pack FSharpLintAnalyzerShim.fsproj "${common_args[@]}" \
    "-p:ShimVersion=$shim_version" -p:ReleaseBuild=true)

clone_analyzer MichaelGlass.FSharp.Analyzers
(
    cd "$work/MichaelGlass.FSharp.Analyzers"
    dotnet pack src/MichaelGlass.FSharp.Analyzers/MichaelGlass.FSharp.Analyzers.fsproj \
        "${common_args[@]}" "-p:Version=$michaelglass_version" -p:ReleaseBuild=true
    # Its own suite, on this FCS. The properties go through the environment, where MSBuild also
    # reads them, because a packaging test runs `dotnet pack` itself.
    env "FSharpCoreVersion=$core_version" "AnalyzersSdkVersion=$sdk_version" \
        "RestoreAdditionalProjectSources=$out;$packed" NuGetAudit=false \
        dotnet test -c Release \
        --project tests/MichaelGlass.FSharp.Analyzers.Tests/MichaelGlass.FSharp.Analyzers.Tests.fsproj
)

# --- what was packed is what the pin names ---------------------------------------------------
shipped=()
expect() { # <analyzer id> <version>: the package exists and names its pinned source commit
    local package="$packed/$1.$2.nupkg" commit built_from
    if [ ! -f "$package" ]; then
        echo "expected $1 $2, packed: $(cd "$packed" && echo ./*.nupkg)" >&2
        exit 1
    fi
    commit="$(pinned "$1" commit)"
    built_from="$(nuspec_value "$package" "$1" 'string(//*[local-name()="repository"]/@commit)')"
    if [ "$built_from" != "$commit" ]; then
        echo "$1 $2 says it was built from ${built_from:-no commit}, the pin names $commit" >&2
        exit 1
    fi
    shipped+=("$1 $2")
}
expect FSharp.Analyzers.SDK "$sdk_version"
expect G-Research.FSharp.Analyzers "$gresearch_version"
expect FSharpLintAnalyzerShim "$shim_version"
expect MichaelGlass.FSharp.Analyzers "$michaelglass_version"

# The check restores from one folder, as a consumer restores from the one feed.
cp "$fcs_package" "$core_package" "$packed/"
"$repo_root/scripts/upstream-analyzers-check.sh" "$packed" "$work/check" \
    "$fcs_version" "$sdk_version" "$gresearch_version" "$shim_version" "$michaelglass_version"

for entry in "${shipped[@]}"; do
    cp "$packed/${entry% *}.${entry#* }.nupkg" "$out/"
done
jq --argjson analyzers "$(printf '%s\n' "${shipped[@]}" | jq -R . | jq -s .)" \
    '.shipped += $analyzers' "$out/build-result.json" >"$work/build-result.json"
mv "$work/build-result.json" "$out/build-result.json"
cat "$out/build-result.json"

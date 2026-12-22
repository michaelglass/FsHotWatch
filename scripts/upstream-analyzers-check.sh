#!/usr/bin/env bash
# upstream-analyzers-check: restore the analyzer packages and the FCS they were compiled against
# from one feed, load them in a host on that FCS, and run them over a sample file
# (upstream-fcs/analyzer-check). Fails when an analyzer was compiled against another FCS, does
# not load, throws, or reports nothing (FSHW-60).
#
#   scripts/upstream-analyzers-check.sh <feed: URL or folder> <work dir> \
#       <FCS version> <SDK version> <G-Research version> <shim version> <MichaelGlass version>
#
# The feed serves the packages we build; everything else comes from nuget.org. <work dir> is
# removed first and holds its own empty package cache.
set -euo pipefail

if [ $# -ne 7 ]; then
    echo "usage: $0 <feed> <work dir> <FCS version> <SDK version> <G-Research version> <shim version> <MichaelGlass version>" >&2
    exit 2
fi

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
feed="$1"
rm -rf "$2"
mkdir -p "$2"
# A copy outside the repository, whose Directory.Build.props and package pins are for the
# repository's own FCS.
work="$(cd "$2" && pwd)"
cp "$repo_root"/upstream-fcs/analyzer-check/* "$work/"
cat >"$work/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="michaelglass" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="michaelglass">
      <package pattern="FSharp.Compiler.Service" />
      <package pattern="FSharp.Core" />
      <package pattern="FSharp.Analyzers.SDK" />
      <package pattern="G-Research.FSharp.Analyzers" />
      <package pattern="FSharpLintAnalyzerShim" />
      <package pattern="MichaelGlass.FSharp.Analyzers" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
EOF
export NUGET_PACKAGES="$work/nuget-packages"
cd "$work"
dotnet run --project AnalyzerCheck.fsproj -c Release \
    "-p:FcsVersion=$3" "-p:AnalyzersSdkVersion=$4" "-p:GResearchVersion=$5" "-p:ShimVersion=$6" \
    "-p:MichaelGlassVersion=$7"

#!/usr/bin/env bash
# Run from the repository root with a fresh destination and the desired probes.
set -euo pipefail

if [[ $# -lt 2 ]]; then
    echo "Usage: bash $0 new-directory Hit [Scenario Scaling Write]" >&2
    exit 2
fi
destination=$1
shift
mkdir -- "$destination"
reference=67ae5c72e2e7e1d040b807d49fe1f7eb24c46d8b
git archive "$reference" src Directory.Build.props Directory.Packages.props global.json |
    tar -xf - -C "$destination"

# The original commit lacks some of the workloads. Copy their current
# sources into the snapshot, changing only calls to the incompatible API.
for name in Hit Scenario Scaling Write; do
    project="tools/LoadingCache.${name}Probe"
    mkdir -p "$destination/$project"
    cp "$project"/Program.cs "$project"/*.csproj "$destination/$project/"
done
patch -d "$destination" -p1 -F0 < docs/benchmarks/redesign-20261219/reference.patch

for name in "$@"; do
    case "$name" in
        Hit|Scenario|Scaling|Write) ;;
        *) echo "Unknown probe $name" >&2; exit 2 ;;
    esac
    dotnet build "$destination/tools/LoadingCache.${name}Probe" -c Release -m:1 --disable-build-servers
done

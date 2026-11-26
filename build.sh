#!/usr/bin/env bash
set -euo pipefail

cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

exec dotnet msbuild \
    -p:Platform=x64 \
    -p:Configuration=UnixRelease \
    -t:build_solution \
    -m \
    ./src/BuildTargets/BuildTargets.csproj \
    "$@"

#!/usr/bin/env bash
# Build CustomsCache and zip it in the layout users merge into their game folder:
#   dist/CustomsCache-<version>.zip -> BepInEx/plugins/CustomsCache/CustomsCache.dll
# Needs `dotnet` (on macOS/Linux: nix shell nixpkgs#dotnet-sdk_8). Pass MSBuild
# properties through, e.g. ./package.sh -p:GamePath=/path/to/UNBEATABLE
set -euo pipefail
cd "$(dirname "$0")"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' CustomsCache.csproj)
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
dotnet build -c Release -o "$stage/build" "$@"
mkdir -p "$stage/zip/BepInEx/plugins/CustomsCache" dist
cp "$stage/build/CustomsCache.dll" "$stage/zip/BepInEx/plugins/CustomsCache/"
rm -f "dist/CustomsCache-$version.zip"
(cd "$stage/zip" && zip -qr - BepInEx) > "dist/CustomsCache-$version.zip"
unzip -l "dist/CustomsCache-$version.zip"

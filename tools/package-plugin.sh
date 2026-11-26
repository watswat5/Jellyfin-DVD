#!/usr/bin/env bash
# Builds the plugin and zips the files Jellyfin needs.
# Install: unzip into <jellyfin data dir>/plugins/DvdMenus_<version>/ and restart Jellyfin.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
version="$(grep -oP '(?<=<Version>)[^<]+' "$root/server/Jellyfin.Plugin.DvdMenus/Jellyfin.Plugin.DvdMenus.csproj")"
out="$root/dist"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

dotnet publish "$root/server/Jellyfin.Plugin.DvdMenus" -c Release -o "$stage/publish" --nologo -v q
mkdir -p "$out"
(cd "$stage/publish" && zip -q -j "$out/jellyfin-dvd-menus_${version}.zip" Jellyfin.Plugin.DvdMenus.dll DvdMenus.Core.dll)
echo "Wrote $out/jellyfin-dvd-menus_${version}.zip"

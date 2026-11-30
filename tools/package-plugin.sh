#!/usr/bin/env bash
# Builds the plugin and zips the files Jellyfin needs, with libdvdnav for every platform in native/out.
# Install: unzip into <jellyfin data dir>/plugins/DvdMenus_<version>/ and restart Jellyfin.
#   --require-all-natives   fail unless all five platforms are present (release builds)
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
version="$(grep -oP '(?<=<Version>)[^<]+' "$root/server/Jellyfin.Plugin.DvdMenus/Jellyfin.Plugin.DvdMenus.csproj")"
out="$root/dist"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

missing=()
for rid in linux-x64 linux-arm64 win-x64 osx-arm64 osx-x64; do
    ls "$root/native/out/$rid"/libdvdnav* >/dev/null 2>&1 || missing+=("$rid")
done
if [ ${#missing[@]} -gt 0 ]; then
    if [ "${1:-}" = "--require-all-natives" ]; then
        echo "libdvdnav missing for: ${missing[*]} (native/build-all.sh builds Linux and Windows; macOS needs a Mac)" >&2
        exit 1
    fi
    echo "note: no bundled libdvdnav for ${missing[*]}; those servers need it installed" >&2
fi

dotnet publish "$root/server/Jellyfin.Plugin.DvdMenus" -c Release -o "$stage/publish" --nologo -v q
mkdir -p "$out"
rm -f "$out/jellyfin-dvd-menus_${version}.zip"
files=(Jellyfin.Plugin.DvdMenus.dll DvdMenus.Core.dll dvdmenus-convert.dll)
[ -d "$stage/publish/runtimes" ] && files+=(runtimes)
(cd "$stage/publish" && zip -q -r "$out/jellyfin-dvd-menus_${version}.zip" "${files[@]}")
echo "Wrote $out/jellyfin-dvd-menus_${version}.zip"

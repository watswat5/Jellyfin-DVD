#!/usr/bin/env bash
# Builds libdvdnav, with libdvdread linked in, as one shared library for one platform.
#   native/build.sh <rid>    rid: linux-x64 linux-arm64 win-x64 (in the Docker image, see build-all.sh)
#                                 osx-arm64 osx-x64 (on a Mac with Xcode's command line tools and meson)
# Writes native/out/<rid>/<library> plus the licence and source notice that must ship with it.
# On Windows the file is named .bin, not .dll: Jellyfin tries to load every .dll in a plugin folder as
# a .NET assembly and disables the plugin when one is not.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
rid="${1:?usage: build.sh <rid>}"
# shellcheck source=versions.env
. "$here/versions.env"

case "$rid" in
    linux-x64)   cross=;                              built=libdvdnav.so.4.4.0; name=libdvdnav.so.4;    strip=(strip --strip-unneeded) ;;
    linux-arm64) cross="$here/cross-linux-arm64.ini"; built=libdvdnav.so.4.4.0; name=libdvdnav.so.4;    strip=(aarch64-linux-gnu-strip --strip-unneeded) ;;
    win-x64)     cross="$here/cross-win-x64.ini";     built=libdvdnav-4.dll;    name=libdvdnav-4.bin;   strip=(x86_64-w64-mingw32-strip --strip-unneeded) ;;
    osx-arm64)   cross=;                              built=libdvdnav.4.dylib;  name=libdvdnav.4.dylib; strip=(strip -x) ;;
    osx-x64)     cross="$here/cross-osx-x64.ini";     built=libdvdnav.4.dylib;  name=libdvdnav.4.dylib; strip=(strip -x) ;;
    *) echo "unknown rid: $rid" >&2; exit 1 ;;
esac

work="$here/work/$rid"
cache="$here/work/src"
out="$here/out/$rid"
mkdir -p "$cache"
rm -rf "$work" "$out"
mkdir -p "$work" "$out"

fetch() { # project version sha256
    local file="$1-$2.tar.xz"
    if [ ! -f "$cache/$file" ]; then
        curl -fsSL --retry 3 -o "$cache/$file.part" "https://download.videolan.org/pub/videolan/$1/$2/$file"
        mv "$cache/$file.part" "$cache/$file"
    fi
    if command -v sha256sum >/dev/null; then sum=$(sha256sum "$cache/$file"); else sum=$(shasum -a 256 "$cache/$file"); fi
    [ "${sum%% *}" = "$3" ] || { echo "checksum mismatch for $file" >&2; rm -f "$cache/$file"; exit 1; }
    tar -xJf "$cache/$file" -C "$work"
}
fetch libdvdread "$DVDREAD_VERSION" "$DVDREAD_SHA256"
fetch libdvdnav "$DVDNAV_VERSION" "$DVDNAV_SHA256"

nav="$work/libdvdnav-$DVDNAV_VERSION"
mkdir -p "$nav/subprojects"
mv "$work/libdvdread-$DVDREAD_VERSION" "$nav/subprojects/libdvdread"

# libdvdread goes inside libdvdnav (static), so there is a single file to load. libdvdcss is
# not linked: libdvdread still loads it at run time if the server has it installed.
meson setup "$work/build" "$nav" ${cross:+--cross-file "$cross"} \
    --buildtype=release -Db_ndebug=true \
    -Ddefault_library=shared --force-fallback-for=dvdread \
    -Dlibdvdread:default_library=static -Dlibdvdread:libdvdcss=disabled \
    -Denable_docs=false -Denable_examples=false -Dlibdvdread:enable_docs=false
meson compile -C "$work/build"

cp "$work/build/src/$built" "$out/$name"
"${strip[@]}" "$out/$name"
# Apple Silicon only loads signed code; stripping drops the linker's ad-hoc signature.
case "$rid" in osx-*) codesign --force --sign - "$out/$name" ;; esac
cp "$nav/COPYING" "$out/COPYING"
cat > "$out/SOURCES.txt" <<NOTE
$name is libdvdnav $DVDNAV_VERSION with libdvdread $DVDREAD_VERSION built in, unmodified,
both under the GNU General Public License version 2 or later (see COPYING).

Source code:
  https://download.videolan.org/pub/videolan/libdvdnav/$DVDNAV_VERSION/libdvdnav-$DVDNAV_VERSION.tar.xz
  https://download.videolan.org/pub/videolan/libdvdread/$DVDREAD_VERSION/libdvdread-$DVDREAD_VERSION.tar.xz
Build script: native/build.sh in https://github.com/watswat5/Jellyfin-DVD
NOTE
echo "Wrote $out/$name"

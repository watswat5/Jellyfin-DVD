#!/bin/sh
# Jellyfin keeps plugins in its data volume, which hides anything baked into the image at that
# path. So the plugin ships in /opt/dvdmenus and is copied into the volume on every start, which
# also means updating the image updates the plugin.
set -eu

data="${JELLYFIN_DATA_DIR:-/config}"
version="$(cat /opt/dvdmenus/VERSION)"
target="$data/plugins/DvdMenus_${version}"

if mkdir -p "$data/plugins" 2>/dev/null; then
    for old in "$data"/plugins/DvdMenus_*; do
        [ -d "$old" ] && [ "$old" != "$target" ] && rm -rf "$old"
    done
    mkdir -p "$target"
    cp -f /opt/dvdmenus/plugin/*.dll "$target/"
    # The bundled libdvdnav, when the image has one (runtimes/<rid>/native/).
    if [ -d /opt/dvdmenus/plugin/runtimes ]; then
        cp -rf /opt/dvdmenus/plugin/runtimes "$target/"
    fi
    echo "dvdmenus: plugin ${version} installed in $target"
else
    echo "dvdmenus: cannot write to $data/plugins; the DVD Menus plugin was NOT installed" >&2
fi

exec /jellyfin/jellyfin "$@"

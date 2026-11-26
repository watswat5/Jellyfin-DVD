#!/bin/sh
# Adds the DVD Menus script to a Jellyfin web client folder, so the disc button shows up without
# any extra plugin. Safe to run more than once.
# Usage: patch-web.sh /path/to/jellyfin-web
set -eu

web="${1:?usage: patch-web.sh <jellyfin-web folder>}"
index="$web/index.html"
tag='<script defer src="../DvdMenus/web/dvdmenus.js"></script>'

[ -f "$index" ] || { echo "patch-web: $index not found" >&2; exit 1; }

if grep -q 'DvdMenus/web/dvdmenus.js' "$index"; then
    echo "patch-web: already present in $index"
    exit 0
fi

grep -q '</body>' "$index" || { echo "patch-web: no </body> in $index; web client layout changed?" >&2; exit 1; }

# The path is relative to /web/, so it keeps working behind a reverse proxy with a base URL.
sed -i "s#</body>#${tag}</body>#" "$index"
grep -q 'DvdMenus/web/dvdmenus.js' "$index" || { echo "patch-web: failed to edit $index" >&2; exit 1; }
echo "patch-web: added the DVD Menus script to $index"

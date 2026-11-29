#!/usr/bin/env bash
# Builds the Linux and Windows libraries in Docker. The macOS ones need a Mac (CI does that).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
docker build -q -t dvdmenus-native "$here" >/dev/null
for rid in "${@:-linux-x64 linux-arm64 win-x64}"; do
    for r in $rid; do
        docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$here:/native" dvdmenus-native /native/build.sh "$r"
    done
done

#!/usr/bin/env bash
# Sets up Jellyfin with DVD menus in Docker, from nothing.
#
#   ./install.sh                         asks where your media is
#   ./install.sh --media /srv/media      no questions
#   ./install.sh --media /srv/media --port 8097
#
# Run it again any time (for example after `git pull`) to rebuild and restart with the same
# settings. Your Jellyfin settings and library live in ./data and are kept.
set -euo pipefail

cd "$(dirname "$0")"

media=""
port=""

usage() {
    sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'
}

while [ $# -gt 0 ]; do
    case "$1" in
        --media) media="${2:?--media needs a folder}"; shift 2 ;;
        --port) port="${2:?--port needs a number}"; shift 2 ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
    esac
done

say() { printf '\n==> %s\n' "$*"; }
fail() { printf '\nError: %s\n' "$*" >&2; exit 1; }

# ---------------------------------------------------------------- requirements

command -v docker >/dev/null 2>&1 || fail "Docker is not installed.
Install it first, then run this script again:
  Linux:           https://docs.docker.com/engine/install/
  Windows / macOS: https://docs.docker.com/desktop/"

docker compose version >/dev/null 2>&1 || fail "This Docker has no 'docker compose' command.
Install the Compose plugin: https://docs.docker.com/compose/install/"

docker info >/dev/null 2>&1 || fail "Docker is installed but not usable from this account.
Start Docker (Docker Desktop, or 'sudo systemctl start docker'), or run this script with sudo."

# -------------------------------------------------------------------- settings

# Reads KEY from .env, if there is one.
saved() {
    [ -f .env ] || return 0
    sed -n "s/^$1=//p" .env | tail -n 1
}

[ -n "$media" ] || media="$(saved MEDIA_DIR)"
[ -n "$port" ] || port="$(saved JELLYFIN_PORT)"
[ -n "$port" ] || port=8096

if [ -z "$media" ] || [ "$media" = "/path/to/your/media" ]; then
    [ -t 0 ] || fail "No media folder given. Use: ./install.sh --media /path/to/your/media"
    echo "Which folder holds your films and DVD backups (.iso files or VIDEO_TS folders)?"
    read -r -p "Media folder: " media
fi

media="${media/#\~/$HOME}"
[ -d "$media" ] || fail "'$media' is not a folder on this machine."
media="$(cd "$media" && pwd)"

case "$port" in
    ''|*[!0-9]*) fail "Port must be a number, got '$port'." ;;
esac

config_dir="$(saved CONFIG_DIR)"
cache_dir="$(saved CACHE_DIR)"
tag="$(saved JELLYFIN_TAG)"

cat > .env <<EOF
# Written by install.sh. Edit and run ./install.sh again to apply.
MEDIA_DIR=$media
JELLYFIN_PORT=$port
CONFIG_DIR=${config_dir:-./data/config}
CACHE_DIR=${cache_dir:-./data/cache}
JELLYFIN_TAG=${tag:-12.4}
EOF

# ----------------------------------------------------------------------- build

say "Building the image (the first time takes a few minutes)"
docker compose build

say "Starting Jellyfin"
docker compose up -d

say "Waiting for Jellyfin to finish starting (a first start prepares its database)"
# The plugin's own address is the test: Jellyfin answers other requests with a "still loading"
# page while it starts, so only a real reply from the plugin means everything is up.
reply=""
for _ in $(seq 1 120); do
    reply="$(docker compose exec -T jellyfin curl -fsS http://localhost:8096/DvdMenus/Protocol 2>/dev/null || true)"
    case "$reply" in
        *'"protocol"'*) break ;;
    esac
    reply=""
    sleep 2
done

if [ -z "$reply" ]; then
    docker compose logs --tail 40 jellyfin || true
    if docker compose exec -T jellyfin curl -fsS -o /dev/null http://localhost:8096/System/Info/Public 2>/dev/null; then
        fail "Jellyfin is running, but the DVD Menus plugin does not answer.
Look for lines mentioning DvdMenus in the log above ('docker compose logs jellyfin' shows all of it)."
    fi
    fail "Jellyfin did not come up. The last log lines are above; 'docker compose logs -f' shows more."
fi

case "$reply" in
    *'"available":true'*) plugin="DVD Menus plugin: loaded and ready." ;;
    *) plugin="DVD Menus plugin: loaded, but it reports a problem: $reply" ;;
esac

cat <<EOF

Jellyfin is running.
$plugin

  Open:    http://localhost:$port   (from another device: http://<this machine's address>:$port)
  Media:   $media  is available inside Jellyfin as  /media

Next:
  1. Open the address above and finish Jellyfin's first-run setup.
  2. Add a Movies library and choose the folder /media (or a folder inside it).
  3. Open a DVD item and press the disc button next to Play.

Later:
  Stop:     docker compose down
  Logs:     docker compose logs -f
  Update:   git pull && ./install.sh
EOF

#!/bin/bash
# Launch the co-op copy of Raft v1.04 made by install.sh.
#
#   ./play.sh host [port]
#   ./play.sh join <host ip> [port]
#
# The copied app is found from RAFT_COOP_APP, else from the path install.sh recorded.
set -euo pipefail

APP_NAME="V1.04_Raft_MacUniversal.app"
BIN_NAME="V1.04_Raft_MacUniversal"
DEFAULT_PORT=7777
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

die() {
  echo "ERROR: $1" >&2
  [ $# -gt 1 ] && echo "What to do: $2" >&2
  exit 1
}

usage() {
  cat <<EOF
Usage:
  $0 host [port]              host a game (default port $DEFAULT_PORT)
  $0 join <host ip> [port]    join a host (LAN or VPN address, e.g. Tailscale)
EOF
}

check_port() {
  [[ "$1" =~ ^[0-9]+$ ]] && [ "$1" -ge 1 ] && [ "$1" -le 65535 ] || die "Bad port: $1" "Use a number from 1 to 65535."
}

case "${1:-}" in
  host)
    ROLE=host
    HOST_ADDR="0.0.0.0"
    PORT="${2:-$DEFAULT_PORT}"
    ;;
  join)
    [ -n "${2:-}" ] || { usage; exit 1; }
    ROLE=client
    HOST_ADDR="$2"
    PORT="${3:-$DEFAULT_PORT}"
    ;;
  -h|--help) usage; exit 0 ;;
  *) usage; exit 1 ;;
esac
check_port "$PORT"

APP="${RAFT_COOP_APP:-}"
if [ -z "$APP" ] && [ -f "$SCRIPT_DIR/installed_app_path" ]; then
  APP="$(cat "$SCRIPT_DIR/installed_app_path")"
fi
[ -n "$APP" ] && [ -d "$APP" ] || die "Co-op copy of the game not found." \
  "Run install.sh first, or set RAFT_COOP_APP to the copied $APP_NAME."
[ -f "$APP/Contents/Resources/Data/Managed/CoopMod.dll" ] || die "$APP is not a co-op copy (no CoopMod.dll)." \
  "Run install.sh, then try again."

BIN="$APP/Contents/MacOS/$BIN_NAME"
[ -x "$BIN" ] || chmod +x "$BIN"

GAME_ROOT="$(dirname "$APP")"
OUT="$GAME_ROOT/run_$ROLE.out"

if pgrep -f "$APP/Contents/MacOS/$BIN_NAME" >/dev/null 2>&1; then
  die "This co-op copy is already running." "Quit it first (or: pkill -f \"$APP/Contents/MacOS\")."
fi

echo "Starting Raft co-op as $ROLE (host=$HOST_ADDR port=$PORT)"
echo "  game output: $OUT"
echo "  mod log:     $GAME_ROOT/coop.log"
if [ "$ROLE" = host ]; then
  echo "Tell your friend: ./play.sh join <your LAN or Tailscale IP> $PORT"
fi

cd "$GAME_ROOT"
RAFT_COOP_ROLE="$ROLE" RAFT_COOP_HOST="$HOST_ADDR" RAFT_COOP_PORT="$PORT" \
  nohup "$BIN" > "$OUT" 2>&1 &
echo "Launched (pid $!)."

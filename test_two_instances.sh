#!/bin/bash
# Automated 2-instance co-op test on one Mac. Host and client each run a bot that places a
# foundation through the game's own BlockPlacer.PlaceBlock; the host then removes the
# client's block through BlockPlacer.RemoveBlock. Pass = both FINAL signatures match and
# both sides saw the other's block.
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
HOST_DIR="${1:-$ROOT/game/t_host}"; CLIENT_DIR="${2:-$ROOT/game/t_client}"; PORT="${PORT:-7791}"
export HOST_DIR CLIENT_DIR
BIN="V1.04_Raft_MacUniversal.app/Contents/MacOS/V1.04_Raft_MacUniversal"
DOMAIN=unity.Raft.Raft; KEY="Screenmanager Press alt to display"
OLD=$(defaults read $DOMAIN "$KEY" 2>/dev/null || echo 0)
restore() { [ -n "${KEEP_PREF:-}" ] || defaults write $DOMAIN "$KEY" -int "$OLD"; for d in "$HOST_DIR" "$CLIENT_DIR"; do [ -f "$d/game.pid" ] && kill "$(cat "$d/game.pid")" 2>/dev/null; rm -f "$d/game.pid"; done; }
trap restore EXIT
defaults write $DOMAIN "$KEY" -int 1   # skip the resolution dialog for the test
rm -f "$HOST_DIR/coop.log" "$CLIENT_DIR/coop.log"
ARGS="${SCREEN_ARGS:--screen-fullscreen 0 -screen-width 640 -screen-height 400}"
(cd "$HOST_DIR" && RAFT_COOP_ROLE=host RAFT_COOP_PORT=$PORT RAFT_COOP_AUTOSTART=1 RAFT_COOP_TEST=1 exec "./$BIN" $ARGS) </dev/null >"$HOST_DIR/run.out" 2>&1 & echo $! > "$HOST_DIR/game.pid"
sleep 3
(cd "$CLIENT_DIR" && RAFT_COOP_ROLE=client RAFT_COOP_HOST=127.0.0.1 RAFT_COOP_PORT=$PORT RAFT_COOP_TEST=1 exec "./$BIN" $ARGS) </dev/null >"$CLIENT_DIR/run.out" 2>&1 & echo $! > "$CLIENT_DIR/game.pid"
for i in $(seq 1 ${TEST_TIMEOUT:-180}); do
  sleep 1
  grep -q "TEST ALL DONE" "$HOST_DIR/coop.log" 2>/dev/null && grep -q "TEST ALL DONE" "$CLIENT_DIR/coop.log" 2>/dev/null && break
done
sleep 2
H=$(grep "TEST FINAL" "$HOST_DIR/coop.log" | tail -1); C=$(grep "TEST FINAL" "$CLIENT_DIR/coop.log" | tail -1)
echo "host:   $H"; echo "client: $C"
fail=0
[ -n "$H" ] && [ -n "$C" ] || { echo "FAIL: bot did not finish"; fail=1; }
hs=$(echo "$H" | grep -o "blocks=[0-9]* sig=[0-9a-f]*"); cs=$(echo "$C" | grep -o "blocks=[0-9]* sig=[0-9a-f]*")
[ -n "$hs" ] && [ "$hs" = "$cs" ] && echo "PASS raft identical ($hs)" || { echo "FAIL raft differs"; fail=1; }
for f in "$HOST_DIR/coop.log" "$CLIENT_DIR/coop.log"; do
  grep -q "remote place applied" "$f" && echo "PASS $(basename $(dirname $f)) applied the other's block" || { echo "FAIL $(basename $(dirname $f)) never applied a remote block"; fail=1; }
  grep -q "remoteSeen=True" "$f" && echo "PASS $(basename $(dirname $f)) sees the other player" || { echo "FAIL $(basename $(dirname $f)) no remote player"; fail=1; }
done
grep -q "remote remove applied" "$CLIENT_DIR/coop.log" && echo "PASS client applied host's removal" || { echo "FAIL removal not synced"; fail=1; }
grep -q "snapshot applied" "$CLIENT_DIR/coop.log" && echo "PASS client got host snapshot" || { echo "FAIL no snapshot"; fail=1; }
for f in "$HOST_DIR/coop.log" "$CLIENT_DIR/coop.log"; do
  grep -q "TEST ALL DONE" "$f" || { echo "FAIL $(basename $(dirname $f)) module tests did not finish"; fail=1; }
  grep -o "TEST [A-Za-z]* PASS.*" "$f" | sed "s/^/$(basename $(dirname $f)): /"
  if grep -q "TEST [A-Za-z]* FAIL" "$f"; then grep -o "TEST [A-Za-z]* FAIL.*" "$f" | sed "s/^/$(basename $(dirname $f)): /"; fail=1; fi
done
grep -h "FAIL\|failed\|Exception" "$HOST_DIR/coop.log" "$CLIENT_DIR/coop.log" | head -5
exit $fail

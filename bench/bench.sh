#!/bin/bash
# Benchmarks the co-op mod with two patched copies on one Mac.
#   bench/bench.sh <host copy dir> <client copy dir> [seconds per scenario, default 70]
# Scenarios:
#   solo       host copy alone (mod loaded, listening, no friend)    -> mod overhead baseline
#   coop-idle  host + client connected, nobody acting                -> steady-state cost
#   coop-bots  host + client running the full test bots              -> cost under activity
# Each copy logs a BENCH line every 10 s (RAFT_COOP_BENCH=1). The first window is warm-up and
# is dropped. Results go to bench/results.md (copy to docs/BENCHMARKS.md).
set -uo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
HOST_DIR="$(cd "$1" && pwd)"; CLIENT_DIR="$(cd "$2" && pwd)"; SECS="${3:-70}"
BIN="V1.04_Raft_MacUniversal.app/Contents/MacOS/V1.04_Raft_MacUniversal"
ARGS="-screen-fullscreen 0 -screen-width 640 -screen-height 400"
DOMAIN=unity.Raft.Raft; KEY="Screenmanager Press alt to display"
OLD=$(defaults read $DOMAIN "$KEY" 2>/dev/null || echo 0)
PIDS=()
cleanup() { for p in "${PIDS[@]:-}"; do [ -n "$p" ] && kill "$p" 2>/dev/null; done; PIDS=(); }
trap 'cleanup; [ -n "${KEEP_PREF:-}" ] || defaults write $DOMAIN "$KEY" -int "$OLD"' EXIT
defaults write $DOMAIN "$KEY" -int 1
PORT=7861
launch() { # dir role extra-env...
  local d="$1" role="$2"; shift 2
  (cd "$d" && exec env RAFT_COOP_ROLE=$role RAFT_COOP_HOST=127.0.0.1 RAFT_COOP_PORT=$PORT RAFT_COOP_BENCH=1 "$@" "./$BIN" $ARGS) </dev/null >"$d/run.out" 2>&1 &
  PIDS+=($!)
}
OUT="$HERE/results.raw"; : > "$OUT"
run() { # name, with-client(0/1), test(0/1)
  local name="$1" client="$2" test="$3" t=()
  [ "$test" = 1 ] && t=(RAFT_COOP_TEST=1)
  rm -f "$HOST_DIR/coop.log" "$CLIENT_DIR/coop.log"
  echo "== $name ($SECS s)"
  launch "$HOST_DIR" host RAFT_COOP_AUTOSTART=1 ${t[@]+"${t[@]}"}
  if [ "$client" = 1 ]; then sleep 3; launch "$CLIENT_DIR" client ${t[@]+"${t[@]}"}; fi
  sleep "$SECS"; cleanup; sleep 2
  for side in host client; do
    local f; [ $side = host ] && f="$HOST_DIR/coop.log" || f="$CLIENT_DIR/coop.log"
    [ -f "$f" ] || continue
    grep "BENCH role=" "$f" | grep "scene=MainScene" | tail -n +2 | sed "s/^/$name $side /" >> "$OUT"
  done
  PORT=$((PORT + 1))
}
run solo 0 0
run coop-idle 1 0
run coop-bots 1 1
python3 -I - "$OUT" "$HERE/results.md" <<'PY'
import re, sys, statistics as st, subprocess, platform, datetime
raw, md = sys.argv[1], sys.argv[2]
rows = {}
for line in open(raw):
    name, side = line.split()[:2]
    kv = dict(re.findall(r'(\w[\w/]*)=(\S+)', line))
    rows.setdefault((name, side), []).append(kv)
def med(xs): return st.median(xs) if xs else float('nan')
def sh(c):
    try: return subprocess.run(c, capture_output=True, text=True).stdout.strip()
    except Exception: return 'unknown'
cpu = sh(['sysctl', '-n', 'machdep.cpu.brand_string']); osv = sh(['sw_vers', '-productVersion'])
out = ['# Benchmarks', '',
       f'Run {datetime.date.today()} on {cpu}, macOS {osv}, game under Rosetta 2, two 640x400 windows on one Mac,',
       'loopback TCP. Medians over 10-second windows (first window dropped). The game caps at 120 FPS.',
       'Round trip is measured in game: PING is answered from the main loop, so it includes up to one',
       'frame of waiting on each side (it is an upper bound on what a player feels from the mod, not the wire).', '',
       '| Scenario | Side | FPS | Round trip p50 / p95 (ms) | Upload (KB/s) | Download (KB/s) | Msgs out/s | Windows |',
       '|---|---|---:|---|---:|---:|---:|---:|']
for (name, side), ks in rows.items():
    fps = med([float(k['fps']) for k in ks])
    rt = [k['rtt_ms_p50/p95/max'].split('/') for k in ks if k['rtt_ms_p50/p95/max'] != 'na']
    rtt = f"{med([float(r[0]) for r in rt]):.1f} / {med([float(r[1]) for r in rt]):.1f}" if rt else 'n/a'
    up = med([float(k['out_Bps']) for k in ks]) / 1024; dn = med([float(k['in_Bps']) for k in ks]) / 1024
    mo = med([float(k['out_mps']) for k in ks])
    out.append(f'| {name} | {side} | {fps:.1f} | {rtt} | {up:.2f} | {dn:.2f} | {mo:.1f} | {len(ks)} |')
open(md, 'w').write('\n'.join(out) + '\n')
print('\n'.join(out))
PY

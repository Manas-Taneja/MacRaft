# Benchmarks

Run 2026-12-04 on Apple M5 Pro, macOS 27.0.1, game under Rosetta 2, two 640x400 windows on one Mac,
loopback TCP. Medians over 10-second windows (first window dropped). The game caps at 120 FPS.
Round trip is measured in game: PING is answered from the main loop, so it includes up to one
frame of waiting on each side (it is an upper bound on what a player feels from the mod, not the wire).

| Scenario | Side | FPS | Round trip p50 / p95 (ms) | Upload (KB/s) | Download (KB/s) | Msgs out/s | Windows |
|---|---|---:|---|---:|---:|---:|---:|
| solo | host | 113.8 | n/a | 0.00 | 0.00 | 0.0 | 5 |
| coop-idle | host | 112.2 | 15.2 / 21.2 | 1.31 | 0.71 | 35.2 | 5 |
| coop-idle | client | 115.7 | 16.5 / 17.7 | 0.71 | 1.31 | 29.7 | 5 |
| coop-bots | host | 113.3 | 8.3 / 12.8 | 1.38 | 0.38 | 34.5 | 5 |
| coop-bots | client | 117.0 | 8.3 / 8.7 | 0.31 | 1.37 | 12.5 | 5 |

Scenarios:
- **solo**: the patched game alone, mod loaded and listening. Baseline for the mod's own cost.
- **coop-idle**: host and client connected, nobody acting. Steady-state traffic: player positions
  (20 Hz), item corrections, shark state (15 Hz), health and chest checks, one PING per second.
- **coop-bots**: both in-game test bots running (building, items, chests, crops, cooking, shark,
  a disconnect and reconnect).

## Sync accuracy

From the same automated test (`test_two_instances.sh`), host vs client:

| What | Result |
|---|---|
| Raft blocks after place, remove and reconnect | identical (same count and signature) |
| Floating items, position error on the client | max 0.10–0.24 m across runs |
| Shark position on the client | median about 0.4 m, max under 1 m |
| Chests, crops, cooking stands | converge to the same state on both sides |

Reproduce: `bench/bench.sh <host copy> <client copy> 70`.

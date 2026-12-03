# Raft prototype co-op (Mac)

Two-player online co-op for the **free 2016 itch.io prototype of Raft** (V1.04, Mac Universal,
Unity 5.5). Not for the 2022 Steam game, which already has official co-op.

No game files are included. The installer patches a **copy** of your own game and leaves the
original untouched.

## What is shared

| | |
|---|---|
| Players | See each other on the raft (simple avatar with a "Friend" label) |
| Raft | Placing and removing blocks, block health and repairs; joiners get the host's raft |
| Floating items | Host spawns the debris; pickups disappear for both; dropped items show for both |
| Chests | Shared contents |
| Crops | Planting, growth (host timer), harvest |
| Cooking stands | Start, progress (host timer), take out |
| Shark | One shark (the host's); it can bite either player and either player can spear it |

Inventory, hunger/thirst and saves are per player. The host's save is the world; the joiner's
progress goes to `coop-joined.rgd`.

## Install

You need macOS, the itch.io `V1.04_Raft_MacUniversal.zip` from https://raft.itch.io/raft, and the
.NET SDK (`brew install dotnet`). Both players install the same way.

```bash
git clone <this repo> && cd raft-prototype-coop
./install.sh "<game dir>/V1.04_Raft_MacUniversal.app"     # builds, hash-checks, patches a copy in <game dir>/Raft-Coop
```

## Play

- Host: `./play.sh host` (port 7777), or start the patched game and click **Host** on the main
  menu, then start or load a game.
- Join: `./play.sh join <host IP>`, or **Join** on the main menu with the host's IP.
- Outside one network, use a VPN such as Tailscale and the host's Tailscale IP. There is no relay.

Uninstall: `./install.sh --uninstall "<game dir>/Raft-Coop"`. Log: `<game dir>/Raft-Coop/coop.log`.

## How it works

- `injector/`: a Mono.Cecil tool that inserts static hook calls at the start of game methods
  (listed in `hooks/*.hooks`), passing `this` and the method's arguments.
- `src/CoopMod.cs`: TCP session, raft block sync, avatars, join snapshot, test bot, module API.
- `src/Items.cs`, `src/Stations.cs`, `src/World.cs`: floating items; chests, crops and cooking;
  shark, block health, saves and reconnects.
- Host-authoritative; blocks are addressed by type and raft-local position.

## Tests

`./test_two_instances.sh <host copy dir> <client copy dir>` launches two patched copies on one Mac
with an in-game bot on each side that drives the game's own code (placing blocks, picking up
items, using chests, planting, cooking, shark bites, disconnect and reconnect) and checks the
other side. Last result: all checks pass on 3 consecutive runs (2026-12-04, one Apple Silicon Mac,
loopback).

## Known issues

- Only tested with two copies on one Mac; not yet on two Macs over a real network.
- If both players grab the same floating item within one round trip, both get it.
- Shark meat from a joiner's kill goes to the host.
- The hook's line and bobber are not shown to the other player.
- Barrel contents are rolled per player.
- Mac V1.04 only; the Windows itch builds are v1.05b and are not supported.

## License

MIT, see LICENSE. Raft is by Redbeet Interactive; this project is not affiliated with them.

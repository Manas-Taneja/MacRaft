<h1 align="center">MacRaft</h1>

<p align="center"><b>Play Raft online with a friend. On your Mac. For free.</b><br>
Free two-player co-op for the free Raft prototype: a real Mac app, no Windows, no Steam, no cost.<br>
Build one raft together, share what you fish out of the sea, and keep the shark off each other.</p>

<p align="center">
<a href="https://github.com/Manas-Taneja/MacRaft/releases/latest"><img src="https://img.shields.io/github/v/release/Manas-Taneja/MacRaft?label=download&color=2ea44f" alt="Download"></a>
<img src="https://img.shields.io/badge/price-free-2ea44f" alt="Free">
<img src="https://img.shields.io/badge/runs%20on-Mac-black?logo=apple" alt="Runs on Mac">
<img src="https://img.shields.io/badge/players-2-blue" alt="2 players">
<a href="https://github.com/Manas-Taneja/MacRaft/actions/workflows/ci.yml"><img src="https://github.com/Manas-Taneja/MacRaft/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
<a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-informational" alt="MIT"></a>
</p>

<p align="center"><img src="docs/screenshots/raft.png" width="860" alt="Your friend on the shared raft with a chest, crop plot and cooking stand"></p>

## Why MacRaft

- **Free, all of it.** The Raft prototype is a free download, MacRaft is free and open source, and
  there are no accounts, servers or subscriptions. Two friends can start playing for $0.
- **Made for Mac.** The Steam version of Raft is Windows only. MacRaft is co-op that runs on your Mac
  as a normal app: no Boot Camp, Parallels, CrossOver or cloud gaming. Tested on Apple Silicon
  (through Rosetta 2, which macOS offers to install); the game is a Universal Mac build, so Intel
  Macs should work too.
- **Tiny and safe.** A 400 KB download. It patches a copy of the game, checks every file by
  fingerprint before and after, and never touches your original.

> MacRaft is for the free **itch.io prototype** of Raft (V1.04, Mac), not the 2022 Steam game.
> Fan-made and not affiliated with Redbeet Interactive.

## Play free on your Mac in 3 steps

1. Download the free game: [`V1.04_Raft_MacUniversal.zip`](https://raft.itch.io/raft) and unzip it.
2. Download **[Raft-Coop-v0.1.0-mac.zip](https://github.com/Manas-Taneja/MacRaft/releases/latest)** (400 KB), unzip it,
   double-click **Install Raft Co-op**. It finds the game, checks it and makes a patched copy called
   *Raft Co-op* next to it. Your original game is never changed. If macOS says it
   **"cannot be opened"** or **"Not Opened"**, see [below](#macos-says-cannot-be-opened).
3. Double-click **Play Raft Co-op**. One player clicks **Host** and starts a game (their IP is shown
   on the menu); the other types that IP and clicks **Join**.

Both players install. Not on the same Wi-Fi? Install [Tailscale](https://tailscale.com) on both Macs
and join with the host's Tailscale IP. No accounts, no .NET, nothing to buy, nothing else to download.

### macOS says "cannot be opened"

MacRaft is free and not paid-signed with Apple, so macOS blocks the scripts the first time.
Either fix works:

- **Settings:** click **Done** on the message, open **System Settings → Privacy & Security**,
  scroll down, click **Open Anyway** next to *Install Raft Co-op*, and confirm. Do the same for
  *Play Raft Co-op* the first time you play.
- **Terminal, one line:** paste this, press Return, then double-click the files as normal:
  ```
  xattr -dr com.apple.quarantine ~/Downloads/Raft-Coop-v0.1.0
  ```
  (Change the path if you unzipped somewhere other than Downloads.)

## What you share

| | |
|---|---|
| **Each other** | An animated character walks, runs and jumps where your friend is |
| **The raft** | Building, removing, block damage and repairs; late joiners get the current raft |
| **The sea** | One set of floating debris; whoever grabs an item gets it, and it is gone for both |
| **Storage and food** | Chests, crop plots and cooking stands, with the host's timers |
| **The shark** | One shark. It hunts whoever is in the water, and either of you can spear it |
| **Dropping out** | Reconnects resume the session; a friend who dies is brought back to the host's world |

Each player keeps their own inventory, hunger, thirst and health. The host's save is the world.

<table>
<tr>
<td><img src="docs/screenshots/friend-firstperson.png" alt="Your friend seen in first person"></td>
<td><img src="docs/screenshots/menu.png" alt="Host and Join on the main menu"></td>
</tr>
<tr>
<td align="center">Your friend, from your view</td>
<td align="center">Host and join from the main menu</td>
</tr>
</table>

## Performance

Measured on one Mac (Apple M5 Pro, two copies of the game, loopback). Full method and numbers:
[docs/BENCHMARKS.md](docs/BENCHMARKS.md).

| | Solo | Co-op idle | Co-op busy |
|---|---:|---:|---:|
| Frame rate (cap 120) | 114 | 112–116 | 113–117 |
| Network, host → friend / back | – | 1.3 / 0.7 KB/s | 1.4 / 0.4 KB/s |
| Round trip, in game | – | 16 ms | 8 ms |

Co-op costs no measurable frame rate and about 1–2 KB/s, so it runs on any Mac that runs the game and on any connection.

## Tested, not just tried

Every release is checked by an automated test that runs two real copies of the game with a bot in
each. The bots use the game's own code to build, fish items, fill chests, plant, cook, get bitten,
spear the shark, disconnect and reconnect, and each side checks the other ends up in the same state.
The last run on the release zip itself: **all checks passed**.

```
./test_two_instances.sh <host copy> <client copy>
```

Also played for real on two separate Macs over the internet with Tailscale (December 2026): join,
shared raft, shared items and the friend's character all worked, with no errors in the log.

## Known issues

- Two players grabbing the same floating item within a split second can both get it.
- The hook's rope is not drawn for the other player; barrel contents are rolled per player.
- Shark meat from a kill by the joiner goes to the host.
- Mac V1.04 only. The Windows itch.io build is a different version (V1.05b) and is not supported.

Found something else? [Open an issue](https://github.com/Manas-Taneja/MacRaft/issues/new/choose)
with `coop.log` from the folder that holds *Raft Co-op*.

## How it works

The prototype has no mod loader, so the mod adds hook calls to the game's own code and loads a
companion `CoopMod.dll`. Releases ship that change as a 45 KB binary patch, applied with macOS's
built-in `bspatch` and checked by SHA-256 before and after. Players connect directly over TCP;
the host is the authority. Details: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

```
src/          CoopMod.cs (session, raft, avatars, tests) · Items · Stations · World · FriendModel
hooks/        which game methods are hooked
injector/     Mono.Cecil tool that writes the hooks
packaging/    release builder and the double-click scripts
tools/        glb2rcm.py, model converter
bench/        benchmark runner
```

### Build from source

Needs the .NET SDK (`brew install dotnet`) and the original game.

```bash
./install.sh "<game dir>/V1.04_Raft_MacUniversal.app"         # builds and makes a patched copy in <game dir>/Raft-Coop
./play.sh host | ./play.sh join <ip>                           # launch it
RAFT_APP="<game dir>/V1.04_Raft_MacUniversal.app" packaging/make_release.sh v0.1.0   # release zip
```

## Credits

- Raft prototype by Redbeet Interactive (free on [itch.io](https://raft.itch.io/raft)).
- Friend character: *Animated Human* by [Quaternius](https://quaternius.com), CC0.
- Built with the [Co-op Anything](https://github.com/cranebeaker/coop-anything) playbook.

MIT licensed. See [LICENSE](LICENSE).

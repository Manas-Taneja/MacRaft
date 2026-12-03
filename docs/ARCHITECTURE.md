# Architecture

## How the mod gets into the game

The prototype has no mod loader, and BepInEx does not start on recent macOS (its console layer
looks for `/usr/lib/libSystem.dylib`). So the mod patches the game's own `Assembly-CSharp.dll`:

```mermaid
flowchart LR
  A[Assembly-CSharp.dll<br/>original, SHA-256 pinned] -->|Mono.Cecil injector<br/>hooks/*.hooks| B[Assembly-CSharp.dll<br/>with hook calls]
  C[src/*.cs] -->|Roslyn, against the game's<br/>.NET 2.0 assemblies| D[CoopMod.dll]
  B --> E[patched copy of the app]
  D --> E
  F[assets/ friend model] --> E
```

- The injector inserts `call CoopMod.X.Y(this, args...)` as the first instruction of each hooked
  method. Hooks are prefixes; they cannot skip the original method.
- Releases ship the injector's result as a small bsdiff patch (`packaging/make_release.sh`).
  Players apply it with macOS's own `/usr/bin/bspatch`, and the installer checks the SHA-256 of
  both the input and the output. Developers can run the injector directly (`install.sh`).

## Hooks

| Game method | Hook | Why |
|---|---|---|
| `StartMenuScreen.Start` | `Bootstrap.MenuInit` | Co-op panel on the main menu |
| `GameManager.Awake` | `Bootstrap.Init` | World scene loaded |
| `BlockPlacer.PlaceBlock` | `Hooks.PrePlaceBlock` | Send placed blocks |
| `BlockPlacer.RemoveBlock(Block)` | `Hooks.PreRemoveBlock` | Send removals (axe, shark) |
| `Pickup.PickupItem` | `ItemsHooks.PrePickup` | Pickups of floating items |
| `WaterItemRemover.OnTriggerEnter` | `ItemsHooks.PreWaterRemove` | Tell despawns from pickups |
| `CookingStand.Update` | `StationsHooks.PreStandUpdate` | Host owns cooking timers |
| `Plant.Update` | `StationsHooks.PrePlantUpdate` | Host owns growth timers |

## Session

```mermaid
sequenceDiagram
  participant H as Host
  participant C as Client
  C->>H: TCP connect (port 7777)
  H->>C: HELLO|1|host
  C->>H: HELLO|1|client
  Note over C: loads a new world
  C->>H: READY (4 s after the world loads)
  H->>C: SNAP_BEGIN, SB|block... , SNAP_END
  H->>C: module snapshots (items, stations, world)
  loop every frame
    H-->>C: P| position, item/shark/station updates
    C-->>H: P| position, events
  end
```

- Host-authoritative: the host's world is the truth; client actions are sent as events and the
  host's result wins.
- Blocks have no network id. They are addressed by type and position in raft-local space
  (`globalRaftParent`), because each copy bobs the raft with its own random time offset.
- Every message is one text line; fields are separated by `|`; numbers use the invariant culture.

## Modules

`src/CoopMod.cs` is the core. Any static class in `namespace CoopMod.Modules` with
`public static void Register()` is found by reflection and can add:

- `Handlers[tag]`: message handlers, keyed by the first field;
- `Updaters`: per-frame work while the world is ready;
- `SnapshotWriters`: state sent after the raft snapshot when a client joins;
- `SceneResetters`: cleanup on scene change;
- `Tests`: in-game bot steps that run under `RAFT_COOP_TEST=1`.

| Module | Tag prefix | Syncs |
|---|---|---|
| core | `HELLO READY P B R SB SNAP_* PING PONG` | session, avatars, raft blocks |
| `Items.cs` | `IT_` | floating debris, pickups, drops |
| `Stations.cs` | `ST_` | chests, crop plots, cooking stands |
| `World.cs` | `WD_` | shark, bites, spear hits, block health, death, reconnect |

## The friend's character

`tools/glb2rcm.py` converts a skinned glTF model into a small binary file (`assets/friend.rcm`)
plus its texture, because the game's .NET 2.0 runtime has no JSON or glTF reader.
`src/FriendModel.cs` builds the skinned mesh at runtime and plays the idle, walk, run and jump
clips, picked from the friend's speed. Model: "Animated Human" by Quaternius, CC0.

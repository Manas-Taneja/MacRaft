#!/bin/bash
# Raft Co-op @VERSION@ installer. Double-click to run.
# Finds your Raft V1.04 Mac game, checks it, and makes a patched copy named "Raft Co-op" next
# to it. The original game is never changed. Nothing is downloaded.
set -euo pipefail
cd "$(dirname "$0")"
HERE="$(pwd)"
ORIG_SHA=e65b32a1f03f2373a7a754162ef40b76c0fa78677b690f0aa4de18d922e972fb
PATCHED_SHA=@PATCHED_SHA@
APP_NAME=V1.04_Raft_MacUniversal.app
STATE="$HOME/Library/Application Support/RaftCoop"
xattr -dr com.apple.quarantine "$HERE" 2>/dev/null || true

say() { echo "$*"; }
fail() { osascript -e "display alert \"Raft Co-op install failed\" message \"$1\" as critical" >/dev/null 2>&1 || true; echo "ERROR: $1"; exit 1; }
sha() { shasum -a 256 "$1" | cut -d' ' -f1; }

find_game() {
  for d in "$HOME/Downloads" "$HOME/Desktop" "$HOME/Applications" /Applications "$HOME/Games" "$HOME/Documents" "$HERE/.."; do
    [ -d "$d" ] || continue
    while IFS= read -r a; do
      m="$a/Contents/Resources/Data/Managed"
      [ -f "$m/CoopMod.dll" ] && continue
      [ -f "$m/Assembly-CSharp.dll" ] && [ "$(sha "$m/Assembly-CSharp.dll")" = "$ORIG_SHA" ] && { echo "$a"; return; }
    done < <(find "$d" -maxdepth 4 -name "$APP_NAME" -type d 2>/dev/null)
  done
}

SRC="${1:-}"
[ -n "$SRC" ] || SRC="$(find_game || true)"
if [ -z "$SRC" ]; then
  SRC="$(osascript -e 'POSIX path of (choose file of type {"app"} with prompt "Select V1.04_Raft_MacUniversal (the Raft game from itch.io)")' 2>/dev/null || true)"
  SRC="${SRC%/}"
fi
[ -n "$SRC" ] && [ -d "$SRC" ] || fail "Could not find the game. Download V1.04_Raft_MacUniversal.zip from raft.itch.io/raft, unzip it, and run this again."
M="$SRC/Contents/Resources/Data/Managed"
[ "$(sha "$M/Assembly-CSharp.dll")" = "$ORIG_SHA" ] || fail "This is not the Raft V1.04 Mac build this mod supports."
say "Game: $SRC"

DEST="$(dirname "$SRC")/Raft Co-op"
DST="$DEST/$APP_NAME"
[ ! -d "$DST" ] || [ -f "$DST/Contents/Resources/Data/Managed/CoopMod.dll" ] || fail "$DST exists and is not a Raft Co-op copy. Move it away first."
rm -rf "$DST"; mkdir -p "$DEST"
say "Copying the game ..."
cp -R "$SRC" "$DST"
xattr -dr com.apple.quarantine "$DST" 2>/dev/null || true
chmod +x "$DST/Contents/MacOS/V1.04_Raft_MacUniversal"
DM="$DST/Contents/Resources/Data/Managed"
say "Patching ..."
cp "$DM/Assembly-CSharp.dll" "$DM/Assembly-CSharp.dll.orig"
/usr/bin/bspatch "$DM/Assembly-CSharp.dll.orig" "$DM/Assembly-CSharp.dll" "$HERE/payload/Assembly-CSharp.bspatch"
[ "$(sha "$DM/Assembly-CSharp.dll")" = "$PATCHED_SHA" ] || { rm -rf "$DST"; fail "The patched file did not match. Nothing was installed."; }
cp "$HERE/payload/CoopMod.dll" "$DM/"
rm -rf "$DM/CoopModAssets"; cp -R "$HERE/payload/CoopModAssets" "$DM/CoopModAssets"
mkdir -p "$STATE"; printf '%s\n' "$DST" > "$STATE/app_path"
say "Installed: $DST"
osascript -e 'display dialog "Raft Co-op is installed.\n\nDouble-click \"Play Raft Co-op\". On the main menu, one player clicks Host and starts a game; the other types the host'"'"'s IP and clicks Join." buttons {"OK"} default button 1 with title "Raft Co-op"' >/dev/null 2>&1 || true

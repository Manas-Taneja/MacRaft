#!/bin/bash
# Builds the player release zip (no .NET needed by players).
#   RAFT_APP=<original V1.04_Raft_MacUniversal.app> packaging/make_release.sh <version>
# Output: dist/Raft-Coop-<version>-mac.zip containing CoopMod.dll, the model, and a bsdiff patch
# that turns the game's own Assembly-CSharp.dll (pinned SHA-256) into the hooked one. Players
# apply it with macOS's built-in /usr/bin/bspatch; both input and output hashes are checked.
set -euo pipefail
HERE="$(cd "$(dirname "$0")/.." && pwd)"; VER="${1:?version}"
: "${RAFT_APP:?set RAFT_APP to the original game app}"
ORIG="$RAFT_APP/Contents/Resources/Data/Managed/Assembly-CSharp.dll"
PIN=e65b32a1f03f2373a7a754162ef40b76c0fa78677b690f0aa4de18d922e972fb
[ "$(shasum -a 256 "$ORIG" | cut -d' ' -f1)" = "$PIN" ] || { echo "not the pinned V1.04 game" >&2; exit 1; }
"$HERE/build.sh" >/dev/null
export DOTNET_ROLL_FORWARD=LatestMajor
W="$(mktemp -d)"; trap 'rm -rf "$W"' EXIT
cp "$RAFT_APP/Contents/Resources/Data/Managed/"*.dll "$W/"; cp "$HERE/out/CoopMod.dll" "$W/"
HOOKS=(); for hf in "$HERE"/hooks/*.hooks; do while IFS= read -r l; do l="${l%%#*}"; l="$(echo "$l" | tr -d '[:space:]')"; [ -n "$l" ] && HOOKS+=("$l"); done < "$hf"; done
dotnet "$HERE/out/injector/CoopInjector.dll" "$W/Assembly-CSharp.dll" "$W/patched.dll" "$W/CoopMod.dll" "${HOOKS[@]}" "$W" >/dev/null
uv run -q --with bsdiff4==1.2.6 python -I -c "import bsdiff4,sys; bsdiff4.file_diff(sys.argv[1], sys.argv[2], sys.argv[3])" "$W/Assembly-CSharp.dll" "$W/patched.dll" "$W/Assembly-CSharp.bspatch"
bspatch "$W/Assembly-CSharp.dll" "$W/check.dll" "$W/Assembly-CSharp.bspatch"
cmp "$W/check.dll" "$W/patched.dll"
OUTSHA="$(shasum -a 256 "$W/patched.dll" | cut -d' ' -f1)"
D="$W/Raft-Coop-$VER"; mkdir -p "$D/payload"
cp "$W/CoopMod.dll" "$W/Assembly-CSharp.bspatch" "$D/payload/"
cp -R "$HERE/assets" "$D/payload/CoopModAssets"
printf '%s  Assembly-CSharp.dll (original V1.04)\n%s  Assembly-CSharp.dll (patched)\n' "$PIN" "$OUTSHA" > "$D/payload/SHA256SUMS"
for f in "Install Raft Co-op.command" "Play Raft Co-op.command" "Uninstall Raft Co-op.command"; do cp "$HERE/packaging/$f" "$D/"; chmod +x "$D/$f"; done
cp "$HERE/packaging/READ ME.txt" "$HERE/LICENSE" "$D/"
sed -i '' "s/@PATCHED_SHA@/$OUTSHA/; s/@VERSION@/$VER/" "$D/Install Raft Co-op.command"
mkdir -p "$HERE/dist"; rm -f "$HERE/dist/Raft-Coop-$VER-mac.zip"
(cd "$W" && ditto -c -k --norsrc --noextattr --keepParent "Raft-Coop-$VER" "$HERE/dist/Raft-Coop-$VER-mac.zip")
ls -la "$HERE/dist/Raft-Coop-$VER-mac.zip"; shasum -a 256 "$HERE/dist/Raft-Coop-$VER-mac.zip"

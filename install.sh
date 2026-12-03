#!/bin/bash
# Raft prototype v1.04 (Mac Universal) co-op installer.
#
# Makes a co-op COPY of the game. The original .app is never modified.
#
#   ./install.sh "<path to V1.04_Raft_MacUniversal.app>" [dest dir]
#   ./install.sh --uninstall <dest dir or copied .app>
#
# dest dir defaults to "<parent of app>/Raft-Coop". Running install again over an
# existing co-op copy replaces that copy (update).
set -euo pipefail

# SHA-256 of the pristine Assembly-CSharp.dll in itch.io V1.04_Raft_MacUniversal.zip
# (zip SHA-256 c36663b40f637cef370734001df994f153a3c80ac08acd13ba413a0defa86a5d).
PINNED_ASM_SHA256="e65b32a1f03f2373a7a754162ef40b76c0fa78677b690f0aa4de18d922e972fb"

APP_NAME="V1.04_Raft_MacUniversal.app"
BIN_NAME="V1.04_Raft_MacUniversal"
MANAGED_REL="Contents/Resources/Data/Managed"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
COOP_DLL="${COOP_DLL:-$SCRIPT_DIR/out/CoopMod.dll}"
INJECTOR="$SCRIPT_DIR/out/injector/CoopInjector.dll"
APP_RECORD="$SCRIPT_DIR/installed_app_path"

# Hooks come from hooks/*.hooks next to this script (or the files in COOP_HOOK_FILES):
# one "GameType.Method:CoopMod.Type.Method" per line, '#' starts a comment.
HOOKS=()
HOOK_FILES="${COOP_HOOK_FILES:-$(ls "$SCRIPT_DIR"/hooks/*.hooks 2>/dev/null | tr '\n' ' ')}"
for hf in $HOOK_FILES; do
  while IFS= read -r line; do
    line="${line%%#*}"; line="$(echo "$line" | tr -d '[:space:]')"
    [ -n "$line" ] && HOOKS+=("$line")
  done < "$hf"
done

die() {
  echo "" >&2
  echo "ERROR: $1" >&2
  if [ $# -gt 1 ]; then
    echo "What to do: $2" >&2
  fi
  exit 1
}

usage() {
  cat <<EOF
Usage:
  $0 "<path to $APP_NAME>" [dest dir]
  $0 --uninstall <dest dir or copied $APP_NAME>

Install makes a patched co-op copy in [dest dir] (default: "<parent of app>/Raft-Coop").
The original app is never modified.
EOF
}

sha256_of() {
  shasum -a 256 "$1" | awk '{print $1}'
}

abspath() {
  (cd "$(dirname "$1")" && printf '%s/%s\n' "$(pwd -P)" "$(basename "$1")")
}

# Accepts either the dest dir or the .app inside it; prints the .app path.
resolve_copy() {
  local p="${1%/}"
  if [ -d "$p/$APP_NAME" ]; then
    abspath "$p/$APP_NAME"
  elif [ -d "$p" ] && [ "$(basename "$p")" = "$APP_NAME" ]; then
    abspath "$p"
  else
    return 1
  fi
}

uninstall() {
  local target="${1:-}"
  [ -n "$target" ] || { usage; exit 1; }
  local app
  app="$(resolve_copy "$target")" || die "No $APP_NAME found at: $target" \
    "Pass the folder you installed into (the one holding the co-op copy), or the copied .app itself."
  if [ ! -f "$app/$MANAGED_REL/CoopMod.dll" ]; then
    die "$app has no CoopMod.dll, so it is not a co-op copy. Nothing was deleted." \
      "Point --uninstall at the co-op copy made by install.sh, never at your original game."
  fi
  echo "Deleting co-op copy: $app"
  rm -rf "$app"
  local parent
  parent="$(dirname "$app")"
  rm -f "$parent/coop.log" "$parent"/run_*.out 2>/dev/null || true
  rmdir "$parent" 2>/dev/null || true
  if [ -f "$APP_RECORD" ] && [ "$(cat "$APP_RECORD")" = "$app" ]; then
    rm -f "$APP_RECORD"
  fi
  echo "Done. Your original game was not touched."
}

check_dotnet() {
  export DOTNET_ROOT="${DOTNET_ROOT:-/opt/homebrew/opt/dotnet/libexec}"
  export PATH="$DOTNET_ROOT:$PATH"
  export DOTNET_ROLL_FORWARD=LatestMajor
  if ! command -v dotnet >/dev/null 2>&1; then
    die "dotnet was not found (looked in $DOTNET_ROOT and on PATH)." \
      "Install the .NET SDK (Homebrew: 'brew install dotnet'), or set DOTNET_ROOT to your .NET install, then run this again."
  fi
}

install() {
  local src_in="${1%/}"
  [ -d "$src_in" ] || die "App not found: $src_in" \
    "Pass the path to $APP_NAME from the itch.io V1.04 Mac Universal zip."
  local src
  src="$(abspath "$src_in")"
  [ -f "$src/Contents/MacOS/$BIN_NAME" ] || die "$src does not look like the Raft v1.04 Mac app (no Contents/MacOS/$BIN_NAME)." \
    "Unzip V1.04_Raft_MacUniversal.zip and pass the $APP_NAME inside it."

  local src_asm="$src/$MANAGED_REL/Assembly-CSharp.dll"
  [ -f "$src_asm" ] || die "Missing $src_asm" "Re-extract the game from the original zip."
  [ ! -f "$src/$MANAGED_REL/CoopMod.dll" ] || die "$src already contains CoopMod.dll; it is a co-op copy, not the original." \
    "Pass the untouched original app from the zip."

  local got
  got="$(sha256_of "$src_asm")"
  if [ "$got" != "$PINNED_ASM_SHA256" ]; then
    die "Assembly-CSharp.dll does not match the tested build.
  expected $PINNED_ASM_SHA256
  found    $got" \
      "This mod only supports the itch.io prototype V1.04 Mac Universal. Re-extract V1.04_Raft_MacUniversal.zip (SHA-256 c36663b4...a86a5d) and try again."
  fi
  echo "Game build OK (Assembly-CSharp.dll $got)."

  check_dotnet
  if [ ! -f "$COOP_DLL" ] || [ ! -f "$INJECTOR" ]; then
    echo "Building the mod against your copy of the game ..."
    RAFT_APP="$src" "$SCRIPT_DIR/build.sh" >/dev/null || die "Build failed." "Run RAFT_APP=\"$src\" $SCRIPT_DIR/build.sh to see the error."
  fi

  local dest="${2:-$(dirname "$src")/Raft-Coop}"
  dest="${dest%/}"
  mkdir -p "$dest"
  dest="$(cd "$dest" && pwd -P)"
  local dst="$dest/$APP_NAME"
  [ "$dst" != "$src" ] || die "Destination is the original app." "Pick a different dest dir."
  case "$dest/" in
    "$src/"*) die "Destination is inside the original app." "Pick a dest dir outside $src." ;;
  esac

  if [ -e "$dst" ]; then
    if [ -f "$dst/$MANAGED_REL/CoopMod.dll" ]; then
      echo "Replacing previous co-op copy at $dst"
      rm -rf "$dst"
    else
      die "$dst already exists and is not a co-op copy. Nothing was changed." \
        "Choose an empty dest dir, or move that app away first."
    fi
  fi

  echo "Copying game to $dst ..."
  cp -R "$src" "$dst"
  # Remove the half-made copy if anything below fails.
  trap "echo 'Install failed; removing incomplete copy' >&2; rm -rf '$dst'" ERR

  chmod +x "$dst/Contents/MacOS/$BIN_NAME"

  local managed="$dst/$MANAGED_REL"
  local asm="$managed/Assembly-CSharp.dll"
  cp "$asm" "$asm.orig"
  cp "$COOP_DLL" "$managed/CoopMod.dll"
  rm -rf "$managed/CoopModAssets"
  if [ -d "$SCRIPT_DIR/assets" ]; then cp -R "$SCRIPT_DIR/assets" "$managed/CoopModAssets"; fi

  echo "Injecting hooks ..."
  local tmp="$managed/Assembly-CSharp.dll.coop-tmp"
  if ! dotnet "$INJECTOR" "$asm.orig" "$tmp" "$managed/CoopMod.dll" "${HOOKS[@]}" "$managed"; then
    rm -f "$tmp"
    false
  fi
  mv "$tmp" "$asm"
  trap - ERR

  printf '%s\n' "$dst" > "$APP_RECORD"

  cat <<EOF

Installed co-op copy:
  $dst
Original left untouched:
  $src

Play (both players need this same install):
  Host:  $SCRIPT_DIR/play.sh host [port]        (default port 7777)
  Join:  $SCRIPT_DIR/play.sh join <host ip> [port]
Uninstall:
  $0 --uninstall "$dest"
EOF
}

case "${1:-}" in
  ""|-h|--help) usage; [ -n "${1:-}" ] && exit 0 || exit 1 ;;
  --uninstall) uninstall "${2:-}" ;;
  *) install "$1" "${2:-}" ;;
esac

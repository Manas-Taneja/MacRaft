#!/bin/bash
# Removes the co-op copy of Raft. Your original game and saves are not touched.
P="$HOME/Library/Application Support/RaftCoop/app_path"
APP="$(cat "$P" 2>/dev/null || true)"
if [ -n "$APP" ] && [ -f "$APP/Contents/Resources/Data/Managed/CoopMod.dll" ]; then
  rm -rf "$APP"; rm -f "$(dirname "$APP")/coop.log"; rmdir "$(dirname "$APP")" 2>/dev/null || true
  echo "Removed $APP"
else
  echo "No Raft Co-op copy found."
fi
rm -rf "$HOME/Library/Application Support/RaftCoop"

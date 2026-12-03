#!/bin/bash
# Starts the co-op copy of Raft. Host or join from the panel on the main menu.
P="$HOME/Library/Application Support/RaftCoop/app_path"
APP="$(cat "$P" 2>/dev/null || true)"
if [ -z "$APP" ] || [ ! -d "$APP" ]; then
  osascript -e 'display alert "Raft Co-op is not installed" message "Double-click \"Install Raft Co-op\" first."' >/dev/null 2>&1; exit 1
fi
open -n "$APP"

#!/bin/bash
# Build CoopMod.dll against the game's .NET 2.0/Mono assemblies and build the injector.
set -euo pipefail

if [ -z "${DOTNET_ROOT:-}" ]; then
  if [ -d /opt/homebrew/opt/dotnet/libexec ]; then DOTNET_ROOT=/opt/homebrew/opt/dotnet/libexec
  elif [ -d /usr/local/opt/dotnet/libexec ]; then DOTNET_ROOT=/usr/local/opt/dotnet/libexec
  elif command -v dotnet >/dev/null; then DOTNET_ROOT="$(dirname "$(python3 -c 'import os,sys;print(os.path.realpath(sys.argv[1]))' "$(command -v dotnet)")")"
  else echo "dotnet not found: brew install dotnet" >&2; exit 1; fi
fi
export DOTNET_ROOT
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_ROLL_FORWARD=LatestMajor

# Usage: [RAFT_APP=<path to the ORIGINAL V1.04_Raft_MacUniversal.app>] ./build.sh
HERE="$(cd "$(dirname "$0")" && pwd)"
RAFT_APP="${RAFT_APP:-$HERE/../game/V1.04_Raft_MacUniversal/V1.04_Raft_MacUniversal.app}"
MANAGED="$RAFT_APP/Contents/Resources/Data/Managed"
[ -f "$MANAGED/Assembly-CSharp.dll" ] || { echo "Game not found at $RAFT_APP (set RAFT_APP)" >&2; exit 1; }
[ ! -f "$MANAGED/CoopMod.dll" ] || { echo "$RAFT_APP is a patched copy; point RAFT_APP at the original game" >&2; exit 1; }
CSC="$(ls -d "$DOTNET_ROOT"/sdk/*/Roslyn/bincore/csc.dll 2>/dev/null | sort -V | tail -1)"
[ -n "$CSC" ] || { echo "csc.dll not found under $DOTNET_ROOT/sdk (install the .NET SDK)" >&2; exit 1; }
OUT="${COOP_OUT:-$HERE/out}"
SRC="${COOP_SRC:-$(ls "$HERE"/src/*.cs | tr '\n' ' ')}"

mkdir -p "$OUT"

echo "== compiling CoopMod.dll =="
dotnet "$CSC" -noconfig -nostdlib -target:library -langversion:7.3 -optimize+ \
  -out:"$OUT/CoopMod.dll" \
  -r:"$MANAGED/mscorlib.dll" \
  -r:"$MANAGED/System.dll" \
  -r:"$MANAGED/System.Core.dll" \
  -r:"$MANAGED/UnityEngine.dll" \
  -r:"$MANAGED/Assembly-CSharp.dll" \
  $SRC

echo "== patching CoopMod metadata runtime version v4.0.30319 -> v2.0.50727 =="
python3 - "$OUT/CoopMod.dll" <<'PY'
import sys
p = sys.argv[1]
data = bytearray(open(p, 'rb').read())
old = b'v4.0.30319'
new = b'v2.0.50727'
i = data.find(old)
if i < 0:
    print('metadata version string not found (already 2.0?)')
else:
    data[i:i+len(old)] = new
    open(p, 'wb').write(data)
    print('patched at offset', i)
PY

echo "== building injector =="
[ -n "${SKIP_INJECTOR:-}" ] || dotnet build "$HERE/injector/CoopInjector.csproj" -c Release -o "$OUT/injector" -v quiet

echo "== done =="
ls -la "$OUT"

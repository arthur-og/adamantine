#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
STAGE_DIR="/tmp/adamantine-stage"

"$ROOT_DIR/scripts/build-native.sh"

if [[ -x "$TML_DIR/dotnet/dotnet" && -f "$TML_DIR/tModLoader.dll" ]]; then
  echo "[adamantine] Building Adamantine.tmod using tModLoader bundled .NET 8 + Roslyn..."
  rm -rf "$STAGE_DIR"
  mkdir -p "$STAGE_DIR"
  ln -s "$ROOT_DIR/mod" "$STAGE_DIR/Adamantine"
  (cd "$TML_DIR" && "$TML_DIR/dotnet/dotnet" tModLoader.dll -server -build "$STAGE_DIR/Adamantine" -unsafe true)
  rm -rf "$STAGE_DIR"
  echo "[adamantine] Built -> $HOME/.local/share/Terraria/tModLoader/Mods/Adamantine.tmod"
elif command -v dotnet >/dev/null 2>&1; then
  echo "[adamantine] Building tModLoader mod with system dotnet..."
  dotnet build "$ROOT_DIR/mod/Adamantine.csproj" -c Release "$@"
else
  echo "[adamantine] ERROR: Neither tModLoader ($TML_DIR) nor dotnet SDK found." >&2
  exit 1
fi

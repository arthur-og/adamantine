#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
STAGE_DIR="/tmp/adamantine-stage"
DEST_DIR="$HOME/.local/share/Terraria/tModLoader/Mods"
DEST_TMOD="$DEST_DIR/Adamantine.tmod"

"$ROOT_DIR/scripts/build-native.sh"

if [[ -x "$TML_DIR/dotnet/dotnet" && -f "$TML_DIR/tModLoader.dll" ]]; then
  echo "[adamantine] Building Adamantine.tmod using tModLoader bundled .NET 8 + Roslyn..."
  rm -rf "$STAGE_DIR"
  mkdir -p "$STAGE_DIR/save/Mods" "$DEST_DIR"
  ln -s "$ROOT_DIR/mod" "$STAGE_DIR/Adamantine"
  # Build into an isolated save directory and install atomically so running tModLoader never triggers TML003.
  (cd "$TML_DIR" && "$TML_DIR/dotnet/dotnet" tModLoader.dll -server -build "$STAGE_DIR/Adamantine" -unsafe true -tmlsavedirectory "$STAGE_DIR/save")
  cp -f "$STAGE_DIR/save/Mods/Adamantine.tmod" "$DEST_DIR/Adamantine.tmod.tmp"
  mv -f "$DEST_DIR/Adamantine.tmod.tmp" "$DEST_TMOD"
  rm -rf "$STAGE_DIR"
  echo "[adamantine] Installed atomically -> $DEST_TMOD"
elif command -v dotnet >/dev/null 2>&1; then
  echo "[adamantine] Building tModLoader mod with system dotnet..."
  dotnet build "$ROOT_DIR/mod/Adamantine.csproj" -c Release "$@"
else
  echo "[adamantine] ERROR: Neither tModLoader ($TML_DIR) nor dotnet SDK found." >&2
  exit 1
fi

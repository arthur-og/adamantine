#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROFILES_DIR="$ROOT_DIR/profiles"
LABEL="${1:-capture}"
DURATION="${2:-45}"
STAMP="$(date +%Y%m%d-%H%M%S)"
OUT_BASE="$PROFILES_DIR/${LABEL}-${STAMP}"

if ! command -v dotnet-trace >/dev/null 2>&1; then
  echo "[adamantine] dotnet-trace not found on PATH." >&2
  echo "Install once inside 'nix develop': dotnet tool install --global dotnet-trace" >&2
  echo "Then add \$HOME/.dotnet/tools to PATH." >&2
  exit 1
fi

PID="$(pgrep -f 'tModLoader\.dll' | head -n 1 || true)"
if [[ -z "$PID" ]]; then
  echo "[adamantine] No running tModLoader process found. Launch tModLoader first." >&2
  exit 1
fi

mkdir -p "$PROFILES_DIR"
echo "[adamantine] Recording ${DURATION}s Speedscope trace from tModLoader PID=$PID -> ${OUT_BASE}.speedscope.json"

DUR_HMS="$(printf '%02d:%02d:%02d' $((DURATION/3600)) $(((DURATION%3600)/60)) $((DURATION%60)))"

TRACE_ENV=()
if command -v dotnet >/dev/null 2>&1; then
  TRACE_ENV+=("DOTNET_ROOT=$(dirname "$(readlink -f "$(command -v dotnet)")")")
elif [[ -d /run/current-system/sw/share/nix-ld/lib ]]; then
  TRACE_ENV+=("LD_LIBRARY_PATH=/run/current-system/sw/share/nix-ld/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}")
fi

env "${TRACE_ENV[@]}" dotnet-trace collect \
  --process-id "$PID" \
  --format Speedscope \
  --duration "$DUR_HMS" \
  --output "${OUT_BASE}.nettrace"

echo "[adamantine] Done. Open ${OUT_BASE}.speedscope.json in https://www.speedscope.app/ (Left Heavy view)."

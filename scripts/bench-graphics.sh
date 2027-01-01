#!/usr/bin/env bash
set -euo pipefail

MODE="run"
WITH_STEAM=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --check|check) MODE="check"; shift ;;
        run) MODE="run"; shift ;;
        --with-steam) WITH_STEAM=1; shift ;;
        -h|--help)
            echo "Usage: $0 [run|--check] [--with-steam]"
            echo "  run           Run OpenGL + Vulkan menu benchmarks (uses -nosteam by default)"
            echo "  --check       Print Vulkan/FNA3D readiness and existing benchmark CSV"
            echo "  --with-steam  Enable Steam API via steam-headless (or silent Steam fallback)"
            exit 0
            ;;
        *)
            echo "[adamantine] ERROR: Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
VK_CACHE_DIR="$HOME/.cache/adamantine"
OUT_LOG="$REPO_DIR/profiles/bench-graphics-$(date +%Y%m%d-%H%M%S).log"

print_check() {
    echo "=== Adamantine Graphics Readiness Check ==="
    if command -v vulkaninfo >/dev/null 2>&1; then
        vulkaninfo 2>/dev/null | grep -E 'deviceName|driverName|driverInfo|apiVersion' | head -n 8 || true
    else
        echo "vulkaninfo not installed"
    fi
    echo "--- FNA3D Vulkan env support ---"
    strings "$TML_DIR/Libraries/Native/Linux/libFNA3D.so.0" 2>/dev/null | grep -E '^FNA3D_(FORCE_DRIVER|VULKAN_)' | sort -u || true
    echo "--- Active start-tModLoader.sh Adamantine block ---"
    awk '/^# >>> ADAMANTINE GRAPHICS >>>/,/^# <<< ADAMANTINE GRAPHICS <<</' "$TML_DIR/start-tModLoader.sh" || true
    echo "--- Existing saved in-world benchmarks ---"
    local csv="$HOME/.local/share/Terraria/tModLoader/adamantine-bench.csv"
    if [[ -f "$csv" ]]; then
        cat "$csv"
    else
        echo "(none yet — run '/adamantine bench 300' in-world)"
    fi
}

if [[ "$MODE" == "check" ]]; then
    print_check
    exit 0
fi

if pgrep -f 'dotnet tModLoader.dll$' >/dev/null 2>&1; then
    echo "[adamantine] ERROR: tModLoader is currently running. Close it first to avoid RAM/GPU contention." >&2
    exit 1
fi

mkdir -p "$REPO_DIR/profiles" "$VK_CACHE_DIR"

run_profile() {
    local label="$1"
    shift
    echo "" | tee -a "$OUT_LOG"
    echo ">>> Running menu benchmark: $label <<<" | tee -a "$OUT_LOG"
    (
        cd "$TML_DIR"
        if [[ "$WITH_STEAM" -eq 1 ]]; then
            "$SCRIPT_DIR/with-headless-steam.sh" -- \
                env "$@" ADAMANTINE_BENCH_CLIENT=1 "$TML_DIR/dotnet/dotnet" tModLoader.dll
        else
            env "$@" ADAMANTINE_BENCH_CLIENT=1 "$TML_DIR/dotnet/dotnet" tModLoader.dll -nosteam
        fi
    ) 2>&1 | grep -E 'ADAMANTINE|\[SPIKE\]|Avg:|GC delta:|Memory:|ERROR|Exception|Fatal' | tee -a "$OUT_LOG" || true
}

print_check | tee "$OUT_LOG"

run_profile "OpenGL (mesa_glthread=true, GCConserve=1, GCRetainVM=0)" \
    mesa_glthread=true \
    DOTNET_GCConserveMemory=1 \
    DOTNET_GCRetainVM=0

run_profile "Vulkan (Mailbox=1, PipelineCache, GCConserve=1, GCRetainVM=0)" \
    FNA3D_FORCE_DRIVER=Vulkan \
    FNA3D_VULKAN_FORCE_MAILBOX_VSYNC=1 \
    FNA3D_VULKAN_PIPELINE_CACHE_FILE_NAME="$VK_CACHE_DIR/fna3d-vk-cache.bin" \
    DOTNET_GCConserveMemory=1 \
    DOTNET_GCRetainVM=0

echo "" | tee -a "$OUT_LOG"
echo "[adamantine] Saved menu benchmark log -> $OUT_LOG"
echo "[adamantine] IMPORTANT: menu benchmarks omit in-world Lights RenderTarget2D passes."
echo "[adamantine] Always verify in-world with '/adamantine bench 300' under both OpenGL and Vulkan!"

#!/usr/bin/env bash
set -euo pipefail

# Fully automated headless GPU graphical & performance A/B test suite for Adamantine.
# Runs real tModLoader client inside `gamescope --backend headless` (real GPU, zero window)
# using an isolated `-tmlsavedirectory` so user saves, worlds, and Steam Cloud are NEVER touched.
#
# Usage:
#   ./scripts/autotest-client.sh                  # --quick (5 core scenarios)
#   ./scripts/autotest-client.sh --render           # GPU/tiles/water/camera/zoom (8 scenarios)
#   ./scripts/autotest-client.sh --combat           # bosses 3/7/15, worms, barrages, gore, 50x Blood Moon (9 scenarios)
#   ./scripts/autotest-client.sh --events           # rain, snow, sandstorm, invasions, moons, pillars (11 scenarios)
#   ./scripts/autotest-client.sh --stability        # lighting modes, rapid map, day/dusk, UI, netOffset (7 scenarios)
#   ./scripts/autotest-client.sh --full             # all 42 scenarios
#   ./scripts/autotest-client.sh --scenarios surface_forest,cave_dark,boss_15
#   ./scripts/autotest-client.sh --modpack          # also load user's installed modpack in isolated dir
#   ./scripts/autotest-client.sh --frames 300 --warmup 60 --fresh-world --vulkan

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
USER_TML_SAVE="${USER_TML_SAVE:-$HOME/.local/share/Terraria/tModLoader}"
ISO_SAVE="${ADAMANTINE_AUTOTEST_SAVE:-$HOME/.cache/adamantine-autotest}"

SCENARIOS="quick"
FRAMES=300
WARMUP=60
USE_MODPACK=0
FRESH_WORLD=0
USE_VULKAN=0
FORCE_RUN=0
WIDTH=1920
HEIGHT=1200

while [[ $# -gt 0 ]]; do
    case "$1" in
        --quick) SCENARIOS="quick"; shift ;;
        --render) SCENARIOS="render"; shift ;;
        --combat) SCENARIOS="combat"; shift ;;
        --events) SCENARIOS="events"; shift ;;
        --stability) SCENARIOS="stability"; shift ;;
        --full|--all) SCENARIOS="full"; shift ;;
        --scenarios) SCENARIOS="$2"; shift 2 ;;
        --frames) FRAMES="$2"; shift 2 ;;
        --warmup) WARMUP="$2"; shift 2 ;;
        --modpack) USE_MODPACK=1; shift ;;
        --fresh-world) FRESH_WORLD=1; shift ;;
        --vulkan) USE_VULKAN=1; shift ;;
        --force) FORCE_RUN=1; shift ;;
        --res) WIDTH="${2%x*}"; HEIGHT="${2#*x}"; shift 2 ;;
        -h|--help)
            sed -n '3,14p' "$0"
            exit 0
            ;;
        *)
            echo "[autotest] Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

if ! command -v gamescope >/dev/null 2>&1; then
    echo "[autotest] ERROR: gamescope not found on PATH." >&2
    exit 1
fi

if [[ "$FORCE_RUN" -eq 0 ]] && pgrep -f 'tModLoader\.dll' >/dev/null 2>&1; then
    echo "[autotest] ERROR: tModLoader is currently running. Close it first (or pass --force) to avoid RAM/GPU contention." >&2
    exit 1
fi

TMOD_SRC="$USER_TML_SAVE/Mods/Adamantine.tmod"
if [[ ! -f "$TMOD_SRC" ]]; then
    echo "[autotest] Adamantine.tmod not found; building first..."
    "$SCRIPT_DIR/build-mod.sh"
fi

TS="$(date +%Y%m%d-%H%M%S)"
OUT_DIR="$REPO_DIR/profiles/autotest-$TS"
mkdir -p "$OUT_DIR"

if [[ "$FRESH_WORLD" -eq 1 ]]; then
    rm -rf "$ISO_SAVE/Worlds" "$ISO_SAVE/Players"
fi

# Note: steam-run mounts a fresh --tmpfs /tmp, so ISO_SAVE must live under $HOME (which is bound).
mkdir -p "$ISO_SAVE/Mods" "$ISO_SAVE/Players" "$ISO_SAVE/Worlds"

# Populate isolated Mods/ directory (symlinks for modpack, fresh copy for Adamantine.tmod)
rm -f "$ISO_SAVE/Mods/"*.tmod "$ISO_SAVE/Mods/enabled.json"
cp -f "$TMOD_SRC" "$ISO_SAVE/Mods/Adamantine.tmod"

if [[ "$USE_MODPACK" -eq 1 ]]; then
    if [[ -f "$USER_TML_SAVE/Mods/enabled.json" ]]; then
        cp -f "$USER_TML_SAVE/Mods/enabled.json" "$ISO_SAVE/Mods/enabled.json"
        for f in "$USER_TML_SAVE/Mods/"*.tmod; do
            base="$(basename "$f")"
            [[ "$base" == "Adamantine.tmod" ]] && continue
            ln -sf "$f" "$ISO_SAVE/Mods/$base"
        done
        echo "[autotest] Modpack mode: linked mods from $USER_TML_SAVE/Mods"
    else
        echo '["Adamantine"]' > "$ISO_SAVE/Mods/enabled.json"
    fi
else
    echo '["Adamantine"]' > "$ISO_SAVE/Mods/enabled.json"
fi

# Always write a complete, muted config.json so tModLoader skips Language Select / first-launch dialogs
# and never resets volumes to 1.0.
cat > "$ISO_SAVE/config.json" <<EOF
{
  "Language": "en-US",
  "ResetDefaultUIScale": false,
  "Fullscreen": false,
  "WindowMaximized": false,
  "WindowBorderless": true,
  "DisplayWidth": $WIDTH,
  "DisplayHeight": $HEIGHT,
  "FrameSkipMode": 0,
  "MapEnabled": true,
  "Parallax": 100,
  "VolumeSound": 0.0,
  "VolumeAmbient": 0.0,
  "VolumeMusic": 0.0,
  "ThrottleWhenInactive": false,
  "QuickLaunch": false,
  "SeenFirstLaunchModderWelcomeMessage": true,
  "ShowNewUpdatedModsInfo": false,
  "ShowModMenuNotifications": false,
  "BetaUpgradeWelcomed144": true,
  "WarnedFamilyShareDontShowAgain": true,
  "LastPreviewFreezeNotificationSeen": "2026.10",
  "LastLaunchedVersion": 279,
  "LastLaunchedTModLoaderVersion": "2026.10.3.1",
  "ResourcePacks": []
}
EOF

GFX_ENV=(
    "mesa_glthread=true"
    "DOTNET_GCConserveMemory=1"
    "DOTNET_GCRetainVM=0"
    "SDL_VIDEODRIVER=x11"
    "ADAMANTINE_AUTOTEST=$SCENARIOS"
    "ADAMANTINE_AUTOTEST_FRAMES=$FRAMES"
    "ADAMANTINE_AUTOTEST_WARMUP=$WARMUP"
    "ADAMANTINE_AUTOTEST_OUT=$OUT_DIR"
)

if [[ "$USE_VULKAN" -eq 1 ]]; then
    mkdir -p "$HOME/.cache/adamantine"
    GFX_ENV+=(
        "FNA3D_FORCE_DRIVER=Vulkan"
        "FNA3D_VULKAN_FORCE_MAILBOX_VSYNC=1"
        "FNA3D_VULKAN_PIPELINE_CACHE_FILE_NAME=$HOME/.cache/adamantine/fna3d-vk-cache.bin"
    )
fi

DOTNET_BIN="$TML_DIR/dotnet/dotnet"
[[ ! -x "$DOTNET_BIN" ]] && DOTNET_BIN="$(command -v dotnet)"

echo "[autotest] Launching headless GPU client (gamescope ${WIDTH}x${HEIGHT}, scenarios=$SCENARIOS, frames=$FRAMES, warmup=$WARMUP)..."
echo "[autotest] Isolated save: $ISO_SAVE"
echo "[autotest] Output dir:    $OUT_DIR"

RUNNER=()
if command -v steam-run >/dev/null 2>&1; then
    RUNNER=(steam-run)
fi

cleanup_autotest() {
    pkill -9 -f "tmlsavedirectory $ISO_SAVE" 2>/dev/null || true
    pkill -9 -f "gamescope --backend headless -W $WIDTH -H $HEIGHT" 2>/dev/null || true
}
trap cleanup_autotest EXIT INT TERM

(
    cd "$TML_DIR"
    timeout -k 5 1800 gamescope --backend headless -W "$WIDTH" -H "$HEIGHT" -w "$WIDTH" -h "$HEIGHT" -r 120 -- \
        env "${GFX_ENV[@]}" "${RUNNER[@]}" "$DOTNET_BIN" tModLoader.dll -tmlsavedirectory "$ISO_SAVE" -nosteam
) 2>&1 | tee "$OUT_DIR/run.log" | grep -E '\[Adamantine AutoTest\]|=>|===|---|Scenario|Exception|Fatal' || true

if [[ -f "$OUT_DIR/report.csv" ]]; then
    echo ""
    echo "[autotest] SUCCESS: reports written to $OUT_DIR/report.csv and $OUT_DIR/report.json"
else
    echo ""
    echo "[autotest] WARN: report.csv not found; inspect $OUT_DIR/run.log" >&2
    exit 1
fi

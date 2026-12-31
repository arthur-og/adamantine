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
#   ./scripts/autotest-client.sh --fargo-spirit     # Fargo's Souls 2.0 + Spirit Reforged biome/boss/combat suite
#   ./scripts/autotest-client.sh --journey          # long continuous traversal & mobile combat (4 scenarios, default 900f/~15s)
#   ./scripts/autotest-client.sh --full             # all 42+ scenarios
#   ./scripts/autotest-client.sh --scenarios surface_forest,cave_dark,boss_15
#   ./scripts/autotest-client.sh --modpack          # load user's enabled modpack (incl. Steam Workshop .tmod) in isolated dir
#   ./scripts/autotest-client.sh --modpack --fargo-spirit --trace  # run + collect dotnet-trace Speedscope profile
#   ./scripts/autotest-client.sh --frames 300 --warmup 60 --fresh-world --vulkan --world-size medium --pass-mode ab|adm|van

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
USER_TML_SAVE="${USER_TML_SAVE:-$HOME/.local/share/Terraria/tModLoader}"
WORKSHOP_DIR="${WORKSHOP_DIR:-$HOME/.local/share/Steam/steamapps/workshop/content/1281930}"
ISO_SAVE_CUSTOM="${ADAMANTINE_AUTOTEST_SAVE:-}"

SCENARIOS="quick"
FRAMES=300
WARMUP=60
FRAMES_SET=0
WARMUP_SET=0
USE_MODPACK=0
FRESH_WORLD=0
USE_VULKAN=0
FORCE_RUN=0
ENABLE_TRACE=0
TRACE_SECONDS=0
TRACE_PROFILE=""
PASS_MODE="ab"
WORLD_SIZE=""
TML_TARGET_VER="2026.10"
WIDTH=1920
HEIGHT=1200

while [[ $# -gt 0 ]]; do
    case "$1" in
        --quick) SCENARIOS="quick"; shift ;;
        --render) SCENARIOS="render"; shift ;;
        --combat) SCENARIOS="combat"; shift ;;
        --events) SCENARIOS="events"; shift ;;
        --stability) SCENARIOS="stability"; shift ;;
        --fargo-spirit|--modpack-suite) SCENARIOS="fargo_spirit"; shift ;;
        --journey|--traversal) SCENARIOS="journey"; shift ;;
        --full|--all) SCENARIOS="full"; shift ;;
        --scenarios) SCENARIOS="$2"; shift 2 ;;
        --frames) FRAMES="$2"; FRAMES_SET=1; shift 2 ;;
        --warmup) WARMUP="$2"; WARMUP_SET=1; shift 2 ;;
        --modpack) USE_MODPACK=1; shift ;;
        --fresh-world) FRESH_WORLD=1; shift ;;
        --vulkan) USE_VULKAN=1; shift ;;
        --trace) ENABLE_TRACE=1; shift ;;
        --trace-seconds) ENABLE_TRACE=1; TRACE_SECONDS="$2"; shift 2 ;;
        --trace-profile) ENABLE_TRACE=1; TRACE_PROFILE="$2"; shift 2 ;;
        --pass-mode) PASS_MODE="$2"; shift 2 ;;
        --world-size) WORLD_SIZE="$2"; shift 2 ;;
        --force) FORCE_RUN=1; shift ;;
        --res) WIDTH="${2%x*}"; HEIGHT="${2#*x}"; shift 2 ;;
        -h|--help)
            sed -n '3,19p' "$0"
            exit 0
            ;;
        *)
            echo "[autotest] Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

if [[ "$SCENARIOS" == "journey" ]]; then
    [[ "$FRAMES_SET" -eq 0 ]] && FRAMES=900
    [[ "$WARMUP_SET" -eq 0 ]] && WARMUP=90
fi

if [[ -n "$ISO_SAVE_CUSTOM" ]]; then
    ISO_SAVE="$ISO_SAVE_CUSTOM"
elif [[ "$USE_MODPACK" -eq 1 ]]; then
    ISO_SAVE="$HOME/.cache/adamantine-autotest-modpack"
else
    ISO_SAVE="$HOME/.cache/adamantine-autotest"
fi

if [[ -z "$WORLD_SIZE" ]]; then
    if [[ "$USE_MODPACK" -eq 1 ]]; then
        WORLD_SIZE="medium"
    else
        WORLD_SIZE="small"
    fi
fi

if ! command -v gamescope >/dev/null 2>&1; then
    echo "[autotest] ERROR: gamescope not found on PATH." >&2
    exit 1
fi

if [[ "$FORCE_RUN" -eq 0 ]] && pgrep -f 'tModLoader\.dll' >/dev/null 2>&1; then
    echo "[autotest] ERROR: tModLoader is currently running. Close it first (or pass --force) to avoid RAM/GPU contention." >&2
    exit 1
fi

TMOD_SRC="${ADAMANTINE_AUTOTEST_TMOD:-$USER_TML_SAVE/Mods/Adamantine.tmod}"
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
mkdir -p "$ISO_SAVE/Mods" "$ISO_SAVE/ModConfigs" "$ISO_SAVE/Players" "$ISO_SAVE/Worlds" "$ISO_SAVE/tmp"

# Populate isolated Mods/ directory (symlinks for modpack including Steam Workshop, fresh copy for Adamantine.tmod)
rm -f "$ISO_SAVE/Mods/"*.tmod "$ISO_SAVE/Mods/enabled.json"
cp -f "$TMOD_SRC" "$ISO_SAVE/Mods/Adamantine.tmod"

if [[ "$USE_MODPACK" -eq 1 ]]; then
    if [[ -f "$USER_TML_SAVE/Mods/enabled.json" ]]; then
        cp -f "$USER_TML_SAVE/Mods/enabled.json" "$ISO_SAVE/Mods/enabled.json"
        # Resolve newest compatible .tmod for every enabled mod from Steam Workshop and local Mods/
        python3 - "$USER_TML_SAVE" "$WORKSHOP_DIR" "$ISO_SAVE" "$TML_TARGET_VER" <<'PY'
import glob, json, os, re, shutil, sys

user_save, ws_dir, iso_save, target_ver_s = sys.argv[1:5]
iso_mods = os.path.join(iso_save, "Mods")
iso_cfgs = os.path.join(iso_save, "ModConfigs")
user_mods = os.path.join(user_save, "Mods")
user_cfgs = os.path.join(user_save, "ModConfigs")

tm = re.match(r"^(\d+)\.(\d+)(?:\.(\d+))?", target_ver_s)
max_ver = (int(tm.group(1)), int(tm.group(2)), int(tm.group(3) or 999))

with open(os.path.join(user_mods, "enabled.json"), "r", encoding="utf-8") as f:
    enabled = json.load(f)

def ver_key(path):
    rel = os.path.relpath(path, ws_dir)
    parts = rel.split(os.sep)
    if len(parts) >= 3:
        m = re.match(r"^(\d+)\.(\d+)(?:\.(\d+))?", parts[1])
        if m:
            return (int(m.group(1)), int(m.group(2)), int(m.group(3) or 0))
    return (0, 0, 0)

ws_by_mod = {}
if os.path.isdir(ws_dir):
    for tmod in glob.glob(os.path.join(ws_dir, "*", "**", "*.tmod"), recursive=True):
        name = os.path.basename(tmod)[:-5]
        v = ver_key(tmod)
        if v <= max_ver:
            if name not in ws_by_mod or v > ws_by_mod[name][0]:
                ws_by_mod[name] = (v, tmod)

linked = 0
missing = []
for mod in enabled:
    if mod == "Adamantine":
        continue
    dst = os.path.join(iso_mods, f"{mod}.tmod")
    local_candidate = os.path.join(user_mods, f"{mod}.tmod")
    if mod in ws_by_mod:
        src = ws_by_mod[mod][1]
    elif os.path.isfile(local_candidate):
        src = local_candidate
    else:
        missing.append(mod)
        continue
    if os.path.lexists(dst):
        os.unlink(dst)
    os.symlink(src, dst)
    linked += 1

# Mirror non-Adamantine ModConfigs so modpack behavior matches real gameplay
copied_cfgs = 0
if os.path.isdir(user_cfgs):
    for fn in os.listdir(user_cfgs):
        if fn.startswith("Adamantine_"):
            continue
        src = os.path.join(user_cfgs, fn)
        if os.path.isfile(src):
            shutil.copy2(src, os.path.join(iso_cfgs, fn))
            copied_cfgs += 1

print(f"[autotest] Modpack mode: linked {linked}/{len(enabled) - (1 if 'Adamantine' in enabled else 0)} mods (configs copied: {copied_cfgs})")
if missing:
    print(f"[autotest] WARN: missing enabled mods: {', '.join(missing)}", file=sys.stderr)
PY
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
    "TMPDIR=$ISO_SAVE/tmp"
    "ADAMANTINE_AUTOTEST=$SCENARIOS"
    "ADAMANTINE_AUTOTEST_FRAMES=$FRAMES"
    "ADAMANTINE_AUTOTEST_WARMUP=$WARMUP"
    "ADAMANTINE_AUTOTEST_WORLD_SIZE=$WORLD_SIZE"
    "ADAMANTINE_AUTOTEST_PASS_MODE=$PASS_MODE"
    "ADAMANTINE_AUTOTEST_OUT=$OUT_DIR"
)
[[ -n "${ADAMANTINE_AUTOTEST_PLAYER:-}" ]] && GFX_ENV+=("ADAMANTINE_AUTOTEST_PLAYER=$ADAMANTINE_AUTOTEST_PLAYER")
[[ -n "${ADAMANTINE_AUTOTEST_WORLD:-}" ]] && GFX_ENV+=("ADAMANTINE_AUTOTEST_WORLD=$ADAMANTINE_AUTOTEST_WORLD")
[[ -n "${ADAMANTINE_AUTOTEST_COORD:-}" ]] && GFX_ENV+=("ADAMANTINE_AUTOTEST_COORD=$ADAMANTINE_AUTOTEST_COORD")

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

echo "[autotest] Launching headless GPU client (gamescope ${WIDTH}x${HEIGHT}, scenarios=$SCENARIOS, worldSize=$WORLD_SIZE, passMode=$PASS_MODE, frames=$FRAMES, warmup=$WARMUP)..."
echo "[autotest] Isolated save: $ISO_SAVE"
echo "[autotest] Output dir:    $OUT_DIR"

RUNNER=()
if command -v steam-run >/dev/null 2>&1; then
    RUNNER=(steam-run)
fi

TRACE_PID=""
cleanup_autotest() {
    if [[ -n "$TRACE_PID" ]]; then
        kill -INT "$TRACE_PID" 2>/dev/null || true
        wait "$TRACE_PID" 2>/dev/null || true
    fi
    pkill -9 -f "tmlsavedirectory $ISO_SAVE" 2>/dev/null || true
    pkill -9 -f "gamescope --backend headless -W $WIDTH -H $HEIGHT" 2>/dev/null || true
}
trap cleanup_autotest EXIT INT TERM

if [[ "$ENABLE_TRACE" -eq 1 ]]; then
    DOTNET_TRACE_BIN="$(command -v dotnet-trace || echo "$HOME/.dotnet/tools/dotnet-trace")"
    if [[ ! -x "$DOTNET_TRACE_BIN" ]]; then
        echo "[autotest] WARN: dotnet-trace not found; continuing without trace." >&2
    else
        (
            # Wait until the isolated tModLoader client enters gameplay / autotest warmup
            for _ in $(seq 1 240); do
                if [[ -f "$OUT_DIR/run.log" ]] && grep -q '\[Adamantine AutoTest\] \[1/' "$OUT_DIR/run.log" 2>/dev/null; then
                    break
                fi
                sleep 1
            done
            CLIENT_PID="$(pgrep -f "tModLoader\.dll -tmlsavedirectory $ISO_SAVE" | tail -n 1 || true)"
            if [[ -n "$CLIENT_PID" ]]; then
                TRACE_BASE="$OUT_DIR/modpack-trace"
                DUR_ARG=()
                if [[ "$TRACE_SECONDS" -gt 0 ]]; then
                    DUR_ARG=(--duration "$(printf '%02d:%02d:%02d' $((TRACE_SECONDS/3600)) $(((TRACE_SECONDS%3600)/60)) $((TRACE_SECONDS%60)))")
                fi
                PROF_ARG=()
                if [[ -n "$TRACE_PROFILE" ]]; then
                    PROF_ARG=(--profile "$TRACE_PROFILE")
                fi
                # Prefer system/Nix dotnet runtime (has OpenSSL/libssl wired) over tML's Steam runtime
                # to prevent CryptoNative_EnsureOpenSslInitialized SIGABRT during Speedscope conversion on NixOS.
                TRACE_DOTNET_ROOT="$TML_DIR/dotnet"
                TRACE_RUN=("${RUNNER[@]}")
                TRACE_LD="${LD_LIBRARY_PATH:-}"
                if command -v dotnet >/dev/null 2>&1; then
                    TRACE_DOTNET_ROOT="$(dirname "$(readlink -f "$(command -v dotnet)")")"
                    TRACE_RUN=()
                elif [[ -d /run/current-system/sw/share/nix-ld/lib ]]; then
                    TRACE_LD="/run/current-system/sw/share/nix-ld/lib${TRACE_LD:+:$TRACE_LD}"
                fi
                echo "[autotest] Starting dotnet-trace on PID=$CLIENT_PID (profile=${TRACE_PROFILE:-default}) -> ${TRACE_BASE}.speedscope.json"
                DOTNET_ROOT="$TRACE_DOTNET_ROOT" LD_LIBRARY_PATH="$TRACE_LD" TMPDIR="$ISO_SAVE/tmp" "${TRACE_RUN[@]}" "$DOTNET_TRACE_BIN" collect --process-id "$CLIENT_PID" --format Speedscope "${PROF_ARG[@]}" "${DUR_ARG[@]}" --output "${TRACE_BASE}.nettrace" >"${TRACE_BASE}.log" 2>&1 || true
            else
                echo "[autotest] WARN: could not locate tModLoader PID for dotnet-trace." >&2
            fi
        ) &
        TRACE_PID=$!
    fi
fi

(
    cd "$TML_DIR"
    timeout -k 5 1800 gamescope --backend headless -W "$WIDTH" -H "$HEIGHT" -w "$WIDTH" -h "$HEIGHT" -r 120 -- \
        env "${GFX_ENV[@]}" "${RUNNER[@]}" "$DOTNET_BIN" tModLoader.dll -tmlsavedirectory "$ISO_SAVE" -nosteam
) 2>&1 | tee "$OUT_DIR/run.log" | grep -E '\[Adamantine AutoTest\]|=>|===|---|Scenario|Exception|Fatal|\[Adamantine\]' || true

if [[ -n "$TRACE_PID" ]]; then
    kill -INT "$TRACE_PID" 2>/dev/null || true
    wait "$TRACE_PID" 2>/dev/null || true
    TRACE_PID=""
fi

if [[ -f "$OUT_DIR/report.csv" ]]; then
    echo ""
    echo "[autotest] SUCCESS: reports written to $OUT_DIR/report.csv and $OUT_DIR/report.json"
else
    echo ""
    echo "[autotest] WARN: report.csv not found; inspect $OUT_DIR/run.log" >&2
    exit 1
fi

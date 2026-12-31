#!/usr/bin/env bash
set -euo pipefail

# Versioned Benchmark Registry Runner for Adamantine.
# Runs standalone ZBenchHarness across:
#   - True no-Adamantine baseline ("no-adamantine" — zero Adamantine.tmod loaded)
#   - Every historical Adamantine release (v0.1.0, v0.1.1, v0.1.2, v0.1.3, v0.1.5, v0.1.6) untouched
#   - Current working tree (v2.0-dev)
# Measures BOTH `normal` (10 static/biome/UI/combat scenarios) AND `journey` (4x15s traversal & mobile combat)
# in a single tModLoader launch per version, ingests structured telemetry into benchmarks/history.json,
# and regenerates docs/BENCHMARK_HISTORY.md.
#
# Usage:
#   ./scripts/bench-registry.sh --all                         # Run no-adamantine + all historical versions + current
#   ./scripts/bench-registry.sh --baseline-only               # Re-run pure no-adamantine baseline (e.g. after Terraria/tML update)
#   ./scripts/bench-registry.sh --targets no-adamantine,current
#   ./scripts/bench-registry.sh --suites normal,journey       # Default: normal,journey
#   ./scripts/bench-registry.sh --vanilla-only                # Test without 28-modpack (default: --modpack)
#   ./scripts/bench-registry.sh --rebuild-cache               # Force rebuild cached historical .tmod files

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
USER_TML_SAVE="${USER_TML_SAVE:-$HOME/.local/share/Terraria/tModLoader}"
WORKSHOP_DIR="${WORKSHOP_DIR:-$HOME/.local/share/Steam/steamapps/workshop/content/1281930}"
CACHE_DIR="$HOME/.cache/adamantine-bench-builds"
HISTORY_JSON="$REPO_DIR/benchmarks/history.json"
HISTORY_MD="$REPO_DIR/docs/BENCHMARK_HISTORY.md"

SUITES="normal,journey"
USE_MODPACK=1
TARGETS="all"
REBUILD_CACHE=0
FORCE_RUN=0
WIDTH=1920
HEIGHT=1200
TML_TARGET_VER="2026.10"
NORMAL_FRAMES=""
NORMAL_WARMUP=""
JOURNEY_FRAMES=""
JOURNEY_WARMUP=""

# Ordered version manifest: label:git_rev:ver_idx
declare -a ALL_TARGETS=(
    "no-adamantine:NONE:0"
    "v0.1.0:0eb7986:1"
    "v0.1.1:1a8f205:2"
    "v0.1.2:e966000:3"
    "v0.1.3:986287c:4"
    "v0.1.5:93d2f76:5"
    "v0.1.6:b7b6e53:6"
    "v0.2.0:ff81499:7"
    "v0.2.1:420188e:8"
    "v0.2.2:WORKTREE:99"
)

while [[ $# -gt 0 ]]; do
    case "$1" in
        --all) TARGETS="all"; shift ;;
        --baseline-only) TARGETS="no-adamantine"; shift ;;
        --current-only) TARGETS="v0.2.2"; shift ;;
        --targets) TARGETS="$2"; shift 2 ;;
        --suites) SUITES="$2"; shift 2 ;;
        --modpack) USE_MODPACK=1; shift ;;
        --vanilla-only) USE_MODPACK=0; shift ;;
        --rebuild-cache) REBUILD_CACHE=1; shift ;;
        --force) FORCE_RUN=1; shift ;;
        --normal-frames) NORMAL_FRAMES="$2"; shift 2 ;;
        --normal-warmup) NORMAL_WARMUP="$2"; shift 2 ;;
        --journey-frames) JOURNEY_FRAMES="$2"; shift 2 ;;
        --journey-warmup) JOURNEY_WARMUP="$2"; shift 2 ;;
        -h|--help)
            sed -n '3,22p' "$0"
            exit 0
            ;;
        *)
            echo "[bench-registry] Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

if ! command -v gamescope >/dev/null 2>&1; then
    echo "[bench-registry] ERROR: gamescope not found on PATH." >&2
    exit 1
fi

if [[ "$FORCE_RUN" -eq 0 ]] && pgrep -f 'tModLoader\.dll' >/dev/null 2>&1; then
    echo "[bench-registry] ERROR: tModLoader is currently running. Close it first (or pass --force)." >&2
    exit 1
fi

mkdir -p "$CACHE_DIR" "$REPO_DIR/benchmarks"

DOTNET_BIN="$TML_DIR/dotnet/dotnet"
[[ ! -x "$DOTNET_BIN" ]] && DOTNET_BIN="$(command -v dotnet)"
RUNNER=()
if command -v steam-run >/dev/null 2>&1; then
    RUNNER=(steam-run)
fi

if [[ "$USE_MODPACK" -eq 1 ]]; then
    ISO_SAVE="$HOME/.cache/adamantine-autotest-modpack"
    WORLD_SIZE="medium"
    PACK_MODE="modpack"
else
    ISO_SAVE="$HOME/.cache/adamantine-autotest"
    WORLD_SIZE="small"
    PACK_MODE="vanilla"
fi

CPU_MODEL="$(lscpu 2>/dev/null | awk -F: '/Model name/{gsub(/^[ \t]+/,"",$2); print $2; exit}' || uname -m)"
POWER_PROFILE="$(powerprofilesctl get 2>/dev/null || echo unknown)"
ON_BATTERY=0
for bat in /sys/class/power_supply/BAT*/status; do
    if [[ -f "$bat" ]] && grep -qi 'Discharging' "$bat" 2>/dev/null; then
        ON_BATTERY=1
        break
    fi
done
if [[ "$ON_BATTERY" -eq 1 ]]; then
    PACK_MODE="${PACK_MODE}-battery"
    POWER_PROFILE="${POWER_PROFILE} (battery)"
fi

# Build standalone ZBenchHarness.tmod (always fresh from tools/bench-harness)
HARNESS_TMOD="$CACHE_DIR/ZBenchHarness.tmod"
build_harness() {
    echo "[bench-registry] Building ZBenchHarness.tmod..."
    local stage="/tmp/zbench-stage-$$"
    rm -rf "$stage"
    mkdir -p "$stage/ModSources/ZBenchHarness" "$stage/Mods"
    cp -a "$REPO_DIR/tools/bench-harness/." "$stage/ModSources/ZBenchHarness/"
    (cd "$TML_DIR" && "$DOTNET_BIN" tModLoader.dll -server -build "$stage/ModSources/ZBenchHarness" -unsafe true -tmlsavedirectory "$stage") >/tmp/zbench-build.log 2>&1 || {
        cat /tmp/zbench-build.log >&2
        rm -rf "$stage"
        exit 1
    }
    cp -f "$stage/Mods/ZBenchHarness.tmod" "$HARNESS_TMOD"
    rm -rf "$stage"
    echo "[bench-registry] ZBenchHarness.tmod ready ($(du -h "$HARNESS_TMOD" | cut -f1))"
}

# Build untouched historical or current Adamantine.tmod (with version=99.0.<idx> ONLY in temp build.txt to avoid Workshop shadowing)
build_adamantine_target() {
    local label="$1"
    local rev="$2"
    local ver_idx="$3"
    local out_tmod="$4"

    if [[ "$rev" != "WORKTREE" && "$REBUILD_CACHE" -eq 0 && -f "$out_tmod" ]]; then
        echo "[bench-registry] Using cached $label -> $out_tmod"
        return 0
    fi

    echo "[bench-registry] Building Adamantine target '$label' (rev=$rev)..."
    local wt=""
    local src_root=""
    local stage="/tmp/adm-build-${label}-$$"
    rm -rf "$stage"
    mkdir -p "$stage/ModSources/Adamantine" "$stage/Mods"

    if [[ "$rev" == "WORKTREE" ]]; then
        src_root="$REPO_DIR"
        RUSTFLAGS="-C target-cpu=x86-64" "$REPO_DIR/scripts/build-native.sh" >/tmp/adm-native-${label}.log 2>&1 || {
            cat /tmp/adm-native-${label}.log >&2; rm -rf "$stage"; return 1
        }
        cp -a "$src_root/mod/." "$stage/ModSources/Adamantine/"
    else
        wt="/tmp/adm-wt-${label}-$$"
        git -C "$REPO_DIR" worktree add --detach "$wt" "$rev" >/dev/null 2>&1
        src_root="$wt"
        # Build matching Rust native library from THAT exact commit
        if [[ -f "$wt/native/Cargo.toml" ]]; then
            echo "[bench-registry]   compiling Rust native for $label ($rev)..."
            RUSTFLAGS="-C target-cpu=x86-64" cargo build --release --manifest-path "$wt/native/Cargo.toml" >/tmp/adm-native-${label}.log 2>&1 || {
                cat /tmp/adm-native-${label}.log >&2
                git -C "$REPO_DIR" worktree remove --force "$wt" >/dev/null 2>&1 || true
                rm -rf "$stage"
                return 1
            }
            mkdir -p "$wt/mod/Native"
            if [[ -f "$wt/native/target/release/libadamantine.so" ]]; then
                cp -f "$wt/native/target/release/libadamantine.so" "$wt/mod/Native/libadamantine.so"
            fi
        fi
        cp -a "$wt/mod/." "$stage/ModSources/Adamantine/"
        git -C "$REPO_DIR" worktree remove --force "$wt" >/dev/null 2>&1 || true
    fi

    # Bump version ONLY in temporary build.txt so Steam Workshop's installed Adamantine never shadows the test target
    sed -i "s/^version = .*/version = 99.0.${ver_idx}/" "$stage/ModSources/Adamantine/build.txt"

    echo "[bench-registry]   packaging $label .tmod..."
    (cd "$TML_DIR" && "$DOTNET_BIN" tModLoader.dll -server -build "$stage/ModSources/Adamantine" -unsafe true -tmlsavedirectory "$stage") >/tmp/adm-tmod-${label}.log 2>&1 || {
        echo "[bench-registry] ERROR: failed to compile $label ($rev):" >&2
        tail -n 40 /tmp/adm-tmod-${label}.log >&2
        rm -rf "$stage"
        return 1
    }

    cp -f "$stage/Mods/Adamantine.tmod" "$out_tmod"
    rm -rf "$stage"
    echo "[bench-registry]   built $label -> $out_tmod ($(du -h "$out_tmod" | cut -f1))"
}

populate_isolated_mods() {
    local adm_tmod="$1" # empty string means no-adamantine!
    mkdir -p "$ISO_SAVE/Mods" "$ISO_SAVE/ModConfigs" "$ISO_SAVE/Players" "$ISO_SAVE/Worlds" "$ISO_SAVE/tmp"
    rm -f "$ISO_SAVE/Mods/"*.tmod "$ISO_SAVE/Mods/enabled.json" "$ISO_SAVE/ModConfigs/"Adamantine_*.json
    cp -f "$HARNESS_TMOD" "$ISO_SAVE/Mods/ZBenchHarness.tmod"

    if [[ -n "$adm_tmod" ]]; then
        cp -f "$adm_tmod" "$ISO_SAVE/Mods/Adamantine.tmod"
    fi

    python3 - "$USER_TML_SAVE" "$WORKSHOP_DIR" "$ISO_SAVE" "$TML_TARGET_VER" "$USE_MODPACK" "$([[ -n "$adm_tmod" ]] && echo 1 || echo 0)" <<'PY'
import glob, json, os, re, shutil, sys

user_save, ws_dir, iso_save, target_ver_s, use_modpack, with_adm = sys.argv[1:7]
use_modpack = use_modpack == "1"
with_adm = with_adm == "1"

iso_mods = os.path.join(iso_save, "Mods")
iso_cfgs = os.path.join(iso_save, "ModConfigs")
user_mods = os.path.join(user_save, "Mods")
user_cfgs = os.path.join(user_save, "ModConfigs")

enabled_out = []
if use_modpack and os.path.isfile(os.path.join(user_mods, "enabled.json")):
    tm = re.match(r"^(\d+)\.(\d+)(?:\.(\d+))?", target_ver_s)
    max_ver = (int(tm.group(1)), int(tm.group(2)), int(tm.group(3) or 999))
    with open(os.path.join(user_mods, "enabled.json"), "r", encoding="utf-8") as f:
        user_enabled = json.load(f)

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
            if v <= max_ver and (name not in ws_by_mod or v > ws_by_mod[name][0]):
                ws_by_mod[name] = (v, tmod)

    for mod in user_enabled:
        if mod in ("Adamantine", "ZBenchHarness"):
            continue
        dst = os.path.join(iso_mods, f"{mod}.tmod")
        local_candidate = os.path.join(user_mods, f"{mod}.tmod")
        if mod in ws_by_mod:
            src = ws_by_mod[mod][1]
        elif os.path.isfile(local_candidate):
            src = local_candidate
        else:
            continue
        if os.path.lexists(dst):
            os.unlink(dst)
        os.symlink(src, dst)
        enabled_out.append(mod)

    if os.path.isdir(user_cfgs):
        for fn in os.listdir(user_cfgs):
            if fn.startswith("Adamantine_"):
                continue
            src = os.path.join(user_cfgs, fn)
            if os.path.isfile(src):
                shutil.copy2(src, os.path.join(iso_cfgs, fn))

if with_adm:
    enabled_out.append("Adamantine")
enabled_out.append("ZBenchHarness")

with open(os.path.join(iso_mods, "enabled.json"), "w", encoding="utf-8") as f:
    json.dump(enabled_out, f, indent=2)

print(f"[bench-registry] Isolated mods prepared: {len(enabled_out)} enabled (Adamantine={'ON' if with_adm else 'ABSENT'})")
PY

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
}

cleanup_run() {
    pkill -9 -f "tmlsavedirectory $ISO_SAVE" 2>/dev/null || true
    pkill -9 -f "gamescope --backend headless -W $WIDTH -H $HEIGHT" 2>/dev/null || true
}
trap cleanup_run EXIT INT TERM

run_single_target() {
    local label="$1"
    local rev="$2"
    local ver_idx="$3"

    local adm_tmod=""
    local commit_sha=""
    if [[ "$rev" == "NONE" ]]; then
        commit_sha="none"
    elif [[ "$rev" == "WORKTREE" ]]; then
        commit_sha="$(git -C "$REPO_DIR" rev-parse --short HEAD)+wip"
        adm_tmod="$CACHE_DIR/v2.0-dev-worktree.tmod"
        build_adamantine_target "$label" "$rev" "$ver_idx" "$adm_tmod"
    else
        commit_sha="$rev"
        adm_tmod="$CACHE_DIR/${label}-${rev}.tmod"
        build_adamantine_target "$label" "$rev" "$ver_idx" "$adm_tmod"
    fi

    populate_isolated_mods "$adm_tmod"

    local ts="$(date +%Y%m%d-%H%M%S)"
    local out_dir="$REPO_DIR/profiles/registry-${ts}-${label}"
    mkdir -p "$out_dir"

    local -a gfx_env=(
        "mesa_glthread=true"
        "DOTNET_GCConserveMemory=1"
        "DOTNET_GCRetainVM=0"
        "SDL_VIDEODRIVER=x11"
        "TMPDIR=$ISO_SAVE/tmp"
        "ADAMANTINE_BENCH_HARNESS=$SUITES"
        "ADAMANTINE_BENCH_LABEL=$label"
        "ADAMANTINE_BENCH_COMMIT=$commit_sha"
        "ADAMANTINE_BENCH_WORLD_SIZE=$WORLD_SIZE"
        "ADAMANTINE_BENCH_OUT=$out_dir"
    )
    [[ -n "$NORMAL_FRAMES" ]] && gfx_env+=("ADAMANTINE_BENCH_NORMAL_FRAMES=$NORMAL_FRAMES")
    [[ -n "$NORMAL_WARMUP" ]] && gfx_env+=("ADAMANTINE_BENCH_NORMAL_WARMUP=$NORMAL_WARMUP")
    [[ -n "$JOURNEY_FRAMES" ]] && gfx_env+=("ADAMANTINE_BENCH_JOURNEY_FRAMES=$JOURNEY_FRAMES")
    [[ -n "$JOURNEY_WARMUP" ]] && gfx_env+=("ADAMANTINE_BENCH_JOURNEY_WARMUP=$JOURNEY_WARMUP")

    echo ""
    echo "========================================================================"
    echo "[bench-registry] RUNNING TARGET: $label (commit=$commit_sha, suites=$SUITES, pack=$PACK_MODE)"
    echo "[bench-registry] Output: $out_dir"
    echo "========================================================================"

    (
        cd "$TML_DIR"
        timeout -k 5 1800 gamescope --backend headless -W "$WIDTH" -H "$HEIGHT" -w "$WIDTH" -h "$HEIGHT" -r 120 -- \
            env "${gfx_env[@]}" "${RUNNER[@]}" "$DOTNET_BIN" tModLoader.dll -tmlsavedirectory "$ISO_SAVE" -nosteam
    ) 2>&1 | tee "$out_dir/run.log" | grep -E '\[ZBenchHarness\]|=>|\[Adamantine\]|Exception|Fatal' || true

    cleanup_run

    if [[ ! -f "$out_dir/bench-report.json" ]]; then
        echo "[bench-registry] ERROR: bench-report.json missing for $label! Check $out_dir/run.log" >&2
        return 1
    fi

    python3 "$SCRIPT_DIR/bench-analyze.py" \
        --ingest "$out_dir/bench-report.json" \
        --history "$HISTORY_JSON" \
        --markdown "$HISTORY_MD" \
        --cpu "$CPU_MODEL" \
        --power-profile "$POWER_PROFILE" \
        --pack-mode "$PACK_MODE" \
        --run-dir "$out_dir"
}

build_harness

# Resolve selected targets
declare -a SELECTED=()
if [[ "$TARGETS" == "all" ]]; then
    SELECTED=("${ALL_TARGETS[@]}")
else
    IFS=',' read -ra WANT <<< "$TARGETS"
    for w in "${WANT[@]}"; do
        matched=0
        for entry in "${ALL_TARGETS[@]}"; do
            lbl="${entry%%:*}"
            if [[ "$lbl" == "$w" || ("$w" == "current" && "$entry" == *":WORKTREE:"*) ]]; then
                SELECTED+=("$entry")
                matched=1
                break
            fi
        done
        if [[ "$matched" -eq 0 ]]; then
            echo "[bench-registry] WARN: unknown target '$w', skipping." >&2
        fi
    done
fi

FAILED=()
for entry in "${SELECTED[@]}"; do
    IFS=':' read -r lbl rev vidx <<< "$entry"
    if ! run_single_target "$lbl" "$rev" "$vidx"; then
        echo "[bench-registry] FAILED target: $lbl (continuing remaining targets...)" >&2
        FAILED+=("$lbl")
    fi
done

echo ""
echo "========================================================================"
echo "[bench-registry] FINISHED ${#SELECTED[@]} target(s). History: $HISTORY_JSON"
echo "[bench-registry] Dashboard: $HISTORY_MD"
if [[ "${#FAILED[@]}" -gt 0 ]]; then
    echo "[bench-registry] FAILED TARGETS: ${FAILED[*]}" >&2
    exit 1
fi

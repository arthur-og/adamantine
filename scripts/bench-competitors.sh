#!/usr/bin/env bash
set -euo pipefail

# Head-to-Head Competitor Benchmark Runner for Adamantine.
# Benchmarks Adamantine v0.2.0 against major Steam Workshop performance mods using standalone ZBenchHarness:
#   - no-perf-mod             : Pure baseline (zero performance mods)
#   - NotQuiteNitrate         : Engine optimizer (zero visual loss, default config = all opts ON)
#   - tOptimization           : Audited modular engine optimizer (zero visual loss, Recommended preset = all opts ON)
#   - ClientsideLagPrevention : Destructive visual-skipper (SkipBlack=Always, IgnoreDust/Gore/Rain=IfBossAlive)
#   - LagRemover              : Destructive visual/entity remover (default max: Hide all Dust/Gore/CombatText + KillProjectiles)
#   - Adamantine              : Current build (zero visual loss, default config)
#
# Runs BOTH `normal` (10 scenarios) and `journey` (4x15s = 3,600f) in a single tML boot per target,
# across `vanilla` (no content mods) and/or `modpack` (user's 28-mod pack).
# Results are persisted in benchmarks/competitors.json and rendered to docs/COMPETITOR_BENCHMARKS.md.
#
# Usage:
#   ./scripts/bench-competitors.sh --pack vanilla             # Vanilla Terraria + tML head-to-head
#   ./scripts/bench-competitors.sh --pack modpack             # 28-modpack head-to-head
#   ./scripts/bench-competitors.sh --pack both                # Run both vanilla and 28-modpack
#   ./scripts/bench-competitors.sh --targets no-perf-mod,tOptimization,Adamantine --pack modpack

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
USER_TML_SAVE="${USER_TML_SAVE:-$HOME/.local/share/Terraria/tModLoader}"
WORKSHOP_DIR="${WORKSHOP_DIR:-$HOME/.local/share/Steam/steamapps/workshop/content/1281930}"
COMP_CACHE="$HOME/.cache/adamantine-competitors/downloads/steamapps/workshop/content/1281930"
BUILD_CACHE="$HOME/.cache/adamantine-bench-builds"
COMP_JSON="$REPO_DIR/benchmarks/competitors.json"
COMP_MD="$REPO_DIR/docs/COMPETITOR_BENCHMARKS.md"

PACK_ARG="both"
SUITES="normal,journey"
TARGETS="all"
FORCE_RUN=0
WIDTH=1920
HEIGHT=1200
TML_TARGET_VER="2026.10"

declare -a ALL_TARGETS=(
    "no-perf-mod"
    "NotQuiteNitrate"
    "tOptimization"
    "ClientsideLagPrevention"
    "LagRemover"
    "Adamantine"
)

while [[ $# -gt 0 ]]; do
    case "$1" in
        --pack) PACK_ARG="$2"; shift 2 ;;
        --suites) SUITES="$2"; shift 2 ;;
        --targets) TARGETS="$2"; shift 2 ;;
        --force) FORCE_RUN=1; shift ;;
        -h|--help) sed -n '3,24p' "$0"; exit 0 ;;
        *) echo "[bench-competitors] Unknown option: $1" >&2; exit 2 ;;
    esac
done

if ! command -v gamescope >/dev/null 2>&1; then
    echo "[bench-competitors] ERROR: gamescope not found on PATH." >&2
    exit 1
fi
if [[ "$FORCE_RUN" -eq 0 ]] && pgrep -f 'tModLoader\.dll' >/dev/null 2>&1; then
    echo "[bench-competitors] ERROR: tModLoader is currently running. Close it first (or pass --force)." >&2
    exit 1
fi

mkdir -p "$BUILD_CACHE" "$REPO_DIR/benchmarks"

DOTNET_BIN="$TML_DIR/dotnet/dotnet"
[[ ! -x "$DOTNET_BIN" ]] && DOTNET_BIN="$(command -v dotnet)"
RUNNER=()
if command -v steam-run >/dev/null 2>&1; then
    RUNNER=(steam-run)
fi

CPU_MODEL="$(lscpu 2>/dev/null | awk -F: '/Model name/{gsub(/^[ \t]+/,"",$2); print $2; exit}' || uname -m)"
POWER_PROFILE="$(powerprofilesctl get 2>/dev/null || echo unknown)"
HARNESS_TMOD="$BUILD_CACHE/ZBenchHarness.tmod"

build_harness() {
    echo "[bench-competitors] Building ZBenchHarness.tmod..."
    local stage="/tmp/zbench-comp-$$"
    rm -rf "$stage"
    mkdir -p "$stage/ModSources/ZBenchHarness" "$stage/Mods"
    cp -a "$REPO_DIR/tools/bench-harness/." "$stage/ModSources/ZBenchHarness/"
    (cd "$TML_DIR" && "$DOTNET_BIN" tModLoader.dll -server -build "$stage/ModSources/ZBenchHarness" -unsafe true -tmlsavedirectory "$stage") >/tmp/zbench-comp-build.log 2>&1 || {
        cat /tmp/zbench-comp-build.log >&2; rm -rf "$stage"; exit 1
    }
    cp -f "$stage/Mods/ZBenchHarness.tmod" "$HARNESS_TMOD"
    rm -rf "$stage"
}

resolve_target_tmod() {
    local target="$1"
    case "$target" in
        no-perf-mod) echo "" ;;
        Adamantine) echo "$USER_TML_SAVE/Mods/Adamantine.tmod" ;;
        NotQuiteNitrate) find "$COMP_CACHE/3436253565" -name 'NotQuiteNitrate.tmod' | sort -V | tail -n 1 ;;
        tOptimization) find "$COMP_CACHE/3785078221" -name 'tOptimization.tmod' | sort -V | tail -n 1 ;;
        ClientsideLagPrevention) find "$COMP_CACHE/2954039007" -name 'ClientsideLagPrevention.tmod' | sort -V | tail -n 1 ;;
        LagRemover) find "$COMP_CACHE/2840594640" -name 'LagRemover.tmod' | sort -V | tail -n 1 ;;
        *) echo "" ;;
    esac
}

write_fair_config() {
    local target="$1"
    local cfgs_dir="$2"
    rm -f "$cfgs_dir/"Adamantine_*.json \
          "$cfgs_dir/"NotQuiteNitrate_*.json \
          "$cfgs_dir/"tOptimization_*.json \
          "$cfgs_dir/"ClientsideLagPrevention_*.json \
          "$cfgs_dir/"LagRemover_*.json

    case "$target" in
        ClientsideLagPrevention)
            # Fair active boss-fight configuration (SkipBlack always ON; Dust/Gore/Rain disabled during bosses; CombatText preserved)
            cat > "$cfgs_dir/ClientsideLagPrevention_ClientsideLagPreventionConfig.json" <<'EOF'
{
  "SkipBlack": "Always",
  "IgnoreDust": "IfBossAlive",
  "IgnoreCombatText": "Never",
  "IgnoreGore": "IfBossAlive",
  "IgnoreRain": "IfBossAlive",
  "ShowCompatibilityWarnings": false
}
EOF
            ;;
        NotQuiteNitrate)
            # All core optimizations are always enabled; keep cosmetic extra liquid slope pass OFF (default)
            cat > "$cfgs_dir/NotQuiteNitrate_Config.json" <<'EOF'
{
  "BetterLiquidSlopes": false
}
EOF
            ;;
        tOptimization)
            # Official Recommended preset for all available profiles (default)
            ;;
        LagRemover)
            # Official default config (already maximum: Hide all Gore/Dust/CombatText + KillProjectiles + RemoveSentries)
            ;;
        Adamantine)
            # Official default config (zero visual loss, MasterEnabled=true, BossAutoBoost=true, Governor=true)
            ;;
    esac
}

prepare_iso_save() {
    local pack_mode="$1"
    local target="$2"
    local iso_save="$3"
    local target_tmod="$4"

    mkdir -p "$iso_save/Mods" "$iso_save/ModConfigs" "$iso_save/Players" "$iso_save/Worlds" "$iso_save/tmp"
    rm -f "$iso_save/Mods/"*.tmod "$iso_save/Mods/enabled.json"
    cp -f "$HARNESS_TMOD" "$iso_save/Mods/ZBenchHarness.tmod"

    if [[ -n "$target_tmod" ]]; then
        if [[ ! -f "$target_tmod" ]]; then
            echo "[bench-competitors] ERROR: missing .tmod for '$target': $target_tmod" >&2
            return 1
        fi
        cp -f "$target_tmod" "$iso_save/Mods/${target}.tmod"
    fi

    python3 - "$USER_TML_SAVE" "$WORKSHOP_DIR" "$iso_save" "$TML_TARGET_VER" "$pack_mode" "$target" <<'PY'
import glob, json, os, re, shutil, sys

user_save, ws_dir, iso_save, target_ver_s, pack_mode, target = sys.argv[1:7]
iso_mods = os.path.join(iso_save, "Mods")
iso_cfgs = os.path.join(iso_save, "ModConfigs")
user_mods = os.path.join(user_save, "Mods")
user_cfgs = os.path.join(user_save, "ModConfigs")

PERF_MODS = {"Adamantine", "NotQuiteNitrate", "tOptimization", "ClientsideLagPrevention", "LagRemover", "HighFPSSupport", "ZBenchHarness"}
enabled_out = []

if pack_mode == "modpack" and os.path.isfile(os.path.join(user_mods, "enabled.json")):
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
        if mod in PERF_MODS:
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
            if any(fn.startswith(p + "_") for p in PERF_MODS):
                continue
            src = os.path.join(user_cfgs, fn)
            if os.path.isfile(src):
                shutil.copy2(src, os.path.join(iso_cfgs, fn))

if target != "no-perf-mod":
    enabled_out.append(target)
enabled_out.append("ZBenchHarness")

with open(os.path.join(iso_mods, "enabled.json"), "w", encoding="utf-8") as f:
    json.dump(enabled_out, f, indent=2)

print(f"[bench-competitors] Isolated {pack_mode} prepared: {len(enabled_out)} mods (perf={target})")
PY

    write_fair_config "$target" "$iso_save/ModConfigs"

    cat > "$iso_save/config.json" <<EOF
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

CUR_ISO=""
cleanup_run() {
    [[ -n "$CUR_ISO" ]] && pkill -9 -f "tmlsavedirectory $CUR_ISO" 2>/dev/null || true
    pkill -9 -f "gamescope --backend headless -W $WIDTH -H $HEIGHT" 2>/dev/null || true
}
trap cleanup_run EXIT INT TERM

run_target() {
    local pack_mode="$1"
    local target="$2"
    local iso_save world_size
    if [[ "$pack_mode" == "modpack" ]]; then
        iso_save="$HOME/.cache/adamantine-autotest-modpack"
        world_size="medium"
    else
        iso_save="$HOME/.cache/adamantine-autotest"
        world_size="small"
    fi
    CUR_ISO="$iso_save"

    local target_tmod
    target_tmod="$(resolve_target_tmod "$target")"
    prepare_iso_save "$pack_mode" "$target" "$iso_save" "$target_tmod"

    local ts="$(date +%Y%m%d-%H%M%S)"
    local out_dir="$REPO_DIR/profiles/comp-${ts}-${pack_mode}-${target}"
    mkdir -p "$out_dir"

    local -a gfx_env=(
        "mesa_glthread=true"
        "DOTNET_GCConserveMemory=1"
        "DOTNET_GCRetainVM=0"
        "SDL_VIDEODRIVER=x11"
        "TMPDIR=$iso_save/tmp"
        "ADAMANTINE_BENCH_HARNESS=$SUITES"
        "ADAMANTINE_BENCH_LABEL=$target"
        "ADAMANTINE_BENCH_COMMIT=$pack_mode"
        "ADAMANTINE_BENCH_WORLD_SIZE=$world_size"
        "ADAMANTINE_BENCH_OUT=$out_dir"
    )

    echo ""
    echo "========================================================================"
    echo "[bench-competitors] RUNNING: pack=$pack_mode | target=$target | suites=$SUITES"
    echo "[bench-competitors] Output:  $out_dir"
    echo "========================================================================"

    (
        cd "$TML_DIR"
        timeout -k 5 1800 gamescope --backend headless -W "$WIDTH" -H "$HEIGHT" -w "$WIDTH" -h "$HEIGHT" -r 120 -- \
            env "${gfx_env[@]}" "${RUNNER[@]}" "$DOTNET_BIN" tModLoader.dll -tmlsavedirectory "$iso_save" -nosteam
    ) 2>&1 | tee "$out_dir/run.log" | grep -E '\[ZBenchHarness\]|=>|\[Adamantine\]|\[tOptimization\]|\[NotQuiteNitrate\]|\[ClientsideLagPrevention\]|\[LagRemover\]|Exception|Fatal' || true

    cleanup_run

    if [[ ! -f "$out_dir/bench-report.json" ]]; then
        echo "[bench-competitors] ERROR: bench-report.json missing for $pack_mode/$target! Inspect $out_dir/run.log" >&2
        return 1
    fi

    python3 "$SCRIPT_DIR/bench-competitors-analyze.py" \
        --ingest "$out_dir/bench-report.json" \
        --history "$COMP_JSON" \
        --markdown "$COMP_MD" \
        --cpu "$CPU_MODEL" \
        --power-profile "$POWER_PROFILE" \
        --pack-mode "$pack_mode" \
        --run-dir "$out_dir"
}

build_harness

declare -a PACKS=()
if [[ "$PACK_ARG" == "both" ]]; then
    PACKS=("vanilla" "modpack")
else
    IFS=',' read -ra PACKS <<< "$PACK_ARG"
fi

declare -a SELECTED=()
if [[ "$TARGETS" == "all" ]]; then
    SELECTED=("${ALL_TARGETS[@]}")
else
    IFS=',' read -ra SELECTED <<< "$TARGETS"
fi

FAILED=()
for pk in "${PACKS[@]}"; do
    for tgt in "${SELECTED[@]}"; do
        if ! run_target "$pk" "$tgt"; then
            echo "[bench-competitors] FAILED: $pk/$tgt (continuing...)" >&2
            FAILED+=("$pk/$tgt")
        fi
    done
done

echo ""
echo "========================================================================"
echo "[bench-competitors] DONE. Ledger: $COMP_JSON | Report: $COMP_MD"
if [[ "${#FAILED[@]}" -gt 0 ]]; then
    echo "[bench-competitors] FAILED: ${FAILED[*]}" >&2
    exit 1
fi

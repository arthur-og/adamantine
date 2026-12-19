#!/usr/bin/env bash
set -euo pipefail

MODE="${1:-opengl}"
TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
LAUNCHER="$TML_DIR/start-tModLoader.sh"
BACKUP="$TML_DIR/start-tModLoader.sh.adamantine.bak"
VK_CACHE_DIR="$HOME/.cache/adamantine"

if [[ ! -f "$LAUNCHER" ]]; then
    echo "[adamantine] ERROR: tModLoader launcher not found at $LAUNCHER" >&2
    exit 1
fi

if [[ ! -f "$BACKUP" ]]; then
    cp -p "$LAUNCHER" "$BACKUP"
    echo "[adamantine] Backed up original launcher -> $BACKUP"
fi

# Strip any previous Adamantine block
TMP_FILE="$(mktemp)"
awk '
    /^# >>> ADAMANTINE GRAPHICS >>>$/ { skip=1; next }
    /^# <<< ADAMANTINE GRAPHICS <<<$/ { skip=0; next }
    !skip { print }
' "$LAUNCHER" > "$TMP_FILE"

case "$MODE" in
    vulkan)
        mkdir -p "$VK_CACHE_DIR"
        OUT_FILE="$(mktemp)"
        awk -v cache_file="$VK_CACHE_DIR/fna3d-vk-cache.bin" '
            /^\.\/LaunchUtils\/ScriptCaller\.sh/ && !inserted {
                print "# >>> ADAMANTINE GRAPHICS >>>"
                print "export FNA3D_FORCE_DRIVER=\"${FNA3D_FORCE_DRIVER:-Vulkan}\""
                print "export FNA3D_VULKAN_FORCE_MAILBOX_VSYNC=\"${FNA3D_VULKAN_FORCE_MAILBOX_VSYNC:-1}\""
                print "export FNA3D_VULKAN_PIPELINE_CACHE_FILE_NAME=\"${FNA3D_VULKAN_PIPELINE_CACHE_FILE_NAME:-" cache_file "}\""
                print "export DOTNET_GCConserveMemory=\"${DOTNET_GCConserveMemory:-1}\""
                print "export DOTNET_GCRetainVM=\"${DOTNET_GCRetainVM:-0}\""
                print "# <<< ADAMANTINE GRAPHICS <<<"
                inserted=1
            }
            { print }
        ' "$TMP_FILE" > "$OUT_FILE"
        mv "$OUT_FILE" "$LAUNCHER"
        chmod +x "$LAUNCHER"
        rm -f "$TMP_FILE"
        echo "[adamantine] Enabled Vulkan + Mailbox VSync + pipeline cache + GC=1 in $LAUNCHER"
        echo "[adamantine] Note: test in-world with /adamantine bench 300 (Lights may regress under FNA3D Vulkan)."
        ;;
    opengl)
        OUT_FILE="$(mktemp)"
        awk '
            /^\.\/LaunchUtils\/ScriptCaller\.sh/ && !inserted {
                print "# >>> ADAMANTINE GRAPHICS >>>"
                print "export mesa_glthread=\"${mesa_glthread:-true}\""
                print "export DOTNET_GCConserveMemory=\"${DOTNET_GCConserveMemory:-1}\""
                print "export DOTNET_GCRetainVM=\"${DOTNET_GCRetainVM:-0}\""
                print "# <<< ADAMANTINE GRAPHICS <<<"
                inserted=1
            }
            { print }
        ' "$TMP_FILE" > "$OUT_FILE"
        mv "$OUT_FILE" "$LAUNCHER"
        chmod +x "$LAUNCHER"
        rm -f "$TMP_FILE"
        echo "[adamantine] Enabled OpenGL + mesa_glthread + GC=1 tuning in $LAUNCHER"
        ;;
    vanilla)
        mv "$TMP_FILE" "$LAUNCHER"
        chmod +x "$LAUNCHER"
        echo "[adamantine] Restored vanilla OpenGL default (no env overrides) in $LAUNCHER"
        ;;
    *)
        rm -f "$TMP_FILE"
        echo "Usage: $0 [opengl|vulkan|vanilla]" >&2
        exit 1
        ;;
esac

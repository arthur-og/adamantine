#!/usr/bin/env bash
set -euo pipefail

# Run a command with Steam API / Workshop access without opening full Steam GUI windows.
# Prefers `steam-headless --exec -- <cmd>` when available on PATH, and falls back to
# a temporary silent Steam instance (`-silent -nochatui -nofriendsui -cef-disable-gpu`).
#
# Usage:
#   ./scripts/with-headless-steam.sh -- <command> [args...]

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" || $# -eq 0 ]]; then
    echo "Usage: $0 [--] <command> [args...]"
    exit 0
fi

if [[ "${1:-}" == "--" ]]; then
    shift
fi

if [[ $# -eq 0 ]]; then
    echo "[with-headless-steam] ERROR: missing command to execute." >&2
    exit 2
fi

if command -v steam-headless >/dev/null 2>&1; then
    exec steam-headless --exec -- "$@"
fi

if ! command -v steam >/dev/null 2>&1; then
    echo "[with-headless-steam] ERROR: neither 'steam-headless' nor 'steam' found on PATH." >&2
    exit 1
fi

STARTED_STEAM=0
cleanup() {
    if [[ "$STARTED_STEAM" -eq 1 ]]; then
        steam -shutdown >/dev/null 2>&1 || true
    fi
}
trap cleanup EXIT INT TERM

if ! pgrep -x steam >/dev/null 2>&1; then
    echo "[with-headless-steam] 'steam-headless' not on PATH; starting temporary silent Steam..." >&2
    STARTED_STEAM=1
    steam -silent -nochatui -nofriendsui -cef-disable-gpu >/dev/null 2>&1 &
    for _ in $(seq 1 30); do
        if pgrep -x steam >/dev/null 2>&1; then
            sleep 2
            break
        fi
        sleep 0.5
    done
fi

"$@"

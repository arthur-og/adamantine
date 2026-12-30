#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NATIVE_DIR="$ROOT_DIR/native"
OUT_DIR="$ROOT_DIR/mod/Native"

PORTABLE=1
if [[ "${1:-}" == "--native" ]]; then
  PORTABLE=0
  shift
elif [[ "${1:-}" == "--portable" ]]; then
  PORTABLE=1
  shift
fi

# Default to portable baseline x86-64 with runtime AVX2 dispatch in light.rs so any
# locally packaged .tmod runs safely (no SIGILL) on older CPUs while keeping AVX2 speed
# on modern ones. Pass --native (or set RUSTFLAGS) for host-specific local benchmarking.
if [[ -n "${RUSTFLAGS:-}" ]]; then
  export RUSTFLAGS
elif [[ "$PORTABLE" -eq 1 ]]; then
  case "$(uname -m)" in
    x86_64|amd64) export RUSTFLAGS="-C target-cpu=x86-64" ;;
    *)            export RUSTFLAGS="" ;;
  esac
else
  export RUSTFLAGS="-C target-cpu=native"
fi

echo "[adamantine] Building native crate (release, RUSTFLAGS='$RUSTFLAGS')..."
cargo build --release --manifest-path "$NATIVE_DIR/Cargo.toml"

mkdir -p "$OUT_DIR"

case "$(uname -s)" in
  Linux*)
    SRC="$NATIVE_DIR/target/release/libadamantine.so"
    DST="$OUT_DIR/libadamantine.so"
    ;;
  Darwin*)
    SRC="$NATIVE_DIR/target/release/libadamantine.dylib"
    DST="$OUT_DIR/libadamantine.dylib"
    ;;
  MINGW*|MSYS*|CYGWIN*)
    SRC="$NATIVE_DIR/target/release/adamantine.dll"
    DST="$OUT_DIR/adamantine.dll"
    ;;
  *)
    echo "Unsupported OS: $(uname -s)" >&2
    exit 1
    ;;
esac

cp -f "$SRC" "$DST"
if [[ "$(uname -s)" == Darwin* ]]; then
  install_name_tool -id "@rpath/libadamantine.dylib" "$DST"
  codesign --force --sign - "$DST"
fi
echo "[adamantine] Installed native library -> $DST ($(du -h "$DST" | cut -f1))"

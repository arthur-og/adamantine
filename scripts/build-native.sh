#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NATIVE_DIR="$ROOT_DIR/native"
OUT_DIR="$ROOT_DIR/mod/Native"

# Use native CPU features locally unless caller overrides RUSTFLAGS (e.g. for portable release builds)
export RUSTFLAGS="${RUSTFLAGS:--C target-cpu=native}"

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
echo "[adamantine] Installed native library -> $DST ($(du -h "$DST" | cut -f1))"

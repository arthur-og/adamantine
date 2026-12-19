#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NATIVE_DIR="$ROOT_DIR/native"
OUT_DIR="$ROOT_DIR/mod/Native"
TARGET="x86_64-pc-windows-gnu"

if ! rustup target list --installed | grep -qx "$TARGET"; then
  echo "[adamantine] Installing Rust target $TARGET..."
  rustup target add "$TARGET"
fi

mkdir -p "$OUT_DIR"

# Portable baseline x86-64 with runtime AVX2 dispatch in native/src/light.rs
export RUSTFLAGS="-C target-cpu=x86-64"

if command -v cargo-zigbuild >/dev/null 2>&1; then
  echo "[adamantine] Cross-compiling $TARGET via cargo-zigbuild..."
  cargo zigbuild --release --target "$TARGET" --manifest-path "$NATIVE_DIR/Cargo.toml"
elif command -v x86_64-w64-mingw32-gcc >/dev/null 2>&1; then
  echo "[adamantine] Cross-compiling $TARGET via mingw-w64..."
  export CARGO_TARGET_X86_64_PC_WINDOWS_GNU_LINKER="x86_64-w64-mingw32-gcc"
  cargo build --release --target "$TARGET" --manifest-path "$NATIVE_DIR/Cargo.toml"
else
  echo "[adamantine] ERROR: Install cargo-zigbuild or mingw-w64 (x86_64-w64-mingw32-gcc) to build adamantine.dll." >&2
  exit 1
fi

cp -f "$NATIVE_DIR/target/$TARGET/release/adamantine.dll" "$OUT_DIR/adamantine.dll"
echo "[adamantine] Installed Windows native library -> $OUT_DIR/adamantine.dll ($(du -h "$OUT_DIR/adamantine.dll" | cut -f1))"

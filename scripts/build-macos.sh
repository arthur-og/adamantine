#!/usr/bin/env bash
set -euo pipefail

# Builds a Universal2 (arm64 + x86_64) macOS libadamantine.dylib with clean @rpath
# install_name and ad-hoc Apple Silicon code signature, ready to bundle in mod/Native/.
# Works on macOS (Apple Silicon or Intel) with rustup + Xcode Command Line Tools.

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NATIVE_DIR="$ROOT_DIR/native"
OUT_DIR="$ROOT_DIR/mod/Native"
OUT_DYLIB="$OUT_DIR/libadamantine.dylib"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "[adamantine] ERROR: scripts/build-macos.sh must run on macOS (lipo/install_name_tool/codesign)." >&2
  echo "[adamantine] Tip: trigger GitHub Actions (.github/workflows/build.yml) job 'native-macos' to build Universal2." >&2
  exit 1
fi

if command -v rustup >/dev/null 2>&1; then
  rustup target add aarch64-apple-darwin x86_64-apple-darwin >/dev/null
fi

echo "[adamantine] Building aarch64-apple-darwin (Apple Silicon NEON)..."
RUSTFLAGS="" cargo build --release --manifest-path "$NATIVE_DIR/Cargo.toml" --target aarch64-apple-darwin

echo "[adamantine] Building x86_64-apple-darwin (portable x86-64 + runtime AVX2 dispatch)..."
RUSTFLAGS="-C target-cpu=x86-64" cargo build --release --manifest-path "$NATIVE_DIR/Cargo.toml" --target x86_64-apple-darwin

ARM64_DYLIB="$NATIVE_DIR/target/aarch64-apple-darwin/release/libadamantine.dylib"
X64_DYLIB="$NATIVE_DIR/target/x86_64-apple-darwin/release/libadamantine.dylib"

mkdir -p "$OUT_DIR"
lipo -create "$ARM64_DYLIB" "$X64_DYLIB" -output "$OUT_DYLIB"
install_name_tool -id "@rpath/libadamantine.dylib" "$OUT_DYLIB"
codesign --force --sign - "$OUT_DYLIB"

lipo -info "$OUT_DYLIB"
codesign --verify --verbose "$OUT_DYLIB"
echo "[adamantine] Built Universal2 macOS dylib -> $OUT_DYLIB ($(du -h "$OUT_DYLIB" | cut -f1))"

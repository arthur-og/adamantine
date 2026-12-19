#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MANIFEST="$ROOT_DIR/native/Cargo.toml"
TML_DIR="${TML_DIR:-$HOME/.local/share/Steam/steamapps/common/tModLoader}"
TEST_SAVE="/tmp/adamantine-test-save"

echo "=== 1. Rust unit, parity & FFI safety tests ==="
cargo test --manifest-path "$MANIFEST"

echo "=== 2. Rust lint / warnings check ==="
if cargo clippy --version >/dev/null 2>&1; then
  cargo clippy --manifest-path "$MANIFEST" --all-targets -- -D warnings
else
  echo "[note] cargo-clippy not installed; running RUSTFLAGS='-D warnings' cargo check --all-targets"
  RUSTFLAGS="-D warnings" cargo check --manifest-path "$MANIFEST" --all-targets
fi

echo "=== 3. Native release build + Adamantine.tmod package ==="
"$ROOT_DIR/scripts/build-mod.sh"

echo "=== 4. Headless Deterministic Parity & Benchmark Suite (Real tModLoader.dll) ==="
if [[ -x "$TML_DIR/dotnet/dotnet" && -f "$TML_DIR/tModLoader.dll" ]]; then
  rm -rf "$TEST_SAVE"
  mkdir -p "$TEST_SAVE/ModSources/Adamantine" "$TEST_SAVE/Mods"
  cp -a "$ROOT_DIR/mod/." "$TEST_SAVE/ModSources/Adamantine/"
  # Dedicated -server only calls Mod.Load() on non-Client-only mods; flip side ONLY in the temp copy.
  sed -i 's/^side = Client$/side = Both/' "$TEST_SAVE/ModSources/Adamantine/build.txt"
  (cd "$TML_DIR" && "$TML_DIR/dotnet/dotnet" tModLoader.dll -server -build "$TEST_SAVE/ModSources/Adamantine" -unsafe true -tmlsavedirectory "$TEST_SAVE")
  printf '["Adamantine"]\n' > "$TEST_SAVE/Mods/enabled.json"
  (cd "$TML_DIR" && ADAMANTINE_RUN_HEADLESS_TESTS=1 "$TML_DIR/dotnet/dotnet" tModLoader.dll -server -tmlsavedirectory "$TEST_SAVE")
  rm -rf "$TEST_SAVE"
else
  echo "[note] tModLoader not found at $TML_DIR; skipped headless suite."
fi

echo "=== All verification gates passed ==="

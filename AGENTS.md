# AGENTS.md — Adamantine Operational Guide

Adamantine is a surgical **Rust + SIMD + Rayon FFI accelerator** for **tModLoader (.NET 8 / C# 12)**.
It replaces only verified CPU hot paths while preserving 100% compatibility with vanilla Terraria, tModLoader, Calamity, Fargo's, Luminance, Lights, and HighFPSSupport.

## Core Principles (Non-Negotiable)

1. **Profiler-driven only**: Never optimize a subsystem without a `dotnet-trace` Speedscope capture in `profiles/` proving it is a real bottleneck (see `docs/PROFILING.md`).
2. **FFI Batching Rule**: Never call Rust per-entity (projectile/dust/NPC). Keep persistent state in opaque `EngineState` (`IntPtr`) and make at most **1–3 batched calls per frame/tick** over pinned zero-copy buffers.
3. **Stability First (Zero Crashes)**:
   - Every `extern "C"` function in `native/src/lib.rs` must validate null pointers, zero/negative dimensions, and integer overflow before constructing slices.
   - Never let a Rust panic unwind across FFI (`panic = "abort"` + `catch_unwind` guard where appropriate, plus defensive checks).
   - Every C# detour must wrap native calls in a clean fallback to `orig(...)` if native loading fails, ABI mismatches, or an unexpected game state occurs.
   - `Mod.Unload()` MUST destroy `EngineState` (`adm_engine_destroy`) **before** freeing the native library (`NativeLibrary.Free`), preventing use-after-free on mod reload.
4. **Numerical Parity Gate**: Before enabling any kernel by default, prove parity against the vanilla C# reference:
   - Rust unit tests (`native/tests/parity_and_abi.rs`): SIMD AoSoA kernel vs scalar reference oracle (`max_abs_err <= 1e-6`).
   - In-game `ParityDebugMode` in `FastLightSystem.cs`: runs both `orig(self)` and `adm_light_blur` on cloned buffers and reports max absolute error.

## Repository Map

| Path | Purpose |
| --- | --- |
| `native/` | Rust crate (`adamantine`): FFI boundary, `EngineState`, AoSoA SIMD `light`, `spatial` bitset, `dust` culling |
| `mod/` | tModLoader `.NET 8` mod (`Adamantine`): `NativeBridge`, `EngineHost`, `FastLightSystem`, `AdamantineConfig` |
| `docs/ARCHITECTURE.md` | FFI batching, AoSoA memory layout, thread-pool isolation |
| `docs/FFI_CONTRACT.md` | Exact C ABI signatures, `#[repr(C)]` layouts, lifecycle & error codes |
| `docs/ROADMAP.md` | Phase 0 → Phase 4 plan with explicit acceptance gates |
| `docs/PROFILING.md` | `dotnet-trace` + Speedscope + `criterion` runbook |
| `docs/SCENARIO_MATRIX.md` | **Master checklist of all scenarios, L0–L5 optimization levels, mod conflicts & agent fast-start commands** |
| `docs/COMPATIBILITY.md` | Modpack compatibility matrix & detour safety rules |
| `scripts/` | Build, profiling, and verification automation |

## Standard Commands

```bash
# Full verification (Rust clippy, unit/parity tests, release build, C# build if dotnet SDK available)
./scripts/verify.sh

# Build native shared library and copy into mod/Native/
./scripts/build-native.sh

# Build native + tModLoader mod (uses nix shell if dotnet is not on PATH)
./scripts/build-mod.sh

# Run Rust tests only
cargo test --manifest-path native/Cargo.toml

# Run Criterion benchmarks
cargo bench --manifest-path native/Cargo.toml

# Capture 45s Speedscope trace of running tModLoader
./scripts/profile-tml.sh
```

## ABI Versioning Rule

- `ADM_ABI_VERSION` is defined in `native/src/lib.rs` and mirrored in `mod/Core/NativeBridge.cs` (`ExpectedAbiVersion`).
- Any breaking change to an `extern "C"` signature or `#[repr(C)]` struct MUST bump both constants together and update `docs/FFI_CONTRACT.md`.
- On startup, `NativeBridge.TryInit` queries `adm_abi_version()`. On mismatch, Adamantine disables native acceleration cleanly and falls back to vanilla C#.

## Definition of Done for Any Change

- [ ] `cargo test --manifest-path native/Cargo.toml` passes (including parity & FFI null/edge tests).
- [ ] `cargo clippy --manifest-path native/Cargo.toml --all-targets -- -D warnings` passes cleanly.
- [ ] `./scripts/build-native.sh` produces `mod/Native/libadamantine.so` (or `.dll`).
- [ ] If C# changed: `dotnet build mod/Adamantine.csproj` succeeds (via Nix devShell or local .NET 8 SDK).
- [ ] Relevant doc in `docs/` updated if ABI, architecture, or roadmap status changed.

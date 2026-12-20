# Adamantine

**Adamantine** is a surgical native performance accelerator (**Rust + AVX2/SSE2 + optional Rayon** via `.NET 8` zero-copy unmanaged function pointers) for **tModLoader (Terraria 1.4.4)**.

Instead of rewriting game subsystems, Adamantine targets only verified CPU/system bottlenecks while preserving 100% compatibility with vanilla Terraria, tModLoader, Calamity, Fargo's, and Lights.

## Current State & Measured Results (`Intel Core Ultra 5 125U`, `balanced`, `side = Client`)

| Component | File | Status | Measured Result |
| --- | --- | --- | --- |
| **Kernel 1: `LightMap.Blur` (v4)** | [native/src/light.rs](native/src/light.rs), [mod/Core/FastLightSystem.cs](mod/Core/FastLightSystem.cs) | Live (default ON) | **`96.3 µs`** (`160×100` Criterion, **7.39×** vs Rust scalar); **`0.121 ms` / `0.192 ms`** (`160×100` / `240×140` real `tML`, **14.72× / 13.83×**, **`0.000E+000`** bit-exact); live `Phase #4` = **`0.18–0.26 ms`** |
| **Kernel 2: `SpatialGrid`** | [native/src/spatial.rs](native/src/spatial.rs), [mod/Core/SpatialGridSystem.cs](mod/Core/SpatialGridSystem.cs) | Live (`IL_Projectile.Damage`, default ON) | **`22.95×`** headless vs brute-force; O(1) empty-cell skip + 256-bit bitset filter, `netOffset + 16px` multiplayer pad, full vanilla/modded `Colliding` exclusion |
| **Kernel 3: `DustCull` & Entity Draw Culling** | [mod/Core/FastDustSystem.cs](mod/Core/FastDustSystem.cs), [native/src/dust.rs](native/src/dust.rs) | Live inline + zoom-aware ILHooks (default ON) | Single-pass cosmetic dust cap (preserves `customData != null` + 2048-bit type mask) + zoom-aware `±128px` off-screen culling for `DrawDust`, `DrawGore`, and `CombatText` |
| **Hybrid CPU Isolation (Linux & Windows)** | [mod/Core/PCoreAffinitySystem.cs](mod/Core/PCoreAffinitySystem.cs) | Live (Linux 3-tier + Windows P-core) | Main Thread pinned to P-cores; Linux workers/GL threads isolated onto fast E-cores (excluding LP-E cores) |
| **Phase #1/#2/#3 Scan & Render Kernels** | [mod/Core/FastScanSystem.cs](mod/Core/FastScanSystem.cs), [mod/Core/FastSlicedTileSystem.cs](mod/Core/FastSlicedTileSystem.cs), [mod/Core/FastBlackSolidCullSystem.cs](mod/Core/FastBlackSolidCullSystem.cs), [mod/Core/FastBackgroundCullSystem.cs](mod/Core/FastBackgroundCullSystem.cs), [mod/Core/FastLiquidSystem.cs](mod/Core/FastLiquidSystem.cs) | Live (default ON, bit-exact) | `Solid Tiles` `4.33 → 1.81 ms` (`2.4×`), `P2 Metrics` `1.02 → 0.52 ms`, `SlicedTile` `-77%` draws, `PlotTileArea` `322×` (`0 B` alloc), `ColorSlice` `2.8–13.3×` |
| **Steam Lobby Presence Fix & Boss Auto-Boost** | [mod/Core/SteamPresenceSystem.cs](mod/Core/SteamPresenceSystem.cs), [mod/Core/InGameProfilerSystem.cs](mod/Core/InGameProfilerSystem.cs) | Live (`side = Client`) | Steamworks lobby `"connect"` refresh, opt-in Boss Auto-Boost, live `/adamantine profile` & `/adamantine top` inspectors, Linux `.so` + Windows `.dll` bundled |
| **Graphics & Low-Jitter GC Launcher** | [scripts/configure-graphics.sh](scripts/configure-graphics.sh) | Applied (`opengl` profile) | `mesa_glthread=true` + `DOTNET_GCConserveMemory=1` (reduced from `3` to curb Gen2 spikes) + `DOTNET_GCRetainVM=0` |

## Quickstart & Commands

```bash
# Full verification (Rust AVX2/portable tests, build, real tModLoader.dll headless parity)
./scripts/verify.sh

# Build native lib + package Adamantine.tmod (uses tML bundled .NET 8 + Roslyn)
./scripts/build-mod.sh

# Switch graphics/launcher profile (reversible anytime; both keep GCConserveMemory=1 + GCRetainVM=0)
./scripts/configure-graphics.sh opengl   # OpenGL + mesa_glthread (recommended with Lights)
./scripts/configure-graphics.sh vulkan   # Vulkan + Mailbox VSync + persistent pipeline cache (test in-world!)
./scripts/configure-graphics.sh vanilla  # Untouched tModLoader default

# Check Vulkan/FNA3D readiness or run automated menu A/B (close tModLoader first)
./scripts/bench-graphics.sh --check
./scripts/bench-graphics.sh

# Run Criterion microbenchmarks
RUSTFLAGS="-C target-cpu=native" cargo bench --manifest-path native/Cargo.toml --bench light_blur
```

## In-Game Commands

- `/adamantine status` — Native bridge, `Blur(WxH)`, `P1/P2/P3`, `Slices`, `SolidCull`, `WallCull`, `BgCull`, `SlicedTile`, `Liquid`, `SpatialGrid`, `DustCull`, `Affinity`, `BossBoost`, `Steam`
- `/adamantine profile [frames]` — Zero-overhead-when-off live `Update` (`Projs`/`NPCs`/`Dust`/`Players`/`Gore`/`Items`) & `Draw` breakdown
- `/adamantine top` — Live snapshot of top active NPCs, Projectiles, Dust, Gore, and CombatText by type
- `/adamantine bench [frames]` — Live in-world frametime benchmark (default `300`, appends CSV to `<SavePath>/adamantine-bench.csv`)
- `/adamantine on|off|toggle` — Live Master Switch (zero reload) & `/adamantine button on|off` for the draggable HUD toggle
- `/adamantine light|spatial|cull|bg|sliced|liquid|slices|plot|black|dust|gore|rain|scan-st on|off` — Per-kernel live A/B toggles
- `/adamantine parity on|off|reset` — Frame-by-frame numerical check vs vanilla `LightMap.Blur`

## Documentation

- [AGENTS.md](AGENTS.md) — Agent operational guide, invariants, and verification checklist
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — FFI batching, AoSoA AVX2 layout, optional Rayon pool
- [docs/FFI_CONTRACT.md](docs/FFI_CONTRACT.md) — Exact C ABI signatures (`ABI v1`), struct layouts, lifecycle rules
- [docs/ROADMAP.md](docs/ROADMAP.md) — Completed phases & next investigated levers
- [docs/PROFILING.md](docs/PROFILING.md) — Criterion, headless tML, and real in-world measurements
- [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) — Modpack matrix, `side = Client` co-op, and graphics guidance
- [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md) — Noctalia screencopy, Steam dual-AppID/Family Sharing, 3-tier CPU topology, GC tuning, and network/input findings

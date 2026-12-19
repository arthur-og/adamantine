# Adamantine

**Adamantine** is a surgical native performance accelerator (**Rust + AVX2/SSE2 + optional Rayon** via `.NET 8` zero-copy unmanaged function pointers) for **tModLoader (Terraria 1.4.4)**.

Instead of rewriting game subsystems, Adamantine targets only verified CPU/system bottlenecks while preserving 100% compatibility with vanilla Terraria, tModLoader, Calamity, Fargo's, and Lights.

## Current State & Measured Results (`Intel Core Ultra 5 125U`, `balanced`, `side = Client`)

| Component | File | Status | Measured Result |
| --- | --- | --- | --- |
| **Kernel 1: `LightMap.Blur` (v4)** | [native/src/light.rs](native/src/light.rs), [mod/Core/FastLightSystem.cs](mod/Core/FastLightSystem.cs) | Live (default ON) | **`96.3 µs`** (`160×100` Criterion, **7.39×** vs Rust scalar); **`0.121 ms` / `0.192 ms`** (`160×100` / `240×140` real `tML`, **14.72× / 13.83×**, **`0.000E+000`** bit-exact); live `Phase #4` = **`0.18–0.26 ms`** |
| **Kernel 2: `SpatialGrid`** | [native/src/spatial.rs](native/src/spatial.rs), [mod/Core/SpatialGridSystem.cs](mod/Core/SpatialGridSystem.cs) | Verified headless, default OFF (`ModProjectile.Colliding` guard ready) | **`2.77 µs`** rebuild (200 NPCs); **`12.1 µs`** vs `182.1 µs` brute-force (**14.99×**) |
| **Kernel 3: `DustCull`** | [mod/Core/FastDustSystem.cs](mod/Core/FastDustSystem.cs), [native/src/dust.rs](native/src/dust.rs) | Live inline zero-copy (default ON) | Single-pass C# loop, protects `customData != null` + 2048-bit type mask (`DustCullPaddingPx=240`, **`9.2 µs`** batch parity) |
| **3-Tier Hybrid CPU Isolation** | [mod/Core/PCoreAffinitySystem.cs](mod/Core/PCoreAffinitySystem.cs) | Live (Linux hybrid CPUs) | Main Thread on P-cores `[0-3]` (`4.3 GHz`); sibling workers on fast E-cores `[4-11]` (`3.6 GHz`), excluding both P-cores and LP-E `[12-13]` (`2.1 GHz`) |
| **Phase #1/#2/#3 Scan & Throttle** | [mod/Core/FastScanSystem.cs](mod/Core/FastScanSystem.cs) | Installed (`Adamantine.tmod`) | Smart interval throttle on `ExportToMiniMap` (`P1`, default `2`) & `SceneMetrics` (`P2`, default `2`, instant invalidation on move); `P3` `/adamantine scan-st on\|off` |
| **Steam Lobby Presence Fix** | [mod/Core/SteamPresenceSystem.cs](mod/Core/SteamPresenceSystem.cs) | Installed (`Adamantine.tmod`) | Keeps Steamworks `"connect"` (`+connect_lobby <id>`) & `"status"` fresh every ~15s in lobbies to mitigate Linux/Family Sharing join glitches |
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

- `/adamantine status` — Native bridge, `Blur(WxH)`, `P1 MiniMap` / `P2 Metrics` / `P3 Scan`, `DustCull`, `Affinity`, `Steam`
- `/adamantine bench [frames]` — Live in-world frametime benchmark (default `300`, appends CSV to `<SavePath>/adamantine-bench.csv`)
- `/adamantine light on|off` — Live A/B toggle for `FastLightSystem`
- `/adamantine scan-st on|off` — Live A/B toggle for single-thread `P1`/`P3` scanning
- `/adamantine metrics-interval 1-6` — Set `SceneMetrics` refresh interval (default `2`)
- `/adamantine minimap-interval 1-6` — Set `ExportToMiniMap` refresh interval (default `2`)
- `/adamantine parity on|off|reset` — Frame-by-frame numerical check vs vanilla `LightMap.Blur`

## Documentation

- [AGENTS.md](AGENTS.md) — Agent operational guide, invariants, and verification checklist
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — FFI batching, AoSoA AVX2 layout, optional Rayon pool
- [docs/FFI_CONTRACT.md](docs/FFI_CONTRACT.md) — Exact C ABI signatures (`ABI v1`), struct layouts, lifecycle rules
- [docs/ROADMAP.md](docs/ROADMAP.md) — Completed phases & next investigated levers
- [docs/PROFILING.md](docs/PROFILING.md) — Criterion, headless tML, and real in-world measurements
- [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) — Modpack matrix, `side = Client` co-op, and graphics guidance
- [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md) — Noctalia screencopy, Steam dual-AppID/Family Sharing, 3-tier CPU topology, GC tuning, and network/input findings

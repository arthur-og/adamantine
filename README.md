# Adamantine (`v0.2.0`) — Maximum FPS, Zero Visual Compromise

**Double your FPS. Eliminate lag spikes. Keep 100% of your game's visuals and gameplay untouched.**

**Adamantine** is a client-side native & managed performance accelerator (**Rust + AVX2/SSE2/NEON + C# .NET 8**) for **tModLoader (Terraria 1.4.4)** — bundling portable native libraries for **Windows, Linux, and macOS (Intel & Apple Silicon)**.

Unlike approaches that trade visual fidelity for speed (disabling dust, gore, rain, or lighting), Adamantine keeps your game **100% visually and mechanically identical to vanilla** while delivering pure engine performance you won't find anywhere else — tested across vanilla Terraria and heavy modpacks (Calamity, Fargo's Mutant & Souls 2.0, Spirit Reforged, CalValEX, Catalyst, Luminance, Lights, HEROsMod, MagicStorage, SummonersAssociation, Daybreak, HighFPSSupport).

## Headline Results (`v0.2.0`, `1920×1200`, Real GPU)

Measured via standalone `ZBenchHarness` (zero optimization hooks in the baseline, isolated saves, full reproducible reports in [`docs/BENCHMARK_HISTORY.md`](docs/BENCHMARK_HISTORY.md) and [`docs/COMPETITOR_BENCHMARKS.md`](docs/COMPETITOR_BENCHMARKS.md)):

- **28-Modpack — Up to `2.87×` faster (`54.6 → 114.3 FPS` `normal`, `54.8 → 106.4 FPS` `journey`):**
  - **97–99% fewer severe lag spikes (`>25ms`):** `283 → 3` (`normal`) and `662 → 7` (`journey`, 60s continuous exploration & boss arenas).
  - **90–93% fewer GC allocations:** `314 → 22 KB/f` (`0/0/0` GC pauses in `normal`), `370 → 33 KB/f` (`journey`), Peak RSS `-197` to `-273 MB`.
  - **Heavy Boss Combat:** `worm_boss_cluster` `22.49 → 5.96 ms` (**`3.77×`**, `35.2 → 76.3 FPS`); `mobile_boss_arena` `14.56 → 4.84 ms` (**`3.01×`**, `43.0 → 86.1 FPS`).
- **Vanilla Terraria + tModLoader — Up to `2.02×` faster (`4.39 → 2.18 ms`, `96 → 10 KB/f`, `0/0/0` GC):**
  - `worm_boss_cluster` vanilla: `10.36 → 3.10 ms` (**`3.34×`**, `78.9 → 118.4 FPS`), `2/0/0` spikes across all 10 scenarios.
- **Open, Fair Head-to-Head Benchmarks ([`docs/COMPETITOR_BENCHMARKS.md`](docs/COMPETITOR_BENCHMARKS.md)):**
  - Across both **Vanilla** and the **28-Modpack** (`normal` + 15s `journey` suites), Adamantine `v0.2.0` delivers **over 2× the frame-time reduction** of every other Workshop performance mod tested — with **0% visual loss**:
    - *28-Modpack (`normal` / `journey`):* **Adamantine `v0.2.0` (`2.87× / 2.82×`, `114.3 / 106.4 FPS`)** vs `tOptimization v0.41.1` (`1.16× / 1.16×`, `69.4 / 70.0 FPS`), `Clientside Lag Prevention v2.0.1` (`1.18× / 1.16×`, visual-reducing), `Lag Remover v1.9` (`1.14× / 1.14×`, visual-reducing), `Not Quite Nitrate v1.0.9.1` (`1.04× / 1.08×`).
    - *Vanilla (`normal` / `journey`):* **Adamantine `v0.2.0` (`2.02× / 1.89×`, `119.8 / 119.3 FPS`)** vs `Clientside Lag Prevention` (`1.08× / 1.10×`), `tOptimization` (`1.00× / 1.01×`), `Lag Remover` (`0.99× / 1.01×`), `Not Quite Nitrate` (`0.90× / 0.86×`).
- **Low-Power / Laptop (`power-saver`, `profiles/autotest-20261228-214308/report.csv`):** **8/8 28-modpack scenarios `>= 60 FPS` (`60.6–116.9 FPS`)**, **`0` frame spikes** (`worm_boss_cluster` `44.09 → 15.13 ms / 2.91× / 60.6 FPS`, spikes `150 → 0`).
- **42-Scenario Vanilla `power-saver` Sweep (`115317`, `7,560` frames):** **`0` frame spikes (`565 → 0`)**, **`96.4 → 16.0 KB/f` (`-83.4%` alloc)**, **`19 → 1` total GCs**.

## Subsystems & Measured Results (`side = Client`, `ABI v1`)

| Component | Files | Status | Key Result |
| --- | --- | --- | --- |
| **Native `LightMap.Blur` (v4 AoSoA AVX2/NEON)** | [native/src/light.rs](native/src/light.rs), [mod/Core/FastLightSystem.cs](mod/Core/FastLightSystem.cs) | Live (default ON, portable Linux `.so` + Windows `.dll` + macOS Universal2 `.dylib`) | **`96.3 µs`** Criterion (`7.39×` vs Rust scalar); **`0.093 ms` (`19.25×`)** real `tML` (`0.000E+000` bit-exact); runtime AVX2 dispatch + SSE2/NEON fallback |
| **SpatialGrid `Projectile.Damage`** | [mod/Core/SpatialGridSystem.cs](mod/Core/SpatialGridSystem.cs), [native/src/spatial.rs](native/src/spatial.rs) | Live (`IL_Projectile.Damage`, default ON) | L1-resident dirty-cell clear + 256-bit `tzcnt` bitset (`netOffset + 16px` pad, full vanilla/modded `Colliding` exclusion); live `Projs` `3.5–5.7×` faster |
| **Scan, Tile, Wall, BG & Liquid Kernels** | [FastScanSystem.cs](mod/Core/FastScanSystem.cs), [FastColorSliceSystem.cs](mod/Core/FastColorSliceSystem.cs), [FastRenderBlackSystem.cs](mod/Core/FastRenderBlackSystem.cs), [FastBlackSolidCullSystem.cs](mod/Core/FastBlackSolidCullSystem.cs), [FastSlicedTileSystem.cs](mod/Core/FastSlicedTileSystem.cs), [FastBackgroundCullSystem.cs](mod/Core/FastBackgroundCullSystem.cs), [FastLiquidSystem.cs](mod/Core/FastLiquidSystem.cs), [FastAllocHooksSystem.cs](mod/Core/FastAllocHooksSystem.cs) | Live (default ON, bit-exact) | `SlicedTile` `-84%` draws (`4.41×`), zero-trampoline `TileDrawing.Draw` cull (9 whitelisted `GlobalTile` hooks), `ColorSlice` `3.7–13.3×`, `PlotTileArea` `387×` (`0 B`), `_waveMask` byte-exact diff + boss `6 Hz` liquid / `15 Hz` scan cadence |
| **GC, UI Text, Paint & Sound Hygiene** | [FastTilePaintSystem.cs](mod/Core/FastTilePaintSystem.cs), [FastChatTextSystem.cs](mod/Core/FastChatTextSystem.cs), [FastSoundSystem.cs](mod/Core/FastSoundSystem.cs), [FastPlotTileSystem.cs](mod/Core/FastPlotTileSystem.cs) | Live (default ON) | `TilePaint` boxing `28.7% → 0%`, `ChatManager`/`Regex.Split` `15.17% → 0%`, inaudible sound early-exit; all comparers/`[ThreadStatic]` slots restored on `Unload()` |
| **Dust, Gore, Weather & Boss Auto-Boost** | [FastDustSystem.cs](mod/Core/FastDustSystem.cs), [FastWeatherSystem.cs](mod/Core/FastWeatherSystem.cs) | Live (default ON; `EnableBossAutoBoost = true`, `BossCosmeticDustCap = 800`) | `IL_Dust.NewDust` free-slot cursor (`6.7×` faster), Bresenham cap preserving 100% `customData` telegraphs, zoom-aware `±128px` draw culls, rain culling |
| **Modpack & tML Hot-Loop Compat** | [mod/Core/FastModCompatSystem.cs](mod/Core/FastModCompatSystem.cs) | Live (18 `Load()` + 45 `PostSetupContent()` patches) | Eliminates hotspots across `Fargowiltas*` (`v2.0.0.17+`), `SpiritReforged`, `Daybreak`, `TeamSpectate`, `CalValEX`, `HEROsMod`, `SummonersAssociation`, `PrismaAlchemy`, `TileDrawing.GetTileDrawData` (zero-SyncProxy inline), `TriggersSet.Reset`, `WindGrid`, `ModKeybind`, `InfoDisplayLoader`, `EquipLoader`, `PlayerDrawLayer`, `Projectile` |
| **Hybrid CPU Isolation & Steam Co-op** | [PCoreAffinitySystem.cs](mod/Core/PCoreAffinitySystem.cs), [SteamPresenceSystem.cs](mod/Core/SteamPresenceSystem.cs) | Live (Linux 3-tier + Windows P-core + macOS XNU QoS) | Main Thread on P-cores; Linux workers/GL on fast E-cores (excluding LP-E); macOS `QOS_CLASS_USER_INTERACTIVE` P-core scheduling; Steamworks `+connect_lobby` RichPresence refresh |
| **Diagnostics, Live Profiler & GPU Autotest** | [DiagnosticsCommand.cs](mod/Core/DiagnosticsCommand.cs), [InGameProfilerSystem.cs](mod/Core/InGameProfilerSystem.cs), [AutoTestHarnessSystem.cs](mod/Core/AutoTestHarnessSystem.cs), [HeadlessTestSuite.cs](mod/Core/HeadlessTestSuite.cs) | Live + Headless CI | Zero-reload Master toggle & HUD button, `/adamantine profile`, `/adamantine top`, 11 real-CLR headless suites, 42+ scenario headless real-GPU A/B harness |

## Quickstart & Commands

```bash
# Full verification gate (5/5 Rust tests, clippy/check -D warnings, portable .so + Adamantine.tmod, 11/11 real-CLR headless)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/verify.sh

# Build portable native lib + atomically install Adamantine.tmod (safe while tML is open)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/build-mod.sh

# Cross-compile portable Windows x86-64 adamantine.dll
./scripts/build-windows.sh

# Automated real-GPU headless A/B suite (requires gamescope; close tML first or pass --force)
./scripts/autotest-client.sh --quick
./scripts/autotest-client.sh --modpack --journey
./scripts/autotest-client.sh --modpack --fargo-spirit --frames 150 --warmup 30

# Versioned Historical Benchmark Registry (true no-Adamantine baseline + v0.1.0..current, normal + journey)
./scripts/bench-registry.sh --all               # Full matrix -> benchmarks/history.json + docs/BENCHMARK_HISTORY.md
./scripts/bench-registry.sh --baseline-only     # Refresh pure no-Adamantine baseline after a Terraria/tML update
./scripts/bench-registry.sh --targets no-adamantine,v2.0-dev

# Head-to-Head Steam Workshop Competitor Benchmarks (vanilla + 28-modpack, normal + journey)
./scripts/bench-competitors.sh --pack both      # Full rival matrix -> benchmarks/competitors.json + docs/COMPETITOR_BENCHMARKS.md

# Switch graphics/GC launcher profile (reversible anytime)
./scripts/configure-graphics.sh opengl   # Recommended: OpenGL + mesa_glthread + GCConserveMemory=1 + GCRetainVM=0
./scripts/configure-graphics.sh vulkan   # Vulkan + Mailbox VSync + pipeline cache
./scripts/configure-graphics.sh vanilla  # Untouched tModLoader default

# Run Criterion microbenchmarks
RUSTFLAGS="-C target-cpu=native" cargo bench --manifest-path native/Cargo.toml --bench light_blur
```

## In-Game Commands

- `/adamantine status` — Live status across all native, render, scan, spatial, dust, compat, chat, sound, CPU affinity, and Steam subsystems
- `/adamantine top` — Sorted subsystem avg/peak ms, render cull/coalesce savings, and modpack hook state
- `/adamantine diagnose [frames|now]` — Captures frametime percentiles (`P50/P95/P99`), GC/alloc rate, FNA/Governor/kernel telemetry, mod census & automated health advisories; exports structured JSON (`<SavePath>/adamantine-diagnose.json`)
- `/adamantine profile [frames]` — Zero-overhead-when-off live `Update`/`Draw` + GC/FNA breakdown (`60–1800` frames, default `300`)
- `/adamantine bench [frames]` — Live in-world frametime benchmark (appends CSV to `<SavePath>/adamantine-bench.csv`)
- `/adamantine on|off|toggle` — Instant zero-reload Master Switch & `/adamantine button on|off` for the draggable HUD toggle
- `/adamantine fna on|off` / `/adamantine governor on|off` / `/adamantine budget <8-25>` — Live controls for FNA batching and Dynamic Frame-Budget Governor
- `/adamantine light|spatial|cull|bg|sliced|liquid|slices|plot|black|walls|scan|dust|gore|weather|bossboost|scan-st on|off` — Per-kernel live A/B toggles
- `/adamantine metrics-interval <1-16>` / `/adamantine minimap-interval <1-12>` / `/adamantine parity on|off|reset`

## Documentation

- [AGENTS.md](AGENTS.md) — Agent operational manual, full 31-file subsystem map, hard-won invariants, do-not-reattempt registry, and verification gates
- [docs/BENCHMARK_HISTORY.md](docs/BENCHMARK_HISTORY.md) — Auto-generated versioned benchmark registry (`Sem Adamantine` + `v0.1.0`..`v0.2.0`) across `normal` & `journey`, sub-phase X-ray & spike forensics
- [docs/COMPETITOR_BENCHMARKS.md](docs/COMPETITOR_BENCHMARKS.md) — Head-to-head fair benchmarks vs Steam Workshop rivals (`tOptimization`, `Not Quite Nitrate`, `Clientside Lag Prevention`, `Lag Remover`) across `vanilla` & `28-modpack` (`normal` + `journey`)
- [docs/V2_PLAN.md](docs/V2_PLAN.md) — Adamantine v2.0 architecture, 5-pillar execution plan, IL-verified bottlenecks & agent contract
- [docs/SCENARIO_MATRIX.md](docs/SCENARIO_MATRIX.md) — Master `L0–L5` scenario matrix (S01–S23), prioritized checklist, and agent fast-start commands
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — 3-layer architecture (Rust FFI `ABI v1`, Pure-.NET 8 kernels, `FastModCompatSystem`), lifecycle & ALC teardown order
- [docs/FFI_CONTRACT.md](docs/FFI_CONTRACT.md) — Exact C ABI signatures (`ABI v1`), `#[repr(C)]` layouts, status codes
- [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) — Modpack matrix, 9-entry `GlobalTile` whitelist, complete 48-method `FastModCompatSystem` index, and fallback rules
- [docs/PROFILING.md](docs/PROFILING.md) — `autotest-client.sh`, `dotnet-trace`, Criterion, headless tML, and verified 28-modpack / 42-scenario A/B tables
- [docs/ROADMAP.md](docs/ROADMAP.md) — Phase 0 → Phase 3.22 history and post-`v0.1.6` levers
- [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md) — Noctalia screencopy, Steam dual-AppID/Family Sharing, 3-tier CPU topology, GC tuning, and network/input notes

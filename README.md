# Adamantine (`v0.2.0`)

**Adamantine** is a surgical client-side native & managed performance accelerator (**Rust + AVX2/SSE2/NEON + C# .NET 8**) for **tModLoader (Terraria 1.4.4)**.

Instead of rewriting game subsystems, Adamantine targets only profiler-verified CPU, GC, and system bottlenecks while preserving 100% visual/gameplay parity and full compatibility with vanilla Terraria, tModLoader, Calamity, Fargo's (Mutant & Souls 2.0), Spirit Reforged, CalValEX, Catalyst, Luminance, Lights, HEROsMod, MagicStorage, SummonersAssociation, Daybreak, and HighFPSSupport.

## Headline A/B Results (`v0.2.0`, `1920×1200`, Real GPU — Full Versioned Registry)

Measured via standalone `ZBenchHarness` (zero Adamantine hooks in `Sem Adamantine (Puro)`, untouched historical builds for every version `v0.1.0`..`v0.1.6`, full tables & spike forensics in [`docs/BENCHMARK_HISTORY.md`](docs/BENCHMARK_HISTORY.md)):

- **28-Modpack `normal` Suite (10 static/biome/UI/combat scenarios, `balanced`):**
  - Pure No-Adamantine `9.88 ms / 59.9 FPS / 313.3 KB/f / 183 spikes (>25ms) / 10/4/0 GCs` → **`v0.2.0`: `4.08 ms` (`2.42×`), `98.5 FPS`, `21.5 KB/f` (`-93.1%` alloc), `1` spike (`0` >33ms), `0/0/0` GCs**, Peak RSS `-197 MB` (`2387 → 2190 MB`).
  - `worm_boss_cluster`: `20.16 → 5.82 ms` (**`3.46×`**, `36.8 → 80.6 FPS`, spikes `74 → 0`, alloc `450 → 39 KB/f`, `0/0/0` GC).
  - `savanna`: `7.17 → 3.00 ms` (**`2.39×`**, `67.6 → 106.4 FPS`, alloc `256 → 15 KB/f` **`-94.1%`**).
- **28-Modpack `journey` Suite (4 × 15s continuous traversal & mobile combat = `3,600` frames, `balanced`):**
  - Pure No-Adamantine `10.00 ms / 58.8 FPS / 364.5 KB/f / 375 spikes (>25ms)` → **`v0.2.0`: `4.39 ms` (`2.27×`), `94.7 FPS`, `34.8 KB/f` (`-90.5%` alloc), `13` spikes (`-96.5%`)**, Peak RSS `-273 MB` (`2501 → 2228 MB`).
- **28-Modpack `power-saver` Suite (`profiles/autotest-20261228-214308/report.csv`):** **8/8 scenarios `>= 60 FPS` (`60.6–116.9 FPS`)**, **`0` frame spikes** (`worm_boss_cluster` `44.09 → 15.13 ms / 2.91× / 60.6 FPS`, spikes `150 → 0`).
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
- [docs/BENCHMARK_HISTORY.md](docs/BENCHMARK_HISTORY.md) — Auto-generated versioned benchmark registry (`Sem Adamantine` + `v0.1.0`..`v2.0-dev`) across `normal` & `journey`, sub-phase X-ray & spike forensics
- [docs/V2_PLAN.md](docs/V2_PLAN.md) — Adamantine v2.0 architecture, 5-pillar execution plan, IL-verified bottlenecks & agent contract
- [docs/SCENARIO_MATRIX.md](docs/SCENARIO_MATRIX.md) — Master `L0–L5` scenario matrix (S01–S23), prioritized checklist, and agent fast-start commands
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — 3-layer architecture (Rust FFI `ABI v1`, Pure-.NET 8 kernels, `FastModCompatSystem`), lifecycle & ALC teardown order
- [docs/FFI_CONTRACT.md](docs/FFI_CONTRACT.md) — Exact C ABI signatures (`ABI v1`), `#[repr(C)]` layouts, status codes
- [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) — Modpack matrix, 9-entry `GlobalTile` whitelist, complete 48-method `FastModCompatSystem` index, and fallback rules
- [docs/PROFILING.md](docs/PROFILING.md) — `autotest-client.sh`, `dotnet-trace`, Criterion, headless tML, and verified 28-modpack / 42-scenario A/B tables
- [docs/ROADMAP.md](docs/ROADMAP.md) — Phase 0 → Phase 3.22 history and post-`v0.1.6` levers
- [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md) — Noctalia screencopy, Steam dual-AppID/Family Sharing, 3-tier CPU topology, GC tuning, and network/input notes

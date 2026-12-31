# Scenario Optimization Matrix & Agent Checklist

Single source of truth for **every Terraria / tModLoader scenario**, its current **optimization level**, exact code/hooks, measured baseline, mod-conflict constraints, and next actionable verification gate.

> **Agent Rule:** Read [`AGENTS.md`](../AGENTS.md) and this file before starting any optimization task. Update the scenario level, checklist box, and evidence column in the same change that alters behavior or adds a verified benchmark.

---

## Optimization Level Scale

| Level | Meaning | Exit Criteria |
| --- | --- | --- |
| **L0 — Untouched** | Not yet inspected in IL or profiled live | — |
| **L1 — Mapped / Diagnosed** | IL / hook census / live trace attributed to exact methods | Documented root cause + conflict surface |
| **L2 — Guarded / Partial** | Safe fallback, throttle, or partial mitigation exists (or intentionally deferred) | Zero regression risk, toggleable |
| **L3 — Optimized + Headless Verified** | Kernel/hook implemented and passes `./scripts/verify.sh` parity & edge tests | `5/5` Rust + `11/11` real-CLR headless PASS (`0` errors/warnings) |
| **L4 — Live / Real-GPU A/B Verified** | Confirmed via `./scripts/autotest-client.sh` or live `tModLoader` (`client.log` + `/adamantine status` + `F7` / `/adamantine bench`) | Measurable win recorded in [`docs/PROFILING.md`](PROFILING.md) |
| **L5 — Target Locked (`>= 60 FPS`)** | Consistently hits `>= 60 FPS` (`0` spikes) in verified heavy/modpack or `balanced`+`power-saver` benchmarks | Reproducible CSV row in `profiles/` or `adamantine-bench.csv` |

---

## Master Scenario Matrix (`v0.2.1` — Registry Verified vs Pure No-Adamantine & `v0.1.0`..`v0.2.0` across `normal` + `journey`)

| ID | Scenario / Biome / Effect | Level | Verified Evidence | Primary Files / Hooks | Mod Conflict Surface |
| --- | --- | --- | --- | --- | --- |
| **S01** | **Lighting Blur (`LightMap.Blur`)** | **L5** | Achromatic AVX2 fast-path + pointer-direct transposes + portable runtime AVX2 dispatch: **`19.25×` (`0.093 ms`)** `160×100` (`0.000E+000` bit-exact); live `0.18–0.47 ms` (`balanced`), `0.52–0.64 ms` (`power-saver`), `442–523 µs` across 28-mod `214308` | `native/src/light.rs`, `native/src/state.rs`, `mod/Core/FastLightSystem.cs`, `mod/Core/LightMapAccess.cs` | None (chains cleanly with `Lights`) |
| **S02** | **Hybrid CPU Topology (Linux 3-Tier, Windows P-Core & macOS QoS)** | **L4** | Linux: `Main=P[0-3]`, `Workers/GL=E[4-11]`, excludes `LP-E[12-13]` in both `balanced` & `power-saver` (`43–52 °C`); Windows: `GetLogicalProcessorInformationEx` P-core pin; macOS: XNU `QOS_CLASS_USER_INTERACTIVE` Main Thread + `USER_INITIATED` workers; lock-guarded off-thread reclaim + clean `Unload()` restore | `mod/Core/PCoreAffinitySystem.cs` | Full Linux + Windows + macOS support |
| **S03** | **Tile Color Slices (`4Slice` / `9Slice` / `CornerColors`)** | **L4** | Bit-exact (`1632×4`, `3200` corners); flat `LightMapAccess` + `gb==1f` + all-zero 3×3 + 3-col streaming: **`4Slice 5.36 ms (8.28×)`**, **`9Slice 6.45 ms (13.31×)`**, **`CornerColors 7.56 ms (3.67×)`** + `*Direct` IL entrypoints | `mod/Core/FastColorSliceSystem.cs`, `mod/Core/LightMapAccess.cs` | None (`GetColor(x,y)` **rejected**: `0.20–0.37×`) |
| **S04** | **BFS Tile Plotting (`Utils.PlotTileArea`)** | **L4** | `149/149` unique exact, **`0 B` alloc**, **`387–392×`** (`436–462 → 1.1–1.2 µs/call`) | `mod/Core/FastPlotTileSystem.cs` | None |
| **S05** | **Black Overlay & Render Targets (`RenderBlack` / `RenderWalls` / `DrawBlack`)** | **L4** | In-place `ILHook` static `DepthStencilState.Default` (disposes cached fallback state on `Unload()`), single-threaded column-major P-core `DrawBlack`, `WallDrawing.DrawWalls` pitch-black skip (vanilla + safe modded walls) + `GetCornerColorsDirect` + `FullTileFast` + `DrawWallOutlinesFast` + O(1) `WallLoader` + `LoadWallFast` (`WallFastIL(ft=True,out=True,wl=True,ld=True)`) | `mod/Core/FastRenderBlackSystem.cs`, `mod/Core/FastAllocHooksSystem.cs` | `CalamityMod` `DrawBlack` (`SunkenSeaBiome` delegated), `WallDrawing.DrawWalls` (disjoint `IL_02a2..IL_0317`) |
| **S06** | **Surface Forest (Day/Night, Open Sky)** | **L5** | Live `balanced` (`61395c1`, `1000f`): **`59.99 FPS`** (`P99=19.04`, `spikes=5`, `Render=2.33`, `Lighting=0.96`); 27-mod A/B (`surface_forest`): `11.08 → 4.19 ms` (`2.65×`, **`82.8 FPS`**); `power-saver` `115317`: `0` spikes | `mod/Core/FastScanSystem.cs` | `CalamityMod::GetTileLight`; `HEROsMod.LightHackGlobalWall` dynamically gated (`LightStrength <= 0`) |
| **S07** | **Dark Caves / Underground (Corruption/Ice/Stone)** | **L5** | 27-mod A/B (`cave_dark`): `7.67 → 3.44 ms` (**`2.23×`**, **`100.6 FPS`**, spikes `3→0`); `power-saver` 42-scenario (`115317`): `0` spikes; 28-mod `cursed_coffin` (`214308`): `20.34 → 7.28 ms` (**`2.80×`**, **`95.2 FPS`**, spikes `36→0`) | `FastScanSystem`, `FastBlackSolidCullSystem`, `FastSlicedTileSystem`, `FastBackgroundCullSystem` | 9 IL-verified `GlobalTile` hooks whitelisted (Calamity + SpiritReforged + TileHelper + Fargo) |
| **S08** | **Underground Background (`Main.DrawBackground`)** | **L4** | `BgIL(sd=2/2, early=2/2, dirt=2/2, coal=4/4, dir=8)` verified under real CLR & live `client.log`: Dirt/Fade/Cavern early culls, live `GlobalBrightness`, direct `bgStartX/Y`, 2-row coalescing, zero-alloc `Color[9]`/`Stopwatch` | `mod/Core/FastBackgroundCullSystem.cs` | None (`CalamityMod` only hooks `DrawBackgroundBlackFill`) |
| **S09** | **Phase #1 / #2 (`MiniMap` + `SceneMetrics` + `Fargowiltas`)** | **L4** | Zero-alloc `TryRunFastScanMetrics` (`Main.SceneMetrics` guard, `WorkshopDetection` 1× + `FargoGlobalTile` station filter), P-core `TryRunFastExportToMiniMap`, `MiniMapUpdateInterval=4`, `SceneMetricsInterval=1` (`15 Hz` during active boss via decoupled `IsBossActive`, adaptive `<= 12`), P1/P2 stagger, `12`-tile move invalidation | `mod/Core/FastScanSystem.cs`, `mod/Core/FastDustSystem.cs` | `Fargowiltas` `ExportTileCountsToMain`/`NearbyEffects`; `MagicStorage`/`SerousCommonLib` bypass via `ReferenceEquals` |
| **S10** | **Extreme Dust & Gore (`50×` Blood Moon / Spam)** | **L5** | Exact Bresenham cap (`MaxOnScreenCosmeticDust=2400`, `BossCosmeticDustCap=800` default ON, 100% `customData` preserved), `IL_Dust.NewDust` free-slot cursor (`Dust.NewDust` CPU **`4.63% → 0.69%`, `6.7×`**), `On_Dust.NewDust` early-reject + inlined 3× Fargo dust overrides, `PreUpdateGores`, zoom-aware `±128px` draw culling | `mod/Core/FastDustSystem.cs`, `mod/Core/FastSoundSystem.cs` | `CatalystMod` (`Gore::NewGore` never hooked); Fargo 3× `NewDust` hooks restored on `/adamantine off` & `Unload()` |
| **S11** | **Underworld / Hell (`ApplyHellLight`, WoF, Brimstone Crag)** | **L5** | **28-mod `214308` (`underworld`, `150f`):** `16.66 → 6.00 ms` (**`2.78×`**, **`113.9 FPS`**, alloc `125 → 17 KB/f`, spikes **`28 → 0`**, `gc=0/0/0`, `solid_cull=457,875`); `HellScan 6/6 + HellAir 9/9` exact | `mod/Core/FastScanSystem.cs`, `mod/Core/FastBlackSolidCullSystem.cs` | `CalamityMod.ModLavaStyleSystem` (open lava preserved) + `HEROsMod` dynamic gate |
| **S12** | **Early / Mid Bosses (EoW / Queen Bee / `boss_3`)** | **L5** | 28-mod `195859` (`boss_3`): `16.77 → 7.18 ms` (**`2.34×`**, **`94.7 FPS`**, spikes `16→0`); 27-mod `boss_3`: `85.0 FPS` | All combat/render systems | Same as S16 |
| **S13** | **Bright Open Biomes (Glowing Mushroom / Hallow / Sunken Sea)** | **L5** | `power-saver` `115317`: **`0` spikes across all 42 scenarios (`565→0`)**, `alloc 96.4→16.0 KB/f (-83.4%)`, `1` GC total across 7,560f; `FastSlicedTileSystem` (`DrawBasicTile` ILHook + vertical coalescing: **`4.41×`, `-84%` draws**) | `FastSlicedTileSystem`, `FastBlackSolidCullSystem`, `FastTilePaintSystem`, `FastChatTextSystem` | `CalamityMod` `DrawSingleTile`/`DrawBasicTile`; `FastTilePaintSystem` restores comparers on `Unload()` |
| **S14** | **Graphics API / Launcher / Compositor / RAM** | **L4** | OpenGL + `mesa_glthread=true` + `DOTNET_GCConserveMemory=1` + `GCRetainVM=0` beats Vulkan (`+11–14 FPS`, `-986 MB` RAM); Hyprland `direct_scanout = 0` fixed Noctalia | `scripts/configure-graphics.sh`, `docs/TROUBLESHOOTING.md` | Keep `Lights` off for cool laptop |
| **S15** | **Packaging, Icons & Cross-OS Sharing** | **L4** | Portable `x86-64` Linux `libadamantine.so` (`667 KB`) + Windows `adamantine.dll` (`528 KB`, MSVC `+crt-static`, runtime AVX2) + macOS Universal2 `libadamantine.dylib` (`1065 KB`, `arm64` NEON bit-exact + `x86_64`) bundled in `Adamantine.tmod`; original pixel-art **V2 Large Ruby Hex Vault** `icon_workshop.png` (`512×512`), `icon.png` (`80×80`), `icon_small.png` (`30×30`); `.github/workflows/build.yml` | `native/src/light.rs`, `mod/icon*.png`, `scripts/build-native.sh`, `scripts/build-windows.sh`, `scripts/build-macos.sh`, `.github/workflows/build.yml` | Automatic pure-C# fallback if native lib absent |
| **S16** | **Hardmode / Bullet-Hell & Worm Bosses (`worm_boss_cluster`, `proj_barrage`, `custom_colliding_barrage`)** | **L5** | **28-mod `214308` (`power-saver`):** `worm_boss_cluster` `44.09 → 15.13 ms` (**`2.91×`**, **`60.6 FPS`**, spikes **`150 → 0`**), `proj_barrage` **`73.1 FPS`** (`0` spikes). **Phase 3.21 `175605` (`balanced`, `FargowiltasSouls v2.0.0.17`):** **`worm_boss_cluster`** `19.97 → 6.37 ms` (**`3.13×`**, **`71.9 FPS`**, alloc **`271 → 37.7 KB/f`**, spikes **`63 → 0`**, `gc=0/0/0`); **`proj_barrage`** `13.82 → 5.08 ms` (**`2.72×`**, **`77.9 FPS`**, alloc **`251 → 28.0 KB/f`**, spikes **`38 → 0`**, `gc=0/0/0`) | `SpatialGridSystem` (L1 dirty-cell clear + `tzcnt` + lazy `MinionControlRod.ProjectileAIHook`), `FastDustSystem`, `FastLiquidSystem` (6 Hz boss), `FastScanSystem` (15 Hz boss), `FastModCompatSystem` (`FargoParticleFastCheck`, `FancySwings`, `FargoSoulsGlobalNPC.PreAI`, `WorldGen` 15 Hz, `LavaWetFusion`, `SwitchTilesFast`, lazy Fargo boss detours) | `CalamityMod` `2× ILHook` on `Projectile::Damage` (disjoint); all custom `Colliding` projectiles auto-excluded |
| **S17** | **Weather Events (Rain, Storm, Blizzard, Sandstorm)** | **L4** | Live 5-boss Rain verified (`Rain(d/s/c): 1287431/119087/15895`) + boss rain draw suppression (`BossAutoBoostEnabled=true`) + zero-alloc `Sandstorm.EmitDust` (`Weather 5/5 exact`); vanilla `rain_storm 3.75×` | `mod/Core/FastWeatherSystem.cs`, `mod/Core/FastAllocHooksSystem.cs` | None on `DrawRain`/`Rain.Update`/`EmitDust` |
| **S18** | **Water / Oceans / Sulphurous Sea / Spirit Ocean / Waterfalls** | **L5** | **28-mod `132832` (`spirit_ocean`):** `17.68 → 6.27 ms` (**`2.82×`**, **`109.7 FPS`**, alloc `127 → 17 KB/f`, spikes `27→0`, `gc=0/0/0`); `power-saver` `ocean_water` `9.45 → 4.91 ms` (`118.7 FPS`), `liquid_cascade` `9.72 → 4.75 ms` (`2.05×`); 3-slot `_viscosityMaskChain` ring-buffer byte-exact `SequenceEqual` diff + boss 6 Hz throttle + zero-SyncProxy inlined `WaterAlpha.ModifyColors` + Sin LUT | `FastLiquidSystem`, `FastColorSliceSystem`, `FastScanSystem`, `FastAllocHooksSystem`, `FastModCompatSystem` | `CalamityMod` `SpecialLiquidDrawingSystem` + `HEROsMod` dynamic gate; SpiritReforged ocean sunbeams & `MossAmbience` preserved |
| **S19** | **Multiplayer Co-op & Steam Lobby Presence** | **L2** | `side = Client` works without forcing friends to install; `SteamPresenceSystem` refreshes `"connect"` (`+connect_lobby <id>`); `mp_netoffset_sim` `12.30 ms` (`2.04×`, `71.6 FPS`, `0` spikes) | `mod/Core/SteamPresenceSystem.cs`, `mod/Core/SpatialGridSystem.cs`, `mod/build.txt` | Needs live multi-player co-op session check |
| **S20** | **Steam Workshop Public Release** | **L4** | Published (`id=3859750416`, `v0.2.1` built & tagged `4cc1ad3`), open-source GitHub repo (`homepage`), MIT `LICENSE`, V2 `icon_workshop.png` (`512×512`), `description_workshop.txt`, 3-OS native libs (`libadamantine.so`, `adamantine.dll`, Universal2 `libadamantine.dylib`) bundled | `mod/build.txt`, `mod/icon_workshop.png`, `mod/description_workshop.txt`, `LICENSE` | Always bump version and push GitHub (`main` + tag) together with every Steam Workshop upload; re-run `./scripts/build-windows.sh` & macOS CI if `native/` changed |
| **S21** | **Non-Standard Lighting (`Retro` / `Trippy` / Third-Party)** | **L4** | Automated `lighting_modes` scenario passed (`2.92×`, `127 → 17 KB/f (-86.8%)`, `0` spikes); clean `LightMapAccess` fallback | All `LightMapAccess` callers | Verified in headless GPU autotest |
| **S22** | **28-Modpack Biomes & Third-Party Hotspots (Fargo's `2.0.0.17+`, SpiritReforged, BossChecklist, CalValEX, HEROsMod, SummonersAssociation, PrismaAlchemy, Daybreak, TeamSpectate)** | **L5** | **28-mod `v0.2.1` live A/B (`141534`):** `surface_forest` `3.68×` (`15 KB/f`), `savanna` `3.20×` (`10 KB/f`), `squirrel_workshop` `1.89×`, `inventory_open` `3.94×` (`14 KB/f`), **4/4 `gc=0/0/0`, `0` spikes**; **AC `v0.2.0` (`ZBenchHarness`):** `98.5 FPS` (`normal`), `94.7 FPS` (`journey`); `v0.2.1` back-to-back adds zero-SyncProxy `SpiritReforged.CustomContainerLoader` inline, `ExtraDrawOnPlayer.DrawPlayers` empty-dict guard, and `BossChecklist` cached `Guid.ToString()` | `mod/Core/FastModCompatSystem.cs` (69 `TryPatch*` methods: 21 `Load()` + 48 `PostSetupContent()`), `FastBlackSolidCullSystem`, `FastChatTextSystem` | Full table & reload teardown contract in [`docs/COMPATIBILITY.md`](COMPATIBILITY.md) |
| **S23** | **GC / Allocation, UI Text, Tile Paint & Audio Hygiene** | **L5** | `v0.2.0` AC registry: `313.3 → 21.5 KB/f (-93.1%)` (`normal`), `364.5 → 34.8 KB/f (-90.5%)` (`journey`); **`v0.2.1` Round 18 back-to-back cuts a further `-19.8%` in `journey` (`36.9 → 29.6 KB/f`, GC `6/6/0 → 1/0/0`) and `-7.0%` in `normal` (`21.3 → 19.8 KB/f`)** via `ExtraDrawOnPlayer.DrawPlayers` (`7.77%`), `SyncLastVisualizedItem` modded items (`3.10%`), `SortStardustDragonProjectiles` (`2.60%`), `ResourceOverlayLoader` (`2.39%`), `ChatManager.ParseMessage` zero-Regex (`2.36%`), `CheckBossIndexes` (`2.05%`), and `BossChecklist` `Guid.ToString()` (`1.06%`) | `FastTilePaintSystem`, `FastChatTextSystem` (`5/5` hooks), `FastSoundSystem`, `FastAllocHooksSystem`, `FastModCompatSystem` | All comparers, `[ThreadStatic]` slots & hooks restored on `Unload()` |
| **S24** | **Long 15s Continuous Traversal & Mobile Combat (`--journey`) + Historical Version Registry (`ZBenchHarness`)** | **L5** | **Versioned Registry (`benchmarks/history.json`, `docs/BENCHMARK_HISTORY.md`, 28 mods):** **AC `balanced`:** Pure No-Adamantine `9.88 ms / 59.9 FPS / 313.3 KB/f / 183 spk` → `v0.2.0` `4.08 ms (2.42×) / 98.5 FPS / 21.5 KB/f (-93.1%) / 1 spk / 0/0/0 GC` (`normal`), `10.00 → 4.39 ms (2.27×) / 94.7 FPS / 34.8 KB/f` (`journey`). **Back-to-back `modpack-battery` (`v0.2.0` → `v0.2.1`):** `journey` alloc **`36.9 → 29.6 KB/f (-19.8%)`**, GC **`6/6/0 → 1/0/0`**, spikes `>25/>33ms` **`76/48 → 35/20 (-54%/-58%)`**, 1% Low **`23.0 → 34.5 (+50%)`**, work **`-3.8%`** (`D:other -8.7%`, `D:renderTiles2 -14.2%`, `U:players -7.7%`); `normal` alloc **`21.3 → 19.8 KB/f (-7.0%)`**, spikes **`6 → 2 (-67%)`** | `tools/bench-harness/` (`ZBenchHarness`), `scripts/bench-registry.sh` (power-source-aware epochs), `FastFnaBatchSystem`, `FrameBudgetGovernorSystem`, `FastLiquidSystem`, `FastModCompatSystem` (69 patches), `FastChatTextSystem` (5 hooks) | Full restore on `/adamantine off` & `Unload()`; zero-overhead standalone microscope harness |

---

## Master Checklist (Prioritized for Agents & Human Testing)

### A. Completed & Verified (`v0.2.1` — Keep Regressions at Zero)
- [x] **S01 [L5]** Rust AoSoA AVX2 `LightMap.Blur` + achromatic fast-path + portable runtime AVX2 (`19.25×`, `0.000E+000`)
- [x] **S02 [L4]** Hybrid CPU isolation: Linux 3-tier (`P[0-3]`, `E[4-11]`, exclude `LP-E`) + Windows P-core + lock-guarded reclaim
- [x] **S03–S05 [L4]** `FastColorSlice` (`3.7–13.3×`), `FastPlotTile` (`387×`, `0 B`), `FastRenderBlack`/`RenderWalls` (zero GPU leaks), `WallDrawing` fast IL culls
- [x] **S06–S13, S16–S18, S21–S23 [L4–L5]** Full 42-scenario `power-saver` A/B (`0` spikes, `-83.4%` alloc) AND 28-modpack 8/8 `>= 60 FPS` (`214308`: `60.6–116.9 FPS`, `0` spikes, `gc=0/0/0` on 7/8)
- [x] **S14–S15, S20 [L4]** OpenGL + `mesa_glthread` + `GCConserveMemory=1`, portable `.so` + `.dll` bundled, Workshop assets & MIT `LICENSE`

### B. Remaining Optional Live / Hardware Checks
- [ ] **S19 [L2 → L4]** Live multi-player Host & Play / Steam lobby invite co-op stress test (verify `SteamPresenceSystem` + `SpatialGridSystem` `netOffset` with real remote players).
- [ ] **S15/S20 [Release Gate]** Before each Steam Workshop release: verify `mod/Native/adamantine.dll` is up to date with `native/` (`./scripts/build-windows.sh` if `native/` changed), run a 3× consecutive *Reload Mods* check in-game with zero warnings/leaks, and push GitHub (`main` + version tag) alongside the Workshop upload.
- [ ] **S16 [Optional Phase 4]** If chasing even higher headroom above `60.6 FPS` in 28-mod `worm_boss_cluster` (`upd=7.83 ms + draw=7.30 ms`), profile `DrawProjectiles`, `DrawNPCs`, and `ProjectileLoader.ProjectileAI` via `./scripts/autotest-client.sh --modpack --scenarios worm_boss_cluster --frames 240 --warmup 180 --pass-mode adm --trace`.

---

## Agent Fast-Start Commands

```bash
# 1. Authoritative verification gate (5/5 Rust + clippy/check -D warnings + portable build + 11/11 real-CLR headless)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/verify.sh

# 2. Build + atomic install (safe while tModLoader is running)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/build-mod.sh

# 3. Real-GPU headless A/B suites (isolated disposable world — never touches user saves)
./scripts/autotest-client.sh --modpack --journey                                                              # 4×15s continuous traversal & mobile combat
./scripts/autotest-client.sh --modpack --scenarios savanna,spirit_ocean,cursed_coffin,squirrel_workshop,inventory_open,worm_boss_cluster,proj_barrage,underworld --frames 150 --warmup 30

# 4. CPU / GC Speedscope trace inside real-GPU autotest (NOTE: do NOT pass --trace-profile cpu-sampling!)
./scripts/autotest-client.sh --modpack --journey --pass-mode adm --trace
./scripts/autotest-client.sh --modpack --scenarios worm_boss_cluster --frames 240 --warmup 180 --pass-mode adm --trace
./scripts/autotest-client.sh --modpack --fargo-spirit --frames 120 --warmup 30 --pass-mode adm --trace --trace-profile gc-verbose

# 5. Inspect live Steam tModLoader log (NOT ~/.local/share/Terraria/tModLoader/Logs/)
grep -iE '\[Adamantine\]' ~/.local/share/Steam/steamapps/common/tModLoader/tModLoader-Logs/client.log | tail -n 30

# 6. Inspect recorded in-world CSV benchmarks & host RAM/power state
tail -n 10 ~/.local/share/Terraria/tModLoader/adamantine-bench.csv
free -h && powerprofilesctl get
```

### In-Game `/adamantine` Quick Reference
- `/adamantine status` — full telemetry (`Master`, `Bridge`, `Blur`, `P1/P2/P3`, `Slices`, `SolidCull`, `WallCull`, `BgCull`, `SlicedTile`, `Liquid`, `Paint`, `DrawBlack`, `SpatialGrid`, `DustCull`, `Rain`, `Affinity`, `BossBoost`, `Compat`, `Chat`, `Sound`, `Steam`)
- `/adamantine top` — sorted subsystem avg/peak ms, draw/cull savings, and modpack hook status
- `/adamantine profile [frames]` — zero-overhead-when-off live `Update`/`Draw` breakdown (`60–1800` frames, default `300`)
- `/adamantine bench [frames]` — live CSV frametime benchmark (`<SavePath>/adamantine-bench.csv`)
- `/adamantine on|off|toggle` — instant zero-reload master A/B switch (100% vanilla pass-through + CPU mask & Fargo detour restore)
- `/adamantine button on|off` — show/hide draggable Adamantine logo HUD toggle (right-drag to move)
- `/adamantine <light|spatial|slices|sliced|liquid|plot|black|walls|scan|cull|bg|dust|gore|weather|bossboost|scan-st> on|off` — per-kernel live A/B toggles
- `/adamantine metrics-interval <1-16>` / `/adamantine minimap-interval <1-12>` / `/adamantine parity on|off|reset` / `/adamantine reset-errors`

### Non-Negotiable Agent Guardrails
- **Never** hook `Lighting.GetColor(x, y)` (`0.20–0.37×` regression under `.NET 8` JIT).
- **Never** add swept-bbox pre-scans to `Collision.*` (`+0.30–0.48 ms` regression) or hook `MagicStorage.Edits.SolidTopCollisionHackILEdits` (`+0.27 ms` regression).
- **Never** attach a lone `ILHook` to a tiny hot method (`SyncProxy` overhead — use direct hook-array slot replacement, lazy detour gating, or inline inside an existing hook).
- **Never** put third-party mod patches or `TileLoader`/`ProjectileLoader` content scans in `ModSystem.Load()` — always use `PostSetupContent()`.
- **Never** hardcode `il.Body.Method.Parameters[N]` in an `ILHook` without `int baseIdx = il.Body.Method.HasThis ? 0 : 1;`.
- **Never** use `EmitDelegate` + `Remove()` inside large `Main.*` `ILHook`s — mutate instructions in place with direct `OpCodes.Call` and verify under real CLR in `HeadlessTestSuite`.
- **Never** leave Main-Thread `[ThreadStatic]` references to mod/third-party types or mutated external comparers/slots uncleaned in `Unload()` (pins collectible ALC on *Reload Mods*).
- **Never** couple `FastDustSystem.IsBossActive` to `BossAutoBoostEnabled` (silently disables boss throttles).
- **Never** remove `wide = "0.7"` from `native/Cargo.toml` or install *Not Quite Nitrate* alongside Adamantine.
- **Never** hardcode Roslyn compiler-generated ordinals (`<>c__DisplayClass66_0`, `<0>__MethodName`) — always match dynamically by prefix/suffix + delegate type.
- **Never** pass `--trace-profile cpu-sampling` to `dotnet-trace collect` (invalid profile; omit `--trace-profile` for CPU, use `gc-verbose` for GC).
- **Always** check running tModLoader PID start time vs build timestamp before attributing screenshots/CSV rows to a recent change.

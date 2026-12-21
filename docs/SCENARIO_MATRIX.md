# Scenario Optimization Matrix & Agent Checklist

Single source of truth for **every Terraria / tModLoader scenario**, its current **optimization level**, exact code/hooks, measured baseline, mod-conflict constraints, and next actionable verification gate.

> **Agent Rule:** Read this file before starting any optimization task. Update the scenario level, checklist box, and commit/evidence column in the same commit that changes behavior or adds a live benchmark.

---

## Optimization Level Scale

| Level | Meaning | Exit Criteria |
| --- | --- | --- |
| **L0 — Untouched** | Not yet inspected in IL or profiled live | — |
| **L1 — Mapped / Diagnosed** | IL / hook census / live screenshot attributed to exact methods | Documented root cause + conflict surface |
| **L2 — Guarded / Partial** | Safe fallback, throttle, or partial mitigation exists (or intentionally deferred) | Zero regression risk, toggleable |
| **L3 — Optimized + Headless Verified** | Kernel/hook implemented and passes `./scripts/verify.sh` parity & edge tests | `5/5` Rust + `11/11` headless PASS (`0` errors/warnings) |
| **L4 — Live Verified** | Confirmed in running `tModLoader` (`client.log` + `/adamantine status` + `F7` / `/adamantine bench`) | Measurable live win recorded in `docs/PROFILING.md` |
| **L5 — Target Locked** | Consistently hits/holds `~60 FPS` (`<= 16.67 ms`) in both `balanced` & `power-saver` with cool thermals | Reproducible 1,000+ frame CSV row in both power profiles |

---

## Master Scenario Matrix (Current HEAD: `power-saver` 60 FPS Optimization Cycle — Headless Verified)

| ID | Scenario / Biome / Effect | Level | Live Evidence | Primary Files / Hooks | Mod Conflict Surface |
| --- | --- | --- | --- | --- | --- |
| **S01** | **Lighting Blur (`LightMap.Blur`)** | **L5** | Achromatic AVX2 fast-path + pointer-direct transposes + AVX2 unpack: **`19.25×` (`0.093 ms`)** `160×100` / `0.000E+000` (`to_bits()` exact); live `0.47 ms` (`balanced`), `0.59–0.64 ms` (`power-saver`) | `native/src/light.rs`, `native/src/state.rs`, `mod/Core/FastLightSystem.cs`, `mod/Core/LightMapAccess.cs` | None (no other mod hooks `LightMap.Blur` or `Present`) |
| **S02** | **Hybrid CPU Topology (Intel P/E/LP-E)** | **L4** | Live `Main=P[0-3] Workers=E[4-11]` in **both** `balanced` & `power-saver` (`43–52 °C`); eliminated `120–166 ms` LP-E stalls | `mod/Core/PCoreAffinitySystem.cs` | Linux-only; skips cleanly on Windows/macOS |
| **S03** | **Tile Color Slices (`4Slice` / `9Slice` / `CornerColors`)** | **L4** | Bit-exact (`1632×4`, `3200` corners); flat zero-delegate `LightMapAccess` + `gb==1f` + all-zero 3×3 + 3-col streaming: **`4Slice 5.36 ms (8.28×)`**, **`9Slice 6.45 ms (13.31×)`**, **`CornerColors 7.56 ms (3.67×)`** + direct IL entrypoints | `mod/Core/FastColorSliceSystem.cs`, `mod/Core/LightMapAccess.cs` | None (`GetColor(x,y)` explicitly **rejected**: `0.20–0.37×` regression) |
| **S04** | **BFS Tile Plotting (`Utils.PlotTileArea`)** | **L4** | `149/149` unique exact, **`0 B` alloc**, **`392.33×`** (`461.6 → 1.2 µs/call`) | `mod/Core/FastPlotTileSystem.cs` | None |
| **S05** | **Black Overlay & Render Targets (`RenderBlack` / `RenderWalls` / `DrawBlack`)** | **L4** | In-place `ILHook` static `DepthStencilState.Default` (chains cleanly with all other mods' `RenderBlack`/`RenderWalls` hooks), single-threaded column-major `DrawBlack` (brightness-first int `q` + lazy `HasFullWater` + inlined `SolidTile`), `WallDrawing.DrawWalls` 3×3-safe pitch-black skip (vanilla + safe modded walls w/o `ModWall.PreDraw`) + `GetCornerColorsDirect` + **center-first `FullTileFast` (actuated/slope/half-block safe) + 4-read early-exit `DrawWallOutlinesFast` + O(1) `WallLoader.Pre/PostDraw` + `LoadWallFast`** (`WallFastIL(ft=True,out=True,wl=True,ld=True) OK`, `ModWallCull 6/6`) | `mod/Core/FastRenderBlackSystem.cs`, `mod/Core/FastAllocHooksSystem.cs` | `CalamityMod` `ILHook` + `Hook` on `DrawBlack` (`SunkenSeaBiome` delegated), `ILHook` on `WallDrawing.DrawWalls` (disjoint `IL_02a2..0317`) |
| **S06** | **Surface Forest (Day/Night, Open Sky)** | **L4** | `balanced` (`61395c1`, `00:03:26`, `1000f`): **`59.99 FPS`** (`P50=16.65`, **`P99=19.04`**, **`spikes=5/0.5%`**, `Render=2.33`, `Lighting=0.96`, `P3=0.39`, `RSS=1854 MB`); `power-saver` Corruption surface (`00:04:36`): **`56.05 FPS`** (`P50=16.35`, `P3=1.35`) | `mod/Core/FastScanSystem.cs` (sky + opaque-solid `ApplySurfaceLight` fast-path + dynamic `HEROsMod` whitelist) | `CalamityMod::GetTileLight` (`ModifyEmit` only acts when `!HasTile && LiquidAmount > 0`); `HEROsMod.LightHackGlobalWall` dynamically gated on `LightStrength <= 0` (`HerosWallWL 7/7`); unknown `GlobalWall.ModifyLight` disables skip |
| **S07** | **Dark Caves / Underground (Corruption/Ice/Stone)** | **L4** | `balanced` (`1848049`, `1000f`): **`59.03 FPS`** (`P3=0.75 ms`); `power-saver` (`6ca5b9a`, `09:36:48`, `1000f`): **`52.64 FPS`** (`P50=18.84`, `P95=23.52`, `spikes=42`, **`Lighting=1.73 ms`**, **`P4=0.52 ms`**, `Black=0.26`, `Render=15.40`: `Solid=6.56`, **`Bg=4.88`**, `Walls=2.02`, `Swap=553 MB`) — next test adds `FastSlicedTileSystem` (`2.60×`, `-77%` draws), Calamity `PostDraw` whitelist, Dirt/Fade/Cavern early cull | `mod/Core/FastScanSystem.cs`, `mod/Core/FastBlackSolidCullSystem.cs`, `mod/Core/FastSlicedTileSystem.cs`, `mod/Core/FastBackgroundCullSystem.cs` | `CalamityMod` `Hook` + `ILHook` on `DrawSingleTile` + whitelisted `FancyTileMergeGlobalTile.PostDraw`; `DrawSingleTile_SlicedBlock` & `BackgroundCull` have 0 conflicting hooks |
| **S08** | **Underground Background (`Main.DrawBackground`)** | **L4** | **`BgIL(sd=2/2, early=2/2, dirt=2/2, coal=4/4, dir=8)`** verified under real CLR (`0` `InvalidProgramException`): Dirt Layer & Dirt Fade pitch-black/3-wide occlusion culls, Cavern/Lower Cavern early cull before `Lighting.GetColor`, live `Lighting.GlobalBrightness` (fixes stale `_bgGb`), direct `bgStartX/Y` args, neighbor-read short-circuit, vertical 2-row coalescing; `6ca5b9a` cave was `Bg=4.88 ms` (pre-Dirt cull) | `mod/Core/FastBackgroundCullSystem.cs` | None (only `DrawBackgroundBlackFill` is hooked by `CalamityMod`) |
| **S09** | **Phase #1 / #2 (`MiniMap` + `SceneMetrics` + `Fargowiltas`)** | **L4** | Direct zero-alloc `TryRunFastScanMetrics` (single `TileType` read, O(1) music-box & `ModTile.NearbyEffects`, `Main.SceneMetrics` guard, `WorkshopDetection` 1× clear + `FargoGlobalTile` tile filter, `NearbyDispatch 9/9`) + single-threaded P-core `TryRunFastExportToMiniMap` (skips zero-light unexplored tiles), `MiniMapUpdateInterval=4` (`1..12`), `SceneMetricsInterval=1` default (100% safe for modded `NearbyEffects`; configurable `1..16` w/ adaptive `<=12` when `>1`), `12`-tile `long`-safe move threshold (`ScanBind 3/3 OK`) | `mod/Core/FastScanSystem.cs`, `mod/Core/DiagnosticsCommand.cs` | `Fargowiltas` hooks `SceneMetrics::ExportTileCountsToMain()` & `NearbyEffects`; `MagicStorage`/`SerousCommonLib` custom `SceneMetrics` pylon scans bypass via `ReferenceEquals(self, Main.SceneMetrics)` |
| **S10** | **Extreme Dust & Gore (`50×` Blood Moon / Spam)** | **L4** | Exact Bresenham cap (`6000 → 2400` in 1 pass, `500/500 customData` kept, **`8.2 µs`**); gore culled in **`PreUpdateGores()`** & dust in **`PreUpdateDusts()`** + **`On_Dust.NewDust`** early-reject (off-screen & `>= 2×` cap, bounds refreshed every tick); `power-saver` `worm_boss_cluster` `spikes 180→0` (`15.69 ms`, `2.42×`, `alloc 114→74 KB/f`) | `mod/Core/FastDustSystem.cs`, `mod/Core/FastSoundSystem.cs` | `CatalystMod` hooks `Gore::NewGore`; Adamantine never hooks `NewGore` |
| **S11** | **Underworld / Hell (`ApplyHellLight`, WoF, Brimstone Crag)** | **L3** | `0fa5698` (`10:24:52`, `PID 599411`, pre-`0902f61`) Yharon + Eidolon Wyrm (`1800f`, `power-saver`): `43.59 FPS / 22.941 ms` (`P50=19.94`, `Render=11.55`, `Solid=8.49`, `P3=5.05`, `Swap=677 MB`); now `HellScan 6/6 + HellAir 9/9 exact`: skips dry full opaque non-lighted blocks AND open-air/opaque-wall dry tiles (eliminating per-tile `Math.Sin` + `GetTileLight`) while preserving `Hellstone`, stained glass & open lava (`CalamityMod` `ModLavaStyleSystem`) | `mod/Core/FastScanSystem.cs` | Same `CalamityMod::ModifyEmit` (`ModLavaStyleSystem` on lava!) + `HEROsMod` dynamic `LightStrength` gate |
| **S12** | **Early Bosses (EoW / Queen Bee / Dark Arenas)** | **L2** | `f8e397d` `power-saver` EoW: `39–42 FPS` (before `d75be39`, `1848049`, `c4c6421`, `2590b2f`) | All above systems | Needs fresh live re-test on `>= 2590b2f` |
| **S13** | **Bright Open Biomes (Glowing Mushroom / Hallow / Sunken Sea)** | **L3** | `power-saver` `115317`: **`0` spikes across all 42 scenarios (`565→0`)**, `alloc 96.4→16.0 KB/f` (`-83.4%`, `6.04×` less GC), **`1` GC total**; `FastTilePaintSystem` (`4/4`) + `FastChatTextSystem` (`3/3`) + zero-trampoline `DrawBasicTile` ILHook + vertical column coalescing (`SlicedTile9`: **`4.22–4.41×`, `AvgDraws=1.44/9`, `84%` saved**) | `mod/Core/FastBlackSolidCullSystem.cs`, `mod/Core/FastSlicedTileSystem.cs`, `mod/Core/FastTilePaintSystem.cs`, `mod/Core/FastChatTextSystem.cs` | `CalamityMod` hooks `DrawSingleTile` (`Hook` + `ILHook`) and `DrawBasicTile` (`Hook`); `FastTilePaintSystem` restores default comparers on `Unload()` |
| **S14** | **Graphics API / Launcher / Compositor / RAM** | **L4** | OpenGL + `mesa_glthread=true` + `DOTNET_GCConserveMemory=1` beats Vulkan (`+11–14 FPS`, `-986 MB` RAM); `direct_scanout = 0` fixed Noctalia; `Lights` removed; **external RAM pressure (`13/15 GiB`, `222–621 MB` swap) causes `P99/max` spikes** | `scripts/configure-graphics.sh`, `start-tModLoader.sh`, Hyprland config | Keep `Lights` disabled for cool laptop |
| **S15** | **Packaging, Icons & Cross-OS Sharing** | **L4** | Both portable `x86-64` Linux `libadamantine.so` (`668K`) and Windows `adamantine.dll` (`1.2M`, runtime AVX2 dispatch) bundled inside `Adamantine.tmod` (`922K`); `icon.png`/`icon_small.png`, `.github/workflows/build.yml` (Linux/Windows/macOS) | `native/src/light.rs`, `scripts/build-native.sh`, `scripts/build-windows.sh`, `.github/workflows/build.yml` | Windows/macOS safely fall back to C# kernels if native lib absent |
| **S16** | **Hardmode / Bullet-Hell Bosses (Empress, Providence, Plantera, Plaguebringer, DoG, SCal)** | **L4** | Live 5-boss A/B (`1920×1200`, surface): pre-`SpatialGrid` (`35f0aef`, `15:24:32`, `1000f`) `41.09 FPS / 24.34 ms (spikes=403, Projs=3.92–6.35 ms)` → post-`SpatialGrid` (`010cfa3`, `15:36:23` & `15:38:30`, `1000f`): **`54.04 FPS / 18.51 ms (P50=18.06, P95=23.64, P99=26.28, spikes=20, -95% spikes)`**, **`Projs=1.12 ms` (`3.5–5.7×` faster)**, `SpatialGrid(IL=True): skip=52512, filt=52099`, `SolidCull(IL=True,mod=70)`, `P2=0.50–0.56 ms`, `Total Lighting=1.84–2.04 ms`. Underground 5-boss (`power-saver @ 1.3 GHz`, `1570×981`, `15:40:50`, `Swap=870 MB`): `43.4 FPS / 23.04 ms`. Extreme 10+ boss / `154` active NPCs (`power-saver @ 1.3 GHz`, `1920×1200`, `15:46`, `Swap=752 MB`, pre-`ddcdcdd`): `31.4 FPS / 31.80 ms` (`Projs=6.67`, `NPCs=3.12`, `Players=2.62`, `DrawNPCs=2.94`, `DrawUI=2.41`, `SpatialGrid skip=706559 filt=946406`) → upgraded `SpatialGrid` to stack-local `SpatialCursor` + `tzcnt` set-bit iteration (visits `popcount` NPCs instead of all `200`, re-entrancy safe) | `mod/Core/SpatialGridSystem.cs`, `mod/Core/InGameProfilerSystem.cs`, `mod/Core/FastDustSystem.cs` | `CalamityMod` has `2× ILHook` on `Projectile::Damage` (zero instructions removed; disjoint); `563` custom `Colliding` projectile types cleanly excluded |
| **S17** | **Weather Events (Rain, Storm, Blizzard, Sandstorm)** | **L4** | Live verified in 5-boss Rain (`15:36`, `010cfa3`): `Rain(d/s/c): 1287431/119087/15895` + `Sandstorm.EmitDust` zero-alloc `WeightedRandom<Color>` (`Weather 5/5 exact`) | `mod/Core/FastWeatherSystem.cs`, `mod/Core/FastAllocHooksSystem.cs` | None on `DrawRain`/`Rain.Update`/`EmitDust`; `CalamityMod` only has `ILHook` on `Sandstorm::HasSufficientWind()` |
| **S18** | **Water / Oceans / Sulphurous Sea / Abyss / Waterfalls** | **L3** | `power-saver` `ocean_water` (`113644`): `9.45 → 4.91 ms` (`1.92×`, `118.7 FPS`, `alloc 17 KB/f`, `0→0` spikes); `liquid_cascade` `9.72 → 4.75 ms` (`2.05×`); `FastLiquidSystem` adds `SetWaveMaskData` dirty-gate + `GameUpdateCount` dedup; `6ca5b9a` Sulphurous/Abyss `35.94 FPS`, Phase 3.14 adds dynamic `HEROsMod` whitelist & safe modded culls | `mod/Core/FastLiquidSystem.cs`, `mod/Core/FastScanSystem.cs`, `mod/Core/FastAllocHooksSystem.cs`, `mod/Core/FastBlackSolidCullSystem.cs` | **`CalamityMod`** `SpecialLiquidDrawingSystem` (`ILHook`s on `DrawNormalLiquids`, `InternalPrepareDraw`, `ModifyEmit`) + `IGlowMaskTile` excluded from modded solid cull; **`HEROsMod`** `LightHackGlobalWall` dynamically gated |
| **S19** | **Multiplayer Co-op & Steam Lobby Presence** | **L2** | `side = Client` works without forcing friends to install; `SteamPresenceSystem` implemented | `mod/Core/SteamPresenceSystem.cs`, `mod/build.txt` | Needs live co-op stress test (invasions/bosses) |
| **S20** | **Steam Workshop Public Release** | **L4** | Published as Friends-Only test (`id=3859750416`), open-source GitHub repo (`https://github.com/arthur-og/adamantine`) set as `homepage` in `mod/build.txt`, MIT `LICENSE`, `icon_workshop.png` (`512×512`), `description_workshop.txt`, both Linux `.so` + Windows `.dll` bundled | `mod/build.txt`, `mod/icon_workshop.png`, `mod/description_workshop.txt`, `LICENSE` | Ready for Workshop update & public toggle |
| **S21** | **Non-Standard Lighting (`Retro` / `Trippy` / Third-Party Mods)** | **L2** | Clean fallback in `LightMapAccess`, `FastColorSlice`, `FastBlackSolidCull` | All `LightMapAccess` callers | Needs quick in-game smoke check switching lighting modes |

---

## Master Checklist (Prioritized for Agents & Human Testing)

### A. Completed Foundation (Keep Regressions at Zero)
- [x] **S01 [L5]** Rust AoSoA AVX2 `LightMap.Blur` + portable runtime AVX2 dispatch (`7e35f01`) + unified `LightMapAccess` (`e3a69f9`)
- [x] **S02 [L4]** 3-tier relative topology detection (`P[0-3]`, `E[4-11]`, exclude `LP-E[12-13]` in both `balanced` & `power-saver`) (`04dfe42`)
- [x] **S03 [L4]** Bit-exact `GetColor4Slice`, `GetColor9Slice`, `GetCornerColors` (`4.13–16.17×`); rejected `GetColor(x,y)` (`0.20–0.40×`)
- [x] **S04 [L4]** Zero-alloc `O(V)` `Utils.PlotTileArea` (`392.33×`, `0 B`)
- [x] **S05 [L4]** `RenderBlack` / `RenderWalls` static `DepthStencilState.Default` + parallel `DrawBlack` w/ `SunkenSeaBiome` delegation (`c63f444`, `04dfe42`)
- [x] **S06 [L4]** Zero-alloc `ExportTo` + IL-verified surface sky & opaque-solid fast-paths (`893fac7`, `c4c6421`)
- [x] **S07 [L4]** IL-verified underground `GetTileLight` zero-skip (`1848049`, `P3 = 0.75 ms` live!) + `FastBlackSolidCull` (`GetColor`-first + `PreDrawTiles` hoist)
- [x] **S08 [L4]** `FastBackgroundCull` (`CanShowBg` fix + LightMap-first + `BgIL(sd=2/2, early=2/2, dirt=2/2, coal=4/4, dir=8)` Dirt/Fade/Cavern early cull + live `GlobalBrightness` + direct `bgStartX/Y` + vertical 2-row coalescing, zero `InvalidProgramException`)
- [x] **S09 [L4]** Direct `TryRunFastScanMetrics` + P-core `TryRunFastExportToMiniMap` + `P1/P2` stagger + `SceneMetricsInterval=4` (`1..16`, adaptive `<=12`) + `MiniMapUpdateInterval=4` (`1..12`) + `12`-tile move threshold
- [x] **S10 [L3]** Exact Bresenham dust cap (`6000 → 2400`) in `PreUpdateDusts()` + off-screen `Gore` culling in `PreUpdateGores()` (`d75be39`, `e3a69f9`)
- [x] **S11 [L3]** IL-verified `ApplyHellLight` solid-opaque (`dc41a0b`) + open-air/opaque-wall fast-path (`HellAir 9/9`, preserves open lava for `CalamityMod.ModLavaStyleSystem`)
- [x] **S13 [L3]** Zero-trampoline `TileDrawing.Draw` solid cull w/ Calamity `FancyTileMergeGlobalTile.PostDraw` whitelist (`TileCullIL OK`) + `FastSlicedTileSystem` (`2.60×`, `AvgDraws=2.09/9`, `-77%` draws, `1000/1000` bit-exact, `4000×256` px exact) + `WallDrawing.DrawWalls` pitch-black skip, direct `GetCornerColorsDirect`, center-first `FullTileFast`, 4-read `DrawWallOutlinesFast`, O(1) `WallLoader` bypass, & `LoadWallFast` (`WallFastIL(ft=True,out=True,wl=True,ld=True) OK`) + `FastScanSystem` `AmbiguousMatchException` overload fix + `FastAllocHooksSystem` 6 in-place zero-alloc `ILHook`s (`AllocILHooks 6/6 OK`, `Reuse OK`)
- [x] **S14 [L4]** OpenGL + `mesa_glthread=true` + `GCConserveMemory=1` + `direct_scanout = 0` + `Lights` removed
- [x] **S15 [L3]** Portable `x86-64` `.so`, crimson `icon.png`/`icon_small.png` (`a26243b`, zero WARN), `scripts/build-windows.sh` + `.github/workflows/build.yml`
- [x] **S17 [L3]** `FastWeatherSystem` (`Main.DrawRain` + `Rain.Update` culling, hoisted `TextureAssets.Rain.Value`, `Weather 5/5 exact`, `/adamantine weather on|off`)
- [x] **S20 [L3]** `mod/icon_workshop.png` (`512×512`) + `mod/description_workshop.txt` (`buildIgnore` configured for clean `-server` packaging)

### B. Immediate Live Verification Queue (Do Next on `>= 2590b2f`)
- [x] **S08 → L4** Confirmed `ILHook Terraria.Main::DrawBackground()` loaded cleanly in `client.log` (`23:59:54.139`) with **zero** `[WARN] InvalidProgramException` on `61395c1`. Next: check `bg0=True,il=6` and `BgCull` hit rate via `/adamantine status` to diagnose **`Bg=4.96 ms`** in `power-saver` caves.
- [ ] **S09 → L5** Record **`counts=...ms`** and **`eff=...`** from `/adamantine status` to split `SceneMetrics` vanilla vs `Fargowiltas::ExportTileCountsToMain`.
  - *If `counts > 2.5 ms`:* investigate safe `Fargowiltas` throttle or `SceneMetrics` optimization.
- [ ] **S06 → L5** `balanced` Forest locked **`59.99 FPS` (`P99=19.04`, `spikes=5`)** (`00:03:26`), `power-saver` Corruption surface hit **`56.05 FPS` (`P50=16.35`, `P3=1.35`)** (`00:04:36`). Still need a clean **Forest (`power-saver`)** CSV row on `>= 61395c1` to verify `L5` across both profiles (compare vs pre-`c4c6421` `49.22 FPS`).
- [ ] **S06/S07** Run A/B `/adamantine scan-st off` vs `/adamantine scan-st on` in both `balanced` & `power-saver` and lock the winner default.
- [ ] **S13 → L2/L3** Re-run `/adamantine status` + `/adamantine bench 1000` in **Glowing Mushroom** (`>= 2590b2f`) and record real `SolidCull` hit rate (`CulledTiles / Total`).
- [ ] **S11 → L4** Enter **Underworld / Hell**, verify visuals (`Hellstone`, lava, stained glass) + `F7` `Phase #3` + `zeroSkip=%`.
- [ ] **S12 → L4** Re-test **Eater of Worlds / Queen Bee** on `>= 2590b2f` (`power-saver` and `balanced`).
- [ ] **S14** Re-check `free -h` / `VmSwap` after external RAM cleanup to verify `P99/max` spikes collapse.

### C. New Optimization Research & Implementation Queue
- [x] **S17 → L4** Validated `FastWeatherSystem` live during 5-boss Rain (`Rain(d/s/c): 1287431/119087/15895`).
- [ ] **S13 [L1 → L3]** `DrawBackground` `IEEERemainder` verified **not** hot (`2/18` in loops; skip rewrite). After live `SolidCull` hit rate check: inspect `TileDrawing.DrawSingleTile` (`CalamityMod` hook compatibility).
- [x] **S16 [L2 → L4]** Live 1,800-frame `/adamantine profile` proved `Projs = 6.35 ms` (67% of `Update`); wired `SpatialGridSystem` into `IL_Projectile.Damage` (`495e102`): live 5-boss bench jumped **`41.09 → 54.04 FPS`**, **`spikes 403 → 20` (`-95%`)**, **`Projs 6.35 → 1.12 ms` (`5.7×`)**.
- [x] **S18 [L3]** `FastLiquidSystem` (`PrepareDraw` per-frame dedup + `DrawNormalLiquids` in-place `GetCornerColorsDirect` & `DrawTileInWaterFast`, `LiquidIL(c=1,lp=1)`, `PrepDedup 8/8`) + water-aware `FastScanSystem` (`WaterScan 7/7`, keeps emissive Sulphurous/Sunken Sea open water)
- [ ] **S18 → L4** Re-test **Sulphurous Sea / Abyss** after restarting tModLoader into `>= Phase 3.14` (`Water`, `Walls`, `Bg`, `P3`, `skip=on,heros=wl`, `SolidCull(mod=...)`, `prep(dedup=...)`).
- [ ] **S19 [L2 → L4]** Test co-op Host & Play + Steam lobby invite + heavy invasion (`Goblin`/`Pirate`/`Blood Moon`).
- [ ] **S21 [L2 → L4]** Smoke-test switching lighting modes (`Color` → `White` → `Retro` → `Trippy` → `Color`) and 3× consecutive *Reload Mods* with zero warnings/leaks.

### D. Publishing / Cross-Platform Queue
- [x] **S15 → L4** Portable `mod/Native/adamantine.dll` (`1.2M`) cross-compiled and bundled alongside `libadamantine.so` (`668K`) inside `Adamantine.tmod`.
- [x] **S20** Workshop item uploaded (`id=3859750416`), `mod/icon_workshop.png` (`512×512`), `mod/description_workshop.txt`, MIT `LICENSE`, and `homepage = https://github.com/arthur-og/adamantine` set in `mod/build.txt`.

---

## Agent Fast-Start Commands

```bash
# Full verification gate (Rust tests + check -D warnings + portable build + 11/11 real-CLR headless suites)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/verify.sh

# Build + atomic install (safe while tModLoader is running)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/build-mod.sh

# Inspect live tModLoader log (active Steam path, NOT ~/.local/share/Terraria/tModLoader/Logs/)
grep -iE '\[Adamantine\]' ~/.local/share/Steam/steamapps/common/tModLoader/tModLoader-Logs/client.log | tail -n 20

# Inspect recorded in-world CSV benchmarks
tail -n 10 ~/.local/share/Terraria/tModLoader/adamantine-bench.csv

# Check live RAM/swap & power profile
free -h && powerprofilesctl get
```

### In-Game Diagnostics Quick Reference
- `/adamantine status` — check `Master: ON|OFF`, `Main=P[0-3] Workers=E[4-11]`, `bg0=True,dirt=2/2,coal=True`, `SolidCull(IL=True,mod=...)`, `WallCull(IL=True,ft=True,out=True,wl=True)`, `SlicedTile(saved=...,fb=...)`, `Liquid(il=True) prep=... (dedup=...)`, `skip=on|off[,heros=wl]`, `zeroSkip=%`, `P2 Metrics(int=...,eff=...) counts=...ms`, `BgCull`, `Rain(d/s/c)`, `Blur us`, `Parity`.
- `/adamantine on|off|toggle` — instant zero-reload master ON/OFF A/B switch (100% vanilla pass-through + P/E-core mask restore).
- `/adamantine button on|off` (or Mod Configuration → `Show Toggle Button`) — show/hide draggable Adamantine logo HUD button (left-click toggle, right-drag move).
- `/adamantine bench 1000` — run 1,000-frame CSV benchmark (60-frame warmup).
- `/adamantine <light|slices|sliced|liquid|plot|black|cull|bg|gore|weather|scan-st> on|off` — live A/B toggles (auto-reset stats).
- `/adamantine metrics-interval <1-16>` / `/adamantine minimap-interval <1-12>` — tune Phase #1/#2 intervals.

### Non-Negotiable Agent Guardrails
- **Never** hook `Lighting.GetColor(x, y)` (measured `0.20–0.40×` regression under `.NET 8` JIT).
- **Never** remove `wide = "0.7"` from `native/Cargo.toml` (non-AVX2 fallback in `native/src/light.rs`).
- **Never** install `Not Quite Nitrate` alongside Adamantine (redundant hooks).
- **Never** wire `SpatialGridSystem` into `Projectile.Damage` without a real `dotnet-trace` boss capture.
- **Never** use `EmitDelegate` + `Remove()` inside large `Main.*` `ILHook`s — mutate instructions in place with direct `OpCodes.Call` and test under real CLR in `HeadlessTestSuite`.
- **Always** check the running tModLoader PID start time against the commit timestamp before attributing a screenshot or CSV row to a recent commit.

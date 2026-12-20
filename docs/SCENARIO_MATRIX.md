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
| **L3 — Optimized + Headless Verified** | Kernel/hook implemented and passes `./scripts/verify.sh` parity & edge tests | `4/4` Rust + `10/10` headless PASS (`0` errors/warnings) |
| **L4 — Live Verified** | Confirmed in running `tModLoader` (`client.log` + `/adamantine status` + `F7` / `/adamantine bench`) | Measurable live win recorded in `docs/PROFILING.md` |
| **L5 — Target Locked** | Consistently hits/holds `~60 FPS` (`<= 16.67 ms`) in both `balanced` & `power-saver` with cool thermals | Reproducible 1,000+ frame CSV row in both power profiles |

---

## Master Scenario Matrix (Current HEAD: `FastWeatherSystem + Workshop Prep`)

| ID | Scenario / Biome / Effect | Level | Live Evidence | Primary Files / Hooks | Mod Conflict Surface |
| --- | --- | --- | --- | --- | --- |
| **S01** | **Lighting Blur (`LightMap.Blur`)** | **L5** | `10.08–16.48×` headless (`0.000E+000`); live `0.47 ms` (`balanced`), `0.59–0.64 ms` (`power-saver`); `LightingEngine.Present` hook invalidates `LightMapAccess` on every buffer swap | `native/src/light.rs`, `mod/Core/FastLightSystem.cs`, `mod/Core/LightMapAccess.cs` | None (no other mod hooks `LightMap.Blur` or `Present`) |
| **S02** | **Hybrid CPU Topology (Intel P/E/LP-E)** | **L4** | Live `Main=P[0-3] Workers=E[4-11]` in **both** `balanced` & `power-saver` (`43–52 °C`); eliminated `120–166 ms` LP-E stalls | `mod/Core/PCoreAffinitySystem.cs` | Linux-only; skips cleanly on Windows/macOS |
| **S03** | **Tile Color Slices (`4Slice` / `9Slice` / `CornerColors`)** | **L4** | Bit-exact (`1632×4`, `3200` corners); `4Slice 2.76×`, `9Slice 16.17×`, `CornerColors 7.26×` | `mod/Core/FastColorSliceSystem.cs`, `mod/Core/LightMapAccess.cs` | None (`GetColor(x,y)` explicitly **rejected**: `0.20–0.40×` regression) |
| **S04** | **BFS Tile Plotting (`Utils.PlotTileArea`)** | **L4** | `149/149` unique exact, **`0 B` alloc**, **`392.33×`** (`461.6 → 1.2 µs/call`) | `mod/Core/FastPlotTileSystem.cs` | None |
| **S05** | **Black Overlay & Render Targets (`RenderBlack` / `RenderWalls` / `DrawBlack`)** | **L4** | Reuses `DepthStencilState.Default`, removes `Stopwatch`, parallel spans; `Black=0.00 ms` in dark caves | `mod/Core/FastRenderBlackSystem.cs` | `CalamityMod` `ILHook` + `Hook` on `DrawBlack` (**delegates to `orig` in `SunkenSeaBiome`**) |
| **S06** | **Surface Forest (Day/Night, Open Sky)** | **L4** | `balanced` (`86857e0`, `1800f`): **`58.74 FPS`** (`P50=16.77`, `1.6%` spikes, `44–47 °C`), live **`61 FPS (100%)`**, **`P3=0.83 ms`** (`5.0×` drop); `power-saver` (`1848049`, pre-surface-skip): `49.22 FPS` | `mod/Core/FastScanSystem.cs` (sky + opaque-solid `ApplySurfaceLight` fast-path) | `CalamityMod::GetTileLight` (`ModifyEmit` only acts when `!HasTile && LiquidAmount > 0`); auto-disables if `WallLoader.HookModifyLight.Length > 0` |
| **S07** | **Dark Caves / Underground (Corruption/Ice/Stone)** | **L4** | `balanced` (`1848049`, `1000f`): **`59.03 FPS`** (`P50=16.73`, `1.7%` spikes), **`P3=0.75 ms` (`7×` drop)**, **`Total Lighting=1.23 ms`**, **`Total Render=8.28 ms`**; Ice `power-saver`: `52.44 FPS` | `mod/Core/FastScanSystem.cs`, `mod/Core/FastBlackSolidCullSystem.cs`, `mod/Core/FastBackgroundCullSystem.cs` | `CalamityMod` `Hook` + `ILHook` on `DrawSingleTile`; `BackgroundCull` has no conflicting hooks |
| **S08** | **Underground Background (`Main.DrawBackground`)** | **L3** | `BgCull 5/5` exact + `WallLightAt` inlined (`6→3` reads) + **`BgILHook OK`** (`2590b2f` fixed `InvalidProgramException`!) | `mod/Core/FastBackgroundCullSystem.cs` | None (only `DrawBackgroundBlackFill` is hooked by `CalamityMod`) |
| **S09** | **Phase #1 / #2 (`MiniMap` + `SceneMetrics` + `Fargowiltas`)** | **L4** | Live stagger verified (`P1=1.11 / P2=0.00 ms` in `20:40:41`), `eff=` & `counts=` telemetry added (`1848049`) | `mod/Core/FastScanSystem.cs`, `mod/Core/DiagnosticsCommand.cs` | `Fargowiltas` hooks `SceneMetrics::ExportTileCountsToMain()` |
| **S10** | **Extreme Dust & Gore (`50×` Blood Moon / Spam)** | **L3** | Exact Bresenham cap (`6000 → 2400` in 1 pass, `500/500 customData` kept, **`8.2 µs`**); gore culled in **`PreUpdateGores()`** (before `8.85 KB` `Gore.Update`) & dust in **`PreUpdateDusts()`** (before `23.9 KB` `Dust.UpdateDust`) | `mod/Core/FastDustSystem.cs` | `CatalystMod` hooks `Gore::NewGore`; Adamantine never hooks `NewGore` |
| **S11** | **Underworld / Hell (`ApplyHellLight`, WoF, Brimstone Crag)** | **L3** | `HellScan 6/6 exact` (`dc41a0b`); skips dry full opaque non-lighted blocks while keeping `Hellstone` & lava | `mod/Core/FastScanSystem.cs` | Same `CalamityMod::ModifyEmit` + `WallLoader.HookModifyLight` guards |
| **S12** | **Early Bosses (EoW / Queen Bee / Dark Arenas)** | **L2** | `f8e397d` `power-saver` EoW: `39–42 FPS` (before `d75be39`, `1848049`, `c4c6421`, `2590b2f`) | All above systems | Needs fresh live re-test on `>= 2590b2f` |
| **S13** | **Bright Open Biomes (Glowing Mushroom / Hallow / Sunken Sea)** | **L1** | Mushroom (`16:16:53`, `f8e397d`): `42.69 FPS`, **`Solid Tiles=13.19 ms`** (`66%` of Render) | `mod/Core/FastBlackSolidCullSystem.cs` (reordered `GetColor` before 4 neighbors + hoisted `PreDrawTiles` guard) | `CalamityMod` hooks `DrawSingleTile` (`Hook` + `ILHook`) and `DrawBasicTile` (`Hook`) |
| **S14** | **Graphics API / Launcher / Compositor / RAM** | **L4** | OpenGL + `mesa_glthread=true` + `DOTNET_GCConserveMemory=1` beats Vulkan (`+11–14 FPS`, `-986 MB` RAM); `direct_scanout = 0` fixed Noctalia; `Lights` removed; **external RAM pressure (`13/15 GiB`, `222–621 MB` swap) causes `P99/max` spikes** | `scripts/configure-graphics.sh`, `start-tModLoader.sh`, Hyprland config | Keep `Lights` disabled for cool laptop |
| **S15** | **Packaging, Icons & Cross-OS Sharing** | **L3** | Portable `x86-64` `.so` (`664K`) w/ runtime AVX2 dispatch (`7e35f01`), `icon.png` + `icon_small.png` (`a26243b`, zero WARN), `scripts/build-windows.sh` + `.github/workflows/build.yml` (`dc41a0b`) | `native/src/light.rs`, `scripts/build-native.sh`, `scripts/build-windows.sh`, `.github/workflows/build.yml` | Windows/macOS safely fall back to C# kernels if native lib absent |
| **S16** | **Hardmode / Bullet-Hell Bosses (DoG, Exo Mechs, SCal, Astrum Deus)** | **L2** | `SpatialGridSystem` ready (`8.51–12.43×` headless), **no `Projectile.Damage` consumer wired** | `mod/Core/SpatialGridSystem.cs` | `CalamityMod` has `2× ILHook` on `Projectile::Damage`; **`433` custom `Colliding` projectile types** |
| **S17** | **Weather Events (Rain, Storm, Blizzard, Sandstorm)** | **L3** | `FastWeatherSystem` (`Main.DrawRain` + `Rain.Update` culling, `Weather 5/5 exact`) + `FastAllocHooksSystem` (`Sandstorm.EmitDust` zero-alloc `WeightedRandom<Color>`) | `mod/Core/FastWeatherSystem.cs`, `mod/Core/FastAllocHooksSystem.cs` | None on `DrawRain`/`Rain.Update`/`EmitDust`; `CalamityMod` only has `ILHook` on `Sandstorm::HasSufficientWind()` |
| **S18** | **Water / Oceans / Sulphurous Sea / Abyss / Waterfalls** | **L1** | Live `Water Tiles=0.74–1.42 ms`; `InternalPrepareDraw` (`5.37 KB`, `1959` instr) mapped | Candidate: `LiquidRenderer`, `WaterfallManager` | **`CalamityMod` has `2× ILHook` on `DrawNormalLiquids`, `ILHook` on `InternalPrepareDraw`, `2× Hook` on `DrawWaterfall`, `Hook` on `StylizeColor`/`AddLight`** |
| **S19** | **Multiplayer Co-op & Steam Lobby Presence** | **L2** | `side = Client` works without forcing friends to install; `SteamPresenceSystem` implemented | `mod/Core/SteamPresenceSystem.cs`, `mod/build.txt` | Needs live co-op stress test (invasions/bosses) |
| **S20** | **Steam Workshop Public Release** | **L3** | Name `Adamantine` free on web search; `icon_workshop.png` (`512×512`) + `description_workshop.txt` ready (`buildIgnore` keeps `.tmod` clean under `-server`) | `mod/build.txt`, `mod/icon_workshop.png`, `mod/description_workshop.txt` | Confirm name in Mod Browser + add GitHub `homepage` & `adamantine.dll` before public release |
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
- [x] **S08 [L3]** `FastBackgroundCull` (`ShouldDrawBackgroundTileAt` + inlined `WallLightAt`) + **fixed** `Main.DrawBackground` in-place zero-alloc `ILHook` (`2590b2f`)
- [x] **S09 [L4]** `SceneMetricsInterval = 4` (adaptive `<= 8`), `P1/P2` stagger (`2c9e84c`), `eff=` & `counts=` telemetry (`1848049`)
- [x] **S10 [L3]** Exact Bresenham dust cap (`6000 → 2400`) in `PreUpdateDusts()` + off-screen `Gore` culling in `PreUpdateGores()` (`d75be39`, `e3a69f9`)
- [x] **S11 [L3]** IL-verified `ApplyHellLight` solid-opaque fast-path (`dc41a0b`)
- [x] **S13 [L3]** `FastAllocHooksSystem`: 6 in-place zero-alloc `ILHook`s (`0` incoming mid-sequence branches verified): `TileDrawing.Draw` (`2× Stopwatch`), `WallDrawing.DrawWalls` (`1× Stopwatch`), `Main.DoDraw` (`2× Stopwatch`), `Main.DrawInterface` (`List<GameInterfaceLayer>` copy), and lazy Main-Thread `Sandstorm.EmitDust` (`WeightedRandom<Color>`) (`AllocILHooks 6/6 OK`, `Reuse OK`)
- [x] **S14 [L4]** OpenGL + `mesa_glthread=true` + `GCConserveMemory=1` + `direct_scanout = 0` + `Lights` removed
- [x] **S15 [L3]** Portable `x86-64` `.so`, crimson `icon.png`/`icon_small.png` (`a26243b`, zero WARN), `scripts/build-windows.sh` + `.github/workflows/build.yml`
- [x] **S17 [L3]** `FastWeatherSystem` (`Main.DrawRain` + `Rain.Update` culling, hoisted `TextureAssets.Rain.Value`, `Weather 5/5 exact`, `/adamantine weather on|off`)
- [x] **S20 [L3]** `mod/icon_workshop.png` (`512×512`) + `mod/description_workshop.txt` (`buildIgnore` configured for clean `-server` packaging)

### B. Immediate Live Verification Queue (Do Next on `>= 2590b2f`)
- [ ] **S08 → L4** Confirm `bg0=True` in `/adamantine status` and **zero** `[WARN] InvalidProgramException` in `client.log`.
- [ ] **S09 → L5** Record **`counts=...ms`** and **`eff=...`** from `/adamantine status` to split `SceneMetrics` vanilla vs `Fargowiltas::ExportTileCountsToMain`.
  - *If `counts > 2.5 ms`:* investigate safe `Fargowiltas` throttle or `SceneMetrics` optimization.
- [ ] **S06 → L5** Re-run `/adamantine bench 1000` in **Forest (`power-saver`)** on `>= 2590b2f` (compare against `20:24:26` `49.22 FPS` / `P3=4.15 ms` before `c4c6421`).
- [ ] **S06/S07** Run A/B `/adamantine scan-st off` vs `/adamantine scan-st on` in both `balanced` & `power-saver` and lock the winner default.
- [ ] **S13 → L2/L3** Re-run `/adamantine status` + `/adamantine bench 1000` in **Glowing Mushroom** (`>= 2590b2f`) and record real `SolidCull` hit rate (`CulledTiles / Total`).
- [ ] **S11 → L4** Enter **Underworld / Hell**, verify visuals (`Hellstone`, lava, stained glass) + `F7` `Phase #3` + `zeroSkip=%`.
- [ ] **S12 → L4** Re-test **Eater of Worlds / Queen Bee** on `>= 2590b2f` (`power-saver` and `balanced`).
- [ ] **S14** Re-check `free -h` / `VmSwap` after external RAM cleanup to verify `P99/max` spikes collapse.

### C. New Optimization Research & Implementation Queue
- [ ] **S17 → L4** Validate `FastWeatherSystem` live during Rain/Storm/Blizzard (`Rain(d/s/c)`) and Sandstorm (`il=6` zero-alloc `WeightedRandom<Color>`).
- [ ] **S13 [L1 → L3]** `DrawBackground` `IEEERemainder` verified **not** hot (`2/18` in loops; skip rewrite). After live `SolidCull` hit rate check: inspect `TileDrawing.DrawSingleTile` (`CalamityMod` hook compatibility).
- [ ] **S16 [L2 → L4]** Capture real `dotnet-trace` (`./scripts/profile-tml.sh`) during Hardmode / Calamity bullet-hell boss fight (`DoG` / `Exo Mechs` / `SCal`).
  - *Gate:* Wire `SpatialGridSystem` into `Projectile.Damage` **only** if `Projectile.Damage` is a verified hotspot, skipping all `433` custom `Colliding` types (`CanUseFastBounds(proj)`).
- [ ] **S18 [L1 → L2]** Only optimize `LiquidRenderer` / `WaterfallManager` if live Sulphurous Sea / Abyss `F7` shows `Water Tiles > 2.0 ms`; respect all 3 `CalamityMod` hooks.
- [ ] **S19 [L2 → L4]** Test co-op Host & Play + Steam lobby invite + heavy invasion (`Goblin`/`Pirate`/`Blood Moon`).
- [ ] **S21 [L2 → L4]** Smoke-test switching lighting modes (`Color` → `White` → `Retro` → `Trippy` → `Color`) and 3× consecutive *Reload Mods* with zero warnings/leaks.

### D. Publishing / Cross-Platform Queue
- [ ] **S15 → L4** Run `.github/workflows/build.yml` (or `./scripts/build-windows.sh` on a `mingw-w64` host) to produce portable `mod/Native/adamantine.dll` and test on Windows.
- [ ] **S20** Confirm `Adamantine` name is free inside tModLoader's in-game Mod Browser.
- [x] **S20** Add `mod/icon_workshop.png` (`512×512`) and `mod/description_workshop.txt`
- [ ] **S20** Add `homepage = <github-url>` in `mod/build.txt` before public Workshop release.

---

## Agent Fast-Start Commands

```bash
# Full verification gate (Rust tests + check -D warnings + portable build + 10/10 real-CLR headless suites)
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
- `/adamantine status` — check `Main=P[0-3] Workers=E[4-11]`, `bg0=True,il=6`, `zeroSkip=%`, `P2 Metrics(int=...,eff=...) counts=...ms`, `SolidCull`, `BgCull`, `Rain(d/s/c)`, `Blur us`, `Parity`.
- `/adamantine bench 1000` — run 1,000-frame CSV benchmark (60-frame warmup).
- `/adamantine <light|slices|plot|black|cull|bg|gore|scan-st> on|off` — live A/B toggles (auto-reset stats).
- `/adamantine metrics-interval <1-6>` / `/adamantine minimap-interval <1-6>` — tune Phase #1/#2 intervals.

### Non-Negotiable Agent Guardrails
- **Never** hook `Lighting.GetColor(x, y)` (measured `0.20–0.40×` regression under `.NET 8` JIT).
- **Never** remove `wide = "0.7"` from `native/Cargo.toml` (non-AVX2 fallback in `native/src/light.rs`).
- **Never** install `Not Quite Nitrate` alongside Adamantine (redundant hooks).
- **Never** wire `SpatialGridSystem` into `Projectile.Damage` without a real `dotnet-trace` boss capture.
- **Never** use `EmitDelegate` + `Remove()` inside large `Main.*` `ILHook`s — mutate instructions in place with direct `OpCodes.Call` and test under real CLR in `HeadlessTestSuite`.
- **Always** check the running tModLoader PID start time against the commit timestamp before attributing a screenshot or CSV row to a recent commit.

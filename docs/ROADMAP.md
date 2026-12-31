# Roadmap & Acceptance Gates

## Completed

### Phase 0 — Profiling & Root-Cause Attribution ✅
- Mapped exact `Terraria.Graphics.Light.LightingEngine.ProcessArea` phases via `Mono.Cecil` on `tModLoader v2026.10.3.1`:
  - `Phase #1`: `ExportToMiniMap()` (`1.19 ms`, uses `FastParallel.For`)
  - `Phase #2`: `SceneMetrics.ScanAndExportToMain()` (`1.59 ms`)
  - `Phase #3`: `TileLightScanner.ExportTo()` via `FastParallel.For` (`3.25 ms`, calls `CalamityMod::GetTileLight` per tile)
  - `Phase #4`: `ProcessBlur()` (`LightMap.Blur` + `Present`) (`0.18–0.26 ms` with Adamantine)
- Live `/proc/<pid>` audit caught zram swapping (`1.0 GB`), all 11 `.NET TP Worker` threads colliding on `psr=0`, 2.1 GHz LP-E cores (`cpu12–13`), aggressive `DOTNET_GCConserveMemory=3` Gen2 jitter, and Hyprland `direct_scanout = 1` causing Noctalia `screencopy frame timed out`.

### Phase 1 — Bootstrap `.NET 8 ↔ Rust` & Reload Safety ✅
- Unmanaged `delegate* unmanaged[Cdecl]` bridge (`ABI v1`), SHA-256 cached extraction, strict teardown order (`EngineHost.Shutdown` before `NativeLibrary.Free`).
- `mod/build.txt` set to `side = Client` so Adamantine stays active on multiplayer servers without requiring friends to install it.
- 10× consecutive `create/destroy` lifecycle check passing in `HeadlessTestSuite`.

### Phase 2 — Kernel 1 (`LightMap.Blur` v4) & Numerical Parity ✅
- 1-byte `u8` mask strips + AVX2 `vpermps` decay LUT (12× smaller than 3× `f32` decay buffers).
- Explicit AVX2 8×8 float transpose + SSE2 8×8 byte transpose + fused R+G+B ILP + branchless `vandnps` cutoff + portable `wide` fallback.
- Auto single-thread dispatch for `w * h <= 40,000` + `Option<ThreadPool>` (`WorkerThreads = 1` default = zero idle background threads).
- **Verified**: `0.000E+000` bit-exact parity (`160×100` & `240×140`), **`96.3 µs`** Criterion, **`0.121 ms` (`14.72×`)** / **`0.192 ms` (`13.83×`)** real `tModLoader.dll`, live `avg=198 µs`.

### Phase 3 — Dust, 3-Tier Hybrid CPU Isolation, Phase #1/#2 Throttling, Steam Presence & Low-Jitter GC ✅
- `FastDustSystem`: zero-copy single-pass inline C# loop (`DustCullPaddingPx = 240`, preserves `customData != null`).
- `PCoreAffinitySystem` (3-tier): Main Thread pinned to P-cores `[0-3]` (`4.3 GHz`), sibling/worker threads (`.NET TP Worker`, GL, Rayon) isolated onto fast E-cores `[4-11]` (`3.6 GHz`), excluding both P-cores and LP-E cores `[12-13]` (`2.1 GHz`).
- `FastScanSystem`: hooks & measures **Phase #1 (`ExportToMiniMap`)**, **Phase #2 (`SceneMetrics`)**, and **Phase #3 (`TileLightScanner.ExportTo`)**; adds zero-visual-loss interval throttling for Phase #1 (`MiniMapUpdateInterval = 2`, instant refresh on >=3 tile move or fullscreen map) and Phase #2 (`SceneMetricsInterval = 2`, instant refresh on >=2 tile move, world/player change, or ore finder toggle); scopes `FastParallel.ForceTasksOnCallingThread` for Phase #1 & #3 when `SingleThreadLightScan = true`.
- `SteamPresenceSystem`: refreshes Steamworks `"connect"` (`+connect_lobby <id>`) and `"status"` RichPresence keys every ~15s while in a Steam lobby, helping Linux/Family Sharing friends see *Join Game* without opening Terraria first.
- Launcher tuning (`./scripts/configure-graphics.sh opengl`): `mesa_glthread=true`, `DOTNET_GCConserveMemory=1` (reduced from `3` to stop Gen2 compaction spikes while keeping automatic LOH compaction), `DOTNET_GCRetainVM=0`, `EnableLowLatencyGc=false`.
- Noctalia screenshot timeout fixed live via `hyprctl eval 'hl.config({ render = { direct_scanout = 0 } })'` and documented for persistent Hyprland config (`docs/TROUBLESHOOTING.md`).
- Underground `F7` check (still on pre-restart `13:26` build, with live worker isolation `E[4-11]` + `direct_scanout = 0`): Noctalia screenshot clean, `Render #0/#1/#3` peaks dropped **`37.7→13.5` / `61.4→10.7` / `49.0→8.3 ms`**, `Update` peak **`25.4→8.6 ms`**, `VmSwap = 278 MB`, FPS `44→51`, and caught `Fargowiltas::ExportTileCountsToMain()` driving `Phase #2 = 2.83 ms` (targeted by `SceneMetricsInterval = 2` on next restart).

### Phase 3.5 — Pure-.NET 8 Tile/Lighting/BFS Kernels (Not Quite Nitrate-Inspired) ✅
- Implemented directly inside Adamantine (zero FFI overhead, zero ABI bump — `ADM_ABI_VERSION` remains `1`), verified against real `tModLoader.dll` IL via `Mono.Cecil`:
  - `LightMapAccess`: shared reflection-once compiled getters for `Lighting._activeEngine`, `LightingEngine._activeLightMap/_activeProcessedArea`, `LightMap._colors` (clean fallback for Retro/Trippy/custom `ILightingEngine`).
  - `FastColorSliceSystem` (`EnableFastColorSlice`, toggleable via `/adamantine slices on|off`): hooks all 4 overloads of `Lighting.GetColor4Slice` / `GetColor9Slice`; direct column-major reads, hoisted `GlobalBrightness`, packed `Color.PackedValue` (matches vanilla `GetColor4Slice` byte-cast and `GetColor9Slice` raw shift bit-for-bit, including NaN `blt.un` and negative floats). Verified **1632/1632 bit-exact**: **`2.05×`** (`4Slice`) and **`12.58×`** (`9Slice`).
  - `FastPlotTileSystem` (`EnableFastPlotTile`, toggleable via `/adamantine plot on|off`): replaces `Utils.PlotTileArea`'s allocating `O(N²)` `List.Remove(item)` + non-deduped `nextOpen` BFS with a zero-allocation `O(V)` queue + generation-stamped open-addressing visited set (re-entrancy safe). Verified **149/149 unique tiles exact**, **`0 B` allocated**, eliminating `3,341 → 149` duplicate delegate invocations: **`322.06×`** (`1,102.5 → 3.4 µs/call`).
  - `FastRenderBlackSystem` (`EnableFastRenderBlack`, toggleable via `/adamantine black on|off`): reuses static `DepthStencilState.Default` in `Main.RenderBlack` (eliminates per-frame native GPU resource allocation; verified bit-identical to `new DepthStencilState { DepthBufferEnable = true }` in FNA), removes per-frame `new Stopwatch()` in `Main.DrawBlack`, reads `LightMap._colors` directly (exact `gb * (r+g+b) / 3f` order), and runs 2-phase row span computation (parallel via `FastParallel.For` across E-cores `[4-11]` when `rowCount >= 24`, sequential `SpriteBatch.Draw` on Main Thread).
  - Intentionally **skipped** `FasterAssetLoading`: load-time only (zero in-game FPS gain) and higher compatibility risk with modded asset pipelines.

### Phase 3.6 — `power-saver` Topology Fix, `RenderWalls`, `GetCornerColors`, Zero-Alloc `ExportTo` ✅
- Live `power-saver` (`1.3 / 0.8 / 0.7 GHz`, `TCPU = 57 °C`, `Lights = False`) baseline recorded in `adamantine-bench.csv`:
  - `OpenGL + Lights=False`: **`19.930 ms` (`50.18 FPS`)**, `P50=21.30 / P95=26.01 / P99=29.36 ms`, `RSS=2,197 MB`, `Swap=89 MB` (already beats warm Vulkan `balanced` `49.77 FPS` / `2,871 MB`).
  - Heavy cave dips (`29–30 FPS`): `Solid Tiles=7.50–9.18 ms`, `Background Tiles=3.88–4.51 ms`, `Walls Tiles=1.17–3.28 ms`, `Phase #2=7.25–7.95 ms`, `Phase #3=3.83–5.93 ms`, `Render #3 peak=120.03 ms` (caused by `power-saver` lowering `cpuinfo_max_freq` and sneaking LP-E `12-13` back into `Workers=E[4-13]`).
- Implemented and verified (`8/8` headless suites PASS, `0` errors / `0` warnings):
  - `PCoreAffinitySystem`: relative 3-tier gap check (`>= 10%`), keeping `Workers=E[4-11]` in `power-saver` too; queues Main Thread pin immediately on `Load()` and re-scans on `OnWorldLoad()`.
  - `AdamantineConfig`: raised default `SceneMetricsInterval = 4` (keeps instant move/world/ore-finder invalidation); added `EnableFastRenderWalls` and `EnableFastLightScan`.
  - `FastRenderBlackSystem`: added `On_Main.RenderWalls` reusing `DepthStencilState.Default` (eliminates 2nd per-frame native GPU state allocation; zero conflict with `CalamityMod` `WallDrawing.DrawWalls` ILHook).
  - `FastColorSliceSystem`: added `On_Lighting.GetCornerColors` (**`3,200/3,200` bit-exact**, **`4.13–4.86×`** faster).
  - `FastScanSystem`: zero-alloc `TileLightScanner.ExportTo` (reusable static `ParallelForAction` + direct `LightMap._colors`/`_mask` column-major writes + skips `IsTileNullOrTouchingNull` on interior tiles while keeping `scanner.GetTileLight` for `CalamityMod` hooks).
  - **Rejected** `On_Lighting.GetColor(x, y)`: headless probe proved `.NET 8` JIT devirtualizes vanilla (`2.48 ms` vs `12.68 ms` = `0.20×`).
  - Reload hygiene: cleared `LightMapAccess`, `AdamantineConfig.Instance`, and `FastPlotTileSystem` buffers in `Unload()`.

### Phase 3.7 — `FastBlackSolidCull` (Occluded Pitch-Black Solid Tile Culling) ✅
- Underground Desert shaft (`20.29 ms` `Solid Tiles` / `75%` of `Total Render`, `34 FPS`) and Dungeon (`9.51 ms` `Solid Tiles` / `62%`, `40 FPS`) revealed `TileDrawing.DrawSingleTile` never checks `tileLight == (0,0,0)` before running `GetTileDrawData` (`13.3 KB`), `GetTileDrawTexture`, and `SpriteBatch`/`TileBatch` submission.
- Added `FastBlackSolidCullSystem` (`EnableFastBlackSolidCull`, `/adamantine cull on|off`, `SolidCull` counter in `/adamantine status`):
  - Precomputes `_cullableType` (strictly vanilla, opaque full solid, non-`frameImportant`, non-lighted, no glowmask, no shine, no outline) and `_opaqueNeighborType` in `PostSetupContent()`.
  - Skips `DrawSingleTile` only when `solidLayer == true`, `shimmerAlpha == 0`, `Lighting.Mode` is `Color`/`White`, player has no highlight buffs (`dangerSense`, `findTreasure`, `biomeSight`, `detectCreature`, `nightVision`), tile is not fullbright/actuated/invisible/half-block/sloped/liquid, **all 4 cardinal neighbors are opaque full blocks** (zero risk of transparent edge silhouettes), and `Lighting.GetColor(x, y)` has `RGB == 0`.
  - Verified (`9/9` headless suites PASS, `0` errors / `0` warnings; `1/1` cull + `9/9` safety guards exact).

### Phase 3.8 — `FastBackgroundCull`, Adaptive `SceneMetrics`, & Extreme 50× Blood Moon Guards ✅
- Live *Eater of Worlds* fight (`PID 394258`, `f8e397d`, `power-saver @ 1.3 GHz`, `TCPU = 55 °C`, `Workers=E[4-11]` fixed) exposed:
  - `Phase #2 = 6.45–9.28 ms` (`SceneMetrics` + `Fargowiltas`), `Background Tiles = 4.70–6.35 ms` (`Main.DrawBackground()`), `Phase #3 = 5.32–5.47 ms`, `Solid Tiles = 7.45–8.97 ms`, spikes down from `120–166 ms → 17.8–33.5 ms`.
- Implemented and verified (`10/10` headless suites PASS, `0` errors / `0` warnings):
  - `LightMapAccess` per-pass grid cache (`e54b81c`): `GetCornerColors` jumped **`4.86× → 8.44×`**, `GetColor9Slice` **`10.66×`**, `GetColor4Slice` **`2.82×`**.
  - `FastBackgroundCullSystem` (`EnableFastBackgroundCull`, `/adamantine bg on|off`): hooks `On_Main.ShouldDrawBackgroundTileAt` (zero conflicting hooks), eliminates 3 redundant `Tile == null` checks, and skips underground background tiles hidden behind full opaque solid blocks (and horizontal neighbors when `caveParallax != 0`).
  - `FastScanSystem`: raised movement invalidation `2 → 6` tiles (`e54b81c`) and added adaptive interval doubling (`<= 8`) when `LastMetricsMs > 4.0 ms`.
  - `FastDustSystem` (extreme 50× Blood Moon guard): adds soft on-screen cosmetic dust cap (`MaxOnScreenCosmeticDust = 2400`, keeps 100% of `customData` & protected types; trims `6000 → 2900` in **`38.4 µs`**) plus off-screen `Gore` culling (`EnableFastGoreCulling`, `/adamantine gore on|off`) so 50× spawns don't saturate all `600` gore slots with hidden tile collisions.

### Phase 3.9 — Portable AVX2 Dispatch, P1/P2 Stagger, & IL-Verified `GetTileLight` Fast-Paths ✅
- `native/src/light.rs` + `scripts/build-native.sh` (`7e35f01`): runtime `is_x86_feature_detected!("avx2")` dispatch + `--portable` (`-C target-cpu=x86-64`) so `Adamantine.tmod` runs safely on older Linux CPUs (no `SIGILL`) with full AVX2 speed (`0.63 ms` live, `12.71–15.11×` headless).
- `FastScanSystem` (`2c9e84c`, `1848049`, `c4c6421`):
  - Staggers `Phase #1` (`ExportToMiniMap`) away from `Phase #2` (`SceneMetrics`) so `1.18 + 6.65 ms` never stack on one frame (`eff=` shown in `/adamantine status`, plus separate `counts=` timing for `ExportTileCountsToMain` / `Fargowiltas`).
  - Underground zero-light fast-path (`y > worldSurface && y <= UnderworldLayer`): proven bit-exact against both `tModLoader.dll` (`ApplyWallLight` 20 glowing IDs, `WallLoader.HookModifyLight`) and `CalamityMod.dll 2.2.4` (`ModifyEmit` exits on `HasTile || LiquidAmount <= 0`). **Live verified in `balanced` cave (`1848049`, 1,000 frames):** **`Phase #3` collapsed `5.25 → 0.75 ms` (`7×`)**, **`Total Lighting = 1.23 ms`**, **`59.03 FPS` (`P50 = 16.73 ms`, `1.7%` spikes)**!
  - Surface sky + opaque-solid fast-path (`y <= worldSurface`, `c4c6421`): proven bit-exact against `ApplySurfaceLight` IL to eliminate the remaining `4.15 ms` forest `Phase #3` cost in `power-saver`.
- `FastBackgroundCullSystem` (`1848049`, `dc41a0b`, `2590b2f`): inlines `Main.WallLightAt(3)` (cuts `Tilemap` lookups `6 → 3` and `ShouldShowInvisibleWalls` `3 → 1`), and adds a zero-conflict in-place `ILHook` (`OpCodes.Call`, zero `EmitDelegate`) on `Main.DrawBackground()` eliminating the per-frame `new Color[9]` + `new Stopwatch()` allocations (plus `LightMapAccess.InvalidateGridCache()`, verified **`BgILHook OK`** in real CLR after fixing `InvalidProgramException`).
- **Live Scenario Checklist:** See [SCENARIO_MATRIX.md](SCENARIO_MATRIX.md) for the complete `L0–L5` optimization matrix across every biome, boss, weather, multiplayer, and publishing scenario.
- `FastScanSystem` (Phase 3.10): extends the IL-verified fast-path to the **Underworld** (`y > UnderworldLayer`, `ApplyHellLight` IL: full opaque non-lighted solid blocks skip `GetTileLight` cleanly, `HellScan 6/6 exact`, preserving `Hellstone` and lava).
- **Higiene & Windows CI (Phase 3.10):** added `mod/icon.png` (`80×80`) + `mod/icon_small.png` (`30×30`) eliminating the last Adamantine `[WARN]` in `client.log`, plus `scripts/build-windows.sh` and `.github/workflows/build.yml` for portable Windows `adamantine.dll` + Linux `libadamantine.so` artifacts.
- `FastBlackSolidCullSystem` (`7e35f01`, `1848049`): checks `Lighting.GetColor` before 4 cardinal neighbors and hoists `_canCullThisFrame` once per frame in `PreDrawTiles`.
- `FastLightSystem` + `FastDustSystem` (`e3a69f9`): unified `LightMapAccess.TryGetMapBuffers` and replaced approximate `stride` dust thinning with an exact integer Bresenham accumulator (`6000 → 2400` exact in 1 pass).

### Phase 3.11 — `power-saver` 60 FPS Push (Coalesced BG, Zero-Trampoline IL Culls, Fast Scan/Metrics/MiniMap, Achromatic AVX2) ✅
- **`native/src/light.rs` + `native/src/state.rs`**: achromatic strip AVX2 fast-path (`_mm256_blendv_ps`, `(mask_or & !1u8) != 0` preserving mode 4 `CrackedBricks`, bitwise `achromatic_decay` guard), pointer-direct AVX2 transposes, and `unpack_h_to_col_strip_avx2` (`19.25×` / **`0.093 ms`** `160×100` portable `x86-64`, `to_bits()` exact).
- **`LightMapAccess` + `FastColorSliceSystem` + `AdamantineConfig`**: cached hot-path config bools, flat zero-delegate `TryGetActiveGridFast`, `IsTilePitchBlack`, 3-col streaming `FillCornerColors`, all-zero 3×3 fast-path, `gb == 1f` specialization, branchless `Math.Min`, and direct `GetCornerColorsDirect`/`GetColor9SliceDirect`/`GetColor4SliceDirect` entrypoints (`4Slice 5.36 ms / 8.28×`, `9Slice 6.45 ms / 13.31×`, `CornerColors 7.56 ms / 3.67×`).
- **`FastRenderBlackSystem`**: single-threaded P-core column-major `DrawBlack` (brightness-first exact int `q`, lazy `HasFullWater`, inlined `SolidTile`, redundant cache invalidations removed).
- **`FastBlackSolidCullSystem` + `FastAllocHooksSystem`**: zero-trampoline LightMap-first `TileDrawing.Draw` solid cull (`TileCullIL OK`, skips `On_TileDrawing.DrawSingleTile` detour when zero `GlobalTile` draw hooks) and `WallDrawing.DrawWalls` pitch-black skip + direct `GetCornerColorsDirect` (`WallFastIL OK`).
- **`FastBackgroundCullSystem`**: mixed-occlusion `CanShowBg` fix, LightMap-first `ShouldDrawBgTileFast` (fixes blue-light `R==0` bypass), direct `Lighting.*` calls, and pixel-exact strip-coalesced Cavern & Lower Cavern 9/4-slice draw helpers (`BgIL(sd=2/2, coal=4/4, dir=8)`).
- **`FastScanSystem`**: direct zero-alloc `TryRunFastScanMetrics` (preserves `Fargowiltas` hook) + single-threaded P-core `TryRunFastExportToMiniMap` (skips zero-light unexplored tiles) + inlined `ComputeTileMaskInline` + 3-band split `ExportColumns` + extended modded non-emissive & surface opaque walls + `MiniMapUpdateInterval=4` (`1..12`), `SceneMetricsInterval=4` (`1..16`, adaptive `<=12`), `12`-tile move threshold (`ScanBind 3/3 OK`).
- **`PCoreAffinitySystem` + `FastDustSystem` + `FastWeatherSystem`**: off-Main-Thread reclaim worker with exponential backoff (`300..3600` ticks) + span TID parse, adaptive idle dust/gore cadence + `hasProtected` guard, and clear-weather `1/16` rain probe.

### Phase 3.12 — Render Breakthrough (`FastSlicedTile`, Dirt/Fade/Cavern Early Cull, Calamity PostDraw Whitelist, `FullTileFast`) ✅
- Triggered by the `2026-12-20 09:36:48` `power-saver` Corruption cave capture (`6ca5b9a`: **`52.64 FPS / 18.998 ms`**, `Total Lighting=1.73 ms`, `Black=0.26 ms`, `Total Render=15.40 ms`: `Solid=6.56`, `Bg=4.88`, `Walls=2.02`, `Swap=553 MB`) and `client.log` audit:
  - **`FastScanSystem`**: passed explicit parameter `Type[]` to `GetMethod` for `ModTile.NearbyEffects` and `ModWall.ModifyLight`, eliminating all 10 Calamity Monolith `AmbiguousMatchException`s at load.
  - **`FastBlackSolidCullSystem`**: whitelisted `CalamityMod.Systems.TileBlendMergeSystem+FancyTileMergeGlobalTile::PostDraw` (`d.Target?.GetType().FullName`), keeping zero-trampoline `TileDrawing.Draw` IL cull active alongside CalamityMod (unknown hooks still fall back to `On_TileDrawing.DrawSingleTile`).
  - **`FastSlicedTileSystem`** (`EnableFastSlicedTile`, `/adamantine sliced on|off`): pixel-exact replacement for `TileDrawing.DrawSingleTile_SlicedBlock` (direct `FillColor9SliceVecFlat`/`FillColor4SliceVecFlat`, hoisted checks, fullbright `16×16` shortcut, horizontal/vertical coalescing when `SpriteEffects.None`). Verified **`1000/1000` bit-exact colors**, **`4000×256` exact pixels**, and **`2.60×` (`252.07 → 97.08 ms`, `AvgDraws=2.09/9`, `-77%` draws)**.
  - **`FastBackgroundCullSystem`**: removed stale cached `_bgGb` (reads `Lighting.GlobalBrightness` live), added Dirt Layer & Dirt Fade pitch-black/3-wide occlusion culls (`dirt=2/2`), hoisted Cavern/Lower Cavern `ShouldDrawBgTileFast` before `Lighting.GetColor` (`early=2/2`), passed `bgStartX/Y` directly from IL (zero delegate calls), short-circuited neighbor tile reads when `slices[k] == cCenter`, and added vertical 2-row coalescing.
  - **`FastAllocHooksSystem`**: replaced `WallDrawing.FullTile` with center-first `FullTileFast` (`WallFastIL(ft=True) OK`, `FullTileFrame 14/14 exact`).
- Verified (`5/5` Rust, `11/11` real-CLR headless suites PASS, `0` errors / `0` warnings).

### Phase 3.13 — Sulphurous Sea / Abyss / Heavy-Water & Heavy-Walls Breakthrough (`FastLiquidSystem`, `DrawWallOutlinesFast`, Water-Aware Scan) ✅
- Triggered by the `2026-12-20 09:57:42` `power-saver` Sulphurous Sea / Abyss capture (`6ca5b9a`: `35.94 FPS / 27.823 ms`, `Total Render=31.71 ms`: `Water=8.18`, `Walls=8.20`, `Bg=8.23`, `Solid=6.19`, `Total Lighting=6.13 ms`: `P3=5.49`) and `09:46:17` Jungle (`58.16 FPS`, `Update=7.64 ms`, `09:50:15` `59.45 FPS`):
  - **`FastLiquidSystem`** (`EnableFastLiquid`, `/adamantine liquid on|off`): deduplicates back-to-back `LiquidRenderer.PrepareDraw` calls inside the same `DoDraw` frame (`RenderBackground` + `RenderWater`) and applies strictly 0-added/0-removed in-place Operand swaps inside `LiquidRenderer.DrawNormalLiquids` (`GetCornerColorsDirect` + single-read `DrawTileInWaterFast` LilyPad guard). Compatible with `CalamityMod.SpecialLiquidDrawingSystem`.
  - **`FastAllocHooksSystem` (`WallDrawing.DrawWalls`)**: added 4-read early-exit `DrawWallOutlinesFast` (`IL_0578..IL_084c`, zero instructions removed), O(1) `WallLoader.PreDraw`/`PostDraw` bypass (`PreDrawWallFast`/`PostDrawWallFast` with explicit 3-arg `Type[]`), and `LoadWallFast` cached load bypass (`WallFastIL(ft=True,out=True,wl=True,ld=True)`). Disjoint from `CalamityMod.MultiVariantWallDrawingSystem`.
  - **`FastScanSystem`**: added `BuildWaterStyleLightTable()` inspecting `IWaterStyleModifyLight` (ignoring 1-byte empty `CalamityModWaterStyle` stub). Active non-lighted solid blocks submerged in `LiquidID.Water` now skip `GetTileLight` across all 3 bands, and open underground water skips `GetTileLight` in non-emissive biomes (Ocean/Abyss) while preserving Sulphurous/Sunken Sea emissive water (`WaterScan 7/7 exact`).
- Verified (`5/5` Rust, `11/11` real-CLR headless suites PASS, `0` errors / `0` warnings).

### Phase 3.14 — Live 25-Modpack Audit Fixes (`HEROsMod` Dynamic Whitelist, Modded Wall/Solid Black Culls, `SceneMetrics` Dispatch) ✅
- Triggered by the `2026-12-20 10:20:30` `power-saver` Sulphurous Sea / Abyss run (`0fa5698`, `PID 599411`: `38.56 FPS / 25.932 ms`, `P50=24.34`, `spikes 562→437`, `Swap=14 MB`, zero Adamantine WARNs) and live `client.log` audit:
  - **`FastScanSystem` (`HEROsMod.LightHackGlobalWall` dynamic whitelist):** live `client.log` caught `GlobalWall.ModifyLight detected; underground zero-light skip disabled for parity.` — traced via Mono.Cecil across all 25 enabled mods to `HEROsMod.HEROsModServices.LightHackGlobalWall::ModifyLight`, which is a no-op whenever `HEROsMod.HEROsModServices.LightHack.LightStrength <= 0`. Replaced the blanket length check with an explicit whitelist + compiled static field getter checked once per frame in `OnExportTo`, restoring 100% of `Phase #3` zero-light skip whenever LightHack is off (unknown `GlobalWall.ModifyLight` hooks still disable it safely).
  - **`FastScanSystem` (`Main.SceneMetrics` guard + `NearbyEffects` fast dispatch):** delegates non-`Main.SceneMetrics` calls directly to `orig` (preserving `MagicStorage` & `SerousCommonLib` pylon scans and `DoBlockHooks`), collapses `UnCalamityModMusic.Common.WorkshopDetection` `closer=false` clears from ~15,000/scan to 1, and invokes `Fargowiltas.Tiles.FargoGlobalTile` only on `{125, 287, 354, 377, 464}` (plus `TileID.Sets.Torch` when `closer=true`).
  - **`FastAllocHooksSystem` (`ShouldSkipPitchBlackWall`):** extended pitch-black wall culling above Underworld to modded walls without `ModWall.PreDraw` (verified against `_wallHasPreDraw` when `_zeroGlobalWallPreDrawHooks` is true; `wall == 318` and fullbright still preserved).
  - **`FastBlackSolidCullSystem` (`IsSafeModTileTypeForBlackCull`):** extended 4-side-occluded pitch-black solid culling to safe modded opaque terrain tiles while strictly rejecting custom interfaces (e.g., Calamity `IGlowMaskTile` such as `Voidstone`/`PyreMantleMolten`), custom draw/light overrides (`PreDraw`/`PostDraw`/`SpecialDraw`/`DrawEffects`/`EmitParticles`/`ModifyLight`), or `*Glow*` members.
  - **`DiagnosticsCommand`:** added `skip=on|off[,heros=wl]` to `P3 Scan(...)` and `,mod=<count>` to `SolidCull(...)`.
  - **`FastScanSystem` (`ApplyHellLight` open-air fast-path):** inspired by the `10:24:52` Underworld + Yharon + Eidolon Wyrm capture (`0fa5698`, pre-`0902f61`, `43.59 FPS`, `P3=5.05 ms`, `Swap=677 MB`); hoists `_ctxHellLight` once per frame and skips `GetTileLight` + per-tile `Math.Sin` on dry open-air/non-emissive-wall Underworld tiles while preserving open lava (`CalamityMod.ModLavaStyleSystem`), stained glass (`88..93`), and emissive walls (`HellAir 9/9`).
  - **Master Live A/B Toggle & HUD Logo Button (`AdamantineToggleUiSystem`):** added `EnableAdamantine` and `ShowToggleButton` in Mod Configuration (plus `/adamantine on|off|toggle` and `/adamantine button on|off`) backed by a draggable `mod/icon.png` HUD button, instantly toggling all 13 kernel flags + `PCoreAffinitySystem` CPU masks to 100% vanilla pass-through with zero reload (`MasterToggle 14/14 + UiClamp 4/4`).
- Verified (`5/5` Rust, `11/11` real-CLR headless suites PASS including `HerosWallWL 7/7 + NearbyDispatch 9/9 + ModWallCull 6/6 + ModSolidCull 4/4 + HellAir 9/9`, `0` errors / `0` warnings).

### Phase 3.15 — Pre-Release Hardening, Live Profiler, Boss Auto-Boost, `SpatialGrid` & Portable Windows DLL ✅
- **3-front pre-release audit** (`7e6d96e`, `a7ce410`, `e1c160b`, `849e6c5`):
  - Fixed Rust FFI alignment/overflow/subnormal guards and switched default native build to portable `x86-64` with runtime AVX2 dispatch.
  - Added `WriteLock` protection around `EngineHost.TryLightBlur`, fixed `1×1` underflow in `LightMapAccess`/`FastColorSlice`, fixed `MovedFar` `long` overflow in `FastScanSystem`, converted `RenderBlack`/`RenderWalls` to in-place ILHooks, restored `_mainTid` on `PCoreAffinitySystem.Unload()`, and expanded `.github/workflows/build.yml` to build Linux + Windows (`+crt-static`) + macOS.
- **Windows Hybrid P-Core Affinity, Opt-In Boss Auto-Boost & Live Inspectors** (`983a10c`, `ed14603`):
  - Win32 `GetLogicalProcessorInformationEx` + `SetThreadAffinityMask` P-core pinning on hybrid Windows CPUs.
  - Opt-in `EnableBossAutoBoost` / `BossCosmeticDustCap`, `/adamantine top` hot-entity inspector, and zero-overhead-when-off `/adamantine profile [frames]` live Update/Draw breakdown.
- **Zoom-Aware Entity Draw Culling & `SceneMetrics` Speedup** (`2926f02`, `c1f7e66`, `a1adb84`, `35f0aef`):
  - Tightened `Main.DrawDust`, `Main.DrawGore`, and `Main.DoDraw(CombatText)` off-screen culling to zoom-aware `±128px`.
  - Restored zero-trampoline `SolidCull(IL=True)` (`Solid Tiles` `4.33 → 1.81 ms`, `2.4×` faster) and filtered `UnCalamityModMusic.Common.WorkshopDetection` to `Main.tileFrameImportant[type]` (`P2 Metrics` `1.02 → 0.52 ms`).
- **Kernel 2 (`SpatialGrid`) Wired into `Projectile.Damage` + Portable Windows `adamantine.dll`** (`495e102`):
  - Live 1,800-frame boss-fight profile identified `Projs = 6.35 ms` (67% of `Update`) as the #1 remaining CPU bottleneck.
  - Wired `SpatialGridSystem` (Rust 256-bit bitset, `22.95×` headless) into `Terraria.Projectile.Damage()` via `IL_Projectile.Damage` (`ProjDmgIL OK`), unioning `npc.position + npc.netOffset + 16px` safety pad and excluding all special vanilla/modded `Colliding` projectiles.
  - Cross-compiled portable Windows x86-64 `mod/Native/adamantine.dll` (`1.2 MB`) and bundled both Linux + Windows native libraries inside `Adamantine.tmod`.

### Phase 3.16 — Automated Headless GPU A/B Pipeline + 27-Mod Speedscope Wins (`FastModCompatSystem`) ✅
- **Silent, isolated real-GPU headless pipeline (`scripts/autotest-client.sh` + `AutoTestHarnessSystem.cs`, `5279251`):**
  - Runs inside `gamescope --backend headless` + `steam-run` on real `Intel(R) Graphics (MTL)` (`1920×1200`), completely silent (`Volume*: 0.0` + in-process mute + `"Language": "en-US"` + first-launch flags), saving reports to `profiles/autotest-<ts>/report.{csv,json}` without ever touching user saves or Steam Cloud.
  - Supports **42 scenarios** across 6 presets (`--quick`, `--render`, `--combat`, `--events`, `--stability`, `--full`), `--modpack` (links all 27 installed mods), optional PNG visual diff capture (`ADAMANTINE_AUTOTEST_SAVE_PNG=1`), and `trap` cleanup.
  - **Vanilla A/B (all presets passed, zero crashes, `1.45×–3.81×`):** `surface_forest 3.81×`, `rain_storm 3.75×`, `boss_3 3.58×`, `mushroom_glow 3.32×`, `worm_boss_cluster 3.18×` (`Update 4.84×`), `lighting_modes 2.92×`, `proj_barrage 2.62×`, `mp_netoffset_sim 2.09×`, `camera_pan_fast 2.00×`, `blood_moon_50x 1.91×`, `torch_god 1.75×` (`0→0` spikes).
  - **Visual PNG parity confirmed:** inspected `underworld`, `mushroom_glow`, and `evil_biome` A/B/diff PNGs (pixel-identical; diffs were animated lava/Life Crystal pulse and residual *On Fire* debuff, now prevented via `plr.lavaImmune = true` + buff clearing).
- **27-Mod Modpack A/B + Speedscope (`DOTNET_DiagnosticPorts`) Discovery (`FastModCompatSystem.cs`):**
  - Captured a real 62 MB `.NET` Speedscope trace of `worm_boss_cluster` inside the full 27-mod modpack, uncovering **two external hotspots**:
    1. `CalValEX.AprilFools.CalPaintOverride.get_TexturesActive()` (**`62.0%` of `NPC.UpdateNPC_Inner`!**): called `DateTime.Now` up to 5× per NPC per tick (~30,000 syscalls/s). Fixed with a 1-second TTL cache hook.
    2. `Terraria.ModLoader.SceneEffectLoader.UpdateSceneEffect(Player)` (**`27.6%` of `Player.Update`**, `14.2%` in `List<AtmosWeight>.AddWithResize`): fixed via zero-removal in-place `ILHook` reusing a `[ThreadStatic]` pre-sized list.
  - Hardened `PCoreAffinitySystem.RestoreSiblingThreads()` with `try/catch` against transient thread-exit races.
  - **Verified 27-mod modpack A/B (`1920×1200`, `180f` each):**
    - `cave_dark`: `7.67 → 3.44 ms` (**`2.23×`**, `67.9 → 100.6 FPS`, spikes `3 → 0`)
    - `proj_barrage`: `18.59 → 7.90 ms` (**`2.35×`**, `40.5 → 65.2 FPS`, spikes `86 → 4`)
    - `worm_boss_cluster`: `21.95 → 10.22 ms` (**`2.15×`**, `42.0 → 58.7 FPS`, spikes `48 → 12`)
    - `ocean_water`: `6.96 → 3.64 ms` (**`1.91×`**, `74.9 → 96.4 FPS`, spikes `1 → 0`)
    - `boss_3`: `8.04 → 4.22 ms` (**`1.91×`**, `67.3 → 85.0 FPS`, spikes `3 → 0`)
    - `surface_forest`: `11.08 → 4.19 ms` (**`2.65×`**, `51.6 → 82.8 FPS`, spikes `33 → 1`)
    - `underworld`: `9.15 → 5.15 ms` (**`1.78×`**, `60.0 → 76.9 FPS`, spikes `9 → 2`)
    - `blood_moon_50x`: `10.43 → 6.04 ms` (**`1.73×`**, `59.0 → 69.8 FPS`, spikes `7 → 2`)

### Phase 3.17 — `power-saver` 42-Scenario Speedscope + GC Allocation & Stability Breakthrough ✅
- Enhanced `AutoTestHarnessSystem.cs` with zero-overhead memory/GC telemetry (`alloc KB/f`, `GC heap MB`, `RSS MB`, `GC 0/1/2`, `P50/P95/P99/Max`, `blur/cull/spatial`), `Main.item`/`Main.combatText` cleanup, and `mapFullscreen`/`Lighting.Mode` reset between passes.
- Captured `power-saver` (`powersave`/`power`/`low-power`) Speedscope CPU (`dotnet-sampled-thread-time`) and GC (`gc-verbose`) traces across `worm_boss_cluster`, `underworld`, `mushroom_glow`, and `space_sky`, identifying 3 top bottlenecks and 3 stability/memory defects:
  1. **`FastTilePaintSystem.cs` (GC #1 hotspot — `28.7%` of in-game allocations):** `TilePaintSystemV2` key structs (`TileVariationkey`, `WallVariationKey`, `TreeFoliageVariantKey`) lack `IEquatable<T>`, causing `ObjectEqualityComparer<T>` struct boxing on every painted/styled tile, wall, and tree lookup. Replaced all 4 dictionaries in-place with Expression-compiled zero-boxing value-type `IEqualityComparer<T>` instances (restored on `Unload()` to prevent ALC leaks on mod reload).
  2. **`FastLiquidSystem.cs` (`9.0%` of pure Adamantine `power-saver` runtime):** `LiquidRenderer.SetWaveMaskData` (`Texture2D.SetData`, `549 ms` / #1 overall leaf) and `InternalPrepareDraw` (`416 ms`). Added `SetWaveMaskData` dirty-gate hook + cross-frame `Main.GameUpdateCount` deduplication (cuts redundant `glTexSubImage2D` uploads and `InternalPrepareDraw` in half at `>60 FPS` with exact parity).
  3. **`FastSlicedTileSystem.cs` (`8.3%` of pure Adamantine `power-saver` runtime):** replaced per-tile `On_TileDrawing.DrawSingleTile_SlicedBlock` (`210 ms` `Hook<>`/`SyncProxy<>` overhead) with a zero-trampoline in-place `ILHook` inside `TileDrawing.DrawBasicTile`, compiled zero-alloc fallback delegate, added `!hasTint && !actuated && !shines` fast-path in `ComputeSlicedColor`, and added vertical column coalescing in `EmitCoalesced9` (**`SlicedTile9`: `2.60×` / `77%` → `4.41×` / `84%` draws saved, `AvgDraws=1.44/9`**).
  4. **Stability & leak fixes:** cached `_vanillaDepthStencilState` in `FastRenderBlackSystem.cs` (fixes 2 unmanaged GPU `DepthStencilState` leaks/frame when disabled; disposed on `Unload()`), guarded `RestoreSiblingThreads()` with `lock (AffinityLock)` in `PCoreAffinitySystem.cs`, and hardened `FastModCompatSystem.cs` CalValEX TTL cache with `Interlocked`/`Volatile`.
- **Verified full 42-scenario `power-saver` A/B (`1920×1200`, `warmup=45f`, `measure=180f`):**
  - Baseline (`111255`): geomean **`1.895×`**, alloc `96.4 / 50.3 KB/f` (van/adm), peak RSS `1,380 MB`, GCs `19 / 4`, spikes `532 / 1`
  - Round 1 (`112852`, `FastLiquid` + `FastSlicedTile` + stability fixes): geomean **`1.914×`**, `adm/van draw` `0.548 → 0.540`, peak RSS `1,362 MB` (`-18 MB`)
  - Round 2 (`113644`, + `FastTilePaintSystem` `4/4` dicts): **mean alloc `van 96.4 → 31.4 KB/f (-67.4%)`, `adm 50.3 → 25.8 KB/f (-48.7%)`**, **GCs `19 → 1 (-94.7%)`**, **peak RSS `1,380 → 1,349 MB (-31 MB)`**! Top drops: `lighting_modes` `127→17 KB/f (-86.8%)`, `mushroom_glow` `78→18 KB/f (-77.6%)`, `camera_pan_fast` `68→18 KB/f (-74.4%)`, `underworld` `68→20 KB/f (-71.3%)`, `dungeon` `56→17 KB/f (-70.1%)`, `torch_god` `55→17 KB/f (-70.0%)`.
  - Round 3 (`115317`, + `FastChatTextSystem` `3/3` + `FastSoundSystem` + `FastDustSystem.OnDustNewDust`):
    - **`FastChatTextSystem.cs`**: zero-alloc `spriteBatch.DrawString` fast-path for plain single-line strings (`maxWidth < 0f`, no `[`, `\n`, `\r`) across all 3 `ChatManager` `string` overloads (`DrawColorCodedString` 10-param, `DrawColorCodedStringWithShadow`, `DrawColorCodedStringShadow`).
    - **`FastDustSystem.cs`**: `On_Dust.NewDust` early-reject for off-screen unprotected spawns (`pad + 128px`) and extreme saturation (`>= 2×` effective cosmetic cap); refreshes screen bounds every tick to avoid stale bounds on teleport.
    - **`FastSoundSystem.cs`**: early-exit in `SoundPlayer.Play_Inner` for strictly inaudible calls (muted global/style volume `<= 0` or distance `> 3200 px` with `styleVol <= 1.2f`, zero loop/callback).
    - **Result across all 42 scenarios (`power-saver`):** **`alloc 96.4 → 16.0 KB/f (-83.4%, 6.04× less GC vs Vanilla baseline)`**, **`50.3 → 16.0 KB/f (-68.3%, 3.15× less GC vs v0.1.1)`**, **GCs `19 → 1` across 7,560 frames**, **spikes `565 → 0` (ZERO spikes across all 42 scenarios!)**, **peak RSS `1,380 → 1,357 MB (-23 MB)`**, `mp_netoffset_sim` `12.30 ms (2.04×, 71.6 FPS)`, `proj_barrage` `12.19 ms (2.14×, 72.1 FPS)`, `worm_boss_cluster` `15.69 ms (2.42×, 59.6 FPS)`.
- Verified (`5/5` Rust, `11/11` real-CLR headless suites PASS including `DrawBasicTile` ILHook, `TilePaintSystemV2` zero-box comparers, `ChatManager` 3/3 signatures, `FastSoundSystem` policy, `0` errors / `0` warnings).

### Phase 3.18 — 28-Mod Speedscope Pass: `Dust.NewDust` Cursor, Zero-Trampoline `TileDrawing.Draw IL Cull`, Pylon Fast-Path & MonoMod Overhead Cleanup ✅
- Fresh `dotnet-sampled-thread-time` traces (`profiles/autotest-20261228-193343/`, `194934/`) exposed 5 concrete modpack bottlenecks across `SpiritReforged`, `FargowiltasSouls 2.0.0.15`, and vanilla `Dust.NewDust`:
  1. **`FastDustSystem.cs` (`IL_Dust.NewDust` free-slot cursor):** replaced `for (int i = 0; i < 6000; i++)` start literal `ldc.i4.0` with a tick-scoped free-slot cursor hint (reset on `PostUpdateDusts`, `CullAndCapDust`, `OnWorldUnload`, tick change, and below-70% `6000` fallback). Cut `Terraria.Dust::NewDust` exclusive CPU from **`4.63% → 0.69%` (`6.7×` faster)**.
  2. **`FastBlackSolidCullSystem.cs` (zero-trampoline `TileDrawing.Draw` IL cull live in 28-mod pack):** IL-verified and whitelisted the 8 exact `GlobalTile` draw hooks present across the modpack (`SpiritReforged` `DrawOrderGlobalTile`, `WindTileRenderer`, `RoastGlobalTile`, `BotanistGlobalTile`, `ChristmasTreeFunctionality`, `VanillaMergeTile`; `TileHelper.Common.GlowmaskTile` — slope/half-block only; `FargowiltasSouls` `LockedShadowChestTile` — tile `21` only), dynamically excluding their registered tile IDs from `_cullableType[]` (and re-applying on `OnWorldLoad`, failing safe on reflection mismatch or any unknown hook). Added startup `rejectReason` logging.
  3. **`FastModCompatSystem.cs` (removed harmful micro-`ILHook`s):** removed `VanillaMergeTile.PostDraw` `ILHook` (was the sole hook, forcing MonoMod `SyncProxy` at **`1.37%` excl. CPU → `0%`**) and `PhantasmalBolt2.VanillaAI_Detour` `ILHook` (had regressed from **`0.81% → 1.75%` excl. CPU** due to second `SyncProxy` + `DMD` wrapper on a 33-instr per-projectile detour).
  4. **`FastModCompatSystem.cs` (`OnIsPlayerNearAPylon`):** replaced N-per-pylon-type `IsTileTypeInInteractionRange` calls with a `Main.PylonSystem.Pylons` O(1) fast-path + single-pass `bool[] _isPylonTile` fallback throttled to `>= 2` tile move or `15` ticks (`1.17% → 0.55%` after single-pass; further eliminated per-frame tile scans via `Pylons` fast-path).
  5. **`HeadlessTestSuite.cs`:** added assertions for all 14 `GlobalTile` whitelist cases, `PatchNewDustStartIndex` on real `tModLoader.dll`, and `ComputePylonSearchBounds`.
- **Verified 28-mod A/B (`profiles/autotest-20261228-195859`, `1920×1200`, `150f`, `balanced`, `0` errors / `0` warnings, `5/5` Rust, `11/11` headless):**
  - `worm_boss_cluster`: `53.21 → 17.70 ms` (**`3.01×`**, `18.3 → 53.4 FPS`, alloc `302.2 → 88.6 KB/f`, spikes `150 → 1`)
  - `proj_barrage`: `30.25 → 14.92 ms` (**`2.03×`**, `31.9 → 60.4 FPS`, alloc `288.0 → 74.8 KB/f`, spikes `136 → 1`)
  - `custom_colliding_barrage`: `24.07 → 10.08 ms` (**`2.39×`**, `39.7 → 77.6 FPS`, alloc `177.9 → 74.5 KB/f`, spikes `68 → 0`)
  - `underworld`: `17.42 → 6.59 ms` (**`2.64×`**, `52.4 → 102.1 FPS`, alloc `142.6 → 41.9 KB/f`, spikes `33 → 1`)
  - `boss_3`: `16.77 → 7.18 ms` (**`2.34×`**, `53.5 → 94.7 FPS`, alloc `152.7 → 51.5 KB/f`, spikes `16 → 0`)
  - Delta over pre-whitelist run (`194655`): `underworld` **`-0.90 ms (-12%)`**, `boss_3` **`-0.62 ms (-8%)`**, `worm_boss_cluster` **`-0.48 ms`**, `custom_colliding_barrage` **`-0.23 ms`**, `proj_barrage` **`-0.22 ms`**.

### Phase 3.19 — 28-Mod Biome & GC Deep Pass (Rounds 3 + 4): Zero-Alloc Hooks, Oasis Culling, `ResetVisibility` & `Regex.Split` Elimination ✅
- Fresh 28-mod CPU (`profiles/autotest-20261228-200432`) and `gc-verbose` (`200617 → 201700 → 202536`) traces drove two surgical rounds targeting actual modpack biomes (`savanna`, `spirit_ocean`, `cursed_coffin`, `squirrel_workshop`, `inventory_open`):
  - **Round 3 (`201454` A/B + `201700` GC):**
    1. `FastModCompatSystem.cs` — `EquipLoader.GetEquipTexture(Mod, string, EquipType)` zero-alloc cache (`EquipCacheKey`, cleared on `Load()`/`Unload()`): eliminated `Tuple<string, EquipType>` boxing (**`8.11% → 0%`** GC).
    2. `FastModCompatSystem.cs` — `SpiritReforged.VanillaMergeTile.PostDraw` direct `TileLoader.HookPostDraw` array slot replacement (reusing `ClayMergeSandIds = { 53 }`, **0 `ILHook`, 0 `SyncProxy`, 0 B/tile**; restored on `Unload()`): **`7.35% → 0%`** GC.
    3. `FastModCompatSystem.cs` — `Fargowiltas.FargoGlobalNPC.PreAI` zero-alloc `[ThreadStatic]` `<>c__DisplayClass20_0` reuse: **`2.51% → 0%`** GC.
    4. `FastModCompatSystem.cs` + `FastDustSystem.cs` — `SpiritReforged.SavannaCloud.DrawUnderTiles` guarded via `HasActiveSavannaCloud` (skips 6,000-slot scan when inactive; `0.43% CPU / 0.11% GC → 0%`).
    5. `FastModCompatSystem.cs` — `SpiritReforged.UndergroundOasisScene.DrawOpenBackground` replaced with whole-texture + per-slice frustum cull (zoom-safe), direct `LightMap._colors` bilinear lookup (matching `Lighting.GetSubLight`), and vertical `8px`-slice coalescing.
  - **Round 4 (`202338` A/B + `202536` GC):**
    1. `FastChatTextSystem.cs` — hooked `ChatManager.DrawColorCodedStringShadow(TextSnippet[], ...)` to route through the patched `DrawColorCodedString(TextSnippet[], ...)`, defeating stale pre-Load inlining (`Daybreak` runs after `Adamantine`). Eliminated **`Regex.Split` completely: `15.17% → 7.06% → 0.00%`** GC.
    2. `FastModCompatSystem.cs` — `PlayerDrawLayer.ResetVisibility` zero-trampoline `ILHook` replacing 2× `IEnumerable.GetEnumerator()` loops with indexed `IReadOnlyList<T>` loops (**`9.55% → 0.00%`** GC, vanilla-wide).
    3. `FastModCompatSystem.cs` — `FargoUIManager.ModifyInterfaceLayers` switched from boxing `foreach (DictionaryEntry)` to cached `List<LegacyGameInterfaceLayer>` (**`4.04% → 0.00%`** GC).
    4. `FastModCompatSystem.cs` — `FargowiltasSouls` `Metaball.get_DrawLayers()` per-instance bitmask cache (all 8 subclasses IL-verified constant `new DrawLayer[2]`).
    5. `FastModCompatSystem.cs` — `Fargowiltas.FargoGlobalTile.AdjTiles(283)` zero-alloc `CachedFargoAdj283 = { 18, 283 }` `ILHook`.
    6. `FastModCompatSystem.cs` — `SpiritReforged.ExtraDrawOnPlayer.ResetEffects()` zero-trampoline `DrawDict.Clear()` reuse (**`1.21% → 0.00%`** GC).
- **Verified 28-mod A/B (`profiles/autotest-20261228-202338`, `1920×1200`, `150f`, `5/5` Rust, `0` C# errors/warnings, `11/11` headless; GC trace events `11,348 → 8,414 → 6,916` / `-39%`):**
  - `savanna`: `16.50 → 7.02 ms` (**`2.35×`**, `98.2 FPS`, alloc `157 → 53 KB/f`, spikes `19 → 0`)
  - `spirit_ocean`: `13.24 → 6.89 ms` (**`1.92×`**, `101.7 FPS`, alloc `126 → 37 KB/f`, spikes `1 → 0`)
  - `cursed_coffin`: `19.47 → 7.20 ms` (**`2.70×`**, `93.8 FPS`, alloc `122 → 31 KB/f`, spikes `23 → 1`)
  - `squirrel_workshop`: `15.67 → 6.57 ms` (**`2.38×`**, `107.1 FPS`, alloc `123 → 31 KB/f`, spikes `21 → 0`)
  - `inventory_open`: `13.27 → 6.97 ms` (**`1.90×`**, `96.7 FPS`, alloc `129 → 31 KB/f`, spikes `5 → 0`)
  - `worm_boss_cluster`: `45.37 → 16.80 ms` (**`2.70×`**, `56.3 FPS`, alloc `284 → 64 KB/f`, spikes **`150 → 0`**)
  - `proj_barrage`: `30.75 → 14.04 ms` (**`2.19×`**, `64.4 FPS`, alloc `264 → 53 KB/f`, spikes **`131 → 0`**)
  - `underworld`: `16.64 → 5.99 ms` (**`2.78×`**, `118.4 FPS`, alloc `137 → 29 KB/f`, spikes **`25 → 0`**)
- *(All listed Round 5 candidates above were subsequently implemented and verified in Phase 3.20 below.)*

### Phase 3.20 — Rounds 5–13: All 8/8 28-Mod Scenarios `>= 60 FPS` Wall-Clock ✅
- **Changes implemented (profiler-driven from `202536`, `204209`, `211055`, `212024`):**
  1. **Round 5 (`203959`, zero-alloc sweep -> `gc=0/0/0` across all 8 scenarios):**
     - `FastLiquidSystem.cs`: byte-exact `_waveMask` `MemoryMarshal.Cast<Color, uint>` `SequenceEqual` snapshot diff in `OnSetWaveMaskData`.
     - `FastModCompatSystem.cs`: `PlayerDrawLayer.DrawWithTransformationAndChildren` indexed `IReadOnlyList` loop; `Player.ResetDamageClassData` in-place array/element reuse; `TriggersPack.CompareDiffs` cached key list; `SpiritReforged.WaterAlpha.ColorClamp` per-frame Sin LUT + direct `LightMapAccess`; `SpiritReforged.UISystem.ModifyInterfaceLayers` cached typed layers; `SpiritReforged.CompositeRenderer.DrawComposite` closure-free loop; `SpiritReforged.PersistentNPCSystem` empty/cooldown early-exits; `Fargowiltas.FargoGlobalBuff.InterfaceResourcesCheck` `[ThreadStatic]` scratch arrays (`HideUnlimitedBuffs` respected); `FargowiltasSouls.WorldUpdatingSystem.PreUpdateNPCs` eliminates 27 `new int[]` + caches `SwarmActiveArgs`; 8/10 constant `Metaball.get_DrawLayers()` IL array caches.
  2. **Round 6 (`204744`):**
     - `SpatialGridSystem.cs`: L1-resident dirty-cell clear (`_dirtyCells` + `_cellMarked`, ~2–4 KB/tick) replacing `EngineHost.TrySpatialRebuild` P/Invoke + 80 KB zero-fill (`EngineHost.TrySpatialRebuild` / `native/src/spatial.rs` kept intact & tested in Suite 3).
     - `FastModCompatSystem.cs`: fixed `FargowiltasSouls.MutantEyeMetaball.get_ShouldRender()` hardcoded `return true;` bug -> `Count > 0` (skips 3 wasted full-screen shader/RT passes per frame).
  3. **Round 7 (`205330`):**
     - `FastModCompatSystem.cs`: `SpiritReforged.HydrothermalVent.UpdateCooldowns` zero-boxing `Point16EqualityComparer` (`_comparer` swap when `Count == 0`) + zero-trampoline empty-skip `ILHook`.
     - `FastScanSystem.cs` + `FastLiquidSystem.cs`: boss-combat throttles (`SceneMetricsInterval = 4` / 15 Hz during boss combat; `PrepareDraw` throttle) — **bug fixed in Round 9:** `FastDustSystem.RefreshBossActive()` was previously gated on `BossAutoBoostEnabled`, silently disabling both throttles when `EnableBossAutoBoost = false`.
  4. **Round 8 (reverted):** `TryPatchCollisionFastExits` swept-bbox air/dry pre-scans regressed `worm_boss_cluster` `16.52 → 17.00 ms` (`+0.48 ms`) in `210402` due to double scanning near arena floors; reverted.
  5. **Round 9 (`211811`):**
     - `FastDustSystem.cs`: decoupled `IsBossActive` from `BossAutoBoostEnabled` so boss throttles run automatically (rain draw suppression & dust cap remain guarded by `BossAutoBoostEnabled`).
     - `FastModCompatSystem.cs` + `FastDustSystem.cs` + `AdamantineConfig.cs`: lazy-gated `FargowiltasSouls` `PhantasmalBolt2.VanillaAI_Detour` & `GolemHead.VanillaAI_Inner_Detour` (detached until Moon Lord `396..401` / Golem `245..249` active, restored on `Unload()` and `/adamantine` toggle), and inlined 3× `FargowiltasSouls` `NewDust_Detour` hooks directly inside `FastDustSystem.OnDustNewDust` (`proj_barrage` `13.89 → 12.58 ms`, `65.2 → 70.5 FPS`).
  6. **Round 10 (`212512`, `worm_boss_cluster` `16.42 → 15.83 ms`, `59.3 FPS`):**
     - `FastLiquidSystem.cs`: raised boss-combat `PrepareDraw` throttle to 6 Hz (`< 10`, instant refresh on any camera shift or outside boss combat), cutting `Texture2D.SetData` + `InternalPrepareDraw` GL stalls (`-0.35 ms` Draw).
     - `FastModCompatSystem.cs`: skipped redundant `Item.Clone()` in `Player.dropItemCheck` (`inventory[58]`) and `Player.ItemCheckWrapped` (`lastVisualizedSelectedItem`, 15-tick refresh for unchanged vanilla items), and fused `Collision.LavaCollision` + `Collision.WetCollision` into single-pass `CheckLavaAndWetFast` in `Projectile.Update` (`-0.24 ms` Update).
  7. **Round 11–12 (`213916`):**
     - Reverted `TryPatchMagicStorageSolidTopHack` (in `Load()` it saw `units=0` and its `ILHook` wrapper regressed `+0.27 ms`).
     - Moved `TryPatchProjectileSwitchTilesFast` to `PostSetupContent()` (`modTriggers=4`, fail-closed `TileLoader.HookSwitchTiles` check) replacing both `Collision.SwitchTiles(6)` callsites in `Projectile.HandleMovement`.
  8. **Round 13 (`214308` — final verified, `8/8 >= 60 FPS`, `0` spikes on all 8):**
     - `AdamantineConfig.cs`: enabled `EnableBossAutoBoost = true` by default (`BossCosmeticDustCap = 800`, preserving 100% of `customData` boss telegraphs and protected dust types).
     - `FastModCompatSystem.cs`: throttled `WorldGen.UpdateWorld_Inner` to 15 Hz during active boss combat (`FastDustSystem.IsBossActive`; full 60 Hz vanilla outside boss combat).
- **Final Verified 28-mod A/B (`profiles/autotest-20261228-214308/report.csv`, `1920×1200`, `150f`, `5/5` Rust, `0` C# errors/warnings, `11/11` headless):**
  - `savanna`: `18.45 → 6.71 ms` (**`2.75×`**, **`103.9 FPS`**, alloc `150 → 41 KB/f`, spikes `34 → 0`, gc `0/0/0`)
  - `spirit_ocean`: `14.30 → 8.49 ms` (**`1.68×`**, **`87.5 FPS`**, alloc `125 → 25 KB/f`, spikes `8 → 0`, gc `0/0/0`)
  - `cursed_coffin`: `20.34 → 7.28 ms` (**`2.80×`**, **`95.2 FPS`**, alloc `112 → 19 KB/f`, spikes `36 → 0`, gc `1/0/0`)
  - `squirrel_workshop`: `16.21 → 6.27 ms` (**`2.58×`**, **`114.0 FPS`**, alloc `144 → 18 KB/f`, spikes `20 → 0`, gc `0/0/0`)
  - `inventory_open`: `14.99 → 5.63 ms` (**`2.66×`**, **`116.9 FPS`**, alloc `129 → 20 KB/f`, spikes `8 → 0`, gc `0/0/0`)
  - **`worm_boss_cluster`**: `44.09 → 15.13 ms` (`upd=7.83ms + draw=7.30ms`, **`2.91×`**, **`60.6 FPS`**, alloc `276 → 49 KB/f`, spikes **`150 → 0`**, gc **`0/0/0`**, `npcs=102`, `projs=408`)
  - **`proj_barrage`**: `32.55 → 11.74 ms` (`upd=5.49ms + draw=6.25ms`, **`2.77×`**, **`73.1 FPS`**, alloc `251 → 36 KB/f`, spikes **`136 → 0`**, gc **`0/0/0`**, `projs=412`)
  - `underworld`: `16.66 → 6.00 ms` (**`2.78×`**, **`113.9 FPS`**, alloc `125 → 17 KB/f`, spikes `28 → 0`, gc `0/0/0`)

### Phase 3.21 (`v0.1.5`) — Round 14: New V2 Large Ruby Vault Icon, Vanilla/tML Core GC (`ModKeybind`/`InfoDisplay`), `FargowiltasSouls v2.0.0.17` Resilience & `8/8 gc=0/0/0` ✅
- **Brand Identity Refresh:** Replaced legacy flat crimson diamond with original pixel-art **V2 Large Ruby Hex Vault** (`mod/icon_workshop.png` `512×512`, `mod/icon.png` `80×80`, `mod/icon_small.png` `30×30`, RGBA PNG32 with crisp transparent margins).
- **9 New Profiler-Driven Optimizations (`212024` CPU + `202536` GC) + Dynamic Version Resilience:**
  1. **Vanilla/tML Core (`Load()`):**
     - `ModKeybind.get_FullName()` zero-alloc cache `ILHook` (eliminates per-tick `String.Concat(Mod.Name, "/", Name)` across every mod keybind check; `3.04%` / `247 ms` GC in `RecipeBrowserPlayer.ProcessTriggers` alone).
     - `InfoDisplayLoader` (`Active`, `ModifyDisplayName`, `ModifyDisplayValue`, `ModifyDisplayColor`, `ModifyDisplayParameters`) 5× indexed-loop `ILHook`s + `InfoDisplay.get_DisplayName()` cached `LocalizedText` `ILHook` (`3.70%` / `301 ms` GC -> `0%`, language-switch-safe).
  2. **Third-Party Modpack (`PostSetupContent()`):**
     - `FargowiltasSouls.GlobalParticleSystem` (`DrawTargets`, `DrawTargetAtLayer`, `DrawParticlesToTargets`) + `BlendingSmokeParticleHandler.DrawParticles`: 4× zero-boxing `FargoParticleFastCheck<TLayer>` `ILHook`s eliminating wasted `SpriteBatch.Scope()` flushes, empty `RenderTarget` switches/blits, and `148 ms` closure GC across empty layers.
     - `FargowiltasSouls.EModeGlobalProjectile.get_FancySwings()`: cached `HashSet<int> { 982, 983, 984, 997 }` (`145.9 ms` `HashSet.Resize` GC -> `0%`).
     - `FargowiltasSouls.FargoSoulsGlobalNPC.PreAI`: tick-cached direct `Main.player` scan replacing `Enumerable.Any` (`143.7 ms` GC + `26,112` scans/tick -> `1` scan/tick, `0 B`).
     - `SummonersAssociation.MinionControlRod.ProjectileAIHook`: lazy-gated (`Hook.Undo()`/`Apply()`) directly inside `SpatialGridSystem.PreUpdateProjectiles()`'s existing NPC scan — removes 2× `SyncProxy` wrappers on `ProjectileLoader.ProjectileAI` (`4.11%` CPU) whenever no `MinionTarget` NPC exists, restoring instantaneously on spawn, `SyncMasterState(false)`, and `Unload()`.
     - `SpiritReforged.ChainObjectSystem.PostDrawTiles`: `.Values` loop (zero `Point16` boxing, `107.3 ms` GC -> `0%`) + lazy `SpriteBatch.BeginDefault()/End()` only when a chain is on screen.
     - `SpiritReforged.SquarePrimitive.PrimitiveStructure`: `[ThreadStatic]` 4-vertex buffer + static index array (`200 ms` GC -> `0%`, cleared on Main Thread in `Unload()`).
     - `PrismaAlchemy.BuffBoxSystem.ModifyInterfaceLayers`: cached `LegacyGameInterfaceLayer` (`74 ms` GC -> `0%`).
  3. **Mod-Update Resilience (`FargowiltasSouls v2.0.0.17`) & Config Parity:**
     - Replaced hardcoded Roslyn ordinals (`<>c__DisplayClass66_0`, `<>c__DisplayClass20_0`, `<0>__VanillaAI_Detour`, `<1>__NewDust_Detour`) with dynamic prefix/suffix + delegate-type matching, immediately restoring `ProjClosure=True`, `PhantasmalAI=True`, `GolemAI=True`, `Inlined3xNewDust=True` on `FargowiltasSouls v2.0.0.17`.
     - Added `FastModCompatSystem.SyncMasterState(EnableAdamantine)` in `AdamantineConfig.OnChanged()` so ModConfig GUI toggles match `/adamantine on|off` 100%.
- **Verified 28-mod A/B (`profiles/autotest-20261229-175605/report.csv`, `1920×1200`, `150f`, `balanced`, `FargowiltasSouls v2.0.0.17`, `5/5` Rust, `0` C# errors/warnings, `11/11` headless — `8/8 gc=0/0/0`):**
  - `worm_boss_cluster`: `19.97 → 6.37 ms` (**`3.13×`**, `40.8 → 71.9 FPS`, alloc **`271 → 37.7 KB/f (-86.1%)`**, spikes **`63 → 0`**, `gc=0/0/0`)
  - `proj_barrage`: `13.82 → 5.08 ms` (**`2.72×`**, `48.4 → 77.9 FPS`, alloc **`251 → 28.0 KB/f (-88.8%)`**, spikes **`38 → 0`**, `gc=0/0/0`)
  - `cursed_coffin`: `9.69 → 3.18 ms` (**`3.05×`**, `57.5 → 109.8 FPS`, alloc **`113 → 14.4 KB/f (-87.2%)`**, spikes `13 → 0`, `gc=0/0/0`)
  - `savanna`: `9.93 → 3.51 ms` (**`2.83×`**, `50.3 → 91.0 FPS`, alloc `149 → 38.5 KB/f`, spikes `36 → 0`, `gc=0/0/0`)
  - `squirrel_workshop`: `8.07 → 3.11 ms` (**`2.59×`**, `63.2 → 113.9 FPS`, alloc **`136 → 14.6 KB/f (-89.3%)`**, spikes `7 → 0`, `gc=0/0/0`)
  - `underworld`: `7.58 → 2.97 ms` (**`2.56×`**, `64.0 → 100.1 FPS`, alloc **`120 → 14.4 KB/f (-88.0%)`**, spikes `5 → 0`, `gc=0/0/0`)
  - `spirit_ocean`: `7.20 → 3.67 ms` (**`1.96×`**, `63.6 → 97.3 FPS`, alloc **`121 → 18.4 KB/f (-84.8%)`**, spikes `10 → 0`, `gc=0/0/0`)
  - `inventory_open`: `8.47 → 3.06 ms` (**`2.77×`**, `54.2 → 90.4 FPS`, alloc **`127 → 18.2 KB/f (-85.7%)`**, `gc=0/0/0`)

### Phase 3.22 (`v0.1.6`) — Round 15: Buff-Aware Solid Cull, 3-Slot WaveMask Dedup, Zero-Alloc Fargo PotionBag & Revenge, First-Class macOS Universal2 Support ✅
- **macOS First-Class Native Support (Linux + Windows + macOS Parity):**
  - Bundled real Apple-linked **Mach-O Universal2** `mod/Native/libadamantine.dylib` (`arm64` Apple Silicon NEON + `x86_64` Intel/Rosetta 2 with runtime AVX2 dispatch, `@rpath` install name, ad-hoc `codesign`).
  - Added macOS XNU QoS P-core scheduling in `PCoreAffinitySystem.cs` (`QOS_CLASS_USER_INTERACTIVE` for Main Thread, `QOS_CLASS_USER_INITIATED` for Rayon workers, clean restore on `/adamantine off` and `Unload()`).
  - Hardened `NativeBridge.cs` (`chmod 0755` on Unix extraction + architecture diagnostics), added `scripts/build-macos.sh`, and fixed `.github/workflows/build.yml` for SHA-256 Git repos (`git clone`) + `macos-latest`.
- **Round 15 Real-World Performance Wins (`autotest-20261230-132630` & `132832`):**
  - `FastBlackSolidCullSystem`: per-buff `byte[] _cullMask` (Spelunker/Danger/BiomeSight only skip matching highlighted tiles; removed NightVision/Hunter full-cull bailouts) → `solid_cull: 0 → 243,310` under full buff setups.
  - `FastLiquidSystem`: 4-slot `WaterShaderData._viscosityMaskChain` ring-buffer tracking (`wmHit: 0% → 98%+`).
  - `FastColorSliceSystem`: inlined `SpiritReforged.WaterAlpha` clamp directly inside `GetCornerColorsForLiquidDirect`, eliminating `14.2 ms` `SyncProxy` overhead (`spirit_ocean: 1.96× → 2.82×`, `109.7 FPS`).
  - `FastModCompatSystem`: zero-alloc `Fargowiltas.PotionBagSystem.ApplyCoolerBuffs`, zero-alloc `CoinLossRevengeSystem.CheckRespawns`, idle skip `Chest.UpdateChestFrames`, open-sky skip in `WorldGen.UpdateWorld_Inner`, cached `PrismaAlchemy.IntroMessageSystem` layer.
  - `mod/build.txt`: cleaned `displayName = Adamantine` (fixes duplicate title in tML's `Updated Mods:` popup).

### Phase 4 (`v2.0` Architecture) — Observability, ARM64 NEON Intrinsics, FNA Batching Hygiene & VSync-Free Dynamic Frame-Budget Governor ✅
- **Pillar 0 — Structured Observability (`AdamantineDiagnosticsSystem.cs`):** `/adamantine diagnose [frames|now]` exports `schemaVersion=2` JSON (`<SavePath>/adamantine-diagnose.json`) with frametime percentiles (`P50/P95/P99/max/spikes`), GC/alloc rate, kernel/FNA/Governor counters, mod census, and 9 automated health/conflict advisories; extended `/adamantine profile` & `AutoTestHarnessSystem` CSV/JSON (`adm_fna_skip`, `adm_tile_vb0`, `adm_flame_skip`, `adm_gov_lvl`).
- **Pillar 1 — Native ARM64 NEON Intrinsics (`native/src/light.rs`):** Hand-tuned `aarch64` NEON backend (`transpose_8x8_u8`, pointer-direct `transpose_4x4_neon`, branchless `blur_strip_achromatic_neon`, `vqtbl2q_u8` + IEEE-754 `vmaxnmq_f32` `blur_strip_rgb_neon`, and hardware `vst3q_f32` AoS3 unpack); verified bit-exact (`0.000E+000`) on real Apple Silicon (`macos-latest` CI `52853802742`) and bundled in Universal2 `libadamantine.dylib` alongside MSVC `+crt-static` `adamantine.dll` and portable `libadamantine.so`.
- **Pillar 2 — FNA Batching & Idle Mod Renderers (`FastFnaBatchSystem.cs` + `FastModCompatSystem.cs`):**
  - `SpriteBatch.FlushBatch` IL skip for empty `Main.spriteBatch` flushes (strictly excluding `TileBatch._spriteBatch` and custom effects) — eliminates **`~104–114` redundant `PrepRenderState()`/`FNA3D_ApplyEffect()` calls per frame** (`Effect.INTERNAL_applyEffect` dropped `5.8% → 2.93%` in post-v2 trace `200625`).
  - Zero-alloc `TileBatch.DrawBatch`/`SortedDrawBatch` primary `VertexBuffer` read (eliminating per-flush `VertexBufferBinding[]` allocations).
  - Zero-alloc tick-cached guard for `FargowiltasSouls.FlameFieldRenderer` (`PrepareTarget` + `DrawProjectiles`).
- **Pillar 3 — VSync-Free Dynamic Frame-Budget Governor (`FrameBudgetGovernorSystem.cs`):** Zero-alloc 120-frame monitor + hysteresis `L0/L1/L2` governor driven by VSync-free `workMs = Update + Draw` (`Main.OnPreDraw` + `PostDrawInterface` + `Pre/PostUpdate`), staying strictly at Level 0 whenever smooth (`adm_gov_lvl = 0` across all 10 verified real-GPU scenarios).
- **Verified Real-GPU A/B (`profiles/autotest-20261230-195127/report.csv`, 28 mods, `1920×1200`, `balanced`, `8/8 gc=0/0/0`):**
  - `worm_boss_cluster`: `20.81 → 5.87 ms` (**`3.55×`**, `74.4 FPS`, alloc `272 → 35.8 KB/f`, `19,352` FNA skips, `gc=0/0/0`)
  - `proj_barrage`: `13.57 → 4.32 ms` (**`3.14×`**, **`98.3 FPS`**, alloc `251 → 26.0 KB/f`, spikes `26 → 0`, `gc=0/0/0`)
  - `cursed_coffin`: `9.46 → 2.97 ms` (**`3.19×`**, `108.5 FPS`, `13.5 KB/f`, `0` spikes) | `inventory_open`: `8.61 → 2.72 ms` (**`3.16×`**, `100.0 FPS`, `0` spikes) | `savanna`: `2.99 ms` (`102.2 FPS`) | `spirit_ocean`: `2.88 ms` (`100.5 FPS`) | `squirrel_workshop`: `2.89 ms` (`99.4 FPS`, `VisDiff 0.10%`) | `underworld`: `2.80 ms` (`102.9 FPS`)
  - Real save `Unhurting_Salt` (`autotest-20261230-200456`): `custom_spot 20.80 → 6.90 ms (3.01×, gc=0/0/0)`, `cave_dark 17.36 → 8.13 ms (2.14×, gc=0/0/0)` (down from `12.68 ms`).
- **Long 15s Continuous Traversal & Mobile Combat (`--journey`, `profiles/autotest-20261230-212139` & `212446`) + 4 Traversal Fixes:**
  - Added `--journey` preset (`jungle_to_hell_descent`, `surface_flight_sweep`, `mobile_boss_arena`, `biome_grand_tour`; 900 measured frames / ~15s per pass + 90f warmup pre-sweep eliminating cold-start Pass-0 bias + sustained boss HP keep-alive) in `AutoTestHarnessSystem.cs` and `scripts/autotest-client.sh` (plus `ADAMANTINE_AUTOTEST_TMOD` override for isolated version-to-version benchmarks).
  - Profiled `--journey` with `dotnet-trace` (`210433`) and implemented 4 verified fixes:
    1. `FastModCompatSystem.TryPatchSpiritScarecrowDrawHat`: zoom-aware `±256px` off-screen frustum cull on `SpiritReforged.ScarecrowSlot.DrawHat` (`3.1%` Draw, `3,960` off-screen full-player renders eliminated).
    2. `FastModCompatSystem.TryPatchDrawInfoAccsRequestCache` & `TryPatchSpiritTileMergerCache`: 0-instr-delta in-place `Dictionary<string, Asset<Texture2D>>` cache (`26,235` `ModContent.Request<Texture2D>` lookups cached).
    3. `FastLiquidSystem.TryFastDryPrepareDraw`: fused single-pass bit-exact dry-area fast-path skipping Terraria's 5-pass `LiquidRenderer.InternalPrepareDraw` (`255/255` skipped in `mobile_boss_arena`, `439` total across `--journey`).
  - **3-way apples-to-apples (`Vanilla` vs `v0.1.3` vs `v2.0`, 900f/15s each):**
    - `jungle_to_hell_descent`: `10.16 ms (56.8 FPS)` → `v0.1.3 5.78 ms (68.0 FPS)` → **`v2.0 4.11 ms (92.1 FPS, 2.47× vs Van / 1.41× vs 0.1.3, spikes 89→56→2, alloc 170→64.7→16.8 KB/f)`**
    - `surface_flight_sweep`: `8.37 ms (61.5 FPS)` → `v0.1.3 4.42 ms (74.4 FPS)` → **`v2.0 3.18 ms (97.6 FPS, 2.63× vs Van / 1.39× vs 0.1.3, spikes 12→33→0, alloc 282→95.5→17.6 KB/f)`**
    - `mobile_boss_arena`: `13.30 ms (48.3 FPS)` → `v0.1.3 8.17 ms (57.0 FPS)` → **`v2.0 5.55 ms (72.2 FPS, 2.39× vs Van / 1.47× vs 0.1.3, spikes 211→120→9, alloc 281→98.3→51.5 KB/f)`**
    - `biome_grand_tour`: `11.50 ms (58.1 FPS)` → `v0.1.3 7.05 ms (64.2 FPS)` → **`v2.0 4.86 ms (87.6 FPS, 2.37× vs Van / 1.45× vs 0.1.3, spikes 48→65→3, alloc 176→82.5→21.0 KB/f)`**

### Phase 4.1 (`v0.2.0` Release, Rounds 16–17, Standalone `ZBenchHarness` Registry & Workshop Competitor Benchmarks) ✅
- **Rounds 16–17 (`FastModCompatSystem.cs` → 63 `TryPatch*` methods):** Zero-SyncProxy `TileDrawing.GetTileDrawData` inline (detaching `SpiritReforged.FrameHeightSet` + `DaybreakTileSets`), `TriggersSet.Reset` zero-alloc, `WindGrid.ScanPlayer` zero-alloc, `SpiritReforged.TileMerger` 8× constant `int[]` hoist, `BestiaryRespriteSystem` change-gate, `PotionBag.AnyCompletedPotions`, `RadiantPlayer.PreUpdate`, and `TeamSpectate` UI layer cache. Released and tagged as **`v0.2.0`** (`d5d3b70`) with 3-OS native libs (`libadamantine.so`, `adamantine.dll`, `libadamantine.dylib` Universal2 ARM64 NEON).
- **NixOS `dotnet-trace` OpenSSL Fix (`95025aa`):** Fixed `CryptoNative_EnsureOpenSslInitialized` `SIGABRT` in `scripts/autotest-client.sh` and `scripts/profile-tml.sh` by routing `dotnet-trace` through the system/Nix `.NET` runtime (or `nix-ld` `LD_LIBRARY_PATH` fallback).
- **Standalone `ZBenchHarness` Registry (`tools/bench-harness/`, `scripts/bench-registry.sh`, `docs/BENCHMARK_HISTORY.md`):** True zero-Adamantine baseline + untouched historical versions `v0.1.0`..`v0.2.0` across `normal` (10 scenarios) and `journey` (4 × 15s = `3,600` frames) with 23-subphase X-rays and worst-spike forensics.
- **Fair Head-to-Head Workshop Competitor Suite (`scripts/bench-competitors.sh`, `docs/COMPETITOR_BENCHMARKS.md`, `2dabe22`):**
  - Verified Adamantine `v0.2.0` vs `Not Quite Nitrate v1.0.9.1`, `tOptimization v0.41.1`, `Clientside Lag Prevention v2.0.1`, and `Lag Remover v1.9` across **both `vanilla` and `28-modpack`** (`normal` + `journey`), with log-verified hook activation and fair configs:
    - **28-Modpack:** **`2.87× / 114.3 FPS`** (`normal`) & **`2.82× / 106.4 FPS`** (`journey`) vs best rival `1.16–1.18× / 69–70 FPS`.
    - **Vanilla:** **`2.02× / 119.8 FPS`** (`normal`) & **`1.89× / 119.3 FPS`** (`journey`, `worm_boss_cluster 3.34× / 118.4 FPS`) vs best rival `1.08–1.10×`.

### Phase 4.2 (`v0.2.1` — Round 18: Profiler-Driven CPU & GC Sweep) ✅
- Driven by fresh `v0.2.0` `dotnet-trace` CPU (`profiles/autotest-20261231-134945`) and `gc-verbose` (`profiles/autotest-20261231-135220`) captures on the 28-modpack (`FastModCompatSystem.cs` → **69 `TryPatch*` methods**: `21` in `Load()` + `48` in `PostSetupContent()` + `FastChatTextSystem` `5/5` hooks):
  1. **`SpiritReforged.CustomContainerLoader.PreventContainerAnimation` zero-`SyncProxy` inline (`306.6 ms` Draw):** detached `On_TileDrawing.CacheSpecialDraws_Part2` detour (restored cleanly on `/adamantine off` and `Unload()`) and emitted a 3-instruction `bool[] _isSpiritCustomContainer` guard right before `CacheSpecialDraws_Part2` inside `TileDrawing.DrawSingleTile`.
  2. **`SpiritReforged.ExtraDrawOnPlayer.DrawPlayers()` empty-dict guard (`7.77%` GC: `3.87%` + `3.90%` `SZArrayHelper`):** Expression-compiled `Player.GetModPlayer<ExtraDrawOnPlayer>().DrawDict.Count` check skips 3 `new List<>()` + `Main.player.Where(...)` LINQ allocations on every frame when no extra player draw is queued (`0 B/frame`).
  3. **`SyncLastVisualizedItem` modded-item idle skip (`153.9 ms` Update + `3.10%` GC):** extended `FastModCompatSystem.SyncLastVisualizedItem` to skip redundant `Item.Clone()`/`GlobalType.Clone()` for idle unchanged modded held items (30-tick safety refresh; instant on click/swing/swap).
  4. **`ChatManager.ParseMessage` zero-Regex fast-path (`2.36%` GC):** hand-written zero-Regex parser in `FastChatTextSystem` handling both plain strings and well-formed `[tag(/options)?:text]` chat tags via cached `ChatManager._handlers` (clean fallback for escapes/nested brackets; verified bit-exact vs vanilla Regex in `HeadlessTestSuite`).
  5. **`Main.SortStardustDragonProjectiles` (`2.60%` GC):** entry-guard `ILHook` skipping `new List<List<int>>()` when no projectile has `type == 628`.
  6. **`ResourceOverlayLoader.Pre/PostDrawResource` (`2.39%` GC):** zero-trampoline `ILHook`s passing `in ResourceOverlayDrawContext` (`ldarga`) over concrete `List<ModResourceOverlay>` (eliminates ~1,800 boxed `IEnumerator`s/sec + 72 B struct copies).
  7. **`Main.CheckBossIndexes` (`2.05%` GC):** zero-alloc active-boss index check reusing `IsNpcActiveOfType` (eliminates 5× `new int[1]`/tick).
  8. **`BossChecklist.RecordModPlayer.get_RecordsForWorld()` (`1.06%` GC):** 0-delta in-place `ILHook` replacing per-tick `Guid.ToString()` with `GetCachedGuidString(ref Guid)` (`0 B/tick`).
- **Verified Back-to-Back `v0.2.0` vs `v0.2.1` (`ZBenchHarness`, 28 mods, `1920×1200`, same session):**
  - **`journey` (`3,600f`):** alloc **`36.9 → 29.6 KB/f (-19.8%)`**, GC **`6/6/0 → 1/0/0`**, spikes `>25/>33ms` **`76/48 → 35/20 (-54%/-58%)`**, 1% Low FPS **`23.0 → 34.5 (+50%)`**, work **`-3.8%`** (`D:other -8.7%`, `D:renderTiles2 -14.2%`, `U:players -7.7%`).
  - **`normal` (`10` scenarios):** alloc **`21.3 → 19.8 KB/f (-7.0%)`**, GC **`2/2/0 → 1/0/0`**, spikes `>25/>33ms` **`6/6 → 2/1 (-67%/-83%)`**, P99 **`-6.5%`**, 1% Low FPS **`+9.8%`**.
  - **Live A/B parity (`autotest-20261231-141534`, 4 scenarios):** `surface_forest 3.68× (15 KB/f)`, `savanna 3.20× (10 KB/f)`, `squirrel_workshop 1.89×`, `inventory_open 3.94× (14 KB/f)` — **4/4 `gc=0/0/0`**, **4/4 `0` spikes**, clean live `OFF ↔ ON` detour restore.

### Phase 4.3 (`v0.2.2` — Round 19: Vanilla + Modpack Zero-Alloc GC Sweep) ✅
- Driven by `gc-verbose` allocation profiles (`FastModCompatSystem.cs` → **73 `TryPatch*` methods**: `24` in `Load()` + `49` in `PostSetupContent()`):
  1. **`ScreenShaderData.Apply()` (`2.11%` GC — Vanilla + all modpacks):** 0-delta in-place `ILHook` replacing `"uImageSize" + i.ToString()` with cached static strings (`0 B/frame`).
  2. **`FancyClassic` / `HorizontalBars` `ResourceDrawSettings.TextureGetter` (`0.72%+` GC — Vanilla + all modpacks):** 0-delta in-place `ILHook` across `DrawLifeBar`/`DrawManaBar`/`Draw` (`10` sites, `8` drawers) caching per-instance `TextureGetter` delegates (`0 B/frame`).
  3. **`MusicLoader.GetMusicSlot(Mod, string)` (`0.73%+` GC — all `ModSceneEffect` mods):** zero-boxing `MusicSlotKey` dictionary cache eliminating per-tick `String.Concat(mod.Name, "/", path)` (`0 B/tick`).
  4. **`FargowiltasSouls.FargoSoulsPlayer.ModifyScreenPosition()` (`2.92%` GC + 1,001-projectile LINQ scan/frame):** zero-alloc `for` loop with cached `CoffinPlayerSoul` projectile ID (`0 B/frame`).
  5. **`SpiritReforged.PersistentNPCSystem.ActiveRegion` (`1.62%` GC):** zero-alloc `ILHook` replacing per-tick `<>c__DisplayClass` + `PlayerCheck` delegate allocation with direct `Main.player` distance check (`0 B/tick`, exact `CooldownCounter %= 60` parity).
- **Verified in `ZBenchHarness` (`profiles/registry-20261231-192701-v0.2.2`, 28 mods, `1920×1200`):** all 5/5 Round 19 patches active with zero warnings/exceptions, `normal` allocations dropped to **`19.4 KB/f`** (`savanna 11.9 KB/f`, **`0/0/0` GC across all 10/10 scenarios**), `journey` **`1/0/0` GC** across `3,600` frames, Peak RSS down to **`2,053 MB` (`normal`) / `1,986 MB` (`journey`)**.

## Next High-Value Levers (Post-`v0.2.2` / Future)

1. **Calamity + Infernum / Wrath of the Gods Benchmark & Profile Pack**:
   - Add a `calamity` pack preset to `scripts/bench-competitors.sh` (exercising `tOptimization`'s Calamity/Infernum/Noxus integrations head-to-head against Adamantine) and profile Calamity-specific hot loops for `v0.2.1`.
2. **Live Co-op & Reload Stress Check**:
   - Run a real multiplayer Host & Play session to validate `SteamPresenceSystem` lobby join visibility and `SpatialGridSystem` `netOffset` hitboxes with remote players, plus 3× consecutive *Reload Mods* with zero warnings or ALC leaks.
3. **Release Binary Sync**:
   - Before publishing a new Steam Workshop build whenever `native/` changes, run `./scripts/build-windows.sh` so `mod/Native/adamantine.dll` stays aligned with `libadamantine.so` (`ABI v1`).
4. **Optional Extra Headroom in Extreme Worm Bosses**:
   - Profile `DrawProjectiles`, `DrawNPCs`, and `ProjectileLoader.ProjectileAI` in `worm_boss_cluster` via `./scripts/autotest-client.sh --modpack --scenarios worm_boss_cluster --frames 240 --warmup 180 --pass-mode adm --trace`.

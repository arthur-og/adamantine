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

## Next High-Value Levers (Zero/Low Risk)

1. **Live Boss-Fight Re-Profile (`495e102`)**:
   - Reload mods and run `/adamantine profile 300` + `/adamantine status` in the same multi-boss scene to verify live `Projs` ms drop and `SpatialGrid(IL=True)` skip/filter ratios.
2. **Optional Persistent Hyprland Fix**:
   - Apply `direct_scanout = 0` and add `dotnet` to the Steam game window rule in your Hyprland config (see `docs/TROUBLESHOOTING.md`).
3. **Phase 4 — Further Profiler-Driven Targets**:
   - Only if still significant after `495e102`: inspect `DrawProjectiles` (`2.06 ms`), `Players` (`1.78 ms`), and `DrawUI` (`1.52 ms`) before touching them.

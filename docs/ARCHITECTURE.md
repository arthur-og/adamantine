# Architecture — Adamantine (`v0.1.5`, `.NET 8 ↔ Rust FFI ABI v1`)

Adamantine is structured in **three layers**, placing every kernel on the cheapest side of the managed/native boundary:

1. **Layer 1 — Rust Native SIMD Kernel (`native/`, `ABI v1`)**: Compute-dense floating-point lighting propagation (`adm_light_blur`) crossed **once per lighting frame** over pinned zero-copy buffers.
2. **Layer 2 — Pure-.NET 8 Render, Scan, Simulation, GC & System Kernels (`mod/Core/Fast*.cs`, `SpatialGridSystem.cs`, `PCoreAffinitySystem.cs`)**: Memory-bound or managed-object loops where avoiding P/Invoke pinning, trampolines, and heap allocations beats crossing FFI.
3. **Layer 3 — Modpack & tML Hot-Loop Compatibility Layer (`mod/Core/FastModCompatSystem.cs`)**: Surgical patches for verified CPU/GC hotspots in tML core (`Load()`) and third-party mods (`PostSetupContent()`), with strict reload/master-toggle restoration.

---

## 1. The Golden Rule: Coarse FFI Batching (or Zero FFI When Memory-Bound)

- **Anti-pattern (per-entity FFI)**: Calling Rust per projectile, tile, or dust particle. P/Invoke transition + pinning destroys any SIMD gain.
- **Adamantine pattern**:
  1. Allocate a persistent `EngineState` in Rust once during `Adamantine.Load()`, held as an opaque `IntPtr` in `EngineHost` behind a `ReaderWriterLockSlim`.
  2. Reuse pre-allocated scratch buffers across frames (**zero per-frame heap allocations** in both .NET GC and Rust).
  3. Cross FFI **at most once per lighting frame** (`adm_light_blur`).
  4. When profiling proves a managed-memory kernel is faster directly in C# (e.g., `FastDustSystem` single-pass scan over `Main.dust[]`, or `SpatialGridSystem` L1-resident dirty-cell clear avoiding an 80 KB zero-fill + `ReaderWriterLockSlim` per tick), keep the production hot path in C# and retain the Rust export (`adm_spatial_rebuild`, `adm_dust_cull_batch`) intact in `ABI v1` + `HeadlessTestSuite` for deterministic parity testing.

---

## 2. Layer 1: Native Kernels (`native/src/`)

### Kernel 1: AoSoA SIMD `LightMap.Blur` (`native/src/light.rs`, `mod/Core/FastLightSystem.cs`)

In Terraria's `LightMap`, `_colors` is `Vector3[]` in column-major order (`index = x * height + y`) and `_mask` is `LightMaskMode[]` (`u8`).

- **AoSoA 8-lane strips (`[strip][step][8 lanes]`)**:
  - One 8-column strip of 120 tiles is `8 × 120 × 4 B = 3.84 KB` per channel — stays completely inside L1d cache during both forward and backward passes.
  - Zero `unsafe` inside parallel loops via disjoint `par_chunks_mut(steps * 8)`.
- **Portable runtime AVX2 dispatch (`-C target-cpu=x86-64`)**:
  - Runtime `is_x86_feature_detected!("avx2")` dispatches to explicit AVX2 8×8 pointer-direct float transposes, SSE2 8×8 byte transposes for 1-byte packed `LightMaskMode` strips (12× smaller than 3× `f32` decay buffers), `vpermps` in-register decay LUT lookups, fused R+G+B ILP recurrence, branchless `vandnps` zero-cutoff (`0.0185f`), an achromatic strip fast-path (`_mm256_blendv_ps`, `(mask_or & !1u8) != 0` preserving mode 4 `CrackedBricks`), and `unpack_h_to_col_strip_avx2`.
  - Non-AVX2 CPUs fall back cleanly to portable `wide::f32x8` (zero `SIGILL`).
- **Adaptive single-thread dispatch & optional Rayon pool (`native/src/state.rs`)**:
  - Grids `<= 40,000` tiles (`160×100`, `240×140`) always run single-threaded on the pinned P-core (measured faster than 2–4 threads by eliminating Rayon fork-join barriers and E-core wake-up jitter).
  - `EngineState` spawns `Option<ThreadPool>` only when `worker_threads > 1` (default `WorkerThreads = 1` = zero idle background threads).
- **Exact pass semantics**: `adm_light_blur` accepts `passes` (default `2`) and `zero_cutoff` (`0.0185f`), running vertical forward/backward then horizontal forward/backward per pass (`0.000E+000` bit-exact vs vanilla `LightMap.Blur`).

### Kernel 2 & 3 Native Exports (`native/src/spatial.rs`, `native/src/dust.rs`)

- Retained in `ABI v1` and tested by Rust `parity_and_abi.rs` + real-CLR `HeadlessTestSuite` Suites 3 and 4.
- Live production runs both loops directly in C# (Section 3) to avoid FFI lock/pinning and 80 KB zero-fill overhead.

---

## 3. Layer 2: Pure-.NET 8 Kernels (`mod/Core/`)

### Shared Fast Access (`LightMapAccess.cs`)
- Reflection-once compiled getters for `Lighting._activeEngine`, `LightingEngine._activeLightMap`, `_activeProcessedArea`, `LightMap._colors`, and `_mask`, plus a per-pass flat grid cache (`TryGetActiveGridFast`, `IsTilePitchBlack`). Falls back cleanly to vanilla on `Retro`/`Trippy` or custom `ILightingEngine`.

### Lighting Scan & Render Pipeline
- **`FastScanSystem.cs`** (`Phase #1 / #2 / #3`):
  - **Phase #1 (`ExportToMiniMap`)**: single-threaded P-core fast-path skipping zero-light unexplored tiles; throttled (`MiniMapUpdateInterval = 4`, instant refresh on `>= 12` tile move or fullscreen map) and staggered away from Phase #2.
  - **Phase #2 (`SceneMetrics.ScanAndExportToMain`)**: zero-alloc direct scan preserving `ExportTileCountsToMain()` and non-`Main.SceneMetrics` callers (`MagicStorage` / `SerousCommonLib`), fast dispatch for `FargoGlobalTile.NearbyEffects` and `UnCalamityModMusic.WorkshopDetection`, `SceneMetricsInterval = 1` default (`15 Hz` during active boss combat, adaptive `<= 12` when slow).
  - **Phase #3 (`TileLightScanner.ExportTo`)**: zero-alloc reusable `ParallelForAction`, direct `_colors`/`_mask` writes, 3-band (`Surface` / `Underground` / `Underworld`) IL-verified zero-light skips, water-style emissive check (`IWaterStyleModifyLight`), and dynamic `HEROsMod.LightHackGlobalWall` whitelist (`LightStrength <= 0`).
- **`FastColorSliceSystem.cs`**: bit-exact `GetColor4Slice`, `GetColor9Slice`, `GetCornerColors`, and `*Direct` entrypoints (`LightMapAccess` flat reads, `gb == 1f` specialization, all-zero 3×3 fast-path, 3-column streaming). `Lighting.GetColor(x, y)` is intentionally **not** hooked (`.NET 8` JIT devirtualization makes hooking it `0.20–0.37×` slower).
- **`FastRenderBlackSystem.cs`**: in-place `ILHook` reusing static `DepthStencilState.Default` in `Main.RenderBlack` and `Main.RenderWalls` (zero unmanaged GPU leaks; cached fallback state disposed on `Unload()`), plus single-thread P-core column-major `DrawBlack` (delegates to `orig` in `CalamityMod.SunkenSeaBiome`).
- **`FastBlackSolidCullSystem.cs`**: zero-trampoline `TileDrawing.Draw` `ILHook` skipping `DrawSingleTile` for 4-side-occluded pitch-black vanilla + safe modded opaque terrain tiles. Whitelists 9 IL-verified `GlobalTile` hooks and dynamically excludes their registered tile IDs (re-checked on `OnWorldLoad()`; unknown hooks fail safe to `On_TileDrawing.DrawSingleTile`).
- **`FastSlicedTileSystem.cs`**: zero-trampoline in-place `ILHook` inside `TileDrawing.DrawBasicTile` replacing `DrawSingleTile_SlicedBlock` with direct `LightMap` reads, fullbright `16×16` shortcut, and horizontal + vertical slice coalescing (`-84%` draws, bit-exact).
- **`FastBackgroundCullSystem.cs`**: `On_Main.ShouldDrawBackgroundTileAt` + in-place `Main.DrawBackground` `ILHook` (zero-alloc `Color[9]`/`Stopwatch`, Dirt/Fade/Cavern early culls, live `Lighting.GlobalBrightness`, vertical 2-row coalescing).
- **`FastLiquidSystem.cs`**: per-frame & cross-frame (`Main.GameUpdateCount`) `LiquidRenderer.PrepareDraw` dedup, boss-combat `6 Hz` throttle (instant refresh on camera move), byte-exact `_waveMask` `MemoryMarshal.Cast<Color, uint>` `SequenceEqual` snapshot diff in `SetWaveMaskData`, and 0-added/0-removed in-place operand swaps in `DrawNormalLiquids`.
- **`FastAllocHooksSystem.cs`**: in-place zero-alloc `ILHook`s across `WallDrawing.DrawWalls` (pitch-black wall cull for vanilla + safe modded walls, center-first `FullTileFast`, 4-read `DrawWallOutlinesFast`, O(1) `WallLoader` bypass, `LoadWallFast`), `Sandstorm.EmitDust`, and `LightingEngine`.
- **`FastTilePaintSystem.cs`**: replaces `TilePaintSystemV2`'s 4 render dictionaries (`_tilesRenders`, `_wallsRenders`, `_treeTopRenders`, `_treeBranchRenders`) with Expression-compiled zero-boxing value-type `IEqualityComparer<T>` instances; restores standard dictionaries on `Unload()`.

### Simulation, Entity, UI, Audio & OS Isolation
- **`SpatialGridSystem.cs`**: `64×40` grid (`128px` cells, `4 × ulong = 256` bits covering all `Main.maxNPCs = 200`). Rebuilt per tick in C# using L1-resident dirty-cell clear (`_dirtyCells` + `_cellMarked`, ~2–4 KB/tick instead of clearing 80 KB + P/Invoke lock). `IL_Projectile.Damage` queries a stack-local `SpatialCursor` (100% re-entrancy safe) and iterates only set bits via `BitOperations.TrailingZeroCount`, padding by `npc.netOffset + 16px` and excluding all vanilla/modded custom-`Colliding` projectiles.
- **`FastDustSystem.cs`**: single-pass zero-copy dust culling + exact Bresenham cosmetic cap (`MaxOnScreenCosmeticDust = 2400`, `BossCosmeticDustCap = 800`, 100% `customData != null` + 2048-bit protected type mask preserved), `IL_Dust.NewDust` tick-scoped free-slot cursor, `On_Dust.NewDust` early-reject + inlined Fargo dust overrides, `PreUpdateGores` off-screen culling, zoom-aware `±128px` draw culling (`DrawDust`/`DrawGore`/`CombatText`), and decoupled `IsBossActive` / `HasActiveSavannaCloud` trackers.
- **`FastPlotTileSystem.cs`**: zero-alloc `O(V)` BFS queue + generation-stamped visited table for `Utils.PlotTileArea`.
- **`FastWeatherSystem.cs`**: `Main.DrawRain` & `Rain.Update` pitch-black/off-screen culling + boss rain draw suppression (gated on `BossAutoBoostEnabled`).
- **`FastChatTextSystem.cs`**: plain-string `SpriteBatch.DrawString` fast-path across all 3 `ChatManager` `string` overloads + `DrawColorCodedStringShadow(TextSnippet[])` routing through patched `DrawColorCodedString(TextSnippet[])` (`0%` `Regex.Split`).
- **`FastSoundSystem.cs`**: `SoundPlayer.Play_Inner` early-exit for strictly inaudible non-looped sounds without custom callbacks.
- **`FastFnaBatchSystem.cs`**: `SpriteBatch.FlushBatch` IL skip for empty `Main.spriteBatch` flushes (strictly excludes `TileBatch._spriteBatch` and custom effects) + zero-alloc `TileBatch.DrawBatch`/`SortedDrawBatch` primary `VertexBuffer` read.
- **`FrameBudgetGovernorSystem.cs`**: 120-frame zero-alloc frametime ring buffer (`P50/P95/P99/Spikes`) + hysteresis L0/L1/L2 Dynamic Frame-Budget Governor (`PostDrawInterface`, strictly zero overrides at Level 0).
- **`AdamantineDiagnosticsSystem.cs`**: `/adamantine diagnose [frames|now]` structured `schemaVersion=2` JSON export (`<SavePath>/adamantine-diagnose.json`) + automated conflict/health advisories.
- **`PCoreAffinitySystem.cs`**: Linux 3-tier topology (`Main=P`, `Workers/GL=E`, excluding `LP-E` via relative `>= 10%` freq gap) + Windows hybrid P-core pinning (`GetLogicalProcessorInformationEx`) + macOS XNU QoS (`USER_INTERACTIVE` P-core cluster for Main Thread, `USER_INITIATED` for Rayon workers), lock-guarded off-thread worker reclaim, full restore on `/adamantine off` and `Unload()`.
- **`SteamPresenceSystem.cs`**: periodic Steamworks `"connect"` (`+connect_lobby <id>`) & `"status"` RichPresence refresh for Linux/Family Sharing co-op visibility.

---

## 4. Layer 3: Modpack Compatibility (`FastModCompatSystem.cs`)

`FastModCompatSystem` splits patches strictly by load-order dependency:
- **`Load()` (13 vanilla/tML core patches)**: `SceneEffectLoader`, `Collision.SlopeCollision`, `TeleportPylonsSystem`, `EquipLoader.GetEquipTexture` cache, `PlayerDrawLayer.ResetVisibility`, `PlayerDrawLayer.DrawWithTransformationAndChildren`, `Player.ResetDamageClassData`, `Player.dropItemCheck`/`ItemCheckWrapped` `Item.Clone` skip, `Projectile.Update` `LavaCollision`+`WetCollision` fusion, `WorldGen.UpdateWorld_Inner` boss 15 Hz throttle, `TriggersPack.CompareDiffs`, `ModKeybind.FullName` cache, and `InfoDisplayLoader` (5× indexed loops) + `InfoDisplay.DisplayName` cache.
- **`PostSetupContent()` (35 third-party / content-dependent patches)**: `CalValEX`, `HEROsMod` UI, `Fargowiltas` & `FargowiltasSouls` (`v2.0.0.17+`, 14 patches including `FargoParticleFastCheck<TLayer>` empty-layer RT guards, `FancySwings` cache, `FargoSoulsGlobalNPC.PreAI` tick-cached scan, dynamic version-resilient closures/detours, lazy-gated boss detours, and inlined `NewDust` hooks), `SummonersAssociation` (2 patches: `[ThreadStatic]` list reuse + lazy `MinionControlRod.ProjectileAIHook` gating synced from `SpatialGridSystem.PreUpdateProjectiles`), `SpiritReforged` (15 patches including direct `TileLoader.HookPostDraw` slot swap, frustum-culled Oasis BG, `ChainObjectSystem` zero-box/zero-flush hook, and `SquarePrimitive` `[ThreadStatic]` 4-vertex reuse), `PrismaAlchemy` (`BuffBoxSystem` cached layer), and `Projectile.HandleMovement` `SwitchTilesFast`.

See [`docs/COMPATIBILITY.md`](COMPATIBILITY.md) for the complete patch & teardown table.

---

## 5. Master Toggle & Hot-Path Configuration Architecture

To avoid property-getter chains inside per-tile loops, `AdamantineConfig` caches all hot-path toggles as `internal static bool` fields (`MasterEnabled`, `FastLightEnabled`, `FastSlicedTileEnabled`, `BossAutoBoostEnabled`, etc.):
- **`SetMasterEnabled(bool)`** (called by `/adamantine on|off|toggle` and `AdamantineToggleUiSystem`) and **`OnChanged()`** (called by ModConfig UI) both refresh all static flags, invalidate `FastScanSystem`/`FastLiquidSystem`/`LightMapAccess` caches, and invoke `PCoreAffinitySystem.SyncMasterState`, `FastModCompatSystem.SyncMasterState`, and `Adamantine.SyncLowLatencyGc`.
- When `MasterEnabled == false`, Adamantine acts as a 100% vanilla pass-through with zero mod reload.

---

## 6. Lifecycle, Reload Safety & Collectible ALC Hygiene

tModLoader isolates every mod in a collectible `AssemblyLoadContext` (ALC) and reloads mods in-process. Exact execution & teardown order:

```
STARTUP
1. Adamantine() ctor           -> Instance = this (enables logging during ModSystem.Load)
2. ModSystem.Load()            -> Vanilla/tML hooks ONLY (NativeBridge not initialized yet)
3. Adamantine.Load()           -> NativeBridge.TryInit() -> EngineHost.Initialize() -> GC latency sync
                                  (if ADAMANTINE_RUN_HEADLESS_TESTS=1 -> HeadlessTestSuite.RunAll() -> shutdown -> exit)
4. ModSystem.PostSetupContent()-> Third-party mod patches, TileLoader/ProjectileLoader content tables,
                                  custom Colliding scan, GlobalTile whitelist, _equipCacheReady = true
5. ModSystem.OnWorldLoad()     -> Dynamic per-world tile registries (SpiritReforged), affinity re-scan, TilePaint check

TEARDOWN (Unload / Reload Mods)
1. ModSystem.OnWorldUnload()   -> Clear world-scoped caches, dirty bitsets, Steam presence "connect"
2. ModSystem.Unload()          -> Dispose all Hook/ILHook handles; restore mutated external state:
                                  - TileLoader.HookPostDraw original VanillaMergeTile slot
                                  - TilePaintSystemV2 default dictionaries
                                  - HydrothermalVent original _comparer
                                  - Detached Fargo On_Dust/On_Projectile/On_NPC detours
                                  - Main & worker thread CPU affinity masks
                                  Queue Main.QueueMainThreadAction(...) to null all Main-Thread [ThreadStatic]
                                  slots holding mod or third-party types & dispose GPU objects (DepthStencilState)
3. Adamantine.Unload()         -> STRICT NATIVE ORDER:
                                  a) EngineHost.Shutdown()    (WriteLock -> adm_engine_destroy -> IntPtr.Zero)
                                  b) NativeBridge.Shutdown()  (NativeLibrary.Free -> IntPtr.Zero)
                                  c) LightMapAccess.Clear() + AdamantineConfig.ClearInstance() + restore GC mode
```

Violating Step 3a → 3b (freeing `.so`/`.dll` while `EngineState` or a Rayon worker is alive) causes a segfault on mod reload. Leaving `[ThreadStatic]` slots or external dictionary comparers populated pins the unloaded ALC in memory.
